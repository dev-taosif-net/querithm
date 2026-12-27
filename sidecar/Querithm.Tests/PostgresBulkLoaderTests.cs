using System.Diagnostics;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// OPEN-ITEMS 2026-12-09: how CockroachDB's COPY loader ends a load that is cancelled while the server says nothing (it never
/// answers a CopyFail mid-stream). The end is bounded, the connection is really gone afterwards (the server rolls the rows
/// back), and nothing is sent twice. Against <see cref="FakePgServer"/>; with a real node in <c>CockroachDbImportTests</c>.
/// </summary>
[Collection("timing")]
public class PostgresBulkLoaderTests
{
    static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(500);
    static readonly BulkTarget Target = new("s", "t", [new BulkColumn("a", "text")]);

    /// <summary>Rows without end; <paramref name="cancelAt"/> cancels as the user would, seen between two rows.</summary>
    sealed class Rows(CancellationTokenSource cancel, long cancelAt, int width = 10) : IBulkRows
    {
        readonly string?[] _row = [new string('x', width)];
        public bool Read()
        {
            if (++Row == cancelAt) cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
            return true;
        }
        public IReadOnlyList<string?> Current => _row;
        public long Row { get; private set; }
        public void Reject(string reason) => throw new InvalidOperationException(reason);
        public void Loaded(long totalRows, bool committed) { }
    }

    sealed class Values(IReadOnlyList<string?> values) : IBulkRows
    {
        public bool Read() => ++Row <= values.Count;
        public IReadOnlyList<string?> Current => [values[(int)Row - 1]];
        public long Row { get; private set; }
        public void Reject(string reason) => throw new InvalidOperationException(reason);
        public void Loaded(long totalRows, bool committed) { }
    }

