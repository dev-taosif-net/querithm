// Owner request 2026-12-14: a column list shows the primary-key columns first, then the rest as they rank (usage,
// then name). Every dialect: the ranking is tier 1's, shared, but each dialect resolves the table its own way.
import { describe, expect, it } from "vitest";
import type { Dialect, SnapColumn } from "../../../ipc/contract";
import { DIALECT_LIST } from "../../../engines";
import { buildSchemaIndex } from "../schemaIndex";
import { itemsOf } from "./fixture";

const col = (name: string, ordinal: number, pk = false): SnapColumn => ({ name, type: "int", nullable: !pk, identity: false, computed: false, pk, ordinal });

/** Names as each engine's catalog stores them: Oracle upper case. */
const named = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);

function indexFor(d: Dialect) {
  const n = (s: string) => named(d, s);
  return buildSchemaIndex({
    profileId: "p", database: "db", status: "fresh", fks: [],
    objects: [
      // The key is neither first by name nor by position.
      { id: 1, schema: n("saas"), name: n("emp"), kind: "table", columns: [col(n("Name"), 1), col(n("Age"), 2), col(n("EmpId"), 3, true)] },
      // A composite key.
      { id: 2, schema: n("saas"), name: n("roster"), kind: "table", columns: [col(n("Note"), 1), col(n("Year"), 2, true), col(n("Badge"), 3, true)] },
    ],
  }, d, ["db"]);
}

const columns = (d: Dialect, sql: string, usage?: Map<string, number>) =>
  itemsOf(sql, d, indexFor(d), usage).filter((i) => i.kind === "column").map((i) => i.label);

// CQL has no alias, and a known key orders its columns by its own rules (singleTable.test.ts); without one, as here.
const SQL = DIALECT_LIST.filter((d) => d !== "cql");

describe("primary-key columns come first in a column list, on every dialect", () => {
  it("cql", () => {
    for (const sql of ["select * from saas.emp where |", "select * from saas.emp where Age = 1 and |", "select * from saas.emp order by |", "select | from saas.emp"]) expect(columns("cql", sql), sql).toEqual(["EmpId", "Name", "Age"]);
    expect(columns("cql", "select * from saas.roster where |").slice(0, 2)).toEqual(["Year", "Badge"]);
    expect(columns("cql", "select * from saas.emp where na|")).toEqual(["Name"]);
  });

  for (const d of SQL) {
    const n = (s: string) => named(d, s);
    it(d, () => {
      for (const sql of [
        "select * from saas.emp ebi where |",
        "select * from saas.emp ebi where ebi.Age = 1 and |",
        "select * from saas.emp ebi order by |",
        "select | from saas.emp ebi",
      ]) expect(columns(d, sql)[0], `${d}: ${sql}`).toBe(`ebi.${n("EmpId")}`);
      // After a typed qualifier, and with no alias: bare names, the key still first.
      expect(columns(d, "select * from saas.emp ebi where ebi.|")[0]).toBe(n("EmpId"));
      expect(columns(d, "select * from saas.emp where |")[0]).toBe(n("EmpId"));
      // The rest keep their order (by name here: no usage).
      expect(columns(d, "select * from saas.emp ebi where |")).toEqual([`ebi.${n("EmpId")}`, `ebi.${n("Age")}`, `ebi.${n("Name")}`]);
      // A composite key: both key columns before the rest.
      expect(columns(d, "select * from saas.roster r where |").slice(0, 2).sort()).toEqual([`r.${n("Badge")}`, `r.${n("Year")}`].sort());
    });
  }

  // Review 2026-12-14: with the key ahead of everything, typing `Status` listed the key StatusId first, and Tab took it.
  it("a column named exactly as typed comes before a key that only starts with it", () => {
    for (const d of SQL) {
      const n = (s: string) => named(d, s);
      const idx = buildSchemaIndex({
        profileId: "p", database: "db", status: "fresh", fks: [],
        objects: [{ id: 1, schema: n("saas"), name: n("lookup"), kind: "table", columns: [col(n("StatusId"), 1, true), col(n("Status"), 2)] }],
      }, d, ["db"]);
      const cols = itemsOf("select * from saas.lookup s where s.Status|", d, idx).filter((i) => i.kind === "column").map((i) => i.label);
      expect(cols.slice(0, 2), d).toEqual([n("Status"), n("StatusId")]);
      // Nothing typed: the key first again.
      expect(itemsOf("select * from saas.lookup s where |", d, idx).filter((i) => i.kind === "column")[0].label, d).toBe(`s.${n("StatusId")}`);
    }
  });

  // OPEN-ITEMS 2026-12-14 (3)/(9): "exact" came from the shortest match string (`No`, two letters like `or`), not the one
  // that matched (`ord.No`), so a short column ranked above the key after a word that only matched its alias.
  it("a word that matches only the alias ranks no column as typed exactly: the key stays first", () => {
    for (const d of SQL) {
      const n = (s: string) => named(d, s);
      const idx = buildSchemaIndex({
        profileId: "p", database: "db", status: "fresh", fks: [],
        objects: [{ id: 1, schema: n("saas"), name: n("orders"), kind: "table", columns: [col(n("EmpId"), 1, true), col(n("No"), 2)] }],
      }, d, ["db"]);
      const cols = itemsOf("select * from saas.orders ord where or|", d, idx).filter((i) => i.kind === "column").map((i) => i.label);
      expect(cols.slice(0, 2), d).toEqual([`ord.${n("EmpId")}`, `ord.${n("No")}`]);
      // A column named as typed still comes first.
      const no = itemsOf("select * from saas.orders ord where no|", d, idx).filter((i) => i.kind === "column").map((i) => i.label);
      expect(no[0], d).toBe(`ord.${n("No")}`);
    }
  });

  it("not in an UPDATE's SET list: the key is the column least likely to be set", () => {
    const sets = itemsOf("update saas.emp set |", "tsql", indexFor("tsql")).filter((i) => i.kind === "column").map((i) => i.label);
    expect(sets.slice(0, 3)).toEqual(["Age", "EmpId", "Name"]);
  });

  it("the key stays first over a column used more often, and a typed word still ranks by how it matches", () => {
    const usage = new Map([["name", 50], ["ebi.name", 50]]);
    expect(columns("tsql", "select * from saas.emp ebi where |", usage)).toEqual(["ebi.EmpId", "ebi.Name", "ebi.Age"]);
    // `na` matches Name by prefix and not EmpId at all: the key is no reason to show a column that does not match.
    expect(columns("tsql", "select * from saas.emp ebi where na|")[0]).toBe("ebi.Name");
  });
});
