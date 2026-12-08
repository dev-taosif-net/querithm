using System.Data.Common;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Oracle;

namespace Querithm.Providers.Oracle;

/// <summary>
/// Data compare on Oracle (D4 S11). Keys are read in an order the .NET merge reproduces: text by its binary code
/// (<c>NLSSORT(x, 'NLS_SORT=BINARY')</c> in the ORDER BY itself, so the session's NLS_SORT — which ODP.NET derives from this
/// computer's language — never decides it and nothing about the pooled session changes); numbers exactly (NUMBER's 38
/// digits, through Core's exact comparer); DATE and TIMESTAMP by value. CHAR is padded text; intervals, ROWIDs, LOBs, LONG,
/// XMLTYPE, JSON, VECTOR and object types are never keys, and LOB-like values are not compared at all (the grid's text of
/// them is partial or a placeholder). Oracle stores '' as NULL, so the two are one value (<see cref="EmptyTextIsNull"/>).
/// BINARY order is the bytes of the column's character set: code-point order for VARCHAR2 / CHAR only in an AL32UTF8,
/// US7ASCII or WE8ISO8859P1 database, and NCHAR / NVARCHAR2 (UTF-16) are ordered through an AL32UTF8 database character
/// set; elsewhere keys whose characters sort differently stop the merge, and its message names the character set
/// (<see cref="KeyOrderCaveat"/>).
/// A custom query must be one SELECT (or WITH … SELECT) without FOR UPDATE; it runs in a READ ONLY transaction. The sync
/// script is one anonymous PL/SQL block: Oracle undoes every change of a block that fails, so nothing is half-applied, and
/// a session in autocommit commits it once at its end.
/// </summary>
public sealed class OracleDataCompare : IDataCompareDialect
{
    public ValueKind KindOf(string? columnType)
    {
        var t = OracleColumnType.Parse(columnType);
        return t.Kind switch
        {
            OracleValueKind.Number => t.Scale == 0 ? ValueKind.Integer : ValueKind.Decimal,
            OracleValueKind.BinaryFloat or OracleValueKind.BinaryDouble => ValueKind.Float,
            OracleValueKind.Date or OracleValueKind.Timestamp or OracleValueKind.TimestampLtz => ValueKind.DateTime,
            OracleValueKind.TimestampTz => ValueKind.DateTimeOffset,
            OracleValueKind.Char or OracleValueKind.NChar => ValueKind.PaddedText,
            OracleValueKind.VarChar or OracleValueKind.NVarChar => ValueKind.Text,
            OracleValueKind.Raw => ValueKind.Binary,
            OracleValueKind.Boolean => ValueKind.Bool,
            _ => ValueKind.Unordered,
        };
    }

    public string OrderExpression(string columnExpr, ValueKind kind) => kind switch
    {
        ValueKind.Text or ValueKind.PaddedText => $"NLSSORT({columnExpr}, 'NLS_SORT=BINARY')",
        _ => columnExpr,
    };

    /// <summary>
    /// NCHAR / NVARCHAR2 are stored in UTF-16 (AL16UTF16, or Oracle's UTF8, which is CESU-8): their BINARY order puts a
    /// character above U+FFFF before U+E000–U+FFFF. Where the database character set is AL32UTF8 they are converted to it
    /// first (lossless there) and sort by code point like every other engine's keys; elsewhere, or with the character set
    /// unknown, they keep their own order (a conversion could lose characters), and <see cref="KeyOrderCaveat"/> says so.
    /// </summary>
    public string OrderExpression(string columnExpr, ValueKind kind, string? columnType, DbConnection connection) =>
        kind is ValueKind.Text or ValueKind.PaddedText && ConvertsLosslessly(OracleColumnType.Parse(columnType), connection)
            ? $"NLSSORT(TO_CHAR({columnExpr}), 'NLS_SORT=BINARY')"
            : OrderExpression(columnExpr, kind);

    /// <summary>
    /// Longest NCHAR / NVARCHAR2 (in characters) TO_CHAR converts under MAX_STRING_SIZE = STANDARD: at most 3 bytes per
    /// character in AL32UTF8 (a character above U+FFFF is two UTF-16 units, 4 bytes), and a VARCHAR2 of 4,000 bytes.
    /// Longer values fail with ORA-01401 (measured on the fixture with 1,400 × U+20AC).
    /// </summary>
    internal const int NationalToCharLimit = 4000 / 3;

