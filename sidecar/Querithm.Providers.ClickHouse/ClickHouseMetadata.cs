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
/// kind, name); names keep their case (ClickHouse compares them case-sensitively). A MergeTree sorting / primary / partition key is listed
/// as a non-unique index (<see cref="IndexRow.NotAKey"/>): it does not make a row unique, so it never becomes a grid row key.
/// </summary>
public sealed class ClickHouseMetadata : IMetadataProvider
{
    /// <summary>Stable ids and markers: <see cref="ObjectIds.Hash"/> (length-prefixed parts, FNV-1a, 63 bits).</summary>
    internal static long Hash(params string?[] parts) => ObjectIds.Hash(parts);

    /// <summary>A stable object id the webview holds exactly (<see cref="ObjectIds"/>: 53 bits of the hash).</summary>
    internal static long IdOf(string database, string name) => ObjectIds.Safe(Hash(database, "rel", name));

    /// <summary>Engines that read another system: the explorer notes them (their rows live elsewhere).</summary>
    static readonly HashSet<string> External = new(StringComparer.Ordinal)
    {
        "MySQL", "PostgreSQL", "MongoDB", "Redis", "ODBC", "JDBC", "S3", "S3Queue", "URL", "File", "HDFS", "AzureBlobStorage", "AzureQueue", "Kafka",
        "RabbitMQ", "NATS", "Iceberg", "IcebergS3", "IcebergAzure", "DeltaLake", "Hudi", "Hive", "SQLite", "ExternalDistributed", "MaterializedPostgreSQL",
        "Distributed", "Merge", "GCS", "OSS", "COSN", "TimeSeries", "YTsaurus", "ArrowFlight",
    };

    /// <summary>The notes of the two engines that name one other table (<see cref="KindOf"/>); the rename check reads them.</summary>
    internal const string DistributedNote = "external table (Distributed)", BufferNote = "buffer table";

    /// <summary>The note of a materialized view (the explorer shows it; the rename check reads it from <see cref="Dependency.Note"/>).</summary>
    public const string MaterializedViewNote = "materialized view";

    internal static (ObjectKind Kind, string? Note) KindOf(string engine) => engine switch
    {
        "View" => (ObjectKind.View, null),
        "MaterializedView" => (ObjectKind.View, MaterializedViewNote),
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

    /// <remarks>One more for a partitioned table: its marker differs from the one stored before the partition key was read (2026-12-27).</remarks>
    internal const string StampQuery = """
        SELECT database, name, engine, toInt64(bitAnd(cityHash64(create_table_query, engine_full, comment) + (partition_key != ''), 9223372036854775807)) AS marker
        FROM system.tables WHERE database = currentDatabase() AND NOT is_temporary ORDER BY name
        """;

    /// <summary>
    /// The names behind the ids the stamps handed out (an id is a hash of database and name): details are read for the
    /// wanted tables only (lead review of D5), by name. Bounded; an id it does not hold is looked up in system.tables.
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Database, string Name)> _names = new();
    const int MaxNames = 200_000;

