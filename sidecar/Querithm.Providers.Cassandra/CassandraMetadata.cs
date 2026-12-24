using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Cassandra's catalog (Phase D8), read from <c>system_schema</c> and, for the keyspaces a node makes up itself,
/// <c>system_virtual_schema</c>. A keyspace is database and schema. Ids are stable hashes of keyspace, kind and name, and an
/// object's marker is a hash of all its catalog rows: the <c>id</c> in <c>system_schema.tables</c> stays the same after an ALTER.
/// Row counts are never given: only <c>COUNT(*)</c> knows them, and it reads the whole table.
/// </summary>
internal sealed class CassandraMetadata : IMetadataProvider
{
    /// <summary>The server's own keyspaces, on disk; every virtual keyspace is one too.</summary>
    static readonly HashSet<string> SystemKeyspaces =
        new(["system", "system_schema", "system_auth", "system_traces", "system_distributed", "system_cluster_metadata"], StringComparer.Ordinal);

    public const string VirtualNote = "this node only";

    /// <summary>Seconds for one read of the catalog; the caller's token bounds a whole refresh.</summary>
    const int ReadTimeoutS = 30;

    /// <summary>A stable object id the webview holds exactly (<see cref="ObjectIds"/>: 53 bits of the hash).</summary>
    internal static long IdOf(string keyspace, string name) => ObjectIds.Safe(ObjectIds.Hash(keyspace, "rel", name));

    // ---------------------------------------------------------------- reads

