using System.Data.Common;
using System.Globalization;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Cassandra;

internal enum CassandraKind { Table, View, Type, Function, Aggregate, Trigger }

/// <summary>A column of a table or a materialized view, as <c>system_schema.columns</c> has it.</summary>
internal sealed record CassandraColumn(string Table, string Name, string Kind, int Position, string Order, string Type)
{
    public KeyRole? Role => Kind switch { "partition_key" => KeyRole.Partition, "clustering" => KeyRole.Clustering, "static" => KeyRole.Static, _ => null };
    /// <summary>In the primary key.</summary>
    public bool Key => Role is KeyRole.Partition or KeyRole.Clustering;
    /// <summary>The order <c>SELECT *</c> gives: the partition key, the clustering columns, the static ones and the others, those two by name.</summary>
    public int Rank => Role is { } role ? (int)role : 3;
    /// <summary>The place in its part of the key, from 1. The server counts from 0, and says -1 for a column outside the key.</summary>
    public int? KeyPosition => Key && Position >= 0 ? Position + 1 : null;
    public bool? KeyDescending => Role == KeyRole.Clustering ? Order == "desc" : null;
}

/// <summary>An index of a table. <paramref name="Target"/> is a column's name, or CQL's own words for a part of a collection: <c>values(tags)</c>.</summary>
internal sealed record CassandraIndex(string Name, string Target);

/// <summary>One object of a keyspace, with everything its catalog rows say.</summary>
internal sealed record CassandraObject(CassandraKind Kind, long Id, string Name)
{
    /// <summary>A table the node makes up itself.</summary>
    public bool Virtual { get; init; }
    public string Comment { get; init; } = "";
    /// <summary>The table a materialized view or a trigger belongs to.</summary>
    public string Of { get; init; } = "";
    /// <summary>A function's or an aggregate's argument types, as CQL writes them; two functions of one name differ in these.</summary>
    public string[] Arguments { get; init; } = [];
    /// <summary>A function's argument names, or a type's field names.</summary>
    public string[] Names { get; init; } = [];
    /// <summary>The types of a user type's fields.</summary>
    public string[] FieldTypes { get; init; } = [];
    public string ReturnType { get; init; } = "";
    /// <summary>An aggregate's state type, and the functions it calls for each row and at the end (empty: none).</summary>
    public string StateType { get; init; } = "";
    public string StateFunction { get; init; } = "";
    public string FinalFunction { get; init; } = "";
    /// <summary>The Java class of a trigger.</summary>
    public string Class { get; init; } = "";
    public List<CassandraColumn> Columns { get; } = [];
    public List<CassandraIndex> Indexes { get; } = [];
    /// <summary>The cells of all its catalog rows: its change marker is their hash.</summary>
    public required List<string?> Cells { get; init; }

    public ObjectKind Shown => Kind switch
    {
        CassandraKind.View => ObjectKind.View, CassandraKind.Type => ObjectKind.Type, CassandraKind.Trigger => ObjectKind.Trigger,
        CassandraKind.Function or CassandraKind.Aggregate => ObjectKind.Func, _ => ObjectKind.Table,
    };

    public bool Relation => Kind is CassandraKind.Table or CassandraKind.View;
    public bool Routine => Kind is CassandraKind.Function or CassandraKind.Aggregate;

    public string? Note => Kind switch
    {
        CassandraKind.Table when Virtual => CassandraMetadata.VirtualNote,
        CassandraKind.View => "materialized view of " + CqlKeywords.Name(Of),
        CassandraKind.Aggregate => "aggregate",
        _ => null,
    };

    /// <summary>A routine's argument list as DROP takes it. DESCRIBE may spell a type otherwise (<see cref="CassandraCatalog.Plain"/>).</summary>
    public string Signature => "(" + string.Join(", ", Arguments) + ")";
}

/// <summary>
/// One keyspace as its catalog describes it (Phase D8), read from <c>system_schema</c> or, for a keyspace the node makes up itself,
/// <c>system_virtual_schema</c>. One statement per catalog table, each for the whole keyspace (one partition there): the number of
/// statements does not grow with the number of objects.
/// </summary>
internal sealed class CassandraCatalog
{
    /// <summary>
    /// In every change marker. A build that reads more of the catalog than the one before has another value here, so that
    /// objects an older build stored are read again, in a file that went back to that build too.
    /// </summary>
    const string Format = "keys-and-kinds";

