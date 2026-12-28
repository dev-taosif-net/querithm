// Object Explorer tree model (§10, §12): the visible rows as one flat list, built from the stores without React.
// Rows have stable keys made of names (never object ids), so an object dropped and created again — or a server that
// reconnects after an engine restart — keeps its place, its expansion and its selection. Per-snapshot buckets (kind,
// schema, lowercased names, triggers by table) are built once per snapshot object, so a rebuild costs the rows shown.
import type { Engine, EnvironmentKind, LinkedCatalogInfo, LinkedServerInfo, LinkedTableInfo, ObjectDetails, ObjectKind, Profile, SnapObject } from "../ipc/contract";
import { detailsPending } from "../ipc/snapObject";
import type { ObjectDetailsSource } from "../editor/completion/types";
import type { ServerConn } from "../store/connections";
import type { LinkedCatalogsEntry, LinkedServersEntry, LinkedTablesEntry } from "../store/linkedServers";
import { linkedCatalogKey, linkedTableKey } from "../store/linkedServers";
import type { SnapEntry } from "../store/snapshots";
import { snapKey } from "../store/snapshots";
import { schemaGroupKey } from "../store/settings";
import { MEMORY_NOTE } from "../store/connections";
import { DIALECTS, engineTraits } from "../engines";
import { typeWithRole } from "./keyRole";
import { orderMap, orderRank, sortGroupNames } from "../connections/order";

export type { Engine };
export type CatId = "tables" | "views" | "procs" | "funcs" | "types" | "sequences" | "synonyms" | "packages" | "foreignServers" | "dbLinks";
export type KindFilter = "all" | CatId | "triggers";
export type Sub = "columns" | "fields" | "keys" | "indexes" | "params" | "triggers" | "members";
export type ServerStatus = "connected" | "connecting" | "error" | "off";
export type DbState = "idle" | "ok" | "loading" | "refreshing" | "stale" | "error" | "offline";

export const CATEGORIES: { id: CatId; kinds: ObjectKind[]; label: string; icon: string }[] = [
  { id: "tables", kinds: ["table"], label: "Tables", icon: "table" },
  { id: "views", kinds: ["view"], label: "Views", icon: "view" },
  { id: "procs", kinds: ["proc"], label: "Procedures", icon: "proc" },
  { id: "funcs", kinds: ["func", "tvf"], label: "Functions", icon: "func" },
  { id: "types", kinds: ["type"], label: "Types", icon: "type" },
  { id: "sequences", kinds: ["sequence"], label: "Sequences", icon: "sequence" },
  { id: "synonyms", kinds: ["synonym"], label: "Synonyms", icon: "synonym" },
  // Oracle (D4 S08): package specifications; each body sits under its specification, not beside it.
  { id: "packages", kinds: ["package", "packageBody"], label: "Packages", icon: "package" },
  { id: "foreignServers", kinds: ["foreignServer"], label: "Foreign servers", icon: "server" },
  { id: "dbLinks", kinds: ["dbLink"], label: "Database links", icon: "link" },
];

/** Under an Oracle package whose body is missing: the specification's note says which case it is (the sidecar knows the owner). */
export const PACKAGE_NO_BODY = "No body";
export const PACKAGE_BODY_HIDDEN = "The body is not visible to this login: it needs DEBUG on the package (or the package has no body).";
/** Under a package's members: they are listed, not yet objects of their own (D4 S08). */
export const PACKAGE_MEMBERS_NOTE = "Listed for display only: completion, go to definition, rename and compare of package members are not available yet.";
/** The categories a flat (not schema-grouped) database always lists, empty or not; a dialect of commands has none of them. */
const MAIN_CATS = new Set<CatId>(["tables", "views", "procs", "funcs"]);

/** Promotion order: servers are listed (and grouped) Local → Dev → Test → Staging → Prod. */
export const ENV_ORDER: EnvironmentKind[] = ["local", "dev", "test", "staging", "prod"];
/** Search results per kind before "Show all". */
export const SEARCH_CAP = 300;

/** The schema listed first and left out of names (dbo, public); no engine reads as the default engine's. */
export const defaultSchema = (engine: Engine | undefined) => engineTraits(engine).defaultSchema;

interface Base {
  key: string;
  /** aria-level (1-based). */
  level: number;
  /** aria-posinset / aria-setsize among the siblings (set once per build, see numberSiblings). */
  pos?: number;
  size?: number;
  /** Index of the parent row in the list, -1 at the top. */
  parent: number;
  expandable: boolean;
  expanded: boolean;
}
export type TreeRow = Base &
  (
    | { t: "group"; name: string; count: number; prod: number; failed: number }
    | { t: "env"; env: EnvironmentKind; count: number; group?: string }
    | { t: "server"; profileId: string; status: ServerStatus; error?: string; memory?: boolean; refreshing?: boolean }
    | { t: "note"; text: string; tone: "muted" | "warn" | "err"; busy?: boolean }
    | { t: "action"; action: "reconnect" | "editProfile" | "repick" | "retryMeta" | "retryDetails" | "retryLinkedServers" | "retryLinkedCatalogs" | "retryLinkedTables"; label: string; profileId: string; db?: string; objKey?: string; obj?: SnapObject; serverName?: string; catalog?: string }
    | { t: "db"; profileId: string; db: string; active: boolean; state: DbState; refreshedAt?: number | null; error?: string | null; dbState?: string | null }
    | { t: "sysdbs"; profileId: string; count: number }
    | { t: "serverObjects"; profileId: string }
    | { t: "linkedFolder"; profileId: string; label: string; count?: number; loading?: boolean }
    | { t: "linkedServer"; profileId: string; server: LinkedServerInfo; loading?: boolean }
    | { t: "linkedCatalog"; profileId: string; serverName: string; catalog: LinkedCatalogInfo; loading?: boolean }
    | { t: "linkedTable"; profileId: string; serverName: string; catalog: string; table: LinkedTableInfo }
    | { t: "schema"; profileId: string; db: string; schema: string; count: number }
    | { t: "cat"; profileId: string; db: string; schema?: string; cat: CatId; count: number; shown?: number; filter?: string }
    | { t: "filter"; catKey: string; text: string; shown: number; total: number }
    | { t: "obj"; profileId: string; db: string; obj: SnapObject; bare: boolean; leaf: boolean }
    | { t: "sub"; profileId: string; db: string; obj: SnapObject; sub: Sub; objKey: string }
    | { t: "leaf"; text: string; detail?: string; icon: string; tone: string; drag?: string; obj?: SnapObject; profileId?: string; db?: string; column?: string }
    | { t: "header"; text: string; kind?: KindFilter; capped?: boolean }
  );
