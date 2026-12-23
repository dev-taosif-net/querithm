// Completion audit Phase 1 item 8 (smart insertion), on every engine where the shape differs: CASE / OVER snippets, the
// typed INSERT and UPDATE expansions, the column picker's item and choices, the VALUES position hint, expanding every
// `*` of a script, and the alias pattern.
import { describe, expect, it } from "vitest";
import type { Dialect, SchemaSnapshot, SnapColumn, SnapObject } from "../../../ipc/contract";
import { buildSchemaIndex } from "../schemaIndex";
import { columnComment, complete } from "../complete";
import { fromMask, suggestAlias } from "../alias";
import { columnChoices } from "../../columnPicker";
import { tier1SignatureHelp } from "../../signature";
import { expandAllWildcards } from "../../expandWildcard";
import { sanitizeSettings } from "../../../store/settings";
import type { Tier1Item } from "../types";
import { pgFamily } from "../../../engines";

const ENGINES: Dialect[] = ["tsql", "pg", "mySql", "sqlite", "duckDb", "oracle"];
const SCHEMA: Record<Dialect, string> = pgFamily({ tsql: "dbo", pg: "public", mySql: "shop", sqlite: "main", duckDb: "main", oracle: "APP", clickHouse: "shop", cql: "shop" });

function col(name: string, type: string, extra: Partial<SnapColumn> = {}): SnapColumn {
  return { name, type, nullable: true, identity: false, computed: false, pk: false, ordinal: 1, ...extra };
}

function index(d: Dialect) {
  const N = (s: string) => (d === "oracle" ? s.toUpperCase() : s);
  const objects: SnapObject[] = [
    {
      id: 1, schema: SCHEMA[d], name: N("orders"), kind: "table",
      columns: [
        col(N("id"), "int", { pk: true, nullable: false, identity: true }), col(N("status"), "varchar(20)", { nullable: false, default: "'new'" }),
        col(N("total"), "decimal(12,2)"), col(N("label"), "text", { computed: true }),
      ],
    },
    { id: 2, schema: SCHEMA[d], name: N("customers"), kind: "table", columns: [col(N("customer_id"), "int", { pk: true, nullable: false }), col(N("full_name"), "text")] },
  ];
  const snap: SchemaSnapshot = { profileId: "p", database: "app", status: "fresh", objects, fks: [] };
  return buildSchemaIndex(snap, d, ["app"], d === "oracle" ? "APP" : null);
}

function items(d: Dialect, sql: string): Tier1Item[] {
  const at = sql.indexOf("|");
  return complete({ text: sql.slice(0, at) + sql.slice(at + 1), offset: at, dialect: d, schema: index(d), autoAlias: false }).items;
}

const N = (d: Dialect, s: string) => (d === "oracle" ? s.toUpperCase() : s);

