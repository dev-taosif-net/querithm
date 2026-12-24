using System.Text;
using System.Text.Json;
using Querithm.Providers.Cassandra;

namespace Querithm.Tests;

/// <summary>
/// Phase D8: values, against bytes and texts recorded from Cassandra 4.1.12 and 5.0.9 (Cassandra/type-sheet.json: 227 values
/// of every type, edges included), and the texts a bind marker takes.
/// </summary>
public sealed class CassandraValueTests
{
    static CqlType Type(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        var r = new CqlReader(bytes);
        var nodes = 0;
        var t = CqlType.Read(ref r, ref nodes);
        Assert.Equal(0, r.Left);
        return t;
    }

    static CqlType Of(CqlKind kind) => CqlType.Of(kind);

    static string Literal(CqlType t, byte[] raw)
    {
        var b = new StringBuilder();
        CassandraValues.Literal(b, t, raw, 0);
        return b.ToString();
    }

    public static TheoryData<string> Servers => ["4.1.12", "5.0.9"];

    [Theory, MemberData(nameof(Servers))]
    public void Every_recorded_value_reads_shows_and_writes_as_measured(string server)
    {
        int read = 0, nulls = 0, encoded = 0;
        var wrong = new List<string>();
        foreach (var row in CassandraFrameTests.Data("type-sheet.json").GetProperty("rows").EnumerateArray())
        {
            foreach (var s in row.GetProperty("servers").EnumerateObject())
            {
                if (!s.Name.Contains(server, StringComparison.Ordinal)) continue;
                string? Text(string name) => s.Value.TryGetProperty(name, out var v) ? v.GetString() : null;
                var where = $"{row.GetProperty("type").GetString()} {row.GetProperty("inserted").GetString()}";
                void Same(string what, string? wanted, string? got) { if (wanted != got) wrong.Add($"{where}: {what} is {got}, wanted {wanted}"); }
                var type = Type(Text("wireTypeHex")!);
                Same("type", Text("wireType"), type.ToString());
                if (Text("rawHex") is not { } hex) { nulls++; continue; }
                var raw = Convert.FromHexString(hex);
                var value = CassandraValues.Decode(type, raw);
                Same("class", Text("clr"), value.GetType().Name);
                Same("text", Text("display"), CassandraValues.Show(type, raw));
                Same("literal", Text("literal"), Literal(type, raw));
                read++;
                // "yes" was measured by sending our bytes to the server. The others cannot come back the same: leading zeros of a
                // number, a boolean of 5, an old value with fewer fields, and a null pointer in the server itself.
                if (Text("encodeRoundTrips") != "yes") continue;
                Same("bytes from its text", hex, Convert.ToHexStringLower(CassandraValues.Encode(type, Text("display")!, "v")));
                if (type.Kind is not (CqlKind.Text or CqlKind.Ascii)) Same("bytes from its literal", hex, Convert.ToHexStringLower(CassandraValues.Encode(type, Text("literal")!, "v")));
                encoded++;
            }
        }
        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        Assert.Equal(server == "5.0.9" ? (206, 21, 186) : (176, 20, 156), (read, nulls, encoded)); // the whole sheet, no value skipped
    }

    [Theory]
    [InlineData("2026-12-23T10:15:30.5Z")]
    [InlineData("2026-12-23 10:15:30.500")] // no zone: UTC, as the grid shows it
    [InlineData("2026-12-23 10:15:30.500+0000")]
    [InlineData("2026-12-23 16:15:30.500+0600")]
    [InlineData("2026-12-23 16:15:30.500+06:00")]
    [InlineData("1798020930500")]
    public void A_moment_can_be_written_in_the_usual_ways(string text)
    {
        var t = Of(CqlKind.Timestamp);
        Assert.Equal("2026-12-23 10:15:30.500+0000", CassandraValues.Show(t, CassandraValues.Encode(t, text, "t")));
        Assert.Equal("2026-12-23 00:00:00.000+0000", CassandraValues.Show(t, CassandraValues.Encode(t, "2026-12-23", "t")));
    }

