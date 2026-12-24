// "Remember this join" (completion Phase 2 slice 3): what the ON at the cursor says, on every engine.
import { describe, expect, it } from "vitest";
import type { Dialect } from "../../../ipc/contract";
import { joinText, joinToRemember } from "../joinAt";
import { buildSchemaIndex, fkReference } from "../schemaIndex";
import type { DeclaredJoin } from "../types";
import { at } from "./fixture";

const SCHEMA: Record<Dialect, string> = { tsql: "dbo", pg: "public", mySql: "shop", oracle: "APP", sqlite: "main", duckDb: "main", clickHouse: "shop", cockroachDb: "public", cql: "shop" };
const N = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);

function index(d: Dialect, declared: DeclaredJoin[] = []) {
  const table = (id: number, name: string, columns: string) => ({ id, schema: SCHEMA[d], name: N(d, name), kind: "table" as const,
    columns: columns.split(" ").map((c, i) => ({ name: N(d, c.replace("*", "")), type: "bigint", nullable: true, identity: false, computed: false, pk: c.endsWith("*"), ordinal: i + 1 })) });
  const idx = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh",
    objects: [table(1, "employees", "id* boss"), table(2, "tickets", "id* opened_by dept_no team_no"), table(3, "teams", "dept_no* team_no* lead"), table(4, "orders", "id* employee_id")],
    fks: [{ name: "fk", parent: 4, referenced: 1, columns: [{ parent: N(d, "employee_id"), referenced: N(d, "id") }] }] }, d, ["shop"], "APP");
  idx.declaredJoins = () => declared;
  return idx;
}
const said = (d: Dialect, sql: string, idx = index(d)) => {
  const { text, offset } = at(sql);
  const j = joinToRemember(text, offset, d, idx);
  return j && joinText(j).toLowerCase();
};

// CQL has no join: singleTable.test.ts checks that none is read there.
describe.each((Object.keys(SCHEMA) as Dialect[]).filter((d) => d !== "cql"))("%s", (d) => {
  it("reads the columns compared, whichever side is written first, and points at the key", () => {
    for (const cond of ["e.id = t.opened_by|", "t.opened_by| = e.id", "|e.id = t.opened_by", "(e.id = t.opened_by)|"])
      expect(said(d, `SELECT * FROM tickets t JOIN employees e ON ${cond} WHERE t.id = 1`), cond).toBe("tickets.opened_by → employees.id");
    expect(said(d, "SELECT * FROM employees JOIN tickets ON employees.id = tickets.opened_by|")).toBe("tickets.opened_by → employees.id");
    expect(said(d, "SELECT * FROM tickets t JOIN teams m ON m.dept_no = t.dept_no AND m.team_no = t.team_no|")).toBe("tickets.(dept_no, team_no) → teams.(dept_no, team_no)");
    expect(said(d, "SELECT * FROM employees e JOIN employees b ON b.id = e.boss|")).toBe("employees.boss → employees.id");
  });
  it("keeps the names as they are stored", () => {
    const { text, offset } = at("SELECT * FROM tickets t JOIN employees e ON e.id = t.opened_by|");
    expect(joinToRemember(text, offset, d, index(d))).toEqual({ schema: SCHEMA[d], table: N(d, "tickets"), columns: [N(d, "opened_by")], refSchema: SCHEMA[d], refTable: N(d, "employees"), refColumns: [N(d, "id")] });
  });
  it("keeps nothing of a condition that is more than equal columns", () => {
    for (const cond of [
      "(e.id = t.opened_by OR e.id = t.id)", "(NOT e.id = t.opened_by)", "NOT (e.id = t.opened_by)", "e.id = t.opened_by + 1", "2 * t.opened_by = e.id", "e.id = COALESCE(t.opened_by, 0)", "ABS(e.id) = t.opened_by",
      "e.id = t.opened_by AND t.id > 5", "e.id = t.opened_by AND t.dept_no IS NULL", "e.id = t.opened_by AND t.id IN (1, 2)", "e.id = t.opened_by AND e.id = t.id", "e.id = t.opened_by AND",
      "e.id = CASE WHEN t.opened_by = e.boss THEN 1 END",
    ]) expect(said(d, `SELECT * FROM tickets t JOIN employees e ON |${cond}`), cond).toBeNull();
    for (const [after, pairs] of [["AND (t.team_no = e.boss)", "tickets.(opened_by, team_no) → employees.(id, boss)"], ["ORDER BY 1", "tickets.opened_by → employees.id"], ["JOIN teams m ON m.lead = e.id", "tickets.opened_by → employees.id"]])
      expect(said(d, `SELECT * FROM tickets t JOIN employees e ON |e.id = t.opened_by ${after}`), after).toBe(pairs);
  });
  it("says nothing where there is nothing to keep", () => {
    for (const sql of [
      "SELECT * FROM orders o JOIN employees e ON e.id = o.employee_id|", // a foreign key
      "SELECT * FROM tickets t JOIN employees e ON e.id = t.opened_by WHERE t.id = e.id|", "SELECT * FROM tickets t JOIN employees e ON e.id = 5|",
      "SELECT * FROM tickets t JOIN employees e ON e.id = t.opened_by OR e.boss = t.opened_by|", "SELECT * FROM tickets t JOIN employees e ON e.id = t.nothing|",
      "SELECT * FROM tickets t JOIN elsewhere e ON e.id = t.opened_by|", "SELECT * FROM tickets t JOIN (SELECT id FROM employees) e ON e.id = t.opened_by|", "SELECT 1|", "",
    ]) expect(said(d, sql.includes("|") ? sql : `${sql}|`), sql).toBeNull();
    const kept: DeclaredJoin = { schema: SCHEMA[d], table: N(d, "tickets"), columns: [N(d, "opened_by")], refSchema: SCHEMA[d], refTable: N(d, "employees"), refColumns: [N(d, "id")] };
    expect(said(d, "SELECT * FROM tickets t JOIN employees e ON e.id = t.opened_by|", index(d, [kept]))).toBeNull();
    // It counts as a key in a column's detail and hover too, while its table is there.
    expect(fkReference(index(d, [kept]), 2, N(d, "opened_by"))).toBe(`${SCHEMA[d]}.${N(d, "employees")}.${N(d, "id")}`);
    expect(fkReference(index(d, [{ ...kept, refTable: "gone" }]), 2, N(d, "opened_by"))).toBeUndefined();
  });
});

it("schemas are shown only where they differ", () => {
  expect(joinText({ schema: "sales", table: "a", columns: ["x"], refSchema: "hr", refTable: "b", refColumns: ["y"] })).toBe("sales.a.x → hr.b.y");
  const same: DeclaredJoin = { schema: "hr", table: "a", columns: ["x"], refSchema: "hr", refTable: "b", refColumns: ["y"] };
  expect([joinText(same), joinText(same, true)]).toEqual(["a.x → b.y", "hr.a.x → hr.b.y"]);
});
