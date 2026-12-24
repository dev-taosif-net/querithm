using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Store;

namespace Querithm.Tests;

/// <summary>Schema migrations of store.db files written by older builds (§8): one transaction, data kept.</summary>
// Both classes set the static LocalStore.AfterMigrationStep hook: one collection, so they never run at the same time
// (a parallel finally cleared the other test's hook; Windows CI, 2026-11-09).
[Collection("local-store-hooks")]
public class StoreMigrationTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("qstore-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    static SqliteConnection Raw(string path)
    {
        var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        return c;
    }

    static object? Scalar(string path, string sql)
    {
        using var c = Raw(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    static void Exec(string path, string sql)
    {
        using var c = Raw(path);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static bool HasColumn(string path, string table, string column) =>
        (long)Scalar(path, $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name = '{column}'")! == 1;

    static bool HasTable(string path, string table) =>
        (long)Scalar(path, $"SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'")! == 1;

    /// <summary>A file as build 0.1.6 wrote it (user_version 1: obj without parent_object_id, no snippet table), with rows.</summary>
    string V1File()
    {
        var path = Path.Combine(_dir, $"v1-{Guid.NewGuid():N}.db");
        Exec(path, """
            CREATE TABLE schema_snapshot (profile_id TEXT, database TEXT, refreshed_at INTEGER, server_version TEXT, status TEXT, error TEXT, PRIMARY KEY (profile_id, database));
            CREATE TABLE obj (profile_id TEXT, database TEXT, object_id INTEGER, schema_name TEXT, name TEXT, kind TEXT,
              modify_date INTEGER, definition_hash TEXT, return_type TEXT, PRIMARY KEY (profile_id, database, object_id));
            CREATE TABLE setting (key TEXT PRIMARY KEY, value_json TEXT);
            INSERT INTO schema_snapshot VALUES ('p', 'db', 1000, '16', 'fresh', NULL);
            INSERT INTO obj VALUES ('p', 'db', 1, 'dbo', 'Orders', 'table', 5, NULL, NULL);
            INSERT INTO setting VALUES ('theme', '"dark"');
            PRAGMA user_version = 1;
            """);
        return path;
    }

    [Fact]
    public void A_fresh_store_is_at_the_current_version_with_every_table()
    {
        var path = Path.Combine(_dir, "fresh.db");
        _ = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "parent_object_id"));
        Assert.True(HasTable(path, "snippet"));
    }

    [Fact]
    public void A_v1_file_keeps_its_rows_gains_the_trigger_column_and_its_snapshots_go_stale()
    {
        var path = V1File();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "parent_object_id"));
        Assert.True(HasTable(path, "snippet"));
        // Triggers (v2) and the grid-edit flags (v6) were never read into these snapshots, so the next open refreshes them in full.
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'p'"));
        Assert.Equal("\"dark\"", Scalar(path, "SELECT value_json FROM setting WHERE key = 'theme'"));
        var snap = new MetadataStore(store).Load("p", "db");
        var o = Assert.Single(snap.Objects);
        Assert.Equal(("Orders", ObjectKind.Table, (long?)null), (o.Name, o.Kind, o.ParentObjectId));
        Assert.Equal(SnapshotStatus.Empty, snap.Status);
    }

    [Fact]
    public void A_v2_file_gains_the_snippet_table_and_keeps_trigger_parents()
    {
        var path = V1File();
        Exec(path, """
            ALTER TABLE obj ADD COLUMN parent_object_id INTEGER;
            INSERT INTO obj VALUES ('p', 'db', 2, 'dbo', 'trg_Orders', 'trigger', 7, NULL, NULL, 1);
            PRAGMA user_version = 2;
            """);
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasTable(path, "snippet"));
        // The v6 step (grid-edit flags) asks for a full refresh of every snapshot.
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'p'"));
        var trigger = new MetadataStore(store).Load("p", "db").Objects.Single(x => x.Kind == ObjectKind.Trigger);
        Assert.Equal(1L, trigger.ParentObjectId);
    }

    [Fact]
    public void A_current_file_reset_to_v1_by_an_older_build_opens_again()
    {
        // Builds up to 0.1.6 set user_version = 1 on every open, whatever the file already held.
        var path = Path.Combine(_dir, "downgraded.db");
        _ = new LocalStore(path);
        Exec(path, """
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status) VALUES ('p', 'db', 1000, '16', 'fresh');
            PRAGMA user_version = 1;
            """);
        _ = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "parent_object_id"));
        // v2 marks it stale, then v6 (grid-edit flags) asks for a full refresh.
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'p'"));
    }

    [Fact]
    public void A_migration_that_fails_midway_changes_nothing_and_the_next_open_completes_it()
    {
        var path = V1File();
        LocalStore.AfterMigrationStep = (p, to) => { if (p == path && to == 3) throw new IOException("power cut"); };
        try
        {
            Assert.Throws<IOException>(() => new LocalStore(path));
        }
        finally { LocalStore.AfterMigrationStep = null; }
        // Step 2 had run inside the transaction; the rollback undid it.
        Assert.Equal(1L, Scalar(path, "PRAGMA user_version"));
        Assert.False(HasColumn(path, "obj", "parent_object_id"));
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'p'"));

        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "parent_object_id"));
        Assert.Equal("Orders", Assert.Single(new MetadataStore(store).Load("p", "db").Objects).Name);
    }

    [Fact]
    public void A_v4_file_gains_the_history_preview_columns_and_its_rows_are_previewed_on_read()
    {
        // L17: history rows written before v5 have no preview or length; list and search cut them on read.
        var path = Path.Combine(_dir, "v4.db");
        _ = new LocalStore(path);
        var longSql = "SELECT " + new string('a', 2_000);
        Exec(path, $"""
            ALTER TABLE history DROP COLUMN preview;
            ALTER TABLE history DROP COLUMN sql_length;
            INSERT INTO history (profile_id, database, executed_at, sql, elapsed_ms, rows_affected, status, error) VALUES ('p', 'db', 1, '{longSql}', 1, NULL, 'done', NULL);
            INSERT INTO history (profile_id, database, executed_at, sql, elapsed_ms, rows_affected, status, error) VALUES ('p', 'db', 2, 'SELECT 1', 1, NULL, 'done', NULL);
            PRAGMA user_version = 4;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "history", "preview"));
        Assert.True(HasColumn(path, "history", "sql_length"));
        var history = new HistoryStore(store);
        var rows = history.List(new HistoryListParams());
        var old = rows.Single(h => h.ExecutedAt == 1);
        Assert.Equal((HistoryLimits.PreviewChars, true, (long)longSql.Length), (old.Sql.Length, old.SqlTruncated, old.SqlLength));
        Assert.Equal(longSql, history.Get(old.Id).Sql);
        Assert.False(rows.Single(h => h.ExecutedAt == 2).SqlTruncated);
        // A new row stores its preview.
        var id = history.Add("p", "db", longSql, 1, null, "done", null);
        Assert.Equal((long)HistoryLimits.PreviewChars, Scalar(path, $"SELECT length(preview) FROM history WHERE id = {id}"));
    }

    [Fact]
    public void A_v5_file_gains_the_grid_edit_flags_keeps_its_rows_and_asks_for_a_full_refresh()
    {
        // Grid-edit audit: rows cached before v6 carry neither flag, and an incremental refresh would keep them as they are.
        var path = Path.Combine(_dir, "v5.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE obj DROP COLUMN no_rollback_engine;
            ALTER TABLE idx DROP COLUMN not_key;
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('p', 'db', 1000, '8.4', 'fresh', NULL);
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('p', 'db', 1, 'app', 't', 'table', 5);
            INSERT INTO idx (profile_id, database, object_id, name, is_unique, is_primary, columns_json) VALUES ('p', 'db', 1, 'PRIMARY', 1, 1, '["id"]');
            PRAGMA user_version = 5;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "no_rollback_engine"));
        Assert.True(HasColumn(path, "idx", "not_key"));
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'p'"));
        var meta = new MetadataStore(store);
        var t = Assert.Single(meta.Load("p", "db").Objects);
        Assert.Null(t.NoRollbackEngine);
        Assert.False(Assert.Single(meta.Details("p", "db", 1).Indexes).NotAKey);
    }

    [Fact]
    public void A_v6_file_gains_the_note_columns_and_keeps_its_rows_and_its_status()
    {
        // D4 S05: obj.note and schema_snapshot.notes. No engine before Oracle wrote either, so nothing needs reading again.
        var path = Path.Combine(_dir, "v6.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE obj DROP COLUMN note;
            ALTER TABLE schema_snapshot DROP COLUMN notes;
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('p', 'db', 1000, '8.4', 'fresh', NULL);
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('p', 'db', 1, 'app', 't', 'table', 5);
            PRAGMA user_version = 6;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "note"));
        Assert.True(HasColumn(path, "schema_snapshot", "notes"));
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'p'"));
        var snap = new MetadataStore(store).Load("p", "db");
        Assert.Null(snap.Notes);
        Assert.Null(Assert.Single(snap.Objects).Note);
    }

    [Fact]
    public void A_v7_file_gains_the_package_columns_and_only_its_Oracle_snapshots_are_read_again()
    {
        // D4 S08: obj.spec_object_id and obj.members. An Oracle snapshot cached before S08 has no packages, and an
        // incremental refresh adds only what changed, so it turns stale; every other engine's stays fresh.
        var path = Path.Combine(_dir, "v7.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE obj DROP COLUMN spec_object_id;
            ALTER TABLE obj DROP COLUMN members;
            INSERT INTO profile (id, name, engine) VALUES ('ora', 'o', 'oracle'), ('pg', 'p', 'pg');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES
              ('ora', 'FREEPDB1', 1000, '23.26', 'fresh', NULL), ('pg', 'db', 1000, '16', 'fresh', NULL), ('ora', 'OTHER', 1000, '23.26', 'error', 'x');
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('ora', 'FREEPDB1', 1, 'APP', 'T', 'table', 5),
              ('pg', 'db', 1, 'public', 't', 'table', 5);
            PRAGMA user_version = 7;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "spec_object_id"));
        Assert.True(HasColumn(path, "obj", "members"));
        // Stale after step 8; step 9 (D4 S09, synonym targets) then empties it for a full refresh.
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'FREEPDB1'"));
        Assert.Equal("error", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'OTHER'"));
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'pg'"));
        var meta = new MetadataStore(store);
        var pg = Assert.Single(meta.Load("pg", "db").Objects);
        Assert.Equal((ObjectKind.Table, (long?)null, (string[]?)null), (pg.Kind, pg.SpecObjectId, pg.Members));
        Assert.Single(meta.Load("ora", "FREEPDB1").Objects); // the cached rows stay shown until the refresh
    }

    [Fact]
    public void Packages_round_trip_through_the_store_and_a_kind_this_build_does_not_know_is_skipped()
    {
        var path = Path.Combine(_dir, "pkg.db");
        var store = new LocalStore(path);
        var meta = new MetadataStore(store);
        meta.ApplyRefresh("ora", "FREEPDB1", full: true,
        [
            new ObjectStamp(1, "APP", "PKG", ObjectKind.Package, 11, null, Note: "invalid"),
            new ObjectStamp(2, "APP", "PKG", ObjectKind.PackageBody, 22, null, SpecObjectId: 1),
            new ObjectStamp(3, "APP", "TRG", ObjectKind.Trigger, 33, null, ParentObjectId: 4),
            new ObjectStamp(4, "APP", "T", ObjectKind.Table, 44, null),
        ], [], new MetadataBundle([], [], [], [], [new MemberRow(1, 2, "P(A IN VARCHAR2)"), new MemberRow(1, 1, "P(A IN NUMBER)"), new MemberRow(9, 1, "not listed")]), "23.26");
        Exec(path, "INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('ora', 'FREEPDB1', 5, 'APP', 'Z', 'somethingNewer', 1);");
        var objects = meta.Load("ora", "FREEPDB1").Objects.ToDictionary(o => o.Id);
        Assert.Equal([1L, 2, 3, 4], objects.Keys.Order());
        Assert.Equal((ObjectKind.Package, "invalid", (long?)null, (long?)null), (objects[1].Kind, objects[1].Note, objects[1].SpecObjectId, objects[1].ParentObjectId));
        Assert.Equal(["P(A IN NUMBER)", "P(A IN VARCHAR2)"], objects[1].Members!); // in subprogram order
        Assert.Equal((ObjectKind.PackageBody, (long?)1, (string[]?)null), (objects[2].Kind, objects[2].SpecObjectId, objects[2].Members));
        Assert.Equal(((long?)4, (long?)null), (objects[3].ParentObjectId, objects[3].SpecObjectId)); // triggers unchanged
        Assert.Equal(["PKG", "PKG"], meta.Search("ora", "FREEPDB1", "pkg", null, 50).Select(r => r.Name));
        Assert.Empty(meta.Search("ora", "FREEPDB1", "z", null, 50));
        // An incremental refresh that changes the body only keeps the specification's members.
        meta.ApplyRefresh("ora", "FREEPDB1", full: false, [new ObjectStamp(2, "APP", "PKG", ObjectKind.PackageBody, 23, null, SpecObjectId: 1)], [], new MetadataBundle([], [], [], []), "23.26");
        Assert.Equal(2, meta.Load("ora", "FREEPDB1").Objects.Single(o => o.Id == 1).Members!.Length);
    }

    [Fact]
    public void A_v8_file_gains_the_synonym_target_column_and_its_Oracle_snapshots_are_read_again_in_full()
    {
        // D4 S09: obj.target_object_id. A synonym's marker does not change when the column appears, so an incremental refresh
        // would never fill it in: an Oracle snapshot turns empty (its next refresh is full); one that failed keeps its error;
        // every other engine's stays as it was.
        var path = Path.Combine(_dir, "v8.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE obj DROP COLUMN target_object_id;
            INSERT INTO profile (id, name, engine) VALUES ('ora', 'o', 'oracle'), ('pg', 'p', 'pg');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES
              ('ora', 'FREEPDB1', 1000, '23.26', 'fresh', NULL), ('ora', 'STALE', 1000, '23.26', 'stale', NULL), ('pg', 'db', 1000, '16', 'fresh', NULL),
              ('ora', 'OTHER', 1000, '23.26', 'error', 'x');
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('ora', 'FREEPDB1', 1, 'APP', 'S', 'synonym', 5),
              ('pg', 'db', 1, 'public', 't', 'table', 5);
            PRAGMA user_version = 8;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "target_object_id"));
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'FREEPDB1'"));
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'STALE'"));
        Assert.Equal("error", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'OTHER'"));
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'pg'"));
        var meta = new MetadataStore(store);
        var syn = Assert.Single(meta.Load("ora", "FREEPDB1").Objects); // the cached rows stay shown until the refresh
        Assert.Equal((ObjectKind.Synonym, (long?)null), (syn.Kind, syn.TargetObjectId));
        Assert.Null(Assert.Single(meta.Load("pg", "db").Objects).TargetObjectId);
    }

    [Fact]
    public void A_v10_file_gains_the_completion_usage_table_and_keeps_everything_else()
    {
        var path = Path.Combine(_dir, "v10.db");
        _ = new LocalStore(path);
        Exec(path, """
            DROP TABLE completion_usage;
            INSERT INTO profile (id, name, engine) VALUES ('pg', 'p', 'pg');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('pg', 'db', 1000, '16', 'fresh', NULL);
            PRAGMA user_version = 10;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'pg'"));
        var usage = new CompletionUsageStore(store);
        usage.Record("pg", "db", ["orders"]);
        Assert.Single(usage.List("pg", "db"));
    }

    [Fact]
    public void A_v16_file_gains_the_alert_rule_table_and_keeps_everything_else()
    {
        var path = Path.Combine(_dir, "v16.db");
        _ = new LocalStore(path);
        Exec(path, """
            DROP TABLE monitor_alert_rule;
            INSERT INTO profile (id, name, engine) VALUES ('p', 'kept', 'mssql');
            PRAGMA user_version = 16;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Equal("kept", Scalar(path, "SELECT name FROM profile"));
        var rules = new Querithm.Core.Monitoring.AlertRuleStore(store);
        rules.Save("p", [Querithm.Core.Monitoring.AlertRules.Default(Querithm.Contract.AlertRuleKind.Cpu) with { Enabled = true }]);
        Assert.True(Assert.Single(rules.Load("p")).Enabled);
    }

    [Fact]
    public void A_v17_file_gains_the_table_of_the_users_joins_and_keeps_everything_else()
    {
        var path = Path.Combine(_dir, "v17.db");
        _ = new LocalStore(path);
        Exec(path, """
            DROP TABLE user_join;
            INSERT INTO profile (id, name, engine) VALUES ('p', 'kept', 'mySql');
            INSERT INTO completion_usage (profile_id, database, item, uses, last_used_at, score) VALUES ('p', 'db', 'orders', 7, 1000, 2.5);
            PRAGMA user_version = 17;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Equal("kept", Scalar(path, "SELECT name FROM profile"));
        Assert.Equal(7, Assert.Single(new CompletionUsageStore(store).List("p", "db")).Uses);
        var joins = new UserJoinStore(store);
        Assert.Empty(joins.List("p", "db"));
        joins.Add(UserJoinTests.Join());
        Assert.Single(joins.List("p", "db"));
    }

    [Fact]
    public void A_v18_file_gains_the_group_by_mode_and_keeps_its_snapshots()
    {
        // lang.check: what MySQL's sql_mode says of GROUP BY is not known until the next refresh, and then nothing is said.
        var path = Path.Combine(_dir, "v18.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE schema_snapshot DROP COLUMN only_full_group_by;
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, status, ansi_quotes, table_names_case_sensitive) VALUES ('p', 'db', 5, 'fresh', 1, 0);
            PRAGMA user_version = 18;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "schema_snapshot", "only_full_group_by"));
        var metadata = new MetadataStore(store);
        Assert.Equal(new Querithm.Contract.NameRules { AnsiQuotes = true }, metadata.GetSnapshotRow("p", "db")!.NameRules);
        foreach (var mode in new bool?[] { true, false, null })
        {
            metadata.ApplyRefresh("p", "db", true, [], [], new Querithm.Contract.Providers.MetadataBundle([], [], [], []), "8.4", nameRules: new Querithm.Contract.NameRules { OnlyFullGroupBy = mode });
            Assert.Equal(mode, metadata.Load("p", "db").NameRules!.OnlyFullGroupBy);
        }
    }

    /// <summary>
    /// Phase D8 S5: a column's part in Cassandra's key. Rows cached before it say nothing, and a table that did not change would keep
    /// them for good: Cassandra snapshots are read again in full, one in error (its next refresh reads only what changed) by
    /// cleared markers. Until then the rows are shown as they were.
    /// </summary>
    [Fact]
    public void A_v19_file_gains_the_key_role_and_only_its_Cassandra_objects_are_read_again()
    {
        var path = Path.Combine(_dir, "v19.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE col DROP COLUMN key_role;
            ALTER TABLE col DROP COLUMN key_position;
            ALTER TABLE col DROP COLUMN key_descending;
            INSERT INTO profile (id, name, engine) VALUES ('cas', 'c', 'cassandra'), ('pg', 'p', 'pg');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES
              ('cas', 'shop', 1000, 'Apache Cassandra 5.0.9', 'fresh', NULL), ('cas', 'old', 1000, 'Apache Cassandra 5.0.9', 'error', 'gone'), ('pg', 'db', 1000, '16', 'fresh', NULL), ('pg', 'bad', 1000, '16', 'error', 'x');
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES
              ('cas', 'shop', 1, 'shop', 'orders', 'table', 5), ('cas', 'old', 2, 'old', 't', 'table', 6), ('pg', 'db', 3, 'public', 't', 'table', 7), ('pg', 'bad', 4, 'public', 't', 'table', 8);
            INSERT INTO col (profile_id, database, object_id, ordinal, name, type_name, nullable, is_identity, is_computed) VALUES ('cas', 'shop', 1, 1, 'id', 'uuid', 0, 0, 0), ('cas', 'shop', 1, 2, 'note', 'text', 1, 0, 0);
            INSERT INTO idx (profile_id, database, object_id, name, is_unique, is_primary, columns_json, not_key, from_constraint) VALUES ('cas', 'shop', 1, 'PRIMARY KEY', 1, 1, '["id"]', 0, 1);
            PRAGMA user_version = 19;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        foreach (var column in new[] { "key_role", "key_position", "key_descending" }) Assert.True(HasColumn(path, "col", column));
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'shop'"));
        Assert.Equal("error", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'old'")); // keeps its message
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'db'"));
        var metadata = new MetadataStore(store);
        Assert.Equal(long.MinValue, metadata.GetMarkers("cas", "old")[2]);
        Assert.Equal((7L, 8L), (metadata.GetMarkers("pg", "db")[3], metadata.GetMarkers("pg", "bad")[4]));

        var cached = Assert.Single(metadata.Load("cas", "shop").Objects).Columns!;
        Assert.Equal([("id", true), ("note", false)], cached.Select(c => (c.Name, c.Pk)));
        Assert.All(cached, c => Assert.Equal((null, null, null), (c.KeyRole, c.KeyPosition, c.KeyDescending)));
    }

    [Fact]
    public void A_column_keeps_its_part_in_the_key()
    {
        var path = Path.Combine(_dir, "roles.db");
        var metadata = new MetadataStore(new LocalStore(path));
        static Querithm.Contract.Providers.ColumnRow Column(int ordinal, string name, Querithm.Contract.KeyRole? role = null, int? position = null, bool? descending = null) =>
            new(1, ordinal, name, "int", null, null, null, true, false, false, null, KeyRole: role, KeyPosition: position, KeyDescending: descending);
        metadata.ApplyRefresh("p", "db", true, [new(1, "db", "t", Querithm.Contract.ObjectKind.Table, 1, null)], [], new Querithm.Contract.Providers.MetadataBundle(
            [Column(1, "id", Querithm.Contract.KeyRole.Partition, 1), Column(2, "at", Querithm.Contract.KeyRole.Clustering, 1, true), Column(3, "seq", Querithm.Contract.KeyRole.Clustering, 2, false),
             Column(4, "site", Querithm.Contract.KeyRole.Static), Column(5, "Id"), Column(6, "AT")],
            [], [new(1, "PRIMARY KEY", true, true, ["id", "at", "seq"], Constraint: true)], []), "5.0");
        (string, bool, Querithm.Contract.KeyRole?, int?, bool?)[] Read() => [.. Assert.Single(metadata.Load("p", "db").Objects).Columns!.Select(c => (c.Name, c.Pk, c.KeyRole, c.KeyPosition, c.KeyDescending))];
        // Id and AT are columns of their own, whose names differ from a key column's by case only.
        Assert.Equal(
            [("id", true, Querithm.Contract.KeyRole.Partition, 1, null), ("at", true, Querithm.Contract.KeyRole.Clustering, 1, true), ("seq", true, Querithm.Contract.KeyRole.Clustering, 2, false),
             ("site", false, Querithm.Contract.KeyRole.Static, null, null), ("Id", false, null, null, null), ("AT", false, null, null, null)], Read());
        // Written by a newer build: a role this one does not know is none, never a failed snapshot.
        Exec(path, "UPDATE col SET key_role = 'somethingNew' WHERE name = 'site';");
        Assert.Null(Read().Single(c => c.Item1 == "site").Item3);
    }

    /// <summary>The other engines have no such part: their rows say nothing, and their key columns come from the index as before.</summary>
    [Theory]
    [InlineData(Querithm.Contract.Engine.Mssql)]
    [InlineData(Querithm.Contract.Engine.Pg)]
    [InlineData(Querithm.Contract.Engine.MySql)]
    [InlineData(Querithm.Contract.Engine.Oracle)]
    [InlineData(Querithm.Contract.Engine.Sqlite)]
    [InlineData(Querithm.Contract.Engine.DuckDb)]
    [InlineData(Querithm.Contract.Engine.ClickHouse)]
    [InlineData(Querithm.Contract.Engine.CockroachDb)]
    [InlineData(Querithm.Contract.Engine.TiDb)]
    public void The_other_engines_store_no_key_role(Querithm.Contract.Engine engine)
    {
        var path = Path.Combine(_dir, $"{engine}.db");
        var store = new LocalStore(path);
        var profile = new ProfileStore(store).Save(new Querithm.Contract.Profile { Id = "", Name = "n", Engine = engine, Host = "h" }).Id;
        var metadata = new MetadataStore(store);
        metadata.ApplyRefresh(profile, "db", true, [new(1, "s", "t", Querithm.Contract.ObjectKind.Table, 1, null)], [],
            new Querithm.Contract.Providers.MetadataBundle([new(1, 1, "ID", "int", null, null, null, false, true, false, null), new(1, 2, "v", "int", null, null, null, true, false, false, null)], [], [new(1, "pk", true, true, ["id"])], []), "1");
        Assert.Equal(2L, Scalar(path, "SELECT count(*) FROM col WHERE key_role IS NULL AND key_position IS NULL AND key_descending IS NULL"));
        Assert.Equal([("ID", true, null), ("v", false, null)], Assert.Single(metadata.Load(profile, "db").Objects).Columns!.Select(c => (c.Name, c.Pk, c.KeyRole)));
    }

    /// <summary>Their providers never name it either.</summary>
    [Fact]
    public void Only_the_Cassandra_provider_sets_a_key_role()
    {
        var sidecar = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, ".."));
        var providers = Directory.GetDirectories(sidecar, "Querithm.Providers.*");
        Assert.True(providers.Length >= 8, $"{providers.Length} provider folders under {sidecar}");
        Assert.Equal(["Querithm.Providers.Cassandra"], providers.Where(p => Directory.GetFiles(p, "*.cs", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("KeyRole:", StringComparison.Ordinal))).Select(Path.GetFileName));
        static string Here([System.Runtime.CompilerServices.CallerFilePath] string here = "") => here;
    }

    [Fact]
    public void A_v15_file_gains_the_usage_score_seeded_from_its_counts()
    {
        // Completion audit low item: a decayed score replaces lifetime count x decay; existing rows rank as before.
        var path = Path.Combine(_dir, "v15.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE completion_usage DROP COLUMN score;
            ALTER TABLE schema_snapshot DROP COLUMN ansi_quotes;
            ALTER TABLE schema_snapshot DROP COLUMN table_names_case_sensitive;
            INSERT INTO completion_usage (profile_id, database, item, uses, last_used_at) VALUES ('p', 'db', 'orders', 7, 1000);
            PRAGMA user_version = 15;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "completion_usage", "score"));
        Assert.True(HasColumn(path, "schema_snapshot", "ansi_quotes"));
        Assert.True(HasColumn(path, "schema_snapshot", "table_names_case_sensitive"));
        var listed = Assert.Single(new CompletionUsageStore(store).List("p", "db"));
        Assert.Equal(7, listed.Uses);
        Assert.Equal(7.0, listed.Score);
        // A row an older build writes afterwards (no score) reads as its count.
        Exec(path, "INSERT INTO completion_usage (profile_id, database, item, uses, last_used_at) VALUES ('p', 'db', 'old', 3, 2000);");
        Assert.Equal(3.0, new CompletionUsageStore(store).List("p", "db").Single(u => u.Item == "old").Score);
    }

    [Fact]
    public void A_v9_file_gains_the_row_address_column_and_its_Oracle_snapshots_are_read_again_in_full()
    {
        // D4 S10: obj.row_address (heap / iot / moves) for the grid's ROWID fallback key. The table markers now cover row
        // movement, so an Oracle snapshot turns empty (its next refresh is full); one that failed keeps its error; every other
        // engine's stays as it was. A cached table without the column reads as "unknown" (no ROWID key) until then.
        var path = Path.Combine(_dir, "v9.db");
        _ = new LocalStore(path);
        Exec(path, """
            ALTER TABLE obj DROP COLUMN row_address;
            INSERT INTO profile (id, name, engine) VALUES ('ora', 'o', 'oracle'), ('pg', 'p', 'pg');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES
              ('ora', 'FREEPDB1', 1000, '23.26', 'fresh', NULL), ('pg', 'db', 1000, '16', 'fresh', NULL), ('ora', 'OTHER', 1000, '23.26', 'error', 'x');
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('ora', 'FREEPDB1', 1, 'APP', 'T', 'table', 5),
              ('pg', 'db', 1, 'public', 't', 'table', 5);
            PRAGMA user_version = 9;
            """);
        SqliteConnection.ClearAllPools();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "row_address"));
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'FREEPDB1'"));
        Assert.Equal("error", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'ora' AND database = 'OTHER'"));
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'pg'"));
        var t = Assert.Single(new MetadataStore(store).Load("ora", "FREEPDB1").Objects);
        Assert.Null(t.RowAddress);
        Assert.Contains("refresh the explorer", new Querithm.Providers.Oracle.OracleDataEdit().RowAddressRefusal(t, t.RowAddress));
    }

    [Fact]
    public void A_tables_row_address_round_trips_through_the_store()
    {
        var meta = new MetadataStore(new LocalStore(Path.Combine(_dir, "rowaddr.db")));
        meta.ApplyRefresh("ora", "FREEPDB1", full: true,
        [
            new ObjectStamp(1, "APP", "HEAP_T", ObjectKind.Table, 11, null, RowAddress: "heap"),
            new ObjectStamp(2, "APP", "IOT_T", ObjectKind.Table, 22, null, RowAddress: "iot"),
            new ObjectStamp(3, "APP", "PG_LIKE", ObjectKind.Table, 33, null),
        ], [], new MetadataBundle([], [], [], []), "23.26");
        var objects = meta.Load("ora", "FREEPDB1").Objects.ToDictionary(o => o.Id);
        Assert.Equal(("heap", "iot", (string?)null), (objects[1].RowAddress, objects[2].RowAddress, objects[3].RowAddress));
    }

    [Fact]
    public void A_synonyms_target_round_trips_through_the_store()
    {
        var path = Path.Combine(_dir, "syn.db");
        var meta = new MetadataStore(new LocalStore(path));
        meta.ApplyRefresh("ora", "FREEPDB1", full: true,
        [
            new ObjectStamp(1, "APP", "S", ObjectKind.Synonym, 11, null, TargetObjectId: 2),
            new ObjectStamp(2, "OWN", "T", ObjectKind.Table, 22, null),
            new ObjectStamp(3, "APP", "REMOTE", ObjectKind.Synonym, 33, null),
        ], [], new MetadataBundle([], [], [], []), "23.26");
        var objects = meta.Load("ora", "FREEPDB1").Objects.ToDictionary(o => o.Id);
        Assert.Equal((long?)2, objects[1].TargetObjectId);
        Assert.Null(objects[2].TargetObjectId);
        Assert.Null(objects[3].TargetObjectId);
    }

    [Fact]
    public void A_file_from_a_newer_build_keeps_its_version()
    {
        var path = Path.Combine(_dir, "newer.db");
        _ = new LocalStore(path);
        Exec(path, "PRAGMA user_version = 99;");
        _ = new LocalStore(path);
        Assert.Equal(99L, Scalar(path, "PRAGMA user_version"));
    }

    /// <summary>A v11 file as 0.1.x wrote it: profiles with free-text group names, the old groups setting, no profile_group table.</summary>
    string V11File()
    {
        var path = Path.Combine(_dir, $"v11-{Guid.NewGuid():N}.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, """
            DROP TABLE profile_group;
            INSERT INTO profile (id, name, engine, environment, group_name) VALUES ('p1', 'Orders', 'mssql', 'prod', 'Payments');
            INSERT INTO profile (id, name, engine, environment, group_name) VALUES ('p2', 'Ledger', 'pg', 'dev', 'payments ');
            INSERT INTO setting VALUES ('profile.groups', '[{"name":"Ops","environment":"prod","color":"red"}]');
            PRAGMA user_version = 11;
            """);
        return path;
    }

    [Fact]
    public void A_v11_file_gains_the_group_table_and_its_free_text_groups_read_as_one_group()
    {
        var path = V11File();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasTable(path, "profile_group"));
        // Nothing was imported or rewritten: the old setting stays, the column keeps its spellings.
        Assert.Equal(0L, Scalar(path, "SELECT count(*) FROM profile_group"));
        Assert.Equal("payments ", Scalar(path, "SELECT group_name FROM profile WHERE id = 'p2'"));
        Assert.NotNull(Scalar(path, "SELECT value_json FROM setting WHERE key = 'profile.groups'"));
        var profiles = new ProfileStore(store);
        Assert.All(profiles.List(), p => Assert.Equal("Payments", p.GroupName));
        var group = Assert.Single(new GroupStore(store, profiles).List());
        Assert.Equal(("Payments", 2), (group.Name, group.Members));
    }

    [Fact]
    public void A_failed_step_12_leaves_the_file_at_v11_and_the_next_open_finishes_it()
    {
        var path = V11File();
        LocalStore.AfterMigrationStep = (p, to) => { if (p == path && to == 12) throw new IOException("power cut"); };
        try
        {
            Assert.Throws<IOException>(() => new LocalStore(path));
        }
        finally { LocalStore.AfterMigrationStep = null; }
        Assert.Equal(11L, Scalar(path, "PRAGMA user_version"));
        Assert.False(HasTable(path, "profile_group"));
        _ = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasTable(path, "profile_group"));
    }

    /// <summary>A v12 file: the fk table keyed by (profile, database, name), one FK row, a fresh and a failed snapshot.</summary>
    string V12File()
    {
        var path = Path.Combine(_dir, $"v12-{Guid.NewGuid():N}.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, """
            DROP TABLE fk;
            CREATE TABLE fk (profile_id TEXT, database TEXT, name TEXT, parent_object_id INTEGER, referenced_object_id INTEGER, columns_json TEXT,
              PRIMARY KEY (profile_id, database, name));
            INSERT INTO fk VALUES ('p', 'db', 'FK_Order_Customer', 10, 20, '[{"parent":"CustomerId","referenced":"Id"}]');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('p', 'db', 1000, '16', 'fresh', NULL);
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('p', 'down', 1000, '16', 'error', 'no route');
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('p', 'down', 30, 'dbo', 'Lines', 'table', 777), ('p', 'db', 10, 'sales', 'Orders', 'table', 888);
            PRAGMA user_version = 12;
            """);
        return path;
    }

    [Fact]
    public void A_v12_file_keys_foreign_keys_by_their_table_so_two_schemas_keep_one_name_each()
    {
        var path = V12File();
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Equal("FK_Order_Customer", Scalar(path, "SELECT name FROM fk WHERE parent_object_id = 10"));
        Assert.Equal(4L, Scalar(path, "SELECT count(*) FROM pragma_table_info('fk') WHERE pk > 0"));
        // FKs lost to the old key come back with a full refresh; a failed snapshot keeps its error.
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'db'"));
        Assert.Equal("error", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'down'"));
        // … and its markers are cleared, so its next (incremental) refresh reads every object again (round-3 review).
        Assert.Equal(DBNull.Value, Scalar(path, "SELECT modify_date FROM obj WHERE database = 'down'") ?? DBNull.Value);
        // v14 then clears every marker (descriptions and parameter defaults are read once for every object).
        Assert.Equal(DBNull.Value, Scalar(path, "SELECT modify_date FROM obj WHERE database = 'db'") ?? DBNull.Value);

        // The same name on two tables (two schemas on SQL Server / Oracle, two tables on PostgreSQL): both kept.
        var meta = new MetadataStore(store);
        ObjectStamp T(long id, string schema) => new(id, schema, "Orders", ObjectKind.Table, 1, null, null);
        meta.ApplyRefresh("p", "db", true, [T(10, "sales"), T(11, "archive"), T(20, "sales")], [], new MetadataBundle([], [], [],
        [
            new FkRow("FK_Order_Customer", 10, 20, [new FkColumnPair { Parent = "CustomerId", Referenced = "Id" }]),
            new FkRow("FK_Order_Customer", 11, 20, [new FkColumnPair { Parent = "BuyerId", Referenced = "Id" }]),
        ]), "16");
        var fks = meta.Load("p", "db").Fks.OrderBy(f => f.Parent).ToArray();
        Assert.Equal([(10L, "CustomerId"), (11L, "BuyerId")], fks.Select(f => (f.Parent, f.Columns.Single().Parent)));
    }

    [Fact]
    public void The_v13_step_on_a_file_that_already_has_the_new_key_changes_nothing()
    {
        var path = Path.Combine(_dir, $"v13-{Guid.NewGuid():N}.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, """
            INSERT INTO fk VALUES ('p', 'db', 'FK_A', 10, 20, '[]');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('p', 'db', 1000, '16', 'fresh', NULL);
            PRAGMA user_version = 1;
            """); // builds up to 0.1.6 reset user_version to 1 on every open
        _ = new LocalStore(path);
        Assert.Equal(1L, Scalar(path, "SELECT count(*) FROM fk"));
    }

    /// <summary>
    /// Completion audit Phase 1 item 7: a v13 file gains the description and parameter-default columns, keeps its rows and
    /// snapshot statuses, and has every marker cleared, so the next (incremental) refresh reads every object's details.
    /// </summary>
    [Fact]
    public void A_v13_file_gains_the_description_columns_keeps_its_rows_and_reads_every_object_again()
    {
        var path = Path.Combine(_dir, $"v13d-{Guid.NewGuid():N}.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, """
            DROP TABLE col; DROP TABLE param;
            CREATE TABLE col (profile_id TEXT, database TEXT, object_id INTEGER, ordinal INTEGER, name TEXT, type_name TEXT, max_len INTEGER, precision INTEGER, scale INTEGER,
              nullable INTEGER, is_identity INTEGER, is_computed INTEGER, default_expr TEXT, PRIMARY KEY (profile_id, database, object_id, ordinal));
            CREATE TABLE param (profile_id TEXT, database TEXT, object_id INTEGER, ordinal INTEGER, name TEXT, type_name TEXT, max_len INTEGER, is_output INTEGER, has_default INTEGER,
              PRIMARY KEY (profile_id, database, object_id, ordinal));
            ALTER TABLE obj DROP COLUMN comment;
            ALTER TABLE schema_snapshot DROP COLUMN search_path;
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ('p', 'db', 1000, '16', 'fresh', NULL);
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('p', 'db', 10, 'dbo', 'Orders', 'table', 888);
            INSERT INTO col VALUES ('p', 'db', 10, 1, 'Id', 'int', NULL, NULL, NULL, 0, 0, 0, NULL);
            INSERT INTO param VALUES ('p', 'db', 11, 1, '@top', 'int', NULL, 0, 0);
            PRAGMA user_version = 13;
            """);
        Assert.False(HasColumn(path, "obj", "comment"));
        Assert.False(HasColumn(path, "schema_snapshot", "search_path"));
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "obj", "comment") && HasColumn(path, "col", "comment") && HasColumn(path, "param", "default_expr"));
        Assert.True(HasColumn(path, "schema_snapshot", "search_path")); // review 2026-12-03: the upgrade adds it
        Assert.Null(new MetadataStore(store).GetSnapshotRow("p", "db")!.SearchPath);
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'db'"));
        Assert.Equal(DBNull.Value, Scalar(path, "SELECT modify_date FROM obj WHERE object_id = 10") ?? DBNull.Value);
        var snap = new MetadataStore(store).Load("p", "db");
        var orders = Assert.Single(snap.Objects);
        Assert.Equal(("Orders", "Id"), (orders.Name, orders.Columns!.Single().Name));
        Assert.Null(orders.Comment);
        // The marker map reads a cleared marker as one no server gives, so every object counts as changed.
        Assert.Equal(long.MinValue, new MetadataStore(store).GetMarkers("p", "db")[10]);
    }

    /// <summary>Phase 1 item 7: descriptions, defaults and indexes round-trip through the store; a long description is cut.</summary>
    [Fact]
    public void Descriptions_defaults_and_indexes_round_trip_and_a_long_description_is_cut()
    {
        var store = new LocalStore(Path.Combine(_dir, $"d-{Guid.NewGuid():N}.db"));
        var meta = new MetadataStore(store);
        ObjectStamp T(long id, string name, ObjectKind kind) => new(id, "dbo", name, kind, 1, null, null);
        var longText = new string('x', 1500);
        meta.ApplyRefresh("p", "db", true, [T(10, "Orders", ObjectKind.Table), T(11, "GetOrders", ObjectKind.Proc)], [], new MetadataBundle(
            [new ColumnRow(10, 1, "Id", "int", null, null, null, false, false, false, null), new ColumnRow(10, 2, "Amount", "decimal(12,2)", null, 12, 2, true, false, false, null, Comment: "  Gross  ")],
            [new ParamRow(11, 1, "@top", "int", null, false, true, Default: "10"), new ParamRow(11, 2, "@id", "int", null, false, false)],
            [new IndexRow(10, "IX_Orders_Amount", false, false, ["Amount"]), new IndexRow(10, "PK_Orders", true, true, ["Id"])],
            [], Comments: [new ObjectNote(10, longText), new ObjectNote(11, "   ")]), "16");
        var snap = meta.Load("p", "db");
        var orders = snap.Objects.Single(o => o.Id == 10);
        Assert.Equal(MetadataStore.MaxCommentLength, orders.Comment!.Length);
        Assert.EndsWith("…", orders.Comment);
        Assert.Equal("Gross", orders.Columns!.Single(c => c.Name == "Amount").Comment);
        Assert.Null(orders.Columns!.Single(c => c.Name == "Id").Comment);
        Assert.True(orders.Columns!.Single(c => c.Name == "Id").Pk);
        Assert.Equal(["PK_Orders", "IX_Orders_Amount"], orders.Indexes!.Select(i => i.Name));
        var proc = snap.Objects.Single(o => o.Id == 11);
        Assert.Null(proc.Comment); // blank
        Assert.Null(proc.Indexes);
        Assert.Equal([("@top", true, "10"), ("@id", false, null)], proc.Params!.Select(x => (x.Name, x.HasDefault, x.Default)));
        // meta.objects (a subset) carries the same.
        Assert.Equal("Gross", meta.Load("p", "db", [10]).Objects.Single().Columns!.Single(c => c.Name == "Amount").Comment);
    }

    [Fact]
    public void A_v14_file_gains_the_constraint_flag_and_only_its_duckdb_snapshots_ask_for_a_full_refresh()
    {
        // Review of completion Phase 2 slice 1b: DuckDB lists UNIQUE constraints with its CREATE INDEX indexes, and only the
        // second block a rename. Rows cached before v15 cannot tell them apart, so a DuckDB snapshot reads every table again.
        var path = Path.Combine(_dir, $"v14-{Guid.NewGuid():N}.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, """
            ALTER TABLE idx DROP COLUMN from_constraint;
            INSERT INTO profile (id, name, engine) VALUES ('duck', 'd', 'duckDb'), ('pg', 'p', 'pg');
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES
              ('duck', 'shop', 1000, 'v1.5.6', 'fresh', NULL), ('duck', 'old', 1000, 'v1.5.6', 'error', 'gone'), ('pg', 'db', 1000, '16', 'fresh', NULL);
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES ('duck', 'shop', 1, 'main', 'coupons', 'table', 5);
            INSERT INTO idx (profile_id, database, object_id, name, is_unique, is_primary, columns_json, not_key) VALUES ('duck', 'shop', 1, 'coupons_code_key', 1, 0, '["code"]', 0);
            PRAGMA user_version = 14;
            """);
        Assert.False(HasColumn(path, "idx", "from_constraint"));
        var store = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.True(HasColumn(path, "idx", "from_constraint"));
        Assert.Equal("empty", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'duck' AND database = 'shop'"));
        Assert.Equal("error", Scalar(path, "SELECT status FROM schema_snapshot WHERE database = 'old'")); // keeps its message
        Assert.Equal("fresh", Scalar(path, "SELECT status FROM schema_snapshot WHERE profile_id = 'pg'"));
        // The cached row reads as an index until the refresh says otherwise; a new row keeps the flag.
        var meta = new MetadataStore(store);
        Assert.False(Assert.Single(meta.Details("duck", "shop", 1).Indexes).Constraint);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-07: a build older than step 15 writes DuckDB index rows without the constraint flag into a newer
    /// file; opened by this build again no step runs (the file already says 15+). A NULL flag is "unknown": that table's
    /// marker is cleared, so the next refresh reads its details again. Other DuckDB tables and other engines keep theirs.
    /// </summary>
    [Fact]
    public void A_duckdb_index_row_without_its_constraint_flag_after_a_downgrade_has_its_table_read_again()
    {
        var path = Path.Combine(_dir, $"downgrade-{Guid.NewGuid():N}.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, """
            INSERT INTO profile (id, name, engine) VALUES ('duck', 'd', 'duckDb'), ('pg', 'p', 'pg');
            INSERT INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date) VALUES
              ('duck', 'shop', 1, 'main', 'coupons', 'table', 5), ('duck', 'shop', 2, 'main', 'orders', 'table', 6), ('pg', 'db', 1, 'public', 't', 'table', 7);
            INSERT INTO idx (profile_id, database, object_id, name, is_unique, is_primary, columns_json, not_key, from_constraint) VALUES
              ('duck', 'shop', 1, 'coupons_code_key', 1, 0, '["code"]', 0, NULL),
              ('duck', 'shop', 2, 'orders_pkey', 1, 1, '["id"]', 0, 1),
              ('pg', 'db', 1, 't_pkey', 1, 1, '["id"]', 0, NULL);
            """);
        SqliteConnection.ClearAllPools();
        _ = new LocalStore(path);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.IsType<DBNull>(Scalar(path, "SELECT modify_date FROM obj WHERE profile_id = 'duck' AND object_id = 1"));
        Assert.Equal(6L, Scalar(path, "SELECT modify_date FROM obj WHERE profile_id = 'duck' AND object_id = 2"));
        Assert.Equal(7L, Scalar(path, "SELECT modify_date FROM obj WHERE profile_id = 'pg'"));
    }
}

/// <summary>
/// M22: a damaged store.db is set aside and replaced instead of failing every start; a store about to be upgraded is
/// copied first; two app instances opening one old file migrate it once.
/// </summary>
// Both classes set the static LocalStore.AfterMigrationStep hook: one collection, so they never run at the same time
// (a parallel finally cleared the other test's hook; Windows CI, 2026-11-09).
[Collection("local-store-hooks")]
public class StoreRecoveryTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("qstore-rec-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    static object? Scalar(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    static void Exec(string path, string sql)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    string OldFile(string name, int version = 3)
    {
        var path = Path.Combine(_dir, name);
        _ = new LocalStore(path);
        new ProfileStore(new LocalStore(path)).Save(new Profile { Id = "p1", Name = "kept", Engine = Engine.Pg, Host = "h" });
        // As the 0.1.x builds left it: no location columns, an older version.
        if (version < 4) Exec(path, $"ALTER TABLE profile DROP COLUMN location; ALTER TABLE profile DROP COLUMN file_grant_id; PRAGMA user_version = {version};");
        SqliteConnection.ClearAllPools();
        return path;
    }

    // The open store holds its WAL; Windows refuses File.ReadAllText on it unless the read shares write access.
    static string ReadShared(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(s).ReadToEnd();
    }

    [Fact]
    public void A_file_that_is_not_a_database_is_set_aside_with_its_wal_and_a_fresh_store_opens()
    {
        var path = Path.Combine(_dir, "store.db");
        File.WriteAllText(path, "this is not a SQLite file, but it is long enough to have a header of its own " + new string('x', 200));
        File.WriteAllText(path + "-wal", "stale wal");
        var store = LocalStore.OpenOrRecover(path, null, out var setAside);
        Assert.NotNull(setAside);
        Assert.StartsWith("store.db.corrupt-", Path.GetFileName(setAside));
        Assert.StartsWith("this is not a SQLite file", File.ReadAllText(setAside!));
        // The old WAL never meets the new file: moved with it, or (not a WAL SQLite can read) dropped by SQLite itself.
        Assert.False(File.Exists(path + "-wal") && ReadShared(path + "-wal") == "stale wal");
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Empty(new ProfileStore(store).List());
        if (!OperatingSystem.IsWindows()) Assert.Equal(Querithm.Core.Store.PrivateFiles.FileMode, File.GetUnixFileMode(setAside!) & (UnixFileMode)0x1FF);
    }

    [Fact]
    public void A_store_whose_schema_page_is_damaged_is_set_aside()
    {
        var path = Path.Combine(_dir, "store.db");
        _ = new LocalStore(path);
        SqliteConnection.ClearAllPools();
        Exec(path, "PRAGMA wal_checkpoint(TRUNCATE);");
        // Keep the 100-byte header, overwrite the rest of page 1 (sqlite_schema) with junk.
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(100, SeekOrigin.Begin);
            fs.Write(Enumerable.Repeat((byte)0xA5, 3000).ToArray());
        }
        _ = LocalStore.OpenOrRecover(path, null, out var setAside);
        Assert.NotNull(setAside);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
    }

    [Fact]
    public void A_good_store_is_never_set_aside()
    {
        var path = OldFile("good.db", LocalStore.Version);
        _ = LocalStore.OpenOrRecover(path, null, out var setAside);
        Assert.Null(setAside);
        Assert.Equal("kept", Scalar(path, "SELECT name FROM profile WHERE id = 'p1'"));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
    }

    [Fact]
    public void A_read_only_store_is_reported_not_set_aside()
    {
        if (OperatingSystem.IsWindows()) return;
        // An old version: the upgrade must write, which a read-only file refuses (SQLITE_READONLY) — no damage.
        var path = OldFile("readonly.db");
        File.SetUnixFileMode(path, UnixFileMode.UserRead);
        try
        {
            if (Environment.UserName == "root") return; // root writes anyway
            Assert.ThrowsAny<SqliteException>(() => LocalStore.OpenOrRecover(path, null, out _));
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        }
        finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Fact]
    public void An_upgrade_first_copies_the_file_as_it_was_and_keeps_the_newest_two_copies()
    {
        var path = OldFile("store.db");
        for (var v = 0; v < 3; v++)
        {
            File.WriteAllText($"{path}.v9{v}.bak", "older copy");
            File.SetLastWriteTimeUtc($"{path}.v9{v}.bak", DateTime.UtcNow.AddDays(-10 + v));
        }
        _ = new LocalStore(path);
        var bak = path + ".v3.bak";
        Assert.True(File.Exists(bak));
        // The copy is the file before the upgrade: version 3, no location column, the profile row.
        Assert.Equal(3L, Scalar(bak, "PRAGMA user_version"));
        Assert.Equal(0L, Scalar(bak, "SELECT count(*) FROM pragma_table_info('profile') WHERE name = 'location'"));
        Assert.Equal("kept", Scalar(bak, "SELECT name FROM profile WHERE id = 'p1'"));
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Equal(new[] { "store.db.v3.bak", "store.db.v92.bak" }, Directory.GetFiles(_dir, "store.db.v*.bak").Select(Path.GetFileName).Order().ToArray());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        if (!OperatingSystem.IsWindows()) Assert.Equal(Querithm.Core.Store.PrivateFiles.FileMode, File.GetUnixFileMode(bak) & (UnixFileMode)0x1FF);
        // A store at the current version is not copied again.
        File.Delete(bak);
        _ = new LocalStore(path);
        Assert.False(File.Exists(bak));
    }

    [Fact]
    public void The_copy_includes_rows_still_in_the_wal()
    {
        var path = OldFile("wal.db");
        // A pooled connection keeps the WAL from being checkpointed into the main file while the row is written.
        using var keep = new SqliteConnection($"Data Source={path}");
        keep.Open();
        using (var cmd = keep.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_autocheckpoint = 0; INSERT INTO setting (key, value_json) VALUES ('in-wal', '1');";
            cmd.ExecuteNonQuery();
        }
        Assert.True(new FileInfo(path + "-wal").Length > 0);
        _ = new LocalStore(path);
        Assert.Equal("1", Scalar(path + ".v3.bak", "SELECT value_json FROM setting WHERE key = 'in-wal'"));
    }

    [Fact]
    public async Task Two_instances_opening_one_old_file_at_once_both_succeed_and_migrate_it_once()
    {
        var path = OldFile("shared.db");
        var steps = 0;
        LocalStore.AfterMigrationStep = (p, to) =>
        {
            if (p != path || to != LocalStore.Version) return;
            Interlocked.Increment(ref steps);
            // Hold the write lock a while so the other opener is surely waiting on it.
            Thread.Sleep(300);
        };
        try
        {
            using var go = new Barrier(2);
            var opens = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                go.SignalAndWait();
                return new LocalStore(path);
            })).ToArray();
            await Task.WhenAll(opens).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(60)));
        }
        finally { LocalStore.AfterMigrationStep = null; }
        Assert.Equal(1, steps);
        Assert.Equal((long)LocalStore.Version, Scalar(path, "PRAGMA user_version"));
        Assert.Single(Directory.GetFiles(_dir, "shared.db.v*.bak"));
        Assert.Equal("kept", Scalar(path, "SELECT name FROM profile WHERE id = 'p1'"));
    }
    // ------------------------------------------------------------------ 8a review: downgrades and locks are not damage

    /// <summary>A current file whose schema holds a table this build's SQLite cannot parse (as a newer build might write).</summary>
    string UnparsableFile(string name, long version)
    {
        var path = OldFile(name, LocalStore.Version);
        Exec(path, $"""
            CREATE TABLE future (a INT);
            PRAGMA writable_schema = ON;
            UPDATE sqlite_master SET sql = 'CREATE TABLE future (a INT) FUTURE_OPTION' WHERE name = 'future';
            PRAGMA writable_schema = OFF;
            PRAGMA user_version = {version};
            """);
        SqliteConnection.ClearAllPools();
        return path;
    }

    [Fact]
    public void A_store_from_a_newer_build_that_this_build_cannot_read_is_refused_and_left_as_it_is()
    {
        var path = UnparsableFile("newer.db", LocalStore.Version + 1);
        var before = File.ReadAllBytes(path);

        var ex = Assert.Throws<StoreRefusedException>(() => LocalStore.OpenOrRecover(path, null, out _));

        Assert.Contains("written by a newer version of Querithm", ex.Message);
        Assert.Contains($"data version {LocalStore.Version + 1}", ex.Message);
        SqliteConnection.ClearAllPools();
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*")); // never quarantined: the newer build reads it again
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_store_whose_schema_does_not_parse_is_refused_not_set_aside()
    {
        var path = UnparsableFile("schema.db", LocalStore.Version);
        var ex = Assert.Throws<StoreRefusedException>(() => LocalStore.OpenOrRecover(path, null, out _));
        Assert.Contains("schema this version cannot read", ex.Message);
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void A_store_another_connection_holds_exclusively_is_reported_and_never_set_aside()
    {
        var path = OldFile("locked.db", LocalStore.Version);
        using (var holder = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            holder.Open();
            using (var cmd = holder.CreateCommand())
            {
                cmd.CommandText = "PRAGMA locking_mode = EXCLUSIVE; BEGIN EXCLUSIVE; UPDATE profile SET name = name;";
                cmd.ExecuteNonQuery();
            }
            var ex = Assert.ThrowsAny<SqliteException>(() => LocalStore.OpenOrRecover(path, null, out _, null, TimeSpan.FromSeconds(1)));
            Assert.Contains(ex.SqliteErrorCode, new[] { 5, 6 }); // BUSY / LOCKED: says nothing about the file
            Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
        }
        SqliteConnection.ClearAllPools();
        // Once the other connection lets go, the same file opens with its data.
        _ = LocalStore.OpenOrRecover(path, null, out var setAside);
        Assert.Null(setAside);
        Assert.Equal("kept", Scalar(path, "SELECT name FROM profile WHERE id = 'p1'"));
    }

    // ------------------------------------------------------------------ 8a review: history secrets an older build kept

    [Fact]
    public void The_v5_step_masks_secrets_in_history_an_older_build_kept_while_the_copy_before_it_keeps_them()
    {
        var path = OldFile("hist.db", 4);
        Exec(path, """
            INSERT INTO profile (id, name, engine) VALUES ('pg1', 'pg', 'pg');
            INSERT INTO history (profile_id, executed_at, sql, status, error) VALUES ('pg1', 1, 'ALTER ROLE app PASSWORD ''Hunter2!''', 'Failed', 'syntax error at or near ''Hunter2!''');
            INSERT INTO history (profile_id, executed_at, sql, status) VALUES ('pg1', 2, 'ALTER ROLE app PASSWORD ''***''', 'Done');
            INSERT INTO history (profile_id, executed_at, sql, status) VALUES ('gone', 3, 'CREATE USER u IDENTIFIED BY ''zqmysql9''', 'Done');
            INSERT INTO history (profile_id, executed_at, sql, status) VALUES ('pg1', 4, 'SELECT 1', 'Done');
            ALTER TABLE history DROP COLUMN preview;
            ALTER TABLE history DROP COLUMN sql_length;
            PRAGMA user_version = 4;
            """);
        SqliteConnection.ClearAllPools();
        var redact = LocalStore.HistoryRedactor([new Querithm.Providers.SqlServer.SqlServerProvider(), new Querithm.Providers.Postgres.PostgresProvider(), new Querithm.Providers.MySql.MySqlProvider()]);

        var history = new HistoryStore(new LocalStore(path, null, redact));

        var rows = history.List(new HistoryListParams { Limit = 10 }).OrderBy(r => r.ExecutedAt).ToArray();
        Assert.Equal(
            ["ALTER ROLE app PASSWORD <redacted>", "ALTER ROLE app PASSWORD <redacted>", "CREATE USER u IDENTIFIED BY <redacted>", "SELECT 1"],
            rows.Select(r => r.Sql));
        Assert.DoesNotContain("Hunter2!", rows[0].Error);
        // The full-text index no longer holds the secrets as terms.
        Assert.Empty(history.Search(new HistorySearchParams { Text = "Hunter2" }));
        Assert.Empty(history.Search(new HistorySearchParams { Text = "zqmysql9" }));
        Assert.Single(history.Search(new HistorySearchParams { Text = "IDENTIFIED" }));
        Assert.Equal(0L, Scalar(path, "SELECT count(*) FROM history WHERE sql LIKE '%Hunter2%' OR error LIKE '%Hunter2%' OR sql LIKE '%***%'"));
        // The copy made before the upgrade is the file as it was: it still holds them (documented, §8).
        Assert.Equal(1L, Scalar(path + ".v4.bak", "SELECT count(*) FROM history WHERE sql LIKE '%Hunter2!%'"));
    }
}


/// <summary>Triggers in the metadata cache (§8): parent ids, definition fill, and incremental refresh.</summary>
public class TriggerMetadataStoreTests
{
    [Fact]
    public void Triggers_keep_their_parent_and_join_the_definition_fill()
    {
        var store = new MetadataStore(LocalStore.InMemory());
        store.ApplyRefresh("p", "db", true,
            [
                new ObjectStamp(1, "dbo", "Orders", ObjectKind.Table, 1, null),
                new ObjectStamp(2, "dbo", "trg_Orders_audit", ObjectKind.Trigger, 1, null, 1),
                new ObjectStamp(3, "dbo", "v", ObjectKind.View, 1, null),
            ], [], new MetadataBundle([], [], [], []), "16");
        var snap = store.Load("p", "db");
        var trigger = snap.Objects.Single(o => o.Kind == ObjectKind.Trigger);
        Assert.Equal((1L, (SnapColumn[]?)null), (trigger.ParentObjectId, trigger.Columns));
        Assert.All(snap.Objects.Where(o => o.Kind != ObjectKind.Trigger), o => Assert.Null(o.ParentObjectId));
        Assert.Equal([2L, 3L], store.MissingDefinitionIds("p", "db").Order());
        // A login without VIEW DEFINITION reads NULL: recorded as "not available", not fetched again.
        store.CacheDefinitions("p", "db", [(2, null), (3, "CREATE VIEW dbo.v AS SELECT 1 AS x")]);
        Assert.Empty(store.MissingDefinitionIds("p", "db"));
        Assert.Null(store.Definitions("p", "db")[2]);
    }

    [Fact]
    public void An_incremental_refresh_replaces_a_changed_trigger_and_drops_a_removed_one()
    {
        var store = new MetadataStore(LocalStore.InMemory());
        store.ApplyRefresh("p", "db", true,
            [new ObjectStamp(1, "public", "items", ObjectKind.Table, 1, null), new ObjectStamp(2, "public", "items", ObjectKind.Trigger, 1, null, 1),
             new ObjectStamp(3, "public", "t_gone", ObjectKind.Trigger, 1, null, 1)], [], new MetadataBundle([], [], [], []), "16");
        store.CacheDefinitions("p", "db", [(2, "CREATE TRIGGER items BEFORE UPDATE ON public.items FOR EACH ROW EXECUTE FUNCTION f();")]);
        store.ApplyRefresh("p", "db", false, [new ObjectStamp(2, "public", "items", ObjectKind.Trigger, 9, null, 1)], [3], new MetadataBundle([], [], [], []), "16");
        var snap = store.Load("p", "db");
        // PostgreSQL lets a trigger share its table's name: both stay, told apart by kind.
        Assert.Equal([(ObjectKind.Table, 1L), (ObjectKind.Trigger, 2L)], snap.Objects.Select(o => (o.Kind, o.Id)).OrderBy(x => x.Id));
        Assert.Equal(9L, store.GetMarkers("p", "db")[2]);
        // The changed trigger's cached text is dropped, so the next fill reads the new definition.
        Assert.Equal([2L], store.MissingDefinitionIds("p", "db"));
    }
}
