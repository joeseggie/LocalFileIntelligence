using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public sealed class ListManagedRootsRequest
{
    public long AfterRootId { get; init; }
    public int Limit { get; init; } = 8;
}

public sealed class ListManagedRootsResult
{
    public required IReadOnlyList<ManagedRoot> Roots { get; init; }
    public required long? NextAfterRootId { get; init; }
}

public sealed class ManagedRoot
{
    public required long RootId { get; init; }
    public required string CanonicalPath { get; init; }
    public required string DisplayName { get; init; }
    public required bool Enabled { get; init; }
    public required RootStatus Status { get; init; }
    public required long PolicyRevision { get; init; }
    public required long IndexRevision { get; init; }
    public required DateTimeOffset? LastScanAt { get; init; }
}

public sealed class EnrollRootRequest
{
    public required string SelectedPath { get; init; }
}

public sealed class SetRootEnabledRequest
{
    public required long RootId { get; init; }
    public required bool Enabled { get; init; }
}

public sealed class SetRootPausedRequest
{
    public required long RootId { get; init; }
    public required bool Paused { get; init; }
}

public sealed class RootIdRequest
{
    public required long RootId { get; init; }
}

public sealed class RemoveRootResult
{
    public required long RootId { get; init; }
}

public sealed class ReindexRootResult
{
    public required long RootId { get; init; }
    public required ReindexDisposition Disposition { get; init; }
}

public enum ReindexDisposition
{
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("coalesced")] Coalesced,
}
