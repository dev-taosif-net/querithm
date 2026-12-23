// What comes first in a list and why (completion Phase 2 slice 2), per engine, on a schema the benchmark does not have.
// Nothing here hides an item: what is ranked down is still in the list.
import { describe, expect, it } from "vitest";
import type { CompletionItem, Dialect, Engine, SchemaSnapshot, SnapFk, SnapObject } from "../../../ipc/contract";
import { complete } from "../complete";
import { mergeTiers, wordRange } from "../list";
import { BUILTIN_WORDS } from "../builtinWords";
import { builtinFunctions } from "../keywords";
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

describe("what the join graph knows counts in WHERE too", () => {
  const ask = (e: E, marked: string, idx: ReturnType<typeof schemaOf>) => {
    const at = marked.indexOf("|");
    return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect: e.dialect, engine: e.engine, schema: idx }).items.filter((i) => i.kind === "column").map((i) => i.label.toLowerCase());
  };
  each("a remembered join, which no name and no key tells", (e) => {
    const idx = schemaOf(e), N = (s: string) => (e.dialect === "oracle" ? s.toUpperCase() : s);
    const sql = "SELECT 1 FROM visits v, patients p WHERE v.code = |"; // p.code by its name
    expect(ask(e, sql, idx)[0]).toBe("p.code");
    idx.declaredJoins = () => [{ schema: e.schema, table: N("visits"), columns: [N("code")], refSchema: e.schema, refTable: N("patients"), refColumns: [N("surname")] }];
    expect(ask(e, sql, idx)[0]).toBe("p.surname");
    expect(ask(e, "SELECT 1 FROM visits v, patients p WHERE p.surname = |", idx)[0]).toBe("v.code");
  });
  each("a CTE's and a derived table's column has the type and the links of the one it shows", (e) => {
    const cte = "WITH recent AS (SELECT x.patient_id AS who, x.id AS visit, x.notes FROM visits x) SELECT 1 FROM recent r, ";
    expect(columns(e, `${cte}patients p WHERE r.who = |`)[0]).toBe("p.id");
    expect(columns(e, `${cte}patients p WHERE p.id = |`)[0]).toBe("r.who");
    expect(columns(e, `${cte}visits v WHERE r.visit = |`)[0]).toBe("v.id"); // back to the table whose key it shows
    const derived = "SELECT 1 FROM (SELECT x.doctor_id AS by_whom, x.cost AS price FROM visits x) q, doctors d WHERE ";
    expect(columns(e, `${derived}q.by_whom = |`)[0]).toBe("d.id");
    const price = columns(e, `${derived}q.price > |`);
    expect(price.indexOf("d.salary")).toBeLessThan(price.indexOf("d.surname"));
    expect(price.indexOf("d.salary")).toBeLessThan(price.indexOf("d.hired"));
  });
});

