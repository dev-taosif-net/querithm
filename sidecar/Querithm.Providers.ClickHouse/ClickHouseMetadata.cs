using System.Data.Common;
using System.Globalization;
using System.Text;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// ClickHouse catalog (Phase D5, §8): one <c>system.tables</c> query per refresh gives every table, view, materialized view and
/// dictionary of the session's database with a marker the server computes — cityHash64 over the CREATE statement (columns,
/// engine, keys, settings), the engine and the comment — because <c>metadata_modification_time</c> moves only on some changes.
/// A database is the schema level, as in MySQL (<see cref="NamespaceModel.Databases"/>); ids are stable hashes of (database,
/// kind, name); names keep their case (ClickHouse compares them case-sensitively). A MergeTree sorting / primary key is listed
/// as a non-unique index (<see cref="IndexRow.NotAKey"/>): it does not make a row unique, so it never becomes a grid row key.
/// </summary>
public sealed class ClickHouseMetadata : IMetadataProvider
{
    internal static long Hash(params string?[] parts)
    {
        var h = 14695981039346656037UL;
        foreach (var part in parts)
        {
            foreach (var b in Encoding.UTF8.GetBytes(part ?? "\0null")) { h ^= b; h *= 1099511628211UL; }
            h ^= 0x1F; h *= 1099511628211UL;
        }
        return (long)(h & long.MaxValue);
    }

    internal static long IdOf(string database, string name) => Hash(database, "rel", name);

    /// <summary>Engines that read another system: the explorer notes them (their rows live elsewhere).</summary>
    static readonly HashSet<string> External = new(StringComparer.Ordinal)
    {
        "MySQL", "PostgreSQL", "MongoDB", "Redis", "ODBC", "JDBC", "S3", "S3Queue", "URL", "File", "HDFS", "AzureBlobStorage", "AzureQueue", "Kafka",
        "RabbitMQ", "NATS", "Iceberg", "IcebergS3", "IcebergAzure", "DeltaLake", "Hudi", "Hive", "SQLite", "ExternalDistributed", "MaterializedPostgreSQL",
        "Distributed", "Merge", "GCS", "OSS", "COSN", "TimeSeries", "YTsaurus", "ArrowFlight",
    };

    internal static (ObjectKind Kind, string? Note) KindOf(string engine) => engine switch
    {
        "View" => (ObjectKind.View, null),
        "MaterializedView" => (ObjectKind.View, "materialized view"),
        "LiveView" => (ObjectKind.View, "live view"),
        "WindowView" => (ObjectKind.View, "window view"),
        "Dictionary" => (ObjectKind.Table, "dictionary"),
        _ when External.Contains(engine) => (ObjectKind.Table, $"external table ({engine})"),
        _ when engine.EndsWith("MergeTree", StringComparison.Ordinal) => (ObjectKind.Table, null),
        _ => (ObjectKind.Table, engine.Length is > 0 and <= 64 ? engine.ToLowerInvariant() + " table" : null),
    };

