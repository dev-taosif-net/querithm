// Completion Phase 2 slice 4: columns by their first letters in a schema sent by name, asked of the sidecar (meta.columns).
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import type { ColumnMatch, ColumnsParams } from "../../ipc/contract";
import { onColumnsFound, SEARCH_RETRY_MS, SEARCH_WAIT_MS } from "../columnSearch";
import { snapKey, useSnapshots } from "../snapshots";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn() }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

const objects = [1, 2].map((id) => ({ id, schema: "s", name: `t${id}`, kind: "table" as const, detailCount: 2 }));
const match = (objectId: number, name: string): ColumnMatch => ({ objectId, column: { name, type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1 }, tables: 1, having: 0 });
let answer: (p: ColumnsParams) => Promise<ColumnMatch[]> | ColumnMatch[];
const asked = () => rpc.mock.calls.filter((c) => c[0] === "meta.columns").map((c) => (c[1] as ColumnsParams).prefix);
const index = () => useSnapshots.getState().entries[snapKey("p", "db")].index!;
const names = (hits: ReturnType<NonNullable<ReturnType<typeof index>["searchColumns"]>>) => hits?.map((h) => `${h.obj.name}.${h.column.name}`);
const settle = async () => { for (let i = 0; i < 8; i++) await vi.advanceTimersByTimeAsync(0); };
const found = vi.fn();
let off: () => void;

beforeEach(async () => {
  vi.useFakeTimers();
  useSnapshots.setState({ entries: {} });
  answer = (p) => [match(1, `${p.prefix}_a`), match(2, `${p.prefix}_b`)];
  rpc.mockReset().mockImplementation(async (method: string, p: ColumnsParams) => (method === "meta.snapshot" ? { profileId: "p", database: "db", status: "fresh", namesOnly: true, fks: [], objects } : method === "meta.columns" ? answer(p) : []));
  await useSnapshots.getState().load("p", "db");
  found.mockReset();
  off = onColumnsFound(found);
});
afterEach(() => { off(); vi.useRealTimers(); });

it("answers nothing until the sidecar did, tells who shows a list, and asks a question once", async () => {
  expect(index().searchColumns!({ prefix: "na" })).toBeUndefined();
  expect(index().searchColumns!({ prefix: "NA" })).toBeUndefined();
  expect(found).not.toHaveBeenCalled();
  await settle();
  expect(found).toHaveBeenCalled();
  expect(names(index().searchColumns!({ prefix: "na" }))).toEqual(["t1.na_a", "t2.na_b"]);
  // A longer word is in an answer that was whole; another alias, other tables or columns are another question.
  expect(names(index().searchColumns!({ prefix: "na_b" }))).toEqual(["t2.na_b"]);
  expect(asked()).toEqual(["na"]);
  index().searchColumns!({ prefix: "na", alias: "t" });
  await settle();
  expect(rpc).toHaveBeenLastCalledWith("meta.columns", { profileId: "p", database: "db", prefix: "na", alias: "t", limit: 200 });
});

it("an answer that was cut is asked again for a longer word, and shown meanwhile", async () => {
  answer = (p) => Array.from({ length: p.prefix === "na" ? 200 : 1 }, (_, i) => match(1, i ? `na_${i}` : "name"));
  index().searchColumns!({ prefix: "na" });
  await settle();
  expect(names(index().searchColumns!({ prefix: "nam" }))).toEqual(["t1.name"]);
  await settle();
  expect(asked()).toEqual(["na", "nam"]);
});

it("while one is out only the newest question waits", async () => {
  let done!: (m: ColumnMatch[]) => void;
  answer = () => new Promise((r) => { done = r; });
  for (const prefix of ["cu", "cus", "cust", "custo"]) index().searchColumns!({ prefix });
  await settle();
  expect(asked()).toEqual(["cu"]);
  done(Array.from({ length: 200 }, (_, i) => match(1, `cu_${i}`)));
  await settle();
  expect(asked()).toEqual(["cu", "custo"]);
});

it("a failed or unanswered question gives an empty answer for a while, then is asked again", async () => {
  answer = () => Promise.reject(new Error("sidecar down"));
  index().searchColumns!({ prefix: "na" });
  await settle();
  expect(index().searchColumns!({ prefix: "na" })).toEqual([]);
  answer = () => new Promise(() => {});
  await vi.advanceTimersByTimeAsync(SEARCH_RETRY_MS);
  expect(index().searchColumns!({ prefix: "na" })).toBeUndefined();
  await vi.advanceTimersByTimeAsync(SEARCH_WAIT_MS + 1);
  expect(index().searchColumns!({ prefix: "na" })).toEqual([]);
  expect(asked()).toHaveLength(2);
  expect(found).not.toHaveBeenCalled();
});

it("an answer of a schema that was replaced is nobody's", async () => {
  let done!: (m: ColumnMatch[]) => void;
  answer = () => new Promise((r) => { done = r; });
  const old = index();
  old.searchColumns!({ prefix: "na" });
  useSnapshots.setState({ entries: {} });
  done([match(1, "name")]);
  old.searchColumns!({ prefix: "nam" });
  await settle();
  expect(asked()).toEqual(["na"]);
});
