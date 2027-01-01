using System.Buffers;
using System.Text;

namespace LocalFileIntelligence.Desktop;

internal static class QueryInput
{
    internal static bool IsSearchQuery(string query)
    {
        if (query.Length > 2048 || string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        int scalars = 0;
        ReadOnlySpan<char> remaining = query.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done || ++scalars > 1024)
            {
                return false;
            }

            remaining = remaining[consumed..];
        }

        return true;
    }

    internal static bool TryNormalizeExtensions(IReadOnlyList<string>? extensions, out IReadOnlyList<string>? normalized)
    {
        normalized = null;
        if (extensions is not { Count: > 0 })
        {
            return true;
        }

        List<string> literals = [];
        foreach (string extension in extensions)
        {
            string? trimmed = extension?.Trim();
            if (trimmed is not { Length: >= 2 and <= 17 } || trimmed[0] != '.' || !trimmed.Skip(1).All(char.IsAsciiLetterOrDigit))
            {
                return false;
            }

            string literal = trimmed.ToLowerInvariant();
            if (!literals.Contains(literal, StringComparer.Ordinal))
            {
                if (literals.Count == 32)
                {
                    return false;
                }

                literals.Add(literal);
            }
        }

        normalized = literals.AsReadOnly();
        return true;
    }
}
