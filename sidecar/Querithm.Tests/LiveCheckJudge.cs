using System.Data.Common;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Tests;

/// <summary>
/// lang.check judged by the engine itself: random statements are run, and one the engine takes must give no warning. Of the
/// statements with one seeded mistake that the engine refuses, it counts how many are reported.
/// </summary>
internal sealed class LiveCheckJudge(IDbProvider provider, DbConnection connection, SchemaSnapshot snapshot, string? login = null)
{
    /// <summary>The error the last statement raised where the connection hands errors over as messages (SQL Server); read once.</summary>
    public Func<string?> Raised { get; init; } = static () => null;

    /// <summary>The tables <see cref="RandomQuery"/> reads beside <see cref="RightRow"/>'s emp, dept and nv.</summary>
    public static IEnumerable<string> Tables(string text, string engine)
    {
        yield return $"CREATE TABLE ord (id INTEGER NOT NULL PRIMARY KEY, emp_id INTEGER NOT NULL REFERENCES emp (id), dept_id INTEGER, amount INTEGER NOT NULL, state {text} NOT NULL)";
        yield return $"CREATE TABLE ord_line (ord_id INTEGER NOT NULL REFERENCES ord (id), line_no INTEGER NOT NULL, amount INTEGER, note {text}, PRIMARY KEY (ord_id, line_no))";
        for (var k = 1; k <= 3; k++)
        {
            yield return $"INSERT INTO ord VALUES ({k}, {100 + k}, 101, {k * 10}, 's{k}')";
            yield return $"INSERT INTO ord_line VALUES ({k}, 1, {k}, 'n{k}')";
        }
    }

    Diagnostic[] Warnings(string sql) => provider.Language.Check(new CheckParams
    {
        DocId = "judge", Text = sql, Dialect = provider.Dialect, ProfileId = snapshot.ProfileId, Database = snapshot.Database, Schema = login,
    }, new FakeSchema(snapshot, snapshot.Database), CancellationToken.None) is { Ready: true } r ? r.Diagnostics : throw new InvalidOperationException("the schema is not ready");

