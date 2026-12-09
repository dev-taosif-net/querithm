using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.ClickHouse;

/// <summary>What a CREATE statement creates (Phase D5): the kinds whose header the reference finder and the rename script read.</summary>
public enum ClickHouseCreateKind { View, MaterializedView, LiveView, WindowView, Dictionary }

/// <summary>
/// The header of a ClickHouse <c>CREATE [OR REPLACE] {VIEW | MATERIALIZED VIEW | LIVE VIEW | WINDOW VIEW | DICTIONARY} [IF NOT
/// EXISTS] [db.]name [ON CLUSTER c] [TO [db.]target [(columns)]] [(columns)] … [AS query]</c>, on code tokens (no whitespace or
/// comments), as indices into them. The server stores every view, materialized view and dictionary in this form
/// (<c>system.tables.create_table_query</c>: the column list written out, names qualified with the database — measured on 26.8).
/// </summary>
public sealed class ClickHouseCreateHeader
{
    public required ClickHouseCreateKind Kind { get; init; }
    /// <summary>The statement's first and one-past-last token.</summary>
    public required int Start { get; init; }
    public required int End { get; init; }
    /// <summary>The kind words (MATERIALIZED, LIVE, WINDOW, DICTIONARY) before VIEW or the name.</summary>
    public required int KindWord { get; init; }
    /// <summary>The name chain: [db, name] or [name].</summary>
    public required IReadOnlyList<int> Name { get; init; }
    /// <summary>A materialized or window view's TO target chain, or null.</summary>
    public IReadOnlyList<int>? To { get; init; }
    /// <summary>A refreshable view's DEPENDS ON names (each a chain): the views it refreshes after.</summary>
    public IReadOnlyList<IReadOnlyList<int>> DependsOn { get; init; } = [];
    /// <summary>The column list after the TO target: the target's columns the view writes, by name ('(' and ')').</summary>
    public (int Open, int Close)? ToColumns { get; init; }
    /// <summary>The object's own column list ('(' and ')'): a view's output columns, a dictionary's attributes.</summary>
    public (int Open, int Close)? Columns { get; init; }
    /// <summary>The AS before the query of a view kind, or -1 (a dictionary; a header still being typed).</summary>
    public int As { get; init; } = -1;
    /// <summary>The first token of the query after <see cref="As"/>, or -1.</summary>
    public int Query => As < 0 || As + 1 >= End ? -1 : As + 1;

