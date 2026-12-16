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
    expect(order.indexOf("v.code")).toBeGreaterThan(order.indexOf("v.notes"));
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

describe("a value whose type is known", () => {
  /** Functions come between the columns that fit and those that cannot; every column stays. */
  const split = (e: E, sql: string) => {
    const all = items(e, sql).filter((i) => i.kind === "column" || i.kind === "func");
    const from = all.findIndex((i) => i.kind === "func"), to = all.map((i) => i.kind).lastIndexOf("func");
    const names = (l: typeof all) => l.filter((i) => i.kind === "column").map((i) => i.label.toLowerCase());
    return { before: names(all.slice(0, from)), after: names(all.slice(to + 1)), all: names(all) };
  };

  each("in a comparison: columns of its type before the functions, of another after them", (e) => {
    const date = split(e, "SELECT 1 FROM visits v, patients p WHERE v.began > |");
    expect(date.before[0]).toBe("p.born");
    expect(date.before).not.toContain("p.weight");
    expect(date.after).toEqual(expect.arrayContaining(["p.id", "p.weight", "v.cost", "v.began"])); // itself last too
    expect(date.after).not.toContain("v.ended"); // the same row's other date fits, below the functions' start
    const number = split(e, "SELECT 1 FROM visits v, patients p WHERE v.cost BETWEEN |");
    expect(number.before).toEqual(expect.arrayContaining(["p.weight"]));
    expect(number.after).toEqual(expect.arrayContaining(["p.born", "p.surname", "v.notes"]));
    expect(date.all.length).toBe(number.all.length);
    expect(split(e, "SELECT 1 FROM visits v, patients p WHERE v.notes LIKE |").after).toEqual(expect.arrayContaining(e.dialect === "sqlite" ? ["p.weight"] : ["p.weight", "p.born"]));
  });

  each("a typed letter still decides before the type", (e) => {
    expect(columns(e, "SELECT 1 FROM visits v, patients p WHERE v.began > s|")[0]).toBe("p.surname");
  });

  each("as a function's argument", (e) => {
    const sum = columns(e, "SELECT SUM(|) FROM visits v");
    expect(sum[0]).toBe("v.cost"); // a quantity before the keys, which are numbers too
    expect(sum.slice(1, 4).sort()).toEqual(["v.doctor_id", "v.id", "v.patient_id"]);
    expect(sum.slice(4)).toEqual(expect.arrayContaining(["v.notes", "v.began"]));
    expect(columns(e, "SELECT UPPER(|) FROM patients p")).toEqual(expect.arrayContaining(["p.id"]));
    expect(columns(e, "SELECT UPPER(|) FROM patients p").slice(0, 3)).toEqual(expect.arrayContaining(["p.code", "p.surname"]));
    expect(columns(e, "SELECT SUM(v.|) FROM visits v")[0]).toBe("cost");
    // Anything can be counted, and the key is what usually is.
    expect(columns(e, "SELECT COUNT(|) FROM visits v")).toEqual(columns(e, "SELECT MAX(|) FROM visits v"));
    expect(columns(e, "SELECT COUNT(|) FROM visits v")[0]).toBe("v.id");
  });

  it("as a date function's argument, where it stands on each engine", () => {
    const CALLS: [string, string][] = [["SQL Server", "DATEADD(day, 1, |)"], ["SQL Server", "DATEDIFF(day, v.ended, |)"], ["PostgreSQL", "date_trunc('day', |)"], ["PostgreSQL", "EXTRACT(YEAR FROM |)"], ["MySQL", "DATEDIFF(|)"], ["MySQL", "DATE_FORMAT(|)"],
      ["Oracle", "ADD_MONTHS(|)"], ["SQLite", "julianday(|)"], ["DuckDB", "date_trunc('day', |)"], ["ClickHouse", "toStartOfMonth(|)"], ["CockroachDB", "date_trunc('day', |)"], ["TiDB", "YEAR(|)"]];
    for (const [name, call] of CALLS) expect(columns(ENGINES.find((x) => x.name === name)!, `SELECT ${call} FROM visits v`).slice(0, 2).sort(), `${name} ${call}`).toEqual(["v.began", "v.ended"]);
  });
});

