using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using Querithm.Contract;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// One Querithm connection to ClickHouse over HTTP(S) (Phase D5): the driver's ADO.NET connection with an HTTP client of its
/// own, made and disposed with it. HTTP keeps no server session, so "a connection" is the settings (server, user, database)
/// plus this client's TCP connections. The client's sockets are opened by <see cref="ConnectAsync"/>, which keeps each one,
/// so <see cref="AbortStreams"/> can cut a response the server stopped sending: the driver reads rows with a synchronous
/// <c>Read()</c> that no token reaches once the response has started.
/// </summary>
public sealed class ClickHouseHttpConnection : ClickHouseConnection
{
    readonly HttpClient _http;
    readonly ConcurrentDictionary<Stream, byte> _streams = new();
    int _disposed;

    readonly ClickHouseClientSettings _settings;
    readonly int _connectTimeoutS;

    ClickHouseHttpConnection(ClickHouseClientSettings settings, HttpClient http, Endpoint endpoint, ClickHouseClientSettings original, int connectTimeoutS) : base(settings)
    {
        _http = http;
        Endpoint = endpoint;
        _settings = original;
        _connectTimeoutS = connectTimeoutS;
    }

    /// <summary>Where the sockets go and what TLS checks, as <see cref="ClickHouseConnections.Create"/> decided it.</summary>
    internal Endpoint Endpoint { get; }

    /// <summary>"26.8.58.3", read at open (the driver no longer reports one).</summary>
    public string Version { get; internal set; } = "";

    /// <summary>The server's time zone (<c>timezone()</c>), read at open.</summary>
    public string? ServerTimeZone { get; internal set; }

    /// <summary>The user's <c>readonly</c> level at open (0 writes, 1 reads only and changes no setting, 2 reads and sets).</summary>
    public int ReadOnlyLevel { get; internal set; }

    /// <summary>The sockets this connection's HTTP client has open now (a test reads it).</summary>
    internal int OpenStreams => _streams.Count;

    public override string ServerVersion => Version;

    ClickHouseConnection? _exact;

