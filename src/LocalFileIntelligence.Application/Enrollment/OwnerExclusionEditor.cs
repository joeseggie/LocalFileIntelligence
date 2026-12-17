using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Enrollment;

public readonly record struct PendingExclusionName(int Index, RootExclusionRules.Rule Rule);

public sealed record ExclusionNameVerification(
    OwnerPolicyStatus Status, IReadOnlyList<IndexPathExclusion>? Names = null, IDisposable? Pins = null,
    int RuleIndex = -1, ExclusionNameIssue? RuleIssue = null) : IDisposable
{
    public void Dispose() => Pins?.Dispose();
}

public interface IExclusionNameVerifier
{
    ExclusionNameVerification Verify(IndexRoot root, IReadOnlyList<PendingExclusionName> names, CancellationToken token);
}

public sealed class OwnerExclusionEditor(IOwnerExclusionRepository repository, IExclusionNameVerifier verifier,
    Func<IndexRoot, bool> overlapsStorage, TimeProvider clock)
{
    public async Task<OwnerPolicyWrite> ReplaceAsync(long rootId, long expectedRevision, IReadOnlyList<IndexPathExclusion> draft,
        bool confirmExpansion, IpcCredential credential, Func<RootExclusionRules, bool> fitsWire, CancellationToken token)
    {
        if (!RootExclusionRules.TryCreate(draft, out RootExclusionRules? proposed, out int index, out ExclusionRuleIssue? issue))
        {
            return issue == ExclusionRuleIssue.SizeLimit ? new(OwnerPolicyStatus.Limit)
                : new(OwnerPolicyStatus.RuleUnverified, RuleIndex: index, RuleIssue: ExclusionNameIssue.Invalid);
        }

        OwnerPolicyRead read = await repository.ReadOwnerPolicyAsync(rootId, token).ConfigureAwait(false);
        if (read is not { Status: OwnerPolicyStatus.Current, Root: { } root, Rules: { } previous })
        {
            return new(read.Status);
        }
        if (root.PolicyRevision != expectedRevision)
        {
            return new(OwnerPolicyStatus.Conflict);
        }
        if (!confirmExpansion && proposed.Expands(previous))
        {
            return new(OwnerPolicyStatus.ConfirmationRequired);
        }

        Dictionary<string, RootExclusionRules.Rule> stored = previous.Rules.ToDictionary(static rule => rule.PathKey, StringComparer.Ordinal);
        List<PendingExclusionName> changed = [];
        List<IndexPathExclusion> canonical = [];
        for (int i = 0; i < proposed.Rules.Count; i++)
        {
            RootExclusionRules.Rule rule = proposed.Rules[i];
            if (stored.TryGetValue(rule.PathKey, out RootExclusionRules.Rule? existing) && existing.Recursive == rule.Recursive)
            {
                canonical.Add(new(existing.RelativePath, existing.Recursive));
            }
            else
            {
                changed.Add(new(i, rule));
            }
        }

        if (changed.Count > 0 && overlapsStorage(root))
        {
            return new(OwnerPolicyStatus.StorageOverlap);
        }
        using ExclusionNameVerification? verified = changed.Count == 0 ? null : verifier.Verify(root, changed, token);
        if (verified is not null)
        {
            if (verified.Status != OwnerPolicyStatus.Current)
            {
                return new(verified.Status, RuleIndex: verified.RuleIndex, RuleIssue: verified.RuleIssue);
            }

            canonical.AddRange(verified.Names ?? throw new InvalidOperationException("The verifier returned no names."));
        }

        if (!RootExclusionRules.TryCreate(canonical, out RootExclusionRules? replacement, out _, out issue))
        {
            return issue == ExclusionRuleIssue.SizeLimit ? new(OwnerPolicyStatus.Limit)
                : throw new InvalidOperationException("The verifier returned an invalid exclusion set.");
        }
        if (!fitsWire(replacement))
        {
            return new(OwnerPolicyStatus.Limit);
        }

        return await repository.ReplaceOwnerPolicyAsync(root, replacement, confirmExpansion,
            credential, clock.GetUtcNow(), overlapsStorage, token).ConfigureAwait(false);
    }
}
