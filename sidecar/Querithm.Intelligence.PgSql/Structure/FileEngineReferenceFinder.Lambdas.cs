namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>How an engine writes a lambda, whose parameters are no columns.</summary>
public enum LambdaSyntax
{
    None,
    /// <summary>ClickHouse: <c>x -> …</c>, <c>(x, y) -> …</c>; the arrow is nothing else.</summary>
    Arrow,
    /// <summary>DuckDB: the same, but an arrow may also read JSON (<c>c -> '$.a'</c>), and <c>lambda x, y: …</c>.</summary>
    DuckDb,
}

public sealed partial class FileEngineReferenceFinder
{
    /// <summary>A lambda's parameters and the tokens [From, To) in which they hide a column of the same name.</summary>
    readonly record struct Lambda(int From, int To, HashSet<string> Names);

    static bool Opens(Doc d, int i) => d.P(i, "(") || d.P(i, "[") || d.P(i, "{");
    static bool Closes(Doc d, int i) => d.P(i, ")") || d.P(i, "]") || d.P(i, "}");

    /// <summary>The lambdas in [start, end), nested ones too.</summary>
    List<Lambda> Lambdas(Doc d, int start, int end)
    {
        var list = new List<Lambda>();
        if (lambdas == LambdaSyntax.None) return list;
        var open = new Stack<int>();
        for (var i = start; i < end; i++)
        {
            if (Opens(d, i)) { open.Push(i); continue; }
            if (Closes(d, i)) { open.TryPop(out _); continue; }
            if (lambdas == LambdaSyntax.DuckDb && d[i].Is("LAMBDA") && i + 1 < end && IsIdent(d[i + 1]))
            {
                // lambda x, y: …  ("x:y" reads as x and one parameter token)
                var own = new HashSet<string>(N);
                var k = i + 1;
                for (; k < end && (IsIdent(d[k]) || d.P(k, ",")); k++)
                    if (IsIdent(d[k])) own.Add(d.Name(k));
                if (k < end && (d.P(k, ":") || d[k].Kind == PgTokenKind.Param)) list.Add(new Lambda(i, BodyEnd(d, k + 1, end), own));
                continue;
            }
            if (d[i].Kind != PgTokenKind.Operator || !d[i].Text.StartsWith("->", StringComparison.Ordinal) || d[i].Text.StartsWith("->>", StringComparison.Ordinal) || i == start) continue;
            if (lambdas == LambdaSyntax.DuckDb)
            {
                if (open.Count == 0) continue;
                var takesLambda = open.Peek() > start && StatementStructure.DuckDbLambdas.Contains(d[open.Peek() - 1].Text);
                if (!takesLambda && i + 1 < end && d[i + 1].Kind is PgTokenKind.String or PgTokenKind.Number) continue; // reads JSON
            }
            var names = new HashSet<string>(N);
            var from = i - 1;
            if (IsIdent(d[from])) names.Add(d.Name(from));
            else if (d.P(from, ")"))
            {
                for (from--; from >= start && !d.P(from, "("); from--)
                    if (IsIdent(d[from])) names.Add(d.Name(from));
                    else if (!d.P(from, ",")) break;
                if (from < start || !d.P(from, "(")) continue;
            }
            if (names.Count > 0) list.Add(new Lambda(from, BodyEnd(d, i + 1, end), names));
        }
        return list;
    }

    /// <summary>Where a lambda's body that starts at <paramref name="i"/> ends: the comma or bracket after it, its alias (WITH x -> x + 1 AS f), or the end.</summary>
    static int BodyEnd(Doc d, int i, int end)
    {
        var depth = 0;
        for (; i < end; i++)
        {
            if (Opens(d, i)) depth++;
            else if (Closes(d, i)) { if (--depth < 0) return i; }
            else if (depth == 0 && (d.P(i, ",") || d[i].Is("AS"))) return i;
        }
        return end;
    }
}
