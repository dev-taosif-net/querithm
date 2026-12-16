// Completion Phase 2 slice C4: names resolve as strictly as the server resolves them, on every engine. A name the server
// refuses for its case or its missing quotes finds no table and offers no columns; the object slot still offers the object
// as it is stored, quoted where it must be.
import { describe, it, expect } from "vitest";
import type { Dialect, NameRules, SnapColumn, SnapObject } from "../../../ipc/contract";
import { DIALECTS } from "../../../engines";
import { columnChoices } from "../../columnPicker";
import { expandWildcardAtOffset } from "../../expandWildcard";
import { tier1SignatureHelp } from "../../signature";
import { complete } from "../complete";
import { semanticSpans } from "../scanner";
import { buildSchemaIndex, findObject, fkReference, resolveTable } from "../schemaIndex";
import { resolveObjectAt } from "../sqlText";
import type { SchemaIndex } from "../types";
import { at } from "./fixture";

/** How the server reads names: the engine, or the MySQL server setting. */
interface Server { id: string; dialect: Dialect; schema: string; rules?: NameRules }
const SERVERS: Server[] = [
  { id: "SQL Server", dialect: "tsql", schema: "dbo" },
  { id: "PostgreSQL", dialect: "pg", schema: "public" },
  { id: "CockroachDB", dialect: "cockroachDb", schema: "public" },
  { id: "Oracle", dialect: "oracle", schema: "APP" },
  { id: "ClickHouse", dialect: "clickHouse", schema: "shop" },
  { id: "SQLite", dialect: "sqlite", schema: "main" },
  { id: "DuckDB", dialect: "duckDb", schema: "main" },
  // Not read (a first refresh, a failed read): names ignore case, as in tier 2.
  { id: "MySQL, not read", dialect: "mySql", schema: "shop" },
  { id: "MySQL / MariaDB, lower_case_table_names = 0", dialect: "mySql", schema: "shop", rules: { ansiQuotes: false, tableNamesCaseSensitive: true } },
  // TiDB's fixed value (2), and MySQL / MariaDB on Windows and macOS (1, 2).
  { id: "TiDB, lower_case_table_names = 2", dialect: "mySql", schema: "shop", rules: { ansiQuotes: false, tableNamesCaseSensitive: false } },
];
const folding = (s: Server) => ["pg", "cockroachDb", "oracle"].includes(s.dialect);
/** Tables, schemas and aliases compare exactly as written, unfolded. */
const exact = (s: Server) => s.dialect === "clickHouse" || !!s.rules?.tableNamesCaseSensitive;

const col = (name: string, ordinal: number, pk = false): SnapColumn => ({ name, type: "int", nullable: !pk, identity: false, computed: false, pk, ordinal });

/** A mixed-case table in the default schema and one in a mixed-case schema; `orders` as an unquoted CREATE stores it. */
function indexOf(s: Server): SchemaIndex {
  const N = (n: string) => (s.dialect === "oracle" ? n.toUpperCase() : n);
  const objects: SnapObject[] = [
    { id: 1, schema: s.schema, name: "empEmployeeBasicInfo", kind: "table", columns: [col("EmpId", 1, true), col("DeptId", 2)] },
    { id: 2, schema: "Saas", name: "Region", kind: "table", columns: [col("RegionId", 1, true), col("Title", 2)] },
    { id: 3, schema: s.schema, name: N("orders"), kind: "table", columns: [col(N("id"), 1, true), col(N("total"), 2)] },
  ];
  return buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: [], ...(s.rules ? { nameRules: s.rules } : {}) }, s.dialect, ["shop"], s.dialect === "oracle" ? "APP" : null);
}

const items = (s: Server, sql: string, idx = indexOf(s)) => {
  const { text, offset } = at(sql);
  return complete({ text, offset, dialect: s.dialect, schema: idx, autoAlias: false }).items;
};
/** The catalog columns offered: none is what an unresolved name gives. */
const columns = (s: Server, sql: string, idx = indexOf(s)) => items(s, sql, idx).filter((i) => i.kind === "column").map((i) => i.label.slice(i.label.lastIndexOf(".") + 1)).sort();