    /// <summary>Never cut, rounded or guessed: a text that is not exactly a value of the type is refused, and the error does not repeat it.</summary>
    [Theory]
    [InlineData(nameof(CqlKind.Int), "2147483648")]
    [InlineData(nameof(CqlKind.Int), "1,000")]
    [InlineData(nameof(CqlKind.Int), "")]
    [InlineData(nameof(CqlKind.Tinyint), "128")]
    [InlineData(nameof(CqlKind.Smallint), "-32769")]
    [InlineData(nameof(CqlKind.Bigint), "9223372036854775808")]
    [InlineData(nameof(CqlKind.Counter), "1.0")]
    [InlineData(nameof(CqlKind.Boolean), "yes")]
    [InlineData(nameof(CqlKind.Float), "1e39")]
    [InlineData(nameof(CqlKind.Double), "1e309")]
    [InlineData(nameof(CqlKind.Double), "12,5")]
    [InlineData(nameof(CqlKind.Varint), "12.0")]
    [InlineData(nameof(CqlKind.Decimal), "1e9999999999999999999")]
    [InlineData(nameof(CqlKind.Decimal), "abc")]
    [InlineData(nameof(CqlKind.Uuid), "zq-secret")]
    [InlineData(nameof(CqlKind.Inet), "1")]
    [InlineData(nameof(CqlKind.Inet), "1.2.3")]
    [InlineData(nameof(CqlKind.Inet), "192.168.010.001")]
    [InlineData(nameof(CqlKind.Inet), "0x0a.1.1.1")]
    [InlineData(nameof(CqlKind.Inet), "1.2.3.256")]
    [InlineData(nameof(CqlKind.Inet), "::ffff:010.0.0.1")]
    [InlineData(nameof(CqlKind.Int), "blobAsInt(0x")]
    [InlineData(nameof(CqlKind.Int), "blobAsBigint(0x)")]
    [InlineData(nameof(CqlKind.Int), "blobAsNothing(0x)")]
    [InlineData(nameof(CqlKind.Inet), "1.2.3.4:80")]
    [InlineData(nameof(CqlKind.Inet), "fe80::1%3")]
    [InlineData(nameof(CqlKind.Blob), "ff")]
    [InlineData(nameof(CqlKind.Blob), "0xf")]
    [InlineData(nameof(CqlKind.Date), "23/12/2026")]
    [InlineData(nameof(CqlKind.Date), "2026-02-30")]
    [InlineData(nameof(CqlKind.Time), "24:00:00")]
    [InlineData(nameof(CqlKind.Time), "10:60:00")]
    [InlineData(nameof(CqlKind.Time), "10:00:00.1234567891")]
    [InlineData(nameof(CqlKind.Time), "10:00")]
    [InlineData(nameof(CqlKind.Timestamp), "12/23/2026")]
    [InlineData(nameof(CqlKind.Timestamp), "2026-12-23 10:00:00.1234")]
    [InlineData(nameof(CqlKind.Duration), "10")]
    [InlineData(nameof(CqlKind.Duration), "-")]
    [InlineData(nameof(CqlKind.Duration), "3000000000d")]
    [InlineData(nameof(CqlKind.Duration), "9000000000000000000y")]
    [InlineData(nameof(CqlKind.Duration), "3000000h")]
    [InlineData(nameof(CqlKind.Ascii), "é")]
    public void A_text_that_is_no_value_of_the_type_is_refused_without_repeating_it(string kindName, string text)
    {
        var kind = Enum.Parse<CqlKind>(kindName);
        var ex = Assert.Throws<CassandraValueException>(() => CassandraValues.Encode(Of(kind), text, ":p"));
        Assert.StartsWith($"The value given for :p is no {Of(kind)}", ex.Message);
        if (text.Length > 4) Assert.DoesNotContain(text, ex.ToString());
        Assert.Null(ex.InnerException); // .NET's own message may repeat the text
    }

    /// <summary>list&lt;int&gt;, map&lt;text, list&lt;int&gt;&gt;, tuple&lt;int, text&gt; and a UDT {a int, "B b" text}, vector&lt;float, 2&gt;.</summary>
    [Theory]
    [InlineData("00200009", "[1, 2", ", or ] is missing at character 6")]
    [InlineData("00200009", "[1 2]", ", or ] is missing at character 4")]
    [InlineData("00200009", "1, 2", "[ is missing")]
    [InlineData("00200009", "[1, 2] x", "unexpected text at character 8")]
    [InlineData("00200009", "null", "null is chosen")]
    [InlineData("0021000d00200009", "{a: [1]}", "needs single quotes")]
    [InlineData("0021000d00200009", "{'a' [1]}", ": is missing")]
    [InlineData("003100020009000d", "(1)", ", is missing")]
    [InlineData("003100020009000d", "(1, 'a", "a closing ' is missing")]
    [InlineData("003000016b000175000200016100090003422062000d", "{b: 1}", "no such field")]
    public void A_wrong_literal_says_where_it_goes_wrong(string typeHex, string text, string why)
    {
        var ex = Assert.Throws<CassandraValueException>(() => CassandraValues.Encode(Type(typeHex), text, ":p"));
        Assert.Contains(why, ex.Message);
    }

