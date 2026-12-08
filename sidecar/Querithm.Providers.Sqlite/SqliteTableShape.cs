using System.Text;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// The parts of a stored CREATE TABLE that SQLite's catalog pragmas do not report (Phase D1 schema compare): each
/// column's collation, generated expression, CHECKs and definition text, the names of PRIMARY KEY, UNIQUE, CHECK and
/// FOREIGN KEY constraints, DEFERRABLE, the table constraints' text and the table options — read on
/// <see cref="SqliteTokenizer"/> tokens, never with regex (§15 rule 6).
/// </summary>
internal sealed record SqliteTableShape(
    IReadOnlyList<SqliteTableShape.Column> Columns,
    IReadOnlyList<SqliteTableShape.Check> Checks,
    string? PrimaryKeyName,
    bool WithoutRowid,
    bool Strict,
    bool AutoIncrement)
{
    /// <summary>A column: <see cref="Text"/> is its whole definition as written (name, type and constraints).</summary>
    public sealed record Column(string Name, string? Collation, string? Generated, bool Stored, string Text = "");

    /// <summary>A CHECK of a column or of the table: its constraint name (null: unnamed) and its text from CHECK to its ')'.</summary>
    public sealed record Check(string? Name, string Expression);

    /// <summary>A UNIQUE constraint (of a column or the table): its name (null: unnamed) and its columns.</summary>
    public sealed record Unique(string? Name, string[] Columns);

    /// <summary>A REFERENCES / FOREIGN KEY: its name, its columns, the parent, and whether it is DEFERRABLE INITIALLY DEFERRED.</summary>
    public sealed record ForeignKey(string? Name, string[] Columns, string Parent, bool Deferrable);

    public IReadOnlyList<Unique> Uniques { get; init; } = [];
    public IReadOnlyList<ForeignKey> ForeignKeys { get; init; } = [];
    /// <summary>Each table constraint (PRIMARY KEY, UNIQUE, CHECK, FOREIGN KEY …) as written, in order.</summary>
    public IReadOnlyList<string> TableConstraints { get; init; } = [];
    /// <summary>The ')' that closes the column list (its offset in the text parsed), for appending a column after the last one.</summary>
    public int ColumnListEnd { get; init; } = -1;

    public Column? Find(string name) => Columns.FirstOrDefault(c => SqliteNames.Comparer.Equals(c.Name, name));

    static string Name(SqliteToken t) => t.Kind == SqliteTokenKind.String && t.Text.Length >= 2 ? t.Text[1..^1].Replace("''", "'") : SqliteTokenizer.Unquote(t);

    /// <summary>The index of the ')' matching the '(' at <paramref name="open"/>, or the last token when it never closes.</summary>
    static int Matching(List<SqliteToken> code, int open)
    {
        var depth = 0;
        for (var i = open; i < code.Count; i++)
        {
            if (code[i].IsP("(")) depth++;
            else if (code[i].IsP(")") && --depth == 0) return i;
        }
        return code.Count - 1;
    }

    static string Slice(string sql, SqliteToken from, SqliteToken to) => sql[from.Offset..(to.Offset + to.Length)];

    /// <summary>The names in a parenthesized list starting at <paramref name="open"/> (sort orders and collations skipped).</summary>
    static string[] NameList(List<SqliteToken> seg, int open)
    {
        if (open >= seg.Count || !seg[open].IsP("(")) return [];
        var end = Matching(seg, open);
        var names = new List<string>();
        var expectName = true;
        for (var i = open + 1; i < end; i++)
        {
            if (seg[i].IsP(",")) { expectName = true; continue; }
            if (expectName && seg[i].Kind is SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent or SqliteTokenKind.String) { names.Add(Name(seg[i])); expectName = false; }
        }
        return names.ToArray();
    }

    /// <summary>DEFERRABLE INITIALLY DEFERRED (only that defers a key; NOT DEFERRABLE and INITIALLY IMMEDIATE do not).</summary>
    static bool Deferred(List<SqliteToken> seg, int from)
    {
        for (var i = from; i + 2 < seg.Count; i++)
            if (seg[i].Is("DEFERRABLE") && !(i > 0 && seg[i - 1].Is("NOT")) && seg[i + 1].Is("INITIALLY") && seg[i + 2].Is("DEFERRED")) return true;
        return false;
    }

    /// <summary>The shape of a CREATE TABLE, or null when it has no column list (it never does once SQLite stored it).</summary>
    public static SqliteTableShape? Parse(string sql)
    {
        var code = SqliteTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var open = code.FindIndex(t => t.IsP("("));
        if (open < 0) return null;
        var close = Matching(code, open);
        var columns = new List<Column>();
        var checks = new List<Check>();
        var uniques = new List<Unique>();
        var fks = new List<ForeignKey>();
        var constraints = new List<string>();
        string? pkName = null;
        var auto = false;

        // Segments: the column list split at its own commas.
        var segments = new List<List<SqliteToken>>();
        var current = new List<SqliteToken>();
        for (var i = open + 1; i < close; i++)
        {
            if (code[i].IsP("("))
            {
                var end = Matching(code, i);
                for (var k = i; k <= end; k++) current.Add(code[k]);
                i = end;
                continue;
            }
            if (code[i].IsP(",")) { segments.Add(current); current = []; continue; }
            current.Add(code[i]);
        }
        if (current.Count > 0) segments.Add(current);

        foreach (var seg in segments)
        {
            if (seg.Count == 0) continue;
            var tableConstraint = seg[0].Is("CONSTRAINT") || seg[0].Is("PRIMARY") || seg[0].Is("UNIQUE") || seg[0].Is("CHECK") || seg[0].Is("FOREIGN");
            var column = tableConstraint ? null : Name(seg[0]);
            if (tableConstraint) constraints.Add(Slice(sql, seg[0], seg[^1]));
            string? collation = null, generated = null, pending = null;
            var stored = false;
            for (var i = tableConstraint ? 0 : 1; i < seg.Count; i++)
            {
                var t = seg[i];
                if (t.Is("CONSTRAINT") && i + 1 < seg.Count) { pending = Name(seg[++i]); continue; }
                if (t.Is("AUTOINCREMENT")) auto = true;
                if (t.Is("PRIMARY")) { pkName = pending; pending = null; continue; }
                if (t.Is("UNIQUE"))
                {
                    var cols = tableConstraint ? NameList(seg, i + 1) : [column!];
                    uniques.Add(new Unique(pending, cols));
                    pending = null;
                    if (tableConstraint && i + 1 < seg.Count && seg[i + 1].IsP("(")) i = Matching(seg, i + 1);
                    continue;
                }
                if (t.Is("FOREIGN") && i + 2 < seg.Count && seg[i + 1].Is("KEY"))
                {
                    var cols = NameList(seg, i + 2);
                    var refAt = seg.FindIndex(i, x => x.Is("REFERENCES"));
                    if (refAt > 0 && refAt + 1 < seg.Count) fks.Add(new ForeignKey(pending, cols, Name(seg[refAt + 1]), Deferred(seg, refAt)));
                    pending = null;
                    i = Math.Max(i, refAt) ;
                    continue;
                }
                if (t.Is("REFERENCES") && !tableConstraint && i + 1 < seg.Count)
                {
                    fks.Add(new ForeignKey(pending, [column!], Name(seg[i + 1]), Deferred(seg, i)));
                    pending = null;
                    continue;
                }
                if (t.Is("CHECK") && i + 1 < seg.Count && seg[i + 1].IsP("("))
                {
                    var end = Matching(seg, i + 1);
                    checks.Add(new Check(pending, Slice(sql, t, seg[end])));
                    pending = null;
                    i = end;
                    continue;
                }
                if (!tableConstraint && t.Is("COLLATE") && i + 1 < seg.Count) { collation = Name(seg[++i]); pending = null; continue; }
                if (!tableConstraint && t.Is("AS") && i + 1 < seg.Count && seg[i + 1].IsP("("))
                {
                    var end = Matching(seg, i + 1);
                    generated = end > i + 2 ? Slice(sql, seg[i + 2], seg[end - 1]) : "";
                    if (end + 1 < seg.Count && seg[end + 1].Is("STORED")) stored = true;
                    pending = null;
                    i = end;
                    continue;
                }
                if (t.IsP("(")) { i = Matching(seg, i); continue; }
                if (t.Is("NOT") || t.Is("NULL") || t.Is("DEFAULT") || t.Is("GENERATED")) pending = null;
            }
            if (!tableConstraint) columns.Add(new Column(column!, collation, generated, stored, Slice(sql, seg[0], seg[^1])));
        }

        bool withoutRowid = false, strict = false;
        for (var i = close + 1; i < code.Count; i++)
        {
            if (code[i].Is("WITHOUT") && i + 1 < code.Count && code[i + 1].Is("ROWID")) withoutRowid = true;
            if (code[i].Is("STRICT")) strict = true;
        }
        return new SqliteTableShape(columns, checks, pkName, withoutRowid, strict, auto)
        {
            Uniques = uniques, ForeignKeys = fks, TableConstraints = constraints, ColumnListEnd = close < code.Count ? code[close].Offset : -1,
        };
    }

    /// <summary>The identifiers of an expression that name one of <paramref name="names"/> (case-insensitive), in order, once each.</summary>
    public static string[] Names(string expression, IEnumerable<string> names)
    {
        var set = new HashSet<string>(names, SqliteNames.Comparer);
        var found = new List<string>();
        foreach (var t in SqliteTokenizer.Tokenize(expression))
        {
            if (t.Kind is not (SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent)) continue;
            var n = SqliteTokenizer.Unquote(t);
            if (set.TryGetValue(n, out var actual) && !found.Contains(actual, SqliteNames.Comparer)) found.Add(actual);
        }
        return found.ToArray();
    }

    /// <summary>
    /// SQLite reads a double-quoted token that names nothing as a string literal ("abc" in a DEFAULT or CHECK): such a
    /// token is written in single quotes, so that a compare folds the case of names only, never of literals. A token is a
    /// name where its place says so (a column's first token, after CONSTRAINT, COLLATE, REFERENCES, TABLE, ON, a '.' or
    /// before one, before '(') or where it names one of <paramref name="names"/> (the table's columns, the file's tables
    /// and views). The meaning is unchanged: SQLite stores and runs the rewritten text the same.
    /// </summary>
    /// <param name="expression">The text is one expression (a column default), not a CREATE TABLE.</param>
    public static string Literalize(string sql, IEnumerable<string> names, bool expression = false)
    {
        var known = new HashSet<string>(names, SqliteNames.Comparer);
        var tokens = SqliteTokenizer.Tokenize(sql);
        var code = tokens.Select((t, i) => (t, i)).Where(x => !x.t.IsTrivia).ToList();
        var literal = new HashSet<int>();
        var depth = expression ? 1 : 0;
        var segmentStart = !expression; // the next code token starts a column definition (depth 1, after '(' or ',')
        for (var k = 0; k < code.Count; k++)
        {
            var t = code[k].t;
            if (t.IsP("(")) { depth++; segmentStart = !expression && depth == 1; continue; }
            if (t.IsP(")")) { depth--; continue; }
            if (t.IsP(",") && depth == 1) { segmentStart = !expression; continue; }
            var first = segmentStart && depth == 1;
            segmentStart = false;
            if (t.Kind != SqliteTokenKind.QuotedIdent || !t.Text.StartsWith('"') || first || depth == 0) continue;
            var prev = k > 0 ? code[k - 1].t : default;
            var next = k + 1 < code.Count ? code[k + 1].t : default;
            var namePlace = prev.Is("CONSTRAINT") || prev.Is("COLLATE") || prev.Is("REFERENCES") || prev.Is("TABLE") || prev.Is("ON")
                            || prev.IsP(".") || next.IsP(".") || next.IsP("(");
            if (namePlace || known.Contains(SqliteTokenizer.Unquote(t))) continue;
            literal.Add(code[k].i);
        }
        if (literal.Count == 0) return sql;
        var sb = new StringBuilder(sql.Length + 4);
        for (var i = 0; i < tokens.Count; i++)
            sb.Append(literal.Contains(i) ? "'" + SqliteTokenizer.Unquote(tokens[i]).Replace("'", "''") + "'" : tokens[i].Text);
        return sb.ToString();
    }
}
