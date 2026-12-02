using System.Diagnostics;
using System.Runtime.Versioning;
using static LocalFileIntelligence.ServiceAdmin.ServiceControl;

namespace LocalFileIntelligence.ServiceAdmin;

[SupportedOSPlatform("windows")]
internal static class Operator
{
    private static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(55);
    private static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan StartBudget = TimeSpan.FromSeconds(30);
    internal static async Task<int> RunAsync(string operation, Target target, TimeSpan startupBudget, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        switch (operation)
        {
            case "check-account":
                return LocalOwner.NeedsRight(target.User, target.Sid, target.Data) ? InstallPolicy.RightRequired : 0;
            case "grant-right":
                if (LocalOwner.Grant(target.User, target.Sid, target.Data, target.Attempt))
                {
                    Console.WriteLine($"INSTALL_SERVICE_LOGON_RIGHT_ADDED attempt={target.Attempt:D}");
                }

                return 0;
            case "report-right":
                LocalOwner.ReportGrant(target.Sid);
                return 0;
            case "forget-revoked-right":
                LocalOwner.ForgetRemovedGrant(target.Sid, target.Attempt);
                return 0;
        }

        using ServiceControl scm = new();
        switch (operation)
        {
            case "check-absent":
                scm.RequireAbsent(InstallPolicy.WorkerName);
                scm.RequireAbsent(target.ProbeName);
                ProbeTrace.RequireAbsent(target.Attempt);
                return 0;
            case "probe":
                scm.RequireAbsent(InstallPolicy.WorkerName);
                using (ServiceHandle probe = scm.Open(target.ProbeName)!)
                {
                    RequireNewRegistration(probe, target.ProbeImage, target.Account);
                    Prepare(probe, target.ProbeImage, target.Account);
                    ProbeResult result = await ProbeAsync(scm, probe, target, cancellation);
                    Console.WriteLine(FormattableString.Invariant(
                        $"{result.Code} attempt={target.Attempt:D} first_finding={result.Finding} root_id={result.RootId} accessible={result.Counts[0]} denied={result.Counts[1]} unavailable={result.Counts[2]} replaced={result.Counts[3]} unsafe={result.Counts[4]} timed_out={result.Counts[5]} overlap={result.Counts[6]} skipped={result.Counts[7]}"));
                    return result.HasWarnings ? InstallPolicy.Warnings : 0;
                }
            case "cleanup-probe":
                bool probeRemoved = await UnregisterAsync(scm, target.ProbeName, target.ProbeImage, target.Account, target.Attempt);
                Console.WriteLine($"{(probeRemoved ? "INSTALL_PROBE_REMOVED" : "INSTALL_PROBE_ABSENT")} attempt={target.Attempt:D}");
                return 0;
            case "first-start":
                await FirstStartAsync(scm, target, startupBudget, cancellation);
                return 0;
            case "start":
                using (ServiceHandle service = scm.Open(InstallPolicy.WorkerName)!)
                {
                    if (VerifyIdentity(service, target.WorkerImage, target.Account) != Automatic)
                    {
                        throw new InstallException("INSTALL_SERVICE_NOT_ACTIVATED");
                    }

                    RequireMinimumPrivileges(service);
                    RequireNotDelayed(service);
                    RequireRecovery(service, enabled: true);
                    if (Status(service).State != Running)
                    {
                        RequireState(service, Stopped);
                        cancellation.ThrowIfCancellationRequested();
                        long start = Stopwatch.GetTimestamp();
                        Start(service);
                        _ = await WaitRunningAsync(service, start, StartBudget, cancellation);
                    }
                }

                Console.WriteLine("INSTALL_SCM_RUNNING_NOT_READINESS");
                return 0;
            case "stop":
                using (ServiceHandle service = scm.Open(InstallPolicy.WorkerName)!)
                {
                    _ = VerifyIdentity(service, target.WorkerImage, target.Account);
                    (ServiceStatus stopped, _) = await StopAsync(service, null);
                    if (stopped.ExitStatus != 0)
                    {
                        throw new InstallException("INSTALL_SCM_STOP_STATUS", stopped.ExitStatus);
                    }
                }

                Console.WriteLine("INSTALL_SCM_STOPPED");
                return 0;
            case "uninstall":
                bool removed = await UnregisterAsync(scm, InstallPolicy.WorkerName, target.WorkerImage, target.Account, null);
                Console.WriteLine(removed ? "INSTALL_REGISTRATION_REMOVED_DATA_RETAINED" : "INSTALL_REGISTRATION_ABSENT_DATA_UNCHANGED");
                return 0;
            default:
                throw new InstallException("INSTALL_ARGUMENT_INVALID");
        }
    }

