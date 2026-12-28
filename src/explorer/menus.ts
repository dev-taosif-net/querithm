// Context menus of the Explorer's rows (§10): every action of the old flat menus, grouped — open, Script as ▸,
// insert / copy, analyze, tools, Refresh — with the default action first and bold. An action the row cannot take is
// shown with the reason instead of disappearing (Debug on SQL Server, Rename on a synonym, server tools while not
// connected).
import type { MenuEntry } from "../app/ToolbarMenu";
import type { NamespaceModel, ObjectKind, ScriptKind, SnapObject } from "../ipc/contract";
import { detailsPending } from "../ipc/snapObject";
import { DIALECTS, engineTraits, ENGINE_LIST, ENGINES, knownEngine } from "../engines";
import { capabilityRefusal, MEMORY_NOTE, useConnections, type CapabilityFeature } from "../store/connections";
import { useProfiles } from "../store/profiles";
import { schemaGroupKey, useSettings } from "../store/settings";
import { ownSessionFor, refreshServer, sessionParam, useSnapshots } from "../store/snapshots";
import { useUi } from "../store/ui";
import { useTabs } from "../store/tabs";
import { disconnectServer, newQueryTab, openDefinition, scriptObject } from "../app/actions";
import { busyKey, busySource, trackBusy } from "../app/busy";
import { cancellableRpc, isCancelled } from "../ipc/cancellable";
import { objectLabel } from "../app/tabTitle";
import { startDebug } from "../debug/startDebug";
import { openErdForDatabase, openErdForTable } from "../erd/erdActions";
import { openDataCompare, openSchemaCompare } from "../compare/compareActions";
import { openActivityMonitor } from "../monitor/monitorActions";
import { engineToolRefusal } from "../app/toolRefusal";
import { findUsagesOf, renameOf } from "../refactor/refactorActions";
import { isFileProfile, repickFile, revokeFileAccess } from "../connections/fileAccess";
import { confirmDeleteGroup } from "../connections/groupActions";
import { useLinkedServers } from "../store/linkedServers";
import { toast } from "../store/ui";
import {
  bindActiveTab, columnName, connectFromExplorer, copyText, dbLinkRef, insertName, insertText,
  COUNTER_REFUSAL, hasFields, isCounterTable, linkedFourPartName, modifyTrigger, openObject, qualified, ref, scriptDml, scriptLinkedOpenQuery,
  scriptLinkedSelect, testLinkedServer,
} from "./objectActions";
import { CATEGORIES, type Engine, type RowOf, type TreeRow } from "./tree";
import { useExplorer } from "./explorerState";

/** Script as ▸ the statement that runs a routine; null where the engine has no routines (SQLite). */
const EXECUTE_LABEL: Record<Engine, ((kind: ObjectKind) => string) | null> = {
  mssql: () => "EXECUTE",
  pg: (kind) => (kind === "proc" ? "CALL" : "SELECT"),
  sqlite: null,
  mySql: (kind) => (kind === "proc" ? "CALL" : "SELECT"),
  // Macros are called in SELECT; a table macro in FROM.
  duckDb: () => "SELECT",
  // D4 S11: an anonymous block calling the routine with named arguments (OUT values and ref cursors come back as results).
  oracle: () => "EXECUTE",
  // Phase D7: TiDB has no stored routines.
  tiDb: null,
  // Phase D5: no stored routines.
  clickHouse: null,
  cockroachDb: (kind) => (kind === "proc" ? "CALL" : "SELECT"),
  // Phase D8: no stored procedures; a function is called in a SELECT over a table's rows, which no template can name.
  cassandra: null,
};
/**
 * Why the engine cannot rename an object of this kind (the sidecar refuses with the same reason when asked): shown on
 * Rename… instead of an error after the dialog opens. Completion Phase 2 slice 1b added SQLite and DuckDB.
 */
