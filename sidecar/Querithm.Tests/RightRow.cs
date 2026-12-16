using System.Data.Common;
using System.Globalization;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;

namespace Querithm.Tests;

/// <summary>
/// "The right row": whether a result the grid would let the user edit shows, in every cell it would write, the value of the
/// row its key names. The tables are small and every text cell names its own table, column and row, so a cell of another row
/// is seen at once. One statement is decided exactly as a run decides it: the provider's shape refusal, its column
/// origins on the driver's real result columns, then <see cref="EditabilityAnalyzer"/> (completion Phase 2 slice 1c).
/// </summary>
internal sealed class RightRow(IDbProvider provider, DbConnection connection, SchemaSnapshot snapshot)
{
    public DbConnection Connection => connection;

    /// <summary>emp (id, name, mgr) and dept (id, title, head): the setup, portable but for the column types.</summary>
    public static IEnumerable<string> Setup(string text, string emp = "emp", string dept = "dept", int first = 101)
    {
        yield return $"CREATE TABLE {emp} (id INTEGER NOT NULL PRIMARY KEY, name {text} NOT NULL, mgr INTEGER)";
        for (var k = 0; k < 5; k++) yield return $"INSERT INTO {emp} VALUES ({first + k}, '{emp}.name.{first + k}', {(k == 0 ? "NULL" : (first + (k * 7 + 1) % k).ToString(CultureInfo.InvariantCulture))})";
        if (dept.Length == 0) yield break;
        yield return $"CREATE TABLE {dept} (id INTEGER NOT NULL PRIMARY KEY, title {text} NOT NULL, head INTEGER)";
        // Two departments share their numbers with employees, so that a join on id alone finds rows.
        for (var k = 0; k < 3; k++) yield return $"INSERT INTO {dept} VALUES ({(k < 2 ? first + k : first + 100 + k)}, '{dept}.title.{k}', {first + k + 1})";
    }

    readonly Dictionary<long, Dictionary<string, Dictionary<string, string?>>> _truth = [];

