using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.ServiceAdmin;
using LocalFileIntelligence.WindowsService;

namespace LocalFileIntelligence.IntegrationTests;

[CollectionDefinition(nameof(ScmRunbookCollection), DisableParallelization = true)]
public sealed class ScmRunbookCollection;

[Collection(nameof(ScmRunbookCollection))]
public sealed class ScmRunbookTests
{
    // This verifies the scripts, not PowerShell startup speed on a hosted runner.
    private static readonly TimeSpan FixtureBudget = TimeSpan.FromSeconds(30);
    private const string Exe = @"C:\Program Files\LocalFileIntelligence\LocalFileIntelligence.WindowsService.exe";
    private const string Data = @"C:\Fixture Owner\AppData\Local\Local File Intelligence Data";
    private const string Sid = "S-1-5-21-111-222-333-1001";
    private const string Attempt = "12345678-9abc-4def-8012-3456789abcde";
    private const string Render = "Render-LocalFileIntelligenceInstall.ps1";
    private const string Manage = "Manage-LocalFileIntelligence.ps1";

    [Fact]
    public async Task RendererAndRunbookAgreeWithInstalledParserAndRejectUnsafeInput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (string file in new[] { Render, Manage })
        {
            Assert.All(File.ReadAllBytes(Fixture(file)), value => Assert.InRange(value, (byte)0, (byte)127));
        }

        // The PowerShell parser reads both scripts. Only the allowlisted renderer is ever executed.
        var parsed = await RunPowerShellAsync("-File", Fixture("ScmScriptAst.ps1"), "-Renderer", Fixture(Render), "-Executor", Fixture(Manage));
        Assert.True(parsed.Exit == 0, parsed.Error);

        var result = await RunPowerShellAsync("-Command",
            $"& '{Escape(Fixture(Render))}' -OwnerSid '{Sid}' -DataDirectory '{Data}' -ExePath '{Exe}' -AttemptId '{Attempt}' | ConvertTo-Json");
        Assert.True(result.Exit == 0, result.Error);
        Assert.Empty(result.Error);
        using JsonDocument document = JsonDocument.Parse(result.Output);
        JsonElement layout = document.RootElement;
        Assert.Equal(InstallPolicy.WorkerName, layout.GetProperty("PersistentName").GetString());
        Assert.Equal(InstallPolicy.WorkerName, WindowsPipeIdentity.ServiceName);
        Assert.Equal("LocalFileIntelligence-Validate-" + Attempt, layout.GetProperty("ValidationName").GetString());

        string runbook = File.ReadAllText(Fixture("windows-service.md"));
        string persistent = $"\"{Exe}\" --service --data-directory \"{Data}\" --owner-sid {Sid}";
        string probe = persistent + " --validate-installation " + Attempt;
        foreach ((string property, string image, Guid? attempt) in new[]
        {
            ("PersistentImagePath", persistent, (Guid?)null), ("ValidationImagePath", probe, Guid.Parse(Attempt)),
        })
        {
            Assert.Equal(image, layout.GetProperty(property).GetString());
            string template = image.Replace(Exe, "<exe>", StringComparison.Ordinal).Replace(Data, "<dir>", StringComparison.Ordinal)
                .Replace(Sid, "<SID>", StringComparison.Ordinal).Replace(Attempt, "<attempt-guid>", StringComparison.Ordinal);
            Assert.Contains(template, runbook, StringComparison.Ordinal);
            string[] arguments = SplitWindowsCommandLine(image);
            Assert.Equal(Exe, arguments[0]);
            Assert.Equal(new InstalledWorkerOptions(Data, Sid, attempt), InstalledWorkerOptions.Parse(arguments[1..]));
        }

        Assert.Equal(InstallPolicy.ImagePath(Exe, Data, Sid, Guid.Parse(Attempt)), probe);
        Assert.Null(InstalledWorkerOptions.Parse(SplitWindowsCommandLine($"\"{Exe}\" --service --data-directory \"{Data}\"")[1..]));

        foreach ((string data, string sid, string attempt, string code) in new[]
        {
            (Data + "\\", Sid, Attempt, "INSTALL_LITERAL_PATH_REQUIRED"),
            (Data + "\" --ignored", Sid, Attempt, "INSTALL_LITERAL_PATH_REQUIRED"),
            (Data, "", Attempt, "INSTALL_OWNER_SID_INVALID"),
            (Data, Sid, Guid.Empty.ToString("D"), "INSTALL_ATTEMPT_INVALID"),
        })
        {
            var invalid = await RunPowerShellAsync("-File", Fixture(Render),
                "-OwnerSid", sid, "-DataDirectory", data, "-ExePath", Exe, "-AttemptId", attempt);
            Assert.NotEqual(0, invalid.Exit);
            Assert.Empty(invalid.Output);
            Assert.Contains(code, invalid.Error, StringComparison.Ordinal);
        }
    }

    private static string Fixture(string file) => Path.Combine(AppContext.BaseDirectory, "Fixtures", file);

    private static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static async Task<(int Exit, string Output, string Error)> RunPowerShellAsync(params string[] args)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass" }.Concat(args))
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the script test.");
        using CancellationTokenSource deadline = new(FixtureBudget);
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Windows PowerShell did not finish the runbook fixture within {FixtureBudget}.", error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(FixtureBudget);
            }
        }
    }

    private static string[] SplitWindowsCommandLine(string commandLine)
    {
        nint argv = CommandLineToArgv(commandLine, out int argc);
        Assert.NotEqual(nint.Zero, argv);
        try
        {
            string[] arguments = new string[argc];
            for (int i = 0; i < arguments.Length; i++)
            {
                arguments[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))
                    ?? throw new InvalidDataException("Null fixture argument.");
            }

            return arguments;
        }
        finally
        {
            _ = LocalFree(argv);
        }
    }

    [DllImport("shell32.dll", EntryPoint = "CommandLineToArgvW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint CommandLineToArgv(string commandLine, out int argc);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LocalFree(nint memory);
}
