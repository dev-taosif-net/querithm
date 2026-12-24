import { useEffect } from "react";
import { create } from "zustand";
import type { DatabaseInfo, MetaUpdatedEvent, SchemaSnapshot, SnapFk, SnapObject, SnapshotStatus } from "../ipc/contract";
import { onNotify, rpc } from "../ipc/client";
import { withTimeLimit } from "../ipc/timeLimit";
import { buildSchemaIndex } from "../editor/completion/schemaIndex";
import type { SchemaIndex } from "../editor/completion/types";
import { DIALECTS, engineTraits, foldIdentifier, isLocalEngine } from "../engines";
import { locationOf } from "../connections/auth";
import { profileDialect as dialectOf, useProfiles } from "./profiles";
import { isDisconnected, useConnections } from "./connections";
import { useLinkedServers } from "./linkedServers";
import { declaredJoinsOf } from "./userJoins";
import { useTabs, type TabState } from "./tabs";
import { detailsError, detailsGaveUp, forgetDetails, loadDetails, resetFailedDetails, wantDetails } from "./objectDetails";
import { searchColumns } from "./columnSearch";
import { NAME_INDEX_MIN } from "../editor/completion/nameIndex";
import { smallSchema } from "../editor/completion/slices";

/**
 * Cached schema per (profile, database), used by tier-1 completion and the explorer (§9, §8 Lazy explorer). A tab on a
 * session-owned engine (SQLite, Phase D0d) has an entry of its own per session: its in-memory database, or the shared
 * file snapshot plus its temporary objects.
 */
export interface SnapEntry {
  key: string;
  profileId: string;
  database: string;
  /** The session whose own view this is (a session-owned engine's tab); absent for the shared snapshot. */
  sessionId?: string;
  status: SnapshotStatus | "loading";
  snapshot?: SchemaSnapshot;
  index?: SchemaIndex;
  version: number;
  error?: string | null;
  /**
   * When the last load failed, or answered "error" with no objects (Date.now()); ensure() retries an entry with nothing
   * cached after retryDelay(retries).
   */
  failedAt?: number;
  /** Failed loads in a row with nothing cached (completion audit 2026-11-25, M21: the wait between retries doubles). */
  retries?: number;
  /**
   * A change the engine told of did not get in (a patch or a reload that failed): the schema held misses it, whatever the
   * status says, until a load that began after this moment (a number of seqCounter) is in. The next update reads it whole.
   */
  incomplete?: number;
}

/** Least time between two retries of a schema load that failed with nothing cached. */
export const RETRY_MS = 5000;
/** The longest wait between two retries of a schema that still cannot be read. */
export const MAX_RETRY_MS = 60_000;

/** The wait before retry number `retries` + 1: RETRY_MS, doubling up to MAX_RETRY_MS. */
export const retryDelay = (retries = 0) => Math.min(MAX_RETRY_MS, RETRY_MS * 2 ** Math.min(retries, 8));

/** An entry with no object to show: completion and the explorer have nothing of this database yet. */
const holdsNothing = (e: SnapEntry) => !e.snapshot?.objects?.length;

/**
 * Retries of a load that failed with nothing cached, before ensure() stops asking (about five minutes of waits): a
 * schema that still cannot be read then waits for the user's refresh or a reconnect, so a password changed meanwhile
 * does not turn into a failed login every minute. A load the engine refused for a missing password (needsSecret) is
 * not retried at all.
 */
export const MAX_RETRIES = 8;

/** ensure() will retry this entry's load (after retryDelay(retries)): it failed, holds nothing, retries are left. */
export const willRetry = (e: SnapEntry) => holdsNothing(e) && e.status === "error" && e.failedAt !== undefined && (e.retries ?? 0) < MAX_RETRIES;

/**
 * M22: how often the schema of a database an open tab reads is checked against the server while the app runs (an
 * incremental meta.refresh: one catalog query, objects re-read only where they changed). DDL from outside the app was
 * never seen before a restart or a manual refresh.
 */
export const FRESHNESS_MS = 10 * 60_000;
/** The least time between two checks of one database when the window gets the focus back. */
export const FOCUS_CHECK_MS = 2 * 60_000;

/**
 * A database's cache key, by its exact name (Phase D0e identity): PostgreSQL's "Sales" and "sales" are two databases,
 * and the sidecar keeps names exact, so the webview never folds case and never merges two of them into one entry. A
 * session's own view (Phase D0d) adds its session id after a separator no database name holds.
 */
export const snapKey = (profileId: string, database: string, sessionId?: string) =>
  sessionId ? `${profileId}|${database}\u001f${sessionId}` : `${profileId}|${database}`;

/** Which snapshot to read: the shared one of a profile's database, or one session's own view of it. */
export interface SnapScope {
  profileId: string;
  database: string;
  sessionId?: string;
}

/**
 * The snapshot a tab reads. A server engine: the shared one of its profile and database. A session-owned engine
 * (SQLite): its session's own view once the session is open; before that, a file database's shared snapshot (the same
 * file, without temporary objects) and, for an in-memory database, none — it does not exist until the tab opens it.
 */
export function tabScope(t: Pick<TabState, "profileId" | "database" | "sessionId"> | undefined): SnapScope | undefined {
  if (!t?.profileId || !t.database) return undefined;
  const profile = useProfiles.getState().byId(t.profileId);
  if (!isLocalEngine(profile?.engine)) return { profileId: t.profileId, database: t.database };
  if (t.sessionId) return { profileId: t.profileId, database: t.database, sessionId: t.sessionId };
  if (profile && locationOf(profile) === "memory") return undefined;
  return { profileId: t.profileId, database: t.database };
}

/** The key of a tab's snapshot (tabScope), or undefined when the tab reads none. */
export function tabSnapKey(t: Pick<TabState, "profileId" | "database" | "sessionId"> | undefined): string | undefined {
  const s = tabScope(t);
  return s && snapKey(s.profileId, s.database, s.sessionId);
}

/** The tab's cached schema (tabScope). */
export function tabSnapshot(t: Pick<TabState, "profileId" | "database" | "sessionId"> | undefined): SnapEntry | undefined {
  const k = tabSnapKey(t);
  return k ? useSnapshots.getState().entries[k] : undefined;
}

/** Loads a tab's schema once (tabScope); nothing for a tab without a database or an in-memory one without its session. */
export function ensureTabSnapshot(t: Pick<TabState, "profileId" | "database" | "sessionId"> | undefined) {
  const s = tabScope(t);
  if (s) useSnapshots.getState().ensure(s.profileId, s.database, s.sessionId);
}

