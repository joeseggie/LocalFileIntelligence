using System.Collections.Immutable;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.RootManagement;

internal enum RootAction { Register, Enable, Disable, Remove }

internal sealed record RootConfirmation(RootAction Action, string Path, string Message);

internal interface IRootFolderPicker
{
    Task<string?> PickAsync(CancellationToken token);
}

internal interface IRootConfirmation
{
    Task<bool> ConfirmAsync(RootConfirmation confirmation, CancellationToken token);
}

internal sealed record RootManagementNotice(RootControlState Status, string Message, Guid? CorrelationId = null);

internal sealed record RootManagementState
{
    internal ImmutableArray<ManagedRoot> Roots { get; init; } = [];
    internal long? SelectedRootId { get; init; }
    internal bool HasSnapshot { get; init; }
    internal bool IsWorking { get; init; }
    internal bool RequiresRefresh { get; init; }
    internal RootManagementNotice? Notice { get; init; }
    internal RootManagementNotice? RefreshIssue { get; init; }
    internal bool IsEmpty => HasSnapshot && Roots.IsEmpty;

    internal static string? RegistrationLabel(ManagedRoot root) => root.Enabled ? null : "Registered, not indexing";
}

internal static class RootManagementCopy
{
    private const string NotSecureErase =
        " Source files are unchanged. This is not secure erase: copies may remain in SQLite free pages, the write-ahead log (WAL), backups, snapshots, or SSD storage.";

    internal static RootConfirmation Confirm(RootAction action, string path) => new(action, path, action switch
    {
        RootAction.Register => "A new registration verifies and saves this folder. Registration alone doesn't index it or grant agents access. An existing registration keeps its current state.",
        RootAction.Enable => $"Index files and subfolders within {path}. Saved exclusions still apply; unsupported entries are skipped. Existing client grants may restore agent access when this root is enabled.",
        RootAction.Disable => "Stop indexing this folder and block indexed access. Keep the registration and file metadata; remove cached hashes, text, and search entries." + NotSecureErase,
        RootAction.Remove => "Stop indexing and unregister this folder. Remove its index records, including cached data, exclusions, and access grants." + NotSecureErase,
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    });

    internal static string Registered(bool alreadyRegistered) => alreadyRegistered
        ? "This folder is already registered; its current state was kept."
        : "Folder registered. Registration alone doesn't index it.";

    internal static string Enablement(bool enabled) => enabled ? "Root enabled." : "Root disabled. Its registration was kept.";

    internal static string Reindex(ReindexDisposition disposition) =>
        (disposition == ReindexDisposition.Queued ? "Reindex queued." : "A reindex is already queued.") +
        " The existing retry interval can be 30 minutes, and other work can delay the start further. This does not report when indexing will finish.";

    internal static RootManagementNotice Describe<T>(RootControlOutcome<T> failure) where T : class =>
        new(failure.State, failure.State switch
        {
            RootControlState.Busy => "The index is busy. Try again when it is ready.",
            RootControlState.Offline => "The local indexing service is unavailable.",
            RootControlState.TimedOut => "The operation timed out. Refresh to see the current registrations.",
            RootControlState.Denied => "The service denied access to root management.",
            RootControlState.IdentityUnverified => "The local service identity could not be verified.",
            RootControlState.CapabilityUnavailable => "An owner control credential is unavailable.",
            RootControlState.Incompatible => "This service version does not support root management.",
            RootControlState.Uncertain => "The outcome is unknown. Refresh all managed roots before making more changes. The action will not be retried.",
            RootControlState.Rejected => failure.Code switch
            {
                IpcErrorCodes.RootPathUnsupported => "This folder is unsupported. Select a fixed, local NTFS directory without reparse points, case-sensitive components, or offline placeholders.",
                IpcErrorCodes.RootVerificationFailed => "The service could not verify the selected folder or its registered identity. Check that the folder is available and accessible.",
                IpcErrorCodes.RootStorageOverlap => "This folder overlaps the service data directory.",
                IpcErrorCodes.RootOverlap => "This folder conflicts with an existing registration.",
                IpcErrorCodes.RootNotFound => "This registration no longer exists.",
                IpcErrorCodes.RootDisabled => "Enable this root before requesting a reindex.",
                IpcErrorCodes.RootStateConflict => "The root is not in an eligible state. Refresh before trying again.",
                IpcErrorCodes.SizeLimitExceeded => "The service's registration or payload limit was reached.",
                _ => "The service could not accept this request.",
            },
            _ => "The root management response was invalid.",
        }, failure.CorrelationId);
}
