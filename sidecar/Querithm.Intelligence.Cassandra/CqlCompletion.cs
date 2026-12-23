using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// Tier-2 completion and signature help for CQL, the basic set (S2): the words that can follow, keyspaces, tables, columns,
/// functions and types. There is one table per statement and no alias, join or subquery, so the place of the cursor in the
/// flat statement decides alone. What a key column is good for (partition key first in WHERE, only clustering columns in
/// ORDER BY, no key column in SET) is slice S6's: it changes the order in <see cref="Answer.Columns"/>, which knows the clause.
/// </summary>
internal static class CqlCompletion
{
    /// <summary>How much text after the cursor is read for the rest of its statement (the FROM after a select list).</summary>
    const int MaxTail = 20_000;

    public static CompletionItem[] Complete(CompleteParams p, ISchemaSource source, CancellationToken ct)
    {
        // As the shared engine: tier 1 then answers alone, and the host logs it.
        try { return Items(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return []; }
    }

    /// <summary><see cref="Complete"/> without its net, so a test sees what throws.</summary>
    internal static CompletionItem[] Items(CompleteParams p, ISchemaSource source, CancellationToken ct)
    {
        if (Cursor.At(p.Text ?? "", p.Offset) is not { } cursor) return [];
        var answer = new Answer(cursor, new Schemas(source, p.ProfileId, p.Database, cursor.Keyspace), ct);
        answer.Fill();
        return answer.ToArray();
    }

    /// <summary>To the host's log, through the hook every dialect on the shared engine reports to; it never throws.</summary>
    static void Report(Exception e)
    {
        try { PgTier2Completion.OnError?.Invoke(e); }
        catch (Exception) { /* a logging failure must not break typing */ }
    }

    // ------------------------------------------------------------------------------------------------ the cursor

    /// <summary>The statement around the cursor, without the word being typed.</summary>
    /// <param name="Before">Its code tokens before that word.</param>
    /// <param name="After">Those after it; their offsets count from the cursor, so only their text is of use.</param>
    /// <param name="Keyspace">The last <c>USE</c> before the statement, which may not have run yet; null without one.</param>
    /// <param name="Batch">The cursor is in a BEGIN BATCH that has no APPLY BATCH before it.</param>
    internal sealed record Cursor(List<PgToken> Before, List<PgToken> After, string? Keyspace, bool Batch)
    {
        /// <summary>
        /// Null where nothing can be offered: in a string, a comment, a number or a bind marker's name. With
        /// <paramref name="call"/> (signature help) only a string or a comment: <c>f(1|</c> is still inside the call.
        /// </summary>
        public static Cursor? At(string text, int offset, bool call = false)
        {
            offset = Math.Clamp(offset, 0, text.Length);
            var head = CqlTokenizer.Tokenize(text[..offset]);
            var quoted = false;
            var typing = default(PgToken);
            if (head.Count > 0)
            {
                typing = head[^1];
                if ((typing.Kind is PgTokenKind.Number && !call) || (typing.Kind == PgTokenKind.Comment && (typing.Text[1] != '*' || CqlTokenizer.IsUnclosed(typing)))) return null;
                if (typing.Kind is PgTokenKind.String or PgTokenKind.DollarString && CqlTokenizer.IsUnclosed(typing)) return null;
                quoted = typing.Kind == PgTokenKind.QuotedIdent && CqlTokenizer.IsUnclosed(typing);
                if (quoted || typing.Kind == PgTokenKind.Word) head.RemoveAt(head.Count - 1);
            }
            var parts = CqlScript.Split(head);
            var current = parts.Count > 0 && !parts[^1].Closed ? parts[^1] : null;
            string? keyspace = null;
            foreach (var part in parts)
                if (part != current && part.Code[0].Is("USE") && CqlStatement.Read(part.Code).Object is { } used) keyspace = used.Name.Name;
            var before = current == null ? [] : SinceLineStart(CqlScript.LastStatement(current));
            // `= :na|`: the name of a marker is the user's own.
            if (!call && before.Count > 0 && before[^1].Text == ":")
            {
                var named = before.Append(new PgToken(PgTokenKind.Word, before[^1].Offset + 1, 1, before[^1].Line, "x")).ToList();
                if (CqlMarkers.Find(named) is { Count: > 0 } markers && markers[^1].Offset == before[^1].Offset) return null;
            }
            return new Cursor(before, Rest(text, offset, quoted), keyspace, current is { Batch: true });
        }

        /// <summary>The words a statement starts with, where one at the start of a line begins the next statement although the ';' is missing.</summary>
        static readonly HashSet<string> Starts = new(
            ["SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "CREATE", "ALTER", "DROP", "USE", "GRANT", "REVOKE", "LIST", "DESCRIBE", "DESC", "BEGIN", "APPLY"], StringComparer.OrdinalIgnoreCase);

        /// <summary>LIST and DESC are plain words too (a column, ORDER BY a DESC), and ALTER TABLE t has DROP and ALTER of its own: these start nothing here.</summary>
        static bool StartsLine(PgToken t, int previousLine, PgToken previous) =>
            t.Kind == PgTokenKind.Word && t.Line > previousLine && Starts.Contains(t.Text) && !t.Is("LIST") && !t.Is("DESC") && !t.Is("ALTER") && !t.Is("DROP") && !previous.Is("AS") && !previous.Is("GRANT") && !previous.Is("REVOKE") && previous.Text != ",";

        static List<PgToken> SinceLineStart(IReadOnlyList<PgToken> code)
        {
            var from = 0;
            for (var i = 1; i < code.Count; i++)
                if (StartsLine(code[i], code[i - 1].Line, code[i - 1])) from = i;
            return code.Skip(from).ToList();
        }

        static List<PgToken> Rest(string text, int offset, bool quoted)
        {
            // The rest of the word the cursor is in belongs to it, and a closing quote the editor added.
            while (offset < text.Length && (char.IsAsciiLetterOrDigit(text[offset]) || text[offset] == '_')) offset++;
            if (quoted && offset < text.Length && text[offset] == '"') offset++;
            var rest = new List<PgToken>();
            var previous = default(PgToken) with { Line = 1, Text = "" };
            foreach (var t in CqlTokenizer.Tokenize(text.Substring(offset, Math.Min(MaxTail, text.Length - offset))))
            {
                if (t.IsTrivia) continue;
                if (t is { Kind: PgTokenKind.Punct, Text: ";" } || t.Is("APPLY") || StartsLine(t, previous.Line, previous)) break;
                rest.Add(previous = t);
            }
            return rest;
        }
    }

    // ------------------------------------------------------------------------------------------------ the schema

    /// <summary>The cached keyspaces of the connection. A failing or missing snapshot only makes the answer smaller.</summary>
    sealed class Schemas(ISchemaSource source, string? profileId, string? database, string? used)
    {
        /// <summary>The keyspace an unqualified name is looked up in; null when the tab has none.</summary>
        public string? Current { get; } = used ?? database;

        public IReadOnlyList<string> Keyspaces() => Try(() => source.Databases(profileId)) ?? [];

        public SchemaSnapshot? Of(string? keyspace)
        {
            if (keyspace == null) return null;
            // A name typed in the text is asked for only when it is a keyspace: the cache would keep an entry for any other.
            return keyspace == database || Keyspaces().Contains(keyspace, StringComparer.Ordinal) ? Try(() => source.Get(profileId, keyspace)) : null;
        }

        public IEnumerable<SnapObject> Objects(string? keyspace) =>
            Of(keyspace) is { } s ? s.Objects.Where(o => o.Schema == keyspace) : [];

        /// <summary>The server's version, from any keyspace of the connection that was read.</summary>
        public string? Version => (Of(Current) ?? Try(() => source.Get(profileId, database)))?.ServerVersion;

        static T? Try<T>(Func<T?> read) where T : class
        {
            try { return read(); }
            catch (Exception e) when (e is not OperationCanceledException) { Report(e); return null; }
        }
    }

    // ------------------------------------------------------------------------------------------------ the answer

    sealed class Answer
    {
        readonly Dictionary<(CompletionKind, string), CompletionItem> _items = [];
        readonly Schemas _schemas;
        readonly CancellationToken _ct;
        readonly bool _batch;
        /// <summary>The tokens before the cursor, without a qualifier.</summary>
        readonly List<PgToken> _b;
        /// <summary>The same read as a statement, and with what follows the cursor.</summary>
        readonly CqlStatement _head, _whole;
        /// <summary>The keyspace typed before a '.', or null. Only what it holds is listed then.</summary>
        readonly string? _qualifier;

        public Answer(Cursor cursor, Schemas schemas, CancellationToken ct)
        {
            (_schemas, _ct, _batch) = (schemas, ct, cursor.Batch);
            _whole = CqlStatement.Read([.. cursor.Before, .. cursor.After]);
            _b = cursor.Before;
            if (_b.Count > 1 && _b[^1].Text == "." && CqlKeywords.IsName(_b[^2]))
            {
                _qualifier = CqlTokenizer.NameOf(_b[^2]);
                _b = _b.GetRange(0, _b.Count - 2);
                // FROM shop.| — the reader took the keyspace for the table.
                _whole = CqlStatement.Read([.. _b, .. cursor.After]);
            }
            _head = CqlStatement.Read(_b);
        }

        public CompletionItem[] ToArray() => [.. _items.Values];

        // ---- what is offered ----

        void Add(string label, CompletionKind kind, string? detail, string sort, string? insert = null, string? doc = null, bool pk = false) =>
            _items.TryAdd((kind, label), new CompletionItem
            {
                Label = label, Kind = kind, Detail = detail, SortText = sort + label, InsertText = insert == label ? null : insert, Documentation = doc, Pk = pk ? true : null,
            });

        /// <summary>
        /// Words that can follow, in the order the grammar has them. ALLOW FILTERING sorts behind everything: it makes every
        /// node read the whole table, so it is never the first thing to reach for.
        /// </summary>
        void Keywords(params string[] words)
        {
            if (_qualifier != null) return;
            foreach (var w in words)
                if (w == "ALLOW FILTERING") Add(w, CompletionKind.Keyword, null, "9", doc: "The server reads every row of the table and throws away those that do not match. It can be very slow on a large table.");
                else Add(w, CompletionKind.Keyword, null, "5" + (char)('a' + Math.Min(25, _items.Count)));
        }

        void Keyspaces()
        {
            if (_qualifier != null) return;
            foreach (var k in _schemas.Keyspaces()) Add(k, CompletionKind.Schema, "keyspace", "2", CqlKeywords.Name(k));
        }

        void Objects(Func<SnapObject, bool> which, string sort, Func<string, string>? write = null)
        {
            var seen = 0;
            foreach (var o in _schemas.Objects(_qualifier ?? _schemas.Current))
            {
                if ((++seen & 255) == 0) _ct.ThrowIfCancellationRequested();
                if (!which(o)) continue;
                var kind = o.Kind switch { ObjectKind.View => CompletionKind.View, ObjectKind.Type => CompletionKind.Type, ObjectKind.Func => CompletionKind.Func, _ => CompletionKind.Table };
                Add(o.Name, kind, o.Note ?? (o.Kind == ObjectKind.Func ? Shown(o) : o.Kind.ToString().ToLowerInvariant()), sort, (write ?? CqlKeywords.Name)(o.Name), o.Comment);
            }
        }

        /// <summary>Tables and, where they can be read, views; and the keyspaces to name one of another keyspace.</summary>
        void Tables(bool views = false)
        {
            Objects(o => o.Kind == ObjectKind.Table || (views && o.Kind == ObjectKind.View), "1");
            Keyspaces();
        }

        /// <summary>
        /// The columns of the statement's table, in the table's order. <paramref name="listed"/>: those already written are
        /// left out. S6 orders them by <paramref name="clause"/> and key role.
        /// </summary>
        void Columns(CqlClause clause, bool listed = false)
        {
            if (_qualifier != null || _whole.Table is not { } name) return;
            var keyspace = name.Keyspace?.Name ?? _schemas.Current;
            if (_schemas.Objects(keyspace).FirstOrDefault(o => o.Name == name.Name.Name && o.Kind is ObjectKind.Table or ObjectKind.View) is not { Columns: { } columns } table) return;
            var written = listed ? _whole.Columns.Where(c => c.Clause == clause).Select(c => c.Name.Name).ToHashSet(StringComparer.Ordinal) : [];
            foreach (var c in columns.Where(c => !written.Contains(c.Name)))
                Add(c.Name, CompletionKind.Column, ColumnDetail.Text(c.Type, c.Nullable, c.Pk, table.Name), $"0{Math.Min(c.Ordinal, 9999):D4}", CqlKeywords.Name(c.Name), c.Comment, c.Pk);
        }

        /// <summary>Functions only a select list can hold: aggregates, and what is known about a stored value.</summary>
        static readonly HashSet<string> SelectionOnly = new(["count", "min", "max", "sum", "avg", "ttl", "writetime", "maxwritetime"], StringComparer.Ordinal);

        void Functions(bool selection)
        {
            // Native functions belong to the keyspace system, and need no name before them.
            if (_qualifier is null or "system")
                foreach (var f in CqlBuiltins.For(_schemas.Version))
                    if (!CqlBuiltins.IsDeprecated(f) && (selection || !SelectionOnly.Contains(f.Name))) Add(f.Name, CompletionKind.Func, Shown(f), "3", doc: f.ReturnType);
            Objects(o => o.Kind == ObjectKind.Func, "3");
        }

        void Types()
        {
            if (_qualifier == null)
                foreach (var t in CqlKeywords.Types)
                    if (t != "vector" || CqlBuiltins.HasVectors(_schemas.Version)) Add(t, CompletionKind.Type, null, "0");
            Objects(o => o.Kind == ObjectKind.Type, "1", CqlKeywords.TypeName);
        }

        void Values()
        {
            Functions(selection: false);
            Keywords("NULL", "TRUE", "FALSE");
        }

        // ---- where the cursor is ----

        PgToken Prev => _b.Count > 0 ? _b[^1] : default;
        bool After(string word) => _b.Count > 0 && _b[^1].Is(word);
        bool AfterP(string punct) => _b.Count > 0 && _b[^1].Kind == PgTokenKind.Punct && _b[^1].Text == punct;

        /// <summary>The last token is an operator or an opening bracket or comma: a value or a name comes next.</summary>
        bool Expects => _b.Count > 0 && (Prev.Kind == PgTokenKind.Operator || AfterP("(") || AfterP(",") || AfterP("[") || AfterP("{") || AfterP(":") || AfterP(".."));

        /// <summary>The last bracket before the cursor that is still open, from <paramref name="from"/> on; -1 without one.</summary>
        int OpenBracket(int from = 0)
        {
            var depth = 0;
            for (var i = _b.Count - 1; i >= from; i--)
            {
                if (_b[i].Kind != PgTokenKind.Punct) continue;
                if (_b[i].Text is ")" or "]" or "}") depth++;
                else if (_b[i].Text is "(" or "[" or "{" && depth-- == 0) return i;
            }
            return -1;
        }

        public void Fill()
        {
            if (_b.Count == 0)
            {
                if (_batch) Keywords("INSERT INTO", "UPDATE", "DELETE", "USING TIMESTAMP", "APPLY BATCH");
                else Keywords("SELECT", "INSERT INTO", "UPDATE", "DELETE", "USE", "DESCRIBE", "BEGIN BATCH", "CREATE", "ALTER", "DROP", "TRUNCATE", "GRANT", "REVOKE", "LIST");
                return;
            }
            var clause = _head.ClauseAt(_b.Count);
            switch (_head.Verb)
            {
                case "SELECT": Select(clause); break;
                case "INSERT": Insert(clause); break;
                case "UPDATE": Update(clause); break;
                case "DELETE": Delete(clause); break;
                case "TRUNCATE":
                    if (After("TRUNCATE")) Keywords("TABLE");
                    if (_b.Count == 1 || (_b.Count == 2 && CqlStatement.ObjectTypeOf(Prev) == "TABLE")) Tables();
                    break;
                case "USE":
                    if (_b.Count == 1) Keyspaces();
                    break;
                case "BEGIN":
                    if (After("BEGIN")) Keywords("BATCH", "UNLOGGED BATCH", "COUNTER BATCH");
                    else if (After("UNLOGGED") || After("COUNTER")) Keywords("BATCH");
                    break;
                case "APPLY": // of a batch, as is a USING that starts (CqlScript.LastStatement)
                    if (After("APPLY")) Keywords("BATCH");
                    break;
                case "USING":
                    if (After("USING")) Keywords("TIMESTAMP");
                    break;
                case "CREATE": Create(); break;
                case "ALTER": Alter(); break;
                case "DROP": Drop(); break;
                case "DESCRIBE": Describe(); break;
                case "GRANT" or "REVOKE": Grant(); break;
                case "LIST":
                    if (After("LIST")) Keywords("ROLES", "USERS", "ALL PERMISSIONS");
                    break;
            }
        }

        void Select(CqlClause clause)
        {
            string[] rest = ["GROUP BY", "ORDER BY", "PER PARTITION LIMIT", "LIMIT", "ALLOW FILTERING"];
            switch (clause)
            {
                case CqlClause.Selection:
                    if (After("AS"))
                    {
                        // CAST(x AS int); any other AS gives a name of the user's own.
                        if (OpenBracket() is var open and > 0 && _b[open - 1].Is("CAST")) Types();
                    }
                    else if (After("SELECT") || After("DISTINCT") || (After("JSON") && _b.Count == 2) || (Expects && !AllColumns()))
                    {
                        Columns(clause);
                        Functions(selection: true);
                        if (After("SELECT")) Keywords("DISTINCT", "JSON");
                    }
                    else if (OpenBracket() < 0) Keywords("FROM", "AS");
                    else if (_b[Math.Max(0, OpenBracket() - 1)].Is("CAST")) Keywords("AS");
                    break;
                case CqlClause.Table:
                    if (After("FROM")) Tables(views: true);
                    else Keywords(["WHERE", .. rest]);
                    break;
                case CqlClause.Where:
                    Where(clause, ["AND", .. rest]);
                    break;
                case CqlClause.GroupBy:
                    if (After("GROUP")) Keywords("BY");
                    else if (After("BY") || AfterP(",")) { Columns(clause, listed: true); Functions(selection: false); }
                    else if (OpenBracket() < 0) Keywords(rest[1..]);
                    break;
                case CqlClause.OrderBy:
                    if (After("ORDER")) Keywords("BY");
                    else if (After("BY") || AfterP(",")) Columns(clause, listed: true);
                    else if (After("ASC") || After("DESC")) Keywords(rest[2..]);
                    else if (OpenBracket() < 0) Keywords(["ASC", "DESC", .. rest[2..]]);
                    break;
                case CqlClause.Limit:
                    if (After("PER")) Keywords("PARTITION LIMIT");
                    else if (After("PARTITION")) Keywords("LIMIT");
                    else if (!After("LIMIT")) Keywords(_b[_head.Clauses[^1].From].Is("PER") ? ["LIMIT", "ALLOW FILTERING"] : ["ALLOW FILTERING"]);
                    break;
                case CqlClause.Filtering:
                    if (After("ALLOW")) Keywords("FILTERING");
                    break;
            }
        }

        /// <summary>The '*' before the cursor is the one of <c>SELECT *</c> or <c>count(*</c>, not a multiplication.</summary>
        bool AllColumns() => Prev.Text == "*" && (_b.Count < 2 || _b[^2].Is("SELECT") || _b[^2].Is("DISTINCT") || _b[^2].Text is "(" or ",");

        void Insert(CqlClause clause)
        {
            switch (clause)
            {
                case CqlClause.Head:
                    if (After("INSERT")) Keywords("INTO");
                    break;
                case CqlClause.Table:
                    if (After("INTO")) Tables();
                    else Keywords("JSON");
                    break;
                case CqlClause.InsertColumns:
                    if (AfterP("(") || AfterP(",")) Columns(clause, listed: true);
                    else if (AfterP(")")) Keywords("VALUES");
                    break;
                case CqlClause.Values:
                    if (OpenBracket() >= 0) { if (Expects) Values(); }
                    else if (!After("VALUES") && !After("JSON")) Keywords("IF NOT EXISTS", "USING TTL", "USING TIMESTAMP");
                    break;
                case CqlClause.Conditions:
                    if (After("IF")) Keywords("NOT EXISTS");
                    else if (After("NOT")) Keywords("EXISTS");
                    else if (After("EXISTS")) Keywords("USING TTL", "USING TIMESTAMP");
                    break;
                case CqlClause.Using:
                    Using();
                    break;
            }
        }

        void Update(CqlClause clause)
        {
            switch (clause)
            {
                case CqlClause.Table:
                    if (After("UPDATE")) Tables();
                    else Keywords("SET", "USING TTL", "USING TIMESTAMP");
                    break;
                case CqlClause.Using:
                    Using("SET");
                    break;
                case CqlClause.Set:
                    var bracket = OpenBracket(_head.Clauses[^1].From);
                    if (After("SET") || (AfterP(",") && bracket < 0)) Columns(clause);
                    else if (Expects)
                    {
                        // c = c + 1, l = l + ['x']: a counter and a collection change by their own value.
                        if (bracket < 0) Columns(clause);
                        Values();
                    }
                    else if (bracket < 0) Keywords("WHERE");
                    break;
                case CqlClause.Where:
                    Where(clause, ["AND", "IF", "IF EXISTS"]);
                    break;
                case CqlClause.Conditions:
                    Conditions();
                    break;
            }
        }

        void Delete(CqlClause clause)
        {
            switch (clause)
            {
                case CqlClause.Selection:
                    if (After("DELETE")) { Keywords("FROM"); Columns(clause); }
                    else if (AfterP(",")) Columns(clause);
                    else if (AfterP("[")) Values();
                    else if (OpenBracket() < 0) Keywords("FROM");
                    break;
                case CqlClause.Table:
                    if (After("FROM")) Tables();
                    else Keywords("WHERE", "USING TIMESTAMP");
                    break;
                case CqlClause.Using: // a DELETE takes no TTL
                    if (After("USING")) Keywords("TIMESTAMP");
                    else if (!After("TIMESTAMP")) Keywords("WHERE");
                    break;
                case CqlClause.Where:
                    Where(clause, ["AND", "IF", "IF EXISTS"]);
                    break;
                case CqlClause.Conditions:
                    Conditions();
                    break;
            }
        }

        void Using(params string[] after)
        {
            if (After("USING") || After("AND")) Keywords("TTL", "TIMESTAMP");
            else if (!After("TTL") && !After("TIMESTAMP")) Keywords(["AND", .. after]);
        }

        void Conditions()
        {
            if (After("IF")) Keywords("EXISTS");
            if (!After("EXISTS")) Where(CqlClause.Conditions, ["AND"]);
        }

        /// <summary>One condition of a WHERE or an IF: a column, then what compares it, then a value, then what may follow.</summary>
        void Where(CqlClause clause, string[] after)
        {
            var from = _b.Count;
            while (from > 0 && !_b[from - 1].Is("AND") && !_b[from - 1].Is("WHERE") && !_b[from - 1].Is("IF")) from--;
            var r = CqlStatement.Relations(_b, from, _b.Count).Last();
            var bracket = OpenBracket(from);
            if (r.Operator == null)
            {
                if (_b.Count == from || AfterP("(") || AfterP(","))
                {
                    Columns(clause);
                    if (clause == CqlClause.Where && _qualifier == null && _b.Count == from) Add("token", CompletionKind.Func, "token(partition key columns…)", "3");
                }
                else if (AfterP("[")) Values();
                else if (bracket < 0) Keywords(_head.Verb == "SELECT" ? ["IN", "CONTAINS", "CONTAINS KEY", "LIKE", "IS NOT NULL"] : ["IN"]);
            }
            else if (After("IS")) Keywords("NOT NULL");
            else if (After("NOT")) Keywords(r.Operator == "IS" ? "NULL" : "IN");
            else if (r.OperatorAt == _b.Count - 1 || Expects || (After("KEY") && r.OperatorAt == _b.Count - 2)) Values();
            else if (bracket < 0) Keywords(after);
        }

        // ---- CREATE, ALTER, DROP, DESCRIBE, GRANT ----

        void Create()
        {
            // CREATE MATERIALIZED VIEW v AS SELECT …: the rest is that SELECT.
            var select = _b.FindIndex(t => t.Is("SELECT"));
            if (_head.ObjectType == "VIEW" && select >= 0)
            {
                var inner = new Answer(new Cursor(_b.GetRange(select, _b.Count - select), [], null, false), _schemas, _ct, _whole.Query ?? _whole, _qualifier);
                inner.Fill();
                foreach (var i in inner._items) _items.TryAdd(i.Key, i.Value);
                return;
            }
            if (After("CREATE")) Keywords("TABLE", "KEYSPACE", "INDEX", "CUSTOM INDEX", "MATERIALIZED VIEW", "TYPE", "FUNCTION", "AGGREGATE", "OR REPLACE FUNCTION", "OR REPLACE AGGREGATE", "ROLE", "USER", "TRIGGER");
            else if (After("OR")) Keywords("REPLACE FUNCTION", "REPLACE AGGREGATE");
            else if (After("REPLACE")) Keywords("FUNCTION", "AGGREGATE");
            else if (After("CUSTOM")) Keywords("INDEX");
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.ObjectType != null && _head.Object == null && CqlStatement.ObjectTypeOf(Prev) != null) Keywords("IF NOT EXISTS");
            else if (_head.ObjectType is "INDEX" or "TRIGGER")
            {
                if (After("ON")) Tables();
                else if (_head.ObjectType == "INDEX" && _head.Table != null && (AfterP("(") || AfterP(","))) Columns(CqlClause.Head);
                else if (_head.Table == null && _head.Object != null) Keywords("ON");
                else if (_head is { ObjectType: "INDEX", Table: not null } && AfterP(")")) Keywords("USING");
            }
            else if (_head.ObjectType == "VIEW" && After("AS")) Keywords("SELECT");
            else if (_head is { ObjectType: "VIEW", Object: not null }) Keywords("AS SELECT");
            else if (TypePlace()) Types();
            else if (_head.ObjectType == "TABLE" && OpenBracket() >= 0 && !Expects) Keywords("PRIMARY KEY", "STATIC");
            else if (_head.ObjectType == "TABLE" && AfterP(")") && OpenBracket() < 0) Keywords("WITH", "WITH CLUSTERING ORDER BY");
            else if (_head is { ObjectType: "KEYSPACE", Object: not null } && _b.Count - 1 == LastOfName()) Keywords("WITH REPLICATION =");
        }

        /// <summary>The place of the last token of the name the statement defines.</summary>
        int LastOfName() => _b.FindLastIndex(t => t.Offset == _head.Object!.Value.Name.Offset);

        /// <summary>
        /// A type comes next: inside <c>list&lt;</c> … <c>&gt;</c>, after RETURNS or STYPE, after the name of a column, field or argument
        /// in the definition's own list, and after the name in ADD name.
        /// </summary>
        bool TypePlace()
        {
            if (After("RETURNS") || After("STYPE")) return true;
            var angle = 0;
            for (var i = _b.Count - 1; i >= 0 && _b[i].Text is not ("(" or ")" or "{" or "}" or "="); i--)
            {
                if (_b[i].Text == ">") angle++;
                else if (_b[i].Text == "<" && angle-- == 0) return Prev.Text is "<" or ",";
            }
            if (_b.Count < 2 || !CqlKeywords.IsName(Prev)) return false;
            var before = _b[^2];
            if (_head.Verb == "ALTER") return before.Is("ADD") || (before.Text == "," && Action() == "ADD");
            var open = OpenBracket();
            return open > 0 && OpenBrackets() == 1 && (before.Text == "," || _b.Count - 2 == open) && _head.ObjectType is "TABLE" or "TYPE" or "FUNCTION";
        }

        int OpenBrackets()
        {
            var n = 0;
            foreach (var t in _b)
                if (t.Kind == PgTokenKind.Punct) n += t.Text switch { "(" or "[" or "{" => 1, ")" or "]" or "}" => -1, _ => 0 };
            return n;
        }

        /// <summary>ADD, DROP, RENAME …: the word after the name in an ALTER.</summary>
        string? Action()
        {
            var at = LastOfName() + 1;
            return at < _b.Count ? _b[at].Text.ToUpperInvariant() : null;
        }

        void Alter()
        {
            if (After("ALTER") && _b.Count == 1) Keywords("TABLE", "KEYSPACE", "TYPE", "MATERIALIZED VIEW", "ROLE", "USER");
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.Object == null) Named();
            else if (_b.Count - 1 == LastOfName())
                Keywords(_head.ObjectType switch
                {
                    "TABLE" => ["ADD", "DROP", "RENAME", "WITH"],
                    "TYPE" => ["ADD", "RENAME"],
                    _ => ["WITH"],
                });
            else if (TypePlace()) Types();
            else if (_head.ObjectType == "TABLE" && (After("DROP") || After("RENAME") || (AfterP(",") && Action() is "DROP"))) Columns(CqlClause.Head);
        }

        void Drop()
        {
            if (After("DROP")) Keywords("TABLE", "KEYSPACE", "INDEX", "MATERIALIZED VIEW", "TYPE", "FUNCTION", "AGGREGATE", "ROLE", "USER", "TRIGGER");
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.Object == null) Named();
            else if (_head.ObjectType == "TRIGGER" && After("ON")) Tables();
        }

        void Describe()
        {
            if (_b.Count == 1)
            {
                Tables(views: true);
                Keywords("TABLE", "TABLES", "KEYSPACE", "KEYSPACES", "TYPE", "TYPES", "MATERIALIZED VIEW", "INDEX", "FUNCTION", "FUNCTIONS", "AGGREGATE", "AGGREGATES", "SCHEMA", "FULL SCHEMA", "CLUSTER");
            }
            else if (After("MATERIALIZED")) Keywords("VIEW");
            else if (_head.Object == null) Named();
        }

        /// <summary>After an object type (and IF EXISTS): the names of that type.</summary>
        void Named()
        {
            var type = CqlStatement.ObjectTypeOf(Prev);
            if (type == null && !After("EXISTS")) return;
            if (type != null && _head.Verb != "DESCRIBE") Keywords("IF EXISTS");
            switch (_head.ObjectType)
            {
                case "KEYSPACE":
                    Keyspaces();
                    return;
                case "TABLE":
                    Tables();
                    return;
                case "VIEW":
                    Objects(o => o.Kind == ObjectKind.View, "1");
                    break;
                case "TYPE":
                    Objects(o => o.Kind == ObjectKind.Type, "1", CqlKeywords.TypeName);
                    break;
                case "FUNCTION" or "AGGREGATE":
                    Objects(o => o.Kind == ObjectKind.Func, "1");
                    break;
                case "INDEX":
                    foreach (var i in _schemas.Objects(_qualifier ?? _schemas.Current).Where(o => o.Indexes != null).SelectMany(o => o.Indexes!.Where(i => !i.IsPrimary).Select(i => (Index: i, Table: o.Name))))
                        Add(i.Index.Name, CompletionKind.Index, "index of " + i.Table, "1", CqlKeywords.Name(i.Index.Name));
                    break;
                default:
                    return; // roles and users are not in the snapshot
            }
            Keyspaces();
        }

        void Grant()
        {
            if (_b.Count == 1) Keywords("SELECT", "MODIFY", "ALL PERMISSIONS", "CREATE", "ALTER", "DROP", "AUTHORIZE", "DESCRIBE", "EXECUTE");
            else if (After("ON"))
            {
                Tables();
                Keywords("TABLE", "KEYSPACE", "ALL KEYSPACES", "ROLE", "ALL ROLES", "FUNCTION", "ALL FUNCTIONS");
            }
            else if (_head.Object == null && CqlStatement.ObjectTypeOf(Prev) is { } type)
            {
                if (type == "KEYSPACE") Keyspaces();
                else if (type == "TABLE") Tables();
                else if (type == "FUNCTION") Objects(o => o.Kind == ObjectKind.Func, "1");
            }
            else if (!_b.Exists(t => t.Is("ON"))) Keywords("ON");
            else if (!After("TO") && !After("FROM") && !_b.Skip(1).Any(t => t.Is("TO") || t.Is("FROM"))) Keywords(_head.Verb == "GRANT" ? "TO" : "FROM");
        }

        /// <summary>The query of a CREATE MATERIALIZED VIEW: its own tokens before the cursor, the whole one as already read.</summary>
        Answer(Cursor cursor, Schemas schemas, CancellationToken ct, CqlStatement whole, string? qualifier)
        {
            (_schemas, _ct, _batch, _b, _whole, _qualifier) = (schemas, ct, false, cursor.Before, whole, qualifier);
            _head = CqlStatement.Read(_b);
        }
    }

