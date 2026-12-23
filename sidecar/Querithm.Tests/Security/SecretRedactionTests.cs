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
    };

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
        { "CREATE TRIGGER a ON shop.login USING 'org.Audit'", "CREATE TRIGGER a ON shop.login USING 'org.Audit'" },
        { "GRANT SELECT ON login TO 'reader'; REVOKE SELECT ON login FROM 'reader'", "GRANT SELECT ON login TO 'reader'; REVOKE SELECT ON login FROM 'reader'" },
        { "UPDATE vault SET \"Secrets\" = \"Secrets\" + ['x'] WHERE id = 1", "UPDATE vault SET \"Secrets\" = \"Secrets\" + ['x'] WHERE id = 1" },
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
    };

    [Theory]
    [MemberData(nameof(Cassandra))]
    public void Cassandra_secrets_are_masked_on_its_tokens(string cql, string expected) => Assert.Equal(expected, Redact(new CassandraLanguageService(), cql));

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
    [InlineData("SELECT * FROM t\nLOGIN app Hunter2-x9y8 SELECT", "mismatched input 'LOGIN' expecting SELECT (SELECT * FROM t [LOGIN] app Hunter2-x9y8...)", "mismatched input 'LOGIN' expecting SELECT (SELECT * FROM t [LOGIN] app ***-***...)")]
    public void An_error_that_quotes_a_part_of_an_unquoted_password_is_masked(string cql, string error, string masked) =>
        Assert.Equal(masked, new CassandraLanguageService().RedactSecrets(cql).Mask(error));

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

    // ---------------------------------------------------------------------------------------------- where text is kept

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
        finally { Directory.Delete(root, true); }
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
        finally { Directory.Delete(root, true); }
    }
}
