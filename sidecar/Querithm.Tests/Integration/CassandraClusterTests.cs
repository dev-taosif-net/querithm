using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Core.Execution;
using Querithm.Providers.Cassandra;

namespace Querithm.Tests.Integration;

[CollectionDefinition("cassandra-cluster", DisableParallelization = true)]
public sealed class CassandraClusterCollection;

/// <summary>
/// Phase D8, what one node cannot show (QUERITHM_IT=1 and QUERITHM_IT_CASSANDRA_CLUSTER=1, compose profile <c>cassandra-cluster</c>;
/// the commands are in compose.yml): replicas that are down, a node that dies under a run, nodes that disagree about the schema.
/// Querithm talks to <c>cassandra-n1</c> only. Everything these tests want to know of a node is asked inside its container, so any
/// other client the second or third node ever had was Querithm's doing (<see cref="NobodyElseWasAskedAsync"/>). That check says
/// something on Linux only: Docker Desktop does not route the nodes' own addresses, so a connection to one would never arrive.
/// The tests stop, kill and pause the containers; each begins by bringing all three back.
/// </summary>
[Collection("cassandra-cluster")]
public sealed class CassandraClusterTests
{
    const string Switch = "QUERITHM_IT_CASSANDRA_CLUSTER";
    /// <summary>Keyspaces with three replicas and with one.</summary>
    const string Three = "qcluster", One = "qcluster_one";

    // ---------------------------------------------------------------- the nodes, from inside

