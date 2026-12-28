import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { readFileSync } from "node:fs";
import { FakeEditor, FakeModel, fake } from "./fakeMonaco";
import { IDX, PG_IDX, PG_SNAPSHOT, SNAPSHOT } from "../completion/__tests__/fixture";
import { useTabs } from "../../store/tabs";
import { useProfiles } from "../../store/profiles";
import { useSettings } from "../../store/settings";
import { useConnections } from "../../store/connections";
import { snapKey, useSnapshots } from "../../store/snapshots";
import { declaredJoinsOf, useUserJoins } from "../../store/userJoins";
import { useSnippets } from "../../snippets/snippetStore";
import { buildSchemaIndex } from "../completion/schemaIndex";
import { dialectOf, DIALECTS, DIALECT_LIST, ENGINE_LIST } from "../../engines";
import { clearTokenCache, getStream, tokenCacheSize } from "../completion/lexer";
import { scan } from "../completion/scanner";
import { expressionStartsAt } from "../completion/expressionStart";
import type { ListRow } from "../completion/list";

/** An index of a snapshot without objects (a first read still running, a failed one). */
const buildIndex = () => buildSchemaIndex({ profileId: "p1", database: "SalesDB", status: "fresh", objects: [], fks: [] }, "tsql", []);

const hooks = vi.hoisted(() => ({
  content: [] as Array<(tabId: string, model: unknown) => void>,
  created: [] as Array<(e: unknown) => void>,
  disposed: [] as Array<(key: string) => void>,
}));
const rpc = vi.hoisted(() => vi.fn());
const toast = vi.hoisted(() => vi.fn());

vi.mock("../monaco", async () => ({ monaco: (await import("./fakeMonaco")).fake.monaco }));
vi.mock("../editors", () => ({
  tabIdOfModel: (m: { tabId?: string } | null) => m?.tabId,
  // No real editor here: a test hands setTableColumns an object carrying the host (the layout itself: smoke-ui.mjs).
  overflowHostOf: (e?: { overflowHost?: HTMLElement }) => e?.overflowHost,
  // Notebook cells (Phase C3): "nb:<cell>" belongs to the notebook tab "nb".
  modelOwner: (k?: string) => (k?.startsWith("nb:") ? "nb" : k),
  onModelContent: (l: (tabId: string, model: unknown) => void) => { hooks.content.push(l); return () => {}; },
  onEditorCreated: (l: (e: unknown) => void) => { hooks.created.push(l); return () => {}; },
  onModelDisposed: (l: (key: string) => void) => { hooks.disposed.push(l); return () => {}; },
}));
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => rpc(...a), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));
vi.mock("../../store/ui", () => ({ toast }));
// Usage history (store.db through lang.usage.*) has its own tests (usage.test.ts); here it is this session's counts.
const usageCounts = new Map<string, number>();
vi.mock("../usage", () => ({
  usageScores: () => usageCounts,
  recordUsage: (item: string) => usageCounts.set(item.toLowerCase(), (usageCounts.get(item.toLowerCase()) ?? 0) + 1),
  flushUsage: async () => {},
}));
// Row counts load in the background through meta.rowCounts (rowCounts.test.ts); none here.
vi.mock("../rowCounts", () => ({ rowCountsFor: () => undefined, onRowCounts: () => () => {} }));

const P = await import("../providers");

type Engine = "tsql" | "pg" | "mySql" | "cql" | "oracle" | "clickHouse" | "sqlite" | "duckDb" | "cockroachDb";
const CONF: Record<Engine, { lang: string; idx: typeof IDX; profile: string; db: string }> = {
  tsql: { lang: "tsql", idx: IDX, profile: "p1", db: "SalesDB" },
  pg: { lang: "pgsql", idx: PG_IDX, profile: "p2", db: "shop" },
  // Only for what the language alone decides (Format).
  mySql: { lang: "mysql", idx: PG_IDX, profile: "p2", db: "shop" },
  cql: { lang: "cql", idx: PG_IDX, profile: "p2", db: "shop" },
  oracle: { lang: "oracle", idx: PG_IDX, profile: "p2", db: "shop" },
  clickHouse: { lang: "clickhouse", idx: PG_IDX, profile: "p2", db: "shop" },
  sqlite: { lang: "sqlite", idx: PG_IDX, profile: "p2", db: "shop" },
  duckDb: { lang: "duckdb", idx: PG_IDX, profile: "p2", db: "shop" },
  cockroachDb: { lang: "cockroachdb", idx: PG_IDX, profile: "p2", db: "shop" },
};
let seq = 0;
function doc(engine: Engine, text: string, tabId = `pt${++seq}`) {
  const c = CONF[engine];
  const model = new FakeModel(text, c.lang, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
  model.tabId = tabId;
  useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: c.profile, database: c.db } as never } });
  useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey(c.profile, c.db)]: { key: snapKey(c.profile, c.db), profileId: c.profile, database: c.db, status: "fresh", index: c.idx, version: 1 } } });
  return model;
}
const pos = (model: FakeModel, off: number) => model.getPositionAt(off);
/** A MySQL tab (D4): its own profile and a small snapshot. */
function mysqlDoc(text: string, tabId = `my${++seq}`) {
  const lang = DIALECTS.mySql.language;
  const model = new FakeModel(text, lang, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
  model.tabId = tabId;
  useProfiles.setState({ profiles: [...useProfiles.getState().profiles.filter((p: any) => p.id !== "my"), { id: "my", engine: "mySql", environment: "dev" } as never] });
  useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "my", database: "shop" } as never } });
  const idx = buildSchemaIndex({ profileId: "my", database: "shop", status: "fresh", fks: [], objects: [
    { id: 1, schema: "shop", name: "Customers", kind: "table", columns: [
      { name: "CustomerId", type: "int", nullable: false, identity: false, computed: false, pk: true, ordinal: 1 },
      { name: "Status", type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 2 },
    ] }] }, "mySql", ["shop"]);
  useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("my", "shop")]: { key: snapKey("my", "shop"), profileId: "my", database: "shop", status: "fresh", index: idx, version: 1 } } });
  return model;
}

beforeAll(() => P.installProviders());
beforeEach(() => {
  P.cancelTier2(); // a real 120 ms timer left by an earlier test would call rpc inside a later one
  rpc.mockReset();
  toast.mockClear();
  useConnections.setState({ disconnected: {} });
  useSnippets.setState({ loaded: true, snippets: [], error: undefined });
  // Names checked while typing (lang.check) have their own tests: nameChecks.test.ts.
  useSettings.setState({ checkNames: false, tier2: true, keywordCase: "upper", keywordCaseOnType: true, autoAlias: true, indentSize: 4, leadingCommas: false, newlineBeforeJoin: true });
});
afterEach(() => vi.useRealTimers());

const completion = (lang: string) => fake.providers[lang].completion;

describe("docContext", () => {
  it("returns null for a model that belongs to no tab", () => {
    expect(P.docContext(new FakeModel("x", "tsql", { toString: () => "u" }) as never)).toBeNull();
  });
  it("picks the dialect from the language or the profile engine", () => {
    const m = doc("tsql", "select 1") as FakeModel & { tabId: string };
    expect(P.docContext(m as never)!.dialect).toBe("tsql");
    m.lang = "pgsql";
    expect(P.docContext(m as never)!.dialect).toBe("pg");
    m.lang = "tsql";
    useProfiles.setState({ profiles: [{ id: "p1", engine: "pg" } as never] });
    expect(P.docContext(m as never)!.dialect).toBe("pg");
    useProfiles.setState({ profiles: [] });
  });
});

describe("session-owned engines (SQLite, Phase D0d)", () => {
  it("tier 2 names the tab's session, so the sidecar completes from that session's own view", async () => {
    vi.useFakeTimers();
    useProfiles.setState({ profiles: [{ id: "lite", name: "App", engine: "sqlite", location: "file", file: { grantId: "g" }, environment: "dev" } as never] });
    const text = "select * from Ord";
    const model = new FakeModel(text, "tsql", { toString: () => "u://lite1" }) as FakeModel & { tabId: string };
    model.tabId = "lite1";
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, lite1: { id: "lite1", title: "q", profileId: "lite", database: "main", sessionId: "s7" } as never } });
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("lite", "main", "s7")]: { key: snapKey("lite", "main", "s7"), profileId: "lite", database: "main", sessionId: "s7", status: "fresh", index: IDX, version: 1 } } });
    rpc.mockResolvedValue([]);
    completion("tsql").provideCompletionItems(model, pos(model, text.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.objectContaining({ dialect: "sqlite", profileId: "lite", database: "main", sessionId: "s7" }));
    useProfiles.setState({ profiles: [] });
  });
});

describe("Oracle tier 2 (D4 S09)", () => {
  it("names the login's schema, so the sidecar resolves unqualified names there; other engines send none", async () => {
    vi.useFakeTimers();
    useProfiles.setState({ profiles: [{ id: "ora", name: "Ora", engine: "oracle", username: "querithm_app", environment: "dev" } as never, { id: "p2", engine: "pg", username: "postgres" } as never] });
    expect(P.schemaParam("ora")).toEqual({ schema: "QUERITHM_APP" });
    expect(P.schemaParam("p2")).toEqual({});
    expect(P.schemaParam(null)).toEqual({});
    const text = "select * from emp";
    const model = new FakeModel(text, "oracle", { toString: () => "u://ora1" }) as FakeModel & { tabId: string };
    model.tabId = "ora1";
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, ora1: { id: "ora1", title: "q", profileId: "ora", database: "FREEPDB1", sessionId: "s9" } as never } });
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("ora", "FREEPDB1")]: { key: snapKey("ora", "FREEPDB1"), profileId: "ora", database: "FREEPDB1", status: "fresh", index: IDX, version: 1 } } });
    rpc.mockResolvedValue([]);
    completion("oracle").provideCompletionItems(model, pos(model, text.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.objectContaining({ dialect: "oracle", profileId: "ora", schema: "QUERITHM_APP" }));
    useProfiles.setState({ profiles: [] });
  });
});

describe("document lifetime (M12)", () => {
  it("a disposed model (a closed tab, a deleted notebook cell) is forgotten by the sidecar under its docId", async () => {
    rpc.mockResolvedValue(undefined);
    expect(hooks.disposed).toHaveLength(2); // the name checks forget theirs first (nameChecks.ts)
    hooks.disposed.at(-1)!("tab42");
    hooks.disposed.at(-1)!("nb:cell7");
    expect(rpc).toHaveBeenCalledWith("lang.forget", { docId: "tab42" });
    expect(rpc).toHaveBeenCalledWith("lang.forget", { docId: "nb:cell7" });
  });
  it("a closed tab's token stream goes with it, though its quick-diff baseline (plain text, as long as the tab's) is still there", () => {
    rpc.mockResolvedValue(undefined);
    clearTokenCache();
    const text = "select 1 from closed_tab";
    getStream(text, "tsql");
    getStream("select 2", "tsql");
    vi.mocked(fake.monaco.editor.getModels).mockReturnValueOnce([new FakeModel(text, "plaintext", { toString: () => "baseline" }), new FakeModel("select 2", "tsql", { toString: () => "open" })]);
    hooks.disposed.at(-1)!("tab44");
    expect(tokenCacheSize()).toBe(1);
  });
  it("a sidecar that is down does not make closing a tab fail", async () => {
    rpc.mockRejectedValue(new Error("sidecar unavailable"));
    expect(() => hooks.disposed.at(-1)!("tab43")).not.toThrow();
    await Promise.resolve();
  });
});

describe("registration", () => {
  it("registers completion, hover, folding, formatting, highlights, code actions, signature help and semantic tokens", () => {
    for (const lang of ["tsql", "pgsql"]) {
      expect(Object.keys(fake.providers[lang]).sort()).toEqual([
        "codeAction", "completion", "documentHighlight", "folding", "format", "hover", "rangeFormat", "semanticTokens", "signature",
      ]);
    }
    expect(completion("tsql").triggerCharacters).toContain(".");
  });
  it("registers the semantic tokens provider (App Themes §5.3) for every SQL language, gated off", () => {
    const langs = ["tsql", "pgsql", "sqlite", "mysql", "duckdb", "oracle"];
    for (const lang of langs) expect(fake.providers[lang]?.semanticTokens?.getLegend()).toEqual({ tokenTypes: ["identifier"], tokenModifiers: ["cte", "schema"] });
    const m = doc("tsql", "WITH r AS (SELECT 1 AS n) SELECT * FROM dbo.t, r");
    expect(fake.providers.tsql.semanticTokens.provideDocumentRangeSemanticTokens(m, m.getFullModelRange(), {})).toBeNull();
  });
  it("counts accepted completions through the noteUsage command", () => {
    expect(() => fake.commands["querithm.noteUsage"]({}, "Orders")).not.toThrow();
    P.noteUsage("ORDERS");
  });
});

