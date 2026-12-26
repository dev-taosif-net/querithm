using MySqlConnector;
using Querithm.Contract;
using Querithm.Providers.MySql;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.Integration;

/// <summary><see cref="TornCatalogReadTests"/> on the servers: real tables fit together, and one replaced between two reads is read again at once.</summary>
public class TornCatalogReadIntegrationTests
{
    const string Own = "q_torn", Late = "CREATE TABLE late (id INT PRIMARY KEY, name VARCHAR(50))",
        Leaf = "CREATE TABLE leaf (late_id INT, CONSTRAINT fk_leaf FOREIGN KEY (late_id) REFERENCES late (id)) COMMENT = 'one key only'", Func = "CREATE TABLE func (a INT, KEY by_sum ((a + 1)))";

    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mysql97")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task A_table_replaced_while_the_catalog_is_read_keeps_its_parts_and_no_other_is_read_twice(string engine)
    {
        var (port, password) = engine == "tidb" ? (TiDbIntegrationTests.ProfileFor().Port!.Value, TestHost.TiDbPassword) : (MySqlIntegrationTests.Port(engine), TestHost.MySqlPassword);
        async Task<MySqlConnection> Open(string user, string secret, string? database)
        {
            var c = new MySqlConnection($"Server=127.0.0.1;Port={port};User ID={user};Password={secret};SslMode=Required;Pooling=False" + (database == null ? "" : ";Database=" + database));
            await c.OpenAsync();
            return c;
        }
        static async Task Exec(MySqlConnection c, params string[] statements)
        {
            foreach (var sql in statements)
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }
        }
        MySqlMetadata metadata = engine == "tidb" ? new TiDbMetadata() : new MySqlMetadata();
        await using var admin = await Open("root", password, null);
        const string user = "'q_torn_u'@'%'";
        var tables = new List<(string Name, string Create)> { ("leaf", Leaf) };
        if (engine != "mariadb") tables.Add(("func", Func));
        var secret = Guid.NewGuid().ToString("N") + "aA1!";
        try
        {
            await Exec(admin, "DROP DATABASE IF EXISTS " + Own, "CREATE DATABASE " + Own, "USE " + Own, Late,
                "CREATE TABLE plain (a INT)", "CREATE TABLE one (a INT NULL, UNIQUE KEY (a))", "CREATE TABLE comp (a INT, b INT, c INT, PRIMARY KEY (a, b), KEY (c))",
                Leaf, "CREATE TABLE pre (t VARCHAR(200), KEY (t(20)))",
                "CREATE VIEW v AS SELECT id, name FROM late", "DROP USER IF EXISTS " + user, $"CREATE USER {user} IDENTIFIED BY '{secret}'", $"GRANT SELECT (a) ON {Own}.comp TO {user}", $"GRANT SELECT ON {Own}.late TO {user}");
            if (engine.StartsWith("mysql", StringComparison.Ordinal)) await Exec(admin, "CREATE TABLE unseen (a INT, KEY (a) INVISIBLE)");
            if (engine != "mariadb") await Exec(admin, Func);
            if (engine != "tidb") await Exec(admin, "CREATE TABLE words (t TEXT, FULLTEXT KEY (t)) ENGINE = MyISAM");

            // Two tables whose names differ only in case, where the server keeps them apart: each counted for itself.
            await using (var cased = admin.CreateCommand())
            {
                cased.CommandText = "SELECT @@lower_case_table_names";
                if (engine != "tidb" && Convert.ToInt32(await cased.ExecuteScalarAsync()) == 0)
                    await Exec(admin, "CREATE TABLE Twin (id INT PRIMARY KEY)", "CREATE TABLE twin (id INT PRIMARY KEY, up INT, KEY (up), FOREIGN KEY (up) REFERENCES Twin (id))");
            }

            // Nobody in between: everything fits together, also what a login may see a part of only (one column of a table).
            foreach (var (name, pass) in new[] { ("root", password), ("q_torn_u", secret) })
            {
                await using var c = await Open(name, pass, Own);
                var stamps = await metadata.GetStampsAsync(c, default);
                var columnReads = 0;
                await using var watched = WatchedReads.Over(c, sql => { if (sql.Contains("CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION", StringComparison.Ordinal)) columnReads++; return Task.CompletedTask; });
                var all = await metadata.GetDetailsAsync(watched, [.. stamps.Select(s => s.Id)], default);
                Assert.NotEmpty(all.Indexes);
                Assert.Empty(all.ReadAgain!);
                Assert.Equal(1, columnReads);
            }

            await using var reader = await Open("root", password, Own);
            // Each table replaced while its indexes are read, its foreign keys, or everything after its columns; "func" has a key by an expression only.
            foreach (var (table, create) in tables)
                foreach (var gap in new[] { "information_schema.STATISTICS", "information_schema.KEY_COLUMN_USAGE", "" })
                {
                    var id = MySqlMetadata.IdOf(Own, "rel", table);
                    async Task<long> Marker() => (await metadata.GetStampsAsync(reader, default)).Single(s => s.Id == id).Marker;
                    var (was, whole) = (await Marker(), await metadata.GetDetailsAsync(reader, [id], default));
                    bool gone = false, back = false;
                    static bool Last(string sql) => sql.Contains("information_schema.TABLES", StringComparison.Ordinal);
                    await using var torn = WatchedReads.Over(reader,
                        async sql =>
                        {
                            if (gone || !(gap.Length > 0 ? sql.Contains(gap, StringComparison.Ordinal) : sql.Contains("information_schema.STATISTICS", StringComparison.Ordinal))) return;
                            gone = true;
                            await Exec(admin, "DROP TABLE " + table);
                        },
                        async sql =>
                        {
                            if (back || !gone || !(gap.Length > 0 ? sql.Contains(gap, StringComparison.Ordinal) : Last(sql))) return;
                            back = true;
                            await Exec(admin, create);
                        });
                    var details = await metadata.GetDetailsAsync(torn, [id], default);
                    Assert.True(gone && back, $"{table} {gap}");
                    Assert.Equal(whole.Columns, details.Columns);
                    Assert.Equal(whole.Indexes.Select(i => (i.Name, i.Primary, string.Join(",", i.Columns))), details.Indexes.Select(i => (i.Name, i.Primary, string.Join(",", i.Columns))));
                    Assert.Equal(whole.Fks.Select(k => k.Name), details.Fks.Select(k => k.Name));
                    Assert.Equal(whole.Comments!, details.Comments!);
                    Assert.Empty(details.ReadAgain!);
                    Assert.Equal(was, await Marker()); // so the marker alone never has it read again
                }
        }
        finally { await Exec(admin, "DROP DATABASE IF EXISTS " + Own, "DROP USER IF EXISTS " + user); }
    }
}
