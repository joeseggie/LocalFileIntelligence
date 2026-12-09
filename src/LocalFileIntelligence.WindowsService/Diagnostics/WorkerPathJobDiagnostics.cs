using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;

namespace LocalFileIntelligence.WindowsService.Diagnostics;

internal sealed class WorkerPathJobDiagnostics(WorkerDiagnostics diagnostics, TimeProvider clock)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private readonly long _origin = clock.GetTimestamp();
    private readonly Dictionary<long, RootNotices> _roots = [];
    private readonly Dictionary<PathJobOutcome, Notice> _global = [];

    internal void Observe(PathJobObservation observation)
    {
        if (!Enum.IsDefined(observation.Outcome))
        {
            diagnostics.Write(WorkerDiagnosticEvent.FromPathJob(observation));
            return;
        }

        TimeSpan now = clock.GetElapsedTime(_origin);
        Dictionary<PathJobOutcome, Notice> notices =
            observation.RootId is { } rootId && observation.Outcome != PathJobOutcome.StorageUnavailable
                ? GetRootNotices(rootId, now) : _global;
        if (notices.TryGetValue(observation.Outcome, out Notice notice) && now < notice.Due)
        {
            if (notice.Suppressed < int.MaxValue)
            {
                notices[observation.Outcome] = notice with { Suppressed = notice.Suppressed + 1 };
            }

            return;
        }

        notices[observation.Outcome] = new(now + Interval, 0);
        diagnostics.Write(WorkerDiagnosticEvent.FromPathJob(observation, notice.Suppressed));
    }

    private Dictionary<PathJobOutcome, Notice> GetRootNotices(long rootId, TimeSpan now)
    {
        if (!_roots.TryGetValue(rootId, out RootNotices? root))
        {
            if (_roots.Count == IndexingConfiguration.MaximumSelectedFolders)
            {
                _roots.Remove(_roots.MinBy(static pair => pair.Value.LastObserved).Key);
            }

            _roots.Add(rootId, root = new());
        }

        root.LastObserved = now;
        return root.Notices;
    }

    private readonly record struct Notice(TimeSpan Due, int Suppressed);

    private sealed class RootNotices
    {
        internal TimeSpan LastObserved { get; set; }
        internal Dictionary<PathJobOutcome, Notice> Notices { get; } = [];
    }
}
