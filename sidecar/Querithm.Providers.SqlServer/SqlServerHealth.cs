using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.SqlServer;

/// <summary>
/// Server health for SQL Server (B8): availability-group lag, log and tempdb space, memory, maintenance progress and
/// database states. Each group is a query of its own, so one the login may not read is a card with the reason and the
/// others still answer. Read-only, under the monitor's LOCK_TIMEOUT.
/// </summary>
static class SqlServerHealth
{
    const int MaxRows = 400;

    // is_primary_replica = 0: on the primary every secondary's copy, on a secondary its own.
    const string ReplicasSql = """
        SELECT CAST(ISNULL(SERVERPROPERTY('IsHadrEnabled'), 0) AS int), (SELECT COUNT(*) FROM sys.availability_groups);
        SELECT TOP (@max) ISNULL(DB_NAME(rs.database_id), N'?'), ISNULL(ar.replica_server_name, N'?'), rs.synchronization_state_desc, rs.synchronization_health_desc,
               CAST(ISNULL(rs.is_suspended, 0) AS int), rs.suspend_reason_desc, CAST(rs.secondary_lag_seconds AS bigint), CAST(rs.log_send_queue_size AS bigint), CAST(rs.redo_queue_size AS bigint)
        FROM sys.dm_hadr_database_replica_states rs LEFT JOIN sys.availability_replicas ar ON ar.replica_id = rs.replica_id
        WHERE rs.is_primary_replica = 0 ORDER BY rs.secondary_lag_seconds DESC;
        """;

    // The used size is the counters' (no query per database). What the files can still grow to comes from master_files,
    // whose rows a login without VIEW ANY DEFINITION does not get.
    const string LogSql = """
        SELECT TOP (@max) d.name, u.size_kb, u.used_kb, d.log_reuse_wait_desc, f.can_grow, f.unlimited, f.max_kb, f.free_kb
        FROM sys.databases d
        JOIN (SELECT RTRIM(p.instance_name) AS name,
                     CAST(MAX(CASE WHEN p.counter_name LIKE N'Log File(s) Size (KB)%' THEN p.cntr_value END) AS bigint) AS size_kb,
                     CAST(MAX(CASE WHEN p.counter_name LIKE N'Log File(s) Used Size (KB)%' THEN p.cntr_value END) AS bigint) AS used_kb
              FROM sys.dm_os_performance_counters p
              WHERE RTRIM(p.object_name) LIKE N'%:Databases' AND (p.counter_name LIKE N'Log File(s) Size (KB)%' OR p.counter_name LIKE N'Log File(s) Used Size (KB)%')
              GROUP BY RTRIM(p.instance_name)) u ON u.name = d.name
        OUTER APPLY (SELECT MAX(CASE WHEN mf.growth > 0 AND mf.max_size <> 0 THEN 1 ELSE 0 END) AS can_grow,
                            MAX(CASE WHEN mf.growth > 0 AND mf.max_size = -1 THEN 1 ELSE 0 END) AS unlimited,
                            SUM(CAST(CASE WHEN mf.growth = 0 OR mf.max_size <= 0 THEN mf.size ELSE mf.max_size END AS bigint)) * 8 AS max_kb,
                            MAX(v.available_bytes) / 1024 AS free_kb
                     FROM sys.master_files mf OUTER APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) v
                     WHERE mf.database_id = d.database_id AND mf.type = 1) f
        WHERE d.state = 0 AND u.size_kb > 0
        ORDER BY CAST(u.used_kb AS float) / u.size_kb DESC;
        """;

    const string TempdbSql = """
        SELECT CAST(SUM(u.total_page_count) AS bigint) * 8, CAST(SUM(u.total_page_count - u.unallocated_extent_page_count) AS bigint) * 8,
               CAST(SUM(u.version_store_reserved_page_count) AS bigint) * 8
        FROM tempdb.sys.dm_db_file_space_usage u;
        SELECT MAX(CASE WHEN f.growth > 0 AND f.max_size <> 0 THEN 1 ELSE 0 END), MAX(CASE WHEN f.growth > 0 AND f.max_size = -1 THEN 1 ELSE 0 END),
               SUM(CAST(CASE WHEN f.growth = 0 OR f.max_size <= 0 THEN f.size ELSE f.max_size END AS bigint)) * 8, MAX(v.available_bytes) / 1024
        FROM tempdb.sys.database_files f OUTER APPLY sys.dm_os_volume_stats(2, f.file_id) v WHERE f.type = 0;
        """;

    const string MemorySql = """
        SELECT CAST(p.physical_memory_in_use_kb AS bigint), CAST(p.process_physical_memory_low AS int), CAST(m.available_physical_memory_kb AS bigint),
               CAST(m.total_physical_memory_kb AS bigint), m.system_memory_state_desc,
               (SELECT CAST(SUM(s.waiter_count) AS bigint) FROM sys.dm_exec_query_resource_semaphores s)
        FROM sys.dm_os_process_memory p CROSS JOIN sys.dm_os_sys_memory m;
        """;

