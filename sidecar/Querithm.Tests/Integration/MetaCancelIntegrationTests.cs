using Querithm.Contract;
using Querithm.Core;
using Querithm.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// The status bar's Cancel on Script as / Modify / Count rows (meta.cancel) against the fixture's server engines
/// (QUERITHM_IT=1), with the cancel sent first (it may overtake its call): the call ends as cancelled before it borrows a
/// connection, and the next call on the same session answers normally. In-process engines: MetaCancelFileEngineTests; a
/// call stopped mid-way: SQL Server's table script below, and CancelRecoveryTests on fake servers.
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

        /// <summary>
        /// Regression (CI run 50964772927, 2026-12-22): Script as ▸ CREATE waits behind another session's schema lock and is
        /// cancelled. The connection must be free again soon after: one left half closed held its pool slot for good and
        /// refused every kill of the activity monitor (querithmReconnecting) until Querithm was restarted.
        /// </summary>
        [IntegrationFact]
        public async Task A_script_cancelled_behind_a_schema_lock_gives_its_connection_back()
        {
            await using var h = new TestHost();
            var (_, sid) = await h.OpenMssqlAsync("tempdb");
            var (_, holder) = await h.OpenMssqlAsync("tempdb");
            await h.RunAsync(sid, "DROP TABLE IF EXISTS dbo.q_cancel_held; CREATE TABLE dbo.q_cancel_held (id int PRIMARY KEY);");
            await h.RunAsync(holder, "BEGIN TRAN; ALTER TABLE dbo.q_cancel_held ADD held int NULL;");
            var session = h.Services.Sessions.Get(sid);
            var pool = h.Services.Sessions.PoolFor(session);
            var table = new ObjectRef { Schema = "dbo", Name = "q_cancel_held", Kind = ObjectKind.Table };

            var script = h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = table, Kind = ScriptKind.Create, CancelId = "held" });
            await Task.Delay(1_000); // it waits on the lock by now
            Assert.False(script.IsCompleted);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.True((await h.Rpc.MetaCancel(new CallCancelParams { CancelId = "held" })).Cancelled);
            Assert.Equal("cancelled", (await Assert.ThrowsAsync<QuerithmException>(() => script)).Code);
            // Well before the 10 s after which the RPC answers whether or not the read stopped (measured: 0.05 s at most).
            Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"took {sw.Elapsed}");

            // The lock is still held (by a connection of the other tab's own profile): only the cancel can have ended the read.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((pool.Total != pool.IdleCount || h.Services.Sessions.Registry.HasReconnected()) && DateTime.UtcNow < deadline) await Task.Delay(100);
            Assert.False(h.Services.Sessions.Registry.HasReconnected());
            Assert.Equal(pool.Total, pool.IdleCount); // idle again, or dropped when SMO left a reader open: never still in use
            Assert.NotNull(h.Services.Sessions.Get(holder).Pinned);

            await h.RunAsync(holder, "ROLLBACK;");
            var after = await h.Rpc.MetaScript(new ScriptParams { SessionId = sid, Object = table, Kind = ScriptKind.Create });
            Assert.Contains("CREATE TABLE [dbo].[q_cancel_held]", after.Sql);
            Assert.DoesNotContain("held] [int] NULL", after.Sql);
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
