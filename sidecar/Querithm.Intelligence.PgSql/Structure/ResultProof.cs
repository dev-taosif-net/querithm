using System.Runtime.CompilerServices;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>What the driver says of one result column: the table it names, its schema (or database), and the FROM alias where the protocol gives one.</summary>
public readonly record struct DriverColumn(string? Schema, string? Table, string? Alias);

/// <summary>
/// The proof that a result row shows one row of the table the grid would edit. The drivers of PostgreSQL, CockroachDB, MySQL,
/// MariaDB, TiDB and SQLite name the table behind a result column, not which of its rows: a self-join, a view or a subquery
/// gives another row's value under the same table, and the grid then writes it into the row its key names. So nothing is
/// taken from the driver that the statement's own text does not confirm: the text must be one SELECT (or TABLE t, or an
/// INSERT / UPDATE with RETURNING) that <see cref="StatementStructure"/> read to the end, and each column's table must be a
/// FROM item, followed from the select list through derived tables and CTEs to its name. Everything else is refused, or,
/// where only that column is in doubt, locked. Losing an edit is acceptable, a wrong row is not.
/// <para>
/// How: <see cref="Outputs"/> gives each select item's <see cref="Output"/>: the table uses (<see cref="Leaf"/>) whose column
/// it may be. A table use is a path of FROM items, so a CTE read twice is two uses of its table. One table with two uses
/// among the outputs is refused: a key cannot say which row is meant. What gives no output only chooses which rows are
/// shown. <see cref="Keep"/> then holds the driver's answer against that, column by column: a column the text computes is
/// locked whatever the driver says of it, and a table the text does not name refuses the whole result (a view the metadata
/// does not hold yet).
/// </para>
/// </summary>
public sealed class ResultProof
{
    /// <summary>Where the origins of a result's columns come from, so what must be ruled out.</summary>
    public enum Tracing
    {
        /// <summary>
        /// Querithm predicts them from the text (Oracle, DuckDB: <see cref="ResultTracer"/>, which proves its own shapes): only two
        /// uses of one table and set operators are told here, for the reason.
        /// </summary>
        Predicted,
        /// <summary>The driver names each column's table, also through a derived table or a CTE (PostgreSQL, CockroachDB, SQLite).</summary>
        ByTable,
        /// <summary>
        /// The driver names the table and the FROM alias (MySQL, MariaDB, TiDB), but not reliably through a derived table or a CTE.
        /// Measured: MySQL 8.4 gives a subquery's alias for the column's own name (<c>(SELECT mgr AS name FROM emp) d</c> →
        /// emp.name), MariaDB 11.8 the subquery's alias for the table (<c>(SELECT … FROM emp) dept</c> → dept.id).
        /// </summary>
        ByAlias,
    }

