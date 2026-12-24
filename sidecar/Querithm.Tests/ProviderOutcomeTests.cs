using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// Which driver errors are the server's own answer (<see cref="IDbProvider.OutcomeKnown"/>) and after which a write may
/// stand (<see cref="IDbProvider.OutcomeUnknown"/>), engine by engine; ClickHouse over its real HTTP path. What the user
/// then reads is in <see cref="OutcomeUnknownTests"/>.
/// </summary>
public sealed class ProviderOutcomeTests
{
    static bool Known(IDbProvider p, Exception ex) => p.OutcomeKnown(ex) && !p.OutcomeUnknown(ex);

    [Fact]
    public void SQL_Servers_own_errors_are_answers_and_a_lost_transport_is_not()
    {
        IDbProvider p = new SqlServerProvider();
        Assert.True(Known(p, SqlServerCatalogLockTests.SqlError(2627, "duplicate key")));
        Assert.True(Known(p, new InvalidOperationException("wrapped", SqlServerCatalogLockTests.SqlError(596, "the session is in the kill state", severity: 21))));
        Assert.False(p.OutcomeKnown(SqlServerCatalogLockTests.SqlError(10054, "A transport-level error has occurred", severity: 20)));
        Assert.False(p.OutcomeKnown(SqlServerCatalogLockTests.SqlError(0, "A severe error occurred on the current command", severity: 11)));
        Assert.False(p.OutcomeKnown(SqlServerCatalogLockTests.SqlError(-2, "Execution Timeout Expired", severity: 11)));
        // From severity 20 on the connection is gone, whatever its state still reads.
        Assert.True(p.ConnectionGone(SqlServerCatalogLockTests.SqlError(10054, "A transport-level error has occurred", severity: 20)));
        Assert.True(p.ConnectionGone(new InvalidOperationException("wrapped", SqlServerCatalogLockTests.SqlError(596, "the session is in the kill state", severity: 21))));
        Assert.False(p.ConnectionGone(SqlServerCatalogLockTests.SqlError(2627, "duplicate key")));
        Assert.False(p.ConnectionGone(SqlServerCatalogLockTests.SqlError(-2, "Execution Timeout Expired", severity: 11)));
        Assert.False(p.OutcomeKnown(new IOException("reset")));
    }

    [Theory]
    [InlineData(1, true)]      // unique constraint
    [InlineData(28, true)]     // your session has been killed
    [InlineData(1013, true)]   // cancelled by the user
    [InlineData(3113, false)]  // end-of-file on communication channel
    [InlineData(3135, false)]  // connection lost contact
    [InlineData(12571, false)] // TNS packet writer failure
    [InlineData(12592, false)] // TNS bad packet
    [InlineData(12152, false)] // TNS unable to send break message
    [InlineData(12899, true)]  // value too large for column
    [InlineData(50000, false)] // the driver's own
    public void Oracles_code_says_whether_the_server_answered(int code, bool known)
    {
        IDbProvider p = TestOracle.Supported();
        Assert.Equal(known, p.OutcomeKnown(OracleErrorFactory.Create(code, $"ORA-{code:00000}: text")));
        Assert.False(p.OutcomeUnknown(OracleErrorFactory.Create(code, "text")));
    }

    [Fact]
    public void The_file_engines_run_in_this_process_so_their_error_is_always_the_answer()
    {
        Assert.True(Known(new SqliteProvider(), new SqliteException("disk I/O error", 10)));
        Assert.False(((IDbProvider)new SqliteProvider()).OutcomeKnown(new IOException("x")));
        using var c = new DuckDB.NET.Data.DuckDBConnection("DataSource=:memory:");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO nowhere VALUES (1)";
        Assert.True(Known(new DuckDbProvider(), Assert.Throws<DuckDB.NET.Data.DuckDBException>(() => cmd.ExecuteNonQuery())));
    }

    public static TheoryData<Engine> BySqlState => new(Engine.Pg, Engine.CockroachDb, Engine.MySql, Engine.TiDb);

