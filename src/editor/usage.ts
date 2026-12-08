// Completion usage ranking (§9 "then usage count"): accepted items per (profile, database), kept by the sidecar in store.db
// (lang.usage.*) so the ranking survives a restart. Each use adds 1 to a score that halves every two weeks, so what was
// used lately and often comes first, and one new use of an old favourite adds 1, not its whole lifetime count back
// (completion audit, low item). Names are user data: they stay on this device and are never logged.
import { rpc } from "../ipc/client";

/** The decayed score as it stood at `last` (the sidecar keeps the same: CompletionUsageStore.Record). */
interface Entry { score: number; last: number }
interface Db { items: Map<string, Entry>; loaded: boolean; loading?: Promise<void>; scores?: Map<string, number>; scoresAt?: number }

/** Scores are decayed to the moment they are built; a tab open for days builds them again at least hourly. */
const SCORES_TTL_MS = 3600 * 1000;

/** As the sidecar's CompletionUsageStore.HalfLifeMs. */
export const HALF_LIFE_MS = 14 * 24 * 3600 * 1000;

/** `score` as it stood at `at`, decayed to `now`. */
export function decayed(score: number, at: number, now: number): number {
  return score * Math.pow(0.5, Math.max(0, now - at) / HALF_LIFE_MS);
}
const FLUSH_MS = 1500;
const MAX_PER_CALL = 64;

const dbs = new Map<string, Db>();
const pending = new Map<string, { profileId: string; database: string; items: Set<string> }>();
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
          target.items.set(u.item, { score: decayed(stored, u.lastUsedAt, last) + (prev ? decayed(prev.score, prev.last, last) : 0), last });
        }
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

/** Writes the batched uses now (also on quit). */
export async function flushUsage() {
  clearTimeout(flushTimer);
  flushTimer = undefined;
  const batches = [...pending.values()];
  pending.clear();
  for (const b of batches) {
    // Written only once this database's list has arrived: written before, the list would hold these uses and the merge
    // with the ones counted here would add them twice (Gemini review 2026-12-08).
    await dbs.get(keyOf(b.profileId, b.database))?.loading;
    const items = [...b.items];
    for (let i = 0; i < items.length; i += MAX_PER_CALL) {
      try { await rpc("lang.usage.record", { profileId: b.profileId, database: b.database, items: items.slice(i, i + MAX_PER_CALL) }); } catch { /* best effort */ }
    }
  }
}

/**
 * L2: a disconnected or deleted profile's ranking is dropped from memory (it is read again from store.db on the next
 * completion there). Uses not yet written stay batched and are still written.
 */
export function forgetUsage(profileId: string) {
  const prefix = `${profileId}`;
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
  session.clear();
  clearTimeout(flushTimer);
  flushTimer = undefined;
}
