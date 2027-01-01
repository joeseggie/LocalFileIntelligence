using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Explorer;

public enum BrowseIssue { RootNotFound, RootDisabled, InvalidPath, EntryNotFound, Busy, TooLarge, Unavailable }

public abstract record BrowseResult<T> where T : class
{
    private BrowseResult() { }

    public sealed record Found(T Value) : BrowseResult<T>;
    public sealed record Failed(BrowseIssue Issue, long? RootId = null) : BrowseResult<T>;
}

public sealed record BrowseRoot(IndexRoot Registration, long VisibleGenerationFloor)
{
    public long Id => Registration.Id;
}

public sealed record BrowseEntry(
    long Id, long RootId, string Path, string Key, string ParentKey, string Name, string Extension,
    IndexEntryType Type, long Size, string? Identity, FileEntryIndexingStatus IndexingStatus, bool Deleted,
    long Generation, long Revision, DateTimeOffset Created, DateTimeOffset Modified, DateTimeOffset? Indexed,
    FileEntryExtractionStatus ExtractionStatus)
{
    public long? NtfsChangeTimeTicks { get; init; }
}

public sealed record BrowsePathComponent(
    long RootId, string Path, string Key, string ParentKey, string Name, IndexEntryType Type, string? Identity,
    BrowseEntry? Entry, bool TraversalOnly);

public sealed record BrowseRootLabel(long Id, string Name, IndexRootStatus Status, bool AllowsContent);
public sealed record BrowseRootList(IReadOnlyList<BrowseRootLabel> Roots);
public sealed record BrowsePageRequest(long RootId, string Path, IndexEntryType? Type, IReadOnlyList<string>? Extensions,
    int Limit, int Offset, long? ExpectedRevision);
public sealed record BrowsePageCandidateQuery(long RootId, string ParentKey, int Offset, int Limit,
    IndexEntryType? Type, IReadOnlyList<string>? Extensions, long VisibleGenerationFloor);
public sealed record BrowsePageCandidateSummary(int RawCount, int MatchingCount, bool SawBelowFloor);
public sealed record BrowsePage(long RootId, string Path, IReadOnlyList<BrowseEntry> Entries,
    int? NextOffset, long Revision, bool Partial);
public sealed record BrowseTreeRequest(long RootId, string Path, int Depth, int Limit);
public sealed record BrowseNode(BrowseEntry Entry, int Depth);
public sealed record BrowseTree(long RootId, string Path, IReadOnlyList<BrowseNode> Entries, bool Truncated);

// Each read callback observes one committed snapshot. It must not perform native probes.
public interface IDirectoryBrowseStore
{
    Task<T> ReadAsync<T>(Func<IDirectoryBrowseSnapshot, CancellationToken, Task<T>> read, CancellationToken token);
}

public interface IDirectoryBrowseSnapshot
{
    Task<BrowseRoot?> ReadRootAsync(long id, CancellationToken token);
    Task<RootExclusionRules> ReadExclusionsAsync(long rootId, CancellationToken token);
    Task<BrowseEntry?> ReadPathAsync(long rootId, string key, CancellationToken token);
    Task<BrowseEntry?> FindEntryAsync(long id, IReadOnlyList<long> enabledRoots, CancellationToken token);
    IAsyncEnumerable<BrowseEntry> ReadChildrenAsync(long rootId, string parent, string after, int limit,
        CancellationToken token);
    Task<BrowsePageCandidateSummary> ReadPageCandidateSummaryAsync(BrowsePageCandidateQuery query, int rawLimit,
        CancellationToken token);
    IAsyncEnumerable<BrowseEntry> ReadPageCandidatesAsync(BrowsePageCandidateQuery query, CancellationToken token);
    IAsyncEnumerable<BrowseEntry> ReadEntriesAsync(long rootId, IReadOnlyList<long> ids, CancellationToken token);
}

public sealed class BrowseStoreBusyException(Exception cause) : Exception("The browse store is busy.", cause);

public enum BrowseProbeState { Verified, RootUnavailable, EntryUnavailable, Busy }

public readonly record struct BrowseProbeResult(BrowseProbeState State, int VerifiedComponents = 0);

public interface IBrowsePathVerifier
{
    Task<BrowseProbeResult> VerifyAsync(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, CancellationToken token);
}

public interface IBrowseSizeBudget
{
    bool FitsEmpty { get; }
    bool TryAdd(BrowseNode node);
}

public interface IDirectoryBrowseQueries
{
    Task<BrowseResult<BrowseRootList>> ListRootsAsync(IReadOnlyList<IpcRootGrant> grants, CancellationToken token);
    Task<BrowseResult<BrowsePage>> ListAsync(IReadOnlyList<IpcRootGrant> grants, BrowsePageRequest request,
        Func<string, long, IBrowseSizeBudget> sizeBudget, CancellationToken token);
    Task<BrowseResult<BrowseTree>> TreeAsync(IReadOnlyList<IpcRootGrant> grants, BrowseTreeRequest request,
        Func<string, IBrowseSizeBudget> sizeBudget, CancellationToken token);
    Task<BrowseResult<BrowseEntry>> MetadataAsync(IReadOnlyList<IpcRootGrant> grants, long id, CancellationToken token);
}
