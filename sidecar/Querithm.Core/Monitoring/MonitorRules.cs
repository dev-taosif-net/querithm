using Querithm.Contract;

namespace Querithm.Core.Monitoring;

/// <summary>
/// The activity monitor's engine rules (Phase D0e) in one exhaustive table instead of SQL Server / else-PostgreSQL
/// branches: an engine that gains an activity provider must state its own rules here, never inherit one of these.
/// </summary>
public sealed record MonitorRules(
    /// <summary>Largest session id (SQL Server spids fit a smallint).</summary>
    long MaxSessionId,
    /// <summary>Cancelling a request needs the statement start the dialog showed (PostgreSQL cancels whatever runs now).</summary>
    bool CancelNeedsStatementStart,
    /// <summary>A wait type with this prefix is a lock wait when the dictionary does not know it.</summary>
    string LockWaitPrefix,
    /// <summary>Waits come from sampling each session's state per tick rather than server-wide counters.</summary>
    bool WaitsSampledPerTick,
    /// <summary>Lock object ids are resolved to names by a later catalog read.</summary>
    bool ResolvesLockObjectNames,
    /// <summary>A terminated session can linger in the session list (rolling back) and is remembered as terminated.</summary>
    bool RemembersTerminated,
    /// <summary>Wait types read "Class:Event" (PostgreSQL wait_event_type:wait_event), so the class drives the diagnosis.</summary>
    bool WaitTypeHasClass,
    /// <summary>Rows carry wait types: without them (ClickHouse) no finding may say a session is "on CPU" for want of a wait.</summary>
    bool ReportsWaits = true,
    /// <summary>A row is one running query, not a session (ClickHouse over HTTP): findings say "query", and its reads are rows read.</summary>
    bool RowsAreQueries = false)
{
    public static MonitorRules For(Engine engine) => engine switch
    {
        Engine.Mssql => new(MaxSessionId: 32_767, CancelNeedsStatementStart: false, LockWaitPrefix: "LCK_M_", WaitsSampledPerTick: false,
            ResolvesLockObjectNames: true, RemembersTerminated: true, WaitTypeHasClass: false),
        Engine.Pg => new(MaxSessionId: int.MaxValue, CancelNeedsStatementStart: true, LockWaitPrefix: "Lock:", WaitsSampledPerTick: true,
            ResolvesLockObjectNames: false, RemembersTerminated: false, WaitTypeHasClass: true),
        // MySQL / MariaDB: connection ids are 32-bit; KILL QUERY stops whatever runs now, so a cancel names the statement
        // (performance_schema EVENT_ID); InnoDB row waits are "wait/lock/…" instruments.
        Engine.MySql => new(MaxSessionId: int.MaxValue, CancelNeedsStatementStart: true, LockWaitPrefix: "wait/lock/", WaitsSampledPerTick: false,
            ResolvesLockObjectNames: false, RemembersTerminated: false, WaitTypeHasClass: false),
        // Oracle (D4 S12): SIDs are positive NUMBERs; ALTER SYSTEM CANCEL SQL stops the named SQL_ID of whatever execution runs
        // now, so a cancel names the execution (SQL_ID:SQL_EXEC_ID); row and table locks are "enq: …" events; a killed session
        // stays in V$SESSION as KILLED, which its row reports itself.
        Engine.Oracle => new(MaxSessionId: int.MaxValue, CancelNeedsStatementStart: true, LockWaitPrefix: "enq: ", WaitsSampledPerTick: false,
            ResolvesLockObjectNames: false, RemembersTerminated: false, WaitTypeHasClass: false),
        // TiDB (D7): connection ids pass 2^31 on a cluster (global kill), and a 64-bit one where its 32-bit pool runs out —
        // bounded by what the webview's numbers hold exactly (2^53 − 1): a larger id is refused, never rounded to another;
        // a cancel names the running statement by its digest; the one wait is a pessimistic row-lock wait ("lock:…").
        Engine.TiDb => new(MaxSessionId: (1L << 53) - 1, CancelNeedsStatementStart: true, LockWaitPrefix: "lock:", WaitsSampledPerTick: false,
            ResolvesLockObjectNames: false, RemembersTerminated: false, WaitTypeHasClass: false),
        // ClickHouse (Phase D5): a row is one running query (HTTP keeps no session) whose id is a 31-bit number derived from its
        // query id; the query is what a cancel names, so there is no separate statement start. It reports no wait types: the
        // lock prefix is one no wait type can start with. Nothing can be terminated.
        Engine.ClickHouse => new(MaxSessionId: int.MaxValue, CancelNeedsStatementStart: false, LockWaitPrefix: "\0", WaitsSampledPerTick: false,
            ResolvesLockObjectNames: false, RemembersTerminated: false, WaitTypeHasClass: false, ReportsWaits: false, RowsAreQueries: true),
        // CockroachDB (Phase D6): session ids are 128-bit, shown as a 31-bit id derived from them (CockroachDbActivity.IdOf);
        // CANCEL QUERY stops whatever runs now, so a cancel names the query id the dialog showed; a statement waiting for
        // another transaction's lock reads "lock: <strength>"; there are no wait counters to sample.
        Engine.CockroachDb => new(MaxSessionId: int.MaxValue, CancelNeedsStatementStart: true, LockWaitPrefix: "lock: ", WaitsSampledPerTick: false,
            ResolvesLockObjectNames: false, RemembersTerminated: false, WaitTypeHasClass: false),
        _ => throw new QuerithmException("unsupported", $"The activity monitor has no rules for {Sessions.ProfileRules.EngineName(engine)}."),
    };
}
