using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using LocalFileIntelligence.ServiceAdmin;
using LocalFileIntelligence.WindowsService;
using LocalFileIntelligence.WindowsService.Diagnostics;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ServiceAdminPolicyTests
{
    private static readonly Guid Attempt = Guid.Parse("12345678-9abc-4def-8012-3456789abcde");
    private const uint ServicePid = 100;
    private const long Start = 20;
    private const long Deadline = 40;
    private const string Pass = "INSTALL_VALIDATION_PASSED";
    private const string Warnings = "INSTALL_VALIDATION_PASSED_WITH_WARNINGS";

    [Fact]
    public void ManifestAndManagedStatusMatchThePinnedWireContract()
    {
        Type provider = typeof(WorkerDiagnosticFallback).GetNestedType("LocalEvents", BindingFlags.NonPublic)
            ?? throw new InvalidDataException("Missing worker provider.");
        Assert.Equal(ProbeProtocol.Provider, EventSource.GetGuid(provider));
        string manifest = EventSource.GenerateManifest(provider, "LocalFileIntelligence.WindowsService.dll")
            ?? throw new InvalidDataException("Missing ETW manifest.");
        XElement root = XElement.Parse(manifest);
        XNamespace ns = root.Name.Namespace;
        var schema = new[]
        {
            (ProbeProtocol.HostFailure, new[] { "GUID", "UnicodeString", "UnicodeString", "Int32", "Int32", "Int32" }),
            (ProbeProtocol.InstallationResult, new[] { "GUID", "UnicodeString", "UnicodeString", "Int64",
                "Int32", "Int32", "Int32", "Int32", "Int32", "Int32", "Int32", "Int32" }),
        };
        foreach ((ushort id, string[] fields) in schema)
        {
            XElement descriptor = Assert.Single(root.Descendants(ns + "event"), element => (int?)element.Attribute("value") == id);
            Assert.Equal(ProbeProtocol.Version, (int?)descriptor.Attribute("version"));
            string? template = (string?)descriptor.Attribute("template");
            XElement layout = Assert.Single(root.Descendants(ns + "template"), element => (string?)element.Attribute("tid") == template);
            Assert.Equal(fields.Select(type => "win:" + type), layout.Elements(ns + "data").Select(item => (string?)item.Attribute("inType")));
        }

        foreach (WorkerFailure failure in Enum.GetValues<WorkerFailure>().Except([WorkerFailure.StopTimeout]))
        {
            Assert.Equal(WorkerCommand.ServiceExitCode(failure), ProbeProtocol.StatusFor(WorkerCommand.DescribeFailure(failure).Code));
        }
    }

    [Theory]
    [InlineData("S-1-5-21-111-222-333-999", false)]
    [InlineData("S-1-5-21-111-222-333-1000", true)]
    [InlineData("S-1-5-21-111-222-333-4294967296", false)]
    [InlineData("S-1-5-21-111-222-333-01000", false)]
    [InlineData("S-1-5-18", false)]
    public void OwnerPrecheckRequiresStandardCanonicalSamSid(string sid, bool allowed)
    {
        Assert.Equal(allowed, InstallPolicy.IsStandardSid(sid));
        FieldInfo? field = typeof(ServiceIdentityValidator).GetField("PrivilegedGroups", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.True(InstallPolicy.PrivilegedGroups.SetEquals(Assert.IsType<HashSet<string>>(field?.GetValue(null))));
    }

    [Fact]
    public void ProbeRequiresMatchingPidAttemptAndTimestampBeforeConfirmedStop()
    {
        ProbeEvidence evidence = NewEvidence();
        ProbeBuffer buffer = new();
        buffer.Record(ServicePid + 1, 25, ProbeProtocol.InstallationResult, 0, Result(Attempt));
        buffer.Record(ServicePid, 25, ProbeProtocol.InstallationResult, 0, Result(new Guid("22345678-9abc-4def-8012-3456789abcde")));
        buffer.Record(ServicePid, Start - 1, ProbeProtocol.InstallationResult, 0, Result(Attempt));
        buffer.Record(ServicePid, Deadline + 1, ProbeProtocol.InstallationResult, 0, Result(Attempt));
        buffer.Deliver(evidence, ServicePid);
        Assert.Null(evidence.Result);
        Assert.Equal("INSTALL_PROBE_UNVERIFIED", Assert.Throws<InstallException>(() => Complete(evidence)).Code);

        buffer.Record(ServicePid, 25, ProbeProtocol.InstallationResult, 0,
            Result(Attempt, Warnings, "INSTALL_ROOT_ACCESS_DENIED", 8, [2, 1, 0, 0, 0, 0, 0, 4]));
        buffer.Deliver(evidence, ServicePid);
        ProbeResult accepted = Complete(evidence);
        Assert.True(accepted.HasWarnings);
        Assert.Equal(8, accepted.RootId);
        Assert.Equal(new[] { 2, 1, 0, 0, 0, 0, 0, 4 }, accepted.Counts);

        Assert.Equal("INSTALL_PROBE_UNVERIFIED", Assert.Throws<InstallException>(() => Complete(evidence, stop: false)).Code);
        Assert.Equal("INSTALL_PROBE_UNVERIFIED", Assert.Throws<InstallException>(() => Complete(evidence, exited: false)).Code);
        Assert.Equal("INSTALL_SCM_RESULT_MISMATCH", Assert.Throws<InstallException>(() => Complete(evidence, status: 5)).Code);
        Assert.Equal(1223, Assert.Throws<InstallException>(() => Complete(evidence, cancelled: true)).Status);
    }

    [Fact]
    public void BusyStatusRequiresCorroborationAndDrainTimeoutCannotPass()
    {
        ProbeEvidence busy = NewEvidence();
        busy.Observe(ServicePid, ServicePid, 25, ProbeProtocol.InstallationResult, 0, Result(Attempt, "HOST_LEASE_BUSY"));
        Assert.Equal("HOST_LEASE_BUSY", Assert.Throws<InstallException>(() => Complete(busy, status: 170)).Code);
        Assert.Equal("INSTALL_SCM_RESULT_MISMATCH", Assert.Throws<InstallException>(() => Complete(busy)).Code);
        Assert.Equal("INSTALL_PROBE_UNVERIFIED", Assert.Throws<InstallException>(() => Complete(NewEvidence(), status: 170)).Code);

        ProbeEvidence timeout = NewEvidence();
        timeout.Observe(ServicePid, ServicePid, 25, ProbeProtocol.InstallationResult, 0, Result(Attempt));
        byte[] hostFailure = Payload(Guid.NewGuid(), "HOST_STOP_TIMEOUT", "", writer => writer.Write(new byte[12]));
        timeout.Observe(ServicePid, ServicePid, Deadline + 5, ProbeProtocol.HostFailure, 0, hostFailure);
        InstallException failure = Assert.Throws<InstallException>(() => Complete(timeout));
        Assert.Equal("HOST_STOP_TIMEOUT", failure.Code);
        Assert.Equal(9, failure.Status);
    }

    [Fact]
    public void MalformedDuplicateAndLostEventsCannotBeAccepted()
    {
        byte[] payload = Result(Attempt);
        Assert.False(ProbeProtocol.TryReadResult(payload.AsSpan(0, payload.Length - 1), out _, out _));
        Assert.False(ProbeProtocol.TryReadResult(Result(Attempt, Warnings), out _, out _));
        Assert.False(ProbeProtocol.TryReadResult(Result(Attempt, counts: [31, 0, 0, 0, 0, 0, 0, 2]), out _, out _));
        byte[] malformedHostFailure = Payload(Attempt, "HOST_LEASE_BUSY", "", writer => writer.Write(new byte[12]));
        Assert.False(ProbeProtocol.TryReadHostFailure(malformedHostFailure.AsSpan(0, malformedHostFailure.Length - 2), out _));

        ProbeEvidence evidence = NewEvidence();
        Assert.Equal("INSTALL_ETW_PAYLOAD_INVALID", Assert.Throws<InstallException>(() =>
            evidence.Observe(ServicePid, ServicePid, 25, ProbeProtocol.InstallationResult, 1, payload)).Code);
        ProbeBuffer oversized = new();
        oversized.Record(ServicePid, 25, ProbeProtocol.InstallationResult, 0, new byte[ProbeProtocol.MaximumPayload + 1]);
        Assert.Equal("INSTALL_ETW_PAYLOAD_INVALID", Assert.Throws<InstallException>(() => oversized.Deliver(evidence, ServicePid)).Code);
        evidence.Observe(ServicePid, ServicePid, 25, ProbeProtocol.InstallationResult, 0, payload);
        Assert.Equal("INSTALL_ETW_RESULT_DUPLICATE", Assert.Throws<InstallException>(() =>
            evidence.Observe(ServicePid, ServicePid, 25, ProbeProtocol.InstallationResult, 0, payload)).Code);

        ProbeBuffer full = new();
        for (int i = 0; i <= ProbeProtocol.MaximumRecords; i++)
        {
            full.Record(ServicePid, 25, ProbeProtocol.InstallationResult, 0, payload);
        }

        Assert.Equal("INSTALL_ETW_EVENT_LOSS", Assert.Throws<InstallException>(() => full.Deliver(NewEvidence(), ServicePid)).Code);
        ProbeBuffer lost = new();
        lost.Record(ServicePid, 25, ProbeProtocol.InstallationResult, 0, payload);
        lost.NoteLoss();
        Assert.Equal("INSTALL_ETW_EVENT_LOSS", Assert.Throws<InstallException>(() => lost.Deliver(NewEvidence(), ServicePid)).Code);
    }

    [Theory]
    [InlineData(false, 0, false, "DeleteRegistration")]
    [InlineData(true, 5, false, "DeleteRegistration")]
    [InlineData(true, 13, false, "DeleteRegistration")]
    [InlineData(true, 50, false, "DeleteRegistration")]
    [InlineData(true, 1069, false, "LeaveDisabled")]
    [InlineData(true, 1237, false, "LeaveDisabled")]
    [InlineData(true, 1460, true, "ClearRecovery")]
    [InlineData(true, 0, true, "ClearRecovery")]
    public void StartupRollbackUsesConfirmedExitStatusAndPreservesUncertainRegistrations(
        bool started, int stoppedStatus, bool recoveryTouched, string expected) =>
        Assert.Equal(expected, ServiceLifecycle.DecideStartupRollback(started, stoppedStatus, recoveryTouched).ToString());

    [Fact]
    public void CancelledOrLateProbeMustRollBackWithoutRepeatedStop()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => ServiceLifecycle.RequireProbeActive(false, cancellation.Token));
        InstallException timeout = Assert.Throws<InstallException>(() => ServiceLifecycle.RequireProbeActive(true, default));
        Assert.Equal("INSTALL_PROBE_DEADLINE", timeout.Code);
        Assert.Equal(1460, timeout.Status);
        Assert.Equal(ProbeRollback.DisableAndStop, ServiceLifecycle.DecideProbeRollback(ProbeStopPhase.NotAttempted));
        Assert.Equal(ProbeRollback.Disable, ServiceLifecycle.DecideProbeRollback(ProbeStopPhase.Unverified));
        Assert.Equal(ProbeRollback.NoChange, ServiceLifecycle.DecideProbeRollback(ProbeStopPhase.Confirmed));
    }

    [Fact]
    public void StopRequiresScmStoppedAndExitBeforeDeadline()
    {
        StopObservation running = new(ServiceLifecycle.Running, ServicePid, ServicePid, Exited: false);
        Assert.Equal(StopAction.RequestStop, running.Decide(stopRequested: false, deadlineReached: false));
        Assert.Equal(StopAction.Wait, running.Decide(stopRequested: true, deadlineReached: false));
        StopObservation changed = running with { ScmPid = ServicePid + 1 };
        Assert.Equal("INSTALL_SERVICE_PROCESS_CHANGED",
            Assert.Throws<InstallException>(() => changed.Decide(stopRequested: false, deadlineReached: false)).Code);

        StopObservation stopped = running with { ScmState = ServiceLifecycle.Stopped, ScmPid = 0 };
        Assert.Equal(StopAction.Wait, stopped.Decide(stopRequested: true, deadlineReached: false));
        StopObservation exited = stopped with { Exited = true };
        Assert.Equal(StopAction.Confirmed, exited.Decide(stopRequested: true, deadlineReached: false));
        InstallException late = Assert.Throws<InstallException>(() => exited.Decide(stopRequested: true, deadlineReached: true));
        Assert.Equal("INSTALL_STOP_OR_EXIT_UNCONFIRMED", late.Code);
        Assert.Equal(1460, late.Status);

        StopObservation untracked = stopped with { TrackedPid = null };
        Assert.Equal("INSTALL_OWNER_WORKER_EXIT_UNVERIFIED",
            Assert.Throws<InstallException>(() => untracked.Decide(stopRequested: false, deadlineReached: true)).Code);
    }

    [Fact]
    public void NativeRecoveryReadbackRequiresTwoRestartsThenNoneWithNoOtherAction()
    {
        const int ActionSize = 8;
        int size = Marshal.SizeOf<RecoveryConfiguration>();
        Assert.Equal(IntPtr.Size == 8 ? 40 : 20, size);
        Assert.Equal(ActionSize, Marshal.SizeOf<RecoveryAction>());
        nint memory = Marshal.AllocHGlobal(size + 3 * ActionSize);
        try
        {
            Marshal.Copy(new byte[size + 3 * ActionSize], 0, memory, size + 3 * ActionSize);
            Marshal.WriteInt32(memory, 86400);
            Marshal.WriteInt32(memory, IntPtr.Size == 8 ? 24 : 12, 3);
            Marshal.WriteIntPtr(memory, IntPtr.Size == 8 ? 32 : 16, memory + size);
            Marshal.WriteInt32(memory + size, 1);
            Marshal.WriteInt32(memory + size, 4, 10000);
            Marshal.WriteInt32(memory + size, 8, 1);
            Marshal.WriteInt32(memory + size, 12, 30000);

            RecoveryConfiguration config = Marshal.PtrToStructure<RecoveryConfiguration>(memory);
            RecoveryAction[] actions = Enumerable.Range(0, 3)
                .Select(index => Marshal.PtrToStructure<RecoveryAction>(config.Actions + index * ActionSize)).ToArray();
            Assert.True(config.Matches(actions, nonCrash: false, enabled: true));
            Assert.False(config.Matches(actions.AsSpan(0, 2), nonCrash: false, enabled: true));
            Assert.False(config.Matches(actions, nonCrash: true, enabled: true));
            Assert.False(config.Matches(actions, nonCrash: false, enabled: false));
            config.Command = memory;
            Assert.False(config.Matches(actions, nonCrash: false, enabled: true));

            config.Command = 0;
            config.Count = 0;
            Assert.True(config.Matches([], nonCrash: false, enabled: false));
            Assert.False(config.Matches([], nonCrash: true, enabled: false));
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static ProbeEvidence NewEvidence() => new(Attempt, Start, Deadline);

    private static ProbeResult Complete(ProbeEvidence evidence, bool stop = true, bool exited = true, int status = 0, bool cancelled = false) =>
        evidence.Complete(stop, exited, status, cancelled);

    private static byte[] Result(Guid attempt, string code = Pass, string finding = "", long root = 0, int[]? counts = null) =>
        Payload(attempt, code, finding, writer =>
        {
            writer.Write(root);
            foreach (int count in counts ?? new int[8])
            {
                writer.Write(count);
            }
        });

    private static byte[] Payload(Guid id, string code, string detail, Action<BinaryWriter> suffix)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream, Encoding.Unicode, leaveOpen: true);
        writer.Write(id.ToByteArray());
        writer.Write(Encoding.Unicode.GetBytes(code + '\0' + detail + '\0'));
        suffix(writer);
        return stream.ToArray();
    }
}
