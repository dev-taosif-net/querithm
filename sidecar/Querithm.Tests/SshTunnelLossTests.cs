using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Ssh;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// §7: a run whose connection went because its SSH tunnel did says so, once, for every engine that can go through one. Before,
/// it named only the lost connection, and the user looked for the fault at the database server. A tunnel that is up says
/// nothing, whatever ended the connection.
/// </summary>
public sealed class SshTunnelLossTests
{
    const string Insert = "INSERT INTO orders (id) VALUES (1)", Select = "SELECT id FROM orders";
    static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    /// <summary>Every engine but the two that open a file; a new one is here by itself.</summary>
    static readonly Engine[] OverSsh = [.. Enum.GetValues<Engine>().Where(e => e is not (Engine.Sqlite or Engine.DuckDb))];

    public static TheoryData<Engine> Engines => new(OverSsh);

    public static TheoryData<Engine, bool> Cancels
    {
        get
        {
            var all = new TheoryData<Engine, bool>();
            foreach (var engine in OverSsh)
                foreach (var stops in new[] { true, false }) all.Add(engine, stops);
            return all;
        }
    }

    sealed class Rig : IAsyncDisposable
    {
        readonly string _dir = Directory.CreateTempSubdirectory("qtunnel-").FullName;
        readonly SessionManager _sessions;
        readonly ExecutionService _executions;
        readonly CapturingNotifier _notifier = new();
        readonly string _sid;

        public FakeDbProvider Provider { get; } = new();
        public FakeForwards Forwards { get; }

        public Rig(Engine engine)
        {
            var real = EngineSetup.Providers(_dir).Single(p => p.Engine == engine);
            Assert.Contains(LocationKind.Server, real.Traits.Locations);
            Provider.As(engine, real.Language);
            var store = LocalStore.InMemory();
            var profiles = new ProfileStore(store);
            var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = engine, Host = "db.example.test", Port = 1, Auth = AuthKind.Password, Username = "u", Ssh = FakeForwards.Bastion });
            var tunnels = new SshTunnelManager(new KnownHosts(Path.Combine(_dir, "known_hosts")), Log.Null);
            Forwards = new FakeForwards(tunnels);
            _sessions = new SessionManager(profiles, new ProviderRegistry([Provider]), _notifier, Log.Null) { Tunnels = tunnels };
            _executions = new ExecutionService(_sessions, new CapturingFrames(), _notifier, new HistoryStore(store), Log.Null) { CancelGrace = Grace, StuckLimit = Grace, FrameDrainLimit = Grace };
            _sid = _sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x" }).SessionId;
        }

        public string Start(string sql) =>
            _executions.Execute(new QueryExecuteParams { SessionId = _sid, Sql = sql, Options = new ExecuteOptions { NoHistory = true, ConfirmedDestructive = true } }).ExecutionId!;

        public void Cancel(string id) => _executions.Cancel(id);

        public async Task<(ExecState State, string[] Warnings)> End(string id)
        {
            var done = await _notifier.WaitDone(id, TestTime.Ms(10_000));
            return (done.State, [.. _notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id && m.Severity == Severity.Warning).Select(m => m.Message)]);
        }

        public Task<(ExecState State, string[] Warnings)> Run(string sql) => End(Start(sql));

        public async ValueTask DisposeAsync()
        {
            await _executions.DisposeAsync();
            await _sessions.DisposeAsync();
            Forwards.Dispose();
            try { Directory.Delete(_dir, true); } catch { /* temp */ }
        }
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task A_run_that_lost_its_tunnel_says_so_once_and_the_next_one_opens_another(Engine engine)
    {
        await using var rig = new Rig(engine);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            rig.Forwards.Last.Cut();
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var (state, warnings) = await rig.Run(Insert);
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal(["The SSH tunnel closed. The next run opens it again.", ExecutionService.WriteOutcomeUnknown], warnings);
        (state, warnings) = await rig.Run(Select);
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal([ExecutionService.TunnelClosed], warnings);
        Assert.Equal(2, rig.Forwards.Opened.Count);

        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.None);
        (state, warnings) = await rig.Run(Select);
        Assert.Equal(ExecState.Done, state);
        Assert.Empty(warnings);
        Assert.Equal(3, rig.Forwards.Opened.Count);
    }

    /// <summary>The path that has no error to go by: every statement was answered, and the connection is gone when its state is read.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_tunnel_lost_after_the_last_answer_is_told_too(Engine engine)
    {
        await using var rig = new Rig(engine);
        rig.Provider.AfterBatch = _ =>
        {
            rig.Forwards.Last.Cut();
            rig.Provider.Opened.Last().Break();
            return Task.CompletedTask;
        };
        var (state, warnings) = await rig.Run(Select);
        Assert.Equal(ExecState.Done, state);
        Assert.Equal([ExecutionService.TunnelClosed], warnings);
    }

    /// <summary>Also when the socket fails before SSH has noticed its own end: nothing waits for that, and nothing is guessed.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_server_that_went_away_behind_a_tunnel_that_is_up_does_not_blame_the_tunnel(Engine engine)
    {
        await using var rig = new Rig(engine);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var (state, warnings) = await rig.Run(Insert);
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal([ExecutionService.WriteOutcomeUnknown], warnings);
        Assert.Equal(ExecState.Failed, (await rig.Run(Select)).State);
        Assert.Single(rig.Forwards.Opened);
    }

    /// <param name="stops">The driver obeys the cancel; else Core closes the connection.</param>
    [Theory, MemberData(nameof(Cancels))]
    public async Task A_cancel_does_not_blame_the_tunnel(Engine engine, bool stops)
    {
        await using var rig = new Rig(engine);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Handler = async (cmd, ct) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return FakeResult.None;
            asked.TrySetResult();
            if (stops) await Task.Delay(Timeout.Infinite, ct);
            while (cmd.Fake.State == System.Data.ConnectionState.Open) await Task.Delay(10, CancellationToken.None); // no answer until the connection is closed under it
            throw new IOException("The connection was closed.");
        };
        var id = rig.Start(Select);
        await asked.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        rig.Cancel(id);
        var (state, warnings) = await rig.End(id);
        Assert.Equal(ExecState.Cancelled, state);
        Assert.DoesNotContain(ExecutionService.TunnelClosed, warnings);
        Assert.Single(rig.Forwards.Opened);
    }
}
