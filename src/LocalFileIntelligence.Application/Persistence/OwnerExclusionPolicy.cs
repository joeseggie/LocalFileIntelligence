using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Persistence;

public enum OwnerPolicyStatus
{
    Current, NotFound, Conflict, Malformed, ConfirmationRequired, Limit, Denied,
    Unchanged, Queued, Deferred, AdmissionFailed, BindingUnverified, StorageOverlap, RuleUnverified,
}

public sealed record OwnerPolicyRead(OwnerPolicyStatus Status, IndexRoot? Root = null, RootExclusionRules? Rules = null);

public enum ExclusionNameIssue { Invalid, Alias, Missing, Ambiguous, Unsafe }

public sealed record OwnerPolicyWrite(OwnerPolicyStatus Status, RootExclusionSnapshot? Snapshot = null,
    int RuleIndex = -1, ExclusionNameIssue? RuleIssue = null)
{
    public bool Committed => Status is OwnerPolicyStatus.Queued or OwnerPolicyStatus.Deferred;
}

public interface IOwnerExclusionRepository
{
    Task<OwnerPolicyRead> ReadOwnerPolicyAsync(long rootId, CancellationToken token);

    Task<OwnerPolicyWrite> ReplaceOwnerPolicyAsync(IndexRoot expected, RootExclusionRules rules, bool confirmExpansion,
        IpcCredential credential, DateTimeOffset now, Func<IndexRoot, bool> overlapsStorage, CancellationToken token);
}
