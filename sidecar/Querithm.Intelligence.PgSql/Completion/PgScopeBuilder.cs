using Querithm.Contract;

namespace Querithm.Intelligence.PgSql.Completion;

enum SourceKind { Relation, Derived, Function }

/// <summary>
/// A FROM item or DML target: what the statement calls it, where its columns come from, and the SELECT level that
/// declares it (offsets; a source is visible inside that level, nested subqueries included).
/// </summary>
sealed class Source
{
    public required SourceKind Kind { get; init; }
    public string? Schema { get; init; }
    /// <summary>The database of a three-part name (<c>db.schema.t</c>).</summary>
    public string? Database { get; init; }
    public required string Name { get; init; }
    public string? Alias { get; set; }
    /// <summary>The alias token's offset (-1 without an alias).</summary>
    public int AliasOffset { get; set; } = -1;
    public int Offset { get; init; }
    public int ScopeStart { get; init; }
    public int ScopeEnd { get; init; }
    public List<Tok>? Query { get; init; }
    /// <summary>AS x(a, b): new names for the first columns.</summary>
    public string[]? ColumnAliases { get; set; }
    /// <summary>AS x(a int, b text): a set-returning function's column definition list.</summary>
    public List<Col>? ColumnDefs { get; set; }
    public bool InsertTarget { get; init; }
    /// <summary>
    /// A table over an Oracle database link (`emp@remote`): another database's object, so its columns are unknown — never
    /// the local table of the same name.
    /// </summary>
    public bool Remote { get; init; }
    /// <summary>LATERAL (…): a derived table or function that sees the FROM items before it.</summary>
    public bool Lateral { get; init; }
    /// <summary>A derived table's closing parenthesis (int.MaxValue while it is still open).</summary>
    public int QueryEnd { get; init; } = int.MaxValue;
    /// <summary>A function's closing parenthesis (int.MaxValue while it is open, -1 for any other source): its arguments never see its rows.</summary>
    public int ArgumentsEnd { get; init; } = -1;
    public string Label => Alias ?? Name;
    /// <summary>The source's index in <see cref="Scope.Sources"/>.</summary>
    public int Id { get; set; }
}

/// <summary>
/// WITH name [(columns)] AS (body), visible in the SELECT level of its WITH. <paramref name="BodyEnd"/> is the offset of
/// the body's closing parenthesis (int.MaxValue while it is open); <paramref name="Recursive"/>: WITH RECURSIVE;
/// <paramref name="With"/>: the offset of its WITH keyword (-1 when not read).
/// </summary>
sealed record Cte(string Name, string[]? ColumnNames, List<Tok> Body, int Offset, int ScopeStart, int ScopeEnd, int BodyEnd = int.MaxValue, bool Recursive = false, int With = -1)
{
    /// <summary>The offset of the body's opening parenthesis (int.MaxValue when not read).</summary>
    public int BodyStart { get; init; } = int.MaxValue;
}

sealed class Scope
{
    public required List<Source> Sources { get; init; }
    public required List<Cte> Ctes { get; init; }

    /// <summary>
    /// The sources visible at <paramref name="offset"/>, innermost level first. A derived table of a FROM list that is not
    /// LATERAL does not see its siblings — the items of the FROM level it sits in: `JOIN (SELECT | FROM customers) d`
    /// offered the outer query's `o.*`, which PostgreSQL, MySQL, Oracle and SQLite reject there (completion audit
    /// 2026-11-25, M1). It still sees the query levels around that one, as a correlated subquery does: in `… WHERE EXISTS
    /// (SELECT 1 FROM (SELECT … WHERE o.cid = c.|) d)` every engine accepts `c` (checked on each), and the first M1 fix had
    /// hidden it too. DuckDB derived tables see their siblings as well (<see cref="PgCompletionRules.ImplicitLateral"/>).
    /// </summary>
    /// <remarks>
    /// A CTE's body does not see the FROM items of the query its WITH belongs to either (levels around that one stay
    /// visible), nor a function's arguments the rows it returns: the completion benchmark of 2026-12-16 was offered
    /// <c>sold.r</c> in sold's own select list, and generate_series in <c>generate_series(1, |)</c>.
    /// </remarks>
    public List<Source> VisibleAt(int offset)
    {
        var visible = VisibleAt(offset, PgCompletionRules.Current.ImplicitLateral);
        visible.RemoveAll(s => s.Offset < offset && offset <= s.ArgumentsEnd);
        foreach (var c in Ctes)
            if (c.Body.Count > 0 && c.BodyStart < offset && offset <= c.BodyEnd)
                visible.RemoveAll(s => s.ScopeStart >= c.ScopeStart && s.ScopeEnd <= c.ScopeEnd && (s.Offset < c.BodyStart || s.Offset > c.BodyEnd));
        return visible;
    }

