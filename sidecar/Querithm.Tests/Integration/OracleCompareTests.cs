using Apache.Arrow;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using static Querithm.Tests.Integration.OracleScriptIntegrationTests;

namespace Querithm.Tests.Integration;

/// <summary>
/// D4 S11 data compare against the Oracle Free fixture (QUERITHM_IT=1), through the sidecar: keys read in the order the
/// merge reproduces whatever the session's NLS_SORT (mixed case, accents, a CHAR key's padding), 38-digit NUMBER keys that
/// differ only in their last digit (a 28-digit decimal would see one key twice), TIMESTAMP(9) and DATE values, a CLOB left
/// out with the reason; the sync script is one PL/SQL block that runs and leaves the two sides identical, and a failure in
/// it leaves nothing changed. Custom queries: one SELECT read-only, other text refused.
/// </summary>
public sealed class OracleCompareTests
{
    const string Schema = "QUERITHM_APP";

    static async Task SetupAsync()
    {
        await using var c = await OpenAsync();
        foreach (var t in new[] { "q_s11d_src", "q_s11d_tgt", "q_s11d_ksrc", "q_s11d_ktgt" }) await DropAsync(c, "TABLE", t);
        await RunScriptAsync(c, """
            CREATE TABLE q_s11d_src (id NUMBER(38) PRIMARY KEY, name VARCHAR2(40), price NUMBER(12,2), at TIMESTAMP(9), d DATE, doc CLOB, flag CHAR(3));
            CREATE TABLE q_s11d_tgt (id NUMBER(38) PRIMARY KEY, name VARCHAR2(40), price NUMBER(12,2), at TIMESTAMP(9), d DATE, doc CLOB, flag CHAR(3));
            INSERT INTO q_s11d_src VALUES (12345678901234567890123456789012345671, 'same', 1.50, TIMESTAMP '2026-01-02 03:04:05.123456789', DATE '2026-01-02', 'a', 'ab');
            INSERT INTO q_s11d_src VALUES (12345678901234567890123456789012345672, 'changed', 2, TIMESTAMP '2026-01-02 03:04:05.123456789', DATE '2026-01-02', 'b', 'x');
            INSERT INTO q_s11d_src VALUES (3, 'source only', NULL, NULL, NULL, NULL, NULL);
            INSERT INTO q_s11d_src VALUES (5, 'O''Brien', 9.99, NULL, DATE '1999-12-31', NULL, NULL);
            INSERT INTO q_s11d_tgt VALUES (12345678901234567890123456789012345671, 'same', 1.5, TIMESTAMP '2026-01-02 03:04:05.123456789', DATE '2026-01-02', 'different doc', 'ab ');
            INSERT INTO q_s11d_tgt VALUES (12345678901234567890123456789012345672, 'was', 2, TIMESTAMP '2026-01-02 03:04:05.123456780', DATE '2026-01-03', 'b', 'x');
            INSERT INTO q_s11d_tgt VALUES (4, 'target only', NULL, NULL, NULL, NULL, NULL);
            INSERT INTO q_s11d_tgt VALUES (5, 'O''Brien', 9.99, NULL, DATE '1999-12-31', NULL, NULL);
            CREATE TABLE q_s11d_ksrc (k VARCHAR2(10) PRIMARY KEY, v NUMBER);
            CREATE TABLE q_s11d_ktgt (k VARCHAR2(10) PRIMARY KEY, v NUMBER);
            INSERT INTO q_s11d_ksrc SELECT column_value, 1 FROM TABLE(sys.odcivarchar2list('a', 'B', 'b', 'Z', 'é', 'e', '_x', 'A1'));
            INSERT INTO q_s11d_ktgt SELECT column_value, CASE column_value WHEN 'é' THEN 2 ELSE 1 END FROM TABLE(sys.odcivarchar2list('a', 'B', 'b', 'Z', 'é', 'e', '_x', 'A0'));
            COMMIT;
            """);
    }

    static DataCompareSide Table(OracleS11Host h, string table) => new() { SessionId = h.Sid, Database = OracleS11Host.Db, Schema = Schema, Table = table.ToUpperInvariant() };

