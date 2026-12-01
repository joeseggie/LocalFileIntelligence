using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal static class SqliteExclusionPolicy
{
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
