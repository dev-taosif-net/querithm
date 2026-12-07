using System.Data;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Types;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Logging;
using Querithm.Core.Store;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

public class UlidTests
{
    [Fact]
    public void Parse_accepts_lowercase()
    {
        var u = Ulid.New();
        Assert.Equal(u.Bytes, Ulid.Parse(u.ToString().ToLowerInvariant()).Bytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789ABCDEFGHJKMNPQR")]   // 25
    [InlineData("0123456789ABCDEFGHJKMNPQRST")] // 27
    public void Parse_rejects_wrong_length(string s) => Assert.Throws<FormatException>(() => Ulid.Parse(s));

    [Theory]
    [InlineData('I')]
    [InlineData('L')]
    [InlineData('O')]
    [InlineData('U')]
    [InlineData('-')]
    public void Parse_rejects_characters_outside_crockford_base32(char bad)
    {
        Assert.Throws<FormatException>(() => Ulid.Parse(new string('0', 25) + bad));
    }

    [Fact]
    public void Extremes_roundtrip()
    {
        Assert.All(Ulid.Parse(new string('0', 26)).Bytes, b => Assert.Equal(0, b));
        var max = Ulid.Parse("7" + new string('Z', 25));
        Assert.All(max.Bytes, b => Assert.Equal(0xFF, b));
        Assert.Equal("7" + new string('Z', 25), max.ToString());
    }

    [Fact]
    public void Parse_rejects_values_above_128_bits()
    {
        Assert.Throws<FormatException>(() => Ulid.Parse("8" + new string('0', 25)));
    }

    [Fact]
    public void New_encodes_the_current_time_in_the_first_48_bits()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var b = Ulid.New().Bytes;
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long ms = 0;
        for (var i = 0; i < 6; i++) ms = (ms << 8) | b[i];
        Assert.InRange(ms, before, after);
    }

    [Fact]
    public void Ids_are_unique_and_sort_by_creation_time()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => Ulid.NewId()).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        // Same-millisecond ids order randomly, but the 10-char time prefix never goes backwards.
        Assert.Equal(ids.Select(x => x[..10]).Order(StringComparer.Ordinal), ids.Select(x => x[..10]));
    }
}

public class JsonWireFormatTests
{
    [Fact]
    public void Enums_are_camel_case_strings_and_nulls_are_omitted()
    {
        var json = JsonSerializer.Serialize(new Profile { Id = "p", Name = "n", Engine = Engine.Mssql, Auth = AuthKind.EntraInteractive, TlsMode = TlsMode.VerifyFull }, Json.Options);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("mssql", root.GetProperty("engine").GetString());
        Assert.Equal("entraInteractive", root.GetProperty("auth").GetString());
        Assert.Equal("verifyFull", root.GetProperty("tlsMode").GetString());
        Assert.False(root.TryGetProperty("host", out _));
        Assert.False(root.TryGetProperty("Host", out _));
    }

