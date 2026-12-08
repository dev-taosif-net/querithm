using Querithm.Contract;
using static Querithm.Tests.Integration.TiDbIntegrationTests;
using TiHost = Querithm.Tests.Integration.TiDbIntegrationTests.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D7 schema and data compare on the pinned TiDB 8.5.8 single server (QUERITHM_IT=1): MySQL's compare with TiDB's
/// catalog (clustered keys, AUTO_RANDOM, table options, TIDB_CHECK_CONSTRAINTS), the scripts run on TiDB, comparing again
/// finds only what TiDB cannot change in place, each with its reason.
/// </summary>
public sealed class TiDbCompareTests
{
    const string Src = "q_d7_sc_src", Tgt = "q_d7_sc_tgt";

    const string Source = """
        CREATE TABLE customer (
          id BIGINT AUTO_RANDOM(5) PRIMARY KEY CLUSTERED, email VARCHAR(100) NOT NULL, note TEXT,
          created DATETIME(3) NOT NULL DEFAULT CURRENT_TIMESTAMP(3) ON UPDATE CURRENT_TIMESTAMP(3),
          status ENUM('new','gold') NOT NULL DEFAULT 'new', score DECIMAL(5,2) UNSIGNED DEFAULT 0.00,
          UNIQUE KEY uq_email (email), KEY ix_created (created), KEY ix_lower ((LOWER(email))));
        CREATE TABLE orders (
          id BIGINT NOT NULL, customer_id BIGINT NOT NULL, total DECIMAL(10,2), qty INT,
          line_total DECIMAL(12,2) GENERATED ALWAYS AS (total * qty) STORED, PRIMARY KEY (id) NONCLUSTERED,
          CONSTRAINT fk_orders_customer FOREIGN KEY (customer_id) REFERENCES customer (id) ON DELETE CASCADE) SHARD_ROW_ID_BITS=4;
        CREATE TABLE audit (id INT PRIMARY KEY, msg VARCHAR(20)) COLLATE=utf8mb4_general_ci;
        CREATE TABLE heap (id INT NOT NULL, v INT) SHARD_ROW_ID_BITS=3;
        CREATE TABLE kv (k INT PRIMARY KEY NONCLUSTERED, v INT);
        CREATE TABLE seq (id BIGINT AUTO_RANDOM PRIMARY KEY, v INT);
        CREATE VIEW v_big AS SELECT id, total FROM orders WHERE total > 100;
        """;

    const string Target = """
        CREATE TABLE customer (id BIGINT AUTO_RANDOM(5) PRIMARY KEY CLUSTERED, email VARCHAR(50) NOT NULL, created DATETIME(3) NULL, status ENUM('new','gold') NOT NULL DEFAULT 'gold', score DECIMAL(5,2));
        CREATE TABLE audit (id INT PRIMARY KEY, msg VARCHAR(20));
        CREATE TABLE heap (id INT NOT NULL, v INT);
        CREATE TABLE legacy (id INT PRIMARY KEY);
        CREATE TABLE kv (k INT PRIMARY KEY CLUSTERED, v INT);
        CREATE TABLE seq (id BIGINT PRIMARY KEY, v INT);
        CREATE VIEW v_big AS SELECT id FROM customer WITH CASCADED CHECK OPTION;
        """;

    static Task<SchemaCompareResult> CompareAsync(TiHost h, string sid) => h.Rpc.SchemaCompareRun(new SchemaCompareParams
    {
        Source = new CompareSide { SessionId = sid, Database = Src }, Target = new CompareSide { SessionId = sid, Database = Tgt },
    });

