// Phase D7: an engine that reads another engine's dialect (TiDB on MySQL's) adds its own statement words and built-in
// functions to tier-1 completion; the dialect's own engine (MySQL / MariaDB) is not offered them.
import { describe, expect, it } from "vitest";
import type { Engine } from "../../../ipc/contract";
import { complete } from "../complete";
import { builtinFunctions, statementStartKeywords } from "../keywords";

function labels(sql: string, engine?: Engine): string[] {
  const at = sql.indexOf("|");
  return complete({ text: sql.slice(0, at) + sql.slice(at + 1), offset: at, dialect: "mySql", ...(engine ? { engine } : {}), schema: null, autoAlias: false })
    .items.map((i) => i.label);
}

describe("TiDB's own words on MySQL's dialect", () => {
  it("offers TiDB's statements at a statement start on a TiDB tab only", () => {
    expect(labels("BAT|", "tiDb")).toContain("BATCH ON");
    expect(labels("FLASH|", "tiDb")).toContain("FLASHBACK TABLE");
    expect(labels("SPL|", "tiDb")).toContain("SPLIT TABLE");
    expect(labels("BAT|", "mySql")).not.toContain("BATCH ON");
    expect(labels("BAT|")).not.toContain("BATCH ON");
  });

  it("offers TiDB's functions in an expression on a TiDB tab only", () => {
    expect(labels("SELECT TIDB_V|", "tiDb")).toContain("TIDB_VERSION");
    expect(labels("SELECT TIDB_PARSE|", "tiDb")).toContain("TIDB_PARSE_TSO");
    expect(labels("SELECT TIDB_V|", "mySql")).not.toContain("TIDB_VERSION");
  });

  it("keeps the dialect's own lists unchanged and builds each engine's list once", () => {
    expect(statementStartKeywords("mySql")).not.toContain("BATCH ON");
    expect(builtinFunctions("mySql", "mySql")).toBe(builtinFunctions("mySql"));
    expect(builtinFunctions("mySql", "tiDb")).toBe(builtinFunctions("mySql", "tiDb"));
    expect(builtinFunctions("mySql", "tiDb")).toEqual(expect.arrayContaining([...builtinFunctions("mySql"), "TIDB_VERSION", "CURRENT_RESOURCE_GROUP"]));
  });
});