    /// <summary>An NCHAR / NVARCHAR2 column TO_CHAR converts whole and losslessly: an AL32UTF8 database and a declared length within the limit.</summary>
    static bool ConvertsLosslessly(OracleColumnType t, DbConnection connection) =>
        t.Kind is OracleValueKind.NChar or OracleValueKind.NVarChar && OracleCharsets.Of(connection)?.Database == "AL32UTF8"
        && t.Length is > 0 and <= NationalToCharLimit;

    /// <summary>Database character sets whose byte order is code-point order (Latin-1's bytes are its code points).</summary>
    static bool BytesInCodePointOrder(string charset) => charset is "AL32UTF8" or "US7ASCII" or "WE8ISO8859P1";

    /// <summary>
    /// A text key whose BINARY order on this database differs from code-point order for some characters, with the reason;
    /// null where it does not, for other types, and where the character set is unknown. Keys whose characters sort alike
    /// either way (plain ASCII, say) still compare; the merge stops only when keys really arrive out of order, and then
    /// names this.
    /// </summary>
    public string? KeyOrderCaveat(DbConnection connection, string? columnType)
    {
        var t = OracleColumnType.Parse(columnType);
        if (t.Kind is not (OracleValueKind.Char or OracleValueKind.VarChar or OracleValueKind.NChar or OracleValueKind.NVarChar)) return null;
        if (OracleCharsets.Of(connection) is not { } cs) return null;
        var national = t.Kind is OracleValueKind.NChar or OracleValueKind.NVarChar;
        if (national ? ConvertsLosslessly(t, connection) : BytesInCodePointOrder(cs.Database)) return null;
        var why = cs.Database == "AL32UTF8"
            ? $"its declared length is unknown or over {NationalToCharLimit.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} characters"
            : $"the database character set is {cs.Database}, not AL32UTF8";
        return national
            ? $"Oracle sorts {t.Name} text in UTF-16 order, which puts characters above U+FFFF before U+E000–U+FFFF ({why}). " +
              "Choose another key column, or compare queries that key on a number or a date."
            : $"Oracle sorts {t.Name} text by the bytes of the database character set {cs.Database}, which is not character order for every character " +
              "(only AL32UTF8, US7ASCII and WE8ISO8859P1 are). Choose another key column, or compare queries that key on a number or a date.";
    }

    /// <summary>VARCHAR2 compares without padding; CHAR is <see cref="ValueKind.PaddedText"/> by its kind.</summary>
    public bool PadsTrailingSpaces => false;

    public bool EmptyTextIsNull => true;

    public bool QueryTypesFromProvider => true;

    /// <summary>
    /// ORA-01466: Oracle maps DDL time to SCNs only every few seconds, so a READ ONLY transaction started just after a CREATE
    /// or ALTER may refuse the table (CI 43581675301: a compare right after its tables were created).
    /// </summary>
    public bool SnapshotTooOld(Exception ex) => ex is global::Oracle.ManagedDataAccess.Client.OracleException o && OracleErrors.Code(o) == 1466;

    public string? ValueRefusal(string? columnType)
    {
        var t = OracleColumnType.Parse(columnType);
        return t.Kind switch
        {
            OracleValueKind.Clob or OracleValueKind.Blob => $"{t.Name} values are read in part, so they are not compared",
            OracleValueKind.Long or OracleValueKind.LongRaw => $"{t.Name} values cannot be read in a compare",
            OracleValueKind.BFile => "a BFILE points to a file on the server",
            OracleValueKind.Xml or OracleValueKind.Json or OracleValueKind.Vector => $"{t.Name} values are not compared",
            OracleValueKind.Object => $"{columnType} is an object or collection type, which Querithm does not read",
            _ => null,
        };
    }

    static List<OracleToken> Code(string sql)
    {
        var statements = OracleSplitter.Split(sql).Where(s => s.Code.Any()).ToList();
        return statements.Count == 1 ? statements[0].Code.ToList() : [];
    }

