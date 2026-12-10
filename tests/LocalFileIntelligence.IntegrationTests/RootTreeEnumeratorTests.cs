using System.Diagnostics.CodeAnalysis;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class RootTreeEnumeratorTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly IndexRoot EnabledRoot = new(1, @"C:\Synthetic", @"C:\SYNTHETIC", "Synthetic", true,
        IndexRootStatus.Ready, "volume", "directory", 2, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null);
    private static readonly ScanRun Run = new(4, EnabledRoot.Id, 1, EnabledRoot.PolicyRevision, Guid.NewGuid());

    [Fact]
    public void EveryWalkFailureHasAnExplicitRedactedTerminalClassification()
    {
        const ScanStatus incomplete = ScanStatus.Incomplete, failed = ScanStatus.Failed;
        const ScanRootEffect ready = ScanRootEffect.ReadyOrPending, error = ScanRootEffect.Error;
        (RootEnumerationFailure Failure, ScanTerminalReason Reason, string Code, ScanStatus Status, ScanRootEffect Effect)[] cases =
        [
            (RootEnumerationFailure.RootIneligible, ScanTerminalReason.RootIneligible, "root_ineligible", incomplete, ready),
            (RootEnumerationFailure.RootNotFound, ScanTerminalReason.RootNotFound, "root_not_found", incomplete, ScanRootEffect.None),
            (RootEnumerationFailure.RootMissing, ScanTerminalReason.RootMissing, "root_missing", failed, error),
            (RootEnumerationFailure.RootAccessDenied, ScanTerminalReason.RootAccessDenied, "root_access_denied", failed, error),
            (RootEnumerationFailure.RootReplaced, ScanTerminalReason.RootReplaced, "root_replaced", failed, error),
            (RootEnumerationFailure.RootUnsafe, ScanTerminalReason.RootUnsafe, "root_unsafe", failed, error),
            (RootEnumerationFailure.VolumeUnavailable, ScanTerminalReason.VolumeUnavailable, "volume_unavailable", failed, error),
            (RootEnumerationFailure.UnsupportedFileSystem, ScanTerminalReason.UnsupportedFileSystem, "unsupported_file_system", failed, error),
            (RootEnumerationFailure.PolicyChanged, ScanTerminalReason.PolicyChanged, "policy_changed", incomplete, ready),
            (RootEnumerationFailure.PolicyReadFailed, ScanTerminalReason.PolicyReadFailed, "policy_read_failed", incomplete, ready),
            (RootEnumerationFailure.Deadline, ScanTerminalReason.Deadline, "deadline", incomplete, ready),
            (RootEnumerationFailure.Cancelled, ScanTerminalReason.Cancelled, "cancelled", ScanStatus.Cancelled, ScanRootEffect.Pending),
            (RootEnumerationFailure.ConsumerFailed, ScanTerminalReason.ConsumerFailed, "consumer_failed", incomplete, ready),
            (RootEnumerationFailure.NativeProtocolError, ScanTerminalReason.NativeProtocolError, "native_protocol_error", incomplete, ready),
            (RootEnumerationFailure.NativeIoFailed, ScanTerminalReason.NativeIoFailed, "native_io_failed", incomplete, ready),
            (RootEnumerationFailure.ScanContextStale, ScanTerminalReason.ScanContextStale, "scan_context_stale", incomplete, ready),
            (RootEnumerationFailure.ScanContextReadFailed, ScanTerminalReason.ScanContextReadFailed, "scan_context_read_failed", incomplete, ready),
            (RootEnumerationFailure.ExclusionPolicyMismatch, ScanTerminalReason.ExclusionPolicyMismatch, "exclusion_policy_mismatch", incomplete, ready),
            (RootEnumerationFailure.CheckpointWriteFailed, ScanTerminalReason.WriteFailed, "write_failed", incomplete, ready),
        ];
        Assert.Equal(Enum.GetValues<RootEnumerationFailure>(), cases.Select(item => item.Failure).Order());
        foreach (var (failure, reason, code, status, effect) in cases)
        {
            RootEnumerationResult result = new(EnabledRoot.Id, Run.CorrelationId,
                new Dictionary<RootEnumerationGap, long>(), failure, VerifiedEnd: false);
            Assert.Equal(reason, result.ToTerminalReason());
            Assert.Equal(new ScanTermination(code, status, effect), ScanDiagnostics.Describe(reason));
            Assert.Equal(reason, ScanDiagnostics.ParseTerminalCode(code));
        }
    }

    [Fact]
    public void EveryCoverageGapHasAStableCode()
    {
        string[] codes =
        [
            "depth_limit", "unsupported_name", "unsupported_case_sensitivity", "unsupported_entry_type",
            "reparse_not_followed", "placeholder_skipped", "child_denied", "child_busy", "child_replaced",
            "directory_vanished", "file_vanished", "invalid_metadata", "normalized_path_conflict",
        ];
        RootEnumerationGap[] gaps = Enum.GetValues<RootEnumerationGap>();
        Assert.Equal(codes, gaps.Select(ScanDiagnostics.GapCode));
        Assert.Equal(gaps.Select(gap => (RootEnumerationGap?)gap), codes.Select(ScanDiagnostics.ParseGapCode));
    }

    [Fact]
    public async Task EmptyOrPreCancelledSelectionDoesNotLookUpOrOpenARoot()
    {
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(_ => throw new InvalidOperationException("The root must not be read."));
        RootTreeEnumerator enumerator = new(roots, reader);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        Assert.Empty(await enumerator.EnumerateSelectedAsync([], Ignore, Budget, cancellation.Token));
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync(
            [1, 2], Ignore, Budget, cancellation.Token));

        Assert.Equal(1, result.RootId);
        Assert.Equal(ScanTerminalReason.Cancelled, result.ToTerminalReason());
        Assert.Equal(0, roots.Reads);
        Assert.Equal(0, reader.Opens);
    }

    [Theory]
    [InlineData(true, RootEnumerationFailure.RootIneligible)]
    [InlineData(false, RootEnumerationFailure.RootNotFound)]
    public async Task DisabledAndUnknownSelectionsNeverReachTheReader(bool exists, RootEnumerationFailure reason)
    {
        TestRootRepository roots = new(exists ? EnabledRoot with { Enabled = false } : null);
        TestReader reader = new(_ => throw new InvalidOperationException("The root must not be read."));
        RootEnumerationResult result = Assert.Single(await new RootTreeEnumerator(roots, reader)
            .EnumerateSelectedAsync([1], Ignore, Budget));

        Assert.Equal(reason, result.Failure);
        Assert.Equal(exists ? ScanTerminalReason.RootIneligible : ScanTerminalReason.RootNotFound, result.ToTerminalReason());
        Assert.Equal(0, reader.Opens);
    }

    [Theory]
    [InlineData("unreadable", RootEnumerationFailure.PolicyReadFailed)]
    [InlineData("stale", RootEnumerationFailure.PolicyChanged)]
    [InlineData("wrong-root", RootEnumerationFailure.PolicyReadFailed)]
    [InlineData("wrong-revision", RootEnumerationFailure.PolicyReadFailed)]
    public async Task UnusableExclusionSnapshotDoesNotOpenTheTree(string scenario, RootEnumerationFailure failure)
    {
        TestRootRepository roots = new(EnabledRoot)
        {
            ReadExclusions = (id, revision, _) => Task.FromResult<RootExclusionSnapshot?>(scenario switch
            {
                "unreadable" => throw new IndexRootReadException(new IOException("Synthetic read failure.")),
                "stale" => null,
                "wrong-root" => new(id + 1, revision, new([])),
                _ => new(id, revision + 1, new([])),
            }),
        };
        TestReader reader = new(Discovery);

        RootEnumerationResult result = Assert.Single(await new RootTreeEnumerator(roots, reader)
            .EnumerateSelectedAsync([EnabledRoot.Id], Ignore, Budget));

        Assert.Equal(failure, result.Failure);
        Assert.False(result.Exhausted);
        Assert.Equal(0, reader.Opens);
    }

    [Theory]
    [InlineData(true, RootEnumerationFailure.RootIneligible)]
    [InlineData(false, RootEnumerationFailure.RootNotFound)]
    public async Task MetadataPreservesPreOpenRootFailures(bool exists, RootEnumerationFailure reason)
    {
        TestRootRepository roots = new(exists ? EnabledRoot with { Enabled = false, Status = IndexRootStatus.Scanning } : null);
        TestReader reader = new(_ => throw new InvalidOperationException("The root must not be read."));
        TestScanRepository entries = new(
            (_, _) => throw new InvalidOperationException("The scan context must not be read."),
            (_, _, _) => throw new InvalidOperationException("The scan must not write."));
        RootMetadataCollector collector = new(new(roots, reader), entries);

        RootEnumerationResult result = (await collector.CollectAsync(Run, Budget)).Enumeration;

        Assert.Equal(reason, result.Failure);
        Assert.Equal(0, reader.Opens);
    }

    [Fact]
    public async Task DisposedRootRepositoryIsNotReportedAsAnOrdinaryScanFailure()
    {
        TestRootRepository roots = new(EnabledRoot)
        {
            OnRead = () => throw new ObjectDisposedException("Synthetic repository"),
        };
        TestReader reader = new(Discovery);
        RootTreeEnumerator enumerator = new(roots, reader);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => enumerator.EnumerateSelectedAsync([1], Ignore, Budget));

        Assert.Equal(0, reader.Opens);
    }

    [Fact]
    public async Task FrozenClockUsesOnlyBookendReadsForAWideDirectoryWalk()
    {
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(index => index < 1000 ? Discovery(index) : null);
        RootTreeEnumerator enumerator = new(roots, reader, new TestClock(), maximumDepth: 2);
        int consumed = 0;
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            consumed++;
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.True(result.Exhausted);
        Assert.Null(result.ToTerminalReason());
        Assert.Equal(1000, consumed);
        Assert.Equal(2, roots.Reads);
        Assert.Equal(1, reader.Rechecks);
        Assert.True(reader.Disposed);
    }

    [Fact]
    public async Task ActivePullThrottlesPolicyReadsButChecksAgainAtExhaustion()
    {
        TestClock clock = new();
        List<long> lookupMilliseconds = [];
        TestRootRepository roots = new(EnabledRoot)
        {
            OnRead = () => lookupMilliseconds.Add(clock.GetTimestamp() / TimeSpan.TicksPerMillisecond),
        };
        TestReader reader = new(index =>
        {
            if (index < 50)
            {
                return Discovery(index);
            }

            roots.Current = EnabledRoot with { PolicyRevision = 3 };
            return null;
        });
        RootTreeEnumerator enumerator = new(roots, reader, clock, maximumDepth: 2);
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(10));
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.Equal(new long[] { 0, 250, 500, 500 }, lookupMilliseconds);
        Assert.Equal(RootEnumerationFailure.PolicyChanged, result.Failure);
        Assert.False(result.Exhausted);
    }

    [Theory]
    [InlineData(false, 50)]
    [InlineData(true, 49)]
    public async Task ActiveWalkStopsDispatchWhenPolicyRefreshObservesAPauseOrRevisionChange(
        bool revise, int expectedDeliveries)
    {
        TestClock clock = new();
        TimeSpan tick = TimeSpan.FromMilliseconds(10);
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(index =>
        {
            if (revise && index == 49)
            {
                clock.Advance(tick);
            }

            return index < 60 ? Discovery(index) : null;
        });
        RootTreeEnumerator enumerator = new(roots, reader, clock, maximumDepth: 2);
        int delivered = 0;
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            if (++delivered == 30)
            {
                roots.Current = revise ? EnabledRoot with { PolicyRevision = 3 }
                    : EnabledRoot with { Status = IndexRootStatus.Paused };
            }

            clock.Advance(tick);
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.Equal(RootEnumerationFailure.PolicyChanged, result.Failure);
        Assert.Equal(expectedDeliveries, delivered);
        Assert.Equal(50, reader.Reads);
        Assert.Equal(3, roots.Reads);
        Assert.Equal(0, reader.Rechecks);
        Assert.True(reader.Disposed);
    }

    [Fact]
    public async Task ProviderCancellationAfterTheWalkDeadlineIsReportedAsDeadline()
    {
        TestClock clock = new();
        TestReader reader = new(_ =>
        {
            clock.Advance(Budget);
            throw new TaskCanceledException(null, null, new CancellationToken(canceled: true));
        });
        RootTreeEnumerator enumerator = new(new TestRootRepository(EnabledRoot), reader, clock);

        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([1], Ignore, Budget));

        Assert.Equal(RootEnumerationFailure.Deadline, result.Failure);
        Assert.False(result.Exhausted);
        Assert.True(reader.Disposed);
    }

    [Theory]
    [InlineData(false, RootEnumerationFailure.PolicyChanged)]
    [InlineData(true, RootEnumerationFailure.Deadline)]
    public async Task StalledConsumerBackpressuresReadsAndStopsOnPauseOrDeadline(
        bool deadlineExpires, RootEnumerationFailure reason)
    {
        TestClock clock = new();
        TestRootRepository roots = new(EnabledRoot);
        TestReader reader = new(Discovery);
        RootTreeEnumerator enumerator = new(roots, reader, clock, maximumDepth: 2);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cleanup = new();
        Task<IReadOnlyList<RootEnumerationResult>> scan = enumerator.EnumerateSelectedAsync([1], async (_, _, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, deadlineExpires ? TimeSpan.FromMilliseconds(250) : Budget, cleanup.Token);

        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            if (!deadlineExpires)
            {
                roots.Current = EnabledRoot with { Status = IndexRootStatus.Paused };
            }

            clock.Advance(TimeSpan.FromMilliseconds(249));
            Assert.Equal(1, roots.Reads);
            Assert.Equal(1, reader.Reads);
            Assert.False(scan.IsCompleted);

            clock.Advance(TimeSpan.FromMilliseconds(1));
            RootEnumerationResult result = Assert.Single(await scan.WaitAsync(TestTimeout));
            Assert.Equal(reason, result.Failure);
            Assert.Equal(deadlineExpires ? ScanTerminalReason.Deadline : ScanTerminalReason.PolicyChanged, result.ToTerminalReason());
            Assert.Equal(1, reader.Reads);
            Assert.Equal(0, reader.Rechecks);
            Assert.True(reader.Disposed);
        }
        finally
        {
            await cleanup.CancelAsync();
            await scan.WaitAsync(TestTimeout);
        }
    }

    [Theory]
    [InlineData(IndexEntryType.File)]
    [InlineData(IndexEntryType.Directory)]
    public async Task MetadataConflictSkipsOnlyTheRejectedEntryOrSubtree(IndexEntryType type)
    {
        List<RootEnumerationRecord> records =
        [
            Verified("parent", IndexEntryType.Directory),
            Verified(@"parent\First", type),
            Verified(@"parent\first", type),
        ];
        if (type == IndexEntryType.Directory)
        {
            records.Add(Verified(@"parent\first\descendant.txt"));
        }

        records.Add(Verified(@"parent\later.txt"));
        records.Add(Verified("last.txt"));
        TestReader reader = new(index => index < records.Count ? records[index] : null,
            subtreeSize: type == IndexEntryType.Directory ? 1 : 0);
        List<string> attempted = [];
        List<string> written = [];
        TestScanRepository entries = new(CurrentContext, (context, observation, _) =>
        {
            attempted.Add(observation.RelativePath);
            if (observation.RelativePath == @"parent\first")
            {
                return Task.FromResult(new ScanObservationResult(ScanObservationOutcome.Conflict));
            }

            written.Add(observation.RelativePath);
            return Task.FromResult(Applied(context, observation));
        });

        RootMetadataCollectionResult result = await Collector(reader, entries).CollectAsync(Run, Budget);

        Assert.Equal(Run, result.Context.Run);
        Assert.Equal(Run.CorrelationId, result.Enumeration.CorrelationId);
        Assert.Null(result.Enumeration.Failure);
        Assert.Equal(ScanTerminalReason.CoverageGaps, result.Enumeration.ToTerminalReason());
        Assert.Equal(1, result.Enumeration.GapCounts[RootEnumerationGap.NormalizedPathConflict]);
        Assert.Equal(new[] { "parent", @"parent\First", @"parent\first", @"parent\later.txt", "last.txt" }, attempted);
        Assert.Equal(new[] { "parent", @"parent\First", @"parent\later.txt", "last.txt" }, written);
        Assert.Equal(type == IndexEntryType.Directory ? 1 : 0, reader.Skips);
    }

    [Theory]
    [InlineData("revision", 0, 0, RootEnumerationFailure.ScanContextStale)]
    [InlineData("before-open", 1, 0, RootEnumerationFailure.ScanContextStale)]
    [InlineData("at-end", 2, 1, RootEnumerationFailure.ScanContextStale)]
    [InlineData("read-error", 1, 0, RootEnumerationFailure.ScanContextReadFailed)]
    public async Task EmptyMetadataWalkRequiresCurrentContextAtBothBookends(
        string scenario, int expectedChecks, int expectedOpens, RootEnumerationFailure failure)
    {
        TestReader reader = new(_ => null);
        int checks = 0;
        TestScanRepository entries = new((_, _) =>
        {
            checks++;
            return scenario == "read-error"
                ? Task.FromException<bool>(new ScanContextReadException(new IOException("Synthetic read failure.")))
                : Task.FromResult(scenario == "at-end" && checks == 1);
        }, (_, _, _) => throw new InvalidOperationException("The empty walk must not write."));
        long expectedRevision = EnabledRoot.PolicyRevision + (scenario == "revision" ? 1 : 0);

        RootEnumerationResult result = (await Collector(reader, entries).CollectAsync(Run with { ExpectedPolicyRevision = expectedRevision }, Budget))
            .Enumeration;

        Assert.Equal(failure, result.Failure);
        Assert.False(result.VerifiedEnd);
        Assert.Equal(expectedChecks, checks);
        Assert.Equal(expectedOpens, reader.Opens);
        Assert.Equal(expectedOpens, reader.Rechecks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnwrappedContextReadFaultsPropagate(bool disposed)
    {
        InvalidOperationException error = disposed
            ? new ObjectDisposedException("Synthetic repository")
            : new InvalidOperationException("Synthetic connection settings mismatch.");
        TestReader reader = new(_ => null);
        TestScanRepository entries = new((_, _) => throw error,
            (_, _, _) => throw new InvalidOperationException("The walk must not write."));

        Exception actual = await Assert.ThrowsAsync(error.GetType(),
            () => Collector(reader, entries).CollectAsync(Run, Budget));

        Assert.Same(error, actual);
        Assert.Equal(0, reader.Opens);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, RootEnumerationFailure.ScanContextStale)]
    public async Task GappedMetadataWalkKeepsGapsAndChecksContextAtEnd(bool remainsCurrent, RootEnumerationFailure? failure)
    {
        bool current = true;
        TestReader reader = new(index =>
        {
            if (index == 0)
            {
                return new RootEnumerationRecord.Gap(RootEnumerationGap.ChildDenied);
            }

            current = remainsCurrent;
            return null;
        });
        int checks = 0;
        TestScanRepository entries = new((_, _) =>
        {
            checks++;
            return Task.FromResult(current);
        }, (_, _, _) => throw new InvalidOperationException("The gapped walk must not write."));

        RootEnumerationResult result = (await Collector(reader, entries).CollectAsync(Run, Budget))
            .Enumeration;

        Assert.Equal(failure, result.Failure);
        Assert.Equal(remainsCurrent ? ScanTerminalReason.CoverageGaps : ScanTerminalReason.ScanContextStale,
            result.ToTerminalReason());
        Assert.False(result.VerifiedEnd);
        Assert.Equal(1, result.GapCounts[RootEnumerationGap.ChildDenied]);
        Assert.Equal(2, checks);
    }

    [Theory]
    [InlineData(false, RootEnumerationFailure.ScanContextStale)]
    [InlineData(true, RootEnumerationFailure.ConsumerFailed)]
    public async Task StaleOrFailedWriteStopsBeforeReadingAnotherRecord(bool storageError, RootEnumerationFailure failure)
    {
        TestReader reader = new(index => Verified($"file-{index}.txt"));
        List<string> written = [];
        int reached = 0;
        TestScanRepository entries = new(CurrentContext, (context, observation, _) =>
        {
            if (++reached == 1)
            {
                written.Add(observation.RelativePath);
                return Task.FromResult(Applied(context, observation));
            }

            return storageError
                ? Task.FromException<ScanObservationResult>(new IOException("Synthetic write failure."))
                : Task.FromResult(new ScanObservationResult(ScanObservationOutcome.Stale));
        });

        RootEnumerationResult result = (await Collector(reader, entries).CollectAsync(Run, Budget))
            .Enumeration;

        Assert.Equal(failure, result.Failure);
        ScanTerminalReason reason = Assert.IsType<ScanTerminalReason>(result.ToTerminalReason());
        Assert.Equal(ScanStatus.Incomplete, ScanDiagnostics.Describe(reason).Status);
        Assert.Equal(storageError ? "consumer_failed" : "scan_context_stale", ScanDiagnostics.Describe(reason).Code);
        Assert.Equal("file-0.txt", Assert.Single(written));
        Assert.Equal(2, reader.Reads);
        Assert.True(reader.Disposed);
    }

    [Fact]
    public async Task DiscoveryRecordInMetadataModeIsAReaderContractError()
    {
        TestReader reader = new(Discovery);
        TestScanRepository entries = new(CurrentContext,
            (_, _, _) => throw new InvalidOperationException("A discovery record cannot be persisted."));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Collector(reader, entries).CollectAsync(Run, Budget));

        Assert.Equal(1, reader.Reads);
        Assert.True(reader.Disposed);
    }

    [Fact]
    public async Task VerifiedRecordInDiscoveryModeIsAReaderContractError()
    {
        TestReader reader = new(_ => Verified("file.txt"));
        RootTreeEnumerator enumerator = new(new TestRootRepository(EnabledRoot), reader);
        bool delivered = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => enumerator.EnumerateSelectedAsync([1], (_, _, _) =>
        {
            delivered = true;
            return ValueTask.CompletedTask;
        }, Budget));

        Assert.False(delivered);
        Assert.Equal(1, reader.Reads);
        Assert.True(reader.Disposed);
    }

    private static RootMetadataCollector Collector(TestReader reader, IScanFileEntryRepository entries) =>
        new(new RootTreeEnumerator(new TestRootRepository(EnabledRoot with { Status = IndexRootStatus.Scanning }),
            reader, new TestClock(), maximumDepth: 2), entries);

    private static Task<bool> CurrentContext(ScanObservationContext _, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }

    private static RootEnumerationRecord Verified(string path, IndexEntryType type = IndexEntryType.File) =>
        Verified(EnabledRoot, path, type);

    internal static RootEnumerationRecord.VerifiedEntry Verified(
        IndexRoot root, string path, IndexEntryType type = IndexEntryType.File, DateTimeOffset? timestamp = null) =>
        new(new(root.Id, root.PolicyRevision, path, type, type == IndexEntryType.Directory ? 0 : 1,
            timestamp ?? DateTimeOffset.UnixEpoch, timestamp ?? DateTimeOffset.UnixEpoch, "synthetic-id"));

    private static ScanObservationResult Applied(ScanObservationContext context, FileEntryObservation observation) =>
        new(ScanObservationOutcome.Applied, new(1, context.Run.RootId, observation.RelativePath, observation.RelativePath,
            "", observation.RelativePath, "", observation.EntryType, observation.SizeBytes, observation.CreatedAtFs,
            observation.ModifiedAtFs, observation.LastSeenAt, null, null, FileEntryExtractionStatus.Pending,
            FileEntryIndexingStatus.Pending, false, null, observation.VolumeFileIdentity, 1, context.Run.Generation,
            observation.NtfsChangeTimeTicks));

    private static RootEnumerationRecord Discovery(int index) => new RootEnumerationRecord.Entry(
        new RootEnumerationEntry(1, EnabledRoot.PolicyRevision, $"dir-{index}", IndexEntryType.Directory, "identity",
            FileAttributes.Directory));

    private static ValueTask Ignore(RootEnumerationEntry entry, Guid correlationId, CancellationToken token) =>
        ValueTask.CompletedTask;

    internal sealed class TestRootRepository(IndexRoot? root) : IIndexRootRepository
    {
        private static readonly RootExclusionRules EmptyRules = new([]);
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);
        internal IndexRoot? Current { get; set; } = root;
        internal Action? OnRead { get; init; }
        internal Func<long, long, CancellationToken, Task<RootExclusionSnapshot?>>? ReadExclusions { get; init; }

        public Task<IndexRoot?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _reads);
            OnRead?.Invoke();
            IndexRoot? snapshot = Current;
            return Task.FromResult(snapshot?.Id == id ? snapshot : null);
        }

        public Task<IndexRoot> AddAsync(IndexRootRegistration registration, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<RootExclusionSnapshot?> GetExclusionsAsync(
            long id, long expectedPolicyRevision, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ReadExclusions is { } read
                ? read(id, expectedPolicyRevision, cancellationToken)
                : Task.FromResult<RootExclusionSnapshot?>(new(id, expectedPolicyRevision, EmptyRules));
        }
        public Task<IndexRoot> ReplaceExclusionsAsync(
            long id, long expectedPolicyRevision, IReadOnlyList<IndexPathExclusion> exclusions, DateTimeOffset updatedAt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<IndexRoot>> ListAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IndexRoot?> UpdateDetailsAsync(
            long id, string displayName, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<IndexRoot?> UpdateStateAsync(
            long id, bool enabled, IndexRootStatus status, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    internal sealed class TestScanRepository(
        Func<ScanObservationContext, CancellationToken, Task<bool>> check,
        Func<ScanObservationContext, FileEntryObservation, CancellationToken, Task<ScanObservationResult>> upsert,
        Func<ScanObservationContext, long, long, string, CancellationToken, Task<HashEligibility>>? eligibility = null,
        Func<ScanObservationContext, long, long, string, string, CancellationToken, Task<HashCommitOutcome>>? commit = null)
        : IScanFileEntryRepository
    {
        public Task<bool> IsScanContextCurrentAsync(ScanObservationContext context, CancellationToken cancellationToken) =>
            check(context, cancellationToken);

        public Task<ScanObservationResult> UpsertFromScanAsync(
            ScanObservationContext context, FileEntryObservation observation, CancellationToken cancellationToken) =>
            upsert(context, observation, cancellationToken);

        public Task<HashEligibility> CheckHashEligibilityAsync(
            ScanObservationContext context, long fileId, long expectedRevision, string expectedIdentity,
            CancellationToken cancellationToken) =>
            eligibility?.Invoke(context, fileId, expectedRevision, expectedIdentity, cancellationToken)
            ?? throw new InvalidOperationException("Unexpected hash eligibility check.");

        public Task<HashCommitOutcome> TryCommitHashAsync(
            ScanObservationContext context, long fileId, long expectedRevision, string expectedIdentity, string sha256,
            CancellationToken cancellationToken) =>
            commit?.Invoke(context, fileId, expectedRevision, expectedIdentity, sha256, cancellationToken)
            ?? throw new InvalidOperationException("Unexpected hash commit.");
    }

    internal sealed class TestReader(Func<int, RootEnumerationRecord?> next, int subtreeSize = 0)
        : IEnrolledTreeReader, IEnrolledTreeCursor
    {
        private int _position;
        internal int Opens { get; private set; }
        internal int Reads { get; private set; }
        internal int Rechecks { get; private set; }
        internal int Skips { get; private set; }
        internal bool Disposed { get; private set; }
        internal Func<RootEnumerationFailure?>? EndRecheck { get; init; }

        public IEnrolledTreeCursor Open(IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth, RootEnumerationMode mode)
        {
            Opens++;
            return this;
        }

        public bool TryReadNext([NotNullWhen(true)] out RootEnumerationRecord? record, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            record = next(_position++);
            return record is not null;
        }

        public void SkipLastDirectory()
        {
            Skips++;
            _position += subtreeSize;
        }

        public RootEnumerationFailure? RecheckRoot(CancellationToken cancellationToken)
        {
            Rechecks++;
            return EndRecheck?.Invoke();
        }

        public void Dispose() => Disposed = true;
    }

    internal sealed class TestClock(DateTimeOffset? utcNow = null) : TimeProvider
    {
        private readonly List<OneShotTimer> _timers = [];
        private long _timestamp;
        private long _utcOffset;

        internal Action<TimeSpan>? TimerCreated { get; init; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _timestamp);
        public override DateTimeOffset GetUtcNow() =>
            (utcNow?.AddTicks(GetTimestamp()) ?? base.GetUtcNow()).AddTicks(Volatile.Read(ref _utcOffset));

        internal void ShiftUtc(TimeSpan amount) => Interlocked.Add(ref _utcOffset, amount.Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            OneShotTimer timer = new(this, callback, state);
            timer.Change(dueTime, period);
            TimerCreated?.Invoke(dueTime);
            return timer;
        }

        internal void Advance(TimeSpan amount)
        {
            OneShotTimer[] due;
            lock (_timers)
            {
                _timestamp += amount.Ticks;
                due = _timers.Where(timer => timer.Due <= _timestamp).ToArray();
                _timers.RemoveAll(timer => timer.Due <= _timestamp);
            }

            foreach (OneShotTimer timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class OneShotTimer(TestClock clock, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;
            internal long Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Assert.Equal(Timeout.InfiniteTimeSpan, period);
                lock (clock._timers)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock._timestamp + dueTime.Ticks;
                        clock._timers.Add(this);
                    }

                    return true;
                }
            }

            internal void Fire() => callback(state);

            public void Dispose()
            {
                lock (clock._timers)
                {
                    _disposed = true;
                    clock._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