describe("completion provider", () => {
  it("offers nothing for an unknown model, or inside a string", () => {
    expect(completion("tsql").provideCompletionItems(new FakeModel("x", "tsql", { toString: () => "z" }), { lineNumber: 1, column: 1 })).toEqual({ suggestions: [] });
    const m = doc("tsql", "select 'ab");
    expect(completion("tsql").provideCompletionItems(m, pos(m, 10))).toEqual({ suggestions: [] });
  });

  it("T-SQL: serves tier 1 immediately, then merges the sidecar's tier-2 refinement", async () => {
    vi.useFakeTimers();
    const text = "select * from dbo.Ord";
    const m = doc("tsql", text);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.suggestVisible = true;
    fake.created.push(editor);
    rpc.mockResolvedValue([{ label: "Orders", kind: "table", detail: "dbo.Orders (5 cols)", isSnippet: false }, { label: "OrdersExtra", kind: "view", isSnippet: false, documentation: "doc" }]);
    const first = completion("tsql").provideCompletionItems(m, pos(m, text.length));
    expect(first.incomplete).toBe(true);
    const labels = first.suggestions.map((s: any) => s.label.label);
    expect(labels).toContain("Orders");
    expect(rpc).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.objectContaining({ docId: m.tabId, dialect: "tsql", profileId: "p1", database: "SalesDB", offset: text.length }));
    // changed items while the popup is visible re-trigger suggest: in place, through the suggest model (L277: the action
    // is refused while a list shows)
    expect(editor.triggered).toEqual(["suggestModel:trigger"]);
    expect(editor.refused).toEqual([]);
    const second = completion("tsql").provideCompletionItems(m, pos(m, text.length));
    const orders = second.suggestions.find((s: any) => s.label.label === "Orders");
    // A table keeps tier 1's description (columns, rows; the schema is typed): the sidecar's wording says less (§9).
    expect(orders.detail).toBe("5 cols");
    expect(orders.label.description).toBe("5 cols");
    const extra = second.suggestions.find((s: any) => s.label.label === "OrdersExtra");
    expect(extra.documentation.value).toBe("doc");
    // Ranked like tier 1's items by how "Ord" matches it (audit M17): both are prefix matches, tier 1's table first.
    expect(extra.sortText > orders.sortText).toBe(true);
    expect(P.completionStats.tier2.length).toBeGreaterThan(0);
    expect(P.completionStats.tier1.length).toBeGreaterThan(0);
    expect(P.lastTier1Latency()).toBeGreaterThanOrEqual(0);
    fake.created.length = 0;
  });

  it("a tier-2 answer is not reused once the rest of the statement after the word changed (audit M15)", async () => {
    vi.useFakeTimers();
    const head = "select x.";
    const m1 = doc("tsql", head + " from dbo.Orders x", "m15");
    rpc.mockResolvedValue([{ label: "OnlyFromOrders", kind: "column", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m1, pos(m1, head.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
    // The same tab, the same text before the word, another table after it: asked again, never the old answer.
    const m2 = doc("tsql", head + " from dbo.Customers x", "m15");
    rpc.mockResolvedValue([{ label: "OnlyFromCustomers", kind: "column", isSnippet: false }]);
    const again = completion("tsql").provideCompletionItems(m2, pos(m2, head.length));
    expect(again.suggestions.some((s: any) => s.label.label === "OnlyFromOrders")).toBe(false);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(2);
  });

  it("inside a routine body tier 1 reads as a string, the rest of the body is part of the key too (M15, second review)", async () => {
    vi.useFakeTimers();
    const head = "DO LANGUAGE plpgsql $$ BEGIN PERFORM x.";
    const m1 = doc("pg", head + " FROM orders x; END $$", "m15b");
    rpc.mockResolvedValue([{ label: "only_from_orders", kind: "column", isSnippet: false }]);
    completion("pgsql").provideCompletionItems(m1, pos(m1, head.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
    const m2 = doc("pg", head + " FROM customers x; END $$", "m15b");
    rpc.mockResolvedValue([{ label: "only_from_customers", kind: "column", isSnippet: false }]);
    const again = completion("pgsql").provideCompletionItems(m2, pos(m2, head.length));
    expect(again.suggestions.some((s: any) => s.label === "only_from_orders" || s.label?.label === "only_from_orders")).toBe(false);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(2);
  });

  it("an item only tier 2 offers is ranked by how the word matches it, like tier 1's (audit M17)", async () => {
    vi.useFakeTimers();
    const text = "select * from Item";
    const m = doc("tsql", text);
    // Tier 1: OrderItems matches "Item" as a substring. Tier 2 alone: ItemArchive (a prefix match) and Unrelated (none).
    rpc.mockResolvedValue([
      { label: "ItemArchive", kind: "table", isSnippet: false },
      { label: "Unrelated", kind: "table", isSnippet: false },
    ]);
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    const r = completion("tsql").provideCompletionItems(m, pos(m, text.length));
    const t2 = r.suggestions.find((s: any) => s.label.label === "ItemArchive");
    const t1 = r.suggestions.find((s: any) => s.label.label === "OrderItems");
    expect(t2 && t1).toBeTruthy();
    expect(t2.filterText.startsWith("Item")).toBe(true);
    expect(t2.sortText < t1.sortText, `${t2.sortText} vs ${t1.sortText}`).toBe(true);
    // An item that does not match the word keeps Monaco's own filtering (no typed-prefix filter text).
    const other = r.suggestions.find((s: any) => s.label.label === "Unrelated");
    expect(other?.filterText?.startsWith("Item") ?? false).toBe(false);
  });

  it("T-SQL: tier-2 failures are swallowed and tier 1 still works", async () => {
    vi.useFakeTimers();
    const text = "select * from dbo.Cust";
    const m = doc("tsql", text);
    rpc.mockRejectedValue(new Error("sidecar down"));
    const r = completion("tsql").provideCompletionItems(m, pos(m, text.length));
    expect(r.suggestions.length).toBeGreaterThan(0);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
  });

  for (const engine of ["tsql", "pg"] as const) {
    const c = CONF[engine];
    const table = engine === "pg" ? "orders" : "Orders";
    const tablesIn = (r: { suggestions: any[] }) => r.suggestions.filter((s) => s.kind === fake.monaco.languages.CompletionItemKind.Struct).map((s) => s.label.label);

    it(`${engine}: tier 2 can only add to tier 1's tables — empty, conflicting or failing answers never remove one`, async () => {
      vi.useFakeTimers();
      const answers: unknown[] = [
        [],
        [{ label: table, kind: "keyword", isSnippet: false }], // same label, another kind
        [{ label: "zzz", kind: "column", isSnippet: false }],
        new Error("sidecar down"),
      ];
      for (const a of answers) {
        const text = "select * from ";
        const m = doc(engine, text);
        if (a instanceof Error) rpc.mockRejectedValueOnce(a); else rpc.mockResolvedValueOnce(a);
        expect(tablesIn(completion(c.lang).provideCompletionItems(m, pos(m, text.length)))).toContain(table);
        await vi.advanceTimersByTimeAsync(130);
        const after = completion(c.lang).provideCompletionItems(m, pos(m, text.length));
        expect(tablesIn(after), JSON.stringify(a)).toContain(table);
      }
    });
    it(`${engine}: a large document (thousands of lines) still offers tables at its end and in its middle`, () => {
      useSettings.setState({ tier2: false });
      const stmt = "SELECT o.a, CASE WHEN o.b = 'x; y' THEN 1 ELSE 0 END AS c -- FROM x\nFROM t1 o JOIN t2 p ON p.id = o.id\nWHERE EXISTS (SELECT 1 FROM t3 WHERE t3.id = o.id);\n";
      const body = stmt.repeat(1500);
      for (const text of [body + "SELECT * FROM ", body + "SELECT * FROM o", "SELECT * FROM o"]) {
        const m = doc(engine, text + (text.startsWith("SELECT * FROM o") ? "\n" + body : ""));
        expect(tablesIn(completion(c.lang).provideCompletionItems(m, pos(m, text.length))).length, text.slice(-20)).toBeGreaterThan(0);
      }
    });
    it(`${engine}: a disconnected server offers no tables and does not throw`, () => {
      const text = "select * from ";
      const m = doc(engine, text);
      useConnections.setState({ disconnected: { [c.profile]: true } });
      const r = completion(c.lang).provideCompletionItems(m, pos(m, text.length));
      expect(tablesIn(r)).toEqual([]);
      expect(rpc).not.toHaveBeenCalledWith("meta.snapshot", expect.anything());
    });
    it(`${engine}: a snippet whose prefix equals a table name sits beside the table, never replaces it`, () => {
      useSettings.setState({ tier2: false });
      useSnippets.setState({ loaded: true, error: undefined, snippets: [{ id: "s", prefix: table.toLowerCase(), title: "t", body: "x", dialect: null, tags: [], updatedAt: 0, builtIn: false }] });
      const text = `select * from ${table.slice(0, 3)}`;
      const m = doc(engine, text);
      const r = completion(c.lang).provideCompletionItems(m, pos(m, text.length));
      expect(tablesIn(r)).toContain(table);
    });

    it(`${engine}: a tab with no cached schema loads it on the completion request, and the next request has the tables`, async () => {
      const c = CONF[engine];
      useSettings.setState({ tier2: false });
      const text = "select * from ";
      const m = doc(engine, text);
      // The schema was never loaded (or its load failed and cached nothing).
      useSnapshots.setState({ entries: {} });
      rpc.mockImplementation(async (method: string) => (method === "meta.snapshot" ? (engine === "pg" ? PG_SNAPSHOT : SNAPSHOT) : []));
      const first = completion(c.lang).provideCompletionItems(m, pos(m, text.length));
      expect(first.incomplete).toBe(true);
      expect(rpc).toHaveBeenCalledWith("meta.snapshot", { profileId: c.profile, database: c.db });
      await vi.waitFor(() => expect(useSnapshots.getState().entries[snapKey(c.profile, c.db)]?.index).toBeDefined());
      const next = completion(c.lang).provideCompletionItems(m, pos(m, text.length));
      const kinds = next.suggestions.map((s: { kind: number }) => s.kind);
      expect(kinds).toContain(fake.monaco.languages.CompletionItemKind.Struct);
    });
  }

  it("does not ask the sidecar when tier 2 is turned off, for either dialect", async () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const m = doc("tsql", "select * from dbo.Ord");
    completion("tsql").provideCompletionItems(m, pos(m, 21));
    const pg = doc("pg", "select * from public.ord");
    const r = completion("pgsql").provideCompletionItems(pg, pos(pg, 24));
    expect(r.suggestions.map((s: any) => s.label.label)).toContain("orders");
    await vi.advanceTimersByTimeAsync(500);
    // Only this test's documents count: on a slow runner (macos-15-intel) an earlier test's tier-2 debounce, on real
    // timers, fired during this one (seen: lang.complete for another tab's "select * from ").
    const mine = new Set([m.tabId, pg.tabId]);
    expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete" && mine.has((c[1] as { docId?: string })?.docId ?? "")), JSON.stringify(rpc.mock.calls)).toEqual([]);
  });

  it("PostgreSQL: tier 1 answers first, then the sidecar's PL/pgSQL tier 2 merges in like T-SQL's", async () => {
    vi.useFakeTimers();
    const text = "CREATE FUNCTION f(p_id int) RETURNS int LANGUAGE plpgsql AS $$ DECLARE v_total numeric; BEGIN RETURN v_";
    const m = doc("pg", text);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.suggestVisible = true;
    fake.created.push(editor);
    rpc.mockResolvedValue([
      { label: "v_total", kind: "variable", detail: "numeric", isSnippet: false, sortText: "2v_total" },
      { label: "p_id", kind: "parameter", detail: "int", isSnippet: false, sortText: "1p_id" },
    ]);
    const first = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    expect(first.incomplete).toBe(true);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.objectContaining({ docId: m.tabId, dialect: "pg", profileId: "p2", database: "shop", offset: text.length }));
    expect(editor.triggered).toEqual(["suggestModel:trigger"]);
    const second = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    const v = second.suggestions.find((s: any) => s.label.label === "v_total");
    expect(v.detail).toBe("numeric");
    expect(second.suggestions.some((s: any) => s.label.label === "p_id" && s.detail === "int")).toBe(true);
    fake.created.length = 0;
  });

  it("PostgreSQL: a $$ body's list sets its own column widths, not the last list's (review 2026-12-21)", async () => {
    // Inside a string in the body (dynamic SQL) tier 1 has nothing, so tier 2 alone answers (dollarBodyCompletion).
    vi.useFakeTimers();
    const text = "DO $$ BEGIN EXECUTE 'SELECT customer_";
    const m = doc("pg", text);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.focus = true;
    editor.position = m.getPositionAt(text.length);
    const props = new Map<string, string>();
    (editor as unknown as { overflowHost: unknown }).overflowHost = { style: { setProperty: (k: string, v: string) => props.set(k, v), removeProperty: (k: string) => props.delete(k), getPropertyValue: (k: string) => props.get(k) ?? "" } };
    fake.created.push(editor);
    try {
      // A narrow list before (`o.id int`).
      P.setTableColumns(editor as never, [{ label: "o.id", labelDetail: "int", asTable: true, kind: "column", insertText: "o.id", usageKey: "o.id" }]);
      expect(props.get("--q-sug-name-w")).toBe("8ch");
      rpc.mockResolvedValue([{ label: "customer_email_address", kind: "column", detail: "character varying(200) NOT NULL · c: public.customers", isSnippet: false }]);
      completion("pgsql").provideCompletionItems(m, pos(m, text.length));
      await vi.advanceTimersByTimeAsync(130);
      const row = completion("pgsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((x: any) => x.label.label === "customer_email_address");
      expect(row.label).toEqual({ label: "customer_email_address", detail: "character varying(200)", description: "not null · c: public.customers" });
      expect(props.get("--q-sug-name-w")).toBe("23ch");
      expect(props.get("--q-sug-type-w")).toBe("22ch");
    } finally {
      fake.created.length = 0;
    }
  });

  it("PostgreSQL: in a DO $$ body tier 1 reads as a string, tier 2 still answers and opens the popup itself", async () => {
    // Regression (smoke run): tier 1 had nothing, so no popup opened, and tier 2 only refreshed an open popup.
    vi.useFakeTimers();
    const text = "DO $$ DECLARE v_smoke_total numeric; BEGIN v_smoke";
    const m = doc("pg", text);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.suggestVisible = false;
    editor.focus = true;
    editor.position = m.getPositionAt(text.length);
    fake.created.push(editor);
    rpc.mockResolvedValue([{ label: "v_smoke_total", kind: "variable", detail: "numeric", isSnippet: false }]);
    const first = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    expect(first).toEqual({ suggestions: [], incomplete: true });
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.objectContaining({ dialect: "pg", offset: text.length }));
    expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
    const second = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    const v = second.suggestions.find((s: any) => s.label.label === "v_smoke_total");
    expect(v.detail).toBe("numeric");
    // The replaced range is the word being typed (v_smoke), not the whole line.
    expect(v.range.replace ?? v.range).toMatchObject({ startColumn: text.length - "v_smoke".length + 1, endColumn: text.length + 1 });
    fake.created.length = 0;
  });

  it("PostgreSQL: in a routine body the replaced range covers a typed $ or an opening quote, so accepting does not duplicate it", async () => {
    // Regression: the range scanned [A-Za-z0-9_] only, so `$` + `$1` gave `$$1` and `r."Li` + `"LineNo"` gave `r.""LineNo"`.
    vi.useFakeTimers();
    for (const [text, label, typed] of [
      ["CREATE FUNCTION f(int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN RETURN $", "$1", "$"],
      ["CREATE FUNCTION f(int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN RETURN $1", "$1", "$1"],
      ['DO $$ DECLARE r record; BEGIN PERFORM r."Li', '"LineNo"', '"Li'],
      ["DO $$ DECLARE größe int; BEGIN gr\u00f6", "größe", "grö"],
      ["DO $fn$ BEGIN END $fn$; DO $body$", "x", ""],
    ] as const) {
      const m = doc("pg", text);
      rpc.mockResolvedValue([{ label, kind: "variable", isSnippet: false }]);
      completion("pgsql").provideCompletionItems(m, pos(m, text.length));
      await vi.advanceTimersByTimeAsync(130);
      const r = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
      const item = r.suggestions.find((x: any) => x.label.label === label || x.label === label);
      if (!item) { expect(label).toBe("x"); continue; } // right after an opening tag there is nothing to replace
      const range = item.range.replace ?? item.range;
      const replaced = text.slice(0, range.startColumn - 1) + item.insertText + text.slice(range.endColumn - 1);
      expect(replaced).toBe(text.slice(0, text.length - typed.length) + label);
    }
  });

  it("inDollarBody: only a dialect with dollar-quoted bodies has them (PostgreSQL), never T-SQL", () => {
    const text = "DO $$ SELECT 1 $$";
    expect(P.inDollarBody(text, 8, "pg")).toBe(true);
    expect(P.inDollarBody(text, 1, "pg")).toBe(false);
    expect(P.inDollarBody(text, 8, "tsql")).toBe(false);
  });

  it("dollarWordStart never reaches past the body's opening tag", () => {
    expect(P.dollarWordStart("DO $fn$", 7, 7)).toBe(7);
    expect(P.dollarWordStart("x $", 3)).toBe(2);
    expect(P.dollarWordStart('a."Q', 4)).toBe(2);
  });

  it("dollarWordStart: a quote inside a string literal is no opened name (accepting replaced the string's text)", () => {
    // Completion audit (low, tier 1): an odd count of `"` on the line, one of them inside '…', put the word's start in the string.
    for (const [text, word] of [
      [`DO $$ BEGIN RAISE NOTICE 'say "hi'; PERFORM v_x`, "v_x"],
      [`DO $$ BEGIN RAISE NOTICE 'a "b'; PERFORM r."Li`, '"Li'],
      [`DO $$ BEGIN x := 'it''s "q'; RETURN $1`, "$1"],
      [`DO $$ BEGIN -- a "quote\nRETURN v_t`, "v_t"],
    ] as const) {
      expect(P.dollarWordStart(text, text.length, 6), text).toBe(text.length - word.length);
    }
  });

  it("dollarWordStart: a line that begins inside a string or comment opened on an earlier line (second audit review)", () => {
    // Lexing from the line start read `second'; PERFORM v_x` as a string: the range was empty and accepting `v_xyz` gave
    // `PERFORM v_xv_xyz`.
    for (const [text, word] of [
      [`DO $$ BEGIN RAISE NOTICE 'first\nsecond'; PERFORM v_x`, "v_x"],
      [`DO $$ BEGIN /* a\n it's */ PERFORM v_x`, "v_x"],
      [`DO $$ BEGIN RAISE NOTICE 'a\nb "c'; PERFORM r."Li`, '"Li'],
      [`DO $$ BEGIN RAISE NOTICE 'x'; PERFORM v_x`, "v_x"],
    ] as const) {
      expect(P.dollarWordStart(text, text.length, 6), text).toBe(text.length - word.length);
    }
    // The word stops at the cursor; a string the cursor sits in is no word.
    expect(P.dollarWordStart("DO $$ BEGIN PERFORM v_xyz; END $$", 22, 5)).toBe(20);
    expect(P.dollarWordStart("DO $$ BEGIN x := 'ab\ncd ef' ; END $$", 24, 5)).toBe(24);
  });

  it("PostgreSQL: accepting an item in a routine body after a string with a quote in it replaces the word only", async () => {
    vi.useFakeTimers();
    const text = `DO $$ BEGIN RAISE NOTICE 'say "hi'; PERFORM v_x`;
    const m = doc("pg", text);
    rpc.mockResolvedValue([{ label: "v_xyz", kind: "variable", isSnippet: false }]);
    completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    const item = completion("pgsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((x: any) => (x.label.label ?? x.label) === "v_xyz");
    const range = item.range.replace ?? item.range;
    expect(text.slice(0, range.startColumn - 1) + item.insertText + text.slice(range.endColumn - 1)).toBe(text.slice(0, -3) + "v_xyz");
  });

  it("context-breadth slots are tier 1's alone: no tier-2 request, no library snippets (completion audit Phase 1 item 5)", async () => {
    vi.useFakeTimers();
    rpc.mockResolvedValue([{ label: "ABS", kind: "func", isSnippet: false }]);
    for (const [lang, dialect, text, want] of [
      ["tsql", "tsql", "SELECT DATEADD(", "month"],
      ["tsql", "tsql", "SELECT * FROM dbo.Orders WITH (", "NOLOCK"],
      ["tsql", "tsql", "SET ", "NOCOUNT"],
      ["pgsql", "pg", "SELECT date_trunc('mo", "month"],
    ] as const) {
      const m = doc(dialect, text);
      const out = completion(lang).provideCompletionItems(m, pos(m, text.length));
      const labels = out.suggestions.map((s: any) => (typeof s.label === "string" ? s.label : s.label.label));
      expect(labels, text).toContain(want);
      expect(out.suggestions.filter((s: any) => s.kind === fake.monaco.languages.CompletionItemKind.Snippet).map((s: any) => s.label), text).toEqual([]);
      expect(labels, text).not.toContain("ABS");
      await vi.advanceTimersByTimeAsync(130);
    }
    expect(rpc).not.toHaveBeenCalledWith("lang.complete", expect.anything());
    // After a statement that may be complete, a new line is the next statement's: the sidecar is asked (review round 2).
    const pr = doc("tsql", "CREATE PROCEDURE p AS\nBEGIN\n  SET NOCOUNT ON\n  SEL");
    completion("tsql").provideCompletionItems(pr, pos(pr, pr.getValue().length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.anything());
    rpc.mockClear();
    // `TRUNCATE TABLE |` is an object position the sidecar reads too: it adds the script's temp tables (review round 2).
    const tr = doc("tsql", "TRUNCATE TABLE ");
    completion("tsql").provideCompletionItems(tr, pos(tr, 15));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.anything());
    // Inside the string the replaced word is the typed part only: `'mo` → `'month`.
    const text = "SELECT date_trunc('mo";
    const m = doc("pg", text);
    const item = completion("pgsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => (s.label.label ?? s.label) === "month");
    const range = item.range.replace ?? item.range;
    expect(text.slice(0, range.startColumn - 1) + item.insertText + text.slice(range.endColumn - 1)).toBe("SELECT date_trunc('month");
    fake.created.length = 0;
  });

  it("PostgreSQL: inside a quoted string or a comment the sidecar is never asked and no popup is forced open", async () => {
    vi.useFakeTimers();
    const editor = new FakeEditor(null, {});
    editor.focus = true;
    fake.created.push(editor);
    rpc.mockResolvedValue([]);
    for (const text of ["SELECT 'v_smo", "SELECT 1; -- v_smo", "SELECT 1 /* v_smo", "SELECT $$abc$$ || 'v_smo"]) {
      const m = doc("pg", text);
      editor.model = m;
      expect(completion("pgsql").provideCompletionItems(m, pos(m, text.length)).suggestions).toEqual([]);
      await vi.advanceTimersByTimeAsync(130);
    }
    expect(rpc).not.toHaveBeenCalledWith("lang.complete", expect.anything());
    expect(editor.triggered).toEqual([]);
    // T-SQL strings never ask the sidecar.
    rpc.mockClear();
    const ms = doc("tsql", "SELECT 'abc");
    expect(completion("tsql").provideCompletionItems(ms, pos(ms, 11))).toEqual({ suggestions: [] });
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).not.toHaveBeenCalled();
    fake.created.length = 0;
  });

  it("PostgreSQL: a tier-2 refinement of a tier-1 column keeps one item with the sidecar's detail", async () => {
    vi.useFakeTimers();
    const text = "select o. from public.orders o";
    const m = doc("pg", text);
    rpc.mockResolvedValue([{ label: "total", kind: "column", detail: "numeric (tier 2)", isSnippet: false }]);
    const first = completion("pgsql").provideCompletionItems(m, pos(m, 9));
    const count = (r: any) => r.suggestions.filter((s: any) => s.label.label === "total").length;
    expect(count(first)).toBe(1);
    await vi.advanceTimersByTimeAsync(130);
    const second = completion("pgsql").provideCompletionItems(m, pos(m, 9));
    expect(count(second)).toBe(1);
    expect(second.suggestions.find((s: any) => s.label.label === "total").detail).toBe("numeric (tier 2)");
  });

  it("PostgreSQL: a failed tier-2 call leaves tier 1 answering", async () => {
    vi.useFakeTimers();
    const text = "select * from public.ord";
    const m = doc("pg", text);
    rpc.mockRejectedValue(new Error("sidecar down"));
    const r = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
    expect(completion("pgsql").provideCompletionItems(m, pos(m, text.length)).suggestions.map((s: any) => s.label.label)).toContain("orders");
    expect(r.suggestions.length).toBeGreaterThan(0);
  });

  it("keeps a tier-1 auto-aliased insert text when tier 2 refines it", async () => {
    vi.useFakeTimers();
    const text = "select * from Ord";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([{ label: "Orders", kind: "table", detail: "from sidecar", insertText: "dbo.Orders", isSnippet: false }]);
    const first = completion("tsql").provideCompletionItems(m, pos(m, text.length));
    const before = first.suggestions.find((s: any) => s.label.label === "Orders");
    await vi.advanceTimersByTimeAsync(130);
    const after = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => s.label.label === "Orders");
    expect(after.insertText).toBe(before.insertText);
    expect(after.detail).toBe(before.detail);
    expect(after.label).toEqual(before.label);
  });

  it("shows an object's name once, its schema leading the description, dbo included (Option A)", () => {
    vi.useFakeTimers(); // T-SQL schedules a tier-2 call
    rpc.mockResolvedValue([]);
    const text = "select * from Prod";
    const m = doc("tsql", text);
    const items = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions;
    const products = items.find((s: any) => s.kind === 2 && s.label.label === "Products");
    expect(products.label.description).toBe("sales · 3 cols");
    expect(products.insertText).toBe("sales.Products pro"); // what Enter inserts is unchanged
    const orders = completion("tsql").provideCompletionItems(doc("tsql", "select * from Ord"), { lineNumber: 1, column: 18 }).suggestions
      .find((s: any) => s.kind === 2 && s.label.label === "Orders");
    expect(orders.label.description).toBe("dbo · 5 cols");
    expect(items.some((s: any) => String(s.label.label).includes(".") && s.kind === 2)).toBe(false);
  });

  it("T-SQL: the sidecar's dbo.function and tier 1's are one item", async () => {
    vi.useFakeTimers();
    const text = "select fn_Ord";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([{ label: "dbo.fn_OrderTotal", kind: "func", detail: "returns money", insertText: "dbo.fn_OrderTotal(${1})", isSnippet: true }]);
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    const fns = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.filter((s: any) => /fn_OrderTotal$/.test(s.label.label));
    expect(fns).toHaveLength(1);
    expect(fns[0].label.label).toBe("fn_OrderTotal");
    expect(fns[0].label.description).toMatch(/^dbo · function/);
    expect(fns[0].insertText).toBe("dbo.fn_OrderTotal(${1:@OrderId})");
  });

  it("an object only tier 2 lists looks like tier 1's rows; anything else stays as tier 2 sent it", async () => {
    vi.useFakeTimers();
    const text = "select * from Ord";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([
      { label: "sales.Products", kind: "table", detail: "sales · 3 cols", isSnippet: false },
      { label: "[odd.name]", kind: "table", detail: "dbo", isSnippet: false },
      { label: "Orders", kind: "proc", detail: "dbo · procedure", isSnippet: false }, // a name of another kind
    ]);
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    const items = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions;
    const p = items.find((s: any) => s.label.label === "Products");
    expect(p.label.description).toBe("sales · 3 cols");
    expect(p.insertText).toBe("sales.Products");
    expect(p.filterText).toBe("sales.Products");
    expect(items.find((s: any) => s.label.label === "[odd.name]").label.description).toBe("dbo");
    expect(items.find((s: any) => s.kind === 5 && s.label.label === "Orders").label.description).toBe("dbo · procedure");
    // After a typed schema tier 2's bare names belong to it: never described as the default schema's object.
    const q = "select * from sales.Ord";
    const mq = doc("tsql", q);
    rpc.mockResolvedValue([{ label: "Orders", kind: "table", detail: "sales · 9 cols", isSnippet: false }]);
    completion("tsql").provideCompletionItems(mq, pos(mq, q.length));
    await vi.advanceTimersByTimeAsync(130);
    const o = completion("tsql").provideCompletionItems(mq, pos(mq, q.length)).suggestions.find((s: any) => s.label.label === "Orders");
    expect(o.label.description).toBe("sales · 9 cols");
  });

  it("a CTE keeps the sidecar's richer description (only schema objects keep tier 1's)", async () => {
    vi.useFakeTimers();
    const text = "with r as (select 1 as n) select * from r";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([{ label: "r", kind: "cte", detail: "CTE (n)", isSnippet: false }]);
    const first = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => s.label.label === "r");
    expect(first.label.description).toBe("CTE");
    await vi.advanceTimersByTimeAsync(130);
    const after = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => s.label.label === "r");
    expect(after.label.description).toBe("CTE (n)");
  });

  it("recases keyword completions per settings (upper, lower, and off while typing)", () => {
    vi.useFakeTimers(); // T-SQL schedules a tier-2 call; a real timer would fire inside a later test
    const m = doc("tsql", "sel");
    const find = () => completion("tsql").provideCompletionItems(m, pos(m, 3)).suggestions.find((s: any) => s.kind === 1 && String(s.label.label).toLowerCase() === "select");
    expect(find().insertText).toBe("SELECT");
    useSettings.setState({ keywordCase: "lower" });
    expect(find().insertText).toBe("select");
    useSettings.setState({ keywordCaseOnType: false });
    expect(find().insertText).toBe(find().label.label);
  });
});

describe("hover provider", () => {
  const hover = (lang: string) => fake.providers[lang].hover.provideHover;
  const md = (h: any) => h.contents.map((c: any) => c.value).join("\n");

  it("shows column type, nullability and key flags (T-SQL)", () => {
    const text = "select o.OrderId, o.Status from dbo.Orders o";
    const m = doc("tsql", text);
    const h = hover("tsql")(m, pos(m, text.indexOf("OrderId") + 2));
    expect(md(h)).toContain("**dbo.Orders.OrderId** · *column*");
    expect(md(h)).toContain("| **🔑 OrderId** | `bigint` | not null · identity |");
    const h2 = hover("tsql")(m, pos(m, text.indexOf("Status") + 2));
    expect(md(h2)).toContain("| Status | `nvarchar(20)` | *null* |");
  });

  it("shows column details for PostgreSQL", () => {
    const text = "select o.created_at from public.orders o";
    const m = doc("pg", text);
    expect(md(hover("pgsql")(m, pos(m, text.indexOf("created_at") + 2)))).toContain("| created\\_at | `timestamptz` | not null |");
  });

  it("lists a table's columns and a procedure's parameters", () => {
    let text = "select * from dbo.Customers";
    let m = doc("tsql", text);
    let h = md(hover("tsql")(m, pos(m, text.indexOf("Customers") + 2)));
    expect(h).toMatch(/\*\*dbo\.Customers\*\* · \*table · \d+ columns\*/);
    expect(h).toContain("| Column | Type | Nullability |");
    expect(h).toContain("| **🔑 CustomerId** | `int` | not null |");
    expect(h).toContain("| Email | `nvarchar(320)` | *null* |");
    const ot = "select * from dbo.Orders";
    const om = doc("tsql", ot);
    expect(md(hover("tsql")(om, pos(om, ot.indexOf("Orders") + 2)))).toContain("| **🔑 OrderId** | `bigint` | not null · identity |");
    text = "exec dbo.usp_GetCustomerOrders";
    m = doc("tsql", text);
    h = md(hover("tsql")(m, pos(m, text.indexOf("usp_") + 2)));
    expect(h).toContain("@MinTotal decimal(18,2) OUTPUT");
    expect(h).toContain("@StartDate datetime2 = default");
    text = "select dbo.fn_OrderTotal(1)";
    m = doc("tsql", text);
    expect(md(hover("tsql")(m, pos(m, text.indexOf("fn_") + 2)))).toContain("RETURNS decimal(18,2)");
    const pgText = "select public.order_total(1)";
    const pm = doc("pg", pgText);
    expect(md(hover("pgsql")(pm, pos(pm, pgText.indexOf("order_total") + 2)))).toContain("RETURNS numeric");
  });

  it("shows only a return type for a parameterless function and truncates long column lists", () => {
    const wide = { id: 900, schema: "dbo", name: "Wide", kind: "table", columns: Array.from({ length: 30 }, (_, i) => ({ name: `c${i}`, type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: i })) };
    const fn = { id: 901, schema: "dbo", name: "fn_Now", kind: "func", returnType: "datetime2", params: [] };
    const idx = { ...IDX, objects: [...IDX.objects, wide as never, fn as never], byName: new Map(IDX.byName), byQualified: new Map(IDX.byQualified) };
    idx.byName.set("wide", [wide as never]); idx.byQualified.set("dbo.wide", wide as never);
    idx.byName.set("fn_now", [fn as never]); idx.byQualified.set("dbo.fn_now", fn as never);
    const m = doc("tsql", "select * from dbo.Wide");
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "fresh", index: idx as never, version: 2 } } });
    expect(md(hover("tsql")(m, pos(m, 19)))).toContain("*…and 5 more columns*");
    expect(md(hover("tsql")(m, pos(m, 19)))).toContain("| c0 | `int` | *null* |");
    const t = "select dbo.fn_Now()";
    const m2 = doc("tsql", t);
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "fresh", index: idx as never, version: 3 } } });
    expect(md(hover("tsql")(m2, pos(m2, t.indexOf("fn_") + 2)))).toContain("returns `datetime2`");
  });

  it("keeps server-returned names inert: no link, image, HTML, code break-out or extra table cell (L10)", () => {
    const evil = "x](https://evil.example)![i](https://evil.example/i.png)<img src=x onerror=alert(1)>|cell`code";
    const obj = {
      id: 902, schema: "dbo", name: "Evil", kind: "table",
      columns: [{ name: evil, type: "int` | injected |", nullable: true, identity: false, computed: false, pk: false, ordinal: 0 }],
    };
    const fn = { id: 903, schema: "dbo", name: "fn_Evil", kind: "func", returnType: "int", params: [{ name: "@p", type: "int\n```\n[x](https://evil.example)", output: false, hasDefault: false, ordinal: 1 }] };
    const idx = { ...IDX, objects: [...IDX.objects, obj as never, fn as never], byName: new Map(IDX.byName), byQualified: new Map(IDX.byQualified) };
    idx.byName.set("evil", [obj as never]); idx.byQualified.set("dbo.evil", obj as never);
    idx.byName.set("fn_evil", [fn as never]); idx.byQualified.set("dbo.fn_evil", fn as never);
    const m = doc("tsql", "select * from dbo.Evil");
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "fresh", index: idx as never, version: 4 } } });
    const h = hover("tsql")(m, pos(m, 19));
    const text = md(h);
    expect(text).not.toMatch(/(^|[^\\])\]\(/); // no unescaped "](": no link or image
    expect(text).not.toMatch(/(^|[^\\])</); // no unescaped "<": no HTML
    const row = text.split("\n").find((l: string) => l.includes("cell"))!;
    expect(row.split(/(?<!\\)\|/).length).toBe(5); // | name | type | null | — three cells, nothing injected
    expect(h.contents.every((c: any) => c.isTrusted === false && c.supportHtml === false)).toBe(true);
    const t = "select dbo.fn_Evil(1)";
    const m2 = doc("tsql", t);
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "fresh", index: idx as never, version: 5 } } });
    const fence = md(hover("tsql")(m2, pos(m2, t.indexOf("fn_") + 2)));
    // The parameter's type stays on its line inside the code block: its backticks cannot close the fence.
    expect(fence).toMatch(/^````sql\n@p int ``` \[x\]\(https:\/\/evil\.example\)\nRETURNS int\n````$/m);
  });

  // OPEN-ITEMS 2026-12-08 (4): the column hover was tested on SQL Server and PostgreSQL only; each engine resolves the
  // alias and folds names its own way (Oracle upper case, ClickHouse exact).
  it.each(DIALECT_LIST)("%s: a column's hover shows its type, nullability and key, through the alias", (dialect) => {
    const alias = dialect !== "cql"; // CQL has none
    const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
    const tabId = `hov-${dialect}-${++seq}`;
    const N = (s: string) => (dialect === "oracle" ? s.toUpperCase() : s);
    useProfiles.setState({ profiles: [{ id: "hov", engine, environment: "dev" } as never] });
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "hov", database: "d" } as never } });
    const col = (name: string, type: string, pk: boolean, ordinal: number) => ({ name: N(name), type, nullable: !pk, identity: false, computed: false, pk, ordinal });
    const idx = buildSchemaIndex({ profileId: "hov", database: "d", status: "fresh", fks: [], objects: [
      { id: 1, schema: N("s"), name: N("orders"), kind: "table", columns: [col("order_no", "int", true, 1), col("note", "text", false, 2)] }] }, dialect, ["d"]);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("hov", "d")]: { key: snapKey("hov", "d"), profileId: "hov", database: "d", status: "fresh", index: idx, version: 1 } } });
    const text = alias ? "select o.order_no, o.note from s.orders o" : "select order_no, note from s.orders";
    const m = new FakeModel(text, DIALECTS[dialect].language, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
    m.tabId = tabId;
    try {
      const key = md(hover(DIALECTS[dialect].language)(m, pos(m, text.indexOf("order_no") + 2)));
      expect(key).toContain(`**${N("s")}.${N("orders")}.${N("order")}\\_${N("no")}** · *column*`);
      expect(key).toContain(`| **🔑 ${N("order")}\\_${N("no")}** | \`int\` | not null |`);
      const other = md(hover(DIALECTS[dialect].language)(m, pos(m, text.indexOf("note") + 2)));
      expect(other).toContain(`| ${N("note")} | \`text\` | *null* |`);
    } finally {
      useProfiles.setState({ profiles: [] });
    }
  });

  // Suggestion rows as a table: a column's type, an object's kind in label.detail (lined up after the name); its flags
  // and source, or its schema and size, in label.description; the whole text stays in `detail` (the details pane).
  it.each(DIALECT_LIST)("%s: a column's row shows its type, then its key or nulls and source; a table's its kind, then its size", (dialect) => {
    vi.useFakeTimers(); // some dialects schedule a tier-2 call
    rpc.mockResolvedValue([]);
    const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
    const tabId = `row-${dialect}-${++seq}`;
    const N = (s: string) => (dialect === "oracle" ? s.toUpperCase() : s);
    useProfiles.setState({ profiles: [{ id: "row", engine, environment: "dev" } as never] });
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "row", database: "d" } as never } });
    const col = (name: string, type: string, pk: boolean, nullable: boolean, ordinal: number, identity = false) => ({ name: N(name), type, nullable, identity, computed: false, pk, ordinal });
    const idx = buildSchemaIndex({ profileId: "row", database: "d", status: "fresh", fks: [], objects: [
      { id: 1, schema: N("s"), name: N("orders"), kind: "table", columns: [col("order_no", "bigint", true, false, 1, true), col("note", "varchar(30)", false, true, 2), col("total", "decimal(12,2)", false, false, 3)] },
      { id: 2, schema: N("s"), name: N("order_view"), kind: "view", columns: [col("order_no", "bigint", false, false, 1)] }] }, dialect, ["d"]);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("row", "d")]: { key: snapKey("row", "d"), profileId: "row", database: "d", status: "fresh", index: idx, version: 1 } } });
    const model = (text: string) => {
      const m = new FakeModel(text, DIALECTS[dialect].language, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
      m.tabId = tabId;
      return m;
    };
    try {
      const alias = dialect !== "cql"; // CQL has none
      const text = alias ? "select o. from s.orders o" : "select  from s.orders";
      const m = model(text);
      const rows = completion(DIALECTS[dialect].language).provideCompletionItems(m, pos(m, alias ? text.indexOf("o.") + 2 : 7)).suggestions;
      const row = (name: string) => rows.find((s: any) => s.label.label === N(name));
      const source = `${alias ? "o: " : ""}${N("s")}.${N("orders")}`;
      expect(row("order_no").label.detail, dialect).toBe("bigint");
      expect(row("order_no").label.description, dialect).toBe(`PK · identity · ${source}`); // a key says no `not null`
      expect(row("note").label.detail, dialect).toBe("varchar(30)");
      expect(row("note").label.description, dialect).toBe(`null · ${source}`);
      expect(row("total").label.description, dialect).toBe(`not null · ${source}`);
      expect(row("note").detail, dialect).toBe(`varchar(30) NULL · ${source}`); // the whole text, as before
      const t = "select * from s.ord";
      const mt = model(t);
      const objects = completion(DIALECTS[dialect].language).provideCompletionItems(mt, pos(mt, t.length)).suggestions;
      const orders = objects.find((s: any) => s.label.label === N("orders"));
      expect(orders.label.detail, dialect).toBe("table");
      expect(orders.label.description, dialect).toBe("3 cols");
      const view = objects.find((s: any) => s.label.label === N("order_view"));
      expect(view.label.detail, dialect).toBe("view");
      expect(view.label.description, dialect).toBe("1 col");
    } finally {
      useProfiles.setState({ profiles: [] });
    }
  });

  it.each(DIALECT_LIST)("%s: an invisible or right-to-left character of a name is written out in the list; what is found and inserted is the name itself (S16)", (dialect) => {
    vi.useFakeTimers();
    rpc.mockResolvedValue([]);
    const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
    const tabId = `inv-${dialect}-${++seq}`;
    const N = (s: string) => (dialect === "oracle" ? s.toUpperCase() : s);
    useProfiles.setState({ profiles: [{ id: "inv", engine, environment: "dev" } as never] });
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "inv", database: "d" } as never } });
    const col = (name: string, type: string, ordinal: number) => ({ name, type, nullable: true, identity: false, computed: false, pk: false, ordinal });
    const idx = buildSchemaIndex({ profileId: "inv", database: "d", status: "fresh", fks: [], objects: [
      { id: 1, schema: N("s"), name: N("orders"), kind: "table", columns: [col("no\u200bte", "te\u202ext", 1), col(N("total"), "int", 2)] },
      { id: 2, schema: N("s"), name: "or\u202eders", kind: "table", columns: [] }] }, dialect, ["d"]);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("inv", "d")]: { key: snapKey("inv", "d"), profileId: "inv", database: "d", status: "fresh", index: idx, version: 1 } } });
    const list = (text: string, at: number) => {
      const m = new FakeModel(text, DIALECTS[dialect].language, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
      m.tabId = tabId;
      return completion(DIALECTS[dialect].language).provideCompletionItems(m, pos(m, at)).suggestions as any[];
    };
    try {
      const alias = dialect !== "cql"; // CQL has none
      const text = alias ? "select o. from s.orders o" : "select  from s.orders";
      const columns = list(text, alias ? text.indexOf("o.") + 2 : 7);
      const tables = list("select * from s.", 16);
      for (const s of [...columns, ...tables]) expect(JSON.stringify([s.label, s.detail]), dialect).not.toMatch(/[\u200b\u202e]/);
      const note = columns.find((s) => s.label.label === "no\\u200bte");
      expect(note.label.detail, dialect).toBe("te\\u202ext");
      expect(note.insertText, dialect).toContain("no\u200bte");
      expect(note.filterText, dialect).toContain("no\u200bte");
      const table = tables.find((s) => s.label.label === "or\\u202eders");
      expect(table.insertText, dialect).toContain("or\u202eders");
      expect(table.filterText, dialect).toContain("or\u202eders");
      // A name with none is given to Monaco as before.
      expect(columns.find((s) => s.label.label === N("total")).filterText ?? N("total"), dialect).toBe(N("total"));
    } finally {
      useProfiles.setState({ profiles: [] });
    }
  });

  it("the list's name and type column widths go on the editor's overflow host, and an answer without cells takes them away", () => {
    // The host's style alone (this suite runs without a DOM).
    const props = new Map<string, string>();
    let writes = 0;
    const host = { style: { setProperty: (k: string, v: string) => { writes++; props.set(k, v); }, removeProperty: (k: string) => { writes++; props.delete(k); }, getPropertyValue: (k: string) => props.get(k) ?? "" } };
    const editor = { overflowHost: host } as never;
    const row = (label: string, labelDetail?: string): ListRow => ({ label, labelDetail, asTable: labelDetail ? true : undefined, kind: "column", insertText: label, usageKey: label });
    const { setTableColumns } = P;
    setTableColumns(editor, [row("o.customer_email", "varchar(200)"), row("o.id", "int")]);
    expect(host.style.getPropertyValue("--q-sug-name-w")).toBe("17ch");
    expect(host.style.getPropertyValue("--q-sug-type-w")).toBe("12ch");
    // The same widths again (the next key's answer): nothing is written, so nothing is restyled.
    const before = writes;
    setTableColumns(editor, [row("o.customer_email", "varchar(200)"), row("o.qty", "int")]);
    expect(writes).toBe(before);
    // A CTE's untyped columns: no cells, so no widths of the last list to cut their names.
    setTableColumns(editor, [row("r.customer_email"), row("r.n")]);
    expect(host.style.getPropertyValue("--q-sug-name-w")).toBe("");
    expect(host.style.getPropertyValue("--q-sug-type-w")).toBe("");
    setTableColumns(editor, [row("o.id", "int")]);
    expect(host.style.getPropertyValue("--q-sug-name-w")).toBe("8ch");
    setTableColumns(undefined, [row("o.id", "int")]); // an editor that is not a tab's: nothing to write on
  });

  it("with \"Show suggestions as a table\" off, a row shows its whole text at the right, as before", () => {
    vi.useFakeTimers();
    rpc.mockResolvedValue([]);
    useSettings.setState({ suggestTable: false });
    try {
      const text = "select * from Prod";
      const m = doc("tsql", text);
      const products = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => s.kind === 2 && s.label.label === "Products");
      expect(products.label).toEqual({ label: "Products", description: "sales · 3 cols" });
      expect(products.detail).toBe("sales · 3 cols");
      const c = "select o. from dbo.Orders o";
      const mc = doc("tsql", c);
      const col = completion("tsql").provideCompletionItems(mc, pos(mc, c.indexOf("o.") + 2)).suggestions.find((s: any) => / · o: /.test(s.detail ?? ""));
      expect(col.label.detail).toBeUndefined();
      expect(col.label.description).toBe(col.detail);
      expect(col.detail).toMatch(/ · o: /);
    } finally {
      useSettings.setState({ suggestTable: true });
    }
    const m = doc("tsql", "select * from Prod");
    const on = completion("tsql").provideCompletionItems(m, pos(m, 18)).suggestions.find((s: any) => s.kind === 2 && s.label.label === "Products");
    expect(on.label).toEqual({ label: "Products", detail: "table", description: "sales · 3 cols" });
  });

  it.each(["pg", "cockroachDb"] as const)("%s: a view's column row says nothing of nulls (the catalog keeps none)", (dialect) => {
    vi.useFakeTimers();
    rpc.mockResolvedValue([]);
    const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
    const tabId = `vrow-${dialect}-${++seq}`;
    useProfiles.setState({ profiles: [{ id: "vrow", engine, environment: "dev" } as never] });
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "vrow", database: "d" } as never } });
    const idx = buildSchemaIndex({ profileId: "vrow", database: "d", status: "fresh", fks: [], objects: [
      { id: 1, schema: "s", name: "v", kind: "view", columns: [{ name: "total", type: "numeric(12,2)", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 }] }] }, dialect, ["d"]);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("vrow", "d")]: { key: snapKey("vrow", "d"), profileId: "vrow", database: "d", status: "fresh", index: idx, version: 1 } } });
    const text = "select x. from s.v x";
    const m = new FakeModel(text, DIALECTS[dialect].language, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
    m.tabId = tabId;
    try {
      const total = completion(DIALECTS[dialect].language).provideCompletionItems(m, pos(m, text.indexOf("x.") + 2)).suggestions.find((s: any) => s.label.label === "total");
      expect(total.label.detail).toBe("numeric(12,2)");
      expect(total.label.description).toBe("x: s.v");
    } finally {
      useProfiles.setState({ profiles: [] });
    }
  });

  it("returns nothing for variables, unknown words, and unmapped models", () => {
    const m = doc("tsql", "declare @x int; select @x, 1");
    expect(hover("tsql")(m, pos(m, 24))).toBeNull();
    expect(hover("tsql")(m, pos(m, 5))).toBeNull();
    expect(hover("tsql")(new FakeModel("x", "tsql", { toString: () => "q" }), { lineNumber: 1, column: 1 })).toBeNull();
  });
});