describe.each(ENGINES)("smart insertion: %s", (d) => {
  it("offers CASE and OVER while their word is typed, never on an empty prefix", () => {
    const ca = items(d, `SELECT ca| FROM ${N(d, "orders")}`).map((i) => i.label);
    expect(ca).toContain("CASE WHEN … THEN … ELSE … END");
    expect(ca).toContain("CASE … WHEN … THEN … END");
    expect(items(d, `SELECT ROW_NUMBER() ov| FROM ${N(d, "orders")}`).map((i) => i.label)).toContain("OVER (PARTITION BY … ORDER BY …)");
    expect(items(d, `SELECT | FROM ${N(d, "orders")}`).map((i) => i.label)).not.toContain("CASE WHEN … THEN … ELSE … END");
    expect(items(d, `SELECT * FROM ${N(d, "orders")} WHERE ov|`).map((i) => i.label)).not.toContain("OVER (PARTITION BY … ORDER BY …)");
  });

  it("expands an INSERT one column a line with its type, nullability and default", () => {
    const vals = items(d, `INSERT INTO ${N(d, "orders")} |`).find((i) => i.label === "(columns) VALUES (…) with column types");
    expect(vals?.isSnippet).toBe(true);
    const text = vals!.insertText!;
    expect(text).toContain(`${N(d, "status")},\t-- varchar(20) NOT NULL DEFAULT 'new'`);
    expect(text).toContain(`\${2:${N(d, "total")}}\t-- decimal(12,2) NULL`);
    expect(text).not.toContain(N(d, "label")); // computed
    expect(text).not.toMatch(/\bid\b|\bID\b/); // identity
    const listed = items(d, `INSERT INTO ${N(d, "orders")} (${N(d, "total")}, ${N(d, "status")}) |`).find((i) => i.label === "VALUES (…) with column types");
    expect(listed!.insertText).toBe(`VALUES (\n\t\${1:${N(d, "total")}},\t-- decimal(12,2) NULL\n\t\${2:${N(d, "status")}}\t-- varchar(20) NOT NULL DEFAULT 'new'\n)`);
  });

  it("expands an UPDATE's SET list with every column that can be set", () => {
    const set = items(d, `UPDATE ${N(d, "orders")} SET |`).find((i) => i.label === "(all columns) = …");
    expect(set?.isSnippet).toBe(true);
    // The final cursor ($0) on a line of its own: a WHERE typed there is never inside the last comment (review 2026-12-02).
    expect(set!.insertText).toBe(`${N(d, "status")} = \${1:${N(d, "status")}},\t-- varchar(20) NOT NULL DEFAULT 'new'\n\t${N(d, "total")} = \${2:${N(d, "total")}}\t-- decimal(12,2) NULL\n$0`);
    // Not once a column name is being typed.
    expect(items(d, `UPDATE ${N(d, "orders")} SET st|`).map((i) => i.label)).not.toContain("(all columns) = …");
  });

  it("offers Pick columns… where columns of a known table go, and never without one", () => {
    const pick = items(d, `SELECT | FROM ${N(d, "orders")}`).find((i) => i.label === "Pick columns…");
    expect(pick?.action).toBe("pickColumns");
    expect(pick?.insertText).toBe("");
    expect(items(d, `SELECT * FROM ${N(d, "orders")} o GROUP BY |`).some((i) => i.action === "pickColumns")).toBe(true);
    expect(items(d, `INSERT INTO ${N(d, "orders")} (|`).some((i) => i.action === "pickColumns")).toBe(true);
    expect(items(d, "SELECT |").some((i) => i.action === "pickColumns")).toBe(false);
  });

  it("gives the picker every column, qualified when several tables are in scope", () => {
    const o = N(d, "orders"), c = N(d, "customers");
    const one = columnChoices(`SELECT  FROM ${o}`, 7, d, index(d))!;
    expect(one.groups).toHaveLength(1);
    expect(one.groups[0].columns.map((x) => x.insert)).toEqual([N(d, "id"), N(d, "status"), N(d, "total"), N(d, "label")]);
    const two = columnChoices(`SELECT  FROM ${o} x JOIN ${c} y ON 1 = 1`, 7, d, index(d))!;
    expect(two.groups.map((g) => g.columns[0].insert)).toEqual([`x.${N(d, "id")}`, `y.${N(d, "customer_id")}`]);
    expect(two.groups[1].columns[0]).toMatchObject({ type: "int", pk: true, nullable: false });
    const ins = `INSERT INTO ${o} (${N(d, "status")}, `;
    expect(columnChoices(ins, ins.length, d, index(d))!.groups[0].columns.map((x) => x.name)).toEqual([N(d, "id"), N(d, "total")]);
    expect(columnChoices("SELECT ", 7, d, index(d))).toBeNull();
    expect(columnChoices(`SELECT  FROM ${o}`, 7, d, null)).toBeNull();
  });

  it("shows the column of the value at the cursor inside VALUES (…)", () => {
    const o = N(d, "orders");
    const at = (sql: string) => { const i = sql.indexOf("|"); return tier1SignatureHelp(sql.slice(0, i) + sql.slice(i + 1), i, d, index(d)); };
    const listed = at(`INSERT INTO ${o} (${N(d, "total")}, ${N(d, "status")}) VALUES (1.5, |`)!;
    expect(listed.parameters.map((p) => p.label)).toEqual([`${N(d, "total")} decimal(12,2)`, `${N(d, "status")} varchar(20)`]);
    expect(listed.activeParameter).toBe(1);
    // A second row; no column list: every column but identity and computed ones.
    const rows = at(`INSERT INTO ${o} VALUES ('a', 1), (|`)!;
    expect(rows.parameters.map((p) => p.label.split(" ")[0])).toEqual([N(d, "status"), N(d, "total")]);
    expect(rows.activeParameter).toBe(0);
    expect(at(`SELECT ${N(d, "total")} FROM ${o} WHERE ${N(d, "id")} IN (1, |`)).toBeNull();
  });

  it("expands every * of a script that expands, and nothing else", () => {
    const o = N(d, "orders"), c = N(d, "customers");
    const text = `SELECT * FROM ${o};\nSELECT COUNT(*), 2 * 3 FROM ${c};\nSELECT x.* FROM ${c} x;`;
    const all = expandAllWildcards(text, d, index(d));
    expect(all).toHaveLength(2);
    expect(text.slice(all[0].start, all[0].end)).toBe("*");
    expect(all[0].text).toContain(N(d, "status"));
    expect(text.slice(all[1].start, all[1].end)).toBe("x.*");
    // Oracle folds the alias as the server does (x → X).
    expect(all[1].text.toLowerCase()).toContain(`x.${N(d, "full_name")}`.toLowerCase());
    expect(expandAllWildcards(text, d, null)).toEqual([]);
  });
});

describe("column comments in the expansions", () => {
  it("is one line, bounded, with nothing from the server breaking out", () => {
    expect(columnComment(col("a", "int", { nullable: false, pk: true }))).toBe("-- int NOT NULL PK");
    expect(columnComment(col("a", "text", { default: "'x'\n||'y'" }))).toBe("-- text NULL DEFAULT 'x' ||'y'");
    expect(columnComment(col("a", "x".repeat(200))).length).toBeLessThanOrEqual(84);
  });
});

