using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace LocalFileIntelligence.ServiceAdmin;

internal sealed class InstallException(string code, int status = 0) : Exception(code)
{
    internal string Code { get; } = code;
    internal int Status { get; } = status;

    internal static bool IsOperationalFailure(Exception error) =>
        error is InstallException or OperationCanceledException or IOException or UnauthorizedAccessException
            or SecurityException or IdentityNotMappedException or BadImageFormatException or DllNotFoundException
            or EntryPointNotFoundException or InvalidOperationException or ArgumentException or Win32Exception;
}

internal static class InstallPolicy
{
    internal const string WorkerName = "LocalFileIntelligence";
    internal const string WorkerExe = "LocalFileIntelligence.WindowsService.exe";
    internal const string ProbePrefix = WorkerName + "-Validate-";
    internal const string RequiredPrivilege = "SeChangeNotifyPrivilege";
    internal const int RightRequired = 10;
    internal const int Warnings = 11;
    internal const int LeaseBusy = 170;
    internal static IReadOnlySet<string> PrivilegedGroups { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "S-1-5-32-544", "S-1-5-32-547", "S-1-5-32-548", "S-1-5-32-549", "S-1-5-32-550",
        "S-1-5-32-551", "S-1-5-32-578", "S-1-5-32-582",
    };

    internal static bool IsStandardSid(string sid) =>
        sid.Split('-') is ["S", "1", "5", "21", var a, var b, var c, var account]
        && CanonicalPart(a, out _) && CanonicalPart(b, out _) && CanonicalPart(c, out _)
        && CanonicalPart(account, out uint rid) && rid >= 1000;

