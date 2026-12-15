using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// References to a table, view, routine or column on <see cref="MySqlTokenizer"/> tokens (Phase D2), stored-program bodies
/// included: table references after FROM / JOIN / UPDATE / INSERT [INTO] / REPLACE [INTO] / TABLE with their aliases per
/// statement, qualified and unqualified columns, calls (CALL p(), f(…)), and a trigger's table with NEW.col / OLD.col.
/// Strings and comments are never matched. A bare table name resolves to the definition's own database (the context's
/// default); table names compare exactly, column names case-insensitively, as the server does. Inside a stored program an
/// unqualified name may be a local variable or parameter, so such column hits are only "possible"; PREPARE … FROM marks
/// dynamic SQL.
/// </summary>
/// <param name="mode">How text is lexed; TiDB's (Phase D7) reads its <c>/*T! … */</c> comments as the code the server runs.</param>
public sealed partial class MySqlReferenceFinder(MySqlLexMode? mode = null) : IReferenceFinder
{
    static readonly StringComparer Cols = StringComparer.OrdinalIgnoreCase;

    readonly record struct Tok(MySqlTokenKind Kind, int Offset, int Length, string Text, bool Body)
    {
        public bool IsIdent => Kind is MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent;
        public string Name => Kind == MySqlTokenKind.QuotedIdent && Text.Length >= 2 ? Text[1..^1].Replace("``", "`") : Text;
        public bool Is(string word) => Kind == MySqlTokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Non-trivia tokens; those after the first BEGIN of a CREATE PROCEDURE / FUNCTION / TRIGGER are a stored-program body.</summary>
    List<Tok> Flatten(string text)
    {
        // Straight from the tokenizer's list, without a filtered copy and LINQ over it (Phase 2 slice 1a: paid back to keep
        // the scoped search as cheap as the flat one, measured on 550 views).
        var raw = MySqlTokenizer.Tokenize(text, mode);
        var code = 0;
        var create = false;
        var routine = false;
        foreach (var t in raw)
        {
            if (t.IsTrivia) continue;
            if (code == 0) create = t.Is("CREATE");
            if (code < 12 && (t.Is("PROCEDURE") || t.Is("FUNCTION") || t.Is("TRIGGER"))) routine = true;
            code++;
        }
        var program = code > 1 && create && routine;
        var body = false;
        var list = new List<Tok>(code);
        foreach (var t in raw)
        {
            if (t.IsTrivia) continue;
            if (program && !body && (t.Is("BEGIN") || t.Is("RETURN"))) body = true;
            list.Add(new Tok(t.Kind, t.Offset, t.Length, t.Text, body));
        }
        return list;
    }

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

    static readonly HashSet<string> NotAlias = new([
        "where", "join", "inner", "left", "right", "cross", "straight_join", "natural", "on", "using", "group", "order", "having", "limit", "union",
        "except", "intersect", "set", "values", "value", "window", "for", "lock", "and", "or", "select", "from", "as", "with", "into", "partition",
        "use", "ignore", "force", "key", "index", "then", "else", "end", "when", "is", "not", "null", "like", "in", "between", "outer", "lateral",
        "do", "default", "returning", "duplicate", "low_priority", "high_priority", "delayed", "quick",
    ], StringComparer.OrdinalIgnoreCase);

    static List<int> Chain(List<Tok> toks, int i, int end)
    {
        var parts = new List<int> { i };
        while (parts[^1] + 2 < end && toks[parts[^1] + 1].Text == "." && toks[parts[^1] + 2].IsIdent) parts.Add(parts[^1] + 2);
        return parts;
    }

    static readonly Func<Tok, PgToken> ToPg = static t => MySqlCompletion.ToPg(new MySqlToken(t.Kind, t.Offset, t.Length, 0, t.Text));

    /// <summary>The completion engine's MySQL facts (DML modifiers, multi-table UPDATE, clause words); its database is not read here.</summary>
    static readonly PgCompletionRules Rules = MySqlCompletion.RulesFor(MySqlLexMode.Default, "");

    /// <summary>
    /// The statement's FROM items, targets and CTEs by query level (completion audit Phase 2, slice 1a), plus the targets
    /// that are no FROM items: <c>INSERT t</c> / <c>REPLACE t</c> without INTO, DDL's <c>TABLE t</c>, <c>REFERENCES t (a)</c>
    /// (owning only its column list), and the names a multi-table <c>DELETE a, b FROM …</c> deletes from, which refer to
    /// FROM items (OPEN-ITEMS 2026-12-06). Aliases compare case-insensitively, table names exactly, as the server does.
    /// </summary>
    static StatementScope ScopeOf(List<Tok> toks, int start, int end)
    {
        var scope = StatementScope.Read(toks, ToPg, start, end, Rules, i => toks[i].Name, Cols, StringComparer.Ordinal);
        if (DeleteVerb(toks, start, end) is var verb && verb >= 0)
        {
            var j = verb + 1;
            while (j < end && (toks[j].Is("LOW_PRIORITY") || toks[j].Is("QUICK") || toks[j].Is("IGNORE"))) j++;
            // DELETE a[.*], b[.*] FROM … (DELETE FROM … USING names its targets after FROM, where they are FROM items).
            while (j < end && toks[j].IsIdent && !toks[j].Is("FROM"))
            {
                var name = Chain(toks, j, end)[^1];
                scope.AddReference(name);
                j = name + 1;
                // a.* is one operator token ('.' and '*' run together), a. * two (review 2026-12-07).
                if (j < end && toks[j].Text == ".*") j++;
                else if (j + 1 < end && toks[j].Text == "." && toks[j + 1].Text == "*") j += 2;
                if (j < end && toks[j].Text == ",") j++;
                else break;
            }
        }
        for (var i = start; i + 1 < end; i++)
        {
            var t = toks[i];
            if (t.Is("REFERENCES"))
            {
                if (toks[i + 1].IsIdent && !(toks[i + 1].Kind == MySqlTokenKind.Word && NotAlias.Contains(toks[i + 1].Text)))
                    scope.AddTarget(Chain(toks, i + 1, end)[^1], insertTarget: true);
                continue;
            }
            var insert = (t.Is("INSERT") || t.Is("REPLACE")) && i == start;
            if (!insert && !t.Is("TABLE")) continue;
            var j = i + 1;
            while (j < end && (toks[j].Is("LOW_PRIORITY") || toks[j].Is("IGNORE") || toks[j].Is("DELAYED") || toks[j].Is("HIGH_PRIORITY"))) j++;
            if (t.Is("TABLE")) while (j < end && (toks[j].Is("IF") || toks[j].Is("EXISTS") || toks[j].Is("NOT"))) j++;
            if (j >= end || !toks[j].IsIdent || (toks[j].Kind == MySqlTokenKind.Word && NotAlias.Contains(toks[j].Text))) continue;
            scope.AddTarget(Chain(toks, j, end)[^1], insertTarget: insert);
        }
        return scope;
    }

    /// <summary>The statement's DELETE: its first token, or the first word after a WITH list (<c>WITH w AS (…) DELETE a FROM …</c>); -1 when it is no DELETE.</summary>
    static int DeleteVerb(List<Tok> toks, int start, int end)
    {
        if (toks[start].Is("DELETE")) return start;
        if (!toks[start].Is("WITH"))
        {
            // A stored program's statement after BEGIN, a label or a control word (CREATE PROCEDURE p() BEGIN DELETE a FROM t a …,
            // IF x THEN DELETE a FROM …): the first statement of a body shares its ';'-split piece with the header (OPEN-ITEMS
            // 2026-12-07: the multi-table form there read its targets as tables).
            for (var i = start + 1; i < end; i++)
                if (toks[i].Body && toks[i].Is("DELETE")
                    && (toks[i - 1].Is("BEGIN") || toks[i - 1].Is("THEN") || toks[i - 1].Is("ELSE") || toks[i - 1].Is("DO") || toks[i - 1].Is("LOOP")
                        || toks[i - 1].Is("REPEAT") || toks[i - 1].Text == ":"))
                    return i;
            return -1;
        }
        var depth = 0;
        for (var i = start + 1; i < end; i++)
        {
            if (toks[i].Text == "(") depth++;
            else if (toks[i].Text == ")") depth--;
            else if (depth == 0 && (toks[i].Is("DELETE") || toks[i].Is("SELECT") || toks[i].Is("UPDATE") || toks[i].Is("INSERT") || toks[i].Is("REPLACE") || toks[i].Is("TABLE")))
                return toks[i].Is("DELETE") ? i : -1;
        }
        return -1;
    }

    /// <summary>Whether an item may have <paramref name="column"/>: a table by the snapshot (null when it is not there), a derived table, CTE or function by the column names it declares or selects.</summary>
    static Func<ScopeItem, bool?> Has(string column, RefContext ctx, StatementScope scope, bool unknownIs = true) => item => item.Kind switch
    {
        ScopeItemKind.Table => ctx.Columns(Resolve(item.Schema, ctx), item.Name!)?.Contains(column, Cols) ?? (unknownIs ? null : false),
        _ => scope.Projects(item, column, Cols) ?? (unknownIs ? null : false),
    };

    static string Resolve(string? schema, RefContext ctx) => schema ?? ctx.DefaultSchema;

    // ---------------------------------------------------------------------------------------------- find

    /// <summary>
    /// PREPARE … FROM within its first four tokens: the text builds dynamic SQL. A loop: the LINQ form (an iterator and a
    /// tuple per token) was 13 % of Find on 550 views (dotnet-trace, review 2026-12-06).
    /// </summary>
    static bool PreparesFrom(List<Tok> toks)
    {
        for (var i = 0; i + 2 < toks.Count; i++)
        {
            if (!toks[i].Is("PREPARE")) continue;
            for (var k = i; k < Math.Min(i + 4, toks.Count); k++)
                if (toks[k].Is("FROM")) return true;
        }
        return false;
    }

    public RefScan Find(string text, RefTarget target, RefContext ctx)
    {
        var toks = Flatten(text);
        var hits = new Dictionary<int, RefHit>();
        void Hit(Tok t, RefConfidence c, string? reason = null, bool definition = false) => hits.TryAdd(t.Offset, new RefHit(t.Offset, t.Length, c, reason, definition));
        bool IsTable(ScopeItem r) => r.Kind == ScopeItemKind.Table && r.Name == target.Name && Resolve(r.Schema, ctx) == target.Schema;
        var dynamic = PreparesFrom(toks);

        if (Trigger(toks) is { } trig) FindInTrigger(toks, trig, target, ctx, Hit);
        foreach (var (start, end) in Statements(toks))
        {
            // Read only for a statement that names the target (most do not: a search reads every cached module).
            StatementScope? scope = null;
            StatementScope Scope() => scope ??= ScopeOf(toks, start, end);
            var objectWord = toks[start].Is("CREATE") ? Header(toks, start, end) : -1;
            for (var i = start; i < end; i++)
            {
                var t = toks[i];
                if (!t.IsIdent || (i > start && toks[i - 1].Text == ".")) continue;
                var chain = Chain(toks, i, end);
                var last = toks[chain[^1]];
                var call = chain[^1] + 1 < end && toks[chain[^1] + 1].Text == "(";
                switch (target.Kind)
                {
                    case RefKind.Table or RefKind.View:
                        if (last.Name != target.Name && !(chain.Count >= 2 && toks[chain[^2]].Name == target.Name)) break;
                        if (Scope().IsItemReference(chain[^1]))
                        {
                            // DELETE t FROM t …: the bare name is the unaliased FROM item it names.
                            if (Scope().Qualifier(chain[^1]) is { AliasIndex: < 0 } d && IsTable(d)) Hit(last, RefConfidence.Exact);
                        }
                        else if (Scope().IsSourceName(chain[^1]) || chain[^1] == objectWord)
                        {
                            if (Scope().ItemAt(chain[^1]) is { Kind: ScopeItemKind.CteReference }) break; // a CTE, not the table
                            var schema = chain.Count >= 2 ? toks[chain[^2]].Name : null;
                            if (last.Name == target.Name && Resolve(schema, ctx) == target.Schema) Hit(last, RefConfidence.Exact, null, chain[^1] == objectWord);
                        }
                        else if (chain.Count >= 2)
                        {
                            // A table name used as a column qualifier: t.col / db.t.col.
                            var tq = toks[chain[^2]];
                            if (tq.Name != target.Name) break;
                            if (chain.Count >= 3 ? toks[chain[^3]].Name == target.Schema : Scope().Qualifier(chain[^2]) is { AliasIndex: < 0 } q && IsTable(q)) Hit(tq, RefConfidence.Exact);
                        }
                        break;
                    case RefKind.Function or RefKind.Procedure:
                        if ((call || chain[^1] == objectWord) && Cols.Equals(last.Name, target.Name)) // routine names are case-insensitive
                        {
                            var schema = chain.Count >= 2 ? toks[chain[^2]].Name : null;
                            if (Resolve(schema, ctx) == target.Schema) Hit(last, RefConfidence.Exact, null, chain[^1] == objectWord);
                        }
                        break;
                    case RefKind.Column:
                        if (!Cols.Equals(last.Name, target.Column) || call || Scope().IsSourceName(chain[^1]) || Scope().Declares(chain[^1]) || Scope().IsItemReference(chain[^1])) break;
                        if (chain.Count == 1)
                        {
                            if (i > start && toks[i - 1].Is("AS")) break; // an output alias
                            if (Scope().InsertColumnListAt(i) is { } insertTable)
                            {
                                if (IsTable(insertTable)) Hit(last, RefConfidence.Exact);
                                break;
                            }
                            // lonelyTarget: UPDATE t SET col = … belongs to the updated table even when the snapshot lacks the column.
                            if (Scope().Unqualified(i, target.Column!, IsTable, Has(target.Column!, ctx, Scope()), lonelyTarget: true) is not var (confidence, reason)) break;
                            if (t.Body) Hit(last, RefConfidence.Possible, "stored program: an unqualified name may also be a local variable or parameter");
                            else Hit(last, confidence, reason);
                        }
                        else if (chain.Count == 2)
                        {
                            if (toks[chain[0]].Is("NEW") || toks[chain[0]].Is("OLD")) break; // the trigger's own rows (FindInTrigger)
                            if (Scope().Qualified(chain[0], IsTable).Hit is var (confidence, reason)) Hit(last, confidence, reason);
                        }
                        else if (toks[chain[^2]].Name == target.Name && toks[chain[^3]].Name == target.Schema) Hit(last, RefConfidence.Exact);
                        break;
                }
                i = chain[^1];
            }
        }
        return new RefScan(hits.Values.OrderBy(h => h.Offset).ToList(), dynamic);
    }

    /// <summary>CREATE [DEFINER = …] TRIGGER [IF NOT EXISTS] name {BEFORE|AFTER} event ON table FOR EACH ROW …: the table's chain.</summary>
    static List<int>? Trigger(List<Tok> toks)
    {
        if (toks.Count < 6 || !toks[0].Is("CREATE")) return null;
        var t = toks.FindIndex(x => x.Is("TRIGGER"));
        if (t < 0 || t > 12) return null;
        var on = toks.FindIndex(t, x => x.Is("ON"));
        if (on < 0 || on + 1 >= toks.Count || !toks[on + 1].IsIdent) return null;
        return Chain(toks, on + 1, toks.Count);
    }

    static void FindInTrigger(List<Tok> toks, List<int> table, RefTarget target, RefContext ctx, Action<Tok, RefConfidence, string?, bool> hit)
    {
        var name = toks[table[^1]].Name;
        var onTarget = name == target.Name && Resolve(table.Count >= 2 ? toks[table[^2]].Name : null, ctx) == target.Schema;
        if (!onTarget) return;
        if (target.Kind is RefKind.Table or RefKind.View) hit(toks[table[^1]], RefConfidence.Exact, null, false);
        if (target.Kind != RefKind.Column) return;
        for (var k = 0; k + 2 < toks.Count; k++)
            if ((toks[k].Is("NEW") || toks[k].Is("OLD")) && toks[k + 1].Text == "." && toks[k + 2].IsIdent && Cols.Equals(toks[k + 2].Name, target.Column))
                hit(toks[k + 2], RefConfidence.Exact, null, false);
    }

    /// <summary>The object name in CREATE [OR REPLACE] [ALGORITHM=…] [DEFINER=…] [SQL SECURITY …] VIEW / FUNCTION / PROCEDURE / TABLE name, or -1.</summary>
    static int Header(List<Tok> toks, int start, int end)
    {
        for (var i = start + 1; i < Math.Min(end, start + 16); i++)
        {
            if (!(toks[i].Is("VIEW") || toks[i].Is("FUNCTION") || toks[i].Is("PROCEDURE") || toks[i].Is("TABLE"))) continue;
            var j = i + 1;
            while (j < end && (toks[j].Is("IF") || toks[j].Is("NOT") || toks[j].Is("EXISTS"))) j++;
            return j < end && toks[j].IsIdent ? Chain(toks, j, end)[^1] : -1;
        }
        return -1;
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
        string Schema() => Resolve(chain.Count >= 2 ? toks[chain[^2]].Name : null, ctx);
        var header = toks[start].Is("CREATE") ? Header(toks, start, end) : -1;
        if (chain[^1] == header && pos == chain.Count - 1)
        {
            var words = Enumerable.Range(start, header - start).Select(k => toks[k]).ToList();
            var kind = words.Any(w => w.Is("VIEW")) ? RefKind.View : words.Any(w => w.Is("PROCEDURE")) ? RefKind.Procedure : words.Any(w => w.Is("FUNCTION")) ? RefKind.Function : RefKind.Table;
            return new RefTarget(kind, Schema(), toks[at].Name);
        }
        if (scope.IsSourceName(chain[^1]))
            return pos == chain.Count - 1 && scope.ItemAt(chain[^1])?.Kind != ScopeItemKind.CteReference ? new RefTarget(RefKind.Table, Schema(), toks[at].Name) : null;
        if (scope.IsItemReference(chain[^1]))
            return pos == chain.Count - 1 && scope.Qualifier(chain[^1]) is { Kind: ScopeItemKind.Table, AliasIndex: < 0, Name: { } deleted } d
                ? new RefTarget(RefKind.Table, Resolve(d.Schema, ctx), deleted) : null;
        if (scope.Declares(at)) return null; // a column alias list or a CTE's column list
        if (call && pos == chain.Count - 1)
            return new RefTarget(start + 1 < end && toks[start].Is("CALL") && at <= start + 3 ? RefKind.Procedure : RefKind.Function, Schema(), toks[at].Name);
        if (pos == chain.Count - 1)
        {
            string? schema, table;
            if (chain.Count >= 3) (schema, table) = (toks[chain[^3]].Name, toks[chain[^2]].Name);
            else
            {
                ScopeItem? owner;
                if (chain.Count == 1)
                {
                    var owners = scope.Owners(at, Has(toks[at].Name, ctx, scope, unknownIs: false));
                    owner = scope.InsertColumnListAt(at) ?? (owners.Count == 1 ? owners[0] : null); // INSERT INTO t (|col): the target's
                }
                else owner = scope.Qualifier(chain[0]);
                if (owner is not { Kind: ScopeItemKind.Table, Name: { } name }) return null;
                (schema, table) = (owner.Schema, name);
            }
            var cols = ctx.Columns(Resolve(schema, ctx), table);
            var column = cols?.FirstOrDefault(c => Cols.Equals(c, toks[at].Name)) ?? toks[at].Name; // the declared spelling
            return new RefTarget(RefKind.Column, Resolve(schema, ctx), table, column);
        }
        if (pos == chain.Count - 2 && chain.Count >= 2)
        {
            var q = toks[at].Name;
            if (chain.Count >= 3) return new RefTarget(RefKind.Table, toks[chain[^3]].Name, q);
            return scope.Qualifier(at) is { Kind: ScopeItemKind.Table, AliasIndex: < 0, Name: { } name } owner ? new RefTarget(RefKind.Table, Resolve(owner.Schema, ctx), name) : null;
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
        var (start, end) = Statements(toks).First(s => s.Start <= at && at < s.End);
        List<(int, int)> Spans(IEnumerable<int> idx) => idx.Distinct().OrderBy(i => i).Select(i => (toks[i].Offset, toks[i].Length)).ToList();
        bool Same(string a) => Cols.Equals(a, name); // aliases and variables are case-insensitive

        // An alias or a CTE: its definition and the uses that resolve to it, by query level.
        if (ScopeOf(toks, start, end).LocalOccurrences(at) is { } local) return Spans(local);

        // A stored program's DECLAREd variable or its parameter: every bare use in the text.
        if (toks[at].Body || IsParameter(toks, name))
        {
            if (Declared(toks).Contains(name) || IsParameter(toks, name))
                return Spans(Enumerable.Range(0, toks.Count).Where(i => toks[i].IsIdent && Same(toks[i].Name) && (i == 0 || toks[i - 1].Text != ".") && !(i + 1 < toks.Count && toks[i + 1].Text == "(")));
        }
        return null;
    }

    static HashSet<string> Declared(List<Tok> toks)
    {
        var set = new HashSet<string>(Cols);
        for (var i = 0; i + 1 < toks.Count; i++)
        {
            if (!toks[i].Body || !toks[i].Is("DECLARE")) continue;
            // DECLARE a, b INT; — not DECLARE c CURSOR / CONTINUE HANDLER (still names, harmless) …
            for (var j = i + 1; j < toks.Count && toks[j].IsIdent; j += 2)
            {
                set.Add(toks[j].Name);
                if (j + 1 >= toks.Count || toks[j + 1].Text != ",") break;
            }
        }
        return set;
    }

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
                if (toks[j].Is("IN") || toks[j].Is("OUT") || toks[j].Is("INOUT")) continue;
                if (Cols.Equals(toks[j].Name, name)) return true;
                expectName = false;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------------------------------------- renames

    static bool PlainName(string s) => s.Length > 0 && !char.IsAsciiDigit(s[0]) && s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '$');

    public string Rename(string original, string newName) =>
        !original.StartsWith('`') && PlainName(newName) && !MySqlKeywords.IsReserved(newName) ? newName : MySqlTokenizer.Quote(newName);

    /// <summary>MySQL / MariaDB store definitions as text: no view, routine or trigger follows a rename by itself.</summary>
    public bool ServerTracked(string definition, ObjectKind kind) => false;
}
