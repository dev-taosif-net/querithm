using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Providers.ClickHouse;

namespace Querithm.Tests;

/// <summary>
/// Phase D5: find usages and rename on ClickHouse tokens — queries under ClickHouse's rules (exact names, backticks and
/// double quotes), the headers the server stores for views, materialized views and dictionaries, dictGet's string argument,
/// and the rename script's statements. The texts are in the form <c>system.tables.create_table_query</c> gives them (26.8).
/// </summary>
public class ClickHouseReferenceTests
{
    static readonly IReferenceFinder F = new ClickHouseProvider().References!;
    static readonly IRenameScripts D = new ClickHouseProvider().RenameScripts!;

    static RefContext Ctx(string schema = "db") => new()
    {
        DefaultSchema = schema,
        Columns = (s, t) => (s, t) switch
        {
            ("db", "src") => ["id", "a", "b"],
            ("db", "tgt") => ["id", "a"],
            ("db", "T") => ["X"],
            ("db", "t") => ["x"],
            _ => null,
        },
        SchemasOf = n => n is "src" or "tgt" or "T" or "t" or "d" or "v" or "mv" ? ["db"] : [],
    };

    // ---- review of lead review 2: every place a dictionary reads a column, on tokens ----

    [Theory]
    // A QUERY source and an attribute of that name (the query selects *).
    [InlineData("CREATE DICTIONARY db.d (k UInt64, a String) PRIMARY KEY k SOURCE(CLICKHOUSE(QUERY 'SELECT * FROM db.src')) LAYOUT(FLAT()) LIFETIME(0)", "a", true)]
    // An attribute's EXPRESSION reads it.
    [InlineData("CREATE DICTIONARY db.d (id UInt64, x2 Float64 EXPRESSION b * 2) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LAYOUT(FLAT()) LIFETIME(0)", "b", true)]
    // UPDATE_FIELD and WHERE strings name it.
    [InlineData("CREATE DICTIONARY db.d (id UInt64) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db' UPDATE_FIELD 'a')) LAYOUT(FLAT()) LIFETIME(0)", "a", true)]
    [InlineData("CREATE DICTIONARY db.d (id UInt64) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db' WHERE 'b > 0')) LAYOUT(FLAT()) LIFETIME(0)", "b", true)]
    // Names that are SOURCE keys or another column's are not the column.
    [InlineData("CREATE DICTIONARY db.d (id UInt64, a String) PRIMARY KEY id SOURCE(CLICKHOUSE(HOST 'h' USER 'u' TABLE 'src' DB 'db')) LAYOUT(FLAT()) LIFETIME(0)", "b", false)]
    // A dictionary that loads another table never reads it.
    [InlineData("CREATE DICTIONARY db.d (id UInt64, a String) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'tgt' DB 'db')) LAYOUT(FLAT()) LIFETIME(0)", "a", false)]
    // Review round 3: a type name, LIFETIME's MAX, an ON CLUSTER name and SOURCE's TABLE / USER values are not columns.
    [InlineData("CREATE DICTIONARY db.d (id UInt64, d Date) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LAYOUT(FLAT()) LIFETIME(0)", "Date", false)]
    [InlineData("CREATE DICTIONARY db.d (id UInt64) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LAYOUT(FLAT()) LIFETIME(MIN 0 MAX 1000)", "MAX", false)]
    [InlineData("CREATE DICTIONARY db.d ON CLUSTER c (id UInt64) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LAYOUT(FLAT()) LIFETIME(0)", "c", false)]
    [InlineData("CREATE DICTIONARY db.d (id UInt64) PRIMARY KEY id SOURCE(CLICKHOUSE(USER 'default' TABLE 'src' DB 'db')) LAYOUT(FLAT()) LIFETIME(0)", "default", false)]
    // RANGE(MIN … MAX …) reads its columns.
    [InlineData("CREATE DICTIONARY db.d (id UInt64, a Date, b Date) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LAYOUT(RANGE_HASHED()) RANGE(MIN a MAX b) LIFETIME(0)", "b", true)]
    // Verification review: a parenthesised PRIMARY KEY list.
    [InlineData("CREATE DICTIONARY db.d (x UInt64, b String) PRIMARY KEY (a, b) SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LAYOUT(COMPLEX_KEY_HASHED()) LIFETIME(0)", "a", true)]
    public void A_dictionary_reads_a_source_column_wherever_it_names_it(string sql, string column, bool reads) =>
        Assert.Equal(reads, Hits(sql, Column("src", column)).Count > 0);

