using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Store;
using Querithm.Host;
using Querithm.Tests.Fakes;
using Querithm.Tests.Security;
using StreamJsonRpc;

namespace Querithm.Tests;

/// <summary>
/// The explorer's connect (<c>session.state</c>, <c>meta.databases</c>) and a metadata refresh showed the driver's own text for a
/// connection that broke, not what <see cref="IDbProvider.TranslateException"/> makes of it, which a run and Test connection show.
/// With each real driver, and held against words that only the translation has.
/// </summary>
public class DriverTextTests
{
    /// <summary>A refresh asks for the text while it reports its own failure: a translation that fails must not end that.</summary>
    [Fact]
    public void A_translation_that_fails_leaves_the_errors_own_text()
    {
        var error = new IOException("The connection was reset.");
        var provider = new FakeDbProvider { TranslateFails = new InvalidCastException("a field of another type") };
        Assert.Equal("The connection was reset.", Querithm.Core.Sessions.DriverText.Of(provider, error));
        Querithm.Core.Sessions.DriverText.Keep(provider, error);
        Assert.Equal("The connection was reset.", Querithm.Core.Sessions.DriverText.Of(error));
    }

    /// <summary>The control plane as the app has it: what the webview gets for an error.</summary>
    sealed class Wire : IDisposable
    {
        readonly QuerithmJsonRpc _server;
        readonly JsonRpc _client;

        public Wire(RpcServer rpc)
        {
            var a = new Pipe();
            var b = new Pipe();
            _server = new QuerithmJsonRpc(new NewLineDelimitedMessageHandler(b.Writer.AsStream(), a.Reader.AsStream(), QuerithmJsonRpc.Formatter()));
            _server.AddMethods(rpc);
            _server.StartListening();
            _client = new JsonRpc(new NewLineDelimitedMessageHandler(a.Writer.AsStream(), b.Reader.AsStream(), new SystemTextJsonFormatter()));
            _client.StartListening();
        }

        public async Task<RemoteInvocationException> ErrorOf(string method, string sessionId) =>
            await Assert.ThrowsAsync<RemoteInvocationException>(() => _client.InvokeWithParameterObjectAsync<JsonElement>(method, new Dictionary<string, object?> { ["sessionId"] = sessionId }));

        public void Dispose()
        {
            _client.Dispose();
            _server.Dispose();
        }
    }

    /// <summary>A server that hangs up on everybody.</summary>
    sealed class HangsUp : IDisposable
    {
        readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public HangsUp()
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                try { while (true) (await _listener.AcceptSocketAsync()).Dispose(); }
                catch { /* the test is over */ }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public void Dispose() => _listener.Stop();
    }

