using System.Data.Common;
using System.Globalization;
using System.Text;
using MySqlConnector;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;

namespace Querithm.Providers.MySql;

/// <summary>
/// Schema compare on TiDB (Phase D7): MySQL's model read and DDL, with what TiDB does its own way. Measured on 8.5.8:
/// <list type="bullet">
/// <item>CHECK constraints are in <c>TIDB_CHECK_CONSTRAINTS</c> (TABLE_CONSTRAINTS has neither them nor ENFORCED); a NOT ENFORCED
/// check shows only in SHOW CREATE TABLE. With <c>tidb_enable_check_constraint</c> off (the default) TiDB drops a CHECK when it
/// creates the table, so the model says so.</item>
/// <item>A primary key is CLUSTERED or NONCLUSTERED (TIDB_PK_TYPE). TiDB cannot drop a clustered key, and adds one to an
/// existing table only as NONCLUSTERED (8200): such a change is refused with the reason, and new tables say which.</item>
/// <item>AUTO_RANDOM is not in COLUMNS.EXTRA; TIDB_ROW_ID_SHARDING_INFO has it ("PK_AUTO_RANDOM_BITS=4, RANGE BITS=54"), and it
/// cannot be added, dropped or changed on a column (8216).</item>
/// <item>Table options compared: collation (utf8mb4_bin by default), SHARD_ROW_ID_BITS and placement policy; PRE_SPLIT_REGIONS is
/// a create-time option TiDB does not report.</item>
/// <item>Views: TiDB takes WITH CHECK OPTION but neither keeps nor enforces it (its views are not updatable), and VIEWS reports
/// CASCADED for every view: the model keeps none.</item>
/// <item>No routines, triggers or events (the MySQL reads find none).</item>
/// </list>
/// </summary>
public sealed class TiDbSchemaCompare : MySqlSchemaCompare
{
    protected override Engine ModelEngine => Engine.TiDb;
    protected override bool ChecksServerVersion => false; // TiDbProvider opens 8.5 and later only

    protected override string ChecksSql(bool maria) =>
        "SELECT TABLE_NAME, CONSTRAINT_NAME, CHECK_CLAUSE, 'YES' FROM information_schema.TIDB_CHECK_CONSTRAINTS WHERE CONSTRAINT_SCHEMA = DATABASE() ORDER BY 1, 2";

    protected override string ViewCheckOption(string reported) => "NONE";

    protected override bool ColumnCollationRelative => false;

    /// <summary>
    /// None: the driver's timeout cancel breaks a TiDB connection (§16 "TiDB cancel"), here possibly the tab's own; the
    /// compare's deadline stops the read through the provider instead (DriverToken).
    /// </summary>
    protected override int ModelReadTimeoutS => 0;

    /// <summary>The options written again from their tokens, never pasted: a model loaded from a file is not trusted text.</summary>
    protected override string? TableOptionsSql(string? options) => options == null ? null : ReadOptions(options) is var (c, s, p) ? OptionsText(c, s, p) : null;

    protected override string TableOptionsNote =>
        "table options other than collation, SHARD_ROW_ID_BITS and placement policy (PRE_SPLIT_REGIONS, AUTO_ID_CACHE, TTL) and column comments are not compared";

    protected override string ScriptNote =>
        "-- TiDB commits every DDL statement on its own and runs it as an online schema change (the table stays in use): this\n" +
        "-- script is not one transaction. If a step fails, the steps before it stay applied; read it first and keep a backup.\n" +
        "-- Adding an index or changing a column's type rewrites rows in the background: on a large table that step takes a while.\n";

    const string Clustered = "CLUSTERED", NonClustered = "NONCLUSTERED";