    /// <summary>
    /// Lead review of D5: the same server, user and HTTP client (so the same sockets, which <see cref="AbortStreams"/> cuts),
    /// with String read as bytes. Results shown to the user run on it (<see cref="ClickHouseQueryCommand"/>): a String that is
    /// not UTF-8 is kept byte for byte. The provider's own reads stay on this connection, which reads String as text.
    /// </summary>
    internal ClickHouseConnection Exact
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var exact = _exact ??= new ClickHouseConnection(new ClickHouseClientSettings(_settings) { HttpClient = _http, ReadStringsAsByteArrays = true });
            // The database is a per-request setting: the user's USE-like switch (ChangeDatabaseAsync) is followed here.
            if (!string.Equals(exact.Database, Database, StringComparison.Ordinal) && !string.IsNullOrEmpty(Database)) exact.ChangeDatabase(Database);
            return exact;
        }
    }

    /// <summary>Commands made through <see cref="System.Data.Common.DbConnection.CreateCommand"/> (Core's) can read results exactly.</summary>
    protected override System.Data.Common.DbCommand CreateDbCommand() => new ClickHouseQueryCommand(this);

    internal static ClickHouseHttpConnection Create(ClickHouseClientSettings settings, Endpoint endpoint, int connectTimeoutS, Func<Stream>? transport = null)
    {
        ClickHouseHttpConnection? connection = null;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None, // the driver decodes compressed responses itself
            // Below the server's keep_alive_timeout (30 s by default), so an idle socket is dropped here before the server
            // closes it under a new request.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            ConnectTimeout = TimeSpan.FromSeconds(connectTimeoutS is > 0 ? connectTimeoutS : 15),
            // The connect callback below dials; nothing else may.
            // The self-test's in-memory transport, or a socket.
            ConnectCallback = transport != null ? (_, _) => ValueTask.FromResult(transport()) : (ctx, ct) => connection!.ConnectAsync(ctx, ct),
        };
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            RemoteCertificateValidationCallback = endpoint.Validate,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        };
        var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        connection = new ClickHouseHttpConnection(new ClickHouseClientSettings(settings) { HttpClient = http }, http, endpoint, settings, connectTimeoutS);
        return connection;
    }

    /// <summary>
    /// Every socket of this connection: to the server's own address, or to the SSH forward's loopback port while the URL
    /// keeps the server's real name (SNI and the certificate check use it). Each stream is remembered until it closes.
    /// </summary>
    async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var (host, port) = Endpoint.Dial ?? (ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new DnsEndPoint(host, port), ct).ConfigureAwait(false);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        var stream = new TrackedStream(new NetworkStream(socket, ownsSocket: true), s => _streams.TryRemove(s, out _));
        _streams[stream] = 0;
        return stream;
    }

    /// <summary>
    /// Closes every socket open now, so a read blocked on a response ends at once with an I/O error. New requests open new
    /// sockets. Used by Cancel (the server-side KILL QUERY then runs on a socket of its own) and by Close.
    /// </summary>
    public void AbortStreams()
    {
        foreach (var s in _streams.Keys)
            try { s.Dispose(); } catch { /* already closed */ }
    }

    /// <summary>
    /// The driver reads a response body with a synchronous <c>Read()</c> that no token reaches once the headers have come:
    /// the provider's own reads (metadata, plans, the open query, a kill) hold this while they read, so their token ends a
    /// read the server stopped sending by cutting the connection's sockets.
    /// </summary>
    public CancellationTokenRegistration CutOnCancel(CancellationToken ct) => ct.Register(static c => ((ClickHouseHttpConnection)c!).AbortStreams(), this);

    /// <summary><see cref="CutOnCancel(CancellationToken)"/> for a connection that may be another driver's (then nothing).</summary>
    internal static CancellationTokenRegistration CutOnCancel(System.Data.Common.DbConnection connection, CancellationToken ct) =>
        connection is ClickHouseHttpConnection c ? c.CutOnCancel(ct) : default;

    /// <summary>
    /// <c>KILL QUERY WHERE query_id = …</c> on a request of its own: stops exactly the statement Querithm started under that
    /// id (never another of the user's), bounded by <paramref name="limit"/>. ASYNC: the server acknowledges at once and the
    /// statement ends at its next check; ending the read here never waits for that.
    /// </summary>
    public async Task<bool> KillQueryAsync(string queryId, TimeSpan limit)
    {
        using var cts = new CancellationTokenSource(limit);
        await using var cut = CutOnCancel(cts.Token);
        await using var cmd = CreateCommand();
        cmd.CommandTimeout = 0;
        cmd.CommandText = "KILL QUERY WHERE query_id = {qid:String} ASYNC";
        cmd.QueryId = "querithm-kill-" + Guid.NewGuid().ToString("N");
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "qid", Value = queryId, ClickHouseType = "String" });
        await using var r = await cmd.ExecuteReaderAsync(cts.Token).ConfigureAwait(false);
        var found = false;
        while (r.Read()) found = true;
        return found;
    }

    /// <summary>
    /// A connection of its own with the same server, user and database (a new HTTP client): what Cancel sends the KILL QUERY on,
    /// so the kill does not depend on this connection, which Core may close right after the cancel.
    /// </summary>
    public ClickHouseHttpConnection Sibling()
    {
        var sibling = Create(_settings, Endpoint, _connectTimeoutS);
        sibling.Version = Version;
        sibling.ServerTimeZone = ServerTimeZone;
        sibling.ReadOnlyLevel = ReadOnlyLevel;
        if (!string.IsNullOrEmpty(Database)) sibling.ChangeDatabase(Database);
        return sibling;
    }

    /// <summary>Close also ends a response still being read (§7 step 4: the last resort when a cancel was never acknowledged).</summary>
    public override void Close()
    {
        try { _http.CancelPendingRequests(); } catch (ObjectDisposedException) { /* disposed */ }
        AbortStreams();
        base.Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            AbortStreams();
            _exact?.Dispose();
            _http.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>A socket stream that tells its connection when it closes.</summary>
    sealed class TrackedStream(Stream inner, Action<Stream> closed) : Stream
    {
        int _closed;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
            {
                closed(this);
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                closed(this);
                await inner.DisposeAsync().ConfigureAwait(false);
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// How one profile reaches the server: the URL's host and port (TLS checks the certificate against that host), where the
/// sockets actually go (<see cref="Dial"/>: the SSH forward), and the certificate rule of the profile's TLS mode.
/// </summary>
internal sealed record Endpoint(string Scheme, string Host, int Port, (string Host, int Port)? Dial, CertificateRule Rule, X509Certificate2Collection? Roots)
{
    /// <summary>Why the last handshake's certificate was refused (read when the connect fails), or null.</summary>
    public TlsCertReason? Failure { get; private set; }

    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        var problem = ClickHouseConnections.CertificateProblem(certificate, chain, errors, Rule, Host, Roots);
        if (problem != null) Failure = problem;
        return problem == null;
    }
}

/// <summary>What the TLS handshake checks: nothing (Require, a warned downgrade), the chain (Verify CA), or chain and name.</summary>
internal enum CertificateRule { None, Chain, ChainAndName }
