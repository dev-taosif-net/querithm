// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { Engine, SnapObject } from "../../ipc/contract";

const m = vi.hoisted(() => ({
  scriptObject: vi.fn(async (..._a: unknown[]) => {}),
  openDefinition: vi.fn(async (..._a: unknown[]) => {}),
  newQueryTab: vi.fn(),
  disconnectServer: vi.fn(async (..._a: unknown[]) => {}),
  changeConnection: vi.fn(async (..._a: unknown[]) => {}),
  changeDatabase: vi.fn(async (..._a: unknown[]) => {}),
  startDebug: vi.fn(),
  openErdForTable: vi.fn(),
  openErdForDatabase: vi.fn(),
  openDataCompare: vi.fn(),
  openSchemaCompare: vi.fn(),
  openActivityMonitor: vi.fn(),
  findUsagesOf: vi.fn(),
  renameOf: vi.fn(),
  connect: vi.fn(async () => true),
  repickFile: vi.fn(async (..._a: unknown[]) => true),
  revokeFileAccess: vi.fn(async (..._a: unknown[]) => true),
  reuse: undefined as string | undefined,
}));
vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => []), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));
vi.mock("../../app/actions", () => ({ scriptObject: m.scriptObject, openDefinition: m.openDefinition, newQueryTab: m.newQueryTab, disconnectServer: m.disconnectServer, changeConnection: m.changeConnection, changeDatabase: m.changeDatabase, activateTab: vi.fn() }));
vi.mock("../../app/tabActions", () => ({ tabForNewConnection: () => m.reuse }));
vi.mock("../../debug/startDebug", () => ({ startDebug: m.startDebug }));
vi.mock("../../erd/erdActions", () => ({ openErdForTable: m.openErdForTable, openErdForDatabase: m.openErdForDatabase }));
vi.mock("../../compare/compareActions", () => ({ openDataCompare: m.openDataCompare, openSchemaCompare: m.openSchemaCompare }));
vi.mock("../../monitor/monitorActions", () => ({ openActivityMonitor: m.openActivityMonitor }));
vi.mock("../../refactor/refactorActions", () => ({ findUsagesOf: m.findUsagesOf, renameOf: m.renameOf }));
vi.mock("../../editor/editors", () => ({ editorForTab: () => undefined }));
vi.mock("../../connections/fileAccess", () => ({
  isFileProfile: (p?: { location?: string | null }) => p?.location === "file",
  repickFile: m.repickFile,
  revokeFileAccess: m.revokeFileAccess,
}));

import type { MenuEntry } from "../../app/ToolbarMenu";
import { useConnections } from "../../store/connections";
import { useProfiles } from "../../store/profiles";
import { useSettings } from "../../store/settings";
import { snapKey, useSnapshots } from "../../store/snapshots";
import { useUi } from "../../store/ui";
import { useTabs } from "../../store/tabs";
import { catMenu, dbMenu, leafMenu, menuFor, objectMenu, PACKAGE_REFACTOR, serverMenu } from "../menus";
import { rpc } from "../../ipc/client";
import { cancelBusy, resetBusy, useBusy } from "../../app/busy";
import { DIALECTS, ENGINE_LIST, ENGINES } from "../../engines";
import { ENGINE_TOOL_CAPS } from "../../testing/engineToolCaps";
import type { RowOf } from "../tree";

type Item = Exclude<MenuEntry, "sep">;
const items = (menu: MenuEntry[]) => menu.filter((x): x is Item => x !== "sep");
const labels = (menu: MenuEntry[]) => items(menu).map((x) => x.label);
const find = (menu: MenuEntry[], label: string) => items(menu).find((x) => x.label === label)!;
const sub = (menu: MenuEntry[], label: string) => labels(find(menu, label).sub!);
const base = { level: 1, parent: -1, expandable: false, expanded: false };
const obj = (kind: SnapObject["kind"], over: Partial<SnapObject> = {}): SnapObject => ({ id: 7, schema: "dbo", name: "Orders", kind, columns: kind === "table" || kind === "view" ? [{ name: "Id", type: "int", nullable: false, pk: true, identity: false, computed: false, ordinal: 1 }] : undefined, ...over });
const objRow = (o: SnapObject): RowOf<"obj"> => ({ ...base, t: "obj", key: "o:p:AppDb:x", profileId: "p", db: "AppDb", obj: o, bare: true, leaf: false });
const server = (status: RowOf<"server">["status"], error?: string): RowOf<"server"> => ({ ...base, t: "server", key: "s:p", profileId: "p", status, error });

beforeEach(() => {
  Object.values(m).forEach((f) => typeof f === "function" && f.mockClear());
  m.reuse = undefined;
  useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [] } }, order: ["p"], disconnected: {}, connect: m.connect } as never);
  useSettings.setState({ groupOrder: [], profileOrder: [], explorerSchemaGroups: [], explorerShowAll: false });
  useUi.setState({ dialogs: [] });
  useTabs.setState({ tabs: {}, order: [], activeId: undefined } as never);
});

// Completion Phase 2 slice 1b: Find usages and Rename on every engine; a kind the engine cannot rename says why up front.
describe.each<[Engine, SnapObject["kind"], string | undefined]>([
  ["sqlite", "table", undefined],
  ["sqlite", "view", "SQLite cannot rename a view; create it again under the new name"],
  ["duckDb", "table", undefined],
  ["duckDb", "view", undefined],
  ["duckDb", "func", "DuckDB cannot rename a macro; create it under the new name"],
  ["duckDb", "sequence", "Rename on DuckDB covers tables, views and columns"],
  ["mySql", "proc", "MySQL cannot rename a routine; create it under the new name"],
  ["mySql", "view", undefined],
  ["pg", "func", undefined],
  ["oracle", "view", undefined],
  ["mssql", "proc", undefined],
  // Phase D5: RENAME TABLE renames tables, views, materialized views and dictionaries; the sidecar refuses what it cannot carry through.
  ["clickHouse", "table", undefined],
  ["clickHouse", "view", undefined],
])("Rename… on %s %s", (engine, kind, reason) => {
  it(reason ? "is unavailable with the engine's reason" : "is available", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
    const menu = objectMenu(objRow(obj(kind, kind === "func" || kind === "proc" ? { params: [] } : {})));
    expect(find(menu, "Rename…").unavailable).toBe(reason);
    expect(find(menu, "Find usages").unavailable).toBeUndefined();
  });
});

