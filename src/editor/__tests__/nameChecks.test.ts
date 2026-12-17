import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { FakeEditor, FakeModel, fake } from "./fakeMonaco";
import { PG_IDX } from "../completion/__tests__/fixture";
import { useTabs } from "../../store/tabs";
import { useSettings } from "../../store/settings";
import { useConnections } from "../../store/connections";
import { useProfiles } from "../../store/profiles";
import { snapKey, useSnapshots } from "../../store/snapshots";
import { useNotebooks } from "../../notebook/store";
import type { CheckParams, Diagnostic, Dialect, SnapObject } from "../../ipc/contract";
import { buildSchemaIndex } from "../completion/schemaIndex";
import type { SchemaIndex } from "../completion/types";

const hooks = vi.hoisted(() => ({
  content: [] as Array<(key: string, model: unknown) => void>,
  created: [] as Array<(e: unknown) => void>,
  disposed: [] as Array<(key: string) => void>,
}));
const rpc = vi.hoisted(() => vi.fn());
vi.mock("../monaco", async () => ({ monaco: (await import("./fakeMonaco")).fake.monaco }));
vi.mock("../editors", () => ({
  tabIdOfModel: (m: { key?: string } | null) => m?.key,
  modelOwner: (k?: string) => k?.split("::")[0],
  onModelContent: (l: (key: string, model: unknown) => void) => { hooks.content.push(l); return () => {}; },
  onEditorCreated: (l: (e: unknown) => void) => { hooks.created.push(l); return () => {}; },
  onModelDisposed: (l: (key: string) => void) => { hooks.disposed.push(l); return () => {}; },
}));
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => rpc(...a), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

const N = await import("../nameChecks");

/** The dialect and schema of the documents, where a test is about more than PostgreSQL's. */
let other: { dialect: Dialect; schema: SchemaIndex } | undefined;
type Model = FakeModel & { key: string };
let seq = 0;
let editor: FakeEditor;

function doc(text: string, key = `n${++seq}`, profileId = "p2"): Model {
  const model = new FakeModel(text, "pgsql", { toString: () => `u://${key}` }) as Model;
  model.key = key;
  const tabId = key.split("::")[0];
  useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId, database: "shop", sessionId: "s1" } as never } });
  return model;
}

/** A warning on the first place `word` stands at, with a fix that writes `to` there. */
function mark(text: string, word: string, o: Partial<Diagnostic> & { to?: string } = {}): Diagnostic {
  const { to, ...rest } = o;
  const at = text.indexOf(word);
  const before = text.slice(0, at).split("\n");
  const line = before.length, column = before[before.length - 1].length + 1;
  return {
    line, column, endLine: line, endColumn: column + word.length, message: `no ${word}`, severity: "warning", code: "unknown-column",
    ...(to ? { fixes: [{ title: `Change to ${to}`, edits: [{ offset: at, length: word.length, text: to }] }] } : {}), ...rest,
  } as Diagnostic;
}

const answer = (f: (p: CheckParams) => Diagnostic[], ready = true) =>
  rpc.mockImplementation(async (_: string, p: CheckParams) => ({ ready, diagnostics: f(p), from: p.from ?? 0, to: p.to ?? p.text.length }));
const asked = () => rpc.mock.calls.filter((c) => c[0] === "lang.check").map((c) => c[1] as CheckParams);
const markers = () => fake.monaco.editor.setModelMarkers.mock.calls.filter((c: any[]) => c[1] === N.OWNER);
const shown = (m: Model) => ((markers().filter((c: any[]) => c[0] === m).at(-1)?.[2] ?? []) as Array<{ message: string }>).map((x) => x.message);
const entry = (status = "fresh", version = 1, profileId = "p2") =>
  useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey(profileId, "shop")]: { key: snapKey(profileId, "shop"), profileId, database: "shop", status: status as never, index: PG_IDX, version } } });
const type = (m: Model, text: string) => { m.text = text; m.version++; hooks.content.forEach((l) => l(m.key, m)); };
const at = (m: Model, offset: number) => { editor.position = m.getPositionAt(offset); editor.cursorPositionCbs.forEach((c) => c({ position: editor.position })); };
const wait = (ms: number) => vi.advanceTimersByTimeAsync(ms);

