using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Store;

namespace Querithm.Tests;

/// <summary>The joins the user declared (completion Phase 2 slice 3): kept in store.db per connection and database, validated in the sidecar.</summary>
public class UserJoinTests
{
    readonly LocalStore _db = LocalStore.InMemory();
    UserJoinStore Store => new(_db);

    internal static UserJoin Join(string profile = "p", string database = "db") => new()
    {
        Id = "", ProfileId = profile, Database = database, Schema = "shop", Table = "tickets", Columns = ["opened_by"], RefSchema = "shop", RefTable = "Employees", RefColumns = ["id"],
    };

    [Fact]
    public void Add_list_and_delete_per_connection_and_database()
    {
        var a = Store.Add(Join());
        Assert.Equal(26, a.Id.Length);
        Store.Add(Join(database: "other"));
        Store.Add(Join(profile: "q"));
        var listed = Assert.Single(Store.List("p", "db"));
        Assert.Equal((a.Id, "tickets", "Employees"), (listed.Id, listed.Table, listed.RefTable)); // names as stored, case kept
        Assert.Equal(["opened_by"], listed.Columns);
        Assert.Equal(["id"], listed.RefColumns);
        // The same join again is the one kept; another column is another join.
        Assert.Equal(a.Id, Store.Add(Join()).Id);
        Store.Add(Join() with { Columns = ["closed_by"] });
        Assert.Equal(2, Store.List("p", "db").Length);
        Store.Delete(a.Id);
        Assert.Equal("closed_by", Assert.Single(Store.List("p", "db")).Columns[0]);
        Assert.Equal("notFound", Assert.Throws<QuerithmException>(() => Store.Delete(a.Id)).Code);
    }

    [Fact]
    public void A_composite_join_keeps_its_pairs_in_order()
    {
        Store.Add(Join() with { Columns = ["b", "a"], RefColumns = ["y", "x"] });
        var j = Assert.Single(Store.List("p", "db"));
        Assert.Equal(["b=y", "a=x"], j.Columns.Zip(j.RefColumns, (c, r) => $"{c}={r}"));
    }

    public static TheoryData<string, Func<UserJoin, UserJoin>> Invalid => new()
    {
        { "no database", j => j with { Database = "" } },
        { "no table", j => j with { Table = "" } },
        { "a long name", j => j with { RefTable = new string('x', UserJoinLimits.Name + 1) } },
        { "a NUL", j => j with { Schema = "a\0b" } },
        { "no columns", j => j with { Columns = [], RefColumns = [] } },
        { "null columns", j => j with { Columns = null! } },
        { "a null name", j => j with { Columns = [null!] } },
        { "a column without its pair", j => j with { Columns = ["a", "b"] } },
        { "too many columns", j => j with { Columns = [.. Enumerable.Range(0, UserJoinLimits.Columns + 1).Select(i => $"c{i}")], RefColumns = [.. Enumerable.Range(0, UserJoinLimits.Columns + 1).Select(i => $"c{i}")] } },
        { "a column twice", j => j with { Columns = ["a", "a"], RefColumns = ["x", "y"] } },
        { "a column at itself", j => j with { RefTable = "tickets", RefColumns = ["opened_by"] } },
    };

    [Theory, MemberData(nameof(Invalid))]
    public void What_cannot_be_a_join_is_refused_and_not_kept(string what, Func<UserJoin, UserJoin> spoil)
    {
        var e = Assert.Throws<QuerithmException>(() => Store.Add(spoil(Join())));
        Assert.True(e.Code == "invalid", what);
        Assert.DoesNotContain("tickets", e.Message); // names are user data
        Assert.Empty(Store.List("p", "db"));
    }

    [Fact]
    public void A_database_holds_a_bounded_number()
    {
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            for (var i = 0; i < UserJoinLimits.PerDatabase; i++)
                c.Cmd("INSERT INTO user_join VALUES ($i, 'p', 'db', 's', 't', $i, 's', 'u', '[]', 0)", tx, ("$i", $"[\"c{i}\"]")).ExecuteNonQuery();
            tx.Commit();
        }
        Assert.Equal("joinLimit", Assert.Throws<QuerithmException>(() => Store.Add(Join())).Code);
        Store.Add(Join(database: "other"));
    }

    [Fact]
    public async Task Rpc_checks_the_connection_and_the_joins_go_with_it()
    {
        await using var h = new TestHost();
        var profile = await h.Rpc.ProfileSave(new Profile { Id = "", Name = "Joins", Engine = Engine.Pg, Host = "localhost", Auth = AuthKind.Password, Username = "u" });
        var scope = new UserJoinListParams { ProfileId = profile.Id, Database = "db" };
        var saved = await h.Rpc.JoinSave(new UserJoinSaveParams { Join = Join(profile.Id) });
        Assert.Equal(saved.Id, Assert.Single(await h.Rpc.JoinList(scope)).Id);
        foreach (var bad in (Action[])[
            () => _ = h.Rpc.JoinSave(new UserJoinSaveParams { Join = Join("nobody") }), () => _ = h.Rpc.JoinSave(new UserJoinSaveParams { Join = null! }), () => _ = h.Rpc.JoinSave(null!),
            () => _ = h.Rpc.JoinList(null!), () => _ = h.Rpc.JoinList(scope with { Database = new string('d', 600) }), () => _ = h.Rpc.JoinDelete(new UserJoinRef { Id = "" })])
            Assert.Equal("invalid", Assert.Throws<QuerithmException>(bad).Code);
        await h.Rpc.ProfileDelete(new ProfileRef { ProfileId = profile.Id });
        Assert.Throws<QuerithmException>(() => { _ = h.Rpc.JoinList(scope); });
        await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.JoinDelete(new UserJoinRef { Id = saved.Id })); // gone with the profile
    }
}
