using System.Data;
using System.Data.Common;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// The command Core runs a user's statement with (lead review of D5: no silent data loss). Once the provider prepares it
/// (<see cref="ClickHouseProvider.PrepareCommand"/>) its result is read exactly:
/// <list type="bullet">
/// <item>on <see cref="ClickHouseHttpConnection.Exact"/> (same sockets, String read as bytes), so a String that is not UTF-8
/// keeps its bytes (<see cref="ClickHouseValues"/> sends text when the bytes are UTF-8 and a blob otherwise);</item>
/// <item>when the result's header names a DateTime64 or Time64 with 8 or 9 fraction digits anywhere in a column's type (the
/// driver turns those into 100 ns ticks before any accessor, measured on ClickHouse.Driver 1.7.0), the first response is
/// closed before any row is read and the statement runs again as <c>SELECT * REPLACE (toString(`c`) AS `c`) FROM (…)</c>:
/// ClickHouse prints those columns itself, every digit, and the column keeps its type name. A statement that cannot be
/// wrapped (not a SELECT / WITH, or two result columns of one name) is refused with how to see the value, never shown with
/// seven digits.</item>
/// </list>
/// The provider's own reads (metadata, plans, kill) are not prepared and read String as text on the owner connection.
/// </summary>
internal sealed class ClickHouseQueryCommand(ClickHouseHttpConnection owner) : ClickHouseCommand(owner)
{
    /// <summary>The Querithm connection (whose sockets Cancel cuts) while the command runs on <see cref="ClickHouseHttpConnection.Exact"/>.</summary>
    public ClickHouseHttpConnection Owner { get; } = owner;

    /// <summary>Set by <see cref="ClickHouseProvider.PrepareCommand"/> for a statement whose rows the user sees.</summary>
    public bool ExactResults { get; set; }

    int _timeoutS;
    Timer? _timer;
    volatile bool _timedOut;
    bool _disposed;
    /// <summary>Review round 2: the timer's callback and Dispose take turns, so a late callback never cuts the next statement.</summary>
    readonly Lock _timerGate = new();

