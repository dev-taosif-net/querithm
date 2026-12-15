// Busy feedback for actions that wait on the background service (ARCHITECTURE §16 "Busy feedback for actions"). One tracker for
// every such action: it joins a second click on the same action to the first (one tab, one run), and it tells the
// status bar and the row or tab the action started from that something is working. The store changes only when an
// action starts or ends, never per frame; elapsed seconds tick inside the one component that shows them.
import { create } from "zustand";

export interface BusyEntry {
  id: number;
  key: string;
  /** What the status bar says: "Scripting CREATE sales.Orders…". */
  label: string;
  /** What the row or button says where there is little room: "Scripting…". */
  short: string;
  startedAt: number;
  /** Where the action started (`busySource`): the rows or tabs that show it. */
  sources: readonly string[];
  /** Set for an action the user can stop: the status item's Cancel calls it (`cancelBusy`). */
  cancellable?: boolean;
}

interface BusyState {
  entries: readonly BusyEntry[];
}

export const useBusy = create<BusyState>(() => ({ entries: [] }));

const running = new Map<string, Promise<unknown>>();
let nextId = 0;

export interface BusyOptions {
  /** Defaults to `label`. */
  short?: string;
  source?: string | readonly string[];
  /**
   * The status item offers Cancel: it aborts the signal `work` gets, removes the entry at once and lets the next click
   * start afresh. `work` must end quietly on that abort (`isCancelled` from ipc/cancellable).
   */
  cancellable?: boolean;
}

/**
 * Runs `work` as the action `key`. While it runs, a second call with the same key returns the same promise instead of
 * starting the work again. The entry is removed whatever happens (success, error, a rejected call after an engine
 * restart), so the indicator never sticks.
 */
export function trackBusy<T>(key: string, label: string, work: (signal: AbortSignal) => Promise<T>, opts: BusyOptions = {}): Promise<T> {
  const pending = running.get(key);
  if (pending) return pending as Promise<T>;
  const source = opts.source;
  const entry: BusyEntry = {
    id: ++nextId, key, label, short: opts.short ?? label, startedAt: Date.now(),
    sources: source == null ? [] : typeof source === "string" ? [source] : source,
    ...(opts.cancellable ? { cancellable: true } : {}),
  };
  const controller = new AbortController();
  // Registered before `work` starts, so a call with the same key made from inside it (or from a store subscriber)
  // joins this run instead of starting a second one. `work` still starts synchronously. `work` must never await a
  // call with its own key: that call returns this run's promise, which would then wait on itself forever.
  let settle!: { resolve: (v: T | PromiseLike<T>) => void; reject: (e: unknown) => void };
  const result = new Promise<T>((resolve, reject) => (settle = { resolve, reject }));
  const done = () => {
    // Only this run's own entry: a newer run under the same key (after `resetBusy`) is left alone.
    if (running.get(key) === tracked) running.delete(key);
    useBusy.setState((s) => ({ entries: s.entries.filter((e) => e !== entry) }));
  };
  const tracked: Promise<T> = result.finally(() => {
    controls.delete(entry.id);
    done();
  });
  running.set(key, tracked);
  controls.set(entry.id, {
    abort: () => {
      controller.abort();
      done();
    },
    hide: () => useBusy.setState((s) => ({ entries: s.entries.filter((e) => e !== entry) })),
  });
  useBusy.setState((s) => ({ entries: [...s.entries, entry] }));
  try {
    settle.resolve(work(controller.signal));
  } catch (e) {
    settle.reject(e);
  }
  return tracked;
}

/** How each running entry is stopped (cancellable ones) or taken off the status bar. Kept out of the store. */
const controls = new Map<number, { abort: () => void; hide: () => void }>();

/**
 * The status item's Cancel: stops the cancellable action `id` (its work's signal aborts) and removes its entry at
 * once, so the next click on the same action starts afresh. False when it is not running or not cancellable.
 */
export function cancelBusy(id: number): boolean {
  const entry = useBusy.getState().entries.find((e) => e.id === id);
  const c = controls.get(id);
  if (!entry?.cancellable || !c) return false;
  controls.delete(id);
  c.abort();
  return true;
}

/**
 * A tab closed: what was working for it leaves the status bar. Its cancellable actions stop (a session still opening is
 * closed when it answers); the others are only taken off the bar, and still end as they would (a COMMIT is never cut
 * short behind the user's back).
 */
