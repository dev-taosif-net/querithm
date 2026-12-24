using System.Collections.Concurrent;
using System.Text;
using Querithm.Contract;
using Querithm.Core.Execution;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D8, D4 and D5 of the plan: a keyspace belongs to a connection, and Cassandra has no way to leave one. A USE in one tab
/// never moves another, and a tab without a keyspace never gets a connection that is in one: an unqualified TRUNCATE would
/// then empty another tab's table. The fake node keeps each connection's keyspace, as a real one does; the same on real nodes
/// is in Integration/CassandraIntegrationTests.
/// </summary>
public sealed class CassandraKeyspaceTests
{
    /// <summary>A node on which "WHERE AM I" answers with its connection's keyspace, and STALL never answers.</summary>
    sealed class Node : IAsyncDisposable
    {
        readonly ConcurrentDictionary<Peer, string> _in = new();
        public ConcurrentQueue<(string Text, string Keyspace)> Ran { get; } = new();
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FakeCassandraServer Server { get; } = new();

        public Node() => Server.Respond = async (q, peer) =>
        {
            var text = q.Text.Trim();
            if (q.Opcode != Query || text.Contains("system.", StringComparison.Ordinal)) return false;
            if (text.StartsWith("USE ", StringComparison.Ordinal))
            {
                var name = text[4..].Trim('"');
                _in[peer] = name;
                await peer.SendAsync(Result, new Body().Int(3).String(name));
                return true;
            }
            var keyspace = _in.GetValueOrDefault(peer, "");
            Ran.Enqueue((text, keyspace));
            if (text.Contains("stall", StringComparison.Ordinal)) { Stalled.TrySetResult(); await peer.StallAsync(); return true; }
            await peer.RowsAsync([("keyspace", "000d")], [[Encoding.UTF8.GetBytes(keyspace)]]);
            return true;
        };

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    const string Where = "SELECT keyspace FROM t";

    static async Task<string?> At(TestCassandra.Host h, string sid) => Assert.Single((await h.OkAsync(sid, Where)).First());

    [Fact]
    public async Task USE_in_one_tab_never_moves_another()
    {
        await using var node = new Node();
        await using var h = new TestCassandra.Host();
        var profile = await h.Rpc.ProfileSave(TestCassandra.Fake(node.Server, "shop"));
        string a = await h.OpenAsync(profile, FakeCassandraServer.Password), b = await h.OpenAsync(profile, FakeCassandraServer.Password);
        Assert.Equal(("shop", "shop"), (await At(h, a), await At(h, b)));
        await h.OkAsync(a, "USE audit");
        Assert.Equal("audit", (await h.Rpc.SessionStateGet(new SessionRef { SessionId = a })).Database);
        // In either order, and again and again: they share the profile's pool.
        for (var i = 0; i < 3; i++) Assert.Equal(("shop", "audit"), (await At(h, b), await At(h, a)));
        Assert.Equal("shop", (await h.Rpc.SessionStateGet(new SessionRef { SessionId = b })).Database);
        // The toolbar's picker.
        await h.Rpc.SessionChangeDatabase(new ChangeDatabaseParams { SessionId = b, Database = "Mixed" });
        Assert.Equal(("audit", "Mixed"), (await At(h, a), await At(h, b)));
    }

    [Fact]
    public async Task A_tab_without_a_keyspace_never_inherits_one()
    {
        await using var node = new Node();
        await using var h = new TestCassandra.Host();
        var profile = await h.Rpc.ProfileSave(TestCassandra.Fake(node.Server));
        string a = await h.OpenAsync(profile, FakeCassandraServer.Password), b = await h.OpenAsync(profile, FakeCassandraServer.Password);
        await h.OkAsync(a, "USE shop");
        Assert.Equal("shop", await At(h, a));
        // The one idle connection is in shop.
        Assert.Equal("", await At(h, b));
        await h.OkAsync(b, "TRUNCATE t");
        Assert.Equal(("TRUNCATE t", ""), node.Ran.Last());
        Assert.True(string.IsNullOrEmpty((await h.Rpc.SessionStateGet(new SessionRef { SessionId = b })).Database));
        Assert.Equal(("shop", ""), (await At(h, a), await At(h, b)));
    }

    /// <summary>With every connection of the pool in a keyspace, a tab without one waits for none of them: one is replaced.</summary>
    [Fact]
    public async Task A_full_pool_gives_a_tab_without_a_keyspace_a_new_connection()
    {
        await using var node = new Node();
        await using var h = new TestCassandra.Host();
        h.Services.Sessions.MaxPerProfile = 1;
        var profile = await h.Rpc.ProfileSave(TestCassandra.Fake(node.Server));
        string a = await h.OpenAsync(profile, FakeCassandraServer.Password), b = await h.OpenAsync(profile, FakeCassandraServer.Password);
        await h.OkAsync(a, "USE shop");
        Assert.Equal("", await At(h, b));
        Assert.Equal("shop", await At(h, a));
        Assert.Equal("", await At(h, b));
    }

    /// <summary>D5: the Cancel closes the connection, and the tab stays where the server last confirmed that it was.</summary>
    [Fact]
    public async Task A_USE_before_a_cancelled_read_still_counts()
    {
        await using var node = new Node();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(TestCassandra.Fake(node.Server, "shop"), FakeCassandraServer.Password);
        var id = await h.StartAsync(sid, "USE audit;\nSELECT stall FROM t");
        await node.Stalled.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        Assert.Equal(ExecState.Cancelled, (await h.WaitAsync(id)).Done.State);
        Assert.Equal("audit", await At(h, sid));
        Assert.Equal("audit", (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Database);
    }
}
