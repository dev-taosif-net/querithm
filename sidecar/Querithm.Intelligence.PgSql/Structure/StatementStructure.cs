using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>What a <see cref="QueryClause"/> is.</summary>
public enum ClauseKind
{
    /// <summary>The items after SELECT and its options (DISTINCT, ALL, MySQL's select options).</summary>
    SelectList,
    /// <summary>The expressions of <c>DISTINCT ON ( … )</c>.</summary>
    DistinctOn,
    /// <summary>The FROM list; also the target list of UPDATE, MERGE's target and source, and a DELETE target written without FROM. Its joins' conditions are clauses of their own inside it.</summary>
    From,
    /// <summary>One join's ON condition (inside a <see cref="From"/> clause).</summary>
    On,
    /// <summary>The column names of one join's <c>USING ( … )</c> (inside a <see cref="From"/> clause).</summary>
    Using,
    /// <summary>ClickHouse <c>[LEFT] ARRAY JOIN …</c>.</summary>
    ArrayJoin,
    /// <summary>WHERE (ClickHouse PREWHERE too): a query's, a DML statement's, or an ON CONFLICT action's.</summary>
    Where,
    /// <summary>Oracle START WITH and CONNECT BY.</summary>
    Hierarchy,
    GroupBy,
    Having,
    /// <summary>The WINDOW clause's named windows.</summary>
    Window,
    Qualify,
    OrderBy,
    /// <summary>LIMIT, OFFSET and FETCH FIRST, together when they follow each other; ClickHouse <c>LIMIT n BY …</c>.</summary>
    Limit,
    /// <summary>The assignments of UPDATE, of <c>DO UPDATE SET</c>, of <c>ON DUPLICATE KEY UPDATE</c>, of MERGE's UPDATE and of MySQL's <c>INSERT … SET</c>.</summary>
    Set,
    /// <summary>An INSERT's column list: <c>INSERT INTO t ( … )</c>, MERGE's <c>INSERT ( … )</c>.</summary>
    InsertColumns,
    /// <summary>The rows after VALUES.</summary>
    Values,
    Returning,
    /// <summary>MERGE's condition after WHEN [NOT] MATCHED, up to THEN.</summary>
    MergeWhen,
    /// <summary>Anything else that ends the clause before it: INTO, FOR UPDATE, ON CONFLICT, MODEL, SETTINGS, FORMAT …</summary>
    Other,
}

/// <summary>
/// One clause of a <see cref="QueryOperand"/>, as token indices: the keyword (<c>GROUP</c> of GROUP BY) at
/// <see cref="Keyword"/>, its body in [<see cref="Start"/>, <see cref="End"/>). A body that is still being typed is empty.
/// </summary>
public sealed class QueryClause
{
    internal QueryClause(ClauseKind kind, QueryOperand operand, int keyword, int start) => (Kind, Operand, Keyword, Start, End) = (kind, operand, keyword, start, start);

    public ClauseKind Kind { get; internal set; }
    public QueryOperand Operand { get; }
    public int Keyword { get; }
    public int Start { get; }
    public int End { get; internal set; }
    /// <summary>
    /// An ORDER BY, LIMIT or FOR UPDATE after the last operand of a set operation (or after a parenthesized query): it
    /// belongs to the combined rows, so a name there is an output column of the level's first operand, not a column of a table.
    /// </summary>
    public bool OfSetOperation { get; internal set; }
}

/// <summary>What one select-list item is.</summary>
public enum SelectItemKind
{
    /// <summary><c>*</c>.</summary>
    Star,
    /// <summary><c>t.*</c>, <c>s.t.*</c>: <see cref="SelectItem.Chain"/> is the qualifier.</summary>
    QualifiedStar,
    /// <summary>A star that is changed or picks columns: DuckDB / ClickHouse <c>* EXCLUDE (…)</c>, <c>* REPLACE (…)</c>, <c>COLUMNS(…)</c>. Any number of columns.</summary>
    StarExpression,
    /// <summary>One column reference, <c>[q.]c</c>, and nothing else: <see cref="SelectItem.Chain"/> is the whole dotted name.</summary>
    Column,
    /// <summary>Anything computed, a literal included: one output column.</summary>
    Expression,
}

/// <summary>One item of a select (or RETURNING) list: tokens [<see cref="Start"/>, <see cref="End"/>), its alias included.</summary>
public sealed class SelectItem
{
    public required SelectItemKind Kind { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    /// <summary>The alias token (an identifier; a string where the dialect names an item with one), or -1.</summary>
    public int AliasIndex { get; init; } = -1;
    /// <summary>The item without its alias: [<see cref="ExpressionStart"/>, <see cref="ExpressionEnd"/>).</summary>
    public required int ExpressionStart { get; init; }
    public required int ExpressionEnd { get; init; }
    /// <summary>The identifier tokens of a <see cref="SelectItemKind.Column"/> or of a <see cref="SelectItemKind.QualifiedStar"/>'s qualifier; empty otherwise.</summary>
    public IReadOnlyList<int> Chain { get; init; } = [];
}

/// <summary>
/// A query level: the statement itself, or the inside of a parenthesized query (subquery, derived table, CTE body).
/// </summary>
public sealed class QueryLevel
{
    internal QueryLevel(int start, int end, QueryOperand? parent) => (Start, End, Parent) = (start, end, parent);

    public int Start { get; }
    public int End { get; }
    /// <summary>The operand whose text holds this level (null: the statement's own level).</summary>
    public QueryOperand? Parent { get; }
    /// <summary>
    /// The level's queries in text order: one, or the operands of UNION / INTERSECT / EXCEPT / MINUS. Text that holds
    /// several statements (a routine body) gives each statement's own operands, told apart by <see cref="QueryOperand.Statement"/>.
    /// </summary>
    public IReadOnlyList<QueryOperand> Operands => Ops;
    internal readonly List<QueryOperand> Ops = [];
}

/// <summary>The verb of a <see cref="QueryOperand"/> (None: DDL and other text that holds no query of its own at that level).</summary>
public enum QueryVerb { None, Select, Values, Insert, Update, Delete, Merge }

/// <summary>One query or DML statement of a level: one operand of a set operation, or the whole level.</summary>
public sealed class QueryOperand
{
    internal QueryOperand(QueryLevel level, int start, int statement) => (Level, Start, End, Statement) = (level, start, start, statement);