    static string? Show(object? v) => v is null or DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture)?.TrimEnd();

    List<object?[]> Rows(string sql, out IReadOnlyList<DbColumn> columns, int limit = 150)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 20;
        using var r = cmd.ExecuteReader();
        columns = r.FieldCount == 0 ? [] : r.GetColumnSchema();
        var rows = new List<object?[]>();
        while (rows.Count < limit && r.Read()) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetValue(i)).ToArray());
        return rows;
    }

    /// <summary>The table as it is: key → column → value.</summary>
    Dictionary<string, Dictionary<string, string?>> Truth(ResultEditInfo edit)
    {
        if (_truth.TryGetValue(edit.ObjectId!.Value, out var known)) return known;
        var q = provider.DataEdit!;
        var rows = Rows($"SELECT * FROM {q.Quote(edit.Schema!)}.{q.Quote(edit.Table!)}", out var columns);
        var key = columns.Select((c, i) => (c, i)).Single(x => x.c.ColumnName == edit.KeyColumns!.Single()).i;
        return _truth[edit.ObjectId.Value] = rows.ToDictionary(r => Show(r[key])!, r => columns.Select((c, i) => (c.ColumnName, Value: Show(r[i]))).ToDictionary(x => x.ColumnName, x => x.Value));
    }

    /// <summary>The result's column names as the driver gives them, or the error.</summary>
    public string Names(string sql)
    {
        try { Rows(sql, out var columns); return string.Join(',', columns.Select(c => c.ColumnName)); }
        catch (DbException e) { return e.Message; }
    }

    public sealed record Verdict(bool Ran, bool Editable, string? Wrong, string? Reason);

    /// <summary>Runs <paramref name="sql"/> and checks every row it shows; a statement the server refuses tells nothing.</summary>
    public Verdict Check(string sql)
    {
        List<object?[]> rows;
        IReadOnlyList<DbColumn> columns;
        string? scope;
        try
        {
            rows = Rows(sql, out columns);
            scope = provider.OriginScope(connection);
        }
        catch (Exception e) when (e is DbException or InvalidOperationException or InvalidCastException or NotSupportedException or FormatException or OverflowException)
        {
            // A statement that ends the connection ends the check: what follows would only be counted as refused.
            if (connection.State != System.Data.ConnectionState.Open) throw new InvalidOperationException($"the connection broke on: {sql}", e);
            return new Verdict(false, false, null, e.Message);
        }
        if (columns.Count == 0) return new Verdict(false, false, null, "no result");
        if (provider.ResultEditRefusal(sql, 0, snapshot) is { } refused) return new Verdict(true, false, null, refused);
        var traced = provider.ResultOrigins(columns, sql, 0, snapshot, scope);
        var shown = columns.Select((c, i) => new ResultColumn { Name = c.ColumnName, TypeName = "x", ArrowType = "utf8", Ordinal = i }).ToArray();
        var edit = EditabilityAnalyzer.Analyze(provider.DataEdit!, shown, traced.Columns, snapshot, _ => [], traced.Why, traced.Stale);
        if (!edit.Editable) return new Verdict(true, false, null, edit.Reason);
        var truth = Truth(edit);
        foreach (var row in rows)
        {
            var key = Show(row[edit.KeyOrdinals!.Single()]);
            if (key == null) continue; // no key, no write
            if (!truth.TryGetValue(key, out var real)) return new Verdict(true, true, $"key {key} is no row of {edit.Schema}.{edit.Table}", null);
            foreach (var c in edit.Columns!)
                if (c.Column != null && Show(row[c.Ordinal]) is var cell && cell != real[c.Column])
                    return new Verdict(true, true, $"column {c.Ordinal} is edited as {edit.Table}.{c.Column} of row {key} ({real[c.Column] ?? "NULL"}) but shows {cell ?? "NULL"}", null);
        }
        return new Verdict(true, true, null, null);
    }

    /// <summary>
    /// Checks <paramref name="count"/> statements of <paramref name="seed"/>: none may be wrong, and enough must run and be
    /// editable for that to mean something.
    /// </summary>
    public void CheckRandom(string engine, int seed, int count, int editable, Action<string>? log = null)
    {
        var generator = new RandomSelect(new Random(seed), engine);
        var (ran, edited) = (0, 0);
        var wrong = new List<string>();
        var refusals = new Dictionary<string, int>();
        for (var i = 0; i < count; i++)
        {
            var sql = generator.Next();
            var v = Check(sql);
            if (v.Ran) ran++;
            else if (v.Reason is { } why) { var k = why.Split('\n')[0]; refusals[k] = refusals.GetValueOrDefault(k) + 1; }
            if (v.Editable) edited++;
            if (v.Wrong != null) wrong.Add($"{v.Wrong}\n    {sql}");
        }
        log?.Invoke($"{engine}: {count} statements, {ran} ran, {edited} editable, {wrong.Count} wrong");
        foreach (var (why, n) in refusals.OrderByDescending(x => x.Value).Take(12)) log?.Invoke($"   {n} × {why}");
        Assert.True(wrong.Count == 0, $"{engine}, seed {seed}: {wrong.Count} of {edited} editable results write another row than the one shown:\n{string.Join("\n", wrong.OrderBy(w => w.Length).Take(12))}");
        Assert.True(ran > count / 4 && edited >= editable, $"{engine}: only {ran} of {count} statements ran and {edited} were editable, so the check says little");
    }
}

/// <summary>
/// Random SELECTs over emp, dept and the view nv (an emp self-join), in a dialect's own forms, leaning towards what could show
/// one row under another row's key: self-joins, derived tables, CTEs (named like the tables, forward and recursive), lateral
/// queries, renamed and unqualified columns, quoted names, views, comma lists after joins.
/// </summary>
internal sealed class RandomSelect(Random r, string engine)
{
    sealed record Source(string Alias, string[] Columns);

    static readonly string[] Emp = ["id", "name", "mgr"], Dept = ["id", "title", "head"], View = ["id", "name"];
    // Words that are no reserved word somewhere, so that a reader may take them for a keyword.
    static readonly string[] Aliases = ["a", "b", "c", "e", "m", "d", "v", "x", "emp", "dept", "nv", "last", "first", "value", "type", "e2"];
    static readonly string[] Names = ["id", "name", "mgr", "x", "last", "first", "boss", "value", "k", "level_", "data"];

