using System.Runtime.CompilerServices;
using System.Text;
using Querithm.Contract;

namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>How a script names a table in another database of the connection (<see cref="PgCompletionRules.OtherDatabases"/>).</summary>
public enum OtherDatabaseNames
{
    /// <summary>
    /// It cannot, or what it names is in no snapshot: PostgreSQL refuses a cross-database name, Oracle has database links,
    /// SQLite and DuckDB attach files the snapshot does not list. Such a name offers nothing.
    /// </summary>
    None,
    /// <summary><c>db.t</c>: the database is the schema (MySQL / MariaDB, TiDB, ClickHouse).</summary>
    AreSchemas,
    /// <summary><c>db.schema.t</c>, and <c>db.t</c> for db.public.t where no schema db has a t (CockroachDB, measured on v26.2.13).</summary>
    BeforeSchema,
}

/// <summary>
/// The dialect facts tier-2 completion depends on (Phase D3): PostgreSQL's by default, and DuckDB's — a PG-like grammar
/// whose names keep their case but compare case-insensitively, whose dollar-quoted text is a plain string, and whose
/// statements end only at ';'. SQLite and MySQL / MariaDB (Phase D1 / D2) bring their own tokens, quotes and statement
/// boundaries. Completion runs synchronously, so the rules of one call are scoped to its thread
/// (<see cref="Use"/>); everything else in the engine is unchanged.
/// </summary>
public sealed class PgCompletionRules
{
    /// <summary>Distinguishes the document cache of each dialect (a docId can move between connections).</summary>
    public required string Id { get; init; }
    /// <summary>
    /// The grammar the statement structure reads (<see cref="Structure.StatementStructure"/>: which words open a clause, what a
    /// column reference may look like). TiDB reads MySQL's, CockroachDB PostgreSQL's with its own words.
    /// </summary>
    public Dialect Dialect { get; init; } = Dialect.Pg;
    /// <summary>How names compare once read from the text: exact after folding (PostgreSQL), or case-insensitively.</summary>
    public required StringComparer Names { get; init; }
    /// <summary>Unquoted identifiers fold to lower case (PostgreSQL); otherwise they keep the case they were typed in.</summary>
    public required bool FoldsUnquoted { get; init; }
    /// <summary>The schema unqualified names resolve to first, left out of labels.</summary>
    public required string DefaultSchema { get; init; }
    public required Func<string, bool> IsReserved { get; init; }
    /// <summary>A name that needs no quotes in this dialect.</summary>
    public required Func<string, bool> IsPlain { get; init; }
    /// <summary>Dollar-quoted text after AS / DO holds code (PL/pgSQL bodies); otherwise it is a string literal.</summary>
    public required bool DollarBodiesAreCode { get; init; }
    public required Func<string, List<PgToken>> Tokenize { get; init; }
    /// <summary>The statements of a document: its text and <see cref="Tokenize"/>'s tokens of it (MySQL's delimiter needs the text).</summary>
    public required Func<string, List<PgToken>, List<List<PgToken>>> Statements { get; init; }
    public required IReadOnlyList<string> BuiltinTypes { get; init; }
    /// <summary>The name a quoted identifier token stands for (PostgreSQL: "x" with "" doubled).</summary>
    public Func<string, string> Unquote { get; init; } = PgIdent.UnquoteDoubleQuoted;
    /// <summary>Quotes a name that is not plain.</summary>
    public Func<string, string> Delimit { get; init; } = s => "\"" + s.Replace("\"", "\"\"") + "\"";
    /// <summary>Calls take <c>name =&gt; value</c> arguments, so completion offers parameter names.</summary>
    public bool NamedArguments { get; init; } = true;
    /// <summary>
    /// Built-in functions signature help knows besides the catalog's routines (schema "", <see cref="SnapObject.ReturnType"/>
    /// holds the description, parameter names are shown as written): for an engine that stores no routines (SQLite).
    /// </summary>
    public IReadOnlyList<SnapObject> BuiltinRoutines { get; init; } = [];