/**
 * What a tool tab or dialog (ER diagram, schema / data compare, import) was opened on: a profile's database and, for a
 * session-owned engine, the query tab session it was opened from (ownSessionFor).
 */
export interface ToolBinding {
  profileId?: string;
  database?: string;
  sessionId?: string;
}

/** A session-owned engine's binding whose session a query tab still holds on the same database. */
const holds = (tabs: Record<string, TabState>, b: ToolBinding | undefined) =>
  !!b?.sessionId &&
  isLocalEngine(useProfiles.getState().byId(b.profileId)?.engine) &&
  Object.values(tabs).some((t) => t.sessionId === b.sessionId && t.profileId === b.profileId && t.database === b.database);

/**
 * The session a tool opened on a profile's database reads through (Phase D0d): for a session-owned engine (SQLite,
 * DuckDB), the session of a query tab on that database — the active tab first, whose view the explorer shows, else
 * another one —; undefined for a server engine (its one shared snapshot) and when no tab holds a session there.
 */
export function ownSessionFor(profileId: string | undefined, database: string | undefined): string | undefined {
  if (!profileId || !database || !isLocalEngine(useProfiles.getState().byId(profileId)?.engine)) return undefined;
  const { tabs, activeId } = useTabs.getState();
  const on = (t: TabState | undefined): t is TabState => !!t?.sessionId && t.profileId === profileId && t.database === database;
  const active = activeId ? tabs[activeId] : undefined;
  return (on(active) ? active : Object.values(tabs).find(on))?.sessionId;
}

/**
 * The binding's session while a query tab still holds it on the same database (a closed tab's session is gone); never
 * for a server engine, whose tools go through the explorer's session.
 */
export function heldSession(b: ToolBinding | undefined): string | undefined {
  return holds(useTabs.getState().tabs, b) ? b!.sessionId : undefined;
}

/**
 * The session a tool's requests go through: its query tab session while a tab holds it (that session's own view; an
 * in-memory database exists only there), else the explorer's session on the profile (connecting first).
 */
export async function toolSession(b: ToolBinding): Promise<string> {
  return heldSession(b) ?? (await useConnections.getState().sessionFor(b.profileId!));
}

/**
 * The snapshot a tool reads: tabScope over its binding, with the session only while a tab holds it. A server engine:
 * the shared snapshot. A session-owned engine: that session's own view; once the session is gone, a file database's
 * shared snapshot and, for an in-memory database (it went with its session), none.
 */
export function toolScope(b: ToolBinding | undefined): SnapScope | undefined {
  return tabScope(b && { profileId: b.profileId, database: b.database, sessionId: heldSession(b) });
}

/**
 * A tool's snapshot entry (toolScope), re-read as tabs open and close sessions, and loaded once unless `load` is false
 * (the import wizard only reads what is cached). `scope` is undefined when there is nothing to read: no database
 * picked, or an in-memory database whose session is gone.
 */
export function useToolSnapshot(b: ToolBinding | undefined, load = true): { scope: SnapScope | undefined; entry: SnapEntry | undefined } {
  // Re-rendered as tabs open and close the binding's session, and as profiles change (engine, location).
  useTabs((s) => holds(s.tabs, b));
  useProfiles((s) => s.profiles);
  const scope = toolScope(b);
  const key = scope && snapKey(scope.profileId, scope.database, scope.sessionId);
  const entry = useSnapshots((s) => (key ? s.entries[key] : undefined));
  useEffect(() => {
    if (scope && load) useSnapshots.getState().ensure(scope.profileId, scope.database, scope.sessionId);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, load]);
  return { scope, entry };
}

/** `sessionId` in a scoped request only when there is one (server engines send what they always sent). */
export const sessionParam = (sessionId: string | undefined) => (sessionId ? { sessionId } : {});

/**
 * The schema a profile's sign-in owns, where unqualified names resolve to it (DialectTraits.loginSchema: Oracle): the
 * user name as the server spells it, a "quoted" one exact. ALTER SESSION SET CURRENT_SCHEMA in a script moves it only for
 * the sidecar's tier 2 (OracleLanguageService.CurrentSchemaAt).
 */
export function loginSchemaOf(profileId: string): string | null {
  const p = useProfiles.getState().byId(profileId);
  if (!p?.username || !DIALECTS[dialectOf(profileId)].loginSchema) return null;
  const user = p.username.trim();
  const quoted = user.length > 1 && user.startsWith('"') && user.endsWith('"');
  return foldIdentifier(quoted ? user.slice(1, -1) : user, quoted, dialectOf(profileId)) || null;
}

function databasesOf(profileId: string): string[] {
  return useConnections.getState().servers[profileId]?.databases.map((d) => d.name) ?? [];
}

function isMemoryProfile(profileId: string): boolean {
  const p = useProfiles.getState().byId(profileId);
  return !!p && locationOf(p) === "memory";
}

/**
 * Databases read only because a script names a table of theirs (completion Phase 2 C6), by entry key, with when they were
 * last asked for. Their snapshots can be large: at most MAX_OTHER_DATABASES are held, and one no tab reads and nobody
 * asked for in OTHER_IDLE_MS is dropped (dropIdleDatabases). A plain ensure() (a tab, the Explorer, a tool) makes the
 * database one of theirs, kept as before.
 */
const borrowed = new Map<string, { profileId: string; database: string; usedAt: number }>();
/** How long a database read only for a script's names stays cached after the last time one was asked for. */
export const OTHER_IDLE_MS = 30 * 60_000;
/**
 * The most databases held only for scripts' names: half of the sidecar's 16 shared snapshots (SchemaCache.MaxSnapshots), so
 * they leave room for the tabs' and the Explorer's own, and tier 2 holds the same ones. Past it the one not asked for the
 * longest makes room, whatever its connection; when all are in use each connection may still hold this many of its own, so
 * what one server's scripts name never refuses another's.
 */
export const MAX_OTHER_DATABASES = 8;
/**
 * A database asked for this recently is in use and makes no room: a statement that names more than fit would otherwise
 * read them in a circle, each keystroke dropping what the next one asks for. The ones that do not fit say so.
 */
export const OTHER_BUSY_MS = 60_000;
/**
 * How long a read of one counts as running: the event that says it ended can be lost (a profile saved meanwhile, an open
 * transaction), and then it holds no place any more, and is asked for again if nothing of it ever came.
 */
