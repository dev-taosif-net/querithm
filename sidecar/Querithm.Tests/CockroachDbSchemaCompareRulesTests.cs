using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Compare;
using Querithm.Intelligence.PgSql;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests;

/// <summary>
/// OPEN-ITEMS 2026-12-09 (CockroachDB schema and data compare): a user's NOT VISIBLE columns are in the model with their
/// marker; a primary key changes with ALTER PRIMARY KEY (a lone DROP or ADD is refused there), and a key back to the implicit
/// rowid is refused with the reason; a type change has USING only when CockroachDB rewrites the column, and one that would
/// rewrite a key or identity column is refused up front.
/// </summary>
public class CockroachDbSchemaCompareRulesTests
{
    static readonly CockroachDbSchemaCompare D = new();

    static ModelColumn C(string name, string type, bool nullable = true, bool hidden = false) => new() { Name = name, Type = type, Nullable = nullable, Hidden = hidden };

    static SchemaModel M(params ModelTable[] tables) => new()
    {
        Engine = Engine.CockroachDb, ServerVersion = "13.0.0", MajorVersion = 13, Database = "querithm", Schemas = ["public"], Tables = tables, Modules = [],
    };

    static SchemaMigrationResult Migrate(SchemaModel source, SchemaModel target)
    {
        var cmp = SchemaComparer.Compare(source, target, D);
        var keys = cmp.Items.Where(i => i.Class != CompareClass.Identical).Select(i => i.Key).ToList();
        return new MigrationScriptBuilder(cmp).Build(keys, [], includeDataLoss: true, "-- h");
    }

