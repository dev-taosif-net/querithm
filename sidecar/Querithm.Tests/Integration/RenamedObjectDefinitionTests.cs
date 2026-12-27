using Querithm.Contract;
using Xunit;

namespace Querithm.Tests.Integration;

/// <summary>
/// An object's id outlives its name: renamed away and made again under the old name, a tab bound to the old id must read
/// the object that has the name now, not the renamed one ("Compare with the server" said nothing had changed, and Apply
/// overwrote the new object without a word; review 2026-12-15).
/// </summary>
public sealed class RenamedObjectDefinitionTests
{
    static async Task Ok(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, $"{r.Done.Error?.Message}\n{sql}");
    }

    static async Task<DefinitionResult> Read(TestHost h, string sid, string schema, string name, ObjectKind kind, long? id) =>
        await h.Rpc.MetaDefinition(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = schema, Name = name, Kind = kind, ObjectId = id } });

    static async Task<SnapObject[]> Objects(TestHost h, Profile p, string database)
    {
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, database);
        return (await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = database })).Objects;
    }

    [IntegrationFact]
    public async Task Sql_server_reads_the_procedure_that_has_the_name_now()
    {
        await using var h = new TestHost();
        await h.EnsureDatabaseAsync(Engine.Mssql, "querithm_edit");
        var (p, sid) = await h.OpenMssqlAsync("querithm_edit");
        await Ok(h, sid, "DROP PROCEDURE IF EXISTS dbo.q_ren, dbo.q_ren_old;\nGO\nCREATE PROCEDURE dbo.q_ren AS SELECT 'first' AS v;\nGO");
        try
        {
            var id = (await Objects(h, p, "querithm_edit")).Single(o => o.Name == "q_ren").Id;
            Assert.Contains("'first'", (await Read(h, sid, "dbo", "q_ren", ObjectKind.Proc, id)).Sql);
            await Ok(h, sid, "EXEC sp_rename 'dbo.q_ren', 'q_ren_old';\nGO\nCREATE PROCEDURE dbo.q_ren AS SELECT 'second' AS v;\nGO");
            var objects = await Objects(h, p, "querithm_edit");
            Assert.Equal(id, objects.Single(o => o.Name == "q_ren_old").Id);
            Assert.Contains("'second'", (await Read(h, sid, "dbo", "q_ren", ObjectKind.Proc, id)).Sql);
            // Only renamed away: there is no object of that name any more, and the renamed one does not stand in for it.
            await Ok(h, sid, "DROP PROCEDURE dbo.q_ren");
            Assert.Equal("noDefinition", (await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => Read(h, sid, "dbo", "q_ren", ObjectKind.Proc, id))).Code);
            // The text read by the stale id is not stored as the renamed object's.
            var cached = h.Services.Metadata.Store.Definition(p.Id, "querithm_edit", id);
            Assert.True(cached == null || cached.Contains("'first'", StringComparison.Ordinal), cached);
        }
        finally { await Ok(h, sid, "DROP PROCEDURE IF EXISTS dbo.q_ren, dbo.q_ren_old"); }
    }

    /// <summary>"Script as DROP" on a trigger renamed away dropped the renamed one.</summary>
    [IntegrationFact]
    public async Task Postgresql_scripts_and_reads_the_trigger_that_has_the_name_now()
    {
        await using var h = new TestHost();
        var (p, sid) = await h.OpenPgAsync();
        var s = $"q_ren_{Guid.NewGuid():N}"[..14];
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}.a (i int); CREATE TABLE {s}.b (i int);
            CREATE FUNCTION {s}.f1() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END';
            CREATE FUNCTION {s}.f2() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NEW; END';
            CREATE TRIGGER tr BEFORE INSERT ON {s}.a FOR EACH ROW EXECUTE FUNCTION {s}.f1();
            """);
        try
        {
            var id = (await Objects(h, p, p.DatabaseDefault ?? "postgres")).Single(o => o.Schema == s && o.Kind == ObjectKind.Trigger).Id;
            DefinitionParams At(long? oid) => new() { SessionId = sid, Object = new ObjectRef { Schema = s, Name = "tr", Kind = ObjectKind.Trigger, ObjectId = oid } };
            async Task<string> Drop(long? oid) => (await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = At(oid).Object, Kind = ScriptKind.Drop })).Sql;
            Assert.Contains($"tr ON {s}.a", await Drop(id));
            Assert.Contains(await h.Rpc.MetaDependencies(At(id)), d => d.Object.Name == "f1");
            await Ok(h, sid, $"ALTER TRIGGER tr ON {s}.a RENAME TO tr_old; CREATE TRIGGER tr BEFORE INSERT ON {s}.b FOR EACH ROW EXECUTE FUNCTION {s}.f2()");
            await Assert.ThrowsAnyAsync<Exception>(() => Drop(id)); // not found: never DROP TRIGGER tr_old
            Assert.Contains($"tr ON {s}.b", await Drop(null));
            Assert.DoesNotContain(await h.Rpc.MetaDependencies(At(id)), d => d.Object.Name == "f1");
        }
        finally { await Ok(h, sid, $"DROP SCHEMA {s} CASCADE"); }
    }

    [IntegrationTheory]
    [InlineData("pg")]
    [InlineData("crdb")]
    public async Task The_postgresql_family_reads_the_view_that_has_the_name_now_and_a_function_by_its_id_and_name(string engine)
    {
        await using var h = engine == "crdb" ? TestCockroach.NewHost() : new TestHost();
        var (p, sid) = engine == "crdb" ? await TestCockroach.OpenAsync(h) : await h.OpenPgAsync();
        var database = engine == "crdb" ? TestCockroach.Database : p.DatabaseDefault ?? "postgres";
        var s = $"q_ren_{Guid.NewGuid():N}"[..14];
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE VIEW {s}.v AS SELECT 'first' AS v;
            CREATE FUNCTION {s}.f(a INT8) RETURNS INT8 LANGUAGE SQL AS 'SELECT 1';
            CREATE FUNCTION {s}.f(a INT8, b INT8) RETURNS INT8 LANGUAGE SQL AS 'SELECT 2';
            """);
        try
        {
            var objects = await Objects(h, p, database);
            var view = objects.Single(o => o.Schema == s && o.Name == "v").Id;
            var routines = objects.Where(o => o.Schema == s && o.Name == "f").Select(o => o.Id).ToArray();
            Assert.Equal(2, routines.Length);
            // Each overload by its own id.
            var texts = new List<string>();
            foreach (var id in routines) texts.Add((await Read(h, sid, s, "f", ObjectKind.Func, id)).Sql);
            Assert.Contains(texts, t => t.Contains("SELECT 1", StringComparison.Ordinal));
            Assert.Contains(texts, t => t.Contains("SELECT 2", StringComparison.Ordinal));

            await Ok(h, sid, $"ALTER VIEW {s}.v RENAME TO v_old");
            await Ok(h, sid, $"CREATE VIEW {s}.v AS SELECT 'second' AS v");
            Assert.Contains("second", (await Read(h, sid, s, "v", ObjectKind.View, view)).Sql);

            // A renamed function is gone under its old name: the other overload is never read for it.
            var first = routines[texts.FindIndex(t => t.Contains("SELECT 1", StringComparison.Ordinal))];
            await Ok(h, sid, $"ALTER FUNCTION {s}.f(INT8) RENAME TO f_old");
            var e = await Assert.ThrowsAsync<Querithm.Core.QuerithmException>(() => Read(h, sid, s, "f", ObjectKind.Func, first));
            Assert.Equal("noDefinition", e.Code);

            // OPEN-ITEMS 2026-12-15: dropped and made again beside the other overload, as Apply on a tab with a DROP and a CREATE
            // does. The next snapshot has one id more of that name, and it reads the new text: what the tab is bound to then.
            var second = routines.Single(id => id != first);
            await Ok(h, sid, $"DROP FUNCTION {s}.f_old(INT8)");
            await Ok(h, sid, $"CREATE FUNCTION {s}.f(a INT8) RETURNS INT8 LANGUAGE SQL AS 'SELECT 3'");
            var now = (await Objects(h, p, database)).Where(o => o.Schema == s && o.Name == "f").Select(o => o.Id).ToArray();
            Assert.Contains(second, now);
            Assert.DoesNotContain(first, now);
            Assert.Contains("SELECT 3", (await Read(h, sid, s, "f", ObjectKind.Func, Assert.Single(now, id => id != second))).Sql);
        }
        finally { await Ok(h, sid, $"DROP SCHEMA {s} CASCADE"); }
    }
}
