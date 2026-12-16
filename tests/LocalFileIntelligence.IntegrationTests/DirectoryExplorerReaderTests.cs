using System.IO;
using System.Runtime.Versioning;
using System.Security.Principal;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class DirectoryExplorerReaderTests
{
    [WindowsFact]
    public async Task ConnectUnavailableIsReportedAsDisconnected()
    {
        SecurityIdentifier owner = new(WellKnownSidType.BuiltinUsersSid, null);
        PipeClientHooks hooks = new(ConnectPipe: static (_, _) =>
            Task.FromException(new IOException("synthetic endpoint unavailable")));
        DirectoryExplorerReader reader = new(() => new(owner, IpcEndpoint.Query, null, hooks));

        ExplorerReadResult<ListIndexRootsResult> result = await reader.RootsAsync(CancellationToken.None);

        Assert.Equal(ExplorerReadState.Disconnected, result.State);
        Assert.Null(result.Value);
    }
}
