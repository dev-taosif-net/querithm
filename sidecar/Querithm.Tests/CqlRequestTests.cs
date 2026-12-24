using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Tests;

/// <summary>Phase D8: what the protocol client is told of a statement before it is sent, since it reads no CQL itself.</summary>
public class CqlRequestTests
{
    static (string? Keyspace, string Table)? Aggregate(string cql) => CqlRequest.Read(cql).Aggregate;

    [Theory]
    [InlineData("INSERT INTO t (id) VALUES (1)", true)]
    [InlineData("UPDATE t SET v = 1 WHERE id = 1 IF v = 2", true)]
    [InlineData("delete from t where id = 1", true)]
    [InlineData("TRUNCATE t", true)]
    [InlineData("CREATE TABLE t (id int PRIMARY KEY)", true)]
    [InlineData("GRANT SELECT ON t TO r", true)]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (1); APPLY BATCH", true)]
    [InlineData("/* SELECT */ INSERT INTO t (id) VALUES (1)", true)]
    [InlineData("SELECT * FROM t", false)]
    [InlineData("SELECT v AS \"[applied]\" FROM t -- INSERT", false)]
    [InlineData("USE ks", false)]
    [InlineData("DESCRIBE TABLE t", false)]
    [InlineData("LIST ROLES", false)]
    // Nobody knows: the client then counts it as a write.
    [InlineData("", null)]
    [InlineData("-- only a comment", null)]
    [InlineData("FROB t", null)]
    [InlineData("SELECT # FROM t", null)]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (1)", null)]
    [InlineData("SELECT 1; FROB t", null)]
    // Never cut into two requests in a run; read all the same.
    [InlineData("SELECT 1; INSERT INTO t (id) VALUES (1); FROB t", true)]
    public void It_writes_or_reads_or_nobody_knows(string cql, bool? writes) => Assert.Equal(writes, CqlRequest.Read(cql).Writes);

    /// <summary>The client and Core say what a cut statement may have done from one reading: they must never differ.</summary>
    [Theory, MemberData(nameof(CqlClassifierTests.CaseNames), MemberType = typeof(CqlClassifierTests))]
    public void It_is_the_guards_own_reading(string name)
    {
        var cql = CqlClassifierTests.Text(name);
        var effect = new BatchEffect(false);
        CqlClassifier.ReadEffect(cql, effect);
        var empty = CqlScript.Split(CqlTokenizer.Tokenize(cql)).Count == 0;
        Assert.Equal(empty || effect.Lasting == WriteEffect.Possible ? null : effect.Lasting == WriteEffect.Write, CqlRequest.Read(cql).Writes);
    }

    [Theory]
    [InlineData("BEGIN UNLOGGED BATCH INSERT INTO t (id) VALUES (1); APPLY BATCH;", true)]
    [InlineData("INSERT INTO t (id) VALUES (1)", false)]
    [InlineData("SELECT 1; BEGIN BATCH INSERT INTO t (id) VALUES (1); APPLY BATCH", false)]
    public void A_batch_is_known(string cql, bool batch) => Assert.Equal(batch, CqlRequest.Read(cql).Batch);

    [Theory]
    [InlineData("SELECT COUNT(*) FROM t", null, "t")]
    [InlineData("select count ( 1 ) from Shop.Orders where id = 1 limit 5", "shop", "orders")]
    [InlineData("SELECT id, max(v) FROM \"Shop\".\"Orders\" GROUP BY id", "Shop", "Orders")]
    [InlineData("SELECT DISTINCT id, Sum(v) AS total FROM t", null, "t")]
    [InlineData("SELECT CAST(avg(CAST(v AS double)) AS int) FROM t", null, "t")]
    [InlineData("SELECT JSON min(v) FROM t", null, "t")]
    [InlineData("SELECT count/* all */(*) FROM t", null, "t")]
    [InlineData("SELECT system.count(*) FROM t", null, "t")]
    [InlineData("SELECT v, system . max (v) FROM t", null, "t")]
    [InlineData("SELECT \"count\"(*) FROM t", null, "t")]
    public void An_aggregate_and_its_table_are_found(string cql, string? keyspace, string table) => Assert.Equal((keyspace, table), Aggregate(cql));

