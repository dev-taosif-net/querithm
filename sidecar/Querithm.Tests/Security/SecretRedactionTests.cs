using Microsoft.Extensions.Logging;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Monitoring;
using Querithm.Core.Store;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Querithm.Tests.Fakes;

namespace Querithm.Tests.Security;

/// <summary>
/// L4: a secret typed in SQL is masked on the engine's tokens before the text is kept (history, the monitor's text
/// store); the rest of the statement stays as typed. On Unix the data folder, store.db and the logs are the user's alone.
/// </summary>
public class SecretRedactionTests
{
    static string Redact(IDialectService language, string sql) => language.RedactSecrets(sql).Text;

    public static TheoryData<string, string> SqlServer => new()
    {
        { "ALTER LOGIN sa WITH PASSWORD = 'Hunter2!'", "ALTER LOGIN sa WITH PASSWORD = <redacted>" },
        { "ALTER LOGIN app WITH PASSWORD = N'n3w' OLD_PASSWORD = N'0ld'", "ALTER LOGIN app WITH PASSWORD = <redacted> OLD_PASSWORD = <redacted>" },
        { "CREATE LOGIN app WITH PASSWORD = 'p@ss', CHECK_POLICY = OFF", "CREATE LOGIN app WITH PASSWORD = <redacted>, CHECK_POLICY = OFF" },
        { "CREATE LOGIN app WITH PASSWORD = 0x0200A1B2 HASHED", "CREATE LOGIN app WITH PASSWORD = <redacted> HASHED" },
        { "CREATE USER u WITH PASSWORD = 'contained1'", "CREATE USER u WITH PASSWORD = <redacted>" },
        { "CREATE CREDENTIAL c WITH IDENTITY = 'acct', SECRET = 'sv=2025&sig=abc'", "CREATE CREDENTIAL c WITH IDENTITY = 'acct', SECRET = <redacted>" },
        { "OPEN MASTER KEY DECRYPTION BY PASSWORD = 'mk-pass'", "OPEN MASTER KEY DECRYPTION BY PASSWORD = <redacted>" },
        { "BACKUP DATABASE d TO DISK = 'd.bak' WITH PASSWORD = 'bk1', MEDIAPASSWORD = 'm2'", "BACKUP DATABASE d TO DISK = 'd.bak' WITH PASSWORD = <redacted>, MEDIAPASSWORD = <redacted>" },
        { "CREATE APPLICATION ROLE r WITH PASSWORD = 'ar1'", "CREATE APPLICATION ROLE r WITH PASSWORD = <redacted>" },
        { "EXEC sp_addlinkedsrvlogin @rmtsrvname = 'S', @useself = 'false', @rmtuser = 'u', @rmtpassword = 'lnk'", "EXEC sp_addlinkedsrvlogin @rmtsrvname = 'S', @useself = 'false', @rmtuser = 'u', @rmtpassword = <redacted>" },
        { "EXEC sp_addlinkedsrvlogin 'S', 'false', NULL, 'u', 'lnk'", "EXEC sp_addlinkedsrvlogin 'S', 'false', NULL, 'u', <redacted>" },
        { "EXEC sp_setapprole 'r', 'ar1'; SELECT 'ar1-not-a-secret'", "EXEC sp_setapprole 'r', <redacted>; SELECT 'ar1-not-a-secret'" },
        { "EXEC sp_password @old = 'a1b', @new = 'c2d', @loginame = 'x'", "EXEC sp_password @old = <redacted>, @new = <redacted>, @loginame = 'x'" },
        { "DECLARE @pwd nvarchar(50) = N'v4r'; SET @password = 'v5r';", "DECLARE @pwd nvarchar(50) = <redacted>; SET @password = <redacted>;" },
        { "SELECT ENCRYPTBYPASSPHRASE('phr', 'data')", "SELECT ENCRYPTBYPASSPHRASE(<redacted>, 'data')" },
        { "SELECT name, 'password' FROM sys.sql_logins -- PASSWORD = 'in a comment'", "SELECT name, 'password' FROM sys.sql_logins -- PASSWORD = 'in a comment'" },
        { "SELECT 1", "SELECT 1" },
    };

    [Theory]
    [MemberData(nameof(SqlServer))]
    public void Sql_server_secrets_are_masked_on_scriptdom_tokens(string sql, string expected) => Assert.Equal(expected, Redact(new TSqlLanguageService(), sql));

    public static TheoryData<string, string> Postgres => new()
    {
        { "ALTER ROLE app PASSWORD 'Hunter2!' VALID UNTIL '2027-01-01'", "ALTER ROLE app PASSWORD <redacted> VALID UNTIL '2027-01-01'" },
        { "CREATE USER u WITH LOGIN ENCRYPTED PASSWORD 'md5abc'", "CREATE USER u WITH LOGIN ENCRYPTED PASSWORD <redacted>" },
        { "ALTER USER u WITH PASSWORD E'it\\'s'", "ALTER USER u WITH PASSWORD <redacted>" },
        { "CREATE ROLE r PASSWORD $$dollar$$", "CREATE ROLE r PASSWORD <redacted>" },
        { "CREATE USER MAPPING FOR u SERVER s OPTIONS (user 'remote', password 'fdw1')", "CREATE USER MAPPING FOR u SERVER s OPTIONS (user 'remote', password <redacted>)" },
        { "CREATE SUBSCRIPTION s CONNECTION 'host=h dbname=d password=sub1' PUBLICATION p", "CREATE SUBSCRIPTION s CONNECTION <redacted> PUBLICATION p" },
        { "SELECT crypt('pw1', gen_salt('bf')), pgp_sym_encrypt('data', 'k3y')", "SELECT crypt(<redacted>, gen_salt('bf')), pgp_sym_encrypt('data', <redacted>)" },
        { "SELECT app.set_login(name => 'u', password => 'pw2')", "SELECT app.set_login(name => 'u', password => <redacted>)" },
        { "ALTER ROLE app PASSWORD NULL", "ALTER ROLE app PASSWORD NULL" },
        { "SELECT 'PASSWORD' AS label", "SELECT 'PASSWORD' AS label" },
        // Not in single quotes: the server refuses it, and the text is kept in the history all the same (OPEN-ITEMS 2026-12-23).
        { "ALTER ROLE r PASSWORD \"Hunter2!\"", "ALTER ROLE r PASSWORD <redacted>" },
        { "CREATE USER u WITH LOGIN ENCRYPTED PASSWORD \"my \"\"Hunter2\"\"\" VALID UNTIL '2027-01-01'; SELECT 1", "CREATE USER u WITH LOGIN ENCRYPTED PASSWORD <redacted> VALID UNTIL '2027-01-01'; SELECT 1" },
        { "ALTER USER u PASSWORD = \"Hunter2!\"", "ALTER USER u PASSWORD = <redacted>" },
        { "ALTER ROLE r PASSWORD Hunter2!--x9 VALID UNTIL '2027-01-01'", "ALTER ROLE r PASSWORD <redacted> VALID UNTIL '2027-01-01'" },
        { "SELECT 1\nCREATE ROLE r LOGIN PASSWORD 12345678;", "SELECT 1\nCREATE ROLE r LOGIN PASSWORD <redacted>;" },
        { "CREATE USER MAPPING FOR u SERVER s OPTIONS (user 'remote', password \"fdw1\", other Hunter)", "CREATE USER MAPPING FOR u SERVER s OPTIONS (user 'remote', password <redacted>, other Hunter)" },
        { "ALTER USER MAPPING FOR u SERVER s OPTIONS (SET password fdw1)", "ALTER USER MAPPING FOR u SERVER s OPTIONS (SET password <redacted>)" },
        { "UPDATE users SET password = \"Hunter2!\" WHERE id = 1", "UPDATE users SET password = <redacted> WHERE id = 1" },
        { "SELECT * FROM users WHERE \"Password\" = \"hunter2\"", "SELECT * FROM users WHERE \"Password\" = <redacted>" },
        // What only looks like one stays: an alias, a column, a role of that name.
        { "SELECT password \"Alias\", \"password\" \"P\" FROM users", "SELECT password \"Alias\", \"password\" \"P\" FROM users" },
        { "CREATE TABLE users (id int, password \"HashType\")", "CREATE TABLE users (id int, password \"HashType\")" },
        { "UPDATE users SET \"password\" = \"new_password\" WHERE \"password\" = \"u\".\"x\"", "UPDATE users SET \"password\" = \"new_password\" WHERE \"password\" = \"u\".\"x\"" },
        { "ALTER ROLE password LOGIN; ALTER ROLE a RENAME TO password", "ALTER ROLE password LOGIN; ALTER ROLE a RENAME TO password" },
        { "ALTER ROLE r PASSWORD :pw; ALTER ROLE r PASSWORD :'pw'; ALTER ROLE r PASSWORD $1", "ALTER ROLE r PASSWORD :pw; ALTER ROLE r PASSWORD :'pw'; ALTER ROLE r PASSWORD $1" },
        { "ALTER ROLE r NOLOGIN\nCOMMENT ON COLUMN t.password IS 'x'", "ALTER ROLE r NOLOGIN\nCOMMENT ON COLUMN t.password IS 'x'" },
        { "ALTER ROLE r NOLOGIN\nSELECT password \"Alias\" FROM users", "ALTER ROLE r NOLOGIN\nSELECT password \"Alias\" FROM users" },
        // An address with a password in it, in a comment.
        { "SELECT 1 -- from postgres://app:Hunter2@db.test/shop", "SELECT 1 -- from postgres://app:<redacted>@db.test/shop" },
        { "/* a://u:p1@h b://v:p2@h */ SELECT 'x', 'postgres://app:Hunter2@db.test' /* c://w:p3@h */", "/* a://u:<redacted>@h b://v:<redacted>@h */ SELECT 'x', <redacted> /* c://w:<redacted>@h */" },
        { "SELECT 1 -- see https://wiki.test:8443/page@home, user@wiki.test", "SELECT 1 -- see https://wiki.test:8443/page@home, user@wiki.test" },
    };

    /// <summary>The server's error names the part of a password without quotes at which it stopped.</summary>
    [Theory]
    [InlineData("ALTER ROLE r PASSWORD Hunter2!x9y8", "syntax error at or near \"Hunter2\"", "syntax error at or near \"***\"")]
    [InlineData("ALTER ROLE r PASSWORD \"Hunter2!\"", "syntax error at or near \"\"Hunter2!\"\"", "syntax error at or near \"\"***\"\"")]
    [InlineData("SELECT 1 -- postgres://app:Hunter2@db.test", "could not translate \"app:Hunter2@db.test\"", "could not translate \"app:***@db.test\"")]
    public void An_error_that_quotes_a_password_typed_without_quotes_is_masked(string sql, string error, string masked)
    {
        Assert.Equal(masked, new PgLanguageService().RedactSecrets(sql).Mask(error));
        Assert.Equal(masked, new CockroachDbLanguageService().RedactSecrets(sql).Mask(error));
    }

    /// <summary>CockroachDB has PostgreSQL's rules; a masked text is masked again when it is run again.</summary>
    [Theory, MemberData(nameof(Postgres))]
    public void Postgres_rules_hold_on_CockroachDB_and_twice(string sql, string expected)
    {
        Assert.Equal(expected, Redact(new CockroachDbLanguageService(), sql));
        Assert.Equal(expected, Redact(new PgLanguageService(), expected));
    }

