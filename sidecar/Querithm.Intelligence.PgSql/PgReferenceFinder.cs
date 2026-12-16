using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// References to a schema object or column on <see cref="PgTokenizer"/> tokens, function bodies
/// included: table references after FROM / JOIN / UPDATE / INSERT INTO with their aliases per statement, qualified and
/// unqualified columns, calls, casts and nextval('…'). Strings and comments are never matched. Without a PL/pgSQL
/// analyzer an unqualified name inside a PL/pgSQL body may be a variable, so such hits are only "possible".
/// </summary>
public sealed class PgReferenceFinder : IReferenceFinder
{
    /// <summary>How names are read: PostgreSQL's fold, or CockroachDB's (every letter, NFC; completion Phase 2 C4).</summary>
    readonly PgCompletionRules _rules;

    public PgReferenceFinder() : this(PgCompletionRules.Postgres) { }
    internal PgReferenceFinder(PgCompletionRules rules) => _rules = rules;

    readonly record struct Tok(PgTokenKind Kind, int Offset, int Length, string Text, bool Body, bool Plpgsql, PgCompletionRules Rules)
    {
        public bool IsIdent => Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent;
        public string Name => Kind == PgTokenKind.QuotedIdent && Text.Length >= 2 ? Rules.Unquote(Text) : Rules.Fold(Text);
        public bool Is(string word) => Kind == PgTokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Non-trivia tokens with absolute offsets; the dollar-quoted body after AS or DO is tokenized in place.</summary>
    List<Tok> Flatten(string text)
    {
        // Straight from the tokenizer's list: a filtered copy of the code tokens and a LINQ pass over it were a fifth of a
        // search (Phase 2 slice 1a, dotnet-trace on 550 views), paid back to keep the scoped search as cheap as the flat one.
        var raw = PgTokenizer.Tokenize(text);
        var code = 0;
        var plpgsql = false;
        var language = false;
        foreach (var t in raw)
        {
            if (t.IsTrivia) continue;
            if ((code == 0 && t.Is("DO")) || (language && t.Text.Trim('\'').Equals("plpgsql", StringComparison.OrdinalIgnoreCase))) plpgsql = true;
            language = t.Is("LANGUAGE");
            code++;
        }
        var list = new List<Tok>(code);
        PgToken prev = default;
        foreach (var t in raw)
        {
            if (t.IsTrivia) continue;
            var after = prev;
            prev = t;
            if (t.Kind == PgTokenKind.DollarString && (after.Is("AS") || after.Is("DO")))
            {
                var close = t.Text.IndexOf('$', 1);
                if (close > 0 && t.Text.Length >= 2 * (close + 1))
                {
                    var tag = close + 1;
                    var inner = t.Text[tag..^tag];
                    foreach (var b in PgTokenizer.Tokenize(inner))
                        if (!b.IsTrivia) list.Add(new Tok(b.Kind, t.Offset + tag + b.Offset, b.Length, b.Text, true, plpgsql, _rules));
                    list.Add(new Tok(PgTokenKind.Punct, t.Offset + t.Length - 1, 0, ";", false, false, _rules)); // the body ends its statements
                    continue;
                }
            }
            list.Add(new Tok(t.Kind, t.Offset, t.Length, t.Text, false, false, _rules));
        }
        return list;
    }

    /// <summary>Statements: token index ranges split at top-level semicolons.</summary>
    static List<(int Start, int End)> Statements(List<Tok> toks)
    {
        var list = new List<(int, int)>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < toks.Count; i++)
        {
            if (toks[i].Text == "(") depth++;
            else if (toks[i].Text == ")") depth = Math.Max(0, depth - 1);
            else if (toks[i].Text == ";" && depth == 0)
            {
                if (i > start) list.Add((start, i));
                start = i + 1;
            }
        }
        if (start < toks.Count) list.Add((start, toks.Count));
        return list;
    }

