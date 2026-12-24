using Apache.Arrow;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// The rows a result set read before it failed reach the grid (§7). They go out in batches of up to 10,000, and those still
/// waiting for a full batch were lost with the error: a SELECT that failed at row 9,999 showed none of the rows before it.
/// </summary>
public class PendingRowsTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(10));
    const string ServerError = "Divide by zero in row N.";

    /// <summary>A data plane that does with one kind of frame what the test says, and keeps the others.</summary>
    sealed class Sink(byte kind, Func<CancellationToken, Task> write) : IFrameSink
    {
        public CapturingFrames Kept { get; } = new();
        public int Asked;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask WriteFrameAsync(byte k, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            if (k != kind) { await Kept.WriteFrameAsync(k, executionId, resultIndex, payload, ct); return; }
            Interlocked.Increment(ref Asked);
            Entered.TrySetResult();
            await write(ct);
        }
    }

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public CapturingFrames Frames { get; } = new();
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        readonly SessionManager _sessions;
        readonly Profile _profile;

        public Rig(IFrameSink? frames = null)
        {
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            _profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
            _sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null);
            _sessions.RememberSecret(_profile.Id, "x");
            Executions = new ExecutionService(_sessions, frames ?? Frames, Notifier, new HistoryStore(store), Log.Null);
        }

        /// <summary>The run's one statement returns <paramref name="rows"/> rows, then does what <paramref name="next"/> says.</summary>
        public void Reads(int rows, Func<CancellationToken, Task<bool>> next, int? badCell = null) =>
            Provider.Handler = (cmd, _) => Task.FromResult(!cmd.CommandText.Contains("numbers")
                ? FakeResult.None
                : new FakeResult([FakeResult.Table([("n", typeof(int)), ("twice", typeof(int))], [.. Enumerable.Range(0, rows).Select(i => new object?[] { i, i * 2 })])])
                {
                    WrapReader = (_, inner) =>
                    {
                        var at = 0;
                        return new CellReader(inner, (read, ct) => at++ < rows ? Task.FromResult(read()) : next(ct), () => at - 1 == badCell);
                    },
                });

        public string Run()
        {
            var sid = _sessions.Open(new SessionOpenParams { ProfileId = _profile.Id, Secret = "x" }).SessionId;
            return Executions.Execute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT n, twice FROM numbers" }).ExecutionId!;
        }

        public Task<QueryDoneEvent> Done(string id) => Notifier.WaitDone(id, (int)Wait.TotalMilliseconds);

        public string[] Errors(string id) => [.. Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id && m.Severity == Severity.Error).Select(m => m.Message)];

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await _sessions.DisposeAsync();
        }
    }

    /// <summary>Its second column cannot be read in one row: the row before that column was already taken.</summary>
    sealed class CellReader(System.Data.Common.DbDataReader inner, Func<Func<bool>, CancellationToken, Task<bool>> read, Func<bool> bad)
        : HookedReader(inner, _ => Task.FromResult(false), read)
    {
        public override int GetInt32(int ordinal) => ordinal == 1 && bad() ? throw new InvalidCastException(ServerError) : base.GetInt32(ordinal);
    }

    static Task<bool> Fails(CancellationToken ct) => Task.FromException<bool>(new InvalidOperationException(ServerError));

    static List<RecordBatch> Batches(CapturingFrames frames, string id) =>
        [.. frames.For(id).Where(f => f.Kind == FrameKind.Batch).Select(f => TestHost.ReadBatch(f.Payload))];

    static void HoldsRows(List<RecordBatch> batches, int rows)
    {
        var n = 0;
        foreach (var b in batches)
        {
            var (a, twice) = ((Int32Array)b.Column(0), (Int32Array)b.Column(1));
            Assert.Equal(b.Length, a.Length);
            Assert.Equal(b.Length, twice.Length);
            for (var i = 0; i < b.Length; i++, n++)
            {
                Assert.Equal(n, a.GetValue(i));
                Assert.Equal(n * 2, twice.GetValue(i));
            }
        }
        Assert.Equal(rows, n);
    }

    [Theory]
    [InlineData(0, new int[0])]
    [InlineData(1, new[] { 1 })]
    [InlineData(9_999, new[] { 9_999 })]
    [InlineData(10_000, new[] { 10_000 })] // the batch was full and gone: nothing waits
    [InlineData(10_003, new[] { 10_000, 3 })]
    public async Task Every_row_read_before_the_error_arrives_then_the_error_once(int rows, int[] sizes)
    {
        await using var rig = new Rig();
        rig.Reads(rows, Fails);

        var id = rig.Run();
        var done = await rig.Done(id);

        Assert.Equal(ExecState.Failed, done.State);
        Assert.Equal([ServerError], rig.Errors(id));
        var batches = Batches(rig.Frames, id);
        Assert.Equal(sizes, batches.Select(b => b.Length));
        HoldsRows(batches, rows);
        // The set did not end: no frame says that these are all its rows, and none of them is offered for editing.
        Assert.Equal(FrameKind.EndOfExecution, rig.Frames.For(id)[^1].Kind);
        Assert.DoesNotContain(rig.Frames.For(id), f => f.Kind == FrameKind.EndOfResultSet);
    }

    [Fact]
    public async Task A_result_that_ends_well_is_sent_as_before()
    {
        await using var rig = new Rig();
        rig.Reads(10_003, _ => Task.FromResult(false));

        var id = rig.Run();
        Assert.Equal(ExecState.Done, (await rig.Done(id)).State);

        var batches = Batches(rig.Frames, id);
        Assert.Equal([10_000, 3], batches.Select(b => b.Length));
        HoldsRows(batches, 10_003);
        Assert.Single(rig.Frames.For(id), f => f.Kind == FrameKind.EndOfResultSet);
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_to_its_end_sends_no_torn_batch()
    {
        // The first column of row 10,002 was taken and the second was not: the columns that wait no longer have the same
        // length, so nothing of that batch is sent. The full batch before it stands.
        await using var rig = new Rig();
        rig.Reads(10_005, _ => Task.FromResult(false), badCell: 10_002);

        var id = rig.Run();
        Assert.Equal(ExecState.Failed, (await rig.Done(id)).State);

        Assert.Equal([ServerError], rig.Errors(id));
        HoldsRows(Batches(rig.Frames, id), 10_000);
    }

    [Theory]
    [InlineData(true)]  // the driver ends the read with the token
    [InlineData(false)] // the driver ends it with an error of its own
    public async Task A_cancelled_run_sends_nothing_more(bool withToken)
    {
        await using var rig = new Rig();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Reads(3, async ct =>
        {
            reading.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (!withToken) { throw new InvalidOperationException("The statement was stopped."); }
            return false;
        });

        var id = rig.Run();
        await reading.Task.WaitAsync(Wait);
        Assert.True(rig.Executions.Cancel(id).Cancelled);

        Assert.Equal(ExecState.Cancelled, (await rig.Done(id)).State);
        Assert.Empty(Batches(rig.Frames, id));
        Assert.Empty(rig.Errors(id));
    }

    [Fact]
    public async Task A_timeout_that_is_not_the_users_cancel_is_a_failed_read()
    {
        await using var rig = new Rig();
        rig.Reads(3, _ => Task.FromException<bool>(new TaskCanceledException("A task was canceled."))); // ODP.NET's command timeout

        var id = rig.Run();
        Assert.Equal(ExecState.Failed, (await rig.Done(id)).State);

        Assert.Single(rig.Errors(id));
        HoldsRows(Batches(rig.Frames, id), 3);
    }

    // ------------------------------------------------------------------ the data plane fails as well

    [Fact]
    public async Task Rows_that_cannot_be_sent_never_hide_the_servers_error()
    {
        var sink = new Sink(FrameKind.Batch, _ => Task.FromException(new DataPlaneBrokenException(new IOException("gone"))));
        await using var rig = new Rig(sink);
        rig.Reads(3, Fails);

        var id = rig.Run();
        Assert.Equal(ExecState.Failed, (await rig.Done(id)).State);

        Assert.Equal([ServerError], rig.Errors(id));
        Assert.Equal(1, sink.Asked);
    }

    [Fact]
    public async Task A_data_plane_error_is_not_answered_with_another_send()
    {
        var broken = new DataPlaneBrokenException(new IOException("gone"));
        var sink = new Sink(FrameKind.Batch, _ => Task.FromException(broken));
        await using var rig = new Rig(sink);
        rig.Reads(10_003, Fails); // fails to go out at row 10,000

        var id = rig.Run();
        Assert.Equal(ExecState.Failed, (await rig.Done(id)).State);

        Assert.Equal([broken.Message], rig.Errors(id));
        Assert.Equal(1, sink.Asked);
    }

    [Fact]
    public async Task A_data_plane_nobody_reads_holds_the_error_no_longer_than_the_drain_limit()
    {
        await using var rig = new Rig(new Sink(FrameKind.Batch, ct => Task.Delay(Timeout.Infinite, ct)));
        rig.Executions.FrameDrainLimit = TimeSpan.FromMilliseconds(200);
        rig.Reads(3, Fails);

        var id = rig.Run();
        Assert.Equal(ExecState.Failed, (await rig.Done(id)).State);
        Assert.Equal([ServerError], rig.Errors(id));
    }

    [Fact]
    public async Task Cancel_ends_the_wait_for_a_data_plane_nobody_reads()
    {
        var sink = new Sink(FrameKind.Batch, ct => Task.Delay(Timeout.Infinite, ct));
        await using var rig = new Rig(sink);
        rig.Executions.FrameDrainLimit = TimeSpan.FromMinutes(5);
        rig.Executions.CancelGrace = rig.Executions.StuckLimit = TimeSpan.FromMinutes(5); // not the escalation: the wait itself
        rig.Reads(3, Fails);

        var id = rig.Run();
        await sink.Entered.Task.WaitAsync(Wait);
        Assert.True(rig.Executions.Cancel(id).Cancelled);
        Assert.Equal(ExecState.Cancelled, (await rig.Done(id)).State);
    }
}
