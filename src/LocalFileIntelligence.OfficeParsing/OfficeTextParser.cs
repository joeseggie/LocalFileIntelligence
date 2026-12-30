using System.Buffers;
using System.Globalization;
using System.Text;
using System.Xml;
using LocalFileIntelligence.Application.Extraction;

namespace LocalFileIntelligence.OfficeParsing;

/// <summary>Extracts the text of untrusted DOCX, XLSX and PPTX bytes without Office automation.</summary>
/// <remarks>
/// This is not an isolation boundary. Parsing is synchronous, and the ceilings here do not fully bound the
/// memory or time used by the ZIP and XML libraries. Only a restricted, time and memory limited worker process
/// may host it (ADR-032). Macros, formulas, field instructions and external targets are never read as
/// instructions, executed or fetched.
/// </remarks>
internal static class OfficeTextParser
{
    private const int MaximumSharedStrings = 1 << 20;
    private const int MaximumSheetsOrSlides = 10_000;
    private const int ReadBufferSize = 8192;

    private const string ContentTypesNamespace = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string CompatibilityNamespace = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly string[] Word =
    [
        "http://schemas.openxmlformats.org/wordprocessingml/2006/main",
        "http://purl.oclc.org/ooxml/wordprocessingml/main",
    ];
    private static readonly string[] Spreadsheet =
    [
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main",
        "http://purl.oclc.org/ooxml/spreadsheetml/main",
    ];
    private static readonly string[] Presentation =
    [
        "http://schemas.openxmlformats.org/presentationml/2006/main",
        "http://purl.oclc.org/ooxml/presentationml/main",
    ];
    private static readonly string[] Drawing =
    [
        "http://schemas.openxmlformats.org/drawingml/2006/main",
        "http://purl.oclc.org/ooxml/drawingml/main",
    ];
    private static readonly string[] OfficeRelationships =
    [
        "http://schemas.openxmlformats.org/officeDocument/2006/relationships",
        "http://purl.oclc.org/ooxml/officeDocument/relationships",
    ];

    public static async ValueTask<OfficeTextParseResult> ParseAsync(
        Stream source,
        ExtractionFormat format,
        ExtractionBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);

        if (format is not (ExtractionFormat.WordOpenXml or ExtractionFormat.ExcelOpenXml
            or ExtractionFormat.PowerPointOpenXml))
        {
            return OfficeTextParseResult.Reject(ExtractionOutcome.UnsupportedFormat);
        }

