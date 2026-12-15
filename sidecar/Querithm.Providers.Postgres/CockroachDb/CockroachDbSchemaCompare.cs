using System.Data.Common;
using System.Text;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Schema compare for CockroachDB (Phase D6): PostgreSQL's model read and DDL on CockroachDB's <c>pg_catalog</c>
/// (<see cref="PostgresSchemaCompare.CockroachModelSql"/>), with what CockroachDB does differently, measured v26.2.13:
/// <list type="bullet">
/// <item>Definitions name objects database.schema.name (views, routine bodies, triggers, index definitions): the
/// database part is dropped when it is the model's own database, so two databases compare by their objects and a
/// script creates them in the target's database.</item>
/// <item><c>pg_depend</c> is empty, so which views and routines read which objects comes from their text on tokens
/// (<see cref="CockroachDbReferenceFinder"/>): modules are created in dependency order and, because CockroachDB refuses
/// to change a column a view or routine reads (2BP01), they are dropped first and created again around such a change.</item>
/// <item>Hash-sharded and partial indexes are compared by their definition (<c>USING HASH WITH (bucket_count=…)</c> is
/// in it); column families and LOCALITY (multi-region) options are not in the model: each table that has them is listed
/// as not compared, with the reason.</item>
/// <item>DDL commits an open transaction (<c>autocommit_before_ddl</c>), so a script is not one transaction: it runs
/// statement by statement and says so.</item>
/// </list>
/// </summary>
public sealed class CockroachDbSchemaCompare : ISchemaCompareDialect
{
    readonly PostgresSchemaCompare _pg = new(cockroach: true);

    public StringComparer Names => _pg.Names;
    public bool TransactionalDdl => false;
    public bool AlterTypeNeedsDependentsDropped => true;
    public bool RenameColumnNeedsDependentsDropped => true;

    public async Task<SchemaModel> ReadModelAsync(DbConnection connection, CancellationToken ct)
    {
        try
        {
            var model = await CockroachDbErrors.ReadAsync(t => _pg.ReadModelAsync(connection, t), ct).ConfigureAwait(false);
            var notes = await CockroachDbErrors.ReadAsync(t => TableNotesAsync(connection, t), ct).ConfigureAwait(false);
            return Adapt(model, notes);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsTimeout(ex))
        {
            // Bounded (PostgresSchemaCompare.CockroachModelTimeoutS): said in words, never a hang (lead review of D6).
            throw new TimeoutException(TimeoutMessage, ex);
        }
    }

    internal static readonly string TimeoutMessage =
        $"Reading the schema from CockroachDB took too long (each catalog read is limited to {PostgresSchemaCompare.CockroachModelTimeoutS / 60} minutes), so the compare stopped and nothing was changed. The cluster may be busy: try again later.";

    static bool IsTimeout(Exception ex) =>
        ex is TimeoutException || ex.InnerException is TimeoutException || ex is PostgresException { SqlState: "57014" };