    /// <summary>
    /// Completion audit Phase 1 item 6: the engine's system relations from its bundled catalog (information_schema,
    /// pg_catalog, V$ …, <c>SystemCatalog.Relations</c>): resolved like the snapshot's, listed after their schema's
    /// qualifier, and in an unqualified list only once two letters of their name are typed. Read on first use.
    /// </summary>
    public IReadOnlyList<SnapObject> SystemRelations { get; init; } = [];

    /// <summary>System schemas an unqualified name reaches (PostgreSQL pg_catalog, Oracle's public synonyms).</summary>
    public IReadOnlySet<string> UnqualifiedSystemSchemas { get; init; } = new HashSet<string>();

    /// <summary>
    /// <c>UPDATE a JOIN b … SET a.x = …, b.y = …</c> sets columns of several tables (MySQL / MariaDB), so a multi-table
    /// UPDATE's SET list offers every table's columns, qualified. Elsewhere a SET target is a column of the one target.
    /// </summary>
    public bool MultiTableUpdate { get; init; }

    /// <summary>
    /// A derived table of a FROM list sees the items before it without LATERAL (DuckDB: <c>FROM t, (SELECT t.x) s</c> and
    /// <c>JOIN (SELECT t.x …) d</c> both run). Elsewhere it sees only the enclosing query levels, never its siblings.
    /// </summary>
    public bool ImplicitLateral { get; init; }

    /// <summary>
    /// Words that may stand between INSERT / UPDATE and the target, or before INTO (MySQL / MariaDB: IGNORE, LOW_PRIORITY,
    /// DELAYED, HIGH_PRIORITY); with <see cref="OrConflictClause"/>, also SQLite's <c>OR ROLLBACK | ABORT | REPLACE | FAIL |
    /// IGNORE</c>. Empty elsewhere: a PostgreSQL table may be called <c>ignore</c>.
    /// </summary>
    public IReadOnlySet<string> DmlModifiers { get; init; } = EmptyWords;

    /// <summary>
    /// CREATE / ALTER TABLE take index elements in the column list (MySQL / MariaDB: <c>KEY ix (a)</c>, <c>INDEX</c>,
    /// <c>FULLTEXT</c>, <c>SPATIAL</c>). Elsewhere those words name ordinary columns.
    /// </summary>
    public bool InlineIndexes { get; init; }

    /// <summary>ALTER TABLE … ADD / DROP PARTITION (MySQL / MariaDB, Oracle): a partition clause, never a column.</summary>
    public bool PartitionClauses { get; init; }

    /// <summary>
    /// A temporary table lives in a schema of its own (PostgreSQL pg_temp, SQLite temp, DuckDB temp), so a qualified name
    /// never reaches it. False where it is created in the current schema or database (MySQL / MariaDB, Oracle).
    /// </summary>
    public bool TempTablesApart { get; init; } = true;

    /// <summary>
    /// A CTE's own name inside its body is the CTE without <c>WITH RECURSIVE</c> (Oracle's recursive subquery factoring;
    /// SQLite, where RECURSIVE is optional). Elsewhere (PostgreSQL, MySQL / MariaDB, DuckDB) it names the table there.
    /// </summary>
    public bool CteSelfReference { get; init; }

    /// <summary>
    /// Under <c>WITH RECURSIVE</c> a CTE may name one defined later in the same list (PostgreSQL: "WITH queries need not be
    /// ordered"); with <see cref="CteSelfReference"/> it may without the keyword (SQLite). MySQL / MariaDB, DuckDB and Oracle
    /// allow only earlier ones.
    /// </summary>
    public bool RecursiveForwardReference { get; init; }

    /// <summary>
    /// A string literal names a select-list item: <c>x AS 'n'</c> and <c>x 'n'</c> (MySQL / MariaDB, where a double-quoted
    /// name is a string too without ANSI_QUOTES; SQLite, which reads a string where only a name fits as that name).
    /// </summary>
    public bool StringAliases { get; init; }

