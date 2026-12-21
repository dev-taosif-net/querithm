// Suggestion rows as a table: the cells beside a row's name, as tier 1 builds them and as tier 2's text is split.
// Per engine through the whole list: columnRows.test.ts and providers.test.ts.
import { describe, expect, it } from "vitest";
import type { SnapColumn, SnapObject } from "../../../ipc/contract";
import { columnCells, columnDetail, columnFlags, objectDescription, objectRow } from "../complete";
import { cellsOfColumnDetail, shownWidth, tableColumns, type ListRow } from "../list";
import type { CompletionKind } from "../../../ipc/contract";

const col = (o: Partial<SnapColumn>): SnapColumn => ({ name: "c", type: "int", nullable: false, identity: false, computed: false, pk: false, ordinal: 1, ...o });

describe("columnFlags", () => {
  it("says the key, then nulls, the foreign key, identity and computed, in the hover's words", () => {
    expect(columnFlags(col({ pk: true, identity: true }))).toBe("PK · identity");
    expect(columnFlags(col({}), "Customers")).toBe("not null · FK→Customers");
    expect(columnFlags(col({ nullable: true, computed: true }))).toBe("null · computed");
  });

  it("a key says no `not null`; a key that takes NULL (SQLite) still says it", () => {
    expect(columnFlags(col({ pk: true }))).toBe("PK");
    expect(columnFlags(col({ pk: true, nullable: true }))).toBe("PK · null");
  });

  it("nothing of nulls where they are not known (a PostgreSQL view)", () => {
    expect(columnFlags(col({ nullable: true }), undefined, false)).toBe("");
    expect(columnFlags(col({ pk: true }), undefined, false)).toBe("PK");
  });

  it("a Nullable type (ClickHouse) still says null: the type is the server's, the flags the column's", () => {
    expect(columnCells("Nullable(String)", columnFlags(col({ type: "Nullable(String)", nullable: true })))).toEqual({ mid: "Nullable(String)", end: "null" });
  });
});

describe("columnCells", () => {
  it("a blank type (SQLite) leaves the first cell empty and the flags whole", () => {
    expect(columnCells("", "null", "t")).toEqual({ mid: "", end: "null · t" });
    expect(columnCells(undefined, "", "t")).toEqual({ mid: "", end: "t" });
    // The joined text the details pane shows keeps its leading space, as before.
    expect(columnDetail(col({ type: "", nullable: true }))).toBe(" NULL");
  });

  it("a type with spaces stays one cell", () => {
    expect(columnCells("timestamp with time zone", "not null")).toEqual({ mid: "timestamp with time zone", end: "not null" });
  });
});

describe("objectRow", () => {
  const objectCells = (o: SnapObject, counts?: Map<number, { rows: number; estimated: boolean }>, withSchema = true) => objectRow(o, counts, withSchema).cells;
  const obj = (o: Partial<SnapObject>): SnapObject => ({ id: 1, schema: "sales", name: "Orders", kind: "table", columns: [col({}), col({ name: "d" })], ...o });
  const counts = new Map([[1, { rows: 12_345, estimated: true }]]);

  it("a table: its kind, then its schema, columns and rows; the description is the same text as before", () => {
    expect(objectCells(obj({}), counts)).toEqual({ mid: "table", end: "sales · 2 cols · ~12k rows" });
    expect(objectCells(obj({}), counts, false)).toEqual({ mid: "table", end: "2 cols · ~12k rows" });
    expect(objectRow(obj({}), counts)).toEqual({ detail: "sales · 2 cols · ~12k rows", cells: { mid: "table", end: "sales · 2 cols · ~12k rows" } });
    expect(objectRow(obj({}), counts).detail).toBe(objectDescription(obj({}), counts));
  });

  it("a view, a synonym and a table function by their word", () => {
    expect(objectCells(obj({ kind: "view" }))?.mid).toBe("view");
    expect(objectCells(obj({ kind: "synonym" }))?.mid).toBe("synonym");
    expect(objectCells(obj({ kind: "tvf", columns: [], returnType: "TABLE" }))).toEqual({ mid: "table function", end: "sales → TABLE" });
  });

  it("functions, procedures and types keep one description: no cells", () => {
    for (const kind of ["func", "proc", "type"] as const) {
      expect(objectCells(obj({ kind }))).toBeUndefined();
      expect(objectRow(obj({ kind })).cells).toBeUndefined();
    }
  });

  it("a table with nothing known after its kind has an empty second cell", () => {
    expect(objectCells(obj({ columns: [] }), undefined, false)).toEqual({ mid: "table", end: "" });
  });
});

