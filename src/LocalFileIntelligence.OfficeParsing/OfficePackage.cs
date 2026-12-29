using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml;
using LocalFileIntelligence.Application.Extraction;

namespace LocalFileIntelligence.OfficeParsing;

/// <summary>Bounded, read-only access to the XML parts of an untrusted OOXML package.</summary>
/// <remarks>
/// Parts are addressed only by their names inside the archive. Nothing is written to disk and no relationship
/// target is ever opened outside the archive.
/// </remarks>
internal sealed class OfficePackage : IDisposable
{
    public const int MaximumEntries = 10_000;
    public const int MaximumRelationships = 10_000;
    public const int ExpansionFactor = 4;
    private const int MaximumXmlDepth = 256;
    private const int MaximumTargetLength = 1024;

    private const string RelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly string[] RelationshipTypePrefixes =
    [
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/",
        "http://purl.oclc.org/ooxml/officeDocument/relationships/",
    ];

    private readonly ZipArchive archive;
    private readonly Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> readParts = new(StringComparer.OrdinalIgnoreCase);
    private readonly long inputLength;
    private readonly long maximumExpandedBytes;
    private readonly CancellationToken cancellationToken;
    private long expandedBytes;
    private long compressedBytes;

    /// <summary>Validates and bounds the ZIP directory before ZipArchive materializes its entries.</summary>
    public static void ValidateCentralDirectory(ReadOnlySpan<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const int endRecordLength = 22;
        const int centralHeaderLength = 46;
        const uint endSignature = 0x06054B50;
        const uint centralSignature = 0x02014B50;

        // ZipArchive searches backwards for the last end signature, including inside the comment.
        // Use the same candidate so it cannot subsequently read a different directory.
        int end = bytes.Length - endRecordLength;
        int searchStart = Math.Max(0, end - ushort.MaxValue);
        while (end >= searchStart && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(end, 4)) != endSignature)
        {
            cancellationToken.ThrowIfCancellationRequested();
            end--;
        }

