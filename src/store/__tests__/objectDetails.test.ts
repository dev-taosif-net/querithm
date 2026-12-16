// Completion Phase 2 slice 7: a schema sent by name (SchemaSnapshot.namesOnly) gets its objects' details on demand.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { MetaUpdatedEvent, SchemaSnapshot, SnapObject } from "../../ipc/contract";
import { columnCount, detailsPending } from "../../ipc/snapObject";
import { DETAILS_BATCH, DETAILS_WAIT_MS, detailsError, detailsHeld, detailsRetryDelay, loadDetails, MAX_DETAIL_TRIES, MAX_DETAILED, readDetails, wantDetails } from "../objectDetails";
import { installSnapshotListeners, snapKey, useSnapshots } from "../snapshots";

const { rpc, notify } = vi.hoisted(() => ({ rpc: vi.fn(), notify: new Map<string, (p: unknown) => void>() }));
vi.mock("../../ipc/client", () => ({
  rpc,
  onNotify: (method: string, h: (p: unknown) => void) => { notify.set(method, h); return () => notify.delete(method); },
  shell: {},
  RpcError: class extends Error {},
}));

const KEY = snapKey("p1", "shop");
const names = (count: number, o: Partial<SchemaSnapshot> = {}): SchemaSnapshot => ({
  profileId: "p1", database: "shop", status: "fresh", namesOnly: true, fks: [],
  objects: Array.from({ length: count }, (_, i) => ({ id: i + 1, schema: "s", name: `t${String(i + 1).padStart(6, "0")}`, kind: "table" as const, detailCount: 2 })), ...o,
});
const col = (name: string) => ({ name, type: "int", nullable: true, identity: false, computed: false, pk: name === "id", ordinal: 1 });
const whole = (id: number, columns = ["id", "x"]): SnapObject => ({ id, schema: "s", name: `t${String(id).padStart(6, "0")}`, kind: "table", columns: columns.map(col), indexes: [], params: [] });
const entry = () => useSnapshots.getState().entries[KEY];
const table = (id: number) => entry().index!.byId.get(id)!;
type Ids = { ids: number[] };
const asked = () => rpc.mock.calls.filter((c) => c[0] === "meta.objects").map((c) => (c[1] as Ids).ids);

/** The sidecar: `snapshot` for meta.snapshot, whole objects for meta.objects. */
let snapshot: SchemaSnapshot;
let objects: (ids: number[]) => Promise<SnapObject[]> | SnapObject[];
let off: (() => void) | undefined;
async function load(count: number, o?: Partial<SchemaSnapshot>) {
  snapshot = names(count, o);
  await useSnapshots.getState().load("p1", "shop");
}
const settle = async () => { for (let i = 0; i < 8; i++) await vi.advanceTimersByTimeAsync(0); };
const updated = (o: Partial<MetaUpdatedEvent>) => notify.get("meta.updated")!({ profileId: "p1", database: "shop", status: "fresh", changed: 0, full: false, elapsedMs: 1, ...o });

beforeEach(() => {
  vi.useFakeTimers();
  off = installSnapshotListeners() as (() => void) | undefined;
  useSnapshots.getState().forget("p1");
  useSnapshots.setState({ entries: {} });
  objects = (ids) => ids.map((id) => whole(id));
  rpc.mockReset().mockImplementation(async (method: string, p: Ids) => (method === "meta.snapshot" ? snapshot : method === "meta.objects" ? objects(p.ids) : []));
});
afterEach(async () => {
  await vi.advanceTimersByTimeAsync(DETAILS_WAIT_MS + 10); // reads left unanswered reach their limit
  if (typeof off === "function") off();
  vi.useRealTimers();
});

