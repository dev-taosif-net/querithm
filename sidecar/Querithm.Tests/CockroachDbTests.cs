using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Intelligence.PgSql;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests;

/// <summary>
/// Phase D6: CockroachDB as an engine of its own (Engine / Dialect CockroachDb) over the PostgreSQL transport. No
/// server is needed here; CockroachDbIntegrationTests runs the same rules against the pinned fixture.
/// </summary>
public class CockroachDbTests
{
    readonly CockroachDbProvider _crdb = new();

    static (Services Services, RpcServer Rpc, string Dir) Host(string? devEngines)
    {
        var dir = Directory.CreateTempSubdirectory("qcrdb-").FullName;
        // Named behind the flag, as it shipped until 2026-12-14: the dev setting exposes it as the shipped build now does.
        var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines([Engine.CockroachDb], devEngines));
        var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir);
        return (services, new RpcServer(services, () => { }), dir);
    }

    [Fact]
    public void The_wire_and_store_spelling_is_cockroachDb_for_engine_and_dialect()
    {
        Assert.Equal("cockroachDb", EnumText.Of(Engine.CockroachDb));
        Assert.Equal("cockroachDb", EnumText.Of(Dialect.CockroachDb));
        Assert.True(EnumText.TryParse<Engine>("cockroachDb", out var e) && e == Engine.CockroachDb);
        Assert.Equal("\"cockroachDb\"", System.Text.Json.JsonSerializer.Serialize(Engine.CockroachDb, Json.CreateRpc()));
        // Each new engine is appended at the end: no existing member moved (stored numbers and the generated unions keep their order).
        Assert.Equal([Engine.CockroachDb, Engine.Cassandra], Enum.GetValues<Engine>()[^2..]);
        Assert.Equal([Dialect.CockroachDb, Dialect.Cql], Enum.GetValues<Dialect>()[^2..]);
    }

    [Fact]
    public async Task Behind_the_flag_CockroachDB_is_listed_hidden_and_never_saves_or_reads_its_profiles()
    {
        Assert.DoesNotContain(Engine.CockroachDb, EngineSetup.BehindFlag); // the shipped build exposes it (EngineRegistryTests)
        var (services, rpc, dir) = Host(null);
        await using (services)
        {
            var info = (await rpc.Engines()).Single(e => e.Engine == Engine.CockroachDb);
            Assert.False(info.Exposed);
            Assert.Equal((Dialect.CockroachDb, 26257, "defaultdb", "public", AuthKind.Password), (info.Dialect, info.DefaultPort, info.DefaultDatabase, info.DefaultSchema, info.DefaultAuth));
            Assert.Null(services.Sessions.Providers.TryGet(Engine.CockroachDb));
            Assert.Null(services.Sessions.Providers.ForDialect(Dialect.CockroachDb));
            var profile = new Profile { Id = "", Name = "crdb", Engine = Engine.CockroachDb, Host = "db.example.test", Auth = AuthKind.Password, Username = "app" };
            Assert.Equal("invalidProfile", (await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileSave(profile))).Code);
            // A CockroachDB connection string is read by PostgreSQL's rules while CockroachDB is hidden, never as CockroachDB.
            var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
            var r = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "Host=db.example.test;Port=26257;Database=defaultdb;Username=app" });
            Assert.Equal(Engine.Pg, r.Profile.Engine);
        }
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task The_dev_setting_exposes_CockroachDB_with_its_own_dialect_provider_and_connection_strings()
    {
        var (services, rpc, dir) = Host("cockroachDb");
        await using (services)
        {
            Assert.True((await rpc.Engines()).Single(e => e.Engine == Engine.CockroachDb).Exposed);
            Assert.IsType<CockroachDbProvider>(services.Sessions.Providers.ForDialect(Dialect.CockroachDb));
            Assert.IsType<CockroachDbLanguageService>(services.Sessions.Providers.Get(Engine.CockroachDb).Language);
            var saved = await rpc.ProfileSave(new Profile { Id = "", Name = "crdb", Engine = Engine.CockroachDb, Host = "db.example.test", Auth = AuthKind.Password, Username = "app" });
            Assert.Null(Assert.Single(await rpc.ProfileList(), p => p.Id == saved.Id).Unsupported);
            // CockroachDB's default port says CockroachDB; PostgreSQL's still says PostgreSQL.
            var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
            var crdb = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "Host=h;Port=26257;Database=defaultdb;Username=app" });
            Assert.Equal(Engine.CockroachDb, crdb.Profile.Engine);
            var pg = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "Host=h;Port=5432;Database=postgres;Username=app" });
            Assert.Equal(Engine.Pg, pg.Profile.Engine);
        }
        Directory.Delete(dir, true);
    }

    // OPEN-ITEMS 2026-12-08 (nits (4)): a pasted Kerberos Service Name leaves a CockroachDB profile on its password sign-in.
    [Theory]
    [InlineData("Host=h;Port=26257;Username=app;Kerberos Service Name=postgres")]
    [InlineData("Host=h;Port=26257;Username=app;Password=pw;Kerberos Service Name=postgres")]
    [InlineData("postgresql://app@h:26257/defaultdb?krbsrvname=postgres")]
    public void A_pasted_Kerberos_service_name_keeps_the_password_sign_in(string text)
    {
        var basis = new Profile { Id = "", Name = "", Engine = Engine.CockroachDb, Auth = AuthKind.Password };
        var r = _crdb.ParseConnectionString(text, basis);
        Assert.Equal(AuthKind.Password, r.Profile.Auth);
        Assert.False(r.Profile.Options?.ContainsKey("kerberosServiceName") ?? false);
        Assert.Contains("Kerberos Service Name", r.NotApplied);
        Assert.Null(_crdb.ValidateProfile(r.Profile with { Name = "crdb", Host = "h" }));
    }

    public static TheoryData<Feature> Features
    {
        get
        {
            var data = new TheoryData<Feature>();
            foreach (var f in Enum.GetValues<Feature>()) data.Add(f);
            return data;
        }
    }

    /// <summary>The features proven on the fixture (each with its integration tests); every other one is refused.</summary>
    static readonly HashSet<Feature> Proven = [Feature.Transactions, Feature.ChangeDatabase, Feature.References, Feature.DataEdit, Feature.Import, Feature.SchemaCompare, Feature.SchemaCompareApply, Feature.DataCompare, Feature.DataCompareApply, Feature.Monitor];

    [Theory]
    [MemberData(nameof(Features))]
    public void Every_feature_not_proven_on_the_fixture_refuses_with_a_reason_that_names_CockroachDB(Feature feature)
    {
        var info = FeatureGuard.Info(_crdb, feature);
        if (Proven.Contains(feature))
        {
            Assert.Null(_crdb.FeatureRefusal(feature));
            Assert.True(info.Available);
            return;
        }
        Assert.False(info.Available);
        Assert.Contains("CockroachDB", info.Reason);
        var ex = Assert.Throws<QuerithmException>(() => FeatureGuard.Require(_crdb, feature));
        Assert.Equal("unsupported", ex.Code);
        Assert.Equal(info.Reason, ex.Message);
    }

    [Fact]
    public void Grid_edit_refuses_shapes_as_PostgreSQL_does_and_no_debugger_or_trace_is_offered()
    {
        Assert.Null(_crdb.ResultEditRefusal("SELECT * FROM t", 0, null));
        Assert.Equal(new Querithm.Providers.Postgres.PostgresProvider().ResultEditRefusal("SELECT * FROM t UNION SELECT * FROM t", 0, null), _crdb.ResultEditRefusal("SELECT * FROM t UNION SELECT * FROM t", 0, null));
        Assert.NotNull(_crdb.ResultEditRefusal("SELECT * FROM t UNION SELECT * FROM t", 0, null));
        Assert.Equal(("mvcc", "crdb_internal_mvcc_timestamp"), _crdb.DataEdit.Token(new SnapObject { Id = 1, Schema = "s", Name = "t", Kind = ObjectKind.Table }));
        Assert.Equal("t.crdb_internal_mvcc_timestamp::STRING", _crdb.DataEdit.TokenText("t", "crdb_internal_mvcc_timestamp"));
        Assert.Equal("crdb_internal_mvcc_timestamp = $3::DECIMAL", _crdb.DataEdit.TokenMatch("", "crdb_internal_mvcc_timestamp", "$3"));
        Assert.False(_crdb.DataEdit.Comparable("geometry"));
        Assert.True(_crdb.DataEdit.Comparable("numeric(12,2)"));
        Assert.Null(_crdb.Debugger);
        Assert.Null(_crdb.Trace);
        Assert.IsType<CockroachDbActivity>(_crdb.Activity);
    }

    [Theory]
    [InlineData(AuthKind.Password, LocationKind.Server, true)]
    [InlineData(AuthKind.Sql, LocationKind.Server, true)]
    [InlineData(AuthKind.Kerberos, LocationKind.Server, false)]
    [InlineData(AuthKind.EntraToken, LocationKind.Server, false)]
    [InlineData(AuthKind.None, LocationKind.Server, false)]
    [InlineData(AuthKind.Password, LocationKind.File, false)]
    public void A_profile_signs_in_with_a_password_on_a_server(AuthKind auth, LocationKind location, bool ok)
    {
        var refusal = _crdb.ValidateProfile(new Profile { Id = "x", Name = "n", Engine = Engine.CockroachDb, Host = "h", Auth = auth, Location = location });
        Assert.Equal(ok, refusal == null);
    }

    [Fact]
    public void The_connection_string_takes_CockroachDB_defaults_TLS_on_and_no_cleartext_password()
    {
        var b = new NpgsqlConnectionStringBuilder(_crdb.BuildConnectionString(
            new Profile { Id = "x", Name = "n", Engine = Engine.CockroachDb, Host = "db.example.test", Auth = AuthKind.Password, Username = "app" }, "pw", null));
        Assert.Equal((26257, "defaultdb", SslMode.Require, false), (b.Port, b.Database, b.SslMode, b.Pooling));
        Assert.DoesNotContain("Password", b.RequireAuth ?? "", StringComparison.Ordinal);
        Assert.Equal("pw", b.Password);
        // A profile's own port and database win; TLS is weakened only when the profile says so.
        var own = new NpgsqlConnectionStringBuilder(_crdb.BuildConnectionString(
            new Profile { Id = "x", Name = "n", Engine = Engine.CockroachDb, Host = "h", Port = 26000, DatabaseDefault = "bank", Auth = AuthKind.Password, TlsMode = TlsMode.VerifyFull }, null, "other"));
        Assert.Equal((26000, "other", SslMode.VerifyFull), (own.Port, own.Database, own.SslMode));
        // SSH: one TCP host, CockroachDB's port by default; Verify full keeps the real host name for the certificate.
        Assert.Equal(("h", 26257, (string?)null), _crdb.TunnelTarget(new Profile { Id = "x", Name = "n", Engine = Engine.CockroachDb, Host = "h", Auth = AuthKind.Password }));
        var (routed, _) = _crdb.RouteThrough(new Profile { Id = "x", Name = "n", Engine = Engine.CockroachDb, Host = "cockroach", Auth = AuthKind.Password, TlsMode = TlsMode.VerifyFull }, "127.0.0.1", 40001);
        Assert.Equal(("127.0.0.1", 40001, "cockroach"), (routed.Host, routed.Port, routed.Options?["tunnelTlsHost"]));
    }

    [Theory]
    [InlineData("CockroachDB CCL v26.2.13 (x86_64-pc-linux-gnu, built 2026/12/03 00:26:40, go1.25.13)", true, "26.2.13", 26)]
    [InlineData("CockroachDB OSS v23.1.0 (aarch64)", true, "23.1.0", 23)]
    [InlineData("PostgreSQL 16.4 on x86_64-pc-linux-gnu", false, null, null)]
    [InlineData(null, false, null, null)]
    public void Product_detection_reads_version_and_refuses_PostgreSQL(string? text, bool crdb, string? version, int? major)
    {
        Assert.Equal((crdb, version), CockroachDbProvider.ParseVersion(text));
        Assert.Equal(major, CockroachDbProvider.Major(version));
    }

    /// <summary>The open reads the product from the crdb_version sign-in parameter and runs <c>version()</c> only without it.</summary>
    [Theory]
    [InlineData("CockroachDB CCL v26.2.13 (x86_64-pc-linux-gnu, built 2026/12/03 00:26:40, go1.25.13)", "CockroachDB CCL v25.4.1 (x86_64)", "26.2.13", false)]
    [InlineData(null, "CockroachDB CCL v25.4.1 (x86_64)", "25.4.1", true)] // no parameter: one round trip
    [InlineData("26.2.13", "CockroachDB CCL v26.2.13 (x86_64)", "26.2.13", true)] // a shape not read as CockroachDB's: version() decides
    public async Task Product_detection_reads_the_sign_in_parameter_before_any_round_trip(string? parameter, string versionText, string expected, bool roundTrip)
    {
        var asked = new List<string>();
        await using var conn = new Querithm.Tests.Fakes.FakeDbConnection((cmd, _) =>
        {
            asked.Add(cmd.CommandText);
            return Task.FromResult(Querithm.Tests.Fakes.FakeResult.Value(versionText));
        });
        await conn.OpenAsync();
        var parameters = new Dictionary<string, string> { ["server_version"] = "13.0.0" };
        if (parameter != null) parameters["crdb_version"] = parameter;
        var product = await CockroachDbProvider.DetectAsync(conn, parameters, CancellationToken.None);
        Assert.Equal(("CockroachDB", expected), (product.Name, product.Version));
        Assert.Equal(roundTrip ? new[] { "SELECT version()" } : [], asked);
    }

    [Fact]
    public async Task Product_detection_without_the_parameter_still_refuses_a_postgresql_server()
    {
        await using var conn = new Querithm.Tests.Fakes.FakeDbConnection((_, _) => Task.FromResult(Querithm.Tests.Fakes.FakeResult.Value("PostgreSQL 17.2 on x86_64-pc-linux-gnu")));
        await conn.OpenAsync();
        var ex = await Assert.ThrowsAsync<CockroachDbProvider.NotCockroachDbException>(() =>
            CockroachDbProvider.DetectAsync(conn, new Dictionary<string, string> { ["server_version"] = "17.2" }, CancellationToken.None));
        Assert.Equal(CockroachDbProvider.NotCockroachRefusal, ex.Message);
    }

    static PostgresException Pg(string sqlState, string text = "restart transaction: TransactionRetryWithProtoRefreshError") =>
        new(text, "ERROR", "ERROR", sqlState);

    [Fact]
    public void A_retry_error_and_an_ambiguous_commit_say_what_happened_and_that_nothing_is_run_again()
    {
        var retry = Assert.Single(_crdb.TranslateException(Pg("40001"))).Message;
        Assert.StartsWith(CockroachDbErrors.RetryExplanation, retry);
        Assert.Contains("40001: restart transaction", retry);
        Assert.Contains("does not run it again", retry);
        var ambiguous = Assert.Single(_crdb.TranslateException(Pg("40003", "result is ambiguous"))).Message;
        Assert.StartsWith(CockroachDbErrors.AmbiguousExplanation, ambiguous);
        Assert.Contains("may or may not have been saved", ambiguous);
        var other = Assert.Single(_crdb.TranslateException(Pg("23505", "duplicate key value"))).Message;
        Assert.Equal("23505: duplicate key value", other);
        Assert.Equal(CockroachDbProvider.NotCockroachRefusal,
            Assert.Single(_crdb.TranslateException(new CockroachDbProvider.NotCockroachDbException(CockroachDbProvider.NotCockroachRefusal))).Message);
    }

    /// <summary>
    /// Since CockroachDB left the dev setting (2026-12-14), a PostgreSQL profile refuses a CockroachDB server: CockroachDB names
    /// itself in a crdb_version run-time parameter at sign-in, which PostgreSQL never sends. The refusal reaches the user as written.
    /// </summary>
    [Fact]
    public void A_postgresql_profile_tells_a_CockroachDB_server_by_its_sign_in_parameters()
    {
        Assert.True(PostgresProvider.IsCockroachDb(new Dictionary<string, string> { ["server_version"] = "13.0.0", ["crdb_version"] = "CockroachDB CCL v26.2.13" }));
        Assert.False(PostgresProvider.IsCockroachDb(new Dictionary<string, string> { ["server_version"] = "17.2", ["application_name"] = "Querithm" }));
        Assert.False(PostgresProvider.IsCockroachDb(new Dictionary<string, string>()));
        Assert.Contains("Use a CockroachDB connection", PostgresProvider.CockroachDbUnderPostgresRefusal);
        Assert.Equal(PostgresProvider.CockroachDbUnderPostgresRefusal,
            Assert.Single(new PostgresProvider().TranslateException(new NotSupportedException(PostgresProvider.CockroachDbUnderPostgresRefusal))).Message);
    }

    /// <summary>
    /// The switch behind the refusal above, without a server: a PostgreSQL provider refuses CockroachDB, and the one the
    /// CockroachDB provider opens through accepts it (before this, only the Docker integration test covered either side).
    /// The open itself needs a real sign-in (Npgsql loads the server's types inside OpenAsync), which the integration tests
    /// run: <c>CockroachDbIntegrationTests</c> "…PostgreSQL_profile_pointed_at_CockroachDB…".
    /// </summary>
    [Fact]
    public void Only_the_provider_inside_the_CockroachDB_provider_accepts_a_CockroachDB_server()
    {
        Assert.False(new PostgresProvider().AcceptsCockroachDb);
        var inner = typeof(CockroachDbProvider).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Where(f => f.FieldType == typeof(PostgresProvider)).Select(f => (PostgresProvider)f.GetValue(_crdb)!).ToArray();
        Assert.True(Assert.Single(inner).AcceptsCockroachDb);
    }

    [Fact]
    public async Task A_read_of_Querithm_s_own_is_retried_on_40001_only_and_at_most_three_times()
    {
        var calls = 0;
        Assert.Equal(7, await CockroachDbErrors.ReadAsync(_ => ++calls < 3 ? throw Pg("40001") : Task.FromResult(7), CancellationToken.None, _ => TimeSpan.Zero));
        Assert.Equal(3, calls);
        calls = 0;
        await Assert.ThrowsAsync<PostgresException>(() => CockroachDbErrors.ReadAsync<int>(_ => { calls++; throw Pg("40001"); }, CancellationToken.None, _ => TimeSpan.Zero));
        Assert.Equal(CockroachDbErrors.MaxReadAttempts, calls);
        // An ambiguous result, or any other error, is never run again.
        foreach (var state in new[] { "40003", "42501", "57014" })
        {
            calls = 0;
            await Assert.ThrowsAsync<PostgresException>(() => CockroachDbErrors.ReadAsync<int>(_ => { calls++; throw Pg(state); }, CancellationToken.None, _ => TimeSpan.Zero));
            Assert.Equal(1, calls);
        }
    }

    [Theory]
    [InlineData("NoTxn", TxState.None)]
    [InlineData("Open", TxState.Open)]
    [InlineData("Aborted", TxState.Open)]
    [InlineData("CommitWait", TxState.Open)]
    [InlineData("Something new", TxState.Unknown)]
    [InlineData(null, TxState.Unknown)]
    public void Transaction_state_comes_from_the_transaction_status_setting(string? status, TxState state) =>
        Assert.Equal(state, CockroachDbTransactions.Parse(status));

    [Fact]
    public void DDL_commits_an_open_transaction_on_CockroachDB()
    {
        var t = CockroachDbTransactions.Instance.Traits;
        Assert.True(t.DdlCommitsImplicitly);
        Assert.True(t.Savepoints && t.ReleaseSavepoint && t.FailedStatementAbortsTransaction);
    }

    // ---- text plans ----

    internal const string EstimatedPlan = """
        distribution: local
        vectorized: true

        • top-k
        │ columns: (id, count)
        │ estimated row count: 1
        │ k: 5
        │
        └── • group (streaming)
            │ columns: (id, count_rows)
            │ estimated row count: 1
            │
            └── • lookup join (inner)
                │ columns: (pid, id, name)
                │ estimated row count: 1
                │ table: p@p_pkey
                │ equality cols are key
                │
                └── • scan
                      columns: (pid)
                      estimated row count: 1,000 (100% of the table; stats collected 1 minute ago)
                      table: c@c_pid_idx
                      spans: FULL SCAN
        """;

    internal const string ActualPlan = """
        planning time: 1ms
        execution time: 2ms
        distribution: local
        vectorized: true
        kv cpu time: 476µs
        sql cpu time: 271µs
        isolation level: serializable

        • union all
        │ sql nodes: n1
        │ execution time: 6µs
        │ actual row count: 250
        │ estimated row count: 2
        │
        ├── • scan
        │     actual row count: 125
        │     estimated row count: 1 (missing stats)
        │     table: p@p_pkey
        │     spans: [/1 - /9]
        │
        └── • scan
              execution time: 1.5ms
              actual row count: 125
              estimated row count: 100
              table: c@c_pkey
              spans: FULL SCAN
        """;

    [Fact]
    public void An_estimated_text_plan_becomes_the_operator_tree_with_rows_objects_and_warnings()
    {
        var st = CockroachDbPlans.ParseOne(EstimatedPlan, "SELECT …");
        var root = st.Root!;
        Assert.Equal("top-k", root.Operator);
        Assert.Equal(1, root.EstRows);
        var group = Assert.Single(root.Children);
        Assert.Equal("group (streaming)", group.PhysicalOp);
        var join = Assert.Single(group.Children);
        Assert.Equal(("lookup join (inner)", "p@p_pkey"), (join.Operator, join.ObjectName));
        Assert.Equal("equality cols are key", join.Properties["flags"]);
        var scan = Assert.Single(join.Children);
        Assert.Equal((1000d, "c@c_pid_idx"), (scan.EstRows, scan.ObjectName));
        Assert.Contains(scan.Warnings, w => w.Kind == "fullScan");
        Assert.Empty(scan.Children);
        Assert.Contains("distribution: local", st.Warnings);
        Assert.Null(st.ElapsedMs);
        Assert.Equal(new[] { "0", "1", "2", "3" }, new[] { root.Id, group.Id, join.Id, scan.Id });
    }

    [Fact]
    public void An_actual_text_plan_carries_actual_rows_times_and_misestimates()
    {
        var st = CockroachDbPlans.ParseOne(ActualPlan, null);
        Assert.Equal(2, st.ElapsedMs);
        Assert.Equal(0.747, st.CpuMs!.Value, 3);
        var root = st.Root!;
        Assert.Equal((250d, 2d, 0.006), (root.ActualRows!.Value, root.EstRows, Math.Round(root.ElapsedMs!.Value, 3)));
        Assert.Contains(root.Warnings, w => w.Kind == "cardinality");
        Assert.Equal(2, root.Children.Length);
        Assert.Contains(root.Children[0].Warnings, w => w.Kind == "missingStats");
        Assert.Equal(1.5, root.Children[1].ElapsedMs);
        Assert.Contains(root.Children[1].Warnings, w => w.Kind == "fullScan");
    }

    [Theory]
    [InlineData("146µs", 0.146)]
    [InlineData("2ms", 2.0)]
    [InlineData("1.5s", 1500.0)]
    [InlineData("1m2s", 62000.0)]
    [InlineData("12ns", 0.000012)]
    [InlineData("soon", null)]
    [InlineData("", null)]
    public void Durations_read_CockroachDB_s_units(string text, double? ms)
    {
        var v = CockroachDbPlans.Duration(text);
        if (ms == null) Assert.Null(v);
        else Assert.Equal(ms.Value, v!.Value, 9);
    }

    [Fact]
    public void Plan_text_opened_from_a_cell_is_parsed_and_junk_or_a_too_deep_tree_is_refused()
    {
        var dir = Directory.CreateTempSubdirectory("qcrdb-plan-").FullName;
        try
        {
            var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "cockroachDb"));
            var two = EstimatedPlan + CockroachDbPlans.StatementSeparator + ActualPlan;
            var parsed = PlanParsing.Parse(registry, new PlanParseParams { Engine = Engine.CockroachDb, Raw = two });
            Assert.Equal(("crdb-text", 2), (parsed.Format, parsed.Plan.Statements.Length));
            Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => PlanParsing.Parse(registry, new PlanParseParams { Engine = Engine.CockroachDb, Raw = "not a plan" })).Code);
            var deep = string.Concat(Enumerable.Range(0, CockroachDbPlans.MaxDepth + 2).Select(i => new string(' ', i * 4) + "• render\n"));
            Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => PlanParsing.Parse(registry, new PlanParseParams { Engine = Engine.CockroachDb, Raw = deep })).Code);
            // A bullet inside a property value is not an operator; two roots are not one plan.
            Assert.Equal("filter", CockroachDbPlans.ParseOne("• filter\n│ filter: name = '•'\n", null).Root!.Operator);
            Assert.Throws<FormatException>(() => CockroachDbPlans.ParseOne("• scan\n• scan\n", null));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("CREATE TABLE t (id INT8 PRIMARY KEY)")]
    [InlineData("TRUNCATE t")]
    [InlineData("ALTER TABLE t ADD COLUMN v INT8")]
    [InlineData("SELECT 1; DROP TABLE t")]
    [InlineData("IMPORT INTO t CSV DATA ('nodelocal://1/x.csv')")]
    public void An_actual_plan_of_DDL_is_refused_since_CockroachDB_commits_the_transaction_first(string sql)
    {
        Assert.Equal(CockroachDbPlans.DdlActualPlanRefusal, _crdb.Plans.Refusal(sql, PlanMode.Actual));
        Assert.Null(_crdb.Plans.Refusal(sql, PlanMode.Estimated));
    }

    [Fact]
    public void An_actual_plan_of_a_query_or_DML_is_allowed() =>
        Assert.Null(_crdb.Plans.Refusal("DELETE FROM t WHERE id = 1; SELECT * FROM t", PlanMode.Actual));

    // ---- the CockroachDB dialect ----

    [Theory]
    [InlineData("SET CLUSTER SETTING sql.defaults.distsql = off", "crdbClusterSetting")]
    [InlineData("reset cluster setting kv.rangefeed.enabled", "crdbClusterSetting")]
    [InlineData("BACKUP DATABASE bank INTO 'nodelocal://1/backups'", "crdbExport")]
    [InlineData("EXPORT INTO CSV 'nodelocal://1/x' FROM SELECT * FROM t", "crdbExport")]
    [InlineData("CREATE CHANGEFEED FOR TABLE t INTO 'kafka://h:9092'", "crdbExport")]
    [InlineData("EXPERIMENTAL CHANGEFEED FOR t", "crdbExport")]
    [InlineData("CREATE SCHEDULE s FOR BACKUP INTO 'nodelocal://1/b' RECURRING '@daily'", "crdbExport")]
    [InlineData("CREATE EXTERNAL CONNECTION c AS 'nodelocal://1/x'", "crdbExport")]
    [InlineData("RESTORE DATABASE bank FROM LATEST IN 'nodelocal://1/backups'", "crdbRestore")]
    [InlineData("IMPORT INTO t (a, b) CSV DATA ('nodelocal://1/x.csv')", "crdbImport")]
    [InlineData("CANCEL JOB 12345", "crdbControl")]
    [InlineData("CANCEL SESSIONS SELECT session_id FROM [SHOW SESSIONS]", "crdbControl")]
    [InlineData("PAUSE JOBS FOR SCHEDULES SELECT 1", "crdbControl")]
    [InlineData("SELECT 1;\nRESUME JOB 7", "crdbControl")]
    [InlineData("PREPARE q AS SET CLUSTER SETTING sql.defaults.distsql = off", "crdbClusterSetting")]
    [InlineData("EXPLAIN ANALYZE SET CLUSTER SETTING sql.defaults.distsql = off", "crdbClusterSetting")]
    [InlineData("PREPARE b AS BACKUP INTO 's3://b/x'", "crdbExport")]
    [InlineData("EXPLAIN ANALYZE (VERBOSE) CANCEL JOB 1", "crdbControl")]
    [InlineData("WITH b AS (BACKUP DATABASE d INTO 'nodelocal://1/b') SELECT * FROM b", "crdbExport")]
    [InlineData("WITH r AS MATERIALIZED (RESTORE DATABASE d FROM LATEST IN 'nodelocal://1/b') SELECT * FROM r", "crdbRestore")]
    [InlineData("SELECT * FROM [IMPORT INTO t CSV DATA ('nodelocal://1/x.csv')]", "crdbImport")]
    [InlineData("TRUNCATE t", "truncate")]
    [InlineData("DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("DROP TABLE t", "drop")]
    public void CockroachDB_statements_the_guard_must_stop_are_findings(string sql, string rule)
    {
        var c = _crdb.Language.Classify(sql);
        Assert.Contains(rule, c.Destructive.Select(f => f.Rule));
        Assert.Null(c.Refusal);
    }

    [Theory]
    [InlineData("SELECT * FROM t AS OF SYSTEM TIME '-10s'")]
    [InlineData("UPSERT INTO t (id, v) VALUES (1, 'a')")]
    [InlineData("SHOW CLUSTER SETTING diagnostics.reporting.enabled")]
    [InlineData("SELECT 'BACKUP DATABASE x' AS s")]
    [InlineData("SET search_path = app, public")]
    [InlineData("SHOW JOBS")]
    public void Reads_and_ordinary_writes_carry_no_CockroachDB_finding(string sql)
    {
        var c = _crdb.Language.Classify(sql);
        Assert.DoesNotContain(c.Destructive, f => f.Rule.StartsWith("crdb", StringComparison.Ordinal));
        Assert.Null(c.Refusal);
    }

    [Theory]
    [InlineData("USE bank")]
    [InlineData("use \"Bank\";")]
    [InlineData("SET database = bank")]
    [InlineData("set DATABASE to bank")]
    [InlineData("SET SESSION database = bank")]
    [InlineData("SET LOCAL \"database\" = bank")]
    [InlineData("RESET database")]
    [InlineData("SELECT 1; USE bank; SELECT 2")]
    [InlineData("SELECT set_config('database', 'bank', false)")]
    [InlineData("SELECT pg_catalog.set_config('DATABASE', 'bank', true)")]
    [InlineData("SELECT \"set_config\"(E'database', 'bank', false)")]
    [InlineData("SELECT set_config(lower('DATABASE'), 'bank', false)")]
    [InlineData("PREPARE p AS USE bank; EXECUTE p")]
    [InlineData("CREATE FUNCTION sw() RETURNS STRING LANGUAGE SQL AS 'SELECT set_con'\n'fig(''database'', ''bank'', false)'")]
    [InlineData("PREPARE p (STRING) AS SET database = bank")]
    [InlineData("EXPLAIN ANALYZE SET database = bank")]
    [InlineData("SELECT set_config(e'\\x64atabase', 'bank', false)")]
    [InlineData("SELECT set_config(U&'d\\0061tabase', 'bank', false)")]
    [InlineData("DO $$ BEGIN PERFORM set_config('database', 'bank', false); END $$")]
    [InlineData("CREATE FUNCTION sw() RETURNS STRING LANGUAGE SQL AS $f$ SELECT set_config('database', 'bank', false) $f$")]
    [InlineData("CREATE FUNCTION sw() RETURNS STRING LANGUAGE SQL AS 'SELECT set_config(''database'', ''bank'', false)'")]
    [InlineData("DO E'BEGIN PERFORM set\\x5fconfig(''database'', ''bank'', false); END'")]
    [InlineData("WITH a AS (SELECT 1) SELECT * FROM a; PREPARE q AS USE bank")]
    public void Switching_the_connection_s_database_is_refused_with_the_reason(string sql)
    {
        var c = _crdb.Language.Classify(sql);
        Assert.Equal(CockroachDbLanguageService.DatabaseSwitchRefusal, c.Refusal);
    }

    [Theory]
    [InlineData("SELECT 'USE bank'")]
    [InlineData("-- USE bank\nSELECT 1")]
    [InlineData("SELECT database FROM t")]
    [InlineData("SHOW database")]
    [InlineData("SELECT set_config('application_name', 'x', false)")]
    [InlineData("SELECT current_setting('database')")]
    [InlineData("DO $$ BEGIN PERFORM set_config('application_name', 'x', false); END $$")]
    [InlineData("SELECT * FROM f() AS (use INT8)")]
    [InlineData("SELECT * FROM [SELECT 1 AS use]")]
    // Review of the QA fix: array subscripts and literals are not statement sources.
    [InlineData("SELECT a[use] FROM t")]
    [InlineData("SELECT ARRAY[use, b] FROM t")]
    [InlineData("SELECT ARRAY[set, reset] FROM t")]
    [InlineData("SELECT a[use + 1] FROM t")]
    public void Database_switch_words_in_text_comments_or_reads_are_not_refused(string sql) =>
        Assert.Null(_crdb.Language.Classify(sql).Refusal);

    // Review of the QA fix: a statement source read whole is not read a second time from the outer statement.
    [Theory]
    [InlineData("SELECT * FROM [WITH x AS (BACKUP INTO 'nodelocal://1/b') SELECT 1]", "crdbExport")]
    [InlineData("SELECT * FROM [DELETE FROM t RETURNING 1]", "deleteWithoutWhere")]
    public void A_finding_inside_a_statement_source_is_listed_once(string sql, string rule) =>
        Assert.Single(_crdb.Language.Classify(sql).Destructive, f => f.Rule == rule);

    [Theory]
    [InlineData("SELECT ARRAY[1, 2], a[i], a[i + 1], ARRAY['x'], a[1:2], ARRAY[c::INT8] FROM t")]
    [InlineData("SELECT a[delete - 1], a[update * 2] FROM t")]
    [InlineData("SELECT ARRAY[update IS NULL], ARRAY[delete AND x] FROM t")]
    [InlineData("SELECT ARRAY[update, set] FROM (SELECT 1 AS update, 2 AS set) AS s")] // review round 5: two columns
    [InlineData("SELECT ARRAY[update = set] FROM (SELECT 1 AS update, 2 AS set) AS s")] // OPEN-ITEMS 2026-12-09: an operator between them
    [InlineData("SELECT a[update || set] FROM t")]
    // Review round 3: a source whose statement has a WHERE, or no WHERE to need, is one batch and no finding.
    [InlineData("SELECT * FROM [UPDATE t SET a = 1 WHERE id = 5 RETURNING a]")]
    [InlineData("SELECT * FROM [INSERT INTO t SELECT * FROM s RETURNING id]")]
    [InlineData("SELECT * FROM [UPSERT INTO t SELECT * FROM s RETURNING id]")]
    [InlineData("SELECT * FROM [INSERT INTO t VALUES (1) ON CONFLICT (id) DO UPDATE SET a = 2 RETURNING id]")]
    public void Array_literals_and_subscripts_are_no_findings(string sql)
    {
        var c = _crdb.Language.Classify(sql);
        Assert.Empty(c.Destructive);
        Assert.Single(c.Batches); // a statement source's own SET, SELECT or UPDATE does not split the statement
    }

    // Review round 3: ';' still ends a statement inside an unclosed '[', so a statement after it is never hidden in one batch.
    [Fact]
    public void A_semicolon_ends_the_statement_even_inside_an_unclosed_bracket()
    {
        var c = _crdb.Language.Classify("SELECT a[1 FROM t; DROP TABLE t");
        Assert.Equal(2, c.Batches.Length);
        Assert.Contains(c.Destructive, f => f.Rule == "drop");
    }

    // OPEN-ITEMS 2026-12-09: an unclosed '[' no longer holds the statements below it: its hold ends at a line that starts
    // with a statement keyword (read as the bracket's own statement would read it).
    [Theory]
    [InlineData("SELECT a[\nSELECT 1", 2)]
    [InlineData("SELECT a[1\nDROP TABLE t", 2)]
    [InlineData("SELECT ARRAY[1\nUPDATE t SET a = 1 WHERE id = 2", 2)]
    [InlineData("SELECT * FROM [UPDATE t SET a = 1 WHERE id = 1 RETURNING a\nDELETE FROM u WHERE id = 2", 2)]
    [InlineData("SELECT * FROM [SELECT 1\nSELECT 2", 2)]
    // A source's own clauses on their own lines keep it whole.
    [InlineData("SELECT * FROM [UPDATE t\nSET a = 1\nWHERE id = 5\nRETURNING a]", 1)]
    [InlineData("SELECT * FROM [\nUPDATE t SET a = 1 WHERE id = 5 RETURNING a]", 1)]
    [InlineData("SELECT * FROM [INSERT INTO t\nSELECT * FROM s RETURNING id]", 1)]
    [InlineData("SELECT * FROM [SELECT a FROM t\nUNION\nSELECT b FROM u]", 1)]
    [InlineData("SELECT * FROM [SHOW JOBS]\nWHERE status = 'paused'", 1)]
    [InlineData("SELECT a[\ni + 1] FROM t", 1)]
    public void An_unclosed_bracket_holds_no_line_that_starts_a_statement(string sql, int batches) =>
        Assert.Equal(batches, _crdb.Language.Classify(sql).Batches.Length);

    // OPEN-ITEMS 2026-12-09 nits (4): a prepared INSERT / UPSERT keeps its SELECT.
    [Theory]
    [InlineData("PREPARE p AS UPSERT INTO t SELECT * FROM s", 1)]
    [InlineData("PREPARE p AS INSERT INTO t\nSELECT * FROM s", 1)]
    [InlineData("PREPARE p AS UPSERT INTO t VALUES (1)\nSELECT 2", 2)]
    public void A_prepared_insert_or_upsert_keeps_its_select(string sql, int batches) =>
        Assert.Equal(batches, _crdb.Language.Classify(sql).Batches.Length);

    [Fact]
    public void A_statement_below_an_unclosed_bracket_is_classified_on_its_own()
    {
        var c = _crdb.Language.Classify("SELECT a[\nDELETE FROM t");
        Assert.Equal(2, c.Batches.Length);
        Assert.Contains(c.Destructive, f => f.Rule == "deleteWithoutWhere");
    }

    [Theory]
    [InlineData("TRUNCATE t")]
    [InlineData("IMPORT INTO t CSV DATA ('x')")]
    [InlineData("RESTORE TABLE t FROM LATEST IN 'x'")]
    [InlineData("CREATE TABLE t (id INT8)")]
    [InlineData("REFRESH MATERIALIZED VIEW mv")]
    [InlineData("REASSIGN OWNED BY a TO b")]
    [InlineData("WITH r AS (RESTORE TABLE t FROM LATEST IN 'x') SELECT * FROM r")]
    public void Statements_CockroachDB_runs_as_schema_changes_count_as_DDL(string sql) =>
        Assert.True(_crdb.Language.Classify(sql).HasDdl);

    [Theory]
    [InlineData("SET CLUSTER SETTING sql.defaults.distsql = off")]
    [InlineData("RESET CLUSTER SETTING kv.rangefeed.enabled")]
    [InlineData("SHOW CLUSTER SETTING diagnostics.reporting.enabled")]
    [InlineData("SHOW CREATE TABLE app.users")]
    [InlineData("SELECT create_statement FROM [SHOW CREATE app.users]")]
    [InlineData("SHOW PUBLIC CLUSTER SETTINGS")]
    [InlineData("SHOW ALL CLUSTER SETTINGS")]
    [InlineData("SHOW CLUSTER SETTING sql.defaults.distsql FOR VIRTUAL CLUSTER app")]
    [InlineData("ALTER TABLE t SPLIT AT SELECT generate_series(1, 10)")]
    [InlineData("ALTER TABLE t UNSPLIT AT SELECT 5")]
    [InlineData("CANCEL SESSIONS SELECT session_id FROM [SHOW SESSIONS] WHERE user_name = 'x'")]
    [InlineData("CANCEL QUERIES SELECT query_id FROM [SHOW CLUSTER QUERIES]")]
    [InlineData("PAUSE JOBS FOR SCHEDULES SELECT id FROM [SHOW SCHEDULES]")]
    [InlineData("RESUME JOBS SELECT job_id FROM [SHOW JOBS] WHERE status = 'paused'")]
    [InlineData("DROP SCHEDULES SELECT id FROM [SHOW SCHEDULES]")]
    [InlineData("CANCEL QUERIES IF EXISTS SELECT query_id FROM [SHOW CLUSTER QUERIES]")]
    [InlineData("RESUME JOBS FOR SCHEDULES SELECT id FROM [SHOW SCHEDULES]")]
    [InlineData("SHOW JOBS WHEN COMPLETE SELECT job_id FROM [SHOW JOBS]")]
    [InlineData("PAUSE ALL JOBS FOR SCHEDULES\nSELECT id FROM [SHOW SCHEDULES]")]
    [InlineData("ALTER TABLE t EXPERIMENTAL_RELOCATE LEASE SELECT 1, 1")]
    [InlineData("ALTER TABLE t RELOCATE VOTERS SELECT ARRAY[1, 2, 3], 1")]
    [InlineData("SELECT * FROM [SHOW PUBLIC CLUSTER SETTINGS]")]
    [InlineData("PREPARE p AS EXPLAIN SET CLUSTER SETTING sql.defaults.distsql = off")]
    public void CockroachDB_statement_forms_with_a_statement_word_inside_stay_one_statement(string sql) =>
        Assert.Single(_crdb.Language.Classify(sql).Batches);

    [Theory]
    [InlineData("SELECT * FROM show\nCREATE TABLE t (id INT8 PRIMARY KEY)")]
    [InlineData("SELECT * FROM app.show\nCREATE TABLE t (id INT8 PRIMARY KEY)")]
    [InlineData("SELECT x AS set\nCLUSTER t")]
    [InlineData("DROP TABLE jobs\nSELECT 1")]
    [InlineData("SET work_mem = '1GB'\nCLUSTER settings")]
    public void A_name_show_or_set_before_a_statement_on_the_next_line_still_ends_its_statement(string sql)
    {
        // Review of D6: the SHOW CREATE / SET CLUSTER rule holds only when that word opens the statement (PostgreSQL's
        // reading, the same splitter).
        Assert.Equal(2, new PgLanguageService().Classify(sql).Batches.Length);
        Assert.Equal(2, _crdb.Language.Classify(sql).Batches.Length);
    }

    [Fact]
    public void UPSERT_INTO_starts_a_statement_and_its_SELECT_belongs_to_it()
    {
        const string sql = "SELECT 1\nUPSERT INTO t (id, v) SELECT id, v FROM s\nSELECT 2";
        var batches = _crdb.Language.Classify(sql).Batches;
        Assert.Equal(new[] { "SELECT 1", "UPSERT INTO t (id, v) SELECT id, v FROM s", "SELECT 2" }, batches.Select(b => sql.Substring(b.StartOffset, b.Length)));
    }

    // Lead review of D6 (regression): the shared splitter split PostgreSQL text at `upsert INTO` too. CockroachDB's own
    // forms are read only for CockroachDB text now; PostgreSQL splits as it did before D6.
    [Theory]
    [InlineData("SELECT f(x) upsert INTO t2 FROM s", 1)]
    [InlineData("SELECT f(x) upsert\nINTO t2 FROM s", 1)]
    [InlineData("WITH upsert AS (UPDATE t SET v = 1 RETURNING *) INSERT INTO t2 SELECT * FROM upsert", 1)]
    [InlineData("SET x.y = 1\nCLUSTER t", 2)]
    [InlineData("SHOW search_path\nCLUSTER t", 2)]
    [InlineData("ALTER TABLE t SPLIT AT SELECT 1", 2)]
    public void PostgreSQL_text_splits_as_before_CockroachDB(string sql, int statements)
    {
        Assert.Equal(statements, new PgLanguageService().Classify(sql).Batches.Length);
        Assert.Equal(statements, PgTokenizer.Statements(PgTokenizer.Tokenize(sql)).Count);
    }

    [Theory]
    [InlineData("WITH upsert AS (UPDATE t SET v = 1 RETURNING *) INSERT INTO t2 SELECT * FROM upsert", 1)]
    [InlineData("WITH s AS (SELECT 1 AS id) UPSERT INTO t (id) SELECT id FROM s", 1)]
    [InlineData("CANCEL JOB 123\nSELECT 2", 2)]
    [InlineData("CANCEL JOBS (SELECT 1)\nSELECT 2", 2)]
    [InlineData("PAUSE JOB 1\nSELECT 2", 2)]
    [InlineData("SELECT 1\nEXPLAIN UPSERT INTO t VALUES (1)", 2)]
    public void CockroachDB_control_and_upsert_forms_end_where_they_end(string sql, int statements) =>
        Assert.Equal(statements, _crdb.Language.Classify(sql).Batches.Length);

    [Fact]
    public void The_dialect_reads_statements_and_batches_as_PostgreSQL_does()
    {
        const string sql = "SELECT 1;\nINSERT INTO t VALUES ($$a;b$$);\nSELECT E'x\\'y'";
        var crdb = _crdb.Language.Classify(sql);
        var pg = new PgLanguageService().Classify(sql);
        Assert.Equal(pg.Batches.Select(b => (b.StartOffset, b.Length)), crdb.Batches.Select(b => (b.StartOffset, b.Length)));
        Assert.Equal(3, crdb.Batches.Length);
    }

    [Fact]
    public void Catalog_markers_are_one_query_that_never_reads_xmin_or_crdb_internal()
    {
        var sql = CockroachDbMetadata.StampsSql;
        Assert.Contains("fnv64a(", sql);
        Assert.DoesNotContain("xmin", sql);
        Assert.DoesNotContain("hashtextextended", sql);
        Assert.DoesNotContain("crdb_internal.", sql);
        Assert.Contains("'crdb_internal'", sql); // only as a schema the snapshot leaves out
    }

    // Find usages and rename (lead review of D6): CockroachDB writes view and routine text with database.schema.name;
    // views and routines block a rename (measured v26.2: 2BP01 / 0A000), triggers follow it.
    static readonly Contract.Providers.RefContext RefCtx = new()
    {
        DefaultSchema = "public",
        Columns = (s, t) => s == "app" && t == "item" ? ["id", "qty"] : null,
        SchemasOf = n => n is "item" ? ["app"] : [],
    };

    [Fact]
    public void Usages_in_CockroachDB_view_text_with_database_schema_name_are_exact()
    {
        var f = _crdb.References!;
        const string view = "CREATE OR REPLACE VIEW app.v AS\nSELECT id, qty FROM querithm.app.item WHERE querithm.app.item.qty > 1";
        var table = f.Find(view, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Table, "app", "item"), RefCtx);
        Assert.Equal(2, table.Hits.Count(h => h.Confidence == Contract.Providers.RefConfidence.Exact));
        var column = f.Find(view, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Column, "app", "item", "qty"), RefCtx);
        Assert.Equal(2, column.Hits.Count);
    }

    // OPEN-ITEMS 2026-12-09: a three-part name whose database part is another database is not this database's object.
    static readonly Contract.Providers.RefContext InQuerithm = new()
    {
        DefaultSchema = "public", Database = "querithm",
        Columns = (s, t) => s == "public" && t == "t" ? ["a", "b"] : null,
        SchemasOf = n => n is "t" ? ["public"] : [],
    };

    [Theory]
    [InlineData("SELECT x.a FROM otherdb.public.t AS x", 0)]
    [InlineData("SELECT otherdb.public.t.a FROM otherdb.public.t", 0)]
    [InlineData("SELECT x.a FROM querithm.public.t AS x", 2)]
    [InlineData("SELECT querithm.public.t.a FROM querithm.public.t", 3)]
    [InlineData("SELECT x.a FROM \"Querithm\".public.t AS x", 0)] // another database's quoted name
    [InlineData("SELECT x.a FROM public.t AS x", 2)]
    public void A_three_part_name_in_another_database_is_not_this_database_s_object(string sql, int hits)
    {
        var f = _crdb.References!;
        var table = f.Find(sql, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Table, "public", "t"), InQuerithm).Hits;
        var column = f.Find(sql, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Column, "public", "t", "a"), InQuerithm).Hits;
        Assert.Equal(hits, table.Count + column.Count);
        if (hits == 0)
        {
            Assert.Null(f.TargetAt(sql, sql.IndexOf(".t", StringComparison.Ordinal) + 1, InQuerithm));
            Assert.Null(f.TargetAt(sql, sql.IndexOf(".a", StringComparison.Ordinal) + 1, InQuerithm));
        }
        // Without the context's database the old reading stands (the part is not compared).
        var unknown = new Contract.Providers.RefContext { DefaultSchema = "public", Columns = InQuerithm.Columns, SchemasOf = InQuerithm.SchemasOf };
        Assert.NotEmpty(f.Find(sql, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Table, "public", "t"), unknown).Hits);
    }

    [Fact]
    public void A_routine_or_type_in_another_database_is_not_this_database_s()
    {
        var f = _crdb.References!;
        var ctx = new Contract.Providers.RefContext { DefaultSchema = "public", Database = "querithm", Columns = (_, _) => null, SchemasOf = n => n is "f" or "ty" ? ["public"] : [] };
        Assert.Empty(f.Find("SELECT otherdb.public.f(1), 1::otherdb.public.ty", new Contract.Providers.RefTarget(Contract.Providers.RefKind.Function, "public", "f"), ctx).Hits);
        Assert.Empty(f.Find("SELECT otherdb.public.f(1), 1::otherdb.public.ty", new Contract.Providers.RefTarget(Contract.Providers.RefKind.Type, "public", "ty"), ctx).Hits);
        Assert.Single(f.Find("SELECT querithm.public.f(1)", new Contract.Providers.RefTarget(Contract.Providers.RefKind.Function, "public", "f"), ctx).Hits);
    }

    [Fact]
    public void Schema_compare_reads_no_reference_to_another_database_s_table_of_the_same_name()
    {
        var model = new SchemaModel
        {
            Engine = Engine.CockroachDb, ServerVersion = "13.0.0", MajorVersion = 13, Database = "querithm", CapturedAt = 0, Schemas = ["public"], Extensions = [],
            Tables = [new ModelTable { Schema = "public", Name = "t", Columns = [new ModelColumn { Name = "a", Type = "bigint" }] }],
            Modules =
            [
                new ModelModule { Schema = "public", Name = "v_other", Kind = ModuleKind.View, Definition = "SELECT x.a FROM otherdb.public.t AS x" },
                new ModelModule { Schema = "public", Name = "v_own", Kind = ModuleKind.View, Definition = "SELECT x.a FROM querithm.public.t AS x" },
            ],
            Sequences = [], Types = [],
        };
        var adapted = CockroachDbSchemaCompare.Adapt(model, []);
        Assert.Empty(adapted.Modules.Single(m => m.Name == "v_other").References);
        Assert.Equal([new ModelRef("public", "t")], adapted.Modules.Single(m => m.Name == "v_own").References);
    }

    // OPEN-ITEMS 2026-12-09: a materialized view is renamed with ALTER MATERIALIZED VIEW (the server refuses ALTER VIEW for one).
    [Fact]
    public void A_materialized_view_is_renamed_with_its_own_statement()
    {
        var d = _crdb.RenameScripts!;
        Assert.Equal("ALTER MATERIALIZED VIEW \"app\".\"mv\" RENAME TO \"mv2\";",
            d.RenameObject(Contract.Providers.RefKind.View, "app", "mv", "mv2", CockroachDbMetadata.MaterializedViewNote));
        Assert.Equal("ALTER VIEW \"app\".\"v\" RENAME TO \"v2\";", d.RenameObject(Contract.Providers.RefKind.View, "app", "v", "v2", null));
        Assert.Equal("ALTER TABLE \"app\".\"t\" RENAME TO \"t2\";", d.RenameObject(Contract.Providers.RefKind.Table, "app", "t", "t2", CockroachDbMetadata.MaterializedViewNote));
        // The snapshot's row says so: relkind 'm' carries the note.
        Assert.Contains($"CASE WHEN relkind = 'm' THEN '{CockroachDbMetadata.MaterializedViewNote}' END", CockroachDbMetadata.StampsSql);
    }

    // QA 2026-12-09: UPSERT INTO names its target and columns as INSERT INTO does.
    [Fact]
    public void Usages_in_an_UPSERT_are_found()
    {
        var f = _crdb.References!;
        const string sql = "UPSERT INTO app.item (id, qty) VALUES (1, 2)";
        var table = f.Find(sql, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Table, "app", "item"), RefCtx);
        Assert.Contains(table.Hits, h => h.Offset == sql.IndexOf("item", StringComparison.Ordinal) && h.Confidence == Contract.Providers.RefConfidence.Exact);
        var column = f.Find(sql, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Column, "app", "item", "qty"), RefCtx);
        Assert.Contains(column.Hits, h => h.Offset == sql.IndexOf("qty", StringComparison.Ordinal));
        const string cte = "WITH n AS (SELECT 1 AS id) UPSERT INTO app.item (id) SELECT id FROM n";
        Assert.Contains(f.Find(cte, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Table, "app", "item"), RefCtx).Hits,
            h => h.Offset == cte.IndexOf("item", StringComparison.Ordinal));
    }

    // Review round 2: a column or alias named upsert before INTO (PL/pgSQL's SELECT … INTO) names no insert target.
    [Theory]
    [InlineData("SELECT qty AS upsert INTO item FROM app.v")]
    [InlineData("SELECT qty upsert INTO item FROM app.v")]
    [InlineData("SELECT upsert INTO item FROM app.v")]
    public void A_column_named_upsert_names_no_insert_target(string sql) =>
        Assert.DoesNotContain(_crdb.References!.Find(sql, new Contract.Providers.RefTarget(Contract.Providers.RefKind.Table, "app", "item"), RefCtx).Hits,
            h => h.Offset == sql.IndexOf("item", StringComparison.Ordinal) && h.Confidence == Contract.Providers.RefConfidence.Exact);

    [Theory]
    [InlineData(ObjectKind.View, true, false)]
    [InlineData(ObjectKind.Func, true, false)]
    [InlineData(ObjectKind.Proc, true, false)]
    [InlineData(ObjectKind.Trigger, false, true)]
    public void Views_and_routines_block_a_rename_and_triggers_follow_it(ObjectKind kind, bool blocks, bool tracked)
    {
        var f = _crdb.References!;
        Assert.Equal(blocks, f.BlocksRename("CREATE VIEW v AS SELECT 1", kind));
        Assert.Equal(tracked, f.ServerTracked("CREATE VIEW v AS SELECT 1", kind));
        Assert.False(((Contract.Providers.IReferenceFinder)new PgReferenceFinder()).BlocksRename("CREATE VIEW v AS SELECT 1", kind)); // PostgreSQL: unchanged
    }

    [Fact]
    public void A_rename_script_is_one_ALTER_without_a_transaction_and_rewrites_no_module()
    {
        var d = _crdb.RenameScripts!;
        Assert.False(d.TransactionalDdl);
        Assert.Equal("ALTER TABLE \"app\".\"item\" RENAME TO \"Item 2\";", d.RenameObject(Contract.Providers.RefKind.Table, "app", "item", "Item 2"));
        Assert.Equal("ALTER FUNCTION \"app\".\"f\" RENAME TO \"g\";", d.RenameObject(Contract.Providers.RefKind.Function, "app", "f", "g"));
        var sql = d.Wrap([new Contract.Providers.MigrationStep(Contract.Providers.MigrationPhase.Tables, "ALTER TABLE a RENAME TO b;", "rename")], "-- header");
        Assert.DoesNotContain("BEGIN", sql);
        Assert.DoesNotContain("COMMIT", sql);
        Assert.Throws<InvalidOperationException>(() => d.CreateModule(new Contract.Providers.ModelModule { Schema = "app", Name = "v", Kind = Contract.Providers.ModuleKind.View, Definition = "x" }, 26));
    }

    [Fact]
    public void Definitions_and_row_counts_are_read_without_closed_internals_or_pg_get_viewdef()
    {
        Assert.DoesNotContain("pg_get_viewdef", CockroachDbMetadata.DefinitionsSql);
        Assert.DoesNotContain("crdb_internal", CockroachDbMetadata.DefinitionsSql);
        Assert.Contains("pg_views", CockroachDbMetadata.DefinitionsSql);
        Assert.Contains("[SHOW TABLES]", CockroachDbMetadata.RowCountsSql);
        Assert.DoesNotContain("reltuples", CockroachDbMetadata.RowCountsSql);
    }

    // Schema compare (lead review of D6): definitions name database.schema.name on CockroachDB; the model's own database
    // part goes, another database's stays; families and LOCALITY are named as not compared; the model SQL's CockroachDB
    // replacements all took.
    [Theory]
    [InlineData("SELECT id FROM querithm.app.t", "SELECT id FROM app.t")]
    [InlineData("SELECT id FROM \"querithm\".app.t JOIN other.app.u ON true", "SELECT id FROM app.t JOIN other.app.u ON true")]
    [InlineData("CREATE INDEX i ON querithm.app.t USING btree (id ASC) USING HASH WITH (bucket_count=16)", "CREATE INDEX i ON app.t USING btree (id ASC) USING HASH WITH (bucket_count=16)")]
    [InlineData("CREATE FUNCTION f() RETURNS INT8 LANGUAGE SQL AS $$ SELECT count(*) FROM querithm.app.t $$", "CREATE FUNCTION f() RETURNS INT8 LANGUAGE SQL AS $$ SELECT count(*) FROM app.t $$")]
    [InlineData("SELECT 'querithm.app.t', app.t.querithm FROM app.t", "SELECT 'querithm.app.t', app.t.querithm FROM app.t")]
    public void Definitions_lose_their_own_database_part_only(string sql, string expected) =>
        Assert.Equal(expected, CockroachDbSchemaCompare.StripDatabase(sql, "querithm"));

    [Fact]
    public void Column_families_and_localities_are_read_from_SHOW_CREATE_and_named_as_not_compared()
    {
        Assert.Equal(("cp.fam", true, false), CockroachDbSchemaCompare.Read("CREATE TABLE cp.fam (\n id INT8 NOT NULL,\n a STRING NULL,\n CONSTRAINT fam_pkey PRIMARY KEY (id ASC),\n FAMILY f1 (id, a),\n FAMILY f2 (b)\n) WITH (schema_locked = true);"));
        Assert.Equal(("cp.plain", false, false), CockroachDbSchemaCompare.Read("CREATE TABLE cp.plain (id INT8 NOT NULL, family STRING NULL, family2 DECIMAL(5, 2) NULL, CONSTRAINT p PRIMARY KEY (id ASC))"));
        Assert.Equal(("r.t", false, true), CockroachDbSchemaCompare.Read("CREATE TABLE r.t (id INT8 NOT NULL) LOCALITY REGIONAL BY ROW"));
        var notes = CockroachDbSchemaCompare.Notes(["cp.fam"], ["r.t"]);
        Assert.Contains(notes, n => n.Contains("column families") && n.Contains("cp.fam"));
        Assert.Contains(notes, n => n.Contains("LOCALITY") && n.Contains("r.t"));
        Assert.Empty(CockroachDbSchemaCompare.Notes([], []));
    }

    [Fact]
    public void A_primary_key_on_hidden_columns_is_left_out_or_kept_by_its_visible_columns()
    {
        ModelTable T(string name, params string[] key) => new()
        {
            Schema = "app", Name = name, Columns = [new ModelColumn { Name = "id", Type = "bigint" }, new ModelColumn { Name = "v", Type = "bigint" }],
            PrimaryKey = new ModelKey { Name = name + "_pkey", Columns = key },
        };
        var model = new SchemaModel
        {
            Engine = Engine.CockroachDb, ServerVersion = "13.0.0", MajorVersion = 13, Database = "querithm", CapturedAt = 0, Schemas = ["app"], Extensions = [],
            Tables = [T("nopk", "rowid"), T("hpk", "crdb_internal_id_shard_4", "id"), T("plain", "id"), T("userhidden", "tenant", "id"), T("mixed", "crdb_internal_tenant_shard_4", "tenant", "id"), T("regional", "crdb_region", "id"), T("rowid2", "rowid_1")], Modules = [], Sequences = [], Types = [],
        };
        var adapted = CockroachDbSchemaCompare.Adapt(model, []);
        // A user's NOT VISIBLE key column is no column of CockroachDB's own: the key stays as read (review round 2).
        Assert.Equal(["tenant", "id"], adapted.Tables.Single(t => t.Name == "userhidden").PrimaryKey!.Columns);
        Assert.DoesNotContain(adapted.NotCompared, n => n.Contains("userhidden"));
        // Review round 3: only CockroachDB's own columns leave a key that mixes them with a user's hidden one; a REGIONAL BY
        // ROW key loses its crdb_region (the LOCALITY note's promise), a renamed implicit key (rowid_1) goes like rowid.
        Assert.Equal(["tenant", "id"], adapted.Tables.Single(t => t.Name == "mixed").PrimaryKey!.Columns);
        Assert.Contains(adapted.NotCompared, n => n.Contains("app.mixed"));
        Assert.Equal(["id"], adapted.Tables.Single(t => t.Name == "regional").PrimaryKey!.Columns);
        Assert.DoesNotContain(adapted.NotCompared, n => n.Contains("hash-sharded") && n.Contains("app.regional"));
        Assert.Null(adapted.Tables.Single(t => t.Name == "rowid2").PrimaryKey);
        Assert.Null(adapted.Tables.Single(t => t.Name == "nopk").PrimaryKey);
        Assert.Equal(["id"], adapted.Tables.Single(t => t.Name == "hpk").PrimaryKey!.Columns);
        Assert.Equal(["id"], adapted.Tables.Single(t => t.Name == "plain").PrimaryKey!.Columns);
        Assert.Contains(adapted.NotCompared, n => n.Contains("hash-sharded primary key") && n.Contains("app.hpk"));
        Assert.DoesNotContain(adapted.NotCompared, n => n.Contains("nopk"));
    }

    [Fact]
    public void Completion_reads_CockroachDB_statements_as_Execute_splits_them()
    {
        const string sql = "SELECT 1\nUPSERT INTO t (id) SELECT 2\nSELECT 3";
        var tokens = PgTokenizer.Tokenize(sql);
        Assert.Equal(3, Querithm.Intelligence.PgSql.Completion.PgCompletionRules.Cockroach.Statements(sql, tokens).Count);
        Assert.Equal(PgTokenizer.Statements(tokens).Count, Querithm.Intelligence.PgSql.Completion.PgCompletionRules.Postgres.Statements(sql, tokens).Count);
        Assert.Equal("crdb", Querithm.Intelligence.PgSql.Completion.PgCompletionRules.Cockroach.DocumentKey);
    }

    // Lead review: the schema read is bounded and says so in words (a statement timeout or a command timeout), never a hang.
    [Fact]
    public async Task A_schema_read_that_runs_out_of_time_says_so()
    {
        await using var slow = new Querithm.Tests.Fakes.FakeDbConnection((_, _) => throw new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", "57014"));
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => _crdb.SchemaCompare!.ReadModelAsync(slow, CancellationToken.None));
        Assert.Equal(CockroachDbSchemaCompare.TimeoutMessage, ex.Message);
        Assert.Contains("nothing was changed", ex.Message);
    }

    [Fact]
    public void Above_the_cap_the_column_family_check_is_skipped_and_said_so()
    {
        var notes = CockroachDbSchemaCompare.Notes([], [], familiesSkipped: 750);
        Assert.Contains(notes, n => n.StartsWith("Column families were not checked", StringComparison.Ordinal) && n.Contains("750"));
    }

    [Fact]
    public void The_compare_model_SQL_reads_CockroachDB_s_catalog_its_own_way()
    {
        var sql = Querithm.Providers.Postgres.PostgresSchemaCompare.CockroachModelSql;
        Assert.DoesNotContain("pg_get_viewdef", sql);
        Assert.Contains("'crdb_internal','pg_extension'", sql);
        Assert.Contains("COALESCE(c.relispartition, false)", sql);
        // Hidden columns are read with their flag (a user's NOT VISIBLE ones are in the model; OPEN-ITEMS 2026-12-09), and a
        // view's output columns still leave them out.
        Assert.Contains("a.attishidden IS TRUE", sql);
        Assert.Contains("AND attishidden IS NOT TRUE", sql);
        Assert.Contains("LEFT JOIN pv ON pv.schemaname = v.nspname", sql); // view text from pg_views, read once
        Assert.Contains("att AS MATERIALIZED", sql); // the profiled join form (73 s / 110 s → about 0.1 s / 0.2 s on 600 tables)
        Assert.Contains("a.attcollation <> t.typcollation", sql); // collation still compared
        Assert.DoesNotContain("ARRAY(SELECT a.attname FROM unnest(con.conkey)", sql);
        Assert.False(_crdb.SchemaCompare!.TransactionalDdl);
        Assert.DoesNotContain("BEGIN", _crdb.SchemaCompare.Wrap([new MigrationStep(MigrationPhase.Tables, "CREATE TABLE a (id INT8);", "c")], "-- h"));
        Assert.Equal("(t.k)::STRING", _crdb.DataCompare!.OrderExpression("t.k", ValueKind.Text));
        Assert.Null(_crdb.DataCompare.InsertOverriding);
    }
}
