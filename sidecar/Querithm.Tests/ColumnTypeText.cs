using Querithm.Contract;

namespace Querithm.Tests;

static class ColumnTypeText
{
    /// <summary>
    /// The type a completion row says: of a column's `int NOT NULL PK · o: dbo.Orders` the `int` (null where the row has only
    /// its source), any other kind's detail as it is. The whole text of a column's row: Tier2ColumnRowTests.
    /// </summary>
    public static string? TypeText(this CompletionItem i)
    {
        if (i.Kind != CompletionKind.Column || i.Detail is not { } d) return i.Detail;
        var source = d.IndexOf(" · ", StringComparison.Ordinal);
        if (source < 0) return null;
        var type = d[..source];
        foreach (var end in (string[])[" NOT NULL PK", " NOT NULL", " NULL PK", " NULL"])
            if (type.EndsWith(end, StringComparison.Ordinal)) return type[..^end.Length];
        return type;
    }
}
