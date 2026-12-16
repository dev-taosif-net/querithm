using System.Text;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Completion Phase 2 slice 1d: the clauses, select items and column references of a statement, per query level and set
/// operand, on every engine read by tokens. Each case writes what the reader found in one line:
/// <c>select(o.id, name) from on(o.cid, c.id) where(o.x)</c>, operands of a level joined by their set operator's place
/// (<c> | </c>), levels outer first (<c> / </c>). A reference: <c>=c</c> is written, <c>+c</c> merged by USING, <c>c^</c>
/// inside an aggregate, <c>c$</c> a system column, <c>t%</c> a name a FROM item has too, <c>"x"?</c> text unless a column has the name, <c>t.*</c> a star. Nothing but columns may appear.
/// </summary>
public class StatementStructureTests
{
    internal static readonly Dictionary<string, PgCompletionRules> Rules = new()
    {
        ["pg"] = PgCompletionRules.Postgres, ["crdb"] = PgCompletionRules.Cockroach, ["sqlite"] = SqliteCompletion.Rules, ["duckdb"] = DuckDbLanguageService.RulesFor("main"),
        ["mysql"] = MySqlCompletion.RulesFor(MySqlLexMode.Default, ""), ["tidb"] = MySqlCompletion.RulesFor(TiDbLanguageService.TiDbMode, ""),
        ["oracle"] = OracleCompletion.RulesFor(""), ["clickhouse"] = ClickHouseLanguageService.RulesFor("default"),
    };

    const string All = "pg crdb sqlite duckdb mysql tidb oracle clickhouse";

    static (StatementScope Scope, List<PgToken> Code) Read(string engine, string sql)
    {
        var code = Rules[engine].Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        return (StatementScope.Read(code, Rules[engine]), code);
    }

    internal static string Describe(StatementScope scope, List<PgToken> code)
    {
        var s = scope.Structure;
        var sb = new StringBuilder();
        foreach (var level in s.Levels)
        {
            if (sb.Length > 0) sb.Append(" / ");
            var first = true;
            foreach (var op in level.Operands)
            {
                if (!first) sb.Append(" | ");
                first = false;
                sb.AppendJoin(' ', op.Clauses.Select(c =>
                {
                    var refs = s.ReferencesOf(c).Select(r =>
                        (r.Role switch { ColumnRole.Target => "=", ColumnRole.Merged => "+", _ => "" }) + string.Join('.', r.Chain.Select(i => code[i].Text)) + (r.Star ? ".*" : "") + (r.InAggregate ? "^" : "") + (r.System ? "$" : "") + (r.MayBeRow ? "%" : "") + (r.MayBeText ? "?" : ""));
                    var text = string.Join(", ", refs);
                    return (c.Kind == ClauseKind.SelectList ? "select" : c.Kind.ToString().ToLowerInvariant()) + (c.OfSetOperation ? "!" : "") + (text.Length > 0 ? $"({text})" : "");
                }));
                if (op.Unread >= 0) sb.Append(" ?").Append(code[op.Unread].Text);
            }
        }
        return sb.ToString();
    }

    static void Check(string engines, string sql, string expected)
    {
        foreach (var engine in engines.Split(' '))
        {
            var (scope, code) = Read(engine, sql);
            var found = Describe(scope, code);
            Assert.True(expected == found, $"{engine}: {sql}\nexpected {expected}\nfound    {found}");
        }
    }

    // ------------------------------------------------------------------------------- every engine

    [Theory]
    [InlineData("SELECT o.id, name AS n, o.total * 2 FROM orders o JOIN customers c ON c.id = o.cid WHERE o.x > 1 AND c.y IN (1, o.z) ORDER BY n, o.id DESC",
        "select(o.id, name, o.total) from on(c.id, o.cid) where(o.x, c.y, o.z) orderby(n, o.id)")]
    [InlineData("SELECT a.x, b.y FROM a LEFT JOIN b USING (id) CROSS JOIN c JOIN (d JOIN e ON e.k = d.k) ON d.id = a.id",
        "select(a.x, b.y) from using(+id) on(e.k, d.k) on(d.id, a.id)")]
    [InlineData("SELECT region, count(*) AS n, sum(total), max(d) - 1 FROM t WHERE d IS NOT NULL GROUP BY region, city HAVING sum(total) > min_total ORDER BY sum(total), n",
        "select(region, total^, d^) from where(d) groupby(region, city) having(total^, min_total) orderby(total^, n)")]
    [InlineData("SELECT id FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.tid = t.id) AND x = (SELECT max(y) FROM v)",
        "select(id) from where(x) / select from where(u.tid, t.id) / select(y^) from")]
    [InlineData("WITH a AS (SELECT p FROM t1), b (q) AS (SELECT r FROM a) SELECT a.p, d.s FROM a, (SELECT s FROM t2) d WHERE a.p = d.s",
        "select(a.p, d.s) from where(a.p, d.s) / select(p) from / select(r) from / select(s) from")]
    [InlineData("SELECT a FROM t UNION ALL SELECT b FROM u WHERE b > 1 ORDER BY a", "select(a) from | select(b) from where(b) orderby!(a)")]
    [InlineData("SELECT CASE WHEN a = 1 THEN b WHEN c THEN 'x' ELSE d END AS k, CAST(e AS varchar(10)), coalesce(f, g, 0) FROM t",
        "select(a, b, c, d, e, f, g) from")]
    [InlineData("SELECT row_number() OVER (PARTITION BY p ORDER BY q DESC ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS rn, sum(v) OVER (ORDER BY w) FROM t",
        "select(p, q, v, w) from")]
    [InlineData("SELECT t.*, count(t.x) FROM t", "select(t.*, t.x^) from")]
    [InlineData("UPDATE t SET a = b + 1, c = (SELECT max(z) FROM u) WHERE d = a", "from set(=a, b, =c) where(d, a) / select(z^) from")]
    [InlineData("INSERT INTO t (a, b) SELECT x, y FROM u WHERE x > 0", "insertcolumns(=a, =b) select(x, y) from where(x)")]
    [InlineData("INSERT INTO t (a, b) VALUES (1, 2)", "insertcolumns(=a, =b) values")]
    [InlineData("DELETE FROM t WHERE a = 1 AND b NOT LIKE 'x%' AND c BETWEEN d AND e", "from where(a, b, c, d, e)")]
    // Nothing in a string, a comment, a call's or a type's name.
    [InlineData("SELECT upper(a) /* b */, 'c' FROM t -- d", "select(a) from")]
    [InlineData("SELECT 1", "select")]
    [InlineData("SELECT a FROM t WHERE a = 1 AND", "select(a) from where(a)")]
    [InlineData("SELECT a, FROM t WHERE", "select(a) from where")]
    public void Clauses_and_columns_read_alike_on_every_engine(string sql, string expected) => Check(All, sql, expected);

