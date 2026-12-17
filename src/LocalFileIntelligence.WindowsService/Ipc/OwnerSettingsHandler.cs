using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;
using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class OwnerSettingsHandler(ILocalSettingsRepository settings, IOwnerExclusionRepository policies,
    OwnerExclusionEditor editor, TimeProvider clock, Action<bool> wake)
{
    internal async ValueTask<PipeReply> HandleAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        PipeReply reply;
        try
        {
            switch (request)
            {
                case IpcRequest<GetLocalSettingsRequest>:
                    return Settings(await settings.ReadAsync(token).ConfigureAwait(false));
                case IpcRequest<UpdateLocalSettingsRequest> update:
                    LocalSettingsWrite saved = await settings.SaveAsync(update.Payload.IntervalMinutes, update.Payload.ExpectedRevision,
                        update.Payload.ResetMalformed == true, context.Credential, clock.GetUtcNow(), token).ConfigureAwait(false);
                    reply = Settings(saved.State) with { Committed = saved.Committed };
                    break;
                case IpcRequest<RootIdRequest> read:
                    OwnerPolicyRead policy = await policies.ReadOwnerPolicyAsync(read.Payload.RootId, token).ConfigureAwait(false);
                    return policy is { Status: OwnerPolicyStatus.Current, Root: { } root, Rules: { } rules }
                        ? new PipeReply.Result<RootExclusionsSnapshot>(Snapshot(new(root.Id, root.PolicyRevision, rules)))
                        : Failure(policy.Status);
                case IpcRequest<ReplaceRootExclusionsRequest> replace:
                    ReplaceRootExclusionsRequest edit = replace.Payload;
                    OwnerPolicyWrite result = await editor.ReplaceAsync(edit.RootId, edit.ExpectedPolicyRevision,
                        ExclusionEdits.ToDomain(edit.Rules).ToArray(), edit.ConfirmScopeExpansion, context.Credential,
                        canonical => ExclusionEdits.FitsReplacement(edit.RootId, ExclusionEdits.ToWire(canonical)), token)
                        .ConfigureAwait(false);
                    reply = result.Snapshot is { } snapshot
                        ? new PipeReply.Result<ReplaceRootExclusionsResult>(new()
                        {
                            Snapshot = Snapshot(snapshot),
                            Reconciliation = result.Status switch
                            {
                                OwnerPolicyStatus.Unchanged => ExclusionReconciliation.Unchanged,
                                OwnerPolicyStatus.Queued => ExclusionReconciliation.Queued,
                                OwnerPolicyStatus.Deferred => ExclusionReconciliation.Deferred,
                                _ => throw new InvalidOperationException("The exclusion result has no disposition."),
                            },
                        })
                        { Committed = result.Committed }
                        : Failure(result.Status, result.RuleIndex, result.RuleIssue);
                    break;
                default:
                    throw new InvalidOperationException("The settings handler received a different request.");
            }
        }
        catch (SqliteException error) when (SqliteLocalSettingsRepository.IsBusy(error))
        {
            return new PipeReply.Failure(IpcErrorCodes.IndexBusy, Retryable: true);
        }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException
            or SqliteConnectionFactory.ConnectionSettingsException)
        {
            return StorageFailed();
        }

        if (reply.Committed)
        {
            wake(request is IpcRequest<ReplaceRootExclusionsRequest>);
        }
        return reply;
    }

    private static PipeReply Settings(LocalSettingsRead read) => read switch
    {
        { Status: LocalSettingsStatus.Current, Settings: { } current } => new PipeReply.Result<LocalSettingsSnapshot>(new()
        {
            IntervalMinutes = current.IntervalMinutes,
            Revision = current.Revision,
        }),
        { Status: LocalSettingsStatus.Busy } => new PipeReply.Failure(IpcErrorCodes.IndexBusy, Retryable: true),
        { Status: LocalSettingsStatus.Unavailable } => StorageFailed(),
        _ => new PipeReply.Failure(read.Status switch
        {
            LocalSettingsStatus.Conflict => IpcErrorCodes.SettingsRevisionConflict,
            LocalSettingsStatus.Denied => IpcErrorCodes.AccessDenied,
            LocalSettingsStatus.Malformed => IpcErrorCodes.SettingsInvalid,
            LocalSettingsStatus.Unsupported => IpcErrorCodes.SettingsVersionUnsupported,
            _ => IpcErrorCodes.ServiceUnavailable,
        }),
    };

    private static RootExclusionsSnapshot Snapshot(RootExclusionSnapshot snapshot) =>
        new() { RootId = snapshot.RootId, PolicyRevision = snapshot.PolicyRevision, Rules = ExclusionEdits.ToWire(snapshot.Rules) };

    private static PipeReply.Failure StorageFailed() =>
        new(IpcErrorCodes.ServiceUnavailable) { DiagnosticReason = PipeReason.SettingsStorageFailed };

    private static PipeReply Failure(OwnerPolicyStatus status, int index = -1, ExclusionNameIssue? issue = null) =>
        status == OwnerPolicyStatus.RuleUnverified
            ? new PipeReply.Failure(IpcErrorCodes.ExclusionPathUnverified, Rule: new()
            {
                Index = index,
                Reason = issue switch
                {
                    ExclusionNameIssue.Invalid => ExclusionRuleFailure.Invalid,
                    ExclusionNameIssue.Alias => ExclusionRuleFailure.Alias,
                    ExclusionNameIssue.Missing => ExclusionRuleFailure.Missing,
                    ExclusionNameIssue.Ambiguous => ExclusionRuleFailure.Ambiguous,
                    ExclusionNameIssue.Unsafe => ExclusionRuleFailure.Unsafe,
                    _ => throw new InvalidOperationException("The exclusion failure has no reason."),
                },
            })
            : new PipeReply.Failure(status switch
            {
                OwnerPolicyStatus.NotFound => IpcErrorCodes.RootNotFound,
                OwnerPolicyStatus.Conflict => IpcErrorCodes.ExclusionPolicyConflict,
                OwnerPolicyStatus.Malformed => IpcErrorCodes.ExclusionPolicyInvalid,
                OwnerPolicyStatus.ConfirmationRequired => IpcErrorCodes.InvalidRequest,
                OwnerPolicyStatus.Limit => IpcErrorCodes.SizeLimitExceeded,
                OwnerPolicyStatus.Denied => IpcErrorCodes.AccessDenied,
                OwnerPolicyStatus.BindingUnverified => IpcErrorCodes.RootVerificationFailed,
                OwnerPolicyStatus.StorageOverlap => IpcErrorCodes.RootStorageOverlap,
                _ => IpcErrorCodes.ServiceUnavailable,
            });
}