    /// <summary>A dotted name starting at <paramref name="i"/>: the identifier token indices.</summary>
    static List<int> Chain(List<Tok> toks, int i, int end)
    {
        var parts = new List<int> { i };
        while (parts[^1] + 2 < end && toks[parts[^1] + 1].Text == "." && toks[parts[^1] + 2].IsIdent) parts.Add(parts[^1] + 2);
        return parts;
    }

    static readonly Func<Tok, PgToken> ToPg = static t => new PgToken(t.Kind, t.Offset, t.Length, 0, t.Text);

    /// <summary>
    /// The statement's FROM items, targets and CTEs by query level (completion audit Phase 2, slice 1a), plus the tables DDL
    /// names after TABLE (ALTER / DROP / TRUNCATE / LOCK TABLE t), which are no FROM items, and the table after REFERENCES,
    /// which owns only its own column list (OPEN-ITEMS 2026-12-06: <c>REFERENCES u (id)</c> gave id to the created table).
    /// </summary>
    static StatementScope ScopeOf(List<Tok> toks, int start, int end)
    {
        var scope = StatementScope.Read(toks, ToPg, start, end, PgCompletionRules.Postgres, i => toks[i].Name, StringComparer.Ordinal, StringComparer.Ordinal);
        for (var i = start; i + 1 < end; i++)
        {
            if (toks[i].Is("REFERENCES"))
            {
                if (toks[i + 1].IsIdent && !(toks[i + 1].Kind == PgTokenKind.Word && PgScopeBuilder.NotAlias.Contains(toks[i + 1].Text)))
                    scope.AddTarget(Chain(toks, i + 1, end)[^1], insertTarget: true);
                continue;
            }
            if (!toks[i].Is("TABLE")) continue;
            var j = i + 1;
            while (j < end && (toks[j].Is("IF") || toks[j].Is("NOT") || toks[j].Is("EXISTS") || toks[j].Is("ONLY"))) j++;
            if (j < end && toks[j].IsIdent && !(toks[j].Kind == PgTokenKind.Word && PgScopeBuilder.NotAlias.Contains(toks[j].Text))) scope.AddTarget(Chain(toks, j, end)[^1]);
        }
        return scope;
    }

    /// <summary>Whether an item may have <paramref name="column"/>: a table by the snapshot (null when it is not there), a derived table, CTE or function by the column names it declares or selects.</summary>
    Func<ScopeItem, bool?> Has(string column, RefContext ctx, StatementScope scope, bool unknownIs = true) => item => item.Kind switch
    {
        ScopeItemKind.Table => ctx.Columns(Resolve(item.Schema, item.Name!, ctx), item.Name!)?.Contains(column) ?? (unknownIs ? null : false),
        _ => scope.Projects(item, column, StringComparer.Ordinal) ?? (unknownIs ? null : false),
    };

    string Resolve(string? schema, string name, RefContext ctx)
    {
        if (schema != null) return schema;
        var schemas = ctx.SchemasOf(name);
        if (schemas.Contains(ctx.DefaultSchema)) return ctx.DefaultSchema;
        if (schemas.Contains("public")) return "public";
        return schemas.Count == 1 ? schemas.First() : ctx.DefaultSchema;
    }

    /// <summary>
    /// Whether the dotted name <paramref name="chain"/>[0..<paramref name="count"/>) (its last part the object's name) names
    /// another database's object: a part before the schema that is not the context's database (OPEN-ITEMS 2026-12-09).
    /// </summary>
    static bool Elsewhere(List<Tok> toks, IReadOnlyList<int> chain, int count, RefContext ctx) =>
        count >= 3 && ctx.Database is { } db && !string.Equals(toks[chain[count - 3]].Name, db, StringComparison.Ordinal);

    static bool Elsewhere(List<Tok> toks, IReadOnlyList<int> chain, RefContext ctx) => Elsewhere(toks, chain, chain.Count, ctx);

    // ---------------------------------------------------------------------------------------------- find

