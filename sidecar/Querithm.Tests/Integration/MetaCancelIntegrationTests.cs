using Querithm.Contract;
using Querithm.Core;
using Querithm.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// The status bar's Cancel on Script as / Modify / Count rows (meta.cancel) against the fixture's server engines
/// (QUERITHM_IT=1), with the cancel sent first (it may overtake its call): the call ends as cancelled before it borrows a
/// connection, and the next call on the same session answers normally. In-process engines: MetaCancelFileEngineTests; a
/// call stopped mid-way (fake servers only): CancelRecoveryTests.
/// </summary>
public class MetaCancelIntegrationTests
{
    static async Task AssertCancelledThenNormal(RpcServer rpc, Services services, string sid, ObjectRef table)
    {
        Task Script(string? id) => rpc.MetaScript(new ScriptParams { SessionId = sid, Object = table, Kind = ScriptKind.SelectTop, CancelId = id });
        Task Counts(string? id) => rpc.MetaRowCounts(new RowCountsParams { SessionId = sid, ObjectIds = [1], CancelId = id });
        Task Dependencies(string? id) => rpc.MetaDependencies(new DefinitionParams { SessionId = sid, Object = table, CancelId = id });
        foreach (var (name, call) in new (string, Func<string?, Task>)[] { ("script", Script), ("rowCounts", Counts), ("dependencies", Dependencies) })
        {
            var id = "it-" + name + "-" + Guid.NewGuid().ToString("N")[..8];
            await rpc.MetaCancel(new CallCancelParams { CancelId = id });
            Assert.Equal("cancelled", (await Assert.ThrowsAsync<QuerithmException>(() => call(id))).Code);
            await call(null);
        }
        Assert.Equal(0, services.Calls.Running);
    }

    [Collection("mssql")]
    public class SqlServer
    {
        [IntegrationFact]
        public async Task Cancelled_metadata_calls_end_and_the_session_answers_after()
        {
            await using var h = new TestHost();
            var (_, sid) = await h.OpenMssqlAsync("tempdb");
            await h.RunAsync(sid, "DROP TABLE IF EXISTS dbo.q_cancel; CREATE TABLE dbo.q_cancel (id int PRIMARY KEY);");
            await AssertCancelledThenNormal(h.Rpc, h.Services, sid, new ObjectRef { Schema = "dbo", Name = "q_cancel", Kind = ObjectKind.Table });
        }
    }

    public class Postgres
    {
        [IntegrationFact]
        public async Task Cancelled_metadata_calls_end_and_the_session_answers_after()
        {
            await using var h = new TestHost();
            var (_, sid) = await h.OpenPgAsync();
            await h.RunAsync(sid, "DROP TABLE IF EXISTS q_cancel; CREATE TABLE q_cancel (id int PRIMARY KEY);");
            await AssertCancelledThenNormal(h.Rpc, h.Services, sid, new ObjectRef { Schema = "public", Name = "q_cancel", Kind = ObjectKind.Table });
        }
    }

    public class MySql
    {
        [IntegrationTheory]
        [MemberData(nameof(MySqlIntegrationTests.Products), MemberType = typeof(MySqlIntegrationTests))]
        public async Task Cancelled_metadata_calls_end_and_the_session_answers_after(string product)
        {
            var (h, _, sid) = await MySqlIntegrationTests.OpenAsync(product);
            await using var _ = h;
            await MySqlIntegrationTests.Run(h, sid, "DROP TABLE IF EXISTS q_cancel; CREATE TABLE q_cancel (id int PRIMARY KEY);");
            await AssertCancelledThenNormal(h.Rpc, h.Services, sid, new ObjectRef { Schema = MySqlIntegrationTests.Db(product), Name = "q_cancel", Kind = ObjectKind.Table });
        }
    }

    public class Oracle
    {
        [IntegrationFact]
        public async Task Cancelled_metadata_calls_end_and_the_session_answers_after()
        {
            await using var h = new TestHost(TestOracle.Supported(Directory.CreateTempSubdirectory("qora-cancel-").FullName));
            var saved = await h.Rpc.ProfileSave(new Profile
            {
                Id = "", Name = "ora-cancel", Engine = Engine.Oracle, Host = "127.0.0.1", Port = OracleIntegrationTests.Port, Auth = AuthKind.Password,
                Username = OracleIntegrationTests.AppUser, DatabaseDefault = OracleIntegrationTests.Service, TlsMode = TlsMode.Disable, TimeoutS = 30,
            });
            var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, Secret = FixtureSecrets.Password("oracle") })).SessionId;
            await h.RunAsync(sid, "BEGIN EXECUTE IMMEDIATE 'DROP TABLE q_cancel'; EXCEPTION WHEN OTHERS THEN NULL; END;");
            await h.RunAsync(sid, "CREATE TABLE q_cancel (id NUMBER PRIMARY KEY)");
            await AssertCancelledThenNormal(h.Rpc, h.Services, sid, new ObjectRef { Schema = OracleIntegrationTests.AppUser.ToUpperInvariant(), Name = "Q_CANCEL", Kind = ObjectKind.Table });
        }
    }
}