describe("the row an upsert was to insert", () => {
  const MYSQL = ENGINES.filter((e) => e.dialect === "mySql"), EXCLUDED = ENGINES.filter((e) => ["pg", "sqlite", "duckDb", "cockroachDb"].includes(e.dialect));
  it("the same column of it first", () => {
    const into = "INSERT INTO wards (id, title, floor) ";
    for (const e of MYSQL) {
      for (const rows of ["VALUES (1, 'a', 2)", "SELECT v.id, v.notes, 1 FROM visits v"]) {
        expect(items(e, `${into}${rows} ON DUPLICATE KEY UPDATE floor = |`)[0], e.name).toMatchObject({ label: "VALUES(floor)" });
        expect(columns(e, `${into}${rows} ON DUPLICATE KEY UPDATE floor = VALUES(|`)[0], e.name).toBe("floor");
        expect(columns(e, `${into}${rows} ON DUPLICATE KEY UPDATE title = VALUES(title), floor = floor + VALUES(|`), e.name).toContain("floor");
      }
      expect(items(e, `${into}VALUES (1, 'a', 2) AS fresh ON DUPLICATE KEY UPDATE floor = |`)[0], e.name).toMatchObject({ label: "fresh.floor" });
      expect(columns(e, `${into}VALUES (1, 'a', 2) AS fresh ON DUPLICATE KEY UPDATE floor = fresh.|`)[0], e.name).toBe("floor");
    }
    for (const e of EXCLUDED) {
      expect(items(e, `${into}VALUES (1, 'a', 2) ON CONFLICT (id) DO UPDATE SET floor = |`)[0], e.name).toMatchObject({ label: "excluded.floor" });
      expect(columns(e, `${into}VALUES (1, 'a', 2) ON CONFLICT (id) DO UPDATE SET title = excluded.title, floor = excluded.|`)[0], e.name).toBe("floor");
    }
  });
  it("only there", () => {
    for (const e of ENGINES) for (const sql of ["UPDATE wards SET floor = |", "SELECT 1 FROM wards WHERE floor = |"]) expect(labels(e, sql).filter((l) => l.startsWith("excluded") || l.startsWith("values(")), `${e.name} ${sql}`).toEqual([]);
  });
});

