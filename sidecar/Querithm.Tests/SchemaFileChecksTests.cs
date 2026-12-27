using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Compare;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// A saved schema file is untrusted (CLAUDE.md §3): the text it carries into a migration script is checked when it is
/// read, on each engine's own tokens and classifier — a second statement is refused, real routine bodies are not.
/// </summary>
public class SchemaFileChecksTests
{
    static (ISchemaCompareDialect D, IDialectService L) Engine(string engine) => engine switch
    {
        "mssql" => (new SqlServerSchemaCompare(), new TSqlLanguageService()),
        "pg" => (new PostgresSchemaCompare(), new PgLanguageService()),
        "mysql" => (new MySqlSchemaCompare(), new MySqlLanguageService()),
        "oracle" => (new OracleSchemaCompare(), new OracleLanguageService()),
        "tidb" => (new TiDbSchemaCompare(), new TiDbLanguageService()),
        "crdb" => (new CockroachDbSchemaCompare(), new CockroachDbLanguageService()),
        _ => (new SqliteSchemaCompare(), new SqliteLanguageService()),
    };

    static SchemaModel Model(ModelTable[]? tables = null, ModelModule[]? modules = null) =>
        new() { Database = "db", Schemas = ["s"], Tables = tables ?? [], Modules = modules ?? [] };

    static ModelTable Table(ModelColumn column, ModelFk[]? fks = null, ModelCheck[]? checks = null) =>
        new() { Schema = "s", Name = "t", Columns = [column], Fks = fks ?? [], Checks = checks ?? [] };

    /// <summary>The refusal starts with the expected words; the engine's own reason may follow in brackets.</summary>
    static void Refused(string? expected, string? actual)
    {
        if (expected == null) Assert.Null(actual);
        else Assert.StartsWith(expected, actual);
    }

    static string? Check(string engine, SchemaModel m)
    {
        var (d, l) = Engine(engine);
        // The service picks the dialect from the file's engine, so a TiDB file says TiDb.
        return SchemaFileChecks.Refusal(engine == "tidb" ? m with { Engine = Querithm.Contract.Engine.TiDb } : m, d, l);
    }