    protected override async Task<SchemaModel> CompleteAsync(DbConnection c, SchemaModel model, CancellationToken ct)
    {
        var info = new Dictionary<string, (string? PkType, string? Sharding, string? Policy, string? Collation)>(StringComparer.Ordinal);
        bool checksOn;
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT TABLE_NAME, TIDB_PK_TYPE, TIDB_ROW_ID_SHARDING_INFO, TIDB_PLACEMENT_POLICY_NAME, TABLE_COLLATION
                FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_TYPE = 'BASE TABLE';
                SELECT @@tidb_enable_check_constraint;
                """;
            cmd.CommandTimeout = ModelReadTimeoutS;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            string? S(int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) info[r.GetString(0)] = (S(1), S(2), S(3), S(4));
            await r.NextResultAsync(ct).ConfigureAwait(false);
            checksOn = await r.ReadAsync(ct).ConfigureAwait(false) && Convert.ToInt64(r.GetValue(0), CultureInfo.InvariantCulture) == 1;
        }
        var tables = new List<ModelTable>(model.Tables.Length);
        foreach (var t in model.Tables)
        {
            var table = t;
            if (info.TryGetValue(t.Name, out var x))
            {
                var (autoRandom, shardBits) = Sharding(x.Sharding);
                if (t.PrimaryKey is { } pk && x.PkType is Clustered or NonClustered)
                {
                    table = table with { PrimaryKey = pk with { Kind = x.PkType } };
                    // AUTO_RANDOM sits on the clustered key's one column.
                    if (autoRandom != null && pk.Columns is [var column])
                        table = table with { Columns = [.. table.Columns.Select(col => col.Name == column ? col with { Identity = autoRandom } : col)] };
                }
                table = table with { Options = OptionsText(x.Collation, shardBits, x.Policy) };
            }
            // NOT ENFORCED is only in SHOW CREATE TABLE.
            if (table.Checks.Length > 0)
            {
                CallerCancel.ThrowIfRequested(); // one SHOW CREATE per checked table
                var def = await MySqlMetadata.ShowCreateAsync(c, ObjectKind.Table, model.Database, t.Name, ct).ConfigureAwait(false);
                var notEnforced = def == null ? [] : NotEnforcedChecks(def);
                if (notEnforced.Count > 0)
                    table = table with { Checks = [.. table.Checks.Select(k => notEnforced.Contains(k.Name) ? k with { Expression = k.Expression + " NOT ENFORCED" } : k)] };
            }
            tables.Add(table);
        }
        var notCompared = model.NotCompared.ToList();
        if (!checksOn)
            notCompared.Add("CHECK constraints are off on this server (tidb_enable_check_constraint = OFF): TiDB drops a CHECK when it creates or alters a table, so a script's checks are not kept here");
        return model with { Tables = [.. tables], NotCompared = [.. notCompared] };
    }

    /// <summary>
    /// TIDB_ROW_ID_SHARDING_INFO (a server-reported descriptor, not SQL): "PK_AUTO_RANDOM_BITS=4, RANGE BITS=54" →
    /// ("auto_random(4, 54)", 0); "SHARD_BITS=4" → (null, 4); "NOT_SHARDED…" or null → (null, 0).
    /// </summary>
    internal static (string? AutoRandom, int ShardBits) Sharding(string? info)
    {
        if (string.IsNullOrEmpty(info)) return (null, 0);
        int? shard = null, bits = null, range = null;
        foreach (var part in info.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0 || !int.TryParse(part[(eq + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)) continue;
            switch (part[..eq].Trim().ToUpperInvariant())
            {
                case "SHARD_BITS": shard = n; break;
                case "PK_AUTO_RANDOM_BITS": bits = n; break;
                case "RANGE BITS": range = n; break;
            }
        }
        var autoRandom = bits is { } b ? range is { } rg ? string.Create(CultureInfo.InvariantCulture, $"auto_random({b}, {rg})") : string.Create(CultureInfo.InvariantCulture, $"auto_random({b})") : null;
        return (autoRandom, shard ?? 0);
    }

    /// <summary>The compared table options as TiDB's CREATE / ALTER TABLE take them, in one order.</summary>
    internal static string? OptionsText(string? collation, int shardBits, string? policy)
    {
        var parts = new List<string>();
        if (IsName(collation)) parts.Add($"COLLATE={collation}");
        if (shardBits > 0) parts.Add(string.Create(CultureInfo.InvariantCulture, $"SHARD_ROW_ID_BITS={shardBits}"));
        if (!string.IsNullOrEmpty(policy)) parts.Add($"PLACEMENT POLICY={MySqlTokenizer.Quote(policy)}");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    /// <summary>A collation name as the server reports one (letters, digits, '_'); text from a model file that is not one is dropped.</summary>
    static bool IsName(string? s) => !string.IsNullOrEmpty(s) && s.Length <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>Reads <see cref="OptionsText"/> back, on tokens.</summary>
    internal static (string? Collation, int ShardBits, string? Policy) ReadOptions(string? options)
    {
        string? collation = null, policy = null;
        var shard = 0;
        if (options == null) return (null, 0, null);
        var code = MySqlTokenizer.Tokenize(options).Where(t => !t.IsTrivia).ToList();
        for (var i = 0; i + 2 < code.Count; i++)
        {
            if (code[i].Is("COLLATE") && code[i + 1].Text == "=") collation = MySqlTokenizer.Unquote(code[i + 2]);
            else if (code[i].Is("SHARD_ROW_ID_BITS") && code[i + 1].Text == "=")
                shard = int.TryParse(code[i + 2].Text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            else if (code[i].Is("PLACEMENT") && i + 3 < code.Count && code[i + 1].Is("POLICY") && code[i + 2].Text == "=") policy = MySqlTokenizer.Unquote(code[i + 3]);
        }
        return (collation, shard, policy);
    }

    /// <summary>Names of the checks SHOW CREATE TABLE marks <c>/*!80016 NOT ENFORCED */</c>: CONSTRAINT name CHECK (…) NOT ENFORCED, on tokens.</summary>
    internal static HashSet<string> NotEnforcedChecks(string createTable)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var code = MySqlTokenizer.Tokenize(createTable, MySqlLexMode.Default with { TiDb = true }).Where(t => !t.IsTrivia).ToList();
        for (var i = 0; i + 3 < code.Count; i++)
        {
            if (!code[i].Is("CONSTRAINT") || !code[i + 2].Is("CHECK") || code[i + 3].Text != "(") continue;
            var depth = 0;
            var j = i + 3;
            for (; j < code.Count; j++)
            {
                if (code[j].Text == "(") depth++;
                else if (code[j].Text == ")" && --depth == 0) break;
            }
            if (j + 2 < code.Count && code[j + 1].Is("NOT") && code[j + 2].Is("ENFORCED")) names.Add(MySqlTokenizer.Unquote(code[i + 1]));
            i = j;
        }
        return names;
    }

    public override string? AlterColumnRefusal(ModelColumn from, ModelColumn to) =>
        from.Identity != to.Identity && (IsAutoRandom(from) || IsAutoRandom(to))
            ? $"TiDB cannot add, drop or change AUTO_RANDOM on an existing column ({to.Name}: {from.Identity ?? "none"} → {to.Identity ?? "none"}, error 8216); create the table anew and copy its rows to change it"
            : null;

    static bool IsAutoRandom(ModelColumn c) => c.Identity?.StartsWith("auto_random", StringComparison.Ordinal) == true;

    public override string? KeyChangeRefusal(ModelKey? from, ModelKey? to)
    {
        if (from?.Kind == Clustered)
            return $"TiDB cannot drop a clustered primary key (error 8200), so the primary key stays ({string.Join(", ", from.Columns)}) {Clustered}; create the table anew and copy its rows to change it";
        if (to?.Kind == Clustered)
            return $"TiDB adds a primary key to an existing table only as {NonClustered} (error 8200), so ({string.Join(", ", to.Columns)}) {Clustered} is not added; create the table anew and copy its rows to change it";
        return null;
    }

    /// <summary>
    /// TiDB's options as <see cref="OptionsText"/> writes them, and only so: read back and written again they are the same
    /// text (a collation name, SHARD_ROW_ID_BITS 1–15, a quoted placement policy), so nothing else reaches a script.
    /// </summary>
    public override string? TableOptionsRefusal(string options)
    {
        var (collation, shard, policy) = ReadOptions(options);
        if (shard is < 0 or > 15) return "SHARD_ROW_ID_BITS is not 0–15";
        return OptionsText(collation, shard, policy) == options ? null : "not TiDB's form: COLLATE=name SHARD_ROW_ID_BITS=n PLACEMENT POLICY=`name`";
    }

    public override string? AlterTableOptions(ModelTable target, ModelTable source)
    {
        var (fromCollation, fromShard, fromPolicy) = ReadOptions(target.Options);
        var (toCollation, toShard, toPolicy) = ReadOptions(source.Options);
        var parts = new List<string>();
        if (IsName(toCollation) && !string.Equals(fromCollation, toCollation, StringComparison.OrdinalIgnoreCase)) parts.Add($"COLLATE={toCollation}");
        if (fromShard != toShard) parts.Add(string.Create(CultureInfo.InvariantCulture, $"SHARD_ROW_ID_BITS={toShard}"));
        if (!string.Equals(fromPolicy, toPolicy, StringComparison.Ordinal)) parts.Add(toPolicy == null ? "PLACEMENT POLICY=DEFAULT" : $"PLACEMENT POLICY={MySqlTokenizer.Quote(toPolicy)}");
        if (parts.Count == 0) return null;
        // A changed table collation is the default for columns added later; existing columns change by their own MODIFY.
        return $"ALTER TABLE {MySqlTokenizer.Quote(target.Schema)}.{MySqlTokenizer.Quote(target.Name)} {string.Join(" ", parts)};";
    }
}

/// <summary>
/// Data compare on TiDB (Phase D7): MySQL's, except that TiDB's default collation (utf8mb4_bin) pads trailing spaces — 'a' and
/// 'a ' are one key there (measured: the second insert is a duplicate) — and the whole sync transaction is held in TiDB's
/// memory, so its header says what a too-large one does.
/// </summary>
public sealed class TiDbDataCompare : MySqlDataCompare, IDataCompareDialect
{
    public override bool PadsTrailingSpaces => true;
    protected override MySqlLexMode Reading => TiDbLanguageService.TiDbMode;

    /// <summary>
    /// The read's snapshot (a stale read as of now, TiDbTransactions) cannot see the table yet (1146: created in the same
    /// instant), or this server's clock is ahead of the cluster's (1105 "future time"): a new snapshot a moment later can.
    /// </summary>
    public bool SnapshotTooOld(Exception ex) => ex is MySqlException { Number: 1146 }
        || ex is MySqlException { Number: 1105 } m && m.Message.Contains("future time", StringComparison.Ordinal);

    /// <summary>
    /// TiDB refuses an explicit value for an AUTO_RANDOM key unless the session allows it (8216, measured): the sync allows it
    /// for its own transaction and switches it off again after the COMMIT, so the tab's later inserts behave as before.
    /// </summary>
    public override (string Begin, string Commit) SyncTransaction =>
        ("SET SESSION allow_auto_random_explicit_insert = ON;\nSTART TRANSACTION;", "COMMIT;\nSET SESSION allow_auto_random_explicit_insert = OFF;");

    public override string IsolationHint =>
        "Rows that change while the compare reads show up as differences: compare a quiet copy. Each side is read in one transaction, which TiDB reads from one snapshot.";

    public override string? SyncNote =>
        "TiDB keeps a transaction's changes in memory until COMMIT: a sync larger than its memory quota (tidb_mem_quota_query, 1 GB by default) stops with error 8175 and the transaction stays open, unchanged on the server — roll it back, then sync in parts (compare a key range at a time). Whenever the script stops before its end, also run SET SESSION allow_auto_random_explicit_insert = OFF (its last line did not run).";
}
