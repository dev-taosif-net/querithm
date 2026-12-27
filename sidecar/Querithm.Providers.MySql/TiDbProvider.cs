using System.Data;
using System.Data.Common;
using System.Globalization;
using MySqlConnector;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;

namespace Querithm.Providers.MySql;

/// <summary>
/// TiDB (Phase D7, exposed 2026-12-14): its own engine on the MySQL provider (MySqlConnector, MySQL's
/// dialect), so its capabilities differ from MySQL's by product (§16, 2026-12-08). Measured on TiDB 8.5.8 (the pinned
/// fixture) and kept where it differs from MySQL:
/// <list type="bullet">
/// <item>Cancel: MySqlConnector's own cancel (Cancel(), a cancelled token, a command timeout) follows its KILL QUERY with
/// <c>SELECT SLEEP(0) INTO @var</c>, which TiDB cannot parse (1064): the command fails with that error and the connection is
/// left unusable. So <see cref="Cancel"/> sends <c>KILL QUERY id</c> itself on a side connection, Core gives the driver no
/// token to cancel a user batch with (<see cref="EngineTraits.CancelsOnlyThroughProvider"/>), the driver gets no command
/// timeout, and the profile's command timeout becomes TiDB's <c>max_execution_time</c> (read-only statements only).</item>
/// <item>KILL QUERY reaches a statement on any TiDB server of the cluster (global kill, on by default since 6.1), so a
/// side connection that a load balancer sends to another server still stops it; a KILL that arrives after the statement
/// ended does not touch the next one (no pending kill, unlike MySQL).</item>
/// <item>No stored procedures, functions, triggers or events (CREATE fails), no mysql.servers, no performance_schema
/// threads, no <c>SHOW WARNINGS LIMIT</c>, no <c>EXPLAIN FORMAT=JSON</c>; <c>@@tidb_current_ts</c> tells an open transaction.</item>
/// </list>
/// </summary>
public sealed class TiDbProvider : MySqlProvider, IDbProvider
{
    /// <summary>The oldest TiDB Querithm opens: the LTS the fixture pins (8.5); older releases are untested.</summary>
    public static readonly Version Minimum = new(8, 5);

    public override Engine Engine => Engine.TiDb;
    public override IDialectService Language { get; } = new TiDbLanguageService();
    public override IPlanProvider Plans { get; } = new TiDbPlans();
    /// <summary>MySQL's catalog with TiDB's own stamp query (TiDbMetadata says why).</summary>
    public override IMetadataProvider Metadata { get; } = new TiDbMetadata();
    public override ITransactionControl Transactions { get; } = new TiDbTransactions();
    public override IImportDialect Import { get; } = new MySqlImport(new TiDbTransactions());
    /// <summary>MySQL's compare with TiDB's catalog and DDL rules (TiDbCompare.cs says which).</summary>
    public override ISchemaCompareDialect? SchemaCompare { get; } = new TiDbSchemaCompare();
    public override IDataCompareDialect? DataCompare { get; } = new TiDbDataCompare();
    /// <summary>MySQL's finder reading TiDB's executable comments as code: a use inside <c>/*T! … */</c> runs, so it is found and renamed.</summary>
    public override IReferenceFinder? References { get; } = new MySqlReferenceFinder(TiDbLanguageService.TiDbMode);
    /// <summary>TiDB has no performance_schema threads: its sessions, transactions and lock waits are its own tables (TiDbActivity).</summary>
    public override IActivityProvider? Activity { get; } = new TiDbActivity();
    /// <summary>TiDB has no mysql.servers (FEDERATED does not exist).</summary>
    public override ILinkedServerProvider? LinkedServers => null;

    protected override string? ReadsPast(DbConnection connection) => "@@tidb_snapshot <> '' OR @@tidb_read_staleness NOT IN ('', '0') OR @@tidb_enable_external_ts_read";

