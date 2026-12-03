using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.ServiceAdmin;

internal static class OperatorPrivileges
{
    private const int TokenPrivileges = 3;
    private const int MaximumPrivileges = 128;
    private const uint QueryAndAdjustPrivileges = 0x28;
    private const uint PrivilegeRemoved = 4;
    private const int NotAllAssigned = 1300;

    [SupportedOSPlatform("windows")]
    internal static void ReduceCurrentProcess()
    {
        if (OpenProcessToken(GetCurrentProcess(), QueryAndAdjustPrivileges, out SafeAccessTokenHandle token) == 0)
        {
            throw ReductionFailed(Marshal.GetLastPInvokeError());
        }

        using (token)
        {
            ReadOnlySpan<string> names = ["SeDebugPrivilege", "SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege"];
            Span<PrivilegeId> prohibited = stackalloc PrivilegeId[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                if (LookupPrivilegeValue(null, names[i], out PrivilegeId id) == 0)
                {
                    throw ReductionFailed(Marshal.GetLastPInvokeError());
                }

                prohibited[i] = id;
                var change = new SinglePrivilege(1, new(id, PrivilegeRemoved));
                int ok = AdjustTokenPrivileges(token, 0, in change, 0, 0, 0);
                int status = Marshal.GetLastPInvokeError();
                if (ok == 0 || status is not (0 or NotAllAssigned))
                {
                    throw ReductionFailed(status);
                }
            }

            byte[] buffer = new byte[sizeof(uint) + MaximumPrivileges * Marshal.SizeOf<PrivilegeEntry>()];
            if (GetTokenInformation(token, TokenPrivileges, buffer, buffer.Length, out int length) == 0)
            {
                throw ReductionFailed(Marshal.GetLastPInvokeError());
            }

            if (length < 0 || length > buffer.Length)
            {
                throw ReductionFailed();
            }

            RequireRemoved(buffer.AsSpan(0, length), prohibited);
        }
    }

    internal static void RequireRemoved(ReadOnlySpan<byte> token, ReadOnlySpan<PrivilegeId> prohibited)
    {
        int size = Marshal.SizeOf<PrivilegeEntry>();
        if (token.Length < sizeof(uint) || (token.Length - sizeof(uint)) % size != 0
            || MemoryMarshal.Read<uint>(token) != (uint)((token.Length - sizeof(uint)) / size))
        {
            throw ReductionFailed();
        }

        foreach (PrivilegeEntry entry in MemoryMarshal.Cast<byte, PrivilegeEntry>(token[sizeof(uint)..]))
        {
            if (prohibited.Contains(entry.Id))
            {
                throw ReductionFailed();
            }
        }
    }

    private static InstallException ReductionFailed(int status = 0) => new("INSTALL_PRIVILEGE_REDUCTION_FAILED", status);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PrivilegeId(uint Low, int High);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PrivilegeEntry(PrivilegeId Id, uint Attributes);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SinglePrivilege(uint Count, PrivilegeEntry Entry);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int LookupPrivilegeValue(string? system, string name, out PrivilegeId id);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int AdjustTokenPrivileges(SafeAccessTokenHandle token, int disableAll, in SinglePrivilege state,
        uint length, nint previous, nint needed);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetTokenInformation(SafeAccessTokenHandle token, int kind, [Out] byte[] buffer, int length, out int needed);
}
