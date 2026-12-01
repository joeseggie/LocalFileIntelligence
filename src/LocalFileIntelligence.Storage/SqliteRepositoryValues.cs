using System.Globalization;

namespace LocalFileIntelligence.Storage;

internal static class SqliteRepositoryValues
{
    private const int MaximumErrorMessageLength = 2048;

    public static string FormatTimestamp(DateTimeOffset value)
    {
        return value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }

    public static void ValidateErrorMessage(string? errorMessage)
    {
        if (errorMessage?.Length > MaximumErrorMessageLength)
        {
            throw new ArgumentOutOfRangeException(nameof(errorMessage));
        }
    }
}