    const string MaintenanceSql = """
        SELECT TOP (50) r.session_id, r.command, DB_NAME(r.database_id), CAST(r.percent_complete AS float), CAST(r.estimated_completion_time AS bigint)
        FROM sys.dm_exec_requests r WHERE r.percent_complete > 0 ORDER BY r.percent_complete;
        """;

    const string StatesSql = """
        SELECT COUNT(*) FROM sys.databases;
        SELECT TOP (@max) name, state_desc FROM sys.databases WHERE state <> 0 ORDER BY name;
        """;

    public static async Task<PaneResult<HealthSample[]>> ReadAsync(DbConnection connection, CancellationToken ct)
    {
        var all = new List<HealthSample>();
        async Task Group(HealthKind kind, string unit, string sql, Func<DbDataReader, Task> read)
        {
            var before = all.Count;
            try
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.Add(new SqlParameter("@max", SqlDbType.Int) { Value = MaxRows });
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await read(r).ConfigureAwait(false);
            }
            // Only this group: a lost connection or the job's own limit ends the whole read.
            catch (SqlException ex) when (connection.State == ConnectionState.Open && !ct.IsCancellationRequested)
            {
                all.RemoveRange(before, all.Count - before); // never half a group
                all.Add(new HealthSample(kind, "", null, unit, SqlServerActivitySession.Describe(ex)));
            }
        }

        await Group(HealthKind.ReplicaLag, "ms", ReplicasSql, async r =>
        {
            await r.ReadAsync(ct).ConfigureAwait(false);
            var (enabled, groups) = (r.GetInt32(0) == 1, r.GetInt32(1));
            await r.NextResultAsync(ct).ConfigureAwait(false);
            var n = 0;
            for (; await r.ReadAsync(ct).ConfigureAwait(false); n++)
                all.Add(Replica(r.GetString(1), r.GetString(0), S(r, 2), S(r, 3), r.GetInt32(4) == 1, S(r, 5), L(r, 6), L(r, 7), L(r, 8)));
            if (n == 0)
                all.Add(new HealthSample(HealthKind.ReplicaLag, "", null, "ms", !enabled ? "Always On availability groups are not enabled on this server."
                    : groups == 0 ? "No availability group is configured (or this login cannot see one)." : "No secondary database copy is reported.", HealthLevel.Info));
        }).ConfigureAwait(false);

