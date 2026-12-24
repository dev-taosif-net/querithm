using System.Data;
using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using Querithm.Contract;
using Querithm.Core.Execution;
using Querithm.Core.Logging;
using Querithm.Providers.Postgres;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>Parameter binding per engine (never string substitution) and the log scrubber's secret shapes.</summary>
public class ParameterBindingTests
{
    static SqlParameter MssqlParam(QueryParameter p)
    {
        using var cmd = new SqlCommand();
        new SqlServerProvider().AddParameter(cmd, p);
        return Assert.Single(cmd.Parameters.Cast<SqlParameter>());
    }

    [Theory]
    [InlineData("int", SqlDbType.Int, 0)]
    [InlineData("nvarchar(50)", SqlDbType.NVarChar, 50)]
    [InlineData("VarChar ( 20 )", SqlDbType.VarChar, 20)]
    [InlineData("nvarchar(max)", SqlDbType.NVarChar, -1)]
    [InlineData("varbinary(max)", SqlDbType.VarBinary, -1)]
    [InlineData("small int", SqlDbType.SmallInt, 0)]
    [InlineData("datetime2", SqlDbType.DateTime2, 0)]
    public void SqlServer_parameter_types_and_sizes_come_from_the_declared_type(string type, SqlDbType expected, int size)
    {
        var prm = MssqlParam(new QueryParameter { Name = "p", Type = type, Value = "1" });
        Assert.Equal(expected, prm.SqlDbType);
        if (size != 0) Assert.Equal(size, prm.Size);
        Assert.Equal("@p", prm.ParameterName);
        Assert.Equal("1", prm.Value);
    }

