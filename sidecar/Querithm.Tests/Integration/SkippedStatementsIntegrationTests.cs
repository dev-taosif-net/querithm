using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Execution;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests.Integration;

/// <summary>
/// SQL Server passes over statements while SET NOEXEC, PARSEONLY or FMTONLY is ON, Querithm's own too: a question that gets
/// no answer says nothing about the transaction, and a COMMIT that was passed over committed nothing (QUERITHM_IT=1).
/// </summary>
public sealed class SkippedStatementsIntegrationTests
{
    static (IDbProvider Provider, Profile Profile, string Secret) Server { get; } = RightRowIntegrationTests.Server("mssql");

    static async Task<object?> Scalar(System.Data.Common.DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    [IntegrationTheory]
    [InlineData("SET NOEXEC ON", "SET NOEXEC OFF")]
    [InlineData("SET PARSEONLY ON", "SET PARSEONLY OFF")]
    [InlineData("SET FMTONLY ON", "SET FMTONLY OFF")]
    [InlineData("SET SHOWPLAN_XML ON", "SET SHOWPLAN_XML OFF")]
    [InlineData("SET SHOWPLAN_ALL ON", "SET SHOWPLAN_ALL OFF")]
    public async Task A_transaction_left_open_under_a_setting_that_skips_statements_stays_with_its_tab(string on, string off)
    {
        await using var h = new TestHost();
        var (profile, sid) = await h.OpenMssqlAsync("tempdb");
        var s = h.Services.Sessions.Get(sid);
        await using var outside = await Server.Provider.OpenAsync(Server.Profile, Server.Secret, "tempdb", null, CancellationToken.None);
        await Scalar(outside, "DROP TABLE IF EXISTS dbo.q_skip; CREATE TABLE dbo.q_skip (id int)");
        try
        {
            var (done, _, _) = await h.RunAsync(sid, $"BEGIN TRAN; INSERT dbo.q_skip VALUES (1)\nGO\n{on}");
            Assert.Equal(ExecState.Done, done.State);
            Assert.Equal(TxState.Unknown, s.TxState);
            Assert.NotNull(s.Pinned); // no other tab gets a connection with this transaction, or with this setting

            // Another tab of the same profile works on a connection of its own.
            var other = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = profile.Id, Database = "tempdb" })).SessionId;
            var (_, batches, _) = await h.RunAsync(other, "SELECT @@TRANCOUNT AS n");
            Assert.Equal(0, ((Apache.Arrow.Int32Array)Assert.Single(batches).Column(0)).GetValue(0));

            // The server passes over the COMMIT without an error: it is told, and the transaction is still there.
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => h.Rpc.TxCommit(new SessionRef { SessionId = sid }));
            Assert.Equal(SqlServerTransactions.CommitSkipped, refused.Message);
            Assert.Equal(TxState.Unknown, s.TxState);

            await h.RunAsync(sid, off);
            Assert.Equal(TxState.Open, s.TxState);
            await h.Rpc.TxCommit(new SessionRef { SessionId = sid });
            Assert.Equal(TxState.None, s.TxState);
            Assert.Equal(1, Convert.ToInt32(await Scalar(outside, "SET LOCK_TIMEOUT 5000; SELECT COUNT(*) FROM dbo.q_skip")));
        }
        finally
        {
            await h.Rpc.SessionClose(new SessionCloseParams { SessionId = sid });
            await Scalar(outside, "DROP TABLE IF EXISTS dbo.q_skip");
        }
    }

    /// <summary>
    /// The server applies SET PARSEONLY while it parses the batch, under SHOWPLAN and in a branch that never runs too, and then
    /// only parses the SET SHOWPLAN_XML OFF: the connection would pass over everything after it. NOEXEC and FMTONLY are only
    /// planned there, so a text with them keeps its plan and the connection works on.
    /// </summary>
    [IntegrationFact]
    public async Task An_estimated_plan_never_leaves_a_connection_that_skips_statements()
    {
        await using var c = await Server.Provider.OpenAsync(Server.Profile, Server.Secret, "tempdb", null, CancellationToken.None);
        var plans = new SqlServerPlans();
        foreach (var refused in new[] { "SET PARSEONLY ON", "SELECT 1 AS a;\nIF 1 = 0 SET NOCOUNT, PARSEONLY ON" })
        {
            var ex = await Assert.ThrowsAsync<NotSupportedException>(() => plans.GetPlanAsync(c, refused, PlanMode.Estimated, CancellationToken.None));
            Assert.Equal(SqlServerPlans.ParseOnlyRefusal, ex.Message);
            Assert.Equal(1, await Scalar(c, "SELECT 1"));
        }
        foreach (var planned in new[] { "SET PARSEONLY OFF;\nSELECT name FROM sys.objects", "SELECT name FROM sys.objects;\nSET NOEXEC ON", "SET FMTONLY ON\nGO\nSELECT name FROM sys.objects" })
        {
            Assert.NotEmpty((await plans.GetPlanAsync(c, planned, PlanMode.Estimated, CancellationToken.None)).Plan!.Statements);
            Assert.Equal(1, await Scalar(c, "SELECT 1"));
        }
    }
}