describe("folding provider", () => {
  const folding = (lang: string) => fake.providers[lang].folding.provideFoldingRanges;
  it("maps the sidecar's ranges, with comment and region kinds", async () => {
    const m = doc("tsql", "begin\nend");
    rpc.mockResolvedValue([{ startLine: 1, endLine: 2, kind: "comment" }, { startLine: 3, endLine: 5, kind: "region" }, { startLine: 6, endLine: 9, kind: "block" }]);
    expect(await folding("tsql")(m)).toEqual([
      { start: 1, end: 2, kind: "comment" }, { start: 3, end: 5, kind: "region" }, { start: 6, end: 9, kind: undefined },
    ]);
    expect(rpc).toHaveBeenCalledWith("lang.folding", { docId: m.tabId, text: "begin\nend", dialect: "tsql" });
  });
  it("sends the pg dialect for PostgreSQL tabs; failure and unknown models give no ranges", async () => {
    const m = doc("pg", "select 1");
    rpc.mockResolvedValueOnce([]);
    await folding("pgsql")(m);
    expect(rpc).toHaveBeenCalledWith("lang.folding", expect.objectContaining({ dialect: "pg" }));
    rpc.mockRejectedValueOnce(new Error("x"));
    expect(await folding("pgsql")(m)).toEqual([]);
    expect(await folding("pgsql")(new FakeModel("x", "pgsql", { toString: () => "q" }))).toEqual([]);
  });
});

// Phase D9, session 2: no engine has the trait yet, so it is given to a real dialect for one test.
describe("a dialect of commands (commandLines)", () => {
  afterEach(() => { for (const d of DIALECT_LIST) DIALECTS[d].commandLines = false; clearTokenCache(); });

  it.each(DIALECT_LIST)("%s: every provider that reads SQL answers nothing and asks the sidecar nothing; folding still does", async (d) => {
    vi.useFakeTimers();
    const lang = DIALECTS[d].language, text = "select * from orders where id = (1)";
    const m = doc(d, text), p = fake.providers[lang], at = pos(m, text.indexOf("orders") + 2), all = m.getFullModelRange();
    if (d === "tsql") useProfiles.setState({ profiles: [{ id: "p1", engine: "mssql" } as never] });
    rpc.mockResolvedValue([]);
    useSettings.setState({ checkNames: true });
    const typed = async () => {
      rpc.mockClear();
      hooks.content.forEach((l) => l(m.tabId, m));
      await vi.advanceTimersByTimeAsync(500);
      return rpc.mock.calls.map((c) => c[0]).sort();
    };
    // `lang.diagnostics` has a trait of its own (serverDiagnostics).
    const own = DIALECTS[d].serverDiagnostics ? ["lang.diagnostics"] : [];
    expect(await typed()).toEqual(["lang.check", ...own]);
    rpc.mockClear();
    // As SQL, the word is marked where it stands.
    expect(p.documentHighlight.provideDocumentHighlights(m, at)).toHaveLength(1);
    DIALECTS[d].commandLines = true;
    clearTokenCache();
    expect(P.docContext(m as never)?.dialect).toBe(d);
    expect(P.sqlContext(m as never)).toBeNull();
    expect(p.completion.provideCompletionItems(m, at)).toEqual({ suggestions: [] });
    expect(p.hover.provideHover(m, at)).toBeNull();
    expect(p.documentHighlight.provideDocumentHighlights(m, at)).toEqual([]);
    expect(p.codeAction.provideCodeActions(m, { startLineNumber: 1, startColumn: 9 }).actions).toEqual([]);
    expect(await p.signature.provideSignatureHelp(m, pos(m, text.length - 1))).toBeNull();
    await vi.advanceTimersByTimeAsync(500);
    expect(rpc).not.toHaveBeenCalled();
    m.version++;
    expect(await typed()).toEqual(own);
    rpc.mockClear();
    // Format says why, of the document and of a selection, and hands the text back as it was.
    expect(await p.format.provideDocumentFormattingEdits(m)).toEqual([]);
    expect(await p.rangeFormat.provideDocumentRangeFormattingEdits(m, all)).toEqual([]);
    expect(toast.mock.calls).toEqual(Array(2).fill(["warn", `Format works on SQL only, and ${DIALECTS[d].label} is not SQL.`]));
    expect(await P.formatText(text, d)).toEqual({ text, error: expect.stringContaining("is not SQL") });
    await p.folding.provideFoldingRanges(m);
    expect(rpc.mock.calls.map((c) => c[0])).toEqual(["lang.folding"]);
    useProfiles.setState({ profiles: [] });
  });
});

describe("formatting providers", () => {
  const fmt = (lang: string) => fake.providers[lang].format.provideDocumentFormattingEdits;
  const range = (lang: string) => fake.providers[lang].rangeFormat.provideDocumentRangeFormattingEdits;

  it("T-SQL formats via the sidecar and passes the formatter options", async () => {
    const m = doc("tsql", "select 1");
    rpc.mockResolvedValue({ text: "SELECT 1;" });
    const edits = await fmt("tsql")(m);
    expect(edits).toEqual([{ range: m.getFullModelRange(), text: "SELECT 1;" }]);
    expect(rpc).toHaveBeenCalledWith("lang.format", { text: "select 1", dialect: "tsql", options: { keywordCase: "upper", indentSize: 4, leadingCommas: false, newlineBeforeJoin: true } });
  });

  it("PostgreSQL formats locally with the keyword-case setting", async () => {
    const m = doc("pg", "select a from t where x = 1 and y = 2");
    const edits = await fmt("pgsql")(m);
    expect(edits[0].text).toContain("SELECT");
    expect(rpc).not.toHaveBeenCalled();
    useSettings.setState({ keywordCase: "preserve" });
    const kept = await fmt("pgsql")(m);
    expect(kept[0].text).toContain("select");
  });

  it("shows a warning and returns no edits when the formatter fails", async () => {
    const m = doc("pg", "select 'unterminated");
    expect(await fmt("pgsql")(m)).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", expect.any(String));
  });

  it("formats just the selected range, and skips it on error", async () => {
    const m = doc("tsql", "select 1;\nselect 2");
    const r = new fake.monaco.Range(2, 1, 2, 9);
    rpc.mockResolvedValue({ text: "SELECT 2;" });
    expect(await range("tsql")(m, r)).toEqual([{ range: r, text: "SELECT 2;" }]);
    expect(rpc).toHaveBeenCalledWith("lang.format", expect.objectContaining({ text: "select 2" }));
    rpc.mockResolvedValue({ text: "select 2", error: "parse error" });
    expect(await range("tsql")(m, r)).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", "parse error");
  });

  // `-- delete a; delete b` from behind the dashes on: laid out alone, the second statement would stand on a line of its own.
  it.each([
    ["tsql", "tsql", "-- delete from a; delete from b\nselect 1", 4], ["pg", "pgsql", "-- delete from a; delete from b\nselect 1", 4], ["cql", "cql", "// delete from a; delete from b\nselect 1", 4],
    ["mySql", "mysql", "/* delete from a; delete from b */ select 1", 4], ["pg", "pgsql", "create function f() returns int as $$\n-- delete from a; delete from b\n$$ language sql", 42],
    // From one string into another the quotes still pair up, and what stands inside them would be laid out.
    ["tsql", "tsql", "select 'a  b' , 'c  d'", 10, 19], ["pg", "pgsql", "select 'a  b' , 'c  d'", 10, 19], ["mySql", "mysql", "select `a  b` , `c  d`", 10, 19], ["cql", "cql", "select \"a  b\" , \"c  d\" from t", 10, 19],
  ] as const)("does not format a selection that starts inside a comment or a string: %s %s", async (dialect, lang, text, from, to: number = text.length) => {
    const m = doc(dialect, text), a = m.getPositionAt(from), b = m.getPositionAt(to);
    toast.mockClear();
    rpc.mockClear();
    expect(await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", "The selection starts inside a comment or a string. Select whole statements to format them.");
    expect(rpc).not.toHaveBeenCalled();
  });

  // Its first words would be code, and the opener of the comment is gone.
  const ALL = [["tsql", "tsql"], ["pg", "pgsql"], ["cockroachDb", "cockroachdb"], ["sqlite", "sqlite"], ["mySql", "mysql"], ["duckDb", "duckdb"], ["oracle", "oracle"], ["clickHouse", "clickhouse"], ["cql", "cql"]] as const;
  it.each(ALL)("does not format a selection that ends inside a comment: %s", async (dialect, lang) => {
    const text = "select 1 /* old, delete from t */", m = doc(dialect, text), b = m.getPositionAt(23);
    toast.mockClear();
    rpc.mockClear();
    expect(await range(lang)(m, new fake.monaco.Range(1, 1, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", "The selection ends inside a comment. Select whole statements to format them.");
    expect(rpc).not.toHaveBeenCalled();
  });

  // Without it the next statement joins the line, here behind the dashes of a comment.
  it.each(ALL)("keeps the line break that ends a selection: %s", async (dialect, lang) => {
    const m = doc(dialect, "select 1 -- one\nselect 2");
    rpc.mockResolvedValue({ text: "SELECT 1; -- one" });
    expect((await range(lang)(m, new fake.monaco.Range(1, 1, 2, 1)))[0].text).toMatch(/-- one\n$/);
  });

  // ScriptDom gives what stands behind the last statement back as it is; the others drop it.
  it.each(ALL)("keeps the blanks a selection starts and ends with, once: %s", async (dialect, lang) => {
    // `x` stands before the selection. The indentation of its first line goes, as that of the others does.
    for (const [x, before, end, kept] of [["", "", "\n", ""], ["", "", "\n    ", ""], ["", "", "\r\n  ", ""], ["select 1;", " ", " ", " "], ["select 1;", "\n  ", "", "\n"], ["-- note", "\r\n  ", "\r\n", "\r\n"], ["", "    ", "", ""], ["  ", "  ", "\n", ""], ["", "\n\n  ", "", "\n\n"]]) {
      const text = `${x}${before}select a from t;${end}`, m = doc(dialect, text), last = m.getPositionAt(text.length);
      rpc.mockResolvedValue({ text: `SELECT a\nFROM t;${end}` });
      const [edit] = await range(lang)(m, new fake.monaco.Range(1, x.length + 1, last.lineNumber, last.column));
      expect(edit.text.replace(/\s+/g, " ").trim()).toMatch(/^select a from t;$/i);
      expect([/^\s*/.exec(edit.text)![0], /\s*$/.exec(edit.text)![0]], JSON.stringify(text)).toEqual([kept, end]);
    }
    const blank = doc(dialect, "select 1;\n  \nselect 2;");
    expect(await range(lang)(blank, new fake.monaco.Range(1, 10, 3, 1))).toEqual([]);
  });

  // The lexer has no comments inside what it takes for a string: laid out, the second statement would run.
  it.each([
    ["pg", "pgsql", "DO LANGUAGE plpgsql $$\nbegin\n-- @delete from a; delete from b\n@end $$;"], ["cockroachDb", "cockroachdb", "DO LANGUAGE plpgsql $$\nbegin\n-- @delete from a; delete from b\n@end $$;"],
    ["pg", "pgsql", "DO LANGUAGE plpgsql $$ begin @select 1 /* old, delete@ from t */; end $$;"], ["pg", "pgsql", "create function f() returns void as $x$ begin execute $q$\n-- @delete from a; delete from b\n@$q$; end $x$ language plpgsql"],
    ["pg", "pgsql", "execute 'select 2\n-- @delete from a; delete from b\n@select 1'"], ["mySql", "mysql", "set @s = 'select 2\n-- ~delete from a; delete from b\n~select 1'"], ["tsql", "tsql", "exec('select 2\n-- @delete from a; delete from b\n@select 1')"],
    // The lexer is right here, and the text alone would be read wrongly.
    ["pg", "pgsql", "select 'a\n@b' /* it's old; delete from b@ */ from t;"], ["pg", "pgsql", "select 'a\n@b' from t; -- don't; delete from b\nselect 2;@"], ["mySql", "mysql", "select 'a\n@b' from t; -- don't; delete from b\nselect 2;@"],
    ["pg", "pgsql", "do language sql $$ select @1; $$; -- don't; delete from b\nselect 2;@"],
    // The apostrophe in the comment ends the lexer's string: what follows looks like code.
    ["oracle", "oracle", "PROMPT Let's go\n-- it's @delete from a; delete from b\nselect 1 from dual@;"], ["pg", "pgsql", "\\echo it's\n-- it's @delete from a; delete from b\nselect 1@;"],
    ["mySql", "mysql", "\\! echo it's\n-- it's @delete from a; delete from b\nselect 1@;"], ["sqlite", "sqlite", ".print it's\n-- it's @delete from a; delete from b\nselect 1@;"],
    ["duckDb", "duckdb", ".print it's\n/* it's @delete from a; delete from b */ select 1@;"], ["clickHouse", "clickhouse", "select $$it's$$;\n-- it's @delete from a; delete from b\nselect 1@;"],
    // Out of the body of a function or of a DO block, into what stands behind it.
    ["pg", "pgsql", "create function f() returns int as $$\n@select 1;\n$$ language sql;\nselect 2 /* old; delete@ from t */;"], ["cockroachDb", "cockroachdb", "DO $$ begin select @1; end $$; -- see $$; delete from b@"],
    ["oracle", "oracle", "PROMPT Let's go\n-- @delete from a; delete from b\n@select 1 from dual;"], ["clickHouse", "clickhouse", "select $$it's$$;\n-- @delete from a; delete from b\n@select 1;"],
  ] as const)("does not format out of a comment that stands in what looks like a string: %s %s", async (dialect, lang, marked) => {
    const mark = marked.includes("~") ? "~" : "@", [before, selected, after] = marked.split(mark), m = doc(dialect, before + selected + after);
    const a = m.getPositionAt(before.length), b = m.getPositionAt(before.length + selected.length);
    toast.mockClear();
    rpc.mockClear();
    expect(await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^The selection (starts inside a comment or a string|ends inside a comment)\. /));
    expect(rpc).not.toHaveBeenCalled();
  });

  // What stands before the selection on its line is the end of a block comment, though alone it reads as a `--` or a `#`.
  it.each([["tsql", "tsql", "--"], ["pg", "pgsql", "--"], ["cockroachDb", "cockroachdb", "--"], ["sqlite", "sqlite", "--"], ["mySql", "mysql", "#"], ["duckDb", "duckdb", "--"], ["oracle", "oracle", "--"], ["clickHouse", "clickhouse", "--"], ["cql", "cql", "--"]] as const)(
    "lays out what stands behind a block comment that ends on the line: %s", async (dialect, lang, sign) => {
      const before = `/* a note\n ${sign} old ${sign}*/ `, m = doc(dialect, `${before}select a from t;`);
      rpc.mockResolvedValue({ text: "SELECT a\nFROM t;" });
      const [edit] = await range(lang)(m, new fake.monaco.Range(2, before.length - before.indexOf("\n"), 2, before.length - before.indexOf("\n") + 16));
      expect(edit.text.replace(/\s+/g, " ")).toMatch(/^select a from t;$/i);
    });

  // Each row turns the lexer's reading round once more.
  it("is quick below thousands of rows with a quote in each", async () => {
    const rows = "insert into t format TSV\n" + "1\tit\\'s a row\n".repeat(20_000) + ";\n", m = doc("clickHouse", rows + "select a from t;"), a = m.getPositionAt(rows.length);
    const t = performance.now();
    await range("clickhouse")(m, new fake.monaco.Range(a.lineNumber, 1, a.lineNumber, 17));
    expect(performance.now() - t).toBeLessThan(2_000);
  });

  // What the lexer takes for a string there is none: a SQL*Plus line, a body it does not know, a heredoc.
  it.each([
    ["oracle", "oracle", "PROMPT Let's go\nselect a from t;\nselect 'x' from dual;"], ["oracle", "oracle", "REM don't run twice\nselect a from t;\nselect 'x' from dual;"],
    ["pg", "pgsql", "DO LANGUAGE plpgsql $$ begin select a from t; end $$;"], ["clickHouse", "clickhouse", "select $$it's$$;\nselect a from t;\nselect 'x';"],
  ] as const)("formats a statement below or inside what only looks like a string: %s %s", async (dialect, lang, text) => {
    const m = doc(dialect, text), at = text.indexOf("select a from t"), a = m.getPositionAt(at), b = m.getPositionAt(at + 15);
    expect((await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column)))[0].text).toMatch(/^SELECT\s+a\s+FROM\s+t$/);
  });

  // Below and on a line that is no SQL, whatever is selected: the line and the comment stay as they are, and so does all outside.
  const NO_SQL = [
    ["oracle", "oracle", "REM don't run twice"], ["oracle", "oracle", "REMARK don't run twice"], ["oracle", "oracle", "PROMPT don't -\n run it's"], ["pg", "pgsql", "\\echo don't run twice"],
    ["cockroachDb", "cockroachdb", "\\echo don't run twice"], ["pg", "pgsql", "copy t from stdin;\n1\tdon't  run\n\\."], ["pg", "pgsql", "\\copy t from stdin\n1\tdon't  run\n\\."], ["mySql", "mysql", "\\! echo don't run twice"], ["mySql", "mysql", "system echo don't run"],
    ["sqlite", "sqlite", ".print don't run twice"], ["duckDb", "duckdb", ".print don't run twice"],
    ["clickHouse", "clickhouse", "insert into t format TSV\n1\tdon't  run\n;"], ["clickHouse", "clickhouse", "insert into t format CSV 1,\"don't;  run\";"],
    ["clickHouse", "clickhouse", "insert into t format CSV\n1,\"a;\ndon't  run\"\n;"],
  ] as const;
  it.each(NO_SQL)("changes nothing but the layout of the SQL that is selected, on every selection: %s %s", async (dialect, lang, line) => {
    const note = "-- it's old; delete from b;", text = `${line}\n${note}\nselect a, 'x' from t;`, m = doc(dialect, text);
    // INSERT and COPY themselves are SQL: a selection that ends before their rows lays them out.
    const kept = line.includes("\n") ? line.slice(line.indexOf("\n")) : line.slice(Math.max(0, line.indexOf("1,")));
    let laidOut = 0;
    for (let from = 0; from < text.length; from++) for (let to = from + 1 + (from % 3); to <= text.length; to += 3) {
      const a = m.getPositionAt(from), b = m.getPositionAt(to);
      const [edit] = await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column));
      if (!edit) continue;
      const after = text.slice(0, from) + edit.text + text.slice(to), what = JSON.stringify([text.slice(from, to), after]);
      if (edit.text !== text.slice(from, to)) laidOut++;
      if (!after.includes(`\n${note}\n`) || after.match(/delete/gi)!.length !== 1 || !after.includes(kept) || after.replace(/\s+/g, "").toLowerCase() !== text.replace(/\s+/g, "").toLowerCase()) expect.fail(what);
      if (from >= line.length && !after.startsWith(text.slice(0, from))) expect.fail(what);
    }
    expect(laidOut).toBeGreaterThan(20);
  });

  it.each(NO_SQL)("says why a selection that starts inside such a line is left alone: %s %s", async (dialect, lang, line) => {
    const m = doc(dialect, `${line}\nselect 1;`), a = m.getPositionAt(line.lastIndexOf("run")), b = m.getPositionAt(line.length + 10);
    toast.mockClear();
    expect(await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^The selection (starts inside a comment or a string|leaves out a part of a line or of rows that are no SQL)\. /));
  });

  // The lexer does not know these lines and rows, so to it the comment below is in part a string and in part code.
  const MISREAD = [
    ["oracle", "oracle", "R it's"], ["oracle", "oracle", "select 1 from dual\n\nREM don't run twice"], ["mySql", "mysql", "help it's"], ["pg", "pgsql", "copy t from stdin;\n1\tit's"],
    ["sqlite", "sqlite", "select a from t\n.print it's"], ["duckDb", "duckdb", "select a from t\n.print it's"], ["clickHouse", "clickhouse", "\\x it's"], ["clickHouse", "clickhouse", "explain insert into t format TSV\n1\tit's\n;"],
  ] as const;
  it.each(MISREAD)("does not format a selection that starts inside a comment below a line the lexer misreads: %s %j", async (dialect, lang, line) => {
    for (const note of ["-- it's old; delete from b where a = 1;", "-- the users' old; delete from b where a = 1;", "/* it's\nold; delete from b where a = 1; */", "/* the users'\nold; delete from b where a = 1; */"]) {
      const text = `${line}\n${note}\nselect 1 from dual;`, m = doc(dialect, text), b = m.getPositionAt(text.length);
      for (const from of [text.indexOf("old;"), text.indexOf("delete"), text.indexOf("a = 1;")]) {
        const a = m.getPositionAt(from);
        toast.mockClear();
        expect(await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column)), text.slice(from)).toEqual([]);
        expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^What stands before the selection on its line may be a comment\. |^The selection (starts inside a comment or a string|leaves out a part of a line or of rows that are no SQL)\. |^The quote on line \d ends a text that starts on line \d, /));
      }
    }
  });
  it("refuses a selection inside a part with a delimiter of its own, and lays out one beside it", async () => {
    const part = "DELIMITER //\nselect 1//\ncreate procedure p() begin select 2; end//\nDELIMITER ;", text = `select 1,2;\n${part}\nselect 3,4;`, m = doc("mySql", text);
    const select = (from: number, to: number) => { const a = m.getPositionAt(from), b = m.getPositionAt(to); toast.mockClear(); return range("mysql")(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column)); };
    const at = (s: string) => text.indexOf(s);
    for (const [from, to] of [[at("select 1//"), at("select 1//") + 10], [at("select 1//"), at("create")], [at("create"), at("\nDELIMITER ;")], [at("select 2;"), at("select 2;") + 9], [at("create"), text.length]]) {
      expect(await select(from, to), text.slice(from, to)).toEqual([]);
      expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^The selection stands between two DELIMITER lines, /));
    }
    expect((await select(0, 11))[0].text).toMatch(/^SELECT\s+1,\s+2;$/);
    expect((await select(at("select 3"), text.length))[0].text).toMatch(/^SELECT\s+3,\s+4;$/);
    // With its first line, or both, it is known for what it is and stays.
    expect((await select(at("DELIMITER //"), text.length))[0].text).toBe(`${part}\nSELECT\n    3,\n    4;`);
  });
  it.each(ALL)("an error in a selection names the line and column of the tab: %s", async (dialect, lang) => {
    const text = "select 1;\n\n  select (2 from t;", m = doc(dialect, text), lines = (s: string) => s.split("\n").length;
    rpc.mockImplementation((_: string, p: { text: string }) => Promise.resolve({ text: p.text, error: `Cannot format: line ${lines(p.text)}: x` }));
    toast.mockClear();
    expect(await range(lang)(m, new fake.monaco.Range(3, 3, 3, 20))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(dialect === "tsql" || dialect === "cql" ? /\bline 3\b/ : /^Parse error: Unexpected ";" at line 3 column 19$/));
  });
  // Both apostrophes on the line: what is selected on it is refused, and the lines above and below are laid out.
  it.each([
    ["oracle", "oracle", "R don't run, it's old;"], ["oracle", "oracle", "select 1 from dual\n\nREM don't run, the users' list;"], ["mySql", "mysql", "help don't run, it's old;"], ["mySql", "mysql", "select 'C:\\', 1 -- it's old;"],
    ["pg", "pgsql", "copy t from stdin;\n1\tdon't run, it's old;"], ["cockroachDb", "cockroachdb", "print don't run, it's old;"], ["sqlite", "sqlite", "print don't run, it's old;"], ["duckDb", "duckdb", "print l'heure d'\u00e9t\u00e9;"],
    ["clickHouse", "clickhouse", "help x don't run, it's old;"], ["cql", "cql", "show don't run, it's old;"], ["tsql", "tsql", "print don't run, it's old;"],
  ] as const)("refuses a selection only on the line that holds two apostrophes and is no SQL: %s %j", async (dialect, lang, line) => {
    const text = `select c from t;\n${line} delete from b;\nselect a from t;`, m = doc(dialect, text);
    const select = (from: number, to: number) => { const a = m.getPositionAt(from), b = m.getPositionAt(to); toast.mockClear(); return range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column)); };
    rpc.mockResolvedValue({ text: "SELECT\n    a" });
    for (const at of [0, text.indexOf("select a")]) expect((await select(at, at + 15))[0].text, text.slice(at)).toMatch(/^SELECT\s+[ac]/);
    // From the line's end on, before its line break of one or two characters.
    const { strayQuote } = await import("../formatParts"), crlf = text.replaceAll("\n", "\r\n");
    for (const [t, nl] of [[text, "\n"], [crlf, "\r\n"]]) {
      const end = t.indexOf(`${nl}select a`);
      expect(strayQuote(t, dialect, end, t.length)).toBeUndefined();
      expect(strayQuote(t, dialect, end - 1, t.length)).toMatch(/^A quote on line \d may stand in a comment\. /);
    }
    for (const from of [text.indexOf(line), text.indexOf("delete")]) for (const to of [text.indexOf("\nselect a"), text.length]) {
      expect(await select(from, to), text.slice(from, to)).toEqual([]);
      expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^A quote on line \d may stand in a comment\. /));
    }
  });
  it("refuses a selection between two lines with an apostrophe each, and lays out one below them", async () => {
    const text = "select 0;\nprint don't run this\nselect a from t where a like '%a   b%';\nprint the users' list;\nselect 1,2 from t;", m = doc("duckDb", text);
    const select = (part: string) => { const a = m.getPositionAt(text.indexOf(part)), b = m.getPositionAt(text.indexOf(part) + part.length); return range("duckdb")(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column)); };
    toast.mockClear();
    expect(await select("select a from t where a like '%a   b%';")).toEqual([]);
    expect(await select("print the users' list;\nselect 1,2 from t;")).toEqual([]);
    expect(toast).toHaveBeenCalledTimes(2);
    // From above the first line: it starts in no string, and only the apostrophes tell.
    expect(await select("select 0;\nprint don't run this\nselect a from t where a like '%a   b%';\nprint the users' list;")).toEqual([]);
    expect(toast).toHaveBeenLastCalledWith("warn", expect.stringMatching(/^The quote on line 3 ends a text that starts on line 2, /));
    expect((await select("select 1,2 from t;"))[0].text).toMatch(/^SELECT\s+1,\s+2\s+FROM\s+t;$/);
  });
  it("sees a misplaced quote by what stands below the selection too", async () => {
    const text = "help 'til\nselect '%' from t;\n-- the users' and dogs' food; delete from b;\nselect 1;", m = doc("mySql", text), a = m.getPositionAt(text.indexOf("'%'") + 1), b = m.getPositionAt(text.indexOf(" dogs"));
    toast.mockClear();
    expect(await range("mysql")(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^The quote on line 3 ends a text that starts on line 2, but it may stand in a comment\. /));
  });
  it.each([
    ["mySql", "mysql", "DELIMITER ;;\n/*!50003 CREATE*/ /*!50003 TRIGGER `r` BEFORE INSERT ON `t` FOR EACH ROW BEGIN\n  /* keep it */\n  SET NEW.a = 1;\nEND */;;\nDELIMITER ;\n"],
    ["oracle", "oracle", "begin\n  execute immediate 'select 1\n-- all'; commit;\nend;\n/\n"],
  ] as const)("%s formats a selection below a part that Format keeps", async (dialect, lang, part) => {
    const text = `${part}select 1,2 from t`, m = doc(dialect, text), a = m.getPositionAt(part.length), b = m.getPositionAt(text.length), r = new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column);
    expect(await range(lang)(m, r)).toEqual([{ range: r, text: "SELECT\n    1,\n    2\nFROM\n    t" }]);
    // With the part in the selection, which stays as it is.
    const all = m.getFullModelRange(), [edit] = await range(lang)(m, all);
    expect(edit.text.endsWith("SELECT\n    1,\n    2\nFROM\n    t")).toBe(true);
    expect(edit.text).toContain(part.trim());
  });
  it("formats a selection below SQL Server's dynamic SQL that ends in a comment", async () => {
    const text = "declare @s nvarchar(max) = N'select 1\n-- where x = 1'; exec(@s);\nselect 1", m = doc("tsql", text), r = new fake.monaco.Range(3, 1, 3, 9);
    rpc.mockResolvedValue({ text: "SELECT 1;" });
    expect(await range("tsql")(m, r)).toEqual([{ range: r, text: "SELECT 1;" }]);
  });
  it("names the lines of a misplaced quote above the selection as they are in the whole text", async () => {
    const text = "select 1;\ncreate function f() returns int as $$\nselect 'it\nit's, 2;\nselect 3;\n$$ language sql", m = doc("pg", text), a = m.getPositionAt(text.indexOf("select 3")), b = m.getPositionAt(text.indexOf("\n$$ language"));
    toast.mockClear();
    expect(await range("pgsql")(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", expect.stringMatching(/^The quote on line 4 ends a text that starts on line 3, /));
  });

  it("does not format a selection that ends inside a string, a quoted name or rows", async () => {
    for (const [dialect, lang, text, what] of [
      ["pg", "pgsql", "select 'a  b@  c'", "a string"], ["tsql", "tsql", "select [a  b@  c]", "a quoted name"], ["mySql", "mysql", "select 'a -- b@  c'", "a string"], ["cql", "cql", "select \"a  b@  c\" from t", "a quoted name"],
      ["clickHouse", "clickhouse", "insert into t format TSV\n1\t2@\n3\t4\n;", "rows that are no SQL"], ["pg", "pgsql", "copy t from stdin;\n1\t2@\n3\t4\n\\.\n", "rows that are no SQL"],
    ] as const) {
      const to = text.indexOf("@"), m = doc(dialect, text.replace("@", "")), b = m.getPositionAt(to);
      toast.mockClear();
      rpc.mockClear();
      expect(await range(lang)(m, new fake.monaco.Range(1, 1, b.lineNumber, b.column)), text).toEqual([]);
      expect(toast).toHaveBeenCalledWith("warn", `The selection ends inside ${what}. Select whole statements to format them.`);
      expect(rpc).not.toHaveBeenCalled();
    }
  });

  // A `$$ … $$` is a value like any string, unless it is a function's or a DO block's body.
  it.each([
    ["pg", "pgsql", "select $$a   b, c$$ from t"], ["cockroachDb", "cockroachdb", "select $x$a   b, c$x$ from t"], ["duckDb", "duckdb", "select $$a   b, c$$ from t"], ["clickHouse", "clickhouse", "select $$a   b, c$$ from t"],
    ["pg", "pgsql", "create function f() returns void as $x$ begin perform $$a   b, c$$; end $x$ language plpgsql"],
  ] as const)("does not format inside a value between dollar signs: %s %s", async (dialect, lang, text) => {
    const m = doc(dialect, text), at = text.indexOf("a   b"), a = m.getPositionAt(at), b = m.getPositionAt(at + 8);
    toast.mockClear();
    expect(await range(lang)(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column))).toEqual([]);
    expect(toast).toHaveBeenCalledWith("warn", "The selection starts inside a comment or a string. Select whole statements to format them.");
  });

  it("formats a selection that starts with a comment, or in a function's body", async () => {
    const body = "create function f() returns int as $$ select a from t $$ language sql", at = body.indexOf("select");
    for (const [text, from, to] of [["-- why\nselect a from t", 0, 22], [body, at, at + 15], ["select 'x'; select 'a b' from t", 11, 31], ["select 'x' select 'a b' from t", 10, 30]] as const) {
      const m = doc("pg", text), a = m.getPositionAt(from), b = m.getPositionAt(to);
      expect((await range("pgsql")(m, new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column)))[0].text).toContain("SELECT\n");
    }
  });

  it("returns no edits for unmapped models", async () => {
    const orphan = new FakeModel("x", "tsql", { toString: () => "q" });
    expect(await fmt("tsql")(orphan)).toEqual([]);
    expect(await range("tsql")(orphan, new fake.monaco.Range(1, 1, 1, 1))).toEqual([]);
  });
});