    [Fact]
    public void A_dictionary_query_names_its_table_and_its_text_is_never_rewritten()
    {
        const string sql = "CREATE DICTIONARY db.d (k UInt64, a String) PRIMARY KEY k SOURCE(CLICKHOUSE(QUERY 'SELECT k, a FROM db.src')) LAYOUT(FLAT()) LIFETIME(0)";
        var hit = Assert.Single(F.Find(sql, Table("src"), Ctx()).Hits);
        Assert.Equal(RefConfidence.Possible, hit.Confidence);
        var original = sql.Substring(hit.Offset, hit.Length);
        Assert.StartsWith("'SELECT", original);
        Assert.True(hit.NotRenamed); // listed, never rewritten: a rename that includes it is refused with the reason
        // Verification review: an INVALIDATE_QUERY string naming the table is listed too, never rewritten.
        const string invalidate = "CREATE DICTIONARY db.d (k UInt64) PRIMARY KEY k SOURCE(CLICKHOUSE(TABLE 'src' DB 'db' INVALIDATE_QUERY 'SELECT max(k) FROM db.src')) LAYOUT(FLAT()) LIFETIME(0)";
        var hitsInv = F.Find(invalidate, Table("src"), Ctx()).Hits;
        Assert.Equal(2, hitsInv.Count);
        Assert.Single(hitsInv, h => h.NotRenamed && invalidate.Substring(h.Offset, h.Length).StartsWith("'SELECT max", StringComparison.Ordinal));
        Assert.Equal("'db.d2'", F.Rename("'db.d'", "d2")); // a name in a string is still renamed, whatever its characters
        Assert.Equal("'db.n2'", F.Rename("'db.my-join'", "n2"));
        Assert.Equal("'db.বিক্রয়২'", F.Rename("'db.বিক্রয়'", "বিক্রয়২"));
    }

    static RefTarget Table(string table) => new(RefKind.Table, "db", table);
    static RefTarget Column(string table, string column) => new(RefKind.Column, "db", table, column);

    static List<(int Offset, RefConfidence Confidence)> Hits(string sql, RefTarget target) =>
        F.Find(sql, target, Ctx()).Hits.Select(h => (h.Offset, h.Confidence)).ToList();

