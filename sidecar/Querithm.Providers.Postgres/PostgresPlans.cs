using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres;

/// <summary>
/// EXPLAIN (FORMAT JSON) → PlanNode (§11). Core runs ANALYZE inside a transaction it always rolls back — a savepoint
/// inside the user's open transaction, so that transaction and the tab's state stay as they were.
/// </summary>
public sealed class PostgresPlans : IPlanProvider
{
    public const string ReadingRefusal = "This text reads differently when the session has standard_conforming_strings off (it holds a backslash), so the server could split it into statements Querithm did not check, and a plan sends the text to the server. Plan a text without the backslash that changes the split.";

    /// <summary>
    /// Either plan sends each statement, split the standard way, as EXPLAIN + statement. With standard_conforming_strings
    /// off the server (and Npgsql's own split) reads <c>SELECT 'a\'' ; UPDATE … -- '</c> as two statements, so the text
    /// sent as one statement runs a second one (completion audit 2026-11-25, M7) — an estimated plan too, with no
    /// transaction around it (code audit 2026-11-25, H1 / C3). A text both readings split the same way gets its plan.
    /// </summary>
    public string? Refusal(string sql, PlanMode mode)
    {
        if (sql.IndexOf('\\') < 0) return null;
        return Spans(PgTokenizer.Tokenize(sql)).SequenceEqual(Spans(PgTokenizer.Tokenize(sql, standardStrings: false))) ? null : ReadingRefusal;
    }

    static List<(int, int)> Spans(List<PgToken> tokens) =>
        PgTokenizer.Statements(tokens).Select(st => st.Where(t => !t.IsTrivia).ToList()).Where(st => st.Count > 0)
            .Select(st => (st[0].Offset, st[^1].Offset + st[^1].Length)).ToList();