export const OTHER_READ_MS = 60_000;
/** The most reads of such databases of one connection at a time: first loads, retries and refreshes together. */
export const MAX_OTHER_LOADS = 2;

/** Whether the app holds an open session on this server: the Explorer's, or a tab's. */
function hasSession(profileId: string): boolean {
  return useConnections.getState().servers[profileId]?.status === "connected"
    || Object.values(useTabs.getState().tabs).some((t) => t.profileId === profileId && !!t.sessionId);
}

/** The keys of the snapshots the open tabs read. */
const tabKeys = () => new Set(Object.values(useTabs.getState().tabs).map(tabSnapKey));

/**
 * Whether the sidecar still reads a database it answered for without its schema's current state: `empty` and `stale` have
 * a refresh of their own running, for OTHER_READ_MS at most (longer, and it is stale for another reason).
 */
const inSidecar = (e: SnapEntry) =>
  (e.status === "refreshing" || e.status === "empty" || e.status === "stale") && Date.now() - (checkedAt.get(e.key) ?? 0) < OTHER_READ_MS;

/** Its first read never ended: nothing came of it, and nothing says it failed. */
const lost = (e: SnapEntry) => (e.status === "empty" || e.status === "refreshing") && holdsNothing(e) && !inSidecar(e);

/** Whether another read of a borrowed database of this connection may start (MAX_OTHER_LOADS). */
function mayReadOther(profileId: string): boolean {
  const { entries } = useSnapshots.getState();
  let reading = 0;
  for (const [k, b] of borrowed) {
    const e = b.profileId === profileId ? entries[k] : undefined;
    if (e && (e.status === "loading" || inSidecar(e))) reading++;
  }
  return reading < MAX_OTHER_LOADS;
}

/** The borrowed database that makes room for another one of this connection: undefined while there is room, null when all are in use. */
function makesRoom(profileId: string, now = Date.now()): string | null | undefined {
  if (borrowed.size < MAX_OTHER_DATABASES) return undefined;
  const inTabs = tabKeys();
  let oldest: string | undefined, at = now - OTHER_BUSY_MS, own = 0;
  for (const [k, b] of borrowed) {
    if (b.profileId === profileId) own++;
    if (b.usedAt < at && !inTabs.has(k)) { oldest = k; at = b.usedAt; }
  }
  return oldest ?? (own < MAX_OTHER_DATABASES ? undefined : null);
}

/** A statement names these databases: each is in use before the first of them asks for room (otherDatabase). */
function nameDatabases(profileId: string, databases: readonly string[]): void {
  const now = Date.now();
  for (const db of databases) {
    const b = borrowed.get(snapKey(profileId, db));
    if (b) b.usedAt = now;
  }
}

/** Drops entries of the cache with what the freshness check and the sequences held of them. */
function dropEntries(keys: readonly string[]): void {
  if (!keys.length) return;
  for (const k of keys) forgetKey(k);
  useSnapshots.setState((s) => ({ entries: Object.fromEntries(Object.entries(s.entries).filter(([k]) => !keys.includes(k))) }));
}

/**
 * The cached schema of another database of a connection that a script names (`otherdb.t`), read on first use. Called from
 * a keystroke: it never waits, and without an open session on the server it starts nothing (a keystroke never connects
 * one). The read runs once, MAX_OTHER_LOADS at a time; a failed one is retried with ensure()'s growing waits and limit.
 * Undefined for one nothing was read of: what it waits for is otherDatabaseWaits().
 */
export function otherDatabase(profileId: string, database: string): SnapEntry | undefined {
  const k = snapKey(profileId, database);
  const store = useSnapshots.getState();
  const held = borrowed.get(k);
  if (held) held.usedAt = Date.now();
  let e: SnapEntry | undefined = store.entries[k];
  if (e && held && lost(e) && hasSession(profileId) && mayReadOther(profileId)) { dropEntries([k]); e = undefined; }
  if ((e && !willRetry(e)) || isDisconnected(profileId) || !hasSession(profileId)) return e;
  if (e && Date.now() - e.failedAt! < retryDelay(e.retries)) return e; // not due yet
  if (!mayReadOther(profileId)) return e; // asked again when one of them is in (the open list refreshes)
  if (!e) {
    for (let out = makesRoom(profileId); out !== undefined; out = makesRoom(profileId)) {
      if (out === null) return undefined;
      dropEntries([out]);
    }
  }
  store.ensure(profileId, database);
  if (!e || held) borrowed.set(k, { profileId, database, usedAt: Date.now() });
  return useSnapshots.getState().entries[k];
}

/**
 * Why otherDatabase() has nothing of a database: `session` (none is open on the server), `full` (MAX_OTHER_DATABASES are
 * in use), `turn` (others are being read first). Undefined when its read runs, ran, or starts with the next question.
 */
export function otherDatabaseWaits(profileId: string, database: string): "session" | "full" | "turn" | undefined {
  if (useSnapshots.getState().entries[snapKey(profileId, database)]) return undefined;
  if (isDisconnected(profileId) || !hasSession(profileId)) return "session";
  return makesRoom(profileId) === null ? "full" : mayReadOther(profileId) ? undefined : "turn";
}

/** SchemaIndex.otherDatabase of a connection's indexes: null until something of the database is read. */
export function otherDatabaseOf(profileId: string): NonNullable<SchemaIndex["otherDatabase"]> {
  return (database) => {
    const index = otherDatabase(profileId, database)?.index;
    return index?.objects.length ? index : null;
  };
}

/** Drops the databases read only for a script's names that nobody asked for in OTHER_IDLE_MS and no tab reads. */
export function dropIdleDatabases(now = Date.now()): void {
  const inTabs = tabKeys();
  dropEntries([...borrowed].filter(([k, b]) => now - b.usedAt > OTHER_IDLE_MS && !inTabs.has(k)).map(([k]) => k));
}

/** Borrowed databases due for a freshness check, refreshed MAX_OTHER_LOADS at a time as the ones before them end. */
const toRefresh = new Set<string>();
let refreshing = false;
function refreshBorrowed(): void {
  if (refreshing) return; // a refresh that starts changes the store, which asks again
  refreshing = true;
  try {
    for (const k of toRefresh) {
      const b = borrowed.get(k), e = useSnapshots.getState().entries[k];
      if (b && e?.snapshot && e.status !== "loading" && e.status !== "refreshing" && hasSession(b.profileId)) {
        if (!mayReadOther(b.profileId)) continue;
        void useSnapshots.getState().refresh(b.profileId, b.database, false);
      }
      toRefresh.delete(k);
    }
  } finally {
    refreshing = false;
  }
}

