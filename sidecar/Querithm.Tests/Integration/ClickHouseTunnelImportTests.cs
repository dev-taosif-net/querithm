using Apache.Arrow;
using Querithm.Contract;
using Querithm.Providers.ClickHouse;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5 (QUERITHM_IT=1): ClickHouse through the fixture's SSH bastion with the certificate checked against the name the
/// bastion dials (the URL keeps it, only the sockets go to the forward), cancel through the tunnel, a dropped tunnel; and
/// the measurement behind the import refusal: an INSERT that fails part-way leaves the blocks it already stored.
/// </summary>
[Collection("ssh")]
public sealed class ClickHouseTunnelImportTests
{
    static string KeyFile(string name) => FixtureSecrets.FixtureFile(Path.Combine("ssh", name));

    static SshSettings Bastion() => new() { Host = "127.0.0.1", Port = 22220, Username = "querithm", Auth = SshAuthKind.PrivateKey, KeyPath = KeyFile("test_ed25519") };

    /// <summary>The server as the bastion sees it: the compose service name (in the certificate) and the container's HTTPS port.</summary>
    static async Task<Profile> ViaSshAsync() => (await TestClickHouse.HttpsAsync()) with { Name = "ch via SSH", Host = "clickhouse", Port = 8443, Ssh = Bastion() };

    static string Text(RecordBatch b, string name) => ((StringArray)b.Column(b.Schema.GetFieldIndex(name))).GetString(0);

    [IntegrationFact]
    public async Task Verify_full_through_the_bastion_checks_the_real_name_and_cancel_and_a_dropped_tunnel_recover()
    {
        await using var h = new TestClickHouse.Host();
        var p = await h.Rpc.ProfileSave(await ViaSshAsync());
        var first = await h.Rpc.ProfileTest(new ProfileTestParams { ProfileId = p.Id, Secret = TestClickHouse.Password() });
        if (first.UntrustedHostKey is { } key) await h.Rpc.SshTrustHostKey(key);
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { ProfileId = p.Id, Secret = TestClickHouse.Password() });
        Assert.True(test.Ok, test.Error);
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestClickHouse.Password() })).SessionId;
        var run = await h.RunAsync(sid, "SELECT currentUser() AS u");
        Assert.True(run.Done.State == ExecState.Done, run.Why);
        Assert.Equal("querithm", Text(run.Batches.Single().Batch, "u"));

        // Cancel through the tunnel: the KILL QUERY goes out on a connection of its own through the same forward.
        const string heavy = "SELECT sum(cityHash64(number)) FROM numbers(100000000001)";
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = heavy });
        await ClickHouseIntegrationTests.WaitRunningAsync(heavy);
        await h.Rpc.QueryCancel(new ExecutionRef { ExecutionId = r.ExecutionId! });
        Assert.Equal(ExecState.Cancelled, (await h.Notifier.WaitDone(r.ExecutionId!, 30_000)).State);
        await ClickHouseIntegrationTests.WaitGoneAsync(heavy);

        // The bastion goes away: the next run opens a new tunnel.
        var (host, port, refusal) = h.Services.Sessions.Get(sid).Provider.TunnelTarget(p);
        Assert.Null(refusal);
        var tunnel = await h.Services.Sessions.Tunnels!.EnsureAsync(p, null, host, port, CancellationToken.None);
        tunnel.Dispose();
        var again = await h.RunAsync(sid, "SELECT currentUser() AS u");
        Assert.True(again.Done.State == ExecState.Done, again.Why);
    }

    [IntegrationFact]
    public async Task Through_the_bastion_a_name_outside_the_certificate_is_refused()
    {
        await using var h = new TestClickHouse.Host();
        // The bastion reaches the same server by its container alias "querithm-fixture-clickhouse-1", which the certificate does not name.
        var p = await h.Rpc.ProfileSave((await ViaSshAsync()) with { Name = "ch via SSH wrong name", Host = "querithm-fixture-clickhouse-1" });
        var first = await h.Rpc.ProfileTest(new ProfileTestParams { ProfileId = p.Id, Secret = TestClickHouse.Password() });
        if (first.UntrustedHostKey is { } key) await h.Rpc.SshTrustHostKey(key);
        var test = await h.Rpc.ProfileTest(new ProfileTestParams { ProfileId = p.Id, Secret = TestClickHouse.Password() });
        Assert.False(test.Ok);
        Assert.Equal(TlsCertReason.NameMismatch, test.UntrustedCertificate?.Reason);
    }

    /// <summary>
    /// Why import is refused (§16 "ClickHouse import"): ClickHouse stores an INSERT block by block with no transaction. One
    /// that fails part-way keeps what it wrote, and nothing in the error says how much — a client whose connection drops
    /// cannot learn it at all, and a retry would store those rows twice.
    /// </summary>
    [IntegrationFact]
    public async Task An_insert_that_fails_part_way_keeps_the_blocks_it_already_stored()
    {
        await TestClickHouse.ExecAsync("DROP TABLE IF EXISTS querithm.ch_partial SYNC");
        await TestClickHouse.ExecAsync("CREATE TABLE querithm.ch_partial (n UInt64) ENGINE = MergeTree ORDER BY n");
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var run = await h.RunAsync(sid, """
            INSERT INTO querithm.ch_partial SELECT number + throwIf(number = 50000, 'stop at 50000') FROM numbers(100000)
            SETTINGS max_block_size = 1000, max_insert_block_size = 1000, min_insert_block_size_rows = 1000, max_threads = 1
            """);
        Assert.Equal(ExecState.Failed, run.Done.State);
        Assert.Contains("stop at 50000", run.Done.Error?.Message);
        var stored = Convert.ToInt64(await TestClickHouse.ScalarAsync("SELECT count() FROM querithm.ch_partial"));
        Assert.InRange(stored, 1, 49_999);
        // The import RPCs refuse before any of that can happen.
        var caps = await h.Rpc.SessionCapabilities(new SessionRef { SessionId = sid });
        Assert.False(caps.Import.Available);
        Assert.Equal(ClickHouseUnavailable.ImportReason, caps.Import.Reason);
    }
}
