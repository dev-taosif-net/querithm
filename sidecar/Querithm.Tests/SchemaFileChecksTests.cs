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
    [InlineData("pg", "\"C\") , y int (", "the collation of column c of table s.t is not a name")]
    [InlineData("mysql", "utf8mb4_0900_ai_ci", null)]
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

    // A server with standard_conforming_strings = off reads '\' as an open string (review round 7): text holding a backslash
    // must be one module or one expression in that reading too.
    [Theory]
    [InlineData("CREATE FUNCTION s.m() RETURNS text LANGUAGE sql RETURN '\\' BEGIN ATOMIC SELECT 1 '; INSERT INTO t VALUES (1); --';\nEND")]
    [InlineData("CREATE FUNCTION s.m() RETURNS text LANGUAGE sql RETURN '\\' || '; INSERT INTO t VALUES (1); --'")]
    public void A_postgres_module_must_be_one_statement_when_backslashes_escape(string definition) =>
        Assert.StartsWith("the definition of function s.m is ",
            Check("pg", Model(modules: [new ModelModule { Schema = "s", Name = "m", Kind = ModuleKind.Function, Definition = definition }])));

    [Theory]
    [InlineData("'\\' || '; INSERT INTO t VALUES (1); --'", "the default of column c of table s.t is not one expression")]
    [InlineData("'C:\\temp'", null)] // a backslash that reads as one string both ways
    [InlineData("E'a\\'b'", null)]
    [InlineData("'\\'", "the default of column c of table s.t is not one expression (a string is left open when strings are read with backslash escapes)")]
    public void A_postgres_expression_must_be_one_expression_when_backslashes_escape(string dflt, string? refusal) =>
        Refused(refusal, Check("pg", Model([Table(new ModelColumn { Name = "c", Type = "text", Default = dflt })])));

    // Review round 8: each part alone was one string, but the script joins parts; a part that leaves a string, quoted
    // name, dollar quote or comment open at its end takes in what follows it (a GRANT between two defaults).
    [Fact]
    public void Two_defaults_that_together_make_a_statement_are_refused()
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
        Assert.StartsWith("the default of column a of table s.t is not one expression", Check("pg", Model([table])));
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
