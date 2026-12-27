using Querithm.Contract.Providers;

namespace Querithm.Core.Compare;

/// <summary>
/// Whether a module's text reads a column of a table, from the dialect's tokens and without a catalog. A name may be one the text gives
/// itself (`sum(x) AS total … ORDER BY total`), so the answer has three values. What decides: a select list never sees the names its own
/// SELECT gives, everything behind it and around it may; and behind the table's own name or alias it is the column. A name where a table,
/// a type or a unit stands is none.
/// </summary>
static class ColumnReading
{
    const string Mark = "querithm__mark";

    static HashSet<string> Words(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Words a column can stand behind. Behind any other word (`amount total`, `END total`) it may be an alias.</summary>
    static readonly HashSet<string> Before = Words("SELECT DISTINCT ALL BY AND OR NOT WHERE ON HAVING WHEN THEN ELSE CASE IN LIKE BETWEEN IS SET OF PRIOR RETURN IF");
    /// <summary>The same between two values; one engine's operator is another's name (`SELECT mod total`).</summary>
    static readonly HashSet<string> Operators = Words("ILIKE GLOB REGEXP RLIKE MATCH ESCAPE XOR DIV MOD");
    /// <summary>Words that go on behind a value; any other behind the name of a routine's parameter is its type.</summary>
    static readonly HashSet<string> Behind = Words("AND OR NOT IS IN LIKE ILIKE BETWEEN COLLATE AT ASC DESC NULLS THEN ELSE END WHEN FROM FOR AS SIMILAR OVERLAPS USING ORDER SEPARATOR");
    static readonly HashSet<string> EndsTheClause = Words("WHERE GROUP HAVING ORDER WINDOW LIMIT UNION INTERSECT EXCEPT MINUS SET VALUES ;");
    /// <summary>`name (` behind a bracket names what the bracket gives, `v(id, total)`, but not with these.</summary>
    static readonly HashSet<string> NoNames = Words("FROM JOIN STRAIGHT_JOIN APPLY USING LATERAL ONLY AS MATERIALIZED OVER FILTER OVERLAPS VALUES");

    /// <summary>What stands between two brackets, or the whole text.</summary>
    sealed class Scope
    {
        /// <summary>The word in front of the bracket, and which of its arguments it is at.</summary>
        public string Function = "";
        public int Argument;
        /// <summary>Between a SELECT of this scope and what ends its list; and between its FROM and what ends that.</summary>
        public bool InList, InFrom;
        public bool Selects, With;
        /// <summary>Behind FOR XML or FOR JSON: only its options.</summary>
        public bool Options;
        /// <summary>The names of a list: `WITH c(total) AS`, `AS v(total)`.</summary>
        public bool Names;
        /// <summary>The first item of the select list: what stands in front of it (`TOP 10`) is no value with an alias.</summary>
        public int First = -1;
    }

    /// <summary>A name in the text: the scopes whose select list it is in, and the innermost SELECT around it.</summary>
    readonly record struct Place(int At, Scope[] Lists, Scope? Select);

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
        var given = new List<(Scope By, int At)>(); // the scopes that give the name
        var plain = new List<Place>(); // where it stands alone
        var parts = new List<Place>(); // where it stands as `total.something`: a part of the column, unless a table has the name
        var (qualified, maybe, isTable) = (new HashSet<string>(names), false, false);
        var (schemas, ofTheTable) = (new Dictionary<string, bool>(names), new Dictionary<string, bool>(names)); // each qualifier is looked up once
        for (var i = start; i < tokens.Count; i++)
        {
            var (t, scope) = (tokens[i], open[^1]);
            if (t == "(")
            {
                if (IsUnknownFunction(i, scope)) given.Add((new Scope(), i)); // FROM json_each(x): it has columns of its own
                open.Add(new Scope { Function = Bare(i - 1), Names = GivesNames(i, scope), InFrom = IsTable(i, scope) });
                continue;
            }
            if (t == ")") { if (open.Count > 1) open.RemoveAt(open.Count - 1); continue; }
            if (t == ",") scope.Argument++;
            else if (Is(i, "WITH")) scope.With |= i == start + 1 || At(i - 1) is "" or "(" or ";" || Is(i - 1, "AS") || Is(i - 1, "RETURN"); // not `timestamp with time zone`
            else if (Is(i, "SELECT")) (scope.Selects, scope.InList, scope.InFrom, scope.Options, scope.First) = (true, true, false, false, FirstItem(i + 1));
            else if (Is(i, "FROM")) { if (IsClause(i, scope)) (scope.InList, scope.InFrom) = (false, true); }
            else if (EndsTheClause.Contains(t) && !(Is(i, "GROUP") && !Is(i + 1, "BY"))) scope.InList = scope.InFrom = scope.Options = false; // WITHIN GROUP (…) ends nothing
            else if (Is(i, "FOR") && (Is(i + 2, "PATH") || Is(i + 2, "AUTO") || Is(i + 2, "RAW") || Is(i + 2, "EXPLICIT"))) scope.Options = true;
            if (t is ['\'' or '"', _, .., _] && Is(i - 1, "AS") && t[1..^1].Equals(column, StringComparison.OrdinalIgnoreCase)) given.Add((scope, i)); // AS 'total'
            if (scope.Options || !t.Contains(Mark, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Bare(i).Equals(Mark, StringComparison.OrdinalIgnoreCase)) return true; // a routine's whole body in one token

            var first = i; // of a name in parts: s.t.total
            while (At(first - 1) == "." && first >= 2) first -= 2;
            var (whole, called) = (first == i, At(i + 1) == "." && At(i + 3) == "(");
            Place Here() => new(i, [.. open.Where(s => s.InList)], open.FindLast(s => s.Selects));

            if (At(first - 1) is "::" or ":::" || (Is(first - 1, "AS") && IsCast(scope.Function)) || IsIntervalUnit(i)) continue; // a type, a unit
            if (At(i - 1) is "(" or "," && (d.IsWordArgument(scope.Function, scope.Argument) || (scope.Function.Equals("EXTRACT", StringComparison.OrdinalIgnoreCase) && Is(i + 1, "FROM")))) continue;
            if (At(i + 1) is "=>" or ":=") continue; // an argument's name
            if (scope is { With: true, Selects: false } && (Is(i + 1, "AS") || At(i + 1) == "(") && (At(i - 1) == "," || Is(i - 1, "WITH") || Is(i - 1, "RECURSIVE"))) { isTable = true; continue; } // WITH total AS (…)
            if (!called && IsTable(first, scope)) { isTable |= At(i + 1) != "."; continue; }
            if (At(i + 1) == "(" && At(i + 2) != "+") { isTable |= scope.InFrom && (At(i - 1) == ")" || Is(i - 1, "AS") || Is(i - 1, "ORDINALITY")); continue; } // a function, or … AS total(k, v)
            if (At(i + 1) == ".")
            {
                if (whole) { if (!SchemaIs(column)) parts.Add(Here()); else maybe |= At(i + 3) != "."; } // else total.t.id: a schema
                else if (!IsSchema(Bare(i - 2))) qualified.Add(Bare(i - 2)); // t.total.value(…)
                else if (OfTheTable(Bare(i - 2))) maybe = true; // else s.total.id: a table
                continue;
            }
            if (!whole) { if (OfTheTable(Bare(i - 2)) || !IsSchema(Bare(i - 2)) || m.References.Any(r => names.Equals(r.Name, Bare(i - 2)))) qualified.Add(Bare(i - 2)); continue; }
            if (Is(i - 1, "DECLARE") || Is(i - 1, "INTO") || IsParameter(i, scope)) { given.Add((new Scope(), i)); maybe = true; continue; } // a variable: seen everywhere
            if (Is(i - 1, "AS") || (scope.Names && At(i - 1) is "(" or "," && (At(i + 1) is "," or ")" || IsName(i + 1))) || At(i - 2) == ".") { given.Add((scope, i)); isTable |= scope.InFrom; continue; } // a.amount total
            var item = scope.InList && (i == scope.First || At(i - 1) == ",");
            var behind = At(i - 1);
            if (item && At(i + 1) == "=") { given.Add((scope, i)); maybe = true; } // SQL Server: total = a.amount
            else if (At(i + 1) is ['\'', ..]) maybe = true; // DATE '2026-12-27'
            else if (item || Before.Contains(behind) || (Operators.Contains(behind) && EndsAValue(i - 2)) || (Is(i - 1, "FROM") && (!scope.InFrom || Is(i - 2, "DISTINCT"))) || (Is(i - 1, "WITH") && Is(i - 2, "START"))) plain.Add(Here());
            else if (Is(i - 1, "FOR") && Is(i + 1, "IN")) { if (scope.Function.Equals("UNPIVOT", StringComparison.OrdinalIgnoreCase)) given.Add((new Scope(), i)); else plain.Add(Here()); } // PIVOT (… FOR total IN (…))
            else if (Is(i - 1, "INTERVAL") && IsName(i + 1) && !Is(i + 1, "FROM") && !Is(i + 1, "AS")) plain.Add(Here()); // INTERVAL total DAY
            else if (EndsAValue(i - 1)) { given.Add((scope, i)); (maybe, isTable) = (true, isTable || scope.InFrom); }
            else plain.Add(Here());
        }

        if (!isTable) plain.AddRange(parts);
        // A list does not see its own names. MySQL lets a SELECT inside it see those in front of it; it is a doubt everywhere.
        if (plain.Exists(p => given.TrueForAll(g => p.Lists.Contains(g.By) && (g.At > p.At || g.By == p.Select)))) return true;
        if (qualified.Count > 0 && (given.Count == 0 || qualified.Any(OfTheTable))) return true;
        return maybe || plain.Count > 0 || qualified.Count > 0 ? false : null;

        static bool IsCast(string function) => function.EndsWith("CAST", StringComparison.OrdinalIgnoreCase) || function.EndsWith("PARSE", StringComparison.OrdinalIgnoreCase);

        // A name or a keyword, not an operator or a value.
        bool IsName(int i) => At(i) is [var c, ..] && (char.IsLetter(c) || c is '_' or '#' or '"' or '`' || At(i) is ['[', _, ..]);

        // Behind it a name is an alias, unless it is one of the words above.
        bool EndsAValue(int i) => !Before.Contains(At(i)) && (IsName(i) || At(i) is [')' or ']' or '\'' or (>= '0' and <= '9'), ..] or ['@' or '$', .., (>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_']);

        // MySQL: INTERVAL 1 DAY.
        bool IsIntervalUnit(int i) => Is(i - 2, "INTERVAL") && At(i - 1) != "(" && EndsAValue(i - 1) && d.IsWordArgument("INTERVAL", 1);

        // f(total integer), RETURNS @r TABLE (id int, total int)
        bool IsParameter(int i, Scope scope) => m.Kind is ModuleKind.Function or ModuleKind.Procedure && !scope.InList && (At(i - 1) is "(" or "," || Is(i - 1, "IN"))
            && IsName(i + 1) && !Behind.Contains(At(i + 1)) && (scope.Function.Equals("TABLE", StringComparison.OrdinalIgnoreCase) || !open.Exists(s => s.Selects));

        // FROM starts the clause: not in EXTRACT(year FROM x) or x IS DISTINCT FROM y.
        bool IsClause(int i, Scope scope) => !Is(i - 1, "DISTINCT") && (open.Count == 1 || scope.Selects || Is(i - 1, "DELETE"));

        // What starts here is a table (or the bracket around some).
        bool IsTable(int i, Scope scope) => Is(i - 1, "APPLY") || (scope.InFrom && (At(i - 1) is "," or "(" || Is(i - 1, "JOIN") || Is(i - 1, "STRAIGHT_JOIN") || Is(i - 1, "ONLY") || Is(i - 1, "LATERAL") || (Is(i - 1, "FROM") && !Is(i - 2, "DISTINCT"))));

        // The bracket at i belongs to a function in FROM that does not say its columns behind it: FROM json_each(x) j, not f(x) AS j(k, v).
        bool IsUnknownFunction(int i, Scope scope)
        {
            var name = i - 1;
            while (At(name - 1) == "." && name >= 2) name -= 2;
            if (!IsName(i - 1) || NoNames.Contains(At(i - 1)) || !IsTable(name, scope)) return false;
            var end = Past(i);
            if (Is(end, "WITH") && Is(end + 1, "ORDINALITY")) end += 2;
            else if (Is(end, "WITH")) return false; // OPENJSON(x) WITH (…)
            if (Is(end, "AS")) end++;
            return !(IsName(end) && At(end + 1) == "(" && !NoNames.Contains(At(end)));
        }

        // The bracket at i holds names: AS v(…), WITH c(…) AS, (…) v(…), OPENJSON(…) WITH (…), JSON_TABLE(… COLUMNS (…)), PIVOT (… IN (…)).
        bool GivesNames(int i, Scope scope)
        {
            if (Is(i - 1, "COLUMNS") || Is(i - 1, "UNPIVOT") || (Is(i - 1, "WITH") && At(i - 2) == ")") || (Is(i - 1, "IN") && scope.Function.Equals("PIVOT", StringComparison.OrdinalIgnoreCase))) return true;
            if (!IsName(i - 1) || Before.Contains(At(i - 1)) || Operators.Contains(At(i - 1)) || NoNames.Contains(At(i - 1)) || Is(i + 1, "SELECT") || Is(i + 1, "WITH")) return false;
            return Is(i - 2, "AS") || Is(i - 2, "ORDINALITY") || (scope.InFrom && At(i - 2) == ")") || (scope is { With: true, Selects: false } && (At(i - 2) == "," || Is(i - 2, "WITH") || Is(i - 2, "RECURSIVE")));
        }

        int FirstItem(int i)
        {
            while (Is(i, "DISTINCT") || Is(i, "ALL") || Is(i, "UNIQUE") || Is(i, "STRAIGHT_JOIN") || Is(i, "HIGH_PRIORITY")) i++;
            if (Is(i, "ON") && At(i + 1) == "(") return Past(i + 1);
            if (!Is(i, "TOP") || At(i + 1) is not (['(' or '@', ..] or [>= '0' and <= '9', ..])) return i;
            i = Past(i + 1);
            if (Is(i, "PERCENT")) i++;
            return Is(i, "WITH") && Is(i + 1, "TIES") ? i + 2 : i;
        }
        // Behind this token, or behind the bracket it opens.
        int Past(int i)
        {
            if (At(i) != "(") return i + 1;
            for (var depth = 0; i < tokens.Count; i++)
                if (At(i) == "(") depth++;
                else if (At(i) == ")" && --depth == 0) return i + 1;
            return i;
        }

        bool SchemaIs(string name) => names.Equals(name, m.Schema) || m.References.Any(r => names.Equals(name, r.Schema));

        // A schema has a point behind it wherever it stands; an alias of the same name does not where it is given.
        bool IsSchema(string name)
        {
            if (schemas.TryGetValue(name, out var known)) return known;
            var schema = SchemaIs(name);
            for (var i = start; schema && i < tokens.Count; i++) schema = At(i + 1) == "." || !names.Equals(Bare(i), name);
            return schemas[name] = schema;
        }

        // The table's name, or what stands behind it: its alias.
        bool OfTheTable(string qualifier)
        {
            if (ofTheTable.TryGetValue(qualifier, out var known)) return known;
            var found = names.Equals(qualifier, table);
            for (var i = start; !found && i < tokens.Count; i++) found = names.Equals(Bare(i), table) && names.Equals(Bare(Is(i + 1, "AS") ? i + 2 : i + 1), qualifier);
            return ofTheTable[qualifier] = found;
        }
    }
}
