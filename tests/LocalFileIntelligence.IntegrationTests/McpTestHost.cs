using System.ComponentModel;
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

        return 2;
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
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);
}
