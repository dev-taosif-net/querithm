using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Logging;
using Querithm.Intelligence.Cassandra;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.Security;

/// <summary>
/// Phase D8, §13 rule 7 for CQL: nothing in the text hides a destructive statement from the guard. A text is safe only when
/// it was read; every other one is reported as not checked, or refused. And rule 1: a CQL map's secret never reaches a log
/// (how the statements themselves are masked: <see cref="SecretRedactionTests"/>).
/// </summary>
public class CassandraLanguageSecurityTests
{
    static readonly CassandraLanguageService Service = new();

    /// <summary>What Production asks about when the text runs: the guard's findings, or null when it ran unasked. The service stands behind a fake provider, so this is the sidecar's own path.</summary>
    static async Task<DestructiveFinding[]?> AskedOnProd(string cql)
    {
        await using var host = new TestHostWithFake();
        host.Provider.As(Engine.Pg, Service);
        var p = await host.Rpc.ProfileSave(new Profile { Id = "", Name = "s", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Password, Username = "u", Environment = EnvironmentKind.Prod });
        var s = await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "x" });
        var r = await host.Rpc.QueryExecute(new QueryExecuteParams { SessionId = s.SessionId, Sql = cql, Options = new ExecuteOptions { ConfirmedProd = true } });
        Assert.Equal(r.Blocked == null, r.ExecutionId != null);
        return r.Blocked?.Findings;
    }

    public static TheoryData<string, string> Hidden => new()
    {
        // Comments: CQL's do not nest, and '\r' ends a line comment as '\n' does.
        { "/* /* */ DROP TABLE t", "drop" },
        { "/* a /* b */ DROP TABLE t /* c */", "drop" },
        { "/*/ */ DROP TABLE t", "drop" },
        { "-- x\rDROP TABLE t", "drop" },
        { "// x\rDROP TABLE t", "drop" },
        { "-- x\r\nDROP TABLE t", "drop" },
        { "SELECT 1; -- '\nDROP TABLE t; -- '", "drop" },
        { "SELECT 1 // $$\n; DROP TABLE t // $$", "drop" },
        { "SELECT 1/**/;/**/DROP/**/TABLE/**/t", "drop" },
        // Strings and names: no backslash escape, no tag between the '$$'.
        { "SELECT 'a\\'; DROP TABLE t; --'", "drop" },
        { "SELECT 'it''s'; DROP TABLE t", "drop" },
        { "SELECT $$a$$; DROP TABLE t; SELECT $$b$$", "drop" },
        { "SELECT $$'$$; DROP TABLE t; --'", "drop" },
        { "SELECT \"a\"\"\"; DROP TABLE t", "drop" },
        { "SELECT $$ $x$ $$; DROP TABLE t", "drop" },
        { "TRUNCATE \"TABLE\"", "truncate" },
        { "TRUNCATE \"a;b\".\"--\"", "truncate" },
        // Batches: each statement inside counts, with or without the ';'.
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1); DROP TABLE t; APPLY BATCH", "drop" },
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1) DROP TABLE t APPLY BATCH", "drop" },
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1); DELETE FROM t WHERE id = 1 AND ck > 0; APPLY BATCH", "deleteRange" },
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1); APPLY BATCH DROP TABLE t", "drop" },
        { "BEGIN BATCH APPLY BATCH; TRUNCATE t", "truncate" },
        { "BEGIN BATCH UPDATE t SET v = 'APPLY BATCH' WHERE id = 1; DELETE FROM t WHERE id IN (1); APPLY BATCH", "deleteRange" },
        // The range a DELETE shows, however it is written.
        { "DELETE FROM t WHERE id = 1 AND ck/**/>/**/0", "deleteRange" },
        { "DELETE FROM t WHERE id = 1 AND ck>-1", "deleteRange" },
        { "DELETE FROM t WHERE \"token\" = 1 AND id iN (1)", "deleteRange" },
        { "DELETE FROM t WHERE ToKeN (id) = 1", "deleteRange" },
        { "DELETE FROM t WHERE id = 1 AND (\"IF\") > (1)", "deleteRange" },
        { "DELETE FROM t WHERE \"where\" = 1 AND ck < 1", "deleteRange" },
        { "DELETE \"where\" FROM t WHERE id IN (1)", "deleteRange" },
        // A character the server refuses stands in front.
        { "\u00A0DROP TABLE t", "drop" },
        { "\0DROP TABLE t", "drop" },
        { "SELECT 1;\uFEFFDROP TABLE t", "drop" },
        { "[] DROP TABLE t", "drop" },
        { "\uFEFFDROP TABLE t", "drop" },
        { "CREATE/**/OR/**/REPLACE/**/FUNCTION f () CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ ; $$", "alter" },
    };

    [Theory]
    [MemberData(nameof(Hidden))]
    public async Task Nothing_hides_a_destructive_statement(string cql, string rule)
    {
        Assert.Contains(rule, Service.Classify(cql).Destructive.Select(d => d.Rule));
        Assert.Contains(rule, (await AskedOnProd(cql))!.Select(d => d.Rule));
    }

    /// <summary>No statement the server would run stands here, but none was read either: Production asks.</summary>
    [Theory]
    [InlineData("DR\u041EP TABLE t")] // a Cyrillic O
    [InlineData("\uFF24ROP TABLE t")] // a full-width D
    [InlineData("DR\u200BOP TABLE t")] // a zero-width space
    [InlineData("DROP\u00A0TABLE\u00A0t; SELECT 1")]
    [InlineData("DROP\vTABLE t")]
    [InlineData("SELECT 'a; DROP TABLE t")]
    [InlineData("SELECT \"a; DROP TABLE t")]
    [InlineData("SELECT $$a; DROP TABLE t")]
    [InlineData("SELECT $a$; DROP TABLE t; $a$")]
    [InlineData("SELECT 1 /* ; DROP TABLE t")]
    [InlineData("SELECT 1DROP TABLE t")]
    [InlineData("SELECT v FROM t # x\n; SELECT 1")]
    [InlineData("SELECT `a; DROP TABLE t`")]
    [InlineData("EXPLAIN DELETE FROM t WHERE id IN (1)")]
    public async Task What_was_not_read_is_asked_about(string cql) => Assert.NotEmpty((await AskedOnProd(cql))!);

    [Theory]
    [InlineData("SELECT * FROM t WHERE v = 'DROP TABLE t'")]
    [InlineData("SELECT \"DROP\" FROM \"TRUNCATE\" -- DROP TABLE t")]
    [InlineData("SELECT $$; DROP TABLE t$$ FROM t")]
    [InlineData("/* DROP TABLE t */ SELECT 1")]
    [InlineData("INSERT INTO t (id, v) VALUES (1, 'x'); INSERT INTO t (id, v) VALUES (2, '\u041E\u200B')")]
    public async Task Text_that_only_names_one_is_not_asked_about(string cql) => Assert.Null(await AskedOnProd(cql));

    /// <summary>A refusal is stronger than any confirmation.</summary>
    [Theory]
    [InlineData("BEGIN BATCH DROP TABLE t;")]
    [InlineData("COPY t FROM 'x.csv'")]
    [InlineData("BEGIN TRANSACTION DELETE FROM t WHERE id = 1; COMMIT TRANSACTION")]
    public async Task No_flag_lifts_a_refusal(string cql)
    {
        await using var host = new TestHostWithFake();
        host.Provider.As(Engine.Pg, Service);
        var p = await host.Rpc.ProfileSave(new Profile { Id = "", Name = "s", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Password, Username = "u" });
        var s = await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "x" });
        var e = await Assert.ThrowsAsync<QuerithmException>(() => host.Rpc.QueryExecute(new QueryExecuteParams { SessionId = s.SessionId, Sql = cql, Options = new ExecuteOptions { ConfirmedProd = true, ConfirmedDestructive = true } }));
        Assert.Equal(("refused", Service.Classify(cql).Refusal), (e.Code, e.Message));
    }

    // ------------------------------------------------------------------------------------------------ §13 rule 1

    [Theory]
    [InlineData("failed: CREATE ROLE r WITH OPTIONS = {'password': 'pw1-x', 'a': 'b'}", "failed: CREATE ROLE r WITH OPTIONS = {'password': '***', 'a': 'b'}")]
    [InlineData("failed: {'bind_password' : 'it''s', 'a': 'b'}", "failed: {'bind_password' : '***', 'a': 'b'}")]
    [InlineData("failed: {'api_key':$$k'1$$}", "failed: {'api_key':'***'}")]
    [InlineData("failed: {'privateKey': 'k1', 'credentials': 'c1', 'pass': 'p1'}", "failed: {'privateKey': '***', 'credentials': '***', 'pass': '***'}")]
    [InlineData("failed: {'password': 'open", "failed: {'password': '***'")]
    [InlineData("failed: {'password': 12345678, 'n': 5}", "failed: {'password': ***, 'n': 5}")]
    [InlineData("failed: {'api_token': 5b6962dd-3f90-4c93-8f61-eabfa4a803e2}", "failed: {'api_token': ***}")]
    [InlineData("failed: SET m['password'] = 'pw1-x', m['api_token']= 12345678, m['sort_key'] = 'eu'", "failed: SET m['password'] = '***', m['api_token']= ***, m['sort_key'] = 'eu'")]
    [InlineData("failed: IF m['api_token'] = 12345678; value 12345678 bad", "failed: IF m['api_token'] = ***; value *** bad")]
    [InlineData("failed: f(m['api_token'] = 12345678) value 12345678", "failed: f(m['api_token'] = ***) value ***")]
    [InlineData("failed: IF m['password'] != 'pw1-x'", "failed: IF m['password'] != '***'")]
    [InlineData("failed: {'password': \"pw1\", 'db_pass': 'pw2'}", "failed: {'password': '***', 'db_pass': '***'}")]
    [InlineData("row {'sort_key': 'north', 'compass': 'north', 'use_token': true}", "row {'sort_key': 'north', 'compass': 'north', 'use_token': true}")]
    [InlineData("failed: {'password': 'Hunter2$'} then Hunter2$ again", "failed: {'password': '***'} then *** again")]
    [InlineData("failed: {'password': $$pa$$$$} x", "failed: {'password': '***'$$} x")]
    // The patterns for JSON come first: a value that looks like a map does not take their closing quote.
    [InlineData("{\"password\":[\"x 'token': 'y\"]}", "{\"password\":[\"***\"]}")]
    [InlineData("options {'class': 'SimpleStrategy', 'replication_factor': '1'}", "options {'class': 'SimpleStrategy', 'replication_factor': '1'}")]
    public void A_cql_maps_secret_never_reaches_a_log(string line, string scrubbed) => Assert.Equal(scrubbed, LogScrubber.Scrub(line));
}
