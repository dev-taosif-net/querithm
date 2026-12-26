using System.Data.Common;

namespace Querithm.Contract.Providers;

/// <summary>How values of a column type are compared (and, for keys, ordered) once read as the grid's text form.</summary>
public enum ValueKind
{
    Text,
    /// <summary>char / nchar: trailing spaces are padding.</summary>
    PaddedText,
    Integer,
    Decimal,
    Float,
    Bool,
    Guid,
    Date,
    DateTime,
    DateTimeOffset,
    Time,
    Binary,
    /// <summary>No order the server and the compare agree on (xml, json, spatial): never a key.</summary>
    Unordered,
    /// <summary>
    /// Phase D1 (SQLite): the declared type says nothing certain, so every value carries its own storage class
    /// (<see cref="StorageValue"/>) and is ordered and compared by it: numbers (integer and real, by value) before text
    /// (code point) before blobs (bytes), as SQLite orders them under the BINARY collation. Against a typed column of
    /// another engine a value must be of a class that fits that type (<see cref="StorageValue.Fits"/>).
    /// </summary>
    Dynamic,
}

/// <summary>
/// Phase D1: a <see cref="ValueKind.Dynamic"/> value as it crosses the compare — its storage class as one letter, then
/// its text: <c>i</c> + the integer, <c>r</c> + the real in round-trip form (<c>Inf</c> / <c>-Inf</c> for the
/// infinities), <c>t</c> + the text, <c>b</c> + <c>0x</c> + the bytes in hex (the grid's form). NULL stays NULL (the class
/// is the grid's <see cref="StorageClass"/>, Phase D0f; <see cref="StorageClass.Null"/> is never tagged).
/// </summary>
public static class StorageValue
{
    public static char Tag(StorageClass c) => c switch
    {
        StorageClass.Integer => 'i', StorageClass.Real => 'r', StorageClass.Text => 't', StorageClass.Blob => 'b',
        _ => throw new ArgumentOutOfRangeException(nameof(c), "NULL has no tag: it stays NULL."),
    };

    public static string Encode(StorageClass c, string text) => Tag(c) + text;

    /// <summary>The class and text of an encoded value; false when the text carries no known tag.</summary>
    public static bool TryDecode(string encoded, out StorageClass c, out string text)
    {
        c = default;
        text = "";
        if (encoded.Length == 0) return false;
        switch (encoded[0])
        {
            case 'i': c = StorageClass.Integer; break;
            case 'r': c = StorageClass.Real; break;
            case 't': c = StorageClass.Text; break;
            case 'b': c = StorageClass.Blob; break;
            default: return false;
        }
        text = encoded[1..];
        return true;
    }

    /// <summary>The text alone, as the grid shows it (an unknown tag is shown as it came).</summary>
    public static string? Display(string? encoded) => encoded == null ? null : TryDecode(encoded, out _, out var t) ? t : encoded;

    /// <summary>The kind of a value of this class when it meets a typed column of another engine.</summary>
    public static ValueKind KindOf(StorageClass c) => c switch
    {
        StorageClass.Integer => ValueKind.Integer,
        StorageClass.Real => ValueKind.Float,
        StorageClass.Text => ValueKind.Text,
        _ => ValueKind.Binary,
    };

    /// <summary>
    /// The storage classes whose values a typed key column of another engine can match: numbers for numbers and
    /// booleans (0 / 1), text for text, GUIDs and date / time text (SQLite's convention), blobs for binary. Empty: none.
    /// </summary>
    public static StorageClass[] Fits(ValueKind typed) => typed switch
    {
        ValueKind.Integer or ValueKind.Bool => [StorageClass.Integer],
        ValueKind.Decimal or ValueKind.Float => [StorageClass.Integer, StorageClass.Real],
        ValueKind.Text or ValueKind.PaddedText or ValueKind.Guid or ValueKind.Date or ValueKind.DateTime or ValueKind.DateTimeOffset or ValueKind.Time => [StorageClass.Text],
        ValueKind.Binary => [StorageClass.Blob],
        ValueKind.Dynamic => [StorageClass.Integer, StorageClass.Real, StorageClass.Text, StorageClass.Blob],
        _ => [],
    };
}

