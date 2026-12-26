using Querithm.Contract;

namespace Querithm.Tests.FileEngines;

/// <summary><see cref="LongValueEdit"/> on real SQLite and DuckDB files. Another tab of the same app stands for the other user (DuckDB lets one process in).</summary>
public sealed class LongValueEditFileEngineTests
{
    static string Script(string engine) => string.Join(";\n", LongValueEdit.Setup(engine)) + ";";

    [Fact]
    public async Task Sqlite_checks_a_shortened_value_whole_and_can_set_it_to_null()
    {
        await using var h = new SqliteHost();
        var (p, sid) = await h.OpenFileAsync(h.NewDatabase(setup: Script("sqlite")), FileAccessMode.ReadWrite);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "main", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, "main", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        await LongValueEdit.CheckAsync(new(sid,
            async sql => { var r = await h.RunAsync(sid, sql); return (r.ExecutionId, h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == r.ExecutionId).Edit); },
            x => h.Rpc.QueryCell(x), x => h.Rpc.DataRowTokens(x), x => h.Rpc.DataApplyPatch(x),
            async sql => Assert.Equal(ExecState.Done, (await h.RunAsync(sid, sql)).Done.State),
            async sql => Convert.ToInt32(await Scalar(async () => (await h.RunAsync(sid, sql)).Batches[0]))));
    }

    [Fact]
    public async Task DuckDb_checks_a_shortened_value_whole_and_can_set_it_to_null()
    {
        await using var h = new DuckDbHost();
        var (p, sid) = await h.OpenFileAsync(h.NewDatabase("long.duckdb", Script("duckdb")), FileAccessMode.ReadWrite);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "long", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, "long", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        await LongValueEdit.CheckAsync(new(sid,
            async sql => { var r = await h.RunAsync(sid, sql); return (r.ExecutionId, h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == r.ExecutionId).Edit); },
            x => h.Rpc.QueryCell(x), x => h.Rpc.DataRowTokens(x), x => h.Rpc.DataApplyPatch(x),
            async sql => Assert.Equal(ExecState.Done, (await h.RunAsync(sid, sql)).Done.State),
            async sql => Convert.ToInt32(await Scalar(async () => (await h.RunAsync(sid, sql)).Batches[0]))));
    }

    [Fact]
    public async Task DuckDb_writes_a_long_binary_value_whole()
    {
        await using var h = new DuckDbHost();
        var (p, sid) = await h.OpenFileAsync(h.NewDatabase("bytes.duckdb", string.Join(";\n", LongValueEdit.BinarySetup("duckdb")) + ";"), FileAccessMode.ReadWrite);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "bytes", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, "bytes", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        await LongValueEdit.CheckBinaryAsync(new(sid,
            async sql => { var r = await h.RunAsync(sid, sql); return (r.ExecutionId, h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == r.ExecutionId).Edit); },
            x => h.Rpc.QueryCell(x), x => h.Rpc.DataRowTokens(x), x => h.Rpc.DataApplyPatch(x), _ => Task.CompletedTask,
            async sql => Convert.ToInt32(await Scalar(async () => (await h.RunAsync(sid, sql)).Batches[0]))), "duckdb");
    }

    /// <summary>SQLite's BLOB columns are locked: their values are shown, copied and exported, never written from the grid.</summary>
    [Fact]
    public void Sqlite_locks_a_blob_column() =>
        Assert.Contains("UPDATE statement", new Querithm.Providers.Sqlite.SqliteDataEdit().LockReason(new SnapColumn { Name = "v", Type = "BLOB" }));

    /// <summary>
    /// DuckDB compares a BLOB too (the other engines only a short one, or none). The grid shows 64 bytes of it and an ellipsis:
    /// sent as the original, that text was refused, so a longer BLOB could not be set to NULL and its row not be deleted. The grid sends all bytes.
    /// </summary>
    [Fact]
    public async Task DuckDb_compares_a_blob_by_all_its_bytes()
    {
        await using var h = new DuckDbHost();
        var (p, sid) = await h.OpenFileAsync(h.NewDatabase("blob.duckdb", "CREATE TABLE b (id INTEGER PRIMARY KEY, v BLOB); INSERT INTO b VALUES (1, encode(repeat('ab', 50))), (2, encode(repeat('ab', 50)));"), FileAccessMode.ReadWrite);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "blob", SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(p.Id, "blob", sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var r = await h.RunAsync(sid, "SELECT id, v FROM b ORDER BY id");
        var edit = h.Notifier.Of<QueryResultSetEvent>().Single(e => e.ExecutionId == r.ExecutionId).Edit;
        Assert.True(edit is { Editable: true } && edit.Columns.Single(c => c.Column == "v").Comparable, edit?.Reason);
        var all = "0x" + string.Concat(Enumerable.Repeat("6162", 50));
        GridPatchParams Null(string original) => new()
        {
            SessionId = sid, ExecutionId = r.ExecutionId,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [new GridValue { Text = "1" }], Original = new() { ["v"] = new GridValue { Text = original } }, Changes = new() { ["v"] = new GridValue { IsNull = true } } }],
        };
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var cut = await h.Rpc.DataApplyPatch(Null(all[..130] + "…"));
            if (!cut.Ok) throw new InvalidOperationException(cut.Error ?? cut.Conflicts?.FirstOrDefault()?.Message);
        });
        var set = await h.Rpc.DataApplyPatch(Null(all));
        Assert.True(set is { Ok: true, AppliedUpdates: 1 }, set.Error ?? set.Conflicts?.FirstOrDefault()?.Message);
    }

    /// <summary>The one number of a one-row batch, whatever Arrow type the engine gives a count.</summary>
    static async Task<string> Scalar(Func<Task<Apache.Arrow.RecordBatch>> run) => (await run()).Column(0) switch
    {
        Apache.Arrow.Int64Array a => a.GetValue(0)!.Value.ToString(),
        Apache.Arrow.Int32Array a => a.GetValue(0)!.Value.ToString(),
        Apache.Arrow.StringArray a => a.GetString(0),
        var other => throw new InvalidOperationException(other.GetType().Name),
    };
}
