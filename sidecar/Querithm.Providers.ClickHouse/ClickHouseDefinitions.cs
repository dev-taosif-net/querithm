using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// What a stored definition reads and writes (lead review of D5, View dependencies), on <see cref="ClickHouseTokenizer"/>
/// tokens — never a text search: a view's and a materialized view's query (FROM / JOIN of a SELECT at any depth, not a table
/// function, a CTE or <c>ARRAY JOIN</c>; <c>dictGet('db.dict', …)</c>, <c>joinGet('db.t', …)</c>), a materialized view's
/// <c>TO</c> target, the table a <c>Distributed</c> or <c>Buffer</c> table names in its engine, and a dictionary's ClickHouse source (<c>SOURCE(CLICKHOUSE(TABLE 'x' DB 'y'))</c>, or its <c>QUERY '…'</c>; a source on another
/// host is another server's, so it is left out). A name without a database is in the definition's own database (the server
/// stores view queries qualified; a dictionary source without DB reads its own database — measured on 26.8).
/// </summary>
internal static class ClickHouseDefinitions
{
    public enum Role { Reads, Writes }

    public readonly record struct Reference(string Database, string Name, Role Role);

    public static IReadOnlyList<Reference> References(string definition, string ownDatabase)
    {
        var code = ClickHouseTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        var list = new List<Reference>();
        if (code.Count < 2 || !code[0].Is("CREATE")) return list;
        var i = 1;
        if (i + 1 < code.Count && code[i].Is("OR") && code[i + 1].Is("REPLACE")) i += 2;
        if (i < code.Count && code[i].Is("DICTIONARY"))
        {
            Dictionary(code, ownDatabase, list);
            return Distinct(list);
        }
        if (i < code.Count && code[i].Is("TABLE"))
        {
            Engine(code, i, ownDatabase, list);
            return list;
        }
        var materialized = i < code.Count && code[i].Is("MATERIALIZED");
        var asAt = -1;
        var depth = 0;
        for (var k = i; k < code.Count; k++)
        {
            var t = code[k];
            if (t.Text == "(") depth++;
            else if (t.Text == ")") depth = Math.Max(0, depth - 1);
            else if (depth == 0 && materialized && t.Is("TO") && Name(code, k + 1, ownDatabase, columnList: true) is { } target)
                list.Add(new Reference(target.Database, target.Name, Role.Writes));
            else if (depth == 0 && t.Is("AS") && k + 1 < code.Count && (code[k + 1].Is("SELECT") || code[k + 1].Is("WITH") || code[k + 1].Text == "("))
            {
                asAt = k + 1;
                break;
            }
        }
        if (asAt > 0) Query(code, asAt, ownDatabase, list);
        return Distinct(list);
    }

    /// <summary>
    /// <c>ENGINE = Distributed('cluster', 'db', 't' …)</c> and <c>ENGINE = Buffer('db', 't', …)</c>: the table behind it. The
    /// arguments are strings or names; <c>currentDatabase()</c> and an empty database are the table's own.
    /// </summary>
    static void Engine(List<PgToken> code, int start, string ownDatabase, List<Reference> list)
    {
        var depth = 0;
        for (var k = start; k + 3 < code.Count; k++)
        {
            if (code[k].Text == "(") depth++;
            else if (code[k].Text == ")") depth = Math.Max(0, depth - 1);
            if (depth > 0 || !code[k].Is("ENGINE")) continue;
            var at = code[k + 1].Text == "=" ? k + 2 : k + 1;
            var buffer = code[at].Text == "Buffer";
            if (!buffer && code[at].Text != "Distributed" || at + 1 >= code.Count || code[at + 1].Text != "(") return;
            var arguments = new List<string?>();
            var from = at + 2;
            depth = 1;
            for (var j = from; j < code.Count && depth > 0; j++)
            {
                if (code[j].Text == "(") depth++;
                else if (code[j].Text == ")") depth--;
                if (depth > 1 || (depth == 1 && code[j].Text != ",")) continue;
                arguments.Add((j - from) switch
                {
                    1 when code[from].Kind == PgTokenKind.String => Literal(code[from]),
                    1 when IsName(code[from]) => ClickHouseTokenizer.Unquote(code[from]),
                    3 when code[from].Is("currentDatabase") => ownDatabase,
                    _ => null,
                });
                from = j + 1;
            }
            var first = buffer ? 0 : 1;
            if (arguments.Count > first + 1 && arguments[first] is { } database && arguments[first + 1] is { Length: > 0 } table)
                list.Add(new Reference(database.Length == 0 ? ownDatabase : database, table, buffer ? Role.Writes : Role.Reads));
            return;
        }
    }

