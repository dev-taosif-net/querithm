import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { Table, tableToIPC } from "apache-arrow";
import { Binary, Bool, Float64, Int32, Utf8 } from "apache-arrow";
import { dynamicColumn, makeBatch, ordersBatch, type DynamicCell } from "./fixtures";
import { unzip } from "./zip";

type Handler = (e: { data: unknown }) => Promise<void>;
const posted: unknown[] = [];
/** What the worker said with its last "done": the values it could not write whole. */
let notes: { shortened?: number; both?: number; cut?: number } = {};
// As a real worker: the transfer list detaches what it names, so a buffer sent twice fails as it would in the webview.
const fakeSelf: { onmessage?: Handler; postMessage: (m: unknown, transfer?: Transferable[]) => void } = {
  postMessage: (m, transfer = []) => void posted.push(structuredClone(m, { transfer })),
};

beforeAll(async () => {
  vi.stubGlobal("self", fakeSelf);
  await import("../export.worker");
});
afterEach(() => (posted.length = 0));

/**
 * Drives the worker's pull protocol (memory audit 2026-11-27 M3): the request, then "next" until done or an error.
 * Leaves the joined bytes (or the error message) as the one posted message, as the old single reply was.
 */
async function drive(data: unknown): Promise<void> {
  const start = posted.length;
  await fakeSelf.onmessage!({ data });
  const parts: Uint8Array[] = [];
  for (;;) {
    await fakeSelf.onmessage!({ data: "next" });
    const m = posted.pop() as { chunk?: Uint8Array; done?: boolean; error?: string };
    if (m.chunk) parts.push(m.chunk);
    else {
      posted.length = start;
      if (m.done) {
        notes = m as typeof notes;
        const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
        let off = 0;
        for (const p of parts) (out.set(p, off), (off += p.length));
        posted.push(out);
      } else posted.push(m);
      return;
    }
  }
}

const ipc = (b = ordersBatch()) => {
  const bytes = tableToIPC(new Table([b]), "stream");
  return bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer;
};
async function run(format: string, batches: ArrayBuffer[], sheetName = "S", columns?: unknown) {
  await drive({ format, batches, sheetName, ...(columns !== undefined ? { columns } : {}) });
  return posted[0];
}
const text = (u: unknown) => new TextDecoder().decode(u as Uint8Array);