    public override EngineTraits Traits { get; } = new()
    {
        Name = "TiDB", DefaultDatabase = null, DefaultSchema = null, DefaultPort = 4000, DefaultAuth = AuthKind.Password,
        AuthKinds = [AuthKind.Password], Locations = [LocationKind.Server],
        // lower_case_table_names is 2 on TiDB (names kept as written, compared ignoring case); until it is read, exactly.
        NameMatch = StringComparer.Ordinal,
        ReadsRemainingRows = true,
        // The driver's timeout cancel breaks the connection (see the class remarks): the profile's timeout is applied as
        // max_execution_time when the connection opens instead.
        FixedCommandTimeoutS = 0,
        CancelsOnlyThroughProvider = true,
        DatabaseNotReported = true,
        ObjectIdsAreNames = true,
        ReadsHoldNoTable = true,
        TransactionsKeepOldTables = true,
    };


    public override string? FeatureRefusal(Feature feature) => feature switch
    {
        Feature.ChangeDatabase or Feature.Transactions => null,
        Feature.DataEdit or Feature.Import or Feature.References => null,
        Feature.SchemaCompare or Feature.SchemaCompareApply or Feature.DataCompare or Feature.DataCompareApply => null,
        Feature.Monitor => null,
        _ => "Not available for TiDB.",
    };

    public static bool IsTiDb(DbConnection c) => c.ServerVersion.Contains("TiDB", StringComparison.OrdinalIgnoreCase);

    /// <summary>"8.0.11-TiDB-v8.5.8" → "8.5.8" (the MySQL version TiDB reports first is not TiDB's); kept to its version token.</summary>
    internal static string TiDbVersion(string? raw)
    {
        var text = raw ?? "";
        var at = text.IndexOf("-TiDB-", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return CleanVersion(text, false);
        var rest = text[(at + 6)..];
        if (rest.StartsWith('v') || rest.StartsWith('V')) rest = rest[1..];
        return CleanVersion(rest, false);
    }

    /// <summary>The release's major and minor ("8.5.8" → 8.5); null when the version cannot be read.</summary>
    internal static Version? ReleaseOf(string? raw)
    {
        var parts = TiDbVersion(raw).Split('.', '-');
        return parts.Length >= 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor) ? new Version(major, minor) : null;
    }

    public override ProductInfo Product(DbConnection connection) => new() { Name = "TiDB", Version = TiDbVersion(connection.ServerVersion) };

    /// <summary>Why this server cannot be used as TiDB (not TiDB, or older than <see cref="Minimum"/>), or null.</summary>
    internal static string? ServerRefusal(string serverVersion)
    {
        if (!serverVersion.Contains("TiDB", StringComparison.OrdinalIgnoreCase))
            return $"This server is not TiDB (it reports {CleanVersion(serverVersion, serverVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase))}). Use a MySQL / MariaDB connection for it.";
        if (ReleaseOf(serverVersion) is not { } v || v < Minimum)
            return $"This TiDB server is version {TiDbVersion(serverVersion)}; Querithm works with TiDB {Minimum.Major}.{Minimum.Minor} and later.";
        return null;
    }

    protected internal override string? RefuseServer(string serverVersion) => ServerRefusal(serverVersion);

    /// <summary>TiDB has no such proof, so its certificate is always checked before the sign-in.</summary>
    protected override bool ServerMayProveItsCertificate => false;

    public override string? ValidateProfile(Profile p) => base.ValidateProfile(p) ?? SshRefusal(p, OperatingSystem.IsMacOS());

    /// <summary>
    /// Owner decision (2026-12-15), as ClickHouse does: macOS cannot say which process opened a loopback connection, so the SSH
    /// forward admits only the connections made while a connection opens. Cancel's KILL goes over a connection of its own
    /// later, which the forward would refuse, and a failed KILL costs the tab its connection and open transaction.
    /// </summary>
    internal static string? SshRefusal(Profile p, bool macOS) => p.Ssh != null && macOS ? MacSshRefusal : null;

    internal const string MacSshRefusal =
        "TiDB through an SSH tunnel is not available on macOS yet: the tunnel accepts only the connection made while connecting, and Cancel stops a query over a second connection, which the tunnel would refuse (the tab would lose its connection and any open transaction).";

    public override string BuildConnectionString(Profile p, string? secret, string? database)
    {
        // No command timeout in the driver: its timeout cancel breaks a TiDB connection (max_execution_time instead).
        var b = new MySqlConnectionStringBuilder(base.BuildConnectionString(p, secret, database)) { DefaultCommandTimeout = 0 };
        return b.ConnectionString;
    }