// Review of slice 1b: SQLite and DuckDB rename only a table's columns; a view's column says why up front.
describe.each<[Engine, SnapObject["kind"], string | undefined]>([
  ["sqlite", "view", "SQLite cannot rename a column of a view; name it with AS in the view's definition"],
  ["sqlite", "table", undefined],
  ["duckDb", "view", "DuckDB cannot rename a column of a view; name it with AS in the view's definition"],
  ["duckDb", "table", undefined],
  ["pg", "view", undefined],
  ["clickHouse", "view", "ClickHouse cannot rename a column of a view; name it with AS in the view's definition"],
  ["clickHouse", "table", undefined],
])("Rename… on a column of a %s %s", (engine, kind, reason) => {
  it(reason ? "is unavailable with the engine's reason" : "is available", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
    const leaf = leafMenu({ ...base, t: "leaf", key: "k", text: "id", icon: "column", tone: "muted", obj: obj(kind), profileId: "p", db: "AppDb", column: "id" } as never);
    expect(find(leaf, "Rename…").unavailable).toBe(reason);
    expect(find(leaf, "Find usages").unavailable).toBeUndefined();
  });
});

describe("object menus (Cassandra)", () => {
  beforeEach(() => useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "cassandra", environment: "dev" } as never] }));

  it("Count rows is off: it would read every partition of the cluster", () => {
    expect(find(objectMenu(objRow(obj("table"))), "Count rows").unavailable).toBe("Counting reads every partition on the cluster. Run SELECT COUNT(*) yourself if you need it.");
  });

  it("a query reads one table: there are no joins to remember", () => {
    for (const kind of ["table", "view"] as const) expect(labels(objectMenu(objRow(obj(kind))))).not.toContain("Remembered joins…");
    for (const engine of ENGINE_LIST.filter((e) => e !== "cassandra")) {
      useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
      expect(labels(objectMenu(objRow(obj("table")))), engine).toContain("Remembered joins…");
    }
  });

  const scriptAs = (o: SnapObject) => Object.fromEntries(items(find(objectMenu(objRow(o)), "Script as").sub!).map((i) => [i.label, i.unavailable]));

  it("a table's templates are all on; a counter table has UPDATE only, and the others say why", () => {
    expect(scriptAs(obj("table"))).toEqual({ CREATE: undefined, "DROP and CREATE": undefined, DROP: undefined, INSERT: undefined, UPDATE: undefined, DELETE: undefined });
    const counters = obj("table", { columns: [{ name: "page", type: "text", nullable: false, pk: true, identity: false, computed: false, ordinal: 1 }, { name: "hits", type: "counter", nullable: true, pk: false, identity: false, computed: false, ordinal: 2 }] });
    expect(scriptAs(counters)).toEqual({
      CREATE: undefined, "DROP and CREATE": undefined, DROP: undefined, UPDATE: undefined,
      INSERT: "A counter is only added to: Cassandra takes no INSERT here, use UPDATE",
      DELETE: "A deleted counter cannot be used again safely; add a negative number with UPDATE to bring it back to zero",
    });
    // Only Cassandra has counters: another engine's type of that name is an ordinary one.
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "pg", environment: "dev" } as never] });
    expect(scriptAs(counters).INSERT).toBeUndefined();
  });

  it("a type's fields are no column list to insert; another engine's type keeps the entry", () => {
    const columns = [{ name: "street", type: "text", nullable: true, pk: false, identity: false, computed: false, ordinal: 1 }];
    expect(labels(objectMenu(objRow(obj("type", { columns }))))).not.toContain("Insert column list");
    expect(labels(objectMenu(objRow(obj("table", { columns }))))).toContain("Insert column list");
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "mssql", environment: "dev" } as never] });
    expect(labels(objectMenu(objRow(obj("type", { columns }))))).toContain("Insert column list");
  });

  it("ALTER is on for what CQL can replace, and says what to do for the rest", () => {
    expect(scriptAs(obj("func", { params: [] })).ALTER).toBeUndefined();
    expect(scriptAs(obj("view")).ALTER).toBe("CQL can change only a view's options; use DROP and CREATE");
    expect(scriptAs(obj("type")).ALTER).toBe("Change a type with ALTER TYPE … ADD or RENAME");
    const trigger = scriptAs(obj("trigger", { parentObjectId: 7 }));
    expect(trigger.ALTER).toBe("Cassandra has no ALTER TRIGGER; drop and create it instead");
    expect(trigger.ENABLE).toBe("Cassandra cannot disable a trigger; drop and create it instead");
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "mssql", environment: "dev" } as never] });
    expect(scriptAs(obj("view")).ALTER).toBeUndefined();
  });
});

// The menu names the number of rows the sidecar's script really asks for (the provider's SelectTopScript).
it.each<[Engine, number]>([["mssql", 1000], ["pg", 1000], ["oracle", 1000], ["cockroachDb", 1000], ["sqlite", 100], ["duckDb", 100], ["mySql", 100], ["tiDb", 100], ["clickHouse", 100], ["cassandra", 100]])(
  "%s: the first action is Select top %i, as its script reads", (engine, rows) => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
    expect(items(objectMenu(objRow(obj("table"))))[0].label).toBe(`Select top ${rows}`);
  });

