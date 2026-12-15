using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Logging;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Intelligence.PgSql;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Security;

/// <summary>
/// Phase D6, §13 for CockroachDB. Rule 7: the sidecar re-classifies what it is sent and blocks, on a Prod profile, what
/// PostgreSQL has no word for — cluster settings, data copied out of the cluster (BACKUP, EXPORT, changefeeds), RESTORE,
/// IMPORT, job and session control — unless <c>confirmedDestructive</c> is set; a statement that switches the pooled
/// connection's database is a hard refusal no flag lifts. Rule 1: passwords, encryption passphrases and the cloud
/// credentials in external-storage URIs are masked before history or a log sees them. Rule 2: TLS is on by default and a
/// cleartext password is never sent over an unverified connection. A hidden engine's profile never opens. No server is
/// needed: the guard runs before anything dials.
/// </summary>
public sealed class CockroachDbSecurityTests
{
    static async Task Run(Func<RpcServer, string, Task> body, string? devEngines = "cockroachDb")
    {
        var dir = Directory.CreateTempSubdirectory("qcrdb-sec-").FullName;
        var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, devEngines));
        await using (var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir))
        {
            var rpc = new RpcServer(services, () => { });
            var saved = await rpc.ProfileSave(new Profile
            {
                Id = "", Name = "crdb-prod", Engine = Engine.CockroachDb, Host = "db.invalid", Port = 26257, Auth = AuthKind.Password, Username = "u",
                Environment = EnvironmentKind.Prod,
            });
            var session = await rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, Secret = "pw" });
            await body(rpc, session.SessionId);
        }
        Directory.Delete(dir, true);
    }

    [Theory]
    [InlineData("SET CLUSTER SETTING sql.defaults.distsql = off", "crdbClusterSetting")]
    [InlineData("BACKUP DATABASE bank INTO 'nodelocal://1/b'", "crdbExport")]
    [InlineData("EXPORT INTO CSV 'nodelocal://1/x' FROM TABLE t", "crdbExport")]
    [InlineData("CREATE CHANGEFEED FOR TABLE t INTO 'webhook-https://h/x'", "crdbExport")]
    [InlineData("RESTORE DATABASE bank FROM LATEST IN 'nodelocal://1/b'", "crdbRestore")]
    [InlineData("IMPORT INTO t CSV DATA ('nodelocal://1/x.csv')", "crdbImport")]
    [InlineData("CANCEL JOB 1", "crdbControl")]
    [InlineData("CANCEL SESSION 'abc'", "crdbControl")]
    [InlineData("PREPARE q AS SET CLUSTER SETTING sql.defaults.distsql = off; EXECUTE q", "crdbClusterSetting")]
    [InlineData("TRUNCATE t", "truncate")]
    [InlineData("DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("SELECT 1;\nDROP DATABASE bank CASCADE", "drop")]
    [InlineData("EXPLAIN ANALYZE DELETE FROM t", "deleteWithoutWhere")]
    // QA 2026-12-09 (pre-existing): CockroachDB's options after ANALYZE.
    [InlineData("EXPLAIN ANALYZE (VERBOSE) DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("EXPLAIN ANALYZE (DEBUG, REDACT) UPDATE t SET a = 1", "updateWithoutWhere")]
    // Review round 4: a quoted option name; a table named like an expression word inside a source.
    [InlineData("EXPLAIN ANALYZE (\"debug\") DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE between SET a = 1 RETURNING a]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE [104 AS t]@[1] SET v = 0 RETURNING 1]", "updateWithoutWhere")] // an index by its number (review 2026-12-15)
    [InlineData("SELECT * FROM [UPDATE between@[1] SET v = 0 RETURNING 1]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE between * SET v = 0 RETURNING 1]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE between@[1]* AS b SET v = 0 RETURNING 1]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE [460 AS t] SET a = 1 RETURNING a]", "updateWithoutWhere")] // a numeric table reference
    // OPEN-ITEMS 2026-12-09: SET must follow a table reference; each form of one still reads as a statement.
    [InlineData("SELECT * FROM [UPDATE app.t@{FORCE_INDEX=t_pkey} AS x SET a = 1 RETURNING a]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE t@t_pkey x SET a = 1 RETURNING a]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE \"T\" SET a = 1 RETURNING a]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE ONLY db.app.t SET a = 1 RETURNING a]", "updateWithoutWhere")]
    [InlineData("(WITH d AS (DELETE FROM t RETURNING 1) SELECT * FROM d)", "deleteWithoutWhere")] // a parenthesized query
    // Review round 5: CockroachDB upper-cases option names, so a quoted one in any case is ANALYZE.
    [InlineData("EXPLAIN (\"ANALYZE\") DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [EXPLAIN (\"Analyze\") DELETE FROM t]", "deleteWithoutWhere")]
    // QA 2026-12-09: CockroachDB runs a row-returning statement inside [ … ] as a statement source.
    [InlineData("SELECT * FROM [DELETE FROM t RETURNING 1]", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [UPDATE t SET a = 1 RETURNING a]", "updateWithoutWhere")]
    [InlineData("INSERT INTO t2 SELECT * FROM [DELETE FROM t RETURNING *]", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [EXPLAIN ANALYZE DELETE FROM t]", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [SELECT * FROM [DELETE FROM t RETURNING 1]]", "deleteWithoutWhere")]
    // Review round 2: a source inside an array literal or subscript.
    [InlineData("SELECT ARRAY[x, (SELECT 1 FROM [DELETE FROM t RETURNING 1])] FROM y", "deleteWithoutWhere")]
    [InlineData("SELECT a[i + (SELECT count(*) FROM [DELETE FROM t RETURNING 1])] FROM b", "deleteWithoutWhere")]
    [InlineData("SELECT ARRAY['x', (SELECT 1 FROM [UPDATE t SET a = 1 RETURNING a])]", "updateWithoutWhere")]
    [InlineData("SELECT * FROM [EXPLAIN ANALYZE (VERBOSE) DELETE FROM t]", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [EXPLAIN (ANALYZE) DELETE FROM t]", "deleteWithoutWhere")]
    [InlineData("SELECT * FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [SELECT 1 FROM [DELETE FROM t RETURNING 1]]]]]]]]]]", "crdbNestedSource")]
    public async Task A_destructive_or_cluster_wide_statement_is_blocked_without_confirmedDestructive(string sql, string rule)
    {
        await Run(async (rpc, sid) =>
        {
            var first = await rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql });
            Assert.Equal(GuardReason.Destructive, first.Blocked?.Reason);
            var second = await rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = new ExecuteOptions { ConfirmedProd = true } });
            Assert.Equal(GuardReason.Destructive, second.Blocked?.Reason);
            Assert.Contains(rule, second.Blocked!.Findings.Select(f => f.Rule));
            Assert.Null(second.ExecutionId);
        });
    }

    [Theory]
    [InlineData("USE bank")]
    [InlineData("SET database = bank")]
    [InlineData("SELECT 1; SET SESSION database TO bank")]
    [InlineData("PREPARE p AS USE bank; EXECUTE p")]
    public async Task Switching_the_pooled_connection_s_database_is_refused_even_with_every_flag(string sql)
    {
        await Run(async (rpc, sid) =>
        {
            var ex = await Assert.ThrowsAsync<QuerithmException>(() => rpc.QueryExecute(new QueryExecuteParams
            {
                SessionId = sid, Sql = sql, Options = new ExecuteOptions { ConfirmedProd = true, ConfirmedDestructive = true },
            }));
            Assert.Equal("refused", ex.Code);
            Assert.Equal(CockroachDbLanguageService.DatabaseSwitchRefusal, ex.Message);
        });
    }

    [Fact]
    public async Task An_actual_plan_is_guarded_like_a_run_and_DDL_in_one_is_refused()
    {
        await Run(async (rpc, sid) =>
        {
            var noConfirm = await Assert.ThrowsAsync<QuerithmException>(() => rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT 1", Mode = PlanMode.Actual }));
            Assert.Equal("confirmRun", noConfirm.Code);
            var blocked = await rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "DELETE FROM t", Mode = PlanMode.Actual, ConfirmedRun = true, ConfirmedProd = true });
            Assert.Equal(GuardReason.Destructive, blocked.Blocked?.Reason);
            var ddl = await Assert.ThrowsAsync<QuerithmException>(() => rpc.PlanGet(new PlanParams
            {
                SessionId = sid, Sql = "TRUNCATE t", Mode = PlanMode.Actual, ConfirmedRun = true, ConfirmedProd = true, ConfirmedDestructive = true,
            }));
            Assert.Equal(("unsupported", CockroachDbPlans.DdlActualPlanRefusal), (ddl.Code, ddl.Message));
        });
    }

    [Theory]
    [InlineData("CREATE USER app WITH PASSWORD 'fake-crdb-pw-1'", "fake-crdb-pw-1")]
    [InlineData("ALTER ROLE app PASSWORD 'fake-crdb-pw-2'", "fake-crdb-pw-2")]
    [InlineData("BACKUP INTO 's3://bucket/b?AWS_ACCESS_KEY_ID=AKIAFAKE&AWS_SECRET_ACCESS_KEY=fake-crdb-s3-3'", "fake-crdb-s3-3")]
    [InlineData("RESTORE FROM LATEST IN 'azure-blob://c/b?AZURE_ACCOUNT_NAME=a&AZURE_ACCOUNT_KEY=fake-crdb-az-4'", "fake-crdb-az-4")]
    [InlineData("IMPORT INTO t CSV DATA ('gs://b/x.csv?AUTH=specified&CREDENTIALS=fake-crdb-gs-5')", "fake-crdb-gs-5")]
    [InlineData("CREATE CHANGEFEED FOR t INTO 'kafka://h:9092?sasl_enabled=true&sasl_user=u&sasl_password=fake-crdb-kafka-6'", "fake-crdb-kafka-6")]
    [InlineData("CREATE EXTERNAL CONNECTION c AS 'postgresql://u:fake-crdb-uri-7@h:26257/db'", "fake-crdb-uri-7")]
    [InlineData("BACKUP INTO 'nodelocal://1/b' WITH encryption_passphrase = 'fake-crdb-phrase-8'", "fake-crdb-phrase-8")]
    [InlineData("SET CLUSTER SETTING enterprise.license = 'fake-crdb-license-11'", "fake-crdb-license-11")]
    [InlineData("SET CLUSTER SETTING server.host_based_authentication.configuration = 'host all all all ldap ldapserver=ldap.example.test ldapbindpasswd=fake-crdb-ldap-12'", "fake-crdb-ldap-12")]
    [InlineData("CREATE CHANGEFEED FOR t INTO 'webhook-https://h.example.test/x' WITH webhook_auth_header = 'Bearer fake-crdb-token-13'", "fake-crdb-token-13")]
    [InlineData("SET CLUSTER SETTING enterprise.license TO 'fake-crdb-license-14'", "fake-crdb-license-14")]
    [InlineData("SET CLUSTER SETTING \"enterprise.license\" = 'fake-crdb-license-15'", "fake-crdb-license-15")]
    [InlineData("SET CLUSTER SETTING server.oidc_authentication.client_secret TO 'fake-crdb-oidc-16'", "fake-crdb-oidc-16")]
    [InlineData("SET CLUSTER SETTING server.ldap_authentication.client.tls_key = 'fake-crdb-tlskey-17'", "fake-crdb-tlskey-17")]
    [InlineData("CREATE EXTERNAL CONNECTION c AS 'postgresql://h:26257/?sslinline=true&sslkey=fake-crdb-sslkey-18'", "fake-crdb-sslkey-18")]
    [InlineData("RESTORE FROM LATEST IN 'azure-blob://c/b?AZURE_ACCOUNT_NAME=a&AZURE%5FACCOUNT%5FKEY=fake-crdb-az-19'", "fake-crdb-az-19")]
    public void Passwords_passphrases_and_storage_credentials_are_redacted(string sql, string secret)
    {
        var r = new CockroachDbProvider().Language.RedactSecrets(sql);
        Assert.DoesNotContain(secret, r.Text);
        Assert.Contains(r.Secrets, s => s.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(secret, r.Mask($"ERROR: could not read {sql}"));
    }

    [Theory]
    [InlineData("BACKUP INTO 'nodelocal://1/backups'")]
    [InlineData("SELECT 'https://example.test/x' AS link")]
    [InlineData("SELECT * FROM t WHERE note = 'secret plans'")]
    [InlineData("SELECT 'https://example.test/?monkey=1&author=me' AS link")]
    public void A_URI_or_text_without_a_credential_is_kept(string sql) =>
        Assert.Equal(sql, new CockroachDbProvider().Language.RedactSecrets(sql).Text);

    [Fact]
    public void A_new_profile_connects_with_TLS_and_never_sends_a_cleartext_password_unverified()
    {
        var p = new Profile { Id = "p", Name = "crdb", Engine = Engine.CockroachDb, Host = "db.example.test", Auth = AuthKind.Password, Username = "u" };
        Assert.Equal(TlsMode.Default, p.TlsMode);
        var b = new NpgsqlConnectionStringBuilder(new CockroachDbProvider().BuildConnectionString(p, "fake-crdb-pw-9", null));
        Assert.Equal(SslMode.Require, b.SslMode);
        Assert.Equal(Querithm.Providers.Postgres.PostgresProvider.NoCleartextAuth, b.RequireAuth);
    }

    [Fact]
    public void A_built_connection_string_logged_by_mistake_shows_no_password()
    {
        var p = new Profile { Id = "p", Name = "crdb", Engine = Engine.CockroachDb, Host = "db.example.test", Auth = AuthKind.Password, Username = "u" };
        var cs = new CockroachDbProvider().BuildConnectionString(p, "fake-crdb-pw-10", null);
        Assert.DoesNotContain("fake-crdb-pw-10", LogScrubber.Scrub($"open failed: {cs}"));
    }

    [Fact]
    public async Task While_hidden_a_CockroachDB_profile_never_saves_or_opens()
    {
        var dir = Directory.CreateTempSubdirectory("qcrdb-hidden-").FullName;
        var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines([Engine.CockroachDb], null));
        await using (var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir))
        {
            var rpc = new RpcServer(services, () => { });
            var profile = new Profile { Id = "", Name = "crdb", Engine = Engine.CockroachDb, Host = "h", Auth = AuthKind.Password, Username = "u" };
            Assert.Equal("invalidProfile", (await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileSave(profile))).Code);
            var stored = services.Profiles.Save(profile);
            Assert.NotNull(Assert.Single(await rpc.ProfileList()).Unsupported);
            Assert.Equal("unsupportedProfile", Assert.Throws<QuerithmException>(() => services.Sessions.Open(new SessionOpenParams { ProfileId = stored.Id })).Code);
        }
        Directory.Delete(dir, true);
    }
}