export type RowOf<T extends TreeRow["t"]> = Extract<TreeRow, { t: T }>;

/**
 * Details of one object (keys, indexes), tagged with the catalog record they were read for. A refresh that changed the
 * object replaces its record (a reconnect re-reads them all), so the details are read again; a status-only update
 * (refreshing, nothing changed) keeps the record and the details.
 */
export type DetailsCell = { o: SnapObject; d: ObjectDetails | "loading" | string };

export interface TreeInput {
  profiles: readonly Profile[];
  servers: Readonly<Record<string, ServerConn>>;
  /** Servers in the order they joined the Explorer. */
  order: readonly string[];
  /** Custom display order of connection groups (group names). */
  groupOrder?: readonly string[];
  /** Custom display order of profiles/connections (profile ids). */
  profileOrder?: readonly string[];
  showAll: boolean;
  groupByEnv: boolean;
  collapsedEnvs: ReadonlySet<EnvironmentKind>;
  /** Grouped connections sit under group rows (Group › Environment › Server); the others stay as they are (§6). */
  showGroups?: boolean;
  /** Collapsed group rows and environment rows inside a group (groupRowKey / groupEnvKey). */
  collapsedGroups?: ReadonlySet<string>;
  expanded: ReadonlySet<string>;
  entries: Readonly<Record<string, SnapEntry>>;
  details: Readonly<Record<string, DetailsCell>>;
  schemaGroups: readonly string[];
  kind: KindFilter;
  /** Category key → text typed into it (type to filter a folder). */
  folderFilters: Readonly<Record<string, string>>;
  /** The active query tab's database. */
  active?: { profileId: string; db: string };
  /** Lazy in-memory cache of server-level Linked / External Servers and browsed remote catalogs/tables. */
  linked?: {
    servers: Readonly<Record<string, LinkedServersEntry>>;
    catalogs: Readonly<Record<string, LinkedCatalogsEntry>>;
    tables: Readonly<Record<string, LinkedTablesEntry>>;
  };
}

export interface TreeResult {
  rows: TreeRow[];
  /** Objects of a large schema in an open Columns / Parameters folder whose details are not read yet (store/objectDetails.ts). */
  needObjects: { snap: string; obj: SnapObject }[];
  /** Expanded Keys / Indexes folders whose details are missing or older than the snapshot. */
  needDetails: { key: string; profileId: string; db: string; obj: SnapObject }[];
  /** Expanded databases in view whose catalog was never read: only those, not every restored key (lazy, §10). */
  needCatalog: { profileId: string; db: string }[];
  /** Expanded Linked / External Servers folders whose server list has not been read yet. */
  needLinkedServers: string[];
  /** Expanded browsable linked servers whose remote catalogs have not been read yet. */
  needLinkedCatalogs: { profileId: string; serverName: string }[];
  /** Expanded remote catalogs whose remote tables/views have not been read yet. */
  needLinkedTables: { profileId: string; serverName: string; catalog: string }[];
  /** Profile ids of the server rows, in order. */
  shown: string[];
}

// ------------------------------------------------------------------------------------------------- snapshot buckets

interface Buckets {
  byKind: Map<ObjectKind, SnapObject[]>;
  /** Every object by kind, as search lists them (package bodies included; the tree shows them under their specification). */
  searchKind: Map<ObjectKind, SnapObject[]>;
  bySchema: Map<string, Map<ObjectKind, SnapObject[]>>;
  /** Database-scoped objects with no schema (e.g. PostgreSQL foreign servers), kept visible below schemas in schema-grouped mode. */
  unschemed: Map<ObjectKind, SnapObject[]>;
  schemaCount: Map<string, number>;
  triggers: Map<number, SnapObject[]>;
  /** Oracle package bodies by their specification's id: shown under it, not as a category item. */
  bodies: Map<number, SnapObject>;
  byId: Map<number, SnapObject>;
  lower: Map<SnapObject, string>;
}
const bucketCache = new WeakMap<object, Buckets>();

/** Groups a snapshot's objects once (O(n)); triggers sit under their table, not at the top level. */
export function bucketsOf(objects: readonly SnapObject[]): Buckets {
  let b = bucketCache.get(objects);
  if (b) return b;
  b = { byKind: new Map(), searchKind: new Map(), bySchema: new Map(), unschemed: new Map(), schemaCount: new Map(), triggers: new Map(), bodies: new Map(), byId: new Map(), lower: new Map() };
  for (const o of objects) {
    if (!o) continue;
    b.byId.set(o.id, o);
    b.lower.set(o, (o.schema ? `${o.schema}.${o.name}` : o.name).toLowerCase());
    if (o.kind === "trigger") {
      if (o.parentObjectId != null) {
        const list = b.triggers.get(o.parentObjectId);
        if (list) list.push(o);
        else b.triggers.set(o.parentObjectId, [o]);
      }
      // Search still lists triggers; they are not a tree category.
      push(b.byKind, o.kind, o);
      push(b.searchKind, o.kind, o);
      continue;
    }
    if (o.kind === "packageBody" && o.specObjectId != null) {
      // Under its specification, never a Packages item of its own; search still lists it.
      b.bodies.set(o.specObjectId, o);
      push(b.searchKind, o.kind, o);
      continue;
    }
    push(b.byKind, o.kind, o);
    push(b.searchKind, o.kind, o);
    if (o.schema) {
      let s = b.bySchema.get(o.schema);
      if (!s) b.bySchema.set(o.schema, (s = new Map()));
      push(s, o.kind, o);
      b.schemaCount.set(o.schema, (b.schemaCount.get(o.schema) ?? 0) + 1);
    } else {
      push(b.unschemed, o.kind, o);
    }
  }
  for (const list of b.triggers.values()) list.sort((x, y) => x.name.localeCompare(y.name));
  bucketCache.set(objects, b);
  return b;
}
function push<K, V>(m: Map<K, V[]>, k: K, v: V) {
  const list = m.get(k);
  if (list) list.push(v);
  else m.set(k, [v]);
}
const ofKinds = (m: Map<ObjectKind, SnapObject[]> | undefined, kinds: ObjectKind[]) => (kinds.length === 1 ? (m?.get(kinds[0]) ?? []) : kinds.flatMap((k) => m?.get(k) ?? []));

// ------------------------------------------------------------------------------------------------- keys

