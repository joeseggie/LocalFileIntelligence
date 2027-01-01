using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.McpServer.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeClientTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task ForegroundMcpBridgeQueriesScopeAndCancelsPendingWork()
    {
        long allowed, ungranted, first, second;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var root = await AddSearchRootAsync(seed, CreateDirectory("synthetic-mcp-granted"));
            allowed = root.Id;
            first = await ContentSearchFixture.AddVerifiedFileAsync(seed, root, "mcp-example-a.txt", "synthetic");
            second = await ContentSearchFixture.AddVerifiedFileAsync(seed, root, "mcp-example-b.txt", "synthetic");
            var hidden = await AddSearchRootAsync(seed, CreateDirectory("synthetic-mcp-ungranted"));
            ungranted = hidden.Id;
            await ContentSearchFixture.AddVerifiedFileAsync(seed, hidden, "mcp-example-hidden.txt", "synthetic");
            await SeedBrowseGrantsAsync(seed, (allowed, false));
        }

        Guid instance = Guid.NewGuid();
        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource accepting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int pause = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(ready.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        using Process self = Process.GetCurrentProcess();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        McpQueryClient bridge = new(() => new(owner, IpcEndpoint.Query, instance, self.SafeHandle,
            (endpoint, _) => ValueTask.FromResult(Handshake(endpoint))));
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: instance, Transport: new(Bound: bound.SetResult, BeforeAccept: (endpoint, _) =>
            {
                if (endpoint == IpcEndpoint.Query && drained.Task.IsCompleted)
                {
                    accepting.TrySetResult();
                }

                return ValueTask.CompletedTask;
            }), MetadataReadCheckpoint: async token =>
            {
                if (Interlocked.Exchange(ref pause, 0) == 1)
                {
                    entered.SetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    finally
                    {
                        drained.SetResult();
                    }
                }
            })));
        try
        {
            await bound.Task.WaitAsync(stop.Token);
            await ready.Task.WaitAsync(stop.Token);
            JsonElement page = AssertBridgeOutput(await Search(new()
            {
                Query = "mcp-example",
                Extensions = [".TXT"],
                Limit = 1,
            }, stop.Token), isError: false).GetProperty("data");
            JsonElement entry = Assert.Single(page.GetProperty("entries").EnumerateArray());
            Assert.Equal(first, entry.GetProperty("fileId").GetInt64());
            Assert.Equal(allowed, entry.GetProperty("rootId").GetInt64());
            Assert.Equal("mcp-example-a.txt", entry.GetProperty("relativePath").GetString());
            Assert.True(page.GetProperty("untrusted").GetBoolean());
            Assert.False(page.GetProperty("partial").GetBoolean());
            int next = page.GetProperty("nextOffset").GetInt32();
            Assert.Equal(1, next);
            long revision = page.GetProperty("indexRevision").GetInt64();
            JsonElement continuation = AssertBridgeOutput(await Search(new()
            {
                Query = "mcp-example",
                Extensions = [".TXT"],
                Limit = 1,
                Offset = next,
                ExpectedIndexRevision = revision,
            }, stop.Token), isError: false).GetProperty("data");
            Assert.Equal(revision, continuation.GetProperty("indexRevision").GetInt64());
            Assert.Equal(second, Assert.Single(continuation.GetProperty("entries").EnumerateArray()).GetProperty("fileId").GetInt64());
            Assert.Equal(JsonValueKind.Null, continuation.GetProperty("nextOffset").ValueKind);

            foreach (long hidden in new[] { ungranted, long.MaxValue })
            {
                AssertBridgeError(await Search(new() { Query = "mcp-example", RootIds = [hidden] }, stop.Token),
                    IpcErrorCodes.RootNotFound, message: "The requested root is unavailable.");
            }

            using CancellationTokenSource caller = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            Volatile.Write(ref pause, 1);
            Task<McpQueryOutcome> pending = Search(new() { Query = "mcp-example-a" }, caller.Token);
            await entered.Task.WaitAsync(stop.Token);
            await caller.CancelAsync();
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(stop.Token));
            Assert.Equal(caller.Token, cancelled.CancellationToken);
            await accepting.Task.WaitAsync(TimeSpan.FromSeconds(5), stop.Token);

            JsonElement retry = AssertBridgeOutput(await Search(new() { Query = "mcp-example-b" }, stop.Token),
                isError: false).GetProperty("data");
            Assert.Equal(second, Assert.Single(retry.GetProperty("entries").EnumerateArray()).GetProperty("fileId").GetInt64());
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Task<McpQueryOutcome> Search(SearchFilesRequest request, CancellationToken token) =>
            bridge.QueryAsync<SearchFilesRequest, SearchFilesResult>(QueryOperations.SearchFiles, request, token);
    }
}
