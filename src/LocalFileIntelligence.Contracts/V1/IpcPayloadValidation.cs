using System.Buffers;
using System.Text;
using System.Text.Json;

namespace LocalFileIntelligence.Contracts.V1;

internal static class IpcPayloadValidation
{
    private const int MaxPathLength = 32_767;
    private const int MaxRoots = 32;

    internal static bool IsRequest(object? value) => value switch
    {
        OpenSessionRequest request => IsProfile(request.ProfileId) && IsCapability(request.Capability),
        GetIndexStatusRequest or ListIndexRootsRequest or GetRecentActivityRequest or GetDashboardStatusRequest => true,
        GetOwnerActivityRequest request => Enum.IsDefined(request.View) && Enum.IsDefined(request.Filter)
            && request.BeforeId >= 0 && request.Limit is >= 1 and <= IpcLimits.MaxOwnerActivityRows,
        GetLocalSettingsRequest => true,
        SearchFilesRequest request => Query(request.Query) && RootIds(request.RootIds) && Extensions(request.Extensions)
            && Page(request.Limit, request.Offset, request.ExpectedIndexRevision),
        SearchContentRequest request => Query(request.Query) && RootIds(request.RootIds)
            && Page(request.Limit, request.Offset, request.ExpectedIndexRevision),
        ListDirectoryRequest request => request.RootId > 0 && Text(request.RelativePath, 0, MaxPathLength)
            && Enum.IsDefined(request.EntryType) && Extensions(request.Extensions)
            && Page(request.Limit, request.Offset, request.ExpectedIndexRevision),
        GetFileMetadataRequest request => request.FileId > 0,
        ReadFileRequest request => request.FileId > 0 && request.MaxBytes is >= 1 and <= 65_536
            && request.ExpectedRevision is null or >= 1,
        GetDirectoryTreeRequest request => request.RootId > 0 && Text(request.RelativePath, 0, MaxPathLength)
            && request.Depth is >= 1 and <= 8 && request.EntryLimit is >= 1 and <= 1000,
        FindDuplicatesRequest request => RootIds(request.RootIds) && request.MinimumSize >= 0
            && request.Limit is >= 1 and <= 100,
        ListManagedRootsRequest request => request.AfterRootId >= 0 && request.Limit is >= 1 and <= MaxRoots,
        EnrollRootRequest request => Text(request.SelectedPath, 1, MaxPathLength),
        SetRootEnabledRequest request => request.RootId > 0,
        SetRootPausedRequest request => request.RootId > 0,
        RootIdRequest request => request.RootId > 0,
        UpdateLocalSettingsRequest request => request is
        { ResetMalformed: true, ExpectedRevision: null, IntervalMinutes: null } or
        { ResetMalformed: null, ExpectedRevision: not null, IntervalMinutes: >= 30 and <= 120 },
        ReplaceRootExclusionsRequest request => request.RootId > 0 && request.ExpectedPolicyRevision > 0
            && List(request.Rules, 256, static rule => rule.RelativePath is not null),
        _ => false,
    };