describe("the details of a schema sent by name", () => {
  it("are read for the objects asked for, once, and put into the objects the index holds", async () => {
    await load(3);
    const before = entry(), t = table(2);
    expect([detailsPending(t), columnCount(t)]).toEqual([true, 2]);
    before.index!.details!.want([t]);
    before.index!.details!.want([t]); // the next keystroke
    await settle();
    expect(asked()).toEqual([[2]]);
    expect(t.columns!.map((c) => c.name)).toEqual(["id", "x"]);
    expect([detailsPending(t), detailsPending(table(1))]).toEqual([false, true]);
    // What renders from the entry looks again; the schema is the same one: its version, its names and its ids stay.
    expect(entry()).not.toBe(before);
    expect(entry().index).not.toBe(before.index);
    expect([entry().version, entry().index!.byId, entry().snapshot!.objects]).toEqual([before.version, before.index!.byId, before.snapshot!.objects]);
    expect(entry().index!.byId).toBe(before.index!.byId);
    expect(table(2)).toBe(t);
    wantDetails(KEY, [t]);
    await settle();
    expect(asked()).toHaveLength(1);
  });

  it("are never asked for where the schema came whole", async () => {
    await load(0, { namesOnly: undefined, objects: [whole(1), { id: 2, schema: "s", name: "empty", kind: "table" }] });
    expect(entry().index!.details).toBeUndefined();
    wantDetails(KEY, entry().snapshot!.objects);
    expect(readDetails("p1", "shop", table(2))).toBeUndefined();
    await settle();
    expect(asked()).toEqual([]);
  });

  it(`go ${DETAILS_BATCH} a request and two requests at a time`, async () => {
    await load(900);
    const answers: (() => void)[] = [];
    objects = (ids) => new Promise((resolve) => answers.push(() => resolve(ids.map((id) => whole(id)))));
    const done = vi.fn();
    void loadDetails(KEY, entry().snapshot!.objects).then(done);
    await settle();
    expect(asked().map((i) => i.length)).toEqual([DETAILS_BATCH, DETAILS_BATCH]);
    while (answers.length) { answers.shift()!(); await settle(); }
    expect(asked().map((i) => i.length)).toEqual([200, 200, 200, 200, 100]);
    expect(new Set(asked().flat()).size).toBe(900);
    expect(done).toHaveBeenCalledWith(undefined);
    expect(detailsHeld(KEY)).toEqual({ asked: 0, detailed: 900 });
  });

  it("that fail say why, are tried again with growing waits and a limit, and at once when the user asks", async () => {
    await load(2);
    const t = table(1);
    objects = () => Promise.reject(new Error("the store is locked"));
    wantDetails(KEY, [t]);
    await settle();
    expect(detailsError(KEY, t)).toBe("the store is locked");
    expect(detailsPending(t)).toBe(true);
    wantDetails(KEY, [t]);
    await settle();
    expect(asked()).toHaveLength(1); // not on every keystroke
    for (let tries = 1; tries < MAX_DETAIL_TRIES; tries++) {
      await vi.advanceTimersByTimeAsync(detailsRetryDelay(tries));
      wantDetails(KEY, [t]);
      await settle();
      expect(asked()).toHaveLength(tries + 1);
    }
    await vi.advanceTimersByTimeAsync(3_600_000);
    wantDetails(KEY, [t]);
    await settle();
    expect(asked()).toHaveLength(MAX_DETAIL_TRIES);
    objects = (ids) => ids.map((id) => whole(id));
    const read = loadDetails(KEY, [t]);
    await settle();
    expect(await read).toBeUndefined();
    expect([detailsPending(t), detailsError(KEY, t)]).toEqual([false, undefined]);
  });

  it("that gave up are asked for again after a refresh, also one that found nothing new", async () => {
    await load(2);
    const t = table(1);
    objects = () => Promise.reject(new Error("the store is locked"));
    const details = () => entry().index!.details!;
    for (let tries = 0; tries < MAX_DETAIL_TRIES; tries++) {
      expect(details().gaveUp!(t)).toBe(false);
      wantDetails(KEY, [t]);
      await settle();
      await vi.advanceTimersByTimeAsync(detailsRetryDelay(tries + 1));
    }
    expect([details().gaveUp!(t), detailsError(KEY, t)]).toEqual([true, "the store is locked"]);
    objects = (ids) => ids.map((id) => whole(id));
    updated({ changed: 0, changedIds: [], removedIds: [] });
    await settle();
    expect(detailsError(KEY, t)).toBeUndefined();
    details().want([t]);
    await settle();
    expect(detailsPending(t)).toBe(false);
  });

  it("that failed wake what shows them when the next try is due, and keep their reason while it runs", async () => {
    await load(1);
    const t = table(1);
    objects = () => Promise.reject(new Error("the store is locked"));
    wantDetails(KEY, [t]);
    await settle();
    const before = entry();
    await vi.advanceTimersByTimeAsync(detailsRetryDelay(1) - 100);
    expect(entry()).toBe(before);
    await vi.advanceTimersByTimeAsync(200);
    expect(entry()).not.toBe(before); // an open list, a diagram, the explorer look again and ask
    objects = () => new Promise(() => {});
    wantDetails(KEY, [t]);
    await settle();
    expect(asked()).toHaveLength(2);
    expect(detailsError(KEY, t)).toBe("the store is locked");
  });

  it("are not waited for longer than the limit", async () => {
    await load(1);
    objects = () => new Promise(() => {});
    const read = loadDetails(KEY, [table(1)]);
    await vi.advanceTimersByTimeAsync(DETAILS_WAIT_MS + 10);
    expect(await read).toMatch(/did not answer in time/);
  });

  it("of an object the server no longer has are an error, not an empty table", async () => {
    await load(2);
    objects = () => [];
    const read = loadDetails(KEY, [table(1)]);
    await settle();
    expect(await read).toMatch(/refresh the database/);
    expect(table(1).columns).toBeUndefined();
  });

  it("read before a change never go into the newer object", async () => {
    await load(2);
    const old = table(1);
    let answer!: (o: SnapObject[]) => void;
    objects = () => new Promise((resolve) => { answer = resolve; });
    const read = loadDetails(KEY, [old]);
    await settle();
    const late = answer;
    // The refresh that added a column is patched in while the read is out: its object is whole.
    objects = () => [whole(1, ["id", "x", "added"])];
    updated({ changed: 1, changedIds: [1], removedIds: [] });
    await settle();
    expect(table(1)).not.toBe(old);
    late([whole(1)]);
    await settle();
    expect(await read).toMatch(/read again meanwhile/); // the object asked for has none: not "read, and no columns"
    expect(old.columns).toBeUndefined();
    expect(table(1).columns!.map((c) => c.name)).toEqual(["id", "x", "added"]);
    expect(table(1).detailCount).toBe(3); // keeps its place in the explorer (tree.ts objKey)
  });

  it("a routine patched in has none left out: its answer names no columns (review of slice 7b)", async () => {
    await load(2);
    objects = () => [{ id: 1, schema: "s", name: table(1).name, kind: "proc", params: [{ name: "a", type: "int", ordinal: 1, output: false, hasDefault: false }] }];
    updated({ changed: 1, changedIds: [1], removedIds: [] });
    await settle();
    expect([table(1).kind, table(1).detailCount, detailsPending(table(1))]).toEqual(["proc", 1, false]);
  });

  it("asked for before the schema is read again are read for the new object", async () => {
    await load(2);
    const old = table(1);
    let answer!: (o: SnapObject[]) => void;
    objects = () => new Promise((resolve) => { answer = resolve; });
    const read = loadDetails(KEY, [old]);
    await settle();
    const late = answer;
    snapshot = names(2);
    await useSnapshots.getState().load("p1", "shop");
    objects = (ids) => ids.map((id) => whole(id, ["id", "newer"]));
    late([whole(1)]);
    await settle();
    expect(await read).toMatch(/read again meanwhile/);
    expect(asked()).toEqual([[1], [1]]);
    expect(table(1)).not.toBe(old);
    expect(table(1).columns!.map((c) => c.name)).toEqual(["id", "newer"]);
  });

  it("end with the connection: whoever waits is told nothing more comes, and nothing is kept", async () => {
    await load(2);
    objects = () => new Promise(() => {});
    const read = loadDetails(KEY, [table(1)]);
    await settle();
    useSnapshots.getState().forget("p1");
    expect(await read).toMatch(/connection/);
    expect(await loadDetails(undefined, [names(1).objects[0]])).toMatch(/connection/);
    expect(detailsHeld(KEY)).toEqual({ asked: 0, detailed: 0 });
  });

  it(`are kept for ${MAX_DETAILED} objects of a database; the ones read first go back to their names`, async () => {
    await load(MAX_DETAILED + 150);
    const all = entry().snapshot!.objects;
    const first = loadDetails(KEY, all.slice(0, 100));
    await settle();
    await first;
    const rest = loadDetails(KEY, all.slice(100));
    for (let i = 0; i < 60; i++) await settle();
    await rest;
    expect(detailsHeld(KEY).detailed).toBe(MAX_DETAILED);
    expect(all.filter(detailsPending)).toHaveLength(150);
    expect(all.slice(0, 100).every(detailsPending)).toBe(true);
    // And are read again when they are needed again.
    const again = loadDetails(KEY, [all[0]]);
    await settle();
    expect(await again).toBeUndefined();
    expect(detailsPending(all[0])).toBe(false);
  });
});
