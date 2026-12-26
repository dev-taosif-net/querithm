using System.Text;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;

namespace Querithm.Providers.DuckDb;

/// <summary>
/// The statements of a DuckDB rename script (completion Phase 2 slice 1b). DuckDB has no schema compare, so this is the
/// only DDL dialect it has. Measured on DuckDB 1.5.6: ALTER TABLE … RENAME TO / RENAME COLUMN and ALTER VIEW … RENAME TO
/// leave every view and macro that names the old name broken ("Table with name … does not exist"), so those are created
/// again from their rewritten text with CREATE OR REPLACE, macros with their parameter defaults (<see cref="DuckDbMetadata"/>). A table with an index (CREATE INDEX), or one a foreign key
/// references, cannot be renamed ("Dependency Error"); nor can a column in a foreign key. DDL is transactional.
/// </summary>
public sealed class DuckDbRenameScripts : IRenameScripts
{
    static string Q(string name) => DuckDbTokenizer.Quote(name);
    static string N(string schema, string name) => string.IsNullOrEmpty(schema) ? Q(name) : $"{Q(schema)}.{Q(name)}";

    public bool TransactionalDdl => true;

    public string NormalizeBody(string definition) =>
        string.Join(' ', DuckDbTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).Select(t => t.Kind == Querithm.Intelligence.PgSql.PgTokenKind.Word ? t.Text.ToUpperInvariant() : t.Text));

    public string RenameColumn(ModelTable t, string from, string to) => $"ALTER TABLE {N(t.Schema, t.Name)} RENAME COLUMN {Q(from)} TO {Q(to)};";

    public string RenameObject(RefKind kind, string schema, string name, string newName) => kind switch
    {
        // The new name takes no schema (a qualified one is a syntax error): the object stays in its schema.
        RefKind.Table => $"ALTER TABLE {N(schema, name)} RENAME TO {Q(newName)};",
        RefKind.View => $"ALTER VIEW {N(schema, name)} RENAME TO {Q(newName)};",
        RefKind.Function or RefKind.Procedure => throw new NotSupportedException("DuckDB cannot rename a macro: create it under the new name (Script as → Create) and drop the old one."),
        _ => throw new NotSupportedException("DuckDB rename here covers tables, views and columns."),
    };

    /// <summary>CREATE OR REPLACE VIEW / MACRO: the stored text's CREATE gets OR REPLACE (on tokens) unless it has it.</summary>
    public string CreateModule(ModelModule m, int targetMajor)
    {
        var def = (m.Definition ?? throw new InvalidOperationException($"{m.Schema}.{m.Name} has no definition.")).Trim();
        var tokens = DuckDbTokenizer.Tokenize(def);
        var code = tokens.Where(t => !t.IsTrivia).ToList();
        if (code.Count >= 1 && code[0].Is("CREATE") && !(code.Count >= 3 && code[1].Is("OR") && code[2].Is("REPLACE")))
        {
            // DuckDB forbids specifying both OR REPLACE and IF NOT EXISTS together.
            for (var i = 1; i + 2 < code.Count && i <= 5; i++)
                if (code[i].Is("IF") && code[i + 1].Is("NOT") && code[i + 2].Is("EXISTS"))
                {
                    def = def[..code[i].Offset] + def[(code[i + 2].Offset + code[i + 2].Length)..];
                    break;
                }
            def = def[..(code[0].Offset + code[0].Length)] + " OR REPLACE" + def[(code[0].Offset + code[0].Length)..];
        }
        var hasSemi = code.Count > 0 && code[^1].Kind == Querithm.Intelligence.PgSql.PgTokenKind.Punct && code[^1].Text == ";";
        var endsLineComment = !hasSemi && tokens.Count > 0
            && tokens[^1].Kind == Querithm.Intelligence.PgSql.PgTokenKind.Comment
            && tokens[^1].Text.StartsWith("--", StringComparison.Ordinal);
        return hasSemi ? def : endsLineComment ? def + "\n;" : def + ";";
    }

    public bool IsWhole(string definition) => !definition.StartsWith(DuckDbMetadata.DefaultsUnknown, StringComparison.Ordinal);

    /// <summary>The defaults of a macro's parameters: DuckDB gives their values, not a type given by hand.</summary>
    public string? CreateAgainNote(string definition)
    {
        var code = DuckDbTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        if (!code.Take(3).Any(t => t.Is("MACRO") || t.Is("FUNCTION"))) return null;
        // A parameter list is the first group in parentheses, and each one after a comma outside all of them (the next overload).
        var defaults = new List<string>();
        var (depth, inList, open) = (0, false, true);
        for (var i = 0; i < code.Count; i++)
        {
            if (code[i].Text is "(" or "[" or "{") { if (depth++ == 0) { inList = open && code[i].Text == "("; open = false; } }
            else if (code[i].Text is ")" or "]" or "}") { if (--depth == 0) inList = false; }
            else if (depth == 0 && code[i].Text == ",") open = true;
            else if (depth == 1 && inList && code[i].Text == ":=")
            {
                var (end, inner) = (i + 1, 0);
                for (; end < code.Count && !(inner == 0 && code[end].Text is "," or ")"); end++)
                    inner += code[end].Text is "(" or "[" or "{" ? 1 : code[end].Text is ")" or "]" or "}" ? -1 : 0;
                if (end < code.Count) defaults.Add(definition[code[i - 1].Offset..code[end].Offset].Trim());
            }
        }
        return defaults.Count == 0 ? null
            : $"its defaults are the values DuckDB gives ({string.Join(", ", defaults)}); if you gave one a type of its own (5::BIGINT), write that type again";
    }

    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor) => existing != null && existing.Kind != wanted.Kind;

    public string DropModule(ModelModule m) => m.Kind switch
    {
        ModuleKind.View => $"DROP VIEW IF EXISTS {N(m.Schema, m.Name)};",
        _ => $"DROP MACRO IF EXISTS {N(m.Schema, m.Name)};",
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