describe("the table and the columns at hand", () => {
  each("a join's condition: whole ones first, then the ends of the keys between the tables, the new table's before the others'", (e) => {
    const sql = "SELECT 1 FROM patients p JOIN visits v ON |";
    expect(items(e, sql)[0], e.name).toMatchObject({ kind: "snippet" });
    expect(labels(e, sql)[0]).toMatch(/^v\.patient_id = p\.id$|^p\.id = v\.patient_id$/);
    expect(columns(e, sql).slice(0, 2)).toEqual(["v.patient_id", "p.id"]);
    expect(columns(e, sql, { fks: false }).slice(0, 2)).toEqual(["v.patient_id", "p.id"]);
    expect(columns(e, "SELECT 1 FROM patients p JOIN visits v ON v.|")[0]).toBe("patient_id");
    expect(columns(e, "SELECT 1 FROM patients p JOIN visits v ON p.|")[0]).toBe("id");
    // Three tables: the last one's keys to what stands before it.
    expect(columns(e, "SELECT 1 FROM patients p JOIN visits v ON v.patient_id = p.id JOIN doctors d ON |")[0]).toBe("d.id");
    // A joined CTE has no key we know: its columns and its name all the same, the condition has to name it.
    const cte = `WITH seen AS (SELECT patient_id, MAX(began) AS latest FROM visits GROUP BY patient_id) SELECT 1 FROM patients p JOIN seen s ON |`;
    expect(columns(e, cte).slice(0, 2).sort()).toEqual(["s.latest", "s.patient_id"]);
    expect(labels(e, cte).indexOf("s")).toBeLessThan(labels(e, cte).indexOf("p.surname"));
    // Once the key is written, what follows AND is another condition.
    expect(columns(e, "SELECT 1 FROM patients p JOIN visits v ON v.patient_id = p.id AND |")).toEqual(columns(e, "SELECT 1 FROM patients p JOIN visits v ON v.patient_id = p.id WHERE |"));
    // The rest of the columns stay.
    expect(columns(e, sql)).toEqual(expect.arrayContaining(["v.notes", "p.surname"]));
  });

  each("GROUP BY: the plain columns of the select list that the list does not name yet", (e) => {
    const sql = "SELECT v.code, p.surname, COUNT(*) AS n FROM visits v JOIN patients p ON p.id = v.patient_id GROUP BY ";
    expect(columns(e, `${sql}|`).slice(0, 2).sort()).toEqual(["p.surname", "v.code"]);
    expect(columns(e, `${sql}v.code, |`)[0]).toBe("p.surname");
    expect(columns(e, `${sql}v.code, |`).indexOf("v.code")).toBeGreaterThan(columns(e, `${sql}v.code, |`).indexOf("v.notes"));
    expect(columns(e, `${sql}v.code, p.surname, |`)).toEqual(expect.arrayContaining(["v.code", "p.surname"]));
  });

  each("ORDER BY: the select list's names, then its columns, then the rest; never what it names already", (e) => {
    const sql = "SELECT v.code, p.surname, COUNT(*) AS total FROM visits v JOIN patients p ON p.id = v.patient_id GROUP BY v.code, p.surname ORDER BY ";
    expect(columns(e, `${sql}|`)[0]).toBe("total");
    expect(columns(e, `${sql}|`).slice(1, 3).sort()).toEqual(["p.surname", "v.code"]);
    const next = columns(e, `${sql}total DESC, v.code ASC, |`);
    expect(next[0]).toBe("p.surname");
    expect(next.indexOf("v.code")).toBeGreaterThan(next.indexOf("v.notes"));
    expect(columns(e, "SELECT surname FROM patients ORDER BY |")[0]).toBe("surname");
    if (["pg", "cockroachDb", "duckDb", "clickHouse"].includes(e.dialect)) expect(columns(e, "SELECT DISTINCT ON (v.code) v.notes, v.cost FROM visits v ORDER BY |").slice(0, 2).sort()).toEqual(["v.cost", "v.notes"]);
    // A window's ORDER BY is not the query's.
    expect(columns(e, "SELECT v.code, SUM(v.cost) OVER (ORDER BY | FROM visits v")[0]).toBe("v.id");
  });

  each("INSERT: the columns in the table's order", (e) => {
    expect(columns(e, "INSERT INTO visits (|")).toEqual(["id", "patient_id", "doctor_id", "notes", "cost", "began", "ended", "code"]);
    expect(columns(e, "INSERT INTO visits (id, patient_id, |")).toEqual(["doctor_id", "notes", "cost", "began", "ended", "code"]);
  });
});

describe("what was accepted before", () => {
  const used = (...names: string[]) => new Map(names.map((n, i) => [n, 10 * (names.length - i)]));
  each("orders equals, and never lifts a name over what the statement says or what is typed", (e) => {
    const where = "SELECT 1 FROM visits v WHERE |";
    expect(columns(e, where, { usage: used("ended", "notes") }).slice(0, 3)).toEqual(["v.id", "v.ended", "v.notes"]); // the key first, as the owner asked
    expect(labels(e, "SELECT 1 FROM |", { usage: used("wards") })[0]).toBe("wards");
    // Not over the other end of the key, nor over a column whose type fits, nor over a prefix.
    expect(columns(e, "SELECT 1 FROM visits v JOIN patients p ON v.patient_id = |", { usage: used("surname", "code", "notes") })[0]).toBe("p.id");
    expect(columns(e, "SELECT SUM(|) FROM visits v", { usage: used("notes", "began") })[0]).toBe("v.cost");
    expect(columns(e, "SELECT 1 FROM visits v WHERE be|", { usage: used("number", "notes") })[0]).toBe("v.began");
    // More recent or more frequent use (usage.ts decays it) wins among equals.
    expect(columns(e, where, { usage: new Map([["code", 4], ["cost", 31]]) }).slice(1, 3)).toEqual(["v.cost", "v.code"]);
  });
});
