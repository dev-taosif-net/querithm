using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.Oracle;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests.Integration;

/// <summary>
/// profile.test's database list for the profile editor's Database field on each server engine (QUERITHM_IT=1): read on
/// the test's own connection, the user's databases before the server's own; Oracle (one service per connection) says
/// why it has none. The unit cases are in TestDatabaseListTests, SQLite and DuckDB in SignInMatrixFileEnginesTests.
/// </summary>
public sealed class TestDatabaseListIntegrationTests
{
    static (IDbProvider Provider, Profile Profile, string Secret) Server(string engine) => engine == "clickhouse"
        ? (new ClickHouseProvider(), TestClickHouse.Http(), TestClickHouse.Password())
        : RightRowIntegrationTests.Server(engine);

    [IntegrationTheory]
    [InlineData("mssql")]
    [InlineData("pg")]
    [InlineData("pg17")]
    [InlineData("crdb")]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    [InlineData("tidb")]
    [InlineData("clickhouse")]
    public async Task Test_connection_lists_the_databases_the_login_may_open(string engine)
    {
        var (provider, profile, secret) = Server(engine);
        await using var h = new TestHost(provider);
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = profile, Secret = secret, ListDatabases = true });
        Assert.True(r.Ok, r.Error);
        Assert.Null(r.DatabasesNote);
        var names = r.Databases!.Select(d => d.Name).ToArray();
        Assert.Contains(profile.DatabaseDefault!, names, StringComparer.OrdinalIgnoreCase);
        // The user's databases come first, the server's own after them.
        var firstSystem = Array.FindIndex(r.Databases!, d => d.IsSystem);
        if (firstSystem >= 0) Assert.All(r.Databases![firstSystem..], d => Assert.True(d.IsSystem, $"{d.Name} after a system database"));
        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
    }

    [IntegrationFact]
    public async Task An_empty_database_field_on_SQL_Server_still_lists_the_databases()
    {
        // The case the list is for: the user does not know the name, so the profile names none (the login's default).
        var (_, profile, secret) = RightRowIntegrationTests.Server("mssql");
        await using var h = new TestHost(new SqlServerProvider());
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = profile with { DatabaseDefault = null }, Secret = secret, ListDatabases = true });
        Assert.True(r.Ok, r.Error);
        Assert.Contains(r.Databases!, d => d is { Name: "master", IsSystem: true });
    }

    [IntegrationFact]
    public async Task Oracle_connects_and_says_why_it_lists_no_databases()
    {
        var (provider, profile, secret) = RightRowIntegrationTests.Server("oracle");
        await using var h = new TestHost(provider);
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = profile, Secret = secret, ListDatabases = true });
        Assert.True(r.Ok, r.Error);
        Assert.Null(r.Databases);
        Assert.Equal(OracleProvider.ChangeDatabaseRefusal, r.DatabasesNote);
    }
}
