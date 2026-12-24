using System.Text.Json;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Store;

public sealed record SnapshotRow(SnapshotStatus Status, long? RefreshedAt, string? ServerVersion, string? Error, string[]? Notes = null, string[]? SearchPath = null,
    NameRules? NameRules = null);

/// <summary>obj/col/param/fk/idx tables (§8). Autocomplete and the explorer read only from here.</summary>
public sealed class MetadataStore(LocalStore store)
{
    public SnapshotRow? GetSnapshotRow(string profileId, string database)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("SELECT status, refreshed_at, server_version, error, notes, search_path, ansi_quotes, table_names_case_sensitive, only_full_group_by FROM schema_snapshot WHERE profile_id=$p AND database=$d", null,
            ("$p", profileId), ("$d", database));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var rules = r.Long(6) is { } aq && r.Long(7) is { } cs ? new NameRules { AnsiQuotes = aq != 0, TableNamesCaseSensitive = cs != 0, OnlyFullGroupBy = r.Long(8) is { } gb ? gb != 0 : null } : null;
        return new SnapshotRow(EnumText.Parse(r.Str(0), SnapshotStatus.Empty), r.Long(1), r.Str(2), r.Str(3), NotesOf(r.Str(4)), NotesOf(r.Str(5)), rules);
    }

    public void SetStatus(string profileId, string database, SnapshotStatus status, string? error = null, string? serverVersion = null, long? refreshedAt = null)
    {
        using var c = store.Open();
        c.Cmd("""
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error) VALUES ($p,$d,$t,$v,$s,$e)
            ON CONFLICT(profile_id, database) DO UPDATE SET status=$s, error=$e,
              refreshed_at=COALESCE($t, refreshed_at), server_version=COALESCE($v, server_version)
            """, null, ("$p", profileId), ("$d", database), ("$t", refreshedAt), ("$v", serverVersion), ("$s", EnumText.Of(status)), ("$e", error))
            .ExecuteNonQuery();
    }

    /// <summary>
    /// A refresh the last run of the sidecar left unfinished (the app closed, or the engine was restarted, while it ran):
    /// its 'refreshing' row belongs to nobody now, and while it stays no refresh starts for that database — neither on
    /// its own nor when asked. Such rows become stale (empty when nothing was ever read), so the next read refreshes them.
    /// </summary>
    public int ResetInterruptedRefreshes()
    {
        using var c = store.Open();
        return c.Cmd("UPDATE schema_snapshot SET status = CASE WHEN refreshed_at IS NULL THEN $empty ELSE $stale END WHERE status=$refreshing", null,
            ("$empty", EnumText.Of(SnapshotStatus.Empty)), ("$stale", EnumText.Of(SnapshotStatus.Stale)), ("$refreshing", EnumText.Of(SnapshotStatus.Refreshing))).ExecuteNonQuery();
    }

    static string[]? NotesOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize(json, StoreJsonContext.Default.StringArray) is { Length: > 0 } notes ? notes : null; }
        catch (JsonException) { return null; } // a damaged cell loses its notes, never the snapshot
    }

    /// <summary>An index's columns; a damaged or empty cell is none, never a failed snapshot (review 2026-12-03).</summary>
    static string[] ColumnsOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize(json, StoreJsonContext.Default.StringArray) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Current change markers (modify_date ticks / xmin) per object id.</summary>
    public Dictionary<long, long> GetMarkers(string profileId, string database)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("SELECT object_id, modify_date FROM obj WHERE profile_id=$p AND database=$d", null, ("$p", profileId), ("$d", database));
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<long, long>();
        // A cleared marker (the v13 migration) equals no real one, so its object is read again (0 could be a real hash).
        while (r.Read()) map[r.GetInt64(0)] = r.Long(1) ?? long.MinValue;
        return map;
    }

    /// <summary>Writes one refresh in one transaction (§8 step 4).</summary>
    /// <param name="notes">What the provider could not read this time (<see cref="IMetadataProvider.Notes"/>); replaces the last refresh's.</param>
    public void ApplyRefresh(string profileId, string database, bool full, IReadOnlyList<ObjectStamp> changed, IReadOnlyCollection<long> removed,
        MetadataBundle details, string serverVersion, IReadOnlyList<string>? notes = null, IReadOnlyList<string>? searchPath = null, NameRules? nameRules = null)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        (string, object?)[] Key() => [("$p", profileId), ("$d", database)];

        if (full)
        {
            foreach (var t in new[] { "obj", "col", "param", "fk", "idx", "definition_cache" })
                c.Cmd($"DELETE FROM {t} WHERE profile_id=$p AND database=$d", tx, Key()).ExecuteNonQuery();
        }
        else
        {
            var touched = changed.Select(s => s.Id).Concat(removed).ToArray();
            foreach (var chunk in touched.Chunk(500))
            {
                // The ids as one JSON parameter (G#10): joined into the SQL with the current culture, a negative id read
                // "−7" (U+2212) under sv-SE, fi-FI and others, and the statement failed.
                (string, object?)[] ps = [.. Key(), ("$ids", IdsJson(chunk))];
                foreach (var t in new[] { "col", "param", "idx", "definition_cache" })
                    c.Cmd($"DELETE FROM {t} WHERE profile_id=$p AND database=$d AND object_id IN (SELECT value FROM json_each($ids))", tx, ps).ExecuteNonQuery();
                c.Cmd("DELETE FROM fk WHERE profile_id=$p AND database=$d AND parent_object_id IN (SELECT value FROM json_each($ids))", tx, ps).ExecuteNonQuery();
                c.Cmd("DELETE FROM obj WHERE profile_id=$p AND database=$d AND object_id IN (SELECT value FROM json_each($ids))", tx, ps).ExecuteNonQuery();
            }
        }

        var detailNotes = (details.Notes ?? []).GroupBy(x => x.ObjectId).ToDictionary(g => g.Key, g => string.Join("; ", g.Select(x => x.Note)));
        var comments = (details.Comments ?? []).Where(x => !string.IsNullOrWhiteSpace(x.Note)).GroupBy(x => x.ObjectId).ToDictionary(g => g.Key, g => Bounded(g.First().Note)!);
        var members = (details.Members ?? []).GroupBy(x => x.ObjectId)
            .ToDictionary(g => g.Key, g => JsonSerializer.Serialize(g.OrderBy(x => x.Ordinal).Select(x => x.Text).ToArray(), StoreJsonContext.Default.StringArray));
        using (var cmd = c.Cmd("INSERT OR REPLACE INTO obj (profile_id, database, object_id, schema_name, name, kind, modify_date, return_type, parent_object_id, no_rollback_engine, note, spec_object_id, members, target_object_id, row_address, comment) VALUES ($p,$d,$id,$s,$n,$k,$m,$rt,$par,$nr,$note,$spec,$mem,$tgt,$ra,$cm)", tx))
        {
            var pId = Param(cmd, "$p", profileId); var pDb = Param(cmd, "$d", database);
            var id = Param(cmd, "$id"); var s = Param(cmd, "$s"); var n = Param(cmd, "$n"); var k = Param(cmd, "$k"); var m = Param(cmd, "$m"); var rt = Param(cmd, "$rt"); var par = Param(cmd, "$par"); var nr = Param(cmd, "$nr"); var note = Param(cmd, "$note");
            var spec = Param(cmd, "$spec"); var mem = Param(cmd, "$mem"); var tgt = Param(cmd, "$tgt"); var ra = Param(cmd, "$ra"); var cm = Param(cmd, "$cm");
            foreach (var o in changed)
            {
                cm.Value = comments.TryGetValue(o.Id, out var comment) ? comment : DBNull.Value;
                ra.Value = (object?)o.RowAddress ?? DBNull.Value;
                spec.Value = (object?)o.SpecObjectId ?? DBNull.Value;
                tgt.Value = (object?)o.TargetObjectId ?? DBNull.Value;
                mem.Value = members.TryGetValue(o.Id, out var json) ? json : DBNull.Value;
                id.Value = o.Id; s.Value = o.Schema; n.Value = o.Name; k.Value = EnumText.Of(o.Kind); m.Value = o.Marker; rt.Value = (object?)o.ReturnType ?? DBNull.Value;
                par.Value = (object?)o.ParentObjectId ?? DBNull.Value;
                nr.Value = (object?)o.NoRollbackEngine ?? DBNull.Value;
                note.Value = (object?)o.Note ?? (detailNotes.TryGetValue(o.Id, out var dn) ? dn : DBNull.Value as object);
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = c.Cmd("""
            INSERT OR REPLACE INTO col (profile_id, database, object_id, ordinal, name, type_name, max_len, precision, scale, nullable, is_identity, is_computed, default_expr, comment, key_role, key_position, key_descending)
            VALUES ($p,$d,$o,$ord,$n,$t,$ml,$pr,$sc,$nu,$id,$cp,$def,$cm,$kr,$kp,$kd)
            """, tx))
        {
            Param(cmd, "$p", profileId); Param(cmd, "$d", database);
            var o = Param(cmd, "$o"); var ord = Param(cmd, "$ord"); var n = Param(cmd, "$n"); var t = Param(cmd, "$t"); var ml = Param(cmd, "$ml");
            var pr = Param(cmd, "$pr"); var sc = Param(cmd, "$sc"); var nu = Param(cmd, "$nu"); var idn = Param(cmd, "$id"); var cp = Param(cmd, "$cp"); var def = Param(cmd, "$def");
            var cm = Param(cmd, "$cm"); var kr = Param(cmd, "$kr"); var kp = Param(cmd, "$kp"); var kd = Param(cmd, "$kd");
            foreach (var col in details.Columns)
            {
                kr.Value = col.KeyRole is { } role ? EnumText.Of(role) : DBNull.Value;
                kp.Value = Db(col.KeyPosition); kd.Value = col.KeyDescending is { } descending ? descending ? 1 : 0 : DBNull.Value;
                cm.Value = (object?)Bounded(col.Comment) ?? DBNull.Value;
                o.Value = col.ObjectId; ord.Value = col.Ordinal; n.Value = col.Name; t.Value = col.TypeName; ml.Value = Db(col.MaxLen);
                pr.Value = Db(col.Precision); sc.Value = Db(col.Scale); nu.Value = col.Nullable ? 1 : 0; idn.Value = col.Identity ? 1 : 0;
                cp.Value = col.Computed ? 1 : 0; def.Value = (object?)col.Default ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = c.Cmd("INSERT OR REPLACE INTO param (profile_id, database, object_id, ordinal, name, type_name, max_len, is_output, has_default, default_expr) VALUES ($p,$d,$o,$ord,$n,$t,$ml,$out,$def,$dx)", tx))
        {
            Param(cmd, "$p", profileId); Param(cmd, "$d", database);
            var o = Param(cmd, "$o"); var ord = Param(cmd, "$ord"); var n = Param(cmd, "$n"); var t = Param(cmd, "$t"); var ml = Param(cmd, "$ml"); var outp = Param(cmd, "$out"); var def = Param(cmd, "$def");
            var dx = Param(cmd, "$dx");
            foreach (var p in details.Params)
            {
                dx.Value = (object?)Bounded(p.Default) ?? DBNull.Value;
                o.Value = p.ObjectId; ord.Value = p.Ordinal; n.Value = p.Name; t.Value = p.TypeName; ml.Value = Db(p.MaxLen); outp.Value = p.Output ? 1 : 0; def.Value = p.HasDefault ? 1 : 0;
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = c.Cmd("INSERT OR REPLACE INTO idx (profile_id, database, object_id, name, is_unique, is_primary, columns_json, not_key, from_constraint) VALUES ($p,$d,$o,$n,$u,$pk,$cols,$nk,$fc)", tx))
        {
            Param(cmd, "$p", profileId); Param(cmd, "$d", database);
            var o = Param(cmd, "$o"); var n = Param(cmd, "$n"); var u = Param(cmd, "$u"); var pk = Param(cmd, "$pk"); var cols = Param(cmd, "$cols"); var nk = Param(cmd, "$nk"); var fc = Param(cmd, "$fc");
            foreach (var i in details.Indexes)
            {
                o.Value = i.ObjectId; n.Value = i.Name; u.Value = i.Unique ? 1 : 0; pk.Value = i.Primary ? 1 : 0; cols.Value = JsonSerializer.Serialize(i.Columns, StoreJsonContext.Default.StringArray); nk.Value = i.NotAKey ? 1 : 0; fc.Value = i.Constraint ? 1 : 0;
                cmd.ExecuteNonQuery();
            }
        }
        using (var cmd = c.Cmd("INSERT OR REPLACE INTO fk (profile_id, database, name, parent_object_id, referenced_object_id, columns_json) VALUES ($p,$d,$n,$par,$ref,$cols)", tx))
        {
            Param(cmd, "$p", profileId); Param(cmd, "$d", database);
            var n = Param(cmd, "$n"); var par = Param(cmd, "$par"); var rf = Param(cmd, "$ref"); var cols = Param(cmd, "$cols");
            foreach (var f in details.Fks)
            {
                n.Value = f.Name; par.Value = f.Parent; rf.Value = f.Referenced; cols.Value = JsonSerializer.Serialize(f.Columns, Json.Context.FkColumnPairArray);
                cmd.ExecuteNonQuery();
            }
        }
        c.Cmd("""
            INSERT INTO schema_snapshot (profile_id, database, refreshed_at, server_version, status, error, notes, search_path, ansi_quotes, table_names_case_sensitive, only_full_group_by)
            VALUES ($p,$d,$t,$v,'fresh',NULL,$n,$sp,$aq,$cs,$gb)
            ON CONFLICT(profile_id, database) DO UPDATE SET refreshed_at=$t, server_version=$v, status='fresh', error=NULL, notes=$n, search_path=$sp,
              ansi_quotes=$aq, table_names_case_sensitive=$cs, only_full_group_by=$gb
            """, tx, ("$p", profileId), ("$d", database), ("$t", Time.NowMs()), ("$v", serverVersion),
            ("$n", notes is { Count: > 0 } ? JsonSerializer.Serialize(notes.ToArray(), StoreJsonContext.Default.StringArray) : null),
            ("$sp", SearchPathJson(searchPath)),
            ("$aq", nameRules is null ? null : nameRules.AnsiQuotes ? 1L : 0L), ("$cs", nameRules is null ? null : nameRules.TableNamesCaseSensitive ? 1L : 0L),
            ("$gb", nameRules?.OnlyFullGroupBy is { } grouped ? grouped ? 1L : 0L : null)).ExecuteNonQuery();
        tx.Commit();
    }

    static object Db(int? v) => v.HasValue ? v.Value : DBNull.Value;

    /// <summary>At most 16 schema names of at most 128 characters each: the server's answer is untrusted (§13 rule 7).</summary>
    static string? SearchPathJson(IReadOnlyList<string>? path) =>
        BoundSearchPath(path) is { } kept ? JsonSerializer.Serialize(kept, StoreJsonContext.Default.StringArray) : null;

    /// <summary>The search path as stored (and sent with meta.updated): bounded as <see cref="SearchPathJson"/> says; null when empty.</summary>
    internal static string[]? BoundSearchPath(IReadOnlyList<string>? path)
    {
        var kept = path?.Where(s => !string.IsNullOrEmpty(s) && s.Length <= 128).Take(16).ToArray();
        return kept is { Length: > 0 } ? kept : null;
    }

    /// <summary>
    /// The longest description or parameter default kept (Phase 1 item 7). Descriptions are free text the server returns
    /// (untrusted, §13 rule 7) and every one crosses IPC with the snapshot: a long one is cut and ends with "…".
    /// </summary>
    public const int MaxCommentLength = 1000;

    /// <summary>The text trimmed and cut to <see cref="MaxCommentLength"/>, or null when there is none.</summary>
    internal static string? Bounded(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (text.Length <= MaxCommentLength) return text;
        var cut = MaxCommentLength - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--; // never half a surrogate pair
        return text[..cut] + "…";
    }

    static SqliteParameter Param(SqliteCommand cmd, string name, object? value = null)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
        return p;
    }

    /// <summary>Whole snapshot for tier 1 and the explorer (bench metric 9: ≤ 80 ms for the fixture).</summary>
    public SchemaSnapshot Load(string profileId, string database, long[]? onlyIds = null)
    {
        using var c = store.Open();
        var row = GetSnapshotRow(profileId, database);
        // The ids as one JSON parameter, culture-invariant (G#10): the empty list's old `IN (-1)` sentinel, written with the
        // current culture, read `IN (−1)` under sv-SE and failed every meta.objects call for no ids.
        var filter = onlyIds == null ? "" : " AND object_id IN (SELECT value FROM json_each($ids))";
        (string, object?)[] key = onlyIds == null ? [("$p", profileId), ("$d", database)] : [("$p", profileId), ("$d", database), ("$ids", IdsJson(onlyIds))];

        var one = new Texts();

        // Phase 1 item 7: every index rides with its table (completion's index-name slots, the hover); the primary key's
        // columns mark the key columns as before.
        var pkCols = new Dictionary<long, HashSet<string>>();
        var indexesOf = new Dictionary<long, List<IndexInfo>>();
        using (var cmd = c.Cmd($"SELECT object_id, name, is_unique, is_primary, columns_json, not_key, from_constraint FROM idx WHERE profile_id=$p AND database=$d{filter} ORDER BY object_id, is_primary DESC, name", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var oid = r.GetInt64(0);
                var cols = one.Of(ColumnsOf(r.Str(4)));
                var primary = r.Bool(3);
                if (primary) pkCols[oid] = new HashSet<string>(cols, StringComparer.OrdinalIgnoreCase);
                if (!indexesOf.TryGetValue(oid, out var list)) indexesOf[oid] = list = [];
                list.Add(new IndexInfo { Name = r.Str(1) ?? "", IsUnique = r.Bool(2), IsPrimary = primary, Columns = cols, NotAKey = r.Bool(5), Constraint = r.Bool(6) });
            }

        var columns = new Dictionary<long, List<SnapColumn>>();
        var same = new HashSet<SnapColumn>();
        var withRoles = new HashSet<long>();
        using (var cmd = c.Cmd($"SELECT object_id, name, type_name, nullable, is_identity, is_computed, default_expr, ordinal, comment, key_role, key_position, key_descending FROM col WHERE profile_id=$p AND database=$d{filter} ORDER BY object_id, ordinal", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var oid = r.GetInt64(0);
                if (!columns.TryGetValue(oid, out var list)) columns[oid] = list = [];
                var name = one.Of(r.GetString(1));
                // Cassandra (Phase D8): what the catalog says of each column decides, not its name. Two names there may differ only by
                // case. The partition key has the first ordinals, so an object's roles are known before its other columns come.
                KeyRole? role = EnumText.TryParse<KeyRole>(r.Str(9), out var known) ? known : null;
                if (role != null) withRoles.Add(oid);
                var column = new SnapColumn
                {
                    Name = name, Type = one.Of(r.Str(2) ?? ""), Nullable = r.Bool(3), Identity = r.Bool(4), Computed = r.Bool(5), Default = r.Str(6),
                    Pk = withRoles.Contains(oid) ? role is KeyRole.Partition or KeyRole.Clustering : pkCols.TryGetValue(oid, out var pks) && pks.Contains(name),
                    Ordinal = r.GetInt32(7), Comment = r.Str(8), KeyRole = role, KeyPosition = (int?)r.Long(10), KeyDescending = r.Long(11) is { } descending ? descending != 0 : null,
                };
                // Equal columns of many tables are one record (it never changes): ids, names and audit columns repeat.
                if (same.TryGetValue(column, out var kept)) column = kept;
                else same.Add(column);
                list.Add(column);
            }

        var parms = new Dictionary<long, List<SnapParam>>();
        using (var cmd = c.Cmd($"SELECT object_id, ordinal, name, type_name, is_output, has_default, default_expr FROM param WHERE profile_id=$p AND database=$d{filter} ORDER BY object_id, ordinal", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var oid = r.GetInt64(0);
                if (!parms.TryGetValue(oid, out var list)) parms[oid] = list = [];
                list.Add(new SnapParam { Ordinal = r.GetInt32(1), Name = one.Of(r.Str(2) ?? ""), Type = one.Of(r.Str(3) ?? ""), Output = r.Bool(4), HasDefault = r.Bool(5), Default = r.Str(6) });
            }

        var objects = new List<SnapObject>();
        using (var cmd = c.Cmd($"SELECT object_id, schema_name, name, kind, return_type, modify_date, parent_object_id, no_rollback_engine, note, spec_object_id, members, target_object_id, row_address, comment FROM obj WHERE profile_id=$p AND database=$d{filter} ORDER BY schema_name, name", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var oid = r.GetInt64(0);
                // A kind this build does not know (written by a newer one) is left out, never shown as some other kind.
                if (!EnumText.TryParse<ObjectKind>(r.Str(3), out var kind)) continue;
                objects.Add(new SnapObject
                {
                    Id = oid, Schema = one.Of(r.Str(1) ?? ""), Name = r.Str(2) ?? "", Kind = kind, ReturnType = r.Str(4),
                    ModifyDate = r.Long(5), ParentObjectId = r.Long(6),
                    NoRollbackEngine = r.Str(7), Note = r.Str(8), SpecObjectId = r.Long(9), Members = NotesOf(r.Str(10)), TargetObjectId = r.Long(11), RowAddress = r.Str(12),
                    Columns = columns.TryGetValue(oid, out var cl) ? cl.ToArray() : null,
                    Params = parms.TryGetValue(oid, out var pl) ? pl.ToArray() : null,
                    Comment = r.Str(13),
                    Indexes = indexesOf.TryGetValue(oid, out var il) ? il.ToArray() : null,
                });
            }

        var fks = new List<SnapFk>();
        if (onlyIds == null)
        {
            using var cmd = c.Cmd("SELECT name, parent_object_id, referenced_object_id, columns_json FROM fk WHERE profile_id=$p AND database=$d", null, key);
            using var r = cmd.ExecuteReader();
            while (r.Read()) fks.Add(ReadFk(r));
        }

        return new SchemaSnapshot
        {
            ProfileId = profileId,
            Database = database,
            Status = row?.Status ?? SnapshotStatus.Empty,
            RefreshedAt = row?.RefreshedAt,
            ServerVersion = row?.ServerVersion,
            Error = row?.Error,
            Notes = row?.Notes,
            SearchPath = row?.SearchPath,
            NameRules = row?.NameRules,
            Objects = objects.ToArray(),
            Fks = fks.ToArray(),
        };
    }

    /// <summary>Whether the snapshot holds more details (columns, parameters and indexes) than <paramref name="limit"/>; counts no further than that.</summary>
    public bool HasMoreDetailsThan(string profileId, string database, int limit)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("""
            SELECT (SELECT COUNT(*) FROM (SELECT 1 FROM col WHERE profile_id=$p AND database=$d LIMIT $n))
                 + (SELECT COUNT(*) FROM (SELECT 1 FROM param WHERE profile_id=$p AND database=$d LIMIT $n))
                 + (SELECT COUNT(*) FROM (SELECT 1 FROM idx WHERE profile_id=$p AND database=$d LIMIT $n))
            """, null, ("$p", profileId), ("$d", database), ("$n", (long)limit + 1));
        return Convert.ToInt64(cmd.ExecuteScalar()) > limit;
    }

    /// <summary>
    /// The snapshot by name (<see cref="SchemaSnapshot.NamesOnly"/>): each object without the details it has and how many it
    /// has (<see cref="SnapObject.DetailCount"/>), and every foreign key.
    /// </summary>
    public SchemaSnapshot LoadNames(string profileId, string database)
    {
        using var c = store.Open();
        var row = GetSnapshotRow(profileId, database);
        (string, object?)[] key = [("$p", profileId), ("$d", database)];
        // Columns win over parameters (a table function has both), and an object with indexes alone still has details.
        var details = new Dictionary<long, int>();
        foreach (var sql in new[]
        {
            "SELECT object_id, 0 FROM idx WHERE profile_id=$p AND database=$d GROUP BY object_id",
            "SELECT object_id, COUNT(*) FROM param WHERE profile_id=$p AND database=$d GROUP BY object_id",
            "SELECT object_id, COUNT(*) FROM col WHERE profile_id=$p AND database=$d GROUP BY object_id",
        })
        {
            using var cmd = c.Cmd(sql, null, key);
            using var r = cmd.ExecuteReader();
            while (r.Read()) details[r.GetInt64(0)] = r.GetInt32(1);
        }
        var one = new Texts();
        var objects = new List<SnapObject>();
        using (var cmd = c.Cmd("SELECT object_id, schema_name, name, kind, return_type, parent_object_id, note, spec_object_id, target_object_id, comment IS NOT NULL OR members IS NOT NULL FROM obj WHERE profile_id=$p AND database=$d ORDER BY schema_name, name", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                if (!EnumText.TryParse<ObjectKind>(r.Str(3), out var kind)) continue; // as Load
                var id = r.GetInt64(0);
                objects.Add(new SnapObject
                {
                    Id = id, Schema = one.Of(r.Str(1) ?? ""), Name = r.Str(2) ?? "", Kind = kind, ReturnType = r.Str(4), ParentObjectId = r.Long(5), Note = r.Str(6),
                    SpecObjectId = r.Long(7), TargetObjectId = r.Long(8), DetailCount = details.TryGetValue(id, out var n) ? n : r.Bool(9) ? 0 : null,
                });
            }
        var fks = new List<SnapFk>();
        using (var cmd = c.Cmd("SELECT name, parent_object_id, referenced_object_id, columns_json FROM fk WHERE profile_id=$p AND database=$d", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) fks.Add(ReadFk(r));
        return new SchemaSnapshot
        {
            ProfileId = profileId, Database = database, Status = row?.Status ?? SnapshotStatus.Empty, RefreshedAt = row?.RefreshedAt, ServerVersion = row?.ServerVersion,
            Error = row?.Error, Notes = row?.Notes, SearchPath = row?.SearchPath, NameRules = row?.NameRules, Objects = objects.ToArray(), Fks = fks.ToArray(), NamesOnly = true,
        };
    }

    /// <summary>
    /// One string for equal texts of a snapshot: a schema repeats its column names and types on every table, and each row read
    /// gave a string of its own (100,000 objects of 20 columns: half of the memory their snapshot kept).
    /// </summary>
    sealed class Texts
    {
        readonly Dictionary<string, string> _kept = new(StringComparer.Ordinal);

        public string Of(string text)
        {
            if (_kept.TryGetValue(text, out var kept)) return kept;
            _kept[text] = text;
            return text;
        }

        public string[] Of(string[] texts)
        {
            for (var i = 0; i < texts.Length; i++) texts[i] = Of(texts[i]);
            return texts;
        }
    }

    /// <summary>Object ids as a JSON array for <c>json_each</c>, whatever the current culture's negative sign (G#10).</summary>
    internal static string IdsJson(IEnumerable<long> ids) =>
        "[" + string.Join(",", ids.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]";

    /// <summary>The foreign keys declared on <paramref name="parentIds"/> (meta.foreignKeys), the ids passed as one JSON parameter.</summary>
    public SnapFk[] ForeignKeysOf(string profileId, string database, long[] parentIds)
    {
        if (parentIds.Length == 0) return [];
        using var c = store.Open();
        using var cmd = c.Cmd("""
            SELECT name, parent_object_id, referenced_object_id, columns_json FROM fk
            WHERE profile_id=$p AND database=$d AND parent_object_id IN (SELECT value FROM json_each($ids))
            """, null, ("$p", profileId), ("$d", database), ("$ids", IdsJson(parentIds)));
        using var r = cmd.ExecuteReader();
        var list = new List<SnapFk>();
        while (r.Read()) list.Add(ReadFk(r));
        return [.. list];
    }

    static SnapFk ReadFk(SqliteDataReader r) => new()
    {
        Name = r.GetString(0), Parent = r.GetInt64(1), Referenced = r.GetInt64(2),
        Columns = FkColumnsOf(r.Str(3)),
    };

    static FkColumnPair[] FkColumnsOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize(json, Json.Context.FkColumnPairArray) ?? []; }
        catch (JsonException) { return []; }
    }

    public ObjectDetails Details(string profileId, string database, long objectId)
    {
        var snap = Load(profileId, database, [objectId]);
        var obj = snap.Objects.FirstOrDefault();
        using var c = store.Open();
        (string, object?)[] key = [("$p", profileId), ("$d", database), ("$o", objectId)];
        // Load read the object's indexes already, in the same order (review 2026-12-03: a second query read them again).
        var indexes = obj?.Indexes ?? [];
        var fks = new List<SnapFk>();
        var refBy = new List<SnapFk>();
        using (var cmd = c.Cmd("SELECT name, parent_object_id, referenced_object_id, columns_json FROM fk WHERE profile_id=$p AND database=$d AND (parent_object_id=$o OR referenced_object_id=$o)", null, key))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                var fk = ReadFk(r);
                if (fk.Parent == objectId) fks.Add(fk); else refBy.Add(fk);
            }
        return new ObjectDetails
        {
            Columns = obj?.Columns ?? [], Params = obj?.Params ?? [], Indexes = indexes.ToArray(), ForeignKeys = fks.ToArray(), ReferencedBy = refBy.ToArray(),
        };
    }

    /// <summary>Prefix + substring search over obj_name (§10). Prefix hits rank first.</summary>
    public ObjectRef[] Search(string profileId, string database, string text, ObjectKind[]? kinds, int limit)
    {
        var needle = text.Trim().Trim('[', ']', '"');
        var dot = needle.LastIndexOf('.');
        string? schema = null;
        if (dot > 0) { schema = needle[..dot].Trim('[', ']', '"'); needle = needle[(dot + 1)..].Trim('[', ']', '"'); }
        var like = needle.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        var kindFilter = kinds is { Length: > 0 } ? $" AND kind IN ({string.Join(",", kinds.Select(k => $"'{EnumText.Of(k)}'"))})" : "";
        using var c = store.Open();
        using var cmd = c.Cmd($"""
            SELECT object_id, schema_name, name, kind, CASE WHEN name LIKE $prefix ESCAPE '\' THEN 0 ELSE 1 END AS rank
            FROM obj WHERE profile_id=$p AND database=$d AND name LIKE $sub ESCAPE '\'{kindFilter}
              AND ($schema IS NULL OR schema_name LIKE $schema)
            ORDER BY rank, length(name), name LIMIT $limit
            """, null, ("$p", profileId), ("$d", database), ("$prefix", like + "%"), ("$sub", "%" + like + "%"), ("$schema", schema),
            ("$limit", Math.Clamp(limit, 1, 1000)));
        using var r = cmd.ExecuteReader();
        var list = new List<ObjectRef>();
        while (r.Read())
        {
            if (!EnumText.TryParse<ObjectKind>(r.Str(3), out var kind)) continue; // a newer build's kind: never another one
            list.Add(new ObjectRef
            {
                ProfileId = profileId, Database = database, ObjectId = r.GetInt64(0), Schema = r.Str(1) ?? "", Name = r.Str(2) ?? "",
                Kind = kind,
            });
        }
        return list.ToArray();
    }

    /// <summary>
    /// Keeps a definition for an object of the snapshot that still has this name: an id the webview sends may be another
    /// object's by now (renamed away), or no object's, and its text must not be found under that id later.
    /// </summary>
    public void CacheDefinition(string profileId, string database, long objectId, string schema, string name, string definition)
    {
        using var c = store.Open();
        c.Cmd("""
            INSERT OR REPLACE INTO definition_cache (profile_id, database, object_id, definition, fetched_at)
            SELECT $p,$d,$o,$def,$t WHERE EXISTS (SELECT 1 FROM obj WHERE profile_id=$p AND database=$d AND object_id=$o AND schema_name=$s AND name=$n)
            """, null,
            ("$p", profileId), ("$d", database), ("$o", objectId), ("$def", definition), ("$t", Time.NowMs()), ("$s", schema), ("$n", name)).ExecuteNonQuery();
    }

    /// <summary>Views, routines and triggers of the snapshot whose definition is not cached yet.</summary>
    public long[] MissingDefinitionIds(string profileId, string database)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("""
            SELECT o.object_id FROM obj o
            LEFT JOIN definition_cache d ON d.profile_id = o.profile_id AND d.database = o.database AND d.object_id = o.object_id
            WHERE o.profile_id=$p AND o.database=$d AND o.kind IN ('view','proc','func','tvf','trigger','package','packageBody') AND d.object_id IS NULL
            """, null, ("$p", profileId), ("$d", database));
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list.ToArray();
    }

    /// <summary>Many definitions in one transaction; a null definition records "not available" (encrypted).</summary>
    public void CacheDefinitions(string profileId, string database, IEnumerable<(long Id, string? Definition)> definitions)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.Cmd("INSERT OR REPLACE INTO definition_cache (profile_id, database, object_id, definition, fetched_at) VALUES ($p,$d,$o,$def,$t)", tx);
        Param(cmd, "$p", profileId); Param(cmd, "$d", database); Param(cmd, "$t", Time.NowMs());
        var o = Param(cmd, "$o"); var def = Param(cmd, "$def");
        foreach (var (id, text) in definitions)
        {
            o.Value = id; def.Value = (object?)text ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>One object's cached definition, or null when it is not cached or not available.</summary>
    public string? Definition(string profileId, string database, long objectId)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("SELECT definition FROM definition_cache WHERE profile_id=$p AND database=$d AND object_id=$o", null,
            ("$p", profileId), ("$d", database), ("$o", objectId));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Cached definitions by object id (null: encrypted / not available).</summary>
    public Dictionary<long, string?> Definitions(string profileId, string database)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("SELECT object_id, definition FROM definition_cache WHERE profile_id=$p AND database=$d", null, ("$p", profileId), ("$d", database));
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<long, string?>();
        while (r.Read()) map[r.GetInt64(0)] = r.IsDBNull(1) ? null : r.GetString(1);
        return map;
    }

    /// <summary>
    /// The non-ASCII characters whose Unicode upper case is an ASCII letter (dotless ı is I, long ſ is S). .NET's
    /// <see cref="StringComparison.OrdinalIgnoreCase"/> does not fold them today (a test checks), but SQLite's lower()
    /// leaves them alone either way, so a definition holding one is never filtered out: the filter stays a superset.
    /// </summary>
    internal const string AsciiFoldingExceptions = "ıſ";

    /// <summary>
    /// M12: the cached definitions <paramref name="keep"/> accepts, plus every null one (encrypted / not available), read
    /// one row at a time so only those stay in memory. For a pure-ASCII <paramref name="needle"/> SQLite first skips the
    /// rows that cannot contain it ignoring case: its lower() folds ASCII only, which is exact for an ASCII needle once the
    /// <see cref="AsciiFoldingExceptions"/> are let through. A non-ASCII needle reads every row (SQLite would miss a
    /// non-ASCII case variant) and <paramref name="keep"/> decides alone. Same result as filtering <see cref="Definitions"/>.
    /// </summary>
    public Dictionary<long, string?> DefinitionsContaining(string profileId, string database, string needle, Func<string, bool> keep)
    {
        using var c = store.Open();
        using var cmd = needle.Length > 0 && System.Text.Ascii.IsValid(needle)
            ? c.Cmd("""
                SELECT object_id, definition FROM definition_cache
                WHERE profile_id=$p AND database=$d
                  AND (definition IS NULL OR instr(lower(definition), $n) > 0 OR instr(definition, $x0) > 0 OR instr(definition, $x1) > 0)
                """, null, ("$p", profileId), ("$d", database), ("$n", needle.ToLowerInvariant()),
                ("$x0", AsciiFoldingExceptions[..1]), ("$x1", AsciiFoldingExceptions[1..]))
            : c.Cmd("SELECT object_id, definition FROM definition_cache WHERE profile_id=$p AND database=$d", null, ("$p", profileId), ("$d", database));
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<long, string?>();
        while (r.Read())
        {
            if (r.IsDBNull(1)) { map[r.GetInt64(0)] = null; continue; }
            var def = r.GetString(1);
            if (keep(def)) map[r.GetInt64(0)] = def;
        }
        return map;
    }

    /// <summary>Drops everything recorded for (profile, database): a closed session's own view (Phase D0d).</summary>
    public void Forget(string profileId, string database)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        foreach (var t in new[] { "schema_snapshot", "obj", "col", "param", "fk", "idx", "definition_cache" })
            c.Cmd($"DELETE FROM {t} WHERE profile_id=$p AND database=$d", tx, ("$p", profileId), ("$d", database)).ExecuteNonQuery();
        tx.Commit();
        store.ReclaimFreePages(c);
    }

    /// <summary>Drops everything recorded for the profile in every database: its connection now reads another server.</summary>
    public void ForgetProfile(string profileId)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        foreach (var t in new[] { "schema_snapshot", "obj", "col", "param", "fk", "idx", "definition_cache" })
            c.Cmd($"DELETE FROM {t} WHERE profile_id=$p", tx, ("$p", profileId)).ExecuteNonQuery();
        tx.Commit();
        store.ReclaimFreePages(c);
    }

    public string[] KnownDatabases(string profileId)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("SELECT database FROM schema_snapshot WHERE profile_id=$p ORDER BY database", null, ("$p", profileId));
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list.ToArray();
    }
}
