// Names one typo away (completion Phase 2 slice 2): the matcher, its search over sorted names, and when a list uses it.
import { describe, expect, it } from "vitest";
import type { CompletionItem, Dialect, Engine, SchemaSnapshot, SnapObject } from "../../../ipc/contract";
import { DIALECT_LIST } from "../../../engines";
import { complete } from "../complete";
import { tokenize } from "../lexer";
import { mergeTiers, wordRange } from "../list";
import { humpMatch } from "../rank";
import { buildSchemaIndex } from "../schemaIndex";
import { recognise, startsWord } from "../recognise";
import { oneTypo, typoNames } from "../typo";

describe("oneTypo", () => {
  it("one letter left out, added, wrong or swapped, in a name or its start", () => {
    for (const w of ["custmers", "cuustomers", "custimers", "cutsomers", "custmer", "ustomers", "xustomers", "ucstomers", "customres", "custq"]) expect(oneTypo(w, "customers"), w).toBe(true);
    for (const w of ["customers", "custom", "cstmers", "custrebms", "orders", "cus", "customersss", "customerxy"]) expect(oneTypo(w, "customers"), w).toBe(false);
    expect([oneTypo("statusx", "status"), oneTypo("statusxy", "status"), oneTypo("abc", "abd"), oneTypo("abcd", "abd")]).toEqual([true, false, false, true]);
  });

  it("the search finds what comparing every name finds", () => {
    let seed = 11;
    const rnd = (n: number) => (seed = (seed * 1103515245 + 12345) & 0x7fffffff) % n;
    const letters = "abco_é中";
    const word = () => Array.from({ length: 2 + rnd(7) }, () => letters[rnd(letters.length)]).join("");
    const names = [...new Set(Array.from({ length: 3000 }, word))].sort();
    for (let r = 0; r < 400; r++) {
      const w = r % 2 ? word() : names[rnd(names.length)].slice(0, 5) + letters[rnd(letters.length)];
      const all = names.filter((n) => oneTypo(w, n));
      expect(typoNames({ length: names.length, at: (i) => names[i] }, w, 1e9).map((i) => names[i]).sort(), w).toEqual(all);
    }
    expect(typoNames({ length: names.length, at: (i) => names[i] }, "aboc", 3).length).toBeLessThanOrEqual(3);
  });

  it("ends on a name with the last code unit there is (names come from the server)", () => {
    const names = ["abc\uffff", "abc\uffffd", "abd", "\uffff", "\uffffbcd", "\uffff\uffff\uffff\uffff"].sort();
    const at = (i: number) => names[i];
    for (const w of ["abcd", "abc\uffff", "\uffffbcde", "\uffff\uffff\uffff\uffff", "xbcd"]) expect(typoNames({ length: names.length, at }, w, 10).map(at).sort()).toEqual(names.filter((n) => oneTypo(w, n)));
  });

  it("initials of a snake_case name match as they are", () => {
    for (const [w, n] of [["cid", "customer_id"], ["ol", "order_lines"], ["ola", "order_line_audit"], ["cuid", "customer_id"]]) expect(humpMatch(w, n), w).toBe(true);
  });
});

const ENGINES: [string, Dialect, Engine, string][] = [["SQL Server", "tsql", "mssql", "dbo"], ["PostgreSQL", "pg", "pg", "public"], ["MySQL", "mySql", "mySql", "lab"], ["Oracle", "oracle", "oracle", "APP"], ["SQLite", "sqlite", "sqlite", "main"],
  ["DuckDB", "duckDb", "duckDb", "main"], ["ClickHouse", "clickHouse", "clickHouse", "lab"], ["CockroachDB", "cockroachDb", "cockroachDb", "public"], ["TiDB", "mySql", "tiDb", "lab"]];

