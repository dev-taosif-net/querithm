using System.Data.Common;

namespace Querithm.Tests.Fakes;

/// <summary>A real connection whose reads another program gets between: what it does runs before or after each statement.</summary>
public static class WatchedReads
{
    /// <param name="before">Gets the statement about to run.</param>
    /// <param name="after">Gets the statement whose reader has just been closed.</param>
    public static FakeDbConnection Over(DbConnection real, Func<string, Task>? before = null, Func<string, Task>? after = null) => new(async (cmd, ct) =>
    {
        if (before != null) await before(cmd.CommandText);
        var c = real.CreateCommand();
        c.CommandText = cmd.CommandText;
        foreach (var p in cmd.Params)
        {
            var own = c.CreateParameter();
            (own.ParameterName, own.Value) = (p.ParameterName, p.Value);
            c.Parameters.Add(own);
        }
        try
        {
            var reader = new Reader(c, await c.ExecuteReaderAsync(ct), after);
            return cmd.AsksForReader ? new FakeResult { WrapReader = (_, _) => reader } : FakeResult.Value(await reader.ScalarAsync(ct));
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
    });

    /// <summary>The driver's own reader, so that types and conversions are its own.</summary>
    sealed class Reader(DbCommand command, DbDataReader inner, Func<string, Task>? after)
        : HookedReader(inner, inner.NextResultAsync, (_, ct) => inner.ReadAsync(ct))
    {
        bool _closed;

        public async Task<object?> ScalarAsync(CancellationToken ct)
        {
            await using (this) return await ReadAsync(ct) ? GetValue(0) : null;
        }

        public override async ValueTask DisposeAsync()
        {
            if (_closed) return;
            _closed = true;
            var sql = command.CommandText;
            await inner.DisposeAsync();
            await command.DisposeAsync();
            if (after != null) await after(sql);
        }
    }
}
