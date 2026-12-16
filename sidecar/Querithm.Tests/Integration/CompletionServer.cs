using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ClickHouse.Driver.ADO;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace Querithm.Tests.Integration;

/// <summary>
/// One server engine of the fixture for the texts completion writes (CompletionOnServersTests): a connection of the test's own
/// to two databases made for it (on PostgreSQL one with a second schema, on Oracle two users), dropped again at the end. The
/// texts name them <c>shop</c> and <c>crm</c> (Oracle: APP and SALES); <see cref="Named"/> puts the real names in, so
/// suites that run at the same time never meet.
/// </summary>
internal sealed class CompletionServer : IAsyncDisposable
{
    public string Product { get; }
    readonly DbConnection _admin;
    readonly Dictionary<string, string> _names;
    DbConnection _db = null!;

    CompletionServer(string product, DbConnection admin)
    {
        (Product, _admin) = (product, admin);
        var id = Guid.NewGuid().ToString("N")[..8];
        _names = product == "oracle" ? new() { ["APP"] = $"QCS{id.ToUpperInvariant()}A", ["SALES"] = $"QCS{id.ToUpperInvariant()}S" } : new() { ["shop"] = $"qcs_{id}_shop", ["crm"] = $"qcs_{id}_crm" };
    }

    /// <summary>A text of the corpus with this server's names.</summary>
    public string Named(string sql) => _names.Aggregate(sql, (s, n) => Regex.Replace(s, $@"\b{n.Key}\b", n.Value));

    static string Pg(int port, string user, string password, string database) =>
        $"Host={(port == TestCockroach.Port ? "127.0.0.1" : TestHost.PgHost)};Port={port};Username={user};Password={password};Database={database};Pooling=false;Timeout=30;Command Timeout=30;SSL Mode={(port == TestCockroach.Port ? "Require" : "Prefer")}";

    static string MySql(string product, string? database) =>
        (product == "tiDb" ? TiDbIntegrationTests.Cs(database: null) : $"Server=127.0.0.1;Port={MySqlIntegrationTests.Port(product)};User ID=root;Password={TestHost.MySqlPassword};SslMode=Required;Pooling=False") + (database == null ? "" : $";Database={database}");

    static string Ora(string user, string password) => new OracleConnectionStringBuilder
    {
        DataSource = $"//127.0.0.1:{OracleIntegrationTests.Port}/{OracleIntegrationTests.Service}", UserID = user, Password = password, Pooling = false, ConnectionTimeout = 30,
    }.ConnectionString;

    static DbConnection Connect(string product, string? database) => product switch
    {
        "mssql" => new SqlConnection($"Server={TestHost.MssqlHost},{TestHost.MssqlPort};User ID=sa;Password={TestHost.MssqlPassword};Encrypt=true;TrustServerCertificate=true;Pooling=false;Database={database ?? "master"}"),
        "pg" => new NpgsqlConnection(Pg(54329, "postgres", TestHost.PgPassword, database ?? "postgres")),
        "cockroachDb" => new NpgsqlConnection(Pg(TestCockroach.Port, "querithm", TestCockroach.Password, database ?? TestCockroach.Database)),
        "oracle" => new OracleConnection(Ora("SYSTEM", FixtureSecrets.Password("oracle-admin"))),
        "clickHouse" => new ClickHouseConnection($"Host={TestClickHouse.Address};Port={TestClickHouse.HttpPort};Protocol=http;Username={TestClickHouse.Admin};Password={TestClickHouse.Password()};Database={database ?? TestClickHouse.Database}"),
        _ => new MySqlConnection(MySql(product, database)),
    };

    public static async Task<CompletionServer> OpenAsync(string product)
    {
        var s = new CompletionServer(product, Connect(product, null));
        try
        {
            await s._admin.OpenAsync();
            foreach (var name in s._names.Values)
            {
                if (product == "oracle")
                {
                    // Both schemas are one user's: the second is only written to by the admin, as a schema nobody signs in to.
                    await ExecAsync(s._admin, $"CREATE USER {name} NO AUTHENTICATION DEFAULT TABLESPACE USERS QUOTA 32M ON USERS");
                }
                else await ExecAsync(s._admin, $"CREATE DATABASE {name}");
            }
            s._db = product == "oracle" ? s._admin : Connect(product, s._names["shop"]);
            if (product == "oracle") await ExecAsync(s._db, $"ALTER SESSION SET CURRENT_SCHEMA = {s._names["APP"]}");
            else await s._db.OpenAsync();
            return s;
        }
        catch { await s.DisposeAsync(); throw; }
    }

    static async Task ExecAsync(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 60;
        await cmd.ExecuteNonQueryAsync();
    }

    public Task ExecAsync(string sql) => ExecAsync(_db, Named(sql));

    /// <summary>The rows, each as one line of text.</summary>
    public async Task<List<string>> RowsAsync(string sql)
    {
        await using var cmd = _db.CreateCommand();
        cmd.CommandText = Named(sql);
        cmd.CommandTimeout = 30;
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await r.ReadAsync())
        {
            var row = new StringBuilder();
            for (var i = 0; i < r.FieldCount; i++) row.Append(r.IsDBNull(i) ? "∅" : Text(r.GetValue(i))).Append('|');
            rows.Add(row.ToString());
        }
        return rows;
    }

    static string Text(object v) => v is System.Collections.IEnumerable list and not string ? $"[{string.Join(",", list.Cast<object?>().Select(x => x == null ? "∅" : Text(x)))}]" : Convert.ToString(v, CultureInfo.InvariantCulture)!;

    public async ValueTask DisposeAsync()
    {
        if (_db != null && _db != _admin) await _db.DisposeAsync();
        foreach (var name in _names.Values)
        {
            try
            {
                await ExecAsync(_admin, Product switch
                {
                    "oracle" => $"DROP USER {name} CASCADE",
                    "pg" => $"DROP DATABASE IF EXISTS {name} WITH (FORCE)",
                    "cockroachDb" => $"DROP DATABASE IF EXISTS {name} CASCADE",
                    _ => $"DROP DATABASE IF EXISTS {name}",
                });
            }
            catch (DbException) { /* never made, or the server is gone: the next database goes all the same */ }
        }
        await _admin.DisposeAsync();
    }
}
