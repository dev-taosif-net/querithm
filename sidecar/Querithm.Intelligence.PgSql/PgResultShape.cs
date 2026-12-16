using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql;

/// <summary>The grid-edit shape check (<see cref="ResultShape"/>) on PostgreSQL and CockroachDB text.</summary>
public static class PgResultShape
{
    /// <summary>Why a result of this PostgreSQL statement cannot be edited (one table read twice, a set operator), or null.</summary>
    public static string? EditRefusal(string statement) => ResultShape.EditRefusal(Code(statement), PgCompletionRules.Postgres);

    /// <summary>The same for CockroachDB, whose columns name the tables under a view: a view's result is refused too.</summary>
    public static string? CockroachEditRefusal(string statement, SchemaSnapshot? snapshot)
    {
        var code = Code(statement);
        return ResultShape.EditRefusal(code, PgCompletionRules.Cockroach) ?? ResultShape.ViewRefusal(code, PgCompletionRules.Cockroach, snapshot);
    }

    static List<PgToken> Code(string statement) => PgTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();
}
