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

    /// <summary>
    /// For an engine whose origins Querithm predicts from the text (Oracle, DuckDB): a run that gives a table's name to another
    /// object (RENAME, then a view or synonym of the old name) before the metadata is read again.
    /// </summary>
    public static bool MoveNames(string statement) =>
        statement.Contains("RENAME", StringComparison.OrdinalIgnoreCase) || statement.Contains("VIEW", StringComparison.OrdinalIgnoreCase) || statement.Contains("SYNONYM", StringComparison.OrdinalIgnoreCase);

    public static bool IsHarmless(string firstWord) => Harmless.Contains(firstWord);

    /// <summary>The first word stands within this much of a statement, or it is taken for one that may.</summary>
    const int Head = 4_096;

    public static bool May(string statement, Func<string, IEnumerable<PgToken>> tokenize)
    {
        // A function that sets the path, in a SELECT.
        if (statement.Contains("set_config", StringComparison.OrdinalIgnoreCase)) return true;
        return FirstWord(statement, tokenize) is not { } first || first.Length > 0 && !Harmless.Contains(first);
    }

    /// <summary>The statement's first word in upper case; empty when it has no token, null when that cannot be told.</summary>
    public static string? FirstWord(string statement, Func<string, IEnumerable<PgToken>> tokenize)
    {
        foreach (var t in tokenize(statement.Length > Head ? statement[..Head] : statement))
            if (!t.IsTrivia && t.Text != "(" && t.Text != ";") return t.Kind == PgTokenKind.Word ? t.Text.ToUpperInvariant() : null;
        return statement.Length > Head ? null : "";
    }
}
