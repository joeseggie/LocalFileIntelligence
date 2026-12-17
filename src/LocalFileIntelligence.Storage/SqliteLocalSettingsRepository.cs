using System.Text.Json;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using Microsoft.Data.Sqlite;

namespace LocalFileIntelligence.Storage;

internal sealed class SqliteLocalSettingsRepository(SqliteConnectionFactory factory) : ILocalSettingsRepository
{
    internal const string Key = "local_index_settings";
    private const int SchemaVersion = 1;
    private const int MaximumValueBytes = 4096;

    public async Task<LocalSettingsRead> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteConnectionLease lease = await factory.OpenHealthReaderAsync(cancellationToken).ConfigureAwait(false);
            return await ReadAsync(lease.Connection, null, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException error) when (IsBusy(error))
        {
            return new(LocalSettingsStatus.Busy);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException
            or InstalledStorageGuardException or SqliteConnectionFactory.ConnectionSettingsException)
        {
            return new(LocalSettingsStatus.Unavailable);
        }
    }

    public async Task<LocalSettingsWrite> SaveAsync(int? intervalMinutes, Guid? expectedRevision, bool resetMalformed,
        IpcCredential credential, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (resetMalformed ? intervalMinutes is not null || expectedRevision.HasValue
            : intervalMinutes is not int minutes || !LocalIndexSettings.IsValidInterval(minutes) || !expectedRevision.HasValue)
        {
            throw new ArgumentException("The local settings edit is invalid.");
        }

        await using SqliteConnectionLease lease = await factory.OpenWriterAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction tx = lease.Connection.BeginTransaction(deferred: false);
        if (!await SqliteIpcAuthorizationReader.IsCurrentControlAsync(tx, credential, cancellationToken).ConfigureAwait(false))
        {
            return new(new(LocalSettingsStatus.Denied));
        }

        LocalSettingsRead current = await ReadAsync(lease.Connection, tx, cancellationToken).ConfigureAwait(false);
        if (resetMalformed)
        {
            if (current.Status != LocalSettingsStatus.Malformed)
            {
                return new(current.Status == LocalSettingsStatus.Current ? new(LocalSettingsStatus.Conflict) : current);
            }
        }
        else if (current.Settings is not { } saved)
        {
            return new(current);
        }
        else if (saved.Revision != expectedRevision)
        {
            return new(new(LocalSettingsStatus.Conflict));
        }
        else if (saved.IntervalMinutes == intervalMinutes)
        {
            return new(current);
        }

        LocalIndexSettings updated = new(intervalMinutes ?? LocalIndexSettings.DefaultInterval, Guid.NewGuid());
        await using SqliteCommand command = lease.Connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            """
            INSERT INTO settings (name, value_json, updated_at) VALUES ($name, $value, $at)
            ON CONFLICT(name) DO UPDATE SET value_json = excluded.value_json, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$name", Key);
        command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(new
        {
            schemaVersion = SchemaVersion,
            intervalMinutes = updated.IntervalMinutes,
            revision = updated.Revision,
        }));
        command.Parameters.AddWithValue("$at", UtcTimestamp.Format(now));
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidDataException("The local settings row was not written.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return new(new(LocalSettingsStatus.Current, updated), Committed: true);
    }

    internal static bool IsBusy(SqliteException error) => (error.SqliteErrorCode & 0xFF) is 5 or 6;

    private static async Task<LocalSettingsRead> ReadAsync(SqliteConnection connection, SqliteTransaction? tx, CancellationToken token)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            """
            SELECT CASE WHEN length(CAST(value_json AS BLOB)) <= $limit THEN value_json END
            FROM settings WHERE name = $name;
            """;
        command.Parameters.AddWithValue("$name", Key);
        command.Parameters.AddWithValue("$limit", MaximumValueBytes);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) switch
        {
            null => new(LocalSettingsStatus.Current, LocalIndexSettings.Default),
            string value => Parse(value),
            _ => new(LocalSettingsStatus.Unsupported),
        };
    }

    private static LocalSettingsRead Parse(string value)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(value, new() { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(LocalSettingsStatus.Unsupported);
            }

            Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
            bool duplicateMember = false;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (!fields.TryAdd(property.Name, property.Value))
                {
                    if (property.Name == "schemaVersion")
                    {
                        return new(LocalSettingsStatus.Unsupported);
                    }

                    duplicateMember = true;
                }
            }

            if (!fields.TryGetValue("schemaVersion", out JsonElement schema) || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out int version) || version != SchemaVersion)
            {
                return new(LocalSettingsStatus.Unsupported);
            }

            if (duplicateMember || fields.Count != 3 || !fields.TryGetValue("intervalMinutes", out JsonElement interval)
                || interval.ValueKind != JsonValueKind.Number || !interval.TryGetInt32(out int minutes)
                || !LocalIndexSettings.IsValidInterval(minutes) || !fields.TryGetValue("revision", out JsonElement revision)
                || revision.ValueKind != JsonValueKind.String || !revision.TryGetGuid(out Guid token) || token == Guid.Empty)
            {
                return new(LocalSettingsStatus.Malformed);
            }

            return new(LocalSettingsStatus.Current, new(minutes, token));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return new(LocalSettingsStatus.Unsupported);
        }
    }
}