export const RENAME_REFUSAL: Record<Engine, (kind: ObjectKind) => string | undefined> = {
  mssql: () => undefined,
  pg: () => undefined,
  sqlite: (kind) => (kind === "view" ? "SQLite cannot rename a view; create it again under the new name" : undefined),
  mySql: (kind) => (kind === "proc" || kind === "func" ? "MySQL cannot rename a routine; create it under the new name" : undefined),
  duckDb: (kind) =>
    kind === "func" || kind === "tvf" ? "DuckDB cannot rename a macro; create it under the new name"
    : kind === "sequence" || kind === "type" ? "Rename on DuckDB covers tables, views and columns"
    : undefined,
  oracle: () => undefined,
  // Phase D7: RENAME TABLE renames tables and views; TiDB has no routines to rename.
  tiDb: () => undefined,
  // Phase D5: tables, views, materialized views and dictionaries (RENAME TABLE). What a rename cannot carry through (a
  // materialized view writing into the table, a live view) depends on the dependents, so the sidecar refuses it with the reason.
  clickHouse: () => undefined,
  // Phase D6: ALTER … RENAME for every kind; the sidecar refuses a rename a view or routine reads (CockroachDB keeps
  // those references and refuses the rename itself), with their names.
  cockroachDb: () => undefined,
  // Phase D8: neither usages nor rename; the server's `references` capability says why, for columns too.
  cassandra: () => undefined,
};

/**
 * Why the engine cannot rename a column of an object of this kind (the sidecar refuses with the same reason). SQLite and
 * DuckDB rename only a table's columns: a view's come from its definition (review of slice 1b); so do ClickHouse (Phase D5),
 * CockroachDB (Phase D6), and (OPEN-ITEMS 2026-12-06) MySQL / MariaDB, TiDB and Oracle, which have no RENAME COLUMN for a view,
 * and SQL Server, whose sp_rename renames a view's column in the catalog only (the definition gives the old name back).
 * PostgreSQL renames a view's column (ALTER VIEW … RENAME COLUMN). The sidecar refuses the same (RefactorService).
 */
