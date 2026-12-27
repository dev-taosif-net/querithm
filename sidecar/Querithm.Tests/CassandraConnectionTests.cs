using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>Phase D8: the ADO.NET classes against the fake node — opening, paging, parameters, keyspaces, warnings, settings. Failures are in CassandraFailureTests.</summary>
public sealed class CassandraConnectionTests
{
    internal static readonly TimeSpan Limit = TestTime.Of(TimeSpan.FromSeconds(30));
    internal static CancellationToken Bound() => new CancellationTokenSource(Limit).Token;

    internal static CassandraSettings Settings(FakeCassandraServer server, string? user = null, string? password = null, string? keyspace = null, CqlConsistency consistency = CqlConsistency.LocalOne, double connectS = 15) => new()
    {
        Endpoint = new CassandraEndpoint { Host = "127.0.0.1", Port = server.Port, Tls = false, Rule = CertificateRule.None },
        Username = user, Password = password, Keyspace = keyspace, Consistency = consistency, ConnectTimeout = TimeSpan.FromSeconds(connectS),
    };

    internal static async Task<(CassandraConnection Connection, List<string> Messages)> OpenAsync(FakeCassandraServer server, CassandraSettings? settings = null)
    {
        var c = new CassandraConnection(settings ?? Settings(server));
        var messages = new List<string>();
        c.Listen(m => { lock (messages) messages.Add(m.Message); });
        await c.OpenAsync(Bound());
        return (c, messages);
    }

    internal static CassandraCommand Command(CassandraConnection c, string cql, int maxRows = 0, int timeoutS = 0)
    {
        var cmd = (CassandraCommand)c.CreateCommand();
        cmd.CommandText = cql;
        cmd.MaxRows = maxRows;
        cmd.CommandTimeout = timeoutS;
        return cmd;
    }