describe.each<Engine>(["mssql", "pg"])("object menus (%s)", (engine) => {
  beforeEach(() => useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "prod" } as never] }));

  it("table: the default action first and bold, Script as ▸ with every variant, every old item still there", () => {
    const menu = objectMenu(objRow(obj("table")));
    expect(items(menu)[0]).toMatchObject({ label: "Select top 1000", bold: true, detail: "runs", hint: "Double-click" });
    expect(labels(menu)).toEqual(["Select top 1000", "Count rows", "Script as", "Insert name", "Insert column list", "Copy name", "Find usages", "Rename…", "Dependencies", "View ER diagram", "Remembered joins…", "Compare data…", "Import data into this table…", "Refresh “AppDb”"]);
    expect(find(menu, "Script as")).toMatchObject({ detail: "new tab, nothing runs" });
    expect(sub(menu, "Script as")).toEqual(["CREATE", "DROP and CREATE", "DROP", "INSERT", "UPDATE", "DELETE"]); // no ALTER for a table
    expect(find(menu, "Find usages")).toMatchObject({ hint: "Shift+F12" });
  });

  it("view: Select top 1000, Modify, ALTER in Script as, column list, no ER diagram", () => {
    const menu = objectMenu(objRow(obj("view")));
    expect(labels(menu).slice(0, 2)).toEqual(["Select top 1000", "Modify"]);
    expect(sub(menu, "Script as")).toContain("ALTER");
    expect(labels(menu)).not.toContain("View ER diagram");
    expect(labels(menu)).toContain("Compare data…");
  });

  it("procedure: Modify is the default; Debug only on PostgreSQL, otherwise shown with the reason", () => {
    const menu = objectMenu(objRow(obj("proc", { params: [] })));
    expect(items(menu)[0]).toMatchObject({ label: "Modify", bold: true });
    expect(find(menu, "Execute…")).toBeTruthy();
    expect(find(menu, "Debug…").unavailable).toBe(engine === "pg" ? undefined : "PostgreSQL only");
    expect(sub(menu, "Script as").at(-1)).toBe(engine === "pg" ? "CALL" : "EXECUTE");
    find(menu, "Debug…").run();
    expect(m.startDebug).toHaveBeenCalledTimes(1);
  });

  it("synonyms keep Find usages and Rename, unavailable with the reason (they were hidden before)", () => {
    const menu = objectMenu(objRow(obj("synonym")));
    expect(find(menu, "Find usages").unavailable).toBe("Not for synonyms");
    expect(find(menu, "Rename…").unavailable).toBe("Not for synonyms");
  });

  it("trigger: Modify (the trigger function on PostgreSQL), ENABLE / DISABLE scripts, refused for a PostgreSQL trigger on a view", () => {
    const t = obj("trigger", { name: "tr", parentObjectId: 7 });
    const menu = objectMenu(objRow(t), { parent: obj("view") });
    expect(items(menu)[0].label).toBe(engine === "pg" ? "Modify trigger function" : "Modify");
    const s = find(menu, "Script as").sub!;
    expect(labels(s)).toEqual(["CREATE", "ALTER", "DROP and CREATE", "DROP", "ENABLE", "DISABLE"]);
    expect(items(s).find((x) => x.label === "ENABLE")!.unavailable).toBe(engine === "pg" ? "ALTER TABLE does not accept views" : undefined);
    expect(labels(objectMenu(objRow(t), { parent: obj("table") })).includes("Find usages")).toBe(false);
  });

  it("Script as items script into a new tab and never run (only Select top 1000 runs)", () => {
    const menu = objectMenu(objRow(obj("table")));
    items(find(menu, "Script as").sub!).find((x) => x.label === "DROP")!.run();
    expect(m.scriptObject).toHaveBeenLastCalledWith("p", "AppDb", { schema: "dbo", name: "Orders", kind: "table", objectId: 7 }, "drop");
    items(menu)[0].run();
    expect(m.scriptObject).toHaveBeenLastCalledWith("p", "AppDb", expect.anything(), "selectTop", true);
  });

  it("session actions wait for a reconnecting server instead of asking for a password; copy and insert still work", () => {
    useConnections.setState({ servers: { p: { profileId: "p", status: "connecting", databases: [] } } } as never);
    const menu = objectMenu(objRow(obj("table")));
    expect(find(menu, "Select top 1000").unavailable).toBe("Waiting for Srv to reconnect");
    expect(find(menu, "Script as").unavailable).toBeTruthy();
    expect(find(menu, "Copy name").unavailable).toBeUndefined();
    useConnections.setState({ servers: { p: { profileId: "p", status: "error", databases: [] } } } as never);
    expect(find(objectMenu(objRow(obj("table"))), "Select top 1000").unavailable).toBe("Reconnect first");
  });

  it("a search result can be revealed in the tree", () => {
    const reveal = vi.fn();
    const menu = objectMenu(objRow(obj("table")), { reveal });
    find(menu, "Reveal in tree").run();
    expect(reveal).toHaveBeenCalled();
  });

  it("column leaves: insert, copy, find usages and rename of the column", () => {
    const leaf: RowOf<"leaf"> = { ...base, t: "leaf", key: "l", text: "Id", icon: "key", tone: "warn", drag: "Id", obj: obj("table"), profileId: "p", db: "AppDb", column: "Id" };
    const menu = leafMenu(leaf);
    expect(labels(menu)).toEqual(["Insert name", "Copy name", "Find usages", "Rename…"]);
    find(menu, "Find usages").run();
    expect(m.findUsagesOf).toHaveBeenCalledWith("p", "AppDb", { schema: "dbo", name: "Orders", kind: "table", column: "Id" });
  });
});

