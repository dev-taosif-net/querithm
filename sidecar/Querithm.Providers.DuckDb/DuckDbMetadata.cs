using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text;
using DuckDB.NET.Data;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.DuckDb;

/// <summary>
/// DuckDB catalog (Phase D3, §8): one query over duckdb_tables / views / indexes / sequences / functions gives every object
/// of the session's database and of its temp catalog; each marker hashes the object's own SQL — a table's with its indexes'
/// (foreign keys and checks are in the table's SQL), a sequence's without its START (which moves as values are drawn).
/// Temp objects exist only on the reading connection and are stamped session-local under the schema "temp" (DuckDB resolves
/// <c>temp.name</c> to its temp catalog). Object ids are stable hashes of (schema, kind, name). The columns, constraints and
/// indexes of the details come from one query (<see cref="PartsQuery"/>).
/// </summary>
public sealed class DuckDbMetadata : IMetadataProvider
{
    /// <param name="Comment">Phase 1 item 7: the object's description (COMMENT ON); for a table, its columns' descriptions follow in <see cref="ColumnComments"/>.</param>
    /// <param name="ParamNames">A macro overload's parameter names, in order (<see cref="Params"/> is them as one text).</param>
    /// <param name="ParamTypes">A macro overload's parameter types, null where a parameter has none (DuckDB 1.5: <c>m(a INTEGER, b)</c>).</param>
    internal sealed record Entry(string Schema, string Type, string Name, string? Parent, string? Sql, string? Params, long? Rows, string? Comment = null, string? ColumnComments = null,
        string[]? ParamNames = null, string?[]? ParamTypes = null, string?[]? Defaults = null);

    /// <summary>The database (catalog) each connection opened on, read once at open: <c>USE</c> never changes what a snapshot lists.</summary>
    static readonly ConditionalWeakTable<DbConnection, string> Databases = new();

    internal static void Remember(DbConnection c, string database) => Databases.AddOrUpdate(c, database);

    internal static string DatabaseOf(DbConnection c) => Databases.TryGetValue(c, out var d) ? d : "memory";

    const string Filter = "database_name IN ($db, 'temp') AND NOT internal";

    // Phase 1 item 7: COMMENT ON changes no object's sql, so the description (and a relation's column descriptions, as
    // one text) is read here with the rest and hashed into the marker.
    static readonly string SchemaQuery = $"""
        SELECT CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END, 'table', table_name, NULL, sql, NULL, estimated_size, comment, cc.text, NULL::VARCHAR[], NULL::VARCHAR[]
          FROM duckdb_tables() LEFT JOIN ({CommentedColumns}) cc ON cc.db_ = database_name AND cc.schema_ = schema_name AND cc.table_ = table_name WHERE {Filter}
        UNION ALL
        SELECT CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END, 'view', view_name, NULL, sql, NULL, NULL, comment, cc.text, NULL, NULL
          FROM duckdb_views() LEFT JOIN ({CommentedColumns}) cc ON cc.db_ = database_name AND cc.schema_ = schema_name AND cc.table_ = view_name WHERE {Filter}
        UNION ALL
        SELECT CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END, 'index', index_name, table_name, sql, NULL, NULL, NULL, NULL, NULL, NULL FROM duckdb_indexes() WHERE database_name IN ($db, 'temp')
        UNION ALL
        SELECT CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END, 'sequence', sequence_name, NULL, sql, NULL, NULL, comment, NULL, NULL, NULL FROM duckdb_sequences() WHERE database_name IN ($db, 'temp')
        UNION ALL
        SELECT CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END, function_type, function_name, NULL, macro_definition, array_to_string(parameters, ', '), NULL, comment, NULL, parameters, parameter_types
          FROM duckdb_functions() WHERE {Filter} AND function_type IN ('macro', 'table_macro')
        UNION ALL
        SELECT CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END, 'type', type_name, NULL,
               type_oid::VARCHAR || ':' || logical_type || ':' || coalesce(to_json(labels)::VARCHAR, ''), NULL, NULL, comment, NULL, NULL, NULL
          FROM duckdb_types() WHERE {Filter}
        """;

    /// <summary>Each relation's column descriptions as one text (name and description per column, in column order), grouped once.</summary>
    const string CommentedColumns = """
        SELECT database_name AS db_, schema_name AS schema_, table_name AS table_,
               string_agg(column_name || '=' || comment, chr(10) ORDER BY column_index) AS text
          FROM duckdb_columns() WHERE comment IS NOT NULL AND database_name IN ($db, 'temp') AND NOT internal GROUP BY ALL
        """;

