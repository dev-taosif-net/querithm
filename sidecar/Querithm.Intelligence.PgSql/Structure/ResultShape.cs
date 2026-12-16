using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// Grid-edit audit: shapes of a row-returning statement whose column origins cannot be trusted to name the row a key
/// identifies. PostgreSQL (table OID) and SQLite (base table name) give every alias of a self-join the same table, and
/// SQLite names the leftmost query's table for every column of a UNION. Read from the engine's own tokens (never a regular
/// expression over the text): a set operator, a table read more than once, or a view the driver sees through, refuses
/// editing, unless the statement has the one shape proven exact. Losing an edit is acceptable, a wrong row is not.
/// <para>
/// A subquery used as a value or a condition — in the select list, or after WHERE, HAVING, ORDER BY — of a SELECT whose FROM
/// list has ended is left out, because it cannot change which row a result row is. Its tables feed no result column (the
/// drivers report no origin for an expression; SQLite's does for a select-list subquery, see <c>selectListTraced</c>) and
/// add no rows, so <c>SELECT * FROM t WHERE v = (SELECT max(v) FROM t)</c> is as editable as <c>SELECT * FROM t</c>.
/// </para>
/// <para>
/// The proven shape (completion audit Phase 2 slice 1c): <c>SELECT e.* FROM emp e JOIN emp m ON m.id = e.manager_id</c>.
/// Every output column is <c>alias.column</c>, <c>alias.*</c> or an expression over such columns, all of ONE alias that is
/// itself a table in the statement's own FROM list. Whatever the joins do, a result row then holds one row of that item or,
/// after an outer join, none, so the key is that row's. It is an allow-list, read token by token (<see cref="OneTable"/>):
/// what it does not know keeps the refusal. (The first version listed what was wrong instead; a random query generator
/// found a dozen more ways to show another row: <c>RightRow</c> in the tests.)
/// </para>
/// </summary>
public static class ResultShape
{
    /// <summary>Where the origins of a result's columns come from, so what must be ruled out.</summary>
    public enum Tracing
    {
        /// <summary>Querithm predicts them from the text (Oracle, DuckDB: <see cref="ResultTracer"/>).</summary>
        Predicted,
        /// <summary>The driver names each column's table, also through a derived table, a CTE or a LATERAL subquery (PostgreSQL, CockroachDB, SQLite).</summary>
        ByTable,
        /// <summary>The driver names the table and the FROM alias (MySQL, MariaDB, TiDB): a self-join is told apart by it, except inside a derived table or a CTE.</summary>
        ByAlias,
    }

