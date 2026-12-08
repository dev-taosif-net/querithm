using System.Text;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// The statements of a ClickHouse rename script (Phase D5). ClickHouse has no schema compare, so this is its only DDL dialect.
/// Measured on 26.8:
/// <list type="bullet">
/// <item><c>RENAME TABLE db.a TO db.b</c> renames tables, views, materialized views and dictionaries alike; the server rewrites
/// the renamed object's own header, but every view, materialized view and dictionary that names the old name keeps it (they
/// are stored as text). A table a dictionary loads from cannot be renamed (HAVE_DEPENDENT_OBJECTS): the script stops there.</item>
/// <item>A view that read the old name fails until it is created again: <c>CREATE OR REPLACE VIEW</c> from its rewritten text.</item>
/// <item>A materialized view that read the old table or column stops receiving rows: those inserted into the renamed table go
/// nowhere, silently, until its query is changed with <c>ALTER TABLE mv MODIFY QUERY …</c>, which keeps its target and its
/// inner table's rows (never DROP / CREATE, which would lose an inner table's data).</item>
/// <item><c>ALTER TABLE t RENAME COLUMN a TO b</c>; a column of the sorting, primary or partition key cannot be renamed
/// (ALTER_OF_COLUMN_IS_FORBIDDEN), a column of a view not at all (NOT_IMPLEMENTED). Skip indexes follow the rename.</item>
/// </list>
/// There are no transactions: each statement takes effect when it runs, and the script says so.
/// </summary>
public sealed class ClickHouseRenameScripts : IRenameScripts
{
    public static readonly ClickHouseRenameScripts Instance = new();

    static string N(string schema, string name) =>
        string.IsNullOrEmpty(schema) ? ClickHouseLanguageService.Name(name) : $"{ClickHouseLanguageService.Name(schema)}.{ClickHouseLanguageService.Name(name)}";

    public bool TransactionalDdl => false;

    public string NormalizeBody(string definition) =>
        string.Join(' ', ClickHouseTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).Select(t => t.Kind == PgTokenKind.Word ? t.Text.ToUpperInvariant() : t.Text));

    public string RenameColumn(ModelTable t, string from, string to) =>
        $"ALTER TABLE {N(t.Schema, t.Name)} RENAME COLUMN {ClickHouseLanguageService.Name(from)} TO {ClickHouseLanguageService.Name(to)};";

    /// <summary>The object keeps its database: <c>RENAME TABLE db.a TO db.b</c> (also for views, materialized views and dictionaries).</summary>
    public string RenameObject(RefKind kind, string schema, string name, string newName) => kind switch
    {
        RefKind.Table or RefKind.View => $"RENAME TABLE {N(schema, name)} TO {N(schema, newName)};",
        _ => throw new NotSupportedException("Rename on ClickHouse covers tables, views, materialized views, dictionaries and columns."),
    };

    /// <summary>
    /// A view: its stored CREATE with OR REPLACE. A materialized view: <c>ALTER TABLE mv MODIFY QUERY</c> with the rewritten
    /// query, which keeps its target or inner table and their rows. Live and window views are refused before (the finder's
    /// <see cref="IReferenceFinder.RenameRefusal"/>); <see cref="NotSupportedException"/> should one reach here.
    /// </summary>
    public string CreateModule(ModelModule m, int targetMajor)
    {
        var def = (m.Definition ?? throw new InvalidOperationException($"{m.Schema}.{m.Name} has no definition.")).Trim();
        var (code, statements) = ClickHouseCreateHeader.Read(def);
        var h = statements.Count > 0 ? ClickHouseCreateHeader.Read(code, statements[0].Start, statements[0].End) : null;
        if (h == null) throw new NotSupportedException($"{m.Schema}.{m.Name}: its definition is not a CREATE VIEW, so it cannot be created again here.");
        // The text without its closing ';' (comments after it kept); one ';' is written back after it.
        var semi = code[^1] is { Kind: PgTokenKind.Punct, Text: ";" };
        var body = (semi ? def.Remove(code[^1].Offset, 1) : def).TrimEnd();
        var lastCode = semi ? code[^2] : code[^1];
        // A comment after the last code token (a line comment would swallow a ';' on its line): the ';' goes on a line of its own.
        var commentAfter = ClickHouseTokenizer.Tokenize(def).Any(t => t.Kind == PgTokenKind.Comment && t.Offset >= lastCode.Offset + lastCode.Length);
        string End(string text) => text + (commentAfter ? "\n;" : ";");
        switch (h.Kind)
        {
            case ClickHouseCreateKind.View:
                {
                    if (code[h.Start + 1].Is("OR")) return End(body);
                    var at = code[h.Start].Offset + code[h.Start].Length;
                    // The server forbids OR REPLACE with IF NOT EXISTS.
                    var ifAt = h.KindWord + 1;
                    if (ifAt + 2 < h.End && code[ifAt].Is("IF") && code[ifAt + 1].Is("NOT") && code[ifAt + 2].Is("EXISTS"))
                        body = body[..code[ifAt].Offset] + body[(code[ifAt + 2].Offset + code[ifAt + 2].Length)..].TrimStart(' ');
                    return End(body[..code[h.Start].Offset] + "CREATE OR REPLACE" + body[at..]);
                }
            case ClickHouseCreateKind.MaterializedView when h.Query >= 0:
                return End($"ALTER TABLE {N(m.Schema, m.Name)} MODIFY QUERY\n{body[code[h.Query].Offset..]}");
            default:
                throw new NotSupportedException($"{m.Schema}.{m.Name} cannot be changed in place by Querithm: rename by hand.");
        }
    }

    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor) => false;

    public string DropModule(ModelModule m) => $"DROP VIEW IF EXISTS {N(m.Schema, m.Name)};";

    /// <summary>No transaction: the header says what that means, and what a materialized view does in the meantime.</summary>
    public string Wrap(IReadOnlyList<MigrationStep> steps, string header)
    {
        var sb = new StringBuilder(header.TrimEnd()).Append("\n\n");
        sb.Append("-- Not atomic: ClickHouse has no transactions, so each statement below takes effect when it runs. If one fails,\n");
        sb.Append("-- the ones before it stay done: fix the cause and run the rest. Run it while nothing writes to what it renames.\n");
        if (steps.Any(s => ModifiesQuery(s.Sql)))
        {
            sb.Append("-- Materialized views: rows inserted into the renamed table between the rename and the ALTER … MODIFY QUERY\n");
            sb.Append("-- of a view that reads it do not reach that view (measured).\n");
        }
        sb.Append('\n');
        foreach (var s in steps)
            sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        return sb.ToString();
    }

    /// <summary>ALTER TABLE … MODIFY QUERY, read on tokens.</summary>
    static bool ModifiesQuery(string sql)
    {
        var code = ClickHouseTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        if (code.Count < 2 || !code[0].Is("ALTER") || !code[1].Is("TABLE")) return false;
        for (var i = 2; i + 1 < code.Count; i++)
            if (code[i].Is("MODIFY") && code[i + 1].Is("QUERY")) return true;
        return false;
    }
}
