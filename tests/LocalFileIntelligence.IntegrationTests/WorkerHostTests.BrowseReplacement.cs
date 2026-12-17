using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enumeration;
using LocalFileIntelligence.Storage;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed partial class WorkerHostTests
{
    [WindowsTheory]
    [InlineData("file")]
    [InlineData("ancestor")]
    public async Task BrowseNativeProbeRejectsSameNameReplacement(string replacedComponent)
    {
        const string directoryName = "synthetic-parent";
        const string fileName = "synthetic-leaf.txt";
        string selected = CreateDirectory($"synthetic-browse-replacement-{replacedComponent}");
        string parent = Directory.CreateDirectory(Path.Combine(selected, directoryName)).FullName;
        string file = Path.Combine(parent, fileName);
        await File.WriteAllTextAsync(file, "synthetic original");
        WindowsEnrolledTreeReaderTests.PrimeHashFixture(file);

        IndexRoot root;
        using (SqliteConnectionFactory seed = await CreateMigratedAsync(Data))
        {
            root = await EnrollAsync(new(seed), selected);
        }

        Assert.Equal(0, (await RunSinglePassAsync(Data)).Exit);

        BrowseEntry indexedParent;
        BrowseEntry indexedFile;
        using (SqliteConnectionFactory factory = await SqliteConnectionFactory.CreateAsync(Data))
        {
            SqliteDirectoryBrowseReader reader = new(factory);
            indexedParent = Assert.IsType<BrowseEntry>(await reader.ReadAsync(
                (snapshot, token) => snapshot.ReadPathAsync(root.Id, directoryName.ToUpperInvariant(), token), default));
            indexedFile = Assert.IsType<BrowseEntry>(await reader.ReadAsync(
                (snapshot, token) => snapshot.ReadPathAsync(root.Id,
                    $"{directoryName}\\{fileName}".ToUpperInvariant(), token), default));

            BrowsePathComponent[] chain = [ToComponent(indexedParent), ToComponent(indexedFile)];
            Assert.Equal(new(BrowseProbeState.Verified, chain.Length),
                WindowsBrowsePathVerifier.Verify(root, chain, default));

            if (replacedComponent == "file")
            {
                File.Move(file, file + ".original");
                await File.WriteAllTextAsync(file, "synthetic replacement");
            }
            else
            {
                Directory.Move(parent, parent + "-original");
                Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(file, "synthetic replacement");
            }

            int verifiedBeforeFailure = replacedComponent == "file" ? 1 : 0;
            Assert.Equal(new(BrowseProbeState.EntryUnavailable, verifiedBeforeFailure),
                WindowsBrowsePathVerifier.Verify(root, chain, default));

            var queries = new DirectoryBrowseQueries(new SqliteDirectoryBrowseReader(factory),
                new WindowsBrowsePathVerifier(
                    static (registration, components, token) =>
                        WindowsBrowsePathVerifier.Verify(registration, components, token),
                    default, static () => { }),
                static _ => false, TimeProvider.System, TimeSpan.FromSeconds(5));
            IpcRootGrant[] grants = [new(root.Id, AllowsContent: true, RootEnabled: true)];

            string pagePath = replacedComponent == "file" ? directoryName : string.Empty;
            var page = Assert.IsType<BrowseResult<BrowsePage>.Found>(await queries.ListAsync(grants,
                new(root.Id, pagePath, null, null, 25, 0, null),
                static (_, _) => new UnlimitedBrowseSizeBudget(), default)).Value;
            Assert.Empty(page.Entries);
            Assert.True(page.Partial);

            var tree = Assert.IsType<BrowseResult<BrowseTree>.Found>(await queries.TreeAsync(grants,
                new(root.Id, string.Empty, 2, 25), static _ => new UnlimitedBrowseSizeBudget(), default)).Value;
            Assert.True(tree.Truncated);
            if (replacedComponent == "file")
            {
                Assert.Equal(indexedParent.Id, Assert.Single(tree.Entries).Entry.Id);
            }
            else
            {
                Assert.Empty(tree.Entries);
            }

            Assert.Equal(new BrowseResult<BrowseEntry>.Failed(BrowseIssue.EntryNotFound, root.Id),
                await queries.MetadataAsync(grants, indexedFile.Id, default));
        }
    }

    private static BrowsePathComponent ToComponent(BrowseEntry entry) =>
        new(entry.RootId, entry.Path, entry.Key, entry.ParentKey, entry.Name, entry.Type, entry.Identity, entry,
            TraversalOnly: false);

    private sealed class UnlimitedBrowseSizeBudget : IBrowseSizeBudget
    {
        public bool FitsEmpty => true;
        public bool TryAdd(BrowseNode node) => true;
    }
}
