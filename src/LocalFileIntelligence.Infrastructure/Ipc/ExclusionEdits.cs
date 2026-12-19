using System.Security.Cryptography;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum ExclusionDraftIssue { InvalidPath, DuplicatePath, TooLarge }

public sealed record ExclusionDraftPreview(ExclusionDraftIssue? Issue, int? RuleIndex,
    IReadOnlyList<ExclusionRule> ScopeExpansions);

public static class ExclusionEdits
{
    internal static IEnumerable<IndexPathExclusion> ToDomain(IEnumerable<ExclusionRule> rules) =>
        rules.Select(static rule => new IndexPathExclusion(rule.RelativePath, rule.Recursive));

    internal static IReadOnlyList<ExclusionRule> ToWire(RootExclusionRules rules) =>
        rules.Rules.OrderBy(static rule => rule.PathKey, StringComparer.Ordinal)
            .Select(static rule => new ExclusionRule { RelativePath = rule.RelativePath, Recursive = rule.Recursive }).ToArray();

    public static bool MatchesSaved(RootExclusionsSnapshot saved, IReadOnlyList<ExclusionRule> draft) =>
        RootExclusionRules.TryCreate(ToDomain(draft), out RootExclusionRules? rules, out _, out _)
        && rules.IsEquivalentTo(new(ToDomain(saved.Rules)));

    public static ExclusionDraftPreview Preview(RootExclusionsSnapshot saved, IReadOnlyList<ExclusionRule> draft)
    {
        if (!RootExclusionRules.TryCreate(ToDomain(draft), out RootExclusionRules? rules, out int index, out ExclusionRuleIssue? issue))
        {
            return issue switch
            {
                ExclusionRuleIssue.InvalidPath => new(ExclusionDraftIssue.InvalidPath, index, []),
                ExclusionRuleIssue.DuplicatePath => new(ExclusionDraftIssue.DuplicatePath, index, []),
                _ => new(ExclusionDraftIssue.TooLarge, null, []),
            };
        }
        RootExclusionRules previous = new(ToDomain(saved.Rules));
        for (int i = 0; i < rules.Rules.Count; i++)
        {
            RootExclusionRules.Rule rule = rules.Rules[i];
            if (!previous.Contains(rule) && rule.RelativePath.Count(static c => c == '\\') >= RootEnumerationLimits.MaximumDepth)
            {
                return new(ExclusionDraftIssue.InvalidPath, i, []);
            }
        }
        return FitsReplacement(saved.RootId, draft)
            ? new(null, null, rules.ExpansionsFrom(previous).Select(static rule =>
                new ExclusionRule { RelativePath = rule.RelativePath, Recursive = rule.Recursive }).ToArray())
            : new(ExclusionDraftIssue.TooLarge, null, []);
    }

    internal static bool FitsReplacement(long rootId, IReadOnlyList<ExclusionRule> rules)
    {
        try
        {
            byte[] encoded = IpcJson.WriteRequest(new IpcRequest<ReplaceRootExclusionsRequest>(IpcProtocolVersion.Current,
                Guid.NewGuid(), ControlOperations.ReplaceRootExclusions, new()
                {
                    RootId = rootId,
                    ExpectedPolicyRevision = long.MaxValue,
                    ConfirmScopeExpansion = false,
                    Rules = rules,
                }));
            CryptographicOperations.ZeroMemory(encoded);
            return true;
        }
        catch (IpcProtocolException failure) when (failure.Code == IpcErrorCodes.SizeLimitExceeded)
        {
            return false;
        }
    }
}
