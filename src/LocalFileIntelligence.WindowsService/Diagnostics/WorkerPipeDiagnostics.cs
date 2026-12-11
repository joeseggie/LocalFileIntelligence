using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.WindowsService.Diagnostics;

internal sealed class WorkerPipeDiagnostics(WorkerDiagnostics diagnostics, TimeProvider clock, TimeSpan repeat)
{
    private readonly Dictionary<(PipeEvent Event, PipeReason Reason, IpcEndpoint? Endpoint), (long Timestamp, int Suppressed)> _notices = [];

    internal void Observe(PipeObservation observation)
    {
        var key = (observation.Event, observation.Reason, observation.Endpoint);
        int suppressed;
        lock (_notices)
        {
            long now = clock.GetTimestamp();
            bool seen = _notices.TryGetValue(key, out var notice);
            if (seen && !observation.Transition && clock.GetElapsedTime(notice.Timestamp, now) < repeat)
            {
                _notices[key] = (notice.Timestamp, notice.Suppressed < int.MaxValue ? notice.Suppressed + 1 : int.MaxValue);
                return;
            }

            suppressed = notice.Suppressed;
            _notices[key] = (now, 0);
        }

        diagnostics.Write(new(DiagnosticCode.Ipc, SuppressedCount: suppressed, Pipe: observation,
            Failure: observation.NativeError is { } native ? new(FailureCategory.Win32, NativeError: native) : null));
    }
}
