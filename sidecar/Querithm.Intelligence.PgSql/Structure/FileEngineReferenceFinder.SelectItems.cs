namespace Querithm.Intelligence.PgSql.Structure;

public sealed partial class FileEngineReferenceFinder
{
    /// <summary>
    /// On the engine's own code tokens: see <see cref="SelectItems"/>. DuckDB creates its views again from their rewritten
    /// text; SQLite rewrites them itself (its rename renames the output column too, and the preview says so).
    /// </summary>
    public IReadOnlySet<int> UnaliasedSelectItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : SelectItems.UnaliasedOutputColumns(Read(text).Toks, offsets);

    /// <summary>On the same tokens: see <see cref="SelectItems.SetOperationOrderItems"/>.</summary>
    public IReadOnlySet<int> SetOperationOrderItems(string text, IReadOnlyCollection<int> offsets) =>
        offsets.Count == 0 ? new HashSet<int>() : SelectItems.SetOperationOrderItems(Read(text).Toks, offsets);
}
