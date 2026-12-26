using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.Sqlite;

/// <summary>The grid-edit proof (<see cref="ResultProof"/>) on SQLite text.</summary>
public static class SqliteResultShape
{
    /// <summary>
    /// What a result of this SQLite statement shows. SQLite reports a view's columns as those of the tables under it, and a
    /// select-list subquery's column as its own, so neither counts.
    /// </summary>
    /// <param name="hiding">The session's temporary views, which hide a table of the same name.</param>
    public static ResultProof Read(string statement, SchemaSnapshot? snapshot = null, IReadOnlySet<string>? hiding = null) =>
        statement.Length > ResultProof.MaxText ? ResultProof.Refused(ResultProof.TooLong)
            : Last.Get(statement, snapshot, hiding == null ? null : string.Join('\n', hiding.Order(StringComparer.Ordinal)), () =>
                ResultProof.Read(SqliteTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).Select(SqliteCompletion.ToPg).ToList(), SqliteCompletion.Rules, ResultProof.Tracing.ByTable, snapshot, hiding));

    static readonly LastProof<ResultProof> Last = new();

    static readonly HashSet<string> Harmless = new("PRAGMA ATTACH DETACH VACUUM REINDEX".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Which table names the statement may give to another table (<see cref="IDbProvider.MovesTables"/>).</summary>
    public static TableMoves MovesTables(string statement)
    {
        static List<PgToken> Code(string t) => SqliteTokenizer.Tokenize(t).Where(x => !x.IsTrivia).Select(SqliteCompletion.ToPg).ToList();
        var moves = TableMovesReader.Read(statement, Code, Harmless, undoes: true);
        if (moves.Names.Count > 0 && moves.Names.All(n => "temp".Equals(n.Schema, StringComparison.OrdinalIgnoreCase))) moves = moves with { Own = true };
        return moves.Any || NameChanges.FirstWord(statement, Code) is { } first && Restructures.Contains(first) && !moves.Own ? moves with { Structure = true } : moves;
    }

    /// <summary>What counts the schema's version up (measured on 3.49): ANALYZE by making its table, VACUUM always.</summary>
    static readonly HashSet<string> Restructures = new("CREATE ALTER DROP ANALYZE VACUUM".Split(' '), StringComparer.OrdinalIgnoreCase);
}
