using Querithm.Contract;
using Querithm.Core.Execution;

namespace Querithm.Tests;

/// <summary>
/// The lost-update check on a value the grid shows shortened (over <see cref="ResultSetEncoder.TextLimitChars"/> characters):
/// the shortened text never matches the row, the whole one (query.cell) does, and a change behind the cut is seen. So the
/// grid sends the whole value as the original (src/results/gridEdit.ts readWhole), and may then set the cell to NULL.
/// </summary>
internal static class LongValueEdit
{
    /// <summary>1,200,000 characters.</summary>
    static readonly string Full = string.Concat(Enumerable.Repeat("ab", 600_000));
    static string Shown => Full[..ResultSetEncoder.TextLimitChars];

    /// <summary>lv (id, body, note) with four rows of the same long text.</summary>
    public static string[] Setup(string engine)
    {
        var (type, text) = engine switch
        {
            "mssql" => ("nvarchar(max)", "REPLICATE(CAST(N'ab' AS nvarchar(max)), 600000)"),
            "mysql" or "mariadb" or "tidb" => ("LONGTEXT", "REPEAT('ab', 600000)"),
            "sqlite" => ("TEXT", "replace(hex(zeroblob(600000)), '00', 'ab')"),
            _ => ("text", "repeat('ab', 600000)"),
        };
        return [$"CREATE TABLE lv (id INTEGER NOT NULL PRIMARY KEY, body {type}, note VARCHAR(20))", .. Enumerable.Range(1, 4).Select(i => $"INSERT INTO lv VALUES ({i}, {text}, 'n{i}')")];
    }

    /// <summary>What a tab does: run, query.cell, data.rowTokens, data.applyPatch; <c>Do</c> and <c>Read</c> are another connection's.</summary>
    public sealed record Way(string Session, Func<string, Task<(string Id, ResultEditInfo? Edit)>> Run, Func<CellParams, Task<CellResult>> Cell, Func<RowTokensParams, Task<RowTokensResult>> Tokens,
        Func<GridPatchParams, Task<GridApplyResult>> Apply, Func<string, Task> Do, Func<string, Task<int>> Read);

    static GridValue V(string? s) => s == null ? new GridValue { IsNull = true } : new GridValue { Text = s };

    public static async Task CheckAsync(Way w)
    {
        var (id, edit) = await w.Run("SELECT id, body, note FROM lv ORDER BY id");
        Assert.True(edit is { Editable: true }, edit?.Reason);
        Assert.True(edit!.Columns.Single(c => c.Column == "body").Comparable);
        var cell = await w.Cell(new CellParams { ExecutionId = id, Row = 0, Col = 1 });
        Assert.True(cell is { Unavailable: false, IsBinary: false } && cell.Value == Full, "query.cell gives the whole value");

        async Task<string?> Token(int row, string body) => (await w.Tokens(new RowTokensParams
        {
            SessionId = w.Session, ExecutionId = id, Keys = [[V(row.ToString())]], Expect = [new() { ["body"] = V(body) }],
        })).Tokens[0];
        GridPatchParams Null(int row, string? token, string original) => new()
        {
            SessionId = w.Session, ExecutionId = id,
            Updates = [new GridRowUpdate { RowIndex = row - 1, Key = [V(row.ToString())], Token = edit.TokenKind == null ? null : token, Original = new() { ["body"] = V(original) }, Changes = new() { ["body"] = V(null) } }],
        };

        // The shortened text is another value than the row's: the row would read as changed on the server.
        Assert.Null(await Token(1, Shown));
        if (edit.TokenKind == null) Assert.Equal("changedOnServer", (await w.Apply(Null(1, null, Shown))).Conflicts!.Single().Reason);

        // The whole one matches, and the cell becomes NULL.
        var token = await Token(1, Full);
        Assert.NotNull(token);
        var set = await w.Apply(Null(1, token, Full));
        Assert.True(set is { Ok: true, AppliedUpdates: 1 }, set.Error ?? set.Conflicts?.FirstOrDefault()?.Message);
        Assert.Equal(1, await w.Read("SELECT COUNT(*) FROM lv WHERE id = 1 AND body IS NULL"));

        // Someone changed the text behind what the grid shows: seen, and nothing is written.
        token = await Token(2, Full);
        await w.Do("UPDATE lv SET body = " + (edit.Schema == "dbo" ? "CONCAT(CAST(body AS nvarchar(max)), N'!')" : "CONCAT(body, '!')") + " WHERE id = 2");
        Assert.Null(await Token(2, Full));
        Assert.Equal("changedOnServer", (await w.Apply(Null(2, token, Full))).Conflicts!.Single().Reason);
        Assert.Equal(0, await w.Read("SELECT COUNT(*) FROM lv WHERE id = 2 AND body IS NULL"));

        // A deleted row is checked by all its columns, the long one included.
        token = await Token(3, Full);
        GridPatchParams Delete(string body) => new()
        {
            SessionId = w.Session, ExecutionId = id, ConfirmedDestructive = true,
            Deletes = [new GridRowDelete { RowIndex = 2, Key = [V("3")], Token = edit.TokenKind == null ? null : token, Original = new() { ["id"] = V("3"), ["body"] = V(body), ["note"] = V("n3") } }],
        };
        if (edit.TokenKind == null) Assert.Equal("changedOnServer", (await w.Apply(Delete(Shown))).Conflicts!.Single().Reason);
        var gone = await w.Apply(Delete(Full));
        Assert.True(gone is { Ok: true, AppliedDeletes: 1 }, gone.Error ?? gone.Conflicts?.FirstOrDefault()?.Message);
        Assert.Equal(3, await w.Read("SELECT COUNT(*) FROM lv"));
    }

