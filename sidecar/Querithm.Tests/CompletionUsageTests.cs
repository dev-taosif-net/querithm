using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Store;
using Querithm.Tests.Security;

namespace Querithm.Tests;

/// <summary>Completion usage ranking (§9): accepted items per database in store.db, bounded, and gone with their profile.</summary>
public class CompletionUsageTests
{
    [Fact]
    public void Counts_uses_keeps_the_last_use_and_lists_most_recent_first()
    {
        var store = LocalStore.InMemory();
        var usage = new CompletionUsageStore(store);
        var t = 1000L;
        usage.Now = () => t;
        usage.Record("p", "db", ["orders", "customers"]);
        t = 2000;
        usage.Record("p", "db", ["orders"]);
        usage.Record("p", "other", ["x"]);
        var list = usage.List("p", "db");
        Assert.Equal(["orders", "customers"], list.Select(u => u.Item));
        Assert.Equal(2, list[0].Uses);
        Assert.Equal(2000, list[0].LastUsedAt);
        Assert.Equal(1, list[1].Uses);
        Assert.Equal(["x"], usage.List("p", "other").Select(u => u.Item));
    }

    /// <summary>
    /// Completion audit low item: the score was lifetime count x decay since the last use, so one new use of an item used
    /// 50 times a year ago gave it back 50 times the weight of an item first used today. Now each use decays the old
    /// score first and adds 1.
    /// </summary>
    [Fact]
    public void One_new_use_of_an_old_favourite_adds_one_not_its_lifetime_count()
    {
        var usage = new CompletionUsageStore(LocalStore.InMemory());
        var t = 0L;
        usage.Now = () => t;
        for (var i = 0; i < 50; i++) usage.Record("p", "db", ["old"]);
        Assert.Equal(50.0, usage.List("p", "db").Single().Score, 6);
        t = 365L * 24 * 3600 * 1000;
        usage.Record("p", "db", ["old", "new"]);
        usage.Record("p", "db", ["new"]);
        var list = usage.List("p", "db");
        var old = list.Single(u => u.Item == "old");
        var fresh = list.Single(u => u.Item == "new");
        Assert.Equal(51, old.Uses);
        // 50 halved 26 times is next to nothing: the old item weighs one use, the new one two.
        Assert.InRange(old.Score, 1.0, 1.001);
        Assert.Equal(2.0, fresh.Score, 6);
        // Two weeks later the scores have halved.
        Assert.Equal(1.0, CompletionUsageStore.Decayed(fresh.Score, fresh.LastUsedAt, t + CompletionUsageStore.HalfLifeMs), 6);
    }

    [Fact]
    public void Keeps_at_most_the_bound_dropping_the_least_recently_used()
    {
        var usage = new CompletionUsageStore(LocalStore.InMemory());
        var t = 0L;
        usage.Now = () => ++t;
        for (var i = 0; i < CompletionUsageStore.MaxPerDatabase + 5; i++) usage.Record("p", "db", [$"t{i}"]);
        var list = usage.List("p", "db");
        Assert.Equal(CompletionUsageStore.MaxPerDatabase, list.Length);
        Assert.DoesNotContain(list, u => u.Item == "t0");
    }

    [Fact]
    public async Task Deleting_the_profile_deletes_its_usage_and_the_rpc_refuses_bad_input()
    {
        await using var host = new TestHostWithFake();
        var profile = host.Services.Profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        await host.Rpc.LangUsageRecord(new UsageRecordParams { ProfileId = profile.Id, Database = "db", Items = ["orders"] });
        Assert.Single(await host.Rpc.LangUsageList(new UsageListParams { ProfileId = profile.Id, Database = "db" }));

        await Assert.ThrowsAsync<QuerithmException>(() => host.Rpc.LangUsageRecord(new UsageRecordParams { ProfileId = "nope", Database = "db", Items = ["x"] }));
        await Assert.ThrowsAsync<QuerithmException>(() => host.Rpc.LangUsageRecord(new UsageRecordParams { ProfileId = profile.Id, Database = "db", Items = [new string('x', 600)] }));
        await Assert.ThrowsAsync<QuerithmException>(() => host.Rpc.LangUsageRecord(new UsageRecordParams { ProfileId = profile.Id, Database = "db", Items = [.. Enumerable.Range(0, 65).Select(i => $"t{i}")] }));
        await Assert.ThrowsAsync<QuerithmException>(() => host.Rpc.LangUsageList(new UsageListParams { ProfileId = profile.Id, Database = "" }));

        host.Services.Profiles.Delete(profile.Id);
        Assert.Empty(host.Services.Usage.List(profile.Id, "db"));
    }
}