export const serverKey = (profileId: string) => `s:${profileId}`;
export const dbKey = (profileId: string, db: string) => `db:${profileId}:${db}`;
export const sysKey = (profileId: string) => `y:${profileId}`;
export const serverObjectsKey = (profileId: string) => `so:${profileId}`;
export const linkedFolderKey = (profileId: string) => `lsf:${profileId}`;
export const linkedServerRowKey = (profileId: string, serverName: string) => `ls:${profileId}:${serverName}`;
export const linkedCatalogRowKey = (profileId: string, serverName: string, catalog: string) => `lc:${profileId}:${serverName}:${catalog}`;
export const linkedTableRowKey = (profileId: string, serverName: string, catalog: string, t: LinkedTableInfo) => `lt:${profileId}:${serverName}:${catalog}:${t.kind}:${t.schema}.${t.name}`;
export const schemaKey = (profileId: string, db: string, schema: string) => `sc:${profileId}:${db}:${schema}`;
export const catKey = (profileId: string, db: string, cat: CatId, schema?: string) => (schema === undefined ? `c:${profileId}:${db}:${cat}` : `c:${profileId}:${db}:${schema}:${cat}`);

/**
 * An object's key by name: kind, schema and name, plus the argument types of a PostgreSQL routine (overloads share a
 * name) and the parent table of a trigger (PostgreSQL trigger names are unique per table only).
 */
export function objKey(profileId: string, db: string, o: SnapObject, parent?: SnapObject): string {
  const base = `o:${profileId}:${db}:${o.kind}:${o.schema}.${o.name}`;
  if (o.kind === "trigger") return `${base}@${parent ? `${parent.schema}.${parent.name}` : (o.parentObjectId ?? "")}`;
  const routine = o.kind === "func" || o.kind === "tvf" || o.kind === "proc";
  // A large schema's routine: its parameters come later, and its key (what is expanded) must not change with them.
  if (routine && o.detailCount != null) return `${base}#${o.id}`;
  if (routine && o.params?.length) return `${base}(${o.params.map((p) => p.type).join(",")})`;
  return base;
}

// ------------------------------------------------------------------------------------------------- servers

/** The servers the tree lists: those in use (connected, connecting, failed), and with "Show all saved profiles" every
 *  profile — in custom drag order (or Local → Prod when grouped by environment), then in the order they joined. */
export function shownServers(i: Pick<TreeInput, "profiles" | "servers" | "order" | "showAll" | "profileOrder"> & { groupByEnv?: boolean }): Profile[] {
  const byId = new Map(i.profiles.map((p) => [p.id, p]));
  const ids = new Set<string>();
  for (const id of i.order) if (i.servers[id] && byId.has(id)) ids.add(id);
  if (i.showAll) for (const p of i.profiles) ids.add(p.id);
  const rank = orderMap(i.profileOrder);
  const joined = (id: string) => (i.order.includes(id) ? i.order.indexOf(id) : Infinity);
  return [...ids]
    .map((id) => byId.get(id)!)
    .sort((a, b) => {
      const envCmp = ENV_ORDER.indexOf(a.environment) - ENV_ORDER.indexOf(b.environment);
      const customCmp = orderRank(rank, a.id) - orderRank(rank, b.id);
      return (i.groupByEnv ? envCmp || customCmp : customCmp || envCmp) || joined(a.id) - joined(b.id) || a.name.localeCompare(b.name, undefined, { sensitivity: "base" });
    });
}

export function statusOf(conn: ServerConn | undefined): ServerStatus {
  return !conn ? "off" : conn.status;
}

// ------------------------------------------------------------------------------------------------- the tree

/** A group row's key. Group names are never empty, and "g:" is no other row's prefix. */
export const groupRowKey = (name: string) => `g:${name}`;
/** An environment row inside a group; the environment comes first because it never holds ":". */
export const groupEnvKey = (env: EnvironmentKind, name: string) => `ge:${env}:${name}`;

/** The group the tree shows a server under, or undefined (no group, or groups are off). */
export const shownGroup = (p: Pick<Profile, "groupName">, showGroups: boolean | undefined) => (showGroups && p.groupName ? p.groupName : undefined);

/**
 * The collapsed header keys that hide a server: its group row and the environment row inside it, or (ungrouped) its
 * environment row. Reveal and a user connect open them.
 */
export function headsOf(p: Pick<Profile, "groupName" | "environment">, flags: { showGroups?: boolean; groupByEnv: boolean }): { groups: string[]; env?: EnvironmentKind } {
  const group = shownGroup(p, flags.showGroups);
  if (!group) return { groups: [], env: flags.groupByEnv ? p.environment : undefined };
  return { groups: flags.groupByEnv ? [groupRowKey(group), groupEnvKey(p.environment, group)] : [groupRowKey(group)] };
}

/** The servers in the order the tree draws them: grouped ones first (custom group order, then A–Z), then the others as before. */
export function orderedServers(i: Pick<TreeInput, "profiles" | "servers" | "order" | "showAll" | "showGroups" | "groupOrder" | "profileOrder"> & { groupByEnv?: boolean }): Profile[] {
  const servers = shownServers(i);
  if (!i.showGroups) return servers;
  const names = sortGroupNames([...new Set(servers.map((p) => p.groupName).filter((g): g is string => !!g))], i.groupOrder);
  return [...names.flatMap((g) => servers.filter((p) => p.groupName === g)), ...servers.filter((p) => !p.groupName)];
}

export function buildTree(i: TreeInput): TreeResult {
  const rows: TreeRow[] = [];
  const need: Need = { objects: [], details: [], catalog: [], linkedServers: [], linkedCatalogs: [], linkedTables: [] };
  const add = (r: TreeRow) => rows.push(r) - 1;
  const servers = orderedServers(i);
  const collapsedGroups = i.collapsedGroups ?? new Set<string>();
  // Grouped servers first, each group a row; the servers without a group keep exactly today's rows (no "No group" row).
  let at = 0;
  while (at < servers.length && shownGroup(servers[at], i.showGroups)) {
    const name = servers[at].groupName!;
    const members: Profile[] = [];
    while (at < servers.length && servers[at].groupName === name) members.push(servers[at++]);
    const key = groupRowKey(name);
    const open = !collapsedGroups.has(key);
    const gIdx = add({
      t: "group", key, level: 1, parent: -1, expandable: true, expanded: open, name, count: members.length,
      prod: members.filter((p) => p.environment === "prod").length, failed: members.filter((p) => statusOf(i.servers[p.id]) === "error").length,
    });
    if (open) addServers(i, rows, need, members, 1, gIdx, name);
  }
  addServers(i, rows, need, servers.slice(at), 0, -1, undefined);
  numberSiblings(rows);
  return {
    rows, needObjects: need.objects, needDetails: need.details, needCatalog: need.catalog,
    needLinkedServers: need.linkedServers, needLinkedCatalogs: need.linkedCatalogs, needLinkedTables: need.linkedTables,
    shown: servers.map((p) => p.id),
  };
}

