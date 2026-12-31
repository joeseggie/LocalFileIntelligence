using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Explorer;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

internal delegate BrowseProbeResult BrowseNativeProbe(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain,
    CancellationToken token);

[SupportedOSPlatform("windows")]
internal sealed class WindowsBrowsePathVerifier(
    BrowseNativeProbe probe, CancellationToken stopping, Action observeAbandonedFault) : IBrowsePathVerifier
{
    private readonly SemaphoreSlim _slots = new(2, 2);

    public Task<BrowseProbeResult> VerifyAsync(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain,
        CancellationToken token) => RunAsync(probe, root, chain, token);

    internal IBrowsePathVerifier ForContent(BrowseNativeProbe content) => new ContentVerifier(this, content);

    private async Task<BrowseProbeResult> RunAsync(BrowseNativeProbe native, IndexRoot root, IReadOnlyList<BrowsePathComponent> chain,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        stopping.ThrowIfCancellationRequested();
        if (!_slots.Wait(0, token))
        {
            return new(BrowseProbeState.Busy);
        }

        var input = chain.ToArray();
        // The probe owns its permit even if the request leaves while a native call is still blocked.
        Task<BrowseProbeResult> pending = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return native(root, input, token);
            }
            finally
            {
                _slots.Release();
            }
        });

        try
        {
            return await pending.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = pending.ContinueWith(fault =>
            {
                if (fault.Exception is { } failure && !stopping.IsCancellationRequested
                    && failure.InnerExceptions.Any(static error => error is not OperationCanceledException))
                {
                    observeAbandonedFault();
                }
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    internal static BrowseProbeResult Verify(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, CancellationToken token) =>
        Verify(root, chain, checkContent: false, token);

    internal static BrowseProbeResult VerifyContent(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, CancellationToken token) =>
        Verify(root, chain, checkContent: true, token);

    private static BrowseProbeResult Verify(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, bool checkContent,
        CancellationToken token)
    {
        int verified = 0;
        bool rootVerified = false;
        List<SafeFileHandle> handles = [];
        try
        {
            var rootHandle = WindowsRootDirectoryVerifier.OpenForScan(root, out ulong volume, token);
            handles.Add(rootHandle);
            token.ThrowIfCancellationRequested();
            if (RootDirectoryHandles.GetStandardInfo(rootHandle).DeletePending != 0)
            {
                return new(BrowseProbeState.RootUnavailable);
            }

            rootVerified = true;
            string parentKey = string.Empty;
            while (verified < chain.Count)
            {
                token.ThrowIfCancellationRequested();
                BrowsePathComponent entry = chain[verified];
                bool directory = entry.Type == IndexEntryType.Directory;
                if (entry.RootId != root.Id || entry.ParentKey != parentKey || entry.Name.AsSpan().ContainsAny('\\', '/')
                    || !IndexEntryPath.TryNormalizeKey(entry.Name, out string? nameKey)
                    || (!directory && verified + 1 < chain.Count)
                    || (entry.Identity is null && (!entry.TraversalOnly || !directory)))
                {
                    return new(BrowseProbeState.EntryUnavailable, verified);
                }

                SafeFileHandle parent = handles[^1];
                if (WindowsNamedPath.FindUnique(WindowsDirectoryCursor.QueryNamedPage, parent, entry.Name, nameKey, token,
                        out WindowsDirectoryRecord found) != NamedMatch.Unique
                    || entry.Entry is not null && !string.Equals(found.Name, entry.Name, StringComparison.Ordinal)
                    || WindowsNamedPath.IsUnsafe(found.Attributes, found.ReparseTag)
                    || found.Attributes.HasFlag(FileAttributes.Directory) != directory
                    || entry.Identity is not null
                        && entry.Identity != FormattableString.Invariant($"{volume:x16}:{RootDirectoryHandles.FormatFileId(found.Id)}"))
                {
                    return new(BrowseProbeState.EntryUnavailable, verified);
                }

                token.ThrowIfCancellationRequested();
                if (directory)
                {
                    SafeFileHandle child = WindowsNamedPath.OpenChild(parent, found.Name);
                    handles.Add(child);
                    if (WindowsNamedPath.CheckDirectory(child, found, volume, token) is not null)
                    {
                        return new(BrowseProbeState.EntryUnavailable, verified);
                    }
                }
                else
                {
                    using SafeFileHandle file = checkContent
                        ? RootDirectoryHandles.OpenFileForContentProbe(parent, found.Name)
                        : RootDirectoryHandles.OpenFileForMetadata(parent, found.Name);
                    if (checkContent ? !VerifyContentFile(file, volume, found.Id, entry.Entry, token)
                        : !VerifyFile(file, volume, found.Id, token))
                    {
                        return new(BrowseProbeState.EntryUnavailable, verified);
                    }
                }

                parentKey = entry.Key;
                verified++;
            }

            return new(BrowseProbeState.Verified, verified);
        }
        catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return new(rootVerified ? BrowseProbeState.EntryUnavailable : BrowseProbeState.RootUnavailable, verified);
        }
        finally
        {
            for (int i = handles.Count - 1; i >= 0; i--)
            {
                handles[i].Dispose();
            }
        }
    }

    private static bool VerifyFile(SafeFileHandle file, ulong volume, Guid expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileAttributes attributes = RootDirectoryHandles.GetAttributes(file);
        if (WindowsNamedPath.IsUnsafe(attributes) || attributes.HasFlag(FileAttributes.Directory))
        {
            return false;
        }

        token.ThrowIfCancellationRequested();
        var identity = RootDirectoryHandles.GetIdentity(file);
        token.ThrowIfCancellationRequested();
        var standard = RootDirectoryHandles.GetStandardInfo(file);
        return identity.VolumeSerial == volume && identity.Id == expected && standard.Directory == 0 && standard.DeletePending == 0;
    }

    private static bool VerifyContentFile(SafeFileHandle file, ulong volume, Guid expected, BrowseEntry? entry,
        CancellationToken token)
    {
        if (entry?.NtfsChangeTimeTicks is not { } expectedChange)
        {
            return false;
        }

        FileSnapshot live = FileSnapshot.Read(file, RootDirectoryHandles.GetBasicInfo, RootDirectoryHandles.GetStandardInfo, token);
        return live.Identity.VolumeSerial == volume && live.Identity.Id == expected && live.Length == entry.Size
            && !live.IsDirectory && !live.DeletePending && !WindowsNamedPath.IsUnsafe(live.Attributes)
            && !live.Attributes.HasFlag(FileAttributes.Directory) && live.Changed == expectedChange
            && SameMillisecond(live.Created, entry.Created) && SameMillisecond(live.LastWrite, entry.Modified);
    }

    private static bool SameMillisecond(long fileTime, DateTimeOffset indexed) => fileTime >= 0
        && fileTime / TimeSpan.TicksPerMillisecond == indexed.ToFileTime() / TimeSpan.TicksPerMillisecond;

    private sealed class ContentVerifier(WindowsBrowsePathVerifier owner, BrowseNativeProbe content) : IBrowsePathVerifier
    {
        public Task<BrowseProbeResult> VerifyAsync(IndexRoot root, IReadOnlyList<BrowsePathComponent> chain, CancellationToken token) =>
            owner.RunAsync(content, root, chain, token);
    }
}