    static List<Reference> Distinct(List<Reference> list) => list.Distinct().ToList();

    /// <summary>FROM / JOIN targets of every SELECT from <paramref name="start"/> on, and the dictionaries dictGet names.</summary>
    static void Query(List<PgToken> code, int start, string ownDatabase, List<Reference> list)
    {
        // CTE names (WITH x AS (…)) are not tables.
        var ctes = new HashSet<string>(StringComparer.Ordinal);
        for (var k = start; k + 2 < code.Count; k++)
            if (IsName(code[k]) && code[k + 1].Is("AS") && code[k + 2].Text == "(") ctes.Add(ClickHouseTokenizer.Unquote(code[k]));
        // Per parenthesis level: whether a SELECT opened there (FROM in EXTRACT(DAY FROM d) or TRIM(… FROM s) is not a table).
        var select = new Stack<bool>();
        var here = false;
        for (var k = start; k < code.Count; k++)
        {
            var t = code[k];
            if (t.Text == "(") { select.Push(here); here = false; continue; }
            if (t.Text == ")") { here = select.Count > 0 && select.Pop(); continue; }
            if (t.Is("SELECT")) { here = true; continue; }
            if (here && (t.Is("FROM") || (t.Is("JOIN") && !(k > 0 && code[k - 1].Is("ARRAY")))))
            {
                // FROM a [AS x], b [y], … : each item of a comma list (a subquery's own SELECT is read in turn).
                var item = k + 1;
                while (item < code.Count)
                {
                    var next = item;
                    if (code[item].Text != "(" && Name(code, item, ownDatabase) is { } n)
                    {
                        if (!(n.Qualified == false && ctes.Contains(n.Name))) list.Add(new Reference(n.Database, n.Name, Role.Reads));
                        next = item + (n.Qualified ? 3 : 1);
                        if (next < code.Count && code[next].Is("AS")) next++;
                        if (next < code.Count && IsName(code[next]) && !(code[next].Kind == PgTokenKind.Word && Ends(code[next]))) next++;
                    }
                    if (next == item || next >= code.Count || code[next].Text != ",") break;
                    item = next + 1;
                }
                continue;
            }
            if (t.Kind == PgTokenKind.Word && (t.Text.StartsWith("dict", StringComparison.OrdinalIgnoreCase) || t.Text is "joinGet" or "joinGetOrNull") && k + 2 < code.Count && code[k + 1].Text == "("
                && code[k + 2].Kind == PgTokenKind.String && IsDictionaryFunction(t.Text))
            {
                var full = Literal(code[k + 2]);
                var dot = full.IndexOf('.');
                list.Add(dot > 0 ? new Reference(full[..dot], full[(dot + 1)..], Role.Reads) : new Reference(ownDatabase, full, Role.Reads));
            }
        }
    }

