using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Metadata;
using Querithm.Core.Store;

namespace Querithm.Tests;

/// <summary>
/// A read that loads a snapshot while a refresh applies and invalidates it must not put the old snapshot back in the
/// cache. Regression: CI (SessionOwnedTests.Two_memory_tabs_with_the_same_object_names_stay_isolated) saw a memory tab's
/// view stay without its new table: the reader loaded before ApplyRefresh, the invalidation found nothing to remove, and
/// GetOrAdd then cached the old view, already marked Fresh, so nothing ever read it again.
/// </summary>
public class SchemaCacheRaceTests
{
    static readonly ObjectStamp T = new(1, "main", "t", ObjectKind.Table, 1, null);

    static void Apply(MetadataStore store, string db) =>
        store.ApplyRefresh("p", db, true, [T], [], new MetadataBundle([], [], [], []), "1");

    [Fact]
    public void A_session_view_loaded_before_a_refresh_is_not_cached_over_it()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        var db = SchemaCache.SessionDatabase("main", "s1");
        cache.AddScope("s1", "p", inMemory: true);
        // The refresh lands between the reader's load and its store into the cache.
        cache.AfterLoad = key =>
        {
            cache.AfterLoad = null;
            Apply(cache.Ephemeral, db);
            cache.InvalidateSession("p", "main", "s1");
        };
        Assert.Empty(cache.SessionView("p", "main", "s1").Objects); // read before the refresh: old, that is fine
        Assert.Equal(["t"], cache.SessionView("p", "main", "s1").Objects.Select(o => o.Name)); // the next read sees it
    }

    [Fact]
    public void A_session_view_is_the_same_instance_until_its_shared_or_own_snapshot_changes()
    {
        // Regression: every request built a new merged record, so tier 2's per-snapshot schema index was rebuilt on each
        // keystroke in SQLite / DuckDB tabs.
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        Apply(shared, "main");
        cache.AddScope("s1", "p", inMemory: false);
        cache.Ephemeral.ApplyRefresh("p", SchemaCache.SessionDatabase("main", "s1"), true, [new ObjectStamp(2, "temp", "tmp", ObjectKind.Table, 1, null)], [], new MetadataBundle([], [], [], []), "1");
        var first = cache.Get("p", "main", "s1")!;
        Assert.Same(first, cache.Get("p", "main", "s1"));
        Assert.Equal(["t", "tmp"], first.Objects.Select(o => o.Name));
        cache.Invalidate("p", "main");
        Assert.NotSame(first, cache.Get("p", "main", "s1"));
        cache.AddScope("s2", "p", inMemory: true);
        var mem = cache.Get("p", "main", "s2")!;
        Assert.Same(mem, cache.Get("p", "main", "s2"));
        cache.RemoveScope("s1", "p");
        Assert.Equal(["t"], cache.Get("p", "main", "s1")!.Objects.Select(o => o.Name));
    }

    [Fact]
    public void A_shared_snapshot_loaded_before_a_refresh_is_not_cached_over_it()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        cache.AfterLoad = key =>
        {
            cache.AfterLoad = null;
            Apply(shared, "main");
            cache.Invalidate("p", "main");
        };
        Assert.Empty(cache.Get("p", "main")!.Objects);
        Assert.Equal(["t"], cache.Get("p", "main")!.Objects.Select(o => o.Name));
    }

    [Fact]
    public void A_profile_invalidated_during_a_load_is_not_cached_over_either()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        cache.AfterLoad = key =>
        {
            cache.AfterLoad = null;
            Apply(shared, "main");
            cache.InvalidateProfile("p");
        };
        Assert.Empty(cache.Get("p", "main")!.Objects);
        Assert.Equal(["t"], cache.Get("p", "main")!.Objects.Select(o => o.Name));
    }

    [Fact]
    public void Reads_with_no_refresh_in_between_are_served_from_the_cache()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        var loads = 0;
        cache.AfterLoad = _ => loads++;
        var first = cache.Get("p", "main");
        Assert.Same(first, cache.Get("p", "main"));
        Assert.Equal(1, loads);
    }

    /// <summary>Completion Phase 2 slice 7: keystrokes while a large schema loads each started a load of their own.</summary>
    [Fact]
    public async Task Readers_that_ask_during_a_load_share_it()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        Apply(shared, "main");
        var loads = 0;
        using var started = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        cache.AfterLoad = _ => { Interlocked.Increment(ref loads); started.Set(); go.Wait(TimeSpan.FromSeconds(30)); };
        var readers = Enumerable.Range(0, 6).Select(_ => Task.Factory.StartNew(() => cache.Get("p", "main"), TaskCreationOptions.LongRunning)).ToList();
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        await Task.Delay(50);
        go.Set();
        var got = await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, loads);
        Assert.All(got, s => Assert.Same(got[0], s));
    }

    [Fact]
    public void A_load_that_fails_is_asked_again()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        Apply(shared, "main");
        cache.AfterLoad = _ => { cache.AfterLoad = null; throw new InvalidOperationException("disk"); };
        Assert.Throws<InvalidOperationException>(() => cache.Get("p", "main"));
        Assert.Single(cache.Get("p", "main")!.Objects);
    }

    /// <summary>The snapshot held takes an incremental refresh's objects: after each it is the one a new load gives.</summary>
    [Fact]
    public void A_snapshot_patched_by_refreshes_is_the_one_the_store_holds()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        var random = new Random(11);
        var ids = Enumerable.Range(1, 60).Select(i => (long)i).ToHashSet();
        ObjectStamp Stamp(long id) => new(id, random.Next(3) switch { 0 => "a", 1 => "main", _ => "Z" }, $"t{random.Next(50)}_{id}", ObjectKind.Table, random.Next(), null);
        MetadataBundle Details(IEnumerable<long> of)
        {
            var list = of.ToList();
            return new MetadataBundle(
                list.SelectMany(id => Enumerable.Range(1, 1 + random.Next(4)).Select(c => new ColumnRow(id, c, $"c{c}", random.Next(2) == 0 ? "int" : "text", null, null, null, true, false, false, null))).ToList(), [],
                list.Select(id => new IndexRow(id, $"pk{id}", true, true, ["c1"])).ToList(),
                list.Where(id => id % 3 == 0).Select(id => new FkRow($"fk{id}", id, 1 + random.Next(60), [new FkColumnPair { Parent = "c1", Referenced = "c1" }])).ToList());
        }
        static string Text(SchemaSnapshot s) =>
            System.Text.Json.JsonSerializer.Serialize(s with { Status = SnapshotStatus.Fresh, RefreshedAt = null, Fks = [.. s.Fks.OrderBy(f => f.Name, StringComparer.Ordinal)] }, Json.CreateRpc());
        shared.ApplyRefresh("p", "main", true, ids.Select(Stamp).ToList(), [], Details(ids), "1");
        var before = cache.Get("p", "main")!;
        for (var step = 0; step < 60; step++)
        {
            var removed = ids.Where(_ => random.Next(30) == 0).ToList();
            ids.ExceptWith(removed);
            var changed = ids.Where(_ => random.Next(15) == 0).Concat(Enumerable.Range(0, random.Next(3)).Select(_ => 1_000L + random.Next(500))).Distinct().ToList();
            ids.UnionWith(changed);
            shared.ApplyRefresh("p", "main", false, changed.Select(Stamp).ToList(), removed, Details(changed), "1", searchPath: random.Next(5) == 0 ? ["main", "a"] : null);
            cache.Refreshed("p", "main", changed, removed);
            var now = cache.Get("p", "main")!;
            Assert.Equal(Text(shared.Load("p", "main")), Text(now));
            if (changed.Count + removed.Count > 0) Assert.NotSame(before, now);
            before = now;
        }
    }

    [Fact]
    public void A_refresh_that_found_nothing_new_keeps_the_snapshot_and_what_is_indexed_for_it()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        var cache = new SchemaCache(shared);
        Apply(shared, "main");
        var first = cache.Get("p", "main");
        shared.ApplyRefresh("p", "main", false, [], [], new MetadataBundle([], [], [], []), "1");
        cache.Refreshed("p", "main", [], []);
        Assert.Same(first, cache.Get("p", "main"));
        // Its login's search path changed, and no object did: a new one.
        shared.ApplyRefresh("p", "main", false, [], [], new MetadataBundle([], [], [], []), "1", searchPath: ["hr"]);
        cache.Refreshed("p", "main", [], []);
        Assert.Equal(["hr"], cache.Get("p", "main")!.SearchPath);
        // More changes than are patched in: read again whole.
        var many = Enumerable.Range(10, SchemaCache.MaxPatched + 1).Select(i => new ObjectStamp(i, "main", $"t{i}", ObjectKind.Table, 1, null)).ToList();
        shared.ApplyRefresh("p", "main", false, many, [], new MetadataBundle([], [], [], []), "1");
        cache.Refreshed("p", "main", many.Select(o => o.Id).ToList(), []);
        Assert.Equal(many.Count + 1, cache.Get("p", "main")!.Objects.Length);
    }

    /// <summary>§14 #9d: 100,000 objects repeat their columns and names, and every row read gave records and strings of its own.</summary>
    [Fact]
    public void Equal_columns_and_names_of_a_snapshot_are_kept_once()
    {
        var shared = new MetadataStore(LocalStore.InMemory());
        ColumnRow C(long id, int n, string name) => new(id, n, name, "varchar(50)", null, null, null, true, false, false, null);
        shared.ApplyRefresh("p", "main", true, [T, T with { Id = 2, Name = "u" }], [],
            new MetadataBundle([C(1, 1, "note"), C(1, 2, "status"), C(2, 1, "note"), C(2, 2, "other")], [], [new IndexRow(1, "ix", false, false, ["status"])], []), "1");
        var objects = shared.Load("p", "main").Objects;
        Assert.Same(objects[0].Columns![0], objects[1].Columns![0]);
        Assert.Same(objects[0].Columns![1].Name, objects[0].Indexes![0].Columns[0]);
        Assert.Same(objects[0].Columns![1].Type, objects[1].Columns![1].Type);
        Assert.Same(objects[0].Schema, objects[1].Schema);
    }
}
