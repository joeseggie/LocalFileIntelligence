using System.Collections.Frozen;
using System.Text.Json;

namespace LocalFileIntelligence.Contracts.V1;

public enum IpcEndpoint { Query, Control }

public static class QueryOperations
{
    public const string OpenSession = "open_session";
    public const string GetIndexStatus = "get_index_status";
    public const string ListIndexRoots = "list_index_roots";
    public const string SearchFiles = "search_files";
    public const string SearchContent = "search_content";
    public const string ListDirectory = "list_directory";
    public const string GetFileMetadata = "get_file_metadata";
    public const string ReadFile = "read_file";
    public const string GetDirectoryTree = "get_directory_tree";
    public const string FindDuplicates = "find_duplicates";
    public const string GetRecentActivity = "get_recent_activity";
}

public static class ControlOperations
{
    public const string OpenSession = "open_control_session";
    public const string GetDashboardStatus = "get_dashboard_status";
    public const string GetOwnerActivity = "get_owner_activity";
    public const string ListManagedRoots = "list_managed_roots";
    public const string EnrollRoot = "enroll_root";
    public const string SetRootEnabled = "set_root_enabled";
    public const string SetRootPaused = "set_root_paused";
    public const string RemoveRoot = "remove_root";
    public const string ReindexRoot = "reindex_root";
    public const string GetLocalSettings = "get_local_settings";
    public const string UpdateLocalSettings = "update_local_settings";
    public const string GetRootExclusions = "get_root_exclusions";
    public const string ReplaceRootExclusions = "replace_root_exclusions";

    internal const int SettingsMinimumMinor = 2;
}

internal sealed record IpcOperation(
    IpcEndpoint Endpoint,
    Type RequestType,
    Type ResultType,
    int MinimumMinor,
    bool IsReadOnly,
    Func<IpcProtocolVersion, Guid, string, JsonElement, IpcRequest> Bind)
{
    private static readonly FrozenDictionary<string, IpcOperation> Operations =
        new Dictionary<string, IpcOperation>(StringComparer.Ordinal)
        {
            [QueryOperations.OpenSession] = Define<OpenSessionRequest, OpenSessionResult>(),
            [QueryOperations.GetIndexStatus] = Define<GetIndexStatusRequest, GetIndexStatusResult>(),
            [QueryOperations.ListIndexRoots] = Define<ListIndexRootsRequest, ListIndexRootsResult>(),
            [QueryOperations.SearchFiles] = Define<SearchFilesRequest, SearchFilesResult>(),
            [QueryOperations.SearchContent] = Define<SearchContentRequest, SearchContentResult>(),
            [QueryOperations.ListDirectory] = Define<ListDirectoryRequest, ListDirectoryResult>(),
            [QueryOperations.GetFileMetadata] = Define<GetFileMetadataRequest, GetFileMetadataResult>(),
            [QueryOperations.ReadFile] = Define<ReadFileRequest, ReadFileResult>(),
            [QueryOperations.GetDirectoryTree] = Define<GetDirectoryTreeRequest, GetDirectoryTreeResult>(),
            [QueryOperations.FindDuplicates] = Define<FindDuplicatesRequest, FindDuplicatesResult>(),
            [QueryOperations.GetRecentActivity] = Define<GetRecentActivityRequest, GetRecentActivityResult>(),
            [ControlOperations.OpenSession] = Define<OpenSessionRequest, OpenControlSessionResult>(IpcEndpoint.Control),
            [ControlOperations.GetDashboardStatus] = Define<GetDashboardStatusRequest, GetDashboardStatusResult>(
                IpcEndpoint.Control, minimumMinor: 1, isReadOnly: true),
            [ControlOperations.GetOwnerActivity] = Define<GetOwnerActivityRequest, GetOwnerActivityResult>(
                IpcEndpoint.Control, minimumMinor: 2, isReadOnly: true),
            [ControlOperations.ListManagedRoots] = Define<ListManagedRootsRequest, ListManagedRootsResult>(IpcEndpoint.Control, isReadOnly: true),
            [ControlOperations.EnrollRoot] = Define<EnrollRootRequest, ManagedRoot>(IpcEndpoint.Control),
            [ControlOperations.SetRootEnabled] = Define<SetRootEnabledRequest, ManagedRoot>(IpcEndpoint.Control),
            [ControlOperations.SetRootPaused] = Define<SetRootPausedRequest, ManagedRoot>(IpcEndpoint.Control),
            [ControlOperations.RemoveRoot] = Define<RootIdRequest, RemoveRootResult>(IpcEndpoint.Control),
            [ControlOperations.ReindexRoot] = Define<RootIdRequest, ReindexRootResult>(IpcEndpoint.Control),
            [ControlOperations.GetLocalSettings] = Define<GetLocalSettingsRequest, LocalSettingsSnapshot>(
                IpcEndpoint.Control, ControlOperations.SettingsMinimumMinor, isReadOnly: true),
            [ControlOperations.UpdateLocalSettings] = Define<UpdateLocalSettingsRequest, LocalSettingsSnapshot>(
                IpcEndpoint.Control, ControlOperations.SettingsMinimumMinor),
            [ControlOperations.GetRootExclusions] = Define<RootIdRequest, RootExclusionsSnapshot>(
                IpcEndpoint.Control, ControlOperations.SettingsMinimumMinor, isReadOnly: true),
            [ControlOperations.ReplaceRootExclusions] = Define<ReplaceRootExclusionsRequest, ReplaceRootExclusionsResult>(
                IpcEndpoint.Control, ControlOperations.SettingsMinimumMinor),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static IpcOperation? Find(string? operation) =>
        operation is not null ? Operations.GetValueOrDefault(operation) : null;

    private static IpcOperation Define<TRequest, TResult>(
        IpcEndpoint endpoint = IpcEndpoint.Query, int minimumMinor = 0, bool isReadOnly = false)
        where TRequest : class where TResult : class =>
        new(endpoint, typeof(TRequest), typeof(TResult), minimumMinor, isReadOnly, static (version, id, operation, payload) =>
            new IpcRequest<TRequest>(version, id, operation, IpcJson.BindRequest<TRequest>(payload)));
}
