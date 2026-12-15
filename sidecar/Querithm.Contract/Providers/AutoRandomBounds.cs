namespace Querithm.Contract.Providers;

/// <summary>
/// TiDB's AUTO_RANDOM bounds (OPEN-ITEMS 2026-12-09): shard bits 1–15 and range bits 32–64; TiDB refuses others when the
/// script runs. One rule for the saved-file check (<c>SchemaFileChecks</c>) and the script writer (<c>MySqlSchemaCompare</c>).
/// </summary>
public static class AutoRandomBounds
{
    public static bool Within(int shardBits, int? rangeBits) => shardBits is >= 1 and <= 15 && rangeBits is null or (>= 32 and <= 64);
}
