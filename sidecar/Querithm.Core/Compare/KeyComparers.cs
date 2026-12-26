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

    /// <summary>
    /// A date/time as its label; a text with "Z" or an offset as its UTC time, never this computer's local time (QA
    /// 2026-12-09: SQLite's ISO text with "Z" keyed differently on each machine).
    /// </summary>
    public static bool TryDateTime(string s, out DateTime v) =>
        DateTime.TryParseExact(s.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out v) ||
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out v);

    /// <summary>
    /// A date/time label as a number that orders labels by value: <c>[-]YYYY-MM-DD[ HH:MI:SS[.F…]]</c> (Oracle's SYYYY: −1 is
    /// 1 BC, up to 9 fractional digits, 100 ns kept) or anything <see cref="DateTime"/> reads. Days are counted as Oracle
    /// counts them (measured on the 23ai fixture): before 1582-10-15 in the Julian calendar — every fourth year a leap year,
    /// so 1500-02-29 and −0100-02-29 are days of their own — with SYYYY −Y as the astronomical year −Y (a year 0 lies
    /// between −0001 and 0001), and from 1582-10-15 on in the Gregorian one. The two meet without a gap: a label another
    /// engine may hold for 1582-10-05…14 (proleptic Gregorian) gets a day of its own just before 1582-10-15, so no two
    /// labels share a value. The number is only compared (keys, the time tolerance of values), never shown.
    /// </summary>
    public static bool TryTicks(string s, out long ticks)
    {
        if (TryLabelTicks(s, out ticks)) return true;
        // A label with "Z" or a numeric offset: the label minus the offset, as an offset key reads it. DateTime moved
        // "0001-01-01T00:00:00+06:00" into the same day and refused "9999-12-31T23:00:00-06:00" (OPEN-ITEMS 2026-12-09).
        if (TryShifted(s.Trim(), out ticks)) return true;
        return TryDateTime(s, out var dt) && FromLabel(dt.Year, dt.Month, dt.Day, dt.TimeOfDay.Ticks, out ticks);
    }

    /// <summary>The label form alone (<see cref="TryLabel"/>), nothing <see cref="DateTime"/> reads.</summary>
    static bool TryLabelTicks(string s, out long ticks)
    {
        ticks = 0;
        if (TryLabel(s, out var year, out var month, out var day, out var time))
        {
            // 23:59:59.99999995 rounds to the next day: the next day of the label's own calendar (Oracle's 1582-10-04 is
            // followed by 1582-10-15), not the next number.
            if (time >= TimeSpan.TicksPerDay)
            {
                // An "end of time" 9999-12-31 23:59:59.999999999 has no next day: the last tick, as SQL Server's
                // datetime2(7) holds that value (9999-12-31 23:59:59.9999999).
                if (year == 9999 && month == 12 && day == 31) time = TimeSpan.TicksPerDay - 1;
                else
                {
                    if (!NextDay(ref year, ref month, ref day)) return false;
                    time -= TimeSpan.TicksPerDay;
                }
            }
            return FromLabel(year, month, day, time, out ticks);
        }
        return false;
    }

    static readonly long GregorianStartTicks = new DateTime(1582, 10, 15).Ticks;

    static bool NextDay(ref long year, ref int month, ref int day)
    {
        if (year == 1582 && month == 10 && day == 4) { day = 15; return true; }
        var gregorian = year > 1582 || (year == 1582 && (month > 10 || (month == 10 && day >= 15)));
        var last = gregorian ? DateTime.DaysInMonth((int)year, month) : JulianDaysIn(year, month);
        if (day > last) return false; // no such day (2023-02-29)
        if (day < last) { day++; return true; }
        day = 1;
        if (month < 12) { month++; return true; }
        month = 1;
        year++; // astronomical years, as TryLabel gives them: Oracle's day count has a year 0 between −0001 and 0001
        return true;
    }

    static bool FromLabel(long astronomicalYear, int month, int day, long time, out long ticks)
    {
        ticks = 0;
        if (astronomicalYear > 1582 || (astronomicalYear == 1582 && (month > 10 || (month == 10 && day >= 15))))
        {
            if (astronomicalYear > 9999 || day > DateTime.DaysInMonth((int)astronomicalYear, month)) return false;
            ticks = new DateTime((int)astronomicalYear, month, day).Ticks + time;
            return true;
        }
        if (day > JulianDaysIn(astronomicalYear, month)) return false;
        ticks = GregorianStartTicks + (JulianDays(astronomicalYear, month, day) - JulianDays(1582, 10, 15)) * TimeSpan.TicksPerDay + time;
        return true;
    }

    /// <summary>
    /// <c>[-]YYYY-MM-DD[( |T)HH:MI:SS[.F…]]</c>, nothing around it: the year as an astronomical year (SYYYY −Y is −Y; four
    /// digits, Oracle's first year being −4712, so nothing overflows) and the time of day in ticks (at most 9 fractional
    /// digits, rounded to the 100 ns tick). Anything else is left to <see cref="DateTime"/>.
    /// </summary>
    static bool TryLabel(string text, out long astronomicalYear, out int month, out int day, out long time)
    {
        astronomicalYear = 0;
        month = day = 0;
        time = 0;
        var s = text.Trim();
        var i = s.Length > 0 && s[0] == '-' ? 1 : 0;
        long year = 0;
        var yearDigits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]) && yearDigits < 5) { year = year * 10 + (s[i] - '0'); i++; yearDigits++; }
        if (yearDigits != 4 || year == 0) return false;
        int Two(ref int at, char before)
        {
            if (at + 3 > s.Length || s[at] != before || !char.IsAsciiDigit(s[at + 1]) || !char.IsAsciiDigit(s[at + 2])) return -1;
            var v = (s[at + 1] - '0') * 10 + (s[at + 2] - '0');
            at += 3;
            return v;
        }
        month = Two(ref i, '-');
        day = Two(ref i, '-');
        if (month is < 1 or > 12 || day is < 1 or > 31) return false;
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
                long nanos = 0;
                for (at++; at < s.Length; at++, digits++)
                {
                    if (!char.IsAsciiDigit(s[at]) || digits >= 9) return false;
                    nanos = nanos * 10 + (s[at] - '0');
                }
                if (digits == 0) return false;
                for (var d = digits; d < 9; d++) nanos *= 10;
                // Ticks are 100 ns: rounded, as DateTime reads 8 or 9 digits and as SQL Server's datetime2(7) stores them
                // (an Oracle TIMESTAMP(9) value synced there comes back rounded); a carry into the next second adds up.
                fraction = (nanos + 50) / 100;
            }
        }
        astronomicalYear = s[0] == '-' ? -year : year;
        time = ((hour * 60L + minute) * 60 + second) * TimeSpan.TicksPerSecond + fraction;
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

    /// <summary>
    /// A date/time with a numeric offset as its instant, in <see cref="TryTicks"/>' numbers (so a year before 1 or a Julian
    /// leap day reads too): the label minus the offset — "… +05:30" (Oracle's TZR, SQL Server 121), "…+05:30" / "…+05"
    /// (PostgreSQL), "Z", "UTC" or "GMT". Without an offset the label is taken as UTC. Null with the reason when the text
    /// names a time zone region (Oracle's "Europe/Paris"): its offset on that day is not in the text.
    /// </summary>
    /// <param name="julian">Both sides count days as Oracle does (<see cref="Shift"/>).</param>
    internal static bool TryInstantTicks(string s, out long ticks, out string? why, bool julian = false)
    {
        ticks = 0;
        why = null;
        var t = s.Trim();
        var space = t.LastIndexOf(' ');
        if (space > 0 && t.IndexOf(' ') != space)
        {
            // "label time tail": the tail is an offset or a region.
            var (label, tail) = (t[..space], t[(space + 1)..]);
            if (OffsetSeconds(tail) is { } m) return TryTicks(label, out var local) && Shift(local, m, julian, out ticks);
            if (tail.Any(char.IsAsciiLetter) && tail is not ("BC" or "AD") && TryTicks(label, out _))
            {
                why = $"its time zone is a region ({(tail.Length > 40 ? tail[..40] + "…" : tail)}), whose offset on that day the text does not give: key on SYS_EXTRACT_UTC(column) in a custom query";
                return false;
            }
        }
        if (TryShifted(t, out ticks, julian)) return true;
        if (TryTicks(t, out var utc)) { ticks = utc; return true; }
        if (TryOffset(t, out var o)) return FromLabel(o.UtcDateTime.Year, o.UtcDateTime.Month, o.UtcDateTime.Day, o.UtcDateTime.TimeOfDay.Ticks, out ticks);
        return false;
    }

    /// <summary>
    /// "label offset", "label+05:30" (no space, PostgreSQL) or "labelZ" as the label's number minus the offset (no
    /// <see cref="DateTime"/> range: the first and last days of the calendar shift like any other). One offset after a plain
    /// label: text with more of them is no date.
    /// </summary>
    static bool TryShifted(string t, out long ticks, bool julian = false)
    {
        ticks = 0;
        var space = t.LastIndexOf(' ');
        if (space > 0 && t.IndexOf(' ') != space && OffsetSeconds(t[(space + 1)..]) is { } m && TryLabelTicks(t[..space], out var local))
            return Shift(local, m, julian, out ticks);
        var sign = Math.Max(t.LastIndexOf('+'), t.LastIndexOf('-'));
        if (sign > 10 && OffsetSeconds(t[sign..]) is { } pm && TryLabelTicks(t[..sign], out var pl)) return Shift(pl, pm, julian, out ticks);
        if (t.Length > 1 && t.EndsWith('Z') && TryLabelTicks(t[..^1], out var z)) { ticks = z; return true; }
        return false;
    }

    /// <summary>
    /// The label's instant: the label's number minus the offset. Across the 1582 switch this is the proleptic arithmetic
    /// SQL Server and PostgreSQL use (labels 1582-10-05…14 are days of their own). With <paramref name="julian"/>, Oracle on
    /// both sides, the day after 1582-10-04 is 1582-10-15: an offset that crosses the switch steps over the ten days between,
    /// so 1582-10-15 02:00 +05:00 is 1582-10-04 21:00 UTC, as the server orders it. Between Oracle and another engine such keys
    /// have two orders, and the compare stops as out of order rather than pair rows wrongly.
    /// </summary>
    static bool Shift(long local, int offsetSeconds, bool julian, out long ticks)
    {
        ticks = local - offsetSeconds * TimeSpan.TicksPerSecond;
        if (!julian) return true;
        const long skipped = 10 * TimeSpan.TicksPerDay; // the labels 1582-10-05…14, which have numbers here
        if (local >= GregorianStartTicks && ticks < GregorianStartTicks) ticks -= skipped;
        else if (local < GregorianStartTicks - skipped && ticks >= GregorianStartTicks - skipped) ticks += skipped;
        return true;
    }

    /// <summary>
    /// "+HH:MM", "-HH:MM", "+HHMM", "+HH", "+HH:MM:SS" / "+HHMMSS" (PostgreSQL's local mean time offsets of old dates, as
    /// "1800-01-01 00:00:00+00:53:28", QA 2026-12-09), "Z", "UTC", "GMT" as seconds east of UTC; null for anything else.
    /// </summary>
    internal static int? OffsetSeconds(string tail)
    {
        if (tail is "Z" or "UTC" or "GMT" or "+00:00" or "-00:00") return 0;
        if (tail.Length < 3 || tail[0] is not ('+' or '-') || !char.IsAsciiDigit(tail[1]) || !char.IsAsciiDigit(tail[2])) return null;
        var hours = (tail[1] - '0') * 10 + (tail[2] - '0');
        var rest = tail[3..];
        var colons = rest.StartsWith(':');
        int Two(ref string r)
        {
            // One form throughout: "+05:30:28" or "+053028", never "+05:3028".
            if (colons != r.StartsWith(':')) return -1;
            if (colons) r = r[1..];
            if (r.Length < 2 || !char.IsAsciiDigit(r[0]) || !char.IsAsciiDigit(r[1])) return -1;
            var n = (r[0] - '0') * 10 + (r[1] - '0');
            r = r[2..];
            return n;
        }
        var minutes = rest.Length == 0 ? 0 : Two(ref rest);
        var seconds = rest.Length == 0 ? 0 : Two(ref rest);
        if (minutes < 0 || seconds < 0 || rest.Length != 0 || hours > 18 || minutes > 59 || seconds > 59) return null;
        var total = (hours * 60 + minutes) * 60 + seconds;
        return tail[0] == '-' ? -total : total;
    }

    /// <summary>
    /// A TIME value as signed ticks: <c>[-]H+:MM[:SS[.F…]]</c>, nothing around it but blanks — hours past 23 (MySQL / TiDB TIME
    /// spans ±838:59:59, PostgreSQL's time reaches 24:00:00), at most 9 fractional digits rounded to the 100 ns tick as
    /// <see cref="TryLabel"/> rounds them. <see cref="TimeSpan"/>'s parser read "24:00:00" as 24 days and refused
    /// "100:30:00" and 9 fractional digits (OPEN-ITEMS 2026-12-09).
    /// </summary>
    internal static bool TryTimeTicks(string text, out long ticks)
    {
        ticks = 0;
        var s = text.AsSpan().Trim();
        var i = s.Length > 0 && s[0] == '-' ? 1 : 0;
        var negative = i == 1;
        long hours = 0;
        var hourDigits = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            if (++hourDigits > 9) return false;
            hours = hours * 10 + (s[i] - '0');
            i++;
        }
        if (hourDigits == 0) return false;
        int Two(ReadOnlySpan<char> t, ref int at)
        {
            if (at + 3 > t.Length || t[at] != ':' || !char.IsAsciiDigit(t[at + 1]) || !char.IsAsciiDigit(t[at + 2])) return -1;
            var v = (t[at + 1] - '0') * 10 + (t[at + 2] - '0');
            at += 3;
            return v;
        }
        var minutes = Two(s, ref i);
        if (minutes is < 0 or > 59) return false;
        var seconds = 0;
        long fraction = 0;
        if (i < s.Length)
        {
            seconds = Two(s, ref i);
            if (seconds is < 0 or > 59) return false;
            if (i < s.Length)
            {
                if (s[i] != '.') return false;
                var digits = 0;
                long nanos = 0;
                for (i++; i < s.Length; i++, digits++)
                {
                    if (!char.IsAsciiDigit(s[i]) || digits >= 9) return false;
                    nanos = nanos * 10 + (s[i] - '0');
                }
                if (digits == 0) return false;
                for (var d = digits; d < 9; d++) nanos *= 10;
                fraction = (nanos + 50) / 100;
            }
        }
        var value = ((hours * 60 + minutes) * 60 + seconds) * TimeSpan.TicksPerSecond + fraction;
        ticks = negative ? -value : value;
        return true;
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
    public static IComparable Normalize(ValueKind kind, string text, bool padded, string column, ValueKind partner = ValueKind.Dynamic, bool julian = false)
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
                return TryTicks(text, out var dt) ? dt : throw Bad(column, text, "a date/time");
            case ValueKind.DateTimeOffset:
                return TryInstantTicks(text, out var o, out var why, julian) ? o
                    : why != null ? throw new QuerithmException("compareKey", $"Key column {column} cannot be compared: {why}.")
                    : throw Bad(column, text, "a date/time with offset");
            case ValueKind.Time:
                return TryTimeTicks(text, out var ts) ? ts : throw Bad(column, text, "a time");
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
    /// <param name="julian">Both sides count days as Oracle does (<see cref="Shift"/>).</param>
    public static bool ValuesEqual(ValueKind ks, ValueKind kt, string? a, string? b, DataCompareOptions o, bool julian = false)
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
            return TryInstantTicks(a, out var p, out _, julian) && TryInstantTicks(b, out var q, out _, julian) && Math.Abs(TimeSpan.FromTicks(p - q).TotalMilliseconds) <= o.TimeToleranceMs;
        if (fs == "datetime" && ft == "datetime")
            return TryTicks(a, out var p) && TryTicks(b, out var q) && Math.Abs(TimeSpan.FromTicks(p - q).TotalMilliseconds) <= o.TimeToleranceMs;
        if (ks == ValueKind.Time && kt == ValueKind.Time)
            return TryTimeTicks(a, out var p) && TryTimeTicks(b, out var q) && Math.Abs(TimeSpan.FromTicks(p - q).TotalMilliseconds) <= o.TimeToleranceMs;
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