describe.each(SERVERS)("names resolve as the server resolves them: $id", (s) => {
  const q = (n: string) => DIALECTS[s.dialect].quote(n);
  const EMP = ["DeptId", "EmpId"];
  const ORDERS = s.dialect === "oracle" ? ["ID", "TOTAL"] : ["id", "total"];
  const REGION = ["RegionId", "Title"];
  const when = (found: boolean, cols: string[]) => (found ? cols : []);

  it("a table stored in mixed case", () => {
    const slots: ((t: string) => string)[] = [
      (t) => `SELECT e.| FROM ${t} e`, (t) => `SELECT * FROM ${t} e WHERE |`, (t) => `SELECT | FROM ${t}`, (t) => `SELECT ${t}.| FROM ${t}`,
      (t) => `UPDATE ${t} SET |`, (t) => `INSERT INTO ${t} (|`,
    ];
    for (const slot of slots) {
      const of = (t: string) => columns(s, slot(t));
      // As stored, unquoted: the engines that fold look up another name.
      expect(of("empEmployeeBasicInfo"), slot("t")).toEqual(when(!folding(s), EMP));
      expect(of("EMPEMPLOYEEBASICINFO"), slot("t")).toEqual(when(!folding(s) && !exact(s), EMP));
      expect(of("empemployeebasicinfo"), slot("t")).toEqual(when(!folding(s) && !exact(s), EMP));
      expect(of(q("empEmployeeBasicInfo")), slot("t")).toEqual(EMP);
      // Quoted: exact where case counts, and no different from unquoted elsewhere.
      expect(of(q("EMPEMPLOYEEBASICINFO")), slot("t")).toEqual(when(!folding(s) && !exact(s), EMP));
    }
  });

  it("a table stored as an unquoted name is: any case finds it where the engine folds", () => {
    const stored = s.dialect === "oracle" ? "ORDERS" : "orders";
    expect(columns(s, `SELECT o.| FROM ${stored} o`)).toEqual(ORDERS);
    expect(columns(s, "SELECT o.| FROM Orders o")).toEqual(when(!exact(s), ORDERS));
    expect(columns(s, `SELECT o.| FROM ${q(stored)} o`)).toEqual(ORDERS);
    expect(columns(s, `SELECT o.| FROM ${q("Orders")} o`)).toEqual(when(!exact(s) && !folding(s), ORDERS));
  });

  it("the schema's name", () => {
    expect(columns(s, "SELECT r.| FROM Saas.Region r")).toEqual(when(!folding(s), REGION));
    expect(columns(s, `SELECT r.| FROM ${q("Saas")}.${q("Region")} r`)).toEqual(REGION);
    expect(columns(s, "SELECT r.| FROM SAAS.Region r")).toEqual(when(!folding(s) && !exact(s), REGION));
    expect(columns(s, `SELECT r.| FROM ${q("SAAS")}.${q("Region")} r`)).toEqual(when(!folding(s) && !exact(s), REGION));
    // The qualifier in the object slot: the schema's tables, or nothing for a schema the server would not find.
    const tables = (sql: string) => items(s, sql).filter((i) => i.kind === "table").map((i) => i.label);
    expect(tables("SELECT * FROM SAAS.|")).toEqual(when(!folding(s) && !exact(s), ["Region"]));
    expect(tables(`SELECT * FROM ${q("Saas")}.|`)).toEqual(["Region"]);
  });

  it("an alias and a CTE's name", () => {
    const orders = s.dialect === "oracle" ? "ORDERS" : "orders";
    expect(columns(s, `SELECT Ebi.| FROM ${orders} Ebi`)).toEqual(ORDERS);
    expect(columns(s, `SELECT ebi.| FROM ${orders} Ebi`)).toEqual(when(!exact(s), ORDERS));
    expect(columns(s, `SELECT ebi.| FROM ${orders} ${q("Ebi")}`)).toEqual(when(!exact(s) && !folding(s), ORDERS));
    expect(columns(s, `SELECT ${q("Ebi")}.| FROM ${orders} ${q("Ebi")}`)).toEqual(ORDERS);
    expect(columns(s, `SELECT ${q("Ebi")}.| FROM ${orders} Ebi`)).toEqual(when(!folding(s), ORDERS));
    expect(columns(s, "WITH Recent AS (SELECT 1 AS n) SELECT r.| FROM Recent r")).toEqual(["n"]);
    expect(columns(s, "WITH Recent AS (SELECT 1 AS n) SELECT r.| FROM recent r")).toEqual(when(!exact(s), ["n"]));
    expect(columns(s, `WITH ${q("Recent")} AS (SELECT 1 AS n) SELECT r.| FROM recent r`)).toEqual(when(!exact(s) && !folding(s), ["n"]));
  });

  it("the object slot offers the object as it is stored, quoted where it must be", () => {
    const emp = (word: string) => items(s, `SELECT * FROM ${word}|`).find((i) => i.label === "empEmployeeBasicInfo");
    for (const word of ["empEmp", "EMPEMP", "empemp"]) {
      const hit = emp(word);
      expect(hit?.kind, word).toBe("table");
      expect(hit?.insertText ?? hit?.label, word).toBe(folding(s) ? '"empEmployeeBasicInfo"' : "empEmployeeBasicInfo");
    }
    // Inside an opened quote too.
    const open = s.dialect === "tsql" ? "[" : s.dialect === "mySql" || s.dialect === "clickHouse" ? "`" : '"';
    expect(emp(`${open}empEmp`)?.insertText).toBe(q("empEmployeeBasicInfo"));
  });

  it("hover, the column picker, * expansion, VALUES hints and semantic colours read names the same way", () => {
    const idx = indexOf(s);
    const refused = folding(s) || exact(s);
    const wrong = "EMPEMPLOYEEBASICINFO", right = q("empEmployeeBasicInfo");
    const hover = (sql: string) => { const { text, offset } = at(sql); return resolveObjectAt(text, offset, s.dialect, idx); };
    expect(hover(`SELECT * FROM ${right.slice(0, 3)}|${right.slice(3)}`)?.object?.id).toBe(1);
    expect(hover(`SELECT * FROM EMP|${wrong.slice(3)}`)?.object?.id).toBe(refused ? undefined : 1);
    expect(hover(`SELECT e.${q("EmpId")[0]}|${q("EmpId").slice(1)} FROM ${right} e`)?.column?.name).toBe("EmpId");
    // A column in another case: no column where columns fold or compare exactly; MySQL's ignore case at any setting.
    const sameColumn = !folding(s) && s.dialect !== "clickHouse";
    expect(hover(`SELECT e.EMP|ID FROM ${right} e`)?.column?.name).toBe(sameColumn ? "EmpId" : undefined);
    expect(hover(`SELECT e.${q("EmpId")[0]}|${q("EmpId").slice(1)} FROM ${wrong} e`)?.column?.name).toBe(refused ? undefined : "EmpId");
    expect(hover(`SELECT EMP|${wrong.slice(3)}.${q("EmpId")}`)?.object?.id).toBe(refused ? undefined : 1);

    const pick = (t: string) => { const { text, offset } = at(`SELECT | FROM ${t}`); return columnChoices(text, offset, s.dialect, idx)?.groups[0].columns.map((c) => c.name); };
    expect(pick(right)).toEqual(["EmpId", "DeptId"]);
    expect(pick(wrong)).toEqual(refused ? undefined : ["EmpId", "DeptId"]);
    const pickInsert = (t: string) => { const { text, offset } = at(`INSERT INTO ${t} (|`); return columnChoices(text, offset, s.dialect, idx)?.groups[0].columns.length; };
    expect(pickInsert(right)).toBe(2);
    expect(pickInsert(wrong)).toBe(refused ? undefined : 2);

    const star = (t: string) => expandWildcardAtOffset(`SELECT * FROM ${t}`, 7, s.dialect, idx)?.text;
    expect(star(right)).toContain("EmpId");
    expect(star(wrong) === undefined).toBe(refused);
    const aliasStar = (a: string, b: string) => expandWildcardAtOffset(`SELECT ${a}.* FROM ${right} ${b}`, 7 + a.length + 1, s.dialect, idx)?.text;
    expect(aliasStar("e", "e")).toContain("EmpId");
    expect(aliasStar("E", "e") === undefined).toBe(exact(s));

    const hint = (t: string) => { const { text, offset } = at(`INSERT INTO ${t} VALUES (|`); return tier1SignatureHelp(text, offset, s.dialect, idx)?.parameters.length; };
    expect(hint(right)).toBe(2);
    expect(hint(wrong)).toBe(refused ? undefined : 2);

    const cte = "WITH Recent AS (SELECT 1 AS n) SELECT * FROM recent";
    expect(semanticSpans(cte, s.dialect, 0, cte.length, idx).filter((x) => x.kind === "cte")).toHaveLength(exact(s) ? 1 : 2);
  });

  it("two tables whose names differ only in case", () => {
    const t = (id: number, name: string, c: string): SnapObject => ({ id, schema: s.schema, name, kind: "table", columns: [col(c, 1)] });
    const idx = buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects: [t(1, "Log", "a"), t(2, "LOG", "b"), t(3, "log", "c")], fks: [], ...(s.rules ? { nameRules: s.rules } : {}) }, s.dialect, ["shop"], "APP");
    if (!folding(s) && !exact(s)) return; // one name there: the server holds no such pair
    for (const [name, c] of [["Log", "a"], ["LOG", "b"], ["log", "c"]]) {
      expect(columns(s, `SELECT x.| FROM ${q(name)} x`, idx)).toEqual([c]);
      expect(columns(s, `SELECT x.| FROM ${q(s.schema)}.${q(name)} x`, idx)).toEqual([c]);
    }
    const bare = s.dialect === "oracle" ? "b" : folding(s) ? "c" : "a";
    expect(columns(s, "SELECT x.| FROM Log x", idx)).toEqual([bare]);
  });
});

