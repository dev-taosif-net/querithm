// Spike S0, docs/plans/redis.md. Throwaway: a RESP3 client just large enough to answer §10.
using System.Buffers.Text;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>One reply. Type is the wire's first byte; Items of a map are key, value, key, value.</summary>
sealed class Reply(char type)
{
    public char Type = type;
    public byte[]? Bytes;
    public long Integer;
    public List<Reply>? Items;
    public string Text => Bytes == null ? "" : Encoding.Latin1.GetString(Bytes);
    public bool IsError => Type is '-' or '!';
    public bool IsNull => Type == '_';
}

sealed class RespException(string message) : Exception(message);

sealed class RespReader(Stream stream)
{
    const int MaxLine = 64 * 1024, MaxDepth = 64;
    readonly byte[] _buf = new byte[64 * 1024];
    int _pos, _end;
    public long BytesRead { get; private set; }
    public int Pushes { get; private set; }
    public int Attributes { get; private set; }

    async ValueTask FillAsync(CancellationToken ct)
    {
        _pos = 0;
        _end = await stream.ReadAsync(_buf, ct).ConfigureAwait(false);
        if (_end == 0) throw new EndOfStreamException("the server closed the connection");
        BytesRead += _end;
    }

    async ValueTask<byte[]> LineAsync(CancellationToken ct)
    {
        MemoryStream? kept = null;
        while (true)
        {
            if (_pos == _end) await FillAsync(ct).ConfigureAwait(false);
            var i = Array.IndexOf(_buf, (byte)'\n', _pos, _end - _pos);
            if (i >= 0)
            {
                byte[] line;
                if (kept == null) line = _buf.AsSpan(_pos, i - _pos).ToArray();
                else { kept.Write(_buf, _pos, i - _pos); line = kept.ToArray(); }
                _pos = i + 1;
                if (line.Length == 0 || line[^1] != '\r') throw new RespException("line without CR");
                return line[..^1];
            }
            kept ??= new MemoryStream();
            kept.Write(_buf, _pos, _end - _pos);
            _pos = _end;
            if (kept.Length > MaxLine) throw new RespException("line too long");
        }
    }

    /// <summary>The bytes grow as they arrive: the length the server names sizes nothing.</summary>
    async ValueTask<byte[]> BulkAsync(long length, CancellationToken ct)
    {
        if (length is < 0 or > 512L * 1024 * 1024) throw new RespException($"bad length {length}");
        byte[] result;
        if (_end - _pos >= length + 2)
        {
            result = _buf.AsSpan(_pos, (int)length).ToArray();
            _pos += (int)length;
        }
        else
        {
            var ms = new MemoryStream();
            var left = length;
            while (left > 0)
            {
                if (_pos == _end) await FillAsync(ct).ConfigureAwait(false);
                var n = (int)Math.Min(left, _end - _pos);
                ms.Write(_buf, _pos, n);
                _pos += n;
                left -= n;
            }
            result = ms.ToArray();
        }
        for (var k = 0; k < 2; k++)
        {
            if (_pos == _end) await FillAsync(ct).ConfigureAwait(false);
            if (_buf[_pos++] != "\r\n"[k]) throw new RespException("bulk without CRLF");
        }
        return result;
    }

    static long Number(byte[] line)
    {
        if (!Utf8Parser.TryParse(line, out long n, out var used) || used != line.Length)
            throw new RespException($"not a number: {Encoding.Latin1.GetString(line)}");
        return n;
    }

    /// <summary>The first line of a reply. For an aggregate Count is its number of items (a map's keys and values), and the items follow.</summary>
    public async ValueTask<(Reply Reply, long Count)> HeadAsync(CancellationToken ct)
    {
        while (true)
        {
            if (_pos == _end) await FillAsync(ct).ConfigureAwait(false);
            var type = (char)_buf[_pos++];
            var line = await LineAsync(ct).ConfigureAwait(false);
            switch (type)
            {
                case '+': case '-': case ',': case '(':
                    return (new Reply(type) { Bytes = line }, -1);
                case ':':
                    return (new Reply(type) { Bytes = line, Integer = Number(line) }, -1);
                case '#':
                    if (line.Length != 1 || line[0] is not ((byte)'t' or (byte)'f')) throw new RespException("bad boolean");
                    return (new Reply(type) { Integer = line[0] == 't' ? 1 : 0 }, -1);
                case '_':
                    return (new Reply('_'), -1);
                case '$': case '!': case '=':
                {
                    var n = Number(line);
                    if (n == -1) return (new Reply('_'), -1);
                    return (new Reply(type) { Bytes = await BulkAsync(n, ct).ConfigureAwait(false) }, -1);
                }
                case '*': case '~': case '%':
                {
                    var n = Number(line);
                    if (n == -1) return (new Reply('_'), -1);
                    if (n < 0) throw new RespException("bad count");
                    return (new Reply(type) { Items = [] }, type == '%' ? n * 2 : n);
                }
                case '>': // a push nobody asked for: read and dropped
                {
                    Pushes++;
                    for (var i = Number(line); i > 0; i--) await ReadAsync(ct, 1).ConfigureAwait(false);
                    continue;
                }
                case '|': // attributes stand before the reply they belong to
                {
                    Attributes++;
                    for (var i = Number(line) * 2; i > 0; i--) await ReadAsync(ct, 1).ConfigureAwait(false);
                    continue;
                }
                default:
                    throw new RespException($"unknown reply type 0x{(int)type:x2}");
            }
        }
    }

