using System.Collections.Concurrent;
using System.Threading.Channels;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Desktop;
using LocalFileIntelligence.Desktop.Dashboard;
using LocalFileIntelligence.Desktop.RootManagement;
using LocalFileIntelligence.Infrastructure.Ipc;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class RootManagementControllerTests
{
    [Fact]
    public async Task SelectionAndRegistrationNeverImplyConsentToEnable()
    {
        FakeClient client = new();
        ManagedRoot before = Root(1, @"C:\Synthetic\Existing", true);
        ManagedRoot registered = Root(2, @"C:\Synthetic\Canonical");
        client.Pages.Enqueue(Page([before]));
        var picker = new Picker();
        var confirmation = new Confirmations();
        await using RootManagementController controller = new(client, picker, confirmation, PostInline, new());
        Assert.True(await controller.RefreshAsync());
        Assert.Null(controller.State.SelectedRootId);
        Assert.False(await controller.SetEnabledAsync(true));

        Assert.True(await controller.RegisterAsync()); // Picker cancelled.
        Assert.Empty(confirmation.Requests);
        picker.Path = @"C:\Synthetic\canonical\";
        confirmation.Allow = false;
        Assert.True(await controller.RegisterAsync());
        Assert.Empty(client.Enrollments);
        Assert.Equal(picker.Path, Assert.Single(confirmation.Requests).Path);

        confirmation.Allow = true;
        client.Enrollment = Ok(registered);
        Assert.True(await controller.RegisterAsync());
        Assert.Equal(picker.Path, Assert.Single(client.Enrollments));
        Assert.Equal("Folder registered. Registration alone doesn't index it.", controller.State.Notice?.Message);
        Assert.Equal("Registered, not indexing", RootManagementState.RegistrationLabel(controller.State.Roots[1]));
        Assert.Equal(2, controller.State.SelectedRootId);

        confirmation.Allow = false;
        Assert.True(await controller.SetEnabledAsync(true));
        RootConfirmation consent = confirmation.Requests[^1];
        Assert.Equal(RootAction.Enable, consent.Action);
        Assert.Equal(registered.CanonicalPath, consent.Path);
        Assert.Contains("files and subfolders within " + registered.CanonicalPath, consent.Message, StringComparison.Ordinal);
        Assert.Contains("Saved exclusions", consent.Message, StringComparison.Ordinal);
        Assert.Contains("Existing client grants may restore agent access", consent.Message, StringComparison.Ordinal);
        Assert.Empty(client.Changes);
        Assert.False(controller.State.Roots[1].Enabled);

        confirmation.Allow = true;
        client.EnableReply = Ok(Root(2, registered.CanonicalPath, true));
        await controller.SetEnabledAsync(true);
        Assert.True(Assert.Single(client.Changes).Enabled);
        Assert.True(controller.State.Roots[1].Enabled);
        Assert.Equal("Root enabled.", controller.State.Notice?.Message);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RegistrationReportsThatAnExistingRootsStateWasKept(bool alreadyListed, bool enabled)
    {
        ManagedRoot existing = Root(1, @"C:\Synthetic\Existing", enabled);
        FakeClient client = new() { Enrollment = Ok(existing) };
        client.Pages.Enqueue(alreadyListed ? Page([existing]) : Page([]));
        await using RootManagementController controller = new(client, new Picker { Path = existing.CanonicalPath },
            new Confirmations(), PostInline, new());
        await controller.RefreshAsync();

        Assert.True(await controller.RegisterAsync());

        Assert.Equal(existing, Assert.Single(controller.State.Roots));
        Assert.Equal("This folder is already registered; its current state was kept.", controller.State.Notice?.Message);
        Assert.Empty(client.Changes);
    }

    [Fact]
    public async Task UncertainEnrollmentBlocksWritesUntilAnEntireNewTraversalCompletes()
    {
        Guid correlation = Guid.NewGuid();
        ManagedRoot first = Root(4, @"C:\Synthetic\First");
        ManagedRoot last = Root(81, @"C:\Synthetic\New");
        FakeClient client = new() { Enrollment = new(RootControlState.Uncertain, CorrelationId: correlation, Authenticated: true) };
        client.Pages.Enqueue(Page([first]));
        client.Pages.Enqueue(Page([first], first.RootId));
        client.Pages.Enqueue(new(RootControlState.Busy, Authenticated: true));
        await using RootManagementController controller = new(client, new Picker { Path = last.CanonicalPath },
            new Confirmations(), PostInline, new());
        await controller.RefreshAsync();
        Assert.True(await controller.RegisterAsync());
        Assert.True(controller.State.RequiresRefresh);
        Assert.Equal(first.RootId, Assert.Single(controller.State.Roots).RootId);
        Assert.False(await controller.RegisterAsync());
        Assert.False(await controller.RemoveAsync());

        client.Pages.Enqueue(Page([last], first.RootId));
        Assert.True(await controller.RefreshAsync());
        Assert.True(controller.State.RequiresRefresh);
        Assert.Equal(RootControlState.InvalidMessage, controller.State.Notice?.Status);

        client.Pages.Enqueue(Page([first], first.RootId));
        client.Pages.Enqueue(Page([last]));
        Assert.True(await controller.RefreshAsync());
        Assert.False(controller.State.RequiresRefresh);
        Assert.Equal(new long[] { 4, 81 }, controller.State.Roots.Select(static item => item.RootId));
        Assert.Null(controller.State.SelectedRootId);
        Assert.Single(client.Enrollments);
        Assert.Equal(new long[] { 0, 0, 4, 0, 0, 4 }, client.Cursors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldReadSlotPreservesRosterAndUncertainNoticeOnRefreshTimeout(bool uncertain)
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource timerCreated = NewSignal();
        TestClock clock = new() { TimerCreated = _ => timerCreated.TrySetResult() };
        OwnerControlAdmission admission = new();
        ManagedRoot root = Root(4, @"C:\Synthetic\First");
        Guid correlation = Guid.NewGuid();
        FakeClient client = new()
        {
            Enrollment = new(RootControlState.Uncertain, CorrelationId: correlation, Authenticated: true),
        };
        client.Pages.Enqueue(Page([root]));
        await using RootManagementController controller = new(client, new Picker { Path = @"C:\Synthetic\New" },
            new Confirmations(), PostInline, admission, clock);
        Assert.True(await controller.RefreshAsync());
        Assert.True(controller.Select(root.RootId));
        using IDisposable held = Assert.IsAssignableFrom<IDisposable>(admission.TryReserveDashboardPoll());

        Task<bool> pending = uncertain ? controller.RegisterAsync() : controller.RefreshAsync();
        await timerCreated.Task.WaitAsync(test.Token);
        RootManagementNotice? prior = controller.State.Notice;
        if (uncertain)
        {
            Assert.Equal(RootControlState.Uncertain, prior?.Status);
            Assert.Equal(correlation, prior?.CorrelationId);
            Assert.True(controller.State.RequiresRefresh);
        }

        Assert.Equal(new long[] { 0 }, client.Cursors);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await pending.WaitAsync(test.Token));
        Assert.Equal(new long[] { 0 }, client.Cursors);
        Assert.Equal(root, Assert.Single(controller.State.Roots));
        Assert.Equal(root.RootId, controller.State.SelectedRootId);
        Assert.True(controller.State.HasSnapshot);
        Assert.Equal(RootControlState.Busy, controller.State.RefreshIssue?.Status);
        Assert.Equal(uncertain, controller.State.RequiresRefresh);
        if (uncertain)
        {
            Assert.Equal(prior, controller.State.Notice);
            Assert.False(await controller.RegisterAsync());
        }
    }

    [Theory]
    [InlineData(RootControlState.Busy, null, "busy")]
    [InlineData(RootControlState.Rejected, IpcErrorCodes.RootPathUnsupported, "unsupported")]
    public async Task KnownFailuresRemainVisibleAfterTheReadOnlyRefresh(RootControlState failure, string? code, string message)
    {
        Guid correlation = Guid.NewGuid();
        FakeClient client = new() { Enrollment = new(failure, Code: code, CorrelationId: correlation, Authenticated: true) };
        client.Pages.Enqueue(Page([]));
        await using RootManagementController controller = new(client, new Picker { Path = @"C:\Synthetic" }, new Confirmations(), PostInline, new());
        await controller.RegisterAsync();
        Assert.False(controller.State.RequiresRefresh);
        Assert.True(controller.State.IsEmpty);
        var notice = Assert.IsType<RootManagementNotice>(controller.State.Notice);
        Assert.Equal(failure, notice.Status);
        Assert.Equal(correlation, notice.CorrelationId);
        Assert.Contains(message, notice.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(client.Cursors);
        Assert.Single(client.Enrollments);
    }

    [Fact]
    public async Task CleanupAndReindexHaveDistinctOwnerExplanations()
    {
        ManagedRoot root = Root(1, @"C:\Synthetic\Existing", true);
        FakeClient client = new() { EnableReply = Ok(Root(1, root.CanonicalPath)), RemoveReply = Ok(new RemoveRootResult { RootId = 1 }) };
        client.Pages.Enqueue(Page([root]));
        Confirmations confirmation = new();
        await using RootManagementController controller = new(client, new Picker(), confirmation, PostInline, new());
        await controller.RefreshAsync();
        Assert.True(controller.Select(1));
        foreach (ReindexDisposition disposition in Enum.GetValues<ReindexDisposition>())
        {
            client.ReindexReply = Ok(new ReindexRootResult { RootId = root.RootId, Disposition = disposition });
            await controller.ReindexAsync();
            string message = Assert.IsType<RootManagementNotice>(controller.State.Notice).Message;
            Assert.StartsWith(disposition == ReindexDisposition.Queued ? "Reindex queued" : "A reindex is already queued", message);
            Assert.Contains("30 minutes", message, StringComparison.Ordinal);
            Assert.Contains("other work", message, StringComparison.Ordinal);
        }

        await controller.SetEnabledAsync(false);
        Assert.False(Assert.Single(controller.State.Roots).Enabled);
        Assert.Equal("Root disabled. Its registration was kept.", controller.State.Notice?.Message);
        await controller.RemoveAsync();
        Assert.True(controller.State.IsEmpty);
        Assert.Equal(new[] { RootAction.Disable, RootAction.Remove }, confirmation.Requests.Select(static request => request.Action));
        Assert.Contains("Keep the registration and file metadata", confirmation.Requests[0].Message, StringComparison.Ordinal);
        Assert.Contains("exclusions, and access grants", confirmation.Requests[1].Message, StringComparison.Ordinal);
        Assert.All(confirmation.Requests, request =>
        {
            Assert.Contains("Source files are unchanged", request.Message, StringComparison.Ordinal);
            Assert.Contains("not secure erase", request.Message, StringComparison.Ordinal);
            Assert.Contains("write-ahead log (WAL)", request.Message, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task OwnerInteractionReservesAdmissionAcrossPickerAndConfirmation()
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        OwnerControlAdmission admission = new();
        TaskCompletionSource pickerEntered = NewSignal(), allowPicker = NewSignal();
        TaskCompletionSource confirmationEntered = NewSignal(), allowConfirmation = NewSignal();
        Picker picker = new()
        {
            Select = async token =>
            {
                pickerEntered.SetResult();
                await allowPicker.Task.WaitAsync(token);
                return @"C:\Synthetic";
            },
        };
        Confirmations confirmation = new()
        {
            Decide = async token =>
            {
                confirmationEntered.SetResult();
                await allowConfirmation.Task.WaitAsync(token);
                return false;
            },
        };
        FakeClient client = new();
        await using RootManagementController roots = new(client, picker, confirmation, PostInline, admission);
        Task<bool> write = roots.RegisterAsync();
        try
        {
            await pickerEntered.Task.WaitAsync(test.Token);
            Assert.False(PollIsAvailable(admission));
            allowPicker.SetResult();
            await confirmationEntered.Task.WaitAsync(test.Token);
            Assert.False(PollIsAvailable(admission));
        }
        finally
        {
            allowPicker.TrySetResult();
            allowConfirmation.TrySetResult();
        }

        Assert.True(await write);
        Assert.True(PollIsAvailable(admission));
        Assert.Empty(client.Enrollments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposalCancelsBlockedOwnerInteractionAndSuppressesQueuedNotifications(bool blockPicker)
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        TaskCompletionSource interactionEntered = NewSignal(), cancellationObserved = NewSignal();
        ConcurrentQueue<Action> posted = new();
        OwnerControlAdmission admission = new();
        Picker picker = new()
        {
            Path = @"C:\Synthetic",
            Select = blockPicker
                ? async token =>
                {
                    await BlockUntilCancelledAsync(token, interactionEntered, cancellationObserved);
                    return @"C:\Synthetic";
                }
            : null,
        };
        Confirmations confirmation = new()
        {
            Decide = blockPicker
                ? null
                : async token =>
                {
                    await BlockUntilCancelledAsync(token, interactionEntered, cancellationObserved);
                    return true;
                },
        };
        FakeClient client = new();
        await using RootManagementController controller = new(client, picker, confirmation,
            action => { posted.Enqueue(action); return true; }, admission);
        int notifications = 0;
        controller.StateChanged += _ => Interlocked.Increment(ref notifications);

        Task<bool> action = controller.RegisterAsync();
        await interactionEntered.Task.WaitAsync(test.Token);
        Task closing = controller.DisposeAsync().AsTask();
        await cancellationObserved.Task.WaitAsync(test.Token);
        await Task.WhenAll(action, closing).WaitAsync(test.Token);

        while (posted.TryDequeue(out Action? notify))
        {
            notify();
        }

        Assert.Equal(0, Volatile.Read(ref notifications));
        Assert.Empty(client.Enrollments);
        Assert.Equal(blockPicker ? 0 : 1, confirmation.Requests.Count);
        Assert.True(PollIsAvailable(admission));
    }

    [Fact]
    public async Task DisposalCancelsAndDrainsMutationBeforeReleasingAdmissionWithoutFollowUp()
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        OwnerControlAdmission admission = new();
        TaskCompletionSource mutationEntered = NewSignal(), cancellationObserved = NewSignal(), allowDrain = NewSignal();
        ConcurrentQueue<Action> posted = new();
        FakeClient client = new()
        {
            Enroll = async token =>
            {
                mutationEntered.SetResult();
                using CancellationTokenRegistration registration = token.Register(() => cancellationObserved.TrySetResult());
                await allowDrain.Task.WaitAsync(test.Token);
                return new(RootControlState.Uncertain, Authenticated: true);
            },
        };
        RootManagementController controller = new(client, new Picker { Path = @"C:\Synthetic" },
            new Confirmations(), action => { posted.Enqueue(action); return true; }, admission);
        int notifications = 0;
        controller.StateChanged += _ => Interlocked.Increment(ref notifications);

        Task<bool> action = controller.RegisterAsync();
        Task? closing = null;
        try
        {
            await mutationEntered.Task.WaitAsync(test.Token);
            Assert.False(PollIsAvailable(admission));

            closing = controller.DisposeAsync().AsTask();
            await cancellationObserved.Task.WaitAsync(test.Token);
            Assert.False(action.IsCompleted);
            Assert.False(closing.IsCompleted);
            Assert.False(PollIsAvailable(admission));

            allowDrain.SetResult();
            await Task.WhenAll(action, closing).WaitAsync(test.Token);

            while (posted.TryDequeue(out Action? notify))
            {
                notify();
            }

            Assert.Equal(0, Volatile.Read(ref notifications));
            Assert.Single(client.Enrollments);
            Assert.Empty(client.Cursors);
            Assert.True(PollIsAvailable(admission));
        }
        finally
        {
            allowDrain.TrySetResult();
            await controller.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(IpcErrorCodes.RootPathUnsupported,
        "This folder is unsupported. Select a fixed, local NTFS directory without reparse points, case-sensitive components, or offline placeholders.")]
    [InlineData(IpcErrorCodes.RootVerificationFailed,
        "The service could not verify the selected folder or its registered identity. Check that the folder is available and accessible.")]
    public void RootPathFailuresExplainSelectionAndIdentityChecks(string code, string expectedMessage)
    {
        RootManagementNotice notice = RootManagementCopy.Describe(
            new RootControlOutcome<ManagedRoot>(RootControlState.Rejected, Code: code));

        Assert.Equal(expectedMessage, notice.Message);
    }

    [Fact]
    public async Task ActiveMutationSkipsTheNextDashboardPollWithoutInterruptingTheCurrentPoll()
    {
        using CancellationTokenSource test = new(TimeSpan.FromSeconds(10));
        OwnerControlAdmission admission = new();
        Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();
        TestClock clock = new() { TimerCreated = due => timers.Writer.TryWrite(due) };
        TaskCompletionSource readEntered = NewSignal(), dashboardDone = NewSignal(), allowWrite = NewSignal(), writeEntered = NewSignal();
        TaskCompletionSource<DashboardReadOutcome> finishRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        await using DashboardRefreshController dashboard = new(async token =>
        {
            Interlocked.Increment(ref reads);
            readEntered.TrySetResult();
            return await finishRead.Task.WaitAsync(token);
        }, clock, PostInline, admission, new());
        dashboard.StateChanged += state => { if (!state.IsRefreshing) { dashboardDone.TrySetResult(); } };
        FakeClient client = new()
        {
            Enroll = async token =>
            {
                writeEntered.SetResult();
                await allowWrite.Task.WaitAsync(token);
                return Ok(Root(1, @"C:\Synthetic"));
            },
        };
        await using RootManagementController roots = new(client, new Picker { Path = @"C:\Synthetic" }, new Confirmations(), PostInline, admission);
        dashboard.SetVisible(true);
        await readEntered.Task.WaitAsync(test.Token);
        Task<bool> write = roots.RegisterAsync();
        try
        {
            await writeEntered.Task.WaitAsync(test.Token);
            finishRead.SetResult(new(DashboardReadState.Ready));
            await dashboardDone.Task.WaitAsync(test.Token);
            Assert.Equal(DashboardReadState.Ready, dashboard.State.Outcome.State);
            Assert.False(PollIsAvailable(admission));
            Assert.Equal(TimeSpan.FromSeconds(10), await timers.Reader.ReadAsync(test.Token));
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(TimeSpan.FromSeconds(10), await timers.Reader.ReadAsync(test.Token));
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally
        {
            allowWrite.TrySetResult();
        }

        Assert.True(await write);
        Assert.True(PollIsAvailable(admission));
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool PollIsAvailable(OwnerControlAdmission admission)
    {
        using IDisposable? reservation = admission.TryReserveDashboardPoll();
        return reservation is not null;
    }

    private static async Task BlockUntilCancelledAsync(CancellationToken token, TaskCompletionSource entered,
        TaskCompletionSource cancellationObserved)
    {
        entered.SetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException)
        {
            cancellationObserved.SetResult();
            throw;
        }
    }

    private static bool PostInline(Action action) { action(); return true; }

    private static RootControlOutcome<T> Ok<T>(T result) where T : class => new(RootControlState.Succeeded, result, Authenticated: true);

    private static RootControlOutcome<ListManagedRootsResult> Page(ManagedRoot[] roots, long? next = null) =>
        Ok(new ListManagedRootsResult { Roots = roots, NextAfterRootId = next });

    private static ManagedRoot Root(long id, string path, bool enabled = false) => new()
    {
        RootId = id,
        CanonicalPath = path,
        DisplayName = path[(path.LastIndexOf('\\') + 1)..],
        Enabled = enabled,
        Status = RootStatus.Pending,
        PolicyRevision = 1,
        IndexRevision = 0,
        LastScanAt = null,
    };

    private sealed class Picker : IRootFolderPicker
    {
        internal string? Path { get; set; }
        internal Func<CancellationToken, Task<string?>>? Select { get; init; }
        public Task<string?> PickAsync(CancellationToken token) => Select?.Invoke(token) ?? Task.FromResult(Path);
    }

    private sealed class Confirmations : IRootConfirmation
    {
        internal bool Allow { get; set; } = true;
        internal Func<CancellationToken, Task<bool>>? Decide { get; init; }
        internal List<RootConfirmation> Requests { get; } = [];
        public Task<bool> ConfirmAsync(RootConfirmation request, CancellationToken token)
        {
            Requests.Add(request);
            return Decide?.Invoke(token) ?? Task.FromResult(Allow);
        }
    }

    private sealed class FakeClient : IRootManagementClient
    {
        internal List<string> Enrollments { get; } = [];
        internal List<SetRootEnabledRequest> Changes { get; } = [];
        internal List<long> Cursors { get; } = [];
        internal Queue<RootControlOutcome<ListManagedRootsResult>> Pages { get; } = new();
        internal RootControlOutcome<ManagedRoot>? Enrollment { get; set; }
        internal Func<CancellationToken, Task<RootControlOutcome<ManagedRoot>>>? Enroll { get; init; }
        internal RootControlOutcome<ManagedRoot>? EnableReply { get; set; }
        internal RootControlOutcome<RemoveRootResult>? RemoveReply { get; init; }
        internal RootControlOutcome<ReindexRootResult>? ReindexReply { get; set; }

        public Task<RootControlOutcome<ListManagedRootsResult>> ListAsync(ListManagedRootsRequest request, CancellationToken token)
        {
            Assert.Equal(32, request.Limit);
            Cursors.Add(request.AfterRootId);
            return Task.FromResult(Pages.Dequeue());
        }

        public Task<RootControlOutcome<ManagedRoot>> EnrollAsync(EnrollRootRequest request, CancellationToken token)
        {
            Enrollments.Add(request.SelectedPath);
            return Enroll?.Invoke(token) ?? Task.FromResult(Assert.IsType<RootControlOutcome<ManagedRoot>>(Enrollment));
        }

        public Task<RootControlOutcome<ManagedRoot>> SetEnabledAsync(SetRootEnabledRequest request, CancellationToken token)
        {
            Changes.Add(request);
            return Task.FromResult(Assert.IsType<RootControlOutcome<ManagedRoot>>(EnableReply));
        }

        public Task<RootControlOutcome<RemoveRootResult>> RemoveAsync(RootIdRequest request, CancellationToken token) =>
            Task.FromResult(Assert.IsType<RootControlOutcome<RemoveRootResult>>(RemoveReply));

        public Task<RootControlOutcome<ReindexRootResult>> ReindexAsync(RootIdRequest request, CancellationToken token) =>
            Task.FromResult(Assert.IsType<RootControlOutcome<ReindexRootResult>>(ReindexReply));
    }
}
