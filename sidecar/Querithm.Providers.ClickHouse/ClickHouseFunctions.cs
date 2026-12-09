using System.Data.Common;
using System.Globalization;
using Querithm.Intelligence.ClickHouse;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// Phase D5: reads the server's built-in functions (<c>system.functions</c>) for completion, once per server version and
/// sidecar process (<see cref="ClickHouseBuiltins"/>), from a metadata refresh — never when a session opens. The columns are
/// probed first: documentation columns (syntax, arguments, returned_value, description) exist only on newer servers, and an
/// older one gives names alone. Only the server's own functions are read (origin = 'System' where the column exists): SQL
/// user-defined functions change without a version change. Bounded: <see cref="Limit"/> for the whole read, at most
/// <see cref="ClickHouseBuiltins.MaxFunctions"/> rows, each text cut on the server. A failure (no access, a timeout, an
/// unreadable row) is remembered for a while and completion goes without built-ins; the refresh logs it and never fails on it.
/// </summary>
public static class ClickHouseFunctions
{
    /// <summary>How long the read may take (measured on the 26.8 fixture: about 0.25 s to read, 0.3 s with the parse).</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    static readonly string[] DocColumns = ["syntax", "arguments", "returned_value", "description"];

    /// <summary>
    /// Reads them for <paramref name="serverVersion"/> unless they are cached or a recent read failed, within
    /// <paramref name="limit"/> (default <see cref="Limit"/>). A failed read is remembered and thrown as <see cref="InvalidOperationException"/>
    /// (the refresh logs it and goes on); <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    public static async Task EnsureAsync(DbConnection connection, string? serverVersion, CancellationToken ct, TimeSpan? limit = null)
    {
        // A version the driver did not report ("ClickHouse "): servers that differ would share one list.
        if (string.IsNullOrEmpty(serverVersion) || !serverVersion.Any(char.IsAsciiDigit) || !ClickHouseBuiltins.Wanted(serverVersion, DateTime.UtcNow)) return;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(limit ?? Limit);
        try
        {
            var rows = await ReadAsync(connection, bounded.Token).ConfigureAwait(false);
            // Every server lists hundreds: an empty answer (a row policy, a proxy) is a failed read, asked again later — kept, it
            // would stand for every server of this version until the process ends (the first read wins).
            if (rows.Count == 0) throw new InvalidDataException("the server listed no functions");
            ClickHouseBuiltins.Store(serverVersion, ClickHouseBuiltins.Parse(rows));
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            // The cancel cut the sockets: whatever the driver threw then is the cancel.
            throw new OperationCanceledException("Cancelled.", ex, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // No access to system.functions, the limit, a row the driver cannot read: completion goes without built-ins, the
            // next refreshes do not ask again for a while, and the refresh logs why (it does not fail).
            ClickHouseBuiltins.Failed(serverVersion, DateTime.UtcNow);
            throw new InvalidOperationException($"The server's functions could not be read for completion: {(bounded.IsCancellationRequested ? $"no answer within {(limit ?? Limit).TotalSeconds:0} s" : ex.Message)}", ex);
        }
    }

    internal static async Task<List<ClickHouseFunctionRow>> ReadAsync(DbConnection connection, CancellationToken ct)
    {
        await using var cut = ClickHouseHttpConnection.CutOnCancel(connection, ct);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        await using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT name FROM system.columns WHERE database = 'system' AND table = 'functions'";
            await using var r = await probe.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) columns.Add(r.GetString(0));
        }
        if (!columns.Contains("name")) throw new InvalidDataException("this login cannot see the columns of system.functions");
        string Text(string column, int max) => columns.Contains(column) ? $"substringUTF8({column}, 1, {max})" : "''";
        string Flag(string column) => columns.Contains(column) ? $"toUInt8({column})" : "toUInt8(0)";
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT name, {Flag("is_aggregate")}, {Flag("case_insensitive")}, {Text("alias_to", 256)}, {Text(DocColumns[0], 1000)}, {Text(DocColumns[1], 1000)},
                   {Text(DocColumns[2], 600)}, {Text(DocColumns[3], 1500)}
            FROM system.functions{(columns.Contains("origin") ? " WHERE origin = 'System'" : "")}
            ORDER BY name LIMIT {ClickHouseBuiltins.MaxFunctions.ToString(CultureInfo.InvariantCulture)}
            """;
        var rows = new List<ClickHouseFunctionRow>();
        await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add(new ClickHouseFunctionRow(r.GetString(0), Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture) != 0,
                    Convert.ToInt32(r.GetValue(2), CultureInfo.InvariantCulture) != 0, r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7)));
        }
        return rows;
    }
}
