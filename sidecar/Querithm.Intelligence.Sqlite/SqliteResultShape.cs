using Querithm.Contract;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.Sqlite;

/// <summary>The grid-edit shape check (<see cref="ResultShape"/>) on SQLite text.</summary>
public static class SqliteResultShape
{
    /// <summary>
    /// Why a result of this SQLite statement cannot be edited (one table read twice, a compound SELECT, a view of
    /// <paramref name="snapshot"/>), or null. SQLite reports a select-list subquery's column as that column's origin, so the
    /// subquery's tables count there, and a view's columns as those of the tables under it.
    /// </summary>
    public static string? EditRefusal(string statement, SchemaSnapshot? snapshot = null)
    {
        var code = Code(statement);
        return ResultShape.EditRefusal(code, SqliteCompletion.Rules, selectListTraced: true) ?? ResultShape.ViewRefusal(code, SqliteCompletion.Rules, snapshot, selectListTraced: true);
    }

    /// <summary>
    /// The statement's text names <paramref name="table"/>. The driver names a table the text does not when the rows come
    /// through a view (one the snapshot may not hold yet).
    /// </summary>
    public static bool Names(string statement, string table) =>
        SqliteTokenizer.Tokenize(statement).Any(t => t.Kind is SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent or SqliteTokenKind.String
                                                     && string.Equals(t.Kind == SqliteTokenKind.Word ? t.Text : SqliteTokenizer.Unquote(t), table, StringComparison.OrdinalIgnoreCase));

    static List<PgToken> Code(string statement) => SqliteTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).Select(SqliteCompletion.ToPg).ToList();
}