    [Theory, MemberData(nameof(BySqlState))]
    public void The_drivers_with_an_SQLSTATE_are_read_by_it(Engine engine)
    {
        IDbProvider p = engine switch
        {
            Engine.Pg => new PostgresProvider(),
            Engine.CockroachDb => new CockroachDbProvider(),
            Engine.MySql => new MySqlProvider(),
            Engine.TiDb => new TiDbProvider(),
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "no such engine here"),
        };
        Assert.True(p.OutcomeKnown(new StateError("23505")));
        Assert.True(p.OutcomeKnown(new InvalidOperationException("wrapped", new StateError("57P01"))));
        Assert.False(p.OutcomeKnown(new StateError("08006")));
        Assert.False(p.OutcomeKnown(new StateError(null)));
        Assert.False(p.OutcomeKnown(new IOException("reset")));
        Assert.False(p.OutcomeUnknown(new IOException("reset"))); // a lost connection is Core's to see
    }

    sealed class StateError(string? state) : System.Data.Common.DbException("x")
    {
        public override string? SqlState => state;
    }

    // ------------------------------------------------------------------ ClickHouse, over HTTP

    static Profile ProfileOf(FakeClickHouseServer server) => new()
    {
        Id = "", Name = "ch-fake", Engine = Engine.ClickHouse, Host = "127.0.0.1", Port = server.Port, Auth = AuthKind.Password, Username = "u",
        DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5, CommandTimeoutS = 2,
    };

    static async Task<(ExecState State, string[] Warnings, string? Error)> Run(string sql, Func<Stream, CancellationToken, Task> answer)
    {
        await using var server = new FakeClickHouseServer();
        server.Respond = async (req, s, ct) =>
        {
            if (req.Sql.Contains("orders", StringComparison.Ordinal)) await answer(s, ct);
            else await FakeClickHouseServer.WriteRowsAsync(s, [("one", "UInt8")], [[[1]]], ct: ct);
        };
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(ProfileOf(server), "pw");
        var run = await h.RunAsync(sid, sql, timeoutMs: 30_000);
        return (run.Done.State, [.. run.Messages.Where(m => m.Severity == Severity.Warning).Select(m => m.Message)], run.Done.Error?.Message);
    }

    const string Insert = "INSERT INTO orders SELECT number FROM numbers(10)";

    [Theory]
    [InlineData(395, 3_335_859L, 1)] // rows were written before the error: they stay
    [InlineData(395, 0L, 0)]         // refused before any was
    [InlineData(395, null, 0)]       // a server or proxy that sends no summary: the code decides
    [InlineData(47, 0L, 0)]
    [InlineData(159, 0L, 1)]         // timed out
    [InlineData(394, null, 1)]       // killed
    [InlineData(319, null, 1)]       // the server itself does not know
    public async Task A_ClickHouse_write_that_failed_after_writing_rows_says_so(int code, long? wrote, int warnings)
    {
        var (state, said, _) = await Run(Insert, (s, ct) => FakeClickHouseServer.WriteErrorAsync(s, code, "STOPPED", "the statement stopped", ct, wrote));
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal(Enumerable.Repeat(ExecutionService.WriteOutcomeUnknown, warnings), said);
        Assert.Empty((await Run("SELECT id FROM orders", (s, ct) => FakeClickHouseServer.WriteErrorAsync(s, code, "STOPPED", "the statement stopped", ct, wrote))).Warnings);
    }

    [Fact]
    public async Task A_ClickHouse_write_whose_response_never_came_is_unknown()
    {
        // Dropped after the request was read.
        Assert.Equal([ExecutionService.WriteOutcomeUnknown], (await Run(Insert, (_, _) => Task.CompletedTask)).Warnings);
        // No answer within the query timeout.
        var (state, warnings, _) = await Run(Insert, (_, ct) => Task.Delay(Timeout.Infinite, ct));
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal([ExecutionService.WriteOutcomeUnknown], warnings);
        // A proxy's own answer: the server behind it may have run the whole statement.
        var proxy = "HTTP/1.1 504 Gateway Timeout\r\nContent-Type: text/plain\r\nContent-Length: 7\r\nConnection: close\r\n\r\ntimeout"u8.ToArray();
        Assert.Equal([ExecutionService.WriteOutcomeUnknown], (await Run(Insert, async (s, ct) => await s.WriteAsync(proxy, ct))).Warnings);
        Assert.Empty((await Run("SELECT id FROM orders", (_, _) => Task.CompletedTask)).Warnings);
        // A summary that is JSON but no object never hides the server's own error.
        var odd = "HTTP/1.1 404 Not Found\r\nX-ClickHouse-Exception-Code: 60\r\nX-ClickHouse-Summary: [1]\r\nContent-Length: 46\r\nConnection: close\r\n\r\nCode: 60. DB::Exception: Table db.x is missing"u8.ToArray();
        Assert.Contains("is missing", (await Run(Insert, async (s, ct) => await s.WriteAsync(odd, ct))).Error);
    }

    [Fact]
    public async Task A_ClickHouse_write_that_was_never_sent_is_known_not_to_have_run()
    {
        await using var h = new TestClickHouse.Host();
        var server = new FakeClickHouseServer();
        var sid = await h.OpenAsync(ProfileOf(server), "pw");
        Assert.Equal(ExecState.Done, (await h.RunAsync(sid, "SELECT 1", timeoutMs: 15_000)).Done.State);
        await server.DisposeAsync(); // the next request finds nobody listening
        var run = await h.RunAsync(sid, Insert, timeoutMs: 30_000);
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.DoesNotContain(ExecutionService.WriteOutcomeUnknown, run.Messages.Select(m => m.Message));
    }
}
