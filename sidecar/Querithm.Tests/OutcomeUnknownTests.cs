using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// A statement the user ran whose answer never came (§7): a write says that it may have been applied, a read says nothing,
/// and nothing is claimed for a transaction the server rolled back with its connection. Before, only an import and the
/// Commit button said so: a typed INSERT cut short read like one that did nothing. Every engine's own classifier runs over
/// fake connections; ClickHouse's answers over HTTP are in <see cref="ClickHouseOutcomeTests"/>, Cassandra's over its protocol in <see cref="CassandraRunTests"/>.
/// </summary>
public sealed class OutcomeUnknownTests(Xunit.Abstractions.ITestOutputHelper output)
{
    const string Unknown = "The write may or may not have been applied. Check before running it again.";
    const string CommitUnknown = "whether the transaction committed is unknown";
    const string RolledBack = "any open transaction was rolled back by the server";
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(10));
    static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    /// <param name="Hidden">Runs code its text does not show; null where the engine has nothing of the kind.</param>
    /// <param name="Begin">Null: no text begins a transaction (ClickHouse and Cassandra have none, Oracle's are the Tx button's).</param>
    /// <param name="DdlSays">DDL ends the open transaction and stands, whatever becomes of the connection: what is said of that transaction. Null: it is part of it.</param>
    sealed record Spec(IDialectService Language, string? Hidden, string? Begin, string Between, string? DdlSays);

    static Spec Of(Engine engine) => engine switch
    {
        Engine.Mssql => new(new TSqlLanguageService(), "EXEC dbo.close_month", "BEGIN TRAN", "\nGO\n", null),
        Engine.Pg => new(new PgLanguageService(), "CALL close_month()", "BEGIN", ";\n", null),
        // Unless a setting its text does not show (autocommit_before_ddl) is off.
        Engine.CockroachDb => new(new CockroachDbLanguageService(), "CALL close_month()", "BEGIN", ";\n", SessionManager.TransactionGoneUnlessCommitted),
        Engine.MySql => new(new MySqlLanguageService(), "CALL close_month()", "START TRANSACTION", ";\n", ExecutionService.AlsoCommitsOutcomeUnknown),
        Engine.TiDb => new(new TiDbLanguageService(), "EXECUTE monthly", "BEGIN", ";\n", ExecutionService.AlsoCommitsOutcomeUnknown),
        // Null: only the Tx button begins one; after a typed SET TRANSACTION the driver still commits each statement.
        Engine.Oracle => new(new OracleLanguageService(), "BEGIN close_month; END;", null, ";\n", ExecutionService.AlsoCommitsOutcomeUnknown),
        Engine.Sqlite => new(new SqliteLanguageService(), null, "BEGIN", ";\n", null),
        Engine.DuckDb => new(new DuckDbLanguageService(), "CALL close_month()", "BEGIN", ";\n", null),
        Engine.ClickHouse => new(new ClickHouseLanguageService(), "SYSTEM FLUSH LOGS", null, ";\n", null),
        Engine.Cassandra => new(new CassandraLanguageService(), null, null, ";\n", null),
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "a new engine: add it here"),
    };

    public static TheoryData<Engine> Engines => new(Enum.GetValues<Engine>());

    const string Insert = "INSERT INTO orders (id) VALUES (1)", Select = "SELECT id FROM orders", Ddl = "CREATE TABLE notes (id INT)";

    sealed class Rig : IAsyncDisposable
    {
        public FakeDbProvider Provider { get; } = new();
        public SessionManager Sessions { get; }
        public CapturingNotifier Notifier { get; } = new();
        public ExecutionService Executions { get; }
        public Session Session { get; }

        public Rig(IDialectService language, Engine engine = Engine.Mssql, IFrameSink? frames = null, ISchemaSource? schema = null)
        {
            Provider.As(engine, language);
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = engine, Host = "h", Auth = AuthKind.Password, Username = "u" });
            Sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), Notifier, Log.Null);
            Sessions.RememberSecret(profile.Id, "x");
            Executions = new ExecutionService(Sessions, frames ?? new CapturingFrames(), Notifier, new HistoryStore(store), Log.Null, schema) { CancelGrace = Grace, StuckLimit = Grace, FrameDrainLimit = Grace };
            Session = Sessions.Get(Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x" }).SessionId);
        }

        /// <summary>Statements containing <paramref name="text"/> fail with <paramref name="error"/>; the connection goes with them unless <paramref name="stays"/>.</summary>
        public void FailOn(string text, Exception error, bool stays = false) => Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains(text, StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            if (!stays) cmd.Fake.Break();
            return Task.FromException<FakeResult>(error);
        };

        /// <summary>The <paramref name="nth"/> statement with <paramref name="text"/> in it loses the connection; the others succeed.</summary>
        public void CutAt(string text, int nth)
        {
            var seen = 0;
            Provider.Handler = (cmd, _) =>
            {
                if (!cmd.CommandText.Contains(text, StringComparison.Ordinal) || ++seen < nth) return Task.FromResult(FakeResult.None);
                cmd.Fake.Break();
                return Task.FromException<FakeResult>(Reset);
            };
        }

        /// <summary>What the tab knows before the run: "none", "open" (the Tx button) or "unknown" (the state could not be read).</summary>
        public async Task StartIn(string state)
        {
            if (state == "none") return;
            await Sessions.TxAsync(Session.Id, "begin", CancellationToken.None);
            if (state == "unknown") Session.TxState = TxState.Unknown;
        }

        public string Start(string sql) =>
            Executions.Execute(new QueryExecuteParams { SessionId = Session.Id, Sql = sql, Options = new ExecuteOptions { NoHistory = true, ConfirmedDestructive = true } }).ExecutionId!;

        /// <summary>What the run told the user after its error, and how it ended.</summary>
        public async Task<(ExecState State, string[] Warnings)> End(string id)
        {
            var done = await Notifier.WaitDone(id, (int)Wait.TotalMilliseconds);
            return (done.State, [.. Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id && m.Severity == Severity.Warning).Select(m => m.Message)]);
        }

        public Task<(ExecState State, string[] Warnings)> Run(string sql) => End(Start(sql));

        public async ValueTask DisposeAsync()
        {
            await Executions.DisposeAsync();
            await Sessions.DisposeAsync();
        }
    }

    static Exception Reset => new FakeDbException("The connection was reset.");

    /// <summary>The server's own answer, with the SQLSTATE only such an answer has.</summary>
    sealed class ServerError(string state) : System.Data.Common.DbException("the server says why")
    {
        public override string? SqlState => state;
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_write_whose_connection_was_lost_says_it_may_have_been_applied(Engine engine)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        rig.FailOn("orders", Reset);
        var (state, warnings) = await rig.Run(Insert);
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal([Unknown], warnings);
        // The batch it was in is the one that was sent, not one after it, and an earlier one that answered is not named.
        rig.FailOn("orders", Reset);
        var second = await rig.Run(Ddl + Of(engine).Between + Insert);
        Assert.Equal([Unknown], second.Warnings);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_read_whose_connection_was_lost_claims_nothing_about_a_write(Engine engine)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        rig.FailOn("orders", Reset);
        Assert.Equal((ExecState.Failed, 0), await Count(rig.Run(Select)));
        // The write before it had its answer.
        rig.FailOn("SELECT", Reset);
        Assert.Equal((ExecState.Failed, 0), await Count(rig.Run(Insert + Of(engine).Between + Select)));

        static async Task<(ExecState, int)> Count(Task<(ExecState State, string[] Warnings)> run) => ((await run).State, (await run).Warnings.Length);
    }

    /// <summary>
    /// SqlClient closes a broken connection a moment later, on another thread. Until then its state reads open and it refuses each
    /// command: the tab was left in "transaction unknown" on it, and its next BEGIN failed (CI, 2026-12-24). The error says enough.
    /// </summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task An_error_that_says_the_connection_is_gone_ends_it_though_its_state_still_reads_open(Engine engine)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        rig.Provider.ConnectionGoneImpl = ex => ReferenceEquals(ex, Broken);
        var refused = 0;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.Connection == rig.Provider.Opened.First() && refused > 0) refused++;
            if (refused == 0 && !cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            if (refused == 0) { refused = 1; return Task.FromException<FakeResult>(Broken); }
            return cmd.Connection == rig.Provider.Opened.First() ? Task.FromException<FakeResult>(new InvalidOperationException("The connection's current state is open.")) : Task.FromResult(FakeResult.None);
        };
        Assert.Equal([Unknown], (await rig.Run(Insert)).Warnings); // told once
        Assert.Equal((TxState.None, null, 1), (rig.Session.TxState, rig.Session.Pinned, refused)); // and no command was sent on it again
        Assert.Equal(System.Data.ConnectionState.Closed, rig.Provider.Opened.First().State);
        Assert.Equal((ExecState.Done, 0), await Ended(rig.Run(Select)));
        Assert.Equal(2, rig.Provider.Opened.Count);

        static async Task<(ExecState, int)> Ended(Task<(ExecState State, string[] Warnings)> run) => ((await run).State, (await run).Warnings.Length);
    }

    static readonly Exception Broken = new FakeDbException("A transport-level error has occurred.");

    [Theory, MemberData(nameof(Engines))]
    public async Task A_write_the_server_refused_or_ended_itself_has_a_known_outcome(Engine engine)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        // An ordinary error on a connection that stays.
        rig.FailOn("orders", new ServerError("23505"), stays: true);
        Assert.Empty((await rig.Run(Insert)).Warnings);
        // A killed session: the server says so and rolls the statement back, then closes the connection.
        rig.FailOn("orders", new ServerError("57P01"));
        Assert.Empty((await rig.Run(Insert)).Warnings);
        // Class 08 is a proxy, or the server, saying that a connection failed: no answer to the statement.
        rig.FailOn("orders", new ServerError("08006"));
        Assert.Equal([Unknown], (await rig.Run(Insert)).Warnings);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task Code_the_text_does_not_show_is_said_to_be_that(Engine engine)
    {
        if (Of(engine).Hidden is not { } hidden) return;
        await using var rig = new Rig(Of(engine).Language, engine);
        rig.FailOn(hidden, Reset);
        Assert.Equal([ExecutionService.MayWriteOutcomeUnknown], (await rig.Run(hidden)).Warnings);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task Inside_a_transaction_only_a_commit_can_have_applied_the_write(Engine engine)
    {
        var spec = Of(engine);
        if (spec.Begin is not { } begin) return;
        await using var rig = new Rig(spec.Language, engine);

        rig.FailOn("orders", Reset);
        Assert.Contains(RolledBack, Assert.Single((await rig.Run(begin + spec.Between + Insert)).Warnings));

        rig.FailOn("COMMIT", Reset);
        var commit = await rig.Run(begin + spec.Between + Insert + spec.Between + "COMMIT");
        Assert.Contains(CommitUnknown, Assert.Single(commit.Warnings));

        // Rolled back in the text: the write after it stands on its own.
        rig.FailOn("orders (id) VALUES (1)", Reset);
        Assert.Equal([Unknown], (await rig.Run(begin + spec.Between + "ROLLBACK" + spec.Between + Insert)).Warnings);

        // DDL: part of the transaction, or (MySQL, TiDB, Oracle, CockroachDB) a commit of its own.
        rig.FailOn("notes", Reset);
        var ddl = await rig.Run(begin + spec.Between + Insert + spec.Between + Ddl);
        if (spec.DdlSays is { } says) Assert.Equal([Unknown, says], ddl.Warnings);
        else Assert.Contains(RolledBack, Assert.Single(ddl.Warnings));
    }

    [Fact]
    public async Task A_transaction_open_before_the_run_is_rolled_back_with_the_connection_and_its_lost_COMMIT_is_not_called_rolled_back()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        rig.FailOn("orders", Reset);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        var write = await rig.Run(Insert);
        Assert.Contains(RolledBack, Assert.Single(write.Warnings));

        rig.FailOn("COMMIT", Reset);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        var commit = await rig.Run("COMMIT");
        var said = Assert.Single(commit.Warnings);
        Assert.Contains(CommitUnknown, said);
        Assert.DoesNotContain(RolledBack, said);
        Assert.Null(rig.Session.Pinned);
    }

    /// <summary>The server could not say whether a transaction is open (MySQL with autocommit off, and no way to read it).</summary>
    [Fact]
    public async Task Where_nobody_knows_whether_a_transaction_is_open_neither_answer_is_claimed()
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql);
        async Task Unreadable()
        {
            await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
            rig.Session.TxState = TxState.Unknown;
        }
        await Unreadable();
        rig.FailOn("COMMIT", Reset);
        Assert.Contains(CommitUnknown, Assert.Single((await rig.Run("COMMIT")).Warnings));
        await Unreadable();
        rig.FailOn("orders", Reset);
        Assert.Equal([Unknown, SessionManager.TransactionGoneUnlessCommitted], (await rig.Run(Insert)).Warnings);
        await Unreadable();
        Assert.Equal([SessionManager.TransactionGoneUnlessCommitted], (await rig.Run(Select)).Warnings);
    }

    /// <summary>With autocommit off every statement may begin a transaction: the COMMIT's lost answer counts, and a cut write is not told as rolled back.</summary>
    [Theory]
    [InlineData(Engine.MySql, "SET autocommit=0;\n", ";\n")]
    [InlineData(Engine.TiDb, "SET @@session.autocommit = OFF;\n", ";\n")]
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON\nGO\n", "\nGO\n")]
    public async Task A_run_that_turns_autocommit_off_is_read_so(Engine engine, string off, string between)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        rig.FailOn("COMMIT", Reset);
        Assert.Contains(CommitUnknown, Assert.Single((await rig.Run(off + Insert + between + "COMMIT")).Warnings));
        rig.FailOn("orders", Reset);
        Assert.Equal([Unknown], (await rig.Run(off + Insert)).Warnings);
        if (engine == Engine.Mssql) return;
        // It was on already: turning it on again commits nothing (measured), so the transaction the run began went with the connection.
        rig.FailOn("autocommit", Reset);
        Assert.Contains(RolledBack, Assert.Single((await rig.Run("BEGIN" + between + Insert + between + "SET autocommit = 1")).Warnings));
    }

    /// <summary>Under the Tx button autocommit stays off for the whole run: after a typed COMMIT the next statement begins another transaction.</summary>
    [Fact]
    public async Task On_Oracle_a_typed_COMMIT_does_not_end_the_Tx_buttons_mode()
    {
        await using var rig = new Rig(new OracleLanguageService(), Engine.Oracle);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        rig.FailOn("notes", Reset);
        Assert.Contains(RolledBack, Assert.Single((await rig.Run(Insert + ";\nCOMMIT;\nUPDATE notes SET id = 2 WHERE id = 1")).Warnings));
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        var commits = 0;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText != "COMMIT" || ++commits < 2) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(Reset);
        };
        Assert.Contains(CommitUnknown, Assert.Single((await rig.Run(Insert + ";\nCOMMIT;\n" + Insert + ";\nCOMMIT")).Warnings));
    }

    /// <summary>
    /// SQL Server runs on after a batch that failed: XACT_ABORT or a deadlock may have ended the transaction, and a COMMIT
    /// after the failed statement may not have run.
    /// </summary>
    [Fact]
    public async Task After_a_batch_that_failed_nobody_knows_whether_its_transaction_is_open()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        void Fail(string first, string then) => rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText.Contains(then)) cmd.Fake.Break();
            return cmd.CommandText.Contains(then) ? Task.FromException<FakeResult>(Reset)
                : cmd.CommandText.Contains(first) ? Task.FromException<FakeResult>(new ServerError("23505")) : Task.FromResult(FakeResult.None);
        };
        Fail("notes", "orders");
        string[] either = [Unknown, SessionManager.TransactionGoneUnlessCommitted];
        Assert.Equal(either, (await rig.Run("SET XACT_ABORT ON; BEGIN TRAN; INSERT dbo.notes VALUES (1)\nGO\n" + Insert)).Warnings);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        Assert.Equal(either, (await rig.Run("INSERT dbo.notes VALUES (1)\nGO\n" + Insert)).Warnings);
        // The COMMIT of the failed batch may not have run: the second one may be the one that counts.
        Fail("notes", "SELECT 7");
        Assert.Contains(CommitUnknown, Assert.Single((await rig.Run("BEGIN TRAN; INSERT dbo.notes VALUES (1); COMMIT\nGO\nSELECT 7; COMMIT")).Warnings));
        // No transaction anywhere: a cut read claims nothing, a write stands on its own.
        Assert.Empty((await rig.Run("INSERT dbo.notes VALUES (1)\nGO\nSELECT 7")).Warnings);
    }

    /// <summary>Autocommit may be off since an earlier run (that is what the open transaction may come from): a second COMMIT counts too.</summary>
    [Theory]
    [InlineData(Engine.MySql, ";\n")]
    [InlineData(Engine.TiDb, ";\n")]
    [InlineData(Engine.Mssql, "\nGO\n")]
    public async Task A_run_that_starts_in_a_transaction_may_begin_another_after_its_COMMIT(Engine engine, string between)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        var commits = 0;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText.Trim() != "COMMIT" || ++commits < 2) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(Reset);
        };
        Assert.Contains(CommitUnknown, Assert.Single((await rig.Run(string.Join(between, Insert, "COMMIT", Insert, "COMMIT"))).Warnings));
        Assert.True(rig.Session.CommitOutcomeUnknown);
    }

    /// <summary>What a procedure did to the transaction is not known after it: it may have ended the open one, or left one open.</summary>
    [Fact]
    public async Task After_a_procedure_nobody_knows_whether_a_transaction_is_open()
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql);
        rig.FailOn("orders", Reset);
        string[] either = [Unknown, SessionManager.TransactionGoneUnlessCommitted];
        Assert.Equal(either, (await rig.Run("BEGIN;\nCALL p();\n" + Insert)).Warnings);
        rig.FailOn("COMMIT", Reset);
        Assert.Contains(CommitUnknown, Assert.Single((await rig.Run("CALL begin_work();\n" + Insert + ";\nCOMMIT")).Warnings));
        // Also without a BEGIN in the text: what p wrote may be in a transaction it left open, and the DDL may commit that.
        rig.FailOn("SELECT", Reset);
        Assert.Equal([SessionManager.TransactionGoneUnlessCommitted], (await rig.Run("CALL p();\n" + Select)).Warnings);
        rig.FailOn("notes", Reset);
        Assert.Equal(either, (await rig.Run("CALL p();\n" + Ddl)).Warnings);
        await using var tidb = new Rig(new TiDbLanguageService(), Engine.TiDb);
        tidb.FailOn("COMMIT", Reset);
        Assert.Contains(CommitUnknown, Assert.Single((await tidb.Run("BEGIN PESSIMISTIC;\n" + Insert + ";\nCOMMIT")).Warnings));
    }

    /// <summary>The COMMIT had its answer: "rolled back" after it would send the user to run the committed work again.</summary>
    [Theory]
    [InlineData(Engine.Pg)]
    [InlineData(Engine.MySql)]
    public async Task A_read_cut_after_the_runs_own_COMMIT_says_nothing_of_a_rollback(Engine engine)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        rig.FailOn("orders", Reset);
        Assert.Empty((await rig.Run("COMMIT;\n" + Select)).Warnings);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        rig.FailOn("ROLLBACK", Reset);
        Assert.Contains(RolledBack, Assert.Single((await rig.Run("ROLLBACK")).Warnings));
    }

    /// <summary>One T-SQL batch commits the transaction and then writes: both are in doubt.</summary>
    [Fact]
    public async Task A_write_after_the_COMMIT_in_the_same_batch_is_told_beside_it()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        rig.FailOn("orders", Reset);
        var told = (await rig.Run("COMMIT; UPDATE dbo.orders SET id = 1")).Warnings;
        Assert.Equal(2, told.Length);
        Assert.Contains(CommitUnknown, told[0]);
        Assert.Equal(Unknown, told[1]);
    }

    /// <summary>The error of a killed session does not say which statement of the batch was running.</summary>
    [Fact]
    public async Task A_session_killed_after_the_batchs_COMMIT_is_not_told_as_a_rollback()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        rig.FailOn("COMMIT", new ServerError("57P01"));
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        Assert.Equal([SessionManager.TransactionGoneUnlessCommitted], (await rig.Run("COMMIT; WAITFOR DELAY '00:10'")).Warnings);
        rig.FailOn("orders", new ServerError("57P01"));
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        Assert.Equal([SessionManager.TransactionGone], (await rig.Run(Insert)).Warnings);
    }

    /// <summary>A procedure may commit the open transaction itself, which its call does not show.</summary>
    [Fact]
    public async Task A_procedure_cut_in_an_open_transaction_may_have_committed_it()
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        rig.FailOn("CALL", Reset);
        Assert.Equal([ExecutionService.MayWriteOutcomeUnknown, SessionManager.TransactionGoneUnlessCommitted], (await rig.Run("CALL close_month()")).Warnings);
        // Also where the same batch writes: T-SQL sends both at once.
        await using var batch = new Rig(new TSqlLanguageService());
        await batch.Sessions.TxAsync(batch.Session.Id, "begin", CancellationToken.None);
        batch.FailOn("EXEC", Reset);
        Assert.Equal([Unknown, SessionManager.TransactionGoneUnlessCommitted], (await batch.Run("UPDATE dbo.orders SET id = 1; EXEC dbo.close_month")).Warnings);
    }

    [Fact]
    public async Task DDL_that_commits_the_open_transaction_is_not_told_as_a_rollback()
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql);
        rig.FailOn("notes", Reset);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        Assert.Equal([Unknown, ExecutionService.AlsoCommitsOutcomeUnknown], (await rig.Run(Ddl)).Warnings);
    }

    [Fact]
    public async Task After_a_typed_COMMIT_whose_answer_was_lost_the_Commit_button_does_not_report_success()
    {
        await using var rig = new Rig(new PgLanguageService(), Engine.Pg);
        rig.FailOn("COMMIT", Reset);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        await rig.Run("COMMIT");
        var refused = await Assert.ThrowsAsync<QuerithmException>(() => rig.Sessions.TxAsync(rig.Session.Id, "commit", CancellationToken.None));
        Assert.DoesNotContain("committed.", refused.Message);
    }

    /// <summary>The window's channel, not the server, failed: the error asks to run the query again, which would write twice.</summary>
    [Fact]
    public async Task A_write_whose_returned_rows_could_not_be_shown_says_it_may_have_been_applied()
    {
        await using var rig = new Rig(new PgLanguageService(), Engine.Pg, new NoReader());
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.Rows(("id", typeof(int))));
        Assert.Equal([Unknown], (await rig.Run(Insert + " RETURNING id")).Warnings);
        Assert.Empty((await rig.Run(Select)).Warnings);
        await rig.Sessions.TxAsync(rig.Session.Id, "begin", CancellationToken.None);
        Assert.Empty((await rig.Run(Insert + " RETURNING id")).Warnings); // it goes with the user's own COMMIT or ROLLBACK
        // A COMMIT before the rows ran on a server that is still there: it is not said to have been lost.
        await using var batch = new Rig(new TSqlLanguageService(), frames: new NoReader());
        batch.Provider.Handler = rig.Provider.Handler;
        await batch.Sessions.TxAsync(batch.Session.Id, "begin", CancellationToken.None);
        var cut = (await batch.Run("UPDATE orders SET id = 1; COMMIT; SELECT * FROM orders")).Warnings;
        Assert.Equal(Unknown, cut[0]);
        Assert.DoesNotContain(cut, w => w.Contains(CommitUnknown) || w.Contains(RolledBack));
        Assert.False(batch.Session.CommitOutcomeUnknown);
    }

    sealed class NoReader : IFrameSink
    {
        public ValueTask WriteFrameAsync(byte kind, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct) =>
            ValueTask.FromException(new DataPlaneUnavailableException());
    }

    [Fact]
    public async Task The_servers_own_doubt_is_told_on_a_working_connection_but_not_inside_a_transaction()
    {
        await using var rig = new Rig(new CockroachDbLanguageService(), Engine.CockroachDb);
        rig.Provider.OutcomeUnknownImpl = ex => ex is ServerError { SqlState: "40003" };
        rig.FailOn("orders", new ServerError("40003"), stays: true);
        Assert.Equal([Unknown], (await rig.Run(Insert)).Warnings);
        Assert.Empty((await rig.Run(Select)).Warnings);
        Assert.Empty((await rig.Run("BEGIN;\n" + Insert)).Warnings);
        rig.FailOn("COMMIT", new ServerError("40003"), stays: true);
        Assert.StartsWith("The server could not tell whether the COMMIT took effect", Assert.Single((await rig.Run("BEGIN;\n" + Insert + ";\nCOMMIT")).Warnings));
        // Each batch that failed so is told, not only the last.
        rig.FailOn("orders", new ServerError("40003"), stays: true);
        var both = await rig.Run(Insert + ";\n" + Insert);
        Assert.Equal([Unknown, Unknown], both.Warnings);
    }

    [Fact]
    public async Task A_cancel_the_server_never_acknowledged_leaves_the_write_unknown_and_one_it_did_does_not()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (!cmd.CommandText.Contains("orders")) return FakeResult.None;
            entered.TrySetResult();
            while (cmd.Fake.State == System.Data.ConnectionState.Open) await Task.Delay(10, CancellationToken.None); // no answer until the connection is closed under it
            throw new InvalidOperationException("The connection was closed.");
        };
        var stuck = rig.Start(Insert);
        await entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(stuck);
        var closed = await rig.End(stuck);
        Assert.Equal(ExecState.Cancelled, closed.State);
        Assert.Equal(2, closed.Warnings.Length); // that Querithm closed the connection, then what it means for the write
        Assert.StartsWith("The query did not stop within", closed.Warnings[0]);
        Assert.Equal(Unknown, closed.Warnings[1]);

        entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (!cmd.CommandText.Contains("orders")) return FakeResult.None;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return FakeResult.None;
        };
        var stopped = rig.Start(Insert);
        await entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(stopped);
        var known = await rig.End(stopped);
        Assert.Equal(ExecState.Cancelled, known.State);
        Assert.Empty(known.Warnings); // the server stopped the statement and rolled it back
    }

    [Fact]
    public async Task A_timeout_that_took_the_connection_leaves_the_write_unknown()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        rig.FailOn("orders", new OperationCanceledException());
        Assert.Equal((ExecState.Failed, 1), ((await rig.Run(Insert)) is var (s, w) ? s : default, w.Count(m => m == Unknown)));
        rig.FailOn("orders", new OperationCanceledException(), stays: true);
        Assert.Empty((await rig.Run(Insert)).Warnings);
    }

    [Fact]
    public async Task A_run_that_never_sent_its_statement_claims_nothing()
    {
        await using var rig = new Rig(new TSqlLanguageService());
        rig.Provider.OnOpen = _ => throw Reset;
        Assert.Equal(ExecState.Failed, (await rig.Run(Insert)) is var (state, warnings) && warnings.Length == 0 ? state : default);
    }

    /// <summary>
    /// The reading is precise only while the text settles which transaction is open. From the first thing on that does not
    /// (a branch with a COMMIT in it, a procedure, a nested BEGIN, GO n, …), nothing is told as rolled back and nothing is
    /// passed over. The first column names the finding of 2026-12-23 it comes from. Expected, in order: W and M the write (M:
    /// the text does not show whether it writes), C the commit is unknown, R rolled back, U rolled back unless committed.
    /// </summary>
    [Theory]
    [InlineData("3a", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; IF @@ERROR = 0 COMMIT ELSE ROLLBACK\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("3a", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; IF @@TRANCOUNT > 0 COMMIT\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("3a", Engine.Mssql, "none", "BEGIN TRY BEGIN TRAN; UPDATE dbo.notes SET id = 1; COMMIT END TRY BEGIN CATCH ROLLBACK END CATCH\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("1a", Engine.Mssql, "none", "BEGIN TRAN\nGO\nBEGIN TRAN; EXEC dbo.p; COMMIT\nGO\nUPDATE dbo.notes SET id = 1\nGO\nCOMMIT", "COMMIT", 2, "C")]
    [InlineData("1a", Engine.Mssql, "open", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; COMMIT\nGO\nCOMMIT", "COMMIT", 2, "C")]
    [InlineData("1b", Engine.Mssql, "none", "SET IMPLICIT_TRANSACTIONS ON; SET NOCOUNT ON; BEGIN TRAN; UPDATE dbo.notes SET id = 1; COMMIT\nGO\nCOMMIT", "COMMIT", 2, "C")]
    [InlineData("2", Engine.Oracle, "unknown", Insert, "orders", 1, "W U")]
    [InlineData("3b", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nCALL p();\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("3b", Engine.Mssql, "none", "BEGIN TRAN; INSERT dbo.notes VALUES (1); EXEC dbo.p\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("3c", Engine.Mssql, "open", "COMMIT\nGO\n" + Insert, "orders", 1, "W U")]
    [InlineData("3c", Engine.MySql, "open", "COMMIT;\n" + Insert, "orders", 1, "W")]
    [InlineData("4 RETURN", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; IF @@ROWCOUNT = 0 RETURN; COMMIT\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("4 BREAK", Engine.Mssql, "none", "WHILE 1 = 1 BEGIN BEGIN TRAN; DELETE TOP (5) dbo.notes; IF @@ROWCOUNT = 0 BREAK; COMMIT END\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("4 CONTINUE", Engine.Mssql, "none", "DECLARE @i int = 0; WHILE @i < 3 BEGIN SET @i += 1; BEGIN TRAN; UPDATE dbo.notes SET id = @i; IF @i = 1 CONTINUE; COMMIT END\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("4 GOTO", Engine.Mssql, "none", "GOTO work; failed: PRINT 'x'; RETURN; work: BEGIN TRAN; UPDATE dbo.notes SET id = 1; IF @@ERROR <> 0 GOTO failed; COMMIT\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("6", Engine.Oracle, "open", "INSERT INTO notes VALUES (1);\nBEGIN IF 1 = 2 THEN COMMIT; END IF; END;\n/\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("6", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nDELIMITER //\nBEGIN NOT ATOMIC IF 1 = 2 THEN COMMIT; END IF; END//\nDELIMITER ;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("7", Engine.MySql, "none", "CALL p();\nCOMMIT;\nINSERT INTO notes VALUES (1);\nCOMMIT", "COMMIT", 2, "C")]
    [InlineData("8", Engine.Mssql, "none", "IF @@TRANCOUNT > 0 COMMIT; BEGIN TRAN; DELETE TOP (5) dbo.orders\nGO 3", "orders", 2, "C W")]
    [InlineData("8", Engine.Mssql, "open", "COMMIT; BEGIN TRAN; DELETE TOP (5) dbo.orders\nGO 3\nSELECT 1", "orders", 3, "C W")]
    [InlineData("nit", Engine.CockroachDb, "none", "BEGIN;\nSAVEPOINT cockroach_restart;\nINSERT INTO notes VALUES (1);\nRELEASE SAVEPOINT cockroach_restart;\nCOMMIT", "COMMIT", 1, "")]
    // Found while turning the proof round: the same false reassurance through other statements.
    [InlineData("nested before the run", Engine.Mssql, "open", "COMMIT\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("CALL commits", Engine.Oracle, "open", "CALL close_month()", "CALL", 1, "M U")]
    [InlineData("chain begins", Engine.MySql, "none", "COMMIT AND CHAIN;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("completion_type", Engine.MySql, "none", "SET completion_type = 1;\nBEGIN;\nCOMMIT;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("MariaDB does not commit", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nLOAD INDEX INTO CACHE notes;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("autocommit_before_ddl", Engine.CockroachDb, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nCREATE TABLE more (id INT);\nSELECT id FROM orders", "orders", 1, "U")]
    // Found by the review of that change.
    [InlineData("implied, then a CALL", Engine.MySql, "open", "DELIMITER //\nSTART TRANSACTION; CALL p()//\nDELIMITER ;", "CALL", 1, "M A")]
    [InlineData("implied, then a CALL", Engine.MySql, "open", "DELIMITER //\nCREATE TABLE more (id INT); CALL p()//\nDELIMITER ;", "CALL", 1, "W A")]
    [InlineData("NOEXEC skips", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1\nGO\nIF @@ROWCOUNT <> 1 SET NOEXEC ON\nGO\nCOMMIT\nGO\nSET NOEXEC OFF\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("NOEXEC skips", Engine.Mssql, "none", "SET NOEXEC ON\nGO\nBEGIN TRAN\nGO\nSET NOEXEC OFF\nGO\nUPDATE dbo.notes SET id = 1\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("SHOWPLAN skips", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1\nGO\nSET SHOWPLAN_XML ON\nGO\nCOMMIT\nGO\nSET SHOWPLAN_XML OFF\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a trigger in TRY", Engine.Mssql, "none", "BEGIN TRAN; BEGIN TRY INSERT dbo.notes VALUES (1) END TRY BEGIN CATCH INSERT dbo.errors VALUES (1) END CATCH\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a quoted name", Engine.CockroachDb, "none", "BEGIN;\nSAVEPOINT \"cockroach_restart\";\nINSERT INTO notes VALUES (1);\nRELEASE SAVEPOINT \"cockroach_restart\";\nSELECT id FROM orders", "orders", 1, "")]
    // Found by its second review: what is no commit was read as one, and a lost COMMIT or a rollback was passed over.
    [InlineData("DROP of a private table", Engine.Oracle, "open", "INSERT INTO notes VALUES (1);\nDROP TABLE ora$ptt_work;\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("DROP of a private table", Engine.Oracle, "open", "INSERT INTO notes VALUES (1);\nDROP TABLE ora$ptt_work;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("CREATE of a private table that stays", Engine.Oracle, "open", "INSERT INTO notes VALUES (1);\nCREATE PRIVATE TEMPORARY TABLE ora$ptt_work (id NUMBER) ON COMMIT PRESERVE DEFINITION;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("DROP PREPARE", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nDROP PREPARE s;\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("DROP PREPARE", Engine.MySql, "open", "INSERT INTO notes VALUES (1);\nDROP PREPARE s;\nSELECT id FROM orders", "orders", 1, "R")]
    [InlineData("DROP STATS", Engine.TiDb, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nDROP STATS notes;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a commit in another sql_mode", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nSELECT 'a\\'; COMMIT; -- ';\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a commit in another sql_mode", Engine.MySql, "open", "SELECT 'a\\'; COMMIT; -- orders'", "orders", 1, "C")]
    [InlineData("a commit in another sql_mode, and a new transaction", Engine.MySql, "open", "SELECT 'a\\'; BEGIN; -- ';\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("a commit in another sql_mode, and a new transaction", Engine.MySql, "open", "SELECT 'a\\'; BEGIN; -- ';\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a commit in another sql_mode, and a new transaction", Engine.TiDb, "open", "SELECT 'a\\'; COMMIT AND CHAIN; -- ';\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("a rollback in another sql_mode", Engine.MySql, "open", "START TRANSACTION;\nSELECT 'a\\'; ROLLBACK; SELECT 1 -- ';\nINSERT INTO notes VALUES (3);\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a commit in another sql_mode, behind a DO", Engine.MySql, "open", "SELECT 'a\\'; DO 0; COMMIT; -- ';\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a commit in a block of another sql_mode", Engine.MySql, "open", "SELECT 'a\\'; BEGIN COMMIT; END; -- ';\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("tables unlocked in another sql_mode, which refuses what follows", Engine.MySql, "open", "SELECT 'a\\'; UNLOCK TABLES; it is'", "UNLOCK", 1, "U")]
    [InlineData("a commit behind an optimizer hint", Engine.MySql, "open", "SELECT /*+ BKA(`*/ ' `) */ 1; COMMIT; -- '`", "COMMIT", 1, "M U")]
    [InlineData("a write in another sql_mode", Engine.MySql, "none", "INSERT INTO notes VALUES (1);\nBEGIN;\nSELECT 'a\\'; DELETE FROM notes WHERE id = 1; -- ';\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("a commit of some TiDB servers", Engine.TiDb, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\n/*T![x] COMMIT */;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a skipped comment", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\n/*!50700 CREATE TABLE more (id INT) */;\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("a quoted capital", Engine.CockroachDb, "none", "BEGIN;\nSAVEPOINT \"COCKROACH_RESTART\";\nINSERT INTO notes VALUES (1);\nRELEASE SAVEPOINT \"COCKROACH_RESTART\";\nCOMMIT", "COMMIT", 1, "C")]
    [InlineData("PARSEONLY skips its batch", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1\nGO\nCOMMIT; SET PARSEONLY ON\nGO\nSET PARSEONLY OFF\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("PARSEONLY skips its batch", Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1\nGO\nCOMMIT; IF 1 = 1 BEGIN SET PARSEONLY ON END\nGO\nSET PARSEONLY OFF\nGO\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("force_savepoint_restart", Engine.CockroachDb, "none", "BEGIN;\nSAVEPOINT a;\nINSERT INTO notes VALUES (1);\nRELEASE SAVEPOINT a;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("SHOW COMMIT TIMESTAMP commits", Engine.CockroachDb, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nSHOW COMMIT TIMESTAMP", "SHOW", 1, "A")]
    [InlineData("a commit, then nothing certain", Engine.MySql, "open", "OPTIMIZE TABLE orders", "orders", 1, "A")]
    [InlineData("MariaDB does not commit", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nCACHE INDEX notes IN keys;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("SET DEFAULT ROLE commits", Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nSET DEFAULT ROLE NONE TO 'u'@'%';\nSELECT id FROM orders", "orders", 1, "")]
    [InlineData("SET DEFAULT ROLE does not on TiDB", Engine.TiDb, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nSET DEFAULT ROLE NONE TO 'u'@'%';\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("SAVEPOINT begins", Engine.Sqlite, "none", "SAVEPOINT a;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "orders", 1, "R")]
    [InlineData("RELEASE commits", Engine.Sqlite, "open", "INSERT INTO notes VALUES (1);\nRELEASE a;\nSELECT id FROM orders", "orders", 1, "U")]
    [InlineData("a prepared BEGIN", Engine.DuckDb, "none", "EXECUTE monthly;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "orders", 1, "U")]
    public async Task What_the_text_does_not_settle_is_neither_told_as_rolled_back_nor_passed_over(string finding, Engine engine, string before, string script, string cutAt, int nth, string expected)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        await rig.StartIn(before);
        rig.CutAt(cutAt, nth);
        Assert.Equal((finding, expected), (finding, Codes((await rig.Run(script)).Warnings)));
    }

    /// <summary>The other half: a script whose text settles it keeps the precise answer, so that the careful one stays worth reading.</summary>
    [Theory]
    [InlineData(Engine.Mssql, "none", "IF EXISTS (SELECT 1 FROM dbo.notes) UPDATE dbo.notes SET id = 1 ELSE INSERT dbo.notes VALUES (1)\nGO\nSELECT id FROM orders", "")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRAN; IF EXISTS (SELECT 1 FROM dbo.notes) UPDATE dbo.notes SET id = 1\nGO\nSELECT id FROM orders", "R")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRAN; WHILE @i < 9 BEGIN INSERT dbo.notes VALUES (@i); SET @i += 1; IF @i = 7 BREAK END\nGO\nSELECT id FROM orders", "R")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; COMMIT\nGO\nSELECT id FROM orders", "")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; COMMIT; BEGIN TRAN; UPDATE dbo.notes SET id = 2\nGO\nSELECT id FROM orders", "R")]
    [InlineData(Engine.Mssql, "none", "INSERT dbo.notes VALUES (1)\nGO 5\nSELECT id FROM orders", "")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRY INSERT dbo.notes VALUES (1) END TRY BEGIN CATCH INSERT dbo.errors VALUES (1) END CATCH\nGO\nSELECT id FROM orders", "")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRAN; BEGIN TRY SELECT 1 / 0 END TRY BEGIN CATCH INSERT dbo.errors VALUES (1) END CATCH\nGO\nSELECT id FROM orders", "R")]
    [InlineData(Engine.Mssql, "none", "BEGIN TRAN; UPDATE dbo.notes SET id = 1; IF @x IS NULL RETURN; UPDATE dbo.notes SET id = 2\nGO\nSELECT id FROM orders", "R")]
    [InlineData(Engine.Pg, "open", "DO $$ BEGIN DELETE FROM notes; END $$;\nSELECT id FROM orders", "R")]
    [InlineData(Engine.Pg, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nSAVEPOINT a;\nROLLBACK TO a;\nSELECT id FROM orders", "R")]
    [InlineData(Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES ('it\\'s; ok', \"a;b\");\nSELECT id FROM orders", "R")]
    [InlineData(Engine.MySql, "none", "INSERT INTO notes VALUES ('it\\'s; ok');\nINSERT INTO notes VALUES ('that\\'s; ok', 'it\\'s; too');\nSELECT id FROM orders", "")]
    [InlineData(Engine.MySql, "none", "BEGIN;\nUPDATE notes SET body = '<p>it\\'s &lt;b&gt; ok</p>' WHERE id = 1;\nSELECT id FROM orders", "R")]
    [InlineData(Engine.MySql, "none", "UPDATE notes SET body = '<p>it\\'s &lt;b&gt; ok</p>' WHERE id = 1;\nINSERT INTO notes VALUES (1, 'it\\'s :) a; b; c');\nSELECT id FROM orders", "")]
    [InlineData(Engine.TiDb, "none", "UPDATE notes SET body = '<p>it\\'s &lt;b&gt; ok</p>' WHERE id = 1;\nSELECT id FROM orders", "")]
    [InlineData(Engine.MySql, "none", "UPDATE notes SET body = 'It\\'s simple; use the form below; thanks' WHERE id = 1;\nBEGIN;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "R")]
    [InlineData(Engine.TiDb, "none", "CREATE TABLE a (id BIGINT NOT NULL, PRIMARY KEY (id) /*T![clustered_index] CLUSTERED */);\nBEGIN;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "R")]
    [InlineData(Engine.MySql, "none", "CREATE DATABASE a /*!40100 DEFAULT CHARACTER SET utf8mb4 */ /*!80016 DEFAULT ENCRYPTION='N' */;\nBEGIN;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "R")]
    [InlineData(Engine.TiDb, "none", "BEGIN;\nINSERT INTO notes VALUES ('it\\'s; ok');\n/*T! COMMIT */;\nSELECT id FROM orders", "")]
    [InlineData(Engine.MySql, "none", "SET autocommit = 1;\nBEGIN;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "R")]
    [InlineData(Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nCREATE OR REPLACE VIEW v AS SELECT 1;\nSELECT id FROM orders", "")]
    [InlineData(Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\n/*!50001 CREATE ALGORITHM=UNDEFINED */ /*!50013 DEFINER=`a`@`b` SQL SECURITY DEFINER */ /*!50001 VIEW `v` AS SELECT 1 */;\nSELECT id FROM orders", "")]
    [InlineData(Engine.MySql, "none", "BEGIN;\nINSERT INTO notes VALUES (1);\nCREATE SPATIAL INDEX place ON notes (at);\nSELECT id FROM orders", "")]
    [InlineData(Engine.MySql, "none", "/*!40101 SET NAMES utf8mb4 */;\n/*!80000 SET SESSION information_schema_stats_expiry = 0 */;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "")]
    [InlineData(Engine.Oracle, "none", "BEGIN close_month; COMMIT; END;\n/\nSELECT id FROM orders", "")]
    [InlineData(Engine.Oracle, "open", "INSERT INTO notes VALUES (1);\nCOMMIT;\nSELECT id FROM orders", "")]
    [InlineData(Engine.Oracle, "open", "COMMIT;\nINSERT INTO notes VALUES (1);\nSELECT id FROM orders", "R")]
    public async Task What_the_text_settles_keeps_its_plain_answer(Engine engine, string before, string script, string expected)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        await rig.StartIn(before);
        rig.CutAt("orders", 1);
        Assert.Equal(expected, Codes((await rig.Run(script)).Warnings));
    }

    /// <summary>The connection went after the last answer: what is told of the transaction is what the run left, not "rolled back" whatever it did.</summary>
    [Theory]
    [InlineData("open", "COMMIT", "")]
    [InlineData("none", "BEGIN;\nINSERT INTO notes VALUES (1)", "R")]
    [InlineData("open", "INSERT INTO notes VALUES (1)", "R")]
    [InlineData("none", "INSERT INTO notes VALUES (1)", "")]
    public async Task A_connection_lost_after_the_last_answer_is_told_by_what_the_run_did(string before, string script, string expected)
    {
        await using var rig = new Rig(new PgLanguageService(), Engine.Pg);
        await rig.StartIn(before);
        var left = script.Split(";\n").Length;
        rig.Provider.Handler = (cmd, _) =>
        {
            if ((cmd.CommandText.Contains("notes") || cmd.CommandText is "BEGIN" or "COMMIT") && --left == 0) cmd.Fake.Break();
            return Task.FromResult(FakeResult.None);
        };
        Assert.Equal(expected, Codes((await rig.Run(script)).Warnings));
    }

    /// <summary>The profile was saved while the transaction was open, so its connection is closed as soon as the COMMIT ends it: nothing was lost.</summary>
    [Theory]
    [InlineData(Engine.Mssql, "COMMIT")]
    [InlineData(Engine.Mssql, "EXEC dbo.p; COMMIT")]
    [InlineData(Engine.MySql, "COMMIT")]
    public async Task A_connection_the_pool_closes_after_the_transaction_ended_is_no_loss(Engine engine, string script)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        await rig.StartIn("open");
        var conn = rig.Session.Pinned!;
        rig.Sessions.ForgetPools(rig.Session.Profile.Id);
        rig.Sessions.TransactionEnded += _ => SpinWait.SpinUntil(() => !conn.IsOpen, Wait); // after the pool got it back: closed before the run looks again
        var (state, warnings) = await rig.Run(script);
        Assert.Equal((ExecState.Done, ""), (state, Codes(warnings)));
        Assert.False(conn.IsOpen);
    }

    /// <summary>The same, but the statement failed and the server ended the transaction with it (XACT_ABORT ON): the user is told that the work is gone, whoever closes the connection first.</summary>
    [Fact]
    public async Task A_rollback_by_the_server_is_told_also_when_the_pool_closes_the_connection()
    {
        await using var rig = new Rig(Of(Engine.Mssql).Language, Engine.Mssql);
        await rig.StartIn("open");
        var conn = rig.Session.Pinned!;
        rig.Sessions.ForgetPools(rig.Session.Profile.Id);
        rig.Sessions.TransactionEnded += _ => SpinWait.SpinUntil(() => !conn.IsOpen, Wait);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            cmd.Fake.TxDepth = 0;
            return Task.FromException<FakeResult>(new ServerError("22012"));
        };
        var (state, warnings) = await rig.Run("UPDATE dbo.notes SET id = 1; UPDATE orders SET id = 1 / 0");
        Assert.Equal(ExecState.Failed, state);
        Assert.Contains("its changes were rolled back", Assert.Single(warnings));
        Assert.False(conn.IsOpen);
    }

    /// <summary>The server cannot say whether a statement that commits by itself took effect (40003), and the connection stays: the work before it is in doubt.</summary>
    [Theory]
    [InlineData("CREATE TABLE more (id INT)", "W A")]
    [InlineData("ANALYZE more", "A")]
    public async Task The_servers_own_doubt_about_an_implied_commit_covers_the_work_before_it(string statement, string expected)
    {
        await using var rig = new Rig(new CockroachDbLanguageService(), Engine.CockroachDb);
        rig.Provider.OutcomeUnknownImpl = ex => ex is ServerError { SqlState: "40003" };
        rig.FailOn("more", new ServerError("40003"), stays: true);
        Assert.Equal(expected, Codes((await rig.Run("BEGIN;\n" + Insert + ";\n" + statement)).Warnings));
    }

    // ------------------------------------------------------------------ what only the catalog, or an earlier run, knows

    /// <summary>The cached metadata of two databases: each has a function of the user's and a table without transactions.</summary>
    sealed class Cached : ISchemaSource
    {
        static SchemaSnapshot Of(string database, string schema, string function, string table) => new()
        {
            ProfileId = "p", Database = database, Fks = [],
            Objects =
            [
                new SnapObject { Id = 1, Schema = schema, Name = "orders", Kind = ObjectKind.Table }, new SnapObject { Id = 2, Schema = schema, Name = "notes", Kind = ObjectKind.Table },
                new SnapObject { Id = 3, Schema = schema, Name = function, Kind = ObjectKind.Func },
                new SnapObject { Id = 4, Schema = schema, Name = table, Kind = ObjectKind.Table, NoRollbackEngine = "MyISAM" },
            ],
        };
        public string Schema { get; init; } = "db";
        public SchemaSnapshot? Get(string? profileId, string? database) => database switch { "db" => Of("db", Schema, "next_no", "log_lines"), "other" => Of("other", "other", "far", "far_lines"), _ => null };
        public IReadOnlyList<string> Databases(string? profileId) => ["db", "other"];
    }

    /// <summary>A MyISAM table has no transactions: its rows stay when the transaction they were written in is rolled back, which "rolled back by the server" alone denied.</summary>
    [Theory]
    [InlineData("none", "BEGIN;\nINSERT INTO log_lines VALUES (1);\nSELECT id FROM orders", "orders", "R log_lines")]
    [InlineData("none", "BEGIN;\nINSERT INTO log_lines VALUES (1)", "log_lines", "R log_lines")]
    [InlineData("open", "INSERT INTO `db`.`log_lines` VALUES (1);\nSELECT id FROM orders", "orders", "R log_lines")]
    [InlineData("unknown", "REPLACE LOG_LINES VALUES (1);\nSELECT id FROM orders", "orders", "U log_lines")]
    [InlineData("open", "INSERT INTO other.far_lines SELECT 1;\nLOAD DATA INFILE 'x' INTO TABLE log_lines;\nSELECT id FROM orders", "orders", "R far_lines log_lines")]
    [InlineData("open", "UPDATE notes n JOIN log_lines l ON l.id = n.id SET l.a = 1;\nSELECT id FROM orders", "orders", "R log_lines")]
    [InlineData("open", "DELETE LOW_PRIORITY FROM log_lines WHERE id = 1;\nSELECT id FROM orders", "orders", "R log_lines")]
    [InlineData("open", "USE other;\nINSERT INTO far_lines VALUES (1);\nSELECT id FROM orders", "orders", "R")] // the fake stays in db: not known
    // Nothing was in a transaction, or a COMMIT kept it all: nothing to say.
    [InlineData("none", "INSERT INTO log_lines VALUES (1);\nSELECT id FROM orders", "orders", "")]
    [InlineData("none", "INSERT INTO log_lines VALUES (1)", "log_lines", "W")]
    [InlineData("none", "BEGIN;\nINSERT INTO log_lines VALUES (1);\nCOMMIT;\nSELECT id FROM orders", "orders", "")]
    // It is only read, or the table has transactions.
    [InlineData("none", "BEGIN;\nINSERT INTO notes SELECT * FROM log_lines;\nSELECT id FROM orders", "orders", "R")]
    [InlineData("none", "BEGIN;\nDELETE FROM notes WHERE id IN (SELECT id FROM log_lines);\nSELECT id FROM orders", "orders", "R")]
    public async Task Rows_of_a_table_without_transactions_are_not_told_as_rolled_back(string before, string script, string cutAt, string expected)
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql, schema: new Cached());
        await rig.StartIn(before);
        rig.CutAt(cutAt, 1);
        var (_, warnings) = await rig.Run(script);
        var said = Codes(warnings.Take(expected.Contains("lines") ? warnings.Length - 1 : warnings.Length));
        if (expected.Contains("lines")) expected = expected[..expected.IndexOf(' ')] + "|" + ExecutionService.NotRolledBack(expected.Split(' ')[1..].Select(t => $"{t} (MyISAM)"));
        Assert.Equal(expected, expected.Contains('|') ? $"{said}|{warnings[^1]}" : said);
    }

    /// <summary>The server stopped the UPDATE and said so: the rows it had changed by then are back, except in a table without transactions.</summary>
    [Theory]
    [InlineData("UPDATE log_lines SET a = 1", true)]
    [InlineData("UPDATE notes SET a = 1", false)]
    [InlineData("SELECT * FROM log_lines", false)]
    public async Task A_cancel_the_server_acknowledged_names_the_tables_whose_rows_stay(string sql, bool stay)
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql, schema: new Cached());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText != sql) return FakeResult.None;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return FakeResult.None;
        };
        var id = rig.Start(sql);
        await entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(id);
        var (state, warnings) = await rig.End(id);
        Assert.Equal(ExecState.Cancelled, state);
        Assert.Equal(stay ? [ExecutionService.NotRolledBack(["log_lines (MyISAM)"])] : [], warnings);
    }

    /// <summary>A function of the user's may write, and no text shows it: the cached metadata knows at least that it is one.</summary>
    [Theory]
    [InlineData(Engine.Pg, "SELECT next_no() FROM orders", "M")]
    [InlineData(Engine.Pg, "SELECT public.\"next_no\"(1), orders.* FROM orders", "M")]
    [InlineData(Engine.Pg, "WITH a AS (SELECT Next_No() FROM orders) SELECT * FROM a", "M")]
    [InlineData(Engine.Pg, "EXPLAIN ANALYZE SELECT next_no() FROM orders", "M")]
    [InlineData(Engine.Pg, "EXPLAIN SELECT next_no() FROM orders", "")]
    [InlineData(Engine.Pg, "SELECT count(*), \"NEXT_NO \"(1) FROM orders", "")]
    [InlineData(Engine.Pg, "SELECT audit.next_no() FROM orders", "")]
    [InlineData(Engine.CockroachDb, "SELECT next_no() FROM orders", "M")]
    [InlineData(Engine.MySql, "SELECT next_no() FROM orders", "M")]
    [InlineData(Engine.MySql, "SELECT `other`.`far`(id) FROM orders", "M")]
    [InlineData(Engine.MySql, "SET @a = (SELECT NEXT_NO() FROM orders)", "M")]
    [InlineData(Engine.MySql, "SELECT now(), next_no FROM orders", "")]
    [InlineData(Engine.MySql, "EXPLAIN SELECT next_no() FROM orders", "")]
    // Its functions cannot write.
    [InlineData(Engine.Mssql, "SELECT dbo.next_no() FROM orders", "")]
    public async Task A_query_that_calls_a_function_of_the_users_says_that_it_may_have_written(Engine engine, string sql, string expected)
    {
        var schema = new Cached { Schema = engine switch { Engine.MySql => "db", Engine.Mssql => "dbo", _ => "public" } };
        await using var rig = new Rig(Of(engine).Language, engine, schema: schema);
        rig.CutAt("orders", 1);
        Assert.Equal(expected, Codes((await rig.Run(sql)).Warnings));
        // In a transaction it goes with it: a function can neither commit nor roll back.
        if (Of(engine).Begin is not { } begin || expected != "M") return;
        rig.CutAt("SELECT 7", 1);
        Assert.Equal("R", Codes((await rig.Run(string.Join(Of(engine).Between, begin, sql, "SELECT 7"))).Warnings));
    }

    /// <summary>Autocommit was turned off by an earlier run, and a COMMIT ended what that began: nothing is open when the next run starts, and its first statement begins a transaction.</summary>
    [Theory]
    [InlineData(Engine.MySql, "SET autocommit = 0", ";\n")]
    [InlineData(Engine.TiDb, "SET autocommit = 0", ";\n")]
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON", "\nGO\n")]
    public async Task A_run_after_one_that_turned_autocommit_off_is_read_so(Engine engine, string off, string between)
    {
        await using var rig = new Rig(Of(engine).Language, engine);
        rig.Provider.Moved = (sql, _) => sql.Contains(off, StringComparison.Ordinal) ? new TableMoves([], Implicit: true) : TableMoves.None;
        string[] scripts = [Insert.Replace("orders", "notes") + between + Select, Insert.Replace("orders", "notes") + between + "COMMIT"];
        foreach (var (script, cutAt, told) in new[] { (scripts[0], "orders", "U"), (scripts[1], "COMMIT", "C") })
        {
            rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.None);
            Assert.Equal(ExecState.Done, (await rig.Run(off)).State);
            Assert.Equal(TxState.None, rig.Session.TxState);
            rig.CutAt(cutAt, 1);
            Assert.Equal(told, Codes((await rig.Run(script)).Warnings));
        }
    }

    /// <summary>No text turned it off: the server has it so. A run that leaves a transaction open that it did not begin tells it to the next one on the connection.</summary>
    [Fact]
    public async Task A_server_that_has_autocommit_off_by_itself_is_noticed_by_the_first_run()
    {
        await using var rig = new Rig(new MySqlLanguageService(), Engine.MySql);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText.Contains("notes")) cmd.Fake.TxDepth = 1;
            return Task.FromResult(FakeResult.None);
        };
        await rig.Run("INSERT INTO notes VALUES (1)");
        Assert.Equal(TxState.Open, rig.Session.TxState);
        await rig.Run("COMMIT");
        Assert.Equal(TxState.None, rig.Session.TxState);
        rig.CutAt("orders", 1);
        Assert.Equal("U", Codes((await rig.Run("INSERT INTO notes VALUES (1);\n" + Select)).Warnings));
        // One that began it with a BEGIN says nothing of the server.
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText == "BEGIN") cmd.Fake.TxDepth = 1;
            return Task.FromResult(FakeResult.None);
        };
        await rig.Run("BEGIN");
        Assert.False(rig.Session.Pinned!.OpensTransactions);
    }

    /// <summary>The error of a killed session speaks of one statement: what stands before it in the batch was saved by itself.</summary>
    [Theory]
    [InlineData("INSERT dbo.notes VALUES (1); UPDATE dbo.orders SET id = 1", "P")]
    [InlineData("INSERT dbo.notes VALUES (1); WAITFOR DELAY '00:10'; SELECT id FROM orders", "P")]
    [InlineData("WHILE 1 = 1 DELETE TOP (5) dbo.orders", "P")]
    [InlineData("BEGIN TRAN; INSERT dbo.notes VALUES (1); COMMIT; SELECT id FROM orders", "P U")] // cut before its COMMIT or after it
    [InlineData("EXEC dbo.clear_orders", "P")]
    [InlineData("UPDATE dbo.orders SET id = 1", "")]
    [InlineData("SELECT 1; UPDATE dbo.orders SET id = 1", "")]
    [InlineData("INSERT #t VALUES (1); UPDATE dbo.orders SET id = 1", "")]
    [InlineData("INSERT dbo.notes VALUES (1)\nGO\nUPDATE dbo.orders SET id = 1", "")] // it had its answer
    [InlineData("BEGIN TRAN; INSERT dbo.notes VALUES (1); UPDATE dbo.orders SET id = 1", "R")]
    public async Task A_killed_session_does_not_hide_what_its_batch_had_done_by_then(string script, string expected)
    {
        await using var rig = new Rig(new TSqlLanguageService());
        rig.FailOn("orders", new ServerError("57P01"));
        Assert.Equal(expected, Codes((await rig.Run(script)).Warnings));
    }

    /// <summary>The driver cannot read a value of the row that a write returned: the write is done, and only the driver's error was shown.</summary>
    [Theory]
    [InlineData("INSERT INTO orders (id) VALUES (1) RETURNING at", "W")]
    [InlineData("SELECT at FROM orders", "")]
    public async Task A_returned_row_the_driver_cannot_read_leaves_the_write_named(string sql, string expected)
    {
        await using var rig = new Rig(new PgLanguageService(), Engine.Pg);
        rig.Provider.Handler = (cmd, _) => Task.FromResult(!cmd.CommandText.Contains("orders") ? FakeResult.None
            : FakeResult.Rows(("at", typeof(DateTime))) with { FailAfterTables = new InvalidCastException("Year is out of range.") });
        var (state, warnings) = await rig.Run(sql);
        Assert.Equal((ExecState.Failed, expected), (state, Codes(warnings)));
        // Before the server's answer it is no row: a parameter the driver cannot send, for one.
        rig.FailOn("orders", new InvalidCastException("A parameter cannot be sent."), stays: true);
        Assert.Empty((await rig.Run(sql)).Warnings);
        // The server's own error after the rows is an answer.
        rig.Provider.Handler = (cmd, _) => Task.FromResult(!cmd.CommandText.Contains("orders") ? FakeResult.None
            : FakeResult.Rows(("at", typeof(DateTime))) with { FailAfterTables = new ServerError("23505") });
        Assert.Empty((await rig.Run(sql)).Warnings);
    }

    /// <summary>The answer was faster than the cancel: the run is Cancelled, and what the statement did is named, in a transaction as well.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_write_answered_while_a_cancel_arrives_says_that_it_may_have_been_done(Engine engine)
    {
        var spec = Of(engine);
        await using var rig = new Rig(spec.Language, engine);
        async Task<string> Told(string sql)
        {
            var (entered, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            rig.Provider.Handler = async (cmd, _) =>
            {
                if (cmd.CommandText.Trim() != sql) return FakeResult.None;
                entered.TrySetResult();
                await go.Task;
                return FakeResult.None;
            };
            var id = rig.Start(sql);
            await entered.Task.WaitAsync(Wait);
            rig.Executions.Cancel(id);
            go.SetResult();
            var (state, warnings) = await rig.End(id);
            Assert.Equal(ExecState.Cancelled, state);
            return string.Join('|', warnings);
        }
        Assert.Equal(ExecutionService.WriteAnsweredCancel, await Told(Insert));
        Assert.Equal("", await Told(Select));
        if (spec.Hidden is { } hidden) Assert.Equal(ExecutionService.MayWriteAnsweredCancel, await Told(hidden));
        if (spec.Begin == null) return;
        await rig.StartIn("open");
        Assert.Equal(ExecutionService.WriteAnsweredCancel, await Told(Insert)); // it waits for the user's COMMIT
        Assert.Equal(TxState.Open, rig.Session.TxState);
    }

    /// <summary>
    /// An engine that says itself what became of a statement (<see cref="ProviderMessage.SaysOutcome"/>, Cassandra) gets no guess beside it. What it
    /// said is told although the run is past the server messages it keeps, whether the statement was answered or cut.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task What_the_engine_said_of_a_cancelled_write_is_told_once_and_after_a_flood_too(bool answered, bool flood)
    {
        const string said = "The write may still be applied.";
        await using var rig = new Rig(new TSqlLanguageService());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText.Trim() != Insert) return FakeResult.None;
            for (var i = 0; flood && i < MessageBatcher.MaxMessages + 5; i++) rig.Provider.Emit!(new ProviderMessage(Severity.Info, "n"));
            entered.TrySetResult();
            try { await Task.Delay(Wait, ct); } catch (OperationCanceledException) when (answered) { }
            finally { rig.Provider.Emit!(new ProviderMessage(Severity.Warning, said, SaysOutcome: true)); }
            return FakeResult.None;
        };
        var id = rig.Start(Insert);
        await entered.Task.WaitAsync(Wait);
        rig.Executions.Cancel(id);
        var (state, warnings) = await rig.End(id);
        Assert.Equal(ExecState.Cancelled, state);
        Assert.Equal(flood ? [said, "5 more server messages were not shown: a run keeps the first 20,000."] : [said], warnings);
    }

    /// <summary>What the engine said of one statement says nothing of the next, and is one of many messages where the run went on after it or ended by itself.</summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task What_the_engine_said_of_one_statement_does_not_count_for_the_next(bool flood, bool cancel, bool another)
    {
        await using var rig = new Rig(new TSqlLanguageService());
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, _) =>
        {
            var id = await started.Task.WaitAsync(Wait, CancellationToken.None);
            if (cmd.CommandText.Trim() == Insert && cancel) rig.Executions.Cancel(id);
            if (!cmd.CommandText.Contains("UPDATE orders", StringComparison.Ordinal)) return FakeResult.None;
            for (var i = 0; flood && i < MessageBatcher.MaxMessages; i++) rig.Provider.Emit!(new ProviderMessage(Severity.Info, "n"));
            rig.Provider.Emit!(new ProviderMessage(Severity.Warning, "Not applied.", SaysOutcome: true));
            return FakeResult.None;
        };
        var run = rig.Start("UPDATE orders SET total = 1" + (another ? $"\nGO\n{Insert}" : ""));
        started.SetResult(run);
        var (state, warnings) = await rig.End(run);
        Assert.Equal(cancel ? ExecState.Cancelled : ExecState.Done, state);
        string[] own = cancel ? [ExecutionService.WriteAnsweredCancel] : [];
        Assert.Equal(flood ? [.. own, "1 more server messages were not shown: a run keeps the first 20,000."] : ["Not applied.", .. own], warnings);
    }

    /// <summary>A live trace keeps the tab on one connection with nothing open: its loss after the last answer took the temporary tables without a word.</summary>
    [Theory]
    [InlineData("", ExecState.Done)]
    [InlineData("SELECT id FROM notes", ExecState.Failed)]
    public async Task A_tab_with_a_live_trace_says_that_its_connection_was_lost(string failing, ExecState expected)
    {
        await using var rig = new Rig(new TSqlLanguageService());
        var (conn, _) = await rig.Sessions.AcquireAsync(rig.Session, null, CancellationToken.None);
        rig.Sessions.Pin(rig.Session, conn);
        rig.Session.TracePinned = true;
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText != Select && cmd.CommandText != failing) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            return cmd.CommandText == failing ? Task.FromException<FakeResult>(Reset) : Task.FromResult(FakeResult.None);
        };
        var (state, warnings) = await rig.Run(failing.Length > 0 ? failing : Select);
        Assert.Equal((expected, failing.Length > 0 ? "" : ExecutionService.KeptConnectionLost), (state, string.Join('|', warnings))); // an error says it itself
        Assert.Null(rig.Session.Pinned);
    }

    /// <summary>The sentences as letters, in the order they were told; one that is none of them is given as it is.</summary>
    static string Codes(IEnumerable<string> warnings) => string.Join(' ', warnings.Select(w => w switch
    {
        ExecutionService.WriteOutcomeUnknown => "W",
        ExecutionService.MayWriteOutcomeUnknown => "M",
        ExecutionService.AlsoCommitsOutcomeUnknown => "A",
        ExecutionService.BatchEndedPartway => "P",
        SessionManager.TransactionGone => "R",
        SessionManager.TransactionGoneUnlessCommitted => "U",
        _ => w.Contains(CommitUnknown) ? "C" : w,
    }));

    // ------------------------------------------------------------------ what each dialect reads

    /// <summary>A run that waits is told that the transaction it was sent into is lost only where this run's text may leave one open.</summary>
    [Theory]
    [InlineData(Engine.MySql, "BEGIN; UPDATE t SET a = 1; COMMIT; SELECT 'it\\'s &lt;b&gt; ok'", false)]
    [InlineData(Engine.MySql, "BEGIN; UPDATE t SET a = 1; COMMIT; SELECT 'a\\'; BEGIN; -- '", true)]
    public void Data_with_an_escaped_quote_leaves_no_transaction_open(Engine engine, string batch, bool open)
    {
        var effect = new BatchEffect(inTransaction: false);
        Of(engine).Language.ReadEffect(batch, effect);
        Assert.Equal(open, effect.EndsInTransaction);
    }

    /// <summary>"What this run wrote to log was not rolled back" is said as a fact, so only where the script's own reading writes to it.</summary>
    [Fact]
    public void Rows_that_only_another_sql_mode_writes_are_not_told_as_kept()
    {
        var effect = new BatchEffect(inTransaction: false) { Catalog = new CatalogNames((_, _) => false, (_, table) => $"{table} (MyISAM)") };
        Of(Engine.MySql).Language.ReadEffect("BEGIN; SELECT 'a\\'; INSERT INTO log VALUES (1); -- '", effect);
        Assert.Equal((WriteEffect.Possible, 0, 0), (effect.Lasting, effect.KeptRows.Count, effect.KeptRowsHere.Count));
    }

    [Fact]
    public void More_versions_than_are_read_may_hide_a_write()
    {
        var gates = string.Concat(Enumerable.Range(0, 17).Select(i => $"/*!{50701 + i} + 1 */ "));
        Assert.Equal(WriteEffect.Possible, Lasting(Engine.MySql, $"SELECT 1 {gates}"));
        Assert.Equal(WriteEffect.None, Lasting(Engine.TiDb, $"SELECT 1 {gates}")); // it runs them all
    }

    static WriteEffect Lasting(Engine engine, string batch)
    {
        var effect = new BatchEffect(inTransaction: false);
        Of(engine).Language.ReadEffect(batch, effect);
        return effect.Lasting;
    }

    [Theory]
    // SQL Server: many statements in one batch.
    [InlineData(Engine.Mssql, "SELECT id INTO dbo.copy FROM dbo.t", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "SELECT id INTO #copy FROM dbo.t", WriteEffect.None)]
    [InlineData(Engine.Mssql, "DECLARE @t TABLE (id int); INSERT @t VALUES (1); INSERT #x VALUES (1); SELECT * FROM @t", WriteEffect.None)]
    [InlineData(Engine.Mssql, "DELETE #x OUTPUT deleted.id INTO dbo.log", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "INSERT #x EXEC dbo.p", WriteEffect.Possible)]
    [InlineData(Engine.Mssql, "INSERT INTO #t SELECT id FROM (DELETE FROM dbo.orders OUTPUT deleted.id) AS d", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "INSERT INTO #t SELECT id FROM (DELETE FROM #u OUTPUT deleted.id) AS d", WriteEffect.None)]
    [InlineData(Engine.Mssql, "UPDATE x SET a = 1 FROM #t AS x JOIN dbo.t AS y ON x.id = y.id", WriteEffect.None)]
    [InlineData(Engine.Mssql, "UPDATE y SET a = 1 FROM #t AS x JOIN dbo.t AS y ON x.id = y.id", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON; UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON; UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON; BEGIN TRAN; UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)] // two levels: not counted
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON; IF 1 = 1 UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "DROP TABLE #a, #b", WriteEffect.None)]
    [InlineData(Engine.Mssql, "DROP TABLE #a, dbo.b", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "GRANT SELECT ON dbo.t TO u", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "CREATE PROCEDURE dbo.p AS SELECT 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF 1 = 1 BEGIN UPDATE dbo.t SET a = 1 END ELSE SELECT 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "MERGE dbo.t AS t USING dbo.s AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET a = 1;", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; UPDATE dbo.t SET a = 1", WriteEffect.None)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; BEGIN TRAN; UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; UPDATE dbo.t SET a = 1; ROLLBACK", WriteEffect.None)]
    [InlineData(Engine.Mssql, "BEGIN TRY BEGIN TRAN; UPDATE dbo.t SET a = 1; END TRY BEGIN CATCH ROLLBACK; THROW; END CATCH; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF @@TRANCOUNT = 0 BEGIN TRAN; UPDATE dbo.t SET a = 1; IF @@TRANCOUNT > 0 COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF 1 = 1 BEGIN BEGIN TRAN; UPDATE dbo.t SET a = 1 END", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF @@TRANCOUNT = 0 BEGIN BEGIN TRAN; UPDATE dbo.t SET a = 1 END IF @@TRANCOUNT > 0 COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF 1 = 1 BEGIN TRAN; BEGIN TRAN; UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; UPDATE #t SET a = 1; IF @@ERROR <> 0 ROLLBACK; UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; IF @@ERROR <> 0 ROLLBACK ELSE UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRY BEGIN TRAN; SELECT 1; END TRY BEGIN CATCH ROLLBACK; INSERT dbo.log VALUES (1); END CATCH", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; WHILE @i < 9 BEGIN IF @i % 3 = 0 BEGIN COMMIT; BEGIN TRAN END; INSERT dbo.t VALUES (@i); SET @i += 1 END", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "WHILE 1 = 1 BEGIN IF @@TRANCOUNT > 0 COMMIT; BEGIN TRAN; DELETE TOP (5) dbo.t END", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; UPDATE dbo.t SET a = 1; IF @@ERROR = 0 GOTO ok; ROLLBACK; RETURN; ok: COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "again: IF @@TRANCOUNT > 0 COMMIT; BEGIN TRAN; DELETE TOP (5) dbo.t; IF @@ROWCOUNT > 0 GOTO again", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "SET IMPLICIT_TRANSACTIONS ON; UPDATE #t SET a = 1; COMMIT; PRINT 'done'; SET IMPLICIT_TRANSACTIONS OFF; UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; EXEC dbo.p; UPDATE dbo.t SET a = 1", WriteEffect.Write)] // p may have committed
    [InlineData(Engine.Mssql, "UPDATE x SET a = 1 FROM (SELECT id FROM #t AS x) AS d JOIN dbo.t AS x ON x.id = d.id", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN t1; ROLLBACK TRAN t1; UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; SAVE TRAN s; ROLLBACK TRAN s; UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF 1 = 1 SET IMPLICIT_TRANSACTIONS ON; UPDATE dbo.t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "IF 1 = 1 SET IMPLICIT_TRANSACTIONS ON; UPDATE dbo.t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "WHILE 1 = 1 BEGIN BEGIN TRAN; DELETE TOP (10) dbo.t; COMMIT END", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "WAITFOR (RECEIVE * FROM dbo.q), TIMEOUT 100", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "SET NOCOUNT ON; PRINT 'DELETE FROM t'; WAITFOR DELAY '00:00:01'", WriteEffect.None)]
    [InlineData(Engine.Mssql, "SELECT 1 -- UPDATE t SET a = 1", WriteEffect.None)]
    [InlineData(Engine.Mssql, "FROBNICATE dbo.t WITH (x)", WriteEffect.Possible)]
    // PostgreSQL
    [InlineData(Engine.Pg, "WITH gone AS (DELETE FROM t RETURNING *) SELECT * FROM gone", WriteEffect.Write)]
    [InlineData(Engine.Pg, "(WITH gone AS (DELETE FROM t RETURNING *) SELECT * FROM gone)", WriteEffect.Write)]
    [InlineData(Engine.Pg, "WITH a AS (SELECT 1) INSERT INTO t SELECT * FROM a", WriteEffect.Write)]
    [InlineData(Engine.Pg, "WITH a AS (SELECT 1) SELECT * FROM a FOR UPDATE", WriteEffect.None)]
    [InlineData(Engine.Pg, "SELECT * FROM t FOR UPDATE", WriteEffect.None)]
    [InlineData(Engine.Pg, "SELECT 'INSERT', \"delete\" FROM t", WriteEffect.None)]
    [InlineData(Engine.Pg, "SELECT * INTO copy FROM t", WriteEffect.Write)]
    [InlineData(Engine.Pg, "SELECT * INTO TEMP copy FROM t", WriteEffect.None)]
    [InlineData(Engine.Pg, "CREATE TEMP TABLE x (id int)", WriteEffect.None)]
    [InlineData(Engine.Pg, "CREATE MATERIALIZED VIEW v AS SELECT 1", WriteEffect.Write)]
    [InlineData(Engine.Pg, "EXPLAIN ANALYZE DELETE FROM t", WriteEffect.Write)]
    [InlineData(Engine.Pg, "EXPLAIN DELETE FROM t", WriteEffect.None)]
    [InlineData(Engine.Pg, "COPY t FROM STDIN", WriteEffect.Write)]
    [InlineData(Engine.Pg, "COPY (SELECT * FROM t) TO STDOUT", WriteEffect.None)]
    [InlineData(Engine.Pg, "COPY (DELETE FROM t WHERE a = 1 RETURNING *) TO '/srv/gone.csv'", WriteEffect.Write)]
    [InlineData(Engine.Pg, "COPY t (a, b) FROM STDIN", WriteEffect.Write)]
    [InlineData(Engine.Pg, "COPY t (a, b) TO STDOUT", WriteEffect.None)]
    [InlineData(Engine.Pg, "SELECT * FROM f() AS (update int)", WriteEffect.None)]
    [InlineData(Engine.Pg, "DO $$ BEGIN DELETE FROM t; END $$", WriteEffect.Possible)]
    [InlineData(Engine.Pg, "CREATE FUNCTION f() RETURNS int BEGIN ATOMIC SELECT 1; END", WriteEffect.Write)]
    [InlineData(Engine.Pg, "BEGIN; CREATE FUNCTION f() RETURNS int BEGIN ATOMIC SELECT 1; END; ROLLBACK", WriteEffect.None)]
    [InlineData(Engine.Pg, "COMMIT PREPARED 'x'", WriteEffect.Write)]
    [InlineData(Engine.Pg, "VACUUM t", WriteEffect.None)]
    // CockroachDB
    [InlineData(Engine.CockroachDb, "SELECT * FROM [INSERT INTO t VALUES (1) RETURNING id]", WriteEffect.Write)]
    [InlineData(Engine.CockroachDb, "SELECT ARRAY[update, set] FROM t", WriteEffect.None)]
    [InlineData(Engine.CockroachDb, "UPSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.CockroachDb, "EXPLAIN ANALYZE (DEBUG) UPDATE t SET a = 1 WHERE b = 2", WriteEffect.Write)]
    [InlineData(Engine.CockroachDb, "SET CLUSTER SETTING sql.defaults.x = 1", WriteEffect.Write)]
    // MySQL / MariaDB
    [InlineData(Engine.MySql, "REPLACE INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "WITH a AS (SELECT 1) UPDATE t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SELECT REPLACE(a, 'x', 'y') FROM t", WriteEffect.None)]
    [InlineData(Engine.MySql, "(SELECT 1) UNION (SELECT 2)", WriteEffect.None)]
    [InlineData(Engine.MySql, "CREATE TEMPORARY TABLE x (id INT)", WriteEffect.None)]
    [InlineData(Engine.MySql, "EXPLAIN ANALYZE SELECT 1", WriteEffect.None)]
    [InlineData(Engine.MySql, "ANALYZE FORMAT=JSON DELETE FROM t WHERE a = 1", WriteEffect.Write)]
    [InlineData(Engine.MySql, "ANALYZE TABLE t", WriteEffect.None)]
    [InlineData(Engine.MySql, "ANALYZE LOCAL TABLE t", WriteEffect.None)]
    [InlineData(Engine.MySql, "BEGIN NOT ATOMIC DELETE FROM t; END", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SET PASSWORD FOR 'u'@'%' = 'x'", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET @x = 1", WriteEffect.None)]
    [InlineData(Engine.MySql, "SET STATEMENT max_statement_time = 0 FOR DELETE FROM t WHERE a = 1", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET STATEMENT max_statement_time = 0 FOR SELECT 1", WriteEffect.None)]
    [InlineData(Engine.MySql, "SET autocommit = 0; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET autocommit = 0; INSERT INTO t VALUES (1); SET autocommit = 1", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET sql_mode = '', @@session.autocommit = OFF; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET autocommit = 'OFF'; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET autocommit = @old; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET autocommit = 0; LOCK TABLES t WRITE; UPDATE t SET a = 1; UNLOCK TABLES", WriteEffect.Write)]
    [InlineData(Engine.MySql, "BEGIN; CALL p(); UPDATE t SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.MySql, "BEGIN; COMMIT AND CHAIN NO RELEASE; INSERT INTO t VALUES (1)", WriteEffect.None)]
    [InlineData(Engine.Pg, "BEGIN; CALL p(); UPDATE t SET a = 1", WriteEffect.None)] // a procedure cannot commit its caller's transaction
    [InlineData(Engine.MySql, "SET GLOBAL autocommit = 0; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET @@global.autocommit = 0; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SET @autocommit = 0; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    // What only another reading of the server shows (sql_mode, a version, a feature, MySQL's 1.5e--).
    [InlineData(Engine.MySql, "SELECT 'a\\'; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)]
    [InlineData(Engine.TiDb, "SELECT 'a\\'; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT \"a\\\"; DELETE FROM t WHERE a = 1; -- \"", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 1 /*!99999 + ' */ ; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)]
    [InlineData(Engine.TiDb, "SELECT 1 /*T![x] + ' */ ; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 1.5e-- 7; DELETE FROM t WHERE a = 1; SELECT 1\n, 2", WriteEffect.Possible)]
    [InlineData(Engine.TiDb, "SELECT 1.5e-- 7; DELETE FROM t WHERE a = 1; SELECT 1\n, 2", WriteEffect.None)]
    [InlineData(Engine.MySql, "/*! SELECT 1; SELECT 2*/* ' */ 3; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)] // the second batch is sent without the open comment
    [InlineData(Engine.TiDb, "/*! SELECT 1; SELECT 2*/* ' */ 3; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'it\\'s; delete from t where a = 1'", WriteEffect.None)] // the other reading leaves a string open: refused
    [InlineData(Engine.MySql, "SELECT 'it\\'s; ok', 'that\\'s', \"it's\"", WriteEffect.None)] // … or a \ outside one
    [InlineData(Engine.MySql, "INSERT INTO t VALUES ('it\\'s; ok')", WriteEffect.Write)]
    [InlineData(Engine.MySql, "SELECT \\N, 'a\\'; DELETE FROM t WHERE a = 1; -- '", WriteEffect.Possible)] // \N is NULL (MariaDB, MySQL 5.7)
    [InlineData(Engine.MySql, "/*!99999 EXPLAIN */ /*!80000 DELETE FROM t WHERE a = 1 */", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "/*M! EXPLAIN */ /*!80000 DELETE FROM t WHERE a = 1 */", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT * FROM posts WHERE body = 'it\\'s &lt;b&gt; ok'", WriteEffect.None)] // prose behind a ; is no statement
    [InlineData(Engine.MySql, "SELECT 'don\\'t; call me later; update it; drop it; do it; commit to it; if so; ok'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT 'it\\'s late; (see below); note: it is; with love'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT 'it\\'s late; (see below)'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT 'it\\'s late; note: it is'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT 'it\\'s late; load; insert it; grant access; begin'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; LOAD DATA INFILE \"/tmp/a\" INTO TABLE t; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; INSERT t () VALUES (); -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; REPLACE INTO t TABLE s; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; GRANT ALL ON *.* TO u; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; WITH c AS (SELECT 1 AS a) DELETE FROM t WHERE a IN (SELECT a FROM c); -- '", WriteEffect.Possible)]
    [InlineData(Engine.TiDb, "SELECT 'don\\'t; call me later; update it; drop it; do it; commit to it; if so; ok'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; CALL p(); -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; DO 1; DELETE FROM t; -- '", WriteEffect.Possible)]
    [InlineData(Engine.TiDb, "SELECT 'a\\'; DO @a := 1; DELETE FROM t; -- '", WriteEffect.Possible)]
    [InlineData(Engine.TiDb, "SELECT /*!9999 /*T![x] + ' */ ; DROP TABLE t; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; DO NULL; DELETE FROM t; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; BEGIN DELETE FROM t; END; -- '", WriteEffect.Possible)] // MariaDB's sql_mode ORACLE has blocks without NOT ATOMIC
    [InlineData(Engine.MySql, "SELECT 1 AS \"a\\\"; BEGIN p; END; -- \"", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; DECLARE a INT; BEGIN DELETE FROM t; END; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; x: BEGIN DELETE FROM t; END; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; <<x>> BEGIN DELETE FROM t; END; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'a\\'; IF 1 THEN DELETE FROM t; END IF; -- '", WriteEffect.Possible)]
    [InlineData(Engine.MySql, "SELECT 'don\\'t; do it; begin it; declare it now; if so; <<see>> it; case closed; loop back'", WriteEffect.None)]
    [InlineData(Engine.MySql, "SELECT /*+ BKA(`*/ ' `) */ 1; DROP TABLE t; -- '`", WriteEffect.Possible)] // MySQL ends the hint at the second */
    // TiDB
    [InlineData(Engine.TiDb, "BATCH ON id LIMIT 1000 DELETE FROM t WHERE a = 1", WriteEffect.Write)]
    [InlineData(Engine.TiDb, "/*T! DELETE FROM t WHERE a = 1 */", WriteEffect.Write)]
    [InlineData(Engine.TiDb, "EXPLAIN ANALYZE DELETE FROM t WHERE a = 1", WriteEffect.Write)]
    [InlineData(Engine.TiDb, "EXPLAIN DELETE FROM t WHERE a = 1", WriteEffect.None)]
    [InlineData(Engine.TiDb, "TRACE FORMAT = 'row' DELETE FROM t WHERE a = 1", WriteEffect.Write)]
    [InlineData(Engine.TiDb, "TRACE SELECT 1", WriteEffect.None)]
    [InlineData(Engine.TiDb, "BEGIN PESSIMISTIC; UPDATE t SET a = 1", WriteEffect.None)]
    [InlineData(Engine.TiDb, "BEGIN OPTIMISTIC; UPDATE t SET a = 1; COMMIT", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "ADD SIGNATURE TO dbo.p BY CERTIFICATE c", WriteEffect.Write)]
    [InlineData(Engine.Mssql, "USE x; SET NOCOUNT ON; DECLARE @a int = 1; SET @a = 2; PRINT @a; RAISERROR('x', 10, 1); WAITFOR DELAY '00:00:01'; CHECKPOINT; EXECUTE AS USER = 'u'; REVERT", WriteEffect.None)]
    [InlineData(Engine.Mssql, "DECLARE @id int; DECLARE c CURSOR FOR SELECT id FROM t; OPEN c; FETCH NEXT FROM c INTO @id; WHILE @@FETCH_STATUS = 0 BEGIN IF @id = 5 BREAK; FETCH NEXT FROM c INTO @id; CONTINUE END; CLOSE c; DEALLOCATE c", WriteEffect.None)]
    [InlineData(Engine.Mssql, "UPDATE STATISTICS t; KILL 55; SAVE TRAN a; BACKUP DATABASE x TO DISK = 'x.bak'", WriteEffect.None)]
    // Oracle
    [InlineData(Engine.Oracle, "MERGE INTO t USING s ON (t.id = s.id) WHEN MATCHED THEN UPDATE SET a = 1", WriteEffect.Write)]
    [InlineData(Engine.Oracle, "ALTER SESSION SET NLS_DATE_FORMAT = 'YYYY'", WriteEffect.None)]
    [InlineData(Engine.Oracle, "COMMENT ON TABLE t IS 'x'", WriteEffect.Write)]
    [InlineData(Engine.Oracle, "SELECT * FROM t FOR UPDATE", WriteEffect.None)]
    [InlineData(Engine.Oracle, "SET TRANSACTION READ WRITE; INSERT INTO t VALUES (1)", WriteEffect.Write)]
    [InlineData(Engine.Oracle, "CREATE OR REPLACE PROCEDURE p AS BEGIN NULL; END;", WriteEffect.Write)]
    // SQLite
    [InlineData(Engine.Sqlite, "WITH a AS (SELECT 1) DELETE FROM t", WriteEffect.Write)]
    [InlineData(Engine.Sqlite, "CREATE TEMP TABLE x (id)", WriteEffect.None)]
    [InlineData(Engine.Sqlite, "PRAGMA table_info(t)", WriteEffect.None)]
    [InlineData(Engine.Sqlite, "EXPLAIN QUERY PLAN DELETE FROM t", WriteEffect.None)]
    // DuckDB
    [InlineData(Engine.DuckDb, "FROM t SELECT a", WriteEffect.None)]
    [InlineData(Engine.DuckDb, "CREATE OR REPLACE TEMP TABLE x AS SELECT 1", WriteEffect.None)]
    [InlineData(Engine.DuckDb, "CREATE OR REPLACE TABLE x AS SELECT 1", WriteEffect.Write)]
    [InlineData(Engine.DuckDb, "EXPLAIN ANALYZE DELETE FROM t", WriteEffect.Write)]
    [InlineData(Engine.DuckDb, "EXPLAIN DELETE FROM t", WriteEffect.None)]
    [InlineData(Engine.DuckDb, "(SELECT 1)", WriteEffect.None)]
    // ClickHouse
    [InlineData(Engine.ClickHouse, "INSERT INTO t SELECT number FROM numbers(10)", WriteEffect.Write)]
    [InlineData(Engine.ClickHouse, "ALTER TABLE t DELETE WHERE a = 1", WriteEffect.Write)]
    [InlineData(Engine.ClickHouse, "OPTIMIZE TABLE t FINAL", WriteEffect.Write)]
    [InlineData(Engine.ClickHouse, "EXPLAIN SELECT 1", WriteEffect.None)]
    [InlineData(Engine.ClickHouse, "CREATE TEMPORARY TABLE x (a Int32)", WriteEffect.None)]
    [InlineData(Engine.ClickHouse, "WITH 1 AS x SELECT x", WriteEffect.None)]
    [InlineData(Engine.ClickHouse, "KILL QUERY WHERE query_id = 'x'", WriteEffect.None)]
    public void What_a_batch_may_leave_behind_is_read_from_its_tokens(Engine engine, string batch, WriteEffect expected) => Assert.Equal(expected, Lasting(engine, batch));

    [Theory]
    [InlineData(Engine.Pg, "ROLLBACK TO SAVEPOINT a; INSERT INTO t VALUES (1)", WriteEffect.None, false)]
    [InlineData(Engine.Pg, "COMMIT AND CHAIN; INSERT INTO t VALUES (1)", WriteEffect.None, true)]
    [InlineData(Engine.Pg, "COMMIT AND NO CHAIN; INSERT INTO t VALUES (1)", WriteEffect.Write, true)]
    [InlineData(Engine.Pg, "INSERT INTO t VALUES (1); COMMIT", WriteEffect.Write, true)]
    [InlineData(Engine.Pg, "ROLLBACK; INSERT INTO t VALUES (1)", WriteEffect.Write, false)]
    [InlineData(Engine.Pg, "ROLLBACK AND CHAIN; INSERT INTO t VALUES (1)", WriteEffect.None, false)]
    [InlineData(Engine.Pg, "PREPARE TRANSACTION 'x'", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "ROLLBACK WORK TO SAVEPOINT a; INSERT INTO t VALUES (1)", WriteEffect.None, false)]
    [InlineData(Engine.MySql, "BEGIN", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "LOCK TABLES t WRITE", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "OPTIMIZE TABLE t", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "ANALYZE TABLE t", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "ANALYZE FORMAT=JSON SELECT 1", WriteEffect.None, false)]
    [InlineData(Engine.MySql, "UNLOCK TABLES", WriteEffect.None, false)]
    [InlineData(Engine.TiDb, "UNLOCK TABLES", WriteEffect.None, true)]
    [InlineData(Engine.TiDb, "ANALYZE TABLE t", WriteEffect.None, false)]
    [InlineData(Engine.MySql, "SET autocommit = 1", WriteEffect.None, true)] // typed in a transaction from before the run: autocommit was off
    [InlineData(Engine.MySql, "SET STATEMENT max_statement_time = 0 FOR DROP TABLE t", WriteEffect.Write, true)]
    [InlineData(Engine.CockroachDb, "ALTER TABLE t ADD COLUMN b int", WriteEffect.Write, true)]
    [InlineData(Engine.CockroachDb, "ANALYZE t", WriteEffect.None, true)]
    [InlineData(Engine.CockroachDb, "CREATE STATISTICS s FROM t", WriteEffect.Write, true)]
    [InlineData(Engine.Pg, "ANALYZE t", WriteEffect.None, false)]
    [InlineData(Engine.Pg, "ALTER TABLE t ADD COLUMN b int", WriteEffect.None, false)]
    [InlineData(Engine.Oracle, "CREATE PRIVATE TEMPORARY TABLE ora$ptt_t (id NUMBER)", WriteEffect.None, false)]
    [InlineData(Engine.Oracle, "CREATE PRIVATE TEMPORARY TABLE ora$ptt_t (id NUMBER) ON COMMIT DROP DEFINITION", WriteEffect.None, false)]
    [InlineData(Engine.Oracle, "CREATE PRIVATE TEMPORARY TABLE ora$ptt_t (id NUMBER) ON COMMIT PRESERVE DEFINITION", WriteEffect.None, true)]
    [InlineData(Engine.Oracle, "DROP TABLE ora$ptt_t", WriteEffect.None, true)]
    [InlineData(Engine.Oracle, "DROP TABLE app.\"ORA$PTT_T\" PURGE", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "DROP PREPARE s", WriteEffect.None, false)]
    [InlineData(Engine.Oracle, "COMMIT; INSERT INTO t VALUES (1)", WriteEffect.None, true)]
    [InlineData(Engine.MySql, "DROP TABLE t", WriteEffect.Write, true)]
    [InlineData(Engine.MySql, "CREATE TEMPORARY TABLE x (id INT); INSERT INTO t VALUES (1)", WriteEffect.None, false)]
    [InlineData(Engine.Oracle, "DROP TABLE t", WriteEffect.Write, true)]
    [InlineData(Engine.Oracle, "ALTER SYSTEM FLUSH SHARED_POOL", WriteEffect.Write, false)]
    [InlineData(Engine.Oracle, "BEGIN p; COMMIT; END;", WriteEffect.Possible, true)]
    [InlineData(Engine.Oracle, "BEGIN p; END;", WriteEffect.Possible, false)]
    [InlineData(Engine.Oracle, "ROLLBACK TO a", WriteEffect.None, false)]
    [InlineData(Engine.Sqlite, "ROLLBACK TO a; INSERT INTO t VALUES (1)", WriteEffect.None, false)]
    [InlineData(Engine.DuckDb, "END; INSERT INTO t VALUES (1)", WriteEffect.Write, true)]
    [InlineData(Engine.Mssql, "SAVE TRAN before_it; ROLLBACK TRAN before_it; INSERT dbo.t VALUES (1)", WriteEffect.Write, false)]
    [InlineData(Engine.Mssql, "ROLLBACK TRAN a_name; INSERT dbo.t VALUES (1)", WriteEffect.Write, false)] // a savepoint, or the transaction itself
    [InlineData(Engine.Mssql, "IF 1 = 1 ROLLBACK; COMMIT", WriteEffect.None, true)]
    [InlineData(Engine.Mssql, "IF 1 = 1 COMMIT; COMMIT", WriteEffect.None, true)]
    [InlineData(Engine.CockroachDb, "RELEASE SAVEPOINT cockroach_restart", WriteEffect.None, true)]
    [InlineData(Engine.CockroachDb, "RELEASE SAVEPOINT a", WriteEffect.None, false)]
    [InlineData(Engine.Pg, "RELEASE SAVEPOINT cockroach_restart", WriteEffect.None, false)]
    [InlineData(Engine.Mssql, "IF @@TRANCOUNT > 0 COMMIT", WriteEffect.None, true)]
    [InlineData(Engine.Mssql, "IF @@TRANCOUNT = 0 BEGIN TRAN; COMMIT", WriteEffect.None, true)]
    [InlineData(Engine.Mssql, "BEGIN TRAN; COMMIT", WriteEffect.None, true)] // how often the open one was begun is not known
    public void Inside_an_open_transaction_only_what_a_commit_may_have_kept_counts(Engine engine, string batch, WriteEffect expected, bool commitsEarlierWork)
    {
        var effect = new BatchEffect(inTransaction: true);
        Of(engine).Language.ReadEffect(batch, effect);
        Assert.Equal((expected, commitsEarlierWork), (effect.Lasting, effect.CommitsEarlierWork || effect.AlsoCommitsEarlierWork));
    }

    /// <summary>Statements the parser knows and no list of the reader does. (A text it cannot parse reads as possible too.)</summary>
    [Theory]
    [InlineData("RECONFIGURE")]
    [InlineData("DECLARE @h uniqueidentifier; END CONVERSATION @h")]
    public void A_T_SQL_statement_no_list_knows_may_write(string batch)
    {
        Assert.Empty(TSqlParsing.ParseUncached(batch).Errors);
        Assert.Equal(WriteEffect.Possible, Lasting(Engine.Mssql, batch));
    }

    /// <summary>
    /// A generated script may nest as deep as the parser lets it: the reading is one pass with a stack of its own. Before, a
    /// loop's body was read twice at every level it stood in (quadratic), by recursion.
    /// </summary>
    [Theory]
    [InlineData("WHILE 1 = 1 ", 100_000)]
    [InlineData("IF 1 = 1 ", 100_000)]
    [InlineData("BEGIN ", 9_900)] // the parser takes 10,000 of these
    [InlineData("BEGIN TRY ", 9_900)]
    public void A_deeply_nested_script_is_read_in_one_pass(string open, int depth)
    {
        ReadNested(open, 100); // compiled
        TimeSpan quarter = ReadNested(open, depth / 4), whole = ReadNested(open, depth);
        output.WriteLine($"{open}x {depth / 4}: {quarter.TotalMilliseconds:0.0} ms, x {depth}: {whole.TotalMilliseconds:0.0} ms");
        // Four times the depth takes four times as long; a second look at every level would take sixteen times.
        Assert.InRange(whole, TimeSpan.Zero, 8 * quarter + TestTime.Of(TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>The least of five readings: a pause (the machine's, or a garbage collection's) lengthens one of them, not the work (CI, 2026-12-25: 259 ms once).</summary>
    static TimeSpan ReadNested(string open, int depth)
    {
        var close = open switch { "BEGIN " => " END", "BEGIN TRY " => " END TRY BEGIN CATCH PRINT 1 END CATCH", _ => "" };
        var parsed = DeepStack.Run(() => TSqlParsing.ParseUncached(string.Concat(Enumerable.Repeat(open, depth)) + "COMMIT" + string.Concat(Enumerable.Repeat(close, depth))));
        Assert.Empty(parsed.Errors);
        return Enumerable.Range(0, 5).Min(_ =>
        {
            var effect = new BatchEffect(inTransaction: true);
            var time = System.Diagnostics.Stopwatch.StartNew();
            var reading = new Thread(() => TSqlBatchEffect.Read(parsed, effect), maxStackSize: 256 * 1024) { IsBackground = true };
            reading.Start();
            Assert.True(reading.Join(TestTime.Of(TimeSpan.FromSeconds(5))), "not one pass");
            time.Stop();
            Assert.True(effect.CommitsEarlierWork);
            return time.Elapsed;
        });
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_long_run_of_parentheses_is_read_in_one_pass(Engine engine)
    {
        const int depth = 200_000;
        var effect = new BatchEffect(inTransaction: true);
        var time = System.Diagnostics.Stopwatch.StartNew();
        Of(engine).Language.ReadEffect(new string('(', depth) + Select + new string(')', depth), effect);
        output.WriteLine($"{engine}: {time.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.InRange(time.Elapsed, TimeSpan.Zero, TestTime.Of(TimeSpan.FromSeconds(5)));
    }
}
