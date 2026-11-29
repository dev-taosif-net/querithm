import { create } from "zustand";
import type { DebugEvent, DebugFrame, DebugVariable, TraceEvent } from "../ipc/contract";
import { onNotify } from "../ipc/client";

export interface TraceState {
  traceId: string;
  sessionId: string;
  events: TraceEvent[];
  error?: string | null;
  stopped: boolean;
}

export interface DebugState {
  debugId: string;
  tabId: string;
  functionOid: number;
  state: "attaching" | "paused" | "running" | "finished" | "error";
  line?: number | null;
  currentOid?: number | null;
  stack: DebugFrame[];
  variables: DebugVariable[];
  log: string[];
  breakpoints: number[];
}

interface DiagStore {
  traces: Record<string, TraceState>;
  debugs: Record<string, DebugState>;
  clearTrace(traceId: string): void;
  /** H7: forgets a trace (its tab closed): `clearTrace` only empties the events and keeps the entry. */
  dropTrace(traceId: string): void;
  /** H7: forgets a debug session (its tab closed) and any events stashed for it. */
  dropDebug(debugId: string): void;
  /** H7: the engine restarted: every trace and debug session it ran is gone with it. */
  dropAll(): void;
  putDebug(d: DebugState): void;
  patchDebug(id: string, p: Partial<DebugState>): void;
}

export const useDiag = create<DiagStore>((set) => ({
  traces: {},
  debugs: {},
  clearTrace(traceId) {
    set((s) => (s.traces[traceId] ? { traces: { ...s.traces, [traceId]: { ...s.traces[traceId], events: [] } } } : s));
  },
  dropTrace(traceId) {
    set((s) => {
      if (!s.traces[traceId]) return s;
      const { [traceId]: _, ...traces } = s.traces;
      return { traces };
    });
  },
  dropDebug(debugId) {
    orphans.delete(debugId);
    set((s) => {
      if (!s.debugs[debugId]) return s;
      const { [debugId]: _, ...debugs } = s.debugs;
      return { debugs };
    });
  },
  dropAll() {
    orphans.clear();
    set({ traces: {}, debugs: {} });
  },
  putDebug(d) {
    set((s) => ({ debugs: { ...s.debugs, [d.debugId]: d } }));
    // Events sent while debug.attach was still running (e.g. the first pause) are replayed now.
    const stashed = orphans.get(d.debugId);
    orphans.delete(d.debugId);
    stashed?.events.forEach(onDebug);
  },
  patchDebug(id, p) {
    set((s) => (s.debugs[id] ? { debugs: { ...s.debugs, [id]: { ...s.debugs[id], ...p } } } : s));
  },
}));

/**
 * Events for a debug session that debug.attach has not registered yet, at most 50 each. H7/N-misc: an id that never
 * attaches (the attach failed) is not kept for good: at most MAX_ORPHAN_IDS ids, the oldest dropped first, and an entry
 * older than ORPHAN_TTL_MS is dropped when the next orphan event arrives.
 */
const orphans = new Map<string, { at: number; events: DebugEvent[] }>();
export const MAX_ORPHAN_IDS = 32;
export const ORPHAN_TTL_MS = 5 * 60_000;

/** Test hook: the debug ids with stashed events. */
export function orphanIds(): string[] {
  return [...orphans.keys()];
}

function stash(e: DebugEvent, now = Date.now()) {
  for (const [id, o] of orphans) if (now - o.at > ORPHAN_TTL_MS) orphans.delete(id);
  const prev = orphans.get(e.debugId);
  orphans.delete(e.debugId); // re-inserted last: the newest id is dropped last
  const events = prev?.events ?? [];
  events.push(e);
  orphans.set(e.debugId, { at: prev?.at ?? now, events: events.length > 50 ? events.slice(-50) : events });
  while (orphans.size > MAX_ORPHAN_IDS) orphans.delete(orphans.keys().next().value as string);
}

function onDebug(e: DebugEvent) {
  const d = useDiag.getState().debugs[e.debugId];
  if (!d) {
    stash(e);
    return;
  }
  const p: Partial<DebugState> = {};
  if (e.kind === "paused") Object.assign(p, { state: "paused", line: e.line, currentOid: e.functionOid, stack: e.stack ?? [], variables: e.variables ?? [] });
  else if (e.kind === "running") p.state = "running";
  else if (e.kind === "finished") Object.assign(p, { state: "finished", line: null, log: e.message ? [...d.log, e.message] : d.log });
  else if (e.kind === "error") Object.assign(p, { state: "error", line: null, log: [...d.log, `Error: ${e.message}`] });
  else if (e.kind === "attached") p.state = "paused";
  useDiag.getState().patchDebug(e.debugId, p);
}

export function installDiagListeners() {
  const a = onNotify("trace.event", (e) =>
    useDiag.setState((s) => {
      const prev = s.traces[e.traceId] ?? { traceId: e.traceId, sessionId: e.sessionId, events: [], stopped: false };
      return {
        traces: {
          ...s.traces,
          [e.traceId]: { ...prev, events: e.events.length ? [...prev.events, ...e.events].slice(-5000) : prev.events, error: e.error, stopped: e.stopped || prev.stopped },
        },
      };
    }),
  );
  const b = onNotify("debug.event", onDebug);
  return () => {
    a();
    b();
  };
}
