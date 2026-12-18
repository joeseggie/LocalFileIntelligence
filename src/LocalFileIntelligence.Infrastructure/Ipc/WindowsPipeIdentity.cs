using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Ipc;

internal enum PipeServerVerification { Unavailable, Failed, Verified }
internal enum PipeProcessLiveness { Unavailable, AccessDenied, Exited, Live }

internal readonly record struct PipeServiceStatus(uint Type, uint State, uint Pid)
{
    internal bool IsRunningOwnProcess => Type == 0x10 && State == 4 && Pid != 0;
}

internal readonly record struct ServiceStartupStatus(uint Type, uint State, uint Win32ExitCode)
{
    internal bool IsStoppedOwnProcess => Type == 0x10 && State == 1;
}

[SupportedOSPlatform("windows")]
internal static class WindowsPipeIdentity
{
    internal const string ServiceName = "LocalFileIntelligence";
    private const uint TokenQuery = 8, Synchronize = 0x00100000;
    private const int TokenUser = 1, TokenImpersonationLevel = 9, SecurityIdentification = 1;
    private const uint OpenManagerConnect = 1, ServiceQueryStatus = 4;
    private const uint WaitSignalled = 0, WaitTimeout = 258;
    private const int InvalidParameter = 87;

    internal static unsafe string? ReadPeerSid(NamedPipeServerStream pipe)
    {
        if (!ImpersonateNamedPipeClient(pipe.SafePipeHandle))
        {
            return null;
        }

        bool opened;
        SafeAccessTokenHandle token;
        try
        {
            opened = OpenThreadToken(GetCurrentThread(), TokenQuery, true, out token);
        }
        finally
        {
            if (!RevertToSelf())
            {
                Environment.FailFast("The IPC worker could not restore its thread token.");
            }
        }

        using (token)
        {
            int level;
            if (!opened || !GetTokenInformation(token, TokenImpersonationLevel, &level, sizeof(int), out int levelSize)
                || levelSize != sizeof(int) || level != SecurityIdentification)
            {
                return null;
            }

            int capacity = sizeof(SidAndAttributes) + SecurityIdentifier.MaxBinaryLength;
            byte* buffer = stackalloc byte[capacity];
            if (!GetTokenInformation(token, TokenUser, buffer, capacity, out int bytes)
                || bytes < sizeof(SidAndAttributes) || bytes > capacity)
            {
                return null;
            }

            byte* sid = ((SidAndAttributes*)buffer)->Sid;
            const int sidHeader = 8;
            if (sid < buffer + sizeof(SidAndAttributes) || sid > buffer + bytes - sidHeader
                || sid[0] != 1 || sid[1] > (buffer + bytes - sid - sidHeader) / sizeof(uint))
            {
                return null;
            }

            SecurityIdentifier user = new((nint)sid);
            return user.IsWellKnown(WellKnownSidType.AnonymousSid) ? null : user.Value;
        }
    }

    internal static PipeServerVerification VerifyServer(NamedPipeClientStream pipe, SecurityIdentifier owner,
        bool foreground, SafeProcessHandle? trustedProcess, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (foreground && trustedProcess is null)
        {
            return PipeServerVerification.Unavailable;
        }

        try
        {
            if (!WindowsPipeHandles.HasExpectedSecurity(pipe, owner))
            {
                return PipeServerVerification.Failed;
            }
        }
        catch (Exception error) when (error is Win32Exception or UnauthorizedAccessException or IOException or SecurityException)
        {
            return PipeServerVerification.Unavailable;
        }

        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid == 0)
        {
            return PipeServerVerification.Unavailable;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!foreground)
        {
            return VerifyInstalled(pid, cancellationToken);
        }

        if (trustedProcess is null || trustedProcess.IsClosed || trustedProcess.IsInvalid)
        {
            return PipeServerVerification.Unavailable;
        }

        uint trustedPid = GetProcessId(trustedProcess);
        if (trustedPid == 0)
        {
            return PipeServerVerification.Unavailable;
        }