    [Fact]
    public void SqlServer_decimal_parameter_carries_precision_and_scale()
    {
        var prm = MssqlParam(new QueryParameter { Name = "@d", Type = "decimal(12, 3)", Value = "1.5" });
        Assert.Equal(SqlDbType.Decimal, prm.SqlDbType);
        Assert.Equal(12, prm.Precision);
        Assert.Equal(3, prm.Scale);
        Assert.Equal("@d", prm.ParameterName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not_a_real_type")]
    [InlineData("int(((")]
    public void SqlServer_unknown_or_missing_type_falls_back_to_nvarchar(string? type)
    {
        var prm = MssqlParam(new QueryParameter { Name = "x", Type = type, Value = "v" });
        Assert.Equal(SqlDbType.NVarChar, prm.SqlDbType);
    }

    [Fact]
    public void SqlServer_null_value_binds_DBNull()
    {
        Assert.Equal(DBNull.Value, MssqlParam(new QueryParameter { Name = "x", Type = "int", IsNull = true, Value = "5" }).Value);
        Assert.Equal(DBNull.Value, MssqlParam(new QueryParameter { Name = "x", Type = "int", Value = null }).Value);
    }

    [Theory]
    [InlineData(":name", "name")]
    [InlineData("@name", "name")]
    [InlineData("name", "name")]
    public void Postgres_named_parameters_are_untyped_text_and_strip_sigils(string given, string bound)
    {
        using var cmd = new NpgsqlCommand();
        new PostgresProvider().AddParameter(cmd, new QueryParameter { Name = given, Value = "42" });
        var prm = Assert.Single(cmd.Parameters.Cast<NpgsqlParameter>());
        Assert.Equal(bound, prm.ParameterName);
        Assert.Equal(NpgsqlDbType.Unknown, prm.NpgsqlDbType);
        Assert.Equal("42", prm.Value);
    }

    [Fact]
    public void Postgres_positional_parameter_has_no_name_and_null_binds_DBNull()
    {
        using var cmd = new NpgsqlCommand();
        new PostgresProvider().AddParameter(cmd, new QueryParameter { Name = "$1", IsNull = true });
        var prm = Assert.Single(cmd.Parameters.Cast<NpgsqlParameter>());
        Assert.True(string.IsNullOrEmpty(prm.ParameterName) || !prm.ParameterName.Contains('$'));
        Assert.Equal(DBNull.Value, prm.Value);
    }
}

public class LogScrubberShapesTests
{
    [Theory]
    [InlineData("Server=x;Password=\"p;w d\";Trusted=1", "p;w d")]
    [InlineData("Server=x;pwd='single quoted';A=1", "single quoted")]
    [InlineData("Server=x;Password={br;ace};A=1", "br;ace")]
    [InlineData("Server=x;PASSWORD = bare123;A=1", "bare123")]
    [InlineData("Authorization: Bearer abc.def.ghi", "abc.def.ghi")]
    [InlineData("authorization : Basic dXNlcjpwdw==", "dXNlcjpwdw==")]
    [InlineData("Authorization: rawtoken999", "rawtoken999")]
    [InlineData("{\"token\": \"a\\\"b-secret\"}", "b-secret")]
    [InlineData("{\"accessToken\":\"tok-123\", \"x\": 1}", "tok-123")]
    [InlineData("{\"Secret\" : \"s3cr3t\"}", "s3cr3t")]
    [InlineData("Access Token=eyJhbGciOi; Other=1", "eyJhbGciOi")]
    [InlineData("accesstoken=zzz999", "zzz999")]
    public void Secret_shapes_are_masked(string input, string secret)
    {
        var scrubbed = LogScrubber.Scrub(input);
        Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("***", scrubbed);
    }

    /// <summary>A key is found wherever a word begins, after a digit or a letter of another alphabet too.</summary>
    [Theory]
    [InlineData("1password=hidden-one;x", "1password=***;x")]
    [InlineData("\u00e9token: hidden-two rest", "\u00e9token: *** rest")]
    [InlineData("-x-api-key=hidden-three", "-x-api-key=***")]
    public void A_key_behind_another_character_is_found(string input, string expected) => Assert.Equal(expected, LogScrubber.Scrub(input));

    /// <summary>Such a key's value may be the name of the next key: the secret behind that one is masked as it was before.</summary>
    [Theory]
    [InlineData("1password: --password hidden-one", "1password: *** ***")]
    [InlineData("v2token: Authorization: Basic aGlkZGVuLW9uZQ==", "v2token: *** ***")]
    [InlineData("step2token: password= hidden-one", "step2token: ***")]
    [InlineData("1my-password=hidden-one", "1my-password=***")]
    [InlineData("a://b://c:hidden-one@h a://b:@h x://y:8443/p@q", "a://b:***@h a://b:***@h x://y:8443/p@q")]
    [InlineData("password={hidden;one}}two};x", "password=***;x")]
    [InlineData("--password password = ;hidden-one", "--password ***")]
    public void A_key_inside_a_word_hides_no_other(string input, string expected) => Assert.Equal(expected, LogScrubber.Scrub(input));

    /// <summary>The end of a value is looked for over 1,000 characters: what is longer hides more, never less.</summary>
    [Fact]
    public void A_value_without_a_near_end_hides_the_rest()
    {
        string x = new('x', 1_100), pairs = string.Concat(Enumerable.Repeat("}}", 600));
        Assert.Equal("Password=***", LogScrubber.Scrub($"Password={{{x};hidden-tail}};Port=1"));
        Assert.Equal("Password=***", LogScrubber.Scrub($"Password={{a{pairs}{x};hidden-tail}};Port=1"));
        Assert.Equal("Password=***;Port=1", LogScrubber.Scrub($"Password={{{x[..900]};hidden-tail}};Port=1"));
        foreach (var n in new[] { 998, 999, 1_000, 1_001 })
            Assert.DoesNotContain("hidden", LogScrubber.Scrub($"Password={{{x[..n]}}}}};hidden;tail}};Port=1"));
        Assert.Equal("Password=***;Port=1", LogScrubber.Scrub($"Password=a {x} hidden-tail;Port=1"));
        Assert.Equal("Password=***\nnext", LogScrubber.Scrub($"Password=a {x} hidden-tail\nnext"));
        Assert.Equal("Password=*** failed", LogScrubber.Scrub("Password=hidden-one failed"));
        Assert.Equal("{\"password\":[\"***\"]", LogScrubber.Scrub("{\"password\":[\"hidden-one\", \"hidd")); // cut off
        Assert.Equal($"{x}postgres://app:***@db/x", LogScrubber.Scrub($"{x}postgres://app:hidden-one@db/x"));
    }

    /// <summary>Each value a pattern found is masked wherever else it stands, also inside another one and URL-encoded.</summary>
    [Fact]
    public void A_value_is_masked_wherever_it_stands()
    {
        Assert.Equal("password=*** token=*** and ***, ***, x***y", LogScrubber.Scrub("password=hidden-one token=den-one-two and hidden-one-two, HIDDEN-ONE, xhidden-oney"));
        Assert.Equal("token: *** in ?t=***&u=***", LogScrubber.Scrub("token: hid/den in ?t=hid%2Fden&u=hid/den"));
        // The blank at a value's end is no part of what is looked for: it parts "--password x" from the next key.
        Assert.DoesNotContain("x9", LogScrubber.Scrub("--password hidden2 'password': 'x9' \"token\":\"den2 \""));
    }

    /// <summary>
    /// The values are found in one pass; this is the rule it must keep, written the slow way: each value's every place is hidden, and
    /// places that overlap become one ***.
    /// </summary>
    [Fact]
    public void Masking_in_one_pass_hides_every_place_of_every_value()
    {
        var random = new Random(8);
        string Text(string letters, int max) => new([.. Enumerable.Range(0, random.Next(max + 1)).Select(_ => letters[random.Next(letters.Length)])]);
        for (var round = 0; round < 40_000; round++)
        {
            // Few letters, so that values overlap and hold one another; the Kelvin sign and the dotless i have a case of their own.
            var letters = round % 2 == 0 ? "ab" : "aAbB/% \u212Ak\u0131I\uD83D\uDE00";
            var text = Text(letters, 40);
            var values = Enumerable.Range(0, random.Next(1, 6)).Select(_ => Text(letters, 7)).ToList();
            var hidden = new bool[text.Length + 1];
            var starts = new bool[text.Length + 1];
            var places = values.Select(v => v.Trim() is { Length: >= LogScrubber.MinRegisteredLength } t ? t : v).Where(v => v.Length >= LogScrubber.MinRegisteredLength)
                .SelectMany(v => new[] { v, Uri.EscapeDataString(v) }).Distinct()
                .SelectMany(f => Enumerable.Range(0, Math.Max(0, text.Length - f.Length + 1)).Where(i => string.Compare(text, i, f, 0, f.Length, StringComparison.OrdinalIgnoreCase) == 0).Select(i => (From: i, To: i + f.Length)))
                .Order().ToList();
            var expected = new System.Text.StringBuilder();
            int copied = 0, end = 0;
            foreach (var (from, to) in places)
            {
                if (from >= end) expected.Append(text, copied, from - copied).Append("***");
                copied = end = Math.Max(end, to);
            }
            Assert.Equal(expected.Append(text, copied, text.Length - copied).ToString(), LogScrubber.MaskValues(text, values));
        }
    }

    [Fact]
    public void Thousands_of_values_are_masked_in_one_pass()
    {
        // S10: whether the text holds a '%' was asked again for each value: 28 s for this one.
        var values = Enumerable.Range(0, 125_000).Select(i => $"v{i:x6}").ToList();
        var text = string.Concat(values.Select(v => $"password={v};"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.DoesNotContain("v0", LogScrubber.MaskValues(text, values), StringComparison.Ordinal);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TestTime.Of(TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void A_message_of_many_million_characters_is_cut_and_a_secret_at_the_cut_is_not_shown()
    {
        LogScrubber.RegisterSecret("Tr0ub4dor-at-the-cut");
        var cut = LogScrubber.MaxChars;
        foreach (var at in new[] { cut - 1, cut - 5, cut - 12, cut - 40 })
        {
            foreach (var secret in new[] { "Tr0ub4dor-at-the-cut", "password=Hunter2-at-the-cut;" })
            {
                var shown = LogScrubber.Scrub(new string(' ', at) + secret + new string(' ', 3_000_000));
                Assert.InRange(shown.Length, 1, cut + 1);
                Assert.DoesNotContain("Tr0", shown, StringComparison.Ordinal);
                Assert.DoesNotContain("Hun", shown, StringComparison.Ordinal);
            }
        }
        Assert.Equal(3_000, LogScrubber.Scrub(new string('a', 3_000)).Length);
        // The place where the text was cut, near enough for the rest to be kept: a value before it became ***.
        for (var at = 12; at < 20; at++)
        {
            var text = "password=" + new string('p', 900_000) + ";" + new string(' ', cut + 1_000 - 900_010 - at) + "Tr0ub4dor-at-the-cut" + new string(' ', 3_000_000);
            var shown = LogScrubber.Scrub(text);
            Assert.DoesNotContain("Tr0", shown, StringComparison.Ordinal);
            Assert.EndsWith("…", shown, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Every log line and every error of a server passes through the scrubber: a text made to be slow must not stop the sidecar.
    /// What grows with the square of the text takes seconds to hours here: "-_" 39 s at 20,000 characters, many different passwords
    /// 23 s at this length.
    /// </summary>
    [Fact]
    public void A_long_text_takes_no_longer_than_its_length()
    {
        const int length = 400_000; // a multiple of 4: a quarter of each text is timed when the whole took long
        string[] units =
        [
            "-_", "a-", "a.", "a+", "a:", "_password", "password", "password ", "password=", "password=a ", "password='", "password=\"", "password={", "password={;", "password={}}", "password: ", "'password'", "'password':'", "'a", "\"", "\\", "\\\"",
            "\\\"password", "\"password\":", "\"password\":[", "\"password\":\"", "--a", "--", "--password ", "--password", "\"--a", "access ", "access token", "access token=", "authorization: ", "a://", "a://b:", "a://b:c@", "a://b:1", "%41", "%", "['", "m['password']", "$$", "'pass':$$",
            "1password", "1a-", "1password={;", "\u00e9password: ",
        ];
        (string Start, char Fill)[] tails = [("password:", ' '), ("password=", ' '), ("password", ' '), ("(using password:", ' '), ("password={", '}'), ("password=\"", '"'), ("\\\"password\\\":\\\"", '\\'), ("authorization:", ' '), ("--password", ' '), ("a://b:", '1'), ("1password:", ' '), ("\"password\":[", ' ')];
        var slow = new List<string>();
        static double Ms(string text)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            LogScrubber.Scrub(text);
            return watch.Elapsed.TotalMilliseconds;
        }
        void Time(string name, string text)
        {
            var whole = Ms(text);
            if (whole <= 2_000) return;
            // A busy machine, or the square? Four times the text then takes sixteen times as long, not four.
            var quarter = Enumerable.Range(0, 3).Min(_ => Ms(text[..(length / 4)]));
            for (var run = 0; run < 2 && whole > 9 * quarter; run++) whole = Math.Min(whole, Ms(text));
            if (whole > 9 * quarter) slow.Add($"{name}: {quarter:F0} ms, and {whole:F0} ms for four times the text");
        }
        foreach (var unit in units) Time(unit, string.Concat(Enumerable.Repeat(unit, length / unit.Length)));
        foreach (var (start, fill) in tails) Time(start + fill, start + new string(fill, length));
        // Thousands of values: with other first characters and with the same ones, short ones all along a long one.
        Time("different passwords", string.Concat(Enumerable.Range(0, length / 16).Select(i => $"password=v{i:x5};")));
        Time("different tokens", string.Concat(Enumerable.Range(0, length / 14).Select(i => $"token: v{i:x5}\n")));
        Time("tokens that begin alike", string.Concat(Enumerable.Range(0, length / 16).Select(i => $"token: abc{i:x5}\n")));
        Time("a token of tokens", string.Concat(Enumerable.Range(0, 100).Select(i => $"token: zq{i:000} ")) + "token: bcab token: " + string.Concat(Enumerable.Repeat("abc", length / 3)));
        Time("a token in itself", "token: " + new string('a', length / 2) + "b token: " + new string('a', length / 2));
        Assert.Empty(slow);
    }

    [Fact]
    public void Text_without_secrets_and_empty_input_pass_through()
    {
        Assert.Equal("", LogScrubber.Scrub(null));
        Assert.Equal("", LogScrubber.Scrub(""));
        Assert.Equal("SELECT 1 FROM passwords", LogScrubber.Scrub("SELECT 1 FROM passwords"));
    }

    [Fact]
    public void Registered_secrets_are_masked_wherever_they_appear_and_short_ones_are_ignored()
    {
        LogScrubber.RegisterSecret("zq-unique-secret-77");
        LogScrubber.RegisterSecret("ab");
        LogScrubber.RegisterSecret(null);
        Assert.Equal("x *** y ***", LogScrubber.Scrub("x zq-unique-secret-77 y zq-unique-secret-77"));
        Assert.Equal("ab cd", LogScrubber.Scrub("ab cd"));
    }
}

public class StatisticsParserShapesTests
{
    [Fact]
    public void Io_line_parses_every_counter()
    {
        var s = StatisticsParser.Parse("Table 'Orders'. Scan count 3, logical reads 40, physical reads 2, read-ahead reads 7, lob logical reads 9.", 2)!;
        Assert.Equal("io", s.Kind);
        Assert.Equal("Orders", s.Table);
        Assert.Equal(2, s.BatchIndex);
        Assert.Equal(3, s.ScanCount);
        Assert.Equal(40, s.LogicalReads);
        Assert.Equal(2, s.PhysicalReads);
        Assert.Equal(7, s.ReadAheadReads);
        Assert.Equal(9, s.LobLogicalReads);
    }

    [Fact]
    public void Io_line_with_missing_counters_leaves_them_null()
    {
        var s = StatisticsParser.Parse("Table 'T'. Scan count 1, logical reads 5.", 0)!;
        Assert.Equal(5, s.LogicalReads);
        Assert.Null(s.PhysicalReads);
        Assert.Null(s.LobLogicalReads);
    }

    [Theory]
    [InlineData("SQL Server Execution Times:\n   CPU time = 15 ms,  elapsed time = 20 ms.", "time", 15, 20)]
    [InlineData("SQL Server parse and compile time: \n   CPU time = 3 ms, elapsed time = 4 ms.", "compile", 3, 4)]
    public void Time_lines_distinguish_compile_from_execution(string msg, string kind, double cpu, double elapsed)
    {
        var s = StatisticsParser.Parse(msg, 1)!;
        Assert.Equal(kind, s.Kind);
        Assert.Equal(cpu, s.CpuMs);
        Assert.Equal(elapsed, s.ElapsedMs);
    }

    [Fact]
    public void Unrelated_messages_are_not_statistics() => Assert.Null(StatisticsParser.Parse("(1 row affected)", 0));
}
