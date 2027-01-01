using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using SQLitePCL;
using static LocalFileIntelligence.IntegrationTests.NamedPipeAuthorizationTests;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task ForegroundSearchUsesContentConsentAndLiveShareFriendlyFileEvidence()
    {
        const string queryText = "violet synthetic needle";
        const string source = queryText + " <not markup>";
        const string name = "synthetic-search-leaf.txt";
        string selected = CreateDirectory("synthetic-content");
        long allowed, metadata, offline, disabled, hidden, file;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var root = await AddSearchRootAsync(seed, selected);
            allowed = root.Id;
            file = await ContentSearchFixture.AddVerifiedFileAsync(seed, root, name, source);
            var metadataOnly = await AddSearchRootAsync(seed, CreateDirectory("synthetic-metadata-only"));
            metadata = metadataOnly.Id;
            await ContentSearchFixture.AddVerifiedFileAsync(seed, metadataOnly, "synthetic-hidden.txt", "metadataexclusive");
            offline = (await AddSearchRootAsync(seed, CreateDirectory("synthetic-content-offline"), IndexRootStatus.Offline)).Id;
            disabled = (await EnrollAsync(new(seed), CreateDirectory("synthetic-content-disabled"), enabled: false)).Id;
            hidden = (await AddSearchRootAsync(seed, CreateDirectory("synthetic-content-ungranted"))).Id;
            await SeedBrowseGrantsAsync(seed, (allowed, true), (metadata, false), (offline, true), (disabled, false));
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { live.SetResult(factory); return Task.CompletedTask; },
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: instance, Transport: new(Bound: bound.SetResult))));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await started.Task.WaitAsync(stop.Token);
            ISearchReader desktop = new DirectoryExplorerReader(() => new(owner, IpcEndpoint.Query, instance, self.SafeHandle, ReadFixtureCapability));
            var files = await desktop.SearchFilesAsync(new()
            {
                Query = "search-leaf",
                RootIds = [allowed],
                Extensions = [".TXT"],
            }, stop.Token);
            Assert.Equal(ExplorerReadState.Ready, files.State);
            var sourceFile = Assert.Single(Assert.IsType<SearchFilesResult>(files.Value).Entries);
            var contents = await desktop.SearchContentAsync(new() { Query = queryText, RootIds = [allowed] }, stop.Token);
            Assert.Equal(ExplorerReadState.Ready, contents.State);
            var sourceText = Assert.Single(Assert.IsType<SearchContentResult>(contents.Value).Matches);
            Assert.Equal((allowed, file, name, sourceFile.Revision), (sourceText.RootId, sourceText.FileId, sourceText.RelativePath, sourceText.Revision));
            Assert.Equal((file, source), (sourceFile.FileId, sourceText.Excerpt));
            var denied = await desktop.SearchContentAsync(new() { Query = queryText, RootIds = [metadata] }, stop.Token);
            Assert.Equal(ExplorerReadState.AccessDenied, denied.State);
            Assert.NotNull(denied.CorrelationId);

            string path = Path.Combine(selected, name);
            using (FileStream compatibleWriter = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                using var legacy = NewClient(names, IpcEndpoint.Query);
                IpcProtocolVersion v1 = new(1, 0);
                await legacy.ConnectAsync(stop.Token);
                await OpenAsync(legacy, IpcEndpoint.Query, stop.Token, v1, v1);
                Guid legacyId = await SendAsync(legacy, QueryOperations.SearchContent, new SearchContentRequest
                { Query = queryText, RootIds = [allowed] }, stop.Token, v1);
                var legacyReply = await ReplyAsync<SearchContentResult>(legacy, IpcEndpoint.Query, QueryOperations.SearchContent,
                    legacyId, stop.Token);
                Assert.Equal(v1, legacyReply.ProtocolVersion);
                var legacyPage = Assert.IsType<SearchContentResult>(legacyReply.Result);
                Assert.False(legacyPage.Partial);
                Assert.True(legacyPage.Untrusted);
                var hit = Assert.Single(legacyPage.Matches);
                Assert.Equal((file, allowed, name, source), (hit.FileId, hit.RootId, hit.RelativePath, hit.Excerpt));
            }

            using var query = await OpenSearchClientAsync(names, stop.Token);
            var request = new SearchContentRequest { Query = queryText, RootIds = [allowed] };
            Assert.Equal(file, Assert.Single((await SearchPageAsync(query, request, stop.Token)).Matches).FileId);
            using (FileStream conflictingWriter = new(path, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                var locked = await SearchPageAsync(query, request, stop.Token);
                Assert.True(locked.Partial);
                Assert.Empty(locked.Matches);
            }

            DateTime indexedMtime = File.GetLastWriteTimeUtc(path);
            await File.WriteAllTextAsync(path, source.Replace("violet", "orange", StringComparison.Ordinal), stop.Token);
            File.SetLastWriteTimeUtc(path, indexedMtime);
            var changed = await SearchPageAsync(query, request, stop.Token);
            Assert.True(changed.Partial);
            Assert.Empty(changed.Matches);

            File.Move(path, path + ".replacement-fixture");
            await File.WriteAllTextAsync(path, source, stop.Token);
            var stale = await SearchPageAsync(query, request, stop.Token);
            Assert.True(stale.Partial);
            Assert.Empty(stale.Matches);

            Assert.Empty((await SearchPageAsync(query, new() { Query = "metadataexclusive" }, stop.Token)).Matches);
            await AssertFailureAsync(new() { Query = queryText, RootIds = [disabled, hidden] }, IpcErrorCodes.RootNotFound);
            await AssertFailureAsync(new() { Query = queryText, RootIds = [metadata, disabled] }, IpcErrorCodes.RootDisabled);
            await AssertFailureAsync(new() { Query = queryText, RootIds = [offline, metadata] }, IpcErrorCodes.AccessDenied);
            await AssertFailureAsync(new() { Query = queryText, RootIds = [allowed, offline] }, IpcErrorCodes.ServiceUnavailable);

            string tooMany = string.Join(' ', Enumerable.Range(0, 33).Select(i => $"synthetic{i}"));
            Assert.Empty((await SearchPageAsync(query, new()
            { Query = tooMany[..tooMany.LastIndexOf(' ')], RootIds = [allowed] }, stop.Token)).Matches);
            await AssertFailureAsync(new() { Query = tooMany, RootIds = [allowed] }, IpcErrorCodes.SizeLimitExceeded);
            await AssertFailureAsync(new() { Query = tooMany, RootIds = [metadata] }, IpcErrorCodes.AccessDenied);
            var store = await live.Task.WaitAsync(stop.Token);
            await ExecuteAsync(store, "UPDATE client_root_grants SET allow_content=0;");
            var empty = await SearchPageAsync(query, new() { Query = tooMany }, stop.Token);
            Assert.Empty(empty.Matches);
            Assert.Equal(0, empty.IndexRevision);
            Assert.False(empty.Partial);

            using var control = NewClient(names, IpcEndpoint.Control);
            await control.ConnectAsync(stop.Token);
            await OpenAsync(control, IpcEndpoint.Control, stop.Token);
            await AssertBrowseErrorAsync(control, IpcEndpoint.Control,
                await SendAsync(control, QueryOperations.SearchContent, request, stop.Token),
                IpcErrorCodes.UnknownOperation, false, stop.Token);

            async Task AssertFailureAsync(SearchContentRequest input, string code)
            {
                var ipcError = await ErrorAsync(query, IpcEndpoint.Query,
                    await SendAsync(query, QueryOperations.SearchContent, input, stop.Token), stop.Token);
                Assert.Equal(code, ipcError.Code);
                Assert.False(ipcError.Retryable);
                AssertRedacted(ipcError.Message, queryText);
                AssertRedacted(ipcError.Message, selected);
            }
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        foreach (string log in ReadDiagnostics(Data).Select(static record => record.GetRawText())
            .Append(output.ToString()).Append(error.ToString()))
        {
            AssertRedacted(log, queryText);
            AssertRedacted(log, name);
            AssertRedacted(log, "<not markup>");
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NarrowingAContributingRootWithholdsTheEntireSearchPage(bool afterEncoding)
    {
        long rankedRoot, returnedRoot;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var hits = await AddSearchRootAsync(seed, CreateDirectory("synthetic-search-hits"));
            returnedRoot = hits.Id;
            await ContentSearchFixture.AddVerifiedFileAsync(seed, hits, "hit.txt", "synthetic needle");
            var statistics = await AddSearchRootAsync(seed, CreateDirectory("synthetic-search-statistics"));
            rankedRoot = statistics.Id;
            await ContentSearchFixture.AddVerifiedFileAsync(seed, statistics, "other.txt", "independent vocabulary only");
            await SeedBrowseGrantsAsync(seed, (returnedRoot, true), (rankedRoot, true));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource reachedLeaf = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim proceed = new();
        int fenced = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { live.SetResult(factory); return Task.CompletedTask; },
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult),
                DecorateContentProbe: inner => (root, chain, token) =>
                {
                    if (chain.Count != 0 && reachedLeaf.TrySetResult() && !afterEncoding)
                    {
                        Assert.True(proceed.Wait(TestTimeout, token));
                    }

                    return inner(root, chain, token);
                },
                DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync, async (credential, token) =>
                {
                    if (afterEncoding && reachedLeaf.Task.IsCompleted && Interlocked.Exchange(ref fenced, 1) == 0)
                    {
                        await ExecuteAsync(await live.Task.WaitAsync(token),
                            "UPDATE client_root_grants SET allow_content=0 WHERE root_id=$root;", ("$root", rankedRoot));
                    }

                    return await reader.ReadCurrentGrantsAsync(credential, token);
                }))));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            using var query = await OpenSearchClientAsync(names, stop.Token);
            await started.Task.WaitAsync(stop.Token);
            SearchContentRequest request = new() { Query = "synthetic needle" };
            Guid pending = await SendAsync(query, QueryOperations.SearchContent, request, stop.Token);
            await reachedLeaf.Task.WaitAsync(stop.Token);
            if (!afterEncoding)
            {
                await ExecuteAsync(await live.Task.WaitAsync(stop.Token),
                    "DELETE FROM client_root_grants WHERE root_id=$root;", ("$root", rankedRoot));
                proceed.Set();
            }

            await AssertBrowseErrorAsync(query, IpcEndpoint.Query, pending, IpcErrorCodes.IndexBusy, true, stop.Token);
            using var retry = await OpenSearchClientAsync(names, stop.Token);
            Assert.Equal(returnedRoot, Assert.Single((await SearchPageAsync(retry, request, stop.Token)).Matches).RootId);
        }
        finally
        {
            proceed.Set();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    [WindowsFact]
    public async Task TwoRankingSnapshotsDoNotExhaustBrowseAndTheNextSearchFailsFast()
    {
        long rootId, fileId;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var root = await AddSearchRootAsync(seed, CreateDirectory("synthetic-search-admission"));
            rootId = root.Id;
            fileId = await ContentSearchFixture.AddVerifiedFileAsync(seed, root, "hit.txt", "synthetic");
            await SeedBrowseGrantsAsync(seed, (rootId, true));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int readers = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult), Clock: new TestClock(),
                SearchScoreCheckpoint: async (_, token) =>
                {
                    if (Interlocked.Increment(ref readers) == 2)
                    {
                        both.SetResult();
                    }

                    await proceed.Task.WaitAsync(token);
                })));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await started.Task.WaitAsync(stop.Token);
            using var one = await OpenSearchClientAsync(names, stop.Token);
            using var two = await OpenSearchClientAsync(names, stop.Token);
            using var browse = await OpenSearchClientAsync(names, stop.Token);
            var payload = new SearchContentRequest { Query = "synthetic" };
            Guid id1 = await SendAsync(one, QueryOperations.SearchContent, payload, stop.Token);
            Guid id2 = await SendAsync(two, QueryOperations.SearchContent, payload, stop.Token);
            await both.Task.WaitAsync(stop.Token);

            Guid list = await SendAsync(browse, QueryOperations.ListDirectory, new ListDirectoryRequest { RootId = rootId }, stop.Token);
            var reply = await ReplyAsync<ListDirectoryResult>(browse, IpcEndpoint.Query, QueryOperations.ListDirectory, list, stop.Token);
            Assert.Equal(fileId, Assert.Single(Assert.IsType<ListDirectoryResult>(reply.Result).Entries).FileId);
            Guid saturated = await SendAsync(browse, QueryOperations.SearchContent, payload, stop.Token);
            await AssertBrowseErrorAsync(browse, IpcEndpoint.Query, saturated, IpcErrorCodes.IndexBusy, true, stop.Token);
            Assert.Equal(2, Volatile.Read(ref readers));

            proceed.SetResult();
            foreach (var (client, id) in new[] { (one, id1), (two, id2) })
            {
                var page = await ReplyAsync<SearchContentResult>(client, IpcEndpoint.Query, QueryOperations.SearchContent, id, stop.Token);
                Assert.Equal(fileId, Assert.Single(Assert.IsType<SearchContentResult>(page.Result).Matches).FileId);
            }
        }
        finally
        {
            proceed.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerInterruptsActiveSearchRankingAndRemainsAvailable(bool disconnect)
    {
        long denseRoot, healthyRoot, healthyFile;
        using (var seed = await CreateMigratedAsync(Data))
        {
            denseRoot = (await AddSearchRootAsync(seed, CreateDirectory("synthetic-dense-ranking"))).Id;
            await ContentSearchFixture.AddBatchAsync(seed, denseRoot, 2_048, "dense synthetic text dense synthetic hit");
            var healthy = await AddSearchRootAsync(seed, CreateDirectory("synthetic-retry-ranking"));
            healthyRoot = healthy.Id;
            healthyFile = await ContentSearchFixture.AddVerifiedFileAsync(seed, healthy, "fixture.txt", "independent synthetic hit");
            await SeedBrowseGrantsAsync(seed, (denseRoot, true), (healthyRoot, true));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource insideScore = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource peerProbeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim resumeScore = new();
        int searchStarted = 0, checkpoints = 0;
        TimeSpan peerInterval = PipeServerTiming.Default.PeerProbe;
        TestClock clock = new()
        {
            TimerCreated = due =>
            {
                if (due == peerInterval && Volatile.Read(ref searchStarted) != 0)
                {
                    peerProbeReady.TrySetResult();
                }
            },
        };
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Clock: clock, Transport: new(Bound: bound.SetResult),
                DecorateContentProbe: inner => (root, chain, token) => root.Id == denseRoot && chain.Count != 0
                    ? new(BrowseProbeState.Verified, chain.Count) : inner(root, chain, token),
                SearchScoreCheckpoint: (connection, token) =>
                {
                    if (Interlocked.Increment(ref checkpoints) == 1)
                    {
                        sqlite3 handle = connection.Handle ?? throw new InvalidOperationException("Search fixture has no SQLite handle.");
                        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_set_authorizer(handle, (_, action, table, column, _, _) =>
                        {
                            // Statistics have finished; xColumnSize prepares this read inside the scoring auxiliary.
                            if (action == raw.SQLITE_READ && table == "file_contents_fts_docsize" && column == "sz"
                                && insideScore.TrySetResult())
                            {
                                bool interrupted = disconnect ? token.WaitHandle.WaitOne(TestTimeout)
                                    : resumeScore.Wait(TestTimeout) && token.IsCancellationRequested;
                                cancelled.TrySetResult(interrupted);
                            }

                            return raw.SQLITE_OK;
                        }, null));
                    }

                    return ValueTask.CompletedTask;
                })));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await started.Task.WaitAsync(stop.Token);
            using var query = await OpenSearchClientAsync(names, stop.Token);
            Volatile.Write(ref searchStarted, 1);
            Guid pending = await SendAsync(query, QueryOperations.SearchContent, new SearchContentRequest
            { Query = "dense", RootIds = [denseRoot] }, stop.Token);
            await insideScore.Task.WaitAsync(stop.Token);
            if (disconnect)
            {
                await peerProbeReady.Task.WaitAsync(stop.Token);
                query.Dispose();
                clock.Advance(peerInterval);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                resumeScore.Set();
                var reply = await ReplyAsync<SearchContentResult>(query, IpcEndpoint.Query, QueryOperations.SearchContent,
                    pending, stop.Token);
                Assert.Null(reply.Result);
                var denied = Assert.IsType<IpcError>(reply.Error);
                Assert.Equal(IpcErrorCodes.IndexBusy, denied.Code);
                Assert.True(denied.Retryable);
                Assert.NotEqual(Guid.Empty, denied.CorrelationId);
            }

            Assert.True(await cancelled.Task.WaitAsync(stop.Token));
            using var reconnected = disconnect ? await OpenSearchClientAsync(names, stop.Token) : null;
            var client = reconnected ?? query;
            Guid list = await SendAsync(client, QueryOperations.ListDirectory, new ListDirectoryRequest { RootId = healthyRoot }, stop.Token);
            var browse = await ReplyAsync<ListDirectoryResult>(client, IpcEndpoint.Query, QueryOperations.ListDirectory, list, stop.Token);
            Assert.Equal(healthyFile, Assert.Single(Assert.IsType<ListDirectoryResult>(browse.Result).Entries).FileId);
            Assert.Equal(healthyFile, Assert.Single((await SearchPageAsync(client, new()
            { Query = "independent", RootIds = [healthyRoot] }, stop.Token)).Matches).FileId);
            Assert.Equal(2, Volatile.Read(ref checkpoints));
        }
        finally
        {
            resumeScore.Set();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    [WindowsFact]
    public async Task AContentProbeThatOutlivesItsDeadlineDoesNotSendALatePage()
    {
        long rootId;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var root = await AddSearchRootAsync(seed, CreateDirectory("synthetic-search-deadline"));
            rootId = root.Id;
            await ContentSearchFixture.AddVerifiedFileAsync(seed, root, "hit.txt", "synthetic");
            await SeedBrowseGrantsAsync(seed, (rootId, true));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource inFlight = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim proceed = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        TestClock clock = new();
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Clock: clock, Transport: new(Bound: bound.SetResult),
                DecorateContentProbe: inner => (root, chain, token) =>
                {
                    if (chain.Count != 0 && inFlight.TrySetResult())
                    {
                        Assert.True(proceed.Wait(TestTimeout));
                        Assert.True(token.IsCancellationRequested);
                        drained.SetResult();
                        return new(BrowseProbeState.Verified, chain.Count);
                    }

                    return inner(root, chain, token);
                })));
        try
        {
            using var query = await OpenSearchClientAsync(await bound.Task.WaitAsync(stop.Token), stop.Token);
            await started.Task.WaitAsync(stop.Token);
            var request = new SearchContentRequest { Query = "synthetic" };
            Guid pending = await SendAsync(query, QueryOperations.SearchContent, request, stop.Token);
            await inFlight.Task.WaitAsync(stop.Token);
            clock.Advance(TimeSpan.FromSeconds(5));
            await AssertBrowseErrorAsync(query, IpcEndpoint.Query, pending, IpcErrorCodes.IndexBusy, true, stop.Token);

            Guid list = await SendAsync(query, QueryOperations.ListDirectory, new ListDirectoryRequest { RootId = rootId }, stop.Token);
            var browse = await ReplyAsync<ListDirectoryResult>(query, IpcEndpoint.Query, QueryOperations.ListDirectory, list, stop.Token);
            Assert.Single(Assert.IsType<ListDirectoryResult>(browse.Result).Entries);
            proceed.Set();
            await drained.Task.WaitAsync(stop.Token);
            Assert.Single((await SearchPageAsync(query, request, stop.Token)).Matches);
        }
        finally
        {
            proceed.Set();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    private static async Task<IndexRoot> AddSearchRootAsync(SqliteConnectionFactory store, string path,
        IndexRootStatus status = IndexRootStatus.Paused)
    {
        SqliteIndexRootRepository roots = new(store);
        var root = await EnrollAsync(roots, path);
        return Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(root.Id, true, status, DateTimeOffset.UtcNow));
    }

    private static async Task<NamedPipeClientStream> OpenSearchClientAsync(PipeNames names, CancellationToken token)
    {
        var client = NewClient(names, IpcEndpoint.Query);
        try
        {
            await client.ConnectAsync(token);
            await OpenAsync(client, IpcEndpoint.Query, token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<SearchContentResult> SearchPageAsync(Stream query, SearchContentRequest request, CancellationToken token)
    {
        Guid id = await SendAsync(query, QueryOperations.SearchContent, request, token);
        var reply = await ReplyAsync<SearchContentResult>(query, IpcEndpoint.Query, QueryOperations.SearchContent, id, token);
        Assert.Null(reply.Error);
        return Assert.IsType<SearchContentResult>(reply.Result);
    }
}
