import { describe, expect, it } from "vitest";
import type { SnapColumn } from "../../ipc/contract";
import { columnLines, columnsTable, commentLine, mdCell, mdCode, mdFence, mdText, objectExtras, objectHeader, paramText, plainText } from "../hoverMarkdown";

describe("hover markdown escaping (L10)", () => {
  it("escapes what would make a link, an image, HTML, emphasis or a cell, on one line", () => {
    expect(mdText("[a](u) ![i](u) <b>x</b> *e* _u_ ~s~ a|b &amp;")).toBe("\\[a\\]\\(u\\) \\!\\[i\\]\\(u\\) \\<b\\>x\\</b\\> \\*e\\* \\_u\\_ \\~s\\~ a\\|b \\&amp;");
    expect(mdText("dbo.Orders.OrderId")).toBe("dbo.Orders.OrderId");
    expect(mdText("a\nb\r\nc d")).toBe("a b c d");
  });

  it("writes out an invisible or right-to-left character of a name, comment, type or default (S16)", () => {
    expect(mdText("or\u202eders")).toBe("or\\\\u202eders"); // the backslash escaped: it reads \u202e
    expect(mdCode("i\u200bnt")).toBe("`i\\u200bnt`");
    expect(paramText({ name: "@a\u200b", type: "int", output: false, hasDefault: false })).toBe("@a\\u200b int");
    const col = { name: "I\u200bd", type: "in\u2066t", nullable: false, identity: false, computed: false, pk: false, ordinal: 1, comment: "a\u202eb", default: "'\u200b'" };
    const all = [objectHeader({ schema: "d\u200bbo", name: "o\u202e", kind: "table", note: "n\u200b" }), ...columnLines("o.I\u200bd", col, "x\u200b.y"), ...commentLine("c\u200b")].join();
    expect(all).not.toMatch(/[\u200b\u202e\u2066]/);
    expect(plainText(mdText("a\u202eb"))).toBe("a\\u202eb");
    // A description in a script that is written with joiners stays readable.
    expect(commentLine("র\u200d্যাম می\u200cخواهم 👩\u200d💻")).toEqual(["*র\u200d্যাম می\u200cخواهم 👩\u200d💻*"]);
  });

  it("fences inline code longer than any backtick run in it", () => {
    expect(mdCode("int")).toBe("`int`");
    expect(mdCode("a`b")).toBe("``a`b``");
    expect(mdCode("`x``")).toBe("``` `x`` ```");
  });

  it("escapes pipes in table cells, code cells included", () => {
    expect(mdCell("a|b")).toBe("a\\|b");
    expect(mdCell("int|x", true)).toBe("`int\\|x`");
  });

  it("fences a code block so a line of backticks inside cannot end it", () => {
    expect(mdFence("sql", "a\nb")).toBe("```sql\na\nb\n```");
    expect(mdFence("sql", "a ``` b")).toBe("````sql\na ``` b\n````");
  });

  it("plainText reads the markdown it built as plain text: a table's rows as lines, no marks, escapes undone", () => {
    const col = (name: string, pk = false) => ({ name, type: "int|x", nullable: !pk, identity: pk, computed: false, pk, ordinal: 1, comment: pk ? "the *key*" : undefined });
    const md = [objectHeader({ schema: "dbo", name: "Orders_[1]", kind: "table", columns: [col("OrderId", true), col("Total")] }), ...columnsTable([col("OrderId", true), col("Total")]), mdFence("sql", "select `a` from t")].join("\n\n");
    const plain = plainText(md);
    expect(plain.split("\n")).toEqual([
      "dbo.Orders_[1] · table · 2 columns",
      "key OrderId, int|x, not null · identity, the *key*",
      "Total, int|x, null",
      "select `a` from t",
    ]);
  });

  it("finds the longest backtick run of 150,000 separate runs without overflowing the stack (a name has no length cap)", () => {
    const name = "`a".repeat(150_000);
    const code = mdCode(name);
    expect(code.startsWith("`` `a")).toBe(true);
    expect(code.endsWith("`a ``")).toBe(true);
    const fenced = mdFence("sql", `${name}\`\`\`\``);
    expect(fenced.startsWith("`````sql\n")).toBe(true);
    expect(fenced.endsWith("\n`````")).toBe(true);
  });
});

