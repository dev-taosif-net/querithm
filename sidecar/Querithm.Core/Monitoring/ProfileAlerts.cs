using Microsoft.Extensions.Logging;
using Querithm.Contract;

namespace Querithm.Core.Monitoring;

/// <summary>
/// One value to judge. <paramref name="Subject"/> tells episodes of one rule apart (a database, a replica); empty for the
/// server. <paramref name="Over"/> decides without a number (a lost slot, a read-only store). The message is built from
/// numbers, ids and server object names only.
/// </summary>
public sealed record AlertReading(string Subject, double? Value, string Message, bool? Over = null, long? SessionId = null);

/// <summary>What one read says about a rule: every subject there is to judge now, or why there is nothing to judge by.</summary>
/// <param name="Unread">Subjects that exist but could not be judged this time: their alerts stay as they are.</param>
/// <param name="Blind">Nothing is wrong among what could be seen, which is not everything (Note says why): an open alert may resolve, but the rule is "no data", never "ok".</param>
/// <param name="Note">Said with an "ok" state: what there is nothing of ("No standby is connected").</param>
public sealed record AlertInput(IReadOnlyList<AlertReading> Readings, string? NoData = null, IReadOnlyList<string>? Unread = null, string? Note = null, bool Blind = false)
{
    /// <summary>Nothing is wrong.</summary>
    public static readonly AlertInput None = new([]);
    public static AlertInput Missing(string reason) => new([], reason);
}

/// <summary>
/// The local alerts of one profile (B9): its rules, one state machine per rule and subject, and the newest alerts. Shared by
/// the profile's monitors, of which one feeds it at a time (<see cref="Owns"/>), so two Activity tabs on a server notify
/// once. Durations come from the server's measurements; how long a value stays over its threshold is measured on the
/// monitor's monotonic clock. Never holds query text, logins or hosts.
///
/// ok → (over the threshold) pending → (for ForSeconds) firing, notified once → (under 80 % of the threshold for
/// <see cref="ClearHoldMs"/>) resolved. No data changes nothing: an alert neither fires nor resolves on a failed read.
/// </summary>
public sealed class ProfileAlerts
{
    public const int MaxAlerts = 100, MaxSubjects = 50;
    /// <summary>A firing alert resolves only under this share of its threshold (hysteresis) …</summary>
    public const double ClearShare = 0.8;
    /// <summary>… for this long, so always on a second reading.</summary>
    public const long ClearHoldMs = 10_000;

    sealed class Track
    {
        public long? OverSince;
        public long? ClearSince;
        public MonitorAlert? Alert;
        /// <summary>The user was not told yet (it fired while snoozed) or asked to be told again (snoozed while firing).</summary>
        public bool Owed;
    }

    sealed class Rule(AlertRule rule)
    {
        public AlertRule Set = rule;
        public readonly Dictionary<string, Track> Tracks = new(StringComparer.Ordinal);
        public string? NoData = "Not read yet.";
        public string? Error;
        public string? Note;
        /// <summary>Wall clock (Unix ms): what the user sees and what survives a monitor restart.</summary>
        public long? SnoozedUntil;
    }

    readonly object _gate = new();
    /// <summary>One store write at a time, outside _gate: a busy store must not hold up the monitors' ticks. Lock order: _saving → _gate.</summary>
    readonly object _saving = new();
    readonly string _profileId;
    readonly Engine _engine;
    readonly INotifier _notifier;
    readonly ILogger _log;
    readonly AlertRuleStore? _store;
    readonly Func<long> _wall;
    readonly Dictionary<AlertRuleKind, Rule> _rules = [];
    readonly LinkedList<MonitorAlert> _alerts = new();
    ActivityMonitor? _owner;
    string? _storeError;
    volatile HashSet<AlertRuleKind> _enabled = [];

