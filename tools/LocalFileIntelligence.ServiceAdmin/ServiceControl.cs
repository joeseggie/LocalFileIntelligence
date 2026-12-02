using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.ServiceAdmin;

[SupportedOSPlatform("windows")]
internal sealed unsafe class ServiceControl : IDisposable
{
    internal const uint Automatic = 2;
    internal const uint Demand = 3;
    internal const uint Disabled = 4;
    internal const uint Stopped = 1;
    internal const uint StartPending = 2;
    internal const uint StopPending = 3;
    internal const uint Running = 4;
    internal const int Missing = 1060;
    internal const int MarkedForDeletion = 1072;
    private const uint OwnProcess = 0x10;
    private const uint NoChange = uint.MaxValue;
    private const uint QueryConfig = 0x1;
    private const uint QueryStatus = 0x4;
    private const uint ChangeConfig = 0x2;
    private const uint StartAccess = 0x10;
    private const uint StopAccess = 0x20;
    private const uint DeleteAccess = 0x10000;
    private const uint ReadControl = 0x20000;
    private const uint FailureActions = 2;
    private const uint DelayedAutoStart = 3;
    private const uint NonCrashFlag = 4;
    private const uint SidType = 5;
    private const uint RequiredPrivileges = 6;
    private const int BufferSize = 8192;
    private readonly ServiceHandle _manager = OpenSCManager(null, null, 1);

    internal ServiceControl()
    {
        if (_manager.IsInvalid)
        {
            int status = Marshal.GetLastPInvokeError();
            _manager.Dispose();
            throw new InstallException("INSTALL_SCM_UNAVAILABLE", status);
        }
    }

    internal void RequireAbsent(string name)
    {
        if (Lookup(name) is int status and not Missing)
        {
            throw new InstallException("INSTALL_SERVICE_NOT_ABSENT", status);
        }
    }

    internal int Lookup(string name)
    {
        using ServiceHandle service = OpenService(_manager, name, QueryStatus);
        return service.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
    }

    internal ServiceHandle? Open(string name, bool allowMissing = false)
    {
        ServiceHandle service = OpenService(_manager, name, QueryConfig | QueryStatus | ChangeConfig
            | StartAccess | StopAccess | DeleteAccess | ReadControl);
        if (!service.IsInvalid)
        {
            return service;
        }

        int status = Marshal.GetLastPInvokeError();
        service.Dispose();
        return allowMissing && status == Missing ? null : throw new InstallException("INSTALL_SCM_OPEN_FAILED", status);
    }

    internal static ServiceStatus Status(ServiceHandle service)
    {
        if (QueryServiceStatusEx(service, 0, out ServiceStatus status, (uint)sizeof(ServiceStatus), out _) == 0)
        {
            throw LastError("INSTALL_SCM_STATUS_FAILED");
        }

        if (status.Type != OwnProcess)
        {
            throw new InstallException("INSTALL_SCM_TYPE_MISMATCH");
        }

        return status;
    }