/** Servers at `base` + 1 (under environment rows when grouping by environment), as the tree always drew them. */
function addServers(i: TreeInput, rows: TreeRow[], need: Need, servers: readonly Profile[], base: number, parent: number, group: string | undefined) {
  const add = (r: TreeRow) => rows.push(r) - 1;
  const collapsedGroups = i.collapsedGroups ?? new Set<string>();
  let envParent = parent;
  let lastEnv: EnvironmentKind | undefined;
  let envOpen = true;
  for (const p of servers) {
    if (i.groupByEnv && p.environment !== lastEnv) {
      lastEnv = p.environment;
      const key = group == null ? `env:${p.environment}` : groupEnvKey(p.environment, group);
      envOpen = group == null ? !i.collapsedEnvs.has(p.environment) : !collapsedGroups.has(key);
      envParent = add({
        t: "env", key, level: base + 1, parent, expandable: true, expanded: envOpen, env: p.environment,
        count: servers.filter((x) => x.environment === p.environment).length, ...(group == null ? {} : { group }),
      });
    }
    if (i.groupByEnv && !envOpen) continue;
    addServer(i, rows, need, p, base + (i.groupByEnv ? 1 : 0), i.groupByEnv ? envParent : parent);
  }
}

function addServer(i: TreeInput, rows: TreeRow[], need: Need, p: Profile, base: number, parent: number) {
  const add = (r: TreeRow) => rows.push(r) - 1;
  const conn = i.servers[p.id];
  const status = statusOf(conn);
  const sKey = serverKey(p.id);
  const open = i.expanded.has(sKey);
  const sIdx = add({ t: "server", key: sKey, level: base + 1, parent, expandable: true, expanded: open && status !== "off", profileId: p.id, status, error: conn?.error, ...(conn?.refreshing ? { refreshing: true } : {}), ...(conn?.memory ? { memory: true } : {}) });
  if (!open || status === "off") return;
  if (status === "error") {
    add({ t: "note", key: `${sKey}:why`, level: base + 2, parent: sIdx, expandable: false, expanded: false, text: firstSentence(conn?.error) ?? "Connection failed.", tone: "err" });
    add({ t: "action", key: `${sKey}:reconnect`, level: base + 2, parent: sIdx, expandable: false, expanded: false, action: "reconnect", label: "Reconnect", profileId: p.id });
    // A file whose grant is gone (revoked, moved, replaced, missing) is picked again here, straight through the dialog.
    if (conn?.repick) add({ t: "action", key: `${sKey}:repick`, level: base + 2, parent: sIdx, expandable: false, expanded: false, action: "repick", label: "Re-pick file…", profileId: p.id });
    else add({ t: "action", key: `${sKey}:edit`, level: base + 2, parent: sIdx, expandable: false, expanded: false, action: "editProfile", label: "Edit profile…", profileId: p.id });
    return;
  }
  if (conn?.memory) {
    add({ t: "note", key: `${sKey}:memory`, level: base + 2, parent: sIdx, expandable: false, expanded: false, text: MEMORY_NOTE, tone: "muted" });
    return;
  }
  // A reconnect after an engine restart keeps the databases it knew; a first connect has none yet.
  if (!conn!.databases.length) {
    if (status === "connecting") add({ t: "note", key: `${sKey}:wait`, level: base + 2, parent: sIdx, expandable: false, expanded: false, text: "Connecting…", tone: "muted", busy: true });
    return;
  }
  const system = conn!.databases.filter((d) => d.isSystem && d.name.toLowerCase() !== (p.databaseDefault ?? "").toLowerCase());
  const user = conn!.databases.filter((d) => !system.includes(d));
  for (const d of user) addDb(i, rows, need, p, d.name, d.state, base + 2, sIdx);
  if (system.length) {
    const yKey = sysKey(p.id);
    const yOpen = i.expanded.has(yKey);
    const yIdx = add({ t: "sysdbs", key: yKey, level: base + 2, parent: sIdx, expandable: true, expanded: yOpen, profileId: p.id, count: system.length });
    if (yOpen) for (const d of system) addDb(i, rows, need, p, d.name, d.state, base + 3, yIdx);
  }
  const traits = engineTraits(p.engine);
  if (status === "connected" && traits.serverObjects && traits.linkedServersLabel) {
    addServerObjects(i, rows, need, p, traits.linkedServersLabel, base + 2, sIdx);
  }
}

