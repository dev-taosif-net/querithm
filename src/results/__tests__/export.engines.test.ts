// Export per Phase D engine: each provider's typical result shapes (fixtures.ts, as the sidecar's encoder sends them)
// through the export worker in every format it writes — CSV, TSV, JSON and Excel. Exact values (big integers, wide
// decimals, DuckDB's literal text) must leave exactly as the grid shows them.
import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { Float32, Table, tableToIPC, type RecordBatch } from "apache-arrow";
import { cassandraShapes, clickHouseShapes, duckDbShapes, makeBatch, mySqlShapes, oracleShapes, postgresShapes, sqlServerShapes, sqliteShapes } from "./fixtures";
import type { Engine } from "../../ipc/contract";
import { unzip } from "./zip";

type Handler = (e: { data: unknown }) => Promise<void>;
const posted: unknown[] = [];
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
        const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
        let off = 0;
        for (const p of parts) (out.set(p, off), (off += p.length));
        posted.push(out);
      } else posted.push(m);
      return;
    }
  }
}

const ipc = (b: RecordBatch) => {
  const bytes = tableToIPC(new Table([b]), "stream");
  return bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer;
};
async function run(format: string, b: RecordBatch, columns?: number[]) {
  posted.length = 0;
  await drive({ format, batches: [ipc(b)], sheetName: "Result", ...(columns ? { columns } : {}) });
  return posted[0] as Uint8Array;
}
const text = async (format: string, b: RecordBatch) => new TextDecoder().decode(await run(format, b));
const json = async (b: RecordBatch) => JSON.parse(await text("json", b)) as Record<string, unknown>[];
const sheet = async (b: RecordBatch) => unzip(await run("xlsx", b)).get("xl/worksheets/sheet1.xml")!;
const inline = (ref: string, v: string) => `<c r="${ref}" t="inlineStr"><is><t xml:space="preserve">${v}</t></is></c>`;

describe("SQLite (every column dynamically typed)", () => {
  it("csv and tsv write each cell's text, never the hidden class and flag siblings", async () => {
    expect(await text("csv", sqliteShapes())).toBe(
      'id,name,price,note,data\r\n1,apple,3,7,00ff\r\n2,"say ""hi"", ok",2.5,n/a,\r\n3,,0.30000000000000004,9223372036854775807,\r\n',
    );
    expect((await text("tsv", sqliteShapes())).split("\r\n")[1]).toBe("1\tapple\t3\t7\t00ff");
  });

  it("json: integers and reals by their class, exactly; big integers, text and blobs as strings", async () => {
    expect(await json(sqliteShapes())).toEqual([
      { id: 1, name: "apple", price: 3, note: 7, data: "00ff" },
      { id: 2, name: 'say "hi", ok', price: 2.5, note: "n/a", data: null },
      { id: 3, name: null, price: 0.30000000000000004, note: "9223372036854775807", data: "" },
    ]);
  });

  it("xlsx: integer and real cells are numbers by their class; text, blobs and numbers Excel cannot hold stay text", async () => {
    const s = await sheet(sqliteShapes());
    expect(s).toContain('<c r="A2"><v>1</v></c>');
    expect(s).toContain('<c r="C3"><v>2.5</v></c>');
    expect(s).toContain('<c r="D2"><v>7</v></c>');
    expect(s).toContain(inline("D3", "n/a")); // a text cell in the same column stays text
    expect(s).toContain(inline("D4", "9223372036854775807")); // beyond 15 digits: exact text
    expect(s).toContain(inline("C4", "0.30000000000000004"));
    expect(s).toContain(inline("E2", "00ff")); // a blob, never a number
    expect(s).toContain(inline("B2", "apple"));
    expect(s).not.toContain("__class");
  });
});

