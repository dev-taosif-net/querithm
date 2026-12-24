using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// What the protocol client has to know of a statement before it sends it, read from its tokens once: the client itself
/// reads no CQL.
/// </summary>
/// <param name="Writes">True for a write, false for a read, null when the text does not say (a first word CQL does not have): <see cref="CqlClassifier.ReadEffect"/>'s answer.</param>
/// <param name="Aggregate">
/// The table of a SELECT whose select list calls <c>count</c>, <c>sum</c>, <c>avg</c>, <c>min</c> or <c>max</c>, or an aggregate the caller
/// knows, as the text names it (no keyspace: the connection's); null for every other statement. The server reads all of an
/// aggregate's input within one time limit, in steps of the page size.
/// </param>
/// <param name="Batch">It is one <c>BEGIN BATCH … APPLY BATCH</c>.</param>
/// <param name="HasQuestionMarks">It has a <c>?</c> marker. The server names such a marker after its column, so the client cannot tell it from <c>:name</c>.</param>
/// <param name="HasMarkers">It has a marker of either kind: only then the server has to be asked for the markers' types.</param>
public sealed record CqlRequest(bool? Writes, bool Batch, (string? Keyspace, string Table)? Aggregate, bool HasQuestionMarks, bool HasMarkers)
{
    static readonly HashSet<string> Aggregates = new(["count", "sum", "avg", "min", "max"], StringComparer.Ordinal);

    /// <param name="isAggregate">
    /// Whether a user made an aggregate of this name in this keyspace (null: the connection's): its text cannot be told from a
    /// function's. Without an answer it counts as a function.
    /// </param>
    public static CqlRequest Read(string text, Func<string?, string, bool>? isAggregate = null)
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
            parts is [{ Batch: false }] ? AggregateOf(statements[0], isAggregate) : null,
            markers.Exists(m => m.Name == null),
            markers.Count > 0);
    }

    static (string? Keyspace, string Table)? AggregateOf(CqlStatement s, Func<string?, string, bool>? isAggregate)
    {
        if (s is not { Verb: "SELECT", Table: { } table }) return null;
        foreach (var clause in s.Clauses)
        {
            if (clause.Clause != CqlClause.Selection) continue;
            for (var i = clause.From + 1; i + 1 < clause.To; i++)
                if (Is(i + 1, "(") && CqlKeywords.IsName(s.Code[i]) && (IsNative(i) || IsMade(i))) return (table.Keyspace?.Name, table.Name.Name);
        }
        return null;

        string? KeyspaceOf(int i) => Is(i - 1, ".") && i >= 2 && CqlKeywords.IsName(s.Code[i - 2]) ? CqlTokenizer.NameOf(s.Code[i - 2]) : null;
        // Bare or as system.count: ks.count is a function of a user's.
        bool IsNative(int i) => Aggregates.Contains(CqlTokenizer.NameOf(s.Code[i])) && (!Is(i - 1, ".") || KeyspaceOf(i) == "system");
        // A bare name is looked for in the keyspace of the table.
        bool IsMade(int i) => isAggregate?.Invoke(KeyspaceOf(i) ?? table.Keyspace?.Name, CqlTokenizer.NameOf(s.Code[i])) == true;
        bool Is(int i, string punct) => i >= 0 && s.Code[i].Kind == PgTokenKind.Punct && s.Code[i].Text == punct;
    }
}
