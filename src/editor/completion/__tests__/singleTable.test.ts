// Tier 1 where a statement reads one table (Phase D8 S6): the same places as the sidecar's, held to one file of cases
// (cql-places.json, which CqlCompletionTests reads too), and none of the SQL such a language lacks. '|' is the cursor.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import type { IndexInfo, KeyRole, SchemaSnapshot, SnapColumn, SnapObject } from "../../../ipc/contract";
import { columnChoices } from "../../columnPicker";
import { expandWildcardAtOffset } from "../../expandWildcard";
import { tier1SignatureHelp } from "../../signature";
import { complete } from "../complete";
import { joinToRemember } from "../joinAt";
import { mergeTiers, opensList } from "../list";
import { scan } from "../scanner";
import { buildSchemaIndex } from "../schemaIndex";
import { scanSingleTable } from "../singleTable";
import { resolveObjectAt } from "../sqlText";
import type { SchemaIndex, Tier1Item } from "../types";
import places from "./fixtures/cql-places.json";

const column = (ordinal: number, name: string, type: string, keyRole?: KeyRole, keyPosition?: number, keyDescending?: boolean): SnapColumn => {
  const pk = keyRole === "partition" || keyRole === "clustering";
  return { name, type, ordinal, pk, nullable: !pk, identity: false, computed: false, keyRole, keyPosition, keyDescending };
};
const index = (name: string, ...columns: string[]): IndexInfo => ({ name, columns, isPrimary: name === "PRIMARY KEY", isUnique: name === "PRIMARY KEY" });
const snapshot = (objects: SnapObject[], serverVersion = "5.0.9", database = "shop"): SchemaSnapshot => ({ profileId: "p1", database, status: "fresh", fks: [], serverVersion, objects });

/** A snapshot from before key roles were kept: only `pk` says what the key is. */
const old = (id: number, name: string, ...columns: [string, string, boolean][]): SnapObject =>
  ({ id, schema: "shop", name, kind: "table", columns: columns.map(([n, t, pk], i) => ({ ...column(i + 1, n, t), pk, nullable: !pk })) });

const SHOP = [
  { ...old(1, "orders", ["customer_id", "uuid", true], ["placed_at", "timestamp", true], ["Total", "decimal", false], ["status", "text", false], ["order", "int", false]), indexes: [index("orders_status_idx", "status")] },
  old(2, "LineItems", ["id", "int", true], ["qty", "int", false]),
  { ...old(3, "orders_by_status", ["status", "text", true]), kind: "view" as const },
  { id: 5, schema: "shop", name: "address", kind: "type" as const, columns: [column(1, "street", "text"), column(2, "Zip", "text")] },
  { id: 6, schema: "shop", name: "discount", kind: "func" as const, returnType: "decimal", params: [{ name: "price", type: "decimal", ordinal: 1, output: false, hasDefault: false }] },
  { id: 7, schema: "shop", name: "date", kind: "type" as const, columns: [column(1, "x", "int")] },
];
const KEYED = [
  {
    id: 1, schema: "shop", name: "readings", kind: "table" as const,
    columns: [
      column(1, "note", "text"), column(2, "taken_at", "timestamp", "clustering", 1, true), column(3, "Day", "date", "partition", 2), column(4, "sensor", "uuid", "partition", 1),
      column(5, "seq", "int", "clustering", 2, false), column(6, "site", "text", "static"), column(7, "tags", "set<text>"), column(8, "labels", "frozen<map<text, text>>"),
      column(9, "shape", "vector<float, 3>"), column(10, "kind", "text"),
    ],
    indexes: [index("PRIMARY KEY", "sensor", "Day", "taken_at", "seq"), index("by_kind", "kind"), index("by_tag", "values(tags)"), index("by_shape", "shape")],
  },
  { id: 2, schema: "shop", name: "json", kind: "func" as const, returnType: "int" },
  { id: 3, schema: "shop", name: "people", kind: "table" as const, columns: [column(1, "id", "uuid", "partition", 1), column(2, "home", "frozen<address>"), column(3, "past", "list<frozen<address>>")] },
  { id: 4, schema: "shop", name: "address", kind: "type" as const, columns: [column(1, "street", "text"), column(2, "Zip", "text")] },
];
const DATABASES = ["other", "shop", "system"];
const shop = (version?: string) => buildSchemaIndex(snapshot(SHOP, version), "cql", DATABASES);
const keyed = (version?: string) => buildSchemaIndex(snapshot(KEYED, version), "cql", DATABASES);