beforeAll(() => {
  N.installNameChecks(["pgsql"], (model) => {
    const tabId = (model as unknown as Model).key.split("::")[0];
    const tab = useTabs.getState().tabs[tabId];
    const snap = useSnapshots.getState().entries[snapKey(tab?.profileId ?? "", tab?.database ?? "")];
    return tab ? { tabId, dialect: "pg", profileId: tab.profileId, database: tab.database, schema: snap?.index ?? null, ...other } as never : null;
  }, () => ({}));
  fake.created.length = 0;
  editor = fake.monaco.editor.create(null, {}) as unknown as FakeEditor;
  hooks.created.forEach((l) => l(editor));
});
beforeEach(() => {
  vi.useFakeTimers();
  other = undefined;
  editor.setModel(null); // first: what follows asks again for the model shown
  rpc.mockReset();
  answer(() => []);
  useSettings.setState({ checkNames: true });
  useConnections.setState({ disconnected: {} });
  useProfiles.setState({ profiles: [{ id: "p2", engine: "pg" } as never, { id: "p3", engine: "pg" } as never] });
  entry();
  editor.position = { lineNumber: 1, column: 1 };
  fake.monaco.editor.setModelMarkers.mockClear();
});
afterEach(() => vi.useRealTimers());

const CURSOR_WAIT = N.CURSOR_PAUSE_MS + N.CHECK_DELAY_MS;

