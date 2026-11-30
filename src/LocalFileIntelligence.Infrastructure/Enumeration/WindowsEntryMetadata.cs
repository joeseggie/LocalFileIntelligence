using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Infrastructure.Enrollment;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

[SupportedOSPlatform("windows")]
internal static class WindowsEntryMetadata
{
    private static readonly long MaximumFileTime = DateTime.MaxValue.ToFileTimeUtc();

    internal static VerifiedRootMetadata? Create(
        IndexRoot root, string relativePath, IndexEntryType type, RootDirectoryHandles.FileIdentity identity,
        RootDirectoryHandles.BasicInfo basic, long endOfFile)
    {
        long size = type == IndexEntryType.Directory ? 0 : endOfFile;
        long? changeTime = type == IndexEntryType.File ? basic.ChangeTime : null;
        if (size < 0 || basic.CreationTime < 0 || basic.CreationTime > MaximumFileTime
            || basic.LastWriteTime < 0 || basic.LastWriteTime > MaximumFileTime || changeTime is < 0)
        {
            return null;
        }

        return new(root.Id, root.PolicyRevision, relativePath, type, size,
            DateTime.FromFileTimeUtc(basic.CreationTime), DateTime.FromFileTimeUtc(basic.LastWriteTime),
            $"{identity.VolumeSerial:x16}:{RootDirectoryHandles.FormatFileId(identity.Id)}", changeTime);
    }
}