    // ------------------------------------------------------------------------------- PostgreSQL and CockroachDB

    [Theory]
    [InlineData("SELECT DISTINCT ON (a, lower(b)) a, c FROM t ORDER BY a", "distincton(a, b) select(a, c) from orderby(a)")]
    [InlineData("SELECT a::text, b::double precision AS x, c::numeric(10, 2), d::timestamp with time zone, e::int[], (f)::app.money FROM t", "select(a, b, c, d, e, f) from")]
    [InlineData("SELECT extract(year FROM d), trim(both ' ' FROM s), substring(s FROM 2 FOR n), position(a IN b), overlay(x PLACING y FROM 1) FROM t",
        "select(d, s, s, n, a, b, x, y) from")]
    [InlineData("SELECT make_interval(days => n, hours := h), date '2020-01-01', interval '1 day' * k, timestamp with time zone '2020-01-01' FROM t", "select(n, h, k) from")]
    [InlineData("SELECT string_agg(a, ',' ORDER BY b) FILTER (WHERE c > 0), percentile_cont(0.5) WITHIN GROUP (ORDER BY v), sum(x) FILTER (WHERE y) OVER w FROM t WINDOW w AS (PARTITION BY p), v AS (w ORDER BY q)",
        "select(a^, b^, c^, v^, x, y) from window(p, q)")]
    [InlineData("SELECT j->'a'->>'b', j #>> '{a,b}', j @> '{}', arr[i], arr[1:n], (r).field, (f(x)).y, ARRAY[a, b], ROW(c, d) FROM t", "select(j, j, j, arr, i, arr, r, x, a, b, c, d) from")]
    [InlineData("SELECT a FROM t WHERE b = ANY (ARRAY[c]) AND d IS DISTINCT FROM e AND f IS NOT TRUE AND g NOT ILIKE h ESCAPE '!' AND i SIMILAR TO 'x' AND k AT TIME ZONE z = 1 AND m COLLATE \"C\" < 'x'",
        "select(a) from where(b, c, d, e, f, g, h, i, k, z, m)")]
    [InlineData("SELECT g FROM t, LATERAL unnest(t.arr) AS g, generate_series(1, t.n) WITH ORDINALITY AS s(i, o) WHERE i > 1", "select(g%) from(t.arr, t.n) where(i)")]
    [InlineData("INSERT INTO t (a) VALUES ($1) ON CONFLICT (a) DO UPDATE SET b = excluded.b, (c, d) = (e, f) WHERE t.g > 0 RETURNING id, t.*",
        "insertcolumns(=a) values other set(=b, excluded.b, =c, =d, e, f) where(t.g) returning(id, t.*)")]
    [InlineData("UPDATE t SET a = u.b FROM u JOIN v ON v.id = u.id WHERE u.id = t.id RETURNING t.a AS x", "from set(=a, u.b) from on(v.id, u.id) where(u.id, t.id) returning(t.a)")]
    [InlineData("DELETE FROM t USING u WHERE u.id = t.id", "from where(u.id, t.id)")]
    [InlineData("SELECT a, sum(b) FROM t GROUP BY GROUPING SETS ((a, c), rollup(d), ()) ORDER BY a NULLS FIRST LIMIT 10 OFFSET 5", "select(a, b^) from groupby(a, c, d) orderby(a) limit")]
    [InlineData("SELECT a FROM t ORDER BY b FETCH FIRST 5 ROWS ONLY FOR UPDATE OF t", "select(a) from orderby(b) limit other")]
    [InlineData("SELECT ctid, t.xmin, current_date, current_user, \"Order\", \"user\" FROM t", "select(ctid$, t.xmin$, \"Order\", \"user\") from")]
    [InlineData("SELECT a FROM t WHERE id=:p AND x = :name", "select(a) from where(id, x)")]
    [InlineData("SELECT a INTO b FROM t", "select(a) other from")]
    [InlineData("(SELECT a FROM t) UNION (SELECT b FROM u) ORDER BY c LIMIT 1", " | orderby!(c) limit! / select(a) from / select(b) from")]
    [InlineData("SELECT pg_catalog.count(a), app.count(b) FROM s.t", "select(a^, b) from")]
    [InlineData("VALUES (1, 2) ORDER BY 1", "values orderby")]
    [InlineData("SELECT interval, value, type, name, level FROM t", "select(interval, value, type, name, level) from")]
    [InlineData("SELECT o.from, o.select, o. FROM t o", "select(o.from, o.select, o%) from")]
    [InlineData("GRANT SELECT ON t TO u", "select ?SELECT")]
    public void Postgres_forms(string sql, string expected) => Check("pg", sql, expected);