    public RefScan Find(string text, RefTarget target, RefContext ctx)
    {
        var toks = Flatten(text);
        var hits = new Dictionary<int, RefHit>();
        var dynamic = false;
        void Hit(Tok t, RefConfidence c, string? reason = null, bool definition = false) =>
            hits.TryAdd(t.Offset, new RefHit(t.Offset, t.Length, c, reason, definition));
        bool IsTable(ScopeItem r) => r.Kind == ScopeItemKind.Table && r.Name == target.Name && Resolve(r.Schema, r.Name, ctx) == target.Schema
                                     && !Elsewhere(toks, r.Chain, ctx);

        foreach (var (start, end) in Statements(toks))
        {
            if (Trigger(toks, start, end) is { } trigger)
            {
                FindInTrigger(toks, trigger, target, ctx, Hit);
                continue;
            }
            // Read only for a statement that names the target (most do not: a search reads every cached module).
            StatementScope? scope = null;
            StatementScope Scope() => scope ??= ScopeOf(toks, start, end);
            var objectWord = start + 2 < end && toks[start].Is("CREATE") ? Header(toks, start, end) : -1;
            for (var i = start; i < end; i++)
            {
                var t = toks[i];
                if (t.Body && t.Plpgsql && t.Is("EXECUTE") && !(i + 1 < end && (toks[i + 1].Is("FUNCTION") || toks[i + 1].Is("PROCEDURE")))) dynamic = true;
                if (target.Kind == RefKind.Sequence && t.Kind == PgTokenKind.String && Sequence(toks, i, target, ctx) is { } seqHit) hits.TryAdd(seqHit.Offset, seqHit);
                if (!t.IsIdent || (i > start && toks[i - 1].Text == ".")) continue;
                var chain = Chain(toks, i, end);
                var last = toks[chain[^1]];
                var call = chain[^1] + 1 < end && toks[chain[^1] + 1].Text == "(";
                var cast = i > start && toks[i - 1].Text == "::";
                switch (target.Kind)
                {
                    case RefKind.Table or RefKind.View:
                        if (last.Name != target.Name && !(chain.Count >= 2 && toks[chain[^2]].Name == target.Name)) break;
                        if (Scope().IsSourceName(chain[^1]) || chain[^1] == objectWord)
                        {
                            if (Scope().ItemAt(chain[^1]) is { Kind: ScopeItemKind.CteReference }) break; // a CTE, not the table
                            if (Elsewhere(toks, chain, ctx)) break; // otherdb.public.t
                            var schema = chain.Count >= 2 ? toks[chain[^2]].Name : null;
                            if (last.Name == target.Name && Resolve(schema, last.Name, ctx) == target.Schema)
                                Hit(last, schema == null && ctx.SchemasOf(target.Name).Count > 1 ? RefConfidence.Possible : RefConfidence.Exact,
                                    schema == null && ctx.SchemasOf(target.Name).Count > 1 ? "unqualified: depends on the search_path" : null, chain[^1] == objectWord);
                        }
                        else if (chain.Count >= 2)
                        {
                            // A table name used as a column qualifier: t.col / schema.t.col.
                            var tq = toks[chain[^2]];
                            if (tq.Name != target.Name || Elsewhere(toks, chain, chain.Count - 1, ctx)) break;
                            if (chain.Count >= 3 ? toks[chain[^3]].Name == target.Schema : Scope().Qualifier(chain[^2]) is { AliasIndex: < 0 } q && IsTable(q))
                                Hit(tq, RefConfidence.Exact);
                        }
                        break;
                    case RefKind.Function or RefKind.Procedure:
                        if ((call || chain[^1] == objectWord) && last.Name == target.Name && !Elsewhere(toks, chain, ctx))
                        {
                            var schema = chain.Count >= 2 ? toks[chain[^2]].Name : null;
                            if (Resolve(schema, last.Name, ctx) == target.Schema) Hit(last, RefConfidence.Exact, null, chain[^1] == objectWord);
                        }
                        break;
                    case RefKind.Type:
                        // A cast, or a type a function's column definition list names (OPEN-ITEMS 2026-12-07).
                        if ((cast || (target.Name == last.Name && Scope().IsDefinitionType(i))) && last.Name == target.Name && !Elsewhere(toks, chain, ctx) && Resolve(chain.Count >= 2 ? toks[chain[^2]].Name : null, last.Name, ctx) == target.Schema) Hit(last, RefConfidence.Exact);
                        break;
                    case RefKind.Column:
                        if (last.Name != target.Column || call || Scope().IsSourceName(chain[^1]) || cast || Scope().Declares(chain[^1])) break;
                        if (chain.Count == 1)
                        {
                            // An output alias (… AS name) or a declared name is not a reference.
                            if (i > start && toks[i - 1].Is("AS")) break;
                            if (Scope().InsertColumnListAt(i) is { } insertTable)
                            {
                                if (!IsTable(insertTable)) break;
                                // PL/pgSQL (OPEN-ITEMS 2026-12-07): in ON CONFLICT … DO UPDATE only a SET target, a column list's or
                                // the conflict target's name is surely the column; a bare name in an expression there may be a
                                // variable (under #variable_conflict use_variable it is), as anywhere else in the body.
                                var prev = i > start ? toks[i - 1].Text : "";
                                var next = i + 1 < end ? toks[i + 1].Text : "";
                                // The list in parentheses right after the target (its alias) or after ON CONFLICT.
                                bool InTargetList()
                                {
                                    var depth = 0;
                                    for (var j = i - 1; j > start; j--)
                                    {
                                        if (toks[j].Text == ")") depth++;
                                        else if (toks[j].Text == "(" && depth-- == 0)
                                            return toks[j - 1].Is("CONFLICT") || j - 1 == insertTable.NameIndex || j - 1 == insertTable.AliasIndex;
                                    }
                                    return false;
                                }
                                var columnSlot = (prev == "," || (i > start && toks[i - 1].Is("SET"))) && next == "=" || (prev is "(" or "," && next is "," or ")" && InTargetList());
                                if (t.Plpgsql && t.Body && !columnSlot) Hit(last, RefConfidence.Possible, "PL/pgSQL: an unqualified name may also be a variable");
                                else Hit(last, RefConfidence.Exact);
                                break;
                            }
                            if (Scope().Unqualified(i, target.Column!, IsTable, Has(target.Column!, ctx, Scope())) is not var (confidence, reason)) break;
                            if (t.Plpgsql && t.Body) Hit(last, RefConfidence.Possible, "PL/pgSQL: an unqualified name may also be a variable");
                            else Hit(last, confidence, reason);
                        }
                        else if (chain.Count == 2)
                        {
                            if (Scope().Qualified(chain[0], IsTable).Hit is var (confidence, reason)) Hit(last, confidence, reason);
                        }
                        else if (toks[chain[^2]].Name == target.Name && toks[chain[^3]].Name == target.Schema && !Elsewhere(toks, chain, chain.Count - 1, ctx)) Hit(last, RefConfidence.Exact);
                        break;
                }
                i = chain[^1];
            }
        }
        return new RefScan(hits.Values.OrderBy(h => h.Offset).ToList(), dynamic);
    }

