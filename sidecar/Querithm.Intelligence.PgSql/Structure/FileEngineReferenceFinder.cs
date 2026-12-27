using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// Find usages and Rename for SQLite and DuckDB (completion audit Phase 2, slice 1b): references to a table, view, macro,
/// sequence, type or column on the engine's own tokens (<see cref="PgCompletionRules.Tokenize"/>), resolved by query level
/// through <see cref="StatementScope"/>, as the PostgreSQL, MySQL and Oracle finders do. Both engines compare every name
/// case-insensitively, quoted or not, so one class serves both. Strings and comments are never matched. Names compare by the
/// rules' <see cref="PgCompletionRules.Names"/> (both engines: case-insensitively; ClickHouse, Phase D5, which builds on this
/// finder: exactly).
/// <para>
/// SQLite's triggers (<c>CREATE TRIGGER … ON t … BEGIN …; END</c>) reference their table, the UPDATE OF columns, and
/// NEW.col / OLD.col of their table in WHEN and the body. A DuckDB macro's parameters are bare names in its body, so a
/// column of the same name there is only "possible". A lambda's parameter (<c>list_transform(l, x -> x + 1)</c>) hides a
/// column of its name in the lambda.
/// </para>
/// </summary>
public sealed partial class FileEngineReferenceFinder(PgCompletionRules rules, Func<string, ObjectKind, bool> serverTracked, LambdaSyntax lambdas = LambdaSyntax.None) : IReferenceFinder
{
    readonly StringComparer N = rules.Names;

    readonly PgCompletionRules _rules = rules;

    static bool IsIdent(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;

    sealed class Doc(List<PgToken> toks, PgCompletionRules rules)
    {
        public readonly List<PgToken> Toks = toks;
        readonly string?[] _names = new string?[toks.Count];
        public PgToken this[int i] => Toks[i];
        public int Count => Toks.Count;
        public string Name(int i) => _names[i] ??= Toks[i].Kind == PgTokenKind.QuotedIdent ? rules.Unquote(Toks[i].Text) : Toks[i].Text;
        public bool P(int i, string p) => i >= 0 && i < Toks.Count && Toks[i].Kind is PgTokenKind.Punct or PgTokenKind.Operator && Toks[i].Text == p;
    }

    Doc Read(string text)
    {
        var raw = _rules.Tokenize(text);
        var list = new List<PgToken>(raw.Count);
        foreach (var t in raw) if (!t.IsTrivia) list.Add(t);
        return new Doc(list, _rules);
    }

    /// <summary>Statements: token index ranges split at top-level semicolons (a trigger body's statements are split too, see <see cref="Trigger"/>).</summary>
    static List<(int Start, int End)> Statements(Doc d)
    {
        var list = new List<(int, int)>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < d.Count; i++)
        {
            if (d.P(i, "(")) depth++;
            else if (d.P(i, ")")) depth = Math.Max(0, depth - 1);
            else if (d.P(i, ";") && depth == 0)
            {
                if (i > start) list.Add((start, i));
                start = i + 1;
            }
        }
        if (start < d.Count) list.Add((start, d.Count));
        return list;
    }

    static List<int> Chain(Doc d, int i, int end)
    {
        var parts = new List<int> { i };
        while (parts[^1] + 2 < end && d.P(parts[^1] + 1, ".") && IsIdent(d[parts[^1] + 2])) parts.Add(parts[^1] + 2);
        return parts;
    }

