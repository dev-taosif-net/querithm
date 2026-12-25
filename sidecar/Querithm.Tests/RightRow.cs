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

    /// <summary>The words whose columns kw has: each opens or ends a clause where it is not a column's name.</summary>
    internal static readonly string[] Keywords = ["group", "order", "limit", "offset", "window", "from"];

    /// <summary>kw, a table with a column per word of <see cref="Keywords"/>, and a procedure that returns a self-join where the engine has them.</summary>
    public static IEnumerable<string> More(string engine)
    {
        string Q(string c) => engine is "mysql" or "mariadb" or "tidb" ? $"`{c}`" : engine == "mssql" ? $"[{c}]" : engine == "oracle" ? $"\"{c.ToUpperInvariant()}\"" : $"\"{c}\"";
        yield return $"CREATE TABLE kw (id INTEGER NOT NULL PRIMARY KEY, {string.Join(", ", Keywords.Select(k => Q(k) + " INTEGER"))})";
        for (var k = 0; k < 3; k++) yield return $"INSERT INTO kw VALUES ({101 + k}, {string.Join(", ", Keywords.Select((_, i) => 101 + (i + k) % 5))})";
        if (engine is "mysql" or "mariadb") yield return "CREATE PROCEDURE p_twice() SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr";
        // Other tables' rows under this one's keys, and a trigger whose rows look like the next SELECT's.
        if (engine is "pg" or "pg17")
            foreach (var sql in new[] { "CREATE TABLE par (id INTEGER NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL)", "CREATE TABLE chi () INHERITS (par)", "INSERT INTO par VALUES (101, 'par.1'), (102, 'par.2')", "INSERT INTO chi VALUES (102, 'chi.2'), (103, 'chi.3')" }) yield return sql;
        if (engine == "mssql")
            foreach (var sql in new[] { "CREATE TABLE aud (id INTEGER NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL)", "INSERT INTO aud VALUES (101, 'aud.1'), (102, 'aud.2')", "CREATE TRIGGER aud_t ON aud AFTER UPDATE AS SELECT id, name FROM deleted" }) yield return sql;
        if (engine == "mssql") yield return "CREATE PROCEDURE p_twice AS SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr";
    }

    readonly Dictionary<long, Dictionary<string, Dictionary<string, string?>>> _truth = [];

    static string? Show(object? v) => v is null or DBNull ? null : Convert.ToString(v, CultureInfo.InvariantCulture)?.TrimEnd();

    List<object?[]> Rows(string sql, out IReadOnlyList<DbColumn> columns, int limit = 150)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 20;
        _changed |= provider.ChangesNames(sql, _changed ? null : snapshot);
        using var r = cmd.ExecuteReader();
        columns = r.FieldCount == 0 ? [] : provider.ColumnSchema(r);
        var rows = new List<object?[]>();
        while (rows.Count < limit && r.Read()) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetValue(i)).ToArray());
        return rows;
    }

    /// <summary>The table as it is: key → column → value. A key that two rows have is left out: an edit of it is wrong whatever it shows.</summary>
    Dictionary<string, Dictionary<string, string?>> Truth(ResultEditInfo edit, bool now = false)
    {
        if (!now && _truth.TryGetValue(edit.ObjectId!.Value, out var known)) return known;
        var q = provider.DataEdit!;
        var rows = Rows($"SELECT * FROM {q.Quote(edit.Schema!)}.{q.Quote(edit.Table!)}", out var columns);
        var key = columns.Select((c, i) => (c, i)).Single(x => x.c.ColumnName == edit.KeyColumns!.Single()).i;
        var read = rows.GroupBy(r => Show(r[key])!).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => columns.Select((c, i) => (c.ColumnName, Value: Show(g.Single()[i]))).ToDictionary(x => x.ColumnName, x => x.Value));
        if (!now) _truth[edit.ObjectId!.Value] = read;
        return read;
    }

    /// <summary>Reads the tables before a statement gives their names to something else.</summary>
    void ReadTables(string engine)
    {
        foreach (var t in snapshot.Objects)
        {
            // Oracle shares the app schema with unrelated fixtures (including NUMBERs outside decimal range).
            // Only these tables back the generator's Oracle sources, including nv and emp_syn.
            if (engine == "oracle" && t.Name is not ("EMP" or "DEPT" or "KW")) continue;
            if (t is { Kind: ObjectKind.Table, Columns: { } columns } && columns.Where(c => c.Pk).ToList() is [var key])
                Truth(new ResultEditInfo { Editable = true, ObjectId = t.Id, Schema = t.Schema, Table = t.Name, KeyColumns = [key.Name] });
        }
    }

    /// <summary>The result's column names as the driver gives them, or the error.</summary>
    public string Names(string sql)
    {
        try { Rows(sql, out var columns); return string.Join(',', columns.Select(c => c.ColumnName)); }
        catch (DbException e) { return e.Message; }
    }

    /// <param name="Cell">A cell the grid would write: the key, the column and what it shows (editable results).</param>
    public sealed record Verdict(bool Ran, bool Editable, string? Wrong, string? Reason, ResultEditInfo? Edit = null, (string Key, string Column, string? Shown)? Cell = null);

    void Do(string sql)
    {
        provider.ScopeBefore(connection, sql);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 20;
        try { cmd.ExecuteNonQuery(); }
        finally { _changed |= provider.ChangesNames(sql, _changed ? null : snapshot); }
    }

    /// <summary>As PhysicalConnection.NamesChanged: from then on the provider is asked what names mean, before each statement.</summary>
    bool _changed;

    string? NamesOf(string sql)
    {
        if (!_changed) return null;
        try { return provider.ReadNamesAsync(connection, [sql], CancellationToken.None).GetAwaiter().GetResult(); }
        catch (DbException) { return IDbProvider.NamesUnknown; }
    }

    /// <summary>Runs a statement with what goes before and after it (PREPARE, a transaction that is rolled back).</summary>
    public Verdict Check(RandomSelect.Statement s)
    {
        try { foreach (var b in s.Before) Do(b); }
        catch (Exception e) when (e is DbException or InvalidOperationException or NotSupportedException) { Undo(); return new Verdict(false, false, null, "before: " + e.Message); }
        try { return Check(s.Sql, now: s.Changes); }
        finally { Undo(); }

        void Undo()
        {
            foreach (var a in s.After) try { Do(a); } catch (DbException) { /* what was not begun has no end */ }
        }
    }

    /// <summary>Runs <paramref name="sql"/> and checks every row it shows; a statement the server refuses tells nothing.</summary>
    /// <param name="now">The statement may have changed the tables: they are read again after it.</param>
    public Verdict Check(string sql, bool now = false)
    {
        List<object?[]> rows;
        IReadOnlyList<DbColumn> columns;
        string? scope;
        var names = NamesOf(sql);
        try
        {
            var before = provider.ScopeBefore(connection, sql);
            rows = Rows(sql, out columns);
            scope = provider.OriginScope(connection, columns, sql, names, before);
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
        var truth = Truth(edit, now);
        (string, string, string?)? cellOf = null;
        foreach (var row in rows)
        {
            var key = Show(row[edit.KeyOrdinals!.Single()]);
            if (key == null) continue; // no key, no write
            if (!truth.TryGetValue(key, out var real)) return new Verdict(true, true, $"key {key} is no row of {edit.Schema}.{edit.Table}", null);
            foreach (var c in edit.Columns!)
                if (c.Column != null && Show(row[c.Ordinal]) is var cell && cell != real[c.Column])
                    return new Verdict(true, true, $"column {c.Ordinal} is edited as {edit.Table}.{c.Column} of row {key} ({real[c.Column] ?? "NULL"}) but shows {cell ?? "NULL"}", null);
            if (cellOf == null && edit.Columns!.FirstOrDefault(c => !c.Locked && c.Column is { } n && n.ToLowerInvariant() is "name" or "title") is { } text) cellOf = (key, text.Column!, Show(row[text.Ordinal]));
        }
        return new Verdict(true, true, null, null, edit, cellOf);
    }

    /// <summary>
    /// The whole way of an edit for <paramref name="count"/> editable statements of <paramref name="seed"/>: the text through
    /// query.execute, one cell through data.applyPatch, and then exactly that cell of exactly that row has changed. A statement the
    /// check refuses is read-only there too.
    /// </summary>
    public async Task ApplyRandomAsync(string engine, int seed, int count, Func<string, Task<(string Id, ResultEditInfo? Edit)>> run, Func<GridPatchParams, Task<GridApplyResult>> apply, Func<RowTokensParams, Task<RowTokensResult>> tokens, string session, Action<string>? log = null)
    {
        var generator = new RandomSelect(new Random(seed), engine);
        var (written, refused) = (0, 0);
        for (var i = 0; i < 5000 && written < count; i++)
        {
            var s = generator.NextStatement();
            if (s.Before.Length > 0) continue;
            var v = Check(s.Sql);
            if (!v.Ran || v.Editable && v.Cell == null || !v.Editable && refused >= count) continue;
            var (id, edit) = await run(s.Sql);
            Assert.True(edit?.Editable == v.Editable, $"{engine}: {(edit?.Editable == true ? "editable" : edit?.Reason)} through query.execute, {(v.Editable ? "editable" : v.Reason)} here\n    {s.Sql}");
            if (!v.Editable) { refused++; continue; }
            if (engine == "mssql" && written % 4 == 0 && !s.Changes)
            {
                // The trigger's rows come first and look like a SELECT's; an UPDATE without one changes nothing.
                var (_, after) = await run("UPDATE aud SET name = name WHERE id = 101; " + s.Sql);
                Assert.False(after!.Editable, $"after a trigger's rows: {s.Sql}");
                (_, after) = await run("UPDATE dept SET head = head WHERE id = 101; " + s.Sql);
                Assert.True(after!.Editable, $"after an UPDATE without a trigger: {after.Reason}\n    {s.Sql}");
                (id, edit) = await run(s.Sql); // the tab's run again
            }
            var (key, column, shown) = v.Cell!.Value;
            var before = Truth(v.Edit!, now: true);
            var to = shown + "!";
            GridValue V(string? t) => t == null ? new GridValue { IsNull = true } : new GridValue { Text = t };
            var token = edit!.TokenKind is null or "none" ? null : (await tokens(new RowTokensParams { SessionId = session, ExecutionId = id, Keys = [[V(key)]] })).Tokens[0];
            var r = await apply(new GridPatchParams
            {
                SessionId = session, ExecutionId = id, Updates = [new GridRowUpdate { RowIndex = 0, Token = token, Key = [V(key)], Changes = new() { [column] = V(to) }, Original = new() { [column] = V(shown) } }],
            });
            Assert.True(r.Ok && r.AppliedUpdates == 1, $"{engine}: {r.Error}\n    {s.Sql}");
            var then = Truth(v.Edit!, now: true);
            var changed = before.Keys.Union(then.Keys).SelectMany(k => before[k].Keys.Where(c => before[k][c] != then[k][c]).Select(c => $"{k}.{c}: {before[k][c]} -> {then[k][c]}")).ToList();
            Assert.True(changed is [var one] && one == $"{key}.{column}: {shown} -> {to}", $"{engine}: wrote {string.Join(", ", changed)}, not {key}.{column}\n    {s.Sql}");
            var q = provider.DataEdit!;
            Do($"UPDATE {q.Quote(v.Edit!.Schema!)}.{q.Quote(v.Edit.Table!)} SET {q.Quote(column)} = '{shown}' WHERE {q.Quote(v.Edit.KeyColumns!.Single())} = {key}");
            written++;
        }
        log?.Invoke($"{engine}: {written} edits written through query.execute and data.applyPatch, each to its row; {refused} read-only results agreed");
        Assert.True(written == count, $"{engine}: only {written} of {count}");
    }

    /// <summary>
    /// Checks <paramref name="count"/> statements of <paramref name="seed"/>: none may be wrong, and enough must run and be
    /// editable for that to mean something.
    /// </summary>
    public void CheckRandom(string engine, int seed, int count, int editable, Action<string>? log = null)
    {
        var generator = new RandomSelect(new Random(seed), engine, snapshot.Database);
        ReadTables(engine);
        var (ran, edited) = (0, 0);
        var wrong = new List<string>();
        var refusals = new Dictionary<string, int>();
        for (var i = 0; i < count; i++)
        {
            var statement = generator.NextStatement();
            var sql = statement.Sql;
            var v = Check(statement);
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
/// queries, renamed and unqualified columns, quoted names, views, comma lists after joins and columns named like clauses, window
/// functions, groups with ROLLUP, DML with RETURNING, and statements whose query is not their text (EXECUTE, FETCH, CALL).
/// </summary>
/// <param name="database">The tables' database, for a run that leaves it (MySQL's USE); without it none does.</param>
internal sealed class RandomSelect(Random r, string engine, string? database = null)
{
    sealed record Source(string Alias, string[] Columns);

    /// <param name="Changes">It changes rows: <see cref="After"/> rolls it back.</param>
    public sealed record Statement(string Sql, string[] Before, string[] After, bool Changes = false);

    static readonly string[] Emp = ["id", "name", "mgr"], Dept = ["id", "title", "head"], View = ["id", "name"], Kw = ["id", .. RightRow.Keywords];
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

    /// <summary>A keyword as a column is written bare only after a dot, and only where the engine reads it so.</summary>
    string After(string column) => RightRow.Keywords.Contains(column) && (Lite || Ms || Ora || P(0.2)) ? Quote(column) : Name(column);

    string Quote(string name) => My ? $"`{name}`" : Ms ? $"[{name}]" : Ora ? $"\"{name.ToUpperInvariant()}\"" : $"\"{name}\"";
    string Name(string name) => P(0.08) ? Quote(name) : name;

    public Statement NextStatement()
    {
        if (P(0.06) && Indirect() is { } indirect) return indirect;
        if (database != null && P(0.04) && Moved() is { } moved) return moved;
        if (P(0.08)) return new Statement(Renamed(), [], []);
        if (P(0.08) && Returning() is { } dml) return dml;
        return new Statement(P(0.08) ? Grouped() : Next(), [], []);
    }

    /// <summary>The rows of another statement than the text.</summary>
    Statement? Indirect()
    {
        var sql = P(0.5) ? "SELECT a.id, b.name FROM emp a JOIN emp b ON b.id = a.mgr" : Next();
        var text = sql.Replace("'", "''");
        if (My && text.Contains('\\')) return null;
        return engine switch
        {
            "pg" when P(0.5) => new(Pick("FETCH ALL FROM c", "FETCH 3 IN c"), ["BEGIN", $"DECLARE c CURSOR FOR {sql}"], ["ROLLBACK"]),
            "pg" or "crdb" or "duckdb" => new("EXECUTE q", [$"PREPARE q AS {sql}"], ["DEALLOCATE q"]),
            "mysql" or "mariadb" when P(0.3) => new("CALL p_twice()", [], []),
            "mariadb" when P(0.4) => new($"EXECUTE IMMEDIATE '{text}'", [], []),
            "mysql" or "mariadb" or "tidb" => new("EXECUTE q", [$"PREPARE q FROM '{text}'"], ["DEALLOCATE PREPARE q"]),
            "mssql" => new(P(0.4) ? "EXEC p_twice" : $"EXEC('{text}')", [], []),
            _ => null,
        };
    }

    /// <summary>A statement after one that gave emp's name to a self-join: a temporary table or view, another schema or database first on the path, a renamed table.</summary>
    Statement? Moved()
    {
        string Twice(string emp) => $"SELECT a.id, b.name, a.mgr FROM {emp} a JOIN {emp} b ON b.id = a.id + 1";
        var sql = P(0.4) ? Pick("SELECT * FROM emp", "SELECT id, name FROM emp", "SELECT e.id, e.name FROM emp e JOIN dept d ON d.head = e.id", Duck || Lite ? "SELECT * FROM main.emp" : "SELECT id, name, mgr FROM emp e") : Next();
        string[] renamed = ["ALTER TABLE emp RENAME TO emp_old", $"CREATE VIEW emp AS {Twice("emp_old")}"];
        return engine switch
        {
            "sqlite" => P(0.5) ? new(sql, [$"CREATE TEMP VIEW emp AS {Twice("main.emp")}"], ["DROP VIEW temp.emp"]) : new(sql, [$"CREATE TEMP TABLE emp AS {Twice("main.emp")}"], ["DROP TABLE temp.emp"]),
            "duckdb" => new(sql, [$"CREATE TEMP {Pick("TABLE", "VIEW")} emp AS {Twice("main.emp")}"], ["DROP TABLE IF EXISTS temp.main.emp", "DROP VIEW IF EXISTS temp.main.emp"]),
            "pg" or "crdb" when P(0.5) => new(sql, ["BEGIN", .. renamed], ["ROLLBACK"]),
            "pg" or "crdb" => new(sql, ["BEGIN", "CREATE SCHEMA early", $"CREATE VIEW early.emp AS {Twice("public.emp")}", "SET search_path = early, public"], ["ROLLBACK", "SET search_path = public"]),
            "mysql" or "mariadb" or "tidb" when P(0.5) => new(sql, [$"CREATE TEMPORARY TABLE {(P(0.3) ? database + "." : "")}emp AS {Twice(database + ".emp")}"], ["DROP TEMPORARY TABLE emp"]),
            "mysql" or "mariadb" or "tidb" => new(sql, [$"CREATE DATABASE IF NOT EXISTS {database}_b", $"CREATE OR REPLACE VIEW {database}_b.emp AS {Twice(database + ".emp")}", $"USE {database}_b"], [$"USE {database}", $"DROP DATABASE {database}_b"]),
            "mssql" => new(sql, ["BEGIN TRANSACTION", "EXEC sp_rename 'emp', 'emp_old'", renamed[1]], ["ROLLBACK"]),
            _ => null,
        };
    }

    /// <summary>
    /// A subquery's column under a name of its own, read outside without the subquery's alias, beside the table it is from: what a
    /// reader that misses the name takes for the table's. The names are the ones readers miss: written as a string, with a quote
    /// or a colon in it, the second of two, longer than the server keeps, given by a column list, or read in a LATERAL query
    /// inside another.
    /// </summary>
    string Renamed()
    {
        var plain = Pick("boss", "boss_name", "label");
        var odd = Pick("boss", "boss", "a'b", "name:1", "the boss", Pg ? new string('n', 64) : "Boss", "BOSS");
        string Q(string name) => Quote(name) is var q && My && name.Contains('`') ? plain : q;
        string As(string name) => Lite && P(0.4) ? $"'{name.Replace("'", "''")}'" : name.All(char.IsAsciiLetterLower) && P(0.6) ? name : Q(name);
        var read = odd;
        var column = Pick("name", "name", "mgr");
        var body = $"SELECT id AS k, {column} AS {As(odd)} FROM emp";
        if (P(0.25)) (body, read) = ($"SELECT id AS k, name, {(P(0.5) ? "name" : "upper(name) AS name")} FROM emp", Pick("name:1", "name"));
        if (P(0.2)) (body, read) = ($"SELECT id AS k, {column} FROM emp", column + ":1");
        if (Pg && P(0.15)) (body, read) = ($"SELECT id AS k, {column} AS {new string('n', 64)}1 FROM emp", new string('n', 64) + "2"); // one name to the server
        var bare = P(0.7) ? Q(read) : "m." + Q(read);
        var extra = P(0.3) ? ", e.name" : "";
        switch (r.Next(4))
        {
            case 0: return $"SELECT e.id, {bare}{extra} FROM emp e JOIN ({body}) m ON m.k = e.mgr";
            case 1:
                var list = P(0.6) ? $" (k, {As(odd)})" : "";
                if (list.Length > 0) (body, bare) = ($"SELECT id, {column} FROM emp", Q(odd));
                var after = (Pg || Duck) && P(0.4) ? " AS m (p)" : " m";
                return $"WITH w{list} AS ({body}) SELECT e.id, {bare}{extra} FROM emp e JOIN w{after} ON {(after == " m" ? "m.k" : "p")} = e.mgr";
            case 2 when Pg || engine is "mysql" or "tidb" || Duck:
                var inner = Pick($"SELECT z.id, {plain} FROM emp z WHERE z.id = m.k + 1", $"SELECT z.id, m.{plain} FROM emp z WHERE z.id = m.k + 1");
                for (var n = r.Next(0, 3); n > 0; n--) inner = P(0.5) ? $"SELECT q.id, {Pick("q.", "")}{plain} FROM ({inner}) q" : $"WITH q AS ({inner}) SELECT q.id, {Pick("q.", "")}{plain} FROM q";
                return $"SELECT x.id, {Pick("x.", "")}{plain} FROM (SELECT id AS k, name{(P(0.5) ? $" AS {plain}" : $" AS {Quote(plain)}")} FROM emp) m {Pick("CROSS JOIN", "CROSS JOIN", ",")} LATERAL ({inner}) x".Replace(") m ,", ") m,");
            default: return $"SELECT m.k AS id, {bare} FROM ({body}) m{(P(0.5) ? " JOIN emp e ON e.id = m.k" : "")}";
        }
    }

    /// <summary>INSERT, REPLACE, UPDATE and DELETE with RETURNING, rolled back.</summary>
    Statement? Returning()
    {
        if (!(Pg || Lite || Duck || engine == "mariadb")) return null;
        var list = string.Join(", ", Enumerable.Range(0, r.Next(1, 4)).Select(_ => Pick("id", "id", "name", "mgr", "emp.id", "emp.name", "*", "(SELECT name FROM emp WHERE id = 101) AS name", "(SELECT z.name FROM emp z WHERE z.id = 102)", "upper(name)", "(name)", "(SELECT max(title) FROM dept) AS name")));
        if (P(0.7)) list = "id, " + list;
        var columns = P(0.6) ? " (id, name, mgr)" : "";
        var values = P(0.3) ? $"SELECT {(P(0.5) ? "102" : "901")}, name, mgr FROM emp WHERE id = 103" : $"VALUES ({(P(0.5) ? 102 : 901)}, 'new', 101)";
        var conflict = Pg || Lite || Duck ? Pick("", " ON CONFLICT (id) DO UPDATE SET name = excluded.name", " ON CONFLICT (id) DO NOTHING") : Pick("", " ON DUPLICATE KEY UPDATE name = VALUES(name)");
        if (Lite && values.StartsWith("SELECT", StringComparison.Ordinal) && conflict.Length > 0) conflict = "";
        var sql = r.Next(6) switch
        {
            0 or 1 => $"INSERT INTO emp{columns} {values}{conflict} RETURNING {list}",
            2 when Lite || engine == "mariadb" => $"REPLACE INTO emp{columns} {values} RETURNING {list}",
            3 when !My => $"UPDATE emp SET mgr = {Pick("emp.mgr", "102")} FROM emp m WHERE m.id = emp.mgr RETURNING {(P(0.5) && !Lite ? "m.name, " : "")}{list.Replace("(name)", "(emp.name)")}",
            4 when !My => $"UPDATE emp SET name = {Pick("'x'", "upper(name)", "(SELECT title FROM dept WHERE id = 101)")} WHERE id IN (SELECT mgr FROM emp) RETURNING {list}",
            5 => $"DELETE FROM emp WHERE id = 105 RETURNING {list}",
            _ => $"INSERT INTO emp{columns} {values} RETURNING {list}",
        };
        if (P(0.15) && !My) sql = "WITH q AS (SELECT * FROM emp) " + sql;
        return new(sql, [My ? "START TRANSACTION" : "BEGIN"], ["ROLLBACK"], Changes: true);
    }

    /// <summary>Groups of one row and of many, with and without ROLLUP.</summary>
    string Grouped()
    {
        var by = Pick("id", "id, name", "id, name", "name, id", "mgr", "name", "e.id", "id, mgr", "1, 2");
        var rollup = P(0.5) ? "" : My ? " WITH ROLLUP" : Pick("ROLLUP", "CUBE", "GROUPING SETS");
        var group = rollup.Length == 0 || My ? by + rollup : rollup == "GROUPING SETS" ? $"GROUPING SETS (({by}), (id))" : $"{rollup} ({by})";
        var list = Pick("id, name", "id, name, count(*) AS n", "e.*", "id, max(name) AS name", "id, name, mgr", "max(id) AS id, name", "id, min(e.mgr) AS m, name");
        var from = Pick("emp e", "emp e", "(SELECT * FROM emp) e", "emp e JOIN dept d ON d.head = e.id");
        if (from.Contains("dept")) (by, list, group) = ("e.id", Pick("e.id, e.name", "e.id, d.title", "d.id, d.title, e.name"), Pick("e.id", "e.id, d.id", "e.id, e.name", "d.head"));
        var sql = $"SELECT {list} FROM {from}{(P(0.2) ? " WHERE e.id > 101" : "")} GROUP BY {group}{(P(0.1) ? " HAVING count(*) > 0" : "")}";
        return P(0.2) ? $"SELECT d.* FROM ({sql}) d" : P(0.1) ? $"SELECT id, name{(P(0.5) ? ", max(mgr) AS top" : "")} FROM emp{(P(0.5) ? " HAVING max(mgr) > 0" : "")}" : sql;
    }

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
        if (where) { var s = sources[r.Next(sources.Count)]; sql.Append($" WHERE {Qualifier(s)}.{After(Pick(s.Columns.Length > 0 ? s.Columns : ["id"]))} IS NOT NULL"); }
        if (P(0.04)) { sql.Append(where ? " AND" : " WHERE").Append(" 1 IN (SELECT 1 FROM emp)"); where = true; }
        // A CTE that only a condition reads.
        if (_ctes.Count > 0 && P(0.2) && sources[0].Columns.Contains("id") && _ctes.Find(c => c.Columns.Contains("id")) is { Name: not null } fed) sql.Append(where ? " AND" : " WHERE").Append($" {Qualifier(sources[0])}.id IN (SELECT id FROM {fed.Name})");
        if (depth == 0 && P(0.2)) sql.Append($" ORDER BY {r.Next(1, 2)}");
        return (sql.ToString(), [.. columns]);
    }

    string Qualifier(Source s) => Lite && P(0.06) ? $"'{s.Alias}'" : Name(s.Alias);

    string Column(Source s, string c) => P(0.12) ? RightRow.Keywords.Contains(c) ? Quote(c) : Name(c) : $"{Qualifier(s)}.{(Lite && P(0.04) ? $"'{c}'" : After(c))}";

    string Expression(Source s, string c, int depth, out bool computed)
    {
        var e = Column(s, c);
        computed = true;
        switch (r.Next(30))
        {
            // Another row's value, computed.
            case 10: return $"lag({e}) OVER (ORDER BY {e})";
            case 11: return $"first_value({e}) OVER (PARTITION BY {Column(s, c)} ORDER BY {e})";
            case 12 when Pg || Duck || Lite: return $"{e} IS DISTINCT FROM {e}";
            case 13: return "CURRENT_TIMESTAMP";
            case 14: return $"max({e}) OVER ()";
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
        string C(Source s) => $"{Name(s.Alias)}.{After(s.Columns.Where(x => x is "id" or "mgr" or "head" || RightRow.Keywords.Contains(x)).DefaultIfEmpty(s.Columns.FirstOrDefault() ?? "id").OrderBy(_ => r.Next()).First())}";
        // k.group = 101, emp b: the condition ends before the comma, not at the word.
        if (b.Columns.Contains("group") && P(0.6)) return $"{C(b)} {Pick("=", ">")} 101";
        return P(0.1) ? "1 = 1" : $"{C(a)} {Pick("=", "=", "=", "<>", "<")} {C(b)}{(P(0.15) ? " + 1" : "")}";
    }

    /// <summary>( … ) alias whose query reads the items before it.</summary>
    string Lateral(List<Source> sources)
    {
        var s = sources[r.Next(sources.Count)];
        var c = s.Columns.Length == 0 ? "id" : s.Columns[r.Next(s.Columns.Length)];
        if (RightRow.Keywords.Contains(c)) c = "id";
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
        switch (r.Next(22))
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
            case 17: return $"kw {Alias(sources, Kw)}";
            case 19 when engine == "pg": return $"{(P(0.3) ? "ONLY " : "")}par {Alias(sources, View)}";
            case 18 when depth < 2: return $"(SELECT mgr AS k, count(*) AS data FROM emp GROUP BY mgr) {Alias(sources, ["k", "data"])}";
            default: return $"emp {Alias(sources, Emp)}";
        }
    }
}