/// <summary>
/// Phase D1: what one side's read must prove about its key in its own snapshot, before its first row: the table (or the
/// custom query's body) and the key columns, and for each column whether the storage classes it holds are wanted (the
/// other side's column is a typed engine's). <paramref name="Trimmed"/>: the merge compares that column's text without its
/// trailing spaces (the other side pads, or is fixed-length text), while the server orders it untrimmed.
/// </summary>
public sealed record KeyProofRequest(string? Schema, string? Table, string? QueryPrefix, string? QueryBody, IReadOnlyList<string> KeyColumns, IReadOnlyList<bool> WantClasses,
    IReadOnlyList<bool>? Trimmed = null);

/// <summary>
/// Phase D1: whether a dynamic key column holds integers, and reals of 2^53 or more (whose order against integers the
/// compare cannot read exactly), in the proof's snapshot: the two sides of a SQLite ↔ SQLite compare are checked together.
/// </summary>
public readonly record struct KeyNumbers(bool Integers, bool BigReals);

/// <summary>
/// The proof's outcome: a refusal (why the key does not identify rows exactly), else the storage classes each key column
/// holds in this snapshot (when asked for), and how the uniqueness was proven (shown with the result).
/// </summary>
public sealed record KeyProof(string? Refusal, IReadOnlyList<StorageClass[]>? Classes = null, string? Note = null, IReadOnlyList<KeyNumbers>? Numbers = null);

/// <summary>
/// A provider's data-compare rules: every engine orders keys in an order the compare reproduces in .NET —
/// text by code point (a binary collation), GUIDs by their canonical text — and runs custom queries read-only.
/// </summary>
public interface IDataCompareDialect
{
    ValueKind KindOf(string? columnType);

    /// <summary>ORDER BY expression for a key column in code-point / canonical order.</summary>
    string OrderExpression(string columnExpr, ValueKind kind);

    /// <summary>
    /// The ORDER BY expression given the column's own type and the connection that reads (Oracle orders an NCHAR /
    /// NVARCHAR2 key through an AL32UTF8 database character set, as it is elsewhere). What Core uses; the kind's
    /// expression where a dialect needs no more.
    /// </summary>
    string OrderExpression(string columnExpr, ValueKind kind, string? columnType, System.Data.Common.DbConnection connection) => OrderExpression(columnExpr, kind);

    /// <summary>
    /// What this connection's server sorts differently from the compare's code-point order for this key column, or null:
    /// Oracle sorts text by the bytes of its character set, code-point order only in some. Asked on the connection that
    /// reads; when the merge then finds a side's keys out of order, the reason is added to its message. Not a refusal: keys
    /// whose characters sort alike either way (plain ASCII) compare as before.
    /// </summary>
    string? KeyOrderCaveat(System.Data.Common.DbConnection connection, string? columnType) => null;

    /// <summary>The engine compares text keys as if trailing spaces were absent (SQL Server pads; PostgreSQL text does not).</summary>
    bool PadsTrailingSpaces { get; }

    /// <summary>Why a custom query cannot be used (not exactly one SELECT), or null.</summary>
    string? QueryRefusal(string sql);

    /// <summary>
    /// An accepted custom query as a derived table: <c>{Prefix}SELECT … FROM (\n{Body}\n) AS q</c>. The body has no
    /// trailing semicolon or comment; what cannot sit inside a derived table moves out (SQL Server: the WITH clause goes
    /// to the prefix, and an ORDER BY without TOP/OFFSET is dropped, as the compare orders by the key itself).
    /// </summary>
    (string Prefix, string Body) DerivedQuery(string sql);

    /// <summary>Shown with the result: how to get a consistent read of a busy table.</summary>
    string IsolationHint { get; }

    /// <summary>Statements around inserts that write an identity column (SQL Server IDENTITY_INSERT), or null.</summary>
    (string On, string Off)? IdentityInsert(string table);

    /// <summary>Clause after the column list for inserts into an identity column (PostgreSQL OVERRIDING SYSTEM VALUE), or null.</summary>
    string? InsertOverriding { get; }

    /// <summary>Rows per multi-row VALUES list (SQL Server allows 1,000).</summary>
    int InsertBatch { get; }

    /// <summary>The sync script's transaction: begin (with any session settings) and commit.</summary>
    (string Begin, string Commit) SyncTransaction { get; }

