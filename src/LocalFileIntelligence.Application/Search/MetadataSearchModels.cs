using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Search;

public sealed record MetadataSearchRequest(string Query, IReadOnlyList<long>? RootIds, IReadOnlyList<string>? Extensions,
    int Limit, int Offset, long? ExpectedRevision);

public sealed record MetadataSearchScope(IReadOnlyList<long> RootIds, bool Aggregate = true);

public enum MetadataSearchIssue { RootNotFound, RootDisabled, Unavailable, Busy, TooLarge }

public abstract record MetadataSearchOutcome
{
    private MetadataSearchOutcome() { }

    public sealed record Page(IReadOnlyList<BrowseEntry> Entries, int? NextOffset, long Revision, bool Partial,
        MetadataSearchScope Scope) : MetadataSearchOutcome;

    public sealed record Failure(MetadataSearchIssue Issue, MetadataSearchScope? Scope = null) : MetadataSearchOutcome;
}

public sealed record MetadataCandidateQuery(IReadOnlyList<long> RootIds, IReadOnlyList<string> Terms,
    IReadOnlyList<string>? Extensions, int Offset, int Take);

public interface IMetadataSearchStore
{
    // Each callback observes one committed snapshot and must not perform native probes.
    Task<T> ReadAsync<T>(Func<IMetadataSearchSnapshot, CancellationToken, Task<T>> read, CancellationToken token);
}

public interface IMetadataSearchSnapshot
{
    IDirectoryBrowseSnapshot Paths { get; }
    Task<IReadOnlyList<IpcRootGrant>?> ReadGrantsAsync(IpcCredential credential, CancellationToken token);
    IAsyncEnumerable<BrowseEntry> ReadCandidatesAsync(MetadataCandidateQuery query, CancellationToken token);
}