/** Tests only: how many databases are held only for a script's names. */
export const otherDatabasesHeld = () => borrowed.size;

/**
 * The completion index of an entry's snapshot, with the way to the connection's other databases (none on a file's own
 * session) and, for a schema sent by name, to the details of its objects.
 */
function indexOf(snap: SchemaSnapshot, entry: Pick<SnapEntry, "key" | "profileId">): SchemaIndex {
  const { key, profileId } = entry;
  const idx = buildSchemaIndex(snap, dialectOf(profileId), databasesOf(profileId), loginSchemaOf(profileId));
  idx.declaredJoins = () => declaredJoinsOf(profileId, snap.database);
  if (!isLocalEngine(useProfiles.getState().byId(profileId)?.engine)) {
    idx.otherDatabase = otherDatabaseOf(profileId);
    idx.namesDatabases = (databases) => nameDatabases(profileId, databases);
  }
  if (snap.namesOnly) idx.details = { want: (objects) => wantDetails(key, objects), error: (o) => detailsError(key, o), gaveUp: (o) => detailsGaveUp(key, o), load: (objects) => loadDetails(key, objects) };
  if (snap.namesOnly) idx.searchColumns = (query) => searchColumns(key, idx.byId, query);
  if (!smallSchema(idx)) warmSoon(key, idx);
  return idx;
}

const serverIndexes = new WeakMap<readonly DatabaseInfo[], SchemaIndex>();

/**
 * What completion knows in a tab with no database chosen, on an engine where that is usual (EngineTraits.databaseOptional):
 * the server's databases and the way to each one's objects, no objects of its own. Built once for a connection's list.
 */
export function serverIndex(profileId: string | undefined): SchemaIndex | undefined {
  const server = profileId ? useConnections.getState().servers[profileId] : undefined;
  if (!server?.databases.length || !engineTraits(useProfiles.getState().byId(profileId)?.engine).databaseOptional) return undefined;
  let idx = serverIndexes.get(server.databases);
  if (!idx) {
    idx = indexOf({ profileId: server.profileId, database: "", status: "fresh", objects: [], fks: [], serverVersion: server.serverVersion }, { key: snapKey(server.profileId, ""), profileId: server.profileId });
    serverIndexes.set(server.databases, idx);
  }
  return idx;
}

/**
 * Sorts a large schema's names (about 100 ms for 100,000) a moment after they came, so the first key typed after FROM does
 * not pay for it, then works out what its names say of joins and which tables have a column, a few milliseconds at a time.
 * Only for the index still held then: a schema that changes again meanwhile is sorted once.
 */
function warmSoon(key: string, idx: SchemaIndex): void {
  const held = () => useSnapshots.getState().entries[key]?.index?.byId === idx.byId;
  setTimeout(() => {
    if (!held()) return;
    void Promise.all([import("../editor/completion/complete"), import("../editor/completion/joinGraph"), import("../editor/completion/columnIndex")]).then(async ([names, joins, columns]) => {
      if (!held()) return;
      if (idx.objects.length >= NAME_INDEX_MIN) names.warmNames(idx);
      await joins.warmJoins(idx, held);
      await columns.warmColumns(idx, held);
    }).catch(() => { /* the first key sorts them; joins say what the foreign keys do */ });
  }, 200);
}

/**
 * The shared snapshot of a file database, for a session's view of it: the one held, unless it is being read or patched, or
 * misses a change (its objects are not known to be the store's then). None for an in-memory database, whose objects are the session's alone.
 */
function sharedSnapshot(profileId: string, database: string): SchemaSnapshot | undefined {
  const k = snapKey(profileId, database);
  const e = isMemoryProfile(profileId) ? undefined : useSnapshots.getState().entries[k];
  return e?.snapshot?.objects.length && e.status !== "loading" && e.status !== "error" && e.incomplete === undefined && !updating.has(k) ? e.snapshot : undefined;
}

/**
 * meta.snapshot. A session's view of a file database holds the shared objects and its own few (temporary tables): where the
 * shared ones are here already, only its own are sent, and every tab of the file holds the same objects instead of a copy
 * (completion Phase 2 slice 7).
 */
async function readSnapshot(profileId: string, database: string, sessionId: string | undefined): Promise<SchemaSnapshot> {
  const scope = { profileId, database, ...sessionParam(sessionId) };
  if (!sessionId || !sharedSnapshot(profileId, database)) return rpc("meta.snapshot", scope);
  const own = await rpc("meta.snapshot", { ...scope, own: true });
  // Read now, not before: a change that arrived meanwhile is in it. A later one patches the view like the shared entry.
  const shared = sharedSnapshot(profileId, database);
  if (!shared) return rpc("meta.snapshot", scope);
  return {
    ...shared, sessionId, status: own.status, refreshedAt: own.refreshedAt, serverVersion: own.serverVersion, error: own.error, notes: own.notes,
    searchPath: own.searchPath ?? shared.searchPath, nameRules: own.nameRules ?? shared.nameRules,
    objects: own.objects.length ? [...shared.objects, ...own.objects] : shared.objects,
    fks: own.fks.length ? [...shared.fks, ...own.fks] : shared.fks,
  };
}

interface SnapStore {
  entries: Record<string, SnapEntry>;
  /** Loads a database's schema once; a server the user disconnected is skipped (nothing of it is shown). */
  ensure(profileId: string, database: string, sessionId?: string): void;
  load(profileId: string, database: string, sessionId?: string): Promise<void>;
  refresh(profileId: string, database: string, full?: boolean, sessionId?: string): Promise<void>;
  get(profileId?: string, database?: string, sessionId?: string): SnapEntry | undefined;
  /** Drop every cached database of a profile (on disconnect), session views included. */
  forget(profileId: string): void;
  /**
   * The engine restarted (or stopped): no refresh or load it was running will report back. An entry left "refreshing" or
   * "loading" goes back to "stale" (its cached schema kept), so a refresh can start again — before, it stayed
   * "refreshing" for good and every refresh asked for it was refused (M21).
   */
  engineRestarted(): void;
}

/** When each entry was last read or checked (Date.now()), for the freshness check (M22). */
const checkedAt = new Map<string, number>();

