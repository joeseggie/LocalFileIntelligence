using System.Diagnostics;
using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Identity;
using LocalFileIntelligence.Storage;

namespace LocalFileIntelligence.WindowsService;

internal sealed record InstalledWorkerOptions(string DataDirectory, string OwnerSid, Guid? ValidationAttempt)
{
    [SupportedOSPlatform("windows")]
    internal static InstalledWorkerOptions? Parse(IReadOnlyList<string> args)
    {
        if (args is not ["--service", "--data-directory", var data, "--owner-sid", var sid, ..]
            || !Path.IsPathFullyQualified(data) || !ServiceIdentityValidator.IsCanonicalAccountSid(sid))
        {
            return null;
        }

        return args switch
        {
            { Count: 5 } => new(data, sid, null),
            [_, _, _, _, _, "--validate-installation", var id]
                when Guid.TryParseExact(id, "D", out Guid attempt) && attempt != Guid.Empty && attempt.ToString("D") == id =>
                new(data, sid, attempt),
            _ => null,
        };
    }
}

internal sealed record InstalledWorkerHooks(
    Func<bool>? IsServiceContext = null,
    IServiceTokenFactsReader? IdentityReader = null,
    string? StorageFixtureSid = null,
    Action<int>? SetServiceExitCode = null,
    Func<IndexRoot, CancellationToken, RootEnumerationFailure?>? ProbeRoot = null,
    TimeSpan? ValidationBudget = null,
    TimeSpan? RootBudget = null,
    TimeSpan? ResultHold = null);

internal enum RootPreflightFinding
{
    Accessible,
    Skipped,
    Denied,
    Unavailable,
    Replaced,
    Unsafe,
    TimedOut,
    Overlap,
}

internal sealed class RootPreflightReport
{
    private readonly int[] _counts = new int[Enum.GetValues<RootPreflightFinding>().Length];

    internal int this[RootPreflightFinding finding] => _counts[(int)finding];
    internal long FirstRootId { get; private set; }
    internal string? FirstCode { get; private set; }

    internal void Record(long rootId, RootPreflightFinding finding)
    {
        _counts[(int)finding]++;
        FirstCode ??= finding switch
        {
            RootPreflightFinding.Denied => "INSTALL_ROOT_ACCESS_DENIED",
            RootPreflightFinding.Unavailable => "INSTALL_ROOT_UNAVAILABLE",
            RootPreflightFinding.Replaced => "INSTALL_ROOT_REPLACED",
            RootPreflightFinding.Unsafe => "INSTALL_ROOT_UNSAFE",
            RootPreflightFinding.TimedOut => "INSTALL_ROOT_TIMEOUT",
            RootPreflightFinding.Overlap => "INSTALL_ROOT_STORAGE_OVERLAP",
            _ => null,
        };

        if (FirstRootId == 0 && FirstCode is not null)
        {
            FirstRootId = rootId;
        }
    }
}

internal readonly record struct InstallationResult(WorkerFailure? Failure, RootPreflightReport Roots)
{
    internal string Code => Failure is { } failure ? WorkerCommand.DescribeFailure(failure).Code
        : Roots.FirstCode is null ? "INSTALL_VALIDATION_PASSED" : "INSTALL_VALIDATION_PASSED_WITH_WARNINGS";
}

[SupportedOSPlatform("windows")]
internal static class InstallationPreflight
{
    internal static async Task<InstallationResult> RunAsync(string directory,
        Func<CancellationToken, Task<InstalledStorageOwner>> verifyOwner, InstalledWorkerHooks? hooks,
        CancellationToken stoppingToken)
    {
        RootPreflightReport report = new();
        TimeSpan budget = hooks?.ValidationBudget ?? TimeSpan.FromSeconds(30);
        long start = Stopwatch.GetTimestamp();
        using CancellationTokenSource deadline = new(budget);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stoppingToken);
        WorkerFailure? failure = null;
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            InstalledStorageOwner owner = await verifyOwner(stop.Token).ConfigureAwait(false);
            using (WorkerStorageOwner storage = await SqliteConnectionFactory.OpenInstallationStorageAsync(directory, owner, stop.Token)
                .ConfigureAwait(false))
            {
                IReadOnlyList<IndexRoot> roots = await storage.Factory.ReadInstallationRootsAsync(stop.Token).ConfigureAwait(false);
                foreach (IndexRoot root in roots)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    report.Record(root.Id, CheckRoot(storage, root, hooks, stop.Token));
                }
            }
        }
        catch (ServiceIdentityException error)
        {
            failure = error.Failure;
        }
        catch (WorkerStorageOpenException error)
        {
            failure = WorkerCommand.MapStorageFailure(error.Failure);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The controlling token determines the terminal reason below.
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            failure = WorkerFailure.WorkerFailed;
        }

        return new(stoppingToken.IsCancellationRequested ? WorkerFailure.ValidationCancelled
            : deadline.IsCancellationRequested || Stopwatch.GetElapsedTime(start) >= budget
                ? WorkerFailure.ValidationTimeout : failure, report);
    }

    private static RootPreflightFinding CheckRoot(
        WorkerStorageOwner storage, IndexRoot root, InstalledWorkerHooks? hooks, CancellationToken stoppingToken)
    {
        if (!root.Enabled || root.Status == IndexRootStatus.Paused)
        {
            return RootPreflightFinding.Skipped;
        }

        TimeSpan budget = hooks?.RootBudget ?? TimeSpan.FromSeconds(5);
        long start = Stopwatch.GetTimestamp();
        using CancellationTokenSource deadline = new(budget);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stoppingToken);
        try
        {
            if (storage.Overlaps(root))
            {
                return RootPreflightFinding.Overlap;
            }

            stop.Token.ThrowIfCancellationRequested();
            RootEnumerationFailure? reason = (hooks?.ProbeRoot ?? WindowsRootDirectoryVerifier.ProbeRegisteredAccess)(root, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(start) >= budget)
            {
                return RootPreflightFinding.TimedOut;
            }

            return reason switch
            {
                null => RootPreflightFinding.Accessible,
                RootEnumerationFailure.RootAccessDenied => RootPreflightFinding.Denied,
                RootEnumerationFailure.RootMissing or RootEnumerationFailure.VolumeUnavailable => RootPreflightFinding.Unavailable,
                RootEnumerationFailure.RootReplaced => RootPreflightFinding.Replaced,
                _ => RootPreflightFinding.Unsafe,
            };
        }
        catch (FormatException)
        {
            return RootPreflightFinding.Unsafe;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            return RootPreflightFinding.TimedOut;
        }
    }
}
