using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Search;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class MetadataSearchHandler(MetadataSearchQueries queries)
{
    internal async ValueTask<PipeReply> ReadAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        if (request is not IpcRequest<SearchFilesRequest> search)
        {
            throw new InvalidOperationException("The metadata search handler received a different request.");
        }

        SearchFilesRequest payload = search.Payload;
        var outcome = await queries.SearchAsync(context.Credential, context.Grants,
            new(payload.Query, payload.RootIds, payload.Extensions, payload.Limit, payload.Offset, payload.ExpectedIndexRevision),
            BeginPage, token).ConfigureAwait(false);
        if (outcome is MetadataSearchOutcome.Failure failure)
        {
            return new PipeReply.Failure(failure.Issue switch
            {
                MetadataSearchIssue.RootNotFound => IpcErrorCodes.RootNotFound,
                MetadataSearchIssue.RootDisabled => IpcErrorCodes.RootDisabled,
                MetadataSearchIssue.Unavailable => IpcErrorCodes.ServiceUnavailable,
                MetadataSearchIssue.Busy => IpcErrorCodes.IndexBusy,
                MetadataSearchIssue.TooLarge => IpcErrorCodes.SizeLimitExceeded,
                _ => throw new InvalidOperationException("Unknown metadata search outcome."),
            }, Retryable: failure.Issue == MetadataSearchIssue.Busy)
            {
                Scope = failure.Scope is { } scope ? ProjectScope(scope) : null,
            };
        }

        var page = (MetadataSearchOutcome.Page)outcome;
        var result = ProjectPage(page.Entries.Select(ProjectEntry).ToArray(), page.NextOffset, page.Revision, page.Partial);
        PipeReplyScope replyScope = ProjectScope(page.Scope);
        return BrowseSize.Fits(result) ? new PipeReply.Result<SearchFilesResult>(result) { Scope = replyScope }
            : new PipeReply.Failure(IpcErrorCodes.SizeLimitExceeded) { Scope = replyScope };
    }

    private static Func<BrowseEntry, bool> BeginPage(long revision)
    {
        var budget = BrowseSize.Start(ProjectPage([], 10_000, revision, partial: false));
        return entry => budget.TryAdd(ProjectEntry(entry));
    }

    private static SearchFilesResult ProjectPage(IReadOnlyList<MetadataMatch> entries, int? next, long revision, bool partial) =>
        new() { Entries = entries, NextOffset = next, IndexRevision = revision, Partial = partial };

    private static MetadataMatch ProjectEntry(BrowseEntry entry) => new()
    {
        FileId = entry.Id,
        RootId = entry.RootId,
        RelativePath = entry.Path,
        Name = entry.Name,
        EntryType = entry.Type switch
        {
            IndexEntryType.File => EntryType.File,
            IndexEntryType.Directory => EntryType.Directory,
            _ => throw new InvalidOperationException("Unknown metadata search entry type."),
        },
        SizeBytes = entry.Size,
        ModifiedAt = entry.Modified,
        Revision = entry.Revision,
    };

    private static PipeReplyScope ProjectScope(MetadataSearchScope scope) =>
        new(scope.Aggregate ? PipeScopeKind.Aggregate : PipeScopeKind.Root,
            scope.RootIds.Select(static id => new PipeRootAccess(id, Content: false)).ToArray());
}
