using System.Data;
using System.Data.Common;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres;

/// <summary>
/// Server health for PostgreSQL (B8): replication lag, replication slots, transaction-ID age, maintenance progress and
/// invalid databases. Each group is a query of its own, so one the role may not read is a card with the reason. Columns
/// that newer versions added (wal_status, safe_wal_size) are read through to_jsonb, so no version is compared. PostgreSQL
/// reports neither memory pressure nor disk space from SQL: no card is shown for them.
/// </summary>
static class PostgresHealth
{
    const int MaxRows = 400;

    // pg_stat_replication hides every standby's position and lag from a role without pg_read_all_stats (state is null then).
    // On a standby: the age of the last replayed commit, unless everything received is replayed (an idle primary sends none)
    // and the standby still receives: cut off from its primary, it has replayed all it got and falls behind unseen.
    const string ReplicasSql = """
        SELECT pg_is_in_recovery(), CASE WHEN pg_is_in_recovery() THEN pg_last_wal_receive_lsn() IS NOT NULL AND pg_last_wal_receive_lsn() = pg_last_wal_replay_lsn() ELSE false END,
               (extract(epoch FROM clock_timestamp() - pg_last_xact_replay_timestamp()) * 1000)::float8,
               EXISTS (SELECT 1 FROM pg_stat_wal_receiver);
        SELECT coalesce(nullif(application_name, ''), 'pid ' || pid::text), state, sync_state, (extract(epoch FROM replay_lag) * 1000)::float8,
               pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_receive_lsn() ELSE pg_current_wal_lsn() END, replay_lsn)::float8
        FROM pg_stat_replication ORDER BY replay_lag DESC NULLS LAST LIMIT @max;
        """;

    const string SlotsSql = """
        SELECT s.slot_name::text, s.slot_type, s.active, to_jsonb(s) ->> 'wal_status', (to_jsonb(s) ->> 'safe_wal_size')::float8,
               pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_receive_lsn() ELSE pg_current_wal_lsn() END, s.restart_lsn)::float8
        FROM pg_replication_slots s ORDER BY 6 DESC NULLS LAST LIMIT @max;
        """;

    const string AgeSql = """
        SELECT datname::text, age(datfrozenxid)::float8, mxid_age(datminmxid)::float8, datconnlimit FROM pg_database ORDER BY 2 DESC LIMIT @max;
        """;

    const string ProgressSql = """
        SELECT 'VACUUM', p.pid, p.datname::text, p.phase, CASE WHEN p.heap_blks_total > 0 THEN p.heap_blks_scanned * 100.0 / p.heap_blks_total END::float8
        FROM pg_stat_progress_vacuum p
        UNION ALL
        SELECT 'CREATE INDEX', p.pid, p.datname::text, p.phase,
               CASE WHEN p.blocks_total > 0 THEN p.blocks_done * 100.0 / p.blocks_total WHEN p.tuples_total > 0 THEN p.tuples_done * 100.0 / p.tuples_total END::float8
        FROM pg_stat_progress_create_index p
        LIMIT 50;
        """;

