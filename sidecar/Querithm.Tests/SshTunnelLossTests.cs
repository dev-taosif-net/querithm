using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Core.Ssh;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// §7: a run whose connection went because its SSH tunnel did says so, once, for every engine that can go through one. Before,
/// it named only the lost connection, and the user looked for the fault at the database server. A tunnel that is up says
/// nothing, whatever ended the connection. The connections are fakes whose state breaks with the loss, as the drivers' does;
/// ClickHouse's stays open (HTTP has no connection to lose), so it has cases of its own with its real provider.
/// </summary>
public sealed class SshTunnelLossTests
{
    const string Insert = "INSERT INTO orders (id) VALUES (1)", Select = "SELECT id FROM orders";
    static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(300);

    /// <summary>Every engine but the two that open a file and ClickHouse; a new one is here by itself.</summary>
    static readonly Engine[] OverSsh = [.. Enum.GetValues<Engine>().Where(e => e is not (Engine.Sqlite or Engine.DuckDb or Engine.ClickHouse))];

    public static TheoryData<Engine> Engines => new(OverSsh);
    public static TheoryData<Engine> WithTransactions => new(OverSsh.Where(e => e != Engine.Cassandra));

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
        readonly LocalStore _store = LocalStore.InMemory();
        readonly ProfileStore _profiles;
        readonly Profile _profile;

        public FakeDbProvider Provider { get; } = new();
        public FakeForwards Forwards { get; }

        public Rig(Engine engine)
        {
            var real = EngineSetup.Providers(_dir).Single(p => p.Engine == engine);
            Assert.Contains(LocationKind.Server, real.Traits.Locations);
            Provider.As(engine, real.Language);
            _profiles = new ProfileStore(_store);
            _profile = _profiles.Save(new Profile { Id = "", Name = "fake", Engine = engine, Host = "db.example.test", Port = 1, Auth = AuthKind.Password, Username = "u", Ssh = FakeForwards.Bastion });
            var tunnels = new SshTunnelManager(new KnownHosts(Path.Combine(_dir, "known_hosts")), Log.Null);
            Forwards = new FakeForwards(tunnels);
            _sessions = new SessionManager(_profiles, new ProviderRegistry([Provider]), _notifier, Log.Null) { Tunnels = tunnels };
            _executions = new ExecutionService(_sessions, new CapturingFrames(), _notifier, new HistoryStore(_store), Log.Null) { CancelGrace = Grace, StuckLimit = Grace, FrameDrainLimit = Grace };
            _sid = _sessions.Open(new SessionOpenParams { ProfileId = _profile.Id, Secret = "x" }).SessionId;
        }

        public string Start(string sql) =>
            _executions.Execute(new QueryExecuteParams { SessionId = _sid, Sql = sql, Options = new ExecuteOptions { NoHistory = true, ConfirmedDestructive = true } }).ExecutionId!;

        public void Cancel(string id) => _executions.Cancel(id);

        /// <summary>A write of Querithm's own, as a grid edit's; what it threw at its caller.</summary>
        public async Task<(string Id, Exception? Error)> Tool(string sql)
        {
            string? id = null;
            var error = await Record.ExceptionAsync(() => _executions.RunToolAsync(_sessions.Get(_sid), "grid save", async ctx =>
            {
                await using var cmd = ctx.Connection.Db.CreateCommand();
                cmd.CommandText = sql;
                return await cmd.ExecuteNonQueryAsync();
            }, r => (r, null), started: s => id = s));
            return (id!, error);
        }

        /// <summary>As the Tx button does.</summary>
        public Task BeginAsync() => _sessions.TxAsync(_sid, "begin", CancellationToken.None);

        /// <summary>As saving other connection settings does; then another tab opens with them, so the credentials are there again.</summary>
        public void EditAndOpenAnotherTab()
        {
            _sessions.ForgetCredentials(_profile.Id);
            _profiles.Save(_profile with { Host = "db.other.test" });
            _sessions.Open(new SessionOpenParams { ProfileId = _profile.Id, Secret = "x" });
        }