    static bool Ident(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;
    static bool P(List<PgToken> c, int i, string p) => i >= 0 && i < c.Count && c[i].Kind is PgTokenKind.Punct or PgTokenKind.Operator && c[i].Text == p;

    /// <summary>[db.]name from <paramref name="i"/>: the indices of its parts.</summary>
    internal static List<int> Chain(List<PgToken> c, int i, int end)
    {
        var parts = new List<int> { i };
        while (parts[^1] + 2 < end && P(c, parts[^1] + 1, ".") && Ident(c[parts[^1] + 2])) parts.Add(parts[^1] + 2);
        return parts;
    }

    /// <summary>The ')' that closes the '(' at <paramref name="open"/>, or <paramref name="end"/> - 1 when it is not closed.</summary>
    internal static int Close(List<PgToken> c, int open, int end)
    {
        var depth = 0;
        for (var i = open; i < end; i++)
        {
            if (P(c, i, "(") || P(c, i, "[")) depth++;
            else if ((P(c, i, ")") || P(c, i, "]")) && --depth == 0) return i;
        }
        return end - 1;
    }

    /// <summary>The header of the CREATE statement in [start, end), or null when it creates none of <see cref="ClickHouseCreateKind"/> (a table, a function, a user …).</summary>
    public static ClickHouseCreateHeader? Read(List<PgToken> c, int start, int end)
    {
        var i = start;
        if (i >= end || !(c[i].Is("CREATE") || c[i].Is("ATTACH"))) return null;
        i++;
        if (i + 1 < end && c[i].Is("OR") && c[i + 1].Is("REPLACE")) i += 2;
        if (i >= end) return null;
        var kindWord = i;
        ClickHouseCreateKind kind;
        if (c[i].Is("VIEW")) kind = ClickHouseCreateKind.View;
        else if (c[i].Is("DICTIONARY")) kind = ClickHouseCreateKind.Dictionary;
        else if (i + 1 < end && c[i + 1].Is("VIEW") && c[i].Is("MATERIALIZED")) kind = ClickHouseCreateKind.MaterializedView;
        else if (i + 1 < end && c[i + 1].Is("VIEW") && c[i].Is("LIVE")) kind = ClickHouseCreateKind.LiveView;
        else if (i + 1 < end && c[i + 1].Is("VIEW") && c[i].Is("WINDOW")) kind = ClickHouseCreateKind.WindowView;
        else return null;
        i += kind is ClickHouseCreateKind.View or ClickHouseCreateKind.Dictionary ? 1 : 2;
        if (i + 2 < end && c[i].Is("IF") && c[i + 1].Is("NOT") && c[i + 2].Is("EXISTS")) i += 3;
        if (i >= end || !Ident(c[i])) return null;
        var name = Chain(c, i, end);
        var j = name[^1] + 1;
        // ON CLUSTER name | 'name'
        if (j + 2 < end && c[j].Is("ON") && c[j + 1].Is("CLUSTER")) j += 3;
        List<int>? to = null;
        var dependsOn = new List<List<int>>();
        (int, int)? toColumns = null, columns = null;
        if (kind is ClickHouseCreateKind.MaterializedView or ClickHouseCreateKind.WindowView)
        {
            // A refreshable view stores REFRESH EVERY … [DEPENDS ON a, b] [APPEND] before TO (measured on 26.8): TO is the first
            // one at this level before the column list or AS.
            for (var k = j; k + 1 < end; k++)
            {
                if (P(c, k, "(") || c[k].Is("AS") || c[k].Is("ENGINE")) break;
                if (c[k].Is("DEPENDS") && c[k + 1].Is("ON"))
                {
                    for (var m = k + 2; m < end && Ident(c[m]); )
                    {
                        var dep = Chain(c, m, end);
                        dependsOn.Add(dep);
                        if (!P(c, dep[^1] + 1, ",")) { k = dep[^1]; break; }
                        m = dep[^1] + 2;
                    }
                    continue;
                }
                if (!c[k].Is("TO") || !Ident(c[k + 1])) continue;
                to = Chain(c, k + 1, end);
                j = to[^1] + 1;
                if (P(c, j, "("))
                {
                    var close = Close(c, j, end);
                    toColumns = (j, close);
                    j = close + 1;
                }
                break;
            }
        }
        if (toColumns == null && P(c, j, "("))
        {
            var close = Close(c, j, end);
            columns = (j, close);
            j = close + 1;
        }
        var @as = -1;
        if (kind != ClickHouseCreateKind.Dictionary)
        {
            // The first AS at this level followed by the query (SELECT, WITH, or a parenthesised one): ENGINE and its keys
            // in between take none at this level (their expressions are inside parentheses or are plain names).
            var depth = 0;
            for (var k = j; k < end; k++)
            {
                if (P(c, k, "(") || P(c, k, "[")) depth++;
                else if (P(c, k, ")") || P(c, k, "]")) depth = Math.Max(0, depth - 1);
                else if (depth == 0 && c[k].Is("AS") && k + 1 < end && (c[k + 1].Is("SELECT") || c[k + 1].Is("WITH") || P(c, k + 1, "(")))
                {
                    @as = k;
                    break;
                }
            }
        }
        return new ClickHouseCreateHeader
        {
            Kind = kind, Start = start, End = end, KindWord = kindWord, Name = name, To = to, ToColumns = toColumns, Columns = columns, As = @as, DependsOn = dependsOn,
        };
    }

    /// <summary>The first name of each item of a column list ('(' … ')'): <c>(`id` UInt64, `a` String DEFAULT …)</c> gives id and a.</summary>
    public static List<int> ColumnNames(List<PgToken> c, (int Open, int Close) list)
    {
        var names = new List<int>();
        var depth = 0;
        var expect = true;
        for (var i = list.Open + 1; i < list.Close; i++)
        {
            if (P(c, i, "(") || P(c, i, "[")) { depth++; continue; }
            if (P(c, i, ")") || P(c, i, "]")) { depth--; continue; }
            if (depth != 0) continue;
            if (P(c, i, ",")) { expect = true; continue; }
            if (expect && Ident(c[i])) names.Add(i);
            expect = false;
        }
        return names;
    }

    /// <summary>Code tokens (no whitespace or comments) and the statements of a text, as index ranges.</summary>
    public static (List<PgToken> Code, List<(int Start, int End)> Statements) Read(string text)
    {
        var code = new List<PgToken>();
        foreach (var t in ClickHouseTokenizer.Tokenize(text)) if (!t.IsTrivia) code.Add(t);
        var list = new List<(int, int)>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < code.Count; i++)
        {
            if (P(code, i, "(") || P(code, i, "[")) depth++;
            else if (P(code, i, ")") || P(code, i, "]")) depth = Math.Max(0, depth - 1);
            else if (P(code, i, ";") && depth == 0)
            {
                if (i > start) list.Add((start, i));
                start = i + 1;
            }
        }
        if (start < code.Count) list.Add((start, code.Count));
        return (code, list);
    }
}