    [Theory]
    [InlineData("SELECT a::STRING, crdb_internal_mvcc_timestamp FROM t@ix AS OF SYSTEM TIME '-1s' WHERE b = 1", "select(a, crdb_internal_mvcc_timestamp$) from where(b)")]
    [InlineData("SELECT a.x FROM a INNER LOOKUP JOIN b ON b.id = a.id WHERE a.j->>'k' = 'v'", "select(a.x) from on(b.id, a.id) where(a.j)")]
    [InlineData("UPSERT INTO t (a, b) VALUES (1, c) RETURNING a", "insertcolumns(=a, =b) values(c) returning(a)")]
    [InlineData("UPDATE t SET a = 1 WHERE b = 2 ORDER BY c LIMIT 5 RETURNING d", "from set(=a) where(b) orderby(c) limit returning(d)")]
    public void Cockroach_forms(string sql, string expected) => Check("crdb", sql, expected);

    // ------------------------------------------------------------------------------- MySQL, MariaDB, TiDB

    [Theory]
    [InlineData("SELECT STRAIGHT_JOIN SQL_NO_CACHE `a`, b 'x', c AS \"y\" FROM t USE INDEX (ix) STRAIGHT_JOIN u ON u.id = t.id LIMIT 5, 10", "select(`a`, b, c) from on(u.id, t.id) limit")]
    [InlineData("SELECT DATE_ADD(d, INTERVAL n + 1 DAY), d + INTERVAL 1 MONTH, TIMESTAMPDIFF(HOUR, a, b), GET_FORMAT(DATE, 'USA'), EXTRACT(DAY_HOUR FROM e) FROM t", "select(d, n, d, a, b, e) from")]
    [InlineData("SELECT CONVERT(a USING utf8mb4), CONVERT(b, SIGNED INTEGER), CAST(c AS CHAR CHARACTER SET latin1), BINARY d, _utf8mb4'x', CHAR(77 USING latin1) FROM t", "select(a, b, c, d) from")]
    [InlineData("SELECT GROUP_CONCAT(DISTINCT a ORDER BY b DESC SEPARATOR ';'), MATCH (c, d) AGAINST ('x' IN BOOLEAN MODE), IF(e, f, g), LEFT(h, 2) FROM t", "select(a^, b^, c, d, e, f, g, h) from")]
    [InlineData("SELECT @x := a, @y, j->'$.a', j->>\"$.b\", k MEMBER OF (j), m DIV n, p REGEXP 'x' FROM t", "select(a, j, j, k, j, m, n, p) from")]
    [InlineData("SELECT jt.id FROM t, JSON_TABLE(t.doc, '$[*]' COLUMNS (id INT PATH '$.id', NESTED PATH '$.x[*]' COLUMNS (y INT PATH '$.y'))) AS jt WHERE jt.id = t.id", "select(jt.id) from(t.doc) where(jt.id, t.id)")]
    [InlineData("INSERT IGNORE INTO t (a, b) VALUES (1, 2) ON DUPLICATE KEY UPDATE a = VALUES(b), c = IF(VALUES(a) > d, e, 1)", "insertcolumns(=a, =b) values set(=a, b, =c, a, d, e)")]
    [InlineData("INSERT INTO t SET a = 1, b = c", "set(=a, =b, c)")]
    [InlineData("UPDATE t a JOIN u b ON b.id = a.id SET a.x = b.y, b.z = DEFAULT WHERE a.k = 1 ORDER BY a.x LIMIT 3", "from on(b.id, a.id) set(=a.x, b.y, =b.z) where(a.k) orderby(a.x) limit")]
    [InlineData("DELETE a FROM t a JOIN u b ON b.id = a.id WHERE b.x", "other from on(b.id, a.id) where(b.x)")]
    [InlineData("SELECT a, COUNT(*) FROM t PARTITION (p0) GROUP BY a WITH ROLLUP HAVING a IS NOT NULL LOCK IN SHARE MODE", "select(a) from groupby(a) having(a) other")]
    [InlineData("SELECT a FROM t WHERE b SOUNDS LIKE c AND d <=> e AND NOT f AND (g, h) = (1, 2) XOR i", "select(a) from where(b, c, d, e, f, g, h, i)")]
    public void Mysql_and_tidb_forms(string sql, string expected) => Check("mysql tidb", sql, expected);

    [Theory]
    [InlineData("SELECT /*+ HASH_JOIN(a) */ a, _tidb_rowid, APPROX_PERCENTILE(b, 50) FROM t /*T! AS OF TIMESTAMP '2026-01-01' */", "select(a, _tidb_rowid$, b^) from")]
    public void Tidb_forms(string sql, string expected) => Check("tidb", sql, expected);

    // ------------------------------------------------------------------------------- Oracle