        if (end < searchStart)
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }

        ReadOnlySpan<byte> endRecord = bytes[end..];
        ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(endRecord[20..]);
        ushort disk = BinaryPrimitives.ReadUInt16LittleEndian(endRecord[4..]);
        ushort directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(endRecord[6..]);
        ushort diskEntries = BinaryPrimitives.ReadUInt16LittleEndian(endRecord[8..]);
        ushort totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(endRecord[10..]);
        uint directorySize = BinaryPrimitives.ReadUInt32LittleEndian(endRecord[12..]);
        uint directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(endRecord[16..]);
        if (endRecord.Length != endRecordLength + commentLength || disk != 0 || directoryDisk != 0
            || diskEntries != totalEntries || totalEntries == ushort.MaxValue
            || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue
            || (ulong)directoryOffset + directorySize != (ulong)end)
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }

        if (totalEntries > MaximumEntries)
        {
            throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
        }

        int offset = (int)directoryOffset;
        int count = 0;
        while (offset < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (end - offset < centralHeaderLength
                || BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4)) != centralSignature)
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }

            ReadOnlySpan<byte> header = bytes.Slice(offset, centralHeaderLength);
            int recordLength = centralHeaderLength
                + BinaryPrimitives.ReadUInt16LittleEndian(header[28..])
                + BinaryPrimitives.ReadUInt16LittleEndian(header[30..])
                + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);
            if (recordLength > end - offset
                || BinaryPrimitives.ReadUInt16LittleEndian(header[34..]) != 0
                || BinaryPrimitives.ReadUInt32LittleEndian(header[20..]) == uint.MaxValue
                || BinaryPrimitives.ReadUInt32LittleEndian(header[24..]) == uint.MaxValue
                || BinaryPrimitives.ReadUInt32LittleEndian(header[42..]) >= directoryOffset)
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }

            if (++count > MaximumEntries)
            {
                throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
            }

            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(header[8..]);
            if ((flags & 0x0041) != 0)
            {
                throw new OfficeRejectedException(ExtractionOutcome.ProtectedContent);
            }

            offset += recordLength;
        }

        if (count != totalEntries)
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }
    }

    public OfficePackage(MemoryStream input, int maximumInputBytes, CancellationToken cancellationToken)
    {
        this.cancellationToken = cancellationToken;
        inputLength = input.Length;
        maximumExpandedBytes = (long)ExpansionFactor * maximumInputBytes;
        archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.IsEncrypted)
            {
                throw new OfficeRejectedException(ExtractionOutcome.ProtectedContent);
            }

            // Ambiguous names would let different readers see different documents.
            if (!entries.TryAdd(entry.FullName, entry))
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }
        }
    }

    public void Dispose() => archive.Dispose();

    /// <summary>Streams one part through the XML reader and verifies that it was complete and intact.</summary>
    public void ReadPart(string name, string rootName, IReadOnlyList<string> rootNamespaces, Action<XmlReader> visit)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Each part is read once, so repeated or cyclic references cannot multiply the work.
        if (!entries.TryGetValue(name, out ZipArchiveEntry? entry) || !readParts.Add(entry.FullName))
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }

        // Entries sharing compressed data would otherwise repeat work that the input ceiling does not bound.
        compressedBytes = checked(compressedBytes + entry.CompressedLength);
        if (compressedBytes > inputLength)
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }

        if (entry.Length > maximumExpandedBytes - expandedBytes)
        {
            throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
        }

        XmlReaderSettings settings = new()
        {
            CheckCharacters = true,
            ConformanceLevel = ConformanceLevel.Document,
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maximumExpandedBytes,
            XmlResolver = null,
        };

        using PartStream part = new(this, entry.Open());
        using (XmlReader reader = XmlReader.Create(part, settings))
        {
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != rootName
                || !rootNamespaces.Contains(reader.NamespaceURI))
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }

            visit(reader);
            while (Read(reader))
            {
            }
        }

        part.Verify(entry.Length, entry.Crc32);
    }

    /// <summary>Advances the reader while enforcing cancellation and the nesting ceiling.</summary>
    public bool Read(XmlReader reader)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool read = reader.Read();
        return reader.Depth <= MaximumXmlDepth
            ? read
            : throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
    }

    /// <summary>Reads the relationships of a part, or of the package when <paramref name="source"/> is empty.</summary>
    public Dictionary<string, OfficeRelationship> ReadRelationships(string source)
    {
        int slash = source.LastIndexOf('/');
        string name = $"{source[..(slash + 1)]}_rels/{source[(slash + 1)..]}.rels";
        Dictionary<string, OfficeRelationship> relationships = new(StringComparer.Ordinal);
        if (!entries.ContainsKey(name))
        {
            return relationships;
        }

        ReadPart(name, "Relationships", [RelationshipsNamespace], reader =>
        {
            while (Read(reader))
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1
                    || reader.LocalName != "Relationship" || reader.NamespaceURI != RelationshipsNamespace)
                {
                    continue;
                }

                if (relationships.Count == MaximumRelationships)
                {
                    throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
                }

                string? id = reader.GetAttribute("Id");
                string? type = reader.GetAttribute("Type");
                string? target = reader.GetAttribute("Target");
                bool external = reader.GetAttribute("TargetMode") == "External";
                if (string.IsNullOrEmpty(id) || type is null || target is null
                    || !relationships.TryAdd(id, new OfficeRelationship(Kind(type), source, target, external)))
                {
                    throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                }
            }
        });

        return relationships;
    }

    /// <summary>Maps a relationship to a part name. External targets are never followed.</summary>
    public static string Resolve(OfficeRelationship relationship)
    {
        string target = relationship.Target;
        // Bounded before splitting, which would otherwise allocate for every separator.
        if (relationship.External || target.Length > MaximumTargetLength || target.Contains('\\') || target.Contains(':'))
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }

        List<string> segments = [];
        if (target.StartsWith('/'))
        {
            target = target[1..];
        }
        else
        {
            segments.AddRange(relationship.Source.Split('/')[..^1]);
        }

        foreach (string segment in target.Split('/'))
        {
            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                }

                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        return string.Join('/', segments);
    }

    private static string? Kind(string type)
    {
        string? prefix = Array.Find(RelationshipTypePrefixes, value => type.StartsWith(value, StringComparison.Ordinal));
        return prefix is null ? null : type[prefix.Length..];
    }

    private sealed class PartStream(OfficePackage package, Stream inner) : Stream
    {
        private static readonly uint[] CrcTable = CreateCrcTable();
        private long length;
        private uint crc = uint.MaxValue;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            package.cancellationToken.ThrowIfCancellationRequested();
            int read = inner.Read(buffer);
            length += read;
            package.expandedBytes += read;
            if (package.expandedBytes > package.maximumExpandedBytes)
            {
                throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
            }

            foreach (byte value in buffer[..read])
            {
                crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
            }

            return read;
        }

        // ZipArchive neither rejects short data nor, on .NET 10, checks the recorded checksum.
        public void Verify(long declaredLength, uint declaredCrc)
        {
            Span<byte> remainder = stackalloc byte[1024];
            while (Read(remainder) != 0)
            {
            }

            if (length != declaredLength || ~crc != declaredCrc)
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private static uint[] CreateCrcTable()
        {
            uint[] table = new uint[256];
            for (uint index = 0; index < table.Length; index++)
            {
                uint value = index;
                for (int bit = 0; bit < 8; bit++)
                {
                    value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
                }

                table[index] = value;
            }

            return table;
        }
    }
}

internal sealed record OfficeRelationship(string? Kind, string Source, string Target, bool External);

internal sealed class OfficeRejectedException(ExtractionOutcome outcome) : Exception
{
    public ExtractionOutcome Outcome { get; } = outcome;
}