describe("alias pattern", () => {
  it("builds the alias from the pattern's parts", () => {
    expect(fromMask("{initials}", "order_items")).toBe("oi");
    expect(fromMask("{initials}", "OrderItems")).toBe("oi");
    expect(fromMask("t_{initials}", "order_items")).toBe("t_oi");
    expect(fromMask("{name}", "Orders")).toBe("orders");
    expect(fromMask("{first:3}", "Customers")).toBe("cus");
    expect(fromMask("{auto}x", "order_items")).toBe("oix");
  });

  it("falls back to the automatic alias when the pattern gives no valid name or a keyword", () => {
    expect(fromMask("1{name}", "orders")).toBeUndefined();
    expect(fromMask("a b", "orders")).toBeUndefined();
    expect(fromMask("{name}", "select")).toBeUndefined();
    expect(suggestAlias("order_items", [], "1x")).toBe(suggestAlias("order_items"));
    expect(suggestAlias("order_items", ["t_oi"], "t_{initials}")).toBe("t_oi2");
  });

  it("is a bounded string in saved settings", () => {
    expect(sanitizeSettings({ aliasMask: "t_{initials}\n" }).values.aliasMask).toBe("t_{initials}");
    expect(sanitizeSettings({ aliasMask: "x".repeat(100) }).values.aliasMask).toHaveLength(40);
    expect(sanitizeSettings({ aliasMask: 5 }).values.aliasMask).toBeUndefined();
  });
});

describe("external review 2026-12-03 (M14)", () => {
  it("never repeats an alias already taken in another letter case, and reads a pattern with spaces around it", () => {
    expect(suggestAlias("order_items", ["T_oi"], "T_{initials}")).toBe("T_oi2");
    expect(suggestAlias("order_items", ["OI"])).toBe("oi2");
    expect(suggestAlias("order_items", [], "t_{initials} ")).toBe("t_oi");
  });

  it.each(ENGINES)("%s: the picker names UPDATE … SET columns as completion does", (d) => {
    const o = N(d, "orders");
    const sql = `UPDATE ${o} o SET `;
    const picked = columnChoices(sql, sql.length, d, index(d))!.groups[0].columns.map((x) => x.insert);
    // MySQL accepts `SET o.status` (multi-table UPDATE), so the alias stays there; the others reject it.
    const p = d === "mySql" ? "o." : "";
    expect(picked).toEqual([`${p}${N(d, "id")}`, `${p}${N(d, "status")}`, `${p}${N(d, "total")}`, `${p}${N(d, "label")}`]);
    if (d !== "mySql") expect(items(d, `${sql}|`).map((i) => i.insertText ?? i.label)).toContain(N(d, "status"));
  });

  it.each(["tsql", "oracle"] as Dialect[])("%s: the picker shows a synonym's target columns", (d) => {
    const base = index(d);
    const syn: SnapObject = { id: 9, schema: SCHEMA[d], name: N(d, "ord"), kind: "synonym", targetObjectId: 1, columns: [] };
    const snap: SchemaSnapshot = { profileId: "p", database: "app", status: "fresh", objects: [...base.objects, syn], fks: [] };
    const idx = buildSchemaIndex(snap, d, ["app"], d === "oracle" ? "APP" : null);
    const sql = `SELECT  FROM ${N(d, "ord")}`;
    expect(columnChoices(sql, 7, d, idx)!.groups[0].columns.map((x) => x.name)).toContain(N(d, "status"));
  });

  it("offers each table's columns once when the same table is named twice", () => {
    const sql = "SELECT  FROM orders JOIN orders ON 1 = 1";
    expect(columnChoices(sql, 7, "pg", index("pg"))!.groups).toHaveLength(1);
  });

  it("lists nothing of a table inside a string after a qualifier that is no schema (nextval('orders.|'))", () => {
    expect(items("pg", "SELECT nextval('orders.|')").map((i) => i.label)).toEqual([]);
  });

  it("lists columns after ON of a join inside a view's query, tables after CREATE INDEX … ON", () => {
    const view = items("mySql", "CREATE VIEW v AS SELECT * FROM orders o USE INDEX (ix) JOIN customers c ON |").map((i) => i.label);
    expect(view).toContain("c.customer_id");
    expect(view).not.toContain("orders");
    expect(items("tsql", "CREATE VIEW v AS SELECT * FROM orders o WITH (INDEX(ix)) JOIN customers c ON |").map((i) => i.label)).toContain("c.customer_id");
    expect(items("pg", "CREATE INDEX ix ON |").map((i) => i.label)).toContain("orders");
    expect(items("pg", "CREATE TRIGGER trg BEFORE INSERT ON |").map((i) => i.label)).toContain("orders");
  });
});