export function dropBusyFrom(source: string) {
  for (const e of useBusy.getState().entries) {
    if (!e.sources.includes(source)) continue;
    if (e.cancellable) cancelBusy(e.id);
    else controls.get(e.id)?.hide();
  }
}

/** A busy key from its parts, joined by a separator no name contains in practice (U+001F). */
export function busyKey(...parts: (string | number | boolean | null | undefined)[]): string {
  return parts.map((p) => (p == null ? "" : String(p))).join(SEP);
}

/** The action `key` is running. */
export function isBusy(key: string): boolean {
  return running.has(key);
}

/**
 * Waits for the action `key` to end (at once when it is not running), at most `ms`: true when it ended (either way),
 * false when it was still running at the limit.
 */
export function whenDone(key: string, ms: number): Promise<boolean> {
  const pending = running.get(key);
  if (!pending) return Promise.resolve(true);
  return new Promise((resolve) => {
    const timer = setTimeout(() => resolve(false), ms);
    const ended = () => {
      clearTimeout(timer);
      resolve(true);
    };
    pending.then(ended, ended);
  });
}

const SEP = "\u001f";

/** Keys for where an action started, matched by the Explorer rows, the tab strip and the Run button. */
export const busySource = {
  /** `id`: the catalog id, which tells PostgreSQL overloads and same-named triggers of other tables apart. */
  object: (profileId: string, database: string, o: { schema?: string | null; name: string; kind: string; id?: number | null }) =>
    ["obj", profileId, database, o.schema ?? "", o.name, o.kind, o.id ?? ""].join(SEP),
  database: (profileId: string, database: string) => ["db", profileId, database].join(SEP),
  server: (profileId: string) => ["srv", profileId].join(SEP),
  linkedServer: (profileId: string, server: string) => ["lsrv", profileId, server].join(SEP),
  /** Anything working on the tab: its strip entry shows a spinner. */
  tab: (tabId: string) => ["tab", tabId].join(SEP),
  /** The tab's session opening: the Run button says so as well. */
  session: (tabId: string) => ["session", tabId].join(SEP),
};

/** What the status bar and the Tx buttons say while a transaction action waits on the server. */
export const TX_BUSY = { begin: "Beginning transaction…", commit: "Committing…", rollback: "Rolling back…" } as const;

/** The busy key of a tab's transaction action (one at a time per tab). */
export const txBusyKey = (tabId: string) => ["tx", tabId].join(SEP);
/**
 * The busy key of switching a tab's session to `database`; the top bar's database button looks for any switch of its
 * tab. The session is part of it: a switch on a tab's new session never joins one still running on its old one.
 */
export const changeDatabaseBusyKey = (tabId: string, database: string, sessionId = "") => ["changeDatabase", tabId, database, sessionId].join(SEP);
const changeDatabasePrefix = (tabId: string) => ["changeDatabase", tabId, ""].join(SEP);
/** The label of the tab's database switch waiting on the server ("Switching to Sales…"), else undefined. */
export function useSwitchingDatabase(tabId: string | undefined): string | undefined {
  return useBusy((s) => (tabId ? s.entries.find((e) => e.key.startsWith(changeDatabasePrefix(tabId)))?.label : undefined));
}

/** Busy keys of a bound tab's Apply check and Compare with server read. */
export const applyBusyKey = (tabId: string) => ["apply", tabId].join(SEP);
export const compareBusyKey = (tabId: string) => ["compare", tabId].join(SEP);

/** The action `key` is running (a button's busy state); re-renders only when that changes. */
export function useBusyKey(key: string): boolean {
  return useBusy((s) => s.entries.some((e) => e.key === key));
}

/** The short label of the oldest action started from `source`, or undefined; re-renders only when that changes. */
export function useBusyShort(source: string | undefined): string | undefined {
  return useBusy((s) => (source ? s.entries.find((e) => e.sources.includes(source))?.short : undefined));
}

/** The full label of the oldest action started from `source`, or undefined. */
export function useBusyLabel(source: string | undefined): string | undefined {
  return useBusy((s) => (source ? s.entries.find((e) => e.sources.includes(source))?.label : undefined));
}

/** Tests: forget every running action. */
export function resetBusy() {
  running.clear();
  controls.clear();
  useBusy.setState({ entries: [] });
}