describe("a value compared with a column", () => {
  // In a join's ON the join items say which column it is (joins.ts); here the places they do not cover.
  const both = "FROM visits v, patients p WHERE";
  each("the other end of its foreign key first, both ways, in every kind of comparison", (e) => {
    for (const [sql, first] of [
      [`SELECT 1 ${both} v.patient_id = |`, "p.id"], [`SELECT 1 ${both} p.id = |`, "v.patient_id"], [`SELECT 1 ${both} p.id <> |`, "v.patient_id"],
      ["SELECT 1 FROM visits v, doctors d WHERE v.doctor_id = |", "d.id"], ["SELECT 1 FROM visits v, doctors d WHERE d.id IN (|)", "v.doctor_id"],
      ["SELECT 1 FROM visits v, doctors d WHERE v.doctor_id BETWEEN |", "d.id"], ["SELECT 1 FROM visits v, doctors d WHERE v.doctor_id BETWEEN 1 AND |", "d.id"],
      ["SELECT 1 FROM patients p WHERE EXISTS (SELECT 1 FROM visits v WHERE v.patient_id = |)", "p.id"],
      ["SELECT 1 FROM doctors d, doctors b WHERE d.boss_id = |", "b.id"],
    ]) expect(items(e, sql)[0].label.toLowerCase(), sql).toBe(first);
    // With the other table's name typed, its columns in the same order.
    expect(columns(e, `SELECT 1 ${both} v.patient_id = p.|`)[0]).toBe("id");
    expect(columns(e, `SELECT 1 ${both} p.id = v.|`)[0]).toBe("patient_id");
  });

  each("without a declared key, the one the name says", (e) => {
    expect(items(e, `SELECT 1 ${both} v.patient_id = |`, { fks: false })[0].label.toLowerCase()).toBe("p.id");
    expect(items(e, `SELECT 1 ${both} p.id = |`, { fks: false })[0].label.toLowerCase()).toBe("v.patient_id");
  });

  each("two tables' own keys are no pair for their name", (e) => {
    expect(columns(e, "SELECT 1 FROM wards w, visits v WHERE w.id = |", { fks: false })[0]).not.toBe("v.id");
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
    const all = items(e, sql).filter((i) => (i.kind === "column" || i.kind === "func") && i.detail !== "built-in value"); // those stand last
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
    expect(columns(e, "SELECT 1 FROM visits v, patients p WHERE v.patient_id = |", { usage: used("surname", "code", "notes") })[0]).toBe("p.id");
    expect(columns(e, "SELECT SUM(|) FROM visits v", { usage: used("notes", "began") })[0]).toBe("v.cost");
    expect(columns(e, "SELECT 1 FROM visits v WHERE be|", { usage: used("number", "notes") })[0]).toBe("v.began");
    // More recent or more frequent use (usage.ts decays it) wins among equals.
    expect(columns(e, where, { usage: new Map([["code", 4], ["cost", 31]]) }).slice(1, 3)).toEqual(["v.cost", "v.code"]);
  });
});

