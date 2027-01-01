using LocalFileIntelligence.McpServer;
using ModelContextProtocol.Server;

using CancellationTokenSource stop = new();
Lock signalGate = new();
Task? stopCompletion = null;
ConsoleCancelEventHandler cancel = (_, eventArgs) =>
{
    lock (signalGate)
    {
        if (stopCompletion is null)
        {
            stopCompletion = stop.CancelAsync();
            eventArgs.Cancel = true;
        }
    }
};
Console.CancelKeyPress += cancel;
try
{
    return await McpSessionCommand.RunProcessAsync(args, static () => new StdioServerTransport(McpSessionCommand.ServerName),
        Console.Error, stop.Token);
}
finally
{
    Console.CancelKeyPress -= cancel;
    Task completion;
    lock (signalGate)
    {
        // A queued signal must not start cancellation after this scope begins disposing the source.
        completion = stopCompletion ??= Task.CompletedTask;
    }

    await completion;
}