describe.each<[Engine, string]>([["sqlite", "SQLite"], ["mySql", "MySQL"]])("object menus (%s)", (engine, name) => {
  beforeEach(() => useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] }));

  it("a trigger cannot be enabled or disabled: the engine has no such statement", () => {
    const menu = objectMenu(objRow(obj("trigger", { name: "tr", parentObjectId: 7 })), { parent: obj("table") });
    expect(items(menu)[0].label).toBe("Modify");
    const s = find(menu, "Script as").sub!;
    for (const l of ["ENABLE", "DISABLE"]) expect(items(s).find((x) => x.label === l)!.unavailable).toBe(`${name} cannot disable a trigger; drop and create it instead`);
  });

  it("a routine: Execute… only where procedures exist (MySQL calls it with CALL / SELECT); never a debugger", () => {
    const menu = objectMenu(objRow(obj("proc", { params: [] })));
    expect(find(menu, "Debug…").unavailable).toBe("PostgreSQL only");
    if (engine === "mySql") {
      expect(find(menu, "Execute…").unavailable).toBeUndefined();
      expect(sub(menu, "Script as").at(-1)).toBe("CALL");
      expect(sub(objectMenu(objRow(obj("func", { params: [] }))), "Script as").at(-1)).toBe("SELECT");
    } else {
      expect(find(menu, "Execute…").unavailable).toBe("SQLite has no stored procedures");
      expect(sub(menu, "Script as")).not.toContain("EXECUTE");
    }
  });

  it("the Activity monitor: SQLite has none, said with the reason; MySQL / MariaDB has one (its sidecar provider reads sessions)", () => {
    expect(find(serverMenu(server("connected")), "Activity monitor").unavailable).toBe(engine === "sqlite" ? `${name} has no activity monitor` : undefined);
  });
});

describe("Oracle package menus (D4 S08)", () => {
  beforeEach(() => useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "oracle", environment: "dev" } as never] }));
  const spec = obj("package", { schema: "APP", name: "PKG", members: ["P(A IN NUMBER)"] });
  const body = obj("packageBody", { id: 8, schema: "APP", name: "PKG", specObjectId: 7 });

  it("a specification: Modify first; Script as the specification, with its body, ALTER … COMPILE and the drops", () => {
    const menu = objectMenu(objRow(spec));
    expect(items(menu)[0]).toMatchObject({ label: "Modify", bold: true, hint: "Double-click" });
    expect(labels(menu)).not.toContain("Execute…");
    expect(labels(menu)).not.toContain("Debug…");
    expect(sub(menu, "Script as")).toEqual(["CREATE", "CREATE with body", "ALTER … COMPILE", "DROP and CREATE", "DROP"]);
    const s = find(menu, "Script as").sub!;
    find(s, "CREATE with body").run();
    expect(m.scriptObject).toHaveBeenLastCalledWith("p", "AppDb", { schema: "APP", name: "PKG", kind: "package", objectId: 7 }, "create", false, true);
    find(s, "CREATE").run();
    expect(m.scriptObject).toHaveBeenLastCalledWith("p", "AppDb", { schema: "APP", name: "PKG", kind: "package", objectId: 7 }, "create");
    find(menu, "Modify").run();
    expect(m.openDefinition).toHaveBeenLastCalledWith("p", "AppDb", { schema: "APP", name: "PKG", kind: "package", objectId: 7 }, true);
  });

  it("a body: Modify opens the body itself, and there is no CREATE with body", () => {
    const menu = objectMenu(objRow(body));
    expect(items(menu)[0]).toMatchObject({ label: "Modify", bold: true });
    expect(sub(menu, "Script as")).toEqual(["CREATE", "ALTER … COMPILE", "DROP and CREATE", "DROP"]);
    find(menu, "Modify").run();
    expect(m.openDefinition).toHaveBeenLastCalledWith("p", "AppDb", { schema: "APP", name: "PKG", kind: "packageBody", objectId: 8 }, true);
  });

  it("find usages and rename stay in the menu, unavailable with the reason, for both parts", () => {
    for (const o of [spec, body]) {
      const menu = objectMenu(objRow(o));
      expect(find(menu, "Find usages").unavailable).toBe(PACKAGE_REFACTOR);
      expect(find(menu, "Rename…").unavailable).toBe(PACKAGE_REFACTOR);
    }
  });
});

describe("Oracle routine, trigger and table menus (D4 S11)", () => {
  beforeEach(() => useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "oracle", environment: "dev" } as never] }));

  it("a procedure or function: Execute… opens the dialog, Script as ends in EXECUTE", () => {
    for (const kind of ["proc", "func"] as const) {
      const menu = objectMenu(objRow(obj(kind, { schema: "APP", name: "P" })));
      expect(find(menu, "Execute…").unavailable).toBeUndefined();
      expect(sub(menu, "Script as")).toEqual(["CREATE", "ALTER", "DROP and CREATE", "DROP", "EXECUTE"]);
      find(find(menu, "Script as").sub!, "EXECUTE").run();
      expect(m.scriptObject).toHaveBeenLastCalledWith("p", "AppDb", { schema: "APP", name: "P", kind, objectId: 7 }, "execute");
    }
  });

  it("the server offers the Activity monitor (D4 S12); a routine has no debugger, said with the reason", () => {
    const monitor = find(serverMenu(server("connected")), "Activity monitor");
    expect(monitor.unavailable).toBeUndefined();
    monitor.run();
    expect(m.openActivityMonitor).toHaveBeenCalledWith("p");
    expect(find(objectMenu(objRow(obj("proc", { schema: "APP", name: "P" }))), "Debug…").unavailable).toBe("PostgreSQL only");
  });

  it("a trigger enables and disables on a table's trigger and a view's alike", () => {
    for (const parent of [obj("table"), obj("view")]) {
      const menu = objectMenu(objRow(obj("trigger", { schema: "APP", name: "TRG" })), { parent });
      expect(find(find(menu, "Script as").sub!, "ENABLE").unavailable).toBeUndefined();
      expect(find(find(menu, "Script as").sub!, "DISABLE").unavailable).toBeUndefined();
    }
  });

  it("find usages and rename are offered for tables, views and routines", () => {
    for (const kind of ["table", "view", "proc", "func", "sequence"] as const) {
      const menu = objectMenu(objRow(obj(kind, { schema: "APP", name: "X" })));
      expect(find(menu, "Find usages").unavailable).toBeUndefined();
      expect(find(menu, "Rename…").unavailable).toBeUndefined();
    }
  });
});