describe("signature help", () => {
  const sig = { provideSignatureHelp: (...a: any[]) => fake.providers.tsql.signature.provideSignatureHelp(...a) };
  it("maps the sidecar's signatures, active parameter included", async () => {
    const m = doc("tsql", "exec dbo.uncached_procedure ");
    rpc.mockResolvedValue({
      signatures: [{ label: "usp_GetOrderDetails(@OrderId bigint)", documentation: null, parameters: [{ label: "@OrderId bigint", documentation: "the id" }, { label: "@x", documentation: null }] }],
      activeSignature: 0, activeParameter: 1,
    });
    const r = await sig.provideSignatureHelp(m, pos(m, 29));
    expect(r.value.activeParameter).toBe(1);
    expect(r.value.signatures[0].parameters[0].documentation).toBe("the id");
    expect(r.value.signatures[0].documentation).toBeUndefined();
    expect(() => r.dispose()).not.toThrow();
  });
  it("writes out an invisible character of a name, a parameter's label still a part of the whole one (S16)", async () => {
    const m = doc("tsql", "exec dbo.uncached_procedure ");
    rpc.mockResolvedValue({ signatures: [{ label: "p\u200b(@a\u202e int)", documentation: "d\u200b", parameters: [{ label: "@a\u202e int", documentation: null }] }], activeSignature: 0, activeParameter: 0 });
    const s = (await sig.provideSignatureHelp(m, pos(m, 29))).value.signatures[0];
    expect(s).toEqual({ label: "p\\u200b(@a\\u202e int)", documentation: "d\\u200b", parameters: [{ label: "@a\\u202e int", documentation: undefined }] });
    expect(s.label).toContain(s.parameters[0].label);
  });
  it("is null when there are no signatures, when the call fails, or for unmapped models", async () => {
    const m = doc("tsql", "select 1");
    rpc.mockResolvedValueOnce({ signatures: [], activeSignature: 0, activeParameter: 0 });
    expect(await sig.provideSignatureHelp(m, pos(m, 1))).toBeNull();
    rpc.mockRejectedValueOnce(new Error("x"));
    expect(await sig.provideSignatureHelp(m, pos(m, 1))).toBeNull();
    expect(await sig.provideSignatureHelp(new FakeModel("x", "tsql", { toString: () => "q" }), pos(m, 1))).toBeNull();
  });
});

describe("diagnostics", () => {
  const notify = (tabId: string, m: unknown) => hooks.content.forEach((l) => l(tabId, m));

  it("T-SQL: debounces 300 ms, then sets markers with severities", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "selec 1");
    fake.monaco.editor.setModelMarkers.mockClear();
    rpc.mockResolvedValue([
      { line: 1, column: 1, endLine: 1, endColumn: 6, message: "bad", severity: "error" },
      { line: 1, column: 1, endLine: 1, endColumn: 2, message: "w", severity: "warning" },
      { line: 1, column: 1, endLine: 1, endColumn: 2, message: "i", severity: "info" },
    ]);
    notify(m.tabId, m);
    notify(m.tabId, m);
    await vi.advanceTimersByTimeAsync(299);
    expect(rpc).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(5);
    expect(rpc).toHaveBeenCalledTimes(1);
    const markers = fake.monaco.editor.setModelMarkers.mock.calls[0][2];
    expect(markers.map((x: any) => x.severity)).toEqual([8, 4, 2]);
    expect(markers[0]).toMatchObject({ message: "bad", source: "ScriptDom", startColumn: 1, endColumn: 6 });
  });

  it("PostgreSQL has no sidecar diagnostics: markers are cleared instead", async () => {
    vi.useFakeTimers();
    const m = doc("pg", "select 1");
    fake.monaco.editor.setModelMarkers.mockClear();
    notify(m.tabId, m);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).not.toHaveBeenCalled();
    expect(fake.monaco.editor.setModelMarkers).toHaveBeenCalledWith(m, "querithm", []);
  });

  it("Oracle has none either (D4 S12, as PostgreSQL): the server's errors mark their line and column after a run instead", async () => {
    vi.useFakeTimers();
    useProfiles.setState({ profiles: [{ id: "ora", name: "Ora", engine: "oracle", username: "querithm_app", environment: "dev" } as never] });
    const m = new FakeModel("SELEC 1 FROM dual", "oracle", { toString: () => "u://oradiag" }) as FakeModel & { tabId: string };
    m.tabId = "oradiag";
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, oradiag: { id: "oradiag", title: "q", profileId: "ora", database: "FREEPDB1" } as never } });
    fake.monaco.editor.setModelMarkers.mockClear();
    notify(m.tabId, m);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).not.toHaveBeenCalled();
    expect(fake.monaco.editor.setModelMarkers).toHaveBeenCalledWith(m, "querithm", []);
  });

  it("drops results for a stale version, a disposed model, and sidecar errors", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select 1");
    fake.monaco.editor.setModelMarkers.mockClear();
    rpc.mockImplementation(async () => { m.version++; return [{ line: 1, column: 1, endLine: 1, endColumn: 2, message: "x", severity: "error" }]; });
    notify(m.tabId, m);
    await vi.advanceTimersByTimeAsync(310);
    expect(fake.monaco.editor.setModelMarkers).not.toHaveBeenCalled();
    rpc.mockRejectedValue(new Error("down"));
    notify(m.tabId, m);
    await vi.advanceTimersByTimeAsync(310);
    expect(fake.monaco.editor.setModelMarkers).not.toHaveBeenCalled();
    m.disposed = true;
    rpc.mockClear();
    notify(m.tabId, m);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).not.toHaveBeenCalled();
  });

  it("re-checks when an editor switches model", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select 1");
    const editor = new FakeEditor(null, {});
    hooks.created.forEach((l) => l(editor));
    rpc.mockResolvedValue([]);
    editor.setModel(m);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).toHaveBeenCalledWith("lang.diagnostics", { docId: m.tabId, text: "select 1", dialect: "tsql" });
    editor.setModel(null);
    rpc.mockClear();
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).not.toHaveBeenCalled();
  });

  it("N-W2: switching back to a model already checked at that version sends nothing; an edit or engine switch re-checks", async () => {
    vi.useFakeTimers();
    const a = doc("tsql", "select 1");
    const b = doc("tsql", "select 2");
    const editor = new FakeEditor(null, {});
    hooks.created.forEach((l) => l(editor));
    rpc.mockResolvedValue([]);
    editor.setModel(a);
    await vi.advanceTimersByTimeAsync(310);
    editor.setModel(b);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).toHaveBeenCalledTimes(2);
    rpc.mockClear();
    // Tab switches back and forth (the tab-close storm): nothing is sent again.
    for (let i = 0; i < 5; i++) {
      editor.setModel(a);
      await vi.advanceTimersByTimeAsync(310);
      editor.setModel(b);
      await vi.advanceTimersByTimeAsync(310);
    }
    expect(rpc).not.toHaveBeenCalled();
    // An edit bumps the version: the next switch to it re-checks.
    a.text = "selec 1";
    a.version++;
    editor.setModel(a);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).toHaveBeenCalledWith("lang.diagnostics", { docId: a.tabId, text: "selec 1", dialect: "tsql" });
    // An engine switch on the shown model re-checks for the new dialect (PostgreSQL: markers cleared, no request).
    rpc.mockClear();
    fake.monaco.editor.setModelMarkers.mockClear();
    a.lang = "pgsql";
    editor.languageCbs.forEach((c) => c());
    await vi.advanceTimersByTimeAsync(310);
    expect(fake.monaco.editor.setModelMarkers).toHaveBeenCalledWith(a, "querithm", []);
    // Back to T-SQL: a request again, though the text did not change.
    a.lang = "tsql";
    editor.languageCbs.forEach((c) => c());
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).toHaveBeenCalledTimes(1);
  });

  it("N-W2: a failed request records nothing, and a disposed model is forgotten", async () => {
    vi.useFakeTimers();
    const a = doc("tsql", "select 1");
    const editor = new FakeEditor(null, {});
    hooks.created.forEach((l) => l(editor));
    rpc.mockRejectedValueOnce(new Error("down"));
    editor.setModel(a);
    await vi.advanceTimersByTimeAsync(310);
    expect(P.diagnosedFor(a.tabId, a as never)).toBe(false);
    rpc.mockResolvedValue([]);
    editor.setModel(null);
    editor.setModel(a);
    await vi.advanceTimersByTimeAsync(310);
    expect(rpc).toHaveBeenCalledTimes(2);
    expect(P.diagnosedFor(a.tabId, a as never)).toBe(true);
    hooks.disposed.forEach((l) => l(a.tabId));
    expect(P.diagnosedFor(a.tabId, a as never)).toBe(false);
  });
});

describe("keyword case on type", () => {
  function typed(engine: Engine, text: string, change: { text: string; rangeOffset: number }, ev: Record<string, unknown> = {}) {
    const m = doc(engine, text);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    hooks.created.forEach((l) => l(editor));
    editor.contentCbs.forEach((cb) => cb({ isUndoing: false, isRedoing: false, isFlush: false, changes: [change], ...ev }));
    return { m, editor };
  }

  it("recases the word before a typed space as a separate undo step (T-SQL)", async () => {
    const { editor } = typed("tsql", "select ", { text: " ", rangeOffset: 6 });
    await Promise.resolve();
    expect(editor.edits).toHaveLength(1);
    expect(editor.edits[0].edits[0].text).toBe("SELECT");
    expect(editor.undoStops).toBe(2);
  });

  it("leaves a word alone in a dialect of commands (Phase D9: commandLines)", async () => {
    DIALECTS.pg.commandLines = true;
    clearTokenCache();
    try {
      const { editor } = typed("pg", "select ", { text: " ", rangeOffset: 6 });
      await Promise.resolve();
      expect(editor.edits).toEqual([]);
    } finally {
      DIALECTS.pg.commandLines = false;
      clearTokenCache();
    }
  });

  it("works for PostgreSQL too, and honours lower case", async () => {
    useSettings.setState({ keywordCase: "lower" });
    const { editor } = typed("pg", "SELECT ", { text: " ", rangeOffset: 6 });
    await Promise.resolve();
    expect(editor.edits[0].edits[0].text).toBe("select");
  });

  it("ignores undo, multi-change events, word characters, preserve mode, and the setting being off", async () => {
    for (const ev of [{ isUndoing: true }, { isRedoing: true }, { isFlush: true }]) {
      const r = typed("tsql", "select ", { text: " ", rangeOffset: 6 }, ev);
      await Promise.resolve();
      expect(r.editor.edits).toHaveLength(0);
    }
    const multi = typed("tsql", "select ", { text: " ", rangeOffset: 6 }, { changes: [{}, {}] });
    await Promise.resolve();
    expect(multi.editor.edits).toHaveLength(0);
    const word = typed("tsql", "selecta", { text: "a", rangeOffset: 6 });
    await Promise.resolve();
    expect(word.editor.edits).toHaveLength(0);
    useSettings.setState({ keywordCase: "preserve" });
    const pres = typed("tsql", "select ", { text: " ", rangeOffset: 6 });
    await Promise.resolve();
    expect(pres.editor.edits).toHaveLength(0);
    useSettings.setState({ keywordCase: "upper", keywordCaseOnType: false });
    const off = typed("tsql", "select ", { text: " ", rangeOffset: 6 });
    await Promise.resolve();
    expect(off.editor.edits).toHaveLength(0);
  });

  it("does nothing for a model without a tab, an already-cased word, or when the text moved on", async () => {
    const orphan = new FakeModel("select ", "tsql", { toString: () => "o" });
    const editor = new FakeEditor(null, {});
    editor.model = orphan;
    hooks.created.forEach((l) => l(editor));
    editor.contentCbs.forEach((cb) => cb({ changes: [{ text: " ", rangeOffset: 6 }] }));
    editor.model = null;
    editor.contentCbs.forEach((cb) => cb({ changes: [{ text: " ", rangeOffset: 6 }] }));
    const done = typed("tsql", "SELECT ", { text: " ", rangeOffset: 6 });
    const moved = typed("tsql", "select ", { text: " ", rangeOffset: 6 });
    moved.m.version++;
    await Promise.resolve();
    expect(editor.edits).toHaveLength(0);
    expect(done.editor.edits).toHaveLength(0);
    expect(moved.editor.edits).toHaveLength(0);
  });
});

describe("document highlights and code actions", () => {
  it("highlights occurrences of an identifier in the document", () => {
    const m = doc("tsql", "SELECT o.OrderId, o.CustomerId FROM dbo.Orders o WHERE o.OrderId > 10;");
    const p = fake.providers["tsql"].documentHighlight;
    const highlights = p.provideDocumentHighlights(m, pos(m, 12)); // cursor on "OrderId"
    expect(highlights.length).toBeGreaterThanOrEqual(2);
  });

  it("offers Expand '*' code action in a SELECT statement", () => {
    const m = doc("tsql", "SELECT * FROM dbo.Orders;");
    const p = fake.providers["tsql"].codeAction;
    const res = p.provideCodeActions(m, new fake.monaco.Range(1, 8, 1, 9));
    expect(res.actions.length).toBe(1);
    expect(res.actions[0].title).toBe("Expand '*' to column list");
    expect(res.actions[0].edit.edits[0].textEdit.text).toContain("OrderId, CustomerId");
  });

  it("offers to remember the join of an ON condition, and completion uses it at once (completion Phase 2 slice 3)", async () => {
    useUserJoins.setState({ entries: { "p1|SalesDB": { joins: [], loaded: true } } });
    const sql = "SELECT * FROM dbo.Orders o JOIN dbo.Shops p ON p.ShopId = o.Status";
    const index = useSnapshots.getState().entries[snapKey("p1", "SalesDB")].index!;
    index.declaredJoins = () => declaredJoinsOf("p1", "SalesDB"); // as the store builds its indexes
    const m = doc("tsql", sql, "remember");
    const at = pos(m, sql.length);
    const actions = fake.providers["tsql"].codeAction.provideCodeActions(m, new fake.monaco.Range(at.lineNumber, at.column, at.lineNumber, at.column)).actions;
    expect(actions.map((a: any) => a.title)).toEqual(["Remember this join: Orders.Status → Shops.ShopId"]);
    const { id, arguments: args } = actions[0].command;
    rpc.mockResolvedValue({ ...args[2], id: "1", profileId: "p1", database: "SalesDB" });
    fake.commands[id](undefined, ...args);
    await vi.waitFor(() => expect(useUserJoins.getState().entries["p1|SalesDB"].joins).toHaveLength(1));
    expect(rpc).toHaveBeenCalledWith("join.save", { join: expect.objectContaining({ profileId: "p1", database: "SalesDB", table: "Orders", columns: ["Status"], refTable: "Shops" }) });
    // Kept now: nothing more to remember there.
    expect(fake.providers["tsql"].codeAction.provideCodeActions(m, new fake.monaco.Range(at.lineNumber, at.column, at.lineNumber, at.column)).actions).toEqual([]);
    delete index.declaredJoins;
  });

  it("serves tier-1 signature help synchronously when sidecar is not available", async () => {
    const m = doc("tsql", "SELECT dbo.fn_OrderTotal(");
    const p = fake.providers["tsql"].signature;
    rpc.mockRejectedValueOnce(new Error("sidecar offline"));
    const res = await p.provideSignatureHelp(m, pos(m, m.getValue().length));
    expect(res).not.toBeNull();
    expect(res.value.signatures[0].label).toContain("fn_OrderTotal");
  });

  it("installs cursor position listeners for pair and insert matching", () => {
    const m = doc("tsql", "INSERT INTO dbo.Orders (OrderId) VALUES (1);");
    const editor = new FakeEditor(null, {});
    editor.model = m;
    hooks.created.forEach((l) => l(editor));
    expect(editor.cursorPositionCbs.length).toBeGreaterThanOrEqual(1);
    expect(() => editor.cursorPositionCbs.forEach((cb) => cb({ position: { lineNumber: 1, column: 27 } }))).not.toThrow();
  });
});


it("returns cached signature help without waiting for or calling the sidecar", async () => {
  const m = doc("tsql", "SELECT dbo.fn_OrderTotal(");
  rpc.mockImplementation(() => new Promise(() => {}));
  const result = await fake.providers.tsql.signature.provideSignatureHelp(m, pos(m, m.getValue().length));
  expect(result.value.signatures[0].label).toContain("fn_OrderTotal");
  expect(rpc).not.toHaveBeenCalled();
});

it("every editor gets the comment items in its right-click menu", () => {
  const editor = new FakeEditor(null, {});
  hooks.created.forEach((create) => create(editor));
  expect(editor.actions.filter((a) => a.contextMenuGroupId).map((a) => a.id)).toEqual([
    "querithm.toggleComment",
    "querithm.comment",
    "querithm.uncomment",
    "querithm.blockComment",
    "querithm.statementComment",
    "querithm.convertComment",
    "querithm.sectionComment",
    "querithm.docHeaderComment",
    "querithm.stripComments",
    "querithm.surroundWith",
  ]);
});

it("debounces cursor decorations and cancels pending work when the editor closes", () => {
  vi.useFakeTimers();
  const m = doc("tsql", "BEGIN SELECT 1; END;");
  const editor = new FakeEditor(null, {}); editor.model = m;
  hooks.created.forEach((create) => create(editor));
  const decorations = editor.createDecorationsCollection.mock.results[0].value;
  const move = () => editor.cursorPositionCbs.forEach((cb) => cb({ position: { lineNumber: 1, column: 1 } }));
  move(); move();
  expect(decorations.set).not.toHaveBeenCalled();
  vi.advanceTimersByTime(75);
  expect(decorations.set).toHaveBeenCalledTimes(1);
  move(); editor.dispose(); vi.advanceTimersByTime(75);
  expect(decorations.set).toHaveBeenCalledTimes(1);
});

