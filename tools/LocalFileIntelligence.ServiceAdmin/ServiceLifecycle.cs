namespace LocalFileIntelligence.ServiceAdmin;

internal static class ServiceLifecycle
{
    internal const uint Stopped = 1;
    internal const uint StartPending = 2;
    internal const uint StopPending = 3;
    internal const uint Running = 4;

    internal static StartupRollback DecideStartupRollback(bool startAttempted, int stoppedStatus, bool recoveryTouched) =>
        !startAttempted || stoppedStatus is 5 or 13 or 50
            ? StartupRollback.DeleteRegistration
            : recoveryTouched ? StartupRollback.ClearRecovery : StartupRollback.LeaveDisabled;

    internal static ProbeRollback DecideProbeRollback(ProbeStopPhase stopPhase) => stopPhase switch
    {
        ProbeStopPhase.NotAttempted => ProbeRollback.DisableAndStop,
        ProbeStopPhase.Unverified => ProbeRollback.Disable,
        ProbeStopPhase.Confirmed => ProbeRollback.NoChange,
        _ => throw new ArgumentOutOfRangeException(nameof(stopPhase)),
    };

    internal static void RequireProbeActive(bool deadlineReached, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (deadlineReached)
        {
            throw ProbeDeadline();
        }
    }

    internal static InstallException ProbeDeadline() => new("INSTALL_PROBE_DEADLINE", 1460);
}

internal enum StartupRollback
{
    DeleteRegistration,
    LeaveDisabled,
    ClearRecovery,
}

internal enum ProbeStopPhase
{
    NotAttempted,
    Unverified,
    Confirmed,
}

internal enum ProbeRollback
{
    DisableAndStop,
    Disable,
    NoChange,
}

internal enum StopAction
{
    Wait,
    RequestStop,
    Confirmed,
}

internal readonly record struct StopObservation(uint ScmState, uint ScmPid, uint? TrackedPid, bool Exited)
{
    internal StopAction Decide(bool stopRequested, bool deadlineReached)
    {
        if (deadlineReached)
        {
            throw Deadline();
        }

        if (ScmState == ServiceLifecycle.Stopped)
        {
            return Exited ? StopAction.Confirmed : StopAction.Wait;
        }

        if (ScmState is ServiceLifecycle.StartPending or ServiceLifecycle.StopPending)
        {
            return StopAction.Wait;
        }

        if (ScmPid == 0 || ScmPid != TrackedPid || Exited)
        {
            throw new InstallException("INSTALL_SERVICE_PROCESS_CHANGED");
        }

        return stopRequested ? StopAction.Wait : StopAction.RequestStop;
    }

    internal InstallException Deadline() => new(
        ScmState == ServiceLifecycle.Stopped && TrackedPid is null && !Exited
            ? "INSTALL_OWNER_WORKER_EXIT_UNVERIFIED"
            : "INSTALL_STOP_OR_EXIT_UNCONFIRMED",
        1460);
}
