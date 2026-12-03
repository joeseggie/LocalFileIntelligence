using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LocalFileIntelligence.ServiceAdmin;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ServiceAdminProcessTests
{
    // The test checks CIM results, not how long a hosted runner takes to launch PowerShell.
    private static readonly TimeSpan FixtureBudget = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task CimReturnsCurrentProcessCreationTimeWithoutHostStreamNoise()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.NotEqual(0, GetProcessTimes(new nint(-1), out long created, out _, out _, out _));
        long observed = Assert.IsType<long>(await ProcessInstance.GetCreationTimeAsync((uint)Environment.ProcessId, FixtureBudget));
        Assert.Equal(created / 10, observed / 10); // CIM timestamps have microsecond precision.
    }

    [Fact]
    public async Task CimReturnsAbsentForAnExitedFixtureProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the process fixture.");
        using CancellationTokenSource deadline = new(FixtureBudget);
        try
        {
            await child.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
                await child.WaitForExitAsync().WaitAsync(FixtureBudget);
            }
        }

        Assert.Equal(0, child.ExitCode);
        Assert.Null(await ProcessInstance.GetCreationTimeAsync((uint)child.Id, FixtureBudget));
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
}
