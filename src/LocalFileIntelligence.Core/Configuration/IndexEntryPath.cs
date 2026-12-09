using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace LocalFileIntelligence.Core.Configuration;

public static class IndexEntryPath
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
    };

    public static string Normalize(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        if (ValidationError(relativePath) is { } error)
        {
            throw new FormatException(error);
        }

        return relativePath.Replace('/', '\\');
    }

    public static bool IsValid(ReadOnlySpan<char> relativePath) => ValidationError(relativePath) is null;

    public static bool TryNormalize(ReadOnlySpan<char> relativePath, [NotNullWhen(true)] out string? normalized)
    {
        normalized = IsValid(relativePath) ? relativePath.ToString().Replace('/', '\\') : null;
        return normalized is not null;
    }

    public static bool TryNormalizeKey(ReadOnlySpan<char> relativePath, [NotNullWhen(true)] out string? key)
    {
        key = TryNormalize(relativePath, out string? normalized) ? normalized.ToUpperInvariant() : null;
        return key is not null;
    }

    private static string? ValidationError(ReadOnlySpan<char> path)
    {
        if (path.Length is 0 or > 32767 || path.IsWhiteSpace())
        {
            return "An entry path must contain 1-32767 characters.";
        }

        ReadOnlySpan<char> remaining = path;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out _, out int charactersConsumed) != OperationStatus.Done)
            {
                return "An entry path must contain valid Unicode.";
            }

            remaining = remaining[charactersConsumed..];
        }

        if (path[0] is '\\' or '/' || (path.Length >= 2 && path[1] == ':'))
        {
            return "An entry path must be relative to its selected root.";
        }

        foreach (Range range in path.SplitAny("\\/"))
        {
            ReadOnlySpan<char> component = path[range];
            if (component.Length is 0 or > 255
                || component is "." or ".."
                || component[^1] is ' ' or '.'
                || component.ContainsAny("\"<>|:?*")
                || IsReserved(component))
            {
                return "An entry path contains an unsupported Windows path component.";
            }

            foreach (char character in component)
            {
                if (char.IsControl(character))
                {
                    return "An entry path contains an unsupported Windows path component.";
                }
            }
        }

        return null;
    }

    public static string NormalizeParent(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        return relativePath.Length == 0 ? string.Empty : Normalize(relativePath);
    }

    public static string NormalizeKey(string relativePath)
    {
        return Normalize(relativePath).ToUpperInvariant();
    }

    public static string NormalizeParentKey(string relativePath)
    {
        return NormalizeParent(relativePath).ToUpperInvariant();
    }

    public static bool HasShortAliasComponent(ReadOnlySpan<char> path)
    {
        foreach (Range range in path.Split('\\'))
        {
            ReadOnlySpan<char> component = path[range];
            int dot = component.IndexOf('.');
            ReadOnlySpan<char> stem = dot < 0 ? component : component[..dot];
            ReadOnlySpan<char> extension = dot < 0 ? default : component[(dot + 1)..];
            if (stem.Length > 8 || extension.Length > 3 || extension.Contains('.'))
            {
                continue;
            }

            for (int i = 1; i < stem.Length; i++)
            {
                if (stem[i - 1] == '~' && char.IsAsciiDigit(stem[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsReserved(ReadOnlySpan<char> component)
    {
        int dot = component.IndexOf('.');
        ReadOnlySpan<char> stem = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        if (ReservedNames.GetAlternateLookup<ReadOnlySpan<char>>().Contains(stem))
        {
            return true;
        }

        return stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && (stem[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3');
    }
}
