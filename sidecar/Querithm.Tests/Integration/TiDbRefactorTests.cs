using Querithm.Contract;
using static Querithm.Tests.Integration.TiDbIntegrationTests;
using TiHost = Querithm.Tests.Integration.TiDbIntegrationTests.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D7 find usages, dependencies and rename on the pinned TiDB 8.5.8 (QUERITHM_IT=1): MySQL's rules (views from
/// information_schema, the tabs on tokens; TiDB has no routines or triggers), and the rename script runs on TiDB.
/// </summary>
public sealed class TiDbRefactorTests
{
    const string RfDb = "q_d7_rf";

    static async Task<(TiHost H, Profile P, string Sid)> SetupAsync(string db)
    {
        await ExecAsync($"DROP DATABASE IF EXISTS {db}; CREATE DATABASE {db};", database: null);
        await ExecAsync("""
            CREATE TABLE item (id INT PRIMARY KEY, price DECIMAL(10,2), qty INT);
            CREATE VIEW v_cheap AS SELECT id, price FROM item WHERE price < 10;
            CREATE VIEW v_stock AS SELECT id, qty FROM item WHERE qty > 0;
            CREATE TABLE note (id INT PRIMARY KEY, item INT);
            INSERT INTO item VALUES (1, 5.00, 2), (2, 20.00, 1);
            """, database: db);
        var (h, p, sid) = await OpenAsync(ProfileFor(database: db));
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = db, SessionId = sid, Full = true });
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = db, SessionId = sid });
            if (snap.Objects.Any(o => o.Name == "item" && o.Columns is { Length: > 0 }) && snap.Objects.Any(o => o.Name == "v_stock")) break;
            await Task.Delay(100);
        }
        return (h, p, sid);
    }

    /// <summary>OPEN-ITEMS 2026-12-06: TiDB, as MySQL, has no RENAME COLUMN for a view: the preview refuses it, as the server does.</summary>
    [IntegrationFact]
    public async Task A_view_s_column_rename_is_refused_as_the_server_refuses_it()
    {
        var db = RfDb + "_vc";
        var (h, _, sid) = await SetupAsync(db);
        await using var _ = h;
        var ex = await Assert.ThrowsAsync<Core.QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = db, Name = "v_cheap", Column = "price" }, NewName = "cost",
        }));
        Assert.Contains("cannot rename a column of a view", ex.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => ExecAsync("ALTER TABLE v_cheap RENAME COLUMN price TO cost", database: db));
    }

    [IntegrationFact]
    public async Task Usages_of_a_column_are_found_in_views_and_tabs_and_dependencies_are_the_real_references()
    {
        var (h, _, sid) = await SetupAsync(RfDb + "_u");
        await using var _ = h;
        Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid })).References.Available);
        var r = await h.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = RfDb + "_u", Name = "item", Column = "qty" },
            // A TiDB-only executable comment in a tab is code (the server runs it), so a use inside it counts.
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = "SELECT /*T! qty, */ id FROM item; SELECT 'qty' AS x" }],
        });
        var where = r.Hits.Select(x => x.Object?.Name ?? x.TabId).ToHashSet();
        Assert.Contains("v_stock", where);
        Assert.DoesNotContain("v_cheap", where); // reads id and price only
        Assert.Single(r.Hits, x => x.TabId == "t1"); // not the string 'qty'

        async Task<string[]> Deps(string name, ObjectKind kind, DependencyDirection d) =>
            (await h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = RfDb + "_u", Name = name, Kind = kind } }))
            .Where(x => x.Direction == d).Select(x => x.Object.Name).Order().ToArray();
        Assert.Equal(["item"], await Deps("v_cheap", ObjectKind.View, DependencyDirection.Uses));
        Assert.Equal(["v_cheap", "v_stock"], await Deps("item", ObjectKind.Table, DependencyDirection.UsedBy));
        Assert.Empty(await Deps("note", ObjectKind.Table, DependencyDirection.UsedBy)); // a column named item is not a use of item
    }

    [IntegrationFact]
    public async Task Renaming_a_table_and_a_column_rewrites_the_views_and_the_scripts_run_on_tidb()
    {
        var db = RfDb + "_r";
        var (h, p, sid) = await SetupAsync(db);
        await using var _ = h;
        var table = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = db, Name = "item" }, NewName = "article",
        });
        Assert.Contains("RENAME TABLE", table.Sql);
        Assert.Contains(table.Objects, o => o.Object.Name == "v_cheap");
        Assert.Contains(table.Objects, o => o.Object.Name == "v_stock");
        var (done, _, id) = await Run(h, sid, table.Sql);
        Assert.True(done.Error == null, $"{done.Error?.Message}\n{string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).Select(m => m.Message))}\n{table.Sql}");
        var (check, batches, _) = await Run(h, sid, "SELECT COUNT(*) AS n FROM v_cheap; SELECT SUM(qty) AS q FROM v_stock");
        Assert.Null(check.Error);
        Assert.Equal("1", Text(batches[0], "n"));
        Assert.Equal("3", Text(batches[1], "q"));

        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = db, SessionId = sid, Full = true });
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = db, SessionId = sid });
            if (snap.Objects.Any(o => o.Name == "article" && o.Columns is { Length: > 0 })) break;
            await Task.Delay(100);
        }
        var column = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = db, Name = "article", Column = "qty" }, NewName = "amount",
        });
        Assert.Contains("RENAME COLUMN", column.Sql);
        Assert.Contains(column.Objects, o => o.Object.Name == "v_stock");
        var (renamed, _, cid) = await Run(h, sid, column.Sql);
        Assert.True(renamed.Error == null, $"{renamed.Error?.Message}\n{string.Join("\n", h.Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == cid).Select(m => m.Message))}\n{column.Sql}");
        var (after, rows, _) = await Run(h, sid, "SELECT SUM(amount) AS q FROM article; SELECT COUNT(*) AS n FROM v_stock");
        Assert.Null(after.Error);
        Assert.Equal("3", Text(rows[0], "q"));
    }
}