    public async Task<PlanResult> GetPlanAsync(DbConnection c, string sql, PlanMode mode, CancellationToken ct)
    {
        // Core asks Refusal first; checked again here, so no caller sends a text that splits two ways.
        if (Refusal(sql, mode) is { } refusal) throw new NotSupportedException(refusal);
        var tokens = PgTokenizer.Tokenize(sql);
        var statements = PgTokenizer.Statements(tokens)
            .Select(st => st.Where(t => !t.IsTrivia).ToList())
            .Where(st => st.Count > 0)
            .Select(st => sql[st[0].Offset..(st[^1].Offset + st[^1].Length)])
            .ToList();
        var options = mode == PlanMode.Actual ? "ANALYZE, BUFFERS, VERBOSE, FORMAT JSON" : "VERBOSE, COSTS, FORMAT JSON";
        var raws = new List<string>();
        foreach (var stmt in statements)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"EXPLAIN ({options}) {stmt}";
            raws.Add((string)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!);
        }
        var parsed = raws.Select((r, i) => (Raw: r, Text: statements[i])).SelectMany(x => ParseOne(x.Raw, x.Text)).ToArray();
        return new PlanResult { Plan = new PlanTree { Statements = parsed }, Raw = "[" + string.Join(",", raws.Select(r => r.Trim().TrimStart('[').TrimEnd(']'))) + "]", Format = "json" };
    }

    public PlanTree Parse(string raw) => new() { Statements = ParseOne(raw, null).ToArray() };

    static IEnumerable<PlanStatement> ParseOne(string raw, string? text)
    {
        using var doc = JsonDocument.Parse(raw);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var plan = item.GetProperty("Plan");
            var total = Num(plan, "Total Cost") ?? 0;
            var counter = 0;
            var root = Node(plan, total, ref counter);
            yield return new PlanStatement
            {
                Text = text,
                SubtreeCost = total,
                Root = root,
                MissingIndexes = [],
                Warnings = [],
                ElapsedMs = item.TryGetProperty("Execution Time", out var et) ? et.GetDouble() : null,
            };
        }
    }

    static double? Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    static PlanNode Node(JsonElement p, double statementCost, ref int counter)
    {
        var id = (counter++).ToString(CultureInfo.InvariantCulture);
        var children = new List<PlanNode>();
        if (p.TryGetProperty("Plans", out var plans))
            foreach (var child in plans.EnumerateArray()) children.Add(Node(child, statementCost, ref counter));
        var type = p.GetProperty("Node Type").GetString() ?? "Node";
        var join = p.TryGetProperty("Join Type", out var jt) ? jt.GetString() : null;
        var op = join != null && type.Contains("Join") || type == "Nested Loop" ? $"{type} ({join})" : type;
        var subtree = Num(p, "Total Cost") ?? 0;
        var own = Math.Max(0, subtree - children.Sum(c => c.SubtreeCost));
        var loops = Num(p, "Actual Loops") ?? 1;
        double? actualRows = Num(p, "Actual Rows") is { } ar ? ar * loops : null;
        var est = Num(p, "Plan Rows") ?? 0;
        var props = new Dictionary<string, string>();
        foreach (var prop in p.EnumerateObject())
        {
            if (prop.Name == "Plans") continue;
            props[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.Array => string.Join(", ", prop.Value.EnumerateArray().Select(x => x.ToString())),
                _ => prop.Value.ToString(),
            };
        }
        var warnings = new List<PlanWarning>();
        if (p.TryGetProperty("Sort Space Type", out var sst) && sst.GetString() == "Disk")
            warnings.Add(new PlanWarning { Kind = "spill", Message = $"Sort spilled to disk ({props.GetValueOrDefault("Sort Space Used")} kB)" });
        if (Num(p, "Hash Batches") is > 1)
            warnings.Add(new PlanWarning { Kind = "spill", Message = $"Hash used {Num(p, "Hash Batches")} batches (spilled to disk)" });
        if (actualRows is { } a && est > 0 && (a / (est * loops) > 10 || (a > 0 && est * loops / a > 10)))
            warnings.Add(new PlanWarning { Kind = "cardinality", Message = $"Actual rows {a:N0} vs estimated {est * loops:N0}" });
        var relation = p.TryGetProperty("Relation Name", out var rn) ? rn.GetString() : null;
        var schema = p.TryGetProperty("Schema", out var sc) ? sc.GetString() : null;
        var index = p.TryGetProperty("Index Name", out var ix) ? ix.GetString() : null;
        var objectName = relation == null ? index : string.Join(".", new[] { schema, relation, index }.Where(s => !string.IsNullOrEmpty(s)));
        var blocks = Num(p, "Shared Hit Blocks") + Num(p, "Shared Read Blocks");
        return new PlanNode
        {
            Id = id,
            Operator = op,
            PhysicalOp = type,
            LogicalOp = join,
            ObjectName = objectName,
            EstRows = est,
            ActualRows = actualRows,
            ActualExecutions = Num(p, "Actual Loops"),
            EstCost = own,
            SubtreeCost = subtree,
            CostPercent = statementCost > 0 ? Math.Round(own / statementCost * 100, 1) : null,
            ElapsedMs = Num(p, "Actual Total Time") is { } t ? t * loops : null,
            LogicalReads = blocks is { } b ? (long)b : null,
            Warnings = warnings.ToArray(),
            Properties = props,
            Children = children.ToArray(),
        };
    }
}

/// <summary>Script as for PostgreSQL from catalog functions (pg_get_functiondef, pg_get_viewdef, columns).</summary>
public sealed class PostgresScripter : IObjectScripter
{
    /// <summary>
    /// CockroachDB (Phase D6, through <see cref="CockroachDb.CockroachDbScripter"/>): routine arguments are read without
    /// <c>array_fill</c> (CockroachDB has none) and with every array present (its multi-array <c>unnest</c> yields no rows
    /// when one is NULL), and triggers are scripted with CREATE OR REPLACE (CockroachDB has it; it reports PostgreSQL 13).
    /// </summary>
    readonly bool _cockroach;

    public PostgresScripter() { }

    internal PostgresScripter(bool cockroach) => _cockroach = cockroach;

