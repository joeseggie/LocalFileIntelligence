using System.Diagnostics;
using System.Globalization;
using System.Security.Principal;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService;
using static LocalFileIntelligence.IntegrationTests.NamedPipeEndpointTests;
using static LocalFileIntelligence.IntegrationTests.PipeAuthorizationFixture;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsFact]
    public async Task LocalSettingsStorageFaultReportsARedactedCorrelatedFailure()
    {
        const string privateDetail = "private-synthetic-settings-storage-fault";
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            await SeedCredentialAsync(seed, IpcEndpoint.Control);
            await ExecuteAsync(seed,
                $"""
                CREATE TRIGGER synthetic_reject_local_settings BEFORE INSERT ON settings
                WHEN NEW.name = 'local_index_settings'
                BEGIN SELECT RAISE(ABORT, '{privateDetail}'); END;
                """);
        }

        using Process self = Process.GetCurrentProcess();
        Guid instance = Guid.NewGuid();
        SecurityIdentifier owner = new(WindowsServiceTokenFactsReader.ReadPrimaryUserSid());
        using CancellationTokenSource stop = new(TestTimeout);
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using StartupOutput output = new(() => idle.TrySetResult());
        using StringWriter error = new(CultureInfo.InvariantCulture);
        Task<int> host = RunForegroundAsync(Data, output, error, stop.Token, new(Ipc: new(NameSuffix: instance)));
        OwnerSettingsClient client = new(() => new(owner, IpcEndpoint.Control, instance, self.SafeHandle, ReadFixtureCapability));
        IpcError failure;
        try
        {
            await idle.Task.WaitAsync(stop.Token);
            LocalSettingsSnapshot initial = Assert.IsType<LocalSettingsSnapshot>((await client.ReadAsync(stop.Token)).Value);
            var attempted = await client.SaveAsync(new()
            {
                IntervalMinutes = 75,
                ExpectedRevision = initial.Revision,
            }, stop.Token);

            Assert.Equal(OwnerSettingsStatus.Unavailable, attempted.Status);
            failure = Assert.IsType<IpcError>(attempted.Error);
            Assert.Equal(IpcErrorCodes.ServiceUnavailable, failure.Code);
            Assert.False(failure.Retryable);
            Assert.NotEqual(Guid.Empty, failure.CorrelationId);
            Assert.DoesNotContain(privateDetail, failure.Message);

            LocalSettingsSnapshot unchanged = Assert.IsType<LocalSettingsSnapshot>((await client.ReadAsync(stop.Token)).Value);
            Assert.Equal(initial.IntervalMinutes, unchanged.IntervalMinutes);
            Assert.Equal(initial.Revision, unchanged.Revision);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(0, await host.WaitAsync(TestTimeout));
        }

        Assert.Empty(error.ToString());
        var diagnostic = Assert.Single(ReadDiagnostics(Data), entry =>
            WorkerDiagnosticsTests.Code(entry) == "IPC_REQUEST_FAILED"
            && entry.GetProperty("correlation_id").GetGuid() == failure.CorrelationId);
        Assert.Equal("settings_storage_failed", diagnostic.GetProperty("ipc_reason").GetString());
        Assert.DoesNotContain(privateDetail, diagnostic.GetRawText());
    }
}
