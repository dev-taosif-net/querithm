using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Data.Common;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Cassandra's catalog for the explorer and completion (Phase D8), as <see cref="CassandraCatalog"/> reads it. A keyspace is database
/// and schema. Ids are stable hashes of keyspace, kind and name, and an object's marker is a hash of all its catalog rows: the
/// <c>id</c> in <c>system_schema.tables</c> stays the same after an ALTER. An aggregate is listed as a function and a materialized view as a
/// view, each with a note that says so. Row counts are never given: only <c>COUNT(*)</c> knows them, and it reads the whole table.
/// </summary>
internal sealed class CassandraMetadata : IMetadataProvider
{
    /// <summary>The server's own keyspaces, on disk; every virtual keyspace is one too.</summary>
    static readonly HashSet<string> SystemKeyspaces =
        new(["system", "system_schema", "system_auth", "system_traces", "system_distributed", "system_cluster_metadata"], StringComparer.Ordinal);

    public const string VirtualNote = CqlTables.VirtualNote;
    public const string NotOneStatement = "The server's text of this object reads as more than one statement, so it is not opened as a script.";
    public const string NoDescribe = "This server has no DESCRIBE statement, which Apache Cassandra has since 4.0, so it cannot say how the object was made.";

    public async Task<DatabaseInfo[]> KeyspacesAsync(CassandraConnection connection, CancellationToken ct)
    {
        var found = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        await CassandraCatalog.ReadAsync(connection, "SELECT keyspace_name FROM system_schema.keyspaces", [], r => found[CassandraCatalog.Named(r.GetString(0))] = SystemKeyspaces.Contains(r.GetString(0)), ct).ConfigureAwait(false);
        await CassandraCatalog.ReadOptionalAsync(connection, "SELECT keyspace_name FROM system_virtual_schema.keyspaces", [], r => found[CassandraCatalog.Named(r.GetString(0))] = true, ct).ConfigureAwait(false);
        return [.. found.Select(k => new DatabaseInfo { Name = k.Key, IsSystem = k.Value })];
    }

    // ---------------------------------------------------------------- the objects

