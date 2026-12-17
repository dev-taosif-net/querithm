using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// Whether a statement may change what later statements' table names mean on its connection
/// (<see cref="Contract.Providers.IDbProvider.ChangesNames"/>): known by what it is not. A statement that only reads or changes
/// rows does not; anything else (SET, USE, CREATE, CALL, DO, EXECUTE …) may.
/// </summary>
public static class NameChanges
{
    static readonly HashSet<string> Harmless = new(
        "SELECT WITH INSERT UPDATE DELETE REPLACE UPSERT MERGE VALUES TABLE SHOW EXPLAIN DESCRIBE DESC BEGIN START COMMIT ROLLBACK SAVEPOINT RELEASE ANALYZE TRUNCATE GRANT REVOKE KILL FETCH CLOSE"
            .Split(' '), StringComparer.OrdinalIgnoreCase);

    static readonly string[] Moves = ["RENAME", "VIEW", "SYNONYM"];

    /// <summary>First words of statements that only read or change rows, whatever words stand in them.</summary>
    static readonly HashSet<string> Rows = new("SELECT INSERT UPDATE DELETE REPLACE MERGE VALUES TABLE SHOW FROM".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The statement may give a table's name to another object (RENAME, then a view or synonym of the old name) before the
    /// metadata is read again. In DDL the words are looked for as such, so that a table <c>page_views</c> is none; a block or
    /// a call is taken by the mere text, which may be a string it runs.
    /// </summary>
    public static bool MoveNames(string statement, Func<string, IEnumerable<PgToken>?> code)
    {
        if (!Moves.Any(w => statement.Contains(w, StringComparison.OrdinalIgnoreCase))) return false;
        if (FirstWord(statement, t => code(t) ?? []) is not { Length: > 0 } first) return true;
        if (Rows.Contains(first)) return false;
        if (first is not ("CREATE" or "ALTER" or "DROP" or "RENAME" or "WITH")) return true;
        return code(statement) is not { } tokens || tokens.Any(t => t.Kind == PgTokenKind.Word && (Moves.Contains(t.Text, StringComparer.OrdinalIgnoreCase) || first == "WITH" && t.Is("FUNCTION")));
    }

    public static bool IsHarmless(string firstWord) => Harmless.Contains(firstWord);

    /// <summary>The first word stands within this much of a statement, or it is taken for one that may.</summary>
    const int Head = 4_096;

    public static bool May(string statement, Func<string, IEnumerable<PgToken>> tokenize)
    {
        // A function that sets the path, in a SELECT.
        if (statement.Contains("set_config", StringComparison.OrdinalIgnoreCase)) return true;
        if (FirstWord(statement, tokenize) is not { } first) return true;
        bool Says(params string[] words) => words.Any(w => statement.Contains(w, StringComparison.OrdinalIgnoreCase));
        return first.Length > 0 && first switch
        {
            // A setting the path does not depend on, a table or an index (the driver names the table itself; a view is another thing).
            "SET" => Says("search_path", "schema", "database", "role", "authorization", "names"),
            "CREATE" or "ALTER" => Says("view", "rename", "schema", "synonym") || !Says("table", "index", "sequence"),
            _ => !Harmless.Contains(first),
        };
    }

    /// <summary>The statement's first word in upper case; empty when it has no token, null when that cannot be told.</summary>
    public static string? FirstWord(string statement, Func<string, IEnumerable<PgToken>> tokenize)
    {
        // Most statements begin with it: no token is needed then.
        var at = 0;
        while (at < statement.Length && char.IsWhiteSpace(statement[at])) at++;
        var end = at;
        while (end < statement.Length && (char.IsAsciiLetter(statement[end]) || statement[end] == '_')) end++;
        if (end > at && (end == statement.Length || char.IsWhiteSpace(statement[end]) || statement[end] is '(' or ';')) return statement[at..end].ToUpperInvariant();
        foreach (var t in tokenize(statement.Length > Head ? statement[..Head] : statement))
            if (!t.IsTrivia && t.Text != "(" && t.Text != ";") return t.Kind == PgTokenKind.Word ? t.Text.ToUpperInvariant() : null;
        return statement.Length > Head ? null : "";
    }
}
