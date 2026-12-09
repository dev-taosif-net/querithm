namespace Querithm.Contract.Providers;

/// <summary>
/// Object ids an engine makes itself (a hash of database, kind and name, where the catalog has no numeric id): the webview
/// reads them as JavaScript numbers, exact only up to 2^53 − 1, so a larger id came back rounded and matched no object
/// (meta.objects after an incremental refresh, 2026-12-09). Such ids keep their low 53 bits.
/// </summary>
public static class ObjectIds
{
    /// <summary>2^53 − 1: the largest integer a JavaScript number holds exactly.</summary>
    public const long MaxSafe = (1L << 53) - 1;

    /// <summary>A hash made into an object id the webview holds exactly (non-negative, at most <see cref="MaxSafe"/>).</summary>
    public static long Safe(long hash) => hash & MaxSafe;
}
