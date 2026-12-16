using Querithm.Contract;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.MySql;

/// <summary>The grid-edit shape check (<see cref="ResultShape"/>) on MySQL, MariaDB and TiDB text.</summary>
public static class MySqlResultShape
{
    /// <summary>
    /// Why a result of this statement cannot be edited, or null. The protocol names each column's alias, which tells a
    /// self-join's two sides apart (<c>MySqlProvider.ResultOrigins</c>). Through a derived table or a CTE it says nothing that
    /// can be trusted (all measured): TiDB gives both sides of a self-join inside it one table and one alias, MySQL 8.4 names a
    /// renamed column by its new name, MariaDB 11.8 names the derived table's alias as the table. So such a statement is
    /// editable only when its columns are all one base table's beside it. MySQL 8.4 names a view itself as the table (the
    /// analyzer refuses it), but the table under it through a LATERAL subquery, so a view that gives a column is refused here.
    /// The session's sql_mode is not known here: under ANSI_QUOTES <c>"v"</c> is a name, so a text with a double quote is
    /// read both ways.
    /// </summary>
    public static string? EditRefusal(string statement, SchemaSnapshot? snapshot) =>
        Read(statement, MySqlLexMode.Default, snapshot) ?? (statement.Contains('"') ? Read(statement, new MySqlLexMode(AnsiQuotes: true), snapshot) : null);

    static string? Read(string statement, MySqlLexMode mode, SchemaSnapshot? snapshot) =>
        ResultShape.EditRefusal(MySqlTokenizer.Tokenize(statement, mode).Select(MySqlCompletion.ToPg).Where(t => !t.IsTrivia).ToList(), MySqlCompletion.RulesFor(mode, ""), ResultShape.Tracing.ByAlias, snapshot);
}
