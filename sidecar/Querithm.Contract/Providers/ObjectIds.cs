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

    /// <summary>
    /// FNV-1a over the parts' UTF-8, 63 bits: a stable, positive id or marker (SQLite, DuckDB, MySQL / TiDB, ClickHouse).
    /// Each part is preceded by its byte length (a null part by a length no text has), so no two lists of parts share their
    /// bytes: a separator byte between parts let ("a\u001F", "b") and ("a", "\u001Fb") hash alike (OPEN-ITEMS 2026-12-09).
    /// </summary>
    public static long Hash(params string?[] parts)
    {
        var h = 14695981039346656037UL;
        Span<byte> buffer = stackalloc byte[256];
        foreach (var part in parts)
        {
            var length = part == null ? uint.MaxValue : (uint)System.Text.Encoding.UTF8.GetByteCount(part);
            for (var shift = 0; shift < 32; shift += 8) { h ^= (byte)(length >> shift); h *= 1099511628211UL; }
            if (part == null) continue;
            var bytes = length <= buffer.Length ? buffer[..(int)length] : new byte[length];
            System.Text.Encoding.UTF8.GetBytes(part, bytes);
            foreach (var b in bytes) { h ^= b; h *= 1099511628211UL; }
        }
        return (long)(h & long.MaxValue);
    }
}
