using System.Security.Cryptography;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Enumeration;
using Microsoft.Win32.SafeHandles;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WindowsEnrolledTreeReaderTests
{
    [WindowsFact]
    public async Task NamedRecheckUsesBoundedNtfsQueriesAndTraversesAnExactExcludedDirectory()
    {
        string parent = Directory.CreateDirectory(Path.Combine(Selected, "Nested")).FullName;
        for (int index = 0; index < 640; index++)
        {
            using FileStream _ = File.Create(Path.Combine(parent, $"sibling-{index:D4}.txt"));
        }

        byte[] contents = [3, 2, 1];
        string name = Path.Combine(parent, "Target.bin");
        await File.WriteAllBytesAsync(name, contents);
        IndexRoot root = OpenSyntheticRoot();
        List<string?> filters = [];
        WindowsVerifiedPathReader reader = new(Query, readBasic: new StableFileChangeTimes(name).Read);

        var opened = Assert.IsType<VerifiedPathLookup.Opened>(reader.Open(
            root, new(root.Id, root.PolicyRevision, new([new("Nested", false)])), @"NESTED\TARGET.BIN", default));
        using IVerifiedPathFile file = opened.File;
        Assert.Equal(@"Nested\Target.bin", file.Observation.File.RelativePath);
        Assert.Equal("NESTED", Assert.Single(file.Observation.Ancestors).PathKey);
        Assert.Equal(new string?[] { "NESTED", null, "TARGET.BIN", null }, filters);
        VerifiedPathHash hash = await file.HashAsync(default);
        Assert.Equal(PathJobOutcome.HashVerified, hash.Outcome);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(contents)), hash.Digest);
        Assert.Null(file.Recheck(default));
        Assert.Equal(4, filters.Count);
        await File.WriteAllBytesAsync(name, [6, 5, 4, 3]);
        Assert.Equal(PathJobOutcome.FileChanged, file.Recheck(default));

        int Query(SafeFileHandle handle, Span<byte> buffer, string? filter, out nuint bytes)
        {
            Assert.Equal(16 * 1024, buffer.Length);
            filters.Add(filter);
            return WindowsDirectoryCursor.QueryNamedPage(handle, buffer, filter, out bytes);
        }
    }

    [WindowsTheory]
    [InlineData(0xC000000Fu, PathJobOutcome.RootRecheckRequired)]
    [InlineData(0xC0000022u, PathJobOutcome.PathAccessDenied)]
    [InlineData(0xC0000267u, PathJobOutcome.PathUnsafe)]
    [InlineData(0xC0000102u, PathJobOutcome.PathInvalidMetadata)]
    [InlineData(0xC0000043u, PathJobOutcome.PathBusy)]
    [InlineData(0xC000026Eu, PathJobOutcome.RootUnavailable)]
    [InlineData(0xC0000001u, PathJobOutcome.NativeIoFailed)]
    [InlineData(0x80000005u, PathJobOutcome.NativeProtocolError)]
    public void NamedRecheckClassifiesNativeFailuresWithoutOpeningAFile(uint status, PathJobOutcome expected)
    {
        Directory.CreateDirectory(Selected);
        IndexRoot root = OpenSyntheticRoot();
        int queries = 0;
        WindowsVerifiedPathReader reader = new(Query, openFile: (_, _) =>
            throw new InvalidOperationException("A rejected path must not be opened."));
        var rejected = Assert.IsType<VerifiedPathLookup.Rejected>(reader.Open(root, EmptyExclusions(root), "ITEM.TXT", default));
        Assert.Equal(expected, rejected.Outcome);
        Assert.Equal(1, queries);

        int Query(SafeFileHandle handle, Span<byte> buffer, string? filter, out nuint bytes)
        {
            Assert.Equal("ITEM.TXT", filter);
            queries++;
            bytes = 0;
            return unchecked((int)status);
        }
    }

    [WindowsTheory]
    [InlineData(0xC0000022u, PathJobOutcome.RootAccessDenied)]
    [InlineData(0xC000026Eu, PathJobOutcome.RootUnavailable)]
    [InlineData(0xC0000034u, PathJobOutcome.RootUnavailable)]
    [InlineData(0xC0000103u, PathJobOutcome.RootUnverified)]
    public void RootRecheckDistinguishesUnavailabilityFromDenialOrReplacement(uint status, PathJobOutcome expected)
    {
        Assert.Equal(expected, WindowsDirectoryErrors.ForPathRoot(new DirectoryNativeException(unchecked((int)status), isNtStatus: true)));
    }

    [WindowsTheory]
    [InlineData("different-long-name", PathJobOutcome.RootRecheckRequired, 1)]
    [InlineData("ambiguous", PathJobOutcome.RootRecheckRequired, 2)]
    [InlineData("offline", PathJobOutcome.PathUnsafe, 2)]
    [InlineData("reparse", PathJobOutcome.PathUnsafe, 2)]
    [InlineData("reparse", PathJobOutcome.PathUnsafe, 2, true)]
    [InlineData("reparse-tag", PathJobOutcome.PathUnsafe, 2)]
    [InlineData("reparse-tag", PathJobOutcome.PathUnsafe, 2, true)]
    [InlineData("device", PathJobOutcome.PathUnsafe, 2)]
    [InlineData("device", PathJobOutcome.PathUnsafe, 2, true)]
    [InlineData("directory", PathJobOutcome.RootRecheckRequired, 2)]
    [InlineData("malformed", PathJobOutcome.NativeProtocolError, 1)]
    public void NamedRecheckRejectsUncertainMatchesWithoutTryingAnUnfilteredWalk(string scenario, PathJobOutcome expected,
        int expectedQueries, bool ancestor = false)
    {
        Directory.CreateDirectory(Selected);
        IndexRoot root = OpenSyntheticRoot();
        int queries = 0;
        WindowsVerifiedPathReader reader = new(Query, openFile: (_, _) =>
            throw new InvalidOperationException("A rejected path must not be opened."));
        string key = ancestor ? @"ITEM.TXT\CHILD.TXT" : "ITEM.TXT";
        var rejected = Assert.IsType<VerifiedPathLookup.Rejected>(reader.Open(root, EmptyExclusions(root), key, default));
        Assert.Equal(expected, rejected.Outcome);
        Assert.Equal(expectedQueries, queries);

        int Query(SafeFileHandle handle, Span<byte> buffer, string? filter, out nuint bytes)
        {
            Assert.Equal(queries == 0 ? "ITEM.TXT" : null, filter);
            queries++;
            if (queries == 2 && scenario != "ambiguous")
            {
                bytes = 0;
                return unchecked((int)0x80000006);
            }

            if (scenario == "malformed")
            {
                return WriteMalformedPage(buffer, PageCorruption.OddNameLength, out bytes);
            }

            FileAttributes attributes = scenario switch
            {
                "offline" => RecallOnDataAccess,
                "reparse" => FileAttributes.ReparsePoint,
                "device" => FileAttributes.Device,
                "directory" => FileAttributes.Directory,
                _ => ancestor ? FileAttributes.Directory : FileAttributes.Normal,
            };
            if (ancestor)
            {
                attributes |= FileAttributes.Directory;
            }

            bytes = (nuint)WriteRecord(buffer, scenario == "different-long-name" ? "other.txt" : "Item.txt", Guid.NewGuid(),
                last: true, attributes, reparseTag: scenario == "reparse-tag" ? 0xA000000Cu : 0u);
            return 0;
        }
    }

    [WindowsTheory]
    [InlineData(@"ALIAS~1\FILE.TXT")]
    [InlineData("ITEM?.TXT")]
    [InlineData("ITEM.TXT:STREAM")]
    [InlineData(@"..\ITEM.TXT")]
    public void NamedRecheckNeverLooksUpUnsafeComponents(string path)
    {
        Directory.CreateDirectory(Selected);
        IndexRoot root = OpenSyntheticRoot();
        WindowsVerifiedPathReader reader = new(static (SafeFileHandle _, Span<byte> _, string? _, out nuint _) =>
            throw new InvalidOperationException("Unsafe keys must not be sent to the native query."));
        var rejected = Assert.IsType<VerifiedPathLookup.Rejected>(reader.Open(root, EmptyExclusions(root), path, default));
        Assert.Equal(PathJobOutcome.PathUnsafe, rejected.Outcome);
    }

    [WindowsFact]
    public void NamedRecheckRejectsFileReplacementAndAChangedRootBinding()
    {
        Directory.CreateDirectory(Selected);
        string name = Path.Combine(Selected, "item.txt");
        File.WriteAllText(name, "original");
        IndexRoot root = OpenSyntheticRoot();
        WindowsVerifiedPathReader reader = new(WindowsDirectoryCursor.QueryNamedPage, openFile: (parent, leaf) =>
        {
            File.Move(name, Path.Combine(Selected, "old.txt"));
            File.WriteAllText(name, "new");
            return RootDirectoryHandles.OpenFileForMetadata(parent, leaf);
        });
        var rejected = Assert.IsType<VerifiedPathLookup.Rejected>(reader.Open(root, EmptyExclusions(root), "ITEM.TXT", default));
        Assert.Equal(PathJobOutcome.FileChanged, rejected.Outcome);

        Directory.Move(Selected, Path.Combine(Parent, "previous"));
        Directory.CreateDirectory(Selected);
        VerifiedRootProbe probe = reader.ProbeRoot(root, default);
        Assert.Equal(PathJobOutcome.RootUnverified, probe.Failure);
        Assert.Equal(RootBindingLossKind.Replaced, probe.Loss?.Kind);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedMissRequiresStoredSpellingOnAFreshVerifiedParent(bool recreated)
    {
        string parent = Directory.CreateDirectory(Path.Combine(Selected, "Nested")).FullName;
        string name = Path.Combine(parent, "Camel.txt");
        IndexRoot root = OpenSyntheticRoot();
        SafeFileHandle? firstMiss = null;
        bool confirmed = false;
        WindowsVerifiedPathReader reader = new(Query);

        VerifiedPathLookup result = reader.Open(root, EmptyExclusions(root), @"NESTED\CAMEL.TXT", default,
            new(@"Nested\Camel.txt", IndexEntryType.File, false));
        Assert.True(confirmed);
        if (recreated)
        {
            Assert.Equal(PathJobOutcome.RootRecheckRequired, Assert.IsType<VerifiedPathLookup.Rejected>(result).Outcome);
        }
        else
        {
            VerifiedPathAbsence evidence = Assert.IsType<VerifiedPathLookup.Absent>(result).Evidence;
            Assert.Equal(@"Nested\Camel.txt", evidence.MissingRelativePath);
            Assert.Equal("NESTED", Assert.Single(evidence.Ancestors).PathKey);
        }

        int Query(SafeFileHandle handle, Span<byte> buffer, string? filter, out nuint bytes)
        {
            if (filter == "CAMEL.TXT")
            {
                firstMiss = handle;
            }
            else if (filter == "Camel.txt")
            {
                Assert.NotNull(firstMiss);
                Assert.NotEqual(firstMiss.DangerousGetHandle(), handle.DangerousGetHandle());
                confirmed = true;
                if (recreated)
                {
                    File.WriteAllText(name, "synthetic replacement");
                }
            }

            return WindowsDirectoryCursor.QueryNamedPage(handle, buffer, filter, out bytes);
        }
    }
}
