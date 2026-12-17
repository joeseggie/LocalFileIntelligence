using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public enum OwnerSettingsStatus
{
    Ready, Busy, Unavailable, TimedOut, Incompatible, Denied, CapabilityUnavailable, IdentityUnverified,
    InvalidMessage, Conflict, MalformedSettings, UnsupportedSettingsFormat, MalformedPolicy, RootNotFound,
    BindingUnverified, StorageOverlap, RuleUnverified, Limit, OutcomeUnknown,
}

public sealed record OwnerSettingsOutcome<T>(OwnerSettingsStatus Status, T? Value = null, IpcError? Error = null) where T : class;

public interface IOwnerSettingsClient
{
    Task<OwnerSettingsOutcome<LocalSettingsSnapshot>> ReadAsync(CancellationToken token);
    Task<OwnerSettingsOutcome<LocalSettingsSnapshot>> SaveAsync(UpdateLocalSettingsRequest edit, CancellationToken token);
    Task<OwnerSettingsOutcome<ListManagedRootsResult>> ListRootsAsync(long afterRootId, CancellationToken token);
    Task<OwnerSettingsOutcome<RootExclusionsSnapshot>> ReadExclusionsAsync(long rootId, CancellationToken token);
    Task<OwnerSettingsOutcome<ReplaceRootExclusionsResult>> ReplaceExclusionsAsync(ReplaceRootExclusionsRequest edit, CancellationToken token);
}

[SupportedOSPlatform("windows")]
public sealed class OwnerSettingsClient : IOwnerSettingsClient
{
    private readonly Func<NamedPipeClient?> _createClient;

    public OwnerSettingsClient() : this(CreateInstalledControlClient) { }

    internal OwnerSettingsClient(Func<NamedPipeClient?> createClient) => _createClient = createClient;

