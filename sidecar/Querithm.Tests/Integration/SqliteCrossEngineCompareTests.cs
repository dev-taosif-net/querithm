using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Providers.MySql;
using Querithm.Providers.Postgres;
using Querithm.Tests.FileEngines;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D1: data compare between a SQLite file and the real PostgreSQL and MySQL fixtures (QUERITHM_IT): typed values
/// (exact numbers, booleans, timestamps, GUIDs, binary, floats) meet SQLite's storage classes, the sync script runs on
/// each side in turn, and a compare after it finds nothing.
/// </summary>
[Collection("datacompare")]
public class SqliteCrossEngineCompareTests
{
    const string Pg = "pg", My = "mysql";

    static async Task<(SqliteHost H, Profile Server, string ServerSid, string Database, Profile File, string FileSid, string FilePath)> OpenAsync(string engine, string serverSetup, string fileSetup)
    {
        var h = new SqliteHost(new PostgresProvider(), new MySqlProvider());
        Profile server;
        string sid, db;
        if (engine == Pg)
        {
            db = "postgres";
            server = await h.Rpc.ProfileSave(new Profile
            {
                Id = "", Name = "Fixture PG", Engine = Engine.Pg, Host = TestHost.PgHost, Port = 54329, Auth = AuthKind.Password, Username = "postgres",
                Environment = EnvironmentKind.Dev, TlsMode = TlsMode.Prefer, DatabaseDefault = db,
            });
            sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = server.Id, Secret = TestHost.PgPassword, Database = db })).SessionId;
        }
        else
        {
            await MySqlIntegrationTests.EnsureDatabaseAsync("mysql");
            db = MySqlIntegrationTests.Db("mysql");
            server = await h.Rpc.ProfileSave(MySqlIntegrationTests.ProfileFor("mysql"));
            sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = server.Id, Secret = TestHost.MySqlPassword })).SessionId;
        }
        await Ok(h, sid, serverSetup);
        var path = h.NewDatabase("cross.db", fileSetup);
        var (file, fileSid) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite, grantId: "gx");
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = server.Id, Database = db, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(server.Id, db);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = file.Id, Database = "main", SessionId = fileSid, Full = true });
        await h.Services.Metadata.WaitAsync(file.Id, "main", fileSid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        return (h, server, sid, db, file, fileSid, path);
    }

    static async Task Ok(SqliteHost h, string sid, string sql)
    {
        var (done, _, id) = await h.RunAsync(sid, sql);
        Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)) + done.Error?.Message + "\n" + sql);
    }

    static async Task<DataCompareProgressEvent> CompareAsync(SqliteHost h, DataCompareParams p, Action<DataCompareStart>? started = null)
    {
        var start = await h.Rpc.DataCompareStart(p);
        started?.Invoke(start);
        for (var i = 0; i < 600; i++)
        {
            if (h.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done) is { } done) return done;
            await Task.Delay(50);
        }
        throw new TimeoutException("data compare did not finish");
    }

    static string ServerTable(string engine) => engine == Pg
        ? """
          DROP TABLE IF EXISTS q_sqlite_x;
          CREATE TABLE q_sqlite_x (id int PRIMARY KEY, name text, price numeric(10,2), ok boolean, at timestamp(0), g uuid, b bytea, fl float8);
          INSERT INTO q_sqlite_x VALUES
            (1, 'one', 1.50, true, '2026-10-21 10:00:00', '6f9619ff-8b86-d011-b42d-00c04fc964ff', '\x0102', 0.1),
            (2, 'two', 2.00, false, NULL, NULL, NULL, 1e10),
            (3, 'three', 3.25, true, '2026-01-01 00:00:00', NULL, '\xff', NULL),
            (4, 'server only', 4.00, NULL, NULL, NULL, NULL, NULL);
          """
        : """
          DROP TABLE IF EXISTS q_sqlite_x;
          CREATE TABLE q_sqlite_x (id INT PRIMARY KEY, name VARCHAR(40), price DECIMAL(10,2), ok BOOLEAN, at DATETIME, g CHAR(36), b VARBINARY(10), fl DOUBLE);
          INSERT INTO q_sqlite_x VALUES
            (1, 'one', 1.50, TRUE, '2026-10-21 10:00:00', '6f9619ff-8b86-d011-b42d-00c04fc964ff', X'0102', 0.1),
            (2, 'two', 2.00, FALSE, NULL, NULL, NULL, 1e10),
            (3, 'three', 3.25, TRUE, '2026-01-01 00:00:00', NULL, X'FF', NULL),
            (4, 'server only', 4.00, NULL, NULL, NULL, NULL, NULL);
          """;

    // The file holds the same values in SQLite's classes (1.5 real, 1 for true, text timestamps and GUIDs, blobs; a MySQL
    // CHAR(36) GUID is text, so its case counts there), except
    // row 3 (another name and blob), row 4 (missing) and row 5 (only in the file).
    const string FileTable = """
        CREATE TABLE q_sqlite_x (id INTEGER PRIMARY KEY, name TEXT, price REAL, ok INTEGER, at TEXT, g TEXT, b BLOB, fl REAL);
        INSERT INTO q_sqlite_x VALUES
          (1, 'one', 1.5, 1, '2026-10-21 10:00:00', '6f9619ff-8b86-d011-b42d-00c04fc964ff', x'0102', 0.1),
          (2, 'two', 2.0, 0, NULL, NULL, NULL, 10000000000.0),
          (3, 'THREE', 3.25, 1, '2026-01-01 00:00:00', NULL, x'fe', NULL),
          (5, 'file only', 5.0, 0, NULL, NULL, NULL, NULL);
        """;

    [IntegrationTheory]
    [InlineData(Pg)]
    [InlineData(My)]
    public async Task A_server_table_and_a_sqlite_file_compare_and_sync_both_ways(string engine)
    {
        var (h, server, sid, db, _, fileSid, path) = await OpenAsync(engine, ServerTable(engine), FileTable);
        await using var _h = h;
        var serverSide = new DataCompareSide { SessionId = sid, Database = db, Schema = engine == Pg ? "public" : db, Table = "q_sqlite_x" };
        var fileSide = new DataCompareSide { SessionId = fileSid, Database = "main", Schema = "main", Table = "q_sqlite_x" };

        // Server → file: equal values in other forms are equal (scale, GUID case, booleans, blobs, timestamps).
        DataCompareStart? start = null;
        var done = await CompareAsync(h, new DataCompareParams { Source = serverSide, Target = fileSide }, s => start = s);
        Assert.Null(done.Error);
        Assert.Equal((2L, 1L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start!.CompareId, Delete = true });
        await Ok(h, fileSid, sync.Sql);
        var again = await CompareAsync(h, new DataCompareParams { Source = serverSide, Target = fileSide });
        Assert.Equal((4L, 0L, 0L, 0L), (again.Identical, again.Different, again.SourceOnly, again.TargetOnly));
        using (var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT typeof(price) || ',' || typeof(b) || ',' || typeof(ok) FROM q_sqlite_x WHERE id = 3";
            Assert.Equal("real,blob,integer", cmd.ExecuteScalar());
        }

        // File → server: a change made in the file reaches the server through its own literals.
        await Ok(h, fileSid, "UPDATE q_sqlite_x SET name = 'changed', b = x'0a0b', ok = 0 WHERE id = 1; INSERT INTO q_sqlite_x VALUES (6, 'six', 6.5, 1, '2026-02-02 02:02:02', NULL, x'00', 0.5);");
        var back = await CompareAsync(h, new DataCompareParams { Source = fileSide, Target = serverSide }, s => start = s);
        Assert.Null(back.Error);
        Assert.Equal((1L, 1L), (back.Different, back.SourceOnly));
        var serverSync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start!.CompareId });
        await Ok(h, sid, serverSync.Sql);
        var last = await CompareAsync(h, new DataCompareParams { Source = fileSide, Target = serverSide });
        Assert.Equal((5L, 0L, 0L, 0L), (last.Identical, last.Different, last.SourceOnly, last.TargetOnly));
        await Ok(h, sid, "DROP TABLE q_sqlite_x");
    }

    [IntegrationTheory]
    [InlineData(Pg)]
    [InlineData(My)]
    public async Task A_sqlite_key_holding_text_is_refused_against_a_server_integer_key(string engine)
    {
        var (h, server, sid, db, _, fileSid, _) = await OpenAsync(engine, ServerTable(engine),
            "CREATE TABLE q_sqlite_x (id NOT NULL UNIQUE, name TEXT); INSERT INTO q_sqlite_x VALUES (1, 'one'), ('two', 'two');");
        await using var _h = h;
        var done = await CompareAsync(h, new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = db, Schema = engine == Pg ? "public" : db, Table = "q_sqlite_x" },
            Target = new DataCompareSide { SessionId = fileSid, Database = "main", Schema = "main", Table = "q_sqlite_x" }, Key = ["id"],
        });
        Assert.Equal("Key column id holds text values in the target (SQLite), which the other side's integer key cannot match.", done.Error);
        await Ok(h, sid, "DROP TABLE q_sqlite_x");
    }
}
