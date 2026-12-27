using System.Data.Common;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres;

/// <summary>
/// Schema compare for PostgreSQL: the model from the catalogs (pg_get_*def for the server's own canonical
/// text), normalisation on <see cref="PgTokenizer"/> tokens (function bodies included), and one BEGIN … COMMIT;
/// enum values are added before it because a value added in a transaction cannot be used in that transaction.
/// </summary>
public sealed class PostgresSchemaCompare : ISchemaCompareDialect
{
    static string Q(string s) => PostgresImport.Q(s);
    static string N(string schema, string name) => $"{Q(schema)}.{Q(name)}";
    internal static string QuoteName(string name) => Q(name);
    internal static string QualifiedName(string schema, string name) => N(schema, name);
    static string Lit(string s) => PostgresDataEdit.Literal(s);

    /// <summary>CockroachDB's catalog (Phase D6): <see cref="CockroachModelSql"/>, and the model says <see cref="Engine.CockroachDb"/>.</summary>
    readonly bool _cockroach;

    public PostgresSchemaCompare() { }

    internal PostgresSchemaCompare(bool cockroach) => _cockroach = cockroach;

    /// <summary>The CockroachDB model read's limit, in seconds.</summary>
    internal const int CockroachModelTimeoutS = 120;

    public StringComparer Names => StringComparer.Ordinal;
    public bool TransactionalDdl => true;
    public bool AlterTypeNeedsDependentsDropped => false;
    public bool RenameColumnNeedsDependentsDropped => false;

    // ---------------------------------------------------------------------------------------------- model

    const string UserNs = "n.nspname NOT IN ('pg_catalog','information_schema') AND n.nspname NOT LIKE 'pg\\_%'";
    static string NotExt(string catalog, string oid) =>
        $"NOT EXISTS (SELECT 1 FROM pg_depend e WHERE e.classid = '{catalog}'::regclass AND e.objid = {oid} AND e.deptype = 'e')";

    static readonly string ModelSql = $"""
        SELECT current_database(), current_setting('server_version'), current_setting('server_version_num')::int;
        SELECT n.nspname FROM pg_namespace n WHERE {UserNs} AND {NotExt("pg_namespace", "n.oid")} ORDER BY 1;
        SELECT extname FROM pg_extension WHERE extname <> 'plpgsql' ORDER BY 1;
        SELECT c.oid::bigint, n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r','p') AND NOT c.relispartition AND {UserNs} AND {NotExt("pg_class", "c.oid")};
        SELECT a.attrelid::bigint, a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull, pg_get_expr(ad.adbin, ad.adrelid),
               a.attidentity::text, a.attgenerated::text,
               CASE WHEN a.attcollation <> 0 AND a.attcollation <> t.typcollation THEN quote_ident(cn.nspname) || '.' || quote_ident(co.collname) END
        FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_type t ON t.oid = a.atttypid
        LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
        LEFT JOIN pg_collation co ON co.oid = a.attcollation LEFT JOIN pg_namespace cn ON cn.oid = co.collnamespace
        WHERE c.relkind IN ('r','p') AND NOT c.relispartition AND a.attnum > 0 AND NOT a.attisdropped AND {UserNs}
        ORDER BY a.attrelid, a.attnum;
        SELECT con.conrelid::bigint, con.conname, con.contype::text, pg_get_constraintdef(con.oid),
               ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.n ORDER BY k.o)::text[],
               rn.nspname, rc.relname,
               ARRAY(SELECT a.attname FROM unnest(con.confkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.n ORDER BY k.o)::text[],
               con.confdeltype::text, con.confupdtype::text, con.condeferrable
        FROM pg_constraint con JOIN pg_class c ON c.oid = con.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        LEFT JOIN pg_class rc ON rc.oid = con.confrelid LEFT JOIN pg_namespace rn ON rn.oid = rc.relnamespace
        WHERE con.contype IN ('p','u','c','f') AND c.relkind IN ('r','p') AND NOT c.relispartition AND {UserNs}
        ORDER BY con.conrelid, con.conname;
        SELECT i.indrelid::bigint, ic.relname, i.indisunique, am.amname, pg_get_indexdef(i.indexrelid), pg_get_expr(i.indpred, i.indrelid),
               ARRAY(SELECT a.attname FROM unnest(i.indkey) k(n) JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.n)::text[]
        FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_class c ON c.oid = i.indrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace JOIN pg_am am ON am.oid = ic.relam
        WHERE c.relkind IN ('r','p') AND NOT c.relispartition AND {UserNs}
          AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = i.indexrelid AND k.conrelid = i.indrelid AND k.contype IN ('p','u','x'));
        SELECT c.oid::bigint, n.nspname, c.relname, c.relkind::text, pg_get_viewdef(c.oid, true),
               ARRAY(SELECT a.attname || ' ' || format_type(a.atttypid, a.atttypmod) FROM pg_attribute a
                     WHERE a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum)::text[]
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('v','m') AND {UserNs} AND {NotExt("pg_class", "c.oid")};
        SELECT p.oid::bigint, n.nspname, p.proname, p.prokind::text, pg_get_functiondef(p.oid), pg_get_function_identity_arguments(p.oid),
               pg_get_function_result(p.oid)
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE p.prokind IN ('f','p') AND {UserNs} AND {NotExt("pg_proc", "p.oid")};
        SELECT t.oid::bigint, n.nspname, c.relname, t.tgname, pg_get_triggerdef(t.oid, true), pn.nspname, p.proname
        FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_proc p ON p.oid = t.tgfoid JOIN pg_namespace pn ON pn.oid = p.pronamespace
        WHERE NOT t.tgisinternal AND {UserNs} AND NOT c.relispartition;
        SELECT DISTINCT r.ev_class::bigint, dn.nspname, dc.relname
        FROM pg_rewrite r JOIN pg_depend d ON d.objid = r.oid AND d.classid = 'pg_rewrite'::regclass AND d.refclassid = 'pg_class'::regclass
        JOIN pg_class dc ON dc.oid = d.refobjid JOIN pg_namespace dn ON dn.oid = dc.relnamespace
        WHERE d.refobjid <> r.ev_class
        UNION
        SELECT DISTINCT r.ev_class::bigint, pn.nspname, p.proname
        FROM pg_rewrite r JOIN pg_depend d ON d.objid = r.oid AND d.classid = 'pg_rewrite'::regclass AND d.refclassid = 'pg_proc'::regclass
        JOIN pg_proc p ON p.oid = d.refobjid JOIN pg_namespace pn ON pn.oid = p.pronamespace
        UNION
        SELECT DISTINCT d.objid::bigint, dn.nspname, dc.relname
        FROM pg_depend d JOIN pg_class dc ON dc.oid = d.refobjid JOIN pg_namespace dn ON dn.oid = dc.relnamespace
        WHERE d.classid = 'pg_proc'::regclass AND d.refclassid = 'pg_class'::regclass AND d.deptype = 'n';
        SELECT n.nspname, c.relname, format_type(s.seqtypid, NULL), s.seqstart::text, s.seqincrement::text, s.seqmin::text, s.seqmax::text, s.seqcycle
        FROM pg_sequence s JOIN pg_class c ON c.oid = s.seqrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE {UserNs} AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype IN ('i','e'));
        SELECT n.nspname, t.typname, t.typtype::text,
               ARRAY(SELECT e.enumlabel FROM pg_enum e WHERE e.enumtypid = t.oid ORDER BY e.enumsortorder)::text[],
               format_type(t.typbasetype, t.typtypmod), t.typnotnull, t.typdefault,
               ARRAY(SELECT pg_get_constraintdef(k.oid) FROM pg_constraint k WHERE k.contypid = t.oid ORDER BY k.conname)::text[]
        FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
        WHERE t.typtype IN ('e','d') AND {UserNs} AND {NotExt("pg_type", "t.oid")};
        SELECT (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relispartition AND {UserNs})::int,
               (SELECT count(*) FROM pg_constraint k JOIN pg_namespace n ON n.oid = k.connamespace WHERE k.contype = 'x' AND {UserNs})::int,
               (SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE p.prokind IN ('a','w') AND {UserNs})::int,
               (SELECT count(*) FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace JOIN pg_class c ON c.oid = t.typrelid
                WHERE t.typtype = 'c' AND c.relkind = 'c' AND {UserNs})::int,
               (SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'p' AND {UserNs})::int,
               (SELECT count(*) FROM pg_index i JOIN pg_class c ON c.oid = i.indrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'm' AND {UserNs})::int;
        """;

