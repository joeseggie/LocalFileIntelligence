using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Indexer;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using Microsoft.Win32.SafeHandles;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class WindowsEnrolledTreeReaderTests : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(20000);
    private readonly string _fixture = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-{Guid.NewGuid():N}")).FullName;

    private string Parent => Path.Combine(_fixture, "collection");
    private string Selected => Path.Combine(Parent, "selected");

    [WindowsFact]
    public async Task DisabledEnrollmentDoesNotOpenAndEnabledWalkIsScopedAcrossPages()
    {
        Directory.CreateDirectory(Selected);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        IndexRoot root = await new RootEnrollment(new WindowsRootDirectoryVerifier(), roots).RegisterAsync(Selected);

        RootEnumerationResult disabled = Assert.Single(await new RootTreeEnumerator(roots, new NeverOpenReader())
            .EnumerateSelectedAsync([root.Id], Ignore, Budget));
        Assert.Equal(RootEnumerationFailure.RootIneligible, disabled.Failure);

        await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Pending, Start);
        var (empty, none) = await WalkAsync(roots, root.Id);
        Assert.True(empty.Exhausted, empty.Failure?.ToString());
        Assert.Empty(none);

        string intermediate = Selected + "-case-change";
        Directory.Move(Selected, intermediate);
        string renamed = Path.Combine(Parent, "SELECTED");
        Directory.Move(intermediate, renamed);
        Directory.CreateDirectory(Path.Combine(renamed, "nested"));
        File.WriteAllText(Path.Combine(renamed, "nested", "inside.txt"), "synthetic");
        string sibling = Directory.CreateDirectory(Selected + "-sibling").FullName;
        File.WriteAllText(Path.Combine(sibling, "outside.txt"), "synthetic");
        List<string> expected = ["nested", @"nested\inside.txt"];
        for (int i = 0; i < 180; i++)
        {
            string name = $"wide-{i:D3}.txt";
            File.WriteAllText(Path.Combine(renamed, name), string.Empty);
            expected.Add(name);
        }

        var (result, entries) = await WalkAsync(roots, root.Id);
        Assert.True(result.Exhausted, result.Failure?.ToString());
        Assert.Equal(expected.Order(StringComparer.Ordinal), entries.Select(entry => entry.RelativePath).Order(StringComparer.Ordinal));
        Assert.Equal("nested", Assert.Single(entries, entry => entry.EntryType == IndexEntryType.Directory).RelativePath);
        Assert.All(entries, entry => Assert.Equal(root.Id, entry.RootId));
        Assert.Null(result.ToNonSuccessStatus());
    }

    [WindowsTheory]
    [InlineData("missing", RootEnumerationFailure.RootNotFound)]
    [InlineData("replaced", RootEnumerationFailure.RootReplaced)]
    [InlineData("file", RootEnumerationFailure.RootReplaced)]
    [InlineData("denied", RootEnumerationFailure.RootAccessDenied)]
    [InlineData("offline", RootEnumerationFailure.VolumeUnavailable)]
    public async Task RootIsReverifiedAfterEnrollment(string change, RootEnumerationFailure reason)
    {
        IndexRoot root = OpenSyntheticRoot();
        Action? restore = null;
        try
        {
            switch (change)
            {
                case "missing":
                    Directory.Move(Selected, Selected + "-moved");
                    break;
                case "replaced":
                    Directory.Move(Selected, Selected + "-old");
                    Directory.CreateDirectory(Selected);
                    break;
                case "file":
                    Directory.Move(Selected, Selected + "-old");
                    File.WriteAllText(Selected, "synthetic");
                    break;
                case "denied":
                    restore = DenyList(Selected);
                    break;
                case "offline":
                    restore = MarkOffline(Selected);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(change));
            }

            var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id);
            Assert.Empty(entries);
            Assert.Equal(reason, result.Failure);
            Assert.Equal(ScanStatus.Incomplete, result.ToNonSuccessStatus());
        }
        finally
        {
            restore?.Invoke();
        }
    }

    [WindowsFact]
    public async Task RootIsRecheckedBeforeAnOtherwiseSuccessfulEnd()
    {
        IndexRoot root = OpenSyntheticRoot();
        File.WriteAllText(Path.Combine(Selected, "visible.txt"), "synthetic");
        Action? restore = null;
        try
        {
            RootTreeEnumerator enumerator = new(new TestRootRepository(root), new WindowsEnrolledTreeReader());
            RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([root.Id], (entry, _, _) =>
            {
                Assert.Equal("visible.txt", entry.RelativePath);
                restore = MarkOffline(Selected);
                return ValueTask.CompletedTask;
            }, Budget).WaitAsync(TestTimeout));
            Assert.NotNull(restore);
            Assert.Equal(RootEnumerationFailure.VolumeUnavailable, result.Failure);
            Assert.False(result.Exhausted);
        }
        finally
        {
            restore?.Invoke();
        }
    }

    [WindowsFact]
    public async Task UnsafeChildrenAreNotOpenedAndLaterSiblingsAreDiscovered()
    {
        IndexRoot root = OpenSyntheticRoot();
        string outside = Directory.CreateDirectory(Selected + "-sibling").FullName;
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "synthetic");
        string offline = Directory.CreateDirectory(Path.Combine(Selected, "1-offline")).FullName;
        string denied = Directory.CreateDirectory(Path.Combine(Selected, "2-denied")).FullName;
        File.WriteAllText(Path.Combine(denied, "secret.txt"), "synthetic");
        string trailingDot = @"\\?\" + Path.Combine(Selected, "3-dot.");
        string trailingSpace = @"\\?\" + Path.Combine(Selected, "4-space ");
        const string junctionName = "0link";
        string junction = Path.Combine(Selected, junctionName);
        ProcessStartInfo start = new(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $@"/d /c mklink /J selected\{junctionName} selected-sibling")
        {
            WorkingDirectory = Parent,
            UseShellExecute = false,
            RedirectStandardOutput = true,
        };
        using Process mklink = Process.Start(start) ?? throw new InvalidOperationException("Could not create fixture junction.");
        await mklink.WaitForExitAsync().WaitAsync(TestTimeout);
        Assert.Equal(0, mklink.ExitCode);

        Action? restoreOffline = null;
        Action? restoreAcl = null;
        try
        {
            restoreOffline = MarkOffline(offline);
            restoreAcl = DenyList(denied);
            File.WriteAllText(trailingDot, "synthetic");
            File.WriteAllText(trailingSpace, "synthetic");
            File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
            List<string> childOpens = [];
            WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, (parent, name) =>
            {
                childOpens.Add(name);
                return RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
            });

            var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);
            Assert.Equal("z-safe.txt", Assert.Single(entries).RelativePath);
            Assert.Equal("2-denied", Assert.Single(childOpens));
            Assert.Equal(4, result.GapCounts.Count);
            Assert.Equal(1, result.GapCounts[RootEnumerationGap.ReparseNotFollowed]);
            Assert.Equal(1, result.GapCounts[RootEnumerationGap.PlaceholderSkipped]);
            Assert.Equal(1, result.GapCounts[RootEnumerationGap.ChildDenied]);
            Assert.Equal(2, result.GapCounts[RootEnumerationGap.UnsupportedName]);
            Assert.Null(result.Failure);
            Assert.Equal(ScanStatus.Incomplete, result.ToNonSuccessStatus());
        }
        finally
        {
            restoreAcl?.Invoke();
            restoreOffline?.Invoke();
            File.Delete(trailingDot);
            File.Delete(trailingSpace);
            Directory.Delete(junction, recursive: false);
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DepthLimitAllowsAnEmptyDirectoryAndSkipsWithoutOpeningDeeperChildren(bool deeperChild)
    {
        IndexRoot root = OpenSyntheticRoot();
        string atLimit = Directory.CreateDirectory(Path.Combine(Selected, "0-at-limit")).FullName;
        if (deeperChild)
        {
            Directory.CreateDirectory(Path.Combine(atLimit, "too-deep"));
        }

        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        List<string> opens = [];
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, (parent, name) =>
        {
            opens.Add(name);
            return RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
        });
        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader, maximumDepth: 1);

        Assert.Equal("0-at-limit", Assert.Single(opens));
        Assert.Equal(new[] { "0-at-limit", "z-safe.txt" }, entries.Select(entry => entry.RelativePath));
        Assert.Equal(!deeperChild, result.Exhausted);
        Assert.Equal(deeperChild ? 1 : 0, result.GapCounts.GetValueOrDefault(RootEnumerationGap.DepthLimit));
        Assert.Null(result.Failure);
    }

    [WindowsTheory]
    [InlineData(0xC0000022u, RootEnumerationGap.ChildDenied)]
    [InlineData(0xC0000034u, RootEnumerationGap.DirectoryVanished)]
    [InlineData(0xC000003Au, RootEnumerationGap.DirectoryVanished)]
    [InlineData(0xC0000056u, RootEnumerationGap.DirectoryVanished)]
    [InlineData(0xC0000103u, RootEnumerationGap.ChildReplaced)]
    [InlineData(0xC0000043u, RootEnumerationGap.ChildBusy)]
    public async Task RawChildOpenFailuresDoNotStopSiblingDiscovery(uint status, RootEnumerationGap reason)
    {
        IndexRoot root = OpenSyntheticRoot();
        Directory.CreateDirectory(Path.Combine(Selected, "0-child"));
        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage,
            (_, _) => throw new DirectoryNativeException(unchecked((int)status), isNtStatus: true));

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);

        Assert.Equal("z-safe.txt", Assert.Single(entries).RelativePath);
        Assert.Equal(reason, Assert.Single(result.GapCounts).Key);
        Assert.Null(result.Failure);
        Assert.False(result.Exhausted);
    }

    [WindowsFact]
    public async Task MalformedChildOpenStopsTheWalkAndReleasesTheTree()
    {
        IndexRoot root = OpenSyntheticRoot();
        Directory.CreateDirectory(Path.Combine(Selected, "0-child"));
        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage,
            (_, _) => throw new DirectoryVerificationException(DirectoryVerificationIssue.Malformed, "Synthetic invalid handle."));

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);

        Assert.Empty(entries);
        Assert.Equal(RootEnumerationFailure.NativeProtocolError, result.Failure);
        Assert.False(result.Exhausted);
        Directory.Move(Parent, Parent + "-released");
    }

    [WindowsTheory]
    [InlineData(0xC0000022u, null)]
    [InlineData(0xC00000A3u, RootEnumerationFailure.VolumeUnavailable)]
    public async Task ChildQueryFailureSkipsOnlyWhenTheFailureIsLocal(uint status, RootEnumerationFailure? fatal)
    {
        IndexRoot root = OpenSyntheticRoot();
        Directory.CreateDirectory(Path.Combine(Selected, "0-child"));
        File.WriteAllText(Path.Combine(Selected, "0-child", "inner.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        SafeFileHandle? openedChild = null;
        int childQueries = 0;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle handle, Span<byte> buffer, out nuint bytes) =>
        {
            if (ReferenceEquals(handle, openedChild) && ++childQueries == 1)
            {
                bytes = 0;
                return unchecked((int)status);
            }

            return WindowsDirectoryCursor.QueryPage(handle, buffer, out bytes);
        }, (parent, name) => openedChild = RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true));

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);

        if (fatal is null)
        {
            Assert.Equal(new[] { "0-child", "z-safe.txt" }, entries.Select(entry => entry.RelativePath));
            Assert.Equal(new KeyValuePair<RootEnumerationGap, long>(RootEnumerationGap.ChildDenied, 1),
                Assert.Single(result.GapCounts));
        }
        else
        {
            Assert.Equal("0-child", Assert.Single(entries).RelativePath);
            Assert.Empty(result.GapCounts);
        }

        Assert.Equal(fatal, result.Failure);
        Assert.False(result.Exhausted);
        Assert.Equal(1, childQueries);
        Assert.True(openedChild?.IsClosed);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedChildIsNotListedOrEmitted(bool replacedWithFile)
    {
        IndexRoot root = OpenSyntheticRoot();
        string child = Directory.CreateDirectory(Path.Combine(Selected, "0-child")).FullName;
        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, (parent, name) =>
        {
            Directory.Move(child, Path.Combine(Parent, "retired-child"));
            if (replacedWithFile)
            {
                File.WriteAllText(child, "synthetic replacement");
            }
            else
            {
                Directory.CreateDirectory(child);
                File.WriteAllText(Path.Combine(child, "replacement.txt"), "synthetic");
            }

            return RootDirectoryHandles.OpenDirectory(name, parent, list: true, forScan: true);
        });

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);

        Assert.Equal("z-safe.txt", Assert.Single(entries).RelativePath);
        Assert.Equal(RootEnumerationGap.ChildReplaced, Assert.Single(result.GapCounts).Key);
        Assert.Null(result.Failure);
    }

    [WindowsTheory]
    [InlineData(0xC00000A3u, RootEnumerationFailure.VolumeUnavailable)]
    [InlineData(0xC0000003u, RootEnumerationFailure.UnsupportedFileSystem)]
    [InlineData(0xC00000BBu, RootEnumerationFailure.UnsupportedFileSystem)]
    [InlineData(0xC0000001u, RootEnumerationFailure.NativeIoFailed)]
    [InlineData(0u, RootEnumerationFailure.NativeProtocolError)]
    public async Task RawQueryFailuresAndShortSuccessAreNotEmptyExhaustion(uint status, RootEnumerationFailure reason)
    {
        IndexRoot root = OpenSyntheticRoot();
        WindowsEnrolledTreeReader reader = new((SafeFileHandle _, Span<byte> _, out nuint bytes) =>
        {
            bytes = 0;
            return unchecked((int)status);
        });

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);
        Assert.Empty(entries);
        Assert.Equal(reason, result.Failure);
        Assert.False(result.Exhausted);
    }

    [WindowsTheory]
    [InlineData(PageCorruption.OddNameLength)]
    [InlineData(PageCorruption.EmptyNameLength)]
    [InlineData(PageCorruption.NamePastPage)]
    [InlineData(PageCorruption.MisalignedNextOffset)]
    [InlineData(PageCorruption.NextInsideRecord)]
    [InlineData(PageCorruption.NextPastPage)]
    [InlineData(PageCorruption.TrailingBytes)]
    [InlineData(PageCorruption.OversizedPage)]
    [InlineData(PageCorruption.BufferOverflow)]
    public async Task MalformedPageAfterAValidPageIsFatalAndEmitsNoCorruptEntry(PageCorruption corruption)
    {
        IndexRoot root = OpenSyntheticRoot();
        int queries = 0;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle _, Span<byte> buffer, out nuint bytes) =>
        {
            switch (queries++)
            {
                case 0:
                    bytes = (nuint)WriteRecord(buffer, "valid.txt", Guid.NewGuid(), last: true);
                    return 0;
                case 1:
                    return WriteMalformedPage(buffer, corruption, out bytes);
                default:
                    bytes = 0;
                    return unchecked((int)0x80000006);
            }
        });

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);

        Assert.Equal("valid.txt", Assert.Single(entries).RelativePath);
        Assert.Equal(RootEnumerationFailure.NativeProtocolError, result.Failure);
        Assert.False(result.Exhausted);
        Assert.Equal(2, queries);
    }

    [WindowsFact]
    public async Task DistinctNativeNamesWithTheSameIndexKeyAreNotCoalesced()
    {
        IndexRoot root = OpenSyntheticRoot();
        int pages = 0;
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        WindowsEnrolledTreeReader reader = new((SafeFileHandle _, Span<byte> buffer, out nuint bytes) =>
        {
            if (pages++ > 0)
            {
                bytes = 0;
                return unchecked((int)0x80000006);
            }

            int offset = WriteRecord(buffer, "Sample.txt", first, last: false);
            bytes = (nuint)(offset + WriteRecord(buffer[offset..], "sample.txt", second, last: true));
            return 0;
        });

        var (result, entries) = await WalkAsync(new TestRootRepository(root), root.Id, reader);

        Assert.True(result.Exhausted);
        Assert.Equal(new[] { "Sample.txt", "sample.txt" }, entries.Select(entry => entry.RelativePath));
        Assert.Equal(new[] { first.ToString("N"), second.ToString("N") }, entries.Select(entry => entry.ObservedFileIdentity));
        Assert.Single(entries.Select(entry => IndexEntryPath.NormalizeKey(entry.RelativePath)).Distinct());
    }

    [WindowsTheory]
    [InlineData(false, RootEnumerationFailure.Cancelled, ScanStatus.Cancelled)]
    [InlineData(true, RootEnumerationFailure.Deadline, ScanStatus.Incomplete)]
    public async Task StalledWalkAllowsFileSavesAndReleasesDirectoriesOnCancellationOrDeadline(
        bool deadlineExpires, RootEnumerationFailure expectedFailure, ScanStatus expectedStatus)
    {
        IndexRoot root = OpenSyntheticRoot();
        string nested = Directory.CreateDirectory(Path.Combine(Selected, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "initial.txt"), "synthetic");
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cancellation = new();
        TestClock clock = new();
        RootTreeEnumerator enumerator = new(new TestRootRepository(root), new WindowsEnrolledTreeReader(),
            clock, RootEnumerationLimits.MaximumDepth);
        Task<IReadOnlyList<RootEnumerationResult>> scan = enumerator.EnumerateSelectedAsync([root.Id], async (entry, _, token) =>
        {
            if (entry.EntryType == IndexEntryType.File)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        }, Budget, cancellation.Token);

        RootEnumerationResult result;
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            foreach (string directory in new[] { nested, Selected, Parent })
            {
                string original = Path.Combine(directory, "editing.txt");
                string renamed = Path.Combine(directory, "renamed.txt");
                string incoming = Path.Combine(_fixture, "incoming.txt");
                File.WriteAllText(original, "first");
                File.Move(original, renamed);
                File.WriteAllText(incoming, "incoming");
                File.Move(incoming, Path.Combine(directory, "moved-in.txt"));
                File.WriteAllText(original, "replacement");
                File.Move(original, renamed, overwrite: true);
                Assert.Equal("replacement", File.ReadAllText(renamed));
            }

            Assert.ThrowsAny<IOException>(() => Directory.Move(Selected, Selected + "-move"));
            if (deadlineExpires)
            {
                clock.Advance(Budget);
            }
            else
            {
                await cancellation.CancelAsync();
            }

            result = Assert.Single(await scan.WaitAsync(TestTimeout));
        }
        finally
        {
            await cancellation.CancelAsync();
            await scan.WaitAsync(TestTimeout);
        }

        Assert.Equal(expectedFailure, result.Failure);
        Assert.Equal(expectedStatus, result.ToNonSuccessStatus());
        Directory.Move(Parent, Parent + "-released");
    }

    [WindowsTheory]
    [InlineData(false, RootEnumerationFailure.ConsumerFailed)]
    [InlineData(true, RootEnumerationFailure.VolumeUnavailable)]
    public async Task FailureAfterPartialDeliveryReleasesTheTree(bool nativeFailure, RootEnumerationFailure reason)
    {
        IndexRoot root = OpenSyntheticRoot();
        File.WriteAllText(Path.Combine(Selected, "first.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, "second.txt"), "synthetic");
        int pages = 0;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle handle, Span<byte> buffer, out nuint bytes) =>
        {
            if (nativeFailure && pages++ > 0)
            {
                bytes = 0;
                return unchecked((int)0xC00000A3);
            }

            return WindowsDirectoryCursor.QueryPage(handle, buffer, out bytes);
        });
        RootTreeEnumerator enumerator = new(new TestRootRepository(root), reader);
        List<Guid> correlations = [];
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([root.Id], (_, correlationId, _) =>
        {
            correlations.Add(correlationId);
            return nativeFailure || correlations.Count == 1
                ? ValueTask.CompletedTask : ValueTask.FromException(new IOException("Synthetic failure."));
        }, Budget).WaitAsync(TestTimeout));
        Assert.NotEqual(Guid.Empty, result.CorrelationId);
        Assert.Equal(new[] { result.CorrelationId, result.CorrelationId }, correlations);
        Assert.Equal(reason, result.Failure);
        Directory.Move(Parent, Parent + "-released");
    }

    [WindowsTheory]
    [InlineData(false, ScanStatus.Incomplete)]
    [InlineData(true, ScanStatus.Cancelled)]
    public async Task NonSuccessCanFinishAnExistingScanWithoutDeletingAnUnseenEntry(bool cancel, ScanStatus expectedStatus)
    {
        Directory.CreateDirectory(Selected);
        string denied = Directory.CreateDirectory(Path.Combine(Selected, "0-denied")).FullName;
        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        SqliteScanRunRepository scans = new(database);
        IndexRoot root = await new RootEnrollment(new WindowsRootDirectoryVerifier(), roots).RegisterAsync(Selected);
        await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Ready, Start);
        FileEntry unseen = await entries.UpsertAsync(root.Id,
            new FileEntryObservation("unseen.txt", IndexEntryType.File, 0, Start, Start, Start));
        IndexRoot before = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        ScanRun run = await scans.StartAsync(root.Id, ScanType.Reconciliation, Start);
        using CancellationTokenSource caller = new();
        Action? restoreAcl = cancel ? null : DenyList(denied);
        try
        {
            RootEnumerationResult result = Assert.Single(await new RootTreeEnumerator(roots, new WindowsEnrolledTreeReader())
                .EnumerateSelectedAsync([root.Id], (_, _, _) =>
                {
                    if (cancel)
                    {
                        caller.Cancel();
                    }

                    return ValueTask.CompletedTask;
                }, Budget, caller.Token).WaitAsync(TestTimeout));
            ScanStatus status = Assert.IsType<ScanStatus>(result.ToNonSuccessStatus());
            Assert.Equal(expectedStatus, status);
            Assert.Equal(before.IndexRevision + 1, (await roots.GetByIdAsync(root.Id))?.IndexRevision);

            using CancellationTokenSource finish = new(TestTimeout);
            await scans.FinishAsync(run.Id, status, Start.AddSeconds(1), cancellationToken: finish.Token);
            await using SqliteConnectionLease lease = await database.OpenReaderAsync(finish.Token);
            await using var query = lease.Connection.CreateCommand();
            query.CommandText = "SELECT status FROM scan_runs WHERE id = $id;";
            query.Parameters.AddWithValue("$id", run.Id);
            Assert.Equal(expectedStatus.ToString().ToLowerInvariant(), await query.ExecuteScalarAsync(finish.Token));
        }
        finally
        {
            restoreAcl?.Invoke();
        }

        Assert.Equal(unseen, await entries.GetByIdAsync(root.Id, unseen.Id));
        IndexRoot after = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        Assert.Equal(before.LastScanAt, after.LastScanAt);
        Assert.Equal(before.IndexRevision + 2, after.IndexRevision);
    }

    private IndexRoot OpenSyntheticRoot()
    {
        Directory.CreateDirectory(Selected);
        using IVerifiedRootDirectory directory = new WindowsRootDirectoryVerifier().Open(Selected, CancellationToken.None);
        return new IndexRoot(1, directory.Path, SelectedFolderPath.NormalizeKey(directory.Path), "selected",
            true, IndexRootStatus.Ready, directory.VolumeIdentity, directory.DirectoryIdentity,
            1, 0, Start, Start, null, null);
    }

    private async Task<SqliteConnectionFactory> CreateDatabaseAsync()
    {
        SqliteConnectionFactory database = await SqliteConnectionFactory.CreateAsync(Path.Combine(_fixture, "db"));
        try
        {
            await SqliteMigrationRunner.ApplyAsync(database);
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }

    private static async Task<(RootEnumerationResult Result, List<RootEnumerationEntry> Entries)> WalkAsync(
        IIndexRootRepository roots, long id, IEnrolledTreeReader? reader = null, int maximumDepth = RootEnumerationLimits.MaximumDepth)
    {
        RootTreeEnumerator enumerator = new(roots, reader ?? new WindowsEnrolledTreeReader(), TimeProvider.System, maximumDepth);
        List<RootEnumerationEntry> entries = [];
        RootEnumerationResult result = Assert.Single(await enumerator.EnumerateSelectedAsync([id], (entry, _, _) =>
        {
            entries.Add(entry);
            return ValueTask.CompletedTask;
        }, Budget).WaitAsync(TestTimeout));
        return (result, entries);
    }

    private static int WriteMalformedPage(Span<byte> buffer, PageCorruption corruption, out nuint bytes)
    {
        const int headerSize = 88;
        int firstLength = WriteRecord(buffer, "bad0.txt", Guid.NewGuid(), last: true);
        int pageLength = firstLength + WriteRecord(buffer[firstLength..], "bad1.txt", Guid.NewGuid(), last: true);
        bytes = (nuint)firstLength;
        switch (corruption)
        {
            case PageCorruption.OddNameLength:
                BinaryPrimitives.WriteInt32LittleEndian(buffer[60..], 15);
                break;
            case PageCorruption.EmptyNameLength:
                BinaryPrimitives.WriteInt32LittleEndian(buffer[60..], 0);
                break;
            case PageCorruption.NamePastPage:
                BinaryPrimitives.WriteInt32LittleEndian(buffer[60..], firstLength - headerSize + 2);
                break;
            case PageCorruption.MisalignedNextOffset:
                bytes = (nuint)pageLength;
                BinaryPrimitives.WriteInt32LittleEndian(buffer, firstLength + 1);
                break;
            case PageCorruption.NextInsideRecord:
                bytes = (nuint)pageLength;
                BinaryPrimitives.WriteInt32LittleEndian(buffer, firstLength - 8);
                break;
            case PageCorruption.NextPastPage:
                bytes = (nuint)pageLength;
                BinaryPrimitives.WriteInt32LittleEndian(buffer, pageLength - headerSize + 8);
                break;
            case PageCorruption.TrailingBytes:
                bytes += 8;
                break;
            case PageCorruption.OversizedPage:
                bytes = (nuint)buffer.Length + 1;
                break;
            case PageCorruption.BufferOverflow:
                return unchecked((int)0x80000005);
            default:
                throw new ArgumentOutOfRangeException(nameof(corruption));
        }

        return 0;
    }

    public enum PageCorruption
    {
        OddNameLength,
        EmptyNameLength,
        NamePastPage,
        MisalignedNextOffset,
        NextInsideRecord,
        NextPastPage,
        TrailingBytes,
        OversizedPage,
        BufferOverflow,
    }

    private static int WriteRecord(Span<byte> buffer, string name, Guid id, bool last)
    {
        // Build an independent FILE_ID_EXTD_DIR_INFORMATION fixture, including alignment between records.
        int length = 88 + name.Length * sizeof(char);
        int alignedLength = (length + 7) & ~7;
        buffer[..alignedLength].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, last ? 0u : (uint)alignedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[56..], (uint)FileAttributes.Normal);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[60..], length - 88);
        Assert.True(id.TryWriteBytes(buffer[72..88]));
        MemoryMarshal.AsBytes(name.AsSpan()).CopyTo(buffer[88..]);
        return alignedLength;
    }

    private static Action MarkOffline(string path)
    {
        FileAttributes existing = File.GetAttributes(path);
        File.SetAttributes(path, existing | FileAttributes.Offline);
        return () => File.SetAttributes(path, existing);
    }

    private static Action DenyList(string path)
    {
        DirectoryInfo directory = new(path);
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier owner = identity.User ?? throw new InvalidOperationException("Missing fixture owner SID.");
        DirectorySecurity security = directory.GetAccessControl();
        FileSystemAccessRule rule = new(owner, FileSystemRights.ListDirectory, AccessControlType.Deny);
        security.AddAccessRule(rule);
        directory.SetAccessControl(security);
        return () =>
        {
            security.RemoveAccessRuleSpecific(rule);
            directory.SetAccessControl(security);
        };
    }

    private static ValueTask Ignore(RootEnumerationEntry entry, Guid correlationId, CancellationToken token) =>
        ValueTask.CompletedTask;

    public void Dispose() => Directory.Delete(_fixture, recursive: true);

    private sealed class NeverOpenReader : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(IndexRoot root, int maximumDepth) =>
            throw new InvalidOperationException("A disabled root must not be opened.");
    }
}
