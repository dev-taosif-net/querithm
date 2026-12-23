using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Apache.Arrow;
using Microsoft.Extensions.Logging.Abstractions;
using Querithm.Contract;
using Querithm.Core;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8: a host with Cassandra out from behind the dev setting, for the fake node (which needs no Docker) and for the
/// fixture's two servers: <c>cassandra50</c> on 19042 takes TLS only, <c>cassandra41</c> on 19043 plain text only.
/// </summary>
public static class TestCassandra
{
    public const string Address = "127.0.0.1", Admin = "querithm", ReadOnly = "querithm_ro", Keyspace = "querithm";
    public static TheoryData<string> Servers => ["5.0", "4.1"];
    public static string Password(string user = Admin) => FixtureSecrets.Password(user == ReadOnly ? "cassandra-ro" : "cassandra");

    static readonly SemaphoreSlim CertGate = new(1, 1);
    static string? _caFile;

    /// <summary>The fixture's own CA as a file a profile can name, read from the handshake.</summary>
    public static async Task<string> CaFileAsync()
    {
        await CertGate.WaitAsync();
        try
        {
            if (_caFile != null && File.Exists(_caFile)) return _caFile;
            X509Certificate2? root = null;
            using var limit = new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30)));
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(Address, 19042, limit.Token);
                await using var ssl = new SslStream(tcp.GetStream(), false, (_, leaf, chain, _) =>
                {
                    var last = chain!.ChainElements.Select(e => e.Certificate).LastOrDefault(c => c.Subject == c.Issuer);
                    root = X509CertificateLoader.LoadCertificate(last?.RawData ?? leaf!.GetRawCertData());
                    return true;
                });
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, limit.Token);
            }
            var path = Path.Combine(Directory.CreateTempSubdirectory("qcas-ca-").FullName, "cassandra-fixture.pem");
            await File.WriteAllTextAsync(path, root!.ExportCertificatePem());
            return _caFile = path;
        }
        finally { CertGate.Release(); }
    }

    public static async Task<Profile> ProfileAsync(string version, string? keyspace = Keyspace, string user = Admin)
    {
        var tls = version == "5.0";
        return new Profile
        {
            Id = "", Name = "cas-" + version, Engine = Engine.Cassandra, Host = Address, Port = tls ? 19042 : 19043, Auth = AuthKind.Password, Username = user,
            DatabaseDefault = keyspace, TlsMode = tls ? TlsMode.VerifyFull : TlsMode.Disable, CaPath = tls ? await CaFileAsync() : null, TimeoutS = 30,
        };
    }

    public static Profile Fake(FakeCassandraServer server, string? keyspace = null, int commandTimeoutS = 0) => new()
    {
        Id = "", Name = "cas-fake", Engine = Engine.Cassandra, Host = Address, Port = server.Port, Auth = AuthKind.Password, Username = "tester",
        DatabaseDefault = keyspace, TlsMode = TlsMode.Disable, TimeoutS = 15, CommandTimeoutS = commandTimeoutS,
    };

    /// <summary>One cell as the grid gets it, as text; null for a null.</summary>
    public static string? Cell(IArrowArray column, int row) => column.IsNull(row) ? null : column switch
    {
        StringArray a => a.GetString(row),
        BooleanArray a => a.GetValue(row) == true ? "true" : "false",
        BinaryArray a => Convert.ToHexStringLower(a.GetBytes(row)),
        TimestampArray a => a.GetTimestamp(row)!.Value.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
        Date32Array a => a.GetDateTime(row)!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
        Int8Array a => Text(a.GetValue(row)), Int16Array a => Text(a.GetValue(row)), Int32Array a => Text(a.GetValue(row)), Int64Array a => Text(a.GetValue(row)),
        FloatArray a => Text(a.GetValue(row)), DoubleArray a => Text(a.GetValue(row)),
        _ => throw new NotSupportedException(column.GetType().Name),
    };

    static string? Text<T>(T? value) where T : struct, IFormattable => value?.ToString(null, System.Globalization.CultureInfo.InvariantCulture);

    public sealed class Host : IAsyncDisposable
    {
        public CapturingNotifier Notifier { get; } = new();
        public CapturingFrames Frames { get; } = new();
        public Services Services { get; }
        public RpcServer Rpc { get; }
        public string Dir { get; } = Directory.CreateTempSubdirectory("qcas-").FullName;

        /// <param name="frames">Where the rows go instead of <see cref="Frames"/>.</param>
        public Host(IFrameSink? frames = null)
        {
            Services = Services.Create(LocalStore.InMemory(), frames ?? Frames, Notifier, NullLoggerFactory.Instance,
                new ProviderRegistry(EngineSetup.Providers(Dir), ProviderRegistry.HiddenEngines(EngineSetup.BehindFlag, "cassandra")), Dir);
            Rpc = new RpcServer(Services, () => { });
        }

        public async Task<string> OpenAsync(Profile profile, string? secret = null)
        {
            var p = profile.Id.Length > 0 ? profile : await Rpc.ProfileSave(profile);
            return (await Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret ?? Password(p.Username ?? Admin) })).SessionId;
        }

        public sealed record Ran(QueryDoneEvent Done, List<(ushort Result, RecordBatch Batch)> Batches, string Id, List<ServerMessage> Messages, List<QueryResultSetEvent> Sets)
        {
            public string Why => $"{Done.State}: {Done.Error?.Message} | {string.Join(" | ", Messages.Select(m => m.Message))}";
            public string[] Warnings => [.. Messages.Where(m => m.Severity == Severity.Warning).Select(m => m.Message)];
            /// <summary>The cells of the first column of a result, as text.</summary>
            public string?[] First(int result = 0) => [.. Batches.Where(b => b.Result == result).SelectMany(b => Enumerable.Range(0, b.Batch.Length).Select(i => Cell(b.Batch.Column(0), i)))];
        }

        public async Task<string> StartAsync(string sid, string cql, ExecuteOptions? options = null)
        {
            var r = await Rpc.QueryExecute(new QueryExecuteParams { SessionId = sid, Sql = cql, Options = (options ?? new ExecuteOptions()) with { ConfirmedDestructive = true } });
            Assert.Null(r.Blocked);
            return r.ExecutionId!;
        }

        public async Task<Ran> RunAsync(string sid, string cql, ExecuteOptions? options = null) => await WaitAsync(await StartAsync(sid, cql, options));

        /// <summary>A run that is expected to succeed.</summary>
        public async Task<Ran> OkAsync(string sid, string cql, ExecuteOptions? options = null)
        {
            var ran = await RunAsync(sid, cql, options);
            Assert.True(ran.Done.State == ExecState.Done, ran.Why);
            return ran;
        }

        public async Task<Ran> WaitAsync(string id)
        {
            var done = await Notifier.WaitDone(id, TestTime.Ms(60_000));
            return new Ran(done, [.. Frames.For(id).Where(f => f.Kind == 0x02).Select(f => (f.ResultIndex, TestHost.ReadBatch(f.Payload)))], id,
                [.. Notifier.Of<ServerMessage>().Where(m => m.ExecutionId == id)], [.. Notifier.Of<QueryResultSetEvent>().Where(m => m.ExecutionId == id)]);
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            try { Directory.Delete(Dir, true); } catch { /* best effort */ }
        }
    }
}