    internal static async Task<List<Entry>> ReadSchemaAsync(DbConnection c, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = SchemaQuery;
        cmd.Parameters.Add(new DuckDBParameter("db", DatabaseOf(c)));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<Entry>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new Entry(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt64(6), r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : [.. NullableStrings(r.GetValue(9)).Select(x => x ?? "")], r.IsDBNull(10) ? null : NullableStrings(r.GetValue(10))));
        return list;
    }

    /// <summary>Stable ids and markers: <see cref="ObjectIds.Hash"/> (length-prefixed parts, FNV-1a, 63 bits).</summary>
    internal static long Hash(params string?[] parts) => ObjectIds.Hash(parts);

    static string Group(string type) => type switch { "view" => "table", "table_macro" => "macro", _ => type };

    /// <summary>A stable object id the webview holds exactly (<see cref="ObjectIds"/>: 53 bits of the hash).</summary>
    internal static long IdOf(string schema, string type, string name) => ObjectIds.Safe(Hash(schema, Group(type), AsciiNames.Lower(name)));

    static ObjectKind? KindOf(string type) => type switch
    {
        "table" => ObjectKind.Table, "view" => ObjectKind.View, "sequence" => ObjectKind.Sequence, "macro" => ObjectKind.Func, "table_macro" => ObjectKind.Tvf,
        "type" => ObjectKind.Type, _ => null,
    };

    /// <summary>A sequence's SQL without "START n": DuckDB rewrites START as values are drawn.</summary>
    static string SequenceMarker(string? sql)
    {
        var code = DuckDbTokenizer.Tokenize(sql ?? "").Where(t => !t.IsTrivia).ToList();
        var sb = new StringBuilder();
        for (var i = 0; i < code.Count; i++)
        {
            if (code[i].Is("START")) { i += i + 1 < code.Count && code[i + 1].Is("WITH") ? 2 : 1; continue; }
            sb.Append(code[i].Text).Append(' ');
        }
        return sb.ToString();
    }

    public async Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct)
    {
        var entries = await ReadSchemaAsync(connection, ct).ConfigureAwait(false);
        // A table's indexes, grouped once: before, each table scanned every entry (audit M23).
        var indexesOf = entries.Where(d => d.Type == "index" && d.Parent != null).ToLookup(d => (d.Schema, AsciiNames.Lower(d.Parent!)));
        var stamps = new List<ObjectStamp>();
        // Macros may be overloaded: one object per name, its marker over every overload.
        foreach (var g in entries.Where(e => KindOf(e.Type) != null).GroupBy(e => (e.Schema, Group(e.Type), AsciiNames.Lower(e.Name))))
        {
            var e = g.First();
            var kind = KindOf(e.Type)!.Value;
            var marker = kind switch
            {
                ObjectKind.Table => string.Join("\n", indexesOf[(e.Schema, AsciiNames.Lower(e.Name))]
                    .OrderBy(d => d.Name, StringComparer.Ordinal).Select(d => d.Sql).Prepend(e.Sql)),
                ObjectKind.Sequence => SequenceMarker(e.Sql),
                _ => string.Join("\n", g.Select(x => $"{x.Params}|{string.Join(",", x.ParamTypes ?? [])}|{x.Sql}").Order(StringComparer.Ordinal)),
            };
            stamps.Add(new ObjectStamp(IdOf(e.Schema, e.Type, e.Name), e.Schema, e.Name, kind, Hash(marker, e.Comment, e.ColumnComments), null, null, SessionLocal: e.Schema == "temp"));
        }
        return stamps;
    }

    // One statement for all three, because one statement sees one state of the catalog: read one after the other, a table that another tab
    // renamed away and created again in between came back without its primary key, and nothing read it again, since its marker (its SQL)
    // was the same. A transaction around three statements would do it too, but makes a CHECKPOINT of another tab fail meanwhile (1.5.6).
    const string PartsQuery = """
        SELECT part, schema_, table_, is_view, ord, name_, type_, length_, precision_, scale_, nullable_, default_, comment_, cols, ref_table, ref_cols, unique_, expressions
          FROM (
            SELECT 1 AS part, CASE WHEN c.database_name = 'temp' THEN 'temp' ELSE c.schema_name END AS schema_, c.table_name AS table_, v.view_name IS NOT NULL AS is_view,
                   c.column_index::INTEGER AS ord, c.column_name AS name_, c.data_type AS type_, c.character_maximum_length AS length_, c.numeric_precision AS precision_,
                   c.numeric_scale AS scale_, c.is_nullable AS nullable_, c.column_default AS default_, c.comment AS comment_
              FROM duckdb_columns() c
              LEFT JOIN duckdb_views() v ON v.database_name = c.database_name AND v.schema_name = c.schema_name AND v.view_name = c.table_name
             WHERE c.database_name IN ($db, 'temp') AND NOT c.internal
            UNION ALL BY NAME
            SELECT 2 AS part, CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END AS schema_, table_name AS table_, constraint_index::INTEGER AS ord,
                   constraint_name AS name_, constraint_type AS type_, constraint_column_names AS cols, referenced_table AS ref_table, referenced_column_names AS ref_cols
              FROM duckdb_constraints() WHERE database_name IN ($db, 'temp') AND constraint_type IN ('PRIMARY KEY', 'UNIQUE', 'FOREIGN KEY')
            UNION ALL BY NAME
            SELECT 3 AS part, CASE WHEN database_name = 'temp' THEN 'temp' ELSE schema_name END AS schema_, table_name AS table_, index_name AS name_, is_unique AS unique_, expressions
              FROM duckdb_indexes() WHERE database_name IN ($db, 'temp'))
         ORDER BY part, schema_, table_, ord, name_
        """;

    public async Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var wanted = objectIds.ToHashSet();
        var columns = new List<ColumnRow>();
        var indexes = new List<IndexRow>();
        var fks = new List<FkRow>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = PartsQuery;
            cmd.Parameters.Add(new DuckDBParameter("db", DatabaseOf(connection)));
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var (part, schema) = (r.GetInt32(0), r.GetString(1));
                var id = IdOf(schema, part == 1 && r.GetBoolean(3) ? "view" : "table", r.GetString(2));
                if (!wanted.Contains(id)) continue;
                switch (part)
                {
                    case 1:
                        var type = r.GetString(6);
                        // DECIMAL's precision and scale are in its type text; the binary precision of integers is not shown.
                        var isDecimal = type.StartsWith("DECIMAL", StringComparison.OrdinalIgnoreCase);
                        columns.Add(new ColumnRow(id, r.GetInt32(4), r.GetString(5), type, r.IsDBNull(7) ? null : r.GetInt32(7),
                            isDecimal && !r.IsDBNull(8) ? r.GetInt32(8) : null, isDecimal && !r.IsDBNull(9) ? r.GetInt32(9) : null,
                            Nullable: r.GetBoolean(10), Identity: false, Computed: false, Default: r.IsDBNull(11) ? null : r.GetString(11),
                            Comment: r.IsDBNull(12) ? null : r.GetString(12)));
                        break;
                    case 2 when r.GetString(6) is "PRIMARY KEY" or "UNIQUE":
                        indexes.Add(new IndexRow(id, r.GetString(5), true, r.GetString(6) == "PRIMARY KEY", Strings(r.GetValue(13)), Constraint: true));
                        break;
                    case 2 when !r.IsDBNull(14):
                        // DuckDB keeps a foreign key inside one schema.
                        var refs = Strings(r.GetValue(15));
                        fks.Add(new FkRow(r.GetString(5), id, IdOf(schema, "table", r.GetString(14)),
                            Strings(r.GetValue(13)).Select((c, i) => new FkColumnPair { Parent = c, Referenced = i < refs.Length ? refs[i] : "" }).ToArray()));
                        break;
                    case 3:
                        var cols = IndexColumns(r.IsDBNull(17) ? "" : r.GetString(17));
                        // An expression key part (lower(x)) is never a grid row key.
                        indexes.Add(new IndexRow(id, r.GetString(5), r.GetBoolean(16), false, cols, NotAKey: cols.Contains("(expression)")));
                        break;
                }
            }
        }

        var parameters = new List<ParamRow>();
        var entries = await ReadSchemaAsync(connection, ct).ConfigureAwait(false);
        var comments = new List<ObjectNote>();
        var commented = new HashSet<long>();
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Comment) || KindOf(e.Type) == null) continue;
            var id = IdOf(e.Schema, e.Type, e.Name);
            if (wanted.Contains(id) && commented.Add(id)) comments.Add(new ObjectNote(id, e.Comment));
        }
        foreach (var e in entries.Where(e => e.Type is "macro" or "table_macro"))
        {
            var id = IdOf(e.Schema, e.Type, e.Name);
            if (!wanted.Contains(id) || parameters.Any(p => p.ObjectId == id)) continue;
            // The first overload's parameters, with their types where it has them.
            var names = e.ParamNames ?? (e.Params ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < names.Length; i++)
                parameters.Add(new ParamRow(id, i + 1, names[i], e.ParamTypes is { } types && i < types.Length ? types[i] ?? "" : "", null, false, false));
        }
        return new MetadataBundle(columns, parameters, indexes, fks, Comments: comments);
    }

    /// <summary>A list value's items as text, null items kept as null.</summary>
    static string?[] NullableStrings(object v) => v is System.Collections.IEnumerable e and not string ? e.Cast<object?>().Select(x => x == null ? null : Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray() : [];

    static string[] Strings(object v) => v is System.Collections.IEnumerable e and not string ? e.Cast<object?>().Select(x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray() : [];

    /// <summary>duckdb_indexes().expressions is a list printed as text ("[x, lower(y)]"): column names, or "(expression)".</summary>
    internal static string[] IndexColumns(string expressions)
    {
        var code = DuckDbTokenizer.Tokenize(expressions).Where(t => !t.IsTrivia).ToList();
        if (code.Count >= 2 && code[0].Text == "[" && code[^1].Text == "]") code = code.GetRange(1, code.Count - 2);
        var items = new List<List<PgToken>> { new() };
        var depth = 0;
        foreach (var t in code)
        {
            if (t.Text == "(") depth++;
            else if (t.Text == ")") depth--;
            if (t.Text == "," && depth == 0) { items.Add([]); continue; }
            items[^1].Add(t);
        }
        return items.Where(i => i.Count > 0).Select(i => i.Count == 1 && i[0].Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent ? DuckDbTokenizer.Unquote(i[0]) : "(expression)").ToArray();
    }

    /// <summary>
    /// A macro's CREATE statement from every overload's parameters (with their types where the overload has them) and body:
    /// DuckDB stores only the bodies, one catalog row per overload. Parameter defaults are not in the catalog (DuckDB 1.5.6:
    /// <c>m(a, b := 5)</c> lists <c>a, b</c>): <see cref="WithDefaultsAsync"/> reads them, and where it could not the text says so.
    /// </summary>
    static string MacroSql(IReadOnlyList<Entry> overloads)
    {
        var unknown = overloads.Any(o => o.Defaults == null && o.ParamNames is not { Length: 0 }) ? DefaultsUnknown + "\n" : "";
        var e = overloads[0];
        var table = e.Type == "table_macro" ? "TABLE " : "";
        // Several overloads: each body in parentheses, or a table macro's SELECT would run on into the next overload (1.5.6: a parser error).
        var several = overloads.Count > 1;
        var bodies = overloads.Select(o => $"({Parameters(o)}) AS {table}{(several ? $"({o.Sql})" : o.Sql)}");
        // A temp macro: DuckDB takes the "temp" catalog only with TEMP ("Only TEMPORARY table names can use the \"temp\" catalog").
        var name = e.Schema == "temp" ? $"TEMP MACRO {DuckDbTokenizer.Quote(e.Name)}" : $"MACRO {DuckDbTokenizer.Quote(e.Schema)}.{DuckDbTokenizer.Quote(e.Name)}";
        return $"{unknown}CREATE {name}{string.Join(", ", bodies)};";
    }

    /// <summary>The first line of a macro's text whose parameter defaults could not be read; without it the text is the whole macro.</summary>
    internal const string DefaultsUnknown = "-- DuckDB did not say whether this macro's parameters have defaults (b := 5): add them before you create it again.";

    /// <summary>
    /// The overloads with their parameter defaults. No catalog view of DuckDB 1.5.6 has them, but the binder names every
    /// overload in the error of a call that fits none ("Candidate macros: m(a, b := 5)"), so such a call is bound here, by EXPLAIN,
    /// which runs nothing. A bind error does not end an open transaction (measured). A default is a constant by then, written as
    /// EXPORT DATABASE writes it: the value is exact, a type given by hand is not (<c>5::BIGINT</c> comes back as <c>5</c>).
    /// </summary>
    static async Task<IReadOnlyList<Entry>> WithDefaultsAsync(DbConnection c, IReadOnlyList<Entry> overloads, CancellationToken ct)
    {
        if (overloads.Any(o => o.ParamNames == null) || overloads.All(o => o.ParamNames!.Length == 0)) return overloads;
        var e = overloads[0];
        var call = $"{DuckDbTokenizer.Quote(e.Schema)}.{DuckDbTokenizer.Quote(e.Name)}(\"querithm: no such parameter\" := NULL)";
        await using var cmd = c.CreateCommand();
        cmd.CommandText = e.Type == "table_macro" ? $"EXPLAIN SELECT * FROM {call}" : $"EXPLAIN SELECT {call}";
        string message;
        try
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return overloads;
        }
        catch (DuckDBException ex)
        {
            ct.ThrowIfCancellationRequested();
            message = ex.Message;
        }
        return Defaults(message, overloads) is { } read ? [.. overloads.Select((o, i) => o with { Defaults = read[i] })] : overloads;
    }

    /// <summary>
    /// Each overload's defaults (null for a parameter without one) from the binder's error: one line per overload, in the
    /// catalog's order, its names and types as the catalog has them, a default's end found on tokens. Null when anything is not as
    /// expected: then nothing is known, rather than half.
    /// </summary>
    internal static string?[][]? Defaults(string message, IReadOnlyList<Entry> overloads)
    {
        const string head = "\nCandidate macros:";
        var at = message.IndexOf(head, StringComparison.Ordinal);
        if (at < 0) return null;
        at += head.Length;
        bool Take(string text)
        {
            if (string.CompareOrdinal(message, at, text, 0, text.Length) != 0) return false;
            at += text.Length;
            return true;
        }
        var all = new string?[overloads.Count][];
        for (var o = 0; o < all.Length; o++)
        {
            var (names, types) = (overloads[o].ParamNames ?? [], overloads[o].ParamTypes);
            all[o] = new string?[names.Length];
            if (!Take($"\n\t{overloads[o].Name}(")) return null;
            for (var i = 0; i < names.Length; i++)
            {
                if ((i > 0 && !Take(", ")) || !Take(names[i])) return null;
                if (types != null && i < types.Length && !string.IsNullOrEmpty(types[i]) && !Take($" {types[i]}")) return null;
                if (!Take(" := ")) continue;
                var (depth, end) = (0, -1);
                foreach (var t in DuckDbTokenizer.Tokenize(message[at..]))
                {
                    if (depth == 0 && t.Text is "," or ")") { end = t.Offset; break; }
                    if (t.Text is "(" or "[" or "{") depth++;
                    else if (t.Text is ")" or "]" or "}") depth--;
                }
                if (end <= 0) return null;
                all[o][i] = message.Substring(at, end).Trim();
                at += end;
            }
            if (!Take(")")) return null;
        }
        return at == message.Length || message[at] == '\n' ? all : null;
    }

    /// <summary>One overload's parameter list: each name (quoted where it is not a plain lower-case word) and its type, if any.</summary>
    static string Parameters(Entry o)
    {
        if (o.ParamNames == null) return o.Params ?? "";
        return string.Join(", ", o.ParamNames.Select((n, i) =>
        {
            // Lower case and not reserved (a parameter named "order" must be quoted); anything else quoted.
            var name = n.All(c => !char.IsAsciiLetterUpper(c)) && DuckDbLanguageService.IsPlainName(n) ? n : DuckDbTokenizer.Quote(n);
            var typed = o.ParamTypes is { } types && i < types.Length && !string.IsNullOrEmpty(types[i]) ? $"{name} {types[i]}" : name;
            return o.Defaults?[i] is { } value ? $"{typed} := {value}" : typed;
        }));
    }

    /// <summary>Every overload of <paramref name="e"/>'s macro in <paramref name="entries"/> (catalog order); <paramref name="e"/> alone for anything else.</summary>
    static IReadOnlyList<Entry> OverloadsOf(Entry e, IEnumerable<Entry> entries)
    {
        if (e.Type is not ("macro" or "table_macro")) return [e];
        var id = IdOf(e.Schema, e.Type, e.Name);
        var all = entries.Where(x => x.Type == e.Type && IdOf(x.Schema, x.Type, x.Name) == id).ToList();
        return all.Count > 0 ? all : [e];
    }

    /// <summary>
    /// A user type's CREATE statement: an ENUM from its labels; any other type from the logical type DuckDB resolves it to
    /// (<c>typeof(NULL::name)</c>) — DuckDB stores no SQL for types.
    /// </summary>
    internal static async Task<string?> TypeSqlAsync(DbConnection c, Entry e, CancellationToken ct)
    {
        var temp = e.Schema == "temp";
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT logical_type, labels FROM duckdb_types() WHERE database_name = $db AND schema_name = $schema AND type_name = $name AND NOT internal";
        cmd.Parameters.Add(new DuckDBParameter("db", temp ? "temp" : DatabaseOf(c)));
        cmd.Parameters.Add(new DuckDBParameter("schema", temp ? "main" : e.Schema));
        cmd.Parameters.Add(new DuckDBParameter("name", e.Name));
        string? logical = null;
        string[] labels = [];
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(ct).ConfigureAwait(false)) return null;
            logical = r.GetString(0);
            if (!r.IsDBNull(1)) labels = Strings(r.GetValue(1));
        }
        var name = $"{DuckDbTokenizer.Quote(e.Schema)}.{DuckDbTokenizer.Quote(e.Name)}";
        if (logical == "ENUM") return $"CREATE TYPE {name} AS ENUM ({string.Join(", ", labels.Select(l => "'" + l.Replace("'", "''") + "'"))});";
        await using var t = c.CreateCommand();
        t.CommandText = $"SELECT typeof(NULL::{name})";
        return $"CREATE TYPE {name} AS {Convert.ToString(await t.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture)};";
    }

    internal static async Task<string?> DefinitionOf(DbConnection c, Entry e, IEnumerable<Entry> entries, CancellationToken ct) => e.Type switch
    {
        "type" => await TypeSqlAsync(c, e, ct).ConfigureAwait(false),
        "macro" or "table_macro" => MacroSql(await WithDefaultsAsync(c, OverloadsOf(e, entries), ct).ConfigureAwait(false)),
        _ => e.Sql,
    };

    public async Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        var entries = await ReadSchemaAsync(connection, ct).ConfigureAwait(false);
        var e = entries.FirstOrDefault(e => e.Type != "index" && (obj.ObjectId is { } id ? IdOf(e.Schema, e.Type, e.Name) == id
            : string.Equals(e.Schema, obj.Schema, StringComparison.OrdinalIgnoreCase) && AsciiNames.Comparer.Equals(e.Name, obj.Name)));
        return e == null ? null : await DefinitionOf(connection, e, entries, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var wanted = objectIds.ToHashSet();
        var list = new List<(long Id, string? Definition)>();
        var entries = await ReadSchemaAsync(connection, ct).ConfigureAwait(false);
        // One definition per object: a macro's covers every overload (MacroSql), not only the first row's. Grouped once, so
        // each macro's overloads are looked up in its own group, not in every row.
        foreach (var g in entries.Where(e => e.Type != "index").GroupBy(e => IdOf(e.Schema, e.Type, e.Name)))
            if (wanted.Contains(g.Key)) list.Add((g.Key, await DefinitionOf(connection, g.First(), g, ct).ConfigureAwait(false)));
        return list;
    }

    /// <summary>
    /// Names a view or macro reads, from its SQL tokens: identifiers in table positions (after FROM / JOIN), and other
    /// identifiers that are not a function call, a qualified member or an alias. Names compare case-insensitively.
    /// </summary>
    static HashSet<string> Named(string? sql)
    {
        var set = new HashSet<string>(AsciiNames.Comparer);
        if (sql == null) return set;
        var toks = DuckDbTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        for (var i = 0; i < toks.Count; i++)
        {
            var t = toks[i];
            if (t.Kind is not (PgTokenKind.Word or PgTokenKind.QuotedIdent) || (i > 0 && toks[i - 1].Text == ".")) continue;
            var prev = i > 0 ? toks[i - 1].Text.ToUpperInvariant() : "";
            var tablePosition = prev is "FROM" or "JOIN";
            if (!tablePosition && (prev == "AS" || (i + 1 < toks.Count && toks[i + 1].Text == "("))) continue;
            set.Add(DuckDbTokenizer.Unquote(t));
        }
        return set;
    }

    public async Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        var entries = (await ReadSchemaAsync(connection, ct).ConfigureAwait(false)).Where(e => KindOf(e.Type) != null).ToList();
        Dependency Dep(DependencyDirection d, Entry e) =>
            new() { Direction = d, Object = new ObjectRef { Schema = e.Schema, Name = e.Name, Kind = KindOf(e.Type)!.Value, ObjectId = IdOf(e.Schema, e.Type, e.Name) } };
        var self = entries.FirstOrDefault(e => e.Schema == obj.Schema && AsciiNames.Comparer.Equals(e.Name, obj.Name));
        if (self == null) return [];
        var list = new List<Dependency>();
        if (self.Type is "view" or "macro" or "table_macro")
        {
            var named = Named(self.Sql);
            foreach (var rel in entries.Where(r => r.Type is "table" or "view" && r.Schema == self.Schema && r != self && named.Contains(r.Name)))
                list.Add(Dep(DependencyDirection.Uses, rel));
        }
        if (self.Type is "table" or "view")
            foreach (var m in entries.Where(e => e.Type is "view" or "macro" or "table_macro" && e.Schema == self.Schema && e != self))
                if (Named(m.Sql).Contains(self.Name)) list.Add(Dep(DependencyDirection.UsedBy, m));
        return list.DistinctBy(d => (d.Direction, d.Object.ObjectId)).ToArray();
    }

    /// <summary>A view or macro opens as CREATE OR REPLACE (DuckDB replaces either in place); anything else as written.</summary>
    public string ToEditableScript(string definition, Capabilities caps)
    {
        var code = DuckDbTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        if (code.Count < 3 || !code[0].Is("CREATE") || code[1].Is("OR")) return definition;
        var at = 1;
        if (code[at].Is("TEMP") || code[at].Is("TEMPORARY")) at++;
        if (!(code[at].Is("VIEW") || code[at].Is("MACRO") || code[at].Is("FUNCTION"))) return definition;
        var insert = code[0].Offset + code[0].Length;
        var text = definition[..insert] + " OR REPLACE" + definition[insert..];
        return text.TrimEnd().EndsWith(';') ? text : text.TrimEnd() + ";";
    }

    public async Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var wanted = objectIds.ToHashSet();
        return (await ReadSchemaAsync(connection, ct).ConfigureAwait(false)).Where(e => e.Type == "table")
            .Select(e => (Id: IdOf(e.Schema, e.Type, e.Name), e.Rows)).Where(x => wanted.Contains(x.Id))
            .Select(x => new RowCount { ObjectId = x.Id, Rows = x.Rows, Estimated = true }).ToArray();
    }
}

