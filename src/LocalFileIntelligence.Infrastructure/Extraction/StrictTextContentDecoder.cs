using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using LocalFileIntelligence.Application.Extraction;

namespace LocalFileIntelligence.Infrastructure.Extraction;

internal static partial class StrictTextContentDecoder
{
    private const int MaximumJsonDepth = 64;
    private const int ReadBufferSize = 8192;
    private const int DecodeBufferSize = 4096;
    private static readonly byte[] Utf32LittleEndianBom = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf32BigEndianBom = [0x00, 0x00, 0xFE, 0xFF];
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LittleEndianBom = [0xFF, 0xFE];
    private static readonly byte[] Utf16BigEndianBom = [0xFE, 0xFF];

    public static async ValueTask<TextContentDecodeResult> DecodeAsync(
        Stream source,
        ExtractionFormat format,
        ExtractionBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);

        if (format is not (ExtractionFormat.PlainText or ExtractionFormat.Markdown
            or ExtractionFormat.Json or ExtractionFormat.Xml or ExtractionFormat.Csv))
        {
            return TextContentDecodeResult.Reject(ExtractionOutcome.UnsupportedFormat);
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
                    return TextContentDecodeResult.Reject(ExtractionOutcome.InputLimitExceeded);
                }

                input.Write(readBuffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer, clearArray: true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!input.TryGetBuffer(out ArraySegment<byte> buffer))
        {
            throw new InvalidOperationException("The bounded input buffer is unavailable.");
        }

        try
        {
            string text = DecodeBytes(buffer.AsSpan(0, checked((int)input.Length)),
                format == ExtractionFormat.Xml ? budget.MaxInputBytes : budget.MaxOutputChars,
                budget.MaxOutputChars, out TextEncodingKind encoding, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (format == ExtractionFormat.Json)
            {
                using JsonDocument _ = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = MaximumJsonDepth,
                });
            }
            else if (format == ExtractionFormat.Xml)
            {
                string xmlText = ExtractXmlText(text, encoding, budget, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return TextContentDecodeResult.Success(xmlText);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return TextContentDecodeResult.Success(text);
        }
        catch (DecoderFallbackException)
        {
            return TextContentDecodeResult.Reject(ExtractionOutcome.InvalidContent);
        }
        catch (JsonException)
        {
            return TextContentDecodeResult.Reject(ExtractionOutcome.InvalidContent);
        }
        catch (XmlException)
        {
            return TextContentDecodeResult.Reject(ExtractionOutcome.InvalidContent);
        }
        catch (TextContentLimitException error)
        {
            return TextContentDecodeResult.Reject(error.Outcome);
        }
    }

