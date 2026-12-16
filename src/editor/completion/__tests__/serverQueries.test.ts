// The texts completion writes that the server engines run (fixtures/serverQueries.ts): this test owns the committed file, the
// sidecar's CompletionOnServersTests (QUERITHM_IT=1) says whether each server takes them and returns what it returned before.
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { KEYS, TABLES } from "./fixtures/addedJoins";
import { serverQueries } from "./fixtures/serverQueries";

const FILE = fileURLToPath(new URL("../../../../sidecar/Querithm.Tests/Integration/server-queries.json", import.meta.url));

describe("texts for the server engines", () => {
  const all = serverQueries();
  it("are the ones the sidecar runs", () => {
    const lines = (xs: readonly unknown[]) => `[\n${xs.map((x) => JSON.stringify(x)).join(",\n")}]`;
    const text = `{"tables":${JSON.stringify(TABLES)},\n"keys":${JSON.stringify(KEYS)},\n"engines":[\n${all.map((e) => `{"engine":${JSON.stringify(e.engine)},\n"added":${lines(e.added)},\n"joins":${lines(e.joins)},\n"postfix":${lines(e.postfix)}}`).join(",\n")}\n]}\n`;
    if (process.env.QUERITHM_WRITE_FIXTURES === "1") writeFileSync(FILE, text);
    expect(existsSync(FILE) && readFileSync(FILE, "utf8").replace(/\r\n/g, "\n") === text, "run QUERITHM_WRITE_FIXTURES=1 pnpm vitest run serverQueries, then the .NET test CompletionOnServers on the fixture").toBe(true);
  });
  it.each(all)("$engine: every kind of row is among them", (e) => {
    expect([e.added.length > 100, e.joins.length > 30, e.postfix.length > 40], `${e.added.length} ${e.joins.length} ${e.postfix.length}`).toEqual([true, true, true]);
  });
});