    /// <summary>
    /// PostgreSQL's model read on CockroachDB's <c>pg_catalog</c> (measured v26.2.13): its own schemas left out
    /// (<c>crdb_internal</c>, <c>pg_extension</c>), <c>relispartition</c> NULL there (read as false), hidden columns
    /// (the implicit <c>rowid</c>, hash-shard and expression-index columns) left out as SELECT * leaves them out, and a
    /// view's text from <c>pg_views</c> / <c>pg_matviews</c> (pg_get_viewdef cost about 120 ms a call there).
    /// </summary>
    internal static readonly string CockroachModelSql = Cockroach(ModelSql
        .Replace("n.nspname NOT LIKE 'pg\\_%'", "n.nspname NOT LIKE 'pg\\_%' AND n.nspname NOT IN ('crdb_internal','pg_extension')")
        .Replace("NOT c.relispartition", "NOT COALESCE(c.relispartition, false)")
        .Replace("WHERE c.relispartition AND", "WHERE COALESCE(c.relispartition, false) AND")
        .Replace("NOT a.attisdropped", "NOT a.attisdropped AND a.attishidden IS NOT TRUE")
        .Replace("pg_get_viewdef(c.oid, true),", "COALESCE(pv.definition, pm.definition),")
        .Replace("""
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('v','m')
            """, """
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_views pv ON pv.schemaname = n.nspname AND pv.viewname = c.relname
            LEFT JOIN pg_matviews pm ON pm.schemaname = n.nspname AND pm.matviewname = c.relname
            WHERE c.relkind IN ('v','m')
            """));

    /// <summary>
    /// The column and constraint reads (statements 4 and 5) as joins over materialized catalog sets. PostgreSQL's per-row
    /// joins and correlated <c>ARRAY(SELECT … FROM unnest(conkey) JOIN pg_attribute …)</c> make CockroachDB build its virtual
    /// <c>pg_attribute</c> again for each row: profiled on 600 tables × 15 columns (v26.2.13), the column read took 73 s and the
    /// constraint read 110 s; these take 109 ms and 196 ms. A constraint's text is CockroachDB's own <c>condef</c> (what its
    /// <c>pg_get_constraintdef</c> returns, without a call per row); a column's collation through one join each.
    /// </summary>
    static string Cockroach(string sql)
    {
        var parts = sql.Split(";\n");
        if (parts.Length < 8 || !parts[4].TrimStart().StartsWith("SELECT a.attrelid", StringComparison.Ordinal) || !parts[5].TrimStart().StartsWith("SELECT con.conrelid", StringComparison.Ordinal)
            || !parts[7].TrimStart().StartsWith("SELECT c.oid::bigint, n.nspname, c.relname, c.relkind::text", StringComparison.Ordinal))
            throw new InvalidOperationException("The schema-compare model query changed shape: update its CockroachDB reads.");
        parts[4] = CockroachColumnsSql;
        parts[5] = CockroachConstraintsSql;
        parts[7] = CockroachViewsSql;
        return string.Join(";\n", parts);
    }

    const string CockroachRelations = "c.relkind IN ('r','p') AND NOT COALESCE(c.relispartition, false) AND " + UserNs + " AND n.nspname NOT IN ('crdb_internal','pg_extension')";

    /// <summary>
    /// A column's type as CockroachDB takes it back. Its <c>format_type</c> names STRING(40) "text(44)" (text has no length
    /// in PostgreSQL, and the stored modifier holds 4 more than the length), which its own parser refuses: a cast, a CREATE
    /// and an ALTER with it fail (42601, measured on v26.2.13). 25 and 1009 are text and text[].
    /// </summary>
    internal const string CockroachColumnType = """
        CASE WHEN a.atttypmod > 4 AND a.atttypid = 25 THEN 'string(' || (a.atttypmod - 4)::text || ')'
             WHEN a.atttypmod > 4 AND a.atttypid = 1009 THEN 'string(' || (a.atttypmod - 4)::text || ')[]'
             ELSE format_type(a.atttypid, a.atttypmod) END
        """;