        using MemoryStream input = new();
        byte[] readBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int remainingWithProbe = budget.MaxInputBytes - checked((int)input.Length) + 1;
                int requested = Math.Min(readBuffer.Length, remainingWithProbe);
                int read = await source.ReadAsync(readBuffer.AsMemory(0, requested), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (read == 0)
                {
                    break;
                }

                if (read > budget.MaxInputBytes - input.Length)
                {
                    return OfficeTextParseResult.Reject(ExtractionOutcome.InputLimitExceeded);
                }

                input.Write(readBuffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer, clearArray: true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        input.Position = 0;
        OfficeTextParseResult result;
        try
        {
            result = ExtractText(input, format, budget, cancellationToken);
        }
        catch (OfficeRejectedException rejection)
        {
            result = OfficeTextParseResult.Reject(rejection.Outcome);
        }
        // ZipArchive reports some damaged offsets and lengths as I/O or argument errors on this in-memory input.
        catch (Exception error) when (error is InvalidDataException or XmlException or IOException
            or ArgumentException or NotSupportedException or OverflowException)
        {
            result = OfficeTextParseResult.Reject(ExtractionOutcome.InvalidContent);
        }

        // Cancellation that arrived while parsing takes precedence over any result.
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static OfficeTextParseResult ExtractText(
        MemoryStream input,
        ExtractionFormat format,
        ExtractionBudget budget,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> bytes = input.GetBuffer().AsSpan(0, checked((int)input.Length));

        // Encrypted OOXML and legacy binary Office files are both compound files, not ZIP packages.
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
        {
            return OfficeTextParseResult.Reject(HasEncryptedPackage(bytes)
                ? ExtractionOutcome.ProtectedContent
                : ExtractionOutcome.InvalidContent);
        }

        if (!bytes.StartsWith("PK\u0003\u0004"u8))
        {
            return OfficeTextParseResult.Reject(ExtractionOutcome.InvalidContent);
        }

        // ZipArchive materialises every directory record, so bound them before constructing it.
        OfficePackage.ValidateCentralDirectory(bytes, cancellationToken);

        using OfficePackage package = new(input, budget.MaxInputBytes, cancellationToken);
        OfficeRelationship[] main = [.. package.ReadRelationships(string.Empty).Values
            .Where(relationship => relationship.Kind == "officeDocument")];
        if (main.Length != 1)
        {
            return OfficeTextParseResult.Reject(ExtractionOutcome.InvalidContent);
        }

        string mainPart = OfficePackage.Resolve(main[0]);
        RequireContentType(package, mainPart, format);

        TextOutput output = new(budget.MaxOutputChars);
        switch (format)
        {
            case ExtractionFormat.WordOpenXml:
                ReadDocument(package, mainPart, output);
                break;
            case ExtractionFormat.ExcelOpenXml:
                ReadWorkbook(package, mainPart, output, checked(budget.MaxInputBytes * OfficePackage.ExpansionFactor));
                break;
            default:
                ReadPresentation(package, mainPart, output);
                break;
        }

        // Separators are charged here, once those of discarded alternatives are gone.
        return output.Text.Length > budget.MaxOutputChars
            ? OfficeTextParseResult.Reject(ExtractionOutcome.OutputLimitExceeded)
            : OfficeTextParseResult.Success(output.Text.ToString());
    }

    // Looks for the stream that holds an encrypted package among the 128 byte compound file directory entries.
    private static bool HasEncryptedPackage(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> name = Encoding.Unicode.GetBytes("EncryptedPackage\0");
        for (int offset = 512; offset <= bytes.Length - 128; offset += 128)
        {
            ReadOnlySpan<byte> entry = bytes.Slice(offset, 128);
            if (entry.StartsWith(name) && entry[64] == name.Length && entry[65] == 0 && entry[66] == 2)
            {
                return true;
            }
        }

        return false;
    }

    // A macro-enabled or otherwise different package presented under this extension does not match.
    private static void RequireContentType(OfficePackage package, string mainPart, ExtractionFormat format)
    {
        string expected = "application/vnd.openxmlformats-officedocument." + format switch
        {
            ExtractionFormat.WordOpenXml => "wordprocessingml.document.main+xml",
            ExtractionFormat.ExcelOpenXml => "spreadsheetml.sheet.main+xml",
            _ => "presentationml.presentation.main+xml",
        };
        string partName = "/" + mainPart;
        string extension = Path.GetExtension(mainPart).TrimStart('.');
        string? declared = null;
        string? fallback = null;
        package.ReadPart("[Content_Types].xml", "Types", [ContentTypesNamespace], reader =>
        {
            while (package.Read(reader))
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1
                    || reader.NamespaceURI != ContentTypesNamespace)
                {
                    continue;
                }

                if (reader.LocalName == "Override"
                    && string.Equals(reader.GetAttribute("PartName"), partName, StringComparison.OrdinalIgnoreCase))
                {
                    declared = declared is null
                        ? reader.GetAttribute("ContentType")
                        : throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                }
                else if (reader.LocalName == "Default"
                    && string.Equals(reader.GetAttribute("Extension"), extension, StringComparison.OrdinalIgnoreCase))
                {
                    fallback = reader.GetAttribute("ContentType");
                }
            }
        });

        if (!string.Equals(declared ?? fallback, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
        }
    }

    private static void ReadDocument(OfficePackage package, string mainPart, TextOutput output)
    {
        ReadWordPart(package, mainPart, "document", output);
        Dictionary<string, OfficeRelationship> relationships = package.ReadRelationships(mainPart);
        foreach ((string kind, string root) in new[]
        {
            ("header", "hdr"), ("footer", "ftr"), ("footnotes", "footnotes"), ("endnotes", "endnotes"),
        })
        {
            foreach (string part in relationships.Values.Where(relationship => relationship.Kind == kind)
                .Select(OfficePackage.Resolve).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                output.EndLine();
                ReadWordPart(package, part, root, output);
            }
        }
    }

    private static void ReadWordPart(OfficePackage package, string part, string root, TextOutput output) =>
        package.ReadPart(part, root, Word, reader => ReadParagraphs(package, reader, Word, output));

    // Shared by WordprocessingML and DrawingML, which both hold text in "t" elements within "p" paragraphs.
    private static void ReadParagraphs(OfficePackage package, XmlReader reader, string[] namespaces, TextOutput output)
    {
        bool inText = false;
        int skippedDepth = -1;
        AlternativeContent alternatives = new(() => output.ValueLength, () =>
        {
            int length = output.Text.Length;
            return () => output.Text.Length = length;
        });
        while (package.Read(reader))
        {
            if (skippedDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == skippedDepth)
                {
                    skippedDepth = -1;
                }

                continue;
            }

            if (alternatives.TrySkip(package, reader))
            {
                continue;
            }

            bool matches = namespaces.Contains(reader.NamespaceURI);
            if (reader.NodeType == XmlNodeType.Element)
            {
                // Deleted and moved-from text is no longer in the file.
                if (matches && reader.LocalName is "del" or "moveFrom" or "tabs")
                {
                    skippedDepth = reader.IsEmptyElement ? -1 : reader.Depth;
                }
                else if (matches)
                {
                    switch (reader.LocalName)
                    {
                        // Text box paragraphs nest inside a paragraph and must not join its words.
                        case "p":
                            output.EndLine();
                            if (reader.IsEmptyElement)
                            {
                                output.Append('\n');
                            }

                            break;
                        case "t":
                            inText = !reader.IsEmptyElement;
                            break;
                        case "tab" when namespaces == Word:
                            output.Append('\t');
                            break;
                        case "br" or "cr":
                            output.Append('\n');
                            break;
                        case "noBreakHyphen":
                            output.AppendCharacter('-');
                            break;
                    }
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (matches && reader.LocalName == "t")
                {
                    inText = false;
                }
                else if (matches && reader.LocalName == "p")
                {
                    output.Append('\n');
                }
            }
            else if (inText)
            {
                output.AppendValue(reader);
            }
        }
    }

    private static void ReadPresentation(OfficePackage package, string mainPart, TextOutput output)
    {
        List<string> ids = ReadReferences(package, mainPart, "presentation", Presentation, "sldId")
            .ConvertAll(reference => reference.Id);
        Dictionary<string, OfficeRelationship> relationships = package.ReadRelationships(mainPart);
        foreach (string id in ids)
        {
            if (!relationships.TryGetValue(id, out OfficeRelationship? slide) || slide.Kind != "slide")
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }

            output.EndLine();
            package.ReadPart(OfficePackage.Resolve(slide), "sld", Presentation,
                reader => ReadParagraphs(package, reader, Drawing, output));
        }
    }

