using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Search;

internal sealed record ContentSearchRequest(string Query, IReadOnlyList<long>? RootIds, int Limit, int Offset,
    long? ExpectedRevision);

internal sealed record ContentSearchScope(IReadOnlyList<long> RootIds, bool Aggregate = true, bool Content = true);
internal sealed record ContentSearchMatch(long FileId, long RootId, string Path, long Revision, string Excerpt, double Rank);

internal enum ContentSearchIssue { RootNotFound, RootDisabled, Denied, Unavailable, Busy, TooLarge }

internal abstract record ContentSearchOutcome
{
    internal sealed record Page(IReadOnlyList<ContentSearchMatch> Matches, int? NextOffset, long Revision, bool Partial,
        ContentSearchScope Scope) : ContentSearchOutcome;

    internal sealed record Failure(ContentSearchIssue Issue, ContentSearchScope? Scope = null) : ContentSearchOutcome;
}

internal readonly record struct ContentCorpus(long ClientId, IReadOnlyList<long> RootIds);
internal readonly record struct RankedContent(long FileId, long RootId, double Rank);
internal readonly record struct ExcerptRange(int StartByte, int EndByte);
internal sealed record StoredContent(long Revision, string Text, string Extractor, string Version, string ExtractedAt, long Units);

internal interface IContentSearchStore
{
    Task<T> ReadAsync<T>(Func<IContentSearchSnapshot, CancellationToken, Task<T>> read, CancellationToken token);
}

internal interface IContentSearchSnapshot
{
    IDirectoryBrowseSnapshot Paths { get; }
    Task<IReadOnlyList<IpcRootGrant>?> ReadGrantsAsync(IpcCredential credential, CancellationToken token);
    Task<IReadOnlyList<RankedContent>> RankAsync(ContentCorpus corpus, IReadOnlyList<string> phrases, int offset,
        int take, CancellationToken token);
    Task<int?> ReadSizeAsync(ContentCorpus corpus, long fileId, CancellationToken token);
    Task<StoredContent> ReadTextAsync(ContentCorpus corpus, long fileId, CancellationToken token);
    Task<ExcerptRange> ReadExcerptRangeAsync(ContentCorpus corpus, long fileId, string expression, CancellationToken token);
}

internal sealed class ContentSearchStoreBusyException(Exception cause) : Exception("The content search store is busy.", cause);