    public ProfileAlerts(string profileId, Engine engine, INotifier notifier, ILogger log, AlertRuleStore? store, Func<long>? wall = null)
    {
        _profileId = profileId;
        _engine = engine;
        _notifier = notifier;
        _log = log;
        _store = store;
        _wall = wall ?? Time.NowMs;
        foreach (var d in AlertRules.All) _rules[d.Kind] = new Rule(AlertRules.Default(d.Kind));
        Reload();
    }

    /// <summary>Rules that run now. Read without the lock by the monitor's scheduling.</summary>
    public IReadOnlySet<AlertRuleKind> Enabled => _enabled;
    public Engine Engine => _engine;
    public long ForMs(AlertRuleKind kind) { lock (_gate) return _rules[kind].Set.ForSeconds * 1000L; }

    /// <summary>The stored rules; a store that cannot be read runs none and says so (the monitor itself goes on). Tried again by each monitor start.</summary>
    public void Reload()
    {
        if (_store == null) return;
        // Under _saving (re-entered from SetRules): what was read before a save must not be applied after it.
        lock (_saving)
        {
            AlertRule[] stored;
            try { stored = _store.Load(_profileId); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.LogWarning("The alert rules of profile {Profile} could not be read ({Type})", _profileId, ex.GetType().Name);
                lock (_gate) if (_enabled.Count == 0) _storeError = "The alert rules could not be read from the local store; no alert is running.";
                return;
            }
            lock (_gate)
            {
                _storeError = null;
                foreach (var r in stored) _rules[r.Kind].Set = r;
                Recompute();
            }
        }
    }

    void Recompute() => _enabled = [.. _rules.Values.Where(r => r.Set.Enabled && AlertRules.Unavailable(_engine, r.Set.Kind) == null).Select(r => r.Set.Kind)];

    /// <summary>
    /// Changes the fields given, on top of what is stored by then: two Activity tabs may change one rule at the same time, and
    /// neither takes the other's field back.
    /// </summary>
    public MonitorAlertsResult ChangeRules(IReadOnlyList<AlertRuleChange> changes)
    {
        foreach (var c in changes)
            if (c == null || !_rules.ContainsKey(c.Kind)) throw QuerithmException.Invalid(c == null ? "An alert rule is missing." : "Unknown alert rule.");
        lock (_saving) // re-entered by SetRules: no other save comes between the read and the write
        {
            bool unread;
            lock (_gate) unread = _storeError != null;
            if (unread)
            {
                Reload();
                // The rules it held run from here, also where the change is refused below: the tabs still say that none does.
                lock (_gate) if (_storeError == null) SendLocked([]);
            }
            var rules = new Dictionary<AlertRuleKind, AlertRule>();
            lock (_gate)
            {
                // What the store holds is not known: the fields left out would be written over it as defaults.
                if (_storeError != null && changes.Any(c => c.Enabled == null || c.Threshold == null || c.ForSeconds == null))
                    throw new QuerithmException("storeUnavailable", "The alert rules could not be read from the local store, so the change was not saved. Try again in a moment.");
                foreach (var c in changes)
                {
                    var now = rules.GetValueOrDefault(c.Kind) ?? _rules[c.Kind].Set;
                    rules[c.Kind] = now with { Enabled = c.Enabled ?? now.Enabled, Threshold = c.Threshold ?? now.Threshold, ForSeconds = c.ForSeconds ?? now.ForSeconds };
                }
            }
            return SetRules([.. rules.Values]);
        }
    }

