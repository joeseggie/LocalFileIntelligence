using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SdkServer = ModelContextProtocol.Server.McpServer;

namespace LocalFileIntelligence.McpServer;

internal static class McpSessionCommand
{
    internal const string ServerName = "local-file-intelligence";

    internal static async Task RunAsync(StreamServerTransport transport, CancellationToken cancellationToken)
    {
        string version = typeof(McpSessionCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? throw new InvalidOperationException("The MCP executable version is missing.");
        McpServerOptions options = new()
        {
            ProtocolVersion = "2025-11-25",
            ServerInfo = new Implementation { Name = ServerName, Version = version },
        };

        await using SdkServer server = SdkServer.Create(transport, options);
        await server.RunAsync(cancellationToken);
    }
}
