using System.ComponentModel;
using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Infrastructure.Watching;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Diagnostics;
using LocalFileIntelligence.WindowsService.Ipc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;

namespace LocalFileIntelligence.WindowsService;

[SupportedOSPlatform("windows")]
internal sealed class IndexingWorker(
    string dataDirectory, TextWriter output, IHostApplicationLifetime lifetime, WorkerHealthQueries health,
    WorkerDiagnosticFallback fallback, WorkerRunHooks? hooks, InstalledWorkerOptions? installed,
    string? foregroundSid, Guid? foregroundIpcInstance, Action<int> setServiceExitCode)
    : BackgroundService
{
    internal WorkerFailure? Failure { get; private set; }
    internal bool StorageReleased { get; private set; } = true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (installed?.ValidationAttempt is { } attempt)
        {
            await ValidateInstallationAsync(attempt, installed, stoppingToken);
            return;
        }

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, lifetime.ApplicationStopping);
        stoppingToken = stop.Token;
        WorkerStorageOwner? storage = null;
        WorkerDiagnostics? diagnostics = null;
        DiagnosticFailure? failureDetail = null;
        using CancellationTokenSource readStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        try
        {
            string ownerSid;
            if (installed is null)
            {
                ownerSid = foregroundSid ?? throw new InvalidOperationException("The foreground owner was not verified.");
                storage = await (hooks?.OpenStorage ?? SqliteConnectionFactory.CreateForWorkerAsync)(dataDirectory, stoppingToken);
            }
            else
            {
                InstalledStorageOwner owner = await VerifyInstalledOwnerAsync(installed, stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();
                ownerSid = ReadInstalledPipeOwner(owner.Sid);
                storage = await SqliteConnectionFactory.CreateForInstalledWorkerAsync(dataDirectory, owner, stoppingToken);
            }

            StorageReleased = false;
            diagnostics = CreateDiagnostics(storage);
            diagnostics.Write(new(DiagnosticCode.Started, Phase: ServicePhase.Starting));
            health.BeginMigration();
            if (hooks?.BeforeMigration is { } beforeMigration)
            {
                await beforeMigration(storage.Factory, stoppingToken);
            }

            try
            {
                await SqliteMigrationRunner.ApplyAsync(storage.Factory, stoppingToken);
            }
            catch (Exception error) when (error is not InstalledStorageGuardException
                && error is SqliteException or IOException or UnauthorizedAccessException
                    or InvalidDataException or InvalidOperationException or FormatException or ArgumentException)
            {
                Failure = WorkerFailure.MigrationFailed;
                failureDetail = DiagnosticFailure.Describe(error);
                return;
            }

            diagnostics.Write(new(DiagnosticCode.MigrationCompleted, Phase: ServicePhase.Migrating));
            health.BeginRecovery(new(storage.Factory, hooks?.HealthReadCheckpoint), readStop.Token);
            await RunIndexingAsync(storage, diagnostics, ownerSid, stoppingToken);
        }
        catch (WorkerStorageOpenException error)
        {
            Failure = WorkerCommand.MapStorageFailure(error.Failure);
            failureDetail = DiagnosticFailure.Describe(error);
        }
        catch (InstalledStorageGuardException error)
        {
            Failure = WorkerCommand.MapStorageFailure(error.Failure);
            failureDetail = DiagnosticFailure.Describe(error);
        }
        catch (ServiceIdentityException error)
        {
            Failure = error.Failure;
            failureDetail = DiagnosticFailure.Describe(error);
        }
        catch (OperationCanceledException error) when (stoppingToken.IsCancellationRequested && error.CancellationToken == stoppingToken)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Failure = WorkerFailure.WorkerFailed;
            failureDetail = DiagnosticFailure.Describe(error);
        }
        finally
        {
            health.BeginStopping(Failure);
            try
            {
                try
                {
                    await readStop.CancelAsync();
                }
                finally
                {
                    await health.DrainAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            finally
            {
                try
                {
                    using (diagnostics)
                    {
                        WorkerDiagnosticEvent? failureEvent = Failure is { } failed
                            ? new(DiagnosticCode.HostFailure, HostFailure: failed, Failure: failureDetail,
                                Phase: health.GetLifecycle().FailurePhase)
                            : null;
                        bool recorded = diagnostics?.Finish(failureEvent) == true;
                        if (!recorded && Failure is { } unrecorded)
                        {
                            fallback.WriteUnrecordedFailure(unrecorded, failureDetail);
                        }
                    }
                }
                finally
                {
                    try
                    {
                        storage?.Dispose();
                        StorageReleased = true;
                    }
                    catch (Exception error) when (error is IOException or InvalidOperationException)
                    {
                        Failure = WorkerFailure.WorkerFailed;
                        fallback.WriteUnrecordedFailure(WorkerFailure.WorkerFailed, DiagnosticFailure.Describe(error));
                    }

                    if (Failure is not null)
                    {
                        if (installed is not null)
                        {
                            setServiceExitCode(WorkerCommand.ServiceExitCode(Failure));
                        }

                        health.BeginStopping(Failure);
                        lifetime.StopApplication();
                    }
                }
            }
        }
    }

    private async Task ValidateInstallationAsync(Guid attempt, InstalledWorkerOptions options, CancellationToken stoppingToken)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, lifetime.ApplicationStopping);
        RootPreflightReport roots = new();
        WorkerFailure? failure = WorkerFailure.WorkerFailed;
        try
        {
            failure = await InstallationPreflight.RunAsync(dataDirectory,
                token => VerifyInstalledOwnerAsync(options, token), roots, hooks?.Installed, stop.Token);
        }
        finally
        {
            // Report the default failure on unexpected unwind, after validation has released its handles.
            Failure = failure ?? (stop.IsCancellationRequested ? WorkerFailure.ValidationCancelled : null);
            try
            {
                setServiceExitCode(WorkerCommand.ServiceExitCode(Failure));
                fallback.WriteInstallationResult(attempt, new(Failure, roots));
                await Task.Delay(hooks?.Installed?.ResultHold ?? TimeSpan.FromSeconds(15), stop.Token);
                if (Failure is null)
                {
                    Failure = WorkerFailure.ValidationTimeout;
                    setServiceExitCode(WorkerCommand.ServiceExitCode(Failure));
                }
            }
            catch (OperationCanceledException error) when (stop.IsCancellationRequested && error.CancellationToken == stop.Token)
            {
                // SCM has consumed the result or requested cancellation.
            }
            finally
            {
                health.BeginStopping(Failure);
                lifetime.StopApplication();
            }
        }
    }

    private async Task<InstalledStorageOwner> VerifyInstalledOwnerAsync(InstalledWorkerOptions options, CancellationToken cancellationToken)
    {
        IServiceTokenFactsReader reader = hooks?.Installed?.IdentityReader ?? new WindowsServiceTokenFactsReader();
        await new ServiceIdentityValidator(reader).ValidateAsync(options.OwnerSid, cancellationToken);
        try
        {
            // In synthetic host tests, filesystem access still runs as the interactive fixture owner.
            return new(hooks?.Installed?.StorageFixtureSid ?? options.OwnerSid, reader.ReadLocalAppData(cancellationToken));
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException)
        {
            throw new WorkerStorageOpenException(WorkerStorageFailure.DirectoryUnavailable, error);
        }
    }

    private static string ReadInstalledPipeOwner(string expectedSid)
    {
        string sid;
        try
        {
            sid = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
        }
        catch (Exception error) when (error is Win32Exception or InvalidDataException or UnauthorizedAccessException)
        {
            throw new ServiceIdentityException(WorkerFailure.IdentityUnavailable, error);
        }

        return sid == expectedSid ? sid : throw new ServiceIdentityException(WorkerFailure.OwnerMismatch);
    }

    private WorkerDiagnostics CreateDiagnostics(WorkerStorageOwner storage)
    {
        WorkerDiagnosticHooks? diagnosticHooks = hooks?.Diagnostics;
        return new(Open, fallback, diagnosticHooks?.Clock ?? TimeProvider.System,
            diagnosticHooks?.Budget ?? WorkerDiagnostics.DefaultBudget);

        IDiagnosticSlot? Open(int index, bool create)
        {
            if (storage.OpenDiagnosticSlot(index, create) is not { } stream)
            {
                return null;
            }

            FileDiagnosticSlot slot = new(stream);
            if (diagnosticHooks?.DecorateSlot is not { } decorate)
            {
                return slot;
            }

            try
            {
                return decorate(slot);
            }
            catch
            {
                slot.Dispose();
                throw;
            }
        }
    }

    private async Task RunIndexingAsync(WorkerStorageOwner storage, WorkerDiagnostics diagnostics, string ownerSid,
        CancellationToken stoppingToken)
    {
        WorkerPipeHooks? ipc = hooks?.Ipc;
        Guid? instance = ipc?.NameSuffix;
        if (instance is null && (installed is null || hooks?.Installed?.IsServiceContext is not null))
        {
            instance = foregroundIpcInstance ?? fallback.WorkerId;
        }

        PipeServerTiming timing = ipc?.Timing ?? PipeServerTiming.Default;
        TimeProvider clock = ipc?.Clock ?? TimeProvider.System;
        WorkerPipeDiagnostics pipeDiagnostics = new(diagnostics, clock, timing.DiagnosticRepeat);
        IIpcAuthorizationReader authorization = new SqliteIpcAuthorizationReader(storage.Factory);
        authorization = ipc?.DecorateAuthorization?.Invoke(authorization) ?? authorization;
        SqliteIndexRootRepository roots = new(storage.Factory);
        SqliteLocalSettingsRepository settings = new(storage.Factory);
        WindowsVerifiedPathReader pathReader = new();
        TimeProvider indexingClock = hooks?.IndexingClock ?? TimeProvider.System;
        OwnerEditWake editWake = new();
        OwnerExclusionEditor editor = new(roots, pathReader, storage.Overlaps, indexingClock);
        TimeSpan availableForBrowse = timing.Query - timing.TerminalWrite;
        long defaultBrowseTicks = Math.Min(availableForBrowse.Ticks, Math.Min(TimeSpan.FromSeconds(5).Ticks, timing.Query.Ticks / 2));
        TimeSpan browseBudget = ipc?.BrowseReadBudget ?? TimeSpan.FromTicks(defaultBrowseTicks);
        if (browseBudget <= TimeSpan.Zero || browseBudget > availableForBrowse || browseBudget >= timing.Query)
        {
            throw new InvalidOperationException("The browse read budget must leave time for IPC reply preparation.");
        }

        using CancellationTokenSource serviceStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var verifier = new WindowsBrowsePathVerifier(
            ipc?.DecorateBrowseProbe?.Invoke(WindowsBrowsePathVerifier.Verify) ?? WindowsBrowsePathVerifier.Verify,
            serviceStop.Token, () => Observe(new(PipeEvent.RequestFailed, PipeReason.HandlerFailed, IpcEndpoint.Query, Guid.NewGuid())));
        var browse = new DirectoryBrowseHandler(new DirectoryBrowseQueries(new SqliteDirectoryBrowseReader(storage.Factory),
            verifier, storage.Overlaps, clock, browseBudget));
        var contentVerifier = verifier.ForContent(
            ipc?.DecorateContentProbe?.Invoke(WindowsBrowsePathVerifier.VerifyContent) ?? WindowsBrowsePathVerifier.VerifyContent);
        var search = new ContentSearchHandler(new(new SqliteContentSearchReader(storage.Factory, scoreCheckpoint: ipc?.SearchScoreCheckpoint),
            contentVerifier, storage.Overlaps, clock, TimeSpan.FromTicks(defaultBrowseTicks)));
        var metadataSearch = new MetadataSearchHandler(new(new SqliteMetadataSearchReader(storage.Factory, ipc?.MetadataReadCheckpoint),
            verifier, storage.Overlaps, clock, TimeSpan.FromTicks(defaultBrowseTicks)));
        RootManagementWake rootWake = new();
        RootScanCancellation scanCancellation = new();
        using RootManagementHandler managedRoots = new(storage, health, rootWake, clock, indexingClock, ipc?.Roots, scanCancellation);
        PipeDispatch overrides = ipc?.Dispatch ?? new();
        PipeDispatch dispatch = overrides with
        {
            Query = overrides.Query ?? QueryAsync,
            Dashboard = new DashboardStatusHandler(health).ReadAsync,
            Activity = new OwnerActivityHandler(health, new SqliteWorkerActivityReader(storage.Factory, ipc?.ActivityReadCheckpoint),
                clock, Observe).ReadAsync,
            ManagedRoots = overrides.ManagedRoots ?? managedRoots.HandleAsync,
            Settings = new OwnerSettingsHandler(settings, roots, editor, indexingClock, editWake.Signal).HandleAsync,
            Roots = overrides.Roots ?? managedRoots.HandleAsync,
            RegisterRootSettlement = overrides.RegisterRootSettlement ?? managedRoots.RegisterSettlement,
        };
        PipeSessionDispatcher dispatcher = new(timing, clock, Observe, new(ownerSid, authorization), dispatch);
        NamedPipeEndpoint endpoint = new(ownerSid, PipeNames.For(ownerSid, instance), timing, clock, Observe, ipc?.Transport);

        Task transport = endpoint.RunAsync(dispatcher.RunAsync, serviceStop.Token);
        Task indexing = RunIndexingLoopsAsync(storage, diagnostics, roots, settings, pathReader, editWake, rootWake,
            indexingClock, scanCancellation, serviceStop.Token);
        try
        {
            await Task.WhenAny(transport, indexing);
        }
        finally
        {
            try
            {
                await serviceStop.CancelAsync();
            }
            finally
            {
                await Task.WhenAll(DrainAsync(transport, serviceStop.Token), DrainAsync(indexing, serviceStop.Token));
            }
        }

        stoppingToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("An indexing or IPC loop stopped unexpectedly.");

        ValueTask<PipeReply> QueryAsync(PipeRequestContext context, IpcRequest request, CancellationToken token) =>
            request.Operation switch
            {
                QueryOperations.SearchFiles => metadataSearch.ReadAsync(context, request, token),
                QueryOperations.SearchContent => search.ReadAsync(context, request, token),
                QueryOperations.ListIndexRoots or QueryOperations.ListDirectory or QueryOperations.GetDirectoryTree
                    or QueryOperations.GetFileMetadata => browse.ReadAsync(context, request, token),
                _ => ValueTask.FromResult<PipeReply>(new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable)),
            };

        void Observe(PipeObservation observation)
        {
            pipeDiagnostics.Observe(observation);
            ipc?.Observe?.Invoke(observation);
        }
    }

    private async Task RunIndexingLoopsAsync(WorkerStorageOwner storage, WorkerDiagnostics diagnostics,
        SqliteIndexRootRepository roots, ILocalSettingsReader settings, IVerifiedPathReader pathReader,
        OwnerEditWake editWake, RootManagementWake rootWake, TimeProvider clock, RootScanCancellation scanCancellation,
        CancellationToken stoppingToken)
    {
        if (hooks?.Ipc?.Roots?.BeforeRecovery is { } beforeRecovery)
        {
            await beforeRecovery(stoppingToken);
        }

        SqliteScanRunRepository scans = new(storage.Factory);
        WorkerPathJobHooks? pathHooks = hooks?.PathJobs;
        SqliteIndexJobRepository jobs = new(storage.Factory, clock);
        SqliteFileEntryRepository entries = new(storage.Factory);
        IEnrolledTreeReader reader = new WindowsEnrolledTreeReader();
        if (hooks?.DecorateReader is { } decorate)
        {
            reader = decorate(reader);
        }

        RootScanRunner runner = new(scans, new(new(roots, reader, clock, WindowsRootDirectoryVerifier.ProbeBinding), entries, clock), clock);
        WorkerReconciliationDiagnostics reconciliationDiagnostics = new(diagnostics, clock);
        StartupIndexingPass pass = new(roots, scans, jobs, runner, clock, storage.Overlaps,
            error => installed is not null && error is InstalledStorageGuardException, ResetStartupPacingAsync, scanCancellation);
        Guid correlationId = Guid.NewGuid();
        StartupObserver startup = new(health, diagnostics, correlationId);
        StartupIndexingSummary summary = await pass.RunAsync(
            observation => ReportStartupObservation(observation, correlationId, diagnostics, output), startup, stoppingToken);
        health.PassCompleted();
        diagnostics.Write(new(DiagnosticCode.StartupPass, PassId: correlationId, Summary: summary));
        await output.WriteLineAsync(FormattableString.Invariant(
            $"{StartupIndexingDiagnostics.PassSummary} correlation_id={correlationId:D} recovered_scans={summary.RecoveredScans} recovered_leases={summary.RecoveredLeases} scanned_roots={summary.ScannedRoots} deferred_roots={summary.DeferredRoots} overlapping_roots={summary.OverlappingRoots}"));

        stoppingToken.ThrowIfCancellationRequested();
        WorkerWatchHooks? watchHooks = hooks?.Watching;
        IRootWatcherFactory factory = new WindowsRootWatcherFactory();
        WorkerPathJobDiagnostics pathDiagnostics = new(diagnostics, clock);
        WorkerReconciliationHooks? rootHooks = hooks?.Reconciliation;
        RootWatchCoordinator? coordinator = null;
        RootReconciliationProcessor? reconciliation = rootHooks?.Disabled == true ? null : new(
            roots, jobs, jobs, scans, runner, storage.Overlaps, ClassifyDispatchFailure, clock, settings, startup.DeferredRoots,
            observation =>
            {
                health.RuntimeObserved(observation);
                reconciliationDiagnostics.Observe(observation);
                rootHooks?.Observe?.Invoke(observation);
            }, () => coordinator?.RequestRefresh(), rootHooks?.BeforeWalk,
            status => diagnostics.Write(new(DiagnosticCode.SettingsReadFailed, SettingsIssue: status)), scanCancellation);
        BackgroundJobProcessor processor = new(jobs, roots, pathHooks?.DecorateReader?.Invoke(pathReader) ?? pathReader,
            storage.Overlaps, startup.DeferredRoots, ClassifyDispatchFailure,
            observation =>
            {
                pathDiagnostics.Observe(observation);
                pathHooks?.Observe?.Invoke(observation);
            }, clock, reconciliation, entries,
            issue => diagnostics.Write(new(DiagnosticCode.IndexMaintenanceDeferred, MaintenanceIssue: issue)));
        coordinator = new(roots, watchHooks?.DecorateScheduler?.Invoke(jobs) ?? jobs,
            watchHooks?.DecorateFactory?.Invoke(factory) ?? factory, storage.Overlaps,
            error => WorkerCommand.ClassifyWatchStorageFailure(error, installed is not null),
            new WatchObserver(diagnostics, watchHooks?.Observe), watchHooks?.Clock ?? TimeProvider.System,
            watchHooks?.RootMarkersOnly == true ? null : jobs, processor.SignalWork, clock,
            reconciliation is null ? startup.DeferredRoots.Contains : reconciliation.IsRecoveryHeld,
            reconciliation is null ? null : reconciliation.NotifyRearmed);
        watchHooks?.CaptureRefresh?.Invoke(coordinator.RequestRefresh);
        rootHooks?.CaptureWake?.Invoke(processor.SignalWork);
        editWake.Attach(coordinator.RequestRefresh, processor.SignalWork);
        rootWake.Attach(coordinator.RequestRefresh, processor.SignalWork);

        using CancellationTokenSource peers = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task watches = coordinator.RunAsync(peers.Token, peers.CancelAsync);
        Task dispatch = processor.RunAsync(peers.Token);
        await Task.WhenAny(watches, dispatch);
        try
        {
            await peers.CancelAsync();
        }
        finally
        {
            await Task.WhenAll(DrainAsync(watches, peers.Token), DrainAsync(dispatch, peers.Token));
        }

        stoppingToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("An indexing loop stopped unexpectedly.");

        PathJobOutcome? ClassifyDispatchFailure(Exception error) => error switch
        {
            InstalledStorageGuardException when installed is not null => PathJobOutcome.StorageUnavailable,
            _ when WorkerCommand.ClassifyWatchStorageFailure(error, installed is not null).Reason == WatchStorageFailureReason.Contention
                => PathJobOutcome.StorageBusy,
            _ => null,
        };

        async Task ResetStartupPacingAsync(ScanRun run, CancellationToken token)
        {
            try
            {
                await jobs.ResetRootPacingAsync(run, token);
            }
            catch (Exception error) when (ClassifyDispatchFailure(error) is { } failure)
            {
                reconciliationDiagnostics.Observe(new(RootReconciliationEvent.OutcomeUnrecorded, run.RootId,
                    run.ExpectedPolicyRevision, run.CorrelationId, Issue: failure == PathJobOutcome.StorageBusy
                        ? RootReconciliationIssue.StorageBusy : RootReconciliationIssue.StorageUnavailable));
            }
        }
    }

    private static async Task DrainAsync(Task loop, CancellationToken token)
    {
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token)
        {
        }
    }

    private sealed class OwnerEditWake
    {
        private readonly object _gate = new();
        private Action? _refresh;
        private Action? _dispatch;
        private bool _refreshPending;
        private bool _dispatchPending;

        internal void Signal(bool policyChanged)
        {
            lock (_gate)
            {
                _refreshPending |= policyChanged;
                _dispatchPending = true;
                Flush();
            }
        }

        internal void Attach(Action refresh, Action dispatch)
        {
            lock (_gate)
            {
                _refresh = refresh;
                _dispatch = dispatch;
                Flush();
            }
        }

        private void Flush()
        {
            if (_refreshPending && _refresh is { } refresh)
            {
                _refreshPending = false;
                refresh();
            }
            if (_dispatchPending && _dispatch is { } dispatch)
            {
                _dispatchPending = false;
                dispatch();
            }
        }
    }

    internal static void ReportStartupObservation(
        StartupIndexingEvent observation, Guid passId, WorkerDiagnostics diagnostics, TextWriter output)
    {
        diagnostics.Write(WorkerDiagnosticEvent.FromStartup(observation, passId));
        string hashCoverage = observation.HashCoverageComplete switch
        {
            true => " hash_coverage=complete",
            false => " hash_coverage=incomplete",
            null => string.Empty,
        };
        output.WriteLine($"{observation.Code} correlation_id={observation.CorrelationId ?? passId:D}{hashCoverage}");
    }

    private sealed class StartupObserver(WorkerHealthQueries health, WorkerDiagnostics diagnostics, Guid passId) : IStartupPassObserver
    {
        internal HashSet<long> DeferredRoots { get; } = [];

        public void RootsRead(IReadOnlyList<IndexRoot> roots) => health.RootsRead(roots);

        public void RecoveryCompleted()
        {
            health.RecoveryCompleted();
            diagnostics.Write(new(DiagnosticCode.RecoveryCompleted, PassId: passId));
        }

        public void ScanStarted(ScanRun run) => health.ScanStarted(run);

        public void RootObserved(long rootId, StartupRootObservation observation)
        {
            if (observation.State is RootStartupState.ClockSkewDeferred or RootStartupState.FinishUncommitted)
            {
                DeferredRoots.Add(rootId);
            }

            health.RootObserved(rootId, observation);
        }
    }

    private sealed class WatchObserver(
        WorkerDiagnostics diagnostics, Action<RootWatchObservation>? observe) : IRootWatchObserver
    {
        public void Observe(RootWatchObservation observation)
        {
            diagnostics.Write(WorkerDiagnosticEvent.FromWatch(observation));
            observe?.Invoke(observation);
        }
    }
}
