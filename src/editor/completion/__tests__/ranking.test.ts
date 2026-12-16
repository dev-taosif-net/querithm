// What comes first in a list and why (completion Phase 2 slice 2), per engine, on a schema the benchmark does not have.
// Nothing here hides an item: what is ranked down is still in the list.
import { describe, expect, it } from "vitest";
import type { Dialect, Engine, SchemaSnapshot, SnapFk, SnapObject } from "../../../ipc/contract";
import { complete } from "../complete";
import { buildSchemaIndex } from "../schemaIndex";

type E = { name: string; dialect: Dialect; engine: Engine; schema: string; text: string; number: string; date: string };
const ENGINES: E[] = [
  { name: "SQL Server", dialect: "tsql", engine: "mssql", schema: "dbo", text: "nvarchar(50)", number: "decimal(12,2)", date: "datetime2" },
  { name: "PostgreSQL", dialect: "pg", engine: "pg", schema: "public", text: "character varying(50)", number: "numeric(12,2)", date: "timestamp with time zone" },
  { name: "MySQL", dialect: "mySql", engine: "mySql", schema: "lab", text: "varchar(50)", number: "decimal(12,2)", date: "datetime" },
  { name: "Oracle", dialect: "oracle", engine: "oracle", schema: "APP", text: "VARCHAR2(50)", number: "NUMBER(12,2)", date: "DATE" },
  { name: "SQLite", dialect: "sqlite", engine: "sqlite", schema: "main", text: "TEXT", number: "REAL", date: "DATETIME" },
  { name: "DuckDB", dialect: "duckDb", engine: "duckDb", schema: "main", text: "VARCHAR", number: "DECIMAL(12,2)", date: "TIMESTAMP" },
  { name: "ClickHouse", dialect: "clickHouse", engine: "clickHouse", schema: "lab", text: "LowCardinality(String)", number: "Nullable(Decimal(12, 2))", date: "DateTime64(3)" },
  { name: "CockroachDB", dialect: "cockroachDb", engine: "cockroachDb", schema: "public", text: "STRING", number: "DECIMAL(12,2)", date: "TIMESTAMPTZ" },
  { name: "TiDB", dialect: "mySql", engine: "tiDb", schema: "lab", text: "varchar(50)", number: "decimal(12,2)", date: "datetime" },
];

/** A hospital's wards, patients, doctors and visits; `fks`: with declared keys, or by their names alone. */
function schemaOf(e: E, fks = true) {
  const N = (s: string) => (e.dialect === "oracle" ? s.toUpperCase() : s);
  const T = { id: "bigint", t: e.text, n: e.number, d: e.date };
  const table = (id: number, name: string, cols: string): SnapObject => ({
    id, schema: e.schema, name: N(name), kind: "table",
    columns: cols.split(" ").map((c, i) => { const [col, type] = c.split(":"); return { name: N(col), type: T[type as keyof typeof T], nullable: i > 0, identity: false, computed: false, pk: i === 0, ordinal: i + 1 }; }),
  });
  const fk = (parent: number, column: string, referenced: number): SnapFk => ({ name: `fk_${parent}_${column}`, parent, referenced, columns: [{ parent: N(column), referenced: N("id") }] });
  const snapshot: SchemaSnapshot = {
    profileId: "p", database: "lab", status: "fresh",
    objects: [
      table(1, "wards", "id:id title:t floor:n opened:d"),
      table(2, "patients", "id:id ward_id:id surname:t weight:n born:d code:t"),
      table(3, "doctors", "id:id boss_id:id surname:t salary:n hired:d"),
      table(4, "visits", "id:id patient_id:id doctor_id:id notes:t cost:n began:d ended:d code:t"),
    ],
    fks: fks ? [fk(2, "ward_id", 1), fk(3, "boss_id", 3), fk(4, "patient_id", 2), fk(4, "doctor_id", 3)] : [],
  };
  return buildSchemaIndex(snapshot, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
}

function items(e: E, marked: string, opts: { fks?: boolean; usage?: Map<string, number> } = {}) {
  const at = marked.indexOf("|");
  return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect: e.dialect, engine: e.engine, schema: schemaOf(e, opts.fks ?? true), usage: opts.usage }).items;
}
const labels = (e: E, marked: string, opts = {}) => items(e, marked, opts).map((i) => i.label.toLowerCase());
const each = (what: string, f: (e: E) => void) => { for (const e of ENGINES) it(`${e.name}: ${what}`, () => f(e)); };