    // Returns the sheets or slides in document order, identified by their relationship IDs.
    private static List<(string Id, string? Name)> ReadReferences(
        OfficePackage package, string mainPart, string root, string[] namespaces, string element)
    {
        List<(string, string?)> references = [];
        package.ReadPart(mainPart, root, namespaces, reader =>
        {
            AlternativeContent alternatives = new(() => references.Count);
            while (package.Read(reader))
            {
                if (alternatives.TrySkip(package, reader)
                    || reader.NodeType != XmlNodeType.Element || reader.LocalName != element
                    || !namespaces.Contains(reader.NamespaceURI))
                {
                    continue;
                }

                if (references.Count == MaximumSheetsOrSlides)
                {
                    throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
                }

                string id = reader.GetAttribute("id", OfficeRelationships[0])
                    ?? reader.GetAttribute("id", OfficeRelationships[1])
                    ?? throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                references.Add((id, reader.GetAttribute("name")));
            }
        });

        return references;
    }

    private static void ReadWorkbook(OfficePackage package, string mainPart, TextOutput output, int maximumStoredChars)
    {
        List<(string Id, string? Name)> sheets = ReadReferences(package, mainPart, "workbook", Spreadsheet, "sheet");
        Dictionary<string, OfficeRelationship> relationships = package.ReadRelationships(mainPart);

        // Staging is bounded by the inflated-input allowance; only emitted text consumes the output budget.
        TextOutput shared = new(maximumStoredChars, ExtractionOutcome.InputLimitExceeded);
        List<(int Start, int Length)> strings = [];
        foreach (string part in relationships.Values.Where(relationship => relationship.Kind == "sharedStrings")
            .Select(OfficePackage.Resolve).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ReadSharedStrings(package, part, shared, strings);
        }

        string sharedText = shared.Text.ToString();
        foreach ((string id, string? name) in sheets)
        {
            if (!relationships.TryGetValue(id, out OfficeRelationship? sheet)
                || sheet.Kind is not ("worksheet" or "chartsheet" or "dialogsheet"))
            {
                throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
            }

            if (sheet.Kind != "worksheet")
            {
                continue;
            }

            output.EndLine();
            output.Append(name);
            output.EndLine();
            package.ReadPart(OfficePackage.Resolve(sheet), "worksheet", Spreadsheet,
                reader => ReadSheet(package, reader, sharedText, strings, output, maximumStoredChars));
        }
    }