    /// <summary>The engine's refusal of a statement; null when it runs.</summary>
    string? Refusal(string sql)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 20;
            using var r = cmd.ExecuteReader();
            do while (r.Read()) { } while (r.NextResult());
            return Raised();
        }
        catch (Exception e) when (e is DbException or InvalidOperationException or InvalidCastException or NotSupportedException or FormatException or OverflowException)
        {
            if (connection.State != System.Data.ConnectionState.Open) throw new InvalidOperationException($"the connection broke on: {sql}", e);
            return e.Message.Split('\n')[0];
        }
    }

    static string Show(Diagnostic d) => $"{d.Code}: {d.Message}";

    /// <param name="next">A statement and the mistake seeded in it (null: none).</param>
    public void Judge(string engine, int count, Func<(string Sql, string? Mistake)> next, Action<string> log, double atLeast = 0)
    {
        var (ran, refused, reported) = (0, 0, 0);
        var wrong = new List<string>();
        var seeded = new SortedDictionary<string, (int Refused, int Reported)>(StringComparer.Ordinal);
        var silent = new Dictionary<string, (int Count, string Sql)>();
        var fixes = (Offered: 0, Ran: 0);
        for (var i = 0; i < count; i++)
        {
            var (sql, mistake) = next();
            var why = Refusal(sql);
            var found = Warnings(sql);
            if (why == null)
            {
                ran++;
                if (found.Length > 0) wrong.Add($"{Show(found[0])}\n    {sql}");
                continue;
            }
            refused++;
            if (found.Length > 0) reported++;
            else { var k = Reason(why); silent[k] = (silent.GetValueOrDefault(k).Count + 1, silent.GetValueOrDefault(k).Sql is { } s && s.Length <= sql.Length ? s : sql); }
            if (mistake == null) continue;
            var (a, b) = seeded.GetValueOrDefault(mistake);
            seeded[mistake] = (a + 1, b + (found.Length > 0 ? 1 : 0));
            // A quick fix of the one mistake makes the statement run.
            if (found is [{ Fixes: { } offered }])
            {
                fixes.Offered++;
                if (offered.Any(f => Refusal(Apply(sql, f)) == null)) fixes.Ran++;
            }
        }
        log($"{engine}: {count} statements; {ran} ran, {wrong.Count} of them with a warning; {refused} refused, {reported} of them reported; a fix made {fixes.Ran} of {fixes.Offered} run");
        foreach (var (mistake, (a, b)) in seeded) log($"   {mistake}: {b} of {a} reported");
        foreach (var (why, (n, sql)) in silent.OrderByDescending(x => x.Value.Count).Take(14)) log($"   silent {n} × {why}   ‹{sql}›");
        foreach (var w in wrong.OrderBy(w => w.Length).Take(12)) log("   WRONG " + w);
        Assert.True(wrong.Count == 0, $"{engine}: {wrong.Count} of {ran} statements that run have a warning:\n{string.Join("\n", wrong.OrderBy(w => w.Length).Take(12))}");
        Assert.True(ran > count / 5, $"{engine}: only {ran} of {count} ran");
        var (all, caught) = (seeded.Values.Sum(x => x.Refused), seeded.Values.Sum(x => x.Reported));
        if (atLeast > 0) Assert.True(caught >= all * atLeast, $"{engine}: {caught} of {all} seeded mistakes reported");
    }

    /// <summary>The message without its names and numbers, so that like ones count together.</summary>
    static string Reason(string why) => string.Join(' ', why.Split(' ').Where(w => !w.Any(c => char.IsDigit(c) || c is '"' or '\'' or '`' or '.' or '_')).Take(12));

    internal static string Apply(string text, QuickFix fix)
    {
        foreach (var e in fix.Edits.OrderByDescending(e => e.Offset)) text = text[..e.Offset] + e.Text + text[(e.Offset + e.Length)..];
        return text;
    }
}

/// <summary>
/// Random statements in the shapes people write (joins with keys, subqueries, CTEs, grouped queries, UPDATE, DELETE, INSERT …
/// SELECT), every name of which resolves — and, when asked, one seeded mistake. Nothing is changed by running them: each
/// DML statement's condition is false.
/// </summary>
internal sealed class RandomQuery(Random r, string engine)
{
    /// <summary>The database of the ClickHouse run (a schema there is a database).</summary>
    public const string LiveCheckIntegrationDatabase = "q_livecheck";

    sealed record Table(string Name, string[] Columns, string[] Key, bool View = false);
    sealed record Source(string Label, string[] Columns, Table? Of);

    static readonly Table Emp = new("emp", ["id", "name", "mgr"], ["id"]), Dept = new("dept", ["id", "title", "head"], ["id"]), Nv = new("nv", ["id", "name"], [], true),
        Ord = new("ord", ["id", "emp_id", "dept_id", "amount", "state"], ["id"]), Line = new("ord_line", ["ord_id", "line_no", "amount", "note"], ["ord_id", "line_no"]);

    /// <summary>The joins the keys give.</summary>
    static readonly (Table From, string Column, Table To, string Key)[] Links = [(Ord, "emp_id", Emp, "id"), (Line, "ord_id", Ord, "id"), (Emp, "mgr", Emp, "id"), (Dept, "head", Emp, "id"), (Ord, "dept_id", Dept, "id"), (Nv, "id", Emp, "id")];

    static readonly HashSet<string> Texts = ["name", "title", "state", "note", "label"];

    bool Pg => engine is "pg" or "crdb";
    bool My => engine is "mysql" or "mariadb" or "tidb";
    bool Lite => engine == "sqlite";
    bool Duck => engine == "duckdb";
    bool Ora => engine == "oracle";
    bool Ms => engine == "mssql";

    bool P(double p) => r.NextDouble() < p;
    T Pick<T>(params T[] items) => items[r.Next(items.Length)];

