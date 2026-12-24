// Recently closed query tabs (Ctrl+Shift+T reopens the newest). Kept in memory only: the session, transaction and
// results of a closed tab are gone, so a reopened tab gets its text and binding back and connects on first use.
import { create } from "zustand";
import type { BoundObject, TabState } from "./tabs";

export interface ClosedTabSnapshot {
  closedAt: number;
  title: string;
  profileId?: string;
  database?: string;
  sql: string;
  filePath?: string;
  boundObject?: BoundObject;
  readOnly?: boolean;
  /** The levels chosen for the tab's runs (TabState.consistency). */
  consistency?: string;
  serialConsistency?: string;
  /** The file-backed tab had changes not saved to its file. */
  dirty?: boolean;
  /** Tabs closed together by one bulk close share this id: they are one "Reopen 29 tabs" entry (D28). */
  batch?: string;
  /** Where the tab was: its strip (Dockview group) and position, so a reopened tab goes back there (D28). */
  groupId?: string;
  index?: number;
  /** A notebook (Phase C3): `sql` holds its .sqlbook document. */
  notebook?: boolean;
  /** N-W3: the text was larger than the cap when closed: `sql` holds only its start. */
  truncated?: boolean;
}

/**
 * Closed tabs are kept up to this much text in memory (bytes), oldest dropped first: a size cap, not a count (D28).
 * N-W3: one entry never holds more than this either.
 */
export const MAX_CLOSED_BYTES = 8 * 1024 * 1024;

/** Bytes a string takes in memory: one per character when all fit in Latin-1, else two (UTF-16). */
export function textBytes(s: string): number {
  for (let i = 0; i < s.length; i++) if (s.charCodeAt(i) > 0xff) return s.length * 2;
  return s.length;
}

/**
 * N-W3: an entry larger than the cap keeps only its start (never split inside a surrogate pair) and says so; a notebook
 * is not kept, as part of its document would not open.
 */
function fitted(s: ClosedTabSnapshot): ClosedTabSnapshot | undefined {
  const bytes = textBytes(s.sql);
  if (bytes <= MAX_CLOSED_BYTES) return s;
  if (s.notebook) return undefined;
  let n = bytes === s.sql.length ? MAX_CLOSED_BYTES : MAX_CLOSED_BYTES / 2;
  const c = s.sql.charCodeAt(n - 1);
  if (c >= 0xd800 && c <= 0xdbff) n--;
  // Copy the UTF-16 units so a V8 sliced string cannot retain the original script.
  const parts: string[] = [];
  for (let start = 0; start < n; start += 8192) {
    const units = new Uint16Array(Math.min(8192, n - start));
    for (let i = 0; i < units.length; i++) units[i] = s.sql.charCodeAt(start + i);
    parts.push(String.fromCharCode(...units));
  }
  return { ...s, sql: parts.join(""), truncated: true };
}

/** The newest entries whose text fits the cap. */
function capped(list: ClosedTabSnapshot[]): ClosedTabSnapshot[] {
  let size = 0;
  const out: ClosedTabSnapshot[] = [];
  for (const s of list) {
    size += textBytes(s.sql);
    if (size > MAX_CLOSED_BYTES) break;
    out.push(s);
  }
  return out;
}

/** The entries of one bulk close (the newest first), or the single entry at `index`. */
export function entryAt(list: readonly ClosedTabSnapshot[], index: number): number[] {
  const s = list[index];
  if (!s) return [];
  if (!s.batch) return [index];
  return list.map((x, i) => (x.batch === s.batch ? i : -1)).filter((i) => i >= 0);
}

/** What to remember about a tab being closed; undefined for an empty scratch tab (nothing worth reopening). */
export function snapshotOf(t: TabState, sql: string, now = Date.now()): ClosedTabSnapshot | undefined {
  if (!sql.trim() && !t.filePath && !t.boundObject) return undefined;
  return {
    closedAt: now, title: t.title, profileId: t.profileId, database: t.database, sql,
    filePath: t.filePath, boundObject: t.boundObject, readOnly: t.readOnly, dirty: t.dirty || undefined,
    consistency: t.consistency, serialConsistency: t.serialConsistency,
  };
}

/** "just now", "5 min ago", "3 h ago", "2 d ago". */
export function closedAgo(closedAt: number, now = Date.now()): string {
  const min = Math.floor((now - closedAt) / 60_000);
  if (min < 1) return "just now";
  if (min < 60) return `${min} min ago`;
  const h = Math.floor(min / 60);
  return h < 24 ? `${h} h ago` : `${Math.floor(h / 24)} d ago`;
}

interface ClosedTabsStore {
  list: ClosedTabSnapshot[];
  push(s: ClosedTabSnapshot): void;
  remove(index: number): void;
  /** Removes several entries at once (a bulk close reopened together). */
  removeMany(indexes: number[]): void;
  clear(): void;
}

export const useClosedTabs = create<ClosedTabsStore>((set) => ({
  list: [],
  push(s) {
    const kept = fitted(s);
    if (kept) set((st) => ({ list: capped([kept, ...st.list]) }));
  },
  remove(index) {
    set((st) => ({ list: st.list.filter((_, i) => i !== index) }));
  },
  removeMany(indexes) {
    const drop = new Set(indexes);
    set((st) => ({ list: st.list.filter((_, i) => !drop.has(i)) }));
  },
  clear() {
    set({ list: [] });
  },
}));
