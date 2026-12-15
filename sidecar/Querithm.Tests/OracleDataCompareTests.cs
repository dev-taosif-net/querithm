using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Compare;
using Querithm.Providers.Oracle;

namespace Querithm.Tests;

/// <summary>
/// D4 S11 data compare on Oracle: kinds of every catalog type, keys ordered in binary text order in the ORDER BY itself,
/// LOB-like values refused with the reason, custom queries (one SELECT / WITH … SELECT, no FOR UPDATE, no PL/SQL), the
/// sync block; Core's exact numbers (38-digit keys apart, 1.50 = 1.5) and '' = NULL when either side is Oracle.
/// </summary>
public sealed class OracleDataCompareTests
{
    static readonly OracleDataCompare D = new();

    [Theory]
    [InlineData("NUMBER(10)", ValueKind.Integer)]
    [InlineData("NUMBER(38)", ValueKind.Integer)]
    [InlineData("INTEGER", ValueKind.Integer)]
    [InlineData("NUMBER(12,2)", ValueKind.Decimal)]
    [InlineData("NUMBER", ValueKind.Decimal)]
    [InlineData("FLOAT(126)", ValueKind.Decimal)]
    [InlineData("BINARY_DOUBLE", ValueKind.Float)]
    [InlineData("DATE", ValueKind.DateTime)]
    [InlineData("TIMESTAMP(9)", ValueKind.DateTime)]
    [InlineData("TIMESTAMP(6) WITH LOCAL TIME ZONE", ValueKind.DateTime)]
    [InlineData("TIMESTAMP(6) WITH TIME ZONE", ValueKind.DateTimeOffset)]
    [InlineData("CHAR(3 BYTE)", ValueKind.PaddedText)]
    [InlineData("NCHAR(3)", ValueKind.PaddedText)]
    [InlineData("VARCHAR2(40 CHAR)", ValueKind.Text)]
    [InlineData("NVARCHAR2(40)", ValueKind.Text)]
    [InlineData("RAW(16)", ValueKind.Binary)]
    [InlineData("BOOLEAN", ValueKind.Bool)]
    [InlineData("INTERVAL DAY(2) TO SECOND(6)", ValueKind.Unordered)]
    [InlineData("ROWID", ValueKind.Unordered)]
    [InlineData("CLOB", ValueKind.Unordered)]
    [InlineData("APP.ADDRESS_T", ValueKind.Unordered)]
    public void Kinds(string type, ValueKind kind) => Assert.Equal(kind, D.KindOf(type));

