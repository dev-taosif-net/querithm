using Microsoft.Extensions.Logging.Abstractions;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D0g / merge model: engines as data for the profile editor, and providers that ship hidden behind the dev setting —
/// not offered, not used to read connection strings, their profiles unsupported until exposed.
/// </summary>
public class EngineRegistryTests
{
    [Fact]
    public async Task System_engines_lists_each_exposed_engine_with_its_defaults()
    {
        await using var host = new TestHost();
        var engines = await host.Rpc.Engines();
        var ms = engines.Single(e => e.Engine == Engine.Mssql);
        var pg = engines.Single(e => e.Engine == Engine.Pg);
        Assert.True(ms.Exposed && pg.Exposed);
        Assert.Equal((Dialect.Tsql, 1433, AuthKind.Sql, "dbo"), (ms.Dialect, ms.DefaultPort, ms.DefaultAuth, ms.DefaultSchema));
        Assert.Equal((Dialect.Pg, 5432, AuthKind.Password, "postgres"), (pg.Dialect, pg.DefaultPort, pg.DefaultAuth, pg.DefaultDatabase));
        Assert.Equal([LocationKind.Server], pg.Locations);
    }

    [Theory]
    [InlineData(null, new[] { Engine.Pg })]
    [InlineData("", new[] { Engine.Pg })]
    [InlineData("pg", new Engine[0])]
    [InlineData(" PG , mssql ", new Engine[0])]
    [InlineData("1,oracle", new[] { Engine.Pg })]
    public void The_dev_setting_exposes_engines_behind_the_flag(string? setting, Engine[] stillHidden) =>
        Assert.Equal(stillHidden, ProviderRegistry.HiddenEngines([Engine.Pg], setting));

