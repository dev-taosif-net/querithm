using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Querithm.Providers.Cassandra;

internal enum CqlOpcode : byte
{
    Error = 0x00, Startup = 0x01, Ready = 0x02, Authenticate = 0x03, Options = 0x05, Supported = 0x06, Query = 0x07, Result = 0x08,
    Prepare = 0x09, Execute = 0x0A, Register = 0x0B, Event = 0x0C, Batch = 0x0D, AuthChallenge = 0x0E, AuthResponse = 0x0F, AuthSuccess = 0x10,
}

[Flags]
internal enum CqlFrameFlags : byte { None = 0, Compressed = 0x01, Tracing = 0x02, CustomPayload = 0x04, Warning = 0x08, Beta = 0x10 }

/// <summary>
/// What this client accepts from a server (§13 rule 8: every reply is untrusted). Each limit has a test in
/// <c>CassandraSecurityTests</c>. A length from the server never sizes a buffer: buffers grow with the bytes that arrive.
/// </summary>
internal static class CassandraLimits
{
    /// <summary>The protocol's own limit. A page of 10 rows can rightly reach 160 MB (10 cells of 16 MB, the largest write).</summary>
    public const int MaxFrameBytes = 256 * 1024 * 1024;
    /// <summary>A frame that comes before the connection is open: nobody knows yet who answers, and what is asked for has a few kilobytes.</summary>
    public const int MaxSignInFrameBytes = 1024 * 1024;
    /// <summary>What a page gives to ask for the next one. A real one holds a key: 64 KB for the partition's, and as much for each clustering column.</summary>
    public const int MaxPagingStateBytes = 1024 * 1024;
    /// <summary>An answer to a question of Querithm's own on an open connection: <c>USE</c>, the versions of the schema, one row of <c>system.local</c>.</summary>
    public const int MaxOwnFrameBytes = 1024 * 1024;
    /// <summary>
    /// One read of the catalog, whose rows are all kept: the cells' bytes or the text they became, whichever is more (an empty value of a
    /// type stands for the names of all its fields), with <see cref="CellCost"/> for each cell and <see cref="RowCost"/> for each row.
    /// </summary>
    public const long MaxCatalogBytes = 256 * 1024 * 1024;
    /// <summary>About what an empty cell costs this process, and a row beside its cells; one kept by column name costs more (704 bytes measured, with one cell).</summary>
    public const int CellCost = 64, RowCost = 128, NamedRowCost = 640;
    /// <summary>The name of a keyspace, a table, a view, a type, an index, a function or a trigger (the server's own limit is 222), and a column's.</summary>
    public const int MaxNameChars = 1_000, MaxColumnNameChars = 65_535;
    /// <summary>The first read buffer; it doubles while bytes keep arriving.</summary>
    public const int FirstBuffer = 64 * 1024;
    /// <summary>
    /// The largest buffer kept for the next reply; a page aims at 4 MB. What the array pool holds is out of reach of the idle
    /// clean-up: one page of 100 MB left 430 MB there.
    /// </summary>
    public const int MaxKeptBuffer = 8 * 1024 * 1024;
    /// <summary>A request over this is not left with the idle socket that sent it: 64 tabs would hold 4 MB of the others.</summary>
    public const int LargeRequest = 64 * 1024;
    public const int MaxColumns = 32_768;
    public const int MaxTypeDepth = 32;
    /// <summary>All types of one result, nested ones included: a type costs the server two bytes and this process a hundred.</summary>
    public const int MaxTypeNodes = 200_000;
    public const int MaxMetadataBytes = 16 * 1024 * 1024;
    /// <summary>One cell. A server takes writes up to 16 MB; a collection written in parts can be larger.</summary>
    public const int MaxCellBytes = 64 * 1024 * 1024;
    /// <summary>
    /// The text of one nested value: a few bytes of an empty tuple can stand for thousands of "null" and field names. So a short value
    /// may have <see cref="FreeLiteralChars"/>, and one of more bytes 32 for each: null in a list of numbers takes 6 characters of 4 bytes.
    /// </summary>
    public const int MaxLiteralChars = 64 * 1024 * 1024, FreeLiteralChars = 4 * 1024 * 1024;
    public static int LiteralChars(int bytes) => (int)Math.Min(MaxLiteralChars, FreeLiteralChars + 32L * bytes);
    /// <summary>A varint's or decimal's digits as bytes (about 24,000 digits): turning them into text costs more than linear time.</summary>
    public const int MaxNumberBytes = 10_000;
    /// <summary>Entries of the SUPPORTED reply, keys and values together.</summary>
    public const int MaxSupportedEntries = 10_000;
    /// <summary>Warnings of one reply that are shown, and the characters of one message the server sends.</summary>
    public const int MaxWarnings = 50;
    public const int MaxMessageChars = 4_000;
}

