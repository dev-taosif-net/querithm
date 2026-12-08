using System.Diagnostics;
using Querithm.Contract;
using Querithm.Intelligence.ClickHouse;
using Querithm.Providers.ClickHouse;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5: signature help for ClickHouse's built-in functions comes from the fixture's own <c>system.functions</c> (26.8,
/// QUERITHM_IT=1), read by the first metadata refresh — not when the session opens — and the read's time (§14 note).
/// </summary>
public sealed class ClickHouseBuiltinsIntegrationTests(ITestOutputHelper output)
{
    [IntegrationFact]
    public async Task Signature_help_shows_the_servers_own_signatures_after_the_first_refresh()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var profileId = h.Services.Sessions.All.Single().Profile.Id;
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profileId, Database = TestClickHouse.Database, SessionId = sid, Full = true });
        await h.Services.Metadata.WaitAsync(profileId, TestClickHouse.Database);
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = TestClickHouse.Database, SessionId = sid });
        Assert.StartsWith("ClickHouse 26.8", snap.ServerVersion);
        Assert.True(ClickHouseBuiltins.For(snap.ServerVersion)?.Count > 1000, "the server's functions were read");

        async Task<SignatureHelp> Help(string text) => await h.Rpc.LangSignature(new SignatureParams
        {
            DocId = "ch-sig", Text = text, Offset = text.Length, Dialect = Dialect.ClickHouse, ProfileId = profileId, Database = TestClickHouse.Database, SessionId = sid,
        });
        var interval = await Help("SELECT toStartOfInterval(now(), ");
        Assert.Contains(interval.Signatures, s => s.Label == "toStartOfInterval(value, INTERVAL x unit, [time_zone])");
        Assert.Equal(1, interval.ActiveParameter);
        var map = Assert.Single((await Help("SELECT arrayMap(")).Signatures);
        Assert.Equal("arrayMap(func, arr)", map.Label);
        Assert.Contains("lambda", map.Documentation, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty((await Help("SELECT COUNT(")).Signatures); // case-insensitive on the server
        Assert.Empty((await Help("SELECT Count(")).Signatures);   // only its listed spellings
        // Completion still answers with the built-ins in its rules.
        const string text = "SELECT  FROM system.one";
        await h.Rpc.LangComplete(new CompleteParams { DocId = "ch-c", Text = text, Offset = 7, Dialect = Dialect.ClickHouse, ProfileId = profileId, Database = TestClickHouse.Database, SessionId = sid });
    }

    /// <summary>§14 note: how long reading system.functions takes on the fixture (once per server version and process).</summary>
    [IntegrationFact]
    public async Task Measure_the_system_functions_read()
    {
        var provider = new ClickHouseProvider();
        await using var c = await provider.OpenAsync(TestClickHouse.Http() with { Id = "m" }, TestClickHouse.Password(), null, null, CancellationToken.None);
        var times = new List<double>();
        var reads = new List<double>();
        var count = 0;
        for (var i = 0; i < 7; i++)
        {
            var sw = Stopwatch.StartNew();
            var rows = await ClickHouseFunctions.ReadAsync(c, CancellationToken.None);
            reads.Add(sw.Elapsed.TotalMilliseconds);
            var routines = ClickHouseBuiltins.Parse(rows);
            times.Add(sw.Elapsed.TotalMilliseconds);
            count = routines.Count;
            Assert.True(rows.Count > 1000);
        }
        times.Sort();
        reads.Sort();
        output.WriteLine($"system.functions read + parse: median {times[3]:F0} ms (read alone {reads[3]:F0} ms), min {times[0]:F0} ms, max {times[^1]:F0} ms; {count} routines");
        Assert.True(times[3] < ClickHouseFunctions.Limit.TotalMilliseconds);
    }
}
