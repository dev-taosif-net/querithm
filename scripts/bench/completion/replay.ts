// The list a user sees at one place of a text being typed: tier 1 (complete.ts) merged with tier 2's answer by the
// product's own code (src/editor/completion/list.ts), then filtered and ordered by Monaco's own completion model with the
// editor's options (editors.ts). Nothing here ranks, merges or filters by itself.
// @ts-expect-error -- Monaco's internal ESM module ships no type declarations.
import { CompletionModel, LineContext } from "monaco-editor/esm/vs/editor/contrib/suggest/browser/completionModel.js";
// @ts-expect-error -- as above.
import { FuzzyScoreOptions } from "monaco-editor/esm/vs/base/common/filters.js";
import type { CompletionItem, Dialect, Engine, Snippet } from "../../../src/ipc/contract";
import { complete } from "../../../src/editor/completion/complete";
import { buildSchemaIndex } from "../../../src/editor/completion/schemaIndex";
import { GUESSES_ROW, asksTier2, covers, guessesOnTop, listOpensAt, mergeTiers, offersSnippets, postfixRows, snippetRows, triggerCharacters, wordRange, type ListRow } from "../../../src/editor/completion/list";
import type { CompletionResult, SchemaIndex } from "../../../src/editor/completion/types";
import type { EngineCorpus } from "./corpus";

/** A row of the list; `note`: it only says something, and is not taken by Tab. */
export type ReplayRow = ListRow & { note?: true };

export interface ReplayEngine {
  dialect: Dialect;
  /** The tab's engine, for the words only it has (TiDB). */
  engine: Engine;
  index: SchemaIndex;
  /** The built-in snippets of the dialect, as the library sends them. */
  snippets: Snippet[];
  triggers: ReadonlySet<string>;
  /** What was accepted before (src/editor/usage.ts usageScores); none in the corpus' own measures. */
  usage?: Map<string, number>;
}

export function replayEngine(e: Pick<EngineCorpus, "dialect" | "schema">, snippets: Snippet[] = []): ReplayEngine {
  const { snapshot, loginSchema, engine } = e.schema;
  return {
    dialect: e.dialect, engine, index: buildSchemaIndex(snapshot, e.dialect, [snapshot.database], loginSchema),
    snippets: snippets.filter((s) => s.dialect == null || s.dialect === e.dialect), triggers: new Set(triggerCharacters(e.dialect)),
  };
}

/** A place in a text: `typed` is the part of a word typed so far, `tail` what stands after the cursor. */
export interface Place { head: string; typed: string; tail: string }

/** Why no list is open: nothing typed there opens one, or the provider gives none. */
export interface Asked {
  open: boolean;
  /** The provider was called (a trigger character or a letter was typed). */
  called: boolean;
  result?: CompletionResult;
  /** Tier 2 is asked here (unless an earlier answer serves the word). */
  tier2: boolean;
  text: string;
  offset: number;
}

/**
 * What opens the list when the last character before the cursor was typed: a trigger character, or a letter (Monaco's
 * quick suggestions). Null when nothing does. The indentation of a new line is the editor's, not typed: no trigger.
 */
export function trigger(e: ReplayEngine, p: Place): { character: string | undefined } | null {
  if (p.typed) return p.typed.length === 1 && "\"`[".includes(p.typed) ? (e.triggers.has(p.typed) ? { character: p.typed } : null) : { character: undefined };
  const c = p.head.at(-1);
  if (c === undefined || !e.triggers.has(c)) return null;
  if (c === " ") {
    let i = p.head.length - 1;
    while (i >= 0 && p.head[i] === " ") i--;
    if (i < 0 || p.head[i] === "\n") return null;
  }
  return { character: c };
}

/** Tier 1 at a place, and whether the list opens there. */
export function ask(e: ReplayEngine, p: Place): Asked {
  const text = p.head + p.typed + p.tail;
  const offset = p.head.length + p.typed.length;
  const by = trigger(e, p);
  if (!by) return { open: false, called: false, tier2: false, text, offset };
  const result = complete({ text, offset, dialect: e.dialect, engine: e.engine, schema: e.index, usage: e.usage, autoAlias: true, aliasMask: "" });
  if (result.context.inStringOrComment || result.context.inNumber || !listOpensAt(by.character, result, text, offset, e.dialect)) return { open: false, called: true, tier2: false, text, offset, result };
  return { open: true, called: true, tier2: asksTier2(result.context), text, offset, result };
}

