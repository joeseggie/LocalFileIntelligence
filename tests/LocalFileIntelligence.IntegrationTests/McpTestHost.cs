using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using LocalFileIntelligence.McpServer;
using ModelContextProtocol.Server;

namespace LocalFileIntelligence.IntegrationTests;

/// <summary>
/// Child-process entry point for MCP process tests. It serves one synthetic blocking method through the
/// production session command, or sends a Windows console break to another process.
/// </summary>
internal static class McpTestHost
{
    internal const string ServeArgument = "--mcp-test-host";
    internal const string SendBreakArgument = "--send-console-break";
    internal const string ConsoleChildArgument = "--console-child";
    internal const string ConsoleChildStarted = "CONSOLE_CHILD:";
    internal const string BlockingMethod = "lfi/test/block";
    internal const string Started = "BLOCK_STARTED";
    internal const string Cancelled = "BLOCK_CANCELLED";
    private const uint CtrlBreakEvent = 1;

    private static async Task<int> Main(string[] args)
    {
        if (args is [ServeArgument])
        {
            return await McpSessionCommand.RunProcessAsync([], Console.OpenStandardInput(), Console.OpenStandardOutput(),
                Console.Error, CancellationToken.None, AddBlockingHandler);
        }

        if (args is [SendBreakArgument, string processId] && OperatingSystem.IsWindows())
        {
            SendConsoleBreak(uint.Parse(processId, CultureInfo.InvariantCulture));
            return 0;
        }

        if (args is [ConsoleChildArgument, string executable] && OperatingSystem.IsWindows())
        {
            return await RunConsoleChildAsync(executable);
        }

        return 2;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<int> RunConsoleChildAsync(string executable)
    {
        // Capture the redirected pipes before AllocConsole replaces the process's standard handles.
        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        using Stream error = Console.OpenStandardError();
        FreeConsole();
        if (!AllocConsole())
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not allocate the test console.");
        }

        using CancellationTokenSource stop = new();
        using Process child = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNewProcessGroup = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("The console child did not launch.");
        try
        {
            byte[] marker = System.Text.Encoding.UTF8.GetBytes(ConsoleChildStarted +
                child.Id.ToString(CultureInfo.InvariantCulture) + "\n");
            await error.WriteAsync(marker);
            await error.FlushAsync();
            Task forwarding = ForwardInputAsync();
            Task stdout = child.StandardOutput.BaseStream.CopyToAsync(output);
            Task stderr = child.StandardError.BaseStream.CopyToAsync(error);
            await child.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            await stop.CancelAsync();
            // A redirected console read may ignore cancellation; process exit closes that read.
            _ = forwarding.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return child.ExitCode;
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            await child.WaitForExitAsync();
            FreeConsole();
        }

        async Task ForwardInputAsync()
        {
            await input.CopyToAsync(child.StandardInput.BaseStream, stop.Token);
            child.StandardInput.Close();
        }
    }

    private static void AddBlockingHandler(McpServerOptions options)
    {
#pragma warning disable MCPEXP002
        options.RequestHandlers =
        [
            new McpServerRequestHandler
            {
                Method = BlockingMethod,
                Handler = async (_, token) =>
                {
                    await Console.Error.WriteLineAsync(Started);
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        await Console.Error.WriteLineAsync(Cancelled);
                        throw;
                    }

                    return (JsonNode?)null;
                },
            },
        ];
#pragma warning restore MCPEXP002
    }

    [SupportedOSPlatform("windows")]
    private static void SendConsoleBreak(uint processGroup)
    {
        // Move to the target's console; this process is outside its group and does not receive the event.
        FreeConsole();
        if (!AttachConsole(processGroup) || !GenerateConsoleCtrlEvent(CtrlBreakEvent, processGroup))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not send the console break.");
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);
}
