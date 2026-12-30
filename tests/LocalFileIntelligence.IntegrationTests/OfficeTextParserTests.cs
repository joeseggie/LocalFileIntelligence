using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using LocalFileIntelligence.Application.Extraction;
using LocalFileIntelligence.OfficeParsing;

namespace LocalFileIntelligence.IntegrationTests;

// Every package is generated here; no document is read from disk.
public sealed class OfficeTextParserTests
{
    private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string TransitionalRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string StrictRelationships = "http://purl.oclc.org/ooxml/officeDocument/relationships";
    private const string Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Slide = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Compatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const string WordContent = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    private const string SheetContent = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
    private const string SlideContent = "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml";

    [Fact]
    public async Task ExtractsDocumentBodyAndVisibleAuxiliaryPartsOnly()
    {
        Dictionary<string, string> parts = Document(
            "<w:p><w:pPr><w:tabs><w:tab w:val=\"left\"/></w:tabs></w:pPr><w:r><w:t>Quarterly</w:t><w:tab/>"
            + "<w:t xml:space=\"preserve\">report </w:t><w:noBreakHyphen/><w:br/><w:t>caf\u00e9 \U0001F600</w:t></w:r></w:p>"
            + "<w:p><w:r><w:instrText>DDEAUTO cmd</w:instrText><w:delText>removed</w:delText></w:r>"
            + "<w:del><w:r><w:t>deleted</w:t></w:r></w:del><w:moveFrom><w:r><w:t>moved</w:t></w:r></w:moveFrom></w:p>"
            + $"<mc:AlternateContent xmlns:mc=\"{Compatibility}\"><mc:Choice Requires=\"x\"><w:p><w:r><w:t>boxed</w:t></w:r></w:p>"
            + "</mc:Choice><mc:Fallback><w:p><w:r><w:t>boxed</w:t></w:r></w:p></mc:Fallback></mc:AlternateContent>");
        parts["word/_rels/document.xml.rels"] = Relationships(
            ("r1", "footnotes", "footnotes.xml"), ("r2", "header", "/word/header1.xml"), ("r3", "comments", "comments.xml"));
        parts["word/footnotes.xml"] = $"<w:footnotes xmlns:w=\"{Word}\"><w:footnote><w:p><w:r><w:t>note</w:t></w:r></w:p></w:footnote></w:footnotes>";
        parts["word/header1.xml"] = $"<w:hdr xmlns:w=\"{Word}\"><w:p><w:r><w:t>heading</w:t></w:r></w:p></w:hdr>";
        parts["word/comments.xml"] = "not xml, and never read";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("Quarterly\treport -\ncaf\u00e9 \U0001F600\n\nboxed\nheading\nnote\n", result.Text);
    }

    [Fact]
    public async Task ExtractsSheetsInWorkbookOrderWithoutFormulas()
    {
        Dictionary<string, string> parts = Workbook(
            "<row><c t=\"s\"><v>1</v></c><c><f>HYPERLINK(\"http://example.invalid\")</f><v>42</v></c><c/>"
            + "<c t=\"inlineStr\"><is><t>in</t><r><t>line</t></r><rPh><t>phonetic</t></rPh></is></c></row>"
            + "<row><c t=\"str\"><f>A1</f><v>cached</v></c><c><f>NOW()</f></c></row>");
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si/><si><r><t>sha</t></r><r><t>red</t></r><rPh><t>x</t></rPh></si></sst>";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("Second\nshared\t42\tinline\ncached\nFirst\nlast\n", result.Text);
    }

