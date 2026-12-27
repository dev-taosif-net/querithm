using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Monitoring;
using Querithm.Core.Store;
using Querithm.Providers.Postgres;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>Local alerts (B9) and server health levels (B8): the state machine, the rules table, and the monitor feeding them on a fake clock.</summary>
public class MonitorAlertsTests
{
    static readonly Engine[] MonitorEngines = [Engine.Mssql, Engine.Pg, Engine.MySql, Engine.Oracle, Engine.TiDb, Engine.ClickHouse, Engine.CockroachDb];

    sealed class Alerts
    {
        public CapturingNotifier Notifier { get; } = new();
        public long Wall = 1_000_000;
        public long Now;
        public ProfileAlerts P { get; }

        public Alerts(Engine engine = Engine.Mssql, AlertRuleStore? store = null, params AlertRule[] rules)
        {
            P = new ProfileAlerts("p", engine, Notifier, Log.Null, store, () => Wall);
            if (rules.Length > 0) P.SetRules(rules);
        }

        public void Pass(long ms) { Now += ms; Wall += ms; }
        public void Read(AlertRuleKind kind, params (string Subject, double Value)[] values) =>
            P.Observe(kind, Now, () => new AlertInput([.. values.Select(v => new AlertReading(v.Subject, v.Value, $"{v.Subject}={v.Value}"))]));
        public MonitorAlert[] Told => [.. Notifier.Of<MonitorAlertEvent>().SelectMany(e => e.Notify)];
        public AlertRuleView View(AlertRuleKind kind) => P.Current().Rules.Single(r => r.Rule.Kind == kind);
    }

    static AlertRule Cpu(double threshold = 90, int forS = 60) => new() { Kind = AlertRuleKind.Cpu, Enabled = true, Threshold = threshold, ForSeconds = forS };

    // ---- transitions ----

    [Fact]
    public void AL10_a_value_over_the_threshold_is_pending_then_fires_once_and_resolves_only_under_80_percent_for_10_seconds()
    {
        var a = new Alerts(rules: Cpu());
        a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Equal(AlertRuleState.Pending, a.View(AlertRuleKind.Cpu).State);
        a.Pass(59_000); a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Empty(a.Told);
        a.Pass(1_000); a.Read(AlertRuleKind.Cpu, ("", 96));
        Assert.Equal(AlertState.Firing, Assert.Single(a.Told).State);
        // Around the threshold: still the same episode.
        foreach (var v in new[] { 89.0, 91, 73, 90 }) { a.Pass(5_000); a.Read(AlertRuleKind.Cpu, ("", v)); }
        Assert.Single(a.Told);
        Assert.Equal(AlertRuleState.Firing, a.View(AlertRuleKind.Cpu).State);
        a.Pass(2_000); a.Read(AlertRuleKind.Cpu, ("", 71.9));        // under 72 = 80 % of 90 …
        a.Pass(9_000); a.Read(AlertRuleKind.Cpu, ("", 10));
        Assert.Equal(AlertState.Firing, a.P.Current().Alerts[0].State);
        a.Pass(1_000); a.Read(AlertRuleKind.Cpu, ("", 10));          // … for 10 s
        var done = Assert.Single(a.P.Current().Alerts);
        Assert.Equal(AlertState.Resolved, done.State);
        Assert.NotNull(done.EndedAt);
        // The next episode is a new alert and is told again.
        a.Read(AlertRuleKind.Cpu, ("", 99)); a.Pass(60_000); a.Read(AlertRuleKind.Cpu, ("", 99));
        Assert.Equal(2, a.Told.Length);
        Assert.NotEqual(a.Told[0].Id, a.Told[1].Id);
    }

    [Fact]
    public void AL11_a_dip_before_the_waiting_time_is_over_starts_it_again()
    {
        var a = new Alerts(rules: Cpu());
        a.Read(AlertRuleKind.Cpu, ("", 95)); a.Pass(50_000); a.Read(AlertRuleKind.Cpu, ("", 80)); a.Pass(1_000);
        a.Read(AlertRuleKind.Cpu, ("", 95)); a.Pass(50_000); a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Empty(a.Told);
    }

    [Fact]
    public void AL12_missing_data_neither_fires_nor_resolves_and_a_wait_must_be_seen_in_full()
    {
        var a = new Alerts(rules: Cpu());
        a.Read(AlertRuleKind.Cpu, ("", 95)); a.Pass(30_000);
        a.P.NoData(AlertRuleKind.Cpu, "timed out"); a.Pass(40_000);
        a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Empty(a.Told); // 60 s passed, but not 60 s of readings
        a.Pass(60_000); a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Single(a.Told);
        a.P.NoData(AlertRuleKind.Cpu, "timed out"); a.Pass(600_000);
        var v = a.View(AlertRuleKind.Cpu);
        Assert.Equal((AlertRuleState.Firing, "timed out"), (v.State, v.Reason));
        a.P.Observe(AlertRuleKind.Cpu, a.Now, () => AlertInput.Missing("hidden"));
        Assert.Equal("hidden", a.View(AlertRuleKind.Cpu).Reason);
        Assert.Equal(AlertState.Firing, a.P.Current().Alerts[0].State);
    }

    [Fact]
    public void AL13_each_subject_has_its_own_episode_and_one_that_disappears_ends()
    {
        var a = new Alerts(rules: new AlertRule { Kind = AlertRuleKind.LogSpace, Enabled = true, Threshold = 90 });
        a.Read(AlertRuleKind.LogSpace, ("a", 95), ("b", 10));
        a.Pass(30_000); a.Read(AlertRuleKind.LogSpace, ("a", 95), ("b", 92));
        Assert.Equal(["a=95", "b=92"], a.Told.Select(t => t.Message));
        a.Pass(30_000); a.Read(AlertRuleKind.LogSpace, ("b", 95)); // a was dropped
        a.Pass(30_000); a.Read(AlertRuleKind.LogSpace, ("b", 95));
        Assert.Equal(AlertState.Ended, a.P.Current().Alerts.Single(x => x.Message.StartsWith("a=95 ", StringComparison.Ordinal)).State); // gone, not known to be well
        Assert.Equal(AlertState.Firing, a.P.Current().Alerts.Single(x => x.Message == "b=92").State);
    }

    [Fact]
    public void AL14_snoozed_alerts_are_listed_but_not_told_and_one_still_firing_afterwards_is_told_once()
    {
        var a = new Alerts(rules: Cpu(forS: 0));
        a.P.Snooze(AlertRuleKind.Cpu, 10);
        a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Empty(a.Told);
        Assert.True(Assert.Single(a.P.Current().Alerts).Silenced);
        Assert.NotNull(a.View(AlertRuleKind.Cpu).SnoozedUntil);
        a.Pass(10 * 60_000); a.Read(AlertRuleKind.Cpu, ("", 97));
        Assert.Equal("=97", Assert.Single(a.Told).Message);
        Assert.Null(a.View(AlertRuleKind.Cpu).SnoozedUntil);
        a.Pass(2_000); a.Read(AlertRuleKind.Cpu, ("", 97));
        Assert.Single(a.Told);
        // Snoozed while it fires: told again after the snooze; resolved meanwhile: never.
        a.P.Snooze(AlertRuleKind.Cpu, 1);
        a.Read(AlertRuleKind.Cpu, ("", 1)); a.Pass(10_000); a.Read(AlertRuleKind.Cpu, ("", 1));
        a.Pass(60_000); a.Read(AlertRuleKind.Cpu, ("", 1));
        Assert.Single(a.Told);
        // Ended by hand while it fires: no second message.
        a.Read(AlertRuleKind.Cpu, ("", 99));
        a.P.Snooze(AlertRuleKind.Cpu, 5); a.P.Snooze(AlertRuleKind.Cpu, 0);
        a.Pass(2_000); a.Read(AlertRuleKind.Cpu, ("", 99));
        Assert.Equal(2, a.Told.Length);
    }

