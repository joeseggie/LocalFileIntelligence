using System.Diagnostics.Tracing;

namespace LocalFileIntelligence.WindowsService.Diagnostics;

internal enum DiagnosticLossReason
{
    SlotBusy,
    SlotUnsafe,
    Io,
    Close,
    Budget,
    InvalidEvent,
    OversizedRecord,
    SequenceExhausted,
}

internal sealed class WorkerDiagnosticFallback(Guid workerId, bool serviceMode, TextWriter error)
{
    internal const string ProviderName = "LocalFileIntelligence-WorkerDiagnostics";

    private readonly object _gate = new();
    private bool _timedOut;

    internal Guid WorkerId { get; } = workerId;

    internal void WriteLoss(DiagnosticLossReason reason, long lostRecords, bool recovered = false)
    {
        string name = reason switch
        {
            DiagnosticLossReason.SlotBusy => "slot_busy",
            DiagnosticLossReason.SlotUnsafe => "slot_unsafe",
            DiagnosticLossReason.Io => "io",
            DiagnosticLossReason.Close => "close",
            DiagnosticLossReason.Budget => "budget",
            DiagnosticLossReason.InvalidEvent => "invalid_event",
            DiagnosticLossReason.OversizedRecord => "oversized_record",
            DiagnosticLossReason.SequenceExhausted => "sequence_exhausted",
            _ => "invalid_event",
        };
        lock (_gate)
        {
            if (_timedOut)
            {
                return;
            }

            if (serviceMode)
            {
                if (recovered)
                {
                    LocalEvents.Instance.DiagnosticsWriteRecovered(WorkerId, "DIAGNOSTICS_WRITE_RECOVERED", name, lostRecords);
                }
                else
                {
                    LocalEvents.Instance.DiagnosticsWriteFailed(WorkerId, "DIAGNOSTICS_WRITE_FAILED", name, lostRecords);
                }
            }
            else
            {
                string code = recovered ? "DIAGNOSTICS_WRITE_RECOVERED" : "DIAGNOSTICS_WRITE_FAILED";
                WriteErrorLine(FormattableString.Invariant($"{code} worker_id={WorkerId:D} reason={name} lost_records={lostRecords}"));
            }
        }
    }

    internal void WriteUnrecordedFailure(WorkerFailure failure, DiagnosticFailure? detail = null)
    {
        if (!serviceMode)
        {
            return;
        }

        lock (_gate)
        {
            if (!_timedOut)
            {
                TraceHostFailure(failure, detail);
            }
        }
    }

    internal void WriteInstallationResult(Guid attempt, InstallationResult result)
    {
        RootPreflightReport roots = result.Roots;
        LocalEvents.Instance.InstallationResult(attempt, result.Code, roots.FirstCode ?? string.Empty, roots.FirstRootId,
            roots[RootPreflightFinding.Accessible], roots[RootPreflightFinding.Denied], roots[RootPreflightFinding.Unavailable],
            roots[RootPreflightFinding.Replaced], roots[RootPreflightFinding.Unsafe], roots[RootPreflightFinding.TimedOut],
            roots[RootPreflightFinding.Overlap], roots[RootPreflightFinding.Skipped]);
    }

    internal int ReportExit(WorkerFailure failure)
    {
        (int exitCode, string code, string message) = WorkerCommand.DescribeFailure(failure);
        lock (_gate)
        {
            if (failure == WorkerFailure.StopTimeout)
            {
                _timedOut = true;
                if (serviceMode)
                {
                    TraceHostFailure(failure, null);
                }
            }

            WriteErrorLine($"{code}: {message}");
        }

        return exitCode;
    }

    private void TraceHostFailure(WorkerFailure failure, DiagnosticFailure? detail) =>
        LocalEvents.Instance.HostFailure(WorkerId, WorkerCommand.DescribeFailure(failure).Code,
            detail?.CategoryName ?? string.Empty, detail?.HResult ?? 0, detail?.NativeError ?? 0, detail?.SqliteExtendedError ?? 0);

    private void WriteErrorLine(string line)
    {
        try
        {
            error.WriteLine(line);
        }
        catch (Exception failure) when (failure is IOException or ObjectDisposedException)
        {
            // Stderr is the last fallback; its loss cannot replace the worker result.
        }
    }

    [EventSource(Name = ProviderName)]
    private sealed class LocalEvents : EventSource
    {
        internal static readonly LocalEvents Instance = new();

        [Event(1, Level = EventLevel.Warning)]
        public void DiagnosticsWriteFailed(Guid workerId, string code, string reason, long lostRecords) =>
            WriteEvent(1, workerId, code, reason, lostRecords);

        [Event(2, Level = EventLevel.Informational)]
        public void DiagnosticsWriteRecovered(Guid workerId, string code, string reason, long lostRecords) =>
            WriteEvent(2, workerId, code, reason, lostRecords);

        [Event(3, Level = EventLevel.Error)]
        public void HostFailure(Guid workerId, string code, string category, int hresult, int nativeError, int sqliteExtendedError) =>
            WriteEvent(3, workerId, code, category, hresult, nativeError, sqliteExtendedError);

        [Event(4, Level = EventLevel.Informational)]
        public void InstallationResult(Guid attemptId, string code, string firstFinding, long rootId, int accessible, int denied,
            int unavailable, int replaced, int unsafeRoot, int timedOut, int overlap, int skipped) =>
            WriteEvent(4, attemptId, code, firstFinding, rootId, accessible, denied, unavailable, replaced, unsafeRoot, timedOut,
                overlap, skipped);
    }
}