describe("export worker", () => {
  it("csv: header then rows, NULL as empty, CRLF line ends", async () => {
    expect(text(await run("csv", [ipc()]))).toBe("id,name,qty\r\n1,one,10\r\n2,two,\r\n3,three,30\r\n");
  });

  it("tsv uses tabs; csv quotes separators, quotes and newlines", async () => {
    const b = makeBatch([{ name: "a,b", type: new Utf8(), values: ['x"y', "line\nbreak", "plain"] }]);
    expect(text(await run("csv", [ipc(b)]))).toBe('"a,b"\r\n"x""y"\r\n"line\nbreak"\r\nplain\r\n');
    posted.length = 0;
    const t = makeBatch([{ name: "a", type: new Utf8(), values: ["x\ty", "no,comma"] }, { name: "n", type: new Int32(), values: [1, 2] }]);
    expect(text(await run("tsv", [ipc(t)]))).toBe('a\tn\r\n"x\ty"\t1\r\nno,comma\t2\r\n');
  });

  // Memory audit 2026-11-27 (M3): a formatted input batch is let go of before the next one is read.
  it.each([
    ["csv", undefined], ["tsv", undefined], ["json", undefined], ["xlsx", undefined],
    // Selected columns (2026-12-22): picking columns changes nothing about how the batches are let go of.
    ["csv", [2, 0]], ["tsv", [2, 0]], ["json", [2, 0]], ["xlsx", [2, 0]],
  ])("%s (columns %j): each input batch is released once it is written", async (format, columns) => {
    const batches: (ArrayBuffer | null)[] = [ipc(), ipc(), ipc()];
    const out = await run(format, batches as ArrayBuffer[], "S", columns);
    expect(out).toBeInstanceOf(Uint8Array);
    expect(batches).toEqual([null, null, null]);
  });

  // Memory audit 2026-11-27 (M3, rest): CSV/TSV/JSON go out a batch at a time; the next batch is read only when the
  // writer asks for the next part, so the whole file is never built.
  it.each(["csv", "tsv", "json"])("%s: parts come a batch at a time, each batch read only when its part is asked for", async (format) => {
    const batches: (ArrayBuffer | null)[] = [ipc(), ipc(), ipc()];
    await fakeSelf.onmessage!({ data: { format, batches } });
    expect(batches.filter(Boolean)).toHaveLength(3); // the request alone formats nothing
    const sizes: number[] = [];
    for (;;) {
      await fakeSelf.onmessage!({ data: "next" });
      const m = posted.pop() as { chunk?: Uint8Array; done?: boolean };
      if (!m.chunk) break;
      sizes.push(m.chunk.length);
      expect(m.chunk.byteOffset).toBe(0);
      expect(m.chunk.byteLength).toBe(m.chunk.buffer.byteLength); // its own buffer: transferred, not a view into a bigger one
    }
    // header (csv/tsv) or "[" (json), one part per batch, then "]" for json
    expect(sizes).toHaveLength(format === "json" ? 5 : 4);
    expect(batches).toEqual([null, null, null]);
  });

  it("an xlsx part list joins to the same workbook finish() builds", async () => {
    const { XlsxWriter } = await import("../xlsx");
    const make = () => {
      const w = new XlsxWriter([{ name: "a", kind: "text", arrowTypeId: 5 } as never]);
      w.addRow(["x"]);
      return w;
    };
    const whole = await make().finish();
    const parts = await make().finishParts();
    expect(parts.length).toBeGreaterThan(1);
    expect(parts.reduce((n, p) => n + p.length, 0)).toBe(whole.length);
  });

  it("drain lets go of a batch before it hands out the next one", async () => {
    const { drain } = await import("../export.worker");
    const batches: (ArrayBuffer | null)[] = [new ArrayBuffer(1), null, new ArrayBuffer(2), new ArrayBuffer(3)];
    const seen: number[] = [];
    for (const buf of drain(batches)) {
      seen.push(buf.byteLength);
      // Everything up to and including the batch just handed out is already gone from the array.
      expect(batches.filter((b) => b !== null).length).toBe(3 - seen.length);
    }
    expect(seen).toEqual([1, 2, 3]); // a null slot is skipped
    expect(batches).toEqual([null, null, null, null]);
  });

  it("export all: every set's batches are released too", async () => {
    const all = [{ name: "a", batches: [ipc(), ipc()] as (ArrayBuffer | null)[] }, { name: "b", batches: [ipc()] as (ArrayBuffer | null)[] }];
    for (const format of ["xlsx", "csv"]) {
      const copy = all.map((s) => ({ name: s.name, batches: [...s.batches] }));
      posted.length = 0;
      await drive({ format, batches: [], all: copy });
      expect(posted[0]).toBeInstanceOf(Uint8Array);
      expect(copy.flatMap((s) => s.batches)).toEqual([null, null, null]);
    }
  });

  it("header is written once across batches", async () => {
    expect(text(await run("csv", [ipc(), ipc()])).split("\r\n").filter((l) => l === "id,name,qty")).toHaveLength(1);
  });

  it("json: integers become numbers, other values stay strings, NULL is null", async () => {
    const out = JSON.parse(text(await run("json", [ipc(), ipc()]))) as Record<string, unknown>[];
    expect(out).toHaveLength(6);
    expect(out[0]).toEqual({ id: 1, name: "one", qty: 10 });
    expect(out[1].qty).toBeNull();
  });

  it("json with no batches is an empty array", async () => {
    expect(JSON.parse(text(await run("json", [])))).toEqual([]);
  });

  it("csv with no batches is empty", async () => {
    expect((await run("csv", [])) as Uint8Array).toHaveLength(0);
  });

  it("xlsx produces a zip workbook, also with no rows", async () => {
    const out = (await run("xlsx", [ipc()])) as Uint8Array;
    expect(Array.from(out.slice(0, 2))).toEqual([0x50, 0x4b]);
    posted.length = 0;
    const empty = (await run("xlsx", [])) as Uint8Array;
    expect(Array.from(empty.slice(0, 2))).toEqual([0x50, 0x4b]);
  });

  it("xlsx failures are posted as an error message", async () => {
    await run("xlsx", undefined as never);
    expect(posted[0]).toEqual({ error: expect.any(String) });
  });

  it("handles bool columns", async () => {
    const b = makeBatch([{ name: "ok", type: new Bool(), values: [true, false] }]);
    expect(text(await run("csv", [ipc(b)]))).toBe("ok\r\n1\r\n0\r\n");
  });

  describe("dynamically typed columns (Phase D0f, SQLite)", () => {
    const cells: DynamicCell[] = [
      [1, "42"], [2, "1.5"], [1, "9223372036854775807"], [3, "42"], [4, "00ff"], [0, null], [2, "NaN"], [3, 'say "hi", ok'],
    ];
    const dyn = () => makeBatch([{ name: "id", type: new Int32(), values: cells.map((_, i) => i + 1), meta: { "q:typeName": "INTEGER" } }, ...dynamicColumn("v", cells, 1)]);

    it("csv writes each cell's text and never the hidden siblings", async () => {
      expect(text(await run("csv", [ipc(dyn())]))).toBe(
        'id,v\r\n1,42\r\n2,1.5\r\n3,9223372036854775807\r\n4,42\r\n5,00ff\r\n6,\r\n7,NaN\r\n8,"say ""hi"", ok"\r\n',
      );
    });

    it("json writes integers and reals as numbers when exact; big integers, NaN, text and blobs as strings; NULL as null", async () => {
      const raw = text(await run("json", [ipc(dyn())]));
      const out = JSON.parse(raw) as Record<string, unknown>[];
      expect(out.map((r) => r.v)).toEqual([42, 1.5, "9223372036854775807", "42", "00ff", null, "NaN", 'say "hi", ok']);
      expect(Object.keys(out[0])).toEqual(["id", "v"]);
      expect(raw).toContain('"v":"9223372036854775807"'); // the digits survive: no rounding to 9223372036854775808
    });

    it("a typed float column is unaffected: its values stay strings as before", async () => {
      const b = makeBatch([{ name: "f", type: new Float64(), values: [1.5, 2], meta: { "q:typeName": "float" } }]);
      expect((JSON.parse(text(await run("json", [ipc(b)]))) as Record<string, unknown>[]).map((r) => r.f)).toEqual(["1.5", 2]);
    });
  });
});