    const string CockroachColumnsSql = $"""
        WITH rel AS MATERIALIZED (SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE {CockroachRelations}),
        att AS MATERIALIZED (SELECT attrelid, attnum, attname, atttypid, atttypmod, attnotnull, attidentity, attgenerated, attishidden, attcollation FROM pg_attribute WHERE attnum > 0 AND NOT attisdropped),
        def AS MATERIALIZED (SELECT adrelid, adnum, adbin FROM pg_attrdef),
        typ AS MATERIALIZED (SELECT oid, typcollation FROM pg_type),
        col AS MATERIALIZED (SELECT co.oid, quote_ident(cn.nspname) || '.' || quote_ident(co.collname) AS name FROM pg_collation co JOIN pg_namespace cn ON cn.oid = co.collnamespace)
        SELECT a.attrelid::bigint, a.attname, {CockroachColumnType}, NOT a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
               a.attidentity::text, a.attgenerated::text,
               CASE WHEN a.attcollation <> 0 AND a.attcollation <> t.typcollation THEN col.name END, a.attishidden IS TRUE
        FROM att a JOIN rel ON rel.oid = a.attrelid LEFT JOIN def d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        JOIN typ t ON t.oid = a.atttypid LEFT JOIN col ON col.oid = a.attcollation
        ORDER BY a.attrelid, a.attnum
        """;

    /// <summary>
    /// Views and materialized views with their text and output columns, the columns aggregated from one materialized read of
    /// <c>pg_attribute</c> rather than a correlated sub-select per view (#21.crdb's last per-row read, lead review of D6).
    /// </summary>
    const string CockroachViewsSql = $"""
        WITH v AS MATERIALIZED (
          SELECT c.oid, n.nspname, c.relname, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
          WHERE c.relkind IN ('v','m') AND {UserNs} AND n.nspname NOT IN ('crdb_internal','pg_extension')
        ),
        att AS MATERIALIZED (SELECT attrelid, attnum, attname, atttypid, atttypmod FROM pg_attribute WHERE attnum > 0 AND NOT attisdropped AND attishidden IS NOT TRUE),
        vc AS (SELECT a.attrelid, array_agg(a.attname || ' ' || format_type(a.atttypid, a.atttypmod) ORDER BY a.attnum) AS cols FROM att a JOIN v ON v.oid = a.attrelid GROUP BY a.attrelid),
        pv AS MATERIALIZED (SELECT schemaname, viewname, definition FROM pg_views),
        pm AS MATERIALIZED (SELECT schemaname, matviewname, definition FROM pg_matviews)
        SELECT v.oid::bigint, v.nspname, v.relname, v.relkind::text, COALESCE(pv.definition, pm.definition), COALESCE(vc.cols, ARRAY[]::text[])
        FROM v LEFT JOIN vc ON vc.attrelid = v.oid
        LEFT JOIN pv ON pv.schemaname = v.nspname AND pv.viewname = v.relname
        LEFT JOIN pm ON pm.schemaname = v.nspname AND pm.matviewname = v.relname
        """;

    const string CockroachConstraintsSql = $"""
        WITH k AS MATERIALIZED (
          SELECT con.oid, con.conrelid, con.conname, con.contype, con.condef, con.confrelid, con.conkey, con.confkey, con.confdeltype, con.confupdtype, con.condeferrable
          FROM pg_constraint con JOIN pg_class c ON c.oid = con.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
          WHERE con.contype IN ('p','u','c','f') AND {CockroachRelations}
        ),
        att AS MATERIALIZED (SELECT attrelid, attnum, attname FROM pg_attribute WHERE attnum > 0),
        kc AS (SELECT k.oid, array_agg(a.attname ORDER BY u.o) AS cols FROM k CROSS JOIN LATERAL unnest(k.conkey) WITH ORDINALITY AS u(n, o)
               JOIN att a ON a.attrelid = k.conrelid AND a.attnum = u.n GROUP BY k.oid),
        rc AS (SELECT k.oid, array_agg(a.attname ORDER BY u.o) AS cols FROM k CROSS JOIN LATERAL unnest(k.confkey) WITH ORDINALITY AS u(n, o)
               JOIN att a ON a.attrelid = k.confrelid AND a.attnum = u.n GROUP BY k.oid)
        SELECT k.conrelid::bigint, k.conname, k.contype::text, k.condef, COALESCE(kc.cols, ARRAY[]::text[]), rn.nspname, rcl.relname,
               COALESCE(rc.cols, ARRAY[]::text[]), k.confdeltype::text, k.confupdtype::text, k.condeferrable
        FROM k LEFT JOIN kc ON kc.oid = k.oid LEFT JOIN rc ON rc.oid = k.oid
        LEFT JOIN pg_class rcl ON rcl.oid = k.confrelid LEFT JOIN pg_namespace rn ON rn.oid = rcl.relnamespace
        ORDER BY k.conrelid, k.conname
        """;

