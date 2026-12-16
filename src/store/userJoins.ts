// The joins the user declared ("Remember this join", completion Phase 2 slice 3), per connection and database, kept by the
// sidecar in store.db. Read once, when completion first asks for a join there; every change goes through here.
import { create } from "zustand";
import type { UserJoin } from "../ipc/contract";
import type { DeclaredJoin } from "../editor/completion/types";
import { RpcError, rpc } from "../ipc/client";

/** After a failed read, completion's questions (one a keystroke) wait this long before another. */
export const JOINS_RETRY_MS = 30_000;

interface Entry { joins: readonly UserJoin[]; loaded: boolean; error?: string; failedAt?: number }
interface UserJoinState {
  entries: Record<string, Entry>;
  /** Reads a database's joins once; `force` again. Never throws: a failure is kept in `error`. */
  load(profileId: string, database: string, force?: boolean): Promise<void>;
  /** Keeps a join; throws what the sidecar answers. */
  add(profileId: string, database: string, join: DeclaredJoin): Promise<UserJoin>;
  remove(join: UserJoin): Promise<void>;
}

export const userJoinsKey = (profileId: string, database: string): string => `${profileId}|${database}`;
const NONE: readonly UserJoin[] = [];
const reading = new Map<string, Promise<void>>();
/** Joins removed here while their list was read: the answer may still have them. */
const removed = new Map<string, Set<string>>();

export const useUserJoins = create<UserJoinState>((set, get) => {
  const put = (key: string, change: (e: Entry) => Entry) => set((s) => ({ entries: { ...s.entries, [key]: change(s.entries[key] ?? { joins: NONE, loaded: false }) } }));
  return {
    entries: {},
    load(profileId, database, force = false) {
      const key = userJoinsKey(profileId, database), e = get().entries[key];
      if (!force && (e?.loaded || (e?.failedAt !== undefined && Date.now() - e.failedAt < JOINS_RETRY_MS))) return Promise.resolve();
      const running = reading.get(key);
      if (running) return running;
      const before = new Set(e?.joins.map((j) => j.id));
      removed.set(key, new Set());
      const p = new Promise<UserJoin[]>((resolve) => resolve(rpc("join.list", { profileId, database })))
        // One added while the list was read is in it, or kept beside it; one another window removed goes.
        .then((joins) => put(key, (now) => ({
          joins: [...(joins ?? []).filter((j) => !removed.get(key)?.has(j.id)), ...now.joins.filter((j) => !before.has(j.id) && !joins?.some((x) => x.id === j.id))], loaded: true,
        })))
        .catch((err: unknown) => put(key, (now) => ({ ...now, error: err instanceof Error ? err.message : String(err), failedAt: Date.now() })))
        .finally(() => { reading.delete(key); removed.delete(key); });
      reading.set(key, p);
      return p;
    },
    async add(profileId, database, join) {
      const saved = await rpc("join.save", { join: { ...join, id: "", profileId, database } });
      put(userJoinsKey(profileId, database), (e) => (e.joins.some((j) => j.id === saved.id) ? e : { ...e, joins: [...e.joins, saved] }));
      return saved;
    },
    async remove(join) {
      const key = userJoinsKey(join.profileId, join.database);
      try {
        await rpc("join.delete", { id: join.id });
      } catch (e) {
        if (!(e instanceof RpcError && e.appCode === "notFound")) throw e; // another window removed it: gone is gone
      }
      removed.get(key)?.add(join.id);
      put(key, (e) => ({ ...e, joins: e.joins.filter((j) => j.id !== join.id) }));
    },
  };
});

/** SchemaIndex.declaredJoins: what is read by now, the same list until it changes; the first question starts the read. */
export function declaredJoinsOf(profileId: string, database: string): readonly UserJoin[] {
  const e = useUserJoins.getState().entries[userJoinsKey(profileId, database)];
  if (!e?.loaded) void useUserJoins.getState().load(profileId, database);
  return e?.joins ?? NONE;
}
