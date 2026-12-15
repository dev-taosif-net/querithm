using Querithm.Contract;

namespace Querithm.Core.Monitoring;

/// <summary>
/// The alert rules (B9) in one exhaustive table: their units, limits and defaults, which engine can have them, and what the
/// monitor must read for them. Every rule is off until the user switches it on.
/// </summary>
public static class AlertRules
{
    /// <param name="Unit">Null: the rule judges a state, not a number, and its threshold is ignored.</param>
    /// <param name="HasFor">The value must stay over the threshold for a while first. Not for events (a deadlock), nor where the threshold already is a duration.</param>
    public sealed record Definition(AlertRuleKind Kind, string? Unit, double Min, double Max, double Default, int DefaultFor, bool HasFor);

    public const int MaxForSeconds = 3_600;

    public static readonly Definition[] All =
    [
        new(AlertRuleKind.BlockedSession, "seconds", 5, 3_600, 30, 0, HasFor: false),
        new(AlertRuleKind.IdleHeadBlocker, "seconds", 5, 3_600, 30, 0, HasFor: false),
        new(AlertRuleKind.Cpu, "percent", 10, 100, 90, 60, HasFor: true),
        new(AlertRuleKind.Deadlock, "count", 1, 1_000, 1, 0, HasFor: false),
        new(AlertRuleKind.ReplicaLag, "seconds", 5, 86_400, 60, 0, HasFor: true),
        new(AlertRuleKind.ReplicationSlot, "bytes", 1L << 20, 1L << 50, 10L << 30, 0, HasFor: true),
        new(AlertRuleKind.TransactionIdAge, "count", 1_000_000, 2_100_000_000, 1_000_000_000, 0, HasFor: true),
        new(AlertRuleKind.LogSpace, "percent", 10, 100, 90, 0, HasFor: true),
        new(AlertRuleKind.QueryStoreReadOnly, null, 0, 0, 0, 0, HasFor: false),
        new(AlertRuleKind.ConnectionLost, null, 0, 0, 0, 30, HasFor: true),
    ];

    public static Definition Of(AlertRuleKind kind) => All.First(d => d.Kind == kind);

    public static AlertRule Default(AlertRuleKind kind)
    {
        var d = Of(kind);
        return new AlertRule { Kind = kind, Enabled = false, Threshold = d.Default, ForSeconds = d.DefaultFor };
    }

    /// <summary>Why a rule cannot be stored as given (checked at the RPC boundary and again for what the store holds), or null.</summary>
    public static string? Invalid(AlertRule r)
    {
        if (!Enum.IsDefined(r.Kind)) return "Unknown alert rule.";
        var d = Of(r.Kind);
        if (d.Unit != null && !(double.IsFinite(r.Threshold) && r.Threshold >= d.Min && r.Threshold <= d.Max)) return $"The threshold of {r.Kind} must be {d.Min:0}–{d.Max:0}.";
        if (r.ForSeconds is < 0 or > MaxForSeconds) return $"An alert can wait 0–{MaxForSeconds} s before it fires.";
        return null;
    }

    /// <summary>What a rule without a threshold or a waiting time ignores is stored as its default.</summary>
    public static AlertRule Normalize(AlertRule r)
    {
        var d = Of(r.Kind);
        return r with { Threshold = d.Unit == null ? d.Default : r.Threshold, ForSeconds = d.HasFor ? r.ForSeconds : d.DefaultFor };
    }

    /// <summary>Why <paramref name="engine"/> cannot have the rule, or null. A login's missing permission is the rule's noData reason instead.</summary>
    public static string? Unavailable(Engine engine, AlertRuleKind kind)
    {
        var name = Sessions.ProfileRules.EngineName(engine);
        return kind switch
        {
            AlertRuleKind.ConnectionLost => null,
            AlertRuleKind.IdleHeadBlocker when engine is Engine.CockroachDb => "CockroachDB does not report how long a session has been idle.",
            AlertRuleKind.BlockedSession or AlertRuleKind.IdleHeadBlocker => engine switch
            {
                Engine.Mssql or Engine.Pg or Engine.MySql or Engine.Oracle or Engine.TiDb or Engine.CockroachDb => null,
                Engine.ClickHouse => "ClickHouse queries do not block each other with locks.",
                _ => NoRules(name),
            },
            AlertRuleKind.Cpu => engine switch
            {
                Engine.Mssql or Engine.Oracle => null,
                Engine.Pg or Engine.MySql or Engine.TiDb or Engine.ClickHouse or Engine.CockroachDb => $"{name} does not report the server's CPU from SQL.",
                _ => NoRules(name),
            },
            AlertRuleKind.Deadlock => engine switch
            {
                Engine.Mssql or Engine.TiDb or Engine.Pg or Engine.MySql => null,
                Engine.Oracle or Engine.ClickHouse or Engine.CockroachDb => $"Querithm reads no deadlocks on {name}.",
                _ => NoRules(name),
            },
            AlertRuleKind.ReplicaLag => engine is Engine.Mssql or Engine.Pg ? null : $"Querithm reads replication lag on SQL Server and PostgreSQL only, not on {name}.",
            AlertRuleKind.ReplicationSlot or AlertRuleKind.TransactionIdAge => engine is Engine.Pg ? null : $"This is a PostgreSQL measurement; {name} has none.",
            AlertRuleKind.LogSpace => engine is Engine.Mssql ? null : $"This is a SQL Server measurement; {name} has no such transaction log.",
            AlertRuleKind.QueryStoreReadOnly => engine is Engine.Mssql ? null : $"Query Store is a SQL Server feature; {name} has none.",
            _ => NoRules(name),
        };
    }

    static string NoRules(string engine) => $"Querithm has no activity monitor for {engine}.";

    // ---- what the monitor must read (jobs run for a rule even while their pane is off) ----

    public static bool NeedsSessions(AlertRuleKind k) => k is AlertRuleKind.BlockedSession or AlertRuleKind.IdleHeadBlocker;
    public static bool NeedsHealth(AlertRuleKind k) => k is AlertRuleKind.ReplicaLag or AlertRuleKind.ReplicationSlot or AlertRuleKind.TransactionIdAge or AlertRuleKind.LogSpace;
    /// <summary>Engines whose deadlocks are events (SQL Server's system_health, TiDB's CLUSTER_DEADLOCKS); the others only count them, in the overview.</summary>
    public static bool DeadlocksAreEvents(Engine e) => e is Engine.Mssql or Engine.TiDb;
    public static bool NeedsMetrics(Engine e, AlertRuleKind k) => k == AlertRuleKind.Cpu || (k == AlertRuleKind.Deadlock && !DeadlocksAreEvents(e));
}
