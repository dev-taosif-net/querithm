// The result memory budget across tabs (H1, H2): query tabs keep their last 3 runs and notebooks a run per cell, so many
// tabs can hold many Arrow results at once. Past the budget, the oldest runs nobody is looking at are released: older
// runs first, then (P3, performance stress 2026-11-30) the run a hidden tab shows, when that reaches the budget.

/** Arrow bytes all open results may keep before older runs in other tabs are released. */
export const RESULT_BUDGET_BYTES = 512 * 1024 * 1024;

/** A run that holds rows, as the budget sees it. */
export interface HeldRun {
  executionId: string;
  /** When it started (older runs go first). */
  startedAt: number;
  /** Arrow bytes its result sets keep alive. */
  bytes: number;
  /** False for runs that must stay: the active or a visible tab's, a running one, pinned or compared, with unsaved edits. */
  releasable: boolean;
}

/**
 * The runs to release, oldest first, until `total` (every result held, releasable or not) fits in `budget`. Runs
 * without rows are skipped: releasing them frees nothing. Nothing when the total already fits.
 */
export function runsToRelease(runs: readonly HeldRun[], total: number, budget = RESULT_BUDGET_BYTES): string[] {
  if (total <= budget) return [];
  const out: string[] = [];
  let left = total;
  for (const r of [...runs].filter((x) => x.releasable && x.bytes > 0).sort((a, b) => a.startedAt - b.startedAt)) {
    if (left <= budget) break;
    out.push(r.executionId);
    left -= r.bytes;
  }
  return out;
}

/** "512 MB" for the notice. */
export const budgetText = (budget = RESULT_BUDGET_BYTES) => `${Math.round(budget / (1024 * 1024)).toLocaleString()} MB`;
