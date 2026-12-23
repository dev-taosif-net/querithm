using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Querithm.Contract;

namespace Querithm.Intelligence.Catalog;

/// <summary>
/// Completion audit Phase 1 item 6: an engine's bundled offline catalog — its system relations (SQL Server <c>sys.*</c>,
/// DMVs and <c>INFORMATION_SCHEMA</c>; PostgreSQL <c>pg_catalog</c> and <c>information_schema</c>; MySQL
/// <c>information_schema</c>, <c>performance_schema</c> and <c>sys</c>; Oracle <c>V$</c>, <c>ALL_</c> and <c>USER_</c> views;
/// DuckDB <c>duckdb_*()</c> functions and its <c>information_schema</c> / <c>pg_catalog</c> views; SQLite's schema table and
/// pragma functions) with their columns, and its built-in functions with every overload. Cassandra's file holds functions
/// only, written from the server's source, since no server lists them (Phase D8). The others are generated from the §14 fixture's
/// servers (<c>SystemCatalogGenerator</c>, QUERITHM_GEN_CATALOGS=1), never read from a server at run time: the snapshot
/// leaves system objects out, and completion works before any connection.
/// </summary>
public sealed class SystemCatalog
{
    /// <summary>The note system relations carry (<see cref="SnapObject.Note"/>), which listings use to keep them out of unqualified lists.</summary>
    public const string SystemNote = "system";

    /// <summary>Which server and version the data was read from (shown nowhere; for the notices and §16).</summary>
    public required string Source { get; init; }

    /// <summary>System relations as snapshot objects: negative ids, <see cref="SystemNote"/>, columns (and a table function's parameters).</summary>
    public required IReadOnlyList<SnapObject> Relations { get; init; }

    /// <summary>
    /// Relations reached by an unqualified name (PostgreSQL's pg_catalog comes first on every search path; Oracle's
    /// <c>V$</c>, <c>ALL_</c> and <c>USER_</c> views are public synonyms), by name.
    /// </summary>
    public required IReadOnlySet<string> UnqualifiedSchemas { get; init; }

    /// <summary>
    /// Built-in functions in the shape of <c>PgCompletionRules.BuiltinRoutines</c>: schema "", one object per overload,
    /// each parameter's display text as its name, the result and description as <see cref="SnapObject.ReturnType"/>.
    /// </summary>
    public required IReadOnlyList<SnapObject> Routines { get; init; }

    /// <summary>Built-ins written without parentheses (<c>CURRENT_DATE</c>, Oracle <c>SYSDATE</c>), upper case.</summary>
    public required IReadOnlySet<string> Niladic { get; init; }

    /// <summary>
    /// Phase D8 (Cassandra): which server versions have each of <see cref="Routines"/>, by its place there. The server does
    /// not list its own functions, and they differ by version. Null when the file names none, as every other engine's.
    /// </summary>
    public IReadOnlyList<RoutineVersions>? Versions { get; init; }

    static readonly ConcurrentDictionary<string, Lazy<SystemCatalog?>> Loaded = new(StringComparer.Ordinal);