    public override async Task<DbConnection> OpenAsync(Profile profile, string? secret, string? database, FileGrant? file, CancellationToken ct)
    {
        // base.OpenAsync refuses a server that is not TiDB (or too old) through RefuseServer, before its own round trip.
        var c = await base.OpenAsync(profile, secret, database, file, ct).ConfigureAwait(false);
        try
        {
            // The profile's command timeout, in TiDB's own terms: max_execution_time stops a read-only statement past it
            // with 3024 and leaves the connection as it was. Writes are not bounded by it (TiDB applies it to reads only).
            // One round trip with the connection's own id (see ConnectionIdOf).
            var timeLimit = profile.CommandTimeoutS is > 0 and var seconds
                ? $"SET SESSION max_execution_time = {Math.Min((long)seconds * 1000, int.MaxValue).ToString(CultureInfo.InvariantCulture)}; " : "";
            await using var cmd = c.CreateCommand();
            cmd.CommandText = timeLimit + "SELECT CONNECTION_ID()";
            var id = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            TimeLimits.AddOrUpdate(c, timeLimit);
            Ids.AddOrUpdate(c, new System.Runtime.CompilerServices.StrongBox<ulong>(Convert.ToUInt64(id, CultureInfo.InvariantCulture)));
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>TiDB knows no <c>SHOW WARNINGS LIMIT</c>: the first 50 rows are kept.</summary>
    protected override string ShowWarningsSql => "SHOW WARNINGS";

    /// <summary>
    /// As on MySQL, and after a USE (<see cref="MySqlResultShape.MaySwitchDatabase"/>) the database the connection is in now: TiDB 8.5
    /// sends no session tracking, so the driver still names the old one. The tab then follows its USE. One round trip after such a
    /// statement, none after others, where a question would reset what the next one reads of them.
    /// </summary>
    async Task<IReadOnlyList<ProviderMessage>> IDbProvider.AfterBatchMessagesAsync(DbConnection connection, string batchText, bool returnedRows, CancellationToken ct)
    {
        var messages = await AfterBatchMessagesAsync(connection, batchText, returnedRows, ct).ConfigureAwait(false);
        if (MySqlResultShape.MaySwitchDatabase(batchText)) await FollowUseAsync(connection, ct).ConfigureAwait(false);
        return messages;
    }

    /// <summary>The same for a USE whose row count the next statement read: asked after that one.</summary>
    Task IDbProvider.AfterUnaskedAsync(DbConnection connection, IReadOnlyList<string> batches, CancellationToken ct) =>
        batches.Any(MySqlResultShape.MaySwitchDatabase) ? FollowUseAsync(connection, ct) : Task.CompletedTask;

    static async Task FollowUseAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DATABASE()";
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string { Length: > 0 } now) Databases.AddOrUpdate(connection, now);
    }

    /// <summary>The database of each connection a USE switched, or that the server was asked for ("" = in none), until Querithm switches it.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, string> Databases = new();

    string? IDbProvider.CurrentDatabase(DbConnection connection) => Databases.TryGetValue(connection, out var now) ? (now.Length > 0 ? now : null) : CurrentDatabase(connection);

    /// <summary>The server's word before the driver's: a reset may leave the connection in another database than the driver says.</summary>
    public override string? OriginScope(DbConnection connection, IReadOnlyList<DbColumn> columns, string batchText, string? names) =>
        names ?? (Databases.TryGetValue(connection, out var now) ? now : connection.Database);

    public Task<string?> ReadDatabaseAsync(DbConnection connection, CancellationToken ct) => ReadDatabaseAsync(connection, "", ct);

    static async Task<string?> ReadDatabaseAsync(DbConnection connection, string first, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = first + "SELECT DATABASE()";
        var now = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? "";
        Databases.AddOrUpdate(connection, now);
        return now.Length > 0 ? now : null;
    }

    /// <summary>What sets the profile's command timeout on each connection ("" = it has none).</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, string> TimeLimits = new();

    public override SessionTrace LeavesOnSession(string text) => MySqlSessionTrace.Read(text, TiDbLanguageService.TiDbMode);