    /// <summary>The statement's FROM items and targets by query level, plus the tables DDL names after TABLE (ALTER / DROP TABLE t) and DROP / ALTER VIEW v.</summary>
    StatementScope ScopeOf(Doc d, int start, int end)
    {
        var scope = StatementScope.Read(d.Toks, start, end, _rules, d.Name, N, N);
        // CREATE [UNIQUE] INDEX … ON t (…): t is a table, and so is the one after REFERENCES (review of slice 1b, round 3).
        var index = start + 2 < end && d[start].Is("CREATE") && (d[start + 1].Is("INDEX") || (d[start + 1].Is("UNIQUE") && d[start + 2].Is("INDEX")));
        // SQLite reads an unqualified table there in the created object's schema (OPEN-ITEMS 2026-12-06).
        var related = _rules.RelatedTablesInObjectSchema ? CreatedSchema(d, start, end) : null;
        for (var i = start; i + 1 < end; i++)
        {
            // REFERENCES p (b): p owns only its own column list, as an INSERT target does, so the created table keeps its
            // bare columns (review of slice 1b, round 4). INDEX … ON t: t owns the whole statement (expression keys).
            if (d[i].Is("REFERENCES"))
            {
                if (IsIdent(d[i + 1])) scope.AddTarget(Chain(d, i + 1, end)[^1], insertTarget: true, schema: related);
                continue;
            }
            if (index && d[i].Is("ON"))
            {
                index = false; // the first ON only
                if (IsIdent(d[i + 1])) scope.AddTarget(Chain(d, i + 1, end)[^1], schema: related);
                continue;
            }
            if (!(d[i].Is("TABLE") || (d[i].Is("VIEW") && i > start && (d[i - 1].Is("DROP") || d[i - 1].Is("ALTER"))))) continue;
            var j = i + 1;
            while (j < end && (d[j].Is("IF") || d[j].Is("NOT") || d[j].Is("EXISTS"))) j++;
            if (j < end && IsIdent(d[j]) && !(d[j].Kind == PgTokenKind.Word && PgScopeBuilder.NotAlias.Contains(d[j].Text))) scope.AddTarget(Chain(d, j, end)[^1]);
        }
        return scope;
    }

    /// <summary>The schema written before the name in CREATE [TEMP] TABLE / [UNIQUE] INDEX [IF NOT EXISTS] s.name or ALTER TABLE s.name, or null.</summary>
    static string? CreatedSchema(Doc d, int start, int end)
    {
        if (start >= end || !(d[start].Is("CREATE") || d[start].Is("ALTER"))) return null;
        var i = start + 1;
        while (i < end && (d[i].Is("TEMP") || d[i].Is("TEMPORARY") || d[i].Is("UNIQUE"))) i++;
        if (i >= end || !(d[i].Is("TABLE") || d[i].Is("INDEX"))) return null;
        i++;
        while (i < end && (d[i].Is("IF") || d[i].Is("NOT") || d[i].Is("EXISTS"))) i++;
        if (i >= end || !IsIdent(d[i])) return null;
        var chain = Chain(d, i, end);
        return chain.Count >= 2 ? d.Name(chain[^2]) : null;
    }

    string Resolve(string? schema, string name, RefContext ctx)
    {
        if (schema != null) return schema;
        var schemas = ctx.SchemasOf(name);
        if (schemas.Contains(ctx.DefaultSchema, N)) return ctx.DefaultSchema;
        return schemas.Count == 1 ? schemas.First() : ctx.DefaultSchema;
    }

    /// <summary>Unqualified, and another schema (SQLite's temp, a DuckDB schema) holds the same name: which one the engine reads depends on its search order.</summary>
    string? Ambiguous(string? schema, string name, RefContext ctx) =>
        schema == null && ctx.SchemasOf(name).Count > 1 ? "unqualified: another schema has an object with this name" : null;

    Func<ScopeItem, bool?> Has(string column, RefContext ctx, StatementScope scope, bool unknownIs = true) => item => item.Kind switch
    {
        ScopeItemKind.Table => ctx.Columns(Resolve(item.Schema, item.Name!, ctx), item.Name!)?.Contains(column, N) ?? (unknownIs ? null : false),
        _ => scope.Projects(item, column, N) ?? (unknownIs ? null : false),
    };

    // ---------------------------------------------------------------------------------------------- headers

    /// <summary>The object name in CREATE [OR REPLACE] [TEMP | TEMPORARY | VIRTUAL] VIEW / TABLE / MACRO / FUNCTION [IF NOT EXISTS] name, with its kind; -1 when the statement is no such CREATE.</summary>
    static (int Index, RefKind Kind) Header(Doc d, int start, int end)
    {
        if (start >= end || !d[start].Is("CREATE")) return (-1, RefKind.Table);
        var i = start + 1;
        if (i + 1 < end && d[i].Is("OR") && d[i + 1].Is("REPLACE")) i += 2;
        while (i < end && (d[i].Is("TEMP") || d[i].Is("TEMPORARY") || d[i].Is("VIRTUAL") || d[i].Is("PERSISTENT"))) i++;
        if (i >= end) return (-1, RefKind.Table);
        RefKind kind;
        if (d[i].Is("VIEW")) kind = RefKind.View;
        else if (d[i].Is("TABLE")) kind = RefKind.Table;
        else if (d[i].Is("MACRO") || d[i].Is("FUNCTION")) kind = RefKind.Function;
        else return (-1, RefKind.Table);
        i++;
        while (i < end && (d[i].Is("IF") || d[i].Is("NOT") || d[i].Is("EXISTS"))) i++;
        return i < end && IsIdent(d[i]) ? (Chain(d, i, end)[^1], kind) : (-1, RefKind.Table);
    }