    /// <summary>Stores the rules, then applies them. A rule switched off ends its alerts.</summary>
    public MonitorAlertsResult SetRules(IReadOnlyList<AlertRule> rules)
    {
        foreach (var r in rules)
        {
            if (r == null) throw QuerithmException.Invalid("An alert rule is missing.");
            if (AlertRules.Invalid(r) is { } why) throw QuerithmException.Invalid(why);
            if (r.Enabled && AlertRules.Unavailable(_engine, r.Kind) is { } no) throw new QuerithmException("unsupported", no);
        }
        if (rules.Select(r => r.Kind).Distinct().Count() != rules.Count) throw QuerithmException.Invalid("An alert rule is given twice.");
        var set = rules.Select(AlertRules.Normalize).ToArray();
        lock (_saving)
        {
            _store?.Save(_profileId, set); // a failed write reaches the user and changes nothing here
            bool unread;
            lock (_gate) unread = _storeError != null;
            if (unread) Reload(); // the store answers again: the rules it already held run too
            lock (_gate)
            {
                foreach (var r in set)
                {
                    var rule = _rules[r.Kind];
                    if (rule.Set.Enabled != r.Enabled) { EndLocked(rule); rule.NoData = "Not read yet."; rule.Error = rule.Note = null; }
                    rule.Set = r;
                }
                Recompute();
                return SendLocked([]);
            }
        }
    }

    public MonitorAlertsResult Snooze(AlertRuleKind kind, int minutes)
    {
        if (!Enum.IsDefined(kind)) throw QuerithmException.Invalid("Unknown alert rule.");
        if (minutes is < 0 or > 1_440) throw QuerithmException.Invalid("An alert can be snoozed for 1–1,440 minutes.");
        lock (_gate)
        {
            var rule = _rules[kind];
            rule.SnoozedUntil = minutes == 0 ? null : _wall() + minutes * 60_000L;
            // Still firing when the snooze is over: the user is told again. Ended by hand: they are looking at it.
            foreach (var t in rule.Tracks.Values.Where(t => t.Alert != null)) t.Owed = minutes > 0;
            return SendLocked([]);
        }
    }

    public MonitorAlertsResult Current() { lock (_gate) return ViewLocked(); }

    // ---------------------------------------------------------------- who feeds it

    /// <summary>
    /// True when <paramref name="m"/> is the monitor that feeds these alerts. The first one is; another takes over, with the
    /// alerts as they stand, once that one stopped, was paused or lost its connection while this one has one.
    /// </summary>
    public bool Owns(ActivityMonitor m)
    {
        // Not a monitor that sees one database only: its "nothing is blocked" says nothing about the server.
        if (m.DatabaseFilter != null) return false;
        lock (_gate)
        {
            if (_owner == m) return true;
            if (_owner != null && !_owner.Stopped && (_owner.FeedsAlerts || !m.FeedsAlerts)) return false;
            _owner = m;
            return true;
        }
    }

    /// <summary>A monitor of the profile stopped. <paramref name="last"/>: no other one runs, so nothing watches the open alerts any more.</summary>
    public void Released(ActivityMonitor m, bool last)
    {
        lock (_gate)
        {
            if (_owner == m) _owner = null;
            if (!last) return;
            var open = false;
            foreach (var r in _rules.Values) { open |= EndLocked(r); r.NoData = "Not read yet."; r.Error = r.Note = null; }
            if (open) SendLocked([]);
        }
    }

    // ---------------------------------------------------------------- evaluation

