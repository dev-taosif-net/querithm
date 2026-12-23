using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Tests;

/// <summary>Phase D8: how a CQL script is cut into requests and what the guard is told about each (plan §6, owner decision O3).</summary>
public class CqlClassifierTests
{
    static readonly CassandraLanguageService Service = new();

    static Classification Classify(string cql) => Service.Classify(cql);
    static string[] Requests(string cql) => Classify(cql).Batches.Select(b => cql.Substring(b.StartOffset, b.Length)).ToArray();
    static string[] Rules(string cql) => Classify(cql).Destructive.Select(d => d.Rule).ToArray();

    // ------------------------------------------------------------------------------------------------ splitting

    public static TheoryData<string, string[]> Splits => new()
    {
        { "", [] },
        { " ;; \n;", [] },
        { "-- only a comment\n/* and one more */", [] },
        { "\uFEFF", [] },
        { "\uFEFFSELECT 1", ["SELECT 1"] },
        { "SELECT 1", ["SELECT 1"] },
        { "SELECT 1;", ["SELECT 1"] },
        { "SELECT 1;;SELECT 2 ; ", ["SELECT 1", "SELECT 2"] },
        { "-- a\nSELECT 1 -- b;\n; // c;\nSELECT 2", ["SELECT 1", "SELECT 2"] },
        { "SELECT ';' FROM t; SELECT \";\" FROM t", ["SELECT ';' FROM t", "SELECT \";\" FROM t"] },
        { "SELECT /* ; */ 1; SELECT $$;$$ FROM t", ["SELECT /* ; */ 1", "SELECT $$;$$ FROM t"] },
        {
            "CREATE FUNCTION f (x int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ int y = x; return y; $$; SELECT 1",
            ["CREATE FUNCTION f (x int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ int y = x; return y; $$", "SELECT 1"]
        },
        {
            "BEGIN BATCH INSERT INTO t (id) VALUES (1); UPDATE t SET v = 'a' WHERE id = 1; APPLY BATCH; SELECT 1",
            ["BEGIN BATCH INSERT INTO t (id) VALUES (1); UPDATE t SET v = 'a' WHERE id = 1; APPLY BATCH", "SELECT 1"]
        },
        { "begin unlogged batch insert into t (id) values (1) apply batch select 1", ["begin unlogged batch insert into t (id) values (1) apply batch", "select 1"] },
        { "BEGIN COUNTER BATCH UPDATE c SET n = n + 1 WHERE id = 1; APPLY BATCH", ["BEGIN COUNTER BATCH UPDATE c SET n = n + 1 WHERE id = 1; APPLY BATCH"] },
        { "BEGIN/**/BATCH USING TIMESTAMP 1 INSERT INTO t (id) VALUES (1); APPLY -- x\n BATCH", ["BEGIN/**/BATCH USING TIMESTAMP 1 INSERT INTO t (id) VALUES (1); APPLY -- x\n BATCH"] },
        { "BEGIN BATCH UPDATE t SET v = 'APPLY BATCH' WHERE id = 1; APPLY BATCH;", ["BEGIN BATCH UPDATE t SET v = 'APPLY BATCH' WHERE id = 1; APPLY BATCH"] },
        // A batch behind a statement without its ';': the batch's statements must not go out one by one.
        { "SELECT 1 BEGIN BATCH DELETE FROM t WHERE id = 1; APPLY BATCH", ["SELECT 1 BEGIN BATCH DELETE FROM t WHERE id = 1; APPLY BATCH"] },
        // An open comment goes along: without it the server would run a DELETE wider than what the user reads.
        { "DELETE FROM t WHERE id = 1 /* AND ck = 2", ["DELETE FROM t WHERE id = 1 /* AND ck = 2"] },
        { "SELECT 1; /* open", ["SELECT 1"] },
    };

    [Theory]
    [MemberData(nameof(Splits))]
    public void A_script_is_cut_into_its_requests(string cql, string[] requests) => Assert.Equal(requests, Requests(cql));