describe("MySQL / MariaDB", () => {
  it("csv: signed TINYINT, exact decimals, the server's date text (zero date kept), JSON quoted, BIT and unsigned BIGINT", async () => {
    expect((await text("csv", mySqlShapes())).split("\r\n")).toEqual([
      "id,tiny,amount,wide,dt,ts,doc,flags,big",
      '1,-128,12.34,12345678901234567890123456789012.123,2026-10-31 12:34:56,2026-10-31 12:34:56.5,"{""a"": [1, 2], ""b"": ""x,y""}",5,18446744073709551615',
      "2,0,-9.95,0.000,0000-00-00 00:00:00,,null,0,0",
      "3,127,,,2026-11-01 00:00:00,1970-01-01 00:00:01,,255,",
      "",
    ]);
  });

  it("json: whole numbers as numbers; decimals, JSON documents, BIT and unsigned BIGINT as exact strings", async () => {
    const [first, second] = await json(mySqlShapes());
    expect(first).toEqual({
      id: 1, tiny: -128, amount: "12.34", wide: "12345678901234567890123456789012.123", dt: "2026-10-31 12:34:56", ts: "2026-10-31 12:34:56.5",
      doc: '{"a": [1, 2], "b": "x,y"}', flags: "5", big: "18446744073709551615",
    });
    expect(second).toMatchObject({ tiny: 0, amount: "-9.95", dt: "0000-00-00 00:00:00", doc: "null", ts: null });
  });

  it("xlsx: integers and DECIMAL(10,2) are numbers; wide decimals, dates sent as text and unsigned BIGINT stay text", async () => {
    const s = await sheet(mySqlShapes());
    expect(s).toContain('<c r="B2"><v>-128</v></c>');
    expect(s).toContain('<c r="C2"><v>12.34</v></c>');
    expect(s).toContain(inline("D2", "12345678901234567890123456789012.123"));
    expect(s).toContain(inline("E3", "0000-00-00 00:00:00"));
    expect(s).toContain(inline("G2", "{&quot;a&quot;: [1, 2], &quot;b&quot;: &quot;x,y&quot;}"));
    expect(s).toContain(inline("I2", "18446744073709551615"));
  });
});

describe("DuckDB", () => {
  it("csv: exact decimals and HUGEINT, intervals, nested literals (quoted where they hold a comma), timestamps, blobs", async () => {
    expect((await text("csv", duckDbShapes())).split("\r\n")).toEqual([
      "id,d,d38,h,iv,l,st,mp,ts,tz,bl,b",
      `1,1.50,12345678901234567890.123456789012345678,170141183460469231731687303715884105727,1 year 2 months 3 days 04:05:06.789,"[1, NULL, 3]","{'a': 1, 'b': 'x'}",{'k'=1},2026-10-31 10:20:30,2026-10-31 04:20:30.123456 +00:00,0xAABB,1`,
      `2,-0.25,0.000000000000000000,-1,00:00:00,[],"{'a': NULL, 'b': NULL}",{},2026-11-01 10:20:30.123456,,,0`,
      "3,,,,,,,,,1970-01-01 00:00:00 +00:00,0x,",
      "",
    ]);
  });

  it("json: decimals keep their digits (trailing zeros too) as strings; nested values are DuckDB's text, not JSON", async () => {
    const [first] = await json(duckDbShapes());
    expect(first).toEqual({
      id: 1, d: "1.50", d38: "12345678901234567890.123456789012345678", h: "170141183460469231731687303715884105727", iv: "1 year 2 months 3 days 04:05:06.789",
      l: "[1, NULL, 3]", st: "{'a': 1, 'b': 'x'}", mp: "{'k'=1}", ts: "2026-10-31 10:20:30", tz: "2026-10-31 04:20:30.123456 +00:00", bl: "0xAABB", b: "1",
    });
  });

  it("xlsx: TIMESTAMP is an Excel date, BOOLEAN a boolean; decimals a number Excel holds; wider decimals, HUGEINT, nested text and instants stay text", async () => {
    const s = await sheet(duckDbShapes());
    expect(s).toMatch(/<c r="I2" s="2"><v>46326\.43090277\d*<\/v><\/c>/); // 2026-10-31 10:20:30
    expect(s).toContain('<c r="L2" t="b"><v>1</v></c>');
    // M11: DECIMAL travels as exact numeric text; within Excel's 15 digits it is a number, beyond it stays text.
    expect(s).toContain('<c r="B2"><v>1.50</v></c>');
    expect(s).toContain(inline("C2", "12345678901234567890.123456789012345678"));
    expect(s).toContain(inline("D2", "170141183460469231731687303715884105727"));
    expect(s).toContain(inline("F2", "[1, NULL, 3]"));
    expect(s).toContain(inline("G2", "{'a': 1, 'b': 'x'}"));
    expect(s).toContain(inline("J2", "2026-10-31 04:20:30.123456 +00:00"));
    expect(s).toContain(inline("K2", "0xAABB"));
  });
});