    [Fact]
    public void Text_keys_order_by_their_binary_code_whatever_the_sessions_NLS_SORT()
    {
        Assert.Equal("NLSSORT(\"NAME\", 'NLS_SORT=BINARY')", D.OrderExpression("\"NAME\"", ValueKind.Text));
        Assert.Equal("NLSSORT(q.\"C\", 'NLS_SORT=BINARY')", D.OrderExpression("q.\"C\"", ValueKind.PaddedText));
        Assert.Equal("\"ID\"", D.OrderExpression("\"ID\"", ValueKind.Integer));
        Assert.False(D.PadsTrailingSpaces);
        Assert.True(D.EmptyTextIsNull);
        Assert.True(D.QueryTypesFromProvider);
        // What Core asks for, with the column's type and the reading connection: VARCHAR2 / CHAR as they are; NCHAR /
        // NVARCHAR2 (UTF-16, whose BINARY order puts U+10000 and up before U+E000) through an AL32UTF8 database character
        // set, in code-point order, and as they are where the character set is another or unknown (no lossy conversion).
        using var utf8 = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(utf8, "AL32UTF8", "AL16UTF16");
        using var cp1252 = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(cp1252, "WE8MSWIN1252", "AL16UTF16");
        using var unknown = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        Assert.Equal("NLSSORT(\"NAME\", 'NLS_SORT=BINARY')", D.OrderExpression("\"NAME\"", ValueKind.Text, "VARCHAR2(40 CHAR)", utf8));
        Assert.Equal("NLSSORT(RTRIM(\"C\", ' '), 'NLS_SORT=BINARY') NULLS FIRST", D.OrderExpression("\"C\"", ValueKind.PaddedText, "CHAR(3)", cp1252));
        Assert.Equal("NLSSORT(TO_CHAR(\"N\"), 'NLS_SORT=BINARY')", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(40)", utf8));
        // CHAR / NCHAR compare without their trailing blanks, as the merge does: TO_CHAR and SUBSTR4 keep them, so RTRIM.
        Assert.Equal("NLSSORT(TO_CHAR(RTRIM(\"N\", ' ')), 'NLS_SORT=BINARY') NULLS FIRST", D.OrderExpression("\"N\"", ValueKind.PaddedText, "NCHAR(3)", utf8));
        Assert.Contains("SUBSTR4(RTRIM(\"C\", ' '), 500, 499)", D.OrderExpression("\"C\"", ValueKind.PaddedText, "CHAR(2000)", utf8));
        Assert.StartsWith("NLSSORT(RTRIM(\"C\", ' '), 'NLS_SORT=BINARY') NULLS FIRST, CASE WHEN LENGTHB(RTRIM(\"C\", ' ')) > 1999 THEN",
            D.OrderExpression("\"C\"", ValueKind.PaddedText, "CHAR(2000)", utf8)); // NLSSORT keeps an all-blank CHAR's blanks: trimmed first
        // A UTF8 (CESU-8) national character set beside an AL32UTF8 database: one ASCII code point is one byte there.
        using var utf8National = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(utf8National, "AL32UTF8", "UTF8");
        Assert.Contains("CASE WHEN LENGTHB(\"N\") > 499 THEN", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(2000)", utf8National));
        Assert.Equal(9, Pieces(D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2", utf8National))); // unknown: 4,000 one-byte characters
        // A national character set the connection did not read counts as UTF8 (the more characters): 4,000, 9 items.
        using var nationalUnknown = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(nationalUnknown, "AL32UTF8", null);
        Assert.Equal(9, Pieces(D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2", nationalUnknown)));
        Assert.Equal("NLSSORT(\"N\", 'NLS_SORT=BINARY')", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(40)", cp1252));
        Assert.Equal("NLSSORT(\"N\", 'NLS_SORT=BINARY')", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(40)", unknown));
        Assert.Equal("\"ID\"", D.OrderExpression("\"ID\"", ValueKind.Integer, "NUMBER(10)", utf8));
        // NLSSORT's BINARY key keeps 1,999 bytes of a value (measured: 2,000 with its closing zero byte, under MAX_STRING_SIZE
        // = STANDARD). A key that can be longer is ordered by SUBSTR4 pieces of 499 code points (4 bytes each at most; SUBSTRC
        // would keep combining marks with their letter, unbounded), a missing piece (a shorter value) first; national text
        // through TO_CHAR in an AL32UTF8 database (3 bytes a UTF-16 unit at most).
        Assert.Equal("NLSSORT(TO_CHAR(\"N\"), 'NLS_SORT=BINARY')", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(666)", utf8));
        Assert.Equal(
            "NLSSORT(TO_CHAR(SUBSTR4(\"N\", 1, 499)), 'NLS_SORT=BINARY'), CASE WHEN LENGTHB(\"N\") > 998 THEN NLSSORT(TO_CHAR(SUBSTR4(\"N\", 500, 499)), 'NLS_SORT=BINARY') END NULLS FIRST",
            D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(667)", utf8));
        Assert.Equal(5, Pieces(D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(2000)", utf8)));
        Assert.Equal(5, Pieces(D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2", utf8))); // unknown: the type's longest, 2,000
        Assert.Null(D.KeyOrderCaveat(utf8, "NVARCHAR2(2000)"));
        // The same cut applies to VARCHAR2 / CHAR: a declared length that can pass 1,999 bytes is ordered in pieces too.
        Assert.Equal("NLSSORT(\"V\", 'NLS_SORT=BINARY')", D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(1999 BYTE)", utf8));
        Assert.Equal(9, Pieces(D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(4000 BYTE)", utf8)));
        Assert.StartsWith("NLSSORT(\"V\", 'NLS_SORT=BINARY'), CASE WHEN LENGTHB(\"V\") > 1999 THEN NLSSORT(SUBSTR4(\"V\", 500, 499), 'NLS_SORT=BINARY') END NULLS FIRST, ",
            D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(4000 BYTE)", utf8));
        Assert.Equal(2, Pieces(D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(500 CHAR)", utf8))); // 2,000 bytes at most
        Assert.Equal(5, Pieces(D.OrderExpression("\"C\"", ValueKind.PaddedText, "CHAR(2000)", cp1252)));
        Assert.Equal(13, Pieces(D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2", unknown))); // unknown length and character set: 4,000 bytes, 6 a code point
        // A custom query's column says neither BYTE nor CHAR: its length may count characters (VARCHAR2(1000 CHAR) arrives
        // as VARCHAR2(1000)), so up to 4 bytes each, within the 4,000 a VARCHAR2 holds.
        Assert.Equal(3, Pieces(D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(1000)", utf8)));
        Assert.Equal("NLSSORT(\"V\", 'NLS_SORT=BINARY')", D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(499)", utf8));
        Assert.Equal(5, Pieces(D.OrderExpression("\"C\"", ValueKind.PaddedText, "CHAR", utf8))); // no length: up to 2,000
        // Oracle's UTF8 (CESU-8) takes 6 bytes for a character above U+FFFF: pieces of 333 code points.
        using var cesu = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(cesu, "UTF8", "UTF8");
        Assert.Contains("SUBSTR4(\"V\", 334, 333)", D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(4000 BYTE)", cesu));
        Assert.Equal(4, Pieces(D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(1000)", cesu))); // stored UTF8: 4,000 bytes at most
        Assert.DoesNotContain("TO_CHAR", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(1000)", cesu));
        // MAX_STRING_SIZE = EXTENDED: the key keeps 32,766 bytes, pieces of 8,191 characters; an unknown NVARCHAR2 is up to 16,383.
        using var extended = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(extended, "AL32UTF8", "AL16UTF16", 32767);
        Assert.Equal("NLSSORT(TO_CHAR(\"N\"), 'NLS_SORT=BINARY')", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(2000)", extended));
        Assert.Contains("SUBSTR4(\"N\", 8192, 8191)", D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2(16383)", extended));
        Assert.Equal(3, Pieces(D.OrderExpression("\"N\"", ValueKind.Text, "NVARCHAR2", extended)));
        Assert.Equal("NLSSORT(\"V\", 'NLS_SORT=BINARY')", D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(32766 BYTE)", extended));
        Assert.Equal(5, Pieces(D.OrderExpression("\"V\"", ValueKind.Text, "VARCHAR2(32767 BYTE)", extended)));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: against SQL Server (or TiDB) the plan pads and the merge trims every text key, so a VARCHAR2 /
    /// NVARCHAR2 key is ordered trimmed too: Core asks for the padded order (DataCompareService.OrderKind), which is
    /// RTRIM(col, ' ') with an all-blank value (NULL) first. Without padding the key keeps its untrimmed order.
    /// </summary>
    [Fact]
    public void A_varchar2_key_is_ordered_trimmed_when_the_other_side_pads()
    {
        Assert.Equal(ValueKind.PaddedText, DataCompareService.OrderKind(ValueKind.Text, paddedKeys: true));
        Assert.Equal(ValueKind.Text, DataCompareService.OrderKind(ValueKind.Text, paddedKeys: false));
        Assert.Equal(ValueKind.Integer, DataCompareService.OrderKind(ValueKind.Integer, paddedKeys: true));
        Assert.Equal(ValueKind.Dynamic, DataCompareService.OrderKind(ValueKind.Dynamic, paddedKeys: true));
        using var cp1252 = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        OracleCharsets.Set(cp1252, "WE8MSWIN1252", "AL16UTF16");
        var kind = DataCompareService.OrderKind(D.KindOf("VARCHAR2(10 BYTE)"), paddedKeys: true);
        Assert.Equal("NLSSORT(RTRIM(\"K\", ' '), 'NLS_SORT=BINARY') NULLS FIRST", D.OrderExpression("\"K\"", kind, "VARCHAR2(10 BYTE)", cp1252));
        Assert.Equal("NLSSORT(\"K\", 'NLS_SORT=BINARY')", D.OrderExpression("\"K\"", D.KindOf("VARCHAR2(10 BYTE)"), "VARCHAR2(10 BYTE)", cp1252));
        // The merge's order on the trimmed keys: ' ' (empty) first, then 'ab' before 'ab' + TAB, as RTRIM orders them.
        var keys = new[] { " ", "ab ", "ab\t", "b" }.Select(k => KeyComparers.Normalize(ValueKind.Text, k, padded: true, "K")).ToList();
        for (var i = 1; i < keys.Count; i++) Assert.True(KeyComparers.CompareKeys([keys[i - 1]], [keys[i]]) < 0);
    }

    /// <summary>ORDER BY items: the head, then one guarded piece each.</summary>
    static int Pieces(string order) => 1 + order.Split("CASE WHEN").Length - 1;

    /// <summary>
    /// BINARY order is the bytes of the database character set: code-point order (what the merge matches rows in) for
    /// VARCHAR2 / CHAR keys in AL32UTF8, US7ASCII and WE8ISO8859P1 only, and NCHAR / NVARCHAR2 keys are put in it only
    /// through an AL32UTF8 database character set. Elsewhere a text key has a caveat naming the character set, which the
    /// compare adds when keys arrive out of order; such keys are not refused up front (plain ASCII keys sort alike either
    /// way). Other types, and a connection whose character set is unknown, have none.
    /// </summary>
    [Theory]
    [InlineData("AL32UTF8", "VARCHAR2(40)", null)]
    [InlineData("AL32UTF8", "NVARCHAR2(40)", null)]
    [InlineData("US7ASCII", "CHAR(3)", null)]
    [InlineData("WE8ISO8859P1", "VARCHAR2(40)", null)]
    [InlineData("WE8ISO8859P1", "NCHAR(3)", "UTF-16 order, which puts characters above U+FFFF before U+E000–U+FFFF (the database character set is WE8ISO8859P1")]
    [InlineData("WE8MSWIN1252", "VARCHAR2(40)", "bytes of the database character set WE8MSWIN1252")]
    [InlineData("WE8MSWIN1252", "CHAR(3)", "bytes of the database character set WE8MSWIN1252")]
    [InlineData("UTF8", "VARCHAR2(40)", "bytes of the database character set UTF8")]
    [InlineData("JA16SJIS", "NVARCHAR2(10)", "the database character set is JA16SJIS")]
    [InlineData("WE8MSWIN1252", "NUMBER(10)", null)]
    [InlineData("WE8MSWIN1252", "DATE", null)]
    public void Text_keys_whose_binary_order_is_not_character_order_have_a_caveat_naming_the_character_set(string charset, string type, string? reason)
    {
        using var c = new global::Oracle.ManagedDataAccess.Client.OracleConnection();
        Assert.Null(D.KeyOrderCaveat(c, type)); // not known yet: nothing said
        OracleCharsets.Set(c, charset, "AL16UTF16");
        var why = D.KeyOrderCaveat(c, type);
        if (reason == null) Assert.Null(why);
        else Assert.Contains(reason, why);
    }

    [Theory]
    [InlineData("CLOB", "read in part")]
    [InlineData("NCLOB", "read in part")]
    [InlineData("BLOB", "read in part")]
    [InlineData("LONG", "cannot be read")]
    [InlineData("BFILE", "points to a file")]
    [InlineData("XMLTYPE", "not compared")]
    [InlineData("JSON", "not compared")]
    [InlineData("APP.ADDRESS_T", "object or collection type")]
    public void Values_the_compare_cannot_read_whole_are_refused_with_the_reason(string type, string reason) => Assert.Contains(reason, D.ValueRefusal(type));

    [Theory]
    [InlineData("VARCHAR2(10)")]
    [InlineData("NUMBER")]
    [InlineData("RAW(2000)")]
    [InlineData("INTERVAL YEAR(2) TO MONTH")]
    public void Ordinary_values_are_compared(string type) => Assert.Null(D.ValueRefusal(type));

    [Theory]
    [InlineData("SELECT id FROM t", null)]
    [InlineData("SELECT id FROM t;", null)]
    [InlineData("  with a as (select 1 x from dual) select * from a order by x", null)]
    [InlineData("(SELECT 1 FROM dual) UNION ALL (SELECT 2 FROM dual)", null)]
    [InlineData("SELECT * FROM t WHERE c = 'FOR UPDATE'", null)]
    [InlineData("SELECT * FROM t FOR UPDATE", "FOR UPDATE")]
    [InlineData("SELECT * FROM t FOR UPDATE OF c NOWAIT", "FOR UPDATE")]
    [InlineData("WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f FROM dual", "WITH FUNCTION")]
    [InlineData("WITH a AS (SELECT 1 x FROM dual) DELETE FROM t", "must be a SELECT")]
    [InlineData("DELETE FROM t", "must be a SELECT")]
    [InlineData("BEGIN NULL; END;", "PL/SQL block")]
    [InlineData("SET SERVEROUTPUT ON", "SQL*Plus")]
    [InlineData("SELECT 1 FROM dual; SELECT 2 FROM dual", "exactly one statement")]
    [InlineData("  -- nothing\n", "empty")]
    public void A_custom_query_must_be_one_select(string sql, string? refusal)
    {
        var why = D.QueryRefusal(sql);
        if (refusal == null) Assert.Null(why);
        else Assert.Contains(refusal, why);
    }

    [Theory]
    [InlineData("SELECT id FROM t ORDER BY id;  -- trailing", "SELECT id FROM t ORDER BY id")]
    [InlineData("WITH a AS (SELECT 1 x FROM dual) SELECT x FROM a\n/", "WITH a AS (SELECT 1 x FROM dual) SELECT x FROM a")]
    public void A_custom_query_keeps_WITH_and_ORDER_BY_inside_the_inline_view(string sql, string body) => Assert.Equal(("", body), D.DerivedQuery(sql));

    [Fact]
    public void The_sync_script_is_one_PL_SQL_block_one_insert_per_row()
    {
        var (begin, commit) = D.SyncTransaction;
        Assert.EndsWith("\nBEGIN", begin);
        Assert.All(begin.Split('\n').SkipLast(1), l => Assert.StartsWith("--", l));
        Assert.Equal("END;\n/", commit);
        Assert.Equal(1, D.InsertBatch);
        Assert.Null(D.IdentityInsert("\"APP\".\"T\""));
        Assert.Null(D.InsertOverriding);
    }

    // ------------------------------------------------------------------------------------------ Core: exact numbers, '' = NULL

    [Theory]
    [InlineData("12345678901234567890123456789012345671", "12345678901234567890123456789012345672", -1)]
    [InlineData("1.50", "1.5", 0)]
    [InlineData("-0", "0", 0)]
    [InlineData("1e3", "1000", 0)]
    [InlineData("-2.5", "-2.49999999999999999999999999999999", -1)]
    [InlineData("0.000000000000000000000000000000001", "0", 1)]
    [InlineData("99999999999999999999999999999999999999", "1E38", -1)]
    [InlineData(" 7 ", "7.0", 0)]
    // The ulong path (≤ 19 significant digits) and the BigInteger path give one value at the boundary.
    [InlineData("9999999999999999999", "10000000000000000000", -1)]
    [InlineData("1000000000000000000000", "1e21", 0)]
    [InlineData("12345678901234567890", "1.2345678901234567890e19", 0)]
    [InlineData("0001.50", "1.5", 0)]
    [InlineData("1234567890123456789.5", "1234567890123456789.50", 0)]
    [InlineData("-18446744073709551616", "-18446744073709551615", -1)]
    public void Numbers_compare_exactly_past_28_digits(string a, string b, int sign)
    {
        Assert.True(ExactNumber.TryParse(a, out var x));
        Assert.True(ExactNumber.TryParse(b, out var y));
        Assert.Equal(sign, Math.Sign(x.CompareTo(y)));
        Assert.Equal(sign == 0, KeyComparers.ValuesEqual(ValueKind.Decimal, ValueKind.Decimal, a, b, new DataCompareOptions()));
    }

    [Fact]
    public void A_snapshot_older_than_the_tables_ddl_is_ora_01466_only()
    {
        Assert.True(D.SnapshotTooOld(OracleErrorFactory.Create(1466, "ORA-01466: unable to read data - table definition has changed")));
        Assert.False(D.SnapshotTooOld(OracleErrorFactory.Create(942, "ORA-00942: table or view does not exist")));
        Assert.False(D.SnapshotTooOld(new InvalidOperationException("ORA-01466")));
        Assert.False(((IDataCompareDialect)new Querithm.Providers.Postgres.PostgresDataCompare()).SnapshotTooOld(OracleErrorFactory.Create(1466, "x"))); // other engines: never
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2.3")]
    [InlineData("1e")]
    [InlineData("NaN")]
    [InlineData("1,5")]
    [InlineData("--1")]
    public void Text_that_is_not_a_number_is_not_one(string text) => Assert.False(ExactNumber.TryParse(text, out _));

    [Fact]
    public async Task Keys_that_differ_in_their_38th_digit_are_two_rows_not_a_duplicate()
    {
        var plan = new ComparePlan(["ID"], [ValueKind.Integer], [ValueKind.Integer], ["V"], [ValueKind.Text], [ValueKind.Text], false, new DataCompareOptions());
        var counts = new CompareCounts();
        var diffs = new List<DiffRow>();
        string?[][] rows = [["12345678901234567890123456789012345671", "a"], ["12345678901234567890123456789012345672", "b"]];
        await DataComparer.MergeAsync(Rows(rows), Rows(rows), plan, counts, d => { diffs.Add(d); return ValueTask.CompletedTask; }, CancellationToken.None);
        Assert.Equal(2, counts.Identical);
        Assert.Empty(diffs);
    }

    [Fact]
    public async Task An_empty_string_and_NULL_are_one_value_only_when_a_side_stores_them_so()
    {
        string?[][] source = [["1", ""], ["2", "x"]];
        string?[][] target = [["1", null], ["2", "x"]];
        async Task<long> Different(bool emptyIsNull)
        {
            var plan = new ComparePlan(["ID"], [ValueKind.Integer], [ValueKind.Integer], ["V"], [ValueKind.Text], [ValueKind.Text], false, new DataCompareOptions(), emptyIsNull);
            var counts = new CompareCounts();
            await DataComparer.MergeAsync(Rows(source), Rows(target), plan, counts, _ => ValueTask.CompletedTask, CancellationToken.None);
            return counts.Different;
        }
        Assert.Equal(0, await Different(emptyIsNull: true));
        Assert.Equal(1, await Different(emptyIsNull: false));
    }

    static async IAsyncEnumerator<string?[]> Rows(string?[][] rows)
    {
        foreach (var r in rows) { await Task.Yield(); yield return r; }
    }

    [Fact]
    public void Other_engines_keep_their_defaults()
    {
        IDataCompareDialect pg = new Querithm.Providers.Postgres.PostgresDataCompare();
        Assert.False(pg.EmptyTextIsNull);
        Assert.Null(pg.ValueRefusal("text"));
        Assert.False(pg.QueryTypesFromProvider);
    }

    [Fact]
    public void A_mixed_number_key_family_still_compares_exact_with_float()
    {
        var a = KeyComparers.Normalize(ValueKind.Decimal, "1.5", false, "k");
        var b = KeyComparers.Normalize(ValueKind.Float, "1.25", false, "k");
        Assert.True(KeyComparers.CompareKeys([a], [b]) > 0);
        Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.Integer, "x", false, "k"));
    }
}