    [Theory]
    [InlineData("SELECT e.name, LEVEL, ROWNUM, SYSDATE, e.ROWID, seq.NEXTVAL, CONNECT_BY_ROOT e.id, SYS_CONNECT_BY_PATH(e.name, '/') FROM emp e START WITH e.mgr IS NULL CONNECT BY NOCYCLE PRIOR e.id = e.mgr ORDER SIBLINGS BY e.name",
        "select(e.name, e.ROWID$, e.id, e.name) from hierarchy(e.mgr) hierarchy(e.id, e.mgr) orderby(e.name)")]
    [InlineData("SELECT LISTAGG(a, ',') WITHIN GROUP (ORDER BY b), MAX(c) KEEP (DENSE_RANK FIRST ORDER BY d), MAX(e) KEEP (DENSE_RANK LAST ORDER BY f) OVER (PARTITION BY g) FROM t",
        "select(a^, b^, c^, d^, e, f, g) from")]
    [InlineData("SELECT DATE '2026-01-01' + a, TIMESTAMP '2026-01-01 00:00:00', INTERVAL '1' DAY TO SECOND(3) + b, EXTRACT(YEAR FROM c), q'[it's d]', CAST(f AS VARCHAR2(10 CHAR)) FROM t", "select(a, b, c, f) from")]
    [InlineData("SELECT a FROM t, u WHERE t.id = u.id (+) AND u.x(+) = :b AND t.c = 1", "select(a) from where(t.id, u.id, u.x, t.c)")]
    [InlineData("SELECT x.v FROM t, XMLTABLE('/a' PASSING t.doc COLUMNS v NUMBER PATH 'b', w VARCHAR2(5) PATH 'c') x", "select(x.v) from(t.doc)")]
    [InlineData("SELECT JSON_VALUE(d, '$.a' RETURNING NUMBER DEFAULT 0 ON ERROR), JSON_OBJECT(KEY 'k' VALUE a, 'l' VALUE b NULL ON NULL), TRANSLATE(c USING NCHAR_CS) FROM t", "select(d, a, b, c) from")]
    [InlineData("SELECT dbms_lob.substr(a, 10, 1), pkg.f(p => b), model, type, size_, \"Mixed\" FROM t WHERE c IN (SELECT d FROM u) FETCH FIRST 5 ROWS WITH TIES", "select(a, b, model, type, size_, \"Mixed\") from where(c) limit / select(d) from")]
    [InlineData("SELECT a FROM t MINUS SELECT b FROM u", "select(a) from | select(b) from")]
    [InlineData("MERGE INTO t USING (SELECT k, v FROM s) x ON (t.k = x.k) WHEN MATCHED THEN UPDATE SET t.v = x.v WHERE x.v > 0 DELETE WHERE t.v = 1 WHEN NOT MATCHED THEN INSERT (k, v) VALUES (x.k, x.v)",
        "from on(t.k, x.k) mergewhen other set(=t.v, x.v) where(x.v) where(t.v) mergewhen other insertcolumns(=k, =v) values(x.k, x.v) / select(k, v) from")]
    [InlineData("SELECT a FROM t GROUP BY a, CUBE(b, c) HAVING COUNT(DISTINCT d) > 1", "select(a) from groupby(a, b, c) having(d^)")]
    [InlineData("SELECT a FROM t WHERE b > 1 MODEL DIMENSION BY (a) MEASURES (b) RULES ()", "select from where other ?MODEL")]
    [InlineData("SELECT * FROM t PIVOT (SUM(a) FOR b IN (1, 2))", "select from ?PIVOT")]
    public void Oracle_forms(string sql, string expected) => Check("oracle", sql, expected);

    // ------------------------------------------------------------------------------- SQLite

    [Theory]
    [InlineData("SELECT a 'x', [b c], \"d\", `e`, key, plan, rowid, t._rowid_ FROM t INDEXED BY ix WHERE a NOT NULL AND b ISNULL AND c IS d AND e NOT GLOB 'x' AND f MATCH g",
        "select(a, [b c], \"d\"?, `e`, key, plan, rowid$, t._rowid_$) from where(a, b, c, d, e, f, g)")]
    [InlineData("SELECT max(a), max(b, c), group_concat(d, ',' ORDER BY e), j -> '$.x', j ->> k FROM t", "select(a^, b, c, d^, e^, j, j, k) from")]
    [InlineData("INSERT OR REPLACE INTO t (a) SELECT b FROM u WHERE true ON CONFLICT (a) DO UPDATE SET a = excluded.a RETURNING rowid", "insertcolumns(=a) select(b) from where other set(=a, excluded.a) returning(rowid$)")]
    [InlineData("SELECT j.value FROM t, json_each(t.doc, '$.a') j WHERE j.key = ?1 AND t.id = @p AND t.x = $y", "select(j.value) from(t.doc) where(j.key, t.id, t.x)")]
    [InlineData("SELECT a FROM t LIMIT 5 OFFSET 2", "select(a) from limit")]
    public void Sqlite_forms(string sql, string expected) => Check("sqlite", sql, expected);

    // ------------------------------------------------------------------------------- DuckDB

    [Theory]
    [InlineData("SELECT list_transform(l, x -> x + a), list_filter(m, lambda y: y > b), list_reduce(n, (p, q) -> p + q + c), d -> '$.k', d ->> 'k' FROM t", "select(l, a, m, b, n, c, d, d) from")]
    [InlineData("SELECT [x + a FOR x IN l IF x > b], {'k': c, name: d}, MAP {'k': e}, s.f.g, f[1:2] FROM t", "select(a, l, b, c, d, e, s.f.g, f) from")]
    [InlineData("SELECT n: a, * EXCLUDE (b), COLUMNS(c -> c LIKE 'x%'), TRY_CAST(d AS DOUBLE PRECISION), e::DECIMAL(10, 2) FROM t", "select(a, b, d, e) from")]
    [InlineData("FROM t JOIN u USING (id) WHERE a > 1 SELECT b, count(*) GROUP BY ALL ORDER BY ALL", "from using(+id) where(a) select(b) groupby orderby")]
    [InlineData("SELECT a, row_number() OVER w AS r FROM t QUALIFY r = 1 AND b WINDOW w AS (ORDER BY c) LIMIT 10%", "select(a) from qualify(r, b) window(c) limit")]
    [InlineData("SELECT arg_max(a, b ORDER BY c), count(*) FILTER (WHERE d), first(e) FROM t USING SAMPLE 10%", "select(a^, b^, c^, d^, e^) from other")]
    [InlineData("SELECT INTERVAL 1 DAY + a, INTERVAL (b) HOUR, date_part('year', c), columns, map FROM t WHERE d IN l AND e SIMILAR TO 'x' AND f GLOB 'y'", "select(a, b, c, columns, map) from where(d, l, e, f)")]
    [InlineData("SELECT a FROM t ASOF JOIN u ON t.id = u.id AND t.ts >= u.ts WHERE rowid = $p", "select(a) from on(t.id, u.id, t.ts, u.ts) where(rowid$)")]
    [InlineData("PIVOT t ON a USING sum(b) GROUP BY c", "groupby ?PIVOT")]
    public void Duckdb_forms(string sql, string expected) => Check("duckdb", sql, expected);

