using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal static class SqliteExclusionPolicy
{
    internal const string MarkValues =
        "indexing_status = 'excluded', extraction_status = 'pending', sha256 = NULL, last_indexed_at = NULL";
    private const string MarkEntries =
        $"""
        UPDATE file_entries SET {MarkValues}
        WHERE root_id = $root_id AND is_deleted = 0 AND indexing_status <> 'excluded' AND
        """;

    internal const string MarkExact = MarkEntries + " path_key = $key;";
    internal static readonly string MarkDescendants = $"{MarkEntries} {DescendantRange("path_key", "$key")};";

    internal static readonly string ResetUnmatched =
        $"""
        UPDATE file_entries AS f SET indexing_status = 'pending'
        WHERE f.root_id = $root_id AND f.is_deleted = 0 AND f.indexing_status = 'excluded'
          AND NOT {Matches("f.root_id", "f.path_key")}
        """;

    internal static readonly string ResetExact = $"{ResetUnmatched} AND f.path_key = $key;";
    internal static readonly string ResetDescendants = $"{ResetUnmatched} AND {DescendantRange("f.path_key", "$key")};";

    internal static string DescendantRange(string path, string key) =>
        $"({path} >= ({key} || '\\') AND {path} < ({key} || ']'))";

    internal static string Matches(string root, string path) =>
        $"""
        EXISTS (
            SELECT 1 FROM excluded_paths AS x
            WHERE x.root_id = {root}
              AND (x.path_key = {path} OR (x.recursive = 1 AND {DescendantRange(path, "x.path_key")}))
        )
        """;

    internal static async Task<bool> IsExcludedAsync(
        SqliteConnection connection, SqliteTransaction transaction, long rootId, string pathKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Matches("$root_id", "$path_key")};";
        command.Parameters.AddWithValue("$root_id", rootId);
        command.Parameters.AddWithValue("$path_key", pathKey);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) switch
        {
            0L => false,
            1L => true,
            _ => throw new InvalidDataException("The exclusion check returned an invalid value."),
        };
    }
}
