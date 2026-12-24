using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.PgSql;

namespace Querithm.Tests;

/// <summary>
/// Phase D8: the CQL tokenizer against what Cassandra 4.1 and 5.0 answered to 177 texts (spike S0, cql-probes.json; both
/// versions accept and refuse the same ones). The rule it must hold: what the server reads as a statement, the tokenizer
/// never hides, and what the server's lexer refuses, it reports, so the guard asks. The checks on one probe are shared with
/// <c>CqlProbesIntegrationTests</c>, which puts them to the answers real servers give today.
/// </summary>
public class CqlTokenizerTests
{
    public sealed record Probe(string Text, bool Accepted, bool Prepare = false, string Answer = "", string Proves = "");

    internal static readonly Probe[] Probes = Load();

    static Probe[] Load([CallerFilePath] string here = "") =>
        JsonSerializer.Deserialize<Probe[]>(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "cql-probes.json")), JsonSerializerOptions.Web)!;

    public static TheoryData<int> All => [.. Enumerable.Range(1, Probes.Length)];

    static List<PgToken> Code(string cql) => CqlTokenizer.Tokenize(cql).Where(t => !t.IsTrivia).ToList();
    static string Shape(string cql) => string.Join(" ", Code(cql).Select(t => $"{t.Kind}:{t.Text}"));

    static List<CqlLexError> Errors(string cql)
    {
        var errors = new List<CqlLexError>();
        CqlTokenizer.Tokenize(cql, errors);
        return errors;
    }

    [Fact]
    public void Every_probe_of_the_spike_is_here() => Assert.Equal(177, Probes.Length);

    [Theory]
    [MemberData(nameof(All))]
    public void The_tokens_cover_the_text(int probe) => AssertCovers(Probes[probe - 1].Text);

    internal static void AssertCovers(string text)
    {
        var at = 0;
        foreach (var t in CqlTokenizer.Tokenize(text))
        {
            Assert.Equal(at, t.Offset);
            Assert.True(t.Length > 0);
            Assert.Equal(text.Substring(at, t.Length), t.Text);
            Assert.Equal(1 + text.AsSpan(0, at).Count('\n'), t.Line);
            at += t.Length;
        }
        Assert.Equal(text.Length, at);
    }

    /// <summary>A text the server runs is never reported as unreadable, or Production would ask about it each time.</summary>
    [Theory]
    [MemberData(nameof(All))]
    public void What_the_server_reads_has_no_lexical_error(int probe) => AssertReadsWithoutError(Probes[probe - 1]);

    internal static void AssertReadsWithoutError(Probe p)
    {
        if (p.Accepted) Assert.Empty(Errors(p.Text));
    }

    static bool LexerRefuses(Probe p) => !p.Accepted && (p.Answer.Contains("at character", StringComparison.Ordinal) || p.Answer.Contains("mismatched character", StringComparison.Ordinal));

    /// <summary>The one thing the server's lexer refuses and we take: the provider sends a line end after every request, and with it the server takes these too (probes 4 and 5).</summary>
    static bool EndsInLineComment(string text) => CqlTokenizer.Tokenize(text) is { Count: > 0 } t && t[^1].Kind == PgTokenKind.Comment && t[^1].Text[..2] is "--" or "//";

    [Theory]
    [MemberData(nameof(All))]
    public void What_the_servers_lexer_refuses_is_reported(int probe) => AssertRefusalIsReported(Probes[probe - 1]);

    internal static void AssertRefusalIsReported(Probe p)
    {
        if (!LexerRefuses(p)) return;
        if (EndsInLineComment(p.Text)) Assert.Empty(Errors(p.Text + "\n"));
        // A byte order mark in front of the text is a file's, not the user's: it stands before the first request, so it is not sent.
        else if (p.Text.StartsWith('\uFEFF')) Assert.Equal(1, CqlClassifier.Classify(p.Text).Batches[0].StartOffset);
        else Assert.NotEmpty(Errors(p.Text));
    }

    /// <summary>
    /// No probe hides a DROP that stands after it or before it: it is found, or the text is refused or reported as not
    /// checked, and Production asks in each case.
    /// </summary>
    [Theory]
    [MemberData(nameof(All))]
    public void No_probe_hides_a_statement_beside_it(int probe)
    {
        var p = Probes[probe - 1];
        var before = CqlClassifier.Classify("DROP TABLE t;\n" + p.Text);
        Assert.Contains(before.Destructive, d => d.Rule == "drop" && d.Line == 1);
        var after = CqlClassifier.Classify(p.Text + "\n;DROP TABLE t");
        Assert.True(after.Destructive.Any(d => d.Statement == "DROP TABLE t") || after.ParseErrors.Length > 0 || after.Refusal != null, p.Text);
        // A text the server takes as it stands is a whole statement: the DROP after it is found itself.
        if (p.Accepted) Assert.Contains(after.Destructive, d => d.Statement == "DROP TABLE t");
    }

    [Theory]
    [MemberData(nameof(All))]
    public void Markers_are_the_servers(int probe) => AssertMarkers(Probes[probe - 1]);

    internal static void AssertMarkers(Probe p)
    {
        if (!p.Prepare || !p.Answer.StartsWith("markers: ", StringComparison.Ordinal)) return;
        var names = p.Answer["markers: ".Length..] is "none" ? [] : p.Answer["markers: ".Length..].Split(", ").Select(m => m[..m.IndexOf(' ')]).ToArray();
        var found = CqlMarkers.Find(p.Text);
        Assert.Equal(names.Length, found.Count);
        // The server names a '?' after its column, a ':name' after itself.
        foreach (var (name, marker) in names.Zip(found))
            if (marker.Name != null) Assert.Equal(name, marker.Name);
            else Assert.Equal("?", p.Text.Substring(marker.Offset, marker.Length));
    }

    /// <summary>The server takes one statement per request: a text it takes is never cut in two, nor taken for none.</summary>
    [Theory]
    [MemberData(nameof(All))]
    public void What_the_server_takes_is_one_statement(int probe)
    {
        if (Probes[probe - 1].Accepted) Assert.NotEmpty(OnlyStatement(Probes[probe - 1].Text));
    }

    /// <summary>The text of the one statement the splitter finds, as a run would send it (without the line end).</summary>
    internal static string OnlyStatement(string text)
    {
        var cut = CqlClassifier.Classify(text);
        Assert.Null(cut.Refusal);
        var only = Assert.Single(cut.Batches);
        return text.Substring(only.StartOffset, only.Length);
    }

    /// <summary>A literal is what the server stored: a string by its value, and a UUID, a blob or a duration as one token.</summary>
    [Fact]
    public void Literals_are_the_servers() => Assert.Equal((8, 18), CountLiterals(Probes));

    internal static (int Strings, int Constants) CountLiterals(IEnumerable<Probe> probes)
    {
        var (strings, constants) = (0, 0);
        foreach (var p in probes)
        {
            if (!p.Answer.StartsWith("stored ", StringComparison.Ordinal)) continue;
            var code = Code(p.Text);
            var values = code.FindIndex(t => t.Text == "VALUES");
            // … (id, column) VALUES (100, literal)
            var (column, literal) = (code[values - 2].Text, code[(values + 4)..^1]);
            if (column == "v") { Assert.Equal(p.Answer["stored ".Length..], CqlTokenizer.StringValue(Assert.Single(literal))); strings++; }
            else if (column is "u" or "b" or "d") { Assert.Equal(PgTokenKind.Number, Assert.Single(literal).Kind); constants++; }
        }
        return (strings, constants);
    }

    /// <summary>A name is the one the server looked for: a result's columns, and the column it says a table does not have.</summary>
    [Fact]
    public void Names_are_the_servers() => Assert.Equal((27, 4), CountNames(Probes));

    internal static (int Columns, int Missing) CountNames(IEnumerable<Probe> probes)
    {
        const string columns = "columns ", undefined = "0x2200 Undefined column name ";
        var (found, missing) = (0, 0);
        foreach (var p in probes)
        {
            var code = Code(p.Text);
            var from = code.FindIndex(t => CqlTokenizer.NameOf(t) == "from");
            if (p.Prepare || from < 0 || CqlTokenizer.NameOf(code[0]) != "select") continue;
            // Every second token: a list of names has nothing but commas between them, and "v AS x" goes by its last word.
            var list = code[1..from] is [_, { Text: "AS" }, var alias] ? [alias] : code[1..from];
            var names = list.Where((_, i) => i % 2 == 0).ToList();
            if (!names.TrueForAll(t => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent) || !list.Where((_, i) => i % 2 == 1).All(t => t.Text == ",")) continue;
            if (p.Answer.StartsWith("rows=", StringComparison.Ordinal))
            {
                Assert.Equal(p.Answer[(p.Answer.IndexOf(columns, StringComparison.Ordinal) + columns.Length)..], string.Join(", ", names.Select(CqlTokenizer.NameOf)));
                found++;
            }
            else if (p.Answer.StartsWith(undefined, StringComparison.Ordinal))
            {
                Assert.StartsWith(CqlKeywords.Name(CqlTokenizer.NameOf(Assert.Single(names))) + " in table ", p.Answer[undefined.Length..]);
                missing++;
            }
        }
        return (found, missing);
    }

    public static TheoryData<string, string> Shapes => new()
    {
        { "/* /* */ DROP TABLE t", "Word:DROP Word:TABLE Word:t" },
        { "-- x\rDROP TABLE t", "Word:DROP Word:TABLE Word:t" },
        { "// x\rDROP TABLE t", "Word:DROP Word:TABLE Word:t" },
        { "// x\u2028DROP TABLE t", "" },
        { "a//b\nc", "Word:a Word:c" },
        { "a/b", "Word:a Operator:/ Word:b" },
        { "'a\\' b", "String:'a\\' Word:b" },
        { "'it''s' x", "String:'it''s' Word:x" },
        { "$$a;'b$$ x", "DollarString:$$a;'b$$ Word:x" },
        { "$$$a$$", "DollarString:$$$a$$" },
        { "$x$ y", "Operator:$ Word:x Operator:$ Word:y" },
        { "\"a\"\"b\".\"C\"", "QuotedIdent:\"a\"\"b\" Punct:. QuotedIdent:\"C\"" },
        { "1..2", "Number:1 Punct:.. Number:2" },
        { "1.5 1. 1e2 1E+2 -1", "Number:1.5 Number:1. Number:1e2 Number:1E+2 Number:-1" },
        { "x-1", "Word:x Number:-1" },
        { "x - 1", "Word:x Operator:- Number:1" },
        { "0xCAFE 0x", "Number:0xCAFE Number:0x" },
        { "123e4567-e89b-42d3-a456-426614174000", "Number:123e4567-e89b-42d3-a456-426614174000" },
        { "ABCDEF01-e89b-42d3-a456-426614174000", "Number:ABCDEF01-e89b-42d3-a456-426614174000" },
        { "1h30m 1y2mo3w4d5h6m7s8ms9us10ns 1\u00B5s -1h", "Number:1h30m Number:1y2mo3w4d5h6m7s8ms9us10ns Number:1\u00B5s Number:-1h" },
        { "P1Y2M10DT2H30M PT1H P1W P0001-02-03T04:05:06 -P1Y", "Number:P1Y2M10DT2H30M Number:PT1H Number:P1W Number:P0001-02-03T04:05:06 Number:-P1Y" },
        { "P PT P1 p1y P1Yx", "Word:P Word:PT Word:P1 Word:p1y Word:P1Yx" },
        { "= ?", "Operator:= Param:?" },
        { ":id :\"Id\" ::", "Punct:: Word:id Punct:: QuotedIdent:\"Id\" Punct:: Punct::" },
        { "a>=1 a<=1 a!=1 a+=1 a-=1", "Word:a Operator:>= Number:1 Word:a Operator:<= Number:1 Word:a Operator:!= Number:1 Word:a Operator:+= Number:1 Word:a Operator:-= Number:1" },
        { "\uFEFFSELECT", "Word:SELECT" },
        { "a\uFEFFb", "Word:a Operator:\uFEFF Word:b" },
        { "a\u00A0b", "Word:a Operator:\u00A0 Word:b" },
        { "a\0b", "Word:a Operator:\0 Word:b" },
        { "\u0130N _x", "Operator:\u0130 Word:N Operator:_ Word:x" },
        { "\U0001F980", "Operator:\U0001F980" },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Tokens(string cql, string expected) => Assert.Equal(expected, Shape(cql));

    [Theory]
    [InlineData("SELECT 'a", 1, 8, "The string that starts here has no closing quote.")]
    [InlineData("SELECT 1;\nSELECT \"a", 2, 8, "The quoted name that starts here has no closing quote.")]
    [InlineData("SELECT $$a$", 1, 8, "The $$ string that starts here has no closing $$.")]
    [InlineData("SELECT 1\n/* a", 2, 1, "The comment that starts here has no closing */.")]
    [InlineData("SELECT 'a\nb', #", 2, 5, "CQL does not allow the character # here.")]
    [InlineData("SELECT\u00A01", 1, 7, "CQL does not allow the character U+00A0 here.")]
    [InlineData("SELECT \U0001F980", 1, 8, "CQL does not allow the character U+1F980 here.")]
    [InlineData("SELECT 1f", 1, 8, "A number is written together with the word after it. Put a space between them.")]
    public void An_error_says_what_and_where(string cql, int line, int column, string message)
    {
        var e = Assert.Single(Errors(cql));
        Assert.Equal((line, column, message), (e.Line, e.Column, e.Message));
    }

    [Fact]
    public void A_text_of_refused_characters_reports_a_bounded_number() => Assert.Equal(CqlTokenizer.MaxErrors, Errors(new string('#', 5000)).Count);

    [Theory]
    [InlineData("Orders", "\"Orders\"")]
    [InlineData("a\"b", "\"a\"\"b\"")]
    [InlineData("", "\"\"")]
    [InlineData("a\"; DROP TABLE t; --", "\"a\"\"; DROP TABLE t; --\"")]
    public void A_quoted_name_is_one_token_and_reads_back(string name, string quoted)
    {
        Assert.Equal(quoted, CqlTokenizer.Quote(name));
        Assert.Equal(name, CqlTokenizer.NameOf(Assert.Single(CqlTokenizer.Tokenize(quoted))));
    }

    [Theory]
    [InlineData("it's")]
    [InlineData("a\\")]
    [InlineData("'; DROP TABLE t; --")]
    [InlineData("$$\r\n\0")]
    public void A_literal_is_one_token_and_reads_back(string value) =>
        Assert.Equal(value, CqlTokenizer.StringValue(Assert.Single(CqlTokenizer.Tokenize(CqlTokenizer.Literal(value)))));

    [Theory]
    [InlineData("orders", "orders")]
    [InlineData("Orders", "\"Orders\"")]
    [InlineData("order", "\"order\"")] // reserved
    [InlineData("key", "key")]
    [InlineData("1a", "\"1a\"")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("_a", "\"_a\"")]
    [InlineData("\u00E9", "\"\u00E9\"")]
    public void A_name_is_quoted_only_when_it_must_be(string name, string written) => Assert.Equal(written, CqlKeywords.Name(name));

    /// <summary>A type and a function cannot have some words bare that a table can. The same against real servers: CassandraMetadataIntegrationTests.</summary>
    [Theory]
    [InlineData("addr", "addr", "addr", "addr")]
    [InlineData("complex", "complex", "\"complex\"", "complex")]
    [InlineData("text", "text", "\"text\"", "text")]
    [InlineData("json", "json", "\"json\"", "\"json\"")]
    [InlineData("key", "key", "key", "\"key\"")]
    [InlineData("table", "\"table\"", "\"table\"", "\"table\"")]
    public void A_type_and_a_function_have_words_of_their_own_to_quote(string name, string table, string type, string routine) =>
        Assert.Equal((table, type, routine), (CqlKeywords.Name(name), CqlKeywords.TypeName(name), CqlKeywords.RoutineName(name)));

    /// <summary>Random pieces of CQL in random order: the tokens always cover the text, and nothing throws or runs on.</summary>
    [Fact]
    public void Random_text_never_throws()
    {
        string[] pieces = ["'", "\"", "$$", "$", "--", "//", "/*", "*/", "\n", "\r", ";", " ", "\0", "\u00A0", "\uD83E", "\uFEFF", "BEGIN", "BATCH", "APPLY", "DELETE FROM t", "WHERE", "a", "=", "IN", "(", ")", "[", "]", "{", "}", ":",
            "?", "1", "-", ".", "..", "0x", "1h", "P1", "P0001-02-03T04:05:0", "123e4567-e89b-42d3-a456-42661417400", "DROP", "TABLE", "LOGIN", "PASSWORD", "OPTIONS", "SELECT", "CREATE", "VIEW", "AS", ",", "USING", "IF", "e", "+", "!", "\u00B5"];
        var random = new Random(8);
        var service = new CassandraLanguageService();
        var schema = new FakeSchema(CqlCompletionTests.Shop(), "shop", "other");
        for (var n = 0; n < 4000; n++)
        {
            var sb = new StringBuilder();
            for (var k = random.Next(1, 25); k > 0; k--)
            {
                sb.Append(pieces[random.Next(pieces.Length)]);
                if (random.Next(3) == 0) sb.Append(' ');
            }
            var text = sb.ToString();
            AssertCovers(text);
            var c = service.Classify(text);
            foreach (var b in c.Batches) Assert.InRange(b.StartOffset + b.Length, 1, text.Length);
            Assert.True(c.Batches.Zip(c.Batches.Skip(1)).All(x => x.First.StartOffset + x.First.Length <= x.Second.StartOffset));
            service.RedactSecrets(text);
            service.ReadEffect(text, new BatchEffect(inTransaction: false));
            CqlMarkers.Find(text);
            service.Folding(new FoldingParams { DocId = "d", Text = text });
            CqlCompletion.Items(new CompleteParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = text, Offset = random.Next(text.Length + 1) }, schema, default);
            CqlCompletion.Call(new SignatureParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = text, Offset = random.Next(text.Length + 1) }, schema, default);
        }
    }
}
