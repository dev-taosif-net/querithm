using System.Numerics;
using System.Text;
using ClickHouse.Driver.ADO;
using Querithm.Contract;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// Phase D5 release gate: the Host's <c>--self-test</c> proves the trimmed build reads ClickHouse values — the driver builds
/// its readers for nested types by reflection (Tuple through Type.GetType, Map through MakeGenericType, compiled
/// expressions) — without a server or a socket: a canned RowBinaryWithNamesAndTypes answer comes through an in-memory
/// transport and every value is read as Querithm reads it.
/// </summary>
public static class ClickHouseSelfTest
{
    /// <summary>The columns and the text each value must read as.</summary>
    static readonly (string Name, string Type, string Expected)[] Columns =
    [
        ("arr", "Array(Nullable(Int32))", "[1, NULL, 3]"),
        ("tup", "Tuple(Int32, String)", "(7, 'a\\'b')"),
        ("mp", "Map(String, UInt64)", "{'k': 18446744073709551615}"),
        ("u128", "UInt128", "340282366920938463463374607431768211455"),
        ("d256", "Decimal(76, 20)", "1234567890123456789012345678901234567890.12345678901234567890"),
        ("dt9", "DateTime64(9, 'UTC')", "2026-12-08 01:02:03.1234567 +00:00"),
        ("s", "Nullable(String)", ""),
    ];

    /// <summary>Null when every value reads as expected, else what differed.</summary>
    public static async Task<string?> RunAsync(CancellationToken ct)
    {
        var response = Response();
        var profile = new Profile { Id = "self-test", Name = "self-test", Engine = Engine.ClickHouse, Host = "self-test.invalid", Port = 8123, TlsMode = TlsMode.Disable, Auth = AuthKind.Password, Username = "u" };
        var endpoint = ClickHouseConnections.EndpointOf(profile);
        await using var c = ClickHouseHttpConnection.Create(ClickHouseConnections.Settings(profile, endpoint, "p", "db"), endpoint, 5,
            () => new CannedStream(response));
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var shapes = ClickHouseValues.Describe(r);
        if (!r.Read()) return "no row";
        var problems = new List<string>();
        for (var i = 0; i < Columns.Length; i++)
        {
            var got = i == Columns.Length - 1 ? (r.IsDBNull(i) ? "" : "not null") : ClickHouseValues.Text(r, i) ?? "";
            if (got != Columns[i].Expected) problems.Add($"{Columns[i].Name}: {got}");
        }
        if (shapes[4]?.Hint != Querithm.Contract.Providers.ColumnHint.ProviderString) problems.Add("d256 not exact text");
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    static byte[] Response()
    {
        var body = new MemoryStream();
        using (var w = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
        {
            w.Write7BitEncodedInt(Columns.Length);
            foreach (var c in Columns) w.Write(c.Name);
            foreach (var c in Columns) w.Write(c.Type);
            // Array(Nullable(Int32)): count, then a null flag before each value.
            w.Write7BitEncodedInt(3);
            w.Write((byte)0); w.Write(1);
            w.Write((byte)1);
            w.Write((byte)0); w.Write(3);
            // Tuple(Int32, String)
            w.Write(7); w.Write("a'b");
            // Map(String, UInt64)
            w.Write7BitEncodedInt(1); w.Write("k"); w.Write(ulong.MaxValue);
            // UInt128 and Decimal256: little-endian two's complement.
            w.Write(Fixed(BigInteger.Parse("340282366920938463463374607431768211455"), 16));
            w.Write(Fixed(BigInteger.Parse("123456789012345678901234567890123456789012345678901234567890"), 32));
            // DateTime64(9): nanoseconds since 1970.
            w.Write((long)((new DateTime(2026, 12, 8, 1, 2, 3, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks * 100 + 123456789));
            // Nullable(String): NULL.
            w.Write((byte)1);
        }
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nX-ClickHouse-Timezone: UTC\r\nContent-Length: {body.Length}\r\n\r\n");
        return [.. head, .. body.ToArray()];
    }

    static byte[] Fixed(BigInteger v, int size)
    {
        var bytes = v.ToByteArray(); // little-endian two's complement
        var result = new byte[size];
        Array.Copy(bytes, result, Math.Min(bytes.Length, size));
        if (v.Sign < 0) for (var i = bytes.Length; i < size; i++) result[i] = 0xFF;
        return result;
    }

    /// <summary>One HTTP exchange in memory: what the client writes is dropped, reads return the canned answer.</summary>
    internal sealed class CannedStream(byte[] answer) : Stream
    {
        int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, answer.Length - _at);
            answer.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(Read(buffer.Span));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));
        public override void Write(byte[] buffer, int offset, int count) { }
        public override void Write(ReadOnlySpan<byte> buffer) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => ValueTask.CompletedTask;
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
