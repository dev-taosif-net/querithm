using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql;

/// <summary>The grid-edit proof (<see cref="ResultProof"/>) on PostgreSQL and CockroachDB text.</summary>
public static class PgResultShape
{
    /// <summary>What a result of this PostgreSQL statement shows. A view keeps its own OID: the analyzer names it.</summary>
    public static ResultProof Read(string statement) => ResultProof.Read(Code(statement), PgCompletionRules.Postgres, ResultProof.Tracing.ByTable);

    /// <summary>The same for CockroachDB, which plans a view as its query, so that its columns name the tables under it.</summary>
    public static ResultProof ReadCockroach(string statement, SchemaSnapshot? snapshot) => ResultProof.Read(Code(statement), PgCompletionRules.Cockroach, ResultProof.Tracing.ByTable, snapshot);

    static List<PgToken> Code(string statement) => PgTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();
}