function at(marked: string, schema: SchemaIndex | null = shop()): Tier1Item[] {
  const offset = marked.indexOf("|");
  return complete({ text: marked.slice(0, offset) + marked.slice(offset + 1), offset, dialect: "cql", engine: "cassandra", schema }).items
    .sort((a, b) => (a.sortText < b.sortText ? -1 : a.sortText > b.sortText ? 1 : 0));
}
const labels = (marked: string, kind: Tier1Item["kind"], schema?: SchemaIndex) => at(marked, schema).filter((i) => i.kind === kind).map((i) => i.label);

describe("the places both tiers read", () => {
  it.each(places.words)("words: %s", (marked, words) => expect(labels(marked, "keyword").join(", ")).toBe(words));
  it.each(places.columns)("columns: %s", (marked, columns) => expect(labels(marked, "column").join(", ")).toBe(columns));
  it.each(places.keys)("a known key: %s", (marked, columns) => expect(labels(marked, "column", keyed()).join(", ")).toBe(columns));
});

describe("the order of a list", () => {
  const first = (marked: string, n = 1) => at(marked, keyed()).slice(0, n).map((i) => i.label);

  it("INSERT INTO t offers the values with their columns only: CQL has no VALUES without a column list", () => {
    for (const text of ["INSERT INTO readings |", "INSERT INTO readings V|", "INSERT INTO readings\n|"]) {
      expect(first(text), text).toEqual(["(columns) VALUES (…)"]);
      expect(at(text, keyed()).some((i) => i.insertText?.startsWith("VALUES (")), text).toBe(false);
    }
    expect(first("INSERT INTO readings (sensor) |")).toEqual(["VALUES (…)"]);
  });

  it.each([
    ["SELECT * FROM readings WHERE sensor = 1\nA|", "AND, ALLOW FILTERING"],
    ["SELECT * FROM readings WHERE sensor = 1\n|", "AND, GROUP BY"],
    ["SELECT * FROM readings\nL|", "LIMIT"],
    ["SELECT * FROM readings\n|", "WHERE, GROUP BY"],
    ["DELETE FROM readings\nU|", "USING TIMESTAMP"],
    ["INSERT INTO readings (sensor) VALUES (1)\nI|", "IF NOT EXISTS"],
    ["UPDATE readings SET note = 'a'\nW|", "WHERE"],
  ])("a word that goes on with the statement stands before another statement: %s", (marked, want) => {
    expect(first(marked, want.split(", ").length).join(", ")).toBe(want);
  });

  it("another statement can still start on the next line", () => {
    expect(first("SELECT * FROM readings WHERE sensor = 1\nS|")).toEqual(["SELECT … FROM …"]);
    expect(first("SELECT * FROM readings\nU|")).toEqual(["UPDATE … SET … WHERE …"]);
  });

  it("inside a batch only what a batch takes can come after a write, whether or not a ; ends it", () => {
    const next = (end: string) => at(`BEGIN BATCH\nINSERT INTO readings (sensor) VALUES (1)${end}\n|`, keyed()).map((i) => i.label);
    for (const label of ["INSERT INTO", "UPDATE", "DELETE", "APPLY BATCH"]) for (const end of ["", ";"]) expect(next(end), `${label} after '${end}'`).toContain(label);
    for (const label of next("")) expect(label).not.toMatch(/^(SELECT|ALTER|CREATE|DROP|BEGIN|USE)/);
    expect(first("BEGIN BATCH\nINSERT INTO readings (sensor) VALUES (1)\nAPP|")).toEqual(["APPLY BATCH"]);
    // A map or a list ends a statement as a bracket or a name does.
    for (const end of ["CREATE KEYSPACE k WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1}", "UPDATE readings SET tags = tags + {'x'} WHERE sensor = 1 AND labels = {}", "SELECT labels['a'] FROM readings WHERE shape = [1, 2, 3]"])
      expect(at(`${end}\nSEL|`, keyed()).map((i) => i.label), end).toContain("SELECT");
    // Inside one that is still open the next line goes on with it.
    for (const open of ["UPDATE readings SET labels = {'a': [1, 2]", "INSERT INTO readings (shape) VALUES ([(1, 2)", "UPDATE readings SET tags = {'a', 'b'"])
      expect(at(`${open}\nSEL|`, keyed()).map((i) => i.label), open).not.toContain("SELECT");
    // Half a BEGIN is no statement that another could follow: COUNTER is a plain word to the lexer.
    for (const half of ["BEGIN COUNTER ", "BEGIN UNLOGGED ", "APPLY "]) for (const typed of ["", "B", "BAT"]) expect(at(`SELECT 1;\n\n${half}${typed}|`).map((i) => i.label), half + typed).toEqual(["BATCH"]);
  });

  it("DROP INDEX lists the indexes the typed word matches", () => {
    expect(at("DROP INDEX |", keyed()).filter((i) => i.kind === "index").map((i) => i.label).sort()).toEqual(["by_kind", "by_shape", "by_tag"]);
    expect(at("DROP INDEX by_k|", keyed()).filter((i) => i.kind === "index").map((i) => i.label)).toEqual(["by_kind"]);
  });

  it("no statement starts after a dot, and no call inside a quoted name", () => {
    expect(at("shop.|")).toEqual([]);
    expect(at('SELECT "|', keyed()).filter((i) => i.kind === "func" && (i.insertText ?? i.label).includes("("))).toEqual([]);
  });
});