/// <summary>One reply frame. <see cref="Body"/> is valid until <see cref="Dispose"/>, which gives the buffer back.</summary>
internal sealed class CqlFrame(CqlOpcode opcode, CqlFrameFlags flags, short stream, byte[] buffer, int length) : IDisposable
{
    byte[]? _buffer = buffer;
    public CqlOpcode Opcode { get; } = opcode;
    public CqlFrameFlags Flags { get; } = flags;
    public short StreamId { get; } = stream;
    public int Length { get; } = length;
    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(CqlFrame));
    public ReadOnlySpan<byte> Body => Buffer.AsSpan(0, Length);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _buffer, null) is { } b) CqlFrameIO.GiveBack(b);
    }
}

internal static class CqlFrameIO
{
    public const int HeaderBytes = 9;
    public const byte RequestV4 = 0x04, ResponseV4 = 0x84;

    static byte[] Take(long bytes) => bytes <= CassandraLimits.MaxKeptBuffer ? ArrayPool<byte>.Shared.Rent((int)bytes) : GC.AllocateUninitializedArray<byte>((int)bytes);

    internal static void GiveBack(byte[] buffer)
    {
        if (buffer.Length <= CassandraLimits.MaxKeptBuffer) ArrayPool<byte>.Shared.Return(buffer);
    }

