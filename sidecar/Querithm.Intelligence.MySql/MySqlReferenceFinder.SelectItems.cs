using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.MySql;

public sealed partial class MySqlReferenceFinder
{
    /// <summary>On the finder's own tokens (optimizer hints dropped with the comments): see <see cref="SelectItems"/>.</summary>
    public IReadOnlySet<int> UnaliasedSelectItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : SelectItems.UnaliasedOutputColumns(Code(text), offsets);

    /// <summary>On the same tokens: see <see cref="SelectItems.SetOperationOrderItems"/>.</summary>
    public IReadOnlySet<int> SetOperationOrderItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : SelectItems.SetOperationOrderItems(Code(text), offsets);

    /// <summary>On the same tokens: see <see cref="SelectItems.Facts"/>.</summary>
    public SelectListFacts? SelectList(string text, IReadOnlyCollection<int> offsets)
    {
        var (items, naming, columnList, orderByAlias) = SelectItems.Facts(Code(text), offsets);
        return new SelectListFacts(items, naming, columnList, orderByAlias);
    }

    List<PgToken> Code(string text)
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