/** Tests only: how many entries the freshness check remembers. */
export const freshnessChecksHeld = () => checkedAt.size;

/** Bumped by engineRestarted(): a load or refresh the restart overtook does not write its answer over the newer state. */
let restarts = 0;

/**
 * Per entry, bumped by each load and by each patch a meta.updated applies: an answer that comes back after a newer load
 * started (or a patch landed) is older than what the entry holds, and is dropped (code audit 2026-11-26, H10).
 */
const loadSeq = new Map<string, number>();
/** Sequence numbers come from one counter, never reused: an entry's can be dropped (forgetSeqs) with a load in flight. */
let seqCounter = 0;
const nextSeq = (k: string) => {
  const seq = ++seqCounter;
  loadSeq.set(k, seq);
  return seq;
};

/**
 * Per entry, the refresh() whose answer it waits for: a refresh forgotten in flight (a disconnect, then a reconnect)
 * that fails later does not fail the one started after it (M19).
 */
const refreshSeq = new Map<string, number>();

/**
 * An entry is gone: what the freshness check, the load and refresh sequences and the patch queue held of it goes too
 * (R3: session views piled up; M19: a patch still hung held the next one up after a reconnect).
 */
const forgetKey = (k: string) => {
  checkedAt.delete(k);
  loadSeq.delete(k);
  refreshSeq.delete(k);
  updating.delete(k);
  borrowed.delete(k);
  forgetDetails(k);
};

/** Tests only: how many entries the load sequence remembers. */
export const loadSeqsHeld = () => loadSeq.size;

/** SnapEntry.incomplete, carried on. */
const missing = (e: SnapEntry | undefined) => (e?.incomplete === undefined ? {} : { incomplete: e.incomplete });

/** An entry without the bookkeeping of a failure (a read that succeeded). */
const succeeded = (e: SnapEntry): SnapEntry => {
  const { failedAt: _f, retries: _r, ...rest } = e;
  return { ...rest, error: null };
};

export const useSnapshots = create<SnapStore>((set, get) => {
  const put = (e: SnapEntry) => set((s) => ({ entries: { ...s.entries, [e.key]: e } }));

  return {
    entries: {},
    ensure(profileId, database, sessionId) {
      const k = snapKey(profileId, database, sessionId);
      if (isDisconnected(profileId)) return;
      borrowed.delete(k); // somebody's own now (otherDatabase)
      const e = get().entries[k];
      // A load that failed with nothing cached is retried, at most once per RETRY_MS (completion calls this per request).
      const retry = !!e && willRetry(e) && Date.now() - e.failedAt! >= retryDelay(e.retries);
      if (!e || retry) void get().load(profileId, database, sessionId);
    },
    async load(profileId, database, sessionId) {
      if (isDisconnected(profileId)) return;
      const k = snapKey(profileId, database, sessionId);
      const scope = { profileId, database, ...sessionParam(sessionId) };
      const prev = get().entries[k];
      const generation = restarts;
      const seq = nextSeq(k);
      // An entry with nothing to show is "loading" while the load runs; an empty "error" snapshot being retried kept
      // "error" without its retry count, and a restart meanwhile left it never retried (code audit 2026-11-26, H9).
      put({ key: k, ...scope, status: prev && !holdsNothing(prev) ? prev.status : "loading", snapshot: prev?.snapshot, index: prev?.index, version: (prev?.version ?? 0) + 1, ...missing(prev) });
      // Overtaken: a newer load started or a patch landed (either answer is newer), or the engine restarted meanwhile.
      const overtaken = () => loadSeq.get(k) !== seq || restarts !== generation;
      try {
        const snapshot = await readSnapshot(profileId, database, sessionId);
        const now = get().entries[k];
        if (!now || isDisconnected(profileId) || overtaken()) return; // forgotten (disconnected, session closed), or overtaken
        checkedAt.set(k, Date.now());
        forgetDetails(k, true); // of the objects this snapshot replaces
        // The engine's last refresh failed and nothing was ever read: retried like a failed load (M21), not left empty.
        const failed = snapshot.status === "error" && !snapshot.objects?.length;
        put({
          key: k, ...scope, status: snapshot.status, snapshot, index: indexOf(snapshot, { key: k, profileId }), version: (now.version ?? 0) + 1, error: snapshot.error,
          ...(failed ? { failedAt: Date.now(), retries: (prev?.failedAt !== undefined ? (prev.retries ?? 0) + 1 : 0) } : {}),
          // A patch failed while this was read: the answer may be older than what that patch was about.
          ...(now.incomplete !== undefined && now.incomplete > seq ? missing(now) : {}),
        });
      } catch (e) {
        const now = get().entries[k];
        // The engine restarted meanwhile: this load asked the old one, and engineRestarted() already set the entry.
        if (!now || isDisconnected(profileId) || overtaken()) return;
        // A failed reload keeps the schema already cached: completion and the explorer go on with it (§9) instead of
        // losing every table until the next successful load. A missing password is not retried (MAX_RETRIES).
        const noRetry = (e as { appCode?: string } | null)?.appCode === "needsSecret";
        put({
          key: k, ...scope, status: "error", snapshot: now.snapshot, index: now.index, version: now.version + 1,
          error: e instanceof Error ? e.message : String(e), failedAt: Date.now(),
          retries: noRetry ? MAX_RETRIES : prev?.failedAt !== undefined ? (prev.retries ?? 0) + 1 : 0,
          // One that holds no objects too: an empty database's schema is cached as well, and what was created since is not in it.
          incomplete: ++seqCounter,
        });
      }
    },
    async refresh(profileId, database, full = false, sessionId) {
      if (isDisconnected(profileId)) return;
      const k = snapKey(profileId, database, sessionId);
      const prev = get().entries[k];
      if (prev?.status === "refreshing" || prev?.status === "loading") return;
      // The last failure's time goes (M18: the status row said "the load failed" while this refresh ran); its retry
      // count stays, so a refresh that fails too goes on counting.
      const { failedAt: _f, ...rest } = prev ?? ({} as Partial<SnapEntry>);
      const pending: SnapEntry = { ...rest, key: k, profileId, database, sessionId,
        status: "refreshing", error: null, version: (prev?.version ?? 0) + 1 };
      put(pending);
      checkedAt.set(k, Date.now());
      const generation = restarts;
      const seq = ++seqCounter;
      refreshSeq.set(k, seq);
      try {
        await rpc("meta.refresh", { profileId, database, full, ...sessionParam(sessionId) });
      } catch (e) {
        // Handle fire-and-forget refresh actions too, keeping their cached schema and Retry available. A refresh the old
        // engine fails after a restart says nothing of the one the new engine may be running now (H10).
        const now = get().entries[k];
        if (!now || now.status !== "refreshing" || isDisconnected(profileId) || restarts !== generation || refreshSeq.get(k) !== seq) return;
        // A missing password is not retried, as for a load (MAX_RETRIES).
        const noRetry = (e as { appCode?: string } | null)?.appCode === "needsSecret";
        put({ ...now, status: "error", error: e instanceof Error ? e.message : String(e), failedAt: Date.now(), version: now.version + 1, ...(noRetry ? { retries: MAX_RETRIES } : {}) });
      }
    },
    get(profileId, database, sessionId) {
      if (!profileId || !database) return undefined;
      return get().entries[snapKey(profileId, database, sessionId)];
    },
    forget(profileId) {
      for (const e of Object.values(get().entries)) if (e.profileId === profileId) forgetKey(e.key);
      set((s) => ({ entries: Object.fromEntries(Object.entries(s.entries).filter(([, e]) => e.profileId !== profileId)) }));
    },
    engineRestarted() {
      restarts++;
      // No patch of the old engine's is waited for any more: their answers are dropped (R3-3), and the queue would
      // hold the new engine's patches up to UPDATE_WAIT_MS (M19).
      updating.clear();
      // An entry that holds nothing yet (its first load) is dropped rather than left "stale" and empty: nothing ever
      // loaded it again (M4). ensure() loads a missing entry, and the explorer asks for one it does not have. So is one
      // the old engine had not read yet ("empty", or "stale" with nothing): no refresh of the old engine will fill it (L9).
      const running = (e: SnapEntry) => e.status === "refreshing" || e.status === "loading";
      const dropped = (e: SnapEntry) => (running(e) || e.status === "empty" || e.status === "stale") && holdsNothing(e);
      for (const e of Object.values(get().entries)) if (dropped(e)) forgetKey(e.key);
      set((s) => ({
        entries: Object.fromEntries(Object.entries(s.entries).flatMap(([k, e]) =>
          dropped(e) ? [] : [[k, running(e) ? { ...e, status: "stale" as const, version: e.version + 1 } : e]])),
      }));
    },
  };
});