    /// <summary>The parts of a CREATE TRIGGER statement, as token indices (chains are dotted names).</summary>
    sealed record TriggerParts(List<int> UpdateOf, List<int> Table, (int Start, int End)? When, List<int>? Function);

    /// <summary>
    /// CREATE [OR REPLACE] [CONSTRAINT] TRIGGER name {BEFORE|AFTER|INSTEAD OF} event [OR …] ON table … [WHEN (…)]
    /// EXECUTE {FUNCTION|PROCEDURE} f(…), as pg_get_triggerdef writes it; null when the statement is not one.
    /// </summary>
    static TriggerParts? Trigger(List<Tok> toks, int start, int end)
    {
        var i = start;
        if (i >= end || !toks[i].Is("CREATE")) return null;
        i++;
        if (i + 1 < end && toks[i].Is("OR") && toks[i + 1].Is("REPLACE")) i += 2;
        if (i < end && toks[i].Is("CONSTRAINT")) i++;
        if (i + 1 >= end || !toks[i].Is("TRIGGER")) return null;
        i += 2; // TRIGGER name
        var updateOf = new List<int>();
        for (; i < end && !toks[i].Is("ON"); i++)
        {
            if (!toks[i].Is("UPDATE") || i + 2 >= end || !toks[i + 1].Is("OF")) continue;
            for (i += 2; i < end && toks[i].IsIdent && !toks[i].Is("ON") && !toks[i].Is("OR"); i++)
            {
                updateOf.Add(i);
                if (i + 1 >= end || toks[i + 1].Text != ",") break;
                i++;
            }
        }
        if (i + 1 >= end || !toks[i + 1].IsIdent) return null;
        var table = Chain(toks, i + 1, end);
        (int, int)? when = null;
        List<int>? function = null;
        for (var j = table[^1] + 1; j < end; j++)
        {
            if (toks[j].Is("WHEN") && j + 1 < end && toks[j + 1].Text == "(")
            {
                var depth = 0;
                var k = j + 1;
                for (; k < end; k++)
                {
                    if (toks[k].Text == "(") depth++;
                    else if (toks[k].Text == ")" && --depth == 0) break;
                }
                when = (j + 2, Math.Min(k, end));
                j = k;
            }
            else if (toks[j].Is("EXECUTE") && j + 2 < end && (toks[j + 1].Is("FUNCTION") || toks[j + 1].Is("PROCEDURE")) && toks[j + 2].IsIdent)
            {
                function = Chain(toks, j + 2, end);
                break;
            }
        }
        return new TriggerParts(updateOf, table, when, function);
    }

