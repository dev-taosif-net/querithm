// What Explorer rows do: open, script, insert names, connect. Scripts open as text in a new tab and never run from
// here (the sidecar's guards apply when the user runs them, §13 rule 7); Select top 1000 is the one item that runs.
import { quoteIdentifier } from "../editor/completion/quoteIdentifier";
import type { Engine, LinkedTableInfo, SnapObject } from "../ipc/contract";
import { detailsPending } from "../ipc/snapObject";
import { readDetails } from "../store/objectDetails";
import { assertNever, dialectOf, DIALECTS, engineTraits } from "../engines";
import { useConnections } from "../store/connections";
import { useLinkedServers } from "../store/linkedServers";
import { useProfiles } from "../store/profiles";
import { useTabs } from "../store/tabs";
import { toast } from "../store/ui";
import { activateTab, changeConnection, changeDatabase, newQueryTab, openDefinition, scriptObject } from "../app/actions";
import { editorForTab } from "../editor/editors";
import { tabForNewConnection } from "../app/tabActions";
import { objectLabel } from "../app/tabTitle";
import { busySource, trackBusy } from "../app/busy";
import { cancellableRpc, isCancelled } from "../ipc/cancellable";

export type { Engine };

export function ref(o: SnapObject) {
  return { schema: o.schema, name: o.name, kind: o.kind, objectId: o.id };
}

export function qualified(o: Pick<SnapObject, "schema" | "name">, engine: Engine | undefined) {
  const dialect = dialectOf(engine);
  return o.schema ? `${quoteIdentifier(o.schema, dialect)}.${quoteIdentifier(o.name, dialect)}` : quoteIdentifier(o.name, dialect);
}

/** Oracle database link reference suffix (`@MY_LINK` / `@"Mixed.Link"`). */
export function dbLinkRef(name: string, engine: Engine | undefined) {
  return `@${quoteIdentifier(name, dialectOf(engine))}`;
}

/** SQL Server four-part name `[server].[catalog].[schema].[table]` (leaving catalog/schema empty as `..` when omitted). */
export function linkedFourPartName(serverName: string, catalog: string, schema: string, tableName: string) {
  const q = DIALECTS.tsql.quote;
  return `${q(serverName)}.${catalog ? q(catalog) : ""}.${schema ? q(schema) : ""}.${q(tableName)}`;
}

/** Opens a SELECT TOP (1000) script for a linked-server table/view in a new tab without running it. */
export function scriptLinkedSelect(profileId: string, serverName: string, catalog: string, table: LinkedTableInfo) {
  const full = linkedFourPartName(serverName, catalog, table.schema, table.name);
  const title = `SELECT ${table.schema ? `${table.schema}.` : ""}${table.name}.sql`;
  newQueryTab({ profileId, text: `SELECT TOP (1000) *\nFROM ${full};\n`, title });
}

