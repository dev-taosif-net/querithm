using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Measurements the open items asked for (2026-12-15): each prints its numbers (run with
/// <c>--logger "console;verbosity=detailed"</c>) and holds only a bound that catches a gross regression; the numbers are
/// the record, taken on the §14 method.
/// </summary>
[Collection("timing")]
public class OpenItemsMeasurementTests(Xunit.Abstractions.ITestOutputHelper output)
{
    static IDialectService Service(string engine) => engine switch
    {
        "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(), "oracle" => new OracleLanguageService(),
        "sqlite" => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    static string SchemaOf(string engine) => engine switch { "pg" => "public", "mysql" => "shop", "oracle" => "APP", _ => "main" };

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (completion): a keystroke at the start of a schema dump of 5,000 CREATE TABLE statements
    /// (about 2.5 MB, over the 2 MB background-read threshold, so the table changes are read with it), §14 #5f's method:
    /// a new text for the same docId per key, garbage collected before each. #5f's target is p95 ≤ 150 ms; 201–552 ms
    /// before the document's blocks (2026-12-16, §14 #5g).
    /// </summary>
    [Theory]
    [InlineData("pg")]
    [InlineData("mysql")]
    [InlineData("oracle")]
    [InlineData("sqlite")]
    [InlineData("duckdb")]
    public void A_keystroke_at_the_start_of_a_5000_table_dump(string engine)
    {
        var sb = new StringBuilder("SELECT o.");
        var offset = sb.Length;
        sb.Append(" FROM orders o;\n");
        for (var i = 0; i < 5_000; i++)
            sb.Append("CREATE TABLE t").Append(i).Append(" (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL, status VARCHAR(20), total NUMERIC(12, 2), ")
              .Append("note VARCHAR(200), created_at TIMESTAMP, updated_at TIMESTAMP, region VARCHAR(40), channel VARCHAR(40), flags INTEGER, ")
              .Append("priority INTEGER, owner_id INTEGER, archived INTEGER, source_ref VARCHAR(100), shipped_at TIMESTAMP, paid_at TIMESTAMP, ")
              .Append("currency VARCHAR(3), discount NUMERIC(12, 2), tax NUMERIC(12, 2), warehouse_id INTEGER, carrier VARCHAR(40));\n");
        var text = sb.ToString();
        var svc = Service(engine);
        string N(string s) => engine == "oracle" ? s.ToUpperInvariant() : s;
        var snap = new SchemaSnapshot
        {
            ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
            Objects = [new SnapObject { Id = 1, Schema = SchemaOf(engine), Name = N("orders"), Kind = ObjectKind.Table,
                Columns = [new SnapColumn { Name = N("id"), Type = "integer" }, new SnapColumn { Name = N("status"), Type = "text" }] }],
        };
        var schema = new FakeSchema(snap, "shop");
        var docId = "dump-" + Guid.NewGuid();
        CompleteParams At(string t, int o) => new()
        {
            DocId = docId, Text = t, Offset = o, Dialect = DialectOf(engine), ProfileId = "p", Database = "shop", Schema = engine == "oracle" ? "APP" : null,
        };
        svc.Complete(At(text, offset), schema, CancellationToken.None); // the document's first read (cold)
        Thread.Sleep(500); // the background read of a long script's table changes
        var times = new List<double>();
        for (var k = 0; k < 12; k++)
        {
            text = text.Insert(offset, k % 2 == 0 ? "i" : "");
            if (k % 2 == 1) text = text.Remove(offset, 1);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var sw = Stopwatch.StartNew();
            var items = svc.Complete(At(text, offset + (k % 2 == 0 ? 1 : 0)), schema, CancellationToken.None);
            times.Add(sw.Elapsed.TotalMilliseconds);
            if (k % 2 == 0) Assert.Contains(items, i => i.Label.Equals("id", StringComparison.OrdinalIgnoreCase));
        }
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        output.WriteLine($"{engine}: {text.Length / 1024} KB dump, keystroke at the start: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms");
        // The median: the p95 of 12 is the slowest one, and one stall of a shared CI runner failed it (166.8 ms with a median of
        // 29.0, macOS Intel, 2026-12-22). A dump read again costs every keystroke, so it still moves the median.
        Assert.True(times[times.Count / 2] <= 150, $"{engine}: median {times[times.Count / 2]:F1} ms, p95 {p95:F1} ms");
        if (Work.Strict) Assert.True(p95 <= 150, $"{engine}: p95 {p95:F1} ms");
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-07 (DuckDB): a script holding a U+00A0 is encoded to UTF-8 whole on each keystroke (a large-object
    /// heap array, freed by gen-2 collections only). Gen-2 collections over 100 keystrokes in a 1 MB script with and without
    /// such a character, no collection forced in between, and the memory a keystroke allocates: how often a collection runs
    /// is the collector's choice, and the tests run with another one than the product (Querithm.Tests.csproj).
    /// </summary>
    [Fact]
    public void Duckdb_gen2_collections_over_100_keystrokes_with_and_without_a_mapped_space()
    {
        (int Gen2, long Key, int Chars) Keys(bool nbsp)
        {
            var sb = new StringBuilder();
            if (nbsp) sb.Append("SELECT 1 AS x;\n");
            for (var i = 0; sb.Length < 1_000_000; i++)
                sb.Append("SELECT o.id, o.status FROM orders o WHERE o.total > ").Append(i).Append(";\n");
            sb.Append("SELECT o.");
            var offset = sb.Length;
            sb.Append(" FROM orders o");
            var text = sb.ToString();
            var svc = new DuckDbLanguageService();
            var snap = new SchemaSnapshot
            {
                ProfileId = "p", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [],
                Objects = [new SnapObject { Id = 1, Schema = "main", Name = "orders", Kind = ObjectKind.Table, Columns = [new SnapColumn { Name = "id", Type = "integer" }] }],
            };
            var schema = new FakeSchema(snap, "shop");
            var docId = "gc-" + Guid.NewGuid();
            CompleteParams At(string t, int o) => new() { DocId = docId, Text = t, Offset = o, Dialect = Dialect.DuckDb, ProfileId = "p", Database = "shop" };
            svc.Complete(At(text, offset), schema, CancellationToken.None);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var before = GC.CollectionCount(2);
            var bytes = 0L;
            for (var k = 0; k < 100; k++)
            {
                text = k % 2 == 0 ? text.Insert(offset, "i") : text.Remove(offset, 1);
                var at = At(text, offset + (k % 2 == 0 ? 1 : 0));
                bytes += Work.Bytes(() => svc.Complete(at, schema, CancellationToken.None));
            }
            return (GC.CollectionCount(2) - before, bytes / 100, text.Length);
        }
        var without = Keys(false);
        var with = Keys(true);
        output.WriteLine($"duckdb, 100 keystrokes in a 1 MB script: gen-2 collections {without.Gen2} without a U+00A0, {with.Gen2} with one; a key allocates {without.Key >> 10} / {with.Key >> 10} KiB");
        Assert.True(with.Gen2 <= without.Gen2 + 50, $"{with.Gen2} gen-2 collections with a U+00A0 against {without.Gen2} without");
        // The script encoded once a key, not twice: a byte a character more than without.
        Assert.True(with.Key < without.Key + 1.5 * with.Chars, $"a key allocates {with.Key >> 10} KiB with a U+00A0 against {without.Key >> 10} KiB without");
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-08 (CockroachDB nits (2)): CockroachDB's classifier tokenizes and splits the text again after
    /// PostgreSQL's. Classify of a 10,000-line script on both, best of 5.
    /// </summary>
    [Fact]
    public void Classify_a_10k_line_script_on_postgresql_and_cockroachdb()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 10_000; i++)
            sb.Append(i % 4 == 0 ? $"UPDATE orders SET status = 'x' WHERE id = {i};\n" : i % 4 == 1 ? $"SELECT a[{i}], b FROM t WHERE c = {i};\n"
                : i % 4 == 2 ? $"INSERT INTO t (a, b) VALUES ({i}, 'v');\n" : "SELECT * FROM [SHOW JOBS] WHERE status = 'running';\n");
        var text = sb.ToString();
        double Best(IDialectService svc)
        {
            svc.Classify(text);
            var best = double.MaxValue;
            for (var k = 0; k < 5; k++)
            {
                var sw = Stopwatch.StartNew();
                svc.Classify(text);
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            }
            return best;
        }
        var pg = Best(new PgLanguageService());
        var crdb = Best(new CockroachDbLanguageService());
        output.WriteLine($"classify, 10,000 lines ({text.Length / 1024} KB): PostgreSQL {pg:F1} ms, CockroachDB {crdb:F1} ms ({crdb / pg:F2}x)");
        Assert.True(crdb < 5_000, $"{crdb:F1} ms");
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-08 (ClickHouse): RedactSecrets on a 1 MB document that sets off the redaction tokenizer (URL, S3
    /// and _HASH triggers), best of 5.
    /// </summary>
    [Fact]
    public void ClickHouse_redact_secrets_on_a_1_mb_document()
    {
        var sb = new StringBuilder();
        for (var i = 0; sb.Length < 1_000_000; i++)
            sb.Append(i % 3 == 0 ? $"SELECT * FROM url('https://h/x{i}.csv', CSV) WHERE a = {i};\n"
                : i % 3 == 1 ? $"SELECT * FROM s3('https://b/k{i}.csv', 'CSV', 'a String');\n" : $"SELECT sipHash64(a) AS a_hash FROM t WHERE id = {i};\n");
        sb.Append("CREATE USER u IDENTIFIED WITH sha256_password BY 'Secr3t!pw';\n");
        var text = sb.ToString();
        var lang = new ClickHouseLanguageService();
        Assert.DoesNotContain("Secr3t!pw", lang.RedactSecrets(text).Text);
        var best = double.MaxValue;
        for (var k = 0; k < 5; k++)
        {
            var sw = Stopwatch.StartNew();
            lang.RedactSecrets(text);
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
        }
        output.WriteLine($"clickhouse RedactSecrets, {text.Length / 1024} KB: best {best:F1} ms");
        Assert.True(best < 5_000, $"{best:F1} ms");
    }
}
