using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// One Querithm connection to one Cassandra node (Phase D8): one TCP socket, protocol v4, one request at a time. It dials
/// only the endpoint it was given (D2), never sends a request twice (D7), and lets the server set the write times (D8).
/// <para>
/// The protocol has no cancel message, so a wait can end early only by closing the socket (<see cref="Cancel"/>, a command's
/// timer, the caller's token, <see cref="Close"/>). Any failure in the middle of a request closes it too: what the server
/// sends next would be read as the answer to another statement. Only the server's own ERROR reply leaves it usable.
/// </para>
/// </summary>
internal sealed class CassandraConnection(CassandraSettings settings) : DbConnection
{
    /// <summary>A request on its way, so that <see cref="Cancel"/> ends exactly the command it was meant for.</summary>
    sealed class Flight(CassandraCommand? command)
    {
        public CassandraCommand? Command { get; } = command;
        public bool Stopped;
    }

    readonly Lock _gate = new();
    readonly byte[] _header = new byte[CqlFrameIO.HeaderBytes];
    readonly ConcurrentDictionary<Subscription, Action<ProviderMessage>> _listeners = new();
    Socket? _socket;
    Stream? _stream;
    Flight? _flight;
    short _streamId;
    ConnectionState _state = ConnectionState.Closed;
    string _database = "";
    bool _disposed;
    /// <summary>The connection broke in the check after a schema change, which only says that the check failed: the next request tells the loss.</summary>
    bool _lossUntold;

    /// <summary>Set where the connection runs through an SSH tunnel: whether that is still up.</summary>
    internal Func<bool>? TunnelAlive { get; set; }

    internal CassandraSettings Settings => settings;

    /// <summary>What answered, and its version; read at open.</summary>
    public CassandraProduct Product { get; private set; } = new(CassandraProduct.Cassandra, "");

    int _noticeTaken;
    /// <summary><see cref="CassandraProduct.Notice"/>, once for this connection: null for Apache Cassandra and after the first call.</summary>
    public string? TakeNotice() => Product.Notice is { } notice && Interlocked.Exchange(ref _noticeTaken, 1) == 0 ? notice : null;

    /// <summary>The text columns of <c>system.local</c> at open: data_center, cluster_name, release_version, ….</summary>
    public IReadOnlyDictionary<string, string?> Local { get; private set; } = FrozenDictionary<string, string?>.Empty;

    /// <summary>
    /// The keyspace in use, spelled as the server has it: the last one it confirmed. It keeps its value after the connection
    /// closed (D5), so a tab whose connection was lost opens the next one in the same keyspace.
    /// </summary>
    public override string Database => Volatile.Read(ref _database);
    public override string DataSource => settings.Endpoint.ToString();
    internal string ProfileId => settings.ProfileId;
    public override string ServerVersion => Product.Version;
    public override ConnectionState State { get { lock (_gate) return _state; } }

    [AllowNull]
    public override string ConnectionString
    {
        get => $"Contact Points={settings.Endpoint.Host};Port={settings.Endpoint.Port}";
        set => throw new NotSupportedException("A Cassandra connection is made from its settings.");
    }

    // ---------------------------------------------------------------- messages

    /// <summary>The traces of the run that is listening (<see cref="CassandraCommand.Tracing"/>).</summary>
    internal CassandraTraces Traces => field ??= new(this);

    /// <summary>A run's message listener (<c>IDbProvider.SubscribeMessages</c>): disposing it stops the messages, and the traces nobody read go with it.</summary>
    public IDisposable Listen(Action<ProviderMessage> onMessage)
    {
        Traces.Clear();
        var subscription = new Subscription(this);
        _listeners[subscription] = onMessage;
        return subscription;
    }

