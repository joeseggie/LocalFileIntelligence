using System.Collections.Frozen;

namespace LocalFileIntelligence.Contracts.V1;

internal sealed class IpcVersionPolicy
{
    private readonly FrozenDictionary<string, int>? _minimums;

    internal IpcVersionPolicy(IpcProtocolVersion maximum, IReadOnlyDictionary<string, int>? minimums = null)
    {
        if (maximum.Major != IpcProtocolVersion.Current.Major || !maximum.IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(maximum));
        }

        if (minimums is not null)
        {
            if (minimums.Any(entry => entry.Value < 0 || IpcOperation.Find(entry.Key) is null))
            {
                throw new ArgumentException("Invalid IPC operation minimum.", nameof(minimums));
            }

            _minimums = minimums.ToFrozenDictionary(StringComparer.Ordinal);
        }

        Maximum = maximum;
    }

    internal static IpcVersionPolicy Default { get; } = new(IpcProtocolVersion.Current);

    internal IpcProtocolVersion Maximum { get; }

    internal bool Supports(IpcProtocolVersion version) =>
        version.Major == Maximum.Major && version.Minor >= 0 && version.Minor <= Maximum.Minor;

    internal IpcProtocolVersion SelectReplyVersion(IpcProtocolVersion? offer) =>
        offer is { } version && version.Major == Maximum.Major
            ? new(Maximum.Major, Math.Min(Maximum.Minor, version.Minor))
            : Maximum;

    internal bool SupportsOperation(string operation, IpcOperation definition, IpcProtocolVersion version) =>
        version.Minor >= (_minimums?.GetValueOrDefault(operation, definition.MinimumMinor) ?? definition.MinimumMinor);
}
