using System.Diagnostics;
using System.Runtime.Versioning;
using static LocalFileIntelligence.ServiceAdmin.ServiceControl;
using static LocalFileIntelligence.ServiceAdmin.ServiceLifecycle;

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
                    ProbeResult result = await ProbeAsync(scm, probe, target, cancellation);
                    Console.WriteLine(FormattableString.Invariant(
                        $"{result.Code} attempt={target.Attempt:D} first_finding={result.Finding} root_id={result.RootId} accessible={result.Counts[0]} denied={result.Counts[1]} unavailable={result.Counts[2]} replaced={result.Counts[3]} unsafe={result.Counts[4]} timed_out={result.Counts[5]} overlap={result.Counts[6]} skipped={result.Counts[7]}"));
                    return result.HasWarnings ? InstallPolicy.Warnings : 0;
                }
            case "cleanup-probe":
                bool probeRemoved = await UnregisterAsync(scm, target, isProbe: true);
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
                    (ServiceStatus stopped, _) = await StopAsync(service, target, null);
                    if (stopped.ExitStatus != 0)
                    {
                        throw new InstallException("INSTALL_SCM_STOP_STATUS", stopped.ExitStatus);
                    }
                }

                Console.WriteLine("INSTALL_SCM_STOPPED");
                return 0;
            case "uninstall":
                bool removed = await UnregisterAsync(scm, target, isProbe: false);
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
        ProcessInstance? process = null;
        long deadline = 0;
        using CancellationTokenSource probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            return await RunProbeAsync(
                openTrace: () => new ProbeTrace(target.Attempt),
                prepare: PrepareProbe,
                start: () => Start(service),
                observe: ObserveProbeAsync,
                finish: FinishProbe,
                CleanupFor(scm, service, target, isProbe: true, () => process),
                cancellation);
        }
        finally
        {
            process?.Dispose();
        }

        ProbeEvidence PrepareProbe(ProbeTrace trace)
        {
            Prepare(service, target.ProbeImage, target.Account);
            trace.RequireLive();
            long start = Stopwatch.GetTimestamp();
            deadline = start + (long)(ProbeBudget.TotalSeconds * Stopwatch.Frequency);
            probeDeadline.CancelAfter(ProbeBudget);
            return new(target.Attempt, start, deadline);
        }

        async Task ObserveProbeAsync(ProbeTrace trace, ProbeEvidence evidence)
        {
            try
            {
                while (evidence.Result is null)
                {
                    RequireProbeActive(Stopwatch.GetTimestamp() >= deadline, cancellation);
                    trace.RequireLive();
                    ServiceStatus status = Status(service);
                    if (status.State == Stopped)
                    {
                        throw new InstallException("INSTALL_PROBE_STOPPED_WITHOUT_RESULT", status.ExitStatus);
                    }

                    if (status.State == Running)
                    {
                        process ??= await ProcessInstance.CaptureAsync(status.Pid, probeDeadline.Token);
                        if (status.Pid != process.Pid || process.HasExitedWithoutCim())
                        {
                            throw new InstallException("INSTALL_PROBE_PROCESS_CHANGED");
                        }

                        RequireProbeActive(Stopwatch.GetTimestamp() >= deadline, cancellation);
                        trace.Deliver(evidence, process.Pid);
                    }

                    if (evidence.Result is null)
                    {
                        await Task.Delay(50, probeDeadline.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (probeDeadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                throw ProbeDeadline();
            }
        }

        void FinishProbe(ProbeTrace trace, ProbeEvidence evidence)
        {
            trace.Finish();
            trace.Deliver(evidence, process?.Pid ?? throw new InstallException("INSTALL_PROCESS_ID_UNAVAILABLE"));
        }
    }

    private static async Task FirstStartAsync(ServiceControl scm, Target target, TimeSpan budget, CancellationToken cancellation)
    {
        using ServiceHandle service = scm.Open(InstallPolicy.WorkerName)!;
        RequireNewRegistration(service, target.WorkerImage, target.Account);
        ProcessInstance? process = null;
        long start = 0;
        DateTimeOffset startedUtc = default;
        try
        {
            await RunFirstStartAsync(
                prepare: PrepareStartup,
                start: StartForObservation,
                confirm: ConfirmStartupAsync,
                setRecovery: () => SetRecovery(service),
                activate: EnableAutomaticAsync,
                clearRecovery: () => ClearRecovery(service),
                CleanupFor(scm, service, target, isProbe: false, () => process),
                ReportRollback,
                cancellation);
        }
        finally
        {
            process?.Dispose();
        }

        void PrepareStartup()
        {
            if (Console.IsInputRedirected)
            {
                throw new InstallException("INSTALL_INTERACTIVE_CONFIRMATION_REQUIRED");
            }

            Prepare(service, target.WorkerImage, target.Account);
        }

        void StartForObservation()
        {
            start = Stopwatch.GetTimestamp();
            startedUtc = DateTimeOffset.UtcNow;
            Start(service);
        }

        async Task ConfirmStartupAsync()
        {
            ServiceStatus running = await WaitRunningAsync(service, start, budget, cancellation);
            process = await ProcessInstance.CaptureAsync(running.Pid, cancellation);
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

                RequireSameRunningProcess(service, process);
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

            await VerifyRunningInstanceAsync(service, process, cancellation);
            cancellation.ThrowIfCancellationRequested();
            RequireStartupTime(start, budget);
        }

        async Task EnableAutomaticAsync()
        {
            ProcessInstance confirmed = process ?? throw new InstallException("INSTALL_PROCESS_ID_UNAVAILABLE");
            RequireSameRunningProcess(service, confirmed);
            cancellation.ThrowIfCancellationRequested();
            RequireStartupTime(start, budget);
            SetStartType(service, Automatic);
            if (VerifyIdentity(service, target.WorkerImage, target.Account) != Automatic)
            {
                throw new InstallException("INSTALL_SCM_START_TYPE_MISMATCH");
            }

            RequireNotDelayed(service);
            await VerifyRunningInstanceAsync(service, confirmed, cancellation);
            Console.WriteLine($"INSTALL_AUTOMATIC_ENABLED attempt={target.Attempt:D}");
        }

        void ReportRollback(StartupRollback rollback)
        {
            if (rollback == StartupRollback.DeleteRegistration)
            {
                Console.WriteLine($"INSTALL_PERSISTENT_REGISTRATION_ROLLED_BACK attempt={target.Attempt:D}");
            }
            else
            {
                Console.Error.WriteLine($"INSTALL_PERSISTENT_DISABLED attempt={target.Attempt:D}");
            }
        }
    }

    private static ServiceCleanup CleanupFor(ServiceControl scm, ServiceHandle service, Target target, bool isProbe, Func<ProcessInstance?> known)
    {
        string image = isProbe ? target.ProbeImage : target.WorkerImage;
        string name = isProbe ? target.ProbeName : InstallPolicy.WorkerName;
        return new(
            () => Disable(service, image, target.Account),
            async () =>
            {
                (ServiceStatus stopped, bool requested) = await StopAsync(service, target, known());
                return (stopped.ExitStatus, requested);
            },
            () => DeleteStoppedAsync(scm, service, name),
            error => Program.WriteFailure(error, target.Attempt, cleanup: true));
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

    private static void RequireStartupTime(long start, TimeSpan budget)
    {
        if (Stopwatch.GetElapsedTime(start) >= budget)
        {
            throw new InstallException("INSTALL_STARTUP_OBSERVATION_TIMEOUT", 1460);
        }
    }

    private static void RequireSameRunningProcess(ServiceHandle service, ProcessInstance process)
    {
        ServiceStatus status = Status(service);
        if (status.State != Running || status.Pid != process.Pid || process.HasExitedWithoutCim())
        {
            throw new InstallException("INSTALL_WORKER_STARTUP_FAILED", status.ExitStatus);
        }
    }

    private static async Task VerifyRunningInstanceAsync(ServiceHandle service, ProcessInstance process, CancellationToken cancellation)
    {
        RequireSameRunningProcess(service, process);
        if (await process.HasExitedAsync(cancellation))
        {
            throw new InstallException("INSTALL_SERVICE_PROCESS_CHANGED");
        }

        RequireSameRunningProcess(service, process);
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

    private static async Task<(ServiceStatus Status, bool Requested)> StopAsync(ServiceHandle service, Target target, ProcessInstance? known)
    {
        long start = Stopwatch.GetTimestamp();
        using CancellationTokenSource deadline = new(StopBudget);
        bool requested = false;
        ProcessInstance? instance = known;
        StopObservation last = default;
        try
        {
            while (Stopwatch.GetElapsedTime(start) < StopBudget)
            {
                ServiceStatus status = Status(service);
                bool exited = false;
                if (status.State == Stopped)
                {
                    exited = instance is null
                        ? !ProcessInstance.HasOwnerServiceWorker(target.Sid, ReportCleanup)
                        : await instance.HasExitedAsync(deadline.Token);
                }
                else if (status.State is not (StopPending or StartPending))
                {
                    instance ??= await ProcessInstance.CaptureAsync(status.Pid, deadline.Token);
                    exited = instance.HasExitedWithoutCim();
                }

                last = new(status.State, status.Pid, instance?.Pid, exited);
                switch (last.Decide(requested, Stopwatch.GetElapsedTime(start) >= StopBudget))
                {
                    case StopAction.Confirmed:
                        return (status, requested);
                    case StopAction.RequestStop:
                        requested = RequestStop(service);
                        break;
                }

                await Task.Delay(100, deadline.Token);
            }

            throw last.Deadline();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw last.Deadline();
        }
        finally
        {
            if (known is null)
            {
                instance?.Dispose();
            }
        }

        void ReportCleanup(Exception error) => Program.WriteFailure(error, target.Attempt, cleanup: true);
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

    private static async Task<bool> UnregisterAsync(ServiceControl scm, Target target, bool isProbe)
    {
        string name = isProbe ? target.ProbeName : InstallPolicy.WorkerName;
        using (ServiceHandle? service = scm.Open(name, allowMissing: true))
        {
            if (service is null)
            {
                if (isProbe)
                {
                    ProbeTrace.RequireAbsent(target.Attempt);
                }

                return false;
            }

            Disable(service, isProbe ? target.ProbeImage : target.WorkerImage, target.Account);
            _ = await StopAsync(service, target, null);
            if (isProbe)
            {
                ProbeTrace.ClearStale(target.Attempt);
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