    /// <summary>
    /// As on MySQL, but that TiDB's reset puts the role back, and the database the connection signed in to (both measured on 8.5): it
    /// is read in the same round trip that sets the profile's command timeout again.
    /// </summary>
    public override async Task<bool> ResetAsync(DbConnection connection, CancellationToken ct)
    {
        if (!TimeLimits.TryGetValue(connection, out var timeLimit) || !await base.ResetAsync(connection, ct).ConfigureAwait(false)) return false;
        await ReadDatabaseAsync(connection, timeLimit, ct).ConfigureAwait(false);
        return true;
    }

    async Task IDbProvider.ChangeDatabaseAsync(DbConnection connection, string database, CancellationToken ct)
    {
        await ChangeDatabaseAsync(connection, database, ct).ConfigureAwait(false);
        Databases.Remove(connection);
    }

    /// <summary>
    /// Each connection's id as <c>CONNECTION_ID()</c> reads it at open. On a PD / TiKV cluster TiDB's ids pass 2^31 (measured:
    /// 2,969,567,238), and MySqlConnector's ServerThread is a signed int, so <c>KILL QUERY</c> with it is a syntax error
    /// (<c>KILL QUERY -1325400058</c>); a 64-bit id (TiDB's fallback past its 32-bit pool) is not in the handshake at all.
    /// </summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, System.Runtime.CompilerServices.StrongBox<ulong>> Ids = new();

    /// <summary>The server's id of <paramref name="c"/>: read at open, else the handshake's, read as unsigned.</summary>
    internal static ulong ConnectionIdOf(MySqlConnection c) => Ids.TryGetValue(c, out var id) ? id.Value : unchecked((uint)c.ServerThread);

    /// <summary>The tab's server id where it fits the session's 32-bit field; null for a larger one (shown as unknown, never wrong).</summary>
    public override Task<int?> GetSpidAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult(connection is MySqlConnection c && ConnectionIdOf(c) is var id && id <= int.MaxValue ? (int?)(int)id : null);

    /// <summary>
    /// <c>KILL QUERY id</c> on a connection of its own (the same server and sign-in: CloneWith keeps the password), never
    /// MySqlConnector's Cancel (see the class remarks). Bounded: 3 s to connect, 3 s for the KILL. A KILL that arrives after the
    /// statement ended does nothing on TiDB (measured), so no cleanup statement follows it.
    /// </summary>
    public override void Cancel(DbCommand command)
    {
        if (command.Connection is not MySqlConnection c || c.State != ConnectionState.Open) return;
        // At most one KILL per command: Core reaches Cancel twice for one Cancel (the token's registration and its direct
        // call), and a second KILL, a side-connection handshake later, would stop whatever the connection runs by then —
        // the run's cleanup or the tab's next statement (review 2026-12-08).
        OncePerCommand(command, () => SendKill(c));
    }

    /// <summary>
    /// Runs <paramref name="send"/> for the first cancel of <paramref name="command"/> only; a send that throws unmarks the
    /// command, so a Cancel that comes after the failure returned (the user's, after the row limit's stop failed to connect)
    /// tries again. A Cancel that arrives while the failing send is still in flight is not repeated: the delayed driver
    /// token still ends the run (review 2026-12-08).
    /// </summary>
    internal static void OncePerCommand(DbCommand command, Action send)
    {
        if (!Killed.TryAdd(command, KillSent)) return;
        try { send(); }
        catch
        {
            Killed.Remove(command);
            throw;
        }
    }

    static void SendKill(MySqlConnection c)
    {
        var id = ConnectionIdOf(c);
        var b = KillConnectionString(c.ConnectionString);
        b.Remove("Password"); // CloneWith takes this connection's own
        using var side = c.CloneWith(b.ConnectionString);
        side.RemoteCertificateValidationCallback = c.RemoteCertificateValidationCallback;
        side.Open();
        using var kill = side.CreateCommand();
        kill.CommandText = string.Create(CultureInfo.InvariantCulture, $"KILL QUERY {id}");
        kill.CommandTimeout = 3;
        kill.ExecuteNonQuery();
    }