describe("export worker: only the selected columns (2026-12-22)", () => {
  // ordersBatch: id, name, qty. columns [2, 0] = qty then id, in that order.
  const sheetOf = async (columns?: unknown) => unzip((await run("xlsx", [ipc()], "S", columns)) as Uint8Array).get("xl/worksheets/sheet1.xml")!;

  it("csv and tsv: the header and the values of the picked columns only, in the order given", async () => {
    expect(text(await run("csv", [ipc(), ipc()], "S", [2, 0]))).toBe("qty,id\r\n10,1\r\n,2\r\n30,3\r\n10,1\r\n,2\r\n30,3\r\n");
    posted.length = 0;
    expect(text(await run("tsv", [ipc()], "S", [2, 0]))).toBe("qty\tid\r\n10\t1\r\n\t2\r\n30\t3\r\n");
  });

  it("json: only the picked keys, in the order given", async () => {
    const raw = text(await run("json", [ipc()], "S", [2, 0]));
    const out = JSON.parse(raw) as Record<string, unknown>[];
    expect(out).toEqual([{ qty: 10, id: 1 }, { qty: null, id: 2 }, { qty: 30, id: 3 }]);
    expect(Object.keys(out[0])).toEqual(["qty", "id"]);
    expect(raw).not.toContain("name");
  });

  it("xlsx: the header row, the values, the column widths and the filter hold the picked columns only", async () => {
    const s = await sheetOf([2, 0]);
    expect(s).toMatch(/<row r="1">.*>qty<.*>id<.*<\/row>/);
    expect(s).not.toContain(">name<");
    expect(s).not.toContain(">one<");
    expect(s).toContain('<c r="A2"><v>10</v></c>');
    expect(s).toContain('<c r="B2"><v>1</v></c>');
    expect(s).not.toContain('r="C1"');
    expect(s.match(/<col /g)).toHaveLength(2);
    expect(s).toContain('<autoFilter ref="A1:B4"/>');
  });

  it.each([
    ["absent", undefined],
    ["empty", []],
    ["only out of range", [3, -1, 99]],
    ["not whole numbers or not numbers", [0.5, "1", null, Number.NaN]],
    ["not an array", "0,1" as unknown],
  ])("columns %s: every column, as before", async (_what, columns) => {
    expect(text(await run("csv", [ipc()], "S", columns))).toBe("id,name,qty\r\n1,one,10\r\n2,two,\r\n3,three,30\r\n");
  });

  it("a repeated index is written once, an index out of range is skipped", async () => {
    expect(text(await run("csv", [ipc()], "S", [1, 1, 7, 0, 1]))).toBe("name,id\r\none,1\r\ntwo,2\r\nthree,3\r\n");
  });

  it("a set with no rows: the header of the picked columns only (csv, tsv, xlsx); json an empty array", async () => {
    const schemaOnly = () => {
      const bytes = tableToIPC(new Table(ordersBatch().schema), "stream");
      return bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer;
    };
    expect(text(await run("csv", [schemaOnly()], "S", [2, 0]))).toBe("qty,id\r\n");
    posted.length = 0;
    expect(text(await run("tsv", [schemaOnly()], "S", [1]))).toBe("name\r\n");
    posted.length = 0;
    expect(JSON.parse(text(await run("json", [schemaOnly()], "S", [2, 0])))).toEqual([]);
    posted.length = 0;
    const s = unzip((await run("xlsx", [schemaOnly()], "S", [2, 0])) as Uint8Array).get("xl/worksheets/sheet1.xml")!;
    expect(s).toMatch(/<row r="1">.*>qty<.*>id<.*<\/row><\/sheetData>/);
    expect(s).not.toContain(">name<");
  });

  it("pickColumns keeps each picked column's model, so its hidden sibling fields stay readable", async () => {
    const { pickColumns } = await import("../export.worker");
    const { buildColumns } = await import("../model");
    const cols = buildColumns(makeBatch([...dynamicColumn("a", [[1, "1"]]), ...dynamicColumn("b", [[3, "x"]], 1)]).schema);
    const picked = pickColumns(cols, [1]);
    expect(picked).toEqual([cols[1]]);
    expect(picked[0]).toMatchObject({ name: "b", field: 3, flagField: 4, classField: 5 });
    expect(pickColumns(cols, undefined)).toBe(cols);
  });
});

