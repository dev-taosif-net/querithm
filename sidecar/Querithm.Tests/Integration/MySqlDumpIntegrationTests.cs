using Querithm.Contract;
using Querithm.Tests.Security;

namespace Querithm.Tests.Integration;

/// <summary>
/// What real servers do with the executable comments a batch now carries (QUERITHM_IT=1): a dump file runs as the mysql
/// client would run it, and what a server skips does not run there.
/// </summary>
public sealed class MySqlDumpIntegrationTests
{
    static readonly ExecuteOptions Confirmed = new() { ConfirmedProd = true, ConfirmedDestructive = true };

    static async Task<QueryDoneEvent> Execute(MySqlIntegrationTests.Host h, string sid, string sql)
    {
        var r = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = Confirmed });
        Assert.Null(r.Blocked);
        return await h.Notifier.WaitDone(r.ExecutionId!);
    }

    static async Task<string?> Value(MySqlIntegrationTests.Host h, string sid, string sql)
    {
        var done = await Execute(h, sid, sql);
        Assert.Equal(ExecState.Done, done.State);
        return MySqlIntegrationTests.Text(h.Frames.For(done.ExecutionId).Where(f => f.Kind == 0x02).Select(f => TestHost.ReadBatch(f.Payload)).Single(), "x");
    }

    [IntegrationTheory]
    [InlineData("mysql", "mysql84.sql")]
    [InlineData("mysql97", "mysql84.sql")]
    [InlineData("mariadb", "mariadb118.sql")]
    public async Task A_dump_with_a_view_a_trigger_and_a_procedure_runs(string product, string file)
    {
        await MySqlIntegrationTests.EnsureDatabaseAsync(product);
        await using var h = new MySqlIntegrationTests.Host();
        var p = await h.Rpc.ProfileSave(MySqlIntegrationTests.ProfileFor(product) with { Environment = EnvironmentKind.Prod });
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = TestHost.MySqlPassword })).SessionId;
        var db = MySqlIntegrationTests.Db(product) + "_dump";
        Assert.Equal(ExecState.Done, (await Execute(h, sid, $"DROP DATABASE IF EXISTS {db}; CREATE DATABASE {db}; USE {db};")).State);

        var dump = MySqlVersionedCommentTests.Dump(file);
        var asked = await h.Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = dump, Options = new ExecuteOptions { ConfirmedProd = true } });
        Assert.Equal(GuardReason.Destructive, asked.Blocked?.Reason);
        var done = await Execute(h, sid, dump);
        Assert.True(done.State == ExecState.Done, done.Error?.Message ?? done.State.ToString());

        Assert.Equal("it's /* no */ comment", await Value(h, sid, "SELECT name AS x FROM dear"));
        Assert.Equal(ExecState.Done, (await Execute(h, sid, "CALL add_item(7)")).State);
        Assert.Equal("added proc", await Value(h, sid, "SELECT note AS x FROM log")); // the trigger, set off by the procedure
        Assert.Equal("DEFINER", await Value(h, sid, $"SELECT security_type AS x FROM information_schema.views WHERE table_schema = '{db}'"));
        await Execute(h, sid, $"USE {MySqlIntegrationTests.Db(product)}; DROP DATABASE {db};");
    }

    /// <summary>The marks decide on the server: MySQL skips /*!99999 and /*M!, MariaDB runs /*M! and skips /*!50700 to /*!99999.</summary>
    [IntegrationTheory]
    [InlineData("mysql", "/*!99999 {0} */;", false)]
    [InlineData("mysql", "/*M! {0} */;", false)]
    [InlineData("mysql", "/*!80000 {0} */;", true)]
    [InlineData("mysql97", "/*!99999 {0} */;", false)]
    [InlineData("mysql97", "/*!90000 {0} */;", true)]
    [InlineData("mariadb", "/*!99999 {0} */;", false)]
    [InlineData("mariadb", "/*!80000 {0} */;", false)]
    [InlineData("mariadb", "/*M! {0} */;", true)]
    [InlineData("mariadb", "/*M!100616 {0} */;", true)]
    public async Task What_a_server_skips_does_not_run_there(string product, string comment, bool runs)
    {
        var (h, _, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        Assert.Equal(ExecState.Done, (await Execute(h, sid, "DROP TABLE IF EXISTS zz_gate; CREATE TABLE zz_gate (id INT);")).State);
        var done = await Execute(h, sid, string.Format(comment, "DROP TABLE zz_gate"));
        Assert.True(done.State == ExecState.Done, done.Error?.Message ?? done.State.ToString());
        Assert.Equal(runs ? "0" : "1", await Value(h, sid, "SELECT COUNT(*) AS x FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'zz_gate'"));
    }

    /// <summary>
    /// Two rules the guard's reading rests on. MariaDB's comment is a plain one to MySQL and ends at the first "*/"; on MariaDB
    /// it is code. And a server takes no statement whose executable comment is still open at its ';': nothing of the batch runs.
    /// (Read on without the comment, the last part would be a DROP that no reading shows.)
    /// </summary>
    [IntegrationTheory]
    [InlineData("mysql", "1")]
    [InlineData("mysql97", "1")]
    [InlineData("mariadb", "15")]
    public async Task Where_a_server_ends_a_comment(string product, string value)
    {
        var (h, _, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        Assert.Equal(value, await Value(h, sid, "SELECT 1 /*M! + LENGTH('/* */ AS x -- ') */ AS x"));

        Assert.Equal(ExecState.Done, (await Execute(h, sid, "DROP TABLE IF EXISTS zz_open; CREATE TABLE zz_open (id INT);")).State);
        var done = await Execute(h, sid, "DELIMITER $$\n/*!40101 SELECT 1; SELECT 2*/* ' */ 3; DROP TABLE zz_open; -- ' $$");
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Equal("1", await Value(h, sid, "SELECT COUNT(*) AS x FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'zz_open'"));
        await Execute(h, sid, "DROP TABLE zz_open");
    }

    /// <summary>
    /// "--" right behind a number that ends in e: a comment behind 0x1e everywhere, a minus behind 1.5e on MySQL (its lexer takes
    /// the first sign into the number and drops both), and a syntax error on MariaDB. The guard asks about the second kind.
    /// </summary>
    [IntegrationTheory]
    [InlineData("mysql", "-7")]
    [InlineData("mysql97", "-7")]
    [InlineData("mariadb", null)]
    public async Task Where_a_comment_starts_behind_a_number(string product, string? withPoint)
    {
        var (h, _, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        Assert.Equal("31", await Value(h, sid, "SELECT 0x1e-- 7\n + 1 AS x"));
        if (withPoint == null) Assert.Equal(ExecState.Failed, (await Execute(h, sid, "SELECT 1.5e-- 7\n AS x")).State);
        else Assert.Equal(withPoint, await Value(h, sid, "SELECT 1.5e-- 7\n AS x"));
    }

    /// <summary>No server has a token for the client's <c>\!</c>: it refuses the batch there, and nothing behind it runs. The guard asks nothing for that reason.</summary>
    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mysql97")]
    [InlineData("mariadb")]
    public async Task A_client_command_in_a_statement_stops_it(string product)
    {
        var (h, _, sid) = await MySqlIntegrationTests.OpenAsync(product);
        await using var _ = h;
        Assert.Equal(ExecState.Done, (await Execute(h, sid, "DROP TABLE IF EXISTS zz_client; CREATE TABLE zz_client (id INT)")).State);
        foreach (var line in new[] { "", "DELIMITER \\!\n" })
            Assert.Equal(ExecState.Failed, (await Execute(h, sid, line + "SELECT 1 \\! SELECT 'x\n' ; DROP TABLE zz_client; -- '")).State);
        Assert.Equal("1", await Value(h, sid, "SELECT COUNT(*) AS x FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'zz_client'"));
        await Execute(h, sid, "DROP TABLE zz_client");
    }
}