    [Fact]
    public void A_not_visible_column_is_created_compared_and_changed_with_its_marker()
    {
        var table = new ModelTable { Schema = "public", Name = "t", Columns = [C("id", "bigint", false), C("secret", "text", hidden: true)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        Assert.Contains("\"secret\" text NOT VISIBLE", D.CreateTable(table));
        Assert.Contains("NOT VISIBLE", D.AddColumn(table, table.Columns[1]));

        // Visible on the target, NOT VISIBLE on the source: one ALTER COLUMN … SET NOT VISIBLE, and back.
        var visible = table with { Columns = [table.Columns[0], table.Columns[1] with { Hidden = false }] };
        var hide = Migrate(M(table), M(visible));
        Assert.Contains("ALTER TABLE \"public\".\"t\" ALTER COLUMN \"secret\" SET NOT VISIBLE;", hide.Sql);
        var show = Migrate(M(visible), M(table));
        Assert.Contains("ALTER TABLE \"public\".\"t\" ALTER COLUMN \"secret\" SET VISIBLE;", show.Sql);
        Assert.Contains(SchemaComparer.Compare(M(table), M(visible), D).Items.Single(i => i.Name == "t").Changes, c => c.Contains("VISIBLE → NOT VISIBLE", StringComparison.Ordinal));

        // CockroachDB's own hidden columns stay out of the model; a user's hidden column of another name is kept.
        Assert.True(CockroachDbSchemaCompare.CockroachHiddenColumn("rowid"));
        Assert.True(CockroachDbSchemaCompare.CockroachHiddenColumn("crdb_internal_id_shard_16"));
        Assert.True(CockroachDbSchemaCompare.CockroachHiddenColumn("crdb_internal_idx_expr"));
        Assert.False(CockroachDbSchemaCompare.CockroachHiddenColumn("secret"));
    }

    [Fact]
    public void A_not_visible_column_in_a_saved_file_of_another_engine_is_refused()
    {
        var model = new SchemaModel
        {
            Engine = Engine.Pg, Database = "db", Schemas = ["public"], Modules = [],
            Tables = [new ModelTable { Schema = "public", Name = "t", Columns = [C("c", "text", hidden: true)] }],
        };
        Assert.Equal("column c of table public.t is NOT VISIBLE, which only CockroachDB has",
            SchemaFileChecks.Refusal(model, new PostgresSchemaCompare(), new PgLanguageService()));
        Assert.Null(SchemaFileChecks.Refusal(model with { Engine = Engine.CockroachDb }, D, new PgLanguageService()));
    }

    [Fact]
    public void A_key_from_the_implicit_rowid_is_added_with_ALTER_PRIMARY_KEY_and_back_to_rowid_is_refused()
    {
        var keyed = new ModelTable { Schema = "public", Name = "t", Columns = [C("id", "bigint", false), C("v", "text")], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        var rowid = keyed with { PrimaryKey = null };

        // Source has the explicit key, the target only rowid: one ALTER PRIMARY KEY, no lone ADD PRIMARY KEY.
        var add = Migrate(M(keyed), M(rowid));
        Assert.Contains("ALTER TABLE \"public\".\"t\" ALTER PRIMARY KEY USING COLUMNS (\"id\");", add.Sql);
        Assert.DoesNotContain("ADD CONSTRAINT \"t_pkey\" PRIMARY KEY", add.Sql);
        Assert.DoesNotContain("DROP CONSTRAINT", add.Sql);

        // Source rowid only, the target keyed: CockroachDB cannot go back to rowid; the key stays, with the reason.
        var drop = Migrate(M(rowid), M(keyed));
        Assert.DoesNotContain("DROP CONSTRAINT \"t_pkey\"", drop.Sql);
        Assert.Contains(drop.Warnings, w => w.Contains("cannot drop the primary key (id) back to its implicit rowid key", StringComparison.Ordinal));
    }

    [Fact]
    public void A_key_on_other_columns_is_replaced_in_place_and_the_old_key_s_index_is_named()
    {
        var byId = new ModelTable { Schema = "public", Name = "t", Columns = [C("id", "bigint", false), C("code", "text", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        var byCode = byId with { PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["code"] } };
        var r = Migrate(M(byCode), M(byId));
        Assert.Contains("ALTER TABLE \"public\".\"t\" ALTER PRIMARY KEY USING COLUMNS (\"code\");", r.Sql);
        Assert.DoesNotContain("DROP CONSTRAINT \"t_pkey\"", r.Sql);
        Assert.Contains(r.Warnings, w => w.Contains("keeps the old primary key (id) as a unique index", StringComparison.Ordinal));
    }

    [Fact]
    public void A_type_change_in_a_hash_sharded_key_is_refused_also_when_it_rewrites_nothing()
    {
        ModelTable Read(string type, bool sharded) => Assert.Single(CockroachDbSchemaCompare.Adapt(M(new ModelTable
        {
            Schema = "public", Name = "t", Columns = [C("h", type, false), C("v", type)],
            PrimaryKey = new ModelKey { Name = "t_pkey", Columns = sharded ? ["crdb_internal_h_shard_16", "h"] : ["h"] },
        }), []).Tables);
        Assert.Equal((true, false), (Read("bigint", true).PrimaryKey!.HashSharded, Read("bigint", false).PrimaryKey!.HashSharded));
        // Sharded on one side only is no difference of its own: the key is compared by its columns.
        Assert.All(SchemaComparer.Compare(M(Read("bigint", true)), M(Read("bigint", false)), D).Items, i => Assert.Equal(CompareClass.Identical, i.Class));

        var r = Migrate(M(Read("bigint", true)), M(Read("integer", true)));
        Assert.Contains("CockroachDB cannot change h from integer to bigint: it is part of a hash-sharded primary key", Assert.Single(r.Warnings, w => w.Contains("cannot change", StringComparison.Ordinal)));
        Assert.DoesNotContain("ALTER COLUMN \"h\"", r.Sql);
        Assert.Contains("ALTER COLUMN \"v\" TYPE bigint;", r.Sql); // the column beside it still changes
        Assert.Contains("ALTER COLUMN \"h\" TYPE bigint;", Migrate(M(Read("bigint", false)), M(Read("integer", false))).Sql);
    }

    // CockroachDB v26.2's own classification (docs "Alter column data types"; ClassifyConversion): what rewrites the column.
    [Theory]
    [InlineData("character varying(10)", "character varying(20)", false)]
    [InlineData("character varying(20)", "character varying(10)", false)] // only checks the values
    [InlineData("character(5)", "text", false)]
    [InlineData("bigint", "integer", false)]
    [InlineData("numeric(10,2)", "numeric(12,3)", false)]
    [InlineData("numeric(10,2)", "numeric(12,1)", true)]
    [InlineData("numeric(10,2)", "numeric", true)] // scale 2 → 0
    [InlineData("timestamp(3) without time zone", "timestamp without time zone", false)]
    [InlineData("timestamp without time zone", "timestamp(3) with time zone", true)]
    [InlineData("timestamp without time zone", "timestamp with time zone", false)]
    [InlineData("numeric(10,2)", "text", true)]
    [InlineData("integer", "text", true)]
    [InlineData("text", "bytea", true)]
    [InlineData("text", "text[]", true)]
    [InlineData("text", "public.\"Mood\"", true)]
    public void A_type_change_has_USING_only_when_CockroachDB_rewrites_the_column(string from, string to, bool rewrites)
    {
        Assert.Equal(rewrites, CockroachDbSchemaCompare.Rewrites(C("c", from), C("c", to)));
        var t = new ModelTable { Schema = "public", Name = "t", Columns = [C("id", "bigint", false), C("c", from)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        var r = Migrate(M(t with { Columns = [t.Columns[0], C("c", to)] }), M(t));
        Assert.Contains($"ALTER COLUMN \"c\" TYPE {to}{(rewrites ? $" USING \"c\"::{to}" : "")};", r.Sql);
        Assert.Empty(r.Warnings); // a plain column: CockroachDB runs it either way

        // In the primary key only a change without a rewrite is possible, and the key itself is left alone.
        var keyed = t with { PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["c"] } };
        var k = Migrate(M(keyed with { Columns = [t.Columns[0], C("c", to)] }), M(keyed));
        Assert.DoesNotContain("PRIMARY KEY", k.Sql);
        Assert.DoesNotContain("DROP CONSTRAINT", k.Sql);
        Assert.Equal(!rewrites, k.Sql.Contains("TYPE ", StringComparison.Ordinal));
        if (rewrites) Assert.Contains("it is part of the primary key", Assert.Single(k.Warnings));
        else Assert.Empty(k.Warnings);
    }

    [Fact]
    public void An_identity_column_is_not_rewritten_and_one_widened_is()
    {
        var id = C("n", "integer") with { Identity = "by default" };
        var t = new ModelTable { Schema = "public", Name = "t", Columns = [id] };
        var text = Migrate(M(t with { Columns = [id with { Type = "numeric(10,0)" }] }), M(t));
        Assert.DoesNotContain("TYPE ", text.Sql);
        Assert.Contains(text.Warnings, w => w.Contains("owns a sequence", StringComparison.Ordinal));
        Assert.Contains("ALTER COLUMN \"n\" TYPE bigint;", Migrate(M(t with { Columns = [id with { Type = "bigint" }] }), M(t)).Sql);
    }

    [Fact]
    public void Dropped_columns_of_the_old_key_go_after_the_new_key_and_stay_with_a_key_that_stays()
    {
        var target = new ModelTable { Schema = "public", Name = "t", Columns = [C("old", "bigint", false), C("id", "bigint", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["old"] } };
        var source = target with { Columns = [target.Columns[1]], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        var r = Migrate(M(source), M(target));
        var key = r.Sql.IndexOf("ALTER PRIMARY KEY USING COLUMNS (\"id\")", StringComparison.Ordinal);
        Assert.True(key > 0 && r.Sql.IndexOf("DROP COLUMN \"old\"", StringComparison.Ordinal) > key, r.Sql);

        var stays = Migrate(M(source with { PrimaryKey = null }), M(target));
        Assert.DoesNotContain("DROP COLUMN", stays.Sql);
        Assert.Contains(stays.Warnings, w => w.Contains("public.t.old is not dropped", StringComparison.Ordinal) || w.Contains("old is not dropped", StringComparison.Ordinal));
    }

    [Fact]
    public void A_key_that_keeps_its_columns_stays_and_says_what_it_cannot_change()
    {
        var t = new ModelTable { Schema = "public", Name = "t", Columns = [C("id", "bigint", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        var named = Migrate(M(t with { PrimaryKey = t.PrimaryKey with { Name = "pk_t" } }), M(t));
        Assert.DoesNotContain("PRIMARY KEY", named.Sql);
        Assert.Contains(named.Warnings, w => w.Contains("keeps its name t_pkey (the source's is pk_t)", StringComparison.Ordinal));

        var computed = C("k", "bigint", false) with { Computed = "a + 1", Persisted = true };
        var ct = new ModelTable { Schema = "public", Name = "c", Columns = [C("a", "bigint", false), computed], PrimaryKey = new ModelKey { Name = "c_pkey", Columns = ["k"] } };
        var r = Migrate(M(ct with { Columns = [ct.Columns[0], computed with { Computed = "a + 2" }] }), M(ct));
        Assert.DoesNotContain("DROP COLUMN", r.Sql);
        Assert.Contains(r.Warnings, w => w.Contains("computed and part of the primary key", StringComparison.Ordinal));
    }

    /// <summary>
    /// A key column computed from another column is never dropped and added again (CockroachDB refuses to drop a key column,
    /// 42P10, after the script already dropped indexes and checks). Measured v26.2.13: a rename and a nullability change of
    /// the column it reads run under it, a type change (2BP01) and a drop (42P10) do not.
    /// </summary>
    [Theory]
    [InlineData("rename")]
    [InlineData("rename and nullable")]
    [InlineData("nullable")]
    [InlineData("type")]
    [InlineData("rename and type")]
    [InlineData("drop")]
    public void A_computed_key_column_is_never_dropped_for_a_column_it_reads(string change)
    {
        ModelColumn K(string reads) => C("k", "bigint", false) with { Computed = $"{reads} + 1", Persisted = true, Uses = [reads] };
        var target = new ModelTable
        {
            Schema = "public", Name = "t", Columns = [C("a", "bigint", false), C("v", "text"), K("a")], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["k"] },
            Indexes = [new ModelIndex { Name = "t_a_idx", Columns = ["a"], Definition = "CREATE INDEX t_a_idx ON public.t USING btree (a ASC)" }],
        };
        var renamed = change.StartsWith("rename", StringComparison.Ordinal);
        var a = C(renamed ? "a2" : "a", change.EndsWith("type", StringComparison.Ordinal) ? "text" : "bigint", change.EndsWith("nullable", StringComparison.Ordinal));
        var source = target with
        {
            Columns = change == "drop" ? [target.Columns[1], K("v")] : [a, target.Columns[1], K(a.Name)],
            Indexes = change == "drop" ? [] : [target.Indexes[0] with { Columns = [a.Name], Definition = $"CREATE INDEX t_a_idx ON public.t USING btree ({a.Name} ASC)" }],
        };
        var cmp = SchemaComparer.Compare(M(source), M(target), D);
        var item = cmp.Items.Single(i => i.Name == "t");
        var r = new MigrationScriptBuilder(cmp).Build([item.Key], renamed ? [new PossibleRename { TableKey = item.Key, From = "a", To = "a2", Type = "bigint" }] : [], includeDataLoss: true, "-- h");

        Assert.DoesNotContain("DROP COLUMN", r.Sql);
        Assert.DoesNotContain("ADD COLUMN", r.Sql);
        Assert.DoesNotContain("PRIMARY KEY", r.Sql);
        Assert.Equal(renamed, r.Sql.Contains("RENAME COLUMN \"a\" TO \"a2\"", StringComparison.Ordinal));
        Assert.Equal(change.EndsWith("nullable", StringComparison.Ordinal), r.Sql.Contains($"ALTER COLUMN \"{a.Name}\" DROP NOT NULL", StringComparison.Ordinal));
        Assert.DoesNotContain(" TYPE ", r.Sql);
        switch (change)
        {
            case "type" or "rename and type": Assert.Contains("the primary key column k is computed from it", Assert.Single(r.Warnings)); break;
            case "drop": Assert.Contains(r.Warnings, w => w.Contains("public.t.a is not dropped: the primary key column k is computed from it", StringComparison.Ordinal)); break;
            default: Assert.Empty(r.Warnings); break; // everything asked for runs, the key's expression included
        }
    }

    /// <summary>
    /// OPEN-ITEMS 2026-12-15: a computed column outside the key was dropped and added again (every row written) for a change the
    /// server takes as it is. A type change of what it reads still needs that (2BP01), and so does another expression.
    /// </summary>
    [Theory]
    [InlineData("rename what it reads", true)]
    [InlineData("rename it", true)]
    [InlineData("not null", true)]
    [InlineData("not visible", true)]
    [InlineData("rename both, nullable", true)]
    [InlineData("rename and retype what it reads", false)]
    [InlineData("rename it, retype what it reads", false)]
    [InlineData("retype what it reads", false)]
    [InlineData("another expression", false)]
    public void A_computed_column_outside_the_key_stays_where_its_expression_does(string change, bool stays)
    {
        ModelColumn V(string name, string reads, bool nullable = true, string add = "1") => C(name, "bigint", nullable) with { Computed = $"{reads} + {add}", Persisted = true, Uses = [reads] };
        ModelTable T(ModelColumn a, ModelColumn v) => new()
            { Schema = "public", Name = "t", Columns = [C("id", "bigint", false), a, v], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } };
        var (a, v) = (C("a", "bigint"), V("v", "a"));
        (ModelTable source, (string From, string To)[] renames) = change switch
        {
            "rename what it reads" => (T(C("a2", "bigint"), V("v", "a2")), [("a", "a2")]),
            "rename it" => (T(a, V("w", "a")), [("v", "w")]),
            "not null" => (T(a, V("v", "a", false)), []),
            "not visible" => (T(a, v with { Hidden = true }), []),
            "rename both, nullable" => (T(C("a2", "bigint"), V("w", "a2", false)), [("a", "a2"), ("v", "w")]),
            "rename and retype what it reads" => (T(C("a2", "text"), V("v", "a2")), [("a", "a2")]),
            "rename it, retype what it reads" => (T(C("a", "text"), V("w", "a")), [("v", "w")]),
            "retype what it reads" => (T(C("a", "text"), v), Array.Empty<(string, string)>()),
            _ => (T(a, V("v", "a", add: "2")), []),
        };
        var cmp = SchemaComparer.Compare(M(source), M(T(a, v)), D);
        var item = cmp.Items.Single(i => i.Name == "t");
        var r = new MigrationScriptBuilder(cmp).Build([item.Key], [.. renames.Select(x => new PossibleRename { TableKey = item.Key, From = x.From, To = x.To, Type = "bigint" })], includeDataLoss: true, "-- h");
        var now = source.Columns[2].Name;
        Assert.Equal(!stays, r.Sql.Contains("DROP COLUMN", StringComparison.Ordinal));
        Assert.Equal(!stays, r.Sql.Contains($"ADD COLUMN \"{now}\"", StringComparison.Ordinal));
        foreach (var (from, to) in renames) Assert.Contains($"RENAME COLUMN \"{from}\" TO \"{to}\"", r.Sql);
        Assert.Equal(stays && !source.Columns[2].Nullable, r.Sql.Contains($"ALTER COLUMN \"{now}\" SET NOT NULL", StringComparison.Ordinal));
        Assert.Equal(change == "not visible", r.Sql.Contains("ALTER COLUMN \"v\" SET NOT VISIBLE", StringComparison.Ordinal));
        // Dropped before what it reads changes, and under the name it has at that point; added after.
        if (!stays && change.EndsWith("retype what it reads", StringComparison.Ordinal))
        {
            int At(string part) => r.Sql.IndexOf(part, StringComparison.Ordinal);
            Assert.True(At("DROP COLUMN") < At("TYPE text") && At("TYPE text") < At("ADD COLUMN"), r.Sql);
            if (now == "w") Assert.True(At("RENAME COLUMN \"v\"") < At("DROP COLUMN \"w\""), r.Sql);
        }
    }

    [Theory]
    [InlineData("k")]
    [InlineData("a", "k")] // both in the key: still the computed one first
    public void A_computed_key_column_and_what_it_reads_are_dropped_after_the_new_key(params string[] oldKey)
    {
        var k = C("k", "bigint", false) with { Computed = "a + 1", Persisted = true, Uses = ["a"] };
        var target = new ModelTable { Schema = "public", Name = "t", Columns = [C("a", "bigint", false), k, C("id", "bigint", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = oldKey } };
        var r = Migrate(M(target with { Columns = [target.Columns[2]], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] } }), M(target));
        int At(string part) => r.Sql.IndexOf(part, StringComparison.Ordinal);
        Assert.True(At("ALTER PRIMARY KEY USING COLUMNS (\"id\")") is var key and > 0 && At("DROP COLUMN \"k\"") is var first && first > key && At("DROP COLUMN \"a\"") > first, r.Sql);
    }

    /// <summary>A key column that becomes computed, or stops being so, would be dropped and added again: held back, nothing dropped.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)] // renamed as well: the rename runs, the definition stays
    public void A_key_column_that_becomes_computed_or_plain_stays_and_nothing_is_dropped(bool becomesComputed, bool renamed)
    {
        var plain = new ModelTable
        {
            Schema = "public", Name = "t", Columns = [C("x", "bigint"), C("id", "bigint", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id"] },
            Indexes = [new ModelIndex { Name = "i", Columns = ["id"], Definition = "CREATE INDEX i ON public.t USING btree (id ASC)" }],
            Checks = [new ModelCheck { Name = "ck", Expression = "CHECK ((id > 0))", Columns = ["id"] }],
        };
        var computed = plain with { Columns = [plain.Columns[0], plain.Columns[1] with { Computed = "x + 1", Persisted = true, Uses = ["x"] }] };
        var (source, target) = becomesComputed ? (computed, plain) : (plain, computed);
        if (renamed)
            source = source with
            {
                Columns = [source.Columns[0], source.Columns[1] with { Name = "id2" }], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["id2"] },
                Indexes = [plain.Indexes[0] with { Columns = ["id2"], Definition = "CREATE INDEX i ON public.t USING btree (id2 ASC)" }],
                Checks = [new ModelCheck { Name = "ck", Expression = "CHECK ((id2 > 0))", Columns = ["id2"] }],
            };
        var cmp = SchemaComparer.Compare(M(source), M(target), D);
        var item = cmp.Items.Single(i => i.Name == "t");
        var r = new MigrationScriptBuilder(cmp).Build([item.Key], renamed ? [new PossibleRename { TableKey = item.Key, From = "id", To = "id2", Type = "bigint" }] : [], includeDataLoss: true, "-- h");
        Assert.DoesNotContain("DROP COLUMN", r.Sql);
        Assert.DoesNotContain("ADD COLUMN", r.Sql);
        Assert.DoesNotContain("PRIMARY KEY", r.Sql);
        if (!renamed) Assert.DoesNotContain("DROP ", r.Sql);
        Assert.Contains("part of the primary key, so it cannot be dropped and added again", Assert.Single(r.Warnings));
    }

    [Fact]
    public void A_renamed_key_column_is_not_rewritten_even_when_the_key_changes()
    {
        var target = new ModelTable { Schema = "public", Name = "t", Columns = [C("a", "bigint", false), C("b", "bigint", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["a"] } };
        var source = target with { Columns = [C("a2", "text", false), C("b", "bigint", false)], PrimaryKey = new ModelKey { Name = "t_pkey", Columns = ["b"] } };
        var cmp = SchemaComparer.Compare(M(source), M(target), D);
        var item = cmp.Items.Single(i => i.Name == "t");
        var r = new MigrationScriptBuilder(cmp).Build([item.Key], [new PossibleRename { TableKey = item.Key, From = "a", To = "a2", Type = "bigint" }], includeDataLoss: true, "-- h");
        Assert.Contains("RENAME COLUMN \"a\" TO \"a2\"", r.Sql);
        Assert.DoesNotContain("TYPE text", r.Sql);
        Assert.Contains(r.Warnings, w => w.Contains("a2", StringComparison.Ordinal) && w.Contains("part of the primary key", StringComparison.Ordinal));
    }

    /// <summary>The word set gives RefText.ContainsWord's answer for every name, whatever its characters.</summary>
    [Fact]
    public void The_word_set_answers_as_the_scan_does()
    {
        const string text = "SELECT a.Id, \"my name\", x$1, 'in string' FROM t1 -- T10 été\nWHERE _b = 1";
        var words = RefText.Words(text);
        foreach (var name in new[] { "id", "ID", "i", "t1", "t10", "t", "my name", "name", "x$1", "x", "été", "_b", "b", "string", "from t1", "", "no such" })
            if (name.Length > 0) Assert.Equal(RefText.ContainsWord(text, name), RefText.MayContain(text, words, name));
    }

    /// <summary>COPY's row writes: a cancel reaches a write only later, and never when the work ended first.</summary>
    [Fact]
    public async Task A_late_cancel_lets_a_write_in_flight_end()
    {
        using var caller = new CancellationTokenSource();
        using var late = new LateCancel(caller.Token, TimeSpan.FromMilliseconds(200));
        caller.Cancel();
        Assert.False(late.Token.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TestTime.Of(TimeSpan.FromSeconds(10)), late.Token));
    }
}
