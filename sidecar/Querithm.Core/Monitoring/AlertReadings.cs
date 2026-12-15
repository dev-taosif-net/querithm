using System.Globalization;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Monitoring;

/// <summary>
/// Turns the monitor's reads into what the alert rules judge (B9). Pure. Messages hold numbers, session ids and the names of
/// server objects (database, replica, slot) — never query text, logins, hosts or programs.
/// </summary>
public static class AlertReadings
{
    /// <summary>The longest wait on another session, as the server measured it.</summary>
    /// <param name="hidden">Why this login does not see every session; null = it does. Nothing blocked among its own says nothing about the rest.</param>
    public static AlertInput Blocked(IReadOnlyList<ActivityRow> rows, string? hidden = null)
    {
        ActivityRow? worst = null;
        var count = 0;
        foreach (var r in rows)
        {
            if (r.BlockedBy.Length == 0 && r.BlockedByNote == null) continue;
            count++;
            if (r.WaitMs != null && (worst == null || r.WaitMs > worst.WaitMs)) worst = r;
        }
        if (count == 0) return NothingSeen(hidden);
        if (worst == null) return AlertInput.Missing("The server does not report how long the blocked sessions have waited.");
        var by = worst.BlockedBy.Length > 0 ? $" by session {Id(worst.BlockedBy[0])}" : "";
        return new([new AlertReading("", worst.WaitMs!.Value / 1000.0,
            $"Session {Id(worst.Key.Id)} has been blocked{by} for {Duration(worst.WaitMs.Value)} ({Count(count, "blocked session")}).", SessionId: worst.Key.Id)]);
    }

    /// <summary>Sessions others wait on that are idle with an open transaction: nothing they run will end it.</summary>
    public static AlertInput IdleHeads(IReadOnlyList<ActivityRow> rows, string? hidden = null)
    {
        if (!rows.Any(r => r.BlockedBy.Length > 0)) return NothingSeen(hidden);
        var heads = BlockingGraph.Build(rows).HeadBlockers.ToHashSet();
        var idle = rows.Where(r => heads.Contains(r.Key.Id) && Idle(r)).ToList();
        if (idle.Count > 0 && idle.All(r => r.StateChangeMs == null)) return AlertInput.Missing("The server does not report how long the blocking sessions have been idle.");
        return new([.. idle.Where(r => r.StateChangeMs != null).Select(r => new AlertReading(
            $"{Id(r.Key.Id)}|{r.Key.Instance}", r.StateChangeMs!.Value / 1000.0,
            $"Session {Id(r.Key.Id)} blocks {Count(BlockingGraph.VictimCount(rows, r.Key.Id), "session")} and has been idle with an open transaction for {Duration(r.StateChangeMs.Value)}.",
            SessionId: r.Key.Id))]);
    }

    static AlertInput NothingSeen(string? hidden) => hidden == null ? AlertInput.None : new([], Note: hidden, Blind: true);

    /// <summary>The same test as the webview's isSleepingWithTx.</summary>
    static bool Idle(ActivityRow r) => (r.Status == "sleeping" || r.Status.StartsWith("idle in transaction", StringComparison.Ordinal)) && r.OpenTx > 0;

    public static AlertInput Cpu(MetricSample sample)
    {
        var cpu = sample.Values.FirstOrDefault(v => v.Key == "cpu");
        return cpu?.Value is { } v
            ? new([new AlertReading("", v, $"CPU is at {v.ToString("0", CultureInfo.InvariantCulture)}%.")])
            : AlertInput.Missing(cpu?.Note ?? "The server does not report its CPU to this login.");
    }

    public static AlertInput Deadlocks(int fresh) => fresh == 0 ? AlertInput.None : new([new AlertReading("", fresh, $"{Count(fresh, "new deadlock")}.")]);

    /// <summary>Engines that only count deadlocks: how many more than at the previous tick.</summary>
    public static AlertInput DeadlockCounter(MetricSample sample)
    {
        var d = sample.Values.FirstOrDefault(v => v.Key == "deadlocks");
        return d?.Value is { } v ? Deadlocks((int)Math.Min(v, int.MaxValue)) : AlertInput.Missing(d?.Note ?? "The server does not report a deadlock counter.");
    }