    /// <summary>A macro overload's parameter names and its tokens [From, To), its parameter list first.</summary>
    readonly record struct Overload(int From, int To, HashSet<string> Names);

    /// <summary>Each overload of <c>CREATE MACRO m(a, b := 1) AS …, (a, b, c) AS …</c>; none when the statement creates no macro.</summary>
    List<Overload> Overloads(Doc d, int start, int end)
    {
        var list = new List<Overload>();
        var (header, kind) = Header(d, start, end);
        if (header < 0 || kind != RefKind.Function) return list;
        for (var from = header + 1; from >= 0 && d.P(from, "(");)
        {
            var names = new HashSet<string>(N);
            var close = CloseOf(d, from, end);
            var depth = 0;
            for (var (j, first) = (from + 1, true); j < close; j++)
            {
                if (Opens(d, j)) depth++;
                else if (Closes(d, j)) depth--;
                else if (depth == 0 && d.P(j, ",")) first = true;
                else if (first && IsIdent(d[j])) { names.Add(d.Name(j)); first = false; }
            }
            // The next one follows a comma outside every bracket: "(…) AS", and "(…) AS TABLE" where the body is a query, whose
            // own select list may hold "(a) AS b".
            var table = close + 2 < end && d[close + 2].Is("TABLE");
            var next = -1;
            depth = 0;
            for (var j = close + 1; j < end && next < 0; j++)
            {
                if (Opens(d, j)) depth++;
                else if (Closes(d, j)) depth--;
                else if (depth == 0 && d.P(j, ",") && d.P(j + 1, "(") && CloseOf(d, j + 1, end) + 1 is var k && k < end && d[k].Is("AS") && (!table || (k + 1 < end && d[k + 1].Is("TABLE")))) next = j + 1;
            }
            list.Add(new Overload(from, next < 0 ? end : next, names));
            from = next;
        }
        return list;
    }

    /// <summary>The bracket that closes the one at <paramref name="open"/>, or <paramref name="end"/>.</summary>
    static int CloseOf(Doc d, int open, int end)
    {
        var depth = 0;
        for (var i = open; i < end; i++)
            if (Opens(d, i)) depth++;
            else if (Closes(d, i) && --depth == 0) return i;
        return end;
    }

    /// <summary>name := value, name => value: a call's or a macro's parameter, a struct's key.</summary>
    static bool IsArgumentName(Doc d, int i, int end) => i + 1 < end && d[i + 1].Kind is PgTokenKind.Operator or PgTokenKind.Punct
        && (d[i + 1].Text.StartsWith(":=", StringComparison.Ordinal) || d[i + 1].Text.StartsWith("=>", StringComparison.Ordinal) || (d.P(i + 1, ":") && d.P(i + 2, "=")));

    /// <summary>The parts of a SQLite CREATE TRIGGER statement, as token indices.</summary>
    sealed record TriggerParts(List<int> UpdateOf, List<int> Table, int Begin);