    /// <summary>
    /// A trigger references its table (ON), its function (EXECUTE FUNCTION), and columns of its table: the UPDATE OF
    /// list and NEW.col / OLD.col in the WHEN condition.
    /// </summary>
    void FindInTrigger(List<Tok> toks, TriggerParts p, RefTarget target, RefContext ctx, Action<Tok, RefConfidence, string?, bool> hit)
    {
        string? SchemaOf(List<int> chain) => chain.Count >= 2 ? toks[chain[^2]].Name : null;
        var tableName = toks[p.Table[^1]].Name;
        var onTarget = tableName == target.Name && Resolve(SchemaOf(p.Table), tableName, ctx) == target.Schema && !Elsewhere(toks, p.Table, ctx);
        switch (target.Kind)
        {
            case RefKind.Table or RefKind.View:
                if (onTarget) hit(toks[p.Table[^1]], RefConfidence.Exact, null, false);
                break;
            case RefKind.Function or RefKind.Procedure:
                if (p.Function is { } f && toks[f[^1]].Name == target.Name && !Elsewhere(toks, f, ctx) && Resolve(SchemaOf(f), target.Name, ctx) == target.Schema)
                    hit(toks[f[^1]], RefConfidence.Exact, null, false);
                break;
            case RefKind.Column when onTarget:
                foreach (var c in p.UpdateOf)
                    if (toks[c].Name == target.Column) hit(toks[c], RefConfidence.Exact, null, false);
                if (p.When is { } w)
                    for (var k = w.Start; k + 2 < w.End; k++)
                        if ((toks[k].Is("NEW") || toks[k].Is("OLD")) && toks[k + 1].Text == "." && toks[k + 2].IsIdent && toks[k + 2].Name == target.Column)
                            hit(toks[k + 2], RefConfidence.Exact, null, false);
                break;
        }
    }

    /// <summary>The token index of the object name in CREATE [OR REPLACE] [MATERIALIZED] VIEW/FUNCTION/PROCEDURE/TABLE name, or -1.</summary>
    static int Header(List<Tok> toks, int start, int end)
    {
        var i = start + 1;
        if (i + 1 < end && toks[i].Is("OR") && toks[i + 1].Is("REPLACE")) i += 2;
        while (i < end && (toks[i].Is("MATERIALIZED") || toks[i].Is("TEMP") || toks[i].Is("TEMPORARY") || toks[i].Is("UNLOGGED"))) i++;
        if (i >= end || !(toks[i].Is("VIEW") || toks[i].Is("FUNCTION") || toks[i].Is("PROCEDURE") || toks[i].Is("TABLE"))) return -1;
        i++;
        if (i >= end || !toks[i].IsIdent) return -1;
        var chain = Chain(toks, i, end);
        return chain[^1];
    }