    public QueryLevel Level { get; }
    public int Start { get; }
    public int End { get; internal set; }
    /// <summary>Which statement of the level it belongs to (0, 1 … after each ';').</summary>
    public int Statement { get; }
    /// <summary><c>INSERT … SELECT</c> is one operand with the verb Insert and the SELECT's clauses.</summary>
    public QueryVerb Verb { get; internal set; }
    /// <summary>SELECT DISTINCT (DISTINCT ON, UNIQUE, DISTINCTROW too).</summary>
    public bool Distinct { get; internal set; }
    /// <summary>The operand is one of several combined by a set operator.</summary>
    public bool InSetOperation { get; internal set; }
    /// <summary>In text order; a join's ON / USING comes after the FROM clause it is in.</summary>
    public IReadOnlyList<QueryClause> Clauses => List;
    /// <summary>The FROM items and DML targets of the <see cref="ClauseKind.From"/> clauses, in text order (an INSERT target is no FROM item).</summary>
    public IReadOnlyList<ScopeItem> Items => Sources;
    /// <summary>A NATURAL join or a USING: columns of the two sides are merged into one.</summary>
    public bool MergesColumns { get; internal set; }
    /// <summary>A SEMI or ANTI join: the right side's columns are not visible after it.</summary>
    public bool HidesJoinSide { get; internal set; }
    /// <summary>
    /// The first token of a FROM clause that changes which rows a table gives or how they are read and is no plain
    /// reference: TABLESAMPLE, PARTITION (…), AS OF, index hints … (-1: none).
    /// </summary>
    public int TableModifier => ModifierList.Count > 0 ? ModifierList[0] : -1;
    /// <summary>The first token of each of them.</summary>
    public IReadOnlyList<int> Modifiers => ModifierList;
    internal readonly List<int> ModifierList = [];
    /// <summary>The first token of the operand's clauses this reader does not know (PIVOT, MODEL, a syntax error; -1: none). What follows it may be read wrong: say nothing about such a query.</summary>
    public int Unread { get; internal set; } = -1;

    /// <summary>The first clause of a kind, or null.</summary>
    public QueryClause? Clause(ClauseKind kind)
    {
        foreach (var c in List) if (c.Kind == kind) return c;
        return null;
    }

    /// <summary>MySQL INSERT … VALUES (…) AS n (x, y): n, x and y name the new row in ON DUPLICATE KEY UPDATE (null: no alias).</summary>
    public IReadOnlySet<string>? RowAlias { get; internal set; }

    internal readonly List<QueryClause> List = [];
    internal readonly List<ScopeItem> Sources = [];
}

/// <summary>
/// The clauses of one statement, per query level and set operand (completion audit Phase 2 slices 1c and 1d), read from the
/// engine's tokens in one pass beside its <see cref="StatementScope"/> (which says what the FROM items are). Every index is
/// an index into the token list the scope was read from. Text that is incomplete or wrong never throws: what the reader does
/// not know is marked (<see cref="QueryOperand.Unread"/>).
/// </summary>
public sealed partial class StatementStructure
{
    readonly StatementScope _scope;
    readonly PgCompletionRules _rules;
    readonly Dialect _dialect;
    readonly int _first, _last;
    /// <summary>For each opening bracket ( [ {, the index of the token that closes it (<see cref="_last"/>: none); -1 elsewhere.</summary>
    readonly int[] _close;
    readonly QueryOperand?[] _operandOf;
    readonly List<QueryLevel> _levels = [];

    internal StatementStructure(StatementScope scope)
    {
        _scope = scope;
        _rules = scope.Rules;
        _dialect = _rules.Dialect;
        (_first, _last) = (scope.First, scope.Last);
        _close = Brackets();
        _operandOf = new QueryOperand?[_last - _first];
        // Breadth first with a queue, never a call per nested query: a statement may nest thousands deep.
        var levels = new Queue<(int Start, int End, QueryOperand? Parent)>();
        levels.Enqueue((_first, _last, null));
        while (levels.TryDequeue(out var l)) ReadLevel(l.Start, l.End, l.Parent, levels);
    }

    /// <summary>The levels, outer before inner, the statement's own first.</summary>
    public IReadOnlyList<QueryLevel> Levels => _levels;

    /// <summary>The innermost query or DML statement that token <paramref name="index"/> is in (null outside the statement).</summary>
    public QueryOperand? OperandAt(int index) => index >= _first && index < _last ? _operandOf[index - _first] : null;

    /// <summary>The innermost clause of its operand that holds token <paramref name="index"/> in its body, or null.</summary>
    public QueryClause? ClauseAt(int index)
    {
        QueryClause? best = null;
        if (OperandAt(index) is { } op)
            foreach (var c in op.List)
                if (index >= c.Start && index < c.End && (best == null || c.Start >= best.Start)) best = c;
        return best;
    }

    /// <summary>The token that closes the bracket at <paramref name="open"/> (the statement's end while it is open).</summary>
    internal int CloseOf(int open) => _close[open - _first];

    Tok T(int i) => _scope.TokenAt(i);
    bool Is(int i, string word) => i < _last && i >= _first && T(i).Is(word);
    bool IsP(int i, string punct) => i < _last && i >= _first && T(i).IsP(punct);
    static bool IsOpen(Tok t) => t.Kind is PgTokenKind.Punct or PgTokenKind.Operator && t.Text is "(" or "[" or "{";

    /// <summary>The word right after a dot is a name (<c>o.from</c>); after <c>d. </c> a clause may follow the name being typed, as <see cref="PgScopeBuilder.Build"/> reads it.</summary>
    bool AfterDot(int i) => i > _first && T(i - 1).IsP(".") && T(i - 1).End == T(i).Offset;

    int[] Brackets()
    {
        var close = new int[_last - _first];
        var open = new Stack<int>();
        for (var i = _first; i < _last; i++)
        {
            Tier2Cancellation.Check(i - _first);
            close[i - _first] = -1;
            var t = T(i);
            if (t.Kind is not (PgTokenKind.Punct or PgTokenKind.Operator) || t.Text.Length != 1) continue;
            if (t.Text[0] is '(' or '[' or '{') open.Push(i);
            else if (t.Text[0] is ')' or ']' or '}')
            {
                var partner = t.Text[0] switch { ')' => "(", ']' => "[", _ => "{" };
                // ')' also closes a '[' left open inside it; a stray ']' or '}' closes nothing but its own kind.
                if (partner != "(" && (open.Count == 0 || !T(open.Peek()).IsP(partner))) continue;
                while (open.Count > 0)
                {
                    var o = open.Pop();
                    close[o - _first] = i;
                    if (T(o).IsP(partner)) break;
                }
            }
        }
        while (open.Count > 0) close[open.Pop() - _first] = _last;
        return close;
    }

    // ------------------------------------------------------------------------------------------------ clauses

    enum W
    {
        None, Select, From, Where, PreWhere, Group, Having, Window, Qualify, Order, Limit, Offset, Fetch, Set, Returning, Return, Values, Value, Into, On, When, Then,
        Insert, Replace, Upsert, Update, Delete, Merge, Connect, Start, Model, For, Lock, Settings, Format, Using, Array, Pivot,
    }