/**
 * M22: an incremental refresh of each database an open tab reads whose schema was last read or checked `minAge` ago or
 * longer, on a connected server only — a check never connects one. Runs every FRESHNESS_MS and when the window gets the
 * focus back (at most every FOCUS_CHECK_MS per database).
 */
export function checkFreshness(minAge: number) {
  dropIdleDatabases();
  // Nobody is looking: a catalog query on every connected server every 10 minutes, all night, helps no one.
  if (typeof document !== "undefined" && document.hidden) return;
  const now = Date.now();
  const store = useSnapshots.getState();
  const tabs = Object.values(useTabs.getState().tabs);
  // A database a tab holds an open transaction on: its catalog read can wait on that transaction's DDL (SQL Server),
  // and the sidecar defers the read until the transaction ends anyway (H11).
  const busy = new Set<string>();
  for (const t of tabs) {
    const sc = t.txState && t.txState !== "none" ? tabScope(t) : undefined;
    if (sc) busy.add(snapKey(sc.profileId, sc.database, sc.sessionId));
  }
  const seen = new Set<string>();
  for (const t of tabs) {
    const sc = tabScope(t);
    const k = sc && snapKey(sc.profileId, sc.database, sc.sessionId);
    if (!sc || !k || seen.has(k) || busy.has(k)) continue;
    seen.add(k);
    const e = store.entries[k];
    if (!e?.snapshot || e.status === "loading" || e.status === "refreshing") continue;
    if (useConnections.getState().servers[sc.profileId]?.status !== "connected") continue;
    if (now - (checkedAt.get(k) ?? 0) < minAge) continue;
    checkedAt.set(k, now);
    void store.refresh(sc.profileId, sc.database, false, sc.sessionId);
  }
  // And the other databases the scripts named since the last round (completion Phase 2 C6), a few at a time.
  for (const [k, b] of borrowed) if (!seen.has(k) && now - b.usedAt < FRESHNESS_MS && now - (checkedAt.get(k) ?? 0) >= minAge) toRefresh.add(k);
  refreshBorrowed();
}

// A read of a borrowed database that ends lets the next one start.
useSnapshots.subscribe((s, prev) => { if (toRefresh.size && s.entries !== prev.entries) refreshBorrowed(); });

/**
 * A server's "Refresh databases": the database list again, then a metadata refresh (the same incremental one as a
 * database's "Refresh metadata") of every online database whose catalog is loaded. A database not loaded yet needs
 * none: its first load asks the sidecar, which refreshes a catalog not read this launch or gone stale.
 */
export async function refreshServer(profileId: string): Promise<void> {
  await useConnections.getState().refreshDatabases(profileId);
  const server = useConnections.getState().servers[profileId];
  if (!server || isDisconnected(profileId)) return;
  const online = new Set(server.databases.filter((d) => !d.state || d.state.toUpperCase() === "ONLINE").map((d) => d.name));
  const store = useSnapshots.getState();
  const loaded = Object.values(store.entries).filter((e) => e.profileId === profileId && !e.sessionId && online.has(e.database));
  const linked = useLinkedServers.getState();
  const reloadLinked = !!linked.servers[profileId];
  linked.forget(profileId);
  await Promise.all([
    ...loaded.map((e) => store.refresh(profileId, e.database, false)),
    ...(reloadLinked ? [linked.loadServers(profileId, true)] : []),
  ]);
}

/**
 * The patch each entry is applying: the meta.updated events of one entry apply one after another, in the order they came
 * (H10: with two patches in flight, the older one answering last wrote its objects over the newer ones).
 */
const updating = new Map<string, Promise<void>>();

/**
 * The longest a patch waits for the one before it (CLAUDE §4, no unbounded waits): an RPC the engine never answers
 * holds up the next patches of that database this long at most, not for good.
 */
export const UPDATE_WAIT_MS = 30_000;