export const COLUMN_RENAME_REFUSAL: Partial<Record<Engine, (kind: ObjectKind) => string | undefined>> = {
  sqlite: (kind) => (kind === "view" ? "SQLite cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  duckDb: (kind) => (kind === "view" ? "DuckDB cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  // Phase D5: ClickHouse refuses ALTER … RENAME COLUMN on a view (measured); materialized views are views here.
  clickHouse: (kind) => (kind === "view" ? "ClickHouse cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  // Phase D6: no ALTER VIEW … RENAME COLUMN on CockroachDB (measured v26.2).
  cockroachDb: (kind) => (kind === "view" ? "CockroachDB cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  mySql: (kind) => (kind === "view" ? "MySQL and MariaDB cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  tiDb: (kind) => (kind === "view" ? "TiDB cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  oracle: (kind) => (kind === "view" ? "Oracle cannot rename a column of a view; name it with AS in the view's definition" : undefined),
  mssql: (kind) =>
    kind === "view"
      ? "SQL Server cannot rename a column of a view for good (sp_rename leaves the view's definition, which gives the old name back); name it with AS in the view's definition"
      : undefined,
};

/**
 * Why a trigger cannot be enabled or disabled from here: `always` where the engine has no such statement, `onView`
 * where it refuses a trigger on a view.
 */
const TRIGGER_TOGGLE: Record<Engine, { always?: string; onView?: string }> = {
  mssql: {},
  pg: { onView: "ALTER TABLE does not accept views" },
  sqlite: { always: "SQLite cannot disable a trigger; drop and create it instead" },
  mySql: { always: "MySQL cannot disable a trigger; drop and create it instead" },
  duckDb: { always: "DuckDB has no triggers" },
  // D4 S11: ALTER TRIGGER … ENABLE / DISABLE, on a table's or a view's trigger alike.
  oracle: {},
  tiDb: { always: "TiDB has no triggers" },
  clickHouse: { always: "ClickHouse has no triggers" },
  // ALTER TABLE … ENABLE / DISABLE TRIGGER, as on PostgreSQL (measured v26.2).
  cockroachDb: { onView: "ALTER TABLE does not accept views" },
  // Phase D8: a trigger is a Java class on the nodes; CQL has CREATE and DROP TRIGGER only.
  cassandra: { always: "Cassandra cannot disable a trigger; drop and create it instead" },
};
/** Kinds the engine has no ALTER script for (the sidecar refuses with a longer reason). */
const ALTER_REFUSAL: Partial<Record<Engine, (kind: ObjectKind) => string | undefined>> = {
  // Phase D8: CQL replaces functions and aggregates only.
  cassandra: (kind) =>
    kind === "view" ? "CQL can change only a view's options; use DROP and CREATE"
    : kind === "type" ? "Change a type with ALTER TYPE … ADD or RENAME"
    : kind === "trigger" ? "Cassandra has no ALTER TRIGGER; drop and create it instead"
    : undefined,
};
/**
 * "Group by …" on a database, named after the level its objects are grouped in (`Capabilities.namespaces`): schemas,
 * SQLite's attached databases (main, temp), or none below the database (MySQL, where the database is the schema).
 */
export const NAMESPACE_GROUP: Record<NamespaceModel, { label: string; unavailable?: string }> = {
  schemas: { label: "Group by schema" },
  attached: { label: "Group by attached database" },
  databases: { label: "Group by schema", unavailable: "The database is the schema here" },
};
/** Oracle packages (D4 S08) are browsed and scripted as whole objects; what needs member identity says why it is off. */
export const PACKAGE_REFACTOR = "Packages are browsed and scripted as whole objects: find usages and rename are not available for them yet";
const isPackage = (o: SnapObject) => o.kind === "package" || o.kind === "packageBody";
const isExternal = (o: SnapObject) => o.kind === "dbLink" || o.kind === "foreignServer";

/** "PostgreSQL only": the engines with a step debugger. */
const DEBUGGER_ONLY = `${ENGINE_LIST.filter((e) => ENGINES[e].debugger).map((e) => ENGINES[e].shortLabel).join(", ")} only`;

export interface MenuContext {
  /** The object a trigger belongs to (PostgreSQL cannot ENABLE / DISABLE a trigger on a view). */
  parent?: SnapObject;
  /** Reveal a search result in the tree. */
  reveal?: () => void;
}

type Item = Exclude<MenuEntry, "sep">;
const item = (label: string, run: () => void, more: Partial<Item> = {}): Item => ({ label, run, ...more });

/** Session-bound actions wait for a server that is reconnecting or failed instead of asking for a password from a
 *  double-click (the cached tree stays visible through an engine restart). */
export function sessionReason(profileId: string): string | undefined {
  const st = useConnections.getState().servers[profileId]?.status;
  if (st === "connected") return undefined;
  const name = useProfiles.getState().byId(profileId)?.name ?? "the server";
  return st === "connecting" ? `Waiting for ${name} to reconnect` : "Reconnect first";
}

function scriptItems(profileId: string, db: string, o: SnapObject, ctx: MenuContext): MenuEntry[] {
  const r = ref(o);
  const s = (label: string, kind: ScriptKind, unavailable?: string) => item(label, () => void scriptObject(profileId, db, r, kind), { unavailable });
  const engine = useProfiles.getState().byId(profileId)?.engine;
  const out: MenuEntry[] = [s("CREATE", "create")];
  // A package specification alone, or with its body (one script, specification first).
  if (o.kind === "package") out.push(item("CREATE with body", () => void scriptObject(profileId, db, r, "create", false, true), { detail: "specification and body" }));
  if (isPackage(o)) out.push(s("ALTER … COMPILE", "alter"));
  else if (o.kind !== "table" && !isExternal(o)) out.push(s("ALTER", "alter", engine ? ALTER_REFUSAL[engine]?.(o.kind) : undefined));
  out.push(s("DROP and CREATE", "dropCreate"), s("DROP", "drop"));
  const counter = isCounterTable(o, engine) ? COUNTER_REFUSAL : undefined;
  if (o.kind === "table")
    out.push("sep", item("INSERT", () => scriptDml(profileId, db, o, "insert"), { unavailable: counter?.insert }), item("UPDATE", () => scriptDml(profileId, db, o, "update")), item("DELETE", () => scriptDml(profileId, db, o, "delete"), { unavailable: counter?.delete }));
  const execute = EXECUTE_LABEL[knownEngine(engine)];
  if (execute && (o.kind === "proc" || o.kind === "func" || o.kind === "tvf")) out.push("sep", s(execute(o.kind), "execute"));
  if (o.kind === "trigger") {
    const toggle = TRIGGER_TOGGLE[knownEngine(engine)];
    const onView = toggle.always ?? (ctx.parent?.kind === "view" ? toggle.onView : undefined);
    out.push("sep", s("ENABLE", "enable", onView), s("DISABLE", "disable", onView));
  }
  return out;
}

/** The sidecar's reason a feature is off on this server's engine (SQLite and DuckDB have no schema or data compare). */
const refused = (profileId: string, feature: CapabilityFeature) => capabilityRefusal(useConnections.getState().servers, profileId, feature);
/** Why a database tool is off on this server's engine: the same reason the top bar's tools give (app/toolRefusal.ts). */
const toolRefused = (profileId: string, tool: "erd" | "import" | "monitor") =>
  engineToolRefusal(useConnections.getState().servers, profileId, useProfiles.getState().byId(profileId)?.engine, tool);

/** The import wizard on a database; a session-owned engine's goes through a query tab session on it (Phase D0d). */
const importInto = (profileId: string, database: string, target: { schema?: string; table?: string } = {}) =>
  useUi.getState().openDialog({ kind: "import", profileId, database, ...target, ...sessionParam(ownSessionFor(profileId, database)) });

const refreshDb = (profileId: string, db: string) => item(`Refresh “${db}”`, () => void useSnapshots.getState().refresh(profileId, db, false), { hint: "F5" });

export function objectMenu(row: RowOf<"obj">, ctx: MenuContext = {}): MenuEntry[] {
  const { profileId, db, obj: o } = row;
  const engine = useProfiles.getState().byId(profileId)?.engine;
  const waiting = sessionReason(profileId);
  const routine = o.kind === "proc" || o.kind === "func" || o.kind === "tvf";
  const out: MenuEntry[] = [];
  if (o.kind === "trigger") out.push(item(engineTraits(engine).triggerFunctions ? "Modify trigger function" : "Modify", () => void modifyTrigger(profileId, db, o), { bold: true, hint: "Double-click", unavailable: waiting }));
  else if (o.kind === "table" || o.kind === "view") out.push(item(`Select top ${engineTraits(engine).selectTopRows}`, () => openObject(profileId, db, o), { bold: true, detail: "runs", hint: "Double-click", unavailable: waiting }));
  if (o.kind === "table") out.push(item("Count rows", () => void countRows(profileId, db, o), { unavailable: engineTraits(engine).countRowsRefusal ?? waiting }));
  if (o.kind === "view" || routine || isPackage(o)) out.push(item("Modify", () => void openDefinition(profileId, db, ref(o), true), { bold: o.kind !== "view", hint: o.kind !== "view" ? "Double-click" : undefined, unavailable: waiting }));
  if (routine) {
    const traits = engineTraits(engine);
    out.push(item("Execute…", () => useUi.getState().openDialog({ kind: "execProc", profileId, database: db, objectId: o.id }), { unavailable: traits.procedures ? waiting : `${traits.shortLabel} has no stored procedures` }));
    out.push(item("Debug…", () => void startDebug(profileId, db, o), { unavailable: engineTraits(engine).debugger ? waiting : DEBUGGER_ONLY }));
  }
  if (out.length) out.push("sep");
  out.push(item("Script as", () => {}, { detail: "new tab, nothing runs", sub: scriptItems(profileId, db, o, ctx), unavailable: waiting }));
  out.push("sep");
  if (o.kind === "dbLink") {
    const linkTxt = dbLinkRef(o.name, engine);
    out.push(item("Insert @dblink", () => insertText(linkTxt), { hint: "Ctrl+Enter" }));
    out.push(item("Copy @dblink", () => void copyText(linkTxt), { hint: "Ctrl+C" }));
    out.push(item("Copy name", () => void copyText(o.name)));
  } else {
    out.push(item("Insert name", () => insertName(o, profileId, db), { hint: "Ctrl+Enter" }));
    if (!hasFields(o, engine) && (detailsPending(o) ? !routine && o.detailCount : o.columns?.length)) out.push(item("Insert column list", () => insertName(o, profileId, db, true), { hint: "Ctrl+Alt+Enter" }));
    out.push(item("Copy name", () => void copyText(qualified(o, engine)), { hint: "Ctrl+C" }));
  }
  out.push("sep");
  if (o.kind !== "trigger") {
    const noRefactor =
      o.kind === "synonym" ? "Not for synonyms"
      : o.kind === "dbLink" ? "Not available for database links"
      : o.kind === "foreignServer" ? "Not available for foreign servers"
      : isPackage(o) ? PACKAGE_REFACTOR
      : waiting;
    out.push(item("Find usages", () => findUsagesOf(profileId, db, { schema: o.schema, name: o.name, kind: o.kind }), { hint: "Shift+F12", unavailable: noRefactor ?? refused(profileId, "references") }));
    out.push(item("Rename…", () => renameOf(profileId, db, { schema: o.schema, name: o.name, kind: o.kind }), {
      hint: "F2", unavailable: noRefactor ?? refused(profileId, "references") ?? (engine ? RENAME_REFUSAL[engine](o.kind) : undefined),
    }));
  }
  if (!isExternal(o)) {
    out.push(item("Dependencies", () => useUi.getState().openDialog({ kind: "dependencies", profileId, database: db, schema: o.schema, name: o.name, objectId: o.id, kind2: o.kind }), { unavailable: waiting }));
  }
  if (o.kind === "table" || o.kind === "view") {
    out.push("sep");
    if (o.kind === "table") out.push(item("View ER diagram", () => openErdForTable(profileId, db, o.id, o.name), { unavailable: waiting ?? toolRefused(profileId, "erd") }));
    // A dialect whose queries read one table (CQL), or one of commands, has no join to remember.
    const { singleTableQueries, commandLines } = DIALECTS[engineTraits(engine).dialect];
    if (!singleTableQueries && !commandLines) out.push(item("Remembered joins…", () => useUi.getState().openDialog({ kind: "userJoins", profileId, database: db, table: { schema: o.schema, name: o.name } })));
    out.push(item("Compare data…", () => openDataCompare({ profileId, database: db, table: `${o.schema}.${o.name}` }), { unavailable: waiting ?? refused(profileId, "dataCompare") }));
    if (o.kind === "table") out.push(item("Import data into this table…", () => importInto(profileId, db, { schema: o.schema, table: o.name }), { unavailable: waiting ?? toolRefused(profileId, "import") }));
  }
  out.push("sep");
  if (ctx.reveal) out.push(item("Reveal in tree", ctx.reveal));
  out.push(refreshDb(profileId, db));
  return out;
}

function countRows(profileId: string, db: string, o: SnapObject): Promise<void> {
  const label = objectLabel(o.schema, o.name, useProfiles.getState().byId(profileId)?.engine);
  return trackBusy(busyKey("countRows", profileId, db, o.id), `Counting rows in ${label}…`, async (signal) => {
    try {
      const sid = await useConnections.getState().sessionFor(profileId);
      const counts = await cancellableRpc("meta.rowCounts", { sessionId: sid, database: db, objectIds: [o.id] }, signal);
      const count = counts[0];
      if (count && count.rows != null) toast("info", `${o.schema}.${o.name}: ${count.rows.toLocaleString()} rows${count.estimated ? " (estimated)" : ""}`);
      else toast("warn", `Could not count rows for ${o.schema}.${o.name}`);
    } catch (e) {
      if (!isCancelled(e)) toast("error", (e as Error).message);
    }
  }, { short: "Counting…", source: busySource.object(profileId, db, o), cancellable: true });
}

/** A group row (§6): rename and the rest in the group manager, move its connections elsewhere, or delete it. */
export function groupMenu(row: RowOf<"group">): MenuEntry[] {
  const ids = useProfiles.getState().profiles.filter((p) => p.groupName === row.name).map((p) => p.id);
  return [
    item("Rename group…", () => useUi.getState().openDialog({ kind: "groups", focus: row.name })),
    item("Move all connections to…", () => useUi.getState().openDialog({ kind: "moveToGroup", profileIds: ids }), { unavailable: ids.length ? undefined : "The group is empty" }),
    item("Delete group…", () => void confirmDeleteGroup(row.name), { detail: "connections stay" }),
    "sep",
    item("Manage groups…", () => useUi.getState().openDialog({ kind: "groups", focus: row.name })),
  ];
}

export function serverMenu(row: RowOf<"server">): MenuEntry[] {
  const id = row.profileId;
  const profile = useProfiles.getState().byId(id);
  const edit = item("Edit profile…", () => useUi.getState().openDialog({ kind: "profile", profileId: id }));
  // Bulk move with one connection: the same dialog the Connect dialog's Select mode opens.
  const move = item("Move to group…", () => useUi.getState().openDialog({ kind: "moveToGroup", profileIds: [id] }), { detail: profile?.groupName ? `in ${profile.groupName}` : undefined });
  const duplicate = item("Duplicate profile…", () => useUi.getState().openDialog({ kind: "profile", copyOf: id }));
  const off = row.status !== "connected" ? "Not connected" : undefined;
  const nouns = `${engineTraits(profile?.engine).databaseNoun}s`;
  // A database file (Phase D0c): pick it again, or take Querithm's access to it away.
  const file: MenuEntry[] = isFileProfile(profile)
    ? [
        item("Re-pick file…", () => void repickFile(id), { detail: "read-only until writes are allowed" }),
        item("Revoke file access…", () => void revokeFileAccess(id), { unavailable: profile?.file ? undefined : "No file picked" }),
      ]
    : [];
  const tools: MenuEntry[] = [
    item(`Refresh ${nouns}`, () => void refreshServer(id).catch((e) => toast("error", `Could not refresh ${nouns}: ${e instanceof Error ? e.message : String(e)}. Choose Refresh ${nouns} to retry.`)), { hint: "F5", unavailable: off ?? (row.memory ? MEMORY_NOTE : undefined) }),
    item("Activity monitor", () => openActivityMonitor(id), { unavailable: off ?? toolRefused(id, "monitor") }),
  ];
  const sessions = Object.values(useTabs.getState().tabs).filter((t) => t.profileId === id && t.sessionId).length;
  const disconnect = item("Disconnect", () => void disconnectServer(id), { detail: row.status === "error" ? "stops retrying" : row.status === "connecting" ? "stops connecting" : sessions ? `closes ${sessions} tab session${sessions === 1 ? "" : "s"}` : undefined });
  if (row.status === "off")
    return [item("Connect", () => void connectFromExplorer(id), { bold: true, hint: "Enter" }), item("New query", () => void connectFromExplorer(id, { newQuery: true }), { detail: "connects first" }), edit, move, duplicate, ...file, "sep", ...tools];
  if (row.status === "error")
    return [item("Reconnect", () => void connectFromExplorer(id), { bold: true, hint: "Enter" }), edit, move, duplicate, ...file, item("Copy error", () => void copyText(row.error ?? "")), "sep", item("New query", () => {}, { unavailable: "Not connected" }), ...tools, "sep", disconnect];
  return [item("New query", () => newQueryTab({ profileId: id }), { unavailable: row.status === "connecting" ? "Connecting" : undefined }), ...tools, edit, move, duplicate, ...file, "sep", disconnect];
}

export function dbMenu(row: RowOf<"db">): MenuEntry[] {
  const { profileId: id, db } = row;
  const settings = useSettings.getState();
  const key = schemaGroupKey(id, db);
  const grouped = settings.explorerSchemaGroups.includes(key);
  const off = row.state === "offline" ? `Database is ${(row.dbState ?? "offline").toLowerCase()}` : undefined;
  const group = NAMESPACE_GROUP[useConnections.getState().servers[id]?.caps?.namespaces ?? "schemas"] ?? NAMESPACE_GROUP.schemas;
  return [
    item("Use in active tab", () => bindActiveTab(id, db), { bold: true, hint: "Double-click", unavailable: off }),
    item("New query", () => newQueryTab({ profileId: id, database: db }), { unavailable: off }),
    "sep",
    item("Refresh metadata", () => void useSnapshots.getState().refresh(id, db, false), { hint: "F5", unavailable: off }),
    item("Full metadata reload", () => void useSnapshots.getState().refresh(id, db, true), { unavailable: off }),
    "sep",
    item("View ER diagram", () => openErdForDatabase(id, db), { unavailable: off ?? toolRefused(id, "erd") }),
    item("Schema compare…", () => openSchemaCompare({ profileId: id, database: db }), { unavailable: off ?? refused(id, "schemaCompare") }),
    item("Data compare…", () => openDataCompare({ profileId: id, database: db }), { unavailable: off ?? refused(id, "dataCompare") }),
    item("Import data…", () => importInto(id, db), { unavailable: off ?? toolRefused(id, "import") }),
    "sep",
    item("Copy name", () => void copyText(db), { hint: "Ctrl+C" }),
    "sep",
    item(group.label, () => settings.set({ explorerSchemaGroups: grouped ? settings.explorerSchemaGroups.filter((k) => k !== key) : [...settings.explorerSchemaGroups, key] }), { checked: grouped, unavailable: grouped ? undefined : group.unavailable }),
  ];
}

export function schemaMenu(row: RowOf<"schema">): MenuEntry[] {
  return [
    item("View ER diagram", () => openErdForDatabase(row.profileId, row.db, row.schema), { unavailable: toolRefused(row.profileId, "erd") }),
    item("Schema compare…", () => openSchemaCompare({ profileId: row.profileId, database: row.db, schema: row.schema }), { unavailable: refused(row.profileId, "schemaCompare") }),
    "sep",
    item("Copy name", () => void copyText(row.schema), { hint: "Ctrl+C" }),
    refreshDb(row.profileId, row.db),
  ];
}

export function catMenu(row: RowOf<"cat">): MenuEntry[] {
  const st = useExplorer.getState();
  const label = CATEGORIES.find((c) => c.id === row.cat)!.label;
  const filtered = st.kind === row.cat;
  const out: MenuEntry[] = [item(`Show only ${label.toLowerCase()}`, () => st.set({ kind: filtered ? "all" : row.cat }), { checked: filtered })];
  if (row.filter) out.push(item("Clear filter", () => st.set({ folderFilters: { ...st.folderFilters, [row.key]: "" } }), { hint: "Esc", detail: `“${row.filter}”` }));
  out.push("sep", refreshDb(row.profileId, row.db));
  return out;
}

export function leafMenu(row: RowOf<"leaf">): MenuEntry[] {
  if (!row.column || !row.obj || !row.profileId || !row.db) return [item("Copy name", () => void copyText(row.text), { hint: "Ctrl+C" })];
  const { obj: o, profileId, db, column } = row;
  const engine = useProfiles.getState().byId(profileId)?.engine;
  const name = columnName(column, engine);
  const waiting = sessionReason(profileId);
  return [
    item("Insert name", () => insertText(name), { hint: "Ctrl+Enter" }),
    item("Copy name", () => void copyText(column), { hint: "Ctrl+C" }),
    "sep",
    item("Find usages", () => findUsagesOf(profileId, db, { schema: o.schema, name: o.name, kind: o.kind, column }), { hint: "Shift+F12", unavailable: waiting ?? refused(profileId, "references") }),
    item("Rename…", () => renameOf(profileId, db, { schema: o.schema, name: o.name, kind: o.kind, column }), {
      hint: "F2", unavailable: waiting ?? refused(profileId, "references") ?? (engine ? COLUMN_RENAME_REFUSAL[engine]?.(o.kind) : undefined),
    }),
  ];
}

export function linkedFolderMenu(row: RowOf<"linkedFolder">): MenuEntry[] {
  const waiting = sessionReason(row.profileId);
  return [item(`Refresh ${row.label.toLowerCase()}`, () => void useLinkedServers.getState().loadServers(row.profileId, true), { hint: "F5", unavailable: waiting })];
}

export function linkedServerMenu(row: RowOf<"linkedServer">): MenuEntry[] {
  const { profileId, server } = row;
  const waiting = sessionReason(profileId);
  const engine = useProfiles.getState().byId(profileId)?.engine;
  const out: MenuEntry[] = [];
  if (server.canTest) out.push(item("Test connection", () => void testLinkedServer(profileId, server.name), { bold: true, unavailable: waiting }));
  if (engine === "mssql") out.push(item("Script OPENQUERY", () => scriptLinkedOpenQuery(profileId, server.name), { detail: "new tab, nothing runs" }));
  if (out.length) out.push("sep");
  out.push(item("Insert name", () => insertText(qualified({ schema: "", name: server.name }, engine)), { hint: "Ctrl+Enter" }));
  out.push(item("Copy name", () => void copyText(server.name), { hint: "Ctrl+C" }));
  if (server.canBrowse) {
    out.push("sep", item("Refresh catalogs", () => void useLinkedServers.getState().loadCatalogs(profileId, server.name, true), { hint: "F5", unavailable: waiting }));
  }
  return out;
}

export function linkedCatalogMenu(row: RowOf<"linkedCatalog">): MenuEntry[] {
  const waiting = sessionReason(row.profileId);
  return [
    item("Copy name", () => void copyText(row.catalog.name), { hint: "Ctrl+C", unavailable: row.catalog.name ? undefined : "Virtual default catalog" }),
    "sep",
    item("Refresh tables", () => void useLinkedServers.getState().loadTables(row.profileId, row.serverName, row.catalog.name, true), { hint: "F5", unavailable: waiting }),
  ];
}

export function linkedTableMenu(row: RowOf<"linkedTable">): MenuEntry[] {
  const { profileId, serverName, catalog, table } = row;
  const full = linkedFourPartName(serverName, catalog, table.schema, table.name);
  return [
    item("Select top 1000", () => scriptLinkedSelect(profileId, serverName, catalog, table), { bold: true, detail: "new tab, nothing runs", hint: "Double-click" }),
    item("Script OPENQUERY", () => scriptLinkedOpenQuery(profileId, serverName, catalog, table), { detail: "new tab, nothing runs" }),
    "sep",
    item("Insert four-part name", () => insertText(full), { hint: "Ctrl+Enter" }),
    item("Copy four-part name", () => void copyText(full), { hint: "Ctrl+C" }),
  ];
}

/** The menu of any row, or null (notes, headers). */
export function menuFor(row: TreeRow, ctx: MenuContext = {}): MenuEntry[] | null {
  switch (row.t) {
    case "group": return groupMenu(row);
    case "server": return serverMenu(row);
    case "db": return dbMenu(row);
    case "schema": return schemaMenu(row);
    case "cat": return catMenu(row);
    case "obj": return objectMenu(row, ctx);
    case "leaf": return leafMenu(row);
    case "linkedFolder": return linkedFolderMenu(row);
    case "linkedServer": return linkedServerMenu(row);
    case "linkedCatalog": return linkedCatalogMenu(row);
    case "linkedTable": return linkedTableMenu(row);
    default: return null;
  }
}
