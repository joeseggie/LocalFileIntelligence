using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace LocalFileIntelligence.Core.Configuration;

public sealed record IndexPathExclusion(string RelativePath, bool Recursive);

public enum ExclusionMatch
{
    None,
    Exact,
    Recursive,
}

public enum ExclusionRuleIssue { InvalidPath, DuplicatePath, SizeLimit }

public sealed class RootExclusionRules
{
    public const int MaximumCount = 256;
    public const int MaximumPathCharacters = 32768;

    private readonly FrozenSet<string> _exactKeys;
    private readonly FrozenSet<string> _recursiveKeys;

    public RootExclusionRules(IEnumerable<IndexPathExclusion> exclusions) : this(ReadRules(exclusions))
    {
    }

    private RootExclusionRules(List<Rule> rules)
    {
        Rules = rules.AsReadOnly();
        _exactKeys = rules.Where(static rule => !rule.Recursive).Select(static rule => rule.PathKey)
            .ToFrozenSet(StringComparer.Ordinal);
        _recursiveKeys = rules.Where(static rule => rule.Recursive).Select(static rule => rule.PathKey)
            .ToFrozenSet(StringComparer.Ordinal);
    }

    public static bool TryCreate(IEnumerable<IndexPathExclusion> exclusions, [NotNullWhen(true)] out RootExclusionRules? rules,
        out int index, out ExclusionRuleIssue? issue)
    {
        issue = ReadRules(exclusions, out List<Rule> parsed);
        index = issue is not null ? parsed.Count : -1;
        rules = issue is null ? new(parsed) : null;
        return rules is not null;
    }

    private static List<Rule> ReadRules(IEnumerable<IndexPathExclusion> exclusions) => ReadRules(exclusions, out List<Rule> rules) switch
    {
        ExclusionRuleIssue.InvalidPath => throw new FormatException("An exclusion path is invalid."),
        ExclusionRuleIssue.DuplicatePath => throw new FormatException("Exclusion rules must have distinct normalized paths."),
        ExclusionRuleIssue.SizeLimit => throw new FormatException("The exclusions exceed the supported size limit."),
        _ => rules,
    };

    private static ExclusionRuleIssue? ReadRules(IEnumerable<IndexPathExclusion> exclusions, out List<Rule> rules)
    {
        ArgumentNullException.ThrowIfNull(exclusions);
        rules = [];
        HashSet<string> keys = new(StringComparer.Ordinal);
        int characters = 0;
        foreach (IndexPathExclusion exclusion in exclusions)
        {
            if (rules.Count >= MaximumCount)
            {
                return ExclusionRuleIssue.SizeLimit;
            }

            if (exclusion?.RelativePath is not { } supplied || !IndexEntryPath.TryNormalize(supplied, out string? path))
            {
                return ExclusionRuleIssue.InvalidPath;
            }
            characters += path.Length;
            if (characters > MaximumPathCharacters)
            {
                return ExclusionRuleIssue.SizeLimit;
            }

            string key = path.ToUpperInvariant();
            if (!keys.Add(key))
            {
                return ExclusionRuleIssue.DuplicatePath;
            }

            rules.Add(new(path, key, exclusion.Recursive));
        }

        return null;
    }

    public IReadOnlyList<Rule> Rules { get; }

    public bool Contains(Rule rule) => MatchOwnKey(rule.PathKey) == (rule.Recursive ? ExclusionMatch.Recursive : ExclusionMatch.Exact);

    public bool IsEquivalentTo(RootExclusionRules other) => Rules.Count == other.Rules.Count && Rules.All(other.Contains);

    public bool Expands(RootExclusionRules previous) => ExpansionsFrom(previous).Any();

    public IEnumerable<Rule> ExpansionsFrom(RootExclusionRules previous) => previous.Rules.Where(rule =>
        MatchOwnKey(rule.PathKey) is ExclusionMatch.None || (rule.Recursive && MatchOwnKey(rule.PathKey) == ExclusionMatch.Exact));

    public ExclusionMatch MatchOwnKey(string normalizedKey) => _recursiveKeys.Contains(normalizedKey)
        ? ExclusionMatch.Recursive
        : _exactKeys.Contains(normalizedKey) ? ExclusionMatch.Exact : ExclusionMatch.None;

    public ExclusionMatch MatchKey(string normalizedKey) => MatchKey(normalizedKey, out _);

    public ExclusionMatch MatchKey(string normalizedKey, out int matchedPrefixLength)
    {
        if (_recursiveKeys.Count != 0)
        {
            var recursive = _recursiveKeys.GetAlternateLookup<ReadOnlySpan<char>>();
            ReadOnlySpan<char> key = normalizedKey;
            // A broader recursive exclusion still applies when a descendant also matches.
            foreach (Range component in key.Split('\\'))
            {
                int length = component.End.Value;
                if (recursive.Contains(key[..length]))
                {
                    matchedPrefixLength = length;
                    return ExclusionMatch.Recursive;
                }
            }
        }

        if (_exactKeys.Contains(normalizedKey))
        {
            matchedPrefixLength = normalizedKey.Length;
            return ExclusionMatch.Exact;
        }

        matchedPrefixLength = 0;
        return ExclusionMatch.None;
    }

    public sealed record Rule(string RelativePath, string PathKey, bool Recursive);
}
