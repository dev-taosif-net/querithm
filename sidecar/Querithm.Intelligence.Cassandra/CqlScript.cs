using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>One request of a script: a statement, or a whole <c>BEGIN … BATCH … APPLY BATCH</c>.</summary>
/// <param name="Code">Its tokens without blanks, comments and the ';' that ends it; never empty.</param>
/// <param name="End">Where the text to send ends. Past the last token only when a comment nothing closes follows it.</param>
/// <param name="Batch">It holds a <c>BEGIN [UNLOGGED | COUNTER] BATCH</c>.</param>
/// <param name="Closed">Its ';' or, for a batch, its <c>APPLY BATCH</c> is there.</param>
internal sealed record CqlPart(IReadOnlyList<PgToken> Code, int End, bool Batch, bool Closed)
{
    public int Start => Code[0].Offset;
}

/// <summary>
/// A script cut into the requests it is sent as (plan §6): the protocol takes one statement per request. On ';', except
/// that a batch runs to its <c>APPLY BATCH</c> — the ';' inside it separate its statements. BEGIN, BATCH and APPLY are
/// reserved words, so a name never looks like one of them. Two statements with no ';' between them stay one request, and
/// the server reports the error. Function bodies (<c>$$ … ; … $$</c>) are one token.
/// </summary>
internal static class CqlScript
{
    public static List<CqlPart> Split(IReadOnlyList<PgToken> tokens)
    {
        var parts = new List<CqlPart>();
        var code = new List<PgToken>();
        var batch = false;
        void Finish(bool closed)
        {
            if (code.Count > 0) parts.Add(new CqlPart(code, code[^1].Offset + code[^1].Length, batch, closed));
            code = [];
            batch = false;
        }
        for (var i = 0; i < tokens.Count; i++)
        {
            Tier2Cancellation.Check(i);
            var t = tokens[i];
            if (t.IsTrivia)
            {
                // `DELETE … WHERE id = 1 /* AND ck = 2`: without the open comment the text would run, and delete more than
                // the user reads. With it the server refuses the request.
                if (code.Count > 0 && CqlTokenizer.IsUnclosed(t))
                {
                    parts.Add(new CqlPart(code, t.Offset + t.Length, batch, false));
                    return parts;
                }
                continue;
            }
            if (t is { Kind: PgTokenKind.Punct, Text: ";" } && !batch)
            {
                Finish(true); // nothing after an APPLY BATCH: that ended its request already
                continue;
            }
            code.Add(t);
            if (!t.Is("BATCH") || code.Count < 2) continue;
            if (batch && code[^2].Is("APPLY")) Finish(true);
            // Wherever the BEGIN stands: after a statement without its ';' the batch's own statements must not go out one by one.
            else if (code[^2].Is("BEGIN") || (code.Count > 2 && code[^3].Is("BEGIN") && code[^2].Kind == PgTokenKind.Word)) batch = true;
        }
        Finish(false);
        return parts;
    }

    /// <summary>The words that start a statement; all are reserved, so inside a batch each one starts the next statement whether or not a ';' stands before it.</summary>
    static readonly HashSet<string> BatchVerbs = new(
        ["INSERT", "UPDATE", "DELETE", "SELECT", "DROP", "TRUNCATE", "ALTER", "CREATE", "GRANT", "REVOKE", "USE"], StringComparer.OrdinalIgnoreCase);

    static bool StartsInBatch(PgToken t) => t.Kind == PgTokenKind.Word && BatchVerbs.Contains(t.Text);

    /// <summary>
    /// The statements of a request, each without the ';' after it: one, or those inside the batch (what stands before BEGIN,
    /// a statement without its ';', comes first). The batch's own words belong to none.
    /// </summary>
    public static List<IReadOnlyList<PgToken>> Statements(CqlPart part)
    {
        if (!part.Batch) return [part.Code];
        var statements = new List<IReadOnlyList<PgToken>>();
        List<PgToken>? current = null;
        for (var i = 0; i < part.Code.Count; i++)
        {
            Tier2Cancellation.Check(i);
            var t = part.Code[i];
            if (t.Is("BEGIN") || t.Is("APPLY") || t is { Kind: PgTokenKind.Punct, Text: ";" }) current = null;
            else if (StartsInBatch(t) || (i == 0 && current == null)) statements.Add(current = [t]);
            else current?.Add(t);
        }
        return statements.ConvertAll(s => (IReadOnlyList<PgToken>)s);
    }

    /// <summary>
    /// What was written of the last statement of an unfinished request (completion): inside a batch only what follows its
    /// last ';' or statement word, empty where the next statement starts.
    /// </summary>
    public static IReadOnlyList<PgToken> LastStatement(CqlPart part)
    {
        if (!part.Batch) return part.Code;
        // The batch's own words, half written: APPLY, and BEGIN BATCH USING.
        if (part.Code[^1].Is("APPLY") || (part.Code.Count > 1 && part.Code[^1].Is("USING") && part.Code[^2].Is("BATCH"))) return [part.Code[^1]];
        for (var i = part.Code.Count - 1; i >= 0; i--)
        {
            var t = part.Code[i];
            if (t is { Kind: PgTokenKind.Punct, Text: ";" }) return [];
            // The words of the batch itself (BEGIN BATCH USING TIMESTAMP 1) are no statement.
            if (t.Is("BEGIN")) return [];
            if (StartsInBatch(t)) return part.Code.Skip(i).ToArray();
        }
        return [];
    }
}