    static bool IsDictionaryFunction(string name) =>
        name is "joinGet" or "joinGetOrNull" || name.StartsWith("dictGet", StringComparison.OrdinalIgnoreCase) || name.Equals("dictHas", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("dictIsIn", StringComparison.OrdinalIgnoreCase) || name.StartsWith("dictGetHierarchy", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("dictGetChildren", StringComparison.OrdinalIgnoreCase) || name.StartsWith("dictGetDescendants", StringComparison.OrdinalIgnoreCase);

    /// <summary>SOURCE(CLICKHOUSE(TABLE 'x' DB 'y' | QUERY '…' [HOST …])): what a dictionary loads from.</summary>
    static void Dictionary(List<PgToken> code, string ownDatabase, List<Reference> list)
    {
        for (var k = 0; k + 3 < code.Count; k++)
        {
            if (!(code[k].Is("SOURCE") && code[k + 1].Text == "(" && code[k + 2].Is("CLICKHOUSE") && code[k + 3].Text == "(")) continue;
            string? table = null, db = null, query = null, host = null;
            var depth = 1;
            for (var j = k + 4; j < code.Count && depth > 0; j++)
            {
                var t = code[j];
                if (t.Text == "(") { depth++; continue; }
                if (t.Text == ")") { depth--; continue; }
                if (depth != 1 || t.Kind != PgTokenKind.Word || j + 1 >= code.Count) continue;
                var value = code[j + 1];
                var text = value.Kind == PgTokenKind.String ? Literal(value) : IsName(value) ? ClickHouseTokenizer.Unquote(value) : null;
                if (text == null) continue;
                if (t.Is("TABLE")) table = text;
                else if (t.Is("DB")) db = text;
                else if (t.Is("QUERY")) query = text;
                else if (t.Is("HOST")) host = text;
            }
            if (host is { Length: > 0 } && host is not ("localhost" or "127.0.0.1" or "::1")) return; // another server's table
            var database = string.IsNullOrEmpty(db) ? ownDatabase : db;
            if (!string.IsNullOrEmpty(table)) list.Add(new Reference(database, table, Role.Reads));
            else if (!string.IsNullOrEmpty(query))
            {
                var inner = ClickHouseTokenizer.Tokenize(query).Where(t => !t.IsTrivia).ToList();
                Query(inner, 0, database, list);
            }
            return;
        }
    }

    static bool IsName(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;

    /// <summary>Words that end a FROM item rather than alias it.</summary>
    static bool Ends(PgToken t) =>
        t.Is("WHERE") || t.Is("PREWHERE") || t.Is("GROUP") || t.Is("ORDER") || t.Is("LIMIT") || t.Is("HAVING") || t.Is("JOIN") || t.Is("INNER")
        || t.Is("LEFT") || t.Is("RIGHT") || t.Is("FULL") || t.Is("CROSS") || t.Is("ANY") || t.Is("ALL") || t.Is("ASOF") || t.Is("SEMI") || t.Is("ANTI")
        || t.Is("GLOBAL") || t.Is("ARRAY") || t.Is("FINAL") || t.Is("SAMPLE") || t.Is("UNION") || t.Is("SETTINGS") || t.Is("FORMAT") || t.Is("WINDOW")
        || t.Is("QUALIFY") || t.Is("USING") || t.Is("ON") || t.Is("PASTE") || t.Is("EXCEPT") || t.Is("INTERSECT");

    /// <summary>
    /// A name at <paramref name="k"/>: <c>db.name</c> or <c>name</c>; null when it is a table function (a call) or not a name.
    /// After TO a parenthesis is the target's column list, not a call.
    /// </summary>
    static (string Database, string Name, bool Qualified)? Name(List<PgToken> code, int k, string ownDatabase, bool columnList = false)
    {
        if (k >= code.Count || !IsName(code[k]) || IsKeyword(code[k])) return null;
        var first = ClickHouseTokenizer.Unquote(code[k]);
        if (k + 2 < code.Count && code[k + 1].Text == "." && IsName(code[k + 2]))
        {
            if (!columnList && k + 3 < code.Count && code[k + 3].Text == "(") return null;
            return (first, ClickHouseTokenizer.Unquote(code[k + 2]), true);
        }
        if (!columnList && k + 1 < code.Count && code[k + 1].Text == "(") return null;
        return (ownDatabase, first, false);
    }

    /// <summary>Words that follow FROM / TO without being a name (FROM INFILE, TO INNER …): only bare words can be these.</summary>
    static bool IsKeyword(PgToken t) => t.Kind == PgTokenKind.Word && (t.Is("SELECT") || t.Is("WITH") || t.Is("INFILE") || t.Is("FINAL"));

    /// <summary>A string literal's text: quotes removed, ClickHouse's backslash escapes read.</summary>
    static string Literal(PgToken t)
    {
        var text = t.Text;
        if (text.Length < 2) return text;
        var body = text[1..^1];
        var sb = new System.Text.StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\\' && i + 1 < body.Length) { sb.Append(body[++i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', var e => e }); continue; }
            if (c == '\'' && i + 1 < body.Length && body[i + 1] == '\'') { sb.Append('\''); i++; continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }
}
