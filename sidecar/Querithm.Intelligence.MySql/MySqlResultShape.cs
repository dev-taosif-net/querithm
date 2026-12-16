using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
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

    public static MySqlResultShape Read(string statement, SchemaSnapshot? snapshot)
    {
        var shape = new MySqlResultShape();
        // /*! JOIN t b … */ runs on the server, or on some versions of it: what it does to the rows is not known here (TiDB's own:
        // /*T! … */). Looked for as plain text: one inside a string costs an edit, never a row.
        if (Executable.Any(c => statement.Contains(c, StringComparison.OrdinalIgnoreCase)))
        {
            shape._readings.Add(ResultProof.Refused("the statement holds an executable comment (/*! … */), which Querithm does not read"));
            return shape;
        }
        foreach (var quotes in statement.Contains('"') ? new[] { false, true } : [false])
            foreach (var plain in statement.Contains('\\') ? new[] { false, true } : [false])
            {
                var mode = new MySqlLexMode(AnsiQuotes: quotes, NoBackslashEscapes: plain);
                var code = MySqlTokenizer.Tokenize(statement, mode).Select(MySqlCompletion.ToPg).Where(t => !t.IsTrivia).ToList();
                shape._readings.Add(ResultProof.Read(code, MySqlCompletion.RulesFor(mode, ""), ResultProof.Tracing.ByAlias, snapshot));
            }
        return shape;
    }

    /// <summary>See <see cref="ResultProof.Keep"/>.</summary>
    public TracedOrigins Keep(TracedOrigins origins, IReadOnlyList<DriverColumn> driver) => _readings.Aggregate(origins, (o, r) => r.Keep(o, driver));
}
