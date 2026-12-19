using System.Text.Json;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed partial class SqliteIndexRootRepository
{
    internal const int MaximumOwnerTransitions = 50_000;
    private const int TransitionPageSize = 512;
    internal static readonly string OwnerTransitionPoint = OwnerTransitionPage("path_key = $key");
    internal static readonly string OwnerTransitionRange =
        OwnerTransitionPage($"{SqliteExclusionPolicy.DescendantRange("path_key", "$key")} AND path_key > $after");

    public async Task<OwnerPolicyRead> ReadOwnerPolicyAsync(long rootId, CancellationToken token)
    {
        ValidateId(rootId);
        await using SqliteConnectionLease lease = await _connectionFactory.OpenReaderAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = lease.Connection.BeginTransaction(deferred: true);
        if (await GetByIdAsync(lease.Connection, tx, rootId, token).ConfigureAwait(false) is not { } root)
        {
            return new(OwnerPolicyStatus.NotFound);
        }

        RootExclusionRules? rules = await ReadOwnerRulesAsync(tx, rootId, token).ConfigureAwait(false);
        return rules is not null ? new(OwnerPolicyStatus.Current, root, rules) : new(OwnerPolicyStatus.Malformed);
    }

    public async Task<OwnerPolicyWrite> ReplaceOwnerPolicyAsync(IndexRoot expected, RootExclusionRules rules,
        bool confirmExpansion, IpcCredential credential, DateTimeOffset now, Func<IndexRoot, bool> overlapsStorage, CancellationToken token)
    {
        await using SqliteConnectionLease lease = await _connectionFactory.OpenWriterAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = lease.Connection.BeginTransaction(deferred: false);
        if (!await SqliteIpcAuthorizationReader.IsCurrentControlAsync(tx, credential, token).ConfigureAwait(false))
        {
            return new(OwnerPolicyStatus.Denied);
        }
        if (await GetByIdAsync(lease.Connection, tx, expected.Id, token).ConfigureAwait(false) is not { } root)
        {
            return new(OwnerPolicyStatus.NotFound);
        }
        if (root.PolicyRevision != expected.PolicyRevision || root.Path != expected.Path
            || root.VolumeIdentity != expected.VolumeIdentity || root.DirectoryIdentity != expected.DirectoryIdentity)
        {
            return new(OwnerPolicyStatus.Conflict);
        }
        if (await ReadOwnerRulesAsync(tx, root.Id, token).ConfigureAwait(false) is not { } previous)
        {
            return new(OwnerPolicyStatus.Malformed);
        }
        if (rules.IsEquivalentTo(previous))
        {
            return new(OwnerPolicyStatus.Unchanged, new(root.Id, root.PolicyRevision, previous));
        }
        if (!confirmExpansion && rules.Expands(previous))
        {
            return new(OwnerPolicyStatus.ConfirmationRequired);
        }

        bool overlaps = overlapsStorage(root);
        if (overlaps && rules.Rules.Any(rule => !previous.Contains(rule)))
        {
            return new(OwnerPolicyStatus.StorageOverlap);
        }

        ExclusionTransitions? transitions = await FindTransitionsAsync(tx, root.Id, previous, rules, token).ConfigureAwait(false);
        if (transitions is null)
        {
            return new(OwnerPolicyStatus.Limit);
        }
        await SaveExclusionsAsync(tx, root.Id, UtcTimestamp.Format(now), rules, previous, transitions, token).ConfigureAwait(false);

        long revision = checked(root.PolicyRevision + 1);
        bool eligible = !overlaps && SqliteIndexJobRepository.CanAdmitRootMarker(root);
        if (eligible && await SqliteIndexJobRepository.AdmitRootMarkerAsync(tx, root.Id, revision, now, token).ConfigureAwait(false)
            == ReconcileEnqueueOutcome.NotAdmitted)
        {
            return new(OwnerPolicyStatus.AdmissionFailed);
        }

        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return new(eligible ? OwnerPolicyStatus.Queued : OwnerPolicyStatus.Deferred, new(root.Id, revision, rules));
    }

    private static async Task<RootExclusionRules?> ReadOwnerRulesAsync(SqliteTransaction tx, long id, CancellationToken token)
    {
        try
        {
            return await ReadExclusionsAsync(tx.Connection ?? throw new InvalidOperationException("The reader is closed."), tx, id, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidDataException or FormatException)
        {
            return null;
        }
    }

    private static async Task<ExclusionTransitions?> FindTransitionsAsync(SqliteTransaction tx, long id,
        RootExclusionRules previous, RootExclusionRules replacement, CancellationToken token)
    {
        ExclusionTransitions transitions = new([], []);
        await using SqliteCommand command = (tx.Connection ?? throw new InvalidOperationException("The writer is closed.")).CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$root", id);
        SqliteParameter key = command.Parameters.Add("$key", SqliteType.Text);
        SqliteParameter after = command.Parameters.Add("$after", SqliteType.Text);
        foreach (var (path, recursive) in PlanOwnerTransitionRanges(previous, replacement))
        {
            key.Value = path;
            after.Value = string.Empty;
            if (!await ReadRangeAsync(OwnerTransitionPoint, paged: false).ConfigureAwait(false)
                || (recursive && !await ReadRangeAsync(OwnerTransitionRange, paged: true).ConfigureAwait(false)))
            {
                return null;
            }
        }
        return transitions;

        async Task<bool> ReadRangeAsync(string sql, bool paged)
        {
            command.CommandText = sql;
            int count;
            do
            {
                token.ThrowIfCancellationRequested();
                count = 0;
                string? last = null;
                await using (SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        last = reader.GetString(1);
                        count++;
                        if (reader.GetBoolean(3))
                        {
                            continue;
                        }
                        bool excluded = replacement.MatchKey(last) != ExclusionMatch.None;
                        if (excluded == reader.GetBoolean(2) || excluded == (previous.MatchKey(last) != ExclusionMatch.None))
                        {
                            continue;
                        }
                        if (transitions.Mark.Count + transitions.Reset.Count == MaximumOwnerTransitions)
                        {
                            return false;
                        }

                        (excluded ? transitions.Mark : transitions.Reset).Add(reader.GetInt64(0));
                    }
                }
                if (last is not null)
                {
                    after.Value = last;
                }
            }
            while (paged && count == TransitionPageSize);
            return true;
        }
    }

    internal static (string Key, bool Recursive)[] PlanOwnerTransitionRanges(RootExclusionRules previous, RootExclusionRules replacement)
    {
        var affected = previous.Rules.Where(rule => !replacement.Contains(rule))
            .Concat(replacement.Rules.Where(rule => !previous.Contains(rule)))
            .GroupBy(static rule => rule.PathKey, StringComparer.Ordinal)
            // A recursive match in both policies fixes coverage for the entire candidate subtree.
            .Where(group => previous.MatchKey(group.Key) != ExclusionMatch.Recursive
                || replacement.MatchKey(group.Key) != ExclusionMatch.Recursive)
            .Select(static group => (Key: group.Key, Recursive: group.Any(static rule => rule.Recursive))).ToArray();
        HashSet<string> subtrees = affected.Where(static rule => rule.Recursive).Select(static rule => rule.Key)
            .ToHashSet(StringComparer.Ordinal);
        return affected.Where(rule => !CoveredByAncestor(rule.Key)).ToArray();

        bool CoveredByAncestor(string path)
        {
            var lookup = subtrees.GetAlternateLookup<ReadOnlySpan<char>>();
            ReadOnlySpan<char> span = path;
            foreach (Range component in span.Split('\\'))
            {
                if (component.End.Value < span.Length && lookup.Contains(span[..component.End.Value]))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static string OwnerTransitionPage(string predicate) =>
        $"""
        SELECT id, path_key, indexing_status = 'excluded', is_deleted FROM file_entries
        WHERE root_id = $root AND {predicate}
        ORDER BY path_key LIMIT {TransitionPageSize};
        """;

    private static async Task ApplyTransitionsAsync(SqliteTransaction tx, ExclusionTransitions transitions, CancellationToken token)
    {
        await using SqliteCommand command = (tx.Connection ?? throw new InvalidOperationException("The writer is closed.")).CreateCommand();
        command.Transaction = tx;
        SqliteParameter ids = command.Parameters.Add("$ids", SqliteType.Text);
        await ApplyAsync(transitions.Mark, SqliteExclusionPolicy.MarkValues).ConfigureAwait(false);
        await ApplyAsync(transitions.Reset, "indexing_status = 'pending'").ConfigureAwait(false);

        async Task ApplyAsync(List<long> entries, string assignments)
        {
            command.CommandText = $"UPDATE file_entries SET {assignments} WHERE id IN (SELECT value FROM json_each($ids));";
            foreach (long[] batch in entries.Chunk(256))
            {
                token.ThrowIfCancellationRequested();
                ids.Value = JsonSerializer.Serialize(batch);
                if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != batch.Length)
                {
                    throw new InvalidDataException("The exclusion transition set changed in the writer transaction.");
                }
            }
        }
    }

    private sealed record ExclusionTransitions(List<long> Mark, List<long> Reset);
}
