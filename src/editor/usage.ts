// Completion usage ranking (§9 "then usage count"): accepted items per (profile, database), kept by the sidecar in store.db
// (lang.usage.*) so the ranking survives a restart. Each use adds 1 to a score that halves every two weeks, so what was
// used lately and often comes first, and one new use of an old favourite adds 1, not its whole lifetime count back
// (completion audit, low item). Names are user data: they stay on this device and are never logged.
import { rpc } from "../ipc/client";

/** The decayed score as it stood at `last` (the sidecar keeps the same: CompletionUsageStore.Record). */
interface Entry { score: number; last: number }
interface Db {
  items: Map<string, Entry>;
  loaded: boolean;
  loading?: Promise<void>;
  scores?: Map<string, number>;
  scoresAt?: number;
  /** Items written while the list was still in flight: the list may already hold those uses (see flushUsage). */
  writtenEarly?: Set<string>;
}

/** Scores are decayed to the moment they are built; a tab open for days builds them again at least hourly. */
const SCORES_TTL_MS = 3600 * 1000;

/** As the sidecar's CompletionUsageStore.HalfLifeMs. */
export const HALF_LIFE_MS = 14 * 24 * 3600 * 1000;

/** `score` as it stood at `at`, decayed to `now`. */
export function decayed(score: number, at: number, now: number): number {
  return score * Math.pow(0.5, Math.max(0, now - at) / HALF_LIFE_MS);
}
const FLUSH_MS = 1500;
/** How long a flush waits for the database's list before writing anyway (a list that never answers holds no writes). */
export const LIST_WAIT_MS = 5000;
const MAX_PER_CALL = 64;

const dbs = new Map<string, Db>();
type Batch = { profileId: string; database: string; items: Set<string> };
const pending = new Map<string, Batch>();
/** Batches a flush took from `pending` and still holds while it waits for their database's list. */
const waiting = new Set<Batch>();
let flushTimer: ReturnType<typeof setTimeout> | undefined;
/** Without a connection (no profile or database): this session only. */
const session = new Map<string, number>();

const keyOf = (profileId: string, database: string) => `${profileId}\u001f${database}`;

function db(profileId: string, database: string): Db {
  const k = keyOf(profileId, database);
  let d = dbs.get(k);
  if (!d) {
    d = { items: new Map(), loaded: false };
    dbs.set(k, d);
  }
  if (!d.loaded && !d.loading) {
    const target = d;
    target.loading = Promise.resolve()
      .then(() => rpc("lang.usage.list", { profileId, database }))
      .then((list) => {
        for (const u of list) {
          const prev = target.items.get(u.item);
          // A row an older sidecar listed has no score: its count stands in, as the store's migration does.
          const stored = Number.isFinite(u.score) && u.score > 0 ? u.score : u.uses;
          // Uses recorded in this session before the list arrived are kept on top, both decayed to the later stamp.
          const last = Math.max(u.lastUsedAt, prev?.last ?? 0);
          const listed = decayed(stored, u.lastUsedAt, last);
          const local = prev ? decayed(prev.score, prev.last, last) : 0;
          // Written before the list answered (flushUsage's bounded wait): the list may hold those uses already or not,
          // so the larger of the two is kept. Never counted twice; at worst one early write's uses are missed.
          const early = target.writtenEarly?.has(u.item);
          target.items.set(u.item, { score: early ? Math.max(listed, local) : listed + local, last });
        }
        target.writtenEarly = undefined;
        target.scores = undefined;
      })
      .catch(() => { /* best effort: ranking without history */ })
      .finally(() => { target.loaded = true; target.loading = undefined; });
  }
  return d;
}

/** Usage scores (lower-case item → integer) for tier-1 ranking; loads the database's history on first use. */
export function usageScores(profileId: string | undefined, database: string | undefined, now = Date.now()): Map<string, number> {
  if (!profileId || !database) return session;
  const d = db(profileId, database);
  if (!d.scores || d.scoresAt === undefined || Math.abs(now - d.scoresAt) >= SCORES_TTL_MS) {
    d.scoresAt = now;
    const s = new Map<string, number>();
    for (const [item, e] of d.items) s.set(item, Math.max(1, Math.round(10 * decayed(e.score, e.last, now))));
    d.scores = s;
  }
  return d.scores;
}

