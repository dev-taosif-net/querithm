// The details of a large schema's objects (completion Phase 2 slice 7): a schema sent by name (SchemaSnapshot.namesOnly)
// has no columns, parameters or indexes until something reads them. They are read for the objects in use, in batches, and
// put into the cached snapshot's own objects, so everything that reads the snapshot or its index finds them there.
import { useEffect, useReducer } from "react";
import type { SnapObject } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { detailsPending } from "../ipc/snapObject";
import { withTimeLimit } from "../ipc/timeLimit";
import { sessionParam, useSnapshots, type SnapEntry } from "./snapshots";

/** Objects per request (the sidecar takes 1,000, MetadataService.MaxDetailIds): 200 tables are about 500 KB. */
export const DETAILS_BATCH = 200;
/** Requests at a time per database. */
const MAX_READS = 2;
/** The longest one request is waited for (CLAUDE §4): past it the objects are marked failed and may be asked again. */
export const DETAILS_WAIT_MS = 30_000;
/** A failed read is tried again when the object is asked for, after a wait that doubles, this many times; then on Retry or a refresh. */
export const MAX_DETAIL_TRIES = 5;
export const detailsRetryDelay = (tries: number) => Math.min(60_000, 1_000 * 2 ** tries);
/** Objects of one database kept with their details; past it the ones read first go back to their names (about 3 KB each). */
export const MAX_DETAILED = 10_000;

interface Ask {
  obj: SnapObject;
  state: "queued" | "reading" | "failed";
  tries: number;
  failedAt: number;
  /** Why the last read failed; kept while it is tried again, so what shows it does not flicker. */
  error?: string;
  settled: (() => void)[];
}

/** What is asked for, per snapshot entry: an object leaves once its details are in. */
const asks = new Map<string, Map<number, Ask>>();
/** The objects with details read here, oldest first, per entry. */
const detailed = new Map<string, Map<number, SnapObject>>();
const reading = new Map<string, number>();
const pumping = new Set<string>();

const entryOf = (key: string): SnapEntry | undefined => useSnapshots.getState().entries[key];

/**
 * Asks for the details of the objects that have none yet. Safe to call on every keystroke and render: what is asked for,
 * being read or failed a moment ago is not asked for again. `retry`: the user asks, so a failure is tried again now.
 */
export function wantDetails(key: string, objects: Iterable<SnapObject>, retry = false, now = Date.now()): void {
  let m = asks.get(key);
  let added = false;
  for (const obj of objects) {
    if (!detailsPending(obj)) continue;
    const a = m?.get(obj.id);
    if (a && a.obj === obj) {
      if (a.state !== "failed") continue;
      if (!retry && (a.tries >= MAX_DETAIL_TRIES || now - a.failedAt < detailsRetryDelay(a.tries))) continue;
    }
    if (!m) asks.set(key, (m = new Map()));
    // Asked again: last, so that what the user looks at now is read first (pump takes from the end).
    m.delete(obj.id);
    m.set(obj.id, { obj, state: "queued", tries: retry || a?.obj !== obj ? 0 : a.tries, failedAt: 0, error: retry || a?.obj !== obj ? undefined : a.error, settled: a?.settled ?? [] });
    added = true;
  }
  if (added) schedule(key);
}

const CLOSED = "the connection was closed meanwhile";
const REPLACED = "the schema was read again meanwhile; try once more";

/**
 * Reads the objects' details, for something the user asked for: resolves once each is read or has failed, with the first
 * reason one has none — also when a refresh replaced the object or the connection was closed: undefined means all are there.
 */
export function loadDetails(key: string | undefined, objects: readonly SnapObject[]): Promise<string | undefined> {
  const pending = objects.filter(detailsPending);
  if (!pending.length) return Promise.resolve(undefined);
  if (!key || !entryOf(key)) return Promise.resolve(CLOSED);
  wantDetails(key, pending, true);
  return Promise.all(pending.map((o) => new Promise<void>((resolve) => {
    const a = asks.get(key)?.get(o.id);
    if (!a || a.state === "failed") resolve();
    else a.settled.push(resolve);
  }))).then(() => {
    for (const o of pending) if (detailsPending(o)) return detailsError(key, o) ?? (entryOf(key) ? REPLACED : CLOSED);
    return undefined;
  });
}