describe("names", () => {
  it.each([
    ["SELECT * FROM |", "LineItems, orders", "orders_by_status"],
    ["SELECT * FROM shop.|", "LineItems, orders", "orders_by_status"],
    ["SELECT * FROM SHOP.or|", "orders", "orders_by_status"],
    ["INSERT INTO |", "LineItems, orders", ""],
    ["UPDATE |", "LineItems, orders", ""],
    ["DELETE FROM |", "LineItems, orders", ""],
    ["TRUNCATE |", "LineItems, orders", ""],
    ["DROP TABLE IF EXISTS |", "LineItems, orders", ""],
    ["DROP MATERIALIZED VIEW |", "", "orders_by_status"],
    ["CREATE INDEX i ON |", "LineItems, orders", ""],
    ["BEGIN BATCH UPDATE |", "LineItems, orders", ""],
    ["CREATE TABLE |", "", ""],
    ["SELECT * FROM other.|", "", ""],
  ])("tables and views where they can stand: %s", (marked, tables, views) => {
    expect(labels(marked, "table").sort().join(", ")).toBe(tables);
    expect(labels(marked, "view").join(", ")).toBe(views);
  });

  it("the names of another keyspace come from its own snapshot, and one not read yet is asked for", () => {
    const other = buildSchemaIndex(snapshot([{ ...old(1, "hidden", ["x", "int", true]), schema: "other" }], "5.0.9", "other"), "cql", DATABASES);
    const idx = shop();
    idx.otherDatabase = (name) => (name === "other" ? other : name === "system" ? null : undefined);
    expect(labels("SELECT * FROM other.|", "table", idx)).toEqual(["hidden"]);
    expect(at("SELECT * FROM other.|", idx).find((i) => i.label === "hidden")!.insertText).toBeUndefined(); // the keyspace is written
    expect(labels("SELECT * FROM OTHER.hid|", "table", idx)).toEqual(["hidden"]);
    expect(labels('SELECT * FROM "OTHER".|', "table", idx)).toEqual([]);
    expect(labels("SELECT | FROM other.hidden", "column", idx)).toEqual(["x"]);
    const unread = complete({ text: "SELECT * FROM system.", offset: 21, dialect: "cql", schema: idx });
    expect(unread.items).toEqual([]);
    expect(unread.unread).toEqual(["system"]);
  });

  it("a name is written with quotes only where it needs them, a type and a function more often than a table", () => {
    const insert = (marked: string, label: string, idx = shop()) => { const i = at(marked, idx).find((x) => x.label === label); return i && (i.insertText ?? i.label); };
    expect(insert("SELECT * FROM |", "LineItems")).toBe('"LineItems"');
    expect(insert("SELECT * FROM |", "orders")).toBe("orders");
    expect(insert("SELECT | FROM orders", "Total")).toBe('"Total"');
    expect(insert("SELECT | FROM orders", "order")).toBe('"order"');
    expect(insert("DROP TYPE |", "date")).toBe('"date"');
    expect(insert("DROP TYPE |", "address")).toBe("address");
    expect(insert("DROP FUNCTION |", "json", keyed())).toBe('"json"');
    expect(at("SELECT | FROM readings", keyed()).find((i) => i.label === "json")!.insertText).toBe('"json"($0)');
    expect(insert('SELECT * FROM "Li|', "LineItems")).toBe('"LineItems"');
  });

  it("never an alias, whatever the setting", () => {
    const { items } = complete({ text: "SELECT * FROM ", offset: 14, dialect: "cql", schema: shop(), autoAlias: true });
    expect(items.find((i) => i.label === "orders")!.insertText).toBeUndefined(); // the name and nothing after it
  });

  it.each([["USE |", 3], ["SELECT * FROM |", 3], ["DROP KEYSPACE |", 3], ["SELECT * FROM shop.|", 0], ["SELECT |", 0]])("keyspaces: %s", (marked, n) => {
    expect(labels(marked, "schema").sort()).toEqual(n ? DATABASES : []);
    if (n) expect(at(marked).find((i) => i.label === "other")!.detail).toBe("keyspace");
  });

  it("the fields of a column whose type is a user type", () => {
    expect(labels("SELECT home.| FROM people", "column", keyed())).toEqual(["street", "Zip"]);
    expect(labels("UPDATE people SET home.|", "column", keyed())).toEqual(["street", "Zip"]);
    expect(at("SELECT home.| FROM people", keyed())[1]).toMatchObject({ insertText: '"Zip"', detail: "text · field of address" });
    expect(labels("SELECT past.| FROM people", "column", keyed())).toEqual([]);
    expect(labels("SELECT * FROM people WHERE home.|", "column", keyed())).toEqual([]);
  });
});

