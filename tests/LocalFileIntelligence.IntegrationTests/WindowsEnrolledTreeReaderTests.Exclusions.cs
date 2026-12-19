using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Ipc;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.ScanAndJobRepositoryTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WindowsEnrolledTreeReaderTests
{
    [WindowsFact]
    public void ExclusionVerifierResolvesSharedParentsAndEachLeafSpellingWithoutUnicodeGuessing()
    {
        string folder = Path.Combine(Selected, "Mixed");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "First.txt"), "synthetic");
        File.WriteAllText(Path.Combine(folder, "Caf\u00E9.txt"), "synthetic");
        IndexRoot root = OpenSyntheticRoot() with { Enabled = false };
        WindowsVerifiedPathReader reader = new();
        using (ExclusionNameVerification verified = reader.Verify(root,
            [ExclusionName(0, @"mixed\first.txt"), ExclusionName(1, "mixed\\caf\u00E9.txt"), ExclusionName(2, "mixed")], default))
        {
            Assert.Equal(OwnerPolicyStatus.Current, verified.Status);
            Assert.Equal([@"Mixed\First.txt", "Mixed\\Caf\u00E9.txt", "Mixed"], verified.Names?.Select(static r => r.RelativePath));
        }
        using ExclusionNameVerification missing = reader.Verify(root, [ExclusionName(4, "Mixed\\Cafe\u0301.txt")], default);
        Assert.Equal(OwnerPolicyStatus.RuleUnverified, missing.Status);
        Assert.Equal(4, missing.RuleIndex);
        Assert.Equal(ExclusionNameIssue.Missing, missing.RuleIssue);
    }

    [WindowsFact]
    public void ExclusionVerifierReportsLossOfTheRootBindingOnReopen()
    {
        IndexRoot root = OpenSyntheticRoot();
        File.WriteAllText(Path.Combine(Selected, "first.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, "second.txt"), "synthetic");
        SafeFileHandle? anchor = null;
        int opens = 0;

        using ExclusionNameVerification result = new WindowsVerifiedPathReader().Verify(root,
            [ExclusionName(0, "first.txt"), ExclusionName(1, "second.txt")], default,
            maximumLookups: 2, TimeSpan.FromSeconds(30), OpenBinding);

        Assert.Equal(2, opens);
        Assert.Equal(OwnerPolicyStatus.BindingUnverified, result.Status);
        Assert.Equal(-1, result.RuleIndex);
        Assert.Null(result.RuleIssue);
        Assert.True(Assert.IsType<SafeFileHandle>(anchor).IsClosed);

        WindowsRootDirectoryVerifier.VerifiedDirectory OpenBinding(IndexRoot binding, CancellationToken token)
        {
            if (++opens == 2)
            {
                // Simulate binding loss without weakening the first handle's delete-sharing restriction.
                throw new DirectoryVerificationException(DirectoryVerificationIssue.Replaced, "Synthetic binding loss.");
            }
            var opened = WindowsRootDirectoryVerifier.OpenForExclusions(binding, token);
            anchor = opened.Handle;
            return opened;
        }
    }

    [WindowsTheory]
    [InlineData(false, OwnerPolicyStatus.Current)]
    [InlineData(true, OwnerPolicyStatus.Limit)]
    public void ExclusionVerificationBoundsDistinctLookupsAndReleasesPins(bool overCap, OwnerPolicyStatus expected)
    {
        Directory.CreateDirectory(Path.Combine(Selected, "Cache"));
        File.WriteAllText(Path.Combine(Selected, "Cache", "entry.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, "extra.txt"), "synthetic");
        IndexRoot root = OpenSyntheticRoot();
        HashSet<SafeFileHandle> queried = [];
        PendingExclusionName[] atCap = [ExclusionName(0, @"cache\entry.txt"), ExclusionName(1, "cache")];
        WindowsVerifiedPathReader reader = new(Query);
        using (ExclusionNameVerification result = reader.Verify(root, overCap ? [.. atCap, ExclusionName(2, "extra.txt")] : atCap,
            default, maximumLookups: 2, TimeSpan.FromSeconds(30)))
        {
            Assert.Equal(expected, result.Status);
            if (!overCap)
            {
                Assert.Equal([@"Cache\entry.txt", "Cache"], result.Names?.Select(static name => name.RelativePath));
            }
            else
            {
                Assert.Null(result.Pins);
                Assert.All(queried, static handle => Assert.True(handle.IsClosed));
            }
        }
        Assert.Equal(2, queried.Count);
        Assert.All(queried, static handle => Assert.True(handle.IsClosed));

        int Query(SafeFileHandle handle, Span<byte> page, string? filter, out nuint bytes)
        {
            queried.Add(handle);
            return WindowsDirectoryCursor.QueryNamedPage(handle, page, filter, out bytes);
        }
    }

    [WindowsFact]
    public async Task ExpiredExclusionVerificationBudgetReportsASizeLimitUnlessTheCallerCancelled()
    {
        Directory.CreateDirectory(Selected);
        File.WriteAllText(Path.Combine(Selected, "entry.txt"), "synthetic");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        await SeedCredentialAsync(database, IpcEndpoint.Control);
        IpcCredential credential = Assert.IsType<IpcCredential>(
            await new SqliteIpcAuthorizationReader(database).FindCredentialAsync(ControlProfile, default));
        WindowsVerifiedPathReader reader = new();
        ExclusionVerifierProbe verifier = new((binding, names, token) =>
            reader.Verify(binding, names, token, maximumLookups: 1, TimeSpan.Zero));
        PendingExclusionName[] pending = [ExclusionName(0, "entry.txt")];
        using ExclusionNameVerification expired = verifier.Verify(root, pending, default);
        Assert.Equal(OwnerPolicyStatus.Limit, expired.Status);
        using CancellationTokenSource caller = new();
        caller.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            using ExclusionNameVerification ignored = verifier.Verify(root, pending, caller.Token);
        });

        TestClock clock = new(Start);
        OwnerExclusionEditor editor = new(roots, verifier, _ => false, clock);
        OwnerSettingsHandler handler = new(new SqliteLocalSettingsRepository(database), roots, editor, clock,
            _ => throw new InvalidOperationException("The budget expired before saving."));
        PipeRequestContext context = new(Guid.NewGuid(), credential.Id, IpcEndpoint.Control, [], credential, IpcVersionPolicy.Default);
        IpcRequest<ReplaceRootExclusionsRequest> request = new(IpcProtocolVersion.Current, Guid.NewGuid(), ControlOperations.ReplaceRootExclusions,
            new() { RootId = root.Id, ExpectedPolicyRevision = root.PolicyRevision, Rules = [new() { RelativePath = "entry.txt", Recursive = false }] });
        var failure = Assert.IsType<PipeReply.Failure>(await handler.HandleAsync(context, request, default));
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, failure.Code);
        Assert.False(failure.Committed);
    }

    [WindowsFact]
    public async Task CancellingDuringExclusionVerificationReleasesPinsWithoutWriting()
    {
        Directory.CreateDirectory(Path.Combine(Selected, "Cache"));
        File.WriteAllText(Path.Combine(Selected, "Cache", "entry.txt"), "synthetic");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        await SeedCredentialAsync(database, IpcEndpoint.Control);
        IpcCredential credential = Assert.IsType<IpcCredential>(
            await new SqliteIpcAuthorizationReader(database).FindCredentialAsync(ControlProfile, default));
        using CancellationTokenSource caller = new();
        HashSet<SafeFileHandle> queried = [];
        TestClock clock = new(Start);
        OwnerExclusionEditor editor = new(roots, new WindowsVerifiedPathReader(Query), _ => false, clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editor.ReplaceAsync(root.Id, root.PolicyRevision,
            [new(@"cache\entry.txt", false)], false, credential, _ => true, caller.Token));

        Assert.Equal(2, queried.Count);
        Assert.All(queried, static handle => Assert.True(handle.IsClosed));
        OwnerPolicyRead policy = await roots.ReadOwnerPolicyAsync(root.Id, default);
        Assert.Equal(root, policy.Root);
        Assert.Empty(Assert.IsType<RootExclusionRules>(policy.Rules).Rules);
        Assert.Null(Assert.Single(await new SqliteIndexJobRepository(database, clock).ReadRootWorkAsync([root.Id], default)).Marker);

        int Query(SafeFileHandle handle, Span<byte> page, string? filter, out nuint bytes)
        {
            queried.Add(handle);
            int status = WindowsDirectoryCursor.QueryNamedPage(handle, page, filter, out bytes);
            if (filter == "entry.txt")
            {
                caller.Cancel();
            }
            return status;
        }
    }

    private static PendingExclusionName ExclusionName(int index, string path) => new(index, new(path, path.ToUpperInvariant(), false));

    private sealed class ExclusionVerifierProbe(
        Func<IndexRoot, IReadOnlyList<PendingExclusionName>, CancellationToken, ExclusionNameVerification> verify) : IExclusionNameVerifier
    {
        public ExclusionNameVerification Verify(IndexRoot root, IReadOnlyList<PendingExclusionName> names, CancellationToken token) =>
            verify(root, names, token);
    }

    [WindowsTheory]
    [InlineData("Opaque", "Opaque", false, null)]
    [InlineData("OPAQUE~1", "Opaque file", false, ExclusionNameIssue.Alias)]
    [InlineData("Requested", "DifferentName", false, ExclusionNameIssue.Ambiguous)]
    [InlineData("Opaque", "Opaque", true, ExclusionNameIssue.Unsafe)]
    public void ExclusionVerificationCanPruneAnOpaqueLeafButNotTraverseIt(string input, string returned, bool ancestor,
        ExclusionNameIssue? expected)
    {
        IndexRoot root = OpenSyntheticRoot();
        int names = 0;
        WindowsVerifiedPathReader reader = new(Query, openFile: (_, _) => throw new InvalidOperationException("No leaf open is allowed."));
        string relative = ancestor ? input + "\\leaf" : input;
        using var result = reader.Verify(root, [new(2, new(relative, relative.ToUpperInvariant(), true))], default);
        Assert.Equal(expected is null ? OwnerPolicyStatus.Current : OwnerPolicyStatus.RuleUnverified, result.Status);
        Assert.Equal(expected, result.RuleIssue);
        Assert.Equal(1, names);
        if (expected is not null)
        {
            Assert.Equal(2, result.RuleIndex);
        }

        int Query(SafeFileHandle _, Span<byte> page, string? filter, out nuint bytes)
        {
            if (filter is null)
            {
                bytes = 0;
                return unchecked((int)0x80000006);
            }
            Assert.Equal(input, filter);
            names++;
            bytes = (nuint)WriteRecord(page, returned, Guid.NewGuid(), last: true,
                attributes: FileAttributes.Directory | FileAttributes.ReparsePoint, reparseTag: 0xA000000Cu);
            return 0;
        }
    }

    [WindowsFact]
    public async Task DiscoveryMetadataAndHashWalksHonorExactAndRecursiveRules()
    {
        string[] siblings = ["cache-old", "cache[x", "cache]x"];
        const string exactChild = @"exact\visible.txt";
        const string prunedChild = @"cache\inner";
        WriteHashFixtures([.. siblings, "private.txt"]);
        Directory.CreateDirectory(Path.Combine(Selected, "cache"));
        Directory.CreateDirectory(Path.Combine(Selected, "exact"));
        WriteHashFixtures(prunedChild, exactChild);
        string[] expected = [.. siblings, exactChild];
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, scans) = await StartHashScanAsync(database,
            [new("CACHE", true), new("Exact", false), new("private.txt", false)]);
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openChild: (parent, name) =>
        {
            Assert.Equal("exact", name);
            return RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
        }, openFile: (parent, name) =>
        {
            Assert.Contains(name, siblings.Append("visible.txt"));
            return RootDirectoryHandles.OpenFileForMetadata(parent, name);
        }, openHashFile: (parent, name) =>
        {
            Assert.Contains(name, siblings.Append("visible.txt"));
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        }, readBasicInfo: StableChangeTimeFor(expected));

        var (result, discoveries) = await WalkAsync(roots, root.Id, reader);
        Assert.True(result.Exhausted);
        Assert.Equal(expected, discoveries.Select(entry => entry.RelativePath).Order(StringComparer.Ordinal));

        // Use virtual scan/hash deadlines and a separate real-time watchdog for a stuck test.
        TestClock clock = new();
        using CancellationTokenSource watchdog = new(TimeSpan.FromMinutes(2));
        CancellationToken token = watchdog.Token;
        RootMetadataCollector collector = new(new(roots, reader, clock), entries, clock);
        Assert.True((await collector.CollectAsync(run, Budget, token).WaitAsync(token)).Enumeration.Exhausted);
        RootMetadataCollectionResult hashed = await collector.CollectAndHashAsync(run, Budget, HashBudget, token).WaitAsync(token);
        Assert.True(hashed.HashCoverageComplete, DescribeHashOutcomes(hashed));
        Assert.Equal(expected.Length, hashed.HashCounts[RootHashOutcome.Hashed]);
        Assert.Equal(new ScanProgress(expected.Length, expected.Length, 0), (await scans.GetLatestAsync(root.Id))?.Progress);
        Assert.Equal(siblings, (await entries.ListChildrenAsync(root.Id, "", null, 10)).Select(entry => entry.RelativePath));
        Assert.Equal(exactChild, Assert.Single(await entries.ListChildrenAsync(root.Id, "exact", null, 10)).RelativePath);
        foreach (string path in expected)
        {
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, path)).Sha256);
        }

        foreach (string path in new[] { "cache", prunedChild, "exact", "private.txt" })
        {
            Assert.Null(await entries.GetByPathAsync(root.Id, path));
        }

        root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("cache", false)], Start);
        run = await RestartHashScanAsync(scans, run);
        WindowsEnrolledTreeReader narrowedReader = new(WindowsDirectoryCursor.QueryPage,
            readBasicInfo: StableChangeTimeFor([.. expected, prunedChild, "private.txt"]));
        RootMetadataCollector narrowed = new(new(roots, narrowedReader, clock), entries, clock);
        RootMetadataCollectionResult narrowedResult = await narrowed.CollectAndHashAsync(run, Budget, HashBudget, token).WaitAsync(token);
        Assert.True(narrowedResult.HashCoverageComplete,
            $"Enumeration failure: {narrowedResult.Enumeration.Failure}; " +
            $"Gaps: {string.Join(", ", narrowedResult.Enumeration.GapCounts.Keys)}; Hashes: {DescribeHashOutcomes(narrowedResult)}");
        Assert.NotNull((await ReadEntryAsync(entries, root.Id, prunedChild)).Sha256);
        Assert.NotNull((await ReadEntryAsync(entries, root.Id, "private.txt")).Sha256);
    }

    [MetadataPerformanceFact]
    public async Task MeasureRecursiveExclusionReplacement()
    {
        const int rowCount = SqliteIndexRootRepository.MaximumOwnerTransitions;
        const int smallCount = 3;
        Directory.CreateDirectory(Selected);
        Directory.CreateDirectory(Path.Combine(Selected, "cache"));
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        await using (SqliteConnectionLease writer = await database.OpenWriterAsync())
        {
            await using SqliteTransaction transaction = writer.Connection.BeginTransaction(deferred: false);
            await using SqliteCommand command = writer.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < $count),
                    paths AS (SELECT i, CASE WHEN i <= $dense_count THEN 'cache' ELSE 'small' END AS folder FROM n)
                INSERT INTO file_entries (
                    root_id, relative_path, path_key, parent_path_key, name, extension, entry_type, size_bytes,
                    created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, sha256)
                SELECT $root, folder || '\file-' || i, upper(folder) || '\FILE-' || i, upper(folder), 'file-' || i,
                       '', 'file', 20, $stamp, $stamp, $stamp, 'extracted', 'indexed', lower(hex(zeroblob(32)))
                FROM paths;
                INSERT INTO file_contents (
                    file_id, file_revision, extracted_text, extractor, extractor_version, extracted_at, content_length)
                SELECT id, revision, 'syntheticcacheterm', 'synthetic', '1', $stamp, 18 FROM file_entries;
                """;
            command.Parameters.AddWithValue("$count", rowCount + smallCount);
            command.Parameters.AddWithValue("$dense_count", rowCount);
            command.Parameters.AddWithValue("$root", root.Id);
            command.Parameters.AddWithValue("$stamp", UtcTimestamp.Format(Start));
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        await using (SqliteConnectionLease reader = await database.OpenReaderAsync())
        {
            (string Name, string Sql, string Constraint)[] plans =
            [
                ("mark point", SqliteExclusionPolicy.MarkExact, "root_id=? AND path_key=?"),
                ("mark range", SqliteExclusionPolicy.MarkDescendants, "root_id=? AND path_key>? AND path_key<?"),
                ("reset point", SqliteExclusionPolicy.ResetExact, "root_id=? AND path_key=?"),
                ("reset range", SqliteExclusionPolicy.ResetDescendants, "root_id=? AND path_key>? AND path_key<?"),
                ("owner point", SqliteIndexRootRepository.OwnerTransitionPoint, "root_id=? AND path_key=?"),
                ("owner range", SqliteIndexRootRepository.OwnerTransitionRange, "root_id=? AND path_key>? AND path_key<?"),
            ];
            foreach (var (name, sql, constraint) in plans)
            {
                await using SqliteCommand explain = reader.Connection.CreateCommand();
                explain.CommandText = $"EXPLAIN QUERY PLAN {sql}";
                explain.Parameters.AddWithValue("$root_id", root.Id);
                explain.Parameters.AddWithValue("$root", root.Id);
                explain.Parameters.AddWithValue("$key", "SMALL");
                explain.Parameters.AddWithValue("$after", "");
                await using SqliteDataReader plan = await explain.ExecuteReaderAsync();
                Assert.True(await plan.ReadAsync());
                string detail = plan.GetString(3);
                Assert.StartsWith("SEARCH ", detail, StringComparison.Ordinal);
                Assert.Contains(constraint, detail, StringComparison.Ordinal);
                output.WriteLine($"{name}: {detail}");
                while (await plan.ReadAsync())
                {
                    output.WriteLine(plan.GetString(3));
                }
            }
        }

        SqliteFileEntryRepository entries = new(database);
        root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision,
            [new("small", true), new(@"cache\file-1", false)], Start);
        string stillExcluded = $@"small\file-{rowCount + 1}";
        Stopwatch timer = Stopwatch.StartNew();
        root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new(stillExcluded, false)], Start);
        timer.Stop();
        output.WriteLine($"Sparse replacement ({smallCount + 1} marked of {rowCount + smallCount:N0} rows): {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Equal(FileEntryIndexingStatus.Excluded, (await ReadEntryAsync(entries, root.Id, stillExcluded)).IndexingStatus);
        Assert.Equal(smallCount - 1, (await entries.ListChildrenAsync(root.Id, "small", null, 10)).Count);
        Assert.Equal(FileEntryIndexingStatus.Pending,
            (await ReadEntryAsync(entries, root.Id, @"cache\file-1")).IndexingStatus);
        Assert.Equal(rowCount - 1, (await FtsAssertions.FtsRowIdsAsync(database, "syntheticcacheterm")).Length);

        await SeedCredentialAsync(database, IpcEndpoint.Control);
        IpcCredential credential = Assert.IsType<IpcCredential>(
            await new SqliteIpcAuthorizationReader(database).FindCredentialAsync(ControlProfile, default));
        OwnerExclusionEditor editor = new(roots, new WindowsVerifiedPathReader(), _ => false, new TestClock(Start));
        timer.Restart();
        OwnerPolicyWrite dense = await editor.ReplaceAsync(root.Id, root.PolicyRevision,
            [new(stillExcluded, false), new("CACHE", true)], false, credential,
            rules => ExclusionEdits.FitsReplacement(root.Id, ExclusionEdits.ToWire(rules)), default);
        timer.Stop();
        Assert.Equal(OwnerPolicyStatus.Queued, dense.Status);
        output.WriteLine($"Owner verified recursive addition ({rowCount:N0} rows with stored text): {timer.Elapsed.TotalMilliseconds:F1} ms");
        root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));

        Assert.Empty(await entries.ListChildrenAsync(root.Id, "cache", null, 10));
        Assert.Equal(rowCount + smallCount, await CountEntriesAsync(database, root.Id));
        Assert.Empty(await FtsAssertions.FtsRowIdsAsync(database, "syntheticcacheterm"));
        await FtsAssertions.AssertFtsIntegrityAsync(database);

        timer.Restart();
        OwnerPolicyWrite undo = await editor.ReplaceAsync(root.Id, root.PolicyRevision, [new(stillExcluded, false)], true, credential,
            rules => ExclusionEdits.FitsReplacement(root.Id, ExclusionEdits.ToWire(rules)), default);
        timer.Stop();
        Assert.Equal(OwnerPolicyStatus.Queued, undo.Status);
        output.WriteLine($"Owner confirmed recursive removal ({rowCount:N0} rows reset): {timer.Elapsed.TotalMilliseconds:F1} ms");
        root = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        string ruleOnly = $@"small\file-{rowCount + 2}";
        await SqliteFileEntryRepositoryTests.InsertRawExclusionAsync(database, root.Id, ruleOnly, recursive: false);
        await using (SqliteConnectionLease writer = await database.OpenWriterAsync())
        {
            await using SqliteCommand seed = writer.Connection.CreateCommand();
            seed.CommandText =
                """
                UPDATE file_entries
                SET sha256 = lower(hex(zeroblob(32))), extraction_status = 'extracted', indexing_status = 'indexed'
                WHERE indexing_status <> 'excluded';
                INSERT INTO file_contents (
                    file_id, file_revision, extracted_text, extractor, extractor_version, extracted_at, content_length)
                SELECT id, revision, 'syntheticsweepterm', 'synthetic', '1', $stamp, 18
                FROM file_entries WHERE indexing_status <> 'excluded';
                """;
            seed.Parameters.AddWithValue("$stamp", UtcTimestamp.Format(Start));
            await seed.ExecuteNonQueryAsync();
        }

        SqliteScanRunRepository scans = new(database);
        ScanRepositoryProbe probe = new(scans)
        {
            Complete = async (evidence, time, token) =>
            {
                timer.Restart();
                ScanFinishResult finish = await scans.CompleteAsync(evidence, time, token);
                timer.Stop();
                return finish;
            },
        };
        RootScanRunner runner = new(probe, new(new(roots, new WindowsEnrolledTreeReader()), entries));
        RootScanResult result = await runner.RunAsync(root.Id, ScanType.Reconciliation, Budget);
        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
        output.WriteLine($"Verified unseen sweep ({rowCount + smallCount - 2:N0} eligible of {rowCount + smallCount:N0} rows): {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.False((await ReadEntryAsync(entries, root.Id, stillExcluded)).IsDeleted);
        FileEntry survivor = await ReadEntryAsync(entries, root.Id, ruleOnly);
        Assert.False(survivor.IsDeleted);
        Assert.NotNull(survivor.Sha256);
        Assert.Equal(new[] { survivor.Id }, await FtsAssertions.FtsRowIdsAsync(database, "syntheticsweepterm"));
        await using SqliteConnectionLease readerLease = await database.OpenReaderAsync();
        await using SqliteCommand count = readerLease.Connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM file_entries WHERE is_deleted = 1 AND sha256 IS NULL;";
        Assert.Equal(rowCount + smallCount - 2, Assert.IsType<long>(await count.ExecuteScalarAsync()));
        await FtsAssertions.AssertFtsIntegrityAsync(database);
    }

    [WindowsFact]
    public async Task ExactExcludedDirectoryKeyConflictDoesNotMergeSubtrees()
    {
        IndexRoot root = OpenSyntheticRoot();
        Directory.CreateDirectory(Path.Combine(Selected, "first"));
        Directory.CreateDirectory(Path.Combine(Selected, "second"));
        File.WriteAllText(Path.Combine(Selected, @"first\visible.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, @"second\hidden.txt"), "synthetic");
        Guid firstId, secondId;
        using (SafeFileHandle parent = WindowsRootDirectoryVerifier.OpenForScan(root, out _, default))
        using (SafeFileHandle first = RootDirectoryHandles.OpenDirectory("first", parent, list: false, forScan: true))
        using (SafeFileHandle second = RootDirectoryHandles.OpenDirectory("second", parent, list: false, forScan: true))
        {
            firstId = RootDirectoryHandles.GetIdentity(first).Id;
            secondId = RootDirectoryHandles.GetIdentity(second).Id;
        }

        TestRootRepository roots = new(root)
        {
            ReadExclusions = (id, revision, _) => Task.FromResult<RootExclusionSnapshot?>(
                new(id, revision, new([new("sample", false)]))),
        };
        SafeFileHandle? firstDirectory = null, conflictingDirectory = null;
        bool rootListed = false;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle handle, Span<byte> page, out nuint bytes) =>
        {
            Assert.False(ReferenceEquals(handle, conflictingDirectory));
            if (ReferenceEquals(handle, firstDirectory))
            {
                return WindowsDirectoryCursor.QueryPage(handle, page, out bytes);
            }

            if (rootListed)
            {
                bytes = 0;
                return unchecked((int)0x80000006);
            }

            // Simulate two different native directories whose listed names fold to one index key.
            rootListed = true;
            int offset = WriteRecord(page, "Sample", firstId, last: false, attributes: FileAttributes.Directory);
            bytes = (nuint)(offset + WriteRecord(page[offset..], "sample", secondId, last: true,
                attributes: FileAttributes.Directory));
            return 0;
        }, openChild: (parent, name) => name switch
        {
            "Sample" => firstDirectory = RootDirectoryHandles.OpenDirectory("first", parent, list: true, forScan: true),
            "sample" => conflictingDirectory = RootDirectoryHandles.OpenDirectory("second", parent, list: true, forScan: true),
            _ => throw new InvalidOperationException("Unexpected directory open."),
        });

        var (result, entries) = await WalkAsync(roots, root.Id, reader);

        Assert.Equal(@"Sample\visible.txt", Assert.Single(entries).RelativePath);
        Assert.Equal(new(RootEnumerationGap.NormalizedPathConflict, 1L), Assert.Single(result.GapCounts));
        Assert.False(result.Exhausted);
        Assert.Null(result.Failure);
        Assert.True(Assert.IsType<SafeFileHandle>(conflictingDirectory).IsClosed);
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyRecursiveRulesPruneUnsafeDirectoriesWithoutAGap(bool recursive)
    {
        WriteHashFixtures("leaf.bin", "safe.bin");
        string offline = Directory.CreateDirectory(Path.Combine(Selected, "offline")).FullName;
        const string junctionName = "junction";
        CreateFixtureJunction(@"selected\junction", "selected");
        string junction = Path.Combine(Selected, junctionName);
        Action restoreDirectory = MarkOffline(offline);
        Action restoreLeaf = MarkOffline(Path.Combine(Selected, "leaf.bin"));
        try
        {
            using SqliteConnectionFactory database = await CreateDatabaseAsync();
            var (root, run, roots, entries, _) = await StartHashScanAsync(database,
                [new("offline", recursive), new(junctionName, recursive), new("leaf.bin", false)]);
            WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage,
                openChild: (_, _) => throw new InvalidOperationException("The unsafe directory was opened."),
                openFile: (parent, name) =>
                {
                    Assert.Equal("safe.bin", name);
                    return RootDirectoryHandles.OpenFileForMetadata(parent, name);
                });
            RootMetadataCollector collector = new(new(roots, reader), entries);
            RootMetadataCollectionResult result = await collector.CollectAndHashAsync(run, Budget, HashBudget);

            Assert.Equal(recursive, result.Enumeration.Exhausted);
            Assert.Equal(recursive, result.HashCoverageComplete);
            Assert.Null(result.Enumeration.Failure);
            Assert.Equal(recursive ? 0 : 2, result.Enumeration.GapCounts.Count);
            if (!recursive)
            {
                Assert.Equal(1, result.Enumeration.GapCounts[RootEnumerationGap.ReparseNotFollowed]);
                Assert.Equal(1, result.Enumeration.GapCounts[RootEnumerationGap.PlaceholderSkipped]);
            }

            Assert.Equal("safe.bin", Assert.Single(await entries.ListChildrenAsync(root.Id, "", null, 10)).RelativePath);
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, "safe.bin")).Sha256);
        }
        finally
        {
            restoreLeaf();
            restoreDirectory();
            Directory.Delete(junction, recursive: false);
        }
    }

    [WindowsTheory]
    [InlineData(RecallOnOpen, false)]
    [InlineData(RecallOnDataAccess, true)]
    public async Task ExactExcludedDirectoryThatBecomesAPlaceholderIsNotListed(FileAttributes flag, bool hash)
    {
        const string placeholder = "a-folder", safe = "z-safe.txt";
        string folder = Directory.CreateDirectory(Path.Combine(Selected, placeholder)).FullName;
        File.WriteAllText(Path.Combine(folder, "hidden.txt"), "synthetic");
        WriteHashFixtures(safe);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database, [new(placeholder, false)]);
        SafeFileHandle? affected = null;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle directory, Span<byte> page, out nuint bytes) =>
        {
            Assert.False(ReferenceEquals(affected, directory));
            return WindowsDirectoryCursor.QueryPage(directory, page, out bytes);
        }, openChild: (parent, name) =>
        {
            Assert.Equal(placeholder, name);
            return affected = RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
        }, readBasicInfo: handle =>
        {
            RootDirectoryHandles.BasicInfo basic = RootDirectoryHandles.GetBasicInfo(handle);
            if (ReferenceEquals(affected, handle))
            {
                basic.Attributes |= flag;
            }

            return basic;
        }, openFile: (parent, name) =>
        {
            Assert.Equal(safe, name);
            return RootDirectoryHandles.OpenFileForMetadata(parent, name);
        }, openHashFile: (parent, name) =>
        {
            Assert.True(hash);
            Assert.Equal(safe, name);
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        });
        RootMetadataCollector collector = new(new(roots, reader), entries);

        RootMetadataCollectionResult result = hash
            ? await collector.CollectAndHashAsync(run, Budget, HashBudget)
            : await collector.CollectAsync(run, Budget);

        Assert.Equal(new(RootEnumerationGap.PlaceholderSkipped, 1L), Assert.Single(result.Enumeration.GapCounts));
        Assert.False(result.Enumeration.Exhausted);
        Assert.Null(result.Enumeration.Failure);
        Assert.True(Assert.IsType<SafeFileHandle>(affected).IsClosed);
        Assert.Equal(1, await CountEntriesAsync(database, root.Id));
        Assert.Equal(hash, (await ReadEntryAsync(entries, root.Id, safe)).Sha256 is not null);
    }

    [WindowsFact]
    public async Task ExclusionsDoNotMaskDepthOrMalformedUnsafeNames()
    {
        IndexRoot root = OpenSyntheticRoot();
        Directory.CreateDirectory(Path.Combine(Selected, "folder"));
        WriteHashFixtures(@"folder\deep.txt");
        string malformed = @"\\?\" + Path.Combine(Selected, "bad.");
        File.WriteAllText(malformed, "synthetic");
        Action restore = MarkOffline(malformed);
        try
        {
            TestRootRepository roots = new(root)
            {
                ReadExclusions = (id, revision, _) =>
                    Task.FromResult<RootExclusionSnapshot?>(new(id, revision, new([new(@"folder\deep.txt", true)]))),
            };
            var (result, entries) = await WalkAsync(roots, root.Id, maximumDepth: 1);
            Assert.Equal("folder", Assert.Single(entries).RelativePath);
            Assert.Equal(1, result.GapCounts[RootEnumerationGap.DepthLimit]);
            Assert.Equal(1, result.GapCounts[RootEnumerationGap.PlaceholderSkipped]);
            Assert.False(result.Exhausted);
        }
        finally
        {
            restore();
            File.Delete(malformed);
        }
    }

    [WindowsFact]
    public async Task JunctionSwapAfterListingNeverListsTheTargetOrHashesItsBytes()
    {
        string child = Directory.CreateDirectory(Path.Combine(Selected, "0-child")).FullName;
        string outside = Directory.CreateDirectory(Selected + "-sibling").FullName;
        File.WriteAllText(Path.Combine(outside, "sentinel.txt"), "synthetic outside bytes");
        WriteHashFixtures("safe.txt");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        SafeFileHandle? swapped = null;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle handle, Span<byte> data, out nuint bytes) =>
        {
            Assert.False(ReferenceEquals(swapped, handle));
            Assert.Equal(Selected, RootDirectoryHandles.GetDrivePath(handle), ignoreCase: true);
            return WindowsDirectoryCursor.QueryPage(handle, data, out bytes);
        }, openChild: (parent, name) =>
        {
            Assert.Equal("0-child", name);
            Directory.Move(child, Path.Combine(Parent, "retired-child"));
            CreateFixtureJunction(@"selected\0-child", "selected-sibling");
            return swapped = RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
        }, openFile: (parent, name) =>
        {
            Assert.Equal("safe.txt", name);
            return RootDirectoryHandles.OpenFileForMetadata(parent, name);
        }, openHashFile: (parent, name) =>
        {
            Assert.Equal("safe.txt", name);
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        });
        try
        {
            RootMetadataCollectionResult result = await new RootMetadataCollector(new(roots, reader), entries)
                .CollectAndHashAsync(run, Budget, HashBudget);

            Assert.Equal(RootEnumerationGap.ReparseNotFollowed, Assert.Single(result.Enumeration.GapCounts).Key);
            Assert.Null(result.Enumeration.Failure);
            Assert.False(result.Enumeration.Exhausted);
            Assert.True(Assert.IsType<SafeFileHandle>(swapped).IsClosed);
            Assert.Equal(1, await CountEntriesAsync(database, root.Id));
            Assert.True(result.HashCounts.ContainsKey(RootHashOutcome.Hashed), DescribeHashOutcomes(result));
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, "safe.txt")).Sha256);
        }
        finally
        {
            if (Directory.Exists(child))
            {
                Directory.Delete(child, recursive: false);
            }
        }
    }

    [WindowsFact]
    public async Task AncestorJunctionCycleIsSkippedWithoutRevisitingEntries()
    {
        IndexRoot root = OpenSyntheticRoot();
        string nested = Directory.CreateDirectory(Path.Combine(Selected, "nested")).FullName;
        WriteHashFixtures(@"nested\real.txt");
        CreateFixtureJunction(@"selected\nested\back", "selected");
        try
        {
            var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id);
            Assert.Equal(RootEnumerationGap.ReparseNotFollowed, Assert.Single(result.GapCounts).Key);
            Assert.Equal(1, result.GapCounts[RootEnumerationGap.ReparseNotFollowed]);
            Assert.Equal(new[] { "nested", @"nested\real.txt" }, entries.Select(entry => entry.RelativePath));
            Assert.False(result.Exhausted);
            Assert.Null(result.Failure);
        }
        finally
        {
            Directory.Delete(Path.Combine(nested, "back"), recursive: false);
        }
    }

    [WindowsTheory]
    [InlineData(RecallOnOpen, "list")]
    [InlineData(RecallOnDataAccess, "list")]
    [InlineData(RecallOnOpen, "metadata")]
    [InlineData(RecallOnDataAccess, "metadata")]
    [InlineData(RecallOnOpen, "hash")]
    [InlineData(RecallOnDataAccess, "hash")]
    public async Task RecallFlagsPreventReadingPlaceholderBytes(FileAttributes flag, string stage)
    {
        const string placeholder = "a-placeholder.bin", safe = "z-safe.bin";
        WriteHashFixtures(placeholder, safe);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        SafeFileHandle? affected = null;
        int placeholderOpens = 0;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle directory, Span<byte> page, out nuint bytes) =>
        {
            int status = WindowsDirectoryCursor.QueryPage(directory, page, out bytes);
            if (status == 0 && stage == "list")
            {
                AddFixtureListedAttribute(page[..(int)bytes], placeholder, flag);
            }

            return status;
        }, openFile: (parent, name) =>
        {
            SafeFileHandle handle = RootDirectoryHandles.OpenFileForMetadata(parent, name);
            if (name == placeholder)
            {
                Assert.NotEqual("list", stage);
                if (stage == "metadata")
                {
                    affected = handle;
                }
            }

            return handle;
        }, readBasicInfo: handle =>
        {
            RootDirectoryHandles.BasicInfo info = RootDirectoryHandles.GetBasicInfo(handle);
            if (ReferenceEquals(handle, affected))
            {
                info.Attributes |= flag;
            }

            return info;
        }, openHashFile: (parent, name) =>
        {
            SafeFileHandle handle = RootDirectoryHandles.OpenFileForHash(parent, name);
            if (name == placeholder)
            {
                placeholderOpens++;
                affected = handle;
            }

            return handle;
        }, readHashFile: (handle, buffer, offset, token) =>
        {
            Assert.False(ReferenceEquals(affected, handle));
            return RandomAccess.ReadAsync(handle, buffer, offset, token);
        });
        RootMetadataCollectionResult result = await new RootMetadataCollector(new(roots, reader), entries)
            .CollectAndHashAsync(run, Budget, HashBudget);

        Assert.Null(result.Enumeration.Failure);
        Assert.False(result.HashCoverageComplete);
        Assert.Equal(stage == "hash" ? 1 : 0, placeholderOpens);
        if (stage == "hash")
        {
            Assert.True(result.Enumeration.Exhausted);
            Assert.Equal(1, result.HashCounts[RootHashOutcome.Changed]);
            Assert.Null((await ReadEntryAsync(entries, root.Id, placeholder)).Sha256);
        }
        else
        {
            Assert.Equal(1, result.Enumeration.GapCounts[RootEnumerationGap.PlaceholderSkipped]);
            Assert.Null(await entries.GetByPathAsync(root.Id, placeholder));
        }

        Assert.True(result.HashCounts.ContainsKey(RootHashOutcome.Hashed), DescribeHashOutcomes(result));
        Assert.NotNull((await ReadEntryAsync(entries, root.Id, safe)).Sha256);
    }

    [WindowsFact]
    public void OpenRejectsASnapshotForADifferentRootOrRevision()
    {
        IndexRoot root = OpenSyntheticRoot();
        RootExclusionSnapshot snapshot = EmptyExclusions(root);
        WindowsEnrolledTreeReader reader = new();
        Assert.Throws<ArgumentException>(() => reader.Open(root, snapshot with { RootId = root.Id + 1 }, 4));
        Assert.Throws<ArgumentException>(() => reader.Open(root, snapshot with { PolicyRevision = root.PolicyRevision + 1 }, 4));
    }

    [WindowsFact]
    public Task VerifiedCaseSensitiveHandleIsNeverListed() => AssertCaseSensitiveDirectorySkippedAsync(native: false);

    [NativeCaseSensitiveDirectoryFact]
    public Task NativeCaseSensitiveDirectoryIsNeverListed() => AssertCaseSensitiveDirectorySkippedAsync(native: true);

    [WindowsSymbolicLinkFact]
    public async Task NativeDirectorySymbolicLinkIsNotOpened()
    {
        IndexRoot root = OpenSyntheticRoot();
        string target = Directory.CreateDirectory(Selected + "-sibling").FullName;
        string link = Path.Combine(Selected, "link");
        Directory.CreateSymbolicLink(link, target);
        try
        {
            WriteHashFixtures("safe.txt");
            WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage,
                openChild: (_, _) => throw new InvalidOperationException("The symbolic link was opened."));
            var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);
            Assert.Equal(RootEnumerationGap.ReparseNotFollowed, Assert.Single(result.GapCounts).Key);
            Assert.False(result.Exhausted);
            Assert.Equal("safe.txt", Assert.Single(entries).RelativePath);
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    }

    private async Task AssertCaseSensitiveDirectorySkippedAsync(bool native)
    {
        IndexRoot root = OpenSyntheticRoot();
        string child = Directory.CreateDirectory(Path.Combine(Selected, "case-sensitive")).FullName;
        if (native)
        {
            Assert.Equal(0, EnableFixtureCaseSensitivity(child));
        }

        WriteHashFixtures(@"case-sensitive\hidden.txt", "safe.txt");
        SafeFileHandle? affected = null;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle directory, Span<byte> page, out nuint bytes) =>
        {
            Assert.False(ReferenceEquals(affected, directory));
            return WindowsDirectoryCursor.QueryPage(directory, page, out bytes);
        }, openChild: (parent, name) =>
        {
            Assert.Equal("case-sensitive", name);
            return affected = RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
        }, isCaseSensitive: native ? null : handle => ReferenceEquals(affected, handle));

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);
        Assert.Equal(RootEnumerationGap.UnsupportedCaseSensitivity, Assert.Single(result.GapCounts).Key);
        Assert.True(Assert.IsType<SafeFileHandle>(affected).IsClosed);
        Assert.False(result.Exhausted);
        Assert.Null(result.Failure);
        Assert.Equal("safe.txt", Assert.Single(entries).RelativePath);
    }

    private void CreateFixtureJunction(string relativeLink, string relativeTarget) =>
        CreateFixtureJunction(Parent, relativeLink, relativeTarget);

    internal static void CreateFixtureJunction(string directory, string relativeLink, string relativeTarget)
    {
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c mklink /J \"{relativeLink}\" \"{relativeTarget}\"")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not create fixture junction.");
        if (!process.WaitForExit((int)TestTimeout.TotalMilliseconds))
        {
            process.Kill();
            throw new TimeoutException("Timed out creating the fixture junction.");
        }

        Assert.Equal(0, process.ExitCode);
    }

    private static void AddFixtureListedAttribute(Span<byte> page, string name, FileAttributes attributes)
    {
        while (!page.IsEmpty)
        {
            int nameLength = BinaryPrimitives.ReadInt32LittleEndian(page[60..]);
            if (MemoryMarshal.Cast<byte, char>(page.Slice(88, nameLength)).SequenceEqual(name))
            {
                uint prior = BinaryPrimitives.ReadUInt32LittleEndian(page[56..]);
                BinaryPrimitives.WriteUInt32LittleEndian(page[56..], prior | (uint)attributes);
                return;
            }

            int next = BinaryPrimitives.ReadInt32LittleEndian(page);
            if (next == 0)
            {
                return;
            }

            page = page[next..];
        }
    }

    private static string DescribeHashOutcomes(RootMetadataCollectionResult result) =>
        string.Join(", ", result.HashCounts.Select(pair => $"{pair.Key}: {pair.Value}"));

    private static int EnableFixtureCaseSensitivity(string directory)
    {
        const uint writeAttributes = 0x100, openExisting = 3, backupSemantics = 0x02000000;
        using SafeFileHandle handle = OpenFixtureDirectory(directory, writeAttributes,
            FileShare.Read | FileShare.Write | FileShare.Delete, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return Marshal.GetLastPInvokeError();
        }

        const int fileCaseSensitiveInfo = 23;
        uint caseSensitive = 1;
        return SetFileInformationByHandle(handle, fileCaseSensitiveInfo, ref caseSensitive, sizeof(uint))
            ? 0 : Marshal.GetLastPInvokeError();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFixtureDirectory(
        string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref uint flags, uint size);

    private sealed class NativeCaseSensitiveDirectoryFactAttribute : FactAttribute
    {
        public NativeCaseSensitiveDirectoryFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Native case-sensitive directories require Windows NTFS.";
                return;
            }

            string path = Directory.CreateDirectory(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-case-{Guid.NewGuid():N}")).FullName;
            try
            {
                int error = EnableFixtureCaseSensitivity(path);
                if (error is 1 or 5 or 50 or 87 or 1314)
                {
                    Skip = $"This host does not allow enabling per-directory case sensitivity (Win32 {error}).";
                }
            }
            finally
            {
                Directory.Delete(path);
            }
        }
    }

    private sealed class WindowsSymbolicLinkFactAttribute : FactAttribute
    {
        public WindowsSymbolicLinkFactAttribute() =>
            Skip = OperatingSystem.IsWindows() ? new ReparsePointFactAttribute().Skip : "Native symbolic links require Windows.";
    }
}
