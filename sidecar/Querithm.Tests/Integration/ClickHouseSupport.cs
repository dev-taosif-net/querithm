using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Apache.Arrow;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.Logging.Abstractions;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D5: the ClickHouse fixture (scripts/bench/docker/compose.yml, profile <c>clickhouse</c>): HTTP on 18123, HTTPS on
/// 18443 with a self-signed certificate for localhost / clickhouse / 127.0.0.1, admin user <c>querithm</c>, read-only
/// <c>querithm_ro</c>. Tests dial 127.0.0.1 (Docker Desktop binds IPv4 only; "localhost" tries IPv6 first for 2 s).
/// </summary>
internal static class TestClickHouse
{
    public const string Address = "127.0.0.1";
    public const int HttpPort = 18123;
    public const int HttpsPort = 18443;
    public const string Database = "querithm";
    public const string Admin = "querithm";
    public const string ReadOnly = "querithm_ro";

    public static string Password(string user = Admin) => FixtureSecrets.Password(user == ReadOnly ? "clickhouse-ro" : "clickhouse");

    static readonly SemaphoreSlim CertGate = new(1, 1);
    static string? _caFile;

    /// <summary>
    /// The fixture's certificate as a PEM file (read from the HTTPS handshake itself, no validation), for the profile's CA
    /// file: Verify full then trusts exactly that certificate, and the name check still applies.
    /// </summary>
    public static async Task<string> CaFileAsync()
    {
        await CertGate.WaitAsync();
        try
        {
            if (_caFile != null && File.Exists(_caFile)) return _caFile;
            X509Certificate2? cert = null;
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(Address, HttpsPort);
                await using var ssl = new SslStream(tcp.GetStream(), false, (_, c, _, _) =>
                {
                    cert = X509CertificateLoader.LoadCertificate(c!.GetRawCertData());
                    return true;
                });
                await ssl.AuthenticateAsClientAsync("localhost");
            }
            var path = Path.Combine(Directory.CreateTempSubdirectory("qch-ca-").FullName, "clickhouse-fixture.pem");
            await File.WriteAllTextAsync(path, cert!.ExportCertificatePem());
            return _caFile = path;
        }
        finally { CertGate.Release(); }
    }

    public static Profile Http(string user = Admin) => new()
    {
        Id = "", Name = "ch-http-" + user, Engine = Engine.ClickHouse, Host = Address, Port = HttpPort, Auth = AuthKind.Password, Username = user,
        DatabaseDefault = Database, TlsMode = TlsMode.Disable, TimeoutS = 15,
    };

    public static async Task<Profile> HttpsAsync(string host = Address, string user = Admin) => new()
    {
        Id = "", Name = "ch-https-" + user, Engine = Engine.ClickHouse, Host = host, Port = HttpsPort, Auth = AuthKind.Password, Username = user,
        DatabaseDefault = Database, TlsMode = TlsMode.VerifyFull, CaPath = await CaFileAsync(), TimeoutS = 15,
    };

    /// <summary>A driver connection of the test's own (HTTP, admin), to set up and check from outside Querithm.</summary>
    public static async Task ExecAsync(string sql)
    {
        await using var c = new ClickHouseConnection($"Host={Address};Port={HttpPort};Protocol=http;Username={Admin};Password={Password()};Database={Database}");
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(string sql)
    {
        await using var c = new ClickHouseConnection($"Host={Address};Port={HttpPort};Protocol=http;Username={Admin};Password={Password()};Database={Database}");
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    public sealed class Host : IAsyncDisposable
    {
        public CapturingNotifier Notifier { get; } = new();
        public CapturingFrames Frames { get; } = new();
        public Services Services { get; }
        public RpcServer Rpc { get; }
        public string Dir { get; } = Directory.CreateTempSubdirectory("qch-").FullName;

        public Host()
        {
            Services = Services.Create(LocalStore.InMemory(), Frames, Notifier, NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(Dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "clickhouse")), Dir);
            Rpc = new RpcServer(Services, () => { });
        }

        public async Task<string> OpenAsync(Profile profile, string? secret = null)
        {
            var p = await Rpc.ProfileSave(profile);
            var s = await Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret ?? Password(profile.Username ?? Admin) });
            return s.SessionId;
        }

        public sealed record Ran(QueryDoneEvent Done, List<(ushort Result, RecordBatch Batch)> Batches, string Id, List<ServerMessage> Messages, List<QueryResultSetEvent> Sets)
        {
            public string Why => $"{Done.State}: {Done.Error?.Message} | {string.Join(" | ", Messages.Select(m => m.Message))}";
        }

        public async Task<Ran> RunAsync(string sid, string sql, ExecuteOptions? options = null, int timeoutMs = 60_000, bool confirmed = false)
        {
            if (confirmed) options = (options ?? new ExecuteOptions()) with { ConfirmedDestructive = true };
            var r = await Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = sql, Options = options });
            Assert.Null(r.Blocked);
            return await WaitAsync(r.ExecutionId!, timeoutMs);
        }

        public async Task<Ran> WaitAsync(string id, int timeoutMs = 60_000)
        {
            var done = await Notifier.WaitDone(id, timeoutMs);
            var batches = Frames.For(id).Where(f => f.Kind == 0x02).Select(f => (f.ResultIndex, TestHost.ReadBatch(f.Payload))).ToList();
            var messages = Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id).ToList();
            var sets = Notifier.Of<QueryResultSetEvent>().Where(m => m.ExecutionId == id).ToList();
            return new Ran(done, batches, id, messages, sets);
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        }
    }
}