    readonly List<(string Name, string[] Columns, int Cost)> _ctes = [];
    /// <summary>How many times a base table may still be read: a comma list multiplies, and five rows to the fourth are read in no time.</summary>
    int _budget;
    const int Most = 4;

    bool Pg => engine is "pg" or "crdb";
    bool My => engine is "mysql" or "mariadb" or "tidb";
    bool Lite => engine == "sqlite";
    bool Duck => engine == "duckdb";
    bool Ora => engine == "oracle";
    bool Ms => engine == "mssql";
    /// <summary>MariaDB 11.8.9 ends with a segmentation fault on some CTEs that read another (two columns of one name, read twice): there a CTE reads tables alone.</summary>
    bool Fragile => engine == "mariadb";

    bool P(double p) => r.NextDouble() < p;
    T Pick<T>(params T[] items) => items[r.Next(items.Length)];

    string Quote(string name) => My ? $"`{name}`" : Ms ? $"[{name}]" : Ora ? $"\"{name.ToUpperInvariant()}\"" : $"\"{name}\"";
    string Name(string name) => P(0.08) ? Quote(name) : name;

    public string Next()
    {
        _ctes.Clear();
        _budget = Most;
        var with = "";
        if (P(0.3))
        {
            var n = r.Next(1, 4);
            var names = Enumerable.Range(0, n).Select(_ => Fragile ? Pick("x", "y", "q") : Pick("emp", "x", "y", "dept", "nv", "q", "emp2")).Distinct().ToList();
            var defs = new List<string>();
            foreach (var name in names)
            {
                // Sometimes it reads a later one of the list: only SQLite and PostgreSQL's WITH RECURSIVE see it.
                _budget = 2;
                var forward = P(0.15) ? names[^1] : null;
                var (body, columns) = forward != null && forward != name ? ($"SELECT * FROM {forward}", Emp) : Query(2);
                defs.Add($"{name} AS ({body})");
                _ctes.Add((name, columns, forward != null ? 2 : Math.Max(1, 2 - _budget)));
            }
            _budget = Most;
            with = $"WITH {((Pg || My || Lite || Duck) && P(0.2) ? "RECURSIVE " : "")}{string.Join(", ", defs)} ";
        }
        return with + Query(0).Sql;
    }

    (string Sql, string[] Columns) Query(int depth)
    {
        var sources = new List<Source>();
        var from = From(sources, depth, depth == 0 ? r.Next(1, 4) : r.Next(1, 3));
        var items = new List<string>();
        var columns = new List<string>();
        var distinct = P(0.04) ? "DISTINCT " : Ms && P(0.1) ? "TOP (50) " : "";
        if (P(0.12)) { items.Add("*"); foreach (var s in sources) columns.AddRange(s.Columns); }
        else
        {
            // A key first, more often than not: without one nothing is editable.
            if (P(0.75)) { var s = sources[r.Next(sources.Count)]; if (s.Columns.Contains("id")) { items.Add(Column(s, "id")); columns.Add("id"); } }
            for (var n = r.Next(1, 4); n > 0; n--)
            {
                var s = sources[r.Next(sources.Count)];
                if (P(0.15)) { items.Add($"{Qualifier(s)}.*"); columns.AddRange(s.Columns); continue; }
                var c = s.Columns.Length == 0 ? "id" : s.Columns[r.Next(s.Columns.Length)];
                var e = Expression(s, c, depth, out var computed);
                var alias = computed || P(0.3) ? Pick(Names) : null;
                if (alias != null && Ms && P(0.2)) { items.Add($"{alias} = {e}"); columns.Add(alias); continue; }
                if (alias != null && Pg && P(0.04)) { items.Add($"{e} AS {Pick("select", "from", "join", "union")}"); columns.Add("select"); continue; }
                items.Add(alias == null ? e : $"{e}{(P(0.7) || Duck || Pg || Ms ? " AS" : "")} {Name(alias)}");
                columns.Add(alias ?? c);
            }
        }
        var sql = new StringBuilder("SELECT ").Append(distinct).AppendJoin(", ", items).Append(" FROM ").Append(from);
        var where = P(0.25);
        if (where) { var s = sources[r.Next(sources.Count)]; sql.Append($" WHERE {Qualifier(s)}.{Pick(s.Columns.Length > 0 ? s.Columns : ["id"])} IS NOT NULL"); }
        if (P(0.04)) sql.Append(where ? " AND" : " WHERE").Append(" 1 IN (SELECT 1 FROM emp)");
        if (depth == 0 && P(0.2)) sql.Append($" ORDER BY {r.Next(1, 2)}");
        return (sql.ToString(), [.. columns]);
    }

