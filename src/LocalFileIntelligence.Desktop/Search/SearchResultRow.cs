using System.Buffers;
using System.Globalization;
using System.Text;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Desktop.Search;

internal sealed record SearchResultRow(string Name, string Path, string Excerpt, long RootId, long FileId, long Revision, string Kind)
{
    public string Source => $"{Kind} | Root {RootId} | Item {FileId} | Revision {Revision}";

    // WinUI uses the item's display string as the list row's automation name.
    public override string ToString() => Excerpt.Length == 0 ? $"{Path}. {Source}." : $"{Path}. {Excerpt} {Source}.";

    internal static SearchResultRow From(MetadataMatch match) =>
        new(SearchText.Display(match.Name), SearchText.Display(match.RelativePath), string.Empty,
            match.RootId, match.FileId, match.Revision, match.EntryType == EntryType.Directory ? "Folder" : "File");

    internal static SearchResultRow From(ContentMatch match) =>
        new(SearchText.Display(match.RelativePath[(match.RelativePath.LastIndexOf('\\') + 1)..]),
            SearchText.Display(match.RelativePath), SearchText.Display(match.Excerpt, excerpt: true),
            match.RootId, match.FileId, match.Revision, "File");
}

internal static class SearchText
{
    internal static string Display(string text, bool excerpt = false)
    {
        StringBuilder display = new(text.Length);
        bool spacing = false;
        ReadOnlySpan<char> remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune value, out int consumed) != OperationStatus.Done)
            {
                Escape(display, remaining[0]);
                remaining = remaining[1..];
                spacing = false;
                continue;
            }

            if (excerpt && value.Value is '\r' or '\n' or '\t')
            {
                if (!spacing)
                {
                    display.Append(' ');
                }

                spacing = true;
            }
            else
            {
                if (Rune.GetUnicodeCategory(value) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                {
                    Escape(display, value.Value);
                }
                else
                {
                    display.Append(remaining[..consumed]);
                }

                spacing = false;
            }

            remaining = remaining[consumed..];
        }

        return display.ToString();
    }

    private static void Escape(StringBuilder display, int codePoint) =>
        display.Append("<U+").Append(codePoint.ToString("X4", CultureInfo.InvariantCulture)).Append('>');
}
