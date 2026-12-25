using System.Data;
using MySqlConnector;
using Querithm.Contract;
using Querithm.Providers.MySql;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.Integration;

/// <summary><see cref="TornCatalogReadTests"/> on the servers: what COLUMN_KEY says of real tables, and a table replaced between two reads.</summary>
public class TornCatalogReadIntegrationTests
{
    const string Own = "q_torn", Late = "CREATE TABLE late (id INT PRIMARY KEY, name VARCHAR(50))";

    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mysql97")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task A_table_replaced_while_the_catalog_is_read_is_read_again_and_no_other(string engine)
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
        // The catalog's reads as they are, with what another program does before and after one of them.
        static FakeDbConnection Reads(MySqlConnection real, string at = "", Func<Task>? before = null, Func<Task>? after = null) => new(async (cmd, ct) =>
        {
            var here = at.Length > 0 && cmd.CommandText.Contains(at, StringComparison.Ordinal);
            if (here && before != null) await before();
            var t = new DataTable();
            await using (var c = real.CreateCommand())
            {
                c.CommandText = cmd.CommandText;
                foreach (var p in cmd.Params) c.Parameters.AddWithValue(p.ParameterName, p.Value);
                await using var r = await c.ExecuteReaderAsync(ct);
                for (var i = 0; i < r.FieldCount; i++) t.Columns.Add("c" + i, typeof(object));
                while (await r.ReadAsync(ct)) { var row = new object[r.FieldCount]; r.GetValues(row); t.Rows.Add(row); }
            }
            if (here && after != null) await after();
            return new FakeResult([t]);
        });

        MySqlMetadata metadata = engine == "tidb" ? new TiDbMetadata() : new MySqlMetadata();
        await using var admin = await Open("root", password, null);
        const string user = "'q_torn_u'@'%'";
        var secret = Guid.NewGuid().ToString("N") + "aA1!";
        try
        {
            await Exec(admin, "DROP DATABASE IF EXISTS " + Own, "CREATE DATABASE " + Own, "USE " + Own, Late,
                "CREATE TABLE plain (a INT)", "CREATE TABLE one (a INT NULL, UNIQUE KEY (a))", "CREATE TABLE comp (a INT, b INT, c INT, PRIMARY KEY (a, b), KEY (c))",
                "CREATE TABLE child (id INT PRIMARY KEY, late_id INT, FOREIGN KEY (late_id) REFERENCES late (id))", "CREATE TABLE pre (t VARCHAR(200), KEY (t(20)))",
                "CREATE VIEW v AS SELECT id, name FROM late", "DROP USER IF EXISTS " + user, $"CREATE USER {user} IDENTIFIED BY '{secret}'", $"GRANT SELECT (a) ON {Own}.comp TO {user}", $"GRANT SELECT ON {Own}.late TO {user}");
            if (engine.StartsWith("mysql", StringComparison.Ordinal)) await Exec(admin, "CREATE TABLE func (a INT, KEY ((a + 1)))", "CREATE TABLE unseen (a INT, KEY (a) INVISIBLE)");
            if (engine != "tidb") await Exec(admin, "CREATE TABLE words (t TEXT, FULLTEXT KEY (t)) ENGINE = MyISAM");

            // Nobody in between: every key has its index. MariaDB shows a login that may read one column of a table the key, and no index.
            foreach (var (name, pass) in new[] { ("root", password), ("q_torn_u", secret) })
            {
                await using var c = await Open(name, pass, Own);
                var stamps = await metadata.GetStampsAsync(c, default);
                var all = await metadata.GetDetailsAsync(c, [.. stamps.Select(s => s.Id)], default);
                Assert.NotEmpty(all.Indexes);
                Assert.Equal(engine == "mariadb" && name != "root" ? ["comp"] : [], stamps.Where(s => all.ReadAgain!.Contains(s.Id)).Select(s => s.Name));
            }

            await using var reader = await Open("root", password, Own);
            var id = MySqlMetadata.IdOf(Own, "rel", "late");
            async Task<long> Marker() => (await metadata.GetStampsAsync(reader, default)).Single(s => s.Id == id).Marker;
            var was = await Marker();
            await using (var torn = Reads(reader, "information_schema.STATISTICS", () => Exec(admin, "RENAME TABLE late TO late_old"), () => Exec(admin, Late)))
            {
                var details = await metadata.GetDetailsAsync(torn, [id], default);
                Assert.Equal(["id", "name"], details.Columns.Select(x => x.Name));
                Assert.Empty(details.Indexes);
                Assert.Equal([id], details.ReadAgain!);
            }
            Assert.Equal(was, await Marker()); // so the marker alone never has it read again
            var whole = await metadata.GetDetailsAsync(Reads(reader), [id], default);
            Assert.True(Assert.Single(whole.Indexes).Primary);
            Assert.Empty(whole.ReadAgain!);
        }
        finally { await Exec(admin, "DROP DATABASE IF EXISTS " + Own, "DROP USER IF EXISTS " + user); }
    }
}
