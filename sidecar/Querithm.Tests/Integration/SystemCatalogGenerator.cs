using System.Data.Common;
using System.Text;
using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Querithm.Intelligence.Catalog;
using Querithm.Providers.Oracle;
using Querithm.Providers.SqlServer;
using Xunit.Abstractions;

namespace Querithm.Tests.Integration;

/// <summary>
/// Completion audit Phase 1 item 6: writes each engine's bundled offline catalog
/// (sidecar/Querithm.Intelligence.Catalog/Data/&lt;engine&gt;.json) from the §14 fixture's servers. A tool, not a test:
/// it runs only with QUERITHM_IT=1 and QUERITHM_GEN_CATALOGS=1, and its output is reviewed like code. Names, columns,
/// types and signatures only, plus PostgreSQL's (PostgreSQL License) and DuckDB's (MIT) own function descriptions
/// (THIRD-PARTY-NOTICES). Run one engine with --filter "FullyQualifiedName~SystemCatalogGenerator.Pg".
/// </summary>
[Collection("catalog-gen")]
public sealed class SystemCatalogGenerator(ITestOutputHelper output)
{
    const string Gate = "QUERITHM_GEN_CATALOGS";

    static string DataDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var data = Path.Combine(d.FullName, "Querithm.Intelligence.Catalog", "Data");
            if (Directory.Exists(data)) return data;
        }
        throw new DirectoryNotFoundException("Querithm.Intelligence.Catalog/Data not found above the test output");
    }

    /// <summary>One relation or function per line, sorted: a regenerated file diffs by object.</summary>
    void Write(CatalogFile f)
    {
        var sb = new StringBuilder();
        sb.Append("{\"engine\":").Append(JsonSerializer.Serialize(f.Engine)).Append(",\"source\":").Append(JsonSerializer.Serialize(f.Source));
        if (f.UnqualifiedSchemas is { Length: > 0 } u) sb.Append(",\"unqualified\":").Append(JsonSerializer.Serialize(u));
        sb.Append(",\n\"relations\":[\n");
        sb.AppendJoin(",\n", f.Relations.OrderBy(r => r.Schema, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => JsonSerializer.Serialize(r, CatalogJson.Default.CatalogRelation)));
        sb.Append("],\n\"functions\":[\n");
        sb.AppendJoin(",\n", f.Functions.OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => JsonSerializer.Serialize(x, CatalogJson.Default.CatalogFunction)));
        sb.Append("]}\n");
        var path = Path.Combine(DataDir(), f.Engine + ".json");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        output.WriteLine($"{f.Engine}: {f.Relations.Length} relations, {f.Functions.Length} functions ({f.Functions.Sum(x => x.Overloads.Length)} overloads), {new FileInfo(path).Length / 1024} KB");
    }

    static async Task<List<object?[]>> Rows(DbConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await r.ReadAsync())
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    static string S(object? v) => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
    static int I(object? v) => v == null ? 0 : Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Rows of (schema, name, kind, column, type) grouped into relations, column order kept.</summary>
    static CatalogRelation[] Group(IEnumerable<(string Schema, string Name, string Kind, string Column, string Type)> rows) =>
        rows.GroupBy(r => (r.Schema, r.Name))
            .Select(g => new CatalogRelation { Schema = g.Key.Schema, Name = g.Key.Name, Kind = g.First().Kind, Columns = g.Select(r => new[] { r.Column, r.Type }).ToArray() })
            .ToArray();

    // ------------------------------------------------------------------------------------------ PostgreSQL

    /// <summary>
    /// Functions the PostgreSQL documentation lists by name although pg_proc describes them as an operator's implementation
    /// (external review 2026-12-03 item 4: the description filter dropped them): kept, with that description.
    /// </summary>
    static readonly string[] DocumentedOperatorFunctions = ["array_cat", "starts_with"];

    /// <summary>A PostgreSQL / DuckDB string literal ('' doubled).</summary>
    static string PgLiteral(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>A PostgreSQL / DuckDB / SQLite delimited identifier ("" doubled).</summary>
    static string Ident(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    [IntegrationFact(Gate)]
    public async Task Pg()
    {
        await using var c = new NpgsqlConnection($"Host={TestHost.PgHost};Port=54329;Username=postgres;Password={TestHost.PgPassword};Database=postgres");
        await c.OpenAsync();
        var version = S((await Rows(c, "SHOW server_version"))[0][0]);
        var rel = await Rows(c, """
            SELECT n.nspname, c.relname, CASE WHEN c.relkind IN ('v','m') THEN 'view' ELSE 'table' END, a.attname::text, format_type(a.atttypid, a.atttypmod)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE n.nspname IN ('pg_catalog', 'information_schema') AND c.relkind IN ('r', 'v', 'm', 'p') AND c.relname !~ '^_' 
            ORDER BY 1, 2, a.attnum
            """);
        // Functions a query calls: not an operator's, a type's I/O, an aggregate's support or a handler, nothing taking
        // or returning internal / cstring, nothing named _x. Parameters as written in CREATE FUNCTION, defaults in [ ].
        var fn = await Rows(c, $$"""
            SELECT p.proname,
                   ARRAY(SELECT CASE WHEN a.inord > p.pronargs - p.pronargdefaults THEN '[' ELSE '' END
                                || CASE WHEN a.mode = 'v' THEN 'VARIADIC ' ELSE '' END
                                || COALESCE(NULLIF(a.name, '') || ' ', '') || format_type(a.typ, NULL)
                                || CASE WHEN a.inord > p.pronargs - p.pronargdefaults THEN ']' ELSE '' END
                         -- Every argument (proallargtypes when a VARIADIC / OUT / TABLE one exists), the input ones kept
                         -- (review 2026-12-03: names and VARIADIC were dropped for all of those).
                         FROM (SELECT x.typ, x.name, x.mode, x.ord, row_number() OVER (ORDER BY x.ord) AS inord
                               FROM unnest(COALESCE(p.proallargtypes, p.proargtypes::oid[]), p.proargnames, p.proargmodes) WITH ORDINALITY x(typ, name, mode, ord)
                               WHERE COALESCE(x.mode, 'i') IN ('i', 'b', 'v')) a
                         ORDER BY a.ord)::text[],
                   pg_get_function_result(p.oid), p.prokind::text, d.description
            FROM pg_proc p
            JOIN pg_namespace n ON n.oid = p.pronamespace AND n.nspname = 'pg_catalog'
            LEFT JOIN pg_description d ON d.objoid = p.oid AND d.classoid = 'pg_proc'::regclass AND d.objsubid = 0
            WHERE p.prokind IN ('f', 'a', 'w') AND p.proname !~ '^_'
              AND NOT EXISTS (SELECT 1 FROM pg_type t WHERE p.oid IN (t.typinput, t.typoutput, t.typreceive, t.typsend, t.typmodin, t.typmodout, t.typanalyze))
              AND NOT EXISTS (SELECT 1 FROM pg_aggregate g WHERE p.oid IN (g.aggtransfn, g.aggfinalfn, g.aggcombinefn, g.aggserialfn, g.aggdeserialfn, g.aggmtransfn, g.aggminvtransfn, g.aggmfinalfn))
              AND NOT EXISTS (SELECT 1 FROM pg_cast k WHERE k.castfunc = p.oid)
              AND p.prorettype NOT IN ('internal'::regtype, 'cstring'::regtype, 'trigger'::regtype, 'event_trigger'::regtype, 'language_handler'::regtype,
                                       'fdw_handler'::regtype, 'index_am_handler'::regtype, 'table_am_handler'::regtype, 'tsm_handler'::regtype)
              AND NOT ('internal'::regtype::oid = ANY(p.proargtypes::oid[])) AND NOT ('cstring'::regtype::oid = ANY(p.proargtypes::oid[]))
              AND (COALESCE(d.description, '') NOT LIKE 'implementation of %' OR p.proname IN ({{string.Join(", ", DocumentedOperatorFunctions.Select(PgLiteral))}}))
              AND COALESCE(d.description, '') NOT LIKE 'I/O%' AND COALESCE(d.description, '') NOT LIKE '%support'
            ORDER BY p.proname, p.oid
            """);
        string[] niladic = ["current_catalog", "current_date", "current_role", "current_schema", "current_time", "current_timestamp", "current_user", "localtime", "localtimestamp", "session_user", "system_user", "user"];
        var functions = fn.GroupBy(r => S(r[0])).Select(g => new CatalogFunction
        {
            Name = g.Key, Kind = S(g.First()[3]) switch { "a" => "aggregate", "w" => "window", _ => "scalar" },
            Description = g.Select(r => S(r[4])).FirstOrDefault(d => d.Length > 0),
            Overloads = g.Select(r => new CatalogOverload { Params = (string[])r[1]!, Returns = S(r[2]) }).DistinctBy(o => string.Join(",", o.Params)).ToArray(),
        }).ToList();
        foreach (var n in niladic.Where(n => functions.All(f => f.Name != n)))
            functions.Add(new CatalogFunction { Name = n, Niladic = true, Overloads = [new CatalogOverload { Params = [] }] });
        functions = functions.Select(f => niladic.Contains(f.Name) ? f with { Niladic = true } : f).ToList();
        Write(new CatalogFile
        {
            Engine = "pg", Source = "PostgreSQL " + version, UnqualifiedSchemas = ["pg_catalog"],
            Relations = Group(rel.Select(r => (S(r[0]), S(r[1]), S(r[2]), S(r[3]), S(r[4])))), Functions = [.. functions],
        });
    }

    // ------------------------------------------------------------------------------------------ SQL Server

    [IntegrationFact(Gate)]
    public async Task Mssql()
    {
        await using var c = new SqlConnection($"Server={TestHost.MssqlHost},{TestHost.MssqlPort};Database=master;User ID=sa;Password={TestHost.MssqlPassword};TrustServerCertificate=True;Encrypt=Optional");
        await c.OpenAsync();
        var version = S((await Rows(c, "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64))"))[0][0]);
        var rel = await Rows(c, """
            SELECT s.name, o.name, RTRIM(o.type), c.name, TYPE_NAME(c.user_type_id), c.max_length, c.precision, c.scale
            FROM sys.all_objects o JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.all_columns c ON c.object_id = o.object_id
            WHERE o.is_ms_shipped = 1 AND s.name IN ('sys', 'INFORMATION_SCHEMA') AND o.type IN ('V', 'IF', 'TF')
            ORDER BY s.name, o.name, c.column_id
            """);
        var prm = await Rows(c, """
            SELECT s.name, o.name, p.name, TYPE_NAME(p.user_type_id), p.max_length, p.precision, p.scale
            FROM sys.all_objects o JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.all_parameters p ON p.object_id = o.object_id
            WHERE o.is_ms_shipped = 1 AND s.name = 'sys' AND o.type IN ('IF', 'TF') AND p.parameter_id > 0
            ORDER BY s.name, o.name, p.parameter_id
            """);
        var paramsOf = prm.GroupBy(r => (S(r[0]), S(r[1])))
            .ToDictionary(g => g.Key, g => g.Select(r => new[] { S(r[2]), SqlServerMetadata.TypeDisplay(S(r[3]), I(r[4]), I(r[5]), I(r[6])) }).ToArray());
        var relations = Group(rel.Select(r => (S(r[0]), S(r[1]), S(r[2]) == "V" ? "view" : "function", S(r[3]), SqlServerMetadata.TypeDisplay(S(r[4]), I(r[5]), I(r[6]), I(r[7])))))
            .Select(r => r.Kind == "function" && paramsOf.TryGetValue((r.Schema, r.Name), out var ps) ? r with { Params = ps } : r).ToArray();
        // Functions stay the hand-written Builtins of the T-SQL service: SQL Server keeps no catalog of its built-ins.
        Write(new CatalogFile { Engine = "mssql", Source = "SQL Server " + version, Relations = relations, Functions = [] });
    }

    // ------------------------------------------------------------------------------------------ MySQL / MariaDB

    [IntegrationFact(Gate)]
    public async Task MySql()
    {
        var all = new Dictionary<(string, string), CatalogRelation>();
        var sources = new List<string>();
        foreach (var port in new[] { 33084, 33118 }) // MySQL 8.4, then what MariaDB 11.8 adds
        {
            await using var c = new MySqlConnection($"Server=127.0.0.1;Port={port};User ID=root;Password={TestHost.MySqlPassword};SslMode=Required;Pooling=False");
            await c.OpenAsync();
            sources.Add(S((await Rows(c, "SELECT VERSION()"))[0][0]));
            var rel = await Rows(c, """
                SELECT c.TABLE_SCHEMA, c.TABLE_NAME, t.TABLE_TYPE, c.COLUMN_NAME, c.COLUMN_TYPE
                FROM information_schema.COLUMNS c JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
                WHERE c.TABLE_SCHEMA IN ('information_schema', 'performance_schema', 'sys')
                ORDER BY c.TABLE_SCHEMA, c.TABLE_NAME, c.ORDINAL_POSITION
                """);
            foreach (var r in Group(rel.Select(r => (S(r[0]), S(r[1]), S(r[2]) == "VIEW" || S(r[2]) == "SYSTEM VIEW" ? "view" : "table", S(r[3]), S(r[4])))))
                all.TryAdd((r.Schema.ToLowerInvariant(), r.Name.ToLowerInvariant()), r);
        }
        // Functions are MySqlCompletion.Builtins (hand-written): neither server keeps signatures of its built-ins.
        Write(new CatalogFile { Engine = "mysql", Source = string.Join(" + ", sources), Relations = [.. all.Values], Functions = [] });
    }

    // ------------------------------------------------------------------------------------------ Oracle

    [IntegrationFact(Gate)]
    public async Task Oracle()
    {
        await using var c = new OracleConnection(OracleIntegrationTests.ConnectionString(OracleIntegrationTests.MonitorUser));
        await c.OpenAsync();
        var version = S((await Rows(c, "SELECT version_full FROM product_component_version WHERE ROWNUM = 1"))[0][0]);
        // V$, ALL_ and USER_ views as their public synonyms name them (DBA_ needs a privileged login and repeats ALL_).
        var rel = await Rows(c, """
            SELECT s.synonym_name, c.column_name, c.data_type, c.data_type_owner, c.data_length, c.char_length, c.char_used, c.data_precision, c.data_scale
            FROM all_synonyms s JOIN all_tab_columns c ON c.owner = s.table_owner AND c.table_name = s.table_name
            WHERE s.owner = 'PUBLIC' AND s.table_owner = 'SYS' AND s.db_link IS NULL
              AND (s.synonym_name LIKE 'V$%' OR s.synonym_name LIKE 'ALL\_%' ESCAPE '\' OR s.synonym_name LIKE 'USER\_%' ESCAPE '\')
            ORDER BY s.synonym_name, c.column_id
            """);
        int? N(object? v) => v == null ? null : I(v);
        var relations = Group(rel.Select(r => ("PUBLIC", S(r[0]), "view", S(r[1]),
            OracleMetadata.TypeName(S(r[2]), r[3] as string, null, N(r[4]), N(r[5]), r[6] as string, N(r[7]), N(r[8])))));
        // SQL functions are SYS.STANDARD's subprograms: one overload per OVERLOAD, position 0 its result.
        var fn = await Rows(c, """
            SELECT a.object_name, NVL(a.overload, '0'), a.position, a.argument_name, a.data_type, a.in_out, a.defaulted
            FROM all_arguments a WHERE a.owner = 'SYS' AND a.package_name = 'STANDARD' AND a.data_level = 0
            ORDER BY a.object_name, TO_NUMBER(NVL(a.overload, '0')), a.position
            """);
        static bool Plain(string n) => n.Length > 1 && char.IsAsciiLetterUpper(n[0]) && n.All(ch => char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == '_')
                                       && !n.StartsWith("SYS_", StringComparison.Ordinal) && n is not ("NOT" or "AND" or "OR" or "XOR" or "LIKE" or "IN" or "IS");
        string[] niladic = ["CURRENT_DATE", "CURRENT_TIMESTAMP", "DBTIMEZONE", "LOCALTIMESTAMP", "SESSIONTIMEZONE", "SYSDATE", "SYSTIMESTAMP", "UID", "USER"];
        var functions = fn.Where(r => Plain(S(r[0]))).GroupBy(r => S(r[0])).Select(g => new CatalogFunction
        {
            Name = g.Key, Niladic = niladic.Contains(g.Key),
            Overloads = g.GroupBy(r => S(r[1])).Select(o => new CatalogOverload
            {
                Params = o.Where(r => I(r[2]) > 0).Select(r =>
                {
                    var text = $"{(r[3] is string n ? n + " " : "")}{S(r[4])}".Trim();
                    return S(r[6]) == "Y" ? $"[{text}]" : text;
                }).ToArray(),
                Returns = o.FirstOrDefault(r => I(r[2]) == 0) is { } ret ? S(ret[4]) : "",
            }).DistinctBy(o => string.Join(",", o.Params) + "→" + o.Returns).ToArray(),
        }).ToList();
        foreach (var n in niladic.Where(n => functions.All(f => f.Name != n)))
            functions.Add(new CatalogFunction { Name = n, Niladic = true, Overloads = [new CatalogOverload { Params = [] }] });
        Write(new CatalogFile { Engine = "oracle", Source = "Oracle " + version, UnqualifiedSchemas = ["PUBLIC"], Relations = relations, Functions = [.. functions] });
    }

    // ------------------------------------------------------------------------------------------ DuckDB

    /// <summary>
    /// One overload per list of parameter names (external review 2026-12-03 item 4): DuckDB lists one per type combination,
    /// so arg_max and its family had 92 each and signature help showed them all. A parameter keeps its type where every
    /// merged overload agrees, else shows its name alone; the result likewise, else none.
    /// </summary>
    internal static CatalogOverload[] MergeSameNames(CatalogOverload[] overloads)
    {
        static string NameOf(string param) => param.IndexOf(' ') is var sp and > 0 ? param[..sp] : param;
        return overloads.GroupBy(o => string.Join(",", o.Params.Select(NameOf)), StringComparer.Ordinal).Select(g =>
        {
            var first = g.First();
            if (g.Count() == 1) return first;
            return new CatalogOverload
            {
                Params = first.Params.Select((p, i) => g.All(o => o.Params[i] == p) ? p : NameOf(p)).ToArray(),
                Returns = g.All(o => o.Returns == first.Returns) ? first.Returns : "",
            };
        }).ToArray();
    }

    [IntegrationFact(Gate)]
    public async Task DuckDb()
    {
        await using var c = new DuckDBConnection("Data Source=:memory:");
        await c.OpenAsync();
        var version = S((await Rows(c, "SELECT version()"))[0][0]);
        var relations = new List<CatalogRelation>();
        async Task Describe(string schema, string name, string kind, string from)
        {
            try
            {
                var cols = await Rows(c, $"DESCRIBE SELECT * FROM {from}");
                relations.Add(new CatalogRelation { Schema = schema, Name = name, Kind = kind, Columns = cols.Select(r => new[] { S(r[0]), S(r[1]) }).ToArray() });
            }
            catch (DuckDBException) { /* takes arguments: not listed */ }
        }
        foreach (var r in await Rows(c, "SELECT DISTINCT function_name FROM duckdb_functions() WHERE function_type = 'table' AND function_name LIKE 'duckdb\\_%' ESCAPE '\\' ORDER BY 1"))
            await Describe("main", S(r[0]), "function", Ident(S(r[0])) + "()");
        foreach (var r in await Rows(c, "SELECT schema_name, view_name FROM duckdb_views() WHERE internal AND schema_name IN ('information_schema', 'pg_catalog') ORDER BY 1, 2"))
            await Describe(S(r[0]), S(r[1]), "view", $"{Ident(S(r[0]))}.{Ident(S(r[1]))}");
        var fn = await Rows(c, """
            SELECT function_name, function_type, parameters, parameter_types, return_type, description, varargs
            FROM duckdb_functions()
            WHERE internal AND function_type IN ('scalar', 'aggregate', 'macro') AND regexp_full_match(function_name, '[a-z][a-z0-9_]*')
            ORDER BY function_name
            """);
        static string[] List(object? v) => v is System.Collections.IEnumerable e and not string ? e.Cast<object?>().Select(S).ToArray() : [];
        var functions = fn.GroupBy(r => S(r[0])).Select(g => new CatalogFunction
        {
            Name = g.Key, Kind = S(g.First()[1]) == "aggregate" ? "aggregate" : "scalar",
            Description = g.Select(r => S(r[5])).FirstOrDefault(d => d.Length > 0),
            Overloads = g.Select(r =>
            {
                var names = List(r[2]);
                var types = List(r[3]);
                var ps = names.Select((n, i) => i < types.Length && types[i].Length > 0 && types[i] != "ANY" ? $"{n} {types[i]}" : n).ToList();
                if (r[6] is string va && va.Length > 0) ps.Add($"{va}…");
                return new CatalogOverload { Params = [.. ps], Returns = S(r[4]) };
            }).DistinctBy(o => string.Join(",", o.Params)).ToArray(),
        }).Select(f => f with { Overloads = MergeSameNames(f.Overloads) }).ToList();
        // Written without parentheses (review 2026-12-03 M12 d): duckdb_functions() lists current_date only, the others are
        // keywords of its grammar. Added the way the PostgreSQL catalog adds them, with the type the engine gives each.
        string[] niladic = ["current_date", "current_timestamp", "current_time", "localtime", "localtimestamp"];
        foreach (var n in niladic.Where(n => functions.All(f => f.Name != n)))
            functions.Add(new CatalogFunction { Name = n, Niladic = true, Overloads = [new CatalogOverload { Params = [], Returns = S((await Rows(c, $"SELECT typeof({n})"))[0][0]) }] });
        functions = functions.Select(f => niladic.Contains(f.Name) ? f with { Niladic = true } : f).ToList();
        Write(new CatalogFile { Engine = "duckdb", Source = "DuckDB " + version, Relations = [.. relations], Functions = [.. functions] });
    }

    // ------------------------------------------------------------------------------------------ SQLite

    [IntegrationFact(Gate)]
    public async Task Sqlite()
    {
        await using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync();
        var version = S((await Rows(c, "SELECT sqlite_version()"))[0][0]);
        var relations = new List<CatalogRelation>();
        async Task Columns(string schema, string name, string kind, string from)
        {
            try
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = $"SELECT * FROM {from} LIMIT 0";
                await using var r = await cmd.ExecuteReaderAsync();
                relations.Add(new CatalogRelation { Schema = schema, Name = name, Kind = kind, Columns = Enumerable.Range(0, r.FieldCount).Select(i => new[] { r.GetName(i), "" }).ToArray() });
            }
            catch (SqliteException) { /* not readable this way */ }
        }
        foreach (var t in new[] { "sqlite_schema", "sqlite_master" }) await Columns("main", t, "table", Ident(t));
        await Columns("temp", "sqlite_temp_schema", "table", Ident("sqlite_temp_schema"));
        // Pragma table-valued functions (pragma_table_info(…)): those that read a table get its name as the argument.
        foreach (var r in await Rows(c, "SELECT name FROM pragma_pragma_list ORDER BY name"))
        {
            var p = S(r[0]);
            var before = relations.Count;
            await Columns("main", "pragma_" + p, "function", $"{Ident("pragma_" + p)}()");
            if (relations.Count == before) await Columns("main", "pragma_" + p, "function", $"{Ident("pragma_" + p)}('sqlite_schema')");
            if (relations.Count > before && relations[^1].Columns.Length == 0) relations.RemoveAt(relations.Count - 1);
        }
        // Functions are SqliteCompletion.Builtins (hand-written, with sqlite.org's parameter names).
        Write(new CatalogFile { Engine = "sqlite", Source = "SQLite " + version, Relations = [.. relations], Functions = [] });
    }
}
