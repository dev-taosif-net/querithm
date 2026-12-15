using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: find usages and rename on the pinned CockroachDB node (QUERITHM_IT=1, fixture profile <c>cockroach</c>).
/// Definitions come from pg_views / pg_get_functiondef / pg_get_triggerdef, with names written database.schema.name. The
/// server keeps what views and routines read and refuses a rename under them (2BP01), so Querithm refuses it first with
/// their names; triggers, foreign keys and sequence defaults follow a rename, so the script is one ALTER that runs.
/// </summary>
[Collection("cockroach")]
public class CockroachDbRefactorTests
{
    static async Task<(TestHost H, Profile P, string Sid, string Schema)> SetupAsync()
    {
        var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        var r = await h.RunAsync(sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}.item (id INT8 PRIMARY KEY, price DECIMAL(10,2), qty INT8);
            CREATE TABLE {s}.lone (id INT8 PRIMARY KEY, note STRING);
            CREATE TABLE {s}.child (id INT8 PRIMARY KEY, lone_id INT8 REFERENCES {s}.lone (id));
            CREATE VIEW {s}.v_cheap AS SELECT id, price FROM {s}.item WHERE price < 10;
            CREATE FUNCTION {s}.total() RETURNS DECIMAL LANGUAGE PLpgSQL AS $$ BEGIN RETURN (SELECT sum(price * qty) FROM {s}.item); END $$;
            CREATE FUNCTION {s}.tf() RETURNS TRIGGER LANGUAGE PLpgSQL AS $$ BEGIN RETURN NEW; END $$;
            CREATE TRIGGER trg BEFORE INSERT ON {s}.lone FOR EACH ROW EXECUTE FUNCTION {s}.tf();
            INSERT INTO {s}.item VALUES (1, 5.00, 2), (2, 20.00, 1);
            """);
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        return (h, p, sid, s);
    }

    static async Task DropAsync(TestHost h, string sid, string s) => await h.RunAsync(sid, $"DROP SCHEMA {s} CASCADE");

    [IntegrationFact]
    public async Task Usages_are_found_in_views_routines_triggers_and_tabs()
    {
        var (h, _, sid, s) = await SetupAsync();
        await using var _ = h;
        Assert.True((await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid })).References.Available);
        var qty = await h.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = s, Name = "item", Column = "qty" },
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = $"SELECT qty FROM {s}.item; SELECT 'qty' AS x" }],
        });
        var where = qty.Hits.Select(x => x.Object?.Name ?? x.TabId).ToHashSet();
        Assert.Contains("total", where);
        Assert.Contains("t1", where);
        Assert.DoesNotContain("v_cheap", where); // reads id and price only
        Assert.Single(qty.Hits, x => x.TabId == "t1"); // not the string 'qty'
        var item = await h.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = s, Name = "item" } });
        Assert.Contains(item.Hits, x => x.Object?.Name == "v_cheap" && x.Confidence == UsageConfidence.Exact); // FROM querithm.<s>.item
        var lone = await h.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = s, Name = "lone" } });
        Assert.Contains(lone.ServerUpdated, o => o.Name == "trg"); // the trigger follows a rename
        await DropAsync(h, sid, s);
    }

    [IntegrationFact]
    public async Task A_rename_a_view_or_routine_blocks_is_refused_with_their_names_as_the_server_would()
    {
        var (h, _, sid, s) = await SetupAsync();
        await using var _ = h;
        var table = await Assert.ThrowsAsync<Core.QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = s, Name = "item" }, NewName = "article",
        }));
        Assert.Contains($"{s}.v_cheap", table.Message);
        Assert.Contains($"{s}.total", table.Message);
        Assert.Contains("refuses to rename", table.Message);
        // The server agrees: the same ALTER fails with 2BP01 and changes nothing.
        var direct = await h.RunAsync(sid, $"ALTER TABLE {s}.item RENAME TO article");
        Assert.Equal(ExecState.Failed, direct.Done.State);
        Assert.Contains("depends on it", direct.Done.Error!.Message);
        // An unqualified name in a PL/pgSQL body may be a variable: a possible reference is a review line, not a refusal,
        // and the script (one ALTER) is refused by the server when the routine does read it — nothing changes.
        var column = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = s, Name = "item", Column = "qty" }, NewName = "quantity",
        });
        Assert.Contains(column.Warnings, w => w.Contains($"{s}.total") && w.Contains("refuses the rename"));
        Assert.Equal(1, column.Statements);
        var refused = await h.RunAsync(sid, column.Sql);
        Assert.Equal(ExecState.Failed, refused.Done.State);
        Assert.Contains("depends on it", refused.Done.Error!.Message);
        var still = await h.RunAsync(sid, $"SELECT qty FROM {s}.item WHERE id = 1");
        Assert.Equal(ExecState.Done, still.Done.State);
        // A view's column cannot be renamed on CockroachDB (no ALTER VIEW … RENAME COLUMN).
        var viewColumn = await Assert.ThrowsAsync<Core.QuerithmException>(() => h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = s, Name = "v_cheap", Column = "price" }, NewName = "cost",
        }));
        Assert.Contains("column of a view", viewColumn.Message);
        await DropAsync(h, sid, s);
    }

    [IntegrationFact]
    public async Task A_rename_nothing_blocks_is_one_ALTER_that_runs_and_triggers_and_keys_follow_it()
    {
        var (h, _, sid, s) = await SetupAsync();
        await using var _ = h;
        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = s, Name = "lone" }, NewName = "Single One",
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = $"SELECT note FROM {s}.lone" }],
        });
        Assert.False(preview.Transactional);
        Assert.Equal(1, preview.Statements);
        Assert.DoesNotContain("BEGIN", preview.Sql);
        Assert.Contains($"ALTER TABLE \"{s}\".\"lone\" RENAME TO \"Single One\";", preview.Sql);
        Assert.Contains(preview.Objects, o => o.Object.Name == "trg" && o.ServerUpdated);
        Assert.Equal("\"Single One\"", Assert.Single(Assert.Single(preview.Tabs).Edits).Text);
        var run = await h.RunAsync(sid, preview.Sql);
        Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{preview.Sql}");
        // The trigger and the foreign key follow the rename.
        var check = await h.RunAsync(sid, $"INSERT INTO {s}.\"Single One\" VALUES (1, 'a'); INSERT INTO {s}.child VALUES (1, 1)");
        Assert.True(check.Done.State == ExecState.Done, check.Done.Error?.Message);
        var column = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Column, Schema = s, Name = "item", Column = "id" }, NewName = "item_id",
        }).ContinueWith(t => t.Exception?.InnerException as Core.QuerithmException);
        Assert.Contains($"{s}.v_cheap", column?.Message); // id is in the view
        await DropAsync(h, sid, s);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: another database's table of the same schema and name is no usage; a materialized view is
    /// renamed with ALTER MATERIALIZED VIEW (the server refuses ALTER VIEW for one); dependencies come from the definitions
    /// (pg_depend is empty on CockroachDB).
    /// </summary>
    [IntegrationFact]
    public async Task Another_database_s_name_is_no_usage_a_materialized_view_renames_and_dependencies_come_from_text()
    {
        var (h, p, sid, s) = await SetupAsync();
        await using var _ = h;
        var mv = await h.RunAsync(sid, $"CREATE MATERIALIZED VIEW {s}.mv AS SELECT id, qty FROM {s}.item");
        // (The tab's other database need not exist: the text is read, never run.)
        Assert.True(mv.Done.State == ExecState.Done, mv.Done.Error?.Message);
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);

        var usages = await h.Rpc.RefactorFindUsages(new FindUsagesParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.Table, Schema = s, Name = "lone" },
            Tabs = [new OpenTabText { TabId = "t1", Title = "Query 1", Text = $"SELECT x.id FROM querithm_other.{s}.lone AS x;\nSELECT y.id FROM {TestCockroach.Database}.{s}.lone AS y" }],
        });
        var tab = usages.Hits.Where(x => x.TabId == "t1").ToList();
        Assert.Single(tab); // the second line's table only
        Assert.Equal(2, tab[0].Line);

        var deps = await h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = s, Name = "item", Kind = ObjectKind.Table } });
        var usedBy = deps.Where(d => d.Direction == DependencyDirection.UsedBy).Select(d => d.Object.Name).ToHashSet();
        Assert.Contains("v_cheap", usedBy);
        Assert.Contains("total", usedBy);
        Assert.Contains("mv", usedBy);
        var uses = await h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = s, Name = "v_cheap", Kind = ObjectKind.View } });
        Assert.Contains(uses, d => d.Direction == DependencyDirection.Uses && d.Object.Name == "item");

        var preview = await h.Rpc.RefactorPreviewRename(new RenameParams
        {
            SessionId = sid, Target = new RefactorTarget { Kind = RefactorKind.View, Schema = s, Name = "mv" }, NewName = "mv2",
        });
        Assert.Contains($"ALTER MATERIALIZED VIEW \"{s}\".\"mv\" RENAME TO \"mv2\";", preview.Sql);
        var run = await h.RunAsync(sid, preview.Sql);
        Assert.True(run.Done.State == ExecState.Done, $"{run.Done.Error?.Message}\n{preview.Sql}");
        var read = await h.RunAsync(sid, $"SELECT count(*) FROM {s}.mv2");
        Assert.True(read.Done.State == ExecState.Done, read.Done.Error?.Message);
        await DropAsync(h, sid, s);
    }

    /// <summary>A trigger may have a table's name: the table's views and routines are not the trigger's dependents (review 2026-12-15).</summary>
    [IntegrationFact]
    public async Task A_trigger_with_a_tables_name_does_not_list_the_tables_dependents()
    {
        var (h, p, sid, s) = await SetupAsync();
        await using var _ = h;
        var r = await h.RunAsync(sid, $"CREATE TRIGGER item BEFORE INSERT ON {s}.lone FOR EACH ROW EXECUTE FUNCTION {s}.tf()");
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        var objects = (await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = TestCockroach.Database })).Objects;
        var trigger = objects.Single(o => o.Schema == s && o.Name == "item" && o.Kind == ObjectKind.Trigger);
        async Task<HashSet<string>> UsedBy(ObjectKind kind, long? id) =>
            (await h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = s, Name = "item", Kind = kind, ObjectId = id } }))
                .Where(d => d.Direction == DependencyDirection.UsedBy).Select(d => d.Object.Name).ToHashSet();
        Assert.DoesNotContain("v_cheap", await UsedBy(ObjectKind.Trigger, trigger.Id));
        // A table keeps its dependents, with an id from before it was made again too.
        Assert.Contains("v_cheap", await UsedBy(ObjectKind.Table, 999_999_999));
        await DropAsync(h, sid, s);
    }
}