    /// <summary>The explorer's connect, over the control plane, and a refresh of the same tab's database.</summary>
    static async Task<string[]> Texts(TestHost h, Profile saved, string sid, string database, bool connectFails = true)
    {
        var texts = new List<string>();
        using var wire = new Wire(h.Rpc);
        if (connectFails) texts.Add((await wire.ErrorOf("session.state", sid)).Message);
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = saved.Id, Database = database, SessionId = sid });
        await h.Services.Metadata.WaitAsync(saved.Id, database, sid).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(60)));
        var row = h.Services.Metadata.Store.GetSnapshotRow(saved.Id, database)!;
        Assert.Equal(SnapshotStatus.Error, row.Status);
        Assert.Equal(row.Error, h.Notifier.Of<MetaUpdatedEvent>().Last(e => e.Status == SnapshotStatus.Error).Error);
        texts.Add(row.Error!);
        return [.. texts];
    }

    /// <summary>The words the translation adds: the driver's message alone has none of them. MySQL's driver and Querithm's own Cassandra client say these themselves.</summary>
    [Theory]
    [InlineData(Engine.Mssql, false, "Could not reach SQL Server at 127.0.0.1")]
    [InlineData(Engine.Pg, false, "Failed to connect to 127.0.0.1:{port} {refused}")]
    [InlineData(Engine.CockroachDb, false, "Failed to connect to 127.0.0.1:{port} {refused}")]
    [InlineData(Engine.MySql, true, "Couldn't connect to server")]
    [InlineData(Engine.TiDb, true, "Couldn't connect to server")]
    [InlineData(Engine.Oracle, false, "2484 is the usual TCPS port, 1521 the plain TCP one.")] // in both texts of a refused address: ORA-12541 on Windows, ORA-50232 elsewhere
    [InlineData(Engine.ClickHouse, true, "Could not reach the ClickHouse server: ")]
    [InlineData(Engine.Cassandra, true, "The server closed the connection without an answer. It may accept only TLS")]
    public async Task A_connection_that_breaks_is_told_in_a_runs_words_in_the_explorer_and_by_a_refresh(Engine engine, bool answers, string words)
    {
        var dir = Directory.CreateTempSubdirectory("qtext-").FullName;
        var server = new HangsUp();
        var port = server.Port;
        if (!answers) server.Dispose(); // nobody listens there
        if (engine == Engine.Oracle && OperatingSystem.IsMacOS() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64) return; // no driver there (OracleEditorSupportTests)
        await using var h = new TestHost(EngineSetup.Providers(dir));
        var saved = await h.Rpc.ProfileSave(new Profile
        {
            Id = "", Name = "hangs up", Engine = engine, Host = "127.0.0.1", Port = port, Username = "u", TimeoutS = 5, Auth = engine == Engine.Mssql ? AuthKind.Sql : AuthKind.Password,
            TlsMode = engine == Engine.Mssql ? TlsMode.Mandatory : TlsMode.Disable, TrustCert = engine == Engine.Mssql, DatabaseDefault = engine == Engine.Oracle ? "FREEPDB1" : "app",
        });
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, Secret = "x" })).SessionId;
        words = words.Replace("{port}", $"{port}").Replace("{refused}", new SocketException((int)SocketError.ConnectionRefused).Message);
        foreach (var text in await Texts(h, saved, sid, saved.DatabaseDefault!)) Assert.Contains(words, text);
        server.Dispose();
    }

    [Theory]
    [InlineData(Engine.Sqlite, false, "The file is not a valid SQLite database, or it is damaged.")] // it reads nothing when it opens a file
    [InlineData(Engine.DuckDb, true, "The file is not a valid DuckDB database, or it is damaged.")]
    public async Task A_damaged_file_is_told_in_a_runs_words(Engine engine, bool connectFails, string words)
    {
        var dir = Directory.CreateTempSubdirectory("qtext-").FullName;
        var path = Path.Combine(dir, "damaged.db");
        await File.WriteAllBytesAsync(path, [.. Enumerable.Range(0, 20_000).Select(i => (byte)(i * 7))]);
        await using var h = new TestHost(EngineSetup.Providers(dir));
        var saved = h.Services.Profiles.Save(new Profile { Id = "", Name = "damaged", Engine = engine, Auth = AuthKind.None, Location = LocationKind.File, File = new FileLocation { GrantId = "g1" } });
        var grant = new FileGrant { GrantId = "g1", Path = path, Mode = FileAccessMode.ReadOnly, Identity = Core.Sessions.FileIdentity.Of(path)! };
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = saved.Id, FileGrant = grant })).SessionId;
        foreach (var text in await Texts(h, saved, sid, "main", connectFails))
        {
            Assert.StartsWith(words, text);
            Assert.DoesNotContain("damaged.db", text); // the path is the user's (§13)
        }
    }

    sealed class Failing(string message) : System.Data.Common.DbException(message);

    /// <summary>The kept text goes through the scrubber like the driver's own.</summary>
    [Fact]
    public async Task The_text_kept_for_an_error_is_scrubbed()
    {
        await using var h = new TestHostWithFake();
        var p = await h.Rpc.ProfileSave(new Profile { Id = "", Name = "x", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        var sid = (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "Tdl-s3cret-92" })).SessionId;
        h.Provider.OnOpen = _ => throw new Failing("refused for Tdl-s3cret-92");
        using var wire = new Wire(h.Rpc);
        var error = await wire.ErrorOf("session.state", sid);
        Assert.Equal(QuerithmJsonRpc.DatabaseError, error.ErrorCode);
        var text = error.Message;
        Assert.StartsWith("refused for", text);
        Assert.DoesNotContain("s3cret", text);
    }
}