    string? _ask, _mistake;
    readonly List<(string Name, string[] Columns)> _ctes = [];

    bool Seed(string mistake)
    {
        if (_ask != mistake || _mistake != null || !P(0.6)) return false;
        _mistake = mistake;
        return true;
    }

    public (string Sql, string? Mistake) Next(double mistakes)
    {
        while (true)
        {
            _ask = P(mistakes) ? Pick("wrong column", "wrong column", "wrong table", "wrong alias", "ambiguous", "not grouped", "qualified set") : null;
            _mistake = null;
            _ctes.Clear();
            var sql = Statement();
            if (_ask == null || _mistake != null) return (sql, _mistake);
        }
    }

    string Statement()
    {
        if (P(0.16) || _ask == "qualified set") return Change();
        if (P(0.14)) return Form();
        var with = "";
        if (P(0.25))
        {
            var (body, columns) = Query([], 1);
            var name = Pick("x", "recent", "emp2");
            if (P(0.3) && !columns.Contains("*")) { columns = [.. columns.Select((_, i) => "k" + i)]; with = $"WITH {name} ({string.Join(", ", columns)}) AS ({body}) "; }
            else with = $"WITH {name} AS ({body}) ";
            _ctes.Add((name, columns));
        }
        return with + Query([], 0).Sql;
    }

    string Change()
    {
        var t = Pick(Emp, Ord, Dept, Line);
        var plain = t.Columns.Where(c => !t.Key.Contains(c)).ToArray();
        var c = Pick(plain);
        var scope = new List<Source> { new(t.Name, t.Columns, t) };
        switch (r.Next(_ask == "qualified set" ? 1 : 4))
        {
            case 0:
                var target = Seed("wrong column") ? c + "x" : Seed("qualified set") ? $"{t.Name}.{c}" : c;
                return $"UPDATE {TableName(t)} SET {target} = {Column(scope, Texts.Contains(c))} WHERE 1 = 0 AND {Condition(scope, 1)}";
            case 1: return $"DELETE FROM {TableName(t)} WHERE 1 = 0 AND {Condition(scope, 1)}";
            case 2 when !Lite && !My || Lite:
                var (sql, columns) = Query([], 1, only: t);
                return $"INSERT INTO {TableName(t)} ({string.Join(", ", columns.Select(x => Seed("wrong column") ? x + "x" : x))}) {sql} {(sql.Contains(" WHERE ", StringComparison.Ordinal) ? "AND" : "WHERE")} 1 = 0";
            default:
                if (Pg || Duck || Lite) return $"UPDATE {t.Name} SET {c} = {(Texts.Contains(c) ? "'x'" : "0")} FROM emp e WHERE 1 = 0 AND e.id = {t.Name}.{t.Key[0]}{(Seed("wrong alias") ? " AND q.id = 1" : "")}";
                if (Ms) return $"UPDATE y SET y.{c} = {(Texts.Contains(c) ? "e.name" : "e.id")} FROM {t.Name} y JOIN emp e ON e.id = y.{t.Key[0]} WHERE 1 = 0{(Seed("ambiguous") && t == Emp ? " AND name = 'x'" : "")}";
                return $"DELETE FROM {t.Name} WHERE 1 = 0";
        }
    }

