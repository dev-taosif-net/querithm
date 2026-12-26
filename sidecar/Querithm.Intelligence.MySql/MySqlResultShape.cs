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
        if (Executable.Any(c => statement.Contains(c, StringComparison.OrdinalIgnoreCase)) || NameChanges.MoveNames(statement, Lexed)) return true;
        if (NameChanges.FirstWord(statement, Lexed) is not { } first) return true;
        if (first is "CREATE" or "DROP" && statement.Contains("TEMPORARY", StringComparison.OrdinalIgnoreCase)) return true;
        if (first.Length == 0) return false;
        var second = first is "SET" or "BEGIN" ? Lexed(statement.Length > 4_096 ? statement[..4_096] : statement).SkipWhile(t => !t.Is(first)).Skip(1).FirstOrDefault() : default;
        return first switch
        {
            "SET" => second.Is("STATEMENT"),
            "BEGIN" => !(second.Text is null or ";" || second.Is("WORK")),
            _ => !NameChanges.IsHarmless(first) && !Harmless.Contains(first),
        };
    }

    /// <summary>First words, beside <see cref="NameChanges"/>' own, of statements that take no table's name and give none.</summary>
    static readonly HashSet<string> Rowwise = new("USE SET DO LOCK UNLOCK PREPARE DEALLOCATE CHECK CHECKSUM OPTIMIZE REPAIR FLUSH HANDLER HELP LOAD XA ADMIN SPLIT SIGNAL RESIGNAL GET".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Which table names the batch may give to another table (<see cref="IDbProvider.MovesTables"/>); a ROLLBACK undoes no DDL here.
    /// What an executable comment holds is not read. With a backslash before a quote, the names of every reading count: under
    /// NO_BACKSLASH_ESCAPES a string ends there, and what looks like its rest runs. (Prose read so can cost an edit.)
    /// </summary>
    public static TableMoves MovesTables(string batch)
    {
        if (Executable.Any(c => batch.Contains(c, StringComparison.OrdinalIgnoreCase))) return TableMoves.Unknown;
        var read = Moved(new MySqlLexMode());
        if (!batch.Contains("\\'") && !batch.Contains("\\\"")) return read; // the readings part nowhere else
        foreach (var mode in Modes(batch).Skip(1)) // the first is the one above
        {
            if (read.Any) return TableMoves.Unknown;
            var other = Moved(mode);
            if (other.Moves) read = read with { Names = [.. read.Names.Union(other.Names)], Any = other.Any };
        }
        return read;

        TableMoves Moved(MySqlLexMode mode) => TableMovesReader.Read(batch, t => Code(t, mode), Rowwise, several: true);
    }

    /// <summary>
    /// ROW_COUNT() is the count of the last statement, whatever it was: SHOW WARNINGS makes it -1 (measured on MySQL 8.4 and MariaDB
    /// 11.8; 0 on TiDB 8.5). FOUND_ROWS(), LAST_INSERT_ID() and the list of warnings stand. True as well for what runs other
    /// text: a routine, a prepared statement, MariaDB's blocks. (A function or view that reads it is not seen.)
    /// </summary>
    public static bool ReadsRowCount(string statement) =>
        NameChanges.FirstWord(statement, Lexed) is null or "CALL" or "EXECUTE" or "GET" or "BEGIN" or "IF" or "CASE" or "FOR" or "LOOP" or "WHILE" or "REPEAT"
        || statement.Contains("ROW_COUNT", StringComparison.OrdinalIgnoreCase);

    static readonly string[] OfEarlier = ["ROW_COUNT", "FOUND_ROWS", "WARNINGS", "ERRORS", "DIAGNOSTICS"];

    /// <summary>What the batch's first statement reads of the one before it (<see cref="IDbProvider.ReadsEarlierRun"/>).</summary>
    public static string? ReadsEarlierRun(string batch)
    {
        if (!OfEarlier.Any(w => batch.Contains(w, StringComparison.OrdinalIgnoreCase))) return null;
        var first = Lexed(batch).SkipWhile(t => t.Text == ";").TakeWhile(t => t.Text != ";").ToList();
        if (first.Count == 0 || first[0].Is("CREATE") || first[0].Is("ALTER")) return null; // a body, which runs later
        if (first[0].Is("SHOW"))
            return first.Take(8).FirstOrDefault(t => t.Is("WARNINGS") || t.Is("ERRORS")).Text is { } list ? $"SHOW {list.ToUpperInvariant()}" : null;
        if (first[0].Is("GET") && first.Take(3).Any(t => t.Is("DIAGNOSTICS"))) return "GET DIAGNOSTICS";
        for (var i = 0; i + 1 < first.Count; i++)
            if ((first[i].Is("ROW_COUNT") || first[i].Is("FOUND_ROWS")) && first[i + 1].Text == "(") return $"{first[i].Text.ToUpperInvariant()}()";
        return null;
    }

    /// <summary>
    /// A statement of the batch may be a USE (under a DELIMITER a batch holds several): its first word, what an executable comment may
    /// hold, or a prepared statement (TiDB 8.5 and MariaDB 11.8 prepare a USE, measured; MySQL 8.4 does not).
    /// </summary>
    public static bool MaySwitchDatabase(string batch)
    {
        var uses = batch.Contains("USE", StringComparison.OrdinalIgnoreCase);
        if (!uses && !batch.Contains("EXECUTE", StringComparison.OrdinalIgnoreCase)) return false;
        if (uses && Executable.Any(c => batch.Contains(c, StringComparison.OrdinalIgnoreCase)) || NameChanges.FirstWord(batch, Lexed) is "USE" or "EXECUTE") return true;
        if (!batch.Contains(';')) return false;
        var first = true;
        foreach (var t in Lexed(batch))
        {
            if (first && (t.Is("USE") || t.Is("EXECUTE"))) return true;
            first = t.Text == ";";
        }
        return false;
    }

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