    internal static NamedPipeClient? CreateInstalledControlClient()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User is { } owner ? new(owner, IpcEndpoint.Control) : null;
    }

    public Task<OwnerSettingsOutcome<LocalSettingsSnapshot>> ReadAsync(CancellationToken token) =>
        ExchangeAsync<GetLocalSettingsRequest, LocalSettingsSnapshot>(ControlOperations.GetLocalSettings, new(), false, token);

    public Task<OwnerSettingsOutcome<LocalSettingsSnapshot>> SaveAsync(UpdateLocalSettingsRequest edit, CancellationToken token) =>
        ExchangeAsync<UpdateLocalSettingsRequest, LocalSettingsSnapshot>(ControlOperations.UpdateLocalSettings, edit, true, token,
            snapshot => edit.ResetMalformed == true
                ? snapshot.IntervalMinutes == LocalIndexSettings.DefaultInterval && snapshot.Revision != Guid.Empty
                : snapshot.IntervalMinutes == edit.IntervalMinutes
                    && (snapshot.Revision != Guid.Empty || snapshot.Revision == edit.ExpectedRevision));

    public Task<OwnerSettingsOutcome<ListManagedRootsResult>> ListRootsAsync(long afterRootId, CancellationToken token) =>
        ExchangeAsync<ListManagedRootsRequest, ListManagedRootsResult>(ControlOperations.ListManagedRoots, new() { AfterRootId = afterRootId },
            false, token, page => page.Roots.All(root => root.RootId > afterRootId));

    public Task<OwnerSettingsOutcome<RootExclusionsSnapshot>> ReadExclusionsAsync(long rootId, CancellationToken token) =>
        ExchangeAsync<RootIdRequest, RootExclusionsSnapshot>(ControlOperations.GetRootExclusions, new() { RootId = rootId }, false,
            token, snapshot => snapshot.RootId == rootId && ValidRules(snapshot.Rules));

    public Task<OwnerSettingsOutcome<ReplaceRootExclusionsResult>> ReplaceExclusionsAsync(ReplaceRootExclusionsRequest edit, CancellationToken token) =>
        ExchangeAsync<ReplaceRootExclusionsRequest, ReplaceRootExclusionsResult>(ControlOperations.ReplaceRootExclusions, edit, true, token,
            result => result.Snapshot.RootId == edit.RootId && ValidRules(result.Snapshot.Rules)
                && ExclusionEdits.MatchesSaved(result.Snapshot, edit.Rules)
                && (result.Reconciliation == ExclusionReconciliation.Unchanged
                    ? result.Snapshot.PolicyRevision == edit.ExpectedPolicyRevision
                    : result.Snapshot.PolicyRevision > edit.ExpectedPolicyRevision));

    private static bool ValidRules(IReadOnlyList<ExclusionRule> rules) =>
        RootExclusionRules.TryCreate(ExclusionEdits.ToDomain(rules), out _, out _, out _);

    private async Task<OwnerSettingsOutcome<TResult>> ExchangeAsync<TRequest, TResult>(string operation, TRequest payload,
        bool mutation, CancellationToken token, Func<TResult, bool>? validate = null) where TRequest : class where TResult : class
    {
        token.ThrowIfCancellationRequested();
        NamedPipeClient? client;
        try
        {
            client = _createClient();
        }
        catch (Exception error) when (error is ArgumentException or SecurityException or UnauthorizedAccessException or Win32Exception)
        {
            return new(OwnerSettingsStatus.IdentityUnverified);
        }
        if (client is null)
        {
            return new(OwnerSettingsStatus.IdentityUnverified);
        }

        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.ConnectAsync(token).ConfigureAwait(false);
                IpcResponse<OpenControlSessionResult> session = await client.OpenControlSessionAsync(token).ConfigureAwait(false);
                if (session.Error is { } denied)
                {
                    return FromError<TResult>(denied, mutation: false);
                }
                if (session.ProtocolVersion is not { Major: 1, Minor: >= ControlOperations.SettingsMinimumMinor })
                {
                    return new(OwnerSettingsStatus.Incompatible);
                }

                IpcResponse<TResult> response = await client.SendAsync<TRequest, TResult>(operation, payload, token).ConfigureAwait(false);
                if (response.Error is { } error)
                {
                    if (error.ExclusionRule is { } rule && payload is ReplaceRootExclusionsRequest edit && rule.Index >= edit.Rules.Count)
                    {
                        return new(OwnerSettingsStatus.OutcomeUnknown);
                    }
                    return FromError<TResult>(error, mutation);
                }
                return response.Result is { } result && (validate is null || validate(result))
                    ? new(OwnerSettingsStatus.Ready, result)
                    : new(mutation ? OwnerSettingsStatus.OutcomeUnknown : OwnerSettingsStatus.InvalidMessage);
            }
            catch (IpcControlCanceledException)
            {
                return new(OwnerSettingsStatus.OutcomeUnknown);
            }
            catch (IpcClientException error)
            {
                return new(error.OutcomeUnknown ? OwnerSettingsStatus.OutcomeUnknown : error.Kind switch
                {
                    IpcClientFailureKind.CapabilityUnavailable => OwnerSettingsStatus.CapabilityUnavailable,
                    IpcClientFailureKind.ConnectionAccessDenied => OwnerSettingsStatus.Denied,
                    IpcClientFailureKind.ServerVerificationFailed or IpcClientFailureKind.ServerVerificationUnavailable =>
                        OwnerSettingsStatus.IdentityUnverified,
                    IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline => OwnerSettingsStatus.TimedOut,
                    IpcClientFailureKind.ConnectUnavailable or IpcClientFailureKind.Disconnected => OwnerSettingsStatus.Unavailable,
                    IpcClientFailureKind.ProtocolError when error.ProtocolCode == IpcErrorCodes.ProtocolVersionMismatch =>
                        OwnerSettingsStatus.Incompatible,
                    IpcClientFailureKind.InvalidRequest when error.ProtocolCode == IpcErrorCodes.SizeLimitExceeded => OwnerSettingsStatus.Limit,
                    _ => OwnerSettingsStatus.InvalidMessage,
                });
            }
        }
    }

    private static OwnerSettingsOutcome<TResult> FromError<TResult>(IpcError error, bool mutation) where TResult : class =>
        new(error.Code switch
        {
            IpcErrorCodes.AccessDenied => OwnerSettingsStatus.Denied,
            IpcErrorCodes.IndexBusy => OwnerSettingsStatus.Busy,
            IpcErrorCodes.ServiceUnavailable => OwnerSettingsStatus.Unavailable,
            IpcErrorCodes.ControlTimeout => mutation ? OwnerSettingsStatus.OutcomeUnknown : OwnerSettingsStatus.TimedOut,
            IpcErrorCodes.UnknownOperation or IpcErrorCodes.ProtocolVersionMismatch => OwnerSettingsStatus.Incompatible,
            IpcErrorCodes.SettingsRevisionConflict or IpcErrorCodes.ExclusionPolicyConflict => OwnerSettingsStatus.Conflict,
            IpcErrorCodes.SettingsInvalid => OwnerSettingsStatus.MalformedSettings,
            IpcErrorCodes.SettingsVersionUnsupported => OwnerSettingsStatus.UnsupportedSettingsFormat,
            IpcErrorCodes.ExclusionPolicyInvalid => OwnerSettingsStatus.MalformedPolicy,
            IpcErrorCodes.RootNotFound => OwnerSettingsStatus.RootNotFound,
            IpcErrorCodes.RootVerificationFailed => OwnerSettingsStatus.BindingUnverified,
            IpcErrorCodes.RootStorageOverlap => OwnerSettingsStatus.StorageOverlap,
            IpcErrorCodes.ExclusionPathUnverified => OwnerSettingsStatus.RuleUnverified,
            IpcErrorCodes.SizeLimitExceeded => OwnerSettingsStatus.Limit,
            _ => OwnerSettingsStatus.InvalidMessage,
        }, Error: error);
}
