using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Sessions;
using Querithm.Intelligence.Cassandra;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// Phase D8: what the first version does not do, each with the exact text of docs/plans/cassandra.md §2, as the capabilities
/// give it to the webview and as the service answers a caller that asks all the same. The texts are written out here on
/// purpose: a test that compared a constant with itself would pass on any text.
/// </summary>
public sealed class CassandraRefusalTests
{
    const string Transactions = "Cassandra has no transactions that can be rolled back: each statement takes effect when it runs. Use BEGIN BATCH … APPLY BATCH to send writes together.";
    const string Plan = "Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in Messages to see what a query did.";
    const string GridEdit = "Grid edits are not available for Cassandra yet: UPDATE and INSERT create a row when none exists, the server does not say how many rows changed, and a failed set of edits cannot be undone.";
    const string Import = "Import into Cassandra is not available yet: rows with an existing key are overwritten without a warning, and a failed import cannot be undone.";
    const string SchemaCompare = "Schema compare is not available for Cassandra yet.";
    const string DataCompare = "Data compare is not available for Cassandra yet: rows are stored in token order, so two tables cannot be read side by side in key order.";
    const string References = "Find usages and rename are not available for Cassandra yet. Cassandra itself can rename only primary key columns and the fields of a type.";
    const string Monitor = "The activity monitor is not available for Cassandra yet: each node reports only its own activity.";

    [Fact]
    public async Task The_capabilities_give_every_reason()
    {
        await using var server = new FakeCassandraServer();
        await using var h = new TestCassandra.Host();
        var caps = await h.Rpc.SessionCapabilities(new SessionRef { SessionId = await h.OpenAsync(TestCassandra.Fake(server, "ks"), FakeCassandraServer.Password) });
        Assert.Equal((false, Transactions), (caps.Transactions.Available, caps.Transactions.Reason));
        Assert.Equal((false, Plan), (caps.EstimatedPlan.Available, caps.EstimatedPlan.Reason));
        Assert.Equal((false, Plan), (caps.ActualPlan.Available, caps.ActualPlan.Reason));
        Assert.Equal((false, GridEdit), (caps.DataEdit.Available, caps.DataEdit.Reason));
        Assert.Equal((false, Import), (caps.Import.Available, caps.Import.Reason));
        Assert.Equal((false, SchemaCompare), (caps.SchemaCompare.Available, caps.SchemaCompare.Reason));
        Assert.Equal((false, SchemaCompare), (caps.SchemaCompareApply.Available, caps.SchemaCompareApply.Reason));
        Assert.Equal((false, DataCompare), (caps.DataCompare.Available, caps.DataCompare.Reason));
        Assert.Equal((false, DataCompare), (caps.DataCompareApply.Available, caps.DataCompareApply.Reason));
        Assert.Equal((false, References), (caps.References.Available, caps.References.Reason));
        Assert.Equal((false, Monitor), (caps.Monitor.Available, caps.Monitor.Reason));
        Assert.False(caps.Trace.Available);
        Assert.False(caps.Debugger.Available);
        Assert.True(caps.ChangeDatabase.Available);
        Assert.Equal((NamespaceModel.Databases, "Apache Cassandra", "5.0.9"), (caps.Namespaces, caps.Product?.Name, caps.Product?.Version));
    }