    /// <summary>Seconds for one read of the catalog; the caller's token bounds a whole refresh.</summary>
    const int ReadTimeoutS = 30;

    // A server that lists something twice gets it once: every reader of the list can rely on names that differ.
    CassandraCatalog(string keyspace, List<CassandraObject> objects) => (Keyspace, Objects) = (keyspace, [.. objects.DistinctBy(o => o.Id)]);

    public string Keyspace { get; }
    public IReadOnlyList<CassandraObject> Objects { get; }

    // ---------------------------------------------------------------- ids

    /// <summary>
    /// A stable object id the webview holds exactly (<see cref="ObjectIds"/>: 53 bits of the hash). A table and a view share their
    /// names; a type, a function and a trigger may have the name of either.
    /// </summary>
    internal static long IdOf(string keyspace, CassandraKind kind, params string[] name) =>
        ObjectIds.Safe(ObjectIds.Hash([keyspace, kind switch { CassandraKind.Table or CassandraKind.View => "rel", _ => kind.ToString() }, .. name]));

    // ---------------------------------------------------------------- reads

    /// <summary>One catalog row by column name. A newer version has more columns, another product may have fewer.</summary>
    sealed class Row
    {
        readonly Dictionary<string, string?> _cells = new(StringComparer.Ordinal);

        public Row(CassandraDataReader r)
        {
            for (var i = 0; i < r.FieldCount; i++)
            {
                var (name, text) = (r.GetName(i), r.Text(i));
                if (name is "table_name" or "view_name" or "type_name" or "index_name" or "function_name" or "aggregate_name" or "trigger_name") Named(text ?? "");
                _cells[name] = text;
                Cells.Add(name);
                Cells.Add(text);
            }
        }

        public List<string?> Cells { get; } = [];
        public string this[string column] => _cells.GetValueOrDefault(column) ?? "";
        /// <summary>The texts in a <c>list&lt;text&gt;</c>, or in a <c>map&lt;text, text&gt;</c> each key followed by its value: the cell comes as a CQL literal.</summary>
        public string[] Texts(string column) => [.. CqlTokenizer.Tokenize(this[column]).Select(CqlTokenizer.StringValue).OfType<string>()];
        public string Option(string column, string key)
        {
            var texts = Texts(column);
            for (var i = 0; i + 1 < texts.Length; i += 2) if (texts[i] == key) return texts[i + 1];
            return "";
        }
    }

    /// <summary>A name as the server gave it, unless it is longer than any server allows.</summary>
    internal static string Named(string name, int most = CassandraLimits.MaxNameChars) => name.Length <= most ? name
        : throw new CassandraValueException($"The server's catalog has a name of {name.Length.ToString("N0", CultureInfo.InvariantCulture)} characters, more than Querithm reads.");

