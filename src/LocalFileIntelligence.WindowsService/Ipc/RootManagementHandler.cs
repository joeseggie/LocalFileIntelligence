using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Health;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Storage;

namespace LocalFileIntelligence.WindowsService.Ipc;

[SupportedOSPlatform("windows")]
internal sealed class RootManagementHandler(WorkerStorageOwner storage, WorkerHealthQueries health,
    RootManagementWake wake, TimeProvider clock, TimeProvider indexingClock, WorkerRootControlHooks? hooks) : IDisposable
{
    private readonly SemaphoreSlim _settle = new(1, 1);
    private readonly SqliteIndexRootRepository _roots = new(storage.Factory);
    private readonly SqliteRootManagement _writes = new(storage.Factory, indexingClock, clock, hooks?.WriteCheckpoint);

    internal async ValueTask<PipeReply> HandleAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        if (NotReady() is { } unavailable)
        {
            return unavailable;
        }

        token.ThrowIfCancellationRequested();
        if (NotReady() is { } noLongerReady)
        {
            return noLongerReady;
        }

        if (request is IpcRequest<ListManagedRootsRequest> list && request.Operation == ControlOperations.ListManagedRoots)
        {
            IReadOnlyList<IndexRoot> snapshot = await _roots.ListAsync(token).ConfigureAwait(false);
            health.RootsRead(snapshot);
            ManagedRoot[] page = snapshot.Where(root => root.Id > list.Payload.AfterRootId)
                .Take(list.Payload.Limit + 1).Select(ProjectRoot).ToArray();
            return new ManagedPage(page, list.Payload.Limit);
        }

        return await MutateAsync(context, request, token).ConfigureAwait(false);
    }

    internal async Task<IDisposable?> EnterSettlementAsync(Func<TimeSpan> admissionBudget, CancellationToken token)
    {
        using CancellationTokenSource wait = new(admissionBudget(), clock);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(wait.Token, token);
        try
        {
            await _settle.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return null;
        }

        return new SettlementLease(_settle);
    }

    private async Task<PipeReply> MutateAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        IVerifiedRootDirectory? verified = null;
        try
        {
            RootMutation mutation;
            switch (request)
            {
                case IpcRequest<EnrollRootRequest> enroll:
                    verified = Verify(enroll.Payload.SelectedPath, null, token);
                    mutation = new RootMutation.Enroll(RootEnrollment.PrepareRegistration(verified, indexingClock.GetUtcNow()));
                    break;
                case IpcRequest<SetRootEnabledRequest> { Payload: var set }:
                    IndexRoot? current = set.Enabled ? await _roots.GetByIdAsync(set.RootId, token).ConfigureAwait(false) : null;
                    if (current is { Enabled: false })
                    {
                        verified = Verify(current.Path, current, token);
                    }

                    mutation = new RootMutation.SetEnabled(set.RootId, set.Enabled, current is { Enabled: false } ? current : null);
                    break;
                case IpcRequest<RootIdRequest> remove when request.Operation == ControlOperations.RemoveRoot:
                    mutation = new RootMutation.Remove(remove.Payload.RootId);
                    break;
                case IpcRequest<RootIdRequest> reindex when request.Operation == ControlOperations.ReindexRoot:
                    IndexRoot? root = await _roots.GetByIdAsync(reindex.Payload.RootId, token).ConfigureAwait(false);
                    if (SqliteRootManagement.ReindexRejection(root) is { } rejection)
                    {
                        return Reject(rejection);
                    }

                    IndexRoot candidate = root ?? throw new InvalidOperationException("The root was not read.");
                    verified = Verify(candidate.Path, candidate, token);
                    mutation = new RootMutation.Reindex(candidate.Id, candidate);
                    break;
                default:
                    throw new InvalidOperationException("Unexpected root management request.");
            }

            if (verified is not null && storage.Overlaps(verified.Path, verified.VolumeIdentity))
            {
                return new PipeReply.Failure(IpcErrorCodes.RootStorageOverlap);
            }

            return await _writes.ApplyAsync(context.ControlCredential, mutation, context.AdmissionBudget,
                result => ProjectMutation(mutation, result), context.EnteringCommit,
                result => NotifyCommitted(mutation, result), token).ConfigureAwait(false);
        }
        catch (RootControlVerificationException failure)
        {
            return new PipeReply.Failure(failure.Failure switch
            {
                RootVerificationFailure.Unsupported => IpcErrorCodes.RootPathUnsupported,
                RootVerificationFailure.Unverified => IpcErrorCodes.RootVerificationFailed,
                _ => IpcErrorCodes.ServiceUnavailable,
            });
        }
        finally
        {
            verified?.Dispose();
        }
    }

    public void Dispose() => _settle.Dispose();

    private sealed class SettlementLease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }

    private IVerifiedRootDirectory Verify(string path, IndexRoot? registered, CancellationToken token) =>
        (hooks?.Verify ?? WindowsRootDirectoryVerifier.OpenForControl)(path, registered, token);

    private PipeReply.Failure? NotReady()
    {
        ServiceLifecycle lifecycle = health.GetLifecycle();
        return lifecycle.IsReady ? null : lifecycle.Phase == ServicePhase.Recovering ? Busy()
            : new(IpcErrorCodes.ServiceUnavailable);
    }

    private void NotifyCommitted(RootMutation mutation, RootMutationResult result)
    {
        if (mutation is RootMutation.Enroll && result.Root is { } root)
        {
            health.RootAdded(root.Id);
        }
        else if (mutation is RootMutation.Remove remove)
        {
            health.RootRemoved(remove.Id);
        }

        wake.Signal();
    }

    private static PipeReply ProjectMutation(RootMutation mutation, RootMutationResult result)
    {
        if (result.Rejection is { } rejection)
        {
            return Reject(rejection);
        }

        return mutation switch
        {
            RootMutation.Remove => new PipeReply.Result<RemoveRootResult>(new() { RootId = mutation.Id }) { Committed = true },
            RootMutation.Reindex => new PipeReply.Result<ReindexRootResult>(new()
            {
                RootId = mutation.Id,
                Disposition = result.Changed ? ReindexDisposition.Queued : ReindexDisposition.Coalesced,
            })
            { Committed = result.Changed },
            _ => new PipeReply.Result<ManagedRoot>(ProjectRoot(
                result.Root ?? throw new InvalidOperationException("The root result is missing.")))
            { Committed = result.Changed },
        };
    }

    private static PipeReply.Failure Busy() => new(IpcErrorCodes.IndexBusy, Retryable: true);

    private static PipeReply.Failure Reject(RootMutationRejection rejection) => rejection switch
    {
        RootMutationRejection.Busy => Busy(),
        RootMutationRejection.Denied => new(IpcErrorCodes.AccessDenied),
        RootMutationRejection.NotFound => new(IpcErrorCodes.RootNotFound),
        RootMutationRejection.Disabled => new(IpcErrorCodes.RootDisabled),
        RootMutationRejection.StateConflict => new(IpcErrorCodes.RootStateConflict),
        RootMutationRejection.Overlap => new(IpcErrorCodes.RootOverlap),
        RootMutationRejection.Limit => new(IpcErrorCodes.SizeLimitExceeded),
        _ => throw new InvalidOperationException("Unexpected root mutation rejection."),
    };

    private static ManagedRoot ProjectRoot(IndexRoot root) => new()
    {
        RootId = root.Id,
        CanonicalPath = root.Path,
        DisplayName = root.DisplayName,
        Enabled = root.Enabled,
        Status = root.Status switch
        {
            IndexRootStatus.Pending => RootStatus.Pending,
            IndexRootStatus.Scanning => RootStatus.Scanning,
            IndexRootStatus.Ready => RootStatus.Ready,
            IndexRootStatus.Paused => RootStatus.Paused,
            IndexRootStatus.Offline => RootStatus.Offline,
            IndexRootStatus.AccessDenied => RootStatus.AccessDenied,
            IndexRootStatus.Error => RootStatus.Error,
            _ => throw new InvalidDataException("A registered root has an invalid status."),
        },
        PolicyRevision = root.PolicyRevision,
        IndexRevision = root.IndexRevision,
        LastScanAt = root.LastScanAt,
    };

    private sealed record ManagedPage(ManagedRoot[] Rows, int Limit) : PipeReply
    {
        internal override byte[] Encode(IpcEndpoint endpoint, IpcRequest request, Guid correlationId,
            IpcProtocolVersion version, IpcVersionPolicy policy)
        {
            for (int count = Math.Min(Rows.Length, Limit); ; count--)
            {
                ListManagedRootsResult page = new()
                {
                    Roots = new ArraySegment<ManagedRoot>(Rows, 0, count),
                    NextAfterRootId = count < Rows.Length ? Rows[count - 1].RootId : null,
                };
                try
                {
                    return IpcJson.WriteResponse(IpcResponse<ListManagedRootsResult>.Success(version, request.RequestId, page),
                        endpoint, request.Operation, correlationId, policy, allowSizeFallback: false);
                }
                catch (IpcProtocolException error) when (error.Code == IpcErrorCodes.SizeLimitExceeded)
                {
                    if (count <= 1)
                    {
                        return new Failure(IpcErrorCodes.SizeLimitExceeded).Encode(endpoint, request, correlationId, version, policy);
                    }
                }
            }
        }
    }
}

internal sealed class RootManagementWake
{
    private Action? _signal;

    internal void Attach(Action refresh, Action signal) =>
        Volatile.Write(ref _signal, () =>
        {
            refresh();
            signal();
        });

    internal void Signal() => Volatile.Read(ref _signal)?.Invoke();
}