    /// <summary>
    /// Sends one request. A socket holds the memory of its last write as it does that of its last read (measured: 20 MB, alive after
    /// 50 collections), so the end of a large one goes from a small buffer of its own.
    /// </summary>
    public static async ValueTask WriteAsync(Stream stream, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (frame.Length > CassandraLimits.LargeRequest)
        {
            await stream.WriteAsync(frame[..^HeaderBytes], ct).ConfigureAwait(false);
            frame = frame[^HeaderBytes..].ToArray();
        }
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads one frame. Throws <see cref="EndOfStreamException"/> when the server closed the connection and
    /// <see cref="CassandraProtocolException"/> when the bytes are no v4 reply, or more than <paramref name="most"/>; the caller
    /// drops the connection either way.
    /// </summary>
    public static async ValueTask<CqlFrame> ReadAsync(Stream stream, byte[] header, CancellationToken ct, int most = CassandraLimits.MaxFrameBytes)
    {
        var got = await stream.ReadAtLeastAsync(header.AsMemory(0, HeaderBytes), HeaderBytes, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        // Looked at first: a TLS server answers plain text with an alert of 7 bytes, less than a header.
        if (got > 0 && header[0] != ResponseV4) throw new CassandraProtocolException($"first byte 0x{header[0]:X2}") { FirstByte = header[0] };
        if (got < HeaderBytes) throw new EndOfStreamException("The server closed the connection.");
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
        if (length < 0 || length > most) throw new CassandraProtocolException($"frame length {length}");
        var flags = (CqlFrameFlags)header[1];
        if ((flags & CqlFrameFlags.Compressed) != 0) throw new CassandraProtocolException("a compressed frame, which was not asked for");
        var (opcode, streamId) = ((CqlOpcode)header[4], BinaryPrimitives.ReadInt16BigEndian(header.AsSpan(2)));
        // A socket holds the memory of its last read until the next one, so an idle connection would keep a whole page alive
        // (stress test of S10: 100 MB each). The end of a frame whose buffer is not pooled goes through the header's.
        var end = length > CassandraLimits.MaxKeptBuffer ? length - HeaderBytes : length;
        var buffer = Take(Math.Clamp(length, 1, CassandraLimits.FirstBuffer));
        try
        {
            var read = 0;
            while (read < length)
            {
                if (buffer.Length - read < Math.Min(HeaderBytes, length - read))
                {
                    var bigger = Take(Math.Min(buffer.Length * 2L, length));
                    buffer.AsSpan(0, read).CopyTo(bigger);
                    GiveBack(buffer);
                    buffer = bigger;
                }
                var into = read < end ? buffer.AsMemory(read, Math.Min(buffer.Length, end) - read) : header.AsMemory(0, length - read);
                var n = await stream.ReadAsync(into, ct).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("The server closed the connection in the middle of a reply.");
                if (read >= end) header.AsSpan(0, n).CopyTo(buffer.AsSpan(read));
                read += n;
            }
            return new CqlFrame(opcode, flags, streamId, buffer, length);
        }
        catch
        {
            GiveBack(buffer);
            throw;
        }
    }
}

/// <summary>Builds one request frame, or the bytes of a value (<see cref="CqlWriter()"/>). Everything is big-endian (§3 of native_protocol_v4.spec).</summary>
internal sealed class CqlWriter
{
    byte[] _b;
    int _n;
    readonly bool _frame;

    /// <summary>A value's bytes, without a frame header.</summary>
    public CqlWriter() => _b = new byte[64];

    public CqlWriter(CqlOpcode opcode, short stream, CqlFrameFlags flags = CqlFrameFlags.None, int capacity = 256)
    {
        _b = new byte[capacity];
        _frame = true;
        StreamId = stream;
        Byte(CqlFrameIO.RequestV4);
        Byte((byte)flags);
        Short(stream);
        Byte((byte)opcode);
        Int(0);
    }

    /// <summary>The request's id, which its reply repeats.</summary>
    public short StreamId { get; }
    public int Length => _n;
    public ReadOnlySpan<byte> Written => _b.AsSpan(0, _n);
    public byte[] ToArray() => Written.ToArray();

    /// <summary>The whole frame with its length filled in.</summary>
    public ReadOnlyMemory<byte> Frame()
    {
        if (!_frame) throw new InvalidOperationException("Not a frame.");
        BinaryPrimitives.WriteInt32BigEndian(_b.AsSpan(5), _n - CqlFrameIO.HeaderBytes);
        return _b.AsMemory(0, _n);
    }

    /// <summary>Overwrites the bytes: the sign-in's frame holds the password (and is made large enough never to leave a copy behind).</summary>
    public void Clear() => System.Security.Cryptography.CryptographicOperations.ZeroMemory(_b);

    Span<byte> Next(int bytes)
    {
        var need = (long)_n + bytes;
        if (need > CassandraLimits.MaxFrameBytes)
            throw new CassandraValueException($"The statement with its values is larger than the {CassandraLimits.MaxFrameBytes / (1024 * 1024)} MB one request can carry.");
        if (need > _b.Length) Array.Resize(ref _b, (int)Math.Min(Math.Max(need, _b.Length * 2L), CassandraLimits.MaxFrameBytes));
        var span = _b.AsSpan(_n, bytes);
        _n += bytes;
        return span;
    }

    public void Byte(byte v) => Next(1)[0] = v;
    public void Short(int v) => BinaryPrimitives.WriteUInt16BigEndian(Next(2), (ushort)v);
    public void Int(int v) => BinaryPrimitives.WriteInt32BigEndian(Next(4), v);
    public void Long(long v) => BinaryPrimitives.WriteInt64BigEndian(Next(8), v);
    public void Raw(ReadOnlySpan<byte> v) => v.CopyTo(Next(v.Length));

    public void String(string v)
    {
        var n = Encoding.UTF8.GetByteCount(v);
        if (n > ushort.MaxValue) throw new CassandraValueException("A name is longer than the 65,535 bytes the protocol carries.");
        Short(n);
        Encoding.UTF8.GetBytes(v, Next(n));
    }

    public void LongString(string v)
    {
        var n = Encoding.UTF8.GetByteCount(v);
        Int(n);
        Encoding.UTF8.GetBytes(v, Next(n));
    }

    /// <summary>The text's bytes alone, without a length.</summary>
    public void Utf8(string v) => Encoding.UTF8.GetBytes(v, Next(Encoding.UTF8.GetByteCount(v)));

    public void ShortBytes(ReadOnlySpan<byte> v)
    {
        Short(v.Length);
        Raw(v);
    }

    /// <summary>A [value]: null is length -1.</summary>
    public void Bytes(byte[]? v)
    {
        if (v == null) { Int(-1); return; }
        Int(v.Length);
        Raw(v);
    }

    public void StringMap(params ReadOnlySpan<(string Key, string Value)> map)
    {
        Short(map.Length);
        foreach (var (k, v) in map) { String(k); String(v); }
    }

    /// <summary>Cassandra's unsigned vint: the leading ones of the first byte count the bytes that follow.</summary>
    public void UnsignedVInt(ulong v)
    {
        var bits = 64 - System.Numerics.BitOperations.LeadingZeroCount(v | 1);
        var extra = bits > 56 ? 8 : (bits - 1) / 7;
        if (extra == 8) { Byte(0xFF); Long((long)v); return; }
        Byte((byte)((byte)(v >> (8 * extra)) | (byte)~(0xFF >> extra)));
        for (var i = extra - 1; i >= 0; i--) Byte((byte)(v >> (8 * i)));
    }

    public void VInt(long v) => UnsignedVInt((ulong)((v << 1) ^ (v >> 63)));
}

/// <summary>Reads protocol notations. Every length is checked against what is left, so a wrong one is an error and never an over-read.</summary>
internal ref struct CqlReader(ReadOnlySpan<byte> data)
{
    readonly ReadOnlySpan<byte> _data = data;
    int _at = 0;
    public readonly int Position => _at;
    public readonly int Left => _data.Length - _at;

    ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || n > _data.Length - _at) throw new CassandraProtocolException($"a length of {n} with {_data.Length - _at} bytes left");
        var s = _data.Slice(_at, n);
        _at += n;
        return s;
    }