    private static void ReadSharedStrings(
        OfficePackage package, string part, TextOutput shared, List<(int Start, int Length)> strings) =>
        package.ReadPart(part, "sst", Spreadsheet, reader =>
        {
            bool inText = false;
            bool inItem = false;
            int phoneticDepth = -1;
            int start = 0;
            int textStart = 0;
            AlternativeContent alternatives = new(() => shared.ValueLength, () =>
            {
                int length = shared.Text.Length;
                int count = strings.Count;
                return () =>
                {
                    shared.Text.Length = length;
                    strings.RemoveRange(count, strings.Count - count);
                };
            });
            while (package.Read(reader))
            {
                if (phoneticDepth >= 0)
                {
                    if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == phoneticDepth)
                    {
                        phoneticDepth = -1;
                    }

                    continue;
                }

                if (alternatives.TrySkip(package, reader))
                {
                    continue;
                }

                bool matches = Spreadsheet.Contains(reader.NamespaceURI);
                if (reader.NodeType == XmlNodeType.Element && matches)
                {
                    if (reader.LocalName == "si")
                    {
                        // Items are counted when they close, so nesting would slip past the ceiling.
                        if (inItem)
                        {
                            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                        }

                        if (strings.Count >= MaximumSharedStrings)
                        {
                            throw new OfficeRejectedException(ExtractionOutcome.InputLimitExceeded);
                        }

                        inItem = !reader.IsEmptyElement;

                        start = shared.Text.Length;

                        // An empty item still occupies an index.
                        if (reader.IsEmptyElement)
                        {
                            strings.Add((start, 0));
                        }
                    }
                    else if (reader.LocalName == "rPh" && !reader.IsEmptyElement)
                    {
                        phoneticDepth = reader.Depth;
                    }
                    else if (reader.LocalName == "t")
                    {
                        // Nesting would decode the same characters repeatedly.
                        if (inText)
                        {
                            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                        }

                        inText = !reader.IsEmptyElement;
                        textStart = shared.Text.Length;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && matches)
                {
                    if (reader.LocalName == "t")
                    {
                        inText = false;
                        shared.DecodeEscapes(textStart);
                    }
                    else if (reader.LocalName == "si")
                    {
                        inItem = false;
                        strings.Add((start, shared.Text.Length - start));
                    }
                }
                else if (inText)
                {
                    shared.AppendValue(reader);
                }
            }
        });

