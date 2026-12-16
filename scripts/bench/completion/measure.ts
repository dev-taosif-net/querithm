// The completion benchmark's two halves around tier 2 (§14 #43): what to ask it (plan), and what the lists were worth
// (score). See docs/ARCHITECTURE.md §14 #43 for the definitions.
import { MATCH_TYPO, wordRank } from "../../../src/editor/completion/rank";
import type { CompletionItem, Engine, Snippet } from "../../../src/ipc/contract";
import type { ListRow } from "../../../src/editor/completion/list";
import type { EngineCorpus } from "./corpus";
import { Judge, type Match } from "./judge";
import { answerFor, ask, listAt, replayEngine, trigger, type Asked, type Place, type ReplayEngine, type Tier2Answer } from "./replay";
import { namedLater, readStatement, type Statement, type Word, type WordKind } from "./statement";

/** Typing at the end (nothing after the cursor), or a select item retyped with the rest of the statement standing. */
export type Mode = "typing" | "editing";

/**
 * Where a position counts. `before`: typed from the left, the word names a table the statement names only later (the select
 * list before its FROM), so nothing tells the list about it; kept apart from the accuracy shares, and what column-first
 * completion (slice 4) is judged by.
 */
export type Bucket = Mode | "before";

/** What tier 2 is asked for one word: the text around it, and from which length of it on the product would ask. */
export interface Tier2Request { doc: string; head: string; word: string; tail: string; from: number }

/** One engine's answers, as the sidecar's test project writes them: each distinct item once. */
export interface Tier2Answers {
  items: CompletionItem[];
  /** Per request: the word's length it was asked for, the item numbers. A capped answer is followed by a longer word's. */
  answers: { length: number; items: number[] }[][];
  ms: number[];
}

interface Spot { word: Word; mode: Mode; head: string; text: string; tail: string }

/** Every word the benchmark asks for, in the order typed. */
export function corpusSpots(st: Statement): Spot[] {
  const out: Spot[] = [];
  for (const word of st.words) {
    if (word.kind !== "name") out.push({ word, mode: "typing", head: st.text.slice(0, word.start), text: st.text.slice(word.start, word.end), tail: "" });
  }
  for (const word of st.words) {
    if (word.kind === "name" || word.clause !== "select") continue;
    const item = word.level.items.find(([from, to]) => word.at >= from && word.at < to);
    if (!item) continue;
    // The select item is typed anew up to the cursor; what follows it stands, with the brackets the editor closed.
    const tail = ")".repeat(Math.max(0, word.depth)) + st.text.slice(st.tokens[item[1] - 1].end);
    out.push({ word, mode: "editing", head: st.text.slice(0, word.start), text: st.text.slice(word.start, word.end), tail });
  }
  return out;
}

const place = (s: Spot, length: number): Place => ({ head: s.head, typed: s.text.slice(0, length), tail: s.tail });

/** The first length of the word where the product asks tier 2; -1 when it never does before the word is whole. */
function asksFrom(e: ReplayEngine, s: Spot): number {
  for (let k = 0; k < s.text.length; k++) if (ask(e, place(s, k)).tier2) return k;
  return -1;
}

/** `from`: per word, the length of it where the product asks tier 2, -1 for never. */
export interface EnginePlan { from: number[]; requests: Tier2Request[] }

export function plan(corpus: EngineCorpus): EnginePlan {
  const e = replayEngine(corpus);
  const requests: Tier2Request[] = [], all: number[] = [];
  for (const q of corpus.queries) {
    for (const s of corpusSpots(readStatement(q.sql, corpus.dialect, corpus.schema))) {
      const from = asksFrom(e, s);
      all.push(from);
      if (from >= 0) requests.push({ doc: `${q.id}:${s.mode}`, head: s.head, word: s.text, tail: s.tail, from });
    }
  }
  return { from: all, requests };
}

// ---- scores ----