function addServerObjects(i: TreeInput, rows: TreeRow[], need: Need, p: Profile, label: string, level: number, parent: number) {
  const add = (r: TreeRow) => rows.push(r) - 1;
  const soKey = serverObjectsKey(p.id);
  const soOpen = i.expanded.has(soKey);
  const soIdx = add({ t: "serverObjects", key: soKey, level, parent, expandable: true, expanded: soOpen, profileId: p.id });
  if (!soOpen) return;
  const lfKey = linkedFolderKey(p.id);
  const lfOpen = i.expanded.has(lfKey);
  const entry = i.linked?.servers[p.id];
  const lfIdx = add({
    t: "linkedFolder", key: lfKey, level: level + 1, parent: soIdx, expandable: true, expanded: lfOpen,
    profileId: p.id, label, count: entry?.status === "ok" ? entry.items.length : undefined, loading: entry?.status === "loading",
  });
  if (!lfOpen) return;
  if (!entry) {
    need.linkedServers.push(p.id);
    add({ t: "note", key: `${lfKey}:loading`, level: level + 2, parent: lfIdx, expandable: false, expanded: false, text: `Loading ${label.toLowerCase()}…`, tone: "muted", busy: true });
    return;
  }
  if (entry.status === "loading" && !entry.items.length) {
    add({ t: "note", key: `${lfKey}:loading`, level: level + 2, parent: lfIdx, expandable: false, expanded: false, text: `Loading ${label.toLowerCase()}…`, tone: "muted", busy: true });
    return;
  }
  if (entry.status === "error") {
    add({ t: "note", key: `${lfKey}:err`, level: level + 2, parent: lfIdx, expandable: false, expanded: false, text: firstSentence(entry.error) ?? `Could not load ${label.toLowerCase()}.`, tone: "err" });
    add({ t: "action", key: `${lfKey}:retry`, level: level + 2, parent: lfIdx, expandable: false, expanded: false, action: "retryLinkedServers", label: "Retry", profileId: p.id });
    return;
  }
  if (entry.note) add({ t: "note", key: `${lfKey}:note`, level: level + 2, parent: lfIdx, expandable: false, expanded: false, text: entry.note, tone: "warn" });
  if (!entry.items.length) {
    if (!entry.note) add({ t: "note", key: `${lfKey}:empty`, level: level + 2, parent: lfIdx, expandable: false, expanded: false, text: `No ${label.toLowerCase()}`, tone: "muted" });
    return;
  }
  for (const srv of entry.items) {
    const lsKey = linkedServerRowKey(p.id, srv.name);
    const lsOpen = srv.canBrowse && i.expanded.has(lsKey);
    const catEntry = srv.canBrowse ? i.linked?.catalogs[linkedCatalogKey(p.id, srv.name)] : undefined;
    const lsIdx = add({
      t: "linkedServer", key: lsKey, level: level + 2, parent: lfIdx,
      expandable: srv.canBrowse, expanded: lsOpen, profileId: p.id, server: srv, loading: catEntry?.status === "loading",
    });
    if (!lsOpen) continue;
    if (!catEntry) {
      need.linkedCatalogs.push({ profileId: p.id, serverName: srv.name });
      add({ t: "note", key: `${lsKey}:loading`, level: level + 3, parent: lsIdx, expandable: false, expanded: false, text: "Loading catalogs…", tone: "muted", busy: true });
      continue;
    }
    if (catEntry.status === "loading" && !catEntry.items.length) {
      add({ t: "note", key: `${lsKey}:loading`, level: level + 3, parent: lsIdx, expandable: false, expanded: false, text: "Loading catalogs…", tone: "muted", busy: true });
      continue;
    }
    if (catEntry.status === "error") {
      add({ t: "note", key: `${lsKey}:err`, level: level + 3, parent: lsIdx, expandable: false, expanded: false, text: firstSentence(catEntry.error) ?? "Could not load catalogs.", tone: "err" });
      add({ t: "action", key: `${lsKey}:retry`, level: level + 3, parent: lsIdx, expandable: false, expanded: false, action: "retryLinkedCatalogs", label: "Retry", profileId: p.id, serverName: srv.name });
      continue;
    }
    if (!catEntry.items.length) {
      add({ t: "note", key: `${lsKey}:empty`, level: level + 3, parent: lsIdx, expandable: false, expanded: false, text: "No catalogs listed", tone: "muted" });
      continue;
    }
    for (const cat of catEntry.items) {
      const lcKey = linkedCatalogRowKey(p.id, srv.name, cat.name);
      const lcOpen = i.expanded.has(lcKey);
      const tblEntry = i.linked?.tables[linkedTableKey(p.id, srv.name, cat.name)];
      const lcIdx = add({
        t: "linkedCatalog", key: lcKey, level: level + 3, parent: lsIdx,
        expandable: true, expanded: lcOpen, profileId: p.id, serverName: srv.name, catalog: cat, loading: tblEntry?.status === "loading",
      });
      if (!lcOpen) continue;
      if (!tblEntry) {
        need.linkedTables.push({ profileId: p.id, serverName: srv.name, catalog: cat.name });
        add({ t: "note", key: `${lcKey}:loading`, level: level + 4, parent: lcIdx, expandable: false, expanded: false, text: "Loading tables…", tone: "muted", busy: true });
        continue;
      }
      if (tblEntry.status === "loading" && !tblEntry.items.length) {
        add({ t: "note", key: `${lcKey}:loading`, level: level + 4, parent: lcIdx, expandable: false, expanded: false, text: "Loading tables…", tone: "muted", busy: true });
        continue;
      }
      if (tblEntry.status === "error") {
        add({ t: "note", key: `${lcKey}:err`, level: level + 4, parent: lcIdx, expandable: false, expanded: false, text: firstSentence(tblEntry.error) ?? "Could not load tables.", tone: "err" });
        add({ t: "action", key: `${lcKey}:retry`, level: level + 4, parent: lcIdx, expandable: false, expanded: false, action: "retryLinkedTables", label: "Retry", profileId: p.id, serverName: srv.name, catalog: cat.name });
        continue;
      }
      if (tblEntry.note) add({ t: "note", key: `${lcKey}:note`, level: level + 4, parent: lcIdx, expandable: false, expanded: false, text: tblEntry.note, tone: "warn" });
      if (!tblEntry.items.length) {
        add({ t: "note", key: `${lcKey}:empty`, level: level + 4, parent: lcIdx, expandable: false, expanded: false, text: "No tables or views", tone: "muted" });
        continue;
      }
      for (const tbl of tblEntry.items) {
        add({
          t: "linkedTable", key: linkedTableRowKey(p.id, srv.name, cat.name, tbl),
          level: level + 4, parent: lcIdx, expandable: false, expanded: false,
          profileId: p.id, serverName: srv.name, catalog: cat.name, table: tbl,
        });
      }
    }
  }
}

interface Need {
  objects: TreeResult["needObjects"];
  details: TreeResult["needDetails"];
  catalog: TreeResult["needCatalog"];
  linkedServers: TreeResult["needLinkedServers"];
  linkedCatalogs: TreeResult["needLinkedCatalogs"];
  linkedTables: TreeResult["needLinkedTables"];
}

/** aria-posinset / aria-setsize for every row in two passes, so drawing a row never scans its siblings. */
export function numberSiblings(rows: TreeRow[]) {
  const size = new Map<number, number>();
  for (const r of rows) size.set(r.parent, (size.get(r.parent) ?? 0) + 1);
  const seen = new Map<number, number>();
  for (const r of rows) {
    const n = (seen.get(r.parent) ?? 0) + 1;
    seen.set(r.parent, n);
    r.pos = n;
    r.size = size.get(r.parent);
  }
}

function firstSentence(text: string | undefined): string | undefined {
  if (!text) return undefined;
  const line = text.split("\n")[0].trim();
  return line.length > 160 ? `${line.slice(0, 157)}…` : line;
}

function dbStateOf(entry: SnapEntry | undefined, serverState: string | null | undefined): DbState {
  if (serverState && serverState.toUpperCase() !== "ONLINE") return "offline";
  if (!entry) return "idle";
  if (entry.status === "loading" && !entry.snapshot) return "loading";
  const has = !!entry.snapshot?.objects.length;
  // A cache the sidecar has not read yet (empty) or is about to re-read (stale) is not an empty database.
  if (!has && (entry.status === "empty" || entry.status === "stale")) return "loading";
  if (entry.status === "error") return has ? "stale" : "error";
  if (entry.status === "refreshing" || entry.status === "loading") return has ? "refreshing" : "loading";
  return "ok";
}

