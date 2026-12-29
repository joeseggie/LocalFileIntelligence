using System.Buffers.Binary;
using System.IO.Compression;
using LocalFileIntelligence.Application.Extraction;
using LocalFileIntelligence.OfficeParsing;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class OfficeZipPreflightTests
{
    [Fact]
    public void IgnoresDirectorySignaturesInPayloadAndArchiveComment()
    {
        using MemoryStream stream = new();
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("ignored.bin", CompressionLevel.NoCompression).Open();
            for (int i = 0; i < 10_001; i++)
            {
                entry.Write("PK\u0001\u0002"u8);
            }
        }

        byte[] zip = stream.ToArray();
        int end = zip.Length - 22;
        byte[] withComment = new byte[zip.Length + 40_004];
        zip.CopyTo(withComment, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(withComment.AsSpan(end + 20), 40_004);
        for (int i = zip.Length; i < withComment.Length; i += 4)
        {
            "PK\u0001\u0002"u8.CopyTo(withComment.AsSpan(i));
        }

        OfficePackage.ValidateCentralDirectory(withComment, CancellationToken.None);
        using ZipArchive parsed = new(new MemoryStream(withComment), ZipArchiveMode.Read);
        Assert.Single(parsed.Entries);
    }

    [Fact]
    public void CountsRecordsRatherThanDeclaredCount()
    {
        byte[] atLimit = Directory(10_000);
        OfficePackage.ValidateCentralDirectory(atLimit, CancellationToken.None);

        byte[] overLimit = Directory(10_001);
        AssertRejected(overLimit, ExtractionOutcome.InputLimitExceeded);

        int end = overLimit.Length - 22;
        BinaryPrimitives.WriteUInt16LittleEndian(overLimit.AsSpan(end + 8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(overLimit.AsSpan(end + 10), 1);
        AssertRejected(overLimit, ExtractionOutcome.InputLimitExceeded);
    }

    [Fact]
    public void IgnoresSignaturesInCentralRecordComment()
    {
        byte[] zip = Directory(1);
        int end = zip.Length - 22;
        const int commentLength = 40_004;
        byte[] withComment = new byte[zip.Length + commentLength];
        zip.AsSpan(0, end).CopyTo(withComment);
        zip.AsSpan(end).CopyTo(withComment.AsSpan(end + commentLength));
        BinaryPrimitives.WriteUInt16LittleEndian(withComment.AsSpan(4 + 32), commentLength);
        BinaryPrimitives.WriteUInt32LittleEndian(withComment.AsSpan(end + commentLength + 12), 46 + commentLength);
        for (int i = end; i < end + commentLength; i += 4)
        {
            "PK\u0001\u0002"u8.CopyTo(withComment.AsSpan(i));
        }

        OfficePackage.ValidateCentralDirectory(withComment, CancellationToken.None);
    }

    [Fact]
    public void RejectsMismatchedCountsAndTruncatedVariableFields()
    {
        byte[] mismatch = Directory(2);
        int end = mismatch.Length - 22;
        BinaryPrimitives.WriteUInt16LittleEndian(mismatch.AsSpan(end + 8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mismatch.AsSpan(end + 10), 1);
        AssertRejected(mismatch, ExtractionOutcome.InvalidContent);

        byte[] truncated = Directory(1);
        BinaryPrimitives.WriteUInt16LittleEndian(truncated.AsSpan(4 + 28), 1);
        AssertRejected(truncated, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public void RejectsAmbiguousEndRecordInCommentRatherThanReadingAnotherDirectory()
    {
        byte[] zip = Directory(1);
        byte[] withComment = new byte[zip.Length + 22];
        zip.CopyTo(withComment, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(withComment.AsSpan(zip.Length - 2), 22);
        "PK\u0005\u0006"u8.CopyTo(withComment.AsSpan(zip.Length));
        AssertRejected(withComment, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public void IgnoresEndSignatureTooNearEndToBeAnEndRecord()
    {
        byte[] zip = Directory(1);
        byte[] withComment = new byte[zip.Length + 4];
        zip.CopyTo(withComment, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(withComment.AsSpan(zip.Length - 2), 4);
        "PK\u0005\u0006"u8.CopyTo(withComment.AsSpan(zip.Length));
        OfficePackage.ValidateCentralDirectory(withComment, CancellationToken.None);
    }

    [Theory]
    [InlineData(4, 1)]
    [InlineData(6, 1)]
    [InlineData(8, 65535)]
    [InlineData(10, 65535)]
    public void RejectsSplitOrZip64EndRecords(int fieldOffset, ushort value)
    {
        byte[] zip = Directory(1);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(zip.Length - 22 + fieldOffset), value);
        AssertRejected(zip, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public void RejectsBadDirectoryBoundsAndProtectedRecords()
    {
        byte[] invalidBounds = Directory(1);
        BinaryPrimitives.WriteUInt32LittleEndian(invalidBounds.AsSpan(invalidBounds.Length - 22 + 12), uint.MaxValue);
        AssertRejected(invalidBounds, ExtractionOutcome.InvalidContent);

        byte[] protectedEntry = Directory(1);
        BinaryPrimitives.WriteUInt16LittleEndian(protectedEntry.AsSpan(4 + 8), 1);
        AssertRejected(protectedEntry, ExtractionOutcome.ProtectedContent);

        byte[] zip64Entry = Directory(1);
        BinaryPrimitives.WriteUInt32LittleEndian(zip64Entry.AsSpan(4 + 20), uint.MaxValue);
        AssertRejected(zip64Entry, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public void HonorsCancellation()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            OfficePackage.ValidateCentralDirectory(Directory(1), cancellation.Token));
    }

    private static void AssertRejected(byte[] zip, ExtractionOutcome outcome)
    {
        OfficeRejectedException error = Assert.Throws<OfficeRejectedException>(() =>
            OfficePackage.ValidateCentralDirectory(zip, CancellationToken.None));
        Assert.Equal(outcome, error.Outcome);
    }

    // Central records are enough to exercise the preflight independently of ZipArchive.
    private static byte[] Directory(int count)
    {
        const int directoryOffset = 4;
        const int headerLength = 46;
        byte[] bytes = new byte[directoryOffset + (count * headerLength) + 22];
        for (int i = 0; i < count; i++)
        {
            "PK\u0001\u0002"u8.CopyTo(bytes.AsSpan(directoryOffset + (i * headerLength)));
        }

        int end = bytes.Length - 22;
        "PK\u0005\u0006"u8.CopyTo(bytes.AsSpan(end));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 8), (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(end + 10), (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(end + 12), (uint)(count * headerLength));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(end + 16), directoryOffset);
        return bytes;
    }
}