describe("cellsOfColumnDetail (tier 2's text, sidecar ColumnDetail)", () => {
  it("splits a text that says its nulls: the type, then the flags in tier 1's words, then the source", () => {
    expect(cellsOfColumnDetail("int NOT NULL PK · ebi: saas.Emp")).toEqual({ mid: "int", end: "PK · ebi: saas.Emp" });
    expect(cellsOfColumnDetail("character varying(20) NULL · o: public.orders")).toEqual({ mid: "character varying(20)", end: "null · o: public.orders" });
    expect(cellsOfColumnDetail("int NOT NULL")).toEqual({ mid: "int", end: "not null" });
    expect(cellsOfColumnDetail("int NULL PK")).toEqual({ mid: "int", end: "PK · null" });
  });

  it("a source holding ` · ` stays whole after the first one", () => {
    expect(cellsOfColumnDetail("int NULL · t: a · b")).toEqual({ mid: "int", end: "null · t: a · b" });
  });

  it("no type (the sidecar trims the space): the first cell is empty", () => {
    expect(cellsOfColumnDetail("NOT NULL PK · t: x")).toEqual({ mid: "", end: "PK · t: x" });
    expect(cellsOfColumnDetail("NULL")).toEqual({ mid: "", end: "null" });
  });

  it("a CTE's or derived table's column, whose nulls are not known: the type, then the source", () => {
    expect(cellsOfColumnDetail("text · r: CTE recent")).toEqual({ mid: "text", end: "r: CTE recent" });
    expect(cellsOfColumnDetail("timestamp with time zone · d: derived table")).toEqual({ mid: "timestamp with time zone", end: "d: derived table" });
  });

  it("a text that cannot be read for sure is not split", () => {
    expect(cellsOfColumnDetail("r: CTE recent")).toBeUndefined(); // the source alone
    expect(cellsOfColumnDetail("bigint")).toBeUndefined(); // the type alone
    expect(cellsOfColumnDetail("")).toBeUndefined();
    expect(cellsOfColumnDetail(undefined)).toBeUndefined();
    // MySQL / TiDB: an enum value holding ` · ` would split inside the type (an odd number of quotes before the first).
    expect(cellsOfColumnDetail("enum('a · b') NOT NULL · o: t")).toBeUndefined();
    expect(cellsOfColumnDetail("enum('a','b') NOT NULL · o: t")).toEqual({ mid: "enum('a','b')", end: "not null · o: t" });
  });
});

describe("tableColumns: the name and type columns of one list", () => {
  const row = (label: string, labelDetail?: string, asTable = true, kind: CompletionKind = "column"): ListRow => ({ label, labelDetail, asTable: asTable || undefined, kind, insertText: label, usageKey: label });

  it("as wide as the longest name (one character to spare) and the longest type of the rows drawn as a table", () => {
    expect(tableColumns([row("bjsh.intId", "bigint"), row("bjsh.strModuleName", "nvarchar(300)"), row("ORDER BY CASE WHEN x", undefined, false, "keyword")])).toEqual({ name: 19, type: 13 });
  });

  it("measures every column, table, temp table and CTE row, cells or not: a table in scope or an alias is not cut to the others' width", () => {
    expect(tableColumns([row("o.id", "int"), row("sales.OrderLinesArchive", undefined, false, "table"), row("#scratch_rows", undefined, false, "tempTable"), row("recent", undefined, false, "cte")])).toEqual({ name: 24, type: 4 });
  });

  it("an East Asian name takes two cells a character", () => {
    expect(shownWidth("o.顧客メールアドレス")).toBe(20);
    expect(shownWidth("고객")).toBe(4);
    expect(shownWidth("Ünïcødé")).toBe(7);
    expect(shownWidth("𠀀x")).toBe(3); // a CJK extension character, outside the 16-bit range
    expect(shownWidth("\uD800a")).toBe(2); // a lone high surrogate is one cell, and the letter after it counts
    expect(tableColumns([row("o.顧客メールアドレス", "nvarchar(50)")])).toEqual({ name: 21, type: 12 });
  });

  it("clamped: a very long name or type is cut instead of pushing the rest out; a short list keeps some room", () => {
    expect(tableColumns([row("x".repeat(90), "y".repeat(60))])).toEqual({ name: 40, type: 22 });
    expect(tableColumns([row("a", "int")])).toEqual({ name: 8, type: 4 });
  });

  it("nothing when no row has cells (keywords, functions, snippets)", () => {
    expect(tableColumns([row("SELECT", undefined, false)])).toBeUndefined();
    expect(tableColumns([])).toBeUndefined();
  });
});
