using Microsoft.Extensions.Logging.Abstractions;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Logging;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Providers.ClickHouse;

namespace Querithm.Tests.Security;

/// <summary>
/// Phase D5, §13 for ClickHouse. Rule 7: the sidecar re-classifies the text it is sent and blocks a destructive statement on
/// a Prod profile unless <c>confirmedDestructive</c> is set, whatever the UI did; what HTTP cannot keep (SET, USE,
/// transactions, temporary tables) and what writes or reads files (INTO OUTFILE, FROM INFILE) are hard refusals no flag
/// lifts. Rules 1–2: HTTPS with the certificate and name checked is the default, every weaker mode is explicit, and the
/// driver's secret keywords never reach a log. Named behind the flag (as it shipped until 2026-12-14), it stays closed. No server is
/// needed: everything here runs before anything dials.
/// </summary>
public sealed class ClickHouseSecurityTests
{
    static async Task Run(Func<RpcServer, string, Task> body, string? exposed = "clickhouse")
    {
        var dir = Directory.CreateTempSubdirectory("qch-sec-").FullName;
        var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, exposed));
        await using (var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir))
        {
            var rpc = new RpcServer(services, () => { });
            var saved = await rpc.ProfileSave(new Profile
            {
                Id = "", Name = "ch-prod", Engine = Engine.ClickHouse, Host = "db.invalid", Port = 8443, Auth = AuthKind.Password, Username = "u",
                Environment = EnvironmentKind.Prod,
            });
            var session = await rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, Secret = "pw" });
            await body(rpc, session.SessionId);
        }
        Directory.Delete(dir, true);
    }

    [Theory]
    [InlineData("DROP TABLE t", "drop")]
    [InlineData("TRUNCATE TABLE t", "truncate")]
    [InlineData("DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("ALTER TABLE t DELETE WHERE 1", "mutationDelete")]
    [InlineData("ALTER TABLE t UPDATE v = 0 WHERE 1", "mutationUpdate")]
    [InlineData("OPTIMIZE TABLE t FINAL DEDUPLICATE", "deduplicate")]
    // OPEN-ITEMS 2026-12-09 (owner's decision): OPTIMIZE … FINAL rewrites every part.
    [InlineData("OPTIMIZE TABLE t FINAL", "optimizeFinal")]
    [InlineData("optimize table db.t partition tuple() final", "optimizeFinal")]
    [InlineData("SELECT 'a;b';\nDROP DATABASE d", "drop")]
    [InlineData("SELECT 1 # a comment\n; TRUNCATE t", "truncate")]
    // QA 2026-12-09: data copied out of the server and tables written from a backup, as CockroachDB's are.
    [InlineData("BACKUP TABLE t TO Disk('backups', 'b.zip')", "backup")]
    [InlineData("RESTORE TABLE t FROM Disk('backups', 'b.zip') SETTINGS allow_non_empty_tables = true", "restore")]
    [InlineData("INSERT INTO FUNCTION url('https://x.invalid/p', 'CSV', 'a UInt8') SELECT * FROM t", "export")]
    [InlineData("INSERT INTO FUNCTION remote('h', db.t, 'u', 'p') SELECT * FROM t", "export")]
    [InlineData("INSERT INTO TABLE FUNCTION url('https://x.invalid/p', 'CSV', 'a UInt8') SELECT * FROM t", "export")]
    [InlineData("insert into table function remote('h', db.t, 'u', 'p') select 1", "export")]
    public async Task A_destructive_statement_is_blocked_without_confirmedDestructive(string sql, string rule)
    {
        await Run(async (rpc, sid) =>
        {
            var first = await rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = new ExecuteOptions { ConfirmedProd = true } });
            Assert.Equal(GuardReason.Destructive, first.Blocked?.Reason);
            Assert.Contains(rule, first.Blocked!.Findings.Select(f => f.Rule));
            Assert.Null(first.ExecutionId);
        });
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (owner's decision): GRANT and REVOKE are read as the PostgreSQL and MySQL services read them —
    /// no confirmation (they change who may do what, not data or schema), and on ClickHouse as on PostgreSQL a change that
    /// makes the explorer read the database again.
    /// </summary>
    [Theory]
    [InlineData("GRANT SELECT ON db.t TO u", "GRANT SELECT ON s.t TO u")]
    [InlineData("REVOKE ALL ON *.* FROM u", "REVOKE ALL ON ALL TABLES IN SCHEMA s FROM u")]
    [InlineData("GRANT admin TO u WITH ADMIN OPTION", "GRANT admin TO u WITH ADMIN OPTION")]
    public void Grant_and_revoke_are_read_as_the_postgresql_and_mysql_services_read_them(string sql, string pgSql)
    {
        var ch = new Querithm.Intelligence.ClickHouse.ClickHouseLanguageService().Classify(sql);
        var pg = new Querithm.Intelligence.PgSql.PgLanguageService().Classify(pgSql);
        var my = new Querithm.Intelligence.MySql.MySqlLanguageService().Classify(sql);
        Assert.Empty(ch.Destructive);
        Assert.Empty(pg.Destructive);
        Assert.Empty(my.Destructive);
        Assert.Equal(pg.HasDdl, ch.HasDdl);
        Assert.Null(ch.Refusal);
    }

    /// <summary>
    /// A Unicode space the server reads as one cannot hide a WHERE from the guard. U+1680 is not one to the server (measured:
    /// "Unrecognized token"), so that text never runs; the guard reads it as no space either.
    /// </summary>
    [Theory]
    [InlineData(0x00A0, false)]
    [InlineData(0x3000, false)]
    [InlineData(0x1680, false)]
    public async Task The_guard_reads_unicode_spaces_as_the_server_does(int codepoint, bool destructive)
    {
        var sql = "DELETE FROM t" + (char)codepoint + "WHERE id = 1";
        await Run(async (rpc, sid) =>
        {
            var r = await rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = new ExecuteOptions { ConfirmedProd = true } });
            Assert.Equal(destructive, r.Blocked?.Reason == GuardReason.Destructive);
        });
    }

    [Theory]
    [InlineData("SET readonly = 0")]
    [InlineData("USE system")]
    [InlineData("BEGIN TRANSACTION")]
    [InlineData("CREATE TEMPORARY TABLE t (a Int32)")]
    [InlineData("SELECT * FROM t INTO OUTFILE '/etc/x'")]
    [InlineData("INSERT INTO t FROM INFILE '/etc/passwd' FORMAT LineAsString")]
    [InlineData("SELECT 1 FORMAT Native")]
    public async Task Hard_refusals_hold_whatever_flags_are_set(string sql)
    {
        await Run(async (rpc, sid) =>
        {
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => rpc.QueryExecute(new QueryExecuteParams
            {
                SessionId = sid, Sql = sql, Options = new ExecuteOptions { ConfirmedProd = true, ConfirmedDestructive = true },
            }));
            Assert.Equal("refused", ex.Code);
        });
    }

    [Fact]
    public async Task The_actual_plan_and_transactions_are_refused_in_the_sidecar()
    {
        await Run(async (rpc, sid) =>
        {
            var plan = await Assert.ThrowsAsync<QuerithmException>(() => rpc.PlanGet(new PlanParams
            {
                SessionId = sid, Sql = "SELECT 1", Mode = PlanMode.Actual, ConfirmedRun = true, ConfirmedProd = true, ConfirmedDestructive = true,
            }));
            Assert.Equal(ClickHousePlans.NoActualPlan, plan.Message);
            var tx = await Assert.ThrowsAsync<QuerithmException>(() => rpc.TxBegin(new SessionRef { SessionId = sid }));
            Assert.Contains("Transactions are not available", tx.Message);
        });
    }

    [Fact]
    public async Task While_hidden_its_profiles_never_open_and_its_strings_are_never_read()
    {
        await Run(async (rpc, _) => await Task.CompletedTask); // exposed: opens (the body ran)
        var dir = Directory.CreateTempSubdirectory("qch-hidden-").FullName;
        try
        {
            var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines([Engine.ClickHouse], null));
            Assert.Contains(registry.Hidden, p => p.Engine == Engine.ClickHouse);
            Assert.Null(registry.TryGet(Engine.ClickHouse));
            var ex = Assert.Throws<QuerithmException>(() => registry.Get(Engine.ClickHouse));
            Assert.Equal("unsupportedProfile", ex.Code);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_new_profile_uses_https_with_the_certificate_and_name_checked()
    {
        var p = new Profile { Id = "p", Name = "ch", Engine = Engine.ClickHouse, Host = "ch.example.com", Auth = AuthKind.Password, Username = "u" };
        var e = ClickHouseConnections.EndpointOf(p);
        Assert.Equal(("https", 8443, CertificateRule.ChainAndName), (e.Scheme, e.Port, e.Rule));
        // Encrypting without the check is only the Require mode, an explicit downgrade; Trust server certificate is refused.
        Assert.Equal(CertificateRule.None, ClickHouseConnections.EndpointOf(p with { TlsMode = TlsMode.Require }).Rule);
        Assert.NotNull(new ClickHouseProvider().ValidateProfile(p with { TrustCert = true }));
    }

    [Theory]
    [InlineData("Host=h;Username=u;Password=fake-ch-pw-1;Database=d", "fake-ch-pw-1")]
    [InlineData("Host=h;BearerToken=fake-ch-token-2", "fake-ch-token-2")]
    public void ClickHouse_secret_keywords_are_masked_in_logs(string text, string secret) =>
        Assert.DoesNotContain(secret, LogScrubber.Scrub($"open failed: {text}"));

    [Fact]
    public void A_built_connection_string_logged_by_mistake_shows_no_password()
    {
        var p = new Profile { Id = "p", Name = "ch", Engine = Engine.ClickHouse, Host = "h", Auth = AuthKind.Password, Username = "u" };
        var cs = new ClickHouseProvider().BuildConnectionString(p, "fake ch;spaced=pw", null);
        Assert.DoesNotContain("fake ch", LogScrubber.Scrub(cs));
    }

    [Fact]
    public void A_pasted_bearer_token_or_session_is_not_applied_to_the_profile()
    {
        var basis = new Profile { Id = "p", Name = "ch", Engine = Engine.ClickHouse, Host = "h", Auth = AuthKind.Password, Username = "u" };
        var r = new ClickHouseProvider().ParseConnectionString("Host=h2;BearerToken=fake-ch-token-3;UseSession=true;SessionId=s1", basis);
        Assert.Equal("h2", r.Profile.Host);
        Assert.Null(r.Secret);
        Assert.Contains(r.NotApplied, n => n.Equals("BearerToken", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("fake-ch-token-3", System.Text.Json.JsonSerializer.Serialize(r.Profile));
    }

    [Fact]
    public void The_kill_names_only_the_statement_querithm_started()
    {
        // The id travels as a typed parameter, never in the SQL text; it is the one Querithm chose for the command.
        using var cmd = new ClickHouse.Driver.ADO.ClickHouseCommand();
        new ClickHouseProvider().PrepareCommand(cmd);
        Assert.Matches("^querithm-[0-9a-f]{32}$", cmd.QueryId);
    }

    // QA 2026-12-09: the driver writes a parameter's name into the request URL without encoding it, and ClickHouse runs a URL
    // query= before the body: a name must be a plain identifier, or it could add a statement the guard never read.
    [Theory]
    [InlineData("x&query=DROP TABLE t /*")]
    [InlineData("a=b")]
    [InlineData("a b")]
    [InlineData("a#b")]
    [InlineData("a%26b")]
    [InlineData("a?b")]
    [InlineData("1a")]
    [InlineData("")]
    [InlineData("{a&database=other:String}")]
    public void A_parameter_name_that_is_not_a_plain_identifier_is_refused(string name)
    {
        using var cmd = new ClickHouse.Driver.ADO.ClickHouseCommand();
        Assert.Throws<ArgumentException>(() => new ClickHouseProvider().AddParameter(cmd, new QueryParameter { Name = name, Value = "v" }));
        Assert.Empty(cmd.Parameters);
    }

    [Theory]
    [InlineData("{a:UInt64}", "a")]
    [InlineData("@b_2", "b_2")]
    [InlineData("_c", "_c")]
    public void A_plain_parameter_name_binds(string name, string bound)
    {
        using var cmd = new ClickHouse.Driver.ADO.ClickHouseCommand();
        new ClickHouseProvider().AddParameter(cmd, new QueryParameter { Name = name, Value = "v" });
        Assert.Equal(bound, cmd.Parameters[0].ParameterName);
    }

    // QA 2026-12-09: a redirect would send the statement text (user data) to another host; the request fails instead.
    [Fact]
    public async Task A_redirect_is_not_followed()
    {
        var answer = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 307 Temporary Redirect\r\nLocation: http://elsewhere.invalid:8123/\r\nContent-Length: 0\r\n\r\n");
        var dials = 0;
        var profile = new Profile { Id = "r", Name = "r", Engine = Engine.ClickHouse, Host = "db.invalid", Port = 8123, TlsMode = TlsMode.Disable, Auth = AuthKind.Password, Username = "u" };
        var endpoint = ClickHouseConnections.EndpointOf(profile);
        await using var c = ClickHouseHttpConnection.Create(ClickHouseConnections.Settings(profile, endpoint, "p", "db"), endpoint, 5,
            () => { Interlocked.Increment(ref dials); return new ClickHouseSelfTest.CannedStream(answer); });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await Assert.ThrowsAnyAsync<Exception>(async () => { await using var r = await cmd.ExecuteReaderAsync(cts.Token); });
        Assert.Equal(1, Volatile.Read(ref dials));
    }
}
