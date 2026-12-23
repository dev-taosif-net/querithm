using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text;

namespace Querithm.Providers.Cassandra;

/// <summary>A value of zero bytes in a type that is not text or blob: it is not null, and not 0 or false either.</summary>
internal sealed class CqlEmpty
{
    public static readonly CqlEmpty Value = new();
    CqlEmpty() { }
    public override string ToString() => "";
}

/// <summary>A timestamp: milliseconds since 1970 in UTC, over the whole range of a long. .NET holds only years 1 to 9999.</summary>
internal readonly record struct CqlTimestamp(long Milliseconds)
{
    static readonly long Min = DateTimeOffset.MinValue.ToUnixTimeMilliseconds(), Max = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
    public bool InClrRange => Milliseconds >= Min && Milliseconds <= Max;
    public DateTimeOffset ToOffset() => DateTimeOffset.FromUnixTimeMilliseconds(Milliseconds);
    public override string ToString() => InClrRange
        ? ToOffset().ToString("yyyy-MM-dd HH:mm:ss.fff+0000", CultureInfo.InvariantCulture)
        : Milliseconds.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A date: days with 1970-01-01 at 2^31, so years run to ±5.8 million.</summary>
internal readonly record struct CqlDate(uint Raw)
{
    /// <summary>DateOnly's day number of 1970-01-01, and of its last day.</summary>
    public const int EpochDay = 719_162, LastDay = 3_652_058;
    long DayNumber => Raw - 0x8000_0000L + EpochDay;
    public bool InClrRange => DayNumber is >= 0 and <= LastDay;
    public DateOnly ToDate() => DateOnly.FromDayNumber((int)DayNumber);
    public static CqlDate From(DateOnly date) => new((uint)(date.DayNumber - EpochDay + 0x8000_0000L));
    public override string ToString() => InClrRange ? ToDate().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Raw.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Nanoseconds since midnight.</summary>
internal readonly record struct CqlTime(long Nanoseconds)
{
    public const long Day = 86_400_000_000_000;
    public bool Valid => Nanoseconds is >= 0 and < Day;
    public override string ToString()
    {
        var s = Nanoseconds / 1_000_000_000;
        return string.Create(CultureInfo.InvariantCulture, $"{s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}.{Nanoseconds % 1_000_000_000:000000000}");
    }
}

/// <summary>Months, days and nanoseconds, each kept apart (a month has no fixed length). All parts have one sign.</summary>
internal readonly record struct CqlDuration(int Months, int Days, long Nanoseconds)
{
    public override string ToString()
    {
        var b = new StringBuilder();
        if (Months < 0 || Days < 0 || Nanoseconds < 0) b.Append('-');
        var months = (ulong)Math.Abs((long)Months);
        Part(b, ref months, 12, "y");
        Part(b, ref months, 1, "mo");
        var days = (ulong)Math.Abs((long)Days);
        Part(b, ref days, 1, "d");
        var ns = Nanoseconds < 0 ? (ulong)(-(Nanoseconds + 1)) + 1 : (ulong)Nanoseconds;
        Part(b, ref ns, 3_600_000_000_000, "h");
        Part(b, ref ns, 60_000_000_000, "m");
        Part(b, ref ns, 1_000_000_000, "s");
        Part(b, ref ns, 1_000_000, "ms");
        Part(b, ref ns, 1_000, "us");
        Part(b, ref ns, 1, "ns");
        return b.Length == 0 ? "0ns" : b.ToString();

        static void Part(StringBuilder b, ref ulong v, ulong unit, string name)
        {
            if (v < unit) return;
            b.Append(CultureInfo.InvariantCulture, $"{v / unit}{name}");
            v %= unit;
        }
    }
}

/// <summary>unscaled × 10^-scale, any number of digits. The text keeps the scale, and never writes out zeros a server asked for.</summary>
internal readonly record struct CqlDecimal(BigInteger Unscaled, int Scale)
{
    /// <summary>Java's BigDecimal.toString: plain while the scale is not negative and the first digit is near the point, else scientific.</summary>
    public override string ToString()
    {
        var digits = BigInteger.Abs(Unscaled).ToString(CultureInfo.InvariantCulture);
        var sign = Unscaled.Sign < 0 ? "-" : "";
        if (Scale == 0) return sign + digits;
        var adjusted = -(long)Scale + (digits.Length - 1);
        if (Scale > 0 && adjusted >= -6)
        {
            var point = digits.Length - Scale;
            return point > 0 ? $"{sign}{digits[..point]}.{digits[point..]}" : $"{sign}0.{new string('0', -point)}{digits}";
        }
        var b = new StringBuilder(sign).Append(digits[0]);
        if (digits.Length > 1) b.Append('.').Append(digits, 1, digits.Length - 1);
        if (adjusted != 0) b.Append('E').Append(adjusted > 0 ? "+" : "").Append(adjusted.ToString(CultureInfo.InvariantCulture));
        return b.ToString();
    }
}

/// <summary>A custom type's bytes, shown as hex.</summary>
internal sealed record CqlUnknown(byte[] Bytes)
{
    public override string ToString() => CassandraValues.Hex(Bytes);
}

/// <summary>Values from and to the wire (docs/plans/cassandra.md §5.4 and §10.2): the type sheet of spike S0 is the test.</summary>
internal static class CassandraValues
{
    static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static string Hex(ReadOnlySpan<byte> b) => "0x" + Convert.ToHexStringLower(b);

    static CassandraProtocolException Wrong(CqlType t, int length) => new($"a {t.Kind.ToString().ToLowerInvariant()} value of {length} bytes");

    static ReadOnlySpan<byte> Fixed(CqlType t, ReadOnlySpan<byte> v, int n) => v.Length == n ? v : throw Wrong(t, v.Length);

    // ---------------------------------------------------------------- one value, by type

    public static bool Boolean(CqlType t, ReadOnlySpan<byte> v) => Fixed(t, v, 1)[0] != 0;
    public static sbyte Tinyint(CqlType t, ReadOnlySpan<byte> v) => (sbyte)Fixed(t, v, 1)[0];
    public static short Smallint(CqlType t, ReadOnlySpan<byte> v) => BinaryPrimitives.ReadInt16BigEndian(Fixed(t, v, 2));
    public static int Int(CqlType t, ReadOnlySpan<byte> v) => BinaryPrimitives.ReadInt32BigEndian(Fixed(t, v, 4));
    public static long Bigint(CqlType t, ReadOnlySpan<byte> v) => BinaryPrimitives.ReadInt64BigEndian(Fixed(t, v, 8));
    public static float Float(CqlType t, ReadOnlySpan<byte> v) => BinaryPrimitives.ReadSingleBigEndian(Fixed(t, v, 4));
    public static double Double(CqlType t, ReadOnlySpan<byte> v) => BinaryPrimitives.ReadDoubleBigEndian(Fixed(t, v, 8));
    public static Guid Uuid(CqlType t, ReadOnlySpan<byte> v) => new(Fixed(t, v, 16), bigEndian: true);
    public static CqlTimestamp Timestamp(CqlType t, ReadOnlySpan<byte> v) => new(Bigint(t, v));
    public static CqlDate Date(CqlType t, ReadOnlySpan<byte> v) => new(BinaryPrimitives.ReadUInt32BigEndian(Fixed(t, v, 4)));

    public static string Text(ReadOnlySpan<byte> v)
    {
        try { return StrictUtf8.GetString(v); }
        // The server takes some sequences that are no UTF-8, C0 80 for one: a value to refuse, not a broken reply.
        catch (DecoderFallbackException) { throw new CassandraValueException("it holds text that is not valid UTF-8"); } // .NET's own error names the bytes
    }

    static BigInteger Number(ReadOnlySpan<byte> v) => v.Length <= CassandraLimits.MaxNumberBytes
        ? new BigInteger(v, isUnsigned: false, isBigEndian: true)
        : throw new CassandraValueException($"it holds a number of {v.Length:N0} bytes, more than Querithm shows");

    /// <summary>
    /// One cell that is not null. A list, set, map, tuple, UDT or vector is its CQL literal. Zero bytes are
    /// <see cref="CqlEmpty"/> except for text and blob, where they are an ordinary value.
    /// </summary>
    public static object Decode(CqlType t, ReadOnlySpan<byte> v)
    {
        switch (t.Kind)
        {
            case CqlKind.Text or CqlKind.Ascii: return Text(v);
            case CqlKind.Blob: return v.ToArray();
            case CqlKind.Custom: return new CqlUnknown(v.ToArray());
        }
        if (v.IsEmpty) return CqlEmpty.Value;
        switch (t.Kind)
        {
            case CqlKind.Boolean: return Boolean(t, v);
            case CqlKind.Tinyint: return Tinyint(t, v);
            case CqlKind.Smallint: return Smallint(t, v);
            case CqlKind.Int: return Int(t, v);
            case CqlKind.Bigint or CqlKind.Counter: return Bigint(t, v);
            case CqlKind.Float: return Float(t, v);
            case CqlKind.Double: return Double(t, v);
            case CqlKind.Varint: return Number(v);
            case CqlKind.Decimal: return v.Length < 5 ? throw Wrong(t, v.Length) : new CqlDecimal(Number(v[4..]), BinaryPrimitives.ReadInt32BigEndian(v));
            case CqlKind.Uuid or CqlKind.Timeuuid: return Uuid(t, v);
            case CqlKind.Inet: return v.Length is 4 or 16 ? new IPAddress(v) : throw Wrong(t, v.Length);
            case CqlKind.Timestamp: return Timestamp(t, v);
            case CqlKind.Date: return Date(t, v);
            case CqlKind.Time:
            {
                var time = new CqlTime(Bigint(t, v));
                return time.Valid ? time : throw new CassandraValueException("it holds a time outside one day");
            }
            case CqlKind.Duration:
            {
                var r = new CqlReader(v);
                long months = r.VInt(), days = r.VInt(), ns = r.VInt();
                if (r.Left != 0 || months is < int.MinValue or > int.MaxValue || days is < int.MinValue or > int.MaxValue) throw Wrong(t, v.Length);
                return new CqlDuration((int)months, (int)days, ns);
            }
            case CqlKind.Empty: throw Wrong(t, v.Length);
            default:
            {
                var b = new StringBuilder();
                Literal(b, t, v, 0);
                return b.ToString();
            }
        }
    }

    /// <summary>A cell as the grid shows it when its type travels as text: "" for an empty value (null never comes here).</summary>
    public static string Show(CqlType t, ReadOnlySpan<byte> v) => Decode(t, v) switch
    {
        string s => s,
        byte[] b => Hex(b),
        bool f => f ? "true" : "false",
        float f => Float(f),
        double d => Float(d),
        Guid g => g.ToString("D"),
        var other => Convert.ToString(other, CultureInfo.InvariantCulture) ?? "",
    };

    static readonly FrozenDictionary<CqlKind, string> BlobAs = new Dictionary<CqlKind, string>
    {
        [CqlKind.Boolean] = "Boolean", [CqlKind.Tinyint] = "Tinyint", [CqlKind.Smallint] = "Smallint", [CqlKind.Int] = "Int", [CqlKind.Bigint] = "Bigint",
        [CqlKind.Float] = "Float", [CqlKind.Double] = "Double", [CqlKind.Varint] = "Varint", [CqlKind.Decimal] = "Decimal", [CqlKind.Uuid] = "Uuid",
        [CqlKind.Timeuuid] = "Timeuuid", [CqlKind.Inet] = "Inet", [CqlKind.Timestamp] = "Timestamp",
    }.ToFrozenDictionary();

    /// <summary>
    /// Appends a value as a CQL constant: the server reads it back to the same bytes. An empty value that is no text has no
    /// constant, so it is written as the function that makes it, <c>blobAsInt(0x)</c> (the name both 4.1 and 5.0 know).
    /// </summary>
    public static void Literal(StringBuilder b, CqlType t, ReadOnlySpan<byte> v, int depth)
    {
        if (depth > CassandraLimits.MaxTypeDepth) throw new CassandraProtocolException("a value nested too deeply");
        var r = new CqlReader(v);
        switch (t.Kind)
        {
            case CqlKind.List or CqlKind.Set or CqlKind.Map:
            {
                char open = t.Kind == CqlKind.List ? '[' : '{', close = t.Kind == CqlKind.List ? ']' : '}';
                b.Append(open);
                if (!v.IsEmpty)
                {
                    var n = r.Int();
                    // Each element costs at least its four length bytes: a count that cannot fit is refused before the loop.
                    if (n < 0 || n > r.Left / (4 * t.Args.Length)) throw new CassandraProtocolException($"a collection of {n} elements in {v.Length} bytes");
                    for (var i = 0; i < n; i++)
                    {
                        if (i > 0) b.Append(", ");
                        Element(b, t.Args[0], ref r, depth);
                        if (t.Kind != CqlKind.Map) continue;
                        b.Append(": ");
                        Element(b, t.Args[1], ref r, depth);
                    }
                }
                b.Append(close);
                break;
            }
            case CqlKind.Tuple or CqlKind.Udt:
                b.Append(t.Kind == CqlKind.Tuple ? '(' : '{');
                for (var i = 0; i < t.Args.Length; i++)
                {
                    if (i > 0) b.Append(", ");
                    if (t.Kind == CqlKind.Udt) b.Append(t.FieldLabels[i]).Append(": ");
                    // A tuple may hold fewer parts than its type, and fields added by a later ALTER TYPE are not in an old value: null.
                    if (r.Left == 0) Bounded(b).Append("null");
                    else Element(b, t.Args[i], ref r, depth);
                }
                b.Append(t.Kind == CqlKind.Tuple ? ')' : '}');
                break;
            case CqlKind.Vector:
                b.Append('[');
                for (var i = 0; i < t.Dimensions; i++)
                {
                    if (i > 0) b.Append(", ");
                    var length = t.Args[0].FixedLength;
                    if (length < 0)
                    {
                        var own = r.UnsignedVInt();
                        length = own <= (ulong)r.Left ? (int)own : throw new CassandraProtocolException("a vector element longer than its value");
                    }
                    var from = r.Position;
                    r.Skip(length);
                    Literal(Bounded(b), t.Args[0], v.Slice(from, length), depth + 1);
                }
                b.Append(']');
                break;
            default:
                Scalar(b, t, v);
                return;
        }
        if (r.Left != 0) throw new CassandraProtocolException($"{r.Left} bytes left after a value");

        static void Element(StringBuilder b, CqlType t, ref CqlReader r, int depth)
        {
            if (r.Bytes(out var e)) Literal(Bounded(b), t, e, depth + 1);
            else Bounded(b).Append("null");
        }
    }

    static StringBuilder Bounded(StringBuilder b) => b.Length <= CassandraLimits.MaxLiteralChars ? b
        : throw new CassandraValueException($"it holds a value whose text is longer than {CassandraLimits.MaxLiteralChars / (1024 * 1024)} million characters");

    static void Scalar(StringBuilder b, CqlType t, ReadOnlySpan<byte> v)
    {
        switch (Decode(t, v))
        {
            case CqlEmpty: b.Append(BlobAs.TryGetValue(t.Kind, out var name) ? $"blobAs{name}(0x)" : "0x"); break;
            case string s: b.Append('\'').Append(s.Replace("'", "''", StringComparison.Ordinal)).Append('\''); break;
            case byte[] x: b.Append(Hex(x)); break;
            case bool f: b.Append(f ? "true" : "false"); break;
            case float f: b.Append(Float(f)); break;
            case double d: b.Append(Float(d)); break;
            case IPAddress ip: b.Append('\'').Append(ip).Append('\''); break;
            case CqlTimestamp { InClrRange: true } ts: b.Append('\'').Append(ts).Append('\''); break;
            case CqlDate { InClrRange: true } d: b.Append('\'').Append(d).Append('\''); break;
            case CqlTime tm: b.Append('\'').Append(tm).Append('\''); break;
            case var other: b.Append(CultureInfo.InvariantCulture, $"{other}"); break;
        }
    }

    public static string Float(double d) => double.IsNaN(d) ? "NaN" : double.IsPositiveInfinity(d) ? "Infinity" : double.IsNegativeInfinity(d) ? "-Infinity" : d.ToString("R", CultureInfo.InvariantCulture);
    public static string Float(float d) => float.IsNaN(d) ? "NaN" : float.IsPositiveInfinity(d) ? "Infinity" : float.IsNegativeInfinity(d) ? "-Infinity" : d.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The words that cannot be a bare name, the same on 4.1 and 5.0 (docs/plans/cassandra.md §10.4: 59 measured).</summary>
    internal static readonly FrozenSet<string> Reserved = (
        "add allow alter and apply asc authorize batch begin by columnfamily create delete desc describe drop entries execute false from full grant if in index "
        + "infinity insert into is keyspace limit materialized modify nan norecursive not null of on or order primary rename revoke schema select set table to token "
        + "true truncate unlogged update use using view where with").Split(' ').ToFrozenSet(StringComparer.Ordinal);

    /// <summary>A name as CQL text: quoted unless it is a plain lower-case one that is not reserved.</summary>
    public static string Name(string n)
    {
        var bare = n.Length > 0 && n[0] is >= 'a' and <= 'z';
        foreach (var c in n) bare &= c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_';
        return bare && !Reserved.Contains(n) ? n : Quote(n);
    }

    /// <summary>A name in double quotes: exactly this name, whatever it holds.</summary>
    public static string Quote(string n) => "\"" + n.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    // ---------------------------------------------------------------- text → the bytes of a bind marker's type

    /// <summary>
    /// The bytes of a value written as text, for a bind marker of type <paramref name="t"/>: what <see cref="Show"/> gives, and
    /// for nested types the CQL literal of <see cref="Literal"/>. <paramref name="marker"/> names it in the error, which never
    /// repeats the value.
    /// </summary>
    public static byte[] Encode(CqlType t, string text, string marker)
    {
        try
        {
            switch (t.Kind)
            {
                case CqlKind.Text: return StrictUtf8.GetBytes(text);
                case CqlKind.Ascii when !System.Text.Ascii.IsValid(text): throw new FormatException("it takes ASCII characters only");
                case CqlKind.Ascii: return Encoding.ASCII.GetBytes(text);
            }
            var literal = new LiteralParser(text);
            var bytes = literal.Read(t);
            return bytes;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            // The parser's own reasons are plain words; .NET's may repeat the value, so they are left out (and not kept as the cause).
            var why = ex is CqlFormatException ? ": " + ex.Message : "";
            throw new CassandraValueException($"The value given for {marker} is no {t}{why}. Write it like {Example(t)}.");
        }
    }

    sealed class CqlFormatException(string message) : FormatException(message);

    static string Example(CqlType t) => t.Kind switch
    {
        CqlKind.Boolean => "true", CqlKind.Float or CqlKind.Double or CqlKind.Decimal => "12.5", CqlKind.Blob => "0x00ff",
        CqlKind.Uuid or CqlKind.Timeuuid => "123e4567-e89b-12d3-a456-426614174000", CqlKind.Inet => "192.0.2.1", CqlKind.Date => "2026-12-23",
        CqlKind.Time => "13:45:30.5", CqlKind.Timestamp => "2026-12-23 13:45:30.500+0000", CqlKind.Duration => "1mo2d3h", CqlKind.List => "[a, b] in CQL",
        CqlKind.Set => "{a, b} in CQL", CqlKind.Map => "{key: value} in CQL", CqlKind.Tuple => "(a, b) in CQL", CqlKind.Udt => "{field: value} in CQL",
        CqlKind.Vector => "[a, b] in CQL", CqlKind.Text or CqlKind.Ascii => "plain letters", _ => "12",
    };

    /// <summary>Reads one CQL constant of a known type. Its depth is the type's, which <see cref="CqlType.Read"/> limits.</summary>
    sealed class LiteralParser(string s)
    {
        int _at;

        public byte[] Read(CqlType t)
        {
            var bytes = Value(t, topLevel: true) ?? throw new CqlFormatException("null is chosen in the dialog, not written");
            Blank();
            return _at == s.Length ? bytes : throw Unexpected();
        }

        CqlFormatException Unexpected() => new($"unexpected text at character {_at + 1}");

        void Blank() { while (_at < s.Length && s[_at] is ' ' or '\t' or '\r' or '\n') _at++; }

        bool Try(char c)
        {
            Blank();
            if (_at >= s.Length || s[_at] != c) return false;
            _at++;
            return true;
        }

        void Need(char c) { if (!Try(c)) throw new CqlFormatException($"{c} is missing at character {_at + 1}"); }

        /// <summary>The comma before another element, where <paramref name="close"/> could stand as well.</summary>
        void Next(char close) { if (!Try(',')) throw new CqlFormatException($", or {close} is missing at character {_at + 1}"); }

        /// <summary>A text between <paramref name="quote"/>s, where two of them stand for one.</summary>
        string Quoted(char quote)
        {
            var b = new StringBuilder();
            for (_at++; ; _at++)
            {
                if (_at >= s.Length) throw new CqlFormatException($"a closing {quote} is missing");
                if (s[_at] == quote && (++_at >= s.Length || s[_at] != quote)) return b.ToString();
                b.Append(s[_at]);
            }
        }

        /// <summary>A bare word: to the end of the text, or inside a nested value to the next separator.</summary>
        string Bare(bool toEnd)
        {
            var from = _at;
            while (_at < s.Length && (toEnd || s[_at] is not (',' or ')' or ']' or '}' or ':' or ' ' or '\t' or '\r' or '\n'))) _at++;
            return s[from.._at].TrimEnd();
        }

        bool Null()
        {
            Blank();
            if (string.Compare(s, _at, "null", 0, 4, StringComparison.OrdinalIgnoreCase) != 0) return false;
            var end = _at + 4;
            if (end < s.Length && (char.IsLetterOrDigit(s[end]) || s[end] == '_')) return false;
            _at = end;
            return true;
        }

        byte[]? Value(CqlType t, bool topLevel = false)
        {
            if (t.IsNested) return Null() ? null : Nested(t);
            Blank();
            if (_at < s.Length && s[_at] == '\'') return One(t, Quoted('\''), quoted: true);
            if (!topLevel && Null()) return null;
            var word = Bare(topLevel);
            if (t.Kind != CqlKind.Blob && word.StartsWith("blobAs", StringComparison.OrdinalIgnoreCase))
            {
                // The one function a literal may hold: this type's own, for an empty value that is not null.
                if (!topLevel) { Need(')'); word += ")"; } // Bare stopped at it
                return BlobAs.TryGetValue(t.Kind, out var own) && word.Equals($"blobAs{own}(0x)", StringComparison.OrdinalIgnoreCase) ? [] : throw Unexpected();
            }
            return One(t, word, quoted: false);
        }

        byte[] Nested(CqlType t)
        {
            var w = new CqlWriter();
            switch (t.Kind)
            {
                case CqlKind.List or CqlKind.Set or CqlKind.Map:
                {
                    char open = t.Kind == CqlKind.List ? '[' : '{', close = t.Kind == CqlKind.List ? ']' : '}';
                    Need(open);
                    var items = new List<byte[]?>();
                    while (!Try(close))
                    {
                        if (items.Count > 0) Next(close);
                        items.Add(Value(t.Args[0]));
                        if (t.Kind != CqlKind.Map) continue;
                        Need(':');
                        items.Add(Value(t.Args[1]));
                    }
                    w.Int(items.Count / t.Args.Length);
                    foreach (var i in items) w.Bytes(i);
                    return w.ToArray();
                }
                case CqlKind.Tuple:
                    Need('(');
                    for (var i = 0; i < t.Args.Length; i++) { if (i > 0) Need(','); w.Bytes(Value(t.Args[i])); }
                    Need(')');
                    return w.ToArray();
                case CqlKind.Udt:
                {
                    Need('{');
                    var fields = new byte[]?[t.Args.Length];
                    for (var first = true; !Try('}'); first = false)
                    {
                        if (!first) Next('}');
                        Blank();
                        var name = _at < s.Length && s[_at] == '"' ? Quoted('"') : Bare(false).ToLowerInvariant();
                        Need(':');
                        var f = Array.IndexOf(t.FieldNames, name);
                        if (f < 0) throw new CqlFormatException($"the type has no such field, before character {_at + 1}");
                        fields[f] = Value(t.Args[f]);
                    }
                    foreach (var f in fields) w.Bytes(f);
                    return w.ToArray();
                }
                default: // vector
                    Need('[');
                    for (var i = 0; i < t.Dimensions; i++)
                    {
                        if (i > 0) Need(',');
                        var e = Value(t.Args[0]) ?? throw new CqlFormatException("a vector holds no null");
                        if (t.Args[0].FixedLength < 0) w.UnsignedVInt((ulong)e.Length);
                        w.Raw(e);
                    }
                    Need(']');
                    return w.ToArray();
            }
        }

        static byte[] One(CqlType t, string x, bool quoted)
        {
            var c = CultureInfo.InvariantCulture;
            const NumberStyles signed = NumberStyles.AllowLeadingSign;
            var w = new CqlWriter();
            switch (t.Kind)
            {
                case CqlKind.Text or CqlKind.Ascii:
                    if (!quoted) throw new CqlFormatException("a text inside it needs single quotes");
                    if (t.Kind == CqlKind.Ascii && !System.Text.Ascii.IsValid(x)) throw new CqlFormatException("it takes ASCII characters only");
                    return StrictUtf8.GetBytes(x);
                case CqlKind.Blob or CqlKind.Custom:
                    return x.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.FromHexString(x.AsSpan(2)) : throw new CqlFormatException("it starts with 0x");
                case CqlKind.Boolean: w.Byte((byte)(bool.Parse(x) ? 1 : 0)); break;
                case CqlKind.Tinyint: w.Byte((byte)sbyte.Parse(x, signed, c)); break;
                case CqlKind.Smallint: w.Short(short.Parse(x, signed, c)); break;
                case CqlKind.Int: w.Int(int.Parse(x, signed, c)); break;
                case CqlKind.Bigint or CqlKind.Counter: w.Long(long.Parse(x, signed, c)); break;
                case CqlKind.Float: w.Int(BitConverter.SingleToInt32Bits(Special(x) is { } sf ? double.IsNaN(sf) ? BitConverter.Int32BitsToSingle(0x7FC0_0000) : (float)sf : Finite(float.Parse(x, NumberStyles.Float, c)))); break;
                case CqlKind.Double: w.Long(BitConverter.DoubleToInt64Bits(Special(x) is { } sd ? double.IsNaN(sd) ? BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0000) : sd : Finite(double.Parse(x, NumberStyles.Float, c)))); break;
                case CqlKind.Varint: return Digits(x).ToByteArray(isUnsigned: false, isBigEndian: true);
                case CqlKind.Decimal: Decimal(w, x); break;
                case CqlKind.Uuid or CqlKind.Timeuuid: return Guid.ParseExact(x, "D").ToByteArray(bigEndian: true);
                case CqlKind.Inet: return Address(x);
                case CqlKind.Timestamp: w.Long(long.TryParse(x, signed, c, out var ms) ? ms : Moment(x)); break;
                case CqlKind.Date: w.Int((int)(uint.TryParse(x, NumberStyles.None, c, out var raw) ? raw : CqlDate.From(DateOnly.ParseExact(x, "yyyy-MM-dd", c)).Raw)); break;
                case CqlKind.Time: w.Long(TimeOfDay(x)); break;
                case CqlKind.Duration:
                {
                    var d = Duration(x);
                    w.VInt(d.Months);
                    w.VInt(d.Days);
                    w.VInt(d.Nanoseconds);
                    break;
                }
                default: throw new CqlFormatException("a value of this type cannot be written here");
            }
            return w.ToArray();
        }

        static double? Special(string x) => x.ToLowerInvariant() switch
        {
            "nan" or "-nan" => double.NaN, "infinity" => double.PositiveInfinity, "-infinity" => double.NegativeInfinity, _ => null,
        };

        static float Finite(float f) => float.IsFinite(f) ? f : throw new CqlFormatException("it is too large");
        static double Finite(double d) => double.IsFinite(d) ? d : throw new CqlFormatException("it is too large");

        static BigInteger Digits(string x) => x.Length <= 2 * CassandraLimits.MaxNumberBytes
            ? BigInteger.Parse(x, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
            : throw new CqlFormatException("it has too many digits");

        static void Decimal(CqlWriter w, string x)
        {
            var e = x.IndexOfAny(['e', 'E']);
            var exponent = e < 0 ? 0 : long.Parse(x.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var digits = e < 0 ? x : x[..e];
            var dot = digits.IndexOf('.');
            var scale = dot < 0 ? 0 : digits.Length - dot - 1;
            var unscaled = Digits(dot < 0 ? digits : digits.Remove(dot, 1));
            w.Int(checked((int)(scale - exponent)));
            w.Raw(unscaled.ToByteArray(isUnsigned: false, isBigEndian: true));
        }

        /// <summary>
        /// An address in full. .NET would also read "1" as 0.0.0.1, "010.0.0.1" as 8.0.0.1 (octal), 0x0a as 10, and a scope the
        /// server does not store.
        /// </summary>
        static byte[] Address(string x)
        {
            if (x.AsSpan().ContainsAny('%', '[', ']')) throw new FormatException();
            var colon = x.LastIndexOf(':');
            if (colon < 0 || x.Contains('.'))
            {
                var parts = x[(colon + 1)..].Split('.');
                if (parts.Length != 4) throw new FormatException();
                foreach (var part in parts)
                    if (part.Length > 1 && part[0] == '0' || !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _)) throw new FormatException();
            }
            return IPAddress.Parse(x).GetAddressBytes();
        }

        static readonly string[] Moments =
        [
            "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFF",
            "yyyy-MM-ddzzz", "yyyy-MM-dd HH:mmzzz", "yyyy-MM-dd HH:mm:sszzz", "yyyy-MM-dd HH:mm:ss.FFFzzz",
        ];

        /// <summary>A date and time as CQL writes it, "T" and "Z" allowed. No zone means UTC, as the grid shows it; the server would take its own zone.</summary>
        static long Moment(string x)
        {
            var text = x.Length > 10 && x[10] is 'T' or 't' ? string.Concat(x.AsSpan(0, 10), " ", x.AsSpan(11)) : x;
            if (text.EndsWith('Z') || text.EndsWith('z')) text = text[..^1] + "+00:00";
            // "+0530" → "+05:30", the only form "zzz" takes.
            else if (text.Length > 15 && text[^5] is '+' or '-' && text.AsSpan(text.Length - 4).IndexOfAnyExceptInRange('0', '9') < 0) text = text.Insert(text.Length - 2, ":");
            return DateTimeOffset.ParseExact(text, Moments, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds();
        }

        static long TimeOfDay(string x)
        {
            var dot = x.IndexOf('.');
            var fraction = dot < 0 ? "" : x[(dot + 1)..];
            var parts = (dot < 0 ? x : x[..dot]).Split(':');
            if (parts.Length != 3 || fraction.Length > 9 || (dot >= 0 && fraction.Length == 0)) throw new FormatException();
            var ns = Part(parts[0], 23) * 3_600_000_000_000 + Part(parts[1], 59) * 60_000_000_000 + Part(parts[2], 59) * 1_000_000_000;
            return fraction.Length == 0 ? ns : ns + long.Parse(fraction.PadRight(9, '0'), NumberStyles.None, CultureInfo.InvariantCulture);

            static long Part(string p, int max) =>
                p.Length is 1 or 2 && long.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= max ? n : throw new FormatException();
        }

        /// <summary>Units in any case: y mo w d h m s ms us µs ns (docs/plans/cassandra.md §10.4). The sign stands before all parts.</summary>
        static CqlDuration Duration(string x)
        {
            var negative = x.StartsWith('-');
            var i = negative ? 1 : 0;
            if (i == x.Length) throw new FormatException();
            Int128 months = 0, days = 0, ns = 0;
            while (i < x.Length)
            {
                var from = i;
                while (i < x.Length && char.IsAsciiDigit(x[i])) i++;
                Int128 n = long.Parse(x.AsSpan(from, i - from), NumberStyles.None, CultureInfo.InvariantCulture);
                var unit = i;
                while (i < x.Length && !char.IsAsciiDigit(x[i])) i++;
                switch (x[unit..i].ToLowerInvariant())
                {
                    case "y": months += n * 12; break;
                    case "mo": months += n; break;
                    case "w": days += n * 7; break;
                    case "d": days += n; break;
                    case "h": ns += n * 3_600_000_000_000; break;
                    case "m": ns += n * 60_000_000_000; break;
                    case "s": ns += n * 1_000_000_000; break;
                    case "ms": ns += n * 1_000_000; break;
                    case "us" or "\u00b5s": ns += n * 1_000; break;
                    case "ns": ns += n; break;
                    default: throw new FormatException();
                }
            }
            return negative ? new(checked((int)-months), checked((int)-days), checked((long)-ns)) : new(checked((int)months), checked((int)days), checked((long)ns));
        }
    }
}
