using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Ipc;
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
    public async Task ForegroundBrowseVerifiesIndexedSiblingsAndConcealsUnavailableEntries()
    {
        string selected = CreateDirectory("synthetic-browser");
        string siblings = Directory.CreateDirectory(Path.Combine(selected, "Children")).FullName;
        string empty = Directory.CreateDirectory(Path.Combine(selected, "Data~1")).FullName;
        string excluded = Path.Combine(siblings, "omit.txt");
        string offline = CreateDirectory("synthetic-offline");
        string other = CreateDirectory("synthetic-ungranted");
        foreach (string file in new[] { "apple.txt", "Bravo.txt", "charlie.txt", "omit.txt" })
        {
            string path = Path.Combine(siblings, file);
            await File.WriteAllTextAsync(path, "synthetic");
            WindowsEnrolledTreeReaderTests.PrimeHashFixture(path);
        }

        await File.WriteAllTextAsync(Path.Combine(other, "private-synthetic.txt"), "synthetic");
        long browsable, disconnected, ungranted, disabled;
        using (var seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            var root = await EnrollAsync(roots, selected);
            browsable = root.Id;
            await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new(@"Children\omit.txt", false)], DateTimeOffset.UtcNow);
            disconnected = (await EnrollAsync(roots, offline)).Id;
            ungranted = (await EnrollAsync(roots, other)).Id;
            disabled = (await EnrollAsync(roots, CreateDirectory("synthetic-disabled"), enabled: false)).Id;
            await SeedBrowseGrantsAsync(seed, (browsable, true), (disconnected, false), (disabled, false));
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        Directory.Move(offline, offline + "-moved");
        TaskCompletionSource indexed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ReconcileEnqueueOutcome> armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource addedIndexed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WatchingProbe watchProbe = new();
        WindowsEnrolledTreeReaderTests.StableFileChangeTimes changeTimes = new();
        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => indexed.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { live.SetResult(factory); return Task.CompletedTask; },
            IndexingClock: new TestClock(DateTimeOffset.UtcNow.AddHours(1)),
            Watching: new(DecorateFactory: watchProbe.Decorate, DecorateScheduler: inner => ObserveScheduling(inner, armed)),
            Reconciliation: new(Disabled: true),
            PathJobs: new(DecorateReader: _ => new WindowsVerifiedPathReader(WindowsDirectoryCursor.QueryNamedPage, readBasic: changeTimes.Read),
                Observe: observation =>
                {
                    if (observation is { Outcome: PathJobOutcome.HashVerified, Disposition: PathJobDisposition.Completed })
                    {
                        addedIndexed.TrySetResult();
                    }
                }),
            Ipc: new(NameSuffix: instance)));
        try
        {
            await indexed.Task.WaitAsync(stop.Token);
            var factory = await live.Task.WaitAsync(stop.Token);
            SqliteFileEntryRepository entries = new(factory);
            var privateEntry = Assert.IsType<FileEntry>(await entries.GetByPathAsync(ungranted, "private-synthetic.txt", stop.Token));
            await ExecuteAsync(factory, "UPDATE index_roots SET status = 'offline' WHERE id = $id;", ("$id", disconnected));
            PipeNames names = PipeNames.For(owner.Value, instance);
            DirectoryExplorerReader reader = new(() => new(owner, IpcEndpoint.Query, instance, self.SafeHandle, ReadFixtureCapability));

            var roots = Assert.IsType<ListIndexRootsResult>((await reader.RootsAsync(stop.Token)).Value).Roots;
            Assert.Collection(roots,
                first => { Assert.Equal(browsable, first.RootId); Assert.True(first.ContentAllowed); },
                second => { Assert.Equal(disconnected, second.RootId); Assert.Equal(RootStatus.Offline, second.Status); });

            ListDirectoryRequest request = new() { RootId = browsable, RelativePath = "cHiLdReN", Extensions = [".TXT", ".txt"] };
            var page = Assert.IsType<ListDirectoryResult>((await reader.PageAsync(request, stop.Token)).Value);
            Assert.Equal("Children", page.RelativePath);
            Assert.Equal(["apple.txt", "Bravo.txt", "charlie.txt"], page.Entries.Select(entry => entry.Name));
            Assert.False(page.Partial);
            Assert.Null(page.NextOffset);

            await ExecuteAsync(factory, "UPDATE index_roots SET index_revision = index_revision + 1 WHERE id = $id;", ("$id", browsable));
            Assert.Equal(ExplorerReadState.Busy, (await reader.PageAsync(new()
            {
                RootId = browsable,
                RelativePath = "Children",
                Offset = 1,
                ExpectedIndexRevision = page.IndexRevision,
            }, stop.Token)).State);
            var next = Assert.IsType<ListDirectoryResult>((await reader.PageAsync(new()
            {
                RootId = browsable,
                RelativePath = "Children",
                Offset = 1,
            }, stop.Token)).Value);
            Assert.True(next.IndexRevision > page.IndexRevision);
            Assert.Equal(["Bravo.txt", "charlie.txt"], next.Entries.Select(entry => entry.Name));

            var tree = Assert.IsType<GetDirectoryTreeResult>((await reader.TreeAsync(new() { RootId = browsable, Depth = 2 }, stop.Token)).Value);
            Assert.Equal([("Children", 1), ("Data~1", 1), (@"Children\apple.txt", 2), (@"Children\Bravo.txt", 2), (@"Children\charlie.txt", 2)],
                tree.Entries.Select(entry => (entry.RelativePath, entry.Depth)));
            Assert.False(tree.Truncated);
            var metadata = Assert.IsType<GetFileMetadataResult>((await reader.MetadataAsync(
                new() { FileId = page.Entries[1].FileId }, stop.Token)).Value);
            Assert.Equal(@"Children\Bravo.txt", metadata.RelativePath);
            Assert.Equal(9, metadata.SizeBytes);
            Assert.Null(metadata.Sha256);
            Assert.Equal(ExplorerReadState.EntryUnavailable, (await reader.MetadataAsync(new() { FileId = privateEntry.Id }, stop.Token)).State);
            Assert.Equal(ExplorerReadState.RootUnavailable, (await reader.PageAsync(new() { RootId = ungranted }, stop.Token)).State);
            Assert.Equal(ExplorerReadState.RootDisabled, (await reader.PageAsync(new() { RootId = disabled }, stop.Token)).State);
            Assert.Equal(ExplorerReadState.Unavailable, (await reader.PageAsync(new() { RootId = disconnected }, stop.Token)).State);
            Assert.Equal(ExplorerReadState.InvalidPath, (await reader.PageAsync(new() { RootId = browsable, RelativePath = @"..\x" }, stop.Token)).State);

            ObservedWatch watch = await watchProbe.GetWatchAsync(browsable);
            Assert.Equal(ReconcileEnqueueOutcome.Queued, await armed.Task.WaitAsync(stop.Token));
            const string added = "synthetic-added.txt";
            string addedPath = Path.Combine(selected, added);
            await File.WriteAllTextAsync(addedPath, "synthetic after close", stop.Token);
            changeTimes.Capture(addedPath);
            await watch.WaitForRecordAsync(RootWatchAction.Created, added);
            await addedIndexed.Task.WaitAsync(stop.Token);
            Assert.NotNull((await entries.GetByPathAsync(browsable, added, stop.Token))?.VolumeFileIdentity);

            var emptyPage = Assert.IsType<ListDirectoryResult>((await reader.PageAsync(new() { RootId = browsable, RelativePath = "data~1" },
                stop.Token)).Value);
            Assert.Empty(emptyPage.Entries);
            Assert.False(emptyPage.Partial);
            Directory.Move(empty, empty + "-moved");
            Assert.Equal(ExplorerReadState.EntryUnavailable,
                (await reader.PageAsync(new() { RootId = browsable, RelativePath = "Data~1" }, stop.Token)).State);

            using (var legacy = NewClient(names, IpcEndpoint.Query))
            {
                IpcProtocolVersion version = new(1, 0);
                await legacy.ConnectAsync(stop.Token);
                await OpenAsync(legacy, IpcEndpoint.Query, stop.Token, version, version);
                Guid id = await SendAsync(legacy, QueryOperations.ListDirectory, request, stop.Token, version);
                var legacyPage = await ReplyAsync<ListDirectoryResult>(legacy, IpcEndpoint.Query, QueryOperations.ListDirectory, id, stop.Token);
                Assert.Equal(version, legacyPage.ProtocolVersion);
                Assert.Equal(3, Assert.IsType<ListDirectoryResult>(legacyPage.Result).Entries.Count);
            }

            using (var query = NewClient(names, IpcEndpoint.Query))
            {
                await query.ConnectAsync(stop.Token);
                await OpenAsync(query, IpcEndpoint.Query, stop.Token);
                var check = stop.Token;
                await AssertUnavailableAsync(QueryOperations.ListIndexRoots, new ListIndexRootsRequest { IncludeDisabled = true });
                await AssertUnavailableAsync(QueryOperations.GetIndexStatus, new GetIndexStatusRequest());
                await AssertUnavailableAsync(QueryOperations.SearchFiles, new SearchFilesRequest { Query = "synthetic" });
                await AssertUnavailableAsync(QueryOperations.SearchContent, new SearchContentRequest { Query = "synthetic" });
                await AssertUnavailableAsync(QueryOperations.ReadFile, new ReadFileRequest { FileId = metadata.FileId });
                await AssertUnavailableAsync(QueryOperations.FindDuplicates, new FindDuplicatesRequest());
                await AssertUnavailableAsync(QueryOperations.GetRecentActivity, new GetRecentActivityRequest());

                async Task AssertUnavailableAsync<T>(string operation, T payload) where T : class =>
                    await AssertBrowseErrorAsync(query, IpcEndpoint.Query, await SendAsync(query, operation, payload, check),
                        IpcErrorCodes.ServiceUnavailable, false, check);
            }

            using (var control = NewClient(names, IpcEndpoint.Control))
            {
                await control.ConnectAsync(stop.Token);
                await OpenAsync(control, IpcEndpoint.Control, stop.Token);
                Guid status = await SendAsync(control, ControlOperations.GetDashboardStatus, new GetDashboardStatusRequest(), stop.Token);
                Assert.NotNull((await ReplyAsync<GetDashboardStatusResult>(control, IpcEndpoint.Control,
                    ControlOperations.GetDashboardStatus, status, stop.Token)).Result);
                Guid denied = await SendAsync(control, QueryOperations.ListDirectory, request, stop.Token);
                await AssertBrowseErrorAsync(control, IpcEndpoint.Control, denied, IpcErrorCodes.UnknownOperation, false, stop.Token);
            }

            Assert.True(File.Exists(excluded));
            Assert.False(host.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        AssertRedacted(error.ToString(), "private-synthetic.txt");
    }

    [WindowsTheory]
    [InlineData("content-downgrade")]
    [InlineData("grant-revocation")]
    [InlineData("root-disable")]
    public async Task RootPickerDoesNotBroadenAdmissionAndWithholdsAReplyWhenScopeNarrows(string change)
    {
        long visible, later;
        using (var seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            visible = (await EnrollAsync(roots, CreateDirectory("synthetic-visible"))).Id;
            later = (await EnrollAsync(roots, CreateDirectory("synthetic-later"), enabled: false)).Id;
            await SeedBrowseGrantsAsync(seed, (visible, false), (later, false));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { live.SetResult(factory); return Task.CompletedTask; },
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult),
                DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync, async (credential, token) =>
                {
                    if (Interlocked.Increment(ref reads) == 1)
                    {
                        var admitted = await reader.ReadCurrentGrantsAsync(credential, token);
                        var factory = await live.Task.WaitAsync(token);
                        await new SqliteIndexRootRepository(factory).UpdateStateAsync(later, true, IndexRootStatus.Pending, DateTimeOffset.UtcNow, token);
                        await ExecuteAsync(factory, "UPDATE client_root_grants SET allow_content = 1 WHERE root_id = $id;", ("$id", visible));
                        return admitted;
                    }

                    if (Volatile.Read(ref reads) == 4)
                    {
                        var factory = await live.Task.WaitAsync(token);
                        string sql = change switch
                        {
                            "content-downgrade" => "UPDATE client_root_grants SET allow_content = 0 WHERE root_id = $id;",
                            "grant-revocation" => "DELETE FROM client_root_grants WHERE root_id = $id;",
                            "root-disable" => "UPDATE index_roots SET enabled = 0 WHERE id = $id;",
                            _ => throw new InvalidOperationException("Unknown test scope change."),
                        };
                        await ExecuteAsync(factory, sql, ("$id", visible));
                    }

                    return await reader.ReadCurrentGrantsAsync(credential, token);
                }))));
        try
        {
            using var client = NewClient(await bound.Task.WaitAsync(stop.Token), IpcEndpoint.Query);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Query, stop.Token);
            Guid request = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            var reply = await ReplyAsync<ListIndexRootsResult>(client, IpcEndpoint.Query, QueryOperations.ListIndexRoots, request, stop.Token);
            QueryRoot root = Assert.Single(Assert.IsType<ListIndexRootsResult>(reply.Result).Roots);
            Assert.Equal(visible, root.RootId);
            Assert.False(root.ContentAllowed);

            request = await SendAsync(client, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            await AssertRejectionAsync(client, IpcEndpoint.Query, request, IpcErrorCodes.IndexBusy, true, stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    [WindowsFact]
    public async Task UndecodableBrowseRowReturnsARedactedNonRetryableFailure()
    {
        const string name = "synthetic-unreadable-browse.txt";
        long rootId;
        using (var seed = await CreateMigratedAsync(Data))
        {
            SqliteIndexRootRepository roots = new(seed);
            rootId = (await EnrollAsync(roots, CreateDirectory("synthetic-paused-browse"))).Id;
            await roots.UpdateStateAsync(rootId, true, IndexRootStatus.Paused, DateTimeOffset.UtcNow);
            await SeedBrowseGrantsAsync(seed, (rootId, false));
            await ExecuteAsync(seed, """
                INSERT INTO file_entries (root_id, relative_path, path_key, parent_path_key, name, entry_type, extension,
                    volume_file_identity, indexing_status, extraction_status, created_at_fs, modified_at_fs, last_seen_at)
                VALUES ($root, $name, 'SYNTHETIC-MISMATCH.TXT', '', $name, 'file', '.txt', 'identity', 'indexed', 'pending',
                    $time, $time, $time);
                """, ("$root", rootId), ("$name", name), ("$time", "2026-01-01T00:00:00.000Z"));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult))));
        Guid correlation;
        try
        {
            using var client = NewClient(await bound.Task.WaitAsync(stop.Token), IpcEndpoint.Query);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Query, stop.Token);
            Guid request = await SendAsync(client, QueryOperations.ListDirectory, new ListDirectoryRequest { RootId = rootId }, stop.Token);
            var reply = await ReplyAsync<ListDirectoryResult>(client, IpcEndpoint.Query, QueryOperations.ListDirectory, request, stop.Token);
            Assert.Null(reply.Result);
            IpcError failure = Assert.IsType<IpcError>(reply.Error);
            Assert.Equal(IpcErrorCodes.ServiceUnavailable, failure.Code);
            Assert.False(failure.Retryable);
            AssertRedacted(failure.Message, name);
            correlation = failure.CorrelationId;
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        var records = ReadDiagnostics(Data);
        var diagnostic = Assert.Single(records, record =>
            Code(record) == "IPC_REQUEST_FAILED" && record.GetProperty("correlation_id").GetGuid() == correlation);
        Assert.Equal("handler_failed", diagnostic.GetProperty("ipc_reason").GetString());
        Assert.All(records, record => AssertRedacted(record.GetRawText(), name));
        AssertRedacted(output.ToString() + error.ToString(), name);
    }

    [ShortNameFact]
    public async Task BrowseNativeProbeRequiresTheIndexedLongNameEvenWhenTheIdentityMatches()
    {
        string selected = CreateDirectory("synthetic-named-probe");
        const string longName = "synthetic directory long spelling";
        string child = Directory.CreateDirectory(Path.Combine(selected, longName)).FullName;
        string alias = Assert.IsType<string>(GetDistinctShortName(child));
        IndexRoot root;
        using (var seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        Assert.Equal(0, (await RunSinglePassAsync(Data)).Exit);
        using SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(Data);
        BrowseEntry indexed = Assert.IsType<BrowseEntry>(await new SqliteDirectoryBrowseReader(factory).ReadAsync(
            (snapshot, ct) => snapshot.ReadPathAsync(root.Id, longName.ToUpperInvariant(), ct), default));
        Assert.Equal(BrowseProbeState.Verified, WindowsBrowsePathVerifier.Verify(root, [Component(indexed)], default).State);
        Assert.Equal(BrowseProbeState.EntryUnavailable, WindowsBrowsePathVerifier.Verify(root,
            [Component(indexed with { Name = alias, Path = alias, Key = alias.ToUpperInvariant() })], default).State);
        Assert.Equal(BrowseProbeState.Verified, WindowsBrowsePathVerifier.Verify(root,
            [new(root.Id, longName, longName.ToUpperInvariant(), string.Empty, longName, IndexEntryType.Directory,
                null, null, TraversalOnly: true)], default).State);

        static BrowsePathComponent Component(BrowseEntry entry) =>
            new(entry.RootId, entry.Path, entry.Key, entry.ParentKey, entry.Name, entry.Type, entry.Identity, entry,
                TraversalOnly: false);
    }

    [WindowsFact]
    public void BrowseLongNameFilterDistinguishesLiteralTildeNamesFromShortNameMatches()
    {
        WindowsDirectoryRecord candidate = new("Synthetic Data", FileAttributes.Directory, 0, Guid.NewGuid());
        Assert.False(WindowsNamedPath.IsLongNameMatch(candidate, "SYNTHE~1"));
        Assert.True(WindowsNamedPath.IsLongNameMatch(candidate with { Name = "Data~1" }, "DATA~1"));
    }

    [WindowsFact]
    public async Task TimedOutNativeProbesKeepTheirPermitsWithoutBlockingRootSummaries()
    {
        long root;
        using (var seed = await CreateMigratedAsync(Data))
        {
            root = (await EnrollAsync(new(seed), CreateDirectory("synthetic-stalled"))).Id;
            await SeedBrowseGrantsAsync(seed, (root, false));
        }

        TestClock clock = new();
        TaskCompletionSource indexed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource bothUnblocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim unblock = new();
        int started = 0, finished = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(() => indexed.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(Ipc: new(
            NameSuffix: Guid.NewGuid(), Clock: clock, Transport: new(Bound: bound.SetResult),
            DecorateBrowseProbe: inner => (registration, chain, token) =>
            {
                int call = Interlocked.Increment(ref started);
                if (call > 2)
                {
                    return inner(registration, chain, token);
                }

                if (call == 2)
                {
                    bothStarted.SetResult();
                }

                Assert.True(unblock.Wait(TestTimeout));
                if (Interlocked.Increment(ref finished) == 2)
                {
                    bothUnblocked.SetResult();
                }

                return new(BrowseProbeState.Verified, chain.Count);
            })));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await indexed.Task.WaitAsync(stop.Token);
            using var first = NewClient(names, IpcEndpoint.Query);
            using var second = NewClient(names, IpcEndpoint.Query);
            using var available = NewClient(names, IpcEndpoint.Query);
            foreach (var client in new[] { first, second, available })
            {
                await client.ConnectAsync(stop.Token);
                await OpenAsync(client, IpcEndpoint.Query, stop.Token);
            }

            ListDirectoryRequest page = new() { RootId = root };
            Guid id1 = await SendAsync(first, QueryOperations.ListDirectory, page, stop.Token);
            Guid id2 = await SendAsync(second, QueryOperations.ListDirectory, page, stop.Token);
            await bothStarted.Task.WaitAsync(stop.Token);
            clock.Advance(TimeSpan.FromSeconds(5));
            await AssertBrowseErrorAsync(first, IpcEndpoint.Query, id1, IpcErrorCodes.IndexBusy, true, stop.Token);
            await AssertBrowseErrorAsync(second, IpcEndpoint.Query, id2, IpcErrorCodes.IndexBusy, true, stop.Token);
            first.Dispose();
            second.Dispose();
            Guid denied = await SendAsync(available, QueryOperations.ListDirectory, page, stop.Token);
            await AssertBrowseErrorAsync(available, IpcEndpoint.Query, denied, IpcErrorCodes.IndexBusy, true, stop.Token);
            Assert.Equal(2, Volatile.Read(ref started));
            Guid picker = await SendAsync(available, QueryOperations.ListIndexRoots, new ListIndexRootsRequest(), stop.Token);
            var reply = await ReplyAsync<ListIndexRootsResult>(available, IpcEndpoint.Query, QueryOperations.ListIndexRoots, picker, stop.Token);
            Assert.Equal(root, Assert.Single(Assert.IsType<ListIndexRootsResult>(reply.Result).Roots).RootId);

            unblock.Set();
            await bothUnblocked.Task.WaitAsync(stop.Token);
            while (true)
            {
                Guid retry = await SendAsync(available, QueryOperations.ListDirectory, page, stop.Token);
                var result = await ReplyAsync<ListDirectoryResult>(available, IpcEndpoint.Query, QueryOperations.ListDirectory, retry, stop.Token);
                if (result.Result is { } data)
                {
                    Assert.Empty(data.Entries);
                    break;
                }

                Assert.Equal(IpcErrorCodes.IndexBusy, Assert.IsType<IpcError>(result.Error).Code);
                await Task.Delay(TimeSpan.FromMilliseconds(10), stop.Token);
            }
        }
        finally
        {
            unblock.Set();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    private static async Task AssertBrowseErrorAsync(Stream stream, IpcEndpoint endpoint, Guid id, string code, bool retryable,
        CancellationToken token)
    {
        IpcError error = await ErrorAsync(stream, endpoint, id, token);
        Assert.Equal(code, error.Code);
        Assert.Equal(retryable, error.Retryable);
    }

    private static async Task SeedBrowseGrantsAsync(SqliteConnectionFactory factory, params (long Root, bool Content)[] grants)
    {
        await SeedCredentialAsync(factory, IpcEndpoint.Query);
        foreach (var (root, content) in grants)
        {
            await ExecuteAsync(factory, """
                INSERT INTO client_root_grants (client_id, root_id, allow_metadata, allow_content, granted_at)
                SELECT id, $root, 1, $content, '2026-01-01T00:00:00.000Z' FROM mcp_clients WHERE profile_id = $profile;
                """, ("$root", root), ("$content", content ? 1 : 0), ("$profile", QueryProfile));
        }
    }
}
