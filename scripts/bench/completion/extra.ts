// Two questions beside the corpus' measures (§14 #43): what a list is worth to a user who has worked in the database
// (`43used*`: the earlier queries of the same file are what was accepted before), and whether one mistyped letter still
// finds the name (`43typo`).
import type { EngineCorpus } from "./corpus";
import type { Snippet } from "../../../src/ipc/contract";
import { Judge } from "./judge";
import { corpusSpots, type Tier2Answers } from "./measure";
import { answerFor, ask, listAt, replayEngine, type Tier2Answer } from "./replay";
import { namedLater, readStatement } from "./statement";

export interface ExtraScore {
  /** Positions of a name being typed with history: all, the right row first, in the first five; `start`: nothing typed yet. */
  used: { start: Shares; typed: Shares };
  /** The same positions without it, to see what history is worth. */
  unused: { start: Shares; typed: Shares };
  typo: Shares;
  /** The same for functions, apart: one is corrected only letter for letter and from six letters (typo.ts typoOfWord). */
  typoFunctions: Shares;
  /** Names a typo hid: `mssql:3 custmers (customers)`. */
  typoMissed: string[];
}
export interface Shares { positions: number; first: number; top5: number }
const shares = (): Shares => ({ positions: 0, first: 0, top5: 0 });

/** One use as src/editor/usage.ts counts it at once: ten points. */
const USE = 10;
/** Kinds whose rows are counted as uses: names of the schema and functions, not the user's own names or keywords. */
const NAMES = new Set(["table", "joinTarget", "column", "qualifiedColumn", "joinCondition", "function"]);
/** A typo in a shorter word is another word as often as not. */
const TYPO_MIN = 4;

/**
 * `word` with one letter left out, added, replaced or swapped with the next, never the first one (Monaco and every editor
 * take the first as meant): which and where follows from the word and its place, so every run asks the same.
 */
export function withTypo(word: string, seed: number): { text: string; at: number } {
  let h = 2166136261 ^ seed;
  for (let i = 0; i < word.length; i++) h = Math.imul(h ^ word.charCodeAt(i), 16777619) >>> 0;
  const at = 1 + (h % (word.length - 1));
  const c = word[at], next = word[at + 1];
  const other = String.fromCharCode(97 + ((c.toLowerCase().charCodeAt(0) - 97 + 7 + 26) % 26));
  switch ((h >>> 8) % 4) {
    case 0: return { text: word.slice(0, at) + word.slice(at + 1), at };
    case 1: return { text: word.slice(0, at) + other + word.slice(at), at };
    case 2: return { text: word.slice(0, at) + other + word.slice(at + 1), at };
    default: return next === undefined || next.toLowerCase() === c.toLowerCase() ? { text: word.slice(0, at) + other + word.slice(at + 1), at } : { text: word.slice(0, at) + next + c + word.slice(at + 2), at };
  }
}

export function scoreExtra(corpus: EngineCorpus, from: readonly number[], answers: Tier2Answers, snippets: Snippet[]): ExtraScore {
  const plain = replayEngine(corpus, snippets);
  const worked = { ...plain, usage: new Map<string, number>() };
  const out: ExtraScore = { used: { start: shares(), typed: shares() }, unused: { start: shares(), typed: shares() }, typo: shares(), typoFunctions: shares(), typoMissed: [] };
  let request = 0, spot = 0;
  for (const q of corpus.queries) {
    const st = readStatement(q.sql, corpus.dialect, corpus.schema);
    const judge = new Judge(st, corpus.schema);
    /** What this query's rows count as once it is written. */
    const accepted: string[] = [];
    for (const s of corpusSpots(st)) {
      const w = s.word;
      const given: Tier2Answer[] = from[spot++] < 0 ? [] : (answers.answers[request++] ?? []).map((a) => ({ length: a.length, items: a.items.map((i) => answers.items[i]) }));
      if (s.mode !== "typing" || !NAMES.has(w.kind) || namedLater(st, w)) continue;
      let key: string | undefined;
      for (const [engine, into] of [[plain, out.unused], [worked, out.used]] as const) {
        for (let k = 0; k < s.text.length; k++) {
          const c = k === 0 ? into.start : into.typed;
          const a = ask(engine, { head: s.head, typed: s.text.slice(0, k), tail: s.tail });
          const rank = a.open ? listAt(engine, a, answerFor(given, s.text, k)).slice(0, 5).findIndex((row) => { const hit = judge.match(row, w) !== null; if (hit) key ??= row.usageKey.toLowerCase(); return hit; }) : -1;
          c.positions++;
          if (rank === 0) c.first++;
          if (rank >= 0) c.top5++;
        }
      }
      if (key !== undefined) accepted.push(key);
      if (s.text.length < TYPO_MIN || !/^[\p{L}_][\p{L}\p{N}_]*$/u.test(s.text)) continue;
      const typo = withTypo(s.text, w.start);
      const a = ask(plain, { head: s.head, typed: typo.text, tail: s.tail });
      // An answer asked for before the wrong letter serves the word; a later one was asked for the wrong word.
      const rank = a.open ? listAt(plain, a, answerFor(given.filter((g) => g.length <= typo.at), typo.text, typo.text.length)).slice(0, 5).findIndex((row) => judge.match(row, w) !== null) : -1;
      const into = w.kind === "function" ? out.typoFunctions : out.typo;
      into.positions++;
      if (rank === 0) into.first++;
      if (rank >= 0) into.top5++; else if (into === out.typo) out.typoMissed.push(`${q.id} ${typo.text} (${s.text})`);
    }
    for (const k of new Set(accepted)) worked.usage.set(k, (worked.usage.get(k) ?? 0) + USE);
  }
  return out;
}