function addDb(i: TreeInput, rows: TreeRow[], need: Need, p: Profile, db: string, serverState: string | null | undefined, level: number, parent: number) {
  const add = (r: TreeRow) => rows.push(r) - 1;
  const key = dbKey(p.id, db);
  const entry = i.entries[snapKey(p.id, db)];
  const state = dbStateOf(entry, serverState);
  const open = i.expanded.has(key) && state !== "offline";
  // Exact names (D0e identity): the tab's database is the one with this exact name, never a case variant of it.
  const active = !!i.active && i.active.profileId === p.id && i.active.db === db;
  const dIdx = add({
    t: "db", key, level, parent, expandable: state !== "offline", expanded: open, profileId: p.id, db, active, state,
    refreshedAt: entry?.snapshot?.refreshedAt, error: entry?.error, dbState: serverState,
  });
  if (!open) return;
  if (state === "idle") need.catalog.push({ profileId: p.id, db });
  const child = level + 1;
  if (state === "idle" || state === "loading") return void add({ t: "note", key: `${key}:loading`, level: child, parent: dIdx, expandable: false, expanded: false, text: "Loading metadata…", tone: "muted", busy: true });
  if (state === "error") {
    add({ t: "note", key: `${key}:error`, level: child, parent: dIdx, expandable: false, expanded: false, text: entry?.error || "Metadata could not be loaded.", tone: "err" });
    add({ t: "action", key: `${key}:retry`, level: child, parent: dIdx, expandable: false, expanded: false, action: "retryMeta", label: "Retry", profileId: p.id, db });
    return;
  }
  // What the last refresh could not read (Oracle: a dictionary view the login may not read): the snapshot is fresh, but
  // those objects or details are missing, and the reason is shown above them (D4 S05).
  (entry!.snapshot?.notes ?? []).forEach((text, n) =>
    add({ t: "note", key: `${key}:catalogNote:${n}`, level: child, parent: dIdx, expandable: false, expanded: false, text, tone: "warn" }));
  const objects = entry!.snapshot?.objects ?? [];
  if (!objects.length) return void add({ t: "note", key: `${key}:reading`, level: child, parent: dIdx, expandable: false, expanded: false, text: state === "ok" ? "No objects" : "Reading the catalog…", tone: "muted", busy: state !== "ok" });
  const b = bucketsOf(objects);
  const engine = p.engine;
  const ctx: DbCtx = { i, rows, need: need.details, needObjects: need.objects, entryKey: entry!.key, details: entry!.index?.details, p, db, b, engine, keys: new Set() };
  if (i.schemaGroups.includes(schemaGroupKey(p.id, db))) {
    const dflt = defaultSchema(engine);
    const schemas = [...b.bySchema.keys()].filter((s) => i.kind === "all" || hasKind(b.bySchema.get(s), i.kind)).sort((a, c) => (a === dflt ? -1 : c === dflt ? 1 : a.localeCompare(c, undefined, { sensitivity: "base" })));
    const before = rows.length;
    for (const s of schemas) {
      const sk = schemaKey(p.id, db, s);
      const sOpen = i.expanded.has(sk);
      const sIdx = add({ t: "schema", key: sk, level: child, parent: dIdx, expandable: true, expanded: sOpen, profileId: p.id, db, schema: s, count: b.schemaCount.get(s) ?? 0 });
      if (sOpen) addCats(ctx, b.bySchema.get(s), s, child + 1, sIdx);
    }
    if (b.unschemed.size) addCats(ctx, b.unschemed, undefined, child, dIdx, true);
    if (rows.length === before) return void add({ t: "note", key: `${key}:none`, level: child, parent: dIdx, expandable: false, expanded: false, text: i.kind === "all" ? "No objects" : noneOfKind(i.kind), tone: "muted" });
  } else {
    const before = rows.length;
    addCats(ctx, b.byKind, undefined, child, dIdx);
    // A kind filter that leaves nothing here says so instead of an open database with no rows.
    if (rows.length === before) add({ t: "note", key: `${key}:none`, level: child, parent: dIdx, expandable: false, expanded: false, text: noneOfKind(i.kind), tone: "muted" });
  }
}

function noneOfKind(kind: KindFilter): string {
  if (kind === "triggers") return "Triggers are under their tables; search lists them";
  return `No ${CATEGORIES.find((c) => c.id === kind)?.label.toLowerCase() ?? "objects"}`;
}

const hasKind = (m: Map<ObjectKind, SnapObject[]> | undefined, kind: KindFilter) => CATEGORIES.find((c) => c.id === kind)?.kinds.some((k) => m?.get(k)?.length) ?? false;

interface DbCtx {
  i: TreeInput; rows: TreeRow[]; need: TreeResult["needDetails"]; p: Profile; db: string; b: Buckets; engine: Engine;
  /** Object keys used so far: a name-key collision (PostgreSQL `f(a int, OUT b int)` beside `f(a int, b int)`) gets the
   *  object id appended, so React keys and expansion stay one per object. */
  keys: Set<string>;
  /** The entry's key, for the objects whose columns or parameters are not read yet, and where those come from. */
  needObjects: TreeResult["needObjects"]; entryKey: string; details: ObjectDetailsSource | undefined;
}

function addCats(c: DbCtx, m: Map<ObjectKind, SnapObject[]> | undefined, schema: string | undefined, level: number, parent: number, nonEmptyOnly = false) {
  const { i, rows, p, db } = c;
  const add = (r: TreeRow) => rows.push(r) - 1;
  const filledOnly = nonEmptyOnly || schema !== undefined || DIALECTS[engineTraits(c.engine).dialect].commandLines;
  for (const cat of CATEGORIES) {
    if (i.kind !== "all" && i.kind !== cat.id) continue;
    const list = ofKinds(m, cat.kinds);
    // Under a schema (or unschemed database-level extras) only non-empty categories are shown; the flat tree keeps the four main ones.
    if (!list.length && (filledOnly || !MAIN_CATS.has(cat.id))) continue;
    // Phase D7: an empty Procedures / Functions folder only where the engine has stored routines (TiDB has none).
    if (!list.length && (cat.id === "procs" || cat.id === "funcs") && !engineTraits(c.engine).procedures) continue;
    const key = catKey(p.id, db, cat.id, schema);
    const open = i.expanded.has(key) && list.length > 0;
    const filter = i.folderFilters[key]?.trim().toLowerCase() || undefined;
    const shown = filter ? list.filter((o) => o.name.toLowerCase().includes(filter)) : list;
    const cIdx = add({ t: "cat", key, level, parent, expandable: list.length > 0, expanded: open, profileId: p.id, db, schema, cat: cat.id, count: list.length, shown: filter ? shown.length : undefined, filter: i.folderFilters[key] || undefined });
    if (!open) continue;
    if (filter) add({ t: "filter", key: `${key}:filter`, level: level + 1, parent: cIdx, expandable: false, expanded: false, catKey: key, text: i.folderFilters[key], shown: shown.length, total: list.length });
    const dflt = defaultSchema(c.engine);
    for (const o of shown) addObj(c, o, level + 1, cIdx, !o.schema || schema !== undefined || o.schema === dflt, false);
    if (filter && !shown.length) add({ t: "note", key: `${key}:nomatch`, level: level + 1, parent: cIdx, expandable: false, expanded: false, text: `No ${cat.label.toLowerCase()} match “${i.folderFilters[key]}”`, tone: "muted" });
  }
}

