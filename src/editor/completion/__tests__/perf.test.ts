import { describe, it, expect, vi } from "vitest";
import { IDX } from "./fixture";
import type { Dialect } from "../../../ipc/contract";
import { complete } from "../complete";
import { countReads, farPasses } from "./fixtures/countReads";
import { clearTokenCache, getStream, tokenize } from "../lexer";
import { semanticSpans } from "../scanner";
import { hugeSchema, hugeSchemaStatements, LARGE_SCHEMA_ENGINES, largeSchema, largeSchemaStatements } from "./fixtures/largeSchema";

const BLOCK = (i: number) => `
  DECLARE @v${i} int = ${i};
  -- block ${i}: refresh customer totals
  ;WITH recent${i} (CustomerId, Total) AS (
    SELECT o.CustomerId, SUM(o.TotalAmount)
    FROM dbo.Orders o WITH (NOLOCK)
    WHERE o.OrderDate >= DATEADD(day, -${i}, SYSDATETIME())
    GROUP BY o.CustomerId
  )
  SELECT c.CustomerId, c.FullName, r.Total,
         CASE WHEN r.Total > 1000 THEN 'gold' ELSE 'std' END AS Tier
  FROM dbo.Customers c
  JOIN recent${i} r ON r.CustomerId = c.CustomerId
  WHERE c.Email LIKE N'%@example.com';
  IF @v${i} > 10
  BEGIN
    UPDATE dbo.Orders SET Status = 'checked' WHERE CustomerId = @v${i}
  END
  MERGE dbo.OrderItems AS t
  USING (SELECT OrderId, ProductId FROM dbo.OrderItems) AS s ON t.OrderId = s.OrderId
  WHEN MATCHED THEN UPDATE SET Quantity = t.Quantity + 1;
  /* trailing
     comment */
  EXEC dbo.usp_GetCustomerOrders @CustomerId = @v${i};
`;

function bigScript(): { text: string; cursor: number } {
  const parts: string[] = ["CREATE OR ALTER PROCEDURE dbo.Big @CustomerId int AS\nBEGIN\n"];
  const lines = BLOCK(0).split("\n").length - 1;
  const n = Math.ceil(12000 / lines);
  const mid = Math.floor(n / 2);
  let cursor = -1;
  for (let i = 0; i < n; i++) {
    if (i === mid) {
      const head = parts.join("") + "  SELECT o.";
      cursor = head.length;
      parts.push("  SELECT o. FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId\n");
    }
    parts.push(BLOCK(i));
  }
  parts.push("END\nGO\n");
  return { text: parts.join(""), cursor };
}

const median = (xs: number[]) => [...xs].sort((a, b) => a - b)[Math.floor(xs.length / 2)];
// The times of §14 (#4, #4b, #4f, #38) are asserted on a quiet machine only: by `pnpm bench`, and here with
// QUERITHM_PERF_STRICT=1. Beside the suite's other workers a 2 ms case read 18.8 ms, and a shared CI runner does worse, so
// in the suite each test counts the work instead: what each of these regressions did was look at every object or every
// token on a keystroke, and that is a number that does not depend on the machine (2026-12-16).
const STRICT = process.env.QUERITHM_PERF_STRICT === "1";
// Each lexes hundreds of kilobytes many times over: a second or two alone, more than the 5 s a test has beside busy processes.
vi.setConfig({ testTimeout: 60_000 });
const p95 = (xs: number[]) => [...xs].sort((a, b) => a - b)[Math.floor(xs.length * 0.95)];
/** §14 #4 bounds the p95 (≤ 5 ms). */
function within5ms(times: number[], what: string) {
  if (STRICT) expect(p95(times), `p95: ${what}`).toBeLessThan(5);
}

/**
 * Tokens a keystroke lexes: those of the text's stream that were not in the one before. A token away from the edit stays the
 * same object, only moved (lexer.ts incremental), so a script lexed again shows as all of its tokens, a line as all of the line's.
 */
