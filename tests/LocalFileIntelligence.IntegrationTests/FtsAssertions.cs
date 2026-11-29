using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.IntegrationTests;

internal static class FtsAssertions
{
    internal static async Task<long[]> FtsRowIdsAsync(SqliteConnectionFactory factory, string term)
    {
        await using SqliteConnectionLease reader = await factory.OpenReaderAsync();
        return await FtsRowIdsAsync(reader.Connection, term);
    }

    internal static async Task<long[]> FtsRowIdsAsync(SqliteConnection connection, string term)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT rowid FROM file_contents_fts WHERE file_contents_fts MATCH $term ORDER BY rowid;";
        command.Parameters.AddWithValue("$term", term);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        List<long> rowIds = [];
        while (await reader.ReadAsync())
        {
            rowIds.Add(reader.GetInt64(0));
        }

        return rowIds.ToArray();
    }

    internal static async Task AssertFtsIntegrityAsync(SqliteConnectionFactory factory)
    {
        await using SqliteConnectionLease writer = await factory.OpenWriterAsync();
        await AssertFtsIntegrityAsync(writer.Connection);
    }

    internal static async Task AssertFtsIntegrityAsync(SqliteConnection writer)
    {
        await using SqliteCommand command = writer.CreateCommand();
        // Rank 1 compares the index to its external content but does not check the content's foreign keys.
        command.CommandText = "INSERT INTO file_contents_fts(file_contents_fts, rank) VALUES('integrity-check', 1);";
        await command.ExecuteNonQueryAsync();

        command.CommandText = "PRAGMA foreign_key_check;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        Assert.False(await reader.ReadAsync(), "SQLite reported a foreign-key violation.");
    }
}
