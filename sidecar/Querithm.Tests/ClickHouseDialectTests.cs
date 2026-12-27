using System.Net.Security;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClickHouse.Driver.Numerics;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.PgSql;
using Querithm.Providers.ClickHouse;

namespace Querithm.Tests;

/// <summary>
/// Phase D5 unit tests: the ClickHouse tokenizer (the lexer rules measured on the fixture), the classifier's destructive
/// findings and hard refusals, secret redaction, value literals, and the provider's rules (TLS, tunnels, refusals, errors).
/// </summary>
public class ClickHouseDialectTests
{
    static readonly ClickHouseLanguageService Lang = new();

    static List<PgToken> Code(string sql) => ClickHouseTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();

    // ---- tokenizer ----

    [Theory]
    [InlineData("SELECT 1 # comment\n", 2)]
    [InlineData("SELECT 1 #!shebang\n", 2)]
    [InlineData("SELECT 1 -- c\rWHERE", 3)]
    [InlineData("SELECT /* a /* nested */ b */ 2", 2)]
    public void Comments_are_trivia_as_the_server_reads_them(string sql, int codeTokens) => Assert.Equal(codeTokens, Code(sql).Count);

    [Fact]
    public void A_hash_without_a_space_is_not_a_comment()
    {
        var code = Code("SELECT 1 #x");
        Assert.Contains(code, t => t.Text == "#");
        Assert.Contains(code, t => t.Text == "x");
    }

    [Theory]
    [InlineData("SELECT 'a\\'b; DROP' AS x", "'a\\'b; DROP'")]
    [InlineData("SELECT 'c''d;' AS x", "'c''d;'")]
    [InlineData("SELECT $$it's; x$$ AS x", "$$it's; x$$")]
    [InlineData("SELECT $tag$a$$b;$tag$ AS x", "$tag$a$$b;$tag$")]
    public void Strings_and_heredocs_hold_their_semicolons(string sql, string literal)
    {
        var code = Code(sql);
        Assert.Contains(code, t => t.Kind is PgTokenKind.String or PgTokenKind.DollarString && t.Text == literal);
        Assert.Single(ClickHouseTokenizer.Split(ClickHouseTokenizer.Tokenize(sql)));
    }

    [Theory]
    [InlineData("`a\\`b`", "a`b")]
    [InlineData("`a``b`", "a`b")]
    [InlineData("\"c\\\"d\"", "c\"d")]
    [InlineData("\"c\"\"d\"", "c\"d")]
    [InlineData("`back\\\\slash`", "back\\slash")]
    public void Quoted_names_unescape_backslashes_and_doubled_quotes(string token, string name)
    {
        var t = Assert.Single(Code(token));
        Assert.Equal(PgTokenKind.QuotedIdent, t.Kind);
        Assert.Equal(name, ClickHouseTokenizer.Unquote(t));
    }

    [Theory]
    [InlineData("a`b")]
    [InlineData("back\\slash")]
    [InlineData("we\"ird `x` \\ ;")]
    [InlineData("")]
    public void Quote_reads_back_as_the_same_name(string name)
    {
        var t = Assert.Single(Code(ClickHouseTokenizer.Quote(name)));
        Assert.Equal(name, ClickHouseTokenizer.Unquote(t));
    }

    [Fact]
    public void A_dollar_without_a_closing_tag_starts_a_name()
    {
        var code = Code("SELECT $1, a$b");
        Assert.Contains(code, t => t is { Kind: PgTokenKind.Word, Text: "$1" });
        Assert.Contains(code, t => t is { Kind: PgTokenKind.Word, Text: "a$b" });
    }

    [Fact]
    public void A_query_parameter_is_one_token_even_with_a_quoted_time_zone()
    {
        var code = Code("SELECT {d:DateTime64(3, 'UTC')} + {n : UInt8}");
        Assert.Equal(["{d:DateTime64(3, 'UTC')}", "{n : UInt8}"], code.Where(t => t.Kind == PgTokenKind.Param).Select(t => t.Text));
    }

    /// <summary>The Unicode spaces the 26.8 server skips (measured one by one): a WHERE after one is a WHERE, not part of a name.</summary>
    [Theory]
    [InlineData(0x0085)] [InlineData(0x00A0)] [InlineData(0x180E)] [InlineData(0x2000)] [InlineData(0x2009)] [InlineData(0x200D)]
    [InlineData(0x2028)] [InlineData(0x2029)] [InlineData(0x202F)] [InlineData(0x205F)] [InlineData(0x2060)] [InlineData(0x3000)] [InlineData(0xFEFF)]
    public void The_servers_unicode_spaces_separate_words(int codepoint)
    {
        var sql = "DELETE FROM t" + (char)codepoint + "WHERE x = 1";
        Assert.Contains(Code(sql), t => t.Is("WHERE"));
        Assert.Empty(Lang.Classify(sql).Destructive);
    }

    /// <summary>The characters the server does not skip (measured: U+1680, U+00AD give "Unrecognized token"): not whitespace here either.</summary>
    [Theory]
    [InlineData(0x1680)] [InlineData(0x00AD)]
    public void Other_unicode_characters_are_not_spaces(int codepoint) => Assert.False(ClickHouseTokenizer.IsSpace((char)codepoint));

    [Fact]
    public void Statements_split_on_semicolons_outside_brackets()
    {
        var statements = ClickHouseTokenizer.Split(ClickHouseTokenizer.Tokenize("SELECT [1;2]; SELECT (1;2);\nSELECT 3"));
        Assert.Equal(3, statements.Count);
    }

    // ---- classifier ----