    public string? QueryRefusal(string sql)
    {
        var statements = OracleSplitter.Split(sql).Where(s => s.Code.Any()).ToList();
        if (statements.Count == 0) return "The query is empty.";
        if (statements.Count > 1) return "A compared query must be exactly one statement.";
        var st = statements[0];
        if (st.Kind == OracleStatementKind.ClientCommand) return "A compared query must be a SELECT, not a SQL*Plus command.";
        var code = st.Code.ToList();
        if (code.Count > 1 && code[0].Is("WITH") && (code[1].Is("FUNCTION") || code[1].Is("PROCEDURE"))) return "A compared query cannot declare PL/SQL (WITH FUNCTION).";
        if (st.Kind == OracleStatementKind.PlSql) return "A compared query must be a SELECT, not a PL/SQL block.";
        while (code.Count > 0 && code[^1].IsP(";")) code.RemoveAt(code.Count - 1);
        if (code.Count == 0) return "The query is empty.";
        if (!(code[0].Is("SELECT") || code[0].Is("WITH") || code[0].IsP("("))) return "A compared query must be a SELECT (or WITH … SELECT).";
        // Top-level words only: FOR UPDATE locks rows, WITH FUNCTION declares PL/SQL, a WITH must end in a SELECT.
        var depth = 0;
        for (var i = 0; i < code.Count; i++)
        {
            if (code[i].IsP("(")) depth++;
            else if (code[i].IsP(")")) depth--;
            if (depth != 0) continue;
            if (code[i].Is("FOR") && i + 1 < code.Count && code[i + 1].Is("UPDATE")) return "A compared query cannot lock rows (FOR UPDATE).";
            if (i == 0 && code[0].Is("WITH") && code.Count > 1 && (code[1].Is("FUNCTION") || code[1].Is("PROCEDURE"))) return "A compared query cannot declare PL/SQL (WITH FUNCTION).";
        }
        if (code[0].Is("WITH"))
        {
            depth = 0;
            var verb = "";
            foreach (var t in code.Skip(1))
            {
                if (t.IsP("(")) depth++;
                else if (t.IsP(")")) depth--;
                else if (depth == 0 && t.Kind == OracleTokenKind.Word && t.Text.ToUpperInvariant() is "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "MERGE") { verb = t.Text.ToUpperInvariant(); break; }
            }
            if (verb != "SELECT") return "A compared query must be a SELECT (or WITH … SELECT).";
        }
        return null;
    }

    /// <summary>Oracle takes WITH and ORDER BY inside an inline view: only the trailing semicolon (or <c>/</c>) and comments go.</summary>
    public (string Prefix, string Body) DerivedQuery(string sql)
    {
        var code = Code(sql);
        while (code.Count > 0 && (code[^1].IsP(";") || code[^1].IsP("/"))) code.RemoveAt(code.Count - 1);
        if (code.Count == 0) return ("", sql);
        return ("", sql[code[0].Offset..code[^1].End]);
    }

    public string IsolationHint =>
        "Rows that change while the compare reads show up as differences: compare a quiet copy, or read both sides AS OF one SCN or TIMESTAMP in custom queries (Flashback Query).";

    /// <summary>GENERATED BY DEFAULT identity columns take the copied values; a GENERATED ALWAYS one refuses them, and the server says so.</summary>
    public (string On, string Off)? IdentityInsert(string table) => null;
    public string? InsertOverriding => null;

    /// <summary>Oracle 19c has no multi-row VALUES: one INSERT per row.</summary>
    public int InsertBatch => 1;

    /// <summary>One anonymous block: a failed statement undoes the whole block (Oracle rolls back the call), so nothing is half-applied.</summary>
    public (string Begin, string Commit) SyncTransaction => (
        "-- One PL/SQL block: if a statement fails, Oracle undoes the whole block. Outside a transaction it commits when the block ends;\n" +
        "-- inside your open transaction it becomes part of it (COMMIT or ROLLBACK it yourself).\nBEGIN",
        "END;\n/");
}

/// <summary>
/// The database's character sets (NLS_DATABASE_PARAMETERS), read with the product at open (<see cref="OracleProvider"/>)
/// and kept with the connection: what data compare needs to know about the order Oracle sorts text keys in.
/// </summary>
internal static class OracleCharsets
{
    internal sealed record Sets(string Database, string? National);

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbConnection, Sets> Known = new();

    internal static void Set(DbConnection c, string database, string? national) =>
        Known.AddOrUpdate(c, new Sets(database.Trim().ToUpperInvariant(), national?.Trim().ToUpperInvariant()));

    internal static Sets? Of(DbConnection c) => Known.TryGetValue(c, out var s) ? s : null;
}
