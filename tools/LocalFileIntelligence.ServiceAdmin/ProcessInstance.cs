using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.ServiceAdmin;

[SupportedOSPlatform("windows")]
internal sealed class ProcessInstance(uint pid, SafeWaitHandle? handle, long? creationTime) : IDisposable
{
    internal uint Pid { get; } = pid;

    internal static ProcessInstance Capture(uint pid)
    {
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
        return error switch
        {
            87 => new(pid, null, null),
            5 => new(pid, null, GetCreationTime(pid)),
            _ => throw new InstallException("INSTALL_PROCESS_UNVERIFIED", error),
        };
    }

    internal bool HasExited(bool refreshCim = true)
    {
        if (handle is null)
        {
            return creationTime is null || (refreshCim && GetCreationTime(Pid) != creationTime);
        }

        return WaitForSingleObject(handle, 0) switch
        {
            0 => true,
            258 => false,
            _ => throw new InstallException("INSTALL_PROCESS_WAIT_FAILED", Marshal.GetLastPInvokeError()),
        };
    }

    private static long? GetCreationTime(uint pid)
    {
        string script = FormattableString.Invariant($$"""
            $ErrorActionPreference = 'Stop'
            try {
                $instance = CimCmdlets\Get-CimInstance -ClassName Win32_Process -Property ProcessId,CreationDate -Filter 'ProcessId = {{pid}}' -OperationTimeoutSec 2
                if ($null -eq $instance) { [Console]::WriteLine('ABSENT') }
                else { [Console]::WriteLine(([DateTime]$instance.CreationDate).ToUniversalTime().ToFileTimeUtc()) }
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

        try
        {
            using Process process = Process.Start(start) ?? throw new InstallException("INSTALL_PROCESS_CIM_UNAVAILABLE");
            Task<string?> output = process.StandardOutput.ReadLineAsync();
            Task<string?> diagnostic = process.StandardError.ReadLineAsync();
            if (!process.WaitForExit(4000))
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }

                throw new InstallException("INSTALL_PROCESS_CIM_TIMEOUT");
            }

            if (!Task.WaitAll([output, diagnostic], TimeSpan.FromSeconds(1)))
            {
                throw new InstallException("INSTALL_PROCESS_CIM_TIMEOUT");
            }

            if (process.ExitCode == 0 && diagnostic.Result is null && output.Result == "ABSENT")
            {
                return null;
            }

            if (process.ExitCode == 0 && diagnostic.Result is null
                && long.TryParse(output.Result, NumberStyles.None, CultureInfo.InvariantCulture, out long time) && time > 0)
            {
                return time;
            }
        }
        catch (Win32Exception error)
        {
            throw new InstallException("INSTALL_PROCESS_CIM_UNAVAILABLE", error.NativeErrorCode);
        }

        throw new InstallException("INSTALL_PROCESS_UNVERIFIED");
    }

    internal static bool AnyWorkerProcess()
    {
        Process[] processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(InstallPolicy.WorkerExe));
        foreach (Process process in processes)
        {
            process.Dispose();
        }

        return processes.Length != 0;
    }

    public void Dispose() => handle?.Dispose();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle OpenProcess(uint access, int inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle process, uint milliseconds);
}
