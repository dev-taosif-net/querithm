using System.Globalization;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Compare;

/// <summary>
/// Orders and compares values read as the grid's text form. Key order must equal the servers' ORDER BY
/// (code point for text under a binary collation, canonical text for GUIDs, numbers and instants by value), or the
/// merge join pairs the wrong rows — the comparer checks that each side really arrives in this order.
/// </summary>
public static class KeyComparers
{
    /// <summary>Kinds whose server order and .NET order agree, so they can be compared as keys with each other.</summary>
    public static string Family(ValueKind k) => k switch
    {
        ValueKind.Integer or ValueKind.Decimal or ValueKind.Float => "number",
        ValueKind.Text or ValueKind.PaddedText => "text",
        ValueKind.Date or ValueKind.DateTime => "datetime",
        _ => k.ToString(),
    };

    /// <summary>
    /// Phase D1: a key pair the compare can match: one family, or a <see cref="ValueKind.Dynamic"/> side (SQLite) against a
    /// type some storage class fits (each value's class is checked in the read's snapshot before the merge).
    /// </summary>
    public static bool KeyKindsMatch(ValueKind a, ValueKind b) =>
        a == ValueKind.Dynamic || b == ValueKind.Dynamic
            ? StorageValue.Fits(a == ValueKind.Dynamic ? b : a).Length > 0
            : Family(a) == Family(b);