    /// <summary>
    /// One of Querithm's own statements over the catalog. It runs at LOCAL_ONE, whatever the profile's level is, and its values are
    /// bound. All of its pages are read, up to <paramref name="most"/> (<see cref="CassandraLimits.MaxCatalogBytes"/>).
    /// </summary>
    public static async Task ReadAsync(DbConnection connection, string cql, string?[] values, Action<CassandraDataReader> row, CancellationToken ct, long most = CassandraLimits.MaxCatalogBytes,
        int rowCost = CassandraLimits.RowCost)
    {
        await using var cmd = ((CassandraConnection)connection).OwnCommand(cql);
        cmd.CommandTimeout = ReadTimeoutS;
        foreach (var v in values) cmd.Parameters.Add(new CassandraParameter { ParameterName = "?", Value = v });
        await using var r = (CassandraDataReader)await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if (r.Cost(rowCost) > most) throw new CassandraValueException($"The server's catalog is larger than Querithm reads ({most / (1024 * 1024)} MB in one table).");
            row(r);
        }
    }

    /// <summary>
    /// Whether the answer says that the server has no such catalog table. Every Apache Cassandra since 4.0 has them all, and any role
    /// reads them, so there it is an error like any other. An unlisted product may lack one: it then has nothing of that kind.
    /// </summary>
    static bool IsMissing(DbConnection connection, CassandraServerException ex) =>
        !((CassandraConnection)connection).Product.IsCassandra && ex.Code is CqlError.Invalid or CqlError.Syntax or CqlError.Unauthorized;

    /// <summary>As <see cref="ReadAsync"/>, for a catalog table another product may lack (<see cref="IsMissing"/>).</summary>
    public static async Task ReadOptionalAsync(DbConnection connection, string cql, string?[] values, Action<CassandraDataReader> row, CancellationToken ct, int rowCost = CassandraLimits.RowCost)
    {
        try { await ReadAsync(connection, cql, values, row, ct, rowCost: rowCost).ConfigureAwait(false); }
        catch (CassandraServerException ex) when (IsMissing(connection, ex)) { }
    }

    /// <summary>All of a catalog table's rows of a keyspace, with every column, since each version adds some: a marker must move with any of them.</summary>
    static async Task<List<Row>> RowsAsync(DbConnection connection, string table, string keyspace, CancellationToken ct)
    {
        var rows = new List<Row>();
        var cql = $"SELECT * FROM {table} WHERE keyspace_name = ?";
        if (table == "system_schema.tables") await ReadAsync(connection, cql, [keyspace], r => rows.Add(new(r)), ct, rowCost: CassandraLimits.NamedRowCost).ConfigureAwait(false);
        else await ReadOptionalAsync(connection, cql, [keyspace], r => rows.Add(new(r)), ct, CassandraLimits.NamedRowCost).ConfigureAwait(false);
        return rows;
    }

    /// <summary>The whole catalog of a keyspace, which is on disk or virtual, never both; no objects for one that does not exist.</summary>
    public static async Task<CassandraCatalog> ReadAsync(DbConnection connection, string keyspace, CancellationToken ct)
    {
        var objects = new List<CassandraObject>();
        var tables = await RowsAsync(connection, "system_schema.tables", keyspace, ct).ConfigureAwait(false);
        var isVirtual = false;
        if (tables.Count == 0)
        {
            tables = await RowsAsync(connection, "system_virtual_schema.tables", keyspace, ct).ConfigureAwait(false);
            isVirtual = tables.Count > 0;
        }
        foreach (var t in tables)
            objects.Add(new(CassandraKind.Table, IdOf(keyspace, CassandraKind.Table, t["table_name"]), t["table_name"]) { Virtual = isVirtual, Comment = t["comment"], Cells = Marked(t) });
        var relations = new Dictionary<string, CassandraObject>(StringComparer.Ordinal);
        foreach (var o in objects) relations.TryAdd(o.Name, o);
        // A view with a table's name was made after the table was read and dropped: the next refresh has it.
        if (!isVirtual) objects.AddRange((await OthersAsync(connection, keyspace, ct).ConfigureAwait(false)).Where(o => o.Kind != CassandraKind.View || relations.TryAdd(o.Name, o)));
        if (relations.Count == 0) return new(keyspace, objects);
        // A keyspace's columns are one partition, read whole: a keyspace holds hundreds of tables at most, not thousands.
        var cql = $"SELECT table_name, column_name, kind, position, clustering_order, type FROM {(isVirtual ? "system_virtual_schema" : "system_schema")}.columns WHERE keyspace_name = ?";
        await ReadAsync(connection, cql, [keyspace], r =>
        {
            var c = new CassandraColumn(r.GetString(0), Named(r.GetString(1), CassandraLimits.MaxColumnNameChars), r.Text(2) ?? "", r.IsDBNull(3) ? -1 : r.GetInt32(3), r.Text(4) ?? "", r.Text(5) ?? "");
            if (!relations.TryGetValue(c.Table, out var of)) return; // made between two reads: the next refresh has it
            of.Columns.Add(c);
            of.Cells.AddRange([c.Name, c.Kind, c.Position.ToString(CultureInfo.InvariantCulture), c.Order, c.Type]);
        }, ct).ConfigureAwait(false);
        foreach (var o in relations.Values)
            o.Columns.Sort((a, b) => (a.Rank, a.Key ? a.Position : 0).CompareTo((b.Rank, b.Key ? b.Position : 0)) is var by and not 0 ? by : string.CompareOrdinal(a.Name, b.Name));
        if (isVirtual) return new(keyspace, objects);
        foreach (var i in await RowsAsync(connection, "system_schema.indexes", keyspace, ct).ConfigureAwait(false))
        {
            if (!relations.TryGetValue(i["table_name"], out var of)) continue;
            of.Indexes.Add(new(i["index_name"], TargetOf(i.Option("options", "target"))));
            of.Cells.AddRange(i.Cells);
        }
        return new(keyspace, objects);
    }

    static List<string?> Marked(Row row) => [Format, .. row.Cells];

    /// <summary>What a keyspace on disk can hold beside its tables.</summary>
    public static async Task<List<CassandraObject>> OthersAsync(DbConnection connection, string keyspace, CancellationToken ct)
    {
        var objects = new List<CassandraObject>();
        foreach (var v in await RowsAsync(connection, "system_schema.views", keyspace, ct).ConfigureAwait(false))
            objects.Add(new(CassandraKind.View, IdOf(keyspace, CassandraKind.View, v["view_name"]), v["view_name"]) { Comment = v["comment"], Of = v["base_table_name"], Cells = Marked(v) });
        foreach (var t in await RowsAsync(connection, "system_schema.types", keyspace, ct).ConfigureAwait(false))
            objects.Add(new(CassandraKind.Type, IdOf(keyspace, CassandraKind.Type, t["type_name"]), t["type_name"]) { Names = t.Texts("field_names"), FieldTypes = t.Texts("field_types"), Cells = Marked(t) });
        objects.AddRange(await RoutinesAsync(connection, keyspace, ct).ConfigureAwait(false));
        objects.AddRange(await TriggersAsync(connection, keyspace, ct).ConfigureAwait(false));
        return objects;
    }

    public static async Task<List<CassandraObject>> TriggersAsync(DbConnection connection, string keyspace, CancellationToken ct) =>
        (await RowsAsync(connection, "system_schema.triggers", keyspace, ct).ConfigureAwait(false)).ConvertAll(t =>
            new CassandraObject(CassandraKind.Trigger, IdOf(keyspace, CassandraKind.Trigger, t["table_name"], t["trigger_name"]), t["trigger_name"]) { Of = t["table_name"], Class = t.Option("options", "class"), Cells = Marked(t) });

    /// <summary>The functions and the aggregates of a keyspace.</summary>
    public static async Task<List<CassandraObject>> RoutinesAsync(DbConnection connection, string keyspace, CancellationToken ct)
    {
        var routines = new List<CassandraObject>();
        foreach (var f in await RowsAsync(connection, "system_schema.functions", keyspace, ct).ConfigureAwait(false))
        {
            var arguments = f.Texts("argument_types");
            routines.Add(new(CassandraKind.Function, IdOf(keyspace, CassandraKind.Function, [f["function_name"], .. arguments]), f["function_name"])
            {
                Arguments = arguments, Names = f.Texts("argument_names"), ReturnType = f["return_type"], Cells = Marked(f),
            });
        }
        foreach (var a in await RowsAsync(connection, "system_schema.aggregates", keyspace, ct).ConfigureAwait(false))
        {
            var arguments = a.Texts("argument_types");
            routines.Add(new(CassandraKind.Aggregate, IdOf(keyspace, CassandraKind.Aggregate, [a["aggregate_name"], .. arguments]), a["aggregate_name"])
            {
                Arguments = arguments, ReturnType = a["return_type"], StateType = a["state_type"], StateFunction = a["state_func"], FinalFunction = a["final_func"], Cells = Marked(a),
            });
        }
        return routines;
    }

    /// <summary>An index's target as its options have it, in CQL: <c>"Id"</c> and <c>email</c> are columns, <c>keys(m)</c>, <c>entries(m)</c>, <c>values(m)</c> and <c>full(l)</c> what a collection's index covers.</summary>
    static string TargetOf(string target)
    {
        var code = CqlTokenizer.Tokenize(target).FindAll(t => t.Kind is not (PgTokenKind.Whitespace or PgTokenKind.Comment));
        return code is [{ Kind: PgTokenKind.QuotedIdent or PgTokenKind.Word } name] ? CqlTokenizer.NameOf(name) : target;
    }

    // ---------------------------------------------------------------- what uses what

    /// <summary>Each object with one that it names itself: a view its table, a column its type, an aggregate its functions, a trigger its table.</summary>
    public IEnumerable<(CassandraObject User, CassandraObject Used)> Uses(CancellationToken ct = default)
    {
        var tables = Objects.Where(o => o.Kind == CassandraKind.Table).ToDictionary(o => o.Name, StringComparer.Ordinal);
        var types = Objects.Where(o => o.Kind == CassandraKind.Type).ToDictionary(o => o.Name, StringComparer.Ordinal);
        var functions = new Dictionary<(string, string), CassandraObject>();
        foreach (var f in Objects) if (f.Kind == CassandraKind.Function) functions.TryAdd((f.Name, Plain(f.Arguments)), f);
        foreach (var o in Objects)
        {
            ct.ThrowIfCancellationRequested();
            if (o.Kind is CassandraKind.View or CassandraKind.Trigger && tables.TryGetValue(o.Of, out var table)) yield return (o, table);
            foreach (var name in o.Columns.Select(c => c.Type).Concat(o.FieldTypes).Concat(o.Arguments).Append(o.ReturnType).Append(o.StateType).SelectMany(TypeNames).Distinct(StringComparer.Ordinal))
                if (types.TryGetValue(name, out var type)) yield return (o, type);
            if (o.Kind != CassandraKind.Aggregate) continue;
            // The state function takes the state and the aggregate's own arguments, the final one the state alone.
            if (functions.TryGetValue((o.StateFunction, Plain([o.StateType, .. o.Arguments])), out var state)) yield return (o, state);
            if (functions.TryGetValue((o.FinalFunction, Plain([o.StateType])), out var final)) yield return (o, final);
        }

        static string Plain(string[] arguments) => string.Join('\0', arguments.Select(CassandraCatalog.Plain));
    }

    /// <summary>
    /// A type, or several, to compare with another spelling: its words without any <c>frozen&lt;…&gt;</c>. The catalog has a routine's
    /// tuple argument as <c>frozen&lt;tuple&lt;int, bigint&gt;&gt;</c> and the answer to DESCRIBE as <c>tuple&lt;int, bigint&gt;</c>. No two routines differ in
    /// that word alone: an argument is always frozen, whether it says so or not.
    /// </summary>
    internal static string Plain(string types)
    {
        var code = CqlTokenizer.Tokenize(types).FindAll(t => t.Kind != PgTokenKind.Whitespace);
        var (words, open) = (new List<string>(), new Stack<bool>());
        for (var i = 0; i < code.Count; i++)
        {
            var frozen = code[i].Kind == PgTokenKind.Word && code[i].Text.Equals("frozen", StringComparison.OrdinalIgnoreCase) && i + 1 < code.Count && code[i + 1].Text == "<";
            if (frozen) i++;
            if (code[i].Text == "<") open.Push(frozen);
            if (!frozen && !(code[i].Text == ">" && open.TryPop(out var dropped) && dropped)) words.Add(code[i].Text);
        }
        return string.Join(' ', words);
    }

    /// <summary>
    /// The user types a type names: <c>frozen&lt;map&lt;text, "Addr"&gt;&gt;</c> has Addr. A name before <c>&lt;</c> is a collection's, and a
    /// native type's stands bare (a user type of the same name comes in quotes).
    /// </summary>
    static IEnumerable<string> TypeNames(string type)
    {
        var code = CqlTokenizer.Tokenize(type).FindAll(t => t.Kind != PgTokenKind.Whitespace);
        for (var i = 0; i < code.Count; i++)
        {
            if (i + 1 < code.Count && code[i + 1].Text == "<") continue;
            if (code[i].Kind == PgTokenKind.QuotedIdent || (code[i].Kind == PgTokenKind.Word && !CqlKeywords.IsType(code[i].Text))) yield return CqlTokenizer.NameOf(code[i]);
        }
    }
}