    void Remember(long id, string database, string name)
    {
        if (_names.Count >= MaxNames) _names.Clear();
        _names[id] = (database, name);
    }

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
            var id = IdOf(database, name);
            Remember(id, database, name);
            list.Add(new ObjectStamp(id, database, name, kind, r.GetInt64(3), null, Note: note));
        }
        return list;
    }

    public async Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        var database = await DatabaseAsync(connection, ct).ConfigureAwait(false);
        var wanted = objectIds.ToHashSet();
        var tables = await NamesAsync(connection, database, wanted, ct).ConfigureAwait(false);
        var columns = new List<ColumnRow>();
        var sortingKeys = new Dictionary<long, (List<string> Sorting, List<string> Primary, List<string> Partition)>();
        if (tables.Length == 0) return new MetadataBundle(columns, [], [], [], Comments: []);
        // system.columns, system.data_skipping_indices and system.tables filter on database and table before they read: only
        // the wanted tables are read (9b.clickhouse in §14).
        await using (var cmd = Filtered(connection, """
            SELECT table, position, name, type, default_kind, default_expression, comment, is_in_sorting_key, is_in_primary_key, is_in_partition_key
            FROM system.columns WHERE database = currentDatabase()@table ORDER BY table, position
            """, tables))
        {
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
                if (!sortingKeys.TryGetValue(id, out var keys)) sortingKeys[id] = keys = ([], [], []);
                if (Convert.ToBoolean(r.GetValue(7), CultureInfo.InvariantCulture)) keys.Sorting.Add(name);
                if (Convert.ToBoolean(r.GetValue(8), CultureInfo.InvariantCulture)) keys.Primary.Add(name);
                if (Convert.ToBoolean(r.GetValue(9), CultureInfo.InvariantCulture)) keys.Partition.Add(name);
            }
        }
        var indexes = new List<IndexRow>();
        foreach (var (id, keys) in sortingKeys)
        {
            // Not Unique, not Primary, NotAKey: a MergeTree key orders and indexes rows, it never makes one unique.
            if (keys.Primary.Count > 0) indexes.Add(new IndexRow(id, "PRIMARY KEY", Unique: false, Primary: false, keys.Primary.ToArray(), NotAKey: true));
            if (keys.Sorting.Count > 0 && !keys.Sorting.SequenceEqual(keys.Primary)) indexes.Add(new IndexRow(id, "ORDER BY", Unique: false, Primary: false, keys.Sorting.ToArray(), NotAKey: true));
            // The columns the partition expression reads (toYYYYMM(d) names d): the server renames none of them.
            if (keys.Partition.Count > 0) indexes.Add(new IndexRow(id, "PARTITION BY", Unique: false, Primary: false, keys.Partition.ToArray(), NotAKey: true));
        }
        await using (var cmd = Filtered(connection, "SELECT table, name, expr, type FROM system.data_skipping_indices WHERE database = currentDatabase()@table ORDER BY table, name", tables))
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = IdOf(database, r.GetString(0));
                if (wanted.Contains(id)) indexes.Add(new IndexRow(id, r.GetString(1), Unique: false, Primary: false, [r.GetString(2)], NotAKey: true));
            }
        }
        var comments = new List<ObjectNote>();
        await using (var cmd = Filtered(connection, "SELECT name, comment FROM system.tables WHERE database = currentDatabase()@name AND comment <> ''", tables))
        {
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = IdOf(database, r.GetString(0));
                if (wanted.Contains(id)) comments.Add(new ObjectNote(id, r.GetString(1)));
            }
        }
        return new MetadataBundle(columns, [], indexes, [], Comments: comments);
    }

    /// <summary>
    /// The names travel in the request's URL: above this many, the read takes the whole database and keeps the wanted ids
    /// here (a full refresh), so the URL stays far below the server's limit (http_max_uri_size, 1 MiB by default).
    /// </summary>
    internal const int MaxNamesInFilter = 1000;

    /// <summary><paramref name="sql"/> with <c>@table</c> / <c>@name</c> as "AND that column IN the wanted names" (or nothing when they are many).</summary>
    static ClickHouseCommand Filtered(DbConnection connection, string sql, string[] tables)
    {
        var cmd = (ClickHouseCommand)connection.CreateCommand();
        var filter = tables.Length <= MaxNamesInFilter;
        cmd.CommandText = sql.Replace("@table", filter ? " AND table IN {tables:Array(String)}" : "", StringComparison.Ordinal)
            .Replace("@name", filter ? " AND name IN {tables:Array(String)}" : "", StringComparison.Ordinal);
        if (filter) cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "tables", Value = tables, ClickHouseType = "Array(String)" });
        return cmd;
    }

    /// <summary>The names of the wanted ids in <paramref name="database"/>: from the stamps, or read (names only) when one is not held.</summary>
    async Task<string[]> NamesAsync(DbConnection connection, string database, HashSet<long> wanted, CancellationToken ct)
    {
        var names = new List<string>(wanted.Count);
        var missing = false;
        foreach (var id in wanted)
            if (_names.TryGetValue(id, out var n) && n.Database == database) names.Add(n.Name);
            else missing = true;
        if (!missing) return [.. names];
        names.Clear();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM system.tables WHERE database = currentDatabase() AND NOT is_temporary";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = r.GetString(0);
            var id = IdOf(database, name);
            Remember(id, database, name);
            if (wanted.Contains(id)) names.Add(name);
        }
        return [.. names];
    }

    /// <summary>Nullable(T), LowCardinality(Nullable(T)) and SimpleAggregateFunction(f, Nullable(T)) hold NULL; every other type does not.</summary>
    internal static bool IsNullable(string type)
    {
        var t = type.Trim();
        while (true)
        {
            if (t.StartsWith("LowCardinality(", StringComparison.Ordinal) && t.EndsWith(')')) t = t["LowCardinality(".Length..^1].Trim();
            // SimpleAggregateFunction(f, Nullable(T)) holds what its last argument holds (review round 2).
            else if (t.StartsWith("SimpleAggregateFunction(", StringComparison.Ordinal) && t.EndsWith(')')
                     && ClickHouseValues.LastArgument(t["SimpleAggregateFunction(".Length..^1]) is { } inner) t = inner;
            else break;
        }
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
    /// What an object reads and what reads it. Two sources, merged: the catalog's own list (<c>system.tables.dependencies_*</c>:
    /// a source table lists the materialized views that read it — measured on the fixture), and the stored definitions of
    /// views, materialized views and dictionaries read on tokens (<see cref="ClickHouseDefinitions"/>): an ordinary view's
    /// tables, a materialized view's TO target, a dictionary's ClickHouse source, a dictGet's dictionary (lead review of D5), and
    /// the table a Distributed or Buffer table names in its engine.
    /// Definitions are fetched only when they can name the object (a server-side substring test), then decided on tokens.
    /// </summary>
    public Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) =>
        GetDependenciesAsync(connection, obj, MaxDefinitions, ct);

    /// <summary>
    /// The most view / dictionary definitions read for one object's dependencies. Beyond it the list would be incomplete,
    /// so it is refused with the reason instead (lead review 2: a cut never passes silently; a rename then refuses).
    /// </summary>
    internal const int MaxDefinitions = 20_000;

    internal async Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, int maxDefinitions, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        var found = new Dictionary<(DependencyDirection, string, string), (ObjectKind Kind, string? Note)>();
        await using (var cmd = (ClickHouseCommand)connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT 'usedBy' AS direction, d.1 AS dep_db, d.2 AS dep_name, ifNull(e.engine, '') AS dep_engine FROM system.tables AS s
                  ARRAY JOIN arrayZip(s.dependencies_database, s.dependencies_table) AS d
                  LEFT JOIN system.tables AS e ON e.database = d.1 AND e.name = d.2
                  WHERE s.database = {db:String} AND s.name = {name:String}
                UNION ALL
                SELECT 'uses', t.database, t.name, t.engine FROM system.tables AS t
                  WHERE has(arrayZip(t.dependencies_database, t.dependencies_table), ({db:String}, {name:String}))
                """;
            Bind(cmd, obj);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                // Review round 3: the catalog's list holds only insert-fed views; one whose engine this user cannot see (or that
                // is gone by the join) is taken as the materialized view it most likely is, so a rename is refused, not waved on.
                var engine = r.GetString(3);
                found.TryAdd((r.GetString(0) == "uses" ? DependencyDirection.Uses : DependencyDirection.UsedBy, r.GetString(1), r.GetString(2)),
                    engine.Length == 0 && r.GetString(0) == "usedBy" ? (ObjectKind.View, MaterializedViewNote) : KindOf(engine));
            }
        }
        var engines = new Dictionary<(string, string), string>();
        var definitions = new List<(string Database, string Name, string Definition)>();
        await using (var cmd = (ClickHouseCommand)connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT database, name, engine, create_table_query FROM system.tables
                WHERE engine IN ('View', 'MaterializedView', 'LiveView', 'WindowView', 'Dictionary', 'Distributed', 'Buffer')
                  AND ((database = {db:String} AND name = {name:String}) OR position(create_table_query, {name:String}) > 0)
                ORDER BY (database = {db:String} AND name = {name:String}) DESC
                LIMIT {cap:UInt32}
                """;
            Bind(cmd, obj);
            cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "cap", Value = (uint)maxDefinitions + 1, ClickHouseType = "UInt32" });
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (definitions.Count == maxDefinitions)
                    throw new InvalidOperationException($"More than {maxDefinitions:N0} view and dictionary definitions on this server contain the name {obj.Name}, so the list of what uses {obj.Schema}.{obj.Name} would be incomplete and is not given.");
                engines[(r.GetString(0), r.GetString(1))] = r.GetString(2);
                definitions.Add((r.GetString(0), r.GetString(1), r.GetString(3)));
            }
        }
        foreach (var (database, name, definition) in definitions)
        {
            var self = database == obj.Schema && name == obj.Name;
            foreach (var reference in ClickHouseDefinitions.References(definition, database))
            {
                if (self)
                {
                    if (reference.Database == obj.Schema && reference.Name == obj.Name) continue;
                    found.TryAdd((DependencyDirection.Uses, reference.Database, reference.Name), (ObjectKind.Table, null));
                }
                else if (reference.Database == obj.Schema && reference.Name == obj.Name)
                    found.TryAdd((DependencyDirection.UsedBy, database, name), KindOf(engines[(database, name)]));
            }
        }
        return found.Select(f =>
        {
            var (kind, note) = engines.TryGetValue((f.Key.Item2, f.Key.Item3), out var engine) ? KindOf(engine) : f.Value;
            return new Dependency
            {
                Direction = f.Key.Item1, Note = note,
                Object = new ObjectRef { Schema = f.Key.Item2, Name = f.Key.Item3, ObjectId = IdOf(f.Key.Item2, f.Key.Item3), Kind = kind },
            };
        }).OrderBy(d => d.Direction).ThenBy(d => d.Object.Schema, StringComparer.Ordinal).ThenBy(d => d.Object.Name, StringComparer.Ordinal).ToArray();
    }

    static void Bind(ClickHouseCommand cmd, ObjectRef obj)
    {
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "db", Value = obj.Schema, ClickHouseType = "String" });
        cmd.Parameters.Add(new ClickHouseDbParameter { ParameterName = "name", Value = obj.Name, ClickHouseType = "String" });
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