describe("what the server's name rules change besides tables", () => {
  const server = (id: string) => SERVERS.find((s) => s.id.startsWith(id))!;
  it("MySQL with lower_case_table_names = 0: routines and columns ignore case, information_schema is read in any case", () => {
    const idx = buildSchemaIndex({
      profileId: "p", database: "shop", status: "fresh", fks: [], nameRules: { ansiQuotes: false, tableNamesCaseSensitive: true },
      objects: [
        { id: 1, schema: "shop", name: "total_of", kind: "func" }, { id: 2, schema: "information_schema", name: "TABLES", kind: "view", columns: [col("TABLE_NAME", 1)] },
        { id: 3, schema: "shop", name: "orders", kind: "table", columns: [col("id", 1), col("total", 2)] },
      ],
    }, "mySql", ["shop", "Shop"]);
    expect(idx.databases).toEqual(["shop", "Shop"]);
    expect(findObject(idx, "TOTAL_OF", "shop", new Set(["func"]))?.id).toBe(1);
    expect(findObject(idx, "total_of", "SHOP", new Set(["func"]))).toBeUndefined(); // another database
    expect(findObject(idx, "tables", "INFORMATION_SCHEMA")?.id).toBe(2);
    const my = server("MySQL / MariaDB");
    expect(columns(my, "INSERT INTO orders (ID, |", idx)).toEqual(["total"]);
  });
  it.each([["pg", '"Id"', "id"], ["oracle", '"id"', "ID"], ["clickHouse", "Id", "id"]] as const)("%s: two columns that differ only in case are two", (dialect, quoted, plain) => {
    const other = quoted.replaceAll('"', "");
    const s = SERVERS.find((x) => x.dialect === dialect)!;
    const t = dialect === "oracle" ? "T" : "t";
    const idx = buildSchemaIndex({
      profileId: "p", database: "shop", status: "fresh",
      objects: [{ id: 1, schema: s.schema, name: t, kind: "table", columns: [col(plain, 1), col(other, 2), col("X", 3)] }, { id: 2, schema: s.schema, name: "U", kind: "table", columns: [col("X", 1)] }],
      fks: [{ name: "fk", parent: 1, referenced: 2, columns: [{ parent: other, referenced: "X" }] }],
    }, dialect, ["shop"], "APP");
    expect(columns(s, `INSERT INTO t (${plain}, |`, idx)).toEqual([other, "X"].sort());
    expect(columns(s, `INSERT INTO t (${quoted}, |`, idx)).toEqual([plain, "X"].sort());
    expect(columns(s, "SELECT d.| FROM (SELECT * FROM t) d", idx)).toEqual([plain, other, "X"].sort());
    expect(fkReference(idx, 1, other)).toBe(`${s.schema}.U.X`);
    expect(fkReference(idx, 1, plain)).toBeUndefined();
  });
  it("PostgreSQL: a three-part name's database folds too", () => {
    const pg = server("PostgreSQL");
    const idx = indexOf(pg);
    const ref = { name: "orders", schema: "public", isCte: false, isDerived: false };
    expect(resolveTable(idx, { ...ref, database: "SHOP" })?.id).toBe(3);
    expect(resolveTable(idx, { ...ref, database: "SHOP", databaseQuoted: true })).toBeUndefined();
    expect(resolveTable(idx, { ...ref, database: "shop", databaseQuoted: true })?.id).toBe(3);
  });
});

