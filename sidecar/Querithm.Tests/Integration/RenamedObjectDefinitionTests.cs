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
            // The text read by the stale id is not stored as the renamed object's.
            var cached = h.Services.Metadata.Store.Definition(p.Id, "querithm_edit", id);
            Assert.True(cached == null || cached.Contains("'first'", StringComparison.Ordinal), cached);
        }
        finally { await Ok(h, sid, "DROP PROCEDURE IF EXISTS dbo.q_ren, dbo.q_ren_old"); }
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
        }
        finally { await Ok(h, sid, $"DROP SCHEMA {s} CASCADE"); }
    }
}
