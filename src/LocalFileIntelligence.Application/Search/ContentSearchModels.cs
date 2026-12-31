using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Search;

public static class ContentSearchLimits
{
    public const int MaximumPhrases = 32;
}

public sealed record ContentSearchRequest(string Query, IReadOnlyList<long>? RootIds, int Limit, int Offset,
    long? ExpectedRevision);

public sealed record ContentSearchScope(IReadOnlyList<long> RootIds, bool Aggregate = true, bool Content = true);
public sealed record ContentSearchMatch(long FileId, long RootId, string Path, long Revision, string Excerpt, double Rank);

public enum ContentSearchIssue { RootNotFound, RootDisabled, Denied, Unavailable, Busy, TooLarge }

public abstract record ContentSearchOutcome
{
    private ContentSearchOutcome() { }

    public sealed record Page(IReadOnlyList<ContentSearchMatch> Matches, int? NextOffset, long Revision, bool Partial,
        ContentSearchScope Scope) : ContentSearchOutcome;

    public sealed record Failure(ContentSearchIssue Issue, ContentSearchScope? Scope = null) : ContentSearchOutcome;
}

public readonly record struct ContentCorpus(long ClientId, IReadOnlyList<long> RootIds);
public readonly record struct RankedContent(long FileId, long RootId, double Rank);
public readonly record struct ExcerptRange(int StartByte, int EndByte);
public sealed record StoredContent(long Revision, string Text, string Extractor, string Version, string ExtractedAt, long Units);

// Each read callback observes one committed snapshot and must not perform native filesystem probes.
public interface IContentSearchStore
{
    Task<T> ReadAsync<T>(Func<IContentSearchSnapshot, CancellationToken, Task<T>> read, CancellationToken token);
}

public interface IContentSearchSnapshot
{
    IDirectoryBrowseSnapshot Paths { get; }
    Task<IReadOnlyList<IpcRootGrant>?> ReadGrantsAsync(IpcCredential credential, CancellationToken token);
    Task<IReadOnlyList<RankedContent>> RankAsync(ContentCorpus corpus, IReadOnlyList<string> phrases, int offset,
        int take, CancellationToken token);
    Task<int?> ReadSizeAsync(ContentCorpus corpus, long fileId, CancellationToken token);
    Task<StoredContent> ReadTextAsync(ContentCorpus corpus, long fileId, CancellationToken token);
    Task<ExcerptRange> ReadExcerptRangeAsync(ContentCorpus corpus, long fileId, string expression, CancellationToken token);
}

public sealed class ContentSearchStoreBusyException(Exception cause) : Exception("The content search store is busy.", cause);