    static async Task<string> DatabaseAsync(DbConnection c, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(c, ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT currentDatabase()";
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string ?? throw new InvalidOperationException("No database is selected for this connection.");
    }

    const string StampQuery = """
        SELECT database, name, engine, toInt64(bitAnd(cityHash64(create_table_query, engine_full, comment), 9223372036854775807)) AS marker
        FROM system.tables WHERE database = currentDatabase() AND NOT is_temporary ORDER BY name
        """;

    public async Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = StampQuery;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<ObjectStamp>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var database = r.GetString(0);
            var name = r.GetString(1);
            var (kind, note) = KindOf(r.GetString(2));
            list.Add(new ObjectStamp(IdOf(database, name), database, name, kind, r.GetInt64(3), null, Note: note));
        }
        return list;
    }

    public async Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        var database = await DatabaseAsync(connection, ct).ConfigureAwait(false);
        var wanted = objectIds.ToHashSet();
        var columns = new List<ColumnRow>();
        var sortingKeys = new Dictionary<long, (List<string> Sorting, List<string> Primary)>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT table, position, name, type, default_kind, default_expression, comment, is_in_sorting_key, is_in_primary_key
                FROM system.columns WHERE database = currentDatabase() ORDER BY table, position
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = IdOf(database, r.GetString(0));
                if (!wanted.Contains(id)) continue;
                var name = r.GetString(2);
                var type = r.GetString(3);
                var defaultKind = r.GetString(4);
                var defaultExpression = r.GetString(5);
                var (precision, scale, maxLen) = Numbers(type);
                columns.Add(new ColumnRow(id, Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture), name, type, maxLen, precision, scale,
                    Nullable: IsNullable(type), Identity: false, Computed: defaultKind is "MATERIALIZED" or "ALIAS" or "EPHEMERAL",
                    Default: defaultKind == "DEFAULT" && defaultExpression.Length > 0 ? defaultExpression : null,
                    Comment: r.GetString(6) is { Length: > 0 } comment ? comment : null));
                if (!sortingKeys.TryGetValue(id, out var keys)) sortingKeys[id] = keys = ([], []);
                if (Convert.ToBoolean(r.GetValue(7), CultureInfo.InvariantCulture)) keys.Sorting.Add(name);
                if (Convert.ToBoolean(r.GetValue(8), CultureInfo.InvariantCulture)) keys.Primary.Add(name);
            }
        }
        var indexes = new List<IndexRow>();
        foreach (var (id, keys) in sortingKeys)
        {
            // Not Unique, not Primary, NotAKey: a MergeTree key orders and indexes rows, it never makes one unique.
            if (keys.Primary.Count > 0) indexes.Add(new IndexRow(id, "PRIMARY KEY", Unique: false, Primary: false, keys.Primary.ToArray(), NotAKey: true));
            if (keys.Sorting.Count > 0 && !keys.Sorting.SequenceEqual(keys.Primary)) indexes.Add(new IndexRow(id, "ORDER BY", Unique: false, Primary: false, keys.Sorting.ToArray(), NotAKey: true));
        }
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT table, name, expr, type FROM system.data_skipping_indices WHERE database = currentDatabase() ORDER BY table, name";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = IdOf(database, r.GetString(0));
                if (wanted.Contains(id)) indexes.Add(new IndexRow(id, r.GetString(1), Unique: false, Primary: false, [r.GetString(2)], NotAKey: true));
            }
        }
        var comments = new List<ObjectNote>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name, comment FROM system.tables WHERE database = currentDatabase() AND comment <> ''";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = IdOf(database, r.GetString(0));
                if (wanted.Contains(id)) comments.Add(new ObjectNote(id, r.GetString(1)));
            }
        }
        return new MetadataBundle(columns, [], indexes, [], Comments: comments);
    }

    /// <summary>Nullable(T) and LowCardinality(Nullable(T)) hold NULL; every other type does not.</summary>
    internal static bool IsNullable(string type)
    {
        var t = type.Trim();
        while (t.StartsWith("LowCardinality(", StringComparison.Ordinal) && t.EndsWith(')')) t = t["LowCardinality(".Length..^1].Trim();
        return t.StartsWith("Nullable(", StringComparison.Ordinal);
    }

    /// <summary>A Decimal's precision and scale, a FixedString's length, from the type as the catalog writes it.</summary>
    internal static (int? Precision, int? Scale, int? MaxLen) Numbers(string type)
    {
        var bare = ClickHouseValues.Bare(type);
        var head = ClickHouseValues.Head(bare);
        var args = Arguments(bare);
        return head switch
        {
            "Decimal" when args.Count == 2 => (Int(args[0]), Int(args[1]), null),
            "Decimal32" when args.Count == 1 => (9, Int(args[0]), null),
            "Decimal64" when args.Count == 1 => (18, Int(args[0]), null),
            "Decimal128" when args.Count == 1 => (38, Int(args[0]), null),
            "Decimal256" when args.Count == 1 => (76, Int(args[0]), null),
            "FixedString" when args.Count == 1 => (null, null, Int(args[0])),
            _ => (null, null, null),
        };
    }

    static int? Int(string s) => int.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    static List<string> Arguments(string bare)
    {
        var open = bare.IndexOf('(');
        if (open < 0 || !bare.EndsWith(')')) return [];
        return [.. bare[(open + 1)..^1].Split(',')];
    }

    /// <summary>The CREATE statement as the server stores it (SHOW CREATE's text).</summary>
    public async Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = (ClickHouseCommand)connection.CreateCommand();
        cmd.CommandText = "SELECT create_table_query FROM system.tables WHERE database = {db:String} AND name = {name:String}";
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "db", Value = obj.Schema, ClickHouseType = "String" });
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "name", Value = obj.Name, ClickHouseType = "String" });
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    public async Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        var wanted = objectIds.ToHashSet();
        var list = new List<(long, string?)>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT database, name, create_table_query FROM system.tables WHERE database = currentDatabase() AND engine IN ('View', 'MaterializedView', 'LiveView', 'WindowView')";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = IdOf(r.GetString(0), r.GetString(1));
            if (wanted.Contains(id)) list.Add((id, r.GetString(2)));
        }
        return list;
    }

    /// <summary>
    /// The materialized views that read a table, and the tables a materialized view reads, from the catalog's own list
    /// (<c>system.tables.dependencies_*</c>: a source table lists the materialized views that read it — measured on the
    /// fixture). Ordinary views and a materialized view's TO target are not recorded there, so they are not listed.
    /// </summary>
    public async Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        await using var cmd = (ClickHouseCommand)connection.CreateCommand();
        cmd.CommandText = """
            SELECT 'usedBy' AS direction, d.1 AS dep_db, d.2 AS dep_name FROM system.tables AS s
              ARRAY JOIN arrayZip(s.dependencies_database, s.dependencies_table) AS d
              WHERE s.database = {db:String} AND s.name = {name:String}
            UNION ALL
            SELECT 'uses', t.database, t.name FROM system.tables AS t
              WHERE has(arrayZip(t.dependencies_database, t.dependencies_table), ({db:String}, {name:String}))
            """;
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "db", Value = obj.Schema, ClickHouseType = "String" });
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "name", Value = obj.Name, ClickHouseType = "String" });
        var list = new List<Dependency>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            list.Add(new Dependency
            {
                Direction = r.GetString(0) == "uses" ? DependencyDirection.Uses : DependencyDirection.UsedBy,
                Object = new ObjectRef { Schema = r.GetString(1), Name = r.GetString(2), Kind = ObjectKind.Table, ObjectId = IdOf(r.GetString(1), r.GetString(2)) },
            });
        return list.ToArray();
    }

    /// <summary>A view's CREATE becomes CREATE OR REPLACE VIEW (ClickHouse has no ALTER VIEW … AS for ordinary views).</summary>
    public string ToEditableScript(string definition, Capabilities caps)
    {
        var code = ClickHouseTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        if (code.Count < 3 || !code[0].Is("CREATE") || code[1].Is("OR") || !code[1].Is("VIEW")) return definition;
        var at = code[0].Offset + code[0].Length;
        return definition[..at] + " OR REPLACE" + definition[at..];
    }

    /// <summary>The server's built-in functions for completion, read once per server version (<see cref="ClickHouseFunctions"/>).</summary>
    public Task PrepareCompletionAsync(DbConnection connection, string? serverVersion, CancellationToken ct) => ClickHouseFunctions.EnsureAsync(connection, serverVersion, ct);

    /// <summary>Row counts the server keeps for MergeTree and Memory tables (<c>total_rows</c>): exact, no scan.</summary>
    public async Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        var wanted = objectIds.ToHashSet();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT database, name, total_rows FROM system.tables WHERE database = currentDatabase()";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<RowCount>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = IdOf(r.GetString(0), r.GetString(1));
            if (wanted.Contains(id)) list.Add(new RowCount { ObjectId = id, Rows = r.IsDBNull(2) ? null : (long)Convert.ToUInt64(r.GetValue(2), CultureInfo.InvariantCulture), Estimated = false });
        }
        return list.ToArray();
    }
}

