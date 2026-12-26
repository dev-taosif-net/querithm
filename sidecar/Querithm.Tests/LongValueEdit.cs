using Querithm.Contract;
using Querithm.Core.Execution;

namespace Querithm.Tests;

/// <summary>
/// The lost-update check on a value the grid shows shortened (over <see cref="ResultSetEncoder.TextLimitChars"/> characters):
/// the shortened text never matches the row, the whole one (query.cell) does, and a change behind the cut is seen. So the
/// grid sends the whole value as the original (src/results/gridEdit.ts readOriginals), and may then set the cell to NULL.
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
}