    private static void RequireNewRegistration(ServiceHandle service, string image, string account)
    {
        if (VerifyIdentity(service, image, account) != Disabled)
        {
            throw new InstallException("INSTALL_SERVICE_NOT_DISABLED");
        }

        RequireState(service, Stopped);
    }

    private static void Prepare(ServiceHandle service, string image, string account)
    {
        RequireNotDelayed(service);
        RequireRecovery(service, enabled: false);
        SetMinimumPrivileges(service);
        SetStartType(service, Demand);
        if (VerifyIdentity(service, image, account) != Demand)
        {
            throw new InstallException("INSTALL_SCM_START_TYPE_MISMATCH");
        }
    }

    private static async Task<ProbeResult> ProbeAsync(ServiceControl scm, ServiceHandle service, Target target, CancellationToken cancellation)
    {
        Guid attempt = target.Attempt;
        ProbeTrace trace = new(attempt);
        ProcessInstance? process = null;
        bool stopStarted = false;
        bool stopped = false;
        bool failed = false;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            trace.RequireLive();
            long start = Stopwatch.GetTimestamp();
            long deadline = start + (long)(ProbeBudget.TotalSeconds * Stopwatch.Frequency);
            ProbeEvidence evidence = new(attempt, start, deadline);
            Start(service);
            while (evidence.Result is null)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start) >= ProbeBudget)
                {
                    throw new InstallException("INSTALL_PROBE_DEADLINE", 1460);
                }

                trace.RequireLive();
                ServiceStatus status = Status(service);
                if (status.State == Stopped)
                {
                    throw new InstallException("INSTALL_PROBE_STOPPED_WITHOUT_RESULT", status.ExitStatus);
                }

                if (status.State == Running)
                {
                    process ??= ProcessInstance.Capture(status.Pid);
                    if (status.Pid != process.Pid || process.HasExited(refreshCim: false))
                    {
                        throw new InstallException("INSTALL_PROBE_PROCESS_CHANGED");
                    }

                    if (Stopwatch.GetTimestamp() >= deadline)
                    {
                        throw new InstallException("INSTALL_PROBE_DEADLINE", 1460);
                    }

                    trace.Deliver(evidence, process.Pid);
                }

                if (evidence.Result is null)
                {
                    await Task.Delay(50, cancellation);
                }
            }

            cancellation.ThrowIfCancellationRequested();
            stopStarted = true;
            (ServiceStatus final, bool requested) = await StopAsync(service, process);
            stopped = true;
            trace.Finish();
            trace.Deliver(evidence, process!.Pid);
            Disable(service, target.ProbeImage, target.Account);
            await DeleteStoppedAsync(scm, service, target.ProbeName);
            return evidence.Complete(requested, exited: true, final.ExitStatus, cancellation.IsCancellationRequested);
        }
        catch (Exception error) when (Program.IsOperationalFailure(error))
        {
            failed = true;
            if (!stopped)
            {
                try
                {
                    Disable(service, target.ProbeImage, target.Account);
                    if (!stopStarted)
                    {
                        _ = await StopAsync(service, process);
                    }
                }
                catch (Exception cleanup) when (Program.IsOperationalFailure(cleanup))
                {
                    Program.WriteFailure(cleanup, attempt, cleanup: true);
                }
            }

            throw;
        }
        finally
        {
            process?.Dispose();
            try
            {
                trace.Dispose();
            }
            catch (Exception cleanup) when (failed && Program.IsOperationalFailure(cleanup))
            {
                Program.WriteFailure(cleanup, attempt, cleanup: true);
            }
        }
    }

    private static async Task FirstStartAsync(ServiceControl scm, Target target, TimeSpan budget, CancellationToken cancellation)
    {
        using ServiceHandle service = scm.Open(InstallPolicy.WorkerName)!;
        RequireNewRegistration(service, target.WorkerImage, target.Account);
        bool startAttempted = false;
        bool recoveryTouched = false;
        ProcessInstance? process = null;
        try
        {
            if (Console.IsInputRedirected)
            {
                throw new InstallException("INSTALL_INTERACTIVE_CONFIRMATION_REQUIRED");
            }

            Prepare(service, target.WorkerImage, target.Account);
            cancellation.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
            startAttempted = true;
            Start(service);
            ServiceStatus running = await WaitRunningAsync(service, start, budget, cancellation);
            process = ProcessInstance.Capture(running.Pid);
            DiscardPendingInput();
            Console.WriteLine(FormattableString.Invariant(
                $"INSTALL_WAIT_OWNER_STARTUP_PASS attempt={target.Attempt:D} pid={process.Pid} not_before_utc={startedUtc:O}"));
            Console.WriteLine("Press Y only after the owner confirms a fresh WORKER_STARTUP_PASS, or N to stop.");
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start) >= budget)
                {
                    throw new InstallException("INSTALL_STARTUP_OBSERVATION_TIMEOUT", 1460);
                }

                RequireSameRunningProcess(service, process, refreshCim: false);
                if (Console.KeyAvailable)
                {
                    ConsoleKey key = Console.ReadKey(intercept: true).Key;
                    if (key == ConsoleKey.N || key == ConsoleKey.Escape)
                    {
                        throw new InstallException("INSTALL_STARTUP_NOT_CONFIRMED", 1223);
                    }

                    if (key == ConsoleKey.Y)
                    {
                        break;
                    }
                }

                await Task.Delay(100, cancellation);
            }

            RequireSameRunningProcess(service, process);
            cancellation.ThrowIfCancellationRequested();
            recoveryTouched = true;
            SetRecovery(service);
            RequireSameRunningProcess(service, process, refreshCim: false);
            cancellation.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(start) >= budget)
            {
                throw new InstallException("INSTALL_STARTUP_OBSERVATION_TIMEOUT", 1460);
            }

            SetStartType(service, Automatic);
            if (VerifyIdentity(service, target.WorkerImage, target.Account) != Automatic)
            {
                throw new InstallException("INSTALL_SCM_START_TYPE_MISMATCH");
            }

            RequireNotDelayed(service);
            RequireSameRunningProcess(service, process);
            Console.WriteLine($"INSTALL_AUTOMATIC_ENABLED attempt={target.Attempt:D}");
        }
        catch (Exception error) when (Program.IsOperationalFailure(error))
        {
            try
            {
                Disable(service, target.WorkerImage, target.Account);
                (ServiceStatus stopped, _) = await StopAsync(service, process);
                if (!startAttempted || InstallPolicy.IsDeterministicFailure(stopped.ExitStatus))
                {
                    await DeleteStoppedAsync(scm, service, InstallPolicy.WorkerName);
                    Console.WriteLine($"INSTALL_PERSISTENT_REGISTRATION_ROLLED_BACK attempt={target.Attempt:D}");
                }
                else
                {
                    if (recoveryTouched)
                    {
                        ClearRecovery(service);
                    }

                    Console.Error.WriteLine($"INSTALL_PERSISTENT_DISABLED attempt={target.Attempt:D}");
                }
            }
            catch (Exception cleanup) when (Program.IsOperationalFailure(cleanup))
            {
                Program.WriteFailure(cleanup, target.Attempt, cleanup: true);
            }

            throw;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static void DiscardPendingInput()
    {
        for (int count = 0; Console.KeyAvailable; count++)
        {
            if (count == 64)
            {
                throw new InstallException("INSTALL_CONFIRMATION_INPUT_UNVERIFIED");
            }

            _ = Console.ReadKey(intercept: true);
        }
    }

    private static void RequireSameRunningProcess(ServiceHandle service, ProcessInstance process, bool refreshCim = true)
    {
        ServiceStatus status = Status(service);
        if (status.State != Running || status.Pid != process.Pid || process.HasExited(refreshCim))
        {
            throw new InstallException("INSTALL_WORKER_STARTUP_FAILED", status.ExitStatus);
        }
    }

    private static async Task<ServiceStatus> WaitRunningAsync(ServiceHandle service, long start, TimeSpan budget, CancellationToken cancellation)
    {
        while (Stopwatch.GetElapsedTime(start) < budget)
        {
            cancellation.ThrowIfCancellationRequested();
            ServiceStatus status = Status(service);
            if (status.State == Running && status.Pid != 0)
            {
                return status;
            }

            if (status.State is not (StartPending or Running))
            {
                throw new InstallException("INSTALL_SCM_START_FAILED", status.ExitStatus);
            }

            await Task.Delay(100, cancellation);
        }

        throw new InstallException("INSTALL_SCM_START_TIMEOUT", 1460);
    }

    private static async Task<(ServiceStatus Status, bool Requested)> StopAsync(ServiceHandle service, ProcessInstance? known)
    {
        long start = Stopwatch.GetTimestamp();
        bool requested = false;
        ProcessInstance? instance = known;
        try
        {
            while (Stopwatch.GetElapsedTime(start) < StopBudget)
            {
                ServiceStatus status = Status(service);
                if (status.State == Stopped)
                {
                    bool exited = instance?.HasExited() ?? !ProcessInstance.AnyWorkerProcess();
                    if (exited && Stopwatch.GetElapsedTime(start) < StopBudget)
                    {
                        return (status, requested);
                    }
                }

                if (status.State is not (Stopped or StopPending or StartPending))
                {
                    instance ??= ProcessInstance.Capture(status.Pid);
                    if (status.Pid != instance.Pid || instance.HasExited(refreshCim: false))
                    {
                        throw new InstallException("INSTALL_SERVICE_PROCESS_CHANGED");
                    }

                    if (!requested && Stopwatch.GetElapsedTime(start) < StopBudget)
                    {
                        requested = RequestStop(service);
                    }
                }

                await Task.Delay(100);
            }

            throw new InstallException("INSTALL_STOP_OR_EXIT_UNCONFIRMED", 1460);
        }
        finally
        {
            if (known is null)
            {
                instance?.Dispose();
            }
        }
    }

    private static void Disable(ServiceHandle service, string image, string account)
    {
        _ = VerifyIdentity(service, image, account);
        SetStartType(service, Disabled);
        if (VerifyIdentity(service, image, account) != Disabled)
        {
            throw new InstallException("INSTALL_SCM_DISABLE_UNCONFIRMED");
        }
    }

    private static async Task<bool> UnregisterAsync(ServiceControl scm, string name, string image, string account, Guid? staleTrace)
    {
        using (ServiceHandle? service = scm.Open(name, allowMissing: true))
        {
            if (service is null)
            {
                if (staleTrace is not null)
                {
                    ProbeTrace.RequireAbsent(staleTrace.Value);
                }

                return false;
            }

            Disable(service, image, account);
            _ = await StopAsync(service, null);
            if (staleTrace is { } attempt)
            {
                ProbeTrace.ClearStale(attempt);
            }

            await DeleteStoppedAsync(scm, service, name);
        }

        return true;
    }

    private static async Task DeleteStoppedAsync(ServiceControl scm, ServiceHandle service, string name)
    {
        RequireState(service, Stopped);
        MarkForDeletion(service);
        service.Dispose();
        await ConfirmDeletedAsync(scm, name);
    }

    private static async Task ConfirmDeletedAsync(ServiceControl scm, string name)
    {
        long start = Stopwatch.GetTimestamp();
        int status;
        while ((status = scm.Lookup(name)) == MarkedForDeletion && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(100);
        }

        if (status != Missing)
        {
            throw new InstallException("INSTALL_SCM_DELETE_UNCONFIRMED", status);
        }
    }

    private static void RequireState(ServiceHandle service, uint expected)
    {
        if (Status(service).State != expected)
        {
            throw new InstallException("INSTALL_SCM_UNEXPECTED_STATE");
        }
    }
}