describe("columns", () => {
  it("say their part in the key, in the words of the explorer and of tier 2", () => {
    const detail = (name: string) => at("SELECT | FROM readings", keyed()).find((i) => i.label === name)!.detail;
    expect(detail("sensor")).toBe("uuid · partition key 1 · shop.readings");
    expect(detail("Day")).toBe("date · partition key 2 · shop.readings");
    expect(detail("taken_at")).toBe("timestamp · clustering ↓ · shop.readings");
    expect(detail("site")).toBe("text · static · shop.readings");
    expect(detail("note")).toBe("text NULL · shop.readings");
  });

  it("the values of an INSERT say it beside each placeholder", () => {
    const rest = at("INSERT INTO readings |", keyed()).find((i) => i.label.endsWith("with column types"))!;
    expect(rest.insertText).toContain("-- uuid · partition key 1");
    expect(rest.insertText).toContain("-- text NULL");
  });

  it("a list of columns leaves out what it has, and gives the rest as one item", () => {
    expect(at("INSERT INTO readings (sensor, |", keyed()).find((i) => i.label === "(all columns)")!.insertText).toBe('note, taken_at, "Day", seq, site, tags, labels, shape, kind');
  });

  it.each([["tags", "CONTAINS"], ["labels", "CONTAINS, CONTAINS KEY"], ["taken_at", "IN"], ["note", "IN, LIKE"], ["labels['a']", ""]])("what can compare %s goes by its type", (name, words) =>
    expect(labels(`SELECT * FROM readings WHERE ${name} |`, "keyword", keyed()).join(", ")).toBe(words));
});

