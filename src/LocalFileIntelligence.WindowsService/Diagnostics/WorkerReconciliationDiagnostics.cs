using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;

namespace LocalFileIntelligence.WindowsService.Diagnostics;

internal sealed class WorkerReconciliationDiagnostics(WorkerDiagnostics diagnostics, TimeProvider clock)
{
    private static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(5);
    private readonly long _origin = clock.GetTimestamp();
    private readonly Dictionary<long, RootNotices> _roots = [];

    internal void Observe(RootReconciliationObservation observation)
    {
        if (observation.Event is not (RootReconciliationEvent.Result or RootReconciliationEvent.ProbeFailed
            or RootReconciliationEvent.Uncommitted or RootReconciliationEvent.OutcomeUnrecorded)
            || (observation.Event == RootReconciliationEvent.Result && observation.Outcome is null))
        {
            return;
        }

        TimeSpan now = clock.GetElapsedTime(_origin);
        if (!_roots.TryGetValue(observation.RootId, out RootNotices? root))
        {
            if (_roots.Count == IndexingConfiguration.MaximumSelectedFolders)
            {
                _roots.Remove(_roots.MinBy(static pair => pair.Value.LastObserved).Key);
            }

            _roots.Add(observation.RootId, root = new());
        }

        root.LastObserved = now;
        var key = (observation.Event, observation.Outcome, observation.Issue);
        if (observation.Event == RootReconciliationEvent.Result && observation.Outcome?.Disposition is
            RootMarkerDisposition.Completed or RootMarkerDisposition.CoverageOnly or RootMarkerDisposition.Superseded
            or RootMarkerDisposition.Stopped)
        {
            var routine = (observation.PolicyRevision, observation.Outcome, observation.HashCoverageComplete);
            if (root.Routine == routine)
            {
                return;
            }

            root.Routine = routine;
        }
        else
        {
            root.Routine = null;
            if (root.Failures.TryGetValue(key, out TimeSpan due) && now < due)
            {
                return;
            }

            root.Failures[key] = now + RepeatInterval;
        }

        diagnostics.Write(WorkerDiagnosticEvent.FromReconciliation(observation));
    }

    private sealed class RootNotices
    {
        internal TimeSpan LastObserved { get; set; }
        internal (long Policy, RootMarkerOutcome? Outcome, bool? HashCoverage)? Routine { get; set; }
        internal Dictionary<(RootReconciliationEvent Event, RootMarkerOutcome? Outcome, RootReconciliationIssue? Issue), TimeSpan> Failures { get; } = [];
    }
}