    /// <summary>
    /// CREATE [TEMP | TEMPORARY] TRIGGER [IF NOT EXISTS] name [BEFORE | AFTER | INSTEAD OF] {DELETE | INSERT | UPDATE [OF a, b]}
    /// ON table [FOR EACH ROW] [WHEN expr] BEGIN …; null when the statement is not one. Begin is the BEGIN token (or the
    /// statement's end when it has none yet).
    /// </summary>
    static TriggerParts? Trigger(Doc d, int start, int end)
    {
        var i = start;
        if (i >= end || !d[i].Is("CREATE")) return null;
        i++;
        while (i < end && (d[i].Is("TEMP") || d[i].Is("TEMPORARY"))) i++;
        if (i >= end || !d[i].Is("TRIGGER")) return null;
        var updateOf = new List<int>();
        for (; i < end && !d[i].Is("ON"); i++)
        {
            if (!d[i].Is("UPDATE") || i + 2 >= end || !d[i + 1].Is("OF")) continue;
            for (i += 2; i < end && IsIdent(d[i]) && !d[i].Is("ON"); i++)
            {
                updateOf.Add(i);
                if (!d.P(i + 1, ",")) break;
                i++;
            }
        }
        if (i + 1 >= end || !IsIdent(d[i + 1])) return null;
        var table = Chain(d, i + 1, end);
        var begin = end;
        for (var j = table[^1] + 1; j < end; j++)
            if (d[j].Is("BEGIN")) { begin = j; break; }
        return new TriggerParts(updateOf, table, begin);
    }

    // ---------------------------------------------------------------------------------------------- find

    /// <summary>
    /// A piece of the text read as one statement: a statement, or a trigger's WHEN part (after its table, up to BEGIN) and
    /// each statement of its body (up to END), with the trigger they belong to.
    /// </summary>
    readonly record struct Unit(int Start, int End, TriggerParts? Trigger);

    static List<Unit> Units(Doc d)
    {
        var list = new List<Unit>();
        TriggerParts? current = null;
        foreach (var (start, end) in Statements(d))
        {
            if (Trigger(d, start, end) is { } trig)
            {
                current = trig;
                list.Add(new Unit(trig.Table[^1] + 1, trig.Begin, trig));
                if (trig.Begin + 1 < end) list.Add(new Unit(trig.Begin + 1, end, trig));
            }
            else if (current != null && end - start == 1 && d[start].Is("END")) current = null;
            else list.Add(new Unit(start, end, current));
        }
        return list;
    }