    internal static bool IsResult(object? value, bool writing) => value switch
    {
        OpenSessionResult result => result.SessionId != Guid.Empty && Enum.IsDefined(result.Locality),
        OpenControlSessionResult result => result.SessionId != Guid.Empty,
        GetIndexStatusResult result => Enum.IsDefined(result.State) && result.FilesIndexed >= 0
            && result.DirectoriesIndexed >= 0 && result.PendingJobs >= 0 && result.IndexRevision >= 0
            && result.AgentLocality is { } locality && Enum.IsDefined(locality.Reported),
        ListIndexRootsResult result => List(result.Roots, MaxRoots, static root => root.RootId > 0
            && Text(root.DisplayName, 1, 256) && Enum.IsDefined(root.Status)),
        SearchFilesResult result => ResultPage(result.NextOffset, result.IndexRevision)
            && List(result.Entries, 100, static entry => Entry(entry.FileId, entry.RelativePath, entry.EntryType, entry.SizeBytes)
                && entry.RootId > 0 && Text(entry.Name, 1, 255) && entry.Revision > 0),
        SearchContentResult result => ResultPage(result.NextOffset, result.IndexRevision)
            && List(result.Matches, 100, static match => match.FileId > 0 && match.RootId > 0
                && Path(match.RelativePath) && match.Revision > 0 && Text(match.Excerpt, 0, 512) && double.IsFinite(match.Rank)),
        ListDirectoryResult result => result.RootId > 0 && Text(result.RelativePath, 0, MaxPathLength)
            && ResultPage(result.NextOffset, result.IndexRevision)
            && List(result.Entries, 100, static entry => Entry(entry.FileId, entry.RelativePath, entry.EntryType, entry.SizeBytes)
                && Text(entry.Name, 1, 255)),
        GetFileMetadataResult result => Entry(result.FileId, result.RelativePath, result.EntryType, result.SizeBytes)
            && result.RootId > 0 && Text(result.Name, 1, 255) && Text(result.Extension, 0, 256)
            && (result.Sha256 is null || Digest(result.Sha256)) && Enum.IsDefined(result.ExtractionStatus) && result.Revision > 0,
        ReadFileResult result => result.FileId > 0 && result.Revision > 0 && Text(result.Text, 0, 65_536)
            && Enum.IsDefined(result.Encoding) && result.BytesRead is >= 0 and <= 65_536,
        GetDirectoryTreeResult result => result.RootId > 0 && Text(result.RelativePath, 0, MaxPathLength)
            && List(result.Entries, 1000, static entry => entry.FileId > 0 && Path(entry.RelativePath)
                && Enum.IsDefined(entry.EntryType) && entry.Depth is >= 1 and <= 8),
        FindDuplicatesResult result => List(result.Groups, 100, static group => Digest(group.Sha256) && group.SizeBytes >= 0
            && List(group.Files, 100, static member => member.FileId > 0 && member.RootId > 0 && Path(member.RelativePath))
            && group.Files.Count >= 2 && group.TotalFiles >= group.Files.Count
            && group.Truncated == (group.TotalFiles > group.Files.Count)),
        GetRecentActivityResult result => List(result.Events, 100, item => Activity(item, writing)),
        GetDashboardStatusResult result => Dashboard(result),
        GetOwnerActivityResult result => OwnerActivity(result),
        ListManagedRootsResult result => List(result.Roots, MaxRoots, Managed)
            && OrderedRootIds(result.Roots, result.NextAfterRootId),
        ManagedRoot result => Managed(result),
        RemoveRootResult result => result.RootId > 0,
        ReindexRootResult result => result.RootId > 0 && Enum.IsDefined(result.Disposition),
        LocalSettingsSnapshot result => result.IntervalMinutes is >= 30 and <= 120
            && (result.Revision != Guid.Empty || result.IntervalMinutes == 30),
        RootExclusionsSnapshot result => Exclusions(result),
        ReplaceRootExclusionsResult result => result.Snapshot is { } snapshot && Exclusions(snapshot)
            && Enum.IsDefined(result.Reconciliation),
        _ => false,
    };

    private static bool Exclusions(RootExclusionsSnapshot snapshot) => snapshot.RootId > 0 && snapshot.PolicyRevision > 0
        && List(snapshot.Rules, 256, static rule => Text(rule.RelativePath, 1, MaxPathLength))
        && snapshot.Rules.Sum(static rule => rule.RelativePath.Length) <= 32_768;

    internal static bool HasResultMarkers(object result, JsonElement json) => result switch
    {
        GetIndexStatusResult status => json.TryGetProperty("processing", out JsonElement processing)
            && processing.ValueKind == JsonValueKind.String && processing.ValueEquals(status.Processing)
            && json.GetProperty("agentLocality").TryGetProperty("assurance", out JsonElement assurance)
            && assurance.ValueKind == JsonValueKind.String && assurance.ValueEquals(status.AgentLocality.Assurance),
        SearchFilesResult or SearchContentResult or ListDirectoryResult or GetFileMetadataResult
            or ReadFileResult or GetDirectoryTreeResult or FindDuplicatesResult =>
            json.TryGetProperty("untrusted", out JsonElement untrusted) && untrusted.ValueKind == JsonValueKind.True,
        _ => true,
    };