/** Opens an OPENQUERY template for a SQL Server linked server (or one of its tables) in a new tab without running it. */
export function scriptLinkedOpenQuery(profileId: string, serverName: string, catalog?: string, table?: LinkedTableInfo) {
  const q = DIALECTS.tsql.quote;
  const inner = table
    ? `SELECT TOP (1000) * FROM ${catalog ? `${q(catalog)}.` : ""}${table.schema ? `${q(table.schema)}.` : ""}${q(table.name)}`
    : "SELECT 1 AS ok";
  const escaped = inner.replace(/'/g, "''");
  const title = table ? `OPENQUERY ${table.name}.sql` : `OPENQUERY ${serverName}.sql`;
  newQueryTab({ profileId, text: `SELECT *\nFROM OPENQUERY(${q(serverName)}, '${escaped}');\n`, title });
}

/** Runs sp_testlinkedserver and reports the result as a toast (one test per server at a time; the row says "Testing…"). */
export function testLinkedServer(profileId: string, serverName: string): Promise<void> {
  return trackBusy(`testLinked\u001f${profileId}\u001f${serverName}`, `Testing linked server ${serverName}…`, async () => {
    try {
      const res = await useLinkedServers.getState().testServer(profileId, serverName);
      if (res.ok) toast("success", `Connected to linked server “${serverName}” (${res.elapsedMs.toFixed(0)} ms).`);
      else toast("error", `Linked server “${serverName}” failed: ${res.error ?? "unknown error"}`);
    } catch (e) {
      toast("error", `Linked server “${serverName}” test failed: ${(e as Error).message}`);
    }
  }, { short: "Testing…", source: busySource.linkedServer(profileId, serverName) });
}

/** A column name as SQL text: bracketed on SQL Server; elsewhere delimited only where needed (on PostgreSQL that
 *  includes where folding would change the name: `"Id"`, not `Id`, which PostgreSQL reads as `id`). */
export function columnName(name: string, engine: Engine | undefined) {
  const dialect = dialectOf(engine);
  switch (dialect) {
    case "tsql": return DIALECTS.tsql.quote(name);
    case "pg":
    case "cockroachDb":
    case "sqlite":
    case "mySql":
    case "duckDb":
    case "oracle":
    case "clickHouse":
    case "cql":
      return quoteIdentifier(name, dialect);
    default: return assertNever(dialect);
  }
}

/** Whether an object's "columns" are the fields of a type (trait `typeFields`): nothing selects them, so they are no column list. */
export const hasFields = (o: SnapObject, engine: Engine | undefined) => o.kind === "type" && !!engineTraits(engine).typeFields;

/** A column list for an INSERT or SELECT (Alt-drag, Ctrl+Alt+Enter); the name of a type with fields. */
export function columnList(o: SnapObject, engine: Engine | undefined) {
  if (hasFields(o, engine)) return qualified(o, engine);
  return (o.columns ?? []).map((c) => columnName(c.name, engine)).join(", ");
}

/** A Cassandra table of counters: its columns outside the key are all counters, and only UPDATE changes one. Another engine's type of that name is an ordinary one. */
export const isCounterTable = (o: SnapObject, engine: Engine | undefined) => dialectOf(engine) === "cql" && o.kind === "table" && (o.columns ?? []).some((c) => c.type === "counter");
/** Why a counter table has no INSERT and no DELETE template. */
export const COUNTER_REFUSAL = {
  insert: "A counter is only added to: Cassandra takes no INSERT here, use UPDATE",
  delete: "A deleted counter cannot be used again safely; add a negative number with UPDATE to bring it back to zero",
} as const;

export function generateDmlTemplate(o: SnapObject, engine: Engine | undefined, kind: "insert" | "update" | "delete"): string {
  const q = (name: string) => columnName(name, engine);
  const qTable = qualified(o, engine);
  const comment = (value: string) => value.replace(/\*\//g, "* /").replace(/[\r\n]/g, " ");
  const cols = o.columns ?? [];
  const pks = cols.filter((c) => c.pk);
  const keyCols = pks.length ? pks : cols.length ? cols.slice(0, 1) : [];
  // A static column (Cassandra) belongs to the partition: a write of nothing else may not name a clustering column.
  const counter = isCounterTable(o, engine);
  const partition = (kind !== "delete" || counter) && cols.some((c) => !c.pk) && cols.every((c) => c.pk || c.keyRole === "static") ? cols.filter((c) => c.keyRole === "partition") : [];
  const where = keyCols.length ? "WHERE " + (partition.length ? partition : keyCols).map((c) => `${q(c.name)} = /* ${comment(c.type)} */ <value>`).join(" AND ") : "WHERE /* specify condition */";

  if (counter) {
    // Only an UPDATE changes a counter; what the other two would say is in the menu (COUNTER_REFUSAL).
    const counters = cols.filter((c) => c.type === "counter").map((c) => `    ${q(c.name)} = ${q(c.name)} + 1`).join(",\n");
    const update = `UPDATE ${qTable}\nSET\n${counters}\n${where};\n`;
    return kind === "update" ? update : `-- ${COUNTER_REFUSAL[kind]}\n${update}`;
  }
  if (kind === "insert") {
    const targetCols = cols.filter((c) => !c.identity && !c.computed);
    // Oracle has no DEFAULT VALUES (D4 S11): the first generated column takes its DEFAULT.
    const generated = cols.find((c) => !c.computed) ?? cols[0];
    if (cols.length && !targetCols.length && dialectOf(engine) === "oracle") return `INSERT INTO ${qTable} (${q(generated.name)})\nVALUES (DEFAULT);\n`;
    if (cols.length && !targetCols.length) return `INSERT INTO ${qTable} DEFAULT VALUES;\n`;
    if (!targetCols.length) return `INSERT INTO ${qTable} (/* columns */)\nVALUES (/* values */);\n`;
    const colList = targetCols.map((c) => q(c.name)).join(", ");
    const valList = targetCols.map((c) => `/* ${comment(c.name)} (${comment(c.type)}) */ <value>`).join(", ");
    const note = dialectOf(engine) === "cql" ? "-- INSERT replaces an existing row with the same primary key.\n" : "";
    return `INSERT INTO ${qTable} (${colList})\nVALUES (${valList});\n${note}`;
  }
  if (kind === "update") {
    const targetCols = cols.filter((c) => !c.pk && !c.identity && !c.computed);
    if (cols.length && !targetCols.length) return "-- No writable non-key columns are available for UPDATE.\n";
    if (!targetCols.length) return `UPDATE ${qTable}\nSET\n    /* column = <value> */\n${where};\n`;
    const setList = targetCols.map((c) => `    ${q(c.name)} = /* ${comment(c.type)} */ <value>`).join(",\n");
    return `UPDATE ${qTable}\nSET\n${setList}\n${where};\n`;
  }
  return `DELETE FROM ${qTable}\n${where};\n`;
}

/** Each action waits for itself: one on an object a refresh replaced must not end the wait of one on the new object. */
let columnReads = 0;

/**
 * Runs an action that reads the object's columns: at once, or once they are read (a large schema's object comes by name,
 * store/objectDetails.ts). One that cannot be read says so and the action does not run: without its columns it would write
 * a statement that looks finished.
 */
export function withColumns(profileId: string, db: string, o: SnapObject, act: () => void): void {
  const reading = readDetails(profileId, db, o);
  if (!reading) return act();
  void trackBusy(`details:${++columnReads}`, `Reading the columns of ${o.name}`, () => reading, { short: "Reading…", source: busySource.object(profileId, db, o) })
    .then((error) => (error === undefined ? act() : toast("error", `The columns of ${o.schema}.${o.name} could not be read: ${error}`)));
}

/** INSERT / UPDATE / DELETE templates open in a tab titled by the verb, like every Script as tab. */
export function scriptDml(profileId: string, db: string, o: SnapObject, kind: "insert" | "update" | "delete") {
  if (detailsPending(o)) return withColumns(profileId, db, o, () => scriptDml(profileId, db, o, kind));
  const engine = useProfiles.getState().byId(profileId)?.engine;
  newQueryTab({ profileId, database: db, text: generateDmlTemplate(o, engine, kind), title: `${kind.toUpperCase()} ${objectLabel(o.schema, o.name, engine)}.sql` });
}

/**
 * Modify a trigger: SQL Server opens the trigger itself (CREATE OR ALTER TRIGGER); PostgreSQL opens its trigger
 * function, found through the trigger's dependencies, since the body lives there.
 */
export function modifyTrigger(profileId: string, db: string, o: SnapObject): Promise<void> {
  if (!engineTraits(useProfiles.getState().byId(profileId)?.engine).triggerFunctions) return openDefinition(profileId, db, ref(o), true);
  const engine = useProfiles.getState().byId(profileId)?.engine;
  // The trigger's id: names repeat across tables, and each trigger has its own function.
  return trackBusy(`triggerFunction\u001f${profileId}\u001f${db}\u001f${o.id}`, `Finding the function of ${objectLabel(o.schema, o.name, engine)}…`, async (signal) => {
    try {
      const sessionId = await useConnections.getState().sessionFor(profileId);
      const deps = await cancellableRpc("meta.dependencies", { sessionId, object: { ...ref(o), profileId, database: db } }, signal);
      const fn = deps.find((d) => d.direction === "uses" && d.object.kind === "func");
      if (!fn) {
        toast("error", `The function of trigger ${o.name} was not found (it may not be visible to this login).`);
        return;
      }
      if (signal.aborted) return;
      // The function's read is a step of this action: Cancel on it stops that read too.
      await openDefinition(profileId, db, { schema: fn.object.schema, name: fn.object.name, kind: "func", objectId: fn.object.objectId }, true, signal);
    } catch (e) {
      if (!isCancelled(e)) toast("error", (e as Error).message);
    }
  }, { short: "Opening…", source: busySource.object(profileId, db, o), cancellable: true });
}

/** The double-click / Enter action of an object: Select top 1000 for tables and views, CREATE script for external objects, else Modify. */
export function openObject(profileId: string, db: string, o: SnapObject) {
  if (o.kind === "table" || o.kind === "view") void scriptObject(profileId, db, ref(o), "selectTop", true);
  else if (o.kind === "trigger") void modifyTrigger(profileId, db, o);
  else if (o.kind === "dbLink" || o.kind === "foreignServer") void scriptObject(profileId, db, ref(o), "create");
  else void openDefinition(profileId, db, ref(o), true);
}

/** Inserts text at the active editor's selection (Ctrl+Enter, Ctrl+Alt+Enter); false without an editor. */
export function insertText(text: string): boolean {
  const tab = useTabs.getState().activeId;
  const ed = tab ? editorForTab(tab) : undefined;
  if (!ed) {
    toast("info", "Open a query tab to insert text.");
    return false;
  }
  const sel = ed.getSelection();
  if (sel) ed.executeEdits("explorer", [{ range: sel, text, forceMoveMarkers: true }]);
  ed.focus();
  return true;
}

export function insertName(o: SnapObject, profileId: string, db: string, columns = false): void {
  const engine = useProfiles.getState().byId(profileId)?.engine;
  if (columns && detailsPending(o) && !hasFields(o, engine)) return withColumns(profileId, db, o, () => insertName(o, profileId, db, true));
  if (o.kind === "dbLink") return void insertText(dbLinkRef(o.name, engine));
  insertText(columns ? columnList(o, engine) : qualified(o, engine));
}

/** Double-click on a database: the active tab uses it (same server), takes the connection (no server), else a new tab. */
export function bindActiveTab(profileId: string, db: string) {
  const s = useTabs.getState();
  const t = s.activeId ? s.tabs[s.activeId] : undefined;
  if (t && t.profileId === profileId) void changeDatabase(t.id, db);
  else if (t && !t.profileId) void changeConnection(t.id, profileId, db);
  else newQueryTab({ profileId, database: db });
}

/**
 * A connect the user started in the Explorer (row, menu, Enter): it opens the server one level (§12), and an
 * unconnected tab takes the connection instead of a new tab piling up, as in the Connect dialog. With `newQuery`, a
 * query tab on the server is the goal: the reused tab is it, and only without one is a tab opened.
 */
export async function connectFromExplorer(profileId: string, opts?: { newQuery?: boolean }) {
  const ok = await useConnections.getState().connect(profileId);
  if (!ok) return false;
  const reuse = tabForNewConnection();
  if (reuse) {
    await changeConnection(reuse, profileId);
    activateTab(reuse);
  } else if (opts?.newQuery) newQueryTab({ profileId });
  return true;
}

export async function copyText(text: string) {
  await navigator.clipboard.writeText(text);
  toast("success", "Copied.");
}