        /// <summary>The profiles cannot be read any more; saving another one first makes the sessions read theirs again.</summary>
        public void LoseProfiles()
        {
            _profiles.Save(_profile with { Id = "", Name = "another" });
            using var c = _store.Open();
            c.Cmd("ALTER TABLE profile RENAME TO profile_gone").ExecuteNonQuery();
        }

        public void FindProfiles()
        {
            using var c = _store.Open();
            c.Cmd("ALTER TABLE profile_gone RENAME TO profile").ExecuteNonQuery();
        }

        /// <summary>As if every idle connection had been unused for long; then the sweep that runs each minute.</summary>
        public async Task SweepAsync()
        {
            if (_sessions.All.FirstOrDefault(x => x.Id == _sid) is { } tab) _pool = _sessions.PoolFor(tab);
            await _pool!.SweepAsync(-1);
            await _sessions.SweepNowAsync();
        }

        Pool? _pool;

        public Task CloseTabAsync()
        {
            _pool = _sessions.PoolFor(_sessions.Get(_sid)); // the sweep retires an empty one, so it may be another than before
            return _sessions.CloseAsync(new SessionCloseParams { SessionId = _sid });
        }

        /// <summary>As the activity monitor does, whose window stays when the tabs close.</summary>
        public Task<System.Data.Common.DbConnection> OpenDedicatedAsync() => _sessions.OpenDedicatedAsync(_profile, Provider, null, CancellationToken.None);

        /// <summary>What the last ended run told the window with its end (a write of Querithm's own).</summary>
        public string[]? Notices { get; private set; }