    public static TheoryData<string, string> Oracle => new()
    {
        { "connect scott/tiger@db", "connect scott/ <redacted>@db" },
        { "CONN scott/tiger", "CONN scott/ <redacted>" },
        { "SELECT 1 FROM dual;\nCONNECT scott/\"Ti@ger 1\"@//db:1521/shop AS SYSDBA\nSELECT 2 FROM dual;", "SELECT 1 FROM dual;\nCONNECT scott/ <redacted>@//db:1521/shop AS SYSDBA\nSELECT 2 FROM dual;" },
        // Below a statement without a ';' it is no command: this text is sent, and kept.
        { "SELECT * FROM emp\n  Connect scott/Ti#ger--1!x;", "SELECT * FROM emp\n  Connect scott/ <redacted>;" },
        { "SELECT * FROM emp -- all\nconnec app[scott]/p@ss@db\nSELECT 1 FROM dual", "SELECT * FROM emp -- all\nconnec app[scott]/ <redacted>@db\nSELECT 1 FROM dual" },
        { "SELECT * FROM emp\nCONNECT scott/*tiger@db", "SELECT * FROM emp\nCONNECT scott/ <redacted>@db" },
        { "SELECT * FROM emp\nCONNECT scott/ti'ger@db\nALTER USER a IDENTIFIED BY b", "SELECT * FROM emp\nCONNECT scott/ <redacted>@db\nALTER USER a IDENTIFIED BY <redacted>" },
        { "CONNECT scott/ <redacted>@db", "CONNECT scott/ <redacted>@db" },
        // No password, or no sign-in.
        { "CONNECT / AS SYSDBA", "CONNECT / AS SYSDBA" },
        { "CONNECT scott /tiger@db", "CONNECT scott / <redacted>@db" },
        { "conn scott / tiger", "conn scott / <redacted>" },
        { "SELECT 1 FROM dual\nCONNECT scott / tiger@db", "SELECT 1 FROM dual\nCONNECT scott / <redacted>@db" },
        { "CONNECT scott@db AS SYSDBA /* my note */", "CONNECT scott@db AS SYSDBA /* my note */" },
        { "SELECT id FROM emp\nconn WHERE id / 2 = 1", "SELECT id FROM emp\nconn WHERE id / 2 = 1" },
        { "SELECT a,\n conn *b/c FROM t;\nALTER USER a IDENTIFIED BY b", "SELECT a,\n conn *b/c FROM t;\nALTER USER a IDENTIFIED BY <redacted>" },
        { "CONNECT scott@db", "CONNECT scott@db" },
        { "SELECT id FROM emp START WITH id = 1\nCONNECT BY id/2 = PRIOR id", "SELECT id FROM emp START WITH id = 1\nCONNECT BY id/2 = PRIOR id" },
        { "SELECT id FROM emp\nconn WHERE id/2 = 1", "SELECT id FROM emp\nconn WHERE id/2 = 1" },
        { "SELECT id, connect a/b FROM emp", "SELECT id, connect a/b FROM emp" },
        { "CREATE DATABASE LINK l\nCONNECT TO u IDENTIFIED BY linkPw1", "CREATE DATABASE LINK l\nCONNECT TO u IDENTIFIED BY <redacted>" },
    };

    [Theory, MemberData(nameof(Oracle))]
    public void Oracle_secrets_are_masked_on_its_tokens(string sql, string expected)
    {
        Assert.Equal(expected, Redact(new Querithm.Intelligence.Oracle.OracleLanguageService(), sql));
        Assert.Equal(expected, Redact(new Querithm.Intelligence.Oracle.OracleLanguageService(), expected));
    }

    /// <summary>Each password hides the next line from the lexer.</summary>
    [Fact]
    public void Sign_in_lines_whose_passwords_open_a_string_are_all_masked()
    {
        var sql = "SELECT 1 FROM dual\n" + string.Concat(Enumerable.Range(0, 200).Select(i => $"connect u{i}/it's{i}pw\n"));
        Assert.DoesNotContain("pw", Redact(new Querithm.Intelligence.Oracle.OracleLanguageService(), sql), StringComparison.Ordinal);
    }

    /// <summary><c>password = "x"</c>: a name to the engine, or a string to SQLite, and always a password to its author.</summary>
    [Fact]
    public void A_password_in_double_quotes_behind_an_equals_sign_is_masked_on_every_engine()
    {
        IDialectService[] all = [new TSqlLanguageService(), new PgLanguageService(), new CockroachDbLanguageService(), new MySqlLanguageService(), new Querithm.Intelligence.MySql.TiDbLanguageService(),
            new SqliteLanguageService(), new DuckDbLanguageService(), new Querithm.Intelligence.Oracle.OracleLanguageService(), new Querithm.Intelligence.ClickHouse.ClickHouseLanguageService(), new CassandraLanguageService()];
        foreach (var language in all)
        {
            Assert.Equal("UPDATE users SET password = <redacted> WHERE id = 1", Redact(language, "UPDATE users SET password = \"Hunter2!\" WHERE id = 1"));
            Assert.Equal("SELECT 1 /* x://app:<redacted>@h */", Redact(language, "SELECT 1 /* x://app:Hunter2!@h */"));
        }
    }

    [Theory]
    [MemberData(nameof(Postgres))]
    public void Postgres_secrets_are_masked_on_its_tokens(string sql, string expected) => Assert.Equal(expected, Redact(new PgLanguageService(), sql));

    public static TheoryData<string, string> MySql => new()
    {
        { "CREATE USER 'bob'@'%' IDENTIFIED BY 'Hunter2!'", "CREATE USER 'bob'@'%' IDENTIFIED BY <redacted>" },
        { "ALTER USER u IDENTIFIED BY 'n3w' REPLACE '0ld' RETAIN CURRENT PASSWORD", "ALTER USER u IDENTIFIED BY <redacted> REPLACE <redacted> RETAIN CURRENT PASSWORD" },
        { "CREATE USER u IDENTIFIED WITH mysql_native_password AS '*2470C0C0'", "CREATE USER u IDENTIFIED WITH mysql_native_password AS <redacted>" },
        { "CREATE USER u IDENTIFIED VIA ed25519 USING PASSWORD('m4r')", "CREATE USER u IDENTIFIED VIA ed25519 USING PASSWORD(<redacted>)" },
        { "SET PASSWORD FOR 'bob'@'localhost' = 'pw9'", "SET PASSWORD FOR 'bob'@'localhost' = <redacted>" },
        { "SET PASSWORD = \"dq1\"", "SET PASSWORD = <redacted>" },
        { "CHANGE REPLICATION SOURCE TO SOURCE_USER = 'r', SOURCE_PASSWORD = 'rp1'", "CHANGE REPLICATION SOURCE TO SOURCE_USER = 'r', SOURCE_PASSWORD = <redacted>" },
        { "SELECT AES_ENCRYPT('data', 'k3y')", "SELECT AES_ENCRYPT('data', <redacted>)" },
        { "SET @pwd = 'v1'", "SET @pwd = <redacted>" },
    };

    [Theory]
    [MemberData(nameof(MySql))]
    public void Mysql_secrets_are_masked_on_its_tokens(string sql, string expected) => Assert.Equal(expected, Redact(new MySqlLanguageService(), sql));

    public static TheoryData<string, string> DuckDb => new()
    {
        { "CREATE SECRET (TYPE s3, KEY_ID 'AKIAEXAMPLE', SECRET 'wJalr', REGION 'eu-west-1')", "CREATE SECRET (TYPE s3, KEY_ID <redacted>, SECRET <redacted>, REGION 'eu-west-1')" },
        { "CREATE SECRET s (TYPE s3, KEY_ID 'k', SECRET 's', SESSION_TOKEN 'tok')", "CREATE SECRET s (TYPE s3, KEY_ID <redacted>, SECRET <redacted>, SESSION_TOKEN <redacted>)" },
        { "CREATE SECRET (TYPE azure, CONNECTION_STRING 'AccountKey=abc')", "CREATE SECRET (TYPE azure, CONNECTION_STRING <redacted>)" },
        { "CREATE SECRET (TYPE huggingface, TOKEN 'hf_x')", "CREATE SECRET (TYPE huggingface, TOKEN <redacted>)" },
        { "CREATE SECRET (TYPE postgres, HOST 'h', PASSWORD 'pg1')", "CREATE SECRET (TYPE postgres, HOST 'h', PASSWORD <redacted>)" },
        { "SELECT 'KEY_ID' AS k", "SELECT 'KEY_ID' AS k" },
        // In double quotes, or in none.
        { "CREATE SECRET (TYPE s3, KEY_ID \"AKIAEXAMPLE\", SECRET \"wJalr\", REGION \"eu-west-1\")", "CREATE SECRET (TYPE s3, KEY_ID <redacted>, SECRET <redacted>, REGION \"eu-west-1\")" },
        { "CREATE OR REPLACE PERSISTENT SECRET IF NOT EXISTS s IN local_file (TYPE s3, KEY_ID AKIAEXAMPLE, SECRET wJ/al+r, REGION x);SELECT 1", "CREATE OR REPLACE PERSISTENT SECRET IF NOT EXISTS s IN local_file (TYPE s3, KEY_ID <redacted>, SECRET <redacted>, REGION x);SELECT 1" },
        { "CREATE TEMP SECRET secret (TYPE postgres, HOST h, PASSWORD 12ab)", "CREATE TEMP SECRET secret (TYPE postgres, HOST h, PASSWORD <redacted>)" },
        { "CREATE TABLE secret (password varchar, secret text, token \"text\")", "CREATE TABLE secret (password varchar, secret text, token \"text\")" },
        { "CREATE SECRET (TYPE s3, SECRET getenv('X'), KEY_ID 'k')", "CREATE SECRET (TYPE s3, SECRET getenv('X'), KEY_ID <redacted>)" },
        { "CREATE SECRET (TYPE s3, SECRET 's'); CREATE TABLE t (password varchar)", "CREATE SECRET (TYPE s3, SECRET <redacted>); CREATE TABLE t (password varchar)" },
    };

    [Theory]
    [MemberData(nameof(DuckDb))]
    public void Duckdb_secrets_are_masked_on_its_tokens(string sql, string expected) => Assert.Equal(expected, Redact(new DuckDbLanguageService(), sql));

    public static TheoryData<string, string> Sqlite => new()
    {
        { "PRAGMA key = 'k3y'", "PRAGMA key = <redacted>" },
        { "PRAGMA main.rekey('n3w')", "PRAGMA main.rekey(<redacted>)" },
        { "ATTACH DATABASE 'other.db' AS o KEY 'att'", "ATTACH DATABASE 'other.db' AS o KEY <redacted>" },
        { "UPDATE users SET password = 'pw1' WHERE id = 1", "UPDATE users SET password = <redacted> WHERE id = 1" },
        { "SELECT * FROM kv WHERE key = 'not-a-secret'", "SELECT * FROM kv WHERE key = 'not-a-secret'" },
    };

    [Theory]
    [MemberData(nameof(Sqlite))]
    public void Sqlite_secrets_are_masked_on_its_tokens(string sql, string expected) => Assert.Equal(expected, Redact(new SqliteLanguageService(), sql));