    public static AlertInput Health(AlertRuleKind rule, IReadOnlyList<HealthSample> samples)
    {
        var kind = rule switch
        {
            AlertRuleKind.ReplicaLag => HealthKind.ReplicaLag,
            AlertRuleKind.ReplicationSlot => HealthKind.ReplicationSlot,
            AlertRuleKind.TransactionIdAge => HealthKind.TransactionIdAge,
            AlertRuleKind.LogSpace => HealthKind.LogSpace,
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };
        var of = samples.Where(s => s.Kind == kind).ToList();
        // A state the server itself calls critical (a lost slot, a suspended replica) counts whatever its number says.
        var judged = of.Where(s => s.Value != null || s.State == HealthLevel.Critical).ToList();
        var unread = of.Except(judged).ToList();
        // No subject and the server's own "info": it was read and there is none (the last slot was dropped), which ends an
        // alert. Anything else without a value could not be judged, which changes nothing.
        if (judged.Count == 0 && unread.Count > 0 && unread.All(s => s is { Subject: "", State: HealthLevel.Info })) return AlertInput.None with { Note = unread[0].Note };
        if (unread.FirstOrDefault(s => s.Subject == "" && s.State != HealthLevel.Info) is { } failed) return AlertInput.Missing(failed.Note ?? "Server health could not be read.");
        if (judged.Count == 0 && unread.Count > 0) return AlertInput.Missing(unread.First(s => s.Subject != "").Note ?? "The server does not report it.");
        return new([.. judged.Select(s => new AlertReading(s.Subject, kind == HealthKind.ReplicaLag ? s.Value / 1000.0 : s.Value, Say(s), s.State == HealthLevel.Critical ? true : null))], Unread: [.. unread.Select(s => s.Subject)], Note: Partly(unread.Count));
    }

    static string Say(HealthSample s) => s switch
    {
        { State: HealthLevel.Critical } or { Value: null } => $"{s.Subject}: {s.Note}",
        { Kind: HealthKind.ReplicaLag, Value: { } v } => $"Replica {s.Subject} is {Duration((long)v)} behind.",
        { Kind: HealthKind.ReplicationSlot, Value: { } v } => $"Replication slot {s.Subject} keeps {Bytes(v)} of WAL.",
        { Kind: HealthKind.TransactionIdAge, Value: { } v } => $"The oldest transaction ID of database {s.Subject} is {v.ToString("N0", CultureInfo.InvariantCulture)} transactions old.",
        { Value: { } v } => $"The transaction log of {s.Subject} is {v.ToString("0", CultureInfo.InvariantCulture)}% full.",
    };

    public static AlertInput QueryStores(IReadOnlyList<QueryStoreDatabase> databases)
    {
        var unread = databases.Where(d => d.State is QueryStoreState.NotChecked or QueryStoreState.Inaccessible).ToList();
        if (unread.Count > 0 && unread.Count == databases.Count) return AlertInput.Missing(unread[0].Reason ?? "No database's Query Store could be read.");
        return new([.. databases.Where(d => d.StoppedCollecting).Select(d => new AlertReading(d.Name, null, $"Query Store of {d.Name} stopped collecting: {d.Reason}", Over: true))], Unread: [.. unread.Select(d => d.Name)], Note: Partly(unread.Count));
    }

    /// <summary>The rest was judged: the rule has a state, and says what it does not cover.</summary>
    static string? Partly(int unread) => unread == 0 ? null : $"{unread.ToString(CultureInfo.InvariantCulture)} could not be checked; the others were.";

    public static AlertInput ConnectionLost() => new([new AlertReading("", null, "The monitor lost its connection to the server.", Over: true)]);

    static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
    static string Count(int n, string what) => $"{n.ToString(CultureInfo.InvariantCulture)} {what}{(n == 1 ? "" : "s")}";

    internal static string Duration(long ms)
    {
        var s = ms / 1000;
        return s < 60 ? $"{s} s" : s < 3_600 ? $"{s / 60} min {s % 60} s" : s < 86_400 ? $"{s / 3_600} h {s % 3_600 / 60} min" : $"{s / 86_400} d {s % 86_400 / 3_600} h";
    }

    internal static string Bytes(double n)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB", "PB"];
        var i = 0;
        while (n >= 1024 && i < u.Length - 1) { n /= 1024; i++; }
        return $"{n.ToString(i == 0 || n >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture)} {u[i]}";
    }
}