    /// <summary>nextval('s.seq') / currval / setval: the sequence named inside the literal.</summary>
    RefHit? Sequence(List<Tok> toks, int i, RefTarget target, RefContext ctx)
    {
        if (i < 2 || toks[i - 1].Text != "(" || !(toks[i - 2].Is("nextval") || toks[i - 2].Is("currval") || toks[i - 2].Is("setval"))) return null;
        var t = toks[i];
        var inner = t.Text.Length >= 2 ? t.Text[1..^1] : "";
        // The last dot outside a "quoted" part (OPEN-ITEMS 2026-12-08: nextval('"a.b"') was split at the quoted dot).
        var dot = -1;
        for (var k = 0; k < inner.Length; k++)
        {
            if (inner[k] == '"')
            {
                for (k++; k < inner.Length; k++)
                    if (inner[k] == '"') { if (k + 1 < inner.Length && inner[k + 1] == '"') k++; else break; }
            }
            else if (inner[k] == '.') dot = k;
        }
        // As nextval reads its text: a "quoted" part keeps its case, an unquoted one folds (Gemini review 2026-12-08: the
        // schema was always folded, the name never).
        string Part(string p) => p.Length >= 2 && p[0] == '"' && p[^1] == '"' ? _rules.Unquote(p) : _rules.Fold(p);
        var schema = dot > 0 ? Part(inner[..dot]) : null;
        var name = Part(dot > 0 ? inner[(dot + 1)..] : inner);
        var nameAt = dot > 0 ? dot + 1 : 0;
        if (!string.Equals(name, target.Name, StringComparison.Ordinal) || Resolve(schema, name, ctx) != target.Schema) return null;
        return new RefHit(t.Offset + 1 + nameAt, (dot > 0 ? inner[(dot + 1)..] : inner).Length, RefConfidence.Exact);
    }

    // ---------------------------------------------------------------------------------------------- target at cursor

