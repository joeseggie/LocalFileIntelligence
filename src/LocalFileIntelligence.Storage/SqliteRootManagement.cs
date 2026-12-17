using LocalFileIntelligence.Application.Persistence;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalFileIntelligence.Storage;

internal abstract record RootMutation(long Id)
{
    internal sealed record Enroll(IndexRootRegistration Registration) : RootMutation(0);
    internal sealed record SetEnabled(long RootId, bool Enabled, IndexRoot? Verified) : RootMutation(RootId);
    internal sealed record Remove(long RootId) : RootMutation(RootId);
    internal sealed record Reindex(long RootId, IndexRoot Verified) : RootMutation(RootId);
}

internal enum RootMutationRejection { Busy, Denied, NotFound, Disabled, StateConflict, Overlap, Limit }

internal readonly record struct RootMutationResult(
    IndexRoot? Root = null, bool Changed = false, RootMutationRejection? Rejection = null);

internal enum RootWriteStage { BeforeWriter, WriterAcquired, BeforeDml, AfterDml, Committing, AfterCommit }

internal sealed class SqliteRootManagement(SqliteConnectionFactory factory, TimeProvider clock, TimeProvider admissionClock,
    Func<RootWriteStage, CancellationToken, Task>? checkpoint = null)
{
    private const int BeginTimeoutSeconds = 1;
    // Admission gets half the remaining request time; leave time for retry granularity and the reply.
    private static readonly TimeSpan MinimumBeginBudget = TimeSpan.FromSeconds(BeginTimeoutSeconds + 0.5) / 2;

    internal async Task<T> ApplyAsync<T>(IpcCredential credential, RootMutation mutation, Func<TimeSpan> admissionBudget,
        Func<RootMutationResult, T> project, Action enteringCommit, Action<RootMutationResult> committed,
        CancellationToken token)
    {
        if (checkpoint is not null)
        {
            await checkpoint(RootWriteStage.BeforeWriter, token).ConfigureAwait(false);
        }

        SqliteConnectionLease writer;
        using (CancellationTokenSource wait = new(admissionBudget(), admissionClock))
        using (CancellationTokenSource admission = CancellationTokenSource.CreateLinkedTokenSource(wait.Token, token))
        {
            try
            {
                writer = await factory.OpenWriterAsync(admission.Token).ConfigureAwait(false);
                if (wait.IsCancellationRequested)
                {
                    await writer.DisposeAsync().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return project(new(Rejection: RootMutationRejection.Busy));
                }
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return project(new(Rejection: RootMutationRejection.Busy));
            }
            catch (SqliteException error) when (IsContended(error))
            {
                return project(new(Rejection: RootMutationRejection.Busy));
            }
        }

        await using (writer.ConfigureAwait(false))
        {
            if (checkpoint is not null)
            {
                await checkpoint(RootWriteStage.WriterAcquired, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (admissionBudget() < MinimumBeginBudget)
            {
                return project(new(Rejection: RootMutationRejection.Busy));
            }

            SqliteTransaction transaction;
            SqliteConnection connection = writer.Connection;
            sqlite3 handle = connection.Handle ?? throw new InvalidOperationException("The writer is not open.");
            int defaultTimeout = connection.DefaultTimeout;
            // A native busy handler can block a call before the provider checks its managed timeout.
            SqliteException.ThrowExceptionForRC(raw.sqlite3_busy_timeout(handle, 0), handle);
            try
            {
                connection.DefaultTimeout = BeginTimeoutSeconds;
                transaction = connection.BeginTransaction(deferred: false);
            }
            catch (SqliteException error) when (IsContended(error))
            {
                token.ThrowIfCancellationRequested();
                return project(new(Rejection: RootMutationRejection.Busy));
            }
            finally
            {
                connection.DefaultTimeout = defaultTimeout;
                SqliteException.ThrowExceptionForRC(
                    raw.sqlite3_busy_timeout(handle, SqliteConnectionFactory.BusyTimeoutMilliseconds), handle);
            }

            await using (transaction.ConfigureAwait(false))
            {
                if (!await SqliteIpcAuthorizationReader.IsCurrentControlAsync(transaction, credential, token).ConfigureAwait(false))
                {
                    return project(new(Rejection: RootMutationRejection.Denied));
                }

                RootMutationResult result = await StageAsync(transaction, mutation, token).ConfigureAwait(false);
                if (!result.Changed)
                {
                    return project(result);
                }

                if (checkpoint is not null)
                {
                    await checkpoint(RootWriteStage.AfterDml, CancellationToken.None).ConfigureAwait(false);
                }

                T reply = project(result);
                enteringCommit();
                if (checkpoint is not null)
                {
                    await checkpoint(RootWriteStage.Committing, CancellationToken.None).ConfigureAwait(false);
                }

                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                committed(result);
                if (checkpoint is not null)
                {
                    await checkpoint(RootWriteStage.AfterCommit, CancellationToken.None).ConfigureAwait(false);
                }

                return reply;
            }
        }
    }

    internal static RootMutationRejection? ReindexRejection(IndexRoot? root) => root switch
    {
        null => RootMutationRejection.NotFound,
        { Enabled: false } => RootMutationRejection.Disabled,
        { Status: IndexRootStatus.Pending or IndexRootStatus.Scanning or IndexRootStatus.Ready or IndexRootStatus.Error } => null,
        _ => RootMutationRejection.StateConflict,
    };

    private async Task<RootMutationResult> StageAsync(
        SqliteTransaction tx, RootMutation mutation, CancellationToken token)
    {
        if (mutation is RootMutation.Enroll enroll)
        {
            IndexRootRegistration registration = SqliteIndexRootRepository.NormalizeRegistration(enroll.Registration);
            RootSelection selection = await SqliteIndexRootRepository.CheckSelectionAsync(tx, registration, token).ConfigureAwait(false);
            if (selection.Failure is { } failure)
            {
                return new(Rejection: failure == RootSelectionFailure.Limit ? RootMutationRejection.Limit : RootMutationRejection.Overlap);
            }

            if (selection.Existing is { } existing)
            {
                return new(existing);
            }

            await BeforeFirstDmlAsync(token).ConfigureAwait(false);
            return new(await SqliteIndexRootRepository.InsertAsync(tx, registration, CancellationToken.None).ConfigureAwait(false), Changed: true);
        }

        SqliteConnection connection = tx.Connection ?? throw new InvalidOperationException("The writer is not open.");
        IndexRoot? current = await SqliteIndexRootRepository.GetByIdAsync(connection, tx, mutation.Id, token).ConfigureAwait(false);
        if (current is null)
        {
            return new(Rejection: RootMutationRejection.NotFound);
        }

        DateTimeOffset now = clock.GetUtcNow();
        switch (mutation)
        {
            case RootMutation.SetEnabled set:
                if (current.Enabled == set.Enabled)
                {
                    return new(current);
                }

                if (set.Enabled && !SamePolicyAndBinding(current, set.Verified))
                {
                    return new(Rejection: RootMutationRejection.StateConflict);
                }

                IndexRootStatus status = current.Status == IndexRootStatus.Paused ? IndexRootStatus.Paused : IndexRootStatus.Pending;
                await BeforeFirstDmlAsync(token).ConfigureAwait(false);
                IndexRoot updated = await SqliteIndexRootRepository.WriteStateAsync(tx, current.Id, set.Enabled, status,
                    now, CancellationToken.None).ConfigureAwait(false);
                if (updated is { Enabled: true, Status: IndexRootStatus.Pending })
                {
                    await SqliteIndexJobRepository.QueueOwnerMarkerAsync(tx, updated, now, CancellationToken.None).ConfigureAwait(false);
                }

                return new(updated, Changed: true);
            case RootMutation.Remove:
                await BeforeFirstDmlAsync(token).ConfigureAwait(false);
                if (!await SqliteIndexRootRepository.DeleteAsync(connection, tx, current.Id, CancellationToken.None).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("The guarded root removal did not delete the registration.");
                }

                return new(current, Changed: true);
            case RootMutation.Reindex reindex:
                if (ReindexRejection(current) is { } rejection)
                {
                    return new(Rejection: rejection);
                }

                if (!SamePolicyAndBinding(current, reindex.Verified))
                {
                    return new(Rejection: RootMutationRejection.StateConflict);
                }

                if (await SqliteIndexJobRepository.HasActiveMarkerAsync(tx, current, token).ConfigureAwait(false))
                {
                    return new(current);
                }

                await BeforeFirstDmlAsync(token).ConfigureAwait(false);
                await SqliteIndexJobRepository.QueueOwnerMarkerAsync(tx, current, now, CancellationToken.None).ConfigureAwait(false);
                return new(current, Changed: true);
            default:
                throw new InvalidOperationException("Unexpected root mutation.");
        }
    }

    private async Task BeforeFirstDmlAsync(CancellationToken token)
    {
        if (checkpoint is not null)
        {
            await checkpoint(RootWriteStage.BeforeDml, token).ConfigureAwait(false);
        }

        // Triggers and cascades must be able to finish even if the client stops waiting.
        token.ThrowIfCancellationRequested();
    }

    private static bool SamePolicyAndBinding(IndexRoot current, IndexRoot? verified) =>
        verified is not null && current.Id == verified.Id && current.PolicyRevision == verified.PolicyRevision
        && string.Equals(current.Path, verified.Path, StringComparison.OrdinalIgnoreCase)
        && string.Equals(current.VolumeIdentity, verified.VolumeIdentity, StringComparison.OrdinalIgnoreCase)
        && current.DirectoryIdentity == verified.DirectoryIdentity;

    private static bool IsContended(SqliteException error) =>
        (error.SqliteErrorCode & 0xFF) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED;
}
