using Querithm.Contract.Providers;

namespace Querithm.Core.Compare;

/// <summary>
/// Whether a module's text reads a column of a table, from the dialect's tokens and without a catalog. A name may be one the text gives
/// itself (`sum(x) AS total … ORDER BY total`), so the answer has three values. What decides: a select list never sees the names its own
/// SELECT gives, everything behind it and around it may; and behind the table's own name or alias it is the column.
/// </summary>
static class ColumnReading
{
    const string Mark = "querithm__mark";

    /// <summary>Words a column can stand behind. Behind any other word (`amount total`, `END total`) it may be an alias.</summary>
    static readonly HashSet<string> Before = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "DISTINCT", "ALL", "BY", "AND", "OR", "NOT", "WHERE", "ON", "HAVING", "WHEN", "THEN", "ELSE", "CASE", "IN", "LIKE", "ILIKE", "GLOB",
        "REGEXP", "RLIKE", "BETWEEN", "IS", "XOR", "DIV", "MOD", "BINARY", "INTERVAL", "SET", "OF", "RETURN", "IF",
    };
    static readonly HashSet<string> EndsTheList = new(StringComparer.OrdinalIgnoreCase) { "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "WINDOW", "LIMIT", "UNION", "INTERSECT", "EXCEPT", "MINUS" };

    /// <summary>What stands between two brackets, or the whole text.</summary>
    sealed class Scope
    {
        /// <summary>Between a SELECT of this scope and what ends its list.</summary>
        public bool InList;
        public bool Selects, With;
        /// <summary>CAST(x AS total): a type, no name.</summary>
        public bool Cast;
        /// <summary>The names of a list: `WITH c(total) AS`, `AS v(total)`.</summary>
        public bool Names;
    }

    /// <summary>Null: it does not. True: it does. False: the name may be one the text gives.</summary>
    public static bool? Reads(ISchemaCompareDialect d, ModelModule m, string table, string column, StringComparer names)
    {
        if (m.Definition == null || (column.AsSpan().IndexOfAny("\"'`]") < 0 && !m.Definition.Contains(column, StringComparison.OrdinalIgnoreCase))) return null;
        var marked = d.RenameIdentifier(m.Definition, column, Mark);
        if (marked == m.Definition) return null;
        var tokens = d.CodeTokens(marked);
        string At(int i) => i >= 0 && i < tokens.Count ? tokens[i] : "";
        string Bare(int i) => At(i).Trim('"', '[', ']', '`');
        bool Is(int i, string word) => At(i).Equals(word, StringComparison.OrdinalIgnoreCase);

        var start = 0; // a view's own name and column list stand in front of its first AS
        if (m.Kind is ModuleKind.View or ModuleKind.MaterializedView) while (start < tokens.Count && !Is(start, "AS")) start++;
        var open = new List<Scope> { new() };
        var given = new HashSet<Scope>(); // the scopes that give the name
        var plain = new List<Scope[]>(); // where it stands alone, with the scopes whose select list that is in
        var (qualified, maybe) = (new List<string>(), false);
        for (var i = start; i < tokens.Count; i++)
        {
            var (t, scope) = (tokens[i], open[^1]);
            if (t == "(")
            {
                open.Add(new Scope
                {
                    Cast = Bare(i - 1).EndsWith("CAST", StringComparison.OrdinalIgnoreCase),
                    Names = !Before.Contains(At(i - 1)) && !Is(i - 1, "AS") && !Is(i - 1, "MATERIALIZED") && (Is(i - 2, "AS") || (scope is { With: true, Selects: false } && (Is(i - 2, ",") || Is(i - 2, "WITH") || Is(i - 2, "RECURSIVE")))),
                });
                continue;
            }
            if (t == ")") { if (open.Count > 1) open.RemoveAt(open.Count - 1); continue; }
            if (Is(i, "WITH")) scope.With = true;
            else if (Is(i, "SELECT")) scope.Selects = scope.InList = true;
            else if (EndsTheList.Contains(t)) scope.InList = false;
            if (!t.Contains(Mark, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Bare(i).Equals(Mark, StringComparison.OrdinalIgnoreCase)) return true; // a routine's whole body in one token
            if (At(i + 1) is "." or "=>" or ":=" || (At(i + 1) == "(" && At(i + 2) != "+") || At(i - 1) is "::" or ":::") continue; // a table, an argument's name, a function, a type
            if (At(i - 1) == ".") { qualified.Add(Bare(i - 2)); continue; }
            if (Is(i - 1, "AS")) { if (!scope.Cast) given.Add(scope); continue; }
            if (scope.Names || At(i - 2) == ".") { given.Add(scope); continue; } // a.amount total
            var behind = At(i - 1);
            if (Is(i - 1, "FROM") || Is(i - 1, "JOIN")) maybe = true; // a table of that name, or extract(… FROM total)
            else if (!Before.Contains(behind) && behind.Length > 0 && (char.IsLetterOrDigit(behind[0]) || behind[0] is '_' or '"' or '`' or '[' or '\'' or ')')) { given.Add(scope); maybe = true; }
            else plain.Add([.. open.Where(s => s.InList)]);
        }

        if (plain.Exists(lists => given.All(lists.Contains))) return true;
        if (qualified.Count > 0 && (given.Count == 0 || qualified.Exists(OfTheTable))) return true;
        return maybe || plain.Count > 0 || qualified.Count > 0 ? false : null;

        // The table's name, or what stands behind it: its alias.
        bool OfTheTable(string qualifier)
        {
            if (names.Equals(qualifier, table)) return true;
            for (var i = start; i < tokens.Count; i++) if (names.Equals(Bare(i), table) && names.Equals(Bare(Is(i + 1, "AS") ? i + 2 : i + 1), qualifier)) return true;
            return false;
        }
    }
}
