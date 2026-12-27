using System.Data.Common;
using System.Text;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres;

/// <summary>Catalog metadata for PostgreSQL (§8). xmin is the change marker since PostgreSQL has no modify date.</summary>
public sealed class PostgresMetadata : IMetadataProvider
{
    /// <summary>
    /// CockroachDB's catalog (Phase D6, read through <see cref="CockroachDb.CockroachDbMetadata"/>): the same detail
    /// queries, but hidden columns (the implicit <c>rowid</c> key) are left out, and routine arguments are read with every
    /// array present (CockroachDB's multi-array unnest returns no rows when one of them is NULL; PostgreSQL pads it).
    /// </summary>
    readonly bool _cockroach;

    public PostgresMetadata() { }

    internal PostgresMetadata(bool cockroach) => _cockroach = cockroach;

    const string SystemSchemas = "n.nspname NOT IN ('pg_catalog','information_schema') AND n.nspname NOT LIKE 'pg\\_toast%' AND n.nspname NOT LIKE 'pg\\_temp%'";

    /// <summary>
    /// A user trigger on a partitioned table is cloned onto every partition; the clones are not internal from
    /// PostgreSQL 13 and depend on their parent trigger (pg_depend, every version — tgparentid only exists from 13).
    /// Only the parent can be dropped or replaced, so the clones stay out of the snapshot. Expects pg_trigger as t.
    /// </summary>
    internal const string NotPartitionClone =
        "NOT EXISTS (SELECT 1 FROM pg_depend pd WHERE pd.classid = 'pg_trigger'::regclass AND pd.objid = t.oid AND pd.refclassid = 'pg_trigger'::regclass)";