    public async ValueTask<Reply> ReadAsync(CancellationToken ct, int depth = 0)
    {
        if (depth > MaxDepth) throw new RespException("nested too deep");
        var (reply, count) = await HeadAsync(ct).ConfigureAwait(false);
        for (long i = 0; i < count; i++) reply.Items!.Add(await ReadAsync(ct, depth + 1).ConfigureAwait(false));
        return reply;
    }
}

sealed record Server(string Name, string Container, int Port, bool Tls, string? User, string? Password, string Work)
{
    public string Ro { get; init; } = "";

    public static Server[] All(string work)
    {
        var env = File.ReadAllLines(Path.Combine(work, "env.txt")).Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        return
        [
            new("redis 8.12.2", "qrm-s0-redis8", 16379, true, "admin", env["ADMIN"], work) { Ro = env["RO"] },
            new("redis 6.2.24", "qrm-s0-redis62", 16380, false, null, env["ADMIN"], work) { Ro = env["RO"] },
            new("valkey 9.2.2", "qrm-s0-valkey", 16381, false, null, null, work) { Ro = env["RO"] },
        ];
    }

    public Server AsReader() => this with { User = "ro", Password = Ro };
}

sealed class Conn : IDisposable
{
    readonly TcpClient _tcp = new() { NoDelay = true };
    Stream _stream = Stream.Null;
    public RespReader In = null!;
    public Reply Hello = null!;

    public static async Task<Conn> OpenAsync(Server s, int db = 0, CancellationToken ct = default, bool hello = true)
    {
        var c = new Conn();
        try
        {
            await c._tcp.ConnectAsync("127.0.0.1", s.Port, ct).ConfigureAwait(false);
            c._stream = c._tcp.GetStream();
            if (s.Tls)
            {
                var ssl = new SslStream(c._stream);
                await ssl.AuthenticateAsClientAsync(TlsOptions(Path.Combine(s.Work, "ca.crt"), "localhost"), ct).ConfigureAwait(false);
                c._stream = ssl;
            }
            c.In = new RespReader(c._stream);
            if (hello)
            {
                // Sign-in, client name and database in one write.
                string[] h = s.Password == null ? ["HELLO", "3", "SETNAME", "querithm"]
                    : ["HELLO", "3", "AUTH", s.User ?? "default", s.Password, "SETNAME", "querithm"];
                await c.SendAsync([h, ["SELECT", db.ToString()]], ct).ConfigureAwait(false);
                c.Hello = await c.In.ReadAsync(ct).ConfigureAwait(false);
                var select = await c.In.ReadAsync(ct).ConfigureAwait(false);
                if (c.Hello.IsError) throw new RespException(c.Hello.Text);
                if (select.IsError && s.User != "ro") throw new RespException(select.Text);
            }
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    /// <summary>The checks of Verify full: chain to the given CA, and the name.</summary>
    public static SslClientAuthenticationOptions TlsOptions(string? ca, string host)
    {
        var policy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck, DisableCertificateDownloads = true };
        if (ca != null)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificateFromFile(ca));
        }
        return new() { TargetHost = host, CertificateChainPolicy = policy };
    }

    public static byte[] Encode(IEnumerable<byte[][]> commands)
    {
        var ms = new MemoryStream();
        foreach (var args in commands)
        {
            ms.Write(Encoding.ASCII.GetBytes($"*{args.Length}\r\n"));
            foreach (var a in args)
            {
                ms.Write(Encoding.ASCII.GetBytes($"${a.Length}\r\n"));
                ms.Write(a);
                ms.Write("\r\n"u8);
            }
        }
        return ms.ToArray();
    }

    public static byte[][] Bytes(params string[] args) => [.. args.Select(Encoding.UTF8.GetBytes)];
    public Task SendRawAsync(byte[] data, CancellationToken ct = default) => _stream.WriteAsync(data, ct).AsTask();
    public Task SendAsync(IEnumerable<string[]> commands, CancellationToken ct = default) => SendRawAsync(Encode(commands.Select(c => Bytes(c))), ct);

    public async Task<Reply> CallAsync(params string[] args)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await SendAsync([args], limit.Token).ConfigureAwait(false);
        return await In.ReadAsync(limit.Token).ConfigureAwait(false);
    }

    /// <summary>Closes without a goodbye, as Cancel does.</summary>
    public void Abort() => _tcp.Close();
    public void Dispose() => _tcp.Dispose();
}

