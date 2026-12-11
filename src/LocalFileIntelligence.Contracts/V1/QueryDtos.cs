using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public sealed class GetIndexStatusRequest;

public sealed class GetIndexStatusResult
{
    public required IndexState State { get; init; }
    public required long FilesIndexed { get; init; }
    public required long DirectoriesIndexed { get; init; }
    public required long PendingJobs { get; init; }
    public required long IndexRevision { get; init; }
    public string Processing => "local";
    public required AgentLocality AgentLocality { get; init; }
}

public sealed class AgentLocality
{
    public required DeclaredLocality Reported { get; init; }
    public string Assurance => "client_declared";
}

public sealed class ListIndexRootsRequest
{
    public bool IncludeDisabled { get; init; }
}

public sealed class ListIndexRootsResult
{
    public required IReadOnlyList<QueryRoot> Roots { get; init; }
}

public sealed class QueryRoot
{
    public required long RootId { get; init; }
    public required string DisplayName { get; init; }
    public required bool Enabled { get; init; }
    public required RootStatus Status { get; init; }
    public required bool ContentAllowed { get; init; }
}

public sealed class SearchFilesRequest
{
    public required string Query { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? RootIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Extensions { get; init; }
    public int Limit { get; init; } = 25;
    public int Offset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedIndexRevision { get; init; }
}

public sealed class SearchFilesResult
{
    public required IReadOnlyList<MetadataMatch> Entries { get; init; }
    public required int? NextOffset { get; init; }
    public required long IndexRevision { get; init; }
    public required bool Partial { get; init; }
    public bool Untrusted => true;
}

public sealed class MetadataMatch
{
    public required long FileId { get; init; }
    public required long RootId { get; init; }
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public required EntryType EntryType { get; init; }
    public required long SizeBytes { get; init; }
    public required DateTimeOffset ModifiedAt { get; init; }
    public required long Revision { get; init; }
}

public sealed class SearchContentRequest
{
    public required string Query { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? RootIds { get; init; }
    public int Limit { get; init; } = 25;
    public int Offset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedIndexRevision { get; init; }
}

public sealed class SearchContentResult
{
    public required IReadOnlyList<ContentMatch> Matches { get; init; }
    public required int? NextOffset { get; init; }
    public required long IndexRevision { get; init; }
    public required bool Partial { get; init; }
    public bool Untrusted => true;
}

public sealed class ContentMatch
{
    public required long FileId { get; init; }
    public required long RootId { get; init; }
    public required string RelativePath { get; init; }
    public required long Revision { get; init; }
    public required string Excerpt { get; init; }
    public required double Rank { get; init; }
}

public sealed class ListDirectoryRequest
{
    public required long RootId { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public EntryTypeFilter EntryType { get; init; } = EntryTypeFilter.All;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Extensions { get; init; }
    public int Limit { get; init; } = 25;
    public int Offset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedIndexRevision { get; init; }
}

public sealed class ListDirectoryResult
{
    public required long RootId { get; init; }
    public required string RelativePath { get; init; }
    public required IReadOnlyList<DirectoryEntry> Entries { get; init; }
    public required int? NextOffset { get; init; }
    public required long IndexRevision { get; init; }
    public required bool Partial { get; init; }
    public bool Untrusted => true;
}

public sealed class DirectoryEntry
{
    public required long FileId { get; init; }
    public required string Name { get; init; }
    public required string RelativePath { get; init; }
    public required EntryType EntryType { get; init; }
    public required long SizeBytes { get; init; }
}

public sealed class GetFileMetadataRequest
{
    public required long FileId { get; init; }
}

public sealed class GetFileMetadataResult
{
    public required long FileId { get; init; }
    public required long RootId { get; init; }
    public required string RelativePath { get; init; }
    public required string Name { get; init; }
    public required string Extension { get; init; }
    public required EntryType EntryType { get; init; }
    public required long SizeBytes { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ModifiedAt { get; init; }
    public required DateTimeOffset? LastIndexedAt { get; init; }
    public required string? Sha256 { get; init; }
    public required ExtractionState ExtractionStatus { get; init; }
    public required long Revision { get; init; }
    public bool Untrusted => true;
}

public sealed class ReadFileRequest
{
    public required long FileId { get; init; }
    public int MaxBytes { get; init; } = 65_536;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedRevision { get; init; }
}

public sealed class ReadFileResult
{
    public required long FileId { get; init; }
    public required long Revision { get; init; }
    public required string Text { get; init; }
    public required TextEncoding Encoding { get; init; }
    public required int BytesRead { get; init; }
    public bool Untrusted => true;
}

public sealed class GetDirectoryTreeRequest
{
    public required long RootId { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public int Depth { get; init; } = 3;
    public int EntryLimit { get; init; } = 200;
}

public sealed class GetDirectoryTreeResult
{
    public required long RootId { get; init; }
    public required string RelativePath { get; init; }
    public required IReadOnlyList<TreeEntry> Entries { get; init; }
    public required bool Truncated { get; init; }
    public bool Untrusted => true;
}

public sealed class TreeEntry
{
    public required long FileId { get; init; }
    public required string RelativePath { get; init; }
    public required EntryType EntryType { get; init; }
    public required int Depth { get; init; }
}

public sealed class FindDuplicatesRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? RootIds { get; init; }
    public long MinimumSize { get; init; } = 1;
    public int Limit { get; init; } = 20;
}

public sealed class FindDuplicatesResult
{
    public required IReadOnlyList<DuplicateGroup> Groups { get; init; }
    public required bool Truncated { get; init; }
    public bool Untrusted => true;
}

public sealed class DuplicateGroup
{
    public required string Sha256 { get; init; }
    public required long SizeBytes { get; init; }
    public required IReadOnlyList<DuplicateMember> Files { get; init; }
    public required long TotalFiles { get; init; }
    public required bool Truncated { get; init; }
}

public sealed class DuplicateMember
{
    public required long FileId { get; init; }
    public required long RootId { get; init; }
    public required string RelativePath { get; init; }
    public required bool? SameFileIdentity { get; init; }
}

public sealed class GetRecentActivityRequest;

public sealed class GetRecentActivityResult
{
    public required IReadOnlyList<ActivityEvent> Events { get; init; }
}

public sealed class ActivityEvent
{
    public required DateTimeOffset OccurredAt { get; init; }
    public required string Operation { get; init; }
    public required ActivityOutcome Outcome { get; init; }
    public required string? ErrorCode { get; init; }
    public required Guid CorrelationId { get; init; }
}

public enum IndexState
{
    [JsonStringEnumMemberName("idle")] Idle,
    [JsonStringEnumMemberName("indexing")] Indexing,
    [JsonStringEnumMemberName("paused")] Paused,
    [JsonStringEnumMemberName("degraded")] Degraded,
}

public enum RootStatus
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("scanning")] Scanning,
    [JsonStringEnumMemberName("ready")] Ready,
    [JsonStringEnumMemberName("paused")] Paused,
    [JsonStringEnumMemberName("offline")] Offline,
    [JsonStringEnumMemberName("access_denied")] AccessDenied,
    [JsonStringEnumMemberName("error")] Error,
}

public enum EntryType
{
    [JsonStringEnumMemberName("file")] File,
    [JsonStringEnumMemberName("directory")] Directory,
}

public enum EntryTypeFilter
{
    [JsonStringEnumMemberName("all")] All,
    [JsonStringEnumMemberName("file")] File,
    [JsonStringEnumMemberName("directory")] Directory,
}

public enum ExtractionState
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("extracted")] Extracted,
    [JsonStringEnumMemberName("unsupported")] Unsupported,
    [JsonStringEnumMemberName("failed")] Failed,
}

public enum TextEncoding
{
    [JsonStringEnumMemberName("utf-8")] Utf8,
    [JsonStringEnumMemberName("utf-16le")] Utf16Le,
    [JsonStringEnumMemberName("utf-16be")] Utf16Be,
}

public enum ActivityOutcome
{
    [JsonStringEnumMemberName("allowed")] Allowed,
    [JsonStringEnumMemberName("denied")] Denied,
    [JsonStringEnumMemberName("failed")] Failed,
}
