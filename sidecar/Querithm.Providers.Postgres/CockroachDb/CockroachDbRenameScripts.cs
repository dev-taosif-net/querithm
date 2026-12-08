using System.Text;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// The statements of a CockroachDB rename script (Phase D6). CockroachDB has no schema compare in Querithm yet, so this is
/// its own DDL dialect for renames. A rename script on CockroachDB is one <c>ALTER … RENAME</c> and nothing else: views
/// and routines that read the target block the rename (the finder's <c>BlocksRename</c>, refused before any script) and
/// triggers, foreign keys and sequence defaults follow it by id (measured v26.2.13). DDL commits an open transaction
/// there (<c>autocommit_before_ddl</c>), so the script has no BEGIN / COMMIT: the single statement is all or nothing.
/// </summary>
public sealed class CockroachDbRenameScripts : IRenameScripts
{
    static string Q(string s) => PostgresImport.Q(s);
    static string N(string schema, string name) => $"{Q(schema)}.{Q(name)}";

    public bool TransactionalDdl => false;

    public string NormalizeBody(string definition) => string.Join(' ', Querithm.Intelligence.PgSql.PgTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).Select(t => t.Text));

    public string RenameColumn(ModelTable t, string from, string to) => $"ALTER TABLE {N(t.Schema, t.Name)} RENAME COLUMN {Q(from)} TO {Q(to)};";

    /// <summary>
    /// ALTER TABLE / VIEW / FUNCTION / PROCEDURE / TYPE / SEQUENCE … RENAME TO (each measured on v26.2.13). A materialized
    /// view needs ALTER MATERIALIZED VIEW, which the snapshot cannot tell apart: the server then refuses the ALTER VIEW
    /// ("use the corresponding MATERIALIZED VIEW command") and nothing changes.
    /// </summary>
    public string RenameObject(RefKind kind, string schema, string name, string newName)
    {
        var what = kind switch
        {
            RefKind.View => "VIEW", RefKind.Function => "FUNCTION", RefKind.Procedure => "PROCEDURE", RefKind.Type => "TYPE", RefKind.Sequence => "SEQUENCE",
            RefKind.Table => "TABLE",
            _ => throw new NotSupportedException("CockroachDB can rename tables, views, routines, types, sequences and table columns."),
        };
        return $"ALTER {what} {N(schema, name)} RENAME TO {Q(newName)};";
    }

    // No view or routine is ever rewritten on CockroachDB (each one reading the target blocks the rename).
    const string NoRewrite = "CockroachDB renames never rewrite a view or routine: one that reads the target blocks the rename.";

    public string CreateModule(ModelModule m, int targetMajor) => throw new InvalidOperationException(NoRewrite);
    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor) => false;
    public string DropModule(ModelModule m) => throw new InvalidOperationException(NoRewrite);

    public string Wrap(IReadOnlyList<MigrationStep> steps, string header)
    {
        var sb = new StringBuilder(header.TrimEnd()).Append("\n\n");
        foreach (var s in steps)
            sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        return sb.ToString();
    }
}
