using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Providers.DuckDb;
using Querithm.Providers.Postgres;

namespace Querithm.Tests;

/// <summary>lang.check at the service: what it reads of the schema cache, and what a session's runs take from it.</summary>
public sealed class LiveCheckServiceTests
{
    static (LanguageService Service, SchemaCache Cache, Func<int> Loads) Rig()
    {
        var store = new MetadataStore(LocalStore.InMemory());
        store.ApplyRefresh("p", "shop", true, [new ObjectStamp(20001, "public", "orders", ObjectKind.Table, 1, null)], [],
            new MetadataBundle([new ColumnRow(20001, 1, "id", "integer", null, null, null, false, false, false, null), new ColumnRow(20001, 2, "total", "integer", null, null, null, true, false, false, null)], [], [], []), "16");
        var loads = 0;
        var cache = new SchemaCache(store) { AfterLoad = _ => Interlocked.Increment(ref loads) };
        return (new LanguageService(new ProviderRegistry([new PostgresProvider(), new DuckDbProvider()]), cache), cache, () => Volatile.Read(ref loads));
    }

    static CheckParams Of(string text, string? session = null) => new() { DocId = "d", Text = text, Dialect = Dialect.Pg, ProfileId = "p", Database = "shop", SessionId = session };

    [Fact]
    public async Task A_schema_that_is_not_in_memory_is_not_loaded_for_a_check()
    {
        var (svc, cache, loads) = Rig();
        var r = await svc.CheckAsync(Of("SELECT totl FROM orders"));
        Assert.Equal((false, 0, 0), (r.Ready, r.Diagnostics.Length, loads()));
        _ = cache.Get("p", "shop"); // completion or the explorer asked for it
        r = await svc.CheckAsync(Of("SELECT totl FROM orders"));
        Assert.True(r.Ready);
        Assert.Equal(CheckCodes.UnknownColumn, Assert.Single(r.Diagnostics).Code);
        Assert.Equal(1, loads());
        Assert.False((await svc.CheckAsync(Of("SELECT totl FROM orders") with { Database = "another" })).Ready);
        Assert.False((await svc.CheckAsync(Of("SELECT totl FROM orders") with { ProfileId = null })).Ready);
        Assert.Equal(1, loads());
    }

    [Fact]
    public async Task After_a_run_that_may_give_the_session_names_of_its_own_a_bare_table_is_never_missing()
    {
        var (svc, cache, _) = Rig();
        _ = cache.Get("p", "shop");
        async Task<int> Found(string sql, string? session) => (await svc.CheckAsync(Of(sql, session))).Diagnostics.Length;
        cache.NoteRun("s1", "SELECT * FROM orders; UPDATE orders SET total = 1");
        Assert.Equal(1, await Found("SELECT a FROM scratch", "s1"));
        cache.NoteRun("s1", "CREATE TEMP TABLE scratch (a int)");
        Assert.Equal(0, await Found("SELECT a FROM scratch", "s1"));
        Assert.Equal(1, await Found("SELECT o.totl FROM public.orders o", "s1")); // a name in full is what it was
        Assert.Equal(1, await Found("SELECT a FROM scratch", "s2")); // another tab
        cache.RemoveScope("s1", "p");
        Assert.Equal(1, await Found("SELECT a FROM scratch", "s1"));
        // Another role's search path, a routine's own tables, a sql_mode of the session's (review 2026-12-16).
        foreach (var (n, sql) in new[] { "SET LOCAL ROLE r", "set session authorization u", "CALL\nmk()", "SET SESSION sql_mode = ''", "SET @@sql_mode = 'ANSI'" }.Index())
        {
            cache.NoteRun($"w{n}", sql);
            Assert.True(cache.MayDiffer($"w{n}"), sql);
        }
        // USE chooses a schema on DuckDB.
        Assert.False(cache.MayDiffer("s3"));
        cache.NoteRun("s3", "USE other");
        Assert.False(cache.MayDiffer("s3"));
        cache.NoteRun("s3", "USE other", useIsSchema: true);
        Assert.True(cache.MayDiffer("s3"));
    }
}
