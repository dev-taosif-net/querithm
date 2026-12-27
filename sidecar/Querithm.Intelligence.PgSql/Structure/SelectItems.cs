namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// Whether a column reference is a whole item of a statement's output select list with no alias, on an engine's code tokens
/// (no whitespace, comments or hints; MySQL, Oracle and DuckDB map theirs to <see cref="PgToken"/>). Such an item's output
/// column takes the column's own name, so a column rename that creates a view again from its rewritten text writes
/// <c>new AS old</c> there and the view keeps its output column (review of completion Phase 2 slice 1b).
/// <para>
/// Only the statement's own select list counts (each branch of a UNION, a parenthesised query): a derived table's, a CTE's or
/// a subquery's items are read by the query around them, whose references the rename follows (MySQL: <c>d.col</c> over
/// <c>(SELECT col …) d</c> is renamed too), so an alias there would break that reference. Where the tokens leave any doubt
/// (a word after the item that some engine takes as an alias) the answer is no, and the item is renamed alone as before.
/// </para>
/// </summary>
public static class SelectItems
{
    static readonly StringComparer Words = StringComparer.OrdinalIgnoreCase;

    /// <summary>Words between SELECT and its first item (MySQL's select options, Oracle's UNIQUE).</summary>
    static readonly HashSet<string> Options = new([
        "DISTINCT", "ALL", "UNIQUE", "DISTINCTROW", "HIGH_PRIORITY", "STRAIGHT_JOIN", "SQL_SMALL_RESULT", "SQL_BIG_RESULT", "SQL_BUFFER_RESULT",
        "SQL_NO_CACHE", "SQL_CACHE", "SQL_CALC_FOUND_ROWS",
    ], Words);

    /// <summary>Words that end an item and that no engine takes as an alias without AS (reserved in MySQL, Oracle and DuckDB alike).</summary>
    static readonly HashSet<string> Ends = new(["FROM", "INTO", "UNION", "EXCEPT", "INTERSECT", "WHERE", "GROUP", "ORDER", "HAVING"], Words);

    /// <summary>
    /// Words that end a select list when met walking back from a comma at the same depth: the comma is in another clause
    /// (GROUP BY a, col / ORDER BY / VALUES / SET / PARTITION BY / USING / RETURNING …).
    /// </summary>
    static readonly HashSet<string> OtherClause = new([
        "FROM", "WHERE", "GROUP", "BY", "ORDER", "HAVING", "ON", "USING", "VALUES", "SET", "PARTITION", "RETURNING", "LIMIT", "WINDOW",
        "QUALIFY", "INTO", "JOIN", "UNION", "EXCEPT", "INTERSECT", "MINUS", "WITH", "UPDATE", "INSERT", "DELETE", "MERGE",
    ], Words);

    static readonly HashSet<string> SetOperators = new(["UNION", "EXCEPT", "INTERSECT", "MINUS"], Words);