        await Group(HealthKind.LogSpace, "percent", LogSql, async r =>
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                all.Add(Log(r.GetString(0), L(r, 1) ?? 0, L(r, 2) ?? 0, S(r, 3), new Growth(I(r, 4) is { } g ? g == 1 : null, I(r, 5) == 1, L(r, 6), L(r, 7))));
        }).ConfigureAwait(false);

        await Group(HealthKind.TempdbSpace, "percent", TempdbSql, async r =>
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false) || r.IsDBNull(0)) return;
            var (size, used, versions) = (L(r, 0) ?? 0, L(r, 1) ?? 0, L(r, 2) ?? 0);
            await r.NextResultAsync(ct).ConfigureAwait(false);
            await r.ReadAsync(ct).ConfigureAwait(false);
            all.Add(Space(HealthKind.TempdbSpace, "tempdb", size, used, new Growth(I(r, 0) is { } g ? g == 1 : null, I(r, 1) == 1, L(r, 2), L(r, 3)), $"version store {Kb(versions)}"));
        }).ConfigureAwait(false);

        await Group(HealthKind.Memory, "count", MemorySql, async r =>
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return;
            all.Add(new HealthSample(HealthKind.Memory, "Queries waiting for a memory grant", L(r, 5), "count", L(r, 5) == null ? "The server does not report its memory grant queues." : null));
            var low = r.GetInt32(1) == 1;
            all.Add(new HealthSample(HealthKind.Memory, "SQL Server process", (L(r, 0) ?? 0) * 1024.0, "bytes",
                $"{(low ? "the process is short of physical memory; " : "")}{Kb(L(r, 2) ?? 0)} of {Kb(L(r, 3) ?? 0)} free on the server ({S(r, 4)})", low ? HealthLevel.Warning : HealthLevel.Ok));
        }).ConfigureAwait(false);

        await Group(HealthKind.Maintenance, "percent", MaintenanceSql, async r =>
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var left = L(r, 4) ?? 0;
                all.Add(new HealthSample(HealthKind.Maintenance, $"{S(r, 1)}{(S(r, 2) is { } db ? $" on {db}" : "")}", r.GetDouble(3), "percent",
                    $"session {Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture)}{(left > 0 ? $", about {TimeSpan.FromMilliseconds(Math.Min(left, 8_640_000_000)):d\\.hh\\:mm\\:ss} left" : "")}"));
            }
        }).ConfigureAwait(false);

        await Group(HealthKind.DatabaseState, "count", StatesSql, async r =>
        {
            await r.ReadAsync(ct).ConfigureAwait(false);
            var total = r.GetInt32(0);
            await r.NextResultAsync(ct).ConfigureAwait(false);
            var n = 0;
            for (; await r.ReadAsync(ct).ConfigureAwait(false); n++) all.Add(new HealthSample(HealthKind.DatabaseState, r.GetString(0), null, "count", S(r, 1), StateLevel(S(r, 1))));
            if (n == 0) all.Add(new HealthSample(HealthKind.DatabaseState, "", total, "count", "databases, all online", HealthLevel.Ok));
        }).ConfigureAwait(false);

        return PaneResult<HealthSample[]>.Ok([.. all]);
    }

    /// <summary>How far a database's files can still grow. <paramref name="CanGrow"/> null: the login does not see the files.</summary>
    internal sealed record Growth(bool? CanGrow, bool Unlimited, long? MaxKb, long? VolumeFreeKb)
    {
        /// <summary>The size the files can reach: their maximum size or the free space of their volume, whichever is less; null = not known.</summary>
        public long? LimitKb(long sizeKb)
        {
            if (CanGrow == null) return null;
            if (CanGrow == false) return sizeKb;
            var byMax = Unlimited || MaxKb == null ? long.MaxValue : Math.Max(MaxKb.Value, sizeKb);
            var byDisk = VolumeFreeKb == null ? long.MaxValue : sizeKb + VolumeFreeKb.Value;
            var limit = Math.Min(byMax, byDisk);
            return limit == long.MaxValue ? null : limit;
        }
    }

    internal static HealthSample Log(string database, long sizeKb, long usedKb, string? reuseWait, Growth growth) =>
        Space(HealthKind.LogSpace, database, sizeKb, usedKb, growth, reuseWait is null or "NOTHING" ? null : $"cannot be reused yet: {reuseWait}");

    internal static HealthSample Space(HealthKind kind, string subject, long sizeKb, long usedKb, Growth growth, string? more)
    {
        var tail = more == null ? "" : $"; {more}";
        if (growth.LimitKb(sizeKb) is not { } limit)
            return new HealthSample(kind, subject, null, "percent", $"{Kb(usedKb)} used of {Kb(sizeKb)}; how far it can grow is not known" +
                (growth.CanGrow == null ? " (requires VIEW ANY DEFINITION)" : "") + tail, HealthLevel.Info);
        // 64 KB: a log's counter leaves out its file header, so a full-size file reads a few KB short of its maximum.
        return new HealthSample(kind, subject, limit <= 0 ? 0 : Math.Min(100, usedKb * 100.0 / limit), "percent", $"{Kb(usedKb)} used of {Kb(sizeKb)}" +
            (limit > sizeKb + 64 ? $", can grow to {Kb(limit)}" : ", cannot grow") + tail);
    }

    internal static HealthSample Replica(string replica, string database, string? sync, string? health, bool suspended, string? why, long? lagSeconds, long? sendKb, long? redoKb)
    {
        // Measured on a two-node group (2022): a copy that stopped synchronizing still reports 0 seconds behind, and its
        // suspension shows on the primary's own row only. A lag counts only while the server calls the copy healthy.
        var broken = suspended || health == "NOT_HEALTHY";
        if (broken) lagSeconds = null;
        var note = string.Join("; ", new[]
        {
            sync, health, suspended ? $"suspended ({why})" : null, sendKb != null ? $"{Kb(sendKb.Value)} to send" : null, redoKb != null ? $"{Kb(redoKb.Value)} to redo" : null,
            lagSeconds == null && !broken ? "the lag is reported on the primary replica" : null,
        }.Where(x => !string.IsNullOrEmpty(x)));
        return new HealthSample(HealthKind.ReplicaLag, $"{replica} / {database}", lagSeconds * 1000.0, "ms", note, broken ? HealthLevel.Critical : lagSeconds == null ? HealthLevel.Info : null);
    }

    internal static HealthLevel StateLevel(string? state) => state switch
    {
        "SUSPECT" or "EMERGENCY" or "RECOVERY_PENDING" => HealthLevel.Critical,
        "RECOVERING" => HealthLevel.Warning,
        _ => HealthLevel.Info, // RESTORING, OFFLINE, COPYING …: usually somebody's decision
    };

    static string? S(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static long? L(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    static int? I(DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    internal static string Kb(long kb) => kb switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{kb} KB"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{kb / 1024.0:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{kb / 1048576.0:0.#} GB"),
    };
}