    /// <summary>
    /// One of Querithm's own statements over the catalog. It runs at LOCAL_ONE, whatever the profile's level is, and its values are
    /// bound. All of its pages are read.
    /// </summary>
    static async Task ReadAsync(DbConnection connection, string cql, string?[] values, Action<CassandraDataReader> row, CancellationToken ct)
    {
        await using var cmd = ((CassandraConnection)connection).OwnCommand(cql);
        cmd.CommandTimeout = ReadTimeoutS;
        foreach (var v in values) cmd.Parameters.Add(new CassandraParameter { ParameterName = "?", Value = v });
        await using var r = (CassandraDataReader)await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) row(r);
    }

    /// <summary>
    /// The same over <c>system_virtual_schema</c>. Every Cassandra has it since 4.0 and any role reads it; an unlisted product may
    /// not, and then has no virtual keyspaces.
    /// </summary>
    static async Task ReadVirtualAsync(DbConnection connection, string cql, string?[] values, Action<CassandraDataReader> row, CancellationToken ct)
    {
        try { await ReadAsync(connection, cql, values, row, ct).ConfigureAwait(false); }
        catch (CassandraServerException) when (!((CassandraConnection)connection).Product.IsCassandra) { }
    }

    public async Task<DatabaseInfo[]> KeyspacesAsync(CassandraConnection connection, CancellationToken ct)
    {
        var found = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        await ReadAsync(connection, "SELECT keyspace_name FROM system_schema.keyspaces", [], r => found[r.GetString(0)] = SystemKeyspaces.Contains(r.GetString(0)), ct).ConfigureAwait(false);
        await ReadVirtualAsync(connection, "SELECT keyspace_name FROM system_virtual_schema.keyspaces", [], r => found[r.GetString(0)] = true, ct).ConfigureAwait(false);
        return [.. found.Select(k => new DatabaseInfo { Name = k.Key, IsSystem = k.Value })];
    }

    sealed record Table(string Name, string Comment, bool Virtual, List<string?> Marker);

    /// <summary>The tables of a keyspace by name, each with the cells of its own row; a keyspace is on disk or virtual, never both.</summary>
    static async Task<Dictionary<string, Table>> TablesAsync(DbConnection connection, string keyspace, CancellationToken ct)
    {
        var tables = new Dictionary<string, Table>(StringComparer.Ordinal);
        // Every column, since each version adds some: the marker must move with any of them.
        await ReadAsync(connection, "SELECT * FROM system_schema.tables WHERE keyspace_name = ?", [keyspace], r => Add(r, false), ct).ConfigureAwait(false);
        if (tables.Count == 0)
            await ReadVirtualAsync(connection, "SELECT * FROM system_virtual_schema.tables WHERE keyspace_name = ?", [keyspace], r => Add(r, true), ct).ConfigureAwait(false);
        return tables;

        void Add(CassandraDataReader r, bool isVirtual)
        {
            string name = "", comment = "";
            var cells = new List<string?>();
            for (var i = 0; i < r.FieldCount; i++)
            {
                var text = r.Text(i);
                if (r.GetName(i) == "table_name") name = text ?? "";
                else if (r.GetName(i) == "comment") comment = text ?? "";
                cells.Add(r.GetName(i));
                cells.Add(text);
            }
            tables[name] = new(name, comment, isVirtual, cells);
        }
    }

    sealed record Column(string Table, string Name, string Kind, int Position, string Order, string Type)
    {
        /// <summary>The order <c>SELECT *</c> gives: the partition key, the clustering columns, the static ones and the others, those two by name.</summary>
        public int Rank => Kind switch { "partition_key" => 0, "clustering" => 1, "static" => 2, _ => 3 };
        public bool Key => Rank < 2;
    }

    static async Task<List<Column>> ColumnsAsync(DbConnection connection, string keyspace, bool isVirtual, CancellationToken ct)
    {
        var columns = new List<Column>();
        var cql = $"SELECT table_name, column_name, kind, position, clustering_order, type FROM {(isVirtual ? "system_virtual_schema" : "system_schema")}.columns WHERE keyspace_name = ?";
        await ReadAsync(connection, cql, [keyspace], r => columns.Add(new(
            r.GetString(0), r.GetString(1), r.Text(2) ?? "", r.IsDBNull(3) ? -1 : r.GetInt32(3), r.Text(4) ?? "", r.Text(5) ?? "")), ct).ConfigureAwait(false);
        return columns;
    }

    // ---------------------------------------------------------------- IMetadataProvider

    /// <summary>The tables of the connection's keyspace; without one there is nothing to list.</summary>
    public async Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct)
    {
        var keyspace = connection.Database;
        if (keyspace.Length == 0) return [];
        var tables = await TablesAsync(connection, keyspace, ct).ConfigureAwait(false);
        if (tables.Count == 0) return [];
        foreach (var c in await ColumnsAsync(connection, keyspace, tables.Values.First().Virtual, ct).ConfigureAwait(false))
            if (tables.TryGetValue(c.Table, out var t)) t.Marker.AddRange([c.Name, c.Kind, c.Position.ToString(System.Globalization.CultureInfo.InvariantCulture), c.Order, c.Type]);
        return [.. tables.Values.Select(t => new ObjectStamp(IdOf(keyspace, t.Name), keyspace, t.Name, ObjectKind.Table, ObjectIds.Hash([.. t.Marker]), null, Note: t.Virtual ? VirtualNote : null))];
    }

    public async Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var keyspace = connection.Database;
        var wanted = objectIds.ToHashSet();
        if (keyspace.Length == 0 || wanted.Count == 0) return new MetadataBundle([], [], [], []);
        var tables = await TablesAsync(connection, keyspace, ct).ConfigureAwait(false);
        if (tables.Count == 0) return new MetadataBundle([], [], [], []);
        var columns = new List<ColumnRow>();
        var keys = new List<IndexRow>();
        // A keyspace's columns are one partition, read whole: a keyspace holds hundreds of tables at most, not thousands.
        foreach (var table in (await ColumnsAsync(connection, keyspace, tables.Values.First().Virtual, ct).ConfigureAwait(false)).GroupBy(c => c.Table, StringComparer.Ordinal))
        {
            var id = IdOf(keyspace, table.Key);
            if (!wanted.Contains(id) || !tables.ContainsKey(table.Key)) continue; // a materialized view's columns are listed here too
            Column[] ordered = [.. table.OrderBy(c => c.Rank).ThenBy(c => c.Key ? c.Position : 0).ThenBy(c => c.Name, StringComparer.Ordinal)];
            for (var i = 0; i < ordered.Length; i++)
                columns.Add(new ColumnRow(id, i + 1, ordered[i].Name, ordered[i].Type, null, null, null, Nullable: !ordered[i].Key, Identity: false, Computed: false, Default: null));
            // The whole key names one row, so it is a real key, unlike most columnar stores' sorting keys.
            string[] key = [.. ordered.Where(c => c.Key).Select(c => c.Name)];
            if (key.Length > 0) keys.Add(new IndexRow(id, "PRIMARY KEY", Unique: true, Primary: true, key, Constraint: true));
        }
        return new MetadataBundle(columns, [], keys, [],
            Comments: [.. tables.Values.Where(t => t.Comment.Length > 0 && wanted.Contains(IdOf(keyspace, t.Name))).Select(t => new ObjectNote(IdOf(keyspace, t.Name), t.Comment))]);
    }

    /// <summary>
    /// The server's own CREATE statement. The answer to DESCRIBE TABLE has one row for the table and one for each of its indexes, whose
    /// names come as CQL writes them; the text of a virtual table, which no statement can create, comes inside a comment.
    /// </summary>
    public async Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        if (obj.Kind != ObjectKind.Table) return null;
        string? definition = null;
        var name = CqlKeywords.Name(obj.Name);
        await ReadAsync(connection, $"DESCRIBE TABLE {NameOf(obj)}", [], r =>
        {
            int type = r.GetOrdinal("type"), named = r.GetOrdinal("name"), statement = r.GetOrdinal("create_statement");
            if (r.Text(type) == "table" && (r.Text(named) == name || r.Text(named) == obj.Name)) definition ??= r.Text(statement);
        }, ct).ConfigureAwait(false);
        return definition;
    }

    internal static string NameOf(ObjectRef obj) => CqlKeywords.Name(obj.Schema) + "." + CqlKeywords.Name(obj.Name);

    /// <summary>None: tables have no module text, and functions are not listed yet.</summary>
    public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(long, string?)>>([]);
    public Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) => Task.FromResult<Dependency[]>([]);
    public string ToEditableScript(string definition, Capabilities caps) => definition;
    public Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => Task.FromResult<RowCount[]>([]);

    /// <summary>A product Querithm is not tested with says so with every snapshot too: the first run's message is easily missed.</summary>
    public IReadOnlyList<string> Notes(DbConnection connection) => (connection as CassandraConnection)?.Product.Notice is { } notice ? [notice] : [];
}