    public RefScan Find(string text, RefTarget target, RefContext ctx)
    {
        var d = Read(text);
        var hits = new Dictionary<int, RefHit>();
        void Hit(int i, RefConfidence c, string? reason = null, bool definition = false) =>
            hits.TryAdd(d[i].Offset, new RefHit(d[i].Offset, d[i].Length, c, reason, definition));
        bool IsTarget(ScopeItem r) => r.Kind == ScopeItemKind.Table && N.Equals(r.Name, target.Name) && N.Equals(Resolve(r.Schema, r.Name!, ctx), target.Schema);
        bool OnTarget(TriggerParts trig)
        {
            var name = d.Name(trig.Table[^1]);
            return N.Equals(name, target.Name) && N.Equals(Resolve(trig.Table.Count >= 2 ? d.Name(trig.Table[^2]) : null, name, ctx), target.Schema);
        }

        TriggerParts? seen = null;
        foreach (var (start, end, trig) in Units(d))
        {
            var onTarget = trig != null && OnTarget(trig);
            if (trig != null && !ReferenceEquals(trig, seen))
            {
                // The trigger's header: its table and the UPDATE OF columns.
                seen = trig;
                if (onTarget && target.Kind is RefKind.Table or RefKind.View) Hit(trig.Table[^1], RefConfidence.Exact);
                if (onTarget && target.Kind == RefKind.Column)
                    foreach (var c in trig.UpdateOf)
                        if (N.Equals(d.Name(c), target.Column)) Hit(c, RefConfidence.Exact);
            }
            if (start >= end) continue;
            var overloads = Overloads(d, start, end);
            StatementScope? scope = null;
            StatementScope Scope() => scope ??= ScopeOf(d, start, end);
            List<Lambda>? inside = null;
            var (objectWord, headerKind) = Header(d, start, end);
            for (var i = start; i < end; i++)
            {
                var t = d[i];
                if (target.Kind == RefKind.Sequence && t.Kind == PgTokenKind.String && Sequence(d, i, target, ctx) is { } seqHit) hits.TryAdd(seqHit.Offset, seqHit);
                if (!IsIdent(t) || (i > start && d.P(i - 1, "."))) continue;
                var chain = Chain(d, i, end);
                var lastAt = chain[^1];
                var last = d.Name(lastAt);
                var call = d.P(lastAt + 1, "(");
                var cast = i > start && d.P(i - 1, "::");
                string? Schema() => chain.Count >= 2 ? d.Name(chain[^2]) : null;
                switch (target.Kind)
                {
                    case RefKind.Table or RefKind.View:
                        if (!N.Equals(last, target.Name) && !(chain.Count >= 2 && N.Equals(d.Name(chain[^2]), target.Name))) break;
                        // The header's name counts only for a table or view: a DuckDB macro is in another namespace.
                        if (Scope().IsSourceName(lastAt) || (lastAt == objectWord && headerKind is RefKind.Table or RefKind.View))
                        {
                            if (Scope().ItemAt(lastAt) is { Kind: ScopeItemKind.CteReference }) break; // a CTE, not the table
                            // A target's schema may be given (SQLite: REFERENCES p in CREATE TABLE aux.c is aux.p).
                            var schema = Scope().ItemAt(lastAt) is { } item ? item.Schema : Schema();
                            if (N.Equals(last, target.Name) && N.Equals(Resolve(schema, last, ctx), target.Schema))
                            {
                                var why = Ambiguous(schema, target.Name, ctx);
                                Hit(lastAt, why == null ? RefConfidence.Exact : RefConfidence.Possible, why, lastAt == objectWord && headerKind is RefKind.Table or RefKind.View);
                            }
                        }
                        else if (chain.Count >= 2)
                        {
                            // A table name used as a column qualifier: t.col / schema.t.col.
                            var q = chain[^2];
                            if (!N.Equals(d.Name(q), target.Name)) break;
                            if (chain.Count >= 3 ? N.Equals(d.Name(chain[^3]), target.Schema) : Scope().Qualifier(q) is { AliasIndex: < 0 } item && IsTarget(item))
                                Hit(q, RefConfidence.Exact);
                        }
                        break;
                    case RefKind.Function or RefKind.Procedure:
                        // The header names a macro only when it creates one; a call is no table: CREATE TABLE t (…),
                        // INSERT INTO t (a) and a FROM t (…) table read are not calls (a table macro in FROM is a function item).
                        if ((lastAt == objectWord ? headerKind == RefKind.Function : call && Scope().ItemAt(lastAt) is not { Kind: ScopeItemKind.Table })
                            && N.Equals(last, target.Name)
                            && N.Equals(Resolve(Schema(), last, ctx), target.Schema))
                            Hit(lastAt, RefConfidence.Exact, null, lastAt == objectWord);
                        break;
                    case RefKind.Type:
                        if (cast && N.Equals(last, target.Name) && N.Equals(Resolve(Schema(), last, ctx), target.Schema)) Hit(lastAt, RefConfidence.Exact);
                        break;
                    case RefKind.Column:
                        if (!N.Equals(last, target.Column) || call || cast || Scope().IsSourceName(lastAt) || Scope().Declares(lastAt)) break;
                        var hiding = (inside ??= Lambdas(d, start, end, ctx)).FindAll(l => l.From <= i && i < l.To && l.Names.Contains(d.Name(i)));
                        if (hiding.Exists(l => l.Sure)) break;
                        if (chain.Count == 1)
                        {
                            if ((i > start && d[i - 1].Is("AS")) || IsArgumentName(d, i, end)) break; // an output alias, a named argument
                            if (Scope().InsertColumnListAt(i) is { } insertTable)
                            {
                                if (IsTarget(insertTable)) Hit(lastAt, RefConfidence.Exact);
                                break;
                            }
                            if (Scope().Unqualified(i, target.Column!, IsTarget, Has(target.Column!, ctx, Scope()), lonelyTarget: true) is not var (confidence, reason)) break;
                            if (overloads.Exists(o => o.From <= i && i < o.To && o.Names.Contains(last))) Hit(lastAt, RefConfidence.Possible, "macro: an unqualified name may also be one of its parameters");
                            else if (hiding.Count > 0) Hit(lastAt, RefConfidence.Possible, "a macro's argument: the arrow may be a lambda's, and this its parameter");
                            else Hit(lastAt, confidence, reason);
                        }
                        else if (chain.Count == 2)
                        {
                            if (trig != null && (d[chain[0]].Is("NEW") || d[chain[0]].Is("OLD")))
                            {
                                if (onTarget) Hit(lastAt, RefConfidence.Exact); // the trigger's own rows
                                break;
                            }
                            if (Scope().Qualified(chain[0], IsTarget).Hit is var (confidence, reason)) Hit(lastAt, confidence, reason);
                        }
                        else if (N.Equals(d.Name(chain[^2]), target.Name) && N.Equals(d.Name(chain[^3]), target.Schema)) Hit(lastAt, RefConfidence.Exact);
                        break;
                }
                i = lastAt;
            }
        }
        return new RefScan(hits.Values.OrderBy(h => h.Offset).ToList());
    }