/** Why an object's details could not be read, also while they are tried again; undefined on the first try, and once they are in. */
export function detailsError(key: string, o: SnapObject): string | undefined {
  const a = asks.get(key)?.get(o.id);
  return a?.obj === o ? a.error : undefined;
}

/** Nothing tries again by itself any more (MAX_DETAIL_TRIES): a refresh of the database or Retry does. */
export function detailsGaveUp(key: string, o: SnapObject): boolean {
  const a = asks.get(key)?.get(o.id);
  return a?.obj === o && a.state === "failed" && a.tries >= MAX_DETAIL_TRIES;
}

/** The database was refreshed: what could not be read may be asked for again, from the first try on. */
export function resetFailedDetails(key: string): void {
  const m = asks.get(key);
  for (const [id, a] of m ?? []) if (a.state === "failed") m!.delete(id);
}

/**
 * loadDetails for an object held without its entry (an Explorer row, a menu): undefined at once when it has its details,
 * as every object of a schema sent whole has; else a promise of the error, or of undefined once they are read.
 */
export function readDetails(profileId: string, database: string, o: SnapObject): Promise<string | undefined> | undefined {
  if (!detailsPending(o)) return undefined;
  const entry = Object.values(useSnapshots.getState().entries).find((e) => e.profileId === profileId && e.database === database && e.index?.byId.get(o.id) === o);
  return entry ? loadDetails(entry.key, [o]) : Promise.resolve(REPLACED);
}

/** Asks for the details of what a view shows, again when the schema changes under it. */
export function useDetails(key: string | undefined, objects: readonly SnapObject[]): { pending: number; error?: string; retry: () => void } {
  const [, render] = useReducer((n: number) => n + 1, 0);
  const pending = objects.filter(detailsPending);
  useEffect(() => {
    if (key && pending.length) wantDetails(key, pending);
  });
  return {
    pending: pending.length,
    error: key ? pending.map((o) => detailsError(key, o)).find((e) => e !== undefined) : undefined,
    retry: () => { if (key) wantDetails(key, pending, true); render(); },
  };
}

/** An entry is gone, or (`keepAsks`) its schema was read again: the objects read so far are not its objects any more. */
export function forgetDetails(key: string, keepAsks = false): void {
  detailed.delete(key);
  if (keepAsks) return;
  const m = asks.get(key);
  asks.delete(key);
  for (const a of m?.values() ?? []) for (const done of a.settled) done();
}

/** Tests only. */
export const detailsHeld = (key: string) => ({ asked: asks.get(key)?.size ?? 0, detailed: detailed.get(key)?.size ?? 0 });

/** What was asked for in one go is read in one request. */
function schedule(key: string): void {
  if (pumping.has(key)) return;
  pumping.add(key);
  setTimeout(() => {
    pumping.delete(key);
    pump(key);
  }, 0);
}

function pump(key: string): void {
  const m = asks.get(key);
  const entry = entryOf(key);
  if (!m) return;
  if (!entry?.index) return forgetDetails(key);
  while ((reading.get(key) ?? 0) < MAX_READS) {
    const batch: Ask[] = [];
    for (const [id, a] of [...m].reverse()) {
      if (batch.length >= DETAILS_BATCH) break;
      if (a.state !== "queued" || !current(entry, m, id, a)) continue;
      a.state = "reading";
      batch.push(a);
    }
    if (!batch.length) return;
    reading.set(key, (reading.get(key) ?? 0) + 1);
    void read(key, entry, batch).finally(() => {
      reading.set(key, Math.max(0, (reading.get(key) ?? 1) - 1));
      pump(key);
    });
  }
}