    /// <summary>Phase D7: a line the sync script's header adds about the engine's transaction limits (TiDB's memory quota), or null.</summary>
    string? SyncNote => null;

    /// <summary>
    /// The columns of a target table no INSERT can give a value (CockroachDB's GENERATED ALWAYS identity: it has no OVERRIDING
    /// SYSTEM VALUE), read on the compare's own connection to it; a sync script that inserts into one is refused. None on
    /// an engine whose script can write them (<see cref="IdentityInsert"/>, <see cref="InsertOverriding"/>).
    /// </summary>
    Task<IReadOnlyList<string>> NeverInsertableAsync(System.Data.Common.DbConnection connection, string schema, string table, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Phase D4 S11: the engine stores an empty string as NULL (Oracle), so a compare with it on either side counts '' and
    /// NULL as one value — the difference could never be synced away.
    /// </summary>
    bool EmptyTextIsNull => false;

    /// <summary>
    /// The engine counts days before 1582-10-15 in the Julian calendar, so 1582-10-15 follows 1582-10-04 (Oracle): it orders a
    /// key with an offset within hours of the switch by that count. The others have the days between (proleptic Gregorian).
    /// </summary>
    bool JulianBefore1582 => false;

    /// <summary>
    /// Phase D4 S11: why values of this type are not compared at all (they are read in part, or as text that says nothing
    /// of the value: Oracle LOBs, XMLTYPE, objects), or null. Such a column is left out with the reason, and is never a key.
    /// </summary>
    string? ValueRefusal(string? columnType) => null;

    /// <summary>Phase D4 S11: a custom query's column types come from the provider's <c>DescribeColumns</c> (the catalog's names), not the driver's.</summary>
    bool QueryTypesFromProvider => false;

    /// <summary>
    /// The read's snapshot is older than the table's last DDL (Oracle ORA-01466: a table created or altered seconds before a
    /// READ ONLY transaction): the read ends its transaction, waits <see cref="SnapshotRetryDelay"/> and runs once more.
    /// Asked only when the SELECT itself fails, before any row is read.
    /// </summary>
    bool SnapshotTooOld(Exception ex) => false;

    /// <summary>How long a <see cref="SnapshotTooOld"/> read waits before its one retry.</summary>
    TimeSpan SnapshotRetryDelay => TimeSpan.FromSeconds(3);

    // ---------------------------------------------------------------- Phase D1 (SQLite)

    /// <summary>
    /// The SELECT-list expression that reads a <see cref="ValueKind.Dynamic"/> column as a <see cref="StorageValue"/>
    /// (class letter + text); only asked for columns of that kind.
    /// </summary>
    string TaggedValueText(string expr) => throw new NotSupportedException("This engine's values have declared types.");

    /// <summary>
    /// Opens the snapshot a read and its key proof share where the engine has no read-only transaction (SQLite: BEGIN, whose
    /// first read fixes the snapshot; not when the tab already has a transaction open, whose snapshot the read joins).
    /// True when it opened one: the read's end rolls it back.
    /// </summary>
    Task<bool> BeginSnapshotAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Proves, in the read's snapshot and before its SELECT, that the key identifies each row exactly: unique (a constraint,
    /// else the rows themselves), never NULL, and matched by its exact value (no collation folding text together). Null:
    /// the engine's own key semantics need no proof (the server engines; the merge still stops on a repeated key).
    /// </summary>
    Task<KeyProof?> ProveKeyAsync(DbConnection connection, KeyProofRequest request, CancellationToken ct) => Task.FromResult<KeyProof?>(null);

    /// <summary>
    /// Both sides of one tab (two tables of one file) can stream at once on its single connection (SQLite runs several
    /// reading statements on one connection; the target joins the source's read transaction, so both read one snapshot).
    /// False: a session-owned engine's compare needs a tab per side (DuckDB).
    /// </summary>
    bool ReadsBothSidesOnOneConnection => false;

    /// <summary>
    /// The sync script's literal for a value of the given class (SQLite keeps the class the source had: <c>5</c>,
    /// <c>5.0</c>, <c>'5'</c>, <c>X'05'</c>), or null to use the edit dialect's literal for the column's type.
    /// </summary>
    string? StorageLiteral(StorageClass c, string text) => null;
}