    static readonly Dictionary<string, W> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SELECT"] = W.Select, ["FROM"] = W.From, ["WHERE"] = W.Where, ["PREWHERE"] = W.PreWhere, ["GROUP"] = W.Group, ["HAVING"] = W.Having, ["WINDOW"] = W.Window,
        ["QUALIFY"] = W.Qualify, ["ORDER"] = W.Order, ["LIMIT"] = W.Limit, ["OFFSET"] = W.Offset, ["FETCH"] = W.Fetch, ["SET"] = W.Set, ["RETURNING"] = W.Returning,
        ["RETURN"] = W.Return, ["VALUES"] = W.Values, ["VALUE"] = W.Value, ["INTO"] = W.Into, ["ON"] = W.On, ["WHEN"] = W.When, ["THEN"] = W.Then, ["INSERT"] = W.Insert,
        ["REPLACE"] = W.Replace, ["UPSERT"] = W.Upsert, ["UPDATE"] = W.Update, ["DELETE"] = W.Delete, ["MERGE"] = W.Merge, ["CONNECT"] = W.Connect, ["START"] = W.Start,
        ["MODEL"] = W.Model, ["FOR"] = W.For, ["LOCK"] = W.Lock, ["SETTINGS"] = W.Settings, ["FORMAT"] = W.Format, ["USING"] = W.Using, ["ARRAY"] = W.Array,
        ["PIVOT"] = W.Pivot, ["UNPIVOT"] = W.Pivot,
    };

