using System.Data.Common;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// CockroachDB's catalog metadata (Phase D6, §8). Objects are read from its <c>pg_catalog</c>, whose OIDs are stable
/// descriptor ids. PostgreSQL's change markers cannot be used: CockroachDB has no <c>xmin</c> and no
/// <c>hashtextextended</c>, and <c>crdb_internal</c> (descriptor versions, modification times) is closed to ordinary
/// sessions from v26 (<c>allow_unsafe_internals</c>). Each marker is therefore an FNV-64a hash, computed server-side in
/// one query per refresh, of the catalog text its snapshot row is built from: a relation's columns (name, type, null,
/// hidden, default), indexes, constraints with their definitions, comments and a view's text; a routine's source,
/// signature, strictness, security and settings, and comment; a trigger's events, state, arguments, condition and its function's source; an enum's labels or
/// a composite type's columns. A change to any of them changes the marker; nothing else does. Details, definitions and dependencies reuse
/// the PostgreSQL queries in their CockroachDB mode. Every read is Querithm's own and read-only, so a <c>40001</c> retry
/// error runs it again (<see cref="CockroachDbErrors.ReadAsync{T}"/>).
/// </summary>
public sealed class CockroachDbMetadata : IMetadataProvider
{
    readonly PostgresMetadata _pg = new(cockroach: true);

    /// <summary>Schemas that hold the cluster's own catalogs, never user objects.</summary>
    internal const string SystemSchemas = "n.nspname NOT IN ('pg_catalog','information_schema','crdb_internal','pg_extension')";

    /// <summary>The note a materialized view's snapshot row carries (its rename is ALTER MATERIALIZED VIEW).</summary>
    public const string MaterializedViewNote = "materialized view";

