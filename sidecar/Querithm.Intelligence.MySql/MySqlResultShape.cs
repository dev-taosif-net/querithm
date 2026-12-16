using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// The grid-edit proof (<see cref="ResultProof"/>) on MySQL, MariaDB and TiDB text. The session's sql_mode is not known here: under
/// ANSI_QUOTES <c>"v"</c> is a name, under NO_BACKSLASH_ESCAPES a backslash ends no string. A text where that matters is read
/// every way, and only what each reading proves stands.
/// </summary>
public sealed class MySqlResultShape
{
    readonly List<ResultProof> _readings = [];

    static readonly string[] Executable = ["/*!", "/*M!", "/*T!"];

    public string? Refusal => _readings.Select(r => r.Refusal).FirstOrDefault(r => r != null);

    static readonly LastProof<MySqlResultShape> Last = new();

    public static MySqlResultShape Read(string statement, SchemaSnapshot? snapshot) => Last.Get(statement, snapshot, null, () => ReadNow(statement, snapshot));

    static IEnumerable<PgToken> Lexed(string text) => MySqlTokenizer.Tokenize(text, new MySqlLexMode()).Select(MySqlCompletion.ToPg).Where(t => !t.IsTrivia);

    /// <summary>First words, beside <see cref="NameChanges"/>' own, of statements that make no temporary table and give no table's name away.</summary>
    static readonly HashSet<string> Harmless = new("USE SET CREATE ALTER DROP LOCK UNLOCK PREPARE DEALLOCATE CHECK CHECKSUM OPTIMIZE REPAIR FLUSH HANDLER HELP LOAD XA ADMIN SPLIT".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The statement may make a TEMPORARY table, give a table's name to a view (RENAME, CREATE VIEW), or run text that does:
    /// known by what it is not, its first word (CALL, EXECUTE, and MariaDB's SET STATEMENT … FOR, BEGIN NOT ATOMIC, IF, FOR … are
    /// none of the harmless ones). USE changes nothing the driver does not say: it follows it. (Not on TiDB, measured on 8.5:
    /// but TiDB names a table and a view with their own database, so another one's is never the tab's.)
    /// </summary>
    public static bool ChangesNames(string statement)
    {
        if (statement.Contains("TEMPORARY", StringComparison.OrdinalIgnoreCase) || NameChanges.MoveNames(statement) || Executable.Any(c => statement.Contains(c, StringComparison.OrdinalIgnoreCase))) return true;
        if (NameChanges.FirstWord(statement, Lexed) is not { } first) return true;
        if (first.Length == 0) return false;
        var second = first is "SET" or "BEGIN" ? Lexed(statement.Length > 4_096 ? statement[..4_096] : statement).SkipWhile(t => !t.Is(first)).Skip(1).FirstOrDefault() : default;
        return first switch
        {
            "SET" => second.Is("STATEMENT"),
            "BEGIN" => !(second.Text is null or ";" || second.Is("WORK")),
            _ => !NameChanges.IsHarmless(first) && !Harmless.Contains(first),
        };
    }

    /// <summary>
    /// ROW_COUNT() is the count of the last statement, whatever it was: SHOW WARNINGS and SHOW CREATE TABLE make it -1; FOUND_ROWS()
    /// and LAST_INSERT_ID() stand, the list of warnings is cleared by SHOW CREATE TABLE (measured on MySQL 8.4 and MariaDB 11.8).
    /// </summary>
    public static bool ReadsLastStatement(string statement) =>
        NameChanges.FirstWord(statement, Lexed) is null or "CALL" or "EXECUTE" or "GET" or "BEGIN" or "IF" or "CASE" or "FOR" or "LOOP" or "WHILE" or "REPEAT"
        || Executable.Any(c => statement.Contains(c, StringComparison.OrdinalIgnoreCase)) || Names(statement, LastWords);

    public static bool ReadsRowCount(string statement) => Names(statement, RowCount);

    static bool Names(string statement, string[] words) =>
        words.Any(w => statement.Contains(w, StringComparison.OrdinalIgnoreCase))
        && Lexed(statement).Any(t => t.Kind != PgTokenKind.String && words.Contains(t.Text[(t.Text.LastIndexOfAny(['@', '.']) + 1)..], StringComparer.OrdinalIgnoreCase)); // @@session.warning_count is one token

    static readonly string[] RowCount = ["ROW_COUNT"];
    static readonly string[] LastWords = ["ROW_COUNT", "FOUND_ROWS", "warning_count", "error_count"];

    /// <summary>The tables the statement names, however its quotes are read; null when it is not read.</summary>
    public static IReadOnlyList<(string? Schema, string Name)>? Tables(string statement)
    {
        if (statement.Length > ResultProof.MaxText) return null;
        var all = new HashSet<(string?, string)>();
        foreach (var mode in Modes(statement))
        {
            if (ResultProof.Tables(Code(statement, mode), MySqlCompletion.RulesFor(mode, "")) is not { } tables) return null;
            all.UnionWith(tables);
        }
        return [.. all];
    }

    static IEnumerable<MySqlLexMode> Modes(string statement) =>
        from quotes in statement.Contains('"') ? new[] { false, true } : [false]
        from plain in statement.Contains('\\') ? new[] { false, true } : [false]
        select new MySqlLexMode(AnsiQuotes: quotes, NoBackslashEscapes: plain);

    static List<PgToken> Code(string statement, MySqlLexMode mode) => MySqlTokenizer.Tokenize(statement, mode).Select(MySqlCompletion.ToPg).Where(t => !t.IsTrivia).ToList();

    static MySqlResultShape ReadNow(string statement, SchemaSnapshot? snapshot)
    {
        var shape = new MySqlResultShape();
        if (statement.Length > ResultProof.MaxText)
        {
            shape._readings.Add(ResultProof.Refused(ResultProof.TooLong));
            return shape;
        }
        // /*! JOIN t b … */ runs on the server, or on some versions of it: what it does to the rows is not known here (TiDB's own:
        // /*T! … */). Looked for as plain text: one inside a string costs an edit, never a row.
        if (Executable.Any(c => statement.Contains(c, StringComparison.OrdinalIgnoreCase)))
        {
            shape._readings.Add(ResultProof.Refused("the statement holds an executable comment (/*! … */), which Querithm does not read"));
            return shape;
        }
        foreach (var mode in Modes(statement))
            shape._readings.Add(ResultProof.Read(Code(statement, mode), MySqlCompletion.RulesFor(mode, ""), ResultProof.Tracing.ByAlias, snapshot));
        return shape;
    }

    /// <summary>See <see cref="ResultProof.Keep"/>.</summary>
    public TracedOrigins Keep(TracedOrigins origins, IReadOnlyList<DriverColumn> driver, Func<string?, string, int, string?>? reach = null) => _readings.Aggregate(origins, (o, r) => r.Keep(o, driver, reach));
}
