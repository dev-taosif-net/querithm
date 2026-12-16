using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// Grid-edit audit: shapes of a row-returning statement whose column origins cannot be trusted to name the row a key
/// identifies. PostgreSQL (table OID) and SQLite (base table name) give every alias of a self-join the same table, and
/// SQLite names the leftmost query's table for every column of a UNION. Read from the engine's own tokens (never a regular
/// expression over the text): a set operator, or a table read more than once in a FROM / JOIN (CTEs and derived tables
/// included), refuses editing. Conservative by design: a refusal only costs an edit.
/// <para>
/// A subquery used as a value or a condition — in the select list, or after WHERE, HAVING, ORDER BY — of a SELECT whose FROM
/// list has ended is left out, because it cannot change which row a result row is. Its tables feed no result column (the
/// drivers report no origin for an expression; SQLite's does for a select-list subquery, see <c>selectListTraced</c>) and
/// add no rows, so <c>SELECT * FROM t WHERE v = (SELECT max(v) FROM t)</c> is as editable as <c>SELECT * FROM t</c>.
/// </para>
/// <para>
/// A name seen twice is looked at once more through the statement's scope (completion audit Phase 2 slice 1c). It is not
/// one table read twice when each use is written with another schema, or when one of the two is a CTE of that name. And one
/// table read twice is still exact when a single FROM item of the statement's own SELECT gives every output column that can
/// be the table's (<c>SELECT e.* FROM emp e JOIN emp m ON m.id = e.manager_id</c>): all of them come from that item's row —
/// whatever the joins do, a result row holds one row of it or, after an outer join, none — so the key is that row's.
/// </para>
/// </summary>
public static class ResultShape
{
    static HashSet<string> Words(string words) => new(words.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>Clause words that end a FROM list at its own nesting level (a comma after them is no longer a table).</summary>
    static readonly HashSet<string> EndsFrom = Words("WHERE GROUP HAVING ORDER LIMIT OFFSET FETCH WINDOW QUALIFY RETURNING FOR SELECT VALUES SET");

    /// <summary>The words that open a query inside parentheses (a subquery, a CTE body, a derived table).</summary>
    static readonly HashSet<string> Opens = Words("SELECT WITH VALUES FROM TABLE");

    static bool P(PgToken t, string punct) => t.Kind is PgTokenKind.Punct or PgTokenKind.Operator && t.Text == punct;
    static bool IsName(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;

    /// <summary>Why a result of <paramref name="code"/> cannot be edited (without the "Read-only: " prefix), or null.</summary>
    /// <param name="code">The statement's tokens, whitespace and comments left out.</param>
    /// <param name="selectListTraced">
    /// The driver traces a subquery in the select list to that subquery's column, so it names its table as FROM does and
    /// is not set aside. SQLite does: <c>SELECT id, (SELECT name FROM t p WHERE p.id = t.id + 1) FROM t</c> reports the
    /// second column as t.name, and the grid wrote the next row's name into this row's (regression). Its WHERE, HAVING
    /// and ORDER BY subqueries feed no column and stay aside.
    /// </param>
    public static string? EditRefusal(IReadOnlyList<PgToken> code, PgCompletionRules rules, bool selectListTraced = false)
    {
        // Per open parenthesis: does it hold a query (so FROM there lists tables, not EXTRACT(x FROM y)), and is a FROM
        // list open at that level (so a comma starts another table).
        // Selecting: the level has read its SELECT keyword. Aside: the level is, or lies inside, a subquery used as a value
        // or a condition, whose tables and set operators say nothing about the rows of the result. FromSeen: the level's
        // select list has ended (its FROM came).
        var frames = new List<Frame> { new(true, false, false, false, false) };
        var tables = new List<int>();
        for (var i = 0; i < code.Count; i++)
        {
            var t = code[i];
            if (!frames[^1].Aside && (t.Is("UNION") || t.Is("INTERSECT") || t.Is("EXCEPT")))
                return Twice(code, rules, tables, selectListTraced) ?? $"the query combines several queries ({t.Text.ToUpperInvariant()})";
            if (P(t, "("))
            {
                var next = i + 1 < code.Count ? code[i + 1] : default;
                var prev = i > 0 ? code[i - 1] : default;
                var here = frames[^1];
                // Where a table may stand: FROM (a JOIN b), JOIN (…), a comma or another parenthesis inside a FROM list.
                var slot = here.Query && (prev.Is("FROM") || prev.Is("JOIN") || prev.Is("LATERAL") || (here.InFrom && (P(prev, ",") || P(prev, "("))));
                if (next.Kind == PgTokenKind.Word && Opens.Contains(next.Text)) frames.Add(new(true, false, false, here.Aside || AsAValue(frames, selectListTraced), false));
                else if (slot)
                {
                    frames.Add(new(true, true, false, here.Aside, true));
                    if (!here.Aside && TableAt(code, i + 1) is { } grouped) tables.Add(grouped);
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
            var frame = frames[^1];
            if (!frame.Query) continue;
            int? table = null;
            if (t.Is("SELECT")) frames[^1] = frame with { Selecting = true, InFrom = false, FromSeen = false };
            else if (t.Is("FROM") || t.Is("JOIN"))
            {
                if (t.Is("FROM")) frames[^1] = frame with { InFrom = true, FromSeen = true };
                table = TableAt(code, i + 1);
            }
            else if (frame.InFrom && P(t, ",")) table = TableAt(code, i + 1);
            else if (frame.InFrom && t.Kind == PgTokenKind.Word && EndsFrom.Contains(t.Text)) frames[^1] = frame with { InFrom = false };
            if (!frame.Aside && table is { } found) tables.Add(found);
        }
        return Twice(code, rules, tables, selectListTraced) ?? Returning(code, rules);
    }

    /// <summary>
    /// UPDATE t … FROM t m, DELETE FROM t USING t m, MERGE INTO t USING t m with a RETURNING list: it may show either side's
    /// columns as t's, and the walk above counts no target that stands outside a FROM list (found in slice 1c's review of
    /// what a key may name).
    /// </summary>
    static string? Returning(IReadOnlyList<PgToken> code, PgCompletionRules rules)
    {
        if (code.Count == 0 || code[0].Is("SELECT") || !code.Any(t => t.Is("RETURNING"))) return null;
        var scope = StatementScope.Read(code, rules);
        if (scope.Structure.Levels[0].Ops[0] is not { Verb: QueryVerb.Update or QueryVerb.Delete or QueryVerb.Merge } op) return null;
        var uses = new Dictionary<string, List<Use>>(Same);
        foreach (var item in op.Items)
            foreach (var table in item.Kind == ScopeItemKind.Table ? [item] : scope.TablesThrough(item))
            {
                if (!uses.TryGetValue(table.Name!, out var same)) uses[table.Name!] = same = [];
                same.Add(Use.Of(scope, table.NameIndex));
                if (MayBeOne(same)) return $"the same table ({NameAt(code, table.NameIndex, rules)}) appears more than once in the query";
            }
        return null;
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

    /// <summary>The token of the (last part of the) table name a FROM / JOIN / comma item at <paramref name="i"/> names; null for a subquery or a function.</summary>
    static int? TableAt(IReadOnlyList<PgToken> code, int i)
    {
        while (i < code.Count && (code[i].Is("ONLY") || code[i].Is("LATERAL"))) i++;
        if (i >= code.Count || !IsName(code[i])) return null;
        while (i + 2 < code.Count && P(code[i + 1], ".") && IsName(code[i + 2])) i += 2;
        // name( … ) is a table function, not a table.
        return i + 1 < code.Count && P(code[i + 1], "(") ? null : i;
    }

    /// <summary>
    /// Why a result that reads a view cannot be edited, for the engines whose driver reports the tables under a view instead
    /// of the view (SQLite; MySQL and TiDB, whose protocol documents it; CockroachDB, which plans a view as its query): the
    /// view may join a table with itself, or with a table beside it, so a column's table says nothing about which row it is
    /// from. Found while testing slice 1c: <c>SELECT * FROM v</c> over a self-join on SQLite was editable and wrote the
    /// next row's name into the row shown. Null when no view of <paramref name="snapshot"/> gives an output column.
    /// </summary>
    public static string? ViewRefusal(IReadOnlyList<PgToken> code, PgCompletionRules rules, SchemaSnapshot? snapshot, bool selectListTraced = false)
    {
        if (snapshot == null || code.Count == 0 || !snapshot.Objects.Any(o => o.Kind == ObjectKind.View)) return null;
        var scope = StatementScope.Read(code, rules);
        foreach (var item in Feeding(scope, selectListTraced))
            foreach (var table in item.Kind == ScopeItemKind.Table ? [item] : scope.TablesThrough(item))
            {
                // Also a view the search path could reach when the name is written alone; a table of that name is read first.
                var named = snapshot.Objects.Where(o => rules.RelationNames.Equals(o.Name, table.Name) && (table.Schema == null || rules.RelationNames.Equals(o.Schema, table.Schema))).ToList();
                if (named.Find(o => o.Kind == ObjectKind.View) is { } view && !named.Exists(o => o.Kind == ObjectKind.Table)) return $"{view.Schema}.{view.Name} is a view";
            }
        return null;
    }

    /// <summary>The FROM items whose columns may stand in the result as they are (all of the statement's when its shape is not read).</summary>
    static IEnumerable<ScopeItem> Feeding(StatementScope scope, bool selectListTraced)
    {
        var level = scope.Structure.Levels[0];
        if (level.Ops.Count != 1 || level.Ops[0] is not { Verb: QueryVerb.Select, Unread: < 0 } op || op.Clause(ClauseKind.SelectList) is not { } list) return scope.Items;
        var items = new HashSet<ScopeItem>();
        foreach (var item in scope.Structure.ItemsOf(list))
        {
            var (chain, parts) = (item.Chain, item.Kind == SelectItemKind.QualifiedStar ? item.Chain.Count : item.Chain.Count - 1);
            if (item.Kind == SelectItemKind.Expression)
            {
                var (start, end) = (item.ExpressionStart, item.ExpressionEnd);
                if (selectListTraced)
                    foreach (var inner in scope.Items)
                        if (inner.Kind == ScopeItemKind.Table && inner.NameIndex >= start && inner.NameIndex < end) items.Add(inner);
                while (end - start > 2 && scope.TokenAt(start).IsP("(") && scope.Structure.CloseOf(start) == end - 1) (start, end) = (start + 1, end - 1);
                // (v.name) is traced as v.name is; any other expression has no origin.
                chain = [];
                for (var i = start; i < end && scope.TokenAt(i).IsIdent && (i + 1 == end || scope.TokenAt(i + 1).IsP(".")); i += 2) chain = [.. chain, i];
                if (chain.Count == 0 || chain[^1] != end - 1) continue;
                parts = chain.Count - 1;
            }
            var named = parts > 0 ? op.Items.Where(i => ResultTracer.Exposes(scope, i, chain, parts)).ToList() : [];
            foreach (var i in named.Count == 1 ? named : op.Items) items.Add(i);
        }
        return items;
    }

    static string NameAt(IReadOnlyList<PgToken> code, int i, PgCompletionRules rules) => code[i].Kind == PgTokenKind.QuotedIdent ? rules.Unquote(code[i].Text) : code[i].Text;

    static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    /// <summary>The reason when one of <paramref name="tables"/> (name tokens, in text order) is read more than once and the rows shown may not be the key's.</summary>
    static string? Twice(IReadOnlyList<PgToken> code, PgCompletionRules rules, List<int> tables, bool selectListTraced)
    {
        // By the name alone, in any case: `public.t` and `t`, `t` and `"T"` count as one, so this errs on the safe side.
        var byName = new Dictionary<string, List<int>>(Same);
        var repeated = new List<List<int>>();
        foreach (var at in tables)
        {
            var name = NameAt(code, at, rules);
            if (!byName.TryGetValue(name, out var uses)) byName[name] = uses = [];
            uses.Add(at);
            if (uses.Count == 2) repeated.Add(uses);
        }
        if (repeated.Count == 0) return null;
        // Only a statement that repeats a name pays for its scope.
        var scope = StatementScope.Read(code, rules);
        Output? output = null;
        foreach (var uses in repeated)
        {
            if (!MayBeOne(uses.Select(i => Use.Of(scope, i)))) continue;
            output ??= new Output(scope, selectListTraced);
            if (!output.FromOneItem(uses)) return $"the same table ({NameAt(code, uses[0], rules)}) appears more than once in the query";
        }
        return null;
    }

    /// <summary>What a name in a FROM list reads: a CTE, or a table with the schema it was written with (null: the search path's).</summary>
    readonly record struct Use(int Cte, string? Schema)
    {
        public static Use Of(StatementScope scope, int nameIndex)
        {
            if (scope.ItemAt(nameIndex) is { Kind: ScopeItemKind.CteReference } cte) return new Use(cte.CteIndex, null);
            var qualified = nameIndex - 2 >= scope.First && scope.TokenAt(nameIndex - 1).IsP(".") && scope.TokenAt(nameIndex - 2).IsIdent;
            return new Use(-1, qualified ? scope.NameOf(nameIndex - 2) : null);
        }
    }

    /// <summary>
    /// Two of these uses of one name may read one table (or do read one CTE): not when one is a CTE and the other a table,
    /// nor when both are written with a schema and the schemas differ.
    /// </summary>
    static bool MayBeOne(IEnumerable<Use> uses)
    {
        var ctes = new HashSet<int>();
        var schemas = new HashSet<string>(Same);
        int tables = 0, unqualified = 0;
        foreach (var u in uses)
        {
            if (u.Cte >= 0) { if (!ctes.Add(u.Cte)) return true; continue; }
            tables++;
            if (u.Schema == null) unqualified++;
            else if (!schemas.Add(u.Schema)) return true;
        }
        return unqualified > 0 && tables > 1;
    }

    /// <summary>The FROM items that the output columns of the statement's own SELECT name.</summary>
    sealed class Output
    {
        readonly StatementScope _scope;
        readonly bool _selectListTraced;
        /// <summary>Null: not known, so any column may be any table's.</summary>
        readonly HashSet<ScopeItem>? _items;

        public Output(StatementScope scope, bool selectListTraced)
        {
            (_scope, _selectListTraced) = (scope, selectListTraced);
            _items = Read();
        }

        /// <summary>
        /// Every output column that can be the table's comes from one plain FROM item: of the items the output names, at
        /// most one reads the table, and it is the table itself — not a CTE or derived table, which may join it with itself.
        /// </summary>
        public bool FromOneItem(List<int> uses)
        {
            if (_items == null) return false;
            var names = uses.Select(i => _scope.NameOf(i)).ToHashSet(Same);
            var ctes = uses.Select(i => Use.Of(_scope, i).Cte).Where(c => c >= 0).ToHashSet();
            var read = new List<Use>();
            foreach (var item in _items)
            {
                if (item.Kind == ScopeItemKind.Function) continue; // no driver gives a function's column an origin
                if (item.Kind == ScopeItemKind.Table)
                {
                    if (names.Contains(item.Name!)) read.Add(Use.Of(_scope, item.NameIndex));
                    continue;
                }
                if (ctes.Count > 0 || _scope.TablesThrough(item).Any(t => names.Contains(t.Name!))) return false;
            }
            return !MayBeOne(read);
        }

        HashSet<ScopeItem>? Read()
        {
            if (_scope.First == _scope.Last || !(_scope.TokenAt(_scope.First).Is("SELECT") || _scope.TokenAt(_scope.First).Is("WITH"))) return null;
            var level = _scope.Structure.Levels[0];
            // A column that USING or NATURAL merges may be either side's: not looked into (SQLite gives `e.*` the other
            // side's value there after a RIGHT JOIN).
            if (level.Ops.Count != 1 || level.Ops[0] is not { Verb: QueryVerb.Select, Unread: < 0, MergesColumns: false } op || op.Clause(ClauseKind.SelectList) is not { } list) return null;
            if (op.Clause(ClauseKind.From) is not { } from || from.Start < list.Start) return null;
            var items = new HashSet<ScopeItem>();
            foreach (var item in _scope.Structure.ItemsOf(list))
            {
                var ok = item.Kind switch
                {
                    SelectItemKind.QualifiedStar => Add(op, item.Chain, item.Chain.Count, items),
                    SelectItemKind.Column => item.Chain.Count > 1 && Add(op, item.Chain, item.Chain.Count - 1, items),
                    SelectItemKind.Expression => Expression(op, item.ExpressionStart, item.ExpressionEnd, items),
                    _ => false, // * gives the columns of every item
                };
                if (!ok) return null;
            }
            return items;
        }

        bool Add(QueryOperand op, IReadOnlyList<int> chain, int parts, HashSet<ScopeItem> items)
        {
            ScopeItem? named = null;
            foreach (var item in op.Items)
            {
                if (!ResultTracer.Exposes(_scope, item, chain, parts)) continue;
                if (named != null) return false;
                named = item;
            }
            if (named != null) items.Add(named);
            return named != null;
        }

        /// <summary>Words of an expression that name no column, reserved or not.</summary>
        static readonly HashSet<string> Keywords = Words("CASE WHEN THEN ELSE END AND OR NOT NULL IS IN LIKE ILIKE BETWEEN ESCAPE TRUE FALSE OVER PARTITION BY ORDER ASC DESC NULLS FIRST LAST FILTER DISTINCT FROM CAST");

        /// <summary>
        /// The items an expression names. Every name is counted, because some expressions are traced like the column in them:
        /// PostgreSQL and SQLite trace <c>(m.name)</c>, PostgreSQL a cast to the column's own type. An unqualified name may
        /// be any item's, so it gives up. Not <see cref="StatementStructure.ReferencesOf"/>, which leaves a doubtful word out: here
        /// a name that is missed would allow the edit.
        /// </summary>
        bool Expression(QueryOperand op, int start, int end, HashSet<ScopeItem> items)
        {
            for (var i = start; i < end; i++)
            {
                var t = _scope.TokenAt(i);
                if (t.IsP("(") && i + 1 < end && _scope.Structure.OperandAt(i + 1) != op)
                {
                    // A subquery: the driver that traces its column makes it one more way to read the table.
                    if (_selectListTraced) return false;
                    i = _scope.Structure.CloseOf(i);
                    continue;
                }
                if (!t.IsIdent) continue;
                var chain = new List<int> { i };
                while (i + 2 < end && _scope.TokenAt(i + 1).IsP(".") && _scope.TokenAt(i + 2).IsIdent) chain.Add(i += 2);
                var next = i + 1 < end ? _scope.TokenAt(i + 1) : default;
                if (next.IsP("(")) continue; // a call
                var first = chain[0];
                if (first > start && (_scope.TokenAt(first - 1).IsP("::") || _scope.TokenAt(first - 1).Is("AS"))) continue; // a type: x::text, CAST(x AS text)
                if (next.IsP(".*") || (next.IsP(".") && i + 2 < end && _scope.TokenAt(i + 2).IsP("*")))
                {
                    if (!Add(op, chain, chain.Count, items)) return false;
                }
                else if (chain.Count > 1)
                {
                    if (!Add(op, chain, chain.Count - 1, items)) return false;
                }
                else if (t.Kind == PgTokenKind.QuotedIdent || !(Keywords.Contains(t.Text) || _scope.Structure.IsReserved(t.Text))) return false;
            }
            return true;
        }
    }
}