    // Formulas are neither evaluated nor read; only stored values and inline text are extracted.
    private static void ReadSheet(
        OfficePackage package,
        XmlReader reader,
        string shared,
        List<(int Start, int Length)> strings,
        TextOutput output,
        int maximumStoredChars)
    {
        TextOutput value = new(maximumStoredChars, ExtractionOutcome.InputLimitExceeded);
        string? type = null;
        bool inValue = false;
        bool rowHasValue = false;
        int phoneticDepth = -1;
        int textStart = 0;
        long yielded = 0;

        // Text still being read counts too, for alternatives inside a value.
        AlternativeContent alternatives = new(() => yielded + (inValue ? value.Text.Length - textStart : 0), () =>
        {
            int outputLength = output.Text.Length;
            int valueLength = value.Text.Length;
            bool hadValue = rowHasValue;
            return () =>
            {
                output.Text.Length = outputLength;
                value.Text.Length = Math.Min(valueLength, value.Text.Length);
                rowHasValue = hadValue;
            };
        });
        while (package.Read(reader))
        {
            if (phoneticDepth >= 0)
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == phoneticDepth)
                {
                    phoneticDepth = -1;
                }

                continue;
            }

            if (alternatives.TrySkip(package, reader))
            {
                continue;
            }

            bool matches = Spreadsheet.Contains(reader.NamespaceURI);
            if (reader.NodeType == XmlNodeType.Element && matches)
            {
                switch (reader.LocalName)
                {
                    case "row" when reader.IsEmptyElement:
                        output.Append('\n');
                        rowHasValue = false;
                        break;
                    case "c":
                        type = reader.GetAttribute("t");
                        value.Text.Clear();
                        break;
                    case "v" or "t":
                        // Nesting would decode the same characters repeatedly.
                        if (inValue)
                        {
                            throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                        }

                        inValue = !reader.IsEmptyElement;
                        textStart = value.Text.Length;
                        break;
                    case "rPh" when !reader.IsEmptyElement:
                        phoneticDepth = reader.Depth;
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && matches)
            {
                if (reader.LocalName is "v" or "t")
                {
                    inValue = false;
                    value.DecodeEscapes(textStart);
                    yielded += type == "s"
                        ? ReferencedLength(value.Text, strings)
                        : value.Text.Length - textStart;
                }
                else if (reader.LocalName == "c" && value.Text.Length != 0)
                {
                    if (rowHasValue)
                    {
                        output.Append('\t');
                    }

                    rowHasValue = true;
                    if (type != "s")
                    {
                        output.Append(value.Text, 0, value.Text.Length);
                    }
                    else if (int.TryParse(value.Text.ToString(), NumberStyles.None, CultureInfo.InvariantCulture,
                        out int index) && index < strings.Count)
                    {
                        output.Append(shared.AsSpan(strings[index].Start, strings[index].Length));
                    }
                    else
                    {
                        throw new OfficeRejectedException(ExtractionOutcome.InvalidContent);
                    }
                }
                else if (reader.LocalName == "row")
                {
                    output.Append('\n');
                    rowHasValue = false;
                }
            }
            else if (inValue)
            {
                value.AppendValue(reader);
            }
        }
    }

    // A shared-string cell yields the text it refers to, not the digits of its index. Anything that is not a short,
    // valid index counts as it stands, so that it is kept and rejected, and is not copied again for each value.
    private static int ReferencedLength(StringBuilder value, List<(int Start, int Length)> strings) =>
        value.Length <= 16
            && int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && index < strings.Count
            ? strings[index].Length
            : value.Length;

    /// <summary>
    /// Follows markup-compatibility blocks. Their branches repeat one another, so nothing after the first that yields
    /// text is read: a preferred choice may hold only markup that is not read, with the readable text in the fallback.
    /// </summary>
    private sealed class AlternativeContent(Func<long> yielded, Func<Action>? snapshot = null)
    {
        private readonly Stack<(long Yielded, Action? Rewind)> open = new();

        /// <summary>Consumes the current element, and returns true, if it is a branch that is not needed.</summary>
        public bool TrySkip(OfficePackage package, XmlReader reader)
        {
            if (reader.NamespaceURI != CompatibilityNamespace)
            {
                return false;
            }

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "AlternateContent")
            {
                open.Pop();
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "AlternateContent"
                && !reader.IsEmptyElement)
            {
                open.Push((yielded(), snapshot?.Invoke()));
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "Choice" or "Fallback"
                && open.TryPeek(out (long Yielded, Action? Rewind) start))
            {
                if (yielded() == start.Yielded)
                {
                    // Drop what an earlier branch without text left behind.
                    start.Rewind?.Invoke();
                    return false;
                }

                if (!reader.IsEmptyElement)
                {
                    int depth = reader.Depth;
                    while (package.Read(reader)
                        && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
                    {
                    }
                }

                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// A text buffer that rejects, before appending, text past its ceiling. Single separator characters are accepted
    /// and count at the next text or at the end, because a discarded alternative may remove them.
    /// </summary>
    private sealed class TextOutput(
        int maximumChars,
        ExtractionOutcome limitOutcome = ExtractionOutcome.OutputLimitExceeded)
    {
        public StringBuilder Text { get; } = new();

        /// <summary>Characters taken from the document, as opposed to inserted separators.</summary>
        public long ValueLength { get; private set; }

        public void Append(char value) => Text.Append(value);

        /// <summary>Appends a character of the document's text that is not held in a text element.</summary>
        public void AppendCharacter(char value)
        {
            Append(value);
            ValueLength++;
        }

        public void Append(string? value)
        {
            Require(value?.Length ?? 0);
            Text.Append(value);
        }

        public void Append(StringBuilder value, int start, int length)
        {
            Require(length);
            Text.Append(value, start, length);
        }

        public void Append(ReadOnlySpan<char> value)
        {
            Require(value.Length);
            Text.Append(value);
        }

        public void EndLine()
        {
            if (Text.Length != 0 && Text[^1] != '\n')
            {
                Append('\n');
            }
        }

        // SpreadsheetML writes some characters as _xHHHH_ and a literal underscore before "x" as _x005F_.
        public void DecodeEscapes(int start)
        {
            string value = Text.ToString(start, Text.Length - start);
            if (!value.Contains("_x", StringComparison.Ordinal))
            {
                return;
            }

            Text.Length = start;
            for (int index = 0; index < value.Length;)
            {
                if (TryReadEscape(value, index, out char first))
                {
                    // NUL and unpaired surrogates stay escaped, because extracted text must be valid Unicode.
                    if (first != '\0' && !char.IsSurrogate(first))
                    {
                        Text.Append(first);
                        index += 7;
                        continue;
                    }

                    if (TryReadEscape(value, index + 7, out char second) && char.IsSurrogatePair(first, second))
                    {
                        Text.Append(first).Append(second);
                        index += 14;
                        continue;
                    }
                }

                Text.Append(value[index++]);
            }
        }

        private static bool TryReadEscape(string value, int index, out char decoded)
        {
            decoded = default;
            if (index > value.Length - 7 || value[index] != '_' || value[index + 1] != 'x' || value[index + 6] != '_'
                || !ushort.TryParse(value.AsSpan(index + 2, 4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out ushort code))
            {
                return false;
            }

            decoded = (char)code;
            return true;
        }

        // Reads in chunks so that one large text node is not materialised before it is checked.
        public void AppendValue(XmlReader reader)
        {
            // Unexpected markup inside a text element has no value to read.
            if (reader.NodeType is not (XmlNodeType.Text or XmlNodeType.CDATA
                or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
            {
                return;
            }

            char[] buffer = ArrayPool<char>.Shared.Rent(4096);
            try
            {
                int read;
                while ((read = reader.ReadValueChunk(buffer, 0, buffer.Length)) != 0)
                {
                    Require(read);
                    Text.Append(buffer, 0, read);
                    ValueLength += read;
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer, clearArray: true);
            }
        }

        private void Require(int length)
        {
            // Nothing to add is not rejected for separators that may yet be discarded.
            if (length != 0 && length > maximumChars - Text.Length)
            {
                throw new OfficeRejectedException(limitOutcome);
            }
        }
    }
}

internal sealed record OfficeTextParseResult(ExtractionOutcome Outcome, string? Text)
{
    public static OfficeTextParseResult Success(string text) =>
        new(ExtractionOutcome.Succeeded, text);

    public static OfficeTextParseResult Reject(ExtractionOutcome outcome) =>
        new(outcome, null);
}