    /// <summary>
    /// The KILL's side connection: unpooled, 3 s to connect, 3 s for the KILL. CancellationTimeout -1: a KILL that reaches
    /// its own command timeout closes its socket there, and MySqlConnector sends no cancel for it through yet another
    /// connection (its default would, adding up to 2 s plus another handshake per failed KILL; OPEN-ITEMS 2026-12-09).
    /// </summary>
    internal static MySqlConnectionStringBuilder KillConnectionString(string connectionString) =>
        new(connectionString) { Pooling = false, ConnectionTimeout = 3, DefaultCommandTimeout = 3, CancellationTimeout = -1 };

    /// <summary>The commands a KILL was sent for (see <see cref="Cancel"/>); weak, so a finished command is not kept.</summary>
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbCommand, object> Killed = new();
    static readonly object KillSent = new();

    /// <summary>KILL QUERY ends a statement with 1317; max_execution_time with 3024.</summary>
    public override bool IsCancelError(Exception error) =>
        error is MySqlException { ErrorCode: MySqlErrorCode.QueryInterrupted };

    /// <summary>The driver's own cancel failed on TiDB (its SLEEP(0) INTO cleanup, see the class remarks): the connection is gone.</summary>
    internal static bool IsDriverCancelCleanup(Exception ex) =>
        ex is MySqlException { Number: 1064 } m && m.Message.Contains("@__MySqlConnector__Sleep", StringComparison.Ordinal);

    public override IReadOnlyList<ProviderMessage> TranslateException(Exception ex, string? commandText = null)
    {
        if (IsDriverCancelCleanup(ex))
            return [new ProviderMessage(Severity.Error,
                "The statement was cancelled, and the connection was closed doing it (the driver's cancel ends with a statement TiDB cannot run). A transaction open on it was rolled back.", Number: 1317)];
        var messages = base.TranslateException(ex, commandText);
        if (ex is not MySqlException m || (TiDbErrors.Explain(m.Number) ?? TiDbErrors.ExplainText(m.Number, m.Message)) is not { } why) return messages;
        return [.. messages.Select((x, i) => i == 0 ? x with { Message = $"{x.Message} — {why}" } : x)];
    }

    public override Task<Capabilities> GetCapabilitiesAsync(DbConnection connection, CancellationToken ct)
    {
        var product = Product(connection);
        return Task.FromResult(new Capabilities
        {
            Trace = CapabilityInfo.No("Querithm does not implement tracing for TiDB."),
            Debugger = CapabilityInfo.No("TiDB has no stored programs to debug."),
            EstimatedPlan = CapabilityInfo.Yes,
            // SELECT and TABLE statements only (TiDbPlans.WriteRefusal says why for the rest).
            ActualPlan = CapabilityInfo.Yes,
            CreateOrAlter = false,
            EncryptStrict = false,
            MajorVersion = ReleaseOf(connection.ServerVersion)?.Major,
            EngineEdition = product.Name,
            CompletionTier = "tier1+tier2",
            Namespaces = NamespaceModel.Databases,
            Product = product,
        });
    }

