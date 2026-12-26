using System.Text;
using LocalFileIntelligence.Application.Extraction;
using LocalFileIntelligence.Infrastructure.Extraction;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class StrictTextContentDecoderTests
{
    [Theory]
    [InlineData(ExtractionFormat.PlainText)]
    [InlineData(ExtractionFormat.Markdown)]
    [InlineData(ExtractionFormat.Csv)]
    public async Task TextFormatsStripOnlyTheBomAndPreserveSourceText(ExtractionFormat format)
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("alpha\r\nbeta")];

        TextContentDecodeResult result = await DecodeAsync(bytes, format);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("alpha\r\nbeta", result.Text);
    }

    [Theory]
    [InlineData(ExtractionFormat.PlainText)]
    [InlineData(ExtractionFormat.Markdown)]
    [InlineData(ExtractionFormat.Csv)]
    public async Task Utf8AndUtf16BomOnlyInputsDecodeToEmptyText(ExtractionFormat format)
    {
        foreach (byte[] bom in new[]
        {
            new byte[] { 0xEF, 0xBB, 0xBF },
            new byte[] { 0xFF, 0xFE },
            new byte[] { 0xFE, 0xFF },
        })
        {
            TextContentDecodeResult result = await DecodeAsync(bom, format);

            Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
            Assert.Equal(string.Empty, result.Text);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Utf16WithMatchingBomDecodesStrictly(bool bigEndian)
    {
        byte[] preamble = bigEndian ? [0xFE, 0xFF] : [0xFF, 0xFE];
        byte[] content = (bigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode).GetBytes("snowman ☃");
        byte[] bytes = [.. preamble, .. content];

        TextContentDecodeResult result = await DecodeAsync(bytes, ExtractionFormat.PlainText);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("snowman ☃", result.Text);
    }

    [Theory]
    [InlineData("FFFE0000")]
    [InlineData("0000FEFF")]
    [InlineData("4100")]
    [InlineData("00D8")]
    [InlineData("C0AF")]
    [InlineData("EDA080")]
    [InlineData("E282")]
    [InlineData("00")]
    public async Task UnsupportedOrMalformedEncodingsAreRejected(string hex)
    {
        TextContentDecodeResult result = await DecodeAsync(
            Convert.FromHexString(hex), ExtractionFormat.PlainText);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public async Task InvalidUtf8AfterBomIsNotIgnored()
    {
        TextContentDecodeResult result = await DecodeAsync(
            [0xEF, 0xBB, 0xBF, 0xE2, 0x82], ExtractionFormat.PlainText);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Theory]
    [InlineData(ExtractionFormat.PlainText)]
    [InlineData(ExtractionFormat.Markdown)]
    [InlineData(ExtractionFormat.Csv)]
    public async Task ValidNoncharactersArePreservedOutsideXml(ExtractionFormat format)
    {
        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes("x\uFFFE\uFFFF"), format);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("x\uFFFE\uFFFF", result.Text);
    }

    [Fact]
    public async Task JsonIsValidatedButReturnedAsDecodedSourceText()
    {
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\"value\": 1,\r\n \"ok\": true}")];

        TextContentDecodeResult result = await DecodeAsync(bytes, ExtractionFormat.Json);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("{\"value\": 1,\r\n \"ok\": true}", result.Text);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{/*comment*/\"a\":1}")]
    public async Task MalformedJsonIsRejected(string json)
    {
        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes(json), ExtractionFormat.Json);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public async Task ExcessivelyNestedJsonIsRejected()
    {
        string json = new string('[', 65) + "0" + new string(']', 65);

        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes(json), ExtractionFormat.Json);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public async Task XmlReturnsTextAndCdataWithoutMarkup()
    {
        const string xml = "<?xml version='1.0' encoding='utf-8'?><r a='ignored'>hello&amp;<![CDATA[ world]]><b>!</b></r>";

        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes(xml), ExtractionFormat.Xml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("hello& world!", result.Text);
    }

    [Fact]
    public async Task XmlConcatenatesAdjacentElementTextWithoutAddingSeparators()
    {
        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes("<r><p>foo</p><p>bar</p></r>"), ExtractionFormat.Xml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("foobar", result.Text);
    }

    [Theory]
    [InlineData("<?xml version='1.0' encoding='UTF-8'?><r>ok</r>", false)]
    [InlineData("<?xml version='1.0' encoding='utf-16'?><r>ok</r>", true)]
    public async Task XmlEncodingDeclarationMustMatchBom(string xml, bool utf16)
    {
        byte[] bytes = utf16
            ? [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(xml)]
            : [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(xml)];

        TextContentDecodeResult result = await DecodeAsync(bytes, ExtractionFormat.Xml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("ok", result.Text);
    }

    [Fact]
    public async Task XmlDeclarationConflictingWithBomIsRejected()
    {
        const string xml = "<?xml version='1.0' encoding='utf-16'?><r>ok</r>";

        TextContentDecodeResult result = await DecodeAsync(
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(xml)], ExtractionFormat.Xml);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public async Task XmlStylesheetProcessingInstructionIsNotAnEncodingDeclaration()
    {
        const string xml = "<?xml-stylesheet encoding='utf-16'?><r>ok</r>";

        TextContentDecodeResult result = await DecodeAsync(
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(xml)], ExtractionFormat.Xml);

        Assert.Equal(ExtractionOutcome.Succeeded, result.Outcome);
        Assert.Equal("ok", result.Text);
    }

    [Fact]
    public async Task UnterminatedXmlDeclarationWithLongWhitespaceIsRejected()
    {
        string xml = "<?xml" + new string(' ', 16_384);

        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes(xml), ExtractionFormat.Xml);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Theory]
    [InlineData("<!DOCTYPE r SYSTEM 'file:///synthetic-does-not-exist'><r>text</r>")]
    [InlineData("<!DOCTYPE lolz [<!ENTITY a \"1234567890\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]><r>&b;</r>")]
    public async Task XmlDtdAndExternalEntitiesAreRejected(string xml)
    {
        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes(xml), ExtractionFormat.Xml);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public async Task XmlRejectsCharactersOutsideTheXmlCharacterProduction()
    {
        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes("<r>\uFFFE</r>"), ExtractionFormat.Xml);

        AssertRejected(result, ExtractionOutcome.InvalidContent);
    }

    [Fact]
    public async Task EmptyXmlIsInvalidWhileEmptyPlainTextIsValid()
    {
        TextContentDecodeResult xml = await DecodeAsync([], ExtractionFormat.Xml);
        TextContentDecodeResult text = await DecodeAsync([], ExtractionFormat.PlainText);

        AssertRejected(xml, ExtractionOutcome.InvalidContent);
        Assert.Equal(ExtractionOutcome.Succeeded, text.Outcome);
        Assert.Equal(string.Empty, text.Text);
    }

    [Fact]
    public async Task ExactInputByteLimitIsAcceptedAndOneByteOverIsRejected()
    {
        ExtractionBudget budget = new(16, 16, TimeSpan.FromSeconds(1));

        TextContentDecodeResult exact = await DecodeAsync(
            Encoding.UTF8.GetBytes("1234567890abcdef"), ExtractionFormat.PlainText, budget);
        TextContentDecodeResult over = await DecodeAsync(
            Encoding.UTF8.GetBytes("1234567890abcdefg"), ExtractionFormat.PlainText, budget);

        Assert.Equal(ExtractionOutcome.Succeeded, exact.Outcome);
        Assert.Equal("1234567890abcdef", exact.Text);
        AssertRejected(over, ExtractionOutcome.InputLimitExceeded);
    }

    [Fact]
    public async Task OutputLimitIsEnforcedWithoutReturningPartialText()
    {
        ExtractionBudget budget = new(32, 4, TimeSpan.FromSeconds(1));

        TextContentDecodeResult exact = await DecodeAsync(
            Encoding.UTF8.GetBytes("abcd"), ExtractionFormat.PlainText, budget);
        TextContentDecodeResult over = await DecodeAsync(
            Encoding.UTF8.GetBytes("abcde"), ExtractionFormat.PlainText, budget);

        Assert.Equal(ExtractionOutcome.Succeeded, exact.Outcome);
        Assert.Equal("abcd", exact.Text);
        AssertRejected(over, ExtractionOutcome.OutputLimitExceeded);
    }

    [Fact]
    public async Task OutputLimitNeverSplitsASurrogatePair()
    {
        ExtractionBudget budget = new(16, 2, TimeSpan.FromSeconds(1));

        TextContentDecodeResult exactPair = await DecodeAsync(
            Encoding.UTF8.GetBytes("😀"), ExtractionFormat.PlainText, budget);
        TextContentDecodeResult straddlingPair = await DecodeAsync(
            Encoding.UTF8.GetBytes("a😀"), ExtractionFormat.PlainText, budget);

        Assert.Equal(ExtractionOutcome.Succeeded, exactPair.Outcome);
        Assert.Equal("😀", exactPair.Text);
        AssertRejected(straddlingPair, ExtractionOutcome.OutputLimitExceeded);
    }

    [Fact]
    public async Task XmlOutputLimitIsEnforcedOnExtractedText()
    {
        ExtractionBudget budget = new(64, 3, TimeSpan.FromSeconds(1));

        TextContentDecodeResult result = await DecodeAsync(
            Encoding.UTF8.GetBytes("<root><a>four</a></root>"), ExtractionFormat.Xml, budget);

        AssertRejected(result, ExtractionOutcome.OutputLimitExceeded);
    }

    [Fact]
    public async Task UnsupportedFormatsAreRejectedWithoutReadingTheSource()
    {
        using TrackingStream source = new(Encoding.UTF8.GetBytes("data"));

        TextContentDecodeResult result = await StrictTextContentDecoder.DecodeAsync(
            source, ExtractionFormat.Pdf, ExtractionBudget.Default, CancellationToken.None);

        AssertRejected(result, ExtractionOutcome.UnsupportedFormat);
        Assert.Equal(0, source.ReadCount);
    }

    [Fact]
    public async Task CancellationDuringInputReadReturnsNoPartialText()
    {
        using CancellationTokenSource cancellation = new();
        using CancelAfterReadStream source = new(Encoding.UTF8.GetBytes("partly read"), cancellation, cancelAfterBytes: 3);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await StrictTextContentDecoder.DecodeAsync(
                source, ExtractionFormat.PlainText, ExtractionBudget.Default, cancellation.Token));
    }

    [Fact]
    public async Task CancellationAfterOverLimitProbeReadTakesPrecedence()
    {
        using CancellationTokenSource cancellation = new();
        using CancelAfterReadStream source = new(Encoding.UTF8.GetBytes("abc"), cancellation, cancelAfterBytes: 3);
        ExtractionBudget budget = new(2, 2, TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await StrictTextContentDecoder.DecodeAsync(
                source, ExtractionFormat.PlainText, budget, cancellation.Token));
    }

    [Fact]
    public async Task CancellationAfterEndOfStreamIsObservedBeforeReturningText()
    {
        using CancellationTokenSource cancellation = new();
        using CancelOnEndOfStream source = new(Encoding.UTF8.GetBytes("complete"), cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await StrictTextContentDecoder.DecodeAsync(
                source, ExtractionFormat.PlainText, ExtractionBudget.Default, cancellation.Token));
    }

    private static async Task<TextContentDecodeResult> DecodeAsync(
        byte[] bytes,
        ExtractionFormat format,
        ExtractionBudget? budget = null)
    {
        using MemoryStream source = new(bytes);
        return await StrictTextContentDecoder.DecodeAsync(
            source, format, budget ?? ExtractionBudget.Default, CancellationToken.None);
    }

    private static void AssertRejected(TextContentDecodeResult result, ExtractionOutcome outcome)
    {
        Assert.Equal(outcome, result.Outcome);
        Assert.Null(result.Text);
    }

    private sealed class TrackingStream(byte[] content) : MemoryStream(content)
    {
        public int ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class CancelAfterReadStream(
        byte[] content,
        CancellationTokenSource cancellation,
        int cancelAfterBytes) : MemoryStream(content)
    {
        private int _readBytes;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = base.Read(buffer.Span[..Math.Min(buffer.Length, cancelAfterBytes - _readBytes)]);
            _readBytes += read;
            if (_readBytes >= cancelAfterBytes)
            {
                cancellation.Cancel();
            }

            return ValueTask.FromResult(read);
        }
    }

    private sealed class CancelOnEndOfStream(
        byte[] content,
        CancellationTokenSource cancellation) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = base.Read(buffer.Span);
            if (read == 0)
            {
                cancellation.Cancel();
            }

            return ValueTask.FromResult(read);
        }
    }
}
