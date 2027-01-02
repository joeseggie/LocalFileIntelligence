using System.Reflection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SdkServer = ModelContextProtocol.Server.McpServer;

namespace LocalFileIntelligence.McpServer;

internal static class McpSessionCommand
{
    internal const string ServerName = "local-file-intelligence";

    internal static async Task<int> RunProcessAsync(
        IReadOnlyList<string> arguments, Stream input, Stream output, TextWriter error, CancellationToken cancellationToken,
        Action<McpServerOptions>? configure = null)
    {
        if (arguments.Count != 0)
        {
            await error.WriteLineAsync("USAGE_ERROR");
            return 2;
        }

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using BoundedInputStream boundedInput = new(input, stop);
        try
        {
            await using StreamServerTransport transport = new(boundedInput, output, ServerName);
            string version = typeof(McpSessionCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion ?? throw new InvalidOperationException("The MCP executable version is missing.");
            McpServerOptions options = new()
            {
                ProtocolVersion = "2025-11-25",
                ServerInfo = new Implementation { Name = ServerName, Version = version },
            };

            configure?.Invoke(options);

            await using SdkServer server = SdkServer.Create(transport, options);
            try
            {
                await server.RunAsync(stop.Token);
            }
            catch (OperationCanceledException) when (boundedInput.Rejected)
            {
                // Rejection cancels the session; it is reported as a failure below.
            }

            return boundedInput.Rejected ? await FailAsync(error) : 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !boundedInput.Rejected)
        {
            return 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or McpException or OperationCanceledException)
        {
            return await FailAsync(error);
        }
    }

    private static async Task<int> FailAsync(TextWriter error)
    {
        await error.WriteLineAsync("MCP_SESSION_FAILED");
        return 1;
    }
}
