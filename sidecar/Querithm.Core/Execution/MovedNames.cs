using Querithm.Contract.Providers;

namespace Querithm.Core.Execution;

/// <summary>
/// Which table names the runs of all tabs moved, by the place the tables are in (a database file, or a server's database), for engines whose
/// ids are made of names (<see cref="EngineTraits.ObjectIdsAreNames"/>): there no id tells a grid that another tab put a table in the place of
/// the one its rows came from. What a transaction moved counts again when it ends: until then the other tabs read what was there before it.
/// </summary>
sealed class MovedNames
{
    /// <summary>Past this many names nothing is known of the ones before: each of them may have moved.</summary>
    internal const int MostNames = 10_000;

    readonly Lock _gate = new();
    long _now, _forgotten;
    /// <summary>By place and name; the name alone is empty for "any of them", and <see cref="Structure"/> for a change of the structure at all.</summary>
    readonly Dictionary<string, Last> _last = [];
    /// <summary>What each tab moved in the transaction it has open, by place; "" and <see cref="Structure"/> as above.</summary>
    readonly Dictionary<string, HashSet<(string Place, string Name)>> _open = [];

    /// <summary>By tab: what was noted as its last statement outside a transaction was sent, while it may be in one since.</summary>
    readonly Dictionary<string, long> _outside = [];
    /// <summary>When the last notes were made, by the clock of <see cref="Time.NowMs"/>.</summary>
    readonly Queue<(long Ms, long Now)> _times = new();
    const int MostTimes = 1_000;

    /// <summary>When, by whom, and when last by somebody else.</summary>
    readonly record struct Last(long At, string By, long ByOther);

    const string Structure = "\0";

    /// <summary>What is noted from here on came later than what was read before.</summary>
    public long Now { get { lock (_gate) return _now; } }

    /// <summary>
    /// The same where a transaction shows the tables as they were when it first read the file (<see cref="EngineTraits.TransactionsKeepOldTables"/>): in one, what was noted before it began.
    /// </summary>
    /// <param name="began">When the tab's transaction began, where a button began it.</param>
    public long SeenBy(string by, bool inTransaction, long? began)
    {
        lock (_gate)
        {
            if (!inTransaction) return _outside[by] = _now;
            if (_outside.TryGetValue(by, out var at)) return at;
            if (began == null) return 0;
            foreach (var (ms, now) in _times)
                if (ms > began) return now == _times.Peek().Now ? 0 : now - 1; // the oldest that is kept: others may have been before it
            return _now;
        }
    }

    /// <summary>The tab is in no transaction, and the next one begins later.</summary>
    public void Outside(string by)
    {
        Ended(by);
        lock (_gate) _outside.Remove(by);
    }

    void Next()
    {
        _now++;
        if (_times.Count == MostTimes) _times.Dequeue();
        _times.Enqueue((Time.NowMs(), _now));
    }

    /// <param name="by">The tab's session.</param>
    /// <param name="inTransaction">It may have been in a transaction, which is still open.</param>
    public void Add(string place, string by, TableMoves moves, bool inTransaction)
    {
        if (!moves.Moves && !moves.Structure) return;
        lock (_gate)
        {
            Next();
            HashSet<(string, string)>? open = null;
            if (inTransaction && !_open.TryGetValue(by, out open)) _open[by] = open = [];
            if (moves.Structure) Moved(Structure);
            if (moves.Any) Moved("");
            foreach (var (_, name) in moves.Names) Moved(name.ToUpperInvariant());

            void Moved(string name)
            {
                Note(place, name, by);
                open?.Add((place, name));
            }
        }
    }

    /// <summary>The tab has no transaction open (any more).</summary>
    public void Ended(string by)
    {
        lock (_gate)
        {
            if (!_open.Remove(by, out var open)) return;
            Next();
            foreach (var (place, name) in open) Note(place, name, by);
        }
    }

    /// <summary>Another tab than <paramref name="by"/> moved <paramref name="name"/> since <paramref name="seen"/>, or may have.</summary>
    /// <param name="any">Also where it cannot be told which names it moved.</param>
    public bool ByAnother(string place, string name, string by, long seen, bool any)
    {
        lock (_gate)
            return _forgotten > seen || Later(Key(place, name.ToUpperInvariant())) || any && Later(Key(place, ""));

        bool Later(string key) => _last.TryGetValue(key, out var last) && (last.By == by ? last.ByOther : last.At) > seen;
    }

    /// <summary>A statement of any tab changed the structure of the database since <paramref name="seen"/>.</summary>
    public bool StructureChanged(string place, long seen)
    {
        lock (_gate) return _forgotten > seen || _last.TryGetValue(Key(place, Structure), out var last) && last.At > seen;
    }

    void Note(string place, string name, string by)
    {
        if (_last.Count >= MostNames)
        {
            _last.Clear();
            _forgotten = _now;
        }
        var key = Key(place, name);
        _last[key] = _last.TryGetValue(key, out var last) ? new(_now, by, last.By == by ? last.ByOther : last.At) : new(_now, by, 0);
    }

    static string Key(string place, string name) => place + '\n' + name;
}