    /// <summary><c>f(a int, b text)</c>; a native function's parameters are written as its documentation has them.</summary>
    static string Shown(SnapObject f) => $"{f.Name}({string.Join(", ", ParamsOf(f))})";

    static IEnumerable<string> ParamsOf(SnapObject f) => (f.Params ?? []).OrderBy(x => x.Ordinal).Select(x => $"{x.Name} {x.Type}".Trim());

    // ------------------------------------------------------------------------------------------------ signature help

    public static SignatureHelp Signature(SignatureParams p, ISchemaSource source, CancellationToken ct)
    {
        try { return Call(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { Report(e); return new SignatureHelp { Signatures = [] }; }
    }

    /// <summary><see cref="Signature"/> without its net.</summary>
    internal static SignatureHelp Call(SignatureParams p, ISchemaSource source, CancellationToken ct)
    {
        var none = new SignatureHelp { Signatures = [] };
        if (Cursor.At(p.Text ?? "", p.Offset, call: true) is not { } cursor) return none;
        var schemas = new Schemas(source, p.ProfileId, p.Database, cursor.Keyspace);
        var b = cursor.Before;
        var depth = 0;
        var argument = 0;
        // Outward from the cursor: the innermost call of a function that is known.
        for (var i = b.Count - 1; i > 0; i--)
        {
            ct.ThrowIfCancellationRequested();
            if (b[i].Kind != PgTokenKind.Punct) continue;
            if (b[i].Text is ")" or "]" or "}") depth++;
            else if (b[i].Text == "," && depth == 0) argument++;
            else if (b[i].Text is "(" or "[" or "{")
            {
                if (depth > 0) { depth--; continue; }
                if (b[i].Text == "(" && Called(b, i, schemas) is { Count: > 0 } found)
                {
                    var best = found.FindIndex(f => (f.Params?.Length ?? 0) > argument);
                    return new SignatureHelp
                    {
                        Signatures = found.Select(f => new SignatureInfo
                        {
                            Label = Shown(f), Parameters = ParamsOf(f).Select(x => new ParameterInfo { Label = x }).ToArray(),
                            Documentation = f.Schema.Length > 0 ? f.ReturnType is { } r ? "returns " + r : null : f.Comment is { } note ? $"{f.ReturnType}. {note}" : f.ReturnType,
                        }).ToArray(),
                        ActiveSignature = Math.Max(0, best), ActiveParameter = argument,
                    };
                }
                argument = 0;
            }
        }
        return none;
    }

    /// <summary>Every overload of the function whose '(' stands at <paramref name="open"/>; empty when the name before it is none.</summary>
    static List<SnapObject> Called(List<PgToken> b, int open, Schemas schemas)
    {
        var name = b[open - 1];
        if (!CqlKeywords.IsName(name) && !name.Is("TOKEN")) return [];
        var keyspace = open > 2 && b[open - 2].Text == "." && CqlKeywords.IsName(b[open - 3]) ? CqlTokenizer.NameOf(b[open - 3]) : null;
        var called = CqlTokenizer.NameOf(name);
        // Native names match in any case unless they are quoted: the server keeps them in lower case.
        var native = keyspace is null or "system"
            ? CqlBuiltins.For(schemas.Version).Where(f => name.Kind == PgTokenKind.QuotedIdent ? f.Name == called : f.Name.Equals(called, StringComparison.OrdinalIgnoreCase)) : [];
        return [.. native, .. schemas.Objects(keyspace ?? schemas.Current).Where(o => o.Kind == ObjectKind.Func && o.Name == called)];
    }
}
