using Apache.Arrow;
using Querithm.Contract;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: grid edit on the pinned CockroachDB node (QUERITHM_IT=1, fixture profile <c>cockroach</c>). Keys come from
/// the primary key, the row version is <c>crdb_internal_mvcc_timestamp</c>, inserts read their key back with RETURNING,
/// and a 40001 ends the apply with nothing written and nothing sent again.
/// </summary>
[Collection("cockroach")]
public class CockroachDbDataEditTests
{
    static GridValue V(string? s) => s == null ? new GridValue { IsNull = true } : new GridValue { Text = s };

    static async Task Ok(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, $"{sql}\n{string.Join("\n", h.Messages(r.ExecutionId))}\n{r.Done.Error?.Message}");
    }

    static async Task<string?> Scalar(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        var col = r.Batches[0].Column(0);
        return col.IsNull(0) ? null : col switch { StringArray s => s.GetString(0), Int64Array l => l.GetValue(0)?.ToString(), _ => col.ToString() };
    }

    static async Task<(TestHost H, Profile P, string Sid, string S)> SetupAsync()
    {
        var h = TestCockroach.NewHost();
        var (p, sid) = await TestCockroach.OpenAsync(h);
        var s = TestCockroach.NewSchema();
        await Ok(h, sid, $"""
            CREATE SCHEMA {s};
            CREATE TABLE {s}.q_edit (id INT8 PRIMARY KEY DEFAULT unique_rowid(), name STRING, qty INT8, amt DECIMAL(12,2));
            CREATE TABLE {s}.nokey (v INT8);
            INSERT INTO {s}.q_edit (id, name, qty, amt) VALUES (1, 'one', 1, 1.50), (2, 'two', 2, 2.50), (3, 'three', 3, 3.50);
            INSERT INTO {s}.nokey VALUES (1);
            """);
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        return (h, p, sid, s);
    }

    static async Task<(string Exec, ResultEditInfo Edit)> SelectAsync(TestHost h, string sid, string sql)
    {
        var r = await h.RunAsync(sid, sql);
        Assert.True(r.Done.State == ExecState.Done, r.Done.Error?.Message);
        var edit = h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == r.ExecutionId).Edit;
        Assert.NotNull(edit);
        return (r.ExecutionId, edit);
    }

    static async Task<string?> Token(TestHost h, string sid, string exec, string key, Dictionary<string, GridValue>? expect = null) =>
        (await h.Rpc.DataRowTokens(new RowTokensParams { SessionId = sid, ExecutionId = exec, Keys = [[V(key)]], Expect = expect == null ? null : [expect] })).Tokens[0];

    [IntegrationFact]
    public async Task Update_insert_and_delete_round_trip_with_the_mvcc_timestamp_as_row_version()
    {
        var (h, _, sid, s) = await SetupAsync();
        await using var _ = h;
        var (exec, edit) = await SelectAsync(h, sid, $"SELECT id, name, qty, amt FROM {s}.q_edit ORDER BY id");
        Assert.True(edit.Editable, edit.Reason);
        Assert.Equal(["id"], edit.KeyColumns);
        Assert.Equal(("mvcc", CockroachDbDataEdit.TokenColumnName), (edit.TokenKind, edit.TokenColumn));
        Assert.Contains("crdb_internal_mvcc_timestamp", edit.ConcurrencyNote);

        var token = await Token(h, sid, exec, "1", new() { ["name"] = V("one") });
        Assert.Matches(@"^\d+\.\d+$", token);
        Assert.Null(await Token(h, sid, exec, "1", new() { ["name"] = V("not one") }));
        Assert.Null(await Token(h, sid, exec, "999"));

        var patch = new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = token, Changes = new() { ["name"] = V("uno"), ["amt"] = V("9.99") }, Original = new() { ["name"] = V("one"), ["amt"] = V("1.50") } }],
            Inserts = [new GridRowInsert { TempIndex = 0, Values = new() { ["name"] = V("four"), ["qty"] = V("4") } }],
        };
        var preview = await h.Rpc.DataPreviewPatch(patch);
        Assert.Equal(2, preview.StatementCount);
        Assert.Contains("crdb_internal_mvcc_timestamp =", preview.Sql);
        Assert.Contains("RETURNING", preview.Sql);
        var r = await h.Rpc.DataApplyPatch(patch);
        Assert.True(r.Ok, r.Error);
        Assert.Equal((1, 1), (r.AppliedUpdates, r.AppliedInserts));
        // unique_rowid() filled the key; RETURNING gave it back.
        var newId = Assert.Single(r.InsertedKeys!["0"]).Text!;
        Assert.Equal("four", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = {long.Parse(newId)}"));
        Assert.Equal("uno", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = 1"));
        Assert.Equal("9.99", await Scalar(h, sid, $"SELECT amt::STRING FROM {s}.q_edit WHERE id = 1"));

        var del = await h.Rpc.DataApplyPatch(new GridPatchParams { SessionId = sid, ExecutionId = exec, Deletes = [new GridRowDelete { RowIndex = 2, Key = [V("3")], Token = await Token(h, sid, exec, "3") }] });
        Assert.True(del.Ok, del.Error);
        Assert.Equal("0", await Scalar(h, sid, $"SELECT count(*) FROM {s}.q_edit WHERE id = 3"));
        // A table without a primary key has only CockroachDB's hidden rowid: nothing in the result identifies a row.
        var (_, keyless) = await SelectAsync(h, sid, $"SELECT v FROM {s}.nokey");
        Assert.False(keyless.Editable);
        Assert.False(string.IsNullOrEmpty(keyless.Reason));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    /// <summary>The grid's NULL on an existing row (audit 2026-12-21): IsNull writes SQL NULL in a DATE and an INT8 column; the text NULL stays text.</summary>
    [IntegrationFact]
    public async Task An_update_to_null_writes_null_in_a_date_and_a_number_column_and_the_text_null_stays_text()
    {
        var (h, p, sid, s) = await SetupAsync();
        await using var _ = h;
        await Ok(h, sid, $"CREATE TABLE {s}.q_null (id INT8 PRIMARY KEY, d DATE, n INT8, t STRING); INSERT INTO {s}.q_null VALUES (1, '2026-01-02', 5, 'a')");
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        var (exec, edit) = await SelectAsync(h, sid, $"SELECT id, d, n, t FROM {s}.q_null");
        Assert.True(edit.Editable, edit.Reason);
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = await Token(h, sid, exec, "1"), Changes = new() { ["d"] = V(null), ["n"] = V(null), ["t"] = V("NULL") }, Original = new() { ["d"] = V("2026-01-02"), ["n"] = V("5"), ["t"] = V("a") } }],
        });
        Assert.True(r.Ok, r.Error);
        Assert.Equal(1, r.AppliedUpdates);
        Assert.Equal("yes", await Scalar(h, sid, $"SELECT CASE WHEN d IS NULL AND n IS NULL AND t = 'NULL' THEN 'yes' ELSE 'no' END FROM {s}.q_null WHERE id = 1"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    /// <summary>CockroachDB's format_type calls STRING(40) "text(44)", a type it does not parse: edit, Script as and the type shown use string(40).</summary>
    [IntegrationFact]
    public async Task A_string_column_with_a_length_is_edited_scripted_and_shown_with_the_type_the_server_takes()
    {
        var (h, p, sid, s) = await SetupAsync();
        await using var _ = h;
        await Ok(h, sid, $"CREATE TABLE {s}.len (id INT8 PRIMARY KEY, v STRING(40), tags STRING(8)[]); INSERT INTO {s}.len VALUES (1, 'a', ARRAY['x'])");
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        var table = (await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = TestCockroach.Database })).Objects.Single(o => o.Schema == s && o.Name == "len");
        Assert.Equal(["bigint", "string(40)", "string(8)[]"], table.Columns!.Select(c => c.Type));

        var (exec, edit) = await SelectAsync(h, sid, $"SELECT id, v FROM {s}.len");
        Assert.True(edit.Editable, edit.Reason);
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = await Token(h, sid, exec, "1"), Changes = new() { ["v"] = V("changed") }, Original = new() { ["v"] = V("a") } }],
        });
        Assert.True(r.Ok, r.Error);
        Assert.Equal("changed", await Scalar(h, sid, $"SELECT v FROM {s}.len WHERE id = 1"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_row_changed_by_another_session_is_a_conflict_not_a_lost_update()
    {
        var (h, p, sid, s) = await SetupAsync();
        await using var _ = h;
        var (exec, _) = await SelectAsync(h, sid, $"SELECT id, name FROM {s}.q_edit ORDER BY id");
        var token = await Token(h, sid, exec, "2");
        var (_, other) = await TestCockroach.OpenAsync(h);
        await Ok(h, other, $"UPDATE {s}.q_edit SET qty = qty + 1 WHERE id = 2"); // a column the grid does not show
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 1, Key = [V("2")], Token = token, Changes = new() { ["name"] = V("mine") }, Original = new() { ["name"] = V("two") } }],
        });
        Assert.False(r.Ok);
        var c = Assert.Single(r.Conflicts!);
        Assert.Equal(("changedOnServer", 1), (c.Reason, c.RowIndex));
        Assert.Equal("two", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = 2"));
        // A fresh token after review writes it.
        var again = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 1, Key = [V("2")], Token = await Token(h, sid, exec, "2"), Changes = new() { ["name"] = V("mine") }, Original = new() { ["name"] = V("two") } }],
        });
        Assert.True(again.Ok, again.Error);
        Assert.Equal("mine", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = 2"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_self_join_shown_by_one_alias_is_editable_and_a_view_over_one_is_not()
    {
        // Completion Phase 2 slice 1c: b is the row shown, a only picks it. A view is planned as its query, whose columns
        // name the table under it: row 1's key beside row 2's name.
        var (h, p, sid, s) = await SetupAsync();
        await using var _ = h;
        await Ok(h, sid, $"CREATE VIEW {s}.next_names AS SELECT a.id, b.name FROM {s}.q_edit a JOIN {s}.q_edit b ON b.id = a.id + 1");
        h.Services.Metadata.Refresh(new RefreshParams { ProfileId = p.Id, Database = TestCockroach.Database, Full = true });
        await Task.Delay(100);
        await h.Services.Metadata.WaitAsync(p.Id, TestCockroach.Database);
        var (exec, edit) = await SelectAsync(h, sid, $"SELECT b.id, b.name FROM {s}.q_edit a JOIN {s}.q_edit b ON b.id = a.id + 1 ORDER BY b.id");
        Assert.True(edit.Editable, edit.Reason);
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("2")], Token = await Token(h, sid, exec, "2"), Changes = new() { ["name"] = V("zwei") }, Original = new() { ["name"] = V("two") } }],
        });
        Assert.True(r.Ok, r.Error);
        Assert.Equal("one,zwei,three", await Scalar(h, sid, $"SELECT string_agg(name, ',' ORDER BY id) FROM {s}.q_edit"));
        Assert.Equal($"Read-only: {s}.next_names is a view", (await SelectAsync(h, sid, $"SELECT * FROM {s}.next_names")).Edit.Reason);
        // Beside the table's own columns only the view's is locked.
        var beside = (await SelectAsync(h, sid, $"SELECT o.id, o.name, v.name FROM {s}.q_edit o JOIN {s}.next_names v ON v.id = o.id")).Edit;
        Assert.Equal((true, false, true), (beside.Editable, beside.Columns[1].Locked, beside.Columns[2].Locked));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task Inside_an_open_transaction_a_savepoint_keeps_the_user_s_work_and_its_own_rows_match_their_token()
    {
        var (h, _, sid, s) = await SetupAsync();
        await using var _ = h;
        var (exec, _) = await SelectAsync(h, sid, $"SELECT id, name FROM {s}.q_edit ORDER BY id");
        await h.Rpc.TxBegin(new SessionRef { SessionId = sid });
        await Ok(h, sid, $"UPDATE {s}.q_edit SET qty = 10 WHERE id = 1"); // the user's own write, uncommitted
        var token = await Token(h, sid, exec, "1");
        var bad = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates =
            [
                new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = token, Changes = new() { ["name"] = V("in tx") }, Original = new() { ["name"] = V("one") } },
                new GridRowUpdate { RowIndex = 1, Key = [V("2")], Token = "1.0000000000", Changes = new() { ["name"] = V("stale") }, Original = new() { ["name"] = V("two") } },
            ],
        });
        Assert.False(bad.Ok);
        Assert.Equal(TxState.Open, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal("one", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = 1"));
        Assert.Equal("10", await Scalar(h, sid, $"SELECT qty FROM {s}.q_edit WHERE id = 1")); // the user's write stays
        var good = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = token, Changes = new() { ["name"] = V("in tx") }, Original = new() { ["name"] = V("one") } }],
        });
        Assert.True(good.Ok, good.Error);
        await h.Rpc.TxRollback(new SessionRef { SessionId = sid });
        Assert.Equal("one", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = 1"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }

    [IntegrationFact]
    public async Task A_retry_error_ends_the_apply_with_nothing_written_and_nothing_sent_again()
    {
        var (h, _, sid, s) = await SetupAsync();
        await using var _ = h;
        var (exec, _) = await SelectAsync(h, sid, $"SELECT id, name FROM {s}.q_edit ORDER BY id");
        var token = await Token(h, sid, exec, "1");
        // inject_retry_errors_enabled: every statement in an explicit transaction but SET fails with 40001 — here the grid's
        // own transaction (BEGIN … the UPDATE) on the tab's connection.
        await Ok(h, sid, "SET inject_retry_errors_enabled = true");
        var r = await h.Rpc.DataApplyPatch(new GridPatchParams
        {
            SessionId = sid, ExecutionId = exec,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = token, Changes = new() { ["name"] = V("retry me") }, Original = new() { ["name"] = V("one") } }],
        });
        Assert.False(r.Ok);
        Assert.Contains(CockroachDbErrors.RetryExplanation, r.Error);
        Assert.Equal("error", Assert.Single(r.Conflicts!).Reason);
        await Ok(h, sid, "SET inject_retry_errors_enabled = false");
        Assert.Equal(TxState.None, (await h.Rpc.SessionStateGet(new SessionRef { SessionId = sid })).TxState);
        Assert.Equal("one", await Scalar(h, sid, $"SELECT name FROM {s}.q_edit WHERE id = 1"));
        // The patch was sent once: the grid's history holds one apply, and no statement of it ran after the error.
        Assert.Single(h.Services.History.List(new HistoryListParams { Limit = 50 }), e => e.Sql.Contains($"Grid changes to {s}.q_edit"));
        await Ok(h, sid, $"DROP SCHEMA {s} CASCADE");
    }
}