    public async Task<SchemaModel> ReadModelAsync(DbConnection c, CancellationToken ct)
    {
        await using (var probe = c.CreateCommand())
        {
            probe.CommandText = "SELECT current_setting('server_version_num')::int";
            // Convert, not a cast: CockroachDB's ::int is INT8 (Phase D6).
            if (Convert.ToInt32(await probe.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) < 120000)
                throw new NotSupportedException("Schema compare needs PostgreSQL 12 or later (generated columns and the catalogs it reads).");
        }
        await using var cmd = c.CreateCommand();
        cmd.CommandText = _cockroach ? CockroachModelSql : ModelSql;
        // CockroachDB: bounded at 2 minutes (the dialect says so in words); its reads take seconds on 600 tables.
        cmd.CommandTimeout = _cockroach ? CockroachModelTimeoutS : 300;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        async Task Each(Action row)
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false)) row();
            await r.NextResultAsync(ct).ConfigureAwait(false);
        }
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        string[] A(int i) => r.IsDBNull(i) ? [] : r.GetFieldValue<string[]>(i);

        string db = "", version = "";
        var major = 0;
        await Each(() => { db = r.GetString(0); version = r.GetString(1); major = Convert.ToInt32(r.GetValue(2), System.Globalization.CultureInfo.InvariantCulture) / 10000; });
        var schemas = new List<string>();
        await Each(() => schemas.Add(r.GetString(0)));
        var extensions = new List<string>();
        await Each(() => extensions.Add(r.GetString(0)));
        var tables = new Dictionary<long, (string Schema, string Name)>();
        await Each(() => tables[r.GetInt64(0)] = (r.GetString(1), r.GetString(2)));

        var cols = new Dictionary<long, List<ModelColumn>>();
        await Each(() =>
        {
            var identity = r.GetString(5) switch { "a" => "always", "d" => "by default", _ => null };
            var generated = r.GetString(6) == "s";
            // CockroachDB: a hidden column is a user's NOT VISIBLE one, or one CockroachDB makes itself (rowid, a hash-shard
            // or expression-index column), which is left out as before (OPEN-ITEMS 2026-12-09).
            var hidden = _cockroach && r.GetBoolean(8);
            if (hidden && CockroachDb.CockroachDbSchemaCompare.CockroachHiddenColumn(r.GetString(1))) return;
            List(cols, r.GetInt64(0)).Add(new ModelColumn
            {
                Name = r.GetString(1), Type = r.GetString(2), Nullable = r.GetBoolean(3), Identity = identity,
                Default = generated ? null : S(4), Computed = generated ? S(4) : null, Persisted = generated, Collation = S(7), Hidden = hidden,
            });
        });

        var pks = new Dictionary<long, ModelKey>();
        var uniques = new Dictionary<long, List<ModelKey>>();
        var checks = new Dictionary<long, List<ModelCheck>>();
        var fks = new Dictionary<long, List<ModelFk>>();
        await Each(() =>
        {
            var oid = r.GetInt64(0);
            var name = r.GetString(1);
            var keyCols = A(4);
            switch (r.GetString(2))
            {
                case "p": pks[oid] = new ModelKey { Name = name, Columns = keyCols }; break;
                case "u": List(uniques, oid).Add(new ModelKey { Name = name, Columns = keyCols }); break;
                case "c": List(checks, oid).Add(new ModelCheck { Name = name, Expression = r.GetString(3), Columns = keyCols }); break;
                default:
                    List(fks, oid).Add(new ModelFk
                    {
                        Name = name, Columns = keyCols, RefSchema = r.GetString(5), RefTable = r.GetString(6), RefColumns = A(7),
                        OnDelete = Action(r.GetString(8)), OnUpdate = Action(r.GetString(9)), Deferrable = r.GetBoolean(10),
                    });
                    break;
            }
        });

        var indexes = new Dictionary<long, List<ModelIndex>>();
        await Each(() => List(indexes, r.GetInt64(0)).Add(new ModelIndex
        {
            Name = r.GetString(1), Unique = r.GetBoolean(2), Kind = r.GetString(3), Definition = r.GetString(4), Filter = S(5), Columns = A(6),
        }));

        var modules = new Dictionary<long, ModelModule>();
        await Each(() =>
        {
            var mat = r.GetString(3) == "m";
            var header = mat ? "CREATE MATERIALIZED VIEW " : "CREATE OR REPLACE VIEW ";
            var body = r.GetString(4).TrimEnd().TrimEnd(';');
            modules[r.GetInt64(0)] = new ModelModule
            {
                Schema = r.GetString(1), Name = r.GetString(2), Kind = mat ? ModuleKind.MaterializedView : ModuleKind.View,
                Definition = $"{header}{N(r.GetString(1), r.GetString(2))} AS\n{body};", Columns = A(5),
            };
        });
        await Each(() => modules[r.GetInt64(0)] = new ModelModule
        {
            Schema = r.GetString(1), Name = r.GetString(2), Kind = r.GetString(3) == "p" ? ModuleKind.Procedure : ModuleKind.Function,
            Definition = r.GetString(4).TrimEnd() is var d && d.EndsWith(';') ? d : d + ";", Signature = r.GetString(5), Returns = S(6),
        });
        var triggers = new List<ModelModule>();
        await Each(() => triggers.Add(new ModelModule
        {
            Schema = r.GetString(1), Name = r.GetString(3), Table = r.GetString(2), Kind = ModuleKind.Trigger, Definition = r.GetString(4).TrimEnd() + ";",
            References = [new ModelRef(r.GetString(5), r.GetString(6)), new ModelRef(r.GetString(1), r.GetString(2))],
        }));
        var refs = new Dictionary<long, List<ModelRef>>();
        await Each(() => List(refs, r.GetInt64(0)).Add(new ModelRef(r.GetString(1), r.GetString(2))));

        var sequences = new List<ModelSequence>();
        await Each(() => sequences.Add(new ModelSequence
        {
            Schema = r.GetString(0), Name = r.GetString(1), Type = r.GetString(2), Start = r.GetString(3), Increment = r.GetString(4),
            Min = r.GetString(5), Max = r.GetString(6), Cycle = r.GetBoolean(7),
        }));
        var types = new List<ModelType>();
        await Each(() =>
        {
            if (r.GetString(2) == "e")
            {
                types.Add(new ModelType { Schema = r.GetString(0), Name = r.GetString(1), Kind = "enum", Values = A(3) });
                return;
            }
            var def = new StringBuilder(r.GetString(4));
            if (S(6) is { } dflt) def.Append(" DEFAULT ").Append(dflt);
            if (r.GetBoolean(5)) def.Append(" NOT NULL");
            foreach (var chk in A(7)) def.Append(' ').Append(chk);
            types.Add(new ModelType { Schema = r.GetString(0), Name = r.GetString(1), Kind = "domain", Definition = def.ToString() });
        });
        var notCompared = new List<string>();
        await Each(() =>
        {
            void Note(int i, string what) { var n = Convert.ToInt32(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture); if (n > 0) notCompared.Add($"{n} {what}"); }
            Note(0, "partitions are not compared (only their parent tables)");
            Note(1, "exclusion constraints are not compared");
            Note(2, "aggregates and window functions are not compared");
            Note(3, "composite types are not compared");
            Note(4, "partitioned tables are compared without their PARTITION BY clause");
            Note(5, "indexes on materialized views are not compared");
        });

        return new SchemaModel
        {
            Engine = _cockroach ? Engine.CockroachDb : Engine.Pg, ServerVersion = version, MajorVersion = major, Database = db, CapturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Schemas = schemas.ToArray(), Extensions = extensions.ToArray(),
            Tables = tables.Select(kv => new ModelTable
            {
                Schema = kv.Value.Schema, Name = kv.Value.Name, Columns = WithUses(cols.GetValueOrDefault(kv.Key) ?? []),
                PrimaryKey = pks.GetValueOrDefault(kv.Key), Uniques = (uniques.GetValueOrDefault(kv.Key) ?? []).ToArray(),
                Checks = (checks.GetValueOrDefault(kv.Key) ?? []).ToArray(), Fks = (fks.GetValueOrDefault(kv.Key) ?? []).ToArray(),
                Indexes = (indexes.GetValueOrDefault(kv.Key) ?? []).ToArray(),
            }).ToArray(),
            Modules = modules.Select(kv => kv.Value with { References = (refs.GetValueOrDefault(kv.Key) ?? []).Distinct().ToArray() }).Concat(triggers).ToArray(),
            Sequences = sequences.ToArray(), Types = types.ToArray(), NotCompared = notCompared.ToArray(),
        };
    }

    /// <summary>The table's columns a generated column's expression names (on tokens).</summary>
    static ModelColumn[] WithUses(List<ModelColumn> cols)
    {
        var names = cols.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return cols.Select(c => c.Computed == null ? c : c with
        {
            Uses = PgTokenizer.Tokenize(c.Computed)
                .Select(t => t.Kind == PgTokenKind.Word ? t.Text.ToLowerInvariant() : t.Kind == PgTokenKind.QuotedIdent && t.Text.Length >= 2 ? t.Text[1..^1].Replace("\"\"", "\"") : null)
                .Where(n => n != null && names.Contains(n)).Select(n => n!).Distinct().ToArray(),
        }).ToArray();
    }

    static string Action(string code) => code switch
    {
        "r" => "RESTRICT", "c" => "CASCADE", "n" => "SET NULL", "d" => "SET DEFAULT", _ => "NO ACTION",
    };

    static List<T> List<T>(Dictionary<long, List<T>> map, long key)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        return list;
    }

    // ---------------------------------------------------------------------------------------------- tokens

    static bool PlainName(string s) =>
        s.Length > 0 && (char.IsLower(s[0]) || s[0] == '_') && s.All(ch => char.IsLower(ch) || char.IsDigit(ch) || ch == '_' || ch == '$');

    /// <summary>Token text without trivia: words lower-cased (PostgreSQL folds them), "plain" names unquoted, bodies normalised inside.</summary>
    static List<string> Canonical(string sql)
    {
        var list = new List<string>();
        foreach (var t in PgTokenizer.Tokenize(sql))
        {
            if (t.IsTrivia) continue;
            list.Add(t.Kind switch
            {
                PgTokenKind.Word => t.Text.ToLowerInvariant(),
                PgTokenKind.QuotedIdent when t.Text.Length >= 2 && t.Text[1..^1] is var inner && PlainName(inner) => inner,
                PgTokenKind.DollarString when DollarBody(t.Text) is { } body => "$$ " + string.Join(" ", Canonical(body)) + " $$",
                _ => t.Text,
            });
        }
        return list;
    }

    /// <summary>The text inside $tag$ … $tag$, or null for an unterminated string.</summary>
    static string? DollarBody(string text)
    {
        var close = text.IndexOf('$', 1);
        if (close < 0) return null;
        var tag = text[..(close + 1)];
        return text.Length >= 2 * tag.Length && text.EndsWith(tag, StringComparison.Ordinal) ? text[tag.Length..^tag.Length] : null;
    }

    public IReadOnlyList<string> CodeTokens(string text) => PgTokenizer.Tokenize(text).Where(t => !t.IsTrivia).Select(t => t.Text).ToList();

    /// <summary>
    /// CREATE [OR REPLACE] FUNCTION / PROCEDURE … BEGIN ATOMIC … END [;], as pg_get_functiondef writes a SQL-standard body:
    /// the header, BEGIN ATOMIC at depth 0 with a statement after it, and END as the last word. Fails closed: anything
    /// else is the classifier's to split. A statement hidden between BEGIN ATOMIC and the last END is not hidden where it
    /// matters: the run splits the module at each ';' (PgSplitter, and Npgsql again), so each piece is classified and
    /// guarded, and the first piece fails before it — a body's statements each end in ';', so a body that is not empty is
    /// still open in the first piece (a syntax error). An empty body (BEGIN ATOMIC END) would close it there, so it is
    /// refused: it is one batch anyway, and never needs this. The first piece is read with the splitter itself, which also
    /// splits before a statement keyword without a ';': BEGIN ATOMIC and a body token must be in it, so a header that is
    /// already a whole function (RETURN 1, AS '…') with statements after it is refused.
    /// </summary>
    public bool ModuleIsOneStatement(string script) =>
        OneRoutine(script, standardStrings: true) && (!script.Contains('\\') || OneRoutine(script, standardStrings: false));

    const string PsqlCommand = "a command of psql";

    /// <summary>
    /// A server (or role, or database) with standard_conforming_strings = off reads '\' as an open string, and Npgsql splits
    /// a command the way the server reads it: text from a saved file that holds a backslash must also pass in that reading
    /// (review round 7: <c>RETURN '\' BEGIN ATOMIC SELECT 1 '; INSERT …; --'</c> is one function and a string in the standard
    /// reading, a function and an INSERT in the other). A module is one statement there too (or one SQL-standard body);
    /// an expression has no ';' token, closes only the brackets it opened and has no ',' outside them (an argument list
    /// excepted), as the shared check asks of the standard reading.
    /// <para>In neither reading does a '\' stand outside strings, names and comments: psql takes it for a command of its own
    /// wherever it stands on a line, <c>\! program</c> among them, and no SQL has one there.</para>
    /// </summary>
    public string? ExpressionRefusal(string text, ExpressionPart part)
    {
        if (!text.Contains('\\')) return null;
        if (PgTokenizer.Tokenize(text).Any(ClientLines.IsBackslash)) return PsqlCommand;
        // The parts the script writes through EscapeStrings are checked as it writes them; every other part as it is.
        if (part is ExpressionPart.Expression or ExpressionPart.Check or ExpressionPart.TypeDefinition or ExpressionPart.Module or ExpressionPart.Index)
            text = EscapeStrings(text);
        var tokens = PgTokenizer.Tokenize(text, standardStrings: false);
        // Every token closed at the end in this reading too: a '\' that opens a string here would take in what the
        // script puts after it (review round 8).
        // A module or index is a statement ending in its own ';' (probed on the next line); a part sits mid-line.
        var statement = part is ExpressionPart.Module or ExpressionPart.Index;
        if (PgTokenizer.Tokenize(text + (statement ? "\n;" : " ;"), standardStrings: false).LastOrDefault(t => !t.IsTrivia) is not { Text: ";" }
            || statement && tokens.LastOrDefault(t => !t.IsTrivia) is not { Text: ";" })
            return "a string is left open when strings are read with backslash escapes";
        if (tokens.Any(ClientLines.IsBackslash)) return PsqlCommand;
        if (part is ExpressionPart.Module or ExpressionPart.Index)
            return PgTokenizer.Statements(tokens).Count(st => st.Any(t => !t.IsTrivia)) <= 1 || part == ExpressionPart.Module && OneRoutine(text, standardStrings: false)
                ? null : "more than one statement when strings are read with backslash escapes";
        var code = tokens.Where(t => !t.IsTrivia).Select(t => t.Text).ToList();
        var depth = 0;
        foreach (var t in code)
        {
            if (t is "(" or "[") depth++;
            else if (t is ")" or "]" && --depth < 0) return "not one expression when strings are read with backslash escapes";
            else if (t == ";" || t == "," && depth == 0 && part != ExpressionPart.Signature) return "not one expression when strings are read with backslash escapes";
        }
        return depth == 0 ? null : "not one expression when strings are read with backslash escapes";
    }

    bool OneRoutine(string script, bool standardStrings)
    {
        var code = PgTokenizer.Tokenize(script, standardStrings).Where(t => !t.IsTrivia).ToList();
        while (code.Count > 0 && code[^1].Text == ";") code.RemoveAt(code.Count - 1);
        if (code.Count < 6 || !code[0].Is("CREATE") || !code[^1].Is("END")) return false;
        var at = code[1].Is("OR") && code[2].Is("REPLACE") ? 3 : 1;
        if (!code[at].Is("FUNCTION") && !code[at].Is("PROCEDURE")) return false;
        // The first statement as the run will split it: it must hold the body's BEGIN ATOMIC and a token of the body.
        var first = PgTokenizer.Statements(PgTokenizer.Tokenize(script, standardStrings)).FirstOrDefault()?.Where(t => !t.IsTrivia).ToList() ?? [];
        var depth = 0;
        for (var i = 0; i + 1 < first.Count; i++)
        {
            if (first[i].Text == "(") depth++;
            else if (first[i].Text == ")" && --depth < 0) return false;
            else if (depth == 0 && first[i].Is("BEGIN") && first[i + 1].Is("ATOMIC"))
                return i + 2 < first.Count && !first[i + 2].Is("END") && first[i + 2].Text != ";";
        }
        return false;
    }

    public string NormalizeExpression(string expression)
    {
        var t = Canonical(expression);
        while (t.Count >= 2 && t[0] == "(" && t[^1] == ")" && Matching(t) == t.Count - 1) t = t[1..^1];
        return string.Join(" ", t);
    }

    static int Matching(List<string> t)
    {
        var depth = 0;
        for (var i = 0; i < t.Count; i++)
        {
            if (t[i] == "(") depth++;
            else if (t[i] == ")" && --depth == 0) return i;
        }
        return -1;
    }

    public string NormalizeBody(string definition)
    {
        var t = Canonical(definition);
        var i = 0;
        if (i < t.Count && t[i] is "create" or "alter")
        {
            i++;
            if (i + 1 < t.Count && t[i] == "or" && t[i + 1] == "replace") i += 2;
        }
        var body = new List<string> { "create" };
        body.AddRange(t.Skip(i));
        while (body.Count > 1 && body[^1] == ";") body.RemoveAt(body.Count - 1);
        return string.Join(" ", body);
    }

    public string WithoutHeader(string definition)
    {
        var tokens = PgTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        if (tokens.Count == 0 || !(tokens[0].Is("CREATE") || tokens[0].Is("ALTER"))) return definition;
        var i = tokens.Count > 2 && tokens[1].Is("OR") && tokens[2].Is("REPLACE") ? 3 : 1;
        return i < tokens.Count ? definition[tokens[i].Offset..] : "";
    }

    public string RenameSchema(string sql, string from, string to)
    {
        var tokens = PgTokenizer.Tokenize(sql);
        var sb = new StringBuilder(sql.Length + 16);
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var name = t.Kind switch
            {
                PgTokenKind.Word => t.Text.ToLowerInvariant(),
                PgTokenKind.QuotedIdent when t.Text.Length >= 2 => t.Text[1..^1].Replace("\"\"", "\""),
                _ => null,
            };
            if (name == from && Next(tokens, i) is { } n && n.Text == "." && Prev(tokens, i)?.Text != ".")
                sb.Append(t.Kind == PgTokenKind.Word && PlainName(to) ? to : Q(to)); // keep the original quoting
            else if (t.Kind == PgTokenKind.DollarString && DollarBody(t.Text) is { } body)
            {
                var tag = t.Text[..(t.Text.IndexOf('$', 1) + 1)];
                sb.Append(tag).Append(RenameSchema(body, from, to)).Append(tag);
            }
            else sb.Append(t.Text);
        }
        return sb.ToString();
    }

    static PgToken? Next(List<PgToken> tokens, int i)
    {
        for (var j = i + 1; j < tokens.Count; j++) if (!tokens[j].IsTrivia) return tokens[j];
        return null;
    }

    static PgToken? Prev(List<PgToken> tokens, int i)
    {
        for (var j = i - 1; j >= 0; j--) if (!tokens[j].IsTrivia) return tokens[j];
        return null;
    }

    // ---------------------------------------------------------------------------------------------- DDL

    public string CreateSchema(string schema) => $"CREATE SCHEMA {Q(schema)};";
    public string DropSchema(string schema) => $"DROP SCHEMA {Q(schema)};";
    public string CreateExtension(string name) => $"CREATE EXTENSION IF NOT EXISTS {Q(name)};";
    public string DropExtension(string name) => $"DROP EXTENSION {Q(name)};";

    public string CreateType(ModelType type) => type.Kind == "enum"
        ? $"CREATE TYPE {N(type.Schema, type.Name)} AS ENUM ({string.Join(", ", (type.Values ?? []).Select(Lit))});"
        : $"CREATE DOMAIN {N(type.Schema, type.Name)} AS {EscapeStrings(type.Definition ?? "")};";

    public string DropType(ModelType type) => $"DROP {(type.Kind == "enum" ? "TYPE" : "DOMAIN")} {N(type.Schema, type.Name)};";

    public string? AddEnumValue(ModelType type, string value, string? after) =>
        $"ALTER TYPE {N(type.Schema, type.Name)} ADD VALUE IF NOT EXISTS {Lit(value)}{(after != null ? $" AFTER {Lit(after)}" : "")};";

    public string CreateSequence(ModelSequence s) =>
        $"CREATE SEQUENCE {N(s.Schema, s.Name)} AS {s.Type} START WITH {s.Start} INCREMENT BY {s.Increment}{Bounds(s)};";

    static string Bounds(ModelSequence s) =>
        $"{(s.Min != null ? $" MINVALUE {s.Min}" : " NO MINVALUE")}{(s.Max != null ? $" MAXVALUE {s.Max}" : " NO MAXVALUE")}{(s.Cycle ? " CYCLE" : " NO CYCLE")}";

    public string AlterSequence(ModelSequence from, ModelSequence to) =>
        $"ALTER SEQUENCE {N(to.Schema, to.Name)} AS {to.Type} INCREMENT BY {to.Increment}{Bounds(to)};";

    public string DropSequence(ModelSequence s) => $"DROP SEQUENCE {N(s.Schema, s.Name)};";

    static string ColumnDef(ModelColumn c)
    {
        var sb = new StringBuilder($"{Q(c.Name)} {c.Type}");
        if (c.Collation != null) sb.Append($" COLLATE {c.Collation}");
        if (c.Computed != null) sb.Append($" GENERATED ALWAYS AS ({EscapeStrings(c.Computed)}) STORED");
        if (c.Identity != null) sb.Append($" GENERATED {(c.Identity == "always" ? "ALWAYS" : "BY DEFAULT")} AS IDENTITY");
        if (!c.Nullable) sb.Append(" NOT NULL");
        if (c.Default != null) sb.Append($" DEFAULT {EscapeStrings(c.Default)}");
        if (c.Hidden) sb.Append(" NOT VISIBLE"); // CockroachDB only (the model reader sets it there; a file check refuses it elsewhere)
        return sb.ToString();
    }

    static string KeyDef(ModelKey k, bool primary) =>
        $"CONSTRAINT {Q(k.Name)} {(primary ? "PRIMARY KEY" : "UNIQUE")} ({string.Join(", ", k.Columns.Select(Q))})";

    public string CreateTable(ModelTable t)
    {
        var parts = t.Columns.Select(ColumnDef).ToList();
        if (t.PrimaryKey is { } pk) parts.Add(KeyDef(pk, true));
        parts.AddRange(t.Uniques.Select(u => KeyDef(u, false)));
        parts.AddRange(t.Checks.Select(c => $"CONSTRAINT {Q(c.Name)} {EscapeStrings(c.Expression)}"));
        return $"CREATE TABLE {N(t.Schema, t.Name)} (\n    {string.Join(",\n    ", parts)}\n);";
    }

    public string DropTable(ModelTable t) => $"DROP TABLE {N(t.Schema, t.Name)};";
    public string AddColumn(ModelTable t, ModelColumn c) => $"ALTER TABLE {N(t.Schema, t.Name)} ADD COLUMN {ColumnDef(c)};";
    public string DropColumn(ModelTable t, ModelColumn c) => $"ALTER TABLE {N(t.Schema, t.Name)} DROP COLUMN {Q(c.Name)};";
    public string RenameColumn(ModelTable t, string from, string to) => $"ALTER TABLE {N(t.Schema, t.Name)} RENAME COLUMN {Q(from)} TO {Q(to)};";

    public string[] AlterColumn(ModelTable t, ModelColumn from, ModelColumn to)
    {
        var table = N(t.Schema, t.Name);
        var col = Q(to.Name);
        var list = new List<string>();
        if (from.Type != to.Type || !Equals(from.Collation, to.Collation))
            list.Add($"ALTER TABLE {table} ALTER COLUMN {col} TYPE {to.Type}{(to.Collation != null ? $" COLLATE {to.Collation}" : "")} USING {col}::{to.Type};");
        if (from.Identity != to.Identity)
        {
            if (to.Identity == null) list.Add($"ALTER TABLE {table} ALTER COLUMN {col} DROP IDENTITY;");
            else if (from.Identity == null) list.Add($"ALTER TABLE {table} ALTER COLUMN {col} ADD GENERATED {(to.Identity == "always" ? "ALWAYS" : "BY DEFAULT")} AS IDENTITY;");
            else list.Add($"ALTER TABLE {table} ALTER COLUMN {col} SET GENERATED {(to.Identity == "always" ? "ALWAYS" : "BY DEFAULT")};");
        }
        if (from.Nullable != to.Nullable) list.Add($"ALTER TABLE {table} ALTER COLUMN {col} {(to.Nullable ? "DROP" : "SET")} NOT NULL;");
        if (from.Hidden != to.Hidden) list.Add($"ALTER TABLE {table} ALTER COLUMN {col} SET {(to.Hidden ? "NOT VISIBLE" : "VISIBLE")};");
        return list.ToArray();
    }

    public string? AlterColumnRefusal(ModelColumn from, ModelColumn to) => null;
    public string? DropDefault(ModelTable t, ModelColumn c) => c.Default == null ? null : $"ALTER TABLE {N(t.Schema, t.Name)} ALTER COLUMN {Q(c.Name)} DROP DEFAULT;";
    public string? AddDefault(ModelTable t, ModelColumn c) => c.Default == null ? null : $"ALTER TABLE {N(t.Schema, t.Name)} ALTER COLUMN {Q(c.Name)} SET DEFAULT {EscapeStrings(c.Default)};";
    public string AddKey(ModelTable t, ModelKey k, bool primary) => $"ALTER TABLE {N(t.Schema, t.Name)} ADD {KeyDef(k, primary)};";
    public string DropConstraint(ModelTable t, string name) => $"ALTER TABLE {N(t.Schema, t.Name)} DROP CONSTRAINT {Q(name)};";
    public string AddCheck(ModelTable t, ModelCheck c) => $"ALTER TABLE {N(t.Schema, t.Name)} ADD CONSTRAINT {Q(c.Name)} {EscapeStrings(c.Expression)};";

    public string CreateIndex(ModelTable t, ModelIndex i) => Terminated(EscapeStrings((i.Definition ?? throw new InvalidOperationException($"Index {i.Name} has no definition.")).Trim()), ";");

    /// <summary>
    /// <paramref name="text"/> with each plain <c>'…'</c> literal that holds a backslash written as <c>E'…'</c>, its
    /// backslashes doubled (on tokens): it then reads the same whether the server reads strings with backslash escapes
    /// (<c>standard_conforming_strings = off</c>) or not, where <c>'\'</c> would be an open string there (a default such as
    /// <c>split_part(path, '\'::text, 1)</c>, OPEN-ITEMS 2026-12-09). Left as it is where the literal follows a word (N'…',
    /// U&amp;'…') or stands next to another string: a literal on the next line continues the first in its reading, so an E
    /// here would change how the second one ends. Such text is still refused by <see cref="ExpressionRefusal"/>.
    /// </summary>
    internal static string EscapeStrings(string text)
    {
        if (!text.Contains('\\')) return text;
        var tokens = PgTokenizer.Tokenize(text).Where(t => !t.IsTrivia).ToList();
        StringBuilder? sb = null;
        var copied = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == PgTokenKind.String && t.Text[0] == '\'' && t.Text.Contains('\\') && ClosedPlainString(t.Text)
                && (t.Offset == 0 || !(SqlChars.IsIdentPart(text[t.Offset - 1]) || text[t.Offset - 1] is '&' or '\''))
                && !(i > 0 && tokens[i - 1].Kind == PgTokenKind.String) && !(i + 1 < tokens.Count && tokens[i + 1].Kind == PgTokenKind.String))
            {
                sb ??= new StringBuilder(text.Length + 8);
                sb.Append(text, copied, t.Offset - copied).Append('E').Append(t.Text.Replace("\\", "\\\\", StringComparison.Ordinal));
                copied = t.Offset + t.Length;
            }
        }
        return sb == null ? text : sb.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>A plain literal's token closed by its last quote ('' inside is a quote).</summary>
    static bool ClosedPlainString(string token)
    {
        for (var i = 1; i < token.Length; i++)
        {
            if (token[i] != '\'') continue;
            if (i + 1 < token.Length && token[i + 1] == '\'') { i++; continue; }
            return i == token.Length - 1;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="sql"/> ended by <paramref name="terminator"/>, on a line of its own when the text ends in a line
    /// comment (the comment would take it in, and the step would run on into the next: D1 review round 11).
    /// </summary>
    static string Terminated(string sql, string terminator)
    {
        var tokens = PgTokenizer.Tokenize(sql);
        if (tokens.LastOrDefault(t => !t.IsTrivia).Text == terminator) return sql;
        var last = tokens.LastOrDefault();
        return sql + (last.Kind == PgTokenKind.Comment && last.Text.StartsWith("--", StringComparison.Ordinal) ? "\n" : "") + terminator;
    }
    public string DropIndex(ModelTable t, ModelIndex i) => $"DROP INDEX {N(t.Schema, i.Name)};";

    public string AddFk(ModelTable t, ModelFk f) =>
        $"ALTER TABLE {N(t.Schema, t.Name)} ADD CONSTRAINT {Q(f.Name)} FOREIGN KEY ({string.Join(", ", f.Columns.Select(Q))}) " +
        $"REFERENCES {N(f.RefSchema, f.RefTable)} ({string.Join(", ", f.RefColumns.Select(Q))}) ON DELETE {f.OnDelete} ON UPDATE {f.OnUpdate}{(f.Deferrable ? " DEFERRABLE" : "")};";

    public string CreateModule(ModelModule m, int targetMajor)
    {
        var def = EscapeStrings((m.Definition ?? throw new InvalidOperationException($"{m.Schema}.{m.Name} has no definition.")).Trim());
        if (m.Kind == ModuleKind.Trigger && targetMajor >= 14)
        {
            // CREATE OR REPLACE TRIGGER (PostgreSQL 14+), on the token stream.
            var first = PgTokenizer.Tokenize(def).FirstOrDefault(t => !t.IsTrivia);
            if (first.Is("CREATE")) def = def[..(first.Offset + first.Length)] + " OR REPLACE" + def[(first.Offset + first.Length)..];
        }
        // The statement ends in its own ';' (the reader writes one; a saved file may not).
        return Terminated(def, ";");
    }

    /// <summary>
    /// CREATE OR REPLACE cannot change a routine's result type, drop or retype a view's columns, or replace a materialized
    /// view (or a trigger before 14): those are dropped and created.
    /// </summary>
    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor)
    {
        if (existing == null) return false;
        if (existing.Kind != wanted.Kind) return true;
        return wanted.Kind switch
        {
            ModuleKind.MaterializedView => true,
            ModuleKind.Trigger => targetMajor < 14,
            ModuleKind.Function or ModuleKind.Procedure => existing.Returns != wanted.Returns,
            ModuleKind.View => !ViewColumnsAppendOnly(existing.Columns ?? [], wanted.Columns ?? []),
            _ => false,
        };
    }

    static bool ViewColumnsAppendOnly(string[] existing, string[] wanted) =>
        wanted.Length >= existing.Length && existing.Select((c, i) => c == wanted[i]).All(x => x);

    public bool DependencyBlocks(ModelModule dependent) => true;

    public string DropModule(ModelModule m) => m.Kind switch
    {
        ModuleKind.View => $"DROP VIEW {N(m.Schema, m.Name)};",
        ModuleKind.MaterializedView => $"DROP MATERIALIZED VIEW {N(m.Schema, m.Name)};",
        ModuleKind.Procedure => $"DROP PROCEDURE {N(m.Schema, m.Name)}({m.Signature});",
        ModuleKind.Trigger => $"DROP TRIGGER {Q(m.Name)} ON {N(m.Schema, m.Table!)};",
        _ => $"DROP FUNCTION {N(m.Schema, m.Name)}({m.Signature});",
    };

    /// <summary>Views store parsed queries and follow table changes themselves.</summary>
    public string? RefreshModule(ModelModule m) => null;

    /// <summary>PostgreSQL refuses ALTER VIEW for a materialized view (42809, "is not a view"): its row in the snapshot notes that it is one.</summary>
    public string RenameObject(RefKind kind, string schema, string name, string newName, string? note) =>
        kind == RefKind.View && note == PostgresMetadata.MaterializedViewNote
            ? $"ALTER MATERIALIZED VIEW {N(schema, name)} RENAME TO {Q(newName)};" : RenameObject(kind, schema, name, newName);

    public string RenameObject(RefKind kind, string schema, string name, string newName)
    {
        var what = kind switch
        {
            RefKind.View => "VIEW", RefKind.Function => "FUNCTION", RefKind.Procedure => "PROCEDURE", RefKind.Type => "TYPE", RefKind.Sequence => "SEQUENCE", _ => "TABLE",
        };
        return $"ALTER {what} {N(schema, name)} RENAME TO {Q(newName)};";
    }

    public string RenameIdentifier(string expression, string from, string to)
    {
        var sb = new StringBuilder(expression.Length + 8);
        foreach (var t in PgTokenizer.Tokenize(expression))
        {
            var name = t.Kind switch
            {
                PgTokenKind.Word => t.Text.ToLowerInvariant(),
                PgTokenKind.QuotedIdent when t.Text.Length >= 2 => t.Text[1..^1].Replace("\"\"", "\""),
                _ => null,
            };
            sb.Append(name == from ? (t.Kind == PgTokenKind.Word && PlainName(to) ? to : Q(to)) : t.Text);
        }
        return sb.ToString();
    }

    public string Wrap(IReadOnlyList<MigrationStep> steps, string header)
    {
        var sb = new StringBuilder(header.TrimEnd()).Append("\n\n");
        var before = steps.Where(s => s.Phase == MigrationPhase.BeforeTransaction).ToList();
        if (before.Count > 0)
        {
            sb.Append("-- Runs before the transaction: an enum value added inside a transaction cannot be used in it.\n");
            sb.Append("-- ADD VALUE IF NOT EXISTS only adds, so running it again is harmless.\n");
            foreach (var s in before) sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append('\n');
            sb.Append('\n');
        }
        sb.Append("BEGIN;\n\n");
        foreach (var s in steps.Where(s => s.Phase != MigrationPhase.BeforeTransaction))
            sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        sb.Append("COMMIT;\n");
        return sb.ToString();
    }
}
