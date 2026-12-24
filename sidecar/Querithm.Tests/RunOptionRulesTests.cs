using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Host;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// Phase D8, slice S7: the options of a run that only Cassandra has (consistency levels, tracing). Every other engine refuses a
/// value with a reason, and takes a run without them as it always did.
/// </summary>
public sealed class RunOptionRulesTests
{
    [Fact]
    public void Only_Cassandra_takes_a_level_or_a_trace()
    {
        var dir = Directory.CreateTempSubdirectory("qcas-options-").FullName;
        try
        {
            var providers = EngineSetup.Providers(dir).ToArray();
            Assert.Equal(Enum.GetValues<Engine>().Order(), providers.Select(p => p.Engine).Order());
            Assert.All(providers, p =>
            {
                // Without them, or with tracing switched off, a run is as before on every engine.
                RunOptionRules.Check(new ExecuteOptions(), p.Traits);
                RunOptionRules.Check(new ExecuteOptions { Tracing = false }, p.Traits);
                Assert.Equal(p.Engine == Engine.Cassandra, p.Traits.ConsistencyAndTracing);
                ExecuteOptions[] asked = [new() { Consistency = "QUORUM" }, new() { SerialConsistency = "SERIAL" }, new() { Tracing = true }];
                if (p.Engine == Engine.Cassandra) { foreach (var o in asked) RunOptionRules.Check(o, p.Traits); return; }
                foreach (var o in asked.Append(new() { Consistency = "" }))
                {
                    var refused = Assert.Throws<QuerithmException>(() => RunOptionRules.Check(o, p.Traits));
                    Assert.Equal("unsupported", refused.Code);
                    Assert.StartsWith(p.Traits.Name + " ", refused.Message);
                    Assert.Contains("Only Cassandra", refused.Message);
                }
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The names are exact: <c>CqlConsistencies.Parse</c> would take more. The value itself is never repeated to the user or a log.</summary>
    [Theory]
    [InlineData("SERIAL", null)]
    [InlineData("LOCAL_SERIAL", null)]
    [InlineData("quorum", null)]
    [InlineData("QUORUM ", null)]
    [InlineData("", null)]
    [InlineData("0x0004", null)]
    [InlineData(null, "QUORUM")]
    [InlineData(null, "serial")]
    [InlineData(null, "")]
    public void An_unknown_level_is_refused(string? level, string? serial)
    {
        var refused = Assert.Throws<QuerithmException>(() => RunOptionRules.Check(new ExecuteOptions { Consistency = level, SerialConsistency = serial }, new CassandraProvider().Traits));
        Assert.Equal(("invalid", level != null ? "The consistency level must be one of LOCAL_ONE, ONE, TWO, THREE, LOCAL_QUORUM, QUORUM, EACH_QUORUM, ALL, ANY." : "The serial consistency level must be SERIAL or LOCAL_SERIAL."),
            (refused.Code, refused.Message));
    }

    /// <summary>A profile, a run and the client have one list.</summary>
    [Fact]
    public void The_levels_of_a_run_are_the_clients() => Assert.Equal(CassandraConnections.ConsistencyNames, ProfileRules.ConsistencyLevels);

    /// <summary>Through the RPC, on a production profile: refused before the guard asks and before anything is sent.</summary>
    [Fact]
    public async Task A_refused_option_sends_nothing()
    {
        await using var server = new FakeCassandraServer();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(TestCassandra.Fake(server, "ks") with { Environment = EnvironmentKind.Prod }, FakeCassandraServer.Password);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "TRUNCATE t", Options = new() { Consistency = "MOST" } }));
        Assert.Equal("invalid", ex.Code);
        Assert.Empty(server.Statements);
    }
}
