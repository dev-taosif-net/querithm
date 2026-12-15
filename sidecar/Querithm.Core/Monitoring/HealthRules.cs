using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Monitoring;

/// <summary>
/// The level of each health measurement (B8). The thresholds are the ones ARCHITECTURE §12 documents; what the server says
/// about itself (<see cref="HealthSample.State"/>: a suspect database, a lost slot) goes before them. Pure, no I/O.
/// </summary>
public static class HealthRules
{
    /// <summary>(warning, critical) per kind; null where only the server's own state decides.</summary>
    public static (double Warning, double Critical)? Thresholds(HealthKind kind) => kind switch
    {
        HealthKind.ReplicaLag => (30_000, 300_000),                                   // ms behind the primary
        HealthKind.ReplicationSlot => (1L << 30, 10L << 30),                          // bytes of WAL kept for it
        HealthKind.TransactionIdAge => (500_000_000, 1_500_000_000),                  // of about 2.1 billion before wraparound
        HealthKind.LogSpace or HealthKind.TempdbSpace => (80, 95),                    // % of the size the files can reach
        HealthKind.Memory => (1, double.PositiveInfinity),                            // queries waiting for a memory grant
        HealthKind.Maintenance or HealthKind.DatabaseState => null,
        _ => null,
    };

    public static HealthLevel Level(HealthSample s)
    {
        if (s.State is { } said) return said;
        if (s.Kind == HealthKind.Maintenance) return HealthLevel.Info;
        if (s.Value is not { } v || double.IsNaN(v)) return HealthLevel.Unknown;
        if (Thresholds(s.Kind) is not var (warning, critical)) return HealthLevel.Ok;
        return v >= critical ? HealthLevel.Critical : v >= warning ? HealthLevel.Warning : HealthLevel.Ok;
    }

    static int Rank(HealthLevel l) => l switch { HealthLevel.Critical => 0, HealthLevel.Warning => 1, HealthLevel.Unknown => 2, HealthLevel.Info => 3, _ => 4 };

    /// <summary>The cards of one read, the worst first, then by kind, value and name; at most <paramref name="max"/>.</summary>
    public static (HealthCard[] Cards, int Total) Cards(IReadOnlyList<HealthSample> samples, int max)
    {
        var cards = samples.Select(s => new HealthCard { Kind = s.Kind, Subject = s.Subject, Level = Level(s), Value = s.Value, Unit = s.Unit, Note = s.Note })
            .OrderBy(c => Rank(c.Level)).ThenBy(c => c.Kind).ThenByDescending(c => c.Value ?? double.MinValue).ThenBy(c => c.Subject, StringComparer.Ordinal).ToArray();
        return (cards.Length > max ? cards[..max] : cards, cards.Length);
    }
}