    internal static bool IsErrorCode(string? code) => code is { Length: >= 1 and <= 64 }
        && code.All(static c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_');

    internal static bool Text(string? value, int min, int max)
    {
        if (value is null || value.Length < min || value.Length > 2 * max)
        {
            return false;
        }

        int scalars = 0;
        ReadOnlySpan<char> remaining = value;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done || ++scalars > max)
            {
                return false;
            }

            remaining = remaining[consumed..];
        }

        return scalars >= min;
    }

    private static bool IsProfile(string? profile) => profile is { Length: >= 1 and <= 64 }
        && profile.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool IsCapability(string? capability) => capability is { Length: 43 }
        && capability.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
        && "AEIMQUYcgkosw048".Contains(capability[^1], StringComparison.Ordinal);

    private static bool RootIds(IReadOnlyList<long>? ids) => ids is null
        || (ids.Count is >= 1 and <= MaxRoots && ids.All(static id => id > 0) && ids.Distinct().Count() == ids.Count);

    private static bool Extensions(IReadOnlyList<string>? extensions) => extensions is null
        || (extensions.Count is >= 1 and <= 32 && extensions.All(IsExtension)
            && extensions.Distinct(StringComparer.Ordinal).Count() == extensions.Count);

    private static bool IsExtension(string? value)
    {
        if (value is not { Length: >= 2 and <= 17 } || value[0] != '.')
        {
            return false;
        }

        foreach (char character in value.AsSpan(1))
        {
            if (!char.IsAsciiLetterOrDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Query(string? query) => !string.IsNullOrWhiteSpace(query) && Text(query, 1, 1024);
    private static bool Path(string? path) => Text(path, 1, MaxPathLength);
    private static bool Page(int limit, int offset, long? revision) =>
        limit is >= 1 and <= 100 && offset is >= 0 and <= 10_000 && revision is null or >= 0;
    private static bool ResultPage(int? nextOffset, long revision) =>
        nextOffset is null or (>= 1 and <= 10_000) && revision >= 0;
    private static bool List<T>(IReadOnlyList<T>? list, int max, Func<T, bool> valid) where T : class =>
        list is not null && list.Count <= max && list.All(item => item is not null && valid(item));
    private static bool Entry(long fileId, string path, EntryType entryType, long size) =>
        fileId > 0 && Path(path) && Enum.IsDefined(entryType) && size >= 0;
    private static bool Digest(string? value) =>
        value is { Length: 64 } && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Activity(ActivityEvent item, bool writing) =>
        ActivityOperation(item.Operation, writing) && Enum.IsDefined(item.Outcome) && item.CorrelationId != Guid.Empty
        && (item.ErrorCode is null || (IsErrorCode(item.ErrorCode) && !IpcErrorCodes.IsControlOnly(item.ErrorCode)
            && (!writing || IpcErrorCodes.KnownMessage(item.ErrorCode) is not null)));

    private static bool ActivityOperation(string? operation, bool writing)
    {
        if (operation is not { Length: >= 1 and <= 64 } || !char.IsAsciiLetterLower(operation[0])
            || !operation.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))
        {
            return false;
        }

        return IpcOperation.Find(operation) is { } definition
            ? definition.Endpoint == IpcEndpoint.Query && operation != QueryOperations.OpenSession
            : !writing;
    }

    private static bool Managed(ManagedRoot root) =>
        root.RootId > 0 && Path(root.CanonicalPath) && Text(root.DisplayName, 1, 256)
        && Enum.IsDefined(root.Status) && root.PolicyRevision > 0 && root.IndexRevision >= 0;

    private static bool Dashboard(GetDashboardStatusResult result)
    {
        bool ready = result.Phase is DashboardServicePhase.Indexing or DashboardServicePhase.Idle;
        if (result.Snapshot is not { } snapshot)
        {
            return result.SnapshotUnavailable switch
            {
                DashboardSnapshotIssue.NotReady => result.Phase is
                    DashboardServicePhase.Starting or DashboardServicePhase.Migrating or DashboardServicePhase.Recovering,
                DashboardSnapshotIssue.Stopping => result.Phase == DashboardServicePhase.Stopping,
                DashboardSnapshotIssue.Busy or DashboardSnapshotIssue.Deadline or DashboardSnapshotIssue.Unreadable => ready,
                _ => false,
            };
        }

        if (!ready || result.SnapshotUnavailable is not null || !Enum.IsDefined(snapshot.Health)
            || snapshot.Totals is not { Inventory: { Files: >= 0, Directories: >= 0 } inventory } totals
            || !DashboardJobs(totals.Jobs) || !List(snapshot.Roots, MaxRoots, DashboardRoot)
            || totals.RegisteredRoots != snapshot.Roots.Count)
        {
            return false;
        }

        long files = inventory.Files, directories = inventory.Directories;
        long queued = totals.Jobs.Queued, running = totals.Jobs.Running, expired = totals.Jobs.ExpiredRunning;
        long lastId = 0;
        int counted = 0, enabled = 0;
        foreach (DashboardRootSummary root in snapshot.Roots)
        {
            if (root.RootId <= lastId || !Subtract(ref queued, root.Jobs.Queued)
                || !Subtract(ref running, root.Jobs.Running) || !Subtract(ref expired, root.Jobs.ExpiredRunning))
            {
                return false;
            }

            lastId = root.RootId;
            enabled += root.Enabled ? 1 : 0;
            if (root.Inventory is { } countedInventory)
            {
                if (!Subtract(ref files, countedInventory.Files) || !Subtract(ref directories, countedInventory.Directories))
                {
                    return false;
                }

                counted++;
            }
        }

        return totals.EnabledRoots == enabled && totals.CountedRoots == counted
            && files == 0 && directories == 0 && queued == 0 && running == 0 && expired == 0;
    }

    private static bool DashboardRoot(DashboardRootSummary root) =>
        Enum.IsDefined(root.Status) && Enum.IsDefined(root.Health) && DashboardJobs(root.Jobs)
        && (root.InventoryOmission is { } omission
            ? root.Inventory is null && Enum.IsDefined(omission)
                && root.Enabled == (omission != DashboardInventoryOmission.Disabled)
            : root.Enabled && root.Inventory is { Files: >= 0, Directories: >= 0 })
        && (root.LatestScan is not { } scan || (scan is { Generation: > 0, FilesDiscovered: >= 0, FilesProcessed: >= 0, FilesFailed: >= 0 }
            && Enum.IsDefined(scan.Status) && Enum.IsDefined(scan.Coverage)
            && (scan.Status == DashboardScanStatus.Running
                ? scan.RunningState is { } state && Enum.IsDefined(state)
                : scan.RunningState is null)));

    private static bool DashboardJobs(DashboardJobCounts? jobs) =>
        jobs is { Queued: >= 0, Running: >= 0, ExpiredRunning: >= 0 } && jobs.ExpiredRunning <= jobs.Running;

    private static bool Subtract(ref long remaining, long value)
    {
        if (value > remaining)
        {
            return false;
        }

        remaining -= value;
        return true;
    }

    private static bool OrderedRootIds(IReadOnlyList<ManagedRoot> roots, long? nextId)
    {
        long last = 0;
        foreach (ManagedRoot root in roots)
        {
            if (root.RootId <= last)
            {
                return false;
            }

            last = root.RootId;
        }

        return nextId is null || (last > 0 && last == nextId);
    }

    internal static bool MatchesOwnerActivityRequest(GetOwnerActivityRequest request, GetOwnerActivityResult result)
    {
        if (result.View != request.View || result.Filter != request.Filter)
        {
            return false;
        }

        if (result.Page is not { } page)
        {
            return true;
        }

        (int count, long? first, long? last) = page.Scans is { } scans
            ? (scans.Count, scans.FirstOrDefault()?.Id, scans.LastOrDefault()?.Id)
            : page.Jobs is { } jobs ? (jobs.Count, jobs.FirstOrDefault()?.Id, jobs.LastOrDefault()?.Id) : (0, null, null);
        return count <= request.Limit && (request.BeforeId == 0 || (first < request.BeforeId || first is null)
            && (page.NextBeforeId < request.BeforeId || page.NextBeforeId is null))
            && (page.NextBeforeId is not { } next || (count == request.Limit ? next == last
                : request.Filter == OwnerActivityFilter.RecordedFailures));
    }

    private static bool OwnerActivity(GetOwnerActivityResult result)
    {
        if (!Enum.IsDefined(result.View) || !Enum.IsDefined(result.Filter))
        {
            return false;
        }

        if (result.Page is not { } page)
        {
            return result.Unavailable is { } issue && Enum.IsDefined(issue);
        }

        if (result.Unavailable is not null)
        {
            return false;
        }

        bool failures = result.Filter == OwnerActivityFilter.RecordedFailures;
        return result.View == OwnerActivityView.Scans
            ? page.Jobs is null && page.Scans is { } scans
                && List(scans, IpcLimits.MaxOwnerActivityRows, scan => OwnerScan(scan, page.EvaluatedAt, failures))
                && DescendingActivityIds(scans.Select(static scan => scan.Id), page.NextBeforeId, failures)
            : page.Scans is null && page.Jobs is { } jobs
                && List(jobs, IpcLimits.MaxOwnerActivityRows, job => OwnerJob(job, page.EvaluatedAt, failures))
                && DescendingActivityIds(jobs.Select(static job => job.Id), page.NextBeforeId, failures);
    }

    private static bool OwnerScan(OwnerScanActivity scan, DateTimeOffset now, bool failures) =>
        scan.RootId > 0 && Enum.IsDefined(scan.Kind) && Enum.IsDefined(scan.Status) && Enum.IsDefined(scan.Reason)
        && (!failures || scan.Status is OwnerScanStatus.Incomplete or OwnerScanStatus.Failed)
        && (scan.Status == OwnerScanStatus.Running) == (scan.CompletedAt is null)
        && (scan.CompletedAt is null || scan.CompletedAt >= scan.StartedAt)
        && scan.ClockSkew == (scan.Status == OwnerScanStatus.Running && scan.StartedAt > now)
        && scan.CorrelationId != Guid.Empty
        && (!scan.VerifiedEnd || scan.Status == OwnerScanStatus.Completed && scan.CorrelationId is not null)
        && scan.FilesDiscovered >= 0 && scan.FilesProcessed >= 0 && scan.FilesFailed >= 0;

    private static bool OwnerJob(OwnerJobActivity job, DateTimeOffset now, bool failures)
    {
        if (job.RootId <= 0 || job.Attempts < 0 || !Enum.IsDefined(job.Kind) || !Enum.IsDefined(job.State)
            || !Enum.IsDefined(job.Reason) || failures && job.State != OwnerJobState.Failed)
        {
            return false;
        }

        if (job.State is OwnerJobState.RetryWaiting or OwnerJobState.RetryDue)
        {
            return job.Attempts > 0 && job.CompletedAt is null && job.NextRetryAt is { } retry
                && (retry > now) == (job.State == OwnerJobState.RetryWaiting);
        }

        return job.NextRetryAt is null && (job.State switch
        {
            OwnerJobState.Queued => job.CompletedAt is null && job.Attempts == 0,
            OwnerJobState.Reserved or OwnerJobState.RunningLease or OwnerJobState.ExpiredLease => job.CompletedAt is null,
            _ => true,
        });
    }

    private static bool DescendingActivityIds(IEnumerable<long> ids, long? next, bool filtered)
    {
        long? last = null;
        foreach (long id in ids)
        {
            if (id <= 0 || id >= last)
            {
                return false;
            }

            last = id;
        }

        return next is null || next > 0 && (filtered ? last is null || next <= last : next == last);
    }
}
