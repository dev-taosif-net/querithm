using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>How an engine writes a lambda, whose parameters are no columns.</summary>
public enum LambdaSyntax
{
    None,
    /// <summary>ClickHouse: <c>x -> …</c>, <c>(x, y) -> …</c>; the arrow is nothing else.</summary>
    Arrow,
    /// <summary>DuckDB: the same inside a call of a function that takes one, elsewhere the arrow reads JSON (<c>c -> '$.a'</c>, <c>c -> key</c>); and <c>lambda x, y: …</c>.</summary>
    DuckDb,
}

public sealed partial class FileEngineReferenceFinder
{
    /// <summary>A lambda's parameters and the tokens [From, To) in which they hide a column of the same name.</summary>
    /// <param name="Sure">False where the arrow may also read JSON.</param>
    readonly record struct Lambda(int From, int To, HashSet<string> Names, bool Sure = true);

    static bool Opens(Doc d, int i) => d.P(i, "(") || d.P(i, "[") || d.P(i, "{");
    static bool Closes(Doc d, int i) => d.P(i, ")") || d.P(i, "]") || d.P(i, "}");

    /// <summary>The lambdas in [start, end), nested ones too.</summary>
    List<Lambda> Lambdas(Doc d, int start, int end, RefContext ctx)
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
            var sure = true;
            if (lambdas == LambdaSyntax.DuckDb)
            {
                if (TakesLambda(d, i, start, end, open, ctx) is not { } takes) continue; // reads JSON
                sure = takes;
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
            if (names.Count > 0) list.Add(new Lambda(from, BodyEnd(d, i + 1, end), names, sure));
        }
        return list;
    }

    /// <summary>
    /// DuckDB: whether the arrow at <paramref name="at"/> is a lambda's. It is in an argument, after the list, of a function that takes one;
    /// the catalog writes that argument in brackets, <c>list_transform(l, (x -> (x + 1)))</c>. In a macro's argument it may be one (false):
    /// the macro may hand it to such a function. Null anywhere else: DuckDB binds every other arrow to its JSON operator.
    /// </summary>
    bool? TakesLambda(Doc d, int at, int start, int end, Stack<int> open, RefContext ctx)
    {
        var part = at; // the arrow, then the brackets that hold it as a whole argument
        foreach (var b in open) // the innermost first
        {
            if (b <= start || !d.P(b, "(")) return null;
            if (d.P(b - 1, "(") || d.P(b - 1, ","))
            {
                var close = CloseOf(d, b, end);
                if (close + 1 < end && !d.P(close + 1, ")") && !d.P(close + 1, ",")) return null;
                part = b;
                continue;
            }
            var name = d.Name(b - 1);
            if (StatementStructure.DuckDbLambdas.Contains(name))
                // l.list_transform(x -> …) has its list in front, COLUMNS(c -> …) has none.
                return AfterComma(d, b, part) || d.P(b - 2, ".") || name.Equals("COLUMNS", StringComparison.OrdinalIgnoreCase) ? true : null;
            return ctx.SchemasOf(name).Count > 0 && !(at + 1 < end && d[at + 1].Kind is PgTokenKind.String or PgTokenKind.Number) ? false : null;
        }
        return null;
    }

    static bool AfterComma(Doc d, int open, int part)
    {
        var depth = 0;
        for (var i = open + 1; i < part; i++)
            if (Opens(d, i)) depth++;
            else if (Closes(d, i)) depth--;
            else if (depth == 0 && d.P(i, ",")) return true;
        return false;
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
