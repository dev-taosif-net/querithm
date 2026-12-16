using Querithm.Contract;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.MySql;

/// <summary>The grid-edit shape check (<see cref="ResultShape"/>) on MySQL, MariaDB and TiDB text.</summary>
public static class MySqlResultShape
{
    /// <summary>
    /// Why a result of this statement cannot be edited, or null: a view of <paramref name="snapshot"/> gives an output column.
    /// The protocol's <c>org_table</c> names the table under a view (MySQL C API reference, MYSQL_FIELD) and <c>table</c>
    /// the view, so both sides of a self-join inside it look like one alias. A self-join in the text itself needs no check
    /// here: the protocol names each column's alias (<c>MySqlProvider.ResultOrigins</c>).
    /// </summary>
    public static string? EditRefusal(string statement, SchemaSnapshot? snapshot) =>
        ResultShape.ViewRefusal(MySqlTokenizer.Tokenize(statement).Select(MySqlCompletion.ToPg).Where(t => !t.IsTrivia).ToList(), MySqlCompletion.RulesFor(MySqlLexMode.Default, ""), snapshot);
}