describe("Oracle (D4 S12)", () => {
  it("csv: exact NUMBER(p,s), NUMBER(38) and unconstrained NUMBER, BINARY_DOUBLE NaN / -Infinity, a BC DATE, zone, TIMESTAMP(9) and INTERVAL text", async () => {
    expect((await text("csv", oracleShapes())).split("\r\n")).toEqual([
      "ID,AMT,BIG,N,BD,D,TZ,TS9,IDS,R,B,C3",
      "1,1.250,99999999999999999999999999999999999999,0.3333333333333333333333333333333333333333,1.5,2024-02-29 13:14:15,2024-07-01 02:30:00.500000 America/New_York,2024-01-02 03:04:05.123456789,+01 02:03:04.123456,0xABCD,1,a  ",
      "2,-0.005,0,-12.5,NaN,-3999-03-04 05:06:07,2024-07-01 02:30:00.000000 +05:30,,-00 00:00:01.000000,,0,",
      "3,,,,-Infinity,,,1970-01-01 00:00:00.000000000,,0x01,,abc",
      "",
    ]);
    expect((await text("tsv", oracleShapes())).split("\r\n")[2].split("\t").slice(4, 6)).toEqual(["NaN", "-3999-03-04 05:06:07"]);
  });

  it("json stays valid: NaN and infinities as strings, decimals with their scale as exact strings, whole NUMBER(10) as numbers", async () => {
    const [first, second, third] = await json(oracleShapes());
    expect(first).toEqual({
      ID: 1, AMT: "1.250", BIG: "99999999999999999999999999999999999999", N: "0.3333333333333333333333333333333333333333", BD: "1.5", D: "2024-02-29 13:14:15",
      TZ: "2024-07-01 02:30:00.500000 America/New_York", TS9: "2024-01-02 03:04:05.123456789", IDS: "+01 02:03:04.123456", R: "0xABCD", B: "1", C3: "a  ",
    });
    expect(second).toMatchObject({ BD: "NaN", D: "-3999-03-04 05:06:07", TZ: "2024-07-01 02:30:00.000000 +05:30", C3: null });
    expect(third).toMatchObject({ BD: "-Infinity", AMT: null });
  });

  it("xlsx: numbers Excel holds are numbers, a DATE an Excel date; 38 digits, NaN, -Infinity, the BC date and zone text stay text", async () => {
    const s = await sheet(oracleShapes());
    expect(s).toContain('<c r="B2"><v>1.250</v></c>');
    expect(s).toContain('<c r="E2"><v>1.5</v></c>');
    expect(s).toMatch(/<c r="F2" s="2"><v>45351\.5515625<\/v><\/c>/); // 2024-02-29 13:14:15
    expect(s).toContain('<c r="K2" t="b"><v>1</v></c>');
    expect(s).toContain(inline("C2", "99999999999999999999999999999999999999"));
    expect(s).toContain(inline("D2", "0.3333333333333333333333333333333333333333"));
    expect(s).toContain(inline("E3", "NaN"));
    expect(s).toContain(inline("E4", "-Infinity"));
    expect(s).toContain(inline("F3", "-3999-03-04 05:06:07")); // before Excel's calendar
    expect(s).toContain(inline("G2", "2024-07-01 02:30:00.500000 America/New_York"));
    expect(s).toContain(inline("I2", "+01 02:03:04.123456"));
    expect(s).toContain(inline("L2", "a  "));
  });
});

describe("Float32 (REAL / FLOAT4 on every engine, L12)", () => {
  const reals = () => makeBatch([{ name: "r", type: new Float32(), values: [0.1, 2.5, null], meta: { "q:typeName": "real", "q:ordinal": "0" } }]);
  it("csv, json and xlsx write the shortest decimal that reads back as the same float, as the grid shows it", async () => {
    expect(await text("csv", reals())).toBe("r\r\n0.1\r\n2.5\r\n\r\n");
    expect(await json(reals())).toEqual([{ r: "0.1" }, { r: "2.5" }, { r: null }]);
    expect(await sheet(reals())).toContain('<c r="A2"><v>0.1</v></c>');
  });
});

/**
 * Export only the selected columns (2026-12-22), on every engine: the worker picks grid columns from its own column list,
 * so a picked column still reads its hidden siblings — a cut LOB's __truncated flag, SQL Server's and ClickHouse's
 * __offset minutes, SQLite's and ClickHouse's __class. Each picked column must leave exactly as in the full export, in
 * the order picked. CockroachDB and TiDB are encoded by the PostgreSQL and MySQL providers, so they run those shapes.
 */