    [Fact]
    public void Nested_literals_take_blanks_quotes_nulls_and_fields_in_any_order()
    {
        var udt = Type("003000016b000175000200016100090003422062000d");
        Assert.Equal("""{a: 1, "B b": 'it''s'}""", Literal(udt, CassandraValues.Encode(udt, "{ \"B b\" : 'it''s' ,\n a:1 }", "p")));
        Assert.Equal("""{a: null, "B b": null}""", Literal(udt, CassandraValues.Encode(udt, "{}", "p")));
        Assert.Equal("""{a: null, "B b": 'null'}""", Literal(udt, CassandraValues.Encode(udt, "{A: NULL, \"B b\": 'null'}", "p")));
        var tuple = Type("003100020009000d");
        Assert.Equal("(null, 'x')", Literal(tuple, CassandraValues.Encode(tuple, "(null,'x')", "p")));
        var list = Type("00200009");
        Assert.Equal("[1, blobAsInt(0x)]", Literal(list, CassandraValues.Encode(list, "[1, blobAsInt(0x)]", "p")));
        Assert.Equal("[]", Literal(list, CassandraValues.Encode(list, " [ ] ", "p")));
    }

    [Fact]
    public void Names_are_quoted_when_cql_needs_it()
    {
        Assert.Equal("abc_1", CassandraValues.Name("abc_1"));
        Assert.Equal("\"Abc\"", CassandraValues.Name("Abc"));
        Assert.Equal("\"a\"\"b\"", CassandraValues.Name("a\"b"));
        Assert.Equal("\"\"", CassandraValues.Name(""));
        Assert.Equal("\"1a\"", CassandraValues.Name("1a"));
        Assert.Equal("\"select\"", CassandraValues.Name("select"));
        Assert.Equal("\"true\"", CassandraValues.Name("true"));
        Assert.Equal("key", CassandraValues.Name("key"));
        // The server's 59 reserved words, each quoted: a word missing in the list would go out bare. The webview's list is compared with it (cqlStatements.test.ts).
        string[] reserved = [.. ("add allow alter and apply asc authorize batch begin by columnfamily create delete desc describe drop entries execute false from full grant if in index "
            + "infinity insert into is keyspace limit materialized modify nan norecursive not null of on or order primary rename revoke schema select set table to token true truncate "
            + "unlogged update use using view where with").Split(' ')];
        Assert.Equal(59, reserved.Length);
        Assert.All(reserved, w => Assert.Equal("\"" + w + "\"", CassandraValues.Name(w)));
    }

    [Theory]
    [InlineData("0000000700000001", "a collection of 7 elements")] // list count
    [InlineData("ffffffff", "a collection of -1 elements")]
    [InlineData("0000000100000005", "")]                          // element longer than the value
    [InlineData("00000001000000040000000100", "1 bytes left")]
    [InlineData("000000010000000100", "a int value of 1 bytes")]
    public void A_list_whose_lengths_lie_is_refused(string hex, string why)
    {
        var ex = Assert.Throws<CassandraProtocolException>(() => CassandraValues.Decode(Type("00200009"), Convert.FromHexString(hex)));
        Assert.Contains(why, ex.Message);
    }

    [Theory] // UserType(keyspace,hexname,hexfield:type)
    [InlineData("addr", "addr")]
    [InlineData("Addr", "\"Addr\"")]
    [InlineData("text", "\"text\"")] // bare it would read as the native type, and the value viewer goes by this name
    [InlineData("json", "\"json\"")]
    public void A_type_of_the_users_own_is_named_as_CQL_writes_it(string name, string shown)
    {
        var nodes = 0;
        var t = CqlType.FromClassName($"UserType(ks,{Convert.ToHexStringLower(System.Text.Encoding.UTF8.GetBytes(name))},61:Int32Type)", ref nodes);
        Assert.Equal((CqlKind.Udt, shown), (t.Kind, t.ToString()));
    }

    [Fact]
    public void A_class_name_that_does_not_parse_stays_an_unknown_type_shown_as_hex()
    {
        foreach (var name in new[] { "", "com.example.Mine", "ListType(", "ListType()", "MapType(Int32Type)", "VectorType(FloatType , 0)", "VectorType(FloatType , 99999999999)", "UserType(ks,zz,61:Int32Type)", "CompositeType(Int32Type,UTF8Type)", "ListType(Int32Type))" })
        {
            var nodes = 0;
            var t = CqlType.FromClassName(name, ref nodes);
            Assert.Equal((CqlKind.Custom, name), (t.Kind, t.ClassName));
            Assert.Equal("0x01ff", CassandraValues.Show(t, [1, 0xff]));
        }
    }
}