    [Fact]
    public async Task The_sidecar_refuses_each_of_them_itself()
    {
        await using var server = new FakeCassandraServer();
        await using var h = new TestCassandra.Host();
        var profile = await h.Rpc.ProfileSave(TestCassandra.Fake(server, "ks"));
        var sid = await h.OpenAsync(profile, FakeCassandraServer.Password);
        var session = new SessionRef { SessionId = sid };
        async Task Refused(string reason, Func<Task> call)
        {
            var ex = await Assert.ThrowsAsync<QuerithmException>(call);
            Assert.Equal(reason, ex.Message);
            Assert.Contains(ex.Code, new[] { "unsupported", "compareUnsupported" });
        }
        await Refused(Transactions, () => h.Rpc.TxBegin(session));
        await Refused(Transactions, () => h.Rpc.TxCommit(session));
        await Refused(Transactions, () => h.Rpc.TxRollback(session));
        await Refused(Plan, () => h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT 1" }));
        await Refused(Plan, () => h.Rpc.PlanGet(new PlanParams { SessionId = sid, Sql = "SELECT 1", Mode = PlanMode.Actual, ConfirmedRun = true }));
        await Refused(GridEdit, () => h.Rpc.DataPreviewPatch(new GridPatchParams { SessionId = sid, ExecutionId = "x" }));
        await Refused(GridEdit, () => h.Rpc.DataApplyPatch(new GridPatchParams { SessionId = sid, ExecutionId = "x" }));
        await Refused(Import, () => h.Rpc.ImportCheckTarget(new ImportTargetParams { SessionId = sid, InspectionId = "x", Schema = "ks", Table = "t" }));
        await Refused(Import, () => h.Rpc.ImportRun(new ImportRunParams { SessionId = sid, InspectionId = "x", FileToken = "x", Schema = "ks", Table = "t" }));
        var side = new CompareSide { SessionId = sid, Database = "ks" };
        await Refused(SchemaCompare, () => h.Rpc.SchemaCompareRun(new SchemaCompareParams { Source = side, Target = side }));
        await Refused(SchemaCompare, () => h.Rpc.SchemaCompareExportModel(new SchemaExportParams { SessionId = sid, Database = "ks" }));
        var table = new DataCompareSide { SessionId = sid, Database = "ks", Table = "t" };
        await Refused(DataCompare, () => h.Rpc.DataCompareStart(new DataCompareParams { Source = table, Target = table }));
        var target = new RefactorTarget { Schema = "ks", Name = "t" };
        await Refused(References, () => h.Rpc.RefactorFindUsages(new FindUsagesParams { SessionId = sid, Target = target }));
        await Refused(References, () => h.Rpc.RefactorPreviewRename(new RenameParams { SessionId = sid, Target = target, NewName = "u" }));
        await Refused(Monitor, () => h.Rpc.MonitorStart(new MonitorStartParams { ProfileId = profile.Id }));
        Assert.Empty(server.Statements); // refused before anything was sent
    }

    /// <summary>A call that gets past the guard meets the same reason, never a half-working dialect.</summary>
    [Fact]
    public async Task The_refusing_services_throw_the_same_reason()
    {
        IDbProvider p = new CassandraProvider();
        var ct = CancellationToken.None;
        foreach (var call in new Func<Task>[]
        {
            () => p.Transactions.BeginAsync(null!, ct), () => p.Transactions.CommitAsync(null!, ct), () => p.Transactions.RollbackAsync(null!, ct),
            () => p.Transactions.SavepointAsync(null!, "s", ct), () => p.Transactions.RollbackToSavepointAsync(null!, "s", ct), () => p.Transactions.ReleaseSavepointAsync(null!, "s", ct),
        })
            Assert.Equal(Transactions, (await Assert.ThrowsAsync<NotSupportedException>(call)).Message);
        Assert.False(await p.Transactions.BeginReadOnlyAsync(null!, ct));
        Assert.Equal(TxState.None, await p.Transactions.StateAsync(null!, ct)); // anything else would cost the pool its connection
        Assert.Equal(GridEdit, Assert.Throws<NotSupportedException>(() => p.DataEdit.Quote("a")).Message);
        Assert.Equal(GridEdit, p.DataEdit.LockReason(new SnapColumn { Name = "a", Type = "int" }));
        Assert.Equal(Import, Assert.Throws<NotSupportedException>(() => p.Import.BlankIsNull("int")).Message);
        Assert.Null(p.Import.Loader);
        Assert.All(Enum.GetValues<PlanMode>(), m => Assert.Equal(Plan, p.Plans.Refusal("SELECT 1", m)));
        Assert.Equal([Feature.ChangeDatabase], Enum.GetValues<Feature>().Where(f => p.FeatureRefusal(f) == null));
        Assert.Null(p.SchemaCompare);
        Assert.Null(p.DataCompare);
        Assert.Null(p.References);
        Assert.Null(p.Activity);
        Assert.Null(p.Trace);
        Assert.Null(p.Debugger);
    }

    /// <summary>§8: what a profile may not ask for, each in one sentence that says what to choose.</summary>
    [Fact]
    public void A_profile_is_refused_with_what_to_choose_instead()
    {
        IDbProvider p = new CassandraProvider();
        var ok = new Profile { Id = "p", Name = "c", Engine = Engine.Cassandra, Host = "db.example.test", Auth = AuthKind.Password, Username = "u" };
        Assert.Null(ProfileRules.Check(ok, p));
        Assert.Null(ProfileRules.Check(ok with { Username = "" }, p)); // D9: a server without sign-in
        Assert.Null(ProfileRules.Check(ok with { Auth = AuthKind.None }, p));
        Assert.Equal([AuthKind.Password, AuthKind.None], p.Traits.AuthKinds);
        foreach (var auth in Enum.GetValues<AuthKind>().Except([AuthKind.Password, AuthKind.Sql, AuthKind.None]))
            Assert.Equal("Cassandra signs in with a user name and password, or without a sign-in.", ProfileRules.Check(ok with { Auth = auth }, p)?.Message);
        Assert.Null(ProfileRules.Check(ok with { Host = "::1" }, p));
        foreach (var host in new[] { "node1,node2", "node1, node2", "node1 node2", "node1;node2" })
            Assert.Equal("Querithm connects to one node. Enter one address.", ProfileRules.Check(ok with { Host = host }, p)?.Message);
        foreach (var mode in new[] { TlsMode.Prefer, TlsMode.Optional })
            Assert.Equal("There is no \"prefer TLS\" for Cassandra: choose Verify full, Verify CA, Require or Disable.", ProfileRules.Check(ok with { TlsMode = mode }, p)?.Message);
        foreach (var mode in new[] { TlsMode.Default, TlsMode.VerifyFull, TlsMode.VerifyCa, TlsMode.Require, TlsMode.Disable }) Assert.Null(ProfileRules.Check(ok with { TlsMode = mode }, p));
        Assert.Contains("Require mode", ProfileRules.Check(ok with { TrustCert = true }, p)?.Message);
    }

    /// <summary>The option's allowlist is Core's, the client's list is the provider's: a level in only one of them could be chosen and not saved, or saved and not used.</summary>
    [Fact]
    public void The_consistency_levels_a_profile_may_hold_are_the_clients()
    {
        IDbProvider p = new CassandraProvider();
        Profile With(string level) => new() { Id = "p", Name = "c", Engine = Engine.Cassandra, Host = "h", Auth = AuthKind.Password, Options = new() { [CassandraConnections.ConsistencyOption] = level } };
        foreach (var level in CassandraConnections.ConsistencyNames)
        {
            Assert.Null(ProfileRules.Check(With(level), p));
            Assert.Equal(level, CqlConsistencies.NameOf(CassandraConnections.SettingsOf(With(level), null, null).Consistency));
        }
        foreach (var level in Enum.GetValues<CqlConsistency>().Select(CqlConsistencies.NameOf).Except(CassandraConnections.ConsistencyNames).Append("").Append("local_one").Append("LOCAL_ONE "))
            Assert.NotNull(ProfileRules.Check(With(level), p));
    }

    /// <summary>What Core asks an engine once and builds on (plan §5.2).</summary>
    [Fact]
    public async Task What_the_provider_says_of_itself()
    {
        IDbProvider p = new CassandraProvider();
        Assert.True(p.StopOnBatchError);
        Assert.True(p.CloseAbortsCommand);
        Assert.Equal(ConnectionLifetime.Pooled, p.LifetimeFor(new Profile { Id = "p", Name = "c", Engine = Engine.Cassandra, Host = "h", Auth = AuthKind.Password }));
        Assert.False(p.DatabaseScopedConnections);
        Assert.Null(p.LinkedServers);
        Assert.Null(p.RenameScripts);
        Assert.Null(p.Traits.DefaultDatabase);
        Assert.Null(p.Traits.DefaultSchema);
        Assert.False(p.Traits.ReadsRemainingRows);
        await using var none = new CassandraConnection(CassandraConnections.SettingsOf(new Profile { Id = "p", Name = "c", Engine = Engine.Cassandra, Host = "h", Auth = AuthKind.Password }, null, null));
        Assert.Null(await p.GetSpidAsync(none, CancellationToken.None));
        Assert.Null(p.CurrentDatabase(none));
    }

    /// <summary>cqlsh commands never reach the server, and say what to do instead.</summary>
    [Theory]
    [InlineData("COPY t TO 'x.csv'", CqlRefusals.Copy)]
    [InlineData("CONSISTENCY QUORUM", CqlRefusals.Consistency)]
    [InlineData("BEGIN BATCH INSERT INTO t (k) VALUES (1);", CqlRefusals.UnclosedBatch)]
    [InlineData("BEGIN TRANSACTION", CqlRefusals.Cassandra6Transactions)]
    public async Task What_is_no_CQL_is_refused_before_it_is_sent(string text, string reason)
    {
        await using var server = new FakeCassandraServer();
        await using var h = new TestCassandra.Host();
        var sid = await h.OpenAsync(TestCassandra.Fake(server, "ks"), FakeCassandraServer.Password);
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = "SELECT k FROM t;\n" + text }));
        Assert.Equal(reason, ex.Message);
        Assert.Empty(server.Statements);
    }
}
