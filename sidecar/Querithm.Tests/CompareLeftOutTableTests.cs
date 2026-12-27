using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Compare;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// A chosen table that stays as it is all the same (TiDB: a confirmed rename its computed clustered key refuses; SQLite: a rebuild
/// that would lose data) and what names the columns it does not get: foreign keys and views. Their steps used to run against names
/// that are not there, on engines whose DDL no transaction takes back.
/// </summary>
public class CompareLeftOutTableTests
{
    static readonly Dictionary<string, (ISchemaCompareDialect D, Engine Engine, string Schema)> Dialects = new()
    {
        ["mssql"] = (new SqlServerSchemaCompare(), Engine.Mssql, "dbo"), ["pg"] = (new PostgresSchemaCompare(), Engine.Pg, "public"),
        ["mysql"] = (new MySqlSchemaCompare(), Engine.MySql, "db"), ["oracle"] = (new OracleSchemaCompare(), Engine.Oracle, "APP"),
        ["cockroach"] = (new CockroachDbSchemaCompare(), Engine.CockroachDb, "public"), ["tidb"] = (new TiDbSchemaCompare(), Engine.TiDb, "db"),
        ["sqlite"] = (new SqliteSchemaCompare(), Engine.Sqlite, "main"),
    };
    /// <summary>The engines whose foreign keys are added and dropped on their own (SQLite's are in the CREATE TABLE).</summary>
    public static TheoryData<string> WithForeignKeySteps => [.. Dialects.Keys.Where(k => k != "sqlite")];

    static ModelColumn Col(string name, string type = "bigint") => new() { Name = name, Type = type };
    static ModelTable Table(string engine, string name, params ModelColumn[] columns) => new() { Schema = Dialects[engine].Schema, Name = name, Columns = columns };
    static ModelFk Fk(string engine, string name, string column, string table, string refColumn) =>
        new() { Name = name, Columns = [column], RefSchema = Dialects[engine].Schema, RefTable = table, RefColumns = [refColumn] };
    static ModelModule View(string engine, string name, string body, params string[] reads) => new()
    {
        Schema = Dialects[engine].Schema, Name = name, Kind = ModuleKind.View, Definition = $"CREATE VIEW {name} AS {body}",
        References = [.. reads.Select(r => new ModelRef(Dialects[engine].Schema, r))],
    };

    static SchemaMigrationResult Migrate(string engine, (ModelTable[] Tables, ModelModule[] Views) source, (ModelTable[] Tables, ModelModule[] Views) target,
        string[] chosen, (string Table, string From, string To)[]? renames = null, bool dataLoss = true)
    {
        var (d, e, schema) = Dialects[engine];
        SchemaModel M((ModelTable[] Tables, ModelModule[] Views) m) => new()
            { Engine = e, ServerVersion = "8.5.8", MajorVersion = 16, Database = "db", Schemas = [schema], Tables = m.Tables, Modules = m.Views };
        var cmp = SchemaComparer.Compare(M(source), M(target), d);
        string Key(string name) => cmp.Items.Single(i => i.Name == name).Key;
        return new MigrationScriptBuilder(cmp).Build([.. chosen.Select(Key)],
            [.. (renames ?? []).Select(r => new PossibleRename { TableKey = Key(r.Table), From = r.From, To = r.To, Type = "bigint" })], dataLoss, "-- h");
    }

    /// <summary>TiDB's table that a rename of x leaves as it is: its clustered key is computed from x.</summary>
    static ModelTable Clustered(string x, params ModelFk[] fks) => Table("tidb", "t", Col(x), Col("id") with { Nullable = false, Computed = $"`{x}` + 1", Persisted = true, Uses = [x] }, Col("p")) with
    {
        PrimaryKey = new ModelKey { Name = "PRIMARY", Columns = ["id"], Kind = "CLUSTERED" }, Fks = fks,
        Uniques = [new ModelKey { Name = "u", Columns = [x] }],
    };