    public static async Task<PaneResult<HealthSample[]>> ReadAsync(DbConnection connection, bool seesOthers, CancellationToken ct)
    {
        var all = new List<HealthSample>();
        async Task Group(HealthKind kind, string unit, string sql, Func<DbDataReader, Task> read)
        {
            var before = all.Count;
            try
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                if (sql.Contains("@max", StringComparison.Ordinal)) cmd.Parameters.Add(new NpgsqlParameter("max", NpgsqlDbType.Integer) { Value = MaxRows });
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await read(r).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (connection.State == ConnectionState.Open && !ct.IsCancellationRequested)
            {
                all.RemoveRange(before, all.Count - before);
                all.Add(new HealthSample(kind, "", null, unit, PostgresActivitySession.Describe(ex)));
            }
        }

        await Group(HealthKind.ReplicaLag, "ms", ReplicasSql, async r =>
        {
            await r.ReadAsync(ct).ConfigureAwait(false);
            var standby = r.GetBoolean(0);
            if (standby) all.Add(Standby(!r.IsDBNull(1) && r.GetBoolean(1), r.GetBoolean(3), D(r, 2)));
            await r.NextResultAsync(ct).ConfigureAwait(false);
            var n = 0;
            for (; await r.ReadAsync(ct).ConfigureAwait(false); n++) all.Add(Replica(r.GetString(0), S(r, 1), S(r, 2), D(r, 3), D(r, 4), seesOthers));
            if (n == 0 && !standby) all.Add(new HealthSample(HealthKind.ReplicaLag, "", null, "ms", "No standby is connected to this server.", HealthLevel.Info));
        }).ConfigureAwait(false);

        await Group(HealthKind.ReplicationSlot, "bytes", SlotsSql, async r =>
        {
            var n = 0;
            for (; await r.ReadAsync(ct).ConfigureAwait(false); n++) all.Add(Slot(r.GetString(0), r.GetString(1), r.GetBoolean(2), S(r, 3), D(r, 4), D(r, 5)));
            if (n == 0) all.Add(new HealthSample(HealthKind.ReplicationSlot, "", null, "bytes", "The server has no replication slots.", HealthLevel.Info));
        }).ConfigureAwait(false);

        var invalid = new List<string>();
        await Group(HealthKind.TransactionIdAge, "count", AgeSql, async r =>
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var multi = D(r, 2) ?? 0;
                all.Add(new HealthSample(HealthKind.TransactionIdAge, r.GetString(0), D(r, 1), "count",
                    $"{((D(r, 1) ?? 0) * 100 / 2_147_483_648).ToString("0.0", CultureInfo.InvariantCulture)}% of the way to wraparound; multixact age {multi.ToString("N0", CultureInfo.InvariantCulture)}"));
                if (r.GetInt32(3) == -2) invalid.Add(r.GetString(0));
            }
        }).ConfigureAwait(false);
        foreach (var name in invalid)
            all.Add(new HealthSample(HealthKind.DatabaseState, name, null, "count", "invalid: a DROP DATABASE was interrupted; nobody can connect to it, and dropping it again finishes the job", HealthLevel.Critical));

        await Group(HealthKind.Maintenance, "percent", ProgressSql, async r =>
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                all.Add(new HealthSample(HealthKind.Maintenance, $"{r.GetString(0)}{(S(r, 2) is { } db ? $" in {db}" : "")}", D(r, 4) is { } p ? Math.Min(100, p) : null, "percent",
                    $"session {r.GetInt32(1).ToString(CultureInfo.InvariantCulture)}{(S(r, 3) is { } phase ? $", {phase}" : ", details require pg_read_all_stats")}"));
        }).ConfigureAwait(false);

        return PaneResult<HealthSample[]>.Ok([.. all]);
    }

    internal static HealthSample Standby(bool caughtUp, bool receiving, double? lastReplayMs) => caughtUp && receiving
        ? new(HealthKind.ReplicaLag, "this standby", 0, "ms", "everything received is replayed")
        : new(HealthKind.ReplicaLag, "this standby", lastReplayMs, "ms", lastReplayMs == null ? "no transaction has been replayed yet"
            : $"since the last replayed commit{(receiving ? "" : "; it is not receiving from its primary")}");

    internal static HealthSample Replica(string name, string? state, string? sync, double? lagMs, double? behindBytes, bool seesOthers)
    {
        if (state == null && !seesOthers) return new(HealthKind.ReplicaLag, name, null, "ms", "Its position and lag require pg_read_all_stats.");
        var note = $"{state ?? "unknown state"}, {sync ?? "?"}{(behindBytes is { } b ? $", {Bytes(b)} of WAL behind" : "")}";
        // replay_lag is null once a standby has caught up with an idle primary: behind by nothing, not unknown.
        return new(HealthKind.ReplicaLag, name, lagMs ?? (behindBytes is <= 0 ? 0 : null), "ms", lagMs == null && behindBytes is not <= 0 ? note + ", no lag reported" : note);
    }

    internal static HealthSample Slot(string name, string type, bool active, string? walStatus, double? safeBytes, double? keptBytes)
    {
        var note = $"{type}, {(active ? "in use" : "not in use")}{(walStatus != null ? $", WAL {walStatus}" : "")}{(safeBytes is { } s ? $", {Bytes(s)} left before it can be lost" : "")}";
        // unreserved: the next checkpoint may remove what the slot still needs; lost: it already did.
        return new(HealthKind.ReplicationSlot, name, walStatus == "lost" ? null : keptBytes, "bytes", keptBytes == null && walStatus != "lost" ? note + ", keeps no WAL" : note,
            walStatus is "lost" or "unreserved" ? HealthLevel.Critical : keptBytes == null ? HealthLevel.Ok : null);
    }

    static string? S(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static double? D(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    static string Bytes(double b) => b switch
    {
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, b) / 1024:0} KB"),
        < 1024 * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{b / 1048576:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{b / 1073741824:0.#} GB"),
    };
}
