using System.ComponentModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Diagnostics;
using LocalFileIntelligence.WindowsService.Ipc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace LocalFileIntelligence.WindowsService;

internal enum WorkerFailure
{
    IdentityUnsupported,
    InvalidDirectory,
    WorkingDirectory,
    DirectoryUnavailable,
    LeaseBusy,
    LeaseUnavailable,
    MigrationFailed,
    WorkerFailed,
    StopTimeout,
    OwnerMismatch,
    LogonUnsupported,
    AccountUnsupported,
    PrivilegeUnsupported,
    IdentityUnavailable,
    DataAclUnsafe,
    DataAccessDenied,
    SchemaIncompatible,
    StorageRecoveryRequired,
    ValidationCancelled,
    ValidationTimeout,
}

internal sealed record WorkerRunHooks(
    Func<SqliteConnectionFactory, CancellationToken, Task>? BeforeMigration = null,
    Func<IEnrolledTreeReader, IEnrolledTreeReader>? DecorateReader = null,
    TimeSpan? ShutdownTimeout = null,
    TimeSpan? DrainTimeout = null,
    Func<string?>? ExpectedUserSid = null,
    Func<string, CancellationToken, Task<WorkerStorageOwner>>? OpenStorage = null,
    Action<IServiceHealthQueries>? CaptureHealthQueries = null,
    Func<CancellationToken, ValueTask>? HealthReadCheckpoint = null,
    TimeProvider? HealthClock = null,
    TimeSpan? HealthReadBudget = null,
    WorkerDiagnosticHooks? Diagnostics = null,
    InstalledWorkerHooks? Installed = null,
    WorkerWatchHooks? Watching = null,
    WorkerPathJobHooks? PathJobs = null,
    TimeProvider? IndexingClock = null,
    WorkerReconciliationHooks? Reconciliation = null,
    WorkerPipeHooks? Ipc = null);

internal sealed record WorkerPipeHooks(
    Guid? NameSuffix = null,
    PipeServerTiming? Timing = null,
    TimeProvider? Clock = null,
    PipeTransportHooks? Transport = null,
    PipeDispatch? Dispatch = null,
    Action<PipeObservation>? Observe = null,
    Func<IIpcAuthorizationReader, IIpcAuthorizationReader>? DecorateAuthorization = null,
    Func<CancellationToken, ValueTask>? ActivityReadCheckpoint = null,
    TimeSpan? BrowseReadBudget = null,
    Func<BrowseNativeProbe, BrowseNativeProbe>? DecorateBrowseProbe = null,
    WorkerRootControlHooks? Roots = null,
    Func<SqliteConnection, CancellationToken, ValueTask>? SearchScoreCheckpoint = null,
    Func<BrowseNativeProbe, BrowseNativeProbe>? DecorateContentProbe = null,
    Func<CancellationToken, ValueTask>? MetadataReadCheckpoint = null);

internal sealed record WorkerRootControlHooks(
    Func<RootWriteStage, CancellationToken, Task>? WriteCheckpoint = null,
    Func<string, IndexRoot?, CancellationToken, IVerifiedRootDirectory>? Verify = null,
    Func<CancellationToken, Task>? BeforeRecovery = null);

internal sealed record WorkerWatchHooks(
    Func<IRootWatcherFactory, IRootWatcherFactory>? DecorateFactory = null,
    Func<IRootReconciliationScheduler, IRootReconciliationScheduler>? DecorateScheduler = null,
    TimeProvider? Clock = null,
    Action<Action>? CaptureRefresh = null,
    Action<RootWatchObservation>? Observe = null,
    bool RootMarkersOnly = false);

internal sealed record WorkerPathJobHooks(
    Func<IVerifiedPathReader, IVerifiedPathReader>? DecorateReader = null,
    Action<PathJobObservation>? Observe = null);

internal sealed record WorkerReconciliationHooks(
    bool Disabled = false,
    Func<ScanRun, CancellationToken, Task>? BeforeWalk = null,
    Action<RootReconciliationObservation>? Observe = null,
    Action<Action>? CaptureWake = null);

internal static class WorkerCommand
{
    internal static Task<int> RunForegroundAsync(string dataDirectory, TextWriter output, TextWriter error,
        CancellationToken stopToken, WorkerRunHooks? hooks = null, Guid? ipcInstance = null) =>
        RunAsync(dataDirectory, arguments: null, output, error, stopToken, hooks, ipcInstance);

    internal static Task<int> RunServiceAsync(IReadOnlyList<string> arguments, TextWriter output, TextWriter error,
        CancellationToken stopToken, WorkerRunHooks? hooks = null) =>
        RunAsync(dataDirectory: null, arguments, output, error, stopToken, hooks, foregroundIpcInstance: null);

