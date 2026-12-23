using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Querithm.Tests.Fakes;

/// <summary>
/// Phase D5: a ClickHouse HTTP server just real enough for the provider's failure paths, on a loopback port of its own (no
/// Docker): it answers the open query, then whatever <see cref="Respond"/> scripts for each statement — rows in
/// RowBinaryWithNamesAndTypes, a connection dropped part-way through a row, a response that stops sending and never ends,
/// a KILL QUERY it never acknowledges. It records every statement it is sent, with its query id.
/// </summary>
public sealed class FakeClickHouseServer : IAsyncDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentBag<TcpClient> _clients = [];
    readonly Task _accept;

    /// <summary>What the server does with one statement; null for the default (the open query, SELECT 1, an empty answer).</summary>
    public Func<Request, Stream, CancellationToken, Task>? Respond { get; set; }

    public ConcurrentQueue<Request> Requests { get; } = new();

    /// <summary>The open query gets no answer at all (a server that accepts the connection and then hangs).</summary>
    public bool StallOpen { get; set; }

    /// <summary>The open query gets its headers and then nothing more.</summary>
    public bool StallOpenAfterHeaders { get; set; }

    /// <summary>Every request is refused as a failed sign-in (516), as after a password change: HTTP signs in on every request.</summary>
    public bool RejectSignIn { get; set; }

    /// <summary>The identity read (ClickHouseActivity.IdentityAsync) is answered with this server error code instead.</summary>
    public int? IdentityError { get; set; }

    /// <summary>The open's kill-grant probe is refused (lead review 2: a user who cannot kill), instead of answered.</summary>
    public bool RefuseKillProbe { get; set; }

    /// <summary>The identity read gets no answer (review round 3: its own time limit).</summary>
    public bool StallIdentity { get; set; }

    /// <summary>
    /// A server without this function (an older release): every statement that calls it, the identity read included, is
    /// answered with UNKNOWN_FUNCTION (46) as the server words it.
    /// </summary>
    public string? UnknownFunction { get; set; }

    /// <summary>
    /// The version the fake reports. Built-ins are cached per server version for the whole process, so it must never be a
    /// real fixture's: its unreadable system.functions would stand for that server's (CI, 2026-12-09).
    /// </summary>
    public const string Version = "26.8.58.3-fake";

    /// <summary>The version of the ClickHouse image compose.yml pins (clickhouse/clickhouse-server:&lt;version&gt;@sha256:…).</summary>
    public static string FixtureImageVersion()
    {
        const string image = "clickhouse/clickhouse-server:";
        var compose = File.ReadAllText(FixtureSecrets.FixtureFile("compose.yml"));
        var at = compose.IndexOf(image, StringComparison.Ordinal);
        if (at < 0) throw new InvalidOperationException("compose.yml has no ClickHouse image");
        var start = at + image.Length;
        var end = start;
        while (end < compose.Length && compose[end] is not ('@' or '\r' or '\n' or ' ')) end++;
        return compose[start..end];
    }

    public int Port =>((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Sockets the server holds open now (a stalled response keeps its socket until the client closes it).</summary>
    public int OpenSockets => _clients.Count(c => c.Connected);

    public sealed record Request(string Sql, string? QueryId, string? Database, IReadOnlyDictionary<string, string> Query);

    public FakeClickHouseServer()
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
            _clients.Add(client);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            while (!_stop.IsCancellationRequested)
            {
                var request = await ReadRequestAsync(stream, _stop.Token);
                if (request == null) return;
                Requests.Enqueue(request);
                if (RejectSignIn)
                {
                    await WriteErrorAsync(stream, 516, "AUTHENTICATION_FAILED", "u: Authentication failed: password is incorrect, or there is no user with such name", _stop.Token);
                    return;
                }
                if (request.Sql.StartsWith("SELECT version()", StringComparison.Ordinal) && StallOpen) await Task.Delay(Timeout.Infinite, _stop.Token);
                if (request.Sql.StartsWith("SELECT version()", StringComparison.Ordinal) && StallOpenAfterHeaders)
                {
                    await WriteHeadersAsync(stream, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                }
                // The open's kill-grant probe (ClickHouseProvider.ProbeKillAsync): answered here, so scripts see only their own kills.
                if (request.Sql.StartsWith("KILL QUERY", StringComparison.Ordinal) && request.QueryId?.StartsWith("querithm-probe-", StringComparison.Ordinal) == true)
                {
                    if (RefuseKillProbe) await WriteErrorAsync(stream, 497, "ACCESS_DENIED", "u: Not enough privileges. To execute this query, it's necessary to have the grant SELECT ON system.processes", _stop.Token);
                    else await WriteRowsAsync(stream, [("kill_status", "String")], [], keepAlive: true, ct: _stop.Token);
                    if (RefuseKillProbe) return;
                    continue;
                }
                if (request.Sql.StartsWith("SELECT version(), currentDatabase()", StringComparison.Ordinal))
                {
                    await WriteRowsAsync(stream, [("v", "String"), ("db", "String"), ("tz", "String"), ("ro", "Int64")],
                        [[Str(Version), Str(request.Database ?? "default"), Str("UTC"), I64(0)]], keepAlive: true);
                    continue;
                }
                if (UnknownFunction is { } missing && request.Sql.Contains(missing + "(", StringComparison.Ordinal))
                {
                    await WriteErrorAsync(stream, 46, "UNKNOWN_FUNCTION", $"Unknown function {missing}: While processing {missing}()", _stop.Token);
                    return;
                }
                // The activity provider's identity read on every physical open (ClickHouseActivity.IdentityAsync): the query id the
                // request ran under and the server clock.
                if (request.Sql.StartsWith("SELECT queryID(), toUnixTimestamp64Milli(now64(3))", StringComparison.Ordinal) && StallIdentity)
                {
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                    return;
                }
                if (request.Sql.StartsWith("SELECT queryID(), toUnixTimestamp64Milli(now64(3))", StringComparison.Ordinal) && IdentityError is { } refused)
                {
                    await WriteErrorAsync(stream, refused, "REFUSED", "the identity read is refused", _stop.Token);
                    return;
                }
                if (request.Sql.StartsWith("SELECT queryID(), toUnixTimestamp64Milli(now64(3))", StringComparison.Ordinal))
                {
                    await WriteRowsAsync(stream, [("q", "String"), ("t", "Int64")],
                        [[Str(request.QueryId ?? "00000000-0000-0000-0000-000000000000"), I64(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())]], keepAlive: true);
                    continue;
                }
                if (Respond != null)
                {
                    await Respond(request, stream, _stop.Token);
                    return; // a scripted answer ends its connection (Connection: close)
                }
                await WriteRowsAsync(stream, [("1", "UInt8")], [[[1]]], keepAlive: true);
            }
        }
        catch { /* the client went away */ }
        finally { client.Dispose(); }
    }

    static async Task<Request?> ReadRequestAsync(Stream s, CancellationToken ct)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(one, ct) == 0) return null;
            head.Add(one[0]);
            if (head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n' && head[^4] == '\r') break;
            if (head.Count > 1 << 20) return null;
        }
        var text = Encoding.ASCII.GetString(head.ToArray());
        var lines = text.Split("\r\n");
        var target = lines[0].Split(' ')[1];
        var length = 0;
        var chunked = false;
        string? encoding = null;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) length = int.Parse(value);
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && value.Contains("chunked", StringComparison.OrdinalIgnoreCase)) chunked = true;
            if (name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)) encoding = value.ToLowerInvariant();
        }
        var body = new MemoryStream();
        if (chunked)
        {
            while (true)
            {
                var size = Convert.ToInt32((await ReadLineAsync(s, ct)).Trim(), 16);
                if (size == 0) { await ReadLineAsync(s, ct); break; }
                var buf = new byte[size];
                await s.ReadExactlyAsync(buf, ct);
                body.Write(buf);
                await ReadLineAsync(s, ct);
            }
        }
        else if (length > 0)
        {
            var buf = new byte[length];
            await s.ReadExactlyAsync(buf, ct);
            body.Write(buf);
        }
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        var q = target.IndexOf('?');
        if (q >= 0)
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                query[Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq])] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            }
        // The driver compresses the statement it sends (Content-Encoding: gzip).
        var raw = body.ToArray();
        if (encoding == "gzip")
        {
            using var gz = new System.IO.Compression.GZipStream(new MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress);
            var plain = new MemoryStream();
            await gz.CopyToAsync(plain, ct);
            raw = plain.ToArray();
        }
        var sql = query.TryGetValue("query", out var inUrl) ? inUrl : Encoding.UTF8.GetString(raw);
        return new Request(sql, query.GetValueOrDefault("query_id"), query.GetValueOrDefault("database"), query);
    }

    static async Task<string> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one, ct) > 0)
        {
            if (one[0] == '\n') break;
            if (one[0] != '\r') sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    /// <summary>The status line and headers of a RowBinaryWithNamesAndTypes answer whose body runs until the connection closes.</summary>
    public static Task WriteHeadersAsync(Stream s, CancellationToken ct = default) =>
        s.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nX-ClickHouse-Format: RowBinaryWithNamesAndTypes\r\nX-ClickHouse-Timezone: UTC\r\nConnection: close\r\n\r\n"), ct).AsTask();

    /// <summary>The RowBinaryWithNamesAndTypes header: the column count, the names, the types.</summary>
    public static byte[] Header(params (string Name, string Type)[] columns)
    {
        var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write7BitEncodedInt(columns.Length);
        foreach (var c in columns) w.Write(c.Name);
        foreach (var c in columns) w.Write(c.Type);
        w.Flush();
        return ms.ToArray();
    }

    public static byte[] U64(ulong v) => BitConverter.GetBytes(v);
    public static byte[] I64(long v) => BitConverter.GetBytes(v);
    public static byte[] U16(ushort v) => BitConverter.GetBytes(v);
    public static byte[] U8(byte v) => [v];
    public static byte[] F64(double v) => BitConverter.GetBytes(v);
    public static byte[] U32(uint v) => BitConverter.GetBytes(v);

    /// <summary>A Nullable(T) cell: the null flag, then the value (none when null).</summary>
    public static byte[] Nullable(byte[]? value) => value == null ? [1] : [0, .. value];

    /// <summary>A server error as ClickHouse sends it over HTTP: a 500 (403 for access) with the code in a header and the message as the body.</summary>
    /// <param name="wrote">The rows the statement had written, as the server's summary header says it; null for none sent.</param>
    public static async Task WriteErrorAsync(Stream s, int code, string name, string message, CancellationToken ct = default, long? wrote = null)
    {
        var body = Encoding.UTF8.GetBytes($"Code: {code}. DB::Exception: {message}. ({name}) (version 26.8.58.3 (official build))\n");
        var status = code == 497 ? "403 Forbidden" : "500 Internal Server Error";
        var summary = wrote is { } rows ? $"X-ClickHouse-Summary: {{\"read_rows\":\"10\",\"written_rows\":\"{rows}\",\"written_bytes\":\"80\"}}\r\n" : "";
        var headers = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=UTF-8\r\nX-ClickHouse-Exception-Code: {code}\r\n{summary}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    public static byte[] Str(string v)
    {
        var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(v);
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>A whole answer: headers (keep-alive with a length, or close), the header row, every row.</summary>
    public static async Task WriteRowsAsync(Stream s, (string Name, string Type)[] columns, byte[][][] rows, bool keepAlive = false, CancellationToken ct = default)
    {
        var body = new MemoryStream();
        body.Write(Header(columns));
        foreach (var row in rows) foreach (var cell in row) body.Write(cell);
        var headers = keepAlive
            ? $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nX-ClickHouse-Timezone: UTC\r\nContent-Length: {body.Length}\r\n\r\n"
            : "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nX-ClickHouse-Timezone: UTC\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
        await s.WriteAsync(body.ToArray(), ct);
        await s.FlushAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        foreach (var c in _clients) c.Dispose();
        try { await _accept; } catch { /* stopped */ }
        _stop.Dispose();
    }
}
