using LocalFileIntelligence.McpServer;
using ModelContextProtocol;
using ModelContextProtocol.Server;

if (args.Length != 0)
{
    Console.Error.WriteLine("USAGE_ERROR");
    return 2;
}

using CancellationTokenSource stop = new();
ConsoleCancelEventHandler cancel = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};
Console.CancelKeyPress += cancel;
try
{
    await using StdioServerTransport transport = new(McpSessionCommand.ServerName);
    await McpSessionCommand.RunAsync(transport, stop.Token);
    return 0;
}
catch (OperationCanceledException error) when (error.CancellationToken == stop.Token && stop.IsCancellationRequested)
{
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
    or McpException or OperationCanceledException)
{
    Console.Error.WriteLine("MCP_SESSION_FAILED");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancel;
}
