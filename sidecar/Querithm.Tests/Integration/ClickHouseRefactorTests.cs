using System.Globalization;
using Querithm.Contract;
using Querithm.Core;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5: find usages and rename on the ClickHouse 26.8 fixture (QUERITHM_IT=1), through refactor.* and query.execute as
/// the app runs them: the script renames, creates the views again and changes the materialized views' queries, and afterwards
/// the views read and the materialized views receive rows; what cannot be carried through is refused with the reason. Each
/// test works in a database of its own (other tests share the fixture).
/// </summary>
public sealed class ClickHouseRefactorTests
{
    static async Task<long> CountAsync(string sql) => Convert.ToInt64(await TestClickHouse.ScalarAsync(sql), CultureInfo.InvariantCulture);

    sealed class Rig : IAsyncDisposable
    {
        public required TestClickHouse.Host H { get; init; }
        public required string Db { get; init; }
        public required string Sid { get; init; }
        public required string ProfileId { get; init; }

        public async ValueTask DisposeAsync()
        {
            await H.DisposeAsync();
            try { await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {Db} SYNC"); } catch { /* best effort */ }
        }

        public RefactorTarget Table(string name) => new() { Kind = RefactorKind.Table, Schema = Db, Name = name };
        public RefactorTarget Column(string table, string column) => new() { Kind = RefactorKind.Column, Schema = Db, Name = table, Column = column };

        public Task<RenamePreviewResult> PreviewAsync(RefactorTarget target, string newName) =>
            H.Rpc.RefactorPreviewRename(new RenameParams { SessionId = Sid, Target = target, NewName = newName });

        public async Task RunAsync(string sql)
        {
            var ran = await H.RunAsync(Sid, sql, confirmed: true);
            Assert.True(ran.Done.State == ExecState.Done, $"{ran.Why}\n{sql}");
        }
    }

