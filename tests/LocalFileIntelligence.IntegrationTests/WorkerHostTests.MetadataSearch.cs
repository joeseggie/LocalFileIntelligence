using System.Globalization;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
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
    public async Task ForegroundMetadataSearchScopesRevisionAndWithholdsTheEncodedPageOnRevocation()
    {
        const string needle = "private-metadata-needle";
        const string name = needle + "-one.txt";
        const string excerpt = "private-metadata-excerpt";
        string selected = CreateDirectory("private-metadata-root");
        long root, disabled, unknown, first, second;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var registered = await AddSearchRootAsync(seed, selected);
            root = registered.Id;
            first = await ContentSearchFixture.AddVerifiedFileAsync(seed, registered, name, excerpt);
            second = await ContentSearchFixture.AddVerifiedFileAsync(seed, registered, needle + "-two.txt", excerpt);
            disabled = (await EnrollAsync(new(seed), CreateDirectory("synthetic-disabled-metadata"), enabled: false)).Id;
            unknown = (await AddSearchRootAsync(seed, CreateDirectory("synthetic-ungranted-metadata"))).Id;
            await ContentSearchFixture.ExecuteAsync(seed, "UPDATE index_roots SET index_revision=100 WHERE id=$root;", ("$root", disabled));
            await SeedBrowseGrantsAsync(seed, (root, false), (disabled, false));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> live = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int revoke = 0, afterProbe = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { live.SetResult(factory); return Task.CompletedTask; },
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult),
                DecorateBrowseProbe: inner => (registration, chain, token) =>
                {
                    var result = inner(registration, chain, token);
                    if (chain.Count > 0 && Volatile.Read(ref revoke) != 0)
                    {
                        Volatile.Write(ref afterProbe, 1);
                    }

                    return result;
                },
                DecorateAuthorization: reader => new FixturePipeAuthorizationReader(reader.FindCredentialAsync, async (credential, token) =>
                {
                    if (Interlocked.Exchange(ref afterProbe, 0) != 0)
                    {
                        await ContentSearchFixture.ExecuteAsync(await live.Task.WaitAsync(token),
                            "DELETE FROM client_root_grants WHERE root_id=$root;", ("$root", root));
                    }

                    return await reader.ReadCurrentGrantsAsync(credential, token);
                }))));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await started.Task.WaitAsync(stop.Token);
            using var query = await OpenSearchClientAsync(names, stop.Token);
            var request = new SearchFilesRequest { Query = needle, Limit = 1, Extensions = [".TXT", ".privateExt"] };
            var page = await MetadataPageAsync(query, request, stop.Token);
            Assert.Equal(first, Assert.Single(page.Entries).FileId);
            Assert.Equal(1, page.NextOffset);
            Assert.False(page.Partial);
            Assert.Equal(page.IndexRevision, (await MetadataPageAsync(query, new()
            {
                Query = needle,
                RootIds = [root],
            }, stop.Token)).IndexRevision);
            await FailAsync(new() { Query = needle, RootIds = [root, disabled] }, IpcErrorCodes.RootDisabled);
            await FailAsync(new() { Query = needle, RootIds = [disabled, unknown] }, IpcErrorCodes.RootNotFound);
            Assert.Empty((await SearchPageAsync(query, new() { Query = excerpt }, stop.Token)).Matches);

            await ContentSearchFixture.ExecuteAsync(await live.Task.WaitAsync(stop.Token),
                "UPDATE index_roots SET index_revision=index_revision+1 WHERE id=$root;", ("$root", root));
            await FailAsync(new() { Query = needle, Offset = 1, ExpectedIndexRevision = page.IndexRevision },
                IpcErrorCodes.IndexBusy, retryable: true);
            var next = await MetadataPageAsync(query, new() { Query = needle, Offset = 1 }, stop.Token);
            Assert.Equal(second, Assert.Single(next.Entries).FileId);
            Assert.True(next.IndexRevision > page.IndexRevision);

            Volatile.Write(ref revoke, 1);
            await FailAsync(request, IpcErrorCodes.IndexBusy, retryable: true);
            using var fresh = await OpenSearchClientAsync(names, stop.Token);
            var empty = await MetadataPageAsync(fresh, request, stop.Token);
            Assert.Empty(empty.Entries);
            Assert.Null(empty.NextOffset);
            Assert.Equal(0, empty.IndexRevision);
            Assert.False(empty.Partial);
            await AssertBrowseErrorAsync(fresh, IpcEndpoint.Query,
                await SendAsync(fresh, QueryOperations.SearchFiles, new SearchFilesRequest
                { Query = needle, ExpectedIndexRevision = 1 }, stop.Token), IpcErrorCodes.IndexBusy, true, stop.Token);

            async Task FailAsync(SearchFilesRequest input, string code, bool retryable = false)
            {
                var failure = await ErrorAsync(query, IpcEndpoint.Query,
                    await SendAsync(query, QueryOperations.SearchFiles, input, stop.Token), stop.Token);
                Assert.Equal(code, failure.Code);
                Assert.Equal(retryable, failure.Retryable);
                AssertRedacted(failure.Message, needle, selected);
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
            AssertRedacted(log, name, excerpt);
            foreach (string privateValue in new[] { needle, ".privateExt", selected, "private-metadata-root", QueryProfile, QueryCapability })
            {
                Assert.DoesNotContain(privateValue, log, StringComparison.Ordinal);
            }
        }
    }

    [WindowsFact]
    public async Task ForegroundMetadataSearchOmitsOfflineRootsButIncludesTheirRevision()
    {
        const long offlineRevision = 47;
        long usable, offline, disabled, file;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var available = await AddSearchRootAsync(seed, CreateDirectory("synthetic-metadata-available"));
            usable = available.Id;
            file = await ContentSearchFixture.AddVerifiedFileAsync(seed, available, "z-match.txt", "synthetic");
            var unavailable = await AddSearchRootAsync(seed, CreateDirectory("synthetic-metadata-offline"), IndexRootStatus.Offline);
            offline = unavailable.Id;
            await MetadataSearchQueriesTests.AddMetadataEntryAsync(seed, offline, "a-match.txt");
            await ContentSearchFixture.ExecuteAsync(seed, "UPDATE index_roots SET index_revision=$revision WHERE id=$root;",
                ("$revision", offlineRevision), ("$root", offline));
            disabled = (await EnrollAsync(new(seed), CreateDirectory("synthetic-metadata-disabled"), enabled: false)).Id;
            await SeedBrowseGrantsAsync(seed, (usable, false), (offline, false), (disabled, false));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(started.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult))));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await started.Task.WaitAsync(stop.Token);
            using var query = await OpenSearchClientAsync(names, stop.Token);
            var explicitPage = await MetadataPageAsync(query, new() { Query = "match", RootIds = [usable] }, stop.Token);
            Assert.False(explicitPage.Partial);
            long expectedRevision = explicitPage.IndexRevision + offlineRevision;
            var aggregate = await MetadataPageAsync(query, new() { Query = "match", Limit = 1, ExpectedIndexRevision = expectedRevision },
                stop.Token);
            var hit = Assert.Single(aggregate.Entries);
            Assert.Equal((usable, file), (hit.RootId, hit.FileId));
            Assert.True(aggregate.Partial);
            Assert.Null(aggregate.NextOffset);
            Assert.Equal(expectedRevision, aggregate.IndexRevision);

            await FailAsync(new() { Query = "match", ExpectedIndexRevision = explicitPage.IndexRevision }, IpcErrorCodes.IndexBusy,
                retryable: true);
            await FailAsync(new() { Query = "match", RootIds = [usable, offline] }, IpcErrorCodes.ServiceUnavailable);
            await FailAsync(new() { Query = "match", RootIds = [offline, disabled] }, IpcErrorCodes.RootDisabled);

            async Task FailAsync(SearchFilesRequest request, string code, bool retryable = false) =>
                await AssertBrowseErrorAsync(query, IpcEndpoint.Query,
                    await SendAsync(query, QueryOperations.SearchFiles, request, stop.Token), code, retryable, stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    [WindowsFact]
    public async Task MetadataAndContentSearchSnapshotsLeaveCapacityForAQuerySessionAndBrowse()
    {
        long root, file;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var registered = await AddSearchRootAsync(seed, CreateDirectory("synthetic-search-readers"));
            root = registered.Id;
            file = await ContentSearchFixture.AddVerifiedFileAsync(seed, registered, "fixture.txt", "fixture terms");
            await SeedBrowseGrantsAsync(seed, (root, true));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ranks = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource metadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int rankingReaders = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(ready.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult), Clock: new TestClock(),
                SearchScoreCheckpoint: async (_, token) =>
                {
                    if (Interlocked.Increment(ref rankingReaders) == 2)
                    {
                        ranks.SetResult();
                    }

                    await release.Task.WaitAsync(token);
                },
                MetadataReadCheckpoint: async token =>
                {
                    metadata.TrySetResult();
                    await release.Task.WaitAsync(token);
                })));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await ready.Task.WaitAsync(stop.Token);
            using var first = await OpenSearchClientAsync(names, stop.Token);
            using var second = await OpenSearchClientAsync(names, stop.Token);
            using var third = await OpenSearchClientAsync(names, stop.Token);
            var content = new SearchContentRequest { Query = "fixture" };
            Guid firstId = await SendAsync(first, QueryOperations.SearchContent, content, stop.Token);
            Guid secondId = await SendAsync(second, QueryOperations.SearchContent, content, stop.Token);
            await ranks.Task.WaitAsync(stop.Token);
            var request = new SearchFilesRequest { Query = "fixture" };
            Guid thirdId = await SendAsync(third, QueryOperations.SearchFiles, request, stop.Token);
            await metadata.Task.WaitAsync(stop.Token);

            using var fourth = await OpenSearchClientAsync(names, stop.Token);
            Guid list = await SendAsync(fourth, QueryOperations.ListDirectory, new ListDirectoryRequest { RootId = root }, stop.Token);
            var browse = await ReplyAsync<ListDirectoryResult>(fourth, IpcEndpoint.Query, QueryOperations.ListDirectory, list, stop.Token);
            Assert.Equal(file, Assert.Single(Assert.IsType<ListDirectoryResult>(browse.Result).Entries).FileId);
            await AssertBrowseErrorAsync(fourth, IpcEndpoint.Query,
                await SendAsync(fourth, QueryOperations.SearchFiles, request, stop.Token), IpcErrorCodes.IndexBusy, true, stop.Token);

            release.SetResult();
            foreach (var (client, id) in new[] { (first, firstId), (second, secondId) })
            {
                var page = await ReplyAsync<SearchContentResult>(client, IpcEndpoint.Query, QueryOperations.SearchContent, id, stop.Token);
                Assert.Equal(file, Assert.Single(Assert.IsType<SearchContentResult>(page.Result).Matches).FileId);
            }

            var result = await ReplyAsync<SearchFilesResult>(third, IpcEndpoint.Query, QueryOperations.SearchFiles, thirdId, stop.Token);
            Assert.Equal(file, Assert.Single(Assert.IsType<SearchFilesResult>(result.Result).Entries).FileId);
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    [WindowsFact]
    public async Task ReplacementMetadataSearchIsBusyUntilTheCancelledRequestDrains()
    {
        long file;
        using (var seed = await CreateMigratedAsync(Data))
        {
            var root = await AddSearchRootAsync(seed, CreateDirectory("synthetic-metadata-cancel"));
            file = await ContentSearchFixture.AddVerifiedFileAsync(seed, root, "replacement.txt", "synthetic");
            await SeedBrowseGrantsAsync(seed, (root.Id, false));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource inside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource acceptingAgain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int accepts = 0;
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(ready.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Transport: new(Bound: bound.SetResult, BeforeAccept: (endpoint, _) =>
            {
                if (endpoint == IpcEndpoint.Query && Interlocked.Increment(ref accepts) > 4)
                {
                    acceptingAgain.TrySetResult();
                }

                return ValueTask.CompletedTask;
            }),
                MetadataReadCheckpoint: async token =>
                {
                    if (inside.TrySetResult())
                    {
                        using var observe = token.Register(() => cancelled.TrySetResult());
                        await release.Task.WaitAsync(stop.Token);
                    }

                    token.ThrowIfCancellationRequested();
                })));
        try
        {
            PipeNames names = await bound.Task.WaitAsync(stop.Token);
            await ready.Task.WaitAsync(stop.Token);
            using var first = await OpenSearchClientAsync(names, stop.Token);
            var request = new SearchFilesRequest { Query = "replacement" };
            await SendAsync(first, QueryOperations.SearchFiles, request, stop.Token);
            await inside.Task.WaitAsync(stop.Token);
            first.Dispose();
            await cancelled.Task.WaitAsync(stop.Token);

            using var replacement = await OpenSearchClientAsync(names, stop.Token);
            await AssertBrowseErrorAsync(replacement, IpcEndpoint.Query,
                await SendAsync(replacement, QueryOperations.SearchFiles, request, stop.Token), IpcErrorCodes.IndexBusy, true, stop.Token);
            release.SetResult();
            await acceptingAgain.Task.WaitAsync(stop.Token);
            Assert.Equal(file, Assert.Single((await MetadataPageAsync(replacement, request, stop.Token)).Entries).FileId);
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }

    private static async Task<SearchFilesResult> MetadataPageAsync(Stream query, SearchFilesRequest request, CancellationToken token)
    {
        Guid id = await SendAsync(query, QueryOperations.SearchFiles, request, token);
        var reply = await ReplyAsync<SearchFilesResult>(query, IpcEndpoint.Query, QueryOperations.SearchFiles, id, token);
        Assert.Null(reply.Error);
        return Assert.IsType<SearchFilesResult>(reply.Result);
    }
}
