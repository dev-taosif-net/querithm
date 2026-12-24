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
    public void The_shipped_build_exposes_every_engine_and_the_flag_still_hides_one_named_behind_it()
    {
        // Oracle left the flag on 2026-11-15 (D4 S13-a); TiDB (Phase D7), ClickHouse (Phase D5) and CockroachDB (Phase D6) on
        // 2026-12-14 (owner decision, after their release gates and CI release-smoke on every RID). Cassandra (Phase D8) left it on 2026-12-25.
        Assert.Empty(EngineSetup.BehindFlag);
        var dir = Directory.CreateTempSubdirectory("qreg-").FullName;
        try
        {
            var shipped = EngineSetup.Providers(dir);
            // One provider per engine, and every engine of the contract has one.
            Assert.Equal(Enum.GetValues<Engine>().Order(), shipped.Select(p => p.Engine).Order());
            var registry = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, null));
            Assert.Empty(registry.Hidden);
            Assert.Equal(Enum.GetValues<Engine>().Length, registry.All.Count());
            Assert.IsType<Querithm.Providers.Cassandra.CassandraProvider>(registry.TryGet(Engine.Cassandra));
            Assert.Equal(Engine.Cassandra, registry.ForDialect(Dialect.Cql)!.Engine);
            // Named behind the flag it is hidden, and its dialect with it: no other engine has it.
            var hidden = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines([Engine.Cassandra], null));
            Assert.Equal(Engine.Cassandra, Assert.Single(hidden.Hidden).Engine);
            Assert.Null(hidden.TryGet(Engine.Cassandra));
            Assert.Null(hidden.ForDialect(Dialect.Cql));
            Assert.IsType<Querithm.Providers.MySql.TiDbProvider>(registry.TryGet(Engine.TiDb));
            Assert.IsType<Querithm.Providers.ClickHouse.ClickHouseProvider>(registry.TryGet(Engine.ClickHouse));
            Assert.Equal(Engine.ClickHouse, registry.ForDialect(Dialect.ClickHouse)!.Engine);
            Assert.IsType<Querithm.Providers.Postgres.CockroachDb.CockroachDbProvider>(registry.TryGet(Engine.CockroachDb));
            // CockroachDB has a dialect of its own and owns it.
            Assert.Equal(Engine.CockroachDb, registry.ForDialect(Dialect.CockroachDb)!.Engine);
            // TiDB reads MySQL's dialect: a dialect-only call goes to the MySQL provider (lowest engine wins), in any order.
            Assert.IsType<Querithm.Providers.MySql.MySqlProvider>(registry.ForDialect(Dialect.MySql));
            Assert.Equal(Engine.MySql, new ProviderRegistry(shipped.Reverse(), []).ForDialect(Dialect.MySql)!.Engine);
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
            // An engine on another engine's dialect, or with a dialect of its own, hides as one alone: no dialect call reaches
            // a hidden CockroachDB or ClickHouse, and a hidden TiDB leaves MySQL's dialect to MySQL.
            var three = new ProviderRegistry(shipped, ProviderRegistry.HiddenEngines([Engine.TiDb, Engine.ClickHouse, Engine.CockroachDb], "tidb"));
            Assert.Equal([Engine.ClickHouse, Engine.CockroachDb], three.Hidden.Select(h => h.Engine).Order());
            Assert.Null(three.TryGet(Engine.ClickHouse));
            Assert.Null(three.ForDialect(Dialect.ClickHouse));
            Assert.Null(three.ForDialect(Dialect.CockroachDb));
            Assert.Equal(Engine.MySql, three.ForDialect(Dialect.MySql)!.Engine);
            Assert.IsType<Querithm.Providers.MySql.TiDbProvider>(three.TryGet(Engine.TiDb));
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
            // Every engine: TiDB, ClickHouse and CockroachDB left the dev setting on 2026-12-14, Cassandra on 2026-12-25.
            Assert.All(engines, e => Assert.True(e.Exposed, $"{e.Engine} exposed: {e.Exposed}"));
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
    public async Task The_shipped_build_offers_tidb_and_reads_its_pasted_strings_and_the_flag_still_hides_it_when_named()
    {
        var dir = Directory.CreateTempSubdirectory("qtidb-").FullName;
        var profile = new Profile { Id = "", Name = "ti", Engine = Engine.TiDb, Host = "tidb.example.test", Port = 4000, Auth = AuthKind.Password, Username = "root" };
        const string pasted = "Server=tidb.example.test;Port=4000;User ID=app;Password=pw;Database=shop";
        var basis = new Profile { Id = "", Name = "", Engine = Engine.Mssql, Auth = AuthKind.Sql };
        try
        {
            // Named behind the flag (as it shipped until 2026-12-14): listed hidden, its profiles refused, a pasted string never read as TiDB.
            var hidden = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines([Engine.TiDb], null)), dir);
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
            // The shipped build: offered, saved, and a string with TiDB's port reads as TiDB.
            var shipped = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, null)), dir);
            await using (shipped)
            {
                var rpc = new RpcServer(shipped, () => { });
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

    /// <summary>
    /// The shipped build reads PostgreSQL-style strings on CockroachDB's port as CockroachDB and on PostgreSQL's as PostgreSQL;
    /// ClickHouse's HTTPS port reads as ClickHouse (TiDB's case is the test above).
    /// </summary>
    [Theory]
    [InlineData("Host=crdb.example.test;Port=26257;Username=app;Password=pw;Database=defaultdb", Engine.CockroachDb)]
    [InlineData("postgresql://app:pw@crdb.example.test:26257/defaultdb?sslmode=verify-full", Engine.CockroachDb)]
    [InlineData("Host=pg.example.test;Port=5432;Username=app;Password=pw;Database=app", Engine.Pg)]
    [InlineData("postgres://app:pw@pg.example.test/app", Engine.Pg)]
    [InlineData("postgresql://app@crdb.example.test/defaultdb?port=26257&sslmode=verify-full", Engine.CockroachDb)]
    [InlineData("postgresql://app@h:26257/db?port=5432", Engine.Pg)]
    [InlineData("postgresql://app:p%3Aw@[::1]:26257/defaultdb", Engine.CockroachDb)]
    [InlineData("postgresql:///defaultdb?host=crdb.example.test&port=26257&user=app", Engine.CockroachDb)] // host in the query, as libpq allows
    [InlineData("postgresql:///app?host=pg.example.test&user=app", Engine.Pg)]
    [InlineData("postgresql://app@h:26257/db?port", Engine.CockroachDb)] // no "=": not applied by either reader
    [InlineData("postgresql://app@h/db?port=+26257", Engine.CockroachDb)] // a sign, as libpq and Npgsql read it
    [InlineData("postgresql://app@h:26257/db?port=abc", Engine.CockroachDb)] // not a port: not applied by either reader
    [InlineData("Server=h;Port=3306;User ID=u;Password=pw", Engine.MySql)]
    public async Task The_shipped_build_reads_pasted_strings_for_the_engine_they_name(string connectionString, Engine expected)
    {
        // The profile's port and the ranking read the same port (the URI's, or its port= parameter).
        if (connectionString.Contains("://", StringComparison.Ordinal))
        {
            var basis = new Profile { Id = "", Name = "", Engine = Engine.Pg, Auth = AuthKind.Password };
            var parsed = new PostgresProvider().ParseConnectionString(connectionString, basis);
            Assert.Equal(parsed.Profile.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Querithm.Contract.Providers.ConnectionStringKeywords.Tokenize(connectionString).GetValueOrDefault("Port"));
        }
        await ReadsPastedStringAs(connectionString, expected);
    }

    [Theory]
    [InlineData("postgres://u@h/db", null)]
    [InlineData("postgresql://u@h:0/db", null)]
    [InlineData("postgresql://u@h:26257/db", "26257")]
    [InlineData("POSTGRESQL://u@h/db?PORT=5433&port=26257", "26257")]
    [InlineData("postgresql://u:p@ss@h:26257/db", null)] // an unescaped @ in the password: not a URI either reader takes
    [InlineData("postgresql://h1:5432,h2:5432/db", null)]
    [InlineData("postgresql:///db?host=h&port=26257", "26257")]
    [InlineData("postgresql://u@h:26257/db?port", "26257")]
    [InlineData("postgresql://u@h/db?port=+26257", "26257")]
    [InlineData("postgresql://u@h:5432/db?port=%2026257%20", "26257")]
    [InlineData("postgresql://u@h:5432/db?port=x", "5432")]
    [InlineData("postgresql://u@h:5432/db?port=0", "5432")]
    public void A_postgres_uri_gives_only_its_port(string uri, string? port)
    {
        var keys = Querithm.Contract.Providers.ConnectionStringKeywords.Tokenize(uri);
        Assert.Equal(port, keys.GetValueOrDefault("Port"));
        Assert.True(keys.Count == (port == null ? 0 : 1));
    }

    /// <summary>
    /// SSH on macOS (owner decision 2026-12-15): the forward admits only the connections made while connecting, so engines that
    /// open another connection later (TiDB's KILL, CockroachDB's cancel request, ClickHouse's HTTP) refuse the profile with the
    /// reason, on save and on open; elsewhere, and without SSH, the profile is fine.
    /// </summary>
    [Theory]
    [InlineData(Engine.TiDb)]
    [InlineData(Engine.CockroachDb)]
    [InlineData(Engine.ClickHouse)]
    public void SSH_on_macOS_is_refused_with_the_reason_for_engines_whose_cancel_opens_another_connection(Engine engine)
    {
        var ssh = new SshSettings { Host = "bastion.example.test", Port = 22, Username = "u", Auth = SshAuthKind.Password };
        var profile = new Profile { Id = "p", Name = "n", Engine = engine, Host = "db.example.test", Auth = AuthKind.Password, Ssh = ssh };
        Func<Profile, bool, string?> refusal = engine switch
        {
            Engine.TiDb => Querithm.Providers.MySql.TiDbProvider.SshRefusal,
            Engine.CockroachDb => Querithm.Providers.Postgres.CockroachDb.CockroachDbProvider.SshRefusal,
            Engine.ClickHouse => Querithm.Providers.ClickHouse.ClickHouseProvider.SshRefusal,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
        };
        Querithm.Contract.Providers.IDbProvider provider = engine switch
        {
            Engine.TiDb => new Querithm.Providers.MySql.TiDbProvider(),
            Engine.CockroachDb => new Querithm.Providers.Postgres.CockroachDb.CockroachDbProvider(),
            Engine.ClickHouse => new Querithm.Providers.ClickHouse.ClickHouseProvider(),
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null),
        };
        var why = refusal(profile, true);
        Assert.NotNull(why);
        Assert.Contains("through an SSH tunnel is not available on macOS", why);
        Assert.StartsWith(provider.Traits.Name, why);
        Assert.Null(refusal(profile, false));
        Assert.Null(refusal(profile with { Ssh = null }, true));
        // The provider applies it on this computer's OS, and the profile rules pass it on as the reason.
        Assert.Equal(OperatingSystem.IsMacOS() ? why : null, provider.ValidateProfile(profile));
        Assert.Equal(OperatingSystem.IsMacOS() ? why : null, ProfileRules.Check(profile, provider)?.Message);
    }

    /// <summary>
    /// Cassandra is not among them: a connection is one socket, and a Cancel closes it instead of opening another. So the profile
    /// is fine on macOS too, with one connection in each window (<see cref="CassandraSshTests"/> runs through such a window).
    /// </summary>
    [Fact]
    public void SSH_is_allowed_on_every_system_for_Cassandra_which_opens_one_socket_for_a_connection()
    {
        Querithm.Contract.Providers.IDbProvider provider = new Querithm.Providers.Cassandra.CassandraProvider();
        var ssh = new SshSettings { Host = "bastion.example.test", Port = 22, Username = "u", Auth = SshAuthKind.Password };
        foreach (var tls in new[] { TlsMode.Default, TlsMode.VerifyFull, TlsMode.VerifyCa, TlsMode.Require, TlsMode.Disable })
        {
            var profile = new Profile { Id = "p", Name = "n", Engine = Engine.Cassandra, Host = "db.example.test", Port = 9142, Auth = AuthKind.Password, TlsMode = tls, Ssh = ssh };
            Assert.Null(provider.ValidateProfile(profile));
            Assert.Null(ProfileRules.Check(profile, provider, input: true));
            Assert.Equal(("db.example.test", 9142, null), provider.TunnelTarget(profile));
            var (routed, note) = provider.RouteThrough(profile, "127.0.0.1", 40001);
            Assert.Null(note);
            Assert.Equal(("127.0.0.1", 40001, 1), (routed.Host, routed.Port, provider.TunnelConnectsPerOpen(routed)));
            // The marks of a routed profile are Core's: one that comes from the window with them is refused.
            Assert.Contains("is not a connection option Querithm knows", ProfileRules.Check(routed, provider, input: true)?.Message);
        }
    }

    /// <summary>libpq reads host and port from the query too, overriding the authority (OPEN-ITEMS 2026-12-14): pasted as such.</summary>
    [Theory]
    [InlineData("postgresql:///defaultdb?host=crdb.example.test&port=26257", "crdb.example.test", 26257, new string[0])]
    [InlineData("postgresql://old.example.test:5432/db?host=new.example.test", "new.example.test", 5432, new string[0])]
    [InlineData("postgresql://app:pw@/defaultdb?host=crdb.example.test&port=26257", "crdb.example.test", 26257, new string[0])] // user info before no host: .NET's Uri refuses it
    [InlineData("postgresql://app@:26257/db?host=h", "h", 26257, new string[0])]
    [InlineData("postgresql://h:26257/db?port&sslmode", "h", 26257, new[] { "port (no value)", "sslmode (no value)" })]
    [InlineData("postgresql://h:26257/db?port=70000", "h", 26257, new[] { "port (invalid value)" })]
    public void A_postgres_uri_reads_host_and_port_from_its_query(string uri, string host, int port, string[] notApplied)
    {
        var basis = new Profile { Id = "", Name = "", Engine = Engine.Pg, Auth = AuthKind.Password };
        var parsed = new PostgresProvider().ParseConnectionString(uri, basis);
        Assert.Equal((host, port), (parsed.Profile.Host, parsed.Profile.Port));
        foreach (var n in notApplied) Assert.Contains(n, parsed.Unknown);
        Assert.Equal(port.ToString(System.Globalization.CultureInfo.InvariantCulture), Querithm.Contract.Providers.ConnectionStringKeywords.Tokenize(uri)["Port"]);
    }

    [Fact]
    public void A_postgres_uri_with_no_host_anywhere_is_refused_with_the_reason()
    {
        var basis = new Profile { Id = "", Name = "", Engine = Engine.Pg, Auth = AuthKind.Password };
        foreach (var uri in new[] { "postgresql:///db?port=5432", "postgresql://app:pw@/db", "postgresql://app@" })
        {
            var ex = Assert.Throws<ArgumentException>(() => new PostgresProvider().ParseConnectionString(uri, basis));
            Assert.Contains("names no host", ex.Message);
            Assert.DoesNotContain("pw", ex.Message);
        }
        var user = new PostgresProvider().ParseConnectionString("postgresql://app:p%40w@/db?host=h", basis);
        Assert.Equal(("app", "p@w", "db"), (user.Profile.Username, user.Secret, user.Profile.DatabaseDefault));
        Assert.Null(Querithm.Contract.Providers.ConnectionStringKeywords.PostgresUri("postgresql://h1:5432,h2:5432/db"));
    }

    static async Task ReadsPastedStringAs(string connectionString, Engine expected)
    {
        var dir = Directory.CreateTempSubdirectory("qpaste-").FullName;
        try
        {
            var services = Services.Create(LocalStore.InMemory(), new CapturingFrames(), new CapturingNotifier(), NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, null)), dir);
            await using (services)
            {
                var rpc = new RpcServer(services, () => { });
                foreach (var basisEngine in new[] { Engine.Mssql, Engine.Pg, Engine.MySql })
                {
                    var basis = new Profile { Id = "", Name = "", Engine = basisEngine, Auth = basisEngine == Engine.Mssql ? AuthKind.Sql : AuthKind.Password };
                    var r = await rpc.ProfileParseConnectionString(new ParseConnectionStringParams { Profile = basis, ConnectionString = connectionString });
                    Assert.True(expected == r.Profile.Engine, $"basis {basisEngine}: read as {r.Profile.Engine}, expected {expected}");
                }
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
