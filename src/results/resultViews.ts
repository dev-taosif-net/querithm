// Grid or chart per result set (Phase C1): Ctrl+1 / Ctrl+2 and the Results toolbar's toggle. The choice and the
// chart spec live in the tab, keyed by result index, so re-running the query keeps the chart.
import type { ChartSpec } from "../charts/chartSpec";
import { validateSpec } from "../charts/chartSpec";
import { useTabs, type ResultChart, type TabState } from "../store/tabs";
import { executionData } from "./model";
import { useExecutions } from "../store/executions";
import { isLatestRun, runErrors } from "./ledger";
import { stagings, stagingKey, type GridStaging } from "./staging";
import { toast } from "../store/ui";

export function setResultChart(tabId: string, resultIndex: number, patch: Partial<ResultChart>) {
  const t = useTabs.getState().tabs[tabId];
  if (!t) return;
  const cur: ResultChart = t.charts?.[resultIndex] ?? { view: "grid", spec: null };
  const next = { ...cur, ...patch };
  if (cur.view === next.view && JSON.stringify(cur.spec) === JSON.stringify(next.spec)) return;
  useTabs.getState().update(tabId, { charts: { ...t.charts, [resultIndex]: next } });
}

/** The result index of the set the Results panel shows, if any. */
export function shownResultIndex(t: TabState): number | undefined {
  const sets = t.activeExecutionId ? executionData.get(t.activeExecutionId)?.resultSets : undefined;
  if (!sets?.length) return undefined;
  return sets[Math.min(t.resultIndex ?? 0, sets.length - 1)].index;
}

// Staged changes hold the Results panel on their set. The buttons are locked in the panel itself; keys, the palette and
// the run picker ask here, so that none of them puts unsaved changes out of sight.

/** The staged changes of the set on screen (never of a set that is not shown: the way back to it stays open). */
export function stagedShown(t: TabState | undefined): GridStaging | undefined {
  const index = t && shownResultIndex(t);
  if (!t?.activeExecutionId || index === undefined || !isLatestRun(t)) return undefined;
  // An error card is shown in place of the grid; an error that Clear took out of Messages is not (selectedItem).
  if (t.ledgerError !== undefined && runErrors(useExecutions.getState().views[t.activeExecutionId])[t.ledgerError]) return undefined;
  // An interrupted set has no edit bar, so nothing could be applied or discarded: it holds nobody.
  if (executionData.get(t.activeExecutionId)?.byIndex(index)?.interrupted) return undefined;
  const s = stagings.get(stagingKey(t.activeExecutionId, index));
  return s?.hasChanges ? s : undefined;
}

export const hasStagedShown = (tabId: string) => !!stagedShown(useTabs.getState().tabs[tabId]);

/** Why another set cannot be shown now: on every chip that is held, and in the toast. */
export const heldWhy = (what: string) => `Apply or discard the staged changes to ${what}`;

/** True, with the reason said, when staged changes keep the panel from `what` ("switch runs"). */
export function heldByStaged(tabId: string, what: string): boolean {
  if (!hasStagedShown(tabId)) return false;
  toast("info", heldWhy(what));
  return true;
}

/** Ctrl+1 / Ctrl+2: the shown result set as a grid or a chart; the Results panel opens if it was hidden. */
export function showResultAs(tabId: string, view: ResultChart["view"]) {
  const t = useTabs.getState().tabs[tabId];
  if (!t) return;
  const index = shownResultIndex(t);
  // A run whose rows the result budget released (P3): Results says so, instead of the key doing nothing.
  if (index === undefined) {
    const v = t.activeExecutionId ? useExecutions.getState().views[t.activeExecutionId] : undefined;
    if (v?.released) useTabs.getState().update(tabId, { bottomTab: "results", bottomOpen: true });
    return;
  }
  if (view === "chart" && heldByStaged(tabId, "show a chart")) return;
  setResultChart(tabId, index, { view });
  useTabs.getState().update(tabId, { bottomTab: "results", bottomOpen: true });
}

export function setChartSpec(tabId: string, resultIndex: number, spec: ChartSpec) {
  setResultChart(tabId, resultIndex, { spec });
}

/** Charts read back from the workspace file: untrusted, so every spec is validated and bad entries dropped. */
export function cleanCharts(raw: unknown): Record<number, ResultChart> | undefined {
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return undefined;
  const out: Record<number, ResultChart> = {};
  for (const [k, v] of Object.entries(raw).slice(0, 64)) {
    const i = Number(k);
    if (!Number.isInteger(i) || i < 0 || i > 10_000 || !v || typeof v !== "object") continue;
    const r = v as Record<string, unknown>;
    out[i] = { view: r.view === "chart" ? "chart" : "grid", spec: validateSpec(r.spec) };
  }
  return Object.keys(out).length ? out : undefined;
}
