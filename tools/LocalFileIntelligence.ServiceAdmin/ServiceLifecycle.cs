namespace LocalFileIntelligence.ServiceAdmin;

internal static class ServiceLifecycle
{
    internal const uint Stopped = 1;
    internal const uint StartPending = 2;
    internal const uint StopPending = 3;
    internal const uint Running = 4;

    internal static async Task<ProbeResult> RunProbeAsync<TTrace>(
        Func<TTrace> openTrace, Func<TTrace, ProbeEvidence> prepare, Action start,
        Func<TTrace, ProbeEvidence, Task> observe, Action<TTrace, ProbeEvidence> finish,
        ServiceCleanup cleanup, CancellationToken cancellation) where TTrace : class, IDisposable
    {
        TTrace? trace = null;
        ProbePhase phase = ProbePhase.NotStarted;
        bool failed = false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            trace = openTrace();
            ProbeEvidence evidence = prepare(trace);
            cancellation.ThrowIfCancellationRequested();
            phase = ProbePhase.StartAttempted;
            start();
            await observe(trace, evidence);

            cancellation.ThrowIfCancellationRequested();
            phase = ProbePhase.StopAttempted;
            (int status, bool requested) = await cleanup.StopAndConfirmExitAsync();
            phase = ProbePhase.ExitConfirmed;
            finish(trace, evidence);
            cleanup.Disable();
            phase = ProbePhase.DeletionStarted;
            await cleanup.DeleteAsync();
            return evidence.Complete(requested, exited: true, status, cancellation.IsCancellationRequested);
        }
        catch (Exception error) when (InstallException.IsOperationalFailure(error))
        {
            failed = true;
            if (phase != ProbePhase.DeletionStarted)
            {
                try
                {
                    cleanup.Disable();
                    if (phase == ProbePhase.StartAttempted)
                    {
                        _ = await cleanup.StopAndConfirmExitAsync();
                        phase = ProbePhase.ExitConfirmed;
                    }

                    if (phase == ProbePhase.ExitConfirmed)
                    {
                        // Keep the disabled registration if trace closure cannot be verified.
                        CloseTrace();
                        await cleanup.DeleteAsync();
                    }
                }
                catch (Exception rollbackError) when (InstallException.IsOperationalFailure(rollbackError))
                {
                    cleanup.ReportFailure(rollbackError);
                }
            }

            throw;
        }
        finally
        {
            try
            {
                CloseTrace();
            }
            catch (Exception closeError) when (failed && InstallException.IsOperationalFailure(closeError))
            {
                cleanup.ReportFailure(closeError);
            }
        }

        void CloseTrace()
        {
            TTrace? owned = trace;
            trace = null;
            owned?.Dispose();
        }
    }

    internal static async Task RunFirstStartAsync(
        Action prepare, Action start, Func<Task> confirm, Action setRecovery, Func<Task> activate,
        Action clearRecovery, ServiceCleanup cleanup, Action<StartupRollback> reportRollback,
        CancellationToken cancellation)
    {
        bool startAttempted = false;
        bool recoveryTouched = false;
        try
        {
            prepare();
            cancellation.ThrowIfCancellationRequested();
            startAttempted = true;
            start();
            await confirm();
            cancellation.ThrowIfCancellationRequested();
            recoveryTouched = true;
            setRecovery();
            await activate();
        }
        catch (Exception error) when (InstallException.IsOperationalFailure(error))
        {
            try
            {
                cleanup.Disable();
                (int stoppedStatus, _) = await cleanup.StopAndConfirmExitAsync();
                StartupRollback rollback = DecideStartupRollback(startAttempted, stoppedStatus, recoveryTouched);
                if (rollback == StartupRollback.DeleteRegistration)
                {
                    await cleanup.DeleteAsync();
                }
                else if (rollback == StartupRollback.ClearRecovery)
                {
                    clearRecovery();
                }

                reportRollback(rollback);
            }
            catch (Exception rollbackError) when (InstallException.IsOperationalFailure(rollbackError))
            {
                cleanup.ReportFailure(rollbackError);
            }

            throw;
        }
    }

    private static StartupRollback DecideStartupRollback(bool startAttempted, int stoppedStatus, bool recoveryTouched) =>
        !startAttempted || stoppedStatus is 5 or 13 or 50
            ? StartupRollback.DeleteRegistration
            : recoveryTouched ? StartupRollback.ClearRecovery : StartupRollback.LeaveDisabled;

    internal static void RequireProbeActive(bool deadlineReached, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (deadlineReached)
        {
            throw ProbeDeadline();
        }
    }

    internal static InstallException ProbeDeadline() => new("INSTALL_PROBE_DEADLINE", 1460);

    private enum ProbePhase
    {
        NotStarted,
        StartAttempted,
        StopAttempted,
        ExitConfirmed,
        DeletionStarted,
    }
}

internal readonly record struct ServiceCleanup(
    Action Disable,
    Func<Task<(int ExitStatus, bool StopRequested)>> StopAndConfirmExitAsync,
    Func<Task> DeleteAsync,
    Action<Exception> ReportFailure);

internal enum StartupRollback
{
    DeleteRegistration,
    LeaveDisabled,
    ClearRecovery,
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
