using System.Text.Json;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.WindowsService.Ipc;

internal sealed class DirectoryBrowseHandler(IDirectoryBrowseQueries queries)
{
    internal async ValueTask<PipeReply> ReadAsync(PipeRequestContext context, IpcRequest request, CancellationToken token)
    {
        switch (request)
        {
            case IpcRequest<ListIndexRootsRequest> { Payload.IncludeDisabled: false }:
                return Map(await queries.ListRootsAsync(context.Grants, token).ConfigureAwait(false), rootList =>
                    new ListIndexRootsResult
                    {
                        Roots = rootList.Roots.Select(static root => new QueryRoot
                        {
                            RootId = root.Id,
                            DisplayName = root.Name,
                            Enabled = true,
                            ContentAllowed = root.AllowsContent,
                            Status = ProjectStatus(root.Status),
                        }).ToArray(),
                    }, rootList => new(PipeScopeKind.Aggregate, rootList.Roots.Select(static root =>
                        new PipeRootAccess(root.Id, root.AllowsContent)).ToArray()));
            case IpcRequest<ListDirectoryRequest> page:
                ListDirectoryRequest list = page.Payload;
                return Map(await queries.ListAsync(context.Grants, new(list.RootId, list.RelativePath, list.EntryType switch
                {
                    EntryTypeFilter.All => null,
                    EntryTypeFilter.File => IndexEntryType.File,
                    EntryTypeFilter.Directory => IndexEntryType.Directory,
                    _ => throw new InvalidOperationException("Invalid browse entry filter."),
                }, list.Extensions, list.Limit, list.Offset, list.ExpectedIndexRevision),
                    (path, revision) => BrowseSize.Start(ProjectPage(list.RootId, path, [], 10_000, revision, partial: false),
                        static node => ProjectEntry(node.Entry)), token).ConfigureAwait(false),
                    result => ProjectPage(result.RootId, result.Path, result.Entries.Select(ProjectEntry).ToArray(),
                        result.NextOffset, result.Revision, result.Partial),
                    result => Scope(PipeScopeKind.Root, result.RootId));
            case IpcRequest<GetDirectoryTreeRequest> tree:
                GetDirectoryTreeRequest walk = tree.Payload;
                return Map(await queries.TreeAsync(context.Grants, new(walk.RootId, walk.RelativePath, walk.Depth, walk.EntryLimit),
                    path => BrowseSize.Start(ProjectTree(walk.RootId, path, [], truncated: false), ProjectNode), token).ConfigureAwait(false),
                    result => ProjectTree(result.RootId, result.Path, result.Entries.Select(ProjectNode).ToArray(), result.Truncated),
                    result => Scope(PipeScopeKind.Root, result.RootId));
            case IpcRequest<GetFileMetadataRequest> metadata:
                return Map(await queries.MetadataAsync(context.Grants, metadata.Payload.FileId, token).ConfigureAwait(false),
                    ProjectMetadata, result => Scope(PipeScopeKind.File, result.RootId), PipeScopeKind.File);
            default:
                return new PipeReply.Failure(IpcErrorCodes.ServiceUnavailable);
        }
    }

    private static PipeReply Map<T, TResult>(BrowseResult<T> result, Func<T, TResult> project,
        Func<T, PipeReplyScope> scope, PipeScopeKind failureKind = PipeScopeKind.Root) where T : class where TResult : class
    {
        if (result is BrowseResult<T>.Failed failure)
        {
            return new PipeReply.Failure(failure.Issue switch
            {
                BrowseIssue.RootNotFound => IpcErrorCodes.RootNotFound,
                BrowseIssue.RootDisabled => IpcErrorCodes.RootDisabled,
                BrowseIssue.InvalidPath => IpcErrorCodes.PathOutsideRoot,
                BrowseIssue.EntryNotFound => IpcErrorCodes.FileNotFound,
                BrowseIssue.Busy => IpcErrorCodes.IndexBusy,
                BrowseIssue.TooLarge => IpcErrorCodes.SizeLimitExceeded,
                BrowseIssue.Unavailable => IpcErrorCodes.ServiceUnavailable,
                _ => throw new InvalidOperationException("Unknown browse failure."),
            }, Retryable: failure.Issue == BrowseIssue.Busy)
            {
                Scope = failure.RootId is { } rootId ? Scope(failureKind, rootId) : null,
            };
        }

        T value = ((BrowseResult<T>.Found)result).Value;
        TResult payload = project(value);
        PipeReplyScope replyScope = scope(value);
        return BrowseSize.Fits(payload)
            ? new PipeReply.Result<TResult>(payload) { Scope = replyScope }
            : new PipeReply.Failure(IpcErrorCodes.SizeLimitExceeded) { Scope = replyScope };
    }

