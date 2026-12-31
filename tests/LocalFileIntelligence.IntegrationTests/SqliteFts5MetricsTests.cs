using LocalFileIntelligence.Storage;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SqliteFts5MetricsTests
{
    [WindowsTheory]
    [InlineData(false, "f_docsize", "sz")]
    [InlineData(true, "f_content", "c0")]
    public void NativeCallbacksCanBeInterruptedAndAReopenedConnectionStillWorks(bool excerpt, string readTable, string readColumn)
    {
        using (SqliteConnection connection = Open())
        {
            sqlite3 handle = connection.Handle ?? throw new InvalidOperationException();
            using CancellationTokenSource stop = new();
            using var interrupt = stop.Token.Register(() => raw.sqlite3_interrupt(handle));
            int calls = 0;
            strdelegate_authorizer authorizer = (_, action, table, column, _, _) =>
            {
                if (action == raw.SQLITE_READ && table == readTable && column == readColumn)
                {
                    // These lookups are prepared lazily by xColumnSize or xColumnText inside the auxiliary.
                    calls++;
                    stop.Cancel();
                }

                return raw.SQLITE_OK;
            };
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_set_authorizer(handle, authorizer, null));
            using SqliteCommand search = Search(connection, excerpt);
            Assert.Equal(raw.SQLITE_INTERRUPT, Assert.Throws<SqliteException>(() => search.ExecuteScalar()).SqliteErrorCode);
            Assert.True(calls > 0);
        }

        using SqliteConnection reopened = Open();
        using SqliteCommand scored = Search(reopened, excerpt);
        if (excerpt)
        {
            Assert.Equal(9L, Assert.IsType<long>(scored.ExecuteScalar()));
        }
        else
        {
            Assert.True(Assert.IsType<double>(scored.ExecuteScalar()) < 0);
        }
    }

    private static SqliteCommand Search(SqliteConnection connection, bool excerpt)
    {
        SqliteCommand score = connection.CreateCommand();
        score.CommandText = excerpt
            ? "SELECT lfi_excerpt_range(f) FROM f WHERE f MATCH 'synthetic';"
            : "SELECT lfi_bm25(f, 2, 1.5, 1) FROM f WHERE f MATCH 'synthetic';";
        return score;
    }

    private static SqliteConnection Open()
    {
        SqliteConnection connection = new("Data Source=:memory:;Pooling=False");
        connection.Open();
        using SqliteCommand setup = connection.CreateCommand();
        setup.CommandText = "CREATE VIRTUAL TABLE f USING fts5(t); INSERT INTO f VALUES ('synthetic synthetic'), ('other');";
        setup.ExecuteNonQuery();
        SqliteFts5Metrics.Register(connection);
        return connection;
    }
}
