using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// What the protocol client has to know of a statement before it sends it, read from its tokens once: the client itself
/// reads no CQL.
/// </summary>
/// <param name="Writes">True for a write, false for a read, null when the text does not say (a first word CQL does not have): <see cref="CqlClassifier.ReadEffect"/>'s answer.</param>
/// <param name="Aggregate">
/// The table of a SELECT whose select list calls <c>count</c>, <c>sum</c>, <c>avg</c>, <c>min</c> or <c>max</c>, as the text names it (no
/// keyspace: the connection's); null for every other statement. The server reads all of an aggregate's input within one time limit, in
/// steps of the page size. An aggregate a user made cannot be told from a function by its text.
/// </param>
/// <param name="Batch">It is one <c>BEGIN BATCH … APPLY BATCH</c>.</param>
/// <param name="HasQuestionMarks">It has a <c>?</c> marker. The server names such a marker after its column, so the client cannot tell it from <c>:name</c>.</param>
/// <param name="HasMarkers">It has a marker of either kind: only then the server has to be asked for the markers' types.</param>
public sealed record CqlRequest(bool? Writes, bool Batch, (string? Keyspace, string Table)? Aggregate, bool HasQuestionMarks, bool HasMarkers)
{
    static readonly HashSet<string> Aggregates = new(["count", "sum", "avg", "min", "max"], StringComparer.Ordinal);

    public static CqlRequest Read(string text)
    {
        var errors = new List<CqlLexError>();
        var tokens = CqlTokenizer.Tokenize(text, errors);
        var parts = CqlScript.Split(tokens);
        var statements = parts.ConvertAll(p => CqlStatement.Read(p.Code));
        var effect = WriteEffect.Possible; // of an empty text
        for (var i = 0; i < parts.Count; i++)
        {
            var own = CqlClassifier.EffectOf(parts[i], statements[i], errors.Count > 0);
            if (i == 0 || own > effect) effect = own;
        }
        var markers = CqlMarkers.Find(tokens);
        return new(
            effect == WriteEffect.Possible ? null : effect == WriteEffect.Write,
            parts is [{ Batch: true }],
            parts is [{ Batch: false }] ? AggregateOf(statements[0]) : null,
            markers.Exists(m => m.Name == null),
            markers.Count > 0);
    }

    static (string? Keyspace, string Table)? AggregateOf(CqlStatement s)
    {
        if (s is not { Verb: "SELECT", Table: { } table }) return null;
        foreach (var clause in s.Clauses)
        {
            if (clause.Clause != CqlClause.Selection) continue;
            for (var i = clause.From + 1; i + 1 < clause.To; i++)
                if (Is(i + 1, "(") && CqlKeywords.IsName(s.Code[i]) && Aggregates.Contains(CqlTokenizer.NameOf(s.Code[i])) && IsNative(i))
                    return (table.Keyspace?.Name, table.Name.Name);
        }
        return null;

        // Bare or as system.count: ks.count is a function of a user's.
        bool IsNative(int i) => !Is(i - 1, ".") || (i >= 2 && CqlKeywords.IsName(s.Code[i - 2]) && CqlTokenizer.NameOf(s.Code[i - 2]) == "system");
        bool Is(int i, string punct) => i >= 0 && s.Code[i].Kind == PgTokenKind.Punct && s.Code[i].Text == punct;
    }
}