    static int At(string sql, string part, int nth = 0, int add = 0)
    {
        var at = -1;
        for (var k = 0; k <= nth; k++) at = sql.IndexOf(part, at + 1, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{part}' #{nth} not in the text");
        return at + add;
    }

    // ---------------------------------------------------------------------------------------------- queries

    // QA 2026-12-09: `default` is ClickHouse's standard database and the server stores view queries qualified with it, but the
    // word also ends a FROM item in the shared rules: `default.t` was no reference at all.
    [Theory]
    [InlineData("SELECT a FROM default.t", "default.t", 8)]
    [InlineData("CREATE VIEW default.v (`x` UInt64) AS SELECT t.x FROM default.t", "default.t", 8)]
    [InlineData("INSERT INTO default.t (x) VALUES (1)", "default.t", 8)]
    [InlineData("SELECT 1 FROM default.src AS s JOIN default.t ON s.id = t.x", "default.t", 8)]
    public void A_name_qualified_with_the_default_database_is_found(string sql, string part, int add)
    {
        var target = new RefTarget(RefKind.Table, "default", "t");
        var ctx = new RefContext
        {
            DefaultSchema = "default",
            Columns = (s, t) => (s, t) switch { ("default", "t") => ["x"], ("default", "src") => ["id"], _ => null },
            SchemasOf = n => n is "t" or "src" or "v" ? ["default"] : [],
        };
        Assert.Contains((At(sql, part, 0, add), RefConfidence.Exact), F.Find(sql, target, ctx).Hits.Select(h => (h.Offset, h.Confidence)));
    }

    [Fact]
    public void Tables_and_columns_through_aliases_and_database_qualified_names()
    {
        const string sql = "SELECT s.a, src.b, t.a FROM db.src AS s JOIN tgt t ON s.id = t.id WHERE a > 1";
        Assert.Equal([(At(sql, "db.src", 0, 3), RefConfidence.Exact)], Hits(sql, Table("src")));
        Assert.Equal([(At(sql, "tgt t"), RefConfidence.Exact)], Hits(sql, Table("tgt")));
        var a = Hits(sql, Column("src", "a"));
        Assert.Contains((At(sql, "s.a", 0, 2), RefConfidence.Exact), a);
        Assert.DoesNotContain(a, h => h.Offset == At(sql, "t.a", 0, 2));
        var ta = Hits(sql, Column("tgt", "a"));
        Assert.Contains((At(sql, "t.a", 0, 2), RefConfidence.Exact), ta);
        Assert.DoesNotContain(ta, h => h.Offset == At(sql, "s.a", 0, 2));
        // The bare a in WHERE: both tables have one, so it is at most possible for each.
        Assert.DoesNotContain((At(sql, "a >"), RefConfidence.Exact), a.Concat(ta));
    }

    [Fact]
    public void Names_are_case_sensitive_T_is_not_t()
    {
        const string sql = "SELECT X FROM T; SELECT x FROM t; SELECT X FROM db.T";
        Assert.Equal([(At(sql, "FROM T", 0, 5), RefConfidence.Exact), (At(sql, "db.T", 0, 3), RefConfidence.Exact)], Hits(sql, Table("T")));
        Assert.Equal([(At(sql, "FROM t", 0, 5), RefConfidence.Exact)], Hits(sql, Table("t")));
        Assert.Equal([(At(sql, "SELECT X", 0, 7), RefConfidence.Exact), (At(sql, "SELECT X", 1, 7), RefConfidence.Exact)], Hits(sql, Column("T", "X")));
        Assert.Equal([(At(sql, "SELECT x", 0, 7), RefConfidence.Exact)], Hits(sql, Column("t", "x")));
        Assert.Empty(Hits(sql, Column("T", "x")));
    }

    [Fact]
    public void Backtick_and_double_quoted_names_are_the_name()
    {
        const string sql = "SELECT `a` FROM `src`; SELECT \"a\" FROM \"db\".\"src\"";
        Assert.Equal([(At(sql, "`src`"), RefConfidence.Exact), (At(sql, "\"src\""), RefConfidence.Exact)], Hits(sql, Table("src")));
        Assert.Equal([(At(sql, "`a`"), RefConfidence.Exact), (At(sql, "\"a\""), RefConfidence.Exact)], Hits(sql, Column("src", "a")));
    }

    [Fact]
    public void Strings_and_comments_are_never_matched()
    {
        const string sql = "SELECT 'src', a -- src a\nFROM src /* src a */ # src\nWHERE b = 'a'";
        Assert.Equal([(At(sql, "FROM src", 0, 5), RefConfidence.Exact)], Hits(sql, Table("src")));
        Assert.Equal([(At(sql, ", a", 0, 2), RefConfidence.Exact)], Hits(sql, Column("src", "a")));
    }

    // ---------------------------------------------------------------------------------------------- stored headers

    const string View = "CREATE VIEW db.v (`id` UInt64, `a` String) AS SELECT id, a FROM db.src WHERE b > 0";

    [Fact]
    public void A_views_own_column_list_is_not_a_use_of_the_table_it_reads()
    {
        Assert.Equal([(At(View, "id, a", 0, 4), RefConfidence.Exact)], Hits(View, Column("src", "a")));
        Assert.Equal([(At(View, "db.src", 0, 3), RefConfidence.Exact)], Hits(View, Table("src")));
        var self = Assert.Single(F.Find(View, new RefTarget(RefKind.View, "db", "v"), Ctx()).Hits);
        Assert.True(self.Definition);
        Assert.Equal(At(View, "db.v", 0, 3), self.Offset);
        // The select item a is bare: a column rename writes `new AS a` there (the view keeps its output column).
        Assert.Contains(At(View, "id, a", 0, 4), F.UnaliasedSelectItems(View, [At(View, "id, a", 0, 4)]));
    }

    const string Mv = "CREATE MATERIALIZED VIEW db.mv TO db.tgt (`id` UInt64, `a` String) AS SELECT id, a FROM db.src";
    const string MvInner = "CREATE MATERIALIZED VIEW db.mvi (`id` UInt64, `b` Int32) ENGINE = MergeTree ORDER BY id SETTINGS index_granularity = 8192 AS SELECT id, b FROM db.src";

    [Fact]
    public void A_materialized_views_TO_table_and_the_columns_it_writes_are_references()
    {
        Assert.Equal([(At(Mv, "db.tgt", 0, 3), RefConfidence.Exact)], Hits(Mv, Table("tgt")));
        Assert.Equal([(At(Mv, "db.src", 0, 3), RefConfidence.Exact)], Hits(Mv, Table("src")));
        Assert.Equal([(At(Mv, "`a`"), RefConfidence.Exact)], Hits(Mv, Column("tgt", "a")));
        Assert.Equal([(At(Mv, "id, a", 0, 4), RefConfidence.Exact)], Hits(Mv, Column("src", "a")));
        var self = Assert.Single(F.Find(Mv, new RefTarget(RefKind.View, "db", "mv"), Ctx()).Hits);
        Assert.True(self.Definition);
        // The inner table's engine keys are the view's own columns, not the source's.
        Assert.Equal([(At(MvInner, "SELECT id", 0, 7), RefConfidence.Exact)], Hits(MvInner, Column("src", "id")));
    }

    /// <summary>Review round 1: a refreshable view stores REFRESH … [DEPENDS ON …] before TO (measured on 26.8).</summary>
    [Fact]
    public void A_refreshable_materialized_views_TO_table_and_DEPENDS_ON_are_references()
    {
        const string rmv = "CREATE MATERIALIZED VIEW db.rmv REFRESH EVERY 1 HOUR DEPENDS ON db.mv TO db.tgt (`id` UInt64, `a` String) DEFINER = querithm SQL SECURITY DEFINER AS SELECT id, a FROM db.src";
        Assert.Equal([(At(rmv, "db.tgt", 0, 3), RefConfidence.Exact)], Hits(rmv, Table("tgt")));
        Assert.Equal([(At(rmv, "`a`"), RefConfidence.Exact)], Hits(rmv, Column("tgt", "a")));
        Assert.Equal([(At(rmv, "id, a", 0, 4), RefConfidence.Exact)], Hits(rmv, Column("src", "a")));
        var dep = new RefTarget(RefKind.View, "db", "mv");
        Assert.Equal([(At(rmv, "db.mv", 0, 3), RefConfidence.Exact)], Hits(rmv, dep));
        Assert.Equal(dep, F.TargetAt(rmv, At(rmv, "db.mv", 0, 4), Ctx()));
        Assert.Contains("writes into db.tgt", F.RenameRefusal(rmv, "db.rmv", Table("tgt"), F.Find(rmv, Table("tgt"), Ctx()).Hits));
        Assert.Contains("DEPENDS ON", F.RenameRefusal(rmv, "db.rmv", dep, F.Find(rmv, dep, Ctx()).Hits));
        Assert.Null(F.RenameRefusal(rmv, "db.rmv", Table("src"), F.Find(rmv, Table("src"), Ctx()).Hits));
        Assert.Equal("ALTER TABLE db.rmv MODIFY QUERY\nSELECT id, a FROM db.src2;",
            D.CreateModule(new ModelModule { Schema = "db", Name = "rmv", Kind = ModuleKind.View, Definition = rmv.Replace("db.src", "db.src2") }, 26));
    }

    [Fact]
    public void A_dictionary_reads_its_source_table_from_string_arguments()
    {
        const string dict = "CREATE DICTIONARY db.d (`id` UInt64, `a` String) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db' USER 'u' PASSWORD '[HIDDEN]')) LIFETIME(MIN 0 MAX 0) LAYOUT(FLAT())";
        Assert.Equal([(At(dict, "'src'"), RefConfidence.Exact)], Hits(dict, Table("src")));
        var self = Assert.Single(F.Find(dict, Table("d"), Ctx()).Hits);
        Assert.True(self.Definition);
        // Without DB the database is not written: possible.
        var noDb = dict.Replace(" DB 'db'", "");
        var hit = Assert.Single(F.Find(noDb, Table("src"), Ctx()).Hits);
        Assert.Equal((At(noDb, "'src'"), RefConfidence.Possible), (hit.Offset, hit.Confidence));
        Assert.Contains("DB", hit.Reason);
        // The attributes come from source columns of the same name: possible (renaming them renames the attribute).
        Assert.Equal([(At(dict, "`a`"), RefConfidence.Possible)], Hits(dict, Column("src", "a")));
        Assert.Equal([(At(dict, "`id`"), RefConfidence.Possible), (At(dict, "KEY id", 0, 4), RefConfidence.Possible)], Hits(dict, Column("src", "id")));
        // Another table of the same name elsewhere is not this one.
        Assert.Empty(Hits(dict.Replace("DB 'db'", "DB 'other'"), Table("src")));
        Assert.Empty(Hits(dict, Table("tgt")));
    }

    [Fact]
    public void DictGet_names_a_dictionary_in_a_string_or_as_an_identifier()
    {
        const string sql = "SELECT dictGet('db.d', 'a', id), dictGetOrDefault(db.d, 'a', id, ''), dictHas('d', id), dictGet('other.d', 'a', id), 'd' FROM db.src, dictionary('db.d')";
        Assert.Equal([(At(sql, "'db.d'"), RefConfidence.Exact), (At(sql, "db.d,", 0, 3), RefConfidence.Exact), (At(sql, "'d', id"), RefConfidence.Exact), (At(sql, "'db.d'", 1), RefConfidence.Exact)],
            Hits(sql, Table("d")));
        // A column of the same name as the dictionary is not its identifier argument.
        Assert.Empty(Hits(sql, Column("src", "d")));
    }

    /// <summary>OPEN-ITEMS 2026-12-09: a lambda's parameter hides a column of its name; it was found, and renamed, as the column.</summary>
    [Fact]
    public void A_lambdas_parameter_is_not_a_column()
    {
        const string sql = "SELECT a, arrayMap(a -> a + b, arr), arrayMap((x, a) -> arrayFilter(b -> b > a, x), l1, l2), arrayMap(x -> -a, arr), a, src.a FROM db.src";
        Assert.Equal([(At(sql, "a,"), RefConfidence.Exact), (At(sql, "-a", 0, 1), RefConfidence.Exact), (At(sql, "a, src"), RefConfidence.Exact), (At(sql, "src.a", 0, 4), RefConfidence.Exact)],
            Hits(sql, Column("src", "a")));
        Assert.Equal([(At(sql, "+ b", 0, 2), RefConfidence.Exact)], Hits(sql, Column("src", "b")));
        Assert.Null(F.TargetAt(sql, At(sql, "a + b"), Ctx()));
        Assert.Equal(Column("src", "b"), F.TargetAt(sql, At(sql, "+ b", 0, 2), Ctx()));
        // Named before the query: its parameters end at the alias.
        const string named = "WITH (a, b) -> a + b AS f SELECT f(a, b) FROM db.src";
        Assert.Equal([(At(named, "f(a", 0, 2), RefConfidence.Exact)], Hits(named, Column("src", "a")));
    }

    /// <summary>OPEN-ITEMS 2026-12-09: joinGet names the Join table's column in a string.</summary>
    [Fact]
    public void JoinGet_names_its_tables_column_in_a_string()
    {
        const string sql = "SELECT joinGet('db.tgt', 'a', id), joinGetOrNull('tgt', 'a', id), joinGet('db.src', 'a', id), dictGet('db.tgt', 'a', id), 'a' FROM db.t";
        Assert.Equal([(At(sql, "'a'"), RefConfidence.Exact), (At(sql, "'a'", 1), RefConfidence.Exact)], Hits(sql, Column("tgt", "a")));
        Assert.Equal(2, Hits(sql, Table("tgt")).Count(h => h.Offset < At(sql, "dictGet")));
        Assert.Equal("'a2'", F.Rename("'a'", "a2"));
    }

    // ---------------------------------------------------------------------------------------------- target at cursor

    [Fact]
    public void The_target_at_the_cursor_in_headers_and_dictionary_names()
    {
        Assert.Equal(Table("tgt"), F.TargetAt(Mv, At(Mv, "tgt"), Ctx()));
        Assert.Equal(Column("tgt", "a"), F.TargetAt(Mv, At(Mv, "`a`", 0, 1), Ctx()));
        Assert.Equal(new RefTarget(RefKind.View, "db", "mv"), F.TargetAt(Mv, At(Mv, "mv"), Ctx()));
        Assert.Equal(Table("src"), F.TargetAt(Mv, At(Mv, "src"), Ctx()));
        Assert.Null(F.TargetAt(MvInner, At(MvInner, "ORDER BY id", 0, 9), Ctx()));
        Assert.Null(F.TargetAt(View, At(View, "`a`", 0, 1), Ctx()));
        const string sql = "SELECT dictGet('db.d', 'a', id) FROM db.src";
        Assert.Equal(Table("d"), F.TargetAt(sql, At(sql, "db.d", 0, 3), Ctx()));
        Assert.Null(F.TargetAt(sql, At(sql, "'a'", 0, 1), Ctx()));
        const string dict = "CREATE DICTIONARY db.d (`id` UInt64) PRIMARY KEY id SOURCE(CLICKHOUSE(TABLE 'src' DB 'db')) LIFETIME(0) LAYOUT(FLAT())";
        Assert.Equal(Table("src"), F.TargetAt(dict, At(dict, "src", 0, 1), Ctx()));
        Assert.Equal(Table("d"), F.TargetAt(dict, At(dict, "db.d", 0, 3), Ctx()));
    }

    // ---------------------------------------------------------------------------------------------- renames

    [Fact]
    public void Rename_writes_names_bare_or_in_backticks_and_strings_as_the_server_reads_them()
    {
        Assert.Equal("b", F.Rename("a", "b"));
        Assert.Equal("`b`", F.Rename("`a`", "b"));
        Assert.Equal("`b`", F.Rename("\"a\"", "b"));
        Assert.Equal("`order`", F.Rename("a", "order"));
        Assert.Equal("`two words`", F.Rename("a", "two words"));
        Assert.Equal("Big", F.Rename("a", "Big")); // case is kept, never folded
        // Strings: the database part stays; the name is written as is (dictGet('db.`x`') would name a dictionary `x`).
        Assert.Equal("'db.d2'", F.Rename("'db.d'", "d2"));
        Assert.Equal("'two words'", F.Rename("'src'", "two words"));
        Assert.Equal("'o\\'k'", F.Rename("'src'", "o'k"));
        // The server splits a string at its first dot: a dotted new name needs the database part (review round 1).
        Assert.Equal("'db.a.b'", F.Rename("'db.d'", "a.b"));
        Assert.Throws<ArgumentException>(() => F.Rename("'d'", "a.b"));
        Assert.Throws<ArgumentException>(() => F.Rename("a", "x\0"));
        Assert.False(F.ServerTracked(View, ObjectKind.View));
    }

    [Fact]
    public void A_rename_is_refused_where_a_materialized_view_writes_into_it_or_a_live_view_reads_it()
    {
        RefHit[] HitsOf(string def, RefTarget t) => F.Find(def, t, Ctx()).Hits.ToArray();
        var toTable = F.RenameRefusal(Mv, "db.mv", Table("tgt"), HitsOf(Mv, Table("tgt")));
        Assert.Contains("writes into db.tgt", toTable);
        var toColumn = F.RenameRefusal(Mv, "db.mv", Column("tgt", "a"), HitsOf(Mv, Column("tgt", "a")));
        Assert.Contains("writes a of db.tgt", toColumn);
        // What the view reads follows with MODIFY QUERY: no refusal.
        Assert.Null(F.RenameRefusal(Mv, "db.mv", Table("src"), HitsOf(Mv, Table("src"))));
        Assert.Null(F.RenameRefusal(Mv, "db.mv", Column("src", "a"), HitsOf(Mv, Column("src", "a"))));
        Assert.Null(F.RenameRefusal(View, "db.v", Table("src"), HitsOf(View, Table("src"))));
        const string live = "CREATE LIVE VIEW db.lv AS SELECT count() FROM db.src";
        // Renaming the live view itself: its own header is the server's to rename (review round 1).
        Assert.Null(F.RenameRefusal(live, "db.lv", new RefTarget(RefKind.View, "db", "lv"), HitsOf(live, new RefTarget(RefKind.View, "db", "lv"))));
        Assert.Null(F.RenameRefusal(Mv, "db.mv", new RefTarget(RefKind.View, "db", "mv"), HitsOf(Mv, new RefTarget(RefKind.View, "db", "mv"))));
        Assert.Contains("live view", F.RenameRefusal(live, "db.lv", Table("src"), HitsOf(live, Table("src"))));
        Assert.Null(F.RenameRefusal(live, "db.lv", Table("tgt"), []));
    }

    [Fact]
    public void The_rename_script_renames_in_place_recreates_views_and_changes_materialized_views_query()
    {
        Assert.Equal("RENAME TABLE db.src TO db.src2;", D.RenameObject(RefKind.Table, "db", "src", "src2"));
        Assert.Equal("RENAME TABLE `my db`.v TO `my db`.`order`;", D.RenameObject(RefKind.View, "my db", "v", "order"));
        Assert.Throws<NotSupportedException>(() => D.RenameObject(RefKind.Function, "db", "f", "g"));
        Assert.Equal("ALTER TABLE db.src RENAME COLUMN a TO `two words`;", D.RenameColumn(new ModelTable { Schema = "db", Name = "src", Columns = [] }, "a", "two words"));
        Assert.False(D.TransactionalDdl);

        var view = D.CreateModule(new ModelModule { Schema = "db", Name = "v", Kind = ModuleKind.View, Definition = View.Replace("db.src", "db.src2") }, 26);
        Assert.Equal("CREATE OR REPLACE VIEW db.v (`id` UInt64, `a` String) AS SELECT id, a FROM db.src2 WHERE b > 0;", view);
        Assert.Equal("CREATE OR REPLACE VIEW db.v AS SELECT 1 -- note\n;",
            D.CreateModule(new ModelModule { Schema = "db", Name = "v", Kind = ModuleKind.View, Definition = "CREATE VIEW IF NOT EXISTS db.v AS SELECT 1 -- note" }, 26));
        var mv = D.CreateModule(new ModelModule { Schema = "db", Name = "mv", Kind = ModuleKind.View, Definition = Mv.Replace("SELECT id, a", "SELECT id, a2 AS a") }, 26);
        Assert.Equal("ALTER TABLE db.mv MODIFY QUERY\nSELECT id, a2 AS a FROM db.src;", mv);
        Assert.Equal("ALTER TABLE db.mvi MODIFY QUERY\nSELECT id, b FROM db.src;", D.CreateModule(new ModelModule { Schema = "db", Name = "mvi", Kind = ModuleKind.View, Definition = MvInner }, 26));
        Assert.Throws<NotSupportedException>(() => D.CreateModule(new ModelModule { Schema = "db", Name = "lv", Kind = ModuleKind.View, Definition = "CREATE LIVE VIEW db.lv AS SELECT 1" }, 26));

        var plain = D.Wrap([new MigrationStep(MigrationPhase.Tables, "RENAME TABLE db.src TO db.src2;", "rename"), new MigrationStep(MigrationPhase.Modules, view, "update db.v")], "-- Querithm rename");
        Assert.Contains("Not atomic", plain);
        Assert.DoesNotContain("BEGIN", plain);
        Assert.DoesNotContain("Materialized views:", plain);
        Assert.True(plain.IndexOf("RENAME TABLE", StringComparison.Ordinal) < plain.IndexOf("CREATE OR REPLACE VIEW", StringComparison.Ordinal));
        var withMv = D.Wrap([new MigrationStep(MigrationPhase.Modules, mv, "update db.mv")], "-- Querithm rename");
        Assert.Contains("Materialized views:", withMv);
    }
}
