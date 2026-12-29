using System.Globalization;
using System.IO.Compression;
using System.Text;
using LocalFileIntelligence.Application.Extraction;
using LocalFileIntelligence.PdfParsing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace LocalFileIntelligence.IntegrationTests;

// Every document is generated here. Hang, stack-exhaustion and decompression-bomb inputs are deliberately
// absent (nesting is only tested just past the parser's own limit): they cannot be contained in the test process and belong to the isolated worker's tests.
public sealed class PdfTextParserTests
{
    private const string Catalog = "<< /Type /Catalog /Pages 2 0 R >>";
    private const string Font = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    // Standard security handler revision 2 entries. The second /U value authenticates the empty password
    // for this /O, /P and /ID; the first authenticates nothing the parser is able to supply.
    private const string UnknownPasswordU = "3333333333333333333333333333333333333333333333333333333333333333";
    private const string EmptyPasswordU = "1CAC337202AC554E0B4E82D370E9A6D416946827AD6C190F1B25B8C5571C05CF";

    [Fact]
    public async Task ValidPdfExtractsItsTextLayer()
    {
        PdfTextParseResult result = await ParseAsync(Document("Hello synthetic PDF"));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("Hello synthetic PDF", result.Text);
    }

    [Fact]
    public async Task PagesAreJoinedInOrderAndPagesWithoutTextAreSkipped()
    {
        PdfTextParseResult result = await ParseAsync(Document("first", null, "second"));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("first\nsecond", result.Text);
    }

