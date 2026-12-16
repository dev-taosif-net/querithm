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

    /// <summary>
    /// The statement may make a TEMPORARY table, or run text that does (CALL, EXECUTE, an executable comment). Nothing else changes
    /// what a name means here beyond the driver's word: it follows USE, and names a renamed table by its own name.
    /// </summary>
    public static bool ChangesNames(string statement) =>
        statement.Contains("TEMPORARY", StringComparison.OrdinalIgnoreCase) || Executable.Any(c => statement.Contains(c, StringComparison.OrdinalIgnoreCase))
        || NameChanges.FirstWord(statement, t => MySqlTokenizer.Tokenize(t, new MySqlLexMode()).Select(MySqlCompletion.ToPg)) is null or "CALL" or "EXECUTE";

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