    static async Task<(Exception? Error, TimeSpan Took)> LoadAsync(FakePgServer server, IBulkRows rows, BulkTxMode mode, CancellationToken ct, bool postgres = false, Action? opened = null)
    {
        var loader = postgres ? new PostgresBulkLoader() : new PostgresBulkLoader(CockroachDbTransactions.Instance, Limit);
        var conn = new NpgsqlConnection(server.ConnectionString);
        await conn.OpenAsync(ct);
        opened?.Invoke();
        var sw = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => loader.LoadAsync(conn, Target, rows, new ImportRunOptions(), new BulkTransaction(mode, CommitEvery: 1_000_000), null, ct).WaitAsync(TimeSpan.FromSeconds(20)));
        var took = sw.Elapsed;
        // What the import does after an error: the session drops the connection. It must not hang either.
        await Task.Run(async () => await conn.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(20));
        return (error, took);
    }

    [Theory]
    // The server is silent: the driver's own limit breaks the connection.
    [InlineData(BulkTxMode.Batches, false)]
    [InlineData(BulkTxMode.Caller, false)]
    [InlineData(BulkTxMode.Own, false)]
    // It keeps sending notices, so the driver's limit starts again with each: only the last resort, a limit of 1 ms, ends it.
    [InlineData(BulkTxMode.Batches, true)]
    [InlineData(BulkTxMode.Caller, true)]
    [InlineData(BulkTxMode.Own, true)]
    public async Task A_cancel_ends_a_COPY_the_server_never_ends(BulkTxMode mode, bool notices)
    {
        await using var server = new FakePgServer
        {
            EndCopy = async (_, s, ct) =>
            {
                while (notices)
                {
                    await s.NoticeAsync("still here");
                    await Task.Delay(100, ct);
                }
            },
        };
        using var cancel = new CancellationTokenSource();
        var (error, took) = await LoadAsync(server, new Rows(cancel, cancelAt: 50), mode, cancel.Token);
        Assert.IsAssignableFrom<OperationCanceledException>(error); // the user's cancel, not what became of the connection
        Assert.True(took < 3 * Limit + TimeSpan.FromSeconds(3), $"the end took {took}");
        if (notices) Assert.True(took >= 2 * Limit, $"the last resort came after {took}");
        await server.Gone.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the session is over on the server
        Assert.Single(server.Received, m => m.StartsWith("COPY ", StringComparison.Ordinal));
        // Batches commit with CopyDone, so an aborted one must never end with it; a transaction is ended normally and rolled back.
        Assert.Equal(mode == BulkTxMode.Batches ? ["CopyFail"] : ["CopyDone"], server.Received.Where(m => m.StartsWith("Copy", StringComparison.Ordinal)));
        Assert.DoesNotContain("COMMIT", server.Received);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_cancel_ends_a_write_the_server_does_not_take(bool postgres)
    {
        await using var server = new FakePgServer { StopReadingAfter = 1 };
        using var cancel = new CancellationTokenSource();
        // Counted from the open connection: a slow machine took more than 500 ms to open it, and the cancel ended that instead.
        var (error, took) = await LoadAsync(server, new Rows(cancel, cancelAt: -1, width: 100_000), BulkTxMode.Batches, cancel.Token, postgres,
            opened: () => cancel.CancelAfter(TimeSpan.FromMilliseconds(500)));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(took < PostgresBulkLoader.WriteCancelDelay + 3 * Limit + TimeSpan.FromSeconds(4), $"the end took {took}");
    }

    /// <summary>PostgreSQL answers a CopyFail at once, unless the COPY waits for a lock: then the end is bounded as well.</summary>
    [Theory, InlineData(BulkTxMode.Batches), InlineData(BulkTxMode.Own)]
    public async Task A_cancel_on_PostgreSQL_waits_for_the_answer_within_a_limit(BulkTxMode mode)
    {
        await using var server = new FakePgServer { EndCopy = (_, _, _) => Task.CompletedTask };
        using var cancel = new CancellationTokenSource();
        var (error, took) = await LoadAsync(server, new Rows(cancel, cancelAt: 50), mode, cancel.Token, postgres: true);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.InRange(took, PostgresBulkLoader.FailAnswerLimit - TimeSpan.FromSeconds(1), 2 * PostgresBulkLoader.FailAnswerLimit);
        await server.Gone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["CopyFail"], server.Received.Where(m => m.StartsWith("Copy", StringComparison.Ordinal)));
    }

    /// <summary>A server that answers: the connection stays, the rows are undone and it runs the next statement.</summary>
    [Theory]
    [InlineData(BulkTxMode.Batches, true, "CopyFail")]
    [InlineData(BulkTxMode.Own, true, "CopyFail")]
    [InlineData(BulkTxMode.Caller, true, "CopyFail")]
    [InlineData(BulkTxMode.Batches, false, "CopyFail")]
    [InlineData(BulkTxMode.Own, false, "CopyDone")]
    [InlineData(BulkTxMode.Caller, false, "CopyDone")]
    public async Task A_cancel_the_server_answers_keeps_the_connection(BulkTxMode mode, bool postgres, string end)
    {
        await using var server = new FakePgServer();
        using var cancel = new CancellationTokenSource();
        await using var conn = new NpgsqlConnection(server.ConnectionString);
        await conn.OpenAsync();
        var loader = postgres ? new PostgresBulkLoader() : new PostgresBulkLoader(CockroachDbTransactions.Instance, Limit);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            loader.LoadAsync(conn, Target, new Rows(cancel, cancelAt: 5_000), new ImportRunOptions(), new BulkTransaction(mode, CommitEvery: 1_000_000), null, cancel.Token));
        await using var next = new NpgsqlCommand("SELECT 1", conn);
        await next.ExecuteNonQueryAsync();
        Assert.Equal(mode == BulkTxMode.Own ? ["BEGIN", "COPY", end, "ROLLBACK", "SELECT"] : ["COPY", end, "SELECT"], server.Received.Select(m => m.Split(' ')[0]));
    }

    /// <summary>The rows arrive as they are: long ones in parts, characters of two UTF-16 units and more than one byte whole.</summary>
    [Fact]
    public async Task Rows_of_every_length_arrive_unchanged()
    {
        var values = new[] { "a", "", null, "é, \"q\" \n", new string('x', 7_999) + "😀", new string('é', 20_000), string.Concat(Enumerable.Repeat("a😀", 9_000)), "z" };
        await using var server = new FakePgServer { KeepsData = true };
        await using var conn = new NpgsqlConnection(server.ConnectionString);
        await conn.OpenAsync();
        await new PostgresBulkLoader().LoadAsync(conn, Target, new Values(values), new ImportRunOptions(), new BulkTransaction(BulkTxMode.Own), null, CancellationToken.None);
        var expected = string.Concat(values.Select(v => (v switch { null => "", "" => "\"\"", _ when v.IndexOfAny([',', '"', '\n']) >= 0 => $"\"{v.Replace("\"", "\"\"")}\"", _ => v }) + "\n"));
        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(server.Data.ToArray()));
        Assert.Equal(["BEGIN", "COPY", "CopyDone", "COMMIT"], server.Received.Select(m => m.Split(' ')[0]));
        // Half a character is no text: the load says so instead of writing something else.
        await Assert.ThrowsAnyAsync<ArgumentException>(() => new PostgresBulkLoader().LoadAsync(conn, Target, new Values(["ok", "\ud83d"]), new ImportRunOptions(), new BulkTransaction(BulkTxMode.Own), null, CancellationToken.None));
    }

    /// <summary>OPEN-ITEMS 2026-12-09: a 40001 as the COPY's answer (contention) ends the load, rolled back, and is never sent again.</summary>
    [Fact]
    public async Task A_retry_error_from_the_COPY_ends_the_load_once()
    {
        await using var server = new FakePgServer { EndCopy = (_, s, _) => s.ErrorAsync("40001", "restart transaction: TransactionRetryWithProtoRefreshError: WriteTooOldError") };
        var (error, _) = await LoadAsync(server, new Values(["a", "b", "c"]), BulkTxMode.Own, CancellationToken.None);
        Assert.Equal("40001", Assert.IsType<PostgresException>(error).SqlState);
        Assert.StartsWith(CockroachDbErrors.RetryExplanation, Assert.Single(new CockroachDbProvider().TranslateException(error!)).Message);
        Assert.Equal(["BEGIN", "COPY", "CopyDone", "ROLLBACK"], server.Received.Select(m => m.Split(' ')[0]));
    }
}