    /// <summary>
    /// The forms the review of 2026-12-16 found wrong warnings in, none of which this test wrote before: subqueries of an upsert and of
    /// RETURNING, USING without a table behind it, names before USING, a package's function, the engines' own tables.
    /// </summary>
    string Form()
    {
        var upsert = $"INSERT INTO ord (id, emp_id, amount, state) SELECT e.id, e.id, 1, 'x' FROM emp e WHERE 1 = 0";
        var row = new List<Source> { new("ord", Ord.Columns, Ord) };
        string Inner(string outer) => $"(SELECT max(z.{Pick(Emp.Columns)}) FROM {TableName(Emp)} z WHERE (z.id = {outer} AND {Condition([new("z", Emp.Columns, Emp)], 2)}))";
        switch (r.Next(6))
        {
            case 0 when Pg || Duck || Lite:
                return $"{upsert} ON CONFLICT (id) DO UPDATE SET state = {Inner(Pick("ord.emp_id", "excluded.emp_id"))}{(P(0.5) ? $" WHERE ord.amount > 0 AND EXISTS (SELECT 1 FROM emp z WHERE z.id = {Pick("ord.emp_id", "excluded.id")})" : "")}"
                    + (P(0.4) && !Duck ? $" RETURNING id, {Inner("ord.emp_id")} AS label" : "");
            case 0 when My: return $"{upsert} ON DUPLICATE KEY UPDATE state = {Inner("ord.emp_id")}";
            case 1 when Pg || Duck || Lite:
                return $"UPDATE ord SET amount = 0 FROM emp e WHERE 1 = 0 AND (e.id = ord.emp_id AND {Condition(row, 2)}) RETURNING {(Pg ? "ord.id, ord.amount, name" : "id, amount, state")}";
            case 1 when My: return $"DELETE FROM {Pick("a", "a, b")} USING ord {Pick("a", "AS a")} JOIN emp b ON (b.id = a.emp_id) WHERE 1 = 0 AND {Condition([new("a", Ord.Columns, Ord)], 2)}";
            case 2 when My: return $"SELECT convert({Column(row, true)} USING utf8mb4) AS label, char(77 USING utf8mb4) FROM ord";
            case 2 when Ora: return $"SELECT {Column(row)}, DBMS_UTILITY.GET_TIME AS v, translate({Column(row, true)} USING NCHAR_CS) FROM ord ORDER BY DBMS_RANDOM.VALUE";
            case 3:
                var own = (Ms ? ["dbo.sysobjects", "sysobjects", "dbo.syscolumns", "dbo.sysindexes", "sys.objects", "INFORMATION_SCHEMA.TABLES"]
                    : Ora ? ["dual", "tabs", "cat", "dict", "seq", "cols", "tab", "user_tables", "all_objects", "recyclebin", "global_name"]
                    : Pg ? ["pg_class", "pg_catalog.pg_tables", "information_schema.tables", "pg_indexes"] : My ? ["information_schema.tables", "information_schema.COLUMNS"]
                    : Lite ? ["sqlite_master", "sqlite_schema", "pragma_table_info('emp')"] : Duck ? ["duckdb_tables()", "information_schema.tables", "sqlite_master", "pg_class"] : (string[])["system.tables", "system.one", "information_schema.tables", "numbers(3)"]);
                return $"SELECT count(*) FROM {own[r.Next(own.Length)]}{(P(0.5) ? $" s, ord WHERE {Condition(row, 2)}" : "")}";
            case 4 when engine == "clickhouse": return $"SELECT name, {Pick("id", "title", "head")} FROM emp {Pick("", "ANY LEFT ", "INNER ")}JOIN dept USING id{(P(0.5) ? " WHERE mgr > 1" : "")}";
            default: return $"SELECT {(P(0.3) ? "*" : $"id, {Pick("name", "title", "mgr", "head")}")} FROM emp {Pick("JOIN", "LEFT JOIN")} dept USING (id) WHERE {Condition([new("emp", ["name", "mgr"], Emp), new("dept", ["title", "head"], Dept)], 2)}";
        }
    }

    string TableName(Table t) => Seed("wrong table") ? t.Name + Pick("s", "x") : P(0.08) && !My ? $"{(Ora ? "QUERITHM_APP" : Ms ? "dbo" : Pg ? "public" : engine == "clickhouse" ? LiveCheckIntegrationDatabase : "main")}.{t.Name}" : t.Name;

    string Label(Source s) => Seed("wrong alias") ? s.Label + "q" : s.Label;

