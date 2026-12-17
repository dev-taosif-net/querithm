using Querithm.Contract;
using Querithm.Intelligence.Checks;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql.Checks;

/// <summary>One statement's queries as the shared rules read them (<see cref="TokenChecks"/>).</summary>
sealed class StatementCheck
{
    readonly List<PgToken> _code;
    readonly string _text;
    readonly PgCompletionRules _rules;
    readonly Dialect _dialect;
    readonly Relations _relations;
    readonly StatementScope _scope;
    readonly StatementStructure _structure;
    readonly Dictionary<ScopeItem, CheckSource> _sources = [];
    readonly List<MissingTable> _missing = [];
    readonly Dictionary<ScopeItem, QueryOperand> _operandOf = [];

    public StatementCheck(List<PgToken> code, string text, PgCompletionRules rules, Relations relations)
    {
        _code = code;
        _text = text;
        _rules = rules;
        _dialect = rules.Dialect;
        _relations = relations;
        _scope = StatementScope.Read(code, rules);
        _structure = _scope.Structure;
        if (_dialect == Dialect.MySql)
            foreach (var op in _structure.Levels.SelectMany(l => l.Operands).Where(o => o.Verb == QueryVerb.Delete))
                if (AtTop(op.Start, op.End, i => Is(i, "USING")) is >= 0 and var list) _named.UnionWith(op.Items.Where(x => x.NameIndex >= 0 && x.NameIndex < list));
    }

    /// <summary>MySQL's <c>DELETE FROM c USING customers c JOIN …</c>: the names before USING are those after it, no tables of their own.</summary>
    readonly HashSet<ScopeItem> _named = [];

    IReadOnlyList<ScopeItem> ItemsOf(QueryOperand op) => _named.Count == 0 ? op.Items : [.. op.Items.Where(i => !_named.Contains(i))];

    /// <summary>The first token between two outside every bracket there that is wanted; -1 for none.</summary>
    int AtTop(int from, int to, Func<int, bool> wanted)
    {
        for (var i = from; i < to; i++)
        {
            if (wanted(i)) return i;
            if ((IsP(i, "(") || IsP(i, "[") || IsP(i, "{")) && _structure.CloseOf(i) is var close && close < to) i = close;
        }
        return -1;
    }

    public void Run(NameChecks checks, CancellationToken ct)
    {
        if (!Finished() || Template()) return;
        foreach (var level in _structure.Levels)
            foreach (var op in level.Operands)
                foreach (var item in op.Items) _operandOf.TryAdd(item, op);

        var idle = IdleCtes();
        // Oracle looks up the names of such a body, and checks its GROUP BY no further (measured on 26ai).
        if (_dialect == Dialect.Oracle) (_ungrouped, idle) = (idle, []);
        // The tables first: their answers say which columns are known.
        foreach (var item in _scope.Items)
        {
            if (idle.Count > 0 && item.NameIndex >= 0 && idle.Any(r => item.NameIndex >= r.Start && item.NameIndex < r.End)) continue;
            if (item.Kind != ScopeItemKind.Table || item.NameIndex < 0 || _named.Contains(item) || _structure.OperandAt(item.NameIndex) is not { Unread: < 0 }) continue;
            Source(item);
        }
        foreach (var m in _missing) checks.Check(m);

        foreach (var level in _structure.Levels)
            foreach (var op in level.Operands)
            {
                ct.ThrowIfCancellationRequested();
                if (checks.Full) return;
                if (op.Unread >= 0 || op.Verb == QueryVerb.None || idle.Any(r => op.Start >= r.Start && op.Start < r.End)) continue;
                checks.Check(Query(op));
                if (op.Verb == QueryVerb.Insert) foreach (var of in TargetRow(op)) checks.Check(of);
            }
    }

    List<(int Start, int End)> _ungrouped = [];

    /// <summary>The bodies of CTEs nothing reads: these engines never look inside one (measured), so what is wrong there stops nothing.</summary>
    List<(int Start, int End)> IdleCtes()
    {
        if (_dialect is not (Dialect.Sqlite or Dialect.DuckDb or Dialect.ClickHouse or Dialect.MySql or Dialect.Oracle)) return [];
        var bodies = _scope.CteDefinitions.Select(i => (Name: i, Body: BodyOf(i))).Where(b => b.Body.Start >= 0).ToList();
        if (bodies.Count == 0) return [];
        var read = new HashSet<int>();
        // A body that is read only from bodies nothing reads is as idle: until no more become read.
        for (var more = true; more;)
        {
            more = false;
            foreach (var item in _scope.Items)
                if (item.Kind == ScopeItemKind.CteReference && !read.Contains(item.CteIndex)
                    && !bodies.Any(b => !read.Contains(b.Name) && item.NameIndex >= b.Body.Start && item.NameIndex < b.Body.End)) more |= read.Add(item.CteIndex);
        }
        return [.. bodies.Where(b => !read.Contains(b.Name)).Select(b => b.Body)];
    }

    /// <summary>The brackets after a CTE's name and column list: <c>w (a, b) AS [NOT] [MATERIALIZED] ( … )</c>.</summary>
    (int Start, int End) BodyOf(int name)
    {
        var i = name + 1;
        if (IsP(i, "(")) i = _structure.CloseOf(i) + 1;
        while (Is(i, "AS") || Is(i, "NOT") || Is(i, "MATERIALIZED")) i++;
        return IsP(i, "(") ? (i + 1, _structure.CloseOf(i)) : (-1, -1);
    }

    PgToken T(int i) => _code[i];
    bool Is(int i, string word) => i >= 0 && i < _code.Count && _code[i].Is(word);
    bool IsP(int i, string p) => i >= 0 && i < _code.Count && _code[i].Kind is PgTokenKind.Punct or PgTokenKind.Operator && _code[i].Text == p;
    bool IsIdent(int i) => i >= 0 && i < _code.Count && _code[i].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;
    int EndOf(int i) => T(i).Offset + T(i).Length;
    (int, int) SpanOf(int i) => (T(i).Offset, EndOf(i));
    bool Adjacent(int i) => i > 0 && i < _code.Count && EndOf(i - 1) == T(i).Offset;