    /// <inheritdoc cref="VisibleAt(int)"/>
    public List<Source> VisibleAt(int offset, bool implicitLateral)
    {
        // A derived table never sees itself (its alias inside its own query, lateral or not); without LATERAL it does not
        // see its FROM level either — a level's items share its span.
        List<Source>? around = null;
        List<(int, int)>? sealedLevels = null;
        foreach (var s in Sources)
            if (s.Kind == SourceKind.Derived && s.Offset < offset && offset <= s.QueryEnd)
            {
                (around ??= []).Add(s);
                if (!s.Lateral && !implicitLateral) (sealedLevels ??= []).Add((s.ScopeStart, s.ScopeEnd));
            }
        // Innermost level first: a stable insertion sort by span size (the visible items are few; LINQ's OrderBy and the
        // second filter pass were most of a reference search's lookups — Phase 2 slice 1a).
        var visible = new List<Source>();
        foreach (var s in Sources)
        {
            if (s.ScopeStart > offset || offset > s.ScopeEnd) continue;
            if (around != null && (around.Contains(s) || (sealedLevels != null && sealedLevels.Contains((s.ScopeStart, s.ScopeEnd))))) continue;
            var size = (long)s.ScopeEnd - s.ScopeStart;
            var at = visible.Count;
            while (at > 0 && (long)visible[at - 1].ScopeEnd - visible[at - 1].ScopeStart > size) at--;
            visible.Insert(at, s);
        }
        return visible;
    }

    /// <summary>
    /// Whether <paramref name="c"/> can be named at <paramref name="offset"/>: after its definition; in its own body under
    /// RECURSIVE, or without the word where the engine needs none (<see cref="PgCompletionRules.CteSelfReference"/>); before
    /// it only where RECURSIVE reads the whole list (<see cref="PgCompletionRules.RecursiveForwardReference"/>). Elsewhere
    /// the name is the table's.
    /// </summary>
    public static bool Sees(Cte c, int offset)
    {
        if (offset > c.BodyEnd) return true;
        var rules = PgCompletionRules.Current;
        return offset >= c.Offset ? c.Recursive || rules.CteSelfReference : c.Recursive && rules.RecursiveForwardReference && offset > c.With;
    }

    /// <summary>A CTE's name compares as a table's does (MySQL / MariaDB lower_case_table_names = 0: exactly).</summary>
    public Cte? CteAt(string name, int offset) =>
        Ctes.Where(c => PgCompletionRules.Current.RelationNames.Equals(c.Name, name) && c.ScopeStart <= offset && offset <= c.ScopeEnd && Sees(c, offset)).OrderBy(c => (long)c.ScopeEnd - c.ScopeStart).FirstOrDefault();
}