describe("lang.check in the editor", () => {
  it("asks once, 300 ms after the last change, with the tab's connection, session and cursor", async () => {
    const m = doc("select totl from orders");
    answer((p) => [mark(p.text, "totl", { to: "total" })]);
    editor.setModel(m as never);
    await wait(299);
    expect(asked()).toEqual([]);
    type(m, "select totl from orders o");
    await wait(299);
    expect(asked()).toEqual([]);
    await wait(2);
    expect(asked()).toEqual([{ docId: m.key, text: "select totl from orders o", dialect: "pg", profileId: "p2", database: "shop", sessionId: "s1", offset: 0 }]);
    expect(shown(m)).toEqual(["no totl"]);
    expect(markers()[0][2][0]).toMatchObject({ severity: 4, source: "Querithm", code: "unknown-column", startColumn: 8, endColumn: 12 });
  });

  it("asks nothing for a text and schema already checked; a new schema version asks again", async () => {
    const [a, b] = [doc("select 1"), doc("select 2")];
    answer(() => []);
    editor.setModel(a as never);
    await wait(310);
    editor.setModel(b as never);
    await wait(310);
    expect(asked()).toHaveLength(2);
    for (const m of [a, b, a]) { editor.setModel(m as never); await wait(310); }
    expect(asked()).toHaveLength(2);
    entry("fresh", 2);
    await wait(310);
    expect(asked()).toHaveLength(3); // the one shown
  });

  it("a mark in the statement at the cursor waits for a pause, and the word just typed for the cursor to leave it", async () => {
    const m = doc("");
    editor.setModel(m as never);
    await wait(310);
    const text = "select totl from orders; select x from orders";
    answer((p) => [mark(p.text, "totl"), mark(p.text, "x", { atCursor: true })]);
    type(m, text);
    at(m, text.indexOf("x") + 1);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
    await wait(1500);
    expect(shown(m)).toEqual(["no totl"]); // the cursor still stands behind the x
    at(m, text.length);
    expect(shown(m)).toEqual(["no totl", "no x"]);
    at(m, text.indexOf("x") + 1); // coming back to it to fix it does not hide it
    expect(shown(m)).toEqual(["no totl", "no x"]);
    // Elsewhere in the statement the pause alone is enough.
    type(m, text + " ");
    at(m, text.length + 1);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
    await wait(1300);
    expect(shown(m)).toEqual(["no totl", "no x"]);
  });

  it("the end of the pause draws nothing over a text that has changed since", async () => {
    // Regression (review 2026-12-16): lines pasted above just before the pause ended put the marks on other statements' lines.
    const m = doc("");
    editor.setModel(m as never);
    await wait(310);
    const text = "select x from orders;\nselect totl from orders;";
    answer((p) => [mark(p.text, "x", { atCursor: true }), mark(p.text, "totl")]);
    type(m, text);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
    await wait(1050);
    const drawn = markers().length;
    type(m, `\n\n\n${text}`);
    await wait(200);
    expect(markers().length).toBe(drawn);
    await wait(CURSOR_WAIT);
    expect(shown(m)).toEqual(["no x", "no totl"]);
  });

  it("an answer for an older text is dropped, and a failed one leaves no mark of it", async () => {
    const m = doc("select totl from orders");
    rpc.mockImplementation(async (_: string, p: CheckParams) => { m.version++; return { ready: true, diagnostics: [mark(p.text, "totl")], from: 0, to: 9 }; });
    editor.setModel(m as never);
    await wait(310);
    expect(markers()).toEqual([]);
    answer((p) => [mark(p.text, "totl")]);
    type(m, m.text);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
    rpc.mockRejectedValue(new Error("cancelled"));
    const before = markers().length;
    type(m, m.text + " ");
    await wait(310);
    // Nothing is known of this text: the marks would be another one's.
    expect(shown(m)).toEqual([]);
    // Asked about again a few times, as the sidecar keeps what it had found; then only a change asks.
    await wait(5_000);
    expect(asked().filter((p) => p.text === m.text).length).toBe(1 + N.MAX_RETRIES);
    // Asked about the same text again (the schema's entry changed): what it said stays.
    answer((p) => [mark(p.text, "totl")]);
    type(m, m.text + " ");
    await wait(310);
    rpc.mockRejectedValue(new Error("cancelled"));
    entry("fresh", 7);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
    expect(markers().length).toBeGreaterThan(before);
  });

  it("marks go at once when the database changes, the connection goes or the setting is switched off", async () => {
    const m = doc("select totl from orders");
    answer((p) => [mark(p.text, "totl")]);
    const again = async () => { await wait(310); expect(shown(m)).toEqual(["no totl"]); };
    editor.setModel(m as never);
    await again();
    entry("fresh", 1, "p3");
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [m.key]: { ...useTabs.getState().tabs[m.key], profileId: "p3" } } });
    expect(shown(m)).toEqual([]);
    await again();
    useSettings.setState({ checkNames: false });
    expect(shown(m)).toEqual([]);
    rpc.mockClear();
    type(m, m.text + " ");
    await wait(2000);
    expect(rpc).not.toHaveBeenCalled();
    useSettings.setState({ checkNames: true });
    await again();
  });

  it("while the schema is read again its marks stay; text typed meanwhile has none until it is there", async () => {
    const m = doc("select totl from orders");
    answer((p) => [mark(p.text, "totl")]);
    editor.setModel(m as never);
    await wait(310);
    answer(() => [], false);
    entry("refreshing", 1);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
    type(m, m.text + " ");
    await wait(310);
    expect(shown(m)).toEqual([]);
    answer((p) => [mark(p.text, "totl")]);
    entry("fresh", 2);
    await wait(310);
    expect(shown(m)).toEqual(["no totl"]);
  });

  it("no request without a schema, in a read-only definition, or for a script over the limit", async () => {
    answer(() => []);
    const readOnly = doc("select 1");
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [readOnly.key]: { ...useTabs.getState().tabs[readOnly.key], readOnly: true } } });
    const none = doc("select 1", undefined, "p-without-schema");
    const huge = doc("x".repeat(N.MAX_TEXT + 1));
    for (const m of [readOnly, none, huge]) { editor.setModel(m as never); await wait(310); }
    expect(asked()).toEqual([]);
  });

  it("a long script is asked about around the text in view, again only when that leaves the part checked", async () => {
    const line = "select totl from orders;\n";
    const m = doc(line.repeat(20_000));
    let top = 1;
    Object.assign(editor, { getVisibleRanges: () => [{ getStartPosition: () => ({ lineNumber: top, column: 1 }), getEndPosition: () => ({ lineNumber: top + 40, column: 1 }) }] });
    rpc.mockImplementation(async (_: string, p: CheckParams) => ({ ready: true, diagnostics: [], from: Math.max(0, p.from! - 100_000), to: p.to! + 100_000 }));
    editor.setModel(m as never);
    await wait(310);
    expect(asked().at(-1)).toMatchObject({ from: 0, to: 40 * line.length });
    top = 100;
    editor.setModel(m as never);
    await wait(310);
    expect(asked()).toHaveLength(1);
    top = 15_000;
    editor.setModel(m as never);
    await wait(310);
    expect(asked()).toHaveLength(2);
    expect(asked()[1].from).toBe(14_999 * line.length);
    Object.assign(editor, { getVisibleRanges: undefined });
  });

  it("a notebook cell is checked after the SQL cells above it, and marked in its own lines", async () => {
    const cells = [
      { id: "a", kind: "sql", source: "create table fresh (a int)", status: "idle" }, { id: "t", kind: "markdown", source: "# text", status: "idle" },
      { id: "b", kind: "sql", source: "select a, totl from fresh", status: "idle" }, { id: "c", kind: "sql", source: "select below", status: "idle" },
    ];
    useNotebooks.setState({ docs: { nb: { cells, saveOutputs: false, notices: [], queue: [], counter: 0 } as never } });
    const m = doc("select a, totl from fresh", "nb::b");
    const above = "create table fresh (a int)\n;\n";
    answer((p) => [mark(p.text, "fresh"), mark(p.text, "totl", { to: "total" })]);
    editor.setModel(m as never);
    await wait(310);
    expect(asked()[0]).toMatchObject({ docId: "nb::b", text: above + m.text, from: above.length, to: above.length + m.text.length, offset: above.length });
    expect(shown(m)).toEqual(["no totl"]); // what stands in the cell above is not this cell's
    expect(markers().at(-1)![2][0]).toMatchObject({ startLineNumber: 1, startColumn: 11 });
    const [fix] = N.quickFixes(m as never, new fake.monaco.Range(1, 11, 1, 11) as never);
    expect(fix.edit!.edits[0]).toMatchObject({ textEdit: { text: "total", range: { startLineNumber: 1, startColumn: 11, endColumn: 15 } } });
  });

  it("a closed tab leaves nothing behind", async () => {
    const m = doc("select totl from orders");
    answer(() => []);
    editor.setModel(m as never);
    await wait(310);
    const held = N.checksHeld();
    type(m, "select 2");
    hooks.disposed.forEach((l) => l(m.key));
    expect(N.checksHeld()).toBe(held - 1);
    rpc.mockClear();
    await wait(2000);
    expect(rpc).not.toHaveBeenCalled();
  });
});

