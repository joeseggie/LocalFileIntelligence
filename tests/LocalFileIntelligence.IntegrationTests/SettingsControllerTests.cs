using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.Settings;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SettingsControllerTests
{
    [Fact]
    public async Task ExclusionDraftSurvivesRejectionAndAnUncertainSaveThenAdoptsCommittedSpelling()
    {
        Client client = new();
        await using SettingsController controller = new(client, new());
        await controller.LoadExclusionsAsync(1);
        controller.SetExclusionDraft([new() { RelativePath = "cache", Recursive = false }, SettingsController.NewFolderRule("draft")]);
        var preview = Assert.IsType<ExclusionDraftPreview>(controller.PreviewExclusions());
        Assert.True(Assert.Single(preview.ScopeExpansions).Recursive);
        await controller.SaveExclusionsAsync(false);
        Assert.Empty(client.Edits);

        client.PolicyStatus = OwnerSettingsStatus.RuleUnverified;
        await controller.SaveExclusionsAsync(true);
        Assert.True(Assert.Single(client.Edits).ConfirmScopeExpansion);
        Assert.Equal(1, controller.State.PolicyNotice?.RuleIndex);
        Assert.Equal("draft", controller.State.DraftRules[1].RelativePath);

        client.PolicyStatus = OwnerSettingsStatus.OutcomeUnknown;
        await controller.SaveExclusionsAsync(true);
        Assert.True(controller.State.PolicyNeedsReload);
        await controller.SaveExclusionsAsync(true);
        Assert.Equal(2, client.Edits.Count);
        client.PolicyStatus = OwnerSettingsStatus.Ready;
        await controller.LoadExclusionsAsync(1);
        Assert.False(controller.State.PolicyNeedsReload);
        Assert.Equal("draft", controller.State.DraftRules[1].RelativePath);
        await controller.SaveExclusionsAsync(true);
        Assert.Equal("Draft", controller.State.DraftRules[1].RelativePath);
        Assert.Equal(ExclusionReconciliation.Queued, controller.State.Reconciliation);
        Assert.Contains("not complete", controller.State.PolicyNotice?.Message);
    }

    [Fact]
    public async Task AResetRequiresMalformedStateAndExplicitConfirmation()
    {
        Client client = new() { IntervalStatus = OwnerSettingsStatus.UnsupportedSettingsFormat };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        Assert.False(controller.State.CanResetMalformed);
        await controller.ResetMalformedIntervalAsync(true);
        Assert.Empty(client.Saves);

        client.IntervalStatus = OwnerSettingsStatus.MalformedSettings;
        await controller.LoadIntervalAsync();
        Assert.True(controller.State.CanResetMalformed);
        await controller.ResetMalformedIntervalAsync(false);
        Assert.Empty(client.Saves);
        client.IntervalStatus = OwnerSettingsStatus.Ready;
        await controller.ResetMalformedIntervalAsync(true);
        Assert.True(Assert.Single(client.Saves).ResetMalformed);
        Assert.Equal(30, controller.State.DraftInterval);
        controller.SetIntervalDraft(121);
        await controller.SaveIntervalAsync();
        Assert.Equal(121, controller.State.DraftInterval);
        Assert.Single(client.Saves);
    }

    [Theory]
    [InlineData(OwnerSettingsStatus.Busy, true)]
    [InlineData(OwnerSettingsStatus.TimedOut, true)]
    [InlineData(OwnerSettingsStatus.Unavailable, true)]
    [InlineData(OwnerSettingsStatus.OutcomeUnknown, false)]
    [InlineData(OwnerSettingsStatus.Conflict, false)]
    [InlineData(OwnerSettingsStatus.UnsupportedSettingsFormat, false)]
    [InlineData(OwnerSettingsStatus.Denied, false)]
    public async Task OnlyKnownTransientResetFailuresAllowRetryWithoutReload(OwnerSettingsStatus failure, bool retry)
    {
        Client client = new() { IntervalStatus = OwnerSettingsStatus.MalformedSettings, SaveStatus = failure };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        await controller.ResetMalformedIntervalAsync(true);
        Assert.Equal(retry, controller.State.CanResetMalformed);
        Assert.Null(controller.State.SavedInterval);

        client.SaveStatus = OwnerSettingsStatus.Ready;
        await controller.ResetMalformedIntervalAsync(true);
        Assert.Equal(retry ? 2 : 1, client.Saves.Count);
        Assert.All(client.Saves, static edit => Assert.True(edit.ResetMalformed));
        Assert.Equal(retry ? 30 : null, controller.State.SavedInterval?.IntervalMinutes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedIntervalWithUnchangedRevisionRequiresReloadButNoOpDoesNot(bool defaultRevision)
    {
        Guid revision = defaultRevision ? Guid.Empty : Guid.NewGuid();
        Client client = new()
        {
            Interval = new() { IntervalMinutes = 30, Revision = revision },
            Save = (edit, _) => Task.FromResult(new OwnerSettingsOutcome<LocalSettingsSnapshot>(OwnerSettingsStatus.Ready,
                new() { IntervalMinutes = edit.IntervalMinutes!.Value, Revision = revision })),
        };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();

        await controller.SaveIntervalAsync();
        Assert.False(controller.State.IntervalNeedsReload);
        Assert.Equal(30, controller.State.SavedInterval?.IntervalMinutes);

        controller.SetIntervalDraft(60);
        await controller.SaveIntervalAsync();
        Assert.True(controller.State.IntervalNeedsReload);
        Assert.Equal(OwnerSettingsStatus.OutcomeUnknown, controller.State.IntervalNotice?.Status);
        Assert.Equal(30, controller.State.SavedInterval?.IntervalMinutes);
        Assert.Equal(60, controller.State.DraftInterval);
        await controller.SaveIntervalAsync();
        Assert.Equal(2, client.Saves.Count);

        client.Interval = new() { IntervalMinutes = 60, Revision = Guid.NewGuid() };
        await controller.LoadIntervalAsync();
        Assert.False(controller.State.IntervalNeedsReload);
        Assert.Equal(60, controller.State.SavedInterval?.IntervalMinutes);
    }

    [Fact]
    public async Task ChangedIntervalWithFreshRevisionIsAdopted()
    {
        Guid previous = Guid.NewGuid();
        Client client = new() { Interval = new() { IntervalMinutes = 30, Revision = previous } };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        controller.SetIntervalDraft(60);
        await controller.SaveIntervalAsync();

        Assert.False(controller.State.IntervalNeedsReload);
        Assert.Equal(60, controller.State.SavedInterval?.IntervalMinutes);
        Assert.NotEqual(previous, controller.State.SavedInterval?.Revision);
        Assert.Equal(60, controller.State.DraftInterval);
    }

    [Theory]
    [InlineData(OwnerSettingsStatus.MalformedSettings, false, false)]
    [InlineData(OwnerSettingsStatus.MalformedSettings, false, true)]
    [InlineData(OwnerSettingsStatus.UnsupportedSettingsFormat, false, false)]
    [InlineData(OwnerSettingsStatus.UnsupportedSettingsFormat, false, true)]
    [InlineData(OwnerSettingsStatus.MalformedSettings, true, false)]
    [InlineData(OwnerSettingsStatus.MalformedSettings, true, true)]
    [InlineData(OwnerSettingsStatus.UnsupportedSettingsFormat, true, false)]
    [InlineData(OwnerSettingsStatus.UnsupportedSettingsFormat, true, true)]
    public async Task UnreadableIntervalDropsOnlyUntouchedDrafts(OwnerSettingsStatus failure, bool duringSave, bool edited)
    {
        Client client = new();
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        if (edited)
        {
            controller.SetIntervalDraft(60);
        }

        if (duringSave)
        {
            client.SaveStatus = failure;
            await controller.SaveIntervalAsync();
        }
        else
        {
            client.IntervalStatus = failure;
            await controller.LoadIntervalAsync();
        }
        Assert.Null(controller.State.SavedInterval);
        Assert.Equal(edited ? 60 : null, controller.State.DraftInterval);

        client.IntervalStatus = OwnerSettingsStatus.Ready;
        client.Interval = new() { IntervalMinutes = 90, Revision = Guid.NewGuid() };
        await controller.LoadIntervalAsync();
        Assert.Equal(edited ? 60 : 90, controller.State.DraftInterval);
        Assert.Equal(90, controller.State.SavedInterval?.IntervalMinutes);
    }

    [Theory]
    [InlineData(OwnerSettingsStatus.MalformedSettings)]
    [InlineData(OwnerSettingsStatus.UnsupportedSettingsFormat)]
    public async Task ClearedIntervalDraftSurvivesUnreadableAndThenValidReads(OwnerSettingsStatus failure)
    {
        Client client = new();
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        Assert.Equal(30, controller.State.DraftInterval);
        controller.SetIntervalDraft(null);

        client.IntervalStatus = failure;
        await controller.LoadIntervalAsync();
        await controller.LoadIntervalAsync();
        Assert.Null(controller.State.DraftInterval);

        client.IntervalStatus = OwnerSettingsStatus.Ready;
        client.Interval = new() { IntervalMinutes = 90, Revision = Guid.NewGuid() };
        await controller.LoadIntervalAsync();
        Assert.Null(controller.State.DraftInterval);
        Assert.Equal(90, controller.State.SavedInterval?.IntervalMinutes);
        await controller.SaveIntervalAsync();
        Assert.Empty(client.Saves);
        Assert.Contains("30 to 120", controller.State.IntervalNotice?.Message);
    }

    [Theory]
    [InlineData(OwnerSettingsStatus.OutcomeUnknown)]
    [InlineData(OwnerSettingsStatus.Conflict)]
    public async Task UncertainIntervalSaveRequiresReloadAndKeepsDraft(OwnerSettingsStatus failure)
    {
        Client client = new() { SaveStatus = failure };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        controller.SetIntervalDraft(60);
        await controller.SaveIntervalAsync();
        Assert.True(controller.State.IntervalNeedsReload);
        await controller.SaveIntervalAsync();
        Assert.Single(client.Saves);

        client.IntervalStatus = OwnerSettingsStatus.Busy;
        await controller.LoadIntervalAsync();
        Assert.True(controller.State.IntervalNeedsReload);

        client.IntervalStatus = OwnerSettingsStatus.Ready;
        client.Interval = new() { IntervalMinutes = 90, Revision = Guid.NewGuid() };
        await controller.LoadIntervalAsync();
        Assert.False(controller.State.IntervalNeedsReload);
        Assert.Equal(60, controller.State.DraftInterval);
        Assert.Equal(90, controller.State.SavedInterval?.IntervalMinutes);
    }

    [Theory]
    [InlineData(OwnerSettingsStatus.Busy, "Reload", "No edit was saved")]
    [InlineData(OwnerSettingsStatus.TimedOut, "The read timed out", "The save timed out before it was sent")]
    public async Task NoticesDistinguishBusyAndTimedOutReadsFromWrites(OwnerSettingsStatus status, string readNotice, string writeNotice)
    {
        Client client = new() { IntervalStatus = status, SaveStatus = status };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync();
        Assert.Contains(readNotice, controller.State.IntervalNotice?.Message);
        Assert.DoesNotContain(writeNotice, controller.State.IntervalNotice?.Message);

        client.IntervalStatus = OwnerSettingsStatus.Ready;
        await controller.LoadIntervalAsync();
        controller.SetIntervalDraft(60);
        await controller.SaveIntervalAsync();
        Assert.Contains(writeNotice, controller.State.IntervalNotice?.Message);
    }

    [Theory]
    [InlineData("cache/logs", true, true)]
    [InlineData("cache/logs", false, false)]
    [InlineData("../cache/logs", true, false)]
    public async Task OnlyEquivalentDraftRulesAllowRootSwitchWithoutDiscard(string path, bool recursive, bool canSwitch)
    {
        Client client = new()
        {
            StoredRules = [new() { RelativePath = @"Cache\Logs", Recursive = true }, new() { RelativePath = "Note.txt", Recursive = false }],
        };
        await using SettingsController controller = new(client, new());
        await controller.LoadExclusionsAsync(1);
        controller.SetExclusionDraft([new() { RelativePath = "note.txt", Recursive = false }, new() { RelativePath = path, Recursive = recursive }]);
        await controller.LoadExclusionsAsync(2);
        Assert.Equal(canSwitch ? 2L : 1L, controller.State.SavedPolicy?.RootId);
        if (!canSwitch)
        {
            Assert.Equal(path, controller.State.DraftRules[1].RelativePath);
            Assert.Contains("discard", controller.State.PolicyNotice?.Message);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 255)]
    [InlineData(true, 1)]
    [InlineData(true, 255)]
    public async Task InvalidAndDuplicateDraftsIdentifyTheInputRowWithoutSending(bool duplicate, int invalidIndex)
    {
        Client client = new();
        await using SettingsController controller = new(client, new());
        await controller.LoadExclusionsAsync(1);
        ExclusionRule[] draft = Enumerable.Range(0, invalidIndex + 1)
            .Select(i => new ExclusionRule { RelativePath = $"entry{i}", Recursive = false }).ToArray();
        draft[invalidIndex] = new()
        {
            RelativePath = duplicate ? "ENTRY0" : @"..\invalid",
            Recursive = true,
        };
        controller.SetExclusionDraft(draft);

        ExclusionDraftPreview preview = Assert.IsType<ExclusionDraftPreview>(controller.PreviewExclusions());
        Assert.Equal(duplicate ? ExclusionDraftIssue.DuplicatePath : ExclusionDraftIssue.InvalidPath, preview.Issue);
        Assert.Equal(invalidIndex, preview.RuleIndex);
        await controller.SaveExclusionsAsync(true);
        Assert.Equal(invalidIndex, controller.State.PolicyNotice?.RuleIndex);
        Assert.Equal(draft, controller.State.DraftRules);
        Assert.Empty(client.Edits);
    }

    [Theory]
    [InlineData(128, false)]
    [InlineData(129, true)]
    public async Task NewDeepDraftIdentifiesItsInputRowOnlyBeyondTheDepthLimit(int components, bool invalid)
    {
        Client client = new();
        await using SettingsController controller = new(client, new());
        await controller.LoadExclusionsAsync(1);
        ExclusionRule[] draft =
        [
            new() { RelativePath = "Cache", Recursive = true },
            new() { RelativePath = string.Join('\\', Enumerable.Repeat("x", components)), Recursive = false },
        ];
        controller.SetExclusionDraft(draft);

        ExclusionDraftPreview preview = Assert.IsType<ExclusionDraftPreview>(controller.PreviewExclusions());
        Assert.Equal(invalid ? ExclusionDraftIssue.InvalidPath : null, preview.Issue);
        Assert.Equal(invalid ? 1 : null, preview.RuleIndex);
        if (invalid)
        {
            await controller.SaveExclusionsAsync(true);
            Assert.Equal(1, controller.State.PolicyNotice?.RuleIndex);
            Assert.Equal(draft, controller.State.DraftRules);
            Assert.Empty(client.Edits);
        }
    }

    [Fact]
    public async Task TooManyDraftRulesHaveNoMisleadingRowAndAreNotSent()
    {
        Client client = new();
        await using SettingsController controller = new(client, new());
        await controller.LoadExclusionsAsync(1);
        ExclusionRule[] draft = Enumerable.Range(0, 257)
            .Select(i => new ExclusionRule { RelativePath = $"entry{i}", Recursive = false }).ToArray();
        controller.SetExclusionDraft(draft);

        ExclusionDraftPreview preview = Assert.IsType<ExclusionDraftPreview>(controller.PreviewExclusions());
        Assert.Equal(ExclusionDraftIssue.TooLarge, preview.Issue);
        Assert.Null(preview.RuleIndex);
        await controller.SaveExclusionsAsync(true);
        Assert.Null(controller.State.PolicyNotice?.RuleIndex);
        Assert.Equal(draft, controller.State.DraftRules);
        Assert.Empty(client.Edits);
    }

    [Fact]
    public async Task ActiveAndPendingMutationsSkipDashboardPollingWithoutMarkingTheReadFailed()
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        OwnerControlGate gate = new();
        using IDisposable first = Assert.IsAssignableFrom<IDisposable>(gate.TryEnterPoll());
        Task<IDisposable> pendingMutation = gate.EnterMutationAsync(test.Token);
        Assert.False(pendingMutation.IsCompleted);
        Assert.Null(gate.TryEnterPoll());

        first.Dispose();
        using IDisposable mutation = await pendingMutation;
        TaskCompletionSource armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource polled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestClock clock = new() { TimerCreated = _ => armed.TrySetResult() };
        await using DashboardRefreshController dashboard = new(_ =>
        {
            polled.TrySetResult();
            return Task.FromResult(new DashboardReadOutcome(DashboardReadState.Starting));
        }, clock, action => { action(); return true; }, OwnerControlAdmission.Shared, gate);
        dashboard.SetVisible(true);
        await armed.Task.WaitAsync(test.Token);
        Assert.False(polled.Task.IsCompleted);
        Assert.False(dashboard.State.IsRefreshing);
        Assert.Null(dashboard.State.PauseReason);
        mutation.Dispose();
        dashboard.Refresh();
        await polled.Task.WaitAsync(test.Token);
    }

    [Fact]
    public async Task ClosingTheControllerCancelsAndDrainsAnIssuedEditWithoutStartingAnother()
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Client client = new()
        {
            Save = async (_, token) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The delay should have observed cancellation.");
            },
        };
        await using SettingsController controller = new(client, new());
        await controller.LoadIntervalAsync(test.Token);
        controller.SetIntervalDraft(60);
        Task saving = controller.SaveIntervalAsync(test.Token);
        Assert.True(controller.State.Busy);
        await entered.Task.WaitAsync(test.Token);
        Assert.Throws<InvalidOperationException>(() => { _ = controller.SaveIntervalAsync(test.Token); });
        Assert.Throws<InvalidOperationException>(() => { _ = controller.LoadIntervalAsync(test.Token); });
        Assert.Throws<InvalidOperationException>(() => controller.SetIntervalDraft(90));
        Assert.Equal(60, controller.State.DraftInterval);
        await controller.DisposeAsync().AsTask().WaitAsync(test.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving);
        Assert.Single(client.Saves);
        Assert.False(controller.State.Busy);
    }

    [Theory]
    [InlineData("\u023A", "\u2C65", 100, 245)]
    [InlineData("a", "\U0001F4C4", 100, 70)]
    public void ExclusionByteBudgetChecksTheVerifiedSpellingAndSupplementaryNames(string input, string canonical, int count, int repeat)
    {
        Assert.True(ExclusionEdits.FitsReplacement(1, Rules(input)));
        Assert.False(ExclusionEdits.FitsReplacement(1, Rules(canonical)));

        ExclusionRule[] Rules(string spelling) => Enumerable.Range(0, count).Select(i => new ExclusionRule
        {
            RelativePath = string.Concat(Enumerable.Repeat(spelling, repeat)) + i,
            Recursive = false,
        }).ToArray();
    }

    private sealed class Client : IOwnerSettingsClient
    {
        internal OwnerSettingsStatus IntervalStatus { get; set; }
        internal OwnerSettingsStatus SaveStatus { get; set; }
        internal OwnerSettingsStatus PolicyStatus { get; set; }
        internal LocalSettingsSnapshot Interval { get; set; } = new() { IntervalMinutes = 30, Revision = Guid.Empty };
        internal IReadOnlyList<ExclusionRule> StoredRules { get; init; } = [new() { RelativePath = "Cache", Recursive = true }];
        internal Func<UpdateLocalSettingsRequest, CancellationToken, Task<OwnerSettingsOutcome<LocalSettingsSnapshot>>>? Save { get; init; }
        internal List<ReplaceRootExclusionsRequest> Edits { get; } = [];
        internal List<UpdateLocalSettingsRequest> Saves { get; } = [];

        public Task<OwnerSettingsOutcome<LocalSettingsSnapshot>> ReadAsync(CancellationToken token) =>
            Task.FromResult(IntervalStatus == OwnerSettingsStatus.Ready
                ? new OwnerSettingsOutcome<LocalSettingsSnapshot>(IntervalStatus, Interval)
                : new(IntervalStatus));

        public Task<OwnerSettingsOutcome<LocalSettingsSnapshot>> SaveAsync(UpdateLocalSettingsRequest edit, CancellationToken token)
        {
            Saves.Add(edit);
            return Save?.Invoke(edit, token) ?? Task.FromResult(SaveStatus == OwnerSettingsStatus.Ready
                ? new OwnerSettingsOutcome<LocalSettingsSnapshot>(SaveStatus, new() { IntervalMinutes = edit.IntervalMinutes ?? 30, Revision = Guid.NewGuid() })
                : new(SaveStatus));
        }

        public Task<OwnerSettingsOutcome<ListManagedRootsResult>> ListRootsAsync(long afterRootId, CancellationToken token) =>
            throw new InvalidOperationException("This fixture does not list roots.");

        public Task<OwnerSettingsOutcome<RootExclusionsSnapshot>> ReadExclusionsAsync(long rootId, CancellationToken token) =>
            Task.FromResult(new OwnerSettingsOutcome<RootExclusionsSnapshot>(OwnerSettingsStatus.Ready, new()
            {
                RootId = rootId,
                PolicyRevision = 1,
                Rules = StoredRules,
            }));

        public Task<OwnerSettingsOutcome<ReplaceRootExclusionsResult>> ReplaceExclusionsAsync(ReplaceRootExclusionsRequest edit,
            CancellationToken token)
        {
            Edits.Add(edit);
            return Task.FromResult(PolicyStatus switch
            {
                OwnerSettingsStatus.Ready => new OwnerSettingsOutcome<ReplaceRootExclusionsResult>(PolicyStatus, new()
                {
                    Snapshot = new()
                    {
                        RootId = edit.RootId,
                        PolicyRevision = edit.ExpectedPolicyRevision + 1,
                        Rules = [new() { RelativePath = "Cache", Recursive = false }, new() { RelativePath = "Draft", Recursive = true }],
                    },
                    Reconciliation = ExclusionReconciliation.Queued,
                }),
                OwnerSettingsStatus.RuleUnverified => new(PolicyStatus, Error: IpcError.Create(IpcErrorCodes.ExclusionPathUnverified,
                    Guid.NewGuid(), false, new() { Index = 1, Reason = ExclusionRuleFailure.Missing })),
                _ => new(PolicyStatus),
            });
        }
    }
}
