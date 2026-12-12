using System.Collections.Concurrent;
using System.Security.Cryptography;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using Microsoft.Win32.SafeHandles;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WindowsEnrolledTreeReaderTests
{
    private static readonly TimeSpan HashBudget = TimeSpan.FromSeconds(5);

    [WindowsFact]
    public async Task VerifiedScanSweepsUnseenEntriesEvenWhenAHashIsDeferred()
    {
        const string observed = "observed.bin";
        WriteHashFixtures(observed);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        SqliteScanRunRepository scans = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        FileEntry unseen = await entries.UpsertAsync(root.Id, new("unseen.bin", IndexEntryType.File, 1, Start, Start, Start));
        await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(database, unseen);
        TestClock clock = new(Start);
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, readHashFile: (_, _, _, token) =>
        {
            clock.Advance(HashBudget);
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The read should be cancelled by its file budget.");
        });
        RootScanRunner runner = new(scans, new(new(roots, reader, clock, RootEnumerationLimits.MaximumDepth), entries, clock), clock);

        RootScanResult result = await runner.RunAsync(root.Id, ScanType.Reconciliation, Budget, HashBudget);

        Assert.Equal(ScanStatus.Completed, result.Finish.Status);
        Assert.True(result.Collection.Enumeration.Exhausted);
        Assert.Equal(new KeyValuePair<RootHashOutcome, long>(RootHashOutcome.Deferred, 1), Assert.Single(result.Collection.HashCounts));
        Assert.False(result.Collection.HashCoverageComplete);
        Assert.Null((await ReadEntryAsync(entries, root.Id, observed)).Sha256);
        Assert.True((await ReadEntryAsync(entries, root.Id, unseen.RelativePath)).IsDeleted);
        Assert.Empty(await FtsAssertions.FtsRowIdsAsync(database, "stale"));
        ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
        Assert.True(snapshot.VerifiedEnd);
        Assert.Equal(new ScanProgress(1, 1, 0), snapshot.Progress);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyDictionary<RootEnumerationGap, long>>(snapshot.GapCounts));
    }

    [WindowsFact]
    public async Task PersistsBoundsCheckedHashesAndSkipsCurrentRevisionsOnRepeat()
    {
        Directory.CreateDirectory(Path.Combine(Selected, "nested"));
        Dictionary<string, byte[]> fixtures = new()
        {
            ["empty.bin"] = [],
            ["exact.bin"] = new byte[64 * 1024],
            [@"nested\large.bin"] = new byte[3 * 64 * 1024 + 17],
        };
        foreach ((string name, byte[] bytes) in fixtures)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = (byte)(i % 251);
            }

            File.WriteAllBytes(Path.Combine(Selected, name), bytes);
        }

        CreateFixtureHardLink(Path.Combine(Selected, "alias.bin"), Path.Combine(Selected, "exact.bin"));
        fixtures.Add("alias.bin", fixtures["exact.bin"]);
        int opens = 0;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            opens++;
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        }, readHashFile: (handle, buffer, offset, token) =>
        {
            Assert.True(handle.IsAsync);
            Assert.InRange(buffer.Length, 1, 64 * 1024);
            return RandomAccess.ReadAsync(handle, buffer, offset, token);
        });

        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, scans) = await StartHashScanAsync(database);
        RootMetadataCollector collector = new(new(roots, reader), entries);
        RootMetadataCollectionResult metadata = await collector.CollectAsync(run, Budget);
        Assert.True(metadata.Enumeration.Exhausted);
        Assert.False(metadata.HashCoverageComplete);
        Assert.Empty(metadata.HashCounts);
        Assert.Equal(0, opens);
        Assert.Null((await ReadEntryAsync(entries, root.Id, "exact.bin")).Sha256);

        run = await RestartHashScanAsync(scans, run);
        RootMetadataCollectionResult initial = await collector.CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(initial.HashCoverageComplete, initial.Enumeration.Failure?.ToString());
        Assert.Equal(fixtures.Count, initial.HashCounts[RootHashOutcome.Hashed]);
        Assert.Equal(fixtures.Count, opens);
        Dictionary<string, FileEntry> files = [];
        foreach ((string name, byte[] bytes) in fixtures)
        {
            FileEntry file = await ReadEntryAsync(entries, root.Id, name);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), file.Sha256);
            files.Add(name, file);
        }

        Assert.NotEqual(files["exact.bin"].Id, files["alias.bin"].Id);
        Assert.Equal(files["exact.bin"].VolumeFileIdentity, files["alias.bin"].VolumeFileIdentity);
        Assert.Null((await ReadEntryAsync(entries, root.Id, "nested")).Sha256);

        run = await RestartHashScanAsync(scans, run);
        RootMetadataCollectionResult repeat = await collector.CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(repeat.HashCoverageComplete, repeat.Enumeration.Failure?.ToString());
        Assert.Equal(fixtures.Count, repeat.HashCounts[RootHashOutcome.SkippedCurrent]);
        Assert.Equal(fixtures.Count, opens);
        foreach ((string name, FileEntry original) in files)
        {
            FileEntry file = await ReadEntryAsync(entries, root.Id, name);
            Assert.Equal(original.Revision, file.Revision);
            Assert.Equal(original.Sha256, file.Sha256);
        }
    }

    [WindowsFact]
    public async Task RehashesSameSizeRewriteThatPreservesLastWriteTime()
    {
        const string name = "rewritten.bin";
        WriteHashFixtures("unchanged.bin");
        string path = Path.Combine(Selected, name);
        File.WriteAllBytes(path, "old"u8.ToArray());
        File.SetLastWriteTimeUtc(path, Start.UtcDateTime);
        DateTime lastWriteTime = File.GetLastWriteTimeUtc(path);
        PrimeHashFixture(path);
        StableFileChangeTimes snapshots = new(path, Path.Combine(Selected, "unchanged.bin"));

        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, scans) = await StartHashScanAsync(database);
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read);
        RootMetadataCollector collector = new(new(roots, reader), entries);
        RootMetadataCollectionResult initial = await collector.CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(initial.HashCoverageComplete, initial.Enumeration.Failure?.ToString());
        FileEntry original = await ReadEntryAsync(entries, root.Id, name);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("old"u8)), original.Sha256);

        // Keep the writes on separate filesystem clock ticks even on a low-resolution system clock.
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        using (FileStream writer = File.Open(path, FileMode.Open, FileAccess.Write))
        {
            writer.Write("new"u8);
        }

        File.SetLastWriteTimeUtc(path, lastWriteTime);
        Assert.Equal(lastWriteTime, File.GetLastWriteTimeUtc(path));
        PrimeHashFixture(path);
        snapshots.Capture(path);

        run = await RestartHashScanAsync(scans, run);
        RootMetadataCollectionResult repeat = await collector.CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(repeat.HashCoverageComplete, DescribeHashOutcomes(repeat));
        Assert.Equal(1, repeat.HashCounts[RootHashOutcome.Hashed]);
        Assert.Equal(1, repeat.HashCounts[RootHashOutcome.SkippedCurrent]);
        FileEntry rewritten = await ReadEntryAsync(entries, root.Id, name);
        Assert.Equal(original.Id, rewritten.Id);
        Assert.Equal(original.VolumeFileIdentity, rewritten.VolumeFileIdentity);
        Assert.Equal(original.SizeBytes, rewritten.SizeBytes);
        Assert.Equal(original.CreatedAtFs, rewritten.CreatedAtFs);
        Assert.Equal(original.ModifiedAtFs, rewritten.ModifiedAtFs);
        Assert.NotEqual(original.NtfsChangeTimeTicks, rewritten.NtfsChangeTimeTicks);
        Assert.Equal(original.Revision + 1, rewritten.Revision);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("new"u8)), rewritten.Sha256);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusyOpenOrReadDoesNotPreventHashingASibling(bool useRangeLock)
    {
        const string busy = "a-busy.bin", safe = "z-safe.bin";
        WriteHashFixtures(busy, safe);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, scans) = await StartHashScanAsync(database);
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, readBasicInfo: StableChangeTimeFor(safe));
        RootMetadataCollector collector = new(new(roots, reader), entries);
        using (FileStream held = File.Open(Path.Combine(Selected, busy), FileMode.Open,
            useRangeLock ? FileAccess.Read : FileAccess.Write, FileShare.ReadWrite))
        {
            if (useRangeLock)
            {
                held.Lock(0, 1);
            }

            RootMetadataCollectionResult result = await collector.CollectAndHashAsync(run, Budget, HashBudget);
            Assert.True(result.Enumeration.Exhausted, result.Enumeration.Failure?.ToString());
            Assert.False(result.HashCoverageComplete);
            Assert.Equal(1, result.HashCounts[RootHashOutcome.Busy]);
            Assert.Null((await ReadEntryAsync(entries, root.Id, busy)).Sha256);
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, safe)).Sha256);
        }

        PrimeHashFixture(Path.Combine(Selected, busy));
        run = await RestartHashScanAsync(scans, run);
        RootMetadataCollectionResult retry = await collector.CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(retry.HashCoverageComplete, DescribeHashOutcomes(retry));
        Assert.Equal(1, retry.HashCounts.GetValueOrDefault(RootHashOutcome.Hashed));
        Assert.Equal(1, retry.HashCounts.GetValueOrDefault(RootHashOutcome.SkippedCurrent));
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacedLeafOrChangedNativeSnapshotDiscardsDigestUntilRescan(bool swap)
    {
        const string watched = "a-watched.bin", sibling = "z-safe.bin";
        WriteHashFixtures(watched, sibling);
        string path = Path.Combine(Selected, watched);
        StableFileChangeTimes snapshots = new(path, Path.Combine(Selected, sibling));
        string replacement = Path.Combine(_fixture, "replacement.bin");
        File.WriteAllText(replacement, "different synthetic bytes");
        SafeFileHandle? watchedHandle = null;
        bool readWatched = false;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            if (swap && name == watched)
            {
                File.Move(path, Path.Combine(_fixture, "previous.bin"));
                File.Move(replacement, path);
            }

            SafeFileHandle handle = RootDirectoryHandles.OpenFileForHash(parent, name);
            if (name == watched)
            {
                watchedHandle = handle;
            }

            return handle;
        }, readHashFile: (handle, buffer, offset, token) =>
        {
            if (handle == watchedHandle)
            {
                readWatched = true;
            }

            return RandomAccess.ReadAsync(handle, buffer, offset, token);
        }, readBasicInfo: handle =>
        {
            RootDirectoryHandles.BasicInfo basic = snapshots.Read(handle);
            if (handle == watchedHandle && readWatched)
            {
                basic.ChangeTime++;
            }

            return basic;
        });

        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, scans) = await StartHashScanAsync(database);
        RootMetadataCollectionResult first = await new RootMetadataCollector(new(roots, reader), entries)
            .CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(first.Enumeration.Exhausted, first.Enumeration.Failure?.ToString());
        Assert.False(first.HashCoverageComplete);
        Assert.Equal(1, first.HashCounts[RootHashOutcome.Changed]);
        Assert.Equal(1, first.HashCounts[RootHashOutcome.Hashed]);
        Assert.Equal(!swap, readWatched);
        Assert.True(Assert.IsType<SafeFileHandle>(watchedHandle).IsClosed);
        FileEntry stale = await ReadEntryAsync(entries, root.Id, watched);
        Assert.Null(stale.Sha256);

        if (swap)
        {
            snapshots.Capture(path);
        }

        run = await RestartHashScanAsync(scans, run);
        WindowsEnrolledTreeReader retryReader = new(WindowsDirectoryCursor.QueryPage, readBasicInfo: snapshots.Read);
        RootMetadataCollectionResult retry = await new RootMetadataCollector(new(roots, retryReader), entries)
            .CollectAndHashAsync(run, Budget, HashBudget);
        Assert.True(retry.HashCoverageComplete, retry.Enumeration.Failure?.ToString() ?? DescribeHashOutcomes(retry));
        FileEntry current = await ReadEntryAsync(entries, root.Id, watched);
        Assert.Equal(stale.Revision + (swap ? 1 : 0), current.Revision);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), current.Sha256);
    }

    [WindowsTheory]
    [InlineData("file")]
    [InlineData("root")]
    [InlineData("caller")]
    [InlineData("policy")]
    public async Task CancellingABlockedHashClosesItsHandleAndDoesNotPublish(string trigger)
    {
        const string prior = "a-prior.bin", blocked = "b-blocked.bin", safe = "z-safe.bin";
        WriteHashFixtures(prior, blocked, safe);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, scans) = await StartHashScanAsync(database);
        var readBasicInfo = StableChangeTimeFor(prior, blocked, safe);
        TestClock clock = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SafeFileHandle? blockedHandle = null;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            SafeFileHandle handle = RootDirectoryHandles.OpenFileForHash(parent, name);
            if (name == blocked)
            {
                blockedHandle = handle;
            }

            return handle;
        }, readHashFile: async (handle, buffer, offset, token) =>
        {
            if (handle == blockedHandle)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return await RandomAccess.ReadAsync(handle, buffer, offset, token);
        }, readBasicInfo: readBasicInfo);
        TimeSpan fileBudget = TimeSpan.FromSeconds(1);
        TimeSpan rootBudget = TimeSpan.FromSeconds(3);
        RootMetadataCollector collector = new(new RootTreeEnumerator(roots, reader, clock, 4), entries, clock);
        using CancellationTokenSource cancellation = new();
        Task<RootMetadataCollectionResult> collecting = collector.CollectAndHashAsync(
            run, rootBudget, fileBudget, cancellation.Token);
        RootMetadataCollectionResult result;
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            Assert.Throws<IOException>(() =>
            {
                using FileStream writer = File.Open(Path.Combine(Selected, blocked), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            });
            switch (trigger)
            {
                case "file":
                    clock.Advance(fileBudget);
                    break;
                case "root":
                    clock.Advance(rootBudget);
                    break;
                case "caller":
                    await cancellation.CancelAsync();
                    break;
                case "policy":
                    await roots.UpdateStateAsync(root.Id, false, IndexRootStatus.Paused, Start.AddSeconds(1));
                    clock.Advance(TimeSpan.FromMilliseconds(250));
                    break;
            }

            result = await collecting.WaitAsync(TestTimeout);
        }
        finally
        {
            await cancellation.CancelAsync();
            await collecting.WaitAsync(TestTimeout);
        }

        Assert.False(result.HashCoverageComplete);
        Assert.True(Assert.IsType<SafeFileHandle>(blockedHandle).IsClosed);
        using (File.Open(Path.Combine(Selected, blocked), FileMode.Open, FileAccess.Write)) { }

        Assert.Null((await ReadEntryAsync(entries, root.Id, blocked)).Sha256);
        if (trigger == "file")
        {
            Assert.True(result.Enumeration.Exhausted);
            Assert.Equal(1, result.HashCounts[RootHashOutcome.Deferred]);
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, safe)).Sha256);
        }
        else
        {
            RootEnumerationFailure expected = trigger switch
            {
                "root" => RootEnumerationFailure.Deadline,
                "caller" => RootEnumerationFailure.Cancelled,
                _ => RootEnumerationFailure.PolicyChanged,
            };
            Assert.Equal(expected, result.Enumeration.Failure);
            Assert.Null(await entries.GetByPathAsync(root.Id, safe));
        }

        if (trigger != "policy")
        {
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, prior)).Sha256);
            PrimeHashFixture(Path.Combine(Selected, blocked));
            run = await RestartHashScanAsync(scans, run);
            WindowsEnrolledTreeReader retryReader = new(WindowsDirectoryCursor.QueryPage, readBasicInfo: readBasicInfo);
            RootMetadataCollector retrying = new(new(roots, retryReader), entries);
            RootMetadataCollectionResult retry = await retrying.CollectAndHashAsync(run, Budget, HashBudget);
            Assert.True(retry.HashCoverageComplete, DescribeHashOutcomes(retry));
            Assert.Equal(trigger == "file" ? 1 : 2, retry.HashCounts.GetValueOrDefault(RootHashOutcome.Hashed));
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, blocked)).Sha256);
            Assert.Equal(trigger == "file" ? 2 : 1, retry.HashCounts.GetValueOrDefault(RootHashOutcome.SkippedCurrent));
        }
    }

    [WindowsFact]
    public async Task PublicationDoesNotHoldTheFileOpenOrUseTheReadDeadline()
    {
        const string name = "synthetic.bin";
        WriteHashFixtures(name);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        TestClock clock = new();
        TimeSpan fileBudget = TimeSpan.FromMilliseconds(500);
        TestScanRepository repository = new(entries.IsScanContextCurrentAsync, entries.UpsertFromScanAsync,
            entries.CheckHashEligibilityAsync, async (context, id, revision, identity, digest, token) =>
            {
                using (File.Open(Path.Combine(Selected, name), FileMode.Open, FileAccess.Write)) { }

                clock.Advance(fileBudget + TimeSpan.FromMilliseconds(1));
                return await entries.TryCommitHashAsync(context, id, revision, identity, digest, token);
            });
        RootMetadataCollector collector = new(new RootTreeEnumerator(roots, new WindowsEnrolledTreeReader(), clock, 4),
            repository, clock);

        RootMetadataCollectionResult result = await collector.CollectAndHashAsync(run, Budget, fileBudget);
        Assert.True(result.HashCoverageComplete, result.Enumeration.Failure?.ToString());
        Assert.Equal(1, result.HashCounts[RootHashOutcome.Hashed]);
        Assert.NotNull((await ReadEntryAsync(entries, root.Id, name)).Sha256);
    }

    [WindowsTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExclusionEditsAtAdmissionOrCommitPreventStaleWork(bool atCommit, bool rawInsert)
    {
        const string first = "a-first.bin", second = "z-second.bin";
        WriteHashFixtures(first, second);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        async Task EditAsync(CancellationToken token)
        {
            if (rawInsert)
            {
                await SqliteFileEntryRepositoryTests.InsertRawExclusionAsync(database, root.Id, first, recursive: false);
            }
            else
            {
                await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new(first, false)], Start, token);
            }
        }

        int contentOpens = 0;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            contentOpens++;
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        });
        TestScanRepository repository = new(entries.IsScanContextCurrentAsync, entries.UpsertFromScanAsync,
            async (context, id, revision, identity, token) =>
            {
                if (!atCommit)
                {
                    await EditAsync(token);
                }

                return await entries.CheckHashEligibilityAsync(context, id, revision, identity, token);
            }, async (context, id, revision, identity, digest, token) =>
            {
                Assert.True(atCommit);
                await EditAsync(token);
                return await entries.TryCommitHashAsync(context, id, revision, identity, digest, token);
            });
        TestClock clock = new();
        RootMetadataCollector collector = new(new RootTreeEnumerator(roots, reader, clock, 4), repository, clock);

        RootMetadataCollectionResult result = await collector.CollectAndHashAsync(run, Budget, HashBudget);

        Assert.False(result.HashCoverageComplete);
        Assert.Equal(rawInsert ? RootEnumerationFailure.ExclusionPolicyMismatch : RootEnumerationFailure.ScanContextStale,
            result.Enumeration.Failure);
        Assert.Equal(atCommit ? 1 : 0, contentOpens);
        Assert.Null((await ReadEntryAsync(entries, root.Id, first)).Sha256);
        Assert.Null(await entries.GetByPathAsync(root.Id, second));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAtHashAdmissionOrCommitPreventsPublicationAndFurtherReads(bool atCommit)
    {
        const string first = "a-first.bin", second = "z-second.bin";
        WriteHashFixtures(first, second);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        using CancellationTokenSource cancellation = new();
        int opens = 0;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            Assert.Equal(first, name);
            opens++;
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        });
        TestScanRepository repository = new(entries.IsScanContextCurrentAsync, entries.UpsertFromScanAsync,
            async (context, id, revision, identity, token) =>
            {
                if (!atCommit)
                {
                    await cancellation.CancelAsync();
                }

                return await entries.CheckHashEligibilityAsync(context, id, revision, identity, token);
            }, async (context, id, revision, identity, digest, token) =>
            {
                Assert.True(atCommit);
                await cancellation.CancelAsync();
                return await entries.TryCommitHashAsync(context, id, revision, identity, digest, token);
            });

        RootMetadataCollectionResult result = await new RootMetadataCollector(new(roots, reader), repository)
            .CollectAndHashAsync(run, Budget, HashBudget, cancellation.Token);

        Assert.Equal(RootEnumerationFailure.Cancelled, result.Enumeration.Failure);
        Assert.False(result.HashCoverageComplete);
        Assert.Equal(atCommit ? 1 : 0, opens);
        Assert.Null((await ReadEntryAsync(entries, root.Id, first)).Sha256);
        Assert.Null(await entries.GetByPathAsync(root.Id, second));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExclusionLookupFailuresPreventPublicationAndFurtherReads(bool atCommit)
    {
        WriteHashFixtures("a-first.bin", "z-second.bin");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        int opens = 0;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            opens++;
            return RootDirectoryHandles.OpenFileForHash(parent, name);
        });
        TestScanRepository repository = new(entries.IsScanContextCurrentAsync, entries.UpsertFromScanAsync,
            (context, id, revision, identity, token) => atCommit
                ? entries.CheckHashEligibilityAsync(context, id, revision, identity, token)
                : throw new ScanContextReadException(new IOException("Synthetic admission failure.")),
            (_, _, _, _, _, _) => throw new ScanContextReadException(new IOException("Synthetic commit lookup failure.")));
        RootMetadataCollectionResult result = await new RootMetadataCollector(new(roots, reader), repository)
            .CollectAndHashAsync(run, Budget, HashBudget);

        Assert.Equal(RootEnumerationFailure.ScanContextReadFailed, result.Enumeration.Failure);
        Assert.Equal(atCommit ? 1 : 0, opens);
        Assert.Null((await ReadEntryAsync(entries, root.Id, "a-first.bin")).Sha256);
        Assert.Null(await entries.GetByPathAsync(root.Id, "z-second.bin"));
    }

    [WindowsFact]
    public async Task OnlyCurrentFileCapabilitiesCanOpenContentOnce()
    {
        WriteHashFixtures("a-first.bin", "b-next.bin", "c-last.bin", "z-offline.bin");
        Directory.CreateDirectory(Path.Combine(Selected, "folder"));
        Action restore = MarkOffline(Path.Combine(Selected, "z-offline.bin"));
        try
        {
            IndexRoot root = OpenSyntheticRoot();
            int opens = 0;
            WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
            {
                opens++;
                return RootDirectoryHandles.OpenFileForHash(parent, name);
            });
            RootExclusionSnapshot exclusions = EmptyExclusions(root);
            using (IEnrolledTreeCursor metadata = reader.Open(root, exclusions, 4, RootEnumerationMode.Metadata))
            {
                Assert.True(metadata.TryReadNext(out RootEnumerationRecord? record, default));
                Assert.Null(Assert.IsType<RootEnumerationRecord.VerifiedEntry>(record).Hash);
            }

            using IEnrolledTreeCursor cursor = reader.Open(root, exclusions, 4, RootEnumerationMode.MetadataAndHash);
            IVerifiedFileHash first = ReadHashCapability(cursor);
            Assert.Equal(FileHashOutcome.Verified, (await first.HashAsync(default)).Outcome);
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.HashAsync(default).AsTask());
            IVerifiedFileHash next = ReadHashCapability(cursor);
            IVerifiedFileHash last = ReadHashCapability(cursor);
            await Assert.ThrowsAsync<InvalidOperationException>(() => next.HashAsync(default).AsTask());
            Assert.True(cursor.TryReadNext(out RootEnumerationRecord? directory, default));
            Assert.Null(Assert.IsType<RootEnumerationRecord.VerifiedEntry>(directory).Hash);
            Assert.True(cursor.TryReadNext(out RootEnumerationRecord? gap, default));
            Assert.Equal(RootEnumerationGap.PlaceholderSkipped, Assert.IsType<RootEnumerationRecord.Gap>(gap).Reason);
            Assert.Equal(1, opens);

            cursor.Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(() => last.HashAsync(default).AsTask());
            using IEnrolledTreeCursor disposed = reader.Open(root, exclusions, 4, RootEnumerationMode.MetadataAndHash);
            IVerifiedFileHash held = ReadHashCapability(disposed);
            disposed.Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(() => held.HashAsync(default).AsTask());

            IVerifiedFileHash? escaped = null;
            await new RootTreeEnumerator(new TestRootRepository(root), reader)
                .EnumerateMetadataAndHashAsync(CreateSyntheticRun(root), (_, hash, _, _) =>
                {
                    escaped ??= hash;
                    return ValueTask.FromResult(RootMetadataOutcome.Continue);
                }, (_, _) => Task.FromResult(true), checkpoint: null, Budget, default);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => Assert.IsAssignableFrom<IVerifiedFileHash>(escaped).HashAsync(default).AsTask());
            Assert.Equal(1, opens);
        }
        finally
        {
            restore();
        }
    }

    [WindowsTheory]
    [InlineData(0x00000108u, true, FileHashOutcome.Busy)]
    [InlineData(0xC0000054u, true, FileHashOutcome.Busy)]
    [InlineData(33u, false, FileHashOutcome.Busy)]
    [InlineData(0xC0000056u, true, FileHashOutcome.Changed)]
    [InlineData(2u, false, FileHashOutcome.Changed)]
    [InlineData(23u, false, FileHashOutcome.ReadFailed)]
    [InlineData(0xC0000906u, true, FileHashOutcome.ReadFailed)]
    [InlineData(362u, false, FileHashOutcome.ReadFailed)]
    [InlineData(0xC000CF01u, true, FileHashOutcome.ReadFailed)]
    [InlineData(1117u, false, FileHashOutcome.ReadFailed)]
    [InlineData(0xC0000098u, true, FileHashOutcome.VolumeUnavailable)]
    [InlineData(0xC000026Eu, true, FileHashOutcome.VolumeUnavailable)]
    [InlineData(0xC000014Fu, true, FileHashOutcome.VolumeUnavailable)]
    [InlineData(1005u, false, FileHashOutcome.VolumeUnavailable)]
    [InlineData(1167u, false, FileHashOutcome.VolumeUnavailable)]
    [InlineData(0xC000004Bu, true, null)]
    [InlineData(0xC000009Au, true, null)]
    [InlineData(0xC000009Eu, true, null)]
    [InlineData(31u, false, null)]
    public void HashErrorsHaveStableFileOrVolumeOutcomes(uint code, bool ntStatus, FileHashOutcome? outcome)
    {
        Exception error = ntStatus ? new DirectoryNativeException(unchecked((int)code), isNtStatus: true)
            : new IOException("Synthetic read failure.", unchecked((int)(0x80070000u | code)));
        Assert.Equal(outcome, WindowsDirectoryErrors.ForHash(error));
    }

    [WindowsTheory]
    [InlineData(0xC0000906u, true, false, null)]
    [InlineData(5u, false, false, null)]
    [InlineData(0xC000026Eu, true, false, RootEnumerationFailure.VolumeUnavailable)]
    [InlineData(0xC000026Eu, true, true, RootEnumerationFailure.VolumeUnavailable)]
    [InlineData(31u, false, false, RootEnumerationFailure.ConsumerFailed)]
    public async Task HashReadErrorsReportTheRightWalkOutcomeAndReleaseTheHandle(
        uint code, bool ntStatus, bool expireFileBudget, RootEnumerationFailure? failure)
    {
        const string failed = "a-failed.bin", sibling = "z-sibling.bin";
        WriteHashFixtures(failed, sibling);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        var (root, run, roots, entries, _) = await StartHashScanAsync(database);
        TestClock clock = new();
        SafeFileHandle? failedHandle = null;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openHashFile: (parent, name) =>
        {
            SafeFileHandle handle = RootDirectoryHandles.OpenFileForHash(parent, name);
            if (name == failed)
            {
                failedHandle = handle;
            }

            return handle;
        }, readHashFile: (handle, buffer, offset, token) =>
        {
            if (handle != failedHandle)
            {
                return RandomAccess.ReadAsync(handle, buffer, offset, token);
            }

            if (expireFileBudget)
            {
                clock.Advance(HashBudget + TimeSpan.FromMilliseconds(1));
            }

            if (ntStatus)
            {
                throw new DirectoryNativeException(unchecked((int)code), isNtStatus: true);
            }

            throw code == 5
                ? new UnauthorizedAccessException()
                : new IOException("Synthetic read failure.", unchecked((int)(0x80070000u | code)));
        });
        RootMetadataCollector collector = new(new RootTreeEnumerator(roots, reader, clock, 4), entries, clock);

        RootMetadataCollectionResult result = await collector.CollectAndHashAsync(run, Budget, HashBudget);

        Assert.Equal(failure, result.Enumeration.Failure);
        Assert.Equal(failure is null, result.Enumeration.Exhausted);
        Assert.False(result.HashCoverageComplete);
        Assert.Null((await ReadEntryAsync(entries, root.Id, failed)).Sha256);
        Assert.True(Assert.IsType<SafeFileHandle>(failedHandle).IsClosed);
        using FileStream reopened = File.Open(Path.Combine(Selected, failed), FileMode.Open, FileAccess.Write);
        if (failure is null)
        {
            Assert.Equal(1, result.HashCounts[RootHashOutcome.ReadFailed]);
            Assert.NotNull((await ReadEntryAsync(entries, root.Id, sibling)).Sha256);
        }
        else
        {
            Assert.Empty(result.HashCounts);
            Assert.Null(await entries.GetByPathAsync(root.Id, sibling));
        }
    }

    private void WriteHashFixtures(params string[] names)
    {
        Directory.CreateDirectory(Selected);
        foreach (string name in names)
        {
            string path = Path.Combine(Selected, name);
            File.WriteAllText(path, "synthetic test bytes");
            PrimeHashFixture(path);
        }
    }

    internal static void PrimeHashFixture(string path)
    {
        // A first data open can update NTFS ChangeTime. Prime the synthetic fixture before taking snapshots.
        using SafeFileHandle file = OpenHashFixtureReader(path);
        _ = RandomAccess.Read(file, stackalloc byte[1], 0);
    }

    private static SafeFileHandle OpenHashFixtureReader(string path)
    {
        using SafeFileHandle directory = RootDirectoryHandles.OpenDirectory(
            @"\??\" + Path.GetDirectoryName(path), parent: null, list: false, forScan: true);
        return RootDirectoryHandles.OpenFileForHash(directory, Path.GetFileName(path));
    }

    private Func<SafeFileHandle, RootDirectoryHandles.BasicInfo> StableChangeTimeFor(params string[] unchanged) =>
        new StableFileChangeTimes(unchanged.Select(name => Path.Combine(Selected, name)).ToArray()).Read;

    // NTFS can advance ChangeTime during a data open even without a fixture write.
    internal sealed class StableFileChangeTimes
    {
        private readonly ConcurrentDictionary<Guid, long> _changeTimes = new();

        internal StableFileChangeTimes(params string[] paths)
        {
            foreach (string path in paths)
            {
                Capture(path);
            }
        }

        internal void Capture(string path)
        {
            using SafeFileHandle file = OpenHashFixtureReader(path);
            _changeTimes[RootDirectoryHandles.GetIdentity(file).Id] = RootDirectoryHandles.GetBasicInfo(file).ChangeTime;
        }

        internal RootDirectoryHandles.BasicInfo Read(SafeFileHandle handle)
        {
            RootDirectoryHandles.BasicInfo basic = RootDirectoryHandles.GetBasicInfo(handle);
            if (_changeTimes.TryGetValue(RootDirectoryHandles.GetIdentity(handle).Id, out long stableChangeTime))
            {
                basic.ChangeTime = stableChangeTime;
            }

            return basic;
        }
    }

    private async Task<(IndexRoot Root, ScanRun Run, SqliteIndexRootRepository Roots,
        SqliteFileEntryRepository Entries, SqliteScanRunRepository Scans)> StartHashScanAsync(
        SqliteConnectionFactory database, IReadOnlyList<IndexPathExclusion>? exclusions = null)
    {
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        SqliteScanRunRepository scans = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        if (exclusions is not null)
        {
            root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, exclusions, Start);
        }

        ScanRun run = await scans.StartAsync(root.Id, ScanType.Initial, Start);
        return (root, run, roots, entries, scans);
    }

    private static async Task<ScanRun> RestartHashScanAsync(SqliteScanRunRepository scans, ScanRun run)
    {
        DateTimeOffset nextStart = Start.AddSeconds(run.Generation * 2);
        await scans.FinishAsync(run, ScanTerminalReason.Cancelled, nextStart.AddSeconds(-1));
        return await scans.StartAsync(run.RootId, ScanType.Reconciliation, nextStart);
    }

    private static async Task<FileEntry> ReadEntryAsync(SqliteFileEntryRepository entries, long rootId, string name) =>
        Assert.IsType<FileEntry>(await entries.GetByPathAsync(rootId, name));

    private static IVerifiedFileHash ReadHashCapability(IEnrolledTreeCursor cursor)
    {
        Assert.True(cursor.TryReadNext(out RootEnumerationRecord? record, default));
        return Assert.IsAssignableFrom<IVerifiedFileHash>(Assert.IsType<RootEnumerationRecord.VerifiedEntry>(record).Hash);
    }
}