    /// <summary>
    /// An unqualified table after REFERENCES or CREATE INDEX … ON is in the created object's schema, not on the search
    /// path (SQLite: <c>CREATE TABLE aux.c (x REFERENCES p)</c> reads aux.p).
    /// </summary>
    public bool RelatedTablesInObjectSchema { get; init; }

    /// <summary>How a script names a table in another database of the connection (completion Phase 2 C6).</summary>
    public OtherDatabaseNames OtherDatabases { get; init; }

    /// <summary>
    /// <c>schema.name.column</c> also means a table whose alias is <c>name</c> in that schema: SQLite, MySQL, Oracle (run
    /// on each engine: NestedNameTests, CompletionOnServersTests).
    /// </summary>
    public bool AliasHasSchema { get; init; }

    /// <summary>
    /// A CTE or a derived table has no database and answers to its name under any: <c>crm.orders.id</c> means the CTE orders
    /// (MySQL 8.4; TiDB's under the current database, MariaDB's under none, and the three share these rules).
    /// </summary>
    public bool QueryHasAnySchema { get; init; }

    /// <summary>
    /// A table written with fewer names answers to the longer name of one after it in the same FROM: in
    /// <c>FROM orders, crm.orders</c>, <c>crm.public.orders.id</c> is the first one's (CockroachDB 26.2).
    /// </summary>
    public bool ShorterNameAnswers { get; init; }

    /// <summary>A table or a CTE answers to its own name beside its alias (ClickHouse).</summary>
    public bool AliasedKeepsName { get; init; }

    /// <summary>
    /// A table may be read as of a time, before its alias: CockroachDB <c>AS OF SYSTEM TIME v</c>, TiDB and Oracle
    /// <c>AS OF TIMESTAMP v</c>. Elsewhere OF after AS is an alias (PostgreSQL does not reserve it).
    /// </summary>
    public bool AsOfClause { get; init; }

    /// <summary>The catalog keeps no NOT NULL for a view's columns and calls every one nullable (PostgreSQL, CockroachDB): not said.</summary>
    public bool ViewNullUnknown { get; init; }

    /// <summary>SQLite's <c>INSERT OR …</c> / <c>UPDATE OR …</c> conflict clause.</summary>
    public bool OrConflictClause { get; init; }

    /// <summary>
    /// A word that ends a FROM item instead of naming its alias, besides the words that do so in every dialect
    /// (<see cref="PgScopeBuilder.NotAlias"/>); <c>next</c> is the token after it, null at the end. The dialect's reserved
    /// words, which no bare alias can be (Oracle START / CONNECT / MINUS / OF, MySQL USE / FORCE / PARTITION / LOCK, DuckDB
    /// QUALIFY / ASOF / SEMI), and clause words that are names elsewhere (Oracle <c>SAMPLE (</c>, DuckDB <c>USING SAMPLE
    /// 10%</c>, SQLite INDEXED). None on PostgreSQL, where <c>FROM t start</c> names the alias start. One PostgreSQL list
    /// used to serve every dialect, so <c>FROM orders START WITH …</c> made START the alias and Enter inserted
    /// START.STATUS (completion audit 2026-11-25, H10).
    /// </summary>
    public Func<string, string?, bool> EndsFromItem { get; init; } = static (_, _) => false;

    /// <summary>Words that join two query operands, each a query level of its own: UNION / INTERSECT / EXCEPT, and Oracle's MINUS.</summary>
    public IReadOnlySet<string> SetOperators { get; init; } = StandardSetOperators;

    static readonly IReadOnlySet<string> EmptyWords = new HashSet<string>();