    private static PipeReplyScope Scope(PipeScopeKind kind, long rootId) => new(kind, [new(rootId)]);

    private static RootStatus ProjectStatus(IndexRootStatus status) => status switch
    {
        IndexRootStatus.Pending => RootStatus.Pending,
        IndexRootStatus.Scanning => RootStatus.Scanning,
        IndexRootStatus.Ready => RootStatus.Ready,
        IndexRootStatus.Paused => RootStatus.Paused,
        IndexRootStatus.Offline => RootStatus.Offline,
        IndexRootStatus.AccessDenied => RootStatus.AccessDenied,
        IndexRootStatus.Error => RootStatus.Error,
        _ => throw new InvalidOperationException("Unknown index root status."),
    };

    private static EntryType ProjectType(IndexEntryType type) => type switch
    {
        IndexEntryType.File => EntryType.File,
        IndexEntryType.Directory => EntryType.Directory,
        _ => throw new InvalidOperationException("Unknown browse entry type."),
    };

    private static DirectoryEntry ProjectEntry(BrowseEntry entry) => new()
    {
        FileId = entry.Id,
        Name = entry.Name,
        RelativePath = entry.Path,
        EntryType = ProjectType(entry.Type),
        SizeBytes = entry.Size,
    };

    private static ListDirectoryResult ProjectPage(long rootId, string path, IReadOnlyList<DirectoryEntry> entries,
        int? next, long revision, bool partial) => new()
        {
            RootId = rootId,
            RelativePath = path,
            Entries = entries,
            NextOffset = next,
            IndexRevision = revision,
            Partial = partial,
        };

    private static TreeEntry ProjectNode(BrowseNode node) => new()
    {
        FileId = node.Entry.Id,
        RelativePath = node.Entry.Path,
        EntryType = ProjectType(node.Entry.Type),
        Depth = node.Depth,
    };

    private static GetDirectoryTreeResult ProjectTree(long rootId, string path, IReadOnlyList<TreeEntry> entries,
        bool truncated) => new() { RootId = rootId, RelativePath = path, Entries = entries, Truncated = truncated };

    private static GetFileMetadataResult ProjectMetadata(BrowseEntry entry) => new()
    {
        FileId = entry.Id,
        RootId = entry.RootId,
        RelativePath = entry.Path,
        Name = entry.Name,
        Extension = entry.Extension,
        EntryType = ProjectType(entry.Type),
        SizeBytes = entry.Size,
        CreatedAt = entry.Created,
        ModifiedAt = entry.Modified,
        LastIndexedAt = entry.Indexed,
        Sha256 = null,
        Revision = entry.Revision,
        ExtractionStatus = entry.ExtractionStatus switch
        {
            FileEntryExtractionStatus.Pending => ExtractionState.Pending,
            FileEntryExtractionStatus.Extracted => ExtractionState.Extracted,
            FileEntryExtractionStatus.Unsupported => ExtractionState.Unsupported,
            FileEntryExtractionStatus.Failed => ExtractionState.Failed,
            _ => throw new InvalidOperationException("Unknown browse extraction status."),
        },
    };
}

internal static class BrowseSize
{
    private static readonly int CopyOverhead = Copies("{\"ok\":true,\"data\":"u8) + Copies("}"u8) + 2;

    internal static IBrowseSizeBudget Start<TResult, TEntry>(TResult empty, Func<BrowseNode, TEntry> project) =>
        new Budget<TEntry>(Start(empty), project);

    internal static CopyBudget Start<TResult>(TResult empty) => new(Size(empty));

    internal static bool Fits<T>(T result) => Size(result) <= IpcLimits.MaxMcpResultCopiesBytes;

    private static int Size<T>(T result) => CopyOverhead + Copies(IpcJson.SerializeResult(result));

    private static int Copies(ReadOnlySpan<byte> json) => json.Length + JsonEncodedText.Encode(json).EncodedUtf8Bytes.Length;

    private sealed class Budget<T>(CopyBudget budget, Func<BrowseNode, T> project) : IBrowseSizeBudget
    {
        public bool FitsEmpty => budget.FitsEmpty;
        public bool TryAdd(BrowseNode node) => budget.TryAdd(project(node));
    }

    internal sealed class CopyBudget(int emptySize)
    {
        private int _remaining = IpcLimits.MaxMcpResultCopiesBytes - emptySize;

        public bool FitsEmpty => emptySize <= IpcLimits.MaxMcpResultCopiesBytes;

        internal bool TryAdd<T>(T entry)
        {
            // Conservatively reserve a comma in both copies even for the first item.
            int charge = Copies(IpcJson.SerializeResult(entry)) + 2;
            if (charge > _remaining)
            {
                return false;
            }

            _remaining -= charge;
            return true;
        }
    }
}
