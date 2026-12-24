namespace Querithm.Contract;

/// <summary>Contract version; system.ping returns it and the webview refuses to run on a mismatch (§5).</summary>
public static class ContractInfo
{
    public const string Version = "1.37.0";
}

/// <summary>
/// Members are appended as providers land (Phase D); existing spellings never change ("mssql", "pg"). TiDb (Phase D7) speaks
/// MySQL's language and so has no dialect of its own (§16, 2026-12-08).
/// </summary>
public enum Engine { Mssql, Pg, Sqlite, MySql, DuckDb, Oracle, TiDb, ClickHouse, CockroachDb, Cassandra }

/// <summary>
/// Every engine has a dialect of its own (Phase D0a): language calls route by dialect to exactly one provider. One exception
/// (§16, 2026-12-08): TiDB reads MySQL's dialect, and a dialect-only call goes to the MySQL provider (the lowest engine).
/// </summary>
public enum Dialect { Tsql, Pg, Sqlite, MySql, DuckDb, Oracle, ClickHouse, CockroachDb, Cql }

public enum EnvironmentKind { Dev, Staging, Prod, Local, Test }

/// <summary>
/// How a profile signs in. <see cref="None"/> is for engines that take no credentials (file and memory databases): it is
/// never a fallback, so <see cref="Sql"/> stays the enum default (Phase D0a).
/// </summary>
public enum AuthKind { Sql, Windows, Kerberos, EntraInteractive, EntraDeviceCode, EntraToken, Password, None }

/// <summary>
/// Where a profile's database lives (Phase D0a). Server: <see cref="Profile.Host"/>/<see cref="Profile.Port"/> with every
/// encoding the driver understands (PostgreSQL socket directories and failover lists, SQL Server tcp:/np:/lpc:/instance).
/// File: a database file reached only through a shell-granted <see cref="Profile.File"/>. Memory: a database that lives
/// as long as its session.
/// </summary>
public enum LocationKind { Server, File, Memory }

/// <summary>How the SSH tunnel signs in to the bastion. Agent is listed so profiles can say so; it is refused with a reason.</summary>
public enum SshAuthKind { Password, PrivateKey, Agent }

/// <summary>Mssql: Strict | Mandatory | Optional. Pg: Require | VerifyCa | VerifyFull | Prefer | Disable. Cassandra: as Pg, without Prefer.</summary>
public enum TlsMode { Default, Strict, Mandatory, Optional, Require, VerifyCa, VerifyFull, Prefer, Disable }

public enum TxState { None, Open, Unknown }

public enum ExecState { Queued, Running, Streaming, Done, Failed, Cancelled }

public enum Severity { Info, Warning, Error }

/// <summary>
/// Trigger: a DML trigger on a table or view (its parent is <see cref="SnapObject.ParentObjectId"/>). Package / PackageBody
/// (Phase D4, Oracle only): a package specification and its body, two objects with their own ids, status and source; a body
/// names its specification in <see cref="SnapObject.SpecObjectId"/>. DbLink (Oracle: database links) and ForeignServer
/// (PostgreSQL: foreign servers) are database-scoped external objects. Stored by name, so new kinds go at the end and an
/// older build skips the rows it does not know.
/// </summary>
public enum ObjectKind { Table, View, Proc, Func, Tvf, Type, Sequence, Synonym, Trigger, Package, PackageBody, DbLink, ForeignServer }

public enum SnapshotStatus { Empty, Fresh, Stale, Refreshing, Error }

public sealed record Empty;

public sealed record PingResult
{
    public required string Version { get; init; }
    public int Pid { get; init; }
    public long UptimeMs { get; init; }
    public long WorkingSetBytes { get; init; }
}

/// <summary>
/// Something the sidecar met that the user must hear about once (M22): <c>storeReset</c> — store.db was damaged and set
/// aside as <see cref="File"/> (a name in the data folder, never a path), a fresh store was made; <c>storeRefused</c> — a
/// store this build must not open was left as it is (8a review); <c>historyPruned</c> — history retention deleted entries
/// for the first time (announced with system.noticeAdded, since it runs after start).
/// </summary>
public sealed record SystemNotice
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? File { get; init; }
}

