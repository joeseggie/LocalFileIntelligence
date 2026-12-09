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
using Xunit.Abstractions;
using static LocalFileIntelligence.IntegrationTests.RootTreeEnumeratorTests;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed partial class WindowsEnrolledTreeReaderTests(ITestOutputHelper output) : IDisposable
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(20000);
    private readonly string _fixture = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), $"lfi-{Guid.NewGuid():N}")).FullName;

    private string Parent => Path.Combine(_fixture, "collection");
    private string Selected => Path.Combine(Parent, "selected");

    [WindowsFact]
    public async Task PersistsUnicodeLongPathsDirectoriesAndOnlyInScopeHardLinks()
    {
        const string directory = "nested";
        const string primary = @"nested\primary.bin";
        const string alias = @"nested\alias.bin";
        const string originalName = @"nested\Mixed.txt";
        const string renamed = @"nested\MIXED.txt";
        string longDirectory = Path.Combine(directory, new string('a', 130), new string('b', 130));
        string longFile = Path.Combine(longDirectory, "supplementary-\U0001F680.txt");
        Assert.True(longFile.Length > 260);
        Assert.All(longFile.Split('\\'), part => Assert.InRange(part.Length, 1, 255));
        string[] unchangedFiles = [longFile, "caf\u00E9.txt", "cafe\u0301.txt"];
        string[] paths = [directory, Path.GetDirectoryName(longDirectory)!, longDirectory, primary, alias, originalName,
            .. unchangedFiles];
        Directory.CreateDirectory(Path.Combine(Selected, longDirectory));
        File.WriteAllBytes(Path.Combine(Selected, primary), [1, 2, 3]);
        CreateFixtureHardLink(Path.Combine(Selected, alias), Path.Combine(Selected, primary));
        string outside = Directory.CreateDirectory(Path.Combine(Parent, "outside")).FullName;
        CreateFixtureHardLink(Path.Combine(outside, "outside-alias.bin"), Path.Combine(Selected, primary));
        foreach (string path in unchangedFiles.Append(originalName))
        {
            File.WriteAllBytes(Path.Combine(Selected, path), [4, 5]);
        }

        DateTimeOffset created = Start.AddMilliseconds(120);
        DateTimeOffset modified = Start.AddDays(1).AddMilliseconds(240);
        File.SetCreationTimeUtc(Path.Combine(Selected, primary), created.UtcDateTime);
        File.SetLastWriteTimeUtc(Path.Combine(Selected, primary), modified.UtcDateTime);
        Directory.SetCreationTimeUtc(Path.Combine(Selected, directory), created.UtcDateTime);
        Directory.SetLastWriteTimeUtc(Path.Combine(Selected, directory), modified.UtcDateTime);

        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        SqliteScanRunRepository scans = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        RootMetadataCollector collector = new(new(roots, new WindowsEnrolledTreeReader()), entries);
        ScanRun first = await scans.StartAsync(root.Id, ScanType.Initial, Start);

        RootEnumerationResult initial = (await collector.CollectAsync(first, Budget)).Enumeration;

        Assert.True(initial.Exhausted, initial.Failure?.ToString());
        Dictionary<string, FileEntry> before = new(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            FileEntry entry = Assert.IsType<FileEntry>(await entries.GetByPathAsync(root.Id, path));
            Assert.Equal(path, entry.RelativePath);
            Assert.Equal(Path.GetFileName(path), entry.Name);
            Assert.Equal(IndexEntryPath.NormalizeParentKey(Path.GetDirectoryName(path) ?? ""), entry.ParentPathKey);
            Assert.Equal(first.Generation, entry.LastSeenGeneration);
            before.Add(path, entry);
        }

        Assert.Equal(paths.Length, await CountEntriesAsync(database, root.Id));
        FileEntry folder = before[directory];
        Assert.Equal(IndexEntryType.Directory, folder.EntryType);
        Assert.Equal(0, folder.SizeBytes);
        Assert.Equal("", folder.Extension);
        Assert.Equal(created, folder.CreatedAtFs);
        Assert.Equal(modified, folder.ModifiedAtFs);
        using (SafeFileHandle parent = WindowsRootDirectoryVerifier.OpenForScan(root, out _, CancellationToken.None))
        using (SafeFileHandle child = RootDirectoryHandles.OpenDirectory(directory, parent, list: false, forScan: true))
        {
            string id = RootDirectoryHandles.FormatFileId(RootDirectoryHandles.GetIdentity(child).Id);
            Assert.EndsWith($":{id}", folder.VolumeFileIdentity, StringComparison.Ordinal);
        }

        Assert.Equal(2, before[longFile].SizeBytes);
        Assert.NotEmpty(before[primary].VolumeFileIdentity!);
        Assert.Equal(before[primary].VolumeFileIdentity, before[alias].VolumeFileIdentity);
        Assert.NotEqual(before[primary].Id, before[alias].Id);
        foreach (string link in new[] { primary, alias })
        {
            FileEntry entry = before[link];
            Assert.Equal(IndexEntryType.File, entry.EntryType);
            Assert.Equal(3, entry.SizeBytes);
            Assert.Equal(created, entry.CreatedAtFs);
            Assert.Equal(modified, entry.ModifiedAtFs);
            Assert.Equal(TimeSpan.Zero, entry.ModifiedAtFs.Offset);
        }

        await SqliteFileEntryRepositoryTests.SetCurrentContentAsync(database, before[primary]);
        await scans.FinishAsync(first, ScanTerminalReason.Cancelled, Start.AddMinutes(1));
        using (FileStream stream = File.Open(Path.Combine(Selected, primary), FileMode.Append, FileAccess.Write))
        {
            stream.WriteByte(6);
        }

        DateTimeOffset newModified = modified.AddSeconds(1);
        File.SetLastWriteTimeUtc(Path.Combine(Selected, primary), newModified.UtcDateTime);
        string intermediate = Path.Combine(Selected, directory, "intermediate.txt");
        File.Move(Path.Combine(Selected, originalName), intermediate);
        File.Move(intermediate, Path.Combine(Selected, renamed));
        Assert.NotEqual(modified.UtcDateTime, Directory.GetLastWriteTimeUtc(Path.Combine(Selected, directory)));
        ScanRun second = await scans.StartAsync(root.Id, ScanType.Reconciliation, Start.AddMinutes(2));

        RootEnumerationResult repeat = (await collector.CollectAsync(second, Budget)).Enumeration;

        Assert.True(repeat.Exhausted, repeat.Failure?.ToString());
        Assert.Equal(paths.Length, await CountEntriesAsync(database, root.Id));
        foreach ((string path, FileEntry previous) in before)
        {
            string currentPath = path == originalName ? renamed : path;
            FileEntry current = Assert.IsType<FileEntry>(await entries.GetByPathAsync(root.Id, currentPath));
            Assert.Equal(previous.Id, current.Id);
            Assert.Equal(currentPath, current.RelativePath);
            Assert.Equal(second.Generation, current.LastSeenGeneration);
            Assert.Equal(previous.Revision + (path is primary or alias or originalName or directory ? 1 : 0), current.Revision);
            if (path is primary or alias)
            {
                Assert.Equal(4, current.SizeBytes);
                Assert.Equal(newModified, current.ModifiedAtFs);
                Assert.Null(current.Sha256);
            }
        }
    }

    [WindowsFact]
    public Task MetadataIsIdempotentAcrossDirectoryPages() => CheckRepeatedMetadataCollectionAsync(fileCount: 300);

    [MetadataPerformanceFact]
    public Task MeasureMetadataCollectionAcrossDirectoryPages() => CheckRepeatedMetadataCollectionAsync(fileCount: 1000, withExclusions: true);

    private async Task CheckRepeatedMetadataCollectionAsync(int fileCount, bool withExclusions = false)
    {
        TimeSpan budget = TimeSpan.FromMinutes(5);
        Directory.CreateDirectory(Selected);
        for (int i = 0; i < fileCount; i++)
        {
            File.WriteAllText(Path.Combine(Selected, $"entry-{i:D4}.txt"), string.Empty);
        }

        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        SqliteScanRunRepository scans = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        if (withExclusions)
        {
            Directory.CreateDirectory(Path.Combine(Selected, "excluded"));
            WriteHashFixtures(@"excluded\pruned.txt");
            root = await roots.ReplaceExclusionsAsync(root.Id, root.PolicyRevision, [new("excluded", true)], Start);
        }

        RootMetadataCollector collector = new(new(roots, new WindowsEnrolledTreeReader()), entries);

        async Task<FileEntry[]> CollectAsync(ScanType type, DateTimeOffset started)
        {
            ScanRun run = await scans.StartAsync(root.Id, type, started);
            Stopwatch timer = Stopwatch.StartNew();
            RootEnumerationResult result = (await collector.CollectAsync(run, budget)).Enumeration;
            timer.Stop();
            Assert.True(result.Exhausted, result.Failure?.ToString());
            output.WriteLine($"{type}: {fileCount} entries in {timer.Elapsed.TotalSeconds:F3} s ({fileCount / timer.Elapsed.TotalSeconds:F0} entries/s)");
            IReadOnlyList<FileEntry> page = await entries.ListChildrenAsync(root.Id, "", null, fileCount / 2);
            FileEntry[] observed = [.. page,
                .. await entries.ListChildrenAsync(root.Id, "", page[^1].RelativePath, fileCount / 2)];
            Assert.Equal(fileCount, await CountEntriesAsync(database, root.Id));
            Assert.All(observed, file => Assert.Equal(run.Generation, file.LastSeenGeneration));
            await scans.FinishAsync(run, ScanTerminalReason.Cancelled, started.AddMinutes(1));
            return observed;
        }

        FileEntry[] initial = await CollectAsync(ScanType.Initial, Start);
        FileEntry[] repeat = await CollectAsync(ScanType.Reconciliation, Start.AddMinutes(2));

        Assert.Equal(Enumerable.Range(0, fileCount).Select(i => $"entry-{i:D4}.txt"), initial.Select(file => file.RelativePath));
        Assert.Equal(initial.Select(file => (file.Id, file.RelativePath, file.Revision)),
            repeat.Select(file => (file.Id, file.RelativePath, file.Revision)));
    }

    [WindowsFact]
    public async Task MetadataReadsAnExclusivelyOpenFileAndClosesItsHandleBeforeDelivery()
    {
        IndexRoot root = OpenSyntheticRoot();
        string path = Path.Combine(Selected, "exclusive.txt");
        File.WriteAllBytes(path, [1]);
        using FileStream held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        SafeFileHandle? opened = null;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage,
            openFile: (parent, name) => opened = RootDirectoryHandles.OpenFileForMetadata(parent, name));

        var (discovery, hints) = await WalkAsync(new TestRootRepository(root), root.Id, reader);
        Assert.True(discovery.Exhausted);
        Assert.Equal("exclusive.txt", Assert.Single(hints).RelativePath);
        Assert.Null(opened);

        List<VerifiedRootMetadata> seen = [];
        bool wasClosedBeforeDelivery = false;
        RootEnumerationResult result = await WalkMetadataAsync(root, reader, (entry, _, _) =>
        {
            wasClosedBeforeDelivery = opened?.IsClosed == true;
            seen.Add(entry);
            return ValueTask.FromResult(RootMetadataOutcome.Continue);
        });

        Assert.True(result.Exhausted, result.Failure?.ToString() ?? string.Join(", ", result.GapCounts.Keys));
        Assert.True(wasClosedBeforeDelivery);
        Assert.Equal(1, Assert.Single(seen).SizeBytes);
    }

    [WindowsTheory]
    [InlineData("missing", RootEnumerationGap.FileVanished)]
    [InlineData("file", RootEnumerationGap.ChildReplaced)]
    [InlineData("directory", RootEnumerationGap.ChildReplaced)]
    public async Task AFileThatDisappearsOrIsReplacedBeforeOpenDoesNotPreventSafeWrites(
        string change, RootEnumerationGap expected)
    {
        Directory.CreateDirectory(Selected);
        const string victim = "0-victim.txt";
        const string safe = "z-safe.txt";
        File.WriteAllText(Path.Combine(Selected, victim), "synthetic");
        File.WriteAllText(Path.Combine(Selected, safe), "safe");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        ScanRun run = await new SqliteScanRunRepository(database).StartAsync(root.Id, ScanType.Initial, Start);
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openFile: (parent, leaf) =>
        {
            if (leaf == victim)
            {
                string path = Path.Combine(Selected, leaf);
                File.Move(path, Path.Combine(Parent, "moved.txt"));
                if (change == "file")
                {
                    File.WriteAllText(path, "replacement");
                }
                else if (change == "directory")
                {
                    Directory.CreateDirectory(path);
                }
            }

            return RootDirectoryHandles.OpenFileForMetadata(parent, leaf);
        });
        RootMetadataCollector collector = new(new(roots, reader), entries);

        RootEnumerationResult result = (await collector.CollectAsync(run, Budget)).Enumeration;

        Assert.Equal(ScanTerminalReason.CoverageGaps, result.ToTerminalReason());
        Assert.Null(result.Failure);
        Assert.Equal(expected, Assert.Single(result.GapCounts).Key);
        Assert.Equal(safe, Assert.Single(await entries.ListChildrenAsync(root.Id, "", null, 10)).RelativePath);
    }

    [WindowsTheory]
    [InlineData(FileAttributes.ReparsePoint, RootEnumerationGap.ReparseNotFollowed)]
    [InlineData(FileAttributes.Offline, RootEnumerationGap.PlaceholderSkipped)]
    [InlineData(RecallOnOpen, RootEnumerationGap.PlaceholderSkipped)]
    [InlineData(RecallOnDataAccess, RootEnumerationGap.PlaceholderSkipped)]
    public async Task UnsafeOpenedFileAttributesSkipOnlyThatFile(FileAttributes addedAttribute, RootEnumerationGap expected)
    {
        const string target = "0-file.txt";
        const string safe = "z-safe.txt";
        Directory.CreateDirectory(Selected);
        File.WriteAllText(Path.Combine(Selected, target), "synthetic");
        File.WriteAllText(Path.Combine(Selected, safe), "safe");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        ScanRun run = await new SqliteScanRunRepository(database).StartAsync(root.Id, ScanType.Initial, Start);
        SafeFileHandle? targeted = null;
        bool targetClosedBeforeSibling = false;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openFile: (parent, leaf) =>
        {
            if (leaf == target)
            {
                return targeted = RootDirectoryHandles.OpenFileForMetadata(parent, leaf);
            }

            targetClosedBeforeSibling = targeted?.IsClosed == true;
            return RootDirectoryHandles.OpenFileForMetadata(parent, leaf);
        }, readBasicInfo: handle =>
        {
            RootDirectoryHandles.BasicInfo info = RootDirectoryHandles.GetBasicInfo(handle);
            if (ReferenceEquals(handle, targeted))
            {
                info.Attributes |= addedAttribute;
            }

            return info;
        });
        RootMetadataCollector collector = new(new(roots, reader), entries);

        RootEnumerationResult result = (await collector.CollectAsync(run, Budget)).Enumeration;

        Assert.Null(result.Failure);
        Assert.Equal(ScanTerminalReason.CoverageGaps, result.ToTerminalReason());
        Assert.Equal(new KeyValuePair<RootEnumerationGap, long>(expected, 1), Assert.Single(result.GapCounts));
        Assert.True(targetClosedBeforeSibling);
        Assert.Null(await entries.GetByPathAsync(root.Id, target));
        Assert.Equal(safe, Assert.Single(await entries.ListChildrenAsync(root.Id, "", null, 10)).RelativePath);
    }

    [WindowsTheory]
    [InlineData(FileFailureStage.Open, 0xC0000056u, RootEnumerationGap.FileVanished, null)]
    [InlineData(FileFailureStage.Open, 0xC0000022u, RootEnumerationGap.ChildDenied, null)]
    [InlineData(FileFailureStage.Open, 0xC0000043u, RootEnumerationGap.ChildBusy, null)]
    [InlineData(FileFailureStage.Open, 0xC00000BAu, RootEnumerationGap.ChildReplaced, null)]
    [InlineData(FileFailureStage.Open, 0xC0000102u, RootEnumerationGap.InvalidMetadata, null)]
    [InlineData(FileFailureStage.Open, 0xC0000033u, null, RootEnumerationFailure.NativeIoFailed)]
    [InlineData(FileFailureStage.Open, 0xC00000A3u, null, RootEnumerationFailure.VolumeUnavailable)]
    [InlineData(FileFailureStage.Open, 0xC000000Du, null, RootEnumerationFailure.NativeIoFailed)]
    [InlineData(FileFailureStage.BasicInfo, 2u, RootEnumerationGap.FileVanished, null)]
    [InlineData(FileFailureStage.BasicInfo, 5u, RootEnumerationGap.ChildDenied, null)]
    [InlineData(FileFailureStage.BasicInfo, 123u, null, RootEnumerationFailure.NativeIoFailed)]
    [InlineData(FileFailureStage.StandardInfo, 0u, RootEnumerationGap.FileVanished, null)] // DeletePending flag.
    [InlineData(FileFailureStage.StandardInfo, 3u, RootEnumerationGap.FileVanished, null)]
    [InlineData(FileFailureStage.StandardInfo, 303u, RootEnumerationGap.FileVanished, null)]
    [InlineData(FileFailureStage.StandardInfo, 32u, RootEnumerationGap.ChildBusy, null)]
    [InlineData(FileFailureStage.StandardInfo, 1392u, RootEnumerationGap.InvalidMetadata, null)]
    [InlineData(FileFailureStage.StandardInfo, 21u, null, RootEnumerationFailure.VolumeUnavailable)]
    public async Task FileOpenAndInfoErrorsDistinguishCoverageGapsFromRootFailures(
        FileFailureStage stage, uint code, RootEnumerationGap? gap, RootEnumerationFailure? failure)
    {
        const string target = "0-file.txt";
        const string safe = "z-safe.txt";
        Directory.CreateDirectory(Selected);
        File.WriteAllText(Path.Combine(Selected, target), "synthetic");
        File.WriteAllText(Path.Combine(Selected, safe), "synthetic");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        ScanRun run = await new SqliteScanRunRepository(database).StartAsync(root.Id, ScanType.Initial, Start);
        SafeFileHandle? targeted = null;
        bool targetClosedBeforeSibling = false;
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openFile: (parent, leaf) =>
        {
            if (leaf != target)
            {
                targetClosedBeforeSibling = targeted?.IsClosed == true;
                return RootDirectoryHandles.OpenFileForMetadata(parent, leaf);
            }

            return stage == FileFailureStage.Open
                ? throw new DirectoryNativeException(unchecked((int)code), isNtStatus: true)
                : targeted = RootDirectoryHandles.OpenFileForMetadata(parent, leaf);
        }, readBasicInfo: handle =>
        {
            if (stage == FileFailureStage.BasicInfo && ReferenceEquals(handle, targeted))
            {
                throw new DirectoryNativeException(checked((int)code));
            }

            return RootDirectoryHandles.GetBasicInfo(handle);
        }, readStandardInfo: handle =>
        {
            if (stage != FileFailureStage.StandardInfo || !ReferenceEquals(handle, targeted))
            {
                return RootDirectoryHandles.GetStandardInfo(handle);
            }

            if (code != 0)
            {
                throw new DirectoryNativeException(checked((int)code));
            }

            RootDirectoryHandles.StandardInfo info = RootDirectoryHandles.GetStandardInfo(handle);
            info.DeletePending = 1;
            return info;
        });
        RootMetadataCollector collector = new(new(roots, reader), entries);

        RootEnumerationResult result = (await collector.CollectAsync(run, Budget)).Enumeration;

        IReadOnlyList<FileEntry> written = await entries.ListChildrenAsync(root.Id, "", null, 10);
        Assert.Equal(failure, result.Failure);
        Assert.False(result.Exhausted);
        if (gap is not null)
        {
            Assert.Equal(new KeyValuePair<RootEnumerationGap, long>(gap.Value, 1), Assert.Single(result.GapCounts));
            Assert.Equal(safe, Assert.Single(written).RelativePath);
        }
        else
        {
            Assert.Empty(result.GapCounts);
            Assert.Empty(written);
        }

        if (stage == FileFailureStage.Open)
        {
            Assert.Null(targeted);
        }
        else
        {
            Assert.True(targeted?.IsClosed);
            if (gap is not null)
            {
                Assert.True(targetClosedBeforeSibling);
            }
        }
    }

    public enum FileFailureStage { Open, BasicInfo, StandardInfo }

    [WindowsTheory]
    [InlineData(true, RootEnumerationGap.InvalidMetadata)]
    [InlineData(false, RootEnumerationGap.NormalizedPathConflict)]
    public async Task RejectedDirectoryHandleIsClosedWithoutListingItsChildren(
        bool invalidTime, RootEnumerationGap gap)
    {
        IndexRoot root = OpenSyntheticRoot();
        string directory = Directory.CreateDirectory(Path.Combine(Selected, "0-rejected")).FullName;
        File.WriteAllText(Path.Combine(directory, "descendant.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        SafeFileHandle? rejected = null;
        int childQueries = 0;
        WindowsEnrolledTreeReader reader = new((SafeFileHandle handle, Span<byte> buffer, out nuint bytes) =>
        {
            if (ReferenceEquals(handle, rejected))
            {
                childQueries++;
            }

            return WindowsDirectoryCursor.QueryPage(handle, buffer, out bytes);
        }, openChild: (parent, leaf) => rejected = RootDirectoryHandles.OpenDirectory(leaf, parent, list: true, forScan: true),
        readBasicInfo: handle =>
        {
            RootDirectoryHandles.BasicInfo info = RootDirectoryHandles.GetBasicInfo(handle);
            if (invalidTime && ReferenceEquals(handle, rejected))
            {
                info.LastWriteTime = -1;
            }

            return info;
        });
        List<string> seen = [];

        RootEnumerationResult result = await WalkMetadataAsync(root, reader, (entry, _, _) =>
        {
            seen.Add(entry.RelativePath);
            return ValueTask.FromResult(entry.EntryType == IndexEntryType.Directory
                ? RootMetadataOutcome.ConflictGap : RootMetadataOutcome.Continue);
        });

        Assert.Equal(gap, Assert.Single(result.GapCounts).Key);
        Assert.Null(result.Failure);
        Assert.False(result.Exhausted);
        Assert.Equal(0, childQueries);
        Assert.True(rejected?.IsClosed);
        Assert.Equal(invalidTime ? ["z-safe.txt"] : new[] { "0-rejected", "z-safe.txt" }, seen);
    }

    [WindowsTheory]
    [InlineData("file")]
    [InlineData("gap")]
    [InlineData("second-call")]
    [InlineData("discovery")]
    public void DirectorySkipMisuseThrowsWithoutLosingTheNextSibling(string scenario)
    {
        IndexRoot root = OpenSyntheticRoot();
        string parent = Directory.CreateDirectory(Path.Combine(Selected, "parent")).FullName;
        string target = Path.Combine(parent, "0-target");
        if (scenario is "second-call" or "discovery")
        {
            Directory.CreateDirectory(target);
        }
        else
        {
            File.WriteAllText(target, "synthetic");
        }

        File.WriteAllText(Path.Combine(parent, "z-sibling.txt"), "synthetic");
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage,
            openFile: (directory, leaf) => scenario == "gap" && leaf == "0-target"
                ? throw new DirectoryNativeException(5)
                : RootDirectoryHandles.OpenFileForMetadata(directory, leaf));
        RootEnumerationMode mode = scenario == "discovery" ? RootEnumerationMode.Discovery : RootEnumerationMode.Metadata;
        using IEnrolledTreeCursor cursor = reader.Open(root, EmptyExclusions(root), RootEnumerationLimits.MaximumDepth, mode);

        RootEnumerationRecord Read()
        {
            Assert.True(cursor.TryReadNext(out RootEnumerationRecord? record, CancellationToken.None));
            return record;
        }

        _ = Read(); // Parent directory.
        RootEnumerationRecord last = Read();
        switch (scenario)
        {
            case "file":
                Assert.Equal(IndexEntryType.File, Assert.IsType<RootEnumerationRecord.VerifiedEntry>(last).Metadata.EntryType);
                break;
            case "gap":
                Assert.Equal(RootEnumerationGap.ChildDenied, Assert.IsType<RootEnumerationRecord.Gap>(last).Reason);
                break;
            case "second-call":
                Assert.Equal(IndexEntryType.Directory, Assert.IsType<RootEnumerationRecord.VerifiedEntry>(last).Metadata.EntryType);
                cursor.SkipLastDirectory();
                break;
            case "discovery":
                Assert.Equal(IndexEntryType.Directory, Assert.IsType<RootEnumerationRecord.Entry>(last).Discovery.EntryType);
                break;
        }

        Assert.Throws<InvalidOperationException>(cursor.SkipLastDirectory);

        RootEnumerationRecord sibling = Read();
        Assert.Equal(@"parent\z-sibling.txt", mode == RootEnumerationMode.Metadata
            ? Assert.IsType<RootEnumerationRecord.VerifiedEntry>(sibling).Metadata.RelativePath
            : Assert.IsType<RootEnumerationRecord.Entry>(sibling).Discovery.RelativePath);
        Assert.False(cursor.TryReadNext(out _, CancellationToken.None));
    }

    [WindowsFact]
    public void HandleMetadataPreservesUtcFileTimeEdgesAndVolumeQualifiedIdentity()
    {
        IndexRoot root = OpenSyntheticRoot();
        long max = DateTime.MaxValue.ToFileTimeUtc();
        RootDirectoryHandles.FileIdentity identity = new()
        {
            VolumeSerial = 0xbeef,
            Id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),
        };
        RootDirectoryHandles.BasicInfo basic = new() { CreationTime = 0, LastWriteTime = max };

        VerifiedRootMetadata metadata = Assert.IsType<VerifiedRootMetadata>(
            WindowsEntryMetadata.Create(root, "edge.txt", IndexEntryType.File, identity, basic, 10));

        Assert.Equal(new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), metadata.CreatedAtFs);
        Assert.Equal(DateTimeOffset.MaxValue, metadata.ModifiedAtFs);
        Assert.Equal("000000000000beef:00112233445566778899aabbccddeeff", metadata.VolumeFileIdentity);
        Assert.Null(WindowsEntryMetadata.Create(root, "edge.txt", IndexEntryType.File, identity, basic, -1));
        basic.CreationTime = -1;
        Assert.Null(WindowsEntryMetadata.Create(root, "edge.txt", IndexEntryType.File, identity, basic, 0));
        basic.CreationTime = 0;
        basic.LastWriteTime = max + 1;
        Assert.Null(WindowsEntryMetadata.Create(root, "edge.txt", IndexEntryType.File, identity, basic, 0));
    }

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
        Assert.Null(result.ToTerminalReason());
    }

    [WindowsTheory]
    [InlineData("missing", RootEnumerationFailure.RootMissing, "root_missing")]
    [InlineData("replaced", RootEnumerationFailure.RootReplaced, "root_replaced")]
    [InlineData("file", RootEnumerationFailure.RootReplaced, "root_replaced")]
    [InlineData("denied", RootEnumerationFailure.RootAccessDenied, "root_access_denied")]
    [InlineData("offline", RootEnumerationFailure.VolumeUnavailable, "volume_unavailable")]
    public async Task RootIsReverifiedAfterEnrollment(string change, RootEnumerationFailure reason, string code)
    {
        Directory.CreateDirectory(Selected);
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteScanRunRepository scans = new(database);
        SqliteFileEntryRepository entries = new(database);
        IndexRoot root = await EnrollEnabledAsync(roots);
        RootScanRunner runner = new(scans, new(new(roots, new WindowsEnrolledTreeReader()), entries));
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

            RootScanResult result = await runner.RunAsync(root.Id, ScanType.Initial, Budget);
            Assert.Equal(reason, result.Collection.Enumeration.Failure);
            Assert.Equal(ScanStatus.Failed, result.Finish.Status);
            Assert.Equal(code, (await scans.GetLatestAsync(root.Id))?.ReasonCode);
            Assert.Equal(IndexRootStatus.Error, (await roots.GetByIdAsync(root.Id))?.Status);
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
        CreateFixtureJunction($@"selected\{junctionName}", "selected-sibling");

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
            Assert.Equal(ScanTerminalReason.CoverageGaps, result.ToTerminalReason());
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
    [InlineData(false, RootEnumerationFailure.Cancelled, ScanTerminalReason.Cancelled)]
    [InlineData(true, RootEnumerationFailure.Deadline, ScanTerminalReason.Deadline)]
    public async Task StalledWalkAllowsFileSavesAndReleasesDirectoriesOnCancellationOrDeadline(
        bool deadlineExpires, RootEnumerationFailure expectedFailure, ScanTerminalReason expectedReason)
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

            Assert.ThrowsAny<IOException>(() => Directory.Move(nested, nested + "-move"));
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
        Assert.Equal(expectedReason, result.ToTerminalReason());
        Directory.Move(nested, nested + "-released");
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
    [InlineData(false, ScanStatus.Incomplete, "coverage_gaps")]
    [InlineData(true, ScanStatus.Cancelled, "cancelled")]
    public async Task NonSuccessCanFinishAnExistingScanWithoutDeletingAnUnseenEntry(bool cancel, ScanStatus expectedStatus, string code)
    {
        Directory.CreateDirectory(Selected);
        string denied = Path.Combine(Selected, "0-denied");
        if (!cancel)
        {
            Directory.CreateDirectory(denied);
            File.WriteAllText(Path.Combine(denied, "unseen.txt"), "synthetic");
        }

        File.WriteAllText(Path.Combine(Selected, "z-safe.txt"), "synthetic");
        File.WriteAllText(Path.Combine(Selected, "zz-later.txt"), "synthetic");
        using SqliteConnectionFactory database = await CreateDatabaseAsync();
        SqliteIndexRootRepository roots = new(database);
        SqliteFileEntryRepository entries = new(database);
        SqliteScanRunRepository scans = new(database);
        IndexRoot root = await new RootEnrollment(new WindowsRootDirectoryVerifier(), roots).RegisterAsync(Selected);
        await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Ready, Start);
        string unseenPath = cancel ? "unseen.txt" : @"0-denied\unseen.txt";
        FileEntry unseen = await entries.UpsertAsync(root.Id,
            new FileEntryObservation(unseenPath, IndexEntryType.File, 0, Start, Start, Start));
        IndexRoot before = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        using CancellationTokenSource caller = new();
        Action? restoreAcl = cancel ? null : DenyList(denied);
        List<string> opened = [];
        WindowsEnrolledTreeReader reader = new(WindowsDirectoryCursor.QueryPage, openFile: (parent, name) =>
        {
            opened.Add(name);
            return RootDirectoryHandles.OpenFileForMetadata(parent, name);
        });
        TaskCompletionSource writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestScanRepository notifying = new(entries.IsScanContextCurrentAsync, async (context, observation, token) =>
        {
            if (!cancel)
            {
                return await entries.UpsertFromScanAsync(context, observation, token);
            }

            await using SqliteConnectionLease heldWriter = await database.OpenWriterAsync(token);
            Task<ScanObservationResult> pending = entries.UpsertFromScanAsync(context, observation, token);
            Assert.False(pending.IsCompleted);
            writing.TrySetResult();
            return await pending;
        });
        try
        {
            RootScanRunner runner = new(scans, new(new(roots, reader), notifying));
            Task<RootScanResult> collecting = runner.RunAsync(root.Id, ScanType.Reconciliation, Budget, cancellationToken: caller.Token);
            RootScanResult result;
            try
            {
                if (cancel)
                {
                    await writing.Task.WaitAsync(TestTimeout);
                    await caller.CancelAsync();
                }

                result = await collecting.WaitAsync(TestTimeout);
            }
            finally
            {
                await caller.CancelAsync();
                await collecting.WaitAsync(TestTimeout);
            }

            ScanRunSnapshot snapshot = Assert.IsType<ScanRunSnapshot>(await scans.GetLatestAsync(root.Id));
            Assert.Equal(expectedStatus, result.Finish.Status);
            Assert.Equal(expectedStatus, snapshot.Status);
            Assert.Equal(code, snapshot.ReasonCode);
            Assert.Equal(result.Run.CorrelationId, snapshot.CorrelationId);
            Assert.False(snapshot.VerifiedEnd);
            Assert.Equal(cancel ? new ScanProgress(0, 0, 0) : new ScanProgress(3, 2, 1), snapshot.Progress);
            Assert.Equal(cancel ? 0 : 1, snapshot.GapCounts?.GetValueOrDefault(RootEnumerationGap.ChildDenied));
            Assert.Equal(cancel ? ["z-safe.txt"] : new[] { "z-safe.txt", "zz-later.txt" }, opened);
            Assert.Equal(cancel ? 1 : 3, await CountEntriesAsync(database, root.Id));
        }
        finally
        {
            restoreAcl?.Invoke();
        }

        Assert.Equal(unseen, await entries.GetByIdAsync(root.Id, unseen.Id));
        IndexRoot after = Assert.IsType<IndexRoot>(await roots.GetByIdAsync(root.Id));
        Assert.Equal(before.LastScanAt, after.LastScanAt);
        Assert.Equal(before.IndexRevision + (cancel ? 2 : 4), after.IndexRevision);
        Directory.Move(Parent, Parent + "-released");
    }

    private async Task<IndexRoot> EnrollEnabledAsync(SqliteIndexRootRepository roots)
    {
        IndexRoot root = await new RootEnrollment(new WindowsRootDirectoryVerifier(), roots).RegisterAsync(Selected);
        return Assert.IsType<IndexRoot>(await roots.UpdateStateAsync(root.Id, true, IndexRootStatus.Pending, Start));
    }

    private static async Task<long> CountEntriesAsync(SqliteConnectionFactory database, long rootId)
    {
        await using SqliteConnectionLease lease = await database.OpenReaderAsync();
        await using var query = lease.Connection.CreateCommand();
        query.CommandText = "SELECT count(*) FROM file_entries WHERE root_id = $id;";
        query.Parameters.AddWithValue("$id", rootId);
        return Assert.IsType<long>(await query.ExecuteScalarAsync());
    }

    private static Task<RootEnumerationResult> WalkMetadataAsync(
        IndexRoot root, IEnrolledTreeReader reader, RootMetadataConsumer consume) =>
        new RootTreeEnumerator(new TestRootRepository(root), reader)
            .EnumerateMetadataAsync(CreateSyntheticRun(root), consume, (_, _) => Task.FromResult(true), checkpoint: null, Budget, CancellationToken.None)
            .WaitAsync(TestTimeout);

    private static ScanRun CreateSyntheticRun(IndexRoot root) =>
        new(1, root.Id, 1, root.PolicyRevision, Guid.NewGuid());

    private IndexRoot OpenSyntheticRoot()
    {
        Directory.CreateDirectory(Selected);
        using IVerifiedRootDirectory directory = new WindowsRootDirectoryVerifier().Open(Selected, CancellationToken.None);
        return new IndexRoot(1, directory.Path, SelectedFolderPath.NormalizeKey(directory.Path), "selected",
            true, IndexRootStatus.Ready, directory.VolumeIdentity, directory.DirectoryIdentity,
            1, 0, Start, Start, null, null);
    }

    private static RootExclusionSnapshot EmptyExclusions(IndexRoot root) =>
        new(root.Id, root.PolicyRevision, new([]));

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

    private static int WriteRecord(
        Span<byte> buffer, string name, Guid id, bool last, FileAttributes attributes = FileAttributes.Normal, uint reparseTag = 0)
    {
        // Build an independent FILE_ID_EXTD_DIR_INFORMATION fixture, including alignment between records.
        int length = 88 + name.Length * sizeof(char);
        int alignedLength = (length + 7) & ~7;
        buffer[..alignedLength].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, last ? 0u : (uint)alignedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[56..], (uint)attributes);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[60..], length - 88);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[68..], reparseTag);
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

    internal static Action DenyList(string path)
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

    private sealed class MetadataPerformanceFactAttribute : FactAttribute
    {
        public MetadataPerformanceFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LFI_RUN_PERFORMANCE") != "1")
            {
                Skip = "The Windows NTFS performance fixture requires LFI_RUN_PERFORMANCE=1.";
            }
        }
    }

    private sealed class NeverOpenReader : IEnrolledTreeReader
    {
        public IEnrolledTreeCursor Open(IndexRoot root, RootExclusionSnapshot exclusions, int maximumDepth, RootEnumerationMode mode) =>
            throw new InvalidOperationException("A disabled root must not be opened.");
    }
}