    internal static WatchStorageFailure ClassifyWatchStorageFailure(Exception error, bool installedMode)
    {
        Exception cause = error is IndexRootReadException { InnerException: { } inner } ? inner : error;
        return cause switch
        {
            InstalledStorageGuardException => new(installedMode ? WatchStorageFailureReason.Unavailable : WatchStorageFailureReason.Unexpected),
            SqliteException sqlite => new((sqlite.SqliteErrorCode & 0xFF) is 5 or 6 or 15
                ? WatchStorageFailureReason.Contention : WatchStorageFailureReason.Unavailable, sqlite.SqliteExtendedErrorCode),
            IOException or UnauthorizedAccessException or InvalidDataException or FormatException or OverflowException
                => new(WatchStorageFailureReason.Unavailable),
            _ => new(WatchStorageFailureReason.Unexpected),
        };
    }

    private static async Task<int> RunAsync(
        string? dataDirectory, IReadOnlyList<string>? arguments, TextWriter output, TextWriter error,
        CancellationToken stopToken, WorkerRunHooks? hooks, Guid? foregroundIpcInstance)
    {
        if (!OperatingSystem.IsWindows())
        {
            await error.WriteLineAsync("HOST_PLATFORM_UNSUPPORTED: The worker requires Windows.");
            return 2;
        }

        bool serviceMode = arguments is not null;
        if (serviceMode != (hooks?.Installed?.IsServiceContext ?? WindowsServiceHelpers.IsWindowsService)())
        {
            await error.WriteLineAsync("HOST_MODE_INVALID: Use --service only under SCM and --foreground outside SCM.");
            return 2;
        }

        InstalledWorkerOptions? installed = null;
        if (arguments is not null)
        {
            installed = InstalledWorkerOptions.Parse(arguments);
            if (installed is null)
            {
                await error.WriteLineAsync("USAGE_ERROR: Use --help for valid commands.");
                return 2;
            }

            dataDirectory = installed.DataDirectory;
        }

        ArgumentNullException.ThrowIfNull(dataDirectory);
        WorkerDiagnosticFallback fallback = new(Guid.NewGuid(), serviceMode, error);
        hooks?.Diagnostics?.CaptureFallback?.Invoke(fallback);
        WorkerHealthQueries health = new(hooks?.HealthClock ?? hooks?.IndexingClock ?? TimeProvider.System,
            hooks?.HealthReadBudget ?? TimeSpan.FromSeconds(3));
        hooks?.CaptureHealthQueries?.Invoke(health);
        string? foregroundSid = serviceMode ? null : GetForegroundOwnerSid(hooks?.ExpectedUserSid);
        if (!serviceMode && foregroundSid is null)
        {
            health.BeginStopping(WorkerFailure.IdentityUnsupported);
            health.MarkStopped();
            fallback.WriteUnrecordedFailure(WorkerFailure.IdentityUnsupported);
            return fallback.ReportExit(WorkerFailure.IdentityUnsupported);
        }

        WorkerFailure? failure = await RunHostAsync(installed, foregroundSid, dataDirectory, output, stopToken, health, fallback,
            hooks, foregroundIpcInstance);
        return failure is { } known ? fallback.ReportExit(known) : 0;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<WorkerFailure?> RunHostAsync(
        InstalledWorkerOptions? installed, string? foregroundSid, string dataDirectory, TextWriter output, CancellationToken stopToken, WorkerHealthQueries health,
        WorkerDiagnosticFallback fallback, WorkerRunHooks? hooks, Guid? foregroundIpcInstance)
    {
        IHost host;
        IHostApplicationLifetime lifetime;
        IndexingWorker? worker = null;
        Action<int>? setServiceExitCode = hooks?.Installed?.SetServiceExitCode;
        try
        {
            HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new()
            {
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = typeof(WorkerCommand).Assembly.GetName().Name,
            });
            if (installed is not null && hooks?.Installed?.IsServiceContext is null)
            {
                builder.Services.AddWindowsService();
            }

            builder.Logging.ClearProviders();
            builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
            builder.Services.Configure<HostOptions>(
                options => options.ShutdownTimeout = hooks?.ShutdownTimeout ?? TimeSpan.FromSeconds(30));
            builder.Services.AddSingleton<IServiceHealthQueries>(health);
            builder.Services.AddHostedService<IndexingWorker>(services =>
                worker = new(dataDirectory, output, services.GetRequiredService<IHostApplicationLifetime>(), health, fallback,
                    hooks, installed, foregroundSid, foregroundIpcInstance, code => setServiceExitCode?.Invoke(code)));
            host = builder.Build();
            lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            if (installed is not null && hooks?.Installed?.IsServiceContext is null)
            {
                if (host.Services.GetRequiredService<IHostLifetime>() is not WindowsServiceLifetime service)
                {
                    host.Dispose();
                    throw new InvalidOperationException("SCM mode requires the Windows service lifetime.");
                }

                setServiceExitCode = code => service.ExitCode = code;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            fallback.WriteUnrecordedFailure(WorkerFailure.WorkerFailed, DiagnosticFailure.Describe(error));
            health.BeginStopping(WorkerFailure.WorkerFailed);
            health.MarkStopped();
            return WorkerFailure.WorkerFailed;
        }

        health.AttachHost(lifetime.ApplicationStopping);
        using CancellationTokenRegistration healthRegistration = lifetime.ApplicationStopping.Register(() => health.BeginStopping());
        using CancellationTokenRegistration stopRegistration = stopToken.Register(lifetime.StopApplication);
        WorkerFailure? failure = null;
        try
        {
            await host.StartAsync(stopToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            fallback.WriteUnrecordedFailure(WorkerFailure.WorkerFailed, DiagnosticFailure.Describe(error));
            failure = WorkerFailure.WorkerFailed;
            setServiceExitCode?.Invoke(ServiceExitCode(failure));
            health.BeginStopping(failure);
        }

        try
        {
            await host.StopAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            fallback.WriteUnrecordedFailure(WorkerFailure.WorkerFailed, DiagnosticFailure.Describe(error));
            failure ??= WorkerFailure.WorkerFailed;
        }

        if (worker?.ExecuteTask is Task executing)
        {
            WorkerFailure? completionFailure = await ObserveWorkerCompletionAsync(executing,
                hooks?.DrainTimeout ?? TimeSpan.FromSeconds(5), stopToken, lifetime.ApplicationStopping);
            if (completionFailure is WorkerFailure.StopTimeout)
            {
                // The worker still owns storage. Do not dispose or detach it from its lifetime.
                health.BeginStopping(completionFailure);
                return completionFailure;
            }

            if (completionFailure is { } known)
            {
                Exception? cause = executing.Exception?.InnerException;
                fallback.WriteUnrecordedFailure(known, cause is null ? null : DiagnosticFailure.Describe(cause));
            }

            failure = completionFailure ?? worker.Failure ?? failure;
        }

        try
        {
            host.Dispose();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            fallback.WriteUnrecordedFailure(WorkerFailure.WorkerFailed, DiagnosticFailure.Describe(error));
            failure ??= WorkerFailure.WorkerFailed;
        }

        health.BeginStopping(failure);
        if (worker?.StorageReleased != false)
        {
            health.MarkStopped();
        }

        return failure;
    }

    internal static async Task<WorkerFailure?> ObserveWorkerCompletionAsync(
        Task executing, TimeSpan drainTimeout, CancellationToken stopToken, CancellationToken applicationStopping)
    {
        if (!executing.IsCompleted)
        {
            using CancellationTokenSource deadline = new();
            await Task.WhenAny(executing, Task.Delay(drainTimeout, deadline.Token));
            deadline.Cancel();
        }

        if (!executing.IsCompleted)
        {
            return WorkerFailure.StopTimeout;
        }

        if (executing.IsFaulted)
        {
            _ = executing.Exception;
            return WorkerFailure.WorkerFailed;
        }

        return executing.IsCanceled && !stopToken.IsCancellationRequested && !applicationStopping.IsCancellationRequested
            ? WorkerFailure.WorkerFailed : null;
    }

    [SupportedOSPlatform("windows")]
    private static string? GetForegroundOwnerSid(Func<string?>? expectedSid)
    {
        try
        {
            string sid = WindowsServiceTokenFactsReader.ReadPrimaryUserSid();
            return IsOwnerSid(sid) && (expectedSid is null || expectedSid() == sid) ? sid : null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidDataException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool IsOwnerSid(string? value) => value?.Split('-') switch
    {
        ["S", "1", "5", "21", var a, var b, var c, var rid] =>
            IsSidPart(a) && IsSidPart(b) && IsSidPart(c)
            && ParseSidPart(rid, out uint id) && id is not (501 or 503 or 504),
        ["S", "1", "12", "1", var a, var b, var c, var d] =>
            IsSidPart(a) && IsSidPart(b) && IsSidPart(c) && IsSidPart(d),
        _ => false,
    };

    private static bool IsSidPart(string value) => ParseSidPart(value, out _);

    private static bool ParseSidPart(string value, out uint id) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id);

    internal static WorkerFailure MapStorageFailure(WorkerStorageFailure failure) => failure switch
    {
        WorkerStorageFailure.InvalidDirectory => WorkerFailure.InvalidDirectory,
        WorkerStorageFailure.WorkingDirectory => WorkerFailure.WorkingDirectory,
        WorkerStorageFailure.DirectoryUnavailable => WorkerFailure.DirectoryUnavailable,
        WorkerStorageFailure.LeaseBusy => WorkerFailure.LeaseBusy,
        WorkerStorageFailure.LeaseUnavailable => WorkerFailure.LeaseUnavailable,
        WorkerStorageFailure.UnsafeAcl => WorkerFailure.DataAclUnsafe,
        WorkerStorageFailure.AccessDenied => WorkerFailure.DataAccessDenied,
        WorkerStorageFailure.SchemaIncompatible => WorkerFailure.SchemaIncompatible,
        WorkerStorageFailure.RecoveryRequired => WorkerFailure.StorageRecoveryRequired,
        _ => WorkerFailure.WorkerFailed,
    };

    internal static int ServiceExitCode(WorkerFailure? failure) => failure switch
    {
        null => 0,
        WorkerFailure.OwnerMismatch or WorkerFailure.DataAclUnsafe or WorkerFailure.DataAccessDenied => 5,
        WorkerFailure.SchemaIncompatible or WorkerFailure.MigrationFailed => 13,
        WorkerFailure.IdentityUnsupported or WorkerFailure.LogonUnsupported or WorkerFailure.AccountUnsupported
            or WorkerFailure.PrivilegeUnsupported or WorkerFailure.InvalidDirectory or WorkerFailure.WorkingDirectory => 50,
        WorkerFailure.DirectoryUnavailable or WorkerFailure.LeaseUnavailable => 110,
        WorkerFailure.LeaseBusy => 170,
        WorkerFailure.ValidationCancelled => 1223,
        WorkerFailure.IdentityUnavailable or WorkerFailure.StorageRecoveryRequired => 1237,
        WorkerFailure.ValidationTimeout => 1460,
        _ => 1359,
    };

    internal static (int ExitCode, string Code, string Message) DescribeFailure(WorkerFailure failure) => failure switch
    {
        WorkerFailure.IdentityUnsupported => (4, "HOST_IDENTITY_UNSUPPORTED", "Run under the Windows owner account."),
        WorkerFailure.OwnerMismatch => (4, "HOST_OWNER_MISMATCH", "The service is not running as the enrolled owner."),
        WorkerFailure.LogonUnsupported => (4, "HOST_LOGON_UNSUPPORTED", "The Windows service logon could not be verified."),
        WorkerFailure.AccountUnsupported => (4, "HOST_ACCOUNT_UNSUPPORTED", "The installed service requires a supported standard local account."),
        WorkerFailure.PrivilegeUnsupported => (4, "HOST_PRIVILEGE_UNSUPPORTED", "The service account holds unsupported privileges."),
        WorkerFailure.IdentityUnavailable => (4, "HOST_IDENTITY_UNAVAILABLE", "Windows account information is temporarily unavailable."),
        WorkerFailure.DataAclUnsafe => (3, "DATA_ACL_UNSAFE", "The installed data directory or a worker file has unsafe permissions."),
        WorkerFailure.DataAccessDenied => (3, "DATA_ACCESS_DENIED", "The enrolled owner cannot use the guarded data directory or files."),
        WorkerFailure.SchemaIncompatible => (7, "INSTALL_SCHEMA_INCOMPATIBLE", "Could not verify the existing index schema or sidecars."),
        WorkerFailure.StorageRecoveryRequired => (7, "INSTALL_STORAGE_RECOVERY_REQUIRED", "Could not complete recovery of the existing index."),
        WorkerFailure.ValidationCancelled => (8, "INSTALL_VALIDATION_CANCELLED", "Installation validation was cancelled."),
        WorkerFailure.ValidationTimeout => (9, "INSTALL_VALIDATION_TIMEOUT", "Installation validation timed out."),
        WorkerFailure.InvalidDirectory => (3, "DATA_DIRECTORY_INVALID", "Supply an absolute local data directory below LocalAppData."),
        WorkerFailure.WorkingDirectory => (3, "DATA_DIRECTORY_WORKING_DIRECTORY", "Launch from a directory that does not contain the data directory."),
        WorkerFailure.DirectoryUnavailable => (3, "DATA_DIRECTORY_UNAVAILABLE", "Could not open guarded database storage."),
        WorkerFailure.LeaseBusy => (5, "HOST_LEASE_BUSY", "The database ownership file is in use."),
        WorkerFailure.LeaseUnavailable => (6, "HOST_LEASE_UNAVAILABLE", "Could not secure the database ownership file."),
        WorkerFailure.MigrationFailed => (7, "MIGRATION_FAILED", "Could not verify or migrate the database."),
        WorkerFailure.StopTimeout => (9, "HOST_STOP_TIMEOUT", "The worker did not stop in time."),
        _ => (8, "HOST_WORKER_FAILED", "The worker could not start, finish, or release its resources."),
    };
}