    private static string DecodeBytes(
        ReadOnlySpan<byte> bytes,
        int maximumDecodedChars,
        int maximumOutputChars,
        out TextEncodingKind encodingKind,
        CancellationToken cancellationToken)
    {
        Encoding encoding;
        int offset;
        if (bytes.StartsWith(Utf32LittleEndianBom) || bytes.StartsWith(Utf32BigEndianBom))
        {
            throw new DecoderFallbackException("UTF-32 is not supported.");
        }

        if (bytes.StartsWith(Utf8Bom))
        {
            encoding = new UTF8Encoding(false, true);
            encodingKind = TextEncodingKind.Utf8;
            offset = 3;
        }
        else if (bytes.StartsWith(Utf16LittleEndianBom))
        {
            encoding = new UnicodeEncoding(false, false, true);
            encodingKind = TextEncodingKind.Utf16LittleEndian;
            offset = 2;
        }
        else if (bytes.StartsWith(Utf16BigEndianBom))
        {
            encoding = new UnicodeEncoding(true, false, true);
            encodingKind = TextEncodingKind.Utf16BigEndian;
            offset = 2;
        }
        else
        {
            encoding = new UTF8Encoding(false, true);
            encodingKind = TextEncodingKind.Utf8;
            offset = 0;
        }

        Decoder decoder = encoding.GetDecoder();
        char[] charBuffer = ArrayPool<char>.Shared.Rent(DecodeBufferSize);
        StringBuilder output = new(Math.Min(bytes.Length - offset, maximumDecodedChars));
        int consumed = offset;
        bool completed;
        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                decoder.Convert(bytes[consumed..], charBuffer, flush: true,
                    out int bytesUsed, out int charsUsed, out completed);
                consumed += bytesUsed;
                if (charsUsed > maximumDecodedChars - output.Length)
                {
                    throw new TextContentLimitException(
                        maximumOutputChars == maximumDecodedChars
                            ? ExtractionOutcome.OutputLimitExceeded
                            : ExtractionOutcome.InputLimitExceeded);
                }

                if (charBuffer.AsSpan(0, charsUsed).Contains('\0'))
                {
                    throw new DecoderFallbackException("Embedded NUL is not valid extracted text.");
                }

                output.Append(charBuffer, 0, charsUsed);
                if (!completed && bytesUsed == 0 && charsUsed == 0)
                {
                    throw new DecoderFallbackException("The selected encoding could not consume the input.");
                }
            }
            while (!completed);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(charBuffer, clearArray: true);
        }

        return output.ToString();
    }

    private static string ExtractXmlText(
        string xml,
        TextEncodingKind encodingKind,
        ExtractionBudget budget,
        CancellationToken cancellationToken)
    {
        if (!HasCompatibleXmlDeclaration(xml, encodingKind))
        {
            throw new XmlException("The XML encoding declaration conflicts with the decoded input.");
        }

        XmlReaderSettings settings = new()
        {
            CheckCharacters = true,
            ConformanceLevel = ConformanceLevel.Document,
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = budget.MaxInputBytes,
            XmlResolver = null,
        };

        using StringReader textReader = new(xml);
        using XmlReader reader = XmlReader.Create(textReader, settings);
        StringBuilder output = new();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA
                or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
            {
                if (reader.Value.Length > budget.MaxOutputChars - output.Length)
                {
                    throw new TextContentLimitException(ExtractionOutcome.OutputLimitExceeded);
                }

                output.Append(reader.Value);
            }
        }

        return output.ToString();
    }

    private static bool HasCompatibleXmlDeclaration(string xml, TextEncodingKind encodingKind)
    {
        Match declaration = XmlDeclarationRegex().Match(xml);
        if (!declaration.Success)
        {
            return true;
        }

        Match encoding = XmlEncodingRegex().Match(declaration.Groups["body"].Value);
        if (!encoding.Success)
        {
            return true;
        }

        string name = encoding.Groups["name"].Value;
        return encodingKind switch
        {
            TextEncodingKind.Utf8 => name.Equals("utf-8", StringComparison.OrdinalIgnoreCase),
            TextEncodingKind.Utf16LittleEndian => name.Equals("utf-16", StringComparison.OrdinalIgnoreCase)
                || name.Equals("utf-16le", StringComparison.OrdinalIgnoreCase),
            TextEncodingKind.Utf16BigEndian => name.Equals("utf-16", StringComparison.OrdinalIgnoreCase)
                || name.Equals("utf-16be", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    [GeneratedRegex(@"\A<\?xml(?>\s+)(?<body>.*?)\?>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex XmlDeclarationRegex();

    [GeneratedRegex("""(?:^|\s)encoding\s*=\s*(['"])(?<name>[^'"]+)\1""", RegexOptions.CultureInvariant)]
    private static partial Regex XmlEncodingRegex();

    private enum TextEncodingKind
    {
        Utf8,
        Utf16LittleEndian,
        Utf16BigEndian,
    }

    private sealed class TextContentLimitException(ExtractionOutcome outcome) : Exception
    {
        public ExtractionOutcome Outcome { get; } = outcome;
    }
}

internal sealed record TextContentDecodeResult(ExtractionOutcome Outcome, string? Text)
{
    public static TextContentDecodeResult Success(string text) =>
        new(ExtractionOutcome.Succeeded, text);

    public static TextContentDecodeResult Reject(ExtractionOutcome outcome) =>
        new(outcome, null);
}