    internal static uint VerifyIdentity(ServiceHandle service, string image, string account)
    {
        byte* buffer = stackalloc byte[BufferSize];
        if (QueryServiceConfig(service, buffer, BufferSize, out _) == 0)
        {
            throw LastError("INSTALL_SCM_QUERY_FAILED");
        }

        QueryConfiguration config = *(QueryConfiguration*)buffer;
        string? configuredAccount = ReadString(buffer, config.Account);
        if (configuredAccount?.StartsWith(@".\", StringComparison.Ordinal) == true)
        {
            configuredAccount = Environment.MachineName + configuredAccount[1..];
        }

        if (config.Type != OwnProcess || !string.IsNullOrEmpty(ReadString(buffer, config.Dependencies))
            || ReadString(buffer, config.Image) != image
            || !string.Equals(configuredAccount, account, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallException("INSTALL_SCM_IDENTITY_MISMATCH");
        }

        VerifySecurity(service);
        return config.Start;
    }

    private static void VerifySecurity(ServiceHandle service)
    {
        byte[] binary = new byte[BufferSize];
        if (QueryServiceObjectSecurity(service, 5, binary, BufferSize, out _) == 0)
        {
            throw LastError("INSTALL_SCM_SECURITY_QUERY_FAILED");
        }

        RawSecurityDescriptor descriptor = new(binary, 0);
        if (!IsAdministrator(descriptor.Owner?.Value) || descriptor.DiscretionaryAcl is not { } acl)
        {
            throw new InstallException("INSTALL_SCM_DACL_UNSAFE");
        }

        const uint control = 0x700D0072; // Generic write/execute/all and explicit service mutation rights.
        foreach (GenericAce ace in acl)
        {
            if (ace is not CommonAce { IsCallback: false } rule
                || (rule.AceQualifier == AceQualifier.AccessAllowed && ((uint)rule.AccessMask & control) != 0
                    && !IsAdministrator(rule.SecurityIdentifier.Value)))
            {
                throw new InstallException("INSTALL_SCM_DACL_UNSAFE");
            }
        }
    }

    internal static bool IsAdministrator(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544";

    internal static void SetMinimumPrivileges(ServiceHandle service)
    {
        fixed (char* privileges = InstallPolicy.RequiredPrivilege + '\0')
        {
            nint list = (nint)privileges;
            SetConfig(service, RequiredPrivileges, &list);
        }

        uint none = 0;
        SetConfig(service, SidType, &none);
        RequireMinimumPrivileges(service);
    }

    internal static void RequireMinimumPrivileges(ServiceHandle service)
    {
        byte* buffer = stackalloc byte[BufferSize];
        QueryConfig2(service, RequiredPrivileges, buffer);
        nint list = *(nint*)buffer;
        if (ReadString(buffer, list) != InstallPolicy.RequiredPrivilege
            || ReadString(buffer, list + (InstallPolicy.RequiredPrivilege.Length + 1) * sizeof(char)) != string.Empty)
        {
            throw new InstallException("INSTALL_SCM_PRIVILEGES_MISMATCH");
        }

        QueryConfig2(service, SidType, buffer);
        if (*(uint*)buffer != 0)
        {
            throw new InstallException("INSTALL_SCM_SID_TYPE_MISMATCH");
        }
    }

    internal static void SetRecovery(ServiceHandle service)
    {
        Span<RecoveryAction> actions = stackalloc RecoveryAction[3];
        RecoveryAction.Expected.CopyTo(actions);
        char empty = '\0';
        fixed (RecoveryAction* pointer = actions)
        {
            RecoveryConfiguration config = new()
            {
                ResetSeconds = RecoveryConfiguration.ExpectedReset,
                RebootMessage = (nint)(&empty),
                Command = (nint)(&empty),
                Count = (uint)actions.Length,
                Actions = (nint)pointer,
            };
            SetConfig(service, FailureActions, &config);
        }

        uint disabled = 0;
        SetConfig(service, NonCrashFlag, &disabled);
        RequireRecovery(service, enabled: true);
    }

    internal static void ClearRecovery(ServiceHandle service)
    {
        char empty = '\0';
        RecoveryAction unused = default;
        RecoveryConfiguration config = new() { RebootMessage = (nint)(&empty), Command = (nint)(&empty), Actions = (nint)(&unused) };
        SetConfig(service, FailureActions, &config);
        uint disabled = 0;
        SetConfig(service, NonCrashFlag, &disabled);
        RequireRecovery(service, enabled: false);
    }

    internal static void RequireNotDelayed(ServiceHandle service)
    {
        byte* buffer = stackalloc byte[BufferSize];
        QueryConfig2(service, DelayedAutoStart, buffer);
        if (*(uint*)buffer != 0)
        {
            throw new InstallException("INSTALL_SCM_DELAYED_START_UNEXPECTED");
        }
    }

    internal static void RequireRecovery(ServiceHandle service, bool enabled)
    {
        byte* buffer = stackalloc byte[BufferSize];
        QueryConfig2(service, NonCrashFlag, buffer);
        bool nonCrash = *(uint*)buffer != 0;
        QueryConfig2(service, FailureActions, buffer);
        RecoveryConfiguration config = *(RecoveryConfiguration*)buffer;
        if (string.IsNullOrEmpty(ReadString(buffer, config.Command)))
        {
            config.Command = 0;
        }

        if (string.IsNullOrEmpty(ReadString(buffer, config.RebootMessage)))
        {
            config.RebootMessage = 0;
        }

        if (config.Count > 3 || (enabled
                ? !config.Matches(ReadActions(buffer, config), nonCrash)
                : config.Count != 0 || nonCrash || config.Command != 0 || config.RebootMessage != 0))
        {
            throw new InstallException("INSTALL_SCM_RECOVERY_MISMATCH");
        }
    }

    private static ReadOnlySpan<RecoveryAction> ReadActions(byte* buffer, RecoveryConfiguration config)
    {
        if (config.Count == 0)
        {
            return [];
        }

        long offset = config.Actions - (nint)buffer;
        if (offset < sizeof(RecoveryConfiguration) || offset > BufferSize - sizeof(RecoveryAction) * config.Count)
        {
            throw new InstallException("INSTALL_SCM_CONFIG_INVALID");
        }

        return new((void*)config.Actions, (int)config.Count);
    }

    private static string? ReadString(byte* buffer, nint address)
    {
        if (address == 0)
        {
            return null;
        }

        long offset = address - (nint)buffer;
        if (offset < 0 || offset > BufferSize - sizeof(char) || offset % sizeof(char) != 0)
        {
            throw new InstallException("INSTALL_SCM_CONFIG_INVALID");
        }

        ReadOnlySpan<char> text = new((void*)address, (BufferSize - (int)offset) / sizeof(char));
        int length = text.IndexOf('\0');
        return length >= 0 ? new string(text[..length]) : throw new InstallException("INSTALL_SCM_CONFIG_INVALID");
    }

    private static void QueryConfig2(ServiceHandle service, uint level, byte* buffer)
    {
        if (QueryServiceConfig2(service, level, buffer, BufferSize, out _) == 0)
        {
            throw LastError("INSTALL_SCM_QUERY_FAILED");
        }
    }

    private static void SetConfig(ServiceHandle service, uint level, void* value)
    {
        if (ChangeServiceConfig2(service, level, value) == 0)
        {
            throw LastError("INSTALL_SCM_CONFIGURE_FAILED");
        }
    }

    internal static void SetStartType(ServiceHandle service, uint start)
    {
        if (ChangeServiceConfig(service, NoChange, start, NoChange, null, null, 0, null, null, null, null) == 0)
        {
            throw LastError("INSTALL_SCM_CONFIGURE_FAILED");
        }
    }

    internal static void Start(ServiceHandle service)
    {
        if (StartService(service, 0, 0) == 0)
        {
            throw LastError("INSTALL_SCM_START_FAILED");
        }
    }

    internal static bool RequestStop(ServiceHandle service)
    {
        if (ControlService(service, 1, out _) != 0)
        {
            return true;
        }

        int status = Marshal.GetLastPInvokeError();
        return status == 1062 ? false : throw new InstallException("INSTALL_SCM_STOP_FAILED", status);
    }

    internal static void MarkForDeletion(ServiceHandle service)
    {
        if (DeleteService(service) == 0)
        {
            throw LastError("INSTALL_SCM_DELETE_FAILED");
        }
    }

    private static InstallException LastError(string code) => new(code, Marshal.GetLastPInvokeError());

    public void Dispose() => _manager.Dispose();

    internal sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle) != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryConfiguration
    {
        internal uint Type, Start, ErrorControl;
        internal nint Image, LoadOrderGroup;
        internal uint Tag;
        internal nint Dependencies, Account, DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ServiceStatus
    {
        internal uint Type, State, AcceptedControls, Win32ExitCode, ServiceExitCode, CheckPoint, WaitHint, Pid, Flags;
        internal readonly int ExitStatus => unchecked((int)Win32ExitCode);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ControlStatus
    {
        internal uint Type, State, AcceptedControls, Win32ExitCode, ServiceExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int CloseServiceHandle(nint service);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int QueryServiceStatusEx(ServiceHandle service, uint level, out ServiceStatus status, uint length, out uint needed);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfigW", ExactSpelling = true, SetLastError = true)]
    private static extern int QueryServiceConfig(ServiceHandle service, byte* config, uint size, out uint needed);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W", ExactSpelling = true, SetLastError = true)]
    private static extern int QueryServiceConfig2(ServiceHandle service, uint level, byte* config, uint size, out uint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int QueryServiceObjectSecurity(ServiceHandle service, uint information, [Out] byte[] security, uint size, out uint needed);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int ChangeServiceConfig(ServiceHandle service, uint type, uint start, uint error, string? image,
        string? group, nint tag, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", ExactSpelling = true, SetLastError = true)]
    private static extern int ChangeServiceConfig2(ServiceHandle service, uint level, void* config);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", ExactSpelling = true, SetLastError = true)]
    private static extern int StartService(ServiceHandle service, uint count, nint arguments);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int ControlService(ServiceHandle service, uint control, out ControlStatus status);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int DeleteService(ServiceHandle service);
}