    [Fact]
    public async Task PreservesEmptySpreadsheetRows()
    {
        Dictionary<string, string> parts = Workbook(
            "<row/><row></row><row><c t=\"str\"><v>a_x000A_</v></c></row><row/>"
            + "<row><c t=\"str\"><v>b</v></c></row>");
        const string expected = "Second\n\n\na\n\n\nb\nFirst\nlast\n";
        byte[] package = Package(parts);

        OfficeTextParseResult result = await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length, TimeSpan.FromSeconds(1)));

        Assert.Equal(expected, result.Text);
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length - 1, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task ExtractsSlidesInPresentationOrder()
    {
        OfficeTextParseResult result = await ParseAsync(Package(Deck()), ExtractionFormat.PowerPointOpenXml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("opening\nline\nclosing\n", result.Text);
    }

    [Theory]
    [InlineData(ExtractionFormat.WordOpenXml)]
    [InlineData(ExtractionFormat.PowerPointOpenXml)]
    public async Task EquivalentEmptyParagraphsProduceTheSameText(ExtractionFormat format)
    {
        Dictionary<string, string> selfClosing;
        Dictionary<string, string> explicitClosing;
        if (format == ExtractionFormat.WordOpenXml)
        {
            selfClosing = Document("<w:p><w:r><w:t>before</w:t></w:r></w:p><w:p/><w:p><w:r><w:t>after</w:t></w:r></w:p>");
            explicitClosing = Document("<w:p><w:r><w:t>before</w:t></w:r></w:p><w:p></w:p><w:p><w:r><w:t>after</w:t></w:r></w:p>");
        }
        else
        {
            selfClosing = Deck();
            explicitClosing = Deck();
            selfClosing["ppt/slides/slide2.xml"] = SlideXml("<a:p><a:r><a:t>before</a:t></a:r></a:p><a:p/><a:p><a:r><a:t>after</a:t></a:r></a:p>");
            explicitClosing["ppt/slides/slide2.xml"] = SlideXml("<a:p><a:r><a:t>before</a:t></a:r></a:p><a:p></a:p><a:p><a:r><a:t>after</a:t></a:r></a:p>");
        }

        byte[] package = Package(selfClosing);
        OfficeTextParseResult expected = await ParseAsync(Package(explicitClosing), format);
        OfficeTextParseResult actual = await ParseAsync(package, format);

        Assert.Equal(ExtractionOutcome.Succeeded, expected.Outcome);
        Assert.Equal(format == ExtractionFormat.WordOpenXml ? "before\n\nafter\n" : "before\n\nafter\nclosing\n", expected.Text);
        Assert.Equal(ExtractionOutcome.Succeeded, actual.Outcome);
        Assert.Equal(expected.Text, actual.Text);
        int length = expected.Text!.Length;
        Assert.Equal(expected.Text, (await ParseAsync(package, format,
            new ExtractionBudget(1 << 20, length, TimeSpan.FromSeconds(1)))).Text);
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(package, format,
            new ExtractionBudget(1 << 20, length - 1, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task ReadsFallbackTextWhenThePreferredChoiceHasNone()
    {
        Dictionary<string, string> parts = Document(
            $"<w:p><w:r><w:t>hi </w:t><mc:AlternateContent xmlns:mc=\"{Compatibility}\"><mc:Choice Requires=\"x\">"
            + "<x:symEx xmlns:x=\"urn:synthetic\"/></mc:Choice><mc:Fallback><w:t>\U0001F600</w:t></mc:Fallback>"
            + "</mc:AlternateContent></w:r></w:p>");

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal("hi \U0001F600\n", result.Text);
    }

    [Fact]
    public async Task DiscardsSeparatorsFromAlternativesWithoutText()
    {
        Dictionary<string, string> parts = Document(
            $"<w:p><mc:AlternateContent xmlns:mc=\"{Compatibility}\"><mc:Choice Requires=\"x\"><w:r><w:br/></w:r></mc:Choice>"
            + "<mc:Fallback><w:r><w:t>hello</w:t></w:r></mc:Fallback></mc:AlternateContent></w:p>");

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal("hello\n", result.Text);
    }

    [Theory]
    [InlineData(ExtractionFormat.ExcelOpenXml, "xl/workbook.xml", "Second\nFirst\nlast\n")]
    [InlineData(ExtractionFormat.PowerPointOpenXml, "ppt/presentation.xml", "opening\nline\nclosing\n")]
    public async Task ReadsOneAlternativeOfSheetAndSlideReferences(ExtractionFormat format, string part, string expected)
    {
        Dictionary<string, string> parts = format == ExtractionFormat.ExcelOpenXml ? Workbook(string.Empty) : Deck();
        parts[part] = Regex.Replace(parts[part], "<(?:p:sldId|sheet) [^>]*/>",
            match => Alternatives(match.Value, match.Value));

        OfficeTextParseResult result = await ParseAsync(Package(parts), format);

        Assert.Equal(expected, result.Text);
    }

    [Theory]
    [InlineData("<si><t>one</t></si>", "<si><t>other</t></si>", "one")]
    [InlineData("<si><phoneticPr/></si>", "<si><t>one</t></si>", "one")]
    public async Task KeepsSharedStringIndicesAcrossAlternativeItems(string choice, string fallback, string first)
    {
        Dictionary<string, string> parts = Workbook("<row><c t=\"s\"><v>0</v></c><c t=\"s\"><v>1</v></c></row>");
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\">{Alternatives(choice, fallback)}<si>"
            + Alternatives("<t>two</t>", "<t>other</t>") + "</si></sst>";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml);

        Assert.Equal($"Second\n{first}\ttwo\nFirst\nlast\n", result.Text);
    }

    [Fact]
    public async Task ReadsOneAlternativeOfSpreadsheetCellsAndValues()
    {
        Dictionary<string, string> parts = Workbook(
            "<row>" + Alternatives("<c t=\"str\"><v>a</v></c>", "<c t=\"str\"><v>other</v></c>")
            + Alternatives("<c/>", "<c t=\"str\"><v>b</v></c>")
            + "<c t=\"str\">" + Alternatives("<v>c</v>", "<v>other</v>") + "</c></row>");

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml);

        Assert.Equal("Second\na\tb\tc\nFirst\nlast\n", result.Text);
    }

    [Theory]
    [InlineData("<c t=\"s\"><v>0</v></c>", "<c t=\"str\"><v>b</v></c>", "")]
    [InlineData("<row><c t=\"s\"><v>0</v></c></row>", "<row><c t=\"str\"><v>b</v></c></row>", "row")]
    [InlineData("<v>0</v>", "<v>1</v>", "cell")]
    public async Task ReadsFallbackWhenTheChoiceRefersToAnEmptySharedString(string choice, string fallback, string shape)
    {
        // Enough discarded cells that their tabs alone would exceed the budget.
        string alternatives = Alternatives(
            shape.Length == 0 ? string.Concat(Enumerable.Repeat(choice, 32)) : choice, fallback);
        string rows = shape switch
        {
            "row" => alternatives,
            "cell" => $"<row><c t=\"str\"><v>a</v></c><c t=\"s\">{alternatives}</c></row>",
            _ => $"<row><c t=\"str\"><v>a</v></c>{alternatives}</row>",
        };
        Dictionary<string, string> parts = Workbook(rows);
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si/><si><t>b</t></si></sst>";
        string expected = $"Second\n{(shape == "row" ? "b" : "a\tb")}\nFirst\nlast\n";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length, TimeSpan.FromSeconds(1)));

        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public async Task ReadsAChoiceHoldingOnlyANoBreakHyphen()
    {
        Dictionary<string, string> parts = Document(
            $"<w:p><w:r>{Alternatives("<w:noBreakHyphen/>", "<w:t>other</w:t>")}</w:r></w:p>");

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal("-\n", result.Text);
    }

    [Fact]
    public async Task ChargesOnlyKeptSeparatorsAgainstTheOutputBudget()
    {
        const string Separators = "<w:r><w:br/><w:tab/><w:br/><w:br/><w:br/><w:br/><w:br/></w:r>";
        ExtractionBudget budget = new(1 << 20, "hello\n".Length, TimeSpan.FromSeconds(1));

        OfficeTextParseResult discarded = await ParseAsync(Package(Document(
            $"<w:p>{Alternatives(Separators, "<w:r><w:t>hello</w:t></w:r>")}</w:p>")),
            ExtractionFormat.WordOpenXml, budget);

        Assert.Equal("hello\n", discarded.Text);
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(
            Package(Document($"<w:p>{Separators}</w:p>")), ExtractionFormat.WordOpenXml, budget));
    }

    [Theory]
    [InlineData("<row><c t=\"str\"><v><v>a</v></v></c></row>", "<si/>")]
    [InlineData("", "<si><t><t>a</t></t></si>")]
    public async Task RejectsNestedTextValues(string rows, string items)
    {
        Dictionary<string, string> parts = Workbook(rows);
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\">{items}</sst>";

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml));
    }

    [Fact]
    public async Task SeparatesTextBoxParagraphsFromTheSurroundingParagraph()
    {
        Dictionary<string, string> parts = Document(
            "<w:p><w:r><w:t>before</w:t></w:r><w:r><w:txbxContent><w:p><w:r><w:t>box</w:t></w:r></w:p>"
            + "</w:txbxContent></w:r><w:r><w:t>after</w:t></w:r></w:p>");

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal("before\nbox\nafter\n", result.Text);
    }

    [Fact]
    public async Task DecodesSpreadsheetStringEscapes()
    {
        Dictionary<string, string> parts = Workbook(
            "<row><c t=\"inlineStr\"><is><t>_x005F_x0041_</t></is></c><c t=\"s\"><v>0</v></c>"
            + "<c t=\"str\"><v>_xD83D__xDE00_ _x0000_ _xD800_</v></c></row>");
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si><t>a_x0009_b</t></si></sst>";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml);

        Assert.Equal("Second\n_x0041_\ta\tb\t\U0001F600 _x0000_ _xD800_\nFirst\nlast\n", result.Text);
    }

    [Fact]
    public async Task UnusedSharedStringsDoNotConsumeTheOutputBudget()
    {
        Dictionary<string, string> parts = Workbook("<row><c t=\"s\"><v>1</v></c></row>");
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si><t>{new string('a', 10_000)}</t></si>"
            + "<si><t>short</t></si></sst>";
        const string expected = "Second\nshort\nFirst\nlast\n";
        byte[] package = Package(parts);

        OfficeTextParseResult result = await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length, TimeSpan.FromSeconds(1)));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal(expected, result.Text);
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length - 1, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task ExtractsRepeatedSharedStringsWithLargeUnusedTail()
    {
        const int count = 4_000;
        string repeated = string.Concat(Enumerable.Repeat("<c t=\"s\"><v>0</v></c>", count));
        Dictionary<string, string> parts = Workbook(
            $"<row>{repeated}<c t=\"s\"><v>2</v></c><c t=\"s\"><v>0</v></c></row>");
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si><t>a_x0042_</t></si>"
            + $"<si><t>{new string('z', 1_000_000)}</t></si><si><t>last</t></si></sst>";
        string expected = "Second\n" + string.Concat(Enumerable.Repeat("aB\t", count))
            + "last\taB\nFirst\nlast\n";
        byte[] package = Package(parts);

        OfficeTextParseResult result = await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length, TimeSpan.FromSeconds(1)));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal(expected, result.Text);
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length - 1, TimeSpan.FromSeconds(1))));
    }

    [Theory]
    [InlineData("s")]
    [InlineData("inlineStr")]
    [InlineData("str")]
    public async Task AppliesOutputLimitAfterDecodingSpreadsheetStrings(string type)
    {
        string encoded = string.Concat(Enumerable.Repeat("_x0041_", 30)) + "_x005F_x0041__xD83D__xDE00_";
        string decoded = new string('A', 30) + "_x0041_\U0001F600";
        string cell = type switch
        {
            "s" => "<c t=\"s\"><v>1</v></c><c t=\"s\"><v>2</v></c>",
            "inlineStr" => $"<c t=\"inlineStr\"><is><t>{encoded}</t></is></c>",
            _ => $"<c t=\"str\"><v>{encoded}</v></c>",
        };
        Dictionary<string, string> parts = Workbook($"<row>{cell}</row>");
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si><t>unused</t></si>"
            + $"<si><t>{encoded}</t></si><si><t>after</t></si></sst>";
        string expected = $"Second\n{decoded}{(type == "s" ? "\tafter" : "")}\nFirst\nlast\n";
        byte[] package = Package(parts);

        OfficeTextParseResult result = await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length, TimeSpan.FromSeconds(1)));

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal(expected, result.Text);
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(package, ExtractionFormat.ExcelOpenXml,
            new ExtractionBudget(1 << 20, expected.Length - 1, TimeSpan.FromSeconds(1))));
    }

    [Theory]
    [InlineData("<row><c><v><x xmlns=\"urn:synthetic\"/>1</v></c></row>", "<si/>")]
    [InlineData("", "<si><t><x xmlns=\"urn:synthetic\"></x></t></si>")]
    public async Task ToleratesUnexpectedMarkupInsideTextValues(string rows, string items)
    {
        Dictionary<string, string> parts = Workbook(rows);
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\">{items}</sst>";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
    }

    [Fact]
    public async Task RejectsNestedSharedStringItems()
    {
        Dictionary<string, string> parts = Workbook(string.Empty);
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si><si/></si></sst>";

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.ExcelOpenXml));
    }

    [Fact]
    public async Task RejectsOversizedRelationshipTargets()
    {
        Dictionary<string, string> parts = Document(string.Empty);
        parts["_rels/.rels"] = Relationships(("r1", "officeDocument", new string('/', 2_000) + "word/document.xml"));

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml));
    }

    [Fact]
    public async Task ExtractsStrictNamespaces()
    {
        Dictionary<string, string> parts = Document("<w:p><w:r><w:t>strict</w:t></w:r></w:p>");
        parts["_rels/.rels"] = parts["_rels/.rels"].Replace(TransitionalRelationships, StrictRelationships);
        parts["word/document.xml"] = parts["word/document.xml"].Replace(Word, "http://purl.oclc.org/ooxml/wordprocessingml/main");

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal("strict\n", result.Text);
    }

    [Fact]
    public async Task IgnoresMacrosAndExternalRelationships()
    {
        Dictionary<string, string> parts = Document(
            "<w:p><w:hyperlink><w:r><w:t>link text</w:t></w:r></w:hyperlink></w:p>");
        parts["word/_rels/document.xml.rels"] = $"<Relationships xmlns=\"{PackageRelationships}\">"
            + $"<Relationship Id=\"r1\" Type=\"{TransitionalRelationships}/hyperlink\" Target=\"http://example.invalid/a\" TargetMode=\"External\"/>"
            + $"<Relationship Id=\"r2\" Type=\"{TransitionalRelationships}/attachedTemplate\" Target=\"\\\\example.invalid\\share\\t.dotm\" TargetMode=\"External\"/>"
            + "<Relationship Id=\"r3\" Type=\"http://schemas.microsoft.com/office/2006/relationships/vbaProject\" Target=\"vbaProject.bin\"/>"
            + "</Relationships>";
        parts["word/vbaProject.bin"] = "synthetic macro bytes, never opened";

        OfficeTextParseResult result = await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml);

        Assert.Equal("link text\n", result.Text);
    }

    [Fact]
    public void ParserAssemblyHasNoNetworkOrProcessDependency()
    {
        Assert.DoesNotContain(typeof(OfficeTextParser).Assembly.GetReferencedAssemblies(), reference =>
            reference.Name!.StartsWith("System.Net", StringComparison.Ordinal)
            || reference.Name == "System.Diagnostics.Process");
    }

    [Theory]
    [InlineData("word/header1.xml", "header")]
    [InlineData("word/footnotes.xml", "footnotes")]
    public async Task RejectsConsumedExternalParts(string target, string kind)
    {
        Dictionary<string, string> parts = Document("<w:p/>");
        parts["word/_rels/document.xml.rels"] = $"<Relationships xmlns=\"{PackageRelationships}\"><Relationship Id=\"r1\" "
            + $"Type=\"{TransitionalRelationships}/{kind}\" Target=\"http://example.invalid/{target}\" TargetMode=\"External\"/></Relationships>";

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml));
    }

    [Theory]
    [InlineData("application/vnd.ms-word.document.macroEnabled.main+xml")]
    [InlineData(SheetContent)]
    public async Task RejectsMacroEnabledOrDifferentContentType(string contentType)
    {
        Dictionary<string, string> parts = Document("<w:p/>");
        parts["[Content_Types].xml"] = ContentTypes("word/document.xml", contentType);

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml));
    }

    [Theory]
    [InlineData("_rels/.rels", null)]
    [InlineData("[Content_Types].xml", null)]
    [InlineData("word/document.xml", null)]
    [InlineData("word/document.xml", "<w:document xmlns:w=\"urn:other\"/>")]
    [InlineData("word/document.xml", "<unexpected/>")]
    [InlineData("word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>")]
    [InlineData("word/document.xml", "<!DOCTYPE d [<!ENTITY e SYSTEM \"file:///nope\">]><d>&e;</d>")]
    [InlineData("word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\">&#0;</w:document>")]
    public async Task RejectsMissingOrMalformedParts(string part, string? content)
    {
        Dictionary<string, string> parts = Document("<w:p/>");
        if (content is null)
        {
            parts.Remove(part);
        }
        else
        {
            parts[part] = content;
        }

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml));
    }

    [Theory]
    [InlineData("../../outside.xml")]
    [InlineData("file:///outside.xml")]
    [InlineData("missing.xml")]
    public async Task RejectsUnresolvableTargets(string target)
    {
        Dictionary<string, string> parts = Document("<w:p/>");
        parts["word/_rels/document.xml.rels"] = Relationships(("r1", "header", target));

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml));
    }

    [Theory]
    [InlineData("<c t=\"s\"><v>7</v></c>")]
    [InlineData("<c t=\"s\"><v>-1</v></c>")]
    [InlineData("<c t=\"s\"><v>x</v></c>")]
    public async Task RejectsInvalidSharedStringReferences(string cell)
    {
        AssertRejected(ExtractionOutcome.InvalidContent,
            await ParseAsync(Package(Workbook($"<row>{cell}</row>")), ExtractionFormat.ExcelOpenXml));
    }

    [Fact]
    public async Task RejectsDuplicateRelationshipsPartsAndSlideReferences()
    {
        Dictionary<string, string> relationships = Document("<w:p/>");
        relationships["word/_rels/document.xml.rels"] = Relationships(("r1", "header", "a.xml"), ("r1", "footer", "b.xml"));
        AssertRejected(ExtractionOutcome.InvalidContent,
            await ParseAsync(Package(relationships), ExtractionFormat.WordOpenXml));

        Dictionary<string, string> deck = Deck();
        deck["ppt/presentation.xml"] = deck["ppt/presentation.xml"].Replace("r:id=\"r1\"", "r:id=\"r2\"");
        AssertRejected(ExtractionOutcome.InvalidContent,
            await ParseAsync(Package(deck), ExtractionFormat.PowerPointOpenXml));

        byte[] duplicated = Package(Document("<w:p/>"), ("WORD/DOCUMENT.XML", "<other/>"));
        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(duplicated, ExtractionFormat.WordOpenXml));
    }

    [Theory]
    [InlineData(16, 0x01)] // recorded checksum
    [InlineData(24, 0x01)] // declared length
    [InlineData(10, 0x40)] // compression method
    [InlineData(45, 0x7F)] // local header offset
    public async Task RejectsCorruptDirectoryRecords(int field, byte mask)
    {
        byte[] package = Package(Document("<w:p><w:r><w:t>text</w:t></w:r></w:p>"));
        package[DirectoryRecord(package, "word/document.xml") + field] ^= mask;

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(package, ExtractionFormat.WordOpenXml));
    }

    [Fact]
    public async Task RejectsShortenedCompressedData()
    {
        byte[] package = Package(Document("<w:p><w:r><w:t>text</w:t></w:r></w:p>"));
        int field = DirectoryRecord(package, "word/document.xml") + 20;
        BitConverter.GetBytes(BitConverter.ToInt32(package, field) / 2).CopyTo(package, field);

        AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(package, ExtractionFormat.WordOpenXml));
    }

    [Fact]
    public async Task RejectsTruncatedAndNonPackageInput()
    {
        byte[] package = Package(Document("<w:p/>"));

        foreach (byte[] input in new[] { package[..(package.Length / 2)], package[..^1], [], "plain text"u8.ToArray() })
        {
            AssertRejected(ExtractionOutcome.InvalidContent, await ParseAsync(input, ExtractionFormat.WordOpenXml));
        }
    }

    [Fact]
    public async Task MutatedPackagesOnlyProduceTypedResults()
    {
        byte[] original = Package(Workbook("<row><c><v>1</v></c></row>"));
        Random random = new(74);
        for (int iteration = 0; iteration < 3000; iteration++)
        {
            byte[] mutated = (byte[])original.Clone();
            for (int change = random.Next(1, 6); change > 0; change--)
            {
                mutated[random.Next(mutated.Length)] = (byte)random.Next(256);
            }

            OfficeTextParseResult result = await ParseAsync(mutated, ExtractionFormat.ExcelOpenXml);

            Assert.Equal(result.Outcome == ExtractionOutcome.Succeeded, result.Text is not null);
        }
    }

    [Fact]
    public async Task BoundsExpansionOfCompressibleParts()
    {
        Dictionary<string, string> parts = Document("<w:p/>" + new string(' ', 1_000_000));
        byte[] package = Package(parts);
        Assert.True(package.Length < 8192);

        AssertRejected(ExtractionOutcome.InputLimitExceeded,
            await ParseAsync(package, ExtractionFormat.WordOpenXml, new ExtractionBudget(8192, 100, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task BoundsCumulativeExpansionAcrossParts()
    {
        string padding = new(' ', 20_000);
        Dictionary<string, string> parts = Deck();
        parts["ppt/slides/slide1.xml"] += padding;
        parts["ppt/slides/slide2.xml"] += padding;

        AssertRejected(ExtractionOutcome.InputLimitExceeded, await ParseAsync(Package(parts),
            ExtractionFormat.PowerPointOpenXml, new ExtractionBudget(8192, 100, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task BoundsEntryAndRelationshipCounts()
    {
        (string, string)[] entries = [.. Enumerable.Range(0, 10_000).Select(index => ($"media/{index}", ""))];
        AssertRejected(ExtractionOutcome.InputLimitExceeded,
            await ParseAsync(Package(Document("<w:p/>"), entries), ExtractionFormat.WordOpenXml));

        Dictionary<string, string> parts = Document("<w:p/>");
        parts["word/_rels/document.xml.rels"] = Relationships(
            [.. Enumerable.Range(0, 10_001).Select(index => ($"r{index}", "image", "a.png"))]);
        AssertRejected(ExtractionOutcome.InputLimitExceeded,
            await ParseAsync(Package(parts), ExtractionFormat.WordOpenXml));
    }

    [Fact]
    public async Task IgnoresZipSignaturesInUnusedStoredPayload()
    {
        using MemoryStream input = new();
        input.Write(Package(Document("<w:p><w:r><w:t>visible</w:t></w:r></w:p>")));
        input.Position = 0;
        using (ZipArchive archive = new(input, ZipArchiveMode.Update, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("word/media/ignored.bin", CompressionLevel.NoCompression).Open();
            for (int index = 0; index < 10_001; index++)
            {
                entry.Write("PK\u0001\u0002"u8);
            }
        }

        OfficeTextParseResult result = await ParseAsync(input.ToArray(), ExtractionFormat.WordOpenXml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("visible\n", result.Text);
    }

    [Fact]
    public async Task BoundsNestingDepth()
    {
        string nested = string.Concat(Enumerable.Repeat("<w:x>", 300)) + string.Concat(Enumerable.Repeat("</w:x>", 300));

        AssertRejected(ExtractionOutcome.InvalidContent,
            await ParseAsync(Package(Document(nested)), ExtractionFormat.WordOpenXml));
    }

    [Fact]
    public async Task BoundsSharedStringCountAndRepeatedExpansion()
    {
        Dictionary<string, string> many = Workbook("");
        many["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\">"
            + string.Concat(Enumerable.Repeat("<si/>", (1 << 20) + 1)) + "</sst>";
        AssertRejected(ExtractionOutcome.InputLimitExceeded,
            await ParseAsync(Package(many), ExtractionFormat.ExcelOpenXml));

        Dictionary<string, string> repeated = Workbook(
            "<row>" + string.Concat(Enumerable.Repeat("<c t=\"s\"><v>0</v></c>", 1000)) + "</row>");
        repeated["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"><si><t>{new string('a', 10_000)}</t></si></sst>";
        AssertRejected(ExtractionOutcome.OutputLimitExceeded,
            await ParseAsync(Package(repeated), ExtractionFormat.ExcelOpenXml));
    }

    [Theory]
    [InlineData(ExtractionFormat.WordOpenXml)]
    [InlineData(ExtractionFormat.ExcelOpenXml)]
    public async Task BoundsOutputIncludingOneLargeTextNode(ExtractionFormat format)
    {
        string large = new('a', 100_000);
        Dictionary<string, string> parts = format == ExtractionFormat.WordOpenXml
            ? Document($"<w:p><w:r><w:t>{large}</w:t></w:r></w:p>")
            : Workbook($"<row><c t=\"str\"><v>{large}</v></c></row>");

        AssertRejected(ExtractionOutcome.OutputLimitExceeded,
            await ParseAsync(Package(parts), format, new ExtractionBudget(1 << 20, 1000, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task AcceptsExactInputAndOutputLimits()
    {
        byte[] package = Package(Document("<w:p><w:r><w:t>abc</w:t></w:r></w:p>"));

        OfficeTextParseResult result = await ParseAsync(package, ExtractionFormat.WordOpenXml,
            new ExtractionBudget(package.Length, 4, TimeSpan.FromSeconds(1)));

        Assert.Equal("abc\n", result.Text);
        AssertRejected(ExtractionOutcome.InputLimitExceeded, await ParseAsync(package, ExtractionFormat.WordOpenXml,
            new ExtractionBudget(package.Length - 1, 4, TimeSpan.FromSeconds(1))));
        AssertRejected(ExtractionOutcome.OutputLimitExceeded, await ParseAsync(package, ExtractionFormat.WordOpenXml,
            new ExtractionBudget(package.Length, 3, TimeSpan.FromSeconds(1))));
    }

    [Fact]
    public async Task ReportsEncryptedPackagesAsProtected()
    {
        byte[] package = Package(Document("<w:p/>"));
        package[DirectoryRecord(package, "word/document.xml") + 8] |= 1;
        AssertRejected(ExtractionOutcome.ProtectedContent, await ParseAsync(package, ExtractionFormat.WordOpenXml));

        AssertRejected(ExtractionOutcome.ProtectedContent,
            await ParseAsync(CompoundFile(1024, "EncryptedPackage"), ExtractionFormat.WordOpenXml));
    }

    [Theory]
    [InlineData(1024, "WordDocument")] // legacy binary document under a modern extension
    [InlineData(1030, "EncryptedPackage")] // the name outside a directory entry is not evidence
    public async Task RejectsOtherCompoundFiles(int offset, string name)
    {
        AssertRejected(ExtractionOutcome.InvalidContent,
            await ParseAsync(CompoundFile(offset, name), ExtractionFormat.WordOpenXml));
    }

    [Fact]
    public async Task RefusesNonOfficeFormats()
    {
        AssertRejected(ExtractionOutcome.UnsupportedFormat,
            await ParseAsync(Package(Document("<w:p/>")), ExtractionFormat.Pdf));
    }

    [Fact]
    public async Task ObservesCancellation()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        using MemoryStream source = new(Package(Document("<w:p/>")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await OfficeTextParser.ParseAsync(
            source, ExtractionFormat.WordOpenXml, ExtractionBudget.Default, cancellation.Token));
    }

    [Fact]
    public async Task ObservesCancellationWhileReading()
    {
        using CancellationTokenSource cancellation = new();
        using CancelingStream source = new(Package(Document("<w:p/>")), cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await OfficeTextParser.ParseAsync(
            source, ExtractionFormat.WordOpenXml, ExtractionBudget.Default, cancellation.Token));
    }

    private static async Task<OfficeTextParseResult> ParseAsync(
        byte[] package, ExtractionFormat format, ExtractionBudget? budget = null)
    {
        using MemoryStream source = new(package);
        return await OfficeTextParser.ParseAsync(source, format, budget ?? ExtractionBudget.Default, CancellationToken.None);
    }

    private static void AssertRejected(ExtractionOutcome outcome, OfficeTextParseResult result)
    {
        Assert.Equal(outcome, result.Outcome);
        Assert.Null(result.Text);
    }

    private static byte[] Package(Dictionary<string, string> parts, params (string Name, string Content)[] extra)
    {
        using MemoryStream output = new();
        using (ZipArchive archive = new(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in parts.Select(part => (part.Key, part.Value)).Concat(extra))
            {
                using Stream entry = archive.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return output.ToArray();
    }

    private static int DirectoryRecord(byte[] package, string name)
    {
        for (int offset = 0; offset <= package.Length - 46 - name.Length; offset++)
        {
            if (package.AsSpan(offset).StartsWith("PK\u0001\u0002"u8)
                && package.AsSpan(offset + 46).StartsWith(Encoding.ASCII.GetBytes(name)))
            {
                return offset;
            }
        }

        throw new InvalidOperationException("The directory record is missing.");
    }

    private static byte[] CompoundFile(int offset, string name)
    {
        byte[] file = new byte[2048];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(file, 0);
        Encoding.Unicode.GetBytes(name).CopyTo(file, offset);
        file[offset + 64] = (byte)((name.Length + 1) * 2);
        file[offset + 66] = 2;
        return file;
    }

    private static string Alternatives(string choice, string fallback) =>
        $"<mc:AlternateContent xmlns:mc=\"{Compatibility}\"><mc:Choice Requires=\"x\">{choice}</mc:Choice>"
        + $"<mc:Fallback>{fallback}</mc:Fallback></mc:AlternateContent>";

    private static string Relationships(params (string Id, string Kind, string Target)[] relationships) =>
        $"<Relationships xmlns=\"{PackageRelationships}\">"
        + string.Concat(relationships.Select(item =>
            $"<Relationship Id=\"{item.Id}\" Type=\"{TransitionalRelationships}/{item.Kind}\" Target=\"{item.Target}\"/>"))
        + "</Relationships>";

    private static string ContentTypes(string mainPart, string contentType) =>
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
        + "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"
        + $"<Override PartName=\"/{mainPart}\" ContentType=\"{contentType}\"/></Types>";

    private static Dictionary<string, string> Skeleton(string mainPart, string contentType) => new()
    {
        ["[Content_Types].xml"] = ContentTypes(mainPart, contentType),
        ["_rels/.rels"] = Relationships(("main", "officeDocument", mainPart)),
    };

    private static Dictionary<string, string> Document(string body)
    {
        Dictionary<string, string> parts = Skeleton("word/document.xml", WordContent);
        parts["word/document.xml"] = $"<w:document xmlns:w=\"{Word}\"><w:body>{body}</w:body></w:document>";
        return parts;
    }

    // The sheet listed first is stored second, so order must come from the workbook.
    private static Dictionary<string, string> Workbook(string rows)
    {
        Dictionary<string, string> parts = Skeleton("xl/workbook.xml", SheetContent);
        parts["xl/workbook.xml"] = $"<workbook xmlns=\"{Sheet}\" xmlns:r=\"{TransitionalRelationships}\"><sheets>"
            + "<sheet name=\"Second\" r:id=\"r2\"/><sheet name=\"Chart\" r:id=\"r3\"/><sheet name=\"First\" r:id=\"r1\"/>"
            + "</sheets></workbook>";
        parts["xl/_rels/workbook.xml.rels"] = Relationships(("r1", "worksheet", "worksheets/sheet1.xml"),
            ("r2", "worksheet", "worksheets/sheet2.xml"), ("r3", "chartsheet", "chartsheets/sheet1.xml"),
            ("r4", "sharedStrings", "sharedStrings.xml"));
        parts["xl/sharedStrings.xml"] = $"<sst xmlns=\"{Sheet}\"/>";
        parts["xl/worksheets/sheet1.xml"] = $"<worksheet xmlns=\"{Sheet}\"><sheetData><row><c t=\"str\"><v>last</v></c></row></sheetData></worksheet>";
        parts["xl/worksheets/sheet2.xml"] = $"<worksheet xmlns=\"{Sheet}\"><sheetData>{rows}</sheetData></worksheet>";
        return parts;
    }

    private static Dictionary<string, string> Deck()
    {
        Dictionary<string, string> parts = Skeleton("ppt/presentation.xml", SlideContent);
        parts["ppt/presentation.xml"] = $"<p:presentation xmlns:p=\"{Slide}\" xmlns:r=\"{TransitionalRelationships}\">"
            + "<p:sldIdLst><p:sldId id=\"256\" r:id=\"r2\"/><p:sldId id=\"257\" r:id=\"r1\"/></p:sldIdLst></p:presentation>";
        parts["ppt/_rels/presentation.xml.rels"] = Relationships(
            ("r1", "slide", "slides/slide1.xml"), ("r2", "slide", "slides/slide2.xml"));
        parts["ppt/slides/slide1.xml"] = SlideXml("<a:p><a:r><a:t>closing</a:t></a:r></a:p>");
        parts["ppt/slides/slide2.xml"] = SlideXml("<a:p><a:r><a:t>opening</a:t></a:r><a:br/><a:r><a:t>line</a:t></a:r></a:p>");
        return parts;
    }

    private static string SlideXml(string paragraphs) =>
        $"<p:sld xmlns:p=\"{Slide}\" xmlns:a=\"{Drawing}\"><p:cSld><p:spTree><p:sp><p:txBody>{paragraphs}</p:txBody></p:sp></p:spTree></p:cSld></p:sld>";

    private sealed class CancelingStream(byte[] content, CancellationTokenSource cancellation) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return base.ReadAsync(buffer, CancellationToken.None);
        }
    }
}