    static HashSet<string> Words(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Clause words that end a FROM list at its own nesting level (a comma after them is no longer a table), where the
    /// dialect reserves them: elsewhere the word may be an alias (<c>FROM emp window, emp b</c> on SQLite).
    /// </summary>
    static readonly HashSet<string> EndsFrom = Words("WHERE GROUP HAVING ORDER LIMIT OFFSET FETCH WINDOW QUALIFY RETURNING FOR SELECT");

    /// <summary>The words that open a query inside parentheses (a subquery, a CTE body, a derived table).</summary>
    static readonly HashSet<string> Opens = Words("SELECT WITH VALUES FROM TABLE");

    /// <summary>The words that open a data-modifying CTE.</summary>
    static readonly HashSet<string> Modifies = Words("INSERT UPDATE DELETE MERGE UPSERT");

    /// <summary>Words between the one that introduces a table and its name.</summary>
    static readonly HashSet<string> BeforeName = Words("ONLY LATERAL OR ROLLBACK ABORT REPLACE FAIL IGNORE LOW_PRIORITY QUICK HIGH_PRIORITY DELAYED INTO");

    static bool P(PgToken t, string punct) => t.Kind is PgTokenKind.Punct or PgTokenKind.Operator && t.Text == punct;
    static bool IsName(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;

    /// <summary>Why a result of <paramref name="code"/> cannot be edited (without the "Read-only: " prefix), or null.</summary>
    /// <param name="code">The statement's tokens, whitespace and comments left out.</param>
    /// <param name="views">For an engine whose driver may name the tables under a view instead of the view: the schema, whose views are then refused; null elsewhere.</param>
    /// <param name="selectListTraced">
    /// The driver traces a subquery in the select list to that subquery's column, so it names its table as FROM does and
    /// is not set aside. SQLite does: <c>SELECT id, (SELECT name FROM t p WHERE p.id = t.id + 1) FROM t</c> reports the
    /// second column as t.name, and the grid wrote the next row's name into this row's (regression). Its WHERE, HAVING
    /// and ORDER BY subqueries feed no column and stay aside.
    /// </param>
    public static string? EditRefusal(IReadOnlyList<PgToken> code, PgCompletionRules rules, Tracing tracing, SchemaSnapshot? views = null, bool selectListTraced = false)
    {
        // Per open parenthesis: does it hold a query (so FROM there lists tables, not EXTRACT(x FROM y)), and is a FROM
        // list open at that level (so a comma starts another table).
        // Selecting: the level has read its SELECT keyword. Aside: the level is, or lies inside, a subquery used as a value
        // or a condition, whose tables and set operators say nothing about the rows of the result. FromSeen: the level's
        // select list has ended (its FROM came).
        var frames = new List<Frame> { new(true, false, false, false, false) };
        var tables = new List<int>();
        bool nested = false, lateral = false;
        string? combined = null;
        for (var i = 0; i < code.Count && combined == null; i++)
        {
            var t = code[i];
            var prev = i > 0 ? code[i - 1] : default;
            var here = frames[^1];
            if (P(t, "("))
            {
                var next = i + 1 < code.Count ? code[i + 1] : default;
                // Where a table may stand: FROM (a JOIN b), JOIN (…), a comma or another parenthesis inside a FROM list.
                var slot = here.Query && (prev.Is("FROM") || prev.Is("JOIN") || prev.Is("STRAIGHT_JOIN") || prev.Is("LATERAL") || prev.Is("ONLY") || (here.InFrom && (P(prev, ",") || P(prev, "("))));
                if (next.Kind == PgTokenKind.Word && (Opens.Contains(next.Text) || (Modifies.Contains(next.Text) && (prev.Is("AS") || prev.Is("MATERIALIZED")))))
                {
                    var aside = here.Aside || AsAValue(frames, selectListTraced);
                    nested |= !aside;
                    frames.Add(new(true, false, false, aside, false));
                }
                else if (slot)
                {
                    frames.Add(new(true, true, false, here.Aside, true));
                    Count(i + 1);
                }
                // Parentheses around an operand, ((SELECT …)) or f((SELECT …)): the query inside is a value wherever these are.
                else frames.Add(new(P(next, "("), false, P(next, "(") && AsAValue(frames, selectListTraced), here.Aside, true));
                continue;
            }
            if (P(t, ")"))
            {
                if (frames.Count > 1) frames.RemoveAt(frames.Count - 1);
                continue;
            }
            // SELECT x AS select: the word after AS in a select list is a name.
            if (t.Kind == PgTokenKind.Word && prev.Is("AS") && here is { Selecting: true, FromSeen: false }) continue;
            if (!here.Aside && (t.Is("UNION") || t.Is("INTERSECT") || t.Is("EXCEPT"))) combined = $"the query combines several queries ({t.Text.ToUpperInvariant()})";
            if (!here.Query) continue;
            lateral |= !here.Aside && here.InFrom && t.Is("LATERAL");
            if (t.Is("SELECT")) frames[^1] = here with { Selecting = true, InFrom = false, FromSeen = false };
            else if (t.Is("FROM") || t.Is("JOIN") || (t.Is("STRAIGHT_JOIN") && here.FromSeen) || (t.Is("USING") && i + 1 < code.Count && !P(code[i + 1], "(")))
            {
                frames[^1] = here with { InFrom = true, FromSeen = true };
                Count(i + 1);
            }
            else if (here.InFrom && P(t, ",")) Count(i + 1);
            // The target of a statement whose RETURNING list may show it beside another read of the same table, and TABLE t.
            else if (t.Is("UPDATE") || t.Is("INTO") || t.Is("TABLE")) Count(i + 1);
            else if (here.InFrom && t.Kind == PgTokenKind.Word && EndsFrom.Contains(t.Text) && StatementStructure.Reserves(rules, t.Text)) frames[^1] = here with { InFrom = false };
        }
        // A table read twice before the set operator names the more useful reason.
        if (Repeated(code, rules, tables) is { } twice && (tracing != Tracing.ByAlias || nested) && (combined != null || OneTable(code, rules) == null))
            return $"the same table ({NameAt(code, twice, rules)}) appears more than once in the query";
        if (combined != null) return combined;
        if (views != null && ViewRefusal(code, rules, views, tables) is { } view) return view;
        // LEFT JOIN LATERAL (SELECT e.name) d: e's column by its origin, NULL where the join found nothing.
        if (lateral && tracing != Tracing.Predicted && OneTable(code, rules) == null) return "the query reads a LATERAL subquery, whose columns may be those of a table beside it";
        // Measured: MySQL 8.4 gives a subquery's alias for the column's own name ((SELECT mgr AS name FROM emp) d → emp.name),
        // MariaDB 11.8 the subquery's alias for the table ((SELECT … FROM emp) dept → dept.id).
        if (nested && tracing == Tracing.ByAlias && OneTable(code, rules) == null) return "its columns come through a subquery or CTE in FROM, and the server does not say which table's";
        return null;

        void Count(int at)
        {
            if (!frames[^1].Aside && TableAt(code, at, rules) is { } table) tables.Add(table);
        }
    }

    /// <summary>One open parenthesis (the first is the statement itself).</summary>
    readonly record struct Frame(bool Query, bool InFrom, bool Selecting, bool Aside, bool FromSeen);

    /// <summary>
    /// Whether a query opening here is a value or a condition of the SELECT around it: that SELECT — looking out through
    /// the parentheses of expressions and function calls — has read its SELECT keyword and is not inside its FROM list.
    /// A CTE body comes before the SELECT keyword, a derived table inside the FROM list, and a statement that begins with
    /// a parenthesis or is not a SELECT never reads the keyword: none of them is one. With <paramref name="selectListTraced"/>
    /// a query in the select list (before its FROM) is not one either.
    /// </summary>
    static bool AsAValue(List<Frame> frames, bool selectListTraced)
    {
        for (var k = frames.Count - 1; k >= 0; k--)
            if (frames[k].Query) return frames[k].Selecting && !frames[k].InFrom && (!selectListTraced || frames[k].FromSeen);
        return false;
    }

    /// <summary>
    /// The token of the (last part of the) table name a FROM / JOIN / comma item at <paramref name="i"/> names; null for a
    /// subquery or a function. SQLite also takes a string for a name there.
    /// </summary>
    static int? TableAt(IReadOnlyList<PgToken> code, int i, PgCompletionRules rules)
    {
        bool Name(int k) => k < code.Count && (IsName(code[k]) || (rules.Dialect == Dialect.Sqlite && code[k].Kind == PgTokenKind.String));
        while (i < code.Count && code[i].Kind == PgTokenKind.Word && BeforeName.Contains(code[i].Text)) i++;
        if (!Name(i)) return null;
        while (i + 2 < code.Count && P(code[i + 1], ".") && Name(i + 2)) i += 2;
        // name( … ) is a table function, not a table.
        return i + 1 < code.Count && P(code[i + 1], "(") ? null : i;
    }

    /// <summary>A name token's text without its quotes.</summary>
    static string NameAt(IReadOnlyList<PgToken> code, int i, PgCompletionRules rules) => code[i] switch
    {
        { Kind: PgTokenKind.QuotedIdent } t => rules.Unquote(t.Text),
        { Kind: PgTokenKind.String, Text.Length: >= 2 } t => t.Text[1..^1].Replace("''", "'"),
        var t => t.Text,
    };

    /// <summary>The first use of the first name that <paramref name="tables"/> holds twice: by the name alone, in any case and whatever schema is written before it.</summary>
    static int? Repeated(IReadOnlyList<PgToken> code, PgCompletionRules rules, List<int> tables)
    {
        var first = new Dictionary<string, int>(Same);
        foreach (var at in tables)
            if (!first.TryAdd(NameAt(code, at, rules), at)) return first[NameAt(code, at, rules)];
        return null;
    }

    /// <summary>
    /// Why a result that reads a view cannot be edited, for the engines whose driver may name the tables under a view
    /// instead of the view (SQLite, CockroachDB; MySQL and TiDB through a derived table): the view may join a table with
    /// itself, or with a table beside it, so a column's table says nothing about which row it is from. <c>SELECT * FROM v</c>
    /// over a self-join was editable on SQLite and wrote the next row's name into the row shown. A view that only picks the
    /// rows of one table (<see cref="OneTable"/>) or stands in a condition costs nothing; a text that names a view and is not
    /// read completely is refused.
    /// </summary>
    static string? ViewRefusal(IReadOnlyList<PgToken> code, PgCompletionRules rules, SchemaSnapshot snapshot, List<int> tables)
    {
        var views = snapshot.Objects.Where(o => o.Kind == ObjectKind.View).ToLookup(o => o.Name, Same);
        if (views.Count == 0) return null;
        // Whatever schema an unqualified name reaches: SQLite looks in temp first, CockroachDB along its search path.
        SnapObject? Named(string name, string? schema) => views[name].FirstOrDefault(v => schema == null || Same.Equals(schema, v.Schema));
        SnapObject? view = null;
        foreach (var at in tables)
            if ((view = Named(NameAt(code, at, rules), at >= 2 && P(code[at - 1], ".") ? NameAt(code, at - 2, rules) : null)) != null) break;
        if (view == null)
        {
            for (var i = 0; i < code.Count && view == null; i++)
                if (IsName(code[i]) || code[i].Kind == PgTokenKind.String) view = Named(NameAt(code, i, rules), null);
            if (view == null || Complete(StatementScope.Read(code, rules).Structure)) return null;
        }
        if (OneTable(code, rules) is { } item && Named(item.Name!, item.Schema) == null) return null;
        return snapshot.Objects.Any(o => o.Kind == ObjectKind.Table && Same.Equals(o.Name, view.Name))
            ? $"{view.Schema}.{view.Name} is a view with a table's name — write the table with its schema to edit it"
            : $"{view.Schema}.{view.Name} is a view";
    }

    /// <summary>Every clause at every level was read.</summary>
    static bool Complete(StatementStructure structure)
    {
        foreach (var level in structure.Levels)
            foreach (var operand in level.Operands)
                if (operand.Unread >= 0) return false;
        return true;
    }

    /// <summary>
    /// The one table in the statement's own FROM list that every output column comes from, or null when that is not proven.
    /// Proven means: the statement is one SELECT whose every clause at every level was read, its FROM merges no columns, the
    /// item is a table by its name and no CTE of the statement has that name (whatever the dialect says about which CTE is
    /// visible where), no other item has its alias, and every token of the select list is known: <c>alias.column</c>,
    /// <c>alias.*</c>, literals, operators, calls, and the reserved words of CASE, CAST, AND … around them. A bare word, a
    /// string before a dot (SQLite reads <c>'m'.'name'</c> as a column) and a subquery are not.
    /// </summary>
    static ScopeItem? OneTable(IReadOnlyList<PgToken> code, PgCompletionRules rules)
    {
        if (code.Count == 0 || !(code[0].Is("SELECT") || code[0].Is("WITH"))) return null;
        var scope = StatementScope.Read(code, rules);
        var structure = scope.Structure;
        if (!Complete(structure)) return null;
        // Merged columns may be either side's: SQLite gives `e.*` the other side's value after a RIGHT JOIN … USING.
        if (structure.Levels[0].Ops is not [{ Verb: QueryVerb.Select, MergesColumns: false } op]
            || op.Clause(ClauseKind.SelectList) is not { } list || op.Clause(ClauseKind.From) is not { } from || from.Start < list.Start) return null;
        // Each name a qualifier may be, and the one item that has it (null: several do).
        var exposed = new Dictionary<string, ScopeItem?>(Same);
        foreach (var item in op.Items)
            if ((item.Alias ?? item.Name) is { } name && !exposed.TryAdd(name, item)) exposed[name] = null;
        ScopeItem? only = null;
        foreach (var item in structure.ItemsOf(list))
        {
            var ok = item.Kind switch
            {
                SelectItemKind.QualifiedStar => item.Chain.Count == 1 && Take(item.Chain[0]),
                SelectItemKind.Column => item.Chain.Count == 2 && Take(item.Chain[0]),
                SelectItemKind.Expression => Expression(item.ExpressionStart, item.ExpressionEnd),
                _ => false, // * gives the columns of every item
            };
            if (!ok) return null;
        }
        if (only is not { Kind: ScopeItemKind.Table, ColumnNames: null }) return null;
        foreach (var cte in scope.CteDefinitions)
            if (Same.Equals(scope.NameOf(cte), only.Name)) return null;
        return only;

        // The qualifier names exactly one FROM item, the same for the whole select list.
        bool Take(int qualifier)
        {
            if (exposed.GetValueOrDefault(scope.NameOf(qualifier)) is not { } named || (only != null && !ReferenceEquals(only, named))) return false;
            only = named;
            return true;
        }

        bool Expression(int start, int end)
        {
            var cases = 0;
            for (var i = start; i < end; i++)
            {
                var t = scope.TokenAt(i);
                var next = i + 1 < end ? scope.TokenAt(i + 1) : default;
                if (t.IsP("("))
                {
                    if (structure.OperandAt(i + 1) != op) return false; // a subquery
                    continue;
                }
                if (!t.IsIdent)
                {
                    if (t.Kind == PgTokenKind.String && next.IsP(".")) return false;
                    if (t.Kind is PgTokenKind.Operator or PgTokenKind.Punct && (t.Text.Contains('.') || t.Text is "[" or "]" or "{" or "}" || t.IsDbLink)) return false;
                    if (t.IsP("::"))
                    {
                        if (!next.IsIdent) return false;
                        i++; // x::text, x::varchar(50)
                    }
                    continue;
                }
                if (next.IsP("("))
                {
                    if (t.Kind == PgTokenKind.Word && Casts.Contains(t.Text) && CastEnd(i + 1, end) is var cast && cast.As > 0)
                    {
                        // CAST(… AS type): the type's words stand for nothing in the row.
                        if (!Expression(i + 2, cast.As)) return false;
                        i = cast.Close;
                    }
                    continue; // f( … ), IN ( … ): what is inside is read next
                }
                if (next.IsP(".*"))
                {
                    if (!Take(i)) return false;
                    i++;
                    continue;
                }
                if (next.IsP("."))
                {
                    if (i + 2 >= end || !(scope.TokenAt(i + 2).IsIdent || scope.TokenAt(i + 2).IsP("*")) || !Take(i)) return false;
                    i += 2;
                    if (i + 1 < end && (scope.TokenAt(i + 1).IsP(".") || scope.TokenAt(i + 1).IsP("("))) return false;
                    continue;
                }
                if (t.Kind != PgTokenKind.Word) return false;
                // CASE … END, with its words only while a CASE is open: some dialects read END as a name elsewhere.
                if (t.Is("CASE")) { cases++; continue; }
                if (cases > 0 && (t.Is("WHEN") || t.Is("THEN") || t.Is("ELSE"))) continue;
                if (cases > 0 && t.Is("END")) { cases--; continue; }
                if ((t.Is("PARTITION") || t.Is("ORDER")) && next.Is("BY")) { i++; continue; }
                if (!(Known.Contains(t.Text) && structure.IsReserved(t.Text))) return false;
            }
            return cases == 0;
        }

        // The AS of a cast whose '(' is at open, and its closing ')'.
        (int As, int Close) CastEnd(int open, int end)
        {
            var close = Math.Min(structure.CloseOf(open), end);
            for (var i = open + 1; i < close && close < end; i++)
            {
                if (scope.TokenAt(i).IsP("(")) { i = structure.CloseOf(i); continue; }
                if (scope.TokenAt(i).Is("AS")) return (i, close);
            }
            return (-1, close);
        }
    }

    static readonly HashSet<string> Casts = Words("CAST TRY_CAST");

    /// <summary>Words of an expression that stand for no column, where the dialect reserves them.</summary>
    static readonly HashSet<string> Known = Words("AND OR NOT NULL IS IN LIKE ILIKE BETWEEN ESCAPE TRUE FALSE DISTINCT ASC DESC");
}