    public async Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection c, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        // A relation's marker hashes what its snapshot row is read from: its pg_class row, its columns (max pg_attribute
        // xmin: column changes do not always touch pg_class), and the oid and xmin of each of its indexes, constraints and
        // column defaults. CREATE INDEX updates pg_class in place (the xmin stays), and a new or dropped index, primary or
        // foreign key changes neither of the first two: the old marker saw none of them (completion audit 2026-11-25, H13).
        // Each list is read through its catalog's index on the relation (pg_index_indrelid_index,
        // pg_constraint_conrelid_contypid_conname_index, pg_attrdef_adrelid_adnum_index). An index's own pg_class row is
        // in its entry too: ALTER INDEX … RENAME changes only that row (G#12). Each part is COALESCEd, so a relation with
        // no indexes cannot read like one whose list moved over a place (concat_ws skips NULLs).
        // The 'm' of a materialized view only sets its marker apart from the one stored before its note was (2026-12-27): a note is
        // stored with an object that changed, and a rename needs it.
        // The hash is hashtextextended, not md5(): md5() fails on a server in FIPS mode (PostgreSQL 14+ built with
        // OpenSSL), which would end every refresh in error. It exists from PostgreSQL 11, as pg_proc.prokind (below) does.
        // Measured 2026-11-25 on the §14 fixture (PostgreSQL 16, 762 relations), the relations part, median of 20: 3.58 ms
        // before the audit, 8.55 ms with md5, 8.58 ms now.
        // Triggers (user-defined, not the internal FK ones): (pg_trigger.xmin << 32) | the trigger function's xmin, so
        // CREATE OR REPLACE TRIGGER and a replaced function both count as a change. The function itself stays a Func.
        cmd.CommandText = $"""
            SELECT c.oid::bigint, n.nspname, c.relname, c.relkind::text,
                   hashtextextended(concat_ws('|', {RelationMarker}, COALESCE(fs.srvname, ''), CASE WHEN c.relkind = 'm' THEN 'm' END), 0),
                   NULL::text, NULL::bigint,
                   CASE WHEN c.relkind = 'f' THEN CASE WHEN fs.srvname IS NOT NULL THEN 'foreign table · ' || fs.srvname ELSE 'foreign table' END
                        WHEN c.relkind = 'm' THEN '{MaterializedViewNote}' WHEN {IsParent} THEN '{ParentNote}' END,
                   NULL::text[]
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_foreign_table ft ON ft.ftrelid = c.oid AND c.relkind = 'f'
            LEFT JOIN pg_foreign_server fs ON fs.oid = ft.ftserver
            WHERE c.relkind IN ('r','p','v','m','f','S') AND {SystemSchemas}
            UNION ALL
            SELECT p.oid::bigint, n.nspname, p.proname,
                   CASE WHEN p.prokind = 'p' THEN 'P' WHEN p.proretset THEN 'T' ELSE 'F' END,
                   (p.xmin::text::bigint << 32) | COALESCE({Description("p.oid", "pg_proc")}, 0), pg_get_function_result(p.oid), NULL::bigint,
                   'extension · ' || x.extname, NULL::text[]
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            LEFT JOIN pg_depend d ON d.classid = 'pg_proc'::regclass AND d.objid = p.oid AND d.deptype = 'e'
            LEFT JOIN pg_extension x ON x.oid = d.refobjid
            WHERE p.prokind IN ('f','p') AND {SystemSchemas}
            UNION ALL
            SELECT t.oid::bigint, n.nspname, t.tgname, 'G',
                   (t.xmin::text::bigint << 32) | f.xmin::text::bigint, NULL::text, t.tgrelid::bigint,
                   NULL::text, NULL::text[]
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_proc f ON f.oid = t.tgfoid
            WHERE NOT t.tgisinternal AND {NotPartitionClone} AND c.relkind IN ('r','p','v','m','f') AND {SystemSchemas}
            UNION ALL
            SELECT CASE WHEN t.typtype = 'c' THEN t.typrelid ELSE t.oid END::bigint, n.nspname, t.typname, 'Y' || t.typtype::text,
                   hashtextextended(concat_ws('|', t.xmin::text, COALESCE({Description("t.oid", "pg_type")}::text, ''),
                     COALESCE((SELECT string_agg(e.enumlabel, ',' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid = t.oid), ''),
                     COALESCE((SELECT string_agg(k.oid::text || ':' || k.xmin::text, ',' ORDER BY k.oid) FROM pg_constraint k WHERE k.contypid = t.oid), ''),
                     CASE WHEN t.typtype = 'c' THEN {RelationMarker} END), 0),
                   CASE WHEN t.typtype = 'd' THEN format_type(t.typbasetype, t.typtypmod) END, NULL::bigint,
                   CASE t.typtype WHEN 'e' THEN 'enum' WHEN 'd' THEN 'domain' ELSE 'composite type' END, NULL::text[]
            FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace
            LEFT JOIN pg_class c ON c.oid = t.typrelid AND t.typtype = 'c'
            WHERE t.typtype IN ('e','d','c') AND (t.typtype <> 'c' OR c.relkind = 'c') AND {SystemSchemas}
            UNION ALL
            SELECT s.oid::bigint, ''::text, s.srvname, 'FS',
                   hashtextextended(concat_ws('|', s.xmin::text, w.fdwname, COALESCE(s.srvtype, ''), COALESCE(s.srvversion, ''), COALESCE(array_to_string(s.srvoptions, ','), '')), 0),
                   NULL::text, NULL::bigint,
                   w.fdwname, s.srvoptions
            FROM pg_foreign_server s JOIN pg_foreign_data_wrapper w ON w.oid = s.srvfdw
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<ObjectStamp>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var code = r.GetString(3);
            var kind = code switch
            {
                "r" or "p" or "f" => ObjectKind.Table, "v" or "m" => ObjectKind.View, "S" => ObjectKind.Sequence,
                "P" => ObjectKind.Proc, "T" => ObjectKind.Tvf, "G" => ObjectKind.Trigger, "FS" => ObjectKind.ForeignServer,
                "Ye" or "Yd" or "Yc" => ObjectKind.Type, _ => ObjectKind.Func,
            };
            var note = code == "FS"
                ? FormatForeignServerNote(r.IsDBNull(7) ? "" : r.GetString(7), r.IsDBNull(8) ? null : r.GetFieldValue<string[]>(8))
                : (r.IsDBNull(7) ? null : r.GetString(7));
            list.Add(new ObjectStamp(r.GetInt64(0), r.GetString(1), r.GetString(2), kind, r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6), Note: note));
        }
        return list;
    }

    /// <summary>Allowlist of non-secret pg_foreign_server option keys (§13 rule 1: never expose credentials/keys/tokens).</summary>
    static readonly HashSet<string> SafeForeignOptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "hostaddr", "port", "dbname", "database", "schema_name", "table_name",
        "filename", "format", "service", "use_remote_estimate", "fetch_size", "updatable",
    };

    /// <summary>Filters pg_foreign_server.srvoptions to allowlisted non-secret key/value pairs; <paramref name="omitted"/> is true when any option was dropped.</summary>
    internal static List<(string Key, string Value)> SafeForeignOptions(string[]? rawOptions, out bool omitted)
    {
        omitted = false;
        var safe = new List<(string Key, string Value)>();
        if (rawOptions is null) return safe;
        foreach (var entry in rawOptions)
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0) { omitted = true; continue; }
            var key = entry[..eq].Trim();
            var val = entry[(eq + 1)..];
            if (!SafeForeignOptionKeys.Contains(key)) { omitted = true; continue; }
            safe.Add((key, val));
        }
        return safe;
    }

    /// <summary>Concise non-secret Explorer note for a PostgreSQL foreign server (e.g. "postgres_fdw · db.internal:5432/crm").</summary>
    internal static string? FormatForeignServerNote(string fdwName, string[]? rawOptions)
    {
        var opts = SafeForeignOptions(rawOptions, out _);
        string? Get(string k) => opts.FirstOrDefault(x => string.Equals(x.Key, k, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } v ? v : null;
        var host = Get("host") ?? Get("hostaddr") ?? Get("service");
        var port = Get("port");
        var db = Get("dbname") ?? Get("database");
        var file = Get("filename");
        string? target = null;
        if (host != null)
        {
            var hp = port != null ? $"{host}:{port}" : host;
            target = db != null ? $"{hp}/{db}" : hp;
        }
        else if (db != null) target = db;
        else if (file != null) target = file;
        if (string.IsNullOrWhiteSpace(fdwName)) return target;
        return target == null ? fdwName : $"{fdwName} · {target}";
    }

    /// <summary>The note of a materialized view: every ALTER of it must say MATERIALIZED (<see cref="PostgresSchemaCompare.RenameObject(RefKind, string, string, string, string?)"/>).</summary>
    internal const string MaterializedViewNote = "materialized view";
    /// <summary>
    /// The note of a plain table other tables inherit from: a SELECT of it shows their rows too, and no key is unique across
    /// them, so its rows are not edited (<see cref="PostgresProvider.Proven"/>). A partitioned table's key holds for every partition.
    /// </summary>
    internal const string ParentNote = "has child tables";
    const string IsParent = "c.relkind = 'r' AND c.relhassubclass AND EXISTS (SELECT 1 FROM pg_inherits ih WHERE ih.inhparent = c.oid)";

    /// <summary>
    /// Phase 1 item 7: the xmin of an object's own description (COMMENT ON), as a bigint or NULL; read through
    /// pg_description_o_c_o_index. COMMENT ON changes no other catalog row, so markers include it.
    /// </summary>
    static string Description(string oid, string catalog) =>
        $"(SELECT ds.xmin::text::bigint FROM pg_description ds WHERE ds.objoid = {oid} AND ds.classoid = '{catalog}'::regclass AND ds.objsubid = 0)";

    /// <summary>What a relation's marker hashes (see <see cref="GetStampsAsync"/>); expects pg_class as c.</summary>
    const string RelationMarker = $"""
        concat_ws('|', COALESCE(c.xmin::text, ''), CASE WHEN {IsParent} THEN 'parent' END,
            COALESCE((SELECT max(a.xmin::text::bigint)::text FROM pg_attribute a WHERE a.attrelid = c.oid), ''),
            COALESCE((SELECT string_agg(i.indexrelid::text || ':' || i.xmin::text || ':' || ic.xmin::text, ',' ORDER BY i.indexrelid)
                      FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid WHERE i.indrelid = c.oid), ''),
            COALESCE((SELECT string_agg(k.oid::text || ':' || k.xmin::text, ',' ORDER BY k.oid) FROM pg_constraint k WHERE k.conrelid = c.oid), ''),
            COALESCE((SELECT string_agg(d.oid::text || ':' || d.xmin::text, ',' ORDER BY d.oid) FROM pg_attrdef d WHERE d.adrelid = c.oid), ''),
            COALESCE((SELECT string_agg(ds.objsubid::text || ':' || ds.xmin::text, ',' ORDER BY ds.objsubid) FROM pg_description ds
                      WHERE ds.objoid = c.oid AND ds.classoid = 'pg_class'::regclass), ''))
        """;

    /// <summary>
    /// Completion audit M6: the login's search path — a role's <c>ALTER ROLE … SET search_path</c> or the database's default,
    /// not always "public" — as the schemas that exist and it may use, in order, "$user" resolved. Read from the setting's
    /// reset value, not the session's: the refresh may borrow a pooled connection on which a tab ran <c>SET search_path</c>,
    /// and that is the tab's, not the profile's (review 2026-12-02). Done in SQL on the server's own value.
    /// </summary>
    public async Task<string[]?> SearchPathAsync(DbConnection c, CancellationToken ct)
    {
        string? setting, user;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT (SELECT reset_val FROM pg_settings WHERE name = 'search_path'), session_user::text";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
            setting = r.IsDBNull(0) ? null : r.GetString(0);
            user = r.IsDBNull(1) ? null : r.GetString(1);
        }
        var names = SearchPathNames(setting ?? "", user ?? "");
        if (names.Count == 0) return null;
        // The ones that exist and the session's user may use, in the setting's order.
        await using (var cmd = (NpgsqlCommand)c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT ARRAY(SELECT u.s FROM unnest(@names::text[]) WITH ORDINALITY u(s, o)
                  WHERE EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspname = u.s AND has_schema_privilege(session_user, n.oid, 'USAGE'))
                  ORDER BY u.o)::text[]
                """;
            cmd.Parameters.AddWithValue("names", names.ToArray());
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string[] { Length: > 0 } path ? path : null;
        }
    }

    /// <summary>
    /// A <c>search_path</c> setting's schema names as PostgreSQL reads them (SplitIdentifierString): split at commas
    /// outside double quotes; a quoted name kept exactly, <c>""</c> as one quote; an unquoted one trimmed and lower-cased;
    /// <c>$user</c> as <paramref name="sessionUser"/>. A setting, not SQL: the list format has no other syntax.
    /// </summary>
    internal static List<string> SearchPathNames(string setting, string sessionUser)
    {
        var names = new List<string>();
        var i = 0;
        while (i <= setting.Length)
        {
            while (i < setting.Length && char.IsWhiteSpace(setting[i])) i++;
            string name;
            if (i < setting.Length && setting[i] == '"')
            {
                var sb = new System.Text.StringBuilder();
                i++;
                while (i < setting.Length)
                {
                    if (setting[i] == '"')
                    {
                        if (i + 1 < setting.Length && setting[i + 1] == '"') { sb.Append('"'); i += 2; continue; }
                        i++;
                        break;
                    }
                    sb.Append(setting[i++]);
                }
                name = sb.ToString();
                while (i < setting.Length && setting[i] != ',') i++;
            }
            else
            {
                var start = i;
                while (i < setting.Length && setting[i] != ',') i++;
                // ASCII only, as the server's downcase_identifier on a multibyte encoding: `Ärger` stays `Ärger`.
                name = new string(setting[start..i].Trim().Select(ch => ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch).ToArray());
            }
            if (name == "$user") name = sessionUser; // "$user" quoted or not, as the server reads it
            if (name.Length > 0) names.Add(name);
            i++; // past the comma
        }
        return names;
    }

    public async Task<MetadataBundle> GetDetailsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var columns = new List<ColumnRow>();
        var parms = new List<ParamRow>();
        var indexes = new List<IndexRow>();
        var fks = new List<FkRow>();
        var comments = new List<ObjectNote>();
        var columnComments = new Dictionary<(long, int), string>();
        var members = new List<MemberRow>();
        foreach (var chunk in objectIds.Chunk(500))
        {
            var ids = chunk.ToArray();
            await using (var cmd = (NpgsqlCommand)c.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT a.attrelid::bigint, a.attnum, a.attname, {(_cockroach ? PostgresSchemaCompare.CockroachColumnType : "format_type(a.atttypid, a.atttypmod)")}, NOT a.attnotnull,
                           a.attidentity <> '' OR COALESCE(pg_get_expr(ad.adbin, ad.adrelid), '') LIKE 'nextval(%',
                           a.attgenerated <> '', pg_get_expr(ad.adbin, ad.adrelid)
                    FROM pg_attribute a LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
                    WHERE a.attrelid = ANY(@ids::oid[]) AND a.attnum > 0 AND NOT a.attisdropped{(_cockroach ? " AND NOT a.attishidden" : "")}
                    ORDER BY a.attrelid, a.attnum
                    """;
                cmd.Parameters.AddWithValue("ids", ids);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    columns.Add(new ColumnRow(r.GetInt64(0), r.GetInt16(1), r.GetString(2), r.GetString(3), null, null, null,
                        r.GetBoolean(4), r.GetBoolean(5), r.GetBoolean(6), r.IsDBNull(7) ? null : r.GetString(7)));
            }
            await using (var cmd = (NpgsqlCommand)c.CreateCommand())
            {
                // Arguments of functions/procedures; OUT/TABLE arguments of set-returning functions become columns.
                cmd.CommandText = $"""
                    SELECT p.oid::bigint, a.ord::int, COALESCE(a.name, ''), format_type(a.typ, NULL), COALESCE(a.mode::text, 'i'),
                           (a.ord > p.pronargs - p.pronargdefaults) AND COALESCE(a.mode::text, 'i') IN ('i','b','v'), p.proretset
                    FROM pg_proc p,
                         LATERAL unnest(COALESCE(p.proallargtypes, p.proargtypes::oid[]), {(_cockroach
                             ? "COALESCE(p.proargnames, ARRAY[]::text[]), COALESCE(p.proargmodes::text[], ARRAY[]::text[])"
                             : "p.proargnames, p.proargmodes")})
                                 WITH ORDINALITY AS a(typ, name, mode, ord)
                    WHERE p.oid = ANY(@ids::oid[])
                    ORDER BY p.oid, a.ord
                    """;
                cmd.Parameters.AddWithValue("ids", ids);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var inputOrdinal = new Dictionary<long, int>();
                var colOrdinal = new Dictionary<long, int>();
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    var oid = r.GetInt64(0);
                    var mode = r.GetString(4);
                    if (mode is "t" || (mode is "o" && r.GetBoolean(6)))
                    {
                        colOrdinal[oid] = colOrdinal.GetValueOrDefault(oid) + 1;
                        columns.Add(new ColumnRow(oid, colOrdinal[oid], r.GetString(2), r.GetString(3), null, null, null, true, false, false, null));
                        continue;
                    }
                    inputOrdinal[oid] = inputOrdinal.GetValueOrDefault(oid) + 1;
                    parms.Add(new ParamRow(oid, inputOrdinal[oid], r.GetString(2), r.GetString(3), null, mode is "o" or "b", r.GetBoolean(5)));
                }
            }
            await using (var cmd = (NpgsqlCommand)c.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT i.indrelid::bigint, ic.relname, i.indisunique, i.indisprimary,
                           ARRAY(SELECT COALESCE(a.attname::text, '(expression)') FROM unnest(i.indkey) WITH ORDINALITY k(attnum, ord)
                                 LEFT JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum AND k.attnum <> 0 ORDER BY k.ord)::text[],
                           -- Never a grid row key: partial (WHERE …), an expression key part (attnum 0) or not valid (a failed CONCURRENTLY build).
                           (i.indpred IS NOT NULL OR NOT i.indisvalid OR EXISTS (SELECT 1 FROM unnest(i.indkey) z(attnum) WHERE z.attnum = 0))
                    FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid
                    WHERE i.indrelid = ANY(@ids::oid[])
                    """;
                cmd.Parameters.AddWithValue("ids", ids);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    indexes.Add(new IndexRow(r.GetInt64(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3), r.GetFieldValue<string[]>(4), NotAKey: r.GetBoolean(5)));
            }
            await using (var cmd = (NpgsqlCommand)c.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT con.conname, con.conrelid::bigint, con.confrelid::bigint,
                           ARRAY(SELECT a.attname FROM unnest(con.conkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.n ORDER BY k.o)::text[],
                           ARRAY(SELECT a.attname FROM unnest(con.confkey) WITH ORDINALITY k(n, o) JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = k.n ORDER BY k.o)::text[]
                    FROM pg_constraint con WHERE con.contype = 'f' AND con.conrelid = ANY(@ids::oid[])
                    """;
                cmd.Parameters.AddWithValue("ids", ids);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    var pc = r.GetFieldValue<string[]>(3);
                    var rc = r.GetFieldValue<string[]>(4);
                    fks.Add(new FkRow($"{r.GetString(0)}@{r.GetInt64(1)}", r.GetInt64(1), r.GetInt64(2),
                        pc.Zip(rc, (a, b) => new FkColumnPair { Parent = a, Referenced = b }).ToArray()));
                }
            }
            await using (var cmd = (NpgsqlCommand)c.CreateCommand())
            {
                // Phase 1 item 7: descriptions (COMMENT ON) of relations and their columns (objsubid = attnum), routines
                // and types. A composite type's id is its pg_class row: its own comment (on the pg_type row) is read through
                // typrelid (review 2026-12-03), never a table's row type.
                cmd.CommandText = """
                    SELECT ds.objoid::bigint, ds.objsubid, ds.description, ds.classoid = 'pg_class'::regclass
                    FROM pg_description ds
                    WHERE ds.objoid = ANY(@ids::oid[]) AND ds.classoid IN ('pg_class'::regclass, 'pg_proc'::regclass, 'pg_type'::regclass)
                    UNION ALL
                    SELECT t.typrelid::bigint, 0, ds.description, false
                    FROM pg_type t JOIN pg_class cl ON cl.oid = t.typrelid AND cl.relkind = 'c'
                    JOIN pg_description ds ON ds.objoid = t.oid AND ds.classoid = 'pg_type'::regclass AND ds.objsubid = 0
                    WHERE t.typrelid = ANY(@ids::oid[])
                    """;
                cmd.Parameters.AddWithValue("ids", ids);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (r.IsDBNull(2)) continue;
                    var sub = r.GetInt32(1);
                    if (sub == 0) comments.Add(new ObjectNote(r.GetInt64(0), r.GetString(2)));
                    else if (r.GetBoolean(3)) columnComments[(r.GetInt64(0), sub)] = r.GetString(2);
                }
            }
            await using (var cmd = (NpgsqlCommand)c.CreateCommand())
            {
                // Phase 1 item 7: an enum's labels in their order, shown with the type (display only, like Oracle's members).
                cmd.CommandText = """
                    SELECT e.enumtypid::bigint, row_number() OVER (PARTITION BY e.enumtypid ORDER BY e.enumsortorder)::int, e.enumlabel
                    FROM pg_enum e WHERE e.enumtypid = ANY(@ids::oid[])
                    ORDER BY 1, 2
                    """;
                cmd.Parameters.AddWithValue("ids", ids);
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    members.Add(new MemberRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2)));
            }
        }
        if (columnComments.Count > 0)
            for (var i = 0; i < columns.Count; i++)
                if (columnComments.TryGetValue((columns[i].ObjectId, columns[i].Ordinal), out var cc)) columns[i] = columns[i] with { Comment = cc };
        return new MetadataBundle(columns, parms, indexes, fks, Members: members, Comments: comments);
    }

    internal static string QuoteIdent(string s) => s.All(ch => char.IsLower(ch) || char.IsDigit(ch) || ch == '_') && s.Length > 0 && !char.IsDigit(s[0])
        ? s : "\"" + s.Replace("\"", "\"\"") + "\"";

    public async Task<string?> GetDefinitionAsync(DbConnection c, ObjectRef obj, CancellationToken ct)
    {
        await using var cmd = (NpgsqlCommand)c.CreateCommand();
        // An oid outlives its name: after ALTER … RENAME and a new object under the old name, the renamed one's text must not
        // pass for this one's. So an oid only picks among the objects of this name (overloads, a trigger name on two tables).
        if (obj.Kind is ObjectKind.Proc or ObjectKind.Func or ObjectKind.Tvf)
        {
            cmd.CommandText = obj.ObjectId != null
                ? "SELECT pg_get_functiondef(p.oid) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE p.oid = @oid::oid AND n.nspname = @s AND p.proname = @n"
                : "SELECT pg_get_functiondef(p.oid) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @s AND p.proname = @n LIMIT 1";
        }
        else if (obj.Kind == ObjectKind.Trigger)
        {
            // A trigger name is unique per table only; without an oid the first one in the schema is taken.
            cmd.CommandText = $"""
                SELECT pg_get_triggerdef(t.oid, true) || ';'
                FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE NOT t.tgisinternal AND {NotPartitionClone} AND n.nspname = @s AND t.tgname = @n AND (@oid::bigint IS NULL OR t.oid = @oid::oid)
                ORDER BY t.oid LIMIT 1
                """;
        }
        else if (obj.Kind == ObjectKind.View)
        {
            cmd.CommandText = """
                SELECT CASE c.relkind WHEN 'm' THEN 'CREATE MATERIALIZED VIEW ' ELSE 'CREATE OR REPLACE VIEW ' END
                       || quote_ident(n.nspname) || '.' || quote_ident(c.relname) || E' AS\n' || pg_get_viewdef(c.oid, true)
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @s AND c.relname = @n
                """;
        }
        else return null;
        cmd.Parameters.AddWithValue("oid", obj.ObjectId is { } o ? o : DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint;
        cmd.Parameters.AddWithValue("s", obj.Schema);
        cmd.Parameters.AddWithValue("n", obj.Name);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    public async Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var list = new List<(long, string?)>();
        foreach (var chunk in objectIds.Chunk(500))
        {
            await using var cmd = (NpgsqlCommand)c.CreateCommand();
            cmd.CommandText = """
                SELECT p.oid::bigint, pg_get_functiondef(p.oid) FROM pg_proc p WHERE p.oid = ANY(@ids::oid[]) AND p.prokind IN ('f','p')
                UNION ALL
                SELECT c.oid::bigint, CASE c.relkind WHEN 'm' THEN 'CREATE MATERIALIZED VIEW ' ELSE 'CREATE OR REPLACE VIEW ' END
                       || quote_ident(n.nspname) || '.' || quote_ident(c.relname) || E' AS\n' || pg_get_viewdef(c.oid, true)
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.oid = ANY(@ids::oid[]) AND c.relkind IN ('v','m')
                UNION ALL
                SELECT t.oid::bigint, pg_get_triggerdef(t.oid, true) || ';' FROM pg_trigger t WHERE t.oid = ANY(@ids::oid[]) AND NOT t.tgisinternal
                """;
            cmd.Parameters.AddWithValue("ids", chunk.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add((r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1)));
        }
        return list;
    }

    public async Task<Dependency[]> GetDependenciesAsync(DbConnection c, ObjectRef obj, CancellationToken ct)
    {
        if (obj.Kind == ObjectKind.ForeignServer) return [];
        await using var cmd = (NpgsqlCommand)c.CreateCommand();
        // As for definitions, an oid only picks among the objects of this name: it may be a renamed one's by now. (A type
        // keeps its oid unchecked: the snapshot's id is the type's or, for a composite type, its row's.)
        var target = obj.Kind switch
        {
            ObjectKind.Proc or ObjectKind.Func or ObjectKind.Tvf =>
                "SELECT p.oid FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @s AND p.proname = @n AND p.oid = @oid::oid",
            ObjectKind.Trigger =>
                "SELECT t.oid FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND t.tgname = @n AND t.oid = @oid::oid",
            ObjectKind.Type => "SELECT @oid::oid AS oid",
            _ => "SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @s AND c.relname = @n",
        };
        // Views record their dependencies through pg_rewrite; tables are "used by" those views (§10 Dependencies).
        cmd.CommandText = $"""
            WITH target AS ({target})
            SELECT DISTINCT 'uses', n.nspname, c.relname, c.relkind::text, c.oid::bigint
            FROM pg_rewrite r JOIN pg_depend d ON d.objid = r.oid AND d.classid = 'pg_rewrite'::regclass
            JOIN pg_class c ON c.oid = d.refobjid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE r.ev_class = (SELECT oid FROM target) AND d.refobjid <> r.ev_class
            UNION
            SELECT DISTINCT 'usedBy', n.nspname, c.relname, c.relkind::text, c.oid::bigint
            FROM pg_depend d JOIN pg_rewrite r ON r.oid = d.objid AND d.classid = 'pg_rewrite'::regclass
            JOIN pg_class c ON c.oid = r.ev_class JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE d.refobjid = (SELECT oid FROM target) AND r.ev_class <> d.refobjid
            UNION
            SELECT DISTINCT 'usedBy', n.nspname, p.proname, 'F', p.oid::bigint
            FROM pg_depend d JOIN pg_proc p ON p.oid = d.objid AND d.classid = 'pg_proc'::regclass
            JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE d.refobjid = (SELECT oid FROM target) AND d.deptype = 'n'
            UNION
            SELECT 'uses', n.nspname, f.proname, 'F', f.oid::bigint
            FROM pg_trigger t JOIN pg_proc f ON f.oid = t.tgfoid JOIN pg_namespace n ON n.oid = f.pronamespace
            WHERE t.oid = (SELECT oid FROM target)
            UNION
            SELECT 'uses', n.nspname, c.relname, c.relkind::text, c.oid::bigint
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE t.oid = (SELECT oid FROM target)
            UNION
            SELECT 'usedBy', n.nspname, t.tgname, 'G', t.oid::bigint
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE t.tgrelid = (SELECT oid FROM target) AND NOT t.tgisinternal AND {NotPartitionClone}
            """;
        cmd.Parameters.AddWithValue("oid", obj.ObjectId is { } o ? (uint)o : DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Oid;
        cmd.Parameters.AddWithValue("s", obj.Schema);
        cmd.Parameters.AddWithValue("n", obj.Name);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<Dependency>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = r.GetString(3) switch { "v" or "m" => ObjectKind.View, "F" => ObjectKind.Func, "S" => ObjectKind.Sequence, "G" => ObjectKind.Trigger, _ => ObjectKind.Table };
            list.Add(new Dependency
            {
                Direction = r.GetString(0) == "uses" ? DependencyDirection.Uses : DependencyDirection.UsedBy,
                Object = new ObjectRef { Schema = r.GetString(1), Name = r.GetString(2), Kind = kind, ObjectId = r.GetInt64(4) },
            });
        }
        return list.ToArray();
    }

    /// <summary>
    /// pg_get_functiondef already emits CREATE OR REPLACE; plain CREATE gets OR REPLACE inserted on the token stream
    /// (CREATE TRIGGER only from PostgreSQL 14, which has CREATE OR REPLACE TRIGGER). CREATE CONSTRAINT TRIGGER stays
    /// as is: PostgreSQL rejects OR REPLACE for constraint triggers.
    /// </summary>
    public string ToEditableScript(string definition, Capabilities caps)
    {
        var tokens = PgTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).Take(3).ToList();
        if (tokens.Count >= 2 && tokens[0].Is("CREATE") && !tokens[1].Is("OR") &&
            (tokens[1].Is("FUNCTION") || tokens[1].Is("PROCEDURE") || tokens[1].Is("VIEW") || (tokens[1].Is("TRIGGER") && caps.MajorVersion >= 14)))
        {
            var t = tokens[0];
            return new StringBuilder(definition).Insert(t.Offset + t.Length, " OR REPLACE").ToString();
        }
        return definition;
    }

    public static string Qualified(ObjectRef o) => $"{QuoteIdent(o.Schema)}.{QuoteIdent(o.Name)}";

    /// <summary>pg_class.reltuples (planner estimate; -1 = never analyzed, reported as unknown).</summary>
    public async Task<RowCount[]> GetRowCountsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var list = new List<RowCount>();
        foreach (var chunk in objectIds.Chunk(500))
        {
            await using var cmd = (NpgsqlCommand)c.CreateCommand();
            cmd.CommandText = "SELECT c.oid::bigint, CASE WHEN c.reltuples < 0 THEN NULL ELSE c.reltuples::bigint END FROM pg_class c WHERE c.oid = ANY(@ids::oid[])";
            cmd.Parameters.AddWithValue("ids", chunk.ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                list.Add(new RowCount { ObjectId = r.GetInt64(0), Rows = r.IsDBNull(1) ? null : r.GetInt64(1), Estimated = true });
        }
        return list.ToArray();
    }
}