    /// <summary>
    /// Every marker part is one join per catalog, aggregated per object: CockroachDB's <c>pg_catalog</c> tables are virtual
    /// (made for each read), so a sub-select per object read them once per object — measured on the #9.crdb schema (600
    /// tables, 150 views, v26.2): over 4.5 minutes for the first form of this query, 1.2 s with the joins. A view's text comes
    /// from <c>pg_views</c> / <c>pg_matviews</c> (<c>pg_get_viewdef</c> cost about 120 ms a call there), a trigger's from its
    /// <c>pg_trigger</c> columns rather than <c>pg_get_triggerdef</c>, and a constraint's from CockroachDB's own
    /// <c>pg_constraint.condef</c>.
    /// </summary>
    internal static readonly string StampsSql = $"""
        WITH rel AS (
          SELECT c.oid, n.nspname, c.relname, c.relkind
          FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
          WHERE c.relkind IN ('r','v','m','S','c') AND {SystemSchemas}
        ),
        cols AS (
          SELECT a.attrelid AS id, string_agg(concat_ws(':', a.attnum::text, a.attname, a.atttypid::text, a.atttypmod::text, a.attnotnull::text,
                                               a.attishidden::text, COALESCE(pg_get_expr(d.adbin, d.adrelid), '')), ',' ORDER BY a.attnum) AS s
          FROM pg_attribute a JOIN rel ON rel.oid = a.attrelid
          LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
          WHERE a.attnum > 0 AND NOT a.attisdropped
          GROUP BY a.attrelid
        ),
        idx AS (
          SELECT i.indrelid AS id, string_agg(concat_ws(':', i.indexrelid::text, ic.relname, i.indisunique::text, i.indisprimary::text,
                                               i.indkey::text, i.indnkeyatts::text, i.indoption::text, COALESCE(pg_get_expr(i.indpred, i.indrelid), '')),
                                     ',' ORDER BY i.indexrelid) AS s
          FROM pg_index i JOIN rel ON rel.oid = i.indrelid JOIN pg_class ic ON ic.oid = i.indexrelid
          GROUP BY i.indrelid
        ),
        con AS (
          SELECT k.conrelid AS id, string_agg(concat_ws(':', k.oid::text, k.conname, k.contype::text, COALESCE(k.condef, '')), ',' ORDER BY k.oid) AS s
          FROM pg_constraint k JOIN rel ON rel.oid = k.conrelid
          GROUP BY k.conrelid
        ),
        des AS (
          SELECT ds.objoid AS id, ds.classoid, string_agg(ds.objsubid::text || ':' || ds.description, ',' ORDER BY ds.objsubid) AS s
          FROM pg_description ds
          WHERE ds.classoid IN ('pg_class'::regclass, 'pg_proc'::regclass, 'pg_type'::regclass)
          GROUP BY ds.objoid, ds.classoid
        ),
        vw AS (
          SELECT r.oid AS id, v.definition AS s FROM rel r JOIN pg_views v ON v.schemaname = r.nspname AND v.viewname = r.relname WHERE r.relkind = 'v'
          UNION ALL
          SELECT r.oid, m.definition FROM rel r JOIN pg_matviews m ON m.schemaname = r.nspname AND m.matviewname = r.relname WHERE r.relkind = 'm'
        ),
        relmark AS (
          SELECT r.oid, r.nspname, r.relname, r.relkind,
                 concat_ws('|', r.relname, r.relkind::text, COALESCE(cols.s, ''), COALESCE(idx.s, ''), COALESCE(con.s, ''), COALESCE(des.s, ''),
                           COALESCE(vw.s, '')) AS m
          FROM rel r LEFT JOIN cols ON cols.id = r.oid LEFT JOIN idx ON idx.id = r.oid LEFT JOIN con ON con.id = r.oid
          LEFT JOIN des ON des.id = r.oid AND des.classoid = 'pg_class'::regclass LEFT JOIN vw ON vw.id = r.oid
        ),
        enums AS (
          SELECT e.enumtypid AS id, string_agg(e.enumlabel, ',' ORDER BY e.enumsortorder) AS s FROM pg_enum e GROUP BY e.enumtypid
        )
        SELECT oid::INT8, nspname, relname, relkind::text, fnv64a(m), NULL::text, NULL::INT8,
               CASE WHEN relkind = 'm' THEN '{MaterializedViewNote}' END
        FROM relmark WHERE relkind <> 'c'
        UNION ALL
        SELECT p.oid::INT8, n.nspname, p.proname, CASE WHEN p.prokind = 'p' THEN 'P' WHEN p.proretset THEN 'T' ELSE 'F' END,
               fnv64a(concat_ws('|', p.proname, p.prokind::text, p.prosrc, p.proargtypes::text, COALESCE(p.proallargtypes::text, ''),
                 COALESCE(p.proargnames::text, ''), COALESCE(p.proargmodes::text, ''), p.prorettype::text, p.proretset::text,
                 p.provolatile::text, p.proisstrict::text, p.proleakproof::text, p.prosecdef::text, COALESCE(p.proconfig::text, ''),
                 COALESCE(des.s, ''))),
               pg_get_function_result(p.oid), NULL::INT8, NULL::text
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        LEFT JOIN des ON des.id = p.oid AND des.classoid = 'pg_proc'::regclass
        WHERE p.prokind IN ('f','p') AND {SystemSchemas}
        UNION ALL
        SELECT t.oid::INT8, n.nspname, t.tgname, 'G',
               fnv64a(concat_ws('|', t.tgname, t.tgtype::text, t.tgenabled::text, t.tgfoid::text, COALESCE(t.tgargs::text, ''),
                 COALESCE(t.tgattr::text, ''), COALESCE(t.tgqual::text, ''), f.prosrc)),
               NULL::text, t.tgrelid::INT8, NULL::text
        FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_proc f ON f.oid = t.tgfoid
        WHERE NOT t.tgisinternal AND c.relkind IN ('r','v','m') AND {SystemSchemas}
        UNION ALL
        SELECT CASE WHEN t.typtype = 'c' THEN t.typrelid ELSE t.oid END::INT8, n.nspname, t.typname, 'Y' || t.typtype::text,
               fnv64a(concat_ws('|', t.typname, t.typtype::text, COALESCE(des.s, ''), COALESCE(enums.s, ''), COALESCE(rm.m, ''))),
               NULL::text, NULL::INT8, CASE t.typtype WHEN 'e' THEN 'enum' ELSE 'composite type' END
        FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
        LEFT JOIN relmark rm ON rm.oid = t.typrelid AND t.typtype = 'c'
        LEFT JOIN des ON des.id = t.oid AND des.classoid = 'pg_type'::regclass
        LEFT JOIN enums ON enums.id = t.oid
        WHERE t.typtype IN ('e','c') AND (t.typtype <> 'c' OR rm.relkind = 'c') AND {SystemSchemas}
        """;

