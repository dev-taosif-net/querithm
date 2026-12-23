using System.Buffers.Binary;
using System.Text;
using Querithm.Contract;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Phase D8 release gate: the Host's <c>--self-test</c> proves that the trimmed build opens a Cassandra connection and reads
/// its values, without a server or a socket: the client talks to a transport in memory that answers with canned frames.
/// </summary>
public static class CassandraSelfTest
{
    /// <summary>A column's name, its type as the protocol sends it (hex), its value (hex, null for none) and the text it must read as.</summary>
    static readonly (string Name, string Type, string? Value, string? Expected)[] Columns =
    [
        ("l", "00200009", "00000002" + "0000000400000001" + "0000000400000003", "[1, 3]"),
        ("m", "0021000d0031" + "00020009000d", "00000001" + "000000016b" + "0000000f" + "0000000400000007" + "00000003612762", "{'k': (7, 'a''b')}"),
        ("u", "003000016b000175000200016100090003422062000d", "0000000400000001" + "ffffffff", "{a: 1, \"B b\": null}"),
        ("v", "0000" + ClassName("org.apache.cassandra.db.marshal.VectorType(org.apache.cassandra.db.marshal.FloatType , 2)"), "3f8000003f000000", "[1, 0.5]"),
        ("dec", "0006", "00000014" + "018ee90ff6c373e0ee4e3f0ad2", "1234567890.12345678901234567890"),
        ("vi", "000e", "00ffffffffffffffffffffffffffffffff", "340282366920938463463374607431768211455"),
        ("ts", "000b", "000001a2a2661a34", "2026-12-23 10:15:30.100+0000"),
        ("id", "000c", "00112233445566778899aabbccddeeff", "00112233-4455-6677-8899-aabbccddeeff"),
        ("ip", "0010", "20010db8000000000000000000000001", "2001:db8::1"),
        ("none", "000d", null, null),
    ];

    /// <summary>Null when the connection opens and every value reads as expected, else what differed.</summary>
    public static async Task<string?> RunAsync(CancellationToken ct)
    {
        var profile = new Profile { Id = "self-test", Name = "self-test", Engine = Engine.Cassandra, Host = "self-test.invalid", TlsMode = TlsMode.Disable, Auth = AuthKind.Password, Username = "u" };
        await using var c = CassandraConnections.Create(profile, "p", "Ks");
        c.Transport = new CannedNode();
        await c.OpenAsync(ct).ConfigureAwait(false);
        if (c.Database != "Ks" || c.ServerVersion != "5.0.9" || c.Product.Name != CassandraProduct.Cassandra) return $"opened as {c.Product.Name} {c.ServerVersion} in {c.Database}";
        await using var command = new CassandraCommand(c) { CommandText = "SELECT * FROM t", Writes = false };
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await r.ReadAsync(ct).ConfigureAwait(false)) return "no row";
        var problems = new List<string>();
        for (var i = 0; i < Columns.Length; i++)
        {
            var got = r.IsDBNull(i) ? null : r.GetString(i);
            if (got != Columns[i].Expected) problems.Add($"{Columns[i].Name}: {got ?? "null"}");
        }
        if (await r.ReadAsync(ct).ConfigureAwait(false)) problems.Add("a second row");
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    static string ClassName(string name) => name.Length.ToString("x4", System.Globalization.CultureInfo.InvariantCulture) + Convert.ToHexString(Encoding.ASCII.GetBytes(name));

    /// <summary>A node in memory: each request that is written makes the answer that the next reads return.</summary>
    sealed class CannedNode : Stream
    {
        byte[] _answer = [];
        int _at;

        void Take(ReadOnlySpan<byte> request)
        {
            // The client writes a whole frame at once.
            var opcode = (CqlOpcode)request[4];
            var body = new CqlWriter();
            var text = opcode == CqlOpcode.Query ? Encoding.UTF8.GetString(request[(CqlFrameIO.HeaderBytes + 4)..][..BinaryPrimitives.ReadInt32BigEndian(request[CqlFrameIO.HeaderBytes..])]) : "";
            var answer = opcode switch { CqlOpcode.Options => CqlOpcode.Supported, CqlOpcode.Startup => CqlOpcode.Ready, _ => CqlOpcode.Result };
            if (opcode == CqlOpcode.Options) body.Short(0);
            else if (text.StartsWith("USE ", StringComparison.Ordinal)) { body.Int(3); body.String("Ks"); }
            else if (text.Contains("system.local", StringComparison.Ordinal)) Rows(body, [("release_version", "000d", Convert.ToHexString("5.0.9"u8), null)]);
            else if (opcode == CqlOpcode.Query) Rows(body, Columns);
            var frame = new byte[CqlFrameIO.HeaderBytes + body.Length];
            frame[0] = CqlFrameIO.ResponseV4;
            request.Slice(2, 2).CopyTo(frame.AsSpan(2)); // the request's stream id
            frame[4] = (byte)answer;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), body.Length);
            body.Written.CopyTo(frame.AsSpan(CqlFrameIO.HeaderBytes));
            (_answer, _at) = (frame, 0);
        }

        /// <summary>One row.</summary>
        static void Rows(CqlWriter body, (string Name, string Type, string? Value, string? Expected)[] columns)
        {
            body.Int(2);
            body.Int(1); // one keyspace and table for all columns
            body.Int(columns.Length);
            body.String("Ks");
            body.String("t");
            foreach (var c in columns) { body.String(c.Name); body.Raw(Convert.FromHexString(c.Type)); }
            body.Int(1);
            foreach (var c in columns) body.Bytes(c.Value == null ? null : Convert.FromHexString(c.Value));
        }

        public override int Read(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, _answer.Length - _at);
            _answer.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(Read(buffer.Span));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => Take(buffer);
        public override void Write(byte[] buffer, int offset, int count) => Take(buffer.AsSpan(offset, count));
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) { Take(buffer.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) { Take(buffer.AsSpan(offset, count)); return Task.CompletedTask; }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
