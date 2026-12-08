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

    /// <summary>
    /// A date/time as ticks from 0001-01-01 (DateTime's): one <see cref="DateTime"/> can read, or a year before 1 in
    /// Oracle's signed form (<c>-YYYY-MM-DD[ HH:MI:SS[.F…]]</c>, SYYYY: −1 is 1 BC and no year 0 is ever printed) as
    /// negative ticks back from 0001-01-01, counted as Oracle's date arithmetic counts them (Julian leap years and a year 0
    /// between −0001 and 0001) — so BC keys sort before AD ones, by value, as the server orders them. Oracle's −4712 alone
    /// has no 29 February: its first two months sit one day early here, which keeps their order. (AD dates before 1582 are DateTime's proleptic Gregorian days: the same order, but a Julian
    /// leap day such as 1500-02-29 is not read; OPEN-ITEMS.)
    /// </summary>
    public static bool TryTicks(string s, out long ticks)
    {
        if (TryDateTime(s, out var dt)) { ticks = dt.Ticks; return true; }
        return TrySignedYearTicks(s, out ticks);
    }

    static bool TrySignedYearTicks(string text, out long ticks)
    {
        ticks = 0;
        var s = text.Trim();
        if (s.Length < 11 || s[0] != '-') return false;
        var i = 1;
        long year = 0;
        var yearDigits = 0;
        // SYYYY: four digits (Oracle's first year is −4712), so the day count never overflows.
        while (i < s.Length && char.IsAsciiDigit(s[i]) && yearDigits < 5) { year = year * 10 + (s[i] - '0'); i++; yearDigits++; }
        if (yearDigits != 4 || year == 0) return false;
        int Two(ref int at, char before)
        {
            if (at + 3 > s.Length || s[at] != before || !char.IsAsciiDigit(s[at + 1]) || !char.IsAsciiDigit(s[at + 2])) return -1;
            var v = (s[at + 1] - '0') * 10 + (s[at + 2] - '0');
            at += 3;
            return v;
        }
        var month = Two(ref i, '-');
        var day = Two(ref i, '-');
        if (month is < 1 or > 12 || day < 1 || day > 31) return false;
        int hour = 0, minute = 0, second = 0;
        long fraction = 0;
        if (i < s.Length)
        {
            if (s[i] is not (' ' or 'T')) return false;
            var at = i;
            hour = Two(ref at, s[i]);
            minute = Two(ref at, ':');
            second = Two(ref at, ':');
            if (hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59) return false;
            if (at < s.Length)
            {
                if (s[at] != '.') return false;
                var digits = 0;
                for (at++; at < s.Length; at++, digits++)
                {
                    if (!char.IsAsciiDigit(s[at]) || digits >= 9) return false;
                    if (digits < 7) fraction = fraction * 10 + (s[at] - '0'); // ticks are 100 ns, as DateTime's text form keeps
                }
                if (digits == 0) return false;
                for (var d = Math.Min(digits, 7); d < 7; d++) fraction *= 10;
            }
        }
        // Oracle dates before 1582 are Julian (every fourth year a leap year) and its SYYYY −Y counts as the astronomical
        // year −Y: −0004 has a 29 February, −0001 has none, and 0001-01-01 is 367 days after −0001-12-31 (a year 0 lies
        // between; measured on the 23ai fixture). Days are counted that way, so −0100-02-29 is a day of its own.
        var y = -year;
        if (day > JulianDaysIn(y, month)) return false;
        ticks = (JulianDays(y, month, day) - JulianDays(1, 1, 1)) * TimeSpan.TicksPerDay
                + ((hour * 60L + minute) * 60 + second) * TimeSpan.TicksPerSecond + fraction;
        return true;
    }

    static int JulianDaysIn(long astronomicalYear, int month) => month switch
    {
        2 => ((astronomicalYear % 4) + 4) % 4 == 0 ? 29 : 28,
        4 or 6 or 9 or 11 => 30,
        _ => 31,
    };

    /// <summary>Days of a Julian calendar date from 1 March of the astronomical year 0 (a four-year cycle of 1,461 days).</summary>
    static long JulianDays(long astronomicalYear, int month, int day)
    {
        var y = month <= 2 ? astronomicalYear - 1 : astronomicalYear;
        var era = (y >= 0 ? y : y - 3) / 4;
        var yoe = y - era * 4;
        var doy = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
        return era * 1461 + yoe * 365 + doy;
    }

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

    /// <summary>A key part normalised once per row, so the merge compares values, not text.</summary>
    public static IComparable Normalize(ValueKind kind, string text, bool padded, string column)
    {
        switch (kind)
        {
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
                return TryTicks(text, out var dt) ? dt : throw Bad(column, text, "a date/time");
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

    static int Compare(IComparable x, IComparable y)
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
            return TryTicks(a, out var p) && TryTicks(b, out var q) && Math.Abs(TimeSpan.FromTicks(p - q).TotalMilliseconds) <= o.TimeToleranceMs;
        if (ks == ValueKind.Time && kt == ValueKind.Time)
            return TimeSpan.TryParse(a, CultureInfo.InvariantCulture, out var p) && TimeSpan.TryParse(b, CultureInfo.InvariantCulture, out var q) &&
                   Math.Abs((p - q).TotalMilliseconds) <= o.TimeToleranceMs;
        if (o.TrimCharPadding && (ks == ValueKind.PaddedText || kt == ValueKind.PaddedText)) { a = a.TrimEnd(' '); b = b.TrimEnd(' '); }
        return string.Equals(a, b, o.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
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
