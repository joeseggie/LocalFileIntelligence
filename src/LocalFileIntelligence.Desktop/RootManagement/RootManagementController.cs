using System.Collections.Immutable;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.Desktop.RootManagement;

internal sealed class RootManagementController(IRootManagementClient client, IRootFolderPicker picker,
    IRootConfirmation confirmation, Func<Action, bool> tryPost, OwnerControlAdmission admission,
    TimeProvider? clock = null) : IAsyncDisposable
{
    private const int MaximumRoots = 32;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private RootManagementState _state = new();
    private Task<bool>? _active;
    private Task? _closing;

    internal event Action<RootManagementState>? StateChanged;

    internal RootManagementState State
    {
        get { lock (_gate) { return _state; } }
    }

    internal bool Select(long? rootId)
    {
        RootManagementState selected;
        lock (_gate)
        {
            if (_closing is not null || _active is not null || rootId is not null && !_state.Roots.Any(root => root.RootId == rootId))
            {
                return false;
            }

            selected = _state = _state with { SelectedRootId = rootId };
        }

        return Publish(selected);
    }

    internal Task<bool> RefreshAsync() => StartAsync(mutation: false, needsSelection: false,
        (_, token) => RefreshCoreAsync(null, token));

    internal Task<bool> RegisterAsync() => StartAsync(mutation: true, needsSelection: false, async (_, token) =>
    {
        using IDisposable reservation = admission.BeginMutation();
        string? path = await picker.PickAsync(token).ConfigureAwait(false);
        if (path is null || !await ConfirmAsync(RootAction.Register, path, token).ConfigureAwait(false))
        {
            return;
        }

        var outcome = await client.EnrollAsync(new() { SelectedPath = path }, token).ConfigureAwait(false);
        if (outcome is { State: RootControlState.Succeeded, Result: { } registered })
        {
            bool alreadyRegistered = registered.Enabled || State.Roots.Any(root => root.RootId == registered.RootId);
            Upsert(registered, RootManagementCopy.Registered(alreadyRegistered));
        }
        else
        {
            await FailedAsync(outcome, token).ConfigureAwait(false);
        }
    });

    internal Task<bool> SetEnabledAsync(bool enabled) => WithSelectionAsync(async (root, token) =>
    {
        using IDisposable reservation = admission.BeginMutation();
        if (!await ConfirmAsync(enabled ? RootAction.Enable : RootAction.Disable, root.CanonicalPath, token).ConfigureAwait(false))
        {
            return;
        }

        var outcome = await client.SetEnabledAsync(new() { RootId = root.RootId, Enabled = enabled }, token).ConfigureAwait(false);
        if (outcome is { State: RootControlState.Succeeded, Result: { } managed }
            && managed.RootId == root.RootId && managed.Enabled == enabled)
        {
            Upsert(managed, RootManagementCopy.Enablement(enabled));
        }
        else
        {
            await FailedAsync(outcome, token).ConfigureAwait(false);
        }
    });

    internal Task<bool> RemoveAsync() => WithSelectionAsync(async (root, token) =>
    {
        using IDisposable reservation = admission.BeginMutation();
        if (!await ConfirmAsync(RootAction.Remove, root.CanonicalPath, token).ConfigureAwait(false))
        {
            return;
        }

        var outcome = await client.RemoveAsync(new() { RootId = root.RootId }, token).ConfigureAwait(false);
        if (outcome is { State: RootControlState.Succeeded, Result: { } removed } && removed.RootId == root.RootId)
        {
            Update(state => state with
            {
                Roots = state.Roots.Remove(root),
                SelectedRootId = null,
                Notice = new(RootControlState.Succeeded, "Root removed."),
            });
        }
        else
        {
            await FailedAsync(outcome, token).ConfigureAwait(false);
        }
    });

    internal Task<bool> ReindexAsync() => WithSelectionAsync(async (root, token) =>
    {
        using IDisposable reservation = admission.BeginMutation();
        var outcome = await client.ReindexAsync(new() { RootId = root.RootId }, token).ConfigureAwait(false);
        if (outcome is { State: RootControlState.Succeeded, Result: { } queued } && queued.RootId == root.RootId)
        {
            Update(state => state with { Notice = new(RootControlState.Succeeded, RootManagementCopy.Reindex(queued.Disposition)) });
        }
        else
        {
            await FailedAsync(outcome, token).ConfigureAwait(false);
        }
    });

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new(_closing ??= CloseAsync(_lifetime.CancelAsync(), _active));
        }
    }

    private async Task CloseAsync(Task cancellation, Task? active)
    {
        try
        {
            await Task.WhenAll(cancellation, active ?? Task.CompletedTask).ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private async Task<bool> ConfirmAsync(RootAction action, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool confirmed = await confirmation.ConfirmAsync(RootManagementCopy.Confirm(action, path), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return confirmed;
    }

    private void Upsert(ManagedRoot root, string message) => Update(state => state with
    {
        Roots = [.. state.Roots.Where(item => item.RootId != root.RootId).Append(root).OrderBy(static item => item.RootId)],
        SelectedRootId = root.RootId,
        Notice = new(RootControlState.Succeeded, message),
    });

    private async Task FailedAsync<T>(RootControlOutcome<T> outcome, CancellationToken token) where T : class
    {
        if (outcome.State == RootControlState.Succeeded)
        {
            outcome = outcome with { State = RootControlState.Uncertain, Result = null };
        }

        RootManagementNotice notice = RootManagementCopy.Describe(outcome);
        Update(state => WithFailure(state, notice) with { RequiresRefresh = notice.Status == RootControlState.Uncertain });
        if (outcome.Authenticated && !token.IsCancellationRequested)
        {
            await RefreshCoreAsync(notice, token).ConfigureAwait(false);
        }
    }

    private async Task RefreshCoreAsync(RootManagementNotice? previous, CancellationToken token)
    {
        ImmutableArray<ManagedRoot>.Builder rows = ImmutableArray.CreateBuilder<ManagedRoot>(MaximumRoots);
        long after = 0;
        for (int pageIndex = 0; pageIndex <= MaximumRoots; pageIndex++)
        {
            using IDisposable? read = await admission.WaitForReadAsync(clock ?? TimeProvider.System, token).ConfigureAwait(false);
            if (read is null)
            {
                RootManagementNotice failure = new(RootControlState.Busy,
                    "Another owner read is in progress. Refresh the registrations to try again.");
                Update(state => FailedRefresh(state, failure, previous));
                return;
            }

            var outcome = await client.ListAsync(new() { AfterRootId = after, Limit = MaximumRoots }, token).ConfigureAwait(false);
            if (outcome is not { State: RootControlState.Succeeded, Result: { } page })
            {
                RootManagementNotice failure = RootManagementCopy.Describe(outcome);
                Update(state => FailedRefresh(state, failure, previous));
                return;
            }

            long last = after;
            foreach (ManagedRoot root in page.Roots)
            {
                if (rows.Count == MaximumRoots || root.RootId <= last)
                {
                    InvalidPage();
                    return;
                }

                rows.Add(root);
                last = root.RootId;
            }

            if (page.NextAfterRootId is null)
            {
                Update(state => state with
                {
                    Roots = rows.ToImmutable(),
                    SelectedRootId = rows.Any(root => root.RootId == state.SelectedRootId) ? state.SelectedRootId : null,
                    HasSnapshot = true,
                    RequiresRefresh = false,
                    RefreshIssue = null,
                    Notice = state.RequiresRefresh ? new(RootControlState.Succeeded,
                        "Registrations refreshed. The previous action was not retried. A list cannot confirm whether a reindex ran.")
                        : previous,
                });
                return;
            }

            if (last == after || page.NextAfterRootId != last)
            {
                break;
            }

            after = last;
        }

        InvalidPage();

        void InvalidPage() => Update(state => FailedRefresh(state, new(RootControlState.InvalidMessage,
            "The service returned an invalid continuation. Refresh from the start."), previous));
    }

    private static RootManagementState FailedRefresh(RootManagementState state, RootManagementNotice failure,
        RootManagementNotice? previous) => WithFailure(state, failure) with { Notice = previous ?? failure, RefreshIssue = failure };

    private static RootManagementState WithFailure(RootManagementState state, RootManagementNotice notice) =>
        notice.Status is RootControlState.Denied or RootControlState.IdentityUnverified or RootControlState.CapabilityUnavailable
            ? state with { Notice = notice, Roots = [], HasSnapshot = false, SelectedRootId = null }
            : state with { Notice = notice };

    private Task<bool> WithSelectionAsync(Func<ManagedRoot, CancellationToken, Task> run) =>
        StartAsync(mutation: true, needsSelection: true, (root, token) =>
            run(root ?? throw new InvalidOperationException("The selected root is missing."), token));

    private Task<bool> StartAsync(bool mutation, bool needsSelection, Func<ManagedRoot?, CancellationToken, Task> run)
    {
        lock (_gate)
        {
            if (_closing is not null || _active is not null || mutation && _state.RequiresRefresh)
            {
                return Task.FromResult(false);
            }

            ManagedRoot? root = needsSelection ? _state.Roots.FirstOrDefault(root => root.RootId == _state.SelectedRootId) : null;
            if (needsSelection && root is null)
            {
                return Task.FromResult(false);
            }

            _state = _state with { IsWorking = true, RefreshIssue = null };
            return _active = RunAsync(run, root, _state, _lifetime.Token);
        }
    }

    private async Task<bool> RunAsync(Func<ManagedRoot?, CancellationToken, Task> run, ManagedRoot? root,
        RootManagementState started, CancellationToken token)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            if (!token.IsCancellationRequested && Publish(started))
            {
                await run(root, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Update(state => state with
            {
                Notice = new(RootControlState.InvalidMessage,
                "The local root management action could not be completed.")
            });
        }
        finally
        {
            RootManagementState finished;
            lock (_gate)
            {
                _active = null;
                finished = _state = _state with { IsWorking = false };
            }

            if (!token.IsCancellationRequested)
            {
                Publish(finished);
            }
        }

        return true;
    }

    private void Update(Func<RootManagementState, RootManagementState> update)
    {
        lock (_gate)
        {
            if (_closing is null)
            {
                _state = update(_state);
            }
        }
    }

    private bool Publish(RootManagementState state)
    {
        if (_lifetime.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            if (tryPost(() => NotifyCurrent(state)))
            {
                return true;
            }
        }
        catch (InvalidOperationException)
        {
        }

        Update(current => current with
        {
            Notice = new(RootControlState.InvalidMessage,
            "The desktop can no longer display root management updates.")
        });
        return false;
    }

    private void NotifyCurrent(RootManagementState state)
    {
        Action<RootManagementState>? notify;
        lock (_gate)
        {
            notify = _closing is null && ReferenceEquals(state, _state) ? StateChanged : null;
        }

        notify?.Invoke(state);
    }
}
