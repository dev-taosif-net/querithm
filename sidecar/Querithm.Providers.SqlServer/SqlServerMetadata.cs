using System.Data.Common;
using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.TSql;

namespace Querithm.Providers.SqlServer;

/// <summary>Catalog-view metadata for SQL Server (§8 Metadata queries).</summary>
public sealed class SqlServerMetadata : IMetadataProvider
{
    /// <summary>
    /// How long a catalog read waits for a lock (completion audit 2026-11-25, M25). Another session's open transaction with
    /// DDL holds schema locks on what it changed; without a limit the read waited until the refresh's 5-minute budget ran
    /// out, and the snapshot stayed "refreshing" all that time. With it the read fails in seconds with a clear reason, and
    /// the client's retry (5 s doubling to 60 s) reads it again once the transaction ends.
    /// </summary>
    internal const int CatalogLockTimeoutMs = 10_000;

    /// <summary>What the snapshot shows when a catalog read hit <see cref="CatalogLockTimeoutMs"/>.</summary>
    internal const string CatalogLockedMessage =
        "The schema could not be read: another session holds a lock on it (a transaction with uncommitted schema changes). It is read again when the lock is released.";

    /// <summary>
    /// Runs <paramref name="read"/> under <see cref="CatalogLockTimeoutMs"/>, then puts the connection's lock timeout back
    /// (-1: wait for ever, the server default) — the connection goes back to the pool, and a user's query on it must not
    /// inherit a metadata limit. When the reset itself fails, the connection is closed, so the pool discards it.
    /// </summary>
    static async Task<T> UnderLockTimeoutAsync<T>(DbConnection c, Func<Task<T>> read, CancellationToken ct)
    {
        try
        {
            // Inside the try: a SET the server applied before a cancel or its timeout landed is still reset below.
            await SetLockTimeoutAsync(c, CatalogLockTimeoutMs, ct).ConfigureAwait(false);
            return await ThrowingErrorsAsync(c, read).ConfigureAwait(false);
        }
        catch (Exception e) when (IsLockTimeout(e)) { throw new InvalidOperationException(CatalogLockedMessage, e); }
        finally
        {
            try
            {
                // Its own short limit: the read's token may be the one that was cancelled.
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await SetLockTimeoutAsync(c, -1, limit.Token).ConfigureAwait(false);
            }
            catch (Exception) when (c.State != System.Data.ConnectionState.Closed)
            {
                try { await c.CloseAsync().ConfigureAwait(false); } catch { /* already broken: the pool discards it either way */ }
            }
            catch { /* closed already */ }
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> with the server's errors thrown. Every pool connection reports user errors (severity up
    /// to 16) as info messages, which query tabs show in Messages; a catalog read that way ended its reader early and
    /// returned what it had — no rows at all for a lock timeout (1222) or a missing permission — so a full refresh stored an
    /// empty snapshot and an incremental one dropped every object (found by the M25 integration test, Phase 1 item 7).
    /// The connection's setting is put back afterwards: it goes back to the pool.
    /// </summary>
    internal static async Task<T> ThrowingErrorsAsync<T>(DbConnection c, Func<Task<T>> read)
    {
        var sql = c as Microsoft.Data.SqlClient.SqlConnection;
        var asMessages = sql?.FireInfoMessageEventOnUserErrors ?? false;
        if (sql != null) sql.FireInfoMessageEventOnUserErrors = false;
        try { return await read().ConfigureAwait(false); }
        finally { if (sql != null) sql.FireInfoMessageEventOnUserErrors = asMessages; }
    }

    static async Task SetLockTimeoutAsync(DbConnection c, int ms, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SET LOCK_TIMEOUT " + ms.ToString(System.Globalization.CultureInfo.InvariantCulture);
        cmd.CommandTimeout = 5;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Error 1222: "Lock request time out period exceeded."</summary>
    internal static bool IsLockTimeout(Exception e) => e is Microsoft.Data.SqlClient.SqlException { Number: 1222 };

    public Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection c, CancellationToken ct) => UnderLockTimeoutAsync(c, () => ReadStampsAsync(c, ct), ct);

    async Task<IReadOnlyList<ObjectStamp>> ReadStampsAsync(DbConnection c, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        // DML triggers (TR, CLR TA) are schema-scoped objects with a parent table or view; database DDL triggers are not
        // in sys.objects and stay out of the snapshot.
        // Phase 1 item 7: a description (MS_Description on the object or one of its columns) is an extended property,
        // which moves no modify_date: its checksum is mixed into the marker's high bits, so adding or changing one reads
        // the object again.
        cmd.CommandText = $"""
            SELECT o.object_id, s.name, o.name, RTRIM(o.type),
                   DATEDIFF_BIG(MILLISECOND, '19700101', o.modify_date) ^ (CAST(ISNULL(ep.cs, 0) AS bigint) * CAST(4294967296 AS bigint)),
                   rt.name, NULLIF(o.parent_object_id, 0)
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.parameters rp ON rp.object_id = o.object_id AND rp.parameter_id = 0 AND o.type IN ('FN','FS')
            LEFT JOIN sys.types rt ON rt.user_type_id = rp.user_type_id
            LEFT JOIN ({DescriptionChecksums}) ep ON ep.major_id = o.object_id
            WHERE o.is_ms_shipped = 0 AND o.type IN ('U','V','P','PC','X','FN','FS','IF','TF','FT','SO','SN','TR','TA')
            UNION ALL
            SELECT tt.type_table_object_id, s.name, tt.name, 'TT', DATEDIFF_BIG(MILLISECOND, '19700101', o.modify_date), NULL, NULL
            FROM sys.table_types tt
            JOIN sys.schemas s ON s.schema_id = tt.schema_id
            JOIN sys.objects o ON o.object_id = tt.type_table_object_id
            WHERE tt.is_user_defined = 1
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<ObjectStamp>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = r.GetString(3) switch
            {
                "U" => ObjectKind.Table, "V" => ObjectKind.View, "P" or "PC" or "X" => ObjectKind.Proc, "FN" or "FS" => ObjectKind.Func,
                "IF" or "TF" or "FT" => ObjectKind.Tvf, "SO" => ObjectKind.Sequence, "SN" => ObjectKind.Synonym, "TR" or "TA" => ObjectKind.Trigger, _ => ObjectKind.Type,
            };
            list.Add(new ObjectStamp(r.GetInt32(0), r.GetString(1), r.GetString(2), kind, r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetInt32(6)));
        }
        return list;
    }

    /// <summary>
    /// Completion audit M6: the login's default schema in this database (<c>SCHEMA_NAME()</c>); the server then tries dbo.
    /// Null for a login without one (a Windows group login before SQL Server 2012 can have none).
    /// </summary>
    public Task<string[]?> SearchPathAsync(DbConnection c, CancellationToken ct) => ThrowingErrorsAsync(c, async () =>
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT SCHEMA_NAME()";
        cmd.CommandTimeout = 10;
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string s && s.Length > 0 ? new[] { s } : null;
    });

    /// <summary>The extended property SQL Server Management Studio and most tools keep a description in.</summary>
    internal const string DescriptionProperty = "MS_Description";

    /// <summary>One checksum per object over its own and its columns' descriptions (class 1: an object or a column).</summary>
    const string DescriptionChecksums = $"""
        SELECT major_id, CHECKSUM_AGG(CHECKSUM(minor_id, CAST(value AS nvarchar(4000)))) AS cs
        FROM sys.extended_properties WHERE class = 1 AND name = N'{DescriptionProperty}' GROUP BY major_id
        """;

    public Task<MetadataBundle> GetDetailsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) =>
        UnderLockTimeoutAsync(c, () => ReadDetailsAsync(c, objectIds, ct), ct);

    async Task<MetadataBundle> ReadDetailsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var columns = new List<ColumnRow>();
        var parms = new List<ParamRow>();
        var indexes = new List<IndexRow>();
        var fks = new List<FkRow>();
        var comments = new List<ObjectNote>();
        var columnComments = new Dictionary<(long, int), string>();
        var defaults = new Dictionary<long, IReadOnlyDictionary<string, string>>();
        foreach (var chunk in objectIds.Chunk(500))
        {
            var paramsBefore = parms.Count;
            // Object ids are integers from the catalog, so the IN list is built from numbers only — culture-invariant, as
            // below: the current culture's negative sign can be U+2212 (G#10).
            var ids = string.Join(",", chunk.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            await using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT c.object_id, c.column_id, c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, c.is_computed,
                           dc.definition, t.is_user_defined, bt.name
                    FROM sys.columns c
                    JOIN sys.types t ON t.user_type_id = c.user_type_id
                    LEFT JOIN sys.types bt ON bt.user_type_id = t.system_type_id AND t.is_user_defined = 1
                    LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
                    WHERE c.object_id IN ({ids})
                    ORDER BY c.object_id, c.column_id
                    """;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    var type = r.GetString(3);
                    int maxLen = r.GetInt16(4), precision = r.GetByte(5), scale = r.GetByte(6);
                    columns.Add(new ColumnRow(r.GetInt32(0), r.GetInt32(1), r.GetString(2), TypeDisplay(type, maxLen, precision, scale),
                        maxLen, precision, scale, r.GetBoolean(7), r.GetBoolean(8), r.GetBoolean(9), r.IsDBNull(10) ? null : r.GetString(10)));
                }
            }
            await using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT p.object_id, p.parameter_id, p.name, t.name, p.max_length, p.precision, p.scale, p.is_output, p.has_default_value
                    FROM sys.parameters p JOIN sys.types t ON t.user_type_id = p.user_type_id
                    WHERE p.object_id IN ({ids}) AND p.parameter_id > 0
                    ORDER BY p.object_id, p.parameter_id
                    """;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    parms.Add(new ParamRow(r.GetInt32(0), r.GetInt32(1), r.GetString(2), TypeDisplay(r.GetString(3), r.GetInt16(4), r.GetByte(5), r.GetByte(6)),
                        r.GetInt16(4), r.GetBoolean(7), r.GetBoolean(8)));
            }
            await using (var cmd = c.CreateCommand())
            {
                // One row per key column, grouped here: the columns were joined with ',' and split again, so a column whose
                // name holds a comma (`[a,b]`) became two columns (completion audit, low item).
                cmd.CommandText = $"""
                    SELECT i.object_id, i.name, i.is_unique, i.is_primary_key, col.name,
                           -- Never a grid row key: filtered (WHERE …), disabled (enforces nothing) or hypothetical.
                           CAST(CASE WHEN i.has_filter = 1 OR i.is_disabled = 1 OR i.is_hypothetical = 1 THEN 1 ELSE 0 END AS bit),
                           i.index_id
                    FROM sys.indexes i
                    -- A partitioned rowstore index lists its partitioning column with key_ordinal 0 when it is not in the key
                    -- (Gemini review 2026-12-08); a columnstore index lists every column with key_ordinal 0, kept.
                    LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                         AND NOT (ic.key_ordinal = 0 AND ic.partition_ordinal > 0 AND i.type IN (1, 2))
                    LEFT JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
                    WHERE i.object_id IN ({ids}) AND i.name IS NOT NULL AND i.type > 0
                    ORDER BY i.object_id, i.index_id, ic.key_ordinal, ic.index_column_id
                    """;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var byIndex = new Dictionary<(int Obj, int Index), (string Name, bool Unique, bool Primary, bool NotAKey, List<string> Cols)>();
                var order = new List<(int, int)>();
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    var key = (r.GetInt32(0), r.GetInt32(6));
                    if (!byIndex.TryGetValue(key, out var ix))
                    {
                        byIndex[key] = ix = (r.GetString(1), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(5), []);
                        order.Add(key);
                    }
                    if (!r.IsDBNull(4)) ix.Cols.Add(r.GetString(4));
                }
                foreach (var key in order)
                {
                    var ix = byIndex[key];
                    indexes.Add(new IndexRow(key.Item1, ix.Name, ix.Unique, ix.Primary, [.. ix.Cols], NotAKey: ix.NotAKey));
                }
            }
            await using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT fk.name, fk.parent_object_id, fk.referenced_object_id, pc.name, rc.name, fk.object_id
                    FROM sys.foreign_keys fk
                    JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
                    JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
                    JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
                    WHERE fk.parent_object_id IN ({ids})
                    ORDER BY fk.object_id, fkc.constraint_column_id
                    """;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                // One FK per constraint object: a name is unique per schema only, and grouping by name gave one schema's FK
                // the other's columns as well (completion audit 2026-11-25, M20).
                var byObject = new Dictionary<int, (string Name, long P, long R, List<FkColumnPair> Cols)>();
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = r.GetInt32(5);
                    if (!byObject.TryGetValue(id, out var fk)) byObject[id] = fk = (r.GetString(0), r.GetInt32(1), r.GetInt32(2), []);
                    fk.Cols.Add(new FkColumnPair { Parent = r.GetString(3), Referenced = r.GetString(4) });
                }
                fks.AddRange(byObject.Values.Select(v => new FkRow(v.Name, v.P, v.R, v.Cols.ToArray())));
            }
            await using (var cmd = c.CreateCommand())
            {
                // Phase 1 item 7: descriptions. minor_id 0 is the object, else a column id. sql_variant: anything not text is
                // shown as its text, a value longer than the store keeps is cut there.
                cmd.CommandText = $"""
                    SELECT ep.major_id, ep.minor_id, CAST(ep.value AS nvarchar(4000))
                    FROM sys.extended_properties ep
                    WHERE ep.class = 1 AND ep.name = N'{DescriptionProperty}' AND ep.major_id IN ({ids})
                    """;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (r.IsDBNull(2)) continue;
                    if (r.GetInt32(1) == 0) comments.Add(new ObjectNote(r.GetInt32(0), r.GetString(2)));
                    else columnComments[(r.GetInt32(0), r.GetInt32(1))] = r.GetString(2);
                }
            }
            // Phase 1 item 7: parameter defaults, read from the header of each module that has parameters (the catalog
            // keeps none for T-SQL). NULL for an encrypted module: its defaults stay unknown.
            var withParams = parms.Skip(paramsBefore).Select(p => p.ObjectId).Distinct().ToArray();
            if (withParams.Length > 0)
            {
                await using var cmd = c.CreateCommand();
                // At most what ModuleParameterDefaults reads: a large module's body never crosses the wire for its header.
                cmd.CommandText = $"SELECT m.object_id, LEFT(m.definition, {ModuleParameterDefaults.MaxHeaderChars}) FROM sys.sql_modules m WHERE m.object_id IN ({string.Join(",", withParams.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)))})";
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var parser = TSqlParsing.NewParser(); // one for every module of this read
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    if (!r.IsDBNull(1) && ModuleParameterDefaults.Read(r.GetString(1), parser) is { Count: > 0 } d) defaults[r.GetInt32(0)] = d;
            }
        }
        if (columnComments.Count > 0)
            for (var i = 0; i < columns.Count; i++)
                if (columnComments.TryGetValue((columns[i].ObjectId, columns[i].Ordinal), out var cc)) columns[i] = columns[i] with { Comment = cc };
        if (defaults.Count > 0)
            for (var i = 0; i < parms.Count; i++)
                if (defaults.TryGetValue(parms[i].ObjectId, out var d) && d.TryGetValue(parms[i].Name, out var def))
                    parms[i] = parms[i] with { HasDefault = true, Default = def };
        return new MetadataBundle(columns, parms, indexes, fks, Comments: comments);
    }

    public static string TypeDisplay(string type, int maxLen, int precision, int scale)
    {
        var t = type.ToLowerInvariant();
        return t switch
        {
            "nvarchar" or "nchar" => $"{t}({(maxLen == -1 ? "max" : (maxLen / 2).ToString())})",
            "varchar" or "char" or "varbinary" or "binary" => $"{t}({(maxLen == -1 ? "max" : maxLen.ToString())})",
            "decimal" or "numeric" => $"{t}({precision},{scale})",
            "datetime2" or "time" or "datetimeoffset" => scale == 7 ? t : $"{t}({scale})",
            "float" => precision == 53 ? t : $"float({precision})",
            _ => t,
        };
    }

    static string ObjectNameSql(ObjectRef o) => $"{Quote(o.Schema)}.{Quote(o.Name)}";
    static string Quote(string s) => "[" + s.Replace("]", "]]") + "]";

    public Task<string?> GetDefinitionAsync(DbConnection c, ObjectRef obj, CancellationToken ct) => ThrowingErrorsAsync(c, () => ReadDefinitionAsync(c, obj, ct));

    async Task<string?> ReadDefinitionAsync(DbConnection c, ObjectRef obj, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        // By name, whatever id comes with it: an id outlives its name (sp_rename), and the renamed object's text must not pass
        // for this one's. Every object with a definition in the snapshot has a schema and a name OBJECT_ID finds.
        cmd.CommandText = "SELECT OBJECT_DEFINITION(OBJECT_ID(@name))";
        cmd.Parameters.Add(Param(cmd, "@name", ObjectNameSql(obj)));
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is string s ? s : null;
    }

    public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) =>
        ThrowingErrorsAsync(c, () => ReadDefinitionsAsync(c, objectIds, ct));

    async Task<IReadOnlyList<(long Id, string? Definition)>> ReadDefinitionsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var list = new List<(long, string?)>();
        foreach (var chunk in objectIds.Chunk(500))
        {
            await using var cmd = c.CreateCommand();
            // Ids are catalog integers; OBJECT_DEFINITION is NULL for an encrypted module.
            cmd.CommandText = $"SELECT o.object_id, OBJECT_DEFINITION(o.object_id) FROM sys.objects o WHERE o.object_id IN ({string.Join(",", chunk.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)))})";
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add((r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1)));
        }
        return list;
    }

    static DbParameter Param(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        return p;
    }

    public Task<Dependency[]> GetDependenciesAsync(DbConnection c, ObjectRef obj, CancellationToken ct) => ThrowingErrorsAsync(c, () => ReadDependenciesAsync(c, obj, ct));

    async Task<Dependency[]> ReadDependenciesAsync(DbConnection c, ObjectRef obj, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            DECLARE @oid int = COALESCE(@id, OBJECT_ID(@name));
            SELECT 'uses', COALESCE(rs.name, d.referenced_schema_name, 'dbo'), d.referenced_entity_name, RTRIM(ro.type), d.referenced_id, d.referenced_database_name
            FROM sys.sql_expression_dependencies d
            LEFT JOIN sys.objects ro ON ro.object_id = d.referenced_id
            LEFT JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
            WHERE d.referencing_id = @oid
            UNION
            SELECT 'usedBy', s.name, o.name, RTRIM(o.type), o.object_id, NULL
            FROM sys.sql_expression_dependencies d
            JOIN sys.objects o ON o.object_id = d.referencing_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE d.referenced_id = @oid
            """;
        // By name, as for definitions. A table type is the exception: OBJECT_ID does not find it, but finds a table of its name.
        cmd.Parameters.Add(Param(cmd, "@id", obj.Kind == ObjectKind.Type && obj.ObjectId is { } id ? (int)id : DBNull.Value));
        cmd.Parameters.Add(Param(cmd, "@name", ObjectNameSql(obj)));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<Dependency>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var kind = r.IsDBNull(3) ? ObjectKind.Table : r.GetString(3) switch
            {
                "V" => ObjectKind.View, "P" or "PC" or "X" => ObjectKind.Proc, "FN" or "FS" => ObjectKind.Func, "IF" or "TF" or "FT" => ObjectKind.Tvf,
                "SO" => ObjectKind.Sequence, "SN" => ObjectKind.Synonym, "TR" or "TA" => ObjectKind.Trigger, _ => ObjectKind.Table,
            };
            list.Add(new Dependency
            {
                Direction = r.GetString(0) == "uses" ? DependencyDirection.Uses : DependencyDirection.UsedBy,
                Object = new ObjectRef
                {
                    Schema = r.GetString(1), Name = r.GetString(2), Kind = kind, ObjectId = r.IsDBNull(4) ? null : r.GetInt32(4),
                    Database = r.IsDBNull(5) ? null : r.GetString(5),
                },
            });
        }
        return list.ToArray();
    }

    /// <summary>CREATE → CREATE OR ALTER (2016 SP1+) or ALTER, found on the token stream (§15 rule 6).</summary>
    public string ToEditableScript(string definition, Capabilities caps)
    {
        if (TSqlParsing.Lex(TSqlParsing.NewParser(), definition, out _) is not { } tokens) return definition; // too deep to lex: unchanged
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment) continue;
            if (t.TokenType != TSqlTokenType.Create) return definition; // already ALTER, or not a module
            // Already CREATE OR ALTER?
            var j = i + 1;
            while (j < tokens.Count && tokens[j].TokenType == TSqlTokenType.WhiteSpace) j++;
            if (j < tokens.Count && tokens[j].TokenType == TSqlTokenType.Or) return definition;
            var sb = new StringBuilder(definition.Length + 10);
            sb.Append(definition, 0, t.Offset);
            sb.Append(caps.CreateOrAlter ? "CREATE OR ALTER" : "ALTER");
            sb.Append(definition, t.Offset + t.Text.Length, definition.Length - t.Offset - t.Text.Length);
            return sb.ToString();
        }
        return definition;
    }

    /// <summary>sys.dm_db_partition_stats (committed counts; needs VIEW DATABASE STATE), else the approximate sys.partitions.</summary>
    /// <remarks>Errors thrown (<see cref="ThrowingErrorsAsync"/>): without VIEW DATABASE STATE the first read must fail to fall back.</remarks>
    public Task<RowCount[]> GetRowCountsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => ThrowingErrorsAsync(c, () => ReadRowCountsAsync(c, objectIds, ct));

    async Task<RowCount[]> ReadRowCountsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
    {
        var list = new List<RowCount>();
        var exact = true;
        foreach (var chunk in objectIds.Chunk(500))
        {
            var ids = string.Join(",", chunk.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            async Task Read(string sql, bool estimated)
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    list.Add(new RowCount { ObjectId = r.GetInt32(0), Rows = r.IsDBNull(1) ? null : r.GetInt64(1), Estimated = estimated });
            }
            if (exact)
            {
                try
                {
                    await Read($"SELECT object_id, SUM(row_count) FROM sys.dm_db_partition_stats WHERE index_id IN (0,1) AND object_id IN ({ids}) GROUP BY object_id", false);
                    continue;
                }
                catch (DbException) { exact = false; } // no VIEW DATABASE STATE
            }
            await Read($"SELECT object_id, SUM(CAST(rows AS bigint)) FROM sys.partitions WHERE index_id IN (0,1) AND object_id IN ({ids}) GROUP BY object_id", true);
        }
        return list.ToArray();
    }
}