    /// <summary>src → view v, materialized view mv TO tgt, materialized view mvi with an inner table; one row in each.</summary>
    static async Task<Rig> SetupAsync(params string[] more)
    {
        var db = "q_ch_rf_" + Guid.NewGuid().ToString("N")[..10];
        await TestClickHouse.ExecAsync($"CREATE DATABASE {db}");
        foreach (var s in new[]
        {
            $"CREATE TABLE {db}.src (id UInt64, a String, b Int32) ENGINE = MergeTree ORDER BY id",
            $"CREATE TABLE {db}.tgt (id UInt64, a String) ENGINE = MergeTree ORDER BY id",
            $"CREATE VIEW {db}.v AS SELECT id, a FROM {db}.src WHERE b > 0",
            $"CREATE MATERIALIZED VIEW {db}.mv TO {db}.tgt AS SELECT id, a FROM {db}.src",
            $"CREATE MATERIALIZED VIEW {db}.mvi ENGINE = MergeTree ORDER BY id AS SELECT id, b FROM {db}.src",
            $"INSERT INTO {db}.src VALUES (1, 'x', 1)",
        }.Concat(more.Select(m => m.Replace("{db}", db, StringComparison.Ordinal)))) await TestClickHouse.ExecAsync(s);
        var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http() with { Name = "ch-rf-" + db, DatabaseDefault = db });
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = db, SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(profileId, db);
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = db, SessionId = sid });
        Assert.Contains(snap.Objects, o => o.Name == "src" && o.Columns is { Length: > 0 });
        return new Rig { H = h, Db = db, Sid = sid, ProfileId = profileId };
    }

    [IntegrationFact]
    public async Task Usages_of_a_table_are_found_in_views_materialized_views_and_tabs()
    {
        await using var r = await SetupAsync();
        Assert.True((await r.H.Rpc.SessionCapabilities(new SessionRef { SessionId = r.Sid })).References.Available);
        var found = await r.H.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = r.Sid, Target = r.Table("src"),
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = "SELECT a FROM src; SELECT 'src' -- src" }],
        });
        var where = found.Hits.Select(x => x.Object?.Name ?? x.TabId).ToHashSet();
        Assert.Equal(["mv", "mvi", "t1", "v"], where.Order());
        Assert.Single(found.Hits, x => x.TabId == "t1"); // not the string or the comment
        Assert.All(found.Hits, x => Assert.Equal(UsageConfidence.Exact, x.Confidence));
        // The TO table: only the materialized view that writes into it.
        var tgt = await r.H.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = r.Sid, Target = r.Table("tgt") });
        Assert.Equal("mv", Assert.Single(tgt.Hits).Object?.Name);
        // A column: the views' queries, never their own column lists.
        var a = await r.H.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = r.Sid, Target = r.Column("src", "a") });
        Assert.Equal(["mv", "v"], a.Hits.Select(x => x.Object!.Name).Order());
        Assert.All(a.Hits, x => Assert.Contains("SELECT", x.Snippet));
    }

    [IntegrationFact]
    public async Task Renaming_a_table_creates_the_views_again_and_the_materialized_views_keep_receiving_rows()
    {
        await using var r = await SetupAsync();
        var preview = await r.PreviewAsync(r.Table("src"), "src2");
        Assert.False(preview.Transactional);
        Assert.Contains($"RENAME TABLE {r.Db}.src TO {r.Db}.src2;", preview.Sql);
        Assert.Contains($"CREATE OR REPLACE VIEW {r.Db}.v", preview.Sql);
        Assert.Contains($"ALTER TABLE {r.Db}.mv MODIFY QUERY", preview.Sql);
        Assert.Contains($"ALTER TABLE {r.Db}.mvi MODIFY QUERY", preview.Sql);
        Assert.Contains("Not atomic", preview.Sql);
        Assert.Contains("Materialized views:", preview.Sql);
        Assert.Equal(["mv", "mvi", "v"], preview.Objects.Select(o => o.Object.Name).Order());
        await r.RunAsync(preview.Sql);
        Assert.Equal(1, await CountAsync($"SELECT count() FROM {r.Db}.v"));
        await TestClickHouse.ExecAsync($"INSERT INTO {r.Db}.src2 VALUES (2, 'y', 2)");
        Assert.Equal(2, await CountAsync($"SELECT count() FROM {r.Db}.tgt"));
        Assert.Equal(2, await CountAsync($"SELECT count() FROM {r.Db}.mvi"));
        Assert.Equal(2, await CountAsync($"SELECT count() FROM {r.Db}.v"));
    }

    [IntegrationFact]
    public async Task Renaming_a_column_keeps_the_views_output_columns_and_the_materialized_view_writes_on()
    {
        await using var r = await SetupAsync();
        var preview = await r.PreviewAsync(r.Column("src", "a"), "a2");
        Assert.Contains($"ALTER TABLE {r.Db}.src RENAME COLUMN a TO a2;", preview.Sql);
        Assert.Contains("a2 AS a", preview.Sql);
        Assert.DoesNotContain(preview.Objects, o => o.Object.Name == "mvi"); // it reads id and b only
        await r.RunAsync(preview.Sql);
        Assert.Equal("x", await TestClickHouse.ScalarAsync($"SELECT a FROM {r.Db}.v WHERE id = 1"));
        await TestClickHouse.ExecAsync($"INSERT INTO {r.Db}.src (id, a2, b) VALUES (2, 'y', 2)");
        Assert.Equal("y", await TestClickHouse.ScalarAsync($"SELECT a FROM {r.Db}.tgt WHERE id = 2"));
    }

    [IntegrationFact]
    public async Task What_cannot_be_carried_through_is_refused_with_the_reason()
    {
        await using var r = await SetupAsync();
        async Task<string> Refused(RefactorTarget target, string newName)
        {
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(target, newName));
            Assert.Equal("refactorUnsupported", ex.Code);
            return ex.Message;
        }
        // The materialized view's TO table, and a column it writes there.
        Assert.Contains("writes into", await Refused(r.Table("tgt"), "tgt2"));
        Assert.Contains("writes a of", await Refused(r.Column("tgt", "a"), "a2"));
        // A sorting-key column (the server refuses it: ALTER_OF_COLUMN_IS_FORBIDDEN, measured) and a view's column.
        Assert.Contains("sorting", await Refused(r.Column("src", "id"), "id2"));
        Assert.Contains("column of a view", await Refused(r.Column("v", "a"), "a2"));
        // Find usages still lists them.
        Assert.NotEmpty((await r.H.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = r.Sid, Target = r.Table("tgt") })).Hits);
        // Nothing changed on the server.
        Assert.Equal(1, await CountAsync($"SELECT count() FROM system.tables WHERE database = '{r.Db}' AND name = 'tgt'"));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a partition key's column, a Buffer table on the renamed one, and a Distributed table. What the
    /// refusals say is measured here: the server refuses the first, and the second loses the rows it holds.
    /// </summary>
    [IntegrationFact]
    public async Task Partition_keys_Buffer_and_Distributed_tables_are_checked()
    {
        await using var r = await SetupAsync(
            "CREATE TABLE {db}.pt (d Date, a UInt64) ENGINE = MergeTree PARTITION BY toYYYYMM(d) ORDER BY tuple()",
            "CREATE TABLE {db}.pt_buf AS {db}.pt ENGINE = Buffer({db}, pt, 1, 600, 600, 1000000, 1000000, 100000000, 100000000)",
            "CREATE TABLE {db}.pt_dist AS {db}.pt ENGINE = Distributed('default', '{db}', 'pt')");
        var key = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Column("pt", "d"), "d2"));
        Assert.Contains("d is in the partition key", key.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => TestClickHouse.ExecAsync($"ALTER TABLE {r.Db}.pt RENAME COLUMN d TO d2"));
        var buffer = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Table("pt"), "pt2"));
        Assert.Contains($"{r.Db}.pt_buf", buffer.Message);
        await TestClickHouse.ExecAsync($"INSERT INTO {r.Db}.pt_buf VALUES ('2026-01-01', 1)");
        await TestClickHouse.ExecAsync($"RENAME TABLE {r.Db}.pt TO {r.Db}.pt2");
        try { await TestClickHouse.ExecAsync($"OPTIMIZE TABLE {r.Db}.pt_buf"); } catch { /* the flush may report it */ }
        await TestClickHouse.ExecAsync($"RENAME TABLE {r.Db}.pt2 TO {r.Db}.pt");
        Assert.Equal(0, await CountAsync($"SELECT count() FROM {r.Db}.pt"));
        await TestClickHouse.ExecAsync($"DROP TABLE {r.Db}.pt_buf");
        var preview = await r.PreviewAsync(r.Table("pt"), "pt2");
        Assert.Contains(preview.Warnings, w => w.StartsWith($"The Distributed table {r.Db}.pt_dist sends", StringComparison.Ordinal));
    }

    /// <summary>Review round 1: materialized views the catalog lists as readers, in another database or without a hit.</summary>
    [IntegrationFact]
    public async Task Materialized_views_the_catalog_lists_as_readers_are_never_left_behind_silently()
    {
        await using var r = await SetupAsync(
            "CREATE TABLE {db}.tgt2 (id UInt64, a String) ENGINE = MergeTree ORDER BY id",
            "CREATE TABLE {db}.wide (id UInt64, a String, b Int32) ENGINE = MergeTree ORDER BY id",
            "CREATE MATERIALIZED VIEW {db}.smv TO {db}.wide AS SELECT * FROM {db}.src",
            "CREATE TABLE {db}.buf AS {db}.src ENGINE = Buffer({db}, src, 1, 10, 100, 10000, 1000000, 10000000, 100000000)");
        // A view that selects * names no column: the column rename says so.
        var preview = await r.PreviewAsync(r.Column("src", "a"), "a2");
        Assert.Contains(preview.Warnings, w => w.Contains($"{r.Db}.smv", StringComparison.Ordinal) && w.Contains("selects *", StringComparison.Ordinal));
        Assert.DoesNotContain(preview.Warnings, w => w.Contains($"{r.Db}.mv ", StringComparison.Ordinal)); // mv names a: it is rewritten
        // Review round 2: what is not checked is said (other databases' views, tables whose engine names another table).
        Assert.Contains(preview.Warnings, w => w.StartsWith("Views in other databases are found from their definitions", StringComparison.Ordinal));
        Assert.Contains(preview.Warnings, w => w.Contains($"{r.Db}.buf", StringComparison.Ordinal) && w.Contains("Buffer", StringComparison.Ordinal));

        // One in another database is never scanned: refused, nothing changes.
        var other = r.Db + "_x";
        await TestClickHouse.ExecAsync($"CREATE DATABASE {other}");
        try
        {
            await TestClickHouse.ExecAsync($"CREATE MATERIALIZED VIEW {other}.xmv ENGINE = Memory AS SELECT id FROM {r.Db}.src");
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Table("src"), "src2"));
            Assert.Equal("refactorUnsupported", ex.Code);
            Assert.Contains($"{other}.xmv in another database uses {r.Db}.src", ex.Message);
            // Lead review 2: one in another database that writes into a table (TO) is found from its definition and refused.
            await TestClickHouse.ExecAsync($"CREATE TABLE {other}.x (id UInt64) ENGINE = Memory");
            await TestClickHouse.ExecAsync($"CREATE MATERIALIZED VIEW {other}.tw TO {r.Db}.tgt2 AS SELECT id, 'z' AS a FROM {other}.x");
            var writer = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Table("tgt2"), "tgt3"));
            Assert.Contains($"{other}.tw in another database uses {r.Db}.tgt2", writer.Message);
            Assert.Contains("create it again where it writes into it (TO)", writer.Message);
            await TestClickHouse.ExecAsync($"DROP DATABASE {other} SYNC");
            // Lead review 2: one of this database created since the snapshot was read: refused, with how to fix it.
            await TestClickHouse.ExecAsync($"CREATE MATERIALIZED VIEW {r.Db}.late ENGINE = Memory AS SELECT id FROM {r.Db}.src");
            var late = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Table("src"), "src2"));
            Assert.Contains($"The server lists {r.Db}.late as a materialized view that uses {r.Db}.src", late.Message);
            Assert.Contains("Refresh the database in the explorer", late.Message);
        }
        finally { await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {other} SYNC"); }
    }

    /// <summary>
    /// Review round 2 (after merging the definitions-based dependencies): a plain view is not a materialized view. One in
    /// another database is a review line, not a refusal; a same-database one that selects * gets its own wording.
    /// </summary>
    [IntegrationFact]
    public async Task Plain_views_elsewhere_and_ones_that_select_star_are_review_lines_worded_as_views()
    {
        await using var r = await SetupAsync("CREATE VIEW {db}.sv AS SELECT * FROM {db}.src");
        var column = await r.PreviewAsync(r.Column("src", "a"), "a2");
        Assert.Contains(column.Warnings, w => w.StartsWith($"The view {r.Db}.sv reads {r.Db}.src but does not name a", StringComparison.Ordinal));
        Assert.DoesNotContain(column.Warnings, w => w.Contains($"materialized view {r.Db}.sv", StringComparison.Ordinal));
        var other = r.Db + "_p";
        await TestClickHouse.ExecAsync($"CREATE DATABASE {other}");
        try
        {
            await TestClickHouse.ExecAsync($"CREATE VIEW {other}.pv AS SELECT id FROM {r.Db}.src");
            var table = await r.PreviewAsync(r.Table("src"), "src2");
            Assert.Contains(table.Warnings, w => w.StartsWith($"The view {other}.pv in another database reads {r.Db}.src", StringComparison.Ordinal));
        }
        finally { await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {other} SYNC"); }
    }

    /// <summary>
    /// Verification review: a tab's dictionary whose source query names the renamed column is listed; ticking that reference
    /// refuses the rename with the reason (the query text is never rewritten), and leaving it unticked renames the rest.
    /// </summary>
    [IntegrationFact]
    public async Task A_ticked_dictionary_source_query_reference_refuses_the_rename_and_is_never_rewritten()
    {
        await using var r = await SetupAsync();
        var tab = new OpenTabText { TabId = "t1", Title = "dict.sql", Text = $"CREATE DICTIONARY {r.Db}.qd (id UInt64, a String) PRIMARY KEY id SOURCE(CLICKHOUSE(QUERY 'SELECT id, b AS a FROM {r.Db}.src')) LAYOUT(FLAT()) LIFETIME(0)" };
        var usages = await r.H.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = r.Sid, Target = r.Column("src", "b"), Tabs = [tab] });
        var query = Assert.Single(usages.Hits, h => h.TabId == "t1");
        Assert.Contains("not rewritten by a rename", query.Reason);
        var ticked = await Assert.ThrowsAsync<QuerithmException>(() => r.H.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = r.Sid, Target = r.Column("src", "b"), NewName = "b2", Tabs = [tab], Include = [query.Id],
        }));
        Assert.Equal("invalid", ticked.Code);
        Assert.Contains("not rewritten by a rename", ticked.Message);
        var unticked = await r.H.Rpc.RefactorPreviewRename(new RenameParams { SessionId = r.Sid, Target = r.Column("src", "b"), NewName = "b2", Tabs = [tab] });
        Assert.Contains("RENAME COLUMN", unticked.Sql);
    }

    [IntegrationFact]
    public async Task Renaming_the_source_of_a_refreshable_materialized_view_changes_its_query()
    {
        await using var r = await SetupAsync(
            "CREATE TABLE {db}.rt (id UInt64, a String) ENGINE = MergeTree ORDER BY id",
            "CREATE MATERIALIZED VIEW {db}.rmv REFRESH EVERY 1 HOUR TO {db}.rt AS SELECT id, a FROM {db}.src");
        var preview = await r.PreviewAsync(r.Table("src"), "src2");
        Assert.Contains($"ALTER TABLE {r.Db}.rmv MODIFY QUERY", preview.Sql);
        await r.RunAsync(preview.Sql);
        Assert.Contains($"FROM {r.Db}.src2", (string)(await TestClickHouse.ScalarAsync($"SELECT create_table_query FROM system.tables WHERE database = '{r.Db}' AND name = 'rmv'"))!);
        // Its TO table cannot follow a rename in place: refused (the view is found in its REFRESH … TO header).
        await r.H.Rpc.MetaRefresh(new RefreshParams { ProfileId = r.ProfileId, Database = r.Db, SessionId = r.Sid, Full = true });
        await r.H.Services.Metadata.WaitAsync(r.ProfileId, r.Db);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Table("rt"), "rt2"));
        Assert.Contains("writes into", ex.Message);
    }

    [IntegrationFact]
    public async Task Renaming_a_dictionary_rewrites_dictGet_in_a_view_and_a_table_it_loads_from_is_refused_by_the_server()
    {
        var password = TestClickHouse.Password();
        await using var r = await SetupAsync(
            "CREATE TABLE {db}.dsrc (id UInt64, name String, extra Int32) ENGINE = MergeTree ORDER BY id",
            "INSERT INTO {db}.dsrc VALUES (1, 'one', 0)",
            $"CREATE DICTIONARY {{db}}.d (id UInt64, name String) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'dsrc' DB '{{db}}' USER '{TestClickHouse.Admin}' PASSWORD '{password}')) LAYOUT(FLAT()) LIFETIME(0)",
            "CREATE VIEW {db}.vd AS SELECT id, dictGet('{db}.d', 'name', id) AS n FROM {db}.src");
        Assert.Equal("one", await TestClickHouse.ScalarAsync($"SELECT n FROM {r.Db}.vd WHERE id = 1"));
        // A dictionary's attribute cannot be renamed (NOT_IMPLEMENTED, measured): refused up front.
        var attribute = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Column("d", "name"), "label"));
        Assert.Equal("refactorUnsupported", attribute.Code);
        Assert.Contains("attribute of a dictionary", attribute.Message);
        var preview = await r.PreviewAsync(r.Table("d"), "d2");
        Assert.Contains($"RENAME TABLE {r.Db}.d TO {r.Db}.d2;", preview.Sql);
        Assert.Contains($"dictGet('{r.Db}.d2'", preview.Sql);
        Assert.DoesNotContain(password, preview.Sql);
        await r.RunAsync(preview.Sql);
        Assert.Equal("one", await TestClickHouse.ScalarAsync($"SELECT n FROM {r.Db}.vd WHERE id = 1"));

        // Lead review 2: dictionaries are checked, here and in another database. The table they load from cannot be renamed
        // (the server refuses it): refused up front, naming them; a column one reads is refused; one none reads is renamed.
        var other = r.Db + "_d";
        await TestClickHouse.ExecAsync($"CREATE DATABASE {other}");
        try
        {
            await TestClickHouse.ExecAsync($"CREATE DICTIONARY {other}.od (id UInt64, extra Int32) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'dsrc' DB '{r.Db}' USER '{TestClickHouse.Admin}' PASSWORD '{password}')) LAYOUT(FLAT()) LIFETIME(0)");
            await r.H.Rpc.MetaRefresh(new RefreshParams { ProfileId = r.ProfileId, Database = r.Db, SessionId = r.Sid, Full = true });
            await r.H.Services.Metadata.WaitAsync(r.ProfileId, r.Db);
            var table = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Table("dsrc"), "dsrc2"));
            Assert.Equal("refactorUnsupported", table.Code);
            Assert.Contains($"The dictionaries {r.Db}.d2, {other}.od load from {r.Db}.dsrc", table.Message.Replace($"{other}.od, {r.Db}.d2", $"{r.Db}.d2, {other}.od"));
            Assert.Contains("refuses to rename a table a dictionary loads from", table.Message);
            var name = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Column("dsrc", "name"), "label"));
            Assert.Contains($"The dictionary {r.Db}.d2 loads name from {r.Db}.dsrc", name.Message);
            var extra = await Assert.ThrowsAsync<QuerithmException>(() => r.PreviewAsync(r.Column("dsrc", "extra"), "extra2"));
            Assert.Contains($"The dictionary {other}.od loads extra from {r.Db}.dsrc", extra.Message);
            await TestClickHouse.ExecAsync($"DROP DICTIONARY {other}.od");
            var free = await r.PreviewAsync(r.Column("dsrc", "extra"), "extra2");
            Assert.Contains($"RENAME COLUMN", free.Sql);
            Assert.Equal(1, await CountAsync($"SELECT count() FROM system.tables WHERE database = '{r.Db}' AND name = 'dsrc'"));
        }
        finally { await TestClickHouse.ExecAsync($"DROP DATABASE IF EXISTS {other} SYNC"); }
    }
}