    public static TheoryData<string, string> Cassandra => new()
    {
        { "CREATE ROLE app WITH PASSWORD = 'Hunter2!' AND LOGIN = true", "CREATE ROLE app WITH PASSWORD = <redacted> AND LOGIN = true" },
        { "ALTER ROLE app WITH LOGIN = true AND PASSWORD = $$Hunter2!$$", "ALTER ROLE app WITH LOGIN = true AND PASSWORD = <redacted>" },
        { "CREATE ROLE app WITH HASHED PASSWORD = '$2a$10$abc'", "CREATE ROLE app WITH HASHED PASSWORD = <redacted>" },
        { "CREATE ROLE app WITH password='it''s'", "CREATE ROLE app WITH password= <redacted>" },
        { "CREATE USER u WITH PASSWORD 'pw1' SUPERUSER", "CREATE USER u WITH PASSWORD <redacted> SUPERUSER" },
        { "ALTER USER u WITH HASHED PASSWORD '$2a$10$abc'", "ALTER USER u WITH HASHED PASSWORD <redacted>" },
        { "CREATE ROLE r WITH OPTIONS = {'password': 'pw1', 'realm': 'x'}", "CREATE ROLE r WITH OPTIONS = {'password': <redacted>, 'realm': 'x'}" },
        { "CREATE ROLE r WITH OPTIONS = {'bind_password':'pw1', 'access_token' : $$t1$$}", "CREATE ROLE r WITH OPTIONS = {'bind_password': <redacted>, 'access_token' : <redacted>}" },
        { "CREATE ROLE r WITH OPTIONS = {'a': 'b'} AND PASSWORD = 'pw1'", "CREATE ROLE r WITH OPTIONS = {'a': 'b'} AND PASSWORD = <redacted>" },
        { "CREATE ROLE r WITH PASSWORD = 'pw1' // PASSWORD\nAND LOGIN = true", "CREATE ROLE r WITH PASSWORD = <redacted> // PASSWORD\nAND LOGIN = true" },
        { "CREATE ROLE r WITH PASSWORD /* the new one */ = -- here\n 'pw1'", "CREATE ROLE r WITH PASSWORD /* the new one */ = -- here\n <redacted>" },
        { "/* /* */ ALTER ROLE r WITH PASSWORD = 'pw1'", "/* /* */ ALTER ROLE r WITH PASSWORD = <redacted>" },
        { "LOGIN app 'pw1'", "LOGIN app <redacted>" },
        { "login \"App\" 'pw1';\nSELECT 1", "login \"App\" <redacted>;\nSELECT 1" },
        { "LOGIN app p@ss w0rd\nSELECT 1", "LOGIN app <redacted>\nSELECT 1" },
        { "SELECT 1\nLOGIN app 'pw1'", "SELECT 1\nLOGIN app <redacted>" },
        { "CREATE ROLE r WITH PASSWORD = 'open", "CREATE ROLE r WITH PASSWORD = <redacted>" },
        // Double quotes: the server refuses it, and the text is kept in the history all the same.
        { "CREATE ROLE app WITH PASSWORD = \"Hunter2!\"", "CREATE ROLE app WITH PASSWORD = <redacted>" },
        { "CREATE USER app WITH PASSWORD \"Hunter2!\" SUPERUSER", "CREATE USER app WITH PASSWORD <redacted> SUPERUSER" },
        { "CREATE ROLE r WITH OPTIONS = {'password': \"pw1\"}", "CREATE ROLE r WITH OPTIONS = {'password': <redacted>}" },
        { "CREATE ROLE r WITH OPTIONS = {'privateKey': 'k1', 'accessKey': 'k2', 'pass': 'p1', 'access_credentials': 'c1'}", "CREATE ROLE r WITH OPTIONS = {'privateKey': <redacted>, 'accessKey': <redacted>, 'pass': <redacted>, 'access_credentials': <redacted>}" },
        // A map's value may be a number or a uuid (valid for OPTIONS), and what the server refuses is kept too.
        { "CREATE ROLE r WITH OPTIONS = {'password': 12345678, 'n': 5}", "CREATE ROLE r WITH OPTIONS = {'password': <redacted>, 'n': 5}" },
        { "CREATE ROLE r WITH OPTIONS = {'api_token':5b6962dd-3f90-4c93-8f61-eabfa4a803e2}", "CREATE ROLE r WITH OPTIONS = {'api_token': <redacted>}" },
        { "CREATE ROLE r WITH OPTIONS = {'password': hunter2!, 'use_token': true}", "CREATE ROLE r WITH OPTIONS = {'password': <redacted>, 'use_token': true}" },
        { "ALTER ROLE r WITH PASSWORD = Hunter2! AND LOGIN = true", "ALTER ROLE r WITH PASSWORD = <redacted> AND LOGIN = true" },
        { "CREATE USER u WITH PASSWORD ab--cd", "CREATE USER u WITH PASSWORD <redacted>" },
        { "SELECT 1\nCREATE ROLE r WITH LOGIN = true AND PASSWORD = 12345678;", "SELECT 1\nCREATE ROLE r WITH LOGIN = true AND PASSWORD = <redacted>;" },
        // One element of a map.
        { "UPDATE t SET settings['password'] = 'Hunter2!', settings['realm'] = 'x' WHERE id = 1", "UPDATE t SET settings['password'] = <redacted>, settings['realm'] = 'x' WHERE id = 1" },
        { "UPDATE t SET settings['api_token']=12345678 WHERE id = 1 IF settings['password'] = $$old$$", "UPDATE t SET settings['api_token']= <redacted> WHERE id = 1 IF settings['password'] = <redacted>" },
        { "UPDATE t SET m['api_token'] = ?, m['id_token'] = uuid(), m['sort_key'] = 'eu' WHERE id = 1", "UPDATE t SET m['api_token'] = ?, m['id_token'] = uuid(), m['sort_key'] = 'eu' WHERE id = 1" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] != 'old1' AND m['api_token'] IN ('t1', $$t2$$, 12345678) AND m['realm'] IN ('a')", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] != <redacted> AND m['api_token'] IN (<redacted>, <redacted>, <redacted>) AND m['realm'] IN ('a')" },
        { "UPDATE t SET m['password'] = (text)'pw1', b = (text)'x' WHERE id = 1 IF m['password'] NOT IN ('old1') AND b = 'y'", "UPDATE t SET m['password'] = (text)<redacted>, b = (text)'x' WHERE id = 1 IF m['password'] NOT IN (<redacted>) AND b = 'y'" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (?, 'pw1'); SELECT * FROM t WHERE id IN ('x')", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (?, <redacted>); SELECT * FROM t WHERE id IN ('x')" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': (text)'pw1', 'realm': (text)'x'})", "INSERT INTO t (id, m) VALUES (1, {'password': (text)<redacted>, 'realm': (text)'x'})" },
        { "UPDATE t SET m['password'] = -Hunter2, m['api_token'] = #Hunter2 WHERE id = 1", "UPDATE t SET m['password'] = <redacted>, m['api_token'] = <redacted> WHERE id = 1" },
        // A marker's name in the list is none, and stays: the statement runs again from the history.
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (:old, :\"Older\", ( : last ), (text):x) AND b = 'y'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (:old, :\"Older\", ( : last ), (text):x) AND b = 'y'" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (:old, 'pw1', (text)12345678, ab cd)", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (:old, <redacted>, (text)<redacted>, <redacted> <redacted>)" },
        // Refused by the server and kept in the history: not equal and equal as SQL and C# write them, and a comment inside.
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] <> 'old1' AND m['token'] == 'old2' AND m['realm'] <> 'x'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] <> <redacted> AND m['token'] == <redacted> AND m['realm'] <> 'x'" },
        { "UPDATE t SET m['password'] = Hunter2--Xy99z8\nWHERE id = 1", "UPDATE t SET m['password'] = <redacted>\nWHERE id = 1" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': Hunter2/*Xy99z8*/, 'realm': 'x'})", "INSERT INTO t (id, m) VALUES (1, {'password': <redacted>, 'realm': 'x'})" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': 12345678 /* old */, 'token': - 12345678, 'realm': 5})", "INSERT INTO t (id, m) VALUES (1, {'password': <redacted> /* old */, 'token': <redacted>, 'realm': 5})" },
        { "UPDATE t SET m['password'] = +Hunter2, m['api_token'] = %Hunter2, m['id_token'] = *Hunter2 WHERE id = 1", "UPDATE t SET m['password'] = <redacted>, m['api_token'] = <redacted>, m['id_token'] = <redacted> WHERE id = 1" },
        // A password that begins like an operator, with a blank behind it or without; a marker or a call behind a minus is CQL.
        { "UPDATE t SET m['password'] = <Hunter2x, m['api_token'] = +=Hunter2x, m['id_token'] = - Hunter2x WHERE id = 1", "UPDATE t SET m['password'] = < <redacted>, m['api_token'] = += <redacted>, m['id_token'] = <redacted> WHERE id = 1" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': =Hunter2x, 'token': + 12345678, 'realm': 5})", "INSERT INTO t (id, m) VALUES (1, {'password': = <redacted>, 'token': <redacted>, 'realm': 5})" },
        { "INSERT INTO t (id, m) VALUES (1, {'token': -:x, 'api_token': -?, 'id_token': - f(x)})", "INSERT INTO t (id, m) VALUES (1, {'token': -:x, 'api_token': -?, 'id_token': - f(x)})" },
        // The value is missing: the next key or line is not taken for it, and its own secret is found.
        { "INSERT INTO t (id, m) VALUES (1, {'password': + 'token': Hunter2x})", "INSERT INTO t (id, m) VALUES (1, {'password': + 'token': <redacted>})" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': -x:y, 'realm': 5})", "INSERT INTO t (id, m) VALUES (1, {'password': <redacted>, 'realm': 5})" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] !=\nLOGIN app 'Hunter2x'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] !=\nLOGIN app <redacted>" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] !=\nLOGIN app Hunter2x", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] !=\nLOGIN app <redacted>" },
        { "INSERT INTO t (id, m) VALUES (1, {'token': +\nLOGIN app 'Hunter2x'", "INSERT INTO t (id, m) VALUES (1, {'token': <redacted>\nLOGIN app <redacted>" },
        { "ALTER ROLE r WITH PASSWORD =\nLOGIN app Hunter2x", "ALTER ROLE r WITH PASSWORD =\nLOGIN app <redacted>" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': +'token': Hunter2x})", "INSERT INTO t (id, m) VALUES (1, {'password': +'token': <redacted>})" },
        { "INSERT INTO t (id, m) VALUES (1, {password: = token: Hunter2x})", "INSERT INTO t (id, m) VALUES (1, {password: = token: <redacted>})" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] != m['api_token'] = 'Hunter2x'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] != m['api_token'] = <redacted>" },
        { "UPDATE t SET m['password'] = -m['api_token'] = 'Hunter2x' WHERE id = 1", "UPDATE t SET m['password'] = -m['api_token'] = <redacted> WHERE id = 1" },
        // A password that begins with the word, or a LOGIN without a user and a password: values.
        { "UPDATE t SET m['password'] =\nlogin-Hunter2x WHERE id = 1", "UPDATE t SET m['password'] =\n<redacted> WHERE id = 1" },
        { "INSERT INTO t (id, m) VALUES (1, {'password':\nLOGIN 'Hunter2x'})", "INSERT INTO t (id, m) VALUES (1, {'password':\n<redacted> <redacted>})" },
        { "INSERT INTO t (id, m) VALUES (1, {'api_token':\nLOGIN 'Hunter2x', 'realm': 5})", "INSERT INTO t (id, m) VALUES (1, {'api_token':\n<redacted> <redacted>, 'realm': 5})" },
        { "INSERT INTO t (id, m) VALUES (1, {'token': m['password']Hunter2x, 'realm': 5})", "INSERT INTO t (id, m) VALUES (1, {'token': <redacted>, 'realm': 5})" },
        { "ALTER ROLE r WITH PASSWORD =\nLOGIN = true", "ALTER ROLE r WITH PASSWORD =\n<redacted>" },
        // A bracket inside a value does not end the list.
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (Pa#s(w)d, 'pw2222') AND b = 'y'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (<redacted>, <redacted>) AND b = 'y'" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (-f(a), 'pw2222') AND b = 'y'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (-f(a), <redacted>) AND b = 'y'" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN ('pw1' AND b = 5", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (<redacted> AND <redacted> = <redacted>" },
        // LOGIN however it was typed, to the end of its line.
        { "LOGIN 1app 'pw1'", "LOGIN 1app <redacted>" },
        { "LOGIN -u app -p pw1", "LOGIN -u <redacted>" },
        { "LOGIN app ab--cd", "LOGIN app <redacted>" },
        { "LOGIN app //pw1", "LOGIN app <redacted>" },
        { "LOGIN app/**/'pw1'", "LOGIN app<redacted>" },
        { "LOGIN app'pw1' -- the test user", "LOGIN app<redacted> -- the test user" },
        { "SELECT * FROM t\nLOGIN app pw1\nSELECT 1", "SELECT * FROM t\nLOGIN app <redacted>\nSELECT 1" },
        { "SELECT * FROM t WHERE id = 1 -- first\r\n  LOGIN app pw1", "SELECT * FROM t WHERE id = 1 -- first\r\n  LOGIN app <redacted>" },
        // … and whatever the statement before it ends with.
        { "CREATE ROLE app WITH PASSWORD = 'pw1' AND LOGIN = true\nLOGIN app pw1", "CREATE ROLE app WITH PASSWORD = <redacted> AND LOGIN = true\nLOGIN app <redacted>" },
        { "LIST ROLES NORECURSIVE\nLOGIN app pw1", "LIST ROLES NORECURSIVE\nLOGIN app <redacted>" },
        { "DESCRIBE SCHEMA\nLOGIN app pw1", "DESCRIBE SCHEMA\nLOGIN app <redacted>" },
        { "ALTER TABLE t ADD tags set<text>\nLOGIN app pw1", "ALTER TABLE t ADD tags set<text>\nLOGIN app <redacted>" },
        { "DELETE FROM t WHERE id = 1 IF EXISTS\nLOGIN app pw1", "DELETE FROM t WHERE id = 1 IF EXISTS\nLOGIN app <redacted>" },
        { "SELECT * FROM t ORDER BY id DESC\nLOGIN app pw1", "SELECT * FROM t ORDER BY id DESC\nLOGIN app <redacted>" },
        // What only looks like one stays as typed.
        { "SELECT * FROM users WHERE login LIKE 'bob%' AND id = 1", "SELECT * FROM users WHERE login LIKE 'bob%' AND id = 1" },
        { "SELECT * FROM users WHERE login CONTAINS 'x'", "SELECT * FROM users WHERE login CONTAINS 'x'" },
        { "INSERT INTO login JSON '{\"id\": 1}'", "INSERT INTO login JSON '{\"id\": 1}'" },
        { "INSERT INTO shop.login JSON '{\"id\": 1}'", "INSERT INTO shop.login JSON '{\"id\": 1}'" },
        { "SELECT * FROM t LOGIN json 'pw1'", "SELECT * FROM t LOGIN json <redacted>" },
        { "CREATE TRIGGER a ON shop.login USING 'org.Audit'", "CREATE TRIGGER a ON shop.login USING 'org.Audit'" },
        { "GRANT SELECT ON login TO 'reader'; REVOKE SELECT ON login FROM 'reader'", "GRANT SELECT ON login TO 'reader'; REVOKE SELECT ON login FROM 'reader'" },
        { "UPDATE vault SET \"Secrets\" = \"Secrets\" + ['x'] WHERE id = 1", "UPDATE vault SET \"Secrets\" = \"Secrets\" + [<redacted>] WHERE id = 1" },
        { "CREATE TABLE u (id int PRIMARY KEY, password \"HashType\", secret_count int)", "CREATE TABLE u (id int PRIMARY KEY, password \"HashType\", secret_count int)" },
        { "SELECT * FROM t WHERE secret_count = 5", "SELECT * FROM t WHERE secret_count = 5" },
        { "ALTER TABLE users ADD IF NOT EXISTS\n  login text static", "ALTER TABLE users ADD IF NOT EXISTS\n  login text static" },
        { "CREATE ROLE password WITH LOGIN = true", "CREATE ROLE password WITH LOGIN = true" },
        { "CREATE ROLE r WITH GENERATED PASSWORD AND LOGIN = true", "CREATE ROLE r WITH GENERATED PASSWORD AND LOGIN = true" },
        { "ALTER ROLE r WITH PASSWORD = :pw", "ALTER ROLE r WITH PASSWORD = :pw" },
        { "INSERT INTO t (id, m) VALUES (1, {'sort_key': 'eu', 'compass': 'north', 'api_token': uuid(), 'id_token': system.uuid(), 'access_token': ?})", "INSERT INTO t (id, m) VALUES (1, {'sort_key': 'eu', 'compass': 'north', 'api_token': uuid(), 'id_token': system.uuid(), 'access_token': ?})" },
        { "LOGIN app\nSELECT 'x'", "LOGIN app\nSELECT 'x'" },
        { "CREATE TABLE u (\n  id int PRIMARY KEY,\n  login text,\n  name text\n)", "CREATE TABLE u (\n  id int PRIMARY KEY,\n  login text,\n  name text\n)" },
        { "ALTER TABLE u ADD\n  login text", "ALTER TABLE u ADD\n  login text" },
        { "SELECT id,\n  login, name\nFROM u WHERE\n  login = 'x' AND name = 'y'", "SELECT id,\n  login, name\nFROM u WHERE\n  login = 'x' AND name = 'y'" },
        { "SELECT\n  login FROM u", "SELECT\n  login FROM u" },
        { "ALTER ROLE r WITH SUPERUSER = false AND\n  LOGIN = true", "ALTER ROLE r WITH SUPERUSER = false AND\n  LOGIN = true" },
        { "INSERT INTO t (id, m) VALUES (1, {'key': 'a', 'monkey': 'b'})", "INSERT INTO t (id, m) VALUES (1, {'key': 'a', 'monkey': 'b'})" },
        { "SELECT \"password\", \"Name\" FROM \"Users\"", "SELECT \"password\", \"Name\" FROM \"Users\"" },
        { "CREATE ROLE r WITH LOGIN = true AND SUPERUSER = false", "CREATE ROLE r WITH LOGIN = true AND SUPERUSER = false" },
        { "CREATE CUSTOM INDEX i ON t (v) USING 'sai' WITH OPTIONS = {'case_sensitive': 'false', 'similarity_function': 'cosine'}", "CREATE CUSTOM INDEX i ON t (v) USING 'sai' WITH OPTIONS = {'case_sensitive': 'false', 'similarity_function': 'cosine'}" },
        { "SELECT password FROM t WHERE id = 'x' -- PASSWORD = 'in a comment'", "SELECT password FROM t WHERE id = 'x' -- PASSWORD = 'in a comment'" },
        { "SELECT key FROM t WHERE key = 'x'", "SELECT key FROM t WHERE key = 'x'" },
        { "SELECT 'PASSWORD' FROM t", "SELECT 'PASSWORD' FROM t" },
        // Every string of a secret's value: in a call, in brackets, behind a longer cast; what comes after the value stays.
        { "UPDATE t SET m['password'] = textAsBlob('pw1'), b = f('x') WHERE id = 'y'", "UPDATE t SET m['password'] = textAsBlob(<redacted>), b = f('x') WHERE id = 'y'" },
        { "INSERT INTO t (id, m) VALUES (1, {'password': ('pw1'), 'token': (frozen<text>)'t1', 'realm': 'x'})", "INSERT INTO t (id, m) VALUES (1, {'password': (<redacted>), 'token': (frozen<text>)<redacted>, 'realm': 'x'})" },
        { "UPDATE t SET m['password'] = ['pw1', 'pw2'] WHERE id = 'y'", "UPDATE t SET m['password'] = [<redacted>, <redacted>] WHERE id = 'y'" },
        { "UPDATE t SET m['password'] = -ks.f((text)'pw1') WHERE id = 'y' IF b = 'z'", "UPDATE t SET m['password'] = -ks.f((text)<redacted>) WHERE id = 'y' IF b = 'z'" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] LIKE 'pw%' AND b LIKE 'x%'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] LIKE <redacted> AND b LIKE 'x%'" },
        { "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] BETWEEN 'pw1' AND 'pw2' AND b = 'x'", "UPDATE t SET a = 1 WHERE id = 1 IF m['password'] BETWEEN <redacted> AND <redacted> AND b = 'x'" },
    };

    [Theory]
    [MemberData(nameof(Cassandra))]
    public void Cassandra_secrets_are_masked_on_its_tokens(string cql, string expected) => Assert.Equal(expected, Redact(new CassandraLanguageService(), cql));

    /// <summary>What the server refuses is kept in the history too, and a trace has it: a typed slip must not show the password that then works.</summary>
    [Theory]
    [InlineData("ALTER ROLE r PASSWORD = Hunter2!", "ALTER ROLE r PASSWORD = <redacted>")]
    [InlineData("ALTER ROLE r PASSWORD \"Hunter2!\"", "ALTER ROLE r PASSWORD <redacted>")]
    [InlineData("ALTER ROLE r WITH LOGIN = true, PASSWORD = Hunter2! AND SUPERUSER = false", "ALTER ROLE r WITH LOGIN = true, PASSWORD = <redacted> AND SUPERUSER = false")]
    [InlineData("CREATE USER r IDENTIFIED BY 'Hunter2!'", "CREATE USER r IDENTIFIED BY <redacted>")]
    [InlineData("CREATE USER r IDENTIFIED BY Hunter2!", "CREATE USER r IDENTIFIED BY <redacted>")]
    [InlineData("ALTER ROLE r WITH PASSWORD = my Hunter2! AND LOGIN = true", "ALTER ROLE r WITH PASSWORD = <redacted> AND LOGIN = true")]
    [InlineData("ALTER ROLE r WITH PASSWORD = \u201cmy Hunter2!\u201d;", "ALTER ROLE r WITH PASSWORD = <redacted>;")]
    [InlineData("CREATE USER r WITH PASSWORD Hunter2! NOSUPERUSER", "CREATE USER r WITH PASSWORD <redacted> NOSUPERUSER")]
    [InlineData("CREATE ROLE r WITH OPTIONS = {'config': '{\"password\": \"Hunter2!\"}'}", "CREATE ROLE r WITH OPTIONS = {'config': <redacted>}")]
    [InlineData("INSERT INTO users JSON '{\"id\": 1, \"password\": \"Hunter2!\"}'", "INSERT INTO users JSON <redacted>")]
    [InlineData("UPDATE users SET credential = 'Hunter2!' WHERE id = 1", "UPDATE users SET credential = <redacted> WHERE id = 1")]
    // A role may be called password, and a generated one has no value.
    [InlineData("ALTER ROLE password WITH LOGIN = true", "ALTER ROLE password WITH LOGIN = true")]
    [InlineData("CREATE ROLE IF NOT EXISTS password WITH LOGIN = true", "CREATE ROLE IF NOT EXISTS password WITH LOGIN = true")]
    [InlineData("CREATE ROLE r WITH GENERATED PASSWORD AND LOGIN = true", "CREATE ROLE r WITH GENERATED PASSWORD AND LOGIN = true")]
    public void A_password_that_a_CQL_statement_gives_wrongly_is_masked(string cql, string expected)
    {
        Assert.Equal(expected, Redact(new CassandraLanguageService(), cql));
        Assert.Equal(expected != cql, CqlRedaction.MayCarrySecret(cql));
    }

    [Theory]
    [InlineData("ALTER ROLE r WITH PASSWORD = $$Hunter2!$$", "near 'Hunter2!'", "near '***'")]
    [InlineData("ALTER ROLE r WITH PASSWORD = $$Hunter2!$$", "at input '$$Hunter2!$$'", "at input '$$***$$'")]
    [InlineData("ALTER ROLE r WITH PASSWORD = 'Hunter2!'", "near 'Hunter2!'", "near '***'")]
    public void An_error_that_quotes_a_secret_is_masked_too(string cql, string error, string masked)
    {
        var text = new CassandraLanguageService().RedactSecrets(cql).Mask(error);
        Assert.DoesNotContain("Hunter2!", text, StringComparison.Ordinal);
        Assert.Equal(masked.Replace("$$***$$", "***"), text.Replace("$$***$$", "***"));
    }

    /// <summary>A password without quotes is several tokens to the server; its error names the one it stopped at.</summary>
    [Theory]
    [InlineData("ALTER ROLE r WITH PASSWORD = Summer2026-prod", "line 1:29 mismatched input 'Summer2026' (ALTER ROLE r WITH PASSWORD = [Summer2026]-prod)", "line 1:29 mismatched input '***' (ALTER ROLE r WITH PASSWORD = [***]-***)")]
    [InlineData("ALTER ROLE r WITH PASSWORD = -12345678", "mismatched input '-12345678' (... = [-12345678])", "mismatched input '***' (... = [***])")]
    [InlineData("CREATE ROLE r WITH OPTIONS = {'password': Hunter2-x9y8}", "(...{'password': Hunter2[-]x9y8})", "(...{'password': ***[-]***})")]
    [InlineData("SELECT * FROM t\nLOGIN app Hunter2-x9y8 SELECT", "mismatched input 'LOGIN' expecting SELECT (SELECT * FROM t [LOGIN] app Hunter2-x9y8...)", "mismatched input 'LOGIN' expecting SELECT (SELECT * FROM t [LOGIN] app ***...)")]
    // To the server the password holds a comment: that part is as secret as the rest.
    [InlineData("ALTER ROLE r WITH PASSWORD = Hunter2--Xy99z8\nAND LOGIN = true", "(...PASSWORD = [Hunter2]--Xy99z8\nAND...)", "(...PASSWORD = [***]***\nAND...)")]
    [InlineData("ALTER ROLE r WITH PASSWORD = Abc123/*def456*/", "(...PASSWORD = [Abc123]/*def456*/)", "(...PASSWORD = [***]***)")]
    [InlineData("SELECT * FROM t\nLOGIN app Hunter2 --Xy99z8", "(SELECT * FROM t [LOGIN] app [Hunter2] --Xy99z8)", "(SELECT * FROM t [LOGIN] app [***] ***)")]
    // An error that cuts the whole password short: its parts do not take the start away first.
    [InlineData("ALTER ROLE r WITH PASSWORD = Hunter2-x9y8zz", "near '... = Hunter2-x9y'", "near '... = ***'")]
    // A marker's name is no secret: the words it is a part of stay.
    [InlineData("UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (:old, :older)", "cannot hold a threshold older than 5", "cannot hold a threshold older than 5")]
    public void An_error_that_quotes_a_part_of_an_unquoted_password_is_masked(string cql, string error, string masked) =>
        Assert.Equal(masked, new CassandraLanguageService().RedactSecrets(cql).Mask(error));

    /// <summary>The value ends at a blank, inside a bracket it opened: that bracket's end is not the list's.</summary>
    [Fact]
    public void A_bracket_that_closes_behind_a_password_does_not_end_the_list() =>
        Assert.Equal("UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (<redacted> d), <redacted>) AND b = 'y'",
            new CassandraLanguageService().RedactSecrets("UPDATE t SET a = 1 WHERE id = 1 IF m['password'] IN (Pa#s(w d), 'pw2222') AND b = 'y'").Text);

    /// <summary>A statement from the history is masked again when it is run again.</summary>
    [Theory, MemberData(nameof(Cassandra))]
    public void A_masked_CQL_text_stays_as_it_is(string text, string masked)
    {
        // A password typed against the user's name reads as a part of it the second time, and the comment as the password: more is hidden, not less.
        var again = text == "LOGIN app'pw1' -- the test user" ? "LOGIN app<redacted> <redacted>" : masked;
        Assert.Equal(again, new CassandraLanguageService().RedactSecrets(masked).Text);
    }

    /// <summary>
    /// Passwords that hold the start of a longer one, at their own start or inside, some with a quote: that start, cut short by
    /// the quote, must not take a part of them away and leave the rest readable.
    /// </summary>
    [Theory]
    [InlineData("near 'Summer20''26x'", "near '***'")]
    [InlineData("near 'Summer20''26", "near '***")]
    [InlineData("near 'Summer20\"", "near '***\"")]
    [InlineData("near 'Summer2026-lo'", "near '***'")]
    [InlineData("near 'Summer20''2 and more", "near '***''2 and more")]
    [InlineData("near 'MySummer2026'", "near '***'")]
    [InlineData("near 'abcSummer20'def' at 5", "near '***' at 5")]
    [InlineData("near 'MySummer2026-long'", "near '***'")]
    [InlineData("MySummer2026MySummer2026, Summer2026", "******, ***")]
    [InlineData("no secret: Summer 2026", "no secret: Summer 2026")]
    public void Secrets_that_hold_a_part_of_each_other_are_masked_whole(string error, string masked)
    {
        string[] secrets = ["Summer2026-long", "Summer20''26x", "MySummer2026", "abcSummer20'def"];
        Assert.Equal(masked, new Redaction("", secrets).Mask(error));
        Assert.Equal(masked, new Redaction("", secrets.Reverse().ToArray()).Mask(error)); // TiDB joins three lists: no order may matter
    }

    /// <summary>A password that repeats its own start stands at places that overlap, and another one can begin before them: nothing of it stays.</summary>
    [Theory]
    [InlineData("baaaaa", "***", "baa", "aaa")]
    [InlineData("a'aaaa", "***", "a'a", "aaa")]
    [InlineData("aaaaaaaaaa''aaaaaaaaaa", "a******", "aaaaaaaaa''a")] // the second one touches the first
    [InlineData("code 11111, 111", "code ***, ***", "111")]
    public void A_secret_that_overlaps_itself_is_masked_whole(string error, string masked, params string[] secrets) =>
        Assert.Equal(masked, new Redaction("", secrets).Mask(error));

    /// <summary>The reading of '$' literals is shared: PostgreSQL's tags have the same body.</summary>
    [Theory]
    [InlineData("CREATE ROLE r PASSWORD $$Hunter2!$$")]
    [InlineData("CREATE ROLE r PASSWORD $tag$Hunter2!$tag$")]
    public void A_dollar_quoted_password_is_masked_in_postgresqls_errors(string sql) =>
        Assert.DoesNotContain("Hunter2!", new PgLanguageService().RedactSecrets(sql).Mask("syntax error at or near \"Hunter2!\""), StringComparison.Ordinal);

    [Fact]
    public void The_secret_is_also_masked_in_an_error_that_quotes_it()
    {
        var r = new MySqlLanguageService().RedactSecrets("CREATE USER u IDENTIFIED BYY 'Hunter2!'; ALTER USER u IDENTIFIED BY 'Hunter2!'");
        Assert.Equal("You have an error near 'Hunter2!'' at line 1".Replace("Hunter2!", "***"), r.Mask("You have an error near 'Hunter2!'' at line 1"));
    }

    // ---------------------------------------------------------------------------------------------- what every engine shares

    internal static readonly Dictionary<Engine, IDialectService> Languages = new()
    {
        [Engine.Mssql] = new TSqlLanguageService(), [Engine.Pg] = new PgLanguageService(), [Engine.MySql] = new MySqlLanguageService(), [Engine.Sqlite] = new SqliteLanguageService(),
        [Engine.DuckDb] = new DuckDbLanguageService(), [Engine.Oracle] = new Querithm.Intelligence.Oracle.OracleLanguageService(), [Engine.ClickHouse] = new Querithm.Intelligence.ClickHouse.ClickHouseLanguageService(),
        [Engine.TiDb] = new TiDbLanguageService(), [Engine.CockroachDb] = new CockroachDbLanguageService(), [Engine.Cassandra] = new CassandraLanguageService(),
    };

    public static TheoryData<Engine> Engines => [.. Enum.GetValues<Engine>()];

    /// <summary>Phase D8 S10: a value stands far from its name in an INSERT, and a server's own user table is filled that way.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void A_secret_in_an_INSERT_is_masked_by_its_column(Engine engine)
    {
        string Of(string sql) => Redact(Languages[engine], sql);
        Assert.Equal("INSERT INTO users (id, password, name) VALUES (1, <redacted>, 'ann')", Of("INSERT INTO users (id, password, name) VALUES (1, 'Hunter2!', 'ann')"));
        Assert.Equal("INSERT INTO app.users (password, id) VALUES (<redacted>, 1), (<redacted>, 2); SELECT 'x'", Of("INSERT INTO app.users (password, id) VALUES ('Hunter2!', 1), ('Hunter3!', 2); SELECT 'x'"));
        // An expression: what the value is made of. A comma or a bracket inside it does not part the values.
        Assert.Equal("INSERT INTO users (id, password, name) VALUES (f(1, 2), f(<redacted>, 1), 'ann')", Of("INSERT INTO users (id, password, name) VALUES (f(1, 2), f('Hunter2!', 1), 'ann')"));
        Assert.Equal("INSERT INTO users (id, api_key) SELECT 1, <redacted> FROM t WHERE name = 'ann'", Of("INSERT INTO users (id, api_key) SELECT 1, 'Hunter2!' FROM t WHERE name = 'ann'"));
        foreach (var kept in new[] { "INSERT INTO users (id, name) VALUES (1, 'password')", "INSERT INTO users (id, password) VALUES (1, NULL)", "INSERT INTO passwords VALUES (1, 'ann')" })
            Assert.Equal(kept, Of(kept));
        Assert.Equal(["Hunter2!"], Languages[engine].RedactSecrets("INSERT INTO users (id, password) VALUES (1, 'Hunter2!')").Secrets);
    }

    [Fact]
    public void A_secret_in_an_INSERT_is_masked_in_each_engines_own_forms()
    {
        void Is(Engine engine, string expected, string sql) => Assert.Equal(expected, Redact(Languages[engine], sql));
        Is(Engine.Mssql, "INSERT users ([id], [password]) OUTPUT inserted.id VALUES (1, <redacted>)", "INSERT users ([id], [password]) OUTPUT inserted.id VALUES (1, N'Hunter2!')");
        Is(Engine.Pg, "INSERT INTO users AS u (id, \"password\") OVERRIDING SYSTEM VALUE VALUES (1, <redacted>) ON CONFLICT DO NOTHING", "INSERT INTO users AS u (id, \"password\") OVERRIDING SYSTEM VALUE VALUES (1, 'Hunter2!') ON CONFLICT DO NOTHING");
        Is(Engine.MySql, "REPLACE INTO users (id, `password`) VALUE (1, _utf8mb4<redacted>)", "REPLACE INTO users (id, `password`) VALUE (1, _utf8mb4'Hunter2!')");
        Is(Engine.Oracle, "INSERT ALL INTO a (id, password) VALUES (1, <redacted>) INTO b (password) VALUES (<redacted>) SELECT 1 FROM dual", "INSERT ALL INTO a (id, password) VALUES (1, 'Hunter2!') INTO b (password) VALUES ('Hunter3!') SELECT 1 FROM dual");
        Is(Engine.Oracle, "MERGE INTO a USING b ON (a.id = b.id) WHEN NOT MATCHED THEN INSERT (id, password) VALUES (1, <redacted>)", "MERGE INTO a USING b ON (a.id = b.id) WHEN NOT MATCHED THEN INSERT (id, password) VALUES (1, 'Hunter2!')");
        Is(Engine.Cassandra, "BEGIN BATCH INSERT INTO users (id, password) VALUES (1, <redacted>) USING TTL 5; INSERT INTO t (id) VALUES ('a'); APPLY BATCH", "BEGIN BATCH INSERT INTO users (id, password) VALUES (1, $$Hunter2!$$) USING TTL 5; INSERT INTO t (id) VALUES ('a'); APPLY BATCH");
    }

    /// <summary>One list of names for a column, an option and a variable. A bare token or key is a page's or a map's as often, and stays.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void The_usual_names_of_a_secret_are_known(Engine engine)
    {
        foreach (var name in new[] { "password", "userpass", "dbpwd", "db_pwd_old", "pass_hash", "old_pass_1", "pass2", "passcode", "api_key", "apiKey", "access_token", "refresh_token", "session_token", "auth_token", "api_token", "private_key", "access_key", "encryption_key", "signing_key", "ssh_key", "salted_hash", "pwhash", "jwt" })
            Assert.Equal($"UPDATE t SET {name} = <redacted> WHERE id = 1", Redact(Languages[engine], $"UPDATE t SET {name} = 'Hunter2!' WHERE id = 1"));
        foreach (var name in new[] { "passenger", "passed", "bypass", "bypass_rule", "compass", "next_token", "sort_key", "public_key", "monkey", "pass_fail", "pass_type", "pass_status", "boarding_pass" })
            Assert.Equal($"UPDATE t SET {name} = 'x1' WHERE id = 1", Redact(Languages[engine], $"UPDATE t SET {name} = 'x1' WHERE id = 1"));
    }

    [Theory, MemberData(nameof(Engines))]
    public void A_secret_is_masked_in_every_comparison(Engine engine)
    {
        string Of(string where) => Redact(Languages[engine], "SELECT 1 FROM t WHERE " + where);
        foreach (var op in new[] { "=", "!=", "<>", ">=", "<", "LIKE", "NOT LIKE" })
            Assert.Equal($"SELECT 1 FROM t WHERE password {op} <redacted> AND name = 'x'", Of($"password {op} 'Hunter2!' AND name = 'x'"));
        Assert.Equal("SELECT 1 FROM t WHERE password IN (<redacted>, <redacted>) AND name IN ('x')", Of("password IN ('Hunter2!', 'Hunter3!') AND name IN ('x')"));
        Assert.Equal("SELECT 1 FROM t WHERE password NOT IN (<redacted>) AND name IN ('x')", Of("password NOT IN ('Hunter2!') AND name IN ('x')"));
    }

    /// <summary>A JSON document or an address with a password in it, whatever its column is called. A text that only talks of one stays.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void A_literal_that_holds_a_credential_is_masked(Engine engine)
    {
        string Of(string literal) => Redact(Languages[engine], $"UPDATE t SET doc = {literal} WHERE id = 1");
        foreach (var held in new[] { "'{\"id\": 1, \"password\": \"Hunter2!\"}'", "' [{\"api_key\" : \"Hunter2!\"}]'", "'postgres://app:Hunter2!@db/shop'" })
            Assert.Equal("UPDATE t SET doc = <redacted> WHERE id = 1", Of(held));
        foreach (var kept in new[] { "'{\"passenger\": \"ann\"}'", "'{\"field\": \"password\"}'", "'say \"password\": x'", "'https://db/shop?page=2'" })
            Assert.Equal($"UPDATE t SET doc = {kept} WHERE id = 1", Of(kept));
    }

    /// <summary>The value of a list is what it is made of, and a SELECT's list ends where its rows come from. A UNION starts the next one.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void Each_SELECT_that_an_INSERT_reads_is_masked_and_nothing_behind_it(Engine engine)
    {
        string Of(string sql) => Redact(Languages[engine], sql);
        Assert.Equal("INSERT INTO users (id, password) SELECT 1, <redacted> FROM dual UNION ALL SELECT 2, <redacted> FROM dual WHERE name = 'ann'",
            Of("INSERT INTO users (id, password) SELECT 1, 'pw-one' FROM dual UNION ALL SELECT 2, 'pw-two' FROM dual WHERE name = 'ann'"));
        Assert.Equal("INSERT INTO users (id, password) SELECT 1, <redacted> UNION SELECT 2, <redacted>", Of("INSERT INTO users (id, password) SELECT 1, 'pw-one' UNION SELECT 2, 'pw-two'"));
        Assert.Equal("INSERT INTO users (id, password) WITH x AS (SELECT 1, 'ann') SELECT 1, <redacted> FROM x", Of("INSERT INTO users (id, password) WITH x AS (SELECT 1, 'ann') SELECT 1, 'pw-one' FROM x"));
        // No ';' between two statements: T-SQL needs none, and a forgotten one takes no plain value of the next with it.
        Assert.Equal("INSERT INTO users (id, password) SELECT 1, <redacted>\nUPDATE city SET name = 'Paris'", Of("INSERT INTO users (id, password) SELECT 1, 'pw-one'\nUPDATE city SET name = 'Paris'"));
        Assert.Equal("INSERT INTO users (id, password) SELECT 1, <redacted> FROM a\nSELECT 1, 'Paris'", Of("INSERT INTO users (id, password) SELECT 1, 'pw-one' FROM a\nSELECT 1, 'Paris'"));
        // Each SELECT in brackets of its own, and VALUES behind a UNION.
        Assert.Equal("INSERT INTO users (id, password) (SELECT 1, <redacted>) UNION ALL (SELECT 2, <redacted>)", Of("INSERT INTO users (id, password) (SELECT 1, 'pw-one') UNION ALL (SELECT 2, 'pw-two')"));
        Assert.Equal("INSERT INTO users (id, password) SELECT 1, <redacted> FROM dual UNION ALL VALUES (2, <redacted>), (3, <redacted>)",
            Of("INSERT INTO users (id, password) SELECT 1, 'pw-one' FROM dual UNION ALL VALUES (2, 'pw-two'), (3, 'pw-three')"));
        // A bracket behind the table that lists no columns.
        Assert.Equal("INSERT INTO dbo.users WITH (TABLOCK) (id, password) VALUES (1, <redacted>)", Of("INSERT INTO dbo.users WITH (TABLOCK) (id, password) VALUES (1, 'pw-one')"));
        // Rows whose columns are named behind them, and what a query in brackets gives.
        Assert.Equal("MERGE INTO users t USING (VALUES (1, <redacted>), (2, <redacted>)) AS s (id, password) ON t.id = s.id WHEN MATCHED THEN UPDATE SET name = 'ann'",
            Of("MERGE INTO users t USING (VALUES (1, 'pw-one'), (2, 'pw-two')) AS s (id, password) ON t.id = s.id WHEN MATCHED THEN UPDATE SET name = 'ann'"));
        Assert.Equal("INSERT INTO users (id, password) SELECT * FROM (VALUES (1, <redacted>)) v(id, password)", Of("INSERT INTO users (id, password) SELECT * FROM (VALUES (1, 'pw-one')) v(id, password)"));
        Assert.Equal("INSERT INTO users (id, password) VALUES (1, (SELECT MD5(<redacted>) FROM dual WHERE name = 'ann'))", Of("INSERT INTO users (id, password) VALUES (1, (SELECT MD5('pw-one') FROM dual WHERE name = 'ann'))"));
        Assert.Equal("INSERT INTO users (id, password) SELECT 1, (SELECT <redacted>)", Of("INSERT INTO users (id, password) SELECT 1, (SELECT 'pw-one')"));
        Assert.Equal("INSERT INTO users PARTITION (p0) (id, password) VALUES (1, <redacted>)", Of("INSERT INTO users PARTITION (p0) (id, password) VALUES (1, 'pw-one')"));
        // The usual upsert.
        Assert.Equal("MERGE INTO users t USING (SELECT 1 AS id, <redacted> AS password) s ON t.id = s.id WHEN MATCHED THEN UPDATE SET name = 'ann' WHEN NOT MATCHED THEN INSERT (id, password) VALUES (1, <redacted>)",
            Of("MERGE INTO users t USING (SELECT 1 AS id, 'pw-one' AS password) s ON t.id = s.id WHEN MATCHED THEN UPDATE SET name = 'ann' WHEN NOT MATCHED THEN INSERT (id, password) VALUES (1, 'pw-two')"));
    }

    /// <summary>
    /// The history, the monitor and the store's upgrade read texts of any kind: one that ends anywhere, or makes no sense, must not
    /// throw. <c>password = ""</c> at the end did, and the history entry was lost.
    /// </summary>
    [Theory, MemberData(nameof(Engines))]
    public void Any_text_is_read_to_its_end(Engine engine)
    {
        void Read(string text)
        {
            try { Languages[engine].RedactSecrets(text); }
            catch (Exception ex) { Assert.Fail($"{ex.GetType().Name} at {text}"); }
        }
        foreach (var text in new[] { "SELECT * FROM users WHERE password = \"\"", "SELECT 1 FROM t WHERE password <> \"\"", "SELECT 1 FROM t WHERE password = ``", "SELECT 1 FROM t WHERE password = \"", "password", "= password", ". password", "AS password", "'x' AS password" }) Read(text);
        string[] whole =
        [
            "INSERT INTO a.users WITH (TABLOCK) (id, password) OVERRIDING SYSTEM VALUE VALUES (1, 'x' || MD5('y')), (2, _utf8mb4'z');", "INSERT INTO t (id, password) (SELECT 1, ('a')) UNION ALL (SELECT 2, N'b') UNION VALUES (3, 'c')",
            "UPDATE t SET a.b.password = CASE id WHEN 1 THEN 'a' + f('b', (1)) ELSE CASE WHEN password = 'c' THEN g('d') END END + 'e'::text || 'f' WHERE password NOT IN ('g', ('h'))",
            "DECLARE @pwd varbinary(64) = HASHBYTES('SHA2_512', 'x') SET @pwd = 'y'; v_password VARCHAR2(30) := 'z'", "ALTER USER u IDENTIFIED WITH p BY 'x' REPLACE 'y'; SET PASSWORD FOR u = 'z'",
            "SELECT ENCRYPT('a', ENCRYPT('b', 'c')), '{\"password\": \"x\"}', 'cassandra://u:p@h' AS password",
        ];
        foreach (var text in whole) for (var n = 0; n <= text.Length; n++) Read(text[..n]);
        var random = new Random(9);
        string[] parts = ["password", "pwd", ".", "=", "!=", ":=", "::", "(", ")", "[", "]", "{", "}", ",", ";", "'x'", "\"\"", "\"", "``", "'", "CASE", "WHEN", "THEN", "ELSE", "END", "IN", "NOT", "LIKE", "AS", "INSERT", "INTO", "REPLACE", "VALUES", "SELECT", "FROM", "UNION",
            "ALL", "WITH", "PARTITION", "t", "f(", "MD5(", "ENCRYPT(", "||", "+", "&", "1", "@pwd", "DEFAULT", "IDENTIFIED", "BY", "SET", "PASSWORD", "$$", "_utf8mb4", "BINARY", "--", "\n"];
        for (var i = 0; i < 20_000; i++) Read(string.Join(random.Next(4) == 0 ? "" : " ", Enumerable.Range(0, random.Next(1, 14)).Select(_ => parts[random.Next(parts.Length)])));
    }

    /// <summary>A CASE for each user of a bulk update: the 501st password stayed readable.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void Every_result_of_a_long_CASE_is_masked(Engine engine)
    {
        var rows = string.Concat(Enumerable.Range(0, 3_000).Select(i => $" WHEN {i} THEN {(i % 3 == 0 ? $"MD5('pw-{i}')" : i % 3 == 1 ? $"'pw-{i}'" : $"CONCAT('pw-', 'pw-{i}')")}"));
        Assert.DoesNotContain("pw-", Redact(Languages[engine], $"UPDATE users SET password = CASE id{rows} ELSE 'pw-other' END WHERE name = 'ann'"), StringComparison.Ordinal);
        Assert.Equal("UPDATE t SET password = CASE WHEN name = 'ann' THEN <redacted> ELSE CASE WHEN name = 'bob' THEN <redacted> ELSE <redacted> END END, city = 'Paris'",
            Redact(Languages[engine], "UPDATE t SET password = CASE WHEN name = 'ann' THEN 'pw-1' ELSE CASE WHEN name = 'bob' THEN 'pw-2' ELSE 'pw-3' END END, city = 'Paris'"));
        // What is joined to a CASE that is itself a result.
        var plus = engine == Engine.Mssql ? "+" : "||";
        if (engine != Engine.Cassandra) // CQL has no such operator
            foreach (var before in new[] { "", $"'pw-0' {plus} " })
                Assert.DoesNotContain("pw-", Redact(Languages[engine], $"UPDATE t SET password = CASE WHEN a = 1 THEN {before}CASE WHEN b = 1 THEN 'pw-1' ELSE 'pw-2' END {plus} 'pw-3' {plus} 'pw-4' ELSE 'pw-5' END"), StringComparison.Ordinal);
        Assert.DoesNotContain("pw-", Redact(Languages[engine], $"SELECT 1 FROM t WHERE password = f(g({string.Join(", ", Enumerable.Range(0, 3_000).Select(i => $"'pw-{i}'"))}))"), StringComparison.Ordinal);
    }

    /// <summary>What a password is made of: a hash of it, or its parts.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void A_secret_in_an_expression_is_masked(Engine engine)
    {
        string Of(string sql) => Redact(Languages[engine], sql);
        var plus = engine == Engine.Mssql ? "+" : "||";
        Assert.Equal("UPDATE t SET password = MD5(<redacted>), name = 'ann' WHERE id = 1", Of("UPDATE t SET password = MD5('Hunter2!'), name = 'ann' WHERE id = 1"));
        Assert.Equal("UPDATE t SET password = f(1, g(<redacted>)) WHERE name = 'ann'", Of("UPDATE t SET password = f(1, g('Hunter2!')) WHERE name = 'ann'"));
        if (engine != Engine.Cassandra) // CQL has no such operator
            foreach (var gap in new[] { "", " " })
            {
                var text = $"UPDATE t SET password = 'Hunter2!'{gap}{plus}{gap}'Secret9' WHERE name = 'ann'";
                var r = Languages[engine].RedactSecrets(text);
                Assert.Equal($"UPDATE t SET password = <redacted>{gap}{plus} <redacted> WHERE name = 'ann'", r.Text.Replace(plus + "<", plus + " <", StringComparison.Ordinal));
                Assert.Equal("near '***'", r.Mask("near 'Secret9'"));
                Assert.Equal($"INSERT INTO t (id, password) VALUES (1, <redacted>{gap}{plus} <redacted>)", Of($"INSERT INTO t (id, password) VALUES (1, 'Hunter2!'{gap}{plus}{gap}'Secret9')").Replace(plus + "<", plus + " <", StringComparison.Ordinal));
            }
        Assert.Equal("UPDATE t SET password = CONCAT(<redacted>, (SELECT <redacted> FROM u WHERE name = 'ann'))", Of("UPDATE t SET password = CONCAT('Hunter2!', (SELECT 'Secret9' FROM u WHERE name = 'ann'))"));
        Assert.Equal("UPDATE t SET password = (SELECT h FROM (SELECT MD5(<redacted>) AS h) q)", Of("UPDATE t SET password = (SELECT h FROM (SELECT MD5('Hunter2!') AS h) q)"));
        Assert.Equal("SELECT 1 FROM t WHERE password IN (SELECT <redacted>) AND name = 'ann'", Of("SELECT 1 FROM t WHERE password IN (SELECT 'Hunter2!') AND name = 'ann'"));
        Assert.Equal("SELECT 1 FROM t WHERE <redacted> = password AND name = 'ann'", Of("SELECT 1 FROM t WHERE 'Hunter2!' = password AND name = 'ann'"));
        // A value that only decides which password: it is none.
        foreach (var kept in new[] { "UPDATE t SET password = CONCAT(a, (SELECT p FROM u WHERE name = 'ann'))", "SELECT 1 FROM t WHERE password = @pwd AND created = CONVERT(date, '2024-01-01')",
            "UPDATE t SET password = (SELECT p FROM u WHERE name = 'ann')", "UPDATE t SET password = other WHERE name = 'ann'" })
            Assert.Equal(kept, Of(kept));
    }

    [Fact]
    public void A_secret_is_masked_in_the_comparisons_of_one_engine()
    {
        void Is(Engine engine, string expected, string sql) => Assert.Equal(expected, Redact(Languages[engine], sql));
        Is(Engine.MySql, "SELECT 1 FROM t WHERE password = BINARY <redacted>", "SELECT 1 FROM t WHERE password = BINARY 'Hunter2!'");
        Is(Engine.MySql, "SELECT 1 FROM t WHERE password REGEXP <redacted>", "SELECT 1 FROM t WHERE password REGEXP 'Hunter2!'");
        Is(Engine.Pg, "SELECT 1 FROM t WHERE password ~* <redacted>", "SELECT 1 FROM t WHERE password ~* 'Hunter2!'");
        Is(Engine.Mssql, "UPDATE t SET password = HASHBYTES(<redacted>, <redacted>)", "UPDATE t SET password = HASHBYTES('SHA2_256', 'Hunter2!')");
        Is(Engine.Mssql, "DECLARE @pwd varchar(9) = <redacted> SELECT 'ann'", "DECLARE @pwd varchar(9) = 'Hunter2!' SELECT 'ann'");
        foreach (var last in new[] { "id = 5", "name = 'ann'" })
        {
            Is(Engine.Mssql, $"SELECT 1 FROM t WHERE @pwd IN (<redacted>, <redacted>) AND {last}", $"SELECT 1 FROM t WHERE @pwd IN ('Hunter2!', 'Winter1') AND {last}");
            Is(Engine.MySql, $"SELECT 1 FROM t WHERE @pwd NOT IN (<redacted>) AND {last}", $"SELECT 1 FROM t WHERE @pwd NOT IN ('Hunter2!') AND {last}");
            Is(Engine.Oracle, $"SELECT 1 FROM t WHERE :pwd IN (<redacted>) AND {last}", $"SELECT 1 FROM t WHERE :pwd IN ('Hunter2!') AND {last}");
        }
        Is(Engine.Mssql, "DECLARE @pwd varbinary(64) = HASHBYTES(<redacted>, <redacted>) SELECT 'ann'", "DECLARE @pwd varbinary(64) = HASHBYTES('SHA2_512', 'Hunter2!') SELECT 'ann'");
        Is(Engine.Oracle, "DECLARE l_password VARCHAR2(30) := <redacted>; l_name users.name%TYPE := 'ann'; BEGIN NULL; END;", "DECLARE l_password VARCHAR2(30) := 'Hunter2!'; l_name users.name%TYPE := 'ann'; BEGIN NULL; END;");
        Is(Engine.Oracle, "DECLARE l_password users.password%TYPE := <redacted>; BEGIN NULL; END;", "DECLARE l_password users.password%TYPE := 'Hunter2!'; BEGIN NULL; END;");
        foreach (var engine in new[] { Engine.Pg, Engine.CockroachDb, Engine.DuckDb })
            Is(engine, "SELECT 1 FROM t WHERE password = <redacted>::text || <redacted>::character varying(9) AND name = 'ann'", "SELECT 1 FROM t WHERE password = 'Hunter2!'::text || 'Secret9'::character varying(9) AND name = 'ann'");
        Is(Engine.MySql, "CREATE TABLE t (id int, password varchar(30) NOT NULL DEFAULT <redacted>, city varchar(9) DEFAULT 'Paris')", "CREATE TABLE t (id int, password varchar(30) NOT NULL DEFAULT 'Hunter2!', city varchar(9) DEFAULT 'Paris')");
        // A literal's prefix is no word that an apostrophe stands in.
        Is(Engine.Mssql, "UPDATE t SET a = 1 WHERE password = <redacted>N'ann'", "UPDATE t SET a = 1 WHERE password = 'Hunter2!'AND name=N'ann'");
    }

    /// <summary>What stands before the document in a literal, and how its own quotes are written there.</summary>
    [Fact]
    public void A_JSON_document_is_found_in_each_form_of_a_literal()
    {
        void Is(Engine engine, string literal) => Assert.Equal("UPDATE t SET doc = <redacted> WHERE id = 1", Redact(Languages[engine], $"UPDATE t SET doc = {literal} WHERE id = 1"));
        Is(Engine.Mssql, "N'{\"password\": \"Hunter2!\"}'");
        Is(Engine.Pg, "E'{\"password\": \"Hunter2!\"}'");
        Is(Engine.Pg, "E'{\\\"password\\\": \\\"Hunter2!\\\"}'");
        Is(Engine.Pg, "$json${\"password\": \"Hunter2!\"}$json$");
        Is(Engine.CockroachDb, "$json${\"password\": \"Hunter2!\"}$json$");
        Is(Engine.Oracle, "q'[{\"password\": \"Hunter2!\"}]'");
        Is(Engine.Oracle, "nq'!{\"password\": \"Hunter2!\"}!'");
        foreach (var my in new[] { Engine.MySql, Engine.TiDb })
        {
            Is(my, "\"{\\\"password\\\": \\\"Hunter2!\\\"}\"");
            Is(my, "'{\\\"password\\\": \\\"Hunter2!\\\"}'");
            Is(my, "\"{\"\"password\"\": \"\"Hunter2!\"\"}\"");
        }
        Assert.Equal("UPDATE t SET doc = N'{\"passenger\": \"ann\"}' WHERE id = 1", Redact(Languages[Engine.Mssql], "UPDATE t SET doc = N'{\"passenger\": \"ann\"}' WHERE id = 1"));
    }

    /// <summary>The quick check before a text is read as tokens: it must not stop a name that the rules know.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void Every_name_of_a_secret_passes_the_quick_check(Engine engine)
    {
        foreach (var name in new[] { "pw_hash", "pw-hash", "Api Key", "private key", "access.key", "encryption-key", "signing-key", "ssh-key", "ssh key", "api__key", "access token" })
        {
            Assert.True(SecretRedaction.NamesSecret(name, new SecretRules()), name);
            Assert.True(SecretRedaction.MayContainSecrets($"INSERT INTO users (id, \"{name}\") VALUES (1, 'x')", new SecretRules()), name);
        }
        var quoted = engine switch { Engine.Mssql => "[Api Key]", Engine.MySql or Engine.TiDb => "`Api Key`", _ => "\"Api Key\"" };
        Assert.Equal($"INSERT INTO users (id, {quoted}) VALUES (1, <redacted>)", Redact(Languages[engine], $"INSERT INTO users (id, {quoted}) VALUES (1, 'Hunter2!')"));
        Assert.Equal("INSERT INTO users (id, pw_hash) VALUES (1, <redacted>)", Redact(Languages[engine], "INSERT INTO users (id, pw_hash) VALUES (1, 'Hunter2!')"));
    }

    /// <summary>An address whose password holds a character that should have been escaped.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void An_address_with_a_raw_password_is_masked(Engine engine)
    {
        string Of(string literal) => Redact(Languages[engine], $"UPDATE t SET doc = {literal} WHERE id = 1");
        foreach (var held in new[] { "'postgres://app:Hunter/2@db/shop'", "'postgres://app:Hunt?er#2@db/shop'", "'x mysql://app:p@ss@db'" })
            Assert.Equal("UPDATE t SET doc = <redacted> WHERE id = 1", Of(held));
        if (engine is Engine.TiDb or Engine.ClickHouse or Engine.CockroachDb) return; // they mask every address with an '@' in it
        foreach (var kept in new[] { "'https://h:8443/path@x'", "'https://db/shop?mail=a@b'", "'http://a mail: x@y'" })
            Assert.Equal($"UPDATE t SET doc = {kept} WHERE id = 1", Of(kept));
    }

    /// <summary>An apostrophe that was not doubled ends the literal, and the rest of the password stands behind it.</summary>
    [Theory, MemberData(nameof(Engines))]
    public void The_rest_of_a_password_with_a_single_apostrophe_is_masked(Engine engine)
    {
        foreach (var sql in new[] { "UPDATE t SET password = 'it's Hunter2!' WHERE id = 1", "UPDATE t SET password = 'it's Hunter2!", "UPDATE t SET password = 'it's Hunter2!\nWHERE id = 1" })
        {
            var r = Languages[engine].RedactSecrets(sql);
            Assert.StartsWith("UPDATE t SET password = <redacted>", r.Text);
            Assert.DoesNotContain("Hunter2", r.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Hunter2", r.Mask("syntax error near 's Hunter2!'"), StringComparison.Ordinal);
            Assert.DoesNotContain("Hunter2", r.Mask("no viable alternative (UPDATE t SET password = 'it'[s] Hunter2!...)"), StringComparison.Ordinal);
        }
        // A letter that is a literal's prefix elsewhere is a part of the password here.
        foreach (var password in new[] { "rock'n'roll99", "it's b'roll99", "x'e'roll99" })
        {
            var r = Languages[engine].RedactSecrets($"UPDATE t SET password = '{password}'");
            Assert.DoesNotContain("roll99", r.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("roll99", r.Mask("near 'roll99'"), StringComparison.Ordinal);
        }
        // Two of them; and a word that stands against a literal but belongs to the statement: the next value keeps its quotes.
        Assert.DoesNotContain("pw-one", Languages[engine].RedactSecrets("UPDATE t SET password = 'it's Bob's pw-one' WHERE id = 1").Text, StringComparison.Ordinal);
        Assert.EndsWith("'ann'", Languages[engine].RedactSecrets("SELECT 1 FROM t WHERE password = 'Hunter2!'AND name = 'ann'").Text, StringComparison.Ordinal);
    }

    [Theory]
    // Cassandra drops the line break in what it quotes, others turn it into a blank.
    [InlineData("near 'Hunter2Secret'", "near '***'")]
    [InlineData("near 'Hunter2 Secret'", "near '***'")]
    // A token the server cut short, in its brackets or with its dots.
    [InlineData("(... = [\"Hunter2\nSec]...)", "(... = [\"***]...)")]
    [InlineData("(... = Hunter2\nSec...)", "(... = ***...)")]
    [InlineData("= Hunter2\nSec\u2026", "= ***\u2026")]
    public void A_secret_that_the_server_changed_or_cut_is_masked(string error, string masked) =>
        Assert.Equal(masked, new CassandraLanguageService().RedactSecrets("ALTER ROLE r WITH PASSWORD = 'Hunter2\nSecret'").Mask(error));

    // ---------------------------------------------------------------------------------------------- where text is kept

    /// <summary>
    /// A value that was bound is no part of the statement, so the history does not have it; a server's error may quote it, and one
    /// from a server that means harm the password it was given at sign-in.
    /// </summary>
    [Fact]
    public async Task History_keeps_neither_a_bound_value_nor_the_sign_in_password_that_an_error_quotes()
    {
        await using var host = new TestHostWithFake();
        host.Provider.Handler = (_, _) => throw new FakeDbException("Could not decode {\"pw\": \"Hunter2!\"}; signed in with Tr0ub4dor&3.");
        var p = await host.Rpc.ProfileSave(new Profile { Id = "", Name = "s", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        var s = await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "Tr0ub4dor&3" });
        var r = await host.Rpc.QueryExecute(new QueryExecuteParams
        {
            SessionId = s.SessionId, Sql = "SELECT @doc, @n",
            Options = new ExecuteOptions { Parameters = [new QueryParameter { Name = "doc", Value = "{\"pw\": \"Hunter2!\"}" }, new QueryParameter { Name = "n", IsNull = true }] },
        });
        await host.Notifier.WaitDone(r.ExecutionId!);
        var entry = await WaitForHistory(host.Services.History);
        Assert.Equal("SELECT @doc, @n", entry.Sql);
        Assert.Equal("Could not decode ***; signed in with ***.", entry.Error);

        // A bound value that is the start of the password: masked one after the other, the rest of the password stayed.
        host.Provider.Handler = (_, _) => throw new FakeDbException("signed in with Tr0ub4dor&3.");
        r = await host.Rpc.QueryExecute(new QueryExecuteParams { SessionId = s.SessionId, Sql = "SELECT @start", Options = new ExecuteOptions { Parameters = [new QueryParameter { Name = "start", Value = "Tr0ub" }] } });
        await host.Notifier.WaitDone(r.ExecutionId!);
        for (var i = 0; i < 200 && (entry = await WaitForHistory(host.Services.History)).Sql != "SELECT @start"; i++) await Task.Delay(10);
        Assert.Equal(("SELECT @start", "signed in with ***."), (entry.Sql, entry.Error));
    }

    [Fact]
    public async Task History_keeps_the_statement_with_its_password_masked()
    {
        await using var host = new TestHostWithFake();
        host.Provider.Handler = (_, _) => throw new FakeDbException("Incorrect syntax near 'Hunter2!'.");
        var p = await host.Rpc.ProfileSave(new Profile { Id = "", Name = "s", Engine = Engine.Mssql, Host = "h", Auth = AuthKind.Sql, Username = "u" });
        var s = await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "x" });
        var r = await host.Rpc.QueryExecute(new QueryExecuteParams { SessionId = s.SessionId, Sql = "ALTER LOGIN sa WITH PASSWORD = 'Hunter2!'", Options = new ExecuteOptions { ConfirmedDestructive = true } });
        await host.Notifier.WaitDone(r.ExecutionId!);
        var entry = await WaitForHistory(host.Services.History);
        Assert.Equal("ALTER LOGIN sa WITH PASSWORD = <redacted>", entry.Sql);
        Assert.DoesNotContain("Hunter2!", entry.Error ?? "", StringComparison.Ordinal);
        Assert.Empty(host.Services.History.Search(new HistorySearchParams { Text = "Hunter2" }));
    }

    [Fact]
    public async Task History_uses_the_session_engines_own_tokens()
    {
        await using var host = new TestHostWithFake();
        host.Provider.As(Engine.Pg, new PgLanguageService(), transactions: new FakePgTransactions());
        var p = await host.Rpc.ProfileSave(new Profile { Id = "", Name = "s", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Password, Username = "u" });
        var s = await host.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = "x" });
        var r = await host.Rpc.QueryExecute(new QueryExecuteParams { SessionId = s.SessionId, Sql = "ALTER ROLE app PASSWORD 'Hunter2!'", Options = new ExecuteOptions { ConfirmedDestructive = true } });
        await host.Notifier.WaitDone(r.ExecutionId!);
        Assert.Equal("ALTER ROLE app PASSWORD <redacted>", (await WaitForHistory(host.Services.History)).Sql);
    }

    /// <summary>The history row is written right after query.done.</summary>
    static async Task<HistoryEntry> WaitForHistory(HistoryStore history)
    {
        for (var i = 0; i < 200; i++)
        {
            if (history.List(new HistoryListParams { Limit = 1 }).FirstOrDefault() is { } e) return e;
            await Task.Delay(10);
        }
        throw new TimeoutException("no history row");
    }

    [Fact]
    public void The_monitor_text_store_keeps_texts_with_secrets_masked()
    {
        var store = new TextStore { Redact = t => new PgLanguageService().RedactSecrets(t).Text };
        var id = store.Intern("ALTER ROLE other_user PASSWORD 'Hunter2!'");
        Assert.Equal("ALTER ROLE other_user PASSWORD <redacted>", store.TryGet(id));
        // One text that cannot be read must not end the monitor's tick, nor be kept as it came.
        store.Redact = _ => throw new InvalidOperationException("Hunter2!");
        Assert.Equal(TextStore.Unreadable, store.TryGet(store.Intern("ALTER ROLE other_user PASSWORD 'Hunter2!'")));
    }

    // ---------------------------------------------------------------------------------------------- permissions (Unix)

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    static UnixFileMode Mode(string path) => File.GetUnixFileMode(path) & (UnixFileMode)0x1FF;

    [Fact]
    public void Store_and_folder_are_private_and_wider_permissions_are_narrowed_on_start()
    {
        if (OperatingSystem.IsWindows()) return; // the profile folder's ACL keeps other users out
        var root = Directory.CreateTempSubdirectory("qperm-").FullName;
        try
        {
            var dir = Path.Combine(root, "querithm");
            var db = Path.Combine(dir, "store.db");
            new LocalStore(db);
            Assert.Equal(PrivateFiles.FolderMode, Mode(dir));
            Assert.Equal(PrivateFiles.FileMode, Mode(db));
            foreach (var side in new[] { db + "-wal", db + "-shm" })
                if (File.Exists(side)) Assert.Equal(PrivateFiles.FileMode, Mode(side));

            // An older build (or a 022 umask) left them world-readable: the next start narrows them.
            File.SetUnixFileMode(dir, (UnixFileMode)0x1ED); // 0755
            File.SetUnixFileMode(db, (UnixFileMode)0x1A4); // 0644
            File.WriteAllBytes(db + "-wal", []);
            File.SetUnixFileMode(db + "-wal", (UnixFileMode)0x1A4);
            new LocalStore(db);
            Assert.Equal(PrivateFiles.FolderMode, Mode(dir));
            Assert.Equal(PrivateFiles.FileMode, Mode(db));
            Assert.Equal(PrivateFiles.FileMode, Mode(db + "-wal"));
        }
        finally { TestFolder.Delete(root); }
    }

    [Fact]
    public void Logs_are_private()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("qperm-").FullName;
        try
        {
            var logs = Path.Combine(root, "logs");
            using (var provider = new Host.ScrubbingLoggerProvider(logs, Microsoft.Extensions.Logging.LogLevel.Information))
                provider.CreateLogger("t").LogWarning("hello");
            Assert.Equal(PrivateFiles.FolderMode, Mode(logs));
            var file = Assert.Single(Directory.GetFiles(logs));
            Assert.Equal(PrivateFiles.FileMode, Mode(file));
        }
        finally { TestFolder.Delete(root); }
    }
}
