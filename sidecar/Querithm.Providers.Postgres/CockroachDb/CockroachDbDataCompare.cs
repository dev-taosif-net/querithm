using System.Data.Common;
using Npgsql;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Data compare on CockroachDB (Phase D6). Rows are merged by key, so each key type must sort on the server exactly as
/// Querithm's comparer orders it; measured v26.2.13 (<c>CockroachDbCompareTests</c> reads every kind back in the
/// server's order and checks it against the comparer):
/// <list type="bullet">
/// <item>Text keys sort as <c>::STRING</c>, which CockroachDB compares byte by byte (UTF-8 bytes = code point order) —
/// it has no <c>COLLATE "C"</c>, and a collated column cast to STRING loses its collation. UUIDs sort by that text too.</item>
/// <item>Integers, decimals, booleans, dates, timestamps, times and bytes sort in their own order, as on PostgreSQL;
/// CHAR(n) compares without its trailing spaces as PostgreSQL's bpchar does.</item>
/// <item>Types the comparer cannot order (arrays, JSON, spatial and vector types, intervals and network addresses read as
/// text are left to PostgreSQL's rules) are refused as keys by <see cref="ValueKind.Unordered"/>.</item>
/// </list>
/// CockroachDB has no <c>OVERRIDING SYSTEM VALUE</c>: a sync script cannot insert into a GENERATED ALWAYS identity
/// column (the server refuses the insert), so such a sync is refused with the column named (<see cref="NeverInsertableAsync"/>). A custom query runs as a derived table,
/// where CockroachDB refuses AS OF SYSTEM TIME (a syntax error there, measured), so the hint does not offer it.
/// </summary>
public sealed class CockroachDbDataCompare : IDataCompareDialect
{
    readonly PostgresDataCompare _pg = new();

    static readonly HashSet<string> Unordered = ["geometry", "geography", "box2d", "vector", "jsonb", "json", "tsvector", "tsquery", "refcursor"];

    public ValueKind KindOf(string? columnType) =>
        Unordered.Contains(PostgresDataEdit.BaseName(columnType)) ? ValueKind.Unordered : _pg.KindOf(columnType);

    public string OrderExpression(string columnExpr, ValueKind kind) => kind switch
    {
        ValueKind.Text or ValueKind.PaddedText or ValueKind.Guid => $"({columnExpr})::STRING",
        _ => columnExpr,
    };

    public bool PadsTrailingSpaces => _pg.PadsTrailingSpaces;
    public string? QueryRefusal(string sql) => _pg.QueryRefusal(sql);
    public (string Prefix, string Body) DerivedQuery(string sql) => _pg.DerivedQuery(sql);

    public string IsolationHint =>
        "Rows that change while the compare reads show up as differences: compare a quiet copy.";

    public (string On, string Off)? IdentityInsert(string table) => null;
    public string? InsertOverriding => null;

    /// <summary>The table's GENERATED ALWAYS identity columns: one small catalog read on the compare's connection.</summary>
    public async Task<IReadOnlyList<string>> NeverInsertableAsync(DbConnection connection, string schema, string table, CancellationToken ct)
    {
        await using var cmd = (NpgsqlCommand)connection.CreateCommand();
        cmd.CommandText = """
            SELECT a.attname FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = $1 AND c.relname = $2 AND a.attnum > 0 AND NOT a.attisdropped AND a.attidentity = 'a' ORDER BY a.attnum
            """;
        cmd.Parameters.Add(new NpgsqlParameter { Value = schema });
        cmd.Parameters.Add(new NpgsqlParameter { Value = table });
        var names = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) names.Add(r.GetString(0));
        return names;
    }

    public int InsertBatch => _pg.InsertBatch;
    public (string Begin, string Commit) SyncTransaction => _pg.SyncTransaction;
}