    /// <summary>nextval('s.seq') / currval: the sequence named inside the literal (DuckDB).</summary>
    RefHit? Sequence(Doc d, int i, RefTarget target, RefContext ctx)
    {
        if (i < 2 || !d.P(i - 1, "(") || !(d[i - 2].Is("nextval") || d[i - 2].Is("currval"))) return null;
        var t = d[i];
        var inner = t.Text.Length >= 2 && t.Text[0] == '\'' ? t.Text[1..^1] : "";
        var dot = inner.LastIndexOf('.');
        var schema = dot > 0 ? inner[..dot].Trim('"') : null;
        var raw = dot > 0 ? inner[(dot + 1)..] : inner;
        var name = raw.Trim('"');
        if (!N.Equals(name, target.Name) || !N.Equals(Resolve(schema, name, ctx), target.Schema)) return null;
        return new RefHit(t.Offset + 1 + (dot > 0 ? dot + 1 : 0), raw.Length, RefConfidence.Exact);
    }

    // ---------------------------------------------------------------------------------------------- target at cursor

    static int IndexAt(Doc d, int offset)
    {
        for (var i = 0; i < d.Count; i++)
            if (IsIdent(d[i]) && d[i].Offset <= offset && offset <= d[i].Offset + d[i].Length) return i;
        return -1;
    }

    /// <summary>
    /// The unit holding token <paramref name="at"/>; for a token in a trigger's header (its name, table or UPDATE OF list)
    /// a unit that ends before it, with that trigger; null for a token in no unit (a trigger's BEGIN or END).
    /// </summary>
    static Unit? UnitAt(Doc d, int at)
    {
        foreach (var (start, end) in Statements(d))
            if (at >= start && at < end && Trigger(d, start, end) is { } trig && at <= trig.Table[^1]) return new Unit(at + 1, at + 1, trig);
        foreach (var u in Units(d))
            if (at >= u.Start && at < u.End) return u;
        return null;
    }

