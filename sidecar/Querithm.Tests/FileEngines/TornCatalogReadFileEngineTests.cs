using System.Data.Common;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.DuckDb;
using Querithm.Providers.Sqlite;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.FileEngines;

/// <summary><see cref="TornCatalogReadTests"/> on files: another tab replaces a table by one of the same definition between two of the catalog's reads.</summary>
public sealed class TornCatalogReadFileEngineTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("qtorn-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    static async Task Exec(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    async Task<DuckDBConnection> Duck()
    {
        var c = new DuckDBConnection($"Data Source={Path.Combine(_dir, "t.duckdb")}");
        await c.OpenAsync();
        return c;
    }

    async Task<SqliteConnection> Lite()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "t.db"), Pooling = false, DefaultTimeout = 1 }.ToString());
        await c.OpenAsync();
        return c;
    }

    const string DuckTable = "CREATE TABLE late (id INTEGER PRIMARY KEY, name VARCHAR UNIQUE)";

    /// <summary>
    /// Wherever the gap falls, a table is read whole or not at all (no columns: the next refresh reads it, as MetadataService does for every
    /// engine). The other tab is never held up, its CHECKPOINT included.
    /// </summary>
    [Fact]
    public async Task DuckDb_a_table_replaced_between_two_reads_is_read_whole_or_not_at_all()
    {
        await using var tab = await Duck();
        await using var other = await Duck();
        await Exec(tab, DuckTable);
        DuckDbMetadata.Remember(tab, "t"); // as the provider's open does; the watched connection stands for the tab's
        var metadata = new DuckDbMetadata();
        var stamp = (await metadata.GetStampsAsync(tab, default)).Single(s => s.Name == "late");
        int whole = 0, statements = 0;
        for (int from = 1, n = 1; from <= n; from++)
            for (var to = from; to <= n; to++)
            {
                int started = 0, ended = 0;
                await using var watched = WatchedReads.Over(tab,
                    async _ => { if (++started == from) { await Exec(other, "ALTER TABLE late RENAME TO late_old"); await Exec(other, "CHECKPOINT"); } },
                    async _ => { if (++ended == to) { await Exec(other, DuckTable); await Exec(other, "INSERT INTO late VALUES (1, 'a')"); await Exec(other, "CHECKPOINT"); } });
                DuckDbMetadata.Remember(watched, "t");
                var details = await metadata.GetDetailsAsync(watched, [stamp.Id], default);
                n = statements = started;
                if (details.Columns.Count > 0)
                {
                    whole++;
                    Assert.Equal(["id", "name"], details.Columns.Select(c => c.Name));
                    Assert.Equal([true, false], details.Indexes.Select(i => i.Primary));
                }
                else Assert.Empty(details.Indexes);
                if (ended < to) await Exec(other, DuckTable);
                Assert.Equal(stamp.Marker, (await metadata.GetStampsAsync(tab, default)).Single(s => s.Name == "late").Marker); // the marker says nothing of it
                await Exec(other, "DROP TABLE late_old");
            }
        Assert.True(statements > 1 && whole > 0);
        Assert.Equal(TxState.None, await new DuckDbTransactions().StateAsync(tab, default));
    }

    const string LiteTable = "CREATE TABLE late (id INTEGER PRIMARY KEY, name TEXT, parent_id INTEGER REFERENCES parent (id)); CREATE UNIQUE INDEX ix_late ON late (name)";

    [Theory]
    [InlineData("pragma_index_list", false)]
    [InlineData("pragma_foreign_key_list", false)]
    [InlineData("pragma_index_list", true)]
    [InlineData("pragma_foreign_key_list", true)]
    public async Task Sqlite_a_table_replaced_between_two_reads_keeps_its_indexes_and_foreign_keys(string at, bool wal)
    {
        await using var tab = await Lite();
        await using var other = await Lite();
        await Exec(tab, (wal ? "PRAGMA journal_mode = WAL; " : "") + "CREATE TABLE parent (id INTEGER PRIMARY KEY); " + LiteTable);
        var metadata = new SqliteMetadata();
        var stamp = (await metadata.GetStampsAsync(tab, default)).Single(s => s.Name == "late");
        bool gone = false, back = false;
        await using var torn = WatchedReads.Over(tab,
            async sql => { if (!gone && sql.Contains(at, StringComparison.Ordinal)) { gone = true; await Exec(other, "DROP TABLE late"); } },
            async sql => { if (!back && sql.Contains(at, StringComparison.Ordinal)) { back = true; await Exec(other, LiteTable); } });

        var details = await metadata.GetDetailsAsync(torn, [stamp.Id], default);

        Assert.True(gone && back);
        Assert.Equal(["id", "name", "parent_id"], details.Columns.Select(c => c.Name));
        Assert.Equal(["PRIMARY KEY", "ix_late"], details.Indexes.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal("parent_id", Assert.Single(Assert.Single(details.Fks).Columns).Parent);
        Assert.Empty(details.ReadAgain ?? []);
        Assert.Equal(stamp.Marker, (await metadata.GetStampsAsync(tab, default)).Single(s => s.Name == "late").Marker);
    }

    [Fact]
    public async Task Sqlite_a_schema_that_changes_during_every_read_is_read_again_by_the_next_refresh()
    {
        await using var tab = await Lite();
        await using var other = await Lite();
        await Exec(tab, "CREATE TABLE a (id INTEGER PRIMARY KEY); CREATE TABLE b (id INTEGER PRIMARY KEY)");
        var metadata = new SqliteMetadata();
        var stamps = await metadata.GetStampsAsync(tab, default);
        var n = 0;
        await using var busy = WatchedReads.Over(tab, sql => sql.Contains("pragma_index_list", StringComparison.Ordinal) ? Exec(other, $"CREATE TABLE other_{++n} (x)") : Task.CompletedTask);
        var details = await metadata.GetDetailsAsync(busy, [.. stamps.Select(s => s.Id)], default);
        Assert.Equal(1 + SqliteMetadata.Rereads, n);
        Assert.Equal(stamps.Select(s => s.Id).Order(), details.ReadAgain!.Order());
        // Rows written meanwhile change no schema: read once.
        var reads = 0;
        await using var rows = WatchedReads.Over(tab, sql =>
        {
            if (!sql.Contains("pragma_index_list", StringComparison.Ordinal)) return Task.CompletedTask;
            reads++;
            return Exec(other, "INSERT INTO a DEFAULT VALUES");
        });
        Assert.Empty((await metadata.GetDetailsAsync(rows, [.. stamps.Select(s => s.Id)], default)).ReadAgain ?? []);
        Assert.Equal(1, reads);
    }
}