    static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    static HashSet<string> Words(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>Why no result of the statement can be edited (without the "Read-only: " prefix), or null.</summary>
    public string? Refusal { get; private set; }

    public const string NotRead = "Querithm could not read the whole statement, so it cannot tell which row of the table each result row is";
    public const string NotASelect = "only the rows of a SELECT, or of an INSERT or UPDATE with RETURNING, can be traced to a table";
    public const string Deleted = "the statement deleted these rows";
    public const string AnotherTime = "the query may read rows as they were at another time, not as they are now";
    const string Through = "its columns come through a subquery or CTE in FROM, and the server does not say which table's";
    const string Calculated = "its columns are computed in the query";
    const string Beside = "the query reads a LATERAL subquery, whose columns may be those of a table beside it";

    /// <summary>One use of a table: the FROM items that lead to it, and how the statement names it.</summary>
    /// <param name="Written">The name without its quotes, in the statement's case.</param>
    sealed record Leaf(string Path, string? Schema, string Name, string Written, string Label);

    /// <summary>
    /// A select item: the table uses whose column it may be. <see cref="Doubt"/>: what it is cannot be told, and why. Neither:
    /// computed, or a function's. <see cref="Many"/>: a star, any number of columns.
    /// </summary>
    sealed record Output(string? Name, bool Many, IReadOnlyList<Leaf> Leaves, string? Doubt)
    {
        public static Output Computed(string? name, bool many = false) => new(name, many, [], null);
        public static Output Unknown(string? name, bool many, string why) => new(name, many, [], why);
    }

    // The columns before the first star, after the last one, and what stands between them.
    readonly List<Output> _left = [], _right = [], _middle = [];
    readonly Tracing _tracing;
    readonly PgCompletionRules _rules;
    readonly Dialect _dialect;
    readonly SchemaSnapshot? _snapshot;
    readonly IReadOnlySet<string>? _hiding;
    StatementScope _scope = null!;
    StatementStructure _structure = null!;
    readonly Dictionary<int, QueryLevel> _levelAt = [];
    readonly HashSet<string> _cteNames = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _twiceDefined = new(StringComparer.OrdinalIgnoreCase);

    ResultProof(PgCompletionRules rules, Tracing tracing, SchemaSnapshot? snapshot, IReadOnlySet<string>? hiding = null) =>
        (_rules, _dialect, _tracing, _snapshot, _hiding) = (rules, rules.Dialect, tracing, snapshot, hiding);

    /// <summary>A statement known to be out of reach without reading it.</summary>
    public static ResultProof Refused(string why) => new(PgCompletionRules.Postgres, Tracing.ByTable, null) { Refusal = why };

    /// <param name="code">The statement's tokens, whitespace and comments left out.</param>
    /// <param name="snapshot">
    /// For an engine whose driver may name the tables under a view instead of the view (its views then give no column), and
    /// where GROUP BY may show a column of any row of the group (the table's key must be in it); null elsewhere.
    /// </param>
    /// <param name="hiding">Names of the session's own temporary views, which a name without a schema means before any table (SQLite).</param>
    public static ResultProof Read(IReadOnlyList<PgToken> code, PgCompletionRules rules, Tracing tracing, SchemaSnapshot? snapshot = null, IReadOnlySet<string>? hiding = null)
    {
        var proof = new ResultProof(rules, tracing, snapshot, hiding);
        var end = code.Count;
        while (end > 0 && P(code[end - 1], ";")) end--;
        // (SELECT …): the query inside, when the first bracket closes at the end.
        var start = 0;
        while (end - start > 2 && P(code[start], "(") && P(code[end - 1], ")") && ClosesAt(code, start, end) == end - 1) (start, end) = (start + 1, end - 1);
        if (end - start < code.Count) code = [.. code.Skip(start).Take(end - start)];
        proof.Refusal = proof.Prove(code);
        return proof;
    }

    static int ClosesAt(IReadOnlyList<PgToken> code, int open, int end)
    {
        var depth = 0;
        for (var i = open; i < end; i++)
        {
            if (P(code[i], "(")) depth++;
            else if (P(code[i], ")") && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>What each output column is, for the tests: the table it may be a column of, "-" when it is locked, "*" after a star's.</summary>
    internal string Describe() =>
        Refusal ?? string.Join(", ", _left.Concat(_middle).Concat(_right).Select(o => o.Leaves.Count == 0 ? "-" : string.Join("|", o.Leaves.Select(l => l.Name).Distinct(Same)) + (o.Many ? "*" : "")));

    static bool P(PgToken t, string punct) => t.Kind is PgTokenKind.Punct or PgTokenKind.Operator && t.Text == punct;

    string? Prove(IReadOnlyList<PgToken> code)
    {
        if (code.Count == 0) return NotASelect;
        var predicted = _tracing == Tracing.Predicted;
        var first = code[0];
        if (first.Is("DELETE")) return Deleted;
        if (!predicted)
        {
            // FETCH, EXECUTE, CALL, EXPLAIN, SHOW …: the rows are another statement's, whose text is not here.
            if (!(first.Is("SELECT") || first.Is("WITH") || first.Is("TABLE") || first.Is("INSERT") || first.Is("REPLACE") || first.Is("UPSERT") || first.Is("UPDATE"))) return NotASelect;
            if (Odd(code)) return NotRead;
            if (AsOf(code)) return AnotherTime;
            if (first.Is("TABLE")) return Table(code);
        }
        _scope = StatementScope.Read(code, _rules);
        _structure = _scope.Structure;
        foreach (var level in _structure.Levels) _levelAt.TryAdd(level.Start, level);
        foreach (var cte in _scope.CteDefinitions) if (!_cteNames.Add(_scope.NameOf(cte))) _twiceDefined.Add(_scope.NameOf(cte));
        var top = _structure.Levels[0];
        if (top.Operands is not [var op, ..]) return NotRead;
        if (top.Operands.Count > 1) return op.InSetOperation ? Combined(top) : "the text holds several statements, and which of them returned these rows is not known";
        if (!predicted)
        {
            foreach (var level in _structure.Levels)
                foreach (var one in level.Operands)
                {
                    if (one.Unread >= 0) return NotRead;
                    if (!Current(one)) return AnotherTime;
                    if (!ReferenceEquals(level, top) && one.Verb is QueryVerb.Insert or QueryVerb.Update or QueryVerb.Delete or QueryVerb.Merge)
                        return "the statement also changes rows, so the ones shown may be as they were before it";
                }
            if (op.Verb == QueryVerb.Delete) return Deleted;
            if (op.Verb is not (QueryVerb.Select or QueryVerb.Insert or QueryVerb.Update)) return NotASelect;
        }
        else if (op.Verb != QueryVerb.Select) return null; // the tracer says what it reads
        if (Outputs(op, "", beside: false, 0) is not { } outputs) return predicted ? null : NotRead;

        // One table, two uses among the columns shown: the key names the row of one of them. And a CTE with the table's name:
        // which of the two a name means is the engine's rule.
        var uses = new Dictionary<string, Leaf>(Same);
        foreach (var output in outputs)
            foreach (var leaf in output.Leaves)
                if (_cteNames.Contains(leaf.Name) || !uses.TryAdd(leaf.Name, leaf) && uses[leaf.Name].Path != leaf.Path) return $"the same table ({uses.GetValueOrDefault(leaf.Name, leaf).Written}) appears more than once in the query";
        if (predicted) return null;

        if (outputs.Find(o => o is { Many: true, Doubt: not null }) is { } star) return star.Doubt == Calculated ? "* covers a column that a subquery computes: name the columns instead of * to edit the others" : star.Doubt;
        var at = outputs.FindIndex(o => o.Many);
        if (at < 0) _left.AddRange(outputs);
        else
        {
            var last = outputs.FindLastIndex(o => o.Many);
            _left.AddRange(outputs[..at]);
            _right.AddRange(outputs[(last + 1)..]);
            _middle.AddRange(outputs[at..(last + 1)]);
            // Between two stars a column's place is not known, so it cannot be locked on its own.
            if (_middle.Exists(o => !o.Many && o.Leaves.Count == 0)) return "a computed column stands between two *: write it after them, or name the columns";
        }
        return uses.Count == 0 ? outputs.Find(o => o.Doubt != null)?.Doubt : null;
    }

    string Combined(QueryLevel level)
    {
        // The word between the first two queries.
        for (var i = level.Operands[0].End; i < level.Operands[1].Start; i++)
            if (_scope.TokenAt(i) is { Kind: PgTokenKind.Word } t && _rules.SetOperators.Contains(t.Text)) return $"the query combines several queries ({t.Text.ToUpperInvariant()})";
        return "the query combines several queries";
    }

    /// <summary>Spellings the readers below do not take as the server does: a name after a dot and a space, PostgreSQL's <c>U&amp;"…"</c>.</summary>
    static bool Odd(IReadOnlyList<PgToken> code)
    {
        for (var i = 0; i + 1 < code.Count; i++)
        {
            var next = code[i + 1];
            var touches = next.Offset == code[i].Offset + code[i].Length;
            if (P(code[i], ".") && !touches || code[i].Is("U") && touches && next.Kind == PgTokenKind.Operator && next.Text[0] == '&') return true;
        }
        return false;
    }

    /// <summary><c>AS OF SYSTEM TIME …</c> (CockroachDB), <c>AS OF TIMESTAMP …</c> (TiDB), <c>FOR SYSTEM_TIME …</c> (MariaDB): the statement reader may take OF for an alias.</summary>
    static bool AsOf(IReadOnlyList<PgToken> code)
    {
        for (var i = 1; i < code.Count; i++)
            if (code[i].Is("OF") && code[i - 1].Is("AS") || code[i].Is("SYSTEM_TIME") && code[i - 1].Is("FOR")) return true;
        return false;
    }

    /// <summary>Nothing the operand says about a table makes it give other rows than the table's current ones. What is not known to be harmless is not taken for it.</summary>
    bool Current(QueryOperand op)
    {
        foreach (var at in op.Modifiers)
        {
            var t = _scope.TokenAt(at);
            var harmless = _dialect switch
            {
                Dialect.Pg => t.Is("ONLY") || t.Is("TABLESAMPLE"),
                Dialect.CockroachDb => t.Is("ONLY") || t.Is("TABLESAMPLE") || t.IsP("@"), // t@index
                // Not PARTITION ( … ): MariaDB shows a versioned table's old rows when its history partition is named.
                Dialect.MySql => t.Is("USE") || t.Is("FORCE") || t.Is("IGNORE"),
                Dialect.Sqlite => t.Is("INDEXED") || t.Is("NOT"),
                _ => false,
            };
            if (!harmless) return false;
        }
        return true;
    }

    /// <summary><c>TABLE [ONLY] s.t [ORDER BY … | LIMIT …]</c>: every column of the table.</summary>
    string? Table(IReadOnlyList<PgToken> code)
    {
        var i = code.Count > 1 && code[1].Is("ONLY") ? 2 : 1;
        var names = new List<string>();
        while (i < code.Count && code[i].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent)
        {
            names.Add(code[i].Kind == PgTokenKind.QuotedIdent ? _rules.Unquote(code[i].Text) : code[i].Text);
            if (++i >= code.Count || !P(code[i], ".")) break;
            i++;
        }
        if (names.Count == 0 || i < code.Count && !(code[i].Is("ORDER") || code[i].Is("LIMIT") || code[i].Is("OFFSET") || code[i].Is("FETCH"))) return NotRead;
        var schema = names.Count > 1 ? names[^2] : null;
        if (View(schema, names[^1]) is { } view) return view;
        // TABLE t UNION TABLE u ORDER BY … was caught above: only the words of a sort and a limit may follow the name.
        for (; i < code.Count; i++) if (code[i].Kind == PgTokenKind.Word && _rules.SetOperators.Contains(code[i].Text)) return NotRead;
        _middle.Add(new Output(null, true, [new Leaf("", schema, names[^1], names[^1], names[^1])], null));
        return null;
    }

    // ------------------------------------------------------------------------------------------------ outputs

    /// <summary>Queries read inside each other deeper than this are not followed, nor more than this many FROM items in all.</summary>
    const int MaxDepth = 16, MaxSteps = 20_000;
    int _steps;

    /// <summary>The clauses of a SELECT that leave a result row one row of each FROM item (or of none).</summary>
    bool Plain(QueryOperand op)
    {
        var (from, lists) = (0, 0);
        foreach (var c in op.Clauses)
            switch (c.Kind)
            {
                case ClauseKind.SelectList: lists++; break;
                case ClauseKind.From: from++; break;
                case ClauseKind.DistinctOn or ClauseKind.On or ClauseKind.Using or ClauseKind.Where or ClauseKind.GroupBy or ClauseKind.Having or ClauseKind.Window or ClauseKind.OrderBy or ClauseKind.Limit: break;
                case ClauseKind.Other when _scope.TokenAt(c.Keyword) is var t && (t.Is("FOR") || t.Is("LOCK")): break; // FOR UPDATE, LOCK IN SHARE MODE
                default: return false;
            }
        return from <= 1 && lists == 1;
    }

    /// <summary>What each item of an operand's select (or RETURNING) list may be; null when the operand is no such query or an item is not understood.</summary>
    /// <param name="path">The FROM items that lead to this query.</param>
    /// <param name="beside">Its names may be columns of a table beside it (LATERAL).</param>
    List<Output>? Outputs(QueryOperand op, string path, bool beside, int depth)
    {
        var dml = op.Verb is QueryVerb.Insert or QueryVerb.Update;
        // DuckDB: FROM t alone is SELECT * FROM t.
        if (_dialect == Dialect.DuckDb && op.Clause(ClauseKind.SelectList) == null && op.Clause(ClauseKind.From) != null && Sources(op) is { } all) return [Join(null, true, all.Select(i => Of(i, path, null, depth)!), null)];
        if (op.Clause(dml ? ClauseKind.Returning : ClauseKind.SelectList) is not { } list || list.Start >= list.End || !dml && !Plain(op)) return null;
        if (dml && _scope.TokenAt(list.Start).Is("WITH")) return null; // PostgreSQL 18: RETURNING WITH (OLD AS o)
        if (Sources(op) is not { } items) return null;
        var doubt = dml ? null : Grouped(op, list, items);
        // SQLite gives e.mgr, and so e.*, the other side's value after a RIGHT JOIN … USING (mgr).
        if (_dialect == Dialect.Sqlite && op.MergesColumns && Keeps(op)) doubt = "a RIGHT or FULL JOIN with USING may show the other table's value in a column of this one";
        var result = new List<Output>();
        // Each name a qualifier may be, and the one item that has it (null: several do).
        var exposed = new Dictionary<string, ScopeItem?>(Same);
        foreach (var i in items)
            if ((i.Alias ?? i.Name) is { } own && !exposed.TryAdd(own, i)) exposed[own] = null;
        ScopeItem? Named(IReadOnlyList<int> chain, int parts) => parts == 1 ? exposed.GetValueOrDefault(_scope.NameOf(chain[0])) : Qualified(items, chain, parts);
        foreach (var item in _structure.ItemsOf(list))
        {
            var name = item.AliasIndex >= 0 ? Label(item.AliasIndex) : item.Kind == SelectItemKind.Column ? _scope.NameOf(item.Chain[^1]) : null;
            switch (item.Kind)
            {
                case SelectItemKind.Star:
                    result.Add(Join(null, true, items.Select(i => Of(i, path, null, depth)!), doubt));
                    break;
                case SelectItemKind.QualifiedStar:
                    result.Add(Named(item.Chain, item.Chain.Count) is { } starred ? Join(null, true, [Of(starred, path, null, depth)!], doubt) : Output.Unknown(null, true, NotRead));
                    break;
                case SelectItemKind.Column when item.Chain.Count > 1:
                    result.Add(Named(item.Chain, item.Chain.Count - 1) is { } one && Of(one, path, _scope.NameOf(item.Chain[^1]), depth) is { } of ? Join(name, false, [of], doubt) : Output.Unknown(name, false, beside ? Beside : NotRead));
                    break;
                case SelectItemKind.Column:
                    // A bare name may be any item's that has it, and in a LATERAL query one beside it.
                    result.Add(beside ? Output.Unknown(name, false, Beside) : Join(name, false, items.Select(i => Of(i, path, _scope.NameOf(item.Chain[0]), depth)).OfType<Output>(), doubt));
                    break;
                case SelectItemKind.Expression when !Spreads(item):
                    result.Add(Computed(item) ? Output.Computed(name) : Output.Unknown(name, false, Calculated));
                    break;
                default: return null;
            }
        }
        return result;
    }

    static Output Join(string? name, bool many, IEnumerable<Output> parts, string? doubt)
    {
        var leaves = new List<Leaf>();
        foreach (var p in parts)
        {
            doubt ??= p.Doubt;
            leaves.AddRange(p.Leaves);
        }
        return doubt != null ? Output.Unknown(name, many, doubt) : new Output(name, many, leaves, null);
    }

    /// <summary>The items an output column may come from: FROM's; for an INSERT, and SQLite's UPDATE, the target alone.</summary>
    List<ScopeItem>? Sources(QueryOperand op)
    {
        if (op.Verb == QueryVerb.Insert)
        {
            var targets = _scope.Items.Where(i => i.InsertTarget && i.NameIndex >= op.Start && i.NameIndex < op.End && ReferenceEquals(_structure.OperandAt(i.NameIndex), op)).ToList();
            return targets.Count == 1 ? targets : null;
        }
        if (op.Verb != QueryVerb.Update) return [.. op.Items];
        if (op.Items.Count == 0 || op.Clause(ClauseKind.From) is not { } from || !_scope.TokenAt(from.Keyword).Is("UPDATE")) return null;
        return _dialect == Dialect.Sqlite ? [op.Items[0]] : [.. op.Items];
    }

    /// <summary>The one item the first <paramref name="parts"/> names of <paramref name="chain"/> qualify, whatever their case; null when none or several do.</summary>
    ScopeItem? Qualified(List<ScopeItem> items, IReadOnlyList<int> chain, int parts)
    {
        ScopeItem? found = null;
        foreach (var item in items)
        {
            if (!(parts == 1 ? Same.Equals(item.Alias ?? item.Name, _scope.NameOf(chain[0])) : ResultTracer.Exposes(_scope, item, chain, parts))) continue;
            if (found != null) return null;
            found = item;
        }
        return found;
    }

    /// <summary>What the column <paramref name="column"/> of a FROM item may be; null when the item certainly has none of that name. Without a name: all its columns, for a star.</summary>
    Output? Of(ScopeItem item, string path, string? column, int depth)
    {
        var many = column == null;
        if (++_steps > MaxSteps) return Output.Unknown(column, many, Through);
        path = $"{path}/{(item.Chain.Count > 0 ? item.Chain[0] : item.Inner.Start)}";
        if (item.Kind == ScopeItemKind.Table)
            return View(item.Schema, item.Name!) is { } view ? Output.Unknown(column, many, view) : new Output(column, many, [new Leaf(path, item.Schema, item.Name!, _scope.TokenAt(item.NameIndex) is { Kind: PgTokenKind.Word } word ? word.Text : item.Name!, item.Alias ?? item.Name!)], null);
        if (item.Kind == ScopeItemKind.Function)
            // CockroachDB plans a SQL function as its query, MySQL reads one as a derived table.
            return _dialect == Dialect.CockroachDb || _tracing == Tracing.ByAlias ? Output.Unknown(column, many, "the query reads a function, whose rows may be another table's") : Output.Computed(column, many);
        if (_tracing == Tracing.Predicted) return Output.Computed(column, many); // no origin is predicted through it
        var unknown = Output.Unknown(column, many, Through);
        // A CTE written after the place that reads it, or under a name written twice: which engines see which is theirs.
        if (depth >= MaxDepth || item.Inner.Start < 0 || item.Kind == ScopeItemKind.CteReference && (item.Inner.Start > item.NameIndex || _twiceDefined.Contains(item.Name!))) return unknown;
        if (!_levelAt.TryGetValue(item.Inner.Start, out var level)) return unknown;
        if (level.Operands is not [{ Verb: QueryVerb.Select } op]) return level.Operands.Count > 1 && level.Operands[0].InSetOperation ? Output.Unknown(column, many, Combined(level)) : unknown;
        // WITH w AS ( … ) SEARCH … SET o / CYCLE … SET c adds columns.
        if (item.Inner.End + 1 < _scope.Last && _scope.TokenAt(item.Inner.End + 1) is var after && (after.Is("SEARCH") || after.Is("CYCLE"))) return unknown;
        var beside = item.Inner.Start >= _scope.First + 2 && _scope.TokenAt(item.Inner.Start - 2).Is("LATERAL");
        if (Outputs(op, path, beside, depth + 1) is not { } outputs) return unknown;
        if (many) return _tracing == Tracing.ByAlias ? unknown : Join(null, true, outputs, null);
        if ((item.ColumnNames ?? (item.Kind == ScopeItemKind.CteReference ? CteColumns(item.CteIndex) : null)) is { } names)
        {
            // x (a, b): the names by position.
            if (outputs.Exists(o => o.Many) || names.Count > outputs.Count) return unknown;
            outputs = [.. outputs.Select((o, i) => i < names.Count ? o with { Name = names[i] } : o)];
        }
        // A column without a name of its own has the engine's (count, case, ?column?): it may be this one.
        var may = outputs.Where(o => o.Many || o.Name == null || Same.Equals(o.Name, column)).ToList();
        if (may.Count == 0) return null;
        return _tracing == Tracing.ByAlias || may.Exists(o => !o.Many && o.Name == null) ? unknown : Join(column, false, may, null);
    }

    /// <summary>The names of a CTE's column list, or null without one.</summary>
    List<string>? CteColumns(int name)
    {
        if (name < 0 || name + 1 >= _scope.Last || !_scope.TokenAt(name + 1).IsP("(")) return null;
        var names = new List<string>();
        for (var i = name + 2; i < _structure.CloseOf(name + 1); i++) if (_scope.TokenAt(i).IsIdent) names.Add(_scope.NameOf(i));
        return names;
    }

    string? Label(int i) => _scope.TokenAt(i) is { IsIdent: true } ? _scope.NameOf(i) : _scope.TokenAt(i) is { Kind: PgTokenKind.String, Length: > 2 } s ? s.Text[1..^1] : null;

    /// <summary>A RIGHT or FULL join keeps rows its left side has none for.</summary>
    bool Keeps(QueryOperand op)
    {
        if (op.Clause(ClauseKind.From) is { } from)
            for (var i = from.Start; i < from.End; i++) if (_scope.TokenAt(i).Is("RIGHT") || _scope.TokenAt(i).Is("FULL")) return true;
        return false;
    }

    static readonly HashSet<string> Literals = Words("NULL TRUE FALSE CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP");

    /// <summary>Calls whose value no engine here takes for the column inside them. (PostgreSQL's <c>text(name)</c> and <c>(name)</c> are name itself.)</summary>
    static readonly HashSet<string> Calls = Words("COUNT SUM AVG MIN MAX UPPER LOWER LENGTH CHAR_LENGTH ROW_NUMBER RANK DENSE_RANK NOW");

    /// <summary>An expression the driver certainly names no table for, wherever it is read again: a literal, or one call of <see cref="Calls"/>.</summary>
    bool Computed(SelectItem item)
    {
        var t = _scope.TokenAt(item.ExpressionStart);
        if (item.ExpressionEnd == item.ExpressionStart + 1) return t.Kind is PgTokenKind.Number or PgTokenKind.String or PgTokenKind.Param || t.Kind == PgTokenKind.Word && Literals.Contains(t.Text);
        if (t.Kind != PgTokenKind.Word || !Calls.Contains(t.Text) || !_scope.TokenAt(item.ExpressionStart + 1).IsP("(")) return false;
        var close = _structure.CloseOf(item.ExpressionStart + 1) + 1;
        return close == item.ExpressionEnd || close < item.ExpressionEnd && _scope.TokenAt(close).Is("OVER");
    }

    /// <summary>
    /// The item may give several columns: <c>(e).*</c>, <c>(f(x)).*</c>, SQLite's <c>'m'.*</c> (<c>count(t.*)</c> is one). One
    /// pass over its tokens, whatever they nest: what an expression holds does not matter, its column is never edited.
    /// </summary>
    bool Spreads(SelectItem item)
    {
        for (var i = item.ExpressionStart; i < item.ExpressionEnd; i++)
        {
            var t = _scope.TokenAt(i);
            if (t.IsP("(")) i = Math.Min(_structure.CloseOf(i), item.ExpressionEnd - 1);
            else if (t.IsP(".*") || t.IsP(".") && i + 1 < item.ExpressionEnd && _scope.TokenAt(i + 1).IsP("*")) return true;
        }
        return false;
    }

    // ------------------------------------------------------------------------------------------------ groups and views

    static readonly HashSet<string> GroupWords = Words("ROLLUP CUBE GROUPING SETS WITH ALL");

    /// <summary>
    /// Why a grouped query's columns may not be one row's: ROLLUP and its kin show NULL for a value, and MySQL (without
    /// ONLY_FULL_GROUP_BY) and SQLite show a column of any row of the group — unless the group is one row, when GROUP BY holds
    /// the table's primary key. PostgreSQL and CockroachDB refuse such a query themselves.
    /// </summary>
    string? Grouped(QueryOperand op, QueryClause list, List<ScopeItem> items)
    {
        var strict = _dialect is not (Dialect.MySql or Dialect.Sqlite);
        if (op.Clause(ClauseKind.GroupBy) is not { } by)
        {
            bool Aggregates(ClauseKind kind) => op.Clause(kind) is { } c && _structure.CallsOf(c).Aggregate;
            return !strict && (Aggregates(ClauseKind.SelectList) || Aggregates(ClauseKind.Having) || Aggregates(ClauseKind.OrderBy))
                ? "an aggregate makes one row of many, and its other columns may be any of theirs" : null;
        }
        for (var i = by.Start; i < by.End; i++)
            if (_scope.TokenAt(i) is { Kind: PgTokenKind.Word } t && GroupWords.Contains(t.Text) && !(i > by.Start && _scope.TokenAt(i - 1).IsP(".")))
                return "ROLLUP, CUBE and GROUPING SETS show NULL where the row has a value";
        if (strict) return null;
        const string any = "GROUP BY does not name the table's primary key, so a row may show the values of several";
        var grouped = _structure.ReferencesOf(by).Where(r => Alone(by, r)).ToList();
        foreach (var item in items)
        {
            if (item.Kind != ScopeItemKind.Table) return any;
            // A table the metadata does not hold gives no origin, so nothing of it is edited before newer metadata is read.
            if (_snapshot == null) return null;
            var tables = _snapshot.Objects.Where(o => o.Kind == ObjectKind.Table && Same.Equals(o.Name, item.Name) && (item.Schema == null || Same.Equals(o.Schema, item.Schema))).Take(2).ToList();
            if (tables.Count == 0) continue;
            if (tables is not [{ Columns: { } columns }] || !columns.Any(c => c.Pk)) return any;
            foreach (var column in columns)
                if (column.Pk && !grouped.Exists(r => Same.Equals(_scope.NameOf(r.NameIndex), column.Name) && (r.Chain.Count == 1 ? items.Count == 1 : ReferenceEquals(Qualified(items, r.Chain, r.Chain.Count - 1), item)))) return any;
        }
        return null;
    }

    /// <summary>The reference is a whole item of the clause.</summary>
    bool Alone(QueryClause c, ColumnReference r) =>
        (r.Chain[0] == c.Start || _scope.TokenAt(r.Chain[0] - 1).IsP(",")) && (r.NameIndex + 1 >= c.End || _scope.TokenAt(r.NameIndex + 1).IsP(","));

    /// <summary>A snapshot's views and the names of its tables. Built once per snapshot: a schema of thousands of objects was walked for every result (review 2026-12-16).</summary>
    sealed record Relations(ILookup<string, SnapObject> Views, HashSet<string> Tables)
    {
        static readonly ConditionalWeakTable<SchemaSnapshot, Relations> Cache = new();
        public static Relations Of(SchemaSnapshot snapshot) => Cache.GetValue(snapshot, static s =>
            new(s.Objects.Where(o => o.Kind == ObjectKind.View).ToLookup(o => o.Name, Same), s.Objects.Where(o => o.Kind == ObjectKind.Table).Select(o => o.Name).ToHashSet(Same)));
    }

    /// <summary>
    /// Why the item gives no column when its name is a view of the snapshot, whatever schema it is written with or without:
    /// SQLite, CockroachDB (and MySQL and TiDB through a derived table) name the tables under a view, so a column's table says
    /// nothing about which row it is from.
    /// </summary>
    string? View(string? schema, string name)
    {
        if (_hiding != null && (schema == null || Same.Equals(schema, "temp")) && _hiding.Contains(name)) return $"temp.{name} is a view";
        if (_snapshot == null || _tracing == Tracing.Predicted) return null;
        var known = Relations.Of(_snapshot);
        if (known.Views[name].FirstOrDefault(v => schema == null || Same.Equals(schema, v.Schema)) is not { } view) return null;
        return known.Tables.Contains(view.Name)
            ? $"{view.Schema}.{view.Name} is a view with a table's name — write the table with its schema to edit it"
            : $"{view.Schema}.{view.Name} is a view";
    }

    // ------------------------------------------------------------------------------------------------ the driver's answer

    /// <summary>
    /// <paramref name="origins"/> as far as the statement confirms them: none for a column the text computes or cannot place, and
    /// none at all when the result is not the one the text describes.
    /// </summary>
    /// <param name="driver">What the driver says of each column: its table is held against the statement's.</param>
    public TracedOrigins Keep(TracedOrigins origins, IReadOnlyList<DriverColumn> driver)
    {
        if (Refusal != null) return new TracedOrigins(null, Refusal);
        if (origins.Columns is not { } columns) return origins;
        if (_middle.Count == 0 ? columns.Length != _left.Count : columns.Length < _left.Count + _right.Count) return new TracedOrigins(null, NotRead);
        List<Leaf>? between = null;
        var kept = new ColumnOrigin?[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            var (schema, table, alias) = driver[i];
            if (columns[i] == null || string.IsNullOrEmpty(table)) continue;
            var output = i < _left.Count ? _left[i] : i >= columns.Length - _right.Count ? _right[i - (columns.Length - _right.Count)] : null;
            if (output is { Leaves.Count: 0 }) continue; // computed, or not placed
            var leaves = output?.Leaves ?? (between ??= [.. _middle.SelectMany(o => o.Leaves)]);
            // emp.name may be emp's or that of a view made a moment ago, which the driver sees through: only where every table
            // the column may be of is known to be one does its name say which.
            if (leaves.Count > 1 && _snapshot != null && leaves.FirstOrDefault(l => !Relations.Of(_snapshot).Tables.Contains(l.Name)) is { } unknown)
                return new TracedOrigins(null, $"{unknown.Written} is not in this database's cached metadata, so which columns are its is not known", Stale: true);
            if (!leaves.Any(l => Same.Equals(l.Name, table) && (l.Schema == null || string.IsNullOrEmpty(schema) || Same.Equals(l.Schema, schema)) && (string.IsNullOrEmpty(alias) || Same.Equals(l.Label, alias))))
                return new TracedOrigins(null, $"the rows of {table} come through a view", Stale: true);
            kept[i] = columns[i];
        }
        return origins with { Columns = kept };
    }
}