describe("server, database, folder and saved menus", () => {
  beforeEach(() => useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "pg", environment: "staging" } as never] }));

  it("connected: new query, refresh, activity monitor, edit, and a neutral Disconnect that says what it closes", () => {
    useTabs.setState({ tabs: { t1: { id: "t1", profileId: "p", sessionId: "x" } }, order: ["t1"] } as never);
    const menu = serverMenu(server("connected"));
    expect(labels(menu)).toEqual(["New query", "Refresh databases", "Activity monitor", "Edit profile…", "Move to group…", "Duplicate profile…", "Disconnect"]);
    expect(find(menu, "Disconnect")).toMatchObject({ detail: "closes 1 tab session" });
    expect(find(menu, "Disconnect").unavailable).toBeUndefined();
    find(menu, "Disconnect").run();
    expect(m.disconnectServer).toHaveBeenCalledWith("p");
  });

  it.each(ENGINE_LIST)("%s: Refresh names what the engine has, databases or keyspaces", (engine) => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
    expect(labels(serverMenu(server("connected")))[1]).toBe(engine === "cassandra" ? "Refresh keyspaces" : "Refresh databases");
  });

  it("Duplicate profile… opens the profile editor on a copy (the copy never keeps a file grant, see duplicateProfile)", () => {
    find(serverMenu(server("connected")), "Duplicate profile…").run();
    expect(useUi.getState().dialogs.at(-1)).toMatchObject({ kind: "profile", copyOf: "p" });
  });

  it("an in-memory server lists no databases: Refresh databases says why", () => {
    const row = { ...server("connected"), memory: true };
    expect(find(serverMenu(row), "Refresh databases").unavailable).toBe("In-memory: each tab has its own database");
  });

  it("failed: Reconnect first and bold, Copy error, server tools unavailable with the reason", () => {
    const menu = serverMenu(server("error", "timed out"));
    expect(items(menu)[0]).toMatchObject({ label: "Reconnect", bold: true, hint: "Enter" });
    for (const l of ["New query", "Refresh databases", "Activity monitor"]) expect(find(menu, l).unavailable).toBe("Not connected");
    expect(find(menu, "Disconnect").detail).toBe("stops retrying");
  });

  it("not connected: Connect first; New query connects first; no Pin to top option", () => {
    const menu = serverMenu(server("off"));
    expect(items(menu)[0]).toMatchObject({ label: "Connect", bold: true });
    expect(find(menu, "New query").detail).toBe("connects first");
    expect(labels(menu)).not.toContain("Pin to top");
    find(menu, "Connect").run();
    expect(m.connect).toHaveBeenCalledWith("p");
  });

  it("New query on a server that is not connected opens one query tab: the unconnected tab it reuses, or a new one", async () => {
    m.reuse = "t1";
    find(serverMenu(server("off")), "New query").run();
    await vi.waitFor(() => expect(m.changeConnection).toHaveBeenCalledWith("t1", "p"));
    expect(m.newQueryTab).not.toHaveBeenCalled();
    m.reuse = undefined;
    find(serverMenu(server("off")), "New query").run();
    await vi.waitFor(() => expect(m.newQueryTab).toHaveBeenCalledTimes(1));
    expect(m.newQueryTab).toHaveBeenCalledWith({ profileId: "p" });
  });

  it("while the server reconnects, every session-bound object and column action says it is waiting", () => {
    useConnections.setState({ servers: { p: { profileId: "p", status: "connecting", databases: [] } } } as never);
    const menu = objectMenu(objRow(obj("table")));
    for (const l of ["Select top 1000", "Count rows", "Script as", "Find usages", "Rename…", "Dependencies", "View ER diagram", "Compare data…", "Import data into this table…"])
      expect(find(menu, l).unavailable).toBe("Waiting for Srv to reconnect");
    for (const l of ["Insert name", "Copy name"]) expect(find(menu, l).unavailable).toBeUndefined();
    const leaf = leafMenu({ ...base, t: "leaf", key: "k", text: "Id", icon: "column", tone: "muted", obj: obj("table"), profileId: "p", db: "AppDb", column: "Id" } as never);
    expect(find(leaf, "Find usages").unavailable).toBe("Waiting for Srv to reconnect");
    expect(find(leaf, "Rename…").unavailable).toBe("Waiting for Srv to reconnect");
  });

  it("database: Use in active tab is the default; every old item; Group by schema is a checkbox; an offline database says why", () => {
    const row: RowOf<"db"> = { ...base, t: "db", key: "db:p:AppDb", profileId: "p", db: "AppDb", active: false, state: "ok" };
    const menu = dbMenu(row);
    expect(labels(menu)).toEqual(["Use in active tab", "New query", "Refresh metadata", "Full metadata reload", "View ER diagram", "Schema compare…", "Data compare…", "Import data…", "Copy name", "Group by schema"]);
    find(menu, "Group by schema").run();
    expect(useSettings.getState().explorerSchemaGroups).toEqual(["p|AppDb"]);
    const off = dbMenu({ ...row, state: "offline", dbState: "RESTORING" });
    expect(find(off, "Refresh metadata").unavailable).toBe("Database is restoring");
    expect(find(off, "Copy name").unavailable).toBeUndefined();
  });

  it("category: show only this kind, clear its filter, refresh the database", () => {
    const row: RowOf<"cat"> = { ...base, t: "cat", key: "c:p:AppDb:tables", profileId: "p", db: "AppDb", cat: "tables", count: 3, filter: "ord" };
    expect(labels(catMenu(row))).toEqual(["Show only tables", "Clear filter", "Refresh “AppDb”"]);
  });

  it("notes and headers have no menu", () => {
    expect(menuFor({ ...base, t: "note", key: "n", text: "x", tone: "muted" })).toBeNull();
    expect(menuFor({ ...base, t: "header", key: "h", text: "TABLES" })).toBeNull();
  });
});

