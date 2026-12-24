using System.Diagnostics;
using System.Globalization;
using System.Net;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Query tracing (plan §2, §7): the requests of one run that the server was asked to trace, and what it wrote about them in
/// <c>system_traces</c>. The server writes a trace after it answered, so it is read when the run is over, with a limit on the
/// waiting, the requests and the events. The events hold parts of the user's statement: they go to the run's messages and nowhere else.
/// </summary>
internal sealed class CassandraTraces(CassandraConnection connection)
{
    /// <summary>A trace costs work on the cluster, so later pages and statements of a long run go without.</summary>
    internal const int MaxRequests = 20;
    internal const int MaxEvents = 1_000;
    const int MaxActivityChars = 1_000;
    internal const string Withheld = "A statement that may hold a password or another secret is not traced: the server would keep its text and parameters with the trace for a day, where other roles may read them.";

    /// <summary>One traced request: the statement's place in the run and its page, both from 1.</summary>
    readonly record struct Traced(Guid Id, int Statement, int Page);

    readonly List<Traced> _traced = [];
    CassandraPages? _last;
    int _statement, _asked;
    bool _more, _withheld;

    /// <summary>How long a run waits for the server to finish writing its traces. Settable for tests.</summary>
    internal TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>What a read that does not come back at all gets on top: it ends then, and the connection with it.</summary>
    internal TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(5);
    static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(10), LongestPause = TimeSpan.FromMilliseconds(250);

    /// <summary>Whether the next request of a traced statement asks for a trace. One that holds a secret does not (<see cref="Withheld"/>).</summary>
    public bool Ask(CassandraPages pages, bool holdsSecret)
    {
        if (_last != pages) (_last, _statement) = (pages, _statement + 1);
        if (holdsSecret) { _withheld = true; return false; }
        if (_asked == MaxRequests) { _more = true; return false; }
        _asked++;
        return true;
    }

    /// <summary>The trace's id, from the reply or the error; null when the server sent none.</summary>
    public void Answered(Guid? id, int page)
    {
        if (id is { } trace) _traced.Add(new(trace, _statement, page));
    }

    /// <summary>A run begins or ends: a pooled connection never shows one run's traces in another.</summary>
    public void Clear()
    {
        _traced.Clear();
        (_last, _statement, _asked, _more, _withheld) = (null, 0, 0, false, false);
    }