    [Theory]
    [InlineData("SELECT count FROM t")]
    [InlineData("SELECT \"count\", max AS min FROM t")]
    [InlineData("SELECT v AS count FROM t WHERE id = 1")]
    [InlineData("SELECT shop.count(v) FROM t")] // a user's own function
    [InlineData("SELECT \"COUNT\"(v) FROM t")] // no such native function
    [InlineData("SELECT counter(v), countRows(v) FROM t")]
    [InlineData("SELECT 'count(*)' FROM t")]
    [InlineData("SELECT v FROM t -- count(*)")]
    [InlineData("SELECT v FROM t WHERE id = max(1)")]
    [InlineData("INSERT INTO t (id, count) VALUES (1, 2)")]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (count(1)); APPLY BATCH")]
    [InlineData("SELECT count(*)")]
    [InlineData("SELECT count(")]
    [InlineData("")]
    public void What_only_looks_like_an_aggregate_is_none(string cql) => Assert.Null(Aggregate(cql));

    [Theory]
    [InlineData("SELECT * FROM t WHERE id = ?", true)]
    [InlineData("SELECT * FROM t WHERE id = :id AND v = ?", true)]
    [InlineData("SELECT * FROM t WHERE id = :id", false)]
    [InlineData("SELECT * FROM t WHERE id = '?' -- ?", false)]
    [InlineData("SELECT \"?\" FROM t", false)]
    public void Question_marks_are_told_from_named_markers(string cql, bool has) => Assert.Equal(has, CqlRequest.Read(cql).HasQuestionMarks);

    /// <summary>Only a statement with a marker is prepared: one that is missed here would be sent without its value, which the server refuses.</summary>
    [Theory]
    [InlineData("SELECT * FROM t WHERE id = ?", true)]
    [InlineData("SELECT * FROM t WHERE id = :id", true)]
    [InlineData("BEGIN BATCH INSERT INTO t (id) VALUES (1); INSERT INTO t (id) VALUES (:id); APPLY BATCH", true)]
    [InlineData("UPDATE t SET m = {'k'::v} WHERE id = 1", true)]
    [InlineData("SELECT * FROM t WHERE id = ':id' /* ? */", false)]
    [InlineData("UPDATE t SET m = {'k':now()} WHERE id = 1", false)]
    [InlineData("", false)]
    public void A_marker_of_either_kind_is_found(string cql, bool has) => Assert.Equal(has, CqlRequest.Read(cql).HasMarkers);

    /// <summary>Only the catalog knows a user's own aggregate; it is asked for the keyspace the server would look in.</summary>
    [Theory]
    [InlineData("SELECT total_of(v) FROM t", "|total_of", true)]
    [InlineData("SELECT total_of(v) FROM Shop.t", "shop|total_of", true)]
    [InlineData("SELECT id, stats.\"Total\"(v) FROM shop.t", "stats|Total", true)]
    [InlineData("SELECT v FROM t WHERE id = total_of(1)", "", false)] // not in the select list
    [InlineData("SELECT plain(v) FROM t", "|plain", false)]
    [InlineData("SELECT total_of FROM t", "", false)] // a column
    [InlineData("SELECT count(*) FROM t", "", true)] // the server's own: nobody is asked
    [InlineData("INSERT INTO t (v) VALUES (total_of(1))", "", false)]
    public void An_aggregate_a_user_made_is_asked_for(string cql, string asked, bool aggregate)
    {
        var questions = new List<string>();
        var read = CqlRequest.Read(cql, (keyspace, name) => { questions.Add($"{keyspace}|{name}"); return name is "total_of" or "Total"; });
        Assert.Equal(aggregate, read.Aggregate != null);
        Assert.Equal(asked, string.Join(",", questions));
        if (asked.Length > 0) Assert.Null(CqlRequest.Read(cql).Aggregate);
    }
}
