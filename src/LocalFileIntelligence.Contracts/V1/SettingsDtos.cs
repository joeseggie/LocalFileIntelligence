using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public sealed class GetLocalSettingsRequest;

public sealed class LocalSettingsSnapshot
{
    public required int IntervalMinutes { get; init; }
    public required Guid Revision { get; init; }
}

public sealed class UpdateLocalSettingsRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? IntervalMinutes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedRevision { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ResetMalformed { get; init; }
}

public sealed class ExclusionRule
{
    public required string RelativePath { get; init; }
    public required bool Recursive { get; init; }
}

public sealed class RootExclusionsSnapshot
{
    public required long RootId { get; init; }
    public required long PolicyRevision { get; init; }
    public required IReadOnlyList<ExclusionRule> Rules { get; init; }
}

public sealed class ReplaceRootExclusionsRequest
{
    public required long RootId { get; init; }
    public required long ExpectedPolicyRevision { get; init; }
    public required IReadOnlyList<ExclusionRule> Rules { get; init; }
    public bool ConfirmScopeExpansion { get; init; }
}

public sealed class ReplaceRootExclusionsResult
{
    public required RootExclusionsSnapshot Snapshot { get; init; }
    public required ExclusionReconciliation Reconciliation { get; init; }
}

public enum ExclusionReconciliation
{
    [JsonStringEnumMemberName("unchanged")] Unchanged,
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("deferred")] Deferred,
}

public enum ExclusionRuleFailure
{
    [JsonStringEnumMemberName("invalid")] Invalid,
    [JsonStringEnumMemberName("alias")] Alias,
    [JsonStringEnumMemberName("missing")] Missing,
    [JsonStringEnumMemberName("ambiguous")] Ambiguous,
    [JsonStringEnumMemberName("unsafe")] Unsafe,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ExclusionRuleError
{
    public required int Index { get; init; }
    public required ExclusionRuleFailure Reason { get; init; }
}