    public Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection c, CancellationToken ct) => CockroachDbErrors.ReadAsync<IReadOnlyList<ObjectStamp>>(async t =>
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = StampsSql;
        await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
        var list = new List<ObjectStamp>();
        while (await r.ReadAsync(t).ConfigureAwait(false))
        {
            var kind = r.GetString(3) switch
            {
                "r" => ObjectKind.Table, "v" or "m" => ObjectKind.View, "S" => ObjectKind.Sequence,
                "P" => ObjectKind.Proc, "T" => ObjectKind.Tvf, "G" => ObjectKind.Trigger, "Ye" or "Yc" => ObjectKind.Type, _ => ObjectKind.Func,
            };
            list.Add(new ObjectStamp(r.GetInt64(0), r.GetString(1), r.GetString(2), kind, r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6),
                Note: r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return list;
    }, ct);

    public Task<MetadataBundle> GetDetailsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) =>
        CockroachDbErrors.ReadAsync(t => _pg.GetDetailsAsync(c, objectIds, t), ct);

    public Task<string?> GetDefinitionAsync(DbConnection c, ObjectRef obj, CancellationToken ct) =>
        CockroachDbErrors.ReadAsync(t => _pg.GetDefinitionAsync(c, obj, t), ct);

    /// <summary>
    /// The text find usages reads (and caches): a view's from <c>pg_views</c> / <c>pg_matviews</c> rather than
    /// <c>pg_get_viewdef</c> (about 120 ms a call on CockroachDB, measured v26.2), a routine's from
    /// <c>pg_get_functiondef</c>, a trigger's from <c>pg_get_triggerdef</c>. CockroachDB writes the names in them as
    /// database.schema.name. <c>crdb_internal.create_statements</c> is closed to ordinary sessions from v26.
    /// </summary>
    internal const string DefinitionsSql = """
        SELECT p.oid::INT8, pg_get_functiondef(p.oid) FROM pg_proc p WHERE p.oid = ANY(@ids::OID[]) AND p.prokind IN ('f','p')
        UNION ALL
        SELECT c.oid::INT8, 'CREATE OR REPLACE VIEW ' || quote_ident(n.nspname) || '.' || quote_ident(c.relname) || ' AS' || chr(10) || v.definition
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace JOIN pg_views v ON v.schemaname = n.nspname AND v.viewname = c.relname
        WHERE c.oid = ANY(@ids::OID[]) AND c.relkind = 'v'
        UNION ALL
        SELECT c.oid::INT8, 'CREATE MATERIALIZED VIEW ' || quote_ident(n.nspname) || '.' || quote_ident(c.relname) || ' AS' || chr(10) || m.definition
        FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace JOIN pg_matviews m ON m.schemaname = n.nspname AND m.matviewname = c.relname
        WHERE c.oid = ANY(@ids::OID[]) AND c.relkind = 'm'
        UNION ALL
        SELECT t.oid::INT8, pg_get_triggerdef(t.oid, true) || ';' FROM pg_trigger t WHERE t.oid = ANY(@ids::OID[]) AND NOT t.tgisinternal
        """;

    public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) =>
        CockroachDbErrors.ReadAsync<IReadOnlyList<(long Id, string? Definition)>>(async t =>
        {
            var list = new List<(long, string?)>();
            foreach (var chunk in objectIds.Chunk(500))
            {
                await using var cmd = (NpgsqlCommand)c.CreateCommand();
                cmd.CommandText = DefinitionsSql;
                cmd.Parameters.AddWithValue("ids", chunk.ToArray());
                await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
                while (await r.ReadAsync(t).ConfigureAwait(false)) list.Add((r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1)));
            }
            return list;
        }, ct);

    /// <summary>
    /// What pg_trigger and pg_rewrite show: a trigger's table and function, a table's triggers. CockroachDB leaves
    /// pg_depend empty (v26.2), so a view's tables and a table's views and routines are not listed (§16 D6).
    /// </summary>
    public Task<Dependency[]> GetDependenciesAsync(DbConnection c, ObjectRef obj, CancellationToken ct) =>
        CockroachDbErrors.ReadAsync(t => _pg.GetDependenciesAsync(c, obj, t), ct);

    /// <summary>
    /// CREATE becomes CREATE OR REPLACE for functions, procedures, views and triggers: CockroachDB has all four (measured
    /// v26.2); the PostgreSQL rule gates triggers on PostgreSQL 14, so the version passed is one that has it.
    /// </summary>
    public string ToEditableScript(string definition, Capabilities caps) => _pg.ToEditableScript(definition, caps with { MajorVersion = 14 });

    /// <summary>
    /// Row counts are estimates from the table statistics, as <c>SHOW TABLES</c> gives them (<c>estimated_row_count</c>):
    /// CockroachDB keeps no <c>pg_class.reltuples</c> (always NULL) and closes <c>crdb_internal.table_row_statistics</c>
    /// to ordinary sessions from v26 (measured v26.2.13). A table whose statistics were not collected yet reads 0; views and
    /// sequences get no count (unknown; SHOW TABLES says 0 for them). The rows are matched to the snapshot's object ids by schema and name in the current database.
    /// </summary>
    internal const string RowCountsSql =
        "SELECT c.oid::INT8, s.estimated_row_count FROM [SHOW TABLES] AS s"
        + " JOIN pg_catalog.pg_namespace AS n ON n.nspname = s.schema_name"
        + " JOIN pg_catalog.pg_class AS c ON c.relnamespace = n.oid AND c.relname = s.table_name"
        + " WHERE s.type IN ('table', 'materialized view')";

    public Task<RowCount[]> GetRowCountsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) =>
        CockroachDbErrors.ReadAsync(async t =>
        {
            // One read of SHOW TABLES for the whole database (it lists every table anyway), matched to the ids asked for.
            var wanted = objectIds.ToHashSet();
            var list = new List<RowCount>();
            await using var cmd = (NpgsqlCommand)c.CreateCommand();
            cmd.CommandText = RowCountsSql;
            await using var r = await cmd.ExecuteReaderAsync(t).ConfigureAwait(false);
            while (await r.ReadAsync(t).ConfigureAwait(false))
                if (wanted.Contains(r.GetInt64(0)))
                    list.Add(new RowCount { ObjectId = r.GetInt64(0), Rows = r.IsDBNull(1) ? null : r.GetInt64(1), Estimated = true });
            return list.ToArray();
        }, ct);

    public Task<string[]?> SearchPathAsync(DbConnection c, CancellationToken ct) => CockroachDbErrors.ReadAsync(t => _pg.SearchPathAsync(c, t), ct);
}