    [Theory]
    [InlineData("DROP TABLE t", "drop")]
    [InlineData("DROP DATABASE d", "drop")]
    [InlineData("TRUNCATE TABLE t", "truncate")]
    [InlineData("DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("DELETE FROM t WHERE", "deleteWithoutWhere")]
    [InlineData("UPDATE t SET a = 1", "updateWithoutWhere")]
    [InlineData("ALTER TABLE t DELETE WHERE 1", "mutationDelete")]
    [InlineData("ALTER TABLE t UPDATE a = 1 WHERE b = 2", "mutationUpdate")]
    [InlineData("ALTER TABLE t DROP PARTITION 202401", "alter")]
    [InlineData("DETACH TABLE t PERMANENTLY", "detach")]
    [InlineData("EXCHANGE TABLES a AND b", "alter")]
    [InlineData("RENAME TABLE a TO b", "alter")]
    [InlineData("OPTIMIZE TABLE t FINAL DEDUPLICATE", "deduplicate")]
    [InlineData("OPTIMIZE TABLE t FINAL", "optimizeFinal")] // OPEN-ITEMS 2026-12-09, owner's decision
    [InlineData("OPTIMIZE TABLE db.t PARTITION 202401 FINAL", "optimizeFinal")]
    [InlineData("KILL QUERY WHERE user = 'x'", "kill")]
    [InlineData("SYSTEM SHUTDOWN", "system")]
    [InlineData("CREATE OR REPLACE TABLE t (a Int32) ENGINE = Memory", "alter")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM t", "deleteWithoutWhere")]
    [InlineData("REPLACE TABLE t (a Int32) ENGINE = MergeTree ORDER BY a AS SELECT 1", "alter")]
    [InlineData("REPLACE DICTIONARY d (k UInt64) PRIMARY KEY k SOURCE(NULL()) LAYOUT(FLAT()) LIFETIME(0)", "alter")]
    public void Destructive_statements_are_found(string sql, string rule)
    {
        var c = Lang.Classify(sql);
        Assert.Contains(c.Destructive, f => f.Rule == rule);
        Assert.Null(c.Refusal);
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE a = 1")]
    [InlineData("DELETE FROM t WHERE a = 1")]
    [InlineData("INSERT INTO t SELECT * FROM s")]
    [InlineData("OPTIMIZE TABLE t")]
    [InlineData("OPTIMIZE TABLE t PARTITION 202401")]
    [InlineData("SELECT * FROM t FINAL")]
    [InlineData("EXPLAIN SELECT * FROM t")]
    [InlineData("SELECT 'DROP TABLE t' AS s")]
    [InlineData("SELECT 1 /* DROP TABLE t */")]
    [InlineData("SHOW CREATE TABLE t")]
    public void Reads_and_guarded_writes_are_not_destructive(string sql) => Assert.Empty(Lang.Classify(sql).Destructive);

    [Theory]
    [InlineData("CREATE TABLE t (a Int32) ENGINE = Memory", true)]
    [InlineData("REPLACE TABLE t (a Int32) ENGINE = Memory", true)]
    [InlineData("ALTER TABLE t ADD COLUMN b Int32", true)]
    [InlineData("SELECT 1", false)]
    [InlineData("INSERT INTO t VALUES (1)", false)]
    [InlineData("RESTORE TABLE t FROM Disk('backups', 'b.zip')", true)] // review round 3: restored tables reach the explorer
    public void Ddl_is_flagged_so_the_snapshot_is_read_again(string sql, bool ddl) => Assert.Equal(ddl, Lang.Classify(sql).HasDdl);

    [Theory]
    [InlineData("SET max_threads = 1", "keeps no session")]
    [InlineData("SET ROLE admin", "SET ROLE")]
    [InlineData("USE system", "toolbar")]
    [InlineData("BEGIN TRANSACTION", "Transactions are not available")]
    [InlineData("COMMIT", "Transactions are not available")]
    [InlineData("ROLLBACK", "Transactions are not available")]
    [InlineData("CREATE TEMPORARY TABLE t (a Int32)", "temporary table")]
    [InlineData("REPLACE TEMPORARY TABLE t (a Int32)", "temporary table")]
    [InlineData("SELECT 1 FORMAT JSON", "FORMAT is not available")]
    [InlineData("SELECT 1 FORMAT CSV SETTINGS max_threads = 1", "FORMAT is not available")]
    [InlineData("SELECT 1 INTO OUTFILE 'x.csv'", "INTO OUTFILE")]
    [InlineData("INSERT INTO t FROM INFILE 'x.csv' FORMAT CSV", "FROM INFILE")]
    [InlineData("SELECT 1; SET max_threads = 1", "keeps no session")]
    public void What_http_cannot_keep_is_refused_with_the_reason(string sql, string reason) => Assert.Contains(reason, Lang.Classify(sql).Refusal);

    [Theory]
    [InlineData("SELECT format FROM t")]
    [InlineData("SELECT a, format FROM t")]
    [InlineData("SELECT format(x) FROM t")]
    [InlineData("SELECT x AS format FROM t")]
    [InlineData("SELECT * FROM t WHERE a = format")]
    [InlineData("SELECT * FROM t ORDER BY format")]
    [InlineData("INSERT INTO t FORMAT Values (1)")]
    [InlineData("SELECT 1 SETTINGS max_threads = 1")]
    [InlineData("SELECT 'SET x = 1'")]
    public void A_column_called_format_and_inline_settings_are_not_refused(string sql) => Assert.Null(Lang.Classify(sql).Refusal);

    [Fact]
    public void Each_statement_is_a_batch_of_its_own()
    {
        var c = Lang.Classify("SELECT 1;\n\nSELECT 'a;b';\n-- only a comment;\nSELECT 3");
        Assert.Equal(3, c.Batches.Length);
        Assert.Equal([1, 3, 5], c.Batches.Select(b => b.StartLine));
    }

    // ---- secrets ----

    [Theory]
    [InlineData("CREATE USER u IDENTIFIED WITH sha256_password BY 'Secr3t!pw'", "Secr3t!pw")]
    [InlineData("ALTER USER u IDENTIFIED BY 'Secr3t!pw'", "Secr3t!pw")]
    [InlineData("SELECT * FROM mysql('h:3306', 'db', 't', 'user', 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("SELECT * FROM postgresql('h:5432', 'db', 't', 'user', 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("SELECT * FROM s3('https://b/k', 'AKIAXXXX', 'Secr3tKey/abc')", "Secr3tKey/abc")]
    [InlineData("SELECT * FROM remote('h', db.t, 'user', 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("CREATE NAMED COLLECTION c AS password = 'Secr3t!pw'", "Secr3t!pw")]
    [InlineData("CREATE DICTIONARY d (k UInt64) PRIMARY KEY k SOURCE(MYSQL(host 'h' user 'u' password 'Secr3t!pw' db 'x' table 't')) LAYOUT(FLAT()) LIFETIME(0)", "Secr3t!pw")]
    [InlineData("CREATE TABLE t ENGINE = MySQL('h:3306', 'db', 't', 'user', $$Secr3t!pw$$)", "Secr3t!pw")]
    // Review round 1: every sign-in method of one statement (24.9+), Azure connection strings, the redis table function, URIs.
    [InlineData("CREATE USER u IDENTIFIED WITH plaintext_password BY 'first!pw', bcrypt_password BY 'Secr3t!pw'", "Secr3t!pw")]
    [InlineData("CREATE USER u IDENTIFIED WITH plaintext_password BY 'Secr3t!pw', sha256_hash BY 'abc'", "Secr3t!pw")]
    [InlineData("ALTER USER u ADD IDENTIFIED WITH ssh_key BY KEY 'AAAASecr3tKey' TYPE 'ssh-ed25519'", "AAAASecr3tKey")]
    [InlineData("SELECT * FROM azureBlobStorage('DefaultEndpointsProtocol=https;AccountName=a;AccountKey=Secr3tKey==;EndpointSuffix=x', 'c', 'p')", "Secr3tKey==")]
    [InlineData("SELECT * FROM redis('h:6379', 'k', 'k String, v String', 0, 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("SELECT * FROM url('http://user:Secr3t!pw@h/data.csv', CSV)", "Secr3t!pw")]
    [InlineData("SELECT * FROM mongodb('mongodb://user:Secr3t!pw@h:27017/db', 'coll', 'a String')", "Secr3t!pw")]
    // Review round 2: the S3- and Azure-shaped engines, ArrowFlight, YTsaurus, authorization headers, URIs outside calls.
    [InlineData("SELECT * FROM icebergS3('https://b/t', 'AKIAX', 'Secr3tKey/abc')", "Secr3tKey/abc")]
    [InlineData("CREATE TABLE q ENGINE = S3Queue('https://b/*', 'AKIAX', 'Secr3tKey/abc', 'CSV')", "Secr3tKey/abc")]
    [InlineData("SELECT * FROM deltaLakeAzure('DefaultEndpointsProtocol=https;AccountKey=Secr3tKey==', 'c', 'p')", "Secr3tKey==")]
    [InlineData("CREATE TABLE f ENGINE = ArrowFlight('h:8815', 'ds', 'user', 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('Authorization' = 'Bearer Secr3tTok'))", "Bearer Secr3tTok")]
    [InlineData("CREATE NAMED COLLECTION c AS url = 'https://u:Secr3t!pw@h/x'", "Secr3t!pw")]
    // QA 2026-12-09: database engines that take a password, and s3's session token.
    [InlineData("CREATE DATABASE d ENGINE = MaterializedMySQL('h:3306', 'db', 'user', 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("CREATE TABLE t (a UInt8) ENGINE = ExternalDistributed('PostgreSQL', 'h:5432', 'db', 't', 'user', 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("SELECT * FROM s3('https://b/k', 'AKIAX', 'Secr3tKey/abc', 'Secr3tSessionTok')", "Secr3tSessionTok")]
    [InlineData("SELECT * FROM icebergS3('https://b/k', 'AKIAX', 'Secr3tKey/abc', 'Secr3tSessionTok')", "Secr3tSessionTok")]
    [InlineData("SELECT * FROM deltaLakeCluster('c', 'https://b/k', 'AKIAX', 'Secr3tKey/abc', 'Secr3tSessionTok')", "Secr3tSessionTok")]
    // Review round 3: the dictionary header form and the *Cluster functions.
    [InlineData("CREATE DICTIONARY d (k UInt64) PRIMARY KEY k SOURCE(HTTP(url 'https://h/d' format 'TSV' headers(header(name 'Authorization' value 'Bearer Secr3tTok')))) LAYOUT(FLAT()) LIFETIME(0)", "Bearer Secr3tTok")]
    [InlineData("SELECT * FROM icebergS3Cluster('c', 'https://b/t', 'AKIAX', 'Secr3tKey/abc')", "Secr3tKey/abc")]
    // Review round 1 (lead review): header names ending in _SECRET or naming a password.
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('client_secret' = 'Secr3tVal'))", "Secr3tVal")]
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('X-Auth-Password' = 'Secr3t!pw'))", "Secr3t!pw")]
    // Review round 3: bare credential header names.
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('Token' = 'Secr3tTok'))", "Secr3tTok")]
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('AccessToken' = 'Secr3tTok'))", "Secr3tTok")]
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('Passphrase' = 'Secr3tPhrase'))", "Secr3tPhrase")]
    [InlineData("SELECT * FROM url('https://h/x.csv', CSV, 'a String', headers('X-Client-Credentials' = 'Secr3tCred'))", "Secr3tCred")]
    // OPEN-ITEMS 2026-12-08: a password with an unencoded '/', '?' or '#', credentials in a URL's query, the redis forms.
    [InlineData("CREATE DICTIONARY d (k UInt64) PRIMARY KEY k SOURCE(HTTP(url 'https://u:Se/cr3t@h/d' format 'TSV')) LAYOUT(FLAT()) LIFETIME(0)", "Se/cr3t")]
    [InlineData("CREATE NAMED COLLECTION c AS url = 'https://u:Se?cr#3t@h/x'", "Se?cr#3t")]
    [InlineData("CREATE NAMED COLLECTION c AS url = 'https://h/x?api_key=Secr3tKey'", "Secr3tKey")]
    [InlineData("SELECT * FROM url('https://h/x.csv?a=1&access_token=Secr3tTok', CSV)", "Secr3tTok")]
    [InlineData("SELECT * FROM url('https://acct.blob.core.windows.net/c/x.csv?sv=2024&sig=Secr3tSig', CSV)", "Secr3tSig")]
    [InlineData("SELECT * FROM redis('h:6379', k, 'k String, v String', 0, 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("CREATE TABLE r (k String, v String) ENGINE = Redis('h:6379', 0, 'Secr3t!pw') PRIMARY KEY k", "Secr3t!pw")]
    [InlineData("SELECT * FROM redis('h:6379', `k`, 'k String, v String', 0, 'Secr3t!pw')", "Secr3t!pw")] // review: a quoted key, unsure: masked
    [InlineData("SELECT * FROM redis('h:6379', {key:String}, 'k String, v String', 0, 'Secr3t!pw')", "Secr3t!pw")]
    [InlineData("SELECT * FROM s3('https://b/k', 'AKIAX', 'Secr3tKey/abc', 'CSV')", "Secr3tKey/abc")]
    [InlineData("SELECT * FROM s3('https://b/k', 'AKIAX', 'Secr3tKey/abc', 'Secr3tSessionTok', 'CSV')", "Secr3tSessionTok")]
    [InlineData("SELECT * FROM s3Cluster('c', 'https://b/k', 'AKIAX', 'Secr3tKey/abc', 'CSV')", "Secr3tKey/abc")]
    public void Secrets_are_masked_on_clickhouse_tokens(string sql, string secret)
    {
        var r = Lang.RedactSecrets(sql);
        Assert.DoesNotContain(secret, r.Text);
        Assert.Contains(SecretRedaction.Mask, r.Text);
    }

    [Fact]
    public void A_masked_statement_no_longer_runs_as_the_original() =>
        Assert.Equal("ALTER USER u IDENTIFIED BY <redacted>", Lang.RedactSecrets("ALTER USER u IDENTIFIED BY 'x2!pw'").Text);

    /// <summary>Review round 3: URLs and keys that hold no credential stay as typed (history re-runs them).</summary>
    [Theory]
    [InlineData("SELECT * FROM hits WHERE URL = 'https://x.com/@user'")]
    [InlineData("SELECT * FROM hits WHERE URL = 'https://h/?email=a@b.com'")]
    [InlineData("SELECT * FROM hits WHERE URL LIKE 'https://%/reset-password%'")]
    [InlineData("SELECT * FROM t WHERE map['monkey'] = 'x'")]
    // OPEN-ITEMS 2026-12-08: a call without keys keeps its format and structure (masked by position before).
    [InlineData("SELECT * FROM s3('https://b/k.csv', 'CSV', 'a String')")]
    [InlineData("SELECT * FROM s3('https://b/k.csv', 'CSVWithNames')")]
    [InlineData("SELECT * FROM s3('https://b/k.csv', NOSIGN, 'CSV', 'a String')")]
    [InlineData("SELECT * FROM s3('https://b/k.csv', 'NOSIGN', 'CSV')")]
    [InlineData("SELECT * FROM gcs('https://b/k.parquet', 'Parquet', 'a String', 'gzip')")]
    [InlineData("SELECT * FROM s3Cluster('c', 'https://b/k.csv', 'TSV', 'a String')")]
    [InlineData("SELECT * FROM s3('https://b/k.csv', 'CSV', 'a String', headers('X-Trace' = 'abc'))")]
    [InlineData("SELECT * FROM redis('h:6379', 'k', 'k String, v String')")]
    [InlineData("SELECT * FROM url('https://h/x.csv?a=1&format=csv', CSV)")]
    public void Urls_and_values_without_credentials_are_kept(string sql) => Assert.Equal(sql, Lang.RedactSecrets(sql).Text);

    [Fact]
    public void Text_without_secrets_is_left_alone() => Assert.Equal("SELECT password_hint FROM users", Lang.RedactSecrets("SELECT password_hint FROM users").Text);

    // ---- values ----

    [Fact]
    public void Nested_values_print_as_exact_clickhouse_literals()
    {
        Assert.Equal("[1, NULL, 3]", ClickHouseValues.Top(new int?[] { 1, null, 3 }));
        Assert.Equal("(1, 'a\\'b')", ClickHouseValues.Top(Tuple.Create(1, "a'b")));
        Assert.Equal("{'k': 18446744073709551615}", ClickHouseValues.Top(new Dictionary<string, ulong> { ["k"] = ulong.MaxValue }));
        Assert.Equal("[[1, 2], [3]]", ClickHouseValues.Top(new[] { new byte[] { 1, 2 }, new byte[] { 3 } }));
        Assert.Equal("[nan, inf, -inf, 0.1]", ClickHouseValues.Top(new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0.1 }));
        Assert.Equal("['tab\\t', 'nl\\n', 'bs\\\\']", ClickHouseValues.Top(new[] { "tab\t", "nl\n", "bs\\" }));
        Assert.Equal("[340282366920938463463374607431768211455]", ClickHouseValues.Top(new[] { BigInteger.Parse("340282366920938463463374607431768211455") }));
        Assert.Equal("[0.000000000000000000000000000001]", ClickHouseValues.Top(new[] { ClickHouseDecimal.Parse("0.000000000000000000000000000001") }));
        Assert.Equal("plain text", ClickHouseValues.Top("plain text"));
    }

    [Theory]
    [InlineData(0, 5, 0, 0, "05:00:00")]
    [InlineData(1, 2, 3, 4, "26:03:04")]
    [InlineData(-1, 0, 0, 0, "-24:00:00")]
    public void Time_values_print_hours_past_a_day_and_a_sign(int days, int hours, int minutes, int seconds, string text) =>
        Assert.Equal(text, ClickHouseValues.TimeText(new TimeSpan(days, hours, minutes, seconds)));

    [Theory]
    [InlineData("Nullable(UInt64)", null)]
    [InlineData("LowCardinality(Nullable(String))", "Dynamic")]
    [InlineData("String", "Dynamic")]
    [InlineData("FixedString(3)", "Dynamic")]
    [InlineData("Variant(String, UInt64)", "Dynamic")]
    [InlineData("Dynamic", "Dynamic")]
    [InlineData("SimpleAggregateFunction(any, String)", "Dynamic")]
    [InlineData("SimpleAggregateFunction(anyLast, Nullable(String))", "Dynamic")]
    [InlineData("SimpleAggregateFunction(groupArrayArray(10), Array(String))", "ProviderString")]
    [InlineData("SimpleAggregateFunction(sum, UInt64)", null)]
    [InlineData("Enum8('a' = 1)", null)]
    [InlineData("UInt16", "ProviderString")]
    [InlineData("Array(Nullable(Int32))", "ProviderString")]
    [InlineData("Map(String, UInt64)", "ProviderString")]
    [InlineData("Tuple(a Int32, b String)", "ProviderString")]
    [InlineData("JSON", "ProviderString")]
    [InlineData("Time64(3)", "ProviderString")]
    [InlineData("DateTime64(9, 'UTC')", "ProviderString")]
    [InlineData("DateTime64(6, 'UTC')", "Default")]
    [InlineData("DateTime('Asia/Dhaka')", "Default")]
    [InlineData("Date32", "Default")]
    public void Columns_are_described_typed_or_as_exact_text(string type, string? hint)
    {
        var shape = ClickHouseValues.Shape(type, null);
        Assert.Equal(hint, shape?.Hint.ToString());
    }

    [Fact]
    public void A_decimal_up_to_38_digits_is_decimal128_and_beyond_is_exact_text()
    {
        var small = ClickHouseValues.Shape("Decimal(18, 4)", new TestColumn(18, 4))!;
        Assert.Equal((18, 4), (small.Precision, small.Scale));
        Assert.Equal(ColumnHint.Default, small.Hint);
        var wide = ClickHouseValues.Shape("Decimal(76, 20)", new TestColumn(76, 20))!;
        Assert.Equal(ColumnHint.ProviderString, wide.Hint);
        Assert.Equal(typeof(decimal), wide.Clr); // marked numeric (q:numeric) by its CLR type
    }

    // ---- exact values (lead review: no silent data loss) ----

    [Fact]
    public void A_string_is_text_when_its_bytes_are_utf8_and_a_blob_when_not()
    {
        Assert.Equal("héllo", ClickHouseValues.DynamicValue("héllo"u8.ToArray(), ClickHouseValues.TypeNode("String")));
        Assert.Equal(new byte[] { 0xFF, 0x41 }, ClickHouseValues.DynamicValue(new byte[] { 0xFF, 0x41 }, ClickHouseValues.TypeNode("String")));
        // A Variant that can hold only Array(UInt8) has no String: its bytes are the array.
        Assert.Equal("[1, 255]", ClickHouseValues.DynamicValue(new byte[] { 1, 255 }, ClickHouseValues.TypeNode("Variant(Array(UInt8), UInt64)")));
        Assert.Equal(7UL, ClickHouseValues.DynamicValue(7UL, ClickHouseValues.TypeNode("Variant(String, UInt64)")));
        Assert.Null(ClickHouseValues.DynamicValue(DBNull.Value, ClickHouseValues.TypeNode("Dynamic")));
    }

    [Theory]
    [InlineData(new byte[] { 0x61, 0xFF, 0x62 }, "'a\\xFFb'")]
    [InlineData(new byte[] { 0xC3, 0xA9 }, "'é'")]
    [InlineData(new byte[] { 0xC3 }, "'\\xC3'")] // a cut sequence: the byte, not U+FFFD
    [InlineData(new byte[] { 0xF0, 0x9F, 0x98, 0x80, 0x27, 0x5C }, "'😀\\'\\\\'")]
    [InlineData(new byte[] { 0x0A, 0x01 }, "'\\n\\x01'")]
    public void A_strings_bytes_are_quoted_losslessly(byte[] bytes, string expected) => Assert.Equal(expected, ClickHouseValues.QuoteBytes(bytes));

    [Fact]
    public void Nested_strings_read_as_bytes_are_quoted_by_their_type_and_byte_arrays_stay_numbers()
    {
        Assert.Equal("['\\xFF', 'x']", ClickHouseValues.Top(new[] { new byte[] { 0xFF }, "x"u8.ToArray() }, ClickHouseValues.TypeNode("Array(String)")));
        Assert.Equal("[1, 255]", ClickHouseValues.Top(new byte[] { 1, 255 }, ClickHouseValues.TypeNode("Array(UInt8)")));
        // Review round 1: a SimpleAggregateFunction holds its last argument's type (AggregatingMergeTree columns).
        Assert.Equal("['\\xFF', 'x']", ClickHouseValues.Top(new[] { new byte[] { 0xFF }, "x"u8.ToArray() }, ClickHouseValues.TypeNode("SimpleAggregateFunction(groupArrayArray(10), Array(String))")));
        var map = new Dictionary<byte[], byte[]> { [[0xFE]] = "v"u8.ToArray() };
        Assert.Equal("{'\\xFE': 'v'}", ClickHouseValues.Top(map, ClickHouseValues.TypeNode("Map(LowCardinality(String), Nullable(String))")));
        Assert.Equal("('\\xFF', 1)", ClickHouseValues.Top(Tuple.Create(new byte[] { 0xFF }, (byte)1), ClickHouseValues.TypeNode("Tuple(a String, b UInt8)")));
        Assert.Equal("[['a'], [NULL]]", ClickHouseValues.Top(new byte[]?[][] { ["a"u8.ToArray()], [null] }, ClickHouseValues.TypeNode("Array(Array(Nullable(String)))")));
    }

    [Theory]
    [InlineData("DateTime64(9, 'UTC')", true)]
    [InlineData("Nullable(DateTime64(8))", true)]
    [InlineData("Array(Tuple(a DateTime64(9), b String))", true)]
    [InlineData("Map(String, Time64(9))", true)]
    [InlineData("DateTime64(7, 'UTC')", false)]
    [InlineData("Enum8('DateTime64(9)' = 1)", false)]
    [InlineData("String", false)]
    public void A_type_with_more_than_seven_fraction_digits_is_found_at_any_depth(string type, bool beyond)
    {
        var reader = new System.Data.DataTable { Columns = { new System.Data.DataColumn("c") } }.CreateDataReader();
        Assert.Equal(beyond, ClickHouseValues.BeyondTicks(new TypedReader(reader, type)).Count == 1);
    }

    sealed class TypedReader(System.Data.Common.DbDataReader inner, string type) : System.Data.Common.DbDataReader
    {
        public override string GetDataTypeName(int ordinal) => type;
        public override int FieldCount => inner.FieldCount;
        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => inner[name];
        public override int RecordsAffected => 0;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int Depth => 0;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override Type GetFieldType(int ordinal) => typeof(string);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override int GetOrdinal(string name) => 0;
        public override string GetString(int ordinal) => throw new NotSupportedException();
        public override object GetValue(int ordinal) => throw new NotSupportedException();
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
        public override bool Read() => false;
        public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("SELECT now64(9) AS t", "SELECT * REPLACE (toString(`t`) AS `t`) FROM (\nSELECT now64(9) AS t\n)")]
    [InlineData("WITH 1 AS x SELECT now64(9) AS t, x;  ", "SELECT * REPLACE (toString(`t`) AS `t`) FROM (\nWITH 1 AS x SELECT now64(9) AS t, x\n)")]
    [InlineData("(SELECT now64(9) AS t) -- note", "SELECT * REPLACE (toString(`t`) AS `t`) FROM (\n(SELECT now64(9) AS t) -- note\n)")]
    [InlineData("/* c */ select now64(9) AS t SETTINGS max_threads = 1", "SELECT * REPLACE (toString(`t`) AS `t`) FROM (\n/* c */ select now64(9) AS t SETTINGS max_threads = 1\n)")]
    [InlineData("FROM t SELECT now64(9) AS t", "SELECT * REPLACE (toString(`t`) AS `t`) FROM (\nFROM t SELECT now64(9) AS t\n)")]
    [InlineData("SHOW TABLES", null)]
    [InlineData("INSERT INTO t SELECT now64(9)", null)]
    public void A_result_with_nanosecond_times_runs_again_wrapped_only_when_it_is_a_query(string statement, string? expected) =>
        Assert.Equal(expected?.Replace("\\n", "\n"), ClickHouseQueryCommand.Wrap(statement, ["t"], [0]));

    [Fact]
    public void A_top_level_dynamic_or_variant_runs_again_as_nullable_text_so_null_stays_null()
    {
        Assert.Equal("SELECT * REPLACE (CAST(`d`, 'Nullable(String)') AS `d`, toString(`a`) AS `a`) FROM (\nSELECT d, a\n)",
            ClickHouseQueryCommand.Wrap("SELECT d, a", ["d", "a"], [0, 1], ["Dynamic", "Array(Dynamic)"]));
        Assert.Equal("SELECT * REPLACE (CAST(`v`, 'Nullable(String)') AS `v`) FROM (\nSELECT v\n)",
            ClickHouseQueryCommand.Wrap("SELECT v", ["v"], [0], ["Variant(DateTime64(9), String)"]));
    }

    [Fact]
    public void A_result_whose_column_names_repeat_or_are_empty_is_not_wrapped()
    {
        Assert.Null(ClickHouseQueryCommand.Wrap("SELECT 1", ["a", "a"], [0]));
        Assert.Null(ClickHouseQueryCommand.Wrap("SELECT 1", [""], [0]));
        Assert.Equal("SELECT * REPLACE (toString(`we``ird`) AS `we``ird`) FROM (\nSELECT 1\n)".Replace("\\n", "\n").Replace("``", "\\`"),
            ClickHouseQueryCommand.Wrap("SELECT 1", ["we`ird"], [0]));
    }

    [Theory]
    [InlineData("SimpleAggregateFunction(anyLast, Nullable(String))", true)]
    [InlineData("SimpleAggregateFunction(any, String)", false)]
    [InlineData("LowCardinality(Nullable(String))", true)]
    [InlineData("Nullable(UInt8)", true)]
    [InlineData("SimpleAggregateFunction(groupArrayArray(10), Array(Nullable(String)))", false)]
    public void Nullability_is_read_through_the_wrappers(string type, bool nullable) => Assert.Equal(nullable, ClickHouseMetadata.IsNullable(type));

    // ---- definitions read on tokens (View dependencies) ----

    [Theory]
    [InlineData("CREATE VIEW d.v AS SELECT a FROM d.t", "R:d.t")]
    [InlineData("CREATE VIEW d.v AS SELECT a FROM `my db`.\"T x\" AS s INNER JOIN t2 USING (a)", "R:d.t2|R:my db.T x")]
    [InlineData("CREATE VIEW d.v AS WITH c AS (SELECT 1 AS a) SELECT * FROM c, d.t", "R:d.t")]
    [InlineData("CREATE VIEW d.v AS SELECT * FROM d.a AS x, d.b y, `c` WHERE 1", "R:d.a|R:d.b|R:d.c")]
    [InlineData("CREATE VIEW d.v AS SELECT extract(DAY FROM x) AS e, trim(BOTH ' ' FROM s) FROM numbers(10) ARRAY JOIN arr AS fake", "")]
    [InlineData("CREATE VIEW d.v AS SELECT * FROM (SELECT * FROM d.inner_t) JOIN remote('h', d.r) USING (a)", "R:d.inner_t")]
    [InlineData("CREATE MATERIALIZED VIEW d.mv TO d.dst (`a` UInt64) AS SELECT a FROM d.src", "W:d.dst|R:d.src")]
    [InlineData("CREATE MATERIALIZED VIEW d.mv (`a` UInt64) ENGINE = Memory AS SELECT a FROM d.src", "R:d.src")]
    [InlineData("CREATE VIEW d.v AS SELECT dictGet('o.dict', 'x', 1), dictGetOrDefault('dict2', 'x', 1, 0) FROM d.t", "R:d.dict2|R:d.t|R:o.dict")]
    [InlineData("CREATE DICTIONARY d.dict (k UInt64) PRIMARY KEY k SOURCE(CLICKHOUSE(TABLE 'src' DB 'o' PASSWORD '[HIDDEN]')) LAYOUT(FLAT()) LIFETIME(0)", "R:o.src")]
    [InlineData("CREATE DICTIONARY d.dict (k UInt64) PRIMARY KEY k SOURCE(CLICKHOUSE(TABLE 'src')) LAYOUT(FLAT()) LIFETIME(0)", "R:d.src")]
    [InlineData("CREATE DICTIONARY d.dict (k UInt64) PRIMARY KEY k SOURCE(CLICKHOUSE(QUERY 'SELECT k FROM o.q WHERE k > 0')) LAYOUT(FLAT()) LIFETIME(0)", "R:o.q")]
    [InlineData("CREATE DICTIONARY d.dict (k UInt64) PRIMARY KEY k SOURCE(CLICKHOUSE(HOST 'other.example' TABLE 'src')) LAYOUT(FLAT()) LIFETIME(0)", "")]
    [InlineData("CREATE VIEW d.v AS SELECT 'FROM d.not_a_table' AS s /* FROM d.nor_this */ FROM d.t", "R:d.t")]
    [InlineData("CREATE TABLE d.t (a UInt64) ENGINE = MergeTree ORDER BY a", "")]
    // OPEN-ITEMS 2026-12-09: the table behind a Distributed or Buffer table, and a Join table read by joinGet.
    [InlineData("CREATE TABLE d.x (`a` UInt64 DEFAULT f('ENGINE', 1)) ENGINE = Distributed('c', 'o', 'src', cityHash64(a, 1), 'policy') SETTINGS fsync_after_insert = 0", "R:o.src")]
    [InlineData("CREATE TABLE d.x (`a` UInt64) ENGINE = Distributed(c, currentDatabase(), `T x`)", "R:d.T x")]
    [InlineData("CREATE TABLE d.x (`a` UInt64) ENGINE = Buffer('', 'src', 16, 10, 100, 10000, 1000000, 10000000, 100000000)", "W:d.src")]
    [InlineData("CREATE TABLE d.x (`a` UInt64) ENGINE = Merge('o', '^src')", "")]
    [InlineData("CREATE TABLE d.x (`a` UInt64) ENGINE = Distributed('c', 'o'", "")]
    [InlineData("CREATE TABLE d.x (`a` UInt64) ENGINE", "")]
    [InlineData("CREATE VIEW d.v AS SELECT joinGet('o.j', 'x', 1), joinGetOrNull('j2', 'x', 1) FROM d.t", "R:d.j2|R:d.t|R:o.j")]
    public void A_definitions_reads_and_writes_are_found_on_tokens(string definition, string expected)
    {
        var refs = Querithm.Providers.ClickHouse.ClickHouseDefinitions.References(definition, "d")
            .Select(r => $"{(r.Role == Querithm.Providers.ClickHouse.ClickHouseDefinitions.Role.Reads ? "R" : "W")}:{r.Database}.{r.Name}");
        Assert.Equal(expected, string.Join("|", refs.OrderBy(x => x[0] == 'W' ? 0 : 1).ThenBy(x => x, StringComparer.Ordinal)));
    }

    sealed class TestColumn : System.Data.Common.DbColumn
    {
        public TestColumn(int precision, int scale) { NumericPrecision = precision; NumericScale = scale; }
    }

    [Fact]
    public async Task The_self_test_reads_every_value_family_through_the_driver() => Assert.Null(await ClickHouseSelfTest.RunAsync(CancellationToken.None));

    // ---- provider rules ----

    static readonly ClickHouseProvider Provider = new();

    static Profile P(TlsMode tls = TlsMode.Default, string host = "ch.example.com", int? port = null) => new()
    {
        Id = "p", Name = "ch", Engine = Engine.ClickHouse, Host = host, Port = port, Auth = AuthKind.Password, Username = "u", TlsMode = tls,
    };

    [Fact]
    public void Every_unavailable_feature_is_refused_with_a_reason()
    {
        // Find usages, rename (what a rename cannot carry through is refused per dependent) and the activity monitor (its panes
        // without data degrade with their own reasons: ClickHouseActivityTests) are offered.
        foreach (var f in Enum.GetValues<Feature>().Where(f => f is not (Feature.ChangeDatabase or Feature.References or Feature.Monitor)))
            Assert.False(string.IsNullOrWhiteSpace(Provider.FeatureRefusal(f)), f.ToString());
        Assert.Null(Provider.FeatureRefusal(Feature.ChangeDatabase));
        Assert.Null(Provider.FeatureRefusal(Feature.References));
        Assert.Null(Provider.FeatureRefusal(Feature.Monitor));
        Assert.NotNull(Provider.References);
        Assert.NotNull(Provider.RenameScripts);
        Assert.NotNull(Provider.Activity);
        Assert.Contains("sorting key", Provider.FeatureRefusal(Feature.DataEdit));
        Assert.Contains("block by block", Provider.FeatureRefusal(Feature.Import));
    }

    [Fact]
    public async Task The_refusing_services_throw_the_same_reason()
    {
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => Provider.Transactions.BeginAsync(null!, CancellationToken.None));
        Assert.Equal(ClickHouseUnavailable.TransactionsReason, ex.Message);
        Assert.Equal(ClickHouseUnavailable.DataEditReason, Provider.DataEdit.LockReason(new SnapColumn { Name = "a", Type = "UInt64", Nullable = false, Identity = false, Computed = false, Pk = false, Ordinal = 1 }));
        Assert.Null(Provider.Import.Loader);
        Assert.Equal(ClickHousePlans.NoActualPlan, Provider.Plans.Refusal("SELECT 1", PlanMode.Actual));
        Assert.Null(Provider.Plans.Refusal("SELECT 1", PlanMode.Estimated));
    }

    [Fact]
    public void Unchecked_tls_is_only_the_require_mode_the_dialog_offers()
    {
        Assert.Contains("Require mode", Provider.ValidateProfile(P(TlsMode.Mandatory)));
        Assert.Contains("Require mode", Provider.ValidateProfile(P() with { TrustCert = true }));
        Assert.Null(Provider.ValidateProfile(P(TlsMode.Require)));
        Assert.Null(Provider.ValidateProfile(P(TlsMode.Strict)));
    }

    [Theory]
    [InlineData(TlsMode.Prefer)]
    [InlineData(TlsMode.Optional)]
    public void A_prefer_tls_mode_is_refused_because_http_and_https_are_separate_ports(TlsMode mode) =>
        Assert.Contains("prefer TLS", Provider.ValidateProfile(P(mode)));

    [Theory]
    [InlineData(TlsMode.Default, "https", 8443, "ChainAndName")]
    [InlineData(TlsMode.VerifyFull, "https", 8443, "ChainAndName")]
    [InlineData(TlsMode.VerifyCa, "https", 8443, "Chain")]
    [InlineData(TlsMode.Require, "https", 8443, "None")]
    [InlineData(TlsMode.Disable, "http", 8123, "None")]
    public void Tls_modes_map_to_a_scheme_port_and_certificate_check(TlsMode mode, string scheme, int port, string rule)
    {
        var e = ClickHouseConnections.EndpointOf(P(mode));
        Assert.Equal((scheme, port, rule), (e.Scheme, e.Port, e.Rule.ToString()));
    }

    [Fact]
    public void Through_a_tunnel_the_url_keeps_the_real_name_and_only_the_sockets_go_to_the_forward()
    {
        var (routed, note) = Provider.RouteThrough(P(port: 8443), "127.0.0.1", 50123);
        Assert.Null(note);
        var e = ClickHouseConnections.EndpointOf(routed);
        Assert.Equal(("ch.example.com", 8443), (e.Host, e.Port));
        Assert.Equal(("127.0.0.1", 50123), e.Dial);
        Assert.Equal(CertificateRule.ChainAndName, e.Rule);
    }

    [Fact]
    public void A_stored_tunnel_option_cannot_retarget_a_direct_connection()
    {
        var p = P() with { Options = new() { [ClickHouseConnections.TunnelHostOption] = "evil.example" } };
        var e = ClickHouseConnections.EndpointOf(p);
        Assert.Equal("ch.example.com", e.Host);
        Assert.Null(e.Dial);
    }

    [Fact]
    public void A_pasted_connection_string_fills_the_profile_and_keeps_the_password_out_of_it()
    {
        var r = Provider.ParseConnectionString("Host=ch.example.com;Port=8443;Protocol=https;Username=reader;Password=s3cr3t;Database=web;Compression=false", P());
        Assert.Equal(("ch.example.com", 8443, "reader", "web"), (r.Profile.Host, r.Profile.Port, r.Profile.Username, r.Profile.DatabaseDefault));
        Assert.Equal("s3cr3t", r.Secret);
        Assert.Contains(r.NotApplied, n => n.Equals("Compression", StringComparison.OrdinalIgnoreCase));
        var plain = Provider.ParseConnectionString("Host=h;Protocol=http", P());
        Assert.Equal(TlsMode.Disable, plain.Profile.TlsMode);
        Assert.NotEmpty(plain.Notes);
    }

    [Fact]
    public void The_connection_string_shown_never_holds_the_password_unless_given()
    {
        Assert.DoesNotContain("Password", Provider.BuildConnectionString(P(), null, null), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Protocol=https", Provider.BuildConnectionString(P(), null, null), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Code: 62. DB::Exception: Syntax error: failed at position 17 (x): x. Expected one of ... (SYNTAX_ERROR) (version 26.8.58.3 (official build))",
        "Syntax error: failed at position 17 (x): x. Expected one of ... (SYNTAX_ERROR)", 17)]
    [InlineData("Code: 60. DB::Exception: Unknown table expression identifier 't'. (UNKNOWN_TABLE) (version 26.8.58.3 (official build))",
        "Unknown table expression identifier 't'. (UNKNOWN_TABLE)", null)]
    public void Server_errors_lose_their_framing_and_keep_their_position(string message, string text, int? position)
    {
        var (t, p) = ClickHouseProvider.ServerMessage(message);
        Assert.Equal(text, t);
        Assert.Equal(position, p);
    }

    [Theory]
    [InlineData("SELECT 1\nFROM t\nWHERE", 16, 2)]
    [InlineData("SELECT 1\nFROM t\nWHERE", 17, 3)]
    [InlineData("SELECT 'é'\nX", 14, 2)]
    public void A_server_position_counts_utf8_bytes_to_its_line(string text, int position, int line) => Assert.Equal(line, ClickHouseProvider.LineAt(text, position));

    [Theory]
    [InlineData("26.8.58.3", "26.8.58.3")]
    [InlineData("26.8.58.3\r\nX-Evil: 1", "26.8.58.3")]
    [InlineData("", "unknown")]
    public void The_version_shown_is_its_leading_token(string raw, string shown) => Assert.Equal(shown, ClickHouseProvider.CleanVersion(raw));

    [Fact]
    public void Parameters_bind_by_name_as_text_the_server_types_by_its_placeholder()
    {
        using var cmd = new ClickHouse.Driver.ADO.ClickHouseCommand();
        Provider.AddParameter(cmd, new QueryParameter { Name = "{a:UInt64}", Value = "1" });
        Provider.AddParameter(cmd, new QueryParameter { Name = "b", IsNull = true });
        var a = (ClickHouse.Driver.ADO.Parameters.ClickHouseDbParameter)cmd.Parameters[0];
        Assert.Equal(("a", "String", (object)"1"), (a.ParameterName, a.ClickHouseType, a.Value));
        Assert.Equal(DBNull.Value, cmd.Parameters[1].Value);
        Provider.PrepareCommand(cmd);
        Assert.StartsWith("querithm-", cmd.QueryId);
    }

    [Fact]
    public void A_cancel_error_is_the_servers_query_was_cancelled_or_the_request_ended_here()
    {
        Assert.True(Provider.IsCancelError(new ClickHouse.Driver.ClickHouseServerException("Code: 394. DB::Exception: Query was cancelled. (QUERY_WAS_CANCELLED)", "q", 394)));
        Assert.True(Provider.IsCancelError(new TaskCanceledException()));
        Assert.False(Provider.IsCancelError(new ClickHouse.Driver.ClickHouseServerException("Code: 60. DB::Exception: x", "q", 60)));
        Assert.False(Provider.IsCancelError(new IOException("reset")));
    }

    // ---- certificates ----

    static X509Certificate2 Cert(string name, DateTimeOffset from, DateTimeOffset to, X509Certificate2? issuer = null, bool ca = false)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        if (!ca) req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        if (issuer == null) return req.CreateSelfSigned(from, to);
        using var signed = req.Create(issuer, from, to, RandomNumberGenerator.GetBytes(8));
        return signed.CopyWithPrivateKey(key);
    }

    [Fact]
    public void The_certificate_check_finds_an_untrusted_root_a_wrong_name_and_an_expired_certificate()
    {
        var now = DateTimeOffset.UtcNow;
        using var ca = Cert("Test CA", now.AddDays(-60), now.AddYears(1), ca: true);
        using var leaf = Cert("ch.example.com", now.AddDays(-1), now.AddDays(30), ca);
        using var expired = Cert("ch.example.com", now.AddDays(-30), now.AddDays(-1), ca);
        var roots = new X509Certificate2Collection { ca };
        Assert.Null(ClickHouseConnections.CertificateProblem(leaf, null, SslPolicyErrors.RemoteCertificateChainErrors, CertificateRule.ChainAndName, "ch.example.com", roots));
        Assert.Equal(TlsCertReason.NameMismatch, ClickHouseConnections.CertificateProblem(leaf, null, SslPolicyErrors.None, CertificateRule.ChainAndName, "other.example.com", roots));
        Assert.Null(ClickHouseConnections.CertificateProblem(leaf, null, SslPolicyErrors.None, CertificateRule.Chain, "other.example.com", roots));
        Assert.Equal(TlsCertReason.UntrustedRoot, ClickHouseConnections.CertificateProblem(leaf, null, SslPolicyErrors.RemoteCertificateChainErrors, CertificateRule.ChainAndName, "ch.example.com", null));
        using var otherCa = Cert("Other CA", now.AddDays(-1), now.AddYears(1), ca: true);
        Assert.Equal(TlsCertReason.UntrustedRoot, ClickHouseConnections.CertificateProblem(leaf, null, SslPolicyErrors.None, CertificateRule.ChainAndName, "ch.example.com", [otherCa]));
        Assert.Equal(TlsCertReason.Expired, ClickHouseConnections.CertificateProblem(expired, null, SslPolicyErrors.None, CertificateRule.ChainAndName, "ch.example.com", roots));
        Assert.Null(ClickHouseConnections.CertificateProblem(null, null, SslPolicyErrors.RemoteCertificateNotAvailable, CertificateRule.None, "x", null));
    }

    [Fact]
    public void A_ca_file_that_is_not_a_certificate_is_refused_naming_the_file_only()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("qch-ca-").FullName, "not-a-cert.pem");
        File.WriteAllText(path, "hello");
        var ex = Assert.Throws<InvalidOperationException>(() => ClickHouseConnections.Roots(path));
        Assert.Contains("not-a-cert.pem", ex.Message);
        Assert.DoesNotContain(Path.GetDirectoryName(path)!, ex.Message);
    }
}