    internal static async Task<List<object[]>> ReadAsync(DbCommand cmd, CancellationToken? ct = null)
    {
        await using var r = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct ?? Bound());
        var rows = new List<object[]>();
        while (await r.ReadAsync(ct ?? Bound())) { var row = new object[r.FieldCount]; r.GetValues(row); rows.Add(row); }
        Assert.False(await r.NextResultAsync(ct ?? Bound()));
        return rows;
    }

    static void Bind(CassandraCommand cmd, params (string Name, string? Value)[] values)
    {
        cmd.HasQuestionMarks ??= false;
        foreach (var (name, value) in values)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            cmd.Parameters.Add(p);
        }
    }

    /// <summary>Serves <paramref name="total"/> rows of one int, page by page; the paging state is the next row's number.</summary>
    internal static Func<Request, Peer, Task<bool>> Numbers(int total, int cellBytes = 4) => async (q, peer) =>
    {
        if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal) && q.Opcode != Execute) return false;
        var from = q.PagingState == null ? 0 : int.Parse(Encoding.ASCII.GetString(q.PagingState), CultureInfo.InvariantCulture);
        var n = Math.Min(q.PageSize, total - from);
        await peer.RowsAsync([("n", "0009"), ("b", "0003")], [.. Enumerable.Range(from, n).Select(i => new byte[]?[] { I32(i), new byte[cellBytes - 4] })],
            from + n < total ? Encoding.ASCII.GetBytes((from + n).ToString(CultureInfo.InvariantCulture)) : null);
        return true;
    };

    static int[] PageSizes(FakeCassandraServer server) => [.. server.Requests.Where(q => q.Text.StartsWith("SELECT n", StringComparison.Ordinal) || q.Opcode == Execute).Select(q => q.PageSize)];

    // ---------------------------------------------------------------- open

    [Fact]
    public async Task Open_signs_in_reads_the_server_once_and_uses_the_keyspace()
    {
        await using var server = new FakeCassandraServer { Authenticator = PasswordAuthenticator, Account = ("tester", "pässword") };
        var (c, _) = await OpenAsync(server, Settings(server, "tester", "pässword", "My \"Ks\""));
        await using var _c = c;
        Assert.Equal(ConnectionState.Open, c.State);
        Assert.Equal(("My \"Ks\"", "5.0.9", "Apache Cassandra", "dc1"), (c.Database, c.ServerVersion, c.Product.Name, c.Local["data_center"]));
        Assert.Null(c.Product.Notice);
        Assert.Equal([Options, Startup, AuthResponse, Query, Query], server.Requests.Select(q => q.Opcode));
        Assert.All(server.Requests, q => Assert.Equal(0, q.Flags));
        Assert.Equal("USE \"My \"\"Ks\"\"\"\n", server.Requests.Last().Text);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task Everything_works_when_the_server_answers_one_byte_at_a_time()
    {
        await using var server = new FakeCassandraServer { ByteByByte = true, Respond = Numbers(25) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal(Enumerable.Range(0, 25), (await ReadAsync(Command(c, "SELECT n FROM t"))).Select(r => (int)r[0]));
    }

    [Fact]
    public async Task The_keyspace_outlives_the_connection()
    {
        await using var server = new FakeCassandraServer();
        var (c, _) = await OpenAsync(server);
        await c.ChangeDatabaseAsync("one", Bound());
        await using (var r = await Command(c, "USE \"Two\"").ExecuteReaderAsync(Bound())) Assert.Equal((0, -1), (r.FieldCount, r.RecordsAffected));
        Assert.Equal("Two", c.Database);
        await c.CloseAsync();
        Assert.Equal((ConnectionState.Closed, "Two"), (c.State, c.Database));
        await c.DisposeAsync();
        Assert.Equal("Two", c.Database);
    }

    [Fact]
    public async Task A_keyspace_that_does_not_exist_keeps_the_one_in_use()
    {
        await using var server = new FakeCassandraServer { Respond = async (q, peer) => { if (!q.Text.StartsWith("USE \"nope", StringComparison.Ordinal)) return false; await peer.ErrorAsync(0x2200, "Keyspace 'nope' does not exist"); return true; } };
        var (c, _) = await OpenAsync(server, Settings(server, keyspace: "one"));
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraServerException>(() => c.ChangeDatabaseAsync("nope", Bound()));
        Assert.Equal(("Keyspace 'nope' does not exist", 2200), (CassandraErrors.Translate(ex)[0].Message, CassandraErrors.Translate(ex)[0].Number));
        Assert.Equal(("one", ConnectionState.Open), (c.Database, c.State));
    }

    // ---------------------------------------------------------------- pages

    [Fact]
    public async Task Pages_start_at_ten_rows_and_grow_by_ten_up_to_five_thousand()
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(12_000) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var rows = await ReadAsync(Command(c, "SELECT n FROM t"));
        Assert.Equal(Enumerable.Range(0, 12_000), rows.Select(r => (int)r[0]));
        Assert.Equal([10, 100, 1_000, 5_000, 5_000, 5_000], PageSizes(server));
    }

    /// <summary>Rows of 100 KB: the pages aim at 4 MiB, not at a number of rows.</summary>
    [Fact]
    public async Task Pages_of_wide_rows_stay_near_four_mebibytes()
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(200, 100_000) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal(200, (await ReadAsync(Command(c, "SELECT n FROM t"))).Count);
        Assert.Equal([10, 41, 41, 41, 41, 41], PageSizes(server));
    }

    [Theory]
    [InlineData(10, 10, 100, 100)]
    [InlineData(5_000, 5_000, 450_000, 5_000)]
    [InlineData(10, 10, 160 * 1024 * 1024, 1)]
    [InlineData(1, 1, 16 * 1024 * 1024, 1)]
    [InlineData(1, 1, 100, 10)]
    [InlineData(100, 0, 90, 1_000)]
    [InlineData(5_000, 1, 0, 5_000)]
    public void The_next_page_follows_the_last_ones_rows(int asked, int rows, int bytes, int next) => Assert.Equal(next, CassandraPages.NextSize(asked, rows, bytes));

    /// <summary>The limit costs one extra row, never a page: Core reads one past the limit to know that there is more.</summary>
    [Theory]
    [InlineData(1, new[] { 2 })]
    [InlineData(9, new[] { 10 })]
    [InlineData(10, new[] { 10, 1 })]
    [InlineData(100, new[] { 10, 91 })]
    [InlineData(5_000, new[] { 10, 100, 1_000, 3_891 })]
    public async Task The_row_limit_is_asked_for_and_not_more(int maxRows, int[] pages)
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(1_000_000) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal(maxRows + 1, (await ReadAsync(Command(c, "SELECT n FROM t", maxRows))).Count);
        Assert.Equal(pages, PageSizes(server));
        Assert.Equal(ConnectionState.Open, c.State);
    }

    /// <summary>Answers the read of <c>system.size_estimates</c> with one row per token range: the mean size of a partition and how many there are.</summary>
    internal static Func<Request, Peer, Task<bool>> Estimates(Func<Request, Peer, Task<bool>> others, params (long Mean, long Count)[] ranges) => async (q, peer) =>
    {
        if (!q.Text.Contains("system.size_estimates", StringComparison.Ordinal)) return await others(q, peer);
        await peer.RowsAsync([("mean_partition_size", "0002"), ("partitions_count", "0002")], [.. ranges.Select(r => new byte[]?[] { I64(r.Mean), I64(r.Count) })]);
        return true;
    };

    static byte[] I64(long v) { var b = new byte[8]; System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(b, v); return b; }

    /// <summary>The server reads an aggregate's input in steps of the page size: small ones, or the row limit's, end in its read timeout.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100)]
    public async Task An_aggregate_keeps_its_page_whatever_the_row_limit(int maxRows)
    {
        await using var server = new FakeCassandraServer { Respond = Estimates(Numbers(7_000), (60, 1_000_000)) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT n, max(b) FROM t GROUP BY n", maxRows);
        cmd.AggregateOf = ("ks", "t");
        var rows = await ReadAsync(cmd);
        Assert.Equal(maxRows == 0 ? 7_000 : maxRows + 1, rows.Count);
        Assert.All(PageSizes(server), size => Assert.Equal(5_000, size));
    }

    /// <summary>
    /// The step comes from the table, so that it reads about 32 MiB: 5,000 of 1 MB rows took a node with 1 GB of heap out of memory
    /// (plan §10.3). Without an estimate it is the smallest one. A server's numbers are no more than numbers.
    /// </summary>
    [Theory]
    [InlineData(5_000, new[] { 60L, 1_000_000 })]
    [InlineData(100, new[] { 1_000_000L, 1_000 })]
    [InlineData(1_024, new[] { 32_768L, 10 })]
    [InlineData(2_048, new[] { 1_024L, 30, 62_464, 10 })] // by the partitions in each range: 16 KiB, where a plain mean gives 31
    [InlineData(100, new long[0])]
    [InlineData(100, new[] { 0L, 0, -5, 10, 10, -5 })]
    [InlineData(5_000, new[] { long.MaxValue, 0L, 1, long.MaxValue })]
    [InlineData(100, new[] { long.MaxValue, long.MaxValue })]
    public async Task An_aggregates_page_comes_from_the_size_of_the_tables_partitions(int page, long[] estimates)
    {
        await using var server = new FakeCassandraServer { Respond = Estimates(Numbers(1), [.. estimates.Chunk(2).Select(e => (e[0], e[1]))]) };
        var (c, messages) = await OpenAsync(server, Settings(server, keyspace: "Shop"));
        await using var _c = c;
        var cmd = Command(c, "SELECT n, count(*) FROM t");
        cmd.AggregateOf = (null, "T1");
        cmd.Consistency = CqlConsistency.Quorum;
        await ReadAsync(cmd);
        Assert.Equal([page], PageSizes(server));
        var read = Assert.Single(server.Requests, q => q.Text.Contains("size_estimates", StringComparison.Ordinal));
        // The names travel as values, the connection's keyspace where the text has none, at a level that reads the node's own table.
        Assert.Equal((Query, (int)CqlConsistency.LocalOne, "Shop", "T1"), (read.Opcode, read.Consistency, Encoding.UTF8.GetString(read.Values![0]!), Encoding.UTF8.GetString(read.Values[1]!)));
        Assert.Empty(messages);
    }

    /// <summary>What is no aggregate asks nothing first, and an aggregate without any keyspace is the server's to refuse.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_sizes_are_read_for_an_aggregate_with_a_keyspace_only(bool aggregate)
    {
        await using var server = new FakeCassandraServer { Respond = Estimates(Numbers(1), (60, 10)) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT n FROM t");
        if (aggregate) cmd.AggregateOf = (null, "t");
        await ReadAsync(cmd);
        Assert.DoesNotContain(server.Requests, q => q.Text.Contains("size_estimates", StringComparison.Ordinal));
        Assert.Equal([aggregate ? 100 : 10], PageSizes(server));
    }

    /// <summary>A role without the right to read it, a product without the table, an answer of another shape: the smallest step, and the statement runs.</summary>
    [Theory]
    [InlineData(CqlError.Unauthorized)]
    [InlineData(CqlError.Invalid)]
    [InlineData(null)]
    public async Task Without_the_sizes_an_aggregate_runs_in_the_smallest_steps(int? error)
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.Contains("size_estimates", StringComparison.Ordinal)) return await Numbers(1)(q, peer);
                if (error is { } code) await peer.ErrorAsync(code, "no");
                else await peer.RowsAsync([("mean_partition_size", "000d"), ("partitions_count", "000d")], [[[1], [2]]]);
                return true;
            },
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "SELECT n, count(*) FROM t");
        cmd.AggregateOf = ("ks", "t");
        Assert.Single(await ReadAsync(cmd));
        Assert.Equal([CassandraCommand.SmallestAggregatePage], PageSizes(server));
        Assert.Empty(messages);
    }

    [Fact]
    public async Task An_empty_page_is_not_the_end()
    {
        var page = 0;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT", StringComparison.Ordinal) || q.Text.Contains("system.")) return false;
                var i = page++;
                await peer.RowsAsync([("n", "0009")], i is 1 or 3 ? [[I32(i)]] : [], i < 4 ? [(byte)i] : null);
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        await using var r = await Command(c, "SELECT n FROM t").ExecuteReaderAsync(Bound());
        Assert.True(r.HasRows);
        Assert.True(await r.ReadAsync(Bound()));
        Assert.Equal(1, r.GetInt32(0));
        Assert.True(await r.ReadAsync(Bound()));
        Assert.Equal(3, r.GetInt32(0));
        Assert.False(await r.ReadAsync(Bound()));
        Assert.False(await r.ReadAsync(Bound()));
        Assert.Equal([null, 0, 1, 2, 3], server.Requests.Where(q => q.Text.StartsWith("SELECT n", StringComparison.Ordinal)).Select(q => (int?)q.PagingState?[0]));
    }

    [Fact]
    public async Task Leaving_a_result_early_asks_for_nothing_more_and_keeps_the_connection()
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(1_000) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        await using (var r = await Command(c, "SELECT n FROM t").ExecuteReaderAsync(Bound())) Assert.True(await r.ReadAsync(Bound()));
        Assert.Equal([10], PageSizes(server));
        await c.ValidateAsync(Bound());
    }

    [Fact]
    public async Task Other_columns_on_a_later_page_end_the_result()
    {
        var page = 0;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
                if (page++ == 0) await peer.RowsAsync([("n", "0009")], [[I32(1)]], [1]);
                else await peer.RowsAsync([("n", "000d")], [[I32(1)]]);
                return true;
            },
        };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(Command(c, "SELECT n FROM t")));
        Assert.Equal("The table's columns changed while its rows were being read, so the rest was not read. Run it again.", ex.Message);
        Assert.Equal(ConnectionState.Open, c.State);
    }

    // ---------------------------------------------------------------- requests

    [Fact]
    public async Task Every_text_ends_its_line_carries_the_consistency_and_no_time_of_its_own()
    {
        await using var server = new FakeCassandraServer { Respond = Numbers(1) };
        var (c, _) = await OpenAsync(server, Settings(server, keyspace: "ks", consistency: CqlConsistency.EachQuorum));
        await using var _c = c;
        await ReadAsync(Command(c, "INSERT INTO t (k) VALUES (1) -- done"));
        var write = server.Requests.Last();
        Assert.Equal(("INSERT INTO t (k) VALUES (1) -- done\n", (int)CqlConsistency.EachQuorum, false, true), (write.Text, write.Consistency, write.HasTimestamp, write.WholeBodyRead));
        // Querithm's own reads never use a level meant for writes: the server refuses them.
        Assert.All(server.Requests.Where(q => q.Opcode == Query && q != write), q => Assert.Equal((int)CqlConsistency.LocalOne, q.Consistency));
        await ReadAsync(c.OwnCommand("SELECT n FROM x"));
        Assert.Equal((int)CqlConsistency.LocalOne, server.Requests.Last().Consistency);
        var cmd = Command(c, "UPDATE t SET v = 1 WHERE k = 1 IF v = 2");
        cmd.Consistency = CqlConsistency.Quorum;
        cmd.SerialConsistency = CqlConsistency.LocalSerial;
        await ReadAsync(cmd);
        Assert.Equal(((int)CqlConsistency.Quorum, (int?)CqlConsistency.LocalSerial), (server.Requests.Last().Consistency, server.Requests.Last().SerialConsistency));
    }

    static Func<Request, Peer, Task<bool>> Prepares(params (string, string)[] markers) => async (q, peer) =>
    {
        if (q.Opcode != Prepare) return false;
        await peer.PreparedAsync([1, 2, 3], markers);
        return true;
    };

    [Fact]
    public async Task Named_values_are_converted_to_their_markers_types()
    {
        await using var server = new FakeCassandraServer { Respond = Prepares(("id", "0009"), ("Name", "000d"), ("id", "0009"), ("v", "00200009"), ("gone", "0009")) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "UPDATE …");
        Bind(cmd, (":ID", "7"), (":\"Name\"", "O'Hara"), ("v", "[1, 2]"), (":gone", null), (":unused", "x"));
        await ReadAsync(cmd);
        var run = server.Requests.Last();
        Assert.Equal((Execute, 5), (run.Opcode, run.Values!.Length));
        Assert.Equal([1, 2, 3], run.PreparedId);
        Assert.Equal(["00000007", "4f2748617261", "00000007", "0000000200000004000000010000000400000002", null], run.Values.Select(v => v == null ? null : Convert.ToHexStringLower(v)));
        Assert.Equal("UPDATE …\n", server.Requests.Single(q => q.Opcode == Prepare).Text);
    }

    [Fact]
    public async Task Positional_values_need_one_for_each_marker()
    {
        await using var server = new FakeCassandraServer { Respond = Prepares(("a", "0009"), ("b", "000d")) };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "x");
        Bind(cmd, ("?1", "1"), ("?2", "b"));
        await ReadAsync(cmd);
        Assert.Equal(2, server.Requests.Last().Values!.Length);
        cmd = Command(c, "x");
        Bind(cmd, ("?1", "1"), ("?2", "b"), ("?3", "c"));
        var ex = await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(cmd));
        Assert.StartsWith("The statement has 2 markers and 3 values were given.", ex.Message);
        cmd = Command(c, "x");
        Bind(cmd, (":a", "1"));
        ex = await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(cmd));
        Assert.Equal("No value was given for :b.", ex.Message);
        // The server calls a ? after its column, so ? and :a look the same in its answer.
        const string together = "Named values (:name) and ? markers cannot be used together. Name every marker, or give every value by its position.";
        cmd = Command(c, "x");
        Bind(cmd, ("?1", "1"), (":a", "2"), (":b", "b"));
        Assert.Equal(together, (await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(cmd))).Message);
        cmd = Command(c, "x");
        cmd.HasQuestionMarks = true;
        Bind(cmd, (":a", "2"), (":b", "b"));
        Assert.Equal(together, (await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(cmd))).Message);
        cmd = Command(c, "x");
        Bind(cmd, (":a", "2"), (":b", "b"));
        cmd.HasQuestionMarks = null; // the caller has not looked
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(cmd));
        cmd = Command(c, "x");
        Bind(cmd, ("a", "one"), ("b", ""));
        ex = await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(cmd));
        Assert.Equal("The value given for :a is no int. Write it like 12.", ex.Message);
        Assert.Single(server.Requests, q => q.Opcode == Execute); // only the first of them ran
        Assert.Equal(ConnectionState.Open, c.State);
    }

    /// <summary>A run hands every statement of a script all of its values.</summary>
    [Fact]
    public async Task A_statement_without_markers_runs_as_plain_text()
    {
        await using var server = new FakeCassandraServer { Respond = Prepares() };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "TRUNCATE t");
        Bind(cmd, ("?1", "1"));
        await ReadAsync(cmd);
        Assert.Equal((Query, "TRUNCATE t\n", null), (server.Requests.Last().Opcode, server.Requests.Last().Text, server.Requests.Last().Values));
    }

    // ---------------------------------------------------------------- what the server says beside the rows

    [Fact]
    public async Task A_servers_warning_is_told_once_and_the_one_about_preparing_use_never()
    {
        var page = 0;
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("SELECT n", StringComparison.Ordinal)) return false;
                await peer.RowsAsync([("n", "0009")], [[I32(1)]], page++ < 3 ? [1] : null, "Read 1001 live rows and 5000 tombstone cells",
                    "`USE <keyspace>` with prepared statements is considered to be an anti-pattern due to ambiguity in non-qualified table names.");
                return true;
            },
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal(4, (await ReadAsync(Command(c, "SELECT n FROM t"))).Count);
        Assert.Equal(["Read 1001 live rows and 5000 tombstone cells"], messages);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, false, "Not applied: the condition was not met.")]
    [InlineData(false, true, "Not applied: the condition was not met. The result shows the current values.")]
    public async Task A_condition_that_was_not_met_is_said(bool applied, bool withRow, string? warning)
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("INSERT", StringComparison.Ordinal)) return false;
                await peer.RowsAsync(withRow ? [("[applied]", "0004"), ("k", "0009")] : [("[applied]", "0004")], [withRow ? [[applied ? (byte)1 : (byte)0], I32(5)] : [[applied ? (byte)1 : (byte)0]]]);
                return true;
            },
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        Assert.Equal(applied, (await ReadAsync(Command(c, "INSERT INTO t (k) VALUES (5) IF NOT EXISTS")))[0][0]);
        Assert.Equal(warning == null ? [] : [warning], messages);
    }

    /// <summary>A failed conditional batch can answer with several rows: all of them are shown, and it is said once that nothing was written.</summary>
    [Fact]
    public async Task A_conditional_batch_that_was_not_applied_shows_every_row_of_its_answer()
    {
        await using var server = new FakeCassandraServer
        {
            Respond = async (q, peer) =>
            {
                if (!q.Text.StartsWith("BEGIN", StringComparison.Ordinal)) return false;
                await peer.RowsAsync([("[applied]", "0004"), ("k", "0009"), ("v", "000d")], [[[0], I32(1), "a"u8.ToArray()], [[0], I32(2), "b"u8.ToArray()]]);
                return true;
            },
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        var cmd = Command(c, "BEGIN BATCH UPDATE t SET v = 'x' WHERE k = 1 IF v = 'no'; UPDATE t SET v = 'y' WHERE k = 2 IF v = 'no'; APPLY BATCH");
        (cmd.Writes, cmd.Batch) = (true, true);
        var rows = await ReadAsync(cmd);
        Assert.Equal([[false, 1, "a"], [false, 2, "b"]], rows);
        Assert.Equal(["Not applied: the condition was not met. The result shows the current values."], messages);
    }

    [Fact]
    public async Task A_schema_change_waits_until_the_nodes_agree()
    {
        await using var server = new FakeCassandraServer();
        var old = Guid.NewGuid();
        server.Peers.Add((IPAddress.Parse("192.0.2.7"), old));
        var looks = 0;
        server.Respond = async (q, peer) =>
        {
            if (q.Text.StartsWith("SELECT schema_version FROM system.peers", StringComparison.Ordinal) && ++looks == 3) server.Peers[0] = (server.Peers[0].Address, server.SchemaVersion);
            if (!q.Text.StartsWith("CREATE", StringComparison.Ordinal)) return false;
            await peer.SchemaChangeAsync();
            return true;
        };
        var (c, messages) = await OpenAsync(server);
        await using var _c = c;
        await ReadAsync(Command(c, "CREATE TABLE t (k int PRIMARY KEY)"));
        Assert.Equal((3, 0, ConnectionState.Open), (looks, messages.Count, c.State));
        Assert.Equal(1, server.Connections);
    }

    // ---------------------------------------------------------------- cells

    [Fact]
    public async Task Cells_come_back_as_their_own_types_and_null_is_not_empty()
    {
        (string, string, byte[]?)[] cells =
        [
            ("b", "0004", [1]), ("ti", "0014", [0xff]), ("si", "0013", [0xff, 0xfe]), ("i", "0009", I32(-5)), ("bi", "0002", [0, 0, 0, 0, 0, 0, 1, 0]), ("f", "0008", [0x3f, 0x80, 0, 0]),
            ("d", "0007", [0x3f, 0xf0, 0, 0, 0, 0, 0, 0]), ("t", "000d", "hé"u8.ToArray()), ("bl", "0003", [1, 2]), ("u", "000c", Guid.Parse("123e4567-e89b-12d3-a456-426614174000").ToByteArray(true)),
            ("ts", "000b", [0, 0, 0, 0, 0, 0, 0, 1]), ("dt", "0011", [0x80, 0, 0, 1]), ("tm", "0012", [0, 0, 0, 0, 0, 0, 0, 5]), ("dec", "0006", [0, 0, 0, 2, 0x04, 0xd2]), ("vi", "000e", [0x7f]),
            ("ip", "0010", [192, 0, 2, 1]), ("l", "00200009", [0, 0, 0, 1, 0, 0, 0, 4, 0, 0, 0, 9]), ("no", "0009", null), ("et", "000d", []), ("ev", "000e", []),
        ];
        await using var server = new FakeCassandraServer { Respond = async (q, peer) => { if (q.Text != "SELECT *\n") return false; await peer.RowsAsync([.. cells.Select(x => (x.Item1, x.Item2))], [[.. cells.Select(x => x.Item3)]]); return true; } };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        await using var r = (CassandraDataReader)await Command(c, "SELECT *").ExecuteReaderAsync(Bound());
        Assert.True(await r.ReadAsync(Bound()));
        Assert.Equal([true, (sbyte)-1, (short)-2, -5, 256L, 1f, 1d, "hé", new byte[] { 1, 2 }, Guid.Parse("123e4567-e89b-12d3-a456-426614174000"), DateTimeOffset.UnixEpoch.AddMilliseconds(1),
            new DateOnly(1970, 1, 2), "00:00:00.000000005", "12.34", "127", "192.0.2.1", "[9]", DBNull.Value, "", ""], Enumerable.Range(0, r.FieldCount).Select(r.GetValue));
        Assert.Equal(["boolean", "tinyint", "smallint", "int", "bigint", "float", "double", "text", "blob", "uuid", "timestamp", "date", "time", "decimal", "varint", "inet", "list<int>", "int", "text", "varint"],
            Enumerable.Range(0, r.FieldCount).Select(r.GetDataTypeName));
        Assert.Equal((null, "", "12.34", "0x0102"), (r.Text(17), r.Text(19), r.Text(13), r.Text(8)));
        using (var s = r.GetStream(8)) Assert.Equal([1, 2], new BinaryReader(s).ReadBytes(10));
        Assert.Throws<InvalidCastException>(() => r.GetInt32(17));
        Assert.Throws<InvalidCastException>(() => r.GetInt64(3));
        // What the provider hands on: the shapes of the Arrow columns, and ADO.NET's description.
        var shapes = r.Shapes();
        Assert.Equal([typeof(decimal), typeof(decimal)], new[] { shapes[13]!.Clr, shapes[14]!.Clr });
        Assert.Equal((typeof(string), ColumnHint.LargeText, "list<int>"), (shapes[16]!.Clr, shapes[16]!.Hint, shapes[16]!.TypeName));
        Assert.Equal((typeof(string), ColumnHint.Default), (shapes[12]!.Clr, shapes[12]!.Hint));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(1), shapes[10]!.ReadOffset!(r, 10));
        Assert.Equal(("ks", "t", "b", "boolean", typeof(bool), 0), (r.Schema[0].BaseCatalogName, r.Schema[0].BaseTableName, r.Schema[0].ColumnName, r.Schema[0].DataTypeName, r.Schema[0].DataType, r.Schema[0].ColumnOrdinal));
        Assert.Same(r.Schema, await r.GetColumnSchemaAsync(Bound()));
    }

    /// <summary>A column sent as numbers or dates has no place for these cells: the result ends with a way to see them, never with a wrong value.</summary>
    [Theory]
    [InlineData("0009", "", "The column \"V\" holds an empty value (no bytes, but not null), which a column of type int cannot show. Select it as intAsBlob(\"V\") to see it.")]
    [InlineData("000b", "", "The column \"V\" holds an empty value (no bytes, but not null), which a column of type timestamp cannot show. Select it as timestampAsBlob(\"V\") to see it.")]
    [InlineData("000b", "7fffffffffffffff", "The column \"V\" holds a timestamp outside the years 1 to 9999, which Querithm cannot show as one. Select it as toUnixTimestamp(\"V\") to see it.")]
    [InlineData("000d", "c080", "The column \"V\" cannot be shown: it holds text that is not valid UTF-8. Select it as textAsBlob(\"V\") to see it.")]
    [InlineData("0012", "7fffffffffffffff", "The column \"V\" cannot be shown: it holds a time outside one day. Select it as timeAsBlob(\"V\") to see it.")]
    [InlineData("0011", "00000000", "The column \"V\" holds a date outside the years 1 to 9999, which Querithm cannot show as one. Select it as CAST(\"V\" AS text) to see it.")]
    public async Task A_cell_its_column_cannot_show_ends_the_result_and_keeps_the_connection(string type, string cell, string message)
    {
        await using var server = new FakeCassandraServer { Respond = async (q, peer) => { if (q.Text != "SELECT v\n") return false; await peer.RowsAsync([("V", type)], [[Convert.FromHexString(cell)]]); return true; } };
        var (c, _) = await OpenAsync(server);
        await using var _c = c;
        var ex = await Assert.ThrowsAsync<CassandraValueException>(() => ReadAsync(Command(c, "SELECT v")));
        Assert.Equal(message, ex.Message);
        Assert.Equal(ConnectionState.Open, c.State);
    }

    // ---------------------------------------------------------------- settings

    static Profile Profile(Func<Profile, Profile>? with = null) => (with ?? (p => p))(new Profile { Id = "p", Name = "p", Engine = Engine.ClickHouse, Host = "db.example.com", Auth = AuthKind.Password, Username = "u" });

    [Fact]
    public void A_profile_becomes_settings()
    {
        var s = CassandraConnections.SettingsOf(Profile(p => p with { DatabaseDefault = "ks", TimeoutS = 3 }), "pw", null);
        Assert.Equal(("db.example.com", 9042, true, CertificateRule.ChainAndName, null), (s.Endpoint.Host, s.Endpoint.Port, s.Endpoint.Tls, s.Endpoint.Rule, s.Endpoint.Dial));
        Assert.Equal(("u", "pw", "ks", TimeSpan.FromSeconds(3), CqlConsistency.LocalOne), (s.Username, s.Password, s.Keyspace, s.ConnectTimeout, s.Consistency));
        Assert.Equal("other", CassandraConnections.SettingsOf(Profile(p => p with { DatabaseDefault = "ks" }), null, "other").Keyspace);
        Assert.All(CassandraConnections.ConsistencyNames, name =>
            Assert.Equal(name, CqlConsistencies.NameOf(CassandraConnections.SettingsOf(Profile(p => p with { Options = new() { ["cassandraConsistency"] = name } }), null, null).Consistency)));
        Assert.Throws<InvalidOperationException>(() => CassandraConnections.SettingsOf(Profile(p => p with { Options = new() { ["cassandraConsistency"] = "SOME" } }), null, null));
    }

    [Fact]
    public void A_profile_that_cannot_work_is_refused_with_the_reason()
    {
        Assert.Null(CassandraConnections.Validate(Profile()));
        Assert.All(new[] { TlsMode.Default, TlsMode.Strict, TlsMode.VerifyFull, TlsMode.VerifyCa, TlsMode.Require, TlsMode.Disable }, m => Assert.Null(CassandraConnections.Validate(Profile(p => p with { TlsMode = m }))));
        Assert.Equal("There is no \"prefer TLS\" for Cassandra: choose Verify full, Verify CA, Require or Disable.", CassandraConnections.Validate(Profile(p => p with { TlsMode = TlsMode.Prefer })));
        Assert.Equal("Querithm connects to one node. Enter one address.", CassandraConnections.Validate(Profile(p => p with { Host = "a, b" })));
        Assert.Equal("Querithm connects to one node. Enter one address.", CassandraConnections.Validate(Profile(p => p with { Host = "a;b" })));
        Assert.NotNull(CassandraConnections.Validate(Profile(p => p with { TrustCert = true })));
        Assert.NotNull(CassandraConnections.Validate(Profile(p => p with { Location = LocationKind.File })));
    }

    [Fact]
    public void Connection_strings_are_read_and_written_with_the_drivers_keys()
    {
        const string text = "Contact Points=a.example.com, b.example.com;Port=9142;Default Keyspace=ks;Username=me;Password=p;Cluster Name=c;Fetch Size=9";
        var r = CassandraConnections.ParseConnectionString(text, Profile());
        Assert.Equal(("a.example.com", 9142, "ks", "me", "p"), (r.Profile.Host, r.Profile.Port, r.Profile.DatabaseDefault, r.Profile.Username, r.Secret));
        Assert.Equal(["Fetch Size"], r.Unknown);
        Assert.Equal(["Cluster Name"], r.NotApplied);
        Assert.Equal(["Querithm connects to one node: a.example.com is used, and not b.example.com."], r.Notes);
        Assert.Equal(["Port (invalid value)"], CassandraConnections.ParseConnectionString("Contact Points=a;Port=99999", Profile()).Unknown);
        // A contact point is a name or an address: a password in front of it must not become the host, which is saved in plain text.
        foreach (var point in new[] { "cassandra://u:Hunter2!@h1", "u:Hunter2!@h1", "cassandra://u:Hunter2!@h1/ks?x=1", "cassandra://u:Hun@Hunter2!@h1" })
        {
            var pasted = CassandraConnections.ParseConnectionString($"Contact Points={point},u:Hunter3!@h2;Username=ann", Profile());
            Assert.Equal(("h1", "ann", (string?)null), (pasted.Profile.Host, pasted.Profile.Username, pasted.Secret));
            Assert.DoesNotContain("Hunter", System.Text.Json.JsonSerializer.Serialize(pasted), StringComparison.Ordinal);
            Assert.Contains("only the host was taken", pasted.Notes[^1]);
        }
        Assert.Equal(1, CassandraConnections.Affinity(ConnectionStringKeywords.Tokenize(text)).Distinctive);
        Assert.Equal(0, CassandraConnections.Affinity(ConnectionStringKeywords.Tokenize("Server=a;Port=9042;Username=u;Password=p")).Distinctive);
        Assert.DoesNotContain("secret", CassandraConnections.ConnectionString(Profile(), null, "ks"));
        var back = CassandraConnections.ParseConnectionString(CassandraConnections.ConnectionString(Profile(p => p with { Port = 1 }), "se;cret", "k s"), Profile(p => p with { Host = null, Username = null }));
        Assert.Equal(("db.example.com", 1, "u", "k s", "se;cret"), (back.Profile.Host, back.Profile.Port, back.Profile.Username, back.Profile.DatabaseDefault, back.Secret));
        // A connection without a sign-in comes back as one, and says so.
        var unsigned = CassandraConnections.ConnectionString(Profile(p => p with { Auth = AuthKind.None }), null, "ks");
        var none = CassandraConnections.ParseConnectionString(unsigned, Profile(p => p with { Id = "" }));
        Assert.Equal(AuthKind.None, none.Profile.Auth);
        Assert.Contains("the sign-in is set to None", Assert.Single(none.Notes));
        // A saved connection keeps its own: a new host pasted into it must not have the next save delete its password.
        var kept = CassandraConnections.ParseConnectionString(unsigned, Profile(p => p with { Id = "p1", Username = "ann" }));
        Assert.Equal((AuthKind.Password, "ann"), (kept.Profile.Auth, kept.Profile.Username));
        Assert.Empty(kept.Notes);
        Assert.Equal(AuthKind.Password, back.Profile.Auth);
    }

    [Fact]
    public void Another_product_is_named_and_an_old_cassandra_refused()
    {
        CassandraProduct Of(string version, string host = "h", string? supported = null, string value = "", params (string, string?)[] local) => CassandraProduct.Detect(host,
            supported == null ? [] : new Dictionary<string, string[]> { [supported] = [value] }, local.Append(("release_version", version)).ToDictionary(x => x.Item1, x => x.Item2));
        Assert.Equal(("Apache Cassandra", null, null), (Of("5.0.9").Name, Of("5.0.9").Notice, Of("4.0.0").Refusal));
        Assert.Equal("This server runs Cassandra 3.11.17. Querithm connects to Cassandra 4.0 and later.", Of("3.11.17").Refusal);
        Assert.Null(Of("").Refusal);
        Assert.Equal((5, 1), Of("5.1-SNAPSHOT").Number);
        var scylla = Of("3.0.8", supported: "SCYLLA_SHARD", value: "0");
        Assert.Equal(("ScyllaDB", null, "This server is ScyllaDB. Querithm is tested with Apache Cassandra only, so some things may not work here."), (scylla.Name, scylla.Refusal, scylla.Notice));
        Assert.Equal("DataStax Astra DB", Of("4.0.0", supported: "PRODUCT_TYPE", value: "DATASTAX_APOLLO").Name);
        Assert.Equal("DataStax Enterprise", Of("4.0.0", local: ("dse_version", "6.8.0")).Name);
        Assert.Equal("Amazon Keyspaces", Of("3.11.2", host: "cassandra.eu-west-1.amazonaws.com").Name);
        Assert.Equal("Azure Cosmos DB for Apache Cassandra", Of("3.11.0", host: "x.cassandra.cosmos.azure.com").Name);
    }
}