describe("functions and types", () => {
  it("functions where a value or a selection stands", () => {
    const selected = labels("SELECT | FROM orders", "func");
    for (const f of ["count", "writetime", "ttl", "token", "now", "to_date", "discount"]) expect(selected).toContain(f);
    const value = labels("SELECT * FROM orders WHERE customer_id = |", "func");
    for (const f of ["now", "uuid", "token", "discount"]) expect(value).toContain(f);
    expect(value).not.toContain("count");
    expect(value).not.toContain("writetime");
    expect(labels("INSERT INTO orders (status) VALUES (|", "keyword")).toContain("NULL");
    expect(labels("SELECT shop.| FROM orders", "func")).toEqual(["discount"]);
    expect(labels("SELECT * FROM orders WHERE |", "func")).toEqual(["token"]);
    expect(labels("DELETE FROM orders WHERE |", "func")).toEqual([]);
    expect(at("SELECT | FROM orders").find((i) => i.label === "now")!.insertText).toBe("now()");
  });

  it("the server's version decides which", () => {
    const of = (version: string) => labels("SELECT | FROM orders", "func", shop(version));
    for (const v of ["4.0.21", "4.1.12", "Apache Cassandra 4.1.12"]) {
      expect(of(v)).toEqual(expect.arrayContaining(["toDate", "dateOf"]));
      expect(of(v)).not.toContain("to_date");
    }
    for (const v of ["5.0.9", "6.0-alpha2", "Apache Cassandra 5.0.9", "unknown", ""]) {
      expect(of(v)).toEqual(expect.arrayContaining(["to_date", "similarity_cosine"]));
      expect(of(v)).not.toContain("toDate");
    }
  });

  it.each(["CREATE TABLE x (id |", "CREATE TABLE x (id int, v map<text, |", "CREATE TABLE x (id int, v frozen<|", "ALTER TABLE orders ADD note |", "CREATE TYPE x (street |", "SELECT CAST(status AS | FROM orders"])("types: %s", (marked) => {
    expect(labels(marked, "type")).toEqual(expect.arrayContaining(["int", "text", "uuid", "vector", "address"]));
    expect(labels(marked, "type", shop("4.1.12"))).not.toContain("vector");
  });

  it.each(["CREATE TABLE x (|", "CREATE TABLE x (id int, |", "SELECT * FROM orders |"])("no types: %s", (marked) => expect(labels(marked, "type")).toEqual([]));

  it("the names of what is dropped", () => {
    expect(labels("DROP TYPE |", "type").sort()).toEqual(["address", "date"]);
    expect(labels("DROP FUNCTION |", "func")).toEqual(["discount"]);
    expect(labels("DROP INDEX |", "index")).toEqual(["orders_status_idx"]);
  });
});

