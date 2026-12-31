using System.Buffers;
using System.Text;

namespace LocalFileIntelligence.Application.Search;

internal static class ContentExcerpt
{
    private const int MaximumScalars = 512;

    internal static string Window(ReadOnlySpan<byte> text, ExcerptRange match)
    {
        if (match.StartByte < 0 || match.EndByte > text.Length || match.EndByte <= match.StartByte
            || ContinuationByte(text[match.StartByte]) || match.EndByte < text.Length && ContinuationByte(text[match.EndByte]))
        {
            throw new InvalidDataException("An excerpt range is not aligned with the extracted UTF-8 text.");
        }

        int matchScalars = 0;
        for (int position = match.StartByte; position < match.EndByte && matchScalars < MaximumScalars; matchScalars++)
        {
            position += RuneLength(text[position..match.EndByte]);
        }

        int context = Math.Min(128, MaximumScalars - matchScalars);
        int start = match.StartByte;
        for (int i = 0; i < context && start > 0; i++)
        {
            do
            {
                start--;
            }
            while (start > 0 && ContinuationByte(text[start]));
        }

        int end = start;
        for (int scalars = 0; end < text.Length && scalars < MaximumScalars; scalars++)
        {
            end += RuneLength(text[end..]);
        }

        return Encoding.UTF8.GetString(text[start..end]);
    }

    private static bool ContinuationByte(byte value) => (value & 0xC0) == 0x80;

    private static int RuneLength(ReadOnlySpan<byte> text) =>
        Rune.DecodeFromUtf8(text, out _, out int length) == OperationStatus.Done
            ? length : throw new InvalidDataException("An excerpt has invalid UTF-8.");
}