describe("an INSERT's column and its value, or the same name everywhere (owner report 2026-12-28)", () => {
  const sql = "INSERT INTO t (id, name) VALUES (1, 2);";
  const setup = (lang: string, text = sql) => {
    vi.useFakeTimers();
    const m = new FakeModel(text, lang, { toString: () => `inmemory://pair-${lang}` });
    const editor = new FakeEditor(null, {}); editor.model = m as never;
    hooks.created.forEach((create) => create(editor));
    const decorations = editor.createDecorationsCollection.mock.results[0].value;
    const select = (from: number, to: number, reason = 3 /* Explicit: the user's own */) => {
      const a = pos(m, from), b = pos(m, to);
      editor.selection = new fake.monaco.Range(a.lineNumber, a.column, b.lineNumber, b.column);
      editor.cursorPositionCbs.forEach((cb) => cb({ position: b, reason }));
      vi.advanceTimersByTime(75);
    };
    const marked = () => decorations.set.mock.lastCall[0].map((d: any) => m.getValueInRange(d.range));
    return { editor, decorations, select, marked, paired: () => editor.attrs.has(P.INSERT_PAIR_ATTR) };
  };
  const name = sql.indexOf("name"), value = sql.indexOf("2)");

  it.each(DIALECT_LIST)("%s: a click marks the pair alone, a double-click leaves the names", (d) => {
    const { decorations, select, marked, paired } = setup(DIALECTS[d].language);
    for (const at of [name + 2, value]) {
      select(at, at);
      expect(marked()).toEqual(["name", "2"]);
      expect(paired()).toBe(true);
    }
    decorations.clear.mockClear();
    select(name, name + 4);
    expect(decorations.clear).toHaveBeenCalled();
    expect(paired()).toBe(false);
    // A value that is no name has no same-name marks: the pair stays.
    select(value, value + 1);
    expect(marked()).toEqual(["name", "2"]);
    expect(paired()).toBe(true);
    // Nor has a selection wider than the name.
    select(name - 2, name + 4);
    expect(paired()).toBe(true);
    // The same place again as a plain cursor, then out of the lists.
    select(name + 4, name + 4);
    expect(paired()).toBe(true);
    select(0, 0);
    expect(paired()).toBe(false);
  });

  it("keeps the pair for a name that a snippet's Tab or Find selected", () => {
    // `VALUES (${1:id}, ${2:name})`: Monaco marks no names then, and the user is just filling in the values.
    const text = "INSERT INTO t (id, name) VALUES (id, name)", at = text.lastIndexOf("name");
    const { select, marked, paired } = setup("tsql", text);
    select(at, at + 4, 0);
    expect(marked()).toEqual(["name", "name"]);
    expect(paired()).toBe(true);
    select(at, at + 4);
    expect(paired()).toBe(false);
  });

  it.each(DIALECT_LIST)("%s: a quoted name keeps the pair when selected with its quotes, not when double-clicked", (d) => {
    const [open, close] = d === "tsql" ? "[]" : d === "mySql" || d === "clickHouse" ? "``" : '""';
    const text = `INSERT INTO t (id, ${open}Unit Price${close}) VALUES (1, 2)`, at = text.indexOf("Unit");
    const { select, paired } = setup(DIALECTS[d].language, text);
    select(at - 1, at + 11);
    expect(paired()).toBe(true);
    select(at, at + 10);
    expect(paired()).toBe(true);
    select(at, at + 4);
    expect(paired()).toBe(false);
  });

  // Monaco asks once per word, at the first click of a double-click: often the end of the name, where a `,` or `)` starts.
  it.each(DIALECT_LIST)("%s: the same names are found from the end of a name too", (d) => {
    const text = "INSERT INTO t (id, name) SELECT id, name FROM s WHERE name = 1", lang = DIALECTS[d].language;
    const m = new FakeModel(text, lang, { toString: () => `inmemory://end-${lang}` });
    const found = (at: number) => fake.providers[lang].documentHighlight.provideDocumentHighlights(m, pos(m, at)).length;
    expect(found(text.indexOf("id,") + 2)).toBe(2);
    expect(found(text.indexOf("name)") + 4)).toBe(3);
    expect(found(text.indexOf(") SELECT") + 1)).toBe(0);
  });

  it("keeps the pair for a selected name when the same-name marks are off", () => {
    const { select, paired } = setup("tsql");
    useSettings.setState({ reducedDecorations: true });
    try {
      select(name, name + 4);
      expect(paired()).toBe(true);
    } finally { useSettings.setState({ reducedDecorations: false }); }
  });

  it("another document or a closed editor starts without the pair", () => {
    const { editor, select, paired } = setup("tsql");
    select(name, name);
    expect(paired()).toBe(true);
    editor.setModel(null);
    expect(paired()).toBe(false);
  });

  it("the stylesheet hides the names by the same attribute", () => {
    const css = readFileSync(new URL("../../theme/tokens.css", import.meta.url), "utf8");
    expect(css).toContain(`.monaco-editor[${P.INSERT_PAIR_ATTR}] :is(.wordHighlight, .wordHighlightStrong, .wordHighlightText) { display: none; }`);
  });
});

it("respects quoted PostgreSQL identifier case in occurrence highlighting", () => {
  const text = 'SELECT "Foo", foo, "foo", "Foo" FROM t';
  const m = doc("pg", text);
  const highlights = fake.providers.pgsql.documentHighlight.provideDocumentHighlights(m, pos(m, text.indexOf('"Foo"') + 1));
  expect(highlights).toHaveLength(2);
});

describe("snippet completion (Phase A3)", () => {
  const lib = [
    { id: "a", title: "T-SQL top", prefix: "selt", body: "SELECT TOP (${1:100}) *", dialect: "tsql", tags: [], updatedAt: 0, builtIn: true },
    { id: "b", title: "PG limit", prefix: "sell", body: "SELECT * LIMIT ${1:100}", dialect: "pg", tags: [], updatedAt: 0, builtIn: true },
    { id: "c", title: "Anywhere", prefix: "selany", body: "SELECT 1;", dialect: null, tags: [], updatedAt: 0, builtIn: false },
  ] as never[];
  // Library snippets only (tier 1 has keyword templates of the same kind).
  const snippetLabels = (r: any) => r.suggestions.filter((s: any) => s.kind === fake.monaco.languages.CompletionItemKind.Snippet && (s.detail ?? "").endsWith("snippet)")).map((s: any) => s.label.label).sort();

  it("offers the tab dialect's snippets (and dialect-free ones) as Monaco snippets", () => {
    vi.useFakeTimers();
    useSnippets.setState({ loaded: true, snippets: lib });
    const ms = doc("tsql", "sel");
    const r = completion("tsql").provideCompletionItems(ms, pos(ms, 3));
    expect(snippetLabels(r)).toEqual(["selany", "selt"]);
    const top = r.suggestions.find((s: any) => s.label.label === "selt");
    expect(top).toMatchObject({
      insertText: "SELECT TOP (${1:100}) *", insertTextRules: fake.monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
      sortText: "9selt", filterText: "selt", detail: "T-SQL top (built-in snippet)",
    });
    // A built-in surround is for a selection (Surround With); a snippet of the user's that takes one is offered here too.
    const around = { body: "IF ${1:x} $SELECTEDTEXT$", dialect: "tsql", tags: ["surround"], updatedAt: 0 };
    useSnippets.setState({ loaded: true, snippets: [...lib, { ...around, id: "w", title: "IF", prefix: "selif", builtIn: true }, { ...around, id: "m", title: "Mine", prefix: "selmine", builtIn: false }] as never[] });
    const more = completion("tsql").provideCompletionItems(ms, pos(ms, 3));
    expect(snippetLabels(more)).toEqual(["selany", "selmine", "selt"]);
    expect(more.suggestions.find((s: any) => s.label.label === "selmine").insertText).toBe("IF ${1:x} $0");
    useSnippets.setState({ loaded: true, snippets: lib });
    const pg = doc("pg", "sel");
    expect(snippetLabels(completion("pgsql").provideCompletionItems(pg, pos(pg, 3)))).toEqual(["selany", "sell"]);
  });

  it("offers no snippet after a qualifier or before a word is typed", () => {
    vi.useFakeTimers();
    useSnippets.setState({ loaded: true, snippets: lib });
    const q = doc("tsql", "select o.se from dbo.Orders o");
    expect(snippetLabels(completion("tsql").provideCompletionItems(q, pos(q, 11)))).toEqual([]);
    const blank = doc("tsql", "select ");
    expect(snippetLabels(completion("tsql").provideCompletionItems(blank, pos(blank, 7)))).toEqual([]);
  });

  it("offers no snippet where a new name is typed (an alias after AS) or inside an opened quote", () => {
    // Completion audit (low, tier 1): a snippet's body replaced an alias being typed, or landed inside `[sel…]`.
    vi.useFakeTimers();
    useSnippets.setState({ loaded: true, snippets: lib });
    for (const [text, lang, engine] of [
      ["select * from Orders AS sel", "tsql", "tsql"], ["select OrderId AS sel from Orders", "tsql", "tsql"],
      ["select * from [sel", "tsql", "tsql"], ['select * from "sel', "pgsql", "pg"],
    ] as const) {
      const m = doc(engine, text);
      const at = text.includes(" from Orders") && !text.endsWith("sel") ? text.indexOf(" from") : text.length;
      expect(snippetLabels(completion(lang).provideCompletionItems(m, pos(m, at))), text).toEqual([]);
    }
  });

  it("loads the library on first use and offers it once loaded", async () => {
    vi.useFakeTimers();
    useSnippets.setState({ loaded: false, snippets: [] });
    rpc.mockImplementation(async (m: string) => (m === "snippet.list" ? lib : []));
    const m = doc("tsql", "sel");
    expect(snippetLabels(completion("tsql").provideCompletionItems(m, pos(m, 3)))).toEqual([]);
    expect(rpc).toHaveBeenCalledWith("snippet.list");
    await vi.advanceTimersByTimeAsync(0);
    expect(snippetLabels(completion("tsql").provideCompletionItems(m, pos(m, 3)))).toEqual(["selany", "selt"]);
  });
});

describe("postfix completion (completion Phase 2 slice 6)", () => {
  const text = "SELECT OrderId.su FROM dbo.Orders", offset = "SELECT OrderId.su".length;
  const ask = (m: FakeModel) => completion("tsql").provideCompletionItems(m, pos(m, offset)).suggestions;
  const sum = (s: any[]) => s.find((i) => i.label.label === "sum" && i.additionalTextEdits);
  const open = (m: FakeModel) => {
    const editor = new FakeEditor(null, {});
    Object.assign(editor, { model: m, suggestVisible: false, focus: true, position: m.getPositionAt(offset) });
    fake.created.push(editor);
    return editor;
  };
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => { fake.created.length = 0; });

  it("waits for the sidecar's names, then replaces the operand and its dot", async () => {
    const m = doc("tsql", text, "postfix1");
    const editor = open(m);
    rpc.mockResolvedValue([]); // nothing the sidecar knows either: the list opens for the postfix words
    expect(sum(ask(m))).toBeUndefined();
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
    const row = sum(ask(m));
    expect(row).toMatchObject({ insertText: "SUM(OrderId)", filterText: "susum", kind: fake.monaco.languages.CompletionItemKind.Snippet });
    expect(row.label.description).toBe("SUM(OrderId)");
    const [edit] = row.additionalTextEdits;
    expect(edit.text).toBe("");
    expect(edit.range).toMatchObject({ startLineNumber: 1, startColumn: 8, endLineNumber: 1, endColumn: 16 });
    expect(row.range.insert).toMatchObject({ startColumn: 16, endColumn: 18 });
    expect(row.sortText > "9").toBe(true); // below every tier-1, tier-2 and library row
  });

  it("without deep completions there is no answer to wait for; the setting turns it off", () => {
    useSettings.setState({ tier2: false });
    const m = doc("tsql", text, "postfix2");
    expect(sum(ask(m))).toBeDefined();
    useSettings.setState({ postfixCompletion: false });
    expect(sum(ask(m))).toBeUndefined();
    useSettings.setState({ postfixCompletion: true });
  });

  it("several cursors: no postfix words, since the operand before the first is not the others'", () => {
    useSettings.setState({ tier2: false });
    const m = doc("tsql", text, "postfix4");
    const editor = open(m);
    editor.selections = 2;
    expect(sum(ask(m))).toBeUndefined();
    editor.selections = 1;
    expect(sum(ask(m))).toBeDefined();
  });

  it("a request the sidecar fails does not keep them away, and is not repeated by itself", async () => {
    const m = doc("tsql", text, "postfix5");
    const editor = open(m);
    rpc.mockRejectedValue(new Error("sidecar restarting"));
    expect(sum(ask(m))).toBeUndefined();
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
    expect(sum(ask(m))).toBeDefined();
    await vi.advanceTimersByTimeAsync(500); // asked again for the word, failed again: the open list is left alone
    expect(editor.triggered).toHaveLength(1);
  });

  it("a call over two lines keeps its own indentation", () => {
    const sql = "SELECT ROUND(OrderId,\n  2).sum";
    const m = doc("tsql", sql, "postfix3");
    const row = sum(completion("tsql").provideCompletionItems(m, pos(m, sql.length)).suggestions);
    const rule = fake.monaco.languages.CompletionItemInsertTextRule as Record<string, number>;
    expect(row.insertTextRules).toBe(rule.InsertAsSnippet | rule.KeepWhitespace);
    expect(row.additionalTextEdits[0].range).toMatchObject({ startLineNumber: 1, startColumn: 8, endLineNumber: 2, endColumn: 6 });
  });
});

it("a join through a third table goes before the one being written, with one cursor only (completion Phase 2 slice 3)", () => {
  useSettings.setState({ tier2: false });
  const table = (id: number, name: string, columns: string[]) => ({ id, schema: "shop", name, kind: "table" as const,
    columns: columns.map((c, i) => ({ name: c.replace("*", ""), type: "bigint", nullable: true, identity: false, computed: false, pk: c.endsWith("*"), ordinal: i + 1 })) });
  const sql = "SELECT * FROM users u\nJOIN roles r ON ";
  const m = mysqlDoc(sql);
  const key = snapKey("my", "shop"), e = useSnapshots.getState().entries[key];
  const index = buildSchemaIndex({ profileId: "my", database: "shop", status: "fresh", objects: [table(1, "users", ["id*"]), table(2, "user_roles", ["user_id*", "role_id*"]), table(3, "roles", ["id*"])],
    fks: [{ name: "a", parent: 2, referenced: 1, columns: [{ parent: "user_id", referenced: "id" }] }, { name: "b", parent: 2, referenced: 3, columns: [{ parent: "role_id", referenced: "id" }] }] }, "mySql", ["shop"]);
  useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { ...e, index, version: e.version + 1 } } });
  const editor = new FakeEditor(null, {});
  Object.assign(editor, { model: m });
  fake.created.push(editor);
  const through = () => completion(DIALECTS.mySql.language).provideCompletionItems(m, pos(m, sql.length)).suggestions.find((s: any) => s.label.label === "through user_roles");
  const row = through();
  expect(row.insertText).toBe("user_roles ${1:ur} ON u.id = ${1:ur}.user_id\nJOIN roles r ON ${1:ur}.role_id = r.id");
  expect(row.additionalTextEdits).toEqual([{ text: "", range: expect.objectContaining({ startLineNumber: 2, startColumn: 6, endLineNumber: 2, endColumn: 17 }) }]);
  editor.selections = 2;
  expect(through()).toBeUndefined();
  fake.created.length = 0;
});

it("a column of a table not in the query brings its FROM or JOIN, the cursor behind the column, with one cursor only (completion Phase 2 slice 4)", () => {
  useSettings.setState({ tier2: false });
  const table = (id: number, name: string, columns: string[]) => ({ id, schema: "shop", name, kind: "table" as const,
    columns: columns.map((c, i) => ({ name: c.replace("*", ""), type: "bigint", nullable: true, identity: false, computed: false, pk: c.endsWith("*"), ordinal: i + 1 })) });
  const index = buildSchemaIndex({ profileId: "my", database: "shop", status: "fresh", objects: [table(1, "customers", ["id*", "full_name"]), table(2, "orders", ["id*", "customer_id"])],
    fks: [{ name: "a", parent: 2, referenced: 1, columns: [{ parent: "customer_id", referenced: "id" }] }] }, "mySql", ["shop"]);
  const ask = (sql: string, cursors = 1) => {
    const at = sql.indexOf("|"), m = mysqlDoc(sql.replace("|", ""));
    const key = snapKey("my", "shop"), e = useSnapshots.getState().entries[key];
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { ...e, index, version: e.version + 1 } } });
    const editor = new FakeEditor(null, {});
    Object.assign(editor, { model: m, selections: cursors });
    fake.created.push(editor);
    return completion(DIALECTS.mySql.language).provideCompletionItems(m, pos(m, at)).suggestions.find((s: any) => s.label.label === "full_name — customers");
  };
  const rule = fake.monaco.languages.CompletionItemInsertTextRule as Record<string, number>;
  // Right behind the word: one edit, the cursor between the column and the FROM.
  const from = ask("SELECT full|");
  expect(from).toMatchObject({ insertText: "cus.full_name$0 FROM customers cus", insertTextRules: rule.InsertAsSnippet | rule.KeepWhitespace });
  expect(from.additionalTextEdits).toBeUndefined();
  // Further on: a second edit of the same undo step.
  const join = ask("SELECT full|, 1\nFROM orders o\nWHERE o.id = 1");
  expect(join.insertText).toBe("cus.full_name");
  expect(join.additionalTextEdits).toEqual([{ text: "\nLEFT JOIN customers cus ON o.customer_id = cus.id", range: expect.objectContaining({ startLineNumber: 2, startColumn: 14, endLineNumber: 2, endColumn: 14 }) }]);
  expect(ask("SELECT full|", 2)).toBeUndefined();
  useSettings.setState({ foreignColumns: false });
  expect(ask("SELECT full|")).toBeUndefined();
  useSettings.setState({ foreignColumns: true });
  fake.created.length = 0;
});

it("a list of nothing but guesses starts with a row that inserts nothing, and Tab takes none of them (completion Phase 2 slice 4 review)", () => {
  useSettings.setState({ tier2: false });
  const table = (id: number, name: string, columns: string[]) => ({ id, schema: "shop", name, kind: "table" as const,
    columns: columns.map((c, i) => ({ name: c, type: "bigint", nullable: false, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })) });
  const index = buildSchemaIndex({ profileId: "my", database: "shop", status: "fresh", fks: [], objects: [table(1, "customers", ["id", "region_name"]), table(2, "shops", ["id", "region_name"])] }, "mySql", ["shop"]);
  const editor = new FakeEditor(null, {});
  fake.created.push(editor);
  const ask = (sql: string, manual = false) => {
    const m = mysqlDoc(sql), key = snapKey("my", "shop"), e = useSnapshots.getState().entries[key];
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { ...e, index, version: e.version + 1 } } });
    Object.assign(editor, { model: m, suggestVisible: true, suggestManual: manual, focus: true });
    editor.triggered.length = 0;
    const { suggestions } = completion(DIALECTS.mySql.language).provideCompletionItems(m, pos(m, sql.length));
    P.acceptTopSuggestion(editor as never);
    return { first: [...suggestions].sort((a: any, b: any) => (a.sortText < b.sortText ? -1 : 1))[0], guesses: suggestions.filter((s: any) => / — /.test(s.label.label)).length, tab: editor.triggered.map((t) => t.split(":")[1]) };
  };
  const two = ask("SELECT regi");
  expect([two.first.label.label, two.first.insertText, two.guesses, two.tab]).toEqual(["Columns of tables not in the query", "regi", 2, ["hideSuggestWidget", "tab"]]);
  // An alias says the table: its column is first, and Tab takes it. Ctrl+Space asked for the guesses: no row above them.
  expect(ask("SELECT c.regi")).toMatchObject({ first: { label: { label: "region_name — customers" } }, tab: ["focusAndAcceptSuggestion"] });
  expect(ask("SELECT regi", true).first.label.label).toContain("region_name");
  fake.created.length = 0;
});