describe("only the selected columns, per engine", () => {
  const cases: { engine: Engine; shapes: () => RecordBatch; columns: number[]; names: string[] }[] = [
    { engine: "mssql", shapes: sqlServerShapes, columns: [3, 1, 6], names: ["at", "body", "g"] },
    { engine: "pg", shapes: postgresShapes, columns: [7, 1, 4, 2], names: ["raw", "body", "at", "n"] },
    { engine: "cockroachDb", shapes: postgresShapes, columns: [1, 5], names: ["body", "doc"] },
    { engine: "mySql", shapes: mySqlShapes, columns: [8, 2, 4], names: ["big", "amount", "dt"] },
    { engine: "tiDb", shapes: mySqlShapes, columns: [6, 3], names: ["doc", "wide"] },
    { engine: "oracle", shapes: oracleShapes, columns: [6, 4, 5], names: ["TZ", "BD", "D"] },
    { engine: "sqlite", shapes: sqliteShapes, columns: [3, 2, 4], names: ["note", "price", "data"] },
    { engine: "duckDb", shapes: duckDbShapes, columns: [9, 2, 11], names: ["tz", "d38", "b"] },
    { engine: "clickHouse", shapes: clickHouseShapes, columns: [2, 1, 0], names: ["at", "s", "id"] },
    { engine: "cassandra", shapes: cassandraShapes, columns: [5, 1, 3], names: ["tags", "at", "n"] },
  ];
  const letter = (i: number): string => (i >= 26 ? letter(Math.floor(i / 26) - 1) : "") + String.fromCharCode(65 + (i % 26));
  /** A sheet's cells by column letter and row: the attributes after the reference and the content. */
  const cells = (xml: string) => {
    const out = new Map<string, string>();
    for (const m of xml.matchAll(/<c r="([A-Z]+)(\d+)"([^>]*?)(?:\/>|>(.*?)<\/c>)/g)) out.set(`${m[1]}${m[2]}`, `${m[3]}|${m[4] ?? ""}`);
    return out;
  };

  it("covers every engine", async () => {
    const { EngineValues } = await import("../../ipc/contract");
    expect(cases.map((c) => c.engine).sort()).toEqual([...EngineValues].sort());
  });

  it.each(cases)("$engine: TSV and CSV hold the picked columns, each value as in the full export", async ({ shapes, columns, names }) => {
    const rows = (t: string) => t.split("\r\n").filter(Boolean).map((l) => l.split("\t"));
    const full = rows(await text("tsv", shapes()));
    const some = rows(new TextDecoder().decode(await run("tsv", shapes(), columns)));
    expect(some[0]).toEqual(names);
    expect(some).toEqual(full.map((r) => columns.map((c) => r[c])));
    const csv = new TextDecoder().decode(await run("csv", shapes(), columns));
    expect(csv.split("\r\n")[0]).toBe(names.join(","));
    expect(csv).not.toContain("__");
  });

  it.each(cases)("$engine: JSON holds the picked keys in that order, each value as in the full export", async ({ shapes, columns, names }) => {
    const full = await json(shapes());
    const some = JSON.parse(new TextDecoder().decode(await run("json", shapes(), columns))) as Record<string, unknown>[];
    expect(some.map((o) => Object.keys(o))).toEqual(full.map(() => names));
    expect(some).toEqual(full.map((o) => Object.fromEntries(names.map((n) => [n, o[n]]))));
  });

  it.each(cases)("$engine: Excel holds the picked columns, each cell (type, style, value) as in the full export", async ({ shapes, columns, names }) => {
    const full = cells(await sheet(shapes()));
    const some = cells(unzip(await run("xlsx", shapes(), columns)).get("xl/worksheets/sheet1.xml")!);
    const rowsN = shapes().numRows + 1;
    // As many cells as the picked columns hold in the full sheet (a NULL writes none), more than the header alone.
    const picked = new Set(columns.map(letter));
    expect(some.size).toBe([...full.keys()].filter((k) => picked.has(k.replace(/\d+$/, ""))).length);
    expect(some.size).toBeGreaterThan(names.length);
    expect([...some.keys()].every((k) => /^[A-Z]+\d+$/.test(k) && k.charCodeAt(0) - 65 < names.length)).toBe(true);
    for (let r = 1; r <= rowsN; r++) {
      columns.forEach((c, k) => expect([r, names[k], some.get(`${letter(k)}${r}`)]).toEqual([r, names[k], full.get(`${letter(c)}${r}`)]));
    }
  });

  it("the hidden siblings still apply to a picked column: SQL Server's offset, a cut LOB's text, SQLite's and ClickHouse's classes", async () => {
    // SQL Server DATETIMEOFFSET picked without its neighbours: shown in its own offset, as the grid shows it.
    const ms = new TextDecoder().decode(await run("csv", sqlServerShapes(), [3, 1])).split("\r\n");
    expect(ms.slice(0, 3)).toEqual(["at,body", '2026-10-31 09:50:30.123 +05:30,"a long text, cut"', "1969-12-31 16:00:00 -08:00,short"]);
    // SQLite: integers and reals by their class stay numbers in JSON; text and big integers stay strings.
    const lite = JSON.parse(new TextDecoder().decode(await run("json", sqliteShapes(), [3, 2]))) as Record<string, unknown>[];
    expect(lite).toEqual([{ note: 7, price: 3 }, { note: "n/a", price: 2.5 }, { note: "9223372036854775807", price: 0.30000000000000004 }]);
    // ClickHouse: the String column's blob cell stays hex text; the DateTime keeps its zone's offset.
    const ch = JSON.parse(new TextDecoder().decode(await run("json", clickHouseShapes(), [1, 2]))) as Record<string, unknown>[];
    expect(ch.map((o) => o.s)).toEqual(["plain, text", "ff00", null]);
    expect(ch[0].at).toBe("2026-10-31 10:20:30 +06:00");
  });
});
