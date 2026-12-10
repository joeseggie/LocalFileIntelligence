using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

public sealed partial class SqliteIndexJobRepository
{
    private const int PathPriority = 50;
    private const int InitialRetrySeconds = 30;
    private const int TerminalCooldownFloorSeconds = 60;
    private const int MaximumCooldownSeconds = 300;
    private const int MaximumRetiredDescendants = 128;
    internal static readonly string RetirementDescendants =
        $"""
        SELECT id FROM file_entries WHERE root_id = $root AND {SqliteExclusionPolicy.DescendantRange("path_key", "$key")}
        ORDER BY path_key LIMIT {MaximumRetiredDescendants + 1}
        """;
    private const string PathReady =
        """
        r.status IN ('pending', 'ready') AND r.cache_state = 'current'
        AND NOT EXISTS (SELECT 1 FROM scan_runs AS scan WHERE scan.root_id = r.id AND scan.status = 'running')
        """;
    private static readonly string PathSlotColumns =
        $"""
        j.id, j.root_id, j.expected_policy_revision, p.path_key, p.successor, p.automatic,
        p.cooldown_seconds, j.attempts, j.started_at, j.lease_until, j.next_attempt_at, j.error_message,
        {CurrentWorkPredicate("j", RetainedRootStatuses)},
        (SELECT r.scan_generation FROM index_roots AS r WHERE r.id = j.root_id AND {PathReady})
        """;

    public async Task<PathBatchOutcome> TryEnqueuePathsAsync(
        long rootId, long policyRevision, IReadOnlyList<string> keys, DateTimeOffset requestedAt, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rootId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(policyRevision);
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count is 0 or > PathRecheckLimits.BatchKeys)
        {
            throw new ArgumentException("The path batch size is invalid.", nameof(keys));
        }

        var distinct = new HashSet<string>(StringComparer.Ordinal);
        int characters = 0;
        foreach (string key in keys)
        {
            if (key is null || !IndexEntryPath.TryNormalizeKey(key, out string? normalized)
                || !string.Equals(key, normalized, StringComparison.Ordinal)
                || (characters += key.Length) > PathRecheckLimits.BatchCharacters)
            {
                throw new ArgumentException("The path batch contains an invalid key or exceeds its size limit.", nameof(keys));
            }

            distinct.Add(key);
        }

        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        IndexRoot? root = await SqliteIndexRootRepository.GetByIdAsync(writer.Connection, tx, rootId, token).ConfigureAwait(false);
        if (root is not
            {
                Enabled: true, Status: IndexRootStatus.Pending or IndexRootStatus.Ready
            or IndexRootStatus.Scanning or IndexRootStatus.Error
            } || root.PolicyRevision != policyRevision)
        {
            return PathBatchOutcome.NotAdmitted;
        }

        RootExclusionRules rules = await SqliteIndexRootRepository.ReadExclusionsAsync(writer.Connection, tx, rootId, token)
            .ConfigureAwait(false);
        if (root.Status == IndexRootStatus.Error || root.CacheState != RootCacheState.Current || distinct.Any(key =>
            IndexEntryPath.HasShortAliasComponent(key) || rules.MatchKey(key) != ExclusionMatch.None))
        {
            ReconcileEnqueueOutcome rootOutcome = await EnqueueRootMarkerAsync(tx, rootId, policyRevision, requestedAt, token)
                .ConfigureAwait(false);
            if (rootOutcome != ReconcileEnqueueOutcome.NotAdmitted)
            {
                await tx.CommitAsync(token).ConfigureAwait(false);
            }

            return rootOutcome switch
            {
                ReconcileEnqueueOutcome.Queued => PathBatchOutcome.RootQueued,
                ReconcileEnqueueOutcome.AlreadyRunning => PathBatchOutcome.RootAlreadyRunning,
                _ => PathBatchOutcome.NotAdmitted,
            };
        }

        string requested = UtcTimestamp.Format(requestedAt);
        DateTimeOffset now = _clock.GetUtcNow();
        await ExpirePacingSlotsAsync(tx, UtcTimestamp.Format(now), token).ConfigureAwait(false);
        var matches = new HashSet<long>(distinct.Count);
        var additions = new List<string>(distinct.Count);
        foreach (string key in distinct.Order(StringComparer.Ordinal))
        {
            await using SqliteCommand find = PathCommand(tx,
                "SELECT job_id FROM path_recheck_jobs WHERE root_id = $root AND path_key = $key;",
                ("$root", rootId), ("$key", key));
            if (await find.ExecuteScalarAsync(token).ConfigureAwait(false) is long id)
            {
                matches.Add(id);
            }
            else
            {
                additions.Add(key);
            }
        }

