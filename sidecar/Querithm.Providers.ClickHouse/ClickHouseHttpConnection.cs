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
using Querithm.Contract.Providers;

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

    /// <summary>The profile's connect timeout in seconds as given (0: none): the open's reads are bounded at max(5 s, twice it).</summary>
    internal int ProfileTimeoutS => Math.Max(0, _connectTimeoutS);

    /// <summary>Where the sockets go and what TLS checks, as <see cref="ClickHouseConnections.Create"/> decided it.</summary>
    internal Endpoint Endpoint { get; }

    /// <summary>"26.8.58.3", read at open (the driver no longer reports one).</summary>
    public string Version { get; internal set; } = "";

    /// <summary>The server's time zone (<c>timezone()</c>), read at open.</summary>
    public string? ServerTimeZone { get; internal set; }

    /// <summary>The user's <c>readonly</c> level at open (0 writes, 1 reads only and changes no setting, 2 reads and sets).</summary>
    public int ReadOnlyLevel { get; internal set; }

    /// <summary>
    /// Whether this user may stop its statements on the server (<c>KILL QUERY</c> needs <c>SELECT ON system.processes</c>):
    /// probed at open (lead review 2); null when the probe could not tell.
    /// </summary>
    public bool? CanKill { get; internal set; }

    /// <summary>What a cancel or timeout on a connection whose user cannot kill tells the run.</summary>
    internal const string MayStillRunNote =
        "This ClickHouse user may not stop statements on the server (KILL QUERY needs SELECT ON system.processes), so the server may still run it until it ends.";

    readonly System.Collections.Concurrent.ConcurrentDictionary<Action<ProviderMessage>, byte> _listeners = new();

    /// <summary>A run's message listener (<see cref="IDbProvider.SubscribeMessages"/>): disposing it stops the messages.</summary>
    internal IDisposable Listen(Action<ProviderMessage> onMessage)
    {
        _listeners[onMessage] = 0;
        return new Unlisten(this, onMessage);
    }

    sealed class Unlisten(ClickHouseHttpConnection owner, Action<ProviderMessage> onMessage) : IDisposable
    {
        public void Dispose() => owner._listeners.TryRemove(onMessage, out _);
    }

    /// <summary>The run on this connection was cancelled or timed out: a user who cannot kill is told the server may still run it.</summary>
    internal void NoteStop()
    {
        if (CanKill != false) return;
        foreach (var l in _listeners.Keys)
            try { l(new ProviderMessage(Severity.Warning, MayStillRunNote)); } catch { /* a listener's own failure */ }
    }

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
            // Lead review 2: JSON travels as its text (output_format_binary_write_json_as_string, which the driver sends), so a
            // nanosecond time in a typed path keeps every digit; a readonly = 1 user may send no setting, so its JSON results run
            // again as toString instead (ClickHouseQueryCommand).
            var exact = _exact ??= new ClickHouseConnection(new ClickHouseClientSettings(_settings)
            {
                HttpClient = _http, ReadStringsAsByteArrays = true, JsonReadMode = ExactJsonAsText ? JsonReadMode.String : JsonReadMode.Binary,
            });
            // The database is a per-request setting: the user's USE-like switch (ChangeDatabaseAsync) is followed here.
            if (!string.Equals(exact.Database, Database, StringComparison.Ordinal) && !string.IsNullOrEmpty(Database)) exact.ChangeDatabase(Database);
            return exact;
        }
    }

    /// <summary>The exact twin reads JSON as text (a user who may send settings); otherwise JSON columns run again as text.</summary>
    internal bool ExactJsonAsText => ReadOnlyLevel != 1;

    /// <summary>Commands made through <see cref="System.Data.Common.DbConnection.CreateCommand"/> (Core's) can read results exactly.</summary>
    protected override System.Data.Common.DbCommand CreateDbCommand() => new ClickHouseQueryCommand(this);

    internal static ClickHouseHttpConnection Create(ClickHouseClientSettings settings, Endpoint endpoint, int connectTimeoutS, Func<Stream>? transport = null)
    {
        ClickHouseHttpConnection? connection = null;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            // A redirect would send the statement (user data) again to wherever the server or a proxy points, and under any
            // TLS mode but Verify full to any host: the request fails with the redirect status instead (QA 2026-12-09).
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None, // the driver decodes compressed responses itself
            // Below the server's keep_alive_timeout (30 s by default), so an idle socket is dropped here before the server
            // closes it under a new request.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            // The connect timeout is the connect callback's own (ConnectAsync): the handler's ends a connect with a bare
            // TaskCanceledException, which read as a cancel or a query timeout (lead review of D5).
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
        var http = new HttpClient(new FailureReader(handler, () => connection!), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        connection = new ClickHouseHttpConnection(new ClickHouseClientSettings(settings) { HttpClient = http }, http, endpoint, settings, connectTimeoutS);
        return connection;
    }

    /// <summary>In an error's <see cref="Exception.Data"/>: the statement may have written rows before it failed.</summary>
    internal const string WroteKey = "Querithm.Wrote";

    /// <summary>What the last response said: a failure after rows were written, or one ClickHouse itself did not answer.</summary>
    internal bool FailedAfterWriting { get; private set; }

    /// <summary>
    /// Reads from a failed response's headers, which the driver drops, how many rows the statement had written
    /// (<c>X-ClickHouse-Summary</c>). A 5xx without ClickHouse's own error code is a proxy's: the server may have run it all.
    /// </summary>
    sealed class FailureReader(HttpMessageHandler inner, Func<ClickHouseHttpConnection> owner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            owner().FailedAfterWriting = !response.IsSuccessStatusCode
                && (WrittenRows(response) > 0 || ((int)response.StatusCode >= 500 && !response.Headers.Contains("X-ClickHouse-Exception-Code")));
            return response;
        }

        static long WrittenRows(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("X-ClickHouse-Summary", out var values) || values.FirstOrDefault() is not { Length: > 0 and < 4096 } text) return 0;
            try
            {
                using var summary = System.Text.Json.JsonDocument.Parse(text);
                return summary.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && summary.RootElement.TryGetProperty("written_rows", out var rows) && long.TryParse(rows.ToString(), out var n) ? n : 0;
            }
            catch (System.Text.Json.JsonException) { return 0; }
        }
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
        var limitS = _connectTimeoutS is > 0 ? _connectTimeoutS : 15;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(limitS));
        try
        {
            await socket.ConnectAsync(new DnsEndPoint(host, port), limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            socket.Dispose();
            // The connect phase failed (refused, no route, unknown name, or no answer within the connect timeout): said as
            // such, never as the caller's cancel. The handler wraps it in an HttpRequestException (ConnectionError).
            throw new ClickHouseConnectException(ex is OperationCanceledException
                ? $"{host}:{port} did not answer within the connect timeout ({limitS} s)."
                : $"{host}:{port}: {(ex as SocketException)?.SocketErrorCode.ToString() ?? ex.Message}.", ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        var stream = new TrackedStream(new NetworkStream(socket, ownsSocket: true), s => _streams.TryRemove(s, out _));
        _streams[stream] = 0;
        if (Volatile.Read(ref _timeoutS) is > 0 and var timedOut)
        {
            // The command's timeout fired while this socket connected: its request must not reach the server.
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new ClickHouseTimeoutException(timedOut);
        }
        return stream;
    }

    /// <summary>
    /// Closes every socket open now, so a read blocked on a response ends at once with an I/O error. New requests open new
    /// sockets. Used by Cancel (the server-side KILL QUERY then runs on a socket of its own) and by Close.
    /// </summary>
    public void AbortStreams() => AbortStreams(null);

    /// <summary>The command timeout that fired on this connection (0: none): a socket that connects after it sends nothing.</summary>
    int _timeoutS;

    /// <summary>A new command starts: a timeout an earlier one left on this connection no longer applies.</summary>
    internal void ClearTimeout() => Volatile.Write(ref _timeoutS, 0);

    /// <summary>
    /// <see cref="AbortStreams()"/> because a command ran past its timeout (<paramref name="timeoutS"/>): a read on a cut
    /// socket then ends with <see cref="ClickHouseTimeoutException"/>, which says so, instead of an I/O error.
    /// </summary>
    internal void AbortStreams(int? timeoutS)
    {
        // Review round 1: a socket still connecting when the timer fired is not in the list yet; it ends at its connect.
        if (timeoutS is { } t0) Volatile.Write(ref _timeoutS, t0);
        foreach (var s in _streams.Keys)
        {
            if (timeoutS is { } t && s is TrackedStream tracked) tracked.TimeoutS = t;
            try { s.Dispose(); } catch { /* already closed */ }
        }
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
        sibling.CanKill = CanKill;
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
    internal sealed class TrackedStream(Stream inner, Action<Stream> closed) : Stream
    {
        /// <summary>Set when the socket was cut for a command timeout: reads then throw <see cref="ClickHouseTimeoutException"/>.</summary>
        int _timeoutS;
        public int TimeoutS { get => Volatile.Read(ref _timeoutS); set => Volatile.Write(ref _timeoutS, value); }

        Exception Why(Exception e) => TimeoutS is > 0 and var t ? new ClickHouseTimeoutException(t, e) : e;

        /// <summary>
        /// A read that found the end of a socket this connection cut (a cancel, a timeout, Close) throws instead: on some
        /// platforms the cut socket reads as a clean end, and a response without a length then ended as a whole, empty
        /// answer — a cancelled metadata read returned an empty list (CI run 48278871621, Linux and macOS). A zero-byte read
        /// (the handler's wait for data) still returns 0.
        /// </summary>
        int Checked(int n, int asked) =>
            n == 0 && asked > 0 && Volatile.Read(ref _closed) == 1
                ? throw Why(new IOException("The connection was closed while its response was being read."))
                : n;

        int _closed;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return Checked(inner.Read(buffer, offset, count), count); }
            catch (Exception e) when (TimeoutS > 0 && e is not ClickHouseTimeoutException) { throw Why(e); }
        }

        public override int Read(Span<byte> buffer)
        {
            try { return Checked(inner.Read(buffer), buffer.Length); }
            catch (Exception e) when (TimeoutS > 0 && e is not ClickHouseTimeoutException) { throw Why(e); }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { return Checked(await inner.ReadAsync(buffer, ct).ConfigureAwait(false), buffer.Length); }
            catch (Exception e) when (TimeoutS > 0 && e is not ClickHouseTimeoutException) { throw Why(e); }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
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

/// <summary>The TCP connect to the server failed (refused, unreachable, or no answer within the connect timeout).</summary>
public sealed class ClickHouseConnectException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// The statement ran past the profile's command timeout: Querithm cut its read and killed it on the server. An
/// <see cref="OperationCanceledException"/>, so Core names the query timeout (lead review of D5: the timeout is not the
/// <c>max_execution_time</c> setting, which a readonly = 1 user may not send).
/// </summary>
public sealed class ClickHouseTimeoutException(int timeoutS, Exception? inner = null)
    : OperationCanceledException($"The statement ran longer than the query timeout ({timeoutS} s) and was stopped. Raise the timeout in the connection's settings, or set it to 0 for none.", inner);