describe("descriptions, indexes, enum values and parameter defaults (completion audit Phase 1 item 7)", () => {
  const col = (name: string, comment?: string) => ({ name, type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1, ...(comment ? { comment } : {}) });

  it("shows a description as one italic, escaped line that cannot start a heading, a list or a link", () => {
    expect(commentLine("One row per order")).toEqual(["*One row per order*"]);
    expect(commentLine("# Title\n- item [x](https://evil.example)")).toEqual(["*# Title - item \\[x\\]\\(https\\://evil.example\\)*"]);
    expect(commentLine("  ")).toEqual([]);
    expect(commentLine(undefined)).toEqual([]);
  });

  it("a pipe in a cell stays in the cell whatever backslashes come before it (marked counts them: odd = escaped)", () => {
    expect(mdCell(String.raw`a|b`, true)).toBe(String.raw`${"`"}a\|b${"`"}`); // none: one is added
    expect(mdCell(String.raw`a\|b`, true)).toBe(String.raw`${"`"}a\|b${"`"}`); // an odd run is already escaped
    expect(mdCell(String.raw`a\\|b`, true)).toBe(String.raw`${"`"}a\\\|b${"`"}`); // an even run gets one more
    expect(mdCell(String.raw`a\|b`)).toBe(String.raw`a\\\|b`); // text: the backslash and the pipe are escaped by mdText
  });

  describe("rendered by Monaco's own markdown parser (L10)", async () => {
    const { marked } = await import("monaco-editor/esm/vs/base/common/marked/marked.js");

    it("a server type cannot split a column row into a link (two backslashes before the pipe)", () => {
      const hostile = { ...col("c"), type: String.raw`a\\|[x](https://evil.example) b` };
      const html = marked.parse(columnLines("dbo.t.c", hostile).join("\n\n"));
      expect(html).not.toContain("<a ");
      // The type stays one code cell and the nullability cell is still the last (marked cuts a split row to 3 cells).
      const cells = [...html.matchAll(/<td[^>]*>([\s\S]*?)<\/td>/g)].map((m) => m[1]);
      expect(cells).toHaveLength(3);
      expect(cells[1]).toMatch(/^<code>[^<]*<\/code>$/);
      expect(cells[2]).toBe("<em>null</em>");
    });

    it("a long backslash run in a name or type is escaped in linear time (a SQLite name has no length cap)", () => {
      const run = "\\".repeat(200_000);
      const t = performance.now();
      mdCell(`${run}x`);
      mdCell(`${run}x`, true);
      // Before the lookbehind: about 1.2 s at 20,000 backslashes and 286 s for these two calls (quadratic); with it the
      // two calls took 17–35 ms (2026-12-08, node 26, mostly mdText's per-character escaping). The limit leaves CI room.
      expect(performance.now() - t).toBeLessThan(2000);
    });

    it("a bare URL, www. name or e-mail address in a name or description is not made a link, and reads as written", () => {
      const named = { ...col("https://evil.example/x"), comment: "see www.evil.example or mail a@evil.example" };
      const html = marked.parse(columnLines("dbo.www.evil.example.c", named).join("\n\n"));
      expect(html).not.toContain("<a ");
      expect(html).toContain("dbo.www.evil.example.c");
      expect(html).toContain("https://evil.example/x");
      expect(html).toContain("see www.evil.example or mail a@evil.example");
      const header = marked.parse(objectHeader({ schema: "https://e.x", name: "t", kind: "table" }));
      expect(header).not.toContain("<a ");
    });
  });

  it("adds a Description column only when a shown column has one, cut and with pipes escaped", () => {
    expect(columnsTable([col("a"), col("b")])[0]).not.toContain("Description");
    const t = columnsTable([col("a", "x".repeat(100)), col("b"), col("c", "a|b")])[0];
    expect(t).toContain("| Column | Type | Nullability | Description |");
    expect(t).toContain(`| a | \`int\` | *null* | ${"x".repeat(79)}… |`);
    expect(t).toContain("| b | `int` | *null* |  |");
    expect(t).toContain("| c | `int` | *null* | a\\|b |");
    expect(columnLines("dbo.t.c", col("c", "Gross"))).toContain("*Gross*");
  });

  it("a column with a part in the key says it in place of null or not null, and the others say nothing", () => {
    const col = (name: string, type: string, o: Partial<SnapColumn> = {}): SnapColumn => ({ name, type, nullable: !o.pk, identity: false, computed: false, pk: false, ordinal: 1, ...o });
    const columns = [col("sensor", "uuid", { pk: true, keyRole: "partition", keyPosition: 1 }), col("at", "timestamp", { pk: true, keyRole: "clustering", keyPosition: 1, keyDescending: true }), col("site", "text", { keyRole: "static" }), col("note", "text")];
    expect(columnsTable(columns)[0].split("\n")).toEqual([
      "| Column | Type | Key |", "|:---|:---|:---|", "| **🔑 sensor** | `uuid` | partition key 1 |", "| **🔑 at** | `timestamp` | clustering ↓ |", "| site | `text` | static |", "| note | `text` |  |",
    ]);
    expect(columnLines("shop.readings.sensor", columns[0])[1]).toContain("partition key 1");
    expect(columnsTable([col("note", "text")])[0]).toContain("Nullability"); // no part known: as on every engine
  });

  it("a type with fields says so where the engine calls them that; elsewhere its columns stay columns", () => {
    const fields = [1, 2, 3].map((n): SnapColumn => ({ name: `f${n}`, type: "text", nullable: true, identity: false, computed: false, pk: false, ordinal: n }));
    expect(objectHeader({ schema: "shop", name: "address", kind: "type", columns: fields }, true)).toBe("**shop.address** · *type · 3 fields*");
    expect(objectHeader({ schema: "shop", name: "address", kind: "type", columns: fields })).toBe("**shop.address** · *type · 3 columns*"); // a PostgreSQL composite type
    expect(objectHeader({ schema: "shop", name: "address", kind: "type", columns: fields.slice(1, 2) }, true)).toBe("**shop.address** · *type · 1 field*");
    expect(objectHeader({ schema: "shop", name: "orders", kind: "table", columns: fields })).toContain("3 columns");
    const table = columnsTable(fields, 2, true);
    expect(table[0]).toContain("| Field | Type |");
    expect(table[1]).toBe("*…and 1 more fields*");
  });

  it("shows one column as a one-row table, like a table's hover, with its key, reference, default and description", () => {
    const key = { ...col("intId", "x".repeat(100)), type: "bigint", nullable: false, identity: true, pk: true, default: "(0)" };
    const lines = columnLines("saas.Org.intId", key, "saas.Account(intId)");
    expect(lines).toEqual([
      "**saas.Org.intId** · *column*",
      "| Column | Type | Nullability |\n|:---|:---|:---|\n| **🔑 intId** | `bigint` | not null · identity |",
      "references `saas.Account(intId)`",
      "default `(0)`",
      `*${"x".repeat(100)}*`, // in full below the table, not cut into a Description cell
    ]);
    // A server name cannot add a cell or markup to the row.
    expect(columnLines("dbo.t.a|b", { ...col("a|b"), computed: true })[1]).toContain("| a\\|b | `int` | *null* · computed |");
  });

  it("lists an enum's values, a domain's base type and a table's indexes", () => {
    expect(objectExtras({ kind: "type", note: "enum", members: ["new", "paid"] })).toEqual(["values `'new'`, `'paid'`"]);
    expect(objectExtras({ kind: "type", note: "domain", returnType: "numeric(12,2)" })).toEqual(["over `numeric(12,2)`"]);
    expect(objectExtras({
      kind: "table",
      indexes: [{ name: "pk_orders", isPrimary: true, isUnique: true, columns: ["id"] }, { name: "ix_status", isPrimary: false, isUnique: false, columns: ["status", "day"] }],
    })).toEqual(["indexes: primary key `pk_orders` (id) · `ix_status` (status, day)"]);
    expect(objectHeader({ schema: "public", name: "similarity", kind: "func", note: "extension · pg_trgm" })).toBe("**public.similarity** · *func · extension · pg\\_trgm*");
  });

  it("writes a parameter's default as read, or `default` when only its presence is known", () => {
    expect(paramText({ name: "@top", type: "int", output: false, hasDefault: true, default: "10" })).toBe("@top int = 10");
    expect(paramText({ name: "@out", type: "int", output: true, hasDefault: true, default: "NULL" })).toBe("@out int = NULL OUTPUT");
    expect(paramText({ name: "p", type: "int", output: false, hasDefault: true })).toBe("p int = default");
    expect(paramText({ name: "@n", type: "nvarchar(20)", output: false, hasDefault: true, default: "N'a\nb'" })).toBe("@n nvarchar(20) = N'a b'");
  });
});
