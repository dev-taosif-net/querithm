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
    static List<List<PgToken>> Statements(string text, MySqlLexMode mode)
    {
        var result = new List<List<PgToken>>();
        foreach (var st in MySqlSplitter.Split(text, mode))
        {
            var list = Tier2Cancellation.Map(st.Tokens, ToPg);
            var end = st.Tokens.Count > 0 ? st.Tokens[^1].Offset + st.Tokens[^1].Length : st.End;
            if (end < text.Length) list.Add(new PgToken(PgTokenKind.Punct, end, 1, 0, ";"));
            result.Add(list);
        }
        return result;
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

    static PgCompletionRules Create((MySqlLexMode, string, bool) k) => new()
    {
        Id = $"mysql:{(k.Item1.AnsiQuotes ? "ansi" : "std")}{(k.Item1.NoBackslashEscapes ? ":nbe" : "")}{(k.Item3 ? ":cs" : "")}:{k.Item2}",
        ExactRelationNames = k.Item3, CaseInsensitiveSchemas = InformationSchema,
        DocumentKey = $"mysql:{(k.Item1.AnsiQuotes ? "ansi" : "std")}{(k.Item1.NoBackslashEscapes ? ":nbe" : "")}",
        Names = StringComparer.OrdinalIgnoreCase, FoldsUnquoted = false, DefaultSchema = k.Item2,
        IsReserved = MySqlKeywords.IsReserved, IsPlain = Plain, DollarBodiesAreCode = false,
        Tokenize = s => Tier2Cancellation.Map(MySqlTokenizer.Tokenize(s, k.Item1), ToPg), Statements = (text, _) => Statements(text, k.Item1),
        Unquote = Unquote, Delimit = MySqlTokenizer.Quote, NamedArguments = false, MultiTableUpdate = true, DmlModifiers = Modifiers,
        StringAliases = true, OtherDatabases = OtherDatabaseNames.AreSchemas, AliasHasSchema = true,
        // Phase 1 item 6: built-in functions (signature help) and information_schema / performance_schema / sys relations.
        BuiltinRoutines = MySqlBuiltins.All, SystemRelations = CatalogRelations,
        // A reserved word after a FROM item starts a clause, never the alias: USE / FORCE / IGNORE INDEX, PARTITION (p0),
        // LOCK IN SHARE MODE (audit H10).
        EndsFromItem = static (word, _) => MySqlKeywords.IsReserved(word),
        // The types CAST(x AS …) and CONVERT(x, …) take.
        BuiltinTypes = ["BINARY", "CHAR", "DATE", "DATETIME", "DECIMAL", "DOUBLE", "FLOAT", "JSON", "NCHAR", "REAL", "SIGNED", "TIME", "UNSIGNED", "YEAR"],
        CarriesState = CarriesState, InlineIndexes = true, PartitionClauses = true, TempTablesApart = false,
    };

    /// <summary>
    /// A DELIMITER line changes where every later statement ends, and an executable comment (<c>/*!50000 … */</c>) may span
    /// a ';': a document with either is never read in part (§14 #5f), since a statement start does not reset them.
    /// </summary>
    static bool CarriesState(List<PgToken> raw)
    {
        foreach (var t in raw)
            if (t.Is("DELIMITER") || t.Kind == PgTokenKind.Comment && (t.Text.StartsWith("/*!", StringComparison.Ordinal) || t.Text.StartsWith("/*M!", StringComparison.OrdinalIgnoreCase)))
                return true;
        return false;
    }

    /// <summary>
    /// The database the last <c>USE db</c> that ends before <paramref name="offset"/> chose, or null; the document's USE
    /// statements are found once per text (<see cref="DocumentScan{T}"/>).
    /// </summary>
    /// <remarks>
    /// Read from the document completion reads next, with <paramref name="sessionDatabase"/>'s rules (one tokenization for
    /// both, read in part as it changes: §14 #5f); this scan used to lex and split the whole text again on every keystroke.
    /// </remarks>
    public static string? DatabaseAt(string? docId, string text, int offset, MySqlLexMode mode, string? sessionDatabase = null) =>
        DatabaseAt(DocumentStatements.Scan(RulesFor(mode, sessionDatabase ?? ""), text, docId, "mysql-use", (sts, _) => UseSwitches(sts)), offset);

    static string? DatabaseAt(List<(int End, string Database)> switches, int offset)
    {
        string? database = null;
        foreach (var (end, db) in switches)
        {
            if (end >= offset) break;
            database = db;
        }
        return database;
    }

    /// <summary>Each <c>USE db</c> of the document: where it ends (its delimiter excluded) and the database it chose.</summary>
    static List<(int End, string Database)> UseSwitches(IReadOnlyList<List<PgToken>> statements)
    {
        var switches = new List<(int End, string Database)>();
        for (var k = 0; k < statements.Count; k++)
        {
            Tier2Cancellation.Check(k);
            var st = statements[k];
            var first = st.FindIndex(t => !t.IsTrivia);
            if (first < 0 || !st[first].Is("USE")) continue;
            // The ';' Statements adds where the delimiter stood is not part of the statement.
            var code = st.Where(t => !t.IsTrivia).ToList();
            if (code.Count > 0 && code[^1] is { Kind: PgTokenKind.Punct, Text: ";" } && code[^1].Line == 0) code.RemoveAt(code.Count - 1);
            if (code.Count == 2 && code[1].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent)
                switches.Add((code[1].Offset + code[1].Length, code[1].Kind == PgTokenKind.QuotedIdent ? Unquote(code[1].Text) : code[1].Text));
        }
        return switches;
    }
}