// The review of these rules (2026-12-16): a guess about what is meant orders what matches the typed word equally well; it
// never lifts a worse match, and with a letter typed it never pushes a column below names and functions.
describe("what is typed decides before any guess", () => {
  each("a whole word, then a prefix, a hump, a substring, then a typo", (e) => {
    expect(labels(e, "SELECT code, notes FROM visits ORDER BY code|")[0]).toBe("code");
    // `cost` whole before a column it starts; the select list's own name does not lift over it.
    expect(columns(e, "SELECT v.cost AS costs, v.cost FROM visits v ORDER BY cost|")[0]).toBe("v.cost");
    expect(columns(e, "SELECT 1 FROM visits v WHERE v.notes = co|")[0]).toBe("v.code");
    const match = (sql: string) => items(e, sql).map((i) => i.sortText.slice(0, 2));
    for (const sql of ["SELECT 1 FROM visits v, patients p WHERE v.began = c|", "SELECT SUM(co|) FROM visits v", "INSERT INTO visits (e|", "SELECT v.code FROM visits v GROUP BY c|"]) expect(match(sql), sql).toEqual([...match(sql)].sort());
  });

  each("a type that does not fit orders the columns, and no more than them", (e) => {
    // began is a date: a typed `no` still means notes, and a typed `co` the columns before COUNT and COALESCE.
    expect(labels(e, "SELECT 1 FROM visits v WHERE v.began > no|")[0]).toBe("v.notes");
    const rows = items(e, "SELECT 1 FROM visits v, patients p WHERE v.began > co|"), last = rows.map((i) => i.kind).lastIndexOf("column");
    expect(rows.slice(0, last + 1).filter((i) => i.kind !== "column").map((i) => i.label)).toEqual([]);
    expect(labels(e, "SELECT SUM(no|) FROM visits v")[0]).toBe("v.notes");
    // Named in the list already: after the others, before the functions.
    expect(columns(e, "SELECT code, cost FROM visits ORDER BY code, co|").slice(0, 2)).toEqual(["cost", "code"]);
  });

  each("with one table its columns stand above its bare name", (e) => {
    const fix = (sql: string) => labels(e, sql);
    for (const sql of ["SELECT id FROM patients WHERE surname = |", "UPDATE patients SET surname = |"]) {
      const l = fix(sql);
      expect(l.indexOf("code"), sql).toBeGreaterThanOrEqual(0);
      expect(l.indexOf("code"), sql).toBeLessThan(l.indexOf("patients"));
    }
    expect(columns(e, "SELECT id FROM visits WHERE patient_id = |")[0]).not.toBe("patient_id");
    // A number is often set from itself (`cost = cost + 1`), any other value never.
    const set = (c: string) => { const l = columns(e, `UPDATE visits SET ${c} = |`); return l.indexOf(c) < l.indexOf("notes"); };
    expect(set("cost")).toBe(true);
    const code = columns(e, "UPDATE visits SET code = |");
    expect(code.indexOf("code")).toBeGreaterThan(code.indexOf("notes"));
  });

  each("an INSERT's columns by their place only while nothing is typed", (e) => {
    expect(columns(e, "INSERT INTO visits (|")[1]).toBe("patient_id");
    expect(columns(e, "INSERT INTO visits (co|")).toEqual(["code", "cost"]);
  });

  each("the template that sets every column only where a column is set", (e) => {
    const has = (sql: string) => labels(e, sql).some((l) => l.startsWith("(all columns) ="));
    expect(has("UPDATE patients SET |")).toBe(true);
    for (const sql of ["UPDATE patients SET weight = |", "UPDATE patients SET weight = weight + |", "UPDATE patients SET code = 'a', weight = |"]) expect(has(sql), sql).toBe(false);
    if (e.dialect === "mySql") expect(has("UPDATE patients SET code = 'a', |")).toBe(true);
  });

  each("an action is never the first row of a typed word", (e) => {
    const first = (sql: string) => labels(e, sql)[0];
    expect(first("SELECT p.id, (SELECT co| FROM visits v WHERE v.patient_id = p.id) FROM patients p")).not.toMatch(/pick|all columns/);
    expect(labels(e, "SELECT columns| FROM wards w")[0] ?? "").not.toMatch(/pick/);
    expect(labels(e, "SELECT | FROM wards w")).toContain("pick columns…");
  });

  each("a member of a composite key is no table's own key", (e) => {
    const N = (s: string) => (e.dialect === "oracle" ? s.toUpperCase() : s);
    const col = (name: string, pk: boolean, ordinal: number) => ({ name: N(name), type: "bigint", nullable: false, identity: false, computed: false, pk, ordinal });
    const table = (id: number, name: string, ...cols: [string, boolean][]): SnapObject => ({ id, schema: e.schema, name: N(name), kind: "table", columns: cols.map(([n, pk], i) => col(n, pk, i + 1)) });
    const index = (declared: boolean) => buildSchemaIndex({
      profileId: "p", database: "lab", status: "fresh", objects: [table(1, "stays", ["id", true], ["bed_no", false], ["age", false]), table(2, "stay_days", ["stay_id", true], ["day_no", true], ["id", false])],
      fks: declared ? [{ name: "fk", parent: 2, referenced: 1, columns: [{ parent: N("stay_id"), referenced: N("id") }] }] : [],
    }, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
    for (const declared of [true, false]) for (const [sql, first] of [
      ["SELECT 1 FROM stay_days d JOIN stays s ON d.stay_id = s.|", "id"], ["SELECT 1 FROM stays s JOIN stay_days d ON s.id = d.|", "stay_id"], ["SELECT 1 FROM stays s, stay_days d WHERE d.stay_id = |", "s.id"], ["SELECT 1 FROM stays s, stay_days d WHERE s.id = |", "d.stay_id"],
    ]) {
      const at = sql.indexOf("|");
      const list = complete({ text: sql.slice(0, at), offset: at, dialect: e.dialect, engine: e.engine, schema: index(declared) }).items;
      expect(list[0].label.toLowerCase(), `${sql} ${declared}`).toBe(first);
    }
  });
});

// The second review of these rules (2026-12-16): the whole word typed goes first only where accepting it says something.
describe("the whole word typed", () => {
  each("an alias or a table's name in an expression: its columns and its join first, not what is there already", (e) => {
    const first = (sql: string) => items(e, sql)[0];
    expect(first("SELECT 1 FROM patients p JOIN visits v ON v|")).toMatchObject({ kind: "snippet" });
    for (const sql of ["SELECT 1 FROM visits v WHERE v|", "SELECT v| FROM visits v", "SELECT 1 FROM visits v JOIN patients p ON p.id = v.patient_id WHERE p|", "SELECT 1 FROM visits v ORDER BY v|", "SELECT 1 FROM visits v, patients p WHERE v.code = p|", "SELECT 1 FROM visits v GROUP BY v|", "WITH seen AS (SELECT code AS seen_code FROM visits) SELECT seen| FROM seen, visits v"]) {
      expect(first(sql).kind, sql).toBe("column");
      expect(items(e, sql).some((i) => i.kind === "alias" || i.kind === "cte"), sql).toBe(true); // it stays in the list
    }
    // Where a table is named, its whole name is what is meant.
    expect(labels(e, "SELECT 1 FROM visits|")[0]).toBe("visits");
  });

  each("the same of the rows only tier 2 has", (e) => {
    const text = "SELECT x.id FROM (SELECT 1 AS id) x WHERE ab";
    const result = complete({ text, offset: text.length, dialect: e.dialect, engine: e.engine, schema: schemaOf(e) });
    const tier2 = [{ label: "ab", kind: "alias" }, { label: "ab.abc", kind: "column" }, { label: "able", kind: "column" }] as CompletionItem[];
    const { rows } = mergeTiers({ text, offset: text.length, result, range: wordRange(text, text.length, e.dialect, result.context), tier2, schema: schemaOf(e), keywordText: (l) => l });
    const own = [...rows.values()].filter((r) => tier2.some((t) => t.label === r.label)).sort((x, y) => (x.sortText! < y.sortText! ? -1 : 1)).map((r) => r.label);
    expect(own).toEqual(["able", "ab.abc", "ab"]);
  });

  // Review of slices 2 to 4, finding 1: the scanner reads GRANT's ON as a select list, and the whole name lost to a longer one.
  each("an object's whole name first wherever an object is named, in both tiers", (e) => {
    const N = (n: string) => (e.dialect === "oracle" ? n.toUpperCase() : n);
    const object = (id: number, name: string, kind: SnapObject["kind"]): SnapObject => ({ id, schema: e.schema, name: N(name), kind, columns: kind === "table" ? [{ name: N("orders_id"), type: "int", nullable: false, identity: false, computed: false, pk: true, ordinal: 1 }] : undefined });
    const names = { orders: "table", orders_archive: "table", refresh: "proc", refresh_all: "proc" } as const;
    const schema = buildSchemaIndex({ profileId: "p", database: "lab", status: "fresh", fks: [], objects: Object.entries(names).map(([n, k], i) => object(i + 1, n, k)) }, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
    const q = `${e.schema}.orders`;
    const ours = {
      tsql: ["DENY SELECT ON orders|", "SELECT 1 FROM orders\nGRANT SELECT ON orders|", "SELECT 1 FROM orders, orders_archive\nDENY SELECT ON orders|", "GRANT SELECT ON OBJECT::orders|", "SET IDENTITY_INSERT orders|", "DROP INDEX IF EXISTS ix ON orders|", "CREATE TRIGGER t ON orders|", "DISABLE TRIGGER t ON orders|", "UPDATE STATISTICS orders|", "EXEC refresh|"],
      pg: ["GRANT SELECT ON TABLE orders|", "GRANT SELECT (id) ON orders|", "CREATE TRIGGER t AFTER INSERT ON orders|", "DROP TRIGGER t ON orders|", "COMMENT ON TABLE orders|", "ANALYZE orders|", "VACUUM orders|", "LOCK TABLE orders|", "COPY orders|", "CALL refresh|", "CREATE POLICY p ON orders|", "REINDEX TABLE orders|"],
      cockroachDb: ["GRANT SELECT ON TABLE orders|", "COMMENT ON TABLE orders|", "ANALYZE orders|", "COPY orders|", "CALL refresh|"],
      mySql: ["CREATE TRIGGER t AFTER INSERT ON orders|", "ANALYZE TABLE orders|", "LOCK TABLES orders|", "DROP INDEX ix ON orders|", "CALL refresh|"],
      oracle: ["CREATE TRIGGER t AFTER INSERT ON orders|", "COMMENT ON TABLE orders|", "LOCK TABLE orders|", "ANALYZE TABLE orders|"],
      sqlite: ["CREATE TRIGGER t AFTER INSERT ON orders|", "ANALYZE orders|", "REINDEX orders|"],
      duckDb: ["COMMENT ON TABLE orders|", "ANALYZE orders|", "COPY orders|"],
      clickHouse: ["OPTIMIZE TABLE orders|", "RENAME TABLE orders|"],
      cql: [], // not in ENGINES: CQL has no joins, which most of this file ranks
    }[e.dialect];
    const common = ["GRANT SELECT ON orders|", `GRANT SELECT ON ${q}|`, "GRANT SELECT ON a, orders|", "REVOKE SELECT ON orders|", "ALTER TABLE orders|", "DROP TABLE orders|", "TRUNCATE TABLE orders|", "CREATE INDEX ix ON orders|", "CREATE UNIQUE INDEX ix ON orders|", "CREATE TABLE z (a INT REFERENCES orders|", "INSERT INTO orders|", "UPDATE orders|", "DELETE FROM orders|", "SELECT 1 FROM orders|", "SELECT 1 FROM orders o JOIN orders|"];
    const wrong: string[] = [];
    for (const marked of [...common, ...ours]) {
      const text = marked.slice(0, -1), offset = text.length, want = text.slice(Math.max(text.lastIndexOf(" "), text.lastIndexOf("."), text.lastIndexOf(":")) + 1);
      const result = complete({ text, offset, dialect: e.dialect, engine: e.engine, schema });
      const tail = (l: string | undefined) => l?.toLowerCase().split(/[ .(]/).filter(Boolean).at(-1);
      if (result.items.length && result.items[0].label.toLowerCase().split(".").at(-1) !== want) wrong.push(`${marked} tier 1: ${result.items[0].label}`);
      const kind = want === "orders" ? "table" : "proc";
      const tier2 = [N(`${want}_archive`), N(`${want}_all`), N(want)].filter((n) => n.toLowerCase() in names).map((label) => ({ label, kind })) as CompletionItem[];
      const { rows } = mergeTiers({ text, offset, result, range: wordRange(text, offset, e.dialect, result.context), tier2, schema, keywordText: (l) => l });
      const first = [...rows.values()].sort((x, y) => (x.sortText! < y.sortText! ? -1 : 1))[0];
      if (tail(first.label) !== want) wrong.push(`${marked} merged: ${first.label}`);
      // Tier 2 alone, where tier 1 reads nothing.
      const alone = [...mergeTiers({ text, offset, result: { ...result, items: [] }, range: wordRange(text, offset, e.dialect, result.context), tier2, schema, keywordText: (l) => l }).rows.values()].sort((x, y) => (x.sortText! < y.sortText! ? -1 : 1))[0];
      if (tail(alone?.label) !== want) wrong.push(`${marked} tier 2: ${alone?.label}`);
    }
    expect(wrong).toEqual([]);
  });

  // Review of 2026-12-16: Tab made `UPDATE o SET … FROM visits o` write every row of `orders`.
  each("the alias the FROM has already is the table an UPDATE or DELETE writes, in both tiers", (e) => {
    const N = (n: string) => (e.dialect === "oracle" ? n.toUpperCase() : n);
    const schema = buildSchemaIndex({ profileId: "p", database: "lab", status: "fresh", fks: [], objects: ["orders", "visits"].map((n, i) => ({ id: i + 1, schema: e.schema, name: N(n), kind: "table" as const, columns: [{ name: N("id"), type: "int", nullable: false, identity: false, computed: false, pk: true, ordinal: 1 }] })) }, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
    const read = (marked: string) => {
      const offset = marked.indexOf("|"), text = marked.replace("|", "");
      const result = complete({ text, offset, dialect: e.dialect, engine: e.engine, schema });
      const tier2 = [{ label: N("orders"), kind: "table" }] as CompletionItem[];
      const { rows } = mergeTiers({ text, offset, result, range: wordRange(text, offset, e.dialect, result.context), tier2, schema, keywordText: (l) => l });
      return { tier1: result.items, merged: [...rows.values()].sort((x, y) => (x.sortText! < y.sortText! ? -1 : 1)) };
    };
    const updates = ["UPDATE o| SET id = 1 FROM visits o WHERE o.id = 1", "SELECT 1 FROM orders;\nUPDATE o| SET id = 1 FROM visits o"];
    const deletes = ["DELETE o| FROM visits o WHERE o.id = 1", "DELETE a, o| FROM visits o, orders a", "SELECT 1 FROM orders;\nDELETE o| FROM visits o JOIN orders x ON x.id = o.id"];
    const derived = ["UPDATE o| SET id = 1 FROM (SELECT id FROM visits) o WHERE o.id = 1", "DELETE o| FROM (SELECT id FROM visits) o"]; // only SQL Server writes through one
    const takes = e.dialect === "tsql" ? [...updates, ...deletes, ...derived] : e.dialect === "mySql" ? deletes : [];
    for (const marked of [...updates, ...deletes, ...derived]) {
      const { tier1, merged } = read(marked);
      if (takes.includes(marked)) {
        expect(tier1[0], marked).toMatchObject({ label: "o", kind: "alias" });
        expect(merged[0].label, `${marked} merged`).toBe("o");
      } else expect(tier1.some((i) => i.kind === "alias"), marked).toBe(false); // the engine writes a table there, never an alias
    }
    // An alias of another query, or of the next statement, is none of this one's.
    for (const marked of ["UPDATE o| SET id = (SELECT 1 FROM visits o)", "DELETE FROM o| WHERE id IN (SELECT id FROM visits o)", "DELETE o|;\nSELECT 1 FROM visits o"]) {
      expect(read(marked).tier1.some((i) => i.kind === "alias"), marked).toBe(false);
    }
  });

  each("of two tables in scope the one whose whole name is typed, and its columns, before a longer one's", (e) => {
    for (const [sql, own, other] of [["SELECT 1 FROM visits v, wards vv WHERE v|", "v.id", "vv.id"], ["SELECT v| FROM visits v, wards vv", "v.id", "vv.id"]]) {
      const l = labels(e, sql);
      expect(l[0].startsWith("v."), `${sql}: ${l[0]}`).toBe(true);
      expect(l.indexOf(own), sql).toBeLessThan(l.indexOf(other));
      expect(l.indexOf("v"), sql).toBeLessThan(l.indexOf("vv"));
    }
    // A column of the other one that the word starts itself stays where it was.
    expect(labels(e, "SELECT 1 FROM visits i, wards w WHERE i|")).toContain("w.id");
  });

  each("a function only where it can stand: no aggregate in WHERE, ON or GROUP BY, none at a SET target", (e) => {
    const N = (s: string) => (e.dialect === "oracle" ? s.toUpperCase() : s);
    const columnsOf = ["id", "counted", "max_dose", "rank_no"].map((n, i) => ({ name: N(n), type: "int", nullable: i > 0, identity: false, computed: false, pk: i === 0, ordinal: i + 1 }));
    const schema = buildSchemaIndex({ profileId: "p", database: "lab", status: "fresh", fks: [], objects: [{ id: 1, schema: e.schema, name: N("doses"), kind: "table", columns: columnsOf }] }, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
    const top = (marked: string) => { const at = marked.indexOf("|"); return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect: e.dialect, engine: e.engine, schema }).items[0].label.toLowerCase(); };
    for (const [typed, column] of [["count", "counted"], ...(e.dialect === "sqlite" ? [] : [["max", "max_dose"]]), ["rank", "rank_no"]]) {
      for (const sql of [`SELECT 1 FROM doses WHERE ${typed}|`, `SELECT 1 FROM doses WHERE id = 1 AND ${typed}|`, `SELECT 1 FROM doses GROUP BY ${typed}|`, `UPDATE doses SET ${typed}|`, `UPDATE doses SET id = ${typed}|`]) expect(top(sql), sql).toBe(column);
      if (typed !== "rank") for (const sql of [`SELECT ${typed}| FROM doses`, `SELECT 1 FROM doses GROUP BY id HAVING ${typed}|`]) expect(top(sql), sql).toBe(typed);
    }
    // SQLite's max(a, b) is a function of its row.
    if (e.dialect === "sqlite") expect(top("SELECT 1 FROM doses WHERE max|")).toBe("max");
  });

  each("the same column of the same table is no pair", (e) => {
    const l = columns(e, "SELECT 1 FROM doctors e JOIN doctors m ON e.boss_id = m.|", { fks: false });
    expect(l[0]).toBe("id");
  });

  it("an upsert's VALUES(|: one column, no template of them all", () => {
    for (const e of ENGINES.filter((x) => x.dialect === "mySql")) {
      const sql = "INSERT INTO wards (id, title) VALUES (1, 'a') ON DUPLICATE KEY UPDATE title = VALUES(|";
      expect(columns(e, sql)[0]).toBe("title");
      expect(labels(e, sql).filter((l) => l.startsWith("(all columns)"))).toEqual([]);
      expect(labels(e, "INSERT INTO wards (id, title) VALUES (1, 'a') ON DUPLICATE KEY UPDATE |").some((l) => l.startsWith("(all columns)"))).toBe(true);
    }
  });
});

// Review of slices 2 to 4, finding 10: `HAVING tot|` listed the column `total` and not the select list's own `tot`.
describe("the select list's names in HAVING", () => {
  each("are listed, first, where the engine lets HAVING name them, and nowhere else", (e) => {
    const named = ["mySql", "sqlite", "duckDb", "clickHouse"].includes(e.dialect);
    const sql = (rest: string) => `SELECT doctor_id, SUM(cost) AS co FROM visits GROUP BY doctor_id HAVING ${rest}`;
    const own = (marked: string) => items(e, marked).findIndex((i) => i.detail === "select-list alias");
    for (const rest of ["co|", "co| > 5", "COUNT(*) > 1 AND co|", "(co|"]) expect(own(sql(rest)), rest).toBe(named ? 0 : -1);
    expect(own(sql("|")) >= 0).toBe(named);
    // Compared with itself it says nothing.
    for (const rest of ["co > |", "co > (|", "COUNT(*) > 1 AND co = |"]) expect(own(sql(rest)), rest).not.toBe(0);
    // Not inside an aggregate, which reads rows and not groups; nor the alias of a query around it, nor after a qualifier.
    expect(own(sql("SUM(co|"))).toBe(-1);
    expect(own(sql("visits.co|"))).toBe(-1);
    expect(own(sql("EXISTS (SELECT 1 FROM wards GROUP BY id HAVING co|"))).toBe(-1);
  });
});

// Review of slices 2 to 4: `SELECT current_user|` was complete, and a longer column of a table not in the query took Tab.
describe("a whole word that is a value", () => {
  const WORDS: Record<Dialect, string[]> = {
    tsql: ["CURRENT_TIMESTAMP", "CURRENT_USER", "SESSION_USER", "SYSTEM_USER", "USER", "NULL"],
    pg: ["true", "false", "current_user", "session_user", "user", "current_role", "current_date", "current_time", "current_timestamp", "localtime", "localtimestamp", "null"],
    cockroachDb: ["true", "false", "current_user", "session_user", "user", "current_date", "current_timestamp", "localtimestamp"],
    mySql: ["TRUE", "FALSE", "CURRENT_USER", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "LOCALTIME", "LOCALTIMESTAMP", "UTC_DATE"],
    oracle: ["SYSDATE", "SYSTIMESTAMP", "CURRENT_DATE", "CURRENT_TIMESTAMP", "LOCALTIMESTAMP", "USER", "ROWNUM", "ROWID", "LEVEL"],
    sqlite: ["TRUE", "FALSE", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP"],
    duckDb: ["true", "false", "current_user", "session_user", "user", "current_date", "current_timestamp", "localtimestamp"],
    clickHouse: ["true", "false", "current_timestamp"],
    cql: ["true", "false", "null"],
  };
  each("goes first, before a column it starts, in the query's tables and in any other", (e) => {
    const N = (n: string) => (e.dialect === "oracle" ? n.toUpperCase() : n);
    const one = (name: string) => buildSchemaIndex({ profileId: "p", database: "lab", status: "fresh", fks: [], objects: [{ id: 1, schema: e.schema, name: N("wards"), kind: "table", columns: ["id", name].map((n, i) => ({ name: N(n), type: "int", nullable: i > 0, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })) }] }, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
    const list = (marked: string, name: string) => { const at = marked.indexOf("|"); return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect: e.dialect, engine: e.engine, schema: one(name) }).items; };
    for (const w of WORDS[e.dialect]) for (const sql of [`SELECT ${w}|`, `SELECT ${w}| FROM wards`, `SELECT 1 FROM wards WHERE id = ${w}|`]) {
      const l = list(sql, `${w.toLowerCase()}_code`);
      expect(l[0]?.label.toLowerCase().replace("()", ""), sql).toBe(w.toLowerCase());
      expect(l[0].insertText ?? l[0].label, sql).not.toContain("(");
    }
  });
  each("stands after what a few letters begin otherwise", (e) => {
    for (const typed of ["se", "u", "cu", "r"]) {
      const l = items(e, `SELECT 1 FROM wards w WHERE title = (${typed}|`);
      const value = l.findIndex((i) => i.detail === "built-in value");
      if (value >= 0) expect(l.slice(value).filter((i) => i.kind === "func" && i.detail === "built-in function" && i.label.toLowerCase().startsWith(typed)).map((i) => i.label), typed).toEqual([]);
    }
    expect(labels(e, "SELECT ROW| FROM wards")[0]).toMatch(/^row_/);
  });
  each("of a function tier 1 does not list keeps another table's column from leading, but for the column of that very name", (e) => {
    const listed = [...builtinFunctions(e.dialect, e.engine), "CASE", "CAST", "CONVERT", "TOP", "FROM", "NULL", "NOT", "ALL"].map((f) => f.toLowerCase());
    const word = BUILTIN_WORDS[e.dialect === "cockroachDb" ? "pg" : e.dialect].split(" ").find((w) => w.length > 5 && !listed.some((f) => f.startsWith(w) || w.startsWith(f)));
    if (!word) return expect(["clickHouse", "tsql"]).toContain(e.dialect); // ClickHouse's are read from the server, SQL Server's all listed
    const one = (name: string) => buildSchemaIndex({ profileId: "p", database: "lab", status: "fresh", fks: [], objects: [{ id: 1, schema: e.schema, name: "WARDS", kind: "table", columns: ["ID", name].map((n, i) => ({ name: n, type: "int", nullable: i > 0, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })) }] }, e.dialect, ["lab"], e.dialect === "oracle" ? "APP" : null);
    const leads = (typed: string, name: string) => complete({ text: `SELECT ${typed}`, offset: 7 + typed.length, dialect: e.dialect, engine: e.engine, schema: one(name) }).items.some((i) => i.adds?.leads);
    expect(leads(word, `${word}_code`)).toBe(false);
    expect(leads(word, word)).toBe(true);
    expect(leads(`${word}_`, `${word}_code`)).toBe(true);
  });
});