    /// <summary>
    /// The binary type each engine's grid edits: the bytes a changed or a copied value has. Not here: SQLite's BLOB columns and
    /// Oracle's BLOB, LONG RAW and BFILE are locked; ClickHouse and Cassandra refuse grid edits.
    /// </summary>
    static (string Type, int Bytes, Func<string, string> Literal) Binary(string engine) => engine switch
    {
        "mssql" => ("varbinary(max)", 60_000, hex => $"0x{hex}"),
        "pg" or "pg17" or "crdb" => ("bytea", 60_000, hex => $"'\\x{hex}'::bytea"),
        "oracle" => ("RAW(2000)", 1_500, hex => $"HEXTORAW('{hex}')"),
        "duckdb" => ("BLOB", 60_000, hex => $"unhex('{hex}')"),
        _ => ("LONGBLOB", 60_000, hex => $"X'{hex}'"),
    };

    static string Hex(int bytes, byte last) => Convert.ToHexString([.. Enumerable.Range(0, bytes - 1).Select(i => (byte)(i * 7)), last]);

    /// <summary>lb (id, v): row 1 holds a long binary value, row 2 the one that the test changes it to, row 3 the first again.</summary>
    public static string[] BinarySetup(string engine)
    {
        var (type, n, literal) = Binary(engine);
        return [$"CREATE TABLE lb (id INTEGER NOT NULL PRIMARY KEY, v {type})", .. new byte[] { 1, 2, 1 }.Select((last, i) => $"INSERT INTO lb VALUES ({i + 1}, {literal(Hex(n, last))})")];
    }

    /// <summary>
    /// The grid draws 64 bytes of a binary value and works with all of it: a change of its last byte and a copy in a new row
    /// (Duplicate, the fill handle) reach the table whole. The drawn text is refused, so it never replaces the value.
    /// </summary>
    public static async Task CheckBinaryAsync(Way w, string engine)
    {
        var n = Binary(engine).Bytes;
        var (id, edit) = await w.Run("SELECT id, v FROM lb ORDER BY id");
        Assert.True(edit is { Editable: true }, edit?.Reason);
        var v = edit!.Columns.Single(c => c.Column!.Equals("v", StringComparison.OrdinalIgnoreCase));
        Assert.False(v.Locked, v.LockReason);
        string key = edit.Columns.Single(c => c.Key).Column!, col = v.Column!, before = "0x" + Hex(n, 1), after = "0x" + Hex(n, 2);
        var original = v.Comparable ? new Dictionary<string, GridValue> { [col] = V(before) } : [];
        var token = (await w.Tokens(new RowTokensParams { SessionId = w.Session, ExecutionId = id, Keys = [[V("1")]], Expect = [original] })).Tokens[0];
        GridPatchParams Patch(string value) => new()
        {
            SessionId = w.Session, ExecutionId = id,
            Updates = [new GridRowUpdate { RowIndex = 0, Key = [V("1")], Token = edit.TokenKind == null ? null : token, Original = original, Changes = new() { [col] = V(value) } }],
            Inserts = [new GridRowInsert { TempIndex = 0, Values = new() { [key] = V("4"), [col] = V(value) } }],
        };
        var refused = await Record.ExceptionAsync(async () =>
        {
            var cut = await w.Apply(Patch(before[..130] + "…"));
            if (!cut.Ok) throw new InvalidOperationException(cut.Error);
        });
        Assert.Contains("shortened in the grid", refused?.ToString());
        Assert.Equal(1, await w.Read("SELECT COUNT(*) FROM lb a JOIN lb b ON b.id = 3 AND a.v = b.v WHERE a.id = 1"));

        var done = await w.Apply(Patch(after));
        Assert.True(done is { Ok: true, AppliedUpdates: 1 }, done.Error ?? done.Conflicts?.FirstOrDefault()?.Message);
        Assert.Equal(2, await w.Read("SELECT COUNT(*) FROM lb a JOIN lb b ON b.id = 2 AND a.v = b.v WHERE a.id IN (1, 4)"));
    }
}
