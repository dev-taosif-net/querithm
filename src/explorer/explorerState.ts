// Object Explorer view state outside React, so the workspace file can save the expansion (by name, §10) and the
// bench can drive the tree. Transient: selection, search, details; saved: the expanded keys.
import { create } from "zustand";
import type { EnvironmentKind } from "../ipc/contract";
import type { DetailsCell, KindFilter } from "./tree";

/** Keys saved with the workspace, at most (a whole expanded 20,000-table folder is one key, not 20,000). */
export const MAX_SAVED_KEYS = 2000;

/**
 * H7: objects whose keys and indexes are kept read, at most. Past it the oldest read are dropped first, except those
 * still expanded (the tree shows them, and would only ask again) and those still loading.
 */
export const MAX_DETAILS = 200;

function capDetails(details: Readonly<Record<string, DetailsCell>>, expanded: ReadonlySet<string>): Readonly<Record<string, DetailsCell>> {
  const keys = Object.keys(details);
  let over = keys.length - MAX_DETAILS;
  if (over <= 0) return details;
  const out: Record<string, DetailsCell> = { ...details };
  for (const k of keys) {
    if (over <= 0) break;
    if (expanded.has(k) || details[k].d === "loading") continue;
    delete out[k];
    over--;
  }
  return out;
}

/** Keys of one profile's rows: objects (o:), category folders (c:). */
const ofProfile = (profileId: string) => {
  const o = `o:${profileId}:`, c = `c:${profileId}:`;
  return (k: string) => k.startsWith(o) || k.startsWith(c);
};

interface ExplorerState {
  expanded: ReadonlySet<string>;
  collapsedEnvs: ReadonlySet<EnvironmentKind>;
  /** Collapsed group rows (g:<name>) and environment rows inside a group (ge:<env>:<name>); in memory only, like collapsedEnvs. */
  collapsedGroups: ReadonlySet<string>;
  details: Readonly<Record<string, DetailsCell>>;
  kind: KindFilter;
  folderFilters: Readonly<Record<string, string>>;
  query: string;
  /** Search kinds whose results are shown past the cap ("Show all"). */
  uncapped: ReadonlySet<string>;
  selected?: string;
  setExpanded(f: (prev: ReadonlySet<string>) => ReadonlySet<string>): void;
  toggle(key: string, open?: boolean): boolean;
  set(p: Partial<Pick<ExplorerState, "collapsedEnvs" | "collapsedGroups" | "details" | "kind" | "folderFilters" | "query" | "uncapped" | "selected">>): void;
  /** H7: a disconnected or deleted profile's object details and folder filters are dropped (read again on reconnect). */
  forgetProfile(profileId: string): void;
}

export const useExplorer = create<ExplorerState>((set, get) => ({
  expanded: new Set(),
  collapsedEnvs: new Set(),
  collapsedGroups: new Set(),
  details: {},
  kind: "all",
  folderFilters: {},
  query: "",
  uncapped: new Set(),
  selected: undefined,
  setExpanded(f) {
    const next = f(get().expanded);
    if (next !== get().expanded) set({ expanded: next });
  },
  /** Opens (or closes) a key; returns whether it is now open. */
  toggle(key, open) {
    const was = get().expanded.has(key);
    const now = open ?? !was;
    if (now === was) return now;
    const next = new Set(get().expanded);
    if (now) next.add(key);
    else next.delete(key);
    set({ expanded: next });
    return now;
  },
  set(p) {
    const next = { ...p };
    if (p.details) next.details = capDetails(p.details, get().expanded);
    // A cleared filter ("") is dropped rather than kept as a key.
    if (p.folderFilters && Object.values(p.folderFilters).includes("")) next.folderFilters = Object.fromEntries(Object.entries(p.folderFilters).filter(([, v]) => v !== ""));
    set(next);
  },
  forgetProfile(profileId) {
    const mine = ofProfile(profileId);
    const { details, folderFilters } = get();
    const dk = Object.keys(details).filter(mine);
    const fk = Object.keys(folderFilters).filter(mine);
    if (!dk.length && !fk.length) return;
    const drop = <T>(r: Readonly<Record<string, T>>, ks: string[]) => {
      if (!ks.length) return r;
      const out = { ...r };
      for (const k of ks) delete out[k];
      return out;
    };
    set({ details: drop(details, dk), folderFilters: drop(folderFilters, fk) });
  },
}));

/** The expansion as the workspace file stores it: the most recently opened keys when there are too many (a set keeps
 *  insertion order, and reopening a key moves it to the end). */
export function savedExpansion(): string[] {
  return [...useExplorer.getState().expanded].slice(-MAX_SAVED_KEYS);
}

/** Restores a saved expansion (untrusted file content: strings only, bounded). */
export function restoreExpansion(keys: unknown) {
  if (!Array.isArray(keys)) return;
  const valid = keys.filter((k): k is string => typeof k === "string" && k.length <= 2048 && /^(env|s|y|db|sc|c|o):/.test(k)).slice(-MAX_SAVED_KEYS);
  useExplorer.getState().setExpanded((prev) => new Set([...prev, ...valid]));
}