    // ------------------------------------------------------------------------------------------------ what is not checked

    static HashSet<string> Words(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>Words that want something after them: a statement that ends in one is still being typed.</summary>
    static readonly HashSet<string> Wants = Words("""
        SELECT DISTINCT FROM JOIN ON USING WHERE AND OR NOT BY HAVING SET IN LIKE ILIKE BETWEEN IS AS UNION EXCEPT INTERSECT MINUS INTO VALUES LIMIT OFFSET RETURNING CASE WHEN
        THEN ELSE INNER LEFT RIGHT FULL CROSS NATURAL OUTER GROUP ORDER PARTITION OVER WITH UPDATE INSERT DELETE
        """);

    static readonly HashSet<string> Starts = Words("SELECT INSERT UPDATE DELETE MERGE CREATE DROP ALTER TRUNCATE");
    static readonly HashSet<string> StartsAfter = Words("""
        UNION ALL EXCEPT INTERSECT MINUS DISTINCT AS THEN DO FOR KEY EXPLAIN ANALYZE ANALYSE VERBOSE BY OR NO ON PLAN EXTENDED OF
        """);

    static readonly HashSet<string> ClauseWords = Words("FROM JOIN UNION EXCEPT INTERSECT WHERE GROUP ORDER HAVING ON USING LIMIT SET VALUES INTO SELECT");

    /// <summary>
    /// The statement is whole: every bracket closed, nothing missing after its last word, after a comma or after a dot, and it is
    /// one statement — two without a ';' between them read as one here, and their names would be looked up in the wrong one.
    /// </summary>
    bool Finished()
    {
        var last = T(_code.Count - 1);
        if (last.Kind == PgTokenKind.Word ? Wants.Contains(last.Text) : last.Kind is PgTokenKind.Punct or PgTokenKind.Operator && last.Text is not (")" or "]" or "}" or "*" or ".*")) return false;
        if (last.Kind == PgTokenKind.String && (last.Length < 2 || last.Text[^1] is not ('\'' or '"' or '`'))) return false;
        // DuckDB's WITH RECURSIVE t USING KEY (a) AS (…): the statement reader does not know it.
        if (_dialect == Dialect.DuckDb && Enumerable.Range(0, _code.Count).Any(i => Is(i, "USING") && Is(i + 1, "KEY") && IsP(i + 2, "("))) return false;
        var (insert, selected) = (false, false);
        var depth = 0;
        var selects = T(0).Is("SELECT");
        for (var i = 0; i < _code.Count; i++)
        {
            var t = T(i);
            if (depth == 0 && t.Kind == PgTokenKind.Word && _rules.SetOperators.Contains(t.Text)) selects = false;
            if (t.Kind == PgTokenKind.Word)
            {
                if (depth == 0 && i > 0 && Starts.Contains(t.Text) && !IsP(i - 1, ".") && !IsP(i + 1, "(") && _rules.IsReserved(t.Text))
                {
                    var before = T(i - 1);
                    var query = t.Is("SELECT");
                    // SELECT count(*) ⏎ SELECT a FROM t: two statements, the first without its ';'. (A bracket before the first SELECT is a CTE's.)
                    if (query && selects && before.Kind is PgTokenKind.Punct or PgTokenKind.Operator) return false;
                    selects |= query;
                    if (query && _dialect == Dialect.DuckDb && T(0).Is("FROM") && !selected) { selected = true; continue; } // FROM t SELECT a
                    if (!(before.Kind is PgTokenKind.Punct or PgTokenKind.Operator && before.Text is ")" or "(") && !(before.Kind == PgTokenKind.Word && StartsAfter.Contains(before.Text)) && !(query && insert)) return false;
                }
                // PostgreSQL takes any word after AS (x AS from): the statement reader takes it for the clause.
                if (Is(i - 1, "AS") && ClauseWords.Contains(t.Text) && !IsP(i + 1, "(") && !t.Is("SELECT")) return false;
                // TiDB and CockroachDB: FROM t AS OF TIMESTAMP … [alias]: the reader takes OF for the alias.
                if (t.Is("OF") && Is(i - 1, "AS") && (Is(i + 1, "SYSTEM") || Is(i + 1, "TIMESTAMP") || Is(i + 1, "SCN") || Is(i + 1, "PERIOD"))) return false;
                if (depth == 0 && (t.Is("INSERT") || t.Is("REPLACE") || t.Is("UPSERT"))) insert = true;
                continue;
            }
            if (t.Kind is not (PgTokenKind.Punct or PgTokenKind.Operator)) continue;
            switch (t.Text)
            {
                case "(" or "[" or "{":
                    depth++;
                    if (_structure.CloseOf(i) >= _code.Count) return false;
                    break;
                case ")" or "]" or "}":
                    depth--;
                    if (depth < 0) return false;
                    break;
                case ";": return false;
                case "," when i == 0 || i + 1 >= _code.Count || IsP(i + 1, ",") || IsP(i + 1, ")") || IsP(i - 1, "(") || T(i + 1).Kind == PgTokenKind.Word && T(i + 1).Text.ToUpperInvariant() is "FROM" or "WHERE" or "GROUP" or "ORDER" or "HAVING" or "LIMIT":
                    return false;
                // ClickHouse's j.^a: a path in a JSON column.
                case { Length: > 1 } path when path[0] == '.' && path != ".*": return false;
                // o. FROM …: the column is not typed yet.
                case "." when !(IsIdent(i + 1) && Adjacent(i + 1)) && !IsP(i + 1, "*") && !(i + 1 < _code.Count && T(i + 1).Kind is PgTokenKind.Number): return false;
            }
        }
        foreach (var level in _structure.Levels)
        {
            for (var k = 1; k < level.Operands.Count; k++)
                if (level.Operands[k].Statement == level.Operands[k - 1].Statement && !level.Operands[k].InSetOperation) return false;
            foreach (var op in level.Operands)
                foreach (var c in op.Clauses)
                    if (c.Start >= c.End && c.Kind is not (ClauseKind.Other or ClauseKind.Values)) return false;
        }
        return true;
    }

    /// <summary>A template's or another tool's placeholders: what stands there is not known, so neither is the statement.</summary>
    bool Template()
    {
        for (var i = 0; i < _code.Count; i++)
        {
            var t = T(i);
            if (t.Kind is not (PgTokenKind.Punct or PgTokenKind.Operator)) continue;
            // {{ name }}, ${name}, #{name}, {% if %}; a lone brace is a struct or a parameter only on DuckDB and ClickHouse.
            if (t.Text[^1] == '{' && (_dialect is not (Dialect.DuckDb or Dialect.ClickHouse) || t.Length > 1 || IsP(i + 1, "{") && Adjacent(i + 1) || i + 1 < _code.Count && T(i + 1).Text.StartsWith('%') || Before(t.Offset) is '$' or '#')) return true;
            // <name>
            if (t.Text[^1] == '<' && Adjacent(i + 1) && IsIdent(i + 1) && Adjacent(i + 2) && T(i + 2).Text.StartsWith('>')) return true;
            // %(name)s
            if (t.Text[^1] == '%' && IsP(i + 1, "(") && Adjacent(i + 1) && IsIdent(i + 2) && IsP(i + 3, ")") && Adjacent(i + 4) && IsIdent(i + 4)) return true;
        }
        return false;
    }

    char Before(int offset) => offset > 0 ? _text[offset - 1] : ' ';

    /// <summary><c>@name</c>, <c>:name</c>, <c>$name</c>, <c>&amp;name</c>, <c>%name</c>, <c>#name</c>: a parameter, whatever the dialect makes of it.</summary>
    bool Placeholder(int i) => Before(T(i).Offset) is '@' or ':' or '$' or '#' or '%' or '&' or '?' or '\\';

    // ------------------------------------------------------------------------------------------------ sources

    CheckSource Source(ScopeItem item)
    {
        if (_sources.TryGetValue(item, out var known)) return known;
        _sources[item] = Make(item, null, null); // while it is read: a recursive CTE's own name
        var (table, columns) = item.Kind switch
        {
            _ when NamedElsewhere(item) => (null, null),
            ScopeItemKind.Table => Table(item),
            ScopeItemKind.Function => (null, null),
            _ => (null, Query(item)),
        };
        return _sources[item] = Make(item, table, columns);
    }

    /// <summary>
    /// ClickHouse looks a FROM name up among every CTE and alias of the statement, a later one too: <c>WITH q AS (SELECT * FROM
    /// dept), dept AS (…)</c> reads the CTE in q (measured on 26.8). What such a name is stays open here.
    /// </summary>
    bool NamedElsewhere(ScopeItem item) => _dialect == Dialect.ClickHouse && item is { Schema: null, Name: { } name, Kind: ScopeItemKind.Table or ScopeItemKind.CteReference }
        && (_scope.CteDefinitions.Any(c => (item.Kind != ScopeItemKind.CteReference || c != item.CteIndex) && _rules.Names.Equals(_scope.NameOf(c), name))
            || _scope.Items.Any(i => !ReferenceEquals(i, item) && i.Alias != null && _rules.Names.Equals(i.Alias, name)));

    CheckSource Make(ScopeItem item, SnapObject? table, IReadOnlyCollection<string>? columns)
    {
        var name = item.AliasIndex >= 0 ? item.AliasIndex : item.NameIndex;
        return new CheckSource
        {
            Label = item.Alias ?? item.Name, LabelText = name >= 0 ? T(name).Text : "", Aliased = item.Alias != null,
            TableName = item.Kind == ScopeItemKind.Table ? item.Name : null, TableSchema = item.Schema ?? table?.Schema, Table = table, Columns = columns,
            Offset = item.Chain.Count > 0 ? T(item.Chain[0]).Offset : item.Inner.Start >= 0 ? T(Math.Min(item.Inner.Start, _code.Count - 1)).Offset : int.MaxValue,
            Element = ElementOf(item), Several = _several.Contains(item),
        };
    }

    readonly HashSet<ScopeItem> _several = [];

    /// <summary>How many commas of its FROM list stand before the item (its own list's, not those inside brackets).</summary>
    int ElementOf(ScopeItem item)
    {
        if (!_operandOf.TryGetValue(item, out var op)) return 0;
        var at = item.Chain.Count > 0 ? item.Chain[0] : item.Inner.Start;
        foreach (var c in op.Clauses)
            if (c.Kind == ClauseKind.From && at >= c.Start && at < c.End) return Commas(c.Start, at);
        return 0;
    }

    int Commas(int from, int to)
    {
        var n = 0;
        for (var i = from; i < to; i++)
        {
            if (IsP(i, ",")) n++;
            else if ((IsP(i, "(") || IsP(i, "[") || IsP(i, "{")) && _structure.CloseOf(i) is var close && close < to) i = close;
        }
        return n;
    }

    (SnapObject?, IReadOnlyCollection<string>?) Table(ScopeItem item)
    {
        var last = item.NameIndex;
        // emp@remote, @tab, :tab, 'x'.t, U&"…": not a name of this schema.
        if (last + 1 < _code.Count && T(last + 1) is { Kind: PgTokenKind.Operator } link && link.Text[0] == '@' || Placeholder(item.Chain[0]) || item.Chain.Count > 3 || UnicodeEscape(item.Chain[0])) return (null, null);
        // INSERT INTO TABLE …, a word of some form the reader does not know: no table is called so without quotes.
        if (item.Chain.Count == 1 && T(last) is { Kind: PgTokenKind.Word } word && _rules.IsReserved(word.Text)) return (null, null);
        var answer = _relations.Find(item.Catalog, item.Schema, item.Name!);
        // MariaDB's WITH RECURSIVE reads a CTE defined further on; elsewhere the name may be a slip of one.
        if (answer.Missing && !_scope.CteDefinitions.Any(c => _rules.Names.Equals(_scope.NameOf(c), item.Name))) _missing.Add(new MissingTable(_text[T(item.Chain[0]).Offset..EndOf(last)], item.Name!, SpanOf(last)));
        if (answer.Several) _several.Add(item);
        // A column alias list renames the first columns: FROM t AS x (a, b).
        if (item.ColumnNames != null) return (null, null);
        return (answer.Table, answer.Columns);
    }

    /// <summary>Queries read inside each other deeper than this are not followed.</summary>
    const int MaxDepth = 24;
    int _depth;

    /// <summary>The columns of a derived table or a CTE, or null when one of them is not known by name.</summary>
    IReadOnlyCollection<string>? Query(ScopeItem item)
    {
        if (_depth >= MaxDepth || item.Inner.Start < 0 || item.Inner.Start >= _code.Count) return null;
        _depth++;
        try
        {
            // WITH w AS ( … ) SEARCH … SET o / CYCLE … SET c: columns of their own.
            if (Is(item.Inner.End + 1, "SEARCH") || Is(item.Inner.End + 1, "CYCLE")) return null;
            // WITH RECURSIVE emp AS (SELECT … FROM emp): without a UNION nothing recurses, and the name may be the table's (DuckDB).
            if (item.Kind == ScopeItemKind.CteReference && item.NameIndex >= item.Inner.Start && item.NameIndex < item.Inner.End && LevelAt(item.Inner.Start) is not { Operands.Count: > 1 }) return null;
            var columns = Projection(item.Inner.Start);
            var names = item.Kind == ScopeItemKind.CteReference ? CteNames(item.CteIndex) : item.ColumnNames;
            if (item.Kind == ScopeItemKind.CteReference && item.ColumnNames != null) return null;
            if (names is { Count: > 0 })
            {
                if (columns == null || names.Count > columns.Count) return null;
                columns = [.. names, .. columns.Skip(names.Count)];
            }
            if (columns == null || columns.Contains(null)) return null;
            return columns.Select(c => c!).ToHashSet(_rules.Names);
        }
        finally { _depth--; }
    }

    /// <summary>The column list after a CTE's name; null without one.</summary>
    List<string?>? CteNames(int name)
    {
        if (name < 0 || !IsP(name + 1, "(")) return null;
        var close = _structure.CloseOf(name + 1);
        var list = new List<string?>();
        for (var i = name + 2; i < close; i++) if (IsIdent(i)) list.Add(_scope.NameOf(i));
        return list;
    }

    readonly Dictionary<int, QueryLevel> _levelAt = [];

    QueryLevel? LevelAt(int start)
    {
        if (_levelAt.Count == 0) foreach (var l in _structure.Levels) _levelAt.TryAdd(l.Start, l);
        return _levelAt.GetValueOrDefault(start);
    }

    /// <summary>A query's output columns in order: their names, null for one without a name of its own; null when their number is not known.</summary>
    List<string?>? Projection(int start)
    {
        if (LevelAt(start)?.Operands is not [var op, ..] || op.Unread >= 0) return null;
        var list = op.Verb == QueryVerb.Select ? op.Clause(ClauseKind.SelectList) : op.Verb is QueryVerb.Insert or QueryVerb.Update or QueryVerb.Delete ? op.Clause(ClauseKind.Returning) : null;
        if (op.Verb == QueryVerb.Values && op.Clause(ClauseKind.Values) is { } values && IsP(values.Start, "("))
            return [.. Enumerable.Repeat<string?>(null, Commas(values.Start + 1, _structure.CloseOf(values.Start)) + 1)];
        if (list == null) return null;
        var result = new List<string?>();
        foreach (var item in _structure.ItemsOf(list))
            switch (item.Kind)
            {
                case SelectItemKind.Star when op.Verb == QueryVerb.Select:
                    if (op.MergesColumns || op.HidesJoinSide || ItemsOf(op).Count == 0 || op.Clause(ClauseKind.ArrayJoin) != null) return null;
                    foreach (var s in ItemsOf(op))
                    {
                        if (Source(s).Columns is not { } columns) return null;
                        result.AddRange(columns);
                    }
                    break;
                case SelectItemKind.QualifiedStar when item.Chain.Count == 1:
                    var named = ItemsOf(op).FirstOrDefault(s => _rules.RelationNames.Equals(s.Alias ?? s.Name, _scope.NameOf(item.Chain[0])));
                    if (named == null || Source(named).Columns is not { } of) return null;
                    result.AddRange(of);
                    break;
                case SelectItemKind.Column or SelectItemKind.Expression:
                    result.Add(item.AliasIndex >= 0 ? Label(item.AliasIndex) : item.Kind == SelectItemKind.Column && !Placeholder(item.Chain[0]) ? _scope.NameOf(item.Chain[^1]) : null);
                    break;
                default: return null;
            }
        return result;
    }

    /// <summary>An alias as a name: an identifier, or a string where the dialect takes one.</summary>
    string? Label(int i) => IsIdent(i) ? _scope.NameOf(i) : T(i) is { Kind: PgTokenKind.String, Length: > 2 } s && !s.Text.AsSpan(1, s.Length - 2).ContainsAny('\'', '"', '\\') ? s.Text[1..^1] : null;

    // ------------------------------------------------------------------------------------------------ queries

    /// <summary>The sources visible in an operand: its own FROM items, then those around it, level by level.</summary>
    CheckScope Scope(QueryOperand op)
    {
        var unread = false;
        for (var (child, parent) = (op, op.Level.Parent); parent != null; (child, parent) = (parent, parent.Level.Parent))
            unread |= parent.Unread >= 0 || parent.Verb is QueryVerb.None || parent.Clause(ClauseKind.ArrayJoin) != null
                // RETURNING (SELECT …), ON CONFLICT … SET a = (SELECT …) and its WHERE, ON DUPLICATE KEY UPDATE: the subquery sees the table
                // that is inserted into, and the row. (A fix that joined the table here would have written other values.)
                || parent.Verb == QueryVerb.Insert && _structure.ClauseAt(child.Level.Start - 1) is var at && (at == null || at.Kind is ClauseKind.Returning or ClauseKind.Set || parent.Clause(ClauseKind.Set) is { } set && at.Start > set.Keyword);
        var around = new List<List<CheckSource>>();
        (int, int)? level = null;
        foreach (var item in _scope.VisibleAt(op.Start))
        {
            if (item.InsertTarget || op.Items.Contains(item) || _named.Contains(item)) continue;
            if (level != item.Level) { around.Add([]); level = item.Level; }
            around[^1].Add(Source(item));
        }
        CheckScope? outer = unread ? new CheckScope { Sources = [], Open = true } : null;
        for (var i = around.Count - 1; i >= 0; i--) outer = new CheckScope { Sources = around[i], Outer = outer };
        List<CheckSource> own = [.. ItemsOf(op).Where(i => !i.InsertTarget).Select(Source)];
        // ClickHouse's ARRAY JOIN tags AS tag, a nested array's fields (n.x): names of its own, which are not all read here.
        if (op.Clause(ClauseKind.ArrayJoin) is { } arrays)
            for (var i = arrays.Start; i < arrays.End; i++)
                if (IsIdent(i) && (i + 1 >= arrays.End || IsP(i + 1, ","))) own.Add(new CheckSource { Label = _scope.NameOf(i), LabelText = T(i).Text });
        return new CheckScope { Sources = own, Outer = outer, Open = op.HidesJoinSide };
    }

    static CheckClause KindOf(ClauseKind k) => k switch
    {
        ClauseKind.SelectList => CheckClause.Select, ClauseKind.On => CheckClause.On, ClauseKind.Where => CheckClause.Where, ClauseKind.GroupBy => CheckClause.GroupBy,
        ClauseKind.Having => CheckClause.Having, ClauseKind.OrderBy => CheckClause.OrderBy, ClauseKind.Set => CheckClause.Set, ClauseKind.InsertColumns => CheckClause.Insert, _ => CheckClause.Other,
    };

    CheckQuery Query(QueryOperand op)
    {
        var refs = new List<CheckRef>();
        var byName = new Dictionary<int, CheckRef>();
        var list = op.Clause(ClauseKind.SelectList);
        var items = list != null ? _structure.ItemsOf(list) : [];
        var outputs = Outputs(items);
        var aliases = Aliases(items);
        var set = op.Clause(ClauseKind.Set);
        foreach (var c in op.Clauses)
        {
            if (c.OfSetOperation || c.Kind is ClauseKind.Using or ClauseKind.From or ClauseKind.Limit or ClauseKind.Other || c.Kind is ClauseKind.Values or ClauseKind.MergeWhen && op.Verb != QueryVerb.Merge) continue;
            // SQLite and DuckDB: RETURNING has the changed table's columns alone, whatever FROM or USING reads.
            if (c.Kind == ClauseKind.Returning && _dialect is Dialect.Sqlite or Dialect.DuckDb && op.Verb is QueryVerb.Update or QueryVerb.Delete && op.Items.Count > 1) continue;
            // INSERT … ON CONFLICT DO UPDATE SET a = excluded.a WHERE …: what is read there is the conflicting row's.
            if (op.Verb == QueryVerb.Insert && (c.Kind == ClauseKind.Returning || set != null && c.Start > set.Keyword && !ReferenceEquals(c, set))) continue;
            var item = 0;
            foreach (var r in _structure.ReferencesOf(c))
            {
                if (r.Role == ColumnRole.Merged || op.Verb == QueryVerb.Insert && c.Kind == ClauseKind.Set && r.Role != ColumnRole.Target) continue;
                if (c.Kind == ClauseKind.SelectList) while (item < items.Count && r.Chain[0] >= items[item].End) item++;
                var made = Ref(op, c, r, aliases, c.Kind == ClauseKind.SelectList && item < items.Count ? item : -1);
                if (made == null) continue;
                refs.Add(made);
                byName[r.NameIndex] = made;
            }
        }
        var from = op.Clauses.Where(c => c.Kind == ClauseKind.From).ToList();
        var joins = op.Verb == QueryVerb.Select && from.Count == 1 && from[0].End > from[0].Start;
        for (var parent = op.Level.Parent; parent != null; parent = parent.Level.Parent) joins &= parent.Verb == QueryVerb.Select;
        return new CheckQuery
        {
            // MERGE: which of its two tables a bare name means depends on the branch.
            Scope = Scope(op), Refs = refs, Merges = op.MergesColumns || op.Verb == QueryVerb.Merge, Aliases = aliases, Outputs = outputs, Targets = Targets(op, set), Grouping = Grouping(op, items, byName),
            TakesJoins = joins, Writes = Writes(op),
        };
    }

    static bool Writes(QueryOperand op)
    {
        for (var o = op; o != null; o = o.Level.Parent) if (o.Verb is not (QueryVerb.Select or QueryVerb.None or QueryVerb.Values)) return true;
        return false;
    }

    /// <summary>What an INSERT reads of its target: RETURNING the row alone, ON CONFLICT … SET the row and the one it collides with (<c>excluded</c>).</summary>
    IEnumerable<CheckQuery> TargetRow(QueryOperand op)
    {
        if (Targets(op, null) is not [var target]) yield break;
        var none = new HashSet<string>();
        if (op.Clause(ClauseKind.Returning) is { } c)
            yield return new CheckQuery { Scope = new CheckScope { Sources = [target] }, Refs = [.. _structure.ReferencesOf(c).Select(r => Ref(op, c, r, none, -1)).OfType<CheckRef>()] };
        if (op.Clause(ClauseKind.Set) is not { } set || op.Clause(ClauseKind.From) != null || op.RowAlias != null) yield break;
        var excluded = new CheckSource { Label = "excluded", LabelText = "excluded", TableName = target.TableName, Table = target.Table, Columns = target.Columns };
        yield return new CheckQuery
        {
            Scope = new CheckScope { Sources = [target, excluded] }, Merges = true,
            Refs = [.. _structure.ReferencesOf(set).Where(r => r.Role == ColumnRole.Read).Select(r => Ref(op, set, r, none, -1, excluded: true)).OfType<CheckRef>()],
        };
    }

    List<CheckSource>? Targets(QueryOperand op, QueryClause? set)
    {
        if (op.Verb == QueryVerb.Insert)
        {
            var into = _scope.Items.Where(i => i.InsertTarget && i.NameIndex >= op.Start && i.NameIndex < op.End && ReferenceEquals(_structure.OperandAt(i.NameIndex), op)).ToList();
            return into.Count == 1 ? [Source(into[0])] : null;
        }
        if (op.Verb == QueryVerb.Merge) return op.Items.Count > 0 ? [Source(op.Items[0])] : null;
        if (op.Verb != QueryVerb.Update || set == null) return null;
        return [.. ItemsOf(op).Where(i => i.Chain.Count > 0 ? i.Chain[0] < set.Keyword : i.Inner.Start < set.Keyword).Select(Source)];
    }

    static readonly HashSet<string> RowNames = Words("EXCLUDED NEW OLD INSERTED DELETED PRIOR");

    CheckRef? Ref(QueryOperand op, QueryClause c, ColumnReference r, HashSet<string> aliases, int item, bool excluded = false)
    {
        if (Placeholder(r.Chain[0])) return null;
        if (r.Qualified && RowNames.Contains(T(r.Chain[0]).Text) && !(excluded && T(r.Chain[0]).Is("excluded"))) return null;
        var kind = KindOf(c.Kind);
        var name = _scope.NameOf(r.NameIndex);
        var output = false;
        if (r.Chain.Count == 1 && !r.Star)
        {
            var use = _structure.AliasesIn(c.Kind);
            var alone = (r.NameIndex == c.Start || IsP(r.NameIndex - 1, ",")) && (r.NameIndex + 1 >= c.End || IsP(r.NameIndex + 1, ",") || Is(r.NameIndex + 1, "ASC") || Is(r.NameIndex + 1, "DESC") || Is(r.NameIndex + 1, "NULLS"));
            output = aliases.Contains(name) && (use == SelectAliasUse.Anywhere || use == SelectAliasUse.WholeItem && (alone || c.Kind == ClauseKind.GroupBy)) /* ROLLUP (g1) */ || AliasAround(op, name) || _dialect == Dialect.ClickHouse && NamedInside(name);
        }
        var spans = new (int, int)[r.Chain.Count];
        var parts = new string[r.Chain.Count];
        for (var i = 0; i < parts.Length; i++) (parts[i], spans[i]) = (_scope.NameOf(r.Chain[i]), SpanOf(r.Chain[i]));
        return new CheckRef
        {
            Parts = parts, Spans = spans, Clause = kind, Star = r.Star, Target = r.Role == ColumnRole.Target, InAggregate = r.InAggregate, Shielded = Shielded(r.Chain[0], c), Item = item,
            Doubtful = r.System || r.MayBeRow || r.MayBeText || HiddenColumn(name) || OfStar(r.Chain[0], c) || UnicodeEscape(r.Chain[0]), NamesOutput = output,
            OnOffset = c.Kind == ClauseKind.On ? T(c.Keyword).Offset : -1, OnElement = c.Kind == ClauseKind.On ? ElementAt(op, c.Keyword) : 0,
        };
    }

    int ElementAt(QueryOperand op, int at)
    {
        foreach (var c in op.Clauses)
            if (c.Kind == ClauseKind.From && at >= c.Start && at < c.End) return Commas(c.Start, at);
        return 0;
    }

    /// <summary>Columns an engine adds to a table and its refresh leaves out.</summary>
    bool HiddenColumn(string name) => _dialect switch
    {
        Dialect.CockroachDb => name.StartsWith("crdb_", StringComparison.Ordinal) || name.StartsWith("rowid", StringComparison.Ordinal),
        Dialect.MySql => name.Equals("my_row_id", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>A query around this one names an output so, in a clause whose subqueries may use it.</summary>
    bool AliasAround(QueryOperand op, string name)
    {
        for (var (child, parent) = (op, op.Level.Parent); parent != null; (child, parent) = (parent, parent.Level.Parent))
        {
            if (parent.Clause(ClauseKind.SelectList) is not { } list || !Aliases(_structure.ItemsOf(list)).Contains(name)) continue;
            if (_structure.ClauseAt(child.Level.Start) is not { } c || _structure.AliasesIn(c.Kind) == SelectAliasUse.Anywhere) return true;
        }
        return false;
    }

    HashSet<string>? _namedInside;

    /// <summary>ClickHouse: <c>expr AS name</c> anywhere in the statement names the expression for all of it.</summary>
    bool NamedInside(string name)
    {
        if (_namedInside == null)
        {
            _namedInside = new HashSet<string>(_rules.Names);
            for (var i = 1; i < _code.Count; i++) if (Is(i - 1, "AS") && IsIdent(i)) _namedInside.Add(_scope.NameOf(i));
        }
        return _namedInside.Contains(name);
    }

    readonly Dictionary<IReadOnlyList<SelectItem>, HashSet<string>> _aliases = [];

    HashSet<string> Aliases(IReadOnlyList<SelectItem> items)
    {
        if (_aliases.TryGetValue(items, out var known)) return known;
        var names = new HashSet<string>(_rules.Names);
        foreach (var i in items) if (i.AliasIndex >= 0 && Label(i.AliasIndex) is { } alias) names.Add(alias);
        return _aliases[items] = names;
    }

    /// <summary>The aliases, and the names of the columns that have none.</summary>
    HashSet<string> Outputs(IReadOnlyList<SelectItem> items)
    {
        var names = new HashSet<string>(Aliases(items), _rules.Names);
        foreach (var i in items) if (i.AliasIndex < 0 && i.Kind == SelectItemKind.Column) names.Add(_scope.NameOf(i.Chain[^1]));
        return names;
    }

    // ------------------------------------------------------------------------------------------------ GROUP BY

    static readonly HashSet<string> NoCalls = Words("""
        IN AND OR NOT ON WHEN THEN ELSE BETWEEN LIKE ILIKE BY EXISTS ANY ALL SOME AS CASE WHERE HAVING SELECT DISTINCT IS FROM ROW FILTER GROUP RLIKE REGEXP
        """);

    /// <summary>Functions of one row that no schema redefines as an aggregate: what is inside them is judged as if it stood alone.</summary>
    static readonly HashSet<string> OfOneRow = Words("""
        UPPER LOWER TRIM LTRIM RTRIM BTRIM LENGTH LEN CHAR_LENGTH CHARACTER_LENGTH SUBSTR SUBSTRING REPLACE CONCAT CONCAT_WS LEFT RIGHT LPAD RPAD REVERSE COALESCE NULLIF IFNULL ISNULL NVL
        NVL2 ROUND ABS CEIL CEILING FLOOR SIGN SQRT POWER MOD TRUNC TRUNCATE CAST CONVERT TRY_CAST EXTRACT DATE_TRUNC DATE_PART DATE_FORMAT YEAR MONTH DAY QUARTER WEEK HOUR MINUTE SECOND
        DATE TO_CHAR TO_DATE TO_NUMBER STRFTIME GREATEST LEAST IF IIF DECODE
        """);

    int[]? _open;

    /// <summary>The bracket each token stands in, -1 for none.</summary>
    int[] Open()
    {
        if (_open != null) return _open;
        var open = new int[_code.Count];
        var stack = new Stack<int>();
        for (var k = 0; k < _code.Count; k++)
        {
            if (IsP(k, ")") || IsP(k, "]") || IsP(k, "}")) stack.TryPop(out _);
            open[k] = stack.Count > 0 ? stack.Peek() : -1;
            if (IsP(k, "(") || IsP(k, "[") || IsP(k, "{")) stack.Push(k);
        }
        return _open = open;
    }

    /// <summary>
    /// PostgreSQL's <c>U&amp;'d\0061t'</c> and <c>U&amp;"d\0061t"</c>, which the tokenizer gives as three tokens: neither the U nor the name is a column.
    /// (Not read as one there: the classifier knows the hidden text of a DO block by those three.)
    /// </summary>
    bool UnicodeEscape(int i)
    {
        bool At(int u) => u >= 0 && u + 2 < _code.Count && T(u).Is("U") && IsP(u + 1, "&") && T(u + 1).Offset == T(u).Offset + 1 && T(u + 2).Offset == T(u).Offset + 2 && T(u + 2).Kind is PgTokenKind.String or PgTokenKind.QuotedIdent;
        return _dialect == Dialect.Pg && (At(i) || At(i - 2));
    }

    /// <summary>In the list after a star, <c>o.* EXCLUDE (id) RENAME (total AS t)</c> (DuckDB), <c>* EXCEPT (id)</c> (ClickHouse): a column the star has, whoever else has one.</summary>
    bool OfStar(int i, QueryClause c) =>
        _dialect is Dialect.DuckDb or Dialect.ClickHouse && Open()[i] is var o && o > c.Start && IsP(o, "(") && (Is(o - 1, "EXCLUDE") || Is(o - 1, "EXCEPT") || Is(o - 1, "RENAME"));

    /// <summary>Inside a window's definition, or an argument of a call that is not known to work on one row.</summary>
    bool Shielded(int i, QueryClause c)
    {
        var open = Open();
        for (var o = open[i]; o >= c.Start; o = open[o])
        {
            if (!IsP(o, "(")) return true;
            // quantiles(0.5, 0.9)(x): what follows the parameters is an aggregate's argument, whichever it is (ClickHouse).
            if (IsP(o - 1, ")") && o - 1 >= c.Start) return true;
            if (!IsIdent(o - 1) || o - 1 < c.Start) continue;
            var t = T(o - 1);
            if (t.Is("GROUP") && Is(o - 2, "WITHIN")) return true; // RANK(5) WITHIN GROUP (ORDER BY total): an aggregate, whichever it is
            if (t.Kind != PgTokenKind.Word || IsP(o - 2, ".") || !(NoCalls.Contains(t.Text) || OfOneRow.Contains(t.Text))) return true;
        }
        return false;
    }

    CheckGrouping? Grouping(QueryOperand op, IReadOnlyList<SelectItem> items, Dictionary<int, CheckRef> byName)
    {
        if (op.Verb != QueryVerb.Select || op.Clause(ClauseKind.SelectList) is not { } list) return null;
        // Oracle drops a grouping of an inner query it can prove needless and then runs what it refuses elsewhere: SELECT a.n2, count(*)
        // FROM (… GROUP BY …) a WHERE EXISTS … (measured on 26ai). Only plain tables are certain there.
        if (_ungrouped.Any(r => op.Start >= r.Start && op.Start < r.End)) return null;
        if (_dialect == Dialect.Oracle && op.Items.Any(i => i.Kind != ScopeItemKind.Table || Source(i).TableName == null)) return null;
        var by = op.Clause(ClauseKind.GroupBy);
        if (by != null && (by.End <= by.Start || op.Clauses.Count(c => c.Kind == ClauseKind.GroupBy) > 1)) return null;
        var having = op.Clause(ClauseKind.Having);
        if (by == null && !items.Any(i => _structure.CallsOf(list, i).Aggregate) && !(having != null && _structure.CallsOf(having).Aggregate)) return null;
        if (_dialect == Dialect.MySql && SetsModeInHint()) return null;
        // MySQL: JOIN … USING (id) makes the two columns one, and what follows from that is not worked out here.
        if (_dialect == Dialect.MySql && op.MergesColumns) return null;
        var named = new HashSet<int>();
        var plain = true;
        if (by != null)
        {
            var start = by.Start;
            // … WITH ROLLUP, WITH TOTALS: after the last item, no part of it.
            var end = AtTop(by.Start, by.End, i => Is(i, "WITH")) is >= 0 and var with ? with : by.End;
            plain = end == by.End;
            for (var i = by.Start; i <= end; i++)
            {
                if (i < end && !IsP(i, ","))
                {
                    if ((IsP(i, "(") || IsP(i, "[") || IsP(i, "{")) && _structure.CloseOf(i) is var close && close < end)
                    {
                        plain &= i > start; // (a, b), (): a set
                        i = close;
                    }
                    else if (Is(i, "ALL") && i == by.Start) return null; // every column that is not aggregated
                    else if (Is(i, "ROLLUP") || Is(i, "CUBE") || Is(i, "GROUPING"))
                    {
                        plain = false;
                        // ROLLUP (y, 1): an output column by its name or place, in any of the sets.
                        for (var k = i + 1; k < end; k++)
                            if (T(k).Kind == PgTokenKind.Number) return null;
                            else if (IsIdent(k)) Output(_scope.NameOf(k));
                    }
                    continue;
                }
                if (i == start + 1 && T(start) is { Kind: PgTokenKind.Number } n)
                {
                    // GROUP BY 1: the first output column, which a star before it would move.
                    if (!int.TryParse(n.Text, out var at) || at < 1 || at > items.Count || items.Take(at).Any(x => x.Kind is SelectItemKind.Star or SelectItemKind.QualifiedStar or SelectItemKind.StarExpression)) return null;
                    named.Add(at - 1);
                }
                else if (i == start + 1 && IsIdent(start))
                    Output(_scope.NameOf(start));
                start = i + 1;
            }
        }
        void Output(string name)
        {
            for (var k = 0; k < items.Count; k++)
                if (items[k].AliasIndex >= 0 && Label(items[k].AliasIndex) is { } alias && _rules.Names.Equals(alias, name)) named.Add(k);
        }
        var insert = -1;
        var lead = " ";
        if (by != null) insert = plain ? EndOf(by.End - 1) : -1;
        else
        {
            var last = -1;
            foreach (var c in op.Clauses)
                if (c.Kind is ClauseKind.From or ClauseKind.On or ClauseKind.Using or ClauseKind.ArrayJoin or ClauseKind.Where or ClauseKind.Hierarchy && c.End > c.Start) last = Math.Max(last, c.End - 1);
            if (last >= 0)
            {
                // … USING (a): the bracket belongs to the clause.
                if (IsP(last + 1, ")") && op.End > last + 1 && op.Clauses.Any(c => c.Kind == ClauseKind.Using && c.End - 1 == last)) last++;
                insert = EndOf(last);
                if (op.Clause(ClauseKind.From) is { } from) lead = Lead(from.Keyword);
            }
        }
        return new CheckGrouping { Written = by != null, Items = named, Expressions = [.. items.Select(i => Whole(list, i))], InsertAt = insert, Lead = lead, Follows = _dialect == Dialect.MySql ? Conditions(op, byName) : [] };
    }

    /// <summary>The expression of a select item that can stand in GROUP BY; null for one that holds an aggregate, a window, a query or a parameter.</summary>
    string? Whole(QueryClause list, SelectItem item)
    {
        if (item.Kind != SelectItemKind.Expression || item.ExpressionEnd <= item.ExpressionStart || _structure.CallsOf(list, item) is not (false, false)) return null;
        for (var i = item.ExpressionStart; i < item.ExpressionEnd; i++)
            if (Is(i, "SELECT") || Placeholder(i) || T(i).Kind is not (PgTokenKind.Word or PgTokenKind.QuotedIdent or PgTokenKind.Number or PgTokenKind.String or PgTokenKind.Punct or PgTokenKind.Operator)) return null;
        return _text[T(item.ExpressionStart).Offset..EndOf(item.ExpressionEnd - 1)];
    }

    bool? _setsMode;

    /// <summary><c>SELECT /*+ SET_VAR(sql_mode = '') */ …</c>: the statement has a GROUP BY rule of its own. The hint stands behind its first word.</summary>
    bool SetsModeInHint()
    {
        if (_setsMode is { } known) return known;
        var found = false;
        for (var i = 0; i + 1 < _code.Count && !found; i++)
            if (Is(i, "SELECT") || Is(i, "INSERT") || Is(i, "UPDATE") || Is(i, "DELETE") || Is(i, "REPLACE"))
            {
                var hint = _text.AsSpan(EndOf(i)..T(i + 1).Offset);
                found = hint.Contains("SET_VAR", StringComparison.OrdinalIgnoreCase) && hint.Contains("sql_mode", StringComparison.OrdinalIgnoreCase);
            }
        _setsMode = found;
        return found;
    }

    /// <summary>What goes before a new clause: the line break and indentation of the clause at <paramref name="keyword"/> when it starts its line, else a space.</summary>
    string Lead(int keyword) => Layout.Lead(_text, T(keyword).Offset);

    /// <summary>
    /// What the conditions of WHERE and ON that hold for every row say of the columns: after <c>a = b</c> each has one value where
    /// the other has, after <c>a = 1</c>, <c>a IN (1)</c> and <c>a IS NULL</c> the column has one. Read through any brackets, which
    /// every ORM writes; more than one column on a side follows from all of the other's, so that nothing is asked for wrongly.
    /// </summary>
    List<(CheckRef, IReadOnlyList<CheckRef>)> Conditions(QueryOperand op, Dictionary<int, CheckRef> byName)
    {
        var follows = new List<(CheckRef, IReadOnlyList<CheckRef>)>();
        var rest = new Stack<(int From, int To)>();
        foreach (var c in op.Clauses) if (c.Kind is ClauseKind.Where or ClauseKind.On && c.End > c.Start) rest.Push((c.Start, c.End));
        while (rest.TryPop(out var part))
        {
            var (from, to) = part;
            while (IsP(from, "(") && _structure.CloseOf(from) == to - 1) (from, to) = (from + 1, to - 1);
            if (from >= to || AtTop(from, to, i => Is(i, "OR") || Is(i, "XOR") || IsP(i, "||")) >= 0) continue;
            if (AtTop(from, to, i => Is(i, "AND") || IsP(i, "&&")) is >= 0 and var and)
            {
                rest.Push((from, and));
                rest.Push((and + 1, to));
                continue;
            }
            if (Is(from, "NOT")) continue;
            var at = AtTop(from, to, i => IsP(i, "=") || IsP(i, "<=>") || Is(i, "IN") || Is(i, "IS"));
            if (at <= from || Is(at - 1, "NOT") || Is(at, "IS") && !Is(at + 1, "NULL") || Is(at, "IN") && (Is(at + 2, "SELECT") || Is(at + 2, "WITH") || AtTop(at + 2, to, i => IsP(i, ",")) >= 0)) continue;
            List<CheckRef> Refs(int start, int end) => [.. byName.Where(b => b.Key >= start && b.Key < end).Select(b => b.Value)];
            var (left, right) = (Refs(from, at), Refs(at + 1, to));
            follows.AddRange(left.Select(r => (r, (IReadOnlyList<CheckRef>)right)));
            follows.AddRange(right.Select(r => (r, (IReadOnlyList<CheckRef>)left)));
        }
        return follows;
    }
}
