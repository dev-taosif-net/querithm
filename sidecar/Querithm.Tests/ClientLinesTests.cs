using System.Text.Json;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Tests;

/// <summary>
/// Lines and rows of a script that are no SQL (<c>REM don't</c>, <c>\echo it's</c>, <c>.print it's</c>, the rows of
/// <c>INSERT … FORMAT TSV</c>): an apostrophe there starts no string that runs into the lines below. Read otherwise, a comment's
/// words came out as code, and a real DELETE below as the inside of a string, which the write guard does not see. The cases are
/// the webview's too (src/editor/completion/__tests__/clientLines.test.ts).
/// </summary>
public sealed class ClientLinesTests
{
    sealed record Case(string Name, string[] Engines, string Text, string[] Literals, int Destructive);

    static readonly Lazy<Case[]> Cases = new(() =>
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, "src", "editor", "completion", "__tests__", "fixtures", "client-lines.json");
            if (File.Exists(path)) return JsonSerializer.Deserialize<Case[]>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        throw new FileNotFoundException("client-lines.json");
    });

    public static TheoryData<string, string> CaseNames()
    {
        var data = new TheoryData<string, string>();
        foreach (var c in Cases.Value) foreach (var engine in c.Engines) data.Add(engine, c.Name);
        return data;
    }

    static IDialectService Lang(string engine) => engine switch
    {
        "pg" => new PgLanguageService(),
        "cockroachDb" => new CockroachDbLanguageService(),
        "mySql" => new MySqlLanguageService(),
        "sqlite" => new SqliteLanguageService(),
        "duckDb" => new DuckDbLanguageService(),
        "oracle" => new OracleLanguageService(),
        "clickHouse" => new ClickHouseLanguageService(),
        _ => throw new ArgumentException(engine),
    };

    sealed record Tok(string Kind, int Offset, int Line, string Text);

    static List<Tok> Tokens(string engine, string text) => engine switch
    {
        "pg" or "cockroachDb" => PgTokenizer.Script(text).ConvertAll(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)),
        "mySql" => MySqlTokenizer.Tokenize(text).ConvertAll(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)),
        "sqlite" => SqliteTokenizer.Tokenize(text).ConvertAll(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)),
        "duckDb" => DuckDbTokenizer.Tokenize(text).ConvertAll(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)),
        "oracle" => OracleSplitter.Read(text).Tokens.ConvertAll(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)),
        "clickHouse" => ClickHouseTokenizer.Tokenize(text).ConvertAll(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)),
        _ => throw new ArgumentException(engine),
    };

    static string[] Literals(List<Tok> tokens) =>
        [.. tokens.Where(t => t.Kind is "Comment" or "Hint" or "String" or "DollarString" or "Blob" or "QuotedIdent").Select(t => t.Text)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Strings_names_and_comments_end_where_the_shared_fixture_says(string engine, string name)
    {
        var c = Cases.Value.Single(x => x.Name == name);
        var tokens = Tokens(engine, c.Text);
        Assert.Equal(c.Literals, Literals(tokens));
        Assert.Equal(c.Text, string.Concat(tokens.Select(t => t.Text)));
        foreach (var t in tokens) Assert.Equal(c.Text.AsSpan(0, t.Offset).Count('\n') + 1, t.Line);
    }

    /// <summary>The splitter lexes MySQL's statements one at a time: a line stays the client's behind a ';' on it.</summary>
    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Mysql_statements_hold_the_same_literals(string engine, string name)
    {
        if (engine != "mySql") return;
        var c = Cases.Value.Single(x => x.Name == name);
        var literals = MySqlSplitter.Split(c.Text).SelectMany(st => st.Tokens).Where(t => !t.IsTrivia).Select(t => new Tok(t.Kind.ToString(), t.Offset, t.Line, t.Text)).ToList();
        Assert.Equal(c.Literals.Where(l => !l.StartsWith("--", StringComparison.Ordinal) && !l.StartsWith("/*", StringComparison.Ordinal)), Literals(literals));
    }

    /// <summary>Under a DELIMITER of its own a word of the client's counts where a statement starts, not behind a ';' of a body.</summary>
    [Fact]
    public void Mysql_words_count_behind_the_delimiter_of_the_script()
    {
        const string text = "delimiter //\nselect 1//\nsource it's.sql\n//\ndelete from b//\ncreate procedure p() begin set @a = 1;\nprompt 'a\nb'; end//\ndelimiter ;\nselect 'x';";
        Assert.Equal(["'s.sql", "'a\nb'", "'x'"], MySqlSplitter.Split(text).SelectMany(st => st.Tokens).Where(t => t.Kind == MySqlTokenKind.String).Select(t => t.Text));
        Assert.Single(new MySqlLanguageService().Classify(text).Destructive);
    }

    /// <summary>What a script is sent as: <c>\d</c> cuts it as DELIMITER does, and neither line goes to the server. Behind code it is no command of its own: the server refuses the text.</summary>
    [Theory]
    [InlineData("\\d //\nselect 1;select 2//\n\\d ;\nselect 3;", new[] { "select 1;select 2", "select 3" })]
    [InlineData("delimiter //\nselect 1//\n\\d ;\nselect 2;select 3;", new[] { "select 1", "select 2", "select 3" })]
    [InlineData("select 1; \\d $$\r\nselect 2;select 3$$", new[] { "select 1", "select 2;select 3" })]
    [InlineData("select 1 \\d //\n;select 2;", new[] { "select 1 \\d //", "select 2" })]
    public void Mysql_scripts_are_cut_by_the_short_form_of_delimiter_too(string text, string[] statements) =>
        Assert.Equal(statements, MySqlSplitter.Split(text).Select(st => text[st.Start..st.End]));

    /// <summary>The guard reports a real DELETE below such a line, and none that stands in a comment there.</summary>
    [Theory]
    [MemberData(nameof(CaseNames))]
    public void The_guard_sees_the_statements_below_and_no_comment(string engine, string name)
    {
        var c = Cases.Value.Single(x => x.Name == name);
        Assert.Equal(c.Destructive, Lang(engine).Classify(c.Text).Destructive.Length);
        if (engine == "mySql") Assert.Equal(c.Destructive, new TiDbLanguageService().Classify(c.Text).Destructive.Length);
    }

    /// <summary>A password below such a line is masked: the line's apostrophe turned its string inside out, and it was written to the history as code.</summary>
    [Theory]
    [InlineData("pg", "\\echo it's\nALTER ROLE a PASSWORD 'geheim';")]
    [InlineData("cockroachDb", "\\echo it's\nALTER ROLE a WITH PASSWORD 'geheim';")]
    [InlineData("mySql", "\\! echo it's\nSELECT 1;\nALTER USER a IDENTIFIED BY 'geheim';")]
    [InlineData("mySql", "delimiter //\nselect 1//\nsource it's.sql\n//\nALTER USER a IDENTIFIED BY 'geheim'//\ndelimiter ;")]
    [InlineData("mySql", "\\d //\nselect 1//\nsource it's.sql\n//\nALTER USER a IDENTIFIED BY 'geheim'//\n\\d ;")]
    [InlineData("oracle", "REM it's\nALTER USER a IDENTIFIED BY \"geheim\";")]
    [InlineData("duckDb", ".print it's\nSELECT 1;\nCREATE SECRET s (TYPE s3, SECRET 'geheim');")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT TSV\n1\tit's\n;\nCREATE USER a IDENTIFIED BY 'geheim';")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT \"TSV\"\n1\tit's\n;\nCREATE USER a IDENTIFIED BY 'geheim';")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT TSV\n1\ta\n\nCREATE USER a IDENTIFIED BY 'geheim';")] // no ';' behind the rows: the server reads it as one of them
    [InlineData("clickHouse", "INSERT INTO t FORMAT CSV\n1,\"a\nCREATE USER a IDENTIFIED BY 'geheim';")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT TSV\n1\tit's\n\nCREATE USER a\nIDENTIFIED BY 'geheim';")]
    public void A_secret_below_is_masked(string engine, string text)
    {
        Assert.DoesNotContain("geheim", Lang(engine).RedactSecrets(text).Text, StringComparison.Ordinal);
        if (engine == "mySql") Assert.DoesNotContain("geheim", new TiDbLanguageService().RedactSecrets(text).Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Each line opens a comment or string that nothing closes: read to the script's end from every one, this took quadratic time. So did
    /// the search for the line's end by each INSERT of one line (60,000: 5 s, then 0.4 s).
    /// </summary>
    [Theory]
    [InlineData("pg", "\\echo /* it's\n", "/* it's")]
    [InlineData("pg", "\\x 'a' \\\\ ", "'a'")] // all on one line
    [InlineData("mySql", "\\! /* it's\n", "/* it's")]
    [InlineData("sqlite", ".print /* it's\n", "/* it's")]
    [InlineData("duckDb", ".print $$ it's\n", "$$ it's")]
    [InlineData("oracle", "REM /* it's\n", "/* it's")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT TSV\n1\tit's\n;\n", "1\tit's")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT JSON \\\"\n;\n", "\\\"")]
    [InlineData("clickHouse", "INSERT INTO t FORMAT TSV it's; ", "it's")] // all on one line
    public void Many_such_lines_are_each_read_once(string engine, string line, string literal)
    {
        const int lines = 120_000;
        var text = string.Concat(Enumerable.Repeat(line, lines));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var literals = Literals(Tokens(engine, text));
        // Linear it is a fraction of a second; quadratic it was tens of them.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{engine}: {clock.Elapsed}");
        Assert.Equal(lines, literals.Length);
        Assert.All(literals, l => Assert.Equal(literal, l));
    }
}