    sealed class Subscription(CassandraConnection owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner._listeners.TryRemove(this, out _)) owner.Traces.Clear();
        }
    }

    /// <param name="outcome">The text says what became of the statement, or that nobody knows (<see cref="ProviderMessage.SaysOutcome"/>).</param>
    internal void Warn(string text, bool outcome = false)
    {
        foreach (var listener in _listeners.Values)
            try { listener(new ProviderMessage(Severity.Warning, text, SaysOutcome: outcome)); } catch { /* a listener's own failure is not the statement's */ }
    }

    // ---------------------------------------------------------------- open

    public override async Task OpenAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != ConnectionState.Closed) throw new InvalidOperationException("The connection is open already.");
            _state = ConnectionState.Connecting;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(settings.ConnectTimeout);
        try
        {
            await ConnectAsync(limit.Token).ConfigureAwait(false);
            var supported = await StartAsync(limit.Token).ConfigureAwait(false);
            await ReadLocalAsync(supported, limit.Token).ConfigureAwait(false);
            if (Product.Refusal is { } refusal) throw new CassandraConnectException(refusal);
            if (!string.IsNullOrEmpty(settings.Keyspace)) await UseAsync(settings.Keyspace, limit.Token).ConfigureAwait(false);
            lock (_gate)
            {
                // Closed by another thread while it opened.
                if (_state != ConnectionState.Connecting) throw new CassandraConnectException($"The connection to {settings.Endpoint} was closed while it opened.");
                _state = ConnectionState.Open;
            }
        }
        catch (Exception ex)
        {
            Break();
            if (ct.IsCancellationRequested) throw new OperationCanceledException("Cancelled.", ex, ct);
            if (limit.IsCancellationRequested && ex is not (CassandraException or CassandraTlsException))
                throw new CassandraConnectException($"{settings.Endpoint} did not answer within the connect timeout ({settings.ConnectTimeout.TotalSeconds:0.#} s).", ex);
            throw;
        }
    }

    /// <summary>For the self-test: talks over this stream and dials nothing.</summary>
    internal Stream? Transport { get; set; }

    async Task ConnectAsync(CancellationToken ct)
    {
        if (Transport != null) { _stream = Transport; return; }
        var (host, port) = settings.Endpoint.Dial ?? (settings.Endpoint.Host, settings.Endpoint.Port);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        lock (_gate)
        {
            if (_state != ConnectionState.Connecting) { socket.Dispose(); throw new CassandraConnectException("The connection was closed while it opened."); }
            _socket = socket;
        }
        try
        {
            // A server that vanished without a word (power, network) ends a read after about a minute, also with no query timeout.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException) { /* a system without these options: Cancel and the query timeout still end a read */ }
        try { await socket.ConnectAsync(host.Trim('[', ']'), port, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            var why = ex is SocketException s ? s.SocketErrorCode.ToString() : "not a host name";
            throw new CassandraConnectException($"{settings.Endpoint} could not be reached ({why}). Check the host and the port, and that the server is running.", ex);
        }
        Stream stream = new NetworkStream(socket, ownsSocket: true);
        if (settings.Endpoint.Tls) stream = await CassandraTls.HandshakeAsync(stream, settings.Endpoint, ct).ConfigureAwait(false);
        _stream = stream;
    }

    /// <summary>OPTIONS, STARTUP and the sign-in. Returns what the server says it supports.</summary>
    async Task<Dictionary<string, string[]>> StartAsync(CancellationToken ct)
    {
        Dictionary<string, string[]> supported;
        using (var reply = await FirstAsync(ct).ConfigureAwait(false))
        {
            Expect(reply, CqlOpcode.Supported);
            var r = new CqlReader(reply.Body);
            CqlPrefix.Read(ref r, reply.Flags);
            supported = r.StringMultimap();
        }
        var startup = Request(CqlOpcode.Startup);
        startup.StringMap(("CQL_VERSION", "3.0.0"), ("DRIVER_NAME", "Querithm"));
        string authenticator;
        using (var reply = await ExchangeAsync(startup, null, false, null, ct).ConfigureAwait(false))
        {
            if (reply.Opcode == CqlOpcode.Ready) return supported;
            Expect(reply, CqlOpcode.Authenticate);
            var r = new CqlReader(reply.Body);
            CqlPrefix.Read(ref r, reply.Flags);
            authenticator = r.String();
        }
        await SignInAsync(authenticator, ct).ConfigureAwait(false);
        return supported;
    }

    /// <summary>The first request on the socket. What goes wrong here is the wrong port, protocol or TLS setting far more often than a broken server.</summary>
    async Task<CqlFrame> FirstAsync(CancellationToken ct)
    {
        try { return await ExchangeAsync(Request(CqlOpcode.Options), null, false, null, ct).ConfigureAwait(false); }
        catch (CassandraConnectionLostException ex)
        {
            throw new CassandraConnectException(settings.Endpoint.Tls
                ? "The server closed the connection right after the TLS handshake. It may ask for a client certificate. " + CassandraErrors.NoClientCertificate
                : settings.Endpoint.Dial != null ? CassandraTls.NoAnswerThroughTunnel(settings.Endpoint) : CassandraErrors.MayNeedTls, ex);
        }
        catch (CassandraProtocolException ex) when (ex.FirstByte is { } first)
        {
            // 20 to 23: a TLS record. 0x81 to 0x8F: another version of the protocol.
            throw first is >= 20 and <= 23 && !settings.Endpoint.Tls ? new CassandraConnectException(CassandraErrors.NeedsTls, ex)
                : first is > 0x80 and < 0x90 ? new CassandraConnectException(CassandraErrors.OtherProtocol, ex)
                : new CassandraConnectException($"{settings.Endpoint} answered, but not as a Cassandra server does. Check the port.", ex);
        }
        catch (CassandraServerException ex) when (ex.Code == CqlError.Protocol) { throw new CassandraConnectException(CassandraErrors.OtherProtocol, ex); }
    }

    static void Expect(CqlFrame reply, CqlOpcode wanted)
    {
        if (reply.Opcode != wanted) throw new CassandraProtocolException($"reply kind 0x{(byte)reply.Opcode:X2}, 0x{(byte)wanted:X2} was expected");
    }

    /// <summary>
    /// The sign-ins that take the user name and password as they are (SASL PLAIN, one step): Cassandra's own and the ones the
    /// Go driver has sent a password to by default (conn.go of its 1.x line). Any other class gets nothing (§8 of the plan).
    /// </summary>
    static readonly FrozenSet<string> PasswordSignIns = new[]
    {
        "org.apache.cassandra.auth.PasswordAuthenticator",
        "org.apache.cassandra.auth.MutualTlsWithPasswordFallbackAuthenticator",
        "com.instaclustr.cassandra.auth.SharedSecretAuthenticator",
        "com.instaclustr.cassandra.auth.InstaclustrPasswordAuthenticator",
        "com.datastax.bdp.cassandra.auth.DseAuthenticator",
        "io.aiven.cassandra.auth.AivenAuthenticator",
        "com.ericsson.bss.cassandra.ecaudit.auth.AuditPasswordAuthenticator",
        "com.ericsson.bss.cassandra.ecaudit.auth.AuditAuthenticator",
        "com.amazon.helenus.auth.HelenusAuthenticator",
        "com.scylladb.auth.SaslauthdAuthenticator",
        "com.scylladb.auth.TransitionalAuthenticator",
    }.ToFrozenSet(StringComparer.Ordinal);

    async Task SignInAsync(string authenticator, CancellationToken ct)
    {
        if (!PasswordSignIns.Contains(authenticator)) throw new CassandraSignInException(CassandraErrors.UnknownSignIn);
        var user = settings.Username ?? "";
        var password = settings.Password ?? "";
        if (user.Length == 0) throw new CassandraSignInException(CassandraErrors.NoUserName);
        if (user.Contains('\0') || password.Contains('\0')) throw new CassandraSignInException("Sign-in failed: a user name or password cannot hold a NUL character.");
        // PLAIN: a zero byte, the name, a zero byte, the password. Written straight into the frame, which is wiped once it is sent.
        var size = 2 + Encoding.UTF8.GetByteCount(user) + Encoding.UTF8.GetByteCount(password);
        var request = Request(CqlOpcode.AuthResponse, capacity: CqlFrameIO.HeaderBytes + 4 + size);
        try
        {
            request.Int(size);
            request.Byte(0);
            request.Utf8(user);
            request.Byte(0);
            request.Utf8(password);
            using var reply = await ExchangeAsync(request, null, false, null, ct).ConfigureAwait(false);
            if (reply.Opcode == CqlOpcode.AuthChallenge) throw new CassandraSignInException(CassandraErrors.UnknownSignIn);
            Expect(reply, CqlOpcode.AuthSuccess);
        }
        catch (CassandraServerException ex) when (ex.Code == CqlError.BadCredentials)
        {
            throw new CassandraSignInException($"Sign-in failed: check the user name and password. ({ex.Message})", ex);
        }
        finally { request.Clear(); }
    }

    /// <summary>One read of <c>system.local</c>, all columns: a named one that an unlisted product lacks would fail the open.</summary>
    async Task ReadLocalAsync(Dictionary<string, string[]> supported, CancellationToken ct)
    {
        using var result = await OwnQueryAsync("SELECT * FROM system.local WHERE key = 'local'", ct).ConfigureAwait(false);
        var local = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (result is { Kind: CqlResultKind.Rows, RowCount: > 0 })
        {
            var r = new CqlReader(result.Buffer.AsSpan(result.RowsAt, result.Bytes - result.RowsAt));
            foreach (var column in result.Columns)
            {
                var some = r.Bytes(out var cell);
                if (!some || column.Type.Kind is not (CqlKind.Text or CqlKind.Ascii)) continue;
                try { local[column.Name] = CassandraErrors.Shorten(CassandraValues.Text(cell)); }
                catch (CassandraValueException) { /* not text: as if the server had not said it */ }
            }
        }
        Local = local;
        Product = CassandraProduct.Detect(settings.Endpoint.Host, supported, local);
    }

    // ---------------------------------------------------------------- one request, one reply

    /// <summary>For tests: called when an answer has been read and does not count yet: the last moment a Cancel or a close still wins.</summary>
    internal Action? AnswerRead { get; set; }

    internal CqlWriter Request(CqlOpcode opcode, CqlFrameFlags flags = CqlFrameFlags.None, int capacity = 256)
    {
        _streamId = (short)((_streamId + 1) & 0x7FFF);
        return new CqlWriter(opcode, _streamId, flags, capacity);
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns its reply. Throws the server's ERROR as
    /// <see cref="CassandraServerException"/>, and closes the connection on everything else that goes wrong.
    /// </summary>
    /// <param name="command">Whose request it is, for <see cref="Cancel"/>; null for Querithm's own.</param>
    /// <param name="runs">The request runs a statement of the user's: an unknown outcome is then said.</param>
    /// <param name="clock">The command's timer, or null for a request under another limit.</param>
    internal async Task<CqlFrame> ExchangeAsync(CqlWriter request, CassandraCommand? command, bool runs, CommandClock? clock, CancellationToken ct,
        int limitBytes = CassandraLimits.MaxFrameBytes)
    {
        // Up to the write below nothing has left, so what goes wrong leaves the connection as it is.
        if (ct.IsCancellationRequested) throw Stopped(false, null, ct);
        if (clock is { Left: { } left } && left <= TimeSpan.Zero) throw new CassandraTimeoutException(clock.TimeoutS, false, null);
        var frame = request.Frame();
        var flight = new Flight(command);
        using var limit = clock?.Start(ct);
        Stream stream;
        int most;
        lock (_gate)
        {
            // Asked first: a Cancel may have closed the connection just as the reply before this request came.
            if (command is { StopRequested: true }) throw Stopped(false, null, ct);
            if (_state is not (ConnectionState.Open or ConnectionState.Connecting) || _stream == null)
                throw new CassandraConnectionLostException("The connection to the server is closed.", mayHaveRun: false) { LossWasTold = !_lossUntold, TunnelClosed = TunnelAlive?.Invoke() == false };
            if (_flight != null) throw new InvalidOperationException("The connection is already running a statement.");
            stream = _stream;
            most = _state == ConnectionState.Connecting ? CassandraLimits.MaxSignInFrameBytes : limitBytes;
            _flight = flight;
        }
        var id = request.StreamId;
        var token = limit?.Token ?? ct;
        try
        {
            await stream.WriteAsync(frame, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            while (true)
            {
                var reply = await CqlFrameIO.ReadAsync(stream, _header, token, most).ConfigureAwait(false);
                // An error may come on stream 0 instead of the request's, when the server could not read the request.
                if (reply.Opcode == CqlOpcode.Error)
                    using (reply)
                    {
                        AnswerRead?.Invoke();
                        throw ErrorOf(reply);
                    }
                if (reply.StreamId == id)
                {
                    AnswerRead?.Invoke();
                    // The answer or the Cancel, never both: a run whose answer counts is not closed by its own Cancel, so nobody is
                    // told "applied" by the answer and "may or may not have been applied" because the connection is gone.
                    lock (_gate)
                        if (!flight.Stopped && _stream == stream)
                        {
                            _flight = null;
                            return reply;
                        }
                    reply.Dispose();
                    throw new OperationCanceledException("The connection was closed just as the answer came.");
                }
                reply.Dispose();
                // Events come on negative streams. None is asked for, so they are skipped.
                if (reply.StreamId >= 0) throw new CassandraProtocolException($"a reply to request {reply.StreamId} instead of {id}");
            }
        }
        catch (CassandraServerException ex)
        {
            // After an error in the protocol itself the server hangs up.
            if (ex.Code == CqlError.Protocol) Break();
            throw;
        }
        catch (Exception ex)
        {
            Break();
            if (Volatile.Read(ref flight.Stopped) || ct.IsCancellationRequested) throw Stopped(runs, ex, ct);
            if (clock is { Expired: true }) throw new CassandraTimeoutException(clock.TimeoutS, runs, ex);
            switch (ex)
            {
                case CassandraProtocolException protocol: protocol.MayHaveRun = runs; throw;
                case IOException or SocketException or ObjectDisposedException or AuthenticationException or OperationCanceledException:
                    throw new CassandraConnectionLostException("The connection to the server was lost before it answered.", runs, ex) { TunnelClosed = TunnelAlive?.Invoke() == false };
                default: throw;
            }
        }
        finally
        {
            clock?.Stop();
            lock (_gate)
                if (_flight == flight) _flight = null;
        }
    }

    static CassandraStoppedException Stopped(bool mayHaveRun, Exception? inner, CancellationToken ct) => new("The statement was cancelled.", mayHaveRun, inner, ct);

    static CassandraServerException ErrorOf(CqlFrame reply)
    {
        var r = new CqlReader(reply.Body);
        var prefix = CqlPrefix.Read(ref r, reply.Flags);
        return CassandraServerException.Read(ref r, prefix.TraceId);
    }

    /// <summary>A result, with the connection's own part of it kept: the keyspace a <c>USE</c> chose.</summary>
    internal CqlResult Take(CqlFrame reply, CqlColumn[]? known = null)
    {
        try
        {
            var result = CqlResult.Read(reply, known);
            if (result is { Kind: CqlResultKind.SetKeyspace, Keyspace: { } keyspace }) Volatile.Write(ref _database, keyspace);
            return result;
        }
        catch (CassandraProtocolException) { Break(); throw; }
    }

    /// <summary>Writes a request's text and parameters: QUERY and EXECUTE share them.</summary>
    internal static void WriteParameters(CqlWriter w, CqlConsistency consistency, CqlConsistency? serial, byte[]?[]? values, int pageSize, byte[]? pagingState)
    {
        w.Short((int)consistency);
        w.Byte((byte)((values != null ? 0x01 : 0) | (pageSize > 0 ? 0x04 : 0) | (pagingState != null ? 0x08 : 0) | (serial != null ? 0x10 : 0)));
        if (values != null)
        {
            w.Short(values.Length);
            foreach (var v in values) w.Bytes(v);
        }
        if (pageSize > 0) w.Int(pageSize);
        if (pagingState != null) w.Bytes(pagingState);
        if (serial is { } s) w.Short((int)s);
    }

    /// <summary>
    /// One statement of Querithm's own, at LOCAL_ONE whatever the profile's level is: a server refuses a read of its own
    /// tables at EACH_QUORUM or ANY. The first page only, so it must be small.
    /// </summary>
    async Task<CqlResult> OwnQueryAsync(string cql, CancellationToken ct)
    {
        var w = Request(CqlOpcode.Query);
        w.LongString(cql + "\n");
        WriteParameters(w, CqlConsistency.LocalOne, null, null, 5_000, null);
        return Take(await ExchangeAsync(w, null, false, null, ct, CassandraLimits.MaxOwnFrameBytes).ConfigureAwait(false));
    }

    // ---------------------------------------------------------------- keyspace, checks

    async Task UseAsync(string keyspace, CancellationToken ct)
    {
        var before = Volatile.Read(ref _database);
        using var result = await OwnQueryAsync("USE " + CassandraValues.Quote(keyspace), ct).ConfigureAwait(false);
        if (result.Kind == CqlResultKind.SetKeyspace && result.Keyspace == keyspace) return;
        // Which keyspace it is in is unknown, or not the one the tab will believe: the next connection starts where the last good answer was.
        Volatile.Write(ref _database, before);
        Break();
        throw new CassandraProtocolException(result.Kind == CqlResultKind.SetKeyspace ? "an answer to USE that names another keyspace" : "no answer to USE");
    }

    public override Task ChangeDatabaseAsync(string databaseName, CancellationToken ct = default) => UseAsync(databaseName, ct);

    /// <summary>The connection still answers (<c>IDbProvider.ValidateAsync</c>).</summary>
    public async Task ValidateAsync(CancellationToken ct)
    {
        using var result = await OwnQueryAsync("SELECT release_version FROM system.local", ct).ConfigureAwait(false);
    }

    /// <summary>How long a schema change waits for the nodes to agree, and between two looks.</summary>
    internal TimeSpan AgreementLimit { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>How much longer a read of that check may take before it is given up, which closes the connection.</summary>
    internal TimeSpan AgreementGrace { get; set; } = TimeSpan.FromSeconds(5);
    static readonly TimeSpan AgreementPause = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// After a schema change: waits until every node reports this node's schema version, at most <see cref="AgreementLimit"/>,
    /// and warns when they do not. It reads <c>system.peers</c> and dials nobody. The change itself is done, so nothing
    /// here fails the statement; a Cancel ends the wait.
    /// </summary>
    internal async Task WaitForSchemaAsync(CassandraCommand command, CancellationToken ct)
    {
        // The time is looked at between two reads, so running out of it leaves the connection usable; a read that does not come
        // back at all ends a little later and closes it.
        var waited = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(AgreementLimit + AgreementGrace);
        try
        {
            while (!await SchemaAgreesAsync(limit.Token).ConfigureAwait(false))
            {
                if (waited.Elapsed + AgreementPause > AgreementLimit) { Warn(CassandraErrors.NotAgreed, outcome: true); return; }
                if (command.StopRequested) { Warn(CassandraErrors.AgreementUnknown, outcome: true); return; }
                await Task.Delay(AgreementPause, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is CassandraException or OperationCanceledException)
        {
            if (ex is CassandraProtocolException) Break(); // rows that make no sense: as after any other reply of that kind
            // The server went away, or did not answer within the limit here; a Cancel, a refusal or a reply without sense is no loss.
            _lossUntold = ex is not (CassandraProtocolException or CassandraServerException) && State != ConnectionState.Open && !ct.IsCancellationRequested && !command.StopRequested;
            Warn(CassandraErrors.AgreementUnknown, outcome: true);
        }
    }

    async Task<bool> SchemaAgreesAsync(CancellationToken ct)
    {
        var peers = await SchemaVersionAsync("SELECT schema_version FROM system.peers", ct).ConfigureAwait(false);
        if (peers.Rows == 0) return true;
        var own = await SchemaVersionAsync("SELECT schema_version FROM system.local", ct).ConfigureAwait(false);
        return own.Rows == 1 && own.Version != null && peers.Version == own.Version;
    }

    /// <summary>The version all rows have, or null when they differ or one has none. Nothing is collected: the server decides how many rows come.</summary>
    async Task<(int Rows, Guid? Version)> SchemaVersionAsync(string cql, CancellationToken ct)
    {
        using var result = await OwnQueryAsync(cql, ct).ConfigureAwait(false);
        if (result.Kind != CqlResultKind.Rows || result.Columns.Length != 1) return (0, null);
        Guid? version = null;
        var r = new CqlReader(result.Buffer.AsSpan(result.RowsAt, result.Bytes - result.RowsAt));
        for (var i = 0; i < result.RowCount; i++)
        {
            Guid? row = r.Bytes(out var cell) && cell.Length == 16 ? CassandraValues.Uuid(result.Columns[0].Type, cell) : null;
            if (row == null || (i > 0 && row != version)) return (result.RowCount, null);
            version = row;
        }
        return (result.RowCount, version);
    }

    // ---------------------------------------------------------------- end

    /// <summary>
    /// Ends <paramref name="command"/>: between pages it only stops asking and the connection stays; in the middle of a request
    /// it closes the socket, so the wait ends at once and the pool drops the connection. Never touches another command's request.
    /// </summary>
    internal void Cancel(CassandraCommand command)
    {
        (Socket?, Stream?) taken;
        lock (_gate)
        {
            if (_flight == null || _flight.Command != command) return;
            Volatile.Write(ref _flight.Stopped, true);
            // Taken under the same lock: the reply may come now and another command start, whose socket this must not close.
            taken = Leave();
        }
        Drop(taken, abort: true);
    }

    /// <summary>Closes the socket at once, without a goodbye: a read waiting on it ends with an error.</summary>
    internal void Break() => End(abort: true);

    void End(bool abort)
    {
        (Socket?, Stream?) taken;
        lock (_gate)
        {
            abort |= _flight != null;
            taken = Leave();
        }
        Drop(taken, abort);
    }

    /// <summary>Under the lock: the connection is closed from here on, and its socket is the caller's to close outside of it.</summary>
    (Socket?, Stream?) Leave()
    {
        var taken = (_socket, _stream);
        (_state, _socket, _stream) = (ConnectionState.Closed, null, null);
        return taken;
    }

    static void Drop((Socket?, Stream?) taken, bool abort)
    {
        var (socket, stream) = taken;
        try
        {
            if (abort) socket?.Close(0);
            else socket?.Dispose();
            stream?.Dispose(); // the TLS state; its socket is closed already
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) { /* closed already */ }
    }

    /// <summary>
    /// Also ends a request still waited for (the last resort of §7 step 4). Never blocks: there is nothing to say to the
    /// server, which notices the closed socket itself.
    /// </summary>
    public override void Close() => End(abort: false);

    public override Task CloseAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate) _disposed = true;
            Close();
            _listeners.Clear();
        }
        base.Dispose(disposing);
    }

    protected override DbCommand CreateDbCommand() => new CassandraCommand(this) { Consistency = settings.Consistency };

    /// <summary>
    /// A command for a read of Querithm's own (metadata, lists): at LOCAL_ONE whatever the profile's level is, because a server
    /// refuses a read of its system tables at a level meant for writes. Never traced, and in full pages from the first one.
    /// </summary>
    public CassandraCommand OwnCommand(string cql) => new(this) { CommandText = cql, Consistency = CqlConsistency.LocalOne, Writes = false, FullPages = true };

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException("Cassandra has no transactions.");
    public override void Open() => throw new NotSupportedException("Open a Cassandra connection with OpenAsync.");
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException("Change the keyspace with ChangeDatabaseAsync.");
}

/// <summary>
/// A command's timeout: the time spent waiting for the server over all of its requests, never the time the reader's caller
/// takes between two pages. 0 seconds: no limit.
/// </summary>
internal sealed class CommandClock(int timeoutS)
{
    readonly Stopwatch _waited = new();
    CancellationTokenSource? _running;

    public int TimeoutS { get; } = timeoutS;
    /// <summary>What is left of the timeout; null without one.</summary>
    public TimeSpan? Left => TimeoutS > 0 ? TimeSpan.FromSeconds(TimeoutS) - _waited.Elapsed : null;
    /// <summary>The running request's time ran out (asked after the caller's own token).</summary>
    public bool Expired => _running is { IsCancellationRequested: true };

    /// <summary>The token of one request: the caller's, or the end of the time that is left. Null when only the caller's counts.</summary>
    public CancellationTokenSource? Start(CancellationToken ct)
    {
        _waited.Start();
        if (Left is not { } left) return null;
        _running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _running.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        return _running;
    }

    public void Stop()
    {
        _waited.Stop();
        _running = null;
    }
}
