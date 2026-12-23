using System.Diagnostics;
using System.Globalization;
using System.Text;
using Querithm.Providers.Cassandra;
using static Querithm.Tests.Fakes.FakeCassandraServer;

namespace Querithm.Tests;

/// <summary>
/// Phase D8 (plan §8, §17): broken bytes from a server and broken texts from a user, made from a fixed seed. Only the client's
/// own errors may come out, in bounded time and memory. The normal suite runs a fixed number of cases; a longer run
/// takes <c>QUERITHM_CASSANDRA_FUZZ=&lt;cases per kind&gt;</c> and, for other cases, <c>QUERITHM_CASSANDRA_FUZZ_SEED</c>.
/// </summary>
public sealed class CassandraFuzzTests
{
    static int Setting(string name, int normally) => int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : normally;
    static readonly int Cases = Setting("QUERITHM_CASSANDRA_FUZZ", 20_000), Seed = Setting("QUERITHM_CASSANDRA_FUZZ_SEED", 20261223);

    /// <summary>One case may not take longer or allocate more than this: a small input that costs much is a hole of its own.</summary>
    static readonly TimeSpan CaseTime = TestTime.Of(TimeSpan.FromSeconds(5));
    const long CaseBytes = 512L * 1024 * 1024;

    static void Run(int seed, Action<Random> one)
    {
        for (var i = 0; i < Cases; i++)
        {
            var random = new Random(unchecked(seed + i));
            var (watch, before) = (Stopwatch.StartNew(), GC.GetAllocatedBytesForCurrentThread());
            try { one(random); }
            catch (Exception ex) when (ex is CassandraProtocolException or CassandraValueException or CassandraServerException or EndOfStreamException) { }
            catch (Exception ex) { Assert.Fail($"seed {seed}, case {i}: {ex}"); }
            Assert.True(watch.Elapsed < CaseTime, $"seed {seed}, case {i} took {watch.Elapsed}");
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < CaseBytes, $"seed {seed}, case {i} allocated {GC.GetAllocatedBytesForCurrentThread() - before:N0} bytes");
        }
    }

    static readonly byte[][] Replies = [.. CassandraFrameTests.Data("golden-frames.json").EnumerateObject().SelectMany(v => v.Value.EnumerateArray())
        .Where(f => f.GetProperty("direction").GetString() == "response").Select(f => Convert.FromHexString(f.GetProperty("hex").GetString()!))];

    static readonly (byte[] Type, byte[] Cell)[] Values = [.. CassandraFrameTests.Data("type-sheet.json").GetProperty("rows").EnumerateArray()
        .SelectMany(r => r.GetProperty("servers").EnumerateObject()).Where(s => s.Value.GetProperty("rawHex").GetString() != null)
        .Select(s => (Convert.FromHexString(s.Value.GetProperty("wireTypeHex").GetString()!), Convert.FromHexString(s.Value.GetProperty("rawHex").GetString()!)))];

    static readonly byte[][] Interesting = [[0, 0, 0, 0], [0xff, 0xff, 0xff, 0xff], [0xff, 0xff, 0xff, 0xfe], [0x7f, 0xff, 0xff, 0xff], [0x80, 0, 0, 0], [0, 0, 0xff, 0xff], [0, 1, 0, 0], [0, 0x20], [0, 0x31], [0, 0x30], [0, 0x22], [0, 0], [0xff]];

    /// <summary>One to six edits: a byte changed, a number that hurts, a piece cut out, doubled or moved.</summary>
    static byte[] Mutated(Random r, byte[] bytes)
    {
        var b = new List<byte>(bytes);
        for (var n = r.Next(1, 7); n > 0; n--)
        {
            var at = r.Next(b.Count + 1);
            switch (r.Next(6))
            {
                case 0 when at < b.Count: b[at] = (byte)r.Next(256); break;
                case 1 when at < b.Count: b[at] ^= (byte)(1 << r.Next(8)); break;
                case 2: { var v = Interesting[r.Next(Interesting.Length)]; for (var i = 0; i < v.Length && at + i < b.Count; i++) b[at + i] = v[i]; break; }
                case 3: b.InsertRange(at, Interesting[r.Next(Interesting.Length)]); break;
                case 4: b.RemoveRange(at, Math.Min(r.Next(1, 9), b.Count - at)); break;
                case 5: { var piece = b.GetRange(at, Math.Min(r.Next(1, 40), b.Count - at)); b.InsertRange(r.Next(b.Count + 1), piece); break; }
            }
        }
        return [.. b];
    }

    static void ReadAll(byte[] frameBytes)
    {
        using var stream = new CassandraFrameTests.Pieces(frameBytes, 4_000);
        var task = CqlFrameIO.ReadAsync(stream, new byte[CqlFrameIO.HeaderBytes], default);
        var frame = task.GetAwaiter().GetResult(); // a memory stream: it never waits
        if (frame.Opcode != CqlOpcode.Result)
        {
            using (frame)
            {
                var r = new CqlReader(frame.Body);
                CqlPrefix.Read(ref r, frame.Flags);
                switch (frame.Opcode)
                {
                    case CqlOpcode.Error: CassandraErrors.Translate(CassandraServerException.Read(ref r)); break;
                    case CqlOpcode.Supported: r.StringMultimap(); break;
                    default: r.String(); break;
                }
            }
            return;
        }
        using var result = CqlResult.Read(frame);
        if (result.Kind != CqlResultKind.Rows) return;
        var cells = new CqlReader(result.Buffer.AsSpan(result.RowsAt, result.Bytes - result.RowsAt));
        for (var row = 0; row < result.RowCount; row++)
            foreach (var column in result.Columns)
                if (cells.Bytes(out var cell)) Look(column.Type, cell);
    }

    static void Look(CqlType type, ReadOnlySpan<byte> cell)
    {
        CassandraValues.Decode(type, cell);
        CassandraValues.Show(type, cell);
        CassandraValues.Literal(new StringBuilder(), type, cell, 0);
    }

    [Fact]
    public void Broken_replies_end_in_the_clients_own_errors() => Run(Seed, r =>
    {
        var bytes = Mutated(r, Replies[r.Next(Replies.Length)]);
        // Mostly with a header that fits, else hardly any case would get past it.
        if (bytes.Length >= 9 && r.Next(10) > 0) bytes = Peer.Frame((byte)(r.Next(20) == 0 ? r.Next(17) : bytes[4]), 1, bytes[9..], (byte)(r.Next(4) == 0 ? r.Next(16) & 0x0E : 0));
        ReadAll(bytes);
    });

    [Fact]
    public void Broken_values_end_in_the_clients_own_errors() => Run(Seed + 1_000_000_007, r =>
    {
        var (typeBytes, cell) = Values[r.Next(Values.Length)];
        // The value against its own type, another one's, or a broken one.
        var type = r.Next(3) switch { 0 => typeBytes, 1 => Values[r.Next(Values.Length)].Type, _ => Mutated(r, typeBytes) };
        var reader = new CqlReader(type);
        var nodes = 0;
        var parsed = CqlType.Read(ref reader, ref nodes);
        Look(parsed, r.Next(8) == 0 ? cell : Mutated(r, cell));
    });

    const string Pieces = "[]{}(),:'\"0x-+.eENaN null true blobAsInt(0x) 1y2mo3d 2026-12-23 24:59:60.1234567890 ::1 1.2.3.4 é\0\n 99999999999999999999";

    /// <summary>What a user may type for a marker: it becomes a value or the client's own error, and a value reads back as text that gives the same bytes.</summary>
    [Fact]
    public void Broken_texts_for_a_marker_are_refused_or_sent_as_they_read_back() => Run(Seed + 2_000_000_011, r =>
    {
        var (typeBytes, cell) = Values[r.Next(Values.Length)];
        var reader = new CqlReader(typeBytes);
        var nodes = 0;
        var type = CqlType.Read(ref reader, ref nodes);
        var text = new StringBuilder(r.Next(6) == 0 ? "" : CassandraValues.Show(type, cell));
        for (var n = r.Next(0, 5); n > 0; n--)
        {
            var at = r.Next(text.Length + 1);
            if (r.Next(3) == 0 && at < text.Length) text.Remove(at, Math.Min(r.Next(1, 6), text.Length - at));
            else { var from = r.Next(Pieces.Length); text.Insert(at, Pieces.AsSpan(from, Math.Min(r.Next(1, 12), Pieces.Length - from))); }
        }
        var bytes = CassandraValues.Encode(type, text.ToString(), ":p");
        var shown = CassandraValues.Show(type, bytes);
        var again = CassandraValues.Encode(type, shown, ":p");
        // An "empty" int and the like: a value of no bytes shows as no text, which is no int.
        if (!again.AsSpan().SequenceEqual(bytes)) throw new InvalidOperationException($"{type}: {Convert.ToHexString(bytes)} came back as {Convert.ToHexString(again)}");
    });

    /// <summary>Text for a value nobody measured: any bytes that decode have a literal, and the literal gives the same bytes unless they were not written as the server writes them.</summary>
    [Fact]
    public void Random_scalars_survive_the_way_through_their_text() => Run(Seed + 3, r =>
    {
        CqlKind[] kinds = [CqlKind.Bigint, CqlKind.Int, CqlKind.Smallint, CqlKind.Tinyint, CqlKind.Double, CqlKind.Float, CqlKind.Uuid, CqlKind.Timestamp, CqlKind.Date, CqlKind.Decimal, CqlKind.Inet, CqlKind.Blob];
        var type = CqlType.Of(kinds[r.Next(kinds.Length)]);
        var cell = new byte[type.Kind switch { CqlKind.Int or CqlKind.Float or CqlKind.Date => 4, CqlKind.Smallint => 2, CqlKind.Tinyint => 1, CqlKind.Uuid => 16, CqlKind.Inet => r.Next(2) == 0 ? 4 : 16, CqlKind.Decimal => 4 + r.Next(1, 12), CqlKind.Blob => r.Next(20), _ => 8 }];
        r.NextBytes(cell);
        if (type.Kind == CqlKind.Decimal)
        {
            // As Java writes it: no byte more than the sign needs.
            var unscaled = new System.Numerics.BigInteger(cell.AsSpan(4), isBigEndian: true).ToByteArray(isBigEndian: true);
            cell = [.. cell.AsSpan(0, 4), .. unscaled];
        }
        if (type.Kind == CqlKind.Float && float.IsNaN(System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(cell))) return;
        if (type.Kind == CqlKind.Double && double.IsNaN(System.Buffers.Binary.BinaryPrimitives.ReadDoubleBigEndian(cell))) return;
        var back = CassandraValues.Encode(type, CassandraValues.Show(type, cell), ":p");
        if (!back.AsSpan().SequenceEqual(cell)) throw new InvalidOperationException($"{type}: {Convert.ToHexString(cell)} came back as {Convert.ToHexString(back)}");
    });
}
