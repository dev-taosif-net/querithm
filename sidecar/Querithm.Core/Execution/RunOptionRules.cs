using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;

namespace Querithm.Core.Execution;

/// <summary>
/// The options of one run that only some engines have (Phase D8, Cassandra's consistency levels and tracing), checked at the RPC
/// boundary before the guards. An engine without them refuses a value: a run that went on without it would let the user believe in
/// a level that was never sent. Null, and false for tracing, are fine everywhere.
/// </summary>
public static class RunOptionRules
{
    /// <summary>The levels of a lightweight transaction's condition: exactly these names.</summary>
    public static readonly string[] SerialLevels = ["SERIAL", "LOCAL_SERIAL"];

    /// <summary>Throws the reason a run with these options is refused. The value itself is not repeated: it is untrusted.</summary>
    public static void Check(ExecuteOptions options, EngineTraits engine)
    {
        if (!engine.ConsistencyAndTracing)
        {
            if (options.Consistency != null || options.SerialConsistency != null)
                throw new QuerithmException("unsupported", $"{engine.Name} has no consistency levels, so a run cannot ask for one. Only Cassandra has them.");
            if (options.Tracing == true)
                throw new QuerithmException("unsupported", $"{engine.Name} cannot trace the statements of a run for Querithm. Only Cassandra can.");
            return;
        }
        if (options.Consistency is { } level && !ProfileRules.ConsistencyLevels.Contains(level))
            throw QuerithmException.Invalid($"The consistency level must be one of {string.Join(", ", ProfileRules.ConsistencyLevels)}.");
        if (options.SerialConsistency is { } serial && !SerialLevels.Contains(serial))
            throw QuerithmException.Invalid($"The serial consistency level must be {string.Join(" or ", SerialLevels)}.");
    }
}