    static async Task<DataCompareProgressEvent> WaitAsync(OracleS11Host h, string compareId)
    {
        for (var i = 0; i < 1200; i++)
        {
            var done = h.Notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == compareId && e.Done);
            if (done != null) return done;
            await Task.Delay(50);
        }
        throw new TimeoutException("data compare did not finish");
    }

    [IntegrationFact]
    public async Task Exact_keys_binary_text_order_and_a_sync_block_that_leaves_both_sides_identical()
    {
        await SetupAsync();
        await using var h = await OracleS11Host.OpenAsync();
        var caps = await h.Rpc.SessionCapabilities(new SessionRef { SessionId = h.Sid });
        Assert.True(caps.DataCompare.Available);
        var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_s11d_src"), Target = Table(h, "q_s11d_tgt") });
        Assert.Contains(start.Notes, n => n.Contains("Not compared: DOC (CLOB", StringComparison.Ordinal));
        Assert.Contains(start.Notes, n => n.Contains("Oracle stores '' as NULL", StringComparison.Ordinal));
        Assert.DoesNotContain(start.Columns, x => x.Source == "DOC");
        var done = await WaitAsync(h, start.CompareId);
        Assert.Null(done.Error);
        Assert.Equal(1, done.SourceOnly);
        Assert.Equal(1, done.TargetOnly);
        Assert.Equal(1, done.Different); // the 38-digit key ...72: name, timestamp nanoseconds' tolerance aside, the date
        Assert.Equal(2, done.Identical); // ...71 (1.50 = 1.5, CHAR padding, the CLOB not compared) and 5

        var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
        Assert.Contains("\nBEGIN\n", sync.Sql);
        Assert.EndsWith("END;\n/\n", sync.Sql);
        Assert.Contains("12345678901234567890123456789012345672", sync.Sql);
        Assert.Contains("TO_DATE('2026-01-02 00:00:00', 'SYYYY-MM-DD HH24:MI:SS')", sync.Sql);
        var ran = await h.RunAsync(sync.Sql);
        Assert.Equal(ExecState.Done, ran.State);

        var again = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_s11d_src"), Target = Table(h, "q_s11d_tgt") });
        var after = await WaitAsync(h, again.CompareId);
        Assert.Null(after.Error);
        Assert.Equal(0, after.Different + after.SourceOnly + after.TargetOnly);
        Assert.Equal(4, after.Identical);

        // Text keys in binary order: 'A1' / 'A0' and 'é' (differs in v) line up whatever this computer's language.
        var keys = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_s11d_ksrc"), Target = Table(h, "q_s11d_ktgt") });
        var k = await WaitAsync(h, keys.CompareId);
        Assert.Null(k.Error);
        Assert.Equal(1, k.SourceOnly);
        Assert.Equal(1, k.TargetOnly);
        Assert.Equal(1, k.Different);
        Assert.Equal(6, k.Identical);
    }

    /// <summary>
    /// A DATE / TIMESTAMP before year 1 keeps its era: 100 BC and AD 100 differ, and the sync writes the BC value back as BC
    /// (regression: 'YYYY' printed both as 0100, so they compared identical and the sync wrote AD).
    /// </summary>
    [IntegrationFact]
    public async Task A_BC_date_differs_from_the_same_AD_date_and_syncs_back_as_BC()
    {
        await using (var c = await OpenAsync())
        {
            foreach (var t in new[] { "q_fix_bc_src", "q_fix_bc_tgt" }) await DropAsync(c, "TABLE", t);
            await RunScriptAsync(c, """
                CREATE TABLE q_fix_bc_src (id NUMBER PRIMARY KEY, d DATE, t TIMESTAMP(3));
                CREATE TABLE q_fix_bc_tgt (id NUMBER PRIMARY KEY, d DATE, t TIMESTAMP(3));
                INSERT INTO q_fix_bc_src VALUES (1, TO_DATE('-0100-03-04 05:06:07', 'SYYYY-MM-DD HH24:MI:SS'), TO_TIMESTAMP('-0100-03-04 05:06:07.250', 'SYYYY-MM-DD HH24:MI:SS.FF3'));
                INSERT INTO q_fix_bc_tgt VALUES (1, TO_DATE('0100-03-04 05:06:07', 'SYYYY-MM-DD HH24:MI:SS'), TO_TIMESTAMP('0100-03-04 05:06:07.250', 'SYYYY-MM-DD HH24:MI:SS.FF3'));
                INSERT INTO q_fix_bc_src VALUES (2, TO_DATE('-4712-01-01', 'SYYYY-MM-DD'), NULL);
                INSERT INTO q_fix_bc_tgt VALUES (2, TO_DATE('-4712-01-01', 'SYYYY-MM-DD'), NULL);
                COMMIT;
                """);
        }
        await using var h = await OracleS11Host.OpenAsync();
        var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fix_bc_src"), Target = Table(h, "q_fix_bc_tgt") });
        var done = await WaitAsync(h, start.CompareId);
        Assert.Null(done.Error);
        Assert.Equal((1, 1), (done.Different, done.Identical));

        var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
        Assert.Contains("TO_DATE('-0100-03-04 05:06:07', 'SYYYY-MM-DD HH24:MI:SS')", sync.Sql);
        Assert.Equal(ExecState.Done, (await h.RunAsync(sync.Sql)).State);

        var again = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fix_bc_src"), Target = Table(h, "q_fix_bc_tgt") })).CompareId);
        Assert.Equal((0, 2), (again.Different, again.Identical));
        await using (var c = await OpenAsync())
        {
            Assert.Equal("-0100-03-04 05:06:07.250", await ScalarAsync(c, "SELECT LTRIM(TO_CHAR(t, 'SYYYY-MM-DD HH24:MI:SS.FF3')) FROM q_fix_bc_tgt WHERE id = 1"));
            Assert.Equal("-0100-03-04", await ScalarAsync(c, "SELECT LTRIM(TO_CHAR(d, 'SYYYY-MM-DD')) FROM q_fix_bc_tgt WHERE id = 1"));
            foreach (var t in new[] { "q_fix_bc_src", "q_fix_bc_tgt" }) await DropAsync(c, "TABLE", t);
        }
    }

    /// <summary>
    /// BC DATE and TIMESTAMP keys line up by value (before: "is not a date/time" and the compare stopped midway), and the
    /// sync block writes BC keys back as BC; NVARCHAR2 keys with characters above U+FFFF and in U+E000–U+FFFF arrive in
    /// code-point order (before: UTF-16 BINARY order, which the merge refused as out of order).
    /// </summary>
    [IntegrationFact]
    public async Task BC_date_and_timestamp_keys_and_NVARCHAR2_keys_above_U_FFFF_line_up_and_sync()
    {
        string[] tables = ["q_fu_bck_src", "q_fu_bck_tgt", "q_fu_nk_src", "q_fu_nk_tgt"];
        await using (var c = await OpenAsync())
        {
            foreach (var t in tables) await DropAsync(c, "TABLE", t);
            await RunScriptAsync(c, """
                CREATE TABLE q_fu_bck_src (d DATE, t TIMESTAMP(9), v NUMBER, PRIMARY KEY (d, t));
                CREATE TABLE q_fu_bck_tgt (d DATE, t TIMESTAMP(9), v NUMBER, PRIMARY KEY (d, t));
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('-4712-01-01', 'SYYYY-MM-DD'), TO_TIMESTAMP('-4712-01-01 00:00:00.000000001', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 1);
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('-0100-03-04 05:06:07', 'SYYYY-MM-DD HH24:MI:SS'), TO_TIMESTAMP('-0100-03-04 05:06:07.25', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 2);
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('-0001-12-31', 'SYYYY-MM-DD'), TO_TIMESTAMP('-0001-12-31 23:59:59', 'SYYYY-MM-DD HH24:MI:SS'), 3);
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('-0004-02-29', 'SYYYY-MM-DD'), TO_TIMESTAMP('-0004-02-29 01:02:03.5', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 6);
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('-0100-02-29', 'SYYYY-MM-DD'), TO_TIMESTAMP('-0100-03-01', 'SYYYY-MM-DD'), 7);
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('0001-01-01', 'SYYYY-MM-DD'), TO_TIMESTAMP('0001-01-01', 'SYYYY-MM-DD'), 4);
                INSERT INTO q_fu_bck_src VALUES (TO_DATE('2026-01-02', 'SYYYY-MM-DD'), TO_TIMESTAMP('2026-01-02', 'SYYYY-MM-DD'), 5);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('-4712-01-01', 'SYYYY-MM-DD'), TO_TIMESTAMP('-4712-01-01 00:00:00.000000001', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 1);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('-0100-03-04 05:06:07', 'SYYYY-MM-DD HH24:MI:SS'), TO_TIMESTAMP('-0100-03-04 05:06:07.25', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 20);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('0100-03-04 05:06:07', 'SYYYY-MM-DD HH24:MI:SS'), TO_TIMESTAMP('0100-03-04 05:06:07.25', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 2);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('0001-01-01', 'SYYYY-MM-DD'), TO_TIMESTAMP('0001-01-01', 'SYYYY-MM-DD'), 4);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('-0004-02-29', 'SYYYY-MM-DD'), TO_TIMESTAMP('-0004-02-29 01:02:03.5', 'SYYYY-MM-DD HH24:MI:SS.FF9'), 6);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('-0100-03-01', 'SYYYY-MM-DD'), TO_TIMESTAMP('-0100-03-01', 'SYYYY-MM-DD'), 7);
                INSERT INTO q_fu_bck_tgt VALUES (TO_DATE('2026-01-02', 'SYYYY-MM-DD'), TO_TIMESTAMP('2026-01-02', 'SYYYY-MM-DD'), 5);
                CREATE TABLE q_fu_nk_src (k NVARCHAR2(10) PRIMARY KEY, v NUMBER);
                CREATE TABLE q_fu_nk_tgt (k NVARCHAR2(10) PRIMARY KEY, v NUMBER);
                INSERT INTO q_fu_nk_src VALUES (UNISTR('a'), 1);
                INSERT INTO q_fu_nk_src VALUES (UNISTR('\FF21'), 1);
                INSERT INTO q_fu_nk_src VALUES (UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_nk_src VALUES (UNISTR('\E000x'), 1);
                INSERT INTO q_fu_nk_src VALUES (UNISTR('\D83D\DE01'), 1);
                INSERT INTO q_fu_nk_tgt VALUES (UNISTR('a'), 1);
                INSERT INTO q_fu_nk_tgt VALUES (UNISTR('\FF21'), 2);
                INSERT INTO q_fu_nk_tgt VALUES (UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_nk_tgt VALUES (UNISTR('\E000y'), 1);
                COMMIT;
                """);
        }
        try
        {
            await using var h = await OracleS11Host.OpenAsync();
            var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_bck_src"), Target = Table(h, "q_fu_bck_tgt") });
            var done = await WaitAsync(h, start.CompareId);
            Assert.Null(done.Error);
            // -0001-12-31 and the Julian leap day -0100-02-29 only in the source, 0100-03-04 (AD) and -0100-03-01 only in the
            // target (the leap day is a key of its own), -0100-03-04 differs in v; -0004-02-29 (a BC leap day) is identical.
            Assert.Equal((2, 2, 1, 4), (done.SourceOnly, done.TargetOnly, done.Different, done.Identical));
            var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
            Assert.Contains("TO_DATE('-0001-12-31 00:00:00', 'SYYYY-MM-DD HH24:MI:SS')", sync.Sql);
            Assert.Equal(ExecState.Done, (await h.RunAsync(sync.Sql)).State);
            var again = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_bck_src"), Target = Table(h, "q_fu_bck_tgt") })).CompareId);
            Assert.Null(again.Error);
            Assert.Equal((0, 7), (again.Different + again.SourceOnly + again.TargetOnly, again.Identical));

            var n = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_nk_src"), Target = Table(h, "q_fu_nk_tgt") });
            var nd = await WaitAsync(h, n.CompareId);
            Assert.Null(nd.Error);
            // U+E000 x and the second emoji only in the source, U+E000 y only in the target, U+FF21 differs.
            Assert.Equal((2, 1, 1, 2), (nd.SourceOnly, nd.TargetOnly, nd.Different, nd.Identical));
            var nsync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = n.CompareId, Insert = true, Update = true, Delete = true });
            Assert.Equal(ExecState.Done, (await h.RunAsync(nsync.Sql)).State);
            var nagain = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_nk_src"), Target = Table(h, "q_fu_nk_tgt") })).CompareId);
            Assert.Null(nagain.Error);
            Assert.Equal((0, 5), (nagain.Different + nagain.SourceOnly + nagain.TargetOnly, nagain.Identical));
        }
        finally
        {
            await using var c = await OpenAsync();
            foreach (var t in tables) await DropAsync(c, "TABLE", t);
        }
    }

    /// <summary>
    /// NVARCHAR2(2000) keys whose AL32UTF8 form is longer than the 4,000 bytes TO_CHAR returns (ORA-01401 before) and that
    /// hold characters above U+FFFF and in U+E000–U+FFFF — also past the first 1,000 characters — line up in code-point
    /// order, from tables and from custom queries alike, and the sync leaves both sides identical. Before, such keys kept
    /// UTF-16 order and the merge stopped them as out of order.
    /// </summary>
    [IntegrationFact]
    public async Task Long_NVARCHAR2_keys_with_characters_above_U_FFFF_line_up_from_tables_and_queries()
    {
        string[] tables = ["q_fu_lk_src", "q_fu_lk_tgt", "q_fu_lv_src", "q_fu_lv_tgt", "q_fu_lc_src", "q_fu_lc_tgt", "q_fu_pc_src", "q_fu_pc_tgt", "q_fu_bc_src", "q_fu_bc_tgt"];
        await using (var c = await OpenAsync())
        {
            foreach (var t in tables) await DropAsync(c, "TABLE", t);
            await RunScriptAsync(c, """
                CREATE TABLE q_fu_lk_src (k NVARCHAR2(2000) PRIMARY KEY, v NUMBER);
                CREATE TABLE q_fu_lk_tgt (k NVARCHAR2(2000) PRIMARY KEY, v NUMBER);
                INSERT INTO q_fu_lk_src VALUES (RPAD(N'a', 1200, N'a') || UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_lk_src VALUES (RPAD(N'a', 1200, N'a') || UNISTR('\FF21'), 1);
                INSERT INTO q_fu_lk_src VALUES (RPAD(N'a', 1200, N'a') || UNISTR('\E000'), 1);
                INSERT INTO q_fu_lk_src VALUES (RPAD(UNISTR('\20AC'), 1500, UNISTR('\20AC')), 1);
                INSERT INTO q_fu_lk_src VALUES (RPAD(UNISTR('\20AC'), 1500, UNISTR('\20AC')) || UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_lk_src VALUES (UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_lk_src VALUES (UNISTR('\FF21'), 1);
                INSERT INTO q_fu_lk_tgt VALUES (RPAD(N'a', 1200, N'a') || UNISTR('\D83D\DE00'), 2);
                INSERT INTO q_fu_lk_tgt VALUES (RPAD(N'a', 1200, N'a') || UNISTR('\FF21'), 1);
                INSERT INTO q_fu_lk_tgt VALUES (RPAD(UNISTR('\20AC'), 1500, UNISTR('\20AC')), 1);
                INSERT INTO q_fu_lk_tgt VALUES (RPAD(UNISTR('\20AC'), 1500, UNISTR('\20AC')) || UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_lk_tgt VALUES (UNISTR('\D83D\DE00'), 1);
                INSERT INTO q_fu_lk_tgt VALUES (UNISTR('\FF21'), 1);
                INSERT INTO q_fu_lk_tgt VALUES (UNISTR('\E001'), 1);
                INSERT INTO q_fu_lk_src SELECT RPAD(UNISTR('\20AC'), 700, UNISTR('\20AC')) || column_value, 1 FROM TABLE(sys.odcivarchar2list('c', 'a', 'b'));
                INSERT INTO q_fu_lk_tgt SELECT RPAD(UNISTR('\20AC'), 700, UNISTR('\20AC')) || column_value, 1 FROM TABLE(sys.odcivarchar2list('c', 'a', 'b'));
                CREATE TABLE q_fu_lv_src (k VARCHAR2(4000) PRIMARY KEY, v NUMBER);
                CREATE TABLE q_fu_lv_tgt (k VARCHAR2(4000) PRIMARY KEY, v NUMBER);
                INSERT INTO q_fu_lv_src SELECT RPAD('a', 2500, 'a') || column_value, 1 FROM TABLE(sys.odcivarchar2list('c', 'a', 'b'));
                INSERT INTO q_fu_lv_tgt SELECT RPAD('a', 2500, 'a') || column_value, 1 FROM TABLE(sys.odcivarchar2list('c', 'a', 'b', 'd'));
                INSERT INTO q_fu_lv_src SELECT 'a' || RPAD(UNISTR('\0301'), 1100, UNISTR('\0301')) || column_value, 1 FROM TABLE(sys.odcivarchar2list('Y', 'X'));
                INSERT INTO q_fu_lv_tgt SELECT 'a' || RPAD(UNISTR('\0301'), 1100, UNISTR('\0301')) || column_value, 1 FROM TABLE(sys.odcivarchar2list('Y', 'X'));
                CREATE TABLE q_fu_lc_src (k VARCHAR2(1000 CHAR) PRIMARY KEY, v NUMBER);
                CREATE TABLE q_fu_lc_tgt (k VARCHAR2(1000 CHAR) PRIMARY KEY, v NUMBER);
                INSERT INTO q_fu_lc_src SELECT RPAD(UNISTR('\20AC'), 700, UNISTR('\20AC')) || column_value, 1 FROM TABLE(sys.odcivarchar2list('c', 'a', 'b'));
                INSERT INTO q_fu_lc_tgt SELECT RPAD(UNISTR('\20AC'), 700, UNISTR('\20AC')) || column_value, 1 FROM TABLE(sys.odcivarchar2list('c', 'a', 'b'));
                CREATE TABLE q_fu_pc_src (k NCHAR(10) PRIMARY KEY, v NUMBER);
                CREATE TABLE q_fu_pc_tgt (k NCHAR(10) PRIMARY KEY, v NUMBER);
                INSERT INTO q_fu_pc_src VALUES (N'ab', 1);
                INSERT INTO q_fu_pc_src VALUES (N'ab' || UNISTR('\0009'), 1);
                INSERT INTO q_fu_pc_src VALUES (N'a', 1);
                INSERT INTO q_fu_pc_tgt VALUES (N'ab', 1);
                INSERT INTO q_fu_pc_tgt VALUES (N'ab' || UNISTR('\0009'), 1);
                INSERT INTO q_fu_pc_tgt VALUES (N'a', 2);
                CREATE TABLE q_fu_bc_src (k CHAR(3) PRIMARY KEY, v NUMBER);
                CREATE TABLE q_fu_bc_tgt (k CHAR(3) PRIMARY KEY, v NUMBER);
                INSERT INTO q_fu_bc_src VALUES ('   ', 1);
                INSERT INTO q_fu_bc_src VALUES (CHR(9) || 'x', 1);
                INSERT INTO q_fu_bc_tgt VALUES ('   ', 1);
                INSERT INTO q_fu_bc_tgt VALUES (CHR(9) || 'x', 2);
                COMMIT;
                """);
        }
        try
        {
            await using var h = await OracleS11Host.OpenAsync();
            var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_lk_src"), Target = Table(h, "q_fu_lk_tgt") });
            var done = await WaitAsync(h, start.CompareId);
            Assert.Null(done.Error);
            // 1,200 a + U+E000 only in the source, U+E001 only in the target, 1,200 a + 😀 differs in v; the three keys of
            // 700 € (2,100 bytes) that differ only after NLSSORT's 2,000-byte key are told apart (they tied before).
            Assert.Equal((1, 1, 1, 8), (done.SourceOnly, done.TargetOnly, done.Different, done.Identical));

            // The same keys through custom queries (their column types come from the driver).
            var queries = await h.Rpc.DataCompareStart(new DataCompareParams
            {
                Source = new DataCompareSide { SessionId = h.Sid, Database = OracleS11Host.Db, Query = "SELECT k, v FROM q_fu_lk_src" },
                Target = new DataCompareSide { SessionId = h.Sid, Database = OracleS11Host.Db, Query = "SELECT k, v FROM q_fu_lk_tgt" },
                Key = ["K"],
            });
            var q = await WaitAsync(h, queries.CompareId);
            Assert.Null(q.Error);
            Assert.Equal((1, 1, 1, 8), (q.SourceOnly, q.TargetOnly, q.Different, q.Identical));

            // VARCHAR2(4000) keys sharing their first 2,500 bytes.
            var lv = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_lv_src"), Target = Table(h, "q_fu_lv_tgt") })).CompareId);
            Assert.Null(lv.Error);
            // ... and keys of a letter and 1,100 combining marks (2,202 bytes with the last character, one "complete character" to SUBSTRC) that
            // differ only in their last character.
            Assert.Equal((0, 1, 0, 5), (lv.SourceOnly, lv.TargetOnly, lv.Different, lv.Identical));

            // VARCHAR2(1000 CHAR) keys of 700 € (2,100 bytes) through custom queries, whose column type says no CHAR.
            var lc = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams
            {
                Source = new DataCompareSide { SessionId = h.Sid, Database = OracleS11Host.Db, Query = "SELECT k, v FROM q_fu_lc_src" },
                Target = new DataCompareSide { SessionId = h.Sid, Database = OracleS11Host.Db, Query = "SELECT k, v FROM q_fu_lc_tgt" },
                Key = ["K"],
            })).CompareId);
            Assert.Null(lc.Error);
            Assert.Equal((0, 0, 0, 3), (lc.SourceOnly, lc.TargetOnly, lc.Different, lc.Identical));

            // NCHAR keys compare without their padding on both sides: 'ab' before 'ab' + TAB, as the merge orders them
            // (TO_CHAR kept the blanks, so the server put 'ab' + TAB first and the merge stopped).
            var pc = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_pc_src"), Target = Table(h, "q_fu_pc_tgt") })).CompareId);
            Assert.Null(pc.Error);
            Assert.Equal((0, 0, 1, 2), (pc.SourceOnly, pc.TargetOnly, pc.Different, pc.Identical));
            // An all-blank CHAR key is empty text to the merge, so the server sorts it first too (NLSSORT alone kept its
            // blanks and put it after CHR(9) || 'x').
            var bc = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_bc_src"), Target = Table(h, "q_fu_bc_tgt") })).CompareId);
            Assert.Null(bc.Error);
            Assert.Equal((0, 0, 1, 1), (bc.SourceOnly, bc.TargetOnly, bc.Different, bc.Identical));

            // A fresh table compare to sync from: the compares above replaced the first one (a tab keeps only the latest few).
            var fresh = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_lk_src"), Target = Table(h, "q_fu_lk_tgt") });
            Assert.Null((await WaitAsync(h, fresh.CompareId)).Error);
            var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = fresh.CompareId, Insert = true, Update = true, Delete = true });
            Assert.Equal(ExecState.Done, (await h.RunAsync(sync.Sql)).State);
            var again = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_lk_src"), Target = Table(h, "q_fu_lk_tgt") })).CompareId);
            Assert.Null(again.Error);
            Assert.Equal((0, 10), (again.Different + again.SourceOnly + again.TargetOnly, again.Identical));
        }
        finally
        {
            await using var c = await OpenAsync();
            foreach (var t in tables) await DropAsync(c, "TABLE", t);
        }
    }

    /// <summary>A view that declares a function of its own is made by the step a script holds, and the step behind it by its own.</summary>
    [IntegrationFact]
    public async Task A_view_with_a_function_of_its_own_is_one_step_of_a_script()
    {
        string[] views = ["q_fu_wf2", "q_fu_wf"];
        try
        {
            await using var h = await OracleS11Host.OpenAsync();
            var step = new Querithm.Providers.Oracle.OracleSchemaCompare().CreateModule(new ModelModule
            {
                Schema = "", Name = "Q_FU_WF", Kind = ModuleKind.View,
                Definition = "CREATE OR REPLACE VIEW q_fu_wf AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 7; END; SELECT f AS a FROM dual",
            }, 19);
            var done = await h.RunAsync(step + "\nCREATE OR REPLACE VIEW q_fu_wf2 AS SELECT a FROM q_fu_wf;");
            Assert.True(done.State == ExecState.Done, done.Error?.Message);
            await using var c = await OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT a FROM q_fu_wf2";
            Assert.Equal(7, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }
        finally
        {
            await using var c = await OpenAsync();
            foreach (var v in views) await DropAsync(c, "VIEW", v);
        }
    }

    /// <summary>
    /// A TIMESTAMP WITH TIME ZONE key before year 1 and DATE keys on Julian-only leap days (1500-02-29) line up by value
    /// and sync (before: "not a date/time" midway); a key written with a time zone region is refused with that reason
    /// before any sync script exists.
    /// </summary>
    [IntegrationFact]
    public async Task Offset_keys_before_year_1_and_Julian_leap_days_line_up_and_a_region_key_is_refused_with_the_reason()
    {
        string[] tables = ["q_fu_tz_src", "q_fu_tz_tgt", "q_fu_rg_src", "q_fu_rg_tgt", "q_fu_sw_src", "q_fu_sw_tgt"];
        await using (var c = await OpenAsync())
        {
            foreach (var t in tables) await DropAsync(c, "TABLE", t);
            await RunScriptAsync(c, """
                CREATE TABLE q_fu_tz_src (t TIMESTAMP(6) WITH TIME ZONE, d DATE, v NUMBER);
                CREATE TABLE q_fu_tz_tgt (t TIMESTAMP(6) WITH TIME ZONE, d DATE, v NUMBER);
                INSERT INTO q_fu_tz_src VALUES (TO_TIMESTAMP_TZ('-0100-03-04 05:06:07.25 +05:00', 'SYYYY-MM-DD HH24:MI:SS.FF TZH:TZM'), TO_DATE('1500-02-29', 'SYYYY-MM-DD'), 1);
                INSERT INTO q_fu_tz_src VALUES (TO_TIMESTAMP_TZ('-0004-02-29 00:00:00 -08:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), TO_DATE('1500-03-01', 'SYYYY-MM-DD'), 1);
                INSERT INTO q_fu_tz_src VALUES (TO_TIMESTAMP_TZ('2026-01-02 03:04:05 +00:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), TO_DATE('1582-10-04', 'SYYYY-MM-DD'), 1);
                INSERT INTO q_fu_tz_tgt VALUES (TO_TIMESTAMP_TZ('-0100-03-04 05:06:07.25 +05:00', 'SYYYY-MM-DD HH24:MI:SS.FF TZH:TZM'), TO_DATE('1500-02-29', 'SYYYY-MM-DD'), 2);
                INSERT INTO q_fu_tz_tgt VALUES (TO_TIMESTAMP_TZ('2026-01-02 03:04:05 +00:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), TO_DATE('1582-10-04', 'SYYYY-MM-DD'), 1);
                INSERT INTO q_fu_tz_tgt VALUES (TO_TIMESTAMP_TZ('2026-01-02 03:04:05 +00:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), TO_DATE('1582-10-15', 'SYYYY-MM-DD'), 1);
                CREATE TABLE q_fu_sw_src (t TIMESTAMP WITH TIME ZONE, v NUMBER);
                INSERT INTO q_fu_sw_src VALUES (TO_TIMESTAMP_TZ('1582-10-04 20:00:00 +00:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), 1);
                INSERT INTO q_fu_sw_src VALUES (TO_TIMESTAMP_TZ('1582-10-15 02:00:00 +05:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), 2);
                INSERT INTO q_fu_sw_src VALUES (TO_TIMESTAMP_TZ('1582-10-04 22:00:00 +00:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), 3);
                INSERT INTO q_fu_sw_src VALUES (TO_TIMESTAMP_TZ('1582-10-04 23:00:00 -05:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), 4);
                INSERT INTO q_fu_sw_src VALUES (TO_TIMESTAMP_TZ('1582-10-15 05:00:00 +00:00', 'SYYYY-MM-DD HH24:MI:SS TZH:TZM'), 5);
                CREATE TABLE q_fu_sw_tgt AS SELECT * FROM q_fu_sw_src;
                CREATE TABLE q_fu_rg_src (t TIMESTAMP WITH TIME ZONE, v NUMBER);
                CREATE TABLE q_fu_rg_tgt (t TIMESTAMP WITH TIME ZONE, v NUMBER);
                INSERT INTO q_fu_rg_src VALUES (TO_TIMESTAMP_TZ('2026-01-02 03:04:05 Europe/Paris', 'SYYYY-MM-DD HH24:MI:SS TZR'), 1);
                INSERT INTO q_fu_rg_tgt VALUES (TO_TIMESTAMP_TZ('2026-01-02 03:04:05 Europe/Paris', 'SYYYY-MM-DD HH24:MI:SS TZR'), 1);
                COMMIT;
                """);
        }
        try
        {
            await using var h = await OracleS11Host.OpenAsync();
            // Oracle refuses a TIMESTAMP WITH TIME ZONE primary key (ORA-02329): the key is chosen, as a user would.
            var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_tz_src"), Target = Table(h, "q_fu_tz_tgt"), Key = ["T", "D"] });
            var done = await WaitAsync(h, start.CompareId);
            Assert.Null(done.Error);
            // -0004-02-29 −08:00 only in the source, 1582-10-15 only in the target, the BC +05:00 / 1500-02-29 key differs in v.
            Assert.Equal((1, 1, 1, 1), (done.SourceOnly, done.TargetOnly, done.Different, done.Identical));
            var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
            Assert.Equal(ExecState.Done, (await h.RunAsync(sync.Sql)).State);
            var again = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_tz_src"), Target = Table(h, "q_fu_tz_tgt"), Key = ["T", "D"] })).CompareId);
            Assert.Null(again.Error);
            Assert.Equal((0, 3), (again.Different + again.SourceOnly + again.TargetOnly, again.Identical));

            // Hours around the switch of 1582: the server orders them by UTC, with 1582-10-15 the day after 1582-10-04.
            var around = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_sw_src"), Target = Table(h, "q_fu_sw_tgt"), Key = ["T"] })).CompareId);
            Assert.Null(around.Error);
            Assert.Equal((0, 5), (around.Different + around.SourceOnly + around.TargetOnly, around.Identical));

            var region = await WaitAsync(h, (await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_fu_rg_src"), Target = Table(h, "q_fu_rg_tgt"), Key = ["T"] })).CompareId);
            Assert.Contains("its time zone is a region (EUROPE/PARIS)", region.Error, StringComparison.OrdinalIgnoreCase);
            var noSync = await Assert.ThrowsAsync<QuerithmException>(() =>
                h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = region.CompareId, Insert = true, Update = true, Delete = true }));
            Assert.Contains("nothing to sync", noSync.Message);
        }
        finally
        {
            await using var c = await OpenAsync();
            foreach (var t in tables) await DropAsync(c, "TABLE", t);
        }
    }

    [IntegrationFact]
    public async Task A_sync_block_that_fails_changes_nothing()
    {
        await SetupAsync();
        await using var h = await OracleS11Host.OpenAsync();
        var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_s11d_src"), Target = Table(h, "q_s11d_tgt") });
        // The compare's own error, not SyncSql's "nothing to sync" (CI run 44501859448 showed only that).
        Assert.Null((await WaitAsync(h, start.CompareId)).Error);
        var sync = await h.Rpc.DataCompareSyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = true });
        // A row the target gained since the compare makes the INSERT of id 3 fail (ORA-00001) after the DELETE and UPDATE ran.
        await using (var c = await OpenAsync()) await RunScriptAsync(c, "INSERT INTO q_s11d_tgt (id, name) VALUES (3, 'raced'); COMMIT;");
        var ran = await h.RunAsync(sync.Sql);
        Assert.Equal(ExecState.Failed, ran.State);
        await using var check = await OpenAsync();
        Assert.Equal(1m, Convert.ToDecimal(await ScalarAsync(check, "SELECT COUNT(*) FROM q_s11d_tgt WHERE id = 4"))); // the DELETE was undone
        Assert.Equal("was", await ScalarAsync(check, "SELECT name FROM q_s11d_tgt WHERE id = 12345678901234567890123456789012345672")); // and the UPDATE
        var state = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = h.Sid, Sql = "SELECT DBMS_TRANSACTION.LOCAL_TRANSACTION_ID FROM dual" });
        var done = await h.Notifier.WaitDone(state.ExecutionId!, 60_000);
        Assert.Equal(ExecState.Done, done.State);
    }

    [IntegrationFact]
    public async Task A_custom_query_side_is_one_read_only_SELECT_and_other_text_is_refused()
    {
        await SetupAsync();
        await using var h = await OracleS11Host.OpenAsync();
        var query = new DataCompareSide { SessionId = h.Sid, Database = OracleS11Host.Db, Query = "WITH s AS (SELECT id, name, price FROM q_s11d_src) SELECT * FROM s ORDER BY id;" };
        var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = query, Target = Table(h, "q_s11d_tgt"), Key = ["ID"] });
        var done = await WaitAsync(h, start.CompareId);
        Assert.Null(done.Error);
        Assert.Equal(4, done.SourceRows);
        foreach (var bad in new[] { "DELETE FROM q_s11d_src", "SELECT * FROM q_s11d_src FOR UPDATE", "BEGIN NULL; END;", "SELECT 1 FROM dual; SELECT 2 FROM dual" })
        {
            var ex = await Assert.ThrowsAsync<Core.QuerithmException>(() => h.Rpc.DataCompareStart(new DataCompareParams
            {
                Source = query with { Query = bad }, Target = Table(h, "q_s11d_tgt"), Key = ["ID"],
            }));
            Assert.Equal("compareQuery", ex.Code);
        }
        // A CLOB cannot be a key.
        var clob = await Assert.ThrowsAsync<Core.QuerithmException>(() => h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_s11d_src"), Target = Table(h, "q_s11d_tgt"), Key = ["DOC"] }));
        Assert.Equal("compareKey", clob.Code);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: against SQL Server (which pads) the merge trims every text key, so Oracle now orders its VARCHAR2
    /// keys trimmed too (RTRIM(col, ' ')). Before, 'ab' || CHR(9) came before 'ab ' from Oracle while the merge puts 'ab'
    /// first, and the compare stopped as out of order. Needs the SQL Server fixture too.
    /// </summary>
    [IntegrationFact]
    public async Task VARCHAR2_keys_with_trailing_blanks_line_up_against_SQL_Server()
    {
        await using (var c = await OpenAsync())
        {
            await DropAsync(c, "TABLE", "q_s11d_pad");
            await RunScriptAsync(c, """
                CREATE TABLE q_s11d_pad (k VARCHAR2(10) PRIMARY KEY, v NUMBER);
                INSERT INTO q_s11d_pad VALUES (' ', 1);
                INSERT INTO q_s11d_pad VALUES ('ab ', 2);
                INSERT INTO q_s11d_pad VALUES ('ab!', 3);
                INSERT INTO q_s11d_pad VALUES ('b', 4);
                COMMIT;
                """);
        }
        await using var h = await OracleS11Host.OpenAsync();
        var mp = await h.Rpc.ProfileSave(new Profile
        {
            Id = "", Name = "Fixture MSSQL", Engine = Engine.Mssql, Host = TestHost.MssqlHost, Port = TestHost.MssqlPort, Auth = AuthKind.Sql, Username = "sa",
            Environment = EnvironmentKind.Dev, TlsMode = TlsMode.Mandatory, TrustCert = true, DatabaseDefault = "master",
        });
        var master = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = mp.Id, Secret = TestHost.MssqlPassword, Database = "master" })).SessionId;
        async Task Mssql(string sid, string sql)
        {
            var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql });
            Assert.Equal(ExecState.Done, (await h.Notifier.WaitDone(r.ExecutionId!, 60_000)).State);
        }
        await Mssql(master, "IF DB_ID('querithm_edit') IS NULL CREATE DATABASE querithm_edit");
        var ms = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = mp.Id, Secret = TestHost.MssqlPassword, Database = "querithm_edit" })).SessionId;
        await Mssql(ms, """
            DROP TABLE IF EXISTS dbo.q_s11d_pad;
            CREATE TABLE dbo.q_s11d_pad (k nvarchar(10) NOT NULL PRIMARY KEY, v int NOT NULL);
            INSERT dbo.q_s11d_pad VALUES (N' ', 1), (N'ab ', 2), (N'ab!', 3), (N'b', 4);
            """);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = mp.Id, Database = "querithm_edit", SessionId = ms, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(mp.Id, "querithm_edit");

        foreach (var (source, target) in new[]
        {
            (Table(h, "q_s11d_pad"), new DataCompareSide { SessionId = ms, Database = "querithm_edit", Schema = "dbo", Table = "q_s11d_pad" }),
            (new DataCompareSide { SessionId = ms, Database = "querithm_edit", Schema = "dbo", Table = "q_s11d_pad" }, Table(h, "q_s11d_pad")),
        })
        {
            var start = await h.Rpc.DataCompareStart(new DataCompareParams { Source = source, Target = target });
            var done = await WaitAsync(h, start.CompareId);
            Assert.True(done.Error == null, done.Error);
            Assert.Equal((4L, 0L, 0L, 0L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
        }

        // Still refused, with the reason: SQL Server pads the shorter text with spaces when it sorts, so 'ab' + TAB comes
        // before 'ab ' there, and no ORDER BY of ours gives the merge's order. It never pairs rows wrongly.
        await using (var c = await OpenAsync()) await RunScriptAsync(c, "INSERT INTO q_s11d_pad VALUES ('ab' || CHR(9), 5);\nCOMMIT;");
        await Mssql(ms, "INSERT dbo.q_s11d_pad VALUES (N'ab' + NCHAR(9), 5)");
        var tab = await h.Rpc.DataCompareStart(new DataCompareParams { Source = Table(h, "q_s11d_pad"), Target = new DataCompareSide { SessionId = ms, Database = "querithm_edit", Schema = "dbo", Table = "q_s11d_pad" } });
        Assert.Contains("characters below space", (await WaitAsync(h, tab.CompareId)).Error);
    }
}