    /// <summary>
    /// Judges one rule's readings: every subject there is now (none = nothing is wrong). A rule that throws — while its
    /// readings are built or judged — is marked failed; the other rules are judged as usual.
    /// </summary>
    /// <param name="current">
    /// Asked under the lock: false = the monitor was paused since this reading began, so it changes nothing. A pause first
    /// makes this false and then clears the waiting (<see cref="NoData"/>, same lock): whichever comes first, no wait that
    /// began before a pause survives it.
    /// </param>
    /// <returns>False when <paramref name="current"/> refused the reading.</returns>
    public bool Observe(AlertRuleKind kind, long nowMs, Func<AlertInput> read, Func<bool>? current = null)
    {
        if (!_enabled.Contains(kind)) return true;
        AlertInput? input = null;
        string? error = null;
        try { input = read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.LogWarning("Alert rule {Rule} failed ({Type})", kind, ex.GetType().Name);
            error = "This rule could not be checked; the other rules are not affected.";
        }
        if (input?.NoData is { } missing) return NoData(kind, missing, current);
        lock (_gate)
        {
            if (current?.Invoke() == false) return false;
            var rule = _rules[kind];
            if (!_enabled.Contains(kind)) return true; // switched off meanwhile
            if (error != null)
            {
                var first = rule.Error == null;
                rule.Error = error;
                ForgetPending(rule);
                if (first) SendLocked([]);
                return true;
            }
            var (noData, note) = input!.Blind ? (input.Note, (string?)null) : (null, input.Note);
            var changed = rule.Error != null || rule.NoData != noData || rule.Note != note;
            var pending = rule.Tracks.Count > 0;
            rule.Error = null;
            rule.NoData = noData;
            rule.Note = note;
            if (rule.SnoozedUntil <= _wall()) { rule.SnoozedUntil = null; changed = true; }
            List<MonitorAlert> notify = [];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in input.Readings.OrderByDescending(r => r.Over == true).ThenByDescending(r => r.Value ?? double.MinValue))
            {
                // The worst ones when there are too many; one already firing is always followed.
                if (!seen.Contains(r.Subject) && (seen.Count < MaxSubjects || rule.Tracks.ContainsKey(r.Subject)) && seen.Add(r.Subject))
                    changed |= JudgeLocked(rule, r, nowMs, notify);
            }
            foreach (var k in input.Unread ?? []) // neither over nor gone
                if (seen.Add(k) && rule.Tracks.TryGetValue(k, out var held))
                    if (held.Alert == null) rule.Tracks.Remove(k); else held.ClearSince = null;
            var vanishes = AlertRules.NeedsHealth(kind);
            foreach (var gone in rule.Tracks.Keys.Where(k => !seen.Contains(k)).ToList())
                changed |= JudgeLocked(rule, new AlertReading(gone, 0, "", Over: false), nowMs, notify, vanishes);
            if (changed || pending != rule.Tracks.Count > 0) SendLocked(notify); // also ok ↔ over, waiting
            return true;
        }
    }

    /// <summary>The rule's measurement is missing (a failed or refused read): its alerts stay as they are and the reason is shown.</summary>
    /// <returns>False when <paramref name="current"/> refused it (<see cref="Observe"/>).</returns>
    public bool NoData(AlertRuleKind kind, string reason, Func<bool>? current = null)
    {
        if (!_enabled.Contains(kind)) return true;
        lock (_gate)
        {
            if (current?.Invoke() == false) return false;
            var rule = _rules[kind];
            if (rule.NoData == reason && rule.Error == null) return true;
            rule.NoData = reason;
            rule.Error = rule.Note = null;
            ForgetPending(rule);
            SendLocked([]);
            return true;
        }
    }

    /// <summary>"For 60 s" means 60 s seen: after a gap the waiting (and the resolving) starts over. Alerts that fired stay.</summary>
    static void ForgetPending(Rule rule)
    {
        foreach (var t in rule.Tracks.Where(t => t.Value.Alert == null).ToList()) rule.Tracks.Remove(t.Key);
        foreach (var t in rule.Tracks.Values) t.ClearSince = null;
    }

    /// <summary>When a value that is over the threshold now will have been so for long enough; null = nothing is waiting.</summary>
    public long? DueAt(AlertRuleKind kind)
    {
        lock (_gate)
        {
            var rule = _rules[kind];
            return _enabled.Contains(kind) ? rule.Tracks.Values.Where(t => t.Alert == null).Min(t => t.OverSince) + rule.Set.ForSeconds * 1000L : null;
        }
    }

    /// <returns>An alert fired, resolved or is announced again.</returns>
    /// <param name="vanished">The subject is no longer reported at all (a dropped slot, a disconnected replica): its alert ends, which is not "resolved".</param>
    bool JudgeLocked(Rule rule, AlertReading r, long now, List<MonitorAlert> notify, bool vanished = false)
    {
        var threshold = rule.Set.Threshold;
        var over = r.Over ?? (r.Value is { } v && v >= threshold);
        if (!rule.Tracks.TryGetValue(r.Subject, out var t))
        {
            if (!over) return false;
            rule.Tracks[r.Subject] = t = new Track();
        }
        var snoozed = rule.SnoozedUntil is { } until && _wall() < until;
        if (t.Alert == null)
        {
            if (!over) { rule.Tracks.Remove(r.Subject); return false; }
            t.OverSince ??= now;
            if (now - t.OverSince < rule.Set.ForSeconds * 1000L) return false;
            t.Alert = new MonitorAlert { Id = Ulid.NewId(), Kind = rule.Set.Kind, State = AlertState.Firing, FiredAt = _wall(), Message = r.Message, SessionId = r.SessionId, Silenced = snoozed };
            t.Owed = snoozed;
            _alerts.AddFirst(t.Alert);
            while (_alerts.Count > MaxAlerts) _alerts.RemoveLast();
            _log.LogInformation("Alert {Rule} fired on profile {Profile}", rule.Set.Kind, _profileId); // no names, no values
            if (!snoozed) notify.Add(t.Alert);
            return true;
        }
        var clear = r.Over is { } said ? !said : !(r.Value is { } x && x >= threshold * ClearShare);
        if (!clear)
        {
            t.ClearSince = null;
            if (!t.Owed || snoozed) return false;
            t.Owed = false;
            Replace(t, t.Alert with { Silenced = false, Message = r.Message, SessionId = r.SessionId });
            notify.Add(t.Alert);
            return true;
        }
        t.ClearSince ??= now;
        if (now - t.ClearSince < ClearHoldMs) return false;
        Replace(t, vanished
            ? t.Alert with { State = AlertState.Ended, EndedAt = _wall(), Message = $"{t.Alert.Message} The server no longer reports it." }
            : t.Alert with { State = AlertState.Resolved, EndedAt = _wall() });
        rule.Tracks.Remove(r.Subject);
        return true;
    }

    void Replace(Track t, MonitorAlert with)
    {
        if (_alerts.Find(t.Alert!) is { } node) node.Value = with;
        t.Alert = with;
    }

    bool EndLocked(Rule rule)
    {
        var any = false;
        foreach (var t in rule.Tracks.Values.Where(t => t.Alert != null))
        {
            Replace(t, t.Alert! with { State = AlertState.Ended, EndedAt = _wall() });
            any = true;
        }
        rule.Tracks.Clear();
        return any;
    }

    // ---------------------------------------------------------------- view

    MonitorAlertsResult ViewLocked()
    {
        var wall = _wall();
        return new MonitorAlertsResult
        {
            Error = _storeError,
            Alerts = [.. _alerts],
            Rules = AlertRules.All.Select(d =>
            {
                var r = _rules[d.Kind];
                var on = _enabled.Contains(d.Kind);
                var firing = r.Tracks.Values.Any(t => t.Alert != null);
                var state = !on ? AlertRuleState.Off : r.Error != null ? AlertRuleState.Error : firing ? AlertRuleState.Firing
                    : r.NoData != null ? AlertRuleState.NoData : r.Tracks.Count > 0 ? AlertRuleState.Pending : AlertRuleState.Ok;
                return new AlertRuleView
                {
                    Rule = r.Set, Unit = d.Unit, Min = d.Min, Max = d.Max, HasFor = d.HasFor, Unavailable = AlertRules.Unavailable(_engine, d.Kind),
                    State = state, Reason = on ? r.Error ?? r.NoData ?? r.Note : null, SnoozedUntil = r.SnoozedUntil is { } u && u > wall ? u : null,
                };
            }).ToArray(),
        };
    }

    /// <summary>Under the lock, so events leave in the order the states changed (Notify never blocks).</summary>
    MonitorAlertsResult SendLocked(List<MonitorAlert> notify)
    {
        var view = ViewLocked();
        _notifier.Notify("monitor.alert", new MonitorAlertEvent { ProfileId = _profileId, Alerts = view, Notify = [.. notify] });
        return view;
    }
}