    /// <summary>A column of the sources, bare only where one source has it.</summary>
    string Column(List<Source> scope, bool? text = null, string? without = null)
    {
        var all = scope.SelectMany(s => s.Columns.Select(c => (s, c))).Where(x => x.c != "*" && (text == null || Texts.Contains(x.c) == text) && x.c != without).ToList();
        if (all.Count == 0) return text == true ? "'x'" : "1";
        var (s, c) = all[r.Next(all.Count)];
        return Reference(scope, s, c);
    }

    string Reference(List<Source> scope, Source s, string c)
    {
        if (Seed("wrong column")) return $"{(P(0.7) ? s.Label + "." : "")}{c}{Pick("x", "_", "s")}";
        var shared = scope.Count(x => x.Columns.Contains(c)) > 1;
        if (shared && Seed("ambiguous")) return c;
        return !shared && P(0.35) ? c : $"{Label(s)}.{c}";
    }

    string Condition(List<Source> scope, int depth)
    {
        // Brackets around an AND, as every ORM writes them.
        if (depth < 3 && P(0.12)) return $"({Condition(scope, 2)} AND {Condition(scope, 3)}{(P(0.3) ? $" AND ({Condition(scope, 3)})" : "")})";
        switch (r.Next(depth < 2 ? 9 : 6))
        {
            case 0: return $"{Column(scope, true)} {Pick("=", "<>", "LIKE")} {Pick("'x'", "'s1'")}";
            case 1: return $"{Column(scope, false)} IS NOT NULL";
            case 2: return $"({Column(scope, false)} > 1 OR {Column(scope, false)} = {Column(scope, false)})";
            case 3: return $"{Column(scope, false)} IN (1, 101, {Column(scope, false)})";
            case 4: return $"{Pick("upper", "lower")}({Column(scope, true)}) = 'X'";
            case 5: return $"{Column(scope, false)} BETWEEN 1 AND 100 + {Column(scope, false)}";
            case 6:
            {
                var t = Pick(Emp, Ord, Dept);
                var inner = new List<Source> { new(t.Name, t.Columns, t) };
                return $"{Column(scope, false)} IN (SELECT {Reference(inner, inner[0], t.Key[0])} FROM {TableName(t)}{(P(0.5) ? $" WHERE {Condition(inner, depth + 1)}" : "")})";
            }
            default:
            {
                // Correlated: the inner query names an outer source.
                var t = Pick(Emp, Ord, Line);
                var inner = new Source("z", t.Columns, t);
                var outer = scope.Where(s => s.Label != "z" && s.Columns.Any(c => !Texts.Contains(c) && c != "*")).ToList();
                if (outer.Count == 0) return "1 = 1";
                var o = outer[r.Next(outer.Count)];
                return $"{(P(0.3) ? "NOT " : "")}EXISTS (SELECT {(P(0.5) ? "1" : "z." + t.Key[0])} FROM {TableName(t)} z WHERE z.{t.Key[0]} = {Label(o)}.{Pick([.. o.Columns.Where(c => !Texts.Contains(c) && c != "*")])})";
            }
        }
    }

