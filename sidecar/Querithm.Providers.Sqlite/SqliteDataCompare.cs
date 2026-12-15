using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// SQLite data compare (Phase D1). A declared type guarantees nothing (affinity, mixed storage classes), so every value is
/// <see cref="ValueKind.Dynamic"/>: read with its storage class (<see cref="StorageValue"/>), ordered under BINARY as SQLite
/// orders it (numbers, then text by bytes = code points, then blobs), and written back by the sync script as a literal of
/// that class. Each side's read is one transaction; inside it, before the SELECT, the key is proven (<see cref="ProveKeyAsync"/>):
/// unique by a constraint or by the rows themselves, never NULL, and not folded by a collation — else the compare is
/// refused before any difference is shown.
/// </summary>
public sealed class SqliteDataCompare : IDataCompareDialect
{
    static string Q(string name) => SqliteTokenizer.Quote(name);

    public ValueKind KindOf(string? columnType) => ValueKind.Dynamic;

    /// <summary>BINARY whatever the column's collation: the order the merge reproduces (a folding collation is refused for keys).</summary>
    public string OrderExpression(string columnExpr, ValueKind kind) => $"{columnExpr} COLLATE BINARY";

    public bool PadsTrailingSpaces => false;

    public string? QueryRefusal(string sql)
    {
        var tokens = Code(sql);
        if (tokens.Count == 0) return "The query is empty.";
        if (tokens.Any(t => t.IsP(";"))) return "A compared query must be exactly one statement.";
        if (!(tokens[0].Is("SELECT") || tokens[0].Is("WITH") || tokens[0].Is("VALUES") || tokens[0].IsP("(")))
            return "A compared query must be a SELECT (or VALUES).";
        // WITH … may lead an INSERT / UPDATE / DELETE in SQLite: only a reading statement is accepted (the derived table
        // the compare wraps it in would refuse it too).
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].IsP("(")) depth++;
            else if (tokens[i].IsP(")")) depth--;
            else if (depth == 0 && (tokens[i].Is("INSERT") || tokens[i].Is("UPDATE") || tokens[i].Is("DELETE")
                                    || (tokens[i].Is("REPLACE") && !(i + 1 < tokens.Count && tokens[i + 1].IsP("(")))))
                return "A compared query must only read: it cannot insert, update or delete.";
        }
        return null;
    }

    /// <summary>Trailing semicolons and comments trimmed; everything else stays (SQLite takes WITH and ORDER BY in a derived table).</summary>
    static List<SqliteToken> Code(string sql)
    {
        var tokens = SqliteTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        while (tokens.Count > 0 && tokens[^1].IsP(";")) tokens.RemoveAt(tokens.Count - 1);
        return tokens;
    }

    public (string Prefix, string Body) DerivedQuery(string sql)
    {
        var tokens = Code(sql);
        return tokens.Count == 0 ? ("", sql) : ("", sql[tokens[0].Offset..(tokens[^1].Offset + tokens[^1].Length)]);
    }

    public string IsolationHint =>
        "Each side is read in one SQLite transaction: its rows and its key proof come from one state of the file. Meanwhile another tab or program that writes to it waits up to its lock budget and then fails with \"database is locked\" (in WAL mode it writes, and its change is not seen).";

    /// <summary>Two tables of one file compare on the tab's one connection, in one snapshot.</summary>
    public bool ReadsBothSidesOnOneConnection => true;

    public (string On, string Off)? IdentityInsert(string table) => null;
    public string? InsertOverriding => null;
    /// <summary>A multi-row VALUES is a compound SELECT: at most 500 rows (SQLITE_MAX_COMPOUND_SELECT).</summary>
    public int InsertBatch => 500;
    public (string Begin, string Commit) SyncTransaction => ("BEGIN IMMEDIATE;", "COMMIT;");

    /// <summary>
    /// The class letter and the value's text: an integer as SQLite prints it, a real in its shortest round-trip form (15
    /// significant digits when they read back as the same double, else 17), text as stored, a blob as 0x + hex.
    /// </summary>
    public string TaggedValueText(string expr) =>
        $"CASE typeof({expr}) WHEN 'integer' THEN 'i' || {expr} " +
        $"WHEN 'real' THEN 'r' || CASE WHEN CAST(printf('%!.15g', {expr}) AS REAL) = {expr} THEN printf('%!.15g', {expr}) ELSE printf('%!.17g', {expr}) END " +
        $"WHEN 'text' THEN 't' || {expr} WHEN 'blob' THEN 'b0x' || hex({expr}) END";

    public async Task<bool> BeginSnapshotAsync(DbConnection connection, CancellationToken ct)
    {
        // A transaction the tab already has open is the snapshot: the read joins it and never ends it.
        if (connection is not SqliteConnection c || SqliteHardening.InTransaction(c)) return false;
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "BEGIN";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    // ------------------------------------------------------------------------------------------------ key proof

    public async Task<KeyProof?> ProveKeyAsync(DbConnection connection, KeyProofRequest request, CancellationToken ct)
    {
        var keys = request.KeyColumns;
        var notNull = new bool[keys.Count];
        var folding = new string?[keys.Count];
        // Columns that can hold numbers (no affinity, INTEGER, NUMERIC or REAL; a query's always): a real of 2^53 or more is
        // read as round-trip text that does not order exactly against integers (beside them, or on the other side), so it
        // is looked for. A rowid alias holds integers only; a TEXT column holds no numbers.
        var mixable = Enumerable.Repeat(request.Table == null, keys.Count).ToArray();
        var numbers = new KeyNumbers[keys.Count];
        var unique = false;
        string from;
        var prefix = "";
        if (request.Table != null)
        {
            var schema = request.Schema ?? "main";
            var columns = await RowsAsync(connection, "SELECT name, type, \"notnull\", pk FROM pragma_table_xinfo($t, $s)", ct, ("$t", request.Table), ("$s", schema)).ConfigureAwait(false);
            if (columns.Count == 0) return new KeyProof($"{request.Table} is no longer in the file: refresh the database and compare again.");
            var sql = (await RowsAsync(connection, $"SELECT sql FROM {Q(schema)}.sqlite_schema WHERE type = 'table' AND name = $t", ct, ("$t", request.Table)).ConfigureAwait(false))
                .Select(r => r[0] as string).FirstOrDefault();
            var shape = sql != null ? SqliteTableShape.Parse(sql) : null;
            var indexes = await RowsAsync(connection, "SELECT name, \"unique\", origin, partial FROM pragma_index_list($t, $s)", ct, ("$t", request.Table), ("$s", schema)).ConfigureAwait(false);
            var pk = columns.Where(r => Convert.ToInt64(r[3], CultureInfo.InvariantCulture) > 0).ToList();
            var withoutRowid = shape?.WithoutRowid == true;
            // A rowid alias is unique, never NULL and always an integer: SQLite keeps it as the row's rowid.
            var alias = pk.Count == 1 && string.Equals(r(pk[0], 1), "INTEGER", StringComparison.OrdinalIgnoreCase) && !withoutRowid
                        && indexes.All(i => r(i, 2) != "pk") ? r(pk[0], 0) : null;
            for (var i = 0; i < keys.Count; i++)
            {
                var col = columns.FirstOrDefault(x => SqliteNames.Comparer.Equals(r(x, 0), keys[i]));
                if (col == null) return new KeyProof($"{keys[i]} is no longer a column of {request.Table}: refresh the database and compare again.");
                notNull[i] = Convert.ToInt64(col[2], CultureInfo.InvariantCulture) == 1 || SqliteNames.Comparer.Equals(r(col, 0), alias)
                             || (withoutRowid && Convert.ToInt64(col[3], CultureInfo.InvariantCulture) > 0);
                if (shape?.Find(keys[i])?.Collation is { } coll && !string.Equals(coll, "BINARY", StringComparison.OrdinalIgnoreCase)) folding[i] = coll;
                var isAlias = SqliteNames.Comparer.Equals(r(col, 0), alias);
                mixable[i] = !isAlias && SqliteTypes.AffinityOf(r(col, 1)) is SqliteAffinity.Blob or SqliteAffinity.Integer or SqliteAffinity.Numeric or SqliteAffinity.Real;
                if (isAlias) numbers[i] = new KeyNumbers(true, false);
            }
            unique = alias != null && keys.Contains(alias, SqliteNames.Comparer);
            // A unique index without WHERE over key columns only (no expression) proves the key unique, whatever its collation:
            // text one under NOCASE is also one under BINARY.
            foreach (var ix in indexes.Where(i => Convert.ToInt64(i[1], CultureInfo.InvariantCulture) == 1 && Convert.ToInt64(i[3], CultureInfo.InvariantCulture) == 0))
            {
                if (unique) break;
                var parts = await RowsAsync(connection, "SELECT cid, name FROM pragma_index_xinfo($i, $s) WHERE key = 1", ct, ("$i", r(ix, 0)), ("$s", schema)).ConfigureAwait(false);
                unique = parts.Count > 0 && parts.All(p => Convert.ToInt64(p[0], CultureInfo.InvariantCulture) >= 0 && keys.Contains(r(p, 1), SqliteNames.Comparer));
            }
            from = $"{Q(schema)}.{Q(request.Table)}";
        }
        else
        {
            prefix = request.QueryPrefix ?? "";
            from = $"(\n{request.QueryBody}\n) q";
        }
        var exprs = keys.Select(k => request.Table != null ? Q(k) : $"q.{Q(k)}").ToList();
        // BINARY orders text by its stored bytes: code points in UTF-8, but not in a UTF-16 file (surrogates, byte order).
        var encoding = (await RowsAsync(connection, "PRAGMA encoding", ct).ConfigureAwait(false)).Select(x => r(x, 0)).FirstOrDefault() ?? "UTF-8";
        var utf16 = !string.Equals(encoding, "UTF-8", StringComparison.OrdinalIgnoreCase);

        // One scan for what the catalog cannot tell: NULLs in a nullable key column, the classes each key column holds, text
        // in a column that folds it (or in a UTF-16 file).
        StorageClass[][]? classes = null;
        var trimmed = Enumerable.Range(0, keys.Count).Select(i => request.Trimmed is { } t && i < t.Count && t[i]).ToArray();
        var scan = Enumerable.Range(0, keys.Count).Where(i => !notNull[i] || request.WantClasses[i] || folding[i] != null || utf16 || mixable[i] || trimmed[i]).ToList();
        if (scan.Count > 0)
        {
            var list = scan.SelectMany(i => new[]
            {
                $"max({exprs[i]} IS NULL)", $"max(typeof({exprs[i]}) = 'integer')", $"max(typeof({exprs[i]}) = 'real')",
                $"max(typeof({exprs[i]}) = 'text')", $"max(typeof({exprs[i]}) = 'blob')",
                $"max(typeof({exprs[i]}) = 'real' AND abs({exprs[i]}) >= 9007199254740992.0)",
                $"max(typeof({exprs[i]}) = 'text' AND substr({exprs[i]}, -1) = ' ')",
            });
            var row = (await RowsAsync(connection, $"{prefix}SELECT {string.Join(", ", list)} FROM {from}", ct).ConfigureAwait(false))[0];
            bool Has(int at) => row[at] != null && Convert.ToInt64(row[at], CultureInfo.InvariantCulture) == 1;
            classes = new StorageClass[keys.Count][];
            for (var n = 0; n < scan.Count; n++)
            {
                var i = scan[n];
                var at = n * 7;
                if (Has(at)) return new KeyProof($"{keys[i]} is NULL in some rows, and a row with a NULL key cannot be matched. Choose key columns that are never NULL.");
                if (folding[i] != null && Has(at + 3))
                    return new KeyProof($"{keys[i]} compares text with the {folding[i]} collation, under which different text can be one key; the compare matches keys by their exact text.");
                if (utf16 && Has(at + 3))
                    return new KeyProof($"{keys[i]} holds text, and this file stores text as {encoding}, which SQLite orders by its bytes rather than by character; choose a numeric or blob key.");
                // The merge trims trailing spaces from this key (the other side pads, or is fixed-length) while SQLite orders it
                // with them: 'a' and 'a ' would be one key, 'ab' || char(9) would come before 'ab ' (OPEN-ITEMS 2026-12-09).
                if (trimmed[i] && Has(at + 6))
                    return new KeyProof($"{keys[i]} holds text ending in a space, which the other side ignores at the end of a key while SQLite orders by it, so the two cannot line such keys up. Trim the key values, or choose another key.");
                // A real of 2^53 or more beside integers (or against a typed number) has no exact order in its text form.
                if (Has(at + 5) && (Has(at + 1) || request.WantClasses[i]))
                    return new KeyProof(BigReals(keys[i], Has(at + 1) ? "integers" : "the other side's exact numbers"));
                numbers[i] = new KeyNumbers(Has(at + 1), Has(at + 5));
                classes[i] = new[] { StorageClass.Integer, StorageClass.Real, StorageClass.Text, StorageClass.Blob }.Where((_, k) => Has(at + 1 + k)).ToArray();
            }
            for (var i = 0; i < keys.Count; i++) classes[i] ??= [];
        }

        // No constraint proves it: the rows must, in this snapshot (one row per key value as the compare tells values apart).
        if (!unique)
        {
            var repeats = await RowsAsync(connection,
                $"{prefix}SELECT 1 FROM {from} GROUP BY {string.Join(", ", exprs.Select(e => $"{e} COLLATE BINARY"))} HAVING count(*) > 1 LIMIT 1", ct).ConfigureAwait(false);
            if (repeats.Count > 0)
                return new KeyProof($"({string.Join(", ", keys)}) repeats in some rows, so it does not identify one row. Choose a primary key, a unique index, or columns whose values never repeat.");
        }
        return new KeyProof(null, classes, Numbers: numbers);

        static string r(object?[] row, int i) => Convert.ToString(row[i], CultureInfo.InvariantCulture) ?? "";
    }

    /// <summary>Why a key column whose reals of 2^53 or more meet <paramref name="beside"/> cannot be compared exactly.</summary>
    static string BigReals(string key, string beside) =>
        $"{key} holds reals of 2^53 (9,007,199,254,740,992) or more beside {beside}: their order against them cannot be read exactly. Choose another key.";

    static async Task<List<object?[]>> RowsAsync(DbConnection c, string sql, CancellationToken ct, params (string Name, string Value)[] args)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.Add(new SqliteParameter(name, value));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    // ------------------------------------------------------------------------------------------------ sync literals

    /// <summary>The value as a literal of its own class; null (the column's text literal) when its text is not that class's.</summary>
    public string? StorageLiteral(StorageClass c, string text)
    {
        switch (c)
        {
            case StorageClass.Integer:
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l) ? l.ToString(CultureInfo.InvariantCulture) : null;
            case StorageClass.Real:
                if (text == "Inf") return "9e999";
                if (text == "-Inf") return "-9e999";
                if (text.Length == 0 || !text.All(ch => char.IsAsciiDigit(ch) || ch is '+' or '-' or '.' or 'e' or 'E')
                    || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return null;
                // 5 alone would be an integer literal: a real keeps its point.
                return text.IndexOfAny(['.', 'e', 'E']) < 0 ? text + ".0" : text;
            case StorageClass.Text:
                return "'" + text.Replace("'", "''") + "'";
            case StorageClass.Blob:
                var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
                return hex.Length % 2 == 0 && hex.All(char.IsAsciiHexDigit) ? $"X'{hex.ToUpperInvariant()}'" : null;
            default:
                return null;
        }
    }
}