    [Fact]
    public async Task PageWithoutATextLayerSucceedsEmptyBecauseThereIsNoOcr()
    {
        PdfTextParseResult result = await ParseAsync(Document([null]));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal(string.Empty, result.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a PDF document")]
    [InlineData("%PDF-1.4\n")]
    public async Task MalformedInputIsInvalidWithoutText(string content)
    {
        PdfTextParseResult result = await ParseAsync(Encoding.ASCII.GetBytes(content));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Fact]
    public async Task TextUsingAnUndeclaredFontIsInvalid()
    {
        byte[] bytes = Encoding.ASCII.GetBytes(
            Encoding.ASCII.GetString(Document("Hello")).Replace("/F1 12 Tf", "/F9 12 Tf", StringComparison.Ordinal));

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("", "/G gs")]
    [InlineData(" /Pattern << /P << >> >>", "")]
    public async Task MalformedGraphicsResourcesAreInvalid(string resources, string operators)
    {
        byte[] bytes = Build(
            Catalog,
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R "
                + $"/Resources << /Font << /F1 4 0 R >>{resources} >> >>",
            Font,
            Stream($"{operators} BT /F1 12 Tf 72 720 Td (text) Tj ET"));

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Fact]
    public async Task NestingBeyondTheStackDepthLimitIsInvalid()
    {
        byte[] bytes = Build(
            Catalog,
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            Page(5, extra: $" /Nested {new string('[', 300)}{new string(']', 300)}"),
            Font,
            Content("text"));

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Fact]
    public async Task EveryTruncationIsEitherInvalidOrStillCompletelyReadable()
    {
        byte[] document = Document("first", "second");

        for (int length = 0; length < document.Length; length++)
        {
            PdfTextParseResult result = await ParseAsync(document[..length]);

            if (result.Outcome == ExtractionOutcome.Succeeded)
            {
                Assert.Equal("first\nsecond", result.Text);
            }
            else
            {
                Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
            }
        }
    }

    [Theory]
    [InlineData("/FlateDecode")]
    [InlineData("[/ASCIIHexDecode /FlateDecode]")]
    public async Task IntactCompressedPagesAreExtracted(string filter)
    {
        byte[] data = Compress("compressed text");
        if (filter.Contains("ASCIIHex", StringComparison.Ordinal))
        {
            data = Encoding.ASCII.GetBytes(Convert.ToHexString(data) + ">");
        }

        PdfTextParseResult result = await ParseAsync(TwoPages(filter, data));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("first\ncompressed text", result.Text);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("body")]
    [InlineData("checksum")]
    [InlineData("half")]
    [InlineData("trailer")]
    [InlineData("empty")]
    [InlineData("unfinished-block")]
    public async Task DamagedCompressedPageRejectsTheWholeDocument(string damage)
    {
        byte[] data = Compress(string.Join(' ', Enumerable.Range(0, 200)));
        switch (damage)
        {
            case "garbage":
                data = Encoding.ASCII.GetBytes("abcdefgh");
                break;
            case "body":
                data[data.Length / 2] ^= 0xFF;
                break;
            case "checksum":
                data[^1] ^= 0xFF;
                break;
            case "half":
                data = data[..(data.Length / 2)];
                break;
            case "trailer":
                data = data[..^4];
                break;
            case "unfinished-block":
                data = [0x78, 0x9C, 0x00, 0x00, 0x00, 0x01];
                break;
            default:
                data = [];
                break;
        }

        PdfTextParseResult result = await ParseAsync(TwoPages("/FlateDecode", data));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("/BogusDecode")]
    [InlineData("/LZWDecode")]
    [InlineData("/RunLengthDecode")]
    [InlineData("/ASCII85Decode")]
    [InlineData("/ASCIIHexDecode")]
    [InlineData("[/FlateDecode /ASCIIHexDecode]")]
    public async Task UnknownOrUnverifiableFiltersAreInvalid(string filter)
    {
        PdfTextParseResult result = await ParseAsync(TwoPages(filter, Encoding.ASCII.GetBytes("abcdefgh")));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("/Predictor 12 /Columns -1")]
    [InlineData("/Predictor 12 /Columns 1000")]
    [InlineData("/Predictor 7")]
    [InlineData("/Predictor 12 /Columns 3 0 R")]
    public async Task UnusablePredictorRejectsTheWholeDocument(string parameters)
    {
        PdfTextParseResult result = await ParseAsync(
            TwoPages($"/FlateDecode /DecodeParms << {parameters} >>", Compress("second")));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("/FlateDecode /DecodeParms [<< /Predictor 2 >>]")]
    [InlineData("[/FlateDecode] /DecodeParms << /Predictor 2 >>")]
    [InlineData("8 0 R /DecodeParms << /Predictor 2 >>")]
    public async Task IgnoredDecodeParameterShapesAreRejected(string filter)
    {
        byte[] bytes = Build(
            Catalog,
            "<< /Type /Pages /Kids [4 0 R 6 0 R] /Count 2 >>",
            Font,
            Page(5, font: 3),
            Content("first"),
            Page(7, font: 3),
            Stream(Encoding.Latin1.GetString(Compress("second")), $" /Filter {filter}"),
            "/FlateDecode");

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("/FlateDecode /DP << /Predictor 2 /Columns 40 >> /DecodeParms << /Predictor 1 >>")]
    [InlineData("[/FlateDecode] /DP [<< /Predictor 2 /Columns 40 >>] /DecodeParms [<< /Predictor 1 >>]")]
    public async Task AbbreviatedDecodeParametersTakePrecedence(string filter)
    {
        byte[] content = Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 720 Td (predicted) Tj ET");
        Assert.Equal(40, content.Length);
        byte[] encoded = new byte[content.Length];
        encoded[0] = content[0];
        for (int index = 1; index < content.Length; index++)
        {
            encoded[index] = unchecked((byte)(content[index] - content[index - 1]));
        }

        PdfTextParseResult result = await ParseAsync(TwoPages(filter, Deflate(encoded)));

        Assert.Equal("first\npredicted", result.Text);
    }

    [Fact]
    public async Task CompressedPageWithAPngPredictorIsExtracted()
    {
        // One PNG row per byte with the "none" tag.
        byte[] rows = [.. Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 720 Td (predicted) Tj ET")
            .SelectMany(value => new byte[] { 0, value })];

        PdfTextParseResult result = await ParseAsync(
            TwoPages("/FlateDecode /DecodeParms << /Predictor 12 >>", Deflate(rows)));

        Assert.Equal("first\npredicted", result.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4097)]
    public async Task InvalidPngPredictorTagRejectsTheWholeDocument(int invalidTagOffset)
    {
        byte[] content = Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 720 Td (predicted) Tj ET".PadRight(8192));
        byte[] rows = new byte[8194];
        content.AsSpan(0, 4096).CopyTo(rows.AsSpan(1));
        content.AsSpan(4096, 4096).CopyTo(rows.AsSpan(4098));
        rows[invalidTagOffset] = 5;

        PdfTextParseResult result = await ParseAsync(
            TwoPages("/FlateDecode /DecodeParms << /Predictor 12 /Columns 4096 >>", Deflate(rows)));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Fact]
    public async Task PngPredictorRowsCanCrossInflationBufferBoundaries()
    {
        byte[] content = Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 720 Td (predicted) Tj ET".PadRight(8192));
        byte[] rows = new byte[8194];
        content.AsSpan(0, 4096).CopyTo(rows.AsSpan(1));
        content.AsSpan(4096, 4096).CopyTo(rows.AsSpan(4098));

        PdfTextParseResult result = await ParseAsync(
            TwoPages("/FlateDecode /DecodeParms << /Predictor 12 /Columns 4096 >>", Deflate(rows)));

        Assert.Equal("first\npredicted", result.Text);
    }

    [Fact]
    public async Task AllValidPngPredictorTagsAreAccepted()
    {
        byte[] content = Encoding.ASCII.GetBytes("     BT /F1 12 Tf 72 720 Td (predicted) Tj ET");
        byte[] rows = [.. content.SelectMany(value => new byte[] { 0, value })];
        for (int tag = 1; tag <= 4; tag++)
        {
            rows[tag * 2] = (byte)tag;
            rows[(tag * 2) + 1] = tag == 1 ? (byte)32 : tag == 3 ? (byte)16 : (byte)0;
        }

        PdfTextParseResult result = await ParseAsync(
            TwoPages("/FlateDecode /DecodeParms << /Predictor 12 >>", Deflate(rows)));

        Assert.Equal("first\npredicted", result.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnfinishedContentRejectsTheWholeDocument(bool compressed)
    {
        byte[] data = Encoding.ASCII.GetBytes("BT /F1 12 Tf 72 720 Td (second) Tj ET BT /F1 12 Tf (lost");

        PdfTextParseResult result = await ParseAsync(compressed
            ? TwoPages("/FlateDecode", Deflate(data))
            : Build(
                Catalog,
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                Page(5),
                Font,
                Stream(Encoding.ASCII.GetString(data))));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("ET BT /F1 12 Tf (unfinished", false)]
    [InlineData("ET BT /F1 12 Tf (unfinished", true)]
    [InlineData("BT /F1 12 Tf (nested) Tj ET ET", false)]
    [InlineData("BT /F1 12 Tf (nested) Tj ET ET", true)]
    public async Task MisorderedTextObjectsRejectTheWholeDocument(string suffix, bool compressed)
    {
        byte[] data = Encoding.ASCII.GetBytes($"BT /F1 12 Tf 72 720 Td (second) Tj ET {suffix}");

        PdfTextParseResult result = await ParseAsync(compressed
            ? TwoPages("/FlateDecode", Deflate(data))
            : Build(
                Catalog,
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                Page(5),
                Font,
                Stream(Encoding.ASCII.GetString(data))));

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData("/FlateDecode")]
    [InlineData("/LZWDecode")]
    public async Task DamagedCharacterMapIsNotSilentlyIgnored(string filter)
    {
        byte[] bytes = Build(
            Catalog,
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            Page(5),
            "<< /Type /Font /Subtype /TrueType /BaseFont /Synthetic /FirstChar 65 /LastChar 65 /Widths [500]"
                + " /FontDescriptor 7 0 R /ToUnicode 6 0 R >>",
            Content("AAA"),
            Stream("abcdefgh", $" /Filter {filter}"),
            "<< /Type /FontDescriptor /FontName /Synthetic /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0"
                + " /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 >>");

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task DamagedCharacterMapTakesPrecedenceOverOutputLimit(int maximumOutputChars)
    {
        byte[] bytes = Build(
            Catalog,
            "<< /Type /Pages /Kids [3 0 R 8 0 R] /Count 2 >>",
            Page(5),
            "<< /Type /Font /Subtype /TrueType /BaseFont /Synthetic /FirstChar 65 /LastChar 65 /Widths [500]"
                + " /FontDescriptor 7 0 R /ToUnicode 6 0 R >>",
            Content("AAA"),
            Stream("abcdefgh", " /Filter /FlateDecode"),
            "<< /Type /FontDescriptor /FontName /Synthetic /Flags 32 /FontBBox [0 0 1000 1000] /ItalicAngle 0"
                + " /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 >>",
            Page(9, font: 10),
            Content("later text"),
            Font);

        PdfTextParseResult result = await ParseAsync(bytes, maximumOutputChars: maximumOutputChars);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent), result);
    }

    [Fact]
    public async Task ImagesAreNeitherDecodedNorAReasonToRejectTheText()
    {
        byte[] bytes = Build(
            Catalog,
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R "
                + "/Resources << /Font << /F1 4 0 R >> /XObject << /Im1 6 0 R >> >> >>",
            Font,
            Stream("q /Im1 Do Q BT /F1 12 Tf 72 720 Td (caption) Tj ET"),
            Stream("not a JPEG", " /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray"
                + " /BitsPerComponent 8 /Filter /DCTDecode"));

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal("caption", result.Text);
    }

    [Fact]
    public async Task PdfRequiringAnUnknownPasswordIsProtected()
    {
        byte[] bytes = EncryptedDocument(UnknownPasswordU);
        Assert.Throws<PdfDocumentEncryptedException>(() => PdfDocument.Open(bytes));

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.ProtectedContent), result);
    }

    [Fact]
    public async Task EncryptedPdfThatOpensWithAnEmptyPasswordIsStillProtected()
    {
        byte[] bytes = EncryptedDocument(EmptyPasswordU);
        using (PdfDocument document = PdfDocument.Open(bytes))
        {
            Assert.True(document.IsEncrypted);
        }

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.ProtectedContent), result);
    }

    [Fact]
    public async Task InputCeilingIsInclusive()
    {
        byte[] bytes = Document("bounded");

        PdfTextParseResult accepted = await ParseAsync(bytes, maximumInputBytes: bytes.Length);
        PdfTextParseResult rejected = await ParseAsync(bytes, maximumInputBytes: bytes.Length - 1);

        Assert.Equal("bounded", accepted.Text);
        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InputLimitExceeded), rejected);
    }

    [Fact]
    public async Task LargePdfOverTheDefaultInputCeilingIsRejected()
    {
        byte[] bytes = new byte[ExtractionBudget.Default.MaxInputBytes + 1];
        Document("large").CopyTo(bytes, 0);

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.InputLimitExceeded), result);
    }

    [Fact]
    public async Task OutputCeilingCountsPageSeparatorsAndNeverReturnsPartialText()
    {
        byte[] bytes = Document("abc", "def");

        PdfTextParseResult accepted = await ParseAsync(bytes, maximumOutputChars: 7);
        PdfTextParseResult rejected = await ParseAsync(bytes, maximumOutputChars: 6);

        Assert.Equal("abc\ndef", accepted.Text);
        Assert.Equal(PdfTextParseResult.Reject(ExtractionOutcome.OutputLimitExceeded), rejected);
    }

    [Fact]
    public async Task ManyPagePdfWithinBudgetIsExtractedCompletely()
    {
        string[] pages = [.. Enumerable.Range(1, 500).Select(number => $"page {number}")];

        PdfTextParseResult result = await ParseAsync(Document(pages));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal(string.Join('\n', pages), result.Text);
    }

    [Fact]
    public async Task LinksAndScriptActionsAreNotSurfaced()
    {
        byte[] bytes = Build(
            "<< /Type /Catalog /Pages 2 0 R /OpenAction << /S /JavaScript /JS (app.alert\\('synthetic-script'\\)) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            Page(contents: 5, extra: " /Annots [6 0 R]"),
            Font,
            Content("visible text"),
            "<< /Type /Annot /Subtype /Link /Rect [0 0 612 792] /A << /S /URI /URI (https://example.invalid/synthetic) >> >>");

        PdfTextParseResult result = await ParseAsync(bytes);

        Assert.Equal("visible text", result.Text);
    }

    [Fact]
    public async Task PreCancelledRequestDoesNotReadTheSource()
    {
        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();
        await using MemoryStream stream = new(Document("cancelled"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PdfTextParser.ParseAsync(stream, ExtractionBudget.Default, cancellation.Token).AsTask());

        Assert.Equal(0, stream.Position);
    }

    [Fact]
    public async Task CancellationDuringTheReadPreventsParsing()
    {
        using CancellationTokenSource cancellation = new();
        await using CancellingStream stream = new(Document("cancelled"), cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PdfTextParser.ParseAsync(stream, ExtractionBudget.Default, cancellation.Token).AsTask());
    }

    [Fact]
    public async Task CancellationDuringOverLimitProbeTakesPrecedence()
    {
        using CancellationTokenSource cancellation = new();
        await using CancellingStream stream = new(Document("cancelled"), cancellation);
        ExtractionBudget budget = new(2, ExtractionBudget.Default.MaxOutputChars, ExtractionBudget.Default.Timeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PdfTextParser.ParseAsync(stream, budget, cancellation.Token).AsTask());
    }

    // A regression tripwire only. It does not prove network denial, which the worker host has to enforce.
    [Fact]
    public void ParserAssembliesDoNotReferenceNetworkingAssemblies()
    {
        string[] assemblies = Directory.GetFiles(AppContext.BaseDirectory, "UglyToad.PdfPig*.dll");
        Assert.NotEmpty(assemblies);

        Assert.All(assemblies, path => Assert.DoesNotContain(
            System.Reflection.Assembly.LoadFrom(path).GetReferencedAssemblies(),
            reference => reference.Name!.StartsWith("System.Net", StringComparison.Ordinal)));
    }

    private static async Task<PdfTextParseResult> ParseAsync(
        byte[] bytes,
        int? maximumInputBytes = null,
        int? maximumOutputChars = null)
    {
        await using MemoryStream stream = new(bytes, writable: false);
        return await PdfTextParser.ParseAsync(
            stream,
            new ExtractionBudget(
                maximumInputBytes ?? ExtractionBudget.Default.MaxInputBytes,
                maximumOutputChars ?? ExtractionBudget.Default.MaxOutputChars,
                ExtractionBudget.Default.Timeout),
            CancellationToken.None);
    }

    /// <summary>Builds one page per entry; a null entry is a page with no content stream.</summary>
    private static byte[] Document(params string?[] pages)
    {
        // Objects 1-3 are the catalog, page tree and font; each page then takes a page and a content object.
        List<string> objects =
        [
            Catalog,
            $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, index) => $"{4 + (index * 2)} 0 R"))}] /Count {pages.Length} >>",
            Font,
        ];
        for (int index = 0; index < pages.Length; index++)
        {
            string? text = pages[index];
            objects.Add(Page(text is null ? null : 5 + (index * 2), font: 3));
            objects.Add(text is null ? "null" : Content(text));
        }

        return Build([.. objects]);
    }

    private static byte[] EncryptedDocument(string userEntry) =>
        Build(
            [Catalog, "<< /Type /Pages /Kids [] /Count 0 >>",
                $"<< /Filter /Standard /V 1 /R 2 /O <{new string('1', 64)}> /U <{userEntry}> /P -4 >>"],
            $" /Encrypt 3 0 R /ID [<{new string('2', 32)}> <{new string('2', 32)}>]");

    private static string Page(int? contents, int font = 4, string extra = "") =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {font} 0 R >> >>"
        + (contents is null ? string.Empty : $" /Contents {contents} 0 R")
        + extra + " >>";

    private static string Content(string text) => Stream($"BT /F1 12 Tf 72 720 Td ({text}) Tj ET");

    private static string Stream(string data, string entries = "") =>
        $"<< /Length {data.Length}{entries} >>\nstream\n{data}\nendstream";

    private static byte[] Compress(string text) =>
        Deflate(Encoding.ASCII.GetBytes($"BT /F1 12 Tf 72 720 Td ({text}) Tj ET"));

    private static byte[] Deflate(byte[] data)
    {
        using MemoryStream output = new();
        using (ZLibStream compressor = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            compressor.Write(data);
        }

        return output.ToArray();
    }

    // Latin-1 maps each byte to one character, so binary stream data survives the text-based builder.
    private static byte[] TwoPages(string filter, byte[] secondPage) =>
        Build(
            Catalog,
            "<< /Type /Pages /Kids [4 0 R 6 0 R] /Count 2 >>",
            Font,
            Page(5, font: 3),
            Content("first"),
            Page(7, font: 3),
            Stream(Encoding.Latin1.GetString(secondPage), $" /Filter {filter}"));

    private static byte[] Build(params string[] objects) => Build(objects, string.Empty);

    private static byte[] Build(string[] objects, string trailerEntries)
    {
        StringBuilder pdf = new("%PDF-1.4\n");
        List<int> offsets = [];
        for (int index = 0; index < objects.Length; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }

        int crossReference = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        pdf.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R{trailerEntries} >>\nstartxref\n{crossReference}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString());
    }

    private sealed class CancellingStream(byte[] bytes, CancellationTokenSource cancellation) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            await cancellation.CancelAsync();
            return read;
        }
    }
}