    public async Task<string> ScriptAsync(DbConnection c, ObjectRef o, ScriptKind kind, CancellationToken ct)
    {
        var name = PostgresMetadata.Qualified(o);
        var keyword = o.Kind switch
        {
            ObjectKind.View => "VIEW", ObjectKind.Proc => "PROCEDURE", ObjectKind.Func or ObjectKind.Tvf => "FUNCTION", ObjectKind.Sequence => "SEQUENCE",
            ObjectKind.Type => "TYPE", ObjectKind.Trigger => "TRIGGER", _ => "TABLE",
        };
        var meta = new PostgresMetadata();
        var major = _cockroach ? 14 : (c as NpgsqlConnection)?.PostgreSqlVersion.Major;
        if (o.Kind == ObjectKind.Trigger) return await ScriptTriggerAsync(c, o, kind, major, ct).ConfigureAwait(false);
        if (o.Kind == ObjectKind.ForeignServer) return await ScriptForeignServerAsync(c, o, kind, ct).ConfigureAwait(false);
        if (o.Kind == ObjectKind.Type && kind is not (ScriptKind.SelectTop or ScriptKind.Execute)) return await ScriptTypeAsync(c, o, kind, ct).ConfigureAwait(false);
        if (kind is ScriptKind.Enable or ScriptKind.Disable) throw new InvalidOperationException("Only triggers can be scripted as ENABLE / DISABLE.");
        switch (kind)
        {
            case ScriptKind.Drop: return $"DROP {keyword} IF EXISTS {name};\n";
            case ScriptKind.SelectTop: return o.Kind == ObjectKind.Tvf ? $"SELECT * FROM {name}(/* arguments */) LIMIT 1000;\n" : $"SELECT * FROM {name} LIMIT 1000;\n";
            case ScriptKind.Execute:
                return await ArgsAsync(c, o, _cockroach, ct).ConfigureAwait(false) is { } args
                    ? CallRoutine(name, o.Kind == ObjectKind.Proc, args)
                    : o.Kind == ObjectKind.Proc ? $"CALL {name}(/* arguments */);\n" : $"SELECT * FROM {name}(/* arguments */);\n";
        }
        string create;
        if (o.Kind == ObjectKind.Table)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                SELECT a.attname, {(_cockroach ? PostgresSchemaCompare.CockroachColumnType : "format_type(a.atttypid, a.atttypmod)")}, a.attnotnull, pg_get_expr(ad.adbin, ad.adrelid)
                FROM pg_attribute a JOIN pg_class cl ON cl.oid = a.attrelid JOIN pg_namespace n ON n.oid = cl.relnamespace
                LEFT JOIN pg_attrdef ad ON ad.adrelid = a.attrelid AND ad.adnum = a.attnum
                WHERE n.nspname = @s AND cl.relname = @n AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum
                """;
            var ps = cmd.CreateParameter(); ps.ParameterName = "s"; ps.Value = o.Schema; cmd.Parameters.Add(ps);
            var pn = cmd.CreateParameter(); pn.ParameterName = "n"; pn.Value = o.Name; cmd.Parameters.Add(pn);
            var cols = new List<string>();
            await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    cols.Add($"    {r.GetString(0)} {r.GetString(1)}{(r.GetBoolean(2) ? " NOT NULL" : "")}{(r.IsDBNull(3) ? "" : " DEFAULT " + r.GetString(3))}");
            create = $"CREATE TABLE {name} (\n{string.Join(",\n", cols)}\n);";
        }
        else create = await meta.GetDefinitionAsync(c, o, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"No definition for {name}.");
        return kind switch
        {
            ScriptKind.DropCreate => $"DROP {keyword} IF EXISTS {name};\n{create}\n",
            ScriptKind.Alter => meta.ToEditableScript(create, Caps(major)) + "\n",
            _ => create + "\n",
        };
    }

    static Capabilities Caps(int? major) =>
        new() { CompletionTier = "", Trace = new(), Debugger = new(), EstimatedPlan = new(), ActualPlan = new(), MajorVersion = major };

    static string SqlLiteral(string text)
    {
        var quoted = "'" + text.Replace("'", "''") + "'";
        return text.Contains('\\') ? "E" + quoted.Replace("\\", "\\\\") : quoted;
    }

    /// <summary>
    /// Phase 1 item 7 lists enums, domains and composite types (review 2026-12-03: scripting one threw "No definition"):
    /// CREATE TYPE … AS ENUM / CREATE DOMAIN … / CREATE TYPE … AS (…), DROP with the matching word. Other kinds (range,
    /// base) and ALTER are refused with the reason.
    /// </summary>
    async Task<string> ScriptTypeAsync(DbConnection c, ObjectRef o, ScriptKind kind, CancellationToken ct)
    {
        var name = PostgresMetadata.Qualified(o);
        if (kind is ScriptKind.Enable or ScriptKind.Disable) throw new InvalidOperationException("Only triggers can be scripted as ENABLE / DISABLE.");
        if (kind == ScriptKind.Alter) throw new NotSupportedException("PostgreSQL has no CREATE OR REPLACE TYPE; use ALTER TYPE / ALTER DOMAIN, or script DROP and CREATE.");
        string typtype; string? baseType = null, def = null; var notNull = false; long typeOid, relOid;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT t.typtype::text, format_type(t.typbasetype, t.typtypmod), t.typnotnull, t.typdefault, t.oid::bigint, t.typrelid::bigint
                FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname = @s AND t.typname = @n
                """;
            Param(cmd, "s", o.Schema); Param(cmd, "n", o.Name);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException($"The type {name} was not found; refresh the schema.");
            typtype = r.GetString(0);
            if (!r.IsDBNull(1)) baseType = r.GetString(1);
            notNull = r.GetBoolean(2);
            if (!r.IsDBNull(3)) def = r.GetString(3);
            typeOid = r.GetInt64(4);
            relOid = r.GetInt64(5);
        }
        var domain = typtype == "d";
        if (kind == ScriptKind.Drop) return $"DROP {(domain ? "DOMAIN" : "TYPE")} IF EXISTS {name};\n";
        var lines = new List<string>();
        string create;
        switch (typtype)
        {
            case "e":
                await using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "SELECT enumlabel FROM pg_enum WHERE enumtypid = @o::oid ORDER BY enumsortorder";
                    Param(cmd, "o", typeOid);
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false)) lines.Add("    " + SqlLiteral(r.GetString(0)));
                }
                create = $"CREATE TYPE {name} AS ENUM (\n{string.Join(",\n", lines)}\n);";
                break;
            case "d":
                var constraints = new List<DomainConstraint>();
                await using (var cmd = c.CreateCommand())
                {
                    // A NOT VALID CHECK's text without the NOT VALID pg_get_constraintdef appends (the same deparse it uses);
                    // NOT NULL rows exist from PostgreSQL 17 on (named: CONSTRAINT x NOT NULL). External review 2026-12-03 item 5.
                    cmd.CommandText = """
                        SELECT conname, contype = 'n', convalidated,
                               CASE WHEN contype = 'n' THEN 'NOT NULL'
                                    WHEN NOT convalidated THEN 'CHECK (' || pg_get_expr(conbin, 0) || ')'
                                    ELSE pg_get_constraintdef(oid) END
                        FROM pg_constraint WHERE contypid = @o::oid ORDER BY contype <> 'n', conname
                        """;
                    Param(cmd, "o", typeOid);
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                        constraints.Add(new DomainConstraint(r.GetString(0), r.GetBoolean(1), r.GetBoolean(2), r.GetString(3)));
                }
                create = DomainScript(name, baseType ?? "", def, notNull, constraints);
                break;
            case "c":
                await using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = $"SELECT a.attname, {(_cockroach ? PostgresSchemaCompare.CockroachColumnType : "format_type(a.atttypid, a.atttypmod)")} FROM pg_attribute a WHERE a.attrelid = @r::oid AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum";
                    Param(cmd, "r", relOid);
                    await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await r.ReadAsync(ct).ConfigureAwait(false)) lines.Add($"    {PostgresMetadata.QuoteIdent(r.GetString(0))} {r.GetString(1)}");
                }
                create = $"CREATE TYPE {name} AS (\n{string.Join(",\n", lines)}\n);";
                break;
            default:
                throw new NotSupportedException($"Scripting {name} is not supported: only enum, domain and composite types can be scripted here.");
        }
        return kind == ScriptKind.DropCreate ? $"DROP {(domain ? "DOMAIN" : "TYPE")} IF EXISTS {name};\n{create}\n" : create + "\n";

        static void Param(DbCommand cmd, string n, object v)
        {
            var p = cmd.CreateParameter(); p.ParameterName = n; p.Value = v; cmd.Parameters.Add(p);
        }
    }

    /// <summary>A domain's constraint: its name, whether it is NOT NULL (PostgreSQL 17+ rows), validated, and its definition without NOT VALID.</summary>
    internal sealed record DomainConstraint(string Name, bool IsNotNull, bool Validated, string Definition);

    /// <summary>
    /// CREATE DOMAIN with its validated constraints, then one <c>ALTER DOMAIN … ADD CONSTRAINT … NOT VALID</c> per constraint
    /// that was added NOT VALID (external review 2026-12-03 item 5): CREATE DOMAIN takes no NOT VALID, and creating the
    /// constraint valid would claim a check the existing data was never put through. A NOT NULL row (PostgreSQL 17+) keeps
    /// its name; before 17 there is none and <paramref name="notNull"/> (<c>typnotnull</c>) says it.
    /// </summary>
    internal static string DomainScript(string name, string baseType, string? defaultExpr, bool notNull, IReadOnlyList<DomainConstraint> constraints)
    {
        var sb = new StringBuilder($"CREATE DOMAIN {name} AS {baseType}");
        if (defaultExpr != null) sb.Append(" DEFAULT ").Append(defaultExpr);
        if (notNull && !constraints.Any(k => k.IsNotNull)) sb.Append(" NOT NULL");
        foreach (var k in constraints.Where(k => k.Validated))
            sb.Append("\n    CONSTRAINT ").Append(PostgresMetadata.QuoteIdent(k.Name)).Append(' ').Append(k.Definition);
        sb.Append(';');
        foreach (var k in constraints.Where(k => !k.Validated))
            sb.Append("\nALTER DOMAIN ").Append(name).Append(" ADD CONSTRAINT ").Append(PostgresMetadata.QuoteIdent(k.Name)).Append(' ').Append(k.Definition).Append(" NOT VALID;");
        return sb.ToString();
    }

    static async Task<string> ScriptForeignServerAsync(DbConnection c, ObjectRef o, ScriptKind kind, CancellationToken ct)
    {
        if (kind is ScriptKind.Enable or ScriptKind.Disable) throw new InvalidOperationException("Only triggers can be scripted as ENABLE / DISABLE.");
        if (kind is ScriptKind.Execute or ScriptKind.SelectTop) throw new InvalidOperationException("A foreign server cannot be executed or selected from.");
        if (kind == ScriptKind.Alter) throw new NotSupportedException("PostgreSQL has no CREATE OR REPLACE SERVER; use ALTER SERVER or script DROP and CREATE.");
        var quoted = PostgresMetadata.QuoteIdent(o.Name);
        var drop = $"DROP SERVER IF EXISTS {quoted};\n";
        if (kind == ScriptKind.Drop) return drop;
        await using var cmd = (NpgsqlCommand)c.CreateCommand();
        cmd.CommandText = """
            SELECT s.srvname, w.fdwname, s.srvtype, s.srvversion, s.srvoptions
            FROM pg_foreign_server s JOIN pg_foreign_data_wrapper w ON w.oid = s.srvfdw
            WHERE (@oid::bigint IS NOT NULL AND s.oid = @oid::oid) OR (@oid::bigint IS NULL AND s.srvname = @n)
            ORDER BY s.oid LIMIT 1
            """;
        cmd.Parameters.AddWithValue("oid", o.ObjectId is { } id ? id : DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint;
        cmd.Parameters.AddWithValue("n", o.Name);
        string srvName, fdwName;
        string? srvType, srvVersion;
        string[]? srvOptions;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException($"Foreign server {o.Name} was not found (it may have been dropped).");
            srvName = r.GetString(0);
            fdwName = r.GetString(1);
            srvType = r.IsDBNull(2) ? null : r.GetString(2);
            srvVersion = r.IsDBNull(3) ? null : r.GetString(3);
            srvOptions = r.IsDBNull(4) ? null : r.GetFieldValue<string[]>(4);
        }
        var create = BuildForeignServerCreate(srvName, fdwName, srvType, srvVersion, srvOptions);
        return kind == ScriptKind.DropCreate ? $"DROP SERVER IF EXISTS {PostgresMetadata.QuoteIdent(srvName)};\n{create}" : create;
    }

    internal static string BuildForeignServerCreate(string srvName, string fdwName, string? srvType, string? srvVersion, string[]? srvOptions)
    {
        var safe = PostgresMetadata.SafeForeignOptions(srvOptions, out var omitted);
        var sb = new System.Text.StringBuilder();
        if (omitted) sb.AppendLine("-- Non-public or credential options are omitted for safety.");
        sb.Append("CREATE SERVER ").Append(PostgresMetadata.QuoteIdent(srvName));
        if (!string.IsNullOrEmpty(srvType)) sb.Append(" TYPE ").Append(SqlLiteral(srvType));
        if (!string.IsNullOrEmpty(srvVersion)) sb.Append(" VERSION ").Append(SqlLiteral(srvVersion));
        sb.Append("\n    FOREIGN DATA WRAPPER ").Append(PostgresMetadata.QuoteIdent(fdwName));
        if (safe.Count > 0)
        {
            sb.Append("\n    OPTIONS (\n");
            sb.Append(string.Join(",\n", safe.Select(kv => $"        {PostgresMetadata.QuoteIdent(kv.Key)} {SqlLiteral(kv.Value)}")));
            sb.Append("\n    )");
        }
        sb.Append(";\n");
        return sb.ToString();
    }

    /// <summary>
    /// A trigger lives on its table: DROP / ENABLE / DISABLE name both (quoted by the server), and ALTER is
    /// CREATE OR REPLACE TRIGGER from PostgreSQL 14 (before it, and for constraint triggers, drop and create).
    /// ENABLE / DISABLE of a trigger on a view is refused with the reason.
    /// </summary>
    static async Task<string> ScriptTriggerAsync(DbConnection c, ObjectRef o, ScriptKind kind, int? major, CancellationToken ct)
    {
        if (kind is ScriptKind.Execute or ScriptKind.SelectTop) throw new InvalidOperationException("A trigger cannot be executed or selected from.");
        await using var cmd = (NpgsqlCommand)c.CreateCommand();
        cmd.CommandText = $"""
            SELECT quote_ident(t.tgname), quote_ident(n.nspname) || '.' || quote_ident(cl.relname), pg_get_triggerdef(t.oid, true) || ';', cl.relkind::text
            FROM pg_trigger t JOIN pg_class cl ON cl.oid = t.tgrelid JOIN pg_namespace n ON n.oid = cl.relnamespace
            WHERE NOT t.tgisinternal AND {PostgresMetadata.NotPartitionClone} AND ((@oid::bigint IS NOT NULL AND t.oid = @oid::oid) OR (@oid::bigint IS NULL AND n.nspname = @s AND t.tgname = @n))
            ORDER BY t.oid LIMIT 1
            """;
        cmd.Parameters.AddWithValue("oid", o.ObjectId is { } id ? id : DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint;
        cmd.Parameters.AddWithValue("s", o.Schema);
        cmd.Parameters.AddWithValue("n", o.Name);
        string name, table, create, relkind;
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException($"Trigger {o.Schema}.{o.Name} was not found (it may have been dropped).");
            (name, table, create, relkind) = (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3));
        }
        // ALTER TABLE … ENABLE | DISABLE TRIGGER accepts tables and foreign tables only; views have no equivalent.
        if (kind is ScriptKind.Enable or ScriptKind.Disable && relkind == "v")
            throw new InvalidOperationException($"PostgreSQL cannot enable or disable a trigger on a view ({table}); drop the trigger or create it again instead.");
        var drop = $"DROP TRIGGER IF EXISTS {name} ON {table};\n";
        // A constraint trigger has no OR REPLACE form, so it is dropped and created on every version.
        var replace = major >= 14 ? new PostgresMetadata().ToEditableScript(create, Caps(major)) : create;
        return kind switch
        {
            ScriptKind.Drop => drop,
            ScriptKind.DropCreate => drop + create + "\n",
            ScriptKind.Enable => $"ALTER TABLE {table} ENABLE TRIGGER {name};\n",
            ScriptKind.Disable => $"ALTER TABLE {table} DISABLE TRIGGER {name};\n",
            ScriptKind.Alter => replace != create ? replace + "\n" : drop + create + "\n",
            _ => create + "\n",
        };
    }

    /// <summary>A routine argument: name already quoted (null when unnamed), type, pg_proc mode (i, o, b, v, t) and whether a default makes it optional.</summary>
    internal readonly record struct PgArg(string? Name, string Type, char Mode, bool Optional);

    /// <summary>The routine's arguments in order (overloads: the oid when known, else the first by name, as for definitions); null when it does not exist.</summary>
    static async Task<List<PgArg>?> ArgsAsync(DbConnection c, ObjectRef o, bool cockroach, CancellationToken ct)
    {
        await using var cmd = (NpgsqlCommand)c.CreateCommand();
        // pronargdefaults counts the trailing input arguments (modes i, b, v) that have a default. CockroachDB: modes and
        // names as empty arrays when NULL (unnest pads the shorter ones with NULL), a NULL mode read as 'i'.
        var unnested = cockroach
            ? """COALESCE(p.proargmodes::text[], ARRAY[]::text[]), COALESCE(p.proargnames, ARRAY[]::text[])"""
            : """COALESCE(p.proargmodes, array_fill('i'::"char", ARRAY[p.pronargs::int])), p.proargnames""";
        cmd.CommandText = $"""
            SELECT CASE WHEN a.name <> '' THEN quote_ident(a.name) END, format_type(a.typ, NULL), COALESCE(a.mode::text, 'i'), p.pronargs, p.pronargdefaults
            FROM pg_proc p
            LEFT JOIN LATERAL unnest(COALESCE(p.proallargtypes, p.proargtypes::oid[]),
                                     {unnested}) WITH ORDINALITY AS a(typ, mode, name, ord) ON true
            WHERE p.oid = (SELECT p2.oid FROM pg_proc p2 JOIN pg_namespace n ON n.oid = p2.pronamespace
                           WHERE (@oid::bigint IS NOT NULL AND p2.oid = @oid::oid) OR (@oid::bigint IS NULL AND n.nspname = @s AND p2.proname = @n)
                           ORDER BY p2.oid LIMIT 1)
            ORDER BY a.ord
            """;
        cmd.Parameters.AddWithValue("oid", o.ObjectId is { } id ? id : DBNull.Value).NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint;
        cmd.Parameters.AddWithValue("s", o.Schema);
        cmd.Parameters.AddWithValue("n", o.Name);
        List<PgArg>? args = null;
        var input = 0;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            args ??= [];
            if (r.IsDBNull(1)) continue; // no arguments: the LEFT JOIN row
            var mode = r.GetString(2)[0];
            var optional = false;
            if (mode is 'i' or 'b' or 'v') optional = input++ >= r.GetInt16(3) - r.GetInt16(4);
            args.Add(new PgArg(r.IsDBNull(0) ? null : r.GetString(0), r.GetString(1), mode, optional));
        }
        return args;
    }

    /// <summary>
    /// CALL (procedure) or SELECT * FROM (function), one argument per line. The separator goes before the line comment so
    /// the comment cannot swallow it; the comment names the type and whether the argument is required. Named notation
    /// (`a => NULL`) when every argument passed has a name and none is VARIADIC, else positional with the name in the comment.
    /// Functions take only their input arguments; procedures also take OUT arguments (as NULL, PostgreSQL 14+).
    /// </summary>
    internal static string CallRoutine(string name, bool isProc, IReadOnlyList<PgArg> args)
    {
        var head = isProc ? $"CALL {name}(" : $"SELECT * FROM {name}(";
        var passed = args.Where(a => a.Mode is 'i' or 'b' or 'v' || (isProc && a.Mode == 'o')).ToList();
        if (passed.Count == 0) return head + ");\n";
        var named = passed.All(a => a.Name != null && a.Mode != 'v');
        var sb = new StringBuilder(head + "\n");
        for (var i = 0; i < passed.Count; i++)
        {
            var a = passed[i];
            var status = a.Mode switch { 'o' => "OUT", 'v' => "variadic", _ => a.Optional ? "optional" : "required" };
            var sep = i < passed.Count - 1 ? "," : "";
            sb.Append(named ? $"    {a.Name} => NULL{sep} -- {CommentText.Safe($"{a.Type}, {status}")}\n" : $"    NULL{sep} -- {CommentText.Safe($"{(a.Name != null ? a.Name + " " : "")}{a.Type}, {status}")}\n");
        }
        return sb.Append(");\n").ToString();
    }
}