function applyUpdate(entry: SnapEntry, e: MetaUpdatedEvent): Promise<void> {
  const k = entry.key;
  const before = updating.get(k);
  // true: the one before is still running after UPDATE_WAIT_MS (it may be a full reload this patch cannot build on).
  const gaveUp = before
    ? withTimeLimit(before.then(() => false), UPDATE_WAIT_MS, "the previous schema update is still running").catch(() => true)
    : Promise.resolve(false);
  const next = gaveUp.then((reload) => {
    // Read again: an earlier patch, a load or a forget may have changed the entry while this one waited.
    const cur = useSnapshots.getState().entries[k];
    return cur ? applyUpdateNow(cur, e, reload) : undefined;
  });
  const settled: Promise<void> = next.catch(() => {}).finally(() => { if (updating.get(k) === settled) updating.delete(k); });
  updating.set(k, settled);
  return next;
}

/** meta.updated patches one entry in place: only changed objects are re-fetched (§8 step 4, §12). */
async function applyUpdateNow(entry: SnapEntry, e: MetaUpdatedEvent, reload = false) {
  const store = useSnapshots.getState();
  const { key: k, profileId, database, sessionId } = entry;
  // `reload`: this event gave up waiting on the one before, which may be a full reload or a patch still running: the
  // schema is read again whatever this event says. A status event that only set its status let the next patch start
  // from the hung one's sequence, and one of the two was lost while the entry read fresh (R2, R3-2).
  if (reload) {
    await store.load(profileId, database, sessionId);
    return;
  }
  // Status only: a refresh started or failed, or DDL ran in an open pooled transaction (H11: the sidecar marks the
  // snapshot stale and reads it when the transaction ends, so nothing is read again now — before, a full reload).
  if (e.status === "refreshing" || e.status === "error" || (e.status === "stale" && !e.full && !e.changedIds)) {
    // A failed refresh of a database with nothing cached is retried by ensure() (M21), like a failed load; the retry
    // is counted by the load that ensure() starts, once per cycle.
    useSnapshots.setState((s) => {
      const cur = s.entries[k];
      if (!cur) return s;
      const retry = e.status === "error" && holdsNothing(cur) ? { failedAt: Date.now(), retries: cur.retries ?? 0 } : {};
      // A refresh that starts clears the last failure's message (L2: every "refreshing" event brought it back).
      const error = e.status === "refreshing" ? null : e.error ?? cur.error;
      return { entries: { ...s.entries, [k]: { ...cur, status: e.status, error, version: cur.version + 1, ...retry } } };
    });
    return;
  }
  // A refresh that ends stale (one ran during such a transaction) still patches what it read, and stays stale.
  const status = e.status === "stale" ? "stale" : "fresh";
  // Nor does this event make an entry whole that misses an earlier change: it is read whole.
  if (e.full || !entry.snapshot || entry.incomplete !== undefined || !e.changedIds || e.changedIds.length > 300) {
    await store.load(profileId, database, sessionId);
    return;
  }
  if (e.changed === 0) {
    // A load in flight read the catalog before this refresh ended: its status is older than this one (H9), dropped.
    nextSeq(k);
    checkedAt.set(k, Date.now());
    resetFailedDetails(k);
    // Nothing changed, but what the refresh could not read may have (D4 S05): the notes come with the event. So may the
    // login's search path (ALTER ROLE … SET search_path, a store upgraded without one): the index follows it (review 2026-12-03).
    useSnapshots.setState((s) => {
      const cur = s.entries[k];
      if (!cur) return s;
      const searchPath = pathOf(e, cur.snapshot?.searchPath);
      const snapshot = cur.snapshot && { ...cur.snapshot, notes: notesOf(e, cur.snapshot.notes), searchPath };
      const index = snapshot && !samePath(cur.snapshot?.searchPath, searchPath)
        ? indexOf(snapshot, cur)
        : cur.index;
      return { entries: { ...s.entries, [k]: { ...succeeded(cur), status, snapshot, index, version: cur.version + 1 } } };
    });
    return;
  }
  const ids = e.changedIds;
  const scope = { profileId, database, ids, ...sessionParam(sessionId) };
  // A changed table's foreign keys are read again with it (H12): before, the patch kept the old FK list, so a new FK
  // never reached JOIN suggestions and a dropped table's FKs stayed.
  let changed: SnapObject[] = [], changedFks: SnapFk[] = [];
  // A load that starts while the objects are read answers with a newer catalog: it wins, and this patch is dropped.
  // So is an answer (or a failure) of the engine a restart replaced: the new one's state is not the old one's (R3-3).
  const seq = loadSeq.get(k) ?? 0, generation = restarts;
  const overtaken = () => (loadSeq.get(k) ?? 0) !== seq || restarts !== generation;
  try {
    if (ids.length) [changed, changedFks] = await Promise.all([rpc("meta.objects", scope), rpc("meta.foreignKeys", scope)]);
  } catch (err) {
    if (overtaken()) return;
    // The schema cached stays; stale (not refreshing), so a refresh or the freshness check asks again.
    useSnapshots.setState((s) => (s.entries[k] ? { entries: { ...s.entries, [k]: {
      ...s.entries[k], status: "stale", error: err instanceof Error ? err.message : String(err), version: s.entries[k].version + 1, incomplete: ++seqCounter,
    } } } : s));
    return;
  }
  const now = useSnapshots.getState().entries[k];
  if (!now || isDisconnected(profileId) || overtaken()) return; // disconnected (or the session closed) meanwhile
  // A load still in flight read the catalog before the refresh this patch comes from ended: it is dropped.
  nextSeq(k);
  resetFailedDetails(k);
  const base = now.snapshot ?? entry.snapshot;
  const removed = new Set<number>(e.removedIds ?? []);
  const drop = new Set<number>([...removed, ...ids]);
  // In a schema sent by name a whole object says so too: its count keeps its place in the explorer (tree.ts objKey).
  // The answer leaves out empty lists: they are there, so a routine without columns is not one that was not read.
  if (base.namesOnly) for (const o of changed) {
    o.detailCount = o.columns?.length || o.params?.length || (o.indexes?.length || o.members?.length || o.comment ? 0 : null);
    if (o.detailCount != null) { o.columns ??= []; o.params ??= []; o.indexes ??= []; }
  }
  const objects = base.objects.filter((o) => !drop.has(o.id)).concat(changed);
  objects.sort((a, b) => (a.schema + "." + a.name).localeCompare(b.schema + "." + b.name));
  // An FK belongs to the table it is declared on: a changed or removed table's FKs are replaced, and one that points at a
  // removed table goes too.
  const fks = base.fks.filter((f) => !drop.has(f.parent) && !removed.has(f.referenced)).concat(changedFks);
  const snapshot: SchemaSnapshot = { ...base, objects, fks, status, notes: notesOf(e, base.notes), searchPath: pathOf(e, base.searchPath) };
  const idx = indexOf(snapshot, now);
  useSnapshots.setState((s) => (s.entries[k] ? { entries: { ...s.entries, [k]: { ...succeeded(s.entries[k]), snapshot, index: idx, status, version: s.entries[k].version + 1 } } } : s));
}