describe("quick fixes", () => {
  it("offers the fixes of the mark at the cursor for exactly the text checked, and none once it changed", async () => {
    const m = doc("select totl, x from orders");
    answer((p) => [mark(p.text, "totl", { to: "total" }), mark(p.text, "x", { to: "y" })]);
    editor.setModel(m as never);
    await wait(310);
    const provider = fake.providers.pgsql.codeAction;
    const range = (from: number, to = from) => { const [a, b] = [m.getPositionAt(from), m.getPositionAt(to)]; return new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column); };
    const titles = (r: unknown) => provider.provideCodeActions(m, r, { markers: markers().at(-1)![2] }).actions.map((a: { title: string }) => a.title);
    expect(titles(range(8))).toEqual(["Change to total"]);
    expect(titles(range(0, m.text.length))).toEqual(["Change to total", "Change to y"]);
    expect(titles(range(20))).toEqual([]);
    const [action] = provider.provideCodeActions(m, range(8), { markers: markers().at(-1)![2] }).actions;
    expect(action).toMatchObject({ kind: "quickfix", isPreferred: true, diagnostics: [{ message: "no totl" }] });
    // versionId: Monaco refuses the edit when the text changed while the menu was open.
    expect(action.edit.edits).toEqual([{ resource: m.uri, versionId: m.version, textEdit: { range: range(7, 11), text: "total" } }]);
    m.version++;
    expect(titles(range(8))).toEqual([]);
  });

  // Review 2026-12-16: the JOIN the sidecar wrote left `id` in two tables, and the engine refused the fixed text.
  describe("the JOIN of a table that is missing", () => {
    const schemas: Partial<Record<Dialect, string>> = { tsql: "dbo", pg: "public", cockroachDb: "public", mySql: "shop", oracle: "SHOP", sqlite: "main", duckDb: "main", clickHouse: "shop" };
    const dialects = Object.keys(schemas) as Dialect[];
    const use = (dialect: Dialect) => {
      const N2 = (n: string) => (dialect === "oracle" ? n.toUpperCase() : n);
      const table = (id: number, name: string, ...columns: string[]): SnapObject => ({
        id, schema: schemas[dialect]!, name: N2(name), kind: "table",
        columns: columns.map((c, i) => ({ name: N2(c), type: "int", nullable: false, identity: false, computed: false, pk: c === "id", ordinal: i + 1 })),
      });
      other = {
        dialect, schema: buildSchemaIndex({
          profileId: "p2", database: schemas[dialect]!, status: "fresh", objects: [table(1, "customers", "id", "name"), table(2, "orders", "id", "customer_id", "total"), table(3, "items", "order_id", "qty")],
          fks: [{ name: "fk_c", parent: 2, referenced: 1, columns: [{ parent: N2("customer_id"), referenced: N2("id") }] }, { name: "fk_o", parent: 3, referenced: 2, columns: [{ parent: N2("order_id"), referenced: N2("id") }] }],
        }, dialect, [], schemas[dialect]),
      };
    };
    /** The text after the first fix of the mark on `word`; undefined without one. */
    const fixed = async (dialect: Dialect, text: string, word: string, autoAlias = false) => {
      use(dialect);
      useSettings.setState({ autoAlias });
      const m = doc(text);
      answer((p) => [mark(p.text, word, { code: "missing-join" })]);
      editor.setModel(m as never);
      await wait(310);
      const at = m.getPositionAt(text.indexOf(word));
      const [action] = N.quickFixes(m as never, new fake.monaco.Range(at.lineNumber, at.column, at.lineNumber, at.column) as never);
      if (!action) return undefined;
      expect(action.title).toMatch(/^Add (LEFT (ANY )?)?JOIN /);
      const edits = (action.edit!.edits as Array<{ textEdit: { range: { startLineNumber: number; startColumn: number; endLineNumber: number; endColumn: number }; text: string } }>)
        .map((e) => ({ from: m.getOffsetAt({ lineNumber: e.textEdit.range.startLineNumber, column: e.textEdit.range.startColumn }), to: m.getOffsetAt({ lineNumber: e.textEdit.range.endLineNumber, column: e.textEdit.range.endColumn }), text: e.textEdit.text }));
      let out = text;
      for (const e of edits.sort((a, b) => b.from - a.from)) out = out.slice(0, e.from) + e.text + out.slice(e.to);
      return out.toLowerCase();
    };

    it.each(dialects)("%s: the query's own names get their table", async (dialect) => {
      const out = await fixed(dialect, "SELECT id, name FROM orders WHERE id > 1", "name");
      expect(out).toMatch(/^select orders\.id, customers\.name from orders (left (any )?)?join customers on orders\.customer_id = customers\.id where orders\.id > 1$/);
    });

    it.each(dialects)("%s: a name with its table gets the table that name says", async (dialect) => {
      const out = await fixed(dialect, "SELECT o.id, customers.name FROM orders o", "customers");
      expect(out).toMatch(/^select o\.id, customers\.name from orders o (left (any )?)?join customers on o\.customer_id = customers\.id$/);
    });

    it.each(dialects)("%s: nothing where the names cannot all be told apart, or the join would change the count", async (dialect) => {
      // A subquery's own id, a query the reader does not know, a count, a place outside the select list.
      expect(await fixed(dialect, "SELECT id, name, (SELECT max(id) FROM items) FROM orders", "name")).toBeUndefined();
      expect(await fixed(dialect, "SELECT total FROM orders WHERE name = 'x'", "name")).toBeUndefined();
      expect(await fixed(dialect, "SELECT count(*), qty FROM orders", "qty")).toBeUndefined();
      expect(await fixed(dialect, "SELECT total FROM orders ORDER BY name", "name")).toBeUndefined();
    });
  });
});