    static bool IsIdent(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;

    static bool P(IReadOnlyList<PgToken> toks, int i, string p) =>
        i >= 0 && i < toks.Count && toks[i].Kind is PgTokenKind.Punct or PgTokenKind.Operator && toks[i].Text == p;

    static bool W(IReadOnlyList<PgToken> toks, int i, string word) => i >= 0 && i < toks.Count && toks[i].Is(word);

    /// <summary>
    /// Token <paramref name="at"/> (an identifier: the last part of <c>col</c>, <c>t.col</c> or <c>s.t.col</c>) is a whole
    /// item of its statement's output select list, followed by no alias.
    /// </summary>
    public static bool IsUnaliasedOutputColumn(IReadOnlyList<PgToken> toks, int at)
    {
        if (at < 0 || at >= toks.Count || !IsIdent(toks[at])) return false;
        if (!EndsItem(toks, at + 1)) return false;
        var first = at;
        while (first >= 2 && P(toks, first - 1, ".") && IsIdent(toks[first - 2])) first -= 2;
        return StartsItem(toks, first - 1) && InOutputQuery(toks, first);
    }

    /// <summary>The <paramref name="offsets"/> (identifier tokens' starts) that <see cref="IsUnaliasedOutputColumn"/> holds for, on one token list.</summary>
    public static IReadOnlySet<int> UnaliasedOutputColumns(IReadOnlyList<PgToken> toks, IReadOnlyCollection<int> offsets)
    {
        var found = new HashSet<int>();
        if (offsets.Count == 0 || ByName(toks)) return found;
        var wanted = offsets as IReadOnlySet<int> ?? offsets.ToHashSet();
        for (var i = 0; i < toks.Count; i++)
            if (wanted.Contains(toks[i].Offset) && IsUnaliasedOutputColumn(toks, i)) found.Add(toks[i].Offset);
        return found;
    }

    /// <summary>
    /// The select-list facts a column rename's review lines read (OPEN-ITEMS 2026-12-07, see
    /// <c>Querithm.Contract.Providers.SelectListFacts</c>): items of any select list (but a subquery's in an expression), items that name the output (the first
    /// branch of the statement's own list), a view header's column list, and set operation ORDER BY items whose name the
    /// first branch gives an output column with AS.
    /// </summary>
    public static (IReadOnlySet<int> Items, IReadOnlySet<int> Naming, bool ColumnList, IReadOnlySet<int> OrderByAlias) Facts(IReadOnlyList<PgToken> toks, IReadOnlyCollection<int> offsets)
    {
        var items = new HashSet<int>();
        var naming = new HashSet<int>();
        var orderByAlias = new HashSet<int>();
        var wanted = offsets as IReadOnlySet<int> ?? offsets.ToHashSet();
        HashSet<string>? aliases = null;
        for (var i = 0; i < toks.Count; i++)
        {
            if (!wanted.Contains(toks[i].Offset) || !IsIdent(toks[i])) continue;
            if (EndsItem(toks, i + 1))
            {
                var first = i;
                while (first >= 2 && P(toks, first - 1, ".") && IsIdent(toks[first - 2])) first -= 2;
                if (StartsItem(toks, first - 1) && !InExpressionSubquery(toks, first))
                {
                    items.Add(toks[i].Offset);
                    if (InOutputQuery(toks, first) && InFirstBranch(toks, first)) naming.Add(toks[i].Offset);
                }
            }
            if (InSetOperationOrderBy(toks, i) is var order and >= 0 && InOutputQuery(toks, order))
            {
                aliases ??= FirstBranchAliases(toks);
                if (aliases.Contains(Unquote(toks[i]))) orderByAlias.Add(toks[i].Offset);
            }
        }
        return (items, naming, ViewNamesColumns(toks), orderByAlias);
    }

    /// <summary>Words before a "(" whose query gives a value: no engine reads a derived table there.</summary>
    static readonly HashSet<string> BeforeValue = new([
        "IN", "EXISTS", "ANY", "SOME", "SELECT", "WHERE", "AND", "OR", "NOT", "ON", "HAVING", "CASE", "WHEN", "THEN", "ELSE", "BETWEEN", "LIKE",
    ], Words);

    /// <summary>
    /// The item stands in a query used as a value: <c>(SELECT max(x) …)</c> in a select list, <c>IN (SELECT …)</c>,
    /// <c>= (SELECT …)</c>. Its select list names no column of the query around it. In doubt the answer is no.
    /// </summary>
    static bool InExpressionSubquery(IReadOnlyList<PgToken> toks, int at)
    {
        var depth = 0;
        for (var q = at - 1; q >= 0 && !P(toks, q, ";"); q--)
        {
            if (P(toks, q, ")")) depth++;
            else if (P(toks, q, "("))
            {
                if (depth > 0) { depth--; continue; }
                if (q == 0 || !(W(toks, q + 1, "SELECT") || W(toks, q + 1, "WITH"))) continue;
                var b = toks[q - 1];
                if (b.Kind == PgTokenKind.Word ? BeforeValue.Contains(b.Text) : b.Text is "=" or "<" or ">" or "<=" or ">=" or "<>" or "!=" or "+" or "-" or "*" or "/" or "||" || (b.Text == "," && StartsItem(toks, q - 1)))
                    return true;
            }
        }
        return false;
    }

    /// <summary>An identifier's name without its quotes (`x`, "x", [x]).</summary>
    static string Unquote(PgToken t) =>
        t.Kind == PgTokenKind.QuotedIdent && t.Text.Length >= 2 ? t.Text[1..^1].Replace(new string(t.Text[^1], 2), t.Text[^1].ToString(), StringComparison.Ordinal) : t.Text;

    /// <summary>
    /// Whether the item starting at <paramref name="at"/> (in the statement's own select list) is in its first branch: no set
    /// operator before it at its level, nor before a parenthesised branch holding it.
    /// </summary>
    static bool InFirstBranch(IReadOnlyList<PgToken> toks, int at)
    {
        var depth = 0;
        for (var q = at - 1; q >= 0; q--)
        {
            if (P(toks, q, ";")) break;
            if (P(toks, q, ")")) { depth++; continue; }
            if (P(toks, q, "("))
            {
                if (depth > 0) { depth--; continue; }
                var b = q - 1;
                if (b >= 0 && toks[b].Kind == PgTokenKind.Word && SetOperators.Contains(toks[b].Text)) return false;
                if ((W(toks, b, "ALL") || W(toks, b, "DISTINCT")) && b >= 1 && toks[b - 1].Kind == PgTokenKind.Word && SetOperators.Contains(toks[b - 1].Text)) return false;
                continue;
            }
            if (depth == 0 && toks[q].Kind == PgTokenKind.Word && SetOperators.Contains(toks[q].Text)) return false;
        }
        return true;
    }

    /// <summary>The output names the first branch of the statement's own select list gives with AS (MySQL stores every item so).</summary>
    static HashSet<string> FirstBranchAliases(IReadOnlyList<PgToken> toks)
    {
        var names = new HashSet<string>(Words);
        var select = -1;
        for (var i = 0; i < toks.Count && select < 0; i++)
            if (toks[i].Is("SELECT") && InOutputQuery(toks, i) && InFirstBranch(toks, i)) select = i;
        if (select < 0) return names;
        var depth = 0;
        for (var k = select + 1; k < toks.Count; k++)
        {
            if (P(toks, k, "(")) { depth++; continue; }
            if (P(toks, k, ")")) { if (--depth < 0) break; continue; }
            if (depth > 0) continue;
            if (P(toks, k, ";") || (toks[k].Kind == PgTokenKind.Word && Ends.Contains(toks[k].Text))) break;
            if (W(toks, k, "AS") && k + 1 < toks.Count && IsIdent(toks[k + 1]) && (k + 2 >= toks.Count || P(toks, k + 2, ",") || EndsItem(toks, k + 2)))
                names.Add(Unquote(toks[k + 1]));
        }
        return names;
    }

    /// <summary>The statement is CREATE … VIEW name (columns) AS …: the list names the view's output columns.</summary>
    static bool ViewNamesColumns(IReadOnlyList<PgToken> toks)
    {
        for (var i = 0; i < Math.Min(toks.Count, 32); i++)
        {
            if (toks[i].Is("SELECT") || toks[i].Is("AS")) return false;
            if (!toks[i].Is("VIEW")) continue;
            var k = i + 1;
            if (W(toks, k, "IF") && W(toks, k + 1, "NOT") && W(toks, k + 2, "EXISTS")) k += 3;
            if (k >= toks.Count || !IsIdent(toks[k])) return false;
            while (k + 2 < toks.Count && P(toks, k + 1, ".") && IsIdent(toks[k + 2])) k += 2;
            return P(toks, k + 1, "(");
        }
        return false;
    }

    /// <summary>
    /// DuckDB's <c>UNION [ALL] BY NAME</c> matches branches by their output names, so an alias on one branch and not on
    /// another (a <c>*</c>) would split the column in two: a text with it gets no alias (review of 2026-12-07).
    /// </summary>
    static bool ByName(IReadOnlyList<PgToken> toks)
    {
        for (var i = 1; i + 1 < toks.Count; i++)
            if (toks[i].Is("BY") && toks[i + 1].Is("NAME")
                && (SetOperators.Contains(toks[i - 1].Text) || ((toks[i - 1].Is("ALL") || toks[i - 1].Is("DISTINCT")) && i >= 2 && SetOperators.Contains(toks[i - 2].Text))))
                return true;
        return false;
    }

    /// <summary>
    /// The <paramref name="offsets"/> (identifier tokens' starts) in the ORDER BY of the statement's own set operation: at
    /// the depth of the output query (<see cref="InOutputQuery"/>), after ORDER BY, with a UNION / EXCEPT / INTERSECT /
    /// MINUS at the same depth before it.
    /// </summary>
    public static IReadOnlySet<int> SetOperationOrderItems(IReadOnlyList<PgToken> toks, IReadOnlyCollection<int> offsets)
    {
        var found = new HashSet<int>();
        if (offsets.Count == 0) return found;
        var wanted = offsets as IReadOnlySet<int> ?? offsets.ToHashSet();
        for (var i = 0; i < toks.Count; i++)
            if (wanted.Contains(toks[i].Offset) && IsIdent(toks[i]) && InSetOperationOrderBy(toks, i) is var order and >= 0 && InOutputQuery(toks, order)) found.Add(toks[i].Offset);
        return found;
    }

    /// <summary>
    /// The index of the ORDER whose set operation's ORDER BY holds <paramref name="at"/>, or -1. A call's or a grouping
    /// parenthesis inside the ORDER BY (<c>ORDER BY lower(col)</c>) is walked out of (OPEN-ITEMS 2026-12-07); a query's
    /// opening parenthesis ends the walk.
    /// </summary>
    static int InSetOperationOrderBy(IReadOnlyList<PgToken> toks, int at)
    {
        var depth = 0;
        var order = -1;
        for (var q = at - 1; q >= 0; q--)
        {
            if (P(toks, q, ";")) break;
            if (P(toks, q, ")"))
            {
                // ( … UNION … ) ORDER BY col: the parenthesised query the ORDER BY follows is a set operation.
                if (order >= 0 && depth == 0 && W(toks, q + 1, "ORDER") && SetOperationInside(toks, q)) return order;
                depth++;
                continue;
            }
            if (P(toks, q, "("))
            {
                if (depth > 0) { depth--; continue; }
                // The start of the query holding it; a call's or an expression's parenthesis before ORDER BY is met is left.
                if (order >= 0 || W(toks, q + 1, "SELECT") || W(toks, q + 1, "WITH") || P(toks, q + 1, "(")) break;
                continue;
            }
            if (depth != 0 || toks[q].Kind != PgTokenKind.Word) continue;
            if (order < 0)
            {
                if (toks[q].Is("BY") && W(toks, q - 1, "ORDER")) order = q - 1;
                else if (toks[q].Is("SELECT") || toks[q].Is("WHERE") || toks[q].Is("FROM")) return -1; // not in a trailing ORDER BY
            }
            else if (SetOperators.Contains(toks[q].Text)) return order;
        }
        return -1;
    }

    /// <summary>A set operator directly inside the parentheses that close at <paramref name="close"/> (not in a deeper subquery).</summary>
    static bool SetOperationInside(IReadOnlyList<PgToken> toks, int close)
    {
        var open = Open(toks, close);
        var depth = 0;
        for (var q = open + 1; q > 0 && q < close; q++)
        {
            if (P(toks, q, "(")) depth++;
            else if (P(toks, q, ")")) depth--;
            else if (depth == 0 && toks[q].Kind == PgTokenKind.Word && SetOperators.Contains(toks[q].Text)) return true;
        }
        return false;
    }

    /// <summary>What follows the item: the end, a comma or closing parenthesis, or a word no engine reads as an alias.</summary>
    static bool EndsItem(IReadOnlyList<PgToken> toks, int next)
    {
        if (next >= toks.Count) return true;
        var t = toks[next];
        if (P(toks, next, ",") || P(toks, next, ")") || P(toks, next, ";")) return true;
        if (t.Kind != PgTokenKind.Word) return false; // an operator, a quoted alias, a string alias (MySQL), a call
        if (Ends.Contains(t.Text)) return true;
        // Oracle: SELECT col BULK COLLECT INTO …; a set operator MINUS before a query. Anything else may be an alias.
        return (t.Is("BULK") && W(toks, next + 1, "COLLECT")) || (t.Is("MINUS") && (W(toks, next + 1, "SELECT") || P(toks, next + 1, "(")));
    }

    /// <summary>What precedes the item: SELECT (with its options or DISTINCT ON (…)), or a comma of the same select list.</summary>
    static bool StartsItem(IReadOnlyList<PgToken> toks, int prev)
    {
        if (prev < 0) return false;
        if (W(toks, prev, "SELECT")) return true;
        if (toks[prev].Kind == PgTokenKind.Word && Options.Contains(toks[prev].Text))
        {
            var q = prev;
            while (q >= 0 && toks[q].Kind == PgTokenKind.Word && Options.Contains(toks[q].Text)) q--;
            return W(toks, q, "SELECT");
        }
        if (P(toks, prev, ")"))
        {
            // DuckDB / PostgreSQL: SELECT DISTINCT ON (a, b) col.
            var open = Open(toks, prev);
            return open >= 3 && W(toks, open - 1, "ON") && W(toks, open - 2, "DISTINCT") && W(toks, open - 3, "SELECT");
        }
        if (!P(toks, prev, ",")) return false;
        var depth = 0;
        for (var q = prev - 1; q >= 0; q--)
        {
            if (P(toks, q, ")")) depth++;
            else if (P(toks, q, "("))
            {
                if (depth == 0) return false; // a call's or a list's comma: f(a, col), IN (a, col), VALUES (a, col)
                depth--;
            }
            else if (depth == 0 && P(toks, q, ";")) return false;
            else if (depth == 0 && toks[q].Kind == PgTokenKind.Word)
            {
                if (toks[q].Is("SELECT")) return true;
                if (OtherClause.Contains(toks[q].Text)) return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Every parenthesis still open at <paramref name="at"/> (back to the statement's start) opens a query whose rows are the
    /// statement's own: the view's <c>AS (SELECT …)</c>, a UNION branch, a nested one of those. A derived table, a CTE, a
    /// subquery or a call is not.
    /// </summary>
    static bool InOutputQuery(IReadOnlyList<PgToken> toks, int at)
    {
        var depth = 0;
        for (var q = at - 1; q >= 0; q--)
        {
            if (P(toks, q, ";")) break;
            if (P(toks, q, ")")) depth++;
            else if (P(toks, q, "("))
            {
                if (depth > 0) { depth--; continue; }
                if (!OutputQueryParen(toks, q)) return false;
            }
        }
        return true;
    }

    static bool OutputQueryParen(IReadOnlyList<PgToken> toks, int open)
    {
        if (!(W(toks, open + 1, "SELECT") || W(toks, open + 1, "WITH") || P(toks, open + 1, "("))) return false;
        var b = open - 1;
        if (b < 0 || P(toks, b, ";") || P(toks, b, "(")) return true; // the statement itself, or nested (the walk checks the outer one)
        if (toks[b].Kind == PgTokenKind.Word && SetOperators.Contains(toks[b].Text)) return true;
        if ((W(toks, b, "ALL") || W(toks, b, "DISTINCT")) && b >= 1 && toks[b - 1].Kind == PgTokenKind.Word && SetOperators.Contains(toks[b - 1].Text)) return true;
        return W(toks, b, "AS") && ViewHeader(toks, b);
    }

    /// <summary>The AS at <paramref name="asAt"/> follows CREATE … VIEW [IF NOT EXISTS] name [(columns)], not a CTE's name.</summary>
    static bool ViewHeader(IReadOnlyList<PgToken> toks, int asAt)
    {
        var k = asAt - 1;
        if (P(toks, k, ")")) k = Open(toks, k) - 1; // the view's column list
        if (k < 0 || !IsIdent(toks[k])) return false;
        while (k >= 2 && P(toks, k - 1, ".") && IsIdent(toks[k - 2])) k -= 2;
        if (W(toks, k - 1, "EXISTS") && W(toks, k - 2, "NOT") && W(toks, k - 3, "IF")) k -= 3;
        return W(toks, k - 1, "VIEW");
    }

    /// <summary>The index of the "(" that the ")" at <paramref name="close"/> closes, or -1.</summary>
    static int Open(IReadOnlyList<PgToken> toks, int close)
    {
        var depth = 0;
        for (var q = close; q >= 0; q--)
        {
            if (P(toks, q, ")")) depth++;
            else if (P(toks, q, "(") && --depth == 0) return q;
        }
        return -1;
    }
}