describe("database files and namespace levels (Phase D)", () => {
  const fileProfile = { id: "p", name: "App", engine: "sqlite", environment: "dev", location: "file", file: { grantId: "g", displayName: "app.db" } };

  it.each(["connected", "error", "off"] as const)("a file server (%s) offers Re-pick file… and Revoke file access…", (status) => {
    useProfiles.setState({ profiles: [fileProfile as never] });
    const menu = serverMenu(server(status, status === "error" ? "The database file is gone." : undefined));
    expect(labels(menu)).toEqual(expect.arrayContaining(["Re-pick file…", "Revoke file access…"]));
    expect(labels(menu).indexOf("Re-pick file…")).toBe(labels(menu).indexOf("Duplicate profile…") + 1);
    find(menu, "Re-pick file…").run();
    expect(m.repickFile).toHaveBeenCalledWith("p");
    find(menu, "Revoke file access…").run();
    expect(m.revokeFileAccess).toHaveBeenCalledWith("p");
  });

  it("a file profile with no file picked cannot revoke; server and in-memory profiles have neither item", () => {
    useProfiles.setState({ profiles: [{ ...fileProfile, file: null } as never] });
    expect(find(serverMenu(server("connected")), "Revoke file access…").unavailable).toBe("No file picked");
    for (const p of [{ id: "p", name: "Srv", engine: "pg", environment: "dev" }, { ...fileProfile, location: "memory", file: null }]) {
      useProfiles.setState({ profiles: [p as never] });
      expect(labels(serverMenu(server("connected")))).not.toContain("Re-pick file…");
      expect(labels(serverMenu(server("connected")))).not.toContain("Revoke file access…");
    }
  });

  const dbRow = { ...base, t: "db" as const, key: "d:p:main", profileId: "p", db: "main", active: false, state: "ok" as const };

  it("schema and data compare say why the engine lacks them (the sidecar's capability reason); available engines say nothing", () => {
    // DuckDB lacks both; SQLite has had them since Phase D1 (the second half below).
    const reason = (f: string) => `DuckDB has no ${f} in Querithm.`;
    const caps = (available: boolean) => ({ schemaCompare: { available, reason: available ? null : reason("schema compare") }, dataCompare: { available, reason: available ? null : reason("data compare") } });
    useProfiles.setState({ profiles: [{ ...fileProfile, engine: "duckDb" } as never] });
    useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [], caps: caps(false) as never } } } as never);
    expect(find(dbMenu(dbRow as never), "Schema compare…").unavailable).toBe(reason("schema compare"));
    expect(find(dbMenu(dbRow as never), "Data compare…").unavailable).toBe(reason("data compare"));
    expect(find(menuFor({ ...base, t: "schema", key: "sc", profileId: "p", db: "main", schema: "main" } as never)!, "Schema compare…").unavailable).toBe(reason("schema compare"));
    expect(find(objectMenu({ ...objRow(obj("table", { schema: "main" })), db: "main" }), "Compare data…").unavailable).toBe(reason("data compare"));
    // The ER diagram and import stay: DuckDB has both.
    expect(find(dbMenu(dbRow as never), "View ER diagram").unavailable).toBeUndefined();
    expect(find(dbMenu(dbRow as never), "Import data…").unavailable).toBeUndefined();
    useProfiles.setState({ profiles: [fileProfile as never] });
    useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [], caps: caps(true) as never } } } as never);
    expect(find(dbMenu(dbRow as never), "Schema compare…").unavailable).toBeUndefined();
    expect(find(objectMenu(objRow(obj("table"))), "Compare data…").unavailable).toBeUndefined();
  });

  it("import from the explorer goes through a query tab session on a session-owned engine's database; none for a server", () => {
    useProfiles.setState({ profiles: [{ ...fileProfile, location: "memory", file: null } as never] });
    useTabs.setState({ tabs: { t: { id: "t", title: "q", profileId: "p", database: "main", sessionId: "s1" } }, order: ["t"], activeId: "t" } as never);
    find(dbMenu(dbRow as never), "Import data…").run();
    expect(useUi.getState().dialogs.at(-1)).toEqual({ kind: "import", profileId: "p", database: "main", sessionId: "s1" });
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "pg", environment: "dev" } as never] });
    find(objectMenu({ ...objRow(obj("table")), db: "main" }), "Import data into this table…").run();
    expect(useUi.getState().dialogs.at(-1)).toEqual({ kind: "import", profileId: "p", database: "main", schema: "dbo", table: "Orders" });
  });
  it.each([
    ["schemas", "Group by schema", undefined],
    ["attached", "Group by attached database", undefined],
    ["databases", "Group by schema", "The database is the schema here"],
  ] as const)("Capabilities.namespaces %s names the grouping level", (namespaces, label, unavailable) => {
    useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [], caps: { namespaces } as never } } } as never);
    const item = items(dbMenu(dbRow as never)).at(-1)!;
    expect(item).toMatchObject({ label, checked: false });
    expect(item.unavailable).toBe(unavailable);
  });
});

