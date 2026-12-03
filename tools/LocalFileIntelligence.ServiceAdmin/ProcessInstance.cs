using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.ServiceAdmin;

[SupportedOSPlatform("windows")]
internal sealed class ProcessInstance(uint pid, SafeWaitHandle? handle, long? creationTime) : IDisposable
{
    private const uint WaitTimeout = 258;
    private const uint WtsTypeProcessInfoLevel1 = 1;
    private const int MaximumResponseChars = 128;
    internal uint Pid { get; } = pid;

    internal static async Task<ProcessInstance> CaptureAsync(uint pid, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (pid == 0)
        {
            throw new InstallException("INSTALL_PROCESS_ID_UNAVAILABLE");
        }

        SafeWaitHandle handle = OpenProcess(0x00100000, 0, pid); // SYNCHRONIZE only.
        if (!handle.IsInvalid)
        {
            return new(pid, handle, null);
        }

        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == 5)
        {
            Console.WriteLine("INSTALL_PROCESS_CIM_FALLBACK");
            return new(pid, null, await GetCreationTimeAsync(pid, cancellation));
        }

        return error == 87 ? new(pid, null, null) : throw new InstallException("INSTALL_PROCESS_UNVERIFIED", error);
    }

    internal bool HasExitedWithoutCim()
    {
        if (handle is null)
        {
            return creationTime is null;
        }

        return WaitForSingleObject(handle, 0) switch
        {
            0 => true,
            WaitTimeout => false,
            _ => throw new InstallException("INSTALL_PROCESS_WAIT_FAILED", Marshal.GetLastPInvokeError()),
        };
    }

    internal async Task<bool> HasExitedAsync(CancellationToken cancellation) =>
        handle is null && creationTime is not null
            ? await GetCreationTimeAsync(Pid, cancellation) != creationTime
            : HasExitedWithoutCim();

    internal static Task<long?> GetCreationTimeAsync(uint pid, CancellationToken cancellation = default) =>
        GetCreationTimeAsync(pid, TimeSpan.FromSeconds(5), cancellation);

    internal static async Task<long?> GetCreationTimeAsync(uint pid, TimeSpan budget, CancellationToken cancellation = default)
    {
        string script = FormattableString.Invariant($$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $WarningPreference = 'SilentlyContinue'
            $InformationPreference = 'SilentlyContinue'
            try {
                $instance = CimCmdlets\Get-CimInstance -ClassName Win32_Process -Property ProcessId,CreationDate -Filter 'ProcessId = {{pid}}' -OperationTimeoutSec 2
                if ($null -eq $instance) { [Console]::WriteLine('ABSENT') }
                elseif ($instance -is [array] -or $instance.ProcessId -ne {{pid}} -or $null -eq $instance.CreationDate) { exit 1 }
                else {
                    $time = ([DateTime]$instance.CreationDate).ToUniversalTime().ToFileTimeUtc()
                    [Console]::WriteLine($time.ToString([Globalization.CultureInfo]::InvariantCulture))
                }
            } catch { exit 1 }
            """);
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            start.ArgumentList.Add(argument);
        }

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(budget);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using Process process = Process.Start(start) ?? throw new InstallException("INSTALL_PROCESS_CIM_UNAVAILABLE");
            SafeProcessHandle child = process.SafeHandle;
            try
            {
                char[] output = new char[MaximumResponseChars];
                char[] diagnostic = new char[MaximumResponseChars];
                Task<int> readOutput = process.StandardOutput.ReadBlockAsync(output.AsMemory(), deadline.Token).AsTask();
                Task<int> readDiagnostic = process.StandardError.ReadBlockAsync(diagnostic.AsMemory(), deadline.Token).AsTask();
                int[] lengths = await Task.WhenAll(readOutput, readDiagnostic).WaitAsync(deadline.Token);
                uint wait;
                while ((wait = WaitForSingleObject(child, 0)) == WaitTimeout)
                {
                    await Task.Delay(20, deadline.Token);
                }

                deadline.Token.ThrowIfCancellationRequested();
                if (wait != 0 || GetExitCodeProcess(child, out uint status) == 0)
                {
                    throw new InstallException("INSTALL_PROCESS_CIM_UNAVAILABLE", Marshal.GetLastPInvokeError());
                }

                // A short read reached EOF; a full buffer cannot be a valid response.
                if (status == 0 && lengths[1] == 0 && lengths[0] < output.Length)
                {
                    ReadOnlySpan<char> response = output.AsSpan(0, lengths[0]);
                    if (response.SequenceEqual("ABSENT\r\n"))
                    {
                        return null;
                    }

                    if (response.EndsWith("\r\n", StringComparison.Ordinal)
                        && long.TryParse(response[..^2], NumberStyles.None, CultureInfo.InvariantCulture, out long time) && time > 0)
                    {
                        return time;
                    }
                }
            }
            finally
            {
                if (WaitForSingleObject(child, 0) == WaitTimeout)
                {
                    process.Kill();
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new InstallException("INSTALL_PROCESS_CIM_TIMEOUT", 1460);
        }
        catch (Win32Exception error)
        {
            throw new InstallException("INSTALL_PROCESS_CIM_UNAVAILABLE", error.NativeErrorCode);
        }

        throw new InstallException("INSTALL_PROCESS_UNVERIFIED");
    }

    internal static bool HasOwnerServiceWorker(string ownerSid, Action<Exception> reportCleanup)
    {
        uint level = 1;
        const uint serviceSession = 0;
        if (EnumerateProcesses(0, ref level, serviceSession, out nint buffer, out uint count) == 0)
        {
            throw new InstallException("INSTALL_PROCESS_ENUMERATION_FAILED", Marshal.GetLastPInvokeError());
        }

        bool inspected = false;
        bool matched;
        InstallException? freeFailure = null;
        try
        {
            matched = FindMatch();
            inspected = true;
        }
        finally
        {
            if (buffer != 0 && FreeProcesses(WtsTypeProcessInfoLevel1, buffer, count) == 0)
            {
                freeFailure = new InstallException("INSTALL_PROCESS_ENUMERATION_FREE_FAILED", Marshal.GetLastPInvokeError());
                if (!inspected)
                {
                    reportCleanup(freeFailure);
                }
            }
        }

        return freeFailure is null ? matched : throw freeFailure;

        bool FindMatch()
        {
            if (level != 1 || count > 32768 || (buffer == 0 && count != 0))
            {
                throw new InstallException("INSTALL_PROCESS_ENUMERATION_UNVERIFIED");
            }

            var owner = new SecurityIdentifier(ownerSid);
            int size = Marshal.SizeOf<WtsProcess>();
            for (int i = 0; i < count; i++)
            {
                WtsProcess entry = Marshal.PtrToStructure<WtsProcess>(buffer + i * size);
                if (entry.SessionId != serviceSession || !string.Equals(
                    Marshal.PtrToStringUni(entry.Name), InstallPolicy.WorkerExe, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.UserSid == 0)
                {
                    throw new InstallException("INSTALL_PROCESS_ENUMERATION_UNVERIFIED");
                }

                if (owner.Equals(new SecurityIdentifier(entry.UserSid)))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public void Dispose() => handle?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsProcess
    {
        internal uint SessionId, Pid;
        internal nint Name, UserSid;
        internal uint Threads, Handles, PagefileUsage, PeakPagefileUsage, WorkingSetSize, PeakWorkingSetSize;
        internal long UserTime, KernelTime;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeWaitHandle OpenProcess(uint access, int inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeHandle process, uint milliseconds);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateProcessesExW", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int EnumerateProcesses(nint server, ref uint level, uint session, out nint processes, out uint count);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSFreeMemoryExW", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int FreeProcesses(uint level, nint processes, uint count);
}
