// The hold-out set: which words are asked, and what counts as offered.
// @vitest-environment jsdom
import { describe, expect, it } from "vitest";
import path from "node:path";
import { readCorpus } from "../corpus";
import { holdoutSpots, offers, planHoldout, readHoldout, scoreHoldout } from "../holdout";
import type { ListRow } from "../../../../src/editor/completion/list";

const dir = path.resolve(__dirname, "..");
const { engines } = readCorpus(dir);
const row = (kind: ListRow["kind"], label: string, insertText = label): ListRow => ({ kind, label, insertText, usageKey: label });

describe("the hold-out set", () => {
  it("has statements for every engine beside the common ones, none of them in the corpus", () => {
    for (const e of engines) {
      const all = readHoldout(dir, e.file);
      expect(all.filter((s) => !s.id.startsWith("common#")).length, e.file).toBeGreaterThanOrEqual(5);
      const corpus = new Set(e.queries.map((q) => q.sql.replace(/;$/, "").trim()));
      expect(all.filter((s) => corpus.has(s.sql.replace(/;$/, "").trim())), e.file).toEqual([]);
    }
  });

  it("types every word at the end, then inside the finished statement, a routine's body too", () => {
    const spots = (sql: string) => holdoutSpots([{ id: "x#1", sql }], "pg").map((s) => `${s.id} ${s.word}${s.tail ? "…" : ""}`);
    expect(spots("SELECT \"Id\", 'a b' FROM orders")).toEqual(["x#1:1 SELECT", "x#1:1e SELECT…", "x#1:2 FROM", "x#1:2e FROM…", "x#1:3 orders"]);
    expect(spots("DO $$ BEGIN NULL; END $$")).toEqual(["x#1:1 DO", "x#1:1e DO…", "x#1:2 BEGIN", "x#1:2e BEGIN…", "x#1:3 NULL", "x#1:3e NULL…", "x#1:4 END", "x#1:4e END…"]);
  });

  it("counts a row that is the word or begins with it, whatever its place", () => {
    expect(offers(row("keyword", "GROUP BY"), "GROUP")).toBe(true);
    expect(offers(row("keyword", "ORDER BY"), "BY")).toBe(false);
    expect(offers(row("column", "o.status"), "status")).toBe(true);
    expect(offers(row("column", "order", '"order"'), "ORDER")).toBe(true);
    expect(offers(row("func", "COUNT", "COUNT($0)"), "count")).toBe(true);
    expect(offers(row("snippet", "VALUES (…)", "VALUES (${1})"), "VALUES")).toBe(true);
    expect(offers(row("column", "status_id"), "status")).toBe(false);
  });

  it("finds a word no list has, and none that one has", () => {
    const pg = engines.find((e) => e.file === "pg")!;
    const statements = [{ id: "x#1", sql: "SELECT status FROBNICATE FROM orders" }];
    const p = planHoldout(pg, statements);
    const s = scoreHoldout(pg, statements, p.from, { items: [], answers: p.requests.map((r) => [{ length: r.from, items: [] }]), ms: [] }, []);
    expect(Object.keys(s.missing)).toEqual(["x#1:2", "x#1:3", "x#1:3e"]); // status before its FROM; the unknown word
    expect(s.where["x#1:3"]).toBe("SELECT status |FROBNICATE");
    expect(() => scoreHoldout(pg, statements, p.from.slice(1), { items: [], answers: [], ms: [] }, [])).toThrow(/not the plan's/);
  });
});
