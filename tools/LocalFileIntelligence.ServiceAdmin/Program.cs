using System.ComponentModel;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace LocalFileIntelligence.ServiceAdmin;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Guid attempt = default;
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !Environment.Is64BitProcess
                || RuntimeInformation.OSArchitecture != RuntimeInformation.ProcessArchitecture)
            {
                throw new InstallException("INSTALL_NATIVE_WINDOWS_11_REQUIRED");
            }

            if (args is not ["--apply", var operation, var user, var sid, var data, var id, ..]
                || args.Length is < 6 or > 7 || !InstallPolicy.IsStandardSid(sid) || !InstallPolicy.IsLiteralPath(data)
                || !Guid.TryParseExact(id, "D", out attempt) || attempt == Guid.Empty || id != attempt.ToString("D")
                || user.Length is 0 or > 20 || user.Any(c => char.IsControl(c) || c is '\\' or '/' or '"' or '@'))
            {
                throw new InstallException("INSTALL_ARGUMENT_INVALID");
            }

            VerifyOperator(sid);
            OperatorPrivileges.ReduceCurrentProcess();
            string exe = VerifyStaging();
            Target target = new(user, sid, data, exe, attempt);
            int seconds = 120;
            if (args.Length == 7 && (operation != "first-start"
                || !int.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                || seconds is < 30 or > 21600))
            {
                throw new InstallException("INSTALL_ARGUMENT_INVALID");
            }

            using CancellationTokenSource cancellation = new();
            ConsoleCancelEventHandler cancel = (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += cancel;
            try
            {
                return await Operator.RunAsync(operation, target, TimeSpan.FromSeconds(seconds), cancellation.Token);
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
            }
        }
        catch (InstallException error)
        {
            WriteFailure(error, attempt);
            return (error.Code, error.Status) switch
            {
                ("HOST_LEASE_BUSY", InstallPolicy.LeaseBusy) => InstallPolicy.LeaseBusy,
                (_, 1223) => 1223,
                (_, 1460) => 1460,
                _ => 1,
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"INSTALL_CANCELLED attempt={attempt:D}");
            return 1223;
        }
        catch (Exception error) when (IsOperationalFailure(error))
        {
            WriteFailure(error, attempt);
            return 1;
        }
    }

    internal static bool IsOperationalFailure(Exception error) =>
        error is InstallException or OperationCanceledException or IOException or UnauthorizedAccessException
            or SecurityException or IdentityNotMappedException or BadImageFormatException or DllNotFoundException
            or EntryPointNotFoundException or InvalidOperationException or ArgumentException or Win32Exception;

    internal static void WriteFailure(Exception error, Guid attempt, bool cleanup = false)
    {
        string code = error switch
        {
            InstallException install => install.Code,
            OperationCanceledException => "INSTALL_CANCELLED",
            _ => "INSTALL_OPERATION_FAILED",
        };
        int status = error switch
        {
            InstallException install => install.Status,
            OperationCanceledException => 1223,
            Win32Exception native => native.NativeErrorCode,
            _ => error.HResult,
        };
        string prefix = cleanup ? "INSTALL_CLEANUP_UNCONFIRMED " : "";
        Console.Error.WriteLine(FormattableString.Invariant($"{prefix}{code} attempt={attempt:D} status={status}"));
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyOperator(string sid)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || identity.User?.Value is not { } current || sid == current
            || !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            throw new InstallException("INSTALL_SEPARATE_ADMIN_REQUIRED");
        }
    }

    private static string VerifyStaging()
    {
        string directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), InstallPolicy.WorkerName);
        if (!string.Equals(directory, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InstallException("INSTALL_TRUSTED_STAGING_REQUIRED");
        }

        for (DirectoryInfo? part = new(directory); part is not null; part = part.Parent)
        {
            if ((part.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InstallException("INSTALL_TRUSTED_STAGING_REQUIRED");
            }
        }

        string exe = Path.Combine(directory, InstallPolicy.WorkerExe);
        if ((File.GetAttributes(exe) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InstallException("INSTALL_TRUSTED_STAGING_REQUIRED");
        }

        using PEReader pe = new(File.OpenRead(exe));
        Machine native = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => Machine.Amd64,
            Architecture.Arm64 => Machine.Arm64,
            _ => Machine.Unknown,
        };
        if (native == Machine.Unknown || pe.PEHeaders.CoffHeader.Machine != native)
        {
            throw new InstallException("INSTALL_APPHOST_ARCHITECTURE_MISMATCH");
        }

        return exe;
    }
}

internal readonly record struct Target(string User, string Sid, string Data, string Exe, Guid Attempt)
{
    internal string Account => Environment.MachineName + "\\" + User;
    internal string ProbeName => InstallPolicy.ProbePrefix + Attempt.ToString("D");
    internal string ProbeImage => InstallPolicy.ImagePath(Exe, Data, Sid, Attempt);
    internal string WorkerImage => InstallPolicy.ImagePath(Exe, Data, Sid);
}
