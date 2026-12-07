using Querithm.Contract;
using Querithm.Core;
using Querithm.Host;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// The status bar's Cancel on Script as / Modify / Count rows (meta.cancel) on the in-process engines: the call ends as
/// cancelled, nothing stays registered, and the session's next call answers normally. The cancel is sent first (it may
/// overtake its call), since these engines answer catalog reads in milliseconds; a call stopped mid-way is
/// CancelRecoveryTests'.
/// </summary>
public class MetaCancelFileEngineTests
{
    static async Task AssertCancelledThenNormal(RpcServer rpc, Services services, string sid, ObjectRef table, ObjectRef view)
    {
        Task Script(string? id) => rpc.MetaScript(new ScriptParams { SessionId = sid, Object = table, Kind = ScriptKind.SelectTop, CancelId = id });
        Task Definition(string? id) => rpc.MetaDefinition(new DefinitionParams { SessionId = sid, Object = view, CancelId = id });
        Task Dependencies(string? id) => rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = view, CancelId = id });
        Task Counts(string? id) => rpc.MetaRowCounts(new RowCountsParams { SessionId = sid, ObjectIds = [1], CancelId = id });
        foreach (var (name, call) in new (string, Func<string?, Task>)[] { ("script", Script), ("definition", Definition), ("dependencies", Dependencies), ("rowCounts", Counts) })
        {
            var id = "cancel-" + name;
            Assert.False((await rpc.MetaCancel(new CallCancelParams { CancelId = id })).Cancelled);
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => call(id));
            Assert.True(ex.Code == "cancelled", $"{name}: {ex.Code} {ex.Message}");
            await call("again-" + name); // the session is not left busy or broken
            await call(null);
        }
        Assert.Equal(0, services.Calls.Running);
    }

    [Fact]
    public async Task Sqlite_metadata_calls_end_cancelled_and_the_session_answers_after()
    {
        await using var h = new SqliteHost();
        var path = h.NewDatabase(setup: "CREATE TABLE item (id INTEGER PRIMARY KEY, qty INTEGER); CREATE VIEW v_item AS SELECT id FROM item;");
        var (_, sid) = await h.OpenFileAsync(path);
        await AssertCancelledThenNormal(h.Rpc, h.Services, sid,
            new ObjectRef { Schema = "main", Name = "item", Kind = ObjectKind.Table }, new ObjectRef { Schema = "main", Name = "v_item", Kind = ObjectKind.View });
    }

    [Fact]
    public async Task DuckDb_metadata_calls_end_cancelled_and_the_session_answers_after()
    {
        await using var h = new DuckDbHost();
        var path = h.NewDatabase("cancel.duckdb", "CREATE TABLE item (id INTEGER PRIMARY KEY, qty INTEGER); CREATE VIEW v_item AS SELECT id FROM item;");
        var (_, sid) = await h.OpenFileAsync(path);
        await AssertCancelledThenNormal(h.Rpc, h.Services, sid,
            new ObjectRef { Schema = "main", Name = "item", Kind = ObjectKind.Table }, new ObjectRef { Schema = "main", Name = "v_item", Kind = ObjectKind.View });
    }
}
