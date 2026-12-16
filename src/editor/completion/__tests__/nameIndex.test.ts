import { describe, expect, it } from "vitest";
import type { Dialect, ObjectKind, SchemaSnapshot, SnapObject } from "../../../ipc/contract";
import { complete } from "../complete";
import { bestNames, NAME_INDEX_MIN, type NameSlot } from "../nameIndex";
import { humpMatch, humpStarts, MATCH_NONE, matchRank } from "../rank";
import { buildSchemaIndex, reachedUnqualified, sameSchema } from "../schemaIndex";
import type { SchemaIndex } from "../types";

/** A fixed-seed generator (mulberry32). */
function randomOf(seed: number) {
  let a = seed;
  const next = () => {
    a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  return { int: (n: number) => Math.floor(next() * n), of: <T,>(xs: readonly T[]) => xs[Math.floor(next() * xs.length)] };
}

const WORDS = ["Customer", "order", "Line", "HTTP", "log", "v2", "Sales", "tmp", "Ärger", "x", "Detail", "sales", "2024"];
const SEPARATORS = ["", "", "_", ".", " ", "$"];
const KINDS: ObjectKind[] = ["table", "table", "table", "view", "synonym", "tvf", "proc", "func", "type"];
const SCHEMAS = ["dbo", "public", "Sales", "sales_2", "main", "cu", "a.b"];

function randomSchema(seed: number, n: number): SchemaSnapshot {
  const r = randomOf(seed);
  const objects: SnapObject[] = Array.from({ length: n }, (_, i) => ({
    id: i + 1, schema: r.of(SCHEMAS), kind: r.of(KINDS), name: Array.from({ length: 1 + r.int(4) }, () => r.of(WORDS) + r.of(SEPARATORS)).join("") + (r.int(3) ? "" : String(r.int(40))),
  }));
  return { profileId: "p", database: "db", status: "fresh", objects, fks: [], searchPath: ["public", "cu"] };
}

const PREFIXES = ["", "c", "C", "cu", "cus", "sales", "sales_2.", "s", "ol", "cOL", "ord", "er", "line", "tmpx", "hl", "a.", "zz", "2", "v", "är", "Ä", "$", "_l", "l_d", "dbo.c", "http", "hTTPl", "x"];

describe("the best names of a slot", () => {
  it("are the ones ranking every object gives, whatever the word, the schema typed and the usage", () => {
    for (const [seed, dialect] of [[1, "pg"], [2, "tsql"], [3, "oracle"], [4, "mySql"]] as [number, Dialect][]) {
      const r = randomOf(seed);
      const idx = buildSchemaIndex(randomSchema(seed, 1_500), dialect, ["db"]);
      const group = (o: SnapObject) => (o.kind === "table" || o.kind === "view" ? 2 : 3);
      const label = (o: SnapObject, schema?: string) => (schema !== undefined || reachedUnqualified(idx, o) ? o.name : `${o.schema}.${o.name}`);
      const usage = new Map(Array.from({ length: 60 }, () => {
        const o = r.of(idx.objects);
        return [(r.int(2) ? o.name : `${o.schema}.${o.name}`).toLowerCase(), 1 + r.int(50)] as const;
      }));
      for (const schema of [undefined, "Sales", "a.b", "nowhere"])
        for (const prefix of PREFIXES)
          for (const limit of [1, 40, 5_000]) {
            const used = r.int(2) ? usage : undefined;
            const slot: NameSlot = { id: "from", kinds: new Set<ObjectKind>(["table", "view", "tvf", "synonym"]), schema, unqualified: (o) => reachedUnqualified(idx, o), group };
            const got = bestNames(idx, slot, prefix, used, limit);
            // Every object, as complete.ts ranks a small schema's.
            const all = idx.objects.filter((o) => slot.kinds.has(o.kind) && (schema === undefined || sameSchema(idx, o.schema, schema))).flatMap((o, at) => {
              const ranks = [matchRank(prefix, o.name), ...(label(o, schema) === o.name ? [] : [matchRank(prefix, `${o.schema}.${o.name}`)])].filter((m) => m !== MATCH_NONE);
              if (!ranks.length) return [];
              const uses = [o.name, `${o.schema}.${o.name}`].map((k) => used?.get(k.toLowerCase()) ?? 0);
              return [{ o, at, m: Math.min(...ranks), g: group(o), u: Math.max(...uses), rest: prefix ? Math.min(999, Math.max(0, o.name.length - prefix.length)) : 0, low: label(o, schema).toLowerCase() }];
            }).sort((a, b) => a.m - b.m || a.g - b.g || b.u - a.u || a.rest - b.rest || (a.low < b.low ? -1 : a.low > b.low ? 1 : a.at - b.at)).slice(0, limit);
            expect(got.map((h) => `${h.match} ${h.obj.id}`).join(), `${dialect}, schema ${schema}, word '${prefix}', ${limit} best, usage ${!!used}`).toBe(all.map((x) => `${x.m} ${x.o.id}`).join());
          }
    }
  }, 60_000);

  it("make a large schema's list the same as one built object by object", () => {
    const small = randomSchema(9, NAME_INDEX_MIN - 200);
    const usage = new Map(small.objects.slice(0, 40).map((o, i) => [`${o.schema}.${o.name}`.toLowerCase(), i + 1]));
    for (const dialect of ["pg", "tsql", "oracle", "sqlite", "clickHouse", "duckDb", "mySql", "cockroachDb"] as Dialect[]) {
      // The same objects, and enough of a kind no list shows to be over the limit.
      const filler: SnapObject[] = Array.from({ length: 400 }, (_, i) => ({ id: 100_000 + i, schema: "zz", name: `seq${i}`, kind: "packageBody" as ObjectKind }));
      const one = buildSchemaIndex(small, dialect, ["db"]), many = buildSchemaIndex({ ...small, objects: [...small.objects, ...filler] }, dialect, ["db"]);
      many.schemas = one.schemas;
      const rows = (idx: SchemaIndex, text: string) => complete({ text, offset: text.length, dialect, schema: idx, usage }).items.map((i) => [i.label, i.kind, i.sortText, i.insertText, i.detail].join("|")).join("\n");
      for (const start of ["SELECT * FROM ", "SELECT * FROM Sales.", "SELECT * FROM t JOIN ", "EXEC ", "UPDATE ", "SELECT Sales.", "DROP VIEW ", "SELECT * FROM \"", "INSERT INTO "])
        for (const word of ["", "c", "cu", "sal", "ol", "er", "x"]) expect(rows(many, start + word), `${dialect}: ${start}${word}`).toBe(rows(one, start + word));
    }
  }, 60_000);
});

describe("humpMatch", () => {
  /** The definition: each character continues the hump or starts a later one (or is a later separator typed as it is). */
  function reference(prefix: string, cand: string): boolean {
    const low = (s: string) => s.replace(/[A-Z]/g, (c) => c.toLowerCase());
    const p = low(prefix), c = low(cand), humps = new Set(humpStarts(cand));
    const alnum = (x: string) => /[A-Za-z0-9]/.test(x) || x.charCodeAt(0) > 127;
    const go = (pi: number, ci: number): boolean => {
      if (pi === p.length) return true;
      if (ci >= c.length) return false;
      if (c[ci] === p[pi] && go(pi + 1, ci + 1)) return true;
      for (let h = ci + 1; h < c.length; h++) if (((humps.has(h) && c[h] === p[pi]) || (!alnum(p[pi]) && cand[h] === p[pi])) && go(pi + 1, h + 1)) return true;
      return false;
    };
    return p === "" || (p.length <= c.length && p[0] === c[0] && go(1, 1));
  }

  it("finds what its definition says, on random words", () => {
    const r = randomOf(5);
    const chars = "aAbBcC1_ .x";
    const word = (n: number) => Array.from({ length: n }, () => chars[r.int(chars.length)]).join("");
    let hits = 0;
    for (let i = 0; i < 20_000; i++) {
      const cand = word(1 + r.int(12)), prefix = r.int(2) ? word(r.int(5)) : [...cand].filter((_, k) => k === 0 || r.int(3) === 0).join("");
      const want = reference(prefix, cand);
      if (want) hits++;
      expect(humpMatch(prefix, cand), `'${prefix}' in '${cand}'`).toBe(want);
    }
    expect(hits).toBeGreaterThan(2_000);
  });
});