describe("completion provider: merge, quoting, trigger and range (review regressions)", () => {
  // dbo.Events has columns named like a function (Count) and a reserved word (User).
  const EVENTS = { id: 950, schema: "dbo", name: "Events", kind: "table", columns: [
    { name: "Count", type: "int", nullable: false, identity: false, computed: false, pk: false, ordinal: 1 },
    { name: "User", type: "nvarchar(50)", nullable: true, identity: false, computed: false, pk: false, ordinal: 2 },
  ] };
  let version = 100;
  function eventsDoc(text: string) {
    const m = doc("tsql", text);
    const idx = { ...IDX, objects: [...IDX.objects, EVENTS as never], byName: new Map(IDX.byName), byQualified: new Map(IDX.byQualified), byId: new Map(IDX.byId) };
    idx.byName.set("events", [EVENTS as never]); idx.byQualified.set("dbo.events", EVENTS as never); idx.byId.set(950, EVENTS as never);
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "fresh", index: idx as never, version: ++version } } });
    return m;
  }
  const labelOf = (s: any) => (typeof s.label === "string" ? s.label : s.label.label);

  it("keeps a column and a function of the same name (Count and COUNT) as two items", () => {
    vi.useFakeTimers();
    const text = "SELECT Cou FROM dbo.Events";
    const m = eventsDoc(text);
    const r = completion("tsql").provideCompletionItems(m, pos(m, "SELECT Cou".length));
    const count = r.suggestions.filter((s: any) => labelOf(s).toLowerCase() === "count");
    expect(count.map((s: any) => s.kind).sort()).toEqual([4, 6]); // Field and Function
  });

  it("a tier-2 answer never drops tier 1's quoting of a reserved-word column", async () => {
    vi.useFakeTimers();
    const text = "SELECT Us FROM dbo.Events";
    const m = eventsDoc(text);
    const at = pos(m, "SELECT Us".length);
    const first = completion("tsql").provideCompletionItems(m, at).suggestions.find((s: any) => labelOf(s) === "User");
    expect(first.insertText).toBe("[User]");
    rpc.mockResolvedValue([{ label: "User", kind: "column", detail: "nvarchar(50) NULL", isSnippet: false }]);
    await vi.advanceTimersByTimeAsync(130);
    const after = completion("tsql").provideCompletionItems(m, at).suggestions.find((s: any) => labelOf(s) === "User");
    expect(after.insertText).toBe("[User]");
    expect(after.detail).toBe("nvarchar(50) NULL");
  });

  // Owner report 2026-12-14: `SELECT * FROM saas.empEmployeeBasicInfo ebi WHERE ` + space showed nothing. Such a list
  // has no focused row now (editors.ts selectionMode "never"), so Enter still starts a new line.
  it("a typed space opens the list where an object name comes next or an expression starts, not after an operand", () => {
    vi.useFakeTimers();
    const space = { triggerKind: 1, triggerCharacter: " " };
    const comma = { triggerKind: 1, triggerCharacter: "," };
    const cases: [string, any, boolean][] = [
      ["select * from ", space, true],
      ["select * from dbo.Orders o join ", space, true],
      ["select * from dbo.Orders o ", space, false],
      ["select * from dbo.Orders o where o.OrderId = 1 and ", space, true],
      ["select * from dbo.Orders o where ", space, true],
      ["select * from dbo.Orders o where o.OrderId ", space, false],
      ["select o.OrderId, ", space, true],
      ["select o.OrderId, ", comma, false], // the comma itself: the space after it opens the list
      ["select * from dbo.Orders o ", { triggerKind: 0 }, true], // Ctrl+Space
    ];
    for (const [text, trigger, shown] of cases) {
      const m = doc("tsql", text);
      const r = completion("tsql").provideCompletionItems(m, pos(m, text.length), trigger);
      expect(r.suggestions.length > 0, `${text} ${JSON.stringify(trigger)}`).toBe(shown);
    }
  });

  it("the list a space opens after WHERE holds the table's columns, through its alias", () => {
    vi.useFakeTimers();
    const text = "SELECT * FROM dbo.Orders o WHERE ";
    const m = doc("tsql", text);
    const r = completion("tsql").provideCompletionItems(m, pos(m, text.length), { triggerKind: 1, triggerCharacter: " " });
    expect(r.suggestions.map(labelOf)).toContain("o.OrderId");
  });

  describe("a typed space opens the list where an expression starts, on every dialect", () => {
    const space = { triggerKind: 1, triggerCharacter: " " } as any;
    /** The caret is at `|` when the text has one, at the end otherwise. */
    const opens = (d: string, sql: string) => {
      const at = sql.includes("|") ? sql.indexOf("|") : sql.length;
      const text = sql.replace("|", "");
      const c = scan(text, at, d as never);
      if (c.inStringOrComment || c.inNumber) return false;
      return P.wantsList(space, c, () => (c.body ? expressionStartsAt(c.body.text, at - c.body.base, d as never) : expressionStartsAt(text, at, d as never)));
    };
    const from = "select * from saas.empEmployeeBasicInfo ebi";
    const OPEN = [
      `${from} where `, `${from} where ebi.EmployeeId = 1 and `, `${from} where ebi.EmployeeId = 1 or `, `${from} where not `,
      `${from} join saas.Department d on `, `${from} order by `, `${from} group by `, `${from} group by ebi.DepartmentId having `,
      `${from} where ebi.EmployeeId = `, `${from} where ebi.EmployeeId <> `, `${from} where ebi.EmployeeId between `,
      `${from} where ebi.EmployeeId in ( `, `${from} order by ebi.FirstName, `,
      "select ", "select distinct ", "select ebi.EmployeeId, ", "select case when ", "select case when 1 = 1 then ",
      "select count( ", "select ebi.EmployeeId + ",
      // At the end of the line's text: a closing bracket, comma or semicolon, a comment, or the next line may follow.
      "select count( |)", `${from} where |;`, `${from} where | -- why`, `${from} where |\n  and ebi.Age > 1`,
      "select distinct ", "select count(distinct ",
    ];
    const CLOSED = [
      `${from} `, `${from} where ebi.EmployeeId `, `${from} where ebi.EmployeeId is `, `${from} where ebi.EmployeeId not `,
      "select * ", `${from} where ebi.FirstName = 'Ab `, `${from} -- note `, `${from} order by ebi.FirstName `,
      "select ebi.Case ", // a column named like a keyword, after a qualifier
      // Review 2026-12-14: a space typed in the middle of a line; accepting would replace the next word.
      "select ebi.FirstName, |ebi.LastName from saas.empEmployeeBasicInfo ebi", `${from} where ebi.EmployeeId = |1`,
      `${from} where ebi.EmployeeId = 1 and |ebi.Age > 1`,
      `${from} where ebi.EmployeeId is distinct `,
    ];
    // Statements of one table have no alias, OR, BETWEEN, CASE or join to open a list after: their own places are below.
    const SQL = DIALECT_LIST.filter((d) => d !== "cql");
    it("CQL: a space opens the list where a name goes; not for a word, nor for a literal", () => {
      for (const text of ["select ", "select distinct ", "select a, ", "select count( ", "select * from ", "select * from t where ", "select * from t where a = 1 and ", "select * from t order by ", "update t set ",
        "insert into t ( ", "delete from t where |;", "begin batch update "]) expect(opens("cql", text), text).toBe(true);
      for (const text of ["select * ", "select a ", "select * from t ", "select * from t where a ", "select * from t where a = ", "select * from t where a in ( ", "select * from t where a = 1 ", "select * from t order by a ",
        "insert into t (a) values ( ", "update t set a = 'x ", "select a as ", "create table t (a "]) expect(opens("cql", text), text).toBe(text === "create table t (a ");
    });
    for (const d of SQL) {
      it(d, () => {
        for (const text of OPEN) expect(opens(d, text), `${d}: ${JSON.stringify(text)}`).toBe(true);
        for (const text of CLOSED) expect(opens(d, text), `${d}: ${JSON.stringify(text)}`).toBe(false);
      });
    }
    it("dialect words: T-SQL TOP", () => {
      expect(opens("tsql", "select top 10 ")).toBe(true);
      expect(opens("tsql", "select top (10) ")).toBe(true);
      expect(opens("tsql", "select top 10 ebi.EmployeeId ")).toBe(false);
      expect(opens("tsql", "select top (@n) ")).toBe(true); // OPEN-ITEMS 2026-12-14 (9)
      expect(opens("tsql", "select top (@n) ebi.EmployeeId ")).toBe(false);
    });

    // OPEN-ITEMS 2026-12-14 (7): THEN / ELSE open a list inside a CASE expression only; a statement or a MERGE clause
    // comes after the others. Every dialect that has them.
    it.each(SQL)("%s: THEN / ELSE inside a CASE open a list; after IF … THEN, a statement-level ELSE or MERGE's WHEN … THEN none", (d) => {
      for (const text of [
        "select case when a = 1 then ", "select case when a = 1 then 1 else ", "select case a when 1 then ",
        "select case when a = 1 then case when b = 2 then ", "select case when (a) = 1 then ",
        "select case when exists (select 1 from t where t.x = case when 1 = 1 then 1 else 0 end) then ",
        "select case when a = 1 then 1 else case when b = 2 then 2 else ",
        "select x, case when a in (1, 2) then ",
      ]) expect(opens(d, text), `${d}: ${text}`).toBe(true);
      for (const text of [
        "merge into t using s on t.id = s.id when matched then ", "merge into t using s on (case when 1 = 1 then 1 end) = s.id when not matched then ",
        "if a = 1 then ", "begin if a = 1 then x := 1; else ", "if a = 1 then select 1; end if; if b = 2 then ",
        "select case when a = 1 then 1 end; if b = 2 then ",
      ]) expect(opens(d, text), `${d}: ${text}`).toBe(false);
    });
    it.each(["pg", "mySql", "oracle"] as const)("%s: a procedure's CASE statement takes statements after THEN / ELSE", (d) => {
      expect(opens(d, "begin case when a = 1 then ")).toBe(false);
      expect(opens(d, "begin x := 1; case v when 1 then y := 2; else ")).toBe(false);
      if (d === "mySql") expect(opens(d, "begin repeat case when a = 1 then ")).toBe(false);
      expect(opens(d, "begin return case when a = 1 then ")).toBe(true);
    });
    it("T-SQL: an IF … ELSE without semicolons opens no list after ELSE, a CASE inside it does", () => {
      expect(opens("tsql", "if @a = 1 select 1 else ")).toBe(false);
      expect(opens("tsql", "if @a = 1 begin select 1 end else ")).toBe(false);
      expect(opens("tsql", "if @a = 1 select case when @b = 1 then ")).toBe(true);
    });
    it.each(["pg", "cockroachDb", "duckDb"] as const)("%s: SELECT DISTINCT ON ( comes next: no list", (d) => {
      expect(opens(d, "select distinct on ")).toBe(false);
      expect(opens(d, "select distinct on (a) ")).toBe(false);
      expect(opens(d, "select distinct on (")).toBe(true);
    });
    it("T-SQL: a DECLARE default opens no list (its top row was the variable itself)", () => {
      for (const text of ["declare @x int = ", "declare @x as int = ", "declare @a int = 1, @x varchar(10) = ", "declare @a int = (select max(x) from t), @x int = "]) {
        expect(opens("tsql", text), text).toBe(false);
      }
      for (const text of ["set @x = ", "select @x = ", "update t set a = ", "declare @a int; set @a = ", "select * from t where a = "]) {
        expect(opens("tsql", text), text).toBe(true);
      }
    });
    // OPEN-ITEMS 2026-12-14 (9): a keyword comes next after these, never a column.
    it.each(SQL)("%s: no list after OVER (, ROWS / RANGE BETWEEN, a foreign key's REFERENCES … ON, ON CONFLICT (", (d) => {
      for (const text of [
        "select row_number() over ( ", "select sum(a) over (order by a rows between ", "select sum(a) over (order by a range between ",
        "create table t (a int references u(b) on ", "create table t (a int, foreign key (a) references s.u (b) on ", "create table t (a int references u on ", "create table t (a int references u (b) match full on ",
        "insert into t (a) values (1) on conflict ( ",
      ]) expect(opens(d, text), `${d}: ${text}`).toBe(false);
      // Still: BETWEEN in a condition, ON in a join, a call's or a list's parenthesis.
      for (const text of ["select * from t where a between ", "select * from t join u on ", "select count( ", "select * from t where a in ( "]) {
        expect(opens(d, text), `${d}: ${text}`).toBe(true);
      }
    });
    it("dialect operators after which an operand comes: MySQL && and :=, Oracle ^=, T-SQL !< !> += -=", () => {
      for (const [d, text] of [
        ["mySql", "select * from t where a = 1 && "], ["mySql", "set @x := "], ["mySql", "select @x := "],
        ["oracle", "select * from t where a ^= "],
        ["tsql", "select * from t where a !< "], ["tsql", "select * from t where a !> "], ["tsql", "set @x += "], ["tsql", "set @x -= "],
      ] as const) expect(opens(d, text), `${d}: ${text}`).toBe(true);
    });
    it.each(SQL)("%s: SELECT ALL starts the select list (like SELECT DISTINCT)", (d) => {
      expect(opens(d, "select all ")).toBe(true);
      expect(opens(d, "select a, all ")).toBe(false); // ALL after anything but SELECT or ( is no select-list start
    });
    // The scanner reads these clauses as WHERE (scanner.ts): through the provider a space after them lists the FROM
    // item's columns, not the tables (OPEN-ITEMS 2026-12-14 (8)).
    it.each([
      ["duckDb", "select a from t x qualify "],
      ["clickHouse", "select a from t x prewhere "],
      ["clickHouse", "select a from t x qualify "],
      ["oracle", "select * from t x start with "],
      ["oracle", "select * from t x start with x.a is null connect by "],
    ] as const)("%s: a space after the dialect's row filter lists the columns, not the tables: %s", (dialect, text) => {
      vi.useFakeTimers();
      const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
      const tabId = `rowfilter-${dialect}-${++seq}`;
      useProfiles.setState({ profiles: [{ id: "rf", engine, environment: "dev" } as never] });
      useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "rf", database: "d" } as never } });
      const m = new FakeModel(text, DIALECTS[dialect].language, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
      m.tabId = tabId;
      const N = (name: string) => (dialect === "oracle" ? name.toUpperCase() : name); // as the catalog spells an unquoted name
      const col = (name: string, ordinal: number) => ({ name: N(name), type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal });
      const idx = buildSchemaIndex({ profileId: "rf", database: "d", status: "fresh", fks: [], objects: [
        { id: 1, schema: N("s"), name: N("t"), kind: "table", columns: [col("a", 1), col("b", 2)] }] }, dialect, ["s"]);
      useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("rf", "d")]: { key: snapKey("rf", "d"), profileId: "rf", database: "d", status: "fresh", index: idx, version: 1 } } });
      try {
        const r = completion(DIALECTS[dialect].language).provideCompletionItems(m, pos(m, text.length), space);
        const kinds = r.suggestions.map((s: any) => s.kind);
        expect(kinds).toContain(fake.monaco.languages.CompletionItemKind.Field);
        expect(kinds).not.toContain(fake.monaco.languages.CompletionItemKind.Struct);
      } finally {
        useProfiles.setState({ profiles: [] });
      }
    });
    it("dialect words on the tokens: Oracle CONNECT BY / START WITH, ClickHouse PREWHERE, DuckDB QUALIFY", () => {
      const starts = (d: string, text: string) => expressionStartsAt(text, text.length, d as never);
      expect(starts("oracle", "select * from emp start with ")).toBe(true);
      expect(starts("oracle", "select * from emp start with mgr is null connect by ")).toBe(true);
      expect(starts("clickHouse", "select * from t prewhere ")).toBe(true);
      expect(starts("duckDb", "select a, row_number() over (order by a) rn from t qualify ")).toBe(true);
      expect(starts("oracle", "select * from emp with ")).toBe(false);
    });
    it("inside a PostgreSQL $$ body, on the body's own tokens", () => {
      expect(opens("pg", "DO $$ BEGIN PERFORM 1 FROM orders o WHERE ")).toBe(true);
      expect(opens("pg", "DO $$ BEGIN PERFORM 1 FROM orders o WHERE o.id ")).toBe(false);
    });
  });

  it("a decimal point opens no list, so the next Enter cannot turn 1.5 into 1.5CustomerId (audit H8)", () => {
    vi.useFakeTimers();
    const dot = { triggerKind: 1, triggerCharacter: "." };
    for (const [engine, text] of [["tsql", "select * from dbo.Orders where TotalAmount > 1."], ["tsql", "select * from dbo.Orders where TotalAmount > 1.5"],
      ["pg", "select * from orders where total > 1."]] as const) {
      const m = doc(engine, text);
      expect(completion(CONF[engine].lang).provideCompletionItems(m, pos(m, text.length), dot).suggestions, text).toEqual([]);
    }
    // Still: a qualifier's dot lists its columns.
    const q = "select * from dbo.Orders o where o.";
    const m = doc("tsql", q);
    expect(completion("tsql").provideCompletionItems(m, pos(m, q.length), dot).suggestions.length).toBeGreaterThan(0);
  });

  it("documentation past the first rows is built when Monaco shows the item (resolveCompletionItem, audit H9)", async () => {
    vi.useFakeTimers();
    const { buildSchemaIndex } = await import("../completion/schemaIndex");
    const objects = Array.from({ length: 120 }, (_, k) => ({
      id: 1000 + k, schema: "dbo", name: `Big${k}`, kind: "table" as const,
      columns: [{ name: "id", type: "int", nullable: false, identity: false, computed: false, pk: true, ordinal: 1 }],
    }));
    const big = buildSchemaIndex({ profileId: "p1", database: "SalesDB", status: "fresh", objects, fks: [] }, "tsql", ["SalesDB"]);
    const text = "select * from Big";
    const m = doc("tsql", text);
    const key = snapKey("p1", "SalesDB");
    const before = useSnapshots.getState().entries[key];
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { ...before, index: big } } });
    try {
      const r = completion("tsql").provideCompletionItems(m, pos(m, text.length));
      const bigs = r.suggestions.filter((s: any) => String(s.label.label).startsWith("Big"));
      expect(bigs.length).toBe(120);
      expect(bigs.filter((s: any) => s.documentation).length).toBeGreaterThan(0); // the first rows: built
      const late = bigs.find((s: any) => !s.documentation);
      expect(late).toBeDefined();
      expect(completion("tsql").resolveCompletionItem(late).documentation.value).toContain("| Column |");
      // An item with nothing to build is returned as it is.
      expect(P.resolveCompletionItem({ label: "x", insertText: "x", kind: 0 } as any).documentation).toBeUndefined();
    } finally {
      useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: before } });
    }
  });

  // OPEN-ITEMS 2026-12-08 (2): with the details pane open Monaco's list label (getAriaLabel) appends the focused item's
  // raw documentation, so a screen reader read a table as "| Column | Type | Nullability | |:---|…".
  it("with a screen reader on, the focused item's documentation is plain text (no table pipes or marks read aloud)", () => {
    vi.useFakeTimers();
    const text = "select * from dbo.Ord";
    const m = doc("tsql", text);
    const ed = new FakeEditor(null, {});
    ed.model = m;
    ed.focus = true;
    fake.created.push(ed);
    const E = fake.monaco.editor as any;
    E.EditorOption = { accessibilitySupport: 2 };
    E.AccessibilitySupport = { Enabled: 2 };
    let support = 2;
    (ed as any).getOption = (o: number) => (o === 2 ? support : undefined);
    try {
      const orders = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => s.label.label === "Orders");
      expect(orders.documentation.value).toContain("| Column |"); // markdown for the pane until Monaco focuses it
      const plain = P.resolveCompletionItem(orders).documentation;
      expect(typeof plain).toBe("string");
      expect(plain).toContain("OrderId");
      for (const mark of ["|", "**", "`", ":---", "\\"]) expect(plain, mark).not.toContain(mark);
      // Without a screen reader the pane keeps its table.
      support = 1;
      const again = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => s.label.label === "Orders");
      expect((P.resolveCompletionItem(again).documentation as { value: string }).value).toContain("| Column |");
    } finally {
      delete E.EditorOption;
      delete E.AccessibilitySupport;
      fake.created.length = 0;
    }
  });

  it("[ triggers completion only where [x] is a delimited name (SQL Server, SQLite) (audit H8)", () => {
    expect(completion("tsql").triggerCharacters).toContain("[");
    expect(completion("sqlite").triggerCharacters).toContain("[");
    for (const lang of ["pgsql", "mysql", "duckdb", "oracle"]) expect(completion(lang).triggerCharacters, lang).not.toContain("[");
  });

  it("accepting inside a word replaces the whole word", () => {
    vi.useFakeTimers();
    const text = "select * from dbo.Orders o where o.Cust";
    const m = doc("tsql", text + "omerId = 1");
    const r = completion("tsql").provideCompletionItems(m, pos(m, text.length));
    const item = r.suggestions.find((s: any) => labelOf(s) === "CustomerId");
    const full = text + "omerId = 1";
    const out = full.slice(0, item.range.replace.startColumn - 1) + item.insertText + full.slice(item.range.replace.endColumn - 1);
    expect(out).toBe("select * from dbo.Orders o where o.CustomerId = 1");
    expect(item.range.insert.endColumn).toBe(text.length + 1);
  });

  it("an opened bracket is replaced, closing bracket included, by the bracketed name", () => {
    vi.useFakeTimers();
    for (const text of ["select * from [Order D", "select * from [Order D]"]) {
      const m = doc("tsql", text);
      const caret = "select * from [Order D".length;
      const item = completion("tsql").provideCompletionItems(m, pos(m, caret)).suggestions.find((s: any) => labelOf(s) === "Order Details");
      const out = text.slice(0, item.range.replace.startColumn - 1) + item.insertText + text.slice(item.range.replace.endColumn - 1);
      expect(out.startsWith("select * from [Order Details]")).toBe(true);
      expect(out).not.toContain("]]");
      expect(item.filterText.startsWith("[")).toBe(true);
    }
  });
});

// Regression: Enter in the editor did nothing. Monaco's Enter accepted a list item equal to what was typed (the
// "Loading schema…" row, a keyword typed in full), and a late tier-2 answer re-opened the list after Escape or on the
// next line, so the next Enter went to that list too.
describe("Enter always reaches the editor: no list opened from code takes it", () => {
  const DO = { pg: "DO $$ DECLARE v_enter_total numeric; BEGIN v_enter", item: { label: "v_enter_total", kind: "variable", detail: "numeric", isSnippet: false } };
  function setup() {
    vi.useFakeTimers();
    const m = doc("pg", DO.pg);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.focus = true;
    editor.position = m.getPositionAt(DO.pg.length);
    fake.created.push(editor);
    hooks.created.forEach((l) => l(editor));
    rpc.mockResolvedValue([DO.item]);
    return { m, editor };
  }
  afterEach(() => { fake.created.length = 0; });

  it("a list re-opened or refreshed from code is an auto list (smart Enter applies)", async () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
    expect(editor.triggerArgs).toEqual([{ auto: true }]);
  });

  it("a schema arriving refreshes an open list in place, keeping it an auto list (L277: not through the refused action)", () => {
    const { editor } = setup();
    editor.suggestVisible = true;
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries } });
    expect(editor.triggered).toContain("suggestModel:trigger");
    expect(editor.refused).toEqual([]);
    expect(editor.triggerArgs.every((a) => JSON.stringify(a) === JSON.stringify({ auto: true, retrigger: true }))).toBe(true);
  });

  it("a schema arriving refreshes an open Ctrl+Space list in place and keeps it a Ctrl+Space list", () => {
    const { editor } = setup();
    editor.suggestVisible = true;
    editor.suggestManual = true;
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries } });
    expect(editor.triggered).toContain("suggestModel:trigger");
    expect(editor.triggerArgs.every((a) => JSON.stringify(a) === JSON.stringify({ auto: false, retrigger: true }))).toBe(true);
  });

  it("tier 2 does not open a list after the user pressed Escape", async () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    editor.pressKey(fake.monaco.KeyCode.Escape);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.anything());
    expect(editor.triggered).toEqual([]);
  });

  it("tier 2 does not open a list on the next line when Enter was typed meanwhile", async () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    m.setValue(DO.pg + "\n");
    editor.position = m.getPositionAt(m.text.length);
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual([]);
  });

  it("tier 2 still opens the list while the user keeps typing the same word", async () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    m.setValue(DO.pg + "_t");
    editor.position = m.getPositionAt(m.text.length);
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
  });

  // Completion audit (low, was Suspected): Monaco re-focuses the first row of a list re-opened from code, so an answer
  // arriving after the user moved the selection made Enter accept another item than the one they had picked.
  it("a late tier-2 answer leaves an open list alone once the user moved its selection", async () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    editor.suggestVisible = true;
    editor.pressKey(fake.monaco.KeyCode.DownArrow);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.anything());
    expect(editor.triggered).toEqual([]);
    // Kept for the next keystroke's list.
    const r = completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    expect(r.suggestions.some((s: any) => (s.label.label ?? s.label) === "v_enter_total")).toBe(true);
  });

  // smoke-ui 2026-12-15: Ctrl+Space focuses a row of a list that opened by itself; the late answer's refresh took the
  // focus away, so Enter started a new line instead of accepting the row.
  it("a late answer or a schema leaves an auto list alone once Ctrl+Space focused a row, and still refreshes a Ctrl+Space list", async () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    editor.suggestVisible = true;
    editor.suggestFocused = true;
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.anything());
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries } });
    expect(editor.triggered).toEqual([]);
    // Asked for with Ctrl+Space, its first row is focused by Monaco itself, again after a refresh.
    editor.suggestManual = true;
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries } });
    expect(editor.triggered).toContain("suggestModel:trigger");
  });

  it("Tab accepts the top row of a list with no focused row, through one global keybinding rule", () => {
    P.installProviders(); // a second call adds nothing
    const calls = (fake.monaco.editor.addKeybindingRule as any).mock.calls;
    expect(calls).toHaveLength(1);
    expect(calls[0][0]).toEqual({
      keybinding: fake.monaco.KeyCode.Tab,
      command: "querithm.acceptTopSuggestion",
      // Review 2026-12-14: not inside a snippet with a next placeholder (Tab jumps there), not when Tab moves focus.
      when: "suggestWidgetVisible && !suggestWidgetHasFocusedSuggestion && textInputFocus && !hasNextTabstop && !editorTabMovesFocus",
    });
    expect(fake.commands["querithm.acceptTopSuggestion"]).toBeTypeOf("function");
  });

  it("the Tab command acts on the editor with text focus, a dialog's too", () => {
    const dialog = new FakeEditor(null, {});
    dialog.focus = true;
    dialog.suggestVisible = true;
    fake.created.push(dialog);
    try {
      fake.commands["querithm.acceptTopSuggestion"]();
      expect(dialog.triggered).toEqual(["keyboard:focusAndAcceptSuggestion"]);
    } finally {
      fake.created.splice(fake.created.indexOf(dialog), 1);
    }
  });

  it("Tab in a list that opened by itself accepts its top row", () => {
    const editor = new FakeEditor(null, {});
    editor.suggestVisible = true;
    P.acceptTopSuggestion(editor as never);
    expect(editor.triggered).toEqual(["keyboard:focusAndAcceptSuggestion"]);
  });

  // Review 2026-12-14: Monaco's focusAndAcceptSuggestion on a Ctrl+Space "Loading…" / "No suggestions." message (visible,
  // no row) closed it and swallowed the key, where Tab indented before.
  it("Tab on a Ctrl+Space list with no rows closes it and indents, as before", () => {
    const editor = new FakeEditor(null, {});
    editor.suggestVisible = true;
    editor.suggestManual = true;
    P.acceptTopSuggestion(editor as never);
    expect(editor.triggered).toEqual(["keyboard:hideSuggestWidget", "keyboard:tab"]);
    expect(() => P.acceptTopSuggestion(undefined)).not.toThrow();
  });

  // OPEN-ITEMS 2026-12-14 (7): on a tab whose schema is loading or disconnected, a space after WHERE opened a list whose
  // top row is the status row, and Tab took it (inserting nothing) where it indented before.
  it.each([["loading"], ["disconnected"]] as const)("Tab on an auto list topped by the schema status row (%s) closes it and indents", (state) => {
    vi.useFakeTimers();
    const text = "select * from dbo.Orders o where ";
    const m = doc("tsql", text);
    const key = snapKey("p1", "SalesDB");
    if (state === "loading") useSnapshots.setState({ entries: { [key]: { key, profileId: "p1", database: "SalesDB", status: "loading", version: 1 } } });
    else {
      useSnapshots.setState({ entries: {} });
      useConnections.setState({ disconnected: { p1: true } as never });
    }
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.suggestVisible = true;
    const r = completion("tsql").provideCompletionItems(m, pos(m, text.length), { triggerKind: 1, triggerCharacter: " " });
    expect(r.suggestions.some((s: any) => s.sortText === "!")).toBe(true);
    P.acceptTopSuggestion(editor as never);
    expect(editor.triggered).toEqual(["keyboard:hideSuggestWidget", "keyboard:tab"]);
    // Once the names are there the status row goes, and Tab takes the top row again.
    useConnections.setState({ disconnected: {} });
    useSnapshots.setState({ entries: { [key]: { key, profileId: "p1", database: "SalesDB", status: "fresh", index: IDX, version: 2 } } });
    completion("tsql").provideCompletionItems(m, pos(m, text.length), { triggerKind: 1, triggerCharacter: " " });
    editor.triggered.length = 0;
    P.acceptTopSuggestion(editor as never);
    expect(editor.triggered).toEqual(["keyboard:focusAndAcceptSuggestion"]);
  });

  it("a schema or row counts arriving leave an open list alone once the user moved its selection", () => {
    const { m, editor } = setup();
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    editor.suggestVisible = true;
    editor.pressKey(fake.monaco.KeyCode.PageDown);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries } });
    expect(editor.triggered).toEqual([]);
  });

  it("after typing again an answer refreshes the open list as before", async () => {
    const { m, editor } = setup();
    editor.suggestVisible = true;
    editor.pressKey(fake.monaco.KeyCode.UpArrow);
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length)); // a keystroke: Monaco asked for a new list
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual(["suggestModel:trigger"]);
  });

  // Regression (2026-12-15, found by smoke-ui): the request sent for `v` covers the longer word typed meanwhile. Tier 1
  // listed a few keywords for `v` and nothing for `v_enter`, so Monaco had closed the list by itself; the answer then
  // still went by `v`'s keywords, took the list for one the user had closed, and the variable was never offered.
  describe.each(DIALECT_LIST)("%s: an answer asked for with a shorter word", (dialect) => {
    const lang = DIALECTS[dialect].language;
    const item = { label: "s_zz_total", kind: "variable", detail: "numeric", isSnippet: false };
    /** Types each word after `where ` (Monaco asks for a list each time), does `then`, and lets the answer arrive. */
    async function typeOn(words: string[], then?: (editor: FakeEditor, m: FakeModel) => void) {
      P.resetTier2Cache();
      const { editor } = setup();
      rpc.mockResolvedValue([item]);
      const head = "select * from t where ";
      const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
      const tabId = `cover-${dialect}`;
      useProfiles.setState({ profiles: [{ id: "cov", engine, environment: "dev" } as never] });
      useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "cov", database: "d" } as never } });
      const m = new FakeModel(head, lang, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
      m.tabId = tabId;
      // `sum`: something of tier 1's for `s` and `su` in a dialect with no keyword there (CQL), and nothing for `s_zz`.
      const idx = buildSchemaIndex({ profileId: "cov", database: "d", status: "fresh", fks: [], objects: [
        { id: 1, schema: dialect === "cql" ? "d" : "x", name: "t", kind: "table", columns: ["id", "sum"].map((name, i) => ({ name, type: "int", nullable: false, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })) }] }, dialect, ["d"]);
      useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("cov", "d")]: { key: snapKey("cov", "d"), profileId: "cov", database: "d", status: "fresh", index: idx, version: 1 } } });
      editor.model = m;
      const listed: number[] = [];
      for (const w of words) {
        m.setValue(head + w);
        editor.position = m.getPositionAt(m.text.length);
        listed.push(completion(lang).provideCompletionItems(m, pos(m, m.text.length)).suggestions.length);
      }
      then?.(editor, m);
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(1);
      useProfiles.setState({ profiles: [] });
      return { editor, listed, m };
    }

    it("opens the list when the word typed since has nothing from tier 1", async () => {
      const { editor, listed } = await typeOn(["s", "s_", "s_zz"]);
      expect(listed[0]).toBeGreaterThan(0);
      expect(listed[2]).toBe(0);
      expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
    });

    it.each([";", ",", ")", "=", "\n", " "])("stays closed when %j was typed after the word", async (after) => {
      const { editor } = await typeOn(["s", "s_zz"], (e, m) => {
        m.setValue(m.text + after);
        e.position = m.getPositionAt(m.text.length);
      });
      expect(editor.triggered).toEqual([]);
    });

    it("stays closed when the cursor moved back into the word", async () => {
      const { editor } = await typeOn(["s", "s_zz"], (e, m) => { e.position = m.getPositionAt(m.text.length - 2); });
      expect(editor.triggered).toEqual([]);
    });

    it("opens the list over an older answer whose items do not match the word", async () => {
      const { editor, m } = await typeOn(["s"]); // answered: s_zz_total
      expect(editor.triggered).toEqual([]);
      rpc.mockResolvedValue([{ ...item, label: "w_qq_total" }]);
      m.setValue("select * from t where w_qq");
      editor.position = m.getPositionAt(m.text.length);
      useProfiles.setState({ profiles: [{ id: "cov", engine: ENGINE_LIST.find((e) => dialectOf(e) === dialect)!, environment: "dev" } as never] });
      const shown = completion(lang).provideCompletionItems(m, pos(m, m.text.length)).suggestions;
      expect(shown.map((x: any) => x.label.label ?? x.label)).toEqual(["s_zz_total"]); // Monaco filters it out
      await vi.advanceTimersByTimeAsync(130);
      expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
      useProfiles.setState({ profiles: [] });
    });

    it("stays closed after an accepted row that only Monaco's fuzzy filter kept from an older answer", async () => {
      const { editor, m } = await typeOn(["s_zz"]); // answered: s_zz_total
      editor.triggered.length = 0;
      useProfiles.setState({ profiles: [{ id: "cov", engine: ENGINE_LIST.find((e) => dialectOf(e) === dialect)!, environment: "dev" } as never] });
      const head = "select * from t where ";
      for (const w of ["s", "szl"]) {
        m.setValue(head + w);
        editor.position = m.getPositionAt(m.text.length);
        completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      }
      m.setValue(head + "s_zz_total"); // accepted with Tab: Monaco asks for nothing
      editor.position = m.getPositionAt(m.text.length);
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(2);
      expect(editor.triggered).toEqual([]);
      useProfiles.setState({ profiles: [] });
    });

    it("stays closed after an accepted row Monaco kept by a swapped pair of typed characters (a typo)", async () => {
      const { editor, m } = await typeOn(["s_zz"]); // answered: s_zz_total
      editor.triggered.length = 0;
      useProfiles.setState({ profiles: [{ id: "cov", engine: ENGINE_LIST.find((e) => dialectOf(e) === dialect)!, environment: "dev" } as never] });
      const head = "select * from t where ";
      for (const w of ["s", "stz"]) { // `stz`: Monaco's graceful filter tries `szt`, which s_zz_total holds in order
        m.setValue(head + w);
        editor.position = m.getPositionAt(m.text.length);
        completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      }
      m.setValue(head + "s_zz_total"); // accepted with Tab
      editor.position = m.getPositionAt(m.text.length);
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(2);
      expect(editor.triggered).toEqual([]);
      useProfiles.setState({ profiles: [] });
    });

    it("stays closed after Tab accepted a row the cache answered for the longer word while the shorter one was asked", async () => {
      const { editor, m } = await typeOn(["s_zz"]); // cached: s_zz_total for `s_zz`
      const profiles = [{ id: "cov", engine: ENGINE_LIST.find((e) => dialectOf(e) === dialect)!, environment: "dev" } as never];
      useProfiles.setState({ profiles });
      const head = "select * from t where ";
      // A newer answer at the same place for another word: what `s` and `s_` show meanwhile (none of it matches `s_`).
      rpc.mockResolvedValue([{ ...item, label: "w_qq_total" }]);
      m.setValue(head + "w");
      editor.position = m.getPositionAt(m.text.length);
      completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      await vi.advanceTimersByTimeAsync(130);
      editor.triggered.length = 0;
      rpc.mockResolvedValue([item]);
      for (const w of ["s", "s_", "s_zz"]) { // `s` is asked; `s_zz` is answered from the cache (no request)
        m.setValue(head + w);
        editor.position = m.getPositionAt(m.text.length);
        completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      }
      m.setValue(head + "s_zz_total"); // accepted with Tab before `s`'s answer
      editor.position = m.getPositionAt(m.text.length);
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(3);
      expect(editor.triggered).toEqual([]);
      useProfiles.setState({ profiles: [] });
    });

    it("stays closed while tier 1 still lists items for the word (the user closed or accepted that list), and after Escape", async () => {
      expect((await typeOn(["s", "su"])).editor.triggered).toEqual([]);
      fake.created.length = 0;
      P.cancelTier2();
      rpc.mockReset();
      expect((await typeOn(["s", "s_zz"], (e) => e.pressKey(fake.monaco.KeyCode.Escape))).editor.triggered).toEqual([]);
    });
  });

  it("an Escape before the request does not block the next word's list", async () => {
    const { m, editor } = setup();
    editor.pressKey(fake.monaco.KeyCode.Escape);
    completion("pgsql").provideCompletionItems(m, pos(m, DO.pg.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
  });

  it("cursorInWord: false off the word, before it, or with no cursor", () => {
    const m = doc("tsql", "select * from Ord\nx");
    const e = new FakeEditor(null, {});
    e.position = m.getPositionAt(17);
    expect(P.cursorInWord(e as never, m as never, 14, "ord")).toBe(true);
    expect(P.cursorInWord(e as never, m as never, 14, "orx")).toBe(false);
    e.position = m.getPositionAt(18);
    expect(P.cursorInWord(e as never, m as never, 14, "ord")).toBe(false);
    e.position = m.getPositionAt(10);
    expect(P.cursorInWord(e as never, m as never, 14, "ord")).toBe(false);
    e.position = null;
    expect(P.cursorInWord(e as never, m as never, 14, "ord")).toBe(false);
    const at = (text: string, typed: string, off = text.length) => {
      const q = doc("tsql", text);
      e.position = q.getPositionAt(off);
      return P.cursorInWord(e as never, q as never, 0, typed);
    };
    for (const [text, typed] of [["@v1", "@"], ["#tmp", "#t"], ["$1", "$"], ["[a-b", "[a"], ['"a-b', '"a'], ["`a-b", "`"], ["été", "é"], ["e\u0301te\u0301", "e"], ["নাম", "ন"], ["", ""]]) expect(at(text, typed), text).toBe(true);
    for (const [text, typed] of [["v1;", "v"], ["v1,", "v"], ["v1.x", "v"], ["[a]", "[a"], ['"a"', '"a']]) expect(at(text, typed), text).toBe(false);
    expect(at("v_zz", "v", 2)).toBe(false); // moved back into the word
    expect(at("vtotal", "v", 1)).toBe(true); // one character typed right before a word
  });

  it("holdsInOrder: the characters of the word in order, ignoring case, or with one neighbouring pair swapped as Monaco does", () => {
    for (const [label, word] of [["OrderDetail", "odl"], ["v_total", ""], ["V_Total", "v_t"], ["s_zz_total", "stz"], ["OrderDetail", "oerd"]]) {
      expect(P.holdsInOrder(label, word), `${label} ${word}`).toBe(true);
    }
    // Monaco swaps no pair in a word under three characters, never the first character, and one pair only.
    for (const [label, word] of [["OrderDetail", "ldo"], ["s_zz_total", "w_qq"], ["aa", "aaa"], ["", "a"], ["ab", "ba"], ["s_zz_total", "tsz"], ["abcd", "badc"]]) {
      expect(P.holdsInOrder(label, word), `${label} ${word}`).toBe(false);
    }
  });

  // L31: PostgreSQL / CockroachDB routine bodies, the two places that said wrongly whether a list showed.
  describe.each(["pg", "cockroachDb"] as const)("%s routine bodies: what shows before the late answer", (dialect) => {
    const lang = DIALECTS[dialect].language;
    function bodyEditor(text: string) {
      vi.useFakeTimers();
      P.resetTier2Cache();
      const m = doc("pg", text);
      m.lang = lang;
      const editor = new FakeEditor(null, {});
      editor.model = m;
      editor.focus = true;
      editor.position = m.getPositionAt(text.length);
      fake.created.push(editor);
      return { m, editor };
    }
    afterEach(() => { fake.created.length = 0; });

    it("a lone `$` lists no keyword (Monaco filters them out against `$`), so the late `$1` answer opens the list", async () => {
      const text = "CREATE FUNCTION f(int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN RETURN $";
      const { m, editor } = bodyEditor(text);
      rpc.mockResolvedValue([{ label: "$1", kind: "parameter", detail: "int", isSnippet: false }]);
      completion(lang).provideCompletionItems(m, pos(m, text.length));
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(1);
      expect(editor.triggered).toEqual(["tier2:editor.action.triggerSuggest"]);
    });

    it("a DO body: after Tab accepted a row of an older answer, the shorter word's answer opens no list", async () => {
      const head = "DO LANGUAGE plpgsql $$ DECLARE v_zz_total numeric; BEGIN "; // tier 1 reads this body as a string
      const { m, editor } = bodyEditor(head + "v_zz");
      rpc.mockResolvedValue([{ label: "v_zz_total", kind: "variable", detail: "numeric", isSnippet: false }]);
      completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      await vi.advanceTimersByTimeAsync(130); // cached for `v_zz`
      editor.triggered.length = 0;
      m.setValue(head + "v"); // the older answer shows meanwhile (v_zz_total holds `v`), and `v` is asked
      editor.position = m.getPositionAt(m.text.length);
      const shown = completion(lang).provideCompletionItems(m, pos(m, m.text.length)).suggestions;
      expect(shown.map((s: any) => s.label.label ?? s.label)).toContain("v_zz_total");
      m.setValue(head + "v_zz_total"); // accepted with Tab
      editor.position = m.getPositionAt(m.text.length);
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(2);
      expect(editor.triggered).toEqual([]);
    });

    it("a DO body: a word answered from the cache marks the shorter word's request in flight as listed", async () => {
      const head = "DO LANGUAGE plpgsql $$ DECLARE v_zz_total numeric; BEGIN "; // tier 1 reads this body as a string
      const { m, editor } = bodyEditor(head + "v_zz");
      rpc.mockResolvedValue([{ label: "v_zz_total", kind: "variable", detail: "numeric", isSnippet: false }]);
      completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      await vi.advanceTimersByTimeAsync(130); // cached for `v_zz`
      rpc.mockResolvedValue([{ label: "w_qq", kind: "variable", isSnippet: false }]);
      m.setValue(head + "w");
      editor.position = m.getPositionAt(m.text.length);
      completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      await vi.advanceTimersByTimeAsync(130); // a newer answer at the same place
      editor.triggered.length = 0;
      rpc.mockResolvedValue([{ label: "v_zz_total", kind: "variable", isSnippet: false }]);
      for (const w of ["v", "v_zz"]) { // `v` shows w_qq (filtered out) and is asked; `v_zz` comes from the cache
        m.setValue(head + w);
        editor.position = m.getPositionAt(m.text.length);
        completion(lang).provideCompletionItems(m, pos(m, m.text.length));
      }
      m.setValue(head + "v_zz_total"); // accepted with Tab
      editor.position = m.getPositionAt(m.text.length);
      await vi.advanceTimersByTimeAsync(130);
      expect(rpc.mock.calls.filter((c) => c[0] === "lang.complete")).toHaveLength(3);
      expect(editor.triggered).toEqual([]);
    });
  });
});

