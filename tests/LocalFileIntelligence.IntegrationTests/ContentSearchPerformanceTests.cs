using System.Diagnostics;
using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using Xunit.Abstractions;
using static LocalFileIntelligence.IntegrationTests.ContentSearchFixture;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ContentSearchPerformanceTests(ITestOutputHelper output)
{
    [SearchPerformanceFact]
    [SupportedOSPlatform("windows")]
    public async Task MeasureContentSearchOnSyntheticStore()
    {
        using ContentSearchFixture fixture = new();
        using var store = await fixture.OpenAsync();
        string selected = Directory.CreateDirectory(Path.Combine(fixture.Path, "synthetic-root")).FullName;
        var repository = new SqliteIndexRootRepository(store);
        var registered = await new RootEnrollment(new WindowsRootDirectoryVerifier(), repository).RegisterAsync(selected);
        var allowed = Assert.IsType<IndexRoot>(await repository.UpdateStateAsync(registered.Id, true, IndexRootStatus.Ready, DateTimeOffset.UtcNow));
        await GrantAsync(store, allowed.Id, true);
        var metadata = await AddRootAsync(store, "metadata", false);
        var hidden = await AddRootAsync(store, "hidden", null);

        const string common = "common synthetic text for a generated local document. Words cover a few topics: maps, transit, colors, "
            + "catalogs, archives, fixtures, and measurements. None of the documents was collected from a filesystem.";
        for (int i = 1; i <= 25; i++)
        {
            await AddVerifiedFileAsync(store, allowed, $"bulk-{i:D6}.txt", common);
        }

        await AddBatchAsync(store, allowed.Id, 9_950, common, first: 26);
        for (int i = 9_976; i <= 10_000; i++)
        {
            await AddVerifiedFileAsync(store, allowed, $"bulk-{i:D6}.txt", common);
        }

        await AddBatchAsync(store, allowed.Id, 49_996, common, first: 10_001);
        await AddVerifiedFileAsync(store, allowed, "selective-a.txt", "selective field alpha");
        await AddVerifiedFileAsync(store, allowed, "selective-b.txt", "selective field beta");
        string maximum = string.Concat(Enumerable.Repeat("\u754c ", SqliteFts5Metrics.MaximumTextUnits / 2));
        await AddVerifiedFileAsync(store, allowed, "maximum-a.txt", maximum);
        await AddVerifiedFileAsync(store, allowed, "maximum-b.txt", maximum);
        await AddBatchAsync(store, metadata.Id, 20_000, common);
        await AddBatchAsync(store, hidden.Id, 20_000, common);

        await using (var lease = await store.OpenShortReaderAsync(default))
        {
            await using var verify = lease.Connection.CreateCommand();
            verify.CommandText = "SELECT count(*) FROM file_contents;";
            Assert.Equal(100_000L, await verify.ExecuteScalarAsync());
            verify.CommandText = "SELECT sqlite_version();";
            output.WriteLine($"SQLite {await verify.ExecuteScalarAsync()}; 100,000 rows.");
        }

        var grants = Assert.IsAssignableFrom<IReadOnlyList<IpcRootGrant>>(
            await new SqliteIpcAuthorizationReader(store).ReadCurrentGrantsAsync(QueryCredential, default));
        var context = new PipeRequestContext(Guid.NewGuid(), QueryCredential.Id, IpcEndpoint.Query, grants, QueryCredential,
            IpcVersionPolicy.Default);
        TimeSpan statistics = default, frequencies = default, ranking = default, snippets = default, probes = default;
        var storage = new SqliteContentSearchReader(store, (phase, elapsed) =>
        {
            switch (phase)
            {
                case ContentSearchPhase.Statistics: statistics += elapsed; break;
                case ContentSearchPhase.DocumentFrequency: frequencies += elapsed; break;
                case ContentSearchPhase.Ranking: ranking += elapsed; break;
                case ContentSearchPhase.Snippet: snippets += elapsed; break;
                default: throw new InvalidOperationException("Unexpected search phase.");
            }
        });
        var verifier = new WindowsBrowsePathVerifier(WindowsBrowsePathVerifier.Verify, default,
            static () => throw new InvalidOperationException("The benchmark probe faulted after cancellation."));
        var handler = new ContentSearchHandler(new(storage, verifier.ForContent((root, chain, token) =>
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                return WindowsBrowsePathVerifier.VerifyContent(root, chain, token);
            }
            finally
            {
                probes += Stopwatch.GetElapsedTime(start);
            }
        }), static _ => false, TimeProvider.System, TimeSpan.FromSeconds(5)));
        await MeasureAsync("common first", "common", 0, "bulk-000001.txt", 25, 25);
        await MeasureAsync("selective first", "selective", 0, "selective-a.txt", 2, null);
        await MeasureAsync("common deep", "common", 9_975, "bulk-009976.txt", 25, 10_000);
        await MeasureAsync("maximum-size first", "\u754c", 0, "maximum-a.txt", 1, 1);

        async Task MeasureAsync(string label, string term, int offset, string firstPath, int matches, int? nextOffset)
        {
            const int repetitions = 20;
            List<Sample> samples = [];
            int busy = 0;
            double maxBusyMs = 0;
            for (int i = -2; i < repetitions; i++)
            {
                statistics = frequencies = ranking = snippets = probes = TimeSpan.Zero;
                var request = new IpcRequest<SearchContentRequest>(new(1, 0), Guid.NewGuid(), QueryOperations.SearchContent,
                    new() { Query = term, Offset = offset });
                long start = Stopwatch.GetTimestamp();
                var reply = await handler.ReadAsync(context, request, default);
                byte[] encoded = reply.Encode(IpcEndpoint.Query, request, Guid.NewGuid(), request.ProtocolVersion, IpcVersionPolicy.Default);
                TimeSpan total = Stopwatch.GetElapsedTime(start);
                if (reply is PipeReply.Failure failure)
                {
                    Assert.Equal(IpcErrorCodes.IndexBusy, failure.Code);
                    Assert.True(failure.Retryable);
                    output.WriteLine(FormattableString.Invariant($"{label}: INDEX_BUSY at sample {i}, {total.TotalMilliseconds:F1} ms."));
                    if (i >= 0)
                    {
                        busy++;
                        maxBusyMs = Math.Max(maxBusyMs, total.TotalMilliseconds);
                    }

                    continue;
                }

                var page = Assert.IsType<PipeReply.Result<SearchContentResult>>(reply).Value;
                Assert.False(page.Partial);
                Assert.Equal(matches, page.Matches.Count);
                Assert.Equal(firstPath, page.Matches[0].RelativePath);
                Assert.Equal(nextOffset, page.NextOffset);
                if (i >= 0)
                {
                    samples.Add(new(statistics, frequencies, ranking, snippets, probes, total, encoded.Length));
                }
            }

            output.WriteLine(FormattableString.Invariant($"{label}: {samples.Count}/{repetitions} warm pages, {busy} busy (max {maxBusyMs:F1} ms)."));
            if (samples.Count != 0)
            {
                output.WriteLine($"  p50/p95 ms: corpus {Timing(static s => s.Statistics)}, df {Timing(static s => s.Frequencies)}, "
                    + $"rank {Timing(static s => s.Ranking)}, excerpt {Timing(static s => s.Snippets)}, NTFS {Timing(static s => s.Probes)}, "
                    + $"FTS {Timing(static s => s.Statistics + s.Frequencies + s.Ranking + s.Snippets)}, total {Timing(static s => s.Total)}; "
                    + $"encoded IPC body up to {samples.Max(static s => s.Bytes)} bytes.");
            }

            string Timing(Func<Sample, TimeSpan> get)
            {
                double[] times = samples.Select(sample => get(sample).TotalMilliseconds).Order().ToArray();
                return FormattableString.Invariant($"{times[(times.Length - 1) / 2]:F1}/{times[(int)Math.Ceiling(times.Length * 0.95) - 1]:F1}");
            }
        }
    }

    private sealed record Sample(TimeSpan Statistics, TimeSpan Frequencies, TimeSpan Ranking, TimeSpan Snippets, TimeSpan Probes,
        TimeSpan Total, int Bytes);

    private sealed class SearchPerformanceFactAttribute : FactAttribute
    {
        public SearchPerformanceFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LFI_RUN_PERFORMANCE") != "1")
            {
                Skip = "The Windows search performance fixture requires LFI_RUN_PERFORMANCE=1.";
            }
        }
    }
}
