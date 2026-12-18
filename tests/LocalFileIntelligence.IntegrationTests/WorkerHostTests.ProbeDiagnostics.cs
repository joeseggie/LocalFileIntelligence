using System.Globalization;
using System.Text.Json;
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
    public async Task AbandonedBrowseProbeFaultWritesRedactedHandlerFailedDiagnostic()
    {
        const string privateMarker = "private-synthetic-probe-detail";
        long rootId;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            rootId = (await EnrollAsync(new(seed), CreateDirectory("synthetic-abandoned-probe"))).Id;
            await SeedBrowseGrantsAsync(seed, (rootId, false));
        }

        TaskCompletionSource<PipeNames> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<PipeObservation> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseProbe = new();
        TestClock clock = new();
        using CancellationTokenSource stop = new(TestTimeout);
        using StartupOutput output = new();
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(
            Reconciliation: new(Disabled: true),
            Ipc: new(NameSuffix: Guid.NewGuid(), Clock: clock, Transport: new(Bound: bound.SetResult),
                DecorateBrowseProbe: _ => (_, _, _) =>
                {
                    started.TrySetResult();
                    if (!releaseProbe.Wait(TestTimeout))
                    {
                        throw new TimeoutException("Synthetic probe was not released.");
                    }

                    throw new IOException(privateMarker);
                },
                Observe: observation =>
                {
                    if (observation is
                        {
                            Event: PipeEvent.RequestFailed,
                            Reason: PipeReason.HandlerFailed,
                            Endpoint: IpcEndpoint.Query,
                        })
                    {
                        observed.TrySetResult(observation);
                    }
                })));

        try
        {
            using var client = NewClient(await bound.Task.WaitAsync(stop.Token), IpcEndpoint.Query);
            await client.ConnectAsync(stop.Token);
            await OpenAsync(client, IpcEndpoint.Query, stop.Token);
            Guid request = await SendAsync(client, QueryOperations.ListDirectory,
                new ListDirectoryRequest { RootId = rootId }, stop.Token);
            await started.Task.WaitAsync(stop.Token);
            clock.Advance(TimeSpan.FromSeconds(5));
            await AssertBrowseErrorAsync(client, IpcEndpoint.Query, request, IpcErrorCodes.IndexBusy, true, stop.Token);

            releaseProbe.Set();
            PipeObservation observation = await observed.Task.WaitAsync(stop.Token);
            JsonElement diagnostic = Assert.Single(ReadDiagnostics(Data), record =>
                Code(record) == "IPC_REQUEST_FAILED"
                && record.GetProperty("correlation_id").GetGuid() == observation.CorrelationId);
            Assert.Equal("handler_failed", diagnostic.GetProperty("ipc_reason").GetString());
            AssertRedacted(diagnostic.GetRawText(), privateMarker);
            AssertRedacted(output.ToString() + error.ToString(), privateMarker);
        }
        finally
        {
            releaseProbe.Set();
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }
    }
}
