using System.Collections.Frozen;

namespace LocalFileIntelligence.Core.Configuration;

public sealed record IndexPathExclusion(string RelativePath, bool Recursive);

public enum ExclusionMatch
{
    None,
    Exact,
    Recursive,
}

public sealed class RootExclusionRules
{
    public const int MaximumCount = 256;
    public const int MaximumPathCharacters = 32768;

    private readonly FrozenSet<string> _exactKeys;
    private readonly FrozenSet<string> _recursiveKeys;

    public RootExclusionRules(IEnumerable<IndexPathExclusion> exclusions)
    {
        ArgumentNullException.ThrowIfNull(exclusions);
        HashSet<string> exact = new(StringComparer.Ordinal);
        HashSet<string> recursive = new(StringComparer.Ordinal);
        List<Rule> rules = [];
        int characters = 0;
        foreach (IndexPathExclusion exclusion in exclusions)
        {
            ArgumentNullException.ThrowIfNull(exclusion);
            if (rules.Count == MaximumCount)
            {
                throw new FormatException("A root has too many exclusion rules.");
            }

            string path = IndexEntryPath.Normalize(exclusion.RelativePath);
            characters += path.Length;
            if (characters > MaximumPathCharacters)
            {
                throw new FormatException("The exclusion paths exceed the aggregate size limit.");
            }

            string key = path.ToUpperInvariant();
            if (exclusion.Recursive ? exact.Contains(key) || !recursive.Add(key)
                : recursive.Contains(key) || !exact.Add(key))
            {
                throw new FormatException("Exclusion rules must have distinct normalized paths.");
            }

            rules.Add(new(path, key, exclusion.Recursive));
        }

        Rules = rules.AsReadOnly();
        _exactKeys = exact.ToFrozenSet(StringComparer.Ordinal);
        _recursiveKeys = recursive.ToFrozenSet(StringComparer.Ordinal);
    }

    public IReadOnlyList<Rule> Rules { get; }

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