    public RefTarget? TargetAt(string text, int offset, RefContext ctx)
    {
        var d = Read(text);
        var at = IndexAt(d, offset);
        if (at < 0 || UnitAt(d, at) is not var (start, end, trig)) return null;
        // The trigger's table and its UPDATE OF columns (in the header, before start).
        if (trig != null && at < start)
        {
            var tableName = d.Name(trig.Table[^1]);
            var schema = Resolve(trig.Table.Count >= 2 ? d.Name(trig.Table[^2]) : null, tableName, ctx);
            if (at == trig.Table[^1]) return new RefTarget(RefKind.Table, schema, tableName);
            return trig.UpdateOf.Contains(at) ? new RefTarget(RefKind.Column, schema, tableName, Spelled(ctx, schema, tableName, d.Name(at))) : null;
        }
        var scope = ScopeOf(d, start, end);
        var first = at;
        while (first - 2 >= start && d.P(first - 1, ".") && IsIdent(d[first - 2])) first -= 2;
        var chain = Chain(d, first, end);
        var pos = chain.IndexOf(at);
        var call = d.P(chain[^1] + 1, "(");
        string Schema() => Resolve(chain.Count >= 2 ? d.Name(chain[^2]) : null, d.Name(at), ctx);
        var (header, kind) = Header(d, start, end);
        if (chain[^1] == header && pos == chain.Count - 1) return new RefTarget(kind, Schema(), d.Name(at));
        if (scope.IsSourceName(chain[^1]))
            return pos == chain.Count - 1 && scope.ItemAt(chain[^1]) is var item && item?.Kind != ScopeItemKind.CteReference
                ? new RefTarget(RefKind.Table, item is { } given ? Resolve(given.Schema, d.Name(at), ctx) : Schema(), d.Name(at)) : null;
        if (scope.Declares(at)) return null; // a column alias list or a CTE's column list
        if (Lambdas(d, start, end, ctx).Exists(l => l.Sure && l.From <= first && first < l.To && l.Names.Contains(d.Name(first)))) return null;
        if (call && pos == chain.Count - 1) return new RefTarget(RefKind.Function, Schema(), d.Name(at));
        if (pos == chain.Count - 1)
        {
            if (chain.Count == 1 && (IsArgumentName(d, at, end) || Overloads(d, start, end).Exists(o => o.From <= at && at < o.To && o.Names.Contains(d.Name(at))))) return null; // a macro parameter
            string? schema, table;
            if (chain.Count >= 3) (schema, table) = (d.Name(chain[^3]), d.Name(chain[^2]));
            else if (chain.Count == 2 && trig != null && (d[chain[0]].Is("NEW") || d[chain[0]].Is("OLD")))
                (schema, table) = (trig.Table.Count >= 2 ? d.Name(trig.Table[^2]) : null, d.Name(trig.Table[^1]));
            else
            {
                ScopeItem? owner;
                if (chain.Count == 1)
                {
                    var owners = scope.Owners(at, Has(d.Name(at), ctx, scope, unknownIs: false));
                    owner = scope.InsertColumnListAt(at) ?? (owners.Count == 1 ? owners[0] : null);
                }
                else owner = scope.Qualifier(chain[0]);
                if (owner is not { Kind: ScopeItemKind.Table, Name: { } name }) return null;
                (schema, table) = (owner.Schema, name);
            }
            var resolved = Resolve(schema, table, ctx);
            return new RefTarget(RefKind.Column, resolved, table, Spelled(ctx, resolved, table, d.Name(at)));
        }
        if (pos == chain.Count - 2 && chain.Count >= 2)
        {
            if (chain.Count >= 3) return new RefTarget(RefKind.Table, d.Name(chain[^3]), d.Name(at));
            // The same name: not excluded.c, whose qualifier stands for the INSERT target's row, not its name.
            return scope.Qualifier(at) is { Kind: ScopeItemKind.Table, AliasIndex: < 0, Name: { } name } owner && N.Equals(name, d.Name(at)) ? new RefTarget(RefKind.Table, Resolve(owner.Schema, name, ctx), name) : null;
        }
        return null;
    }

    /// <summary>The column as the snapshot spells it (names compare case-insensitively).</summary>
    string Spelled(RefContext ctx, string schema, string table, string column) =>
        ctx.Columns(schema, table)?.FirstOrDefault(c => N.Equals(c, column)) ?? column;

    // ---------------------------------------------------------------------------------------------- local symbols

    public IReadOnlyList<(int Offset, int Length)>? LocalOccurrences(string text, int offset)
    {
        var d = Read(text);
        var at = IndexAt(d, offset);
        if (at < 0 || UnitAt(d, at) is not var (start, end, _) || at < start) return null;
        List<(int, int)> Spans(IEnumerable<int> idx) => idx.Distinct().Order().Select(i => (d[i].Offset, d[i].Length)).ToList();
        if (ScopeOf(d, start, end).LocalOccurrences(at) is { } local) return Spans(local);
        // A macro parameter: its declaration and every bare use in its overload.
        var name = d.Name(at);
        foreach (var o in Overloads(d, start, end))
        {
            if (at < o.From || at >= o.To || !o.Names.Contains(name)) continue;
            var body = CloseOf(d, o.From, end);
            return Spans(Enumerable.Range(o.From, o.To - o.From).Where(i => IsIdent(d[i]) && N.Equals(d.Name(i), name) && !d.P(i - 1, ".") && !d.P(i + 1, "(") && !d.P(i + 1, ".")
                && (i < body || !IsArgumentName(d, i, end))));
        }
        return null;
    }

    // ---------------------------------------------------------------------------------------------- renames

    public string Rename(string original, string newName)
    {
        if (newName.Contains('\0')) throw new ArgumentException("A name cannot contain a NUL character.");
        var quoted = original.Length > 0 && original[0] is '"' or '[' or '`';
        return !quoted && _rules.IsPlain(newName) && !_rules.IsReserved(newName) ? newName : _rules.Delimit(newName);
    }

    public bool ServerTracked(string definition, ObjectKind kind) => serverTracked(definition, kind);
}