describe("export worker: JSON keys", () => {
  const set = (...cols: [string, unknown[]][]) => ipc(makeBatch(cols.map(([name, values]) => ({ name, type: new Int32(), values }))));

  it("a column named like an object's own parts, and names that are numbers, keep their value and their place", async () => {
    const raw = text(await run("json", [set(["zeta", [1]], ["__proto__", [2]], ["2024", [3]], ["1999", [4]])]));
    expect(raw).toBe('[\n  {"zeta":1,"__proto__":2,"2024":3,"1999":4}\n]\n');
  });

  it("names that repeat are told apart as the sidecar does, so no value is lost", async () => {
    const { jsonKeys } = await import("../export.worker");
    expect(jsonKeys(["id", "id", "id_1", "id", "name"])).toEqual(["id", "id_1", "id_1_1", "id_2", "name"]);
    expect(jsonKeys(["a", "b"])).toEqual(["a", "b"]);
  });
});

describe("export worker: the guard against formulas (CSV and TSV, off by default)", () => {
  const RISKY = ["=1+1", "+cmd", "-cmd|x", "@SUM(A1)", "\t=1", "\r\n@x", "\uff1d1", "a=b", " =1", "-5", "+1.5e3", "-", "", null];
  const GUARDED = ["'=1+1", "'+cmd", "'-cmd|x", "'@SUM(A1)", "'\t=1", "'\r\n@x", "'\uff1d1", "a=b", " =1", "-5", "+1.5e3", "'-", "", null];
  const texts = (name = "t") => ipc(makeBatch([{ name, type: new Utf8(), values: RISKY }, { name: "n", type: new Int32(), values: RISKY.map((_, i) => -i) }]));
  const file = async (format: string, batches: ArrayBuffer[], over = {}) => {
    posted.length = 0;
    await drive({ format, batches, sheetName: "S", ...over });
    return text(posted[0]);
  };
  const quoted = (v: string | null, sep: string) => (v == null ? "" : /["\n\r]/.test(v) || v.includes(sep) ? `"${v}"` : v);
  const expected = (cells: (string | null)[], sep: string, header = `t${sep}n`) => [header, ...cells.map((v, i) => `${quoted(v, sep)}${sep}${-i}`)].join("\r\n") + "\r\n";

  it.each([["csv", ","], ["tsv", "\t"]])("%s: absent or false, the file is what it always was", async (format, sep) => {
    expect(await file(format, [texts()])).toBe(expected(RISKY, sep));
    expect(await file(format, [texts()], { formulaGuard: false })).toBe(expected(RISKY, sep));
  });

  it.each([["csv", ","], ["tsv", "\t"]])("%s: on, a text that would run gets the mark in front; numbers and other texts stay", async (format, sep) => {
    expect(await file(format, [texts()], { formulaGuard: true })).toBe(expected(GUARDED, sep));
  });

  it("a column's name is guarded too, and so are the selected columns only", async () => {
    expect((await file("csv", [texts("=evil()")], { formulaGuard: true })).split("\r\n")[0]).toBe("'=evil(),n");
    expect((await file("csv", [texts("=evil()")], { formulaGuard: true, columns: [1] })).split("\r\n").slice(0, 2)).toEqual(["n", "0"]);
  });

  it("a dynamically typed column (SQLite) is judged cell by cell; JSON is left alone", async () => {
    const cells: DynamicCell[] = [[1, "-5"], [2, "-1.5"], [3, "=1"], [3, "-x"], [0, null]];
    const b = () => ipc(makeBatch(dynamicColumn("v", cells)));
    expect(await file("csv", [b()], { formulaGuard: true })).toBe("v\r\n-5\r\n-1.5\r\n'=1\r\n'-x\r\n\r\n");
    expect(JSON.parse(await file("json", [b()], { formulaGuard: true }))).toEqual([{ v: -5 }, { v: -1.5 }, { v: "=1" }, { v: "-x" }, { v: null }]);
  });

  it("every result set of a run in one save follows the setting", async () => {
    const all = () => [{ name: "R1", batches: [texts()] }, { name: "R2", batches: [texts()] }];
    for (const [formulaGuard, cells] of [[false, RISKY], [true, GUARDED]] as const) {
      posted.length = 0;
      await drive({ format: "csv", batches: [], sheetName: "", all: all(), formulaGuard });
      const files = [...unzip(posted[0] as Uint8Array).values()];
      expect(files).toHaveLength(2);
      for (const f of files) expect(f).toBe(expected(cells, ","));
    }
  });
});

describe("export worker: all result sets of a run (one save)", () => {
  const schemaOnly = () => {
    const t = new Table([makeBatch([{ name: "x", type: new Int32(), values: [] }])]);
    const bytes = tableToIPC(new Table(t.schema), "stream");
    return bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer;
  };
  const other = () => ipc(makeBatch([{ name: "code", type: new Utf8(), values: ["A", "B"] }]));
  async function runAll(format: string, all: { name: string; batches: ArrayBuffer[] }[]) {
    await drive({ format, batches: [], all });
    return posted[0] as Uint8Array;
  }

  it("Excel: a sheet per result set, each with its own columns, header filter and name; a set without rows keeps its header", async () => {
    const files = unzip(await runAll("xlsx", [{ name: "Result set 1", batches: [ipc()] }, { name: "Result set 2", batches: [other(), other()] }, { name: "Result set 3", batches: [schemaOnly()] }]));
    const book = files.get("xl/workbook.xml")!;
    expect([...book.matchAll(/<sheet name="([^"]+)"/g)].map((m) => m[1])).toEqual(["Result set 1", "Result set 2", "Result set 3"]);
    expect(book).toContain("'Result set 1'!$A$1:$C$4");
    expect(book).toContain("'Result set 2'!$A$1:$A$5");
    expect(book).toContain("'Result set 3'!$A$1:$A$1");
    expect(files.get("xl/worksheets/sheet1.xml")).toContain('<autoFilter ref="A1:C4"/>');
    expect(files.get("xl/worksheets/sheet2.xml")).toContain(">code<");
    expect(files.get("xl/worksheets/sheet2.xml")).toContain('<autoFilter ref="A1:A5"/>');
    expect(files.get("xl/worksheets/sheet3.xml")).toMatch(/<row r="1">.*>x<.*<\/row><\/sheetData>/);
  });

  it("CSV / TSV / JSON: a .zip with a file per result set, named safely and uniquely", async () => {
    const files = unzip(await runAll("csv", [{ name: "Result set 1", batches: [ipc()] }, { name: "Result set 2", batches: [other()] }, { name: "Result set 3", batches: [schemaOnly()] }]));
    expect([...files.keys()]).toEqual(["Result set 1.csv", "Result set 2.csv", "Result set 3.csv"]);
    expect(files.get("Result set 1.csv")).toBe("id,name,qty\r\n1,one,10\r\n2,two,\r\n3,three,30\r\n");
    expect(files.get("Result set 2.csv")).toBe("code\r\nA\r\nB\r\n");
    expect(files.get("Result set 3.csv")).toBe("x\r\n");
    posted.length = 0;
    const json = unzip(await runAll("json", [{ name: "a", batches: [other()] }]));
    expect(JSON.parse(json.get("a.json")!)).toEqual([{ code: "A" }, { code: "B" }]);
  });

  it("zip entry names: no path separators or reserved characters, no trailing dots, unique ignoring case", async () => {
    const { zipEntryNames } = await import("../export.worker");
    expect(zipEntryNames(["../etc/passwd", "a:b*c?", "Same", "same", "dots. ", ""], "csv")).toEqual([
      ".._etc_passwd.csv", "a_b_c_.csv", "Same.csv", "same (2).csv", "dots.csv", "result.csv",
    ]);
  });
});

// The grid draws a binary value's first 64 bytes; until 2026-12-26 the exports wrote that, and said nothing.
describe("export worker: long binary values", () => {
  const LONG = Uint8Array.from({ length: 100 }, (_, i) => i);
  const HEX = `0x${[...LONG].map((b) => b.toString(16).padStart(2, "0").toUpperCase()).join("")}`;
  const flagged = (values: (Uint8Array | null)[], cut: boolean[] = values.map(() => false)) => makeBatch([
    { name: "id", type: new Int32(), values: values.map((_, i) => i + 1) },
    { name: "img", type: new Binary(), values },
    { name: "img__truncated", type: new Bool(), values: cut, meta: { "q:hidden": "flag", "q:of": "img" } },
  ]);
  const sheet = (u: unknown) => unzip(u as Uint8Array).get("xl/worksheets/sheet1.xml")!;

  it("every byte is written in CSV, TSV, JSON and Excel, also for selected columns", async () => {
    const batch = () => ipc(flagged([LONG, null, LONG.subarray(0, 65)]));
    const short = HEX.slice(0, 2 + 2 * 65);
    expect(text(await run("csv", [batch()]))).toBe(`id,img\r\n1,${HEX}\r\n2,\r\n3,${short}\r\n`);
    expect(notes).toMatchObject({ shortened: 0, cut: 0 });
    posted.length = 0;
    expect(text(await run("tsv", [batch()], "S", [1]))).toBe(`img\r\n${HEX}\r\n\r\n${short}\r\n`);
    posted.length = 0;
    expect(JSON.parse(text(await run("json", [batch()])))).toEqual([{ id: 1, img: HEX }, { id: 2, img: null }, { id: 3, img: short }]);
    posted.length = 0;
    const xml = sheet(await run("xlsx", [batch()]));
    expect(xml).toContain(`>${HEX}</t>`);
    expect(xml).toContain(`>${short}</t>`);
    expect(notes).toMatchObject({ shortened: 0, cut: 0 });
  });

  it("every byte is written when all result sets go into one file", async () => {
    await drive({ format: "csv", batches: [], all: [{ name: "R1", batches: [ipc(flagged([LONG]))] }, { name: "R2", batches: [ipc()] }] });
    expect(unzip(posted.pop() as Uint8Array).get("R1.csv")).toBe(`id,img\r\n1,${HEX}\r\n`);
    await drive({ format: "xlsx", batches: [], all: [{ name: "R1", batches: [ipc(flagged([LONG]))] }] });
    expect(sheet(posted.pop())).toContain(`>${HEX}</t>`);
  });

  it("a value the grid holds only in part keeps its mark, and is counted; so is a shortened text", async () => {
    expect(text(await run("csv", [ipc(flagged([LONG, LONG], [true, false]))]))).toBe(`id,img\r\n1,${HEX}…\r\n2,${HEX}\r\n`);
    expect(notes).toMatchObject({ shortened: 1, cut: 0 });
    const words = makeBatch([
      { name: "t", type: new Utf8(), values: ["start", "whole", null] },
      { name: "t__truncated", type: new Bool(), values: [true, false, false], meta: { "q:hidden": "flag", "q:of": "t" } },
    ]);
    for (const format of ["tsv", "json", "xlsx"]) {
      posted.length = 0;
      await run(format, [ipc(words)]);
      expect(notes, format).toMatchObject({ shortened: 1, cut: 0 });
    }
    posted.length = 0;
    await drive({ format: "json", batches: [], all: [{ name: "a", batches: [ipc(words)] }, { name: "b", batches: [ipc(words)] }] });
    expect(notes).toMatchObject({ shortened: 2, cut: 0 });
  });

  it("Excel's cell limit: a binary value too long for a cell is marked, and every value cut there is counted", async () => {
    const big = new Uint8Array(20_000).fill(0xab);
    const fits = new Uint8Array(16_382).fill(0xcd); // 0x and 32,764 digits: one character under the limit
    const xml = sheet(await run("xlsx", [ipc(flagged([big, fits]))]));
    expect(xml).toContain(`>0x${"AB".repeat(16_382)}…</t>`);
    expect(xml).toContain(`>0x${"CD".repeat(16_382)}</t>`);
    expect(notes).toMatchObject({ shortened: 0, cut: 1 });
    posted.length = 0;
    await run("xlsx", [ipc(makeBatch([{ name: "t", type: new Utf8(), values: ["x".repeat(32_768), "x".repeat(32_767)] }]))]);
    expect(notes).toMatchObject({ shortened: 0, cut: 1 });
    // One that the sidecar cut is too long as well: said once.
    posted.length = 0;
    await run("xlsx", [ipc(flagged([big, big, LONG], [true, false, true]))]);
    expect(notes).toMatchObject({ shortened: 2, both: 1, cut: 1 });
    await drive({ format: "xlsx", batches: [], all: [{ name: "R1", batches: [ipc(flagged([big, big], [true, false]))] }] });
    expect(notes).toMatchObject({ shortened: 1, both: 1, cut: 1 });
    // The text formats have no such limit.
    posted.length = 0;
    expect(text(await run("csv", [ipc(flagged([big]))]))).toContain(`,0x${"AB".repeat(20_000)}\r\n`);
    expect(notes).toMatchObject({ shortened: 0, cut: 0 });
  });
});