static class Out
{
    /// <summary>The text redis-cli prints on a terminal (cliFormatReplyTTY), written anew from what it prints: the oracle of question 1.</summary>
    public static string Tty(Reply r, string prefix = "")
    {
        switch (r.Type)
        {
            case '-': case '!': return $"(error) {r.Text}\n";
            case '+': return r.Text + "\n";
            case ':': return $"(integer) {r.Integer}\n";
            case ',': return $"(double) {r.Text}\n";
            case '$': return Quoted(r.Bytes!) + "\n";
            case '=': return r.Text[4..] + "\n"; // without the "txt:" in front
            case '_': return "(nil)\n";
            case '#': return r.Integer == 1 ? "(true)\n" : "(false)\n";
            case '(': return $"(big number) {r.Text}\n";
        }
        var items = r.Items!;
        if (items.Count == 0) return r.Type switch { '%' => "(empty hash)\n", '~' => "(empty set)\n", _ => "(empty array)\n" };
        var map = r.Type == '%';
        var width = (map ? items.Count / 2 : items.Count).ToString().Length;
        var inner = prefix + new string(' ', width + 2);
        var sep = r.Type switch { '~' => '~', '%' => '#', _ => ')' };
        var sb = new StringBuilder();
        for (var i = 0; i < items.Count; i++)
        {
            var human = (map ? i / 2 : i) + 1;
            sb.Append(i == 0 ? "" : prefix).Append(human.ToString().PadLeft(width)).Append(sep).Append(' ').Append(Tty(items[i], inner));
            if (!map) continue;
            i++;
            sb.Length--;
            sb.Append(" => ");
            if (Multiline(items[i])) sb.Append('\n').Append(inner);
            sb.Append(Tty(items[i], inner));
        }
        return sb.ToString();
    }

    static bool Multiline(Reply r) => r.Items is { Count: > 0 } items && (r.Type == '%' ? items.Count > 2 || Multiline(items[1]) : items.Count > 1 || Multiline(items[0]));

    public static string Quoted(byte[] bytes)
    {
        var sb = new StringBuilder("\"");
        foreach (var b in bytes)
            sb.Append(b switch
            {
                (byte)'\\' => "\\\\", (byte)'"' => "\\\"", (byte)'\n' => "\\n", (byte)'\r' => "\\r", (byte)'\t' => "\\t", 7 => "\\a", 8 => "\\b",
                >= 32 and < 127 => ((char)b).ToString(), _ => $"\\x{b:x2}",
            });
        return sb.Append('"').ToString();
    }

    public static string Ms(this Stopwatch w) => $"{w.Elapsed.TotalMilliseconds:0.0} ms";
    public static double At(this List<double> sorted, double q) => sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)(q * sorted.Count))];
}

static class Line
{
    /// <summary>
    /// One line to arguments (plan D4): blanks separate, "…" knows \n \r \t \b \a \xHH and takes any other escaped character as itself,
    /// '…' knows only \', a closing quote ends the argument. Null: unbalanced, nothing may be sent.
    /// </summary>
    public static byte[][]? Split(byte[] s)
    {
        var args = new List<byte[]>();
        int p = 0;
        byte At(int i) => i < s.Length ? s[i] : (byte)0;
        static bool Blank(byte b) => b is 32 or (>= 9 and <= 13);
        static int Hex(byte b) => b switch { >= (byte)'0' and <= (byte)'9' => b - '0', >= (byte)'a' and <= (byte)'f' => b - 'a' + 10, >= (byte)'A' and <= (byte)'F' => b - 'A' + 10, _ => -1 };
        while (true)
        {
            while (p < s.Length && Blank(s[p])) p++;
            if (p >= s.Length) return [.. args];
            var cur = new MemoryStream();
            byte quote = 0;
            for (; ; p++)
            {
                if (p >= s.Length)
                {
                    if (quote != 0) return null;
                    break;
                }
                var c = s[p];
                if (quote == '"')
                {
                    if (c == '\\' && At(p + 1) == 'x' && Hex(At(p + 2)) >= 0 && Hex(At(p + 3)) >= 0) { cur.WriteByte((byte)(Hex(s[p + 2]) * 16 + Hex(s[p + 3]))); p += 3; }
                    else if (c == '\\' && p + 1 < s.Length) cur.WriteByte(s[++p] switch { (byte)'n' => 10, (byte)'r' => 13, (byte)'t' => 9, (byte)'b' => 8, (byte)'a' => 7, var o => o });
                    else if (c == '"') { p++; if (p < s.Length && !Blank(s[p])) return null; break; }
                    else cur.WriteByte(c);
                }
                else if (quote == '\'')
                {
                    if (c == '\\' && At(p + 1) == '\'') { cur.WriteByte((byte)'\''); p++; }
                    else if (c == '\'') { p++; if (p < s.Length && !Blank(s[p])) return null; break; }
                    else cur.WriteByte(c);
                }
                else if (c is 32 or 9 or 10 or 13) break; // not \v and \f: the server's own rule, although it skips those between arguments
                else if (c is (byte)'"' or (byte)'\'') quote = c;
                else cur.WriteByte(c);
            }
            args.Add(cur.ToArray());
        }
    }
}
