using Querithm.Contract;
using Querithm.Core.Execution;
using Querithm.Providers.Cassandra;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8: Cassandra through the sidecar's own calls, on the fixture's two servers (QUERITHM_IT=1; see
/// <see cref="CassandraClientTests"/> for how to start them): sign-in and TLS, the run path, a keyspace per tab, and the catalog.
/// A test that writes does it in a keyspace of its own; no test counts <c>rows_1m</c> and waits for the answer.
/// </summary>
public sealed class CassandraIntegrationTests
{
    public static TheoryData<string> Servers => TestCassandra.Servers;

    static async Task<ProfileTestResult> TestAsync(TestCassandra.Host h, Profile profile, string? secret = null) =>
        await h.Rpc.ProfileTest(new ProfileTestParams { Profile = profile, Secret = secret ?? TestCassandra.Password(profile.Username!), ListDatabases = true });

    /// <summary>A new keyspace for one test, dropped after it.</summary>
    static async Task WithKeyspaceAsync(string version, Func<TestCassandra.Host, string, string, Task> test)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, null));
        var keyspace = "qcas_it_" + Guid.NewGuid().ToString("N")[..12];
        await h.OkAsync(sid, $"CREATE KEYSPACE {keyspace} WITH replication = {{'class': 'SimpleStrategy', 'replication_factor': 1}}");
        try
        {
            await h.OkAsync(sid, $"USE {keyspace}");
            await test(h, sid, keyspace);
        }
        finally { await h.RunAsync(sid, $"DROP KEYSPACE {keyspace}"); }
    }

    static string ProfileOf(TestCassandra.Host h, string sid) => h.Services.Sessions.All.Single(s => s.Id == sid).Profile.Id;

    static async Task<string?> KeyspaceOf(TestCassandra.Host h, string sid) => (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).Database;

    static async Task<SnapObject[]> SnapshotAsync(TestCassandra.Host h, string sid, string keyspace)
    {
        var profile = ProfileOf(h, sid);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profile, Database = keyspace, Full = true });
        await h.Services.Metadata.WaitAsync(profile, keyspace);
        var snapshot = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profile, Database = keyspace });
        Assert.Null(snapshot.Error);
        return snapshot.Objects;
    }

    static string[] Shown(QueryResultSetEvent set) => [.. set.Schema.Where(c => !c.Hidden).Select(c => c.Name)];

    // ---------------------------------------------------------------- connecting

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task A_connection_test_names_the_server_and_lists_its_keyspaces(string version)
    {
        await using var h = new TestCassandra.Host();
        var profile = await TestCassandra.ProfileAsync(version);
        var ok = await TestAsync(h, profile);
        Assert.True(ok.Ok, ok.Error);
        Assert.Contains(version, ok.ServerVersion);
        var keyspaces = ok.Databases!.ToDictionary(d => d.Name, d => d.IsSystem);
        Assert.Equal([false, false, true, true], new[] { "querithm", "QuerithmMixed", "system", "system_views" }.Select(k => keyspaces[k]));
        Assert.Empty(ok.Notes);

        var wrong = await TestAsync(h, profile, "not-the-password");
        Assert.False(wrong.Ok);
        Assert.StartsWith("Sign-in failed: check the user name and password.", wrong.Error);
        Assert.DoesNotContain("not-the-password", wrong.Error);
        var missing = await TestAsync(h, profile with { DatabaseDefault = "no_such_keyspace" });
        Assert.False(missing.Ok);
        Assert.Contains("no_such_keyspace", missing.Error);
    }

    [IntegrationFact]
    public async Task TLS_is_checked_unless_the_profile_says_otherwise()
    {
        await using var h = new TestCassandra.Host();
        var trusted = await TestCassandra.ProfileAsync("5.0");
        // The fixture's own authority is not one this computer trusts.
        var untrusted = await TestAsync(h, trusted with { CaPath = null });
        Assert.False(untrusted.Ok);
        Assert.Equal(TlsCertReason.UntrustedRoot, untrusted.UntrustedCertificate?.Reason);
        foreach (var mode in new[] { TlsMode.Default, TlsMode.VerifyFull, TlsMode.VerifyCa })
        {
            var checkedOnes = await TestAsync(h, trusted with { TlsMode = mode });
            Assert.True(checkedOnes.Ok, $"{mode}: {checkedOnes.Error}");
        }
        var required = await TestAsync(h, trusted with { TlsMode = TlsMode.Require, CaPath = null });
        Assert.True(required.Ok, required.Error);
        // Never the other way by itself: plain text to a TLS port, TLS to a plain one.
        var plain = await TestAsync(h, trusted with { TlsMode = TlsMode.Disable, CaPath = null });
        Assert.Contains(plain.Error, new[] { CassandraErrors.NeedsTls, CassandraErrors.MayNeedTls });
        var noTls = await TestAsync(h, (await TestCassandra.ProfileAsync("4.1")) with { TlsMode = TlsMode.VerifyFull });
        Assert.Equal((false, CassandraErrors.NoTls), (noTls.Ok, noTls.Error));
    }

    // ---------------------------------------------------------------- the run path

    /// <summary>One tab from start to end: no keyspace, USE, every type, a Cancel in the middle of a request, and the next run where it left off.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task A_tab_uses_a_keyspace_reads_every_type_is_cancelled_and_runs_again(string version)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, null));
        var none = await h.RunAsync(sid, "SELECT id FROM all_types");
        Assert.Equal(ExecState.Failed, none.Done.State);
        Assert.Contains("No keyspace", none.Done.Error!.Message, StringComparison.OrdinalIgnoreCase);
        await h.OkAsync(sid, "USE querithm");
        Assert.Equal("querithm", await KeyspaceOf(h, sid));

        var all = await h.OkAsync(sid, "SELECT * FROM all_types WHERE id IN (1, 2, 3, 4, 5, 6)");
        var schema = Assert.Single(all.Sets).Schema;
        var rows = new Dictionary<string, Dictionary<string, string?>>();
        foreach (var (_, batch) in all.Batches)
            for (var r = 0; r < batch.Length; r++)
                rows[TestCassandra.Cell(batch.Column("id"), r)!] = schema.ToDictionary(c => c.Name, c => TestCassandra.Cell(batch.Column(c.Name), r));
        Assert.Equal(["1", "2", "3", "4", "5", "6"], rows.Keys.Order(StringComparer.Ordinal));
        string? At(int id, string column) => rows[$"{id}"][column];
        Assert.Equal(["héllo 🦀 it's", "123456789012345678901234567890", "1.10", "true", "00ff10", "127.0.0.1", "2011-02-03T04:05:06.789Z", "2020-02-29"],
            new[] { "c_text", "c_varint", "c_decimal", "c_boolean", "c_blob", "c_inet", "c_timestamp", "c_date" }.Select(c => At(1, c)));
        Assert.Equal(["12:34:56.700000000", "[3, 1, 1]", "{'a', 'b', 'it''s'}", "{'a': 1, 'b': 2}", "(1, 'a')", "{street: 'Main', zip: 12, tags: {'a', 'b'}}"],
            new[] { "c_time", "c_list", "c_set", "c_map", "c_tuple", "c_udt" }.Select(c => At(1, c)));
        // Beyond what a .NET decimal holds: exact text.
        Assert.Equal("1.2345678901234567890123456789012345678901", At(3, "c_decimal"));
        Assert.Equal(["-9223372036854775808", "9223372036854775807"], new[] { At(2, "c_bigint"), At(3, "c_bigint") });
        Assert.All(schema.Where(c => !c.Hidden && c.Name is not ("id" or "about")), c => Assert.Null(At(6, c.Name)));
        Assert.Equal(["NaN", "1E+3"], new[] { At(4, "c_double"), At(4, "c_decimal") });
        // Zero bytes are neither null nor a zero: a column of numbers says how to see such a value, and never makes one up.
        var empty = await h.RunAsync(sid, "SELECT c_bigint FROM all_types WHERE id = 7");
        Assert.Equal(ExecState.Failed, empty.Done.State);
        Assert.Contains("bigintAsBlob(c_bigint)", empty.Done.Error!.Message);
        Assert.Equal([""], (await h.OkAsync(sid, "SELECT bigintAsBlob(c_bigint) FROM all_types WHERE id = 7")).First());
        Assert.Equal(["int", "list<int>", "map<text, int>", "decimal"], new[] { "id", "c_list", "c_map", "c_decimal" }.Select(c => schema.Single(s => s.Name == c).TypeName));

        // Seconds of work for the server in one request.
        var id = await h.StartAsync(sid, "SELECT COUNT(*) FROM querithm_bench.rows_1m");
        await Task.Delay(300);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var cancelled = await h.WaitAsync(id);
        Assert.True(cancelled.Done.State == ExecState.Cancelled, cancelled.Why);
        Assert.True(clock.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"{clock.Elapsed}");
        Assert.Equal([CassandraErrors.Stopped], cancelled.Warnings);
        // A new connection, in the same keyspace.
        Assert.Equal(["Ann"], (await h.OkAsync(sid, "SELECT name FROM customers WHERE id = 1")).First());
        Assert.Equal("querithm", await KeyspaceOf(h, sid));
    }

    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Scripts_conditions_batches_and_errors(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        // Several statements in one run, the server's own three kinds of comment between them.
        var script = await h.OkAsync(sid, """
            CREATE TABLE t (id int PRIMARY KEY, v text); // a comment; with a semicolon
            INSERT INTO t (id, v) VALUES (1, 'one; two'); -- another; one
            /* and; a third */ INSERT INTO t (id, v) VALUES (2, $$it's$$);
            SELECT v FROM t WHERE id IN (1, 2);
            SELECT v FROM t WHERE id = 2
            """);
        Assert.Equal(2, script.Sets.Count);
        Assert.Equal(["one; two", "it's"], script.First(script.Sets[0].ResultIndex));
        Assert.Equal(["it's"], script.First(script.Sets[1].ResultIndex));

        // A lightweight transaction says what became of it.
        var refused = await h.OkAsync(sid, "INSERT INTO t (id, v) VALUES (1, 'other') IF NOT EXISTS");
        Assert.Equal(["false"], refused.First());
        Assert.Equal(["[applied]", "id", "v"], Shown(Assert.Single(refused.Sets)));
        Assert.Contains(refused.Messages, m => m.Message == CassandraErrors.NotAppliedShowsRow);
        var applied = await h.OkAsync(sid, "UPDATE t SET v = 'changed' WHERE id = 1 IF v = 'one; two'");
        Assert.Equal(["true"], applied.First());
        Assert.DoesNotContain(applied.Messages, m => m.Message.Contains("Not applied", StringComparison.Ordinal));

        // One batch is one statement, its semicolons included; the server keeps all of it or nothing.
        await h.OkAsync(sid, "BEGIN BATCH INSERT INTO t (id, v) VALUES (3, 'b1'); UPDATE t SET v = 'b2' WHERE id = 4; DELETE FROM t WHERE id = 2; APPLY BATCH;");
        Assert.Equal(["1", "3", "4"], (await h.OkAsync(sid, "SELECT id FROM t")).First().Order(StringComparer.Ordinal));
        var badBatch = await h.RunAsync(sid, "BEGIN BATCH INSERT INTO t (id, v) VALUES (5, 'x'); INSERT INTO t (id, nope) VALUES (6, 'y'); APPLY BATCH");
        Assert.Equal(ExecState.Failed, badBatch.Done.State);
        Assert.Empty(badBatch.Warnings); // the server's refusal: nothing is in doubt
        Assert.Empty((await h.OkAsync(sid, "SELECT id FROM t WHERE id = 5")).First());

        // The server's line is in its statement; the editor's is in the whole script.
        var syntax = await h.RunAsync(sid, "SELECT id FROM t;\n\nSELECT id\nFORM t");
        Assert.Equal((ExecState.Failed, 2, 4), (syntax.Done.State, syntax.Done.Error!.Line, syntax.Done.Error.EditorLine));
        Assert.Contains("nope", (await h.RunAsync(sid, "SELECT nope FROM t")).Done.Error!.Message);

        // The row limit is on the client; the server's own LIMIT still counts.
        Assert.Equal(2, (await h.OkAsync(sid, "SELECT id FROM t", new ExecuteOptions { MaxRows = 2 })).First().Length);
        Assert.Single((await h.OkAsync(sid, "SELECT id FROM t LIMIT 1")).First());
    });

    /// <summary>The run dialog sends every value as text; the server says what type each marker has.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Values_for_bind_markers_get_the_type_the_server_names(string version) => WithKeyspaceAsync(version, async (h, sid, _) =>
    {
        await h.OkAsync(sid, "CREATE TABLE p (id uuid PRIMARY KEY, n varint, tags set<text>, props map<text, int>, at timestamp, note text)");
        static ExecuteOptions With(params (string Name, string? Value)[] values) =>
            new() { Parameters = [.. values.Select(v => new QueryParameter { Name = v.Name, Value = v.Value, IsNull = v.Value == null })] };
        const string id = "5f2e8400-e29b-41d4-a716-446655440000";
        await h.OkAsync(sid, "INSERT INTO p (id, n, tags, props, at, note) VALUES (:id, :n, :tags, :props, :at, :note)",
            With((":id", id), (":n", "170141183460469231731687303715884105728"), (":tags", "{'a', 'it''s'}"), (":props", "{'k': 7}"), (":at", "2026-12-23 10:00:00+0000"), (":note", null)));
        var back = await h.OkAsync(sid, "SELECT n, tags, props, at, note FROM p WHERE id = ?", With(("?1", id)));
        var batch = Assert.Single(back.Batches).Batch;
        Assert.Equal(["170141183460469231731687303715884105728", "{'a', 'it''s'}", "{'k': 7}", "2026-12-23T10:00:00.000Z", null],
            new[] { "n", "tags", "props", "at", "note" }.Select(c => TestCassandra.Cell(batch.Column(c), 0)));
        var wrong = await h.RunAsync(sid, "SELECT n FROM p WHERE id = ?", With(("?1", "not a uuid")));
        Assert.Equal(ExecState.Failed, wrong.Done.State);
        Assert.Contains("uuid", wrong.Done.Error!.Message);
    });

    /// <summary>
    /// The levels a profile may choose, on one node with one copy of the data: all that this node can answer do. ANY is for
    /// writes, and the server says so itself.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Every_consistency_level_of_the_profile_reaches_the_server(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TABLE c (id int PRIMARY KEY)");
        foreach (var level in CassandraConnections.ConsistencyNames)
        {
            var profile = await TestCassandra.ProfileAsync(version, keyspace);
            var tab = await h.OpenAsync(await h.Rpc.ProfileSave(profile with { Name = "cas-" + level, Options = new() { [CassandraConnections.ConsistencyOption] = level } }));
            var write = await h.RunAsync(tab, "INSERT INTO c (id) VALUES (1)");
            var read = await h.RunAsync(tab, "SELECT id FROM c WHERE id = 1");
            switch (level)
            {
                case "TWO" or "THREE": // one copy is all there is
                    Assert.Equal((level, ExecState.Failed, ExecState.Failed), (level, write.Done.State, read.Done.State));
                    Assert.Contains($"consistency {level} needs", write.Done.Error!.Message);
                    break;
                case "ANY":
                    Assert.True(write.Done.State == ExecState.Done, write.Why);
                    Assert.Equal(ExecState.Failed, read.Done.State);
                    Assert.Contains("ANY", read.Done.Error!.Message);
                    break;
                default:
                    Assert.True(write.Done.State == ExecState.Done, $"{level}: {write.Why}");
                    Assert.True(read.Done.State == ExecState.Done, $"{level}: {read.Why}");
                    break;
            }
        }
    });

    /// <summary>The same levels asked for by a run (Phase D8 S7): the run's own before the connection's, and only for that run.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_runs_own_level_comes_before_the_connections(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TABLE c (id int PRIMARY KEY)");
        foreach (var level in Querithm.Core.Sessions.ProfileRules.ConsistencyLevels)
        {
            var at = new ExecuteOptions { Consistency = level };
            var write = await h.RunAsync(sid, "INSERT INTO c (id) VALUES (1)", at);
            var read = await h.RunAsync(sid, "SELECT id FROM c WHERE id = 1", at);
            var (writes, reads) = level switch { "TWO" or "THREE" => (ExecState.Failed, ExecState.Failed), "ANY" => (ExecState.Done, ExecState.Failed), _ => (ExecState.Done, ExecState.Done) };
            Assert.True(write.Done.State == writes, $"{level}: {write.Why}");
            Assert.True(read.Done.State == reads, $"{level}: {read.Why}");
            if (level == "ANY") Assert.Contains("ANY", read.Done.Error!.Message);
        }
        // Nothing of it stays behind for the next run of the tab.
        Assert.Equal(["1"], (await h.OkAsync(sid, "SELECT id FROM c WHERE id = 1")).First());

        // A connection whose level one node cannot meet: the run's own does, and only that run.
        var profile = await TestCassandra.ProfileAsync(version, keyspace);
        var two = await h.OpenAsync(await h.Rpc.ProfileSave(profile with { Options = new() { [CassandraConnections.ConsistencyOption] = "TWO" } }));
        Assert.Equal(["1"], (await h.OkAsync(two, "SELECT id FROM c WHERE id = 1", new ExecuteOptions { Consistency = "ONE" })).First());
        Assert.Contains("consistency TWO needs", (await h.RunAsync(two, "SELECT id FROM c WHERE id = 1")).Done.Error!.Message);
    });

    /// <summary>
    /// Three copies asked for, one node: QUORUM needs two that are not there. The server says so before it writes anything, in
    /// numbers, and nothing of the statement is in doubt.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_level_the_nodes_cannot_meet_names_what_it_needs(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, $"ALTER KEYSPACE {keyspace} WITH replication = {{'class': 'SimpleStrategy', 'replication_factor': 3}}");
        await h.OkAsync(sid, "CREATE TABLE c (id int PRIMARY KEY, v int); INSERT INTO c (id, v) VALUES (1, 1)");
        foreach (var cql in new[] { "SELECT v FROM c WHERE id = 1", "INSERT INTO c (id, v) VALUES (2, 2)", "BEGIN BATCH INSERT INTO c (id, v) VALUES (2, 2); APPLY BATCH" })
        {
            var refused = await h.RunAsync(sid, cql, new ExecuteOptions { Consistency = "QUORUM" });
            Assert.True(refused.Done.State == ExecState.Failed, cql);
            Assert.Equal("The server refused the statement: consistency QUORUM needs 2 replicas, and 1 is alive. Querithm did not try again."
                + (cql.StartsWith("SELECT", StringComparison.Ordinal) ? "" : " " + CassandraErrors.PartlyWritten), refused.Done.Error!.Message);
            Assert.DoesNotContain(refused.Messages, m => m.Message == ExecutionService.WriteOutcomeUnknown);
        }
        // The condition of a lightweight transaction has a level of its own. The server reads the row for it at the ordinary
        // level that goes with the serial one, and names that: the run's ONE is not asked for, and the two serial levels differ.
        foreach (var (serial, read) in new[] { (null, "QUORUM"), ("SERIAL", "QUORUM"), ("LOCAL_SERIAL", "LOCAL_QUORUM") })
        {
            var refused = await h.RunAsync(sid, "UPDATE c SET v = 2 WHERE id = 1 IF v = 1", new ExecuteOptions { Consistency = "ONE", SerialConsistency = serial });
            Assert.Equal(ExecState.Failed, refused.Done.State);
            Assert.StartsWith($"The server refused the statement: consistency {read} needs 2 replicas, and 1 is alive.", refused.Done.Error!.Message);
        }
        Assert.Equal(["1"], (await h.OkAsync(sid, "SELECT v FROM c WHERE id = 1", new ExecuteOptions { Consistency = "ONE" })).First());
        Assert.Empty((await h.OkAsync(sid, "SELECT v FROM c WHERE id = 2")).First());
    });

    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_serial_level_is_for_the_condition_only(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TABLE c (id int PRIMARY KEY, v int); CREATE TABLE hits (id int PRIMARY KEY, n counter)");
        foreach (var serial in Querithm.Core.Execution.RunOptionRules.SerialLevels)
        {
            var at = new ExecuteOptions { SerialConsistency = serial, Consistency = "LOCAL_QUORUM" };
            Assert.Equal(["true"], (await h.OkAsync(sid, "INSERT INTO c (id, v) VALUES (1, 1) IF NOT EXISTS", at)).First());
            Assert.Equal(["false"], (await h.OkAsync(sid, "UPDATE c SET v = 3 WHERE id = 1 IF v = 2", at)).First());
            // It changes nothing for a statement without a condition, a counter included.
            await h.OkAsync(sid, "UPDATE hits SET n = n + 1 WHERE id = 1", at);
            Assert.Equal(["1"], (await h.OkAsync(sid, "SELECT v FROM c WHERE id = 1", at)).First());
            await h.OkAsync(sid, "DELETE FROM c WHERE id = 1");
        }
        Assert.Equal(["2"], (await h.OkAsync(sid, "SELECT n FROM hits WHERE id = 1")).First());
        var counter = await h.RunAsync(sid, "UPDATE hits SET n = n + 1 WHERE id = 1 IF EXISTS", new ExecuteOptions { SerialConsistency = "SERIAL" });
        Assert.Equal(ExecState.Failed, counter.Done.State);
        Assert.Contains("counter", counter.Done.Error!.Message);

        // A run cannot ask for SERIAL as the level of the statement itself. The client can: the server answers a read, and says why it
        // takes no write.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => h.StartAsync(sid, "SELECT v FROM c", new ExecuteOptions { Consistency = "SERIAL" }));
        Assert.Contains("The consistency level must be one of LOCAL_ONE", refused.Message);
        await using var c = CassandraConnections.Create(await TestCassandra.ProfileAsync(version, keyspace), TestCassandra.Password(), keyspace);
        await c.OpenAsync(CancellationToken.None).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        await using (var read = new CassandraCommand(c) { CommandText = "SELECT n FROM hits WHERE id = 1", Writes = false, Consistency = CqlConsistency.Serial })
        await using (var r = await read.ExecuteReaderAsync()) Assert.True(await r.ReadAsync());
        await using var write = new CassandraCommand(c) { CommandText = "INSERT INTO c (id, v) VALUES (9, 9)", Writes = true, Consistency = CqlConsistency.Serial };
        var said = CassandraErrors.Translate(await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => write.ExecuteNonQueryAsync()))[0].Message;
        Assert.Contains("serial", said, StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>What the server wrote about a statement, in the run's messages: who coordinated it, how long it took, and every step.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_traced_run_shows_the_servers_steps(string version) => WithKeyspaceAsync(version, async (h, sid, _) =>
    {
        var traced = new ExecuteOptions { Tracing = true };
        await h.OkAsync(sid, "CREATE TABLE c (id int PRIMARY KEY, v int)");
        static string[] Steps(TestCassandra.Host.Ran ran, string name)
        {
            var all = ran.Messages.Select(m => m.Message).ToArray();
            var at = Array.FindIndex(all, m => m.StartsWith(name + ": coordinator ", StringComparison.Ordinal));
            Assert.True(at >= 0, ran.Why);
            Assert.EndsWith(" events.", all[at]);
            Assert.DoesNotContain("unknown", all[at]);
            return [.. all.Skip(at + 1).TakeWhile(m => m.Contains(" µs  ", StringComparison.Ordinal))];
        }
        var batch = await h.OkAsync(sid, "BEGIN BATCH INSERT INTO c (id, v) VALUES (1, 1); INSERT INTO c (id, v) VALUES (2, 2); APPLY BATCH", traced);
        Assert.NotEmpty(Steps(batch, "Trace"));
        var select = await h.OkAsync(sid, "SELECT v FROM c WHERE id = 1", traced);
        Assert.Equal(["1"], select.First());
        Assert.Contains(Steps(select, "Trace"), m => m.Contains("SELECT v FROM c WHERE id = 1", StringComparison.Ordinal) || m.Contains("Read", StringComparison.OrdinalIgnoreCase));
        // One line for each statement of a script, and a refused one has a trace as well.
        var script = await h.RunAsync(sid, "SELECT v FROM c WHERE id = 2; SELECT nope FROM c", traced);
        Assert.Equal(ExecState.Failed, script.Done.State);
        Assert.NotEmpty(Steps(script, "Trace of statement 1, page 1"));
        // Off again: the next run on the same connection shows none.
        Assert.DoesNotContain((await h.OkAsync(sid, "SELECT v FROM c WHERE id = 1")).Messages, m => m.Message.Contains("Trace", StringComparison.Ordinal));
    });

    /// <summary>
    /// The rows of the pages before an error reach the grid (§7). The server computes the select list row by row and answers with
    /// whole pages: row 250 fails in the third (10, 100, then 1,000 rows), so the first two are there.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_result_that_fails_on_a_later_page_keeps_the_rows_before(string version) => WithKeyspaceAsync(version, async (h, sid, _) =>
    {
        await h.OkAsync(sid, "CREATE TABLE n (p int, k int, PRIMARY KEY (p, k))");
        for (var from = 0; from < 300; from += 100)
            await h.OkAsync(sid, "BEGIN UNLOGGED BATCH " + string.Concat(Enumerable.Range(from, 100).Select(i => $"INSERT INTO n (p, k) VALUES (1, {i}); ")) + "APPLY BATCH");
        var ran = await h.RunAsync(sid, "SELECT k, 100 / (k - 250) FROM n WHERE p = 1");
        Assert.Equal(ExecState.Failed, ran.Done.State);
        Assert.Single(ran.Messages, m => m.Severity == Severity.Error);
        Assert.Equal(Enumerable.Range(0, 110).Select(i => $"{i}"), ran.First());
    });

    /// <summary>
    /// "Copy as IN" writes these literals (src/results/__tests__/cqlIn.test.ts pins the same texts): the server takes each for a
    /// column of its type and finds the row. A quoted number or uuid it does not take.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task The_literals_of_Copy_as_IN_are_the_servers(string version) => WithKeyspaceAsync(version, async (h, sid, _) =>
    {
        const string id = "8d4c2a10-6f1e-11ee-b962-0242ac120002";
        foreach (var (type, literal) in new[]
        {
            ("int", "7"), ("bigint", "9007199254740993"), ("varint", new string('9', 400)), ("double", "1.5"), ("double", "Infinity"), ("double", "-Infinity"), ("double", "NaN"),
            ("float", "0.1"), ("decimal", "0.1000000000000000000000000000000000000001"), ("decimal", "0E-10"), ("uuid", id), ("timeuuid", id), ("boolean", "true"),
            ("blob", "0x00cafe"), ("text", "'it''s'"), ("ascii", "'a'"), ("inet", "'10.0.0.1'"), ("inet", "'2001:db8::1'"), ("time", "'08:12:54.123456789'"),
            ("date", "'2026-12-24'"), ("timestamp", "'2026-12-24T10:11:12.500+0000'"), ("timestamp", "'1969-12-31T23:59:59.001+0000'"),
        })
        {
            await h.OkAsync(sid, $"CREATE TABLE IF NOT EXISTS lit_{type} (k {type} PRIMARY KEY); INSERT INTO lit_{type} (k) VALUES ({literal})");
            Assert.True((await h.OkAsync(sid, $"SELECT k FROM lit_{type} WHERE k IN ({literal})")).First().Length == 1, $"{type} {literal}");
        }
        Assert.Equal(["2026-12-24T10:11:12.500Z"], (await h.OkAsync(sid, "SELECT k FROM lit_timestamp WHERE k IN ('2026-12-24T10:11:12.500+0000')")).First());
        foreach (var (type, literal) in new[] { ("int", "'7'"), ("uuid", $"'{id}'"), ("blob", "'0x00cafe'"), ("boolean", "'true'"), ("int", "null") })
            Assert.True((await h.RunAsync(sid, $"SELECT k FROM lit_{type} WHERE k IN ({literal})")).Done.State == ExecState.Failed, $"{type} {literal}");
        // An empty value that is not null: a key of one column may not be empty, a clustering column may.
        foreach (var type in new[] { "varint", "decimal", "inet" })
        {
            var literal = $"blobAs{char.ToUpperInvariant(type[0])}{type[1..]}(0x)";
            await h.OkAsync(sid, $"CREATE TABLE empty_{type} (p int, k {type}, PRIMARY KEY (p, k)); INSERT INTO empty_{type} (p, k) VALUES (1, {literal})");
            Assert.True((await h.OkAsync(sid, $"SELECT k FROM empty_{type} WHERE p = 1 AND k IN ({literal})")).First() is [""], type);
        }
        // A duration cannot be a key; its literal is a bare one too.
        await h.OkAsync(sid, "CREATE TABLE d (k int PRIMARY KEY, v duration); INSERT INTO d (k, v) VALUES (1, 1mo2d3h)");
        Assert.Equal(["1mo2d3h"], (await h.OkAsync(sid, "SELECT v FROM d WHERE k = 1")).First());
    });

    /// <summary>
    /// An aggregate's page comes from the server's own estimate of the table (CassandraCommand.AggregatePageAsync): the fixture's
    /// million narrow rows get more than the smallest page, a table made a moment ago gets the smallest one and still a right count.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task An_aggregates_page_follows_the_servers_estimate(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TABLE n (p int, k int, PRIMARY KEY (p, k))");
        for (var from = 0; from < 300; from += 100)
            await h.OkAsync(sid, "BEGIN UNLOGGED BATCH " + string.Concat(Enumerable.Range(from, 100).Select(i => $"INSERT INTO n (p, k) VALUES (1, {i}); ")) + "APPLY BATCH");
        Assert.Equal(["300"], (await h.OkAsync(sid, "SELECT COUNT(*) FROM n", new ExecuteOptions { MaxRows = 5 })).First());
        Assert.Equal(["299"], (await h.OkAsync(sid, "SELECT max(k) FROM n WHERE p = 1")).First());

        var profile = await TestCassandra.ProfileAsync(version, keyspace);
        await using var c = CassandraConnections.Create(profile, TestCassandra.Password(), keyspace);
        await c.OpenAsync(CancellationToken.None).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        async Task<int> PageOf(string from, string where, (string?, string) table)
        {
            await using var cmd = new CassandraCommand(c) { CommandText = $"SELECT COUNT(*) FROM {from} WHERE {where}", Writes = false, AggregateOf = table };
            await using (var r = await cmd.ExecuteReaderAsync()) Assert.True(await r.ReadAsync());
            return cmd.AggregatePage;
        }
        Assert.Equal(100, await PageOf("n", "p = 1", (null, "n")));
        // The server renews its estimates every 5 minutes: a fixture that has just started has none for this table yet.
        var estimated = (await h.OkAsync(sid, "SELECT mean_partition_size FROM system.size_estimates WHERE keyspace_name = 'querithm_bench' AND table_name = 'rows_1m'")).First();
        var page = await PageOf("querithm_bench.rows_1m", "bucket = 1", ("querithm_bench", "rows_1m"));
        if (estimated.Length == 0) Assert.Equal(100, page);
        else Assert.InRange(page, 200, 5_000);
    });

    // ---------------------------------------------------------------- a keyspace belongs to its tab

    /// <summary>CassandraKeyspaceTests on real servers: an unqualified statement of one tab never lands in another's keyspace.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task USE_in_one_tab_never_moves_another(string version)
    {
        await using var h = new TestCassandra.Host();
        var profile = await h.Rpc.ProfileSave(await TestCassandra.ProfileAsync(version));
        string a = await h.OpenAsync(profile), b = await h.OpenAsync(profile);
        await h.OkAsync(a, "USE \"QuerithmMixed\"");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(["Ann"], (await h.OkAsync(b, "SELECT name FROM customers WHERE id = 1")).First());
            Assert.Equal(["the lower-case table"], (await h.OkAsync(a, "SELECT note FROM orderitems")).First());
        }
        Assert.Equal(("QuerithmMixed", "querithm"), (await KeyspaceOf(h, a), await KeyspaceOf(h, b)));
        Assert.Equal(ExecState.Failed, (await h.RunAsync(b, "SELECT note FROM orderitems")).Done.State);
        // The toolbar's picker, and a USE that the server refuses.
        await h.Rpc.SessionChangeDatabase(new ChangeDatabaseParams { SessionId = b, Database = "QuerithmMixed" });
        Assert.Equal(["the lower-case table"], (await h.OkAsync(b, "SELECT note FROM orderitems")).First());
        Assert.Equal(ExecState.Failed, (await h.RunAsync(b, "USE no_such_keyspace")).Done.State);
        Assert.Equal(["the lower-case table"], (await h.OkAsync(b, "SELECT note FROM orderitems")).First());
    }

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task A_tab_without_a_keyspace_never_inherits_one(string version)
    {
        await using var h = new TestCassandra.Host();
        var profile = await h.Rpc.ProfileSave(await TestCassandra.ProfileAsync(version, null));
        string a = await h.OpenAsync(profile), b = await h.OpenAsync(profile);
        await h.OkAsync(a, "USE querithm");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(["Ann"], (await h.OkAsync(a, "SELECT name FROM customers WHERE id = 1")).First());
            var none = await h.RunAsync(b, "SELECT name FROM customers WHERE id = 1");
            Assert.Equal(ExecState.Failed, none.Done.State);
            Assert.Contains("No keyspace", none.Done.Error!.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.True(string.IsNullOrEmpty(await KeyspaceOf(h, b)));
    }

    // ---------------------------------------------------------------- the catalog

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task The_catalog_lists_every_table_as_the_server_describes_it(string version)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version));
        foreach (var keyspace in new[] { "querithm", "QuerithmMixed" })
        {
            // The other kinds: CassandraMetadataIntegrationTests.
            var tables = (await SnapshotAsync(h, sid, keyspace)).Where(o => o.Kind == ObjectKind.Table).ToArray();
            Assert.All(tables, t => Assert.Equal(keyspace, t.Schema));
            foreach (var t in tables)
            {
                var name = $"\"{keyspace}\".\"{t.Name.Replace("\"", "\"\"")}\"";
                // Completion's star and INSERT write the columns in this order: the server's own of SELECT *.
                var star = await h.RunAsync(sid, $"SELECT * FROM {name} LIMIT 1");
                Assert.Equal(Shown(Assert.Single(star.Sets)), t.Columns!.OrderBy(c => c.Ordinal).Select(c => c.Name));
                // A result does not say "frozen", and a custom class comes as what it holds.
                foreach (var (sent, listed) in star.Sets[0].Schema.Where(c => !c.Hidden).Zip(t.Columns!.OrderBy(c => c.Ordinal)))
                    if (!listed.Type.Contains('\'') && !listed.Type.Contains("frozen<", StringComparison.Ordinal)) Assert.Equal((listed.Name, listed.Type), (sent.Name, sent.TypeName));
                var script = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = keyspace, Name = t.Name, Kind = ObjectKind.Table }, Kind = ScriptKind.Create });
                Assert.StartsWith("CREATE TABLE ", script.Sql);
                Assert.Contains(t.Name.Replace("\"", "\"\""), script.Sql[..script.Sql.IndexOf('(')]);
                var top = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = keyspace, Name = t.Name, Kind = ObjectKind.Table }, Kind = ScriptKind.SelectTop });
                // Two tables of the fixture hold values that no column of their type can show; reading them says so.
                if (t.Name is not ("all_types" or "out_of_range")) Assert.Single((await h.OkAsync(sid, top.Sql)).Sets);
            }
            if (keyspace == "querithm")
            {
                var readings = tables.Single(t => t.Name == "sensor_readings");
                Assert.Equal(["site", "day", "at", "sensor", "opened", "site_name", "note", "value"], readings.Columns!.OrderBy(c => c.Ordinal).Select(c => c.Name));
                Assert.Equal(["site", "day", "at", "sensor"], readings.Columns!.Where(c => c.Pk).OrderBy(c => c.Ordinal).Select(c => c.Name));
                Assert.Equal("Readings of one site and day, newest first", readings.Comment);
                Assert.Equal(version == "5.0", tables.Any(t => t.Name == "vector_types"));
                Assert.DoesNotContain(tables, t => t.Name == "customers_by_city");
            }
            else Assert.Equal(["OrderItems", "orderitems"], tables.Select(t => t.Name).Order(StringComparer.Ordinal));
        }
    }

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task The_servers_virtual_tables_are_listed_and_described(string version)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, null));
        var tables = await SnapshotAsync(h, sid, "system_views");
        var clients = tables.Single(t => t.Name == "clients");
        Assert.Equal("this node only", clients.Note);
        Assert.Contains("address", clients.Columns!.Select(c => c.Name));
        var script = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = "system_views", Name = "clients", Kind = ObjectKind.Table }, Kind = ScriptKind.Create });
        Assert.Contains("system_views.clients", script.Sql);
        Assert.NotEmpty((await h.OkAsync(sid, "SELECT address FROM system_views.clients")).First());
    }

    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_refresh_sees_new_changed_and_dropped_tables(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TABLE kept (id int PRIMARY KEY, v text); CREATE TABLE gone (id int PRIMARY KEY)");
        Assert.Equal(["gone", "kept"], (await SnapshotAsync(h, sid, keyspace)).Select(t => t.Name).Order(StringComparer.Ordinal));
        await h.OkAsync(sid, "ALTER TABLE kept ADD added decimal; DROP TABLE gone; CREATE TABLE fresh (id int PRIMARY KEY)");
        // Not a full one: only what the change markers name is read again.
        var profile = ProfileOf(h, sid);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profile, Database = keyspace });
        await h.Services.Metadata.WaitAsync(profile, keyspace);
        var after = (await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profile, Database = keyspace })).Objects;
        Assert.Equal(["fresh", "kept"], after.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["id", "added", "v"], after.Single(t => t.Name == "kept").Columns!.OrderBy(c => c.Ordinal).Select(c => c.Name));
    });

    /// <summary>
    /// Without a semicolon two statements are one request, judged by its first word: a DROP behind a SELECT asks for no
    /// confirmation. That holds only while the server takes one statement per request, which is what this asks it.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Two_statements_without_a_semicolon_run_neither(string version) => WithKeyspaceAsync(version, async (h, sid, keyspace) =>
    {
        await h.OkAsync(sid, "CREATE TABLE t (id int PRIMARY KEY, v int); INSERT INTO t (id, v) VALUES (1, 1)");
        foreach (var second in new[] { "DROP TABLE t", "TRUNCATE t", "DELETE FROM t WHERE id = 1", "UPDATE t SET v = 2 WHERE id = 1" })
        foreach (var between in new[] { "\n", " ", " -- ;\n", " /* ; */ " })
        {
            var refused = await h.RunAsync(sid, "SELECT id FROM t" + between + second);
            Assert.True(refused.Done.State == ExecState.Failed, second + between);
        }
        foreach (var joined in new[] { "INSERT INTO t (id, v) VALUES (2, 2) DROP TABLE t", "USE " + keyspace + "\nDROP TABLE t", "UPDATE t SET v = 2 WHERE id = 1 TRUNCATE t" })
            Assert.True((await h.RunAsync(sid, joined)).Done.State == ExecState.Failed, joined);
        Assert.Equal(["1"], (await h.OkAsync(sid, "SELECT v FROM t")).First());
    });

    /// <summary>What the role may not read is the server's to say; the catalog itself is open to every role.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task A_role_without_a_permission_gets_the_servers_refusal(string version)
    {
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, user: TestCassandra.ReadOnly));
        Assert.Equal(["Ann"], (await h.OkAsync(sid, "SELECT name FROM customers WHERE id = 1")).First());
        foreach (var cql in new[] { "SELECT id FROM querithm_private.payroll", "INSERT INTO customers (id, name) VALUES (99, 'x')", "DROP TABLE customers" })
        {
            var refused = await h.RunAsync(sid, cql);
            Assert.True(refused.Done.State == ExecState.Failed, cql);
            Assert.Contains("permission", refused.Done.Error!.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(refused.Messages, m => m.Message == ExecutionService.WriteOutcomeUnknown); // refused is not in doubt
        }
    }
}