/** One answer of tier 2: for the first `length` characters of the word. */
export interface Tier2Answer { length: number; items: CompletionItem[] }

/** The answer that serves the word typed so far, as the product's cache picks it (list.ts covers). */
export function answerFor(answers: readonly Tier2Answer[], word: string, length: number): CompletionItem[] | undefined {
  let best: Tier2Answer | undefined;
  for (const a of answers) {
    if (a.length <= length && covers(word.slice(0, a.length).toLowerCase(), a.items, word.slice(0, length).toLowerCase()) && (!best || a.length > best.length)) best = a;
  }
  return best?.items;
}

/** The rows of the list, first to last, as Monaco shows them. */
export function listAt(e: ReplayEngine, a: Asked, tier2: CompletionItem[] | undefined): ReplayRow[] {
  if (!a.open || !a.result) return [];
  const { text, offset, result } = a;
  const range = wordRange(text, offset, e.dialect, result.context);
  // The default settings: keyword case "upper", applied as you type.
  const keywordText = (label: string) => label.toUpperCase();
  const { rows } = mergeTiers({
    text, offset, result, range, tier2: asksTier2(result.context) ? tier2 : undefined, schema: e.index,
    keywordText,
  });
  const all = [...rows.values()];
  if (offersSnippets(result.context, range)) all.push(...snippetRows(e.snippets, text, result.context.prefixStart, offset));
  if (tier2 !== undefined || !asksTier2(result.context)) all.push(...postfixRows(result, e.dialect, keywordText));
  // providers.ts: guesses alone stand under a row that inserts nothing, and Tab takes none.
  const typed = text.slice(range.start, offset), ordered = monacoOrder(all, typed);
  return guessesOnTop(all, typed) ? [{ label: GUESSES_ROW.label, kind: "snippet", insertText: "", usageKey: "", note: true }, ...ordered] : ordered;
}

const PROVIDER = {};
const low = (s: string | undefined): string | undefined => s?.toLowerCase();

/** Monaco's comparator for a provider's items (suggest.js defaultComparator; __tests__/harness.test.ts holds it to that). */
export function compareItems(a: MonacoItem, b: MonacoItem): number {
  if (a.sortTextLow && b.sortTextLow) {
    if (a.sortTextLow < b.sortTextLow) return -1;
    if (a.sortTextLow > b.sortTextLow) return 1;
  }
  if (a.textLabel < b.textLabel) return -1;
  if (a.textLabel > b.textLabel) return 1;
  return a.completion.kind - b.completion.kind;
}

interface MonacoItem {
  row: ListRow;
  completion: { kind: number; filterText?: string };
  textLabel: string;
  labelLow: string;
  sortTextLow?: string;
  filterTextLow?: string;
  position: { column: number };
  editStart: { column: number };
  provider: object;
}

/**
 * Monaco's filter and order over the rows, for the text typed before the cursor (`typed`, the replaced range's). The
 * options are the editors' (filterGraceful) and Monaco's defaults (snippets inline, matches at a word start only).
 */
export function monacoOrder(rows: ListRow[], typed: string): ListRow[] {
  const column = typed.length + 1;
  const items = rows.map((row): MonacoItem => ({
    row, completion: { kind: row.kind === "snippet" ? 27 : 0, filterText: row.filterText }, textLabel: row.label, labelLow: row.label.toLowerCase(),
    sortTextLow: low(row.sortText), filterTextLow: low(row.filterText), position: { column }, editStart: { column: 1 }, provider: PROVIDER,
  })).sort(compareItems);
  const model = new CompletionModel(items, column, new LineContext(typed, 0), { distance: () => 0 }, { filterGraceful: true }, "inline", FuzzyScoreOptions.default);
  return (model.items as MonacoItem[]).map((i) => i.row);
}