/** An accepted completion item: counted at once for ranking, written to store.db in a batch. */
export function recordUsage(item: string, profileId?: string, database?: string, now = Date.now()) {
  const k = item.toLowerCase();
  if (!k || k.length > 512) return;
  if (!profileId || !database) {
    session.set(k, (session.get(k) ?? 0) + 10);
    return;
  }
  const d = db(profileId, database);
  const e = d.items.get(k);
  d.items.set(k, { score: (e ? decayed(e.score, e.last, now) : 0) + 1, last: now });
  d.scores = undefined;
  const pk = keyOf(profileId, database);
  let p = pending.get(pk);
  if (!p) { p = { profileId, database, items: new Set() }; pending.set(pk, p); }
  p.items.add(k);
  clearTimeout(flushTimer);
  flushTimer = setTimeout(() => void flushUsage(), FLUSH_MS);
}

/** True once `loading` settles, false after `ms` if it has not: the wait never outlasts the limit. */
function settledWithin(loading: Promise<void>, ms: number): Promise<boolean> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  const late = new Promise<boolean>((r) => { timer = setTimeout(() => r(false), ms); });
  return Promise.race([loading.then(() => true), late]).finally(() => clearTimeout(timer));
}

/**
 * Writes the batched uses now. At quit (`atQuit`) every batch is sent at once, without waiting for a database's list
 * still in flight: the window is going, and any await before the write would leave the uses unwritten.
 */
export async function flushUsage(opts: { atQuit?: boolean } = {}) {
  clearTimeout(flushTimer);
  flushTimer = undefined;
  const batches = [...pending.values()];
  pending.clear();
  if (opts.atQuit) {
    // A flush still waiting for its list would not get to its write any more: those uses go now too.
    batches.unshift(...waiting);
    waiting.clear();
  }
  const write = (b: Batch, items: string[]) =>
    rpc("lang.usage.record", { profileId: b.profileId, database: b.database, items }).then(() => undefined, () => { /* best effort */ });
  const chunks = (items: string[]) => {
    const out: string[][] = [];
    for (let i = 0; i < items.length; i += MAX_PER_CALL) out.push(items.slice(i, i + MAX_PER_CALL));
    return out;
  };
  if (opts.atQuit) {
    await Promise.all(batches.flatMap((b) => chunks([...b.items]).map((c) => write(b, c))));
    return;
  }
  // Side by side: one database's slow list does not hold the others' writes.
  await Promise.all(batches.map(async (b) => {
    // Written once this database's list has arrived: written before, the list would hold these uses and the merge with
    // the ones counted here would add them twice (Gemini review 2026-12-08). The wait is bounded: a list that never
    // answers would hold this write and every later flush's. Past the limit the items are written anyway and marked,
    // so the late list's merge keeps the larger score instead of adding them up.
    const d = dbs.get(keyOf(b.profileId, b.database));
    const items = [...b.items];
    waiting.add(b);
    const listed = !d?.loading || (await settledWithin(d.loading, LIST_WAIT_MS));
    if (!waiting.delete(b)) return; // sent at quit meanwhile
    if (d && !listed && !d.loaded) {
      d.writtenEarly ??= new Set();
      for (const item of items) d.writtenEarly.add(item);
    }
    for (const c of chunks(items)) await write(b, c);
  }));
}

/**
 * L2: a disconnected or deleted profile's ranking is dropped from memory (it is read again from store.db on the next
 * completion there). Uses not yet written stay batched and are still written.
 */
export function forgetUsage(profileId: string) {
  const prefix = keyOf(profileId, ""); // the separator included, so `a` does not drop `ab`
  for (const k of [...dbs.keys()]) if (k.startsWith(prefix)) dbs.delete(k);
}

/** Tests only: the (profile, database) rankings held in memory. */
export function usageDbCount() {
  return dbs.size;
}

/** Tests only. */
export function resetUsage() {
  dbs.clear();
  pending.clear();
  waiting.clear();
  session.clear();
  clearTimeout(flushTimer);
  flushTimer = undefined;
}