    // ------------------------------------------------------------------------------- ClickHouse

    [Theory]
    [InlineData("SELECT arrayMap(x -> x + a, arr), arrayFilter((k, v) -> k = v AND v = b, m, n), countIf(c > 0), quantile(0.5)(d), uniqExactIf(e, f), any(g) FROM t", "select(a, arr, b, m, n, c^, d^, e^, f^, g^) from")]
    [InlineData("SELECT * EXCEPT (a), * REPLACE (b + 1 AS c), dateDiff(DAY, d, e), INTERVAL f DAY, g::UInt8, CAST(h AS Nullable(String)), i ? j : k FROM t FINAL", "select(a, b, d, e, f, g, h, i, j, k) from")]
    [InlineData("SELECT a, s FROM t ARRAY JOIN arr AS s, n AS m PREWHERE b = 1 WHERE c GLOBAL IN (SELECT d FROM u) GROUP BY a WITH TOTALS ORDER BY e WITH FILL FROM 1 TO 10 STEP 2 LIMIT 3 BY f, g LIMIT 10 SETTINGS max_threads = 1 FORMAT JSON",
        "select(a, s%) from arrayjoin(arr, n) where(b) where(c) groupby(a) orderby(e) limit(f, g) limit other other / select(d) from")]
    [InlineData("SELECT a.x FROM db.a GLOBAL ANY LEFT JOIN b USING id WHERE {p:UInt32} = a.y AND t.1 = 2", "select(a.x) from using(+id) where(a.y, t)")]
    [InlineData("SELECT _part, tuple(a, b).1, c.d.e, sumArrayIf(f, g) OVER (PARTITION BY h), inf FROM t SAMPLE 1 / 10", "select(_part$, a, b, c.d.e, f, g, h) from")]
    [InlineData("SELECT count() FROM t WHERE (a, b) IN ((1, 2)) QUALIFY c = 1", "select from where(a, b) qualify(c)")]
    public void Clickhouse_forms(string sql, string expected) => Check("clickhouse", sql, expected);

    // ------------------------------------------------------------------------------- what is no column (review 2026-12-16)

    [Theory]
    [InlineData("duckdb", "SELECT a FROM read_csv('a.csv', header = true, columns = {'a': 'INT'}) t", "select(a) from")]
    [InlineData("duckdb", "SELECT u FROM t, unnest(t.l) x(u), query_table(y)", "select(u) from(t.l)")]
    [InlineData("sqlite", "SELECT RAISE(ABORT, 'no') WHERE NEW.a > 0", "select where(NEW.a)")]
    [InlineData("sqlite", "SELECT a FROM t WHERE a IN u AND b NOT IN main.u AND c IN json_each('[1]') AND d", "select(a) from where(a, b, c, d)")]
    [InlineData("sqlite", "SELECT a GLOB b, a MATCH c, a REGEXP d, a NOT GLOB e, glob f FROM t", "select(a, b, a, c, a, d, a, e, glob) from")]
    [InlineData("clickhouse", "SELECT a FROM t WHERE a IN u AND b GLOBAL NOT IN db.u", "select(a) from where(a, b)")]
    [InlineData("clickhouse", "SELECT a FROM remote('h', db, t) r JOIN cluster(c, db.t) s ON r.a = s.a JOIN url('u', CSV, 'a Int') x USING (a)", "select(a) from on(r.a, s.a) using(+a)")]
    [InlineData("clickhouse", "SELECT dictGet(db.d, 'v', toUInt64(a)), dictGetOrDefault('d', 'v', b, c), COLUMNS('x') APPLY(sum), * APPLY max FROM t", "select(a, b, c) from")]
    [InlineData("pg", "SELECT to_jsonb(t), count(t), t, t.a FROM t", "select(t%, t^%, t%, t.a) from")]
    [InlineData("duckdb", "SELECT t, a FROM t", "select(t%, a) from")]
    [InlineData("oracle", "SELECT VALUE(p), DEREF(p.r) FROM people p", "select(p%, p.r) from")]
    [InlineData("pg", "UPDATE t SET a = 1 WHERE CURRENT OF c", "from set(=a) where")]
    [InlineData("mysql", "INSERT INTO t (a, b) VALUES (1, 2) AS n (x, y) ON DUPLICATE KEY UPDATE a = n.x, b = y + b", "insertcolumns(=a, =b) values set(=a, =b, b)")]
    [InlineData("mysql", "INSERT INTO t SET a = 1, b = 2 AS n ON DUPLICATE KEY UPDATE a = n.b", "set(=a, =b) set(=a)")]
    [InlineData("crdb", "DELETE FROM t WHERE a = 1 RETURNING NOTHING", "from where(a) returning")]
    [InlineData("crdb", "SELECT a FROM t ORDER BY PRIMARY KEY t", "select(a) from orderby")]
    [InlineData("crdb", "SELECT ANNOTATE_TYPE(a, app.money), a FROM t", "select(a, a) from")]
    [InlineData("oracle", "SELECT fn@far(a), b FROM t", "select(a, b) from")]
    [InlineData("oracle", "SELECT XMLELEMENT(\"Tag\", a), XMLELEMENT(NAME tag, XMLATTRIBUTES(b AS \"x\"), c) FROM t", "select(a, b, c) from")]
    [InlineData("pg", "SELECT normalize(a, NFC), xmlroot(b, version '1.0', standalone yes), xmlexists('//x' PASSING BY REF c) FROM t", "select(a, b, c) from")]
    [InlineData("sqlite", "SELECT a FROM t WHERE name = \"bob\"", "select(a) from where(name, \"bob\"?)")]
    public void Words_that_are_no_column_are_left_out_or_marked(string engine, string sql, string expected) => Check(engine, sql, expected);

