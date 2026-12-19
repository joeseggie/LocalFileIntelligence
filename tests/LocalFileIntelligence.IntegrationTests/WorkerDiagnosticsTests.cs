using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Diagnostics;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class WorkerDiagnosticsTests
{
    [Theory]
    [InlineData(IndexMaintenanceIssue.StorageBusy, "INDEX_MAINTENANCE_BUSY")]
    [InlineData(IndexMaintenanceIssue.StorageUnavailable, "INDEX_MAINTENANCE_UNAVAILABLE")]
    [InlineData(IndexMaintenanceIssue.Deadline, "INDEX_MAINTENANCE_DEADLINE")]
    public void MaintenanceDeferralsAreRedactedWarnings(IndexMaintenanceIssue issue, string code)
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        writer.Write(new(DiagnosticCode.IndexMaintenanceDeferred, MaintenanceIssue: issue));

        JsonElement record = Assert.Single(Parse(fixture.Bytes(0)), entry => Code(entry) == code);
        Assert.Equal("warning", record.GetProperty("level").GetString());
        Assert.Equal(record.GetProperty("worker_id").GetGuid(), record.GetProperty("correlation_id").GetGuid());
        Assert.All(record.EnumerateObject(), property =>
            Assert.Contains(property.Name, new[] { "v", "utc", "code", "level", "worker_id", "correlation_id" }));
    }

    [Theory]
    [InlineData(LocalSettingsStatus.Busy, "SETTINGS_READ_BUSY")]
    [InlineData(LocalSettingsStatus.Malformed, "SETTINGS_INVALID")]
    [InlineData(LocalSettingsStatus.Unsupported, "SETTINGS_VERSION_UNSUPPORTED")]
    [InlineData(LocalSettingsStatus.Unavailable, "SETTINGS_READ_UNAVAILABLE")]
    public void SettingsReadFailuresAreSerializedAsRedactedWarnings(LocalSettingsStatus issue, string code)
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        writer.Write(new(DiagnosticCode.SettingsReadFailed, SettingsIssue: issue));

        JsonElement record = Assert.Single(Parse(fixture.Bytes(0)), entry => Code(entry) == code);
        Assert.Equal("warning", record.GetProperty("level").GetString());
        Assert.Equal(record.GetProperty("worker_id").GetGuid(), record.GetProperty("correlation_id").GetGuid());
        Assert.All(record.EnumerateObject(), property =>
            Assert.Contains(property.Name, new[] { "v", "utc", "code", "level", "worker_id", "correlation_id" }));
    }

    [Fact]
    public void IpcDenialRepeatsCarryCountsWithoutMergingEndpointsOrReasons()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        TimeSpan repeat = PipeServerTiming.Default.DiagnosticRepeat;
        WorkerPipeDiagnostics reporter = new(writer, fixture.Clock, repeat);
        PipeObservation query = new(PipeEvent.RequestFailed, PipeReason.AuthenticationUnavailable, IpcEndpoint.Query, Guid.NewGuid());
        PipeObservation control = query with { Endpoint = IpcEndpoint.Control, CorrelationId = Guid.NewGuid() };
        PipeObservation denied = query with { Reason = PipeReason.AuthenticationFailed, CorrelationId = Guid.NewGuid() };
        PipeObservation peer = query with { Reason = PipeReason.PeerRejected, CorrelationId = Guid.NewGuid() };
        PipeObservation store = query with { Reason = PipeReason.AuthorizationStoreFailed, CorrelationId = Guid.NewGuid() };
        PipeObservation grant = query with { Reason = PipeReason.GrantRevoked, CorrelationId = Guid.NewGuid() };

        reporter.Observe(query);
        fixture.Clock.Advance(repeat - TimeSpan.FromSeconds(1));
        reporter.Observe(query with { CorrelationId = Guid.NewGuid() });
        reporter.Observe(control);
        reporter.Observe(denied);
        reporter.Observe(peer);
        reporter.Observe(store);
        reporter.Observe(grant);
        Assert.Equal(6, Records().Count());

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Guid summaryId = Guid.NewGuid();
        reporter.Observe(query with { CorrelationId = summaryId });

        Assert.Equal(new (string?, string?, string?, Guid, int?)[]
        {
            ("query", "authentication_unavailable", "info", query.CorrelationId, null),
            ("control", "authentication_unavailable", "info", control.CorrelationId, null),
            ("query", "authentication_failed", "info", denied.CorrelationId, null),
            ("query", "peer_rejected", "warning", peer.CorrelationId, null),
            ("query", "authorization_store_failed", "warning", store.CorrelationId, null),
            ("query", "grant_revoked", "info", grant.CorrelationId, null),
            ("query", "authentication_unavailable", "info", summaryId, 1),
        }, Records().Select(record =>
            (record.GetProperty("endpoint").GetString(), record.GetProperty("ipc_reason").GetString(),
                record.GetProperty("level").GetString(), record.GetProperty("correlation_id").GetGuid(),
                record.TryGetProperty("suppressed_count", out JsonElement count) ? count.GetInt32() : (int?)null)));

        IEnumerable<JsonElement> Records() => Parse(fixture.Bytes(0)).Where(record => Code(record) == "IPC_REQUEST_FAILED");
    }

    [Fact]
    public void IpcOutageTransitionImmediatelyReportsPendingRepeats()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        WorkerPipeDiagnostics reporter = new(writer, fixture.Clock, PipeServerTiming.Default.DiagnosticRepeat);
        PipeObservation outage = new(PipeEvent.Unavailable, PipeReason.FirstInstanceDenied, IpcEndpoint.Query, Guid.NewGuid(),
            Transition: true);

        reporter.Observe(outage);
        reporter.Observe(outage with { CorrelationId = Guid.NewGuid(), Transition = false });
        Guid transitionId = Guid.NewGuid();
        reporter.Observe(outage with { CorrelationId = transitionId });

        Assert.Collection(Parse(fixture.Bytes(0)).Where(record => Code(record) == "IPC_ENDPOINT_UNAVAILABLE"),
            first => Assert.False(first.TryGetProperty("suppressed_count", out _)),
            transitioned =>
            {
                Assert.Equal(transitionId, transitioned.GetProperty("correlation_id").GetGuid());
                Assert.Equal(1, transitioned.GetProperty("suppressed_count").GetInt32());
            });
    }

    [Fact]
    public void ReconciliationFailureRepeatsAreLimitedWithoutHidingChangedReasonsOrDispositions()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        WorkerReconciliationDiagnostics reporter = new(writer, fixture.Clock);
        RootReconciliationObservation retry = new(RootReconciliationEvent.ProbeFailed, 1, 1,
            Outcome: new(RootMarkerDisposition.RetryScheduled, ProbeFailure: RootProbeFailure.Unavailable));

        reporter.Observe(retry);
        fixture.Clock.Advance(TimeSpan.FromMinutes(4));
        reporter.Observe(retry);
        Assert.Single(Records());
        reporter.Observe(retry with
        {
            Outcome = new(RootMarkerDisposition.Failed, ProbeFailure: RootProbeFailure.Unavailable),
        });
        reporter.Observe(retry with
        {
            Outcome = new(RootMarkerDisposition.Failed, ProbeFailure: RootProbeFailure.AccessDenied),
        });
        Assert.Equal(3, Records().Length);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        reporter.Observe(retry);

        Assert.Equal(new (string?, string?)[]
        {
            ("probe_unavailable", "retry_scheduled"),
            ("probe_unavailable", "failed"),
            ("probe_access_denied", "failed"),
            ("probe_unavailable", "retry_scheduled"),
        }, Records().Select(record =>
            (record.GetProperty("reconcile_reason").GetString(), record.GetProperty("reconcile_disposition").GetString())));

        JsonElement[] Records() => Parse(fixture.Bytes(0)).Where(record => Code(record) == "ROOT_RECONCILE_PROBE_FAILED").ToArray();
    }

    [Fact]
    public void ReconciliationProbeRepeatsIgnoreBindingSnapshotChangesButDistinguishProof()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        WorkerReconciliationDiagnostics reporter = new(writer, fixture.Clock);
        DateTimeOffset start = fixture.Clock.GetUtcNow();
        IndexRoot root = new(1, @"C:\Synthetic", @"C:\SYNTHETIC", "Synthetic root", true,
            IndexRootStatus.Error, "volume", "directory", 1, 1, start, start, null, null);
        RootMarkerOutcome unavailable = new(RootMarkerDisposition.RetryScheduled, ProbeFailure: RootProbeFailure.Unavailable);
        RootReconciliationObservation observation = new(RootReconciliationEvent.ProbeFailed, root.Id,
            root.PolicyRevision, Outcome: unavailable);

        ObserveMissing(root);
        fixture.Clock.Advance(TimeSpan.FromMinutes(4));
        ObserveMissing(root with { IndexRevision = 2, UpdatedAt = fixture.Clock.GetUtcNow() });
        Assert.Single(Records());

        reporter.Observe(observation);
        Assert.Equal(2, Records().Length);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        ObserveMissing(root with { IndexRevision = 3, UpdatedAt = fixture.Clock.GetUtcNow() });
        Assert.Equal(3, Records().Length);

        void ObserveMissing(IndexRoot snapshot) => reporter.Observe(observation with
        {
            Outcome = unavailable with { BindingLoss = new(snapshot, RootBindingLossKind.Missing) },
        });

        JsonElement[] Records() => Parse(fixture.Bytes(0)).Where(record => Code(record) == "ROOT_RECONCILE_PROBE_FAILED").ToArray();
    }

    [Fact]
    public void PathResultsLimitRepeatsWithoutHidingOtherRootsOrOutcomes()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        WorkerPathJobDiagnostics reporter = new(writer, fixture.Clock);
        PathJobObservation deferred = new(1, 1, PathJobOutcome.HashDeferred);

        reporter.Observe(deferred);
        reporter.Observe(deferred with { JobId = 2 });
        reporter.Observe(deferred with { JobId = 3, RootId = 2 });
        reporter.Observe(new(4, 1, PathJobOutcome.NativeProtocolError));
        fixture.Clock.Advance(TimeSpan.FromMinutes(4));
        reporter.Observe(deferred with { JobId = 5 });
        Assert.Equal(3, PathRecords().Length);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        reporter.Observe(deferred with { JobId = 6 });

        Assert.Collection(PathRecords(),
            first =>
            {
                AssertRecord(first, 1, 1, "hash_deferred", "info");
                Assert.False(first.TryGetProperty("suppressed_count", out _));
            },
            otherRoot => AssertRecord(otherRoot, 3, 2, "hash_deferred", "info"),
            warning => AssertRecord(warning, 4, 1, "native_protocol_error", "warning"),
            followUp =>
            {
                AssertRecord(followUp, 6, 1, "hash_deferred", "info");
                Assert.Equal(2, followUp.GetProperty("suppressed_count").GetInt32());
                Assert.False(followUp.TryGetProperty("lost_records", out _));
            });

        JsonElement[] PathRecords() => Parse(fixture.Bytes(0)).Where(record => Code(record) == "PATH_JOB_RESULT").ToArray();

        static void AssertRecord(JsonElement record, long job, long root, string outcome, string level)
        {
            Assert.Equal(job, record.GetProperty("job_id").GetInt64());
            Assert.Equal(root, record.GetProperty("root_id").GetInt64());
            Assert.Equal(outcome, record.GetProperty("job_result").GetString());
            Assert.Equal(level, record.GetProperty("level").GetString());
        }
    }

    [Fact]
    public void ACommittedFailureIsNotSuppressedByARetryOrConfusedWithAnUnsettledResult()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        WorkerPathJobDiagnostics reporter = new(writer, fixture.Clock);
        PathJobObservation retry = new(1, 1, PathJobOutcome.HashBusy, PathJobDisposition.RetryScheduled);
        reporter.Observe(retry);
        reporter.Observe(retry with { Disposition = PathJobDisposition.Failed });
        reporter.Observe(new(2, 1, PathJobOutcome.PathUnsafe, PathJobDisposition.Failed));
        reporter.Observe(new(3, 1, PathJobOutcome.StorageBusy, PathJobDisposition.NotSettled));
        reporter.Observe(new(null, 1, PathJobOutcome.RootAccessDenied));
        reporter.Observe(new(null, null, PathJobOutcome.StorageBusy));

        JsonElement[] records = Parse(fixture.Bytes(0)).Where(record => Code(record) == "PATH_JOB_RESULT").ToArray();
        Assert.Collection(records,
            record => Check(record, "hash_busy", "retry_scheduled", "info"),
            record => Check(record, "hash_busy", "failed", "warning"),
            record => Check(record, "path_unsafe", "failed", "info"),
            record => Check(record, "storage_busy", "not_settled", "info"),
            record => Check(record, "root_access_denied", null, "warning"),
            record => Check(record, "storage_busy", null, "info"));

        static void Check(JsonElement record, string outcome, string? disposition, string level)
        {
            Assert.Equal(1, record.GetProperty("v").GetInt32());
            Assert.Equal(outcome, record.GetProperty("job_result").GetString());
            Assert.Equal(level, record.GetProperty("level").GetString());
            if (disposition is null)
            {
                Assert.False(record.TryGetProperty("job_disposition", out _));
            }
            else
            {
                Assert.Equal(disposition, record.GetProperty("job_disposition").GetString());
            }

            Assert.All(record.EnumerateObject(), property => Assert.Contains(property.Name,
                new[] { "v", "utc", "code", "level", "worker_id", "correlation_id", "root_id", "job_id", "job_result", "job_disposition" }));
        }
    }

    [Fact]
    public void RotationRetainsRecentCorrelatedRecordsAcrossStarts()
    {
        using RingFixture fixture = new();
        Guid pass = Guid.NewGuid();
        Guid[] scans = Enumerable.Range(0, 29).Select(_ => Guid.NewGuid()).ToArray();
        using (WorkerDiagnostics first = fixture.Start(slotBytes: 1024, recordBytes: 320))
        {
            foreach (Guid scan in scans[..^1])
            {
                Assert.True(first.Write(new(DiagnosticCode.ScanCompleted, pass, scan, RootId: 1, HashCoverageComplete: true)));
            }
        }

        using (WorkerDiagnostics restarted = fixture.Start(slotBytes: 1024, recordBytes: 320))
        {
            Assert.True(restarted.Write(new(DiagnosticCode.ScanCompleted, pass, scans[^1], RootId: 1)));
        }

        JsonElement[][] segments = Enumerable.Range(0, WorkerStorageOwner.DiagnosticSlotCount).Select(index =>
        {
            byte[] bytes = fixture.Bytes(index);
            Assert.InRange(bytes.Length, 1, 1024);
            Assert.Equal((byte)'\n', bytes[^1]);
            Assert.All(Encoding.UTF8.GetString(bytes).TrimEnd('\n').Split('\n'),
                line => Assert.InRange(Encoding.UTF8.GetByteCount(line) + 1, 1, 320));
            JsonElement[] records = Parse(bytes);
            Assert.Equal("DIAGNOSTICS_SEGMENT", Code(records[0]));
            Assert.Equal("DIAGNOSTICS_ROTATED", Code(records[1]));
            return records;
        }).OrderBy(segment => segment[0].GetProperty("segment").GetInt64()).ToArray();
        Guid[] retained = segments.SelectMany(segment => segment.Skip(2))
            .Select(record => record.GetProperty("correlation_id").GetGuid()).ToArray();
        Assert.InRange(retained.Length, 2, scans.Length - 1);
        Assert.Equal(scans[^retained.Length..], retained);
        Assert.Empty(fixture.Error.ToString());
    }

    [Theory]
    [InlineData("torn-tail")]
    [InlineData("invalid-utf16-tail")]
    [InlineData("full")]
    [InlineData("oversized")]
    public void RestartRotatesWithoutResettingTheNewestRecognizableSegment(string damage)
    {
        using RingFixture fixture = new();
        byte[] header = Header(7);
        byte[] record = new WorkerDiagnosticEvent(DiagnosticCode.Started).Encode(Guid.NewGuid(), DateTimeOffset.UnixEpoch).ToArray();
        byte[] original = [.. header, .. record];
        if (damage == "torn-tail")
        {
            original = [.. original, .. new byte[2500]];
        }
        else if (damage == "invalid-utf16-tail")
        {
            original = [.. original, .. """{"\uDC00":1}"""u8, (byte)'\n'];
        }
        else
        {
            while (original.Length <= 4096 - 1024 || (damage == "oversized" && original.Length <= 4096))
            {
                original = [.. original, .. record];
            }
        }

        fixture.Seed(0, original);
        using WorkerDiagnostics writer = fixture.Start(slotBytes: 4096);
        Assert.True(writer.Write(new(DiagnosticCode.StartupPass)));
        Assert.Equal(original[..Math.Min(original.Length, 4096)], fixture.Bytes(0));
        JsonElement[] next = Parse(fixture.Bytes(1));
        Assert.Equal(8, next[0].GetProperty("segment").GetInt64());
        Assert.Equal("DIAGNOSTICS_ROTATED", Code(next[1]));
        Assert.Equal("WORKER_STARTUP_PASS", Code(next[2]));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("nul")]
    [InlineData("torn")]
    [InlineData("unknown")]
    [InlineData("lone-low-surrogate")]
    [InlineData("lone-high-surrogate")]
    [InlineData("implausible-sequence")]
    [InlineData("oversized")]
    public void RestartReclaimsInvalidHeadersAndStartsAtOne(string contents)
    {
        using RingFixture fixture = new();
        fixture.Seed(0, contents switch
        {
            "nul" => new byte[500],
            "torn" => Header(100)[..^3],
            "unknown" => [.. """{"v":99,"code":"DIAGNOSTICS_SEGMENT","segment":100}"""u8, (byte)'\n'],
            "lone-low-surrogate" => [.. """{"\uDC00":1}"""u8, (byte)'\n'],
            "lone-high-surrogate" => [.. """{"\uD800":1,"v":1}"""u8, (byte)'\n'],
            "implausible-sequence" => Header(long.MaxValue - 1),
            "oversized" => new byte[4097],
            _ => [],
        });
        using WorkerDiagnostics writer = fixture.Start(slotBytes: 4096);
        Assert.True(writer.Write(new(DiagnosticCode.Started)));
        JsonElement[] records = Parse(fixture.Bytes(0));
        Assert.Equal(1, records[0].GetProperty("segment").GetInt64());
        Assert.Equal("WORKER_STARTED", Code(records[^1]));
    }

    [Fact]
    public void DuplicateSequenceKeepsTheLowestSlotAndReusesTheOther()
    {
        using RingFixture fixture = new();
        byte[] header = Header(9);
        byte[] record = new WorkerDiagnosticEvent(DiagnosticCode.Started).Encode(Guid.NewGuid(), DateTimeOffset.UnixEpoch).ToArray();
        byte[] full = [.. header, .. record, .. record, .. record, .. record];
        fixture.Seed(0, full);
        fixture.Seed(1, header);
        using WorkerDiagnostics writer = fixture.Start(slotBytes: 1024, recordBytes: 320);
        Assert.True(writer.Write(new(DiagnosticCode.Started)));
        Assert.Equal(full, fixture.Bytes(0));
        Assert.Equal(10, Parse(fixture.Bytes(1))[0].GetProperty("segment").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialWriteIsRolledBackAndCooldownLossIsReportedOnRecovery(bool rotation)
    {
        using RingFixture fixture = new();
        if (rotation)
        {
            fixture.Seed(0, [.. Header(1), .. new byte[700]]);
        }

        using WorkerDiagnostics writer = fixture.Start(slotBytes: 1024, recordBytes: 320);
        if (!rotation)
        {
            Assert.True(writer.Write(new(DiagnosticCode.Started)));
        }

        fixture.BeforeWrite = (_, stream) =>
        {
            stream.Write("{\"torn\":"u8);
            throw new IOException("Synthetic write failure");
        };
        Assert.False(writer.Write(new(DiagnosticCode.ScanCompleted)));
        Assert.False(writer.Write(new(DiagnosticCode.ScanCompleted)));
        Assert.Single(ErrorLines(fixture.Error));
        Assert.Contains("reason=io lost_records=1", fixture.Error.ToString(), StringComparison.Ordinal);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        fixture.BeforeWrite = null;
        Assert.True(writer.Write(new(DiagnosticCode.Stopping)));
        JsonElement[] repaired = Parse(fixture.Bytes(rotation ? 1 : 0));
        Assert.Equal("WORKER_STOPPING", Code(repaired[^1]));
        Assert.Equal(2, repaired[^1].GetProperty("lost_records").GetInt64());
        Assert.DoesNotContain("torn", Encoding.UTF8.GetString(fixture.Bytes(rotation ? 1 : 0)), StringComparison.Ordinal);
        Assert.Contains("DIAGNOSTICS_WRITE_RECOVERED", ErrorLines(fixture.Error)[1], StringComparison.Ordinal);
    }

    [Fact]
    public void FailedRollbackLeavesDamagedBytesAloneAndRotatesOnRetry()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        Assert.True(writer.Write(new(DiagnosticCode.Started)));
        fixture.BeforeWrite = (_, stream) =>
        {
            stream.Write("{\"torn\":"u8);
            throw new IOException("Synthetic partial write.");
        };
        Assert.False(writer.Write(new(DiagnosticCode.ScanCompleted)));
        byte[] damaged = fixture.Bytes(0);

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        fixture.BeforeWrite = null;
        fixture.BeforeSetLength = index =>
        {
            if (index == 0)
            {
                throw new IOException("Synthetic rollback failure.");
            }
        };
        Assert.False(writer.Write(new(DiagnosticCode.ScanCompleted)));
        Assert.Equal(damaged, fixture.Bytes(0));

        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(writer.Write(new(DiagnosticCode.Stopping)));
        Assert.Equal(damaged, fixture.Bytes(0));
        JsonElement[] next = Parse(fixture.Bytes(1));
        Assert.Equal("DIAGNOSTICS_ROTATED", Code(next[1]));
        Assert.Equal("WORKER_STOPPING", Code(next[2]));
        Assert.Equal(2, next[2].GetProperty("lost_records").GetInt64());
    }

    [Fact]
    public void BudgetSkipAndLateSuccessfulWriteDoNotTriggerCooldown()
    {
        using RingFixture fixture = new();
        TimeSpan latency = TimeSpan.FromMilliseconds(300);
        fixture.BeforeOpen = () => fixture.Clock.Advance(latency);
        using WorkerDiagnostics writer = fixture.Start();
        Assert.False(writer.Write(new(DiagnosticCode.Started)));
        Assert.Contains("reason=budget lost_records=1", fixture.Error.ToString(), StringComparison.Ordinal);

        fixture.BeforeOpen = null;
        Assert.True(writer.Write(new(DiagnosticCode.Started)));
        fixture.BeforeWrite = (_, _) => fixture.Clock.Advance(latency);
        Assert.True(writer.Write(new(DiagnosticCode.RecoveryCompleted)));
        fixture.BeforeWrite = null;
        Assert.True(writer.Write(new(DiagnosticCode.StartupPass)));
        writer.Finish(null);
        Assert.Equal(new[]
        {
            "DIAGNOSTICS_SEGMENT", "WORKER_STARTED", "WORKER_RECOVERY_COMPLETED", "WORKER_STARTUP_PASS", "WORKER_STOPPING",
        }, Parse(fixture.Bytes(0)).Select(Code));
    }

    [Fact]
    public void RepeatedLossNoticesStayRateLimitedAcrossRecoveries()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();

        LoseAndRecover();
        Assert.Equal(2, ErrorLines(fixture.Error).Length);

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        LoseAndRecover();
        Assert.Equal(2, ErrorLines(fixture.Error).Length);

        fixture.Clock.Advance(TimeSpan.FromSeconds(30));
        LoseAndRecover();
        Assert.Collection(ErrorLines(fixture.Error),
            line => Assert.StartsWith("DIAGNOSTICS_WRITE_FAILED ", line, StringComparison.Ordinal),
            line => Assert.StartsWith("DIAGNOSTICS_WRITE_RECOVERED ", line, StringComparison.Ordinal),
            line => Assert.StartsWith("DIAGNOSTICS_WRITE_FAILED ", line, StringComparison.Ordinal),
            line => Assert.StartsWith("DIAGNOSTICS_WRITE_RECOVERED ", line, StringComparison.Ordinal));
        Assert.All(Parse(fixture.Bytes(0)).Skip(1), record => Assert.Equal(1, record.GetProperty("lost_records").GetInt64()));

        void LoseAndRecover()
        {
            Assert.False(writer.Write(new(DiagnosticCode.Invalid)));
            Assert.True(writer.Write(new(DiagnosticCode.Started)));
        }
    }

    [Fact]
    public void UnsafeSlotIsReportedImmediatelyAfterABudgetLoss()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        fixture.BeforeOpen = () => fixture.Clock.Advance(WorkerDiagnostics.DefaultBudget);
        Assert.False(writer.Write(new(DiagnosticCode.Started)));

        fixture.BeforeOpen = () => throw new WorkerDiagnosticSlotException(WorkerDiagnosticSlotFailure.Unsafe);
        Assert.False(writer.Write(new(DiagnosticCode.MigrationCompleted)));

        Assert.Collection(ErrorLines(fixture.Error),
            line => Assert.Contains("reason=budget lost_records=1", line, StringComparison.Ordinal),
            line => Assert.Contains("reason=slot_unsafe lost_records=2", line, StringComparison.Ordinal));
    }

    [Fact]
    public void RejectedFinalFailureRecordLeavesTheCooldownBypassForStopping()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        fixture.BeforeOpen = () => throw new IOException("Synthetic open failure.");
        Assert.False(writer.Write(new(DiagnosticCode.Started)));

        fixture.BeforeOpen = null;
        Assert.False(writer.Finish(new(DiagnosticCode.HostFailure, HostFailure: (WorkerFailure)int.MaxValue)));

        JsonElement record = Assert.Single(Parse(fixture.Bytes(0)).Skip(1));
        Assert.Equal("WORKER_STOPPING", Code(record));
        Assert.Equal(2, record.GetProperty("lost_records").GetInt64());
    }

    [Fact]
    public void UnknownEventsAndByteOversizeNeverReachTheFile()
    {
        const string sentinel = @"C:\Synthetic\private-query-secret.dat";
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start(slotBytes: 1024, recordBytes: 230);
        Assert.False(writer.Write(WorkerDiagnosticEvent.FromStartup(new(sentinel), Guid.NewGuid())));
        Assert.False(writer.Write(new((DiagnosticCode)int.MaxValue)));
        Assert.False(writer.Write(new(DiagnosticCode.StartupPass, PassId: Guid.NewGuid(), Summary: new(1, 2, 3, 4, 5))));
        Assert.True(writer.Write(new(DiagnosticCode.Started)));

        JsonElement[] records = Parse(fixture.Bytes(0));
        Assert.Equal("WORKER_STARTED", Code(records[1]));
        Assert.Equal(3, records[1].GetProperty("lost_records").GetInt64());
        Assert.Equal(2, records.Length);
        Assert.Contains("reason=invalid_event", fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, fixture.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, Encoding.UTF8.GetString(fixture.Bytes(0)), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidEnumMetadataIsAccountedForWithoutWritingRecords()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        Assert.False(writer.Write(new(DiagnosticCode.Started, Phase: (ServicePhase)int.MaxValue)));
        Assert.False(writer.Write(new(DiagnosticCode.HostFailure, HostFailure: (WorkerFailure)int.MaxValue)));
        Assert.False(writer.Write(new(DiagnosticCode.HostFailure, HostFailure: WorkerFailure.WorkerFailed,
            Failure: new((FailureCategory)int.MaxValue))));
        Assert.False(writer.Write(new(DiagnosticCode.ScanTerminal, ScanReason: (ScanTerminalReason)int.MaxValue)));

        Assert.True(writer.Write(new(DiagnosticCode.Started)));
        JsonElement record = Assert.Single(Parse(fixture.Bytes(0)).Skip(1));
        Assert.Equal("WORKER_STARTED", Code(record));
        Assert.Equal(4, record.GetProperty("lost_records").GetInt64());
        Assert.Contains("reason=invalid_event", fixture.Error.ToString(), StringComparison.Ordinal);
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public void UnmappedStartupObservationStillReachesStdout()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        using StringWriter stdout = new(CultureInfo.InvariantCulture);
        Guid pass = Guid.NewGuid();

        IndexingWorker.ReportStartupObservation(new("FUTURE_STARTUP_CODE"), pass, writer, stdout);

        Assert.Equal($"FUTURE_STARTUP_CODE correlation_id={pass:D}{Environment.NewLine}", stdout.ToString());
        Assert.Contains("reason=invalid_event lost_records=1", Assert.Single(ErrorLines(fixture.Error)), StringComparison.Ordinal);
        Assert.True(writer.Write(new(DiagnosticCode.StartupPass, PassId: pass)));
        JsonElement summary = Assert.Single(Parse(fixture.Bytes(0)).Skip(1));
        Assert.Equal("WORKER_STARTUP_PASS", Code(summary));
        Assert.Equal(1, summary.GetProperty("lost_records").GetInt64());
    }

    [Fact]
    public void WriteAfterDisposalReportsLossWithoutReopeningSlots()
    {
        using RingFixture fixture = new();
        using WorkerDiagnostics writer = fixture.Start();
        Assert.True(writer.Write(new(DiagnosticCode.Started)));
        writer.Dispose();
        byte[] original = fixture.Bytes(0);
        int opens = 0;
        fixture.BeforeOpen = () => opens++;

        Assert.False(writer.Write(new(DiagnosticCode.Stopping)));

        Assert.Equal(0, opens);
        Assert.Equal(original, fixture.Bytes(0));
        Assert.Contains("reason=close lost_records=1", Assert.Single(ErrorLines(fixture.Error)), StringComparison.Ordinal);
    }

    [Fact]
    public void LocalEtwFallbackUsesOnlyTypedPayloadAndSealsAfterTimeout()
    {
        using DiagnosticListener listener = new();
        using StringWriter stderr = new(CultureInfo.InvariantCulture);
        Guid worker = Guid.NewGuid();
        List<object?[]> received = [];
        listener.EventWritten += (_, args) =>
        {
            if (args.Payload is { Count: > 1 } payload && Equals(worker, payload[0]))
            {
                received.Add(payload.ToArray());
            }
        };

        WorkerDiagnosticFallback fallback = new(worker, serviceMode: true, stderr);
        fallback.WriteLoss(DiagnosticLossReason.SlotBusy, 1);
        fallback.WriteLoss(DiagnosticLossReason.SlotBusy, 3, recovered: true);
        fallback.WriteUnrecordedFailure(WorkerFailure.MigrationFailed, new(FailureCategory.Sqlite, SqliteExtendedError: 14));
        Assert.Equal(9, fallback.ReportExit(WorkerFailure.StopTimeout));
        fallback.WriteLoss(DiagnosticLossReason.Close, 4);

        Assert.Equal(new[] { "DIAGNOSTICS_WRITE_FAILED", "DIAGNOSTICS_WRITE_RECOVERED", "MIGRATION_FAILED", "HOST_STOP_TIMEOUT" },
            received.Select(payload => Assert.IsType<string>(payload[1])));
        Assert.Equal(new object?[] { worker, "DIAGNOSTICS_WRITE_FAILED", "slot_busy", 1L }, received[0]);
        Assert.Equal(new object?[] { worker, "MIGRATION_FAILED", "sqlite", 0, 0, 14 }, received[2]);
        Assert.StartsWith("HOST_STOP_TIMEOUT:", Assert.Single(ErrorLines(stderr)), StringComparison.Ordinal);
    }

    internal static string Code(JsonElement record) => record.GetProperty("code").GetString() ?? string.Empty;

    internal static JsonElement[] Parse(byte[] bytes) => Encoding.UTF8.GetString(bytes)
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            using JsonDocument document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }).ToArray();

    private static string[] ErrorLines(StringWriter writer) => writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    private static byte[] Header(long segment) => new WorkerDiagnosticEvent(DiagnosticCode.Segment, Sequence: segment)
        .Encode(Guid.NewGuid(), DateTimeOffset.UnixEpoch).ToArray();

    internal sealed class DiagnosticListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == WorkerDiagnosticFallback.ProviderName)
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }
    }

    private sealed class RingFixture : IDisposable
    {
        private readonly MemoryStream?[] _files = new MemoryStream?[WorkerStorageOwner.DiagnosticSlotCount];
        internal TestClock Clock { get; } = new(DateTimeOffset.UnixEpoch);
        internal StringWriter Error { get; } = new(CultureInfo.InvariantCulture);
        internal Action? BeforeOpen { get; set; }
        internal Action<int, MemoryStream>? BeforeWrite { get; set; }
        internal Action<int>? BeforeSetLength { get; set; }

        internal WorkerDiagnostics Start(int slotBytes = WorkerDiagnostics.SlotBytes, int recordBytes = WorkerDiagnostics.RecordBytes) =>
            new(Open, new(Guid.NewGuid(), serviceMode: false, Error), Clock, WorkerDiagnostics.DefaultBudget, slotBytes, recordBytes);

        internal void Seed(int index, byte[] bytes)
        {
            MemoryStream stream = new();
            stream.Write(bytes);
            _files[index] = stream;
        }

        internal byte[] Bytes(int index) => _files[index]?.ToArray() ?? [];

        private IDiagnosticSlot? Open(int index, bool create)
        {
            BeforeOpen?.Invoke();
            MemoryStream? file = create ? _files[index] ??= new() : _files[index];
            return file is null ? null : new MemorySlot(this, index, file);
        }

        public void Dispose()
        {
            foreach (MemoryStream? stream in _files)
            {
                stream?.Dispose();
            }

            Error.Dispose();
        }
    }

    private sealed class MemorySlot(RingFixture fixture, int index, MemoryStream stream) : IDiagnosticSlot
    {
        public long Length => stream.Length;

        public int Read(Span<byte> destination, long offset)
        {
            stream.Position = offset;
            return stream.Read(destination);
        }

        public void Write(ReadOnlySpan<byte> record, long offset)
        {
            stream.Position = offset;
            fixture.BeforeWrite?.Invoke(index, stream);
            stream.Write(record);
        }

        public void SetLength(long length)
        {
            fixture.BeforeSetLength?.Invoke(index);
            stream.SetLength(length);
        }

        public void Dispose()
        {
        }
    }
}
