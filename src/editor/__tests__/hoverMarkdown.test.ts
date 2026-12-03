import { describe, expect, it } from "vitest";
import { columnLines, columnsTable, commentLine, mdCell, mdCode, mdFence, mdText, objectExtras, objectHeader, paramText } from "../hoverMarkdown";

describe("hover markdown escaping (L10)", () => {
  it("escapes what would make a link, an image, HTML, emphasis or a cell, on one line", () => {
    expect(mdText("[a](u) ![i](u) <b>x</b> *e* _u_ ~s~ a|b &amp;")).toBe("\\[a\\]\\(u\\) \\!\\[i\\]\\(u\\) \\<b\\>x\\</b\\> \\*e\\* \\_u\\_ \\~s\\~ a\\|b \\&amp;");
    expect(mdText("dbo.Orders.OrderId")).toBe("dbo.Orders.OrderId");
    expect(mdText("a\nb\r\nc d")).toBe("a b c d");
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
});

describe("descriptions, indexes, enum values and parameter defaults (completion audit Phase 1 item 7)", () => {
  const col = (name: string, comment?: string) => ({ name, type: "int", nullable: true, identity: false, computed: false, pk: false, ordinal: 1, ...(comment ? { comment } : {}) });

  it("shows a description as one italic, escaped line that cannot start a heading, a list or a link", () => {
    expect(commentLine("One row per order")).toEqual(["*One row per order*"]);
    expect(commentLine("# Title\n- item [x](https://evil.example)")).toEqual(["*# Title - item \\[x\\]\\(https://evil.example\\)*"]);
    expect(commentLine("  ")).toEqual([]);
    expect(commentLine(undefined)).toEqual([]);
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
