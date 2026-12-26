namespace Querithm.Tests.Integration;

/// <summary><see cref="LongValueEdit"/> on the server engines (QUERITHM_IT=1). Oracle has only the binary case (RAW): it locks its long types (CLOB, LONG) in the grid, and a VARCHAR2 is never long enough to be shortened. ClickHouse and Cassandra refuse grid edits.</summary>
[Collection("q_rightrow")] // the same database as RightRowIntegrationTests
public sealed class LongValueEditIntegrationTests
{
    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    public async Task A_shortened_value_is_checked_whole_and_can_become_null(string engine)
    {
        await using var o = await RightRowIntegrationTests.OpenAsync(engine, LongValueEdit.Setup(engine));
        await LongValueEdit.CheckAsync(new(o.Session, o.Run, o.Cell, o.Tokens, o.Apply, async sql =>
        {
            await using var cmd = o.Connection.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }, o.Scalar));
    }

    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("oracle")]
    public async Task A_long_binary_value_is_written_whole(string engine)
    {
        await using var o = await RightRowIntegrationTests.OpenAsync(engine, LongValueEdit.BinarySetup(engine));
        await LongValueEdit.CheckBinaryAsync(new(o.Session, o.Run, o.Cell, o.Tokens, o.Apply, _ => Task.CompletedTask, o.Scalar), engine);
    }
}