    [Fact]
    public void Integer_enum_values_are_rejected()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Profile>("""{"id":"p","name":"n","engine":1}""", Json.Options));
    }

    [Fact]
    public void Property_names_are_case_insensitive_on_read()
    {
        var p = JsonSerializer.Deserialize<Profile>("""{"ID":"p","Name":"n","ENGINE":"pg"}""", Json.Options)!;
        Assert.Equal(("p", Engine.Pg), (p.Id, p.Engine));
    }

    [Fact]
    public void Named_floating_point_literals_roundtrip()
    {
        var json = JsonSerializer.Serialize(new HistoryEntry { Sql = "x", Status = "done", ElapsedMs = double.NaN }, Json.Options);
        Assert.Contains("\"NaN\"", json);
        Assert.True(double.IsNaN(JsonSerializer.Deserialize<HistoryEntry>(json, Json.Options)!.ElapsedMs!.Value));
    }

    [Fact]
    public void Profile_roundtrips_with_options()
    {
        var p = new Profile
        {
            Id = "p", Name = "n", Engine = Engine.Pg, Host = "h", Port = 5432, Auth = AuthKind.Password, Environment = EnvironmentKind.Prod,
            TlsMode = TlsMode.VerifyCa, TrustCert = true, CaPath = "/ca", TimeoutS = 3, Options = new() { ["appName"] = "x" }, CreatedAt = 1, UpdatedAt = 2,
        };
        var back = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(p, Json.Options), Json.Options)!;
        Assert.Equal("x", back.Options!["appName"]);
        Assert.Equal(p with { Options = back.Options }, back);
    }

    [Fact]
    public void Default_batch_repeat_count_survives_a_missing_field()
    {
        var b = JsonSerializer.Deserialize<BatchInfo>("""{"index":2,"startLine":1}""", Json.Options)!;
        Assert.Equal((2, 1), (b.Index, b.RepeatCount));
    }

    [Fact]
    public void Source_generated_context_matches_the_reflection_options()
    {
        ProfileGroup[] groups = [new() { Name = "Ops", Members = 2 }, new() { Name = "Dev" }];
        FkColumnPair[] fks = [new() { Parent = "a", Referenced = "b" }];
        var profile = new Profile { Id = "p", Name = "Ops", Engine = Engine.Pg, Environment = EnvironmentKind.Prod, GroupName = "Team" };
        Assert.Equal(JsonSerializer.Serialize(groups, Json.Options), JsonSerializer.Serialize(groups, Json.Context.ProfileGroupArray));
        Assert.Equal(JsonSerializer.Serialize(fks, Json.Options), JsonSerializer.Serialize(fks, Json.Context.FkColumnPairArray));
        Assert.Equal(JsonSerializer.Serialize(profile, Json.Options), JsonSerializer.Serialize(profile, Json.Context.Profile));
        Assert.Equal(EnvironmentKind.Prod, JsonSerializer.Deserialize("""{"ID":"p","NAME":"x","engine":"pg","environment":"prod"}""", Json.Context.Profile)!.Environment);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"id":"p","name":"x","engine":"pg","environment":3}""", Json.Context.Profile));
    }
}

public class LogScrubberTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("SELECT name, passwordHash FROM users WHERE id = 1", "SELECT name, passwordHash FROM users WHERE id = 1")]
    [InlineData("the password column was renamed", "the password column was renamed")]
    [InlineData("Server=h;Database=d;User ID=u", "Server=h;Database=d;User ID=u")]
    public void Text_without_secrets_is_unchanged(string? input, string expected)
    {
        Assert.Equal(expected, LogScrubber.Scrub(input));
    }

    [Theory]
    [InlineData("PASSWORD = Abc123;Server=x", "PASSWORD=***;Server=x")]
    [InlineData("Pwd=\"a b\";x=1", "Pwd=***;x=1")]
    [InlineData("password='q w e' rest", "password=*** rest")]
    [InlineData("Authorization: Basic dXNlcjpwYXNz trailing", "Authorization: *** trailing")]
    [InlineData("{\"accessToken\":\"t\\\"ok\",\"n\":1}", "{\"accessToken\":\"***\",\"n\":1}")]
    [InlineData("{\"Password\" : \"pw-json\"}", "{\"Password\" : \"***\"}")]
    [InlineData("AccessToken=xyz.123;Server=s", "AccessToken=***;Server=s")]
    public void Secrets_are_replaced_and_the_rest_is_kept(string input, string expected)
    {
        Assert.Equal(expected, LogScrubber.Scrub(input));
    }

    [Fact]
    public void Every_occurrence_is_masked()
    {
        var s = LogScrubber.Scrub("Password=one-x; then pwd=two-y and Password=three-z");
        Assert.DoesNotContain("one-x", s);
        Assert.DoesNotContain("two-y", s);
        Assert.DoesNotContain("three-z", s);
    }

    [Fact]
    public void Very_short_or_empty_secrets_are_not_registered()
    {
        LogScrubber.RegisterSecret(null);
        LogScrubber.RegisterSecret("");
        LogScrubber.RegisterSecret("q7");
        Assert.Equal("q7 is a short word", LogScrubber.Scrub("q7 is a short word"));
    }

    [Fact]
    public void Registered_secret_is_matched_case_sensitively()
    {
        var secret = "Kx" + Guid.NewGuid().ToString("N")[..10];
        LogScrubber.RegisterSecret(secret);
        Assert.Equal("a *** b *** c", LogScrubber.Scrub($"a {secret} b {secret} c"));
        Assert.Equal(secret.ToUpperInvariant(), LogScrubber.Scrub(secret.ToUpperInvariant()));
    }
}

public class StatisticsParserTests
{
    [Fact]
    public void Lob_reads_do_not_shadow_logical_reads()
    {
        var s = StatisticsParser.Parse("Table 'Docs'. Scan count 2, logical reads 3, physical reads 4, read-ahead reads 5, lob logical reads 6, lob physical reads 7.", 4)!;
        Assert.Equal((4, "Docs"), (s.BatchIndex, s.Table));
        Assert.Equal((2L, 3L, 4L, 5L, 6L), (s.ScanCount, s.LogicalReads, s.PhysicalReads, s.ReadAheadReads, s.LobLogicalReads));
    }

    [Fact]
    public void Missing_counters_are_null()
    {
        var s = StatisticsParser.Parse("Table 'Worktable'. Scan count 0.", 0)!;
        Assert.Equal(0, s.ScanCount);
        Assert.Null(s.LogicalReads);
        Assert.Null(s.LobLogicalReads);
    }

    [Fact]
    public void Table_names_with_spaces_and_dots_are_kept()
    {
        Assert.Equal("#tmp_____0001.x y", StatisticsParser.Parse("Table '#tmp_____0001.x y'. Scan count 1, logical reads 1.", 0)!.Table);
    }

    [Fact]
    public void Time_message_carries_cpu_and_elapsed()
    {
        var s = StatisticsParser.Parse(" SQL Server Execution Times:\r\n   CPU time = 31 ms,  elapsed time = 40 ms.", 1)!;
        Assert.Equal(("time", 31d, 40d, 1), (s.Kind, s.CpuMs, s.ElapsedMs, s.BatchIndex));
    }

    [Theory]
    [InlineData("")]
    [InlineData("(1 row affected)")]
    [InlineData("Warning: Null value is eliminated by an aggregate.")]
    [InlineData("Table Orders scan count 1")]
    public void Other_messages_are_not_statistics(string msg) => Assert.Null(StatisticsParser.Parse(msg, 0));
}

public class EnumTextTests
{
    [Theory]
    [InlineData(TlsMode.VerifyFull, "verifyFull")]
    [InlineData(AuthKind.EntraDeviceCode, "entraDeviceCode")]
    [InlineData(Engine.Pg, "pg")]
    public void Of_writes_camel_case<T>(T value, string text) where T : struct, Enum => Assert.Equal(text, EnumText.Of(value));

    [Theory]
    [InlineData("verifyFull", TlsMode.VerifyFull)]
    [InlineData("VERIFYFULL", TlsMode.VerifyFull)]
    [InlineData(null, TlsMode.Prefer)]
    [InlineData("nonsense", TlsMode.Prefer)]
    public void Parse_is_case_insensitive_with_fallback(string? text, TlsMode expected)
    {
        Assert.Equal(expected, EnumText.Parse(text, TlsMode.Prefer));
    }
}

public class TruncatedCellStoreTests
{
    [Fact]
    public void Budget_is_enforced_and_clear_resets_it()
    {
        var s = new TruncatedCellStore();
        Assert.True(s.TryAdd(0, 0, 0, "a", TruncatedCellStore.BudgetBytes - 10));
        Assert.True(s.TryAdd(0, 1, 0, "b", 10));
        Assert.False(s.TryAdd(0, 2, 0, "c", 1));
        Assert.Null(s.Get(0, 2, 0));
        s.Clear();
        Assert.Null(s.Get(0, 0, 0));
        Assert.True(s.TryAdd(0, 2, 0, "c", TruncatedCellStore.BudgetBytes));
    }

    [Fact]
    public void Cells_are_keyed_by_result_row_and_column()
    {
        var s = new TruncatedCellStore();
        s.TryAdd(1, 2, 3, "x", 1);
        Assert.Equal("x", s.Get(1, 2, 3));
        Assert.Null(s.Get(0, 2, 3));
        Assert.Null(s.Get(1, 3, 2));
    }

    // Memory audit 2026-11-27 (global cap): runs share one limit; the run used least recently gives way.
    [Fact]
    public void A_full_shared_budget_releases_the_run_used_least_recently()
    {
        var budget = new TruncatedCellBudget(100);
        var a = new TruncatedCellStore(budget);
        var b = new TruncatedCellStore(budget);
        var c = new TruncatedCellStore(budget);
        Assert.True(a.TryAdd(0, 0, 0, "a", 40));
        Assert.True(b.TryAdd(0, 0, 0, "b", 40));
        Assert.Equal("a", a.Get(0, 0, 0)); // a is now used more recently than b

        Assert.True(c.TryAdd(0, 0, 0, "c", 40));

        Assert.Null(b.Get(0, 0, 0));
        Assert.Equal("a", a.Get(0, 0, 0));
        Assert.Equal("c", c.Get(0, 0, 0));
        Assert.Equal(80, budget.Bytes);
        Assert.Equal(TruncatedCellStore.BudgetBytes, b.Remaining); // the released run may store again
    }

    // Review 2026-12-07: runs still streaming no longer evict each other in turn while an ended run holds values.
    [Fact]
    public void A_full_shared_budget_releases_an_ended_run_before_a_streaming_one()
    {
        var budget = new TruncatedCellBudget(100);
        var streaming = new TruncatedCellStore(budget);
        var ended = new TruncatedCellStore(budget);
        var next = new TruncatedCellStore(budget);
        Assert.True(streaming.TryAdd(0, 0, 0, "s", 40));
        Assert.True(ended.TryAdd(0, 0, 0, "e", 40));
        ended.MarkEnded(); // used more recently than the streaming run, but it ended

        Assert.True(next.TryAdd(0, 0, 0, "n", 40));

        Assert.Null(ended.Get(0, 0, 0));
        Assert.Equal("s", streaming.Get(0, 0, 0));
        Assert.Equal("n", next.Get(0, 0, 0));
        // Only streaming runs left: least recently used goes, as before.
        Assert.True(new TruncatedCellStore(budget).TryAdd(0, 0, 0, "m", 40));
        Assert.Null(streaming.Get(0, 0, 0)); // read before next above
        Assert.Equal("n", next.Get(0, 0, 0));
    }

    [Fact]
    public void A_finished_execution_marks_its_store_ended()
    {
        var e = new Execution(Ulid.New(), null, "", new ExecuteOptions());
        Assert.False(e.Cells.Ended);
        e.Finished = true;
        Assert.True(e.Cells.Ended);
    }

    [Fact]
    public void A_run_never_releases_its_own_values_and_refuses_what_cannot_fit()
    {
        var budget = new TruncatedCellBudget(100);
        var a = new TruncatedCellStore(budget);
        Assert.True(a.TryAdd(0, 0, 0, "a1", 70));
        Assert.False(a.TryAdd(0, 1, 0, "a2", 40));
        Assert.Equal("a1", a.Get(0, 0, 0));
        Assert.False(new TruncatedCellStore(budget).TryAdd(0, 0, 0, "huge", 101));
        Assert.Equal("a1", a.Get(0, 0, 0)); // a value larger than the whole budget evicts nothing
        Assert.Equal(70, budget.Bytes);

        // When owner itself cannot fit within LimitBytes even if every other store is cleared, nothing else is evicted.
        var b = new TruncatedCellStore(budget);
        Assert.True(b.TryAdd(0, 0, 0, "b1", 20));
        Assert.False(a.TryAdd(0, 2, 0, "a3", 40)); // 70 + 40 > 100
        Assert.Equal("b1", b.Get(0, 0, 0));
        Assert.Equal(90, budget.Bytes);
    }

    [Fact]
    public void Rename_script_create_module_handles_trailing_line_comments_and_duckdb_if_not_exists()
    {
        var sqlite = new Querithm.Providers.Sqlite.SqliteRenameScripts();
        var sql1 = sqlite.CreateModule(new Querithm.Contract.Providers.ModelModule
        {
            Schema = "main", Name = "v", Kind = Querithm.Contract.Providers.ModuleKind.View,
            Definition = "CREATE VIEW v AS SELECT 1 -- keep comment",
        }, 3);
        Assert.EndsWith("-- keep comment\n;", sql1);
        Assert.Equal("CREATE VIEW v AS SELECT 1;", sqlite.CreateModule(new Querithm.Contract.Providers.ModelModule
        {
            Schema = "main", Name = "v", Kind = Querithm.Contract.Providers.ModuleKind.View,
            Definition = "CREATE VIEW v AS SELECT 1;",
        }, 3));

        var duck = new Querithm.Providers.DuckDb.DuckDbRenameScripts();
        var sql2 = duck.CreateModule(new Querithm.Contract.Providers.ModelModule
        {
            Schema = "main", Name = "v", Kind = Querithm.Contract.Providers.ModuleKind.View,
            Definition = "CREATE VIEW IF NOT EXISTS v AS SELECT 1 -- tail",
        }, 1);
        Assert.StartsWith("CREATE OR REPLACE VIEW", sql2);
        Assert.DoesNotContain("IF NOT EXISTS", sql2, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("-- tail\n;", sql2);
    }

    [Fact]
    public void Clearing_a_store_gives_its_bytes_back_to_the_shared_budget()
    {
        var budget = new TruncatedCellBudget(100);
        var a = new TruncatedCellStore(budget);
        var b = new TruncatedCellStore(budget);
        a.TryAdd(0, 0, 0, "a", 60);
        a.Clear();
        a.Clear(); // twice is harmless
        Assert.Equal(0, budget.Bytes);
        Assert.True(b.TryAdd(0, 0, 0, "b", 100));
        Assert.Equal(100, budget.Bytes);
    }

    [Fact]
    public void Stores_on_one_budget_add_and_evict_concurrently_without_losing_count()
    {
        var budget = new TruncatedCellBudget(1_000);
        var stores = Enumerable.Range(0, 8).Select(_ => new TruncatedCellStore(budget)).ToArray();
        Parallel.For(0, 8, i =>
        {
            for (var row = 0; row < 2_000; row++)
            {
                stores[i].TryAdd(0, row, 0, "v", 7);
                stores[(i + 1) % 8].Get(0, row, 0);
                if (row % 97 == 0) stores[i].Clear();
            }
        });
        Assert.InRange(budget.Bytes, 0, 1_000);
        foreach (var s in stores) s.Clear();
        Assert.Equal(0, budget.Bytes);
    }

    // Review 2026-12-07: a tab closed while its run still streams. The encoder's next add must not put the closed run's
    // values back on the shared budget, where nothing would clear them again.
    [Fact]
    public void A_closed_store_refuses_what_a_still_streaming_encoder_adds_later()
    {
        var budget = new TruncatedCellBudget(100);
        var closed = new TruncatedCellStore(budget);
        Assert.True(closed.TryAdd(0, 0, 0, "before", 30));
        closed.Close();
        Assert.Equal(0, budget.Bytes);

        Assert.False(closed.TryAdd(0, 1, 0, "late", 30));
        Assert.Equal(0, closed.Remaining); // an encoder still streaming a large value drains it instead of buffering it

        Assert.Null(closed.Get(0, 1, 0));
        Assert.Equal(0, budget.Bytes);
        var other = new TruncatedCellStore(budget);
        Assert.True(other.TryAdd(0, 0, 0, "x", 100)); // the whole budget is free: the closed store holds nothing on it
    }

    [Fact]
    public void Executions_share_the_process_wide_budget()
    {
        var e = new Execution(Ulid.New(), null, "", new ExecuteOptions());
        Assert.Same(TruncatedCellBudget.Shared, e.Cells.Budget);
        Assert.Equal(4 * TruncatedCellStore.BudgetBytes, TruncatedCellBudget.Shared.LimitBytes);
    }
}

public class ResultSetEncoderTests
{
    static (ResultSetEncoder Enc, RecordBatch Batch) Encode(DataTable t, TruncatedCellStore? cells = null)
    {
        using var r = t.CreateDataReader();
        var enc = new ResultSetEncoder(r, new SqlServerProvider(), cells ?? new TruncatedCellStore(), 0);
        long row = 0;
        while (r.Read()) enc.AppendRow(r, row++);
        var batch = TestHost.ReadBatch(ResultSetEncoder.ToIpc(enc.Schema, enc.Flush()));
        return (enc, batch);
    }

    [Fact]
    public void Primitive_types_map_to_arrow_types()
    {
        var t = new DataTable();
        t.Columns.Add("i32", typeof(int));
        t.Columns.Add("i16", typeof(short));
        t.Columns.Add("u8", typeof(byte));
        t.Columns.Add("f64", typeof(double));
        t.Columns.Add("f32", typeof(float));
        t.Rows.Add(-7, (short)3, (byte)250, 1.25, 0.5f);
        t.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        var (enc, b) = Encode(t);
        Assert.Equal(["int32", "int16", "uint8", "double", "float"], enc.Columns.Select(c => c.ArrowType));
        Assert.Equal(-7, ((Int32Array)b.Column("i32")).GetValue(0));
        Assert.Equal((byte)250, ((UInt8Array)b.Column("u8")).GetValue(0));
        Assert.Equal(1.25, ((DoubleArray)b.Column("f64")).GetValue(0));
        Assert.All(Enumerable.Range(0, 5), i => Assert.True(b.Column(i).IsNull(1)));
    }

    [Fact]
    public void Guids_are_text_and_column_metadata_records_the_ordinal()
    {
        var t = new DataTable();
        t.Columns.Add("a", typeof(int));
        t.Columns.Add("g", typeof(Guid));
        var g = Guid.NewGuid();
        t.Rows.Add(1, g);
        var (enc, b) = Encode(t);
        Assert.Equal(g.ToString("D"), ((StringArray)b.Column("g")).GetString(0));
        Assert.Equal("1", enc.Schema.GetFieldByName("g").Metadata["q:ordinal"]);
        Assert.Equal(1, enc.Columns.Single(c => c.Name == "g").Ordinal);
    }

    [Fact]
    public void Flag_column_name_avoids_collisions_with_real_columns()
    {
        var t = new DataTable();
        t.Columns.Add("Blob__truncated", typeof(int));
        t.Columns.Add("Blob", typeof(byte[]));
        t.Rows.Add(1, new byte[] { 9 });
        var (enc, b) = Encode(t);
        var blob = enc.Columns.Single(c => c.Name == "Blob");
        Assert.Equal("Blob__truncated_1", blob.TruncatedFlagColumn);
        Assert.Equal(1, ((Int32Array)b.Column("Blob__truncated")).GetValue(0));
        Assert.False(((BooleanArray)b.Column("Blob__truncated_1")).GetValue(0));
        Assert.Equal(enc.Schema.FieldsList.Select(f => f.Name), enc.Columns.Select(c => c.Name));
    }

    [Fact]
    public void Binary_at_the_limit_is_not_truncated()
    {
        var t = new DataTable();
        t.Columns.Add("b", typeof(byte[]));
        t.Rows.Add(new byte[ResultSetEncoder.BinaryLimitBytes]);
        t.Rows.Add(new byte[ResultSetEncoder.BinaryLimitBytes + 1]);
        var cells = new TruncatedCellStore();
        var (_, b) = Encode(t, cells);
        var flag = (BooleanArray)b.Column("b__truncated");
        Assert.False(flag.GetValue(0));
        Assert.True(flag.GetValue(1));
        Assert.Null(cells.Get(0, 0, 0));
        Assert.Equal(ResultSetEncoder.BinaryLimitBytes + 1, ((byte[])cells.Get(0, 1, 0)!).Length);
    }

    [Fact]
    public void Unbounded_text_over_the_limit_is_truncated_and_kept_in_full()
    {
        var t = new DataTable();
        t.Columns.Add("s", typeof(string)); // no MaxLength → unbounded
        var big = new string('x', ResultSetEncoder.TextLimitChars + 5);
        t.Rows.Add("short");
        t.Rows.Add(big);
        var cells = new TruncatedCellStore();
        var (enc, b) = Encode(t, cells);
        Assert.Equal("s__truncated", enc.Columns.Single(c => c.Name == "s").TruncatedFlagColumn);
        var s = (StringArray)b.Column("s");
        Assert.Equal("short", s.GetString(0));
        Assert.Equal(ResultSetEncoder.TextLimitChars, s.GetString(1).Length);
        Assert.True(((BooleanArray)b.Column("s__truncated")).GetValue(1));
        Assert.Equal(big, cells.Get(0, 1, 0));
    }

    [Fact]
    public void Should_flush_at_the_row_limit_and_flush_resets()
    {
        var t = new DataTable();
        t.Columns.Add("n", typeof(int));
        for (var i = 0; i < ResultSetEncoder.MaxBatchRows; i++) t.Rows.Add(i);
        using var r = t.CreateDataReader();
        var enc = new ResultSetEncoder(r, new SqlServerProvider(), new TruncatedCellStore(), 0);
        long row = 0;
        while (r.Read())
        {
            Assert.False(enc.ShouldFlush);
            enc.AppendRow(r, row++);
        }
        Assert.True(enc.ShouldFlush);
        using var batch = enc.Flush();
        Assert.Equal(ResultSetEncoder.MaxBatchRows, batch.Length);
        Assert.Equal(0, enc.PendingRows);
        Assert.False(enc.ShouldFlush);
        Assert.Equal(0, enc.EstimatedBytes);
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("bool")]
    [InlineData("binary")]
    [InlineData("time64[us]")]
    [InlineData("timestamp[us]")]
    [InlineData("timestamp[us,UTC]")]
    [InlineData("decimal128(18,2)")]
    public void Describe_names_arrow_types(string expected)
    {
        IArrowType type = expected switch
        {
            "utf8" => StringType.Default,
            "bool" => BooleanType.Default,
            "binary" => BinaryType.Default,
            "time64[us]" => new Time64Type(TimeUnit.Microsecond),
            "timestamp[us]" => new TimestampType(TimeUnit.Microsecond, (string?)null),
            "timestamp[us,UTC]" => new TimestampType(TimeUnit.Microsecond, "UTC"),
            _ => new Decimal128Type(18, 2),
        };
        Assert.Equal(expected, ResultSetEncoder.Describe(type));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("s", "s")]
    [InlineData(new byte[] { 0xAB, 0x01 }, "0xAB01")]
    [InlineData(1.5, "1.5")]
    [InlineData(new[] { 1, 2, 3 }, "{1,2,3}")]
    public void Format_value_is_culture_invariant(object? value, string expected)
    {
        var prev = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try { Assert.Equal(expected, ColumnEncoder.FormatValue(value)); }
        finally { System.Globalization.CultureInfo.CurrentCulture = prev; }
    }
}
