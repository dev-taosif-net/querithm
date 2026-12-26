using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql;

/// <summary>The grid-edit proof (<see cref="ResultProof"/>) on PostgreSQL and CockroachDB text.</summary>
public static class PgResultShape
{
    static readonly LastProof<ResultProof> Last = new();

    /// <summary>What a result of this PostgreSQL statement shows. A view keeps its own OID: the analyzer names it.</summary>
    public static ResultProof Read(string statement) => Read(statement, PgCompletionRules.Postgres, null, "pg");

    /// <summary>The same for CockroachDB, which plans a view as its query, so that its columns name the tables under it.</summary>
    public static ResultProof ReadCockroach(string statement, SchemaSnapshot? snapshot) => Read(statement, PgCompletionRules.Cockroach, snapshot, "crdb");

    static ResultProof Read(string statement, PgCompletionRules rules, SchemaSnapshot? snapshot, string which) =>
        statement.Length > ResultProof.MaxText ? ResultProof.Refused(ResultProof.TooLong)
            : Last.Get(statement, snapshot, which, () => ResultProof.Read(Code(statement), rules, ResultProof.Tracing.ByTable, snapshot));

    /// <summary>The tables a CockroachDB statement names; null when it is not read.</summary>
    public static IReadOnlyList<(string? Schema, string Name)>? CockroachTables(string statement) =>
        statement.Length > ResultProof.MaxText ? null : ResultProof.Tables(Code(statement), PgCompletionRules.Cockroach);

    /// <summary>See <see cref="NameChanges"/>.</summary>
    public static bool ChangesNames(string statement) => NameChanges.May(statement, PgTokenizer.Tokenize) || Past.Any(p => statement.Contains(p, StringComparison.OrdinalIgnoreCase))
        && NameChanges.FirstWord(statement, PgTokenizer.Tokenize) is null or "SET" or "BEGIN" or "START";

    /// <summary>CockroachDB: with these a transaction, or the whole session, shows the rows of an earlier time.</summary>
    static readonly string[] Past = ["SYSTEM", "follower_reads"];

    static List<PgToken> Code(string statement) => PgTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();
}