    public RefTarget? TargetAt(string text, int offset, RefContext ctx)
    {
        var toks = Flatten(text);
        var at = toks.FindIndex(t => t.IsIdent && t.Offset <= offset && offset <= t.Offset + t.Length);
        if (at < 0) return null;
        var (start, end) = Statements(toks).First(s => s.Start <= at && at < s.End);
        var scope = ScopeOf(toks, start, end);
        var first = at;
        while (first - 2 >= start && toks[first - 1].Text == "." && toks[first - 2].IsIdent) first -= 2;
        var chain = Chain(toks, first, end);
        var pos = chain.IndexOf(at);
        var call = chain[^1] + 1 < end && toks[chain[^1] + 1].Text == "(";
        var header = toks[start].Is("CREATE") ? Header(toks, start, end) : -1;
        // A part of another database's name (otherdb.public.t, otherdb.public.t.col): no object of this one (OPEN-ITEMS
        // 2026-12-09). The chain ends in an object's name (a source, a header, a call) or in a column after its table's name.
        var objectName = call || chain[^1] == header || scope.IsSourceName(chain[^1]);
        if (Elsewhere(toks, chain, objectName ? chain.Count : chain.Count - 1, ctx)) return null;
        if (chain[^1] == header && pos == chain.Count - 1)
        {
            var kind = Enumerable.Range(start, header - start).Any(k => toks[k].Is("VIEW")) ? RefKind.View
                : Enumerable.Range(start, header - start).Any(k => toks[k].Is("PROCEDURE")) ? RefKind.Procedure
                : Enumerable.Range(start, header - start).Any(k => toks[k].Is("FUNCTION")) ? RefKind.Function : RefKind.Table;
            return new RefTarget(kind, Resolve(chain.Count >= 2 ? toks[chain[^2]].Name : null, toks[at].Name, ctx), toks[at].Name);
        }
        if (scope.IsSourceName(chain[^1]))
            return pos == chain.Count - 1 && scope.ItemAt(chain[^1])?.Kind != ScopeItemKind.CteReference
                ? new RefTarget(RefKind.Table, Resolve(chain.Count >= 2 ? toks[chain[^2]].Name : null, toks[at].Name, ctx), toks[at].Name) : null;
        if (scope.Declares(at)) return null; // a column alias list or a CTE's column list
        // A type of a function's column definition list (`AS x (a app.money)`): the type (OPEN-ITEMS 2026-12-07).
        if (scope.IsDefinitionType(first) && pos == chain.Count - 1)
            return new RefTarget(RefKind.Type, Resolve(chain.Count >= 2 ? toks[chain[^2]].Name : null, toks[at].Name, ctx), toks[at].Name);
        if (call && pos == chain.Count - 1)
            return new RefTarget(RefKind.Function, Resolve(chain.Count >= 2 ? toks[chain[^2]].Name : null, toks[at].Name, ctx), toks[at].Name);
        if (pos == chain.Count - 1)
        {
            // A column: through its qualifier, or the only table of the innermost query level that has it.
            if (chain.Count >= 3) return new RefTarget(RefKind.Column, Resolve(toks[chain[^3]].Name, toks[chain[^2]].Name, ctx), toks[chain[^2]].Name, toks[at].Name);
            ScopeItem? owner;
            if (chain.Count == 1)
            {
                var owners = scope.Owners(at, Has(toks[at].Name, ctx, scope, unknownIs: false));
                owner = scope.InsertColumnListAt(at) ?? (owners.Count == 1 ? owners[0] : null); // INSERT INTO t (|col): the target's
            }
            else owner = scope.Qualifier(chain[0]);
            return owner is { Kind: ScopeItemKind.Table, Name: { } name } && !Elsewhere(toks, owner.Chain, ctx) ? new RefTarget(RefKind.Column, Resolve(owner.Schema, name, ctx), name, toks[at].Name) : null;
        }
        if (pos == chain.Count - 2 && chain.Count >= 2)
        {
            var q = toks[at].Name;
            if (chain.Count >= 3) return new RefTarget(RefKind.Table, toks[chain[^3]].Name, q);
            // name == q: not excluded.c, whose qualifier stands for the INSERT target's row, not its name.
            return scope.Qualifier(at) is { Kind: ScopeItemKind.Table, AliasIndex: < 0, Name: { } name } owner && name == q && !Elsewhere(toks, owner.Chain, ctx) ? new RefTarget(RefKind.Table, Resolve(owner.Schema, name, ctx), name) : null;
        }
        return null;
    }

    // ---------------------------------------------------------------------------------------------- local symbols

    public IReadOnlyList<(int Offset, int Length)>? LocalOccurrences(string text, int offset)
    {
        var toks = Flatten(text);
        var at = toks.FindIndex(t => t.IsIdent && t.Offset <= offset && offset <= t.Offset + t.Length);
        if (at < 0) return null;
        var name = toks[at].Name;
        var statements = Statements(toks);
        var (start, end) = statements.First(s => s.Start <= at && at < s.End);
        List<(int, int)> Spans(IEnumerable<int> idx) => idx.Distinct().OrderBy(i => i).Select(i => (toks[i].Offset, toks[i].Length)).ToList();

        // An alias or a CTE: its definition and the uses that resolve to it, by query level (an inner alias with the same
        // name is another one).
        if (ScopeOf(toks, start, end).LocalOccurrences(at) is { } local) return Spans(local);

        // PL/pgSQL variable or a parameter: declared in DECLARE … BEGIN or the header's argument list; every bare use in the text.
        if (toks[at].Body || IsParameter(toks, name))
        {
            var declared = Declared(toks).Contains(name) || IsParameter(toks, name);
            if (declared)
                return Spans(Enumerable.Range(0, toks.Count).Where(i => toks[i].IsIdent && toks[i].Name == name && (i == 0 || toks[i - 1].Text != ".") && !(i + 1 < toks.Count && toks[i + 1].Text == "(")));
        }
        return null;
    }