    (string Sql, string[] Columns) Query(List<Source> outer, int depth, Table? only = null)
    {
        var scope = new List<Source>();
        var from = new StringBuilder();
        var first = only ?? Pick(Emp, Emp, Ord, Ord, Dept, Line, Nv);
        from.Append(Item(scope, first, depth, "a", only != null));
        if (only == null)
            for (var n = r.Next(3); n > 0; n--)
            {
                var links = scope.SelectMany(s => Links.Where(l => l.From == s.Of || l.To == s.Of).Select(l => (s, l))).ToList();
                if (links.Count == 0) break;
                var (near, link) = links[r.Next(links.Count)];
                var forward = link.From == near.Of;
                var item = Item(scope, forward ? link.To : link.From, depth, Pick("b", "c", "d") + scope.Count, false);
                var far = scope[^1];
                string Side(Source s, bool from) => $"{Label(s)}.{(s.Of == null ? Pick([.. s.Columns.Where(c => !Texts.Contains(c) && c != "*").DefaultIfEmpty(s.Columns[0])]) : from ? link.Column : link.Key)}";
                var on = $"{(forward ? $"{Side(near, true)} = {Side(far, false)}" : $"{Side(far, true)} = {Side(near, false)}")}{(P(0.2) ? $" AND {Column(scope, false)} > 0" : "")}";
                from.Append($" {Pick("JOIN", "JOIN", "LEFT JOIN", "INNER JOIN")} {item} ON {(P(0.15) ? $"({on})" : P(0.1) ? $"(({on}))" : on)}");
            }
        if (only == null && (P(0.35) || _ask == "not grouped")) return Grouped(scope, from.ToString(), depth);
        var items = new List<string>();
        var columns = new List<string>();
        if (only != null) { foreach (var c in only.Columns) { items.Add(Reference(scope, scope[0], c)); columns.Add(c); } }
        else if (P(0.1) && depth == 0) { items.Add(P(0.5) ? "*" : $"{Label(scope[0])}.*"); columns.Add("*"); }
        else
            for (var n = r.Next(1, 5); n > 0; n--)
            {
                var text = P(0.5);
                var name = $"{Pick("label", "total", "v")}{columns.Count}";
                if (P(0.3)) { items.Add($"{(text ? $"upper({Column(scope, true)})" : $"coalesce({Column(scope, false)}, 0) + 1")} AS {name}"); columns.Add(name); continue; }
                var s = scope[r.Next(scope.Count)];
                var c = s.Columns[r.Next(s.Columns.Length)];
                if (c == "*" || columns.Contains(c)) { items.Add($"1 AS {name}"); columns.Add(name); }
                else { items.Add(Reference(scope, s, c)); columns.Add(c); }
            }
        var sql = $"SELECT {(P(0.05) && only == null ? "DISTINCT " : "")}{string.Join(", ", items)} FROM {from}";
        if (P(0.5)) sql += $" WHERE {Condition(scope, depth)}{(P(0.3) ? $" AND {Condition(scope, depth)}" : "")}";
        else if (P(0.15) && columns.FirstOrDefault(c => c.StartsWith("total", StringComparison.Ordinal)) is { } alias && !scope.Any(s => s.Columns.Contains(alias)) && Seed("wrong column")) sql += $" WHERE {alias} > 0";
        if (depth == 0 && P(0.3) && !sql.StartsWith("SELECT DISTINCT", StringComparison.Ordinal))
            sql += $" ORDER BY {(P(0.3) ? "1" : columns is [not "*", ..] && P(0.4) ? columns[^1] : $"{scope[0].Label}.{scope[0].Columns[0]}")}{(P(0.3) ? " DESC" : "")}";
        return (sql, [.. columns]);
    }

