using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// Tier-2 completion and signature help for MySQL / MariaDB (Phase D2): PostgreSQL's token-scoped engine on
/// <see cref="MySqlTokenizer"/> tokens and <see cref="MySqlSplitter"/> statements (DELIMITER-aware), under MySQL's rules —
/// names compare case-insensitively and keep their case, backticks quote them (double quotes too under ANSI_QUOTES), the
/// default schema is the database the last USE before the cursor chose (else the session's), calls take no named
/// arguments. Signature help comes from the stored routines in the snapshot.
/// </summary>
public static class MySqlCompletion
{
    static bool Plain(string s) =>
        s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] is '_' or '$') && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$') && !MySqlKeywords.IsReserved(s);

    /// <summary>A quoted name, also while it is still being typed (no closing quote yet).</summary>
    static string Unquote(string t)
    {
        if (t.Length == 0) return t;
        var q = t[0];
        var inner = t.Length >= 2 && t[^1] == q ? t[1..^1] : t[1..];
        return inner.Replace(new string(q, 2), q.ToString());
    }

    internal static PgToken ToPg(MySqlToken t) => new(t.Kind switch
    {
        MySqlTokenKind.Word => PgTokenKind.Word, MySqlTokenKind.QuotedIdent => PgTokenKind.QuotedIdent, MySqlTokenKind.String => PgTokenKind.String,
        MySqlTokenKind.Number => PgTokenKind.Number, MySqlTokenKind.Operator => PgTokenKind.Operator, MySqlTokenKind.Punct => PgTokenKind.Punct,
        MySqlTokenKind.Comment or MySqlTokenKind.Hint => PgTokenKind.Comment, MySqlTokenKind.Param or MySqlTokenKind.Variable => PgTokenKind.Param,
        _ => PgTokenKind.Whitespace,
    }, t.Offset, t.Length, t.Line, t.Text);

    /// <summary>
    /// The statements the mysql client would send, each ending in a ';' token where its delimiter (';' or the one a
    /// DELIMITER line chose) stood: the engine starts a new statement after it. DELIMITER lines belong to none.
    /// </summary>
    static List<List<PgToken>> Statements(string text, MySqlLexMode mode, string delimiter = "")
    {
        var result = new List<List<PgToken>>();
        foreach (var st in MySqlSplitter.Split(text, mode, delimiter.Length == 0 ? ";" : delimiter))
        {
            var list = Tier2Cancellation.Map(st.Tokens, ToPg);
            if (st.InComment || st.Delimiter != ";") list = new Started(list, st.InComment ? null : st.Delimiter);
            var end = st.Tokens.Count > 0 ? st.Tokens[^1].Offset + st.Tokens[^1].Length : st.End;
            if (end < text.Length) list.Add(new PgToken(PgTokenKind.Punct, end, 1, 0, ";"));
            result.Add(list);
        }
        return result;
    }

    /// <summary>
    /// A statement that does not start as the first one of a script does: after a DELIMITER line, or inside an executable
    /// comment an earlier statement opened (<c>/*!50000 SELECT 1; SELECT 2; */</c>), where a part of the script cannot be
    /// read on its own (<see cref="PgCompletionRules.StartState"/>, §14 #5f).
    /// </summary>
    sealed class Started(List<PgToken> tokens, string? delimiter) : List<PgToken>(tokens)
    {
        public string? Delimiter => delimiter;
    }

    /// <summary>INSERT / UPDATE / REPLACE modifiers before the target or INTO (reserved words in MySQL and MariaDB).</summary>
    static readonly HashSet<string> Modifiers = new(["IGNORE", "LOW_PRIORITY", "DELAYED", "HIGH_PRIORITY"], StringComparer.OrdinalIgnoreCase);

    /// <summary>One instance per lexer mode and database, bounded (audit M13): a USE typed in the script grows a letter at a time.</summary>
    static readonly RulesCache<(MySqlLexMode, string, bool)> Cache = new(Create);

    internal static int CachedRules => Cache.Count;

    /// <summary>Rules with <paramref name="database"/> as the default schema (one instance each: it caches its snapshot index).</summary>
    /// <param name="exactNames">lower_case_table_names = 0: table and database names compare case-sensitively.</param>
    public static PgCompletionRules RulesFor(MySqlLexMode mode, string database, bool exactNames = false) => Cache.Get((mode, database, exactNames));

    static readonly IReadOnlyList<Contract.SnapObject> CatalogRelations = Querithm.Intelligence.Catalog.CatalogList.Relations("mysql");

    /// <summary>The one database the server reads in any case under lower_case_table_names = 0.</summary>
    static readonly IReadOnlySet<string> InformationSchema = new HashSet<string>(["information_schema"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Every fact the lexer reads text by: a document's tokens are kept per key, so a tab moved to a server that reads the
    /// same text otherwise (TiDB's <c>/*T! … */</c> is code, a comment to MySQL) is read again.
    /// </summary>
    static string LexKey(MySqlLexMode m) =>
        $"mysql:{(m.AnsiQuotes ? "ansi" : "std")}{(m.NoBackslashEscapes ? ":nbe" : "")}{(m.TiDb ? ":tidb" : "")}{(m.MariaDb ? ":maria" : "")}{(m.CodeUpTo == int.MaxValue ? "" : $":{m.CodeUpTo}")}";

    static PgCompletionRules Create((MySqlLexMode, string, bool) k) => new()
    {
        Id = $"{LexKey(k.Item1)}{(k.Item3 ? ":cs" : "")}:{k.Item2}",
        Dialect = Contract.Dialect.MySql, ExactRelationNames = k.Item3, CaseInsensitiveSchemas = InformationSchema,
        DocumentKey = LexKey(k.Item1),
        Names = StringComparer.OrdinalIgnoreCase, FoldsUnquoted = false, DefaultSchema = k.Item2,
        IsReserved = MySqlKeywords.IsReserved, IsPlain = Plain, DollarBodiesAreCode = false,
        Client = ClientSyntax.MySql, Tokenize = s => Tier2Cancellation.Map(MySqlTokenizer.Tokenize(s, k.Item1), ToPg), Statements = (text, _) => Statements(text, k.Item1),
        StartState = static st => st is Started s ? s.Delimiter : "", StatementsFrom = (text, _, delimiter) => Statements(text, k.Item1, delimiter),
        TokenizeFrom = (s, delimiter) => Tier2Cancellation.Map(MySqlTokenizer.Tokenize(s, k.Item1, delimiter), ToPg),
        Unquote = Unquote, Delimit = MySqlTokenizer.Quote, NamedArguments = false, MultiTableUpdate = true, DmlModifiers = Modifiers,
        StringAliases = true, OtherDatabases = OtherDatabaseNames.AreSchemas, AliasHasSchema = true, QueryHasAnySchema = true, AsOfClause = true, // TiDB's stale read; OF is reserved on MySQL
        // Phase 1 item 6: built-in functions (signature help) and information_schema / performance_schema / sys relations.
        BuiltinRoutines = MySqlBuiltins.All, SystemRelations = CatalogRelations,
        // A reserved word after a FROM item starts a clause, never the alias: USE / FORCE / IGNORE INDEX, PARTITION (p0),
        // LOCK IN SHARE MODE (audit H10).
        EndsFromItem = static (word, _) => MySqlKeywords.IsReserved(word),
        // The types CAST(x AS …) and CONVERT(x, …) take.
        BuiltinTypes = ["BINARY", "CHAR", "DATE", "DATETIME", "DECIMAL", "DOUBLE", "FLOAT", "JSON", "NCHAR", "REAL", "SIGNED", "TIME", "UNSIGNED", "YEAR"],
        InlineIndexes = true, PartitionClauses = true, TempTablesApart = false,
    };

    /// <summary>
    /// The database the last <c>USE db</c> that ends before <paramref name="offset"/> chose, or null; the document's USE
    /// statements are found once per statement (<see cref="DocumentStatements"/>).
    /// </summary>
    /// <remarks>
    /// Read from the document completion reads next, with <paramref name="sessionDatabase"/>'s rules (one tokenization for
    /// both, read in part as it changes: §14 #5f); this scan used to lex and split the whole text again on every keystroke.
    /// </remarks>
    public static string? DatabaseAt(string? docId, string text, int offset, MySqlLexMode mode, string? sessionDatabase = null) =>
        DatabaseAt(DocumentStatements.Scan(RulesFor(mode, sessionDatabase ?? ""), text, docId, offset, "use", UseSwitch), offset);

    static string? DatabaseAt(IReadOnlyList<(int End, string Database)> switches, int offset)
    {
        string? database = null;
        foreach (var (end, db) in switches)
        {
            if (end >= offset) break;
            database = db;
        }
        return database;
    }

    /// <summary>A <c>USE db</c>: where it ends (its delimiter excluded) and the database it chose; null for any other statement.</summary>
    static (int End, string Database)? UseSwitch(List<PgToken> st, bool startsUnit)
    {
        var first = st.FindIndex(t => !t.IsTrivia);
        if (first < 0 || !st[first].Is("USE")) return null;
        // The ';' Statements adds where the delimiter stood is not part of the statement.
        var code = st.Where(t => !t.IsTrivia).ToList();
        if (code.Count > 0 && code[^1] is { Kind: PgTokenKind.Punct, Text: ";" } && code[^1].Line == 0) code.RemoveAt(code.Count - 1);
        if (code.Count != 2 || code[1].Kind is not (PgTokenKind.Word or PgTokenKind.QuotedIdent)) return null;
        return (code[1].Offset + code[1].Length, code[1].Kind == PgTokenKind.QuotedIdent ? Unquote(code[1].Text) : code[1].Text);
    }
}