/** Counts over positions of one kind. */
export interface Count {
  positions: number;
  first: number;
  top5: number;
  /** No list is open there by design: nothing typed opens one. */
  closed: number;
  /** The list was asked for and has no row. */
  empty: number;
  /** The word is typed right and the list holds names one typo away from it instead. */
  guessed: number;
  /** The first row is a column of a table not in the query, and not the right one: a Tab takes it. */
  foreign: number;
}
const count = (): Count => ({ positions: 0, first: 0, top5: 0, closed: 0, empty: 0, guessed: 0, foreign: 0 });
const add = (a: Count, b: Count): void => { for (const k of Object.keys(a) as (keyof Count)[]) a[k] += b[k]; };

export interface KindScore { start: Count; typed: Count }
export type ModeScore = Partial<Record<WordKind, KindScore>>;

export interface Keys {
  /** Characters of the corpus, indentation left out (the editor makes it). */
  characters: number;
  /** Keys pressed to write them: characters typed, Tab, arrows, Backspace. */
  keys: number;
  accepted: number;
  /** Accepted tables whose generated alias had to be taken back or typed over. */
  aliasRepairs: number;
}

/** A wrong insertion: the row, why it is wrong, one place (`typed text|`) and how many positions show it. */
export interface Case { query: string; at: string; row: string; why: string; times: number }

export interface EngineScore {
  engine: Engine;
  label: string;
  queries: number;
  words: number;
  modes: Record<Bucket, ModeScore>;
  keys: Keys;
  /** The intended row inserts something else than the query needs: one case per word and row. */
  wrongIntended: Case[];
  /** The top row, which Tab takes, names nothing or cannot stand there: one case per row and reason. */
  wrongTop: Case[];
  /** Positions with a list, and those of them whose top row is wrong. */
  topRows: number;
  wrongTopRows: number;
  requests: Requests;
  /** Tier 1 (complete) per position, and the merge with tier 2 plus Monaco's filter and order. */
  tier1Ms: number[];
  listMs: number[];
  tier2Ms: number[];
}

/** Characters typed between two places of a text: a line break and the indentation after it are one key. */
export function typedCharacters(text: string, from: number, to: number): number {
  let n = 0;
  for (let i = from; i < to; i++) {
    n++;
    if (text[i] === "\n") while (i + 1 < to && text[i + 1] === " ") i++;
  }
  return n;
}

/** A right row among the first five of a list: its place, and what it writes. */
export interface Offer { rank: number; match: Match }

/** A word as it is typed: `offers[k]` are the right rows with k letters typed. */
export interface TypedWord { start: number; end: number; offers: readonly (readonly Offer[])[] }

/**
 * The fewest keys that write the query (§14 #43): a letter is one; the first row is taken with Tab (one), another of the
 * first five with the arrow keys (one per row — no row is focused at first — and one to accept), and then what its text
 * needs put right. Worked out from the end over every way to write the rest, so a better list never costs more. (A user
 * who takes the right row the moment it shows pays for a row further down what one more letter would have saved.)
 */
export function writeQuery(text: string, words: readonly TypedWord[]): Keys {
  const at = new Map(words.map((w) => [w.start, w]));
  /** From each place on: the keys, the row taken there (after its letters), and the place after that step. */
  const rest: { keys: number; taken?: Match; next: number }[] = new Array(text.length + 1);
  rest[text.length] = { keys: 0, next: text.length };
  for (let i = text.length - 1; i >= 0; i--) {
    let next = i + 1;
    if (text[i] === "\n") while (next < text.length && text[next] === " ") next++;
    let best: (typeof rest)[number] = { keys: 1 + rest[next].keys, next };
    at.get(i)?.offers.forEach((offers, letters) => {
      for (const { rank, match } of offers) {
        const keys = letters + (rank === 0 ? 1 : rank + 2) + match.repair + rest[match.end].keys;
        if (keys < best.keys) best = { keys, taken: match, next: match.end };
      }
    });
    rest[i] = best;
  }
  const keys: Keys = { characters: typedCharacters(text, 0, text.length), keys: rest[0].keys, accepted: 0, aliasRepairs: 0 };
  for (let i = 0; i < text.length; i = rest[i].next) {
    const taken = rest[i].taken;
    if (taken) { keys.accepted++; if (taken.alias) keys.aliasRepairs++; }
  }
  return keys;
}

