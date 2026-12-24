import { create } from "zustand";
import type { Engine, ErrorInfo, ExecState, PlanTree, ResultEditInfo, ServerMessage, StatementStats, StatisticsTotals } from "../ipc/contract";

/** One execution as the UI sees it (§12 ExecutionView). Row data lives in results/model.ts, not here. */
export interface ExecutionView {
  id: string;
  tabId: string;
  sessionId: string;
  /** The engine the run went to: its values stay that engine's when the tab moves to another connection or the profile goes. */
  engine?: Engine;
  state: ExecState;
  startedAt: number;
  elapsedMs?: number;
  serverElapsedMs?: number | null;
  serverCpuMs?: number | null;
  affectedRows?: number | null;
  resultSetCount: number;
  truncated: boolean;
  error?: ErrorInfo | null;
  messages: ServerMessage[];
  /** The first STATISTICS IO / TIME rows (the engine keeps at most 1,000 per run); `statisticsTotals` counts every row. */
  statistics: StatementStats[];
  /** Rows past the engine's limit that were not sent (a loop sends a pair per statement). */
  statisticsOmitted?: number;
  /** Totals over every statistics row, the omitted ones too (null or absent: count `statistics` itself). */
  statisticsTotals?: StatisticsTotals | null;
  plans: { batchIndex: number; plan: PlanTree; raw: string }[];
  /**
   * A compact fingerprint of the SQL the run executed (`sqlFingerprint`), not the text itself: `put` stores it, so three
   * runs of a multi-MB script per tab do not each keep a copy. Only the ledger reads it (same SQL as the previous run?).
   */
  sql: string;
  lineOffset: number;
  queued?: boolean;
  /** Whether the grid may edit each result set, by result index. */
  edits?: Record<number, ResultEditInfo>;
  /**
   * How many messages had arrived when each result set began, by result index: the ledger and the Messages log put
   * sets and errors in the order they happened from it.
   */
  setAfter?: Record<number, number>;
  /** Lines the webview wrote itself (a refused statement, a lost database): nothing ran, so there is no run summary. */
  notRun?: boolean;
  /** The result memory budget released this run's rows while its tab was hidden (P3); messages and summary stay. */
  released?: boolean;
  /** The run ended in front of the user, or its tab was shown after it ended: the result budget may release it (P3). */
  seen?: boolean;
}

/** Texts up to this length are their own fingerprint (trimmed); longer ones become their length and a 64-bit hash. */
const SHORT_SQL = 256;

/**
 * Whether two runs executed the same SQL, without keeping the SQL: the trimmed text when short, else its length and an
 * FNV-1a hash (two 32-bit lanes) of it, behind a NUL no trimmed SQL text starts with. Idempotent: a fingerprint is short.
 */
export function sqlFingerprint(sql: string): string {
  const t = sql.trim();
  if (t.length <= SHORT_SQL) return t;
  let h1 = 0x811c9dc5;
  let h2 = 0x01000193 ^ t.length;
  for (let i = 0; i < t.length; i++) {
    const c = t.charCodeAt(i);
    h1 = Math.imul(h1 ^ c, 0x01000193);
    h2 = Math.imul(h2 ^ c, 0x5bd1e995) ^ (h2 >>> 15);
  }
  return `\u0000${t.length}:${(h1 >>> 0).toString(16)}${(h2 >>> 0).toString(16)}`;
}

interface ExecStore {
  views: Record<string, ExecutionView>;
  put(v: ExecutionView): void;
  patch(id: string, p: Partial<ExecutionView> | ((v: ExecutionView) => Partial<ExecutionView>)): void;
  drop(id: string): void;
}

export const useExecutions = create<ExecStore>((set) => ({
  views: {},
  put(v) {
    const view = { ...v, sql: sqlFingerprint(v.sql) };
    set((s) => ({ views: { ...s.views, [v.id]: view } }));
  },
  patch(id, p) {
    set((s) => {
      const v = s.views[id];
      if (!v) return s;
      const patch = typeof p === "function" ? p(v) : p;
      return { views: { ...s.views, [id]: { ...v, ...patch } } };
    });
  },
  drop(id) {
    set((s) => {
      const { [id]: _, ...rest } = s.views;
      return { views: rest };
    });
  },
}));
