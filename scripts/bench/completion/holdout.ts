// The hold-out set: statements written by a reviewer who had not seen the rules (holdout/<engine>.sql, common.sql on every
// engine; a blank line between two), typed one character at a time, and edited (the rest of the statement after the
// cursor). One question only: is the word being typed in the list at all? A word some list held before and holds no longer
// is a regression, named one by one against bench/completion-holdout.json; no total can hide it behind a gain. It is never
// used to choose or to measure a ranking: an item's place in the list is not looked at.
import { readFileSync } from "node:fs";
import path from "node:path";
import { tokenize, type Token } from "../../../src/editor/completion/lexer";
import type { Snippet } from "../../../src/ipc/contract";
import { DIALECTS } from "../../../src/engines";
import type { EngineCorpus } from "./corpus";
import { BENCH_ENGINES } from "./corpusFile";
import type { Tier2Answers, Tier2Request } from "./measure";
import { answerFor, ask, listAt, replayEngine, type Tier2Answer } from "./replay";
import type { ListRow } from "../../../src/editor/completion/list";

export interface HoldoutStatement { id: string; sql: string }

/** The common statements join, nest and rename tables: a dialect whose queries read one table has only its own file. */
export function readHoldout(dir: string, engine: string): HoldoutStatement[] {
  const { dialect } = BENCH_ENGINES.find((e) => e.file === engine)!;
  return (DIALECTS[dialect].singleTableQueries ? [engine] : ["common", engine]).flatMap((file) => readFileSync(path.join(dir, "holdout", `${file}.sql`), "utf8").replace(/\r\n/g, "\n").split("\n\n")
    .map((s) => s.trim()).filter(Boolean).map((sql, i) => ({ id: `${file}#${i + 1}`, sql })));
}

interface Spot { id: string; head: string; word: string; tail: string }

/** The words of a text: names, keywords and variables, also those of a `$$` body. Not a name in quotes: its list is the quote's. */
function wordsOf(sql: string, dialect: EngineCorpus["dialect"], base = 0): { start: number; end: number }[] {
  return tokenize(sql, dialect).flatMap((t: Token) => {
    if (t.kind === "ident" || t.kind === "keyword" || t.kind === "variable") return [{ start: base + t.start, end: base + t.end }];
    return t.kind === "string" && t.tag ? wordsOf(sql.slice(t.start + t.tag, t.end - t.tag), dialect, base + t.start + t.tag) : [];
  });
}

/** Every word as it is typed at the end (`pg#3:7`), then as it is edited inside the finished statement (`pg#3:7e`). */
export function holdoutSpots(statements: readonly HoldoutStatement[], dialect: EngineCorpus["dialect"]): Spot[] {
  return statements.flatMap(({ id, sql }) => wordsOf(sql, dialect).filter((w) => w.end - w.start > 1).flatMap((w, n) => {
    const spot = { id: `${id}:${n + 1}`, head: sql.slice(0, w.start), word: sql.slice(w.start, w.end) };
    const tail = sql.slice(w.end);
    return tail.trim() ? [{ ...spot, tail: "" }, { ...spot, id: `${spot.id}e`, tail }] : [{ ...spot, tail: "" }];
  }));
}

/** What tier 2 is asked: each word from the first length the product asks at (-1: never). */
export function planHoldout(e: EngineCorpus, statements: readonly HoldoutStatement[]): { from: number[]; requests: Tier2Request[] } {
  const engine = replayEngine(e);
  const from: number[] = [], requests: Tier2Request[] = [];
  for (const s of holdoutSpots(statements, e.dialect)) {
    let at = -1;
    for (let n = 0; n < s.word.length && at < 0; n++) if (ask(engine, { head: s.head, typed: s.word.slice(0, n), tail: s.tail }).tier2) at = n;
    from.push(at);
    if (at >= 0) requests.push({ doc: `holdout ${s.id}`, head: s.head, word: s.word, tail: s.tail, from: at });
  }
  return { from, requests };
}

const bare = (s: string): string => s.toUpperCase().replace(/["`[\]]/g, "");

/** The row is the word, or begins with it (`GROUP BY` for GROUP, `o.status` for status, `count($0)` for COUNT). */
export function offers(row: ListRow, word: string): boolean {
  const w = bare(word), label = bare(row.label), text = bare(row.insertText);
  const first = (s: string): string => { const end = s.search(/[\s(]/); return end < 0 ? s : s.slice(0, end); };
  if (first(label) === w || first(text) === w) return true;
  return row.kind !== "keyword" && row.kind !== "snippet" && (label.split(".").pop() === w || first(text).split(".").pop() === w);
}

export interface HoldoutScore {
  statements: number;
  words: number;
  /** Per word that some list lacks: at how many of its lengths (one letter to all but the last). */
  missing: Record<string, number>;
  /** Where each of them is, to print: `… FROM orders |WHERE`. */
  where: Record<string, string>;
}

export function scoreHoldout(e: EngineCorpus, statements: readonly HoldoutStatement[], from: readonly number[], answers: Tier2Answers, snippets: Snippet[]): HoldoutScore {
  const engine = replayEngine(e, snippets);
  const spots = holdoutSpots(statements, e.dialect);
  if (spots.length !== from.length || from.filter((f) => f >= 0).length !== answers.answers.length) throw new Error(`${e.file}: the hold-out's tier-2 answers are not the plan's`);
  const out: HoldoutScore = { statements: statements.length, words: spots.length, missing: {}, where: {} };
  let next = 0;
  spots.forEach((s, i) => {
    const given: Tier2Answer[] = from[i] < 0 ? [] : answers.answers[next++].map((a) => ({ length: a.length, items: a.items.map((n) => answers.items[n]) }));
    let missing = 0;
    for (let n = 1; n < s.word.length; n++) {
      const rows = listAt(engine, ask(engine, { head: s.head, typed: s.word.slice(0, n), tail: s.tail }), answerFor(given, s.word, n));
      if (!rows.some((r) => offers(r, s.word))) missing++;
    }
    if (missing === 0) return;
    out.missing[s.id] = missing;
    out.where[s.id] = `${s.head.slice(-50).replace(/\s+/g, " ")}|${s.word}`;
  });
  return out;
}