    static async Task<(int Code, string Out)> TryDockerAsync(params string[] args)
    {
        using var limit = new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(120)));
        using var p = Process.Start(new ProcessStartInfo("docker", args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            var (o, e) = (p.StandardOutput.ReadToEndAsync(limit.Token), p.StandardError.ReadToEndAsync(limit.Token));
            await p.WaitForExitAsync(limit.Token);
            return (p.ExitCode, await o + await e);
        }
        catch (OperationCanceledException)
        {
            p.Kill(true);
            throw new TimeoutException($"docker {string.Join(' ', args)}");
        }
    }

    static async Task<string> DockerAsync(params string[] args)
    {
        var (code, said) = await TryDockerAsync(args);
        return code == 0 ? said : throw new InvalidOperationException($"docker {string.Join(' ', args)}: {said}");
    }

    static string Container(int node) => $"querithm-fixture-cassandra-n{node}-1";

    /// <summary>What a node itself answers, through the cqlsh in its container.</summary>
    static Task<(int Code, string Out)> AskAsync(int node, string cql) =>
        TryDockerAsync("exec", Container(node), "cqlsh", "--cqlshrc=/tmp/querithm/cqlshrc", "--credentials=/tmp/querithm/admin.credentials", "-e", cql);

    static async Task<string> TellAsync(int node, string cql)
    {
        var (code, said) = await AskAsync(node, cql);
        return code == 0 ? said : throw new InvalidOperationException($"node {node}, {cql}: {said}");
    }

    static async Task UntilAsync(string what, TimeSpan limit, Func<Task<(bool Ok, string Now)>> done)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var (ok, now) = await done();
            if (ok) return;
            if (clock.Elapsed > TestTime.Of(limit)) throw new TimeoutException($"{what}, after {clock.Elapsed.TotalSeconds:0} s: {now}");
            await Task.Delay(500);
        }
    }

    const string ReadsEveryReplica = "CONSISTENCY ALL; SELECT role FROM system_auth.roles WHERE role = 'querithm'";

    /// <summary>The three nodes run, each sees the others, and they agree on the schema. The keyspaces exist from then on.</summary>
    static async Task AllUpAsync()
    {
        foreach (var node in new[] { 1, 2, 3 })
            switch ((await DockerAsync("inspect", "-f", "{{.State.Status}}", Container(node))).Trim())
            {
                case "running": break;
                case "paused": await DockerAsync("unpause", Container(node)); break;
                default: await DockerAsync("start", Container(node)); break;
            }
        foreach (var node in new[] { 1, 2, 3 })
            await UntilAsync($"node {node} sees all three", TimeSpan.FromMinutes(4), async () =>
            {
                var (code, said) = await AskAsync(node, ReadsEveryReplica);
                return (code == 0, said);
            });
        await UntilAsync("one schema", TimeSpan.FromMinutes(2), async () =>
        {
            var said = await TellAsync(1, "SELECT schema_version FROM system.local; SELECT schema_version FROM system.peers");
            var versions = said.Split('\n').Select(l => l.Trim()).Where(l => Guid.TryParse(l, out _)).ToList();
            return (versions.Count == 3 && versions.Distinct().Count() == 1, said);
        });
        await TellAsync(1, $"CREATE KEYSPACE IF NOT EXISTS {Three} WITH replication = {{'class': 'NetworkTopologyStrategy', 'datacenter1': 3}}; "
            + $"CREATE KEYSPACE IF NOT EXISTS {One} WITH replication = {{'class': 'NetworkTopologyStrategy', 'datacenter1': 1}}");
    }

    /// <summary>Until the first node knows that only <paramref name="alive"/> are left: before, it waits for the missing one instead of refusing.</summary>
    static Task UntilAliveAsync(int alive) => UntilAsync($"node 1 counts {alive} alive", TimeSpan.FromMinutes(1), async () =>
    {
        var (_, said) = await AskAsync(1, ReadsEveryReplica);
        return (said.Replace("\\", "").Contains($"'alive_replicas': {alive}}}", StringComparison.Ordinal), said); // cqlsh prints the quotes with a backslash
    });

    /// <summary>
    /// Querithm's connections as a node lists them now, and the clients from outside its container that it ever had since it
    /// started: it remembers those that have left.
    /// </summary>
    static async Task<(string[] Now, string[] Ever)> ClientsAsync(int node)
    {
        var now = (await TellAsync(node, "SELECT JSON address, port, driver_name FROM system_views.clients")).Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith('{')).Select(l => JsonDocument.Parse(l).RootElement)
            .Where(r => r.GetProperty("driver_name").GetString() == "Querithm").Select(r => $"{r.GetProperty("address").GetString()}:{r.GetProperty("port").GetInt32()}");
        // "4/v4             /172.19.0.1 Dec 24, 2026 04:30:17"; once the list above was read, a name can stand before the slash.
        var ever = (await DockerAsync("exec", Container(node), "nodetool", "clientstats", "--by-protocol")).Split('\n')
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(l => l.Length > 1 && l[0].Contains("/v", StringComparison.Ordinal) && IPAddress.TryParse(l[1][(l[1].LastIndexOf('/') + 1)..], out var ip) && !IPAddress.IsLoopback(ip)).Select(l => l[1]);
        return ([.. now], [.. ever]);
    }

    /// <summary>D2: no node but the one of the profile was dialled, not even after that one died.</summary>
    static async Task NobodyElseWasAskedAsync(params int[] nodes)
    {
        foreach (var node in nodes)
        {
            var (now, ever) = await ClientsAsync(node);
            Assert.True(now.Length == 0 && ever.Length == 0, $"node {node} had a client: {string.Join(", ", now.Concat(ever))}");
        }
    }

    // ---------------------------------------------------------------- Querithm

    static Profile FirstNode(string level, string keyspace = Three) => new()
    {
        Id = "", Name = "cas-cluster " + level, Engine = Engine.Cassandra, Host = TestCassandra.Address, Port = 19044, Auth = AuthKind.Password, Username = TestCassandra.Admin,
        DatabaseDefault = keyspace, TlsMode = TlsMode.Disable, TimeoutS = 30, Options = new() { [CassandraConnections.ConsistencyOption] = level },
    };

    /// <summary>A run that the server or the connection failed: its error, and what was said beside it.</summary>
    static async Task<(string? Error, string[] Warnings)> FailsAsync(TestCassandra.Host h, string sid, string cql)
    {
        var ran = await h.RunAsync(sid, cql);
        Assert.True(ran.Done.State == ExecState.Failed, ran.Why);
        return (ran.Done.Error?.Message, ran.Warnings);
    }

    // ---------------------------------------------------------------- replicas that are down

    [IntegrationFact(Switch)]
    public async Task With_one_node_down_QUORUM_works_and_ALL_is_refused_and_with_two_down_QUORUM_is_too()
    {
        await AllUpAsync();
        await using var h = new TestCassandra.Host();
        var quorum = await h.OpenAsync(FirstNode("QUORUM"));
        var all = await h.OpenAsync(FirstNode("ALL"));
        await h.OkAsync(all, "CREATE TABLE IF NOT EXISTS down (k int PRIMARY KEY, v text); TRUNCATE down; INSERT INTO down (k, v) VALUES (1, 'all')");
        await h.OkAsync(quorum, "SELECT v FROM down WHERE k = 1");
        var before = await ClientsAsync(1);
        Assert.True(before.Now.Length > 0 && before.Ever.Length > 0, "the lists this suite trusts do not name Querithm");

        await DockerAsync("stop", Container(3));
        await UntilAliveAsync(2);
        Assert.Empty((await h.OkAsync(quorum, "INSERT INTO down (k, v) VALUES (2, 'quorum')")).Warnings);
        Assert.Equal(["quorum"], (await h.OkAsync(quorum, "SELECT v FROM down WHERE k = 2")).First());
        const string refusedAll = "The server refused the statement: consistency ALL needs 3 replicas, and 2 are alive. Querithm did not try again.";
        var write = await FailsAsync(h, all, "INSERT INTO down (k, v) VALUES (3, 'never')");
        Assert.Equal($"{refusedAll} {CassandraErrors.PartlyWritten}", write.Error);
        Assert.Empty(write.Warnings);
        Assert.Equal(refusedAll, (await FailsAsync(h, all, "SELECT v FROM down WHERE k = 1")).Error);
        Assert.Empty((await h.OkAsync(quorum, "SELECT v FROM down WHERE k = 3")).First()); // one partition: nothing of it

        await DockerAsync("stop", Container(2));
        await UntilAliveAsync(1);
        const string refusedQuorum = "The server refused the statement: consistency QUORUM needs 2 replicas, and 1 is alive. Querithm did not try again.";
        Assert.Equal($"{refusedQuorum} {CassandraErrors.PartlyWritten}", (await FailsAsync(h, quorum, "INSERT INTO down (k, v) VALUES (4, 'never')")).Error);
        Assert.Equal(refusedQuorum, (await FailsAsync(h, quorum, "SELECT v FROM down WHERE k = 1")).Error);
        // A refusal is an answer: the same connections all along.
        Assert.Subset((await ClientsAsync(1)).Now.ToHashSet(), before.Now.ToHashSet());
        // The last node still signs users in and serves what it has.
        Assert.Equal(["all"], (await h.OkAsync(await h.OpenAsync(FirstNode("LOCAL_ONE")), "SELECT v FROM down WHERE k = 1")).First());
    }

    /// <summary>
    /// The server takes the partitions of an unlogged batch one by one and looks at the replicas of each only when its turn comes. So
    /// with one replica each, a refusal can come after some were written, and the message has to say so.
    /// </summary>
    [IntegrationFact(Switch)]
    public async Task A_refused_batch_over_several_partitions_can_be_partly_written()
    {
        await AllUpAsync();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(FirstNode("LOCAL_ONE", One));
        await h.OkAsync(sid, "CREATE TABLE IF NOT EXISTS parts (k int PRIMARY KEY, v int); TRUNCATE parts");
        await DockerAsync("stop", Container(3));
        await UntilAliveAsync(2);

        List<int> alive = [], dead = [];
        for (var k = 0; k < 60; k++) ((await h.RunAsync(sid, $"SELECT v FROM parts WHERE k = {k}")).Done.State == ExecState.Done ? alive : dead).Add(k);
        Assert.True(alive.Count >= 5 && dead.Count >= 1, $"alive {string.Join(' ', alive)}, dead {string.Join(' ', dead)}");

        var written = new List<int>();
        for (var run = 1; run <= 12; run++)
        {
            // Which partition comes first is the server's own order, so several sets are tried.
            var kept = alive.Skip(run * 5 % (alive.Count - 4)).Take(5).ToList();
            var refused = await FailsAsync(h, sid,
                $"BEGIN UNLOGGED BATCH {string.Concat(kept.Append(dead[run % dead.Count]).Select(k => $"INSERT INTO parts (k, v) VALUES ({k}, {run}); "))}APPLY BATCH");
            Assert.Equal($"The server refused the statement: consistency LOCAL_ONE needs 1 replica, and 0 are alive. Querithm did not try again. {CassandraErrors.PartlyWritten}", refused.Error);
            await Task.Delay(300); // what is on its way arrives
            var count = 0;
            foreach (var k in kept)
                if ((await h.OkAsync(sid, $"SELECT v FROM parts WHERE k = {k}")).First() is [{ } v] && v == $"{run}") count++;
            written.Add(count);
        }
        Assert.True(written.Any(n => n > 0), $"of 5 partitions with a living replica were written: {string.Join(' ', written)}");
        await NobodyElseWasAskedAsync(2);
    }

    // ---------------------------------------------------------------- the node dies

    [IntegrationFact(Switch)]
    public async Task A_node_that_dies_between_two_pages_leaves_the_rows_so_far_and_no_other_node_is_asked()
    {
        await AllUpAsync();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(FirstNode("LOCAL_ONE"));
        // Written with ALL: a node that is killed loses the last writes it confirmed (its log reaches the disk a moment
        // later; each of eight kills of a 5.0 node lost one or two), so what must be left afterwards has to be on the other two as well.
        var all = await h.OpenAsync(FirstNode("ALL"));
        await h.OkAsync(all, "CREATE TABLE IF NOT EXISTS pages (p int, n int, body text, PRIMARY KEY (p, n))");
        // 15 MB in 1,500 rows: a page has at most 4 MiB, and so has what is sent to the window at once.
        var body = new string('x', 10_000);
        for (var from = 0; from < 1500; from += 100)
            await h.OkAsync(all, string.Join('\n', Enumerable.Range(from, 100).Select(n => $"INSERT INTO pages (p, n, body) VALUES (1, {n}, '{body}');")));

        var killed = 0;
        h.Frames.OnFrame = (kind, _) =>
        {
            if (kind == 0x02 && Interlocked.Exchange(ref killed, 1) == 0) DockerAsync("kill", Container(1)).GetAwaiter().GetResult();
        };
        var ran = await h.RunAsync(sid, "SELECT n, body FROM pages WHERE p = 1");
        h.Frames.OnFrame = null;
        Assert.Equal((ExecState.Failed, "The connection to the server was lost while the rows were being read. The rows shown are the ones that came before; the rest was not read." + CassandraFailureTests.OneNode),
            (ran.Done.State, ran.Done.Error?.Message));
        Assert.Empty(ran.Warnings);
        var rows = ran.First();
        Assert.InRange(rows.Length, 100, 1400);
        Assert.Equal(Enumerable.Range(0, rows.Length).Select(n => $"{n}"), rows);

        // The next run finds this node away. The other two have all the data, and are left alone.
        Assert.Equal(ExecState.Failed, (await h.RunAsync(sid, "SELECT n FROM pages WHERE p = 1 AND n = 0")).Done.State);
        await NobodyElseWasAskedAsync(2, 3);
        await AllUpAsync();
        await h.OkAsync(sid, "SELECT n FROM pages WHERE p = 1 AND n = 0"); // the same tab works again; what it finds is this one node's
        Assert.Equal(["1499"], (await h.OkAsync(await h.OpenAsync(FirstNode("ALL")), "SELECT n FROM pages WHERE p = 1 AND n = 1499")).First());
    }

    /// <summary>
    /// Tabs of their own, each with one connection that has answered already, and each about to count its own row up once. A
    /// counter shows a write that was sent twice; an INSERT would hide it. There are several, because the server picks the replica
    /// that applies a counter first by chance: the first node, or one that is about to be silent.
    /// </summary>
    static async Task<List<(string Sid, string Cql)>> CountersAsync(TestCassandra.Host h, string table, int count)
    {
        var tabs = new List<(string, string)>();
        for (var k = 0; k < count; k++)
        {
            var sid = await h.OpenAsync(FirstNode("ALL"));
            await h.OkAsync(sid, $"SELECT c FROM {table} WHERE k = {k}");
            tabs.Add((sid, $"UPDATE {table} SET c = c + 1 WHERE k = {k}"));
        }
        return tabs;
    }

    /// <summary>
    /// Each of the counters of <see cref="CountersAsync"/> moved once or, its outcome being open, not at all; at least one did.
    /// Those the server <paramref name="confirmed"/> moved.
    /// </summary>
    static async Task NoneCountedTwiceAsync(TestCassandra.Host h, string sid, string table, int count, params int[] confirmed)
    {
        var values = new List<string>();
        for (var k = 0; k < count; k++) values.Add((await h.OkAsync(sid, $"SELECT c FROM {table} WHERE k = {k}")).First() is [{ } v] ? v : "0");
        Assert.True(values.All(v => v is "0" or "1") && values.Contains("1") && confirmed.All(k => values[k] == "1"),
            $"the counters: {string.Join(' ', values)}; confirmed: {string.Join(' ', confirmed)}");
    }

    [IntegrationFact(Switch)]
    public async Task A_node_that_dies_during_a_write_leaves_it_open_and_it_is_never_sent_again()
    {
        await AllUpAsync();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(FirstNode("ALL"));
        await h.OkAsync(sid, "DROP TABLE IF EXISTS hits; CREATE TABLE hits (k int PRIMARY KEY, c counter)");
        const int count = 6;
        var tabs = await CountersAsync(h, "hits", count);
        // The first node waits up to 5 s for the paused one: long enough to die in between.
        await DockerAsync("pause", Container(2));
        var ids = new List<string>();
        foreach (var (tab, cql) in tabs) ids.Add(await h.StartAsync(tab, cql));
        await Task.Delay(500);
        await DockerAsync("kill", Container(1));
        foreach (var id in ids)
        {
            var ran = await h.WaitAsync(id);
            Assert.True((ran.Done.State, ran.Done.Error?.Message) == (ExecState.Failed, "The connection to the server was lost before it answered." + CassandraFailureTests.OneNode), ran.Why);
            Assert.Equal([ExecutionService.WriteOutcomeUnknown], ran.Warnings);
        }
        await DockerAsync("unpause", Container(2));
        Assert.Equal(ExecState.Failed, (await h.RunAsync(sid, "SELECT c FROM hits WHERE k = 1")).Done.State);
        await NobodyElseWasAskedAsync(2, 3);
        await AllUpAsync();
        await NoneCountedTwiceAsync(h, sid, "hits", count);
        await NobodyElseWasAskedAsync(2, 3);
    }

    // ---------------------------------------------------------------- a node that does not answer

    [IntegrationFact(Switch)]
    public async Task A_write_that_waits_for_a_silent_node_says_how_many_confirmed_it_and_is_not_sent_again()
    {
        await AllUpAsync();
        await using var h = new TestCassandra.Host();
        var all = await h.OpenAsync(FirstNode("ALL"));
        await h.OkAsync(all, "DROP TABLE IF EXISTS silent; DROP TABLE IF EXISTS silent_hits; CREATE TABLE silent (k int PRIMARY KEY, v text); CREATE TABLE silent_hits (k int PRIMARY KEY, c counter)");
        const int count = 6;
        var tabs = await CountersAsync(h, "silent_hits", count);
        // For the first seconds the other nodes believe the paused one is there.
        await DockerAsync("pause", Container(3));
        var ids = new List<string>();
        foreach (var (tab, cql) in tabs) ids.Add(await h.StartAsync(tab, cql));
        const string timedOut = "The write timed out on the server: 2 of 3 replicas confirmed it (consistency ALL).";
        var plain = await FailsAsync(h, all, "INSERT INTO silent (k, v) VALUES (1, 'x')");
        Assert.Equal(timedOut, plain.Error);
        Assert.Equal([ExecutionService.WriteOutcomeUnknown], plain.Warnings);
        // A counter that another node applied first can come back as done although the silent one never answered: when that node's
        // own wait ends, 5.0.9 reports to ours without saying how it ended (cqlsh shows the same). Querithm tells what the server said.
        var confirmed = new List<int>();
        for (var k = 0; k < count; k++)
        {
            var ran = await h.WaitAsync(ids[k]);
            if (ran.Done.State == ExecState.Done)
            {
                Assert.Empty(ran.Warnings);
                confirmed.Add(k);
                continue;
            }
            Assert.True(ran.Done.State == ExecState.Failed && ran.Done.Error?.Message.StartsWith("The write timed out on the server", StringComparison.Ordinal) == true, ran.Why);
            Assert.Equal([ExecutionService.WriteOutcomeUnknown], ran.Warnings);
        }
        await AllUpAsync();
        // The write stands, as the warning allowed for.
        Assert.Equal(["x"], (await h.OkAsync(all, "SELECT v FROM silent WHERE k = 1")).First());
        await NoneCountedTwiceAsync(h, all, "silent_hits", count, [.. confirmed]);
        await NobodyElseWasAskedAsync(2, 3);
    }

    [IntegrationFact(Switch)]
    public async Task A_schema_change_a_silent_node_has_not_seen_is_done_with_a_warning()
    {
        await AllUpAsync();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(FirstNode("QUORUM"));
        Assert.Empty((await h.OkAsync(sid, "DROP TABLE IF EXISTS late")).Warnings);
        await DockerAsync("pause", Container(3));
        var clock = Stopwatch.StartNew();
        var ran = await h.OkAsync(sid, "CREATE TABLE late (k int PRIMARY KEY, v text)");
        Assert.Equal([CassandraErrors.NotAgreed], ran.Warnings);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(8), TestTime.Of(TimeSpan.FromSeconds(20)));
        // The connection stays, and the nodes that have the change work with it.
        Assert.Empty((await h.OkAsync(sid, "INSERT INTO late (k, v) VALUES (1, 'x')")).Warnings);
        await AllUpAsync();
        Assert.Contains("CREATE TABLE", await TellAsync(3, $"DESCRIBE TABLE {Three}.late"), StringComparison.Ordinal);
        Assert.Empty((await h.OkAsync(sid, "ALTER TABLE late ADD w int")).Warnings);
        await NobodyElseWasAskedAsync(2, 3);
    }
}
