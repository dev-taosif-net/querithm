using System.Data;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Compare;
using Querithm.Providers.MySql;
using Querithm.Providers.Postgres;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>Data compare without a server: key order and value normalisation, the merge join, and each engine's rules.</summary>
public class DataCompareTests
{
    static readonly DataCompareOptions O = new();

    // ------------------------------------------------------------------ key order

    [Fact]
    public void Text_keys_sort_by_code_point_like_bin2_and_collate_c()
    {
        string[] words = ["a", "B", "c", "Zeta", "alpha", "Ärger", "zz", "_x", "0", "€", "\U0001F600", ""];
        var sorted = words.OrderBy(w => (IComparable)KeyComparers.Normalize(ValueKind.Text, w, false, "w"), Comparer<IComparable>.Create((a, b) => a.CompareTo(b))).ToArray();
        // Code point order: digits, upper case, underscore, lower case, then Ä, €, the private-use U+E000 and the emoji (U+1F600) last.
        Assert.Equal(["0", "B", "Zeta", "_x", "a", "alpha", "c", "zz", "Ärger", "€", "", "\U0001F600"], sorted);
        Assert.True(string.CompareOrdinal("\U0001F600", "") < 0); // UTF-16 ordinal would get this one wrong
    }

    [Fact]
    public void Padded_engines_ignore_trailing_spaces_in_text_keys()
    {
        var a = KeyComparers.Normalize(ValueKind.Text, "ab  ", padded: true, "k");
        var b = KeyComparers.Normalize(ValueKind.Text, "ab", padded: true, "k");
        Assert.Equal(0, a.CompareTo(b));
        Assert.NotEqual(0, KeyComparers.Normalize(ValueKind.Text, "ab  ", false, "k").CompareTo(KeyComparers.Normalize(ValueKind.Text, "ab", false, "k")));
        Assert.Equal(0, KeyComparers.Normalize(ValueKind.PaddedText, "ab  ", false, "k").CompareTo(b));
    }

    [Fact]
    public void Guid_keys_compare_by_canonical_text_whatever_the_case()
    {
        var upper = KeyComparers.Normalize(ValueKind.Guid, "6F9619FF-8B86-D011-B42D-00C04FC964FF", false, "g");
        var lower = KeyComparers.Normalize(ValueKind.Guid, "6f9619ff-8b86-d011-b42d-00c04fc964ff", false, "g");
        Assert.Equal(0, upper.CompareTo(lower));
        // Text order, not SQL Server's byte order (which compares the last six bytes first).
        var a = KeyComparers.Normalize(ValueKind.Guid, "00000000-0000-0000-0000-000000000001", false, "g");
        var b = KeyComparers.Normalize(ValueKind.Guid, "00000001-0000-0000-0000-000000000000", false, "g");
        Assert.True(a.CompareTo(b) < 0);
    }

