// The joins the user declared, in the webview (completion Phase 2 slice 3): read once per database, and the same list until
// one changes, which is how completion knows its join graph is still right.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UserJoin } from "../../ipc/contract";
import { RpcError } from "../../ipc/client";
import { declaredJoinsOf, JOINS_RETRY_MS, useUserJoins } from "../userJoins";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn() }));
vi.mock("../../ipc/client", () => ({ rpc, RpcError: class RpcError extends Error { constructor(m: string, readonly code: number, readonly appCode?: string) { super(m); } } }));

const join = (id: string, o: Partial<UserJoin> = {}): UserJoin => ({ id, profileId: "p", database: "db", schema: "s", table: "tickets", columns: ["opened_by"], refSchema: "s", refTable: "employees", refColumns: ["id"], ...o });
const settle = () => vi.advanceTimersByTimeAsync(0);

beforeEach(() => { vi.useFakeTimers(); rpc.mockReset(); useUserJoins.setState({ entries: {} }); });
afterEach(() => vi.useRealTimers());

describe("the user's joins", () => {
  it("are read once, when first asked for, and stay the same list", async () => {
    rpc.mockResolvedValue([join("1")]);
    const none = declaredJoinsOf("p", "db");
    for (let i = 0; i < 5; i++) expect(declaredJoinsOf("p", "db")).toBe(none);
    await settle();
    const read = declaredJoinsOf("p", "db");
    expect(read.map((j) => j.id)).toEqual(["1"]);
    expect(declaredJoinsOf("p", "db")).toBe(read);
    expect(rpc.mock.calls).toEqual([["join.list", { profileId: "p", database: "db" }]]);
    expect(declaredJoinsOf("p", "other")).toEqual([]);
  });

  it("a read that fails is tried again after a while, not on every keystroke, and at once when the list is opened", async () => {
    rpc.mockRejectedValue(new Error("sidecar down"));
    declaredJoinsOf("p", "db");
    await settle();
    declaredJoinsOf("p", "db");
    expect(rpc).toHaveBeenCalledTimes(1);
    expect(useUserJoins.getState().entries["p|db"].error).toBe("sidecar down");
    rpc.mockResolvedValue([]);
    await vi.advanceTimersByTimeAsync(JOINS_RETRY_MS);
    declaredJoinsOf("p", "db");
    await settle();
    expect(useUserJoins.getState().entries["p|db"]).toMatchObject({ loaded: true, joins: [] });
    await useUserJoins.getState().load("p", "db", true);
    expect(rpc).toHaveBeenCalledTimes(3);
  });

  it("follows another window: one removed there goes at the next read, and removing it here too is no error", async () => {
    rpc.mockResolvedValue([join("1"), join("2"), join("3")]);
    await useUserJoins.getState().load("p", "db");
    rpc.mockRejectedValue(new RpcError("Join not found", 0, "notFound"));
    await useUserJoins.getState().remove(join("1"));
    expect(declaredJoinsOf("p", "db").map((j) => j.id)).toEqual(["2", "3"]);
    rpc.mockResolvedValue([join("3")]);
    await useUserJoins.getState().load("p", "db", true);
    expect(declaredJoinsOf("p", "db").map((j) => j.id)).toEqual(["3"]);
  });

  it("what is added or removed while the list is read is not undone by its answer", async () => {
    rpc.mockResolvedValue([join("1")]);
    await useUserJoins.getState().load("p", "db");
    let answer!: (j: UserJoin[]) => void;
    rpc.mockImplementation((method: string) => (method === "join.list" ? new Promise((r) => { answer = r; }) : Promise.resolve(method === "join.save" ? join("2") : undefined)));
    const reading = useUserJoins.getState().load("p", "db", true);
    const { id: _id, profileId: _p, database: _d, ...declared } = join("");
    await useUserJoins.getState().add("p", "db", declared);
    await useUserJoins.getState().remove(join("1"));
    answer([join("1")]);
    await reading;
    expect(declaredJoinsOf("p", "db").map((j) => j.id)).toEqual(["2"]);
  });

  it("one added is there at once, once, and one removed is gone; a refusal changes nothing", async () => {
    rpc.mockResolvedValue([]);
    await useUserJoins.getState().load("p", "db");
    const { id: _id, profileId: _p, database: _d, ...declared } = join("");
    rpc.mockResolvedValue(join("7"));
    await useUserJoins.getState().add("p", "db", declared);
    await useUserJoins.getState().add("p", "db", declared); // the sidecar answers the one it keeps
    expect(rpc).toHaveBeenLastCalledWith("join.save", { join: { ...declared, id: "", profileId: "p", database: "db" } });
    expect(declaredJoinsOf("p", "db").map((j) => j.id)).toEqual(["7"]);
    rpc.mockRejectedValue(new Error("no"));
    await expect(useUserJoins.getState().remove(join("7"))).rejects.toThrow("no");
    expect(declaredJoinsOf("p", "db")).toHaveLength(1);
    rpc.mockResolvedValue(undefined);
    await useUserJoins.getState().remove(join("7"));
    expect(declaredJoinsOf("p", "db")).toEqual([]);
  });
});