    string Qualifier(Source s) => Lite && P(0.06) ? $"'{s.Alias}'" : Name(s.Alias);

    string Column(Source s, string c) => P(0.12) ? Name(c) : $"{Qualifier(s)}.{(Lite && P(0.04) ? $"'{c}'" : Name(c))}";

    string Expression(Source s, string c, int depth, out bool computed)
    {
        var e = Column(s, c);
        computed = true;
        switch (r.Next(24))
        {
            case 0: return $"({e})";
            case 1: return $"(({e}))";
            case 2 when Pg || Duck: return $"{e}::{Pick("text", "varchar", "varchar(50)", "integer")}";
            case 3: return $"CAST({e} AS {(Ora ? "VARCHAR2(50)" : My ? "CHAR(50)" : Ms ? "varchar(50)" : "varchar(50)")})";
            case 4: return $"coalesce({e}, {e})";
            case 5: return $"CASE WHEN 1 = 1 THEN {e} ELSE {e} END";
            case 6 when depth < 2: return $"(SELECT {Pick("name", "z.name", "z.id")} FROM emp z WHERE z.id = {e}{(Ora || Ms ? "" : " LIMIT 1")})";
            case 7 when depth < 2: return $"(SELECT {e}{(Ora ? " FROM dual" : "")})";
            case 8 when Lite || Pg: return $"min({e}) OVER (PARTITION BY {e})";
            case 9 when Lite: return $"+{e}";
            default: computed = false; return e;
        }
    }

    string From(List<Source> sources, int depth, int count)
    {
        var sb = new StringBuilder(Item(sources, depth, false));
        for (var k = 1; k < count; k++)
        {
            var left = sources[r.Next(sources.Count)];
            var apply = P(0.1);
            if (P(0.25)) { sb.Append(", ").Append(Item(sources, depth, apply && !Ms && !Lite)); continue; }
            if (apply && (Ms || Ora) && depth < 2) { sb.Append(Pick(" CROSS APPLY ", " OUTER APPLY ")).Append(Lateral(sources)); continue; }
            var group = P(0.06);
            var kind = Pick("JOIN", "JOIN", "JOIN", "INNER JOIN", "LEFT JOIN", "LEFT JOIN", "RIGHT JOIN", My ? "LEFT JOIN" : "FULL JOIN", "CROSS JOIN", Ms ? "JOIN" : "NATURAL JOIN");
            if (My && P(0.05)) kind = "STRAIGHT_JOIN";
            if (Duck && P(0.06)) kind = Pick("SEMI JOIN", "ANTI JOIN", "POSITIONAL JOIN");
            var lateral = apply && !Lite && !Ms && !Ora && depth < 2 && kind is "JOIN" or "LEFT JOIN" or "CROSS JOIN";
            var item = lateral ? "LATERAL " + Lateral(sources) : Item(sources, depth, false);
            if (group && !lateral && sources.Count > 0 && kind != "NATURAL JOIN") item = $"({item} CROSS JOIN {Item(sources, depth, false)})";
            sb.Append($" {kind} {item}");
            if (kind is "CROSS JOIN" or "NATURAL JOIN" or "POSITIONAL JOIN") continue;
            var right = sources[^1];
            if (P(0.1) && !Ms) sb.Append(" USING (id)");
            else sb.Append($" ON {Condition(left, right)}");
        }
        return sb.ToString();
    }