        if (!await MakeRoomForPathsAsync(tx, rootId, additions.Count, matches, now, token).ConfigureAwait(false))
        {
            return PathBatchOutcome.CapacityDeferred;
        }

        foreach (long id in matches)
        {
            await using SqliteCommand merge = PathCommand(tx,
                """
                UPDATE path_recheck_jobs
                SET successor = (SELECT status = 'running' FROM index_jobs WHERE id = $id),
                    automatic = 0, pacing_only = 0
                WHERE job_id = $id;
                """, ("$id", id));
            await merge.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        foreach (string key in additions)
        {
            await InsertPathAsync(tx, rootId, policyRevision, key, requested, requested, 0, automatic: false,
                pacingOnly: false, token).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(token).ConfigureAwait(false);
        return PathBatchOutcome.Queued;
    }

    public async Task<PathRecheckLease?> ClaimPathAsync(
        string owner, TimeSpan duration, IReadOnlyCollection<long> deferredRoots, CancellationToken token)
    {
        ValidateLeaseOwner(owner);
        ValidateLeaseDuration(duration);
        ArgumentNullException.ThrowIfNull(deferredRoots);
        if (deferredRoots.Count > IndexingConfiguration.MaximumSelectedFolders)
        {
            throw new ArgumentException("Too many deferred roots.", nameof(deferredRoots));
        }

        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        DateTimeOffset instant = _clock.GetUtcNow();
        string now = UtcTimestamp.Format(instant);
        DateTimeOffset expiry = instant.Add(duration);
        _ = await RecoverExpiredLeasesAsync(writer.Connection, tx, now, token).ConfigureAwait(false);
        await CancelStaleQueuedJobsAsync(writer.Connection, tx, now, token).ConfigureAwait(false);
        await ExpirePacingSlotsAsync(tx, now, token).ConfigureAwait(false);
        string[] deferred = Enumerable.Range(0, deferredRoots.Count).Select(i => $"$deferred{i}").ToArray();
        string deferredFilter = deferred.Length == 0 ? string.Empty : $"AND j.root_id NOT IN ({string.Join(", ", deferred)})";
        long? id = null;
        await using (SqliteCommand claim = PathCommand(tx,
            $"""
            UPDATE index_jobs
            SET status = 'running', attempts = attempts + 1, started_at = $now, completed_at = NULL,
                lease_owner = $owner, lease_until = $until
            WHERE id = (
                SELECT j.id FROM path_recheck_jobs AS p
                JOIN index_jobs AS j ON j.id = p.job_id
                JOIN index_roots AS r ON r.id = j.root_id
                WHERE j.status = 'queued' AND j.next_attempt_at <= $now AND p.pacing_only = 0
                  AND {PathReady} AND {ClaimableJobPredicate} {deferredFilter}
                ORDER BY j.priority DESC, j.next_attempt_at, j.created_at, j.id LIMIT 1
            )
            RETURNING id;
            """, ("$now", now), ("$owner", owner), ("$until", UtcTimestamp.Format(expiry))))
        {
            int index = 0;
            foreach (long root in deferredRoots)
            {
                claim.Parameters.AddWithValue(deferred[index++], root);
            }

            id = await claim.ExecuteScalarAsync(token).ConfigureAwait(false) as long?;
        }

        PathRecheckLease? result = null;
        if (id is { } claimed)
        {
            await using SqliteCommand command = PathCommand(tx,
                """
                SELECT j.root_id, j.expected_policy_revision, p.path_key, j.attempts FROM index_jobs AS j
                JOIN path_recheck_jobs AS p ON p.job_id = j.id WHERE j.id = $id;
                """, ("$id", claimed));
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                throw new InvalidDataException("The claimed path job has no payload.");
            }

            result = new(claimed, reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), owner, reader.GetInt32(3),
                UtcTimestamp.Parse(UtcTimestamp.Format(expiry)));
        }

        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(token).ConfigureAwait(false);
        return result;
    }

    public async Task<PathRecheckContext?> ReadPathContextAsync(PathRecheckLease lease, CancellationToken token)
    {
        await using SqliteConnectionLease reader = await _connectionFactory.OpenReaderAsync(token).ConfigureAwait(false);
        SqliteConnection connection = reader.Connection;
        await using SqliteTransaction tx = connection.BeginTransaction(deferred: true);
        PathSlot? slot = await ReadOwnedPathAsync(tx, lease, _clock.GetUtcNow(), token).ConfigureAwait(false);
        if (slot is not { Retained: true, Generation: { } generation })
        {
            return null;
        }

        IndexRoot root = await SqliteIndexRootRepository.GetByIdAsync(connection, tx, slot.RootId, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The path job has no registered root.");
        RootExclusionRules rules = await SqliteIndexRootRepository.ReadExclusionsAsync(connection, tx, slot.RootId, token)
            .ConfigureAwait(false);
        FileEntry? entry = await SqliteFileEntryRepository.GetByPathKeyAsync(connection, tx, slot.RootId, slot.Key, token)
            .ConfigureAwait(false);
        return entry is { IndexingStatus: FileEntryIndexingStatus.Excluded }
            ? null : new(root, new(root.Id, slot.Policy, rules), generation, entry);
    }

    public async Task<bool> IsPathCurrentAsync(PathRecheckLease lease, PathRecheckContext context, CancellationToken token)
    {
        await using SqliteConnectionLease reader = await _connectionFactory.OpenReaderAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = reader.Connection.BeginTransaction(deferred: true);
        PathSlot? slot = await ReadOwnedPathAsync(tx, lease, _clock.GetUtcNow(), token).ConfigureAwait(false);
        return slot is not null && await ContextMatchesAsync(tx, slot, context, token).ConfigureAwait(false);
    }

    public async Task<PathObservationGate> CheckPathObservationAsync(
        PathRecheckLease lease, PathRecheckContext context, VerifiedPathObservation observation, CancellationToken token)
    {
        await using SqliteConnectionLease reader = await _connectionFactory.OpenReaderAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = reader.Connection.BeginTransaction(deferred: true);
        PathSlot? slot = await ReadOwnedPathAsync(tx, lease, _clock.GetUtcNow(), token).ConfigureAwait(false);
        if (slot is null || !await ContextMatchesAsync(tx, slot, context, token).ConfigureAwait(false))
        {
            return PathObservationGate.Stale;
        }

        return await CheckObservationAsync(tx, slot, context, observation, token).ConfigureAwait(false);
    }

    public async Task<PathJobSettlement> SettlePathAsync(
        PathRecheckLease lease, PathRecheckContext? context, PathRecheckResult result, CancellationToken token)
    {
        if (!Enum.IsDefined(result.Outcome)
            || result.Outcome is PathJobOutcome.LeaseLost or PathJobOutcome.StorageUnavailable or PathJobOutcome.PathAbsent
            || Publishes(result.Outcome) != (result.Observation is not null)
            || (result.Outcome == PathJobOutcome.HashVerified) != (result.Sha256 is not null)
            || (result.Outcome == PathJobOutcome.PathTombstoned) != (result.Absence is not null))
        {
            throw new ArgumentException("Invalid path job result.", nameof(result));
        }

        await using SqliteConnectionLease writer = await _connectionFactory.OpenWriterAsync(token).ConfigureAwait(false);
        await using SqliteTransaction tx = writer.Connection.BeginTransaction(deferred: false);
        PathSlot? slot = await ReadOwnedPathAsync(tx, lease, _clock.GetUtcNow(), token).ConfigureAwait(false);
        if (slot is null)
        {
            return new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled);
        }

        PathJobOutcome outcome = result.Outcome;
        if (!slot.Retained || (outcome != PathJobOutcome.JobStale
            && (context is not null
                ? !await ContextMatchesAsync(tx, slot, context, token).ConfigureAwait(false)
                : outcome is not (PathJobOutcome.Stopped or PathJobOutcome.JobDeadline or PathJobOutcome.StorageBusy)
                    || slot.Generation is null)))
        {
            outcome = PathJobOutcome.JobStale;
        }

        if (Publishes(outcome) && result.Observation is { } observation && context is not null)
        {
            PathObservationGate gate = await CheckObservationAsync(tx, slot, context, observation, token).ConfigureAwait(false);
            if (gate == PathObservationGate.Reconcile)
            {
                outcome = PathJobOutcome.RootRecheckRequired;
            }
            else if (outcome == PathJobOutcome.HashCurrent && gate != PathObservationGate.CurrentDigest)
            {
                outcome = PathJobOutcome.JobStale;
            }
            else
            {
                await SqliteFileEntryRepository.PublishPathObservationAsync(writer.Connection, tx, slot.RootId,
                    context.Generation, context.Entry, observation.File, result.Sha256, _clock.GetUtcNow(), token)
                    .ConfigureAwait(false);
            }
        }
        else if (outcome == PathJobOutcome.PathTombstoned && result.Absence is { } absence && context is not null)
        {
            outcome = await RetireAbsentPathAsync(tx, slot, context, absence, _clock.GetUtcNow(), token).ConfigureAwait(false);
        }

        bool unstable = outcome is PathJobOutcome.HashRecent or PathJobOutcome.HashDeferred or PathJobOutcome.FileChanged;
        bool followUp = unstable && !slot.Automatic;
        if (outcome == PathJobOutcome.RootRecheckRequired
            || (outcome == PathJobOutcome.FileChanged && !followUp && !slot.Successor))
        {
            const string marker = "path_root_marker";
            tx.Save(marker);
            if (await EnqueueRootMarkerAsync(tx, slot.RootId, slot.Policy, _clock.GetUtcNow(), token).ConfigureAwait(false)
                != ReconcileEnqueueOutcome.Queued)
            {
                tx.Rollback(marker);
                outcome = PathJobOutcome.ReconciliationDeferred;
            }

            tx.Release(marker);
        }

        DateTimeOffset settledAt = _clock.GetUtcNow();
        string now = UtcTimestamp.Format(settledAt);
        if (string.CompareOrdinal(now, slot.StartedAt) < 0 || string.CompareOrdinal(now, slot.LeaseUntil) >= 0)
        {
            return new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled);
        }

        int cooldown = outcome switch
        {
            PathJobOutcome.HashVerified or PathJobOutcome.HashCurrent or PathJobOutcome.PathTombstoned or PathJobOutcome.PathAbsent => 0,
            _ when unstable => slot.Cooldown == 0 ? 5 : Math.Min(slot.Cooldown * 2, MaximumCooldownSeconds),
            _ => slot.Cooldown,
        };
        PathJobDisposition disposition = GetDisposition(outcome, slot.Attempts);
        string code = PathJobDiagnostics.Code(outcome);
        if (disposition == PathJobDisposition.RetryScheduled)
        {
            int delay = Math.Max(cooldown, slot.Attempts == 1 ? InitialRetrySeconds : InitialRetrySeconds * 2);
            string due = UtcTimestamp.Format(settledAt.AddSeconds(delay));
            await RequeuePathAsync(tx, slot, due, cooldown, code, token).ConfigureAwait(false);
        }
        else
        {
            await FinishPathAsync(tx, slot.Id, now, disposition, code, token).ConfigureAwait(false);
            if (outcome == PathJobOutcome.Stopped)
            {
                await InsertPathAsync(tx, slot.RootId, slot.Policy, slot.Key, now, slot.NextAttemptAt, cooldown,
                    automatic: !slot.Successor && slot.Automatic, pacingOnly: false, token,
                    attempts: slot.Attempts - 1, error: slot.Error).ConfigureAwait(false);
            }
            else if (disposition == PathJobDisposition.Failed)
            {
                cooldown = TerminalCooldown(slot.Cooldown);
                string due = UtcTimestamp.Format(settledAt.AddSeconds(cooldown));
                await InsertPathAsync(tx, slot.RootId, slot.Policy, slot.Key, now, due, cooldown,
                    automatic: false, pacingOnly: !slot.Successor, token, error: slot.Successor ? null : code)
                    .ConfigureAwait(false);
            }
            else if (disposition == PathJobDisposition.Completed
                || (outcome == PathJobOutcome.JobStale && slot.Retained && slot.Successor))
            {
                bool demand = slot.Successor || followUp;
                if (demand || (cooldown > 0 && (unstable || Publishes(outcome))))
                {
                    string due = UtcTimestamp.Format(settledAt.AddSeconds(cooldown));
                    await InsertPathAsync(tx, slot.RootId, slot.Policy, slot.Key, now, due, cooldown,
                        automatic: !slot.Successor && followUp, pacingOnly: !demand, token).ConfigureAwait(false);
                }
            }
        }

        token.ThrowIfCancellationRequested();
        string commitAt = UtcTimestamp.Format(_clock.GetUtcNow());
        if (string.CompareOrdinal(commitAt, slot.StartedAt) < 0 || string.CompareOrdinal(commitAt, slot.LeaseUntil) >= 0)
        {
            return new(PathJobOutcome.LeaseLost, PathJobDisposition.NotSettled);
        }

        await tx.CommitAsync(token).ConfigureAwait(false);
        return new(outcome, disposition);
    }

    private static PathJobDisposition GetDisposition(PathJobOutcome outcome, int attempts) => outcome switch
    {
        PathJobOutcome.HashVerified or PathJobOutcome.HashCurrent or PathJobOutcome.HashRecent or PathJobOutcome.HashDeferred
            or PathJobOutcome.FileChanged or PathJobOutcome.RootRecheckRequired
            or PathJobOutcome.PathTombstoned or PathJobOutcome.PathAbsent => PathJobDisposition.Completed,
        PathJobOutcome.JobStale or PathJobOutcome.Stopped => PathJobDisposition.Cancelled,
        PathJobOutcome.PathBusy or PathJobOutcome.HashBusy or PathJobOutcome.RootUnavailable or PathJobOutcome.RootUnverified
            or PathJobOutcome.JobDeadline or PathJobOutcome.ReconciliationDeferred or PathJobOutcome.StorageBusy
            => attempts < MaximumAttempts ? PathJobDisposition.RetryScheduled : PathJobDisposition.Failed,
        PathJobOutcome.RootAccessDenied or PathJobOutcome.PathAccessDenied or PathJobOutcome.PathInvalidMetadata
            or PathJobOutcome.PathUnsafe or PathJobOutcome.HashReadFailed or PathJobOutcome.NativeIoFailed
            or PathJobOutcome.NativeProtocolError => PathJobDisposition.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    private static int TerminalCooldown(int cooldown) =>
        Math.Clamp(cooldown * 2, TerminalCooldownFloorSeconds, MaximumCooldownSeconds);

    private static bool Publishes(PathJobOutcome result) => result is PathJobOutcome.HashVerified or PathJobOutcome.HashCurrent
        or PathJobOutcome.HashRecent or PathJobOutcome.HashDeferred or PathJobOutcome.HashBusy or PathJobOutcome.HashReadFailed;

    private static async Task<PathObservationGate> CheckObservationAsync(
        SqliteTransaction tx, PathSlot slot, PathRecheckContext context, VerifiedPathObservation observation, CancellationToken token)
    {
        VerifiedRootMetadata file = observation.File;
        if (file.RootId != slot.RootId || file.PolicyRevision != slot.Policy || file.EntryType != IndexEntryType.File
            || file.NtfsChangeTimeTicks is null || IndexEntryPath.NormalizeKey(file.RelativePath) != slot.Key)
        {
            throw new ArgumentException("The verified observation does not match the leased key.", nameof(observation));
        }

        if (context.Entry is { IsDeleted: false, EntryType: IndexEntryType.Directory })
        {
            return PathObservationGate.Reconcile;
        }

        if (!await CheckAncestorsAsync(tx, slot.RootId, context.Exclusions, slot.Key, observation.Ancestors, token)
            .ConfigureAwait(false))
        {
            return PathObservationGate.Reconcile;
        }

        return context.Entry is { Sha256: not null } existing && SqliteFileEntryRepository.IsSamePathObservation(existing, file)
            ? PathObservationGate.CurrentDigest : PathObservationGate.Eligible;
    }

    private static async Task<bool> CheckAncestorsAsync(SqliteTransaction tx, long rootId, RootExclusionSnapshot exclusions,
        string key, IReadOnlyList<VerifiedPathAncestor> ancestors, CancellationToken token)
    {
        int index = 0;
        for (int separator = key.IndexOf('\\'); separator >= 0; separator = key.IndexOf('\\', separator + 1))
        {
            string ancestorKey = key[..separator];
            if (index >= ancestors.Count || ancestors[index++] is not { } ancestor
                || ancestor.PathKey != ancestorKey)
            {
                throw new ArgumentException("The verified ancestor chain does not match the path.", nameof(ancestors));
            }

            if (exclusions.Rules.MatchOwnKey(ancestorKey) == ExclusionMatch.Exact)
            {
                continue;
            }

            FileEntry? row = await SqliteFileEntryRepository.GetByPathKeyAsync(PathConnection(tx), tx, rootId, ancestorKey, token)
                .ConfigureAwait(false);
            if (row is not { EntryType: IndexEntryType.Directory, IsDeleted: false }
                || row.IndexingStatus == FileEntryIndexingStatus.Excluded || row.VolumeFileIdentity != ancestor.VolumeFileIdentity)
            {
                return false;
            }
        }

        if (ancestors.Count != index)
        {
            throw new ArgumentException("The verified ancestor chain does not match the path.", nameof(ancestors));
        }

        return true;
    }

    private static async Task<PathJobOutcome> RetireAbsentPathAsync(SqliteTransaction tx, PathSlot slot,
        PathRecheckContext context, VerifiedPathAbsence absence, DateTimeOffset deletedAt, CancellationToken token)
    {
        if (absence.RootId != slot.RootId || absence.PolicyRevision != slot.Policy || absence.PathKey != slot.Key
            || !IndexEntryPath.TryNormalizeKey(absence.MissingRelativePath, out string? missingKey)
            || (missingKey != slot.Key && !slot.Key.StartsWith(missingKey + "\\", StringComparison.Ordinal)))
        {
            throw new ArgumentException("The verified absence does not match the leased key.", nameof(absence));
        }

        if (context.Entry is not { } entry
            || context.Exclusions.Rules.MatchKey(missingKey) != ExclusionMatch.None
            || !await CheckAncestorsAsync(tx, slot.RootId, context.Exclusions, missingKey, absence.Ancestors, token)
                .ConfigureAwait(false))
        {
            return PathJobOutcome.RootRecheckRequired;
        }

        if (missingKey == slot.Key)
        {
            if (entry.RelativePath != absence.MissingRelativePath)
            {
                return PathJobOutcome.RootRecheckRequired;
            }
        }
        else
        {
            FileEntry? missing = await SqliteFileEntryRepository.GetByPathKeyAsync(PathConnection(tx), tx, slot.RootId, missingKey, token)
                .ConfigureAwait(false);
            if (!entry.IsDeleted || missing is not { IsDeleted: true, EntryType: IndexEntryType.Directory }
                || missing.RelativePath != absence.MissingRelativePath
                || !entry.RelativePath.StartsWith(missing.RelativePath + "\\", StringComparison.Ordinal))
            {
                return PathJobOutcome.RootRecheckRequired;
            }
        }

        string descendants = entry.EntryType == IndexEntryType.Directory || entry.IsDeleted
            ? $"UNION ALL SELECT id FROM ({RetirementDescendants})" : "";
        List<long> eligible = [];
        int textUnits = 0;
        int rows = 0;
        await using (SqliteCommand command = PathCommand(tx,
            $"""
            WITH candidates AS MATERIALIZED (
                SELECT id FROM file_entries WHERE root_id = $root AND path_key = $key
                {descendants}
            )
            SELECT f.id, f.is_deleted, f.indexing_status <> 'excluded' AND NOT {SqliteExclusionPolicy.Matches("f.root_id", "f.path_key")},
                   COALESCE(c.content_length, 0)
            FROM candidates JOIN file_entries f ON f.id = candidates.id
            LEFT JOIN file_contents c ON c.file_id = f.id;
            """, ("$root", slot.RootId), ("$key", slot.Key)))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (++rows > MaximumRetiredDescendants + 1)
                {
                    return PathJobOutcome.RootRecheckRequired;
                }

                if (reader.GetBoolean(1))
                {
                    continue;
                }

                if (entry.IsDeleted)
                {
                    return PathJobOutcome.RootRecheckRequired;
                }

                if (reader.GetBoolean(2))
                {
                    textUnits += reader.GetInt32(3);
                    if (textUnits > SqliteFileEntryRepository.MaximumRetirementText)
                    {
                        return PathJobOutcome.RootRecheckRequired;
                    }

                    eligible.Add(reader.GetInt64(0));
                }
            }
        }

        if (entry.IsDeleted)
        {
            return PathJobOutcome.PathAbsent;
        }

        if (eligible.Count == 0)
        {
            return PathJobOutcome.RootRecheckRequired;
        }

        await SqliteFileEntryRepository.TombstoneRowsAsync(tx, slot.RootId, eligible, deletedAt, token).ConfigureAwait(false);
        return PathJobOutcome.PathTombstoned;
    }

    private static async Task<bool> ContextMatchesAsync(SqliteTransaction tx, PathSlot slot, PathRecheckContext context,
        CancellationToken token)
    {
        if (!slot.Retained || context.Root.Id != slot.RootId || context.Root.PolicyRevision != slot.Policy
            || context.Generation != slot.Generation)
        {
            return false;
        }

        FileEntry? current = await SqliteFileEntryRepository.GetByPathKeyAsync(PathConnection(tx), tx, slot.RootId, slot.Key, token)
            .ConfigureAwait(false);
        return current is not { IndexingStatus: FileEntryIndexingStatus.Excluded }
            && current?.Id == context.Entry?.Id && current?.Revision == context.Entry?.Revision;
    }

    private static async Task<PathSlot?> ReadOwnedPathAsync(
        SqliteTransaction tx, PathRecheckLease lease, DateTimeOffset now, CancellationToken token)
    {
        await using SqliteCommand command = PathCommand(tx,
            $"""
            SELECT {PathSlotColumns} FROM path_recheck_jobs AS p JOIN index_jobs AS j ON j.id = p.job_id
            WHERE j.id = $id AND j.root_id = $root AND j.expected_policy_revision = $policy AND p.path_key = $key
              AND j.status = 'running' AND j.lease_owner = $owner AND j.attempts = $attempt
              AND j.started_at <= $now AND j.lease_until > $now;
            """, ("$id", lease.Id), ("$root", lease.RootId), ("$policy", lease.PolicyRevision), ("$key", lease.PathKey),
            ("$owner", lease.Owner), ("$attempt", lease.Attempt), ("$now", UtcTimestamp.Format(now)));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadSlot(reader) : null;
    }

    private static async Task<int> RecoverExpiredPathsAsync(SqliteTransaction tx, string now, CancellationToken token)
    {
        List<PathSlot> expired = [];
        await using (SqliteCommand command = PathCommand(tx,
            $"""
            SELECT {PathSlotColumns} FROM path_recheck_jobs AS p JOIN index_jobs AS j ON j.id = p.job_id
            WHERE j.status = 'running' AND j.lease_until <= $now
            LIMIT {PathRecheckLimits.TotalSlots + 1};
            """, ("$now", now)))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                expired.Add(ReadSlot(reader));
            }
        }

        if (expired.Count > PathRecheckLimits.TotalSlots)
        {
            throw new InvalidDataException("The leased path queue exceeds its limit.");
        }

        foreach (PathSlot slot in expired)
        {
            if (slot.Retained && slot.Attempts < MaximumAttempts)
            {
                await RequeuePathAsync(tx, slot, now, slot.Cooldown, error: null, token).ConfigureAwait(false);
            }
            else
            {
                bool current = slot.Retained;
                await FinishPathAsync(tx, slot.Id, now, current ? PathJobDisposition.Failed : PathJobDisposition.Cancelled,
                    current ? LeaseExpiredError : PathJobDiagnostics.Code(PathJobOutcome.JobStale), token).ConfigureAwait(false);
                if (current && slot.Successor)
                {
                    int cooldown = TerminalCooldown(slot.Cooldown);
                    string due = UtcTimestamp.Format(UtcTimestamp.Parse(now).AddSeconds(cooldown));
                    await InsertPathAsync(tx, slot.RootId, slot.Policy, slot.Key, now, due, cooldown,
                        automatic: false, pacingOnly: false, token).ConfigureAwait(false);
                }
            }
        }

        return expired.Count;
    }

    private static async Task<ReconcileEnqueueOutcome> EnqueueRootMarkerAsync(
        SqliteTransaction tx, long rootId, long policy, DateTimeOffset now, CancellationToken token) =>
        ReconcileOutcome(await EnqueueCoreAsync(PathConnection(tx), tx,
            new(rootId, null, IndexJobType.Reconcile, IRootReconciliationScheduler.DedupeKey, PathPriority, now, now, null, policy),
            forRootReconciliation: true, token).ConfigureAwait(false));

    private static async Task InsertPathAsync(SqliteTransaction tx, long rootId, long policy, string key, string now,
        string due, int cooldown, bool automatic, bool pacingOnly, CancellationToken token, int attempts = 0, string? error = null)
    {
        await using SqliteCommand insert = PathCommand(tx,
            """
            INSERT INTO index_jobs (root_id, job_type, dedupe_key, status, priority, created_at, next_attempt_at,
                                    expected_policy_revision, attempts, error_message)
            VALUES ($root, 'reconcile', $opaque, 'queued', $priority, $now, $due, $policy, $attempts, $error) RETURNING id;
            """, ("$root", rootId), ("$opaque", Guid.NewGuid().ToString("N")), ("$priority", PathPriority),
            ("$now", now), ("$due", due), ("$policy", policy), ("$attempts", attempts), ("$error", error));
        if (await insert.ExecuteScalarAsync(token).ConfigureAwait(false) is not long id)
        {
            throw new InvalidDataException("The path job could not be inserted.");
        }

        await using SqliteCommand payload = PathCommand(tx,
            """
            INSERT INTO path_recheck_jobs (job_id, root_id, path_key, cooldown_seconds, automatic, pacing_only)
            VALUES ($id, $root, $key, $cooldown, $automatic, $pacing);
            """, ("$id", id), ("$root", rootId), ("$key", key), ("$cooldown", cooldown), ("$automatic", automatic),
            ("$pacing", pacingOnly));
        await payload.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static async Task RequeuePathAsync(
        SqliteTransaction tx, PathSlot slot, string due, int cooldown, string? error, CancellationToken token)
    {
        await using SqliteCommand command = PathCommand(tx,
            """
            UPDATE index_jobs SET status = 'queued', completed_at = NULL, next_attempt_at = $due,
                lease_owner = NULL, lease_until = NULL, error_message = COALESCE($error, error_message)
            WHERE id = $id AND status = 'running';
            """, ("$id", slot.Id), ("$due", due), ("$error", error));
        await RequirePathTransitionAsync(command, token).ConfigureAwait(false);
        await using SqliteCommand payload = PathCommand(tx,
            "UPDATE path_recheck_jobs SET successor = 0, cooldown_seconds = $cooldown WHERE job_id = $id;",
            ("$id", slot.Id), ("$cooldown", cooldown));
        await RequirePathTransitionAsync(payload, token).ConfigureAwait(false);
    }

    private static async Task FinishPathAsync(SqliteTransaction tx, long id, string now, PathJobDisposition disposition,
        string error, CancellationToken token)
    {
        string status = disposition switch
        {
            PathJobDisposition.Completed => "completed",
            PathJobDisposition.Failed => "failed",
            PathJobDisposition.Cancelled => "cancelled",
            _ => throw new ArgumentOutOfRangeException(nameof(disposition)),
        };
        await using SqliteCommand command = PathCommand(tx,
            """
            UPDATE index_jobs SET status = $status, completed_at = $now, error_message = $error,
                lease_owner = NULL, lease_until = NULL WHERE id = $id AND status = 'running';
            """, ("$id", id), ("$now", now), ("$status", status), ("$error", error));
        await RequirePathTransitionAsync(command, token).ConfigureAwait(false);
    }

    private static async Task RequirePathTransitionAsync(SqliteCommand command, CancellationToken token)
    {
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidDataException("The path job transition did not affect exactly one row.");
        }
    }

    private static async Task<bool> MakeRoomForPathsAsync(SqliteTransaction tx, long rootId, int additions,
        HashSet<long> matches, DateTimeOffset now, CancellationToken token)
    {
        long rootExcess;
        long needed;
        await using (SqliteCommand count = PathCommand(tx,
            "SELECT count(*), count(CASE WHEN root_id = $root THEN 1 END) FROM path_recheck_jobs;", ("$root", rootId)))
        await using (SqliteDataReader reader = await count.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
            {
                throw new InvalidDataException("Path queue counts are unavailable.");
            }

            rootExcess = reader.GetInt64(1) + additions - PathRecheckLimits.SlotsPerRoot;
            long totalExcess = reader.GetInt64(0) + additions - PathRecheckLimits.TotalSlots;
            needed = Math.Max(rootExcess, totalExcess);
        }

        if (needed <= 0)
        {
            return true;
        }

        if (needed > additions)
        {
            return false;
        }

        List<long> evictions = [];
        int local = 0;
        // Among pacing-only slots, only failure reservations carry an error code. Protect their first minute.
        await using (SqliteCommand candidate = PathCommand(tx,
            """
            SELECT j.id, j.root_id FROM path_recheck_jobs AS p JOIN index_jobs AS j ON j.id = p.job_id
            WHERE p.pacing_only = 1 AND j.status = 'queued' AND j.error_message IS NOT NULL AND j.created_at <= $cutoff
            ORDER BY (j.root_id = $root) DESC, j.created_at, j.id LIMIT $limit;
            """, ("$root", rootId), ("$cutoff", UtcTimestamp.Format(now.AddSeconds(-TerminalCooldownFloorSeconds))),
            ("$limit", needed + matches.Count)))
        await using (SqliteDataReader reader = await candidate.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (evictions.Count < needed && await reader.ReadAsync(token).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                if (matches.Contains(id))
                {
                    continue;
                }

                evictions.Add(id);
                if (reader.GetInt64(1) == rootId)
                {
                    local++;
                }
            }
        }

        if (evictions.Count < needed || local < rootExcess)
        {
            return false;
        }

        await using SqliteCommand delete = PathCommand(tx, "DELETE FROM index_jobs WHERE id = $id;");
        SqliteParameter parameter = delete.Parameters.Add("$id", SqliteType.Integer);
        foreach (long id in evictions)
        {
            parameter.Value = id;
            await RequirePathTransitionAsync(delete, token).ConfigureAwait(false);
        }

        return true;
    }

    private static async Task ExpirePacingSlotsAsync(SqliteTransaction tx, string now, CancellationToken token)
    {
        await using SqliteCommand command = PathCommand(tx,
            """
            DELETE FROM index_jobs WHERE status = 'queued' AND next_attempt_at <= $now
              AND id IN (SELECT job_id FROM path_recheck_jobs WHERE pacing_only = 1);
            """, ("$now", now));
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static SqliteCommand PathCommand(SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = PathConnection(tx).CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static SqliteConnection PathConnection(SqliteTransaction tx) =>
        tx.Connection ?? throw new InvalidOperationException("The path job transaction is closed.");

    private static PathSlot ReadSlot(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetBoolean(4),
            reader.GetBoolean(5), reader.GetInt32(6), reader.GetInt32(7), reader.GetString(8), reader.GetString(9),
            reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.GetBoolean(12), reader.IsDBNull(13) ? null : reader.GetInt64(13));

    private sealed record PathSlot(long Id, long RootId, long Policy, string Key, bool Successor, bool Automatic,
        int Cooldown, int Attempts, string StartedAt, string LeaseUntil, string NextAttemptAt, string? Error,
        bool Retained, long? Generation);
}
