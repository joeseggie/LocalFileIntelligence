using System.Buffers;
using System.Text;
using LocalFileIntelligence.Application.Extraction;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Fonts;
using UglyToad.PdfPig.Graphics.Operations.TextObjects;

namespace LocalFileIntelligence.PdfParsing;

/// <summary>Extracts the text layer of untrusted PDF bytes.</summary>
/// <remarks>
/// This is not an isolation boundary. Parsing is synchronous and cannot be preempted, and its memory use
/// is not bounded here. Only a restricted, time and memory limited worker process may host it (ADR-032).
/// </remarks>
internal static class PdfTextParser
{
    private const int MaximumStackDepth = 256;
    private const int ReadBufferSize = 8192;

    public static async ValueTask<PdfTextParseResult> ParseAsync(
        Stream source,
        ExtractionBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);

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
                    return PdfTextParseResult.Reject(ExtractionOutcome.InputLimitExceeded);
                }

                input.Write(readBuffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer, clearArray: true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        PdfTextParseResult result;
        try
        {
            result = ExtractText(input.GetBuffer().AsMemory(0, checked((int)input.Length)),
                budget.MaxOutputChars, cancellationToken);
        }
        catch (PdfDocumentEncryptedException)
        {
            result = PdfTextParseResult.Reject(ExtractionOutcome.ProtectedContent);
        }
        // PdfPig reports damaged input through general runtime exceptions as well as its own.
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentStackDepthException
            or InvalidFontFormatException
            or InvalidOperationException or ArgumentException or IndexOutOfRangeException
            or InvalidCastException or NotImplementedException or NotSupportedException or InvalidDataException
            or OverflowException or KeyNotFoundException
            // It also throws the base type itself for some malformed resources.
            || error.GetType() == typeof(Exception))
        {
            result = PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent);
        }

        // Cancellation that arrived while parsing takes precedence over any result.
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static PdfTextParseResult ExtractText(
        ReadOnlyMemory<byte> bytes,
        int maximumOutputChars,
        CancellationToken cancellationToken)
    {
        StrictFilterProvider filters = new(cancellationToken);
        ParsingOptions options = new()
        {
            UseLenientParsing = false,
            SkipMissingFonts = false,
            MaxStackDepth = MaximumStackDepth,
            FilterProvider = filters,
        };
        using PdfDocument document = PdfDocument.Open(bytes, options);

        // Documents that open with an empty password are still protected content.
        if (document.IsEncrypted)
        {
            return PdfTextParseResult.Reject(ExtractionOutcome.ProtectedContent);
        }

        StringBuilder output = new();
        for (int number = 1; number <= document.NumberOfPages; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Page page = document.GetPage(number);

            // Only the page text layer is read: no annotations, links, forms, scripts, attachments or images.
            string text = ContentOrderTextExtractor.GetText(page).ReplaceLineEndings("\n");
            cancellationToken.ThrowIfCancellationRequested();

            if (filters.Failed || !HasBalancedTextObjects(page))
            {
                return PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent);
            }

            if (text.Length == 0)
            {
                continue;
            }

            int separatorLength = output.Length == 0 ? 0 : 1;
            if (text.Length > maximumOutputChars - output.Length - separatorLength)
            {
                return PdfTextParseResult.Reject(ExtractionOutcome.OutputLimitExceeded);
            }

            if (!IsValidText(text))
            {
                return PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent);
            }

            if (separatorLength != 0)
            {
                output.Append('\n');
            }

            output.Append(text);
        }

        // Font and character map failures are swallowed by PdfPig and would silently change the text.
        return filters.Failed
            ? PdfTextParseResult.Reject(ExtractionOutcome.InvalidContent)
            : PdfTextParseResult.Success(output.ToString());
    }

    private static bool HasBalancedTextObjects(Page page)
    {
        bool open = false;
        foreach (var operation in page.Operations)
        {
            if (operation is BeginText)
            {
                if (open)
                {
                    return false;
                }

                open = true;
            }
            else if (operation is EndText)
            {
                if (!open)
                {
                    return false;
                }

                open = false;
            }
        }

        return !open;
    }

    private static bool IsValidText(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            if (text[0] == '\0' || Rune.DecodeFromUtf16(text, out _, out int consumed) != OperationStatus.Done)
            {
                return false;
            }

            text = text[consumed..];
        }

        return true;
    }
}

internal sealed record PdfTextParseResult(ExtractionOutcome Outcome, string? Text)
{
    public static PdfTextParseResult Success(string text) =>
        new(ExtractionOutcome.Succeeded, text);

    public static PdfTextParseResult Reject(ExtractionOutcome outcome) =>
        new(outcome, null);
}