describe("a query after an opening parenthesis in FROM", () => {
  each("SELECT stands above the tables, which stay", (e) => {
    for (const sql of ["SELECT 1 FROM (|", "SELECT 1 FROM (S|", "SELECT 1 FROM patients p JOIN (|", "SELECT 1 FROM patients p LEFT JOIN (sel|"]) expect(labels(e, sql)[0], sql).toBe("select");
    expect(labels(e, "SELECT 1 FROM patients p JOIN (|")).toEqual(expect.arrayContaining(["visits", "wards"]));
    // Without the parenthesis a table comes first, and a table that starts with the word before SELECT inside it too late to matter.
    expect(labels(e, "SELECT 1 FROM |")[0]).not.toBe("select");
    expect(labels(e, "SELECT 1 FROM (v|")[0]).toBe("visits");
  });
});

/** The columns of a list, first to last. */
const columns = (e: E, marked: string, opts = {}) => items(e, marked, opts).filter((i) => i.kind === "column").map((i) => i.label.toLowerCase());

describe("a value compared with a column", () => {
  const both = "FROM visits v JOIN patients p ON";
  each("the other end of its foreign key first, both ways, in every kind of comparison", (e) => {
    for (const [sql, first] of [
      [`SELECT 1 ${both} v.patient_id = |`, "p.id"], [`SELECT 1 ${both} p.id = |`, "v.patient_id"], [`SELECT 1 ${both} p.id <> |`, "v.patient_id"],
      ["SELECT 1 FROM visits v, doctors d WHERE v.doctor_id = |", "d.id"], ["SELECT 1 FROM visits v, doctors d WHERE d.id IN (|)", "v.doctor_id"],
      ["SELECT 1 FROM visits v, doctors d WHERE v.doctor_id BETWEEN |", "d.id"], ["SELECT 1 FROM visits v, doctors d WHERE v.doctor_id BETWEEN 1 AND |", "d.id"],
      ["SELECT 1 FROM patients p WHERE EXISTS (SELECT 1 FROM visits v WHERE v.patient_id = |)", "p.id"],
      ["SELECT 1 FROM doctors d JOIN doctors b ON d.boss_id = |", "b.id"],
    ]) expect(items(e, sql)[0].label.toLowerCase(), sql).toBe(first);
    // With the other table's name typed, its columns in the same order.
    expect(columns(e, `SELECT 1 ${both} v.patient_id = p.|`)[0]).toBe("id");
    expect(columns(e, `SELECT 1 ${both} p.id = v.|`)[0]).toBe("patient_id");
  });

  each("without a declared key, the one the name says", (e) => {
    expect(items(e, `SELECT 1 ${both} v.patient_id = |`, { fks: false })[0].label.toLowerCase()).toBe("p.id");
    expect(items(e, `SELECT 1 ${both} p.id = |`, { fks: false })[0].label.toLowerCase()).toBe("v.patient_id");
  });

  each("then the same name in another table; never the column itself; a typed letter decides before all of it", (e) => {
    expect(columns(e, "SELECT 1 FROM visits v, patients p WHERE v.code = |")[0]).toBe("p.code");
    const order = columns(e, "SELECT 1 FROM visits v, patients p WHERE v.code = |");
    expect(order.at(-1)).toBe("v.code");
    expect(order).toEqual(expect.arrayContaining(["v.id", "v.notes", "p.surname"]));
    expect(columns(e, `SELECT 1 ${both} v.patient_id = w|`)[0]).toMatch(/ward_id|weight/);
  });

  each("a sum is no column: nothing is concluded from it", (e) => {
    const plain = columns(e, "SELECT 1 FROM visits v, patients p WHERE |");
    expect(columns(e, "SELECT 1 FROM visits v, patients p WHERE v.cost + v.patient_id = |")).toEqual(plain);
  });

  each("the same column from the other table in an UPDATE's assignment", (e) => {
    if (!["tsql", "pg", "sqlite", "duckDb", "cockroachDb"].includes(e.dialect)) return; // UPDATE … FROM
    // The FROM after the cursor is read too.
    expect(columns(e, "UPDATE patients SET code = | FROM visits v")[0]).toBe("v.code");
  });
});
