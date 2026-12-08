using Querithm.Intelligence.Sqlite;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// The parts of a stored CREATE TABLE that SQLite's catalog pragmas do not report (Phase D1 schema compare): each
/// column's collation, generated expression and CHECKs, the names of PRIMARY KEY and CHECK constraints, and the table
/// options — read on <see cref="SqliteTokenizer"/> tokens, never with regex (§15 rule 6).
/// </summary>
internal sealed record SqliteTableShape(
    IReadOnlyList<SqliteTableShape.Column> Columns,
    IReadOnlyList<SqliteTableShape.Check> Checks,
    string? PrimaryKeyName,
    bool WithoutRowid,
    bool Strict,
    bool AutoIncrement)
{
    public sealed record Column(string Name, string? Collation, string? Generated, bool Stored);

    /// <summary>A CHECK of a column or of the table: its constraint name (null: unnamed) and its text from CHECK to its ')'.</summary>
    public sealed record Check(string? Name, string Expression);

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

    /// <summary>The shape of a CREATE TABLE, or null when it has no column list (it never does once SQLite stored it).</summary>
    public static SqliteTableShape? Parse(string sql)
    {
        var code = SqliteTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var open = code.FindIndex(t => t.IsP("("));
        if (open < 0) return null;
        var close = Matching(code, open);
        var columns = new List<Column>();
        var checks = new List<Check>();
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
            string? collation = null, generated = null, pending = null;
            var stored = false;
            for (var i = tableConstraint ? 0 : 1; i < seg.Count; i++)
            {
                var t = seg[i];
                if (t.Is("CONSTRAINT") && i + 1 < seg.Count) { pending = Name(seg[++i]); continue; }
                if (t.Is("AUTOINCREMENT")) auto = true;
                if (t.Is("PRIMARY")) { pkName = pending; pending = null; continue; }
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
                if (t.Is("NOT") || t.Is("NULL") || t.Is("UNIQUE") || t.Is("DEFAULT") || t.Is("REFERENCES") || t.Is("GENERATED") || t.Is("FOREIGN")) pending = null;
            }
            if (!tableConstraint) columns.Add(new Column(Name(seg[0]), collation, generated, stored));
        }

        bool withoutRowid = false, strict = false;
        for (var i = close + 1; i < code.Count; i++)
        {
            if (code[i].Is("WITHOUT") && i + 1 < code.Count && code[i + 1].Is("ROWID")) withoutRowid = true;
            if (code[i].Is("STRICT")) strict = true;
        }
        return new SqliteTableShape(columns, checks, pkName, withoutRowid, strict, auto);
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
}
