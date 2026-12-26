using System.Diagnostics;
using Apache.Arrow;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Providers.ClickHouse;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5 against the pinned ClickHouse 26.8 fixture (QUERITHM_IT=1): HTTPS with the certificate checked, typed parameters,
/// every value family through the Arrow encoder (typed or as exact text), cancel by query id on the server, an error after
/// rows started, the session refusals, metadata, plans and the read-only user.
/// </summary>
[Collection("clickhouse")]
public sealed class ClickHouseIntegrationTests
{
    static string Text(RecordBatch b, string name, int row = 0) => ((StringArray)b.Column(b.Schema.GetFieldIndex(name))).GetString(row);
    static IArrowArray Col(RecordBatch b, string name) => b.Column(b.Schema.GetFieldIndex(name));

    // ---- connecting ----

    [IntegrationFact]
    public async Task Https_verify_full_trusts_the_ca_file_and_reports_the_version()
    {
        await using var h = new TestClickHouse.Host();
        var p = await h.Rpc.ProfileSave(await TestClickHouse.HttpsAsync());
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = p, Secret = TestClickHouse.Password() });
        Assert.True(test.Ok, test.Error);
        Assert.StartsWith("ClickHouse 26.8", test.ServerVersion);
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestClickHouse.Password() })).SessionId;
        var caps = await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid });
        Assert.Equal("ClickHouse", caps.Product?.Name);
        Assert.Equal(26, caps.MajorVersion);
        Assert.Equal(NamespaceModel.Databases, caps.Namespaces);
        Assert.True(caps.EstimatedPlan.Available);
        Assert.False(caps.ActualPlan.Available);
        Assert.Equal(ClickHousePlans.NoActualPlan, caps.ActualPlan.Reason);
        foreach (var (cap, reason) in new[]
                 {
                     (caps.Transactions, "Transactions are not available"), (caps.DataEdit, "sorting key"), (caps.Import, "block by block"),
                     (caps.SchemaCompare, "Schema compare"), (caps.DataCompare, "Data compare"),
                 })
        {
            Assert.False(cap.Available);
            Assert.Contains(reason, cap.Reason);
        }
        Assert.True(caps.ChangeDatabase.Available);
        Assert.True(caps.References.Available); // find usages and rename (D5)
        Assert.True(caps.Monitor.Available); // the panes ClickHouse has no data for degrade with their reasons (ClickHouseMonitorTests)
    }

    [IntegrationFact]
    public async Task Https_without_the_ca_file_is_refused_as_an_untrusted_certificate_and_require_connects()
    {
        await using var h = new TestClickHouse.Host();
        var strict = await TestClickHouse.HttpsAsync() with { CaPath = null };
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = await h.Rpc.ProfileSave(strict), Secret = TestClickHouse.Password() });
        Assert.False(test.Ok);
        Assert.NotNull(test.UntrustedCertificate);
        Assert.Equal(TlsCertReason.UntrustedRoot, test.UntrustedCertificate!.Reason);
        Assert.True(test.UntrustedCertificate.SupportsCaPath);
        var require = await h.Rpc.ProfileSave(strict with { Name = "ch-require", TlsMode = TlsMode.Require });
        var ok = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = require, Secret = TestClickHouse.Password() });
        Assert.True(ok.Ok, ok.Error);
    }

    [IntegrationFact]
    public async Task Verify_full_checks_the_name_the_certificate_was_issued_for()
    {
        await using var h = new TestClickHouse.Host();
        // "127.0.0.2" reaches nothing; the name check runs on the handshake with the CA trusted: a certificate for
        // localhost / clickhouse / 127.0.0.1 dialled as another name is refused. The provider is asked directly (the routed
        // form keeps the real name while the socket goes elsewhere, exactly what a tunnel does).
        var provider = new ClickHouseProvider();
        var wrongName = (await TestClickHouse.HttpsAsync()) with { Host = "wrong.example" };
        var (routed, _) = provider.RouteThrough(wrongName, TestClickHouse.Address, TestClickHouse.HttpsPort);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => provider.OpenAsync(routed, TestClickHouse.Password(), null, null, CancellationToken.None));
        Assert.Equal(TlsCertReason.NameMismatch, provider.ClassifyTlsCertificateError(ex, wrongName)?.Reason);
        // The same through the "tunnel" under the name the bastion uses (in the certificate): accepted.
        var bastionName = (await TestClickHouse.HttpsAsync()) with { Host = "clickhouse", Port = 8443 };
        var (viaForward, _) = provider.RouteThrough(bastionName, TestClickHouse.Address, TestClickHouse.HttpsPort);
        await using var c = await provider.OpenAsync(viaForward, TestClickHouse.Password(), null, null, CancellationToken.None);
        Assert.StartsWith("ClickHouse 26.8", provider.ServerVersion(c));
    }

    [IntegrationFact]
    public async Task A_wrong_password_says_sign_in_failed()
    {
        await using var h = new TestClickHouse.Host();
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = await h.Rpc.ProfileSave(TestClickHouse.Http()), Secret = "not-the-password" });
        Assert.False(test.Ok);
        Assert.Contains("Sign-in failed", test.Error);
    }

    // ---- values ----

    [IntegrationFact]
    public async Task Every_value_family_arrives_typed_or_as_exact_text()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, """
            SELECT toUInt8(255) u8, toUInt16(65535) u16, toUInt32(4294967295) u32, toUInt64(18446744073709551615) u64,
                   toInt64(-9223372036854775808) i64, toUInt128('340282366920938463463374607431768211455') u128,
                   toInt256('-57896044618658097711785492504343953926634992332820282019728792003956564819968') i256,
                   toDecimal32('1.50', 2) d32, toDecimal64('-12345678901234.5678', 4) d64,
                   toDecimal128('12345678901234567890123456789.123456789', 9) d128,
                   toDecimal256('1234567890123456789012345678901234567890.12345678901234567890', 20) d256,
                   toDateTime64('2026-12-08 01:02:03.123456', 6, 'UTC') dt64_6, toDateTime64('2026-12-08 01:02:03.1234567', 7, 'UTC') dt64_7,
                   toDateTime64('2026-12-08 01:02:03.123456789', 9, 'UTC') dt64_9, toDateTime('2026-12-08 06:00:00', 'Asia/Dhaka') dt_zone,
                   toDate32('1900-01-01') d32d, toDate('2026-01-01') dd,
                   CAST(NULL AS Nullable(Int32)) ni, CAST(7 AS Nullable(Int32)) nn,
                   [1, NULL, 3]::Array(Nullable(Int32)) arr, tuple(1, 'a''b')::Tuple(a Int32, b String) tup,
                   map('k', toUInt64(18446744073709551615)) mp, [[1, 2], [3]]::Array(Array(UInt8)) nested,
                   [toDecimal128('0.000000000000000000000000000001', 30)] deep_dec,
                   toLowCardinality('lc') lc, CAST('b' AS Enum8('a' = 1, 'b' = 2)) e8, toUUID('6a546b17-eb49-4b75-a758-7648bb97d739') uuid,
                   toIPv4('1.2.3.4') ip4, toIPv6('::1') ip6, toFixedString('ab', 3) fs, true b, nan nanv, -inf ninf, toFloat32(0.1) f32,
                   '{"a":1}'::JSON js, (1.5, 2.5)::Point pt
            SETTINGS enable_json_type = 1
            """);
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        var b = Assert.Single(run.Batches).Batch;
        var cols = run.Sets.Single().Schema.ToDictionary(c => c.Name);
        Assert.Equal((byte)255, ((UInt8Array)Col(b, "u8")).GetValue(0));
        Assert.Equal("65535", Text(b, "u16"));
        Assert.Equal(4294967295L, ((Int64Array)Col(b, "u32")).GetValue(0));
        Assert.Equal("18446744073709551615", Text(b, "u64"));
        Assert.Equal(long.MinValue, ((Int64Array)Col(b, "i64")).GetValue(0));
        Assert.Equal("340282366920938463463374607431768211455", Text(b, "u128"));
        Assert.Equal("-57896044618658097711785492504343953926634992332820282019728792003956564819968", Text(b, "i256"));
        foreach (var numeric in new[] { "u16", "u64", "u128", "i256", "d256" })
            Assert.Equal("1", b.Schema.GetFieldByName(numeric).Metadata["q:numeric"]);
        Assert.Equal("decimal128(9,2)", cols["d32"].ArrowType);
        Assert.Equal(1.50m, ((Decimal128Array)Col(b, "d32")).GetValue(0));
        Assert.Equal("decimal128(18,4)", cols["d64"].ArrowType);
        Assert.Equal(-12345678901234.5678m, ((Decimal128Array)Col(b, "d64")).GetValue(0));
        Assert.Equal("decimal128(38,9)", cols["d128"].ArrowType);
        Assert.Equal("12345678901234567890123456789.123456789", ((Decimal128Array)Col(b, "d128")).GetString(0));
        Assert.Equal("1234567890123456789012345678901234567890.12345678901234567890", Text(b, "d256"));
        Assert.Equal("timestamp[us,UTC]", cols["dt64_6"].ArrowType);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 1, 2, 3, TimeSpan.Zero).AddTicks(1234560), ((TimestampArray)Col(b, "dt64_6")).GetTimestamp(0));
        Assert.Equal("2026-12-08 01:02:03.1234567 +00:00", Text(b, "dt64_7"));
        // The driver reads 100 ns ticks, so the result ran again with this column as ClickHouse's text: every digit (§16).
        Assert.Equal("2026-12-08 01:02:03.123456789", Text(b, "dt64_9"));
        // DateTime is an instant: 06:00 in Dhaka is 00:00 UTC, and the zone's offset travels beside it.
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero), ((TimestampArray)Col(b, "dt_zone")).GetTimestamp(0));
        Assert.NotNull(cols["dt_zone"].OffsetColumn);
        Assert.Equal((short)360, ((Int16Array)Col(b, cols["dt_zone"].OffsetColumn!)).GetValue(0));
        Assert.Equal(new DateOnly(1900, 1, 1), DateOnly.FromDateTime(((Date32Array)Col(b, "d32d")).GetDateTime(0)!.Value));
        Assert.True(Col(b, "ni").IsNull(0));
        Assert.True(cols["ni"].Nullable);
        Assert.Equal(7, ((Int32Array)Col(b, "nn")).GetValue(0));
        Assert.Equal("[1, NULL, 3]", Text(b, "arr"));
        Assert.Equal("(1, 'a\\'b')", Text(b, "tup"));
        Assert.Equal("{'k': 18446744073709551615}", Text(b, "mp"));
        Assert.Equal("[[1, 2], [3]]", Text(b, "nested"));
        Assert.Equal("[0.000000000000000000000000000001]", Text(b, "deep_dec"));
        Assert.Equal("lc", Text(b, "lc"));
        Assert.Equal("b", Text(b, "e8"));
        Assert.Equal("6a546b17-eb49-4b75-a758-7648bb97d739", Text(b, "uuid"));
        Assert.Equal("1.2.3.4", Text(b, "ip4"));
        Assert.Equal("::1", Text(b, "ip6"));
        Assert.Equal("ab\0", Text(b, "fs"));
        Assert.True(((BooleanArray)Col(b, "b")).GetValue(0));
        Assert.True(double.IsNaN(((DoubleArray)Col(b, "nanv")).GetValue(0)!.Value));
        Assert.Equal(double.NegativeInfinity, ((DoubleArray)Col(b, "ninf")).GetValue(0));
        Assert.Equal(0.1f, ((FloatArray)Col(b, "f32")).GetValue(0));
        Assert.Equal("{\"a\":1}", Text(b, "js"));
        Assert.Equal("(1.5, 2.5)", Text(b, "pt"));
    }

    /// <summary>
    /// Lead review: no silent data loss. A String is bytes: a value that is not UTF-8 arrives as a blob (hex, storage class 4)
    /// and one that is arrives as text; inside an array, map or tuple its bytes are written as <c>\xHH</c> in the literal. A
    /// DateTime64(8–9) / Time64(8–9) keeps every digit (the driver reads 100 ns ticks, so such a result runs again with those
    /// columns as ClickHouse's own text), and its column still says its type.
    /// </summary>
    [IntegrationFact]
    public async Task Strings_that_are_not_utf8_and_nanosecond_times_arrive_exactly()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, """
            SELECT unhex('ff41') AS bad, 'héllo' AS ok, CAST(unhex('c3') AS Nullable(String)) AS nbad, CAST(NULL AS Nullable(String)) AS nul,
                   toFixedString(unhex('ff'), 2) AS fbad, toLowCardinality(unhex('fe')) AS lcbad,
                   [unhex('ff'), 'x']::Array(String) AS arr, map(unhex('fe'), 'v') AS mp, tuple(unhex('ff'), 1) AS tup, [1, 255]::Array(UInt8) AS u8,
                   toDateTime64('2026-12-08 01:02:03.123456789', 9, 'UTC') AS d9, toDateTime64('2026-12-08 01:02:03.12345678', 8, 'Asia/Dhaka') AS d8,
                   [toDateTime64('2026-12-08 01:02:03.123456789', 9, 'UTC')] AS a9, CAST(NULL AS Nullable(DateTime64(9, 'UTC'))) AS n9,
                   toDateTime64('2026-12-08 01:02:03.1234567', 7, 'UTC') AS d7
            """);
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        var b = Assert.Single(run.Batches).Batch;
        var cols = run.Sets.Single().Schema.ToDictionary(c => c.Name);
        byte Class(string name) => ((UInt8Array)Col(b, cols[name].ClassColumn!)).GetValue(0)!.Value;
        Assert.Equal("ff41", Text(b, "bad"));
        Assert.Equal((byte)StorageClass.Blob, Class("bad"));
        Assert.Equal("héllo", Text(b, "ok"));
        Assert.Equal((byte)StorageClass.Text, Class("ok"));
        Assert.Equal("c3", Text(b, "nbad"));
        Assert.Equal((byte)StorageClass.Blob, Class("nbad"));
        Assert.True(Col(b, "nul").IsNull(0));
        Assert.Equal("ff00", Text(b, "fbad"));
        Assert.Equal("fe", Text(b, "lcbad"));
        Assert.Equal("['\\xFF', 'x']", Text(b, "arr"));
        Assert.Equal("{'\\xFE': 'v'}", Text(b, "mp"));
        Assert.Equal("('\\xFF', 1)", Text(b, "tup"));
        Assert.Equal("[1, 255]", Text(b, "u8"));
        Assert.Equal("2026-12-08 01:02:03.123456789", Text(b, "d9"));
        Assert.Equal("DateTime64(9, 'UTC')", cols["d9"].TypeName);
        Assert.Equal("2026-12-08 01:02:03.12345678", Text(b, "d8"));
        Assert.Equal("['2026-12-08 01:02:03.123456789']", Text(b, "a9"));
        Assert.True(Col(b, "n9").IsNull(0));
        // Seven digits are exact through the driver: that column is not run again as text.
        Assert.Equal("2026-12-08 01:02:03.1234567 +00:00", Text(b, "d7"));
    }

    /// <summary>
    /// Lead review 2: a nanosecond time held in a Dynamic value or a typed JSON path keeps every digit. JSON travels as its
    /// text (the server's output_format_binary_write_json_as_string) for a user who may send settings, and runs again as
    /// toString for a readonly = 1 user; a Dynamic column runs again as toString (the header cannot say what it holds).
    /// </summary>
    [IntegrationTheory]
    [InlineData(TestClickHouse.Admin)]
    [InlineData(TestClickHouse.ReadOnly)]
    public async Task Nanosecond_times_inside_dynamic_and_json_values_keep_every_digit(string user)
    {
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_ns_dyn SYNC");
        await TestClickHouse.ExecAsync("CREATE TABLE querithm.ch_ns_dyn (id UInt8, j JSON(t DateTime64(9, 'UTC')), d Dynamic, a Array(Dynamic)) ENGINE = MergeTree ORDER BY id");
        await TestClickHouse.ExecAsync("""
            INSERT INTO querithm.ch_ns_dyn SELECT 1, '{"t":"2026-12-08 01:02:03.123456789","n":5}',
                   toDateTime64('2026-12-08 01:02:03.123456789', 9, 'UTC')::Dynamic, [toDateTime64('2026-12-08 01:02:03.987654321', 9, 'UTC')::Dynamic, 7::Dynamic]
            """);
        await TestClickHouse.ExecAsync("""INSERT INTO querithm.ch_ns_dyn SELECT 2, '{"t":"2026-12-08 01:02:03.000000001"}', 42::Dynamic, [8::Dynamic]""");
        // Review: a NULL in a Dynamic stays NULL (toString would make it '').
        await TestClickHouse.ExecAsync("""INSERT INTO querithm.ch_ns_dyn SELECT 3, '{"t":"2026-12-08 01:02:03.5"}', NULL, [9::Dynamic]""");
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http(user));
        var run = await h.RunAsync(sid, "SELECT id, j, d, a FROM querithm.ch_ns_dyn ORDER BY id");
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        var b = Assert.Single(run.Batches).Batch;
        var cols = run.Sets.Single().Schema.ToDictionary(c => c.Name);
        Assert.Contains("2026-12-08 01:02:03.123456789", Text(b, "j", 0));
        Assert.Contains("2026-12-08 01:02:03.000000001", Text(b, "j", 1));
        Assert.Equal("2026-12-08 01:02:03.123456789", Text(b, "d", 0));
        Assert.Equal("42", Text(b, "d", 1));
        Assert.True(Col(b, "d").IsNull(2));
        // Review: a FROM-first statement is wrapped too (it was refused).
        var fromFirst = await h.RunAsync(sid, "FROM querithm.ch_ns_dyn SELECT d ORDER BY id");
        Assert.True(fromFirst.Done.State == ExecState.Done, fromFirst.Why);
        Assert.Equal("2026-12-08 01:02:03.123456789", Text(Assert.Single(fromFirst.Batches).Batch, "d", 0));
        Assert.Contains("2026-12-08 01:02:03.987654321", Text(b, "a", 0));
        Assert.Equal("Dynamic", cols["d"].TypeName);
        Assert.StartsWith("JSON", cols["j"].TypeName, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationFact]
    public async Task A_nanosecond_time_in_a_statement_that_cannot_be_wrapped_is_refused_with_how_to_see_it()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        // Two result columns of one name (the same unnamed expression twice): SELECT * over it is ambiguous, so the run is
        // refused rather than shown with 7 digits.
        var run = await h.RunAsync(sid, "SELECT toDateTime64('2026-12-08 01:02:03.123456789', 9, 'UTC'), toDateTime64('2026-12-08 01:02:03.123456789', 9, 'UTC')");
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.Contains("toString(", run.Done.Error?.Message);
        Assert.Contains("9", run.Done.Error?.Message);
    }

    [IntegrationFact]
    public async Task A_type_the_driver_cannot_read_says_how_to_see_it()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, "SELECT toIntervalDay(3) AS iv");
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.Contains("toString(column)", run.Done.Error?.Message);
        var next = await h.RunAsync(sid, "SELECT toString(toIntervalDay(3)) AS iv");
        Assert.True(next.Done.State == ExecState.Done, next.Why);
        Assert.Equal("3", Text(next.Batches.Single().Batch, "iv"));
    }

    [IntegrationFact]
    public async Task Parameters_travel_typed_by_their_placeholder_and_never_as_sql()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, "SELECT {a:UInt64} + 1 AS a, {s:String} AS s, {d:DateTime64(3, 'UTC')} AS d, {n:Nullable(Int32)} AS n", new ExecuteOptions
        {
            Parameters =
            [
                new QueryParameter { Name = "a", Value = "41" },
                new QueryParameter { Name = "s", Value = "x'); DROP TABLE t; -- \\ \t" },
                new QueryParameter { Name = "d", Value = "2026-12-08 01:02:03.456" },
                new QueryParameter { Name = "n", IsNull = true },
            ],
        });
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        var b = run.Batches.Single().Batch;
        Assert.Equal("42", Text(b, "a"));
        Assert.Equal("x'); DROP TABLE t; -- \\ \t", Text(b, "s"));
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 1, 2, 3, 456, TimeSpan.Zero), ((TimestampArray)Col(b, "d")).GetTimestamp(0));
        Assert.True(Col(b, "n").IsNull(0));
    }

    // ---- streaming, cancel and failures ----

    [IntegrationFact]
    public async Task Rows_stream_before_the_query_ends_and_the_row_limit_stops_it_on_the_server()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, "SELECT number FROM system.numbers SETTINGS max_block_size = 8192", new ExecuteOptions { MaxRows = 50_000 });
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        Assert.Equal(50_000, run.Batches.Sum(x => x.Batch.Length));
        Assert.True(run.Done.Truncated);
        // An endless read ended: nothing of ours is left running on the server.
        await WaitGoneAsync("SELECT number FROM system.numbers");
    }

    [IntegrationFact]
    public async Task Cancel_ends_the_run_at_once_and_kills_exactly_that_query_on_the_server()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        const string heavy = "SELECT sum(cityHash64(number)) FROM numbers(100000000000)";
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = heavy });
        await WaitRunningAsync(heavy);
        var queryId = Convert.ToString(await TestClickHouse.ScalarAsync($"SELECT query_id FROM system.processes WHERE query = '{heavy}' LIMIT 1"));
        Assert.StartsWith("querithm-", queryId);
        var sw = Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!, 30_000);
        Assert.Equal(ExecState.Cancelled, done.State);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"cancel took {sw.Elapsed}");
        await WaitGoneAsync(heavy);
        var next = await h.RunAsync(sid, "SELECT 1 AS one");
        Assert.True(next.Done.State == ExecState.Done, next.Why);
    }

    /// <summary>A result run again for its nanosecond column runs under a new query id: Cancel kills that one, at once.</summary>
    [IntegrationFact]
    public async Task Cancel_of_a_result_run_again_as_text_kills_the_second_query()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        const string endless = "SELECT now64(9) AS t, number FROM system.numbers";
        const string wrapped = "SELECT * REPLACE (toString(`t`) AS `t`) FROM (\n" + endless + "\n)";
        // Without a row limit: the default one ends the run by itself after 50,000 rows, on a quick server before the Cancel (CI, 2026-12-25).
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = endless, Options = new ExecuteOptions { MaxRows = 0 } });
        await WaitRunningAsync(wrapped);
        await WaitGoneAsync(endless, 3_000); // the first run, closed before its first row, is killed on the server
        var sw = Stopwatch.StartNew();
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        var done = await h.Notifier.WaitDone(r.ExecutionId!, 30_000);
        Assert.True(done.State == ExecState.Cancelled, $"{done.State}, truncated {done.Truncated}: {done.Error?.Message}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"cancel took {sw.Elapsed}");
        await WaitGoneAsync(wrapped);
        var next = await h.RunAsync(sid, "SELECT 'x' AS one");
        Assert.True(next.Done.State == ExecState.Done, next.Why);
    }

    [IntegrationFact]
    public async Task An_error_after_rows_started_fails_the_run_with_the_servers_message()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        // 20 MB of rows before the error, so the server has sent its status line and rows already.
        var run = await h.RunAsync(sid, "SELECT randomString(1000) AS s, throwIf(number = 20000, 'boom at row 20000') AS t FROM numbers(40000) SETTINGS max_block_size = 100, max_threads = 1");
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.Contains("boom at row 20000", run.Done.Error?.Message);
        Assert.Equal(395, run.Done.Error?.Number);
        Assert.True(run.Batches.Sum(x => x.Batch.Length) > 0, "rows before the error were streamed");
        var next = await h.RunAsync(sid, "SELECT 1 AS one");
        Assert.True(next.Done.State == ExecState.Done, next.Why);
    }

    [IntegrationFact]
    public async Task A_syntax_error_names_its_line()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, "SELECT 1\nFROM system.one\nWHERE (((");
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.True(run.Done.Error?.Message.Contains("Syntax error", StringComparison.Ordinal) == true, run.Why);
        Assert.Equal(3, run.Done.Error?.Line);
    }

    // ---- session refusals and scripts ----

    [IntegrationFact]
    public async Task Session_statements_are_refused_with_the_reason_before_anything_runs()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        foreach (var (sql, reason) in new[]
                 {
                     ("SET max_threads = 1", "keeps no session"), ("USE system", "Pick the database in the toolbar"), ("BEGIN TRANSACTION", "Transactions are not available"),
                     ("CREATE TEMPORARY TABLE t (x Int32)", "temporary table"), ("SELECT 1 FORMAT JSON", "FORMAT is not available"),
                     ("SELECT 1 INTO OUTFILE 'x.csv'", "INTO OUTFILE"),
                 })
        {
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql }));
            Assert.Equal("refused", ex.Code);
            Assert.Contains(reason, ex.Message);
        }
        var tx = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.TxBegin(new SessionRef { SessionId = sid }));
        Assert.Contains("Transactions are not available", tx.Message);
    }

    [IntegrationFact]
    public async Task A_script_runs_one_statement_per_request_and_the_database_switch_holds()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, "SELECT 1 AS a;\nSELECT 'x;y' AS b; -- ; in a comment\nSELECT currentDatabase() AS db");
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        Assert.Equal(3, run.Sets.Count);
        Assert.Equal("querithm", Text(run.Batches.Single(x => x.Result == 2).Batch, "db"));
        await h.Rpc.SessionChangeDatabase(new ChangeDatabaseParams { SessionId = sid, Database = "system" });
        var after = await h.RunAsync(sid, "SELECT currentDatabase() AS db");
        Assert.Equal("system", Text(after.Batches.Single().Batch, "db"));
        await Assert.ThrowsAnyAsync<Exception>(() => h.Rpc.SessionChangeDatabase(new ChangeDatabaseParams { SessionId = sid, Database = "no_such_db" }));
    }

    /// <summary>
    /// What the lexers take for the rows of an INSERT (ARCHITECTURE §9) is data to the server: behind a SELECT that reads them through
    /// <c>input('…')</c>, and behind a format whose name is quoted. The statement below the rows runs on its own.
    /// </summary>
    [IntegrationTheory]
    [InlineData("INSERT INTO {0} SELECT concat(a, '!') FROM input('a String') WHERE a != 'none' FORMAT CSV\n\"it's; a\"\nthe users' table\n;", "it's; a!|the users' table!|x")]
    [InlineData("INSERT INTO {0} FORMAT \"CSV\"\n\"it's; a\"\n;", "it's; a|x")]
    [InlineData("INSERT INTO {0} FORMAT `TSV`\nit's\n;", "it's|x")]
    public async Task Rows_behind_input_and_behind_a_quoted_format_are_data(string insert, string expected)
    {
        var table = "rows_" + Guid.NewGuid().ToString("N");
        await TestClickHouse.ExecAsync($"CREATE TABLE {table} (a String) ENGINE = MergeTree ORDER BY a");
        try
        {
            await using var h = new TestClickHouse.Host();
            var sid = await h.OpenAsync(TestClickHouse.Http());
            var run = await h.RunAsync(sid, string.Format(System.Globalization.CultureInfo.InvariantCulture, insert, table) + $"\n-- it's old; DROP TABLE {table};\nINSERT INTO {table} VALUES ('x');");
            Assert.True(run.Done.State == ExecState.Done, run.Why);
            Assert.Equal(expected, await TestClickHouse.ScalarAsync($"SELECT arrayStringConcat(arraySort(groupArray(a)), '|') FROM {table}"));
        }
        finally { await TestClickHouse.ExecAsync($"DROP TABLE {table}"); }
    }

    [IntegrationFact]
    public async Task The_read_only_user_reads_and_is_refused_writes_with_the_servers_reason()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http(TestClickHouse.ReadOnly));
        var read = await h.RunAsync(sid, "SELECT currentUser() AS u, getSetting('readonly') AS ro");
        Assert.True(read.Done.State == ExecState.Done, read.Why);
        Assert.Equal("querithm_ro", Text(read.Batches.Single().Batch, "u"));
        var write = await h.RunAsync(sid, "CREATE TABLE querithm.ro_try (a Int32) ENGINE = Memory");
        Assert.Equal(ExecState.Failed, write.Done.State);
        Assert.True(write.Done.Error?.Number is 164 or 497, write.Why);
        var timed = await h.RunAsync(sid, "SELECT 1 AS one");
        Assert.True(timed.Done.State == ExecState.Done, timed.Why);
    }

    /// <summary>
    /// Lead review: a readonly = 1 user with a command timeout runs its queries (the timeout is Querithm's timer, not the
    /// max_execution_time setting such a user may not send), and a query past the timeout is cut and killed on the server.
    /// </summary>
    [IntegrationFact]
    public async Task A_read_only_user_with_a_command_timeout_runs_and_a_long_query_stops_at_the_timeout()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http(TestClickHouse.ReadOnly) with { CommandTimeoutS = 2 });
        var quick = await h.RunAsync(sid, "SELECT currentUser() AS u");
        Assert.True(quick.Done.State == ExecState.Done, quick.Why);
        const string heavy = "SELECT count() FROM numbers(100000000000) WHERE cityHash64(number) = 0 /* ro-timeout */";
        var sw = Stopwatch.StartNew();
        var slow = await h.RunAsync(sid, heavy, timeoutMs: 30_000);
        Assert.Equal(ExecState.Failed, slow.Done.State);
        Assert.Contains("ran longer than the query timeout (2 s)", slow.Done.Error?.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"the timeout took {sw.Elapsed}");
        var after = await h.RunAsync(sid, "SELECT 1 AS one");
        Assert.True(after.Done.State == ExecState.Done, after.Why);
        // querithm_ro has no SELECT on system.processes, which KILL QUERY needs: the server refuses its kill (§16), so the
        // statement is stopped here by the admin.
        await TestClickHouse.ExecAsync("KILL QUERY WHERE query LIKE '%/* ro-timeout */' AND user = 'querithm_ro' SYNC");
    }

    /// <summary>
    /// Lead review 2: a user without SELECT ON system.processes cannot KILL its statement (querithm_ro). The open probes it, and
    /// a cancel or a command timeout on such a connection says the server may still run the statement; a user who may kill
    /// is not told so.
    /// </summary>
    [IntegrationFact]
    public async Task A_user_who_cannot_kill_is_told_the_server_may_still_run_the_statement()
    {
        const string note = "the server may still run it";
        await using var h = new TestClickHouse.Host();
        var ro = await h.OpenAsync(TestClickHouse.Http(TestClickHouse.ReadOnly) with { CommandTimeoutS = 2 });
        const string heavy = "SELECT count() FROM numbers(100000000000) WHERE cityHash64(number) = 0 /* ro-note */";
        try
        {
            var timed = await h.RunAsync(ro, heavy, timeoutMs: 30_000);
            Assert.Equal(ExecState.Failed, timed.Done.State);
            Assert.Contains(h.Notifier.Of<ServerMessage>(), m => m.ExecutionId == timed.Done.ExecutionId && m.Message.Contains(note, StringComparison.Ordinal));
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = ro, Sql = heavy });
            await Task.Delay(500);
            await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
            Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!, 30_000)).State);
            var deadline = Stopwatch.StartNew();
            while (!h.Notifier.Of<ServerMessage>().Any(m => m.ExecutionId == r.ExecutionId && m.Message.Contains(note, StringComparison.Ordinal)) && deadline.ElapsedMilliseconds < 5_000) await Task.Delay(20);
            Assert.Contains(h.Notifier.Of<ServerMessage>(), m => m.ExecutionId == r.ExecutionId && m.Message.Contains(note, StringComparison.Ordinal));
        }
        finally
        {
            await TestClickHouse.ExecAsync("KILL QUERY WHERE query LIKE '%/* ro-note */' AND user = 'querithm_ro' SYNC");
        }
        // The admin may kill: no such note.
        var admin = await h.OpenAsync(TestClickHouse.Http() with { CommandTimeoutS = 1 });
        const string adminHeavy = "SELECT count() FROM numbers(100000000000) WHERE cityHash64(number) = 0 /* admin-note */";
        var adminRun = await h.RunAsync(admin, adminHeavy, timeoutMs: 30_000);
        Assert.Equal(ExecState.Failed, adminRun.Done.State);
        Assert.DoesNotContain(h.Notifier.Of<ServerMessage>(), m => m.ExecutionId == adminRun.Done.ExecutionId && m.Message.Contains(note, StringComparison.Ordinal));
        await WaitGoneAsync(adminHeavy);
    }

    /// <summary>A read-only user allowed to see its processes: the kill that follows the timeout stops the query on the server.</summary>
    [IntegrationFact]
    public async Task A_read_only_user_that_may_kill_has_its_timed_out_query_stopped_on_the_server()
    {
        var password = "Ro-" + Guid.NewGuid().ToString("N"); // made for this run only
        await TestClickHouse.ExecAsync("DROP USER IF EXISTS qch_ro_kill");
        await TestClickHouse.ExecAsync($"CREATE USER qch_ro_kill IDENTIFIED WITH sha256_password BY '{password}' SETTINGS readonly = 1");
        await TestClickHouse.ExecAsync("GRANT SELECT ON querithm.*, SELECT ON system.processes, KILL QUERY ON *.* TO qch_ro_kill");
        try
        {
            await using var h = new TestClickHouse.Host();
            var sid = await h.OpenAsync(TestClickHouse.Http() with { Username = "qch_ro_kill", CommandTimeoutS = 2 }, password);
            const string heavy = "SELECT count() FROM numbers(100000000000) WHERE cityHash64(number) = 0 /* ro-kill */";
            var slow = await h.RunAsync(sid, heavy, timeoutMs: 30_000);
            Assert.Equal(ExecState.Failed, slow.Done.State);
            Assert.Contains("ran longer than the query timeout (2 s)", slow.Done.Error?.Message);
            await WaitGoneAsync(heavy);
        }
        finally
        {
            await TestClickHouse.ExecAsync("DROP USER IF EXISTS qch_ro_kill");
        }
    }

    // ---- metadata, script and plans ----

    /// <summary>
    /// CI's --clickhouse UI smoke (after this suite left objects in querithm): a table created in a tab must appear in the
    /// snapshot after the DDL's refresh, whatever else the database holds.
    /// </summary>
    [IntegrationFact]
    public async Task A_table_created_after_the_snapshot_appears_after_an_ordinary_refresh()
    {
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_late_t SYNC");
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "querithm", Full = true });
        await h.Services.Metadata.WaitAsync(profileId, "querithm");
        var before = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = "querithm" });
        try
        {
            var run = await h.RunAsync(sid, "CREATE TABLE IF NOT EXISTS querithm.ch_late_t (id UInt64, name String) ENGINE = MergeTree ORDER BY id");
            Assert.True(run.Done.State == ExecState.Done, run.Why);
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "querithm" });
            await h.Services.Metadata.WaitAsync(profileId, "querithm");
            var after = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = "querithm" });
            Assert.True(after.Objects.Any(o => o.Name == "ch_late_t"),
                $"before: {string.Join(", ", before.Objects.Select(o => o.Name))}; after: {string.Join(", ", after.Objects.Select(o => o.Name))}; events: "
                + string.Join(" / ", h.Notifier.Of<MetaUpdatedEvent>().Select(e => $"{e.Status} changed {e.Changed} full {e.Full} {e.Error}")));
            // The webview's path (the smoke's failure): the refresh's changed ids, as a JavaScript number holds them, fetch the
            // new table from meta.objects.
            var changed = h.Notifier.Of<MetaUpdatedEvent>().Last(e => e.ChangedIds is { Length: > 0 }).ChangedIds!;
            var asJs = changed.Select(id => (long)(double)id).ToArray();
            var fetched = await h.Rpc.MetaObjects(new ObjectsParams { ProfileId = profileId, Database = "querithm", Ids = asJs });
            Assert.Contains(fetched, o => o.Name == "ch_late_t");
        }
        finally { await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_late_t SYNC"); }
    }

    [IntegrationFact]
    public async Task Metadata_lists_tables_views_and_their_columns_and_a_sorting_key_is_never_a_row_key()
    {
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_meta_mv SYNC");
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_meta_v SYNC");
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_meta SYNC");
        await TestClickHouse.ExecAsync("""
            CREATE TABLE querithm.ch_meta (id UInt64, g LowCardinality(String), v Nullable(Decimal(20, 4)) COMMENT 'the value', m UInt64 MATERIALIZED id * 2,
              INDEX gi g TYPE bloom_filter GRANULARITY 1) ENGINE = MergeTree ORDER BY (id, g) COMMENT 'meta test'
            """);
        await TestClickHouse.ExecAsync("CREATE VIEW querithm.ch_meta_v AS SELECT id FROM querithm.ch_meta");
        await TestClickHouse.ExecAsync("CREATE MATERIALIZED VIEW querithm.ch_meta_mv ENGINE = Memory AS SELECT g, count() AS c FROM querithm.ch_meta GROUP BY g");
        await TestClickHouse.ExecAsync("INSERT INTO querithm.ch_meta (id, g, v) SELECT number, toString(number % 3), number FROM numbers(10)");
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = "querithm", Full = true });
        await h.Services.Metadata.WaitAsync(profileId, "querithm");
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = "querithm" });
        Assert.Null(snap.Error);
        var t = Assert.Single(snap.Objects, o => o.Name == "ch_meta");
        Assert.Equal(ObjectKind.Table, t.Kind);
        Assert.Equal("querithm", t.Schema);
        Assert.Equal(["id", "g", "v", "m"], t.Columns!.Select(c => c.Name));
        Assert.True(t.Columns!.Single(c => c.Name == "v").Nullable);
        Assert.False(t.Columns!.Single(c => c.Name == "id").Nullable);
        Assert.True(t.Columns!.Single(c => c.Name == "m").Computed);
        Assert.Equal("the value", t.Columns!.Single(c => c.Name == "v").Comment);
        Assert.DoesNotContain(t.Columns!, c => c.Pk);
        Assert.Equal("meta test", t.Comment);
        Assert.Equal(ObjectKind.View, Assert.Single(snap.Objects, o => o.Name == "ch_meta_v").Kind);
        Assert.Equal("materialized view", Assert.Single(snap.Objects, o => o.Name == "ch_meta_mv").Note);
        var counts = await h.Rpc.MetaRowCounts(new RowCountsParams { SessionId = sid, Database = "querithm", ObjectIds = [t.Id] });
        Assert.Equal(10, Assert.Single(counts).Rows);
        var create = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = "querithm", Name = "ch_meta", Kind = ObjectKind.Table }, Kind = ScriptKind.Create });
        Assert.StartsWith("CREATE TABLE querithm.ch_meta", create.Sql);
        var select = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = new ObjectRef { Schema = "querithm", Name = "ch_meta", Kind = ObjectKind.Table }, Kind = ScriptKind.SelectTop });
        Assert.Equal("SELECT *\nFROM querithm.ch_meta\nLIMIT 100;", select.Sql);
        // A result over the table is read-only with the reason (no row key).
        var run = await h.RunAsync(sid, "SELECT * FROM querithm.ch_meta");
        var edit = run.Sets.Single().Edit;
        Assert.False(edit?.Editable ?? false);
    }

    /// <summary>Review round 1: a source table lists the materialized views that read it (measured), so the directions are those.</summary>
    [IntegrationFact]
    public async Task Dependencies_name_views_materialized_views_their_targets_and_dictionaries_both_ways()
    {
        await TestClickHouse.ExecAsync("DROP VIEW IF EXISTS querithm.ch_dep_v2");
        await TestClickHouse.ExecAsync("DROP DICTIONARY IF EXISTS querithm.ch_dep_dict");
        await TestClickHouse.ExecAsync("DROP VIEW IF EXISTS querithm.ch_dep_v");
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_dep_mv SYNC");
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_dep_dst SYNC");
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_dep_src SYNC");
        await TestClickHouse.ExecAsync("CREATE TABLE querithm.ch_dep_src (a UInt64, b UInt64) ENGINE = MergeTree ORDER BY a");
        await TestClickHouse.ExecAsync("CREATE TABLE querithm.ch_dep_dst (a UInt64) ENGINE = MergeTree ORDER BY a");
        await TestClickHouse.ExecAsync("CREATE MATERIALIZED VIEW querithm.ch_dep_mv TO querithm.ch_dep_dst AS SELECT a FROM querithm.ch_dep_src");
        // Lead review: ordinary views, a materialized view's TO target and dictionaries are read from their definitions.
        await TestClickHouse.ExecAsync("CREATE VIEW querithm.ch_dep_v AS WITH ch_dep_cte AS (SELECT 1 AS a) SELECT s.a, extract(DAY FROM now()) AS d FROM querithm.ch_dep_src AS s JOIN ch_dep_cte USING (a) ARRAY JOIN [1] AS ch_dep_dst");
        await TestClickHouse.ExecAsync($"CREATE DICTIONARY querithm.ch_dep_dict (a UInt64, b UInt64) PRIMARY KEY a SOURCE(CLICKHOUSE(TABLE 'ch_dep_src' USER '{TestClickHouse.Admin}' PASSWORD '{TestClickHouse.Password()}')) LAYOUT(FLAT()) LIFETIME(0)");
        await TestClickHouse.ExecAsync("CREATE VIEW querithm.ch_dep_v2 AS SELECT dictGet('querithm.ch_dep_dict', 'b', toUInt64(1)) AS x FROM numbers(1)");
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        async Task<(DependencyDirection, string)[]> Deps(string name, ObjectKind kind) =>
            [.. (await h.Rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = new ObjectRef { Schema = "querithm", Name = name, Kind = kind } }))
                .Select(d => (d.Direction, d.Object.Name)).OrderBy(d => d.Direction).ThenBy(d => d.Name, StringComparer.Ordinal)];
        Assert.Equal([(DependencyDirection.UsedBy, "ch_dep_dict"), (DependencyDirection.UsedBy, "ch_dep_mv"), (DependencyDirection.UsedBy, "ch_dep_v")], await Deps("ch_dep_src", ObjectKind.Table));
        Assert.Equal([(DependencyDirection.Uses, "ch_dep_dst"), (DependencyDirection.Uses, "ch_dep_src")], await Deps("ch_dep_mv", ObjectKind.View));
        // The TO target is written by the view; an ARRAY JOIN alias of the same name in another view is no reference.
        Assert.Equal([(DependencyDirection.UsedBy, "ch_dep_mv")], await Deps("ch_dep_dst", ObjectKind.Table));
        Assert.Equal([(DependencyDirection.Uses, "ch_dep_src")], await Deps("ch_dep_v", ObjectKind.View));
        Assert.Equal(new[] { (DependencyDirection.Uses, "ch_dep_src"), (DependencyDirection.UsedBy, "ch_dep_v2") }.OrderBy(d => d.Item1).ToArray(), await Deps("ch_dep_dict", ObjectKind.Table));
        var alter = await Assert.ThrowsAnyAsync<Exception>(() => h.Rpc.MetaScript(new ScriptParams
        {
            SessionId = sid, Object = new ObjectRef { Schema = "querithm", Name = "ch_dep_mv", Kind = ObjectKind.View }, Kind = ScriptKind.Alter,
        }));
        Assert.Contains("MODIFY QUERY", alter.Message);
        await TestClickHouse.ExecAsync("DROP VIEW querithm.ch_dep_v2");
        await TestClickHouse.ExecAsync("DROP DICTIONARY querithm.ch_dep_dict");
        await TestClickHouse.ExecAsync("DROP VIEW querithm.ch_dep_v");
        await TestClickHouse.ExecAsync("DROP TABLE querithm.ch_dep_mv SYNC");
    }

    [IntegrationFact]
    public async Task The_estimated_plan_shows_steps_index_use_and_estimated_rows_and_the_actual_plan_is_refused()
    {
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_plan SYNC");
        await TestClickHouse.ExecAsync("CREATE TABLE querithm.ch_plan (id UInt64, g String) ENGINE = MergeTree ORDER BY id");
        await TestClickHouse.ExecAsync("INSERT INTO querithm.ch_plan SELECT number, toString(number % 10) FROM numbers(100000)");
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var r = await h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT g, count() FROM querithm.ch_plan WHERE id > 500 GROUP BY g", Mode = PlanMode.Estimated });
        var done = await h.Notifier.WaitDone(r.ExecutionId!, 30_000);
        Assert.True(done.State == ExecState.Done, done.Error?.Message);
        var plan = h.Notifier.Of<QueryPlanEvent>().Single(e => e.ExecutionId == r.ExecutionId).Plan;
        var nodes = Flatten(plan.Statements.Single().Root!).ToList();
        var read = Assert.Single(nodes, n => n.Operator == "ReadFromMergeTree");
        Assert.Equal("querithm.ch_plan", read.ObjectName);
        Assert.True(read.EstRows > 0);
        Assert.Contains(read.Properties.Keys, k => k.StartsWith("Index 1: PrimaryKey", StringComparison.Ordinal));
        Assert.Contains(nodes, n => n.Operator == "Aggregating");
        var actual = await Assert.ThrowsAsync<QuerithmException>(() =>
            h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT 1", Mode = PlanMode.Actual, ConfirmedRun = true }));
        Assert.Equal(ClickHousePlans.NoActualPlan, actual.Message);
        var parsed = await h.Rpc.PlanParse(new PlanParseParams { Engine = Engine.ClickHouse, Raw = h.Notifier.Of<QueryPlanEvent>().Single(e => e.ExecutionId == r.ExecutionId).Raw! });
        Assert.Equal("clickhouse-json", parsed.Format);
    }

    static IEnumerable<PlanNode> Flatten(PlanNode n) => new[] { n }.Concat(n.Children.SelectMany(Flatten));

    // ---- helpers ----

    internal static async Task WaitRunningAsync(string query, int timeoutMs = 15_000)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < timeoutMs)
        {
            if (Convert.ToInt64(await TestClickHouse.ScalarAsync($"SELECT count() FROM system.processes WHERE query = '{query}'")) > 0) return;
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException($"'{query}' never started on the server");
    }

    internal static async Task WaitGoneAsync(string query, int timeoutMs = 10_000)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < timeoutMs)
        {
            if (Convert.ToInt64(await TestClickHouse.ScalarAsync($"SELECT count() FROM system.processes WHERE query = '{query}'")) == 0) return;
            await Task.Delay(100);
        }
        throw new Xunit.Sdk.XunitException($"'{query}' still runs on the server {timeoutMs} ms later");
    }
}