/** The rows a list shows without scrolling (Monaco's default): the user picks the intended one among them. */
const VISIBLE_ROWS = 12;

/** Scores an engine's corpus. `from` is the plan's, whose requests `answers` answers in order. */
export function score(corpus: EngineCorpus, from: readonly number[], answers: Tier2Answers, snippets: Snippet[]): EngineScore {
  const e = replayEngine(corpus, snippets);
  const out: EngineScore = {
    engine: corpus.schema.engine, label: corpus.label, queries: corpus.queries.length, words: 0, modes: { typing: {}, editing: {}, before: {} },
    keys: { characters: 0, keys: 0, accepted: 0, aliasRepairs: 0 }, wrongIntended: [], wrongTop: [], topRows: 0, wrongTopRows: 0,
    requests: { characters: 0, slow: 0, fast: 0, afterSpace: 0 }, tier1Ms: [], listMs: [], tier2Ms: answers.ms,
  };
  const cases = { wrongIntended: new Map<string, Case>(), wrongTop: new Map<string, Case>() };
  /** One case per `key`, shown by its first place. */
  const note = (list: keyof typeof cases, key: string, c: Omit<Case, "times">) => {
    const known = cases[list].get(key);
    if (known) known.times++;
    else cases[list].set(key, { ...c, times: 1 });
  };
  let request = 0, spot = 0;
  for (const q of corpus.queries) {
    const st = readStatement(q.sql, corpus.dialect, corpus.schema);
    const judge = new Judge(st, corpus.schema);
    const typed: TypedWord[] = [];
    const again = new Map<number, number[]>();
    for (const s of corpusSpots(st)) {
      const w = s.word;
      const bucket: Bucket = s.mode === "typing" && namedLater(st, w) ? "before" : s.mode;
      const kind: KindScore = (out.modes[bucket][w.kind] ??= { start: count(), typed: count() });
      const given = from[spot++] < 0 ? [] : (answers.answers[request++] ?? []).map((a): Tier2Answer => ({ length: a.length, items: a.items.map((i) => answers.items[i]) }));
      if (s.mode === "typing") { out.words++; if (given.length > 1) again.set(w.start, given.slice(1).map((g) => g.length)); }
      const offers: Offer[][] = [];
      for (let k = 0; k < s.text.length; k++) {
        const c = k === 0 ? kind.start : kind.typed;
        c.positions++;
        const p = place(s, k);
        const t0 = performance.now();
        const a: Asked = ask(e, p);
        const t1 = performance.now();
        const rows = a.open ? listAt(e, a, answerFor(given, s.text, k)) : [];
        if (a.called) { out.tier1Ms.push(t1 - t0); out.listMs.push(performance.now() - t1); }
        const right: Offer[] = [], here = { text: a.text, start: p.head.length, offset: a.offset };
        offers.push(right);
        if (!a.open) { c.closed++; continue; }
        if (!rows.length) { c.empty++; continue; }
        if (k > 0 && rows.some((r) => r.kind !== "snippet" && !r.adds && r.sortText?.[1] === GUESSED)) c.guessed++;
        rows.slice(0, 5).forEach((row, rank) => {
          const match = row.note ? null : judge.match(row, w, here);
          if (match) right.push({ rank, match });
        });
        if (right[0]?.rank === 0) c.first++;
        if (right.length) c.top5++;
        // The two kinds of wrong insertion.
        const at = `${lineBefore(p.head)}${p.typed}|`;
        for (const row of rows.slice(0, VISIBLE_ROWS)) {
          if (!row.note && judge.intends(row, w) && !judge.match(row, w)) note("wrongIntended", `${q.id}|${w.at}|${rowText(row)}`, { query: q.id, at, row: rowText(row), why: `the query needs ${s.text}` });
        }
        out.topRows++;
        if (rows[0].adds && right[0]?.rank !== 0) c.foreign++;
        const why = right[0]?.rank === 0 || rows[0].note ? null : judge.problem(rows[0], w, s.tail === "", here);
        if (why) { out.wrongTopRows++; note("wrongTop", `${rowText(rows[0])}|${why}`, { query: q.id, at, row: rowText(rows[0]), why }); }
      }
      if (s.mode === "typing") typed.push({ start: w.start, end: w.end, offers });
    }
    const keys = writeQuery(q.sql, typed);
    for (const k of Object.keys(keys) as (keyof Keys)[]) out.keys[k] += keys[k];
    const r = countRequests(e, q.sql, again);
    for (const k of Object.keys(r) as (keyof Requests)[]) out.requests[k] += r[k];
  }
  if (request !== answers.answers.length || spot !== from.length) throw new Error(`${corpus.file}: ${answers.answers.length} tier-2 answers for ${request} requests`);
  out.wrongIntended = [...cases.wrongIntended.values()];
  out.wrongTop = [...cases.wrongTop.values()];
  return out;
}