        public async Task<(ExecState State, string[] Warnings)> End(string id)
        {
            var done = await _notifier.WaitDone(id, TestTime.Ms(10_000));
            Notices = done.Notices;
            return (done.State, [.. _notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id && m.Severity == Severity.Warning).Select(m => m.Message)]);
        }

        public Task<(ExecState State, string[] Warnings)> Run(string sql) => End(Start(sql));

        /// <summary>All that an ended run said, in its order.</summary>
        public (Severity Severity, string Message)[] Told(string id) => [.. _notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).Select(m => (m.Severity, m.Message))];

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

    /// <summary>The error was sent with its batch and again at the run's end, the second one after the tunnel's line.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_lost_connections_error_is_told_once_before_what_it_means(Engine engine)
    {
        await using var rig = new Rig(engine);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            rig.Forwards.Last.Cut();
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var id = rig.Start(Insert);
        await rig.End(id);
        Assert.Equal([(Severity.Error, "The connection was reset."), (Severity.Warning, ExecutionService.TunnelClosed), (Severity.Warning, ExecutionService.WriteOutcomeUnknown)], rig.Told(id));
    }

    /// <summary>A run forwards the server's first 20,000 messages; a lost connection's error is none of them.</summary>
    [Fact]
    public async Task A_lost_connections_error_is_told_after_a_flood_of_messages_too()
    {
        await using var rig = new Rig(Engine.Pg);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            for (var i = 0; i < MessageBatcher.MaxMessages + 5; i++) rig.Provider.Emit!(new ProviderMessage(Severity.Info, "n"));
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var id = rig.Start(Select);
        await rig.End(id);
        Assert.Single(rig.Told(id), m => m == (Severity.Error, "The connection was reset."));
    }

    /// <summary>A PRINT loop and then a THROW: the run failed, and Messages said only that more messages were not shown.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_statements_error_is_told_after_a_flood_of_messages_too(bool asMessage)
    {
        await using var rig = new Rig(Engine.Mssql);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            for (var i = 0; i < MessageBatcher.MaxMessages + 5; i++) rig.Provider.Emit!(new ProviderMessage(Severity.Info, "n"));
            if (!asMessage) return Task.FromException<FakeResult>(new FakeDbException("Orders are closed."));
            rig.Provider.Emit!(new ProviderMessage(Severity.Error, "Orders are closed."));
            rig.Provider.Emit!(new ProviderMessage(Severity.Error, "And another.")); // the first is enough: a flood may be one of errors
            return Task.FromResult(FakeResult.None);
        };
        var id = rig.Start(Select);
        Assert.Equal(ExecState.Failed, (await rig.End(id)).State);
        Assert.Equal((Severity.Error, "Orders are closed."), Assert.Single(rig.Told(id), m => m.Severity == Severity.Error));
        Assert.Contains($"{(asMessage ? 6 : 5)} more server messages were not shown", rig.Told(id)[^1].Message);
    }

    /// <summary>A grid edit, an import and a plan run through <see cref="ExecutionService.RunToolAsync"/>: they too name the tunnel, in what the caller shows and in Messages.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_tunnel_lost_under_a_tools_write_is_named(Engine engine)
    {
        await using var rig = new Rig(engine);
        void Lose(FakeDbCommand cmd)
        {
            rig.Forwards.Last.Cut();
            cmd.Fake.Break();
        }
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            Lose(cmd);
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var (id, error) = await rig.Tool(Insert);
        Assert.Equal($"The connection was reset. {ExecutionService.TunnelClosed}", error!.Message);
        Assert.Equal([ExecutionService.TunnelClosed], (await rig.End(id)).Warnings);
        Assert.Null(rig.Notices); // the error has said it
        rig.EditAndOpenAnotherTab();
        // The tunnel is up: nothing of it is said.
        await using var up = new Rig(engine);
        up.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        (id, error) = await up.Tool(Insert);
        Assert.Equal("The connection was reset.", error!.Message);
        Assert.Empty((await up.End(id)).Warnings);
    }

    [Theory, MemberData(nameof(WithTransactions))]
    public async Task A_transaction_that_went_with_the_tunnel_is_told_beside_it_each_once(Engine engine)
    {
        await using var rig = new Rig(engine);
        await rig.BeginAsync();
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            rig.Forwards.Last.Cut();
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var (state, warnings) = await rig.Run(Insert);
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal([ExecutionService.TunnelClosed, "The connection was lost; any open transaction was rolled back by the server."], warnings);
    }

    /// <summary>The tunnel stayed up until Querithm ended, or the connection was disconnected or edited.</summary>
    [Theory, MemberData(nameof(Engines))]
    public async Task A_tunnel_is_closed_when_the_last_tab_and_the_last_connection_are_gone(Engine engine)
    {
        await using var rig = new Rig(engine);
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.None);
        Assert.Equal(ExecState.Done, (await rig.Run(Select)).State);
        var tunnel = rig.Forwards.Last.Tunnel;
        await rig.SweepAsync();
        Assert.True(tunnel.Alive); // no connection, but the tab: its next run needs no other SSH sign-in
        Assert.Equal(ExecState.Done, (await rig.Run(Select)).State);

        var monitor = await rig.OpenDedicatedAsync();
        await rig.CloseTabAsync();
        await rig.SweepAsync();
        Assert.True(tunnel.Alive); // the monitor's connection runs through it
        Assert.Single(rig.Forwards.Opened);

        await monitor.DisposeAsync();
        await rig.SweepAsync();
        Assert.False(tunnel.Alive);

        await using var next = await rig.OpenDedicatedAsync();
        Assert.Equal(2, rig.Forwards.Opened.Count);
        Assert.True(rig.Forwards.Last.Tunnel.Alive);
    }

    /// <summary>The sweep closes a tunnel only while nobody opens a connection through it; who comes a moment later gets another.</summary>
    [Fact]
    public async Task A_tunnel_that_a_connection_is_being_opened_through_is_not_closed_as_unused()
    {
        await using var rig = new Rig(Engine.Pg);
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.None);
        await rig.Run(Select);
        var tunnel = rig.Forwards.Last.Tunnel;
        await rig.CloseTabAsync();
        Assert.True(tunnel.TryUse());
        await rig.SweepAsync();
        Assert.True(tunnel.Alive);
        tunnel.Used(null); // the open failed
        Assert.True(tunnel.TryRetire());
        Assert.False(tunnel.TryUse());
        await using var next = await rig.OpenDedicatedAsync();
        Assert.Equal(2, rig.Forwards.Opened.Count);
    }

    /// <summary>One lock covered the opening of every tunnel: 2.1 s became 16.9 s beside an SSH server that did not answer.</summary>
    [Fact]
    public async Task An_ssh_server_that_does_not_answer_holds_up_only_its_own_tunnels()
    {
        var limit = TestTime.Of(TimeSpan.FromSeconds(10));
        var dir = Directory.CreateTempSubdirectory("qtunnel-").FullName;
        await using var tunnels = new SshTunnelManager(new KnownHosts(Path.Combine(dir, "known_hosts")), Log.Null);
        using var forwards = new FakeForwards(tunnels);
        var open = tunnels.OpenSeam!;
        using var silent = new ManualResetEventSlim();
        var asked = 0;
        tunnels.OpenSeam = (p, host, port) =>
        {
            if (p.Id == "silent") { Interlocked.Increment(ref asked); silent.Wait(); }
            return open(p, host, port);
        };
        Profile P(string id) => new() { Id = id, Name = id, Engine = Engine.Pg, Host = "db", Port = 1, Ssh = FakeForwards.Bastion };
        var held = Task.Run(() => tunnels.EnsureAsync(P("silent"), "x", "db", 1, CancellationToken.None));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref asked) == 1, limit));
        var other = await Task.Run(() => tunnels.EnsureAsync(P("good"), "x", "db", 1, CancellationToken.None)).WaitAsync(limit);
        Assert.Equal("good", other.ProfileId);
        Assert.False(held.IsCompleted);

        // Its own: one opens, the others wait for that one; and a Cancel ends the wait.
        using var cts = new CancellationTokenSource();
        var given = tunnels.EnsureAsync(P("silent"), "x", "db", 1, cts.Token);
        var second = tunnels.EnsureAsync(P("silent"), "x", "db", 1, CancellationToken.None);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given.WaitAsync(limit));
        silent.Set();
        Assert.Same(await held.WaitAsync(limit), await second.WaitAsync(limit));
        Assert.Equal(1, asked);
        Directory.Delete(dir, true);
    }

    static Profile Behind(Engine engine) => new()
    {
        Id = "", Name = "behind a bastion", Engine = engine, Host = "db.internal", Port = 5000, Username = "u", TimeoutS = 5,
        Auth = engine == Engine.Mssql ? AuthKind.Sql : AuthKind.Password, TlsMode = engine == Engine.Mssql ? TlsMode.Mandatory : TlsMode.Disable, TrustCert = engine == Engine.Mssql,
        DatabaseDefault = engine == Engine.Oracle ? "FREEPDB1" : null, Ssh = FakeForwards.Bastion,
    };

    /// <summary>An SSH server that cannot reach the address closes the forwarded connection without a word, and each real driver named another reason.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    [InlineData(Engine.ClickHouse)]
    public async Task An_address_the_ssh_server_does_not_reach_is_named_the_same_on_every_engine(Engine engine)
    {
        var dir = Directory.CreateTempSubdirectory("qtunnel-").FullName;
        await using var h = new TestHost(Querithm.Host.EngineSetup.Providers(dir));
        using var forwards = new FakeForwards(h.Services.Sessions.Tunnels!); // port 0: nobody is there, and the forward says so at once
        if (engine == Engine.Oracle && Querithm.Providers.Oracle.OracleProvider.PlatformRefusal(OperatingSystem.IsMacOS(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture) is { } noDriver)
        {
            Assert.Contains(noDriver, (await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Behind(engine), Secret = "x" })).Error); // Intel Mac
            return;
        }
        const string text = "The connection closed before db.internal:5000 answered. The SSH server may not reach that address: check the host and the port as the SSH server knows them, and that the server is running.";
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Behind(engine), Secret = "x" });
        if (OperatingSystem.IsMacOS() && engine is Engine.ClickHouse or Engine.CockroachDb or Engine.TiDb)
        {
            Assert.Contains("through an SSH tunnel is not available on macOS", test.Error); // refused there before anything is dialled
            return;
        }
        Assert.Equal((false, text), (test.Ok, test.Error));

        var saved = await h.Rpc.ProfileSave(Behind(engine));
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, Secret = "x" })).SessionId;
        var (done, _, _) = await h.RunAsync(sid, "SELECT 1");
        Assert.Equal((ExecState.Failed, text), (done.State, done.Error?.Message));
        Directory.Delete(dir, true);
    }

    /// <summary>A server that is reached and hangs up later is not called unreachable, and a refusal of its own is not checked at all.</summary>
    [Fact]
    public async Task A_server_the_ssh_server_does_reach_keeps_the_drivers_reason()
    {
        await using var h = new TestHost();
        h.Services.Sessions.TunnelProbeLimit = TestTime.Of(TimeSpan.FromMilliseconds(300));
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var came = 0;
        using var over = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await server.AcceptTcpClientAsync();
                if (Interlocked.Increment(ref came) == 1) await c.GetStream().ReadExactlyAsync(new byte[8]); // hears the client, then hangs up
                else await Task.Delay(Timeout.Infinite, over.Token); // stays: hanging up within the probe's limit (4 times as long on a slow runner) would say "not reached"
            }
        });
        using var forwards = new FakeForwards(h.Services.Sessions.Tunnels!, ((System.Net.IPEndPoint)server.LocalEndpoint).Port);
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Behind(Engine.Pg), Secret = "x" });
        Assert.False(test.Ok);
        Assert.DoesNotContain("The SSH server may not reach", test.Error);
        for (var i = 0; i < 500 && Volatile.Read(ref came) < 2; i++) await Task.Delay(10); // the probe came, too: a busy computer accepts it late
        Assert.Equal(2, came);
        over.Cancel();
    }

    /// <summary>The credentials are back, but the old tab still runs on what the edit left it: its next run is refused.</summary>
    [Theory, MemberData(nameof(WithTransactions))]
    public async Task A_transaction_whose_tunnel_an_edit_closed_is_not_promised_another_run(Engine engine)
    {
        await using var rig = new Rig(engine);
        await rig.BeginAsync();
        rig.EditAndOpenAnotherTab();
        Assert.False(rig.Forwards.Last.Tunnel.Alive);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (!cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            cmd.Fake.Break();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        var (state, warnings) = await rig.Run(Insert);
        Assert.Equal(ExecState.Failed, state);
        Assert.Equal([ExecutionService.TunnelClosedReconnect, "The connection was lost; any open transaction was rolled back by the server."], warnings);
        Assert.Equal((ExecState.Failed, ""), Text(await rig.Run(Select)));
        Assert.Single(rig.Forwards.Opened);
    }

    /// <summary>The run still ends, says what is in doubt and leaves the tab usable.</summary>
    /// <param name="answered">The tunnel goes after the last answer, where the run is already ending; else under the statement.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_profile_that_cannot_be_read_when_the_tunnel_closed_does_not_stop_the_run_from_ending(bool answered)
    {
        await using var rig = new Rig(Engine.Pg);
        void Lose()
        {
            rig.Forwards.Last.Cut();
            rig.Provider.Opened.Last().Break();
            rig.LoseProfiles();
        }
        rig.Provider.Handler = (cmd, _) =>
        {
            if (answered || !cmd.CommandText.Contains("orders", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            Lose();
            return Task.FromException<FakeResult>(new IOException("The connection was reset."));
        };
        if (answered) rig.Provider.AfterBatch = _ => { Lose(); return Task.CompletedTask; };
        var (state, warnings) = await rig.Run(Insert);
        Assert.Equal(answered ? ExecState.Done : ExecState.Failed, state);
        Assert.Equal(answered ? [ExecutionService.TunnelClosedReconnect] : [ExecutionService.TunnelClosedReconnect, ExecutionService.WriteOutcomeUnknown], warnings);

        rig.FindProfiles();
        rig.Provider.AfterBatch = null;
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.None);
        Assert.Equal((ExecState.Done, ""), Text(await rig.Run(Select)));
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

    // ---------------------------------------------------------------- ClickHouse, over HTTP

    /// <summary>
    /// ClickHouse's own provider against a server that answers over HTTP. Its connection still says "open" when the tunnel under a
    /// request is gone. It opens further sockets later, so the forward here takes them for Querithm's, as Windows and Linux tell it.
    /// </summary>
    [Fact]
    public async Task ClickHouse_names_a_lost_tunnel_too_and_nothing_else()
    {
        if (OperatingSystem.IsMacOS()) return; // refused there with an SSH tunnel (EngineRegistryTests)
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<Task> loses = () => Task.CompletedTask;
        await using var server = new FakeClickHouseServer();
        server.Respond = async (request, stream, ct) =>
        {
            if (request.Sql.Contains("orders", StringComparison.Ordinal)) await loses(); // and hangs up without an answer
            else await FakeClickHouseServer.WriteRowsAsync(stream, [("one", "UInt8")], [[[1]]], ct: ct);
        };
        await using var h = new TestClickHouse.Host();
        using var forwards = new FakeForwards(h.Services.Sessions.Tunnels!, server.Port);
        h.Services.Sessions.Tunnels!.IsOwn = (_, _) => true;
        var sid = await h.OpenAsync(new Profile
        {
            Id = "", Name = "ch-ssh", Engine = Engine.ClickHouse, Host = "db.internal", Port = 8123, Auth = AuthKind.Password, Username = "u",
            DatabaseDefault = "db", TlsMode = TlsMode.Disable, TimeoutS = 5, Ssh = FakeForwards.Bastion,
        }, "pw");
        async Task<(ExecState State, string[] Warnings)> Run(string sql) => Told(await h.RunAsync(sid, sql, timeoutMs: TestTime.Ms(30_000)));

        // The server alone hangs up.
        Assert.Equal((ExecState.Failed, WriteOnly), Text(await Run(Insert)));
        Assert.Equal((ExecState.Failed, ""), Text(await Run(Select)));
        Assert.Single(forwards.Opened);

        loses = () => { forwards.Last.Cut(); return Task.CompletedTask; };
        Assert.Equal((ExecState.Failed, $"{ExecutionService.TunnelClosed}|{WriteOnly}"), Text(await Run(Insert)));
        Assert.Equal((ExecState.Failed, ExecutionService.TunnelClosed), Text(await Run(Select)));
        var next = await h.RunAsync(sid, "SELECT 1", timeoutMs: TestTime.Ms(30_000));
        Assert.True(next.Done.State == ExecState.Done, next.Why);
        Assert.Empty(Told(next).Warnings);
        Assert.Equal(3, forwards.Opened.Count);

        // A cancel: ClickHouse is asked to stop on a socket of its own.
        loses = async () => { asked.TrySetResult(); await Task.Delay(TestTime.Of(TimeSpan.FromSeconds(20))); };
        var id = (await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = Select })).ExecutionId!;
        await asked.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = id });
        var (state, warnings) = Told(await h.WaitAsync(id, TestTime.Ms(30_000)));
        Assert.Equal(ExecState.Cancelled, state);
        Assert.DoesNotContain(ExecutionService.TunnelClosed, warnings);
    }

    const string WriteOnly = ExecutionService.WriteOutcomeUnknown;

    static (ExecState State, string[] Warnings) Told(TestClickHouse.Host.Ran ran) =>
        (ran.Done.State, [.. ran.Messages.Where(m => m.Severity == Severity.Warning).Select(m => m.Message)]);

    static (ExecState, string) Text((ExecState State, string[] Warnings) told) => (told.State, string.Join('|', told.Warnings));
}
