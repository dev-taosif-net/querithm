using Querithm.Contract;
using Querithm.Core.Store;

namespace Querithm.Core.Monitoring;

/// <summary>The alert rules a user changed, per profile (store.db, v17): numbers only. Deleted with their profile.</summary>
public sealed class AlertRuleStore(LocalStore store)
{
    /// <summary>Rows this build does not know or cannot accept (a newer build's) are left out, so those rules keep their defaults.</summary>
    public AlertRule[] Load(string profileId)
    {
        using var c = store.Open();
        using var cmd = c.Cmd("SELECT rule, enabled, threshold, for_s FROM monitor_alert_rule WHERE profile_id = $p", null, ("$p", profileId));
        using var r = cmd.ExecuteReader();
        var list = new List<AlertRule>();
        while (r.Read())
        {
            if (!EnumText.TryParse<AlertRuleKind>(r.GetString(0), out var kind)) continue;
            var rule = new AlertRule { Kind = kind, Enabled = r.Bool(1), Threshold = r.GetDouble(2), ForSeconds = r.GetInt32(3) };
            if (AlertRules.Invalid(rule) == null) list.Add(AlertRules.Normalize(rule));
        }
        return [.. list];
    }

    public void Save(string profileId, IReadOnlyList<AlertRule> rules)
    {
        using var c = store.Open();
        using var tx = c.BeginTransaction(deferred: false);
        foreach (var r in rules)
        {
            using var cmd = c.Cmd("""
                INSERT INTO monitor_alert_rule (profile_id, rule, enabled, threshold, for_s, updated_at) VALUES ($p, $r, $e, $t, $f, $u)
                ON CONFLICT(profile_id, rule) DO UPDATE SET enabled = $e, threshold = $t, for_s = $f, updated_at = $u
                """, tx, ("$p", profileId), ("$r", EnumText.Of(r.Kind)), ("$e", r.Enabled ? 1 : 0), ("$t", r.Threshold), ("$f", r.ForSeconds), ("$u", Time.NowMs()));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
