import { beforeEach, describe, expect, it } from "vitest";
import { MAX_DETAILS, restoreExpansion, savedExpansion, useExplorer } from "../explorerState";

beforeEach(() => useExplorer.setState({ expanded: new Set() }));

describe("saved expansion", () => {
  it("keeps the most recently opened 2000 keys, not the oldest; reopening a key makes it recent", () => {
    const keys = Array.from({ length: 2100 }, (_, n) => `s:p${n}`);
    useExplorer.setState({ expanded: new Set(keys) });
    useExplorer.getState().toggle("s:p0", false);
    useExplorer.getState().toggle("s:p0", true);
    const saved = savedExpansion();
    expect(saved).toHaveLength(2000);
    expect(saved.at(-1)).toBe("s:p0");
    expect(saved).not.toContain("s:p1");
    expect(saved).toContain("s:p2099");
  });

  it("restores only well-formed keys, at most 2000, the most recent ones", () => {
    restoreExpansion(["s:a", 7, "bogus", "db:a:AppDb", "x".repeat(3000)]);
    expect([...useExplorer.getState().expanded]).toEqual(["s:a", "db:a:AppDb"]);
    useExplorer.setState({ expanded: new Set() });
    restoreExpansion(Array.from({ length: 2005 }, (_, n) => `s:q${n}`));
    expect(useExplorer.getState().expanded.size).toBe(2000);
    expect(useExplorer.getState().expanded.has("s:q2004")).toBe(true);
    restoreExpansion("not a list");
    expect(useExplorer.getState().expanded.size).toBe(2000);
  });
});

describe("details and folder filters (H7)", () => {
  const cell = (d: unknown = { indexes: [], foreignKeys: [], referencedBy: [] }) => ({ o: {} as never, d } as never);
  beforeEach(() => useExplorer.setState({ details: {}, folderFilters: {}, expanded: new Set() }));

  it("keeps at most MAX_DETAILS objects' details, dropping the oldest not expanded or loading", () => {
    useExplorer.setState({ expanded: new Set(["o:p:db:table:dbo.t0"]) });
    const details: Record<string, never> = {};
    for (let i = 0; i < MAX_DETAILS + 5; i++) details[`o:p:db:table:dbo.t${i}`] = cell(i === 1 ? "loading" : undefined);
    useExplorer.getState().set({ details });
    const kept = Object.keys(useExplorer.getState().details);
    expect(kept).toHaveLength(MAX_DETAILS);
    expect(kept).toContain("o:p:db:table:dbo.t0"); // expanded
    expect(kept).toContain("o:p:db:table:dbo.t1"); // loading
    expect(kept).not.toContain("o:p:db:table:dbo.t2"); // the oldest others went
    expect(kept).toContain(`o:p:db:table:dbo.t${MAX_DETAILS + 4}`);
  });

  it("forgetProfile drops one profile's details and filters only; a cleared filter is not kept as a key", () => {
    useExplorer.getState().set({
      details: { "o:p1:db:table:dbo.a": cell(), "o:p10:db:table:dbo.b": cell() },
      folderFilters: { "c:p1:db:tables": "ord", "c:p10:db:tables": "x", "c:p10:db:views": "" },
    });
    expect(Object.keys(useExplorer.getState().folderFilters)).toEqual(["c:p1:db:tables", "c:p10:db:tables"]);
    useExplorer.getState().forgetProfile("p1");
    expect(Object.keys(useExplorer.getState().details)).toEqual(["o:p10:db:table:dbo.b"]);
    expect(Object.keys(useExplorer.getState().folderFilters)).toEqual(["c:p10:db:tables"]);
  });
});