    (string, string[]) Grouped(List<Source> scope, string from, int depth)
    {
        var all = scope.SelectMany(s => s.Columns.Where(c => c != "*").Select(c => (s, c))).ToList();
        var by = new List<(Source S, string C)>();
        for (var n = r.Next(0, 3); n > 0; n--) { var x = all[r.Next(all.Count)]; if (!by.Contains(x)) by.Add(x); }
        var items = new List<string>();
        var columns = new List<string>();
        var groups = new List<string>();
        string Name(string prefix) { var n = prefix + columns.Count; columns.Add(n); return n; }
        foreach (var (s, c) in by)
        {
            var text = Texts.Contains(c);
            if (text && P(0.2))
            {
                // Grouped by an expression: the same one in the select list.
                var e = $"upper({s.Label}.{c})";
                items.Add($"{e} AS {Name("g")}");
                groups.Add((Pg || My || Duck || Lite) && P(0.5) ? (P(0.5) ? columns[^1] : items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)) : e);
                continue;
            }
            var shown = P(0.85);
            if (shown) { items.Add($"{Reference(scope, s, c)} AS {Name("g")}"); }
            groups.Add(shown && (Pg || My || Duck || Lite) && P(0.15) ? items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : Reference(scope, s, c));
        }
        // The other columns of a table whose key is grouped, where the engine knows they follow from it.
        if ((Pg || engine is "mysql" or "tidb" || Lite) && by.Where(b => b.S.Of is { View: false } t && t.Key.All(k => by.Contains((b.S, k)))).Select(b => b.S).FirstOrDefault() is { } whole && P(0.5))
            items.Add($"{whole.Label}.{Pick(whole.Columns)} AS {Name("w")}");
        if (all.Where(x => !by.Contains(x)).ToList() is { Count: > 0 } free && Seed("not grouped")) { var (s, c) = free[r.Next(free.Count)]; items.Add($"{s.Label}.{c} AS {Name("f")}"); }
        for (var n = r.Next(items.Count == 0 || by.Count == 0 ? 1 : 0, 3); n > 0; n--)
            items.Add($"{Pick("count(*)", $"sum({Column(scope, false)})", $"max({Column(scope)})", $"min({Column(scope)})", $"count(DISTINCT {Column(scope)})", $"sum({Column(scope, false)} + {Column(scope, false)})", $"max({Column(scope, false)}) - min({Column(scope, false)})")} AS {Name("n")}");
        // MySQL: a column the conditions hold to one value needs no GROUP BY, however they are bracketed.
        var held = "";
        if (engine is "mysql" or "tidb" && P(0.3) && all.Where(x => !by.Contains(x) && x.s.Of is { View: false }).ToList() is { Count: > 0 } others)
        {
            var (s, c) = others[r.Next(others.Count)];
            var value = Texts.Contains(c) ? "'x'" : "1";
            items.Add($"{s.Label}.{c} AS {Name("h")}");
            held = $" WHERE {Pick($"({s.Label}.{c} = {value} AND {Condition(scope, 3)})", $"{s.Label}.{c} IN ({value})", $"(({value} = {s.Label}.{c})) AND {Condition(scope, 3)}")}";
        }
        var sql = $"SELECT {string.Join(", ", items)} FROM {from}{held}";
        if (held.Length == 0 && P(0.4)) sql += $" WHERE {Condition(scope, depth)}";
        if (groups.Count > 0) sql += P(0.12) && !Lite ? My || engine == "clickhouse" ? $" GROUP BY {string.Join(", ", groups)} WITH ROLLUP" : $" GROUP BY ROLLUP ({string.Join(", ", groups)})" : $" GROUP BY {string.Join(", ", groups)}";
        if (P(0.25)) sql += $" HAVING {(P(0.5) || by.Count == 0 ? "count(*) > 0" : $"{by[0].S.Label}.{by[0].C} IS NOT NULL")}";
        if (depth == 0 && P(0.4)) sql += $" ORDER BY {(P(0.4) ? "count(*)" : P(0.5) || by.Count == 0 ? columns[^1] : $"{by[0].S.Label}.{by[0].C}")}";
        return (sql, [.. columns]);
    }

    string Item(List<Source> scope, Table t, int depth, string alias, bool plain)
    {
        if (!plain && _ctes.Count > 0 && P(0.35) && !_ctes[0].Columns.Contains("*"))
        {
            scope.Add(new Source(alias, _ctes[0].Columns, null));
            return $"{_ctes[0].Name} {alias}";
        }
        if (!plain && depth < 2 && P(0.15))
        {
            var (sql, columns) = Query([], depth + 1);
            if (!columns.Contains("*") && columns.Distinct().Count() == columns.Length)
            {
                scope.Add(new Source(alias, columns, null));
                return $"({sql}) {alias}";
            }
        }
        if (P(0.25) && !scope.Exists(s => s.Label == t.Name)) { scope.Add(new Source(t.Name, t.Columns, t)); return TableName(t); }
        scope.Add(new Source(alias, t.Columns, t));
        return $"{TableName(t)} {(Ora || P(0.6) ? "" : "AS ")}{alias}";
    }
}