// OPEN-ITEMS 2026-12-14 (4): a column only tier 2 lists (a table the snapshot does not hold yet) is ordered key first,
// as tier 1 orders the snapshot's, through the sidecar's `pk` flag. Every dialect: the merge is shared, the tabs differ.
describe.each(DIALECT_LIST)("%s: tier-2-only columns, key first", (dialect) => {
  const lang = DIALECTS[dialect].language;
  async function listAt(text: string) {
    vi.useFakeTimers();
    P.resetTier2Cache();
    const engine = ENGINE_LIST.find((e) => dialectOf(e) === dialect)!;
    const tabId = `pk2-${dialect}-${++seq}`;
    useProfiles.setState({ profiles: [{ id: "pk2", engine, environment: "dev" } as never] });
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "pk2", database: "d" } as never } });
    const m = new FakeModel(text, lang, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
    m.tabId = tabId;
    // The snapshot holds another table only: these columns come from tier 2 alone.
    const idx = buildSchemaIndex({ profileId: "pk2", database: "d", status: "fresh", fks: [], objects: [
      { id: 1, schema: "s", name: "other", kind: "table", columns: [{ name: "x", type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 }] }] }, dialect, ["s"]);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("pk2", "d")]: { key: snapKey("pk2", "d"), profileId: "pk2", database: "d", status: "fresh", index: idx, version: 1 } } });
    rpc.mockResolvedValue([
      { label: "amount", kind: "column", detail: "int", isSnippet: false, sortText: "0amount" },
      { label: "nameid", kind: "column", detail: "int", isSnippet: false, sortText: "0nameid", pk: true },
      { label: "name", kind: "column", detail: "text", isSnippet: false, sortText: "0name" },
    ]);
    try {
      completion(lang).provideCompletionItems(m, pos(m, text.length));
      await vi.advanceTimersByTimeAsync(130);
      const r = completion(lang).provideCompletionItems(m, pos(m, text.length));
      return r.suggestions.filter((s: any) => s.kind === fake.monaco.languages.CompletionItemKind.Field)
        .sort((a: any, b: any) => (a.sortText < b.sortText ? -1 : a.sortText > b.sortText ? 1 : 0)).map((s: any) => s.label.label ?? s.label);
    } finally {
      useProfiles.setState({ profiles: [] });
    }
  }

  it("after a qualifier with nothing typed", async () => {
    expect(await listAt("select * from s.fresh f where f.")).toEqual(["nameid", "amount", "name"]);
  });

  it("with a word typed: the key among those it matches, a column named as typed before it", async () => {
    expect(await listAt("select * from s.fresh f where f.n")).toEqual(["nameid", "name", "amount"]);
    expect((await listAt("select * from s.fresh f where f.name")).slice(0, 2)).toEqual(["name", "nameid"]);
  });
});

describe("tier 2 cache: keyed by the word, the connection and the schema version", () => {
  const labelOf = (s: any) => (typeof s.label === "string" ? s.label : s.label.label);

  it("keeps tier 2's items while the word is extended, without asking again", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from Or");
    rpc.mockResolvedValue([{ label: "OnlyTier2", kind: "table", detail: "t2", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m, pos(m, 16));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
    m.setValue("select * from Ord");
    const r = completion("tsql").provideCompletionItems(m, pos(m, 17));
    expect(r.suggestions.some((s: any) => labelOf(s) === "OnlyTier2")).toBe(true);
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
  });

  it("asks again at the same text after a schema refresh (a new snapshot version)", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from Or");
    rpc.mockResolvedValue([{ label: "OnlyTier2", kind: "table", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m, pos(m, 16));
    await vi.advanceTimersByTimeAsync(130);
    const e = useSnapshots.getState().entries[snapKey("p1", "SalesDB")];
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [snapKey("p1", "SalesDB")]: { ...e, version: e.version + 1 } } });
    completion("tsql").provideCompletionItems(m, pos(m, 16));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(2);
  });

  it("an older answer that arrives after a newer one is not cached over it", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from Or");
    let resolveOld!: (v: unknown) => void;
    rpc.mockImplementationOnce(() => new Promise((r) => { resolveOld = r; }));
    completion("tsql").provideCompletionItems(m, pos(m, 16));
    await vi.advanceTimersByTimeAsync(130); // old request in flight
    m.setValue("select * from Orders o where o.");
    rpc.mockResolvedValueOnce([{ label: "Newer", kind: "column", isSnippet: false }]);
    const at = pos(m, m.getValue().length);
    completion("tsql").provideCompletionItems(m, at);
    await vi.advanceTimersByTimeAsync(130);
    resolveOld([{ label: "Older", kind: "table", isSnippet: false }]);
    await vi.advanceTimersByTimeAsync(0);
    const r = completion("tsql").provideCompletionItems(m, at);
    expect(r.suggestions.some((s: any) => labelOf(s) === "Newer")).toBe(true);
  });
});

describe("completion provider: schema status row", () => {
  const labelOf = (s: any) => (typeof s.label === "string" ? s.label : s.label.label);
  const statusOf = (r: any) => r.suggestions.find((s: any) => s.sortText === "!");

  it("says the schema is loading, and accepting it changes nothing", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "loading", version: 1 } } });
    const row = statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)));
    expect(labelOf(row)).toBe("Loading schema…");
    expect(row.insertText).toBe("");
    // The editors' `showWords: false` drops every Text item before the list shows: the row was never seen.
    expect(row.kind).toBe(fake.monaco.languages.CompletionItemKind.Issue);
  });

  it("says the load failed, or the server is disconnected", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "error" as never, version: 1, failedAt: Date.now(), error: "x" } } });
    expect(labelOf(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14))))).toBe("Schema not loaded");
    useConnections.setState({ disconnected: { p1: true } as never });
    expect(labelOf(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14))))).toBe("Not connected");
  });

  it("is not shown once the schema is there", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    expect(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)))).toBeUndefined();
  });

  // Completion audit M21: the row went away as soon as an index existed, even an empty one (a first refresh still
  // running, a load the sidecar answered with an error and nothing cached), so the list said nothing at all.
  const EMPTY = buildIndex();
  function entry(status: string, extra: Record<string, unknown> = {}) {
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: {
      key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: status as never, version: 1,
      snapshot: { profileId: "p1", database: "SalesDB", status: status as never, objects: [], fks: [] }, index: EMPTY, ...extra,
    } } });
  }
  it("says the schema is loading while a refresh or a first read runs and nothing is cached yet", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    for (const status of ["refreshing", "stale", "empty", "loading"]) {
      entry(status);
      expect(labelOf(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)))), status).toBe("Loading schema…");
    }
  });
  it("says the load failed when the sidecar answered with an error and nothing is cached", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    entry("error", { error: "login failed" });
    expect(labelOf(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14))))).toBe("Schema not loaded");
  });
  it("says nothing for a database that is really empty (a fresh snapshot without objects)", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    entry("fresh");
    expect(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)))).toBeUndefined();
  });
  it("says nothing while a refresh runs over a schema already cached", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "refreshing", index: IDX, snapshot: SNAPSHOT, version: 2 } } });
    expect(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)))).toBeUndefined();
  });

  // Second audit review: an error answer with nothing cached still builds an (empty) index, so typing never reached
  // ensure() and the row said "retrying" while nothing retried.
  it("a failed load with nothing cached is retried from typing, not only on a tab or connection change", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    entry("error", { error: "timeout", failedAt: Date.now() - 60_000, retries: 0 });
    rpc.mockReturnValue(new Promise(() => {}));
    completion("tsql").provideCompletionItems(m, pos(m, 14));
    expect(rpc).toHaveBeenCalledWith("meta.snapshot", { profileId: "p1", database: "SalesDB" });
  });
  it("once the retries are used up the row says how to read it again, and typing asks no more", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    entry("error", { error: "timeout", failedAt: Date.now() - 3_600_000, retries: 8 });
    rpc.mockReturnValue(new Promise(() => {}));
    const row = statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)));
    expect(rpc).not.toHaveBeenCalledWith("meta.snapshot", expect.anything());
    expect(labelOf(row)).toBe("Schema not loaded");
    expect(row.detail).not.toContain("retrying");
  });
  it("no loading row for a session's own empty view (a new in-memory database before it ran anything)", () => {
    vi.useFakeTimers();
    useProfiles.setState({ profiles: [{ id: "mem", name: "Mem", engine: "duckDb", location: "memory", environment: "dev" } as never] });
    const m = new FakeModel("select * from ", "duckdb", { toString: () => "u://mem1" }) as FakeModel & { tabId: string };
    m.tabId = "mem1";
    useTabs.setState({ tabs: { ...useTabs.getState().tabs, mem1: { id: "mem1", title: "q", profileId: "mem", database: "memory", sessionId: "s1" } as never } });
    const k = snapKey("mem", "memory", "s1");
    useSnapshots.setState({ entries: { [k]: {
      key: k, profileId: "mem", database: "memory", sessionId: "s1", status: "empty", version: 1,
      snapshot: { profileId: "mem", database: "memory", sessionId: "s1", status: "empty", objects: [], fks: [] }, index: EMPTY,
    } } });
    try {
      expect(statusOf(completion("duckdb").provideCompletionItems(m, pos(m, 14)))).toBeUndefined();
    } finally {
      useProfiles.setState({ profiles: [] });
    }
  });

  // Review 2026-12-15: ranked over an exact keyword, it took the Enter and Tab meant for FROM.
  it.each([["loading"], ["disconnected"]] as const)("is not listed once a word is typed (%s)", (state) => {
    vi.useFakeTimers();
    if (state === "loading") entry("loading");
    else { entry("error"); useConnections.setState({ disconnected: { p1: true } as never }); }
    for (const text of ["select * fro", "select * from Ord"]) {
      const m = doc("tsql", text);
      expect(statusOf(completion("tsql").provideCompletionItems(m, pos(m, text.length))), text).toBeUndefined();
    }
  });
  it("says nothing for an empty database that was read, when a transaction's DDL made it stale", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    entry("stale", { snapshot: { profileId: "p1", database: "SalesDB", status: "stale", objects: [], fks: [], refreshedAt: 5 } });
    expect(statusOf(completion("tsql").provideCompletionItems(m, pos(m, 14)))).toBeUndefined();
  });
});

