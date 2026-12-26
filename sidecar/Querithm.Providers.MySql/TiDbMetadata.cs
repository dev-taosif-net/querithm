namespace Querithm.Providers.MySql;

/// <summary>
/// TiDB's catalog (Phase D7): MySQL's, with a stamp query of its own. On TiDB 8.5.8 a correlated subquery over the
/// <c>information_schema.VIEWS</c> or <c>ENGINES</c> memory tables answers for the first outer row only and NULL for every
/// later one (measured: the fixture's second table read TRANSACTIONS = NULL), so MySQL's query marked every table but one as
/// non-transactional — grid edits refused — and missed view redefinitions. Here every per-table fact comes from a grouped
/// derived table joined once. TiDB has no stored routines, triggers or events, and every table is transactional (TiKV /
/// unistore), so no table is marked as unable to roll back; its own table facts (clustered key, AUTO_RANDOM bits) are part
/// of the marker.
/// </summary>
public sealed class TiDbMetadata : MySqlMetadata
{
    internal const string TiDbStampQuery = """
        SELECT t.TABLE_NAME, t.TABLE_TYPE, SHA2(CONCAT_WS('#', IFNULL(c.cols, ''), IFNULL(s.ix, ''), IFNULL(k.fks, ''), IFNULL(v.VIEW_DEFINITION, ''),
          IFNULL(t.ENGINE, ''), CASE WHEN t.TABLE_TYPE <> 'VIEW' THEN IFNULL(t.TABLE_COMMENT, '') END, IFNULL(t.TIDB_PK_TYPE, ''),
          IFNULL(t.TIDB_ROW_ID_SHARDING_INFO, '')), 256) AS marker, NULL AS parent, NULL AS rtype, NULL AS no_rollback, NULL AS ext_engine
        FROM information_schema.TABLES t
        LEFT JOIN (SELECT TABLE_NAME, GROUP_CONCAT(CONCAT_WS('|', COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, IFNULL(COLUMN_DEFAULT, '~'), EXTRA, IFNULL(GENERATION_EXPRESSION, ''), COLUMN_COMMENT)
                     ORDER BY ORDINAL_POSITION SEPARATOR '\n') AS cols
                   FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() GROUP BY TABLE_NAME) c ON c.TABLE_NAME = t.TABLE_NAME
        LEFT JOIN (SELECT TABLE_NAME, GROUP_CONCAT(CONCAT_WS('|', INDEX_NAME, NON_UNIQUE, SEQ_IN_INDEX, IFNULL(COLUMN_NAME, '~'), IFNULL(Expression, ''))
                     ORDER BY INDEX_NAME, SEQ_IN_INDEX SEPARATOR '\n') AS ix
                   FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE() GROUP BY TABLE_NAME) s ON s.TABLE_NAME = t.TABLE_NAME
        LEFT JOIN (SELECT TABLE_NAME, GROUP_CONCAT(CONCAT_WS('|', CONSTRAINT_NAME, COLUMN_NAME, REFERENCED_TABLE_SCHEMA, REFERENCED_TABLE_NAME, REFERENCED_COLUMN_NAME)
                     ORDER BY CONSTRAINT_NAME, ORDINAL_POSITION SEPARATOR '\n') AS fks
                   FROM information_schema.KEY_COLUMN_USAGE WHERE TABLE_SCHEMA = DATABASE() AND REFERENCED_TABLE_NAME IS NOT NULL GROUP BY TABLE_NAME) k
          ON k.TABLE_NAME = t.TABLE_NAME
        LEFT JOIN (SELECT TABLE_NAME, VIEW_DEFINITION FROM information_schema.VIEWS WHERE TABLE_SCHEMA = DATABASE()) v ON v.TABLE_NAME = t.TABLE_NAME
        WHERE t.TABLE_SCHEMA = DATABASE()
        """;

    protected override string StampSql => TiDbStampQuery;

    /// <summary>Counted in grouped derived tables, as in <see cref="TiDbStampQuery"/>. One statement of TiDB sees one version of the schema.</summary>
    protected override string LastLookSql(Func<string, string> named) => $"""
        SELECT t.TABLE_NAME, 'rel', CASE WHEN t.TABLE_TYPE <> 'VIEW' THEN t.TABLE_COMMENT END, IFNULL(s.n, 0), IFNULL(k.n, 0)
        FROM information_schema.TABLES t
        LEFT JOIN (SELECT TABLE_NAME, COUNT(*) AS n FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = DATABASE(){named("TABLE_NAME")} GROUP BY TABLE_NAME) s ON s.TABLE_NAME = t.TABLE_NAME
        LEFT JOIN (SELECT TABLE_NAME, COUNT(*) AS n FROM information_schema.KEY_COLUMN_USAGE
                   WHERE TABLE_SCHEMA = DATABASE() AND REFERENCED_TABLE_NAME IS NOT NULL{named("TABLE_NAME")} GROUP BY TABLE_NAME) k ON k.TABLE_NAME = t.TABLE_NAME
        WHERE t.TABLE_SCHEMA = DATABASE(){named("t.TABLE_NAME")}
        """;

    /// <summary>
    /// Each table and view id the stamp reads saw, with its schema and name, so the detail reads can name the tables they
    /// want (<see cref="NamesOf"/>). Ids are stable hashes of (schema, kind, name), so an entry never goes stale; the map is
    /// cleared past <see cref="MaxNames"/> (a later detail read of an id no longer in it reads the whole database).
    /// </summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<long, (string Schema, string Name)> _names = new();

    internal const int MaxNames = 200_000;

    public override async Task<IReadOnlyList<Contract.Providers.ObjectStamp>> GetStampsAsync(System.Data.Common.DbConnection connection, CancellationToken ct)
    {
        var stamps = await base.GetStampsAsync(connection, ct).ConfigureAwait(false);
        // Re-reading a database overwrites its own keys, so only many databases grow the map past the cap.
        if (_names.Count > MaxNames) _names.Clear();
        foreach (var s in stamps)
            if (s.Kind is Contract.ObjectKind.Table or Contract.ObjectKind.View) _names[s.Id] = (s.Schema, s.Name);
        return stamps;
    }

    /// <summary>
    /// Measured on 8.5.8 with 750 objects: COLUMNS for the whole database ~1 s, for 10 named tables ~20 ms (#10.tidb, §14).
    /// Every wanted id must be a known table or view of this schema; otherwise the whole database is read, as MySQL does.
    /// </summary>
    protected override IReadOnlyCollection<string>? NamesOf(string schema, IReadOnlyList<long> objectIds)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in objectIds)
        {
            if (!_names.TryGetValue(id, out var n) || !string.Equals(n.Schema, schema, StringComparison.Ordinal)) return null;
            names.Add(n.Name);
        }
        return names;
    }
}