    string Condition(Source a, Source b)
    {
        string C(Source s) => $"{Name(s.Alias)}.{Name(s.Columns.Where(x => x is "id" or "mgr" or "head").DefaultIfEmpty(s.Columns.FirstOrDefault() ?? "id").OrderBy(_ => r.Next()).First())}";
        return P(0.1) ? "1 = 1" : $"{C(a)} {Pick("=", "=", "=", "<>", "<")} {C(b)}{(P(0.15) ? " + 1" : "")}";
    }

    /// <summary>( … ) alias whose query reads the items before it.</summary>
    string Lateral(List<Source> sources)
    {
        var s = sources[r.Next(sources.Count)];
        var c = s.Columns.Length == 0 ? "id" : s.Columns[r.Next(s.Columns.Length)];
        var name = P(0.5) ? c : Pick(Names);
        var body = P(0.6) ? $"SELECT {Name(s.Alias)}.{Name(c)}{(name == c ? "" : $" AS {Name(name)}")}{(Ora ? " FROM dual" : P(0.2) ? " FROM dept" : "")}" : $"SELECT {Name(name = "name")} FROM emp z WHERE z.id = {Name(s.Alias)}.{Name(c)}";
        return $"({body}) {Alias(sources, [name])}";
    }

    string Alias(List<Source> sources, string[] columns)
    {
        var a = Pick(Aliases);
        for (var i = 0; sources.Exists(s => s.Alias == a) && i < 20; i++) a = Pick(Aliases);
        sources.Add(new Source(a, columns));
        return $"{(!Ora && P(0.4) ? "AS " : "")}{(Lite && P(0.05) ? $"'{a}'" : Name(a))}";
    }

    string Constant(List<Source> sources) => $"(SELECT 102 AS id, 'c' AS name{(Ora ? " FROM dual" : "")}) {Alias(sources, View)}";

    string Item(List<Source> sources, int depth, bool lateral)
    {
        if (lateral && depth < 2 && sources.Count > 0) return "LATERAL " + Lateral(sources);
        if (_ctes.Count > 0 && P(0.3) && !(Fragile && depth >= 2))
        {
            var (name, columns, cost) = _ctes[r.Next(_ctes.Count)];
            if (cost > _budget) return Constant(sources);
            _budget -= cost;
            return $"{name} {Alias(sources, columns)}";
        }
        if (_budget <= 0) return Constant(sources);
        _budget--;
        switch (r.Next(20))
        {
            case 0 or 1 or 2 when depth < 3:
            {
                _budget++;
                var (sql, columns) = Query(depth + 1);
                if (P(0.15) && (Pg || Duck) && columns.Length > 0) { var renamed = columns.Select((_, i) => Names[(i * 3 + depth) % Names.Length]).ToArray(); return $"({sql}) {Alias(sources, renamed)} ({string.Join(", ", renamed)})"; }
                return $"({sql}) {Alias(sources, columns)}";
            }
            case 3 when Pg || engine is "mysql" or "tidb": return $"(TABLE emp) {Alias(sources, Emp)}";
            case 4 or 5:
                _budget--; // it reads emp twice
                return $"nv {Alias(sources, View)}";
            case 6 when Lite && P(0.5): return $"'emp' {Alias(sources, Emp)}";
            case 7 when Lite && P(0.5): return $"'nv' {Alias(sources, View)}";
            case 8 when !My: return $"{(Ora ? "QUERITHM_APP" : Ms ? "dbo" : Pg ? "public" : "main")}.emp {Alias(sources, Emp)}";
            case 9 or 10 or 11 or 12:
                return $"dept {Alias(sources, Dept)}";
            case 13 or 14 when !sources.Exists(s => s.Alias == "emp"):
                sources.Add(new Source("emp", Emp));
                return "emp";
            case 15 when Ms || Ora: return $"emp_syn {Alias(sources, Emp)}";
            case 16 when Ms: return $"[emp] {Alias(sources, Emp)} WITH ({Pick("NOLOCK", "INDEX(1)", "READPAST")})";
            default: return $"emp {Alias(sources, Emp)}";
        }
    }
}
