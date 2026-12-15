using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.SqlServer;

/// <summary>
/// Query Store, read-only (B8). Every read starts from sys.databases' own name for the database the caller named (a
/// parameter), quoted by the engine's quoting service. Runs on the monitor connection (READ UNCOMMITTED, LOCK_TIMEOUT 2 s)
/// inside the scheduler's 10 s job. On Azure SQL Database only the connected database can be read.
/// </summary>
sealed class SqlServerQueryStore(IPlanProvider plans, IDataEditDialect quoting, bool azure,
    Func<DbConnection, IReadOnlyList<(string Database, long ObjectId)>, CancellationToken, Task<IReadOnlyDictionary<(string Database, long ObjectId), string?>>> names) : IQueryStoreReader
{
    /// <summary>One database's state read: a store behind a schema lock or on a stalled disk must not use up the call.</summary>
    internal const int ProbeTimeoutS = 2;
    internal const int TextChars = 4_096, FullTextChars = 1_048_576, PlanChars = 8_388_608;
    const long LargeStoreMb = 1_024;
    internal const int DefaultBaselineMinutes = 168 * 60, LargeStoreBaselineMinutes = 24 * 60;
    /// <summary>Regressed: at least half as slow again as the baseline.</summary>
    internal const double RegressedRatio = 1.5;

    // ---- databases ----

    sealed record Found(string Name, int State, string? StateDesc, bool Enabled, bool Access, bool Permitted);

    async Task<List<Found>> FindAsync(DbConnection connection, string where, SqlParameter[] parameters, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        // master, tempdb and model hold no user workload (Query Store cannot be on in the first two).
        cmd.CommandText = $"""
            SELECT TOP (@max) d.name, CAST(d.state AS int), d.state_desc, CAST(ISNULL(d.is_query_store_on, 0) AS int), CAST(ISNULL(HAS_DBACCESS(d.name), 0) AS int),
                   CASE WHEN HAS_PERMS_BY_NAME(QUOTENAME(d.name), N'DATABASE', N'VIEW DATABASE STATE') = 1
                          OR HAS_PERMS_BY_NAME(QUOTENAME(d.name), N'DATABASE', N'VIEW DATABASE PERFORMANCE STATE') = 1 THEN 1 ELSE 0 END
            FROM sys.databases d WHERE d.database_id > 4 AND {(azure ? "d.name = DB_NAME()" : "d.source_database_id IS NULL")} AND {where} ORDER BY d.name;
            """;
        cmd.Parameters.AddRange(parameters);
        var list = new List<Found>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new Found(r.GetString(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3) == 1, r.GetInt32(4) == 1, r.GetInt32(5) == 1));
        return list;
    }

    static SqlParameter Name(string parameter, string? value) => new(parameter, SqlDbType.NVarChar, 128) { Value = (object?)value ?? DBNull.Value };
    static SqlParameter Int(string parameter, int value) => new(parameter, SqlDbType.Int) { Value = value };

    public async Task<QueryStoreDatabasesResult> DatabasesAsync(DbConnection connection, string? after, int max, long budgetMs, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var found = await FindAsync(connection, "(@after IS NULL OR d.name > @after)", [Name("@after", after), Int("@max", max + 1)], ct).ConfigureAwait(false);
        var list = new List<QueryStoreDatabase>();
        foreach (var d in found.Take(max))
            list.Add(watch.ElapsedMilliseconds > budgetMs - ProbeTimeoutS * 1000L && Readable(d) == null
                ? new QueryStoreDatabase { Name = d.Name, State = QueryStoreState.NotChecked, Reason = "Not checked: the server took too long to answer for the databases before it. Open it to check it." }
                : await StateAsync(connection, d, ct).ConfigureAwait(false));
        return new QueryStoreDatabasesResult { Databases = [.. list], More = found.Count > max };
    }

    /// <summary>What sys.databases already says rules it out; null = its options can be read.</summary>
    static QueryStoreDatabase? Readable(Found d) =>
        d.State != 0 ? new() { Name = d.Name, State = QueryStoreState.Inaccessible, Reason = $"The database is not online ({d.StateDesc})." }
        : !d.Access ? new() { Name = d.Name, State = QueryStoreState.Inaccessible, Reason = "This login has no access to the database." }
        : !d.Enabled ? new() { Name = d.Name, State = QueryStoreState.Off, Reason = "Query Store is off in this database (ALTER DATABASE … SET QUERY_STORE = ON turns it on)." }
        // A plain user of the database can read the store's options, and then no statement in it.
        : !d.Permitted ? new() { Name = d.Name, State = QueryStoreState.Inaccessible, Reason = NeedsState }
        : null;

    async Task<QueryStoreDatabase> StateAsync(DbConnection connection, Found d, CancellationToken ct)
    {
        if (Readable(d) is { } no) return no;
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = ProbeTimeoutS;
            cmd.CommandText = $"SELECT actual_state_desc, desired_state_desc, CAST(readonly_reason AS int), CAST(current_storage_size_mb AS bigint), CAST(max_storage_size_mb AS bigint) FROM {Sys(d.Name)}.database_query_store_options;";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return new() { Name = d.Name, State = QueryStoreState.Inaccessible, Reason = NeedsState };
            return State(d.Name, r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? 0 : r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetInt64(3), r.IsDBNull(4) ? null : r.GetInt64(4));
        }
        catch (SqlException ex) when (connection.State == ConnectionState.Open && !ct.IsCancellationRequested)
        {
            return new()
            {
                Name = d.Name, State = ex.Number == -2 ? QueryStoreState.NotChecked : QueryStoreState.Inaccessible,
                Reason = ex.Number switch
                {
                    -2 => $"The database did not answer within {ProbeTimeoutS} s.",
                    1222 => "The database is locked by another session right now.",
                    916 => "This login has no access to the database.",
                    229 or 262 or 297 or 300 => NeedsState,
                    _ => ex.Message,
                },
            };
        }
    }

    const string NeedsState = "Reading Query Store requires VIEW DATABASE STATE in the database (2022+: VIEW DATABASE PERFORMANCE STATE).";

    internal static QueryStoreDatabase State(string name, string? actual, string? desired, int why, long? sizeMb, long? maxMb)
    {
        var state = actual switch { "READ_WRITE" => QueryStoreState.ReadWrite, "READ_ONLY" => QueryStoreState.ReadOnly, "ERROR" => QueryStoreState.Error, _ => QueryStoreState.Off };
        return new QueryStoreDatabase
        {
            Name = name, State = state, SizeMb = sizeMb, MaxSizeMb = maxMb,
            // Not where the database itself cannot be written (read-only, single-user, emergency, a secondary): nothing is wrong with the store then.
            StoppedCollecting = state == QueryStoreState.Error || (state == QueryStoreState.ReadOnly && desired == "READ_WRITE" && (why & (1 | 2 | 4 | 8)) == 0),
            Reason = state switch
            {
                QueryStoreState.ReadOnly => desired == "READ_ONLY" ? "It is set to read-only." : ReadOnlyReason(why),
                QueryStoreState.Error => "Query Store is in an error state (sp_query_store_consistency_check can repair it).",
                QueryStoreState.Off => "Query Store is off in this database.",
                _ => null,
            },
        };
    }

    /// <summary>sys.database_query_store_options.readonly_reason is a bit map.</summary>
    internal static string ReadOnlyReason(int why) => why switch
    {
        _ when (why & 65536) != 0 => "it reached its maximum size (MAX_STORAGE_SIZE_MB).",
        _ when (why & 131072) != 0 => "it holds more distinct statements than the server's memory allows.",
        _ when (why & 262144) != 0 => "too much of it waits in memory to be written to disk.",
        _ when (why & 524288) != 0 => "the database reached its disk size limit.",
        _ when (why & 1) != 0 => "the database is read-only.",
        _ when (why & 2) != 0 => "the database is in single-user mode.",
        _ when (why & 4) != 0 => "the database is in emergency mode.",
        _ when (why & 8) != 0 => "this is a secondary replica.",
        _ => string.Create(CultureInfo.InvariantCulture, $"the server gives reason {why}."),
    };

    /// <summary>The catalog schema of a database the server named: [db].sys (Azure SQL Database: the connected one's, unqualified).</summary>
    string Sys(string serverName) => azure ? "sys" : $"{quoting.Quote(serverName)}.sys";

    /// <summary>The named database as the server spells it and its store's state; <c>notFound</c> when there is none.</summary>
    async Task<QueryStoreDatabase> ResolveAsync(DbConnection connection, string database, CancellationToken ct)
    {
        var found = await FindAsync(connection, "d.name = @name", [Name("@name", database), Int("@max", 1)], ct).ConfigureAwait(false);
        return found.Count == 0
            ? new QueryStoreDatabase { Name = database, State = QueryStoreState.Inaccessible, Reason = azure ? "On Azure SQL Database only the connected database can be read." : "The server has no such user database." }
            : await StateAsync(connection, found[0], ct).ConfigureAwait(false);
    }

    static bool CanRead(QueryStoreDatabase d) => d.State is QueryStoreState.ReadWrite or QueryStoreState.ReadOnly or QueryStoreState.Error;

    // ---- views ----

    public async Task<QueryStoreResult> ReadAsync(DbConnection connection, QueryStoreRequest q, CancellationToken ct)
    {
        var store = await ResolveAsync(connection, q.Database, ct).ConfigureAwait(false);
        var baseline = q.BaselineMinutes ?? (store.SizeMb > LargeStoreMb ? LargeStoreBaselineMinutes : DefaultBaselineMinutes);
        var empty = new QueryStoreResult { Store = store, Rows = [], RecentMinutes = q.RecentMinutes, BaselineMinutes = baseline };
        if (!CanRead(store)) return empty;
        var sys = Sys(store.Name);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = Windows(sys) + q.View switch
        {
            QueryStoreView.Top => TopSql(sys, q.OrderBy),
            QueryStoreView.Regressed => RegressedSql(sys, q.OrderBy),
            _ => ForcedSql(sys),
        };
        cmd.Parameters.AddRange(new[] { Int("@max", q.MaxRows + 1), Int("@recent", q.RecentMinutes), Int("@baseline", baseline) });
        var rows = new List<(QueryStoreRow Row, long ObjectId)>();
        long? from = null;
        int? interval = null;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                from = r.IsDBNull(0) ? null : r.GetInt64(0);
                interval = r.IsDBNull(1) ? null : r.GetInt32(1);
            }
            await r.NextResultAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) rows.Add(Row(r, q.View));
        }
        var truncated = rows.Count > q.MaxRows;
        if (truncated) rows.RemoveRange(q.MaxRows, rows.Count - q.MaxRows);
        var objects = rows.Where(x => x.ObjectId != 0).Select(x => (store.Name, x.ObjectId)).Distinct().ToList();
        var known = objects.Count == 0 || azure ? null : await names(connection, objects, ct).ConfigureAwait(false);
        return empty with
        {
            Truncated = truncated, RecentFrom = from, IntervalMinutes = interval,
            Rows = [.. rows.Select(x => x.ObjectId != 0 ? x.Row with { Object = known?.GetValueOrDefault((store.Name, x.ObjectId)) ?? $"object {x.ObjectId}" } : x.Row)],
        };
    }

    // The store keeps totals per interval, and the running interval's are still in memory (the catalog views add both). A
    // window is made of whole intervals: the recent one starts with the interval its start falls in, the baseline ends there.
    static string Windows(string sys) => $"""
        DECLARE @now datetimeoffset = SYSDATETIMEOFFSET();
        DECLARE @from datetimeoffset = ISNULL((SELECT MIN(start_time) FROM {sys}.query_store_runtime_stats_interval WHERE end_time > DATEADD(minute, -@recent, @now)), @now);
        DECLARE @base datetimeoffset = DATEADD(minute, -@baseline, @from);
        SELECT DATEDIFF_BIG(millisecond, CAST('1970-01-01T00:00:00+00:00' AS datetimeoffset), @from), CAST((SELECT interval_length_minutes FROM {sys}.database_query_store_options) AS int);

        """;

    /// <summary>The averaged column behind an order (a fixed list, never the caller's text), and its factor to ms.</summary>
    static string Measure(string orderBy) => orderBy switch { "cpu" => "s.avg_cpu_time / 1000.0", "reads" => "s.avg_logical_io_reads", _ => "s.avg_duration / 1000.0" };

    // Regular executions only (execution_type 0): an aborted one's time says when somebody pressed Cancel.
    static string TopSql(string sys, string orderBy) => $"""
        WITH plans AS (
          SELECT p.query_id, p.plan_id, SUM(CAST(s.count_executions AS float)) AS n, SUM(s.avg_cpu_time / 1000.0 * s.count_executions) AS cpu,
                 SUM(s.avg_duration / 1000.0 * s.count_executions) AS dur, SUM(s.avg_logical_io_reads * s.count_executions) AS reads, MAX(s.last_execution_time) AS last_at
          FROM {sys}.query_store_runtime_stats s
          JOIN {sys}.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = s.runtime_stats_interval_id
          JOIN {sys}.query_store_plan p ON p.plan_id = s.plan_id
          WHERE i.start_time >= @from AND s.execution_type = 0
          GROUP BY p.query_id, p.plan_id
        ), ranked AS (SELECT *, ROW_NUMBER() OVER (PARTITION BY query_id ORDER BY {Total(orderBy)} DESC, plan_id) AS rk FROM plans
        ), queries AS (
          SELECT query_id, MAX(CASE WHEN rk = 1 THEN plan_id END) AS plan_id, COUNT(*) AS plan_count, SUM(n) AS n, SUM(cpu) AS cpu, SUM(dur) AS dur, SUM(reads) AS reads, MAX(last_at) AS last_at
          FROM ranked GROUP BY query_id
        ), top_queries AS (SELECT TOP (@max) * FROM queries WHERE n > 0 ORDER BY {Total(orderBy)} DESC, query_id)
        SELECT t.query_id, t.plan_id, t.plan_count, CAST(t.n AS bigint), t.cpu, t.dur, t.reads, {UnixMs("t.last_at")}, q.object_id, LEFT(x.query_sql_text, {TextChars})
        FROM top_queries t JOIN {sys}.query_store_query q ON q.query_id = t.query_id JOIN {sys}.query_store_query_text x ON x.query_text_id = q.query_text_id
        ORDER BY t.{Total(orderBy)} DESC, t.query_id;
        """;

    static string Total(string orderBy) => orderBy switch { "cpu" => "cpu", "reads" => "reads", _ => "dur" };

    // Ordered by the time (or reads) the slowdown cost in the recent window, so a rare query that doubled does not come
    // before a busy one that slowed by half.
    static string RegressedSql(string sys, string orderBy) => $"""
        WITH plans AS (
          SELECT p.query_id, p.plan_id, CASE WHEN i.start_time >= @from THEN 1 ELSE 0 END AS recent, SUM(CAST(s.count_executions AS float)) AS n,
                 SUM({Measure(orderBy)} * s.count_executions) AS total, MAX(s.last_execution_time) AS last_at
          FROM {sys}.query_store_runtime_stats s
          JOIN {sys}.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = s.runtime_stats_interval_id
          JOIN {sys}.query_store_plan p ON p.plan_id = s.plan_id
          WHERE i.start_time >= @base AND s.execution_type = 0
          GROUP BY p.query_id, p.plan_id, CASE WHEN i.start_time >= @from THEN 1 ELSE 0 END
        ), ranked AS (SELECT *, ROW_NUMBER() OVER (PARTITION BY query_id, recent ORDER BY total DESC, plan_id) AS rk FROM plans
        ), queries AS (
          SELECT query_id, MAX(CASE WHEN recent = 1 AND rk = 1 THEN plan_id END) AS plan_id, MAX(CASE WHEN recent = 0 AND rk = 1 THEN plan_id END) AS base_plan_id,
                 COUNT(DISTINCT plan_id) AS plan_count, SUM(CASE WHEN recent = 1 THEN n END) AS n, SUM(CASE WHEN recent = 1 THEN total END) AS total,
                 SUM(CASE WHEN recent = 0 THEN n END) AS base_n, SUM(CASE WHEN recent = 0 THEN total END) AS base_total, MAX(last_at) AS last_at
          FROM ranked GROUP BY query_id
        ), slower AS (
          SELECT TOP (@max) *, total - n * base_total / base_n AS extra FROM queries
          WHERE n > 0 AND base_n > 0 AND total / n > base_total / base_n * {RegressedRatio.ToString(CultureInfo.InvariantCulture)} ORDER BY total - n * base_total / base_n DESC, query_id
        )
        SELECT t.query_id, t.plan_id, t.plan_count, CAST(t.n AS bigint), t.total, t.base_plan_id, CAST(t.base_n AS bigint), t.base_total, {UnixMs("t.last_at")}, q.object_id, LEFT(x.query_sql_text, {TextChars}), CAST('{Total(orderBy)}' AS varchar(8))
        FROM slower t JOIN {sys}.query_store_query q ON q.query_id = t.query_id JOIN {sys}.query_store_query_text x ON x.query_text_id = q.query_text_id
        ORDER BY t.extra DESC, t.query_id;
        """;

    static string ForcedSql(string sys) => $"""
        SELECT TOP (@max) p.query_id, p.plan_id, CAST(p.force_failure_count AS bigint), p.last_force_failure_reason_desc, {UnixMs("p.last_execution_time")}, q.object_id, LEFT(x.query_sql_text, {TextChars}),
               (SELECT COUNT(*) FROM {sys}.query_store_plan o WHERE o.query_id = p.query_id)
        FROM {sys}.query_store_plan p JOIN {sys}.query_store_query q ON q.query_id = p.query_id JOIN {sys}.query_store_query_text x ON x.query_text_id = q.query_text_id
        WHERE p.is_forced_plan = 1 ORDER BY p.force_failure_count DESC, p.last_execution_time DESC, p.plan_id;
        """;

    static string UnixMs(string at) => $"DATEDIFF_BIG(millisecond, CAST('1970-01-01T00:00:00+00:00' AS datetimeoffset), {at})";

    static (QueryStoreRow, long) Row(DbDataReader r, QueryStoreView view)
    {
        long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
        double D(int i) => r.IsDBNull(i) ? 0 : r.GetDouble(i);
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        long Oid(int i) => r.IsDBNull(i) ? 0 : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
        switch (view)
        {
            case QueryStoreView.Top:
            {
                var n = Math.Max(1, r.GetInt64(3));
                return (new QueryStoreRow
                {
                    QueryId = r.GetInt64(0), PlanId = r.GetInt64(1), Plans = r.GetInt32(2), Executions = r.GetInt64(3), TotalCpuMs = D(4), TotalDurationMs = D(5), TotalReads = D(6),
                    AvgCpuMs = D(4) / n, AvgDurationMs = D(5) / n, AvgReads = D(6) / n, LastExecutionAt = L(7), Text = S(9),
                }, Oid(8));
            }
            case QueryStoreView.Regressed:
            {
                var (n, total) = (Math.Max(1, r.GetInt64(3)), D(4));
                var (baseN, baseAvg) = (Math.Max(1, r.GetInt64(6)), D(7) / Math.Max(1, r.GetInt64(6)));
                var row = new QueryStoreRow
                {
                    QueryId = r.GetInt64(0), PlanId = r.GetInt64(1), Plans = r.GetInt32(2), Executions = r.GetInt64(3), BaselinePlanId = L(5), BaselineExecutions = baseN, BaselineAvg = baseAvg,
                    Ratio = baseAvg > 0 ? total / n / baseAvg : null, LastExecutionAt = L(8), Text = S(10),
                };
                return (r.GetString(11) switch
                {
                    "cpu" => row with { TotalCpuMs = total, AvgCpuMs = total / n },
                    "reads" => row with { TotalReads = total, AvgReads = total / n },
                    _ => row with { TotalDurationMs = total, AvgDurationMs = total / n },
                }, Oid(9));
            }
            default:
                return (new QueryStoreRow
                {
                    QueryId = r.GetInt64(0), PlanId = r.GetInt64(1), ForceFailures = L(2), ForceFailureReason = S(3) is { } why and not "NONE" ? why : null, LastExecutionAt = L(4), Text = S(6),
                    Plans = r.GetInt32(7),
                }, Oid(5));
        }
    }

    // ---- plan ----

    public async Task<QueryStorePlan> PlanAsync(DbConnection connection, string database, long planId, CancellationToken ct)
    {
        var store = await ResolveAsync(connection, database, ct).ConfigureAwait(false);
        if (!CanRead(store)) return new QueryStorePlan { PlanId = planId, Reason = store.Reason };
        var sys = Sys(store.Name);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT CASE WHEN DATALENGTH(p.query_plan) <= {PlanChars * 2L} THEN p.query_plan END, CAST(CASE WHEN DATALENGTH(p.query_plan) > {PlanChars * 2L} THEN 1 ELSE 0 END AS int), LEFT(x.query_sql_text, {FullTextChars})
            FROM {sys}.query_store_plan p JOIN {sys}.query_store_query q ON q.query_id = p.query_id JOIN {sys}.query_store_query_text x ON x.query_text_id = q.query_text_id
            WHERE p.plan_id = @plan;
            """;
        cmd.Parameters.Add(new SqlParameter("@plan", SqlDbType.BigInt) { Value = planId });
        string? raw, text;
        bool large;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return new QueryStorePlan { PlanId = planId, Reason = "The plan is no longer in Query Store (it was cleaned up or cleared)." };
            (raw, large, text) = (r.IsDBNull(0) ? null : r.GetString(0), r.GetInt32(1) == 1, r.IsDBNull(2) ? null : r.GetString(2));
        }
        if (raw == null) return new QueryStorePlan { PlanId = planId, Text = text, Reason = large ? $"The plan is larger than {PlanChars / 1048576} MB, too large to show." : "Query Store kept no plan text for it." };
        try { return new QueryStorePlan { PlanId = planId, Text = text, Plan = new PlanResult { Plan = plans.Parse(raw), Raw = raw, Format = "xml" } }; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new QueryStorePlan { PlanId = planId, Text = text, Reason = $"The plan could not be read: {ex.Message}" }; }
    }
}
