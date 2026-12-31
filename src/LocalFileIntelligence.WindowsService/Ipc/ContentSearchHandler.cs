using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class ContentSearchHandler(ContentSearchQueries queries)
{
    internal async ValueTask<PipeReply> ReadAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        if (request is not IpcRequest<SearchContentRequest> search)
        {
            throw new InvalidOperationException("The content search handler received a different request.");
        }

        SearchContentRequest payload = search.Payload;
        var outcome = await queries.SearchAsync(context.Credential, context.Grants,
            new(payload.Query, payload.RootIds, payload.Limit, payload.Offset, payload.ExpectedIndexRevision),
            BeginPage, token).ConfigureAwait(false);
        if (outcome is ContentSearchOutcome.Failure failure)
        {
            return new PipeReply.Failure(failure.Issue switch
            {
                ContentSearchIssue.RootNotFound => IpcErrorCodes.RootNotFound,
                ContentSearchIssue.RootDisabled => IpcErrorCodes.RootDisabled,
                ContentSearchIssue.Denied => IpcErrorCodes.AccessDenied,
                ContentSearchIssue.Unavailable => IpcErrorCodes.ServiceUnavailable,
                ContentSearchIssue.Busy => IpcErrorCodes.IndexBusy,
                ContentSearchIssue.TooLarge => IpcErrorCodes.SizeLimitExceeded,
                _ => throw new InvalidOperationException("Unknown content search outcome."),
            }, Retryable: failure.Issue == ContentSearchIssue.Busy)
            {
                Scope = failure.Scope is { } scope ? ProjectScope(scope) : null,
            };
        }

        var page = (ContentSearchOutcome.Page)outcome;
        var result = ProjectPage(page.Matches.Select(ProjectMatch).ToArray(), page.NextOffset, page.Revision, page.Partial);
        PipeReplyScope replyScope = ProjectScope(page.Scope);
        return BrowseSize.Fits(result) ? new PipeReply.Result<SearchContentResult>(result) { Scope = replyScope }
            : new PipeReply.Failure(IpcErrorCodes.SizeLimitExceeded) { Scope = replyScope };
    }

    private static Func<ContentSearchMatch, bool> BeginPage(long revision)
    {
        var budget = BrowseSize.Start(ProjectPage([], 10_000, revision, partial: false));
        return match => budget.TryAdd(ProjectMatch(match));
    }

    private static SearchContentResult ProjectPage(IReadOnlyList<ContentMatch> matches, int? next, long revision, bool partial) =>
        new() { Matches = matches, NextOffset = next, IndexRevision = revision, Partial = partial };

    private static ContentMatch ProjectMatch(ContentSearchMatch match) => new()
    {
        FileId = match.FileId,
        RootId = match.RootId,
        RelativePath = match.Path,
        Revision = match.Revision,
        Excerpt = match.Excerpt,
        Rank = match.Rank,
    };

    private static PipeReplyScope ProjectScope(ContentSearchScope scope) =>
        new(scope.Aggregate ? PipeScopeKind.Aggregate : PipeScopeKind.Root,
            scope.RootIds.Select(id => new PipeRootAccess(id, scope.Content)).ToArray());
}