    [IntegrationFact]
    public async Task Two_databases_compare_with_tidbs_keys_and_options_and_the_script_runs()
    {
        await ExecAsync($"DROP DATABASE IF EXISTS {Src}; DROP DATABASE IF EXISTS {Tgt}; CREATE DATABASE {Src}; CREATE DATABASE {Tgt};", database: null);
        await ExecAsync(Source, database: Src);
        await ExecAsync(Target, database: Tgt);
        var (h, _, sid) = await OpenAsync();
        await using var _ = h;
        Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid })).SchemaCompare.Available);

        var cmp = await CompareAsync(h, sid);
        Assert.False(cmp.TransactionalDdl);
        Assert.Equal(Engine.TiDb, cmp.Source.Engine);
        CompareItem Item(string name) => cmp.Items.Single(i => i.Name == name);
        Assert.Equal(CompareClass.Different, Item("customer").Class);
        Assert.Equal(CompareClass.SourceOnly, Item("orders").Class);
        Assert.Equal(CompareClass.TargetOnly, Item("legacy").Class);
        Assert.Contains(Item("audit").Changes, c => c.Contains("COLLATE=utf8mb4_general_ci"));
        Assert.Contains(Item("heap").Changes, c => c.Contains("SHARD_ROW_ID_BITS=3"));
        Assert.Contains(Item("kv").Changes, c => c.StartsWith("primary key"));
        Assert.Contains(Item("seq").Changes, c => c.Contains("auto_random(5)"));
        // TiDB keeps no view check option (VIEWS says CASCADED for every view): the view differs by its query only.
        Assert.Equal(CompareClass.Different, Item("v_big").Class);
        // CHECK constraints are off on the fixture (TiDB's default): said, not silently ignored.
        Assert.Contains(cmp.Notes, n => n.Contains("tidb_enable_check_constraint"));

        var migration = await h.Rpc.SchemaCompareMigrationSql(new SchemaMigrationParams { CompareId = cmp.CompareId, Keys = cmp.Items.Select(i => i.Key).ToArray(), IncludeDataLoss = true });
        Assert.False(migration.Transactional);
        Assert.Contains("online schema change", migration.Sql);
        Assert.Contains("not one transaction", migration.Sql);
        Assert.Contains("PRIMARY KEY (`id`) NONCLUSTERED", migration.Sql);
        Assert.Contains("SHARD_ROW_ID_BITS=4", migration.Sql);
        Assert.Contains("ALTER TABLE `q_d7_sc_tgt`.`heap` SHARD_ROW_ID_BITS=3;", migration.Sql);
        Assert.DoesNotContain("CHECK OPTION", migration.Sql);
        // What TiDB cannot change in place is left out with the reason, never scripted to fail halfway.
        Assert.Contains(migration.Warnings, w => w.Contains("kv") && w.Contains("cannot drop a clustered primary key"));
        Assert.Contains(migration.Warnings, w => w.Contains("seq") && w.Contains("AUTO_RANDOM"));
        Assert.DoesNotContain("DROP PRIMARY KEY", migration.Sql);
        var (done, _, id) = await Run(h, sid, migration.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).Select(m => m.Message))}\n{migration.Sql}");

        var again = await CompareAsync(h, sid);
        var left = again.Items.Where(i => i.Class != CompareClass.Identical).Select(i => i.Name).Order().ToList();
        Assert.True(left.SequenceEqual(["kv", "seq"]), string.Join("\n", again.Items.Where(i => i.Class != CompareClass.Identical).Select(i => $"{i.Class} {i.Name}: {string.Join("; ", i.Changes)}")) + "\n" + migration.Sql);
        // The new table came out as TiDB's source has it: nonclustered, sharded.
        Assert.Equal("NONCLUSTERED", Convert.ToString(await ScalarAsync($"SELECT TIDB_PK_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{Tgt}' AND TABLE_NAME = 'orders'")));
        Assert.Equal("SHARD_BITS=4", Convert.ToString(await ScalarAsync($"SELECT TIDB_ROW_ID_SHARDING_INFO FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{Tgt}' AND TABLE_NAME = 'orders'")));
    }

    // ------------------------------------------------------------------ data compare

    static async Task<DataCompareProgressEvent> WaitAsync(TiHost h, string compareId)
    {
        for (var i = 0; i < 1200; i++)
        {
            if (h.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == compareId && e.Done) is { } done) return done;
            await Task.Delay(50);
        }
        throw new TimeoutException("data compare did not finish");
    }

    static async Task RefreshAsync(TiHost h, Profile p, string sid, params string[] tables)
    {
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = Db, SessionId = sid, Full = true });
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = Db, SessionId = sid });
            if (tables.All(t => snap.Objects.Any(o => o.Name == t && o.Columns is { Length: > 0 }))) return;
            await Task.Delay(100);
        }
    }

    static DataCompareSide Side(string sid, string table) => new() { SessionId = sid, Database = Db, Schema = Db, Table = table };

    static string Table(string name) => $"""
        DROP TABLE IF EXISTS {name};
        CREATE TABLE {name} (id INT PRIMARY KEY, name VARCHAR(50), price DECIMAL(10,2) UNSIGNED, ok TINYINT(1), at DATETIME(6), fl DOUBLE, code CHAR(5),
          big BIGINT UNSIGNED, total INT GENERATED ALWAYS AS (id * 2) STORED);
        """;

    [IntegrationFact]
    public async Task Data_compare_sync_and_compare_again_finds_nothing()
    {
        await ExecAsync(Table("dc_src") + Table("dc_tgt") + """
            INSERT INTO dc_src (id, name, price, ok, at, fl, code, big) VALUES
              (1, 'one', 1.50, 1, '2026-10-21 10:00:00.123456', 0.1, 'ab', 18446744073709551615), (2, 'two', 2.00, 0, '2026-10-21 11:00:00', 1e10, NULL, 0),
              (3, 'three', 3.00, NULL, NULL, NULL, 'x', NULL), (4, 'four', 4.00, 1, NULL, NULL, NULL, 1);
            INSERT INTO dc_tgt (id, name, price, ok, at, fl, code, big) VALUES
              (1, 'one', 1.5, 1, '2026-10-21 10:00:00.123456', 0.1000000000000001, 'ab', 18446744073709551615), (2, 'TWO', 2.00, 0, '2026-10-21 11:00:00', 1e10, NULL, 0),
              (3, NULL, 3.00, NULL, NULL, NULL, 'x', NULL), (5, 'five', 5.00, 0, NULL, NULL, NULL, 2);
            """);
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await RefreshAsync(h, p, sid, "dc_src", "dc_tgt");
        Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid })).DataCompare.Available);

        var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side(sid, "dc_src"), Target = Side(sid, "dc_tgt") });
        Assert.Equal(["id"], start.Key.Select(k => k.Source));
        var done = await WaitAsync(h, start.CompareId);
        Assert.Null(done.Error);
        Assert.Equal((1L, 2L, 1L, 1L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));

        var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
        Assert.Equal(4, sync.Rows);
        // The header says what TiDB does with a sync larger than its memory quota.
        Assert.Contains("tidb_mem_quota_query", sync.Sql);
        Assert.Contains("START TRANSACTION;", sync.Sql);
        var (applied, _, id) = await Run(h, sid, sync.Sql);
        Assert.True(applied.Error == null, $"{applied.Error?.Message}\n{string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).Select(m => m.Message))}\n{sync.Sql}");

        var again = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side(sid, "dc_src"), Target = Side(sid, "dc_tgt") });
        var after = await WaitAsync(h, again.CompareId);
        Assert.True(after.Different + after.SourceOnly + after.TargetOnly == 0, $"{after.Different}/{after.SourceOnly}/{after.TargetOnly}\n{sync.Sql}");
        Assert.Equal(4, after.Identical);
    }

    [IntegrationFact]
    public async Task Text_keys_pad_like_tidbs_collation_and_auto_random_rows_sync_with_their_ids()
    {
        // utf8mb4_bin (TiDB's default) pads: 'a' and 'a ' are one key on the server, so the compare matches them too and the
        // sync updates that row instead of inserting a duplicate. An AUTO_RANDOM key is written as it is on the source.
        await ExecAsync("""
            DROP TABLE IF EXISTS pk_src; DROP TABLE IF EXISTS pk_tgt; DROP TABLE IF EXISTS ar_src; DROP TABLE IF EXISTS ar_tgt;
            CREATE TABLE pk_src (k VARCHAR(10) PRIMARY KEY, v INT); CREATE TABLE pk_tgt (k VARCHAR(10) PRIMARY KEY, v INT);
            INSERT INTO pk_src VALUES ('a', 1), ('B', 2), ('z', 4); INSERT INTO pk_tgt VALUES ('a ', 1), ('B', 20), ('n', 6);
            CREATE TABLE ar_src (id BIGINT AUTO_RANDOM PRIMARY KEY, v INT); CREATE TABLE ar_tgt (id BIGINT AUTO_RANDOM PRIMARY KEY, v INT);
            INSERT INTO ar_src (v) VALUES (1), (2), (3);
            """);
        var (h, p, sid) = await OpenAsync();
        await using var _ = h;
        await RefreshAsync(h, p, sid, "pk_src", "pk_tgt", "ar_src", "ar_tgt");

        var keys = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side(sid, "pk_src"), Target = Side(sid, "pk_tgt") });
        var k = await WaitAsync(h, keys.CompareId);
        Assert.Null(k.Error);
        Assert.Equal((1L, 1L, 1L, 1L), (k.Identical, k.Different, k.SourceOnly, k.TargetOnly));
        var keySync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = keys.CompareId, Insert = true, Update = true, Delete = true });
        Assert.Null((await Run(h, sid, keySync.Sql)).Done.Error);

        var ar = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side(sid, "ar_src"), Target = Side(sid, "ar_tgt") });
        Assert.Equal(3L, (await WaitAsync(h, ar.CompareId)).SourceOnly);
        var arSync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = ar.CompareId, Insert = true, Update = true, Delete = true });
        var (arDone, _, arId) = await Run(h, sid, arSync.Sql);
        Assert.True(arDone.Error == null, $"{arDone.Error?.Message}\n{string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == arId).Select(m => m.Message))}\n{arSync.Sql}");
        var after = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Side(sid, "ar_src"), Target = Side(sid, "ar_tgt") });
        Assert.Equal(3L, (await WaitAsync(h, after.CompareId)).Identical);
        // The session setting the sync used is back off for the tab's own statements.
        Assert.Equal("0", Text((await Run(h, sid, "SELECT @@allow_auto_random_explicit_insert AS v")).Batches[0], "v"));
    }
}