    /// <summary>The objects of the connection's keyspace; without one there is nothing to list.</summary>
    public async Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct)
    {
        var keyspace = connection.Database;
        if (keyspace.Length == 0) return [];
        var catalog = await CassandraCatalog.ReadAsync(connection, keyspace, ct).ConfigureAwait(false);
        Remember(connection, catalog);
        var tables = catalog.Objects.Where(o => o.Kind == CassandraKind.Table).ToDictionary(o => o.Name, o => o.Id, StringComparer.Ordinal);
        return [.. catalog.Objects.Select(o => new ObjectStamp(o.Id, keyspace, o.Name, o.Shown, ObjectIds.Hash([.. o.Cells]), o.ReturnType.Length > 0 ? o.ReturnType : null,
            ParentObjectId: o.Kind == CassandraKind.Trigger && tables.TryGetValue(o.Of, out var table) ? table : null, Note: o.Note))];
    }

    public async Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var wanted = objectIds.ToHashSet();
        if (connection.Database.Length == 0 || wanted.Count == 0) return new MetadataBundle([], [], [], []);
        var catalog = await CassandraCatalog.ReadAsync(connection, connection.Database, ct).ConfigureAwait(false);
        var (columns, arguments, indexes, comments) = (new List<ColumnRow>(), new List<ParamRow>(), new List<IndexRow>(), new List<ObjectNote>());
        foreach (var o in catalog.Objects.Where(o => wanted.Contains(o.Id)))
        {
            for (var i = 0; i < o.Columns.Count; i++)
                columns.Add(new ColumnRow(o.Id, i + 1, o.Columns[i].Name, o.Columns[i].Type, null, null, null, Nullable: !o.Columns[i].Key, Identity: false, Computed: false, Default: null,
                    KeyRole: o.Columns[i].Role, KeyPosition: o.Columns[i].KeyPosition, KeyDescending: o.Columns[i].KeyDescending));
            // A user type's fields.
            for (var i = 0; i < o.FieldTypes.Length; i++)
                columns.Add(new ColumnRow(o.Id, i + 1, o.Names.ElementAtOrDefault(i) ?? "", o.FieldTypes[i], null, null, null, Nullable: true, Identity: false, Computed: false, Default: null));
            for (var i = 0; i < o.Arguments.Length; i++)
                arguments.Add(new ParamRow(o.Id, i + 1, o.Names.ElementAtOrDefault(i) ?? "", o.Arguments[i], null, Output: false, HasDefault: false));
            // The whole key names one row, so it is a real key, unlike most columnar stores' sorting keys. No other index is unique.
            string[] key = [.. o.Columns.Where(c => c.Key).Select(c => c.Name)];
            if (key.Length > 0) indexes.Add(new IndexRow(o.Id, "PRIMARY KEY", Unique: true, Primary: true, key, Constraint: true));
            foreach (var i in o.Indexes) indexes.Add(new IndexRow(o.Id, i.Name, Unique: false, Primary: false, [i.Target], NotAKey: true));
            if (o.Comment.Length > 0) comments.Add(new ObjectNote(o.Id, o.Comment));
        }
        return new MetadataBundle(columns, arguments, indexes, [], Comments: comments);
    }

    /// <summary>What an object names itself, and what names it, all in its own keyspace: the catalog keeps no other links.</summary>
    public async Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        var catalog = await CassandraCatalog.ReadAsync(connection, obj.Schema, ct).ConfigureAwait(false);
        var found = new List<Dependency>();
        foreach (var (user, used) in catalog.Uses(ct))
        {
            if (Is(user)) Add(DependencyDirection.Uses, used);
            else if (Is(used)) Add(DependencyDirection.UsedBy, user);
        }
        return [.. found];

        bool Is(CassandraObject o) => obj.ObjectId is { } id ? o.Id == id : o.Name == obj.Name && o.Shown == obj.Kind;
        void Add(DependencyDirection direction, CassandraObject o) =>
            found.Add(new Dependency { Direction = direction, Object = new ObjectRef { Database = catalog.Keyspace, Schema = catalog.Keyspace, Name = o.Name, Kind = o.Shown, ObjectId = o.Id }, Note = o.Note });
    }

    public Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => Task.FromResult<RowCount[]>([]);

    /// <summary>A product Querithm is not tested with says so with every snapshot too: the first run's message is easily missed.</summary>
    public IReadOnlyList<string> Notes(DbConnection connection) => (connection as CassandraConnection)?.Product.Notice is { } notice ? [notice] : [];

    // ---------------------------------------------------------------- aggregates a user made

    /// <summary>
    /// The names of the aggregates in each keyspace read so far, by profile and server: the address alone does not tell two servers
    /// apart that are reached through two bastions. Names only: a function may share one, and then counts as an aggregate too.
    /// </summary>
    readonly ConcurrentDictionary<(string Profile, string Server, string Keyspace), FrozenSet<string>> _aggregates = new();
    const int MostKeyspaces = 1000;

    static (string, string, string) KeyOf(DbConnection connection, string keyspace) => ((connection as CassandraConnection)?.ProfileId ?? "", connection.DataSource, keyspace);

    void Remember(DbConnection connection, CassandraCatalog catalog)
    {
        if (_aggregates.Count >= MostKeyspaces) _aggregates.Clear(); // read again with the next refresh
        _aggregates[KeyOf(connection, catalog.Keyspace)] = catalog.Objects.Where(o => o.Kind == CassandraKind.Aggregate).Select(o => o.Name).ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether the last read of the catalog found an aggregate of this name, for <see cref="CqlRequest.Read"/>. It asks no server: false
    /// for a keyspace that was not read since the start, which costs the run nothing but the page size an aggregate gets.
    /// </summary>
    public bool IsAggregate(DbConnection connection, string? keyspace, string name) =>
        _aggregates.TryGetValue(KeyOf(connection, keyspace ?? connection.Database), out var names) && names.Contains(name);

    // ---------------------------------------------------------------- definitions

    /// <summary>What a row of DESCRIBE's answer is about: its type there, the bare name, and a routine's argument types (<see cref="CassandraCatalog.Plain"/>).</summary>
    readonly record struct Subject(string Type, string Name, string Arguments = "")
    {
        /// <summary>The name comes as CQL writes it, a routine's with its argument types.</summary>
        public static Subject Of(string type, string name) => CqlTokenizer.Tokenize(name).Find(t => t.Kind != PgTokenKind.Whitespace) is { Length: > 0 } first
            ? new(type, CqlTokenizer.NameOf(first), CassandraCatalog.Plain(name[(first.Offset + first.Length)..])) : new(type, name);

        public static Subject Of(CassandraObject o) => o.Kind switch
        {
            CassandraKind.View => new("materialized_view", o.Name),
            CassandraKind.Function => new("function", o.Name, CassandraCatalog.Plain(o.Signature)),
            CassandraKind.Aggregate => new("aggregate", o.Name, CassandraCatalog.Plain(o.Signature)),
            _ => default,
        };
    }

    /// <summary>The rows of DESCRIBE's answer, in its order.</summary>
    static async Task<List<(Subject Of, string Text)>> DescribeAsync(DbConnection connection, string what, CancellationToken ct)
    {
        var rows = new List<(Subject, string)>();
        try
        {
            await CassandraCatalog.ReadAsync(connection, "DESCRIBE " + what, [], r =>
                rows.Add((Subject.Of(r.Text(r.GetOrdinal("type")) ?? "", r.Text(r.GetOrdinal("name")) ?? ""), WholeBody(r.Text(r.GetOrdinal("create_statement")) ?? ""))), ct).ConfigureAwait(false);
        }
        // The text is always the same but for the name, so a server that cannot read it does not have the statement.
        catch (CassandraServerException ex) when (ex.Code == CqlError.Syntax) { throw new NotSupportedException(NoDescribe, ex); }
        return rows;
    }

    /// <summary>
    /// A function's text with its body in quotes that hold it. The server writes every body between $$ and $$, and one that has $$
    /// inside, or ends with a $, would end early: the rest would run as statements of whoever runs the script (S10).
    /// </summary>
    static string WholeBody(string text)
    {
        var end = text.LastIndexOf("$$", StringComparison.Ordinal);
        if (end < 0 || CqlTokenizer.Tokenize(text).Find(t => t.Kind == PgTokenKind.DollarString) is not { Length: > 0 } first) return text;
        var start = first.Offset + 2;
        if (end < start || !text.AsSpan(end + 2).Trim().SequenceEqual(";")) return text;
        var body = text[start..end];
        return body.Contains("$$", StringComparison.Ordinal) || body.EndsWith('$') ? text[..first.Offset] + CqlTokenizer.Literal(body) + text[(end + 2)..] : text;
    }

    /// <summary>One statement, or none (a virtual table's text is a comment): what a script of one object may be.</summary>
    static bool IsOne(string? text) => text == null || CassandraLanguageService.CountStatements(text) <= 1;

    static string? One(string? text) => IsOne(text) ? text : throw new NotSupportedException(NotOneStatement);

    /// <summary>
    /// The server's own CREATE statement. A table's answer has a row for the table, one for each of its indexes, which follow it here
    /// too, and on 5.0 one for each materialized view, which is an object of its own. The text of a virtual table, which no
    /// statement can create, comes inside a comment. DESCRIBE knows no triggers: theirs is written from the catalog.
    /// </summary>
    public async Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        switch (obj.Kind)
        {
            case ObjectKind.Table:
                var rows = await DescribeAsync(connection, "TABLE " + NameOf(obj), ct).ConfigureAwait(false);
                if (rows.Find(r => r.Of == new Subject("table", obj.Name)).Text is not { } table) return null;
                One(table);
                var indexes = string.Join("\n", rows.Where(r => r.Of.Type == "index").Select(r => One(r.Text)));
                return indexes.Length > 0 ? $"{table}\n\n{indexes}" : table;
            case ObjectKind.View:
                return One((await DescribeAsync(connection, "MATERIALIZED VIEW " + NameOf(obj), ct).ConfigureAwait(false)).Find(r => r.Of == new Subject("materialized_view", obj.Name)).Text);
            case ObjectKind.Type:
                return One((await DescribeAsync(connection, "TYPE " + NameOf(obj), ct).ConfigureAwait(false)).Find(r => r.Of == new Subject("type", obj.Name)).Text);
            case ObjectKind.Func:
                var texts = new List<string>();
                foreach (var kind in (await RoutinesAsync(connection, obj, ct).ConfigureAwait(false)).GroupBy(r => r.Kind))
                {
                    var described = await DescribeAsync(connection, $"{Noun(kind.Key)} {NameOf(obj)}", ct).ConfigureAwait(false);
                    var byRoutine = new Dictionary<Subject, string>();
                    foreach (var (of, text) in described) byRoutine.TryAdd(of, text);
                    foreach (var r in kind)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (One(byRoutine.GetValueOrDefault(Subject.Of(r))) is { } text) texts.Add(text);
                    }
                }
                return texts.Count > 0 ? string.Join("\n\n", texts) : null;
            case ObjectKind.Trigger:
                return await TriggerAsync(connection, obj, ct).ConfigureAwait(false) is { } trigger ? TriggerText(obj.Schema, trigger) : null;
            default: return null;
        }
    }

    /// <summary>The texts of views, functions and triggers. All of a keyspace come in one answer.</summary>
    public async Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var (keyspace, wanted) = (connection.Database, objectIds.ToHashSet());
        if (keyspace.Length == 0 || wanted.Count == 0) return [];
        var objects = (await CassandraCatalog.OthersAsync(connection, keyspace, ct).ConfigureAwait(false)).FindAll(o => wanted.Contains(o.Id));
        if (objects.Count == 0) return [];
        var described = new Dictionary<Subject, string>();
        foreach (var (of, text) in await DescribeAsync(connection, "KEYSPACE " + CqlKeywords.Name(keyspace), ct).ConfigureAwait(false)) described.TryAdd(of, text);
        return [.. objects.Select(o => (o.Id, o.Kind == CassandraKind.Trigger ? TriggerText(keyspace, o) : described.GetValueOrDefault(Subject.Of(o)))).Where(o => o.Item2 != null && IsOne(o.Item2))];
    }

    /// <summary>The functions and aggregates an object reference means: one when it has an id, else every one of the name.</summary>
    public static async Task<List<CassandraObject>> RoutinesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) =>
        (await CassandraCatalog.RoutinesAsync(connection, obj.Schema, ct).ConfigureAwait(false)).FindAll(r => obj.ObjectId is { } id ? r.Id == id : r.Name == obj.Name);

    /// <summary>The trigger an object reference means. Its name is its table's own: without an id it may be another table's.</summary>
    public static async Task<CassandraObject?> TriggerAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) =>
        (await CassandraCatalog.TriggersAsync(connection, obj.Schema, ct).ConfigureAwait(false)).Find(t => obj.ObjectId is { } id ? t.Id == id : t.Name == obj.Name);

    static string TriggerText(string keyspace, CassandraObject trigger) =>
        $"CREATE TRIGGER {CqlKeywords.Name(trigger.Name)} ON {CqlKeywords.Name(keyspace)}.{CqlKeywords.Name(trigger.Of)} USING {CqlTokenizer.Literal(trigger.Class)};";

    /// <summary>The object's kind in a statement: <c>DROP MATERIALIZED VIEW</c>.</summary>
    internal static string Noun(CassandraKind kind) => kind == CassandraKind.View ? "MATERIALIZED VIEW" : kind.ToString().ToUpperInvariant();

    internal static string NameOf(ObjectRef obj) => CqlKeywords.Name(obj.Schema) + "." + obj.Kind switch
    {
        ObjectKind.Type => CqlKeywords.TypeName(obj.Name),
        ObjectKind.Func => CqlKeywords.RoutineName(obj.Name),
        _ => CqlKeywords.Name(obj.Name),
    };

    /// <summary>A function or an aggregate can be replaced as it stands. For the others CQL has no such statement, which the script says first.</summary>
    public string ToEditableScript(string definition, Capabilities caps) => Editable(definition);

    internal static string Editable(string definition)
    {
        var code = CqlTokenizer.Tokenize(definition).FindAll(t => t.Kind is not (PgTokenKind.Whitespace or PgTokenKind.Comment));
        if (code is not [{ Kind: PgTokenKind.Word } create, { Kind: PgTokenKind.Word } noun, ..] || !create.Text.Equals("CREATE", StringComparison.OrdinalIgnoreCase)) return definition;
        return noun.Text.ToUpperInvariant() switch
        {
            "FUNCTION" or "AGGREGATE" => Replacing(code),
            "MATERIALIZED" => "-- A materialized view cannot be replaced: drop it first, or change its options with ALTER MATERIALIZED VIEW … WITH.\n" + definition,
            "TYPE" => "-- A type cannot be replaced: change it with ALTER TYPE … ADD or ALTER TYPE … RENAME.\n" + definition,
            "TRIGGER" => "-- A trigger cannot be replaced: drop it first.\n" + definition,
            _ => definition,
        };

        // Several statements when the reference named every function of the name; a body is one token and is never looked into.
        string Replacing(List<PgToken> tokens)
        {
            var text = new StringBuilder(definition.Length + 64);
            var copied = 0;
            for (var i = 0; i < tokens.Count - 1; i++)
            {
                if ((i > 0 && tokens[i - 1].Text != ";") || !tokens[i].Text.Equals("CREATE", StringComparison.OrdinalIgnoreCase)) continue;
                var end = tokens[i].Offset + tokens[i].Length;
                text.Append(definition, copied, end - copied).Append(" OR REPLACE");
                copied = end;
            }
            return text.Append(definition, copied, definition.Length - copied).ToString();
        }
    }
}