    /// <summary>
    /// The command timeout is Querithm's own timer (lead review of D5): the driver turns a non-zero timeout into the
    /// <c>max_execution_time</c> setting, which a readonly = 1 user may not send (every query failed), so the driver sees none.
    /// When the timer fires the read is cut (<see cref="ClickHouseTimeoutException"/>) and the statement is killed on the server.
    /// </summary>
    public override int CommandTimeout
    {
        get => 0;
        set => _timeoutS = Math.Max(0, value);
    }

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct)
    {
        // A new statement on this connection: a timeout an earlier command left there is not this one's.
        Owner.ClearTimeout();
        if (_timeoutS > 0 && _timer == null) _timer = new Timer(static s => ((ClickHouseQueryCommand)s!).TimedOut(), this, TimeSpan.FromSeconds(_timeoutS), Timeout.InfiniteTimeSpan);
        try
        {
            return await RunAsync(behavior, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (_timedOut && e is not ClickHouseTimeoutException)
        {
            throw new ClickHouseTimeoutException(_timeoutS, e);
        }
        catch (ClickHouseServerException e) when (Owner.FailedAfterWriting)
        {
            e.Data[ClickHouseHttpConnection.WroteKey] = true; // read by ClickHouseProvider.OutcomeUnknown
            throw;
        }
    }

    void TimedOut()
    {
        // A callback that runs after the command was disposed must not cut the next statement's sockets (review rounds 1–2):
        // the check and the cut happen under the gate Dispose takes. No driver call runs under it (the kill is sent in the
        // background, the cut closes sockets).
        lock (_timerGate)
        {
            if (_disposed) return;
            _timedOut = true;
            Owner.AbortStreams(_timeoutS);
        }
        if (ClickHouseProvider.QueryIdOf(this) is { Length: > 0 } id) ClickHouseProvider.SendKill(Owner, id);
        if (ClickHouseProvider.Noted.TryAdd(this, true)) Owner.NoteStop();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_timerGate)
            {
                _disposed = true;
                // The connection's next statement (a provider read, the next run) is not this one's timeout.
                if (_timedOut) Owner.ClearTimeout();
            }
            _timer?.Dispose();
        }
        base.Dispose(disposing);
    }

    async Task<DbDataReader> RunAsync(CommandBehavior behavior, CancellationToken ct)
    {
        if (!ExactResults) return await base.ExecuteDbDataReaderAsync(behavior, ct).ConfigureAwait(false);
        var reader = await OnExactAsync(behavior, ct).ConfigureAwait(false);
        List<int> wide;
        string[] names, types;
        try
        {
            wide = ClickHouseValues.NeedsText(reader, Owner.ExactJsonAsText);
            if (wide.Count == 0) return reader;
            names = new string[reader.FieldCount];
            types = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                names[i] = reader.GetName(i);
                types[i] = reader.GetDataTypeName(i);
            }
        }
        catch
        {
            await reader.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        // Closing the response before reading a row ends the first run here; the server is told to stop it at once (it would
        // otherwise go on until a write fails), on a request of its own.
        var first = ClickHouseProvider.QueryIdOf(this);
        await reader.DisposeAsync().ConfigureAwait(false);
        if (!string.IsNullOrEmpty(first)) ClickHouseProvider.SendKill(Owner, first);
        ct.ThrowIfCancellationRequested();
        // Review round 1: the timer may have fired between the two runs (it cut nothing and killed the first id): no second run.
        if (_timedOut) throw new ClickHouseTimeoutException(_timeoutS);
        var text = CommandText;
        var wrapped = Wrap(text, names, wide, types) ?? throw new NotSupportedException(Refusal(names, types, wide));
        CommandText = wrapped;
        QueryId = ClickHouseProvider.NewQueryId();
        ClickHouseProvider.Track(this);
        try
        {
            var again = await OnExactAsync(behavior, ct).ConfigureAwait(false);
            if (_timedOut)
            {
                // It fired while the second run opened: that run's id was not known to the kill, so it is stopped here.
                await again.DisposeAsync().ConfigureAwait(false);
                if (ClickHouseProvider.QueryIdOf(this) is { Length: > 0 } id) ClickHouseProvider.SendKill(Owner, id);
                throw new ClickHouseTimeoutException(_timeoutS);
            }
            ClickHouseValues.RememberTypes(again, types);
            return again;
        }
        finally
        {
            CommandText = text;
        }
    }

    /// <summary>Runs on the exact connection; the command's connection is the owner again before Core sees it.</summary>
    async Task<DbDataReader> OnExactAsync(CommandBehavior behavior, CancellationToken ct)
    {
        Connection = Owner.Exact;
        try
        {
            return await base.ExecuteDbDataReaderAsync(behavior, ct).ConfigureAwait(false);
        }
        finally
        {
            Connection = Owner;
        }
    }

    /// <summary>
    /// <c>SELECT * REPLACE (toString(`a`) AS `a`, …) FROM (\n statement \n)</c>, or null when the statement is not a query
    /// (on tokens: its first word is SELECT or WITH, or it opens with a parenthesis) or its column names are not unique and
    /// non-empty (SELECT * over it would be ambiguous). A trailing semicolon is dropped; the statement's own SETTINGS stay
    /// inside the subquery, its comments on their own lines.
    /// </summary>
    internal static string? Wrap(string statement, IReadOnlyList<string> names, IReadOnlyList<int> ordinals, IReadOnlyList<string>? types = null)
    {
        var code = ClickHouseTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();
        if (code.Count == 0) return null;
        var first = code[0];
        // SELECT, WITH, a parenthesised query, or ClickHouse's FROM-first form (FROM t SELECT …).
        if (!(first.Kind == PgTokenKind.Word && (first.Is("SELECT") || first.Is("WITH") || first.Is("FROM")) || first.Text == "(")) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in names)
            if (string.IsNullOrEmpty(n) || !seen.Add(n)) return null;
        var end = code[^1].Text == ";" ? code[^1].Offset : statement.Length;
        var body = statement[..end];
        var sb = new StringBuilder("SELECT * REPLACE (");
        for (var k = 0; k < ordinals.Count; k++)
        {
            if (k > 0) sb.Append(", ");
            var q = ClickHouseTokenizer.Quote(names[ordinals[k]]);
            // A top-level Dynamic / Variant: toString(NULL) is '' there, so it is cast to Nullable(String) and NULL stays NULL
            // (review, measured on 26.8); the digits are kept either way.
            var head = types != null && ordinals[k] < types.Count ? ClickHouseValues.Head(ClickHouseValues.Bare(types[ordinals[k]])) : "";
            if (head is "Dynamic" or "Variant") sb.Append("CAST(").Append(q).Append(", 'Nullable(String)') AS ").Append(q);
            else sb.Append("toString(").Append(q).Append(") AS ").Append(q);
        }
        return sb.Append(") FROM (\n").Append(body).Append("\n)").ToString();
    }

    static string Refusal(string[] names, string[] types, List<int> wide)
    {
        var i = wide[0];
        var name = string.IsNullOrEmpty(names[i]) ? $"column {i + 1}" : names[i];
        var hint = $"toString({(string.IsNullOrEmpty(names[i]) ? "column" : ClickHouseTokenizer.Quote(names[i]))})";
        const string why = "this statement cannot be run again with the column as text (it is not a SELECT, or two result columns share a name)";
        // Review: the reason is the column's own: digits the driver cannot read, or a value whose type the header does not say.
        return ClickHouseValues.BeyondTicks(ClickHouseValues.TypeNode(types[i]))
            ? $"Column {name} is {types[i]}: the ClickHouse driver reads only 7 fraction digits of such a value, and {why}. Select {hint} to see every digit."
            : $"Column {name} is {types[i]}: a value it holds may be a time with more than 7 fraction digits, which the ClickHouse driver cannot read, and {why}. Select {hint} to see it exactly.";
    }
}
