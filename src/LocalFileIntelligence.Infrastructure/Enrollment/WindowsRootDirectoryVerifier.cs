using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enumeration;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enrollment;

internal enum RootVerificationFailure { Unsupported, Unverified, OwnerUnavailable }

internal sealed class RootControlVerificationException(RootVerificationFailure failure)
    : IOException("The service could not verify the selected folder.")
{
    internal RootVerificationFailure Failure { get; } = failure;
}

[SupportedOSPlatform("windows")]
public sealed class WindowsRootDirectoryVerifier : IRootDirectoryVerifier
{
    public IVerifiedRootDirectory Open(string selectedPath, CancellationToken cancellationToken)
    {
        try
        {
            return OpenVerified(selectedPath, forScan: false, cancellationToken);
        }
        catch (DirectoryNativeException error)
        {
            int code = error.IsNtStatus ? RootDirectoryHandles.ToWin32Error(error.Code) : error.Code;
            Win32Exception cause = new(code);
            throw code == 5
                ? new UnauthorizedAccessException("Access to the selected directory was denied.", cause)
                : new IOException("The selected directory could not be verified.", cause);
        }
        catch (DirectoryVerificationException error)
        {
            throw new IOException(error.Message);
        }
        catch (OwnerContextException error)
        {
            throw new UnauthorizedAccessException(error.Message);
        }
    }

    internal static IVerifiedRootDirectory OpenForControl(
        string selectedPath, IndexRoot? registered, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            _ = SelectedFolderPath.Normalize(selectedPath);
        }
        catch (FormatException)
        {
            throw new RootControlVerificationException(RootVerificationFailure.Unsupported);
        }