function newTokens(dialect: Dialect): (text: string) => number {
  let known = new WeakSet<object>();
  return (text) => {
    const { code } = getStream(text, dialect);
    const fresh = code.filter((t) => !known.has(t));
    known = new WeakSet(code);
    return fresh.length;
  };
}
/**
 * A keystroke passes over the script nowhere, not in the lexer (newTokens) and not beside it: what `t` holds further from `off`
 * is hardly looked at (a twentieth at most here, the words that declare something). The letter typed is replaced by another, so
 * that no token moves: the lexer's own shift of what follows an edit would be one pass.
 */
function expectNoPass(dialect: Dialect, t: string, off: number, body = 0) {
  const typed = (c: string) => t.slice(0, off) + c + t.slice(off);
  const list = (c: string) => complete({ text: typed(c), offset: off + 1, dialect, schema: IDX });
  list("S");
  expect(farPasses(getStream(typed("S").slice(body), dialect).code, off - body, () => list("T")), "passes over the tokens far from the cursor").toBeLessThan(0.25);
  clearTokenCache(); // the counting tokens
}
/** A keystroke's own: the word typed and what the lexer reads until it is in step again. The scripts here hold 60,000 and more. */
const KEYSTROKE_TOKENS = 200;

// §14 #38 (App Themes §5.3): semantic colours for the visible range. Placed first, so the analyzer's code is still cold
// for the first call; the token cache is warm (the editor's completion and highlighting have lexed the text already).
describe("performance: semantic spans", () => {
  it("CTE names and schema prefixes for a viewport of a ~12,000-line procedure", () => {
    clearTokenCache();
    const { text } = bigScript();
    const lineStart = [0];
    for (let i = 0; i < text.length; i++) if (text.charCodeAt(i) === 10) lineStart.push(i + 1);
    const view = (top: number) => [lineStart[top], lineStart[top + 60]] as const; // ~60 visible lines
    // Monaco's model.getValue() is a new string per request: alternate two equal strings so every call pays the cache compare.
    const copy = [text.slice(0, text.length >> 1), text.slice(text.length >> 1)].join("");
    const s0 = performance.now();
    getStream(text, "tsql");
    const lexMs = performance.now() - s0;
    const mid = lineStart.length >> 1;
    const s1 = performance.now();
    const first = semanticSpans(copy, "tsql", ...view(mid), IDX);
    const firstMs = performance.now() - s1;
    expect(first.some((x) => x.kind === "cte") && first.some((x) => x.kind === "schema")).toBe(true);
    // Only what stands around the viewport is read, not the script.
    const { code } = getStream(text, "tsql");
    const tokens = countReads(code, "kind");
    semanticSpans(text, "tsql", ...view(mid + 100), IDX);
    expect(tokens.reads, "tokens looked at for one viewport").toBeLessThan(code.length / 4);
    clearTokenCache();
    getStream(text, "tsql");
    const times: number[] = [];
    for (let r = 0; r < 200; r++) {
      const top = mid - 2000 + r * 20;
      const s = performance.now();
      const spans = semanticSpans(r % 2 ? copy : text, "tsql", ...view(top), IDX);
      times.push(performance.now() - s);
      expect(spans.length).toBeGreaterThan(0);
    }
    const med = median(times), p = p95(times);
    console.log(`semantic spans, ${lineStart.length} lines, 60-line viewport: first ${firstMs.toFixed(3)} ms (lexing beforehand ${lexMs.toFixed(1)} ms), median ${med.toFixed(3)} ms, p95 ${p.toFixed(3)} ms`);
    if (!STRICT) return;
    expect(p).toBeLessThan(4);
    expect(firstMs).toBeLessThan(30);
  });
});