    [Fact]
    public void Each_request_says_where_it_stands()
    {
        const string cql = "-- first\nSELECT 1;\n\nBEGIN BATCH\n  DELETE FROM t WHERE id = 1;\nAPPLY BATCH;\n  CREATE FUNCTION f () CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$\nreturn 1;\n$$";
        var b = Classify(cql).Batches;
        Assert.Equal([(0, 2, 2), (1, 4, 6), (2, 7, 9)], b.Select(x => (x.Index, x.StartLine, x.EndLine)));
        // The offset is what the server's "line 1:7" is counted from.
        Assert.Equal(["SELECT 1", "BEGIN BATCH", "CREATE FUNCTION"], b.Select(x => cql.Substring(x.StartOffset, Math.Min(x.Length, 15)).Split('\n')[0].TrimEnd()));
        Assert.All(b, x => Assert.Equal(x.StartLine, 1 + cql.AsSpan(0, x.StartOffset).Count('\n')));
    }

    [Fact]
    public void Folding_covers_the_statements_of_more_than_one_line() =>
        Assert.Equal([(3, 5), (6, 8)], Service.Folding(new FoldingParams { DocId = "d", Text = "SELECT 1;\n\nBEGIN BATCH\nINSERT INTO t (id) VALUES (1);\nAPPLY BATCH;\nCREATE FUNCTION f () AS $$\nx\n$$;" }).Select(f => (f.StartLine, f.EndLine)));

    // ------------------------------------------------------------------------------------------------ refusals