    /// <summary>
    /// Oracle prints a year before 1 signed (SYYYY). Such a DATE / TIMESTAMP key orders by value before every AD one;
    /// before, it was "not a date/time" and the compare stopped midway. Days follow Oracle as measured on the 23ai fixture:
    /// Julian leap years, SYYYY −Y as the astronomical year −Y (−0004-02-29 exists, −0001-02-29 is ORA-01839), and 367 days
    /// from −0001-12-31 to 0001-01-01.
    /// </summary>
    [Fact]
    public void BC_dates_order_by_value_before_AD_ones_and_compare_within_the_tolerance()
    {
        string[] chronological =
        [
            "-4712-01-01 00:00:00", "-0100-03-04 05:06:07", "-0100-03-04 05:06:07.25", "-0004-02-29 00:00:00", "-0004-03-01 00:00:00",
            "-0001-12-31 23:59:59.999999999", "0001-01-01 00:00:00", "0100-03-04 05:06:07", "2026-01-02 03:04:05.123456",
        ];
        var keys = chronological.Select(t => KeyComparers.Normalize(ValueKind.DateTime, t, false, "d")).ToList();
        for (var i = 1; i < keys.Count; i++) Assert.True(KeyComparers.CompareKeys([keys[i - 1]], [keys[i]]) < 0, $"{chronological[i - 1]} < {chronological[i]}");
        Assert.Equal(0, KeyComparers.CompareKeys([KeyComparers.Normalize(ValueKind.DateTime, "-0100-03-04 05:06:07.250", false, "d")], [keys[2]]));
        Assert.True(KeyComparers.TryTicks("-0004-02-29", out var leap));
        Assert.True(KeyComparers.TryTicks("-0004-03-01", out var march));
        Assert.Equal(TimeSpan.TicksPerDay, march - leap);
        Assert.True(KeyComparers.TryTicks("0001-01-01", out var ad1));
        Assert.True(KeyComparers.TryTicks("-0001-12-31 00:00:00", out var bc1));
        Assert.Equal(367 * TimeSpan.TicksPerDay, ad1 - bc1); // Oracle: TO_DATE('0001-01-01') - TO_DATE('-0001-12-31') = 367
        // Julian, not Gregorian: −0100 has a 29 February the Gregorian calendar lacks. Before, it read as 1 March and the
        // two keys collided.
        Assert.True(KeyComparers.TryTicks("-0100-02-29", out var julianLeap));
        Assert.True(KeyComparers.TryTicks("-0100-03-01", out var julianMarch));
        Assert.Equal(TimeSpan.TicksPerDay, julianMarch - julianLeap);
        Assert.False(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "-0100-02-29", "-0100-03-01", O));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "-0100-03-04 05:06:07.000000001", "-0100-03-04 05:06:07.000000009", O));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "-0100-03-04 05:06:07", "0100-03-04 05:06:07", O));
        foreach (var bad in new[] { "-0000-01-01", "-0100-13-01", "-0100-03-04 25:00:00", "-0100-03-04x", "-01-03-04", "-0100-03-04 05:06:07.", "-0100-03-04 05:06:07.1234567890",
                     "-0001-02-29", "-0005-02-29", "-0101-02-29", "-0100-04-31", "-99999-01-01", "-012345-01-01" })
            Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.DateTime, bad, false, "d")).Code);
    }

    /// <summary>
    /// Oracle dates before 1582-10-15 are Julian: 1500-02-29 is a day of its own (before, DateTime refused it and the
    /// compare stopped midway). Labels keep their order across the switch to the Gregorian calendar, and no two labels meet:
    /// 1582-10-04 is the day before 1582-10-15, and 1582-10-05…14 (dates another engine may hold) fall between them.
    /// </summary>
    [Fact]
    public void AD_Julian_leap_days_before_1582_order_by_value_and_labels_never_meet()
    {
        string[] chronological =
        [
            "1500-02-28 23:59:59", "1500-02-29", "1500-02-29 12:00:00", "1500-03-01", "1582-10-04 23:00:00", "1582-10-05", "1582-10-14",
            "1582-10-15", "1600-02-29", "1700-02-28", "2026-01-02 03:04:05.123456789",
        ];
        var keys = chronological.Select(t => KeyComparers.Normalize(ValueKind.DateTime, t, false, "d")).ToList();
        for (var i = 1; i < keys.Count; i++) Assert.True(KeyComparers.CompareKeys([keys[i - 1]], [keys[i]]) < 0, $"{chronological[i - 1]} < {chronological[i]}");
        Assert.True(KeyComparers.TryTicks("1582-10-04", out var lastJulian));
        Assert.True(KeyComparers.TryTicks("1582-10-15", out var firstGregorian));
        Assert.True(firstGregorian > lastJulian);
        // Past 7 fractional digits the 100 ns tick is rounded, as DateTime reads it and as SQL Server's datetime2(7) stores
        // an Oracle TIMESTAMP(9) value synced to it (truncating made the two differ on every compare after a sync).
        Assert.True(KeyComparers.TryTicks("2024-01-01 10:00:00.123456789", out var nine));
        Assert.True(KeyComparers.TryTicks("2024-01-01 10:00:00.1234568", out var seven));
        Assert.Equal(seven, nine);
        Assert.True(KeyComparers.TryTicks("2024-01-01 10:00:00.12345674", out var down));
        Assert.True(KeyComparers.TryTicks("2024-01-01 10:00:00.1234567", out var sevenDown));
        Assert.Equal(sevenDown, down);
        Assert.True(KeyComparers.TryTicks("2024-01-01 10:00:59.99999999", out var carried));
        Assert.True(KeyComparers.TryTicks("2024-01-01 10:01:00", out var next));
        Assert.Equal(next, carried);
        // A carry into the next day steps through Oracle's calendar: the day after 1582-10-04 is 1582-10-15.
        Assert.True(KeyComparers.TryTicks("1582-10-04 23:59:59.99999995", out var beforeSwitch));
        Assert.True(KeyComparers.TryTicks("1582-10-15", out var switchDay));
        Assert.Equal(switchDay, beforeSwitch);
        Assert.Equal((long)KeyComparers.Normalize(ValueKind.DateTimeOffset, "1582-10-15 05:00:00 +00:00", false, "ts"),
            (long)KeyComparers.Normalize(ValueKind.DateTimeOffset, "1582-10-04 23:59:59.99999995 -05:00", false, "ts"));
        Assert.True(KeyComparers.TryTicks("-0004-12-31 23:59:59.99999995", out var yearEnd));
        Assert.True(KeyComparers.TryTicks("-0003-01-01", out var newYear));
        Assert.Equal(newYear, yearEnd);
        Assert.True(KeyComparers.TryTicks("2026-01-02 03:04:05", out var modern));
        Assert.True(KeyComparers.TryTicks("2026-01-02 03:04:06", out var second));
        Assert.Equal(TimeSpan.TicksPerSecond, second - modern);
        Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.DateTime, "1700-02-29", false, "d")).Code); // Gregorian: no leap day
        Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.DateTime, "1500-02-30", false, "d")).Code);
    }

    /// <summary>
    /// A TIMESTAMP WITH TIME ZONE key before year 1 (Oracle's "SYYYY-MM-DD HH24:MI:SS.FF TZR") is an instant like any
    /// other: its offset applied, ordered with AD ones (before, "not a date/time with offset" midway). A region name gives
    /// no offset for that day: refused with that reason.
    /// </summary>
    [Fact]
    public void Offset_keys_before_year_1_and_Julian_dates_are_instants_and_a_region_is_refused_with_the_reason()
    {
        long K(string t) => (long)KeyComparers.Normalize(ValueKind.DateTimeOffset, t, false, "ts");
        Assert.Equal(K("-0100-03-04 05:06:07.250000000 +05:00"), K("-0100-03-04 00:06:07.250000000 +00:00"));
        Assert.Equal(K("-0100-03-04 05:06:07 +05:00"), K("-0100-03-04 00:06:07 UTC"));
        Assert.True(K("-0100-03-04 05:06:07 +05:00") < K("0001-01-01 00:00:00 +00:00"));
        Assert.Equal(K("1500-02-29 10:00:00 +02:00"), K("1500-02-29 08:00:00 +00:00"));
        Assert.Equal(K("2026-10-21 12:00:00.0000000 +02:00"), K("2026-10-21 10:00:00+00"));
        Assert.Equal(K("2026-10-21 12:00:00-02"), K("2026-10-21 14:00:00Z"));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTimeOffset, ValueKind.DateTimeOffset, "-0100-03-04 05:06:07 +05:00", "-0100-03-04 00:06:07 +00:00", O));
        // QA 2026-12-09: PostgreSQL's local mean time offsets of old dates carry seconds.
        Assert.Equal(K("1800-01-01 00:00:00+00:53:28"), K("1799-12-31 23:06:32 +00:00"));
        Assert.Equal(K("1800-01-01 00:00:00 +005328"), K("1799-12-31 23:06:32Z"));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTimeOffset, ValueKind.DateTimeOffset, "1800-01-01 00:00:00+00:53:28", "1799-12-31 23:06:32 +00:00", O));
        Assert.Null(KeyComparers.OffsetSeconds("+05:3028")); // one form throughout
        Assert.Equal(19_800, KeyComparers.OffsetSeconds("+0530"));
        Assert.Equal(-3_208, KeyComparers.OffsetSeconds("-00:53:28"));
        // Across the 1582 switch an offset is plain label arithmetic, as SQL Server and PostgreSQL order their proleptic
        // dates: 1582-10-15 02:00 +05:00 is 1582-10-14 21:00 UTC, after 1582-10-10. (Between two Oracle sides: the next test.)
        Assert.Equal(K("1582-10-15 02:00:00 +05:00"), K("1582-10-14 21:00:00 +00:00"));
        Assert.True(K("1582-10-15 02:00:00 +05:00") > K("1582-10-10 00:00:00 +00:00"));
        // An "end of time" 9999-12-31 23:59:59.999999999 rounds to the last tick there is, not to a year 10000 nobody can read.
        Assert.True(K("9999-12-31 23:59:59.999999999 +00:00") > K("9999-12-31 23:59:59.9999990 +00:00"));
        Assert.True(KeyComparers.TryTicks("9999-12-31 23:59:59.999999999", out var endOfTime));
        Assert.True(KeyComparers.TryTicks("9999-12-31 23:59:59.9999999", out var lastTick));
        Assert.Equal(lastTick, endOfTime); // the last tick, as SQL Server's datetime2(7) stores it
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "9999-12-31 23:59:59.999999999", "9999-12-31 23:59:59.9999999", O));
        Assert.False(KeyComparers.TryTicks("2023-02-29 23:59:59.99999995", out _)); // no such day, whatever the carry
        // Without an offset the label is UTC, on every computer (before, this computer's own time zone).
        Assert.Equal(K("2024-01-01 10:00:00 +00:00"), K("2024-01-01 10:00:00"));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTimeOffset, ValueKind.DateTime, "2024-01-01 10:00:00 +00:00", "2024-01-01 10:00:00", O));
        // PostgreSQL's era suffix is not a time zone region.
        var era = Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.DateTimeOffset, "0044-03-15 10:00:00+00 BC", false, "ts"));
        Assert.DoesNotContain("region", era.Message);
        var region = Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.DateTimeOffset, "-0100-03-04 05:06:07.000000 EUROPE/PARIS", false, "ts"));
        Assert.Equal("compareKey", region.Code);
        Assert.Contains("its time zone is a region (EUROPE/PARIS)", region.Message);
        Assert.Contains("SYS_EXTRACT_UTC", region.Message);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: Oracle's day after 1582-10-04 is 1582-10-15, so its server puts 1582-10-15 02:00 +05:00 (1582-10-04
    /// 21:00 UTC) before 1582-10-04 22:00 UTC. The merge did not, and the compare stopped as out of order.
    /// </summary>
    [Fact]
    public async Task Offset_keys_around_the_1582_switch_line_up_between_two_Oracle_sides()
    {
        long K(string t) => (long)KeyComparers.Normalize(ValueKind.DateTimeOffset, t, false, "ts", julian: true);
        Assert.Equal(K("1582-10-15 02:00:00 +05:00"), K("1582-10-04 21:00:00 +00:00"));
        // The same of a value that is no key.
        bool Same(bool julian) => KeyComparers.ValuesEqual(ValueKind.DateTimeOffset, ValueKind.DateTimeOffset, "1582-10-15 02:00:00 +05:00", "1582-10-04 21:00:00 +00:00", O, julian);
        Assert.True(Same(julian: true));
        Assert.False(Same(julian: false));
        Assert.Equal(K("1582-10-04 23:00:00 -05:00"), K("1582-10-15 04:00:00 +00:00"));
        Assert.Equal(K("1582-10-15 02:00:00+05:00"), K("1582-10-04 21:00:00Z")); // no space before the offset
        // Away from the switch, and on either side of it, nothing changes.
        foreach (var t in new[] { "1582-10-15 05:00:00 +05:00", "1582-10-04 18:59:59 -05:00", "1500-02-29 10:00:00 +02:00", "2026-10-21 12:00:00 +02:00", "-0100-03-04 05:06:07 +05:00" })
            Assert.Equal((long)KeyComparers.Normalize(ValueKind.DateTimeOffset, t, false, "ts"), K(t));

        Assert.True(new Querithm.Providers.Oracle.OracleDataCompare().JulianBefore1582);
        Assert.False(((IDataCompareDialect)new SqlServerDataCompare()).JulianBefore1582);
        Assert.False(((IDataCompareDialect)new PostgresDataCompare()).JulianBefore1582);

        // In the order Oracle returns them.
        string?[][] rows = [["1582-10-04 20:00:00 +00:00", "a"], ["1582-10-15 02:00:00 +05:00", "b"], ["1582-10-04 22:00:00 +00:00", "c"], ["1582-10-04 23:00:00 -05:00", "d"], ["1582-10-15 05:00:00 +00:00", "e"]];
        ComparePlan Of(bool julian) => new(["t"], [ValueKind.DateTimeOffset], [ValueKind.DateTimeOffset], ["v"], [ValueKind.Text], [ValueKind.Text], false, O, JulianBefore1582: julian);
        var counts = new CompareCounts();
        await DataComparer.MergeAsync(Rows(rows).GetAsyncEnumerator(), Rows(rows).GetAsyncEnumerator(), Of(true), counts, _ => ValueTask.CompletedTask, CancellationToken.None);
        Assert.Equal((5L, 0L, 0L, 0L), (counts.Identical, counts.Different, counts.SourceOnly, counts.TargetOnly));
        var mixed = await Assert.ThrowsAsync<QuerithmException>(() => DataComparer.MergeAsync(Rows(rows).GetAsyncEnumerator(), Rows(rows).GetAsyncEnumerator(), Of(false),
            new CompareCounts(), _ => ValueTask.CompletedTask, CancellationToken.None));
        Assert.Equal("compareOrder", mixed.Code); // against another engine: stopped, never paired wrongly
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a date/time key or value with "Z" or an offset at the very ends of the calendar is the label
    /// minus the offset. DateTime moved "0001-01-01T00:00:00+06:00" into the same day (a day off) and refused
    /// "9999-12-31T23:00:00-06:00", which stopped the compare with "not a date/time".
    /// </summary>
    [Fact]
    public void Offset_text_at_the_very_ends_of_the_date_range_is_the_label_minus_the_offset()
    {
        long K(string t) => (long)KeyComparers.Normalize(ValueKind.DateTime, t, false, "d");
        Assert.Equal(K("0001-01-01 00:00:00") - 6 * TimeSpan.TicksPerHour, K("0001-01-01T00:00:00+06:00"));
        Assert.Equal(K("0001-01-01 00:00:00"), K("0001-01-01T00:00:00Z"));
        Assert.Equal(K("9999-12-31 23:00:00") + 6 * TimeSpan.TicksPerHour, K("9999-12-31T23:00:00-06:00"));
        Assert.True(K("9999-12-31T23:00:00-06:00") > K("9999-12-31 23:59:59.9999999"));
        Assert.Equal(K("9999-12-31 23:00:00"), K("9999-12-31T23:00:00Z"));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTimeOffset, "0001-01-01T00:00:00+06:00", "0001-01-01 00:00:00 +06:00", O));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTimeOffset, "9999-12-31T23:00:00-06:00", "9999-12-31 23:00:00 -06:00", O));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "0001-01-01T00:00:00+06:00", "0001-01-01 00:00:00", O));
    }

    /// <summary>One offset only: text with several is no date, and reading it takes no longer than its length (it doubled per offset).</summary>
    [Fact]
    public void Text_with_many_offsets_is_refused_at_once()
    {
        foreach (var bad in new[] { "2024-01-01 10:00:00 +01 +01", "2024-01-01T10:00:00ZZ", "2024-01-01T10:00:00+05:30Z" })
            Assert.False(KeyComparers.TryTicks(bad, out _), bad);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(KeyComparers.TryTicks("abcdefghijkl" + string.Concat(Enumerable.Repeat(" +01", 24)), out _)); // seconds before
        Assert.False(KeyComparers.TryInstantTicks("abcdefghijkl" + string.Concat(Enumerable.Repeat(" +01", 2_000)), out _, out _));
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(1)), $"took {sw.Elapsed}");
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: TIME as <c>[-]H+:MM:SS[.F…]</c>. TimeSpan's parser read "24:00:00" (PostgreSQL) as 24 days,
    /// refused "100:30:00" (MySQL / TiDB TIME spans ±838:59:59) and 9 fractional digits, and "100:00:00" and "100:00:00.0"
    /// compared different. As keys they order by value, negative ones first.
    /// </summary>
    [Fact]
    public void Time_values_of_24_hours_and_more_are_read_as_hours_as_keys_and_values()
    {
        long K(string t) => (long)KeyComparers.Normalize(ValueKind.Time, t, false, "t");
        Assert.Equal(24 * TimeSpan.TicksPerHour, K("24:00:00"));
        Assert.Equal(100 * TimeSpan.TicksPerHour + 30 * TimeSpan.TicksPerMinute, K("100:30:00"));
        Assert.Equal(K("100:00:00"), K("100:00:00.0"));
        Assert.Equal(K("838:59:59.000000"), K("838:59:59"));
        Assert.Equal(-(TimeSpan.TicksPerHour + TimeSpan.TicksPerSecond / 2), K("-01:00:00.5"));
        Assert.Equal(K("10:00:00.1234568"), K("10:00:00.123456789")); // 9 digits, rounded to the 100 ns tick
        var ordered = new[] { "-838:59:59", "-00:00:00.5", "00:00:00", "23:59:59.9999999", "24:00:00", "100:00:00", "838:59:59" };
        var keys = ordered.Select(t => (IComparable)K(t)).ToList();
        for (var i = 1; i < keys.Count; i++) Assert.True(KeyComparers.CompareKeys([keys[i - 1]], [keys[i]]) < 0, ordered[i]);
        foreach (var bad in new[] { "", "-", "10", "10:5:00", "10:00:60", "10:60:00", "1.02:00:00", "10:00:00.", "10:00:00.1234567890", "1234567890:00:00" })
            Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.Time, bad, false, "t")).Code);

        Assert.True(KeyComparers.ValuesEqual(ValueKind.Time, ValueKind.Time, "100:00:00", "100:00:00.0", O));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Time, ValueKind.Time, "24:00:00", "24:00:00.000000", O));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Time, ValueKind.Time, "24:00:00", "00:00:00", O));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Time, ValueKind.Time, "-10:00:00", "10:00:00", O));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Time, ValueKind.Time, "10:00:00.000000", "10:00:00.0000000", O)); // MySQL vs SQL Server
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Time, ValueKind.Time, "10:00:00.123456789", "10:00:00.123456", O with { TimeToleranceMs = 1 }));
    }

    [Fact]
    public void Numbers_dates_and_offsets_order_by_value()
    {
        int C(ValueKind k, string x, string y) => KeyComparers.CompareKeys([KeyComparers.Normalize(k, x, false, "k")], [KeyComparers.Normalize(k, y, false, "k")]);
        Assert.True(C(ValueKind.Integer, "9", "10") < 0);
        Assert.Equal(0, C(ValueKind.Decimal, "1.50", "1.5"));
        Assert.True(C(ValueKind.DateTime, "2026-10-21 09:00:00.0000000", "2026-10-21 10:00:00") < 0);
        Assert.Equal(0, C(ValueKind.DateTimeOffset, "2026-10-21 12:00:00.0000000 +02:00", "2026-10-21 10:00:00+00"));
        Assert.Equal(0, KeyComparers.CompareKeys([KeyComparers.Normalize(ValueKind.Integer, "3", false, "k")], [KeyComparers.Normalize(ValueKind.Float, "3", false, "k")]));
        Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.Integer, "abc", false, "id")).Code);
        Assert.Equal("compareKey", Assert.Throws<QuerithmException>(() => KeyComparers.Normalize(ValueKind.Unordered, "<x/>", false, "doc")).Code);
    }

    // ------------------------------------------------------------------ value equality

    [Theory]
    [InlineData(ValueKind.Decimal, ValueKind.Decimal, "1.50", "1.5", true)]
    [InlineData(ValueKind.Decimal, ValueKind.Integer, "2.00", "2", true)]
    [InlineData(ValueKind.Bool, ValueKind.Bool, "1", "true", true)]
    [InlineData(ValueKind.Bool, ValueKind.Bool, "0", "true", false)]
    [InlineData(ValueKind.Guid, ValueKind.Guid, "6F9619FF-8B86-D011-B42D-00C04FC964FF", "6f9619ff-8b86-d011-b42d-00c04fc964ff", true)]
    [InlineData(ValueKind.Binary, ValueKind.Binary, "0x0AFF", "\\x0aff", true)]
    [InlineData(ValueKind.DateTime, ValueKind.DateTime, "2026-10-21 10:00:00.0000000", "2026-10-21 10:00:00", true)]
    [InlineData(ValueKind.DateTimeOffset, ValueKind.DateTimeOffset, "2026-10-21 10:00:00.0000000 +00:00", "2026-10-21 10:00:00+00", true)]
    [InlineData(ValueKind.PaddedText, ValueKind.Text, "ab   ", "ab", true)]
    [InlineData(ValueKind.Text, ValueKind.Text, "ab ", "ab", false)]
    [InlineData(ValueKind.Text, ValueKind.Text, "Ab", "ab", false)]
    [InlineData(ValueKind.Float, ValueKind.Float, "0.1", "0.1000000000000001", true)]
    [InlineData(ValueKind.Float, ValueKind.Float, "0.1", "0.1001", false)]
    [InlineData(ValueKind.Float, ValueKind.Decimal, "1.0000000000000000e+010", "10000000000", true)]
    public void Values_are_equal_after_normalising_their_type(ValueKind ks, ValueKind kt, string a, string b, bool equal) =>
        Assert.Equal(equal, KeyComparers.ValuesEqual(ks, kt, a, b, O));

    [Fact]
    public void Options_loosen_case_and_time()
    {
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Text, ValueKind.Text, "Ab", "ab", O with { IgnoreCase = true }));
        // SQL Server datetime keeps 1/300 s; PostgreSQL timestamp microseconds.
        Assert.False(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "2026-10-21 10:00:00.003", "2026-10-21 10:00:00.0012", O));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTime, ValueKind.DateTime, "2026-10-21 10:00:00.003", "2026-10-21 10:00:00.0012", O with { TimeToleranceMs = 3 }));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.Text, ValueKind.Text, null, null, O));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.Text, ValueKind.Text, null, "", O));
        Assert.False(KeyComparers.ValuesEqual(ValueKind.PaddedText, ValueKind.Text, "ab  ", "ab", O with { TrimCharPadding = false }));
    }

    // ------------------------------------------------------------------ merge join

    static async IAsyncEnumerable<string?[]> Rows(IEnumerable<string?[]> rows)
    {
        foreach (var r in rows) { await Task.Yield(); yield return r; }
    }

    static ComparePlan Plan(int values, ValueKind key = ValueKind.Integer, int keys = 1) => new(
        Enumerable.Range(0, keys).Select(i => $"k{i}").ToArray(), Enumerable.Repeat(key, keys).ToArray(), Enumerable.Repeat(key, keys).ToArray(),
        Enumerable.Range(0, values).Select(i => $"v{i}").ToArray(), Enumerable.Repeat(ValueKind.Text, values).ToArray(), Enumerable.Repeat(ValueKind.Text, values).ToArray(),
        false, O);

    static async Task<(CompareCounts Counts, List<DiffRow> Diffs)> Merge(ComparePlan plan, string?[][] source, string?[][] target)
    {
        var counts = new CompareCounts();
        var diffs = new List<DiffRow>();
        await DataComparer.MergeAsync(Rows(source).GetAsyncEnumerator(), Rows(target).GetAsyncEnumerator(), plan, counts, d => { diffs.Add(d); return ValueTask.CompletedTask; }, CancellationToken.None);
        return (counts, diffs);
    }

    [Fact]
    public async Task The_merge_classes_every_row_and_counts_identical_ones_only()
    {
        var (c, d) = await Merge(Plan(1),
            [["1", "a"], ["2", "b"], ["4", "d"], ["6", null]],
            [["1", "a"], ["2", "B"], ["3", "c"], ["6", null], ["7", "g"]]);
        Assert.Equal((2L, 1L, 1L, 2L, 4L, 5L), (c.Identical, c.Different, c.SourceOnly, c.TargetOnly, c.SourceRows, c.TargetRows));
        Assert.Equal([DiffKind.Different, DiffKind.TargetOnly, DiffKind.SourceOnly, DiffKind.TargetOnly], d.Select(x => x.Kind));
        Assert.True(d[0].Differs(0));
        Assert.Null(d[1].Source);
        Assert.Null(d[2].Target);
    }

    [Fact]
    public async Task Composite_keys_and_wide_rows()
    {
        var plan = Plan(70, ValueKind.Text, keys: 2);
        string?[] Row(string a, string b, int changed = -1) => [a, b, .. Enumerable.Range(0, 70).Select(i => i == changed ? "X" : $"v{i}")];
        var (c, d) = await Merge(plan, [Row("a", "1"), Row("a", "2"), Row("b", "1")], [Row("a", "1"), Row("a", "2", changed: 66), Row("b", "1", changed: 3)]);
        Assert.Equal((1L, 2L), (c.Identical, c.Different));
        Assert.Equal(9, d[0].Mask.Length);
        Assert.True(d[0].Differs(66));
        Assert.False(d[0].Differs(65));
        Assert.Equal([3], Enumerable.Range(0, 70).Where(d[1].Differs));
    }

    [Fact]
    public async Task Repeated_null_and_unordered_keys_stop_the_compare_with_a_reason()
    {
        var dup = await Assert.ThrowsAsync<QuerithmException>(() => Merge(Plan(1), [["1", "a"], ["1", "b"]], []));
        Assert.Contains("not unique in the source", dup.Message);
        var nul = await Assert.ThrowsAsync<QuerithmException>(() => Merge(Plan(1), [], [[null, "a"]]));
        Assert.Contains("NULL in a target row", nul.Message);
        var order = await Assert.ThrowsAsync<QuerithmException>(() => Merge(Plan(1), [["2", "a"], ["1", "b"]], []));
        Assert.Equal("compareOrder", order.Code);
    }

    // ------------------------------------------------------------------ engines

    [Theory]
    [InlineData("nvarchar(50)", ValueKind.Text)]
    [InlineData("nchar(5)", ValueKind.PaddedText)]
    [InlineData("bigint", ValueKind.Integer)]
    [InlineData("decimal(10,2)", ValueKind.Decimal)]
    [InlineData("money", ValueKind.Decimal)]
    [InlineData("float", ValueKind.Float)]
    [InlineData("bit", ValueKind.Bool)]
    [InlineData("uniqueidentifier", ValueKind.Guid)]
    [InlineData("datetime2(3)", ValueKind.DateTime)]
    [InlineData("datetimeoffset", ValueKind.DateTimeOffset)]
    [InlineData("varbinary(max)", ValueKind.Binary)]
    [InlineData("xml", ValueKind.Unordered)]
    public void Sql_server_kinds(string type, ValueKind kind) => Assert.Equal(kind, new SqlServerDataCompare().KindOf(type));

    [Theory]
    [InlineData("character varying(50)", ValueKind.Text)]
    [InlineData("character(5)", ValueKind.PaddedText)]
    [InlineData("integer", ValueKind.Integer)]
    [InlineData("numeric(10,2)", ValueKind.Decimal)]
    [InlineData("double precision", ValueKind.Float)]
    [InlineData("boolean", ValueKind.Bool)]
    [InlineData("uuid", ValueKind.Guid)]
    [InlineData("timestamp without time zone", ValueKind.DateTime)]
    [InlineData("timestamp with time zone", ValueKind.DateTimeOffset)]
    [InlineData("bytea", ValueKind.Binary)]
    [InlineData("jsonb", ValueKind.Unordered)]
    [InlineData("integer[]", ValueKind.Unordered)]
    [InlineData("mood", ValueKind.Text)]
    public void Postgres_kinds(string type, ValueKind kind) => Assert.Equal(kind, new PostgresDataCompare().KindOf(type));

    [Fact]
    public void Keys_are_ordered_in_a_collation_free_order_on_each_engine()
    {
        var ss = new SqlServerDataCompare();
        Assert.Equal("CONVERT(nvarchar(max), [w]) COLLATE Latin1_General_100_BIN2", ss.OrderExpression("[w]", ValueKind.Text));
        Assert.Equal("CONVERT(char(36), [g]) COLLATE Latin1_General_100_BIN2", ss.OrderExpression("[g]", ValueKind.Guid));
        Assert.Equal("[id]", ss.OrderExpression("[id]", ValueKind.Integer));
        Assert.True(ss.PadsTrailingSpaces);
        var pg = new PostgresDataCompare();
        Assert.Equal("(\"w\")::text COLLATE \"C\"", pg.OrderExpression("\"w\"", ValueKind.Text));
        Assert.Equal("(\"g\")::text COLLATE \"C\"", pg.OrderExpression("\"g\"", ValueKind.Guid));
        Assert.False(pg.PadsTrailingSpaces);
    }

    [Theory]
    [InlineData("SELECT id, name FROM dbo.t WHERE id > 1", null)]
    [InlineData("WITH c AS (SELECT 1 AS id) SELECT id FROM c;", null)]
    [InlineData("DELETE FROM dbo.t", "exactly one SELECT")]
    [InlineData("SELECT 1 AS id; DROP TABLE dbo.t", "exactly one SELECT")]
    [InlineData("SELECT id INTO dbo.copy FROM dbo.t", "INTO")]
    [InlineData("SELECT @x = id FROM dbo.t", "variables")]
    [InlineData("SELECT FROM", "does not parse")]
    public void Sql_server_queries_must_be_one_select(string sql, string? refusal)
    {
        var r = new SqlServerDataCompare().QueryRefusal(sql);
        if (refusal == null) Assert.Null(r); else Assert.Contains(refusal, r);
    }

    [Theory]
    [InlineData("SELECT id, name FROM t WHERE id > 1", null)]
    [InlineData("WITH c AS (SELECT 1 AS id) SELECT id FROM c;", null)]
    [InlineData("VALUES (1, 'a')", null)]
    [InlineData("DELETE FROM t", "SELECT")]
    [InlineData("SELECT 1; DROP TABLE t", "one statement")]
    [InlineData("SELECT ';' AS semi", null)]
    public void Postgres_queries_must_be_one_statement(string sql, string? refusal)
    {
        var r = new PostgresDataCompare().QueryRefusal(sql);
        if (refusal == null) Assert.Null(r); else Assert.Contains(refusal, r);
    }

    [Theory]
    [InlineData("SELECT id, name FROM t WHERE id > 1", null)]
    [InlineData("WITH c AS (SELECT 1 AS id) SELECT id FROM c;", null)]
    [InlineData("DELIMITER //\nSELECT ';' AS semi; //", null)]
    [InlineData("DELETE FROM t", "SELECT")]
    [InlineData("SELECT 1; DROP TABLE t", "one statement")]
    [InlineData("DELIMITER //\nSELECT 1 a) q; COMMIT; DROP TABLE t; SELECT * FROM (SELECT 1 a //", "one statement")]
    [InlineData("\\d //\nSELECT 1 a) q; COMMIT; DROP TABLE t; SELECT * FROM (SELECT 1 a //", "one statement")]
    [InlineData("DELIMITER //\n; ; //", "is empty")]
    public void Mysql_queries_must_be_one_statement(string sql, string? refusal)
    {
        var r = new MySqlDataCompare().QueryRefusal(sql);
        if (refusal == null) Assert.Null(r); else Assert.Contains(refusal, r);
    }

    [Fact]
    public void Identity_inserts_per_engine()
    {
        Assert.Equal(("SET IDENTITY_INSERT [dbo].[t] ON;", "SET IDENTITY_INSERT [dbo].[t] OFF;"), new SqlServerDataCompare().IdentityInsert("[dbo].[t]"));
        Assert.Null(new SqlServerDataCompare().InsertOverriding);
        Assert.Null(new PostgresDataCompare().IdentityInsert("\"t\""));
        Assert.Equal("OVERRIDING SYSTEM VALUE", new PostgresDataCompare().InsertOverriding);
        Assert.StartsWith("SET XACT_ABORT ON;", new SqlServerDataCompare().SyncTransaction.Begin);
    }

    [Fact]
    public async Task An_engine_without_data_compare_says_so()
    {
        await using var h = new TestHost();
        var store = Querithm.Core.Store.LocalStore.InMemory();
        var profiles = new Querithm.Core.Store.ProfileStore(store);
        var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Pg, Host = "h" });
        var provider = new MetadataRefreshTests.FakeProvider(new MetadataRefreshTests.SlowMetadata());
        var sessions = new Querithm.Core.Sessions.SessionManager(profiles, new Querithm.Core.Sessions.ProviderRegistry([provider]), new CapturingNotifier(), Log.Null);
        var metaStore = new Querithm.Core.Store.MetadataStore(store);
        var metadata = new Querithm.Core.Metadata.MetadataService(sessions, metaStore, new Querithm.Core.Metadata.SchemaCache(metaStore), new CapturingNotifier(), Log.Null);
        var service = new DataCompareService(sessions, metadata, h.Services.Executions, new CapturingNotifier(), Log.Null);
        var sid = sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Database = "db" }).SessionId;
        var side = new DataCompareSide { SessionId = sid, Table = "t" };
        var ex = await Assert.ThrowsAsync<QuerithmException>(() => service.StartAsync(new DataCompareParams { Source = side, Target = side }, CancellationToken.None));
        Assert.Equal("compareUnsupported", ex.Code);
        Assert.Contains("not available", ex.Message);
    }

    /// <summary>A data plane whose reader stopped taking batches: a batch waits until its token fires; other frames pass.</summary>
    sealed class StalledBatches : Querithm.Core.IFrameSink
    {
        public readonly TaskCompletionSource BatchParked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly System.Collections.Concurrent.ConcurrentQueue<(byte Kind, string Id)> Written = new();

        public async ValueTask WriteFrameAsync(byte kind, Ulid executionId, ushort resultIndex, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            if (kind == Querithm.Core.FrameKind.Batch)
            {
                BatchParked.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            Written.Enqueue((kind, executionId.ToString()));
        }
    }

    [Fact]
    public async Task Closing_the_compare_s_execution_stops_its_producer_even_while_the_data_plane_is_full()
    {
        // H3: the tab closed (query.close) while the diff stream was parked on backpressure; before, the producer wrote
        // with a token query.close never cancelled, so it held the data plane and both server connections for good.
        var provider = new Fakes.FakeDbProvider { DataCompareImpl = new SqlServerDataCompare(), DataEditImpl = new SqlServerDataEdit() };
        var rows = Enumerable.Range(1, 5_000).Select(i => new object?[] { i.ToString(), $"v{i}" }).ToArray();
        var reads = 0;
        provider.Handler = (cmd, ct) =>
        {
            if (!cmd.CommandText.Contains("ORDER BY")) return Task.FromResult(Fakes.FakeResult.None);
            Interlocked.Increment(ref reads);
            var source = cmd.CommandText.Contains("[s]");
            return Task.FromResult(new Fakes.FakeResult([Fakes.FakeResult.Table([("c0", typeof(string)), ("c1", typeof(string))], source ? rows : [])]));
        };
        var frames = new StalledBatches();
        var notifier = new CapturingNotifier();
        await using var services = Querithm.Host.Services.Create(Querithm.Core.Store.LocalStore.InMemory(), frames, notifier,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Querithm.Core.Sessions.ProviderRegistry([provider]));
        var profile = services.Profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        services.Metadata.Store.ApplyRefresh(profile.Id, "db", true,
            [new ObjectStamp(1, "dbo", "s", ObjectKind.Table, 1, null), new ObjectStamp(2, "dbo", "t", ObjectKind.Table, 1, null)], [],
            new MetadataBundle(
            [
                new ColumnRow(1, 1, "id", "int", null, null, null, false, false, false, null), new ColumnRow(1, 2, "v", "nvarchar", 50, null, null, true, false, false, null),
                new ColumnRow(2, 1, "id", "int", null, null, null, false, false, false, null), new ColumnRow(2, 2, "v", "nvarchar", 50, null, null, true, false, false, null),
            ], [], [], []), "16");
        services.Metadata.Cache.Invalidate(profile.Id, "db");
        var sid = services.Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x", Database = "db" }).SessionId;

        var start = await services.DataCompare.StartAsync(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
            Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
            Key = ["id"],
        }, CancellationToken.None);
        await frames.BatchParked.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, reads); // both sides are streaming

        services.Executions.Close(start.ExecutionId);

        var end = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        DataCompareProgressEvent? done;
        while ((done = notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the compare did not stop after its execution was closed");
            await Task.Delay(10);
        }
        Assert.True(done.Cancelled);
        Assert.Contains((Querithm.Core.FrameKind.EndOfExecution, start.ExecutionId), frames.Written);
        Assert.Equal(0, notifier.Of<DataCompareProgressEvent>().Count(e => e.CompareId == start.CompareId && e.Done && !e.Cancelled));
    }

    /// <summary>
    /// A fake SQL Server compare over tables s (source) and t (target) of one session; <paramref name="read"/> answers each
    /// side's ORDER BY read (the source's text names [s]).
    /// </summary>
    static async Task<(Querithm.Host.Services Services, CapturingNotifier Notifier, Fakes.FakeDbProvider Provider, DataCompareStart Start, string Sid)> StartFakeCompare(
        Func<Fakes.FakeDbCommand, bool, CancellationToken, Task<Fakes.FakeResult>> read, Action<Fakes.FakeDbProvider>? setup = null, Microsoft.Extensions.Logging.ILoggerFactory? logs = null)
    {
        var provider = new Fakes.FakeDbProvider { DataCompareImpl = new SqlServerDataCompare(), DataEditImpl = new SqlServerDataEdit(), CloseAbortsCommand = true };
        provider.Handler = (cmd, ct) => cmd.CommandText.Contains("ORDER BY") ? read(cmd, cmd.CommandText.Contains("[s]"), ct) : Task.FromResult(Fakes.FakeResult.None);
        setup?.Invoke(provider);
        var notifier = new CapturingNotifier();
        var services = Querithm.Host.Services.Create(Querithm.Core.Store.LocalStore.InMemory(), new StalledBatches(), notifier,
            logs ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Querithm.Core.Sessions.ProviderRegistry([provider]));
        services.DataCompare.StopGrace = TimeSpan.FromMilliseconds(100);
        var profile = services.Profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        services.Metadata.Store.ApplyRefresh(profile.Id, "db", true,
            [new ObjectStamp(1, "dbo", "s", ObjectKind.Table, 1, null), new ObjectStamp(2, "dbo", "t", ObjectKind.Table, 1, null)], [],
            new MetadataBundle(
            [
                new ColumnRow(1, 1, "id", "int", null, null, null, false, false, false, null), new ColumnRow(1, 2, "v", "nvarchar", 50, null, null, true, false, false, null),
                new ColumnRow(2, 1, "id", "int", null, null, null, false, false, false, null), new ColumnRow(2, 2, "v", "nvarchar", 50, null, null, true, false, false, null),
            ], [], [], []), "16");
        services.Metadata.Cache.Invalidate(profile.Id, "db");
        var sid = services.Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x", Database = "db" }).SessionId;
        var start = await services.DataCompare.StartAsync(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
            Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
            Key = ["id"],
        }, CancellationToken.None);
        return (services, notifier, provider, start, sid);
    }

    static async Task<DataCompareProgressEvent> CompareDone(CapturingNotifier notifier, string compareId, TimeSpan within)
    {
        var end = DateTime.UtcNow + TestTime.Of(within);
        DataCompareProgressEvent? done;
        while ((done = notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == compareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the compare did not end");
            await Task.Delay(10);
        }
        return done;
    }

    static Fakes.FakeResult Table(IEnumerable<object?[]> rows) => new([Fakes.FakeResult.Table([("c0", typeof(string)), ("c1", typeof(string))], rows.ToArray())]);

    /// <summary>A read whose connection has something else under the table's name compares nothing, on either side.</summary>
    [Theory, InlineData("s"), InlineData("t")]
    public async Task A_side_that_another_table_hides_on_its_connection_is_refused(string hidden)
    {
        var (services, notifier, _, first, sid) = await StartFakeCompare((_, _, _) => Task.FromResult(Table([["1", "a"]])),
            p => p.Hidden = (table, _) => table == hidden ? $"a TEMPORARY table hides {table}" : null);
        await using var _ = services;
        Assert.Null((await CompareDone(notifier, first.CompareId, TimeSpan.FromSeconds(10))).Error); // nothing ran that could have made one: not asked
        services.Sessions.Get(sid).NamesChanged = true;
        var (_, done) = await CompareAsync(services, notifier, sid, expectError: true);
        Assert.Contains($"a TEMPORARY table hides {hidden}", done.Error);
        Assert.Contains("Nothing was compared", done.Error);
        Assert.Equal((0L, 0L, 0L, 0L), (done.Identical, done.Different, done.SourceOnly, done.TargetOnly));
    }

    [Fact]
    public async Task A_cancelled_read_the_server_never_stops_has_its_connection_closed_after_the_grace_and_ends_cancelled()
    {
        // Phase D1 review: SQL Server may never acknowledge a cancel. The escalation closes the stuck read's pool connection
        // StopGrace after the cancel (the read ignores its token here), the run ends Cancelled (its execution too: the
        // cancelled state was lost once), and the closed connection is discarded, not handed to the next borrower.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fakes.FakeDbConnection? stuck = null;
        var (services, notifier, provider, start, sid) = await StartFakeCompare(async (cmd, source, _) =>
        {
            if (!source) return Table([]);
            stuck = cmd.Fake;
            entered.TrySetResult();
            while (cmd.Fake.State == ConnectionState.Open) await Task.Delay(10); // the token is ignored: no acknowledgement
            throw new InvalidOperationException("The connection was closed.");
        });
        await using var _ = services;
        await entered.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Assert.True(services.DataCompare.Cancel(new DataCompareRef { CompareId = start.CompareId }).Cancelled);
        var done = await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10));

        Assert.True(done.Cancelled);
        Assert.Null(done.Error);
        Assert.True(sw.Elapsed < TestTime.Of(TimeSpan.FromSeconds(5)), $"took {sw.Elapsed}");
        Assert.NotEqual(ConnectionState.Open, stuck!.State);
        Assert.Equal(ExecState.Cancelled, services.Executions.Find(start.ExecutionId)!.State);
        // The pool never hands the closed connection out again: a new compare reads on open connections only.
        var used = new System.Collections.Concurrent.ConcurrentBag<Fakes.FakeDbConnection>();
        provider.Handler = (cmd, ct) =>
        {
            used.Add(cmd.Fake);
            return Task.FromResult(cmd.CommandText.Contains("ORDER BY") ? Table([]) : Fakes.FakeResult.None);
        };
        var again = await services.DataCompare.StartAsync(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
            Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
            Key = ["id"],
        }, CancellationToken.None);
        Assert.False((await CompareDone(notifier, again.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
        Assert.DoesNotContain(stuck, used);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (compare minor 6): on Oracle the cancel of an unread rest (CancelUnread) may make the read's
    /// ROLLBACK fail, leaving its read-only transaction open. The pool reads the state on return and discards such a
    /// connection, so it is never handed to the next borrower inside that transaction; when the rollback works, the
    /// connection goes back to the pool and is used again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancelled_read_whose_rollback_fails_is_discarded_and_one_whose_rollback_works_is_kept(bool rollbackFails)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fakes.FakeDbConnection? reader = null;
        var (services, notifier, provider, start, sid) = await StartFakeCompare(async (cmd, source, ct) =>
        {
            if (!source) return Table([]);
            reader = cmd.Fake;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Fakes.FakeResult.None;
        }, p => p.Transactions = new Fakes.FakePgTransactions()); // read-only transactions, as Oracle's reads have
        await using var _ = services;
        await entered.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var inner = provider.Handler;
        provider.Handler = (cmd, ct) => rollbackFails && cmd.CommandText == "ROLLBACK"
            ? throw new InvalidOperationException("ORA-01013: user requested cancel of current operation")
            : inner(cmd, ct);
        services.DataCompare.Cancel(new DataCompareRef { CompareId = start.CompareId });
        Assert.True((await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
        var end = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(5));
        while (rollbackFails && reader!.DisposeCount == 0 && DateTime.UtcNow < end) await Task.Delay(10);
        Assert.Equal(rollbackFails ? 1 : 0, reader!.DisposeCount);

        // The next compare reads on the kept connection, never on the discarded one.
        var used = new System.Collections.Concurrent.ConcurrentBag<Fakes.FakeDbConnection>();
        provider.Handler = (cmd, ct) =>
        {
            used.Add(cmd.Fake);
            return Task.FromResult(cmd.CommandText.Contains("ORDER BY") ? Table([]) : Fakes.FakeResult.None);
        };
        var again = await services.DataCompare.StartAsync(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
            Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
            Key = ["id"],
        }, CancellationToken.None);
        Assert.False((await CompareDone(notifier, again.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
        Assert.Equal(!rollbackFails, used.Contains(reader));
    }

    [Fact]
    public async Task A_cancelled_read_that_stops_on_its_token_keeps_its_connection_open()
    {
        // The escalation only acts on a read still running StopGrace after the cancel (PostgreSQL, MySQL, Oracle stop at once).
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (services, notifier, provider, start, _) = await StartFakeCompare(async (cmd, source, ct) =>
        {
            if (!source) return Table([]);
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Fakes.FakeResult.None;
        });
        await using var _ = services;
        await entered.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        services.DataCompare.Cancel(new DataCompareRef { CompareId = start.CompareId });
        Assert.True((await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
        await Task.Delay(300); // past the grace
        Assert.All(provider.Opened, c => Assert.Equal(ConnectionState.Open, c.State));
        Assert.Equal(ExecState.Cancelled, services.Executions.Find(start.ExecutionId)!.State);
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: the source's reader has given its row and waits for a target the server never stops. Closing the
    /// target's connection ends both reads, so the source's stays open and goes back to the pool (it was closed as well);
    /// where the source's own end then hangs on the server, the second look closes it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, 0)] // read to its end, it waits too
    public async Task A_read_that_waits_for_the_stuck_other_side_keeps_its_connection(bool rollbackHangs, int rows = 2)
    {
        var (sourceRead, targetStuck) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Fakes.FakeDbConnection? mine = null, stuck = null;
        var (services, notifier, provider, start, sid) = await StartFakeCompare(async (cmd, source, _) =>
        {
            if (source)
            {
                mine = cmd.Fake;
                sourceRead.TrySetResult();
                return Table([.. new[] { "1", "2" }.Take(rows).Select(k => new[] { k, "v" })]);
            }
            stuck = cmd.Fake;
            targetStuck.TrySetResult();
            while (cmd.Fake.State == ConnectionState.Open) await Task.Delay(10); // the token is ignored
            throw new InvalidOperationException("The connection was closed.");
        }, p => { if (rollbackHangs) p.Transactions = new Fakes.FakePgTransactions(); });
        await using var _ = services;
        services.DataCompare.StopGrace = TimeSpan.FromMilliseconds(TestTime.Ms(600)); // the healthy side has to be done between the two looks
        await Task.WhenAll(sourceRead.Task, targetStuck.Task).WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        await Task.Delay(TestTime.Ms(300)); // the merge has the source's first row
        var inner = provider.Handler;
        provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText != "ROLLBACK" || cmd.Fake != mine) return await inner(cmd, ct);
            while (cmd.Fake.State == ConnectionState.Open) await Task.Delay(10);
            throw new InvalidOperationException("The connection was closed.");
        };
        services.DataCompare.Cancel(new DataCompareRef { CompareId = start.CompareId });
        Assert.True((await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
        await Task.Delay(services.DataCompare.StopGrace * 2.5); // past both looks
        Assert.NotEqual(ConnectionState.Open, stuck!.State);
        Assert.Equal(!rollbackHangs, mine!.State == ConnectionState.Open);
        var pool = services.Sessions.PoolFor(services.Sessions.Get(sid));
        Assert.Equal(rollbackHangs ? 0 : 1, pool.IdleCount);
        Assert.Equal(pool.Total, pool.IdleCount); // no slot is held
    }

    /// <summary>A side whose own read the cancel ended, and whose rollback then hangs, waits for nobody: the first look closes it.</summary>
    [Fact]
    public async Task A_read_the_cancel_ended_whose_rollback_hangs_is_closed_at_the_first_look()
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Fakes.FakeDbConnection? mine = null;
        var logs = new CapturingLoggerFactory();
        var (services, notifier, provider, start, _) = await StartFakeCompare((cmd, source, _) =>
        {
            if (!source) return Task.FromResult(Table([["1", "v"]]));
            mine = cmd.Fake;
            return Task.FromResult(Table([["1", "v"]]) with
            {
                WrapReader = (_, inner) => new Fakes.HookedReader(inner, _ => Task.FromResult(false), async (_, ct) =>
                {
                    reading.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return false;
                }),
            });
        }, p => p.Transactions = new Fakes.FakePgTransactions(), logs);
        await using var _ = services;
        services.DataCompare.StopGrace = TimeSpan.FromSeconds(1);
        await reading.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));
        var inner = provider.Handler;
        provider.Handler = async (cmd, ct) =>
        {
            if (cmd.CommandText != "ROLLBACK" || cmd.Fake != mine) return await inner(cmd, ct);
            while (cmd.Fake.State == ConnectionState.Open) await Task.Delay(10);
            throw new InvalidOperationException("The connection was closed.");
        };
        services.DataCompare.Cancel(new DataCompareRef { CompareId = start.CompareId });
        Assert.True((await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
        Assert.Contains("did not stop within 1 s of the cancel", Assert.Single(logs.Logger.Lines, l => l.Contains("did not stop within", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Closing_the_compare_s_result_stream_never_waits_for_a_driver_cancel_that_blocks()
    {
        // SqlClient's cancel on the read's token can block until the server answers. query.close cancels the compare's
        // execution on the RPC thread: the compare's own token must not run the drivers' cancels there (it was linked to
        // the execution's, so the close waited as long as the driver did).
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (services, notifier, _, start, _) = await StartFakeCompare(async (cmd, source, ct) =>
        {
            if (!source) return Table([]);
            using var blocking = ct.Register(() => Thread.Sleep(3000)); // the driver's cancel, blocking its caller
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return Fakes.FakeResult.None;
        });
        await using var _ = services;
        await entered.Task.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(10)));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        services.Executions.Close(start.ExecutionId);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"query.close waited {sw.ElapsedMilliseconds} ms");
        Assert.True((await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10))).Cancelled);
    }

    [Fact]
    public async Task A_target_read_error_reaches_the_compare_through_the_read_ahead()
    {
        // The target is read ahead on a task of its own: its failure must end the compare with that error, not hang it.
        var (services, notifier, _, start, _) = await StartFakeCompare((cmd, source, _) => source
            ? Task.FromResult(Table(Enumerable.Range(1, 100).Select(i => new object?[] { i.ToString(), "v" })))
            : throw new InvalidOperationException("target read failed"));
        await using var _ = services;
        var done = await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10));
        Assert.False(done.Cancelled);
        Assert.Contains("target read failed", done.Error);
        Assert.Equal(ExecState.Failed, services.Executions.Find(start.ExecutionId)!.State);
    }

    [Fact]
    public async Task A_merge_that_ends_early_stops_the_target_read_ahead_and_returns_both_connections()
    {
        // The source's keys go out of order at its third row while the target's reader is parked on a full read-ahead
        // queue (5,000 rows, the queue holds 1,000): the compare fails, the target's reader is stopped and awaited, and
        // both pool connections are back before the compare reports its end.
        var (services, notifier, _, start, sid) = await StartFakeCompare((cmd, source, _) => Task.FromResult(source
            ? Table([["1", "v"], ["3", "v"], ["2", "v"]])
            : Table(Enumerable.Range(1, 5_000).Select(i => new object?[] { i.ToString(), "v" }))));
        await using var _ = services;
        var done = await CompareDone(notifier, start.CompareId, TimeSpan.FromSeconds(10));
        Assert.Contains("order", done.Error);
        var pool = services.Sessions.PoolFor(services.Sessions.Get(sid));
        Assert.Equal(pool.Total, pool.IdleCount);
    }

    [Fact]
    public async Task Merge_caps_recorded_diff_rows_while_counting_every_row()
    {
        var plan = Plan(1);
        var source = Enumerable.Range(1, 20).Select(i => new string?[] { i.ToString(), $"s{i}" }).ToArray();
        var target = Enumerable.Range(1, 20).Select(i => new string?[] { i.ToString(), i <= 5 ? $"s{i}" : $"t{i}" }).ToArray();
        var counts = new CompareCounts();
        var diffs = new List<DiffRow>();
        await DataComparer.MergeAsync(Rows(source).GetAsyncEnumerator(), Rows(target).GetAsyncEnumerator(), plan, counts,
            d => { if (diffs.Count < 4) diffs.Add(d); return ValueTask.CompletedTask; }, CancellationToken.None);
        Assert.Equal(5, counts.Identical);
        Assert.Equal(15, counts.Different);
        Assert.Equal(20, counts.SourceRows);
        Assert.Equal(20, counts.TargetRows);
        Assert.Equal(4, diffs.Count);
    }

    [Fact]
    public void Sync_preview_literals_and_cross_timezone_equality()
    {
        var ss = new SqlServerDataEdit();
        Assert.Equal("NULL", ss.PreviewLiteral("int", new GridValue { IsNull = true }));
        Assert.Equal("42", ss.PreviewLiteral("int", new GridValue { Text = "42" }));
        Assert.Equal("N'it''s'", ss.PreviewLiteral("nvarchar(20)", new GridValue { Text = "it's" }));
        Assert.Equal("0x0AFF", ss.PreviewLiteral("varbinary(10)", new GridValue { Text = "0x0AFF" }));
        // 8a review: an exact numeric written with an exponent goes out as the plain number it is ('1E5' fails as varchar
        // to numeric), digit by digit; float keeps its exponent; an int never takes one; an absurd exponent stays quoted.
        Assert.Equal("100000", ss.PreviewLiteral("decimal(18,2)", new GridValue { Text = "1E5" }));
        Assert.Equal("-0.00250", ss.PreviewLiteral("numeric(10,5)", new GridValue { Text = "-2.50e-3" }));
        Assert.Equal("15", ss.PreviewLiteral("money", new GridValue { Text = "1.5E+1" }));
        Assert.Equal("0.5", ss.PreviewLiteral("smallmoney", new GridValue { Text = ".5e0" }));
        Assert.Equal("123456789012345678901234567890.12", ss.PreviewLiteral("decimal(38,2)", new GridValue { Text = "1.2345678901234567890123456789012E29" }));
        Assert.Equal("1E5", ss.PreviewLiteral("float", new GridValue { Text = "1E5" }));
        Assert.Equal("'1E5'", ss.PreviewLiteral("int", new GridValue { Text = "1E5" }));
        Assert.Equal("'1E999'", ss.PreviewLiteral("decimal(38,0)", new GridValue { Text = "1E999" }));
        Assert.Equal("'NaN'", ss.PreviewLiteral("decimal(18,2)", new GridValue { Text = "NaN" }));
        // The parameter the apply sends reads the same number.
        Assert.Equal(new System.Data.SqlTypes.SqlDecimal(100000m), SqlServerDataEdit.Convert(SqlServerDataEdit.TypeSpec.Parse("decimal(18,2)"), "1E5"));
        Assert.Equal(-0.25m, SqlServerDataEdit.Convert(SqlServerDataEdit.TypeSpec.Parse("money"), "-2.5e-1"));

        var pg = new PostgresDataEdit();
        Assert.Equal("NULL", pg.PreviewLiteral("integer", new GridValue { IsNull = true }));
        Assert.Equal("'it''s'", pg.PreviewLiteral("text", new GridValue { Text = "it's" }));
        // L7: an escape string, so \x reads the same whatever standard_conforming_strings is.
        Assert.Equal("E'\\\\x0aff'", pg.PreviewLiteral("bytea", new GridValue { Text = "0x0aff" }));

        // Same UTC instant in +02:00 and -04:00 compares equal.
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTimeOffset, ValueKind.DateTimeOffset,
            "2026-10-21 12:00:00 +02:00", "2026-10-21 06:00:00 -04:00", O));
        Assert.True(KeyComparers.ValuesEqual(ValueKind.DateTimeOffset, ValueKind.DateTimeOffset,
            "2026-10-21 12:00:00.002 +02:00", "2026-10-21 06:00:00.000 -04:00", O with { TimeToleranceMs = 3 }));
    }

    [Theory]
    [InlineData("SELECT id FROM dbo.t;", "", "SELECT id FROM dbo.t")]
    [InlineData("WITH c AS (SELECT 1 AS id) SELECT id FROM c;", "WITH c AS (SELECT 1 AS id)\n", "SELECT id FROM c")]
    [InlineData("SELECT id FROM dbo.t ORDER BY id DESC", "", "SELECT id FROM dbo.t")]
    [InlineData("SELECT TOP (5) id FROM dbo.t ORDER BY id", "", "SELECT TOP (5) id FROM dbo.t ORDER BY id")]
    [InlineData("SELECT id FROM dbo.t ORDER BY id OFFSET 0 ROWS", "", "SELECT id FROM dbo.t ORDER BY id OFFSET 0 ROWS")]
    [InlineData("SELECT id FROM dbo.t -- trailing note", "", "SELECT id FROM dbo.t")]
    [InlineData("SELECT 1 AS id UNION ALL SELECT 2 ORDER BY id; /* done */", "", "SELECT 1 AS id UNION ALL SELECT 2")]
    public void Sql_server_custom_queries_become_valid_derived_tables(string sql, string prefix, string body)
    {
        var ss = new SqlServerDataCompare();
        Assert.Null(ss.QueryRefusal(sql));
        Assert.Equal((prefix, body), ss.DerivedQuery(sql));
        // What the service runs parses as one SELECT.
        var (p, b) = ss.DerivedQuery(sql);
        Assert.Null(ss.QueryRefusal($"{p}SELECT * FROM (\n{b}\n) AS q WHERE 1 = 0"));
    }

    [Theory]
    [InlineData("SELECT id FROM t;", "SELECT id FROM t")]
    [InlineData("WITH c AS (SELECT 1 AS id) SELECT id FROM c ORDER BY id;", "WITH c AS (SELECT 1 AS id) SELECT id FROM c ORDER BY id")]
    [InlineData("SELECT ';' AS semi -- note\n;", "SELECT ';' AS semi")]
    [InlineData("  VALUES (1, 'a') /* c */", "VALUES (1, 'a')")]
    public void Postgres_custom_queries_keep_with_and_order_by_and_lose_trailing_noise(string sql, string body)
    {
        var pg = new PostgresDataCompare();
        Assert.Null(pg.QueryRefusal(sql));
        Assert.Equal(("", body), pg.DerivedQuery(sql));
    }

    // ------------------------------------------------------------------ batch and kept-diff sizes (L21)

    /// <summary>A fake SQL Server with tables dbo.s and dbo.t (id int, v nvarchar) whose ordered reads return the rows given.</summary>
    internal static async Task<(Querithm.Host.Services Services, CapturingNotifier Notifier, string Sid)> FakeCompareAsync(IFrameSink frames, object?[][] source, object?[][] target,
        Action<Fakes.FakeDbProvider>? setup = null, Microsoft.Extensions.Logging.ILoggerFactory? logs = null)
    {
        var provider = new Fakes.FakeDbProvider { DataCompareImpl = new SqlServerDataCompare(), DataEditImpl = new SqlServerDataEdit() };
        provider.Handler = (cmd, ct) =>
        {
            if (!cmd.CommandText.Contains("ORDER BY")) return Task.FromResult(Fakes.FakeResult.None);
            var rows = cmd.CommandText.Contains("[s]") ? source : target;
            return Task.FromResult(new Fakes.FakeResult([Fakes.FakeResult.Table([("c0", typeof(string)), ("c1", typeof(string))], rows)]));
        };
        setup?.Invoke(provider);
        var notifier = new CapturingNotifier();
        var services = Querithm.Host.Services.Create(Querithm.Core.Store.LocalStore.InMemory(), frames, notifier,
            logs ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new Querithm.Core.Sessions.ProviderRegistry([provider]));
        var profile = services.Profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        services.Metadata.Store.ApplyRefresh(profile.Id, "db", true,
            [new ObjectStamp(1, "dbo", "s", ObjectKind.Table, 1, null), new ObjectStamp(2, "dbo", "t", ObjectKind.Table, 1, null)], [],
            new MetadataBundle(
            [
                new ColumnRow(1, 1, "id", "int", null, null, null, false, false, false, null), new ColumnRow(1, 2, "v", "nvarchar", -1, null, null, true, false, false, null),
                new ColumnRow(2, 1, "id", "int", null, null, null, false, false, false, null), new ColumnRow(2, 2, "v", "nvarchar", -1, null, null, true, false, false, null),
            ], [], [], []), "16");
        services.Metadata.Cache.Invalidate(profile.Id, "db");
        var sid = services.Sessions.Open(new SessionOpenParams { ProfileId = profile.Id, Secret = "x", Database = "db" }).SessionId;
        return (services, notifier, sid);
    }

    internal static async Task<(DataCompareStart Start, DataCompareProgressEvent Done)> CompareAsync(Querithm.Host.Services services, CapturingNotifier notifier, string sid,
        bool expectError = false)
    {
        var start = await services.DataCompare.StartAsync(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
            Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
            Key = ["id"],
        }, CancellationToken.None);
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        DataCompareProgressEvent? done;
        while ((done = notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the compare did not finish");
            await Task.Delay(10);
        }
        if (!expectError) Assert.Null(done.Error);
        return (start, done);
    }

    internal static object?[][] Rows(int count, int chars) => Enumerable.Range(1, count).Select(i => new object?[] { i.ToString(), new string('x', chars) + i }).ToArray();

    [Fact]
    public async Task Diff_batches_flush_at_4_MB_as_query_batches_do_not_only_at_1000_rows()
    {
        // Before, a batch was 1,000 diff rows whatever their size: 300 rows of 20,000-character values went out as one ~12 MB
        // frame, and long enough values reached the 256 MiB frame cap.
        var frames = new CapturingFrames();
        var (services, notifier, sid) = await FakeCompareAsync(frames, Rows(300, 20_000), []);
        await using var _ = services;
        var (start, done) = await CompareAsync(services, notifier, sid);
        Assert.Equal(300, done.SourceOnly);
        var batches = frames.For(start.ExecutionId).Where(f => f.Kind == FrameKind.Batch).ToList();
        Assert.True(batches.Count >= 3, $"{batches.Count} batch(es)");
        Assert.All(batches, b => Assert.True(b.Payload.Length < Querithm.Core.Execution.ResultSetEncoder.MaxBatchBytes + 100_000, $"{b.Payload.Length} bytes"));
        Assert.Equal(300, batches.Sum(b => TestHost.ReadBatch(b.Payload).Length));
    }

    [Fact]
    public async Task Kept_differences_stop_at_the_byte_budget_with_a_note_while_every_row_is_still_counted()
    {
        var frames = new CapturingFrames();
        var (services, notifier, sid) = await FakeCompareAsync(frames, Rows(2_000, 1_000), Rows(10, 5));
        await using var _ = services;
        services.DataCompare.KeptBytesLimit = 500_000;
        var (start, done) = await CompareAsync(services, notifier, sid);
        Assert.Equal(1_990 + 10, done.SourceOnly + done.Different);
        Assert.True(done.Truncated);
        Assert.InRange(done.Kept, 100, 400); // ~2.2 KB each
        Assert.Contains("0.5 MB one comparison may keep", done.TruncatedNote);
        Assert.Contains($"first {done.Kept:N0} differences", done.TruncatedNote);
        // The grid gets exactly what was kept, and the sync script says it covers only those.
        Assert.Equal(done.Kept, frames.For(start.ExecutionId).Where(f => f.Kind == FrameKind.Batch).Sum(b => TestHost.ReadBatch(b.Payload).Length));
        var sync = services.DataCompare.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true, Update = true, Delete = false });
        Assert.Contains(sync.Notes, n => n.Contains($"first {done.Kept:N0} differences only"));
        Assert.Equal(done.Kept, sync.Rows);
    }

    [Fact]
    public async Task The_row_cap_note_names_keep()
    {
        var frames = new CapturingFrames();
        var (services, notifier, sid) = await FakeCompareAsync(frames, Rows(30, 3), []);
        await using var _ = services;
        var start = await services.DataCompare.StartAsync(new DataCompareParams
        {
            Source = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "s" },
            Target = new DataCompareSide { SessionId = sid, Database = "db", Schema = "dbo", Table = "t" },
            Key = ["id"], Options = new DataCompareOptions { MaxDiffRows = 10 },
        }, CancellationToken.None);
        var end = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        DataCompareProgressEvent? done;
        while ((done = notifier.Of<DataCompareProgressEvent>().FirstOrDefault(e => e.CompareId == start.CompareId && e.Done)) == null)
        {
            Assert.True(DateTime.UtcNow < end, "the compare did not finish");
            await Task.Delay(10);
        }
        Assert.True(done.Truncated);
        Assert.Equal(10, done.Kept);
        Assert.Equal("Showing the first 10 differences (Keep): raise Keep to see more.", done.TruncatedNote);
        Assert.Equal(30, done.SourceOnly);
    }

    // ------------------------------------------------------------- a snapshot older than the table's DDL (Oracle ORA-01466)

    sealed class SnapshotError : System.Data.Common.DbException { public SnapshotError() : base("ORA-01466") { } }

    static Task<System.Data.Common.DbDataReader> Reader() => Task.FromResult<System.Data.Common.DbDataReader>(new System.Data.DataTable().CreateDataReader());

    [Fact]
    public async Task A_select_refused_for_its_snapshot_runs_once_more_in_a_new_one()
    {
        var (runs, snapshots) = (0, 0);
        var r = await DataCompareService.ExecuteWithSnapshotRetryAsync(
            _ => ++runs == 1 ? throw new SnapshotError() : Reader(), ex => ex is SnapshotError, TimeSpan.FromMilliseconds(10),
            _ => { snapshots++; return Task.CompletedTask; }, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal((2, 1), (runs, snapshots));
    }

    [Fact]
    public async Task Other_errors_and_a_second_refusal_are_the_compares_error()
    {
        var snapshots = 0;
        Task NewSnapshot(CancellationToken _) { snapshots++; return Task.CompletedTask; }
        await Assert.ThrowsAsync<InvalidOperationException>(() => DataCompareService.ExecuteWithSnapshotRetryAsync(
            _ => throw new InvalidOperationException("denied"), ex => ex is SnapshotError, TimeSpan.Zero, NewSnapshot, CancellationToken.None));
        Assert.Equal(0, snapshots);
        var runs = 0;
        await Assert.ThrowsAsync<SnapshotError>(() => DataCompareService.ExecuteWithSnapshotRetryAsync(
            _ => { runs++; throw new SnapshotError(); }, ex => ex is SnapshotError, TimeSpan.Zero, NewSnapshot, CancellationToken.None));
        Assert.Equal((2, 1), (runs, snapshots)); // one retry, never a loop
    }

    [Fact]
    public async Task A_cancel_during_the_wait_ends_the_read()
    {
        using var cts = new CancellationTokenSource();
        var runs = 0;
        var t = DataCompareService.ExecuteWithSnapshotRetryAsync(
            _ => { runs++; throw new SnapshotError(); }, ex => ex is SnapshotError, TimeSpan.FromMinutes(5), _ => Task.CompletedTask, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, runs);
    }

    /// <summary>SQL Server's dialect that refuses a read for its snapshot as Oracle does (ORA-01466), retried at once.</summary>
    sealed class SnapshotRefusingDialect(IDataCompareDialect inner) : IDataCompareDialect
    {
        public ValueKind KindOf(string? columnType) => inner.KindOf(columnType);
        public string OrderExpression(string columnExpr, ValueKind kind) => inner.OrderExpression(columnExpr, kind);
        public bool PadsTrailingSpaces => inner.PadsTrailingSpaces;
        public string? QueryRefusal(string sql) => inner.QueryRefusal(sql);
        public (string Prefix, string Body) DerivedQuery(string sql) => inner.DerivedQuery(sql);
        public string IsolationHint => inner.IsolationHint;
        public (string On, string Off)? IdentityInsert(string table) => inner.IdentityInsert(table);
        public string? InsertOverriding => inner.InsertOverriding;
        public int InsertBatch => inner.InsertBatch;
        public (string Begin, string Commit) SyncTransaction => inner.SyncTransaction;
        public bool EmptyTextIsNull => inner.EmptyTextIsNull;
        public string? ValueRefusal(string? columnType) => inner.ValueRefusal(columnType);
        public bool QueryTypesFromProvider => inner.QueryTypesFromProvider;
        public bool SnapshotTooOld(Exception ex) => ex is SnapshotError;
        public TimeSpan SnapshotRetryDelay => TimeSpan.Zero;
    }

    /// <summary>Every logger of the sidecar writes into one list (CLAUDE.md §3: what may reach the log file).</summary>
    sealed class CapturingLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public MonitorServiceTests.CapturingLogger Logger { get; } = new();
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => Logger;
        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
        public void Dispose() { }
    }

    /// <summary>
    /// A compare that stops on a key value (repeated, out of order, not a number) shows the value in the tab's message, but
    /// the log line says only the reason's code and the key's column names: key values are user data (CLAUDE.md §3), and
    /// before, the whole message — values included — was logged at Information level.
    /// </summary>
    [Theory]
    [InlineData("4242424242", "4242424242", "is not unique")]
    [InlineData("9191919191", "1717171717", "order the compare cannot reproduce")]
    [InlineData("SECRET-KEY-42", "SECRET-KEY-43", "is not a number")]
    public async Task A_compare_stopped_by_a_key_value_shows_it_in_the_tab_and_never_logs_it(string first, string second, string reason)
    {
        var logs = new CapturingLoggerFactory();
        var (services, notifier, sid) = await FakeCompareAsync(new CapturingFrames(), [[first, "a"], [second, "b"]], Rows(1, 2), logs: logs);
        await using var _ = services;
        var (_, done) = await CompareAsync(services, notifier, sid, expectError: true);
        Assert.Contains(reason, done.Error);
        Assert.True(done.Error!.Contains(first) || done.Error.Contains(second), done.Error); // the tab still names the row
        var logged = string.Join("\n", logs.Logger.Lines);
        Assert.Contains("failed", logged);
        Assert.Contains("id", logged); // the key's column name
        Assert.DoesNotContain(first, logged);
        Assert.DoesNotContain(second, logged);
    }

    /// <summary>SQL Server's dialect whose server may sort the key differently from the compare (as Oracle on WE8MSWIN1252).</summary>
    sealed class KeyOrderCaveatDialect(IDataCompareDialect inner, string? why, params string[] never) : IDataCompareDialect
    {
        public Task<IReadOnlyList<string>> NeverInsertableAsync(System.Data.Common.DbConnection connection, string schema, string table, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(table == "t" ? never : throw new InvalidOperationException("asked for the target only"));
        public System.Collections.Concurrent.ConcurrentQueue<string?> Asked { get; } = new();
        public ValueKind KindOf(string? columnType) => inner.KindOf(columnType);
        public string OrderExpression(string columnExpr, ValueKind kind) => inner.OrderExpression(columnExpr, kind);
        public bool PadsTrailingSpaces => inner.PadsTrailingSpaces;
        public string? QueryRefusal(string sql) => inner.QueryRefusal(sql);
        public (string Prefix, string Body) DerivedQuery(string sql) => inner.DerivedQuery(sql);
        public string IsolationHint => inner.IsolationHint;
        public (string On, string Off)? IdentityInsert(string table) => inner.IdentityInsert(table);
        public string? InsertOverriding => inner.InsertOverriding;
        public int InsertBatch => inner.InsertBatch;
        public (string Begin, string Commit) SyncTransaction => inner.SyncTransaction;
        public string? KeyOrderCaveat(System.Data.Common.DbConnection connection, string? columnType)
        {
            Asked.Enqueue(columnType);
            return why;
        }
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (CockroachDB: no OVERRIDING SYSTEM VALUE): a sync that would insert into a GENERATED ALWAYS
    /// identity column is refused with the column named, before a script exists; updates and deletes alone are scripted.
    /// </summary>
    [Fact]
    public async Task A_sync_that_inserts_into_a_generated_always_identity_column_is_refused_by_name()
    {
        var (services, notifier, sid) = await FakeCompareAsync(new CapturingFrames(), Rows(3, 2), Rows(2, 2), p =>
            p.DataCompareImpl = new KeyOrderCaveatDialect(p.DataCompareImpl!, null, "id"));
        await using var _ = services;
        var (start, done) = await CompareAsync(services, notifier, sid);
        Assert.Equal(1, done.SourceOnly);
        var ex = Assert.Throws<QuerithmException>(() => services.DataCompare.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = true }));
        Assert.Equal("compareIdentity", ex.Code);
        Assert.Contains("id in dbo.t is GENERATED ALWAYS AS IDENTITY", ex.Message);
        Assert.DoesNotContain("INSERT", services.DataCompare.SyncSql(new DataSyncSqlParams { CompareId = start.CompareId, Insert = false, Update = true, Delete = true }).Sql);
    }

    /// <summary>
    /// A server that may sort a key differently from the compare does not stop a compare whose keys arrive in order (plain
    /// keys sort alike either way); when they do arrive out of order, the merge's message names why.
    /// </summary>
    [Fact]
    public async Task Keys_out_of_order_on_a_server_with_a_caveat_name_it_and_keys_in_order_compare_as_before()
    {
        KeyOrderCaveatDialect? dialect = null;
        const string Why = "Oracle sorts VARCHAR2 text by the bytes of the database character set WE8MSWIN1252.";
        var (services, notifier, sid) = await FakeCompareAsync(new CapturingFrames(), Rows(3, 2), Rows(2, 2), p =>
            p.DataCompareImpl = dialect = new KeyOrderCaveatDialect(p.DataCompareImpl!, Why));
        await using (services)
        {
            var (_, done) = await CompareAsync(services, notifier, sid);
            Assert.Equal((1, 0, 2), (done.SourceOnly, done.TargetOnly, done.Identical));
            Assert.Contains("int", dialect!.Asked); // asked on each reading connection
        }

        var (s2, n2, sid2) = await FakeCompareAsync(new CapturingFrames(), Rows(3, 2).Reverse().ToArray(), Rows(2, 2), p =>
            p.DataCompareImpl = new KeyOrderCaveatDialect(p.DataCompareImpl!, Why));
        await using (s2)
        {
            var (_, failed) = await CompareAsync(s2, n2, sid2, expectError: true);
            Assert.Contains("returned keys in an order the compare cannot reproduce", failed.Error);
            Assert.Contains("id in the source: " + Why, failed.Error);
            Assert.DoesNotContain("id in the target", failed.Error); // only the side that arrived out of order
        }
    }

    [Theory]
    [InlineData("[s]")]
    [InlineData("[t]")]
    public async Task Either_sides_read_refused_for_its_snapshot_runs_again_in_a_new_read_only_transaction(string refused)
    {
        // CI run 44501859448: only the source read had the retry, so a target table created seconds before failed the compare
        // with ORA-01466 at once ("The compare failed, so there is nothing to sync").
        var sent = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var reads = 0;
        var (services, notifier, sid) = await FakeCompareAsync(new CapturingFrames(), Rows(3, 2), Rows(2, 2), p =>
        {
            p.DataCompareImpl = new SnapshotRefusingDialect(p.DataCompareImpl!);
            p.Transactions = new Fakes.FakePgTransactions();
            var rows = p.Handler;
            p.Handler = (cmd, ct) =>
            {
                sent.Enqueue(cmd.CommandText);
                if (cmd.CommandText.Contains("ORDER BY") && cmd.CommandText.Contains(refused) && Interlocked.Increment(ref reads) == 1)
                    throw new SnapshotError();
                return rows(cmd, ct);
            };
        });
        await using var _ = services;
        var (_, done) = await CompareAsync(services, notifier, sid); // no error
        Assert.Equal((1, 0, 2), (done.SourceOnly, done.TargetOnly, done.Identical));
        Assert.Equal(2, reads); // refused once, then read in the new snapshot
        // The refused read's transaction was rolled back and a new one begun: three read-only starts for two reads.
        Assert.Equal(3, sent.Count(c => c == "BEGIN TRANSACTION READ ONLY"));
    }
}