    /// <summary>
    /// The catalog of <paramref name="engine"/> (mssql, pg, mysql, oracle, duckdb, sqlite, cassandra), read from the assembly on first
    /// use (never at start: §12 cold start), or null when none is bundled or it cannot be read.
    /// </summary>
    // Read once even when warm-up and the first request ask together (review 2026-12-03: both parsed the file).
    public static SystemCatalog? For(string engine) =>
        Loaded.GetOrAdd(engine, static e => new Lazy<SystemCatalog?>(() => Load(e), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    /// <summary>Reads the bundled file again, uncached (tests measure the first-use cost with it).</summary>
    internal static SystemCatalog? Load(string engine)
    {
        try
        {
            using var stream = typeof(SystemCatalog).Assembly.GetManifestResourceStream($"Querithm.Catalog.{engine}.json");
            if (stream == null) return null;
            var file = JsonSerializer.Deserialize(stream, CatalogJson.Default.CatalogFile);
            return file == null ? null : From(file);
        }
        // Any failure is "no catalog" (the Lazy above would otherwise keep rethrowing it); never out-of-memory.
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    /// <summary>Builds the runtime shape; internal for tests that feed a small file.</summary>
    internal static SystemCatalog From(CatalogFile file)
    {
        var relations = new List<SnapObject>(file.Relations.Length);
        foreach (var r in file.Relations)
        {
            if (string.IsNullOrEmpty(r.Name)) continue;
            relations.Add(new SnapObject
            {
                Id = IdOf(r.Schema, r.Name), Schema = r.Schema, Name = r.Name, Note = SystemNote,
                Kind = r.Kind switch { "table" => ObjectKind.Table, "function" => ObjectKind.Tvf, _ => ObjectKind.View },
                Columns = r.Columns.Select((c, i) => new SnapColumn { Name = c[0], Type = c.Length > 1 ? c[1] : "", Nullable = true, Ordinal = i + 1 }).ToArray(),
                Params = r.Params?.Select((p, i) => new SnapParam { Name = p[0], Type = p.Length > 1 ? p[1] : "", Ordinal = i + 1 }).ToArray(),
            });
        }
        var routines = new List<SnapObject>();
        var niladic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<RoutineVersions>? versions = file.Functions.Any(f => f.Since != null) ? [] : null;
        foreach (var f in file.Functions)
        {
            if (string.IsNullOrEmpty(f.Name)) continue;
            if (f.Niladic) niladic.Add(f.Name.ToUpperInvariant());
            foreach (var o in f.Overloads)
            {
                var doc = string.IsNullOrEmpty(o.Returns) ? f.Description : f.Description is { Length: > 0 } d ? $"returns {o.Returns} — {d}" : $"returns {o.Returns}";
                routines.Add(new SnapObject
                {
                    Schema = "", Name = f.Name, Kind = f.Kind == "table" ? ObjectKind.Tvf : ObjectKind.Func, ReturnType = doc,
                    Params = o.Params.Select((p, i) => new SnapParam { Name = p, Type = "", Ordinal = i + 1 }).ToArray(),
                });
                versions?.Add(new RoutineVersions(o.Since ?? f.Since, f.Removed, f.Deprecated, f.Instead));
            }
        }
        return new SystemCatalog
        {
            Source = file.Source, Relations = relations, Routines = routines, Niladic = niladic, Versions = versions,
            UnqualifiedSchemas = new HashSet<string>(file.UnqualifiedSchemas ?? [], StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>A stable negative id per (schema, name): never one a server gives a user object (they are positive or hashes ≥ 0).</summary>
    /// <remarks>
    /// FNV-1a over schema, U+0001, name — fed in turn, not joined into a string per object first (review 2026-12-03 L-e:
    /// about 2,200 strings on Oracle's load); the ids are the ones the joined string gave.
    /// </remarks>
    internal static long IdOf(string schema, string name)
    {
        var h = 14695981039346656037UL;
        foreach (var ch in schema) { h ^= ch; h *= 1099511628211UL; }
        h ^= '\u0001'; h *= 1099511628211UL;
        foreach (var ch in name) { h ^= ch; h *= 1099511628211UL; }
        return -2 - (long)(h & 0x3FFF_FFFF_FFFF_FFFFUL);
    }
}

/// <summary>
/// The versions of one routine (<see cref="SystemCatalog.Versions"/>), as "major.minor": the first that has it, the first
/// that has it no more, the first whose documentation says to use another, and that other name.
/// </summary>
public readonly record struct RoutineVersions(string? Since, string? Removed, string? Deprecated, string? Instead);

/// <summary>The bundled file (Data/&lt;engine&gt;.json). Short property names: the files are read on every first use.</summary>
public sealed record CatalogFile
{
    [JsonPropertyName("engine")] public required string Engine { get; init; }
    [JsonPropertyName("source")] public required string Source { get; init; }
    /// <summary>Schemas whose relations an unqualified name reaches (pg_catalog; Oracle's public synonyms are written with schema "").</summary>
    [JsonPropertyName("unqualified")] public string[]? UnqualifiedSchemas { get; init; }
    [JsonPropertyName("relations")] public required CatalogRelation[] Relations { get; init; }
    [JsonPropertyName("functions")] public required CatalogFunction[] Functions { get; init; }
}

public sealed record CatalogRelation
{
    [JsonPropertyName("s")] public required string Schema { get; init; }
    [JsonPropertyName("n")] public required string Name { get; init; }
    /// <summary>table, view or function (a table-valued function: <c>sys.dm_exec_sql_text(…)</c>, <c>duckdb_tables()</c>).</summary>
    [JsonPropertyName("k")] public required string Kind { get; init; }
    /// <summary>Each column as [name, type].</summary>
    [JsonPropertyName("c")] public required string[][] Columns { get; init; }
    /// <summary>A table function's parameters as [name, type]; null otherwise.</summary>
    [JsonPropertyName("p")] public string[][]? Params { get; init; }
}

public sealed record CatalogFunction
{
    [JsonPropertyName("n")] public required string Name { get; init; }
    /// <summary>scalar, aggregate, window or table.</summary>
    [JsonPropertyName("k")] public string Kind { get; init; } = "scalar";
    [JsonPropertyName("z")] public bool Niladic { get; init; }
    [JsonPropertyName("d")] public string? Description { get; init; }
    [JsonPropertyName("o")] public required CatalogOverload[] Overloads { get; init; }
    /// <summary>Only in a file whose functions differ by server version (<see cref="RoutineVersions"/>).</summary>
    [JsonPropertyName("since")] public string? Since { get; init; }
    [JsonPropertyName("removed")] public string? Removed { get; init; }
    [JsonPropertyName("deprecated")] public string? Deprecated { get; init; }
    [JsonPropertyName("instead")] public string? Instead { get; init; }
}

public sealed record CatalogOverload
{
    /// <summary>Each parameter as shown: <c>text</c>, <c>start integer</c>, <c>VARIADIC "any"</c>, <c>[Z]</c>.</summary>
    [JsonPropertyName("p")] public required string[] Params { get; init; }
    [JsonPropertyName("r")] public string Returns { get; init; } = "";
    /// <summary>An overload that came after the function itself.</summary>
    [JsonPropertyName("since")] public string? Since { get; init; }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(CatalogFile))]
[JsonSerializable(typeof(CatalogRelation))]
[JsonSerializable(typeof(CatalogFunction))]
internal sealed partial class CatalogJson : JsonSerializerContext;

/// <summary>
/// A catalog list read on its first use (a static rules instance holds it from type load; the file is read when completion
/// first needs it, §12): <see cref="SystemCatalog.Relations"/> or <see cref="SystemCatalog.Routines"/> of one engine, empty
/// when that engine has no bundled catalog.
/// </summary>
public sealed class CatalogList(string engine, bool routines) : IReadOnlyList<SnapObject>
{
    IReadOnlyList<SnapObject>? _items;

    IReadOnlyList<SnapObject> Items => _items ??= SystemCatalog.For(engine) is { } c ? (routines ? c.Routines : c.Relations) : [];

    public SnapObject this[int index] => Items[index];
    public int Count => Items.Count;
    public IEnumerator<SnapObject> GetEnumerator() => Items.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    public static CatalogList Relations(string engine) => new(engine, false);
    public static CatalogList Routines(string engine) => new(engine, true);
}