describe("where nothing is offered, and what is never offered", () => {
  it.each([
    "SELECT * FROM orders WHERE status = 'or|", "SELECT * FROM orders WHERE status = $$or|", "-- FROM |", "SELECT 1 // FROM |", "/* FROM |", "SELECT 12|",
    "SELECT * FROM orders WHERE customer_id = :na|", "SELECT * FROM orders LIMIT |", "SELECT * FROM orders WHERE customer_id = 123e4567-e89b-12d3-a456-4266141740|", "SELECT status AS |",
    "BEGIN BATCH USING TIMESTAMP :ts|", "BEGIN UNLOGGED BATCH USING TIMESTAMP :i|", "INSERT INTO orders (status) VALUES (:i|", "BEGIN BATCH INSERT INTO orders (status) VALUES (:i|",
  ])("nothing: %s", (marked) => expect(at(marked).map((i) => i.label)).toEqual([]));

  const LACKING = /\b(JOIN|UNION|EXCEPT|INTERSECT|HAVING|CASE|WHEN|OR|BETWEEN|OVER|OFFSET|FETCH|RETURNING|MERGE|EXPLAIN)\b|\bWITH\b(?! REPLICATION)|NOT EXISTS \(/;
  it.each([
    "|", "SELECT |", "SELECT | FROM orders", "SELECT * FROM orders |", "SELECT * FROM orders WHERE |", "SELECT * FROM orders WHERE status = 'x' |", "SELECT * FROM orders WHERE status IN (|",
    "SELECT * FROM orders ORDER BY placed_at |", "UPDATE orders SET status = |", "DELETE FROM orders WHERE customer_id = |", "INSERT INTO orders (status) VALUES (|", "BEGIN BATCH |",
  ])("no SQL that CQL lacks: %s", (marked) => {
    for (const i of at(marked)) expect(`${i.label} ${i.insertText}`).not.toMatch(LACKING);
  });

  it("ALLOW FILTERING comes last and says what it does", () => {
    for (const marked of ["SELECT * FROM orders |", "SELECT * FROM orders WHERE status = 'x' |", "SELECT * FROM orders ORDER BY placed_at |"]) {
      const last = at(marked).at(-1)!;
      expect(last.label).toBe("ALLOW FILTERING");
      expect(last.documentation).toContain("every row");
    }
  });
});

describe("what else reads the place", () => {
  const cut = (marked: string) => { const offset = marked.indexOf("|"); return [marked.replace("|", ""), offset] as const; };

  it("the values of an INSERT name their columns, in a batch too", () => {
    const hint = (marked: string) => tier1SignatureHelp(...cut(marked), "cql", keyed());
    expect(hint("INSERT INTO readings (sensor, note) VALUES (uuid(), |")).toMatchObject({ activeParameter: 1, parameters: [{ label: "sensor uuid", documentation: "uuid · partition key 1" }, { label: "note text" }] });
    expect(hint("BEGIN BATCH\nINSERT INTO shop.readings (sensor) VALUES (|")).toMatchObject({ activeParameter: 0, parameters: [{ label: "sensor uuid" }] });
  });

  it("a star becomes the table's columns, beside JSON as well, and count(*) stays", () => {
    const expand = (marked: string) => expandWildcardAtOffset(...cut(marked), "cql", keyed())?.text;
    const all = 'note, taken_at, "Day", sensor, seq, site, tags, labels, shape, kind';
    expect(expand("SELECT *| FROM readings WHERE sensor = 1")).toBe(all);
    expect(expand("SELECT JSON *| FROM shop.readings")).toBe(all);
    expect(expand("CREATE MATERIALIZED VIEW v AS SELECT *| FROM readings")).toBe(all);
    expect(expand("SELECT count(*|) FROM readings")).toBeUndefined();
    expect(expandWildcardAtOffset("SELECT * FROM READINGS", 8, "cql", keyed())?.text).toBe(all);
    expect(expandWildcardAtOffset('SELECT * FROM "READINGS"', 8, "cql", keyed())).toBeNull();
  });

  it("the column picker gives a list's columns with their part in the key", () => {
    const pick = columnChoices(...cut('INSERT INTO readings (sensor, "Day", |'), "cql", keyed())!;
    expect(pick.title).toBe("Columns of shop.readings");
    expect(pick.groups[0].columns.map((c) => c.name)).toEqual(["note", "taken_at", "seq", "site", "tags", "labels", "shape", "kind"]);
    expect(pick.groups[0].columns[1]).toMatchObject({ insert: "taken_at", type: "timestamp · clustering ↓" });
    expect(columnChoices(...cut("SELECT | FROM readings"), "cql", keyed())!.groups[0]).toMatchObject({ label: "shop.readings", columns: { length: 10 } });
  });

  it("a name under the mouse is the statement's table or its column, as the server reads it", () => {
    const over = (marked: string) => resolveObjectAt(...cut(marked), "cql", keyed());
    expect(over("SELECT sen|sor FROM readings")).toMatchObject({ column: { name: "sensor", table: { name: "readings" } } });
    expect(over("SELECT DAY| FROM readings")?.column).toBeUndefined();
    expect(over('SELECT "Day"| FROM readings')).toMatchObject({ column: { name: "Day" } });
    expect(over("UPDATE read|ings SET note = 'x' WHERE sensor = 1")).toMatchObject({ object: { name: "readings" } });
    expect(over("BEGIN BATCH DELETE FROM shop.read|ings WHERE sensor = 1; APPLY BATCH")).toMatchObject({ object: { name: "readings" } });
    expect(over("CREATE TABLE x (id int, home frozen<addr|ess>)")).toMatchObject({ object: { name: "address", kind: "type" } });
  });

  it("no join is seen and none is offered", () => {
    expect(scan("SELECT * FROM a JOIN b ON a.x = b.x WHERE ", 42, "cql").tablesInScope.map((t) => t.name)).toEqual(["a"]);
    expect(joinToRemember("SELECT * FROM readings JOIN people ON readings.sensor = people.id", 50, "cql", keyed())).toBeNull();
  });
});

describe("the list as a whole", () => {
  it("tier 2's rows of the same names join tier 1's", () => {
    const text = "SELECT * FROM ", schema = shop(), result = complete({ text, offset: text.length, dialect: "cql", schema });
    const { rows } = mergeTiers({
      text, offset: text.length, result, range: { start: text.length, end: text.length, open: "" }, schema,
      tier2: [{ label: "orders", kind: "table", detail: "table", sortText: "1", isSnippet: false }, { label: "other", kind: "schema", detail: "keyspace", sortText: "2", isSnippet: false }],
      keywordText: (label) => label,
    });
    expect([...rows.values()].filter((r) => r.label === "orders")).toHaveLength(1);
    expect([...rows.values()].filter((r) => r.label === "other")).toHaveLength(1);
  });

  it("a space opens it where a name goes, not for the next word nor for a literal", () => {
    const opens = (marked: string) => { const offset = marked.indexOf("|"); return opensList(" ", scan(marked.replace("|", ""), offset, "cql"), () => true); };
    for (const marked of ["SELECT |", "SELECT * FROM |", "SELECT * FROM t WHERE |", "SELECT * FROM t ORDER BY |", "UPDATE |", "INSERT INTO |", "USE |", "DROP TYPE |"]) expect(opens(marked), marked).toBe(true);
    for (const marked of ["SELECT * |", "SELECT * FROM t |", "SELECT * FROM t WHERE a |", "INSERT INTO t (a) VALUES |", "SELECT * FROM t WHERE a = |"]) expect(opens(marked), marked).toBe(false);
  });

  it("no text and no cursor in it makes it throw", () => {
    const texts = [
      ...[...places.words, ...places.columns, ...places.keys].map(([m]) => m.replace("|", "")),
      readFileSync("scripts/bench/completion/holdout/cassandra.sql", "utf8").slice(0, 6000),
      "BEGIN BATCH INSERT INTO a (b) VALUES ({'k': 1, 'x'::v}); UPDATE c SET m['a'] = [1, 2], n = n + {1} WHERE id = 123e4567-e89b-12d3-a456-426614174000 IF e = 1h30m; APPLY BATCH;",
      "))) ( [ { < > , , ; ; . . FROM WHERE . SET ( IN IF", "SELECT \"a\"\"b FROM", "CREATE TABLE \"T\" (a frozen<map<text, tuple<int, \"X\">>>, PRIMARY KEY ((a, b), c)) WITH CLUSTERING ORDER BY (c DESC)",
    ];
    for (const text of texts) for (let i = 0; i <= text.length; i++) expect(() => complete({ text, offset: i, dialect: "cql", schema: i % 2 ? shop() : keyed() })).not.toThrow();
    // complete() itself turns a throw into an empty list; the reader behind it must not throw either.
    for (const text of texts) for (let i = 0; i <= text.length; i++) expect(() => scanSingleTable(text, i, "cql")).not.toThrow();
  });
});