    static HashSet<string> Words(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>Words an operand must follow, in every dialect: no clause keyword stands right after one.</summary>
    static readonly HashSet<string> WantsOperand = Words("""
        SELECT DISTINCT WHERE PREWHERE AND OR NOT XOR ON BY HAVING LIKE ILIKE RLIKE ESCAPE IN IS BETWEEN CASE WHEN THEN ELSE FROM JOIN SET VALUES
        LIMIT OFFSET USING AS COLLATE RETURNING PRIOR CONNECT_BY_ROOT EXISTS WITH UPDATE INTO DELETE INSERT QUALIFY OVER AT TO
        """);

    /// <summary>The same, but ordinary names where the dialect does not reserve them.</summary>
    static readonly HashSet<string> WantsOperandReserved = Words("MATCH GLOB REGEXP DIV MOD INTERVAL ANY SOME ALL BINARY OVERLAPS SIMILAR MEMBER SUBMULTISET");

    /// <summary>Whether the words of the dialect's SQL (not its procedural language) may not be used as a bare column name.</summary>
    internal bool IsReserved(string word) => Reserves(_rules, word);

    internal static bool Reserves(PgCompletionRules rules, string word) => rules.Dialect switch
    {
        Dialect.Oracle => rules.EndsFromItem(word, null),
        Dialect.Sqlite => SqliteReserved.Contains(word),
        Dialect.DuckDb => rules.IsReserved(word) && !DuckDbNames.Contains(word),
        _ => rules.IsReserved(word),
    };

    /// <summary>An identifier token's name under the statement's own rules.</summary>
    string NameOf(Tok t) => t.Kind == PgTokenKind.QuotedIdent ? _rules.Unquote(t.Text) : _rules.FoldsUnquoted ? _rules.Fold(t.Text) : t.Text;

    /// <summary>After <paramref name="t"/> an operand is complete, given the state <paramref name="after"/> before it.</summary>
    bool EndsOperand(Tok t, bool after) => t.Kind switch
    {
        // Where the dialect takes the word for a name (SQLite's GLOB), it is the operator after an operand and a name elsewhere.
        PgTokenKind.Word => !(WantsOperand.Contains(t.Text) || (WantsOperandReserved.Contains(t.Text) && (after || IsReserved(t.Text)))),
        PgTokenKind.QuotedIdent or PgTokenKind.String or PgTokenKind.DollarString or PgTokenKind.Number or PgTokenKind.Param => true,
        _ => t.Text switch { ".*" or ")" or "]" or "}" => true, "*" => !after, _ => t.IsDbLink },
    };

    /// <summary>The words an INSERT, UPDATE, DELETE or MERGE may follow where it starts a statement (a routine body's too).</summary>
    static readonly HashSet<string> StatementAfter = Words("BEGIN THEN ELSE LOOP DO EXPLAIN ANALYZE ANALYSE VERBOSE AS MATERIALIZED REPEAT ATOMIC ROW DESCRIBE DESC EXTENDED PARTITIONS");

    bool StartsStatement(int i, int levelStart)
    {
        if (i == levelStart) return true;
        var prev = T(i - 1);
        if (prev.IsP(";") || prev.IsP(")") || (prev.Kind == PgTokenKind.Word && StatementAfter.Contains(prev.Text))) return true;
        return prev.Is("FOR") && Is(i - 2, "PLAN"); // Oracle: EXPLAIN PLAN FOR UPDATE …
    }

    /// <summary>The '(' before <paramref name="i"/> opens a query: SELECT, WITH, VALUES, TABLE t, a data-modifying CTE body, or FROM where the dialect starts a query with it.</summary>
    bool QueryAt(int i, int end)
    {
        if (i >= end || T(i).Kind != PgTokenKind.Word) return false;
        var t = T(i);
        if (t.Is("SELECT") || t.Is("WITH")) return true;
        // MySQL: VALUES(col) in ON DUPLICATE KEY UPDATE is a function; a VALUES query there writes ROW( … ).
        if (t.Is("VALUES")) return _dialect != Dialect.MySql || Is(i + 1, "ROW");
        if (t.Is("TABLE")) return i + 1 < end && T(i + 1).IsIdent;
        var before = i - 2 >= _first ? T(i - 2) : default;
        if (t.Is("FROM")) return _dialect is Dialect.DuckDb or Dialect.ClickHouse && !(before.Kind == PgTokenKind.Word && !before.Is("AS") && !EndsFromFunction(before));
        return (before.Is("AS") || before.Is("MATERIALIZED")) && (t.Is("INSERT") || t.Is("UPDATE") || t.Is("DELETE") || t.Is("MERGE") || t.Is("UPSERT"));
    }

    /// <summary>A word before '(' that takes a query, not a call's name (<c>trim(FROM x)</c> is a call).</summary>
    static bool EndsFromFunction(Tok t) => WantsOperand.Contains(t.Text) || t.Is("UNION") || t.Is("ALL") || t.Is("EXCEPT") || t.Is("INTERSECT") || t.Is("NAME") || t.Is("LATERAL");

    bool DistinctFrom(int i) => Is(i - 1, "DISTINCT") && (Is(i - 2, "IS") || (Is(i - 2, "NOT") && Is(i - 3, "IS")));

    /// <summary>A token an expression can start with (no clause keyword).</summary>
    bool StartsOperand(int i, int end)
    {
        if (i >= end) return false;
        var t = T(i);
        return t.Kind switch
        {
            PgTokenKind.Word => !ClauseWords.ContainsKey(t.Text) && !t.Is("AS") && !t.Is("JOIN") && !_rules.SetOperators.Contains(t.Text),
            PgTokenKind.QuotedIdent or PgTokenKind.String or PgTokenKind.DollarString or PgTokenKind.Number or PgTokenKind.Param => true,
            _ => t.Text is "(" or "[" or "{" or "-" or "+" or ":" or "@" or "?",
        };
    }

    void ReadLevel(int start, int end, QueryOperand? parent, Queue<(int, int, QueryOperand?)> inner)
    {
        var level = new QueryLevel(start, end, parent);
        _levels.Add(level);
        var statement = 0;
        var op = NewOperand(level, start, statement);
        QueryClause? open = null;
        // After an operand a keyword can follow; where an operand is due, the same word is a name (`ORDER BY offset`).
        var after = false;
        var closes = new Stack<int>();
        var insertList = -1; // the '(' of INSERT INTO t ( … )
        var rowAlias = -1;   // after the AS of INSERT … VALUES (…) AS n (x, y)
        var selectAt = -1;   // where the select list starts after DISTINCT ON ( … )

        void Close(int at)
        {
            if (open == null) return;
            open.End = Math.Max(open.Start, at);
            open = null;
        }
        void Open(ClauseKind kind, int keyword, int body)
        {
            Close(keyword);
            op.List.Add(open = new QueryClause(kind, op, keyword, Math.Min(body, end)));
        }

        for (var i = start; i < end; i++)
        {
            Tier2Cancellation.Check(i - start);
            _operandOf[i - _first] = op;
            if (i == selectAt) { Open(ClauseKind.SelectList, i - 1, i); after = false; }
            var t = T(i);
            if (IsOpen(t))
            {
                var close = Math.Min(CloseOf(i), end);
                if (t.IsP("(") && QueryAt(i + 1, end))
                {
                    inner.Enqueue((i + 1, close, op));
                    if (close < end) _operandOf[close - _first] = op;
                    i = close;
                    after = true;
                    continue;
                }
                if (i == insertList) op.List.Add(new QueryClause(ClauseKind.InsertColumns, op, i, i + 1) { End = close });
                closes.Push(close);
                after = false;
                continue;
            }
            if (closes.Count > 0)
            {
                if (i == closes.Peek()) { closes.Pop(); after = true; }
                continue;
            }
            if (t.IsP(";"))
            {
                Close(i);
                op.End = i;
                op = NewOperand(level, i + 1, ++statement);
                after = false;
                continue;
            }
            if (t.Kind != PgTokenKind.Word || AfterDot(i)) { after = EndsOperand(t, after); continue; }
            if (t.Is("AS") && op.Verb == QueryVerb.Insert && _dialect == Dialect.MySql && open is { Kind: ClauseKind.Values or ClauseKind.Set }) rowAlias = i + 1;
            // SELECT x AS select, y AS from: after AS any word is the item's name.
            if (open is { Kind: ClauseKind.SelectList or ClauseKind.Returning } && i > open.Start && T(i - 1).Is("AS") && !AfterDot(i - 1)) { after = true; continue; }
            if (_rules.SetOperators.Contains(t.Text) && !StarModifier(i, op, open))
            {
                Close(i);
                op.End = i;
                op = NewOperand(level, i + 1, statement);
                after = false;
                continue;
            }
            if (!ClauseWords.TryGetValue(t.Text, out var word)) { after = EndsOperand(t, after); continue; }
            var next = i + 1;
            var opened = true;
            switch (word)
            {
                case W.Select:
                    if (NoQuery.Contains(T(op.Start).Text)) MarkUnread(op, i); // GRANT SELECT ON t
                    if (op.Verb == QueryVerb.None) op.Verb = QueryVerb.Select;
                    next = AfterSelectOptions(i + 1, end, op, out var on);
                    if (on < 0) Open(ClauseKind.SelectList, i, next);
                    else
                    {
                        Close(i);
                        op.List.Add(new QueryClause(ClauseKind.DistinctOn, op, on - 1, on + 1) { End = Math.Min(CloseOf(on), end) });
                        next = on;
                        selectAt = CloseOf(on) + 1;
                    }
                    break;
                // FROM x TO y is ClickHouse's ORDER BY … WITH FILL.
                case W.From when !DistinctFrom(i) && !Is(i - 1, "FILL"):
                    if (op.Verb == QueryVerb.None) op.Verb = QueryVerb.Select;
                    // MySQL DELETE a, b FROM t a …: the names before FROM refer to its items.
                    if (open is { Kind: ClauseKind.From } && Is(open.Keyword, "DELETE")) open.Kind = ClauseKind.Other;
                    Open(ClauseKind.From, i, next);
                    break;
                case W.Where: Open(ClauseKind.Where, i, next); break;
                case W.PreWhere when _dialect == Dialect.ClickHouse: Open(ClauseKind.Where, i, next); break;
                case W.Group when Is(i + 1, "BY"): Open(ClauseKind.GroupBy, i, next = i + 2); break;
                case W.Having: Open(ClauseKind.Having, i, next); break;
                case W.Window when after && i + 2 < end && T(i + 1).IsIdent && Is(i + 2, "AS"): Open(ClauseKind.Window, i, next); break;
                case W.Qualify when after && _dialect is Dialect.DuckDb or Dialect.ClickHouse && StartsOperand(i + 1, end): Open(ClauseKind.Qualify, i, next); break;
                case W.Order when Is(i + 1, "BY"): Open(ClauseKind.OrderBy, i, next = i + 2); break;
                case W.Order when Is(i + 1, "SIBLINGS") && Is(i + 2, "BY"): Open(ClauseKind.OrderBy, i, next = i + 3); break;
                case W.Limit when after && _dialect != Dialect.Oracle && StartsOperand(i + 1, end): Open(ClauseKind.Limit, i, next); break;
                case W.Offset when after && op.List.Count > 0 && StartsOperand(i + 1, end):
                case W.Fetch when after && (Is(i + 1, "FIRST") || Is(i + 1, "NEXT")):
                    if (open is { Kind: ClauseKind.Limit }) opened = false;
                    else Open(ClauseKind.Limit, i, next);
                    break;
                case W.Set when op.Verb is QueryVerb.Update or QueryVerb.Insert or QueryVerb.Merge && (after || Is(i - 1, "UPDATE")) && i + 1 < end && (T(i + 1).IsIdent || T(i + 1).IsP("(")):
                    Open(ClauseKind.Set, i, next);
                    break;
                case W.Returning or W.Return when after && op.Verb is QueryVerb.Update or QueryVerb.Insert or QueryVerb.Delete or QueryVerb.Merge && (word == W.Returning || _dialect == Dialect.Oracle):
                    Open(ClauseKind.Returning, i, next);
                    break;
                case W.Values or W.Value when i + 1 < end && (T(i + 1).IsP("(") || Is(i + 1, "ROW")) && (word == W.Values || _dialect == Dialect.MySql)
                                              && (op.Verb == QueryVerb.None ? StartsStatement(i, op.Start) : after && op.Verb is QueryVerb.Insert or QueryVerb.Merge):
                    if (op.Verb == QueryVerb.None) op.Verb = QueryVerb.Values;
                    Open(ClauseKind.Values, i, next);
                    break;
                case W.Into when after && op.List.Count > 0 && op.Verb != QueryVerb.Merge: Open(ClauseKind.Other, i, next); break;
                case W.On when op.Verb == QueryVerb.Insert && Is(i + 1, "CONFLICT"): Open(ClauseKind.Other, i, next = i + 2); break;
                case W.On when op.Verb == QueryVerb.Insert && Is(i + 1, "DUPLICATE") && Is(i + 2, "KEY") && Is(i + 3, "UPDATE"):
                    if (rowAlias > 0) op.RowAlias = RowNames(rowAlias, i);
                    Open(ClauseKind.Set, i, next = i + 4); break;
                case W.When when op.Verb == QueryVerb.Merge && (Is(i + 1, "MATCHED") || Is(i + 1, "NOT")): Open(ClauseKind.MergeWhen, i, next); break;
                case W.Then when open is { Kind: ClauseKind.MergeWhen }: Open(ClauseKind.Other, i, next); break;
                case W.Insert when op.Verb == QueryVerb.Merge && IsP(i + 1, "("): insertList = i + 1; break;
                case W.Insert or W.Replace or W.Upsert when op.Verb == QueryVerb.None && StartsStatement(i, op.Start) && !IsP(i + 1, "("):
                    op.Verb = QueryVerb.Insert;
                    insertList = InsertList(i, end);
                    break;
                case W.Update when op.Verb == QueryVerb.None && StartsStatement(i, op.Start):
                    op.Verb = QueryVerb.Update;
                    Open(ClauseKind.From, i, next = AfterModifiers(i + 1, end));
                    break;
                case W.Delete when op.Verb == QueryVerb.None && StartsStatement(i, op.Start):
                    op.Verb = QueryVerb.Delete;
                    next = AfterModifiers(i + 1, end);
                    if (!Is(next, "FROM")) Open(ClauseKind.From, i, next);
                    break;
                case W.Merge when op.Verb == QueryVerb.None && StartsStatement(i, op.Start) && i + 1 < end && T(i + 1).IsIdent:
                    op.Verb = QueryVerb.Merge;
                    Open(ClauseKind.From, i, next = Is(i + 1, "INTO") ? i + 2 : i + 1);
                    break;
                case W.Connect when _dialect == Dialect.Oracle && Is(i + 1, "BY"): Open(ClauseKind.Hierarchy, i, next = Is(i + 2, "NOCYCLE") ? i + 3 : i + 2); break;
                case W.Start when _dialect == Dialect.Oracle && Is(i + 1, "WITH"): Open(ClauseKind.Hierarchy, i, next = i + 2); break;
                case W.Model when _dialect == Dialect.Oracle && after && i + 1 < end && T(i + 1).Kind == PgTokenKind.Word && ModelWords.Contains(T(i + 1).Text):
                    Open(ClauseKind.Other, i, next);
                    MarkUnread(op, i);
                    break;
                case W.For when after && (Is(i + 1, "UPDATE") || Is(i + 1, "SHARE") || Is(i + 1, "NO") || Is(i + 1, "KEY") || Is(i + 1, "READ")): Open(ClauseKind.Other, i, next = i + 2); break;
                case W.Lock when _dialect == Dialect.MySql && after && Is(i + 1, "IN"): Open(ClauseKind.Other, i, next); break;
                case W.Settings or W.Format when _dialect == Dialect.ClickHouse && after && i + 1 < end && T(i + 1).IsIdent: Open(ClauseKind.Other, i, next); break;
                case W.Using when after && _dialect == Dialect.DuckDb && Is(i + 1, "SAMPLE"):
                    Open(ClauseKind.Other, i, next);
                    Modifier(op, i);
                    break;
                case W.Array when _dialect == Dialect.ClickHouse && Is(i + 1, "JOIN"):
                    Open(ClauseKind.ArrayJoin, Is(i - 1, "LEFT") || Is(i - 1, "INNER") ? i - 1 : i, next = i + 2);
                    break;
                // DuckDB's PIVOT / UNPIVOT statement.
                case W.Pivot when _dialect == Dialect.DuckDb && op.Verb == QueryVerb.None && StartsStatement(i, op.Start):
                    MarkUnread(op, i);
                    opened = false;
                    break;
                default: opened = false; break;
            }
            after = !opened && EndsOperand(t, after);
            for (var k = i + 1; k < Math.Min(next, end); k++) _operandOf[k - _first] = op;
            i = Math.Min(next, end) - 1;
        }
        Close(end);
        op.End = end;
        if (statement > 0 && op.Start >= end) level.Ops.Remove(op); // nothing after the last ';'
        Finish(level);
    }

    HashSet<string> RowNames(int from, int to)
    {
        var names = new HashSet<string>(_rules.Names);
        for (var i = from; i < to; i++)
            if (T(i).IsIdent) names.Add(NameOf(T(i)));
        return names;
    }

    HashSet<string>? _itemNames;

    /// <summary>The name is some FROM item's alias, or its name when it has none.</summary>
    bool NamesItem(Tok name)
    {
        if (_itemNames == null)
        {
            _itemNames = new(_rules.Names);
            foreach (var item in _scope.Items)
                if ((item.Alias ?? item.Name) is { } own) _itemNames.Add(own);
        }
        return _itemNames.Contains(NameOf(name));
    }

    QueryOperand NewOperand(QueryLevel level, int start, int statement)
    {
        var op = new QueryOperand(level, start, statement);
        level.Ops.Add(op);
        return op;
    }

    /// <summary>Statements whose SELECT is a privilege, no query.</summary>
    static readonly HashSet<string> NoQuery = Words("GRANT REVOKE ALTER DROP COMMENT");

    static readonly HashSet<string> ModelWords = Words("DIMENSION MEASURES PARTITION IGNORE KEEP RETURN REFERENCE MAIN UNIQUE RULES");

    void MarkUnread(QueryOperand op, int at)
    {
        if (op.Unread < 0 || at < op.Unread) op.Unread = at;
    }

    /// <summary>Set operations per statement of the level, the clauses that follow one, and the FROM lists.</summary>
    void Finish(QueryLevel level)
    {
        for (var k = 0; k < level.Ops.Count; k++)
        {
            var op = level.Ops[k];
            var first = k == 0 || level.Ops[k - 1].Statement != op.Statement;
            var last = k + 1 == level.Ops.Count || level.Ops[k + 1].Statement != op.Statement;
            op.InSetOperation = !(first && last);
            var own = op.Clause(ClauseKind.SelectList) != null || op.Clause(ClauseKind.From) != null || op.Clause(ClauseKind.Values) != null;
            if (last && (op.InSetOperation || !own))
                foreach (var c in op.List)
                    if (c.Kind is ClauseKind.OrderBy or ClauseKind.Limit) c.OfSetOperation = true;
            for (var c = 0; c < op.List.Count; c++)
                if (op.List[c].Kind == ClauseKind.From) c += ReadFrom(op, op.List[c], c);
        }
    }

    /// <summary>The EXCEPT of ClickHouse's <c>* EXCEPT (a)</c> / <c>* EXCEPT a</c>, not a set operator.</summary>
    bool StarModifier(int i, QueryOperand op, QueryClause? open) =>
        _rules.StarExpressions && open is { Kind: ClauseKind.SelectList } && i - 1 >= open.Start && T(i).Is("EXCEPT") && (IsP(i - 1, "*") || IsP(i - 1, ".*") || IsP(i - 1, ")"))
        && i + 1 < _last && !Is(i + 1, "SELECT") && !Is(i + 1, "ALL") && !Is(i + 1, "DISTINCT") && !Is(i + 1, "WITH") && !Is(i + 1, "FROM") && !Is(i + 1, "VALUES")
        && !(IsP(i + 1, "(") && QueryAt(i + 2, _last));

    static readonly HashSet<string> MySqlSelectOptions = Words("""
        DISTINCTROW HIGH_PRIORITY STRAIGHT_JOIN SQL_SMALL_RESULT SQL_BIG_RESULT SQL_BUFFER_RESULT SQL_NO_CACHE SQL_CACHE SQL_CALC_FOUND_ROWS
        """);

    /// <summary>The first token after SELECT's options; <paramref name="on"/>: the '(' of DISTINCT ON ( … ), or -1.</summary>
    int AfterSelectOptions(int i, int end, QueryOperand op, out int on)
    {
        on = -1;
        for (; i < end; i++)
        {
            var t = T(i);
            if (t.Is("DISTINCT") || t.Is("DISTINCTROW") && _dialect == Dialect.MySql || t.Is("UNIQUE") && _dialect == Dialect.Oracle)
            {
                op.Distinct = true;
                if (!Is(i + 1, "ON") || !IsP(i + 2, "(")) continue;
                on = i + 2;
                return on;
            }
            if (t.Is("ALL") || (_dialect == Dialect.MySql && t.Kind == PgTokenKind.Word && MySqlSelectOptions.Contains(t.Text))) continue;
            if (_dialect == Dialect.ClickHouse && t.Is("TOP") && i + 1 < end && T(i + 1).Kind == PgTokenKind.Number)
            {
                i++;
                if (Is(i + 1, "WITH") && Is(i + 2, "TIES")) i += 2;
                continue;
            }
            break;
        }
        return i;
    }

    static readonly HashSet<string> ConflictWords = Words("ROLLBACK ABORT REPLACE FAIL IGNORE");

    /// <summary>After UPDATE / DELETE / INSERT's modifiers (MySQL LOW_PRIORITY, QUICK, IGNORE …; SQLite and DuckDB OR REPLACE).</summary>
    int AfterModifiers(int i, int end)
    {
        if (_rules.OrConflictClause && Is(i, "OR") && i + 1 < end && T(i + 1).Kind == PgTokenKind.Word && ConflictWords.Contains(T(i + 1).Text)) i += 2;
        while (i < end && T(i).Kind == PgTokenKind.Word && _rules.DmlModifiers.Count > 0 && (_rules.DmlModifiers.Contains(T(i).Text) || T(i).Is("QUICK"))) i++;
        return i;
    }

    int ChainEnd(int i, int end)
    {
        while (i + 2 < end && T(i + 1).IsP(".") && T(i + 2).IsIdent) i += 2;
        return i;
    }

    /// <summary>The '(' of the column list of the INSERT at <paramref name="insert"/>, or -1 (none, or a parenthesized query).</summary>
    int InsertList(int insert, int end)
    {
        var i = AfterModifiers(insert + 1, end);
        if (Is(i, "INTO")) i++;
        if (Is(i, "TABLE")) i++; // ClickHouse INSERT INTO TABLE t
        if (i >= end || !T(i).IsIdent) return -1;
        var last = ChainEnd(i, end);
        var at = (_scope.ItemAt(last) is { AliasIndex: >= 0 } item ? item.AliasIndex : last) + 1;
        return at < end && T(at).IsP("(") && !QueryAt(at + 1, end) ? at : -1;
    }

    // ------------------------------------------------------------------------------------------------ FROM

    static readonly HashSet<string> JoinWords = Words("NATURAL INNER LEFT RIGHT FULL CROSS OUTER");

    bool IsJoinWord(string word) => JoinWords.Contains(word) || _dialect switch
    {
        Dialect.DuckDb => word.ToUpperInvariant() is "ASOF" or "POSITIONAL" or "SEMI" or "ANTI",
        Dialect.ClickHouse => word.ToUpperInvariant() is "ASOF" or "SEMI" or "ANTI" or "ANY" or "ALL" or "GLOBAL" or "PASTE" or "LOCAL",
        Dialect.CockroachDb => word.ToUpperInvariant() is "HASH" or "MERGE" or "LOOKUP" or "INVERTED",
        _ => false,
    };

    /// <summary>After the join operator that starts at <paramref name="i"/> (<c>[NATURAL] [LEFT [OUTER]] JOIN</c>, <c>CROSS APPLY</c>, STRAIGHT_JOIN), or -1: none does.</summary>
    int AfterJoin(int i, int end)
    {
        if (T(i).Kind != PgTokenKind.Word) return -1;
        for (var k = i; k < end && k < i + 5; k++)
        {
            var t = T(k);
            if (t.Is("JOIN") || (k == i && _dialect == Dialect.MySql && t.Is("STRAIGHT_JOIN"))) return k + 1;
            if (k > i && _dialect == Dialect.Oracle && t.Is("APPLY")) return k + 1;
            if (t.Kind != PgTokenKind.Word || !IsJoinWord(t.Text)) return -1;
        }
        return -1;
    }

    /// <summary>
    /// The FROM items of <paramref name="from"/> and its joins' ON / USING, added after it in the operand's clauses; returns
    /// how many clauses were added. What is no reference, join or condition is a known modifier of a table or unread.
    /// </summary>
    int ReadFrom(QueryOperand op, QueryClause from, int at)
    {
        var added = 0;
        var (i, end) = (from.Start, from.End);
        var groups = new Stack<int>();
        var lone = -1;    // the '(' of a group that holds no join yet: (t) alone is a syntax error on the PostgreSQL family
        var item = true;  // a FROM item is due
        while (i < end)
        {
            Tier2Cancellation.Check(i - from.Start);
            var t = T(i);
            if (groups.Count > 0 && i == groups.Peek())
            {
                groups.Pop();
                if (item || (lone >= 0 && _dialect is Dialect.Pg or Dialect.CockroachDb or Dialect.DuckDb)) MarkUnread(op, i);
                lone = -1;
                item = false;
                i++;
                continue;
            }
            if (item)
            {
                if (t.Is("LATERAL")) { i++; continue; }
                if (t.Is("ONLY")) { Modifier(op, i); i++; continue; }
                if (t.IsP("("))
                {
                    if (_scope.DerivedAt(i) is { } derived)
                    {
                        op.Sources.Add(derived);
                        i = AfterAlias(derived, Math.Min(CloseOf(i) + 1, end), end, op);
                        item = false;
                    }
                    else if (QueryAt(i + 1, end)) { MarkUnread(op, i); i = CloseOf(i) + 1; item = false; }
                    else { groups.Push(CloseOf(i)); lone = i++; }
                    continue;
                }
                if (t.IsIdent && _scope.ItemAt(ChainEnd(i, end)) is { } named)
                {
                    op.Sources.Add(named);
                    i = named.NameIndex + 1;
                    if (named.Kind == ScopeItemKind.Function && IsP(i, "(")) i = CloseOf(i) + 1;
                    i = AfterAlias(named, i, end, op);
                    item = false;
                    continue;
                }
                MarkUnread(op, i);
                // A join, a comma or a condition without an item before it: read on from there.
                if (t.IsP(",") || t.Is("ON") || t.Is("USING") || AfterJoin(i, end) > 0) item = false;
                else i = IsOpen(t) ? CloseOf(i) + 1 : i + 1;
                continue;
            }
            if (t.IsP(",")) { item = true; i++; continue; }
            if (AfterJoin(i, end) is var joined and > 0)
            {
                for (var k = i; k < joined; k++)
                {
                    op.MergesColumns |= T(k).Is("NATURAL");
                    op.HidesJoinSide |= T(k).Is("SEMI") || T(k).Is("ANTI");
                }
                item = true;
                lone = -1;
                i = joined;
                continue;
            }
            if (t.Is("ON"))
            {
                var stop = i + 1;
                while (stop < end && !(groups.Count > 0 && stop == groups.Peek()))
                {
                    var c = T(stop);
                    if (IsOpen(c)) { stop = Math.Min(CloseOf(stop) + 1, end); continue; }
                    if (c.IsP(",") || (c.Kind == PgTokenKind.Word && !AfterDot(stop) && (c.Is("ON") || (c.Is("USING") && IsP(stop + 1, "(")) || AfterJoin(stop, end) > 0))) break;
                    stop++;
                }
                op.List.Insert(at + ++added, new QueryClause(ClauseKind.On, op, i, i + 1) { End = stop });
                i = stop;
                continue;
            }
            if (t.Is("USING"))
            {
                // MERGE INTO t USING s, DELETE FROM t USING u: another item.
                if (op.Verb is QueryVerb.Merge or QueryVerb.Delete && !(IsP(i + 1, "(") && !QueryAt(i + 2, end) && op.Sources.Count > 1)) { item = true; i++; continue; }
                var list = IsP(i + 1, "(") ? i + 1 : -1;
                // ClickHouse: USING a, b without parentheses.
                if (list < 0 && _dialect == Dialect.ClickHouse)
                {
                    var stop = i + 1;
                    while (stop < end && (T(stop).IsIdent && AfterJoin(stop, end) < 0 || T(stop).IsP(","))) stop++;
                    op.List.Insert(at + ++added, new QueryClause(ClauseKind.Using, op, i, i + 1) { End = stop });
                    op.MergesColumns = true;
                    i = Math.Max(stop, i + 1);
                    continue;
                }
                if (list < 0) { MarkUnread(op, i); i++; continue; }
                op.MergesColumns = true;
                op.List.Insert(at + ++added, new QueryClause(ClauseKind.Using, op, i, list + 1) { End = Math.Min(CloseOf(list), end) });
                i = CloseOf(list) + 1;
                continue;
            }
            if (AfterTableModifier(i, end) is var past and > 0) { Modifier(op, i); i = past; continue; }
            MarkUnread(op, i);
            i = IsOpen(t) ? CloseOf(i) + 1 : i + 1;
        }
        return added;
    }

    static void Modifier(QueryOperand op, int at) => op.ModifierList.Add(at);

    /// <summary>After an item's alias and column list, from the end of its name, call or query.</summary>
    int AfterAlias(ScopeItem item, int i, int end, QueryOperand op)
    {
        if (item.Kind == ScopeItemKind.Function && Is(i, "WITH") && Is(i + 1, "ORDINALITY")) i += 2;
        // emp@remote: another database's table.
        if (i < end && T(i).IsDbLink) Modifier(op, i++);
        if (item.AliasIndex < i) return Math.Min(i, end);
        if (item.AliasIndex > i + (Is(i, "AS") ? 1 : 0)) MarkUnread(op, i);
        i = item.AliasIndex + 1;
        if (item.ColumnNames != null && IsP(i, "(")) i = CloseOf(i) + 1;
        return Math.Min(i, end);
    }

    /// <summary>
    /// After a known modifier of the table before <paramref name="i"/>, or -1: PARTITION ( … ), TABLESAMPLE, SAMPLE, FINAL, AS
    /// OF …, VERSIONS …, index hints, INDEXED BY. None adds a source or a column.
    /// </summary>
    int AfterTableModifier(int i, int end)
    {
        var t = T(i);
        // CockroachDB t@index, t@{FORCE_INDEX=ix}.
        if (_dialect == Dialect.CockroachDb && t.IsP("@") && i + 1 < end) return IsOpen(T(i + 1)) ? Math.Min(CloseOf(i + 1) + 1, end) : i + 2;
        if (t.Kind != PgTokenKind.Word) return -1;
        int Parens(int k) => k < end && T(k).IsP("(") ? Math.Min(CloseOf(k) + 1, end) : -1;
        // An expression (a sample size, a point in time) up to the next join, condition, comma or item end.
        int Expression(int k)
        {
            while (k < end && !T(k).IsP(",") && !T(k).IsP(")") && !T(k).Is("ON") && !T(k).Is("USING") && AfterJoin(k, end) < 0) k = IsOpen(T(k)) ? Math.Min(CloseOf(k) + 1, end) : k + 1;
            return k;
        }
        switch (_dialect)
        {
            case Dialect.Pg or Dialect.CockroachDb or Dialect.DuckDb when t.Is("TABLESAMPLE"):
                return Expression(i + 1);
            case Dialect.CockroachDb or Dialect.MySql when t.Is("AS") && Is(i + 1, "OF"): // TiDB: AS OF TIMESTAMP
                return Expression(i + 2);
            case Dialect.DuckDb when t.Is("AT") && IsP(i + 1, "("):
                return Parens(i + 1);
            case Dialect.ClickHouse when t.Is("FINAL"):
                return i + 1;
            case Dialect.ClickHouse when t.Is("SAMPLE"):
                return Expression(i + 1);
            case Dialect.Sqlite when t.Is("INDEXED") && Is(i + 1, "BY"):
                return i + 3;
            case Dialect.Sqlite when t.Is("NOT") && Is(i + 1, "INDEXED"):
                return i + 2;
            case Dialect.MySql when t.Is("PARTITION"):
                return Parens(i + 1);
            case Dialect.MySql when t.Is("FOR") && Is(i + 1, "SYSTEM_TIME"):
                return Expression(i + 2);
            case Dialect.MySql when (t.Is("USE") || t.Is("FORCE") || t.Is("IGNORE")) && (Is(i + 1, "INDEX") || Is(i + 1, "KEY")):
                for (var k = i + 2; k < end && k < i + 6; k++)
                    if (T(k).IsP("(")) return Parens(k);
                return -1;
            case Dialect.Oracle when t.Is("PARTITION") || t.Is("SUBPARTITION") || t.Is("SAMPLE"):
                for (var k = i + 1; k < end && k < i + 3; k++)
                    if (T(k).IsP("(")) return Parens(k);
                return -1;
            case Dialect.Oracle when t.Is("AS") && Is(i + 1, "OF") || t.Is("VERSIONS"):
                return Expression(i + 2);
            default:
                return -1;
        }
    }

    // ------------------------------------------------------------------------------------------------ select items

    readonly Dictionary<QueryClause, IReadOnlyList<SelectItem>> _items = [];

    /// <summary>The items of a <see cref="ClauseKind.SelectList"/> or <see cref="ClauseKind.Returning"/> clause, read on first use.</summary>
    public IReadOnlyList<SelectItem> ItemsOf(QueryClause clause)
    {
        if (_items.TryGetValue(clause, out var known)) return known;
        var items = new List<SelectItem>();
        foreach (var (a, b) in Split(clause.Start, clause.End))
            if (b > a) items.Add(ReadItem(a, b));
        return _items[clause] = items;
    }

    /// <summary>[start, end) cut at the commas outside any bracket; an empty part where nothing stands between two commas.</summary>
    internal IEnumerable<(int Start, int End)> Split(int start, int end)
    {
        if (start >= end) yield break;
        var from = start;
        for (var i = start; i < end; i++)
        {
            Tier2Cancellation.Check(i - start);
            var t = T(i);
            if (IsOpen(t)) { i = Math.Min(CloseOf(i), end); continue; }
            if (!t.IsP(",")) continue;
            yield return (from, i);
            from = i + 1;
        }
        yield return (from, end);
    }

    /// <summary>The second words of type names, which end a cast, not name an item (<c>x::double precision</c>).</summary>
    static readonly HashSet<string> TypeTails = Words("PRECISION VARYING ZONE");

    SelectItem ReadItem(int a, int b)
    {
        var (start, end, alias) = (a, b, -1);
        var last = T(b - 1);
        var names = last.IsIdent || (_rules.StringAliases && last.Kind == PgTokenKind.String);
        // DuckDB: SELECT name: expression.
        if (_dialect == Dialect.DuckDb && b - a >= 3 && T(a).IsIdent && T(a + 1).IsP(":")) (alias, start) = (a, a + 2);
        else if (names && b - a >= 3 && T(b - 2).Is("AS") && !AfterDot(b - 2)) (alias, end) = (b - 1, b - 2);
        else if (names && b - a >= 2 && BareAlias(a, b)) (alias, end) = (b - 1, b - 1);

        var (kind, chain) = Classify(start, end);
        return new SelectItem { Kind = kind, Start = a, End = b, AliasIndex = alias, ExpressionStart = start, ExpressionEnd = end, Chain = chain };
    }

    /// <summary>The last token of the item [a, b) names it without AS: it follows a complete operand and is no word of the expression.</summary>
    bool BareAlias(int a, int b)
    {
        var (last, before) = (T(b - 1), T(b - 2));
        if (last.Kind == PgTokenKind.Word && (IsReserved(last.Text) || TypeTails.Contains(last.Text))) return false;
        if (b - 3 >= a && T(b - 3).Is("INTERVAL")) return false; // INTERVAL '1' DAY
        if (last.Kind == PgTokenKind.String && (before.Kind == PgTokenKind.String || (before.Kind == PgTokenKind.Word && LiteralPrefix(before, last)))) return false;
        return EndsOperand(before, b - 3 >= a && (T(b - 3).Is("NOT") || EndsOperand(T(b - 3), false))) && !before.IsP("*") && !before.IsP(".*");
    }

    /// <summary>Words that make the string after them a typed literal, not an alias.</summary>
    static readonly HashSet<string> Literals = Words("DATE TIME TIMESTAMP DATETIME");

    /// <summary>The word makes the string after it one literal: DATE '…', b'01' and x'ff' (nothing between), MySQL's _utf8mb4 '…'.</summary>
    bool LiteralPrefix(Tok word, Tok text) => IsReserved(word.Text) || Literals.Contains(word.Text) || word.Text[0] == '_' || (word.Text.Length == 1 && word.End == text.Offset);

    (SelectItemKind, IReadOnlyList<int>) Classify(int start, int end)
    {
        if (start >= end) return (SelectItemKind.Expression, []);
        if (T(start).IsP("*")) return (end - start == 1 ? SelectItemKind.Star : SelectItemKind.StarExpression, []);
        if (T(start).IsIdent)
        {
            var chain = new List<int> { start };
            var i = start + 1;
            while (i + 1 < end && T(i).IsP(".") && T(i + 1).IsIdent)
            {
                chain.Add(i + 1);
                i += 2;
            }
            if (i < end && (T(i).IsP(".*") || (T(i).IsP(".") && IsP(i + 1, "*"))))
                return (i + (T(i).IsP(".*") ? 1 : 2) >= end ? SelectItemKind.QualifiedStar : SelectItemKind.StarExpression, chain);
            // A bare reserved word is a value or a keyword (NULL, CURRENT_DATE, SYSDATE); Oracle's ROWID is a column of the row.
            if (i == end && (chain.Count > 1 || T(start).Kind == PgTokenKind.QuotedIdent || !IsReserved(T(start).Text) || (_dialect == Dialect.Oracle && T(start).Is("ROWID"))))
                return (SelectItemKind.Column, chain);
        }
        if (_rules.StarExpressions)
            for (var i = start; i < end; i++)
            {
                if (T(i).IsP("(") && QueryAt(i + 1, end)) { i = CloseOf(i); continue; }
                if (T(i).Is("COLUMNS") && IsP(i + 1, "(") && !AfterDot(i)) return (SelectItemKind.StarExpression, []);
            }
        return (SelectItemKind.Expression, []);
    }
}