    protected override bool IsSystemDatabase(string name) =>
        name.Equals("information_schema", StringComparison.OrdinalIgnoreCase) || name.Equals("performance_schema", StringComparison.OrdinalIgnoreCase)
        || name.Equals("metrics_schema", StringComparison.OrdinalIgnoreCase) || name.Equals("mysql", StringComparison.OrdinalIgnoreCase)
        || name.Equals("sys", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// What TiDB's own error codes mean for the user (Phase D7), appended to the server's message. Codes from TiDB's errno list,
/// checked on the fixtures (single server for limits and conflicts, the PD/TiKV cluster for the storage ones).
/// </summary>
public static class TiDbErrors
{
    public static string? Explain(int number) => number switch
    {
        // pkg/parser/terror CodeResultUndetermined: the commit may or may not have happened.
        2 => "The outcome is not known: the cluster's storage stopped answering while the transaction committed. Check whether the change is there before running it again.",
        // Only where the server sets txn-total-size-limit to other than its default (TiDB 6.5+ otherwise bounds a transaction by
        // the session's memory, tidb_mem_quota_query: 8175 below).
        8004 => "The transaction is larger than the server's limit (txn-total-size-limit). Nothing of it was committed; commit in smaller parts.",
        8025 => "One row (with its index entries) is larger than TiDB's entry limit (txn-entry-size-limit, 6 MB by default). Nothing of it was written.",
        8005 or 9007 => "Another transaction changed the same rows first (a write conflict at commit). This transaction was rolled back; run it again.",
        8027 or 8028 => "A table this transaction used was changed (DDL) while it ran. The transaction was rolled back; run it again.",
        8022 => "TiDB could not commit after retrying. The transaction was rolled back; run it again.",
        8229 => "This transaction's row locks expired before it committed. The transaction was rolled back; run it again.",
        8175 or 8176 => "The statement needed more memory than TiDB allows (tidb_mem_quota_query, 1 GB by default; an open transaction's uncommitted rows count toward it) and was stopped. An open transaction keeps its earlier changes: commit it, or roll it back.",
        1213 => "Two transactions waited on each other's rows (deadlock). TiDB rolled this transaction back; run it again.",
        1205 => "The rows were locked by another transaction for longer than innodb_lock_wait_timeout. The statement was not applied; the transaction is still open.",
        3024 => "The statement ran past max_execution_time (the connection's command timeout) and was stopped. Nothing else changed.",
        9001 or 9002 or 9003 or 9004 or 9005 or 9008 or 9010 or 9011 =>
            "The TiDB cluster's storage (PD / TiKV) did not answer in time. The statement was not applied; run it again when the cluster is healthy.",
        _ => null,
    };

    /// <summary>
    /// What TiDB says by message only (code 1105, "unknown"): a statement stopped while it read TiDB's own memory tables
    /// (information_schema) ends with "context canceled" instead of 3024 or 1317 (measured on 8.5.8 with max_execution_time).
    /// </summary>
    public static string? ExplainText(int number, string message) =>
        number == 1105 && message.Trim().Equals("context canceled", StringComparison.OrdinalIgnoreCase)
            ? "TiDB stopped the statement before it finished: it ran past max_execution_time (the connection's command timeout), or it was cancelled. Nothing else changed."
            : null;
}

/// <summary>
/// TiDB transactions (Phase D7): MySQL's statements (START TRANSACTION [READ ONLY], savepoints with RELEASE, DDL commits
/// implicitly). The state is <c>@@tidb_current_ts</c>, the open transaction's start timestamp (0 outside one) — TiDB has
/// neither MariaDB's @@in_transaction nor performance_schema transaction events.
/// </summary>
public sealed class TiDbTransactions : SqlTransactionControl
{
    public override TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = true, Savepoints = true, ReleaseSavepoint = true, ReadOnlyTransactions = true,
        FailedStatementAbortsTransaction = false,
        UserStatements = ["START TRANSACTION", "BEGIN [WORK]", "COMMIT [WORK]", "ROLLBACK [WORK]", "SAVEPOINT", "RELEASE SAVEPOINT", "ROLLBACK TO [SAVEPOINT]", "SET autocommit"],
    };

    protected override string BeginSql => "START TRANSACTION";
    /// <summary>
    /// TiDB refuses plain <c>START TRANSACTION READ ONLY</c> ("function READ ONLY has only noop implementation", measured on
    /// 8.5.8); a stale read as of now is its read-only transaction: one snapshot, and any write in it fails on the server.
    /// NOW(6), not NOW(): a table created earlier in the same second is visible (measured).
    /// </summary>
    protected override string? BeginReadOnlySql => "START TRANSACTION READ ONLY AS OF TIMESTAMP NOW(6)";
    protected override string CommitSql => "COMMIT";
    protected override string RollbackSql => "ROLLBACK";
    protected override string SavepointSql(string name) => $"SAVEPOINT {name}";
    protected override string RollbackToSavepointSql(string name) => $"ROLLBACK TO SAVEPOINT {name}";
    protected override string? ReleaseSavepointSql(string name) => $"RELEASE SAVEPOINT {name}";

    public override async Task<TxState> StateAsync(DbConnection connection, CancellationToken ct)
    {
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT @@tidb_current_ts";
            var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return v is null or DBNull ? TxState.Unknown : Convert.ToDecimal(v, CultureInfo.InvariantCulture) != 0 ? TxState.Open : TxState.None;
        }
        catch (MySqlException) { return TxState.Unknown; }
    }
}
