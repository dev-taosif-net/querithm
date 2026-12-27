using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Querithm.Tests.Fakes;

/// <summary>
/// A server that speaks just enough of PostgreSQL's protocol for the COPY loader's failure paths, on a loopback port of its own
/// (no Docker): it lets everyone in, answers every statement with an empty result, takes COPY … FROM STDIN and ends it as
/// <see cref="EndCopy"/> says. It records what arrived, so a test can say how often a COPY was sent and when the connection went.
/// Connect with <see cref="ConnectionString"/> (no pool, no TLS, no type loading).
/// </summary>
public sealed class FakePgServer : IAsyncDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentBag<Task> _sessions = [];
    readonly Task _accept;

    /// <summary>What a session does with the message that ends a COPY: 'c' (CopyDone) or 'f' (CopyFail).</summary>
    public delegate Task CopyEnd(char how, Session session, CancellationToken ct);
    public CopyEnd EndCopy { get; set; } = (how, s, _) => how == 'c' ? s.CompleteAsync("COPY 1") : s.ErrorAsync("57014", "COPY from stdin failed");

    /// <summary>After this many bytes of COPY data the server reads no more (a statement that waits for a lock).</summary>
    public long StopReadingAfter { get; set; } = long.MaxValue;

    /// <summary>Keeps the COPY data that arrives in <see cref="Data"/>.</summary>
    public bool KeepsData { get; init; }
    public MemoryStream Data { get; } = new();

    /// <summary>Every statement and COPY end that arrived: the SQL text, "CopyDone", "CopyFail".</summary>
    public ConcurrentQueue<string> Received { get; } = new();
    /// <summary>Set when the client's first connection ended, from its side.</summary>
    public TaskCompletionSource Gone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string ConnectionString =>
        $"Host=127.0.0.1;Port={((IPEndPoint)_listener.LocalEndpoint).Port};Username=u;Database=d;SSL Mode=Disable;Pooling=false;Server Compatibility Mode=NoTypeLoading;GSS Encryption Mode=Disable";

    public FakePgServer()
    {
        _listener.Start();
        _accept = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _sessions.Add(Task.Run(() => ServeAsync(client)));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await Task.WhenAll([_accept, .. _sessions]).WaitAsync(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }

    public sealed class Session(NetworkStream stream)
    {
        readonly SemaphoreSlim _write = new(1, 1);
        /// <summary>'I' idle, 'T' in a transaction, 'E' in a failed one.</summary>
        public char State { get; set; } = 'I';

        public async Task SendAsync(params (char Type, byte[] Body)[] messages)
        {
            using var all = new MemoryStream();
            var length = new byte[4];
            foreach (var (type, body) in messages)
            {
                all.WriteByte((byte)type);
                BinaryPrimitives.WriteInt32BigEndian(length, body.Length + 4);
                all.Write(length);
                all.Write(body);
            }
            await _write.WaitAsync();
            try { await stream.WriteAsync(all.ToArray()); }
            finally { _write.Release(); }
        }

        public (char, byte[]) Ready => ('Z', [(byte)State]);
        static (char, byte[]) Fields(char type, params (char Field, string Value)[] fields) =>
            (type, [.. fields.SelectMany(f => (byte[])[(byte)f.Field, .. Encoding.UTF8.GetBytes(f.Value), 0]), 0]);

        public Task CompleteAsync(string tag) => SendAsync(('C', [.. Encoding.ASCII.GetBytes(tag), 0]), Ready);
        public Task ErrorAsync(string sqlState, string message)
        {
            if (State == 'T') State = 'E';
            return SendAsync(Fields('E', ('S', "ERROR"), ('V', "ERROR"), ('C', sqlState), ('M', message)), Ready);
        }
        public Task NoticeAsync(string message) => SendAsync(Fields('N', ('S', "NOTICE"), ('V', "NOTICE"), ('C', "00000"), ('M', message)));
    }

    static byte[] Text(params string[] values) => [.. values.SelectMany(v => (byte[])[.. Encoding.UTF8.GetBytes(v), 0])];

    async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var ct = _stop.Token;
        var stream = client.GetStream();
        var s = new Session(stream);
        try
        {
            var head = new byte[8];
            while (true) // the startup message; SSL and GSS requests are answered with "no"
            {
                await stream.ReadExactlyAsync(head, ct);
                await stream.ReadExactlyAsync(new byte[BinaryPrimitives.ReadInt32BigEndian(head) - 8], ct);
                if (BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(4)) is not (80877103 or 80877104)) break;
                await stream.WriteAsync("N"u8.ToArray(), ct);
            }
            await s.SendAsync(('R', [0, 0, 0, 0]), ('S', Text("server_version", "13.0.0")), ('S', Text("client_encoding", "UTF8")), ('S', Text("standard_conforming_strings", "on")),
                ('S', Text("integer_datetimes", "on")), ('S', Text("TimeZone", "UTC")), ('K', [0, 0, 0, 1, 0, 0, 0, 2]), s.Ready);
            long copied = 0;
            while (true)
            {
                await stream.ReadExactlyAsync(head.AsMemory(0, 5), ct);
                var body = new byte[BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1)) - 4];
                await stream.ReadExactlyAsync(body, ct);
                switch ((char)head[0])
                {
                    case 'Q' or 'P':
                        // Parse: the statement's name, then its text.
                        var from = head[0] == 'P' ? Array.IndexOf(body, (byte)0) + 1 : 0;
                        var sql = Encoding.UTF8.GetString(body, from, Array.IndexOf(body, (byte)0, from) - from);
                        Received.Enqueue(sql);
                        if (sql.StartsWith("BEGIN", StringComparison.Ordinal)) s.State = 'T';
                        else if (sql is "COMMIT" or "ROLLBACK") s.State = 'I';
                        if (head[0] == 'P') await s.SendAsync(('1', []));
                        else if (sql.StartsWith("COPY ", StringComparison.Ordinal)) await s.SendAsync(('G', [0, 0, 1, 0, 0]));
                        else await s.CompleteAsync("OK");
                        break;
                    case 'B': await s.SendAsync(('2', [])); break;
                    case 'D': await s.SendAsync(('n', [])); break;
                    case 'E': await s.SendAsync(('C', Text("OK"))); break;
                    case 'S': await s.SendAsync(s.Ready); break;
                    case 'd':
                        if (KeepsData) Data.Write(body);
                        if ((copied += body.Length) >= StopReadingAfter) await Task.Delay(Timeout.Infinite, ct);
                        break;
                    case 'c' or 'f':
                        Received.Enqueue(head[0] == 'c' ? "CopyDone" : "CopyFail");
                        // On a task of its own: a connection the client closes meanwhile must be seen.
                        _sessions.Add(EndAsync((char)head[0]));
                        break;
                    case 'X': return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { if (!ct.IsCancellationRequested) Gone.TrySetResult(); }

        async Task EndAsync(char how)
        {
            try { await EndCopy(how, s, ct); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}