    /// <summary>
    /// The run's traces as messages, once. Nothing here fails the run, which is over: what goes wrong is one line, and a Cancel
    /// ends the reading.
    /// </summary>
    public async Task<IReadOnlyList<ProviderMessage>> ReadAsync(CancellationToken ct)
    {
        var said = new List<ProviderMessage>();
        if (_withheld) said.Add(new(Severity.Info, Withheld));
        var (traced, asked, statements, more) = (_traced.ToArray(), _asked, _statement, _more);
        Clear();
        if (asked == 0) return said;
        if (traced.Length == 0) return [.. said, new(Severity.Warning, "Tracing was on, but the server sent no trace.")];
        var waited = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit + Grace);
        try
        {
            var room = MaxEvents;
            for (var i = 0; i < traced.Length; i++)
            {
                // The time is looked at between two reads, so running out of it leaves the connection usable.
                if (i > 0 && (room == 0 || waited.Elapsed >= Limit))
                {
                    var left = traced.Length - i;
                    var why = room == 0 ? string.Create(CultureInfo.InvariantCulture, $"the limit is {MaxEvents:N0} events") : "the server took too long to write them";
                    said.Add(new(Severity.Info, $"{left} more of this run's traces {(left == 1 ? "is" : "are")} not shown: {why}."));
                    break;
                }
                var name = statements == 1 && traced.Length == 1 && !more ? "Trace" : $"Trace of statement {traced[i].Statement}, page {traced[i].Page}";
                room -= await ReadAsync(traced[i].Id, name, room, waited, said, limit.Token).ConfigureAwait(false);
            }
            if (more) said.Add(new(Severity.Info, $"Only the first {MaxRequests} requests of a run are traced; the later ones ran without."));
        }
        catch (Exception ex) when (ex is CassandraException or OperationCanceledException)
        {
            if (ex is CassandraProtocolException) connection.Break(); // rows that make no sense: as after any other reply of that kind
            said.Add(ct.IsCancellationRequested ? new(Severity.Info, "Cancelled while the trace was read. The statements had already ended.")
                : new(Severity.Warning, "The trace could not be read: " + (ex is OperationCanceledException ? "the server did not answer in time." : CassandraErrors.Translate(ex)[0].Message)));
        }
        return said;
    }

    /// <summary>One trace: a line on the whole request, then one per event. Returns the number of events shown.</summary>
    async Task<int> ReadAsync(Guid id, string name, int room, Stopwatch waited, List<ProviderMessage> said, CancellationToken ct)
    {
        // The server writes the session's duration last, and that late: it is asked again until it is there.
        var pause = FirstPause;
        var session = await SessionAsync(id, ct).ConfigureAwait(false);
        while (session.Micros == null && waited.Elapsed + pause < Limit)
        {
            await Task.Delay(pause, ct).ConfigureAwait(false);
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
            session = await SessionAsync(id, ct).ConfigureAwait(false);
        }
        var (events, cut) = await EventsAsync(id, room, ct).ConfigureAwait(false);
        var count = string.Create(CultureInfo.InvariantCulture, $"{(cut ? "the first " : "")}{events.Count:N0} {(events.Count == 1 ? "event" : "events")}");
        said.Add(new(Severity.Info, session.Micros is { } micros
            ? string.Create(CultureInfo.InvariantCulture, $"{name}: coordinator {session.Coordinator ?? "unknown"}, {micros / 1000d:N3} ms, {count}.")
            : string.Create(CultureInfo.InvariantCulture, $"{name}: the server had not finished writing it after {Limit.TotalSeconds:0.#} s, so it may be incomplete. Coordinator {session.Coordinator ?? "unknown"}, {count}.")));
        foreach (var e in events) said.Add(new(Severity.Info, e));
        return events.Count;
    }

    async Task<(string? Coordinator, int? Micros)> SessionAsync(Guid id, CancellationToken ct)
    {
        using var result = await QueryAsync("SELECT coordinator, duration FROM system_traces.sessions WHERE session_id = ?", id, 1, ct).ConfigureAwait(false);
        Expect(result, CqlKind.Inet, CqlKind.Int);
        if (result.RowCount == 0) return default;
        var r = new CqlReader(result.Buffer.AsSpan(result.RowsAt, result.Bytes - result.RowsAt));
        var coordinator = Address(ref r);
        return (coordinator, Int(ref r, result.Columns[1].Type));
    }

    /// <summary>In the order of the events' own time, which is how the table keeps them.</summary>
    async Task<(List<string> Events, bool Cut)> EventsAsync(Guid id, int room, CancellationToken ct)
    {
        using var result = await QueryAsync("SELECT source_elapsed, source, activity FROM system_traces.events WHERE session_id = ?", id, room + 1, ct).ConfigureAwait(false);
        Expect(result, CqlKind.Int, CqlKind.Inet, CqlKind.Text);
        var events = new List<string>();
        var r = new CqlReader(result.Buffer.AsSpan(result.RowsAt, result.Bytes - result.RowsAt));
        for (var i = 0; i < result.RowCount && i < room; i++)
        {
            var micros = Int(ref r, result.Columns[0].Type);
            var source = Address(ref r) ?? "";
            var activity = r.Bytes(out var cell) ? CassandraErrors.Shorten(CassandraValues.Text(cell), MaxActivityChars) : "";
            events.Add(string.Create(CultureInfo.InvariantCulture, $"{micros,10:N0} µs  {source,-15}  {activity}"));
        }
        return (events, result.RowCount > room);
    }

    /// <summary>A read of Querithm's own: LOCAL_ONE and no trace of itself. The first page only.</summary>
    async Task<CqlResult> QueryAsync(string cql, Guid id, int rows, CancellationToken ct)
    {
        var w = connection.Request(CqlOpcode.Query);
        w.LongString(cql + "\n");
        CassandraConnection.WriteParameters(w, CqlConsistency.LocalOne, null, [id.ToByteArray(bigEndian: true)], rows, null);
        return connection.Take(await connection.ExchangeAsync(w, null, false, null, ct).ConfigureAwait(false));
    }

    static void Expect(CqlResult result, params ReadOnlySpan<CqlKind> kinds)
    {
        var same = result.Kind == CqlResultKind.Rows && result.Columns.Length == kinds.Length;
        for (var i = 0; same && i < kinds.Length; i++) same = result.Columns[i].Type.Kind == kinds[i];
        if (!same) throw new CassandraValueException("the server's trace tables are not the ones Cassandra has.");
    }

    static string? Address(ref CqlReader r) => r.Bytes(out var cell) && cell.Length is 4 or 16 ? new IPAddress(cell).ToString() : null;
    static int? Int(ref CqlReader r, CqlType type) => r.Bytes(out var cell) && cell.Length == 4 ? CassandraValues.Int(type, cell) : null;
}
