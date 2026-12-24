using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Querithm.Tests.Fakes;

/// <summary>
/// Phase D8: a Cassandra node just real enough for the client's failure paths, on a loopback port of its own (no Docker). It
/// speaks protocol v4 with bytes built here, never with the client's own writer, so both cannot share a mistake. It signs in,
/// answers <c>system.local</c>, <c>system.peers</c> and <c>USE</c>, and hands every other request to <see cref="Respond"/>,
/// which may answer, lie, stall or hang up. It records every request, so a test can say how often a write arrived.
/// </summary>
public sealed class FakeCassandraServer : IAsyncDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentBag<TcpClient> _clients = [];
    readonly Task _accept;
    int _connections;

    public const byte Error = 0x00, Startup = 0x01, Ready = 0x02, Authenticate = 0x03, Options = 0x05, Supported = 0x06, Query = 0x07, Result = 0x08,
        Prepare = 0x09, Execute = 0x0A, AuthChallenge = 0x0E, AuthResponse = 0x0F, AuthSuccess = 0x10;

    public const string PasswordAuthenticator = "org.apache.cassandra.auth.PasswordAuthenticator";

    /// <summary>Asked first for every request; true when it dealt with it.</summary>
    public Func<Request, Peer, Task<bool>>? Respond { get; set; }

    /// <summary>Set to make the server speak TLS with this certificate.</summary>
    public X509Certificate2? Certificate { get; init; }
    public bool AsksForClientCertificate { get; init; }

    /// <summary>The sign-in the server asks for; null lets everyone in.</summary>
    public string? Authenticator { get; set; }
    /// <summary>What the tests sign in with. No plain word: Querithm registers it as a secret, and the log scrubber of the whole test process then masks it everywhere.</summary>
    public const string Password = "Fake-cas-9141";
    public (string User, string Password) Account { get; set; } = ("tester", Password);

    public Dictionary<string, string[]> Supports { get; } = new() { ["CQL_VERSION"] = ["3.4.7"], ["COMPRESSION"] = ["snappy", "lz4"], ["PROTOCOL_VERSIONS"] = ["3/v3", "4/v4", "5/v5"] };
    public Dictionary<string, string?> Local { get; } = new() { ["key"] = "local", ["cluster_name"] = "Fake", ["data_center"] = "dc1", ["release_version"] = "5.0.9" };
    public Guid SchemaVersion { get; set; } = Guid.NewGuid();
    /// <summary>What <c>system.peers</c> says: the other nodes' addresses and schema versions.</summary>
    public List<(IPAddress Address, Guid? Schema)> Peers { get; } = [];
    /// <summary>Every reply leaves one byte at a time.</summary>
    public bool ByteByByte { get; set; }

    public ConcurrentQueue<Request> Requests { get; } = new();
    public int Connections => Volatile.Read(ref _connections);
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The user's statements that arrived, Querithm's own reads left out.</summary>
    public string[] Statements => [.. Requests.Where(r => r.Opcode == Query && !r.Text.Contains("system.", StringComparison.Ordinal) && !IsTraceRead(r)).Select(r => r.Text.TrimEnd('\n'))];

    // ---- tracing: a request with the flag is answered with an id, and system_traces holds what is set here ----
    /// <summary>The ids handed out, with the request each belongs to.</summary>
    public ConcurrentQueue<(Guid Id, Request Of)> Traces { get; } = new();
    /// <summary>False: the server ignores the flag, as a product without tracing does.</summary>
    public bool SendsTraceIds { get; set; } = true;
    /// <summary>How many reads of a session find it without its duration: the server writes it late. A large number: never.</summary>
    public int TraceReadsBeforeDone { get; set; }
    public string TraceCoordinator { get; set; } = "10.0.0.1";
    public int TraceMicros { get; set; } = 1_234;
    public (int Micros, string Source, string Activity)[] TraceEvents { get; set; } = [(12, "10.0.0.1", "Parsing SELECT 'secret'"), (1_100, "10.0.0.2", "Read 1 live rows")];
    public static bool IsTraceRead(Request r) => r.Text.Contains("system_traces.", StringComparison.Ordinal);
    int _traceReads;

    public FakeCassandraServer()
    {
        _listener.Start();
        _accept = Task.Run(AcceptAsync);
    }

    async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            Interlocked.Increment(ref _connections);
            _clients.Add(client);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            Stream stream = client.GetStream();
            if (Certificate != null)
            {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = Certificate, ClientCertificateRequired = AsksForClientCertificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => !AsksForClientCertificate || certificate != null,
                }, _stop.Token);
                stream = tls;
            }
            var peer = new Peer(this, client, stream);
            while (!_stop.IsCancellationRequested)
            {
                var request = await ReadAsync(stream, _stop.Token);
                if (request == null) { client.Dispose(); return; }
                Requests.Enqueue(request);
                peer.Current = request;
                if (Respond != null && await Respond(request, peer)) continue;
                await DefaultAsync(request, peer);
            }
        }
        catch { client.Dispose(); }
    }

    async Task DefaultAsync(Request q, Peer peer)
    {
        switch (q.Opcode)
        {
            case Options:
                await peer.SendAsync(Supported, new Body().Multimap(Supports));
                return;
            case Startup:
                if (Authenticator == null) await peer.SendAsync(Ready, new Body());
                else await peer.SendAsync(Authenticate, new Body().String(Authenticator));
                return;
            case AuthResponse:
                if (Encoding.UTF8.GetString(q.Body.AsSpan(4)) == $"\0{Account.User}\0{Account.Password}") await peer.SendAsync(AuthSuccess, new Body().Int(-1));
                else await peer.ErrorAsync(0x0100, $"Provided username {Account.User} and/or password are incorrect");
                return;
            case Query when q.Text.StartsWith("SELECT * FROM system.local", StringComparison.Ordinal):
                await peer.RowsAsync([.. Local.Keys.Select(k => (k, "000d")), ("schema_version", "000c")],
                    [[.. Local.Values.Select(v => v == null ? null : Encoding.UTF8.GetBytes(v)), SchemaVersion.ToByteArray(bigEndian: true)]]);
                return;
            case Query when q.Text.StartsWith("SELECT release_version FROM system.local", StringComparison.Ordinal):
                await peer.RowsAsync([("release_version", "000d")], [[Encoding.UTF8.GetBytes(Local["release_version"] ?? "")]]);
                return;
            case Query when q.Text.StartsWith("SELECT schema_version FROM system.local", StringComparison.Ordinal):
                await peer.RowsAsync([("schema_version", "000c")], [[SchemaVersion.ToByteArray(bigEndian: true)]]);
                return;
            case Query when q.Text.StartsWith("SELECT schema_version FROM system.peers", StringComparison.Ordinal):
                await peer.RowsAsync([("schema_version", "000c")], [.. Peers.Select(p => new[] { p.Schema?.ToByteArray(bigEndian: true) })]);
                return;
            case Query when q.Text.StartsWith("SELECT coordinator, duration FROM system_traces.sessions WHERE session_id = ?", StringComparison.Ordinal):
                await peer.RowsAsync([("coordinator", "0010"), ("duration", "0009")], !Known(q) ? []
                    : [[IPAddress.Parse(TraceCoordinator).GetAddressBytes(), Interlocked.Increment(ref _traceReads) > TraceReadsBeforeDone ? I32(TraceMicros) : null]]);
                return;
            case Query when q.Text.StartsWith("SELECT source_elapsed, source, activity FROM system_traces.events WHERE session_id = ?", StringComparison.Ordinal):
                await peer.RowsAsync([("source_elapsed", "0009"), ("source", "0010"), ("activity", "000d")], !Known(q) ? []
                    : [.. TraceEvents.Take(q.PageSize).Select(e => new byte[]?[] { I32(e.Micros), IPAddress.Parse(e.Source).GetAddressBytes(), Encoding.UTF8.GetBytes(e.Activity) })]);
                return;
            case Query when q.Text.StartsWith("USE \"", StringComparison.Ordinal):
                await peer.SendAsync(Result, new Body().Int(3).String(q.Text.Trim()[5..^1].Replace("\"\"", "\"")));
                return;
            default:
                await peer.SendAsync(Result, new Body().Int(1));
                return;
        }
    }

    bool Known(Request q) => q.Values is [{ Length: 16 } id] && Traces.Any(t => t.Id == new Guid(id, bigEndian: true));

    static async Task<Request?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[9];
        try { await stream.ReadExactlyAsync(header, ct); }
        catch (EndOfStreamException) { return null; }
        // As the server does with bytes that are no request of the protocol: it hangs up.
        if (header[0] != 0x04) return null;
        var body = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5))];
        await stream.ReadExactlyAsync(body, ct);
        return new Request(header[4], header[1], BinaryPrimitives.ReadInt16BigEndian(header.AsSpan(2)), body);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        foreach (var c in _clients) c.Dispose();
        try { await _accept; } catch { /* stopped */ }
        _stop.Dispose();
    }

    /// <summary>One request as it arrived, with the parts of QUERY, PREPARE and EXECUTE read out.</summary>
    public sealed class Request
    {
        public Request(byte opcode, byte flags, short stream, byte[] body)
        {
            (Opcode, Flags, Stream, Body) = (opcode, flags, stream, body);
            var at = 0;
            int Int() { at += 4; return BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(at - 4)); }
            int Short() { at += 2; return BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(at - 2)); }
            byte[]? Bytes() { var n = Int(); if (n < 0) return null; at += n; return body[(at - n)..at]; }
            if (opcode is Query or Prepare) Text = Encoding.UTF8.GetString(Bytes()!);
            if (opcode == Execute) { var n = Short(); PreparedId = body[at..(at + n)]; at += n; }
            if (opcode is not (Query or Execute)) return;
            Consistency = Short();
            var has = body[at++];
            if ((has & 0x01) != 0) { Values = new byte[Short()][]; for (var i = 0; i < Values.Length; i++) Values[i] = Bytes(); }
            if ((has & 0x04) != 0) PageSize = Int();
            if ((has & 0x08) != 0) PagingState = Bytes();
            if ((has & 0x10) != 0) SerialConsistency = Short();
            HasTimestamp = (has & 0x20) != 0;
            WholeBodyRead = at + (HasTimestamp ? 8 : 0) == body.Length;
        }

        public byte Opcode { get; }
        public byte Flags { get; }
        public short Stream { get; }
        public byte[] Body { get; }
        public string Text { get; } = "";
        public byte[] PreparedId { get; } = [];
        public int Consistency { get; }
        public byte[]?[]? Values { get; }
        public int PageSize { get; }
        public byte[]? PagingState { get; }
        public int? SerialConsistency { get; }
        public bool HasTimestamp { get; }
        public bool WholeBodyRead { get; }
    }

    /// <summary>One client, with ways to answer it.</summary>
    public sealed class Peer(FakeCassandraServer server, TcpClient client, Stream stream)
    {
        public Request Current { get; set; } = null!;
        public CancellationToken Stopping => server._stop.Token;

        public static byte[] Frame(byte opcode, short stream, byte[] body, byte flags = 0, byte version = 0x84, int? length = null)
        {
            var frame = new byte[9 + body.Length];
            frame[0] = version;
            frame[1] = flags;
            BinaryPrimitives.WriteInt16BigEndian(frame.AsSpan(2), stream);
            frame[4] = opcode;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), length ?? body.Length);
            body.CopyTo(frame, 9);
            return frame;
        }

        public async Task RawAsync(params byte[] bytes)
        {
            if (server.ByteByByte)
                foreach (var b in bytes) { await stream.WriteAsync(new[] { b }, Stopping); await stream.FlushAsync(Stopping); }
            else { await stream.WriteAsync(bytes, Stopping); await stream.FlushAsync(Stopping); }
        }

        /// <summary>A traced request's answer starts with the trace's id, also when it is an error.</summary>
        public Task SendAsync(byte opcode, Body body, byte flags = 0)
        {
            var bytes = body.ToArray();
            if ((Current.Flags & 0x02) != 0 && server.SendsTraceIds)
            {
                var id = Guid.NewGuid();
                server.Traces.Enqueue((id, Current));
                (bytes, flags) = ([.. id.ToByteArray(bigEndian: true), .. bytes], (byte)(flags | 0x02));
            }
            return RawAsync(Frame(opcode, Current.Stream, bytes, flags));
        }

        public Task ErrorAsync(int code, string message, Action<Body>? more = null)
        {
            var body = new Body().Int(code).String(message);
            more?.Invoke(body);
            return SendAsync(Error, body);
        }

        public Task VoidAsync() => SendAsync(Result, new Body().Int(1));
        public Task SchemaChangeAsync() => SendAsync(Result, new Body().Int(5).String("CREATED").String("TABLE").String("ks").String("t"));

        public Task PreparedAsync(byte[] id, params (string Name, string TypeHex)[] markers)
        {
            var body = new Body().Int(4).ShortBytes(id).Int(markers.Length > 0 ? 1 : 0).Int(markers.Length).Int(0);
            if (markers.Length > 0) body.String("ks").String("t");
            foreach (var (name, type) in markers) body.String(name).Hex(type);
            return SendAsync(Result, body.Int(4).Int(0)); // the result's columns: none told
        }

        public Task RowsAsync((string Name, string TypeHex)[] columns, byte[]?[][] rows, byte[]? next = null, params string[] warnings) =>
            SendAsync(Result, RowsBody(columns, rows, next, warnings), warnings.Length > 0 ? (byte)0x08 : (byte)0);

        /// <summary>Hangs up without a goodbye, as a killed process or a cut network does.</summary>
        public void Drop() => client.Client.Close(0);

        /// <summary>Never answers. Ends when the client hangs up, so a test can see that it did.</summary>
        public async Task StallAsync()
        {
            var one = new byte[1];
            while (await stream.ReadAsync(one, Stopping) > 0) { }
        }
    }

    public static Body RowsBody((string Name, string TypeHex)[] columns, byte[]?[][] rows, byte[]? next = null, params string[] warnings)
    {
        var body = new Body();
        if (warnings.Length > 0) body.Strings(warnings);
        body.Int(2).Int(1 | (next != null ? 2 : 0)).Int(columns.Length);
        if (next != null) body.Bytes(next);
        body.String("ks").String("t");
        foreach (var (name, type) in columns) body.String(name).Hex(type);
        body.Int(rows.Length);
        foreach (var row in rows) foreach (var cell in row) body.Bytes(cell);
        return body;
    }

    /// <summary>The protocol's notations, written plainly.</summary>
    public sealed class Body
    {
        readonly MemoryStream _b = new();
        public byte[] ToArray() => _b.ToArray();
        public Body Raw(params byte[] v) { _b.Write(v); return this; }
        public Body Hex(string v) => Raw(Convert.FromHexString(v));
        public Body Short(int v) => Raw((byte)(v >> 8), (byte)v);
        public Body Int(int v) => Raw((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        public Body ShortBytes(byte[] v) => Short(v.Length).Raw(v);
        public Body String(string v) => ShortBytes(Encoding.UTF8.GetBytes(v));
        public Body Bytes(byte[]? v) => v == null ? Int(-1) : Int(v.Length).Raw(v);
        public Body Strings(string[] v) { Short(v.Length); foreach (var s in v) String(s); return this; }
        public Body Multimap(Dictionary<string, string[]> v) { Short(v.Count); foreach (var (k, l) in v) String(k).Strings(l); return this; }
    }

    public static byte[] I32(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); return b; }

    /// <summary>A certificate authority and a server certificate from it, for a TLS fake; the certificate can name an address to fetch its issuer from. OpenSSL looks for an issuer only by name: a stranger needs a <paramref name="caName"/> of its own.</summary>
    public static (X509Certificate2 Ca, X509Certificate2 Server) Certificates(string dns = "localhost", IPAddress? ip = null, DateTimeOffset? until = null, string? issuerUrl = null, string caName = "Querithm Fake CA")
    {
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest($"CN={caName}", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var now = DateTimeOffset.UtcNow;
        var ca = caRequest.CreateSelfSigned(now.AddDays(-30), now.AddDays(30));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={dns}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(dns);
        if (ip != null) names.AddIpAddress(ip);
        request.CertificateExtensions.Add(names.Build());
        if (issuerUrl != null) request.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [issuerUrl]));
        using var signed = request.Create(ca, now.AddDays(-20), until ?? now.AddDays(20), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        // SChannel needs a key it can reach: round-trip through PKCS#12.
        return (ca, X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null));
    }
}
