using Querithm.Contract;
using Querithm.Core.Store;

namespace Querithm.Tests.Integration;

/// <summary>
/// Code audit follow-up 2026-11-26 against the SQL Server fixture (QUERITHM_IT=1): two schemas' foreign keys of the same
/// name stay apart (they were grouped by name, so one key got both keys' columns), and DDL inside an open transaction
/// reaches the snapshot when it commits — the PostgreSQL case is in <see cref="MetadataFreshnessIntegrationTests"/>.
/// </summary>
[Collection("mssql")]
public class SqlServerMetadataAuditIntegrationTests
{
    const string Db = "querithm_fresh";

    static async Task Ok(TestHost h, string sid, string sql)
    {
        var (done, _, id) = await h.RunAsync(sid, sql);
        Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)) + done.Error?.Message + "\n" + sql);
    }

    static async Task RefreshAsync(TestHost h, Profile p)
    {
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = Db, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, Db);
    }

    [IntegrationFact]
    public async Task Foreign_keys_of_the_same_name_in_two_schemas_keep_their_own_columns()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Mssql, Db);
        var (p, sid) = await h.OpenMssqlAsync(Db);
        foreach (var s in new[] { "q_fk_a", "q_fk_b" })
        {
            await Ok(h, sid, $"IF SCHEMA_ID('{s}') IS NULL EXEC('CREATE SCHEMA {s}')");
            await Ok(h, sid, $"""
                IF OBJECT_ID('{s}.child') IS NOT NULL DROP TABLE {s}.child;
                IF OBJECT_ID('{s}.parent') IS NOT NULL DROP TABLE {s}.parent;
                CREATE TABLE {s}.parent (id int PRIMARY KEY, code int NOT NULL UNIQUE);
                CREATE TABLE {s}.child (id int, {(s == "q_fk_a" ? "parent_id" : "parent_code")} int,
                    CONSTRAINT fk_same FOREIGN KEY ({(s == "q_fk_a" ? "parent_id" : "parent_code")}) REFERENCES {s}.parent ({(s == "q_fk_a" ? "id" : "code")}));
                """);
        }
        await RefreshAsync(h, p);
        var snap = h.Services.Metadata.Cache.Get(p.Id, Db)!;
        long Child(string schema) => snap.Objects.Single(o => o.Schema == schema && o.Name == "child").Id;
        var a = snap.Fks.Single(f => f.Parent == Child("q_fk_a"));
        var b = snap.Fks.Single(f => f.Parent == Child("q_fk_b"));
        Assert.Equal(("parent_id", "id"), (a.Columns.Single().Parent, a.Columns.Single().Referenced));
        Assert.Equal(("parent_code", "code"), (b.Columns.Single().Parent, b.Columns.Single().Referenced));
    }

    [IntegrationFact]
    public async Task A_table_created_inside_a_transaction_reaches_the_snapshot_when_it_commits()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Mssql, Db);
        var (p, sid) = await h.OpenMssqlAsync(Db);
        await Ok(h, sid, "IF OBJECT_ID('dbo.q_h11_new') IS NOT NULL DROP TABLE dbo.q_h11_new");
        await RefreshAsync(h, p);

        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        await Ok(h, sid, "CREATE TABLE dbo.q_h11_new (id int)");
        await h.Services.Metadata.WaitAsync(p.Id, Db);
        Assert.DoesNotContain(h.Services.Metadata.Cache.Get(p.Id, Db)!.Objects, o => o.Name == "q_h11_new");

        await h.Rpc.TxCommit(new SessionRef { SessionId = sid });
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!h.Services.Metadata.Cache.Get(p.Id, Db)!.Objects.Any(o => o.Name == "q_h11_new"))
        {
            Assert.True(DateTime.UtcNow < until, "the committed table never reached the snapshot (no refresh after the COMMIT)");
            await Task.Delay(50);
            await h.Services.Metadata.WaitAsync(p.Id, Db);
        }
        Assert.Equal(SnapshotStatus.Fresh, h.Services.Metadata.Store.GetSnapshotRow(p.Id, Db)!.Status);
    }

    /// <summary>
    /// Completion audit M25: a catalog read behind another session's open DDL transaction waited the refresh's whole
    /// 5-minute budget. It now fails within the lock timeout with a reason, and reads normally once the lock is gone.
    /// </summary>
    [IntegrationFact]
    public async Task A_catalog_locked_by_an_open_ddl_transaction_fails_fast_with_a_reason()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Mssql, Db);
        var (p, sid) = await h.OpenMssqlAsync(Db);
        await Ok(h, sid, "IF OBJECT_ID('dbo.q_m25_locked') IS NOT NULL DROP TABLE dbo.q_m25_locked");
        await RefreshAsync(h, p);

        // Another program's transaction, on its own connection: DDL run through the app inside its own transaction is
        // read when that transaction ends instead (H11), so it never reaches the lock.
        await using var other = new Microsoft.Data.SqlClient.SqlConnection(
            $"Server={TestHost.MssqlHost},{TestHost.MssqlPort};Database={Db};User ID=sa;Password={TestHost.MssqlPassword};TrustServerCertificate=True;Encrypt=Optional;Pooling=false");
        await other.OpenAsync();
        await using (var tx = await other.BeginTransactionAsync())
        {
            await using (var cmd = other.CreateCommand())
            {
                cmd.Transaction = (Microsoft.Data.SqlClient.SqlTransaction)tx;
                cmd.CommandText = "CREATE TABLE dbo.q_m25_locked (id int)";
                await cmd.ExecuteNonQueryAsync();
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // Polled, not awaited: a refresh queued behind one already running is not the task WaitAsync hands back.
            h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = Db, Full = true });
            SnapshotRow row;
            while ((row = h.Services.Metadata.Store.GetSnapshotRow(p.Id, Db)!).Status != SnapshotStatus.Error && sw.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(100);
            Assert.True(row.Status == SnapshotStatus.Error, $"{row.Status} after {sw.Elapsed}; locked table listed: {h.Services.Metadata.Store.Load(p.Id, Db).Objects.Any(o => o.Name == "q_m25_locked")}; "
                + string.Join(" | ", h.Notifier.Of<MetaUpdatedEvent>().Select(e => $"{e.Status} {e.Changed} {e.Full} {e.ElapsedMs:F0}")));
            Assert.Contains("another session holds a lock", row.Error);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"the read waited {sw.Elapsed}");
            await tx.RollbackAsync();
        }

        await RefreshAsync(h, p);
        Assert.Equal(SnapshotStatus.Fresh, h.Services.Metadata.Store.GetSnapshotRow(p.Id, Db)!.Status);
    }

    /// <summary>
    /// Completion audit Phase 1 item 7: MS_Description on a table, a column and a procedure reaches the snapshot, a changed
    /// one is read by an incremental refresh (an extended property moves no modify_date), indexes ride with the table, and
    /// a procedure's parameter defaults are read from its header.
    /// </summary>
    [IntegrationFact]
    public async Task Descriptions_indexes_and_parameter_defaults_reach_the_snapshot()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Mssql, Db);
        var (p, sid) = await h.OpenMssqlAsync(Db);
        await Ok(h, sid, """
            IF OBJECT_ID('dbo.q_p1_get') IS NOT NULL DROP PROCEDURE dbo.q_p1_get;
            IF OBJECT_ID('dbo.q_p1_orders') IS NOT NULL DROP TABLE dbo.q_p1_orders;
            CREATE TABLE dbo.q_p1_orders (id int CONSTRAINT q_p1_orders_pk PRIMARY KEY, code nvarchar(10) NOT NULL, amount decimal(12,2), [a,b] int);
            CREATE UNIQUE INDEX q_p1_orders_code ON dbo.q_p1_orders (code);
            CREATE INDEX q_p1_orders_comma ON dbo.q_p1_orders (amount DESC, [a,b]) INCLUDE (code);
            IF OBJECT_ID('dbo.q_p1_parts') IS NOT NULL DROP TABLE dbo.q_p1_parts;
            IF EXISTS (SELECT 1 FROM sys.partition_schemes WHERE name = 'q_p1_ps') DROP PARTITION SCHEME q_p1_ps;
            IF EXISTS (SELECT 1 FROM sys.partition_functions WHERE name = 'q_p1_pf') DROP PARTITION FUNCTION q_p1_pf;
            CREATE PARTITION FUNCTION q_p1_pf (int) AS RANGE LEFT FOR VALUES (100);
            CREATE PARTITION SCHEME q_p1_ps AS PARTITION q_p1_pf ALL TO ([PRIMARY]);
            CREATE TABLE dbo.q_p1_parts (id int NOT NULL, code nvarchar(10) NOT NULL) ON q_p1_ps (id);
            CREATE INDEX q_p1_parts_code ON dbo.q_p1_parts (code) ON q_p1_ps (id);
            EXEC sys.sp_addextendedproperty N'MS_Description', N'One row per order', N'SCHEMA', N'dbo', N'TABLE', N'q_p1_orders';
            EXEC sys.sp_addextendedproperty N'MS_Description', N'Gross', N'SCHEMA', N'dbo', N'TABLE', N'q_p1_orders', N'COLUMN', N'amount';
            """);
        await Ok(h, sid, """
            CREATE PROCEDURE dbo.q_p1_get @id int, @top int = 10, @name nvarchar(20) = N'a,b' /* comma inside */, @out int = NULL OUTPUT
            AS SELECT @id, @top, @name;
            """);
        await Ok(h, sid, "EXEC sys.sp_addextendedproperty N'MS_Description', N'Reads orders', N'SCHEMA', N'dbo', N'PROCEDURE', N'q_p1_get'");
        await RefreshAsync(h, p);
        var snap = h.Services.Metadata.Store.Load(p.Id, Db);
        Assert.True(snap.Error == null && snap.Objects.Any(o => o.Name == "q_p1_orders"),
            $"{snap.Status} {snap.Error} [{string.Join(", ", snap.Objects.Select(o => o.Name).Take(20))}]");
        var orders = snap.Objects.Single(o => o.Name == "q_p1_orders");
        Assert.Equal(["dbo"], snap.SearchPath); // M6: sa's default schema
        Assert.Equal("One row per order", orders.Comment);
        Assert.Equal("Gross", orders.Columns!.Single(c => c.Name == "amount").Comment);
        Assert.Null(orders.Columns!.Single(c => c.Name == "code").Comment);
        Assert.Equal("q_p1_orders_pk", orders.Indexes![0].Name);
        Assert.Contains(orders.Indexes, i => i.Name == "q_p1_orders_code" && i.IsUnique && i.Columns.SequenceEqual(["code"]));
        // Completion audit low item: the key columns were joined with ',' and split again, so `a,b` became two columns.
        Assert.Equal(["amount", "a,b"], orders.Indexes!.Single(i => i.Name == "q_p1_orders_comma").Columns);
        // Gemini review 2026-12-08: a partitioned index lists its partitioning column (key_ordinal 0) beside its key.
        var parts = snap.Objects.Single(o => o.Name == "q_p1_parts");
        Assert.Equal(["code"], parts.Indexes!.Single(i => i.Name == "q_p1_parts_code").Columns);
        var proc = snap.Objects.Single(o => o.Name == "q_p1_get");
        Assert.Equal("Reads orders", proc.Comment);
        Assert.Equal(
            [("@id", false, null), ("@top", true, "10"), ("@name", true, "N'a,b'"), ("@out", true, "NULL")],
            proc.Params!.Select(x => (x.Name, x.HasDefault, x.Default)).ToArray());

        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = Db, Full = false });
        await Ok(h, sid, "EXEC sys.sp_updateextendedproperty N'MS_Description', N'Changed', N'SCHEMA', N'dbo', N'TABLE', N'q_p1_orders'");
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = Db, Full = false });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, Db);
        Assert.Equal("Changed", h.Services.Metadata.Store.Load(p.Id, Db).Objects.Single(o => o.Name == "q_p1_orders").Comment);
    }
}