    [Fact]
    public void The_shipped_build_exposes_every_engine_but_tidb_clickhouse_and_CockroachDB_and_the_flag_still_hides_one_named_behind_it()
    {
        // Oracle left the flag on 2026-11-15 (D4 S13-a); TiDB (Phase D7), ClickHouse (Phase D5) and CockroachDB (Phase D6) ship
        // behind it until the owner exposes them.
        Assert.Equal([Engine.TiDb, Engine.ClickHouse, Engine.CockroachDb], EngineSetup.BehindFlag);
        var dir = Directory.CreateTempSubdirectory("qreg-").FullName;
        try
        {
            var shipped = EngineSetup.Providers(dir);
            // One provider per engine, and every engine of the contract has one.
            Assert.Equal(Enum.GetValues<Engine>().Order(), shipped.Select(p => p.Engine).Order());
            var registry = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, null));
            Assert.Equal([Engine.TiDb, Engine.ClickHouse, Engine.CockroachDb], registry.Hidden.Select(h => h.Engine).Order());
            Assert.Null(registry.TryGet(Engine.TiDb));
            Assert.Null(registry.TryGet(Engine.ClickHouse));
            Assert.Null(registry.ForDialect(Dialect.ClickHouse));
            Assert.Null(registry.TryGet(Engine.CockroachDb));
            Assert.Equal(Enum.GetValues<Engine>().Length - 3, registry.All.Count());
            // TiDB reads MySQL's dialect: a dialect-only call goes to the MySQL provider, exposed or not (lowest engine wins).
            Assert.IsType<Querithm.Providers.MySql.MySqlProvider>(registry.ForDialect(Dialect.MySql));
            var withTiDb = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "tidb"));
            Assert.Equal([Engine.ClickHouse, Engine.CockroachDb], withTiDb.Hidden.Select(h => h.Engine).Order());
            Assert.IsType<Querithm.Providers.MySql.TiDbProvider>(withTiDb.TryGet(Engine.TiDb));
            Assert.Equal(Engine.MySql, withTiDb.ForDialect(Dialect.MySql)!.Engine);
            var reversed = new ProviderRegistry(shipped.Reverse(), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "tidb"));
            Assert.Equal(Engine.MySql, reversed.ForDialect(Dialect.MySql)!.Engine);
            // CockroachDB has a dialect of its own: hidden, no dialect call reaches it; exposed, it owns its dialect.
            Assert.Null(registry.ForDialect(Dialect.CockroachDb));
            var both = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "tidb,cockroachDb"));
            Assert.Equal(Engine.ClickHouse, Assert.Single(both.Hidden).Engine);
            Assert.Equal(Engine.CockroachDb, both.ForDialect(Dialect.CockroachDb)!.Engine);
            var withClickHouse = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "clickhouse"));
            Assert.IsType<Querithm.Providers.ClickHouse.ClickHouseProvider>(withClickHouse.TryGet(Engine.ClickHouse));
            Assert.Equal([Engine.TiDb, Engine.CockroachDb], withClickHouse.Hidden.Select(h => h.Engine).Order());
            Assert.Empty(new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "tidb,clickhouse,cockroachDb")).Hidden);
            Assert.NotNull(registry.TryGet(Engine.Oracle));
            Assert.NotNull(registry.ForDialect(Dialect.Oracle));
            // The mechanism stays for the next engine: one named behind the flag is hidden until the dev setting exposes it.
            var behind = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines([Engine.Oracle], null));
            Assert.Null(behind.TryGet(Engine.Oracle));
            Assert.Null(behind.ForDialect(Dialect.Oracle));
            Assert.Equal(Engine.Oracle, Assert.Single(behind.Hidden).Engine);
            Assert.Equal(Enum.GetValues<Engine>().Length - 1, behind.All.Count());
            var exposed = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines([Engine.Oracle], "oracle"));
            Assert.IsType<OracleProvider>(exposed.TryGet(Engine.Oracle));
            Assert.Empty(exposed.Hidden);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_shipped_build_lists_Oracle_exposed_saves_its_profiles_and_reads_its_pasted_strings()
    {
        var dir = Directory.CreateTempSubdirectory("qship-").FullName;
        var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, null));
        var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir);
        await using (services)
        {
            var rpc = new RpcServer(services, () => { });
            var engines = await rpc.Engines();
            // Every engine but the three behind the dev setting (TiDB, Phase D7; ClickHouse, Phase D5; CockroachDB, Phase D6).
            Assert.All(engines, e => Assert.True(e.Exposed == (e.Engine is not (Engine.TiDb or Engine.ClickHouse or Engine.CockroachDb)), $"{e.Engine} exposed: {e.Exposed}"));
            var oracle = engines.Single(e => e.Engine == Engine.Oracle);
            Assert.Equal((Dialect.Oracle, 2484), (oracle.Dialect, oracle.DefaultPort));
            var profile = new Profile
            {
                Id = "", Name = "ora", Engine = Engine.Oracle, Host = "db.example.test", Port = 2484, Auth = AuthKind.Password, Username = "app", DatabaseDefault = "FREEPDB1",
            };
            // Intel macOS (O6): listed, but disabled with the driver's reason, and a profile is refused with it.
            var refusal = OracleProvider.PlatformRefusal(OperatingSystem.IsMacOS(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
            Assert.Equal(refusal, oracle.Unavailable);
            if (refusal != null)
                Assert.Contains("Intel Macs", (await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileSave(profile))).Message);
            else
            {
                var saved = await rpc.ProfileSave(profile);
                Assert.Null(Assert.Single(await rpc.ProfileList(), x => x.Id == saved.Id).Unsupported);
            }
            var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
            var r = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "Data Source=//db.example.test:1521/FREEPDB1;User Id=scott;Password=pw" });
            Assert.Equal((Engine.Oracle, "db.example.test", 1521, "FREEPDB1", "scott", "pw"),
                (r.Profile.Engine, r.Profile.Host, r.Profile.Port, r.Profile.DatabaseDefault, r.Profile.Username, r.Secret));
        }
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task The_shipped_build_lists_tidb_hidden_until_the_dev_setting_exposes_it()
    {
        var dir = Directory.CreateTempSubdirectory("qtidb-").FullName;
        var profile = new Profile { Id = "", Name = "ti", Engine = Engine.TiDb, Host = "tidb.example.test", Port = 4000, Auth = AuthKind.Password, Username = "root" };
        const string pasted = "Server=tidb.example.test;Port=4000;User ID=app;Password=pw;Database=shop";
        var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
        try
        {
            // Hidden (no dev setting): listed hidden, its profiles refused, a pasted string never read as TiDB.
            var hidden = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, null)), dir);
            await using (hidden)
            {
                var rpc = new RpcServer(hidden, () => { });
                var ti = (await rpc.Engines()).Single(e => e.Engine == Engine.TiDb);
                Assert.False(ti.Exposed);
                Assert.Equal((Dialect.MySql, 4000), (ti.Dialect, ti.DefaultPort));
                Assert.Equal("invalidProfile", (await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileSave(profile))).Code);
                var stored = hidden.Profiles.Save(profile);
                Assert.Equal("unsupportedProfile", Assert.Throws<QuerithmException>(() => hidden.Sessions.Open(new SessionOpenParams { ProfileId = stored.Id })).Code);
                Assert.Equal(Engine.MySql, (await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = pasted })).Profile.Engine);
            }
            // Exposed by the dev setting: offered, saved, and a string with TiDB's port reads as TiDB.
            var exposed = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "tidb")), dir);
            await using (exposed)
            {
                var rpc = new RpcServer(exposed, () => { });
                Assert.True((await rpc.Engines()).Single(e => e.Engine == Engine.TiDb).Exposed);
                var saved = await rpc.ProfileSave(profile);
                Assert.Null(Assert.Single(await rpc.ProfileList(), x => x.Id == saved.Id).Unsupported);
                var r = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = pasted });
                Assert.Equal((Engine.TiDb, 4000, "pw"), (r.Profile.Engine, r.Profile.Port, r.Secret));
                // MySQL's port stays MySQL's.
                var my = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "Server=h;Port=3306;User ID=u" });
                Assert.Equal(Engine.MySql, my.Profile.Engine);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The shipped providers with Oracle named behind the flag, as it shipped until 2026-11-15.</summary>
    static async Task<(Services Services, RpcServer Rpc, string Dir)> HostWithHiddenOracle()
    {
        var dir = Directory.CreateTempSubdirectory("qhide-").FullName;
        var registry = new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines([Engine.Oracle], null));
        var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir);
        await Task.CompletedTask;
        return (services, new RpcServer(services, () => { }), dir);
    }

    [Fact]
    public async Task An_engine_behind_the_flag_is_listed_hidden_and_its_profiles_never_open()
    {
        var (services, rpc, dir) = await HostWithHiddenOracle();
        await using var _ = services;
        var engines = await rpc.Engines();
        Assert.False(engines.Single(e => e.Engine == Engine.Oracle).Exposed);
        Assert.All(engines.Where(e => e.Engine != Engine.Oracle), e => Assert.True(e.Exposed));
        var profile = new Profile { Id = "", Name = "ora", Engine = Engine.Oracle, Host = "h", Port = 1521, Auth = AuthKind.Password, Username = "u", DatabaseDefault = "FREEPDB1" };
        Assert.Equal("invalidProfile", (await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileSave(profile))).Code);
        var stored = services.Profiles.Save(profile);
        Assert.NotNull(Assert.Single(await rpc.ProfileList()).Unsupported);
        Assert.Equal("unsupportedProfile", Assert.Throws<QuerithmException>(() => services.Sessions.Open(new SessionOpenParams { ProfileId = stored.Id })).Code);
        Directory.Delete(dir, true);
    }

    [Theory]
    [InlineData("Data Source=//db.example:1521/FREEPDB1;User Id=scott")]
    [InlineData("User Id=scott;Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=db.example)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=FREEPDB1)))")]
    public async Task An_engine_behind_the_flag_never_reads_a_pasted_connection_string(string connectionString)
    {
        var (services, rpc, dir) = await HostWithHiddenOracle();
        await using var _ = services;
        var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
        // Another engine's builder may take some of these keywords; Oracle never answers (no auto-detection while hidden).
        try
        {
            var r = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = connectionString });
            Assert.NotEqual(Engine.Oracle, r.Profile.Engine);
        }
        catch (QuerithmException) { /* no exposed engine reads it */ }
        Directory.Delete(dir, true);
    }

    static async Task<(Services Services, RpcServer Rpc, string Dir)> HostWithHiddenPg()
    {
        var registry = new ProviderRegistry([new SqlServerProvider(), new PostgresProvider()], hidden: [Engine.Pg]);
        var dir = Directory.CreateTempSubdirectory("qhide-").FullName;
        var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance, registry, dir);
        await Task.CompletedTask;
        return (services, new RpcServer(services, () => { }), dir);
    }

    [Fact]
    public async Task A_hidden_engine_is_listed_as_hidden_and_its_profiles_never_open()
    {
        var (services, rpc, dir) = await HostWithHiddenPg();
        await using var _ = services;
        var engines = await rpc.Engines();
        Assert.False(engines.Single(e => e.Engine == Engine.Pg).Exposed);
        Assert.True(engines.Single(e => e.Engine == Engine.Mssql).Exposed);
        Assert.Null(services.Sessions.Providers.TryGet(Engine.Pg));
        var save = await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileSave(new Profile { Id = "", Name = "pg", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Password }));
        Assert.Equal("invalidProfile", save.Code);
        var stored = services.Profiles.Save(new Profile { Id = "", Name = "pg", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Password });
        Assert.NotNull(Assert.Single(await rpc.ProfileList()).Unsupported);
        Assert.Equal("unsupportedProfile", Assert.Throws<QuerithmException>(() => services.Sessions.Open(new SessionOpenParams { ProfileId = stored.Id })).Code);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task A_hidden_engine_never_reads_a_pasted_connection_string()
    {
        var (services, rpc, dir) = await HostWithHiddenPg();
        await using var _ = services;
        var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
        // A PostgreSQL URI: with PostgreSQL hidden only SQL Server's builder reads it, and it cannot.
        await Assert.ThrowsAsync<QuerithmException>(() => rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "postgres://u@h:5432/db" }));
        var ms = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = "Server=h,1433;Database=d;User ID=u" });
        Assert.Equal(Engine.Mssql, ms.Profile.Engine);
        Directory.Delete(dir, true);
    }
}
