using System.Collections.Immutable;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.Settings;

internal sealed class SettingsController(IOwnerSettingsClient client, OwnerControlGate? gate = null) : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly OwnerControlGate _control = gate ?? OwnerControlGate.Shared;
    private readonly CancellationTokenSource _stop = new();
    private SettingsState _state = new();
    private Task? _active;
    private Task? _closing;

    internal SettingsState State
    {
        get { lock (_sync) { return _state; } }
    }

    internal void SetIntervalDraft(int? minutes) => Edit(state => state with { DraftInterval = minutes });

    internal void SetExclusionDraft(IReadOnlyList<ExclusionRule> rules) =>
        Edit(state => state with { DraftRules = rules.ToImmutableArray(), Reconciliation = null });

    internal static ExclusionRule NewFolderRule(string path) => new() { RelativePath = path, Recursive = true };

    internal static string RuleLabel(ExclusionRule rule) => rule.Recursive ? "Folder and descendants" : "Exact path only";

    internal ExclusionDraftPreview? PreviewExclusions()
    {
        SettingsState state = State;
        return state.SavedPolicy is { } saved ? ExclusionEdits.Preview(saved, state.DraftRules) : null;
    }

    internal Task LoadIntervalAsync(CancellationToken token = default) => RunAsync(async (state, ct) =>
    {
        var outcome = await client.ReadAsync(ct).ConfigureAwait(false);
        if (outcome.Value is { } saved)
        {
            return state with
            {
                DraftInterval = state.DraftInterval != state.SavedInterval?.IntervalMinutes ? state.DraftInterval : saved.IntervalMinutes,
                SavedInterval = saved,
                CanResetMalformed = false,
                IntervalNeedsReload = false,
                IntervalNotice = null,
            };
        }

        bool malformed = outcome.Status == OwnerSettingsStatus.MalformedSettings;
        bool unsupported = outcome.Status == OwnerSettingsStatus.UnsupportedSettingsFormat;
        return state with
        {
            SavedInterval = malformed || unsupported ? null : state.SavedInterval,
            CanResetMalformed = malformed,
            IntervalNeedsReload = unsupported || (!malformed && state.IntervalNeedsReload),
            IntervalNotice = SettingsNotice.From(outcome.Status, outcome.Error),
        };
    }, token);

    internal Task SaveIntervalAsync(CancellationToken token = default) => SaveIntervalCoreAsync(reset: false, confirmed: false, token);

    internal Task ResetMalformedIntervalAsync(bool confirmed, CancellationToken token = default) =>
        SaveIntervalCoreAsync(reset: true, confirmed, token);

    internal Task LoadRootsAsync(bool nextPage = false, CancellationToken token = default) => RunAsync(async (state, ct) =>
    {
        if (nextPage && state.NextAfterRootId is null)
        {
            return state;
        }
        var outcome = await client.ListRootsAsync(nextPage ? state.NextAfterRootId.GetValueOrDefault() : 0, ct).ConfigureAwait(false);
        return outcome.Value is { } page
            ? state with
            {
                Roots = nextPage ? state.Roots.AddRange(page.Roots) : page.Roots.ToImmutableArray(),
                NextAfterRootId = page.NextAfterRootId,
                RootsNotice = null,
            }
            : state with { RootsNotice = SettingsNotice.From(outcome.Status, outcome.Error) };
    }, token);

    internal Task LoadExclusionsAsync(long rootId, bool discardDraft = false, CancellationToken token = default) =>
        RunAsync(async (state, ct) =>
        {
            bool sameRoot = state.SavedPolicy?.RootId == rootId;
            bool dirty = state.SavedPolicy is { } saved && !SameRules(state.DraftRules, saved.Rules);
            if (!sameRoot && !discardDraft && (dirty || state.PolicyNeedsReload))
            {
                return state with { PolicyNotice = new("Reload or discard this root's draft before selecting another root.") };
            }
            var outcome = await client.ReadExclusionsAsync(rootId, ct).ConfigureAwait(false);
            return outcome.Value is { } policy
                ? state with
                {
                    SavedPolicy = policy,
                    DraftRules = sameRoot && dirty && !discardDraft ? state.DraftRules : policy.Rules.ToImmutableArray(),
                    PolicyNotice = null,
                    PolicyNeedsReload = false,
                    Reconciliation = null,
                }
                : state with
                {
                    PolicyNotice = SettingsNotice.From(outcome.Status, outcome.Error),
                    PolicyNeedsReload = state.PolicyNeedsReload || sameRoot && PolicyNeedsReload(outcome.Status),
                };
        }, token);

    internal Task SaveExclusionsAsync(bool confirmScopeExpansion, CancellationToken token = default) => RunAsync(async (state, ct) =>
    {
        if (state.PolicyNeedsReload || state.SavedPolicy is not { } current)
        {
            return state with { PolicyNotice = new("Load the saved exclusion policy before saving.") };
        }

        ExclusionDraftPreview preview = ExclusionEdits.Preview(current, state.DraftRules);
        if (preview.Issue is { } issue)
        {
            SettingsNotice notice = issue switch
            {
                ExclusionDraftIssue.DuplicatePath => new("Use each relative path only once.", RuleIndex: preview.RuleIndex),
                ExclusionDraftIssue.InvalidPath => new("Enter a valid path relative to the root, with at most 128 components.", RuleIndex: preview.RuleIndex),
                _ => SettingsNotice.From(OwnerSettingsStatus.Limit, null),
            };
            return state with { PolicyNotice = notice };
        }
        if (!confirmScopeExpansion && preview.ScopeExpansions.Count != 0)
        {
            return state with { PolicyNotice = new("Confirm the removed or narrowed rules before allowing more paths to be indexed.") };
        }

        using IDisposable slot = await _control.EnterMutationAsync(ct).ConfigureAwait(false);
        var outcome = await client.ReplaceExclusionsAsync(new()
        {
            RootId = current.RootId,
            ExpectedPolicyRevision = current.PolicyRevision,
            Rules = state.DraftRules,
            ConfirmScopeExpansion = confirmScopeExpansion,
        }, ct).ConfigureAwait(false);
        if (outcome.Value is not { } result)
        {
            return state with
            {
                PolicyNeedsReload = PolicyNeedsReload(outcome.Status),
                PolicyNotice = SettingsNotice.From(outcome.Status, outcome.Error),
            };
        }
        return state with
        {
            SavedPolicy = result.Snapshot,
            DraftRules = result.Snapshot.Rules.ToImmutableArray(),
            PolicyNeedsReload = false,
            Reconciliation = result.Reconciliation,
            PolicyNotice = new(result.Reconciliation switch
            {
                ExclusionReconciliation.Queued => "Rules saved. Reconciliation queued, not complete.",
                ExclusionReconciliation.Deferred => "Rules saved. Reconciliation deferred until the root is eligible.",
                _ => "The saved rules did not change.",
            }),
        };
    }, token);

    private Task SaveIntervalCoreAsync(bool reset, bool confirmed, CancellationToken token) => RunAsync(async (state, ct) =>
    {
        if (state.IntervalNeedsReload)
        {
            return state with { IntervalNotice = new("Reload saved local settings before saving.") };
        }
        UpdateLocalSettingsRequest edit;
        if (reset)
        {
            if (!confirmed || !state.CanResetMalformed)
            {
                return state with { IntervalNotice = new("Only a confirmed reset of known malformed settings is allowed.") };
            }
            edit = new() { ResetMalformed = true };
        }
        else
        {
            if (state.SavedInterval is not { } current)
            {
                return state with { IntervalNotice = new("Load supported local settings before saving.") };
            }
            if (state.DraftInterval is not int minutes || !LocalIndexSettings.IsValidInterval(minutes))
            {
                return state with { IntervalNotice = new("Enter a whole number from 30 to 120 minutes.") };
            }
            edit = new() { IntervalMinutes = minutes, ExpectedRevision = current.Revision };
        }

        using IDisposable slot = await _control.EnterMutationAsync(ct).ConfigureAwait(false);
        var outcome = await client.SaveAsync(edit, ct).ConfigureAwait(false);
        return outcome.Value is { } result
            ? state with
            {
                SavedInterval = result,
                DraftInterval = result.IntervalMinutes,
                CanResetMalformed = false,
                IntervalNotice = new("Local reconciliation interval saved."),
            }
            : state with
            {
                SavedInterval = outcome.Status is OwnerSettingsStatus.MalformedSettings or OwnerSettingsStatus.UnsupportedSettingsFormat
                    ? null : state.SavedInterval,
                IntervalNeedsReload = NeedsReload(outcome.Status) || outcome.Status == OwnerSettingsStatus.UnsupportedSettingsFormat,
                CanResetMalformed = outcome.Status == OwnerSettingsStatus.MalformedSettings,
                IntervalNotice = SettingsNotice.From(outcome.Status, outcome.Error),
            };
    }, token);

    private static bool SameRules(IEnumerable<ExclusionRule> left, IEnumerable<ExclusionRule> right) =>
        left.Select(static rule => (rule.RelativePath, rule.Recursive)).SequenceEqual(right.Select(static rule => (rule.RelativePath, rule.Recursive)));

    private static bool NeedsReload(OwnerSettingsStatus status) => status is OwnerSettingsStatus.OutcomeUnknown or OwnerSettingsStatus.Conflict;

    private static bool PolicyNeedsReload(OwnerSettingsStatus status) =>
        NeedsReload(status) || status is OwnerSettingsStatus.MalformedPolicy or OwnerSettingsStatus.RootNotFound;

    private void Edit(Func<SettingsState, SettingsState> update)
    {
        lock (_sync)
        {
            RequireIdle();
            _state = update(_state);
        }
    }

    private Task RunAsync(Func<SettingsState, CancellationToken, Task<SettingsState>> operation, CancellationToken token)
    {
        lock (_sync)
        {
            RequireIdle();
            _state = _state with { Busy = true };
            return _active = ExecuteAsync(_state, operation, token);
        }
    }

    private async Task ExecuteAsync(SettingsState before, Func<SettingsState, CancellationToken, Task<SettingsState>> operation,
        CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
            linked.Token.ThrowIfCancellationRequested();
            SettingsState updated = await operation(before, linked.Token).ConfigureAwait(false);
            lock (_sync)
            {
                _state = updated;
            }
        }
        finally
        {
            lock (_sync)
            {
                _state = _state with { Busy = false };
                _active = null;
            }
        }
    }

    private void RequireIdle()
    {
        ObjectDisposedException.ThrowIf(_closing is not null, this);
        if (_active is not null)
        {
            throw new InvalidOperationException("A settings operation is already in progress.");
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            return new(_closing ??= CloseAsync(_active));
        }
    }

    private async Task CloseAsync(Task? active)
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            if (active is not null)
            {
                await active.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
