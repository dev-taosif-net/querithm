// The regression rule of the benchmark (§14): which of a run's metrics got worse than in the runs before it.

/**
 * A measured time is compared with the latest earlier run on the same hardware that has it: over 20 % more fails, except
 * while it is under half its target (noise). An `exact` metric (the completion corpus: the same commit gives the same
 * number on every machine) has no noise and needs no hardware: it is compared with the latest earlier run of the same
 * `corpus`, and 20 % more fails — the value is always the bad part (the share of misses, not of hits), so a drop from
 * 90 % to 88 % right is 10 % → 12 % misses and fails. From 0 any growth fails. Its `parts` (one per engine) are held to
 * the same rule, so one engine's loss does not hide in the sum.
 */
export function findRegressions(results, cur, earlier) {
  const out = [];
  const same = (j) => j.cpu === cur.cpu && j.cores === cur.cores;
  const worse = (value, before) => value > before * 1.2;
  for (const [id, r] of Object.entries(results)) {
    if (!r?.metric || !Number.isFinite(r.value)) continue;
    if (r.exact) {
      const old = earlier.map((j) => j.results?.[id]).filter((o) => o?.value != null && o.corpus === r.corpus).at(-1);
      if (!old) continue;
      if (worse(r.value, old.value)) out.push({ id, metric: r.metric, unit: r.unit, from: old.value, to: r.value });
      for (const [part, value] of Object.entries(r.parts ?? {})) {
        const before = old.parts?.[part];
        if (Number.isFinite(value) && Number.isFinite(before) && worse(value, before)) out.push({ id: `${id} ${part}`, metric: r.metric, unit: r.unit, from: before, to: value });
      }
      continue;
    }
    const old = earlier.filter(same).map((j) => j.results?.[id]).filter((o) => o?.value != null).at(-1);
    // Noise floor: changes on values still under half their target are not regressions.
    if (old?.value && worse(r.value, old.value) && r.value > r.target * 0.5) out.push({ id, metric: r.metric, unit: r.unit, from: old.value, to: r.value });
  }
  return out;
}
