using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql;

/// <summary>The grid-edit shape check (<see cref="ResultShape"/>) on PostgreSQL and CockroachDB text.</summary>
public static class PgResultShape
{
    /// <summary>Why a result of this PostgreSQL statement cannot be edited (one table read twice, a set operator), or null. A view keeps its own OID: the analyzer names it.</summary>
    public static string? EditRefusal(string statement) => ResultShape.EditRefusal(Code(statement), PgCompletionRules.Postgres, ResultShape.Tracing.ByTable);

    /// <summary>The same for CockroachDB, which plans a view as its query, so that its columns name the tables under it: refused too.</summary>
    public static string? CockroachEditRefusal(string statement, SchemaSnapshot? snapshot) => ResultShape.EditRefusal(Code(statement), PgCompletionRules.Cockroach, ResultShape.Tracing.ByTable, snapshot);

    static List<PgToken> Code(string statement) => PgTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();
}
