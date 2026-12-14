using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

internal sealed record PipeServerTiming
{
    internal static PipeServerTiming Default { get; } = new();

    internal TimeSpan Handshake { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan Idle { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan Query { get; init; } = TimeSpan.FromSeconds(IpcLimits.QueryDeadlineSeconds);
    internal TimeSpan Control { get; init; } = TimeSpan.FromSeconds(IpcLimits.ControlDeadlineSeconds);
    internal TimeSpan PeerProbe { get; init; } = TimeSpan.FromMilliseconds(50);
    internal TimeSpan TerminalWrite { get; init; } = TimeSpan.FromMilliseconds(250);
    internal TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(1);
    internal TimeSpan SecondRetry { get; init; } = TimeSpan.FromSeconds(5);
    internal TimeSpan ThirdRetry { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan SlowProbe { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan DiagnosticRepeat { get; init; } = TimeSpan.FromMinutes(5);
}
