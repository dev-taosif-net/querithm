// The regression rule of the benchmark's times (§14): which of a run's metrics got worse than in the runs before it.

/**
 * Each metric against the latest earlier run on the same hardware that has it: over 20 % more fails, except while it is
 * under half its target (noise). An `exact` metric is no time: completion/baseline.mjs holds it to a committed baseline.
 */
export function findRegressions(results, cur, earlier) {
  const out = [];
  const same = (j) => j.cpu === cur.cpu && j.cores === cur.cores;
  for (const [id, r] of Object.entries(results)) {
    if (!r?.metric || r.exact || !Number.isFinite(r.value)) continue;
    const old = earlier.filter(same).map((j) => j.results?.[id]).filter((o) => o?.value != null).at(-1);
    if (old?.value && r.value > old.value * 1.2 && r.value > r.target * 0.5) out.push({ id, metric: r.metric, unit: r.unit, from: old.value, to: r.value });
  }
  return out;
}