    public static TheoryData<string, string> Refused => new()
    {
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1);", "This BEGIN BATCH has no APPLY BATCH, so nothing was sent." },
        { "SELECT 1; BEGIN UNLOGGED BATCH DELETE FROM t WHERE id = 1; APPLY", "This BEGIN BATCH has no APPLY BATCH, so nothing was sent." },
        { "BEGIN TRANSACTION SELECT * FROM t; COMMIT TRANSACTION", "Cassandra 6 transactions (BEGIN TRANSACTION) are not supported in Querithm yet. Use BEGIN BATCH, or IF conditions on a single statement." },
        { "begin /**/ transaction", "Cassandra 6 transactions (BEGIN TRANSACTION) are not supported in Querithm yet. Use BEGIN BATCH, or IF conditions on a single statement." },
        { "BEGIN", "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together." },
        { "COMMIT", "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together." },
        { "SELECT 1; rollback;", "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together." },
        { "START TRANSACTION", "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together." },
        { "COPY t TO 'f.csv'", "COPY is a cqlsh command, not CQL. Run it in cqlsh, or export the results from the grid." },
        { "SOURCE 'f.cql'", "SOURCE is a cqlsh command. Open the file in a tab instead." },
        { "CAPTURE 'f.txt'", "CAPTURE is a cqlsh command. Export the results from the grid instead." },
        { "LOGIN app 'x'", "LOGIN is a cqlsh command. Use another connection profile to sign in as a different role." },
        { "CONSISTENCY QUORUM", "CONSISTENCY is a cqlsh command. Choose the consistency level in the connection's settings instead." },
        { "SERIAL CONSISTENCY LOCAL_SERIAL", "SERIAL CONSISTENCY is a cqlsh command. Querithm has no setting for it yet: IF conditions run with the server's default, SERIAL." },
        { "tracing on;", "TRACING is a cqlsh command. Turn on Tracing in Messages instead." },
        { "PAGING OFF", "PAGING is a cqlsh command. Querithm reads a result page by page by itself; the row limit in the toolbar sets how many rows it reads." },
        { "EXPAND ON", "EXPAND is a cqlsh command, not CQL, so nothing was sent." },
        { "SHOW VERSION", "SHOW is a cqlsh command, not CQL, so nothing was sent." },
        { "HELP", "HELP is a cqlsh command, not CQL, so nothing was sent." },
        { "exit", "EXIT is a cqlsh command, not CQL, so nothing was sent." },
        { "CLEAR", "CLEAR is a cqlsh command, not CQL, so nothing was sent." },
        // A character in front does not hide the command.
        { "\u00A0COPY t FROM 'f.csv'", "COPY is a cqlsh command, not CQL. Run it in cqlsh, or export the results from the grid." },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void What_is_not_cql_is_refused_with_its_own_words(string cql, string message) => Assert.Equal(message, Classify(cql).Refusal);

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("DESCRIBE TABLE t")]
    [InlineData("DESC KEYSPACES")]
    [InlineData("USE shop")]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (1); APPLY BATCH")]
    [InlineData("SELECT copy, source, login FROM t")]
    [InlineData("LIST ROLES")]
    [InlineData("-- COPY t TO 'x'")]
    public void Cql_is_not_refused(string cql) => Assert.Null(Classify(cql).Refusal);

    // ------------------------------------------------------------------------------------------------ the guard

    public static TheoryData<string, string[]> Guard => new()
    {
        { "DROP TABLE t", ["drop"] },
        { "DROP KEYSPACE IF EXISTS shop", ["drop"] },
        { "drop materialized view v", ["drop"] },
        { "DROP ROLE r", ["drop"] },
        { "DROP USER IF EXISTS u", ["drop"] },
        { "DROP", ["drop"] },
        { "TRUNCATE t", ["truncate"] },
        { "TRUNCATE TABLE shop.t", ["truncate"] },
        { "ALTER TABLE t DROP v", ["alter"] },
        { "ALTER KEYSPACE shop WITH replication = {'class': 'SimpleStrategy'}", ["alter"] },
        { "ALTER ROLE r WITH SUPERUSER = true", ["alter"] },
        { "CREATE OR REPLACE FUNCTION f (x int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ return x; $$", ["alter"] },
        { "CREATE OR REPLACE AGGREGATE a (int) SFUNC s STYPE int", ["alter"] },
        // O3: a range in the text, and only that.
        { "DELETE FROM t WHERE id IN (1, 2)", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND ck < 5", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND ck > 5", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND ck <= 5", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND ck>=5", ["deleteRange"] },
        { "DELETE FROM t WHERE token(id) = 5", ["deleteRange"] },
        { "DELETE FROM t WHERE token(id) > token(1) AND token(id) < 9", ["deleteRange"] },
        { "DELETE v FROM t USING TIMESTAMP 5 WHERE id = 1 AND (c1, c2) > (1, 2)", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND (c1, c2) IN ((1, 2))", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND ck BETWEEN 1 AND 5", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1 AND ck != 5", ["deleteRange"] },
        { "DELETE FROM t WHERE id = 1", [] },
        { "DELETE FROM t WHERE id = 1 AND ck = 5", [] },
        { "DELETE v FROM shop.t WHERE \"in\" = 1", [] },
        { "DELETE FROM t WHERE id = ?", [] },
        { "DELETE FROM t WHERE id = '<' AND ck = 'IN'", [] },
        { "DELETE FROM t WHERE id = (list<int>)[1]", [] },
        // What follows IF decides whether it runs, not what it removes.
        { "DELETE FROM t WHERE id = 1 IF v > 5 AND w IN (1, 2)", [] },
        { "DELETE FROM t WHERE id = 1 IF EXISTS", [] },
        // Writes, not findings: Production asks about the first one of a session.
        { "INSERT INTO t (id) VALUES (1)", [] },
        { "UPDATE t SET v = 'a' WHERE id IN (1, 2)", [] },
        { "CREATE TABLE t (id int PRIMARY KEY)", [] },
        { "GRANT SELECT ON KEYSPACE shop TO r", [] },
        { "REVOKE ALL ON ALL KEYSPACES FROM r", [] },
        { "CREATE ROLE r WITH LOGIN = true", [] },
        { "CREATE USER u WITH PASSWORD 'x'", [] },
        { "SELECT * FROM t WHERE id IN (1, 2)", [] },
        { "DESCRIBE TABLE t", [] },
        // The server refuses these two; the text still asked for every row.
        { "DELETE FROM t", ["deleteWithoutWhere"] },
        { "UPDATE t SET v = 'a'", ["updateWithoutWhere"] },
        // Each statement of a batch is its own.
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1); DELETE FROM t WHERE id IN (1, 2); DELETE FROM t WHERE id = 1; APPLY BATCH", ["deleteRange"] },
        { "BEGIN BATCH INSERT INTO t (id) VALUES (1) DELETE FROM t WHERE id = 1 AND ck > 2 APPLY BATCH", ["deleteRange"] },
        { "BEGIN UNLOGGED BATCH DROP TABLE t; TRUNCATE u; APPLY BATCH; ALTER TABLE t ADD v int", ["drop", "truncate", "alter"] },
    };

    [Theory]
    [MemberData(nameof(Guard))]
    public void What_a_statement_removes_is_a_finding(string cql, string[] rules)
    {
        Assert.Equal(rules, Rules(cql));
        Assert.Empty(Classify(cql).ParseErrors);
    }

    [Fact]
    public void Truncate_says_what_goes_and_that_it_does_not_come_back()
    {
        var d = Assert.Single(Classify("SELECT 1;\n  TRUNCATE TABLE shop . \"Orders\"").Destructive);
        Assert.Equal("Removes every row of shop.\"Orders\" on all replicas. There is no transaction to roll back.", d.Description);
        Assert.Equal(("TRUNCATE TABLE shop . \"Orders\"", 2), (d.Statement, d.Line));
    }

    [Theory]
    [InlineData("DROP", "DROP permanently removes the object.")]
    [InlineData("DROP TABLE t", "DROP TABLE permanently removes the object.")]
    [InlineData("DROP SCHEMA s", "DROP KEYSPACE permanently removes the keyspace with every table and row in it.")]
    [InlineData("ALTER", "ALTER changes an existing object.")]
    [InlineData("ALTER MATERIALIZED VIEW v WITH comment = 'x'", "ALTER MATERIALIZED VIEW changes an existing object.")]
    [InlineData("DELETE FROM t WHERE id IN (1)", "This DELETE shows a range (such as IN, <, > or token()), so it can remove many rows at once. There is no transaction to roll back.")]
    public void The_dialogs_words(string cql, string description) => Assert.Equal(description, Assert.Single(Classify(cql).Destructive).Description);

    [Theory]
    [InlineData("SELEC 1", 1)]
    [InlineData("EXPLAIN SELECT 1", 1)]
    [InlineData("SELECT 1;\nMERGE INTO t", 2)]
    [InlineData("'x'", 1)]
    [InlineData("( SELECT 1 )", 1)]
    [InlineData("SELECT 1;\n\n  [x]", 3)]
    public void An_unknown_first_word_was_not_checked(string cql, int line)
    {
        var e = Assert.Single(Classify(cql).ParseErrors);
        Assert.Equal((line, "This does not start with a CQL statement Querithm knows."), (e.Line, e.Message));
    }

    [Fact]
    public void Many_mistakes_are_reported_in_their_order_and_bounded()
    {
        Assert.Equal(CqlTokenizer.MaxErrors, Classify(string.Concat(Enumerable.Repeat("x;", 500))).ParseErrors.Length);
        Assert.Equal([1, 2, 3], Classify("x;\n#;\ny").ParseErrors.Select(e => e.Line));
    }

    [Theory]
    [InlineData("USE shop", "shop")]
    [InlineData("USE Shop; SELECT 1", "shop")]
    [InlineData("USE a; USE \"Shop\";", "Shop")]
    [InlineData("SELECT 1", null)]
    [InlineData("USE", null)]
    public void The_keyspace_the_script_leaves_the_tab_in(string cql, string? keyspace) => Assert.Equal(keyspace, Classify(cql).UseDatabase);

    [Theory]
    [InlineData("CREATE TABLE t (id int PRIMARY KEY)", true)]
    [InlineData("DROP TABLE t", true)]
    [InlineData("ALTER TABLE t ADD v int", true)]
    [InlineData("GRANT SELECT ON t TO r", true)]
    [InlineData("INSERT INTO t (id) VALUES (1)", false)]
    [InlineData("TRUNCATE t", false)]
    [InlineData("SELECT 1", false)]
    public void What_changes_the_schema(string cql, bool ddl) => Assert.Equal(ddl, Classify(cql).HasDdl);

    [Fact]
    public void A_batch_opens_no_transaction()
    {
        var c = Classify("BEGIN BATCH INSERT INTO t (id) VALUES (1); APPLY BATCH");
        Assert.False(c.BeginsTransaction || c.EndsTransaction);
    }

    [Theory]
    [InlineData("SELECT * FROM t", true)]
    [InlineData("-- c\nselect v from t;", true)]
    [InlineData("SELECT 1; SELECT 2", false)]
    [InlineData("INSERT INTO t (id) VALUES (1)", false)]
    [InlineData("SELECT 'open", false)]
    [InlineData("BEGIN BATCH SELECT 1; APPLY BATCH", false)]
    [InlineData("", false)]
    public void A_plain_query_is_one_select(string cql, bool plain) => Assert.Equal(plain, Service.IsPlainQuery(cql, null));

    /// <summary>§7: what may stand when the answer never came. Nothing opens or ends a transaction, so what is written lasts.</summary>
    [Theory]
    [InlineData("INSERT INTO t (id) VALUES (1)", WriteEffect.Write)]
    [InlineData("INSERT INTO t (id) VALUES (1) IF NOT EXISTS", WriteEffect.Write)]
    [InlineData("update t SET v = 'a' WHERE id = 1", WriteEffect.Write)]
    [InlineData("DELETE FROM t WHERE id = 1", WriteEffect.Write)]
    [InlineData("TRUNCATE t", WriteEffect.Write)]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (1); DELETE FROM t WHERE id = 2; APPLY BATCH", WriteEffect.Write)]
    [InlineData("BEGIN UNLOGGED BATCH UPDATE t SET v = 'a' WHERE id = 1 APPLY BATCH;", WriteEffect.Write)]
    [InlineData("BEGIN COUNTER BATCH UPDATE c SET n = n + 1 WHERE id = 1; APPLY BATCH", WriteEffect.Write)]
    [InlineData("CREATE TABLE t (id int PRIMARY KEY)", WriteEffect.Write)]
    [InlineData("CREATE OR REPLACE FUNCTION f () CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ return 1; $$", WriteEffect.Write)]
    [InlineData("ALTER KEYSPACE shop WITH durable_writes = true", WriteEffect.Write)]
    [InlineData("DROP MATERIALIZED VIEW v", WriteEffect.Write)]
    [InlineData("GRANT SELECT ON t TO r", WriteEffect.Write)]
    [InlineData("REVOKE ALL ON ALL KEYSPACES FROM r", WriteEffect.Write)]
    [InlineData("CREATE ROLE r WITH LOGIN = true", WriteEffect.Write)]
    [InlineData("ALTER USER u WITH PASSWORD 'x'", WriteEffect.Write)]
    [InlineData("DROP ROLE r", WriteEffect.Write)]
    [InlineData("ADD IDENTITY 'x' TO ROLE 'r'", WriteEffect.Write)]
    [InlineData("-- c\nSELECT * FROM t", WriteEffect.None)]
    [InlineData("SELECT 'INSERT INTO t' FROM t", WriteEffect.None)]
    [InlineData("USE shop", WriteEffect.None)]
    [InlineData("DESCRIBE TABLE t", WriteEffect.None)]
    [InlineData("desc keyspaces", WriteEffect.None)]
    [InlineData("LIST ROLES", WriteEffect.None)]
    [InlineData("-- INSERT INTO t (id) VALUES (1)", WriteEffect.None)]
    [InlineData("", WriteEffect.None)]
    [InlineData("MERGE INTO t", WriteEffect.Possible)]
    [InlineData("\"INSERT\" INTO t", WriteEffect.Possible)]
    [InlineData("SELECT # FROM t", WriteEffect.Possible)]
    [InlineData("SELECT 'open", WriteEffect.Possible)]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (1)", WriteEffect.Possible)]
    [InlineData("INSERT INTO t (id) VALUES ('open", WriteEffect.Possible)]
    [InlineData("SELECT 1; INSERT INTO t (id) VALUES (1); SELECT 2", WriteEffect.Write)]
    public void What_a_request_without_an_answer_may_have_done(string cql, WriteEffect expected)
    {
        var effect = new BatchEffect(inTransaction: false);
        Service.ReadEffect(cql, effect);
        Assert.Equal(expected, effect.Lasting);
        Assert.True(effect.Certain);
        Assert.False(effect.HeldWork || effect.HoldsEarlierWork || effect.CommitsEarlierWork || effect.AlsoCommitsEarlierWork);
        // In a transaction (which no Cassandra session has) a COMMIT or ROLLBACK reported by mistake would show.
        var held = new BatchEffect(inTransaction: true);
        Service.ReadEffect(cql, held);
        Assert.True(held is { HoldsEarlierWork: true, Certain: true, CommitsEarlierWork: false, AlsoCommitsEarlierWork: false, Lasting: WriteEffect.None });
    }

    [Fact]
    public void The_text_is_given_back_unformatted_and_without_diagnostics()
    {
        Assert.Equal("select  1", Service.Format(new FormatParams { Text = "select  1" }).Text);
        Assert.Empty(Service.Diagnostics(new DiagnosticsParams { DocId = "d", Text = "selec" }));
    }

    // ------------------------------------------------------------------------------------------------ the flat reader

    static CqlStatement Read(string cql) => CqlStatement.Read(CqlTokenizer.Tokenize(cql).Where(t => !t.IsTrivia).ToArray());
    static string? Name(CqlObjectName? n) => n is { } x ? (x.Keyspace is { } k ? k.Name + "." : "") + x.Name.Name : null;

    [Theory]
    [InlineData("SELECT a, b FROM shop.t WHERE id = 1", "SELECT", "shop.t")]
    [InlineData("select json a from \"T\"", "SELECT", "T")]
    [InlineData("INSERT INTO shop.values (a) VALUES (1)", "INSERT", "shop.values")]
    [InlineData("UPDATE t USING TTL 5 SET a = 1 WHERE id = 1", "UPDATE", "t")]
    [InlineData("DELETE a FROM t WHERE id = 1", "DELETE", "t")]
    [InlineData("TRUNCATE COLUMNFAMILY t", "TRUNCATE", "t")]
    [InlineData("TRUNCATE t", "TRUNCATE", "t")]
    [InlineData("CREATE CUSTOM INDEX IF NOT EXISTS i ON shop.t (a) USING 'sai'", "CREATE", "shop.t")]
    [InlineData("DROP TRIGGER x ON t", "DROP", "t")]
    [InlineData("ALTER TABLE shop.t ADD v int", "ALTER", "shop.t")]
    [InlineData("GRANT SELECT ON shop.t TO r", "GRANT", "shop.t")]
    [InlineData("SELECT", "SELECT", null)]
    [InlineData("SELECT * FROM", "SELECT", null)]
    [InlineData("", "", null)]
    public void The_reader_finds_the_verb_and_the_table(string cql, string verb, string? table)
    {
        var s = Read(cql);
        Assert.Equal((verb, table), (s.Verb, Name(s.Table)));
    }

    [Theory]
    [InlineData("SELECT a, count(*), \"B\" AS x, CAST(c AS int), addr.city, m['k'], token(id) FROM t WHERE id = 1 AND token(k) > 5 ORDER BY ck DESC", "a B c addr m id | id k | ck")]
    [InlineData("INSERT INTO t (a, \"B\") VALUES (c, 1) IF NOT EXISTS", "a B")]
    [InlineData("UPDATE t SET a = b, m['k'] = 1 WHERE id = 1 IF v = 2", "a m | id")]
    [InlineData("DELETE a, m['k'] FROM t WHERE (c1, c2) = (1, 2)", "a m | c1 c2")]
    [InlineData("SELECT json, key FROM t GROUP BY id, ck", "json key | id ck")]
    public void The_reader_lists_the_columns_each_clause_names(string cql, string expected)
    {
        var s = Read(cql);
        Assert.Equal(expected, string.Join(" | ", s.Columns.GroupBy(c => c.Clause).Select(g => string.Join(" ", g.Select(c => c.Name.Name)))));
        foreach (var c in s.Columns) Assert.Equal(c.Name.Name, cql.Substring(c.Name.Offset, c.Name.Length).Trim('"') is var w && cql[c.Name.Offset] == '"' ? w : w.ToLowerInvariant());
    }

    [Fact]
    public void A_views_own_select_is_read_too()
    {
        var s = Read("CREATE MATERIALIZED VIEW shop.v AS SELECT a, b FROM shop.t WHERE a IS NOT NULL PRIMARY KEY (a, b)");
        Assert.Equal(("VIEW", "shop.v"), (s.ObjectType, Name(s.Object)));
        Assert.Equal("shop.t", Name(s.Query!.Table));
        Assert.Equal(["a", "b"], s.Query.Columns.Where(c => c.Clause == CqlClause.Selection).Select(c => c.Name.Name));
    }

    // ------------------------------------------------------------------------------------------------ bind markers

    [Theory]
    [InlineData("SELECT v FROM t WHERE id = :id AND ck = ?", ":id ?")]
    [InlineData("SELECT v FROM t WHERE id = : id", ": id")]
    [InlineData("SELECT v FROM t WHERE id = :\"Id\"", ":\"Id\"")]
    [InlineData("INSERT INTO t (id, m) VALUES (1, {'k':now()})", "")]
    [InlineData("INSERT INTO t (id, m) VALUES (:id, {'k'::val, 'l': ?})", ":id :val ?")]
    [InlineData("INSERT INTO t (id, m) VALUES (1, {:k::v})", ":k :v")]
    [InlineData("INSERT INTO t (id, a) VALUES (1, {street::s, zip:?})", ":s ?")]
    [InlineData("INSERT INTO t (id, m) VALUES (1, {'a': {'b': :v}})", ":v")]
    [InlineData("UPDATE t SET m[:k] = :v WHERE id = 1", ":k :v")]
    [InlineData("SELECT v FROM t WHERE v = ':a ?' -- :b\n", "")]
    [InlineData("SELECT v FROM t WHERE id = :1", "")]
    public void Bind_markers_are_found_where_they_stand(string cql, string markers) =>
        Assert.Equal(markers, string.Join(" ", CqlMarkers.Find(cql).Select(m => cql.Substring(m.Offset, m.Length))));
}