/// <summary>
/// Statement scopes from <see cref="PgTokenizer"/> tokens (§9 tier 2 for PostgreSQL), never a parse tree: FROM / JOIN
/// sources with aliases, CTEs with explicit or inferred columns, derived tables, LATERAL, set-returning functions and
/// the targets of INSERT / UPDATE / DELETE / MERGE (whose columns RETURNING sees).
/// </summary>
static class PgScopeBuilder
{
    static HashSet<string> Set(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>Words that end a FROM item instead of naming it.</summary>
    internal static readonly HashSet<string> NotAlias = Set("""
        where join inner left right full cross on using group order having limit offset union except intersect set values returning
        window for natural lateral and or select from as with do into default overriding fetch then else end when loop is not null
        like ilike in between outer tablesample when matched on conflict straight_join
        """);

    /// <summary>The word at <paramref name="k"/> ends a FROM item instead of naming it, in every dialect or in this one (<see cref="PgCompletionRules.EndsFromItem"/>).</summary>
    static bool EndsItem(List<Tok> s, int k) =>
        s[k].Kind == PgTokenKind.Word
        && (NotAlias.Contains(s[k].Text) || PgCompletionRules.Current.EndsFromItem(s[k].Text, k + 1 < s.Count ? s[k + 1].Text : null));

    static readonly HashSet<string> ConflictWords = Set("rollback abort replace fail ignore");

    /// <summary>
    /// The index of the verb (INSERT, REPLACE, MERGE, UPDATE …) whose modifiers end at <paramref name="k"/>: MySQL's
    /// IGNORE / LOW_PRIORITY / DELAYED / HIGH_PRIORITY and SQLite's <c>OR conflict</c> are skipped where the dialect has
    /// them (<see cref="PgCompletionRules.DmlModifiers"/>); otherwise <paramref name="k"/> itself.
    /// </summary>
    internal static int VerbBefore(List<Tok> s, int k)
    {
        var rules = PgCompletionRules.Current;
        if (rules.OrConflictClause && k >= 1 && s[k].Kind == PgTokenKind.Word && ConflictWords.Contains(s[k].Text) && s[k - 1].Is("OR")) k -= 2;
        while (k >= 0 && s[k].Kind == PgTokenKind.Word && rules.DmlModifiers.Contains(s[k].Text)) k--;
        return k;
    }

    /// <summary>The first token after the modifiers of UPDATE at <paramref name="update"/> (<c>UPDATE IGNORE t</c>, <c>UPDATE OR REPLACE t</c>).</summary>
    internal static int AfterUpdateModifiers(List<Tok> s, int update)
    {
        var rules = PgCompletionRules.Current;
        var j = update + 1;
        if (rules.OrConflictClause && j + 1 < s.Count && s[j].Is("OR") && s[j + 1].Kind == PgTokenKind.Word && ConflictWords.Contains(s[j + 1].Text)) j += 2;
        while (j < s.Count && s[j].Kind == PgTokenKind.Word && rules.DmlModifiers.Contains(s[j].Text)) j++;
        return j;
    }

    /// <summary>
    /// FROM at <paramref name="k"/> belongs to <c>IS [NOT] DISTINCT FROM</c>, a comparison, not a FROM clause: it made
    /// <c>UPDATE t SET a = b IS DISTINCT FROM c, |</c> leave the SET list and named <c>c</c> a source (code audit
    /// 2026-11-25, L8).
    /// </summary>
    internal static bool IsDistinctFrom(List<Tok> s, int k) =>
        s[k].Is("FROM") && k >= 2 && s[k - 1].Is("DISTINCT") && (s[k - 2].Is("IS") || (s[k - 2].Is("NOT") && k >= 3 && s[k - 3].Is("IS")));

    /// <summary>ClickHouse <c>ARRAY JOIN Tags AS tag</c> at its JOIN: an array of the tables before it, no table.</summary>
    internal static bool IsArrayJoin(List<Tok> s, int k) => k >= 1 && s[k].Is("JOIN") && s[k - 1].Is("ARRAY");

    /// <summary>MySQL's <c>FORCE INDEX FOR JOIN (ix)</c> at its JOIN: the index is no table.</summary>
    static bool IsIndexHint(List<Tok> s, int k) => k >= 2 && s[k - 1].Is("FOR") && (s[k - 2].Is("INDEX") || s[k - 2].Is("KEY"));

    /// <summary>DuckDB's <c>PIVOT t ON c USING sum(x)</c>: the table follows PIVOT, and USING names aggregates.</summary>
    internal static bool PivotStatement(List<Tok> s) => s.Count > 0 && (s[0].Is("PIVOT") || s[0].Is("UNPIVOT"));

    /// <summary>The unit after <c>INTERVAL 5</c> (MySQL, Oracle); PostgreSQL writes it in the string.</summary>
    static readonly HashSet<string> IntervalUnits = Set("year quarter month week day hour minute second microsecond");

    /// <summary>
    /// The token after <c>AS OF SYSTEM TIME v</c> (CockroachDB), <c>AS OF TIMESTAMP v</c> (TiDB, Oracle) or <c>AS OF SCN v</c>
    /// at <paramref name="k"/>, where the alias is; <paramref name="k"/> when there is none. <c>v</c> may be a sum
    /// (<c>now() - INTERVAL 5 SECOND</c>). Before, OF was the table's alias.
    /// </summary>
    static int AfterAsOf(List<Tok> s, int k, int[] match)
    {
        if (!PgCompletionRules.Current.AsOfClause || k + 1 >= s.Count || !s[k].Is("AS") || !s[k + 1].Is("OF")) return k;
        var j = k + 2;
        if (j < s.Count && s[j].Is("SYSTEM")) j++;
        if (j < s.Count && (s[j].Is("TIME") || s[j].Is("TIMESTAMP") || s[j].Is("SCN")) && !(j + 1 < s.Count && s[j + 1].IsP("("))) j++;
        while (j < s.Count)
        {
            var interval = s[j].Is("INTERVAL");
            if (interval && ++j >= s.Count) break;
            // Its value is still to come (AS OF TIMESTAMP | WHERE …).
            if (s[j].Kind == PgTokenKind.Word && EndsItem(s, j) && !(j + 1 < s.Count && s[j + 1].IsP("("))) break;
            j = s[j].IsP("(") ? match[j] + 1 : j + 1 < s.Count && s[j + 1].IsP("(") ? match[j + 1] + 1 : j + 1;
            if (interval && j < s.Count && s[j].Kind == PgTokenKind.Word && IntervalUnits.Contains(s[j].Text)) j++;
            if (j >= s.Count || !(s[j].Text is "+" or "-" or "||")) break;
            j++;
        }
        return Math.Min(j, s.Count);
    }

    /// <summary>
    /// The functions whose arguments take a FROM: <c>EXTRACT(YEAR FROM d)</c>, <c>TRIM(BOTH ' ' FROM s)</c>,
    /// <c>SUBSTRING(s FROM 2 FOR 3)</c> / MySQL's SUBSTR, <c>OVERLAY(s PLACING t FROM 2)</c>.
    /// </summary>
    static readonly HashSet<string> FromFunctions = Set("extract trim substring substr overlay");

    /// <summary>
    /// FROM at <paramref name="k"/> is an argument separator of <see cref="FromFunctions"/>, not a FROM clause:
    /// <paramref name="open"/> is the innermost '(' around it (-1: none). Before, <c>EXTRACT(YEAR FROM d)</c> named d a FROM
    /// item, so Find usages gave d no hit and completion offered tables there (OPEN-ITEMS 2026-12-06).
    /// </summary>
    internal static bool IsCallFrom(List<Tok> s, int k, int open) =>
        s[k].Is("FROM") && open >= 1 && open < k && s[open].IsP("(") && s[open - 1].Kind == PgTokenKind.Word && FromFunctions.Contains(s[open - 1].Text)
        && !(open >= 2 && s[open - 2].IsP(".")) && !QueryAt(s, open + 1); // INSERT INTO trim (SELECT … FROM t): a query

    /// <summary>
    /// USING names no table: a call's own (<c>CONVERT(x USING utf8mb4)</c>, Oracle's <c>TRANSLATE(x USING NCHAR_CS)</c>; <paramref name="open"/>
    /// is its parenthesis), and ClickHouse's <c>JOIN b USING id</c>, which needs no brackets around the columns.
    /// </summary>
    static bool UsingNoTable(List<Tok> s, int open) =>
        PgCompletionRules.Current.Dialect == Dialect.ClickHouse
        || open >= 1 && s[open - 1].IsIdent && !s[open - 1].Is("AS") && !s[open - 1].Is("MATERIALIZED") && !QueryAt(s, open + 1);

    /// <summary>ClickHouse's <c>INSERT INTO TABLE t</c>: the word before the name.</summary>
    static bool IntoWordTable(List<Tok> s, int into) =>
        PgCompletionRules.Current.Dialect == Dialect.ClickHouse && into + 2 < s.Count && s[into + 1].Is("TABLE") && s[into + 2].IsIdent;

    /// <summary>ClickHouse's <c>INSERT INTO FUNCTION f(…)</c> and Oracle's <c>INSERT INTO TABLE (SELECT …)</c> name no table.</summary>
    static bool IntoNoTable(List<Tok> s, int into) =>
        into + 1 < s.Count && (PgCompletionRules.Current.Dialect == Dialect.ClickHouse && (s[into + 1].Is("FUNCTION") || into + 2 < s.Count && s[into + 1].Is("TABLE") && s[into + 2].Is("FUNCTION"))
                               || into + 2 < s.Count && s[into + 1].Is("TABLE") && s[into + 2].IsP("("));

    /// <summary>The innermost '(' still open before <paramref name="k"/>, or -1 (a walk back: for one lookup, not per token).</summary>
    internal static int OpenBefore(List<Tok> s, int k)
    {
        var depth = 0;
        for (var i = k - 1; i >= 0; i--)
        {
            if (s[i].IsP(")")) depth++;
            else if (s[i].IsP("(") && depth-- == 0) return i;
        }
        return -1;
    }

    /// <summary>INTO at <paramref name="into"/> names the target of INSERT / REPLACE (true for <paramref name="insert"/>) or MERGE.</summary>
    internal static bool IsTargetInto(List<Tok> s, int into, out bool insert)
    {
        insert = false;
        if (into < 1) return false;
        var v = VerbBefore(s, into - 1);
        if (v < 0) return false;
        // CockroachDB's UPSERT INTO names its target as INSERT INTO does (QA 2026-12-09); no other dialect has the word as a verb.
        insert = s[v].Is("INSERT") || s[v].Is("REPLACE") || (s[v].Is("UPSERT") && UpsertVerbAt(s, v));
        return insert || s[v].Is("MERGE");
    }

    /// <summary>
    /// UPSERT at <paramref name="v"/> is CockroachDB's verb, not a column or alias named upsert (<c>SELECT x AS upsert INTO
    /// v</c>, PL/pgSQL's INTO): it starts the statement, follows EXPLAIN [ANALYZE | VERBOSE] or ';', or follows the ')' that
    /// closes a CTE body (<c>WITH a AS (…) UPSERT INTO t</c>).
    /// </summary>
    static bool UpsertVerbAt(List<Tok> s, int v)
    {
        if (v == 0) return true;
        var prev = s[v - 1];
        if (prev.Is("EXPLAIN") || prev.Is("ANALYZE") || prev.Is("ANALYSE") || prev.Is("VERBOSE") || prev.IsP(";")) return true;
        if (!prev.IsP(")")) return false;
        var depth = 0;
        for (var k = v - 1; k >= 0; k--)
        {
            if (s[k].IsP(")")) depth++;
            else if (s[k].IsP("(") && --depth == 0)
                return k >= 1 && (s[k - 1].Is("AS") || s[k - 1].Is("MATERIALIZED") || s[k - 1].Is("EXPLAIN"));
        }
        return false;
    }

    /// <summary>Index of the matching ')' for every '(' (the statement end when a parenthesis is still open).</summary>
    internal static int[] Matches(List<Tok> s)
    {
        var m = new int[s.Count];
        var stack = new Stack<int>();
        for (var i = 0; i < s.Count; i++)
        {
            m[i] = -1;
            if (s[i].IsP("(")) stack.Push(i);
            else if (s[i].IsP(")") && stack.Count > 0) m[stack.Pop()] = i;
        }
        while (stack.Count > 0) m[stack.Pop()] = s.Count;
        return m;
    }

    /// <summary>A dotted name starting at <paramref name="i"/>: the identifier indices.</summary>
    internal static List<int> Chain(List<Tok> s, int i)
    {
        var parts = new List<int> { i };
        while (parts[^1] + 2 < s.Count && s[parts[^1] + 1].IsP(".") && s[parts[^1] + 2].IsIdent) parts.Add(parts[^1] + 2);
        return parts;
    }

    public static Scope Build(List<Tok> s)
    {
        var match = Matches(s);
        var sources = new List<Source>();
        var ctes = new List<Cte>();
        var stack = new Stack<int>();
        (int, int) Span() => stack.Count == 0 ? (int.MinValue, int.MaxValue)
            : (s[stack.Peek()].Offset, match[stack.Peek()] < s.Count ? s[match[stack.Peek()]].Offset : int.MaxValue);
        // UNION / INTERSECT / EXCEPT (Oracle: MINUS) operands are separate query levels: a FROM item is visible in its own
        // operand only (CTEs keep the whole level). setOps[level] holds the operators directly at that level (-1: the statement).
        var setOps = new Dictionary<int, List<int>>();
        var setOperators = PgCompletionRules.Current.SetOperators;
        {
            var lv = new Stack<int>();
            for (var i = 0; i < s.Count; i++)
            {
                if (s[i].IsP("(")) lv.Push(i);
                else if (s[i].IsP(")")) { if (lv.Count > 0) lv.Pop(); }
                // x.union names a column (OPEN-ITEMS 2026-12-06: it split the statement into two operands).
                else if (s[i].Kind == PgTokenKind.Word && setOperators.Contains(s[i].Text) && !(i > 0 && s[i - 1].IsP(".")))
                {
                    var key = lv.Count == 0 ? -1 : lv.Peek();
                    if (!setOps.TryGetValue(key, out var ops)) setOps[key] = ops = [];
                    ops.Add(i);
                }
            }
        }
        (int, int) OperandSpan(int i)
        {
            var (start, end) = Span();
            if (!setOps.TryGetValue(stack.Count == 0 ? -1 : stack.Peek(), out var ops)) return (start, end);
            // Fourth round (M8): the operators are in text order — a binary search, not a scan per source (O(U²) with
            // thousands of UNION ALL branches).
            var at = ops.BinarySearch(i);
            if (at < 0) at = ~at;
            if (at > 0) start = s[ops[at - 1]].Offset;
            if (at < ops.Count) end = s[ops[at]].Offset;
            return (start, end);
        }

        // The parentheses that only group FROM items (`JOIN (b JOIN (SELECT …) d ON …)`) are no query level: before, the
        // items inside got the group's span, so a derived table there was sealed from its group but saw the items outside
        // it (code audit 2026-11-25, L5).
        var grouping = new HashSet<int>();
        for (var i = 0; i < s.Count; i++)
        {
            var t = s[i];
            if (t.IsP("(")) { if (!grouping.Contains(i)) stack.Push(i); continue; }
            if (t.IsP(")")) { if (stack.Count > 0 && match[stack.Peek()] == i) stack.Pop(); continue; }
            // Only WITH / FROM / JOIN / INTO (4), USING / TABLE / APPLY / PIVOT (5), UPDATE (6), UNPIVOT (7) and STRAIGHT_JOIN (13) start
            // anything below: skip every other token before the case-insensitive compares (about 15 per token cost 16 µs
            // on a 101-token view, more than the rest of a reference search — Phase 2 slice 1a, measured in xUnit).
            if (t.Kind != PgTokenKind.Word || t.Text.Length is not (4 or 5 or 6 or 7 or 13)) continue;
            var prev = i > 0 ? s[i - 1] : default;
            // A word after a dot is a name (`o.from`, `t.update`), never a clause (OPEN-ITEMS 2026-12-07, review round 3: it
            // made the next column a source), as for the set-operator words.
            // Only right after the dot: in `d. FROM t` the name is still being typed before the clause (completion).
            if (i > 0 && prev.IsP(".") && prev.Offset + prev.Length == t.Offset) continue;
            if (t.Is("WITH")) { Ctes(s, i, match, Span(), ctes); continue; }
            var insert = false;
            // THEN UPDATE SET is MERGE's WHEN MATCHED action; THEN UPDATE t is a procedural IF … THEN UPDATE t SET …, whose
            // table both completion and Rename need (review 2026-12-06: the finders' own UPDATE check had covered it).
            var update = t.Is("UPDATE") && !(i > 0 && (prev.Is("FOR") || prev.Is("KEY") || prev.Is("DO") || prev.Is("BEFORE") || prev.Is("AFTER") || prev.Is("OR") || prev.Is("INSTEAD")
                                                         || (prev.Is("THEN") && (i + 1 >= s.Count || s[i + 1].Is("SET")))));
            // Oracle's CROSS / OUTER APPLY (…) d: a derived table (or function) that sees the items before it, like LATERAL
            // (code audit 2026-11-25, L9). No other engine of the family has APPLY.
            var apply = t.Is("APPLY") && (prev.Is("CROSS") || prev.Is("OUTER"));
            // STRAIGHT_JOIN: MySQL's JOIN that keeps the table order (a reserved word there, never a name in practice elsewhere).
            // SELECT STRAIGHT_JOIN a, b FROM …: there it is a select option, not a join.
            var straight = t.Is("STRAIGHT_JOIN") && !(prev.Is("SELECT") || prev.Is("ALL") || prev.Is("DISTINCT") || prev.Is("DISTINCTROW") || prev.Is("HIGH_PRIORITY"));
            var intro = (t.Is("FROM") && !IsDistinctFrom(s, i) && !IsCallFrom(s, i, stack.Count > 0 ? stack.Peek() : -1)) || (t.Is("JOIN") && !IsArrayJoin(s, i) && !IsIndexHint(s, i)) || straight || update
                        || (t.Is("INTO") && IsTargetInto(s, i, out insert) && !IntoNoTable(s, i))
                        // USING (cols) is a join condition, and DuckDB's USING SAMPLE a sample clause; else USING names a source —
                        // MERGE … USING (SELECT …) s too, a derived table (completion audit M10).
                        || (t.Is("USING") && !(i + 1 < s.Count && ((s[i + 1].IsP("(") && !QueryAt(s, i + 2)) || EndsItem(s, i + 1))) && !PivotStatement(s) && !UsingNoTable(s, stack.Count > 0 ? stack.Peek() : -1))
                        || (i == 0 && PivotStatement(s))
                        || (t.Is("TABLE") && i == 0)
                        || apply;
            if (!intro) continue;
            var span = OperandSpan(i);
            var j = Item(s, update ? AfterUpdateModifiers(s, i) : insert && IntoWordTable(s, i) ? i + 2 : i + 1, match, span, sources, insert, grouping, lateral: apply);
            // FROM a, b, LATERAL (…) c: more items at the same level; also MySQL's multi-table UPDATE a, b SET (code audit
            // 2026-11-25, M8).
            // A comma after a join's condition starts another item as well (`FROM a JOIN b ON …, c`; review 2026-12-16: c was
            // no source, so nothing was offered or found for it).
            var join = t.Is("JOIN") || straight || apply;
            if (join) j = AfterCondition(s, j, match);
            if (t.Is("FROM") || t.Is("USING") || join || (update && PgCompletionRules.Current.MultiTableUpdate))
                while (j < s.Count && s[j].IsP(",")) j = Item(s, j + 1, match, span, sources, insert: false, grouping);
        }
        return new Scope { Sources = sources, Ctes = ctes };
    }

    /// <summary>Words that end a FROM list, so a comma after them is none of its own.</summary>
    static readonly HashSet<string> EndsList = Set("""
        where group having order limit offset union intersect except minus set values returning window fetch for select do qualify connect start prewhere settings
        format into join straight_join apply
        """);

    /// <summary>
    /// After a join's ON … or USING ( … ) at <paramref name="j"/>: the comma that follows it at its own level, or where the
    /// search ends (the next join reads on from itself, so each condition is read once).
    /// </summary>
    static int AfterCondition(List<Tok> s, int j, int[] match)
    {
        if (j >= s.Count || !(s[j].Is("ON") || s[j].Is("USING"))) return j;
        // ClickHouse's USING a, b: the commas are the list's.
        if (s[j].Is("USING") && PgCompletionRules.Current.Dialect == Dialect.ClickHouse && !(j + 1 < s.Count && s[j + 1].IsP("("))) return s.Count;
        for (j++; j < s.Count; j++)
        {
            var t = s[j];
            if (t.IsP("(")) { j = match[j]; continue; }
            if (t.IsP(",") || t.IsP(")") || t.IsP(";")) return j;
            if (t.Kind != PgTokenKind.Word || s[j - 1].IsP(".") || !(EndsList.Contains(t.Text) || (t.Is("FROM") && !IsDistinctFrom(s, j)))) continue;
            return s.Count;
        }
        return j;
    }

    static void Ctes(List<Tok> s, int with, int[] match, (int Start, int End) span, List<Cte> ctes)
    {
        var i = with + 1;
        var recursive = i < s.Count && s[i].Is("RECURSIVE");
        if (recursive) i++;
        while (i < s.Count && s[i].IsIdent)
        {
            var name = s[i];
            var j = i + 1;
            string[]? cols = null;
            if (j < s.Count && s[j].IsP("("))
            {
                var close = match[j];
                cols = Split(s, j + 1, close).Select(r => r.Count > 0 && r[0].IsIdent ? r[0].Name : "").ToArray();
                j = close + 1;
            }
            if (j >= s.Count || !s[j].Is("AS")) return; // WITH ORDINALITY / WITH TIME ZONE / WITH (options): not a CTE
            j++;
            if (j < s.Count && s[j].Is("NOT")) j++;
            if (j < s.Count && s[j].Is("MATERIALIZED")) j++;
            if (j >= s.Count || !s[j].IsP("(")) return;
            var end = Math.Min(match[j], s.Count);
            ctes.Add(new Cte(name.Name, cols, s.GetRange(j + 1, end - j - 1), name.Offset, span.Start, span.End, end < s.Count ? s[end].Offset : int.MaxValue, recursive, s[with].Offset) { BodyStart = s[j].Offset });
            i = end + 1;
            if (i < s.Count && s[i].IsP(",")) i++;
            else return;
        }
    }

    /// <summary>A query starts at <paramref name="k"/> (SELECT / WITH / VALUES / TABLE).</summary>
    static bool QueryAt(List<Tok> s, int k) => k < s.Count && (s[k].Is("SELECT") || s[k].Is("WITH") || s[k].Is("VALUES") || s[k].Is("TABLE"));

    /// <summary>Items between <paramref name="from"/> and <paramref name="to"/> split at their own level's commas.</summary>
    internal static List<List<Tok>> Split(List<Tok> s, int from, int to)
    {
        var list = new List<List<Tok>>();
        var cur = new List<Tok>();
        var depth = 0;
        for (var i = from; i < Math.Min(to, s.Count); i++)
        {
            if (s[i].IsP("(")) depth++;
            else if (s[i].IsP(")")) depth--;
            if (depth == 0 && s[i].IsP(",")) { list.Add(cur); cur = []; continue; }
            cur.Add(s[i]);
        }
        list.Add(cur);
        return list;
    }

    /// <summary>One FROM item at <paramref name="j"/>; returns the index after it.</summary>
    static int Item(List<Tok> s, int j, int[] match, (int Start, int End) span, List<Source> sources, bool insert, HashSet<int> grouping, bool lateral = false)
    {
        // (a JOIN b …) groups items: the first item inside is read here, later ones are introduced by their JOIN at the same
        // level, and the item ends after the outermost group's ')'. A loop, not one call per '(' (third round: `FROM ((((…`
        // nested 100,000 deep overflowed the stack and ended the process).
        var group = -1;
        while (true)
        {
            while (j < s.Count && (s[j].Is("ONLY") || s[j].Is("LATERAL"))) { lateral |= s[j].Is("LATERAL"); j++; }
            if (j >= s.Count) return group >= 0 ? Math.Min(match[group] + 1, s.Count) : j;
            if (!s[j].IsP("(")) break;
            var inner = j + 1 < s.Count ? s[j + 1] : default;
            if (inner.Is("SELECT") || inner.Is("WITH") || inner.Is("VALUES") || inner.Is("TABLE")) break;
            grouping.Add(j);
            if (group < 0) group = j;
            insert = false;
            j++;
        }
        var end = ItemAt(s, j, match, span, sources, insert, lateral);
        return group >= 0 ? Math.Min(match[group] + 1, s.Count) : end;
    }

    /// <summary>One FROM item at <paramref name="j"/> that is no group: a derived table, a function or a relation.</summary>
    static int ItemAt(List<Tok> s, int j, int[] match, (int Start, int End) span, List<Source> sources, bool insert, bool lateral)
    {
        Source? src;
        int after;
        if (s[j].IsP("("))
        {
            var close = match[j];
            {
                src = new Source
                {
                    Kind = SourceKind.Derived, Name = "", Offset = s[j].Offset, ScopeStart = span.Start, ScopeEnd = span.End, Query = s.GetRange(j + 1, Math.Min(close, s.Count) - j - 1),
                    Lateral = lateral, QueryEnd = close < s.Count ? s[close].Offset : int.MaxValue,
                };
                after = close + 1;
            }
        }
        // Fourth round (L7): a word that ends a FROM item in this dialect (DuckDB QUALIFY, Oracle START …) names no item.
        // A word followed by `.` qualifies a name (ClickHouse's database `default`: `FROM default.t`, QA 2026-12-09).
        // Two reserved words are row sources when called: MySQL JSON_TABLE( … ), Oracle TABLE(collection).
        else if (s[j].IsIdent && (!EndsItem(s, j) || (j + 1 < s.Count && (s[j + 1].IsP(".") || (!insert && s[j + 1].IsP("(") && (s[j].Is("JSON_TABLE") || s[j].Is("TABLE")))))))
        {
            var chain = Chain(s, j);
            var last = chain[^1];
            var schema = chain.Count >= 2 ? s[chain[^2]].Name : null;
            var database = chain.Count >= 3 ? s[chain[^3]].Name : null;
            after = last + 1;
            if (!insert && after < s.Count && s[after].IsP("("))
            {
                src = new Source
                {
                    Kind = SourceKind.Function, Schema = schema, Database = database, Name = s[last].Name, Offset = s[last].Offset, ScopeStart = span.Start, ScopeEnd = span.End,
                    ArgumentsEnd = match[after] < s.Count ? s[match[after]].Offset : int.MaxValue,
                };
                after = match[after] + 1;
                if (after + 1 < s.Count && s[after].Is("WITH") && s[after + 1].Is("ORDINALITY")) after += 2;
            }
            else
            {
                var remote = after < s.Count && s[after].IsDbLink;
                if (remote) after++;
                remote |= chain.Count > 3; // server.db.schema.t: no name of this server's (T-SQL's linked servers; invalid elsewhere)
                src = new Source { Kind = SourceKind.Relation, Schema = schema, Database = database, Name = s[last].Name, Offset = s[last].Offset, ScopeStart = span.Start, ScopeEnd = span.End, InsertTarget = insert, Remote = remote };
            }
        }
        else return j;

        after = AfterAsOf(s, after, match);
        if (after < s.Count && s[after].Is("AS")) after++;
        if (after < s.Count && s[after].IsIdent && !EndsItem(s, after))
        {
            src.Alias = s[after].Name;
            src.AliasOffset = s[after].Offset;
            after++;
            if (!src.InsertTarget && after < s.Count && s[after].IsP("("))
            {
                var close = match[after];
                var items = Split(s, after + 1, close).Where(r => r.Count > 0 && r[0].IsIdent).ToList();
                if (items.Any(r => r.Count > 1)) src.ColumnDefs = items.Select(r => new Col(r[0].Name, Join(r, 1, r.Count))).ToList();
                else src.ColumnAliases = items.Select(r => r[0].Name).ToArray();
                after = close + 1;
            }
        }
        src.Id = sources.Count;
        sources.Add(src);
        return Math.Min(after, s.Count);
    }

    /// <summary>Tokens as SQL text: no space around '.', '::', '%' or inside brackets and parentheses.</summary>
    internal static string? Join(List<Tok> s, int from, int to)
    {
        if (from >= to) return null;
        var sb = new System.Text.StringBuilder();
        for (var i = from; i < to; i++)
        {
            var t = s[i];
            var tight = i == from || t.Text is "." or "::" or "%" or "(" or ")" or "," or "[" or "]" || s[i - 1].Text is "." or "::" or "%" or "(" or "[" or ",";
            if (!tight) sb.Append(' ');
            sb.Append(t.Text);
            if (t.Text == ",") sb.Append(' ');
        }
        return sb.ToString().Replace(", )", ")");
    }
}
