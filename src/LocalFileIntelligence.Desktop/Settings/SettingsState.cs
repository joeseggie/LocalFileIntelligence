using System.Collections.Immutable;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Settings;

internal sealed record SettingsNotice(string Message, OwnerSettingsStatus? Status = null, int? RuleIndex = null,
    Guid? CorrelationId = null)
{
    internal static SettingsNotice From(OwnerSettingsStatus status, IpcError? error, bool mutation = false) => new(status switch
    {
        OwnerSettingsStatus.Busy => mutation
            ? "The index is busy. No edit was saved; try again after the worker settles."
            : "The index is busy. Reload after the worker settles.",
        OwnerSettingsStatus.TimedOut => mutation
            ? "The save timed out before it was sent. Try again."
            : "The read timed out. Reload to try again.",
        OwnerSettingsStatus.Incompatible => "This service does not support settings. Use a compatible local worker.",
        OwnerSettingsStatus.Denied => "The service denied owner control. Check the owner connection.",
        OwnerSettingsStatus.CapabilityUnavailable => "The local owner-control credential is unavailable.",
        OwnerSettingsStatus.IdentityUnverified => "The local worker identity could not be verified.",
        OwnerSettingsStatus.Conflict => "The saved state changed. Reload and review your draft before saving.",
        OwnerSettingsStatus.MalformedSettings => "The saved local settings are malformed. Reload or explicitly reset them to 30 minutes.",
        OwnerSettingsStatus.UnsupportedSettingsFormat => "Use a worker that supports the saved settings format. These settings cannot be reset here.",
        OwnerSettingsStatus.MalformedPolicy => "The saved exclusion policy is unreadable. No rules were changed; this editor cannot repair it.",
        OwnerSettingsStatus.RootNotFound => "This root is no longer registered. Refresh the root list.",
        OwnerSettingsStatus.BindingUnverified => "No rule was saved. An enabled root may index under its saved rules when it returns. If separate root controls are available, keep it disabled until the target verifies and the exclusion is saved.",
        OwnerSettingsStatus.StorageOverlap => "No rule was saved because the root overlaps the worker's storage.",
        OwnerSettingsStatus.RuleUnverified => error?.ExclusionRule?.Reason switch
        {
            ExclusionRuleFailure.Alias => "Use the long on-disk name, not a short alias.",
            ExclusionRuleFailure.Missing => "The named path was not found. Check its on-disk spelling.",
            ExclusionRuleFailure.Ambiguous => "The name did not resolve to one matching long name. Check its exact spelling.",
            ExclusionRuleFailure.Unsafe => "A parent could not be verified as a safe directory.",
            _ => "Enter a valid, distinct path relative to the registered root.",
        },
        OwnerSettingsStatus.Limit => "No rule was saved. This edit exceeds the path, payload, verification or row limit. Try a narrower verified edit only if it preserves your intended policy.",
        OwnerSettingsStatus.OutcomeUnknown => "The save outcome is unknown. Reload and review the saved state; do not replay the edit.",
        OwnerSettingsStatus.InvalidMessage => "The settings request or reply was invalid.",
        _ => "The local service is unavailable. Reload the affected state when it returns.",
    }, status, error?.ExclusionRule?.Index, error?.CorrelationId);
}

internal sealed record SettingsState
{
    internal LocalSettingsSnapshot? SavedInterval { get; init; }
    internal int? DraftInterval { get; init; }
    internal bool IntervalDraftEditedWithoutSnapshot { get; init; }
    internal bool IntervalNeedsReload { get; init; }
    internal bool CanResetMalformed { get; init; }
    internal SettingsNotice? IntervalNotice { get; init; }

    internal ImmutableArray<ManagedRoot> Roots { get; init; } = [];
    internal long? NextAfterRootId { get; init; }
    internal SettingsNotice? RootsNotice { get; init; }

    internal RootExclusionsSnapshot? SavedPolicy { get; init; }
    internal ImmutableArray<ExclusionRule> DraftRules { get; init; } = [];
    internal bool PolicyNeedsReload { get; init; }
    internal SettingsNotice? PolicyNotice { get; init; }
    internal ExclusionReconciliation? Reconciliation { get; init; }
    internal bool Busy { get; init; }
}