    public void Skip(int n) => Take(n);
    public byte Byte() => Take(1)[0];
    public int Short() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
    public long Long() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
    public string String() => Encoding.UTF8.GetString(Take(Short()));
    public ReadOnlySpan<byte> ShortBytes() => Take(Short());
    public Guid Uuid() => new(Take(16), bigEndian: true);

    /// <summary>A [bytes]: false for null (a negative length); an empty value is true with an empty span.</summary>
    public bool Bytes(out ReadOnlySpan<byte> value)
    {
        var n = Int();
        if (n < 0) { value = default; return false; }
        value = Take(n);
        return true;
    }

    public string[] StringList()
    {
        var n = Short();
        // Each string costs at least its two length bytes, so a count that cannot fit is refused before the array is made.
        if (n > Left / 2) throw new CassandraProtocolException($"a list of {n} strings with {Left} bytes left");
        var l = new string[n];
        for (var i = 0; i < n; i++) l[i] = String();
        return l;
    }

    public Dictionary<string, string[]> StringMultimap()
    {
        var n = Short();
        var m = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var entries = 0;
        for (var i = 0; i < n; i++)
        {
            var k = String();
            var v = StringList();
            entries += 1 + v.Length;
            if (entries > CassandraLimits.MaxSupportedEntries) throw new CassandraProtocolException("too many entries in a map");
            m[k] = v;
        }
        return m;
    }

    /// <summary>Skips a [bytes map] (a custom payload, which nothing here asks for).</summary>
    public void SkipBytesMap()
    {
        var n = Short();
        for (var i = 0; i < n; i++) { ShortBytes(); Bytes(out _); }
    }

    /// <summary>Cassandra's unsigned vint: the leading ones of the first byte count the bytes that follow.</summary>
    public ulong UnsignedVInt()
    {
        var first = Byte();
        if (first < 0x80) return first;
        var extra = System.Numerics.BitOperations.LeadingZeroCount((uint)(byte)~first) - 24;
        ulong v = extra >= 8 ? 0 : (ulong)(first & (0xFF >> extra));
        foreach (var b in Take(extra)) v = (v << 8) | b;
        return v;
    }

    /// <summary>A zig-zag signed vint.</summary>
    public long VInt()
    {
        var v = UnsignedVInt();
        return (long)(v >> 1) ^ -(long)(v & 1);
    }
}
