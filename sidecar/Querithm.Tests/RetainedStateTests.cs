using System.Data.Common;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Compare;
using Querithm.Core.Ssh;
using Querithm.Core.Store;
using Querithm.Providers.DuckDb;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Memory audit 2026-11-27 (H11, H12, M7, M8, M12, N-S5, N-S6): state a feature keeps after its user is done with it is
/// let go — idle compares, a closed tab's compares and debug sessions, import previews, temporary certificates and
/// connections of an open that failed — and what a refused result says. Each case failed before its fix.
/// </summary>
public sealed class RetainedStateTests : IDisposable
{
    static readonly TimeSpan Bound = TestTime.Of(TimeSpan.FromSeconds(30));
    readonly string _dir = Directory.CreateTempSubdirectory("qretain-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    static async Task Until(Func<bool> done, string what)
    {
        var end = DateTime.UtcNow + Bound;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < end, what);
            await Task.Delay(10);
        }
    }

    // ------------------------------------------------------------------ H11: schema compare

    static Comparison EmptyComparison()
    {
        var model = new SchemaModel { Engine = Engine.Mssql, MajorVersion = 16, Database = "db", Schemas = ["dbo"], Tables = [], Modules = [], Sequences = [], Types = [] };
        return SchemaComparer.Compare(model, model, new SqlServerSchemaCompare());
    }

    static string Code(Action a) => Assert.Throws<QuerithmException>(a).Code;

    [Fact]
    public async Task A_schema_comparison_unused_for_the_idle_limit_is_let_go_and_each_use_restarts_it()
    {
        await using var services = Host.Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Core.Sessions.ProviderRegistry([new FakeDbProvider()]));
        var sc = services.SchemaCompare;
        var now = DateTime.UtcNow;
        sc.UtcNow = () => now;
        var side = new CompareSideInfo { Label = "a", Engine = Engine.Mssql, Live = true };
        var id = sc.Remember(EmptyComparison(), side, side, null);

        // Read at 10 minutes: the item key is unknown, but the comparison is found (and its idle time starts again).
        now += TimeSpan.FromMinutes(10);
        Assert.Equal("invalid", Code(() => sc.ObjectSql(new CompareObjectParams { CompareId = id, Key = "nope" })));
        now += TimeSpan.FromMinutes(10);
        Assert.Equal(0, sc.Sweep()); // 10 minutes since that read
        Assert.Equal(1, sc.Count);

        now += SchemaCompareService.IdleLimit;
        Assert.Equal(1, sc.Sweep());
        Assert.Equal(0, sc.Count);
        var gone = Assert.Throws<QuerithmException>(() => sc.ObjectSql(new CompareObjectParams { CompareId = id, Key = "nope" }));
        Assert.Equal("compareGone", gone.Code);
        Assert.Contains("15 minutes", gone.Message);
    }

    // ------------------------------------------------------------------ H11 / N-S6: data compare

    [Fact]
    public async Task A_finished_data_compare_unused_for_the_idle_limit_is_let_go_but_a_running_one_stays()
    {
        var (services, notifier, sid) = await DataCompareTests.FakeCompareAsync(new CapturingFrames(), DataCompareTests.Rows(5, 3), []);
        await using var _ = services;
        var dc = services.DataCompare;
        var now = DateTime.UtcNow;
        dc.UtcNow = () => now;
        var (start, _) = await DataCompareTests.CompareAsync(services, notifier, sid);

        now += TimeSpan.FromMinutes(10);
        dc.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId }); // a use
        now += TimeSpan.FromMinutes(10);
        Assert.Equal(0, dc.Sweep());
        now += DataCompareService.IdleLimit;
        Assert.Equal(1, dc.Sweep());
        Assert.Equal(0, dc.Count);
        Assert.Equal("compareGone", Code(() => dc.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId })));
    }

    /// <summary>A fake whose ordered reads wait until cancelled: a compare that never finishes on its own.</summary>
    static Action<FakeDbProvider> Stuck => provider =>
    {
        var inner = provider.Handler;
        provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText.Contains("ORDER BY")) await Task.Delay(Timeout.Infinite, ct);
            return await inner(cmd, ct);
        };
    };

    static Task<DataCompareStart> StartAsync(Host.Services services, string sid) => services.DataCompare.StartAsync(new DataCompareParams
    {
        Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
        Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
        Key = ["id"],
    }, CancellationToken.None);

    [Fact]
    public async Task A_running_data_compare_is_not_swept_and_closing_its_tab_cancels_and_drops_it()
    {
        var (services, notifier, sid) = await DataCompareTests.FakeCompareAsync(new CapturingFrames(), [], [], Stuck);
        await using var _ = services;
        var dc = services.DataCompare;
        var now = DateTime.UtcNow;
        dc.UtcNow = () => now;
        var start = await StartAsync(services, sid);
        now += TimeSpan.FromHours(1);
        Assert.Equal(0, dc.Sweep()); // running: query.close or a cancel ends it, not the idle limit
        Assert.Equal(1, dc.Count);

        // Before: the compare kept reading on the closed tab's pool until the sidecar exited, and stayed in memory.
        await services.Sessions.CloseAsync(new SessionCloseParams { SessionId = sid });
        await Until(() => notifier.Of<DataCompareProgressEvent>().Any(e => e.CompareId == start.CompareId && e.Done), "the compare did not end with its tab");
        Assert.True(notifier.Of<DataCompareProgressEvent>().Single(e => e.CompareId == start.CompareId && e.Done).Cancelled);
        Assert.Equal(0, dc.Count);
        var gone = Assert.Throws<QuerithmException>(() => dc.Cancel(new DataCompareRef { CompareId = start.CompareId }));
        Assert.Equal("compareGone", gone.Code);
        Assert.Contains("a tab they read closes", gone.Message);
    }

    [Fact]
    public async Task A_finished_data_compare_goes_with_its_tab()
    {
        var (services, notifier, sid) = await DataCompareTests.FakeCompareAsync(new CapturingFrames(), DataCompareTests.Rows(3, 3), []);
        await using var _ = services;
        var (start, _) = await DataCompareTests.CompareAsync(services, notifier, sid);
        Assert.Equal(1, services.DataCompare.Count);
        await services.Sessions.CloseAsync(new SessionCloseParams { SessionId = sid });
        Assert.Equal(0, services.DataCompare.Count);
        Assert.Equal("compareGone", Code(() => services.DataCompare.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId })));
    }

    [Fact]
    public async Task A_cancel_after_the_compare_ended_answers_instead_of_throwing()
    {
        var (services, notifier, sid) = await DataCompareTests.FakeCompareAsync(new CapturingFrames(), DataCompareTests.Rows(3, 3), []);
        await using var _ = services;
        var (start, _) = await DataCompareTests.CompareAsync(services, notifier, sid);
        // The run disposed its token source when it ended: a late cancel finds nothing to stop.
        Assert.False(services.DataCompare.Cancel(new DataCompareRef { CompareId = start.CompareId }).Cancelled);
    }

    [Fact]
    public async Task A_sync_script_past_the_size_cap_is_refused_with_the_reason_and_a_smaller_one_still_builds()
    {
        var (services, notifier, sid) = await DataCompareTests.FakeCompareAsync(new CapturingFrames(), DataCompareTests.Rows(200, 1_000), DataCompareTests.Rows(100, 2));
        await using var _ = services;
        var (start, done) = await DataCompareTests.CompareAsync(services, notifier, sid);
        Assert.Equal(DataCompareService.DefaultMaxSyncScriptChars, services.DataCompare.MaxSyncScriptChars);
        services.DataCompare.MaxSyncScriptChars = 50_000;
        // Before: the whole script was built and returned whatever its size (100+ MB at the kept-differences cap).
        foreach (var p in new[] { new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = false }, new DataSyncSqlParams { CompareId = start.CompareId, Insert = false, Update = true } })
        {
            var e = Assert.Throws<QuerithmException>(() => services.DataCompare.SyncSql(p));
            Assert.Equal("compareSyncTooLarge", e.Code);
            Assert.Contains($"{services.DataCompare.MaxSyncScriptChars:N0} characters", e.Message);
            Assert.Contains("one kind of change at a time", e.Message);
        }
        services.DataCompare.MaxSyncScriptChars = 10_000_000;
        var sync = services.DataCompare.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId });
        Assert.Equal(done.SourceOnly + done.Different, sync.Rows);
    }

    // ------------------------------------------------------------------ H11 / N-S5: import

    [Fact]
    public async Task An_inspection_is_kept_without_its_preview_rows_and_at_most_four_are_kept()
    {
        var frames = new CapturingFrames();
        await using var services = Host.Services.Create(LocalStore.InMemory(), frames, new CapturingNotifier(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Core.Sessions.ProviderRegistry([new FakeDbProvider()]), _dir);
        var path = Path.Combine(_dir, "people.csv");
        await File.WriteAllTextAsync(path, "id,name\n1,Ada\n2,Grace\n3,Linus\n");
        var first = await services.Imports.InspectAsync(new ImportInspectParams { FileToken = "t0", FilePath = path }, CancellationToken.None);

        // The preview still reaches the grid…
        var batch = frames.For(first.PreviewExecutionId!).Single(f => f.Kind == FrameKind.Batch);
        Assert.Equal(3, TestHost.ReadBatch(batch.Payload).Length);
        // …but the kept inspection no longer holds its rows (before: up to 16M characters each, for up to 2 hours).
        var kept = Assert.Single(services.Imports.Kept);
        Assert.Empty(kept.Preview);
        Assert.Equal(3, kept.RowCount);

        // Before: inspections were pruned only when one was read, never when a new one was stored.
        for (var i = 1; i <= 6; i++)
            await services.Imports.InspectAsync(new ImportInspectParams { FileToken = $"t{i}", FilePath = path }, CancellationToken.None);
        Assert.Equal(Core.Import.ImportService.KeepCount, services.Imports.Kept.Count);
        Assert.DoesNotContain(services.Imports.Kept, k => k.Id == first.InspectionId);
    }

    // ------------------------------------------------------------------ H12: DuckDB

    [Theory]
    [InlineData(1L << 30, 256L << 20)]   // 1 GiB: the floor
    [InlineData(4L << 30, 512L << 20)]   // an eighth
    [InlineData(8L << 30, 1L << 30)]
    [InlineData(16L << 30, 2L << 30)]
    [InlineData(64L << 30, 2L << 30)]    // the ceiling (was 16 GiB: a quarter)
    public void Each_duckdb_instance_gets_an_eighth_of_memory_between_256_mib_and_2_gib(long total, long limit) =>
        Assert.Equal(limit, DuckDbInstances.MemoryLimitFor(total));

    [Fact]
    public void The_shipped_duckdb_limit_follows_the_rule() =>
        Assert.Equal(DuckDbInstances.MemoryLimitFor(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes), DuckDbInstances.MemoryLimitBytes);

    [Fact]
    public async Task A_duckdb_file_entry_goes_when_its_last_connection_closes_not_at_the_next_open()
    {
        await using var h = new FileEngines.DuckDbHost();
        var path = h.NewDatabase();
        var grant = FileEngines.DuckDbHost.Grant(path, FileAccessMode.ReadWrite);
        var a = await DuckDbInstances.OpenAsync(h.AppData, grant, CancellationToken.None);
        var b = await DuckDbInstances.OpenAsync(h.AppData, grant, CancellationToken.None);
        Assert.True(DuckDbInstances.Tracks(grant.Identity));
        await a.DisposeAsync();
        Assert.True(DuckDbInstances.Tracks(grant.Identity)); // b still has it open
        await b.DisposeAsync();
        Assert.False(DuckDbInstances.Tracks(grant.Identity));
    }

    // ------------------------------------------------------------------ M7: Oracle trust wallet

    string CaFile(int count)
    {
        var pem = new System.Text.StringBuilder();
        for (var i = 0; i < count; i++)
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest($"CN=Test CA {i}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            pem.Append(cert.ExportCertificatePem()).Append('\n');
        }
        var path = Path.Combine(_dir, $"ca-{Guid.NewGuid():N}.pem");
        File.WriteAllText(path, pem.ToString());
        return path;
    }

    [Fact]
    public void The_oracle_trust_wallet_disposes_the_certificates_it_read()
    {
        var provider = new OracleProvider(Path.Combine(_dir, "app"));
        X509Certificate2Collection? read = null;
        OracleProvider.TrustWalletRead.Value = roots => read = roots;
        try
        {
            var dir = provider.TrustWallet(new Profile { Id = "p", Name = "n", Engine = Engine.Oracle, CaPath = CaFile(2) });
            Assert.True(File.Exists(Path.Combine(dir!, "ewallet.pem")));
            Assert.Equal(2, read!.Count);
            // Before: each kept its native handle until finalized, on every connection string build.
            Assert.All(read, c => Assert.Equal(IntPtr.Zero, c.Handle));
        }
        finally { OracleProvider.TrustWalletRead.Value = null; }
    }

    // ------------------------------------------------------------------ M8: SSH, pldebugger, trace, debug

    static Profile SshProfile(SshAuthKind auth, string? keyPath = null)
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return new Profile
        {
            Id = "p", Name = "n", Engine = Engine.Pg, Host = "db.internal", TimeoutS = 3,
            Ssh = new SshSettings { Host = "127.0.0.1", Port = port, Username = "me", Auth = auth, KeyPath = keyPath },
        };
    }

    static bool Disposed(object o)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
            if (t.GetField("_isDisposed", BindingFlags.Instance | BindingFlags.NonPublic) is { FieldType.Name: "Boolean" } f) return (bool)f.GetValue(o)!;
        throw new InvalidOperationException($"{o.GetType().Name} has no _isDisposed field to read");
    }

    [Fact]
    public async Task A_cancelled_ssh_open_disposes_its_client_and_key_file()
    {
        var keyPath = Path.Combine(_dir, "id_rsa");
        using (var rsa = RSA.Create(2048)) await File.WriteAllTextAsync(keyPath, rsa.ExportRSAPrivateKeyPem());
        foreach (var profile in new[] { SshProfile(SshAuthKind.Password), SshProfile(SshAuthKind.PrivateKey, keyPath) })
        {
            await using var mgr = new SshTunnelManager(new KnownHosts(Path.Combine(_dir, "kh")), Log.Null);
            var made = new List<IDisposable>();
            SshTunnelManager.Created.Value = made.Add;
            try
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                // A value no other test's log line holds: the open registers it with the process-wide log scrubber, and a
                // common word such as "secret" would then be masked in every later test's log (DiagnosticsTests).
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mgr.OpenTemporaryAsync(profile, "zq-ssh-cancel-pw-7", "db.internal", 5432, cts.Token));
            }
            finally { SshTunnelManager.Created.Value = null; }
            var client = Assert.Single(made.OfType<Renci.SshNet.SshClient>());
            // Before: a cancel matched no catch, so the client (socket, keep-alive timer) stayed undisposed.
            Assert.Throws<ObjectDisposedException>(() => client.Connect());
            if (profile.Ssh!.Auth == SshAuthKind.PrivateKey) Assert.True(Disposed(Assert.Single(made.OfType<Renci.SshNet.PrivateKeyFile>())));
        }
    }

    [Fact]
    public async Task Pldebugger_closes_the_target_when_the_control_connection_cannot_open()
    {
        var target = new FakeDbConnection((_, _) => Task.FromResult(FakeResult.None));
        var opens = 0;
        Task<DbConnection> Open(CancellationToken ct) =>
            Interlocked.Increment(ref opens) == 1 ? Task.FromResult<DbConnection>(target) : throw new TimeoutException("no second connection");
        // Before: the target (a dedicated, never pooled connection) stayed open.
        await Assert.ThrowsAsync<TimeoutException>(() => new PlDebugger().AttachAsync(Open, 1, "SELECT f()", _ => { }, "d1", CancellationToken.None));
        Assert.Equal(1, target.DisposeCount);
    }

    sealed class CheckFails : ITraceProvider
    {
        public Task<CapabilityInfo> CheckAsync(DbConnection connection, CancellationToken ct) => throw new TimeoutException("the check timed out");
        public Task StartAsync(DbConnection control, string sessionName, int spid, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<TraceEvent>> PollAsync(DbConnection control, string sessionName, long afterSeq, CancellationToken ct) => Task.FromResult<IReadOnlyList<TraceEvent>>([]);
        public Task StopAsync(DbConnection control, string sessionName, CancellationToken ct) => Task.CompletedTask;
        public Task DropOrphansAsync(DbConnection control, string prefix, CancellationToken ct) => Task.CompletedTask;
    }

    static (Host.Services Services, FakeDbProvider Provider, string Sid) FakeSession(Action<FakeDbProvider> setup)
    {
        var provider = new FakeDbProvider();
        setup(provider);
        var services = Host.Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Core.Sessions.ProviderRegistry([provider]));
        var profile = services.Profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        var sid = services.Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x", Database = "db" }).SessionId;
        return (services, provider, sid);
    }

    [Fact]
    public async Task A_trace_whose_check_throws_returns_its_control_connection_and_unpins_the_session()
    {
        var (services, _, sid) = FakeSession(p => p.Trace = new CheckFails());
        await using var _ = services;
        await Assert.ThrowsAsync<TimeoutException>(() => services.Trace.StartAsync(new TraceStartParams { SessionId = sid }, CancellationToken.None));
        var s = services.Sessions.Get(sid);
        Assert.False(s.TracePinned);
        var pool = services.Sessions.PoolFor(s);
        // Before: the borrowed control stayed leased and the session stayed pinned for a trace that never started.
        Assert.Equal(pool.Total, pool.IdleCount);
    }

    sealed class TrackingDebugger : IDebugProvider
    {
        public readonly List<Session> Sessions = [];
        public Task<CapabilityInfo> CheckAsync(DbConnection connection, CancellationToken ct) => Task.FromResult(CapabilityInfo.Yes);

        public Task<IDebugSession> AttachAsync(Func<CancellationToken, Task<DbConnection>> open, long functionOid, string callSql, Action<DebugEvent> onEvent, string debugId, CancellationToken ct)
        {
            var s = new Session();
            lock (Sessions) Sessions.Add(s);
            return Task.FromResult<IDebugSession>(s);
        }

        public sealed class Session : IDebugSession
        {
            public int Disposed;
            public Task SetBreakpointAsync(long functionOid, int line, CancellationToken ct) => Task.CompletedTask;
            public Task DropBreakpointAsync(long functionOid, int line, CancellationToken ct) => Task.CompletedTask;
            public Task StepAsync(DebugStepKind kind, CancellationToken ct) => Task.CompletedTask;
            public Task<string> GetSourceAsync(long functionOid, CancellationToken ct) => Task.FromResult("");
            public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposed); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    public async Task Closing_a_tab_detaches_its_debug_sessions_and_leaves_other_tabs_alone()
    {
        var debugger = new TrackingDebugger();
        var (services, _, sid) = FakeSession(p => p.Debugger = debugger);
        await using var _ = services;
        var other = services.Sessions.Open(new SessionOpenParams { ProfileId = services.Sessions.Get(sid).Profile.Id, Secret = "x", Database = "db" }).SessionId;
        var mine = await services.Debug.AttachAsync(new DebugAttachParams { SessionId = sid, FunctionOid = 1, CallSql = "SELECT 1" }, CancellationToken.None);
        var theirs = await services.Debug.AttachAsync(new DebugAttachParams { SessionId = other, FunctionOid = 1, CallSql = "SELECT 1" }, CancellationToken.None);

        // Before: the debug session (two dedicated connections, its target waiting inside the function) outlived its tab.
        await services.Sessions.CloseAsync(new SessionCloseParams { SessionId = sid });
        await Until(() => debugger.Sessions[0].Disposed == 1, "the closed tab's debug session was not detached");
        Assert.Equal("notFound", (await Assert.ThrowsAsync<QuerithmException>(() => services.Debug.StepAsync(new DebugStepParams { DebugId = mine.DebugId!, Kind = DebugStepKind.Into }, CancellationToken.None))).Code);
        Assert.Equal(0, debugger.Sessions[1].Disposed);
        await services.Debug.StepAsync(new DebugStepParams { DebugId = theirs.DebugId!, Kind = DebugStepKind.Into }, CancellationToken.None);
    }

    // ------------------------------------------------------------------ M12: refactor definitions

    /// <summary>
    /// The SQLite pre-filter is exact only if every non-ASCII character that OrdinalIgnoreCase folds onto an ASCII letter is
    /// let through; this checks the list against the runtime's own case table (today it folds none).
    /// </summary>
    [Fact]
    public void Every_non_ascii_character_that_ignores_case_onto_an_ascii_letter_is_let_through()
    {
        var found = new List<char>();
        for (var c = (char)0x80; c < char.MaxValue; c++)
        {
            if (char.IsSurrogate(c)) continue;
            for (var a = 'a'; a <= 'z'; a++)
                if (string.Equals(c.ToString(), a.ToString(), StringComparison.OrdinalIgnoreCase)) { found.Add(c); break; }
        }
        Assert.All(found, c => Assert.Contains(c, MetadataStore.AsciiFoldingExceptions));
    }

    public static TheoryData<string> Needles => new() { "users", "USERS", "id", "straße", "Ünïcode", "Ōrders", "ıd" };

    [Theory]
    [MemberData(nameof(Needles))]
    public void Definitions_containing_a_name_are_the_same_as_filtering_all_of_them(string needle)
    {
        var store = new MetadataStore(LocalStore.InMemory());
        string?[] texts =
        [
            "CREATE VIEW v AS SELECT * FROM users", "CREATE VIEW v AS SELECT * FROM [Users]", "SELECT * FROM UsersArchive", "SELECT * FROM uſers",
            "SELECT ID FROM t", "SELECT ıd FROM t", "SELECT * FROM STRASSE", "SELECT * FROM straße", "SELECT * FROM STRAßE", "SELECT * FROM ünïcode",
            "SELECT * FROM ÜNÏCODE", "SELECT * FROM ōrders", "SELECT * FROM ŌRDERS", "SELECT * FROM orders", "SELECT 1", null,
            "x\0users", "",
        ];
        store.CacheDefinitions("p", "db", texts.Select((t, i) => ((long)i + 1, t)));
        bool Keep(string def) => RefText.ContainsWord(def, needle);
        var expected = store.Definitions("p", "db").Where(kv => kv.Value == null || Keep(kv.Value)).OrderBy(kv => kv.Key).ToList();
        var actual = store.DefinitionsContaining("p", "db", needle, Keep).OrderBy(kv => kv.Key).ToList();
        Assert.Equal(expected, actual);
        Assert.Contains(actual, kv => kv.Value == null); // encrypted ones still come back (their "cannot be checked")
    }
}