const rowText = (r: ListRow): string => `${r.kind} ${r.label} → ${JSON.stringify(r.insertText.length > 80 ? `${r.insertText.slice(0, 79)}…` : r.insertText)}`;
const lineBefore = (head: string): string => { const l = head.slice(head.lastIndexOf("\n") + 1).trimStart(); return l.length > 50 ? `…${l.slice(-49)}` : l; };

// ---- requests ----

/** `lang.complete` requests while the corpus is typed in full (nothing accepted). */
export interface Requests {
  characters: number;
  /** At SLOW_KEY_MS between two characters, and at FAST_KEY_MS. */
  slow: number;
  fast: number;
  /** Of `slow`: asked by a typed space (the list that opens where an expression or a name starts). */
  afterSpace: number;
}
/** 200 ms a key is 60 words a minute, 100 ms 120. */
export const SLOW_KEY_MS = 200;
export const FAST_KEY_MS = 100;
/** providers.ts scheduleTier2. */
const DEBOUNCE_MS = 120;

/** `again`: per word (by its start) the lengths it asks at after the first answer, which does not serve them (list.ts covers). */
export function countRequests(e: ReplayEngine, sql: string, again: ReadonlyMap<number, readonly number[]>): Requests {
  const asks: { at: number; word: number; space: boolean }[] = [];
  let typed = 0, word = -1, wordStart = 0;
  const isPart = (c: string): boolean => /[\p{L}\p{N}_$#@]/u.test(c);
  for (let i = 1; i <= sql.length; i++) {
    const c = sql[i - 1];
    if (c === " " && typedCharacters(sql, 0, i) === typed) continue; // indentation
    typed = typedCharacters(sql, 0, i);
    const inWord = isPart(c);
    if (!inWord) wordStart = i;
    const p: Place = { head: sql.slice(0, wordStart), typed: sql.slice(wordStart, i), tail: "" };
    // The product asks once per word, and again where no answer covers it; inside a covered word nothing is sent.
    if (inWord && word === wordStart && !again.get(wordStart)?.includes(i - wordStart)) continue;
    if (!trigger(e, p)) continue;
    if (ask(e, p).tier2) { asks.push({ at: typed, word: wordStart, space: c === " " }); word = wordStart; }
  }
  const sent = (keyMs: number): { at: number; word: number; space: boolean }[] => asks.filter((a, i) => {
    const next = asks[i + 1];
    // A new place's request replaces one still waiting; the same word's is served by it.
    return !(next && next.word !== a.word && (next.at - a.at) * keyMs < DEBOUNCE_MS);
  });
  const slow = sent(SLOW_KEY_MS);
  return { characters: typed, slow: slow.length, fast: sent(FAST_KEY_MS).length, afterSpace: slow.filter((a) => a.space).length };
}

// ---- summary ----

const share = (part: number, whole: number): number => (whole ? Math.round((10_000 * part) / whole) / 100 : 0);
/** Keywords start after an operand, where the product opens no list by design: the word-start shares are the names'. */
const startsCounted = (kind: WordKind): boolean => kind !== "keyword";
/** The second character of a guess's sort key (rank.ts sortText). */
const GUESSED = String(wordRank(MATCH_TYPO));

/** An alias before its FROM is the user's own invention: no list can hold it. */
const guessable = (kind: WordKind): boolean => kind !== "alias";

export interface Summary {
  /** Percent of the names' word starts, and of typed positions, where the right row is not the first / not in the top five. */
  startFirst: number; startTop5: number; typedFirst: number; typedTop5: number;
  /** The same for a column typed before its FROM, from its first letter on. */
  beforeFirst: number; beforeTop5: number;
  /** Percent of the lists asked for that have no row. */
  empty: number;
  /** Positions in a word typed right whose list guesses at a typo. */
  guessed: number;
  /** Keys pressed as a percentage of the characters. */
  keys: number;
  wrongIntended: number;
  wrongTop: number;
  /** Positions whose first row, which Tab takes, is the column of a table not in the query, and not the right one. */
  wrongGuess: number;
  requests: number;
}

const kinds = (m: ModeScore): [WordKind, KindScore][] => Object.entries(m) as [WordKind, KindScore][];

export function summarize(scores: readonly EngineScore[]): Summary {
  const start = count(), typed = count(), before = count(), all = count();
  let guessed = 0, keys = 0, characters = 0, intended = 0, wrongTop = 0, wrongGuess = 0, sent = 0, sentOver = 0;
  for (const s of scores) {
    for (const [kind, k] of [...kinds(s.modes.typing), ...kinds(s.modes.editing)]) {
      if (startsCounted(kind)) add(start, k.start);
      add(typed, k.typed);
      add(all, k.start); add(all, k.typed);
    }
    for (const m of Object.values(s.modes)) for (const [, k] of kinds(m)) wrongGuess += k.start.foreign + k.typed.foreign;
    for (const [kind, k] of kinds(s.modes.before)) { if (guessable(kind)) add(before, k.typed); guessed += k.typed.guessed; }
    keys += s.keys.keys; characters += s.keys.characters;
    intended += s.wrongIntended.length; wrongTop += s.wrongTopRows;
    sent += s.requests.slow; sentOver += s.requests.characters;
  }
  const misses = (c: Count, hits: "first" | "top5"): number => share(c.positions - c[hits], c.positions);
  return {
    startFirst: misses(start, "first"), startTop5: misses(start, "top5"), typedFirst: misses(typed, "first"), typedTop5: misses(typed, "top5"),
    beforeFirst: misses(before, "first"), beforeTop5: misses(before, "top5"),
    empty: share(all.empty, all.positions - all.closed), guessed: all.guessed + guessed, keys: share(keys, characters), wrongIntended: intended, wrongTop, wrongGuess,
    requests: sentOver ? Math.round((1000 * sent) / sentOver) : 0,
  };
}

/** Hit shares per kind of position (both modes together; `…, before FROM` apart): `[positions, first %, top five %, no list %]`. */
export function byKind(scores: readonly EngineScore[]): Record<string, { start: number[]; typed: number[] }> {
  const all = new Map<string, KindScore>();
  for (const s of scores) {
    for (const [bucket, mode] of Object.entries(s.modes)) {
      for (const [kind, k] of kinds(mode)) {
        const name = bucket === "before" ? `${kind}, before FROM` : kind;
        const t = all.get(name) ?? { start: count(), typed: count() };
        add(t.start, k.start); add(t.typed, k.typed);
        all.set(name, t);
      }
    }
  }
  const line = (c: Count): number[] => [c.positions, ...[c.first, c.top5, c.closed + c.empty].map((n) => Math.round(share(n, c.positions) * 10) / 10)];
  return Object.fromEntries([...all].sort(([a], [b]) => a.localeCompare(b)).map(([kind, k]) => [kind, { start: line(k.start), typed: line(k.typed) }]));
}