// The review of C4 (2026-12-16): each case failed before its fix.
describe("names resolve as the server resolves them: review fixes", () => {
  const server = (dialect: Dialect) => SERVERS.find((x) => x.dialect === dialect)!;
  const index = (dialect: Dialect, objects: SnapObject[], databases = ["shop"], rules?: NameRules) =>
    buildSchemaIndex({ profileId: "p", database: "shop", status: "fresh", objects, fks: [], ...(rules ? { nameRules: rules } : {}) }, dialect, databases, dialect === "oracle" ? "APP" : null);
  const table = (dialect: Dialect, id: number, name: string, ...cols: string[]): SnapObject => ({ id, schema: server(dialect).schema, name, kind: "table", columns: cols.map((c, i) => col(c, i + 1)) });

  it("letters outside A–Z, as each engine folds them", () => {
    const cases: [Dialect, string, string, boolean][] = [
      ["oracle", "STRAßE", "straße", true], ["oracle", "STRAßE", "STRAßE", true], ["oracle", "STRAßE", "strasse", false],
      ["cockroachDb", "äpfel", "ÄPFEL", true], ["cockroachDb", "äpfel", "A\u0308PFEL", true], ["cockroachDb", "äpfel", '"A\u0308pfel"', false], ["cockroachDb", "Äpfel", '"A\u0308pfel"', true],
      ["pg", "Äpfel", "ÄPFEL", true], ["pg", "äpfel", "ÄPFEL", false],
    ];
    for (const [d, stored, written, found] of cases) {
      const idx = index(d, [table(d, 1, stored, "X")]);
      const label = `${d}: ${stored} as ${written}`;
      expect(columns(server(d), `SELECT s.| FROM ${written} s`, idx), label).toEqual(found ? ["X"] : []);
      const sql = `SELECT * FROM ${written}`;
      expect(resolveObjectAt(sql, sql.length - 2, d, idx)?.object?.id, label).toBe(found ? 1 : undefined);
    }
  });

  it("schemas and databases that differ only in case are two where the server tells them apart", () => {
    const listed = (dialect: Dialect, sql: string, kind: string, rules?: NameRules) => {
      const idx = index(dialect, [{ id: 1, schema: "Sales", name: "a", kind: "table" }, { id: 2, schema: "sales", name: "b", kind: "table" }], ["Arch", "arch"], rules);
      return items(server(dialect), sql, idx).filter((i) => i.kind === kind && /^(sales|arch)$/i.test(i.label)).map((i) => i.label).sort();
    };
    const lctn0 = { ansiQuotes: false, tableNamesCaseSensitive: true };
    for (const d of ["pg", "cockroachDb", "oracle", "clickHouse"] as const) expect(listed(d, "SELECT * FROM |", "schema"), d).toEqual(["Sales", "sales"]);
    expect(listed("mySql", "SELECT * FROM |", "schema", lctn0)).toEqual(["Sales", "sales"]);
    expect(listed("mySql", "USE |", "database", lctn0)).toEqual(["Arch", "arch"]);
    expect(listed("mySql", "USE |", "database")).toEqual(["Arch"]);
    expect(listed("tsql", "SELECT * FROM |", "schema")).toEqual(["Sales"]);
  });

  it("columns the statement writes unquoted are one where they fold to one name", () => {
    const listed = (d: Dialect, list: string) => items(server(d), `WITH a AS (SELECT ${list}) SELECT a.|`).filter((i) => i.kind === "column").map((i) => i.label);
    for (const d of ["pg", "cockroachDb", "oracle"] as const) {
      expect(listed(d, "1 AS Id, 2 AS id"), d).toEqual(["Id"]);
      expect(listed(d, '1 AS "Id", 2 AS id').sort(), d).toEqual(["Id", "id"]);
    }
    expect(listed("clickHouse", "1 AS Id, 2 AS id").sort()).toEqual(["Id", "id"]);
    expect(listed("tsql", "1 AS Id, 2 AS id")).toEqual(["Id"]);
  });

  it.each(["pg", "cockroachDb", "oracle", "clickHouse"] as const)("%s: * of a CTE named like a table never expands to the table's columns", (d) => {
    const N = (n: string) => (d === "oracle" ? n.toUpperCase() : n);
    const idx = index(d, [table(d, 1, N("orders"), N("id"), N("total")), table(d, 2, N("src"), N("x"))]);
    const star = (sql: string) => expandWildcardAtOffset(sql, sql.lastIndexOf("*"), d, idx)?.text;
    expect(star("SELECT * FROM orders")).toBe(`${N("id")}, ${N("total")}`);
    expect(star("WITH orders AS (SELECT * FROM src) SELECT * FROM orders")).toBeUndefined();
    expect(star("WITH orders AS (SELECT * FROM src) SELECT o.* FROM orders o")).toBeUndefined();
  });

  it("Oracle: * of a table over a database link never expands to the local table's columns", () => {
    const idx = index("oracle", [table("oracle", 1, "EMP", "EMPNO", "ENAME")]);
    const star = (sql: string) => expandWildcardAtOffset(sql, 7, "oracle", idx)?.text;
    expect(star("SELECT * FROM emp")).toBe("EMPNO, ENAME");
    expect(star("SELECT * FROM emp@remote")).toBeUndefined();
    expect(star("SELECT * FROM app.emp@remote.example.com e")).toBeUndefined();
  });

  it("an INSERT into another database's table offers none of this database's columns", () => {
    const of = (d: Dialect, target: string) => {
      const N = (n: string) => (d === "oracle" ? n.toUpperCase() : n);
      const idx = index(d, [table(d, 1, N("orders"), N("id"), N("total"))], ["shop", "other"]);
      const list = at(`INSERT INTO ${target} (|`), hint = at(`INSERT INTO ${target} VALUES (|`);
      return [
        columns(server(d), `INSERT INTO ${target} (|`, idx).length, items(server(d), `INSERT INTO ${target} |`, idx).filter((i) => i.label.includes("VALUES (…)")).length > 0 ? 1 : 0,
        columnChoices(list.text, list.offset, d, idx)?.groups[0].columns.length ?? 0, tier1SignatureHelp(hint.text, hint.offset, d, idx)?.parameters.length ?? 0,
      ];
    };
    expect(of("tsql", "shop.dbo.orders")).toEqual([2, 1, 2, 2]);
    expect(of("tsql", "SHOP..orders")).toEqual([2, 1, 2, 2]);
    expect(of("tsql", "other.dbo.orders")).toEqual([0, 0, 0, 0]);
    expect(of("tsql", "[other]..orders")).toEqual([0, 0, 0, 0]);
    for (const d of ["pg", "cockroachDb"] as const) {
      expect(of(d, "SHOP.public.orders"), d).toEqual([2, 1, 2, 2]);
      expect(of(d, '"SHOP".public.orders'), d).toEqual([0, 0, 0, 0]);
      expect(of(d, "other.public.orders"), d).toEqual([0, 0, 0, 0]);
    }
    expect(of("duckDb", "other.main.orders")).toEqual([0, 0, 0, 0]);
    expect(of("mySql", "other.orders")).toEqual([0, 0, 0, 0]);
    expect(of("clickHouse", "other.orders")).toEqual([0, 0, 0, 0]);
  });
});