/// <summary>Script as (Phase D5): the stored CREATE, DROP and SELECT … LIMIT; other kinds refuse with the reason.</summary>
public sealed class ClickHouseScripter(ClickHouseMetadata metadata) : IObjectScripter
{
    public async Task<string> ScriptAsync(DbConnection connection, ObjectRef obj, ScriptKind kind, CancellationToken ct)
    {
        var name = ClickHouseLanguageService.Name(obj.Schema) + "." + ClickHouseLanguageService.Name(obj.Name);
        switch (kind)
        {
            case ScriptKind.Create:
                return (await metadata.GetDefinitionAsync(connection, obj, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"{obj.Schema}.{obj.Name} is not in the catalog any more.")) + ";";
            case ScriptKind.Alter:
                {
                    var definition = await metadata.GetDefinitionAsync(connection, obj, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"{obj.Schema}.{obj.Name} is not in the catalog any more.");
                    if (obj.Kind != ObjectKind.View) throw new NotSupportedException("Script as ALTER is available for views; change a ClickHouse table with ALTER TABLE … statements.");
                    var kindWord = ClickHouseTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).Skip(1).FirstOrDefault();
                    if (kindWord.Is("MATERIALIZED"))
                        throw new NotSupportedException("Script as ALTER is not available for a materialized view: change its query with ALTER TABLE … MODIFY QUERY.");
                    if (kindWord.Is("LIVE") || kindWord.Is("WINDOW"))
                        throw new NotSupportedException($"Script as ALTER is not available for a {kindWord.Text.ToLowerInvariant()} view: drop it and create it again.");
                    return metadata.ToEditableScript(definition, null!) + ";";
                }
            case ScriptKind.Drop:
                return $"DROP {DropWord(obj.Kind)} {name};";
            case ScriptKind.DropCreate:
                {
                    var definition = await metadata.GetDefinitionAsync(connection, obj, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"{obj.Schema}.{obj.Name} is not in the catalog any more.");
                    return $"DROP {DropWord(obj.Kind)} IF EXISTS {name};\n{definition};";
                }
            case ScriptKind.SelectTop:
                return $"SELECT *\nFROM {name}\nLIMIT 100;";
            default:
                throw new NotSupportedException($"Script as {kind} is not available for ClickHouse.");
        }
    }

    static string DropWord(ObjectKind kind) => kind == ObjectKind.View ? "VIEW" : "TABLE";
}