describe("performance", () => {
  it.each(["tsql", "oracle", "pg", "mySql"] as const)("%s: a table nobody knows is looked for among the names that can make it, once for a text", (dialect) => {
    // §14 #4.oracle read 15 ms (0.7 before): every name of a 12,000-line package was folded and compared, at each request.
    const block = "UPDATE orders SET note = 'x' WHERE customer_id = 1;\nSELECT o.total_amount FROM orders o WHERE o.order_id = 2;\n";
    const script = `${block.repeat(1_500)}SELECT n.id FROM nowhere n JOIN orders o ON n.`;
    clearTokenCache();
    const ask = () => complete({ text: script, offset: script.length, dialect, schema: IDX });
    const { code } = getStream(script, dialect);
    const compared = countReads(code, "value");
    ask();
    expect(code.length).toBeGreaterThan(30_000);
    expect(compared.reads, "names compared").toBeLessThan(code.length / 20);
    const passed = countReads(code, "upper");
    ask();
    expect(passed.reads, "tokens looked at by the next request").toBeLessThan(code.length / 4);
    clearTokenCache(); // the counting tokens
  });

  it("tier-1 completion on a ~12,000-line procedure while typing", () => {
    clearTokenCache();
    const { text, cursor } = bigScript();
    expect(text.split("\n").length).toBeGreaterThanOrEqual(12000);
    // warm-up (first full tokenization)
    let t = text;
    let off = cursor;
    complete({ text: t, offset: off, dialect: "tsql", schema: IDX });
    const lexed = newTokens("tsql");
    lexed(t);
    let most = 0;
    const times: number[] = [];
    const word = "TotalAmount";
    for (let r = 0; r < 40; r++) {
      // simulate typing: each keystroke produces a new text string
      const ch = word[r % word.length];
      t = t.slice(0, off) + ch + t.slice(off);
      off++;
      const s = performance.now();
      const res = complete({ text: t, offset: off, dialect: "tsql", schema: IDX });
      times.push(performance.now() - s);
      most = Math.max(most, lexed(t));
      expect(res.context.qualifier).toBe("o");
      if (r % word.length === word.length - 1) {
        // erase the word again (backspaces collapsed into one edit)
        t = t.slice(0, off - word.length) + t.slice(off);
        off -= word.length;
      }
    }
    const med = median(times), p = p95(times);
    console.log(`tier-1 completion, ${text.split("\n").length} lines: median ${med.toFixed(3)} ms, p95 ${p.toFixed(3)} ms`);
    // §14 #4 bounds the p95 (completion audit: this asserted only the median).
    expect(most, "tokens lexed for one keystroke").toBeLessThan(KEYSTROKE_TOKENS);
    expectNoPass("tsql", t, off);
    within5ms(times, "~12,000-line procedure");
  });

  // Completion audit M16: `FROM |` typed in the middle of the ~12,000-line procedure. 2026-11-25, this machine, busy,
  // esbuild bundle under node, three alternating runs: before (the statement-start walk from the script's first token,
  // the line-start re-lex) median 0.66–0.87 ms, p95 1.88–3.68 ms; after median 0.40–0.43 ms, p95 1.32–1.76 ms.
  it("tier-1 completion while typing a table name after FROM in a ~12,000-line procedure (audit M16)", () => {
    clearTokenCache();
    const { text } = bigScript();
    const mid = text.indexOf("  SELECT o. FROM");
    let t = text.slice(0, mid) + "  SELECT * FROM \n" + text.slice(mid);
    let off = mid + "  SELECT * FROM ".length;
    complete({ text: t, offset: off, dialect: "tsql", schema: IDX });
    const lexed = newTokens("tsql");
    lexed(t);
    let most = 0;
    const times: number[] = [];
    const word = "Orders";
    for (let r = 0; r < 60; r++) {
      t = t.slice(0, off) + word[r % word.length] + t.slice(off);
      off++;
      const s = performance.now();
      const res = complete({ text: t, offset: off, dialect: "tsql", schema: IDX });
      times.push(performance.now() - s);
      most = Math.max(most, lexed(t));
      expect(res.context.clause).toBe("from");
      if (r % word.length === word.length - 1) {
        t = t.slice(0, off - word.length) + t.slice(off);
        off -= word.length;
      }
    }
    expect(most, "tokens lexed for one keystroke").toBeLessThan(KEYSTROKE_TOKENS);
    // The statement's start is searched back from the cursor, not from the script's first token.
    expectNoPass("tsql", t, off);
    within5ms(times, "typing after FROM");
  });

  // §14 #4b, completion audit H9: p95 ≤ 5 ms on every engine. 2026-11-25, this machine (busy: sidecar builds running),
  // esbuild bundle under node, 200 runs: FROM | p95 1.7–3.5 ms, JOIN | 2.0–2.8 ms on the six engines (before the ranking
  // kept numbers and built only the kept 500 items: T-SQL FROM | median 5.0 ms, p95 12.3 ms).
  it.each(LARGE_SCHEMA_ENGINES)("tier-1 completion on a 5,000-table schema: %s (§14 #4b, completion audit H9)", async (d) => {
    const { buildSchemaIndex } = await import("../schemaIndex");
    const { snapshot, loginSchema } = largeSchema(d);
    const idx = buildSchemaIndex(snapshot, d, ["db"], loginSchema);
    if (STRICT) {
      for (const sql of largeSchemaStatements(d)) {
        const run = () => complete({ text: sql, offset: sql.length, dialect: d, schema: idx });
        for (let w = 0; w < 10; w++) run();
        within5ms(Array.from({ length: 150 }, () => { const s = performance.now(); run(); return performance.now() - s; }), `${d}: ${sql}`);
      }
    }
    // The 500 best come from names sorted once (nameIndex.ts): the objects themselves are read for the rows alone, and for
    // the word's one ranking; matching and ranking each of them read its name five times over.
    const names = countReads(snapshot.objects, "name");
    for (const sql of largeSchemaStatements(d)) {
      const run = () => complete({ text: sql, offset: sql.length, dialect: d, schema: idx }).items.length;
      run(); // the names are sorted, and the first JOIN indexes the columns by name, once
      names.reads = 0;
      expect(run()).toBe(500);
      expect(names.reads, `${d}: ${sql}`).toBeLessThan(snapshot.objects.length * 3);
    }
    // Below the size that has sorted names every table is ranked, but only the 500 kept become items: a detail, an insert
    // text and documentation, for which the table's columns are read (audit H9: they were built for all of them).
    const some = { ...snapshot, objects: snapshot.objects.slice(0, 1900), fks: [] };
    const columns = countReads(some.objects, "columns");
    const small = buildSchemaIndex(some, d, ["db"], loginSchema);
    for (const sql of largeSchemaStatements(d)) {
      const run = () => complete({ text: sql, offset: sql.length, dialect: d, schema: small }).items.length;
      run();
      columns.reads = 0;
      expect(run()).toBe(500);
      expect(columns.reads, `${d}: ${sql}, 1,900 tables`).toBeLessThan(some.objects.length);
    }
  }, 60_000);

  // Completion Phase 2 slice 7, large-schema mode: the same 5 ms with 100,000 objects. 2026-12-16, this machine, esbuild
  // bundle under node: FROM | median 48 ms before (every object ranked per key), 1.5-4 ms from the sorted names.
  it.each(LARGE_SCHEMA_ENGINES)("tier-1 completion on a schema of 100,000 objects: %s (§14 #4f)", async (d) => {
    const { buildSchemaIndex } = await import("../schemaIndex");
    const { snapshot, loginSchema } = hugeSchema(d);
    const idx = buildSchemaIndex(snapshot, d, ["db"], loginSchema);
    const statements = hugeSchemaStatements(d, snapshot.objects[0].name);
    const run = (sql: string) => complete({ text: sql, offset: sql.length, dialect: d, schema: idx }).items.length;
    for (const sql of statements) {
      expect(run(sql), `${d}: ${sql}`).toBe(sql.endsWith("cud") ? run(sql) : 500); // and the slot's names are sorted
      if (!STRICT) continue;
      for (let w = 0; w < 10; w++) run(sql);
      within5ms(Array.from({ length: 90 }, () => { const s = performance.now(); run(sql); return performance.now() - s; }), `${d}: ${sql}`);
    }
    // The 500 best come from names sorted once: a keystroke reads the names it lists and those that start alike, never all.
    const names = countReads(snapshot.objects, "name");
    for (const sql of statements) {
      names.reads = 0;
      run(sql);
      expect(names.reads, `${d}: ${sql}`).toBeLessThan(snapshot.objects.length / 2);
    }
    // Nor does a one-table statement's select list make a row of each function (its parameters are read for it).
    if (d === "cql") {
      const params = countReads(snapshot.objects, "params");
      expect(run("SELECT ")).toBe(500);
      expect(params.reads).toBeLessThan(5 * 500);
    }
  }, 60_000);

  // Completion audit M16: a script on one 458 KB line was re-lexed whole per keystroke (the incremental re-lex restarted
  // at the line's start): 2026-11-25, this machine, busy, typing in its middle: median 11.6 ms, p95 27.4 ms before;
  // median 0.8 ms (T-SQL) / 0.8 ms (PostgreSQL), p95 3.1 / 1.3 ms after.
  it.each(["tsql", "pg", "clickHouse", "cockroachDb"] as const)("tier-1 completion while typing in a script on one 458 KB line: %s (§14 #4, audit M16)", (d) => {
    clearTokenCache();
    const stmt = "SELECT o.OrderId, o.CustomerId, c.FullName FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId WHERE o.Status = 'x'; ";
    let t = stmt.repeat(Math.ceil(458_000 / stmt.length));
    let off = t.lastIndexOf("WHERE o.", t.length >> 1) + 8;
    complete({ text: t, offset: off, dialect: d, schema: IDX });
    const lexed = newTokens(d);
    lexed(t);
    let most = 0;
    const times: number[] = [];
    const word = "Status";
    for (let r = 0; r < 60; r++) {
      t = t.slice(0, off) + word[r % word.length] + t.slice(off);
      off++;
      const s = performance.now();
      const res = complete({ text: t, offset: off, dialect: d, schema: IDX });
      times.push(performance.now() - s);
      most = Math.max(most, lexed(t));
      expect(res.context.qualifier).toBe("o");
      if (r % word.length === word.length - 1) {
        t = t.slice(0, off - word.length) + t.slice(off);
        off -= word.length;
      }
    }
    expect(most, "tokens lexed for one keystroke").toBeLessThan(KEYSTROKE_TOKENS);
    expectNoPass(d, t, off);
    within5ms(times, `typing on one long line (${d})`);
  });

  // Phase D8: a CQL statement is read by a reader of its own (singleTable.ts), which also asks which keyspace a USE further
  // up names. Neither may pass over the script on a keystroke.
  it.each([[" ", "on one line"], ["\n", "on lines of their own"]])("tier-1 completion while typing in a 458 KB script of CQL (§14 #4), %j between its statements: %s", (between) => {
    clearTokenCache();
    const stmt = `SELECT order_id, status, total FROM orders WHERE customer_id = 8a3c2f10-5f0e-11ee-8c99-0242ac120002 AND status = 'x' ALLOW FILTERING;${between}`;
    let t = `USE shop;${between}` + stmt.repeat(Math.ceil(458_000 / stmt.length));
    let off = t.lastIndexOf("AND status", t.length >> 1) + 4;
    complete({ text: t, offset: off, dialect: "cql", schema: IDX });
    const lexed = newTokens("cql");
    lexed(t);
    let most = 0;
    const times: number[] = [];
    const word = "total";
    for (let r = 0; r < 60; r++) {
      t = t.slice(0, off) + word[r % word.length] + t.slice(off);
      off++;
      const s = performance.now();
      const res = complete({ text: t, offset: off, dialect: "cql", schema: IDX });
      times.push(performance.now() - s);
      most = Math.max(most, lexed(t));
      expect(res.context.clause).toBe("where");
      if (r % word.length === word.length - 1) {
        t = t.slice(0, off - word.length) + t.slice(off);
        off -= word.length;
      }
    }
    expect(most, "tokens lexed for one keystroke").toBeLessThan(KEYSTROKE_TOKENS);
    expectNoPass("cql", t, off);
    within5ms(times, "typing in a script of CQL");
  });

  // Code audit 2026-11-26, H13: in a PostgreSQL `$$` body not closed yet, the body (the document's tail) was lexed
  // incrementally from the document's stream — a full lex, as the body's code is one string there — and evicted it,
  // so the document was lexed again too: 2026-11-26, this machine, a .NET build running: median 48.7–65.2 ms before,
  // 0.6–2.0 ms after (complete() alone, 458 KB body, typing in its middle).
  it("tier-1 completion while typing in an unclosed 458 KB PostgreSQL $$ body (§14 #4, audit H13)", () => {
    clearTokenCache();
    const stmt = "  PERFORM o.order_id, o.customer_id FROM orders o JOIN customers c ON c.customer_id = o.customer_id WHERE o.status = 'x';\n";
    let t = "CREATE FUNCTION f() RETURNS int LANGUAGE plpgsql AS $$ BEGIN\n" + stmt.repeat(Math.ceil(458_000 / stmt.length));
    let off = t.lastIndexOf("WHERE o.", t.length >> 1) + 8;
    complete({ text: t, offset: off, dialect: "pg", schema: IDX });
    // The body is code of its own, lexed apart from the document, where it is one string.
    const body = () => t.slice(t.indexOf("$$") + 2);
    const lexed = newTokens("pg");
    lexed(body());
    let most = 0;
    const times: number[] = [];
    const word = "status";
    for (let r = 0; r < 60; r++) {
      t = t.slice(0, off) + word[r % word.length] + t.slice(off);
      off++;
      const s = performance.now();
      const res = complete({ text: t, offset: off, dialect: "pg", schema: IDX });
      times.push(performance.now() - s);
      most = Math.max(most, lexed(body()));
      expect(res.context.qualifier).toBe("o");
      if (r % word.length === word.length - 1) {
        t = t.slice(0, off - word.length) + t.slice(off);
        off -= word.length;
      }
    }
    expect(most, "tokens lexed for one keystroke").toBeLessThan(KEYSTROKE_TOKENS);
    expectNoPass("pg", t, off, t.indexOf("$$") + 2);
    within5ms(times, "typing in an unclosed $$ body");
    // The body's stream, lexed incrementally from its own last one, is the body's full lex.
    const bs = t.indexOf("$$") + 2;
    expect(getStream(t.slice(bs), "pg").code.map((x) => `${x.kind}:${x.start}:${x.end}`))
      .toEqual(tokenize(t.slice(bs), "pg").filter((x) => x.kind !== "comment").map((x) => `${x.kind}:${x.start}:${x.end}`));
  });

  it("incremental token cache matches a fresh tokenization after edits", () => {
    clearTokenCache();
    let { text } = bigScript();
    text = text.slice(0, 60000);
    getStream(text, "tsql");
    const edits: [number, number, string][] = [
      [1000, 0, "x"], [1000, 1, ""], [5000, 0, "'"], [5001, 0, "'"], [8000, 0, "/*"], [20000, 0, "*/"],
      [12000, 0, "\nGO\n"], [12001, 2, "GOX"], [300, 0, "--"], [30000, 5, ""], [40000, 0, "[abc"], [40000, 0, "N'"],
    ];
    for (const [pos, del, ins] of edits) {
      text = text.slice(0, pos) + ins + text.slice(pos + del);
      const s = getStream(text, "tsql");
      const fresh = tokenize(text, "tsql");
      const got = [...s.code, ...s.comments].sort((a, b) => a.start - b.start).map((x) => `${x.kind}:${x.start}:${x.end}`);
      expect(got).toEqual(fresh.map((x) => `${x.kind}:${x.start}:${x.end}`));
      const marks = fresh.filter((x) => x.kind === "go" || ((x.kind === "keyword" || x.kind === "ident") && ["DECLARE", "CREATE", "ALTER"].includes(x.upper)));
      expect(s.marks.map((x) => `${x.kind}:${x.start}`)).toEqual(marks.map((x) => `${x.kind}:${x.start}`));
    }
  });
});