/// <summary>Script as CREATE (the server's own text), DROP and SELECT for a table. The rest is refused with a reason.</summary>
internal sealed class CassandraScripter(CassandraMetadata metadata) : IObjectScripter
{
    public async Task<string> ScriptAsync(DbConnection connection, ObjectRef obj, ScriptKind kind, CancellationToken ct)
    {
        var name = CassandraMetadata.NameOf(obj);
        if (kind == ScriptKind.SelectTop) return $"SELECT *\nFROM {name}\nLIMIT 100;";
        if (obj.Kind != ObjectKind.Table) throw new NotSupportedException("Scripts of this kind of object are not available for Cassandra yet.");
        switch (kind)
        {
            case ScriptKind.Create: return await CreateAsync(connection, obj, ct).ConfigureAwait(false);
            case ScriptKind.Drop: return $"DROP TABLE {name};";
            case ScriptKind.DropCreate: return $"DROP TABLE IF EXISTS {name};\n{await CreateAsync(connection, obj, ct).ConfigureAwait(false)}";
            case ScriptKind.Alter: throw new NotSupportedException("Script as ALTER is not available for a Cassandra table: change it with ALTER TABLE … ADD, DROP, RENAME or WITH.");
            default: throw new NotSupportedException($"Script as {kind} is not available for Cassandra.");
        }
    }

    async Task<string> CreateAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) =>
        await metadata.GetDefinitionAsync(connection, obj, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"{obj.Schema}.{obj.Name} is not in the catalog any more.");
}