function subsOf(o: SnapObject, b: Buckets, engine: Engine): Sub[] {
  if (o.kind === "table") return ["columns", "keys", "indexes", "triggers"];
  if (o.kind === "view") return b.triggers.has(o.id) ? ["columns", "triggers"] : ["columns"];
  if (o.kind === "tvf") return ["params", "columns"];
  if (o.kind === "proc" || o.kind === "func") return ["params"];
  if (o.kind === "package") return ["members"];
  if (o.kind === "type" && engineTraits(engine).typeFields) return ["fields"];
  return [];
}

function addObj(c: DbCtx, o: SnapObject, level: number, parent: number, bare: boolean, forceLeaf: boolean, parentObj?: SnapObject) {
  const { i, rows, p, db, b } = c;
  const add = (r: TreeRow) => rows.push(r) - 1;
  let key = objKey(p.id, db, o, parentObj);
  if (c.keys.has(key)) key = `${key}#${o.id}`;
  c.keys.add(key);
  const subs = forceLeaf ? [] : subsOf(o, b, c.engine);
  const open = i.expanded.has(key) && subs.length > 0;
  const oIdx = add({ t: "obj", key, level, parent, expandable: subs.length > 0, expanded: open, profileId: p.id, db, obj: o, bare, leaf: subs.length === 0 });
  if (!open) return;
  if (o.kind === "package") {
    // The body first, as an object of its own (Modify, Script as), or why there is none.
    const body = b.bodies.get(o.id);
    if (body) addObj(c, body, level + 1, oIdx, true, true, o);
    else {
      const hidden = /body not visible/.test(o.note ?? "");
      add({ t: "note", key: `${key}:nobody`, level: level + 1, parent: oIdx, expandable: false, expanded: false, text: hidden ? PACKAGE_BODY_HIDDEN : PACKAGE_NO_BODY, tone: hidden ? "warn" : "muted" });
    }
  }
  for (const sub of subs) {
    const sk = `${key}:${sub}`;
    const sOpen = i.expanded.has(sk);
    const sIdx = add({ t: "sub", key: sk, level: level + 1, parent: oIdx, expandable: true, expanded: sOpen, profileId: p.id, db, obj: o, sub, objKey: key });
    if (sOpen) addSub(c, o, sub, key, sk, level + 2, sIdx);
  }
}

function addSub(c: DbCtx, o: SnapObject, sub: Sub, oKey: string, sk: string, level: number, parent: number) {
  const { i, rows, p, db, b } = c;
  const add = (r: TreeRow) => rows.push(r) - 1;
  const leaf = (k: string, text: string, detail: string | undefined, icon: string, tone: string, extra: Partial<RowOf<"leaf">> = {}) =>
    add({ t: "leaf", key: `${sk}:${k}`, level, parent, expandable: false, expanded: false, text, detail, icon, tone, ...extra });
  const note = (text: string, tone: "muted" | "err" = "muted", busy = false) => add({ t: "note", key: `${sk}:note`, level, parent, expandable: false, expanded: false, text, tone, busy });
  if (detailsPending(o) && (sub === "members" || sub === "columns" || sub === "fields" || sub === "params")) {
    // A large schema's object came by name (completion Phase 2 slice 7): read now that somebody looks.
    c.needObjects.push({ snap: c.entryKey, obj: o });
    const error = c.details?.error(o);
    if (error === undefined) return void note("Loading…", "muted", true);
    note(error, "err");
    return void add({ t: "action", key: `${sk}:retry`, level, parent, expandable: false, expanded: false, action: "retryDetails", label: "Retry", profileId: p.id, db, objKey: oKey, obj: o });
  }
  if (sub === "members") {
    (o.members ?? []).forEach((m, n) => leaf(`m${n}`, m, undefined, / RETURN /.test(m) ? "func" : "proc", "muted"));
    note(o.members?.length ? PACKAGE_MEMBERS_NOTE : "No members");
  } else if (sub === "triggers") {
    const list = b.triggers.get(o.id) ?? [];
    for (const tr of list) addObj(c, tr, level, parent, true, true, o);
    if (!list.length) note("No triggers");
  } else if (sub === "columns") {
    for (const col of o.columns ?? [])
      // Where a column's part in the key is known (Cassandra) it says that: a key column is never null there anyway.
      leaf(col.name, col.name, col.keyRole ? typeWithRole(col) : `${col.type}${col.nullable ? "" : " NOT NULL"}`, col.pk ? "key" : "column", col.pk ? "warn" : "muted", { drag: col.name, obj: o, profileId: p.id, db, column: col.name });
    if (!o.columns?.length) note("No columns");
  } else if (sub === "fields") {
    // A field is no column: nothing finds or renames it.
    for (const f of o.columns ?? []) leaf(f.name, f.name, f.type, "column", "muted", { drag: f.name });
    if (!o.columns?.length) note("No fields");
  } else if (sub === "params") {
    for (const prm of o.params ?? []) leaf(prm.name || `$${prm.ordinal}`, prm.name || `$${prm.ordinal}`, `${prm.type}${prm.output ? " OUTPUT" : ""}${prm.hasDefault ? " = default" : ""}`, "param", "ident");
    if (o.returnType) leaf("ret", "RETURNS", o.returnType, "returns", "muted");
    if (!o.params?.length && !o.returnType) note("No parameters");
  } else {
    const cell = i.details[oKey];
    const fresh = cell && cell.o === o ? cell.d : undefined;
    if (!fresh || fresh === "loading") {
      if (!fresh) c.need.push({ key: oKey, profileId: p.id, db, obj: o });
      note("Loading…", "muted", true);
    } else if (typeof fresh === "string") {
      note(fresh, "err");
      add({ t: "action", key: `${sk}:retry`, level, parent, expandable: false, expanded: false, action: "retryDetails", label: "Retry", profileId: p.id, db, objKey: oKey, obj: o });
    } else if (sub === "indexes") {
      for (const ix of fresh.indexes) leaf(ix.name, ix.name, `${ix.isPrimary ? "PK " : ix.isUnique ? "UNIQUE " : ""}(${ix.columns.join(", ")})`, "index", "obj.index");
      if (!fresh.indexes.length) note("No indexes");
    } else {
      const pk = fresh.indexes.find((x) => x.isPrimary);
      // Short forms: at 280 px the detail gets about a third of the row, and "PRIMARY KEY" would be cut to "PR…".
      if (pk) leaf("pk", pk.name, `PK (${pk.columns.join(", ")})`, "key", "warn");
      for (const fk of fresh.foreignKeys) {
        const ref = b.byId.get(fk.referenced);
        leaf(`fk:${fk.name}`, fk.name.split("@")[0], `→ ${ref ? `${ref.schema}.${ref.name}` : fk.referenced} (${fk.columns.map((x) => `${x.parent}=${x.referenced}`).join(", ")})`, "fk", "obj.table");
      }
      for (const fk of fresh.referencedBy) {
        const src = b.byId.get(fk.parent);
        leaf(`r:${fk.name}`, fk.name.split("@")[0], `← ${src ? `${src.schema}.${src.name}` : fk.parent}`, "fk", "muted");
      }
      if (!pk && !fresh.foreignKeys.length && !fresh.referencedBy.length) note("No keys");
    }
  }
}