        VerifiedDirectory? directory = null;
        try
        {
            directory = OpenVerified(selectedPath, forScan: registered is not null, token);
            if (registered is not null)
            {
                RequireMatchingRegistration(registered, directory.Path, directory.VolumeIdentity, directory.Identity);
            }

            token.ThrowIfCancellationRequested();
            VerifiedDirectory verified = directory;
            directory = null;
            return verified;
        }
        catch (Exception error) when (error is OwnerContextException or DirectoryVerificationException
            or DirectoryNativeException or FormatException)
        {
            throw new RootControlVerificationException(ClassifyControlFailure(error, enrolling: registered is null));
        }
        finally
        {
            directory?.Dispose();
        }
    }

    internal static RootVerificationFailure ClassifyControlFailure(Exception error, bool enrolling) => error switch
    {
        OwnerContextException => RootVerificationFailure.OwnerUnavailable,
        DirectoryVerificationException
        {
            Issue: DirectoryVerificationIssue.Unsafe or DirectoryVerificationIssue.UnsupportedVolume
            or DirectoryVerificationIssue.OfflinePlaceholder
        } => RootVerificationFailure.Unsupported,
        DirectoryVerificationException { Issue: DirectoryVerificationIssue.NotDirectory } when enrolling => RootVerificationFailure.Unsupported,
        DirectoryNativeException native when WindowsDirectoryErrors.IsUnsupportedSelection(native, enrolling) => RootVerificationFailure.Unsupported,
        DirectoryVerificationException or DirectoryNativeException or FormatException => RootVerificationFailure.Unverified,
        _ => throw new ArgumentException("The exception is not a control verification failure.", nameof(error)),
    };

    internal static SafeFileHandle OpenForScan(IndexRoot root, out ulong volumeSerial, CancellationToken cancellationToken)
    {
        using VerifiedDirectory directory = OpenVerified(root.Path, forScan: true, cancellationToken);
        RequireMatchingRegistration(root, directory.Path, directory.VolumeIdentity, directory.Identity);
        volumeSerial = directory.Identity.VolumeSerial;
        cancellationToken.ThrowIfCancellationRequested();
        return directory.DetachRoot();
    }

    internal static VerifiedDirectory OpenForExclusions(IndexRoot root, CancellationToken token)
    {
        VerifiedDirectory directory = OpenVerified(root.Path, forScan: true, token);
        try
        {
            RequireMatchingRegistration(root, directory.Path, directory.VolumeIdentity, directory.Identity);
            token.ThrowIfCancellationRequested();
            CheckNotDeletePending(directory.Handle);
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle OpenForWatch(IndexRoot root, out ulong volumeSerial, CancellationToken cancellationToken)
    {
        using VerifiedDirectory directory = OpenVerified(root.Path, forScan: true, cancellationToken, forWatch: true);
        RequireMatchingRegistration(root, directory.Path, directory.VolumeIdentity, directory.Identity);
        volumeSerial = directory.Identity.VolumeSerial;
        cancellationToken.ThrowIfCancellationRequested();
        return directory.DetachRoot();
    }

    internal static RootEnumerationFailure? ProbeRegisteredAccess(IndexRoot root, CancellationToken cancellationToken)
    {
        try
        {
            using SafeFileHandle directory = OpenForScan(root, out _, cancellationToken);
            return null;
        }
        catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
        {
            return WindowsDirectoryErrors.ForRoot(error);
        }
    }

    internal static VerifiedRootProbe ProbeBinding(IndexRoot root, CancellationToken token)
    {
        try
        {
            using VerifiedDirectory directory = OpenVerified(root.Path, forScan: true, token, bindingProbe: root);
            RequireMatchingRegistration(root, directory.Path, directory.VolumeIdentity, directory.Identity);
            token.ThrowIfCancellationRequested();
            return default;
        }
        catch (BindingLossException error)
        {
            token.ThrowIfCancellationRequested();
            return new(error.Kind == RootBindingLossKind.Missing ? PathJobOutcome.RootUnavailable : PathJobOutcome.RootUnverified,
                new(root, error.Kind));
        }
        catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return new(WindowsDirectoryErrors.ForPathRoot(error));
        }
    }

    internal static void RecheckForScan(
        IndexRoot root, SafeFileHandle handle, ulong volumeSerial, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RootDirectoryHandles.CheckDirectory(handle);
        cancellationToken.ThrowIfCancellationRequested();
        string path = RootDirectoryHandles.GetDrivePath(handle);
        cancellationToken.ThrowIfCancellationRequested();
        string volume = RootDirectoryHandles.GetFixedVolume(path[..3]);
        cancellationToken.ThrowIfCancellationRequested();
        RootDirectoryHandles.FileIdentity identity = RootDirectoryHandles.GetIdentity(handle);
        RequireMatchingRegistration(root, path, volume, identity);
        if (identity.VolumeSerial != volumeSerial)
        {
            throw ReplacedRoot();
        }
    }

    private static void RequireMatchingRegistration(
        IndexRoot root, string path, string volume, RootDirectoryHandles.FileIdentity identity)
    {
        if (!root.Path.Equals(path, StringComparison.OrdinalIgnoreCase)
            || !root.VolumeIdentity.Equals(volume, StringComparison.OrdinalIgnoreCase)
            || !root.DirectoryIdentity.Equals(RootDirectoryHandles.FormatFileId(identity.Id), StringComparison.Ordinal))
        {
            throw ReplacedRoot();
        }
    }

    private static DirectoryVerificationException ReplacedRoot() =>
        new(DirectoryVerificationIssue.Replaced, "The opened directory does not match the registered root identity.");

    internal static void RecheckForWatch(
        IndexRoot root, SafeFileHandle handle, ulong volumeSerial, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckNotDeletePending(handle);
        RecheckForScan(root, handle, volumeSerial, cancellationToken);
    }

    private static void CheckNotDeletePending(SafeFileHandle handle)
    {
        if (RootDirectoryHandles.GetStandardInfo(handle).DeletePending != 0)
        {
            throw new DirectoryNativeException(303); // ERROR_DELETE_PENDING
        }
    }

    private static VerifiedDirectory OpenVerified(
        string selectedPath, bool forScan, CancellationToken cancellationToken, bool forWatch = false,
        IndexRoot? bindingProbe = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = SelectedFolderPath.Normalize(selectedPath);
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || identity.User is null)
        {
            throw new OwnerContextException();
        }

        string[] components = path[3..].Split('\\');
        if (components.Length > 256)
        {
            throw new DirectoryVerificationException(DirectoryVerificationIssue.Unsafe,
                "Root enrollment supports at most 256 directory components.");
        }

        string volume = RootDirectoryHandles.GetFixedVolume(path[..3]);
        if (bindingProbe is not null && !string.Equals(volume, bindingProbe.VolumeIdentity, StringComparison.OrdinalIgnoreCase))
        {
            throw UnavailableBindingVolume();
        }

        List<SafeFileHandle> handles = new(components.Length + 1);
        try
        {
            // Use the local volume name, then single names relative to verified, pinned parents.
            cancellationToken.ThrowIfCancellationRequested();
            SafeFileHandle current = RootDirectoryHandles.OpenDirectory(@"\??\" + volume[4..], null, list: false, forScan);
            handles.Add(current);
            cancellationToken.ThrowIfCancellationRequested();
            RootDirectoryHandles.RequireNtfs(current);
            RootDirectoryHandles.CheckDirectory(current);
            for (int i = 0; i < components.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool leaf = i == components.Length - 1;
                try
                {
                    current = leaf && forWatch
                        ? RootDirectoryHandles.OpenDirectoryForWatch(components[i], current)
                        : RootDirectoryHandles.OpenDirectory(components[i], current, list: leaf, forScan);
                }
                catch (DirectoryNativeException error) when (bindingProbe is not null && WindowsDirectoryErrors.IsExactOpenMiss(error))
                {
                    throw ConfirmBindingLoss(RootBindingLossKind.Missing);
                }

                handles.Add(current);
                cancellationToken.ThrowIfCancellationRequested();
                if (bindingProbe is not null)
                {
                    FileAttributes attributes = RootDirectoryHandles.GetAttributes(current);
                    RootDirectoryHandles.StandardInfo info = RootDirectoryHandles.GetStandardInfo(current);
                    if (info.DeletePending != 0)
                    {
                        throw new DirectoryNativeException(303); // Ambiguous delete-pending, not an exact open miss.
                    }

                    if (info.Directory == 0 && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0
                        && !RootDirectoryHandles.IsOffline(attributes))
                    {
                        string componentPath = path[..3] + string.Join('\\', components, 0, i + 1);
                        if (string.Equals(componentPath, RootDirectoryHandles.GetDrivePath(current), StringComparison.OrdinalIgnoreCase))
                        {
                            throw ConfirmBindingLoss(RootBindingLossKind.Replaced);
                        }
                    }
                }

                RootDirectoryHandles.CheckDirectory(current);
                if (leaf && forWatch)
                {
                    CheckNotDeletePending(current);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            string canonicalPath = RootDirectoryHandles.GetDrivePath(current);
            if (!path.Equals(canonicalPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new DirectoryVerificationException(DirectoryVerificationIssue.Replaced,
                    "The opened directory does not match the selected drive path.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            RootDirectoryHandles.FileIdentity actual = RootDirectoryHandles.GetIdentity(current);
            if (bindingProbe is not null)
            {
                if (actual.VolumeSerial != RootDirectoryHandles.GetIdentity(handles[0]).VolumeSerial)
                {
                    throw UnavailableBindingVolume();
                }

                if (bindingProbe.DirectoryIdentity != RootDirectoryHandles.FormatFileId(actual.Id))
                {
                    throw ConfirmBindingLoss(RootBindingLossKind.Replaced);
                }
            }

            return new VerifiedDirectory(canonicalPath, volume, actual, handles);
        }
        catch
        {
            Close(handles);
            throw;
        }

        BindingLossException ConfirmBindingLoss(RootBindingLossKind kind)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RootDirectoryHandles.RequireNtfs(handles[0]);
            if (!string.Equals(volume, RootDirectoryHandles.GetFixedVolume(path[..3]), StringComparison.OrdinalIgnoreCase))
            {
                throw UnavailableBindingVolume();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new BindingLossException(kind);
        }
    }

    private static DirectoryVerificationException UnavailableBindingVolume() =>
        new(DirectoryVerificationIssue.Unavailable, "The registered fixed volume is not currently bound to this drive.");

    internal sealed class OwnerContextException()
        : UnauthorizedAccessException("Root enrollment requires a Windows owner account.");

    private sealed class BindingLossException(RootBindingLossKind kind) : IOException("The registered directory binding was lost.")
    {
        internal RootBindingLossKind Kind { get; } = kind;
    }

    private static void Close(List<SafeFileHandle> handles)
    {
        for (int i = handles.Count - 1; i >= 0; i--)
        {
            handles[i].Dispose();
        }
    }

    internal sealed class VerifiedDirectory(
        string path, string volume, RootDirectoryHandles.FileIdentity identity, List<SafeFileHandle> handles)
        : IVerifiedRootDirectory
    {
        public string Path => path;
        public string VolumeIdentity => volume;
        public string DirectoryIdentity => RootDirectoryHandles.FormatFileId(Identity.Id);
        public RootDirectoryHandles.FileIdentity Identity { get; } = identity;

        internal SafeFileHandle Handle => handles[^1];

        internal SafeFileHandle DetachRoot()
        {
            SafeFileHandle root = handles[^1];
            handles.RemoveAt(handles.Count - 1);
            return root;
        }

        public void Dispose() => Close(handles);
    }
}