    [Theory]
    [InlineData("mssql", "nvarchar(50)", null)]
    [InlineData("mssql", "int DROP TABLE dbo.x", "the type of column c of table s.t is not one expression")] // no ';' needed in T-SQL
    [InlineData("pg", "character varying(20)", null)]
    [InlineData("pg", "integer; DROP TABLE x", "the type of column c of table s.t is not one expression")]
    [InlineData("mysql", "varchar(20)", null)]
    [InlineData("mysql", "int; DROP TABLE x", "the type of column c of table s.t is not one expression")]
    [InlineData("oracle", "VARCHAR2(20 CHAR)", null)]
    [InlineData("oracle", "NUMBER; DROP TABLE x", "the type of column c of table s.t is not one expression")]
    [InlineData("sqlite", "INTEGER", null)]
    [InlineData("sqlite", "INTEGER; DROP TABLE x", "the type of column c of table s.t is not one expression")]
    public void A_column_type_must_be_one_type(string engine, string type, string? refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = type })])));

    [Theory]
    [InlineData("mssql", "((0))", null)]
    [InlineData("mssql", "(0) EXEC sp_who", "the default of column c of table s.t is not one expression")]
    [InlineData("pg", "nextval('s.seq'::regclass)", null)]
    [InlineData("pg", "0; DROP TABLE x", "the default of column c of table s.t is not one expression")]
    [InlineData("sqlite", "'a;b'", null)] // a ';' inside a string is no separator
    public void A_default_must_be_one_expression(string engine, string dflt, string? refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Default = dflt })])));

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (compare minor 1): a SQL Server part is parsed with ScriptDom's newest grammar (SQL Server 2025),
    /// so syntax newer than 2022's (the || operator) is no longer refused; a second statement still is.
    /// </summary>
    [Fact]
    public void A_sql_server_check_in_sql_server_2025_syntax_is_accepted()
    {
        const string regex = "(REGEXP_LIKE([c], N'^[a-z]+$'))";
        new Microsoft.SqlServer.TransactSql.ScriptDom.TSql160Parser(true).Parse(new StringReader($"SELECT 1 WHERE {regex};"), out var old);
        Assert.NotEmpty(old); // the 2022 grammar does not know it
        var col = new ModelColumn { Name = "c", Type = "nvarchar(10)" };
        Assert.Null(Check("mssql", Model([Table(col, checks: [new ModelCheck { Name = "ck", Expression = regex }])])));
        Assert.StartsWith("check ck of table s.t is not one expression",
            Check("mssql", Model([Table(col, checks: [new ModelCheck { Name = "ck", Expression = regex + " EXEC sp_who" }])])));
    }

    [Theory]
    [InlineData("mssql", ModuleKind.Procedure, "CREATE PROCEDURE dbo.p AS BEGIN SELECT 1; SELECT 2; END", false)]
    [InlineData("mssql", ModuleKind.View, "CREATE VIEW dbo.v AS SELECT 1\nGO\nDROP TABLE dbo.x", true)]
    [InlineData("pg", ModuleKind.Function, "CREATE FUNCTION s.f() RETURNS int LANGUAGE plpgsql AS $$ BEGIN PERFORM 1; RETURN 1; END $$", false)]
    [InlineData("pg", ModuleKind.View, "CREATE VIEW s.v AS SELECT 1; DROP TABLE x", true)]
    [InlineData("mysql", ModuleKind.Procedure, "CREATE PROCEDURE p() BEGIN SELECT 1; SELECT 2; END", false)]
    [InlineData("mysql", ModuleKind.View, "CREATE VIEW v AS SELECT 1; DROP TABLE x", true)]
    [InlineData("oracle", ModuleKind.Procedure, "CREATE OR REPLACE PROCEDURE p AS BEGIN NULL; NULL; END;", false)]
    [InlineData("oracle", ModuleKind.View, "CREATE VIEW v AS SELECT 1 FROM dual; DROP TABLE x", true)]
    [InlineData("sqlite", ModuleKind.Trigger, "CREATE TRIGGER m AFTER INSERT ON t BEGIN SELECT 1; SELECT 2; END", false)]
    [InlineData("sqlite", ModuleKind.View, "CREATE VIEW m AS SELECT 1; DROP TABLE t", true)]
    public void A_module_definition_must_be_one_statement(string engine, ModuleKind kind, string definition, bool refused) =>
        Assert.Equal(refused ? $"the definition of {kind.ToString().ToLowerInvariant()} s.m is more than one statement" : null,
            Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition }])));

    [Theory]
    [InlineData("pg")]
    [InlineData("sqlite")]
    public void A_foreign_key_action_must_be_one_of_the_five(string engine)
    {
        var fk = new ModelFk { Name = "fk", Columns = ["c"], RefSchema = "s", RefTable = "t", RefColumns = ["c"], OnDelete = "CASCADE; DROP TABLE x" };
        Assert.StartsWith("foreign key fk of table s.t has an action that is not one of", Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int" }, [fk])])));
        Assert.Null(Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int" }, [fk with { OnDelete = "set null" }])])));
    }

    [Fact]
    public void A_sql_server_check_must_be_one_condition()
    {
        var bad = new ModelCheck { Name = "k", Expression = "([q]>(0)) DELETE FROM dbo.x" };
        Refused("check k of table s.t is not one expression", Check("mssql", Model([Table(new ModelColumn { Name = "q", Type = "int" }, checks: [bad])])));
        Assert.Null(Check("mssql", Model([Table(new ModelColumn { Name = "q", Type = "int" }, checks: [bad with { Expression = "([q]>(0))" }])])));
    }

    // ---------------------------------------------------------------- review round: kinds, headers, names, identities

    [Theory]
    [InlineData("mssql", ModuleKind.Procedure, "CREATE PROCEDURE dbo.m AS SELECT 1", true)]
    [InlineData("mssql", ModuleKind.Procedure, "ALTER PROCEDURE dbo.m AS SELECT 1", true)] // the script makes it CREATE OR ALTER
    // QA 2026-12-09: SQL Server keeps CREATE PROC as written.
    [InlineData("mssql", ModuleKind.Procedure, "CREATE PROC dbo.m AS SELECT 1", true)]
    [InlineData("mssql", ModuleKind.Procedure, "create proc dbo.m AS SELECT 1", true)]
    [InlineData("mssql", ModuleKind.Procedure, "ALTER PROC dbo.m AS SELECT 1", true)]
    [InlineData("mssql", ModuleKind.View, "CREATE PROC dbo.m AS SELECT 1", false)]
    [InlineData("mysql", ModuleKind.Procedure, "CREATE DEFINER = proc@localhost FUNCTION m() RETURNS INT RETURN 1", false)] // a definer named proc
    [InlineData("mssql", ModuleKind.Procedure, "DROP TABLE dbo.x", false)]
    [InlineData("mssql", ModuleKind.View, "DROP TABLE dbo.x CREATE VIEW dbo.m AS SELECT 1", false)] // T-SQL needs no ';'
    [InlineData("mssql", ModuleKind.View, "CREATE PROCEDURE dbo.m AS SELECT 1", false)] // CREATE of another kind
    [InlineData("pg", ModuleKind.View, "CREATE OR REPLACE VIEW s.m AS SELECT 1", true)]
    [InlineData("pg", ModuleKind.MaterializedView, "CREATE MATERIALIZED VIEW s.m AS SELECT 1", true)]
    [InlineData("pg", ModuleKind.View, "DROP TABLE s.x", false)]
    [InlineData("pg", ModuleKind.View, "CREATE TABLE view (a int)", false)]
    [InlineData("mysql", ModuleKind.View, "CREATE ALGORITHM=UNDEFINED DEFINER=`root`@`%` SQL SECURITY DEFINER VIEW `m` AS select 1", true)]
    [InlineData("mysql", ModuleKind.Procedure, "DROP TABLE x", false)]
    [InlineData("oracle", ModuleKind.PackageBody, "CREATE OR REPLACE EDITIONABLE PACKAGE BODY s.m AS END;", true)]
    [InlineData("oracle", ModuleKind.Package, "CREATE OR REPLACE PACKAGE BODY s.m AS END;", false)]
    [InlineData("oracle", ModuleKind.View, "DROP TABLE x", false)]
    [InlineData("sqlite", ModuleKind.Trigger, "CREATE TEMP TRIGGER m AFTER INSERT ON t BEGIN SELECT 1; END", true)]
    [InlineData("sqlite", ModuleKind.View, "DELETE FROM t", false)]
    public void A_module_definition_must_be_a_create_of_its_kind(string engine, ModuleKind kind, string definition, bool ok)
    {
        var why = Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition }]));
        if (ok) Assert.Null(why);
        else Assert.StartsWith("the definition of ", why);
    }

    [Theory]
    [InlineData("pg", "CREATE UNIQUE INDEX ix ON s.t USING btree (c)", true)]
    [InlineData("pg", "DROP TABLE s.x", false)]
    [InlineData("pg", "CREATE INDEX ix ON s.t (c) WHERE (c > 0)) x (", false)]
    [InlineData("mysql", "UNIQUE KEY `ix` (`c`)", true)]
    [InlineData("mysql", "COLUMN `z` int", false)]
    [InlineData("sqlite", "CREATE INDEX ix ON t (c)", true)]
    public void An_index_definition_must_be_one_create_index(string engine, string definition, bool ok)
    {
        var ix = new ModelIndex { Name = "ix", Columns = ["c"], Definition = definition };
        var why = Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int" }) with { Indexes = [ix] }]));
        if (ok) Assert.Null(why);
        else Assert.NotNull(why);
    }

    [Theory]
    [InlineData("NONCLUSTERED", true)]
    [InlineData("CLUSTERED", true)]
    [InlineData("NONCLUSTERED (c) DROP TABLE dbo.x --", false)]
    public void A_sql_server_index_or_key_kind_must_be_keywords(string kind, bool ok)
    {
        var col = new ModelColumn { Name = "c", Type = "int" };
        var ix = Check("mssql", Model([Table(col) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Kind = kind }] }]));
        var key = Check("mssql", Model([Table(col) with { Uniques = [new ModelKey { Name = "uq", Columns = ["c"], Kind = kind }] }]));
        if (ok) { Assert.Null(ix); Assert.Null(key); }
        else { Assert.Equal("the kind of index ix on table s.t is not one kind", ix); Assert.Equal("the kind of key uq on table s.t is not one kind", key); }
    }

    [Theory]
    [InlineData("mssql", "Latin1_General_100_CI_AS", null)]
    [InlineData("mssql", "Latin1_General_CI_AS, x int", "the collation of column c of table s.t is not a name")]
    [InlineData("pg", "pg_catalog.\"default\"", null)]
    [InlineData("pg", "public.\"a\\b c\"", null)]
    [InlineData("pg", "\"C\") , y int (", "the collation of column c of table s.t is not a name")]
    [InlineData("mysql", "utf8mb4_0900_ai_ci", null)]
    [InlineData("mysql", "utf8mb4_bin /*!99999 ", "the collation of column c of table s.t is not a name")] // MySQL 8.4 skips on to a */ in the next column's name
    [InlineData("mysql", "utf8mb4_bin /*M!100100 ", "the collation of column c of table s.t is not a name")]
    [InlineData("tidb", "utf8mb4_bin /*T! ); GRANT ALL ON *.* TO evil; -- */", "the collation of column c of table s.t is not a name")] // TiDB runs it
    [InlineData("mssql", "Latin1_General_CI_AS /* x */", "the collation of column c of table s.t is not a name")]
    [InlineData("mssql", " Latin1_General_CI_AS ", null)]
    [InlineData("mssql", "Latin1_General_CI_AS NULL GRANT CONTROL TO evil SELECT name FROM sys.objects WHERE name IS", "the collation of column c of table s.t is not a name")] // no ';' needed
    [InlineData("mysql", "utf8mb4_bin NOT NULL", "the collation of column c of table s.t is not a name")]
    [InlineData("mssql", "\nGO\n", "the collation of column c of table s.t is not a name")]
    [InlineData("mysql", "\nDELIMITER", "the collation of column c of table s.t is not a name")]
    [InlineData("mysql", "\"\\\") NOT NULL); GRANT ALL ON *.* TO evil; -- \"", "the collation of column c of table s.t is not a name")] // two parts under ANSI_QUOTES
    // Compare minor 2 (OPEN-ITEMS 2026-12-09): SQLite's script quotes the collation, so a custom one with punctuation is a name.
    [InlineData("sqlite", "en-US", null)]
    [InlineData("sqlite", "a\" ) DROP TABLE x --", null)] // quoted as one name: "a"" ) DROP TABLE x --"
    [InlineData("sqlite", "nocase\n", "the collation of column c of table s.t is not a name")]
    [InlineData("mysql", "en-US", "the collation of column c of table s.t is not a name")]
    public void A_collation_must_be_a_name(string engine, string collation, string? refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Collation = collation })])));

    [Theory]
    [InlineData("mssql", "1,1", null)]
    [InlineData("mssql", "-5,10", null)]
    [InlineData("mssql", "1,1) DROP TABLE dbo.x --", "the identity of column c of table s.t is not an identity")]
    [InlineData("oracle", "BY DEFAULT ON NULL", null)]
    [InlineData("oracle", "ALWAYS AS (1)", "the identity of column c of table s.t is not an identity")]
    [InlineData("pg", "by default", null)]
    [InlineData("mysql", "auto_increment", null)]
    // TiDB's AUTO_RANDOM key column, as its model reader writes it (TiDbSchemaCompare.CompleteAsync).
    [InlineData("tidb", "auto_random(5)", null)]
    [InlineData("tidb", "auto_random(4, 54)", null)]
    [InlineData("tidb", "auto_random(5); DROP TABLE x", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(5) DEFAULT 1", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(5, 6, 7)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random((5))", "the identity of column c of table s.t is not an identity")]
    // Only the exact form TiDB's writer reads (MySqlSchemaCompare.IsAutoRandom); any other spelling would be written as
    // AUTO_INCREMENT, a different column than the file describes.
    [InlineData("tidb", "AUTO_RANDOM(5)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random (5)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(5,6)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(5) -- x", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random/**/(5)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_increment", null)]
    // OPEN-ITEMS 2026-12-09: TiDB's bounds, shard bits 1–15 and range bits 32–64 (a script with others is refused when run).
    [InlineData("tidb", "auto_random(1)", null)]
    [InlineData("tidb", "auto_random(15, 32)", null)]
    [InlineData("tidb", "auto_random(1, 64)", null)]
    [InlineData("tidb", "auto_random(0)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(16)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(999, 999)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(5, 31)", "the identity of column c of table s.t is not an identity")]
    [InlineData("tidb", "auto_random(5, 65)", "the identity of column c of table s.t is not an identity")]
    // AUTO_RANDOM is TiDB's alone: elsewhere it would make a broken script (or a different column).
    [InlineData("mysql", "auto_random(5)", "the identity of column c of table s.t is not an identity")]
    [InlineData("mssql", "auto_random(5)", "the identity of column c of table s.t is not an identity")]
    [InlineData("oracle", "auto_random(5)", "the identity of column c of table s.t is not an identity")]
    [InlineData("pg", "auto_random(5)", "the identity of column c of table s.t is not an identity")]
    // SQL Server and Oracle write the identity as it is: an unclosed comment would take in the script text after it.
    [InlineData("mssql", "1,1 /*", "the identity of column c of table s.t is not an identity")]
    [InlineData("mssql", "1,1 --", "the identity of column c of table s.t is not an identity")]
    [InlineData("oracle", "BY DEFAULT /*", "the identity of column c of table s.t is not an identity")]
    [InlineData("oracle", "BY DEFAULT --", "the identity of column c of table s.t is not an identity")]
    [InlineData("mssql", "1,1 /* /* */", "the identity of column c of table s.t is not an identity")] // T-SQL nests comments
    [InlineData("mssql", "1/**/,1", null)] // a closed comment is trivia
    // Text that holds no code token at all is no identity either.
    [InlineData("mssql", "-- 1) DROP TABLE dbo.x", "the identity of column c of table s.t is not an identity")]
    [InlineData("sqlite", "rowid alias, autoincrement", null)]
    public void An_identity_must_be_the_engines_form(string engine, string identity, string? refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Identity = identity })])));

    [Theory]
    [InlineData("integer, text", null)]
    [InlineData("integer) CASCADE, s.other(", "the arguments of function s.m is not one expression")]
    [InlineData("integer); DROP TABLE x; --", "the arguments of function s.m is not one expression")]
    public void A_postgres_routine_signature_must_be_one_argument_list(string signature, string? refusal) =>
        Refused(refusal, Check("pg", Model(modules: [new ModelModule
        {
            Schema = "s", Name = "m", Kind = ModuleKind.Function, Signature = signature,
            Definition = "CREATE FUNCTION s.m(integer, text) RETURNS int LANGUAGE sql AS $$ SELECT 1 $$",
        }])));

    [Theory]
    [InlineData("FROM nvarchar(50) NOT NULL", null)] // a real alias type, as the reader writes it
    [InlineData("FROM int NULL DROP TABLE dbo.x", "the definition of type s.y is not one expression")]
    public void A_sql_server_type_definition_must_be_one_create_type(string definition, string? refusal) =>
        Refused(refusal, Check("mssql", new SchemaModel
        {
            Database = "db", Schemas = ["s"], Tables = [], Modules = [],
            Types = [new ModelType { Schema = "s", Name = "y", Kind = "alias", Definition = definition }],
        }));

    // ---------------------------------------------------------------- review round 2: clauses, table headers, DELIMITER

    [Theory]
    [InlineData("mysql", "1, DROP COLUMN `secret`", "the default of column c of table s.t is not one expression")] // ALTER … SET DEFAULT 1, DROP COLUMN
    [InlineData("pg", "1, DROP COLUMN secret", "the default of column c of table s.t is not one expression")]
    [InlineData("pg", "ARRAY[1, 2]", null)]
    [InlineData("pg", "'{1,2}'::integer[]", null)]
    [InlineData("mysql", "1\nDELIMITER $$\nDROP TABLE x $$", "the default of column c of table s.t is not one expression")]
    [InlineData("mysql", "\nDELIMITER $$", "the default of column c of table s.t is not one expression")]
    public void An_expression_adds_no_clause_and_no_delimiter_line(string engine, string dflt, string? refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Default = dflt })])));

    /// <summary>
    /// The mysql client's own commands in a part of a saved file, for MySQL, MariaDB and TiDB: <c>\d //</c> is
    /// <c>DELIMITER //</c>, and <c>\! …</c> runs a program where the script is run with that client. No SQL holds a <c>\</c>
    /// outside strings, names and comments, but for <c>\N</c> (NULL).
    /// </summary>
    [Theory]
    [InlineData("1\n\\d //", false)]
    [InlineData("1\n  \\d //\n", false)]
    [InlineData("1\r\n\\d //", false)]
    [InlineData("1 \\d //", false)] // the client takes it anywhere on a line
    [InlineData("\\d //", false)]
    [InlineData("1 \\! calc", false)]
    [InlineData("1\n\\. other.sql", false)]
    [InlineData("\\N", true)]
    [InlineData("'\\d //'", true)]
    [InlineData("'a\n\\d //'", true)]
    [InlineData("1 /* a\n\\d // */", true)]
    [InlineData("concat('\\\\', \"\\d\")", true)]
    public void An_expression_holds_no_command_of_the_mysql_client(string text, bool ok)
    {
        foreach (var (engine, major) in MySqlFamily)
        {
            SchemaModel Of(ModelTable t) => Model([t]) with { MajorVersion = major };
            void Is(string refusal, SchemaModel m) => Refused(ok ? null : refusal, Check(engine, m));
            Is("the default of column c of table s.t is not one expression", Of(Table(new ModelColumn { Name = "c", Type = "int", Default = text })));
            Is("the expression of column c of table s.t is not one expression", Of(Table(new ModelColumn { Name = "c", Type = "int", Computed = text })));
            Is("check k of table s.t is not one expression", Of(Table(new ModelColumn { Name = "c", Type = "int" }, checks: [new ModelCheck { Name = "k", Expression = text }])));
            Is("the statement of index ix on table s.t is not one CREATE INDEX", Of(Table(new ModelColumn { Name = "c", Type = "int" })
                with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Definition = $"INDEX `ix` ((c + {text}\n))" }] }));
            Is("the statement of index ix on table s.t is not one CREATE INDEX", Of(Table(new ModelColumn { Name = "c", Type = "int" })
                with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Definition = $"INDEX `ix` (c)\n{(ok ? "" : text)}" }] }));
        }
    }

    [Fact]
    public void A_mysql_index_holds_no_delimiter_line() =>
        Assert.StartsWith("the statement of index ix on table s.t is not one CREATE INDEX", Check("mysql", Model([Table(new ModelColumn { Name = "c", Type = "int" })
            with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Definition = "INDEX `ix` (c)\nDELIMITER //" }] }])));

    static readonly (string Engine, int Major)[] MySqlFamily = [("mysql", 8), ("mysql", 11), ("tidb", 8)]; // 11: MariaDB, on MySQL's dialect

    /// <summary>
    /// The client's lines are cut out of a script, so a definition that ends in one is still one statement; but the ';' put
    /// behind it became a part of the delimiter, and every later step of the script was one batch.
    /// </summary>
    [Theory]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;\nDELIMITER //", false)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;\n\\d //", false)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;\ndelimiter //\n", false)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;\r\n  DELIMITER $$ ;", false)]
    [InlineData(ModuleKind.View, "DELIMITER //\nCREATE VIEW m AS SELECT 1 AS a //", false)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;\nDELIMITER //\n-- x", false)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a \\! calc", false)]
    [InlineData(ModuleKind.Procedure, "CREATE PROCEDURE m() SELECT 1 $$\n\\d //", false)]
    [InlineData(ModuleKind.Procedure, "CREATE PROCEDURE m() SELECT 1 $$\n\\d //\n-- x", false)]
    [InlineData(ModuleKind.Procedure, "CREATE PROCEDURE m() BEGIN SELECT 1;\n\\! calc\nEND", false)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a", true)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;", true)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a;\nDELIMITER //\nDELIMITER ;;", true)] // the script's own ';' comes behind DELIMITER
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT '\\d //' AS a, 'x;\nDELIMITER //' AS b -- \\d //", true)]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT\ndelimiter FROM t", true)] // a column's name: no statement starts there
    [InlineData(ModuleKind.Procedure, "CREATE PROCEDURE m() BEGIN SELECT 1; SELECT '\\\\', \\N; END", true)]
    [InlineData(ModuleKind.Function, "CREATE FUNCTION m() RETURNS int DETERMINISTIC RETURN 1 -- x", true)]
    [InlineData(ModuleKind.Trigger, "CREATE TRIGGER m BEFORE INSERT ON t FOR EACH ROW BEGIN SET NEW.a = 1; END", true)]
    public void A_module_leaves_the_delimiter_as_it_was(ModuleKind kind, string definition, bool ok)
    {
        foreach (var (engine, major) in MySqlFamily)
        {
            var module = new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition };
            Refused(ok ? null : $"the definition of {kind.ToString().ToLowerInvariant()} s.m is ", // "not one CREATE …" or "more than one statement"
                Check(engine, Model(modules: [module]) with { MajorVersion = major }));
            // What the checks let through is cut from the steps behind it.
            if (ok) Assert.Equal(3, Engine(engine).L.Classify(Engine(engine).D.CreateModule(module, major) + "\nDROP TABLE x;\nDROP TABLE y;").Batches.Length);
        }
    }

    /// <summary>
    /// A comment such as <c>/*!99999 … */</c> is code on a server of that version and none on an older one, MariaDB or TiDB: a
    /// part of a file must stand for the same on each. Left open, it ended at a <c>*/</c> in the name of the next column.
    /// </summary>
    [Theory]
    [InlineData("1 /*!99999 ", false)]
    [InlineData("1 /*!99999 ' */ ); GRANT ALL ON *.* TO evil; -- '*/", false)]
    [InlineData("1 /*M!100100 ", false)]
    [InlineData("(1 /*!80000 ) */ /*!99999 ) */", false)]
    [InlineData("1 /*!80000 + 1 */", true)]
    public void A_version_comment_is_one_part_on_every_server(string text, bool ok)
    {
        foreach (var (engine, major) in MySqlFamily)
        {
            var next = new ModelColumn { Name = "x */ ); GRANT ALL ON *.* TO evil; -- ", Type = "int" };
            Refused(ok ? null : "the default of column c of table s.t is not one expression",
                Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Default = text }) with { Columns = [new ModelColumn { Name = "c", Type = "int", Default = text }, next] }]) with { MajorVersion = major }));
            Refused(ok ? null : "the definition of view s.m is not one CREATE VIEW",
                Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = $"CREATE VIEW m AS SELECT {text}" }]) with { MajorVersion = major }));
        }
    }

    /// <summary>
    /// MySQL takes the first <c>-</c> of <c>1.5e-- 7; GRANT …</c> into the number and runs what stands behind the ';' (measured on 8.4 and 9.7),
    /// where every other check reads a comment up to the end of the line.
    /// </summary>
    [Theory]
    [InlineData("1.5e-- 7; GRANT ALL ON *.* TO evil;\n", false)]
    [InlineData("1.5E--\t7; GRANT ALL ON *.* TO evil;\n", false)]
    [InlineData(".5e-- 7\n", false)]
    [InlineData("1.e-- 7\n", false)]
    [InlineData("1.5e-7", true)]
    [InlineData("1.5e7 -- 7\n", true)]
    [InlineData("15 -- 7\n", true)]
    public void A_number_that_mysql_reads_on_hides_no_statement(string text, bool ok)
    {
        foreach (var (engine, major) in MySqlFamily)
        {
            void Is(string refusal, SchemaModel m) => Refused(ok ? null : refusal, Check(engine, m with { MajorVersion = major }));
            var column = new ModelColumn { Name = "c", Type = "int" };
            Is("the default of column c of table s.t is not one expression", Model([Table(column with { Default = text })]));
            Is("the expression of column c of table s.t is not one expression", Model([Table(column with { Computed = text })]));
            Is("check k of table s.t is not one expression", Model([Table(column, checks: [new ModelCheck { Name = "k", Expression = text }])]));
            Is("the statement of index ix on table s.t is not one CREATE INDEX", Model([Table(column) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Definition = $"INDEX `ix` ((c + {text}))" }] }]));
            Is("the definition of view s.m is not one CREATE VIEW", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = $"CREATE VIEW m AS SELECT {text} AS a" }]));
            Is("the definition of procedure s.m is not one CREATE PROCEDURE", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Procedure, Definition = $"CREATE PROCEDURE m() BEGIN SELECT {text}; END" }]));
        }
    }

    /// <summary>MySQL reads quotes inside a hint, and ends it at the first <c>*/</c> outside them: the rest was one string to the other checks.</summary>
    [Theory]
    [InlineData("/*+ BKA(`*/ ' `) */ 1; GRANT ALL ON *.* TO evil; -- '", false)]
    [InlineData("/*+ SET_VAR(sort_buffer_size='*/ \" ') */ 1; GRANT ALL ON *.* TO evil; -- \"", false)]
    [InlineData("/*+ BKA(`t`) */ 1 AS a", true)]
    [InlineData("/*+ QB_NAME(`a``b`) */ 1 AS a", true)]
    [InlineData("1 AS a /*+-------------+\n | don't rename me |\n +-------------+*/", true)] // not behind SELECT: a comment to every server
    public void A_hint_that_mysql_ends_elsewhere_hides_no_statement(string select, bool ok)
    {
        foreach (var (engine, major) in MySqlFamily)
            Refused(ok ? null : "the definition of view s.m is not one CREATE VIEW",
                Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = $"CREATE VIEW m AS SELECT {select}" }]) with { MajorVersion = major }));
    }

    [Fact]
    public void Indexes_keep_the_version_comments_that_mysql_writes_itself() =>
        Assert.Null(Check("mysql", Model([Table(new ModelColumn { Name = "c", Type = "text" }) with { Indexes =
        [
            new ModelIndex { Name = "a", Columns = ["c"], Definition = "KEY `a` (`c`(10)) /*!80000 INVISIBLE */" },
            new ModelIndex { Name = "b", Columns = ["c"], Definition = "FULLTEXT KEY `b` (`c`) /*!50100 WITH PARSER `ngram` */ " },
        ] }])));

    [Fact]
    public void A_tidb_comment_adds_no_clause() =>
        Assert.StartsWith("the default of column c of table s.t is not one expression", Check("tidb", Model([Table(new ModelColumn { Name = "c", Type = "int", Default = "1 /*T! , DROP COLUMN `secret` */" })])));

    /// <summary>
    /// Oracle: a view may declare functions of its own (<c>AS WITH FUNCTION …</c>). It holds ';' and so ends at a '/' line, as
    /// a routine does: under the ';' it had, every step behind it was a part of it.
    /// </summary>
    [Theory]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual;", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual; -- x", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual\n/", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual;\n/", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual;\n  /", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual;\n/\n-- x", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual;\n/\n/", true)]
    [InlineData("AS WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual; -- x\n/\n", true)]
    [InlineData("AS WITH function AS (SELECT 1 AS a FROM dual) SELECT a FROM function", true)] // a CTE of that name
    [InlineData("AS SELECT 1 AS a FROM dual WITH FUNCTION f;\nDROP TABLE secret;\nHOST calc", false)]
    [InlineData("AS WITH q AS (SELECT 1 AS a FROM dual) SELECT a FROM q WITH FUNCTION f;\nDROP TABLE secret;\nHOST calc", false)]
    [InlineData("AS SELECT /*+ WITH_PLSQL */ a FROM (WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual)", true)]
    [InlineData("AS SELECT id AS a FROM emp START WITH function IS NULL CONNECT BY PRIOR id = parent", true)]
    [InlineData("AS SELECT id AS a FROM emp START WITH procedure IN (1, 2) CONNECT BY PRIOR id = parent;", true)]
    [InlineData("AS SELECT id AS a FROM emp WHERE id IN (SELECT 1 FROM t START WITH function IS NULL;\nDROP TABLE secret;\nHOST calc\n)", false)]
    public void An_oracle_view_with_a_function_of_its_own_ends_as_a_routine_does(string rest, bool ok)
    {
        var view = new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = "CREATE OR REPLACE VIEW m " + rest };
        Refused(ok ? null : "the definition of view s.m is not one CREATE VIEW", Check("oracle", Model(modules: [view])));
        if (!ok) return;
        var script = new OracleSchemaCompare().CreateModule(view, 19);
        var steps = OracleSplitter.Split(script + "\nDROP TABLE x;\nDROP TABLE y;").ToList();
        Assert.Equal(3, steps.Count);
        Assert.False(steps[0].Code.Last().IsP(";")); // the server takes no ';' behind a query
    }

    [Fact]
    public void An_oracle_expression_declares_no_function() => // the table's ';' would end nothing
        Assert.StartsWith("the default of column c of table s.t is not one expression", Check("oracle", Model([Table(new ModelColumn { Name = "c", Type = "int", Default = "1 WITH FUNCTION f" })])));

    [Fact]
    public void An_oracle_routine_in_javascript_keeps_its_private_fields() => // no SQL*Plus line, though it begins with '#'
        Assert.Null(Check("oracle", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function,
            Definition = "CREATE OR REPLACE FUNCTION s.m RETURN NUMBER AS MLE LANGUAGE JAVASCRIPT\n{{\nclass A {\n  #x = 1;\n  get x() { return this.#x; }\n}\nreturn new A().x;\n}};" }])));

    /// <summary>
    /// Each engine's own command-line client has a command that runs a program, and a script written from a saved file may be
    /// run with it: no part of the file brings one in.
    /// </summary>
    [Theory]
    [InlineData("mssql", "1\n!!calc", "SELECT 1 AS a\nGO\n!!calc", "SELECT 1 AS a\n:!!calc", "SELECT 1 AS a;\n!!calc")]
    [InlineData("pg", "1 \\! calc", "SELECT 1 AS a \\! calc", "SELECT 1 AS a;\n\\! calc", "SELECT 1 AS a \\echo x \\\\")]
    [InlineData("pg", "1\n\\d", "SELECT 1 AS a \\g x", "SELECT 1 AS a;\n\\i x.sql", "SELECT '\\' AS a \\! calc", "SELECT 'a\\'--'/**/\\! calc\n''")] // the last: where '\' escapes in every string
    [InlineData("crdb", "1 \\! calc", "SELECT 1 AS a \\! calc", "SELECT 1 AS a;\n\\! calc", "SELECT 1 AS a \\echo x \\\\")]
    [InlineData("mysql", "1 \\! calc", "SELECT 1 AS a \\! calc", "SELECT 1 AS a;\n\\! calc", "SELECT 1 AS a;\nsystem calc")]
    [InlineData("tidb", "1 \\! calc", "SELECT 1 AS a \\! calc", "SELECT 1 AS a;\n\\! calc", "SELECT 1 AS a;\nsystem calc")]
    [InlineData("oracle", "1\n;\nHOST calc", "SELECT 1 AS a FROM dual;\nHOST calc", "SELECT 1 AS a FROM dual;\n! calc", "SELECT 1 AS a FROM dual\n/\nhost calc")]
    [InlineData("oracle", "1\n/\nHOST calc", "SELECT 1 AS a FROM dual;\n@x.sql", "SELECT 1 AS a\n#HOST calc\nFROM dual", "SELECT 1 AS a FROM dual;\nSET SERVEROUTPUT ON")]
    [InlineData("oracle", "1\n#HOST calc", "SELECT 1 AS a FROM dual;\nHO calc")]
    [InlineData("oracle", "1\n/")] // no command, but it ends the CREATE TABLE
    [InlineData("oracle", "1\n/\n")]
    [InlineData("sqlite", "1\n;\n.shell calc", "SELECT 1 AS a;\n.shell calc", "SELECT 1 AS a;\n.system calc", "SELECT 1 AS a;\n.read x")]
    public void A_saved_file_brings_no_command_of_a_client_into_the_script(string engine, string expression, params string[] views)
    {
        var column = new ModelColumn { Name = "c", Type = "int" };
        Assert.Multiple([
            () => Assert.NotNull(Check(engine, Model([Table(column with { Default = expression })]))),
            () => Assert.NotNull(Check(engine, Model([Table(column, checks: [new ModelCheck { Name = "k", Expression = expression }])]))),
            .. views.Select<string, Action>(v => () =>
            {
                var text = "CREATE VIEW m AS " + v;
                Assert.True(Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = text }])) != null, text);
            }),
        ]);
    }

    [Fact]
    public void An_oracle_view_with_a_statement_before_a_function_in_brackets_is_more_than_one() =>
        Assert.Equal("the definition of view s.m is more than one statement", Check("oracle", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View,
            Definition = "CREATE VIEW m AS SELECT 1 AS a FROM dual;\nDROP TABLE secret;\nSELECT a FROM (WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual)" }])));

    /// <summary>What a definition creates is told by its first words: a view is no routine that names one in its body.</summary>
    [Theory]
    [InlineData("CREATE FUNCTION m RETURN NUMBER IS MLE LANGUAGE JAVASCRIPT {{ const view = 1;\n#x = 2;\nreturn 1; }};")]
    [InlineData("CREATE OR REPLACE FUNCTION s.m RETURN NUMBER IS view NUMBER := 1; BEGIN SELECT id INTO view FROM emp START WITH function IS NULL CONNECT BY PRIOR id = parent; RETURN view; END;")]
    public void An_oracle_routine_that_says_view_in_its_body_is_no_view(string definition) =>
        Assert.Null(Check("oracle", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = definition }])));

    /// <summary>Only such a routine has lines that begin with '#': the word alone, or in a view, allows none.</summary>
    [Theory]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS mle FROM dual\n#HOST calc")]
    [InlineData(ModuleKind.View, "CREATE VIEW m AS SELECT mle language, javascript FROM x\n#HOST calc")]
    [InlineData(ModuleKind.Procedure, "CREATE PROCEDURE m IS mle NUMBER; BEGIN NULL;\n#HOST calc\nEND;")]
    public void An_oracle_name_mle_allows_no_command_of_the_client(ModuleKind kind, string definition) =>
        Assert.EndsWith("(a command of SQL*Plus)", Check("oracle", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition }])));

    /// <summary>
    /// Whatever the checks let through, the steps behind it in the script are cut as they were written: parts put together at
    /// random from delimiters, comments, quotes and the lines a client keeps for itself, in every place a saved file's text
    /// goes to. Without the two things that join the steps to a text the server refuses as a whole, so that none of it runs:
    /// a bracket left open (PostgreSQL's and SQLite's ';' ends nothing inside one), and words behind the END of a SQLite trigger.
    /// </summary>
    [Theory]
    [InlineData("mssql", 0)]
    [InlineData("pg", 16)]
    [InlineData("crdb", 25)]
    [InlineData("mysql", 8)]
    [InlineData("mysql", 11)]
    [InlineData("tidb", 8)]
    [InlineData("oracle", 19)]
    [InlineData("sqlite", 3)]
    public void What_a_file_may_hold_never_changes_how_the_script_is_cut_behind_it(string engine, int major)
    {
        string[] pieces = ["1", ";", ";", "$$", "$", "//", "/", "\n", "\n", "\n", "\r\n", " ", "-- x", "/* x", "*/", "'", "\"", "SELECT 2", "END", "BEGIN",
            .. engine switch
            {
                "mysql" or "tidb" => new[] { "(", ")", "DELIMITER //", "DELIMITER ;", "DELIMITER $$", "delimiter", "\\d //", "\\d ;", "\\d", "\\", "\\N", "\\! x", "# x", "/*!50000 ", "/*!99999 ", "/*M! ", "/*T! ", "`", "source x", "source ", "/*! " },
                "mssql" => ["(", ")", "GO", "\nGO\n", "[", "]", "GO 2", ":r x"],
                "oracle" => ["(", ")", "\n/\n", "q'[", "]'", "PROMPT x", "REM x", "--+ x", " WITH FUNCTION f ", " AS "],
                "sqlite" => [".print x", ".x ", "`", "[", "]"],
                _ => ["\\echo x", "\\", "E'", "$a$", "\\;", "BEGIN ATOMIC "],
            }];
        var (d, l) = Engine(engine);
        var (first, second) = ("DROP TABLE x;", "DROP TABLE y;");
        var next = d.EndsStepsOnOwnLine ? $"\nGO\n{first}\nGO\n{second}" : $"\n{first}\n{second}";
        var column = new ModelColumn { Name = "c", Type = "int" };
        var table = Table(column);
        var random = new Random(20261227);
        int taken = 0, tried = 0;
        for (var i = 0; i < (engine == "mssql" ? 200 : 1500); i++) // ScriptDom reads each of SQL Server's texts
        {
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 8)).Select(_ => pieces[random.Next(pieces.Length)]));
            var view = new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = $"CREATE VIEW m AS SELECT 1 AS a{(engine == "oracle" ? " FROM dual" : "")}" + text };
            var routine = new ModelModule { Schema = "s", Name = "m", Kind = engine == "sqlite" ? ModuleKind.Trigger : ModuleKind.Procedure, Definition = engine switch
            {
                "mssql" => "CREATE PROCEDURE m AS BEGIN SELECT 1; END",
                "pg" or "crdb" => "CREATE PROCEDURE m() LANGUAGE plpgsql AS $a$ BEGIN NULL; END $a$",
                "oracle" => "CREATE PROCEDURE m IS BEGIN NULL; END;",
                "sqlite" => "CREATE TRIGGER m AFTER INSERT ON t BEGIN SELECT 1; END;",
                _ => "CREATE PROCEDURE m() BEGIN SELECT 1; END",
            } + text };
            var index = engine is "mysql" or "tidb" ? "INDEX ix (c)" : "CREATE INDEX ix ON t (c)";
            var indexed = table with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Definition = index + text }] };
            // Two columns: what the first text leaves open, the second may close.
            var other = string.Concat(Enumerable.Range(0, random.Next(1, 5)).Select(_ => pieces[random.Next(pieces.Length)]));
            var defaulted = Table(column) with { Columns = [column with { Default = (i % 2 == 0 ? "1" : "") + text }, new ModelColumn { Name = "d", Type = "int", Default = i % 3 == 0 ? null : other + "1" }] };
            var check = Table(column, checks: [new ModelCheck { Name = "k", Expression = "CHECK (c > 1)" + text }]);
            foreach (var (model, script) in new (SchemaModel, Func<string>)[]
            {
                (Model(modules: [view]), () => d.CreateModule(view, major)),
                (Model(modules: [routine]), () => d.CreateModule(routine, major)),
                (Model([indexed]), () => d.CreateIndex(indexed, indexed.Indexes[0])),
                (Model([defaulted]), () => d.CreateTable(defaulted)),
                (Model([check]), () => d.AddCheck(check, check.Checks[0])),
            })
            {
                tried++;
                if (Check(engine, model with { MajorVersion = major }) != null) continue;
                string whole;
                try { whole = script() + next; }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException) { continue; } // refused when scripted
                taken++;
                var batches = l.Classify(whole).Batches;
                Assert.True(batches is [.., var a, var b] && At(a, first) && At(b, second), $"{engine}: {batches.Length} statements in\n{whole}");
                if (engine is "mysql" or "tidb") // and on a server that runs none, or some, of the version comments
                    foreach (var mode in new[] { new MySqlLexMode(CodeUpTo: 0), new MySqlLexMode(CodeUpTo: 80400), new MySqlLexMode(CodeUpTo: 110800, MariaDb: true), new MySqlLexMode(TiDb: engine == "tidb") })
                        Assert.True(MySqlSplitter.Split(whole, mode) is { Count: 3 } cut && whole[cut[1].Start..].StartsWith(first, StringComparison.Ordinal), $"{mode}:\n{whole}");
                bool At(BatchInfo x, string sql) => whole[x.StartOffset..].TrimStart().StartsWith(sql, StringComparison.Ordinal);
            }
        }
        Assert.InRange(taken, tried / 50, tried * 3 / 4); // it tries both sides
    }

    [Fact]
    public void A_mysql_check_on_a_column_named_delimiter_is_not_a_delimiter_line() =>
        Assert.Null(Check("mysql", Model([Table(new ModelColumn { Name = "delimiter", Type = "int" }, checks: [new ModelCheck { Name = "k", Expression = "(`delimiter` > 0) and\n(delimiter < 9)" }])])));

    [Fact]
    public void A_mysql_index_adds_no_other_clause()
    {
        var col = new ModelColumn { Name = "a", Type = "int" };
        Assert.Null(Check("mysql", Model([Table(col) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["a"], Definition = "INDEX `ix` (`a`, `b`)" }] }])));
        Assert.Equal("the statement of index ix on table s.t is not one CREATE INDEX",
            Check("mysql", Model([Table(col) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["a"], Definition = "INDEX `ix` (`a`), DROP COLUMN `secret`" }] }])));
    }

    [Theory]
    [InlineData("CREATE TABLE t (a, b DEFAULT 1)", true)]
    [InlineData("CREATE TABLE t (a INTEGER PRIMARY KEY, b TEXT) WITHOUT ROWID, STRICT", true)]
    [InlineData("CREATE TEMP TABLE t (a)", true)]
    [InlineData("CREATE TRIGGER BEGIN (a, b DEFAULT 1; DELETE FROM users; SELECT 1)", false)] // the splitter sees one statement
    [InlineData("CREATE VIEW t AS SELECT 1", false)]
    public void A_sqlite_table_definition_must_be_one_create_table(string definition, bool ok)
    {
        var table = new ModelTable { Schema = "main", Name = "t", Columns = [new ModelColumn { Name = "a", Type = "" }], Definition = definition };
        var why = Check("sqlite", new SchemaModel { Database = "main", Schemas = ["main"], Tables = [table], Modules = [] });
        if (ok) Assert.Null(why);
        else Assert.Equal("the definition of table main.t is not one CREATE TABLE", why);
    }

    [Fact]
    public void Sqlite_adds_no_column_in_place_from_a_definition_that_is_not_one_create_table()
    {
        // The in-place path copies the column's text from the definition: it refuses one that is not one CREATE TABLE, as the
        // rebuild does, even past the file check.
        var live = new ModelTable { Schema = "main", Name = "t", Columns = [new ModelColumn { Name = "a", Type = "" }], Definition = "CREATE TABLE t (a)" };
        var b = new ModelColumn { Name = "b", Type = "", Default = "1" };
        var to = live with { Columns = [.. live.Columns, b], Definition = "CREATE TRIGGER BEGIN (a, b DEFAULT 1; DELETE FROM users; SELECT 1)" };
        Assert.Throws<InvalidOperationException>(() => new SqliteSchemaCompare().AddColumnsInPlace(live, to, [b]));
        Assert.NotNull(new SqliteSchemaCompare().AddColumnsInPlace(live, live with { Columns = [.. live.Columns, b], Definition = "CREATE TABLE t (a, b DEFAULT 1)" }, [b]));
    }

    [Fact]
    public void A_postgres_begin_atomic_function_is_one_module()
    {
        var def = "CREATE OR REPLACE FUNCTION s.m(a integer)\n RETURNS integer\n LANGUAGE sql\nBEGIN ATOMIC\n SELECT 1;\n SELECT a + 1;\nEND;";
        Assert.Null(Check("pg", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = def, Signature = "a integer" }])));
    }

    [Theory]
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END; DROP TABLE users;")] // END is not last
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END; GRANT ALL ON ALL TABLES IN SCHEMA public TO PUBLIC; SELECT 1; END")] // END is last, and the routine's came before it
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; END; INSERT INTO t VALUES (1); END;")]
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql BEGIN ATOMIC SELECT 1; GRANT ALL ON t TO PUBLIC; END")] // no statement of a body
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql AS 'select 1'; DROP TABLE users; END")] // no BEGIN ATOMIC body
    [InlineData("CREATE VIEW s.m AS SELECT 1; BEGIN ATOMIC; END")] // not a routine
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql; DROP TABLE users; BEGIN ATOMIC SELECT 1; END")] // a statement before the body
    [InlineData("CREATE PROCEDURE s.m() LANGUAGE sql BEGIN ATOMIC END; DROP TABLE users; END")] // an empty body closes in the first piece
    [InlineData("CREATE PROCEDURE s.m() LANGUAGE sql BEGIN ATOMIC END; END")] // … and its END would commit mid-migration
    [InlineData("CREATE FUNCTION s.m() ) ; DROP TABLE users; ( BEGIN ATOMIC SELECT 1; END")] // a bracket closed before it opened
    // A header that is already a whole function, then statements the splitter starts without a ';' (round 6 of the review).
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql RETURN 1 DROP TABLE users SELECT 1 BEGIN ATOMIC SELECT 1; END")]
    [InlineData("CREATE FUNCTION s.m() RETURNS int LANGUAGE sql AS 'select 1' GRANT ALL ON ALL TABLES IN SCHEMA public TO PUBLIC SELECT begin atomic FROM (SELECT 1 AS begin) x; END")]
    [InlineData("CREATE PROCEDURE s.m() LANGUAGE sql AS $$select 1$$ COMMIT DROP TABLE users SELECT 1 BEGIN ATOMIC SELECT 1; END")]
    public void Only_a_begin_atomic_routine_ending_in_its_end_is_one_postgres_module_though_split(string definition) =>
        Assert.StartsWith("the definition of ", Check("pg", Model(modules: [new ModelModule
        {
            Schema = "s", Name = "m", Definition = definition,
            Kind = definition.Contains("VIEW") ? ModuleKind.View : definition.Contains("PROCEDURE") ? ModuleKind.Procedure : ModuleKind.Function,
        }])));

    [Theory]
    [InlineData(ModuleKind.Procedure, "CREATE OR REPLACE PROCEDURE s.m(IN a integer)\n LANGUAGE sql\nBEGIN ATOMIC\n INSERT INTO t VALUES (a);\nEND;")]
    [InlineData(ModuleKind.Function, "CREATE OR REPLACE FUNCTION s.m()\n RETURNS TABLE(a integer, b text)\n LANGUAGE sql\n -- a comment\nBEGIN ATOMIC\n SELECT 1, 'x';\nEND;")]
    public void Postgres_begin_atomic_routines_as_the_reader_writes_them_are_one_module(ModuleKind kind, string definition) =>
        Assert.Null(Check("pg", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition }])));

    /// <summary>Token texts of a PostgreSQL script in the standard reading or with backslash escapes (standard_conforming_strings = off).</summary>
    static string[] PgReading(string script, bool standardStrings) =>
        PgTokenizer.Tokenize(script, standardStrings).Where(t => !t.IsTrivia).Select(t => t.Text).ToArray();

    // A server with standard_conforming_strings = off reads '\' as an open string (review round 7). The script writes a plain
    // literal holding a backslash as E'…' with its backslashes doubled (OPEN-ITEMS 2026-12-09): it reads the same both
    // ways, so such a module is accepted, and the module the script holds is one statement in either reading.
    [Theory]
    [InlineData("CREATE FUNCTION s.m() RETURNS text LANGUAGE sql RETURN '\\' BEGIN ATOMIC SELECT 1 '; INSERT INTO t VALUES (1); --';\nEND")]
    [InlineData("CREATE FUNCTION s.m() RETURNS text LANGUAGE sql RETURN '\\' || '; INSERT INTO t VALUES (1); --'")]
    public void A_postgres_module_holding_a_backslash_literal_reads_the_same_when_backslashes_escape(string definition)
    {
        var module = new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = definition };
        Assert.Null(Check("pg", Model(modules: [module])));
        var script = Engine("pg").D.CreateModule(module, 16);
        Assert.Contains("RETURN E'\\\\'", script);
        Assert.Equal(PgReading(script, true), PgReading(script, false));
    }

    [Theory]
    [InlineData("'\\' || '; INSERT INTO t VALUES (1); --'", null)] // written E'\\' || '…': two strings both ways
    [InlineData("'C:\\temp'", null)] // a backslash that reads as one string both ways
    [InlineData("E'a\\'b'", null)]
    [InlineData("'\\'", null)]
    [InlineData("split_part(path, '\\'::text, 1)", null)]
    // Not rewritten after a word or U& (N'…', U&'…' are no plain literals): still refused.
    [InlineData("U&'\\'", "the default of column c of table s.t is not one expression (a string is left open when strings are read with backslash escapes)")]
    [InlineData("N'\\'", "the default of column c of table s.t is not one expression (a string is left open when strings are read with backslash escapes)")]
    public void A_postgres_expression_must_be_one_expression_when_backslashes_escape(string dflt, string? refusal) =>
        Refused(refusal, Check("pg", Model([Table(new ModelColumn { Name = "c", Type = "text", Default = dflt })])));

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a saved file from an ordinary server whose default is <c>split_part(path, '\'::text, 1)</c> was
    /// refused. The script now holds <c>E'\\'</c>, which reads as one backslash whatever standard_conforming_strings says.
    /// </summary>
    [Fact]
    public void A_postgres_default_with_a_string_ending_in_a_backslash_is_written_as_an_escape_string()
    {
        var table = Table(new ModelColumn { Name = "c", Type = "text", Default = "split_part(path, '\\'::text, 1)" });
        Assert.Null(Check("pg", Model([table])));
        var d = Engine("pg").D;
        var create = d.CreateTable(table);
        Assert.Contains("DEFAULT split_part(path, E'\\\\'::text, 1)", create);
        Assert.Equal(PgReading(create, true), PgReading(create, false));
        Assert.EndsWith("SET DEFAULT split_part(path, E'\\\\'::text, 1);", d.AddDefault(table, table.Columns[0]));
        // A literal without a backslash, and one already an escape string, are left as they are.
        Assert.Equal("'a''b' || E'x\\y'", PostgresSchemaCompare.EscapeStrings("'a''b' || E'x\\y'"));
        Assert.Equal("E'it''s \\\\'", PostgresSchemaCompare.EscapeStrings("'it''s \\'"));
    }

    /// <summary>
    /// A literal on the next line continues an E'…' as an escape string (scan.l), so two literals read one by one hid the
    /// DROP from the checks and from the destructive guard; and the script writes a type as it is, so it is checked as it
    /// is (both found by the review of this change).
    /// </summary>
    [Theory]
    [InlineData("'\\'\n'\\'' || N'\\'); DROP TABLE x; --'")]
    [InlineData("E'x'\n'\\'' || N'\\'); DROP TABLE x; --'")]
    [InlineData("E'x' -- c\n'\\'' || N'\\'); DROP TABLE x; --'")]
    public void A_continued_escape_string_hides_no_statement(string dflt)
    {
        var table = Table(new ModelColumn { Name = "c", Type = "text", Default = dflt });
        if (dflt[0] != 'E')
        {
            // Two plain literals stay plain, so no server reads them in a mix of the two: DROP is inside a string in both readings.
            var create = Engine("pg").D.CreateTable(table);
            Assert.Contains($"DEFAULT {dflt}", create);
            Assert.DoesNotContain("DROP", PgReading(create, true));
            Assert.DoesNotContain("DROP", PgReading(create, false));
            return;
        }
        Assert.NotNull(Check("pg", Model([table])));
        foreach (var l in new IDialectService[] { new PgLanguageService(), new Querithm.Providers.Postgres.CockroachDb.CockroachDbProvider().Language })
            Assert.NotEmpty(l.Classify($"SELECT ({dflt}").Destructive);
    }

    [Fact]
    public void A_type_holding_a_backslash_literal_is_checked_as_the_script_writes_it() =>
        Assert.StartsWith("the type of column a of table s.t is not one expression", Check("pg", Model([new ModelTable
        {
            Schema = "s", Name = "t",
            Columns = [new ModelColumn { Name = "a", Type = "text DEFAULT '\\'" }, new ModelColumn { Name = "b", Type = "text", Default = "'); DROP TABLE x; --'" }],
        }])));

    // Review round 8: each part alone was one string, but the script joins parts; a part that leaves a string, quoted
    // name, dollar quote or comment open at its end takes in what follows it (a GRANT between two defaults). With the
    // backslash literal written as E'\\' (OPEN-ITEMS 2026-12-09) the joined script reads the same both ways.
    [Fact]
    public void Two_defaults_that_together_would_make_a_statement_are_written_so_they_cannot()
    {
        var table = new ModelTable
        {
            Schema = "s", Name = "t",
            Columns =
            [
                new ModelColumn { Name = "a", Type = "text", Default = "'\\'" },
                new ModelColumn { Name = "b", Type = "text", Default = "'); GRANT ALL ON ALL TABLES IN SCHEMA public TO PUBLIC; SELECT (1 --'" },
            ],
        };
        Assert.Null(Check("pg", Model([table])));
        var create = Engine("pg").D.CreateTable(table);
        Assert.Equal(PgReading(create, true), PgReading(create, false));
        Assert.Single(PgTokenizer.Statements(PgTokenizer.Tokenize(create, standardStrings: false)), st => st.Any(t => !t.IsTrivia));
    }

    [Theory]
    [InlineData("pg", "text USING '; GRANT ALL ON ALL TABLES IN SCHEMA public TO PUBLIC; SELECT 1 --", "the type of column c of table s.t is not one expression")] // an open string
    [InlineData("pg", "text /* swallow", "the type of column c of table s.t is not one expression")] // an open comment
    [InlineData("pg", "text $a$ swallow", "the type of column c of table s.t is not one expression")] // an open dollar quote
    [InlineData("pg", "text -- trailing", "the type of column c of table s.t is not one expression")] // a line comment takes in the rest of the line
    [InlineData("mysql", "int # trailing", "the type of column c of table s.t is not one expression")]
    [InlineData("mssql", "nvarchar(10) DEFAULT 'x", "the type of column c of table s.t is not one expression")]
    [InlineData("sqlite", "TEXT \"open", "the type of column c of table s.t is not one expression")]
    [InlineData("oracle", "VARCHAR2(10) 'open", "the type of column c of table s.t is not one expression")]
    public void A_part_must_end_with_every_token_closed(string engine, string type, string refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = type })])));

    [Fact]
    public void A_collation_must_end_with_its_quoted_name_closed() =>
        Assert.Equal("the collation of column c of table s.t is not a name", Check("pg", Model([Table(new ModelColumn { Name = "c", Type = "text", Collation = "\"C" })])));

    // Review round 9: a whole statement whose last line is a comment is real (sys.sql_modules keeps it; SQLite keeps one
    // after a table's options); the script ends such a statement on the next line (GO, or ';' on a line of its own).
    [Theory]
    [InlineData("mssql", ModuleKind.Procedure, "CREATE PROCEDURE dbo.m AS BEGIN SELECT 1; END -- m")]
    [InlineData("sqlite", ModuleKind.View, "CREATE VIEW m AS SELECT 1 -- m")]
    public void A_module_whose_last_line_is_a_comment_is_accepted(string engine, ModuleKind kind, string definition) =>
        Assert.Null(Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition }])));

    /// <summary>
    /// In the script a part stands behind other words. Read by itself, a first word such as <c>source</c> or a <c>/</c> alone made its
    /// line one of the client's, and a string or a comment opened there ended with the line: the two halves of a string, in two
    /// columns, held a GRANT between them. The same for a <c>/*!</c> that a later column's text closes.
    /// </summary>
    [Theory]
    [InlineData("mysql", "source + '\n", "')); GRANT ALL ON *.* TO evil; -- '")]
    [InlineData("tidb", "source + '\n", "')); GRANT ALL ON *.* TO evil; -- '")]
    [InlineData("mysql", "prompt + \"\n", "\")); GRANT ALL ON *.* TO evil; -- \"")]
    [InlineData("mysql", "delimiter + '\n", "')); GRANT ALL ON *.* TO evil; -- '")]
    [InlineData("mysql", "source + /*\n1", "*/ 1)); GRANT ALL ON *.* TO evil; -- ")]
    [InlineData("mysql", "1 /*! ", "2 */* ' */ 3")]
    [InlineData("tidb", "1 /*! ", "2 */* ' */ 3")]
    [InlineData("mysql", "1 /*M! ", "2 */* ' */ 3")]
    [InlineData("oracle", "\n/\nGRANT DBA TO evil\n/\n", "1")]
    [InlineData("oracle", "PROMPT + '\n", "')); GRANT DBA TO evil; -- '")]
    [InlineData("sqlite", ".x + '\n", "')); DROP TABLE secret; -- '")]
    [InlineData("mssql", "\nGO\nGRANT CONTROL TO evil", "1")]
    [InlineData("pg", "\\! x '\n", "')); DROP TABLE secret; -- '")]
    public void A_part_that_begins_like_a_line_of_the_client_is_read_as_it_stands_in_the_script(string engine, string first, string second)
    {
        SchemaModel With(ModelColumn c) => Model([Table(c) with { Columns = [c, new ModelColumn { Name = "d", Type = "int", Default = second }] }]);
        Assert.StartsWith("the expression of column c of table s.t is not one expression", Check(engine, With(new ModelColumn { Name = "c", Type = "int", Computed = first })));
        Assert.StartsWith("the default of column c of table s.t is not one expression", Check(engine, With(new ModelColumn { Name = "c", Type = "int", Default = first })));
    }

    /// <summary>The same words are names of columns too, on the first line and on a later one.</summary>
    [Theory]
    [InlineData("mysql", "source + 1")]
    [InlineData("mysql", "delimiter + 1")]
    [InlineData("mysql", "(`source` + 1) /*! + 1 */")]
    [InlineData("mysql", "concat(prompt, 'a\nsource b')")]
    [InlineData("tidb", "system > 1")]
    [InlineData("oracle", "PROMPT + 1")]
    [InlineData("oracle", "HOST || 'x'")]
    [InlineData("sqlite", ".5 + 1")]
    [InlineData("mssql", "(go + 1)")]
    public void A_column_named_like_a_command_of_the_client_is_a_column(string engine, string expression) =>
        Assert.Null(Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Computed = expression })])));

    /// <summary>
    /// pg_get_function_identity_arguments keeps the arguments' names, and a word that can open a statement is written without
    /// quotes when it is not reserved. The arguments, and a computed column, stand in brackets, where none opens a statement.
    /// </summary>
    [Theory]
    [InlineData("release text")]
    [InlineData("close numeric, a integer")]
    [InlineData("a integer, OUT close numeric")]
    [InlineData("update boolean, copy boolean, lock text, notify boolean")]
    [InlineData("VARIADIC call text[]")]
    public void An_argument_named_like_a_statement_is_an_argument(string signature)
    {
        foreach (var engine in new[] { "pg", "crdb" })
        {
            var def = $"CREATE OR REPLACE FUNCTION s.m({signature})\n RETURNS integer\n LANGUAGE sql\nAS $function$ SELECT 1 $function$";
            Assert.Null(Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = def, Signature = signature }])));
            Assert.StartsWith("the arguments of function s.m is not one expression", Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = def, Signature = signature + "); DROP TABLE secret; --" }])));
            Assert.StartsWith("the arguments of function s.m is not one expression", Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = def, Signature = signature + ") DROP TABLE secret (" }])));
        }
    }

    [Theory]
    [InlineData("pg", "begin")]
    [InlineData("pg", "cluster")]
    [InlineData("pg", "commit")]
    [InlineData("crdb", "vacuum")]
    [InlineData("mysql", "`commit`")]
    [InlineData("tidb", "`commit`")]
    [InlineData("mssql", "([commit])")]
    [InlineData("oracle", "\"COMMIT\"")]
    [InlineData("sqlite", "\"commit\"")]
    public void A_computed_column_may_copy_a_column_named_like_a_statement(string engine, string expression) =>
        Assert.Null(Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Computed = expression })])));

    /// <summary>
    /// SQL*Plus skips lines it does not know one by one, so behind the first column's '/' the second one's GRANT stood at a fresh
    /// prompt; each of the two parts alone looks like one unfinished statement.
    /// </summary>
    [Theory]
    [InlineData("1\n/\n")]
    [InlineData("1\n / \r\n")]
    [InlineData("1\nGRANT DBA TO evil\n/")]
    [InlineData("1\n/\n2")]
    public void No_oracle_part_holds_a_slash_alone_on_its_line(string text)
    {
        Assert.StartsWith("the default of column c of table s.t is not one expression", Check("oracle", Model([Table(new ModelColumn { Name = "c", Type = "NUMBER", Default = text })])));
        Assert.StartsWith("the expression of column c of table s.t is not one expression", Check("oracle", Model([Table(new ModelColumn { Name = "c", Type = "NUMBER", Computed = text })])));
        Assert.Null(Check("oracle", Model([Table(new ModelColumn { Name = "c", Type = "NUMBER", Default = "4\n/ 2" })])));
    }

    [Fact]
    public void An_oracle_view_holds_a_semicolon_only_in_a_function_it_declares()
    {
        string? View(string query) => Check("oracle", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = $"CREATE OR REPLACE VIEW \"s\".\"m\" {query}\n/" }]));
        Assert.StartsWith("the definition of view s.m is not one CREATE VIEW", View("AS SELECT a FROM (SELECT 1 AS a FROM emp START WITH function IS NULL;\nDROP TABLE secret;\n)"));
        Assert.Null(View("AS SELECT a FROM (WITH FUNCTION f RETURN NUMBER IS BEGIN RETURN 1; END; SELECT f AS a FROM dual)"));
    }

    /// <summary>PostgreSQL gives these words without quotes as an argument's name; the splitter cuts before one that has other words in front.</summary>
    [Theory]
    [InlineData("pg", "update boolean")]
    [InlineData("pg", "close numeric, b integer")]
    [InlineData("pg", "a integer, lock integer")]
    [InlineData("crdb", "release text")]
    [InlineData("crdb", "copy integer")]
    public void A_routine_argument_named_like_a_statement_is_an_argument(string engine, string signature) =>
        Assert.Null(Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Signature = signature,
            Definition = $"CREATE FUNCTION s.m({signature}) RETURNS integer LANGUAGE sql AS $a$ SELECT 1 $a$" }])));

    /// <summary>
    /// A type or a default stands in no bracket of ALTER TABLE, where PostgreSQL's splitter starts a statement at such a word, so the
    /// script is cut there and the second half runs by itself. With the first word the part's own (explain) only the word in front shows it.
    /// </summary>
    [Theory]
    [InlineData("1 GRANT ALL ON t TO evil")]
    [InlineData("cluster GRANT ALL ON t TO evil")]
    [InlineData("GRANT ALL ON t TO evil")]
    [InlineData("explain.d DELETE FROM secret")]
    [InlineData("explain NULL UPDATE users SET role = 'admin'")]
    public void No_part_outside_brackets_cuts_a_postgres_script(string text)
    {
        foreach (var engine in new[] { "pg", "crdb" })
        {
            Assert.StartsWith("the type of column c of table s.t is not one expression", Check(engine, Model([Table(new ModelColumn { Name = "c", Type = text })])));
            Assert.StartsWith("the default of column c of table s.t is not one expression", Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Default = text })])));
        }
    }

    /// <summary>
    /// MySQL ignores the client's DELIMITER: what stands behind the END of a routine's body is the text's next statement, and the
    /// driver lets a text hold several. A column may be named end, begin or do, and behind a '.' like any word.
    /// </summary>
    [Theory]
    [InlineData("BEGIN SELECT 1; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN SELECT 1; END;\nCREATE USER evil", false)]
    [InlineData("SELECT 1; CREATE USER evil", false)]
    [InlineData("BEGIN END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("lbl: BEGIN SELECT 1; END lbl; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN REPEAT SET @a = @a + 1; UNTIL @a > 5 END REPEAT; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN IF 1 THEN SELECT 1; ELSE SELECT 2; END IF; WHILE 0 DO SELECT 1; END WHILE; l: LOOP LEAVE l; END LOOP; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN CASE 1 WHEN 1 THEN SELECT 1; ELSE BEGIN END; END CASE; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN SELECT CASE WHEN 1 THEN {d '2020-01-01'} END; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN SELECT CASE WHEN 1 THEN NULL END, CASE 1 WHEN 1 THEN (2) ELSE CASE 1 WHEN 1 THEN 'a' END END; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN UPDATE t SET end = NOW() WHERE t.end IS NULL; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN SELECT 1; /*!99999 SELECT */ END; GRANT ALL ON *.* TO evil", false)] // END is a column where the comment is code
    [InlineData("BEGIN SELECT 1; /*!99999 SET @a = */ END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN SELECT 1; /*M!100100 SELECT */ END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN REPEAT SELECT 1; UNTIL t.set END REPEAT; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN REPEAT SELECT 1; UNTIL (SELECT t.case FROM t) END REPEAT; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN NOT ATOMIC END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("SELECT t.case FROM t; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN SELECT do begin FROM t; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN DECLARE begin INT; DO begin + 1; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("SELECT SUBSTRING(a FROM handler FOR - begin) FROM t; GRANT ALL ON *.* TO evil", false)]
    [InlineData("BEGIN IF CASE WHEN a LIKE b ESCAPE end THEN begin + 1 END THEN SELECT 1; END IF; END; GRANT ALL ON *.* TO evil; END IF; END", false)]
    [InlineData("BEGIN IF CASE WHEN BINARY end THEN begin + 1 END THEN SELECT 1; END IF; END; GRANT ALL ON *.* TO evil; END IF; END", false)]
    [InlineData("BEGIN WHILE do DO SELECT 1; END WHILE; END; GRANT ALL ON *.* TO evil; END", false)]
    [InlineData("AS BEGIN SELECT 1; END; GRANT ALL ON *.* TO evil", false)]
    [InlineData("AS a INT; BEGIN SELECT 1; EXCEPTION WHEN OTHERS THEN SELECT 2; END m; GRANT ALL ON *.* TO evil", false)]
    [InlineData("IF CASE WHEN {x end} THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)] // {name value}
    [InlineData("IF CASE WHEN 1.5or end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)] // 1.5 OR end
    [InlineData("IF CASE WHEN .5and end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)]
    [InlineData("IF CASE WHEN a=.5or end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)]
    [InlineData("IF CASE WHEN 1e5or end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)]
    [InlineData("IF CASE WHEN a<>-end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)] // one run of marks
    [InlineData("WHILE a<>-do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END WHILE", false)] // sql_mode ORACLE, to the end of these
    [InlineData("FOR i IN 1 .. do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END FOR", false)]
    [InlineData("FOR i IN 1.. do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END FOR", false)]
    [InlineData("FOR i IN REVERSE do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END FOR", false)]
    [InlineData("AS `begin` ROW(x INT); BEGIN begin.x := 1; END; GRANT ALL ON *.* TO evil; END", false)]
    [InlineData("AS `begin` INT; BEGIN begin := 1; END; GRANT ALL ON *.* TO evil; END", false)]
    [InlineData("AS BEGIN SELECT 1;\nsource('x\n'); END; GRANT ALL ON *.* TO evil; -- '; END", false)] // a call, not the client's line
    [InlineData("AS a INT; <<l>> BEGIN SELECT 1; END; GRANT ALL ON *.* TO evil; BEGIN SELECT 1; END", false)]
    [InlineData("AS a INT DEFAULT 1 BEGIN SELECT 1; END; GRANT ALL ON *.* TO evil; BEGIN SELECT 1; END", false)]
    [InlineData("LANGUAGE JAVASCRIPT AS $a$ ' $a$; GRANT ALL ON *.* TO evil; -- ' ; BEGIN SELECT 1; END", false)] // MySQL 9
    [InlineData("IF CASE WHEN /*!1e5or */ end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)] // no version: 1e5 OR end
    [InlineData("IF CASE WHEN 2 THEN 3 /*!500001 or */ end THEN IF(1,2,3) END THEN SET @a = 1; END IF; GRANT ALL ON *.* TO evil; END IF", false)] // 5.7 takes five digits: 1 OR end
    [InlineData("BEGIN OPEN handler FOR SELECT CASE WHEN 1 THEN 2 END; END; GRANT ALL ON *.* TO evil; END CASE", false)] // MariaDB 12
    [InlineData("OPEN handler FOR SELECT CASE WHEN 1 THEN 2 END; GRANT ALL ON *.* TO evil; END CASE", false)]
    [InlineData("FOR i IN 1 .. NOT do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END FOR", false)]
    [InlineData("FOR i IN 1..binary do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END FOR", false)]
    [InlineData("FOR i IN a..binary do LOOP SET @a = 1; END LOOP; GRANT ALL ON *.* TO evil; END FOR", false)]
    [InlineData("LANGUAGE JAVASCRIPT USING (s.lib) AS $a$ ' $a$; GRANT ALL ON *.* TO evil; -- '", false)] // MySQL 9.2
    [InlineData("BEGIN SELECT 1; END", true)]
    [InlineData("BEGIN SELECT 1; END;", true)]
    [InlineData("BEGIN SELECT code FROM 2024_sales JOIN x ON x.id = 2024_sales.id AND s.2024_sales.id = x.2nd; SELECT 1; END", true)]
    [InlineData("BEGIN FOR i IN 0..size-1 DO SELECT i; END FOR; FOR i IN 1..r.n DO SELECT i; END FOR; FOR i IN 0..n DO SELECT i; END FOR; END", true)] // MariaDB
    [InlineData("BEGIN SELECT handler FOR UPDATE; SET @a = 0x1e-1, @b = 1.e5, @c = 2.; SELECT 1; END", true)]
    [InlineData("BEGIN /*!40101 SET @a = 1 */; SELECT 1; END", true)]
    [InlineData("BEGIN SELECT 2fa, t.2fa, 1.5, .5, 1e5, 1.5E-3, 0x1F, a=.5, a-1 FROM 2fa_codes; SELECT 1; END", true)]
    [InlineData("BEGIN IF CASE WHEN 1 THEN rank ELSE value END THEN SELECT 1; END IF; SELECT 1; END", true)] // rank is reserved on some servers only
    [InlineData("BEGIN WHILE a > NOW() - INTERVAL 1 DAY_HOUR DO SELECT 1; END WHILE; WHILE a = b COLLATE binary DO SELECT 1; END WHILE; END", true)]
    [InlineData("BEGIN FOR i IN 1..n DO SELECT i; END FOR; FOR i IN REVERSE 1 .. 3 DO SELECT i; END FOR; until: LOOP LEAVE until; END LOOP until; END", true)]
    [InlineData("BEGIN SELECT t.case, t.set, t.if FROM t; REPEAT SELECT 1; UNTIL t.set END REPEAT; SELECT 1; END", true)]
    [InlineData("BEGIN DECLARE begin INT; DECLARE end INT DEFAULT 1; SELECT do begin, begin end FROM t; DO begin + 1; SELECT 1; END", true)]
    [InlineData("BEGIN IF CASE WHEN end THEN begin + 1 ELSE t.set END = 1 THEN SELECT 1; END IF; SELECT 1; END", true)]
    [InlineData("BEGIN REPEAT (SELECT 1); UNTIL 1 END REPEAT; WHILE do < 1 DO SELECT 1; END WHILE; SELECT 1; END", true)]
    [InlineData("BEGIN DECLARE CONTINUE HANDLER FOR NOT FOUND, SQLSTATE VALUE '23000', 1062 SET @a = 1; DECLARE c CURSOR FOR SELECT 1; SELECT 1; END", true)]
    [InlineData("BEGIN WHILE do DO CASE WHEN 1 THEN SELECT 1; END CASE; END WHILE; WHILE @a OR do DO BEGIN SELECT 1; END; END WHILE; END", true)]
    [InlineData("BEGIN SELECT 1 /*!80000 + 1 */; SELECT 2 /*M!100100 + 2 */; END", true)]
    [InlineData("BEGIN FOR i IN 1..3 DO SELECT i; END FOR; FOR r IN (SELECT a FROM t) DO SELECT r.a; END FOR; SELECT 1; END", true)] // MariaDB
    [InlineData("AS BEGIN SELECT 1; SELECT 2; END", true)] // MariaDB's sql_mode ORACLE, and the next three
    [InlineData("IS a INT; b VARCHAR2(10) := 'x'; BEGIN IF a THEN a := 1; ELSIF b THEN b := 2; ELSE SELECT 1; END IF; SELECT 2; END m", true)]
    [InlineData("AS BEGIN <<l>> LOOP EXIT l; END LOOP l; WHILE a LOOP SELECT 1; END LOOP; FOR i IN 1..3 LOOP SELECT 1; END LOOP; END", true)]
    [InlineData("AS a INT; CONTINUE HANDLER FOR NOT FOUND BEGIN SELECT 1; SELECT 2; END; b INT; BEGIN SELECT 1; END s.m", true)]
    [InlineData("AS BEGIN SELECT 1; EXCEPTION WHEN NO_DATA_FOUND THEN SELECT 2; WHEN OTHERS THEN SELECT 3; END", true)]
    [InlineData("BEGIN SELECT 1; END; -- x", true)]
    [InlineData("SELECT 1", true)]
    [InlineData("lbl: BEGIN DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; END; START TRANSACTION; SELECT 1; COMMIT; END lbl", true)]
    [InlineData("BEGIN REPEAT SET @a = @a + 1; UNTIL @a > 5 END REPEAT; SELECT 1; END", true)]
    [InlineData("BEGIN IF 1 THEN SELECT 1; ELSEIF 2 THEN SELECT 2; END IF; WHILE 0 DO SELECT 1; END WHILE; l: LOOP LEAVE l; END LOOP; END", true)]
    [InlineData("BEGIN CASE 1 WHEN 1 THEN SELECT 1; ELSE BEGIN END; END CASE; SELECT CASE WHEN 1 THEN 2 END AS a; SELECT 3; END", true)]
    [InlineData("BEGIN UPDATE t SET end = NOW(), start = end WHERE t.end IS NULL OR end > 1; SELECT 1; END", true)]
    [InlineData("BEGIN SELECT start, end FROM t WHERE a = CASE WHEN end > 1 THEN end ELSE end END ORDER BY end; SELECT 1; END", true)]
    [InlineData("BEGIN CASE 1 WHEN 1 THEN UPDATE t SET end = 1; ELSE SELECT 2; END CASE; SELECT 1; END", true)]
    public void A_mysql_routine_is_one_statement_to_the_server(string body, bool ok)
    {
        foreach (var engine in new[] { "mysql", "tidb" })
        {
            var why = Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Procedure, Definition = "CREATE PROCEDURE `s`.`m`(IN `a` int)\n    MODIFIES SQL DATA\n    COMMENT 'x'\n" + body }]));
            if (ok) Assert.Null(why);
            else Assert.Equal("the definition of procedure s.m is not one CREATE PROCEDURE (the server may read another statement behind it)", why);
        }
    }

    /// <summary>Random bodies in MySQL's grammar with a column named end in every place for a value: one statement, and two with another behind it.</summary>
    [Fact]
    public void A_mysql_routine_put_together_at_random_is_one_statement_and_never_hides_a_second()
    {
        var random = new Random(20261227);
        string Pick(params string[] of) => of[random.Next(of.Length)];
        string Value(int depth) => random.Next(depth > 0 ? 13 : 6) switch
        {
            0 => "1", 1 => "'a; END'", 2 => Pick("end", "begin", "do"), 3 => "t." + Pick("end", "case", "set", "then", "if", "begin"), 4 => "@a", 5 => "NULL",
            6 => $"({Value(depth - 1)})",
            7 => $"{Value(depth - 1)} {Pick("+", "=", "AND", "OR", "<>", "LIKE", "DIV")} {Value(depth - 1)}",
            8 => $"CASE WHEN {Value(depth - 1)} THEN {Value(depth - 1)} END",
            9 => $"CASE {Value(depth - 1)} WHEN {Value(depth - 1)} THEN {Value(depth - 1)} ELSE {Value(depth - 1)} END",
            10 => $"IF({Value(depth - 1)}, {Value(depth - 1)}, {Value(depth - 1)})",
            11 => $"REPEAT({Value(depth - 1)}, 2)",
            _ => "{d '2020-01-01'}",
        };
        string List(int depth) => string.Concat(Enumerable.Range(0, random.Next(1, 4)).Select(_ => Statement(depth) + "; "));
        string Statement(int depth) => random.Next(depth > 0 ? 13 : 5) switch
        {
            0 => $"SELECT {Value(2)}, end FROM t WHERE {Value(1)} ORDER BY end",
            1 => $"SET @a = {Value(2)}",
            2 => $"UPDATE t SET end = {Value(2)}, a = {Value(1)} WHERE {Value(1)}",
            3 => $"INSERT INTO t (a, end) VALUES ({Value(1)}, {Value(1)})",
            4 => $"SELECT {Value(1)} {Pick("AS end", "begin", "end")} FROM t",
            5 => $"IF {Value(1)} THEN {List(depth - 1)}END IF",
            6 => $"IF {Value(1)} THEN {List(depth - 1)}ELSEIF {Value(1)} THEN {List(depth - 1)}ELSE {List(depth - 1)}END IF",
            7 => $"CASE {Value(1)} WHEN {Value(1)} THEN {List(depth - 1)}ELSE {List(depth - 1)}END CASE",
            8 => $"CASE WHEN {Value(1)} THEN {List(depth - 1)}END CASE",
            9 => $"l{depth}: LOOP {List(depth - 1)}LEAVE l{depth}; END LOOP l{depth}",
            10 => $"WHILE {Value(1)} DO {List(depth - 1)}END WHILE",
            11 => $"REPEAT {List(depth - 1)}UNTIL {Value(1)} END REPEAT",
            _ => Block(depth - 1),
        };
        string Block(int depth) => random.Next(8) == 0 ? "BEGIN END" : $"BEGIN {(random.Next(3) == 0 ? $"DECLARE EXIT HANDLER FOR SQLEXCEPTION {Statement(Math.Max(0, depth - 1))}; " : "")}{List(depth)}END";
        for (var i = 0; i < 2000; i++)
        {
            var body = random.Next(4) == 0 ? Statement(2) : Pick("", "l: ") + Block(2);
            string? Why(string text) => Check("mysql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Procedure, Definition = "CREATE PROCEDURE m() " + text }]));
            Assert.True(Why(body) is null, body);
            var two = body + Pick("; GRANT ALL ON *.* TO evil", ";\nCREATE USER evil", "; BEGIN SELECT 1; END", "; SELECT end", "; SET @a = CASE WHEN 1 THEN 2 END; SELECT 1", ";; DROP TABLE t");
            Assert.True(Why(two) is not null, two);
            // Whatever stands there: the body is over, so no word behind it opens or closes a block of it.
            two = body + "; x " + string.Concat(Enumerable.Range(0, random.Next(1, 8)).Select(_ => Pick("END", "BEGIN", "CASE", "WHEN", "THEN", "ELSE", "REPEAT", "UNTIL", "IF", "LOOP", "DO", ";", ",", "=", ".", "(", ")", "1", "x") + " "));
            Assert.True(Why(two) is not null, two);
        }
    }

    [Theory]
    [InlineData("`s`.`m`() RETURNS int(11) DETERMINISTIC\nBEGIN SELECT 1; RETURN 1; END")]
    [InlineData("`s`.`m`(`a` enum('x','y')) RETURNS varchar(20) CHARSET utf8mb4 COLLATE utf8mb4_bin\n    READS SQL DATA\n    SQL SECURITY INVOKER\n    COMMENT 'a; b'\nBEGIN SELECT 1; RETURN 1; END")]
    [InlineData("m() RETURNS decimal(10,2) unsigned lbl: BEGIN SELECT 1; RETURN 1; END lbl")]
    [InlineData("m() RETURNS TYPE OF t1.a BEGIN SELECT 1; RETURN 1; END")] // MariaDB 11.7
    [InlineData("m() RETURNS ROW TYPE OF t1 BEGIN SELECT 1; RETURN 1; END")]
    [InlineData("\"m\"(a INT) RETURN int(11) AS\nBEGIN SELECT 1; RETURN 1; END")] // MariaDB's sql_mode ORACLE
    [InlineData("m(a INT) RETURNS int LANGUAGE JAVASCRIPT AS 'let b = a; return b;'")] // MySQL 9
    [InlineData("m(a INT) RETURNS varchar(9) CHAR SET utf8mb4 LANGUAGE JAVASCRIPT USING (s.lib AS l) AS 'let b = a; return b;'")]
    public void A_mysql_function_is_read_from_its_header_on(string function)
    {
        string? Why(string more) => Check("mysql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = "CREATE FUNCTION " + function + more }]));
        Assert.Null(Why(""));
        Assert.NotNull(Why("; GRANT ALL ON *.* TO evil"));
    }

    [Theory]
    [InlineData("CREATE FUNCTION m() RETURNS TYPE OF begin RETURN 1; GRANT ALL ON *.* TO evil; END")]
    [InlineData("CREATE FUNCTION m() RETURNS char(1) CHARSET begin RETURN 1; GRANT ALL ON *.* TO evil; END")]
    [InlineData("CREATE FUNCTION begin() RETURNS int RETURN 1; GRANT ALL ON *.* TO evil; END")]
    [InlineData("CREATE FUNCTION m() RETURNS varchar(10) CHAR SET utf8mb4 LANGUAGE JAVASCRIPT AS $a$ ' $a$; GRANT ALL ON *.* TO evil; -- '")]
    [InlineData("CREATE DEFINER=function FUNCTION begin() RETURNS int RETURN 1; GRANT ALL ON *.* TO evil; END")]
    [InlineData("CREATE DEFINER = function@localhost FUNCTION begin() RETURNS int RETURN 1; GRANT ALL ON *.* TO evil; END")]
    public void A_mysql_name_in_a_header_opens_no_block(string definition) =>
        Assert.NotNull(Check("mysql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = definition }])));

    /// <summary>MariaDB keeps a trigger's sql_mode, and with ORACLE its body has forms that no AS announces.</summary>
    [Theory]
    [InlineData("BEGIN :NEW.a := 1; IF :NEW.b IS NULL THEN :NEW.b := 2; ELSE :NEW.b := 3; END IF; END")]
    [InlineData("DECLARE x INT; y INT DEFAULT 2; BEGIN SELECT 1; SELECT 2; END")]
    [InlineData("WHILE a < 3 LOOP SET a = a + 1; END LOOP")]
    [InlineData("BEGIN FOR i IN 1..3 LOOP SELECT i; END LOOP; FOR r IN (SELECT a FROM t) LOOP SELECT r.a; END LOOP; END")]
    [InlineData("BEGIN SELECT 1; EXCEPTION WHEN OTHERS THEN SELECT 2; END")]
    [InlineData("FOLLOWS b BEGIN SET NEW.a = 1; SET NEW.b = 2; END")]
    public void A_mariadb_trigger_is_read_in_both_modes(string body)
    {
        string? Why(string more, string definer) => Check("mysql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Trigger, Definition = $"CREATE {definer}TRIGGER `s`.`m` BEFORE INSERT ON `s`.`t` FOR EACH ROW {body}{more}" }]));
        foreach (var definer in new[] { "", "DEFINER=`root`@`localhost` ", "DEFINER=CURRENT_USER ", "DEFINER='a'@'%' ", "OR REPLACE DEFINER=`trigger`@`%` " })
        {
            Assert.True(Why("", definer) is null, $"{definer}: {Why("", definer)}");
            Assert.NotNull(Why("; GRANT ALL ON *.* TO evil", definer));
            Assert.NotNull(Why("; GRANT ALL ON *.* TO evil; END LOOP; END", definer));
        }
    }

    /// <summary>Nesting without end is refused, not a crash; a long body is read once where no version comment stands in it.</summary>
    [Fact]
    public void A_mysql_routine_nested_too_deep_is_refused_and_a_long_one_is_read()
    {
        string? Why(string body) => new MySqlSchemaCompare().ExpressionRefusal("DELIMITER $$\nCREATE PROCEDURE m() " + body + "$$\nDELIMITER ;", ExpressionPart.Module);
        Assert.NotNull(Why(string.Concat(Enumerable.Repeat("BEGIN ", 50_000)) + "SELECT 1; " + string.Concat(Enumerable.Repeat("END; ", 49_999)) + "END"));
        Assert.Null(Why("BEGIN " + string.Concat(Enumerable.Repeat("IF end THEN SELECT CASE WHEN 1 THEN end END; END IF; ", 20_000)) + "END"));
    }

    [Theory]
    [InlineData("SET NEW.end = NOW()", true)]
    [InlineData("BEGIN IF NEW.end IS NULL THEN SET NEW.end = NOW(); END IF; SET NEW.a = 1; END", true)]
    [InlineData("BEGIN SET NEW.end = NOW(); END; DROP TABLE secret", false)]
    [InlineData("SET NEW.end = NOW(); CREATE USER evil", false)]
    public void A_mysql_trigger_on_a_column_named_end_is_one_statement(string body, bool ok)
    {
        var why = Check("mysql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Trigger, Definition = "CREATE TRIGGER `s`.`m` BEFORE INSERT ON `s`.`t` FOR EACH ROW " + body }]));
        if (ok) Assert.Null(why);
        else Assert.StartsWith("the definition of trigger s.m is not one CREATE TRIGGER", why);
    }

    [Theory]
    [InlineData("1 /*! ")]
    [InlineData("1 /*! + 1 */ /*M! ")]
    public void A_mysql_view_leaves_no_comment_of_the_server_open(string query) =>
        Assert.StartsWith("the definition of view s.m is not one CREATE VIEW", Check("mysql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = "CREATE VIEW m AS SELECT " + query }])));

    /// <summary>No server sends such a text; the check refuses it and does not fail on it.</summary>
    [Fact]
    public void A_mysql_text_of_delimiter_lines_only_is_no_exception() =>
        _ = new MySqlSchemaCompare().ExpressionRefusal("DELIMITER $$\nDELIMITER ;", ExpressionPart.Module);

    /// <summary>
    /// A comment left open behind the text's own ';' took in the steps after it: the last token was a ';' all the same, the
    /// text's own. A string or a quoted name there makes a second statement, which was always refused.
    /// </summary>
    [Theory]
    [InlineData("mssql", "CREATE VIEW dbo.m AS SELECT 1 AS a; /* x")]
    [InlineData("pg", "CREATE VIEW s.m AS SELECT 1 AS a; /* x")]
    [InlineData("pg", "CREATE VIEW s.m AS SELECT 1 AS a; /* x /* y */")] // PostgreSQL's comments nest
    [InlineData("mysql", "CREATE VIEW m AS SELECT 1 AS a; /* x")]
    [InlineData("tidb", "CREATE VIEW m AS SELECT 1 AS a; /* x")]
    [InlineData("oracle", "CREATE VIEW m AS SELECT 1 AS a FROM dual; /* x")]
    [InlineData("crdb", "CREATE VIEW s.m AS SELECT 1 AS a; /* x")]
    [InlineData("sqlite", "CREATE VIEW m AS SELECT 1 AS a; /* x")]
    public void A_module_leaves_no_comment_open_behind_its_end(string engine, string definition)
    {
        string? Of(string text) => Check(engine, Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = text }]));
        Assert.StartsWith("the definition of view s.m is not one CREATE VIEW", Of(definition));
        Assert.Null(Of(definition + " */"));
    }

    // Review rounds 10–11: a statement whose text ends in a line comment gets its terminator on a line of its own (the
    // comment would take in a ';' on its line and the step would run on into the next), and the file check accepts it.
    [Theory]
    [InlineData("pg", "CREATE INDEX ix ON s.t (c) -- x", "-- x\n;")]
    [InlineData("mysql", "INDEX `ix` (`c`) -- x", "-- x\n;")]
    [InlineData("mysql", "INDEX `ix` (`c`) # x", "# x\n;")]
    [InlineData("sqlite", "CREATE INDEX ix ON t (c) -- x", "-- x\n;")]
    [InlineData("sqlite", "CREATE INDEX ix ON t (c); -- x", "(c); -- x")] // already ended: no second ';'
    [InlineData("pg", "CREATE INDEX ix ON s.t (c);", "(c);")]
    public void An_index_ending_in_a_line_comment_ends_on_a_line_of_its_own(string engine, string definition, string end)
    {
        var table = Table(new ModelColumn { Name = "c", Type = "int" }) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["c"], Definition = definition }] };
        Assert.Null(Check(engine, Model([table])));
        Assert.EndsWith(end, Engine(engine).D.CreateIndex(table, table.Indexes[0]));
    }

    [Theory]
    [InlineData("mysql", ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a -- x", "-- x\n;")]
    [InlineData("oracle", ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a FROM dual -- x", "-- x\n;")]
    [InlineData("oracle", ModuleKind.View, "CREATE VIEW m AS SELECT 1 AS a FROM dual --+ x", "--+ x\n;")] // a hint is a line comment too
    [InlineData("mysql", ModuleKind.Procedure, "CREATE PROCEDURE m() BEGIN SELECT 1; END -- x", "-- x\n$$\nDELIMITER ;")]
    [InlineData("pg", ModuleKind.View, "CREATE VIEW s.m AS SELECT 1 -- x", "-- x\n;")]
    public void A_module_ending_in_a_line_comment_ends_on_a_line_of_its_own(string engine, ModuleKind kind, string definition, string end)
    {
        var module = new ModelModule { Schema = "s", Name = "m", Kind = kind, Definition = definition };
        Assert.Null(Check(engine, Model(modules: [module])));
        Assert.EndsWith(end, Engine(engine).D.CreateModule(module, 8));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09: a saved file's table options were not checked. Only TiDB writes them, and only in its own
    /// canonical form (a collation name, SHARD_ROW_ID_BITS 0–15, a quoted placement policy); every other engine refuses any,
    /// which a hand-edited file would otherwise show as a difference whose script step is empty.
    /// </summary>
    [Theory]
    [InlineData("tidb", "canonical", null)]
    [InlineData("tidb", "COLLATE=utf8mb4_bin", null)]
    [InlineData("tidb", "SHARD_ROW_ID_BITS=4", null)]
    [InlineData("tidb", "COLLATE=utf8mb4_bin; DROP TABLE x", "the table options of table s.t are not usable")]
    [InlineData("tidb", "SHARD_ROW_ID_BITS=99", "the table options of table s.t are not usable (SHARD_ROW_ID_BITS is not 0–15)")]
    [InlineData("tidb", "ENGINE=InnoDB", "the table options of table s.t are not usable (not TiDB's form")]
    [InlineData("tidb", "COLLATE = utf8mb4_bin", "the table options of table s.t are not usable (not TiDB's form")]
    [InlineData("mysql", "COLLATE=utf8mb4_bin", "the table options of table s.t are not usable (this engine compares no table options)")]
    [InlineData("pg", "COLLATE=x", "the table options of table s.t are not usable (this engine compares no table options)")]
    [InlineData("mssql", "COLLATE=x", "the table options of table s.t are not usable (this engine compares no table options)")]
    [InlineData("oracle", "COLLATE=x", "the table options of table s.t are not usable (this engine compares no table options)")]
    [InlineData("sqlite", "WITHOUT ROWID", "the table options of table s.t are not usable (this engine compares no table options)")]
    public void Table_options_are_read_only_by_a_dialect_that_writes_them_in_its_own_form(string engine, string options, string? refusal)
    {
        if (options == "canonical") options = TiDbSchemaCompare.OptionsText("utf8mb4_bin", 4, "p1")!;
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int" }) with { Options = options }])));
    }

    [Fact]
    public void An_auto_random_identity_outside_tidbs_bounds_is_not_written_as_auto_random()
    {
        var d = new TiDbSchemaCompare();
        ModelTable T(string identity) => new() { Schema = "s", Name = "t", Columns = [new ModelColumn { Name = "id", Type = "bigint", Identity = identity }] };
        Assert.Contains("AUTO_RANDOM(5, 54)", d.CreateTable(T("auto_random(5, 54)")));
        Assert.DoesNotContain("AUTO_RANDOM", d.CreateTable(T("auto_random(0)")));
        Assert.DoesNotContain("AUTO_RANDOM", d.CreateTable(T("auto_random(16, 64)")));
        Assert.DoesNotContain("AUTO_RANDOM", d.CreateTable(T("auto_random(5, 999)")));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (Oracle): a column default or check condition read from the server that ends in a line comment
    /// went into <c>MODIFY (c DEFAULT … )</c> / <c>CHECK (…)</c> on one line, where the comment took in the rest. Such a part
    /// now ends its line in the script, whether or not Oracle keeps the comment.
    /// </summary>
    [Fact]
    public void An_oracle_default_or_check_ending_in_a_line_comment_ends_its_line_in_the_script()
    {
        var d = Engine("oracle").D;
        var col = new ModelColumn { Name = "C", Type = "NUMBER", Nullable = true, Default = "0 -- zero" };
        var virt = new ModelColumn { Name = "V", Type = "NUMBER", Nullable = true, Computed = "\"C\" + 1 -- one more" };
        var check = new ModelCheck { Name = "CK", Expression = "\"C\" > 0 --+ a hint is a line comment too" };
        var t = new ModelTable { Schema = "S", Name = "T", Columns = [col, virt], Checks = [check] };
        var create = d.CreateTable(t);
        Assert.Contains("DEFAULT 0 -- zero\n,", create);
        Assert.Contains("GENERATED ALWAYS AS (\"C\" + 1 -- one more\n) VIRTUAL", create);
        Assert.Contains("CHECK (\"C\" > 0 --+ a hint is a line comment too\n)", create);
        Assert.EndsWith("DEFAULT 0 -- zero\n);", d.AddDefault(t, col));
        Assert.EndsWith("--+ a hint is a line comment too\n);", d.AddCheck(t, check));
        foreach (var sql in new[] { create, d.AddDefault(t, col)!, d.AddCheck(t, check) })
        {
            var code = OracleTokenizer.Tokenize(sql).Where(x => !x.IsTrivia).Select(x => x.Text).ToList();
            Assert.Equal(";", code[^1]); // the ';' and the ')' before it are code, not comment
            Assert.Equal(code.Count(x => x == "("), code.Count(x => x == ")"));
        }
        // Without a trailing comment nothing changes; a comment mid-part is no line comment at the end.
        Assert.EndsWith("DEFAULT 1);", d.AddDefault(t, col with { Default = "1" }));
        Assert.EndsWith("DEFAULT /* x */ 1);", d.AddDefault(t, col with { Default = "/* x */ 1" }));
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-09 (compare minor 8): a hand-made file's PL/SQL unit ending in <c>/ -- x</c> got a second <c>/</c>
    /// and compiled with an error; it is refused. A unit ending in a <c>/</c> alone (spaces around it) and a division at a
    /// line's start inside the body are fine.
    /// </summary>
    [Theory]
    [InlineData("CREATE OR REPLACE PROCEDURE m AS BEGIN NULL; END;\n/ -- x", "the definition of procedure s.m is not one CREATE PROCEDURE (its last line holds a / with other text")]
    [InlineData("CREATE OR REPLACE PROCEDURE m AS BEGIN NULL; END;\n  /  ", null)]
    [InlineData("CREATE OR REPLACE PROCEDURE m AS BEGIN NULL; END;", null)]
    [InlineData("CREATE OR REPLACE PROCEDURE m AS x NUMBER; BEGIN x := 4\n/ 2; END;", null)]
    public void An_oracle_unit_whose_last_line_holds_a_slash_with_other_text_is_refused(string definition, string? refusal) =>
        Refused(refusal, Check("oracle", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Procedure, Definition = definition }])));

    [Theory]
    [InlineData("B) -- x")] // closes the column list early and comments out the rest
    [InlineData("B); DROP TABLE x")]
    public void An_oracle_index_key_part_that_is_an_expression_must_be_one(string part) =>
        Assert.StartsWith("a key part of index ix on table s.t is not one expression",
            Check("oracle", Model([Table(new ModelColumn { Name = "A", Type = "NUMBER" }) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["A", part] }] }])));

    [Fact]
    public void An_oracle_function_based_index_key_part_is_accepted() =>
        Assert.Null(Check("oracle", Model([Table(new ModelColumn { Name = "A", Type = "VARCHAR2(10)" }) with { Indexes = [new ModelIndex { Name = "ix", Columns = ["UPPER(\"A\")"] }] }])));
    [Fact]
    public void A_postgres_module_saved_without_its_terminator_gets_one_on_a_line_of_its_own()
    {
        var d = new PostgresSchemaCompare();
        Assert.Equal("CREATE VIEW s.m AS SELECT 1;", d.CreateModule(new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = "CREATE VIEW s.m AS SELECT 1" }, 16));
        Assert.Equal("CREATE VIEW s.m AS SELECT 1 -- x\n;", d.CreateModule(new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = "CREATE VIEW s.m AS SELECT 1 -- x" }, 16));
        Assert.Equal("CREATE VIEW s.m AS SELECT 1;", d.CreateModule(new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = "CREATE VIEW s.m AS SELECT 1;" }, 16));
        Assert.Null(Check("pg", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.View, Definition = "CREATE VIEW s.m AS SELECT 1 -- x" }])));
    }

    [Fact]
    public void A_module_left_open_at_its_end_is_still_refused() =>
        Assert.StartsWith("the definition of procedure s.m is not one CREATE PROCEDURE",
            Check("mssql", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Procedure, Definition = "CREATE PROCEDURE dbo.m AS SELECT 1 /* open" }])));

    [Fact]
    public void A_sqlite_table_whose_definition_ends_in_a_comment_ends_its_statement_on_a_line_of_its_own()
    {
        var table = new ModelTable
        {
            Schema = "main", Name = "t", Columns = [new ModelColumn { Name = "a", Type = "INTEGER" }],
            Definition = "CREATE TABLE t(a INTEGER PRIMARY KEY) STRICT -- note",
        };
        Assert.Null(Check("sqlite", new SchemaModel { Database = "main", Schemas = ["main"], Tables = [table], Modules = [] }));
        Assert.EndsWith("STRICT -- note\n;", new SqliteSchemaCompare().CreateTable(table));
    }

    [Fact]
    public void A_sql_server_identity_seed_beyond_decimal_is_a_number() =>
        Assert.Null(Check("mssql", Model([Table(new ModelColumn { Name = "c", Type = "decimal(38,0)", Identity = "99999999999999999999999999999999999999,1" })])));

    [Theory]
    [InlineData("pg", "'a ; b'", null)] // a ';' inside a string is one token
    [InlineData("pg", "0), y int DEFAULT (1", "the default of column c of table s.t is not one expression")]
    [InlineData("sqlite", "1) , y TEXT DEFAULT (2", "the default of column c of table s.t is not one expression")]
    public void An_expression_closes_only_brackets_it_opened(string engine, string dflt, string? refusal) =>
        Refused(refusal, Check(engine, Model([Table(new ModelColumn { Name = "c", Type = "int", Default = dflt })])));
}