    /// <summary>The model with the database part dropped from its own names, references read from module text, and the not-compared notes.</summary>
    internal static SchemaModel Adapt(SchemaModel model, IReadOnlyList<string> tableNotes)
    {
        var db = model.Database;
        var shardedKeys = new List<string>();
        var tables = model.Tables.Select(t =>
        {
            // A constraint on a hidden column is CockroachDB's own (a hash-sharded index's shard check): the index creates it.
            var visible = t.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            // A primary key on hidden columns: the implicit rowid of a table declared without one (CockroachDB makes it
            // again for a table created without a key), or a hash-sharded key's shard column before its own columns
            // (measured v26.2.13: {rowid}; {crdb_internal_id_shard_4, id}). Only CockroachDB's own columns: a key on a user's
            // NOT VISIBLE column is kept as it is (the model has no hidden columns, so a script naming it fails visibly).
            var pk = t.PrimaryKey;
            if (pk != null && pk.Columns.Any(c => !visible.Contains(c) && CockroachOwnColumn(c)))
            {
                var kept = pk.Columns.Where(c => visible.Contains(c) || !CockroachOwnColumn(c)).ToArray();
                if (pk.Columns.Any(c => !visible.Contains(c) && c.StartsWith("crdb_internal_", StringComparison.Ordinal))) shardedKeys.Add($"{t.Schema}.{t.Name}");
                pk = kept.Length == 0 ? null : pk with { Columns = kept };
            }
            return t with
            {
                PrimaryKey = pk,
                Checks = t.Checks.Where(c => c.Columns.All(visible.Contains)).ToArray(),
                Uniques = t.Uniques.Where(u => u.Columns.All(visible.Contains)).ToArray(),
                Indexes = t.Indexes.Select(i => i with { Definition = i.Definition == null ? null : StripDatabase(i.Definition, db) }).ToArray(),
            };
        }).ToArray();
        var modules = model.Modules.Select(m => m with { Definition = m.Definition == null ? null : StripDatabase(m.Definition, db) }).ToList();
        modules = WithReferences(modules, tables, model.Sequences, db);
        var keyNotes = shardedKeys.Count == 0 ? Array.Empty<string>() : new[]
        {
            $"{shardedKeys.Count} table(s) with a hash-sharded primary key ({string.Join(", ", shardedKeys.Take(5))}{(shardedKeys.Count > 5 ? ", …" : "")}): the key is compared by its columns, and a key the script creates or changes has no USING HASH",
        };
        return model with { Tables = tables, Modules = modules.ToArray(), NotCompared = [.. model.NotCompared, .. tableNotes, .. keyNotes] };
    }

    /// <summary>
    /// A hidden column CockroachDB makes itself: the implicit <c>rowid</c> (<c>rowid_1</c> … when a column already has the
    /// name), a hash-sharded index's <c>crdb_internal_…_shard_N</c> (measured v26.2.13), or a REGIONAL BY ROW table's
    /// <c>crdb_region</c> (the LOCALITY note says a created table gets the database's default). Matched by name: a user's
    /// own hidden column of one of these names counts too (rare; see OPEN-ITEMS).
    /// </summary>
    internal static bool CockroachOwnColumn(string name) =>
        name is "rowid" or "crdb_region" || (name.Length > 6 && name.StartsWith("rowid_", StringComparison.Ordinal) && name[6..].All(char.IsAsciiDigit))
        || (name.StartsWith("crdb_internal_", StringComparison.Ordinal) && name.Contains("_shard_", StringComparison.Ordinal));