/// <summary>
/// A webview render error for the sidecar log (M17). Only what locates the fault: the error's type and message, the
/// script stack and React's component stack, the panel it hit. Never cell values or SQL text; the sidecar caps every field
/// and scrubs the line like any other.
/// </summary>
public sealed record ErrorReport
{
    /// <summary>Where it was caught: <c>root</c> or a panel name ("Results", "Query tab", …).</summary>
    public required string Where { get; init; }
    public string? Name { get; init; }
    public string? Message { get; init; }
    public string? Stack { get; init; }
    public string? ComponentStack { get; init; }
}

public sealed record LogTailParams
{
    /// <summary>How many of the newest log lines (1–500, default 200).</summary>
    public int? Lines { get; init; }
}

/// <summary>Settings → About "Copy diagnostics" (M21): the newest lines of Querithm's own logs, scrubbed again on read.</summary>
public sealed record LogTailResult
{
    public required string LogDir { get; init; }
    public required string[] Lines { get; init; }
}

/// <summary>
/// An engine this build knows (Phase D0g): what the profile editor offers and its defaults, as data. A hidden engine's
/// provider ships behind the dev setting (Phase D merge model): it is not offered, not used to read connection strings, and
/// its profiles do not open until the setting exposes it.
/// </summary>
public sealed record EngineInfo
{
    public required Engine Engine { get; init; }
    public required Dialect Dialect { get; init; }
    public required string Name { get; init; }
    public bool Exposed { get; init; }
    public int? DefaultPort { get; init; }
    public string? DefaultDatabase { get; init; }
    public string? DefaultSchema { get; init; }
    public AuthKind DefaultAuth { get; init; }
    public required AuthKind[] AuthKinds { get; init; }
    public required LocationKind[] Locations { get; init; }
    /// <summary>Phase D4 (O6): why the engine cannot run on this computer (the picker shows it disabled with this text); null when it can.</summary>
    public string? Unavailable { get; init; }
}

public sealed record SettingsGetParams
{
    public string[]? Keys { get; init; }
}

public sealed record SettingEntry
{
    public required string Key { get; init; }
    /// <summary>JSON-encoded value.</summary>
    public required string ValueJson { get; init; }
}

/// <summary>
/// settings.patch: changes some members of a setting whose value is a JSON object (the webview's <c>ui.settings</c>) in
/// one write transaction. Two Querithm instances saving at once each keep the members the other wrote, which a read in
/// one call and a write in the next could not promise (§16, 2026-11-25). Values are JSON-encoded, as in
/// <see cref="SettingEntry"/>. Applied in this order: <see cref="Remove"/>, <see cref="SetWhenNew"/>, <see cref="Set"/>.
/// </summary>
public sealed record SettingsPatchParams
{
    public required string Key { get; init; }
    /// <summary>Members to write: name → JSON-encoded value.</summary>
    public Dictionary<string, string>? Set { get; init; }
    /// <summary>
    /// Members written only when the setting held none before this call (no row, an empty object, or a value that is not
    /// an object): what a first save adds. <see cref="Set"/> still wins for a member in both.
    /// </summary>
    public Dictionary<string, string>? SetWhenNew { get; init; }
    /// <summary>Members to drop.</summary>
    public string[]? Remove { get; init; }
}

/// <summary>The limits the sidecar enforces on settings.patch.</summary>
public static class SettingsPatchLimits
{
    /// <summary>The most members one call may name, across Set, SetWhenNew and Remove together.</summary>
    public const int MaxMembers = 256;
    /// <summary>The longest member name.</summary>
    public const int MaxNameLength = 128;
}

public sealed record SyntheticParams
{
    public int? Rows { get; init; }
    public int? Columns { get; init; }
}