    /// <summary>UNION / INTERSECT / EXCEPT (declared before <see cref="Postgres"/>, whose initializer reads it).</summary>
    public static readonly IReadOnlySet<string> StandardSetOperators = new HashSet<string>(["UNION", "INTERSECT", "EXCEPT"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The spelling an unquoted name folds to when <see cref="FoldsUnquoted"/> (PostgreSQL: lower case; Oracle: upper case).</summary>
    public Func<string, string> Fold { get; init; } = s => s.ToLowerInvariant();

    /// <summary>
    /// Tables, views and their schemas compare exactly, whatever <see cref="Names"/> says (MySQL / MariaDB with
    /// lower_case_table_names = 0, where columns and routines still ignore case).
    /// </summary>
    public bool ExactRelationNames { get; init; }

    /// <summary>
    /// How tables, views, their schemas (MySQL databases) and the labels of FROM items compare: exactly under
    /// <see cref="ExactRelationNames"/>, else by <see cref="Names"/> (Gemini review 2026-12-08: only Find honoured it).
    /// </summary>
    public StringComparer RelationNames => ExactRelationNames ? StringComparer.Ordinal : Names;

    /// <summary>DuckDB's select list: `* EXCLUDE / REPLACE / RENAME (…)` and `COLUMNS(…)` stand for columns (PgResolver.StarColumns).</summary>
    public bool StarExpressions { get; init; }

    /// <summary>
    /// PostgreSQL's folding of an unquoted name (downcase_identifier): A–Z only. `Äpfel` stays `Äpfel` on a UTF-8 server,
    /// where ToLowerInvariant gave `äpfel`, a name the catalog does not hold (completion audit, low item).
    /// </summary>
    public static string FoldAsciiLower(string s)
    {
        var i = 0;
        while (i < s.Length && !char.IsAsciiLetterUpper(s[i])) i++;
        if (i == s.Length) return s;
        return string.Create(s.Length, s, static (span, src) =>
        {
            for (var k = 0; k < src.Length; k++) span[k] = char.IsAsciiLetterUpper(src[k]) ? (char)(src[k] | 0x20) : src[k];
        });
    }

    /// <summary>
    /// CockroachDB's reading of an unquoted name (measured on v26.2.13, completion Phase 2 C4): every letter lowered one to
    /// one, the Turkish İ and ı as i, then NFC. PostgreSQL's A–Z fold missed a table created as <c>Äpfel</c>, stored as
    /// <c>äpfel</c>. Tier 1's foldIdentifier (src/engines.ts) does the same.
    /// </summary>
    public static string FoldCockroach(string s) =>
        Ascii.IsValid(s) ? FoldAsciiLower(s) : Nfc(s.Replace('\u0130', 'i').Replace('\u0131', 'i').ToLowerInvariant());

    /// <summary>CockroachDB's reading of a "quoted" name: its case kept, normalized to NFC (measured as <see cref="FoldCockroach"/>).</summary>
    public static string UnquoteCockroach(string t) => Nfc(PgIdent.UnquoteDoubleQuoted(t));

    /// <summary>The NFC form; text that is no valid Unicode (a lone surrogate, as it can be while typed) as it is.</summary>
    static string Nfc(string s)
    {
        if (Ascii.IsValid(s)) return s;
        try { return s.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return s; }
    }

    /// <summary>
    /// Schemas whose objects an unqualified name also reaches after <see cref="DefaultSchema"/>, in order, and which are
    /// never written as a qualifier (Oracle: PUBLIC, the public synonyms). Their objects are labelled without a schema.
    /// </summary>
    public IReadOnlyList<string> SearchPath { get; init; } = [];

    /// <summary>An unterminated string literal by the dialect's own quoting (Oracle's q'[…]'), when the default check cannot tell.</summary>
    public Func<PgToken, bool>? StringOpen { get; init; }

    /// <summary>
    /// Routines a dotted call names that the snapshot holds only as display text (Oracle package subprograms): the folded
    /// name chain before the parenthesis (pkg.member, schema.pkg.member) → routines for signature help and named arguments.
    /// </summary>
    public Func<SchemaSnapshot, IReadOnlyList<string>, IReadOnlyList<SnapObject>>? MemberRoutines { get; init; }

    /// <summary>How signature help names a routine (default: schema.name, each part quoted when it needs it).</summary>
    public Func<SnapObject, string>? RoutineLabel { get; init; }

    /// <summary>A schema whose objects are written without a qualifier: the default one and <see cref="SearchPath"/>.</summary>
    /// <remarks>
    /// Compared by <see cref="Names"/>: DuckDB's rules are cached case-insensitively by schema, so after a tab's
    /// <c>USE MAIN</c> every tab's rules had DefaultSchema "MAIN", and an ordinal test qualified and demoted every table of
    /// "main" (code audit 2026-11-25, M12).
    /// </remarks>
    public bool Unqualified(string schema) => SchemaNames(schema).Equals(schema, DefaultSchema) || SearchPath.Contains(schema, SchemaNames(schema));

    /// <summary>
    /// Schemas whose name, and whose tables' names, the server reads in any case even under
    /// <see cref="ExactRelationNames"/> (MySQL: information_schema; performance_schema and sys stay case-sensitive, measured
    /// on MySQL 8.4 with lower_case_table_names = 0, review 2026-12-08).
    /// </summary>
    public IReadOnlySet<string> CaseInsensitiveSchemas { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>How a relation in <paramref name="schema"/>, and the schema itself, compare: <see cref="RelationNames"/> but for <see cref="CaseInsensitiveSchemas"/>.</summary>
    public StringComparer SchemaNames(string schema) => ExactRelationNames && !CaseInsensitiveSchemas.Contains(schema) ? StringComparer.Ordinal : Names;

    /// <summary>
    /// What the document cache keys a document by: the tokenization, not the schema (code audit 2026-11-25, L7). Rules that
    /// differ only in <see cref="DefaultSchema"/> share it, so a script switching schemas (USE, ALTER SESSION) is tokenized
    /// and held once. Must change whenever <see cref="Tokenize"/>, <see cref="Statements"/>, <see cref="Fold"/> or
    /// <see cref="Names"/> do; defaults to <see cref="Id"/>.
    /// </summary>
    public string? DocumentKey { get; init; }

    /// <summary>
    /// Lets go of what <see cref="Tokenize"/> / <see cref="Statements"/> keep per thread (Oracle's copy of the last text),
    /// called on a pool thread that built a document in the background once it is done.
    /// </summary>
    public Action? ReleaseThread { get; init; }

    /// <summary>
    /// Whether a statement of <see cref="Statements"/> is one of the script's own, not a part of one: Oracle's PL/SQL unit is
    /// cut into its body's statements, and only the unit's first one is. Null: every statement is.
    /// </summary>
    public Func<List<PgToken>, bool>? StartsUnit { get; init; }

    /// <summary>
    /// What the dialect's splitter knows where a statement of <see cref="Statements"/> starts, so that a changed document can
    /// be read again from there (§14 #5f): "" when it starts afresh, another text for a state <see cref="StatementsFrom"/>
    /// takes (MySQL: the delimiter a DELIMITER line chose), null when the text cannot be read on its own from there
    /// (inside an executable comment). Null: "" where a statement starts a unit (<see cref="StartsUnit"/>), null elsewhere.
    /// </summary>
    public Func<List<PgToken>, string?>? StartState { get; init; }

    /// <summary><see cref="Statements"/> of a part of a document that starts in a state of <see cref="StartState"/>; null where "" is the only one.</summary>
    public Func<string, List<PgToken>, string, List<List<PgToken>>>? StatementsFrom { get; init; }

    /// <summary><see cref="Tokenize"/> of such a part, where its tokens depend on the state too (MySQL: which lines are the client's); null where they do not.</summary>
    public Func<string, string, List<PgToken>>? TokenizeFrom { get; init; }

    /// <summary>
    /// Whether a document read in part — new text [from..to) read on its own, the old document's tokens kept before and after
    /// it (moved by the change) — sees the text as a whole read does, as far as a pass the dialect makes over the whole text
    /// before tokenizing goes (DuckDB: the Unicode spaces it maps to ASCII spaces, by a state machine that does not know
    /// block comments). Arguments: old text, new text, from, to (in the new text). Null: no such pass. False: read whole.
    /// </summary>
    public Func<string, string, int, int, bool>? SameInPart { get; init; }

    /// <summary>Whose lines <see cref="Tokenize"/> ends strings and comments at: a document is not read in part from the middle of one.</summary>
    public ClientSyntax Client { get; init; }

    /// <summary>
    /// The text that, anywhere after the token at an index of a list, would make it another one — else null: ClickHouse reads
    /// <c>$tag$</c> as a name only while no <c>$tag$</c> follows, and a <c>"</c> in rows as a character only while no other follows.
    /// A document read in part looks for it (§14 #5g). Null: no token depends on text past its own end (an unclosed string or
    /// comment runs to the end of the text instead).
    /// </summary>
    public Func<IReadOnlyList<PgToken>, int, string?>? ClosedBy { get; init; }

    internal readonly ConditionalWeakTable<SchemaSnapshot, PgSchema> Schemas = new();

    public string Quote(string name) => IsPlain(name) ? name : Delimit(name);

    static readonly IReadOnlyList<SnapObject> PgCatalogRoutines = Querithm.Intelligence.Catalog.CatalogList.Routines("pg");
    static readonly IReadOnlyList<SnapObject> PgCatalogRelations = Querithm.Intelligence.Catalog.CatalogList.Relations("pg");
    static readonly IReadOnlySet<string> PgUnqualified = new HashSet<string>(StringComparer.Ordinal) { "pg_catalog" };

    public static readonly PgCompletionRules Postgres = CreatePostgres("pg", "public", []);

    /// <summary>
    /// CockroachDB (Phase D6): PostgreSQL's rules with CockroachDB's statement forms kept whole (<see cref="PgSplitter"/>'s
    /// cockroach mode), so completion reads the statement Execute runs; its own document cache key.
    /// </summary>
    public static readonly PgCompletionRules Cockroach = CreatePostgres("crdb", "public", [], cockroach: true);

    /// <summary>
    /// One instance per search path a script sets (<c>SET search_path = sales, public</c>; completion audit M6), bounded
    /// like the other dialects' (audit M13): the schema is read while it is typed.
    /// </summary>
    static readonly RulesCache<string> PostgresBySearchPath = new(path =>
    {
        var parts = path.Split('\u0001');
        return CreatePostgres("pg:" + path, parts[0], parts[1..]);
    }, StringComparer.Ordinal);

    static readonly RulesCache<string> CockroachBySearchPath = new(path =>
    {
        var parts = path.Split('\u0001');
        return CreatePostgres("crdb:" + path, parts[0], parts[1..], cockroach: true);
    }, StringComparer.Ordinal);

    /// <summary>PostgreSQL's rules with <paramref name="schema"/> first on the search path, then <paramref name="rest"/>.</summary>
    public static PgCompletionRules PostgresFor(string schema, IReadOnlyList<string> rest, bool cockroach = false) =>
        rest.Count == 0 && schema == "public" ? (cockroach ? Cockroach : Postgres)
        : (cockroach ? CockroachBySearchPath : PostgresBySearchPath).Get(string.Join('\u0001', [schema, .. rest]));

    static PgCompletionRules CreatePostgres(string id, string schema, IReadOnlyList<string> rest, bool cockroach = false) => new()
    {
        Id = id, Dialect = cockroach ? Dialect.CockroachDb : Dialect.Pg, DocumentKey = cockroach ? "crdb" : "pg", Names = StringComparer.Ordinal, FoldsUnquoted = true, DefaultSchema = schema, SearchPath = rest,
        Fold = cockroach ? FoldCockroach : FoldAsciiLower, Unquote = cockroach ? UnquoteCockroach : PgIdent.UnquoteDoubleQuoted,
        // Phase 1 item 6: pg_catalog's functions (signature help) and pg_catalog / information_schema relations.
        BuiltinRoutines = PgCatalogRoutines, SystemRelations = PgCatalogRelations, UnqualifiedSystemSchemas = PgUnqualified,
        IsReserved = w => PgSplitter.Reserved.Contains(w),
        IsPlain = s => s.Length > 0 && (char.IsAsciiLetterLower(s[0]) || s[0] == '_') && s.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '$')
                       && !PgSplitter.Reserved.Contains(s),
        DollarBodiesAreCode = true, Client = ClientSyntax.Psql, Tokenize = PgTokenizer.Script, Statements = (_, tokens) => PgTokenizer.Statements(tokens, cockroach),
        // CockroachDB: a CTE sees only the ones before it, WITH RECURSIVE or not (measured on v26.2.13).
        RecursiveForwardReference = !cockroach, ViewNullUnknown = true, AsOfClause = cockroach, ShorterNameAnswers = cockroach, OtherDatabases = cockroach ? OtherDatabaseNames.BeforeSchema : OtherDatabaseNames.None,
        BuiltinTypes =
        [
            "integer", "bigint", "smallint", "numeric", "real", "double precision", "text", "varchar", "char", "boolean", "date", "time",
            "timestamp", "timestamptz", "interval", "uuid", "json", "jsonb", "bytea", "record", "inet", "money", "oid", "regclass", "xml",
        ],
    };

    [ThreadStatic] static PgCompletionRules? _current;

    /// <summary>The rules of the completion call running on this thread (PostgreSQL's outside one).</summary>
    internal static PgCompletionRules Current => _current ?? Postgres;

    /// <summary>Scopes <paramref name="rules"/> to the calls made before the returned value is disposed (same thread).</summary>
    public static IDisposable Use(PgCompletionRules rules)
    {
        var previous = _current;
        _current = rules;
        return new Restore(previous);
    }

    sealed class Restore(PgCompletionRules? previous) : IDisposable
    {
        public void Dispose() => _current = previous;
    }
}

public static class RulesCache
{
    /// <summary>How many rules (and the snapshot indexes they hold) a dialect keeps: the schemas a session's scripts switch between.</summary>
    public const int DefaultCapacity = 16;
}

/// <summary>
/// The rules of one dialect per key — the schema or database a script switches to (USE, ALTER SESSION SET CURRENT_SCHEMA)
/// or the login schema the webview sends — at most <paramref name="capacity"/>, least recently used out first. Each
/// instance indexes the snapshot it is used with (<see cref="PgCompletionRules.Schemas"/>), and the key is read while it
/// is typed: before the bound, `USE s`, `USE sa`, `USE sal` … each kept one more index for the life of the sidecar
/// (completion audit 2026-11-25, M13). The key is untrusted text.
/// </summary>
public sealed class RulesCache<TKey>(Func<TKey, PgCompletionRules> create, IEqualityComparer<TKey>? comparer = null, int capacity = RulesCache.DefaultCapacity)
    where TKey : notnull
{
    readonly Dictionary<TKey, LinkedListNode<(TKey Key, PgCompletionRules Rules)>> _map = new(comparer);
    readonly LinkedList<(TKey Key, PgCompletionRules Rules)> _order = new();
    readonly object _gate = new();

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    public PgCompletionRules Get(TKey key)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                return node.Value.Rules;
            }
            var rules = create(key); // an object initializer: no I/O, nothing that waits
            _map[key] = _order.AddFirst((key, rules));
            while (_map.Count > Math.Max(1, capacity))
            {
                var oldest = _order.Last!;
                _order.RemoveLast();
                _map.Remove(oldest.Value.Key);
            }
            return rules;
        }
    }
}