/** The path an update leaves: the event's; a session view's own event without one keeps the path it had. */
function pathOf(e: MetaUpdatedEvent, had: string[] | null | undefined): string[] | null {
  if (e.searchPath != null) return e.searchPath;
  return e.sessionId ? had ?? null : null;
}

/**
 * The notes an update leaves (what the refresh could not read): the event's. A file database's session view gets a
 * second event of its own for its temporary objects, which carries none: that one keeps the notes the view had, as
 * pathOf keeps the search path. An in-memory database's refresh is its one event (it carries the session too), so
 * there no notes means nothing was left out.
 */
function notesOf(e: MetaUpdatedEvent, had: string[] | null | undefined): string[] | null {
  if (e.notes != null) return e.notes;
  return e.sessionId && !isMemoryProfile(e.profileId) ? had ?? null : null;
}

function samePath(a: string[] | null | undefined, b: string[] | null | undefined): boolean {
  const x = a ?? [], y = b ?? [];
  return x.length === y.length && x.every((s, i) => s === y[i]);
}

/**
 * Routes a meta.updated to the entries it concerns. A session's own view changed (an in-memory database, temporary
 * tables): only that session's entry, never the shared snapshot. A shared change: the shared entry, and every session
 * view of the same file database (those views hold the shared objects too); an in-memory database has no shared part.
 */
async function onMetaUpdated(e: MetaUpdatedEvent) {
  if (isDisconnected(e.profileId)) return;
  const entries = useSnapshots.getState().entries;
  if (e.sessionId) {
    const own = entries[snapKey(e.profileId, e.database, e.sessionId)];
    if (own) await applyUpdate(own, e);
    return;
  }
  const memory = isMemoryProfile(e.profileId);
  const targets = Object.values(entries).filter((x) => x.profileId === e.profileId && x.database === e.database && (!x.sessionId || !memory));
  await Promise.all(targets.map((x) => applyUpdate(x, e)));
}

/**
 * Keeps session views in step with the tabs (Phase D0d): a tab whose session opened gets its own view loaded, and a
 * view whose session no tab holds any more (closed, switched, lost in a restart) is dropped.
 */
function syncSessionViews(tabs: Record<string, TabState>, prev: Record<string, TabState>) {
  const live = new Set<string>();
  const opened: TabState[] = [];
  for (const t of Object.values(tabs)) {
    const sc = t.sessionId ? tabScope(t) : undefined;
    if (!sc?.sessionId) continue;
    live.add(snapKey(sc.profileId, sc.database, sc.sessionId));
    const p = prev[t.id];
    if (!p || p.sessionId !== t.sessionId || p.database !== t.database || p.profileId !== t.profileId) opened.push(t);
  }
  const stale = Object.values(useSnapshots.getState().entries).filter((x) => x.sessionId && !live.has(x.key));
  if (stale.length) {
    const drop = new Set(stale.map((x) => x.key));
    for (const k of drop) forgetKey(k);
    useSnapshots.setState((s) => ({ entries: Object.fromEntries(Object.entries(s.entries).filter(([k]) => !drop.has(k))) }));
  }
  for (const t of opened) ensureTabSnapshot(t);
}

export function installSnapshotListeners() {
  // applyUpdate settles its own failures; anything else is logged, never an unhandled rejection.
  const offMeta = onNotify("meta.updated", (e) => { onMetaUpdated(e).catch((err) => console.warn("[snapshots] meta.updated", err)); });
  // A disconnected server's schema is no longer shown or searched (explorer, completion).
  const offConn = useConnections.subscribe((s, prev) => {
    if (s.order !== prev.order) {
      for (const id of prev.order) {
        if (!s.order.includes(id)) {
          useSnapshots.getState().forget(id);
          useLinkedServers.getState().forget(id);
        }
      }
    }
    // Reconnected: the tabs still bound to the server get their schema back (it was dropped on disconnect). A schema
    // loaded before the server was connected is asked for again: restored tabs load theirs at startup, often before the
    // sidecar holds the profile's credentials, and without those it starts no refresh — the cache then stayed as old as
    // the last launch left it for the whole session (tables created since: no completion, read-only in the grid).
    for (const id of s.order) {
      if (s.servers[id]?.status !== "connected" || prev.servers[id]?.status === "connected") continue;
      // The other databases its scripts name that nothing was read of while it was away (failed, or the sidecar had no
      // credentials and answered `empty`): read again when asked for next.
      const { entries } = useSnapshots.getState();
      dropEntries([...borrowed].filter(([k, b]) => b.profileId === id && (!entries[k] || holdsNothing(entries[k]))).map(([k]) => k));
      const asked = new Set<string>();
      for (const t of Object.values(useTabs.getState().tabs)) {
        const scope = t.profileId === id && t.database ? tabScope(t) : undefined;
        const k = scope && snapKey(scope.profileId, scope.database, scope.sessionId);
        if (!scope || !k || asked.has(k)) continue;
        asked.add(k);
        const store = useSnapshots.getState();
        const entry = store.entries[k];
        if (!entry) store.ensure(scope.profileId, scope.database, scope.sessionId);
        else if (entry.status !== "loading" && entry.status !== "refreshing") void store.load(scope.profileId, scope.database, scope.sessionId);
      }
    }
  });
  const offTabs = useTabs.subscribe((s, prev) => {
    if (s.tabs !== prev.tabs) syncSessionViews(s.tabs, prev.tabs);
  });
  // M22: DDL from outside the app (another tool, a migration, a colleague) reaches completion while the app runs.
  const timer = setInterval(() => checkFreshness(FRESHNESS_MS), FRESHNESS_MS);
  const onFocus = () => checkFreshness(FOCUS_CHECK_MS);
  if (typeof window !== "undefined") window.addEventListener("focus", onFocus);
  return () => {
    offMeta();
    offConn();
    offTabs();
    clearInterval(timer);
    if (typeof window !== "undefined") window.removeEventListener("focus", onFocus);
  };
}