describe("tier 2 cache: a capped answer", () => {
  it("asks again when the word grows after an answer that hit the sidecar's 500-item cap", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from O");
    rpc.mockResolvedValue(Array.from({ length: 500 }, (_, i) => ({ label: `O${i}`, kind: "table", isSnippet: false })));
    completion("tsql").provideCompletionItems(m, pos(m, 15));
    await vi.advanceTimersByTimeAsync(130);
    m.setValue("select * from Or");
    rpc.mockResolvedValue([{ label: "OrdersOnlyHere", kind: "table", isSnippet: false }]);
    const meanwhile = completion("tsql").provideCompletionItems(m, pos(m, 16));
    expect(meanwhile.suggestions.some((s: any) => s.label.label === "O1")).toBe(true); // the shorter word's answer meanwhile
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(2);
    const r = completion("tsql").provideCompletionItems(m, pos(m, 16));
    expect(r.suggestions.some((s: any) => s.label.label === "OrdersOnlyHere")).toBe(true);
  });

  it("asks again for another word at the same place: the sidecar answered only the first word's matches", async () => {
    // Regression: the cache was keyed by where the word starts, not by the word, so `x` then backspace and `o` reused
    // x's filtered answer and never showed tier-2-only names starting with `o`.
    vi.useFakeTimers();
    const m = doc("tsql", "select * from x");
    rpc.mockResolvedValue([{ label: "xOnly", kind: "tempTable", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m, pos(m, 15));
    await vi.advanceTimersByTimeAsync(130);
    m.setValue("select * from o");
    rpc.mockResolvedValue([{ label: "oTier2Only", kind: "tempTable", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m, pos(m, 15));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(2);
    const r = completion("tsql").provideCompletionItems(m, pos(m, 15));
    expect(r.suggestions.some((s: any) => s.label.label === "oTier2Only")).toBe(true);
  });

  it("keeps an uncapped answer while the word grows, without asking again", async () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from o");
    rpc.mockResolvedValue([{ label: "oTier2Only", kind: "tempTable", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m, pos(m, 15));
    await vi.advanceTimersByTimeAsync(130);
    m.setValue("select * from oT");
    const r = completion("tsql").provideCompletionItems(m, pos(m, 16));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledTimes(1);
    expect(r.suggestions.some((s: any) => s.label.label === "oTier2Only")).toBe(true);
  });

  it("sends the text as it was when the request was scheduled, so its offset is inside it", async () => {
    // Regression: the offset was taken at schedule time and the text 120 ms later; a shortened document put the offset
    // past its end and the sidecar refused the request.
    vi.useFakeTimers();
    const text = "select * from Orders";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([]);
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    m.setValue("select");
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.objectContaining({ text, offset: text.length }));
  });
});

describe("completion provider: icons", () => {
  it("a table function and a table get different icons", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ufn");
    const items = completion("tsql").provideCompletionItems(m, pos(m, 17)).suggestions;
    const tvf = items.find((s: any) => (s.label.label ?? s.label).includes("ufn_CustomerOrders"));
    expect(tvf.kind).toBe(fake.monaco.languages.CompletionItemKind.Constructor);
    const t = completion("tsql").provideCompletionItems(doc("tsql", "select * from Ord"), { lineNumber: 1, column: 18 } as never).suggestions.find((s: any) => s.label.label === "Orders");
    expect(t.kind).toBe(fake.monaco.languages.CompletionItemKind.Struct);
  });
});

// Code audit 2026-11-26 (providers): every case failed before its fix.
describe("completion provider: code audit 2026-11-26", () => {
  const labelOf = (s: any) => (typeof s.label === "string" ? s.label : s.label.label);
  const apply = (text: string, item: any) => {
    const r = item.range.replace ?? item.range;
    const lines = text.split("\n");
    const at = (line: number, col: number) => lines.slice(0, line - 1).reduce((n, l) => n + l.length + 1, 0) + col - 1;
    return text.slice(0, at(r.startLineNumber, r.startColumn)) + item.insertText + text.slice(at(r.endLineNumber, r.endColumn));
  };

  it("H12: a `$` typed in a routine body is not put in front of every item's filter text", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const text = "CREATE FUNCTION f(int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN RETURN $";
    const m = doc("pg", text);
    const r = completion("pgsql").provideCompletionItems(m, pos(m, text.length));
    const dollared = r.suggestions.filter((s: any) => s.filterText?.startsWith("$") && !labelOf(s).startsWith("$"));
    expect(dollared.map(labelOf).slice(0, 10)).toEqual([]);
  });
  it("H12: still, a word typed in a routine body is put in front (tier 1's order holds)", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const text = "CREATE FUNCTION f(int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN PERFORM * FROM ord";
    const m = doc("pg", text);
    const item = completion("pgsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => labelOf(s) === "orders");
    expect(item.filterText).toBe("ordorders");
  });

  it("H12: an item only tier 2 offers in an opened quote gets the quote once in its filter text", async () => {
    vi.useFakeTimers();
    const text = "select * from [Ord";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([{ label: "OrdersArchive", kind: "table", isSnippet: false }]);
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    const item = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions.find((s: any) => labelOf(s) === "OrdersArchive");
    expect(item.filterText).toBe("[OrdOrdersArchive");
  });

  it("M15: an opened quote in a routine body is replaced, closing quote included, by the quoted name", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const head = 'DO $$ BEGIN PERFORM * FROM "Order';
    const text = head + 'Arc" x; END $$';
    const m = doc("pg", text);
    const item = completion("pgsql").provideCompletionItems(m, pos(m, head.length)).suggestions.find((s: any) => labelOf(s) === "OrderArchive");
    expect(item, JSON.stringify(completion("pgsql").provideCompletionItems(m, pos(m, head.length)).suggestions.map(labelOf).slice(0, 20))).toBeDefined();
    expect(apply(text, item)).toBe('DO $$ BEGIN PERFORM * FROM "OrderArchive" x; END $$');
  });

  it("L8: an opened bracket is replaced up to its own closing bracket, a doubled one inside it included", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const head = "select * from [Order D";
    const text = head + "]]x] o";
    const m = doc("tsql", text);
    const item = completion("tsql").provideCompletionItems(m, pos(m, head.length)).suggestions.find((s: any) => labelOf(s) === "Order Details");
    expect(apply(text, item)).toBe("select * from [Order Details] o");
  });

  it("R3-4: an opened quote with no closer of its own does not take the next name's opening quote", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const cases = [
      ["tsql", "select [Cust", ", [Status] from dbo.Customers", "CustomerId", "select [CustomerId], [Status] from dbo.Customers"],
      // The FROM before the cursor: after it, the lexer's mispaired quotes hide it from tier 1 as well.
      ["pg", 'select * from public.customers order by "Cust', ', "email"', "customer_id", 'select * from public.customers order by "customer_id", "email"'],
      ["mySql", "select * from Customers order by `Cust", ", `Status`", "CustomerId", "select * from Customers order by `CustomerId`, `Status`"],
      ["tsql", "select * from dbo.Customers order by [Cust", ", [Name]", "CustomerId", "select * from dbo.Customers order by [CustomerId], [Name]"],
    ] as const;
    for (const [d, head, tail, label, want] of cases) {
      const text = head + tail;
      const m = d === "mySql" ? mysqlDoc(text) : doc(d, text);
      const r = completion(DIALECTS[d].language).provideCompletionItems(m, pos(m, head.length));
      const item = r.suggestions.find((s: any) => labelOf(s).toLowerCase() === label.toLowerCase());
      expect(item, `${d}: ${r.suggestions.map(labelOf).slice(0, 15).join(", ")}`).toBeDefined();
      const got = apply(text, item);
      expect(got, d).toBe(want);
    }
  });
  // OPEN-ITEMS 2026-12-08: MySQL under ANSI_QUOTES (the snapshot's name rules): `"…"` is a name for the whole list,
  // the provider's own quote and range reading included.
  it("MySQL ANSI_QUOTES: \"c\".| lists the alias's columns, and an opened \"Cust is completed as a quoted name", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const ansi = (text: string) => {
      const m = mysqlDoc(text);
      const key = snapKey("my", "shop");
      const e = useSnapshots.getState().entries[key];
      const idx = buildSchemaIndex({ profileId: "my", database: "shop", status: "fresh", fks: [], objects: e.index!.objects, nameRules: { ansiQuotes: true, tableNamesCaseSensitive: false } }, "mySql", ["shop"]);
      useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { ...e, index: idx, version: e.version + 1 } } });
      return m;
    };
    const lang = DIALECTS.mySql.language;
    let text = 'select "c". from Customers "c"';
    let m = ansi(text);
    const cols = completion(lang).provideCompletionItems(m, pos(m, text.indexOf(".") + 1)).suggestions.map(labelOf);
    expect(cols).toEqual(expect.arrayContaining(["CustomerId", "Status"]));
    const head = 'select * from Customers order by "Cust';
    text = head;
    m = ansi(text);
    const item = completion(lang).provideCompletionItems(m, pos(m, head.length)).suggestions.find((s: any) => labelOf(s) === "CustomerId");
    expect(item, "an opened \"Cust lists the column").toBeDefined();
    expect(apply(text, item)).toBe('select * from Customers order by "CustomerId"');
    expect(apply(text, item)).not.toContain('""');
    // Still, without ANSI_QUOTES "c" is a string: nothing listed after it.
    text = 'select "c". from Customers c';
    m = mysqlDoc(text);
    expect(completion(lang).provideCompletionItems(m, pos(m, text.indexOf(".") + 1)).suggestions.map(labelOf)).not.toContain("CustomerId");
  });

  it("PostgreSQL: two tables whose names differ only in case are two rows, each inserted as it is stored (completion Phase 2 C4)", () => {
    const text = "select * from Lo";
    const m = doc("pg", text);
    const key = snapKey(CONF.pg.profile, CONF.pg.db);
    const e = useSnapshots.getState().entries[key];
    const idx = buildSchemaIndex({ profileId: CONF.pg.profile, database: CONF.pg.db, status: "fresh", fks: [], objects: [
      { id: 1, schema: "public", name: "Logs", kind: "table", columns: [] }, { id: 2, schema: "public", name: "logs", kind: "table", columns: [] },
      // Two overloads of one function stay one row.
      { id: 3, schema: "public", name: "log_it", kind: "func" }, { id: 4, schema: "public", name: "log_it", kind: "func" }] }, "pg", []);
    useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { ...e, index: idx, version: e.version + 1 } } });
    const rows = completion(CONF.pg.lang).provideCompletionItems(m, pos(m, text.length)).suggestions.filter((x: any) => labelOf(x).toLowerCase() === "logs");
    expect(rows.map((x: any) => x.insertText.split(" ")[0]).sort()).toEqual(['"Logs"', "logs"]);
  });

  describe("a table in another database (completion Phase 2 C6)", () => {
    const key = snapKey("my", "crm");
    /** The tab on shop, with crm in the server's list; `crm` its entry, if any. */
    const onShop = (text: string, crm?: Record<string, unknown>) => {
      const m = mysqlDoc(text);
      const e = useSnapshots.getState().entries[snapKey("my", "shop")];
      const objects = (database: string, name: string, col: string) => ({ profileId: "my", database, status: "fresh" as const, fks: [], objects: [
        { id: 1, schema: database, name, kind: "table" as const, columns: [{ name: col, type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 }] }] });
      const idx = buildSchemaIndex(objects("shop", "orders", "total"), "mySql", ["shop", "crm"]);
      const entries = { ...useSnapshots.getState().entries, [snapKey("my", "shop")]: { ...e, index: idx, version: e.version + 1 } };
      delete entries[key];
      if (crm) entries[key] = { key, profileId: "my", database: "crm", version: 1, ...crm } as never;
      useSnapshots.setState({ entries });
      idx.otherDatabase = undefined; // the provider passes the store's
      return { m, index: buildSchemaIndex(objects("crm", "orders", "region"), "mySql", ["shop", "crm"]) };
    };
    const lang = DIALECTS.mySql.language;
    const list = (m: FakeModel, text: string, marker = text.length) => completion(lang).provideCompletionItems(m, pos(m, marker)).suggestions;
    const rows = (s: any[]) => s.filter((i) => i.kind === fake.monaco.languages.CompletionItemKind.Issue);
    beforeEach(() => {
      vi.useFakeTimers();
      rpc.mockImplementation(() => new Promise(() => {}));
      useConnections.setState({ disconnected: {}, servers: { my: { profileId: "my", status: "connected", databases: [] } } } as never);
    });
    afterEach(() => useConnections.setState({ servers: {} } as never));

    it("says its columns load, inserts nothing, and starts the read", () => {
      const text = "select * from crm.orders a where ";
      const { m } = onShop(text);
      const s = list(m, text);
      const [row] = rows(s);
      expect(labelOf(row)).toBe("Columns of crm load after its schema is read");
      expect(row).toMatchObject({ insertText: "", detail: "reading it now" });
      expect(s.filter((i: any) => i.kind === fake.monaco.languages.CompletionItemKind.Field)).toEqual([]);
      expect(rpc).toHaveBeenCalledWith("meta.snapshot", { profileId: "my", database: "crm" });
      list(m, text);
      expect(rpc.mock.calls.filter(([x]) => x === "meta.snapshot")).toHaveLength(1);
    });

    it("lists its columns once the schema is in", () => {
      const text = "select * from crm.orders a where ";
      const { m, index } = onShop(text, { status: "loading" });
      expect(rows(list(m, text))).toHaveLength(1);
      useSnapshots.setState({ entries: { ...useSnapshots.getState().entries, [key]: { key, profileId: "my", database: "crm", status: "fresh", index, version: 2 } } });
      const s = list(m, text);
      expect(rows(s)).toEqual([]);
      expect(s.map(labelOf)).toContain("a.region");
      expect(s.map(labelOf)).not.toContain("a.total");
    });

    it("stands below the columns the list has, and goes when a word is typed", () => {
      const text = "select * from orders o join crm.orders a on ";
      const { m } = onShop(text, { status: "loading" });
      const s = list(m, text);
      expect(s.map(labelOf)).toContain("o.total");
      expect(rows(s)[0].sortText).toBe("~");
      const typed = `${text}to`;
      expect(rows(list(onShop(typed, { status: "loading" }).m, typed))).toEqual([]);
    });

    it("a read that failed says why, and whether it is tried again", () => {
      const text = "select * from crm.orders a where ";
      const failed = { status: "error", error: "Access denied for user 'ro' to database 'crm'\nat line 1", failedAt: Date.now() };
      let [row] = rows(list(onShop(text, { ...failed, retries: 0 }).m, text));
      expect(labelOf(row)).toBe("Columns of crm could not be read");
      expect(row.detail).toBe("Access denied for user 'ro' to database 'crm' · trying again");
      [row] = rows(list(onShop(text, { ...failed, retries: 8 }).m, text));
      expect(row.detail).toContain("refresh the database in the Explorer to try again");
      expect(rpc.mock.calls.filter(([x]) => x === "meta.snapshot")).toHaveLength(0); // neither is due
    });

    it("a database read without any table, one not connected, and a name that is no database", () => {
      const text = "select * from crm.orders a where ";
      expect(labelOf(rows(list(onShop(text, { status: "fresh" }).m, text))[0])).toBe("crm has no tables this login can see");
      useConnections.setState({ servers: {} } as never);
      const [row] = rows(list(onShop(text).m, text));
      expect(row.detail).toBe("connect to the server to read it");
      expect(rpc.mock.calls.filter(([x]) => x === "meta.snapshot")).toHaveLength(0);
      const none = "select * from nowhere.orders a where ";
      expect(rows(list(onShop(none).m, none))).toEqual([]);
    });

    it("more than two databases are one row, and one that does not fit says so (review of C6)", () => {
      const names = ["a", "b", "c", "d"];
      const text = `select * from ${names.map((n, i) => `${n}.orders t${i}`).join(", ")} where `;
      const { m } = onShop(text);
      const e = useSnapshots.getState().entries;
      const shopKey = snapKey("my", "shop");
      e[shopKey].index!.databases.push(...names);
      useSnapshots.setState({ entries: { ...e, [snapKey("my", "a")]: { key: snapKey("my", "a"), profileId: "my", database: "a", version: 1, status: "loading" }, [snapKey("my", "b")]: { key: snapKey("my", "b"), profileId: "my", database: "b", version: 1, status: "error", error: "no", failedAt: Date.now(), retries: 8 } } as never });
      const [row, ...more] = rows(list(m, text));
      expect(more).toEqual([]);
      expect(labelOf(row)).toBe("Columns of 4 databases are not here yet");
      expect(row).toMatchObject({ insertText: "", detail: "a, b, c, d · 1 could not be read" });
    });

    it("its tables after its name", () => {
      const text = "select * from crm.";
      expect(labelOf(rows(list(onShop(text, { status: "loading" }).m, text))[0])).toBe("Tables of crm load after its schema is read");
    });
  });

  describe("a table of a schema sent by name (completion Phase 2 slice 7)", () => {
    const key = snapKey("my", "shop");
    const lang = DIALECTS.mySql.language;
    const column = { name: "total", type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 };
    /** The tab's schema by name; the answer to meta.objects is given by the test. */
    const onShop = async (text: string) => {
      const m = mysqlDoc(text);
      useSnapshots.setState({ entries: {} });
      let answer!: (o: unknown[]) => void, refuse!: (e: Error) => void;
      rpc.mockImplementation((method: string) =>
        method === "meta.snapshot" ? Promise.resolve({ profileId: "my", database: "shop", status: "fresh", namesOnly: true, fks: [], objects: [{ id: 1, schema: "shop", name: "orders", kind: "table", detailCount: 1 }] })
        : method === "meta.objects" ? new Promise((resolve, reject) => { answer = resolve; refuse = reject; }) : new Promise(() => {}));
      await useSnapshots.getState().load("my", "shop");
      return { m, answer: async () => { answer([{ id: 1, schema: "shop", name: "orders", kind: "table", columns: [column], params: [], indexes: [] }]); await vi.advanceTimersByTimeAsync(1); }, refuse: async (why: string) => { refuse(new Error(why)); await vi.advanceTimersByTimeAsync(1); } };
    };
    const list = (m: FakeModel, text: string) => completion(lang).provideCompletionItems(m, pos(m, text.length)).suggestions;
    const rows = (s: any[]) => s.filter((i) => i.kind === fake.monaco.languages.CompletionItemKind.Issue);
    beforeEach(() => { vi.useFakeTimers(); useConnections.setState({ disconnected: {} } as never); });
    afterEach(() => vi.advanceTimersByTimeAsync(40_000)); // reads left unanswered reach their time limit

    it("says its columns are being read, inserts nothing, and lists them when they arrive", async () => {
      const text = "select * from orders o where ";
      const { m, answer } = await onShop(text);
      const [row] = rows(list(m, text));
      expect(labelOf(row)).toBe("Reading the columns of shop.orders…");
      expect(row).toMatchObject({ insertText: "", detail: "they appear when they arrive" });
      await vi.advanceTimersByTimeAsync(1);
      expect(rpc).toHaveBeenCalledWith("meta.objects", { profileId: "my", database: "shop", ids: [1] });
      const before = useSnapshots.getState().entries;
      await answer();
      expect(useSnapshots.getState().entries[key]).not.toBe(before[key]); // refreshes the open list
      const s = list(m, text);
      expect(rows(s)).toEqual([]);
      expect(s.map(labelOf)).toContain("o.total");
      const typed = `${text}to`;
      expect(rows(list((await onShop(typed)).m, typed))).toEqual([]); // not over a word typed
    });

    it("says why when the read failed", async () => {
      const text = "select * from orders o where ";
      const { m, refuse } = await onShop(text);
      list(m, text);
      await vi.advanceTimersByTimeAsync(1);
      await refuse("the database is locked\nat x");
      const [row] = rows(list(m, text));
      expect(labelOf(row)).toBe("The columns of shop.orders could not be read");
      expect(row.detail).toBe("the database is locked · trying again");
    });

    it("says to refresh once it gave up, and hover says why it shows nothing", async () => {
      const text = "select o.total from orders o where ";
      const { m, refuse } = await onShop(text);
      const hover = fake.providers[lang].hover.provideHover(m, pos(m, text.indexOf("total") + 2));
      await vi.advanceTimersByTimeAsync(1);
      await refuse("the store is locked");
      expect((await hover).contents.map((c: any) => c.value).join()).toContain("could not be read: the store is locked");
      for (let i = 0; i < 8; i++) {
        await vi.advanceTimersByTimeAsync(60_000);
        list(m, text);
        await vi.advanceTimersByTimeAsync(1);
        await refuse("the store is locked");
      }
      const reads = rpc.mock.calls.filter(([x]) => x === "meta.objects").length;
      await vi.advanceTimersByTimeAsync(600_000);
      expect(rows(list(m, text))[0].detail).toBe("the store is locked · refresh the database in the Explorer to try again");
      await vi.advanceTimersByTimeAsync(1);
      expect(rpc.mock.calls.filter(([x]) => x === "meta.objects")).toHaveLength(reads);
    });

    it("DROP INDEX without a table says that only the tables read so far are in the list", async () => {
      const text = "drop index ";
      const { m } = await onShop(text);
      expect(labelOf(rows(list(m, text))[0])).toBe("Not every index is listed");
      expect(rows(list((await onShop(`${text}ix`)).m, `${text}ix`))).toEqual([]);
    });

    it("hover, parameter hints and a list item's documentation wait for the read", async () => {
      const text = "select o.total from orders o";
      const { m, answer } = await onShop(text);
      const hover = fake.providers[lang].hover.provideHover(m, pos(m, text.indexOf("total") + 2));
      await vi.advanceTimersByTimeAsync(1);
      await answer();
      expect((await hover).contents.map((c: any) => c.value).join()).toContain("total");

      const from = "select * from ";
      const second = await onShop(from);
      const item = list(second.m, from).find((i: any) => labelOf(i) === "orders")!;
      expect(item.documentation).toBeUndefined();
      const resolved = completion(lang).resolveCompletionItem(item);
      await vi.advanceTimersByTimeAsync(1);
      await second.refuse("no");
      expect(((await resolved) as any).documentation.value).toContain("could not be read: no");
    });
  });

  // OPEN-ITEMS 2026-12-08: closesOwnName took a `-`, `(` or `,` inside a closed quoted name for the sign of an unclosed
  // one, so the item replaced the name up to the caret only (`[Email]-mail]`).
  it.each([
    ["tsql", "select [E", "-mail] from dbo.Customers", "Email", "select [Email] from dbo.Customers"],
    ["pg", 'select "e', '-mail" from public.customers', "email", 'select "email" from public.customers'],
    ["pg", 'select "e', '(x)" from public.customers', "email", 'select "email" from public.customers'],
    ["pg", 'select "e', ',x", 1 from public.customers', "email", 'select "email", 1 from public.customers'],
    ["mySql", "select `S", "-x` from Customers", "Status", "select `Status` from Customers"],
  ] as const)("%s: a closed quoted name holding - ( or , is replaced whole: %s|%s", (d, head, tail, label, want) => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const text = head + tail;
    const m = d === "mySql" ? mysqlDoc(text) : doc(d, text);
    const item = completion(DIALECTS[d].language).provideCompletionItems(m, pos(m, head.length)).suggestions.find((s: any) => labelOf(s) === label);
    expect(item, d).toBeDefined();
    expect(apply(text, item)).toBe(want);
  });
  it("closesOwnName: on every quote, a name's own `-` ( , is no sign of an unclosed one; the next name's opening quote is", () => {
    for (const [d, text] of [
      ["tsql", "[E|-mail]"], ["sqlite", "[E|-mail]"], ["pg", '"e|-mail"'], ["oracle", '"E|-MAIL"'], ["duckDb", '"e|(1)"'], ["cockroachDb", '"e|,x"'],
      ["mySql", "`e|-mail`"], ["clickHouse", "`e|-mail`"], ["clickHouse", '"e|-mail"'],
    ] as const) {
      const caret = text.indexOf("|");
      const src = text.replace("|", "");
      const t = { kind: "qident", start: 0, end: src.length, value: src.slice(1, -1), upper: "" } as any;
      expect(P.closesOwnName(src, caret, t, d as never), `${d} ${text}`).toBe(true);
    }
    // Review: a keyword or a sign glued to the closing quote does not make it the next name's opening one.
    for (const [d, text] of [["pg", '"Order| Details"AS"x" FROM t'], ["oracle", 'SELECT "My| Table"@remote'], ["pg", `"a| b"#>>'{x}'`]] as const) {
      const caret = text.indexOf("|");
      const src = text.replace("|", "");
      const start = src.indexOf('"');
      const end = src.indexOf('"', start + 1) + 1;
      const t = { kind: "qident", start, end, value: src.slice(start + 1, end - 1), upper: "" } as any;
      expect(P.closesOwnName(src, caret, t, d as never), `${d} ${text}`).toBe(true);
    }
    // Still not its own: the lexer closed the name at the next one's opening quote.
    for (const [d, text, end] of [["pg", '"Cust|, "Name"', 8], ["mySql", "`Cust|, `Name`", 8], ["pg", '"Cust|, upper("x")', 14]] as const) {
      const caret = text.indexOf("|");
      const src = text.replace("|", "");
      const t = { kind: "qident", start: 0, end, value: src.slice(1, end - 1), upper: "" } as any;
      expect(P.closesOwnName(src, caret, t, d as never), `${d} ${text}`).toBe(false);
    }
  });

  it("R3-4: still, an opened quote around a name with a space is replaced up to its own closing quote", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const head = "select * from [Order";
    const text = head + " Details] o";
    const m = doc("tsql", text);
    const item = completion("tsql").provideCompletionItems(m, pos(m, head.length)).suggestions.find((s: any) => labelOf(s) === "Order Details");
    expect(apply(text, item)).toBe("select * from [Order Details] o");
  });

  it("M18: a refresh running after a failed load says the schema is loading, not that the load failed", () => {
    vi.useFakeTimers();
    const m = doc("tsql", "select * from ");
    useSnapshots.setState({ entries: { [snapKey("p1", "SalesDB")]: { key: snapKey("p1", "SalesDB"), profileId: "p1", database: "SalesDB", status: "refreshing", version: 2, failedAt: Date.now() - 1000, retries: 1 } } });
    const row = completion("tsql").provideCompletionItems(m, pos(m, 14)).suggestions.find((s: any) => s.sortText === "!");
    expect(labelOf(row)).toBe("Loading schema…");
  });

  it("L8: cancelTier2() also drops a request already sent, so its late answer changes nothing", async () => {
    vi.useFakeTimers();
    const text = "select * from Ord";
    const m = doc("tsql", text);
    const editor = new FakeEditor(null, {});
    editor.model = m;
    editor.suggestVisible = true;
    fake.created.push(editor);
    let answer!: (v: unknown) => void;
    rpc.mockReturnValue(new Promise((r) => { answer = r; }));
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    await vi.advanceTimersByTimeAsync(130);
    expect(rpc).toHaveBeenCalledWith("lang.complete", expect.anything());
    P.cancelTier2();
    answer([{ label: "OrdersLate", kind: "table", isSnippet: false }]);
    await vi.advanceTimersByTimeAsync(10);
    expect(editor.triggered).toEqual([]);
    fake.created.length = 0;
  });

  it("M17: item documentation is untrusted markdown without HTML", () => {
    vi.useFakeTimers();
    useSettings.setState({ tier2: false });
    const text = "select * from Ord";
    const m = doc("tsql", text);
    const items = completion("tsql").provideCompletionItems(m, pos(m, text.length)).suggestions;
    const withDoc = items.map((s: any) => P.resolveCompletionItem(s)).filter((s: any) => s.documentation);
    expect(withDoc.length).toBeGreaterThan(0);
    for (const s of withDoc) expect(s.documentation).toMatchObject({ isTrusted: false, supportHtml: false });
  });

  it("M18: one keystroke reads the model's text once, tier 2 scheduled included", () => {
    vi.useFakeTimers();
    const text = "select * from Ord";
    const m = doc("tsql", text);
    rpc.mockResolvedValue([]);
    const getValue = vi.spyOn(m, "getValue");
    completion("tsql").provideCompletionItems(m, pos(m, text.length));
    expect(getValue).toHaveBeenCalledTimes(1);
    const pg = "DO $$ DECLARE v_total int; BEGIN v_to";
    const b = doc("pg", pg);
    const bodyValue = vi.spyOn(b, "getValue");
    completion("pgsql").provideCompletionItems(b, pos(b, pg.length));
    expect(bodyValue).toHaveBeenCalledTimes(1);
  });
});

describe("useSchemaAt (completion audit M6, review 2026-12-02)", () => {
  const ctx = (schema = IDX) => ({ tabId: "t1", dialect: "tsql" as const, profileId: "p1", database: "SalesDB", schema });
  const at = (sql: string, c = ctx()) => P.useSchemaAt(c, sql, sql.length);

  beforeEach(() => useSnapshots.setState({ entries: {} }));

  it("switches nothing without a USE of another database", () => {
    expect(at("SELECT ")).toBeUndefined();
    expect(at("USE salesdb;\nSELECT ")).toBeUndefined();
  });

  it("gives a database not loaded yet no objects but keeps the server's databases, and asks for it", () => {
    const ensure = vi.spyOn(useSnapshots.getState(), "ensure").mockImplementation(() => {});
    const r = at("USE archive;\nSELECT ")!;
    expect(r.database).toBe("Archive"); // as the server's list spells it
    expect(r.schema!.objects).toEqual([]);
    expect(r.schema!.databases).toEqual(IDX.databases);
    expect(ensure).toHaveBeenCalledWith("p1", "Archive");
    ensure.mockRestore();
  });

  it("nothing of the tab's large schema answers for a database not read yet: not its columns, details or joins (completion Phase 2 slice 4)", () => {
    const ensure = vi.spyOn(useSnapshots.getState(), "ensure").mockImplementation(() => {});
    const searchColumns = vi.fn(() => []), large = { ...IDX, searchColumns, details: { want: vi.fn(), error: () => undefined, load: async () => undefined }, declaredJoins: () => [] };
    const r = at("USE Archive;\nSELECT ", ctx(large))!.schema!;
    expect([r.searchColumns, r.details, r.declaredJoins]).toEqual([undefined, undefined, undefined]);
    ensure.mockRestore();
  });

  it("uses that database's index once loaded, also when it holds no objects", () => {
    const archive = buildSchemaIndex({ profileId: "p1", database: "Archive", status: "fresh", objects: [], fks: [] }, "tsql", IDX.databases);
    useSnapshots.setState({ entries: { [snapKey("p1", "Archive")]: { key: snapKey("p1", "Archive"), profileId: "p1", database: "Archive", status: "fresh", index: archive, version: 1 } } });
    expect(at("USE Archive\nSELECT ")!.schema).toBe(archive);
  });

  it("an unknown name lists no objects, and with no server list nothing is switched", () => {
    const r = at("USE Nowhere;\nSELECT ")!;
    expect(r.schema!.objects).toEqual([]);
    expect(r.schema!.databases).toEqual(IDX.databases);
    const noList = buildSchemaIndex({ profileId: "p1", database: "SalesDB", status: "fresh", objects: [], fks: [] }, "tsql", []);
    expect(at("USE Archive;\nSELECT ", ctx(noList))).toBeUndefined();
  });

  // Phase D8 S6: a Cassandra tab may have no keyspace at all, and a USE that did not run yet names one.
  describe("Cassandra", () => {
    const table = (keyspace: string, name: string) => buildSchemaIndex({ profileId: "ca", database: keyspace, status: "fresh", fks: [], objects: [
      { id: 1, schema: keyspace, name, kind: "table", columns: [{ name: "id", type: "uuid", nullable: false, identity: false, computed: false, pk: true, ordinal: 1 }] }] }, "cql", ["shop", "Shop", "system"]);
    const entry = (keyspace: string, name: string) => ({ [snapKey("ca", keyspace)]: { key: snapKey("ca", keyspace), profileId: "ca", database: keyspace, status: "fresh" as const, index: table(keyspace, name), version: 1 } });

    function tab(database: string | undefined, engine = "cassandra", language = "cql") {
      const tabId = `use-${++seq}`;
      useProfiles.setState({ profiles: [{ id: "ca", engine, environment: "dev" } as never] });
      useConnections.setState({ servers: { ca: { profileId: "ca", status: "connected", databases: ["shop", "Shop", "system"].map((name) => ({ name })), serverVersion: "4.1.12" } } } as never);
      useTabs.setState({ tabs: { ...useTabs.getState().tabs, [tabId]: { id: tabId, title: "q", profileId: "ca", database } as never } });
      useSnapshots.setState({ entries: { ...entry("shop", "orders"), ...entry("Shop", "BIG") } });
      return (sql: string) => {
        const m = new FakeModel(sql, language, { toString: () => `u://${tabId}` }) as FakeModel & { tabId: string };
        m.tabId = tabId;
        return { ctx: P.docContext(m as never)!, labels: completion(language).provideCompletionItems(m, pos(m, sql.length)).suggestions.map((s: any) => s.label.label ?? s.label) as string[] };
      };
    }
    beforeEach(() => { vi.useFakeTimers(); rpc.mockResolvedValue([]); });
    afterEach(() => { useProfiles.setState({ profiles: [] }); useConnections.setState({ servers: {} } as never); vi.useRealTimers(); });

    it("no keyspace chosen: the server's keyspaces, the tables of the one named, and of the one a USE above names", () => {
      const at = tab(undefined);
      expect(at("SELECT * FROM ").labels).toEqual(expect.arrayContaining(["shop", "Shop", "system"]));
      expect(at("SELECT * FROM ").labels).not.toContain("orders");
      expect(at("SELECT * FROM shop.").labels).toEqual(["orders"]);
      expect(at("USE shop;\nSELECT * FROM ").labels).toContain("orders");
      expect(at("USE SHOP;\nSELECT * FROM ").labels).toContain("orders"); // folded
      expect(at('USE "Shop";\nSELECT * FROM ').labels).toContain("BIG");
      expect(at('USE "Shop";\nSELECT * FROM ').labels).not.toContain("orders");
      expect(at("USE shop;\nSELECT * FROM orders WHERE ").labels).toContain("id");
      expect(at("USE nowhere;\nSELECT * FROM ").labels).not.toContain("orders");
      expect(at("SELECT ").labels).toContain("toDate"); // the server's version is known without a keyspace
    });

    it("a tab on shop: USE Shop changes nothing, USE \"Shop\" does", () => {
      const at = tab("shop");
      expect(P.useSchemaAt(at("USE Shop;\nSELECT ").ctx, "USE Shop;\nSELECT ", 17)).toBeUndefined();
      expect(at('USE "Shop";\nSELECT * FROM ').labels).toContain("BIG");
    });

    it.each([["mySql", "mysql"], ["mssql", "tsql"]])("%s with no database chosen stays as it was: nothing known here", (engine, language) => {
      const { ctx, labels } = tab(undefined, engine, language)("USE shop;\nSELECT * FROM ");
      expect(ctx.schema).toBeNull();
      expect(P.useSchemaAt(ctx, "USE shop;\nSELECT ", 17)).toBeUndefined();
      expect(labels).not.toContain("orders");
    });
  });

  it("MySQL: USE names a database in any case, or exactly with lower_case_table_names = 0 (completion Phase 2 C4)", () => {
    const ensure = vi.spyOn(useSnapshots.getState(), "ensure").mockImplementation(() => {});
    const my = (tableNamesCaseSensitive: boolean) => ({
      tabId: "t1", dialect: "mySql" as const, profileId: "my", database: "shop",
      schema: buildSchemaIndex({ profileId: "my", database: "shop", status: "fresh", objects: [], fks: [], nameRules: { ansiQuotes: false, tableNamesCaseSensitive } }, "mySql", ["shop", "Archive"]),
    });
    const used = (sql: string, exact: boolean) => P.useSchemaAt(my(exact), sql, sql.length)?.database;
    expect(used("USE SHOP;\nSELECT ", false)).toBeUndefined(); // the tab's own
    expect(used("USE archive;\nSELECT ", false)).toBe("Archive");
    expect(ensure).toHaveBeenCalledWith("my", "Archive");
    ensure.mockClear();
    expect(used("USE shop;\nSELECT ", true)).toBeUndefined();
    expect(used("USE archive;\nSELECT ", true)).toBe("archive"); // no such database: nothing of Archive's is read
    expect(ensure).not.toHaveBeenCalled();
    expect(used("USE Archive;\nSELECT ", true)).toBe("Archive");
    ensure.mockRestore();
  });
});
