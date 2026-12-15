using MySqlConnector;
using Querithm.Contract;
using Querithm.Core.Compare;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;
using Querithm.Providers.MySql;

namespace Querithm.Tests;

/// <summary>
/// Phase D7 (TiDB): the rules that need no server — TiDB's reading of executable comments and its own
/// statements in the production guard, storage-URL secrets, the table-format plans, versions, refusals and errors. The
/// same behaviour against the pinned server is in Integration/TiDbIntegrationTests.
/// </summary>
public sealed class TiDbLanguageTests
{
    static readonly TiDbLanguageService Ti = new();

    static string[] Rules(string sql) => Ti.Classify(sql).Destructive.Select(f => f.Rule).ToArray();

    [Theory]
    // TiDB runs /*T! … */ (measured: `/*T! DELETE FROM g1 WHERE id = 1 */` deleted the row); MySQL reads a comment.
    [InlineData("/*T! DELETE FROM t */", "deleteWithoutWhere")]
    [InlineData("SELECT 1 /*T![clustered_index] ; DROP TABLE t */", "drop")]
    [InlineData("SELECT 1 /*T![feature_a,feature_b] ; TRUNCATE TABLE t */", "truncate")]
    // TiDB runs /*!NNNNN … */ whatever the version (measured with 99999).
    [InlineData("/*!99999 DELETE FROM t */", "deleteWithoutWhere")]
    // Statements only TiDB has.
    [InlineData("BATCH ON id LIMIT 1000 DELETE FROM t WHERE created < '2020-01-01'", "nonTransactional")]
    [InlineData("BATCH LIMIT 100 DELETE FROM t", "deleteWithoutWhere")]
    // QA 2026-12-09: DRY is not reserved, so a shard column named dry is no dry run.
    [InlineData("BATCH ON dry LIMIT 1000 DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("BATCH ON t.dry LIMIT 1000 UPDATE t SET a = 1", "updateWithoutWhere")]
    [InlineData("BATCH ON `dry` LIMIT 1000 DELETE FROM t", "nonTransactional")]
    [InlineData("FLASHBACK CLUSTER TO TIMESTAMP '2026-12-01 00:00:00'", "flashback")]
    [InlineData("RESTORE DATABASE * FROM 'local:///backup'", "restore")]
    // QA 2026-12-09: data copied out of the cluster, and a setting changed on every node.
    [InlineData("BACKUP DATABASE * TO 's3://b/p'", "backup")]
    [InlineData("SET CONFIG tikv `split.qps-threshold` = 1000", "clusterConfig")]
    [InlineData("IMPORT INTO t FROM '/data/t.csv'", "import")]
    [InlineData("ADMIN CANCEL DDL JOBS 42", "admin")]
    [InlineData("ADMIN CLEANUP INDEX t ix", "admin")]
    [InlineData("SHUTDOWN", "shutdown")]
    public void TiDbs_own_reading_and_statements_are_destructive_findings(string sql, string rule)
    {
        Assert.Contains(rule, Rules(sql));
        Assert.True(Ti.Classify(sql).Destructive.All(f => f.Description.Length > 0));
    }

    // OPEN-ITEMS 2026-12-09 (owner's decision): SET GLOBAL is read as the MySQL service reads it (no confirmation); SET
    // CONFIG, which changes the nodes' own configuration, keeps its finding.
    [Theory]
    [InlineData("SET GLOBAL tidb_mem_quota_query = 1073741824")]
    [InlineData("SET @@GLOBAL.max_connections = 100")]
    [InlineData("SET GLOBAL sql_mode = ''")]
    [InlineData("GRANT SELECT ON db.* TO u")]
    [InlineData("REVOKE ALL ON *.* FROM u")]
    public void Set_global_grant_and_revoke_are_read_as_on_mysql(string sql)
    {
        var my = new MySqlLanguageService().Classify(sql);
        var ti = Ti.Classify(sql);
        Assert.Equal(my.Destructive.Select(f => f.Rule).Order(), ti.Destructive.Select(f => f.Rule).Order());
        Assert.Equal(my.HasDdl, ti.HasDdl);
    }

    [Theory]
    // Review 2026-12-08: TiDB's own statements in the readings of other sql_modes — under NO_BACKSLASH_ESCAPES the quote
    // ends at the backslash, under ANSI_QUOTES "x\" is a name, and what follows runs.
    [InlineData(@"SELECT 'x\'; FLASHBACK CLUSTER TO TIMESTAMP '2026-12-01 00:00:00'; -- '", "flashback")]
    [InlineData(@"SELECT ""x\""; SHUTDOWN; -- """, "shutdown")]
    [InlineData(@"SELECT 'x\'; BATCH ON id LIMIT 10 DELETE FROM t; -- '", "nonTransactional")]
    public void TiDbs_own_statements_count_in_every_sql_mode_reading(string sql, string rule) => Assert.Contains(rule, Rules(sql));

    [Fact]
    public void A_storage_url_another_sql_mode_reveals_is_masked_too()
    {
        var r = Ti.RedactSecrets(@"SELECT 'a\'; BACKUP DATABASE * TO 's3://b/p?secret-access-key=zz9secret'; -- '");
        Assert.DoesNotContain("zz9secret", r.Text);
    }

    // QA 2026-12-09: global sort's storage URL is set with SET, not a storage verb; its keys must not reach history.
    [Theory]
    [InlineData("SET GLOBAL tidb_cloud_storage_uri = 's3://b/p?access-key=AKfake9&secret-access-key=SKfake9'", "SKfake9")]
    [InlineData("SET @@global.tidb_cloud_storage_uri = 'gcs://b/p?credentials-file=/k.json&access-key=AKfake8'", "AKfake8")]
    [InlineData("SELECT 'https://u:pwfake7@h/x'", "pwfake7")]
    public void A_credential_url_in_any_statement_is_masked(string sql, string secret)
    {
        var r = Ti.RedactSecrets(sql);
        Assert.DoesNotContain(secret, r.Text);
        Assert.Contains(r.Secrets, s => s.Contains(secret));
    }

    [Fact]
    public void A_url_without_a_credential_outside_storage_statements_is_kept() =>
        Assert.Equal("SELECT 'https://example.invalid/x?page=2'", Ti.RedactSecrets("SELECT 'https://example.invalid/x?page=2'").Text);

    [Theory]
    [InlineData("SELECT * FROM t WHERE id = 1")]
    [InlineData("BATCH ON id LIMIT 1000 DRY RUN DELETE FROM t")] // a dry run only prints the statements
    [InlineData("BATCH ON dry LIMIT 1000 DRY RUN QUERY DELETE FROM t")]
    [InlineData("FLASHBACK TABLE t TO t_restored")] // brings a dropped table back
    [InlineData("ADMIN SHOW DDL JOBS")]
    [InlineData("ADMIN CHECK TABLE t")]
    [InlineData("SELECT 1 /* T! not an executable comment */")]
    public void Reads_and_harmless_statements_are_not_findings(string sql) => Assert.Empty(Rules(sql));

    [Fact]
    public void An_unknown_feature_comment_is_also_read_as_a_comment_so_a_quote_inside_it_hides_nothing()
    {
        // A server without the feature skips the comment: the DROP after it runs. Read with the comment as code the quote
        // opens a string that swallows the DROP, so both readings are classified.
        var sql = "SELECT 1 /*T![no_such_feature] ' */; DROP TABLE t; -- '";
        Assert.Contains("drop", Rules(sql));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE p() BEGIN SELECT 1; END", "stored procedures")]
    [InlineData("CREATE DEFINER = `root`@`%` PROCEDURE p() SELECT 1", "stored procedures")]
    [InlineData("CREATE FUNCTION f() RETURNS INT RETURN 1", "stored functions")]
    [InlineData("CREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1", "triggers")]
    [InlineData("CREATE EVENT e ON SCHEDULE EVERY 1 DAY DO SELECT 1", "event scheduler")]
    [InlineData("/*T! CREATE TRIGGER tr BEFORE INSERT ON t FOR EACH ROW SET NEW.a = 1 */", "triggers")]
    public void Object_kinds_TiDB_lacks_are_refused_before_they_run(string sql, string reason) =>
        Assert.Contains(reason, Ti.Classify(sql).Refusal);

    [Theory]
    [InlineData("CREATE TABLE event (id INT)")]
    [InlineData("CREATE VIEW v AS SELECT trigger_name AS `procedure` FROM t")]
    [InlineData("CREATE SEQUENCE s")]
    public void Other_creates_are_not_refused(string sql) => Assert.Null(Ti.Classify(sql).Refusal);

    [Fact]
    public void Mysql_reading_still_applies_on_top()
    {
        Assert.Contains("deleteWithoutWhere", Rules("DELETE FROM t"));
        Assert.NotNull(Ti.Classify("LOAD DATA LOCAL INFILE '/etc/passwd' INTO TABLE t").Refusal);
        Assert.True(Ti.Classify("RECOVER TABLE t").HasDdl);
    }

    [Theory]
    [InlineData("BACKUP DATABASE * TO 's3://bucket/path?access-key=AKIAEXAMPLE&secret-access-key=examplesecret'", "examplesecret")]
    [InlineData("RESTORE DATABASE shop FROM 'azure://c/p?account-key=examplekey'", "examplekey")]
    [InlineData("IMPORT INTO t FROM 'gcs://b/f.csv?credentials-file=/k.json' WITH thread = 4", "credentials-file")]
    [InlineData("LOAD DATA INFILE 's3://b/f.csv?access-key=AK&secret-access-key=examplesecret' INTO TABLE t", "examplesecret")]
    [InlineData("/*T! BACKUP DATABASE * TO 's3://b/p?secret-access-key=hidden' */", "hidden")]
    public void Storage_urls_are_masked_before_text_is_kept(string sql, string secret)
    {
        var r = Ti.RedactSecrets(sql);
        Assert.DoesNotContain(secret, r.Text);
        Assert.Contains(SecretRedaction.Mask, r.Text);
        Assert.Equal("*** failed", r.Mask($"{r.Secrets.First()} failed"));
    }

    [Fact]
    public void Mysqls_secrets_are_masked_in_both_readings_and_plain_text_is_left_alone()
    {
        Assert.DoesNotContain("pw1", Ti.RedactSecrets("CREATE USER u IDENTIFIED BY 'pw1'").Text);
        Assert.DoesNotContain("pw2", Ti.RedactSecrets("/*T! ALTER USER u IDENTIFIED BY 'pw2' */").Text);
        const string plain = "SELECT 'https://example.test/?q=1' AS url";
        Assert.Equal(plain, Ti.RedactSecrets(plain).Text);
    }

    [Theory]
    [InlineData("SELECT * FROM t", true)]
    [InlineData("SELECT * FROM t /*T! WHERE 1 = 0 */", false)]
    [InlineData("SELECT * FROM t /*!50000 FOR UPDATE */", false)]
    public void A_text_with_an_executable_comment_is_never_stopped_at_the_row_limit(string sql, bool plain)
    {
        var snap = new SchemaSnapshot
        {
            ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, RefreshedAt = 1, Fks = [],
            Objects = [new SnapObject { Schema = "db", Name = "t", Kind = ObjectKind.Table }],
        };
        Assert.Equal(plain, Ti.IsPlainQuery(sql, snap));
    }
}

public sealed class TiDbPlanTests
{
    static readonly TiDbPlans Plans = new();

    const string Verbose = """
        [{"text":"SELECT * FROM t1 JOIN t2 ON t1.id = t2.p","columns":["id","estRows","estCost","task","access object","operator info"],"rows":[
        ["IndexHashJoin_31","0.33","2033.87","root","","inner join, inner:TableReader_25"],
        ["├─IndexReader_46(Build)","1.00","22.01","root","","index:IndexFullScan_45"],
        ["│ └─IndexFullScan_45","1.00","203.50","cop[tikv]","table:t2, index:fk_p(p)","keep order:false, stats:pseudo"],
        ["└─TableReader_25(Probe)","0.33","137.78","root","","data:Selection_24"],
        ["  └─Selection_24","0.33","466.80","cop[tikv]","","gt(querithm.t1.v, \"a\")"],
        ["    └─TableRangeScan_23","1.00","416.90","cop[tikv]","table:t1","range: decided by [querithm.t2.p], keep order:false"]]}]
        """;

    static IEnumerable<PlanNode> All(PlanNode n) => n.Children.SelectMany(All).Prepend(n);

    [Fact]
    public void The_verbose_table_becomes_the_operator_tree()
    {
        var st = Plans.Parse(Verbose).Statements.Single();
        var root = st.Root!;
        Assert.Equal("IndexHashJoin", root.Operator);
        Assert.Equal(2, root.Children.Length);
        Assert.Equal(("IndexReader (Build)", "TableReader (Probe)"), (root.Children[0].Operator, root.Children[1].Operator));
        var scan = Assert.Single(root.Children[0].Children);
        Assert.Equal(("IndexFullScan", "t2", 203.5), (scan.PhysicalOp, scan.ObjectName, scan.SubtreeCost));
        Assert.Equal("TableRangeScan", root.Children[1].Children.Single().Children.Single().PhysicalOp);
        Assert.Equal(6, All(root).Count());
        Assert.Equal(2033.87, root.SubtreeCost);
        Assert.Equal("cop[tikv]", scan.Properties["task"]);
        // t2 has no statistics: the estimates are guesses, and the plan says so.
        Assert.Contains(st.Warnings, w => w.Contains("t2") && w.Contains("stats:pseudo"));
    }

    [Fact]
    public void Explain_analyze_carries_actual_rows_loops_and_time()
    {
        const string raw = """
            [{"text":"SELECT 1","columns":["id","estRows","estCost","actRows","task","access object","execution info","operator info","memory","disk"],"rows":[
            ["Projection_9","1.00","2042.86","3","root","","time:880.5µs, loops:2, RU:0.96, Concurrency:OFF","a","10.9 KB","N/A"],
            ["└─TableReader_14","1.00","347.76","3","root","","time:1.5ms, loops:2, cop_task: {num: 1, max: 97.8µs}","data:x","N/A","N/A"]]}]
            """;
        var root = Plans.Parse(raw).Statements.Single().Root!;
        Assert.Equal((3.0, 2.0), (root.ActualRows, root.ActualExecutions));
        Assert.Equal(0.8805, root.ElapsedMs!.Value, 6);
        Assert.Equal(1.5, root.Children.Single().ElapsedMs!.Value, 6);
        Assert.False(root.Properties.ContainsKey("disk")); // N/A is no value
    }

    [Theory]
    [InlineData("35ns", 0.000035)]
    [InlineData("12.3ms", 12.3)]
    [InlineData("1.5s", 1500)]
    [InlineData("1m2.5s", 62500)]
    [InlineData("2h1m0s", 7260000)]
    public void Durations_read_in_every_unit_TiDB_prints(string text, double ms) =>
        Assert.Equal(ms, TiDbPlans.Duration(text)!.Value, 6);

    [Fact]
    public void A_table_pasted_from_a_client_and_tidb_json_both_read()
    {
        const string boxed = """
            +-----------------------+---------+-----------+---------------+----------------------+
            | id                    | estRows | task      | access object | operator info        |
            +-----------------------+---------+-----------+---------------+----------------------+
            | TableReader_5         | 1.00    | root      |               | data:TableFullScan_4 |
            | └─TableFullScan_4     | 1.00    | cop[tikv] | table:t1      | keep order:false     |
            +-----------------------+---------+-----------+---------------+----------------------+
            """;
        var root = Plans.Parse(boxed).Statements.Single().Root!;
        Assert.Equal(("TableReader", "TableFullScan", "t1"), (root.Operator, root.Children.Single().Operator, root.Children.Single().ObjectName));
        var tabbed = "id\testRows\ttask\taccess object\toperator info\nTableReader_5\t1.00\troot\t\tdata:x\n└─TableFullScan_4\t1.00\tcop[tikv]\ttable:t1\tkeep order:false";
        Assert.Single(Plans.Parse(tabbed).Statements.Single().Root!.Children);
        const string json = """[{"id":"TableReader_5","estRows":"10000.00","actRows":"1","taskType":"root","executeInfo":"time:198.7µs, loops:2","subOperators":[{"id":"TableFullScan_4","estRows":"10000.00","taskType":"cop[tikv]","accessObject":"table:t1","operatorInfo":"keep order:false, stats:pseudo"}]}]""";
        var j = Plans.Parse(json).Statements.Single();
        Assert.Equal(("TableReader", 1.0, "t1"), (j.Root!.Operator, j.Root.ActualRows!.Value, j.Root.Children.Single().ObjectName));
    }

    [Theory]
    [InlineData("not a plan")]
    [InlineData("[{\"text\":\"x\"}]")]
    [InlineData("[42]")]
    [InlineData("id\tfoo\nx\ty")]
    public void Anything_else_is_not_a_plan(string raw) =>
        Assert.ThrowsAny<Exception>(() => Plans.Parse(raw));

    [Fact]
    public void Writes_and_executable_comments_get_no_plan_and_reads_get_both()
    {
        Assert.Null(Plans.Refusal("SELECT * FROM t", PlanMode.Actual));
        Assert.Null(Plans.Refusal("TABLE t", PlanMode.Actual));
        Assert.Null(Plans.Refusal("UPDATE t SET a = 1", PlanMode.Estimated));
        Assert.Equal(TiDbPlans.WriteRefusal, Plans.Refusal("UPDATE t SET a = 1", PlanMode.Actual));
        Assert.Equal(TiDbPlans.WriteRefusal, Plans.Refusal("BATCH ON id LIMIT 10 DELETE FROM t", PlanMode.Actual));
        Assert.Equal(TiDbPlans.CommentRefusal, Plans.Refusal("SELECT 1 /*T! ; DELETE FROM t */", PlanMode.Estimated));
        Assert.Equal(TiDbPlans.CommentRefusal, Plans.Refusal("SELECT 1 /*!99999 , 2 */", PlanMode.Estimated));
    }
}

public sealed class TiDbProviderRulesTests
{
    static readonly TiDbProvider P = new();

    [Theory]
    [InlineData("8.0.11-TiDB-v8.5.8", "8.5.8")]
    [InlineData("8.0.11-TiDB-v7.5.2-serverless", "7.5.2-serverless")]
    [InlineData("5.7.25-TiDB-v6.5.0", "6.5.0")]
    public void The_product_version_is_tidbs_not_the_mysql_version_it_reports_first(string raw, string version) =>
        Assert.Equal(version, TiDbProvider.TiDbVersion(raw));

    [Fact]
    public void Only_a_tidb_server_of_the_supported_release_opens()
    {
        Assert.Null(TiDbProvider.ServerRefusal("8.0.11-TiDB-v8.5.8"));
        Assert.Null(TiDbProvider.ServerRefusal("8.0.11-TiDB-v9.0.0"));
        Assert.Contains("not TiDB", TiDbProvider.ServerRefusal("8.4.13"));
        Assert.Contains("MySQL / MariaDB connection", TiDbProvider.ServerRefusal("11.8.9-MariaDB-ubu2404"));
        Assert.Contains("8.5 and later", TiDbProvider.ServerRefusal("8.0.11-TiDB-v7.5.2"));
        Assert.Contains("8.5 and later", TiDbProvider.ServerRefusal("8.0.11-TiDB-vX"));
        // The open path asks the provider's hook, so a TiDB profile refuses what ServerRefusal refuses.
        Assert.Equal(TiDbProvider.ServerRefusal("8.4.13"), P.RefuseServer("8.4.13"));
        Assert.Null(P.RefuseServer("8.0.11-TiDB-v8.5.8"));
    }

    /// <summary>Since TiDB left the dev setting (2026-12-14), a MySQL / MariaDB profile refuses a TiDB server a TiDB profile opens, and keeps MySQL's and MariaDB's.</summary>
    [Fact]
    public void A_mysql_profile_refuses_a_tidb_server_and_opens_mysql_and_mariadb()
    {
        var my = new MySqlProvider();
        Assert.Equal(MySqlProvider.TiDbUnderMySqlRefusal, my.RefuseServer("8.0.11-TiDB-v8.5.8"));
        Assert.Equal(MySqlProvider.TiDbUnderMySqlRefusal, my.RefuseServer("8.0.11-TiDB-v9.0.0"));
        // A TiDB older than a TiDB profile opens keeps opening as MySQL: refused by both it would be reachable by neither.
        Assert.Null(my.RefuseServer("5.7.25-TiDB-v6.5.0"));
        Assert.Null(my.RefuseServer("8.0.11-TiDB-v7.5.2-serverless"));
        Assert.NotNull(TiDbProvider.ServerRefusal("8.0.11-TiDB-v7.5.2-serverless"));
        Assert.Contains("Use a TiDB connection", MySqlProvider.TiDbUnderMySqlRefusal);
        Assert.Null(my.RefuseServer("8.4.13"));
        Assert.Null(my.RefuseServer("11.8.9-MariaDB-ubu2404"));
        Assert.Null(my.RefuseServer("5.7.44-log"));
    }

    /// <summary>Releases before the pinned 8.5 LTS (no fixture runs them) are refused at connect, with the version said.</summary>
    [Theory]
    [InlineData("8.0.11-TiDB-v8.4.0", "8.4.0")]
    [InlineData("8.0.11-TiDB-v8.1.2", "8.1.2")]
    [InlineData("8.0.11-TiDB-v7.5.6", "7.5.6")]
    [InlineData("8.0.11-TiDB-v7.1.0", "7.1.0")]
    [InlineData("5.7.25-TiDB-v6.5.12", "6.5.12")]
    [InlineData("5.7.25-TiDB-v5.4.3", "5.4.3")]
    public void A_release_before_the_supported_one_is_refused_with_its_version(string raw, string version)
    {
        Assert.Equal($"This TiDB server is version {version}; Querithm works with TiDB 8.5 and later.", TiDbProvider.ServerRefusal(raw));
    }

    [Fact]
    public void The_driver_gets_no_command_timeout_and_core_cancels_through_the_provider()
    {
        var profile = new Profile { Id = "p", Name = "t", Engine = Engine.TiDb, Host = "db.example.test", Auth = AuthKind.Password, Username = "root", CommandTimeoutS = 30 };
        var b = new MySqlConnectionStringBuilder(P.BuildConnectionString(profile, "x", null));
        Assert.Equal(0u, b.DefaultCommandTimeout);
        Assert.Equal(4000u, b.Port);
        Assert.False(b.AllowLoadLocalInfile);
        Assert.Equal(MySqlSslMode.VerifyFull, b.SslMode);
        Assert.Equal((0, true, 4000, "TiDB"), (P.Traits.FixedCommandTimeoutS, P.Traits.CancelsOnlyThroughProvider, P.Traits.DefaultPort, P.Traits.Name));
        Assert.Equal(("db.example.test", 4000, (string?)null), P.TunnelTarget(profile));
        Assert.Equal(Engine.TiDb, P.Engine);
        Assert.Equal(Dialect.MySql, P.Dialect);
        Assert.False(new MySqlProvider().Traits.CancelsOnlyThroughProvider);
    }

    [Fact]
    public void Features_tidb_lacks_are_refused_with_the_reason()
    {
        foreach (var f in new[] { Feature.ChangeDatabase, Feature.Transactions, Feature.DataEdit, Feature.Import, Feature.References,
                     Feature.SchemaCompare, Feature.SchemaCompareApply, Feature.DataCompare, Feature.DataCompareApply }) Assert.Null(P.FeatureRefusal(f));
        Assert.IsType<TiDbSchemaCompare>(P.SchemaCompare);
        Assert.IsType<TiDbDataCompare>(P.DataCompare);
        Assert.Null(P.FeatureRefusal(Feature.Monitor));
        Assert.IsType<TiDbActivity>(P.Activity);
        Assert.Null(P.LinkedServers);
        Assert.IsType<TiDbLanguageService>(P.Language);
        Assert.IsType<TiDbPlans>(P.Plans);
        Assert.IsType<TiDbTransactions>(P.Transactions);
    }

    [Fact]
    public void One_kill_per_command_and_a_failed_kill_can_be_sent_again()
    {
        using var cmd = new MySqlCommand();
        var sent = 0;
        // Core reaches Cancel twice for one Cancel: one KILL.
        TiDbProvider.OncePerCommand(cmd, () => sent++);
        TiDbProvider.OncePerCommand(cmd, () => sent++);
        Assert.Equal(1, sent);
        // A KILL whose side connection failed is not counted: the next Cancel sends one.
        using var other = new MySqlCommand();
        Assert.Throws<TimeoutException>(() => TiDbProvider.OncePerCommand(other, () => throw new TimeoutException("connect")));
        TiDbProvider.OncePerCommand(other, () => sent++);
        Assert.Equal(2, sent);
    }

    [Fact]
    public void The_kills_side_connection_is_bounded_and_never_cancels_its_own_kill_through_another_connection()
    {
        // CancellationTimeout -1: a KILL that hits its 3 s command timeout closes its socket there; MySqlConnector's default
        // would send a KILL for it over yet another connection (OPEN-ITEMS 2026-12-09, TiDB cancel-wait leftovers (a)).
        var b = TiDbProvider.KillConnectionString("Server=tidb.example.test;Port=4000;User ID=app;Password=pw;Pooling=true;Cancellation Timeout=2");
        Assert.Equal((false, 3u, 3u, -1), (b.Pooling, b.ConnectionTimeout, b.DefaultCommandTimeout, b.CancellationTimeout));
        Assert.Equal("tidb.example.test", b.Server);
    }

    [Fact]
    public void A_pasted_connection_string_is_read_as_a_tidb_profile()
    {
        var basis = new Profile { Id = "", Name = "", Engine = Engine.TiDb, Auth = AuthKind.Password };
        var r = P.ParseConnectionString("Server=tidb.example.test;Port=4000;User ID=app;Password=pw;Database=shop", basis);
        Assert.Equal((Engine.TiDb, "tidb.example.test", (int?)4000, "app", "shop", "pw"), (r.Profile.Engine, r.Profile.Host, r.Profile.Port, r.Profile.Username, r.Profile.DatabaseDefault, r.Secret));
        // Port 4000 ranks the string as TiDB's over MySQL's, the same keywords otherwise.
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Server"] = "h", ["Port"] = "4000", ["User ID"] = "u" };
        Assert.True(P.ConnectionStringAffinity(keys).Distinctive > new MySqlProvider().ConnectionStringAffinity(keys).Distinctive);
    }

    [Fact]
    public void The_drivers_failed_cancel_cleanup_and_tidbs_errors_are_said_in_the_users_terms()
    {
        var cleanup = MySqlExceptionFor(1064, "You have an error in your SQL syntax; check the manual that corresponds to your TiDB version for the right syntax to use line 1 column 45 near \"@__MySqlConnector__Sleep;\" ");
        var said = Assert.Single(P.TranslateException(cleanup, "SELECT SLEEP(10)"));
        Assert.Contains("cancelled", said.Message);
        Assert.Contains("rolled back", said.Message);
        var tooLarge = Assert.Single(P.TranslateException(MySqlExceptionFor(8004, "Transaction is too large, size: 104857600"), "INSERT INTO t VALUES (1)"));
        Assert.Contains("Transaction is too large", tooLarge.Message);
        Assert.Contains("txn-total-size-limit", tooLarge.Message);
        Assert.Contains("run it again", Assert.Single(P.TranslateException(MySqlExceptionFor(9007, "Write conflict, txnStartTS=1"), "COMMIT")).Message);
        Assert.Contains("not known", TiDbErrors.Explain(2));
        Assert.Equal("Duplicate entry", Assert.Single(P.TranslateException(MySqlExceptionFor(1062, "Duplicate entry"), "INSERT")).Message);
        Assert.True(P.IsCancelError(MySqlExceptionFor(1317, "Query execution was interrupted")));
        Assert.False(P.IsCancelError(MySqlExceptionFor(3024, "maximum statement execution time exceeded")));
        // A stop inside TiDB's memory tables (information_schema) is said in the user's terms too.
        Assert.Contains("max_execution_time", Assert.Single(P.TranslateException(MySqlExceptionFor(1105, "context canceled"), "SELECT 1")).Message);
        Assert.Equal("other", Assert.Single(P.TranslateException(MySqlExceptionFor(1105, "other"), "SELECT 1")).Message);
    }

    /// <summary>MySqlConnector raises these itself; its constructors are internal (as MySqlTransactionStateTests builds them).</summary>
    internal static MySqlException MySqlExceptionFor(int number, string message)
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
        var ctor = typeof(MySqlException).GetConstructors(flags)
            .Where(c => c.GetParameters() is { Length: > 0 } ps && ps[0].ParameterType == typeof(MySqlErrorCode)
                        && ps.Skip(1).All(p => p.ParameterType == typeof(string) || p.ParameterType == typeof(Exception)))
            .OrderBy(c => c.GetParameters().Length).First();
        var args = ctor.GetParameters().Select((p, i) => i == 0 ? (MySqlErrorCode)number : p.ParameterType == typeof(string) ? (object)message : null).ToArray();
        return (MySqlException)ctor.Invoke(args);
    }
}

/// <summary>Phase D7 TiDB compare rules (TiDbCompare.cs); the scripts against the pinned server are in Integration/TiDbCompareTests.</summary>
public sealed class TiDbCompareRulesTests
{
    static readonly TiDbSchemaCompare Sc = new();
    static readonly ISchemaCompareDialect D = Sc;

    [Theory]
    [InlineData("PK_AUTO_RANDOM_BITS=5", "auto_random(5)", 0)]
    [InlineData("PK_AUTO_RANDOM_BITS=4, RANGE BITS=54", "auto_random(4, 54)", 0)]
    [InlineData("SHARD_BITS=4", null, 4)]
    [InlineData("NOT_SHARDED(PK_IS_HANDLE)", null, 0)]
    [InlineData("NOT_SHARDED", null, 0)]
    [InlineData(null, null, 0)]
    public void The_sharding_info_tidb_reports_becomes_auto_random_or_shard_bits(string? info, string? autoRandom, int shard) =>
        Assert.Equal((autoRandom, shard), TiDbSchemaCompare.Sharding(info));

    [Fact]
    public void Table_options_are_written_and_read_back_on_tokens()
    {
        var text = TiDbSchemaCompare.OptionsText("utf8mb4_bin", 4, "p`1");
        Assert.Equal("COLLATE=utf8mb4_bin SHARD_ROW_ID_BITS=4 PLACEMENT POLICY=`p``1`", text);
        Assert.Equal(("utf8mb4_bin", 4, "p`1"), TiDbSchemaCompare.ReadOptions(text));
        Assert.Null(TiDbSchemaCompare.OptionsText(null, 0, null));
        Assert.Equal(((string?)null, 0, (string?)null), TiDbSchemaCompare.ReadOptions(null));
    }

    static ModelTable T(string? options, ModelKey? pk = null) => new()
    {
        Schema = "db", Name = "t", Columns = [new ModelColumn { Name = "id", Type = "bigint" }], PrimaryKey = pk, Options = options,
    };

    [Fact]
    public void Only_the_options_that_changed_are_altered_and_a_removed_one_goes_back_to_its_default()
    {
        Assert.Equal("ALTER TABLE `db`.`t` SHARD_ROW_ID_BITS=3;", D.AlterTableOptions(T("COLLATE=utf8mb4_bin"), T("COLLATE=utf8mb4_bin SHARD_ROW_ID_BITS=3")));
        Assert.Equal("ALTER TABLE `db`.`t` SHARD_ROW_ID_BITS=0 PLACEMENT POLICY=DEFAULT;",
            D.AlterTableOptions(T("COLLATE=utf8mb4_bin SHARD_ROW_ID_BITS=3 PLACEMENT POLICY=`p`"), T("COLLATE=utf8mb4_bin")));
        Assert.Equal("ALTER TABLE `db`.`t` COLLATE=utf8mb4_general_ci;", D.AlterTableOptions(T("COLLATE=utf8mb4_bin"), T("COLLATE=utf8mb4_general_ci")));
        Assert.Null(D.AlterTableOptions(T("COLLATE=utf8mb4_bin"), T("COLLATE=utf8mb4_bin")));
        // MySQL's compare has no options: none are scripted there.
        Assert.Null(((ISchemaCompareDialect)new MySqlSchemaCompare()).AlterTableOptions(T("COLLATE=a"), T("COLLATE=b")));
    }

    [Fact]
    public void A_new_table_carries_its_key_kind_auto_random_and_options()
    {
        var t = new ModelTable
        {
            Schema = "db", Name = "t", Options = "COLLATE=utf8mb4_bin SHARD_ROW_ID_BITS=4",
            Columns = [new ModelColumn { Name = "id", Type = "bigint", Identity = "auto_random(4, 54)" }, new ModelColumn { Name = "n", Type = "int", Nullable = true }],
            PrimaryKey = new ModelKey { Name = "PRIMARY", Columns = ["id"], Kind = "CLUSTERED" },
        };
        var sql = D.CreateTable(t);
        Assert.Contains("`id` bigint NOT NULL AUTO_RANDOM(4, 54)", sql);
        Assert.Contains("PRIMARY KEY (`id`) CLUSTERED", sql);
        Assert.EndsWith(") COLLATE=utf8mb4_bin SHARD_ROW_ID_BITS=4;", sql);
        // Options from a saved model file are written again from their tokens, never pasted.
        Assert.EndsWith(") SHARD_ROW_ID_BITS=4;", D.CreateTable(t with { Options = "SHARD_ROW_ID_BITS=4; DROP TABLE x" }));
        Assert.EndsWith("\n);", D.CreateTable(t with { Options = "COLLATE=`x; DROP TABLE t; --`" })); // a collation must be a name
        Assert.Null(D.AlterTableOptions(T("COLLATE=utf8mb4_bin"), T("COLLATE=`x; DROP TABLE t`")));
        // A key kind or an AUTO_RANDOM that is not the reader's own shape is not written either.
        var odd = t with
        {
            Columns = [new ModelColumn { Name = "id", Type = "bigint", Identity = "auto_random(5); DROP TABLE x" }],
            PrimaryKey = t.PrimaryKey with { Kind = "CLUSTERED; DROP TABLE x" },
        };
        Assert.DoesNotContain("DROP TABLE x", D.CreateTable(odd));
        Assert.Equal("ALTER TABLE `db`.`t` ADD PRIMARY KEY (`id`) NONCLUSTERED;", D.AddKey(t, new ModelKey { Name = "PRIMARY", Columns = ["id"], Kind = "NONCLUSTERED" }, true));
        // MySQL's model has neither: its DDL is unchanged.
        var mysql = new MySqlSchemaCompare().CreateTable(t with { Options = null, PrimaryKey = t.PrimaryKey with { Kind = null }, Columns = [new ModelColumn { Name = "id", Type = "int", Identity = "auto_increment" }] });
        Assert.Contains("PRIMARY KEY (`id`)\n);", mysql);
        Assert.Contains("AUTO_INCREMENT", mysql);
    }

    [Fact]
    public void What_tidb_cannot_change_in_place_is_refused_with_the_reason()
    {
        var clustered = new ModelKey { Name = "PRIMARY", Columns = ["k"], Kind = "CLUSTERED" };
        var nonclustered = clustered with { Kind = "NONCLUSTERED" };
        Assert.Contains("cannot drop a clustered primary key", D.KeyChangeRefusal(clustered, nonclustered));
        Assert.Contains("only as NONCLUSTERED", D.KeyChangeRefusal(nonclustered, clustered));
        Assert.Contains("only as NONCLUSTERED", D.KeyChangeRefusal(null, clustered));
        Assert.Null(D.KeyChangeRefusal(nonclustered, nonclustered with { Columns = ["k", "v"] }));
        Assert.Null(D.KeyChangeRefusal(null, nonclustered));
        var plain = new ModelColumn { Name = "id", Type = "bigint" };
        Assert.Contains("AUTO_RANDOM", D.AlterColumnRefusal(plain, plain with { Identity = "auto_random(5)" }));
        Assert.Contains("AUTO_RANDOM", D.AlterColumnRefusal(plain with { Identity = "auto_random(5)" }, plain with { Identity = "auto_random(4)" }));
        Assert.Null(D.AlterColumnRefusal(plain, plain with { Type = "int" }));
    }

    /// <summary>
    /// A clustered key column that becomes computed, or stops being so, stays: it cannot be dropped (8200), and the script
    /// used to drop its indexes and checks first, outside any transaction (review 2026-12-15).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_clustered_key_column_whose_computed_expression_changes_stays_and_nothing_is_dropped(bool becomesComputed)
    {
        var plain = new ModelTable
        {
            Schema = "db", Name = "t", Columns = [new ModelColumn { Name = "x", Type = "bigint" }, new ModelColumn { Name = "id", Type = "bigint", Nullable = false }],
            PrimaryKey = new ModelKey { Name = "PRIMARY", Columns = ["id"], Kind = "CLUSTERED" },
            Indexes = [new ModelIndex { Name = "i", Columns = ["id"], Definition = "CREATE INDEX `i` ON `db`.`t` (`id`)" }],
            Checks = [new ModelCheck { Name = "ck", Expression = "(`id` > 0)", Columns = ["id"] }],
        };
        var computed = plain with { Columns = [plain.Columns[0], plain.Columns[1] with { Computed = "`x` + 1", Persisted = true, Uses = ["x"] }] };
        SchemaModel M(ModelTable t) => new() { Engine = Engine.TiDb, ServerVersion = "8.5.8", MajorVersion = 8, Database = "db", Schemas = ["db"], Tables = [t], Modules = [] };
        var cmp = SchemaComparer.Compare(M(becomesComputed ? computed : plain), M(becomesComputed ? plain : computed), D);
        var r = new MigrationScriptBuilder(cmp).Build([cmp.Items.Single(i => i.Name == "t").Key], [], includeDataLoss: true, "-- h");
        Assert.DoesNotContain("DROP ", r.Sql);
        Assert.DoesNotContain("ADD ", r.Sql);
        Assert.Contains("part of the primary key, so it cannot be dropped and added again", Assert.Single(r.Warnings));
    }

    [Theory]
    [InlineData("type")]
    [InlineData("drop")]
    [InlineData("drop both")]
    [InlineData("nullability")]
    [InlineData("rename")]
    [InlineData("through another")]
    public void A_column_a_clustered_computed_key_reads_stays_as_it_is(string change)
    {
        var x = new ModelColumn { Name = "x", Type = "bigint" };
        var id = new ModelColumn { Name = "id", Type = "bigint", Nullable = false, Computed = "`x` + 1", Persisted = true, Uses = ["x"] };
        var v = new ModelColumn { Name = "v", Type = "bigint" };
        var target = new ModelTable
        {
            Schema = "db", Name = "t", Columns = [x, id, v], PrimaryKey = new ModelKey { Name = "PRIMARY", Columns = ["id"], Kind = "CLUSTERED" },
            Indexes = [new ModelIndex { Name = "i", Columns = ["id"], Definition = "CREATE INDEX `i` ON `db`.`t` (`id`)" }],
        };
        var source = change switch
        {
            "type" => target with { Columns = [x with { Type = "int" }, id, v] },
            "nullability" => target with { Columns = [x with { Nullable = !x.Nullable }, id, v] },
            // An index and another computed column name it too: nothing of the table may run against a name it does not have.
            "rename" => target with
            {
                Columns = [x with { Name = "z" }, id with { Computed = "`z` + 1", Uses = ["z"] }, v with { Computed = "`z` + 2", Uses = ["z"] }],
                Indexes = [new ModelIndex { Name = "ix", Columns = ["z"], Definition = "CREATE INDEX `ix` ON `db`.`t` (`z`)" }],
            },
            "through another" => target with { Columns = [x with { Type = "int" }, v with { Computed = null, Uses = null, Persisted = false }, id] },
            "drop" => target with { Columns = [id with { Computed = null, Uses = null, Persisted = false }, v] },
            _ => target with { Columns = [v], PrimaryKey = null, Indexes = [] },
        };
        // x → v → id: the key reads x through another computed column, which is to become a plain one.
        if (change == "through another")
            target = target with { Columns = [x, v with { Computed = "`x` + 1", Persisted = true, Uses = ["x"] }, id with { Computed = "`v` + 1", Uses = ["v"] }] };
        if (change == "rename")
            target = target with
            {
                Columns = [x, id, v with { Computed = "`x` + 2", Uses = ["x"] }],
                Indexes = [new ModelIndex { Name = "ix", Columns = ["x"], Definition = "CREATE INDEX `ix` ON `db`.`t` (`x`)" }],
            };
        if (change == "through another") source = source with { Columns = [source.Columns[0], source.Columns[1], target.Columns[2]] };
        SchemaModel M(ModelTable t) => new() { Engine = Engine.TiDb, ServerVersion = "8.5.8", MajorVersion = 8, Database = "db", Schemas = ["db"], Tables = [t], Modules = [] };
        var cmp = SchemaComparer.Compare(M(source), M(target), D);
        var key = cmp.Items.Single(i => i.Name == "t").Key;
        var r = new MigrationScriptBuilder(cmp).Build([key], change == "rename" ? [new PossibleRename { TableKey = key, From = "x", To = "z", Type = "bigint" }] : [], includeDataLoss: true, "-- h");
        Assert.DoesNotContain("DROP COLUMN", r.Sql);
        Assert.DoesNotContain("MODIFY COLUMN", r.Sql);
        Assert.DoesNotContain("RENAME COLUMN", r.Sql);
        Assert.DoesNotContain("ADD COLUMN", r.Sql);
        if (change != "drop both") Assert.DoesNotContain("DROP ", r.Sql);
        if (change == "rename") Assert.DoesNotContain("ALTER TABLE", r.Sql);
        Assert.Contains(r.Warnings, w => w.Contains("x", StringComparison.Ordinal) && w.Contains("primary key column id is computed from it", StringComparison.Ordinal));
    }

    [Fact]
    public void Not_enforced_checks_are_read_from_show_create_table_on_tokens()
    {
        const string create = """
            CREATE TABLE `d` (
              `id` int NOT NULL,
              `n` int DEFAULT NULL,
              PRIMARY KEY (`id`) /*T![clustered_index] CLUSTERED */,
              CONSTRAINT `ck_n` CHECK ((`n` > 0)) /*!80016 NOT ENFORCED */,
              CONSTRAINT `ck_m` CHECK ((`n` < 100)),
              CONSTRAINT `ck_s` CHECK ((`n` <> 'NOT ENFORCED'))
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin
            """;
        Assert.Equal(["ck_n"], TiDbSchemaCompare.NotEnforcedChecks(create));
    }

    [Fact]
    public void Data_compare_pads_text_keys_like_utf8mb4_bin_and_the_sync_allows_auto_random_ids_for_itself()
    {
        IDataCompareDialect d = new TiDbDataCompare();
        Assert.True(d.PadsTrailingSpaces);
        Assert.False(((IDataCompareDialect)new MySqlDataCompare()).PadsTrailingSpaces);
        Assert.StartsWith("SET SESSION allow_auto_random_explicit_insert = ON;", d.SyncTransaction.Begin);
        Assert.EndsWith("SET SESSION allow_auto_random_explicit_insert = OFF;", d.SyncTransaction.Commit);
        Assert.Contains("tidb_mem_quota_query", d.SyncNote);
        Assert.Null(((IDataCompareDialect)new MySqlDataCompare()).SyncNote);
        Assert.True(d.SnapshotTooOld(TiDbProviderRulesTests.MySqlExceptionFor(1146, "Table 'db.t' doesn't exist")));
        Assert.True(d.SnapshotTooOld(TiDbProviderRulesTests.MySqlExceptionFor(1105, "cannot set read timestamp to a future time, readTS: 1")));
        Assert.False(d.SnapshotTooOld(TiDbProviderRulesTests.MySqlExceptionFor(1105, "other")));
    }
}

/// <summary>Phase D7 TiDB activity monitor rules (TiDbActivity.cs); the same against the pinned server is in Integration/TiDbMonitorTests.</summary>
public sealed class TiDbMonitorRulesTests
{
    static readonly TiDbActivity A = new();

    [Theory]
    [InlineData("172.19.0.12:10080", true)]
    [InlineData("tidb-1.cluster.local:10080", true)]
    [InlineData("[::1]:10080", true)]
    [InlineData("", false)]
    [InlineData("a b:1", false)]
    [InlineData("x';KILL 1;--", false)]
    public void A_session_instance_is_a_tidb_servers_address(string instance, bool valid) => Assert.Equal(valid, A.IsValidInstance(instance));

    [Fact]
    public void A_cancel_names_the_running_statement_by_its_64_hex_digest()
    {
        Assert.True(A.IsValidStatementStart("573e4adca7ce1a5fbbae7607ccc46ab44675c7c49056c7245e95e120e2e07feb"));
        Assert.False(A.IsValidStatementStart("573e4adc"));
        Assert.False(A.IsValidStatementStart(new string('g', 64)));
        Assert.Equal((Lock: "Lock", Other: "Other"), (A.WaitCategory(TiDbActivity.LockWait), A.WaitCategory("anything")));
    }

    [Fact]
    public void Panes_tidb_lacks_are_degraded_with_the_reason_and_kills_of_others_need_super()
    {
        var full = TiDbActivity.Capabilities(new TiDbActivity.Probe("8.5.8", Process: true, KillOthers: true, Login: "root@%", StatementSummary: true));
        Assert.Equal("TiDB 8.5.8", full.ServerVersion);
        Assert.True(full.CanTerminate && full.CanCancelRequest && full.AllSessionsVisible);
        Assert.Null(full.TerminateReason);
        Assert.True(full.Panes.Single(p => p.Pane == MonitorPane.Deadlocks).Available); // CLUSTER_DEADLOCKS (D7 follow-up)
        foreach (var pane in new[] { MonitorPane.Waits, MonitorPane.Io })
            Assert.False(string.IsNullOrEmpty(full.Panes.Single(p => p.Pane == pane && !p.Available).Reason));
        Assert.True(full.Panes.Single(p => p.Pane == MonitorPane.TopQueries).Available);
        var limited = TiDbActivity.Capabilities(new TiDbActivity.Probe("8.5.8", Process: false, KillOthers: false, Login: "app@%", StatementSummary: false));
        Assert.Contains("PROCESS", limited.SessionsReason);
        Assert.Contains("SUPER or CONNECTION_ADMIN", limited.TerminateReason);
        Assert.Contains("tidb_enable_stmt_summary", limited.Panes.Single(p => p.Pane == MonitorPane.TopQueries && !p.Available).Reason);
        // Lock waits and the deadlock history need PROCESS: without it the panes say so instead of failing every poll.
        Assert.Contains("PROCESS", limited.Panes.Single(p => p.Pane == MonitorPane.Locks && !p.Available).Reason);
        Assert.Contains("PROCESS", limited.Panes.Single(p => p.Pane == MonitorPane.Deadlocks && !p.Available).Reason);
    }

    [Fact]
    public void The_kill_is_prepared_on_the_server_from_the_row_that_still_matches()
    {
        var cancel = TiDbActivitySession.GuardedKill("QUERY", statement: true);
        Assert.Contains("KILL TIDB QUERY", cancel);
        Assert.Contains("p.ID = @id AND p.INSTANCE = @inst AND p.COMMAND <> 'Sleep' AND p.DIGEST = @dg", cancel);
        Assert.Contains("IFNULL(@q_kill, 'DO 0')", cancel);
        Assert.DoesNotContain("@dg", TiDbActivitySession.GuardedKill("CONNECTION", statement: false));
    }

    [Theory]
    [InlineData("""{"db_id":2,"db_name":"q_d7_tidb","table_id":98,"table_name":"mon_it","handle_type":"int","handle_value":"1"}""", "q_d7_tidb", "mon_it")]
    [InlineData("""{"db_name":"d","table_name":"t","index_name":"ix","index_values":["1"]}""", "d", "t.ix")]
    [InlineData("7480000000000000625F728000000000000001", null, null)]
    [InlineData("{not json", null, null)]
    [InlineData(null, null, null)]
    public void A_lock_key_is_named_by_the_table_tidb_decoded_it_to(string? keyInfo, string? db, string? obj) =>
        Assert.Equal((db, obj), TiDbActivitySession.KeyObject(keyInfo));

    [Fact]
    public async Task A_session_read_asleep_is_not_blocked_by_lock_waits_read_after_it()
    {
        // Regression (CI 2026-12-14, the SQL Server twin of this race failed B1): the wait pairs are read after the sessions.
        static object?[] Row(long id, string command, string? info, string? trx) =>
            ["10.0.0.1:10080", id, "app", "h", "db", command, null, 1L, info, (long?)info?.Length, null, null, trx, null, null, null, 2L];
        var cols = Enumerable.Range(0, 17).Select(i => ($"c{i}", i is 1 or 7 or 9 or 11 or 13 or 14 or 15 or 16 ? typeof(long) : typeof(string))).ToArray();
        var probe = new TiDbActivity.Probe("8.5.8", Process: true, KillOthers: true, Login: "root@%", StatementSummary: true);
        await using var conn = new Querithm.Tests.Fakes.FakeDbConnection((_, _) => Task.FromResult(new Querithm.Tests.Fakes.FakeResult([
            Querithm.Tests.Fakes.FakeResult.Table(cols, Row(7, "Sleep", null, null), Row(8, "Query", "UPDATE t SET v = 1", "LockWaiting"), Row(9, "Sleep", null, "Idle"),
                Row(10, "Sleep", null, "LockWaiting")),
            Querithm.Tests.Fakes.FakeResult.Table(PairColumns, Pair(7, 9), Pair(8, 9), Pair(10, 9))])));
        await conn.OpenAsync();
        var s = new TiDbActivitySession(probe, TiDbActivity.Capabilities(probe), new SessionKey { Id = 1, Instance = "10.0.0.1:10080" });
        var rows = (await s.TickAsync(conn, new TickRequest(true, false, false, false, 100), CancellationToken.None)).Sessions!.Value!;
        Assert.Empty(rows.Single(r => r.Key.Id == 7).BlockedBy);
        Assert.Equal([9L], rows.Single(r => r.Key.Id == 8).BlockedBy); // a running statement keeps its blocker
        Assert.Equal([9L], rows.Single(r => r.Key.Id == 10).BlockedBy); // its transaction already shows the lock wait
    }

    /// <summary>The wait pairs as WaitPairs reads them: waiter, blocker, since, waiter's server.</summary>
    static readonly (string, Type)[] PairColumns = [("w", typeof(long)), ("b", typeof(long)), ("since", typeof(DateTime)), ("wi", typeof(string))];

    static object?[] Pair(long waiter, long blocker, string waiterInstance = "10.0.0.1:10080") => [waiter, blocker, DateTime.UtcNow, waiterInstance];

    [Fact]
    public async Task A_lock_wait_marks_only_the_waiter_on_its_own_server_when_two_servers_share_an_id()
    {
        // Without global kill two TiDB servers can hand out the same connection id: a waiter with id 8 on one server must not
        // mark the running session with id 8 on the other as blocked (OPEN-ITEMS 2026-12-14).
        static object?[] Row(string instance, long id) =>
            [instance, id, "app", "h", "db", "Query", null, 1L, "UPDATE t SET v = 1", 18L, null, null, "LockWaiting", null, null, null, 3L];
        var cols = Enumerable.Range(0, 17).Select(i => ($"c{i}", i is 1 or 7 or 9 or 11 or 13 or 14 or 15 or 16 ? typeof(long) : typeof(string))).ToArray();
        var probe = new TiDbActivity.Probe("8.5.8", Process: true, KillOthers: true, Login: "root@%", StatementSummary: true);
        string sql = "";
        await using var conn = new Querithm.Tests.Fakes.FakeDbConnection((cmd, _) =>
        {
            sql = cmd.CommandText;
            return Task.FromResult(new Querithm.Tests.Fakes.FakeResult([
                Querithm.Tests.Fakes.FakeResult.Table(cols, Row("10.0.0.1:10080", 8), Row("10.0.0.2:10080", 8), Row("10.0.0.2:10080", 9)),
                Querithm.Tests.Fakes.FakeResult.Table(PairColumns, Pair(8, 9, "10.0.0.2:10080"))]));
        });
        await conn.OpenAsync();
        var s = new TiDbActivitySession(probe, TiDbActivity.Capabilities(probe), new SessionKey { Id = 1, Instance = "10.0.0.1:10080" });
        var rows = (await s.TickAsync(conn, new TickRequest(true, false, false, false, 100), CancellationToken.None)).Sessions!.Value!;
        Assert.Empty(rows.Single(r => r.Key is { Id: 8, Instance: "10.0.0.1:10080" }).BlockedBy);
        Assert.Equal([9L], rows.Single(r => r.Key is { Id: 8, Instance: "10.0.0.2:10080" }).BlockedBy);
        Assert.Contains("wx.INSTANCE AS waiter_instance", sql);
    }

    [Fact]
    public async Task The_banners_lock_wait_read_is_bounded_on_the_server_not_by_the_drivers_timeout()
    {
        // The driver's timeout cancel breaks a TiDB connection: the read carries MAX_EXECUTION_TIME instead (review 2026-12-09).
        string? text = null;
        int? timeout = null;
        var conn = new Querithm.Tests.Fakes.FakeDbConnection((cmd, _) =>
        {
            (text, timeout) = (cmd.CommandText, cmd.CommandTimeout);
            return Task.FromResult(new Querithm.Tests.Fakes.FakeResult([
                Querithm.Tests.Fakes.FakeResult.Table([("blocker", typeof(long)), ("n", typeof(int)), ("ms", typeof(long))], [7L, 2, 1500L])]));
        });
        var (rows, unavailable) = await A.BlockedByAsync(conn, [7], CancellationToken.None);
        Assert.Null(unavailable);
        Assert.Equal(new BlockedBySummary(7, 2, 1500), Assert.Single(rows!));
        Assert.Equal(0, timeout);
        Assert.Contains($"/*+ MAX_EXECUTION_TIME({TiDbActivity.BannerReadLimitMs}) */", text);
        Assert.DoesNotContain("USER_PRIVILEGES", text); // PROCESS through a role is not listed there: the read itself decides
        Assert.Contains("COUNT(DISTINCT x.waiter_instance, x.waiter)", text); // a waiter is (server, id)
        // The server stops it before Core's own bound for the check fires (that cancel would close the connection).
        Assert.True(TiDbActivity.BannerReadLimitMs < Querithm.Core.Monitoring.BlockingBannerService.CheckTimeoutMs);
    }

    [Theory]
    [InlineData(1227)]
    [InlineData(1142)]
    public async Task A_banner_read_refused_for_want_of_PROCESS_names_the_privilege(int number)
    {
        var conn = new Querithm.Tests.Fakes.FakeDbConnection((_, _) => throw TiDbProviderRulesTests.MySqlExceptionFor(number, "Access denied; you need (at least one of) the PROCESS privilege(s) for this operation"));
        var (rows, unavailable) = await A.BlockedByAsync(conn, [7], CancellationToken.None);
        Assert.Null(rows);
        Assert.Equal("Seeing other accounts' sessions requires the PROCESS privilege.", unavailable);
    }

    /// <summary>
    /// PROCESS granted through a (default) role is not in USER_PRIVILEGES: the probe reads DATA_LOCK_WAITS to find it, so the
    /// lock and deadlock panes are on (OPEN-ITEMS 2026-12-09); without it TiDB refuses the read (1227 / 1142).
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(1227, false)]
    [InlineData(1142, false)]
    [InlineData(3024, true)] // the server's time limit: the privilege check had passed
    [InlineData(1105, true, "context canceled")] // the same limit, as TiDB's memory tables say it
    [InlineData(1105, false, "other")] // any other refusal costs the lock panes, not the monitor
    public async Task PROCESS_through_a_role_is_found_by_reading_the_lock_waits(int? error, bool process, string message = "denied")
    {
        var asked = new List<string>();
        await using var conn = new Querithm.Tests.Fakes.FakeDbConnection((cmd, _) =>
        {
            asked.Add(cmd.CommandText);
            if (cmd.CommandText.Contains("USER_PRIVILEGES", StringComparison.Ordinal))
                return Task.FromResult(new Querithm.Tests.Fakes.FakeResult([Querithm.Tests.Fakes.FakeResult.Table(
                    [("v", typeof(string)), ("u", typeof(string)), ("p", typeof(long)), ("k", typeof(long)), ("s", typeof(string))],
                    ["8.0.11-TiDB-v8.5.8", "app@%", 0L, 0L, "1"])]));
            if (cmd.CommandText == TiDbActivity.ReadsLockWaitsSql)
                return error is { } n ? throw TiDbProviderRulesTests.MySqlExceptionFor(n, message) : Task.FromResult(Querithm.Tests.Fakes.FakeResult.Value(null));
            return Task.FromResult(new Querithm.Tests.Fakes.FakeResult([Querithm.Tests.Fakes.FakeResult.Table([("id", typeof(long)), ("inst", typeof(string))], [5L, "10.0.0.1:10080"])]));
        });
        await conn.OpenAsync();
        var s = await A.ProbeAsync(conn, CancellationToken.None);
        Assert.Equal(process, s.Capabilities.AllSessionsVisible);
        Assert.Equal(process, s.Capabilities.Panes.Single(p => p.Pane == MonitorPane.Locks).Available);
        Assert.Equal(process, s.Capabilities.Panes.Single(p => p.Pane == MonitorPane.Deadlocks).Available);
        Assert.Contains(TiDbActivity.ReadsLockWaitsSql, asked);
        Assert.Contains("LIMIT 1", TiDbActivity.ReadsLockWaitsSql); // LIMIT 0 is planned without reading the table: no privilege check
    }

    [Fact]
    public async Task A_direct_PROCESS_grant_needs_no_extra_read()
    {
        var asked = new List<string>();
        await using var conn = new Querithm.Tests.Fakes.FakeDbConnection((cmd, _) =>
        {
            asked.Add(cmd.CommandText);
            if (cmd.CommandText.Contains("USER_PRIVILEGES", StringComparison.Ordinal))
                return Task.FromResult(new Querithm.Tests.Fakes.FakeResult([Querithm.Tests.Fakes.FakeResult.Table(
                    [("v", typeof(string)), ("u", typeof(string)), ("p", typeof(long)), ("k", typeof(long)), ("s", typeof(string))],
                    ["8.0.11-TiDB-v8.5.8", "app@%", 1L, 0L, "1"])]));
            return Task.FromResult(new Querithm.Tests.Fakes.FakeResult([Querithm.Tests.Fakes.FakeResult.Table([("id", typeof(long)), ("inst", typeof(string))], [5L, "10.0.0.1:10080"])]));
        });
        await conn.OpenAsync();
        Assert.True((await A.ProbeAsync(conn, CancellationToken.None)).Capabilities.AllSessionsVisible);
        Assert.DoesNotContain(TiDbActivity.ReadsLockWaitsSql, asked);
    }

    [Fact]
    public async Task A_banner_read_the_server_stopped_is_an_ordinary_failure_the_banner_retries_silently()
    {
        // Thrown, not "unavailable": the service retries next cycle and keeps a banner it shows (no flicker).
        var conn = new Querithm.Tests.Fakes.FakeDbConnection((_, _) => throw TiDbProviderRulesTests.MySqlExceptionFor(3024, "maximum statement execution time exceeded"));
        await Assert.ThrowsAsync<MySqlException>(() => A.BlockedByAsync(conn, [7], CancellationToken.None));
    }

    [Fact]
    public void A_deadlock_is_one_event_with_each_transactions_statement_and_the_key_it_waited_for()
    {
        const string info1 = """{"db_name":"q_d7_tidb","table_name":"dl_it","handle_type":"int","handle_value":"2","db_id":1720,"table_id":4584}""";
        const string info2 = """{"db_name":"q_d7_tidb","table_name":"dl_it","handle_type":"int","handle_value":"1","db_id":1720,"table_id":4584}""";
        var e = TiDbActivitySession.Event("172.19.0.12:10080", 5,
        [
            ("172.19.0.12:10080", 5, 1_765_000_000_000, "101", "202", "update `dl_it` set `v` = ? where `id` = ?", info1, "7480"),
            ("172.19.0.12:10080", 5, 1_765_000_000_000, "202", "101", "update `dl_it` set `v` = ? where `id` = ?", info2, "7481"),
        ]);
        Assert.True(Querithm.Core.Monitoring.TextStore.IsValidId(e.Id)); // the id Core's deadlock export accepts
        Assert.Equal((1_765_000_000_000L, "q_d7_tidb", "CLUSTER_DEADLOCKS"), (e.At, e.Database, e.Source));
        Assert.Equal(["101", "202"], e.Processes.Select(p => p.Id).Order());
        Assert.Equal("q_d7_tidb.dl_it row 2", e.Processes.Single(p => p.Id == "101").WaitResource);
        Assert.Equal(2, e.Resources.Length);
        var r = e.Resources[0];
        Assert.Equal(("keylock", "dl_it"), (r.Kind, r.Object));
        Assert.Equal([("202", "owner"), ("101", "waiter")], r.Owners.Select(o => (o.ProcessId, o.Role)));
        Assert.Empty(e.Victims); // TiDB does not record which one it rolled back
        // The same deadlock read again gets the same id (the monitor sends each one once).
        Assert.Equal(e.Id, TiDbActivitySession.Event("172.19.0.12:10080", 5, [("172.19.0.12:10080", 5, 1_765_000_000_000, "101", "202", null, null, "k")]).Id);
    }

    [Fact]
    public void Core_takes_tidbs_session_ids_past_two_to_the_31()
    {
        var rules = Querithm.Core.Monitoring.MonitorRules.For(Engine.TiDb);
        Assert.True(rules.MaxSessionId > int.MaxValue);
        Assert.Equal(9_007_199_254_740_991L, rules.MaxSessionId); // what a JavaScript number holds exactly
        Assert.True(rules.CancelNeedsStatementStart);
        Assert.Equal("lock:", rules.LockWaitPrefix);
    }
}