    /// <summary>
    /// <paramref name="sql"/> with <c>db.schema.name</c> written <c>schema.name</c> where <c>db</c> is
    /// <paramref name="database"/> (on tokens, dollar-quoted bodies included); other databases' names are kept.
    /// </summary>
    internal static string StripDatabase(string sql, string database)
    {
        var tokens = PgTokenizer.Tokenize(sql);
        var code = new List<int>();
        for (var i = 0; i < tokens.Count; i++) if (!tokens[i].IsTrivia) code.Add(i);
        var drop = new HashSet<int>();
        for (var k = 0; k + 4 < code.Count; k++)
        {
            var t = tokens[code[k]];
            if (NameOf(t) != database || (k > 0 && tokens[code[k - 1]].Text == ".")) continue;
            if (tokens[code[k + 1]].Text != "." || NameOf(tokens[code[k + 2]]) == null || tokens[code[k + 3]].Text != "." || NameOf(tokens[code[k + 4]]) == null) continue;
            drop.Add(code[k]);
            drop.Add(code[k + 1]);
        }
        var sb = new StringBuilder(sql.Length);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (drop.Contains(i)) continue;
            var t = tokens[i];
            if (t.Kind == PgTokenKind.DollarString && t.Text.IndexOf('$', 1) is var close and > 0 && t.Text.Length >= 2 * (close + 1))
            {
                var tag = t.Text[..(close + 1)];
                sb.Append(tag).Append(StripDatabase(t.Text[tag.Length..^tag.Length], database)).Append(tag);
            }
            else sb.Append(t.Text);
        }
        return sb.ToString();
    }

    static string? NameOf(PgToken t) => t.Kind switch
    {
        PgTokenKind.Word => t.Text.ToLowerInvariant(),
        PgTokenKind.QuotedIdent when t.Text.Length >= 2 => t.Text[1..^1].Replace("\"\"", "\""),
        _ => null,
    };

    /// <summary>
    /// What each view and routine reads, from its text (CockroachDB leaves <c>pg_depend</c> empty): tables, views,
    /// sequences and routines it names, found on tokens. A cheap whole-word check comes first: each definition's words are
    /// read once and every name is looked up in them (before, each name scanned the whole text). A name with another
    /// database's part (<c>otherdb.public.t</c>) is no reference to this database's object (OPEN-ITEMS 2026-12-09).
    /// </summary>
    static List<ModelModule> WithReferences(List<ModelModule> modules, ModelTable[] tables, ModelSequence[] sequences, string database)
    {
        var finder = new CockroachDbReferenceFinder();
        var targets = tables.Select(t => (t.Schema, t.Name, Kind: RefKind.Table))
            .Concat(modules.Where(m => m.Kind is ModuleKind.View or ModuleKind.MaterializedView).Select(m => (m.Schema, m.Name, Kind: RefKind.View)))
            .Concat(modules.Where(m => m.Kind is ModuleKind.Function or ModuleKind.Procedure).Select(m => (m.Schema, m.Name, Kind: m.Kind == ModuleKind.Procedure ? RefKind.Procedure : RefKind.Function)))
            .Concat(sequences.Select(s => (s.Schema, s.Name, Kind: RefKind.Sequence)))
            .Distinct().ToList();
        var columns = tables.ToDictionary(t => (t.Schema, t.Name), t => (IReadOnlyCollection<string>)t.Columns.Select(c => c.Name).ToArray());
        var bySchema = targets.GroupBy(x => x.Name).ToDictionary(g => g.Key, g => (IReadOnlyCollection<string>)g.Select(x => x.Schema).Distinct().ToArray());
        return modules.Select(m =>
        {
            if (m.Kind == ModuleKind.Trigger || m.Definition is not { } def) return m;
            var ctx = new RefContext
            {
                DefaultSchema = m.Schema, Database = database,
                Columns = (s, t) => columns.GetValueOrDefault((s, t)),
                SchemasOf = n => bySchema.GetValueOrDefault(n) ?? [],
            };
            var refs = new List<ModelRef>(m.References);
            var words = RefText.Words(def);
            foreach (var (schema, name, kind) in targets)
            {
                if ((schema == m.Schema && name == m.Name) || !RefText.MayContain(def, words, name)) continue;
                if (finder.Find(def, new RefTarget(kind, schema, name), ctx).Hits.Any(h => !h.Definition)) refs.Add(new ModelRef(schema, name));
            }
            return m with { References = refs.Distinct().ToArray() };
        }).ToList();
    }

    /// <summary>
    /// Above this many objects (tables, views, sequences: <c>SHOW CREATE ALL TABLES</c> writes each) the column-family check
    /// is skipped and said so: it took 50.7 s for 600 tables and 150 views (about 70 ms an object, profiled v26.2.13), and
    /// no faster source names a table's families without unsafe internals.
    /// </summary>
    internal const int FamiliesCheckMaxTables = 100;

    /// <summary>
    /// Tables with a LOCALITY (multi-region) option, from <c>SHOW TABLES</c>' own column (NULL without regions; measured),
    /// and tables with column families, from <c>SHOW CREATE ALL TABLES</c> on tokens up to <see cref="FamiliesCheckMaxTables"/>
    /// objects: the model has neither, so each such table is named as not compared, with what a script would do to it.
    /// </summary>

    static async Task<IReadOnlyList<string>> TableNotesAsync(DbConnection c, CancellationToken ct)
    {
        var families = new List<string>();
        var locality = new List<string>();
        var tables = 0;
        // LOCALITY from SHOW TABLES' own column (NULL in a database without regions; measured), one fast read.
        await using (var cmd = (NpgsqlCommand)c.CreateCommand())
        {
            cmd.CommandText = "SELECT schema_name, table_name, locality, type = 'table' FROM [SHOW TABLES]";
            cmd.CommandTimeout = PostgresSchemaCompare.CockroachModelTimeoutS;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                tables++; // every object: SHOW CREATE ALL TABLES writes views and sequences too
                if (!r.IsDBNull(2) && r.GetBoolean(3)) locality.Add($"{r.GetString(0)}.{r.GetString(1)}");
            }
        }
        if (tables > FamiliesCheckMaxTables) return Notes(families, locality, familiesSkipped: tables);
        await using (var cmd = (NpgsqlCommand)c.CreateCommand())
        {
            cmd.CommandText = "SELECT create_statement FROM [SHOW CREATE ALL TABLES]";
            cmd.CommandTimeout = PostgresSchemaCompare.CockroachModelTimeoutS;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var (table, hasFamilies, _) = Read(r.GetString(0));
                if (table != null && hasFamilies) families.Add(table);
            }
        }
        return Notes(families, locality);
    }

    internal static IReadOnlyList<string> Notes(IReadOnlyCollection<string> families, IReadOnlyCollection<string> locality, int familiesSkipped = 0)
    {
        var notes = new List<string>();
        if (familiesSkipped > 0)
            notes.Add($"Column families were not checked: the database has {familiesSkipped} tables, views and sequences, and reading every CREATE statement takes about 70 ms each on CockroachDB (checked up to {FamiliesCheckMaxTables}); a table the script creates keeps all its columns in one family");
        if (families.Count > 0)
            notes.Add($"{families.Count} table(s) with column families ({string.Join(", ", families.Take(5))}{(families.Count > 5 ? ", …" : "")}): families are not compared, and a table the script creates keeps all its columns in one family");
        if (locality.Count > 0)
            notes.Add($"{locality.Count} table(s) with a LOCALITY (multi-region) option ({string.Join(", ", locality.Take(5))}{(locality.Count > 5 ? ", …" : "")}): localities are not compared, and a table the script creates gets the database's default");
        return notes;
    }

    /// <summary>The table a CREATE TABLE names, and whether it declares FAMILY groups (inside its column list) or a LOCALITY (after it).</summary>
    internal static (string? Table, bool Families, bool Locality) Read(string createStatement)
    {
        var code = PgTokenizer.Tokenize(createStatement).Where(t => !t.IsTrivia).ToList();
        if (code.Count < 3 || !code[0].Is("CREATE") || !code[1].Is("TABLE")) return (null, false, false);
        var name = new StringBuilder();
        var i = 2;
        for (; i < code.Count && code[i].Text != "("; i++) name.Append(code[i].Text);
        var depth = 0;
        bool families = false, locality = false;
        for (; i < code.Count; i++)
        {
            if (code[i].Text == "(") depth++;
            else if (code[i].Text == ")") depth--;
            // FAMILY [name] (columns): a column named family is followed by its type instead.
            else if (depth == 1 && code[i].Is("FAMILY") && code[i - 1].Text == ","
                     && ((i + 1 < code.Count && code[i + 1].Text == "(") || (i + 2 < code.Count && code[i + 2].Text == "(")))
                families = true;
            else if (depth == 0 && code[i].Is("LOCALITY")) locality = true;
        }
        return (name.ToString(), families, locality);
    }

    /// <summary>One statement after another, no BEGIN / COMMIT: CockroachDB commits DDL on its own.</summary>
    public string Wrap(IReadOnlyList<MigrationStep> steps, string header)
    {
        var sb = new StringBuilder(header.TrimEnd()).Append("\n\n");
        sb.Append("-- CockroachDB commits every DDL statement on its own (and an open transaction with it): this script is not one\n");
        sb.Append("-- transaction. If a step fails, the steps before it stay applied; read it first and keep a backup.\n\n");
        foreach (var s in steps)
            sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        return sb.ToString();
    }

    // Everything else is PostgreSQL's text, which CockroachDB accepts (each statement measured by the sync tests).
    public string NormalizeExpression(string expression) => _pg.NormalizeExpression(expression);
    public string NormalizeBody(string definition) => _pg.NormalizeBody(definition);
    public string WithoutHeader(string definition) => _pg.WithoutHeader(definition);
    // A saved schema file's checks (SchemaFileChecks) read CockroachDB's text with PostgreSQL's tokens; the backslash-escape
    // reading PostgreSQL also checks only refuses more, and a BEGIN ATOMIC body CockroachDB lacks is refused by the server.
    public IReadOnlyList<string> CodeTokens(string text) => _pg.CodeTokens(text);
    public bool ModuleIsOneStatement(string script) => _pg.ModuleIsOneStatement(script);
    public string? ExpressionRefusal(string text, ExpressionPart part) => _pg.ExpressionRefusal(text, part);
    public string RenameSchema(string sql, string from, string to) => _pg.RenameSchema(sql, from, to);
    public string CreateSchema(string schema) => _pg.CreateSchema(schema);
    public string DropSchema(string schema) => _pg.DropSchema(schema);
    public string CreateExtension(string name) => _pg.CreateExtension(name);
    public string DropExtension(string name) => _pg.DropExtension(name);
    public string CreateType(ModelType type) => _pg.CreateType(type);
    public string DropType(ModelType type) => _pg.DropType(type);
    public string? AddEnumValue(ModelType type, string value, string? after) => _pg.AddEnumValue(type, value, after);
    public string CreateSequence(ModelSequence s) => _pg.CreateSequence(s);
    public string AlterSequence(ModelSequence from, ModelSequence to) => _pg.AlterSequence(from, to);
    public string DropSequence(ModelSequence s) => _pg.DropSequence(s);
    public string CreateTable(ModelTable t) => _pg.CreateTable(t);
    public string DropTable(ModelTable t) => _pg.DropTable(t);
    public string AddColumn(ModelTable t, ModelColumn c) => _pg.AddColumn(t, c);
    public string DropColumn(ModelTable t, ModelColumn c) => _pg.DropColumn(t, c);
    public string RenameColumn(ModelTable t, string from, string to) => _pg.RenameColumn(t, from, to);
    public string[] AlterColumn(ModelTable t, ModelColumn from, ModelColumn to) => _pg.AlterColumn(t, from, to);
    public string? AlterColumnRefusal(ModelColumn from, ModelColumn to) => _pg.AlterColumnRefusal(from, to);
    public string? DropDefault(ModelTable t, ModelColumn c) => _pg.DropDefault(t, c);
    public string? AddDefault(ModelTable t, ModelColumn c) => _pg.AddDefault(t, c);
    public string AddKey(ModelTable t, ModelKey k, bool primary) => _pg.AddKey(t, k, primary);
    public string DropConstraint(ModelTable t, string name) => _pg.DropConstraint(t, name);
    public string AddCheck(ModelTable t, ModelCheck c) => _pg.AddCheck(t, c);
    public string CreateIndex(ModelTable t, ModelIndex i) => _pg.CreateIndex(t, i);
    public string DropIndex(ModelTable t, ModelIndex i) => _pg.DropIndex(t, i);
    public string AddFk(ModelTable t, ModelFk f) => _pg.AddFk(t, f);
    public string CreateModule(ModelModule m, int targetMajor) => _pg.CreateModule(m, targetMajor);
    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor) => _pg.NeedsDropBeforeCreate(existing, wanted, targetMajor);
    public bool DependencyBlocks(ModelModule dependent) => _pg.DependencyBlocks(dependent);
    public string DropModule(ModelModule m) => _pg.DropModule(m);
    public string? RefreshModule(ModelModule m) => _pg.RefreshModule(m);
    public string RenameObject(RefKind kind, string schema, string name, string newName) => _pg.RenameObject(kind, schema, name, newName);
    public string RenameIdentifier(string expression, string from, string to) => _pg.RenameIdentifier(expression, from, to);
}
