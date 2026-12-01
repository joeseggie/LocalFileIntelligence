using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Storage;
using LocalFileIntelligence.WindowsService.Diagnostics;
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
}

internal sealed record WorkerRunHooks(
    Func<SqliteConnectionFactory, CancellationToken, Task>? BeforeMigration = null,
    Func<IEnrolledTreeReader, IEnrolledTreeReader>? DecorateReader = null,
    TimeSpan? ShutdownTimeout = null,
    TimeSpan? DrainTimeout = null,
    Func<string?>? GetUserSid = null,
    Func<string, CancellationToken, Task<WorkerStorageOwner>>? OpenStorage = null,
    Action<IServiceHealthQueries>? CaptureHealthQueries = null,
    Func<CancellationToken, ValueTask>? HealthReadCheckpoint = null,
    TimeProvider? HealthClock = null,
    TimeSpan? HealthReadBudget = null,
    WorkerDiagnosticHooks? Diagnostics = null);

internal static class WorkerCommand
{
    internal static async Task<int> RunAsync(
        bool serviceMode, string dataDirectory, TextWriter output, TextWriter error, CancellationToken stopToken,
        WorkerRunHooks? hooks = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            await error.WriteLineAsync("HOST_PLATFORM_UNSUPPORTED: The worker requires Windows.");
            return 2;
        }

        if (serviceMode != WindowsServiceHelpers.IsWindowsService())
        {
            await error.WriteLineAsync("HOST_MODE_INVALID: Use --service only under SCM and --foreground outside SCM.");
            return 2;
        }

        WorkerDiagnosticFallback fallback = new(Guid.NewGuid(), serviceMode, error);
        hooks?.Diagnostics?.CaptureFallback?.Invoke(fallback);
        WorkerHealthQueries health = new(hooks?.HealthClock ?? TimeProvider.System, hooks?.HealthReadBudget ?? TimeSpan.FromSeconds(3));
        hooks?.CaptureHealthQueries?.Invoke(health);
        string? userSid = (hooks?.GetUserSid ?? GetCurrentUserSid)();
        if (!IsOwnerSid(userSid))
        {
            health.BeginStopping(WorkerFailure.IdentityUnsupported);
            health.MarkStopped();
            fallback.WriteUnrecordedFailure(WorkerFailure.IdentityUnsupported);
            return fallback.ReportExit(WorkerFailure.IdentityUnsupported);
        }

        WorkerFailure? failure = await RunHostAsync(serviceMode, dataDirectory, output, stopToken, health, fallback, hooks);
        return failure is { } known ? fallback.ReportExit(known) : 0;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<WorkerFailure?> RunHostAsync(
        bool serviceMode, string dataDirectory, TextWriter output, CancellationToken stopToken, WorkerHealthQueries health,
        WorkerDiagnosticFallback fallback, WorkerRunHooks? hooks)
    {
        IHost host;
        IHostApplicationLifetime lifetime;
        IndexingWorker? worker = null;
        try
        {
            HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new()
            {
                ContentRootPath = AppContext.BaseDirectory,
                ApplicationName = typeof(WorkerCommand).Assembly.GetName().Name,
            });
            if (serviceMode)
            {
                builder.Services.AddWindowsService();
            }

            builder.Logging.ClearProviders();
            builder.Services.Configure<ConsoleLifetimeOptions>(options => options.SuppressStatusMessages = true);
            builder.Services.Configure<HostOptions>(
                options => options.ShutdownTimeout = hooks?.ShutdownTimeout ?? TimeSpan.FromSeconds(30));
            builder.Services.AddSingleton<IServiceHealthQueries>(health);
            builder.Services.AddHostedService<IndexingWorker>(services =>
                worker = new(dataDirectory, output, services.GetRequiredService<IHostApplicationLifetime>(), health, fallback, hooks));
            host = builder.Build();
            lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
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
    private static string? GetCurrentUserSid()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException)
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

    internal static (int ExitCode, string Code, string Message) DescribeFailure(WorkerFailure failure) => failure switch
    {
        WorkerFailure.IdentityUnsupported => (4, "HOST_IDENTITY_UNSUPPORTED", "Run under the Windows owner account."),
        WorkerFailure.OwnerMismatch => (4, "HOST_OWNER_MISMATCH", "The service is not running as the enrolled owner."),
        WorkerFailure.LogonUnsupported => (4, "HOST_LOGON_UNSUPPORTED", "The Windows service logon could not be verified."),
        WorkerFailure.AccountUnsupported => (4, "HOST_ACCOUNT_UNSUPPORTED", "The installed service requires a supported standard local account."),
        WorkerFailure.PrivilegeUnsupported => (4, "HOST_PRIVILEGE_UNSUPPORTED", "The service account holds unsupported privileges."),
        WorkerFailure.IdentityUnavailable => (4, "HOST_IDENTITY_UNAVAILABLE", "Windows account information is temporarily unavailable."),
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