    private static bool CanonicalPart(string text, out uint part) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out part)
        && text == part.ToString(CultureInfo.InvariantCulture);

    internal static bool IsLiteralPath(string path)
    {
        if (path.Length is < 4 or > 259 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path[3..].Any(c => char.IsControl(c) || c is '"' or '<' or '>' or ':' or '/' or '|' or '?' or '*' or '%'))
        {
            return false;
        }

        return path[3..].Split('\\').All(segment => segment.Length > 0 && segment[^1] is not ('.' or ' '));
    }

    internal static string ImagePath(string exe, string data, string sid, Guid? attempt = null)
    {
        if (!IsLiteralPath(exe) || !IsLiteralPath(data) || !IsStandardSid(sid) || attempt == Guid.Empty)
        {
            throw new InstallException("INSTALL_ARGUMENT_INVALID");
        }

        string command = $"\"{exe}\" --service --data-directory \"{data}\" --owner-sid {sid}";
        return attempt is { } id ? $"{command} --validate-installation {id:D}" : command;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct RecoveryAction(uint Type, uint Delay)
{
    private const uint Restart = 1;
    private static readonly RecoveryAction[] Actions = [new(Restart, 10000), new(Restart, 30000), new(0, 0)];
    internal static ReadOnlySpan<RecoveryAction> Expected => Actions;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RecoveryConfiguration
{
    internal const uint ExpectedReset = 86400;
    internal uint ResetSeconds;
    internal nint RebootMessage;
    internal nint Command;
    internal uint Count;
    internal nint Actions;

    internal readonly bool Matches(ReadOnlySpan<RecoveryAction> actions, bool nonCrash, bool enabled) =>
        RebootMessage == 0 && Command == 0 && !nonCrash && Count == actions.Length
        && (enabled ? ResetSeconds == ExpectedReset && actions.SequenceEqual(RecoveryAction.Expected) : actions.IsEmpty);
}

internal readonly record struct ProbeResult(string Code, string Finding, long RootId, int[] Counts)
{
    internal bool IsPass => Code is "INSTALL_VALIDATION_PASSED" or "INSTALL_VALIDATION_PASSED_WITH_WARNINGS";
    internal bool HasWarnings => Code == "INSTALL_VALIDATION_PASSED_WITH_WARNINGS";
}

internal static class ProbeProtocol
{
    internal static readonly Guid Provider = new("f109a244-a09f-56ee-69f8-31794f0e18f1");
    internal const byte Version = 0;
    internal const ushort HostFailure = 3;
    internal const ushort InstallationResult = 4;
    internal const int MaximumPayload = 1024;
    internal const int MaximumRecords = 32;
    private const int MaximumRoots = 32;

    private static readonly string[] Findings =
    [
        "INSTALL_ROOT_ACCESS_DENIED", "INSTALL_ROOT_UNAVAILABLE", "INSTALL_ROOT_REPLACED",
        "INSTALL_ROOT_UNSAFE", "INSTALL_ROOT_TIMEOUT", "INSTALL_ROOT_STORAGE_OVERLAP",
    ];

    internal static bool TryReadResult(ReadOnlySpan<byte> payload, out Guid attempt, out ProbeResult result)
    {
        result = default;
        if (!TryReadPrefix(ref payload, out attempt, out string code, out string finding) || payload.Length != 40
            || StatusFor(code) is null)
        {
            return false;
        }

        long rootId = BinaryPrimitives.ReadInt64LittleEndian(payload);
        int[] counts = new int[8];
        int total = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(8 + i * sizeof(int), sizeof(int)));
            if (count is < 0 or > MaximumRoots)
            {
                return false;
            }

            counts[i] = count;
            total += count;
        }

        bool warnings = counts.AsSpan(1, Findings.Length).ContainsAnyExcept(0);
        int findingIndex = Array.IndexOf(Findings, finding);
        if (total > MaximumRoots || (warnings ? rootId <= 0 || findingIndex < 0 || counts[findingIndex + 1] == 0
                : rootId != 0 || finding.Length != 0)
            || (code == "INSTALL_VALIDATION_PASSED" && warnings)
            || (code == "INSTALL_VALIDATION_PASSED_WITH_WARNINGS" && !warnings))
        {
            return false;
        }

        result = new(code, finding, rootId, counts);
        return true;
    }

    internal static bool TryReadHostFailure(ReadOnlySpan<byte> payload, out bool stopTimeout)
    {
        stopTimeout = false;
        if (!TryReadPrefix(ref payload, out _, out string code, out _) || payload.Length != 12)
        {
            return false;
        }

        stopTimeout = code == "HOST_STOP_TIMEOUT";
        return stopTimeout || StatusFor(code) is > 0;
    }

    private static bool TryReadPrefix(ref ReadOnlySpan<byte> payload, out Guid id, out string code, out string detail)
    {
        id = default;
        code = detail = string.Empty;
        if (payload.Length is < 20 or > MaximumPayload)
        {
            return false;
        }

        id = new(payload[..16]);
        payload = payload[16..];
        return id != Guid.Empty && TryReadString(ref payload, out code) && TryReadString(ref payload, out detail)
            && code.Length > 0 && code.All(c => char.IsAsciiLetterUpper(c) || c == '_');
    }

    private static bool TryReadString(ref ReadOnlySpan<byte> payload, out string value)
    {
        for (int i = 0; i + 1 < payload.Length && i <= 160; i += 2)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(payload[i..]) == 0)
            {
                value = Encoding.Unicode.GetString(payload[..i]);
                payload = payload[(i + 2)..];
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    internal static int? StatusFor(string code) => code switch
    {
        "INSTALL_VALIDATION_PASSED" or "INSTALL_VALIDATION_PASSED_WITH_WARNINGS" => 0,
        "HOST_OWNER_MISMATCH" or "DATA_ACL_UNSAFE" or "DATA_ACCESS_DENIED" => 5,
        "INSTALL_SCHEMA_INCOMPATIBLE" or "MIGRATION_FAILED" => 13,
        "HOST_IDENTITY_UNSUPPORTED" or "HOST_LOGON_UNSUPPORTED" or "HOST_ACCOUNT_UNSUPPORTED"
            or "HOST_PRIVILEGE_UNSUPPORTED" or "DATA_DIRECTORY_INVALID" or "DATA_DIRECTORY_WORKING_DIRECTORY" => 50,
        "DATA_DIRECTORY_UNAVAILABLE" or "HOST_LEASE_UNAVAILABLE" => 110,
        "HOST_LEASE_BUSY" => InstallPolicy.LeaseBusy,
        "INSTALL_VALIDATION_CANCELLED" => 1223,
        "HOST_IDENTITY_UNAVAILABLE" or "INSTALL_STORAGE_RECOVERY_REQUIRED" => 1237,
        "HOST_WORKER_FAILED" => 1359,
        "INSTALL_VALIDATION_TIMEOUT" => 1460,
        _ => null,
    };
}

internal sealed class ProbeBuffer
{
    private readonly Queue<TraceEvent> _received = new();
    private bool _loss;

    internal void Record(uint pid, long timestamp, ushort id, byte version, ReadOnlySpan<byte> payload)
    {
        lock (_received)
        {
            if (_received.Count == ProbeProtocol.MaximumRecords)
            {
                _loss = true;
                return;
            }

            _received.Enqueue(new(pid, timestamp, id, version, payload.Length <= ProbeProtocol.MaximumPayload ? payload.ToArray() : []));
        }
    }

    internal void NoteLoss()
    {
        lock (_received)
        {
            _loss = true;
        }
    }

    internal void Deliver(ProbeEvidence evidence, uint pid)
    {
        lock (_received)
        {
            if (_loss)
            {
                throw new InstallException("INSTALL_ETW_EVENT_LOSS");
            }

            while (_received.TryDequeue(out TraceEvent item))
            {
                evidence.Observe(pid, item.Pid, item.Timestamp, item.Id, item.Version, item.Payload);
            }
        }
    }

    private readonly record struct TraceEvent(uint Pid, long Timestamp, ushort Id, byte Version, byte[] Payload);
}

internal sealed class ProbeEvidence(Guid attempt, long start, long deadline)
{
    private ProbeResult? _result;
    private bool _timedOutDuringStop;

    internal ProbeResult? Result => _result;

    internal void Observe(uint pid, uint eventPid, long timestamp, ushort id, byte version, ReadOnlySpan<byte> payload)
    {
        if (pid == 0 || eventPid != pid || timestamp < start)
        {
            return;
        }

        if (id == ProbeProtocol.HostFailure && version == ProbeProtocol.Version
            && ProbeProtocol.TryReadHostFailure(payload, out bool stopTimeout))
        {
            _timedOutDuringStop |= stopTimeout;
            return;
        }

        if (timestamp > deadline)
        {
            return;
        }

        if (id != ProbeProtocol.InstallationResult || version != ProbeProtocol.Version
            || !ProbeProtocol.TryReadResult(payload, out Guid received, out ProbeResult result))
        {
            throw new InstallException("INSTALL_ETW_PAYLOAD_INVALID");
        }

        if (received == attempt)
        {
            if (_result is not null)
            {
                throw new InstallException("INSTALL_ETW_RESULT_DUPLICATE");
            }

            _result = result;
        }
    }

    internal ProbeResult Complete(bool requestedStop, bool exited, int scmStatus, bool cancelled)
    {
        if (cancelled)
        {
            throw new InstallException("INSTALL_VALIDATION_CANCELLED", 1223);
        }

        if (_timedOutDuringStop)
        {
            throw new InstallException("HOST_STOP_TIMEOUT", 9);
        }

        if (_result is not { } result || !requestedStop || !exited)
        {
            throw new InstallException("INSTALL_PROBE_UNVERIFIED", scmStatus);
        }

        if (ProbeProtocol.StatusFor(result.Code) != scmStatus)
        {
            throw new InstallException("INSTALL_SCM_RESULT_MISMATCH", scmStatus);
        }

        return result.IsPass ? result : throw new InstallException(result.Code, scmStatus);
    }
}
