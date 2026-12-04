using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Indexer;

internal sealed class RootRecheckBatch(
    long rootId, long policyRevision, IReadOnlyList<string> keys, bool rootOnly, bool coverageGap)
{
    internal long RootId { get; } = rootId;
    internal long PolicyRevision { get; } = policyRevision;
    internal IReadOnlyList<string> Keys { get; } = keys;
    internal bool RootOnly { get; } = rootOnly;
    internal bool CoverageGap { get; } = coverageGap;
}

internal readonly record struct HintAdmission(int Rejected, bool Saturated);

internal sealed class RootEventDebouncer(RootExclusionSnapshot policy)
{
    internal const int MaximumKeys = 32;
    internal const int MaximumCharacters = 32768;
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(2);
    private readonly long _rootId = policy.RootId;
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
    private long _policyRevision = policy.PolicyRevision;
    private RootExclusionRules? _rules = policy.Rules;
    private TimeSpan? _first;
    private TimeSpan _last;
    private bool _rootOnly;
    private bool _gap;

    internal int PendingKeys => _keys.Count;
    internal int PendingCharacters { get; private set; }
    internal bool HasPolicy => _rules is not null;
    internal TimeSpan? Due => _gap ? TimeSpan.Zero : _first is { } first
        ? TimeSpan.FromTicks(Math.Min((first + MaximumDelay).Ticks, (_last + QuietPeriod).Ticks))
        : null;

    internal HintAdmission Add(ReadOnlySpan<RootWatchRecord> records, TimeSpan now)
    {
        int rejected = 0;
        bool accepted = false;
        bool saturated = false;
        foreach (RootWatchRecord record in records)
        {
            if (!TryProjectPath(record.RelativeName, out ReadOnlySpan<char> path, out bool namedStream))
            {
                rejected++;
                continue;
            }

            if (_gap || _rules is not { } rules)
            {
                rejected += IndexEntryPath.IsValid(path) ? 0 : 1;
                continue;
            }

            if (!IndexEntryPath.TryNormalizeKey(path, out string? key))
            {
                rejected++;
                continue;
            }

            ExclusionMatch match = rules.MatchKey(key, out int matchedPrefixLength);
            if (match != ExclusionMatch.None && HasShortAlias(key.AsSpan(0, matchedPrefixLength)))
            {
                match = ExclusionMatch.None;
            }

            if (match == ExclusionMatch.Recursive
                || (match == ExclusionMatch.Exact && (namedStream || record.Action == RootWatchAction.Changed)))
            {
                continue;
            }

            if (match == ExclusionMatch.Exact)
            {
                _rootOnly = true;
            }
            else if (!_keys.Contains(key))
            {
                if (_keys.Count >= MaximumKeys || key.Length > MaximumCharacters - PendingCharacters)
                {
                    MarkGap();
                    saturated = true;
                    continue;
                }

                _keys.Add(key);
                PendingCharacters += key.Length;
            }

            accepted = true;
        }

        // Arrivals during admission can join a due batch without delaying it again.
        if (accepted && !_gap && (_first is null || Due > now))
        {
            _first ??= now;
            _last = now;
        }

        return new(rejected, saturated);
    }

    internal void InvalidatePolicy(long revision)
    {
        _policyRevision = revision;
        _rules = null;
        MarkGap();
    }

    internal void SetPolicy(RootExclusionSnapshot snapshot)
    {
        if (snapshot.RootId != _rootId || snapshot.PolicyRevision != _policyRevision)
        {
            throw new InvalidOperationException("The exclusions do not match the watch policy.");
        }

        _rules = snapshot.Rules;
    }

    internal void MarkGap()
    {
        ResetWindow();
        _gap = true;
    }

    internal RootRecheckBatch? Take(TimeSpan now, bool retry = false)
    {
        if (!HasPolicy || (!retry && (Due is not { } due || due > now)))
        {
            return null;
        }

        RootRecheckBatch batch = new(_rootId, _policyRevision,
            _keys.Order(StringComparer.Ordinal).ToArray(), _rootOnly || retry, _gap);
        ResetWindow();
        return batch;
    }

    private void ResetWindow()
    {
        _keys.Clear();
        PendingCharacters = 0;
        _first = null;
        _rootOnly = false;
        _gap = false;
    }

    private static bool TryProjectPath(ReadOnlySpan<char> name, out ReadOnlySpan<char> path, out bool namedStream)
    {
        int colon = name.IndexOf(':');
        namedStream = colon >= 0;
        if (!namedStream)
        {
            path = name;
            return true;
        }

        ReadOnlySpan<char> stream = name[(colon + 1)..];
        // A drive-relative path must not be reinterpreted as a stream on a root entry.
        if (colon < 2 || stream.ContainsAny('\\', '/') || !IndexEntryPath.IsValid(stream))
        {
            path = default;
            return false;
        }

        path = name[..colon];
        return true;
    }

    private static bool HasShortAlias(ReadOnlySpan<char> prefix)
    {
        foreach (Range range in prefix.Split('\\'))
        {
            ReadOnlySpan<char> component = prefix[range];
            int dot = component.IndexOf('.');
            ReadOnlySpan<char> stem = dot < 0 ? component : component[..dot];
            ReadOnlySpan<char> extension = dot < 0 ? default : component[(dot + 1)..];
            if (stem.Length > 8 || extension.Length > 3 || extension.Contains('.'))
            {
                continue;
            }

            for (int i = 1; i < stem.Length; i++)
            {
                if (stem[i - 1] == '~' && char.IsAsciiDigit(stem[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