describe("linked servers, foreign servers and database link menus", () => {
  it("Oracle database link offers @dblink insert/copy, CREATE/DROP scripting without ALTER, and disables refactor", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Ora", engine: "oracle", environment: "dev" } as never] });
    const menu = objectMenu(objRow(obj("dbLink", { schema: "APP", name: "HR_LINK" })));
    expect(labels(menu)).toContain("Insert @dblink");
    expect(labels(menu)).toContain("Copy @dblink");
    expect(sub(menu, "Script as")).toEqual(["CREATE", "DROP and CREATE", "DROP"]);
    expect(find(menu, "Find usages").unavailable).toBe("Not available for database links");
    expect(find(menu, "Rename…").unavailable).toBe("Not available for database links");
    expect(labels(menu)).not.toContain("Dependencies");
  });

  it("PostgreSQL foreign server scripts CREATE/DROP without ALTER and disables refactor", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Pg", engine: "pg", environment: "dev" } as never] });
    const menu = objectMenu(objRow(obj("foreignServer", { schema: "", name: "crm_srv" })));
    expect(sub(menu, "Script as")).toEqual(["CREATE", "DROP and CREATE", "DROP"]);
    expect(find(menu, "Find usages").unavailable).toBe("Not available for foreign servers");
    expect(find(menu, "Rename…").unavailable).toBe("Not available for foreign servers");
  });

  it("SQL Server linked server and remote table menus script safely without auto-running", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Ms", engine: "mssql", environment: "prod" } as never] });
    const srvMenu = menuFor({ ...base, t: "linkedServer", key: "ls:p:ERP", profileId: "p", server: { name: "ERP", canBrowse: true, canTest: true } })!;
    expect(labels(srvMenu)).toEqual(expect.arrayContaining(["Test connection", "Script OPENQUERY", "Refresh catalogs"]));

    const tblMenu = menuFor({ ...base, t: "linkedTable", key: "lt:p:ERP:Db:table:dbo.Orders", profileId: "p", serverName: "ERP", catalog: "Db", table: { schema: "dbo", name: "Orders", kind: "table" } })!;
    expect(items(tblMenu)[0]).toMatchObject({ label: "Select top 1000", bold: true, detail: "new tab, nothing runs" });
    items(tblMenu)[0].run();
    expect(m.newQueryTab).toHaveBeenCalledWith(expect.objectContaining({
      profileId: "p",
      text: "SELECT TOP (1000) *\nFROM [ERP].[Db].[dbo].[Orders];\n",
    }));

    const defCatMenu = menuFor({ ...base, t: "linkedCatalog", key: "lc:p:ERP:", profileId: "p", serverName: "ERP", catalog: { name: "", description: "Default catalog" } })!;
    expect(find(defCatMenu, "Copy name").unavailable).toBe("Virtual default catalog");
    expect(find(defCatMenu, "Refresh tables").unavailable).toBeUndefined();
  });
});

// Two-row top bar plan S5: the explorer's database tools and the top bar's (app/__tests__/DbTools.test.tsx) read the
// same per-engine capabilities and say the same reason (app/toolRefusal.ts).
describe.each(ENGINE_LIST)("database tools on %s: available, or greyed with the engine's reason", (engine) => {
  const caps = ENGINE_TOOL_CAPS[engine];
  const reason = (c: { available: boolean; reason?: string | null }) => (c.available ? undefined : c.reason);
  const dbRow = { ...base, t: "db" as const, key: "d:p:AppDb", profileId: "p", db: "AppDb", active: false, state: "ok" as const };
  beforeEach(() => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
    useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [], caps: caps as never } } } as never);
  });

  it("database, table and server menus", () => {
    expect(find(dbMenu(dbRow as never), "View ER diagram").unavailable).toBeUndefined();
    expect(find(dbMenu(dbRow as never), "Import data…").unavailable).toBe(reason(caps.import));
    expect(find(dbMenu(dbRow as never), "Schema compare…").unavailable).toBe(reason(caps.schemaCompare));
    expect(find(dbMenu(dbRow as never), "Data compare…").unavailable).toBe(reason(caps.dataCompare));
    const table = objectMenu(objRow(obj("table")));
    expect(find(table, "Import data into this table…").unavailable).toBe(reason(caps.import));
    expect(find(table, "Compare data…").unavailable).toBe(reason(caps.dataCompare));
    expect(find(serverMenu(server("connected")), "Activity monitor").unavailable).toBe(reason(caps.monitor));
  });

  it("Find usages and Rename, on a table and on its columns", () => {
    expect(caps.references.available).toBe(engine !== "cassandra");
    const leaf = leafMenu({ ...base, t: "leaf", key: "k", text: "id", icon: "column", tone: "muted", obj: obj("table"), profileId: "p", db: "AppDb", column: "id" } as never);
    for (const menu of [objectMenu(objRow(obj("table"))), leaf]) {
      expect(find(menu, "Rename…").unavailable).toBe(reason(caps.references));
      expect(find(menu, "Find usages").unavailable).toBe(reason(caps.references));
    }
  });

  it("before the server reports its capabilities the engine decides", () => {
    useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [] } } } as never);
    const traits = ENGINES[engine];
    expect(find(serverMenu(server("connected")), "Activity monitor").unavailable).toBe(traits.monitor ? undefined : `${traits.shortLabel} has no activity monitor`);
    expect(!!traits.monitor).toBe(caps.monitor.available);
    const item = find(dbMenu(dbRow as never), "Import data…").unavailable;
    if (caps.import.available) expect(item).toBeUndefined();
    else expect(caps.import.reason).toContain(item!.replace(/\.$/, "")); // the same words, without the why
  });
});

