using System.Text;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// The statements of a SQLite rename script (completion Phase 2 slice 1b). SQLite has no schema compare, so this is the
/// only DDL dialect it has. Measured on the bundled SQLite 3.53 (legacy_alter_table off): ALTER TABLE … RENAME TO and
/// RENAME COLUMN rewrite the views, triggers and foreign keys that name the table or column themselves, so the finder
/// reports those as updated by the server and nothing is recreated. A view cannot be renamed ("view … may not be altered").
/// DDL is transactional.
/// </summary>
public sealed class SqliteRenameScripts : IRenameScripts
{
    static string Q(string name) => SqliteTokenizer.Quote(name);
    static string N(string schema, string name) => string.IsNullOrEmpty(schema) ? Q(name) : $"{Q(schema)}.{Q(name)}";

    public bool TransactionalDdl => true;

    public string NormalizeBody(string definition) =>
        string.Join(' ', SqliteTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).Select(t => t.Kind == SqliteTokenKind.Word ? t.Text.ToUpperInvariant() : t.Text));

    public string RenameColumn(ModelTable t, string from, string to) => $"ALTER TABLE {N(t.Schema, t.Name)} RENAME COLUMN {Q(from)} TO {Q(to)};";

    public string RenameObject(RefKind kind, string schema, string name, string newName) => kind switch
    {
        // The new name takes no schema: the table stays where it is.
        RefKind.Table => $"ALTER TABLE {N(schema, name)} RENAME TO {Q(newName)};",
        RefKind.View => throw new NotSupportedException("SQLite cannot rename a view: create it again under the new name (Script as → Create) and drop the old one."),
        _ => throw new NotSupportedException("SQLite can rename only tables and columns."),
    };

    /// <summary>SQLite has no CREATE OR REPLACE: a module is dropped first and created again from its text.</summary>
    public string CreateModule(ModelModule m, int targetMajor)
    {
        var def = (m.Definition ?? throw new InvalidOperationException($"{m.Schema}.{m.Name} has no definition.")).Trim();
        var tokens = SqliteTokenizer.Tokenize(def);
        var lastCode = tokens.LastOrDefault(t => !t.IsTrivia);
        if (lastCode.IsP(";")) return def;
        var endsLineComment = tokens.Count > 0
            && tokens[^1].Kind == SqliteTokenKind.Comment
            && tokens[^1].Text.StartsWith("--", StringComparison.Ordinal);
        return endsLineComment ? def + "\n;" : def + ";";
    }

    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor) => existing != null;

    public string DropModule(ModelModule m) => m.Kind switch
    {
        ModuleKind.View => $"DROP VIEW IF EXISTS {N(m.Schema, m.Name)};",
        ModuleKind.Trigger => $"DROP TRIGGER IF EXISTS {N(m.Schema, m.Name)};",
        _ => throw new NotSupportedException("SQLite stores no routines."),
    };

    public string Wrap(IReadOnlyList<MigrationStep> steps, string header)
    {
        var sb = new StringBuilder(header.TrimEnd()).Append("\n\n");
        sb.Append("BEGIN;\n\n");
        foreach (var s in steps)
            sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        sb.Append("COMMIT;\n");
        return sb.ToString();
    }
}
