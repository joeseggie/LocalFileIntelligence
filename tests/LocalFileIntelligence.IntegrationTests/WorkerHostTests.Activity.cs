using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Ipc;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;
using static LocalFileIntelligence.IntegrationTests.SqliteWorkerActivityReaderTests;
using static LocalFileIntelligence.IntegrationTests.WorkerDiagnosticsTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [Theory]
    [InlineData(false, OwnerActivityIssue.NotReady)]
    [InlineData(true, OwnerActivityIssue.Stopping)]
    public async Task OwnerActivityRejectsReadsOutsideWorkerReadiness(bool stopping, OwnerActivityIssue issue)
    {
        TestClock clock = new();
        WorkerHealthQueries health = new(clock, TimeSpan.FromSeconds(3));
        if (stopping)
        {
            health.BeginStopping();
        }

        OwnerActivityHandler handler = new(health, new UnavailableActivityStore(), clock,
            static _ => throw new InvalidOperationException("The read did not fail."));
        IpcRequest<GetOwnerActivityRequest> request = new(IpcProtocolVersion.Current, Guid.NewGuid(), ControlOperations.GetOwnerActivity,
            new() { View = OwnerActivityView.Scans, Filter = OwnerActivityFilter.All });
        PipeReply reply = await handler.ReadAsync(new(Guid.NewGuid(),
            new IpcCredential(1, IpcCredentialKind.Control, [], 1, true, "local"),
            IpcEndpoint.Control, [], Guid.NewGuid(), static () => TimeSpan.FromSeconds(1), static () => { }), request, default);
        GetOwnerActivityResult result = Assert.IsType<PipeReply.Result<GetOwnerActivityResult>>(reply).Value;
        Assert.Equal(issue, result.Unavailable);
        Assert.Null(result.Page);
    }

    private sealed class UnavailableActivityStore : IWorkerActivityQueries
    {
        public Task<ActivityPage> ReadAsync(ActivityQuery query, DateTimeOffset evaluatedAt, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The activity store must not be read outside readiness.");
    }

    [WindowsFact]
    public async Task BuiltInOwnerActivityRedactsHistoryAndFailsClosedOnInconsistentRows()
    {
        const string operation = ControlOperations.GetOwnerActivity;
        const string correlation = "d90f0a2b-2974-496f-8692-a785f8d360ca";
        const string badCorrelation = "private-synthetic-invalid-uuid-00000";
        const string badTime = "xxxx-xx-xxTxx:xx:xx.xxxZ";
        const string now = "2026-01-01T00:00:00.000Z";
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
            await SeedCredentialAsync(seed, IpcEndpoint.Query);
            await AddActivityRootAsync(seed, 1, enabled: false);
            await ExecuteActivitySqlAsync(seed, """
                INSERT INTO scan_runs (root_id, generation, scan_type, status, started_at, completed_at, reason_code,
                    correlation_id, last_relative_path, error_message)
                VALUES (1, 1, 'initial', 'failed', $now, $now, 'root_access_denied', $correlation,
                        'private-synthetic-scan-path', 'private-synthetic-scan-error'),
                       (1, 2, 'manual', 'failed', $now, $now, 'root_missing', NULL, NULL, NULL);
                INSERT INTO file_entries (id, root_id, relative_path, path_key, parent_path_key, name, extension, entry_type,
                    created_at_fs, modified_at_fs, last_seen_at, extraction_status, indexing_status, last_error)
                VALUES (9173551, 1, 'private-synthetic-file', 'private-synthetic-file', '', 'private-synthetic-file', '', 'file',
                    $now, $now, $now, 'failed', 'failed', 'private-synthetic-entry-error');
                INSERT INTO index_jobs (root_id, file_id, job_type, dedupe_key, status, attempts, created_at, started_at,
                    completed_at, next_attempt_at, error_message, expected_file_revision, expected_policy_revision, lease_owner, lease_until)
                VALUES (1, 9173551, 'extract', 'private-synthetic-extract-dedupe-key', 'failed', 1, $now, $now,
                        $now, $now, 'private-synthetic-extraction-error', 1, 1, NULL, NULL),
                       (1, NULL, 'scan', 'private-synthetic-scan-dedupe-key', 'running', 1, $now, $now,
                        NULL, $now, NULL, NULL, 1, 'private-synthetic-lease-owner', '2099-01-01T00:00:00.000Z'),
                       (1, NULL, 'reconcile', 'private-synthetic-path-dedupe-key', 'queued', 0, $now, NULL,
                        NULL, $now, NULL, NULL, 1, NULL, NULL);
                INSERT INTO path_recheck_jobs (job_id, root_id, path_key) VALUES (3, 1, 'private-synthetic-recheck-key');
                """, ("$now", now), ("$correlation", correlation));
        }

        Guid instance = Guid.NewGuid();
        PipeNames names = PipeNames.For(WindowsServiceTokenFactsReader.ReadPrimaryUserSid(), instance);
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new(idle.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            Ipc: new(NameSuffix: instance)));
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            using (NamedPipeClientStream wrong = NewClient(names, IpcEndpoint.Control))
            {
                await wrong.ConnectAsync(stop.Token);
                Guid denied = await SendAsync(wrong, ControlOperations.OpenSession, Handshake(IpcEndpoint.Query), stop.Token);
                Assert.Equal(IpcErrorCodes.AccessDenied, (await ErrorAsync(wrong, IpcEndpoint.Control, denied, stop.Token)).Code);
            }

            using NamedPipeClientStream client = NewClient(names, IpcEndpoint.Control);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Control, stop.Token);
            OwnerActivityPage newest = Assert.IsType<OwnerActivityPage>((await ReadAsync(OwnerActivityView.Scans, limit: 1)).Page);
            Assert.Equal(2, newest.NextBeforeId);
            OwnerScanActivity offline = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<OwnerScanActivity>>(newest.Scans));
            Assert.Equal(OwnerActivityReason.RootUnavailable, offline.Reason);
            OwnerActivityPage older = Assert.IsType<OwnerActivityPage>((await ReadAsync(OwnerActivityView.Scans, beforeId: 2)).Page);
            OwnerScanActivity permission = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<OwnerScanActivity>>(older.Scans));
            Assert.Equal(Guid.Parse(correlation), permission.CorrelationId);
            Assert.Equal(OwnerActivityReason.Permission, permission.Reason);
            Assert.Null(older.NextBeforeId);

            OwnerActivityPage jobs = Assert.IsType<OwnerActivityPage>((await ReadAsync(OwnerActivityView.Jobs)).Page);
            OwnerJobActivity extract = Assert.Single(
                Assert.IsAssignableFrom<IReadOnlyList<OwnerJobActivity>>(jobs.Jobs), job => job.Kind == OwnerJobKind.Extract);
            Assert.Equal((OwnerJobState.Failed, OwnerActivityReason.Extraction), (extract.State, extract.Reason));

            SqliteConnectionFactory factory = await opened.Task.WaitAsync(stop.Token);
            await ExecuteActivitySqlAsync(factory, "UPDATE scan_runs SET correlation_id = $id WHERE id = 1;", ("$id", badCorrelation));
            await AssertUnreadableAsync(OwnerActivityView.Scans, beforeId: 2);
            await AssertUnreadableAsync(OwnerActivityView.Scans, beforeId: 2);
            await ExecuteActivitySqlAsync(factory, """
                UPDATE scan_runs SET correlation_id = $correlation, started_at = $bad, completed_at = $bad WHERE id = 1;
                """, ("$correlation", correlation), ("$bad", badTime));
            await AssertUnreadableAsync(OwnerActivityView.Scans, beforeId: 2);
            await ExecuteActivitySqlAsync(factory, "UPDATE scan_runs SET started_at = $now, completed_at = $now WHERE id = 1;", ("$now", now));
            OwnerActivityPage repaired = Assert.IsType<OwnerActivityPage>((await ReadAsync(OwnerActivityView.Scans, beforeId: 2)).Page);
            OwnerScanActivity recovered = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<OwnerScanActivity>>(repaired.Scans));
            Assert.Equal((permission.Id, permission.Reason, permission.CorrelationId), (recovered.Id, recovered.Reason, recovered.CorrelationId));
            await ExecuteActivitySqlAsync(factory, "UPDATE index_jobs SET expected_policy_revision = 2 WHERE id = 1;");
            await AssertUnreadableAsync(OwnerActivityView.Jobs);
            Assert.False(host.IsCompleted);

            async Task<GetOwnerActivityResult> ReadAsync(OwnerActivityView view, long beforeId = 0, int limit = 25)
            {
                Guid id = await SendAsync(client, operation, new GetOwnerActivityRequest
                {
                    View = view,
                    Filter = OwnerActivityFilter.All,
                    BeforeId = beforeId,
                    Limit = limit,
                }, stop.Token);
                byte[] frame = Assert.IsType<byte[]>(await IpcFrames.ReadAsync(client, stop.Token, () => stop.Token));
                string json = Encoding.UTF8.GetString(frame);
                foreach (string marker in new[] { "private-synthetic", badTime, "9173551", "relativePath", "leaseOwner",
                    "pathKey", "dedupeKey", "errorMessage", "fileId", Handshake(IpcEndpoint.Control).Capability })
                {
                    Assert.DoesNotContain(marker, json, StringComparison.OrdinalIgnoreCase);
                }

                var response = IpcJson.ReadResponse<GetOwnerActivityResult>(frame, IpcEndpoint.Control, operation, id);
                Assert.Equal(IpcProtocolVersion.Current, response.ProtocolVersion);
                return Assert.IsType<GetOwnerActivityResult>(response.Result);
            }

            async Task AssertUnreadableAsync(OwnerActivityView view, long beforeId = 0)
            {
                GetOwnerActivityResult response = await ReadAsync(view, beforeId);
                Assert.Equal(OwnerActivityIssue.Unreadable, response.Unavailable);
                Assert.Null(response.Page);
            }
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());
        JsonElement[] unreadable = ReadDiagnostics(Data).Where(record => Code(record) == "IPC_REQUEST_FAILED"
            && record.GetProperty("ipc_reason").GetString() == "owner_activity_unreadable").ToArray();
        Assert.NotEmpty(unreadable);
        Assert.All(unreadable, record =>
        {
            Assert.Equal("control", record.GetProperty("endpoint").GetString());
            Assert.NotEqual(Guid.Empty, record.GetProperty("correlation_id").GetGuid());
            Assert.DoesNotContain("private-synthetic", record.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(badTime, record.GetRawText(), StringComparison.Ordinal);
        });
    }

    [WindowsTheory]
    [InlineData("peer")]
    [InlineData("stop")]
    [InlineData("budget")]
    public async Task BuiltInOwnerActivityKeepsAdmissionUntilCancelledStorageReadDrains(string ending)
    {
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        PipeNames names = PipeNames.For(owner.Value, instance);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<SqliteConnectionFactory> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clock = new();
        int reads = 0;
        using CancellationTokenSource test = new(TestTimeout);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        using StartupOutput output = new(idle.SetResult);
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(DrainTimeout: TestTimeout,
            BeforeMigration: (factory, _) => { opened.SetResult(factory); return Task.CompletedTask; },
            Ipc: new(NameSuffix: instance, Clock: ending == "budget" ? clock : null, ActivityReadCheckpoint: PauseFirstRead)));
        OwnerActivityReader reader = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        GetOwnerActivityRequest request = new() { View = OwnerActivityView.Scans, Filter = OwnerActivityFilter.All };
        try
        {
            await idle.Task.WaitAsync(test.Token);
            using NamedPipeClientStream first = NewClient(names, IpcEndpoint.Control);
            await first.ConnectAsync(test.Token);
            await OpenAsync(first, IpcEndpoint.Control, test.Token);
            Guid requestId = await SendAsync(first, ControlOperations.GetOwnerActivity, request, test.Token);
            await reading.Task.WaitAsync(test.Token);
            await AssertBusyAsync();

            if (ending == "stop")
            {
                await stop.CancelAsync();
            }
            else if (ending == "peer")
            {
                first.Dispose();
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(3));
            }

            await cancelled.Task.WaitAsync(test.Token);
            Assert.False(host.IsCompleted);
            if (ending == "stop")
            {
                Assert.Throws<IOException>(() =>
                {
                    using FileStream exclusive = new(Path.Combine(Data, "index.db.worker.lock"), FileMode.Open,
                        FileAccess.ReadWrite, FileShare.None);
                });
            }
            else
            {
                await AssertBusyAsync();
                SqliteConnectionFactory factory = await opened.Task.WaitAsync(test.Token);
                await using (SqliteConnectionLease one = await factory.OpenReaderAsync(test.Token))
                await using (SqliteConnectionLease two = await factory.OpenReaderAsync(test.Token))
                await using (SqliteConnectionLease three = await factory.OpenReaderAsync(test.Token))
                {
                    Task<SqliteConnectionLease> pending = factory.OpenReaderAsync(test.Token);
                    Assert.False(pending.IsCompleted);
                    drain.SetResult();
                    await using SqliteConnectionLease released = await pending.WaitAsync(test.Token);
                }

                if (ending == "budget")
                {
                    var reply = await ReplyAsync<GetOwnerActivityResult>(first, IpcEndpoint.Control,
                        ControlOperations.GetOwnerActivity, requestId, test.Token);
                    Assert.Equal(OwnerActivityIssue.Deadline, reply.Result?.Unavailable);
                    Assert.Null(reply.Result?.Page);
                    Assert.Equal(OwnerActivityReadState.Ready, (await reader.ReadAsync(request, test.Token)).State);
                }

                Assert.False(host.IsCompleted);
            }
        }
        finally
        {
            drain.TrySetResult();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());

        async Task AssertBusyAsync()
        {
            OwnerActivityReadOutcome outcome = await reader.ReadAsync(request, test.Token);
            Assert.Equal(OwnerActivityReadState.Busy, outcome.State);
            Assert.Null(outcome.Page);
            Assert.Equal(1, Volatile.Read(ref reads));
        }

        async ValueTask PauseFirstRead(CancellationToken token)
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                reading.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.SetResult();
                    await drain.Task.WaitAsync(test.Token);
                    token.ThrowIfCancellationRequested();
                }
            }
        }
    }
}