// Cancel for metadata calls (ARCHITECTURE §16): Count rows on a server that never answers.
describe.each(ENGINE_LIST.filter((e) => ENGINES[e].countRowsRefusal === null))("Count rows on %s", (engine) => {
  beforeEach(() => {
    resetBusy();
    useUi.setState({ toasts: [] } as never);
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
  });

  it("Cancel on the status item ends a count that never answers: no toast, the server is told to stop, and the next click counts", async () => {
    const send = vi.mocked(rpc);
    send.mockImplementation(((method: string) => (method === "meta.cancel" ? Promise.resolve({ cancelled: true }) : new Promise(() => {}))) as never);
    find(objectMenu(objRow(obj("table"))), "Count rows").run();
    await vi.waitFor(() => expect(send).toHaveBeenCalledWith("meta.rowCounts", expect.objectContaining({ objectIds: [7], cancelId: expect.any(String) })));
    const entry = useBusy.getState().entries[0];
    expect(entry).toMatchObject({ short: "Counting…", cancellable: true });
    expect(cancelBusy(entry.id)).toBe(true);
    const { cancelId } = send.mock.calls.find((c) => c[0] === "meta.rowCounts")![1] as { cancelId: string };
    await vi.waitFor(() => expect(send).toHaveBeenCalledWith("meta.cancel", { cancelId }));
    expect(useBusy.getState().entries).toEqual([]);

    send.mockImplementation((async () => [{ objectId: 7, rows: 42, estimated: false }]) as never);
    find(objectMenu(objRow(obj("table"))), "Count rows").run();
    await vi.waitFor(() => expect(useUi.getState().toasts.map((t) => t.text)).toEqual(["dbo.Orders: 42 rows"]));
  });
});

// Completion Phase 2 slice 7: what writes the columns of a table into a script reads them first in a schema sent by name.
describe.each(ENGINE_LIST)("a table of a schema sent by name (%s)", (engine) => {
  const key = snapKey("p", "AppDb");
  const seed = () => {
    useUi.setState({ toasts: [] });
    const o = obj("table", { columns: undefined, detailCount: 1 });
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine, environment: "dev" } as never] });
    useSnapshots.setState({ entries: { [key]: { key, profileId: "p", database: "AppDb", status: "fresh", version: 1, snapshot: { objects: [o] }, index: { byId: new Map([[o.id, o]]) } } as never } });
    return o;
  };
  const insert = (o: SnapObject) => find(find(objectMenu(objRow(o)), "Script as").sub!, "INSERT").run();

  it("INSERT waits for its columns", async () => {
    vi.mocked(rpc).mockResolvedValue([obj("table")] as never);
    const o = seed();
    expect(labels(objectMenu(objRow(o)))).toContain("Insert column list");
    insert(o);
    expect(m.newQueryTab).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(m.newQueryTab).toHaveBeenCalledTimes(1));
    expect(m.newQueryTab.mock.calls[0][0].text).toMatch(/^INSERT INTO [^\n]*Orders[^\n]*\(.*Id.*\)/);
  });

  it("an action on the object a refresh brought does not end with the one on the object before", async () => {
    let first!: (o: unknown) => void;
    vi.mocked(rpc).mockImplementationOnce(() => new Promise((resolve) => { first = resolve; }) as never).mockResolvedValue([obj("table")] as never);
    insert(seed());
    await vi.waitFor(() => expect(first).toBeDefined());
    insert(seed());
    await vi.waitFor(() => expect(m.newQueryTab).toHaveBeenCalledTimes(1));
    first([obj("table")]);
    await vi.waitFor(() => expect(useUi.getState().toasts).toHaveLength(1)); // the first one says why it did nothing
    expect(m.newQueryTab).toHaveBeenCalledTimes(1);
  });

  it("no template without them when they cannot be read", async () => {
    vi.mocked(rpc).mockRejectedValue(new Error("the store is locked"));
    insert(seed());
    await vi.waitFor(() => expect(useUi.getState().toasts.map((t) => t.text).join()).toContain("The columns of dbo.Orders could not be read: the store is locked"));
    expect(m.newQueryTab).not.toHaveBeenCalled();
    vi.mocked(rpc).mockReset().mockResolvedValue([] as never);
  });
});

describe("a dialect of commands (Phase D9: commandLines)", () => {
  it("the ER diagram is greyed with the reason on a database, a schema and a table; other engines have it", () => {
    useProfiles.setState({ profiles: [{ id: "p", name: "Srv", engine: "pg", environment: "dev" } as never] });
    useConnections.setState({ servers: { p: { profileId: "p", status: "connected", sessionId: "s", databases: [] } } } as never);
    const db = { ...base, t: "db" as const, key: "d:p:AppDb", profileId: "p", db: "AppDb", active: false, state: "ok" as const };
    const schema = { ...base, t: "schema" as const, key: "x", profileId: "p", db: "AppDb", schema: "public", count: 1 };
    const erd = () => [dbMenu(db as never), menuFor(schema as never), objectMenu(objRow(obj("table")))].map((menu) => find(menu as MenuEntry[], "View ER diagram").unavailable);
    expect(erd()).toEqual([undefined, undefined, undefined]);
    expect(labels(objectMenu(objRow(obj("table"))))).toContain("Remembered joins…");
    DIALECTS.pg.commandLines = true;
    try {
      expect(erd()).toEqual(Array(3).fill("PostgreSQL has no tables for an ER diagram"));
      expect(labels(objectMenu(objRow(obj("table"))))).not.toContain("Remembered joins…");
    } finally {
      DIALECTS.pg.commandLines = false;
    }
  });
});