    static HashSet<string> Declared(List<Tok> toks)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < toks.Count; i++)
        {
            if (!toks[i].Body || !toks[i].Is("DECLARE")) continue;
            var expectName = true;
            for (var j = i + 1; j < toks.Count && !toks[j].Is("BEGIN"); j++)
            {
                if (expectName && toks[j].IsIdent) { set.Add(toks[j].Name); expectName = false; }
                if (toks[j].Text == ";") expectName = true;
            }
        }
        return set;
    }

    /// <summary>The name is an argument of the CREATE FUNCTION / PROCEDURE header.</summary>
    static bool IsParameter(List<Tok> toks, string name)
    {
        if (toks.Count < 3 || !toks[0].Is("CREATE")) return false;
        var header = Header(toks, 0, toks.Count);
        if (header < 0 || header + 1 >= toks.Count || toks[header + 1].Text != "(") return false;
        var depth = 0;
        var expectName = true;
        for (var j = header + 1; j < toks.Count; j++)
        {
            if (toks[j].Text == "(") { depth++; if (depth == 1) continue; }
            if (toks[j].Text == ")") { depth--; if (depth == 0) break; }
            if (depth == 1 && toks[j].Text == ",") { expectName = true; continue; }
            if (depth == 1 && expectName && toks[j].IsIdent)
            {
                if (toks[j].Is("IN") || toks[j].Is("OUT") || toks[j].Is("INOUT") || toks[j].Is("VARIADIC")) continue;
                if (toks[j].Name == name) return true;
                expectName = false;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------------------------------------- renames

    static bool PlainName(string s) =>
        s.Length > 0 && (char.IsAsciiLetterLower(s[0]) || s[0] == '_') && s.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '_');

    /// <summary>
    /// Keywords that PostgreSQL accepts as a column or table name but not as a function or type name (col_name_keyword):
    /// a rename quotes them as well, since one name may stand in every position.
    /// </summary>
    static readonly HashSet<string> ColumnNameKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "between", "bigint", "bit", "boolean", "char", "character", "coalesce", "dec", "decimal", "exists", "extract", "float",
        "greatest", "grouping", "inout", "int", "integer", "interval", "json", "json_array", "json_arrayagg", "json_exists",
        "json_object", "json_objectagg", "json_query", "json_scalar", "json_serialize", "json_table", "json_value", "least",
        "merge_action", "national", "nchar", "none", "normalize", "nullif", "numeric", "out", "overlay", "position", "precision",
        "real", "row", "setof", "smallint", "substring", "time", "timestamp", "treat", "trim", "values", "varchar",
        "xmlattributes", "xmlconcat", "xmlelement", "xmlexists", "xmlforest", "xmlnamespaces", "xmlparse", "xmlpi", "xmlroot",
        "xmlserialize", "xmltable",
    };

    /// <summary>A lower-case regular name that is no reserved word (USER, ORDER, SELECT …, L9) and no column-name keyword.</summary>
    static bool Bare(string s) => PlainName(s) && !PgSplitter.Reserved.Contains(s) && !ColumnNameKeywords.Contains(s);

    public string Rename(string original, string newName) =>
        !original.StartsWith('"') && Bare(newName) ? newName : "\"" + newName.Replace("\"", "\"\"") + "\"";

    public bool ServerTracked(string definition, ObjectKind kind)
    {
        // A trigger stores its table, UPDATE OF columns (attnums), WHEN tree and function by oid.
        if (kind is ObjectKind.View or ObjectKind.Trigger) return true;
        var toks = PgTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        for (var i = 0; i + 1 < toks.Count; i++)
            if (toks[i].Is("BEGIN") && toks[i + 1].Is("ATOMIC")) return true;
        return false;
    }
}