/// <summary>Script as CREATE / DROP / DROP and CREATE / SELECT from DuckDB's own stored SQL; identifiers quoted by the dialect.</summary>
public sealed class DuckDbScripter : IObjectScripter
{
    public async Task<string> ScriptAsync(DbConnection connection, ObjectRef obj, ScriptKind kind, CancellationToken ct)
    {
        var entries = await DuckDbMetadata.ReadSchemaAsync(connection, ct).ConfigureAwait(false);
        var e = entries
                    .FirstOrDefault(x => x.Type != "index" && string.Equals(x.Schema, obj.Schema, StringComparison.OrdinalIgnoreCase) && AsciiNames.Comparer.Equals(x.Name, obj.Name))
                ?? throw new InvalidOperationException($"{obj.Schema}.{obj.Name} no longer exists.");
        var name = $"{DuckDbTokenizer.Quote(e.Schema)}.{DuckDbTokenizer.Quote(e.Name)}";
        var create = ((await DuckDbMetadata.DefinitionOf(connection, e, entries, ct).ConfigureAwait(false)) ?? "").TrimEnd().TrimEnd(';') + ";";
        var word = e.Type switch { "table_macro" => "MACRO TABLE", "macro" => "MACRO", _ => e.Type.ToUpperInvariant() };
        var drop = $"DROP {word} {name};";
        return kind switch
        {
            ScriptKind.Create => create,
            ScriptKind.Drop => drop,
            ScriptKind.DropCreate => $"{drop}\n{create}",
            ScriptKind.SelectTop when e.Type is "table" or "view" => $"SELECT *\nFROM {name}\nLIMIT 100;",
            _ => throw new NotSupportedException($"DuckDB has no {kind.ToString().ToUpperInvariant()} script for a {e.Type}."),
        };
    }
}