// ------------------------------------------------------------------------------------------------- search

export type SearchScope =
  | { state: "noTab" }
  | { state: "noConn" }
  | { state: "noDb"; profileId: string }
  | { state: "server"; profileId: string; db: string; sessionId?: string; status: Exclude<ServerStatus, "connected">; error?: string }
  | { state: "loading"; profileId: string; db: string; sessionId?: string }
  | { state: "error"; profileId: string; db: string; sessionId?: string; error: string }
  | { state: "ready"; profileId: string; db: string; sessionId?: string; objects: readonly SnapObject[]; stale: boolean };

/**
 * The active tab, as search reads it: a session-owned engine's tab (SQLite) names its session (its own view, Phase D0d);
 * `noDatabaseYet` is an in-memory tab whose session has not opened, so there is nothing to search.
 */
export interface SearchTab {
  profileId?: string;
  database?: string;
  sessionId?: string;
  noDatabaseYet?: boolean;
}

/** What the search box searches: the active query tab's database, never another server (B1). */
export function searchScope(active: SearchTab | undefined, servers: Readonly<Record<string, ServerConn>>, entries: Readonly<Record<string, SnapEntry>>): SearchScope {
  if (!active) return { state: "noTab" };
  if (!active.profileId) return { state: "noConn" };
  if (!active.database) return { state: "noDb", profileId: active.profileId };
  const conn = servers[active.profileId];
  const status = statusOf(conn);
  const at = { profileId: active.profileId, db: active.database, ...(active.sessionId ? { sessionId: active.sessionId } : {}) };
  const entry = entries[snapKey(active.profileId, active.database, active.sessionId)];
  const objects = entry?.snapshot?.objects;
  // Cached objects stay searchable while the server is away or a refresh failed; the scope line says so.
  if (objects?.length) return { state: "ready", ...at, objects, stale: entry!.status === "error" || status !== "connected" };
  if (status !== "connected") return { state: "server", ...at, status, error: conn?.error };
  if (active.noDatabaseYet) return { state: "ready", ...at, objects: [], stale: false };
  if (entry?.status === "error") return { state: "error", ...at, error: entry.error || "Metadata could not be loaded." };
  // Nothing read yet, or a first read still running: an empty list here would claim "no matches".
  if (!entry || entry.status !== "fresh") return { state: "loading", ...at };
  return { state: "ready", ...at, objects: [], stale: false };
}

export interface SearchResult {
  rows: TreeRow[];
  total: number;
}

/** Matches by substring of `schema.name`, name-prefix matches first, grouped by kind; each kind shows its first
 *  SEARCH_CAP matches unless it is in `uncapped`, and its header always gives the true count (B3). */
export function searchRows(profileId: string, db: string, engine: Engine, objects: readonly SnapObject[], query: string, kind: KindFilter, uncapped: ReadonlySet<string>): SearchResult {
  const needle = query.trim().toLowerCase();
  const b = bucketsOf(objects);
  const rows: TreeRow[] = [];
  let total = 0;
  const dflt = defaultSchema(engine);
  const groups: { id: KindFilter; label: string; kinds: ObjectKind[] }[] = [...CATEGORIES.map((c) => ({ id: c.id as KindFilter, label: c.label, kinds: c.kinds })), { id: "triggers", label: "Triggers", kinds: ["trigger"] }];
  for (const g of groups) {
    if (kind !== "all" && kind !== g.id) continue;
    const hits = ofKinds(b.searchKind, g.kinds).filter((o) => b.lower.get(o)!.includes(needle));
    if (!hits.length) continue;
    total += hits.length;
    hits.sort((a, c) => {
      const ap = a.name.toLowerCase().startsWith(needle) ? 0 : 1;
      const cp = c.name.toLowerCase().startsWith(needle) ? 0 : 1;
      return ap - cp || a.name.length - c.name.length || a.name.localeCompare(c.name);
    });
    const capped = hits.length > SEARCH_CAP && !uncapped.has(g.id);
    const list = capped ? hits.slice(0, SEARCH_CAP) : hits;
    const h = rows.push({ t: "header", key: `h:${g.id}`, level: 1, parent: -1, expandable: false, expanded: true, text: capped ? `${g.label.toUpperCase()} · FIRST ${SEARCH_CAP} OF ${hits.length.toLocaleString("en-US")}` : `${g.label.toUpperCase()} · ${hits.length.toLocaleString("en-US")}`, kind: g.id, capped }) - 1;
    for (const o of list) {
      const parent = o.kind === "trigger" && o.parentObjectId != null ? b.byId.get(o.parentObjectId) : undefined;
      rows.push({ t: "obj", key: `r:${objKey(profileId, db, o, parent)}`, level: 2, parent: h, expandable: false, expanded: false, profileId, db, obj: o, bare: !o.schema || o.schema === dflt, leaf: true });
    }
  }
  numberSiblings(rows);
  return { rows, total };
}

/** Ancestor rows of `index` (nearest last), for the sticky path when the tree is scrolled deep. */
export function ancestorsOf(rows: readonly TreeRow[], index: number): number[] {
  const out: number[] = [];
  for (let p = rows[index]?.parent ?? -1; p >= 0; p = rows[p].parent) out.unshift(p);
  return out;
}