    /// <summary>
    /// The benchmark's real-world queries (scripts/bench/completion/queries): every name read as a column is a column of the
    /// engine's schema there, or a name the text itself gives (an alias, a CTE's or a function's column).
    /// </summary>
    [Theory]
    [InlineData("pg", "pg")]
    [InlineData("crdb", "cockroachdb")]
    [InlineData("mysql", "mysql")]
    [InlineData("tidb", "tidb")]
    [InlineData("oracle", "oracle")]
    [InlineData("sqlite", "sqlite")]
    [InlineData("duckdb", "duckdb")]
    [InlineData("clickhouse", "clickhouse")]
    public void Every_column_read_in_the_benchmarks_queries_is_one(string engine, string file)
    {
        var rules = Rules[engine];
        var folder = Path.GetFullPath(Path.Combine(FixtureSecrets.FixtureFile("compose.yml"), "..", "..", "completion"));
        // Every word of the schema files: table names, columns, types. A keyword or an option is in none of them.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var schema in new[] { "common", file })
            foreach (var line in File.ReadLines(Path.Combine(folder, "schemas", schema + ".txt")).Where(l => !l.StartsWith('#')))
                foreach (var word in line.Split([' ', ',', ':', '(', ')', '.', '"', '\t'], StringSplitOptions.RemoveEmptyEntries)) known.Add(word);
        var code = rules.Tokenize(File.ReadAllText(Path.Combine(folder, "queries", file + ".sql"))).Where(t => !t.IsTrivia).ToList();
        var (read, odd) = (0, new List<string>());
        foreach (var statement in rules.Statements(File.ReadAllText(Path.Combine(folder, "queries", file + ".sql")), rules.Tokenize(File.ReadAllText(Path.Combine(folder, "queries", file + ".sql")))))
        {
            var one = statement.Where(t => !t.IsTrivia && t.Text != ";").ToList();
            if (one.Count == 0) continue;
            var scope = StatementScope.Read(one, rules);
            // Names the text gives: after AS, after an item (its alias), in a CTE's or an alias's column list.
            var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < one.Count; i++)
                if (one[i - 1].Is("AS") || one[i - 1].Text == ")" || scope.Declares(i)) given.Add(one[i].Text.Trim('"', '`'));
            foreach (var op in scope.Structure.Levels.SelectMany(l => l.Operands))
                foreach (var clause in op.Clauses)
                {
                    if (clause.Kind is ClauseKind.SelectList) foreach (var item in scope.Structure.ItemsOf(clause)) if (item.AliasIndex >= 0) given.Add(one[item.AliasIndex].Text.Trim('"', '`'));
                    foreach (var r in scope.Structure.ReferencesOf(clause))
                    {
                        read++;
                        var name = one[r.NameIndex].Text.Trim('"', '`');
                        if (!known.Contains(name) && !given.Contains(name) && !r.Star && !r.MayBeRow && !r.System && !(r.Chain.Count > 1 && scope.Qualifier(r.Chain[^2]) is { Kind: ScopeItemKind.Function })) odd.Add($"{string.Join('.', r.Chain.Select(i => one[i].Text))} in {string.Join(' ', one.Take(12).Select(t => t.Text))} …");
                    }
                }
        }
        Assert.True(odd.Count == 0, $"{engine}: {odd.Count} of {read} are no column:\n{string.Join("\n", odd.Take(20))}");
        Assert.True(read > 100, $"{engine}: {read}");
    }

    // ------------------------------------------------------------------------------- items, spans, levels

    [Fact]
    public void Select_items_have_their_kind_alias_and_calls()
    {
        var (scope, code) = Read("pg", "SELECT *, t.*, s.t.a, b AS x, c y, count(*) AS n, 1 + sum(d) OVER (), sum(count(*)) OVER (), (SELECT max(z) FROM u), NULL, \"Q\" FROM s.t");
        var s = scope.Structure;
        var list = s.Levels[0].Operands[0].Clause(ClauseKind.SelectList)!;
        var items = s.ItemsOf(list).Select(i => $"{i.Kind} {string.Join('.', i.Chain.Select(k => code[k].Text))}{(i.AliasIndex >= 0 ? " as " + code[i.AliasIndex].Text : "")}{(s.CallsOf(list, i) is var c && c.Aggregate ? " agg" : "")}{(c.Window ? " win" : "")}").ToList();
        Assert.Equal(["Star ", "QualifiedStar t", "Column s.t.a", "Column b as x", "Column c as y", "Expression  as n agg", "Expression  win", "Expression  agg win", "Expression ", "Expression ", "Column \"Q\""], items);
    }

    [Theory]
    [InlineData("mysql", "SELECT a 'n', b \"m\", DATE '2020-01-01', c + 1 d, b'01', _utf8 'x' FROM t", "a:'n',b:\"m\",DATE:,c:d,b:,_utf8:")]
    [InlineData("sqlite", "SELECT a 'n', b [m], c key, 'x' y, d IS NULL FROM t", "a:'n',b:[m],c:key,'x':y,d:")]
    [InlineData("oracle", "SELECT a n, b \"m\", c IS NULL, INTERVAL '1' DAY, d type FROM t", "a:n,b:\"m\",c:,INTERVAL:,d:type")]
    [InlineData("duckdb", "SELECT n: a, b m, c::double precision, d COLLATE nocase, e AT TIME ZONE 'x' z FROM t", "n:n,b:m,c:,d:,e:z")]
    [InlineData("clickhouse", "SELECT a n, b AS m, INTERVAL 1 DAY, [1] x FROM t", "a:n,b:m,INTERVAL:,[:x")]
    public void An_items_alias_is_found_with_and_without_as(string engine, string sql, string expected)
    {
        var (scope, code) = Read(engine, sql);
        var items = scope.Structure.ItemsOf(scope.Structure.Levels[0].Operands[0].Clause(ClauseKind.SelectList)!);
        Assert.Equal(expected, string.Join(',', items.Select(i => $"{code[i.Start].Text}:{(i.AliasIndex >= 0 ? code[i.AliasIndex].Text : "")}")));
    }

    [Fact]
    public void A_clause_spans_its_keyword_to_the_next_one_and_every_token_knows_its_query()
    {
        const string sql = "SELECT a FROM t WHERE b IN (SELECT c FROM u WHERE d = 1) GROUP BY a HAVING e ORDER BY a LIMIT 5";
        var (scope, code) = Read("pg", sql);
        var s = scope.Structure;
        var op = s.Levels[0].Operands[0];
        string Text(QueryClause c) => $"{code[c.Keyword].Text}:{string.Concat(code.Skip(c.Start).Take(c.End - c.Start).Select(t => t.Text + " ")).TrimEnd()}";
        Assert.Equal(["SELECT:a", "FROM:t", "WHERE:b IN ( SELECT c FROM u WHERE d = 1 )", "GROUP:a", "HAVING:e", "ORDER:a", "LIMIT:5"], op.Clauses.Select(Text));
        var d = code.FindIndex(t => t.Text == "d");
        Assert.Equal(ClauseKind.Where, s.ClauseAt(d)!.Kind);
        Assert.Same(s.Levels[1].Operands[0], s.OperandAt(d));
        Assert.Same(op, s.Levels[1].Parent);
        Assert.Equal(ClauseKind.Where, s.ClauseAt(code.FindIndex(t => t.Text == "IN"))!.Kind);
        Assert.Null(s.OperandAt(code.Count));
        // A join's condition is a clause inside the FROM clause.
        var (join, joined) = Read("pg", "SELECT 1 FROM a JOIN b ON a.x = b.x JOIN c USING (y, z) WHERE q");
        var on = join.Structure.Levels[0].Operands[0].Clause(ClauseKind.On)!;
        Assert.Equal("a . x = b . x", string.Join(' ', joined.Skip(on.Start).Take(on.End - on.Start).Select(t => t.Text)));
        Assert.Equal(ClauseKind.On, join.Structure.ClauseAt(on.Start)!.Kind);
        Assert.Equal(["a", "b", "c"], join.Structure.Levels[0].Operands[0].Items.Select(i => i.Name));
    }

    [Fact]
    public void Several_statements_of_one_text_are_told_apart()
    {
        // A trigger's body: each statement its own operands.
        var (scope, code) = Read("sqlite", "CREATE TRIGGER g AFTER UPDATE OF a ON t BEGIN UPDATE u SET b = NEW.a WHERE c = 1; DELETE FROM v WHERE d = OLD.a; END");
        Assert.Equal("from set(=b, NEW.a) where(c) | from where(d, OLD.a) | ", Describe(scope, code));
        Assert.Equal([0, 1, 2], scope.Structure.Levels[0].Operands.Select(o => o.Statement));
        Assert.All(scope.Structure.Levels[0].Operands, o => Assert.False(o.InSetOperation));
    }

    [Fact]
    public void Which_clause_may_name_an_alias_depends_on_the_dialect()
    {
        SelectAliasUse Use(string engine, ClauseKind clause) => Read(engine, "SELECT 1").Scope.Structure.AliasesIn(clause);
        foreach (var e in All.Split(' '))
        {
            Assert.NotEqual(SelectAliasUse.None, Use(e, ClauseKind.OrderBy));
            Assert.Equal(e is "sqlite" or "duckdb" or "clickhouse" ? SelectAliasUse.Anywhere : SelectAliasUse.None, Use(e, ClauseKind.Where));
            Assert.Equal(e is "duckdb" or "clickhouse" ? SelectAliasUse.Anywhere : SelectAliasUse.None, Use(e, ClauseKind.SelectList));
            Assert.Equal(e is "sqlite" or "clickhouse" ? SelectAliasUse.Anywhere : SelectAliasUse.None, Use(e, ClauseKind.On));
            Assert.Equal(e is "pg" or "crdb" ? SelectAliasUse.None : SelectAliasUse.Anywhere, Use(e, ClauseKind.Having));
        }
        Assert.Equal((SelectAliasUse.WholeItem, SelectAliasUse.WholeItem, SelectAliasUse.Anywhere), (Use("pg", ClauseKind.GroupBy), Use("duckdb", ClauseKind.GroupBy), Use("mysql", ClauseKind.GroupBy)));
    }

    // ------------------------------------------------------------------------------- broken text, cost, cancel

    /// <summary>Every statement of this class's cases with the engines it runs on.</summary>
    static IEnumerable<(string Engine, string Sql)> Corpus()
    {
        foreach (var (method, engines) in new[]
        {
            (nameof(Clauses_and_columns_read_alike_on_every_engine), All), (nameof(Postgres_forms), "pg crdb duckdb"), (nameof(Cockroach_forms), "crdb"), (nameof(Mysql_and_tidb_forms), "mysql tidb"),
            (nameof(Tidb_forms), "tidb"), (nameof(Words_that_are_no_column_are_left_out_or_marked), ""), (nameof(Oracle_forms), "oracle"), (nameof(Sqlite_forms), "sqlite"), (nameof(Duckdb_forms), "duckdb"), (nameof(Clickhouse_forms), "clickhouse"),
        })
            foreach (var data in typeof(StatementStructureTests).GetMethod(method)!.GetCustomAttributesData().Where(a => a.AttributeType == typeof(InlineDataAttribute)))
            {
                var args = ((IReadOnlyList<System.Reflection.CustomAttributeTypedArgument>)data.ConstructorArguments[0].Value!).Select(a => (string)a.Value!).ToArray();
                foreach (var engine in (engines.Length > 0 ? engines : args[0]).Split(' ')) yield return (engine, args[engines.Length > 0 ? 0 : 1]);
            }
    }

    /// <summary>Reads everything and checks what holds for any text: indices in range and in order, references only in their own clause and query.</summary>
    static void ReadsWithoutFault(string engine, List<PgToken> code)
    {
        var scope = StatementScope.Read(code, Rules[engine]);
        var s = scope.Structure;
        foreach (var op in s.Levels.SelectMany(l => l.Operands))
            foreach (var c in op.Clauses)
            {
                Assert.True(c.Keyword >= 0 && c.Keyword < code.Count && c.Start <= c.End && c.End <= code.Count);
                var before = -1;
                foreach (var r in s.ReferencesOf(c))
                {
                    Assert.True(r.Chain[0] > before && r.NameIndex < c.End && r.Chain[0] >= c.Start, "a reference outside its clause, or out of order");
                    Assert.All(r.Chain, i => Assert.True(code[i].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent));
                    Assert.Same(op, s.OperandAt(r.NameIndex));
                    before = r.NameIndex;
                }
                if (c.Kind is not (ClauseKind.SelectList or ClauseKind.Returning)) continue;
                foreach (var item in s.ItemsOf(c))
                {
                    Assert.True(c.Start <= item.Start && item.Start <= item.ExpressionStart && item.ExpressionStart <= item.ExpressionEnd && item.ExpressionEnd <= item.End && item.End <= c.End);
                    s.CallsOf(c, item);
                }
            }
        for (var i = 0; i < code.Count; i++) s.ClauseAt(i);
        // The two readers of slice 1c run on whatever is typed, too.
        foreach (var tracing in Enum.GetValues<ResultProof.Tracing>()) ResultProof.Read(code, Rules[engine], tracing);
        ResultTracer.Trace(scope, new TraceRules { NotRead = "no", Resolve = _ => TraceSource.Opaque }, []);
    }

    [Fact]
    public void A_statement_cut_at_any_token_or_missing_any_one_never_throws()
    {
        var read = 0;
        foreach (var (engine, sql) in Corpus())
        {
            var code = Rules[engine].Tokenize(sql).Where(t => !t.IsTrivia).ToList();
            for (var cut = 0; cut <= code.Count; cut++)
            {
                ReadsWithoutFault(engine, code.GetRange(0, cut));
                if (cut < code.Count) ReadsWithoutFault(engine, [.. code.Take(cut), .. code.Skip(cut + 1)]);
                ReadsWithoutFault(engine, code.GetRange(cut, code.Count - cut));
                read += 3;
            }
        }
        Assert.True(read > 10_000, $"{read} texts");
    }

    [Fact]
    public void Deep_nesting_and_many_operands_cost_time_in_proportion_and_no_stack()
    {
        const int deep = 100_000;
        foreach (var sql in new[]
        {
            $"SELECT {new string('(', deep)}a{new string(')', deep)} FROM t",
            $"SELECT a FROM {new string('(', deep)}t JOIN u ON t.id = u.id{new string(')', deep)}",
            $"SELECT {string.Concat(Enumerable.Repeat("f(a, ", 20_000))}b{new string(')', 20_000)} FROM t",
            $"SELECT a FROM t WHERE {string.Concat(Enumerable.Repeat("x IN (SELECT y FROM u WHERE ", 5_000))}z{new string(')', 5_000)}",
            string.Join(" UNION ALL ", Enumerable.Repeat("SELECT a, count(b) FROM t JOIN u ON t.id = u.id WHERE c = 1 GROUP BY a", 4_000)),
            $"SELECT {string.Join(", ", Enumerable.Range(0, 20_000).Select(i => $"sum(c{i}) OVER w AS s{i}"))} FROM t",
            $"SELECT list_transform(l, {string.Concat(Enumerable.Repeat("x -> f(x, ", 2_000))}x{new string(')', 2_000)}) FROM t",
        })
        {
            var code = PgTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var engine in new[] { "pg", "duckdb" })
            {
                var s = StatementScope.Read(code, Rules[engine]).Structure;
                foreach (var op in s.Levels.SelectMany(l => l.Operands))
                    foreach (var c in op.Clauses) s.ReferencesOf(c);
            }
            // 160,000 tokens read twice take well under a second here: the bound only catches a quadratic path.
            Assert.True(watch.Elapsed < TestTime.Of(TimeSpan.FromSeconds(10)), $"{code.Count} tokens took {watch.Elapsed}");
        }
    }

    [Fact]
    public void A_cancelled_request_stops_the_reader()
    {
        var code = PgTokenizer.Tokenize("SELECT " + string.Join(", ", Enumerable.Range(0, 5_000).Select(i => "a" + i)) + " FROM t").Where(t => !t.IsTrivia).ToList();
        var scope = StatementScope.Read(code, Rules["pg"]);
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        using (Tier2Cancellation.Use(gone.Token)) Assert.Throws<OperationCanceledException>(() => scope.Structure);
        var list = scope.Structure.Levels[0].Operands[0].Clause(ClauseKind.SelectList)!; // a later request reads it whole
        using (Tier2Cancellation.Use(gone.Token)) Assert.Throws<OperationCanceledException>(() => scope.Structure.ReferencesOf(list));
        Assert.Equal(5_000, scope.Structure.ReferencesOf(list).Count);
    }

    [Fact]
    public void A_reference_search_never_builds_the_structure()
    {
        // Find usages, Rename and completion read the scope alone: the clauses are built on first use and only then.
        var scope = Read("pg", "SELECT a FROM t").Scope;
        Assert.False(scope.StructureRead);
        _ = scope.Items[0];
        scope.VisibleAt(1);
        Assert.False(scope.StructureRead);
        Assert.Single(scope.Structure.Levels);
        Assert.True(scope.StructureRead);
    }
}