        return trustedPid != pid ? PipeServerVerification.Failed : Liveness(trustedProcess) switch
        {
            PipeProcessLiveness.Live => PipeServerVerification.Verified,
            PipeProcessLiveness.Exited => PipeServerVerification.Failed,
            _ => PipeServerVerification.Unavailable,
        };
    }

    private static PipeServerVerification VerifyInstalled(uint pid, CancellationToken cancellationToken)
    {
        using ScmHandle manager = OpenSCManagerW(null, null, OpenManagerConnect);
        if (manager.IsInvalid)
        {
            return PipeServerVerification.Unavailable;
        }

        using ScmHandle service = OpenServiceW(manager, ServiceName, ServiceQueryStatus);
        if (service.IsInvalid)
        {
            return PipeServerVerification.Unavailable;
        }

        using SafeProcessHandle process = OpenProcess(Synchronize, false, pid);
        int openError = Marshal.GetLastPInvokeError();
        return VerifyServiceEvidence(pid, () => ReadStatus(service), () => process.IsInvalid ? openError switch
        {
            WindowsPipeHandles.AccessDenied => PipeProcessLiveness.AccessDenied,
            InvalidParameter => PipeProcessLiveness.Exited,
            _ => PipeProcessLiveness.Unavailable,
        } : Liveness(process), cancellationToken);
    }

    internal static PipeServerVerification VerifyServiceEvidence(uint pipePid, Func<PipeServiceStatus?> status,
        Func<PipeProcessLiveness> liveness, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (status() is not { IsRunningOwnProcess: true } first)
        {
            return PipeServerVerification.Unavailable;
        }

        if (first.Pid != pipePid)
        {
            return PipeServerVerification.Failed;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (status() is not { } second)
        {
            return PipeServerVerification.Unavailable;
        }

        if (second != first)
        {
            return PipeServerVerification.Failed;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return liveness() switch
        {
            PipeProcessLiveness.Live or PipeProcessLiveness.AccessDenied => PipeServerVerification.Verified,
            PipeProcessLiveness.Exited => PipeServerVerification.Failed,
            _ => PipeServerVerification.Unavailable,
        };
    }

    private static PipeProcessLiveness Liveness(SafeProcessHandle process) => WaitForSingleObject(process, 0) switch
    {
        WaitSignalled => PipeProcessLiveness.Exited,
        WaitTimeout => PipeProcessLiveness.Live,
        _ => PipeProcessLiveness.Unavailable,
    };

    internal static ServiceStartupStatus? ObserveStartupStatus(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using ScmHandle manager = OpenSCManagerW(null, null, OpenManagerConnect);
        if (manager.IsInvalid)
        {
            return null;
        }

        using ScmHandle service = OpenServiceW(manager, ServiceName, ServiceQueryStatus);
        ServiceStatusProcess? status = service.IsInvalid ? null : ReadProcessStatus(service);
        cancellationToken.ThrowIfCancellationRequested();
        return status is { } value ? new(value.Type, value.State, value.Win32ExitCode) : null;
    }

    private static PipeServiceStatus? ReadStatus(ScmHandle service) =>
        ReadProcessStatus(service) is { } status ? new(status.Type, status.State, status.ProcessId) : null;

    private static unsafe ServiceStatusProcess? ReadProcessStatus(ScmHandle service) =>
        QueryServiceStatusEx(service, 0, out ServiceStatusProcess status, (uint)sizeof(ServiceStatusProcess), out _)
            ? status : null;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SidAndAttributes
    {
        internal byte* Sid;
        internal uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        internal uint Type, State, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
        internal uint CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    private sealed class ScmHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(nint thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf,
        out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RevertToSelf();

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetTokenInformation(SafeAccessTokenHandle token, int type, void* buffer,
        int size, out int received);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetProcessId(SafeProcessHandle process);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern ScmHandle OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern ScmHandle OpenServiceW(ScmHandle manager, string service, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ScmHandle service, uint level, out ServiceStatusProcess status,
        uint size, out uint required);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(nint service);
}