    [Fact]
    public void AL15_a_rule_that_throws_is_marked_failed_and_the_others_go_on()
    {
        var a = new Alerts(rules: [Cpu(forS: 0), new AlertRule { Kind = AlertRuleKind.LogSpace, Enabled = true, Threshold = 90 }]);
        a.P.Observe(AlertRuleKind.Cpu, 0, () => throw new InvalidOperationException("SELECT secret"));
        a.Read(AlertRuleKind.LogSpace, ("a", 99));
        Assert.Equal(AlertRuleState.Error, a.View(AlertRuleKind.Cpu).State);
        Assert.DoesNotContain("secret", a.View(AlertRuleKind.Cpu).Reason);
        Assert.Equal(AlertRuleKind.LogSpace, Assert.Single(a.Told).Kind);
        a.Read(AlertRuleKind.Cpu, ("", 99)); // works again
        Assert.Equal(AlertRuleState.Firing, a.View(AlertRuleKind.Cpu).State);
    }

    [Fact]
    public void AL16_the_list_keeps_the_newest_100_and_a_rule_follows_at_most_50_subjects()
    {
        var a = new Alerts(rules: new AlertRule { Kind = AlertRuleKind.LogSpace, Enabled = true, Threshold = 50 });
        a.Read(AlertRuleKind.LogSpace, [.. Enumerable.Range(0, 80).Select(i => ($"db{i}", 50.0 + i / 2.0))]);
        Assert.Equal(ProfileAlerts.MaxSubjects, a.P.Current().Alerts.Length);
        Assert.Contains(a.P.Current().Alerts, x => x.Message.StartsWith("db79=", StringComparison.Ordinal)); // the worst ones
        for (var round = 0; round < 4; round++)
        {
            a.Read(AlertRuleKind.LogSpace); a.Pass(10_000); a.Read(AlertRuleKind.LogSpace);
            a.Read(AlertRuleKind.LogSpace, [.. Enumerable.Range(0, 40).Select(i => ($"r{round}-{i}", 99.0))]);
        }
        Assert.Equal(ProfileAlerts.MaxAlerts, a.P.Current().Alerts.Length);
        Assert.StartsWith("r3-", a.P.Current().Alerts[0].Message);
    }