    /// <summary>The foreign key steps of a script, without the lines that only say what is done.</summary>
    static string[] Statements(SchemaMigrationResult r, string name) =>
        [.. r.Sql.Split('\n').Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal) && l.Contains(name, StringComparison.Ordinal)).Select(l => l.Trim())];

    [Fact]
    public void A_left_out_tables_own_key_follows_the_column_its_other_table_renames()
    {
        // p.x → p.y goes; t.x → t.z does not. The unique key on p changes with it, so t's key goes and comes back: to p.y, not to p.x.
        ModelTable P(string column, string key) => Table("tidb", "p", Col(column), Col("n")) with { Uniques = [new ModelKey { Name = key, Columns = [column] }] };
        var r = Migrate("tidb", ([Clustered("z", Fk("tidb", "fk_p", "p", "p", "y")), P("y", "u2")], []), ([Clustered("x", Fk("tidb", "fk_p", "p", "p", "x")), P("x", "u1")], []),
            ["t", "p"], [("t", "x", "z"), ("p", "x", "y")]);
        Assert.Contains("RENAME COLUMN `x` TO `y`", r.Sql);
        var steps = Statements(r, "fk_p");
        Assert.Equal(2, steps.Length);
        Assert.Contains("DROP", steps[0]);
        Assert.Contains("REFERENCES `db`.`p` (`y`)", steps[1]);
        Assert.Contains(r.Warnings, w => w.StartsWith("db.t is left as it is", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("new")]
    [InlineData("new table")]
    public void A_key_to_a_column_a_left_out_table_was_to_get_is_neither_dropped_nor_added(string form)
    {
        var c = Table("tidb", "c", Col("a"), Col("b"));
        var source = c with { Fks = [Fk("tidb", "fk_t", "a", "t", "z")] };
        var target = form == "changed" ? c with { Fks = [Fk("tidb", "fk_t", "a", "t", "x")] } : c;
        var r = Migrate("tidb", ([Clustered("z"), source], []), (form == "new table" ? [Clustered("x")] : [Clustered("x"), target], []), ["t", "c"], [("t", "x", "z")]);
        Assert.Empty(Statements(r, "fk_t"));
        Assert.Equal(form == "new table", r.Sql.Contains("CREATE TABLE `db`.`c`", StringComparison.Ordinal));
        Assert.Contains(r.Warnings, w => w == $"Foreign key fk_t on db.c is {(form == "changed" ? "left as it is" : "not added")}: it references db.t.z, and that table is left as it is.");
    }

    [Fact]
    public void A_changed_key_whose_own_column_goes_is_not_said_to_stay()
    {
        var r = Migrate("tidb", ([Clustered("z"), Table("tidb", "c", Col("b")) with { Fks = [Fk("tidb", "fk_t", "b", "t", "z")] }], []),
            ([Clustered("x"), Table("tidb", "c", Col("a"), Col("b")) with { Fks = [Fk("tidb", "fk_t", "a", "t", "x")] }], []), ["t", "c"], [("t", "x", "z")]);
        Assert.Contains("DROP", Assert.Single(Statements(r, "fk_t")));
        Assert.Contains(r.Warnings, w => w.StartsWith("Foreign key fk_t on db.c is dropped and not added again", StringComparison.Ordinal));
    }

    [Fact]
    public void A_view_that_reads_a_column_the_left_out_table_does_not_get_is_not_created_and_neither_is_one_that_reads_it()
    {
        var source = new[]
        {
            View("tidb", "v_z", "select `db`.`t`.`z` AS `z` from `db`.`t`", "t"), View("tidb", "v_v", "select `db`.`v_z`.`z` AS `z` from `db`.`v_z`", "v_z"),
            View("tidb", "v_p", "select `db`.`t`.`p` AS `p` from `db`.`t`", "t"), View("tidb", "v_old", "select `db`.`t`.`z` AS `k` from `db`.`t`", "t"),
        };
        var r = Migrate("tidb", ([Clustered("z")], source), ([Clustered("x")], [View("tidb", "v_old", "select `db`.`t`.`x` AS `k` from `db`.`t`", "t")]),
            ["t", "v_z", "v_v", "v_p", "v_old"], [("t", "x", "z")]);
        Assert.Empty(Statements(r, "v_z"));
        Assert.Empty(Statements(r, "v_v"));
        Assert.Empty(Statements(r, "v_old"));
        Assert.NotEmpty(Statements(r, "v_p"));
        Assert.Contains("db.v_z is not created: it reads db.t.z, and that table is left as it is.", r.Warnings);
        Assert.Contains("db.v_v is not created: it reads db.v_z, which is not created.", r.Warnings);
        Assert.Contains("db.v_old is left as it is: it reads db.t.z, and that table is left as it is.", r.Warnings);
    }

    [Fact]
    public void Where_another_table_has_a_column_of_that_name_the_view_is_created_and_the_script_says_what_may_fail()
    {
        var o = Table("tidb", "o", Col("z"));
        var r = Migrate("tidb", ([Clustered("z"), o], [View("tidb", "v", "select `o`.`z` AS `z`, `t`.`p` AS `p` from `db`.`o` join `db`.`t`", "o", "t")]),
            ([Clustered("x"), o], []), ["t", "v"], [("t", "x", "z")]);
        Assert.NotEmpty(Statements(r, "VIEW v"));
        Assert.Contains(r.Warnings, w => w.StartsWith("db.v fails if its z is the one of db.t", StringComparison.Ordinal));
    }

    /// <summary>SQLite makes such a view without a word, and every read of it fails.</summary>
    [Fact]
    public void Sqlite_leaves_a_view_that_reads_a_column_of_a_table_it_does_not_rebuild()
    {
        const string e = "sqlite";
        (ModelTable[], ModelModule[]) source = ([Table(e, "t", Col("id", "INTEGER"), Col("z", "TEXT")) with { Definition = "CREATE TABLE t (id INTEGER, z TEXT)" }], [View(e, "v", "SELECT z FROM t", "t")]);
        (ModelTable[], ModelModule[]) target = ([Table(e, "t", Col("id", "INTEGER"), Col("x", "TEXT"))], []);
        var held = Migrate(e, source, target, ["t", "v"], dataLoss: false);
        Assert.Contains(held.Skipped, s => s.StartsWith("rebuild table main.t", StringComparison.Ordinal));
        Assert.Contains("main.v is not created: it reads main.t.z, and that table is left as it is.", held.Warnings);
        Assert.Empty(Statements(held, "VIEW"));
        // With the data loss included the table is rebuilt, and the view comes with it.
        var all = Migrate(e, source, target, ["t", "v"]);
        Assert.NotEmpty(Statements(all, "VIEW"));
        Assert.DoesNotContain(all.Warnings, w => w.Contains("left as it is", StringComparison.Ordinal));
    }

    /// <summary>The same view when only the table is chosen: another table's rebuild drops it, and it came back in the source's form.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the rebuilt table has a column of that name too: the view may mean that one
    public void Sqlite_brings_a_view_that_was_not_chosen_back_as_it_was_where_the_source_s_reads_a_column_a_table_does_not_get(bool elsewhere)
    {
        const string e = "sqlite";
        ModelTable A(bool unique) => Table(e, "a", [Col("id", "INTEGER"), .. elsewhere ? [Col("z", "TEXT")] : Array.Empty<ModelColumn>()]) with
        {
            Definition = $"CREATE TABLE a (id INTEGER{(unique ? " UNIQUE" : "")}{(elsewhere ? ", z TEXT" : "")})", Uniques = unique ? [new ModelKey { Name = "u", Columns = ["id"] }] : [],
        };
        var r = Migrate(e, ([A(unique: true), Table(e, "t", Col("id", "INTEGER"), Col("z", "TEXT")) with { Definition = "CREATE TABLE t (id INTEGER, z TEXT)" }], [View(e, "v", "SELECT z FROM a JOIN t", "a", "t")]),
            ([A(unique: false), Table(e, "t", Col("id", "INTEGER"), Col("x", "TEXT"))], [View(e, "v", "SELECT x FROM a JOIN t", "a", "t")]), ["a", "t"], dataLoss: false);
        Assert.Contains("DROP VIEW", r.Sql);
        Assert.Contains("SELECT x FROM a JOIN t", r.Sql);
        Assert.DoesNotContain("SELECT z FROM a JOIN t", r.Sql);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("fails", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same around it: the changed table that was not chosen either, a view on that view, and one whose own form reads a column the
    /// script renames. SQLite commits each without a word, and the views fail afterwards.
    /// </summary>
    [Fact]
    public void Sqlite_brings_views_that_were_not_chosen_back_in_a_form_that_works_and_says_where_none_does()
    {
        const string e = "sqlite";
        ModelTable A(string column, bool unique) => Table(e, "a", Col(column, "INTEGER")) with
        {
            Definition = $"CREATE TABLE a ({column} INTEGER{(unique ? " UNIQUE" : "")})", Uniques = unique ? [new ModelKey { Name = "u", Columns = [column] }] : [],
        };
        ModelTable T(string column) => Table(e, "t", Col("id", "INTEGER"), Col(column, "TEXT")) with { Definition = $"CREATE TABLE t (id INTEGER, {column} TEXT)" };
        ModelModule[] Views(string column) =>
            [View(e, "v", $"SELECT {column} FROM a JOIN t", "a", "t"), View(e, "w", $"SELECT {column} FROM v", "v"), View(e, "q", $"SELECT {column} AS k FROM w", "w")];
        foreach (var chosen in new[] { new[] { "a", "t" }, ["a"] })
        {
            var r = Migrate(e, ([A("id", unique: true), T("z")], Views("z")), ([A("id", unique: false), T("x")], Views("x")), chosen, dataLoss: false);
            foreach (var form in new[] { "SELECT x FROM a JOIN t", "SELECT x FROM v", "SELECT x AS k FROM w" }) Assert.Contains(form, r.Sql);
            Assert.DoesNotContain("SELECT z", r.Sql);
            Assert.DoesNotContain(r.Warnings, w => w.Contains("fails", StringComparison.Ordinal));
        }
        // With the data loss included both tables get the source's columns, and the views the source's form.
        var all = Migrate(e, ([A("id", unique: true), T("z")], Views("z")), ([A("id", unique: false), T("x")], Views("x")), ["a", "t"]);
        Assert.Contains("SELECT z FROM v", all.Sql);
        Assert.DoesNotContain("SELECT x", all.Sql);
        // a.was becomes a.now, t stays: neither form can work, the source's is written as for any other, and the script says so.
        var renamed = Migrate(e, ([A("now", unique: false), T("z")], [View(e, "v", "SELECT now, z FROM a JOIN t", "a", "t")]), ([A("was", unique: false), T("x")], [View(e, "v", "SELECT was, x FROM a JOIN t", "a", "t")]),
            ["a"], [("a", "was", "now")]);
        Assert.Contains("SELECT now, z FROM a JOIN t", renamed.Sql);
        Assert.Contains("main.v fails after this script: it reads main.t.z, which is not there then.", renamed.Warnings);
    }

    /// <summary>
    /// Whether a view nobody chose may go back to its own form is judged with what reads it. In each case here the source's forms work
    /// after the script, though one column of them may be the one of a table that does not get it: they stay, and that is said.
    /// </summary>
    [Theory]
    [InlineData("a chosen view reads it")]
    [InlineData("a view that cannot go back reads it")]
    [InlineData("its own form reads a view that is dropped")]
    [InlineData("the column is only the name it gives its own")]
    public void Sqlite_keeps_the_source_s_form_of_a_view_where_its_own_would_fail_or_break_another(string why)
    {
        const string e = "sqlite";
        // t gets a column in the source and is not chosen; a changes, so what reads it is dropped and comes back.
        ModelTable A(params string[] columns) => Table(e, "a", [.. columns.Select(c => Col(c, "INTEGER"))]) with { Definition = $"CREATE TABLE a ({string.Join(", ", columns.Select(c => c + " INTEGER"))})" };
        ModelTable T(params string[] columns) => Table(e, "t", [.. columns.Select(c => Col(c, "INTEGER"))]) with { Definition = $"CREATE TABLE t ({string.Join(", ", columns.Select(c => c + " INTEGER"))})" };
        ModelModule V(string name, string body, params string[] reads) => View(e, name, body, reads);
        var (source, target, chosen) = why switch
        {
            "a chosen view reads it" => ((A("id", "z"), new[] { V("v", "SELECT a.id, a.z FROM a JOIN t", "a", "t"), V("w", "SELECT z FROM v", "v") }),
                (A("id", "gone"), new[] { V("v", "SELECT a.id FROM a JOIN t", "a", "t"), V("w", "SELECT id FROM v", "v") }), new[] { "a", "w" }),
            "a view that cannot go back reads it" => ((A("id", "z"), [V("v", "SELECT a.id, a.z FROM a JOIN t", "a", "t"), V("w", "SELECT v.z, a.id FROM v JOIN a", "v", "a")]),
                (A("id", "gone"), [V("v", "SELECT a.id FROM a JOIN t", "a", "t"), V("w", "SELECT v.id, a.gone FROM v JOIN a", "v", "a")]), ["a"]),
            "its own form reads a view that is dropped" => ((A("id", "z"), [V("w", "SELECT a.z FROM a JOIN t", "a", "t")]),
                (A("id", "gone"), [V("v", "SELECT id FROM t", "t"), V("w", "SELECT v.id FROM a JOIN t JOIN v", "a", "t", "v")]), ["a", "v"]),
            _ => (((ModelTable, ModelModule[]), (ModelTable, ModelModule[]), string[]))((A("id", "now"), [V("v", "SELECT a.now AS z FROM a JOIN t", "a", "t")]), (A("id", "was"), [V("v", "SELECT a.was AS z FROM a JOIN t", "a", "t")]), ["a"]),
        };
        var r = Migrate(e, ([source.Item1, T("id", "z")], source.Item2), ([target.Item1, T("id")], target.Item2), chosen);
        foreach (var m in source.Item2) Assert.Contains(m.Definition!.Replace("CREATE VIEW", "", StringComparison.Ordinal), r.Sql);
        foreach (var m in target.Item2) Assert.DoesNotContain(m.Definition!.Replace("CREATE VIEW", "", StringComparison.Ordinal), r.Sql);
        var said = r.Warnings.Where(w => w[..7] is "main.v " or "main.w " && w.Contains("fails", StringComparison.Ordinal)).ToArray();
        if (why.StartsWith("the column is only", StringComparison.Ordinal)) Assert.Empty(said);
        else Assert.Equal($"main.{(why.StartsWith("its own", StringComparison.Ordinal) ? "w" : "v")} fails if its z is the one of main.t, which does not have it after this script.", Assert.Single(said));
    }

    /// <summary>Where a form that comes back needs what is not there, or what it reads in another form, the script says so.</summary>
    [Fact]
    public void Sqlite_says_what_a_view_that_comes_back_misses()
    {
        const string e = "sqlite";
        ModelTable A(bool unique) => Table(e, "a", Col("id", "INTEGER")) with { Definition = $"CREATE TABLE a (id INTEGER{(unique ? " UNIQUE" : "")})", Uniques = unique ? [new ModelKey { Name = "u", Columns = ["id"] }] : [] };
        ModelTable T(string column) => Table(e, "t", Col(column, "TEXT")) with { Definition = $"CREATE TABLE t ({column} TEXT)" };
        // w reads v, which nobody chose and the target does not have.
        var absent = Migrate(e, ([A(true)], [View(e, "v", "SELECT id FROM a", "a"), View(e, "w", "SELECT v.id FROM v JOIN a", "v", "a")]), ([A(false), T("x")], [View(e, "w", "SELECT a.id, x FROM a JOIN t", "a", "t")]), ["a", "t"]);
        Assert.Contains("main.w fails after this script: it reads main.v, which is not there then.", absent.Warnings);
        // d goes and v with it; w, which reads v, came back without a word.
        var gone = Migrate(e, ([A(true)], []), ([A(true), T("x")], [View(e, "v", "SELECT x FROM t", "t"), View(e, "w", "SELECT x FROM v", "v")]), ["t"]);
        Assert.Contains("main.w fails after this script: it reads main.v, which is not there then.", gone.Warnings);
        // A chosen view reads one that can only come back as it was.
        ModelModule[] Views(string column) => [View(e, "v", $"SELECT {column} FROM a JOIN t", "a", "t"), View(e, "w", $"SELECT {column} FROM v", "v")];
        var older = Migrate(e, ([A(true), T("z")], Views("z")), ([A(false), T("x")], Views("x")), ["a", "w"]);
        Assert.Contains("SELECT x FROM a JOIN t", older.Sql);
        Assert.Contains("main.w fails if it needs the new form of main.v, which comes back as it was.", older.Warnings);
    }

    /// <summary>A SQL Server view a changed table is held by; without a body it is encrypted.</summary>
    static ModelModule Bound(string name, string? body, params string[] reads) => View("mssql", name, "", reads) with
    {
        SchemaBound = true, Definition = body == null ? null : $"CREATE VIEW dbo.{name} WITH SCHEMABINDING AS {body}",
    };

    /// <summary>An encrypted view has no form of its own to go back to: with any doubt about the source's it was dropped for good.</summary>
    [Fact]
    public void An_encrypted_view_that_was_not_chosen_comes_back_in_the_source_s_form_with_its_doubt()
    {
        const string e = "mssql", v = "SELECT a.id, x.id AS k FROM dbo.a JOIN dbo.x ON x.id = a.id";
        var r = Migrate(e, ([Table(e, "a", Col("id"))], [Bound("x", "SELECT 1 AS id, 2 AS more"), Bound("v", v, "a", "x")]),
            ([Table(e, "a", Col("id", "int"))], [Bound("x", "SELECT 1 AS id"), Bound("v", null, "a", "x")]), ["a"]);
        Assert.Contains(v, r.Sql);
        Assert.Contains("dbo.v fails if it needs the new form of dbo.x, which stays as it was.", r.Warnings);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("encrypted", StringComparison.Ordinal));
    }

    /// <summary>Its own form reads a table that is dropped, so there is none to go back to: it was dropped for good to spare w a doubt.</summary>
    [Fact]
    public void A_view_whose_own_form_goes_with_a_dropped_table_stays_in_the_source_s()
    {
        const string e = "pg";
        var r = Migrate(e, ([Table(e, "a", Col("id"))], [View(e, "u", "SELECT 1 AS id"), View(e, "v", "SELECT a.id FROM a JOIN u ON true", "a", "u"), View(e, "w", "SELECT v.id FROM v JOIN x ON true", "v", "x"), View(e, "x", "SELECT 2 AS id")]),
            ([Table(e, "a", Col("id", "integer")), Table(e, "d", Col("id"))], [View(e, "v", "SELECT a.id FROM a JOIN d ON true", "a", "d"), View(e, "w", "SELECT a.id FROM a", "a"), View(e, "x", "SELECT 1 AS id")]), ["a", "d"]);
        Assert.Contains("SELECT a.id FROM a JOIN u ON true", r.Sql);
        Assert.Contains("public.v fails after this script: it reads public.u, which is not there then.", r.Warnings);
        Assert.DoesNotContain("public.v uses a table that is dropped: it is dropped too.", r.Warnings);
    }

    /// <summary>A chosen view reads one that goes for good: it does not "come back as it was".</summary>
    [Theory]
    [InlineData(false)] // the source's text is encrypted, and its own reads a table that is dropped
    [InlineData(true)] // encrypted on both sides
    public void A_chosen_view_that_reads_one_that_is_gone_is_said_to_fail(bool both)
    {
        const string e = "mssql";
        var own = Bound("v", both ? null : "SELECT a.id FROM dbo.a JOIN dbo.d ON d.id = a.id", both ? ["a"] : ["a", "d"]);
        var r = Migrate(e, ([Table(e, "a", Col("id"))], [Bound("v", null, "a"), Bound("w", "SELECT id FROM dbo.v", "v")]),
            ([Table(e, "a", Col("id", "int")), Table(e, "d", Col("id"))], [own, Bound("w", "SELECT id AS k FROM dbo.v", "v")]), ["a", "d", "w"]);
        Assert.Contains("dbo.w fails after this script: it reads dbo.v, which is not there then.", r.Warnings);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("as it was", StringComparison.Ordinal));
    }

    /// <summary>A view whose own form is all there is, on a view the script changes.</summary>
    [Fact]
    public void A_view_that_comes_back_as_it_was_on_one_the_script_changes_may_fail()
    {
        const string e = "mssql";
        var r = Migrate(e, ([Table(e, "a", Col("id"))], [Bound("v", "SELECT id AS k FROM dbo.a", "a")]),
            ([Table(e, "a", Col("id", "int"))], [Bound("v", "SELECT id FROM dbo.a", "a"), Bound("w", "SELECT id FROM dbo.v", "v")]), ["a", "v"]);
        Assert.Contains("SELECT id FROM dbo.v", r.Sql);
        Assert.Contains("dbo.w comes back as it was, and fails if it needs the old form of dbo.v, which this script changes.", r.Warnings);
    }

    /// <summary>PostgreSQL's triggers are often named like the function they call: the function is what a trigger reads, not another table's trigger.</summary>
    [Fact]
    public void A_trigger_named_like_its_function_does_not_read_the_triggers_of_other_tables()
    {
        const string e = "pg", f = "set_updated_at";
        var function = new ModelModule { Schema = "public", Name = f, Kind = ModuleKind.Function, Signature = "", Returns = "trigger", Definition = $"CREATE FUNCTION public.{f}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$" };
        ModelModule Trigger(string table, string when) => new()
            { Schema = "public", Name = f, Table = table, Kind = ModuleKind.Trigger, Definition = $"CREATE TRIGGER {f} {when} ON public.{table} FOR EACH ROW EXECUTE FUNCTION {f}()", References = [new("public", f), new("public", table)] };
        const string old = "BEFORE UPDATE", now = "BEFORE INSERT OR UPDATE";
        // The trigger changes on both tables and only t1 is chosen; t5 with its trigger is new and not chosen.
        var r = Migrate(e, ([Table(e, "t1", Col("id")), Table(e, "t2", Col("id")), Table(e, "t5", Col("id"))], [function, Trigger("t1", now), Trigger("t2", now), Trigger("t5", now)]),
            ([Table(e, "t1", Col("id", "integer")), Table(e, "t2", Col("id"))], [function, Trigger("t1", old), Trigger("t2", old)]), ["t1"]);
        Assert.Contains($"{now} ON public.t1", r.Sql);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("fails", StringComparison.Ordinal));
    }

    /// <summary>What is a view on one side may be a table on the other: it is there under that name.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sqlite_a_view_s_table_that_is_a_view_on_the_other_side_is_there(bool viewInTheSource)
    {
        const string e = "sqlite";
        ModelTable T(string name, string column) => Table(e, name, Col(column, "INTEGER")) with { Definition = $"CREATE TABLE {name} ({column} INTEGER)" };
        (ModelTable[], ModelModule[]) Side(string column, bool view) => view
            ? ([T("a", column), T("b", "id")], [View(e, "x", "SELECT id FROM b", "b"), View(e, "v", $"SELECT a.{column}, x.id FROM a JOIN x", "a", "x")])
            : ([T("a", column), T("b", "id"), T("x", "id")], [View(e, "v", $"SELECT a.{column}, x.id FROM a JOIN x", "a", "x")]);
        var r = Migrate(e, Side("now", viewInTheSource), Side("was", !viewInTheSource), ["a"], [("a", "was", "now")]);
        Assert.Contains("SELECT a.now, x.id FROM a JOIN x", r.Sql);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("fails", StringComparison.Ordinal));
    }

    /// <summary>
    /// A name the view gives is not the column of that name in a table that does not get it, however it is given; where it is read
    /// again the script may be wrong about it and says "if". The view stayed behind in its own form, and w, which was chosen, failed.
    /// </summary>
    [Theory]
    [InlineData("v", "SELECT a.amount AS total FROM a JOIN t ORDER BY total", true)]
    [InlineData("v", "SELECT a.amount total FROM a JOIN t", false)]
    [InlineData("v", "SELECT max(a.amount) total FROM a JOIN t", true)]
    [InlineData("v(total)", "SELECT a.amount FROM a JOIN t", false)]
    [InlineData("v", "SELECT s.total FROM (SELECT a.amount AS total FROM a) s JOIN t", true)]
    [InlineData("v", "SELECT s.total AS total FROM a AS s JOIN t AS u", true)]
    public void Sqlite_a_name_the_view_gives_is_no_certain_column(string name, string body, bool doubt)
    {
        const string e = "sqlite";
        ModelTable T(string table, params string[] columns) => Table(e, table, [.. columns.Select(c => Col(c, "INTEGER"))]) with { Definition = $"CREATE TABLE {table} ({string.Join(", ", columns.Select(c => c + " INTEGER"))})" };
        var given = View(e, "v", body, "a", "t") with { Definition = $"CREATE VIEW {name} AS {body}" };
        var r = Migrate(e, ([T("a", "id", "amount"), T("t", "id", "total")], [given, View(e, "w", "SELECT total FROM v", "v")]),
            ([T("a", "id", "gone"), T("t", "id")], [View(e, "v", "SELECT a.id FROM a JOIN t", "a", "t"), View(e, "w", "SELECT id FROM v", "v")]), ["a", "w"]);
        Assert.Contains($"{name} AS {body}", r.Sql);
        Assert.Equal(doubt ? ["main.v fails if its total is the one of main.t, which does not have it after this script."] : [], r.Warnings.Where(w => w.Contains("main.v fails", StringComparison.Ordinal)));
    }

    /// <summary>A column of the table itself stays a certain one beside a name the view gives, by the table's name or its alias.</summary>
    [Theory]
    [InlineData("SELECT t.total AS total FROM a JOIN t")]
    [InlineData("SELECT u.total AS total FROM a JOIN t u")]
    [InlineData("SELECT u.total AS total FROM a JOIN t AS u")]
    [InlineData("SELECT total FROM a JOIN t")]
    public void Sqlite_a_column_of_the_table_itself_is_a_certain_one(string body)
    {
        const string e = "sqlite";
        ModelTable T(string table, params string[] columns) => Table(e, table, [.. columns.Select(c => Col(c, "INTEGER"))]) with { Definition = $"CREATE TABLE {table} ({string.Join(", ", columns.Select(c => c + " INTEGER"))})" };
        var r = Migrate(e, ([T("a", "id", "now"), T("t", "id", "total")], [View(e, "v", body, "a", "t")]), ([T("a", "id", "was"), T("t", "id")], [View(e, "v", "SELECT a.was FROM a JOIN t", "a", "t")]), ["a"], [("a", "was", "now")]);
        Assert.Contains("main.v fails after this script: it reads main.t.total, which is not there then.", r.Warnings);
    }

    static ModelTable Ints(string table, params string[] columns) => Table("sqlite", table, [.. columns.Select(c => Col(c, "INTEGER"))]) with { Definition = $"CREATE TABLE {table} ({string.Join(", ", columns.Select(c => c + " INTEGER"))})" };

    /// <summary>`sum(total) AS total` reads the table's column: a select list does not see the names it gives. A view that works stays.</summary>
    [Fact]
    public void Sqlite_a_view_that_names_a_sum_like_its_column_reads_that_column()
    {
        const string e = "sqlite";
        var r = Migrate(e, ([Ints("t", "id", "total")], [View(e, "v", "SELECT sum(total) AS total FROM t", "t")]), ([Ints("t", "id", "x")], [View(e, "v", "SELECT sum(x) AS total FROM t", "t")]), ["t", "v"], dataLoss: false);
        Assert.Contains("main.v is left as it is: it reads main.t.total, and that table is left as it is.", r.Warnings);
        Assert.Empty(Statements(r, "VIEW"));
        // Nobody chose v, and w, which was chosen, reads it.
        var back = Migrate(e, ([Ints("a", "id", "k"), Ints("t", "id", "total")], [View(e, "v", "SELECT a.id, sum(total) AS total FROM a JOIN t", "a", "t"), View(e, "w", "SELECT id, total AS k FROM v", "v")]),
            ([Ints("a", "id", "gone"), Ints("t", "id", "x")], [View(e, "v", "SELECT a.id, sum(x) AS total FROM a JOIN t", "a", "t"), View(e, "w", "SELECT id FROM v", "v")]), ["a", "w"]);
        Assert.Contains("sum(x) AS total", back.Sql);
        Assert.DoesNotContain("sum(total)", back.Sql);
    }

    /// <summary>v0 cannot be helped by its old form, but v1 above it can, with the views that read it: that was not tried once v0 had failed.</summary>
    [Fact]
    public void Sqlite_a_view_goes_back_with_its_readers_though_one_under_it_could_not()
    {
        const string e = "sqlite";
        (ModelTable[], ModelModule[]) Side(bool source)
        {
            string[] more = source ? ["more"] : [];
            var a = Ints("a", "id") with { Uniques = source ? [new ModelKey { Name = "u", Columns = ["id"] }] : [], Definition = $"CREATE TABLE a (id INTEGER{(source ? " UNIQUE" : "")})" };
            var column = source ? "z" : "w";
            return ([a, Ints("b", "id"), Ints("t", "id", column)],
            [
                View(e, "x1", $"SELECT id{(source ? ", 1 AS more" : "")} FROM b", "b"), View(e, "y1", $"SELECT id{(source ? ", 1 AS more" : "")} FROM b", "b"), View(e, "y2", $"SELECT id{(source ? ", 1 AS more" : "")} FROM b", "b"),
                View(e, "v0", "SELECT a.id FROM a JOIN x1 JOIN y1 JOIN y2", "a", "x1", "y1", "y2"),
                View(e, "v1", $"SELECT v0.id, t.{column} AS k FROM v0 JOIN t", "v0", "t"), View(e, "v2", "SELECT k FROM v1", "v1"), View(e, "v3", "SELECT k FROM v1", "v1"),
            ]);
        }
        var r = Migrate(e, Side(true), Side(false), ["a", "y1", "y2"]);
        Assert.Contains("SELECT v0.id, t.w AS k FROM v0 JOIN t", r.Sql);
        Assert.DoesNotContain("t.z", r.Sql);
    }

    /// <summary>A view that goes with a dropped table is not there, though the source has a table of its name, which nobody chose.</summary>
    [Fact]
    public void Sqlite_a_view_that_goes_with_its_table_is_not_there_for_what_reads_it()
    {
        const string e = "sqlite";
        var v = View(e, "v", "SELECT a.id, x.id AS k FROM a JOIN x", "a", "x");
        var r = Migrate(e, ([Ints("a", "id", "now"), Ints("x", "id")], [v]), ([Ints("a", "id", "was"), Ints("d", "id")], [View(e, "x", "SELECT id FROM d", "d"), v]), ["a", "d"], [("a", "was", "now")]);
        Assert.Contains("main.v fails after this script: it reads main.x, which is not there then.", r.Warnings);
    }

    /// <summary>A table that a view of the same name takes the place of: what reads it stays.</summary>
    [Fact]
    public void Sqlite_a_view_stays_where_a_view_takes_the_place_of_its_table()
    {
        const string e = "sqlite";
        var v = View(e, "v", "SELECT x.id FROM x", "x");
        var (d, engine, schema) = Dialects[e];
        SchemaModel M(ModelTable[] tables, params ModelModule[] views) => new() { Engine = engine, ServerVersion = "3", MajorVersion = 3, Database = "db", Schemas = [schema], Tables = tables, Modules = views };
        var cmp = SchemaComparer.Compare(M([Ints("b", "id")], View(e, "x", "SELECT id FROM b", "b"), v), M([Ints("b", "id"), Ints("x", "id")], v), d);
        var r = new MigrationScriptBuilder(cmp).Build([.. cmp.Items.Where(i => i.Name == "x").Select(i => i.Key)], [], includeDataLoss: true, "-- h");
        Assert.Contains("CREATE VIEW x AS SELECT id FROM b", r.Sql);
        Assert.Contains("CREATE VIEW v AS SELECT x.id FROM x", r.Sql);
        Assert.True(r.Sql.IndexOf("DROP TABLE", StringComparison.Ordinal) < r.Sql.IndexOf("CREATE VIEW x", StringComparison.Ordinal));
        Assert.DoesNotContain(r.Warnings, w => w.Contains("dropped too", StringComparison.Ordinal) || w.Contains("will fail", StringComparison.Ordinal));
    }

    /// <summary>Of a doubt and a sure failure the script names the failure.</summary>
    [Fact]
    public void The_worst_a_chosen_view_meets_is_what_the_script_says()
    {
        const string e = "mssql";
        var r = Migrate(e, ([Table(e, "a", Col("id"))], [Bound("u", null, "a"), Bound("v", null, "a"), Bound("w", "SELECT u.id, v.id AS k FROM dbo.u JOIN dbo.v ON v.id = u.id", "u", "v")]),
            ([Table(e, "a", Col("id", "int")), Table(e, "d", Col("id"))], [Bound("u", "SELECT id FROM dbo.a", "a"), Bound("v", "SELECT a.id FROM dbo.a JOIN dbo.d ON d.id = a.id", "a", "d"), Bound("w", "SELECT id FROM dbo.u", "u")]), ["a", "d", "w"]);
        Assert.Contains("dbo.w fails after this script: it reads dbo.v, which is not there then.", r.Warnings);
    }

    /// <summary>v computes `year` itself from another table: t, left as it is without its new column of that name, does not hold v back.</summary>
    [Theory]
    [InlineData("year", "EXTRACT(YEAR FROM `db`.`a`.`made`)")]
    [InlineData("day", "TIMESTAMPDIFF(DAY, `db`.`a`.`made`, NOW())")]
    [InlineData("date", "CONVERT(`db`.`a`.`made`, DATE)")]
    public void Tidb_a_unit_named_like_the_column_does_not_hold_a_view_back(string column, string value)
    {
        const string e = "tidb";
        ModelTable T(string x, params ModelColumn[] more) => Clustered(x) with { Columns = [.. Clustered(x).Columns, .. more] };
        var a = Table(e, "a", Col("id"), Col("made", "datetime"));
        var v = View(e, "v", $"SELECT {value} AS `{column}` FROM `db`.`a` JOIN `db`.`t`", "a", "t");
        var r = Migrate(e, ([T("z", Col(column)), a], [v]), ([T("x"), a], []), ["t", "v"], [("t", "x", "z")]);
        Assert.Contains(r.Warnings, w => w.StartsWith("db.t ", StringComparison.Ordinal)); // t is left as it is
        Assert.Contains($"{value} AS `{column}`", r.Sql);
        Assert.DoesNotContain(r.Warnings, w => w.StartsWith("db.v is ", StringComparison.Ordinal));
    }

    /// <summary>
    /// v, which nobody chose, reads t.x only in the source, and t does not get it: v goes back to its own form, or the script fails and is
    /// rolled back. A column whose method is called and one behind TOP are reads too, a unit of that name is none.
    /// </summary>
    [Theory]
    [InlineData("doc", "SELECT a.id, t.doc.value('(/r/x)[1]', 'int') AS k FROM dbo.a JOIN dbo.t ON t.id = a.id", true)]
    [InlineData("total", "SELECT TOP 100 PERCENT total, a.id FROM dbo.a JOIN dbo.t ON t.id = a.id ORDER BY total", true)]
    [InlineData("total", "SELECT a.id, x.v FROM dbo.a JOIN dbo.t ON t.id = a.id CROSS APPLY (VALUES (t.id), (t.total)) x(v)", true)]
    [InlineData("item", "SELECT a.id, item.n FROM dbo.a JOIN dbo.t ON t.id = a.id CROSS APPLY (VALUES (a.id)) item(n)", false)]
    [InlineData("xml", "SELECT a.id, (SELECT b.id FROM dbo.a AS b WHERE b.id = a.id FOR XML PATH('')) AS k FROM dbo.a JOIN dbo.t ON t.id = a.id", false)]
    [InlineData("year", "SELECT a.id, DATEPART(year, a.made) AS year FROM dbo.a JOIN dbo.t ON t.id = a.id", false)]
    [InlineData("category", "SELECT a.id, c.name FROM dbo.a JOIN dbo.t ON t.id = a.id JOIN dbo.category AS c ON c.id = t.id", false)]
    public void A_schema_bound_view_goes_back_only_where_its_new_form_reads_the_column(string column, string body, bool goesBack)
    {
        const string e = "mssql";
        ModelTable Category() => Table(e, "category", Col("id", "int"), Col("name"));
        string[] reads = column == "category" ? ["a", "t", "category"] : ["a", "t"];
        var r = Migrate(e, ([Table(e, "a", Col("id", "bigint"), Col("made", "date")), Table(e, "t", Col("id", "int"), Col(column)), Category()], [Bound("v", body, reads), Bound("w", "SELECT v.* FROM dbo.v", "v")]),
            ([Table(e, "a", Col("id", "int"), Col("made", "date")), Table(e, "t", Col("id", "int")), Category()], [Bound("v", "SELECT a.id FROM dbo.a JOIN dbo.t ON t.id = a.id", "a", "t"), Bound("w", "SELECT v.id FROM dbo.v", "v")]), ["a", "w"]);
        Assert.Equal(!goesBack, r.Sql.Contains(body, StringComparison.Ordinal));
        Assert.Equal(goesBack, r.Sql.Contains("SCHEMABINDING AS SELECT a.id FROM dbo.a", StringComparison.Ordinal));
    }

    /// <summary>A chosen view that is left as it is and comes back with its table is named once to what reads it.</summary>
    [Fact]
    public void Sqlite_says_once_that_a_view_is_left_as_it_is()
    {
        const string e = "sqlite";
        ModelTable T(string table, params string[] columns) => Table(e, table, [.. columns.Select(c => Col(c, "INTEGER"))]) with { Definition = $"CREATE TABLE {table} ({string.Join(", ", columns.Select(c => c + " INTEGER"))})" };
        // a gets a key and is built again, so v goes with it and comes back.
        var a = T("a", "id") with { Definition = "CREATE TABLE a (id INTEGER UNIQUE)", Uniques = [new ModelKey { Name = "u", Columns = ["id"] }] };
        var r = Migrate(e, ([a, T("t", "id", "z")], [View(e, "v", "SELECT a.id, t.z FROM a JOIN t", "a", "t"), View(e, "w", "SELECT id FROM v", "v")]),
            ([T("a", "id"), T("t", "id", "x")], [View(e, "v", "SELECT a.id, t.x FROM a JOIN t", "a", "t"), View(e, "w", "SELECT id, id AS b FROM v", "v")]), ["a", "t", "v", "w"], dataLoss: false);
        Assert.Equal("main.w fails if it needs the new form of main.v, which is left as it is.", Assert.Single(r.Warnings, w => w.StartsWith("main.w fails", StringComparison.Ordinal)));
    }

    /// <summary>The column of a JSON path (`doc#>>'{k}'`) is one the view reads, though `#` may be part of a name elsewhere.</summary>
    [Fact]
    public void A_column_in_front_of_a_json_path_is_one_a_view_reads()
    {
        const string e = "pg";
        var r = Migrate(e, ([Table(e, "a", Col("id")), Table(e, "t", Col("id"), Col("doc", "jsonb"))], [View(e, "v", "SELECT a.id, t.doc#>>'{k}' AS k FROM a JOIN t ON true", "a", "t")]),
            ([Table(e, "a", Col("id", "integer")), Table(e, "t", Col("id"))], [View(e, "v", "SELECT a.id FROM a JOIN t ON true", "a", "t")]), ["a"]);
        Assert.Contains("SELECT a.id FROM a JOIN t ON true", r.Sql);
        Assert.DoesNotContain("doc#>>", r.Sql);
    }

    /// <summary>Of two missing columns the first was one another table has, and the second was never looked at.</summary>
    [Fact]
    public void A_view_that_reads_two_columns_a_left_out_table_does_not_get_is_judged_by_the_certain_one()
    {
        var o = Table("tidb", "o", Col("a"));
        ModelTable T(params string[] more) => Clustered("z") with { Columns = [.. Clustered("z").Columns, .. more.Select(m => Col(m))] };
        var r = Migrate("tidb", ([T("a", "b"), o], [View("tidb", "v", "select `o`.`a` AS `a`, `t`.`b` AS `b` from `db`.`o` join `db`.`t`", "o", "t")]), ([Clustered("x"), o], []), ["t", "v"], [("t", "x", "z")]);
        Assert.Empty(Statements(r, "VIEW v"));
        Assert.Contains("db.v is not created: it reads db.t.b, and that table is left as it is.", r.Warnings);
    }

    /// <summary>A key keeps the name of its referenced column as it was typed: `REFERENCES p (ID)` is a key to `id`, and was dropped for good.</summary>
    [Theory]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("mssql")]
    public void A_key_that_spells_its_column_in_another_case_comes_back(string engine)
    {
        ModelTable P(string column, params string[] more) => Table(engine, "p", Col(column), Col("n")) with { Uniques = [new ModelKey { Name = "u", Columns = [column, .. more] }] };
        var c = Table(engine, "c", Col("a")) with { Fks = [Fk(engine, "fk_p", "a", "p", "ID")] };
        // The unique key on p changes, so c's key goes and comes back; then with p.id renamed as well.
        var r = Migrate(engine, ([P("id", "n"), c], []), ([P("id"), c], []), ["p"]);
        Assert.Equal(2, Statements(r, "fk_p").Length);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("fk_p", StringComparison.Ordinal));
        var renamed = Migrate(engine, ([P("no", "n"), c], []), ([P("id"), c], []), ["p"], [("p", "id", "no")]);
        Assert.Contains(Dialects[engine].D.AddFk(c, Fk(engine, "fk_p", "a", "p", "no")).Trim(), Statements(renamed, "fk_p").Last());
        // A new key of that spelling.
        var added = Migrate(engine, ([P("id"), c], []), ([P("id"), c with { Fks = [] }], []), ["c"]);
        Assert.Single(Statements(added, "fk_p"));
        Assert.DoesNotContain(added.Warnings, w => w.Contains("fk_p", StringComparison.Ordinal));
    }

    /// <summary>One column on MySQL and TiDB: `id` was dropped with its values, and `ID` added empty.</summary>
    [Theory]
    [InlineData("mysql")]
    [InlineData("tidb")]
    [InlineData("pg")]
    public void A_column_whose_name_differs_only_in_case_is_the_same_one_where_the_server_says_so(string engine)
    {
        ModelTable T(string id, string type) => Table(engine, "t", Col(id, type), Col("k") with { Computed = "id + 1", Persisted = true, Uses = [id] }) with { Uniques = [new ModelKey { Name = "u", Columns = [id] }] };
        var changed = Migrate(engine, ([T("ID", "bigint")], []), ([T("id", "int")], []), ["t"]);
        Assert.Equal(engine == "pg", changed.Sql.Contains("DROP COLUMN \"id\"", StringComparison.Ordinal));
        if (engine == "pg") return;
        Assert.DoesNotContain("COLUMN `id`", changed.Sql, StringComparison.Ordinal);
        Assert.Contains("MODIFY COLUMN `ID` bigint", changed.Sql, StringComparison.Ordinal);
        Assert.Empty(Statements(Migrate(engine, ([T("ID", "int")], []), ([T("id", "int")], []), ["t"]), "`t`"));
    }

    /// <summary>dbo.Orders and dbo.orders on a case-sensitive SQL Server database: no script could be made for any object there.</summary>
    [Fact]
    public void Two_tables_whose_names_differ_only_in_case_do_not_stop_a_script()
    {
        ModelTable[] both = [Table("mssql", "Orders", Col("id")), Table("mssql", "orders", Col("no"))];
        ModelModule[] views = [View("mssql", "Report", "SELECT id FROM dbo.Orders", "Orders"), View("mssql", "report", "SELECT no FROM dbo.orders", "orders")];
        var r = Migrate("mssql", ([.. both, Table("mssql", "t", Col("id"), Col("z"))], views), ([.. both, Table("mssql", "t", Col("id"))], views), ["t"]);
        Assert.NotEmpty(Statements(r, "[z]"));
    }

    /// <summary>The key of a table that is not chosen, to a column that goes: it was dropped, and the ADD of it failed.</summary>
    [Theory]
    [MemberData(nameof(WithForeignKeySteps))]
    public void A_key_to_a_dropped_column_goes_with_it_and_the_script_says_so(string engine)
    {
        var c = Table(engine, "c", Col("a")) with { Fks = [Fk(engine, "fk_t", "a", "t", "x")] };
        var t = Table(engine, "t", Col("id"), Col("x")) with { Uniques = [new ModelKey { Name = "u", Columns = ["x"] }] };
        var r = Migrate(engine, ([Table(engine, "t", Col("id")), c], []), ([t, c], []), ["t"]);
        Assert.Contains("DROP", Assert.Single(Statements(r, "fk_t")));
        Assert.Contains(r.Warnings, w => w.StartsWith($"Foreign key fk_t on {Dialects[engine].Schema}.c is dropped and not added again: it references {Dialects[engine].Schema}.t.x", StringComparison.Ordinal));
    }

    /// <summary>A chosen table's new key to a column of a table that differs and is not chosen: its ADD failed as the last step but the views.</summary>
    [Theory]
    [MemberData(nameof(WithForeignKeySteps))]
    public void A_key_to_a_column_a_table_that_was_not_chosen_does_not_have_is_not_added(string engine)
    {
        var c = Table(engine, "c", Col("a"));
        var r = Migrate(engine, ([Table(engine, "t", Col("id"), Col("z")), c with { Fks = [Fk(engine, "fk_t", "a", "t", "z")] }], []), ([Table(engine, "t", Col("id")), c], []), ["c"]);
        Assert.Empty(Statements(r, "fk_t"));
        Assert.Contains(r.Warnings, w => w.Contains($"fk_t on {Dialects[engine].Schema}.c is not added: it references {Dialects[engine].Schema}.t.z, which is not there after this script", StringComparison.Ordinal));
    }

    /// <summary>A key that is not in the way of a rename stays, and one that has to go and come back does so under the new name.</summary>
    [Theory]
    [MemberData(nameof(WithForeignKeySteps))]
    public void A_key_of_a_table_that_was_not_chosen_comes_back_under_the_renamed_column(string engine)
    {
        ModelTable T(string column, string key) => Table(engine, "t", Col("id"), Col(column)) with { Uniques = [new ModelKey { Name = key, Columns = [column] }] };
        ModelTable C(string column) => Table(engine, "c", Col("a")) with { Fks = [Fk(engine, "fk_t", "a", "t", column)] };
        var r = Migrate(engine, ([T("y", "u2"), C("y")], []), ([T("x", "u1"), C("x")], []), ["t"], [("t", "x", "y")]);
        var steps = Statements(r, "fk_t");
        Assert.Equal(2, steps.Length);
        var q = Dialects[engine].D;
        Assert.Contains(q.AddFk(C("y"), C("y").Fks[0]).Trim(), steps[1]);
    }
}