/**
 * Whether the asked object is still the schema's. One a refresh replaced is asked for in its new form when that has no
 * details either; a whole one, or none, settles the ask.
 */
function current(entry: SnapEntry, m: Map<number, Ask>, id: number, a: Ask): boolean {
  const now = entry.index!.byId.get(id);
  if (now === a.obj) return true;
  if (now && detailsPending(now)) {
    a.obj = now;
    a.tries = 0;
    return true;
  }
  m.delete(id);
  for (const done of a.settled) done();
  return false;
}

async function read(key: string, entry: SnapEntry, batch: Ask[]): Promise<void> {
  const objects = batch.map((a) => a.obj);
  let found: Map<number, SnapObject> | undefined;
  let error = "";
  try {
    const list = await withTimeLimit(
      rpc("meta.objects", { profileId: entry.profileId, database: entry.database, ids: objects.map((o) => o.id), ...sessionParam(entry.sessionId) }),
      DETAILS_WAIT_MS, "the background service did not answer in time");
    found = new Map(list.map((o) => [o.id, o]));
  } catch (e) {
    error = e instanceof Error ? e.message : String(e);
  }
  const m = asks.get(key);
  const now = entryOf(key);
  if (!m || !now?.snapshot || !now.index) return; // forgotten meanwhile (disconnected, session closed)
  let changed = false;
  for (let i = 0; i < batch.length; i++) {
    const a = batch[i], obj = objects[i];
    if (m.get(obj.id) !== a) continue;
    const held = now.index.byId.get(obj.id);
    if (held !== obj) {
      // The schema changed while this was read (a refresh, a reload): the answer may be of the object before, and never
      // goes into the newer one, which is read for itself.
      if (current(now, m, obj.id, a)) { a.state = "queued"; schedule(key); }
      continue;
    }
    const got = found?.get(obj.id);
    if (got && got.name === obj.name && got.schema === obj.schema) {
      // Into the object itself: the snapshot, its index and every list of it hold this one, and only its details are new.
      Object.assign(obj, { columns: got.columns ?? [], params: got.params ?? [], indexes: got.indexes ?? [], members: got.members, comment: got.comment });
      keep(key, obj);
      m.delete(obj.id);
      changed = true;
    } else {
      a.state = "failed";
      a.tries++;
      a.failedAt = Date.now();
      a.error = found ? "it changed on the server; refresh the database to read it again" : error;
      changed = true; // a list or diagram that waits for it says so
    }
    for (const done of a.settled.splice(0)) done();
  }
  if (changed) lookAgain(key);
  // What still shows an object that failed (an open list, a diagram, the explorer) asks again when its next try is due.
  const due = batch.filter((a) => m.get(a.obj.id) === a && a.state === "failed" && a.tries < MAX_DETAIL_TRIES);
  if (due.length) setTimeout(() => {
    if (asks.get(key) === m && due.some((a) => m.get(a.obj.id) === a && a.state === "failed")) lookAgain(key);
  }, Math.max(...due.map((a) => detailsRetryDelay(a.tries))) + 20);
}

/**
 * New shells around the same objects: what renders from the snapshot or its index looks again. The version stays (the
 * schema is the same one), so tier 2 is not asked again and row counts are not read again.
 */
function lookAgain(key: string): void {
  useSnapshots.setState((s) => {
    const e = s.entries[key];
    return e?.snapshot && e.index ? { entries: { ...s.entries, [key]: { ...e, snapshot: { ...e.snapshot }, index: { ...e.index } } } } : s;
  });
}

function keep(key: string, obj: SnapObject): void {
  let m = detailed.get(key);
  if (!m) detailed.set(key, (m = new Map()));
  m.delete(obj.id);
  m.set(obj.id, obj);
  for (const [id, old] of m) {
    if (m.size <= MAX_DETAILED) break;
    m.delete(id);
    old.columns = old.params = old.indexes = old.members = old.comment = undefined;
  }
}