    [Fact]
    public void AL17_switching_a_rule_off_ends_its_alert_and_bad_rules_are_refused()
    {
        var a = new Alerts(rules: Cpu(forS: 0));
        a.Read(AlertRuleKind.Cpu, ("", 99));
        a.P.SetRules([Cpu(forS: 0) with { Enabled = false }]);
        Assert.Equal(AlertState.Ended, Assert.Single(a.P.Current().Alerts).State);
        a.Read(AlertRuleKind.Cpu, ("", 99));
        Assert.Single(a.P.Current().Alerts);
        string Code(params AlertRule[] r) => Assert.Throws<QuerithmException>(() => a.P.SetRules(r)).Code;
        Assert.Equal("invalid", Code(Cpu(threshold: 101)));
        Assert.Equal("invalid", Code(Cpu(threshold: double.NaN)));
        Assert.Equal("invalid", Code(Cpu(forS: -1)));
        Assert.Equal("invalid", Code(Cpu(forS: 3_601)));
        Assert.Equal("invalid", Code(Cpu(), Cpu()));
        Assert.Equal("invalid", Code(new AlertRule { Kind = (AlertRuleKind)99 }));
        Assert.Equal("unsupported", Code(new AlertRule { Kind = AlertRuleKind.TransactionIdAge, Enabled = true, Threshold = 1e9 }));
        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => a.P.Snooze(AlertRuleKind.Cpu, 1_441)).Code);
        Assert.Equal("invalid", Assert.Throws<QuerithmException>(() => a.P.Snooze((AlertRuleKind)99, 1)).Code);
    }

    [Fact]
    public void AL36_dropping_the_last_slot_ends_its_alert_and_an_unread_database_keeps_its_own()
    {
        var a = new Alerts(Engine.Pg, rules: new AlertRule { Kind = AlertRuleKind.ReplicationSlot, Enabled = true, Threshold = 1L << 30 });
        void Health(params HealthSample[] s) => a.P.Observe(AlertRuleKind.ReplicationSlot, a.Now, () => AlertReadings.Health(AlertRuleKind.ReplicationSlot, s));
        Health(PostgresHealth.Slot("s", "physical", false, "extended", null, 12L << 30));
        Assert.Single(a.Told);
        for (var i = 0; i < 2; i++) { a.Pass(30_000); Health(new HealthSample(HealthKind.ReplicationSlot, "", null, "bytes", "The server has no replication slots.", HealthLevel.Info)); }
        Assert.Equal(AlertState.Ended, a.P.Current().Alerts[0].State);
        Assert.EndsWith("no longer reports it.", a.P.Current().Alerts[0].Message);
        Assert.Equal((AlertRuleState.Ok, "The server has no replication slots."), (a.View(AlertRuleKind.ReplicationSlot).State, a.View(AlertRuleKind.ReplicationSlot).Reason));

        var q = new Alerts(rules: new AlertRule { Kind = AlertRuleKind.QueryStoreReadOnly, Enabled = true });
        void Stores(params QueryStoreDatabase[] d) { q.P.Observe(AlertRuleKind.QueryStoreReadOnly, q.Now, () => AlertReadings.QueryStores(d)); q.Pass(300_000); }
        QueryStoreDatabase Sales(QueryStoreState state, bool stopped) => new() { Name = "Sales", State = state, StoppedCollecting = stopped, Reason = "x" };
        var other = new QueryStoreDatabase { Name = "Other", State = QueryStoreState.ReadWrite };
        Stores(Sales(QueryStoreState.ReadOnly, true), other);
        for (var i = 0; i < 3; i++) Stores(Sales(QueryStoreState.NotChecked, false), other);
        Assert.Equal(AlertState.Firing, q.P.Current().Alerts.Single().State);
        Stores(Sales(QueryStoreState.Inaccessible, false));
        Assert.Equal("x", q.View(AlertRuleKind.QueryStoreReadOnly).Reason); // nothing could be read: no data, not "ok"
        Assert.Single(q.Told);
    }

    [Fact]
    public void AL37_waiting_and_a_snooze_that_ran_out_are_sent_when_they_change_not_only_when_something_fires()
    {
        var a = new Alerts(rules: Cpu());
        AlertRuleView Sent() => a.Notifier.Of<MonitorAlertEvent>().Last().Alerts.Rules.Single(r => r.Rule.Kind == AlertRuleKind.Cpu);
        a.Read(AlertRuleKind.Cpu, ("", 10));
        Assert.Equal(AlertRuleState.Ok, Sent().State);
        a.Pass(2_000); a.Read(AlertRuleKind.Cpu, ("", 95));
        Assert.Equal(AlertRuleState.Pending, Sent().State);
        a.Pass(2_000); a.Read(AlertRuleKind.Cpu, ("", 20));
        Assert.Equal(AlertRuleState.Ok, Sent().State);
        a.P.Snooze(AlertRuleKind.Cpu, 1);
        Assert.NotNull(Sent().SnoozedUntil);
        a.Pass(60_000); a.Read(AlertRuleKind.Cpu, ("", 20));
        Assert.Null(Sent().SnoozedUntil);
        var events = a.Notifier.Of<MonitorAlertEvent>().Count();
        a.Pass(2_000); a.Read(AlertRuleKind.Cpu, ("", 21));
        Assert.Equal(events, a.Notifier.Of<MonitorAlertEvent>().Count()); // nothing changed: nothing is sent
    }

    // ---- store ----

    [Fact]
    public void AL18_rules_are_kept_per_profile_bad_stored_rows_fall_back_to_defaults_and_go_with_the_profile()
    {
        var db = LocalStore.InMemory();
        var store = new AlertRuleStore(db);
        store.Save("p", [Cpu(threshold: 80, forS: 5), new AlertRule { Kind = AlertRuleKind.ConnectionLost, Enabled = true, ForSeconds = 10 }]);
        using (var c = db.Open())
            c.Cmd("INSERT INTO monitor_alert_rule VALUES ('p', 'fromTheFuture', 1, 1, 0, 0), ('p', 'logSpace', 1, 9999, 0, 0)").ExecuteNonQuery();
        var a = new Alerts(store: store);
        Assert.Equal([AlertRuleKind.Cpu, AlertRuleKind.ConnectionLost], a.P.Enabled.Order());
        Assert.Equal((80.0, 5), (a.View(AlertRuleKind.Cpu).Rule.Threshold, a.View(AlertRuleKind.Cpu).Rule.ForSeconds));
        Assert.Empty(new ProfileAlerts("other", Engine.Mssql, a.Notifier, Log.Null, store).Enabled);
        new ProfileStore(db).Delete("p");
        Assert.Empty(store.Load("p"));
    }

    [Fact]
    public void AL19_a_store_that_cannot_be_read_runs_no_rule_and_says_so()
    {
        var db = LocalStore.InMemory();
        using (var c = db.Open()) c.Cmd("DROP TABLE monitor_alert_rule").ExecuteNonQuery();
        var a = new Alerts(store: new AlertRuleStore(db));
        Assert.Empty(a.P.Enabled);
        Assert.Contains("could not be read", a.P.Current().Error);
        Assert.ThrowsAny<Exception>(() => a.P.SetRules([Cpu()])); // the failed write reaches the user
        Assert.Empty(a.P.Enabled);                                // and nothing half-applied runs
    }

    [Fact]
    public void AL53_a_change_of_one_field_keeps_what_another_tab_stored_in_the_others()
    {
        var store = new AlertRuleStore(LocalStore.InMemory());
        var a = new Alerts(store: store);
        a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, Enabled = true }]);
        a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, Threshold = 77 }]);
        var after = a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, ForSeconds = 9 }]);
        Assert.Equal(new AlertRule { Kind = AlertRuleKind.Cpu, Enabled = true, Threshold = 77, ForSeconds = 9 }, after.Rules.Single(r => r.Rule.Kind == AlertRuleKind.Cpu).Rule);
        Assert.Equal(after.Rules.Single(r => r.Rule.Kind == AlertRuleKind.Cpu).Rule, store.Load("p").Single(r => r.Kind == AlertRuleKind.Cpu));
        // One request may name a rule twice: both of its changes count.
        a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, Threshold = 66 }, new AlertRuleChange { Kind = AlertRuleKind.Cpu, ForSeconds = 4 }]);
        Assert.Equal((66.0, 4), (a.View(AlertRuleKind.Cpu).Rule.Threshold, a.View(AlertRuleKind.Cpu).Rule.ForSeconds));
        // Many at once, from both: every field ends as its own last change left it.
        Parallel.For(0, 40, i => a.P.ChangeRules([i % 2 == 0 ? new AlertRuleChange { Kind = AlertRuleKind.Cpu, Threshold = 55 } : new AlertRuleChange { Kind = AlertRuleKind.Cpu, ForSeconds = 3 }]));
        Assert.Equal((true, 55.0, 3), (a.View(AlertRuleKind.Cpu).Rule.Enabled, a.View(AlertRuleKind.Cpu).Rule.Threshold, a.View(AlertRuleKind.Cpu).Rule.ForSeconds));
        Assert.Throws<QuerithmException>(() => a.P.ChangeRules([new AlertRuleChange { Kind = (AlertRuleKind)99, Enabled = true }]));
        Assert.Throws<QuerithmException>(() => a.P.ChangeRules([null!]));
    }

    [Fact]
    public void AL54_a_change_is_not_saved_over_rules_that_could_not_be_read()
    {
        var db = LocalStore.InMemory();
        using (var c = db.Open()) c.Cmd("ALTER TABLE monitor_alert_rule RENAME TO away").ExecuteNonQuery();
        var a = new Alerts(store: new AlertRuleStore(db));
        using (var c = db.Open()) c.Cmd("CREATE TABLE monitor_alert_rule (x INT)").ExecuteNonQuery();
        var e = Assert.Throws<QuerithmException>(() => a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, Enabled = true }]));
        Assert.Equal("storeUnavailable", e.Code);
        Assert.Empty(a.P.Enabled);
        // The store answers again: the change goes on top of what it held.
        using (var c = db.Open()) c.Cmd("DROP TABLE monitor_alert_rule; ALTER TABLE away RENAME TO monitor_alert_rule").ExecuteNonQuery();
        new AlertRuleStore(db).Save("p", [Cpu(threshold: 80, forS: 5)]);
        // A refused change says that the stored rules run now.
        var events = a.Notifier.Of<MonitorAlertEvent>().Count();
        Assert.Throws<QuerithmException>(() => a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, Threshold = -5 }]));
        Assert.True(a.Notifier.Of<MonitorAlertEvent>().Count() > events);
        Assert.Contains(AlertRuleKind.Cpu, a.P.Enabled);
        Assert.Null(a.P.Current().Error);
        a.P.ChangeRules([new AlertRuleChange { Kind = AlertRuleKind.Cpu, ForSeconds = 7 }]);
        Assert.Equal((true, 80.0, 7), (a.View(AlertRuleKind.Cpu).Rule.Enabled, a.View(AlertRuleKind.Cpu).Rule.Threshold, a.View(AlertRuleKind.Cpu).Rule.ForSeconds));
    }

    // ---- rules per engine ----

    [Fact]
    public void AL20_every_engine_with_a_monitor_has_a_verdict_for_every_rule_and_they_are_all_off_by_default()
    {
        Assert.Equal(Enum.GetValues<AlertRuleKind>().Order(), AlertRules.All.Select(d => d.Kind).Order());
        foreach (var engine in MonitorEngines)
            foreach (var d in AlertRules.All)
            {
                var why = AlertRules.Unavailable(engine, d.Kind);
                Assert.True(why == null || (why.Length > 20 && !why.Contains("no activity monitor")), $"{engine} {d.Kind}: {why}");
                Assert.False(AlertRules.Default(d.Kind).Enabled);
                Assert.Null(AlertRules.Invalid(AlertRules.Default(d.Kind)));
            }
        string[] Has(Engine e) => [.. AlertRules.All.Where(d => AlertRules.Unavailable(e, d.Kind) == null).Select(d => d.Kind.ToString())];
        Assert.Equal(["BlockedSession", "IdleHeadBlocker", "Cpu", "Deadlock", "ReplicaLag", "LogSpace", "QueryStoreReadOnly", "ConnectionLost"], Has(Engine.Mssql));
        Assert.Equal(["BlockedSession", "IdleHeadBlocker", "Deadlock", "ReplicaLag", "ReplicationSlot", "TransactionIdAge", "ConnectionLost"], Has(Engine.Pg));
        Assert.Equal(["BlockedSession", "IdleHeadBlocker", "Deadlock", "ConnectionLost"], Has(Engine.MySql));
        Assert.Equal(["BlockedSession", "IdleHeadBlocker", "Cpu", "ConnectionLost"], Has(Engine.Oracle));
        Assert.Equal(["BlockedSession", "IdleHeadBlocker", "Deadlock", "ConnectionLost"], Has(Engine.TiDb));
        Assert.Equal(["ConnectionLost"], Has(Engine.ClickHouse));
        Assert.Equal(["BlockedSession", "ConnectionLost"], Has(Engine.CockroachDb)); // its rows carry no idle time
    }

    // ---- readings ----

    static ActivityRow Row(long id, long? waitMs = null, long[]? by = null, string status = "running", int tx = 0, long? idleMs = null) => new()
    {
        Key = new SessionKey { Id = id, Instance = FakeActivity.Inst(id) }, Status = status, BlockedBy = by ?? [], WaitMs = waitMs, OpenTx = tx, StateChangeMs = idleMs, IsUserSession = true,
        Login = "alice", Host = "ws-42", Program = "payroll",
    };

    [Fact]
    public void AL21_readings_name_sessions_by_number_and_never_by_login_host_program_or_text()
    {
        ActivityRow[] rows = [Row(51, status: "sleeping", tx: 1, idleMs: 65_000), Row(52, 64_000, [51]), Row(53, 12_000, [52])];
        var blocked = Assert.Single(AlertReadings.Blocked(rows).Readings);
        Assert.Equal((64.0, 52L), (blocked.Value!.Value, blocked.SessionId!.Value));
        Assert.Equal("Session 52 has been blocked by session 51 for 1 min 4 s (2 blocked sessions).", blocked.Message);
        var head = Assert.Single(AlertReadings.IdleHeads(rows).Readings);
        Assert.Equal("Session 51 blocks 2 sessions and has been idle with an open transaction for 1 min 5 s.", head.Message);
        foreach (var m in new[] { blocked.Message, head.Message })
            foreach (var secret in new[] { "alice", "ws-42", "payroll" }) Assert.DoesNotContain(secret, m);
        Assert.Empty(AlertReadings.IdleHeads([Row(51, status: "sleeping", tx: 1, idleMs: 65_000)]).Readings); // blocks nobody
        Assert.NotNull(AlertReadings.IdleHeads([Row(51, status: "sleeping", tx: 1), Row(52, 9_000, [51])]).NoData);
        Assert.NotNull(AlertReadings.Blocked([Row(52, null, [51])]).NoData);                                   // waiting, for nobody knows how long
        Assert.Empty(AlertReadings.Blocked([Row(52)]).Readings);
        // Nothing blocked among the sessions this login may see is not "nothing is blocked".
        Assert.True(AlertReadings.Blocked([Row(52)], "needs VIEW") is { Blind: true, Note: "needs VIEW", Readings.Count: 0 });
        Assert.True(AlertReadings.IdleHeads([Row(52)], "needs VIEW") is { Blind: true, Note: "needs VIEW" });
        Assert.Single(AlertReadings.Blocked(rows, "needs VIEW").Readings);
    }

    [Fact]
    public void AL22_health_readings_count_a_lost_slot_as_over_and_an_unconfigured_feature_as_no_data()
    {
        var lost = PostgresHealth.Slot("s1", "logical", false, "lost", null, null);
        var small = PostgresHealth.Slot("s2", "physical", true, "reserved", null, 1024);
        var r = AlertReadings.Health(AlertRuleKind.ReplicationSlot, [lost, small]).Readings;
        Assert.True(r.Single(x => x.Subject == "s1").Over);
        Assert.Null(r.Single(x => x.Subject == "s2").Over);
        var none = AlertReadings.Health(AlertRuleKind.ReplicaLag, [new HealthSample(HealthKind.ReplicaLag, "", null, "ms", "No standby is connected to this server.", HealthLevel.Info)]);
        Assert.Null(none.NoData);
        Assert.Contains("No standby", none.Note);
        Assert.Equal("denied", AlertReadings.Health(AlertRuleKind.ReplicaLag, [new HealthSample(HealthKind.ReplicaLag, "", null, "ms", "denied")]).NoData);
        var mixed = AlertReadings.Health(AlertRuleKind.LogSpace, [new HealthSample(HealthKind.LogSpace, "a", 50, "percent"), new HealthSample(HealthKind.LogSpace, "b", null, "percent", "not known", HealthLevel.Info)]);
        Assert.Equal((1, "b"), (mixed.Readings.Count, Assert.Single(mixed.Unread!)));
        Assert.Contains("1 could not be checked", mixed.Note);
        var lag = AlertReadings.Health(AlertRuleKind.ReplicaLag, [new HealthSample(HealthKind.ReplicaLag, "n2 / app", 61_000, "ms")]);
        Assert.Equal((61.0, "Replica n2 / app is 1 min 1 s behind."), (lag.Readings[0].Value!.Value, lag.Readings[0].Message));
    }

    // ---- health levels and provider samples ----

    [Theory]
    [InlineData(HealthKind.ReplicaLag, 29_999, HealthLevel.Ok)]
    [InlineData(HealthKind.ReplicaLag, 30_000, HealthLevel.Warning)]
    [InlineData(HealthKind.ReplicaLag, 300_000, HealthLevel.Critical)]
    [InlineData(HealthKind.TransactionIdAge, 500_000_000, HealthLevel.Warning)]
    [InlineData(HealthKind.TransactionIdAge, 1_500_000_000, HealthLevel.Critical)]
    [InlineData(HealthKind.LogSpace, 79.9, HealthLevel.Ok)]
    [InlineData(HealthKind.LogSpace, 80, HealthLevel.Warning)]
    [InlineData(HealthKind.TempdbSpace, 95, HealthLevel.Critical)]
    [InlineData(HealthKind.ReplicationSlot, 10737418240, HealthLevel.Critical)]
    [InlineData(HealthKind.Memory, 1, HealthLevel.Warning)]
    [InlineData(HealthKind.Maintenance, 99, HealthLevel.Info)]
    public void HE10_levels_follow_the_documented_thresholds(HealthKind kind, double value, HealthLevel level) =>
        Assert.Equal(level, HealthRules.Level(new HealthSample(kind, "x", value, "")));

    [Fact]
    public void HE11_no_value_is_unknown_never_ok_and_the_worst_cards_come_first_within_the_cap()
    {
        Assert.Equal(HealthLevel.Unknown, HealthRules.Level(new HealthSample(HealthKind.LogSpace, "x", null, "percent", "denied")));
        var (cards, total) = HealthRules.Cards([new(HealthKind.LogSpace, "ok", 1, "percent"), new(HealthKind.DatabaseState, "sus", null, "count", "SUSPECT", HealthLevel.Critical),
            new(HealthKind.LogSpace, "full", 99, "percent"), new(HealthKind.LogSpace, "high", 85, "percent")], 3);
        Assert.Equal(4, total);
        Assert.Equal(["full", "sus", "high"], cards.Select(c => c.Subject));
    }

    [Fact]
    public void HE12_sql_server_log_space_is_measured_against_what_the_files_can_reach()
    {
        static HealthSample Log(long size, long used, SqlServerHealth.Growth g) => SqlServerHealth.Log("db", size, used, "LOG_BACKUP", g);
        Assert.Equal(50, Log(1000, 500, new(false, false, 1000, 1_000_000)).Value);                       // fixed size
        Assert.Equal(5, Log(1000, 500, new(true, false, 10_000, 1_000_000)).Value);                        // up to its maximum
        Assert.Equal(25, Log(1000, 500, new(true, true, 1000, 1000)).Value);                               // unlimited, but the disk is nearly full
        Assert.Equal(25, Log(1000, 500, new(true, false, 10_000, 1000)).Value);                            // the disk ends before the maximum
        var unknown = Log(1000, 500, new(true, true, null, null));
        Assert.Equal((null, HealthLevel.Info), (unknown.Value, unknown.State));
        Assert.Contains("VIEW ANY DEFINITION", Log(1000, 500, new(null, false, null, null)).Note);
        Assert.Contains("LOG_BACKUP", unknown.Note);
        Assert.Equal(100, Log(1000, 1200, new(false, false, 1000, null)).Value);                            // never over 100 %
    }

    [Fact]
    public void HE13_replicas_report_lag_suspension_and_unknown_lag_as_what_they_are()
    {
        Assert.Equal(90_000, SqlServerHealth.Replica("n2", "app", "SYNCHRONIZING", "HEALTHY", false, null, 90, 10, 20).Value);
        var stopped = SqlServerHealth.Replica("n2", "app", "NOT SYNCHRONIZING", "NOT_HEALTHY", false, null, 0, null, 0); // as a real group reported it
        var suspended = SqlServerHealth.Replica("n2", "app", "NOT SYNCHRONIZING", "HEALTHY", true, "SUSPEND_FROM_USER", 5, 0, 0);
        Assert.Equal((null, HealthLevel.Critical), (suspended.Value, suspended.State)); // the server still says "5 s behind"
        Assert.Equal((null, HealthLevel.Critical), (stopped.Value, stopped.State));
        Assert.True(Assert.Single(AlertReadings.Health(AlertRuleKind.ReplicaLag, [stopped]).Readings).Over);
        var onSecondary = SqlServerHealth.Replica("n2", "app", "SYNCHRONIZING", "HEALTHY", false, null, null, 60, 0);
        Assert.Equal(HealthLevel.Info, onSecondary.State);
        Assert.Contains("on the primary", onSecondary.Note);
        Assert.Contains("SUSPEND_FROM_USER", suspended.Note);
        // PostgreSQL: a caught-up standby of an idle primary reports no lag: that is 0, an unreported lag is not.
        Assert.Equal(0, PostgresHealth.Replica("s", "streaming", "async", null, 0, true).Value);
        Assert.Null(PostgresHealth.Replica("s", "catchup", "async", null, 5_000_000, true).Value);
        Assert.Contains("pg_read_all_stats", PostgresHealth.Replica("s", null, null, null, null, false).Note);
        Assert.Equal(0, PostgresHealth.Standby(true, true, 900_000).Value);
        Assert.Equal(900_000, PostgresHealth.Standby(false, true, 900_000).Value);
        var cutOff = PostgresHealth.Standby(true, false, 900_000); // replayed all it got, hours ago
        Assert.Equal(900_000, cutOff.Value);
        Assert.Contains("not receiving", cutOff.Note);
        Assert.Equal(HealthLevel.Critical, PostgresHealth.Slot("s", "physical", true, "unreserved", 0, 5).State);
    }

    [Theory]
    [InlineData(65536, true, "maximum size")]
    [InlineData(262144, true, "memory")]
    [InlineData(1, false, "read-only")]
    [InlineData(8, false, "secondary")]
    [InlineData(1 << 25, true, "33554432")]
    public void QS10_a_store_that_turned_read_only_says_why_and_whether_it_is_a_fault(int reason, bool stopped, string says)
    {
        var d = SqlServerQueryStore.State("db", "READ_ONLY", "READ_WRITE", reason, 1, 2);
        Assert.Equal((QueryStoreState.ReadOnly, stopped), (d.State, d.StoppedCollecting));
        Assert.Contains(says, d.Reason);
        Assert.False(SqlServerQueryStore.State("db", "READ_ONLY", "READ_ONLY", 0, 1, 2).StoppedCollecting);
        Assert.True(SqlServerQueryStore.State("db", "ERROR", "READ_WRITE", 0, 1, 2).StoppedCollecting);
        Assert.False(SqlServerQueryStore.State("db", "READ_WRITE", "READ_WRITE", 0, 1, 2).StoppedCollecting);
    }

    // ---- the monitor feeding them (fake clock) ----

    static Task Sim(Func<Task> body) => Task.Run(body);

    static void Rule(MonitorServiceTests.Rig rig, string id, AlertRuleKind kind, double threshold = 0, int forS = 0) =>
        rig.Monitors.SetAlertRules(new MonitorAlertRulesParams { MonitorId = id, Rules = [new AlertRuleChange { Kind = kind, Enabled = true, Threshold = threshold, ForSeconds = forS }] });

    static MonitorAlert[] Told(MonitorServiceTests.Rig rig) => [.. rig.Notifier.Of<MonitorAlertEvent>().SelectMany(e => e.Notify)];

    [Fact]
    public Task AL30_two_monitors_on_a_profile_notify_once_and_the_second_takes_over_when_the_first_stops() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.NewSession = () => { var s = new FakeActivitySession(); s.Rows.AddRange([Row(51), Row(52, 40_000, [51])]); return s; };
        var a = rig.Start().MonitorId;
        var b = rig.Start().MonitorId;
        Rule(rig, a, AlertRuleKind.BlockedSession, 30);
        rig.Clock.Run(5_000);
        Assert.Single(Told(rig));
        await rig.Monitors.StopAsync(a);
        rig.Clock.Run(5_000);
        Assert.Single(Told(rig)); // the same episode goes on
        Assert.Equal(AlertState.Firing, rig.Monitors.Alerts(b).Alerts.Single().State);
        rig.M(b).Pause();
        await rig.Monitors.StopAsync(b);
        Assert.Equal(AlertState.Ended, rig.Notifier.Of<MonitorAlertEvent>().Last().Alerts.Alerts.Single().State); // nothing watches it any more
    });

    [Fact]
    public Task AL31_a_rule_makes_the_monitor_read_what_it_needs_while_the_pane_is_off_and_stops_when_it_is_off() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start(panes: [MonitorPane.Locks]).MonitorId;
        rig.Clock.Run(31_000);
        Assert.DoesNotContain("health", rig.Activity.Calls);
        rig.Activity.Session!.Health = [new HealthSample(HealthKind.LogSpace, "app", 96, "percent")];
        Rule(rig, id, AlertRuleKind.LogSpace, 90);
        rig.Clock.Run(31_000);
        Assert.Equal("The transaction log of app is 96% full.", Assert.Single(Told(rig)).Message);
        Assert.All(rig.Snapshots(id), s => Assert.Null(s.Health)); // the pane is off: nothing is sent for it
        rig.Monitors.SetAlertRules(new MonitorAlertRulesParams { MonitorId = id, Rules = [new AlertRuleChange { Kind = AlertRuleKind.LogSpace, Enabled = false }] });
        var reads = rig.Activity.Calls.Count(c => c == "health");
        rig.Clock.Run(120_000);
        Assert.Equal(reads, rig.Activity.Calls.Count(c => c == "health"));
    });

    [Fact]
    public Task AL32_a_lost_connection_alerts_after_its_waiting_time_holds_the_other_rules_and_resolves_once_ticks_return() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.NewSession = () => { var s = new FakeActivitySession(); s.Rows.AddRange([Row(51), Row(52, 40_000, [51])]); return s; };
        var id = rig.Start().MonitorId;
        rig.Monitors.SetAlertRules(new MonitorAlertRulesParams { MonitorId = id, Rules =
            [new AlertRuleChange { Kind = AlertRuleKind.ConnectionLost, Enabled = true, ForSeconds = 20 }, new AlertRuleChange { Kind = AlertRuleKind.BlockedSession, Enabled = true, Threshold = 30, ForSeconds = 0 }] });
        rig.Clock.Run(3_000);
        Assert.Equal(AlertRuleKind.BlockedSession, Assert.Single(Told(rig)).Kind);
        rig.Provider.OnOpen = _ => throw new InvalidOperationException("unreachable");
        rig.DropMonitorConnection();
        rig.Clock.Run(19_000);
        Assert.Single(Told(rig));
        rig.Clock.Run(3_000);
        Assert.Equal(AlertRuleKind.ConnectionLost, Told(rig)[^1].Kind);
        Assert.Equal(2, Told(rig).Length);
        var blocked = rig.Monitors.Alerts(id).Rules.Single(r => r.Rule.Kind == AlertRuleKind.BlockedSession);
        Assert.Equal(AlertRuleState.Firing, blocked.State); // neither resolved nor fired again by the loss
        Assert.Contains("not connected", blocked.Reason);
        rig.Provider.OnOpen = null;
        rig.Clock.Run(60_000);
        Assert.Equal(AlertState.Resolved, rig.Monitors.Alerts(id).Alerts.Single(x => x.Kind == AlertRuleKind.ConnectionLost).State);
        Assert.Equal(2, Told(rig).Length);
    });

    [Fact]
    public Task AL38_a_pause_starts_the_waiting_time_over_and_a_login_that_sees_only_itself_has_no_data() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.NewSession = () => new FakeActivitySession { Cpu = 95 };
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.Cpu, 90, 60);
        rig.Clock.Run(10_000);
        rig.M(id).Pause();
        Assert.Contains("paused", rig.Monitors.Alerts(id).Rules.Single(r => r.Rule.Kind == AlertRuleKind.Cpu).Reason);
        rig.Clock.Run(600_000);
        rig.M(id).Resume();
        rig.Clock.Run(50_000);
        Assert.Empty(Told(rig));
        rig.Clock.Run(15_000);
        Assert.Single(Told(rig));

        rig.Activity.Session!.Capabilities = rig.Activity.Session.Capabilities with { AllSessionsVisible = false, SessionsReason = "requires VIEW SERVER STATE" };
        Rule(rig, id, AlertRuleKind.BlockedSession, 30);
        rig.Clock.Run(2_000);
        var blocked = rig.Monitors.Alerts(id).Rules.Single(r => r.Rule.Kind == AlertRuleKind.BlockedSession);
        Assert.Equal((AlertRuleState.NoData, "requires VIEW SERVER STATE"), (blocked.State, blocked.Reason));
        // What it does see still fires, resolves and fires again: one message per episode.
        for (var episode = 1; episode <= 2; episode++)
        {
            rig.Activity.Session.Rows.AddRange([Row(51), Row(52, 40_000, [51])]);
            rig.Clock.Run(3_000);
            Assert.Equal(episode, Told(rig).Count(t => t.Kind == AlertRuleKind.BlockedSession));
            rig.Activity.Session.Rows.Clear();
            rig.Clock.Run(13_000);
            Assert.Equal(AlertState.Resolved, rig.Monitors.Alerts(id).Alerts.First(x => x.Kind == AlertRuleKind.BlockedSession).State);
            Assert.Equal(AlertRuleState.NoData, rig.Monitors.Alerts(id).Rules.Single(r => r.Rule.Kind == AlertRuleKind.BlockedSession).State);
        }
    });

    [Fact]
    public Task AL39_a_server_that_stops_answering_behind_an_open_connection_object_is_a_lost_connection() => Sim(async () =>
    {
        // ClickHouse: HTTP requests fail while DbConnection.State stays Open.
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 20);
        rig.Clock.Run(3_000);
        rig.Activity.Unreachable = ex => ex is HttpRequestException;
        rig.Provider.OnOpen = _ => throw new HttpRequestException("refused");
        rig.Activity.Session!.OnTick = (_, _) => throw new HttpRequestException("refused");
        rig.Clock.Run(25_000);
        Assert.Equal(MonitorConnectionState.Reconnecting, rig.M(id).Connection);
        Assert.Equal(AlertRuleKind.ConnectionLost, Assert.Single(Told(rig)).Kind);

        var clickHouse = new Querithm.Providers.ClickHouse.ClickHouseProvider().Activity!;
        Assert.True(clickHouse.ServerUnreachable(new InvalidOperationException("x", new HttpRequestException("refused"))));
        Assert.False(clickHouse.ServerUnreachable(new HttpRequestException("busy", null, System.Net.HttpStatusCode.ServiceUnavailable)));
        Assert.False(clickHouse.ServerUnreachable(new InvalidOperationException("x")));
        Assert.False(clickHouse.ServerUnreachable(new TaskCanceledException("limit", new HttpRequestException("reset"))));
        Assert.True(clickHouse.ConnectionNeverCloses);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a driver that closes its connection says so itself: a busy server only times out
    public Task AL40_a_server_gone_silent_is_lost_after_three_timed_out_ticks_where_the_connection_cannot_say_so(bool neverCloses) => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = neverCloses;
        var id = rig.Start().MonitorId;
        rig.Clock.Run(3_000);
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 10);
        rig.Clock.Run(1_500);
        rig.Activity.Session!.OnTick = (req, ct) =>
        {
            if (!req.Sessions && !req.Metrics) return Task.CompletedTask; // every pane backs off: ClickHouse is not asked anything
            return Never(ct);
        };
        rig.Activity.Session.OnTop = Never; // a silent server answers nothing
        NoAnswer(rig);
        rig.Provider.OnOpen = _ => neverCloses ? throw new HttpRequestException("no route") : Task.CompletedTask;
        rig.Clock.Run(9_000);
        Assert.Equal(MonitorConnectionState.Connected, rig.M(id).Connection); // one timeout: perhaps busy
        rig.Clock.Run(60_000);
        Assert.Equal(neverCloses ? 1 : 0, Told(rig).Count(t => t.Kind == AlertRuleKind.ConnectionLost));
        Assert.Equal(neverCloses, rig.Snapshots(id).Any(s => s.Connection == MonitorConnectionState.Reconnecting));
    });

    [Fact]
    public Task AL33_the_deadlocks_that_were_there_at_the_start_are_history_and_a_later_one_alerts() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        DeadlockEvent D(string id) => new() { Id = id, At = Time.NowMs(), Victims = [], Processes = [], Resources = [] };
        rig.Activity.NewSession = () => { var s = new FakeActivitySession(); s.DeadlockEvents.Add(D("old")); return s; };
        var id = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        Rule(rig, id, AlertRuleKind.Deadlock, 1);
        rig.Clock.Run(35_000);
        Assert.Empty(Told(rig));
        rig.Activity.Session!.DeadlockEvents.Add(D("new"));
        rig.Clock.Run(31_000);
        Assert.Equal("1 new deadlock.", Assert.Single(Told(rig)).Message);
    });

    [Fact]
    public Task AL33_a_report_of_two_deadlocks_counts_as_two() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        Rule(rig, id, AlertRuleKind.Deadlock, 2);
        rig.Clock.Run(35_000);
        rig.Activity.Session!.DeadlockEvents.Add(new DeadlockEvent { Id = "one", At = Time.NowMs(), Victims = [], Processes = [], Resources = [] });
        rig.Clock.Run(31_000);
        Assert.Empty(Told(rig));
        rig.Activity.Session!.DeadlockEvents.Add(new DeadlockEvent { Id = "two", At = Time.NowMs(), Victims = [], Processes = [], Resources = [], Count = 2 });
        rig.Clock.Run(31_000);
        Assert.Equal("2 new deadlocks.", Assert.Single(Told(rig)).Message);
    });

    [Fact]
    public Task AL34_a_failed_health_read_is_an_error_pane_and_no_data_for_its_rules_while_ticks_go_on() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start(panes: [MonitorPane.Sessions, MonitorPane.Health]).MonitorId;
        rig.Activity.Session!.OnHealth = _ => throw new InvalidOperationException("boom");
        Rule(rig, id, AlertRuleKind.LogSpace, 90);
        rig.Clock.Run(62_000);
        var last = rig.Snapshots(id).Last();
        Assert.Equal(PaneState.Error, last.Status.Single(s => s.Pane == MonitorPane.Health).State);
        Assert.Equal(PaneState.Ok, last.Status.Single(s => s.Pane == MonitorPane.Sessions).State);
        Assert.Equal(AlertRuleState.NoData, rig.Monitors.Alerts(id).Rules.Single(r => r.Rule.Kind == AlertRuleKind.LogSpace).State);
        // A read that never returns is cut at the job's limit.
        rig.Activity.Session.OnHealth = ct =>
        {
            var never = new TaskCompletionSource(); // resumes on the clock's thread, unlike Task.Delay
            ct.Register(() => never.TrySetCanceled(ct));
            return never.Task;
        };
        rig.Clock.Run(60_000);
        Assert.Contains("time limit", rig.Snapshots(id).Last().Status.Single(s => s.Pane == MonitorPane.Health).Reason);
    });

    [Fact]
    public Task QS11_query_store_calls_are_validated_masked_and_refused_with_the_engines_reason() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start().MonitorId;
        rig.Clock.Run(2_000);
        async Task<string> Code(Func<Task> call) => (await Assert.ThrowsAsync<QuerithmException>(call)).Code;
        Assert.Equal("unsupported", await Code(() => rig.Monitors.QueryStoreDatabasesAsync(new QueryStoreDatabasesParams { MonitorId = id })));
        QueryStoreParams P(string db = "app") => new() { MonitorId = id, Database = db };
        Assert.Equal("invalid", await Code(() => rig.Monitors.QueryStoreAsync(P(""))));
        Assert.Equal("invalid", await Code(() => rig.Monitors.QueryStoreAsync(P(new string('x', 129)))));
        Assert.Equal("invalid", await Code(() => rig.Monitors.QueryStoreAsync(P() with { OrderBy = "1; DROP TABLE x" })));
        Assert.Equal("invalid", await Code(() => rig.Monitors.QueryStoreAsync(P() with { RecentHours = 0 })));
        Assert.Equal("invalid", await Code(() => rig.Monitors.QueryStoreAsync(P() with { BaselineHours = 721 })));
        Assert.Equal("invalid", await Code(() => rig.Monitors.QueryStoreAsync(P() with { View = (QueryStoreView)9 })));
        Assert.Equal("invalid", await Code(async () => await rig.Monitors.QueryStorePlanAsync(new QueryStorePlanParams { MonitorId = id, Database = "app", PlanId = 0 })));
        Assert.Equal("notFound", await Code(() => rig.Monitors.QueryStoreAsync(P() with { MonitorId = "gone" })));
        var store = new FakeQueryStore();
        rig.Activity.Session!.QueryStore = store;
        var r = await rig.Monitors.QueryStoreAsync(P());
        Assert.Equal((60, (int?)null, "duration"), (store.Last!.RecentMinutes, store.Last.BaselineMinutes, store.Last.OrderBy));
        Assert.DoesNotContain("hunter2", Assert.Single(r.Rows).Text); // masked like every kept text
    });

    [Fact]
    public Task AL35_a_query_store_that_stopped_collecting_alerts_by_database() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.NewSession = () => new FakeActivitySession { QueryStore = new FakeQueryStore { Databases =
            [new() { Name = "app", State = QueryStoreState.ReadOnly, StoppedCollecting = true, Reason = "it reached its maximum size." }, new() { Name = "kept", State = QueryStoreState.ReadOnly }] } };
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.QueryStoreReadOnly);
        rig.Clock.Run(10_000);
        Assert.Equal("Query Store of app stopped collecting: it reached its maximum size.", Assert.Single(Told(rig)).Message);
    });

    /// <summary>A read that only its token ends; resumes on the clock's thread, unlike Task.Delay.</summary>
    static Task Never(CancellationToken ct)
    {
        var never = new TaskCompletionSource();
        ct.Register(() => never.TrySetCanceled(ct));
        return never.Task;
    }

    /// <summary>The check "is the server there at all" (SELECT 1) gets no answer either.</summary>
    static void NoAnswer(MonitorServiceTests.Rig rig) =>
        rig.Provider.Handler = async (cmd, ct) => { if (cmd.CommandText == "SELECT 1") await Never(ct); return FakeResult.None; };

    static AlertRuleView View(MonitorServiceTests.Rig rig, string id, AlertRuleKind kind) => rig.Monitors.Alerts(id).Rules.Single(r => r.Rule.Kind == kind);

    [Fact]
    public void AL41_a_reading_that_a_pause_overtook_is_refused_under_the_lock_and_changes_nothing()
    {
        var a = new Alerts(rules: Cpu(forS: 0));
        a.P.NoData(AlertRuleKind.Cpu, "The monitor is paused.");
        Assert.False(a.P.Observe(AlertRuleKind.Cpu, 0, () => new AlertInput([new AlertReading("", 95, "x")]), () => false));
        Assert.False(a.P.Observe(AlertRuleKind.Cpu, 0, () => AlertInput.Missing("stale"), () => false));
        Assert.False(a.P.Observe(AlertRuleKind.Cpu, 0, () => throw new InvalidOperationException(), () => false));
        Assert.False(a.P.NoData(AlertRuleKind.Cpu, "stale", () => false));
        Assert.Equal((AlertRuleState.NoData, "The monitor is paused."), (a.View(AlertRuleKind.Cpu).State, a.View(AlertRuleKind.Cpu).Reason));
        Assert.Empty(a.Told);
        Assert.True(a.P.Observe(AlertRuleKind.Cpu, 0, () => new AlertInput([new AlertReading("", 95, "x")]), () => true));
        Assert.Single(a.Told);
    }

    [Fact]
    public Task AL42_a_paused_monitor_without_a_connection_fires_nothing_and_waits_from_the_resume_on() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 20);
        rig.Clock.Run(3_000);
        rig.Provider.OnOpen = _ => throw new InvalidOperationException("unreachable");
        rig.DropMonitorConnection();
        rig.Clock.Run(10_000);
        Assert.Equal(AlertRuleState.Pending, View(rig, id, AlertRuleKind.ConnectionLost).State);
        rig.M(id).Pause();
        rig.Clock.Run(120_000);
        Assert.Empty(Told(rig)); // before: fired at 20 s while the pane said "Paused"
        Assert.Equal((AlertRuleState.NoData, "The monitor is paused."), (View(rig, id, AlertRuleKind.ConnectionLost).State, View(rig, id, AlertRuleKind.ConnectionLost).Reason));
        rig.M(id).Resume();
        Assert.Equal(AlertRuleState.Pending, View(rig, id, AlertRuleKind.ConnectionLost).State);
        rig.Clock.Run(18_000);
        Assert.Empty(Told(rig));
        rig.Clock.Run(3_000);
        Assert.Equal(AlertRuleKind.ConnectionLost, Assert.Single(Told(rig)).Kind);
    });

    [Fact]
    public Task AL43_a_pause_and_resume_while_the_watch_still_sleeps_keeps_one_watch() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 20);
        rig.Clock.Run(3_000);
        rig.Provider.OnOpen = _ => throw new InvalidOperationException("unreachable");
        rig.DropMonitorConnection();
        rig.Clock.Run(10_000);
        rig.M(id).Pause();
        rig.Clock.Run(1_000);
        rig.M(id).Resume();
        rig.Clock.Run(18_000);
        Assert.Empty(Told(rig)); // 20 s from the resume, not from the loss
        rig.Clock.Run(3_000);
        Assert.Single(Told(rig));
    });

    [Fact]
    public Task AL44_a_tick_that_a_pause_and_a_resume_overtook_is_not_judged() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.NewSession = () => new FakeActivitySession { Cpu = 95 };
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.Cpu, 90, 0);
        var during = 0;
        rig.Activity.Session!.OnTick = (_, _) =>
        {
            if (during++ > 0) return Task.CompletedTask;
            rig.M(id).Pause();
            rig.M(id).Resume();
            return Task.CompletedTask;
        };
        rig.Clock.Run(900); // one more tick was due at most: the one with the pause in it
        while (during == 0) rig.Clock.Run(10);
        Assert.Empty(Told(rig));
        Assert.Equal("Not read yet.", View(rig, id, AlertRuleKind.Cpu).Reason);
        rig.Clock.Run(2_000);
        Assert.Single(Told(rig));
    });

    [Fact]
    public Task AL45_deadlocks_listed_by_a_poll_that_a_pause_overtook_alert_after_the_resume_once() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var id = rig.Start(panes: [MonitorPane.Sessions, MonitorPane.Deadlocks]).MonitorId;
        Rule(rig, id, AlertRuleKind.Deadlock, 1);
        rig.Clock.Run(5_000); // the first poll: history
        rig.Activity.Session!.DeadlockEvents.Add(new DeadlockEvent { Id = "new", At = Time.NowMs(), Victims = [], Processes = [], Resources = [] });
        rig.Activity.Session.OnDeadlocks = () => { rig.M(id).Pause(); return Task.CompletedTask; };
        rig.Clock.Run(31_000);
        Assert.Empty(Told(rig));
        rig.Activity.Session.OnDeadlocks = null;
        rig.M(id).Resume();
        rig.Clock.Run(31_000);
        Assert.Equal("1 new deadlock.", Assert.Single(Told(rig)).Message);
        rig.Clock.Run(61_000);
        Assert.Single(Told(rig));
    });

    [Fact]
    public Task AL46_where_only_the_top_queries_may_be_read_they_are_the_servers_answer() => Sim(async () =>
    {
        // ClickHouse, a user with a grant on system.query_log only: its ticks ask the server nothing.
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = true;
        rig.Activity.NewSession = () => new FakeActivitySession { NoGrants = true };
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 10);
        rig.Clock.Run(12_000);
        Assert.Equal(AlertRuleState.Ok, View(rig, id, AlertRuleKind.ConnectionLost).State); // before: "Not read yet" for good

        // The server goes silent: noticed by the timeouts of that read, not by the ticks, which still end at once.
        rig.Activity.NewSession = () => new FakeActivitySession { NoGrants = true };
        rig.Activity.Session!.OnTop = Never;
        NoAnswer(rig);
        rig.Provider.OnOpen = _ => throw new HttpRequestException("no route");
        rig.Clock.Run(8_000);
        Assert.Equal(MonitorConnectionState.Connected, rig.M(id).Connection);
        rig.Clock.Run(60_000);
        Assert.Equal(MonitorConnectionState.Reconnecting, rig.M(id).Connection);
        Assert.Equal(AlertRuleKind.ConnectionLost, Assert.Single(Told(rig)).Kind);

        // Back: the alert resolves by the same read.
        rig.Provider.OnOpen = null;
        rig.Provider.Handler = (_, _) => Task.FromResult(FakeResult.None);
        rig.Clock.Run(60_000);
        Assert.Equal(AlertState.Resolved, rig.Monitors.Alerts(id).Alerts.Single().State);
        Assert.Single(Told(rig));
    });

    [Theory]
    [InlineData(true)]  // no grant but the query log
    [InlineData(false)] // every grant, only panes whose data is no answer
    public Task AL51_the_connection_lost_rule_asks_the_server_itself_where_no_open_pane_does(bool noGrants) => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = true;
        rig.Activity.NewSession = () => new FakeActivitySession { NoGrants = noGrants };
        var asked = 0;
        rig.Provider.Handler = (cmd, _) => { if (cmd.CommandText == "SELECT 1") asked++; return Task.FromResult(FakeResult.None); };
        var id = rig.Start(panes: [MonitorPane.Locks]).MonitorId;
        rig.Clock.Run(30_000);
        Assert.Equal(0, asked); // no rule, no question
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 10);
        rig.Clock.Run(12_000);
        Assert.Equal(AlertRuleState.Ok, View(rig, id, AlertRuleKind.ConnectionLost).State);
        Assert.DoesNotContain("top", rig.Activity.Calls); // the smallest question, not the query log
        NoAnswer(rig);
        if (noGrants) // the driver cuts its socket at the limit and reports that, not a cancel: no answer either
            rig.Provider.Handler = async (cmd, ct) =>
            {
                if (cmd.CommandText != "SELECT 1") return FakeResult.None;
                try { await Never(ct); } catch (OperationCanceledException) { throw new IOException("The response ended prematurely."); }
                return FakeResult.None;
            };
        rig.Activity.Session!.OnLocks = Never;
        rig.Provider.OnOpen = _ => throw new HttpRequestException("no route");
        rig.Clock.Run(60_000);
        Assert.Equal(AlertRuleKind.ConnectionLost, Assert.Single(Told(rig)).Kind);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AL52_a_refused_connection_or_sign_in_is_a_lost_connection_at_once_with_the_pane_off(bool signIn) => Sim(async () =>
    {
        // As with the pane on: only silence needs three questions without an answer.
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = true;
        rig.Activity.Unreachable = ex => ex is HttpRequestException;
        rig.Activity.NewSession = () => new FakeActivitySession { NoGrants = true };
        var (asked, refused) = (0, false);
        rig.Provider.Handler = (cmd, _) =>
        {
            if (cmd.CommandText != "SELECT 1") return Task.FromResult(FakeResult.None);
            asked++;
            return !refused ? Task.FromResult(FakeResult.None) : throw (signIn ? new FakeActivity.LoginRejectedException() : new HttpRequestException("refused"));
        };
        var id = rig.Start(panes: [MonitorPane.Locks]).MonitorId;
        Rule(rig, id, AlertRuleKind.ConnectionLost, forS: 10);
        rig.Clock.Run(12_000);
        Assert.Equal(AlertRuleState.Ok, View(rig, id, AlertRuleKind.ConnectionLost).State);
        (refused, asked) = (true, 0);
        for (var i = 0; asked == 0 && i < 30_000; i += 10) rig.Clock.Run(10);
        Assert.Equal(1, asked);
        Assert.Contains(rig.Snapshots(id), s => s.Connection == MonitorConnectionState.Reconnecting);
    });

    [Fact]
    public Task AL47_a_query_log_that_is_only_slow_is_not_a_lost_connection() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = true;
        rig.Activity.NewSession = () => new FakeActivitySession { NoGrants = true, OnTop = Never }; // over its limit every time
        var asked = 0;
        rig.Provider.Handler = (cmd, _) => { if (cmd.CommandText == "SELECT 1") asked++; return Task.FromResult(FakeResult.None); };
        var id = rig.Start().MonitorId;
        Rule(rig, id, AlertRuleKind.ConnectionLost);
        rig.Clock.Run(120_000);
        Assert.True(asked > 0);
        Assert.DoesNotContain(rig.Snapshots(id), s => s.Connection == MonitorConnectionState.Reconnecting);
        Assert.Empty(Told(rig));
        Assert.Equal(AlertRuleState.Ok, View(rig, id, AlertRuleKind.ConnectionLost).State);
    });

    [Fact]
    public Task AL48_a_tick_cut_short_for_a_kill_is_not_a_silent_server() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = true;
        var id = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        rig.Clock.Run(3_000);
        var hung = 0;
        rig.Activity.Session!.OnTick = (req, ct) => { if (!req.Sessions) return Task.CompletedTask; hung++; return Never(ct); };
        for (var kills = 0; kills < 5; kills++)
        {
            var before = hung;
            for (var i = 0; hung == before && i < 40_000; i += 100) rig.Clock.Run(100);
            Assert.True(hung > before);
            var claim = await rig.M(id).Scheduler!.PreemptAsync(1_000); // as a kill takes the connection
            Assert.NotNull(claim);
            claim.Dispose();
        }
        Assert.Equal(MonitorConnectionState.Connected, rig.M(id).Connection);
        Assert.DoesNotContain(rig.Snapshots(id), s => s.Connection == MonitorConnectionState.Reconnecting);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AL49_a_resume_starts_the_count_of_silent_ticks_again(bool pauseBetween) => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        rig.Activity.ConnectionNeverCloses = true;
        var id = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        rig.Clock.Run(3_000);
        var ended = 0;
        rig.Activity.Session!.OnTick = async (req, ct) =>
        {
            if (!req.Sessions) return;
            try { await Never(ct); } finally { ended++; }
        };
        void Until(int count) { for (var i = 0; ended < count && i < 60_000; i += 100) rig.Clock.Run(100); Assert.Equal(count, ended); }
        Until(2);
        if (pauseBetween) { rig.M(id).Pause(); rig.M(id).Resume(); }
        Until(3);
        rig.Clock.Run(10);
        Assert.Equal(!pauseBetween, rig.Snapshots(id).Any(s => s.Connection == MonitorConnectionState.Reconnecting));
    });

    [Fact]
    public Task AL50_only_the_monitor_that_feeds_the_alerts_reads_for_them_and_a_takeover_reads_at_once() => Sim(async () =>
    {
        await using var rig = new MonitorServiceTests.Rig();
        var stores = new List<FakeQueryStore>();
        rig.Activity.NewSession = () =>
        {
            var store = new FakeQueryStore();
            stores.Add(store);
            return new FakeActivitySession { QueryStore = store };
        };
        var a = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        rig.Clock.Run(1_000);
        var b = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        rig.Monitors.SetAlertRules(new MonitorAlertRulesParams { MonitorId = a, Rules =
            [new AlertRuleChange { Kind = AlertRuleKind.QueryStoreReadOnly, Enabled = true, ForSeconds = 0 }, new AlertRuleChange { Kind = AlertRuleKind.LogSpace, Enabled = true, Threshold = 90, ForSeconds = 0 }] });
        rig.Clock.Run(65_000);
        Assert.Equal((1, 0), (stores[0].StateReads, stores[1].StateReads));
        Assert.Equal(3, rig.Activity.Calls.Count(c => c == "health")); // every 30 s by one monitor, not by both
        await rig.Monitors.StopAsync(a);
        rig.Clock.Run(3_000);
        Assert.Equal(1, stores[1].StateReads); // before: up to 5 minutes later
        Assert.Equal(4, rig.Activity.Calls.Count(c => c == "health"));
        Assert.Equal(AlertRuleState.Ok, View(rig, b, AlertRuleKind.QueryStoreReadOnly).State);
        // One that fed them before, and whose own 5 minutes are not over, reads at once too.
        var c = rig.Start(panes: [MonitorPane.Sessions]).MonitorId;
        rig.Clock.Run(3_000);
        rig.M(b).Pause();
        rig.Clock.Run(3_000);
        rig.M(b).Resume();
        rig.Clock.Run(3_000);
        Assert.Equal((1, 1), (stores[1].StateReads, stores[2].StateReads)); // the third took over
        await rig.Monitors.StopAsync(c);
        rig.Clock.Run(3_000);
        Assert.Equal(2, stores[1].StateReads);
    });
}