for (const [name, dialect, engine, schemaName] of ENGINES) {
  const N = (s: string) => (dialect === "oracle" ? s.toUpperCase() : s);
  const table = (id: number, n: string, ...cols: string[]): SnapObject => ({ id, schema: schemaName, name: N(n), kind: "table", columns: cols.map((c, i) => ({ name: N(c), type: "int", nullable: true, identity: false, computed: false, pk: i === 0, ordinal: i + 1 })) });
  const schemaOf = (extra: SnapObject[] = []) => buildSchemaIndex({ profileId: "p", database: "lab", status: "fresh", fks: [], objects: [table(1, "patients", "patient_id", "surname", "weight"), table(2, "wards", "ward_id", "floor"), ...extra] } satisfies SchemaSnapshot, dialect, ["lab"], dialect === "oracle" ? "APP" : null);
  const small = schemaOf();
  const large = schemaOf(Array.from({ length: 3000 }, (_, i) => table(100 + i, `archive_${i}`, "id")));
  const run = (marked: string, schema = small) => { const at = marked.indexOf("|"); return complete({ text: marked.slice(0, at) + marked.slice(at + 1), offset: at, dialect, engine, schema }); };
  const labels = (marked: string, schema = small) => run(marked, schema).items.map((i) => i.label.toLowerCase());

  describe(`${name}: a word with a typo`, () => {
    it("finds the table, the column and the keyword", () => {
      for (const schema of [small, large]) {
        expect(labels("SELECT * FROM patinets|", schema)[0]).toBe("patients");
        expect(labels("SELECT * FROM warsd|", schema)[0]).toBe("wards");
        expect(labels("SELECT p.surnme| FROM patients p", schema)[0]).toBe("surname");
        expect(labels("SELECT * FROM patients p WHERE wieght|", schema)[0]).toBe("p.weight");
      }
      expect(run("SELECT * FROM patinets|").typos).toBe(true);
    });

    it("only where nothing matches as it is written, and not in a short word", () => {
      const ward = run("SELECT * FROM ward|");
      expect([ward.typos, ward.items[0].label.toLowerCase()]).toEqual([undefined, "wards"]);
      expect(labels("SELECT * FROM pax|")).toEqual([]);
      expect(labels("SELECT * FROM qqqqqq|")).toEqual([]);
      // Where a new name is typed there is nothing to correct it to.
      expect(labels("SELECT p.surname AS wieght| FROM patients p")).toEqual([]);
    });

    it("is not looked for in a word the language has, nor in the start of one", () => {
      // Each is right as it stands, wherever a list does not offer it.
      for (const w of ["ILIKE", "RLIKE", "INNER", "DESC", "INTO", "NULLS", "CAST", "DISTINCT", "DIST", "INNE", "COALE", "BETW", "PARTI"]) expect(run(`SELECT * FROM patients p WHERE ${w}|`).typos, w).toBeUndefined();
      expect(run("SELECT COUNT(DISTINCT cust|").items.filter((i) => i.kind === "func")).toEqual([]);
    });

    it("knows every word the product does: the highlighter's and the sidecar's built-ins", () => {
      const own: Record<string, string[]> = { tsql: ["GREATEST", "LEAST", "LAST_VALUE", "FIRST_VALUE", "SQUARE"], pg: ["quote_literal", "corr", "age"], mySql: ["GREATEST", "LAST_DAY", "NTH_VALUE"], oracle: ["GREATEST", "LAST_DAY", "NEXT_DAY"], sqlite: ["last_value", "unlikely"], duckDb: ["list_sort", "levenshtein"], clickHouse: ["greatest", "least", "empty", "last_value"], cockroachDb: ["quote_literal"] };
      for (const w of own[dialect]) for (let n = Math.min(4, w.length); n <= w.length; n++) expect(startsWord(w.slice(0, n), dialect), w.slice(0, n)).toBe(true);
      for (const w of ["custmer", "patinets", "oredr"]) expect(startsWord(w, dialect), w).toBe(false);
    });

    it("is not looked for where the word may be right: before the list's FROM, or written elsewhere in the statement", () => {
      for (const sql of ["SELECT surnme|", "SELECT surname, wieght|", "SELECT (SELECT surnme| ", "SELECT 1 FROM wards w WHERE w.ward_id IN (SELECT surnme|"]) expect(run(sql).typos, sql).toBeUndefined();
      expect(run("SELECT wieght| FROM patients").typos).toBe(true);
      expect(run("SELECT p.floor_no AS wieghtx FROM patients p ORDER BY p.surname, wieght|").typos).toBeUndefined();
    });

    it("is corrected to a name of the schema or the statement; to a keyword or a built-in only letter for letter", () => {
      expect(labels("WITH recent AS (SELECT 1 AS x) SELECT * FROM recnet|")[0]).toBe("recent");
      expect(run("SELECT * FROM patients p WEHRE|").items).toEqual([]); // five letters
      expect(run("SELECT coalsce| FROM patients").items.filter((i) => i.kind === "func")).toEqual([]); // one letter short
      expect(labels("SELECT coalecse| FROM patients")[0]).toBe("coalesce");
    });

    it("gives way to what tier 2 knows by the word itself, and takes its near names when nobody does", () => {
      const merged = (marked: string, tier2: string[]) => {
        const at = marked.indexOf("|"), text = marked.slice(0, at) + marked.slice(at + 1), result = run(marked);
        const { rows, listed } = mergeTiers({ text, offset: at, result, range: wordRange(text, at, dialect, result.context), schema: small, keywordText: (l) => l,
          tier2: tier2.map((label): CompletionItem => ({ label, kind: "table", isSnippet: false })) });
        return { listed, names: [...rows.values()].filter((r) => r.sortText![1] !== undefined).sort((a, b) => (a.sortText! < b.sortText! ? -1 : 1)).map((r) => r.label.toLowerCase()) };
      };
      expect(merged("SELECT * FROM patinets|", ["patinets_2025"]).names).toEqual(["patinets_2025"]);
      expect(merged("SELECT * FROM zebars|", ["zebras", "wards"])).toMatchObject({ listed: true });
      expect(merged("SELECT * FROM zebars|", ["zebras", "wards"]).names[0]).toBe("zebras");
      // A right name of tier 1's is never joined by tier 2's guesses.
      expect(merged("SELECT * FROM ward|", ["bard_x"]).names[0]).toBe("wards");
    });
  });
}

// Phase D8: the word lists above join every engine's reserved words, and CQL's are ordinary names in SQL.
describe("CQL's own words", () => {
  const sql = DIALECT_LIST.filter((d) => d !== "cql");
  it("are words of the language in CQL only", () => {
    expect(startsWord("COLUMNFAM", "cql")).toBe(true);
    for (const d of sql) expect(startsWord("COLUMNFAM", d), d).toBe(false);
  });
  it("still name a table or a column in SQL", () => {
    for (const d of sql) {
      const tokens = tokenize("SELECT entries FROM token WHERE batch = 1", d);
      expect(recognise(tokens, 0, tokens.length - 1, d), d).toMatchObject({ state: "after" });
    }
  });
});
