using System.Globalization;
using System.Text;
using LocalFileIntelligence.Application.Extraction;
using LocalFileIntelligence.PdfParsing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace LocalFileIntelligence.IntegrationTests;

// Every document is generated here. Hang, stack-exhaustion and decompression-bomb inputs are deliberately
// absent: they cannot be contained in the test process and belong to the isolated worker's tests.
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

    private static string Content(string text)
    {
        string operators = $"BT /F1 12 Tf 72 720 Td ({text}) Tj ET";
        return $"<< /Length {operators.Length} >>\nstream\n{operators}\nendstream";
    }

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
        return Encoding.ASCII.GetBytes(pdf.ToString());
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
