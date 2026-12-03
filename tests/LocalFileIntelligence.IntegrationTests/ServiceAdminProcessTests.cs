using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LocalFileIntelligence.ServiceAdmin;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ServiceAdminProcessTests
{
    [Fact]
    public async Task CimReturnsCurrentProcessCreationTimeWithoutHostStreamNoise()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.NotEqual(0, GetProcessTimes(new nint(-1), out long created, out _, out _, out _));
        long observed = Assert.IsType<long>(await ProcessInstance.GetCreationTimeAsync((uint)Environment.ProcessId));
        Assert.Equal(created / 10, observed / 10); // CIM timestamps have microsecond precision.
    }

    [Fact]
    public async Task CimReturnsAbsentForAnExitedFixtureProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command", "exit 0" })
        {
            start.ArgumentList.Add(argument);
        }

        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the process fixture.");
        uint wait = WaitForSingleObject(child.SafeHandle, 5000);
        if (wait == 258)
        {
            child.Kill();
        }

        Assert.Equal(0u, wait);
        Assert.Null(await ProcessInstance.GetCreationTimeAsync((uint)child.Id));
    }

    [Fact]
    public void TokenReadbackRejectsProhibitedPrivilegeEvenWhenDisabled()
    {
        OperatorPrivileges.PrivilegeId debug = new(20, 0);
        byte[] snapshot = new byte[16]; // DWORD count, LUID, then DWORD attributes.
        BinaryPrimitives.WriteUInt32LittleEndian(snapshot, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(4), 23);
        OperatorPrivileges.RequireRemoved(snapshot, [debug]);

        BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(4), 20);
        InstallException retained = Assert.Throws<InstallException>(() => OperatorPrivileges.RequireRemoved(snapshot, [debug]));
        Assert.Equal("INSTALL_PRIVILEGE_REDUCTION_FAILED", retained.Code);
        Assert.Throws<InstallException>(() => OperatorPrivileges.RequireRemoved(snapshot.AsSpan(0, 4), [debug]));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetProcessTimes(nint handle, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