    /// <summary>Unicode code point order (UTF-16 ordinal differs above U+FFFF: surrogates sort before U+E000).</summary>
    public static int CodePoints(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            var x = a[i];
            var y = b[i];
            if (x == y) continue;
            if (char.IsSurrogate(x) || char.IsSurrogate(y))
            {
                var cx = char.IsSurrogatePair(a, i) ? char.ConvertToUtf32(a, i) : x;
                var cy = char.IsSurrogatePair(b, i) ? char.ConvertToUtf32(b, i) : y;
                return cx.CompareTo(cy);
            }
            return x.CompareTo(y);
        }
        return a.Length.CompareTo(b.Length);
    }

    static readonly string[] TimeFormats =
    [
        "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "yyyy-MM-dd",
    ];

    public static bool TryDateTime(string s, out DateTime v) =>
        DateTime.TryParseExact(s.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out v) ||
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out v);

    /// <summary>"… +00:00" (SQL Server 121) and "…+00" / "…+05:30" (PostgreSQL) to an instant.</summary>
    public static bool TryOffset(string s, out DateTimeOffset v)
    {
        var t = s.Trim();
        // PostgreSQL prints "+00" without minutes; add them so the parser accepts it.
        var sign = Math.Max(t.LastIndexOf('+'), t.LastIndexOf('-'));
        if (sign > 10 && t.Length - sign == 3) t += ":00";
        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out v)) return true;
        if (TryDateTime(s, out var dt)) { v = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)); return true; }
        return false;
    }

    static bool TryBool(string s, out bool v)
    {
        switch (s.Trim().ToLowerInvariant())
        {
            case "1" or "true" or "t" or "yes" or "y" or "on": v = true; return true;
            case "0" or "false" or "f" or "no" or "n" or "off": v = false; return true;
            default: v = false; return false;
        }
    }

    static string Hex(string s)
    {
        var t = s.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || t.StartsWith("\\x", StringComparison.Ordinal)) t = t[2..];
        return t.ToLowerInvariant();
    }

    /// <summary>
    /// Phase D4 S11: an exact number, whatever its digits — Oracle NUMBER keeps 38 significant digits and PostgreSQL numeric
    /// more, past <see cref="decimal"/>'s 28, where two different keys would round to one and look like a duplicate.
    /// </summary>
    static bool TryNumber(string s, out ExactNumber v) => ExactNumber.TryParse(s, out v);

    /// <summary>
    /// A key part normalised once per row, so the merge compares values, not text. <paramref name="partner"/> is the other
    /// side's kind of this key column: a <see cref="ValueKind.Dynamic"/> value meets a typed partner as that type.
    /// </summary>
    public static IComparable Normalize(ValueKind kind, string text, bool padded, string column, ValueKind partner = ValueKind.Dynamic)
    {
        switch (kind)
        {
            case ValueKind.Dynamic:
                return NormalizeDynamic(text, padded, column, partner);
            case ValueKind.Text or ValueKind.PaddedText:
                return new CodePointString(padded || kind == ValueKind.PaddedText ? text.TrimEnd(' ') : text);
            case ValueKind.Integer or ValueKind.Decimal:
                return TryNumber(text, out var d) ? d : throw Bad(column, text, "a number");
            case ValueKind.Float:
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : throw Bad(column, text, "a number");
            case ValueKind.Bool:
                return TryBool(text, out var b) ? b : throw Bad(column, text, "a boolean");
            case ValueKind.Guid:
                return Guid.TryParse(text, out var g) ? new CodePointString(g.ToString("D")) : throw Bad(column, text, "a GUID");
            case ValueKind.Date or ValueKind.DateTime:
                return TryDateTime(text, out var dt) ? dt.Ticks : throw Bad(column, text, "a date/time");
            case ValueKind.DateTimeOffset:
                return TryOffset(text, out var o) ? o.UtcTicks : throw Bad(column, text, "a date/time with offset");
            case ValueKind.Time:
                return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ts) ? ts.Ticks : throw Bad(column, text, "a time");
            case ValueKind.Binary:
                return new CodePointString(Hex(text));
            default:
                throw new QuerithmException("compareKey", $"{column} cannot be a key: its type has no order both sides agree on.");
        }
    }

    /// <summary>
    /// Phase D1: a <see cref="StorageValue"/> key. Against another dynamic side: SQLite's own order under BINARY — numbers
    /// (integer and real together, by value) before text (code point) before blobs (bytes). Against a typed side: the value
    /// must be of a class that type fits, and is then that type's key.
    /// </summary>
    static IComparable NormalizeDynamic(string encoded, bool padded, string column, ValueKind partner)
    {
        if (!StorageValue.TryDecode(encoded, out var c, out var text)) throw Bad(column, encoded, "a SQLite value");
        if (partner != ValueKind.Dynamic)
        {
            if (!StorageValue.Fits(partner).Contains(c))
                throw new QuerithmException("compareKey",
                    $"Key column {column}: a SQLite {c.ToString().ToLowerInvariant()} value ('{Short(text)}') cannot match the other side's {KindName(partner)} key.");
            return Normalize(partner, c == StorageClass.Real ? Infinity(text) : text, padded, column);
        }
        return c switch
        {
            StorageClass.Integer => new DynamicKey(0, TryNumber(text, out var i) ? i : throw Bad(column, text, "an integer")),
            StorageClass.Real => new DynamicKey(0, RealKey(text) ?? throw Bad(column, text, "a real")),
            StorageClass.Text => new DynamicKey(1, new CodePointString(text)),
            _ => new DynamicKey(2, new CodePointString(Hex(text))),
        };
    }

    /// <summary>A real's round-trip text as an exact number (it then orders exactly against integers), or an infinity.</summary>
    static IComparable? RealKey(string text) => text switch
    {
        "Inf" => double.PositiveInfinity,
        "-Inf" => double.NegativeInfinity,
        _ => TryNumber(text, out var n) ? n : null,
    };

    /// <summary>A kind as a user reads it in a message.</summary>
    public static string KindName(ValueKind k) => k switch
    {
        ValueKind.Text => "text",
        ValueKind.PaddedText => "fixed-length text",
        ValueKind.Integer => "integer",
        ValueKind.Decimal => "decimal",
        ValueKind.Float => "floating-point",
        ValueKind.Bool => "boolean",
        ValueKind.Guid => "GUID",
        ValueKind.Date => "date",
        ValueKind.DateTime => "date and time",
        ValueKind.DateTimeOffset => "date and time with offset",
        ValueKind.Time => "time",
        ValueKind.Binary => "binary",
        ValueKind.Dynamic => "SQLite",
        _ => "unordered",
    };

    static string Short(string text) => text.Length > 40 ? text[..40] + "…" : text;

    static QuerithmException Bad(string column, string text, string what) =>
        new("compareKey", $"Key column {column}: '{(text.Length > 40 ? text[..40] + "…" : text)}' is not {what}.");

    public static int CompareKeys(IComparable[] a, IComparable[] b)
    {
        for (var i = 0; i < a.Length; i++)
        {
            var c = Compare(a[i], b[i]);
            if (c != 0) return c;
        }
        return 0;
    }

    internal static int Compare(IComparable x, IComparable y)
    {
        if (x.GetType() == y.GetType()) return x.CompareTo(y);
        // Mixed numeric representations of one family (exact vs double).
        if (x is ExactNumber dx && y is double dy) return dx.ToDouble().CompareTo(dy);
        if (x is double ex && y is ExactNumber ey) return ex.CompareTo(ey.ToDouble());
        return string.CompareOrdinal(x.ToString(), y.ToString());
    }

    /// <summary>Non-key values: equal after normalising the type's text form (scale, case of hex, padding, tolerance).</summary>
    public static bool ValuesEqual(ValueKind ks, ValueKind kt, string? a, string? b, DataCompareOptions o)
    {
        if (a == null || b == null) return a == null && b == null;
        // A dynamic (SQLite) value carries its class tag: its text equals a typed value's only once decoded.
        if (ks == ValueKind.Dynamic || kt == ValueKind.Dynamic) return (ks == kt && a == b) || DynamicEqual(ks, kt, a, b, o);
        if (a == b) return true;
        var fs = Family(ks);
        var ft = Family(kt);
        if (fs == "number" && ft == "number")
        {
            if (ks == ValueKind.Float || kt == ValueKind.Float)
            {
                if (!double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) || !double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                    return false;
                if (x == y) return true;
                return Math.Abs(x - y) <= o.FloatEpsilon * Math.Max(1, Math.Max(Math.Abs(x), Math.Abs(y)));
            }
            return TryNumber(a, out var p) && TryNumber(b, out var q) && p == q;
        }
        if (ks == ValueKind.Bool || kt == ValueKind.Bool)
            return TryBool(a, out var p) && TryBool(b, out var q) ? p == q : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (ks == ValueKind.Guid || kt == ValueKind.Guid)
            return Guid.TryParse(a, out var p) && Guid.TryParse(b, out var q) ? p == q : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (ks == ValueKind.Binary || kt == ValueKind.Binary) return Hex(a) == Hex(b);
        if (ks == ValueKind.DateTimeOffset || kt == ValueKind.DateTimeOffset)
            return TryOffset(a, out var p) && TryOffset(b, out var q) && Math.Abs((p.UtcDateTime - q.UtcDateTime).TotalMilliseconds) <= o.TimeToleranceMs;
        if (fs == "datetime" && ft == "datetime")
            return TryDateTime(a, out var p) && TryDateTime(b, out var q) && Math.Abs((p - q).TotalMilliseconds) <= o.TimeToleranceMs;
        if (ks == ValueKind.Time && kt == ValueKind.Time)
            return TimeSpan.TryParse(a, CultureInfo.InvariantCulture, out var p) && TimeSpan.TryParse(b, CultureInfo.InvariantCulture, out var q) &&
                   Math.Abs((p - q).TotalMilliseconds) <= o.TimeToleranceMs;
        if (o.TrimCharPadding && (ks == ValueKind.PaddedText || kt == ValueKind.PaddedText)) { a = a.TrimEnd(' '); b = b.TrimEnd(' '); }
        return string.Equals(a, b, o.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// Phase D1: a <see cref="StorageValue"/> on either side. Two SQLite values are equal as SQLite's IS (BINARY) sees them:
    /// numbers by value (an integer and a real of one value are equal; reals within the float tolerance), text by its
    /// characters, blobs by their bytes, and values of different classes never. Against a typed value, the SQLite value
    /// is that of its class's kind; a blob and a non-binary value are never equal.
    /// </summary>
    static bool DynamicEqual(ValueKind ks, ValueKind kt, string a, string b, DataCompareOptions o)
    {
        StorageClass? ca = null, cb = null;
        if (ks == ValueKind.Dynamic) { if (!StorageValue.TryDecode(a, out var x, out a)) return false; ca = x; ks = StorageValue.KindOf(x); }
        if (kt == ValueKind.Dynamic) { if (!StorageValue.TryDecode(b, out var y, out b)) return false; cb = y; kt = StorageValue.KindOf(y); }
        if (ca != null && cb != null && Family(ks) != Family(kt)) return false;
        // Against a typed column, a value of a class that type fits is that type's value (SQLite keeps dates and times as
        // text): '2024-01-05 10:00:00' equals SQL Server's 2024-01-05 10:00:00.000, as it does as a key.
        if (ca != null && cb == null && StorageValue.Fits(kt).Contains(ca.Value)) ks = kt;
        else if (cb != null && ca == null && StorageValue.Fits(ks).Contains(cb.Value)) kt = ks;
        if ((ks == ValueKind.Binary) != (kt == ValueKind.Binary)) return false;
        // SQLite prints the infinities Inf / -Inf; .NET (and PostgreSQL) read Infinity.
        if (ca == StorageClass.Real) a = Infinity(a);
        if (cb == StorageClass.Real) b = Infinity(b);
        return ValuesEqual(ks, kt, a, b, o);
    }

    static string Infinity(string real) => real switch { "Inf" => "Infinity", "-Inf" => "-Infinity", _ => real };

    /// <summary>
    /// Phase D1: the storage class (and its text) a typed value of another engine is written as into a dynamic (SQLite)
    /// column: integers that fit 64 bits as integers, other numbers as reals while they keep every digit (15), booleans as
    /// 1 / 0, binary as a blob, and everything else (or a number too long for a real) as text.
    /// </summary>
    public static (StorageClass Class, string Text) StorageClassFor(ValueKind kind, string text)
    {
        var t = text.Trim();
        switch (kind)
        {
            case ValueKind.Integer or ValueKind.Decimal or ValueKind.Float:
                if (long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return (StorageClass.Integer, l.ToString(CultureInfo.InvariantCulture));
                if (kind == ValueKind.Float && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
                    return (StorageClass.Real, double.IsPositiveInfinity(f) ? "Inf" : double.IsNegativeInfinity(f) ? "-Inf" : f.ToString("R", CultureInfo.InvariantCulture));
                if (t.Count(char.IsAsciiDigit) <= 15 && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
                    return (StorageClass.Real, d.ToString("R", CultureInfo.InvariantCulture));
                return (StorageClass.Text, text);
            case ValueKind.Bool:
                return TryBool(t, out var b) ? (StorageClass.Integer, b ? "1" : "0") : (StorageClass.Text, text);
            case ValueKind.Binary:
                return (StorageClass.Blob, "0x" + Hex(t));
            default:
                return (StorageClass.Text, text);
        }
    }
}

/// <summary>Phase D1: a SQLite key part ordered by its storage class's rank first (numbers, text, blobs), then by value.</summary>
public readonly record struct DynamicKey(int Rank, IComparable Value) : IComparable
{
    public int CompareTo(object? obj) => obj is DynamicKey o ? Rank != o.Rank ? Rank.CompareTo(o.Rank) : KeyComparers.Compare(Value, o.Value) : 1;
    public override string ToString() => Value.ToString() ?? "";
}

/// <summary>
/// A decimal number of any length as <c>Mantissa × 10^Exponent</c>, trailing zeros removed (1.50 and 1.5 are one value):
/// compared exactly, never through a binary or 28-digit type.
/// </summary>
public readonly record struct ExactNumber(System.Numerics.BigInteger Mantissa, int Exponent) : IComparable
{
    /// <summary>[sign] digits [. digits] [e [sign] digits], surrounding blanks allowed; at most 1,000 digits.</summary>
    public static bool TryParse(string text, out ExactNumber value)
    {
        value = default;
        var s = text.AsSpan().Trim();
        if (s.IsEmpty || s.Length > 1100) return false;
        var i = 0;
        var negative = false;
        if (s[0] is '+' or '-') { negative = s[0] == '-'; i++; }
        // Up to 19 significant digits accumulate in a ulong (every key and value of the usual numeric types); only a longer
        // mantissa goes through text and BigInteger. 600k decimal(10,2)-shaped cells: 87 ms through BigInteger every time
        // (decimal.TryParse: 35 ms), 380 ms before the JIT warmed up; see STATUS.md, cross-check 2026-11-14.
        ulong small = 0;
        var significant = 0;
        System.Text.StringBuilder? digits = null;
        var fraction = 0;
        var seenPoint = false;
        var any = false;
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsAsciiDigit(c))
            {
                any = true;
                if (seenPoint) fraction++;
                if (digits != null) digits.Append(c);
                else if (small == 0 && c == '0') { } // a leading zero adds nothing
                else if (significant < 19) { small = small * 10 + (ulong)(c - '0'); significant++; }
                else digits = new System.Text.StringBuilder(s.Length).Append(small.ToString(CultureInfo.InvariantCulture)).Append(c);
            }
            else if (c == '.' && !seenPoint) seenPoint = true;
            else break;
        }
        if (!any) return false;
        var exponent = 0;
        if (i < s.Length)
        {
            if (s[i] is not ('e' or 'E')) return false;
            if (!int.TryParse(s[(i + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || Math.Abs(exponent) > 100_000) return false;
        }
        var e = exponent - fraction;
        System.Numerics.BigInteger m;
        if (digits == null)
        {
            if (small == 0) e = 0;
            else
                while (small % 10 == 0) { small /= 10; e++; }
            m = small;
        }
        else
        {
            m = System.Numerics.BigInteger.Parse(digits.ToString(), NumberStyles.None, CultureInfo.InvariantCulture);
            while (m % 10 == 0) { m /= 10; e++; } // never zero: it holds 20 significant digits
        }
        value = new ExactNumber(negative ? -m : m, e);
        return true;
    }

    public int CompareTo(object? obj)
    {
        if (obj is not ExactNumber o) return 1;
        if (Mantissa.Sign != o.Mantissa.Sign) return Mantissa.Sign.CompareTo(o.Mantissa.Sign);
        if (Mantissa.IsZero) return 0;
        // Same sign: align the exponents (scale the one with the larger exponent up).
        var (a, b) = Exponent >= o.Exponent
            ? (Mantissa * System.Numerics.BigInteger.Pow(10, Exponent - o.Exponent), o.Mantissa)
            : (Mantissa, o.Mantissa * System.Numerics.BigInteger.Pow(10, o.Exponent - Exponent));
        return a.CompareTo(b);
    }

    public double ToDouble() => double.Parse(ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    public override string ToString() => $"{Mantissa.ToString(CultureInfo.InvariantCulture)}E{Exponent.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>A string ordered by Unicode code point (the order of BIN2 and COLLATE "C").</summary>
public readonly record struct CodePointString(string Value) : IComparable
{
    public int CompareTo(object? obj) => obj is CodePointString o ? KeyComparers.CodePoints(Value, o.Value) : 1;
    public override string ToString() => Value;
}
