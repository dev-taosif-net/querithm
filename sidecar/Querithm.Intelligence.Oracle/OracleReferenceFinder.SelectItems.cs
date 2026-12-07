using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.Oracle;

public sealed partial class OracleReferenceFinder
{
    /// <summary>On the finder's own code tokens (hints and comments are not code): see <see cref="SelectItems"/>.</summary>
    public IReadOnlySet<int> UnaliasedSelectItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : SelectItems.UnaliasedOutputColumns(Code(text), offsets);

    /// <summary>On the same tokens: see <see cref="SelectItems.SetOperationOrderItems"/>.</summary>
    public IReadOnlySet<int> SetOperationOrderItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : SelectItems.SetOperationOrderItems(Code(text), offsets);

    static List<PgToken> Code(string text)
    {
        var code = new List<PgToken>();
        foreach (var t in Flatten(text))
        {
            var pg = ToPg(t);
            if (!pg.IsTrivia) code.Add(pg);
        }
        return code;
    }
}
