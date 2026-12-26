using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Querithm.Providers.Cassandra;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>Phase D8: the frames of protocol v4 — whole ones recorded from 4.1.12 and 5.0.9, split ones, and wrong ones.</summary>
public sealed class CassandraFrameTests
{
    /// <summary>The files beside this source (docs/plans/cassandra.md §10: recorded by spike S0).</summary>
    internal static JsonElement Data(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(Here())!, "Cassandra", file))).RootElement;

    static string Here([CallerFilePath] string path = "") => path;

    /// <summary>Gives its bytes in pieces of a chosen size, and then an end.</summary>
    internal sealed class Pieces(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, size)], cancellationToken);
    }

    static ValueTask<CqlFrame> Read(byte[] bytes, int size = int.MaxValue) => CqlFrameIO.ReadAsync(new Pieces(bytes, size), new byte[CqlFrameIO.HeaderBytes], TestContextToken);
    static CancellationToken TestContextToken => new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30))).Token;

    static byte[] Frame(byte opcode, byte[] body, byte flags = 0, byte version = 0x84, int? length = null) => FakeCassandraServer.Peer.Frame(opcode, 1, body, flags, version, length);

    public static TheoryData<string> Versions => ["5.0.9", "4.1.12"];

    [Theory, MemberData(nameof(Versions))]
    public async Task Every_recorded_reply_is_read_to_its_last_byte(string version)
    {
        var seen = new List<string>();
        foreach (var f in Data("golden-frames.json").GetProperty(version).EnumerateArray())
        {
            if (f.GetProperty("direction").GetString() != "response") continue;
            var what = f.GetProperty("what").GetString()!;
            var bytes = Convert.FromHexString(f.GetProperty("hex").GetString()!);
            foreach (var size in new[] { 1, 7, int.MaxValue })
            {
                var frame = await Read(bytes, size);
                Assert.Equal(f.GetProperty("opcode").GetString(), frame.Opcode.ToString());
                Assert.True(frame.Body.SequenceEqual(bytes.AsSpan(9)), what);
                if (frame.Opcode != CqlOpcode.Result) { ReadOther(frame); continue; }
                if (what.Contains("skip metadata")) { Assert.Throws<CassandraProtocolException>(() => CqlResult.Read(frame)); continue; }
                using var result = CqlResult.Read(frame);
                if (size == 1) seen.Add($"{what}: {Describe(result)}");
            }
        }
        Assert.Equal(
        [
            "schema change, keyspace: SchemaChange", "schema change with a warning: SchemaChange warned", "USE: SetKeyspace s0g", "schema change, table: SchemaChange",
            "schema change, function: SchemaChange", "void: Void", "void: Void", "void: Void", "rows, all in one page: Rows 3 of 3", "rows, first page of 2 with a paging state: Rows 2 of 3 more",
            "no rows: Rows 0 of 3", "rows with a warning: Rows 1 of 1 warned", "rows with a trace id: Rows 3 of 3 traced", "[applied] true: Rows 1 of 1", "[applied] false: Rows 1 of 4",
            "DESCRIBE TABLE: Rows 1 of 4", "DESCRIBE KEYSPACES: Rows", "prepare: Prepared", "execute with a null value: Void", "prepare a SELECT: Prepared",
        ], seen.Select(s => s.StartsWith("DESCRIBE KEYSPACES", StringComparison.Ordinal) ? "DESCRIBE KEYSPACES: Rows" : s.StartsWith("prepare", StringComparison.Ordinal) ? s[..(s.IndexOf("Prepared", StringComparison.Ordinal) + 8)] : s));
    }

    static string Describe(CqlResult r)
    {
        var text = r.Kind.ToString();
        if (r.Kind == CqlResultKind.Rows)
        {
            text += $" {r.RowCount} of {r.Columns.Length}";
            var cells = new CqlReader(r.Buffer.AsSpan(r.RowsAt, r.Bytes - r.RowsAt));
            for (var i = 0; i < r.RowCount * r.Columns.Length; i++) if (cells.Bytes(out var v)) CassandraValues.Decode(r.Columns[i % r.Columns.Length].Type, v);
            Assert.Equal(0, cells.Left);
        }
        if (r.PagingState != null) text += " more";
        if (r.Keyspace != null) text += " " + r.Keyspace;
        if (r.Prefix.Warnings.Length > 0) text += " warned";
        if (r.Prefix.TraceId != null) text += " traced";
        if (r.Kind == CqlResultKind.Prepared) Assert.NotEmpty(r.PreparedId);
        return text;
    }

    static void ReadOther(CqlFrame frame)
    {
        var r = new CqlReader(frame.Body);
        var prefix = CqlPrefix.Read(ref r, frame.Flags);
        Assert.Empty(prefix.Warnings);
        switch (frame.Opcode)
        {
            case CqlOpcode.Supported: Assert.Contains("CQL_VERSION", r.StringMultimap().Keys); Assert.Equal(0, r.Left); break;
            case CqlOpcode.Authenticate: Assert.Equal(FakeCassandraServer.PasswordAuthenticator, r.String()); break;
            case CqlOpcode.Error:
                var error = CassandraServerException.Read(ref r);
                Assert.NotEmpty(error.Message);
                if (error.Code == CqlError.Unavailable) Assert.Equal((CqlConsistency.Two, 2, 1), (error.Consistency, error.Required, error.Answered));
                if (error.Code == CqlError.FunctionFailure) Assert.Contains("(int", error.Function);
                break;
        }
        frame.Dispose();
    }

    /// <summary>The server accepted these requests, so what this client writes for the same ones must be the same bytes.</summary>
    [Theory, MemberData(nameof(Versions))]
    public void Every_recorded_request_is_written_the_same(string version)
    {
        var compared = 0;
        foreach (var f in Data("golden-frames.json").GetProperty(version).EnumerateArray())
        {
            if (f.GetProperty("direction").GetString() != "request") continue;
            var bytes = Convert.FromHexString(f.GetProperty("hex").GetString()!);
            var (opcode, flags, stream) = ((CqlOpcode)bytes[4], (CqlFrameFlags)bytes[1], BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(2)));
            if (opcode is not (CqlOpcode.Options or CqlOpcode.Query or CqlOpcode.Prepare or CqlOpcode.Execute)) continue;
            var q = new FakeCassandraServer.Request(bytes[4], bytes[1], stream, bytes[9..]);
            if ((bytes.Length > 9 && opcode is CqlOpcode.Execute && f.GetProperty("what").GetString()!.Contains("skip metadata")) || q.HasTimestamp) continue;
            var w = new CqlWriter(opcode, stream, flags);
            if (opcode is CqlOpcode.Query or CqlOpcode.Prepare) w.LongString(q.Text);
            if (opcode == CqlOpcode.Execute) w.ShortBytes(q.PreparedId);
            if (opcode is CqlOpcode.Query or CqlOpcode.Execute)
                CassandraConnection.WriteParameters(w, (CqlConsistency)q.Consistency, (CqlConsistency?)q.SerialConsistency, q.Values, q.PageSize, q.PagingState);
            Assert.Equal(Convert.ToHexString(bytes), Convert.ToHexString(w.Frame().Span));
            compared++;
        }
        Assert.True(compared >= 25, $"{compared} requests compared");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData(CassandraLimits.MaxFrameBytes + 1)]
    [InlineData(int.MaxValue)]
    public async Task A_frame_length_out_of_range_is_refused(int length)
    {
        var ex = await Assert.ThrowsAsync<CassandraProtocolException>(async () => await Read(Frame(FakeCassandraServer.Result, [], length: length)));
        Assert.StartsWith("The server sent a reply Querithm cannot read (", ex.Message);
    }

    [Fact]
    public async Task Another_protocol_and_a_compressed_frame_are_refused_and_a_cut_frame_is_an_end()
    {
        Assert.Equal((byte)0x15, (await Assert.ThrowsAsync<CassandraProtocolException>(async () => await Read(Frame(0, [], version: 0x15)))).FirstByte);
        Assert.Equal((byte)0x83, (await Assert.ThrowsAsync<CassandraProtocolException>(async () => await Read(Frame(0, [], version: 0x83)))).FirstByte);
        await Assert.ThrowsAsync<CassandraProtocolException>(async () => await Read(Frame(8, [], flags: 0x01)));
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await Read([0x84, 0, 0]));
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await Read(Frame(8, new byte[100], length: 101)));
    }

    /// <summary>A body longer than the first buffer, in odd pieces: it grows and keeps every byte in its place.</summary>
    [Fact]
    public async Task A_large_frame_grows_its_buffer_with_the_bytes_that_arrive()
    {
        var body = new byte[3 * CassandraLimits.FirstBuffer + 17];
        new Random(7).NextBytes(body);
        using var frame = await Read(Frame(8, body), 10_007);
        Assert.True(frame.Body.SequenceEqual(body));
    }

    /// <summary>S10 stress: a page of 100 MB left 430 MB in the array pool, where the idle clean-up does not reach it.</summary>
    [Fact]
    public async Task A_buffer_far_larger_than_a_page_goes_with_its_frame()
    {
        static async Task<List<WeakReference>> Used()
        {
            var body = new byte[20 * 1024 * 1024];
            using var frame = await Read(Frame(8, body), 1024 * 1024);
            Assert.Equal(body.Length, frame.Length);
            return [new(frame.Buffer)];
        }
        var buffer = Assert.Single(await Task.Run(Used));
        for (var i = 0; i < 50 && buffer.IsAlive; i++) { GC.Collect(); await Task.Delay(10); }
        Assert.False(buffer.IsAlive);
    }

    /// <summary>S10 stress: two idle connections held their last pages, 100 MB each. A socket keeps the memory of its last read.</summary>
    [Fact]
    public async Task An_idle_socket_does_not_hold_the_buffer_of_its_last_frame()
    {
        var ct = TestContextToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        async Task<WeakReference> Used()
        {
            var sent = server.GetStream().WriteAsync(Frame(8, new byte[20 * 1024 * 1024]), ct).AsTask();
            using var frame = await CqlFrameIO.ReadAsync(client.GetStream(), new byte[CqlFrameIO.HeaderBytes], ct);
            await sent;
            return new(frame.Buffer);
        }
        var buffer = await Task.Run(Used, ct);
        for (var i = 0; i < 50 && buffer.IsAlive; i++) { GC.Collect(); await Task.Delay(10, ct); }
        Assert.False(buffer.IsAlive);
        Assert.True(client.Connected);
    }

    /// <summary>The same for a request: a tab that ran one statement of 16 MB held it until its next one.</summary>
    [Fact]
    public async Task An_idle_socket_does_not_hold_its_last_large_request()
    {
        var ct = TestContextToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
        using var server = await listener.AcceptTcpClientAsync(ct);
        var got = new byte[20 * 1024 * 1024];
        async Task<WeakReference> Sent()
        {
            var request = new byte[got.Length];
            new Random(5).NextBytes(request);
            var read = server.GetStream().ReadExactlyAsync(got, ct).AsTask();
            await CqlFrameIO.WriteAsync(client.GetStream(), request, ct);
            await read;
            Assert.True(got.AsSpan().SequenceEqual(request));
            return new(request);
        }
        var buffer = await Task.Run(Sent, ct);
        for (var i = 0; i < 50 && buffer.IsAlive; i++) { GC.Collect(); await Task.Delay(10, ct); }
        Assert.False(buffer.IsAlive);
        Assert.True(client.Connected);
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(5), InlineData(9), InlineData(10), InlineData(8 * 1024 * 1024 + 5), InlineData(24 * 1024 * 1024 + 8)]
    public async Task A_large_frame_is_read_to_its_last_byte_wherever_its_buffer_ends(int more)
    {
        var body = new byte[CassandraLimits.MaxKeptBuffer + more];
        new Random(more).NextBytes(body);
        foreach (var size in new[] { int.MaxValue, 1_000_003, 1024 * 1024 })
        {
            using var frame = await Read(Frame(8, body), size);
            Assert.Equal((CqlOpcode)8, frame.Opcode);
            Assert.Equal(1, frame.StreamId);
            Assert.True(frame.Body.SequenceEqual(body), $"in pieces of {size}");
        }
        foreach (var size in new[] { 1, 2, 4, 8 })
        {
            using var frame = await CqlFrameIO.ReadAsync(new SlowEnd(Frame(8, body), size), new byte[CqlFrameIO.HeaderBytes], TestContextToken);
            Assert.True(frame.Body.SequenceEqual(body), $"the end in pieces of {size}");
        }
        // The server is gone in the middle of the last bytes.
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await CqlFrameIO.ReadAsync(
            new SlowEnd(Frame(8, body[..^3], length: body.Length), 4), new byte[CqlFrameIO.HeaderBytes], TestContextToken));
    }

    /// <summary>Gives its last 30 bytes in pieces of a chosen size.</summary>
    sealed class SlowEnd(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var far = (int)(Length - Position) - 30;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, far > 0 ? far : size)], cancellationToken);
        }
    }

    static CassandraProtocolException Refused(FakeCassandraServer.Body body, byte opcode = FakeCassandraServer.Result, byte flags = 0) =>
        Assert.Throws<CassandraProtocolException>(() => CqlResult.Read(Read(Frame(opcode, body.ToArray(), flags)).AsTask().GetAwaiter().GetResult()));

    [Fact]
    public void Wrong_lengths_counts_and_kinds_inside_a_result_are_refused()
    {
        FakeCassandraServer.Body New() => new();
        Refused(New(), opcode: 0x42);                                                 // no such reply
        Refused(New(), opcode: FakeCassandraServer.Ready);                            // a reply, but not to a statement
        Refused(New());                                                               // no kind
        Refused(New().Int(6));                                                        // no such kind
        Refused(New().Int(3).Short(10).Raw(1));                                       // a string longer than the body
        Refused(New().Int(2).Int(1).Int(-1));                                         // columns
        Refused(New().Int(2).Int(1).Int(CassandraLimits.MaxColumns + 1));
        Refused(New().Int(2).Int(4).Int(1).Int(0));                                   // rows without metadata
        Refused(New().Int(2).Int(3).Int(0).Int(-1));                                  // more pages without a state
        Refused(New().Int(2).Int(1).Int(1).String("k").String("t").String("c").Short(0x99)); // no such type
        Refused(New().Int(2).Int(1).Int(1).String("k").String("t").String("c").Short(9).Int(-1)); // rows
        Refused(New().Int(2).Int(1).Int(1).String("k").String("t").String("c").Short(9).Int(int.MaxValue).Int(-1)); // more rows than bytes
        Refused(New().Int(2).Int(0).Int(0).Int(1));                                   // rows of nothing
        Refused(New().Int(4).Short(1).Raw(1).Int(0).Int(1).Int(2));                   // more key markers than markers
        Refused(New().Short(5).String("a"), flags: 0x08);                             // warnings cut short
    }

    [Fact]
    public void Vints_keep_every_value_and_strings_have_their_limit()
    {
        foreach (var v in new[] { 0, 1, -1, 63, 64, -64, -65, 127, 128, 8191, 8192, int.MaxValue, int.MinValue, 1L << 55, 1L << 56, -(1L << 56), long.MaxValue, long.MinValue })
        {
            var w = new CqlWriter();
            w.VInt(v);
            w.UnsignedVInt((ulong)v);
            var r = new CqlReader(w.Written);
            Assert.Equal(v, r.VInt());
            Assert.Equal((ulong)v, r.UnsignedVInt());
            Assert.Equal(0, r.Left);
        }
        new CqlWriter().String(new string('x', 65_535));
        Assert.Throws<CassandraValueException>(() => new CqlWriter().String(new string('x', 65_536)));
    }

    /// <summary>What an ERROR carries after its message is optional: a product that leaves it out still gets its message shown.</summary>
    [Fact]
    public void An_error_without_its_details_still_says_what_the_server_said()
    {
        var body = new FakeCassandraServer.Body().Int(CqlError.WriteTimeout).String("Operation timed out").Short(1).ToArray();
        var r = new CqlReader(body);
        var error = CassandraServerException.Read(ref r);
        Assert.Equal((CqlError.WriteTimeout, "Operation timed out", (int?)null), (error.Code, error.Message, error.Required));
        Assert.Equal("The write timed out on the server (Operation timed out).", CassandraErrors.Translate(error)[0].Message);
    }
}
