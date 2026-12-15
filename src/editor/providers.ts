// Monaco providers (§9 Monaco wiring). Tier 1 answers synchronously; tier 2 (sidecar AST) refines in place.
import type { CompletionItem, CompletionKind, Dialect, Engine } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { applyKeywordCase, complete, keywordCaseEdit, resolveObjectAt, useBefore } from "./completion";
import type { SchemaIndex, Tier1Item } from "./completion/types";
import { sqlRegionAtOffset } from "./completion/sqlRegion";
import { expressionStartsAt } from "./completion/expressionStart";
import { closeQuoteOf, monacoFilterText, objectDescription, objectForItem, openQuoteToken } from "./completion/complete";
import { getStream, isNameChar, isSpace, retainTokenStreams, withLexOptions, type Token } from "./completion/lexer";
import { prefixHash, tailHash } from "./prefixHash";
import { MATCH_HUMP, MATCH_NONE, MATCH_PREFIX, bestMatch, sortText } from "./completion/rank";
import { lastStartingBefore } from "./completion/scanner";
import { expandAllWildcards, expandWildcardAtOffset } from "./expandWildcard";
import { findInsertMatchingHighlight, findSyntaxPairHighlight } from "./syntaxPairs";
import { tier1SignatureHelp } from "./signature";
import { addCommentMenu, isApplyingCommentEdit } from "./commentMenu";
import { SUGGEST_FOCUSED_KEY, SUGGEST_VISIBLE_KEY, retriggerOpenSuggest, suggestListManual, suggestRowFocused, suggestWidgetVisible } from "./monacoInternals";
import { installSemanticTokens } from "./semanticTokens";
import { monaco } from "./monaco";
import { focusedEditor, modelOwner, onEditorCreated, onModelContent, onModelDisposed, tabIdOfModel } from "./editors";
import { useTabs } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { ensureTabSnapshot, loginSchemaOf, snapKey, tabScope, tabSnapshot, useSnapshots, willRetry } from "../store/snapshots";
import { isDisconnected } from "../store/connections";
import { useSettings } from "../store/settings";
import { snippetsFor, useSnippets } from "../snippets/snippetStore";
import { assertNever, DEFAULT_DIALECT, DIALECT_LIST, DIALECTS, dialectForLanguage, dialectOf, dialectOfLanguage, foldIdentifier } from "../engines";
import { formatOracleScript } from "./oracleFormat";
import { columnLines, columnsTable, commentLine, mdCode, mdFence, objectExtras, objectHeader, oneLine, paramText, plainText } from "./hoverMarkdown";
import { fkReference } from "./completion/schemaIndex";
import { flushUsage, recordUsage, usageScores } from "./usage";
import { onRowCounts, rowCountsFor } from "./rowCounts";

export interface DocContext {
  tabId: string;
  /** The model's own key when it differs from the tab (a notebook cell): the sidecar caches per document. */
  docId?: string;
  dialect: Dialect;
  /** Phase D7: the tab's engine, for words only it has on top of its dialect's (TiDB). */
  engine?: Engine;
  profileId?: string;
  database?: string;
  /** A session-owned engine's tab (SQLite): its session, whose own view completion and signature help read (Phase D0d). */
  sessionId?: string;
  /** The schema snapshot's version: a refresh at the same text asks tier 2 again. */
  snapVersion?: number;
  schema: SchemaIndex | null;
}

export function docContext(model: monaco.editor.ITextModel): DocContext | null {
  // A notebook cell's model reads its notebook's connection (Phase C3).
  const key = tabIdOfModel(model);
  const tabId = modelOwner(key);
  if (!tabId) return null;
  const docId = key !== tabId ? key : undefined;
  const tab = useTabs.getState().tabs[tabId];
  const profile = useProfiles.getState().byId(tab?.profileId);
  // The model's language decides, except the default dialect's: a model created before a connection was picked has
  // that language, so the tab's profile decides then.
  const fromLanguage = dialectOfLanguage(model.getLanguageId());
  const dialect: Dialect = fromLanguage !== undefined && fromLanguage !== DEFAULT_DIALECT ? fromLanguage : dialectOf(profile?.engine);
  // A disconnected server contributes nothing: no cached schema (tier 1) and no profile for tier 2 / signature help.
  if (isDisconnected(tab?.profileId)) return { tabId, ...(docId ? { docId } : {}), dialect, schema: null };
  const snap = tabSnapshot(tab);
  const sessionId = tabScope(tab)?.sessionId;
  return { tabId, ...(docId ? { docId } : {}), dialect, ...(profile?.engine && dialectOf(profile.engine) === dialect ? { engine: profile.engine } : {}), profileId: tab?.profileId, database: tab?.database, ...(sessionId ? { sessionId } : {}), ...(snap ? { snapVersion: snap.version } : {}), schema: snap?.index ?? null };
}

const kindMap: Record<CompletionKind, monaco.languages.CompletionItemKind> = {
  keyword: monaco.languages.CompletionItemKind.Keyword,
  table: monaco.languages.CompletionItemKind.Struct,
  view: monaco.languages.CompletionItemKind.Interface,
  column: monaco.languages.CompletionItemKind.Field,
  proc: monaco.languages.CompletionItemKind.Method,
  func: monaco.languages.CompletionItemKind.Function,
  variable: monaco.languages.CompletionItemKind.Variable,
  parameter: monaco.languages.CompletionItemKind.Property,
  schema: monaco.languages.CompletionItemKind.Module,
  database: monaco.languages.CompletionItemKind.Folder,
  alias: monaco.languages.CompletionItemKind.Reference,
  cte: monaco.languages.CompletionItemKind.Class,
  snippet: monaco.languages.CompletionItemKind.Snippet,
  type: monaco.languages.CompletionItemKind.TypeParameter,
  // Each its own icon: a temp table, a synonym and a table function are not plain tables.
  tempTable: monaco.languages.CompletionItemKind.Value,
  cursor: monaco.languages.CompletionItemKind.Event,
  synonym: monaco.languages.CompletionItemKind.EnumMember,
  tableFunction: monaco.languages.CompletionItemKind.Constructor,
  sequence: monaco.languages.CompletionItemKind.Unit,
  index: monaco.languages.CompletionItemKind.Enum,
  constraint: monaco.languages.CompletionItemKind.Constant,
  package: monaco.languages.CompletionItemKind.Module,
};

/**
 * An accepted completion item, for the "then usage count" ranking rule of §9: per (profile, database), kept in store.db
 * (usage.ts). `item` is the item's usage key (a JOIN item counts for the table it joins).
 */
export function noteUsage(item: string, profileId?: string, database?: string) {
  recordUsage(item, profileId, database);
}

/**
 * D4 S09: the schema tier 2 resolves unqualified names in before any ALTER SESSION SET CURRENT_SCHEMA (Oracle: the login's),
 * sent only when the dialect has one, so the other engines' requests stay as they were.
 */
export function schemaParam(profileId: string | null | undefined): { schema?: string } {
  const schema = profileId ? loginSchemaOf(profileId) : null;
  return schema ? { schema } : {};
}

// ---- tier 2 cache: the word being typed → items ----
/**
 * Keyed by the word, not the keystroke: the model, the connection (profile, database, session), the schema snapshot's
 * version, the dialect, where the word starts and the text before it. Extending the word keeps tier 2's items (Monaco
 * filters them) instead of dropping them for ~120 ms on every key and re-opening the list; a database switch or a
 * schema refresh at the same text asks again.
 */
/**
 * The sidecar answers only the items matching the word typed when it was asked (CompletionFilter), so an entry also keeps
 * that word: it serves a word that extends it (matching is monotone — a name matching `ord` matches `or`), never another
 * word at the same place (`x` then backspace and `o`). An answer that hit the cap serves only its own word.
 */
interface Tier2Entry { base: string; typed: string; items: CompletionItem[] }
const tier2Cache = new Map<string, Tier2Entry>();
const TIER2_CACHE_MAX = 8;
/** The sidecar's cap on one answer (CompletionFilter.MaxItems). */
const TIER2_CAP = 500;
/**
 * Per model: its debounce timer, the request in flight, and the newest request (an older answer is never cached over it).
 * A request in flight also serves the longer word typed meanwhile, so `listed` follows the keystrokes: whether the list
 * last provided for that word had rows to show before tier 2's answer.
 */
const tier2Timers = new Map<string, ReturnType<typeof setTimeout>>();
const tier2Pending = new Map<string, { base: string; typed: string; listed: boolean }>();
const tier2Latest = new Map<string, number>();
let tier2Seq = 0;
let lastTier1Ms = 0;
export const completionStats = { tier1: [] as number[], tier2: [] as number[] };

function pushStat(arr: number[], v: number) {
  if (arr.length > 200) arr.shift();
  arr.push(v);
}

/**
 * Where tier 2's answer for a word may be reused: the model, connection, snapshot, the word's start and the text
 * before it — and the rest of the statement after the word (`tailStart`..`tailEnd`): `x.|` asked over
 * `FROM dbo.Orders x` must ask again once that reads `FROM dbo.Customers x` (completion audit 2026-11-25, M15). The text
 * before the word stays whole in the key (a declaration above the statement is part of tier 2's answer); prefixHash
 * re-reads only what changed of it. The tail is read at its two ends (tailHash): a long `VALUES` list after the cursor
 * was hashed whole on every keystroke.
 */
export function tier2Key(model: monaco.editor.ITextModel, ctx: DocContext, text: string, wordStart: number, tailStart = wordStart, tailEnd = tailStart): string {
  const tail = tailHash(text, tailStart, tailEnd);
  return [String(model.uri), ctx.profileId ?? "", ctx.database ?? "", ctx.sessionId ?? "", ctx.snapVersion ?? 0, ctx.dialect, wordStart, prefixHash(model, text, wordStart), tail].join("|");
}

const covers = (askedFor: string, items: CompletionItem[], typed: string) =>
  askedFor === typed || (items.length < TIER2_CAP && typed.startsWith(askedFor));

function cacheTier2(base: string, typed: string, items: CompletionItem[]) {
  const k = `${base}\u001f${typed}`;
  tier2Cache.delete(k);
  tier2Cache.set(k, { base, typed, items });
  while (tier2Cache.size > TIER2_CACHE_MAX) tier2Cache.delete(tier2Cache.keys().next().value!);
}

/**
 * Tier 2's answer for the word `typed` (lower case) at `base`: `exact` when an entry covers it (no request needed), else
 * the newest entry at the same place, shown meanwhile (Monaco filters it) while the word is asked for.
 */
export function lookupTier2(base: string, typed: string): { exact?: CompletionItem[]; stale?: CompletionItem[] } {
  let exact: Tier2Entry | undefined;
  let stale: Tier2Entry | undefined;
  for (const e of tier2Cache.values()) {
    if (e.base !== base) continue;
    stale = e; // insertion order: the last one is the newest
    if (covers(e.typed, e.items, typed) && (!exact || e.typed.length > exact.typed.length)) exact = e;
  }
  return exact ? { exact: exact.items } : { stale: stale?.items };
}

/** Tests only. */
export function resetTier2Cache() {
  tier2Cache.clear();
}

/**
 * Drops a model's pending tier-2 request (its model went away), or every model's without a key: one still in its
 * debounce and one already sent alike (L8: without a key only the debounced ones went, and a sent one's late answer
 * still re-opened a list).
 */
export function cancelTier2(modelKey?: string) {
  const keys = modelKey === undefined ? new Set([...tier2Timers.keys(), ...tier2Pending.keys(), ...tier2Latest.keys()]) : [modelKey];
  for (const k of keys) {
    clearTimeout(tier2Timers.get(k));
    tier2Timers.delete(k);
    tier2Pending.delete(k);
    tier2Latest.delete(k);
  }
}

function findEditor(model: monaco.editor.ITextModel) {
  return monaco.editor.getEditors().find((e) => e.getModel() === model);
}

/**
 * Re-opens or refreshes an editor's suggest list from code (a late tier-2 answer, a schema or row counts arriving). A
 * list that is open is asked again in place and keeps its kind (monacoInternals `retriggerOpenSuggest`: the action below
 * is refused while a list shows). Otherwise one opens as an *auto* list, like one opened by typing: no row focused
 * (`suggest.selectionMode: "never"`), so Enter starts a new line and Tab or an arrow key picks an item. Callers check
 * `mayRefresh` first, so a list whose selection the user moved is left alone.
 */
export function refreshSuggest(editor: monaco.editor.ICodeEditor, source: string) {
  if (suggestWidgetVisible(editor) && retriggerOpenSuggest(editor)) return;
  editor.trigger(source, "editor.action.triggerSuggest", { auto: true });
}

/** Per model: how many times Escape was pressed in it. A tier-2 answer never opens a list the user closed meanwhile. */
const escapes = new WeakMap<monaco.editor.ITextModel, number>();
const escapesOf = (model: monaco.editor.ITextModel) => escapes.get(model) ?? 0;

/**
 * Models whose open list the user moved the selection in (arrow keys, Page Up / Down) since Monaco last asked for items.
 * A list re-opened from code gets its first row focused again (SuggestController shows it at the memory's index), so a
 * late answer would make Enter accept another row than the one picked (completion audit 2026-11-25, low): such a list is
 * left as it is, and the answer, cached, joins the next keystroke's list.
 */
const navigated = new WeakSet<monaco.editor.ITextModel>();
const isNavKey = (k: number) => {
  const K = monaco.KeyCode;
  return k === K.UpArrow || k === K.DownArrow || k === K.PageUp || k === K.PageDown;
};
/**
 * Whether a list may be refreshed from code now: none is open, or the user has not moved its selection. A focused row in
 * a list that opened by itself is the user's too (Ctrl+Space focused it): the refreshed list has none focused again, and
 * Enter would start a new line instead of accepting the row.
 */
const mayRefresh = (editor: monaco.editor.ICodeEditor) => {
  const model = editor.getModel();
  if (model && navigated.has(model)) return false;
  // The focused row is the status row ("Loading schema…"): no pick to keep, and the names it waits for must replace it.
  if (model && statusOnTop.has(model)) return true;
  return !(suggestWidgetVisible(editor) && suggestRowFocused(editor) && !suggestListManual(editor));
};

/**
 * Tab accepts the top row of a list that opened by itself, where no row is focused (`selectionMode: "never"`): Monaco's
 * own Tab binding (acceptSelectedSuggestion) needs a focused row, so Tab would indent there. With a focused row, or no
 * list, Tab keeps Monaco's bindings — and inside a snippet with a next placeholder (Tab jumps there: `UPDATE … SET
 * ${2:column} = ${3:value} WHERE $0`, review 2026-12-14) or with Tab moving focus (Ctrl+M) too. Registered once: the
 * rule is global, like the one shared Monaco instance.
 */
export const TAB_ACCEPTS_TOP_ROW = {
  command: "querithm.acceptTopSuggestion",
  when: `${SUGGEST_VISIBLE_KEY} && !${SUGGEST_FOCUSED_KEY} && textInputFocus && !hasNextTabstop && !editorTabMovesFocus`,
} as const;

/**
 * Models whose last list holds the schema status row: its filter text is the word typed (or the whole label with none),
 * and its sort text sorts first, so it is the top row. Set by every list the provider returns.
 */
const statusOnTop = new WeakSet<monaco.editor.ITextModel>();

/**
 * The Tab rule's command. A visible list with no focused row is an auto list, which always has rows (Monaco cancels an
 * auto list without items) — or a Ctrl+Space list still loading or empty ("No suggestions."), which has none: Monaco's
 * `focusAndAcceptSuggestion` would close that message and swallow the key, so Tab closes it and indents as it would
 * have (review 2026-12-14). So does a list topped by the schema status row ("Loading schema…", "Not connected"): it
 * inserts nothing, and Tab indented there before the auto list took it (OPEN-ITEMS 2026-12-14 (7)).
 */
export function acceptTopSuggestion(editor: monaco.editor.ICodeEditor | undefined) {
  if (!editor) return;
  const model = editor.getModel();
  if (suggestListManual(editor) || (model && statusOnTop.has(model))) {
    editor.trigger("keyboard", "hideSuggestWidget", {});
    editor.trigger("keyboard", "tab", {});
    return;
  }
  editor.trigger("keyboard", "focusAndAcceptSuggestion", {});
}

/**
 * Whether the cursor is still at the end of the word a tier-2 request was made for: after `wordStart`, on the same line,
 * with only the word typed since (`typed` extended). Enter or a space moves past it, and a list opened there would take
 * the next Enter; so do `;`, `,` or an operator (a list for the empty place after them would take the next Tab), and the
 * cursor moved back into the word is not typing it (one character typed right before a word is: Monaco asks there too).
 * In an opened quote (`[Ord`, `"a-b`) any character but a space or the closing quote belongs to the name.
 */
export function cursorInWord(editor: monaco.editor.ICodeEditor, model: monaco.editor.ITextModel, wordStart: number, typed: string): boolean {
  const p = editor.getPosition();
  if (!p) return false;
  const at = model.getOffsetAt(p);
  if (at < wordStart) return false;
  const text = model.getValue();
  const word = text.slice(wordStart, at);
  if (/\s/.test(word) || !word.toLowerCase().startsWith(typed)) return false;
  if (word[0] === "[" || word[0] === '"' || word[0] === "`") return !word.includes(closeQuoteOf(word[0]), 1);
  // The lexer's rule, not wordEndAt's letters and digits: a name may hold combining marks (`নাম`).
  for (let i = 0; i < word.length; i++) if (!isNameChar(word.charCodeAt(i))) return false;
  return word.length <= 1 || at >= text.length || !isNameChar(text.charCodeAt(at));
}

/**
 * Whether `label` holds the characters of `word` in order, ignoring case, as the rows Monaco's fuzzy filter still shows
 * for the word do (`OrderDetail` for `odl`), or with one pair of neighbouring characters swapped (a typo), as Monaco's
 * graceful filter tries (filters.js `fuzzyScoreWithPermutations`: words of three characters or more, never the first
 * character, the first six positions).
 */
export function holdsInOrder(label: string, word: string): boolean {
  const l = label.toLowerCase(), w = word.toLowerCase();
  const inOrder = (p: string) => {
    let at = 0;
    for (let i = 0; i < p.length; i++) {
      at = l.indexOf(p[i], at) + 1;
      if (!at) return false;
    }
    return true;
  };
  if (inOrder(w)) return true;
  if (w.length < 3) return false;
  const tries = Math.min(7, w.length - 1);
  for (let p = 1; p < tries; p++) {
    if (w[p] !== w[p + 1] && inOrder(w.slice(0, p) + w[p + 1] + w[p] + w.slice(p + 2))) return true;
  }
  return false;
}

/**
 * A request in flight for a shorter form of `typed` at `base` serves this word too: it takes the word's `listed` (whether
 * the list provided for it had rows to show). True when there is one; scheduleTier2 then sends nothing. A word answered
 * from the cache calls this too (L32): the shorter word's request is still out, and with the older `listed` its answer
 * opened a list right after Tab accepted the cached word's row.
 */
function noteListed(ctx: DocContext, base: string, typed: string, listed: boolean): boolean {
  const inFlight = tier2Pending.get(ctx.docId ?? ctx.tabId);
  if (!inFlight || inFlight.base !== base || !typed.startsWith(inFlight.typed)) return false;
  // `v` had keywords, `v_smoke` has none: Monaco closed that list by itself, so the answer may open one (mayOpen).
  inFlight.listed = listed;
  return true;
}

function scheduleTier2(model: monaco.editor.ITextModel, ctx: DocContext, text: string, offset: number, base: string, tier1Labels: Set<string>, wordStart = offset, listed = tier1Labels.size > 0) {
  if (!useSettings.getState().tier2) return;
  const m = ctx.docId ?? ctx.tabId; // the model key (a notebook cell's own)
  // The text and the offset are sent as they are now, together: the word the sidecar filters on is the word the entry is
  // cached under (an offset from now with the text 120 ms later could point past a shortened document). `text` is the
  // keystroke's own model.getValue(): a second copy cost a full read, and prefixHash then compared the two whole (M18).
  const typed = text.slice(wordStart, offset).toLowerCase();
  // A request for a shorter form of this word covers it (unless its answer hits the cap: then the next keystroke asks).
  if (noteListed(ctx, base, typed, listed)) return;
  const pending = { base, typed, listed };
  tier2Pending.set(m, pending);
  clearTimeout(tier2Timers.get(m));
  const before = prefixHash(model, text, wordStart);
  const escapesBefore = escapesOf(model);
  tier2Timers.set(m, setTimeout(async () => {
    tier2Timers.delete(m);
    const seq = ++tier2Seq;
    tier2Latest.set(m, seq);
    const t0 = performance.now();
    try {
      const items = await rpc("lang.complete", {
        docId: ctx.docId ?? ctx.tabId, text, offset, dialect: ctx.dialect, profileId: ctx.profileId ?? null, database: ctx.database ?? null,
        ...(ctx.sessionId ? { sessionId: ctx.sessionId } : {}), ...schemaParam(ctx.profileId),
      });
      pushStat(completionStats.tier2, performance.now() - t0);
      // A slower, older request finishing after a newer one never replaces it.
      if (tier2Latest.get(m) !== seq || model.isDisposed()) return;
      cacheTier2(base, typed, items);
      // Done before re-triggering, so the list it opens can ask for a longer word this capped answer does not cover.
      if (tier2Pending.get(m) === pending) tier2Pending.delete(m);
      const editor = findEditor(model);
      // A capped answer re-triggers too: the word typed meanwhile may need its own request.
      const changed = items.length >= TIER2_CAP || items.some((i) => !tier1Labels.has(mergeKey(i.kind, i.label)) || i.detail);
      // Replace the open popup's items in place (§9): re-trigger only while the user is still on the same word (the text
      // before it unchanged) — or, when tier 1 had nothing to show for the word as it is now (so no popup is open, or
      // Monaco closed it when its last item stopped matching), open it with tier 2's items.
      // A new list opens only while the cursor is still in that word and the user has not closed a list with Escape
      // since: a list opened on the next line (Enter typed meanwhile) or after Escape would take the next Enter.
      const curText = model.getValue();
      const sameWord = curText.length >= wordStart && prefixHash(model, curText, wordStart) === before;
      const mayOpen = () => !!editor && !pending.listed && items.length > 0 && editor.hasTextFocus()
        && escapesOf(model) === escapesBefore && cursorInWord(editor, model, wordStart, typed);
      if (editor && changed && sameWord && (suggestWidgetVisible(editor) ? mayRefresh(editor) : mayOpen())) refreshSuggest(editor, "tier2");
    } catch {
      /* tier 2 is best effort */
    } finally {
      if (tier2Pending.get(m) === pending) tier2Pending.delete(m);
    }
  }, 120)); // debounced 120 ms (§9)
}

function keywordText(label: string): string {
  const s = useSettings.getState();
  return s.keywordCaseOnType ? applyKeywordCase(label, s.keywordCase) : label;
}

/** A typed change that ends a word: whitespace (incl. Enter + indent) or punctuation, nothing word-like. */
function isBoundaryInsert(text: string): boolean {
  return text.length > 0 && text.length <= 64 && !/[\p{L}\p{N}_@#$'"[\]`]/u.test(text);
}

/** Keyword case as you type (§9): recase the reserved word just before a typed boundary, as its own undo step. */
function installKeywordCaseOnType(editor: monaco.editor.ICodeEditor) {
  editor.onDidChangeModelContent((e) => {
    if (isApplyingCommentEdit() || e.isUndoing || e.isRedoing || e.isFlush || e.changes.length !== 1) return;
    const s = useSettings.getState();
    if (!s.keywordCaseOnType || s.keywordCase === "preserve") return;
    const change = e.changes[0];
    if (!isBoundaryInsert(change.text)) return;
    const model = editor.getModel();
    const ctx = model && docContext(model);
    if (!model || !ctx) return;
    const edit = keywordCaseEdit(model.getValue(), ctx.dialect, change.rangeOffset, s.keywordCase);
    if (!edit) return;
    const version = model.getVersionId();
    // Deferred: editing inside the change event would run while the typing command is still updating the cursor.
    queueMicrotask(() => {
      if (editor.getModel() !== model || model.getVersionId() !== version) return;
      const start = model.getPositionAt(edit.start), end = model.getPositionAt(edit.end);
      editor.pushUndoStop();
      editor.executeEdits("querithm.keywordCase", [{ range: new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column), text: edit.text }]);
      editor.pushUndoStop();
    });
  });
}

/**
 * Item documentation as markdown with no command links and no HTML (M17): names and types in it come from the server.
 * Monaco's defaults say the same; written out, a later default or option cannot turn them on.
 */
const untrusted = (value: string): monaco.IMarkdownString => ({ value, isTrusted: false, supportHtml: false });

/** Documentation built when Monaco shows an item's details (resolveCompletionItem): items past the first rows of a long list. */
const lazyDocs = new WeakMap<monaco.languages.CompletionItem, () => string>();

export function resolveCompletionItem(item: monaco.languages.CompletionItem): monaco.languages.CompletionItem {
  const doc = lazyDocs.get(item);
  if (doc && !item.documentation) item.documentation = untrusted(doc());
  // Monaco resolves the focused item, then (details pane open) reads its documentation in the list's label for a screen
  // reader (suggestWidget.js getAriaLabel), raw: a table read as "| Column | Type |…" (OPEN-ITEMS 2026-12-08 (2)). With
  // a screen reader on, plain text instead; the pane shows it as text.
  if (item.documentation && typeof item.documentation !== "string" && screenReaderOn()) item.documentation = plainText(item.documentation.value);
  return item;
}

/** Whether the editor with text focus has Monaco's screen-reader mode on (accessibilitySupport, detected or set). */
function screenReaderOn(): boolean {
  const E = monaco.editor as Partial<typeof monaco.editor>;
  const option = E.EditorOption?.accessibilitySupport;
  const enabled = E.AccessibilitySupport?.Enabled;
  if (option === undefined || enabled === undefined) return false;
  const editor = monaco.editor.getEditors().find((e) => e.hasTextFocus());
  try {
    return typeof editor?.getOption === "function" && editor.getOption(option) === enabled;
  } catch {
    return false;
  }
}

function toMonaco(item: Tier1Item | CompletionItem, range: monaco.IRange | monaco.languages.CompletionItemRanges, tier: 1 | 2, usageScope?: [string, string]): monaco.languages.CompletionItem {
  const out = toMonacoItem(item, range, tier, usageScope);
  if ("resolveDocumentation" in item && item.resolveDocumentation && !item.documentation) lazyDocs.set(out, item.resolveDocumentation);
  return out;
}

function toMonacoItem(item: Tier1Item | CompletionItem, range: monaco.IRange | monaco.languages.CompletionItemRanges, tier: 1 | 2, usageScope?: [string, string]): monaco.languages.CompletionItem {
  return {
    // An object shows its bare name, its schema leading the description on the right (§9); `label` stays its identity.
    label: { label: ("display" in item && item.display) || item.label, description: item.detail ?? undefined },
    kind: kindMap[item.kind] ?? monaco.languages.CompletionItemKind.Text,
    detail: item.detail ?? undefined,
    documentation: item.documentation ? untrusted(item.documentation) : undefined,
    insertText: item.insertText ?? (item.kind === "keyword" ? keywordText(item.label) : item.label),
    insertTextRules: item.isSnippet ? monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet : undefined,
    sortText: item.sortText ?? (tier === 2 ? `5${item.label}` : undefined),
    filterText: "filterText" in item ? (item.filterText ?? undefined) : undefined,
    range,
    command: "action" in item && item.action === "pickColumns"
      ? { id: "querithm.pickColumns", title: "Pick columns…" }
      : { id: "querithm.noteUsage", title: "", arguments: ["usageKey" in item && item.usageKey ? item.usageKey : item.label, ...(usageScope ?? [])] },
  };
}

/** Dialects where `[x]` is a delimited name, so a typed `[` may start one (the completion trigger). */
export const BRACKET_NAMES: ReadonlySet<string> = new Set(["tsql", "sqlite"]);

/** Clauses whose next word is an object name: a list opened by typing a space there is wanted (`FROM |`). */
const SPACE_TRIGGER_CLAUSES = new Set(["from", "join", "update", "insertInto", "delete", "exec", "use"]);

/**
 * Clauses where a typed space opens the list where a value expression starts (`WHERE |`, `AND |`, `ON |`,
 * `ORDER BY |`, `SELECT a, |`): the columns of the tables in scope (owner report 2026-12-14). Not VALUES, EXEC
 * arguments or DECLARE: a literal or a new name goes there.
 */
const EXPRESSION_CLAUSES = new Set(["select", "where", "on", "having", "groupBy", "orderBy", "set", "insertColumns"]);

/**
 * A list opened by a typed space or comma with nothing typed yet is shown where an object name comes next (`FROM |`),
 * and, on a space, where a value expression starts (`WHERE |`, `AND |`, `SELECT a, |`; expressionStart.ts). After an
 * operand (`FROM t o |`, `WHERE a |`) a keyword or an operator comes next: no list. Such a list has no focused row
 * (`suggest.selectionMode: "never"`), so Enter still starts a new line; Ctrl+Space and typing a letter open the list
 * anywhere. `startsExpression` is asked last, and only then (it reads the tokens before the caret).
 */
export function wantsList(trigger: monaco.languages.CompletionContext | undefined, ctx: { clause: string; slot?: string; prefix: string; qualifier?: string; special?: { kind: string } }, startsExpression: () => boolean): boolean {
  if (!trigger || trigger.triggerKind !== monaco.languages.CompletionTriggerKind.TriggerCharacter) return true;
  if (trigger.triggerCharacter !== " " && trigger.triggerCharacter !== ",") return true;
  if (ctx.prefix || ctx.qualifier !== undefined) return true;
  // A context-breadth slot (`DROP VIEW |`, `COLLATE |`, `SET |`) has its own list; "none" is a new name.
  if (ctx.special) return ctx.special.kind !== "none";
  if (trigger.triggerCharacter !== " " || ctx.slot !== undefined) return false;
  if (SPACE_TRIGGER_CLAUSES.has(ctx.clause)) return true;
  return EXPRESSION_CLAUSES.has(ctx.clause) && startsExpression();
}

/** Merge key: one entry per name and kind family, so a column `Count` and the function COUNT both stay (§9). */
function mergeKey(kind: CompletionKind, label: string): string {
  const family = kind === "table" || kind === "view" || kind === "cte" || kind === "tempTable" || kind === "synonym" || kind === "tableFunction" ? "rel"
    : kind === "proc" || kind === "func" ? "call" : kind;
  return `${family}|${label.toLowerCase()}`;
}

/**
 * End of the name the cursor is in, so accepting replaces all of it (`Cust|omerId` → `CustomerId`, not
 * `CustomerIdomerId`). Inside an opened quote (`open` = `[`, `"` or a backtick) the name runs to its closing quote on
 * the same line, which is replaced too; without one, to the end of the word. `quotedEnd`: where the lexer's token of
 * that quoted name ends (-1: unknown, or not closed), so a doubled closing quote inside it (`[a]]b]`) stays in it (L8).
 */
export function wordEndAt(text: string, offset: number, open = "", quotedEnd = -1): number {
  if (open && quotedEnd >= offset && quotedEnd - offset <= 256) {
    let lineBreak = false;
    for (let e = offset; e < quotedEnd && !lineBreak; e++) lineBreak = text[e] === "\n" || text[e] === "\r";
    if (!lineBreak) return quotedEnd;
  } else if (open) {
    const close = closeQuoteOf(open);
    for (let e = offset; e < text.length && e - offset < 256; e++) {
      const c = text[e];
      if (c === "\n" || c === "\r") break;
      if (c === close) return e + 1;
    }
  }
  let end = offset;
  while (end < text.length && /[\p{L}\p{N}_$#@]/u.test(text[end])) end++;
  return end;
}

/**
 * The closed quoted name `t` the cursor (at `offset`) is in ends at a closing quote of its own. The lexer closes an
 * unclosed name at the next name's opening quote: `"Cust|, "Name"` lexes `"Cust, "` as one name, `[Cust|, [Name]` as
 * `[Cust, [Name]`. A bracketed name: not its own when a `[` lies between the cursor and the `]` (the next name's
 * opening). A `"…"` or `` `…` `` name: not its own when a name follows that quote glued (it opens one: `"Name"`) and a
 * list or statement sign, a space or an operator other than `-` lies between. A closed name may hold `-`, `(` or `,`
 * itself (`[E|-mail]`, `"e|-mail"`, `"e|(x)"`): those were taken for the sign of an unclosed one, and the item replaced
 * the name up to the cursor only (`[Email]-mail]`, OPEN-ITEMS 2026-12-08). `[Order| Details]` and `[a|]]b]` (a doubled
 * quote) end at their own.
 */
export function closesOwnName(text: string, offset: number, t: Token, dialect: Dialect): boolean {
  if (t.open || t.end - 1 <= offset) return true;
  if (t.end - offset > 256) return false; // as wordEndAt: a quote that far is not this name's
  const close = text[t.end - 1];
  const between = text.slice(offset, t.end - 1);
  if (close === "]") return !between.includes("[");
  // The closing quote opens the next name when a plain name is glued to it and the same quote follows that name
  // (`"Cust|, "Name"`, `"Cust|, upper("x")`), as wordSpanAt reads a leftover quote; otherwise it closes this one (a
  // keyword or `@` glued to it: `"Order| Details"AS"x"`, Oracle `"My| Table"@remote`).
  const code = getStream(text, dialect).code;
  const next = code[lastStartingBefore(code, t.end) + 1];
  if (!next || next.start !== t.end || next.kind !== "ident" || text[next.end] !== close) return true;
  for (let i = 0; i < between.length; i++) {
    const ch = between[i];
    // A doubled quote is the name's own character (`"a""b"`).
    if (ch === close && between[i + 1] === close) { i++; continue; }
    if (ch === close || ",;()+*/=<>|&!%^~'".includes(ch) || isSpace(ch.charCodeAt(0))) return false;
  }
  return true;
}

/**
 * Completion audit Phase 1 item 4: another database's index for a qualifier (`OtherDb.dbo.|`), loaded on first use; null
 * while it loads or when the load found nothing.
 */
function otherDatabaseOf(profileId: string): (database: string) => SchemaIndex | null {
  return (database) => {
    const store = useSnapshots.getState();
    // Every request: ensure() is a no-op while it is loaded or loading, and retries a failed load with its own backoff.
    store.ensure(profileId, database);
    const entry = store.entries[snapKey(profileId, database)];
    return entry?.index?.objects.length ? entry.index : null;
  };
}

/**
 * Completion audit M6: a T-SQL or MySQL / MariaDB `USE db` above the cursor that names another database than the tab's. Names then resolve
 * in that database: its cached snapshot, loaded on first use (none meanwhile — the tab's own objects would be wrong
 * there, and tier 2 answers from the sidecar's cache). A name the server's database list does not hold has no snapshot.
 * Undefined when nothing is switched.
 */
export function useSchemaAt(ctx: DocContext, text: string, offset: number): { database: string; schema: SchemaIndex | null } | undefined {
  if (!DIALECTS[ctx.dialect].useStatement || !ctx.profileId || !ctx.database || ctx.sessionId) return undefined;
  const named = useBefore(text, offset, ctx.dialect);
  if (!named || named.toLowerCase() === ctx.database.toLowerCase()) return undefined;
  const known = ctx.schema?.databases ?? [];
  const database = known.find((d) => d.toLowerCase() === named.toLowerCase());
  // No objects of its own meanwhile, but the server's database list stays (USE |, Other.dbo.|: review 2026-12-02).
  const empty = (db: string): SchemaIndex | null => (ctx.schema ? { ...ctx.schema, database: db, objects: [], byName: new Map(), byQualified: new Map(), byId: new Map(), schemas: [], fks: [] } : null);
  if (!database) return known.length ? { database: named, schema: empty(named) } : undefined;
  const store = useSnapshots.getState();
  store.ensure(ctx.profileId, database); // a no-op while loaded or loading; retries a failed load (its own backoff)
  const entry = store.entries[snapKey(ctx.profileId, database)];
  return { database, schema: entry?.index ?? empty(database) };
}

/** The schema a name at `offset` is read against: the database a USE above it chose (M6), the tab's otherwise. */
export function schemaAtOffset(ctx: DocContext, text: string, offset: number): SchemaIndex | null {
  const used = useSchemaAt(ctx, text, offset);
  return used ? used.schema : ctx.schema;
}

function provideCompletion(model: monaco.editor.ITextModel, position: monaco.Position, trigger?: monaco.languages.CompletionContext): monaco.languages.CompletionList {
  navigated.delete(model); // Monaco asks again: the list it shows next is focused anew anyway
  statusOnTop.delete(model); // set again below when this list holds the status row
  const ctx = docContext(model);
  if (!ctx) return { suggestions: [] };
  // MySQL under the server's ANSI_QUOTES: every token read for this list (tier 1, the quote and range checks below)
  // takes `"…"` for a name (lexer.ts withLexOptions); the default lexing otherwise, at no cost.
  return ctx.schema?.ansiQuotes
    ? withLexOptions({ ansiQuotes: true }, () => provideCompletionIn(model, position, trigger, ctx))
    : provideCompletionIn(model, position, trigger, ctx);
}

function provideCompletionIn(model: monaco.editor.ITextModel, position: monaco.Position, trigger: monaco.languages.CompletionContext | undefined, ctx: DocContext): monaco.languages.CompletionList {
  // No schema cached for a connected tab (never loaded, or the load failed): load it now, so the next request —
  // `incomplete: true` re-asks on every keystroke — has its tables. ensure() is a no-op while a load is in flight. An
  // index without objects counts as none: a failed answer builds an empty one (second audit review: the retry never ran).
  if (!ctx.schema?.objects.length && ctx.profileId) ensureTabSnapshot(useTabs.getState().tabs[ctx.tabId]);
  const t0 = performance.now();
  const offset = model.getOffsetAt(position);
  const text = model.getValue();
  const usage = usageScores(ctx.profileId, ctx.database);
  const scope: [string, string] | undefined = ctx.profileId && ctx.database ? [ctx.profileId, ctx.database] : undefined;
  const used = useSchemaAt(ctx, text, offset);
  const itemSchema = used ? used.schema : ctx.schema;
  const rowCounts = used ? undefined : rowCountsFor(ctx.schema, ctx.snapVersion, ctx.profileId, ctx.database, ctx.sessionId);
  const result = complete({ text, offset, dialect: ctx.dialect, engine: ctx.engine, schema: used ? used.schema : ctx.schema, usage, autoAlias: useSettings.getState().autoAlias, aliasMask: useSettings.getState().aliasMask, rowCounts,
    ...(ctx.profileId && !ctx.sessionId ? { otherDatabase: otherDatabaseOf(ctx.profileId) } : {}) });
  lastTier1Ms = performance.now() - t0;
  pushStat(completionStats.tier1, lastTier1Ms);
  if (result.context.inStringOrComment) {
    return inDollarBody(text, offset, ctx.dialect) ? dollarBodyCompletion(model, ctx, text, offset, position) : { suggestions: [] };
  }
  if (result.context.inNumber) return { suggestions: [] };
  // In a `$$` body the outer text holds the body as one string: its own text is read there (as tier 1 did).
  const startsExpression = () => {
    const b = result.context.body;
    return b ? expressionStartsAt(b.text, offset - b.base, ctx.dialect) : expressionStartsAt(text, offset, ctx.dialect);
  };
  if (!wantsList(trigger, result.context, startsExpression)) return { suggestions: [], incomplete: true };
  // In a routine body tier 2 answers `$1` and `"Quoted"`: the range must cover a typed `$` or opening `"` too. The body
  // tier 1 read (result.context.body) is the one used: no second slice of it per keystroke (R4).
  const read = result.context.body;
  const body = read ? { start: read.base, end: read.base + read.text.length } : dollarBody(text, offset, ctx.dialect);
  // An opened quote (`[Ord|`, `"Ord|`) is replaced with the item's fully quoted name, its closing quote included. In a
  // routine body it is read on the body's own tokens, as tier 1 reads it: the outer text holds the body as one string,
  // so no quote was seen there and `"Order|Arc"` became `"OrderArchive"Arc"` (M15).
  const region = read ? { text: read.text, offset: offset - read.base, base: read.base } : body ? sqlRegionAtOffset(text, offset, ctx.dialect) : { text, offset, base: 0 };
  const quoted = openQuoteToken(region.text, result.context.prefixStart - region.base, ctx.dialect);
  const open = quoted ? region.text[quoted.start] : "";
  const startOffset = open ? result.context.prefixStart - 1
    : body ? Math.min(result.context.prefixStart, dollarWordStart(text, offset, body.start, body.end, read?.text)) : result.context.prefixStart;
  const start = model.getPositionAt(startOffset);
  // A quoted name closed by the next name's opening quote (`"Cust|, "Name"` lexes `"Cust, "` as one name) is replaced
  // up to the word only: its "closing" quote is not its own (R3-4).
  const ownClose = !!quoted && !quoted.open && closesOwnName(region.text, region.offset, quoted, ctx.dialect);
  const wordEnd = quoted && !ownClose ? wordEndAt(text, offset) : wordEndAt(text, offset, open, ownClose ? quoted!.end + region.base : -1);
  const end = model.getPositionAt(wordEnd);
  const insert = new monaco.Range(start.lineNumber, start.column, position.lineNumber, position.column);
  const range = { insert, replace: new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column) };
  const baseKey = tier2Key(model, ctx, text, startOffset, wordEnd, Math.max(wordEnd, result.context.statementEnd));
  const merged = new Map<string, monaco.languages.CompletionItem>();
  // Tier 1 already matched (prefix, camel hump, substring) and ranked these items. Monaco sorts by its own fuzzy score
  // first and uses sortText only for ties, which put `ORDER BY` above `OrderId` for `ORD` and dropped `tblmenu` for
  // `menu`. A filter text that starts with what was typed gives every tier-1 item the same score, so tier 1's order
  // holds. (The text typed includes an opened quote: the range starts there.)
  const typed = text.slice(startOffset, offset);
  // Only a word tier 1 read (or an opened quote) goes in front: a `$` typed in a routine body (`RETURN $|`) is no part of
  // tier 1's word, and with it every keyword's filter text matched it, so the list kept them all and accepting one
  // removed the `$` (H12).
  const typedWord = result.context.prefix || open ? typed : "";
  // Tier-1 items built from a snapshot object: their description (schema, columns, rows) is kept over tier 2's.
  const described = new Set<string>();
  for (const i of result.items) {
    const item = toMonaco(i, range, 1, scope);
    if (typedWord) item.filterText = monacoFilterText(typedWord, i);
    const k = mergeKey(i.kind, i.label);
    merged.set(k, item);
    if (i.schemaObject) described.add(k);
  }
  // The sidecar sends at most TIER2_CAP items, those matching the word (CompletionFilter): a word no cached answer covers
  // asks again, and the newest answer at this place is shown meanwhile (lookupTier2).
  // A context-breadth slot is tier 1's alone: tier 2 reads none of them and would add expression items (functions,
  // columns) where only a date part, a hint or an object of one kind fits (completion audit Phase 1 item 5).
  const sp = result.context.special;
  const special = sp !== undefined && !(sp.kind === "objects" && sp.tier2);
  const { exact, stale } = special ? { exact: undefined, stale: undefined } : lookupTier2(baseKey, typed.toLowerCase());
  const t2 = exact ?? stale;
  const ask = !exact && !special;
  // Whether Monaco may have a row to show for the word before the answer asked for below: an older answer's items that do
  // not match the word (`v`'s 500 under `v_smoke`) are in `merged`, but Monaco filters them out and closes the list.
  const word = result.context.prefix;
  // The word Monaco filters on is the range's text: tier 1's word, or a `$` typed in a routine body that tier 1's word
  // leaves out (`RETURN $|`, L31): no keyword holds a `$`, so Monaco shows none of tier 1's items there.
  const shownWord = typedWord ? word : typed;
  let listed = shownWord === word ? result.items.length > 0 : result.items.some((i) => holdsInOrder(i.label, shownWord));
  if (t2) {
    // Merge by name and kind (§9). A name tier 1 already offers keeps tier 1's insert text, which follows the
    // dialect's quoting rules (a reserved word delimited, an alias as written); tier 2 refines the detail — except
    // for a table, view or routine, whose tier-1 description (schema, columns, rows) says more than tier 2's.
    for (const i of t2) {
      const k = mergeKey(i.kind, i.label);
      if (!listed) listed = holdsInOrder(i.label, shownWord);
      const prev = merged.get(k);
      if (prev && described.has(k)) continue;
      const next = toMonaco(i, range, 2, scope);
      if (open) next.filterText = open + (next.filterText ?? i.label);
      // An object only tier 2 lists (past tier 1's 500, or a context tier 1 does not read) looks like tier 1's rows.
      // Not after a typed qualifier: tier 2's bare name there belongs to that schema, not to the default one.
      // After a USE, tier 2's items are the other database's: described from its schema, never the tab's (review 2026-12-03).
      const o = !prev && itemSchema && result.context.qualifier === undefined ? objectForItem(itemSchema, i.kind, i.label) : undefined;
      if (o) {
        const description = objectDescription(o, rowCounts);
        next.label = { label: o.name, description };
        next.detail = description;
        next.filterText ??= i.label; // Monaco still filters on `schema.name`, as before
      }
      if (!prev && (typedWord || (!shownWord && i.kind === "column"))) {
        // An item only tier 2 offers, matching the word, is ranked like tier 1's (completion audit 2026-11-25, M17):
        // the same filter text scheme (so Monaco's fuzzy score is equal) and a sort key by how the word matches it, so
        // a prefix match no longer falls below every tier-1 substring match. Group 4: after tier 1's columns and
        // objects, before keywords. One that does not match (an older word's answer) keeps Monaco's own filtering.
        // A key column first (the sidecar's `pk`, OPEN-ITEMS 2026-12-14 (4)), with a word typed or not (`o.|`, a table
        // the snapshot does not hold yet), one named as typed before it, as tier 1 ranks its own (rank.ts keyRank).
        const bare = i.label.slice(i.label.lastIndexOf(".") + 1);
        const m = typedWord ? bestMatch(word, [i.label, bare]) : MATCH_PREFIX;
        if (m !== MATCH_NONE) {
          // The opened quote is in `typed` already (it was put before the label above too: `[Ord[OrdersArchive`).
          if (typedWord) next.filterText = typedWord + (open ? i.label : next.filterText ?? i.label);
          const exact = i.kind === "column" && !!word && m === MATCH_PREFIX && bare.length === word.length && bare.toLowerCase() === word.toLowerCase();
          next.sortText = sortText({ tier: 0, match: m, group: 4, pk: i.kind === "column" && i.pk === true, exact, usage: 0, order: 0, rest: word ? Math.max(0, i.label.length - word.length) : 0, label: i.label });
        }
      }
      const out = prev ? { ...prev, detail: next.detail ?? prev.detail, label: { label: (prev.label as monaco.languages.CompletionItemLabel).label, description: i.detail ?? (prev.label as monaco.languages.CompletionItemLabel).description } } : next;
      const lazy = prev && lazyDocs.get(prev);
      if (lazy) lazyDocs.set(out, lazy); // the merged copy keeps tier 1's documentation still to build
      merged.set(k, out);
    }
  }
  const answered = ask ? new Set(merged.keys()) : undefined; // without the snippets and the status row below
  // Library snippets only where a statement or an expression may start: never where a new name is typed (an alias
  // after AS, a column definition), in a context-breadth slot, or inside an opened quote, whose name they would replace
  // (completion audit, low).
  const nameSlot = result.context.slot === "alias" || result.context.slot === "name";
  const snippets = nameSlot || open || sp !== undefined ? [] : snippetSuggestions(ctx.dialect, text, result.context.prefixStart, offset, insert);
  for (const item of snippets) merged.set(`snippet:${item.filterText}`, item);
  const status = schemaStatusItem(ctx, result.context, text.slice(startOffset, offset), insert);
  if (status) {
    merged.set("status:", status);
    statusOnTop.add(model);
  }
  // Monaco shows no snippet that matches only in the middle of a word (`plfn` for `fn`).
  const showsSnippet = (s: monaco.languages.CompletionItem) => {
    const m = bestMatch(word, [s.filterText!]);
    return m === MATCH_PREFIX || m === MATCH_HUMP;
  };
  const shows = listed || !!status || snippets.some(showsSnippet);
  if (answered) scheduleTier2(model, ctx, text, offset, baseKey, answered, startOffset, shows);
  else if (exact) noteListed(ctx, baseKey, typed.toLowerCase(), shows);
  return { suggestions: [...merged.values()], incomplete: true };
}

const NAME_CLAUSES = new Set(["from", "join", "update", "insertInto", "delete", "exec", "insertColumns", "select", "where", "on", "set", "groupBy", "orderBy", "having"]);

/**
 * Why no table or column is listed, as the list's first row: the schema is still loading, failed to load, or the
 * server is disconnected. Accepting it changes nothing. Shown only where names belong, and only before a word is typed:
 * with one, Monaco would rank it over an exact keyword (its filter text had to be the word), so Ctrl+Space then Enter
 * after `FRO` would take this row, not FROM, and a disconnected tab would open a list at every word (review 2026-12-15).
 */
function schemaStatusItem(ctx: DocContext, c: { clause: string; slot?: string }, typed: string, range: monaco.IRange): monaco.languages.CompletionItem | null {
  // Shown until names are there: an index without objects (a first refresh still running, a read that failed with
  // nothing cached) says nothing by itself (completion audit M21).
  if (typed || ctx.schema?.objects.length || !NAME_CLAUSES.has(c.clause) || c.slot === "alias" || c.slot === "name") return null;
  const tab = useTabs.getState().tabs[ctx.tabId];
  if (!tab?.profileId) return null;
  let label: string;
  let detail: string;
  if (isDisconnected(tab.profileId)) { label = "Not connected"; detail = "connect to list tables and columns"; }
  else {
    const entry = tabSnapshot(tab);
    if (!tabScope(tab)) return null; // no database picked: nothing to load
    // Read, and the database has no objects; or a session's own view before its first run (nothing to read yet, D0d).
    // (Stale with a refresh stored: read and empty, then changed by a transaction still open.)
    if (entry?.index && (entry.status === "fresh" || (entry.status === "stale" && entry.snapshot?.refreshedAt != null) || (entry.status === "empty" && entry.sessionId))) return null;
    // A load or refresh running says loading, whatever failed before it (M18).
    if (entry && entry.status !== "loading" && entry.status !== "refreshing" && (entry.failedAt || entry.status === "error")) {
      label = "Schema not loaded";
      detail = willRetry(entry) ? "the load failed; retrying" : "the load failed; refresh the database to try again";
    }
    else { label = "Loading schema…"; detail = "tables and columns appear when it arrives"; }
  }
  return {
    // Not Text: the editors set `suggest.showWords: false` (editors.ts), which drops every item of that kind, so the row
    // never showed (found by smoke-ui, 2026-12-15).
    label: { label, description: detail }, kind: monaco.languages.CompletionItemKind.Issue, detail,
    insertText: "", filterText: label, sortText: "!", range,
  };
}

/** The cursor is inside a `$tag$ … $tag$` body: the only string a PL/pgSQL tier 2 can answer for ('…' and comments never). */
export function inDollarBody(text: string, offset: number, dialect: Dialect): boolean {
  return dollarBodyStart(text, offset, dialect) >= 0;
}

/** Offset just after the opening `$tag$` of the body holding the cursor, or -1 outside one (or without such bodies). */
function dollarBodyStart(text: string, offset: number, dialect: Dialect): number {
  return dollarBody(text, offset, dialect)?.start ?? -1;
}

/** The body holding the cursor: after its opening `$tag$` up to its closing one (the text's end while it is open). */
function dollarBody(text: string, offset: number, dialect: Dialect): { start: number; end: number } | undefined {
  if (!DIALECTS[dialect].dollarQuotedBodies) return undefined;
  const code = getStream(text, dialect).code;
  const t = code[lastStartingBefore(code, offset)];
  if (!t || t.kind !== "string" || !t.tag) return undefined;
  const start = t.start + t.tag, end = t.open ? t.end : t.end - t.tag;
  return offset >= start && offset <= end ? { start, end } : undefined;
}

/**
 * Tier 1 reads a PostgreSQL dollar-quoted body as a string; whether it is code (DO / AS $$ … $$) the sidecar's tier 2
 * decides, and it answers nothing for a real string. So the cursor's word is completed from tier 2 alone (§9).
 */
function dollarBodyCompletion(model: monaco.editor.ITextModel, ctx: DocContext, text: string, offset: number, position: monaco.Position): monaco.languages.CompletionList {
  const body = dollarBody(text, offset, ctx.dialect) ?? { start: 0, end: text.length };
  const start = dollarWordStart(text, offset, body.start, body.end);
  const from = model.getPositionAt(start);
  const range = new monaco.Range(from.lineNumber, from.column, position.lineNumber, position.column);
  // The rest of the body after the word is in the key as a statement's rest is outside one (M15): tier 1 cannot tell
  // where the body's statement ends here.
  const wordEnd = wordEndAt(text, offset);
  const key = tier2Key(model, ctx, text, start, wordEnd, Math.max(wordEnd, body.end));
  const typed = text.slice(start, offset);
  const { exact, stale } = lookupTier2(key, typed.toLowerCase());
  const t2 = exact ?? stale;
  // Whether Monaco shows a row before the answer asked for: an older answer's item that holds the word (L31). Said
  // "nothing" before, so accepting such a row while the request was out let its answer open the list again.
  const listed = !!t2?.some((i) => holdsInOrder(i.label, typed));
  if (!exact) scheduleTier2(model, ctx, text, offset, key, new Set(), start, listed);
  else noteListed(ctx, key, typed.toLowerCase(), listed);
  return { suggestions: t2 ? t2.map((i) => toMonaco(i, range, 2)) : [], incomplete: true };
}

/**
 * Start of the PostgreSQL token being typed at `offset` inside a routine body, so the completion replaces it whole:
 * an identifier (Unicode letters included), a positional parameter (`$`, `$1`) or an unterminated quoted identifier (`"Li`).
 */
export function dollarWordStart(text: string, offset: number, bodyStart = 0, bodyEnd = text.length, bodyText?: string): number {
  // The body's tokens, PostgreSQL's lexer, from the body's start: a `"` inside '…' or a comment is no opened name
  // (counting quotes on the line put the word's start inside a string literal — completion audit, low), and a line
  // that begins inside a string or comment opened on an earlier line is read as one (lexing from the line start took
  // `second'; PERFORM v_x` for a string, so the range was empty — second audit review). The stream is the cached one
  // tier 1 lexes for the same body (scanBody); `bodyText`, that body's own string, is a cache hit without a compare.
  const { code, comments } = getStream(bodyText ?? text.slice(bodyStart, Math.max(offset, Math.min(bodyEnd, text.length))), "pg");
  const rel = offset - bodyStart;
  const c = comments[lastStartingBefore(comments, rel)];
  if (c && rel <= c.end) return offset; // in a comment, or right after one
  const t = code[lastStartingBefore(code, rel)];
  if (!t || rel > t.end) return offset;
  switch (t.kind) {
    case "qident": return t.open || t.end > rel ? bodyStart + t.start : offset; // `"Li`, still open at the cursor
    case "ident": case "keyword": case "param": return bodyStart + t.start; // a name, `$1` (up to the cursor)
    // `$` alone: a parameter being typed, unless it closes a dollar-quote tag (`$$`, `$fn$`).
    case "operator": return t.value === "$" ? bodyStart + t.start : offset;
    default: return offset;
  }
}

/**
 * Library snippets for the tab's dialect (Phase A3), matched by prefix while a word is typed — never after a qualifier
 * (`o.|`). Bodies use Monaco snippet syntax (`${1:name}`). The library loads on first use.
 */
export function snippetSuggestions(dialect: Dialect, text: string, wordStart: number, offset: number, range: monaco.IRange): monaco.languages.CompletionItem[] {
  const lib = useSnippets.getState();
  if (!lib.loaded) void lib.load();
  if (offset <= wordStart || text[wordStart - 1] === ".") return [];
  return snippetsFor(lib.snippets, dialect).map((s) => ({
    label: { label: s.prefix, description: s.title },
    kind: monaco.languages.CompletionItemKind.Snippet,
    detail: s.builtIn ? `${s.title} (built-in snippet)` : `${s.title} (snippet)`,
    documentation: { value: "```sql\n" + s.body + "\n```" },
    insertText: s.body,
    insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
    sortText: `9${s.prefix}`,
    filterText: s.prefix,
    range,
  }));
}

function provideHover(model: monaco.editor.ITextModel, position: monaco.Position): monaco.languages.Hover | null {
  const ctx = docContext(model);
  if (!ctx) return null;
  const offset = model.getOffsetAt(position);
  const text = model.getValue();
  const used = useSchemaAt(ctx, text, offset); // M6: a USE above the hovered name
  const schema = used ? used.schema : ctx.schema;
  const r = resolveObjectAt(text, offset, ctx.dialect, schema);
  if (!r) return null;
  const lines: string[] = [];
  if (r.column) {
    const col = r.column.table.columns?.find((c) => c.name.toLowerCase() === r.column!.name.toLowerCase());
    if (!col) return null;
    const t = r.column.table;
    lines.push(...columnLines(`${t.schema}.${t.name}.${col.name}`, col, fkReference(schema, t.id, col.name)));
  } else if (r.object) {
    const o = r.object;
    lines.push(objectHeader(o), ...commentLine(o.comment));
    if (o.params?.length) {
      lines.push(mdFence("sql", o.params.map(paramText).join(",\n") + (o.returnType ? `\nRETURNS ${oneLine(o.returnType)}` : "")));
    } else if (o.returnType && o.kind !== "type") lines.push(`returns ${mdCode(o.returnType)}`);
    lines.push(...objectExtras(o));
    if (o.columns?.length) lines.push(...columnsTable(o.columns));
  } else if (r.variable) {
    return null;
  }
  // Untrusted markdown: no command links, no raw HTML (L10); the names in it are escaped above.
  return { contents: lines.map((value) => ({ value, isTrusted: false, supportHtml: false })) };
}

// ---- diagnostics (debounced 300 ms) ----
const diagTimers = new Map<string, ReturnType<typeof setTimeout>>();
/**
 * N-W2 / M15: model key → the model version and language the markers on it were last computed for. Diagnostics read
 * only the text and the dialect (`lang.diagnostics` takes nothing else), so an editor switching back to a model in that
 * same state does not send the whole text again. An edit bumps the version and an engine switch changes the language,
 * so both still re-check; a failed request records nothing.
 */
const lastDiagnosed = new Map<string, string>();
const diagKey = (model: monaco.editor.ITextModel) => `${model.getVersionId()}|${model.getLanguageId()}`;

/** Test hook: whether markers for `tabId` are current for `model`. */
export function diagnosedFor(tabId: string, model: monaco.editor.ITextModel): boolean {
  return lastDiagnosed.get(tabId) === diagKey(model);
}

function scheduleDiagnostics(tabId: string, model: monaco.editor.ITextModel, skipIfCurrent = false) {
  if (skipIfCurrent && !diagTimers.has(tabId) && lastDiagnosed.get(tabId) === diagKey(model)) return;
  clearTimeout(diagTimers.get(tabId));
  diagTimers.set(
    tabId,
    setTimeout(async () => {
      diagTimers.delete(tabId);
      if (model.isDisposed()) return;
      const key = diagKey(model);
      const dialect = dialectOfLanguage(model.getLanguageId());
      if (!dialect || !DIALECTS[dialect].serverDiagnostics) {
        monaco.editor.setModelMarkers(model, "querithm", []);
        lastDiagnosed.set(tabId, key);
        return;
      }
      try {
        const diags = await rpc("lang.diagnostics", { docId: tabId, text: model.getValue(), dialect });
        if (model.isDisposed() || diagKey(model) !== key) return;
        lastDiagnosed.set(tabId, key);
        monaco.editor.setModelMarkers(
          model,
          "querithm",
          diags.map((d) => ({
            startLineNumber: d.line, startColumn: d.column, endLineNumber: d.endLine, endColumn: d.endColumn, message: d.message,
            severity: d.severity === "error" ? monaco.MarkerSeverity.Error : d.severity === "warning" ? monaco.MarkerSeverity.Warning : monaco.MarkerSeverity.Info,
            source: "ScriptDom",
          })),
        );
      } catch {
        /* sidecar unavailable */
      }
    }, 300),
  );
}

/** Formats with the bundled sql-formatter in one of its languages (no network, no sidecar). */
async function formatLocally(text: string, language: "postgresql" | "sqlite" | "mysql" | "duckdb" | "plsql" | "clickhouse"): Promise<{ text: string; error?: string | null }> {
  const s = useSettings.getState();
  try {
    const { format } = await import("sql-formatter");
    const one = (sql: string) => format(sql, {
      language, keywordCase: s.keywordCase === "preserve" ? "preserve" : s.keywordCase, tabWidth: s.indentSize,
      logicalOperatorNewline: "before",
    });
    // Oracle: statement by statement, so / lines, PL/SQL units and SQL*Plus lines survive (oracleFormat.ts).
    if (language === "plsql") return formatOracleScript(text, one);
    return { text: one(text) };
  } catch (e) {
    return { text, error: e instanceof Error ? e.message : String(e) };
  }
}

/** Formats SQL: T-SQL in the sidecar (ScriptDom); PostgreSQL, SQLite, MySQL, DuckDB, Oracle and ClickHouse with the bundled sql-formatter. */
export async function formatText(text: string, dialect: Dialect): Promise<{ text: string; error?: string | null }> {
  const s = useSettings.getState();
  switch (dialect) {
    case "pg":
    case "cockroachDb":
      return formatLocally(text, "postgresql");
    case "sqlite": return formatLocally(text, "sqlite");
    case "mySql": return formatLocally(text, "mysql");
    case "duckDb": return formatLocally(text, "duckdb");
    // Oracle: sql-formatter's PL/SQL language on each SQL statement; PL/SQL units and / lines as written (D4 S06).
    case "oracle": return formatLocally(text, "plsql");
    case "clickHouse": return formatLocally(text, "clickhouse");
    case "tsql":
      return rpc("lang.format", {
        text, dialect, options: { keywordCase: s.keywordCase, indentSize: s.indentSize, leadingCommas: s.leadingCommas, newlineBeforeJoin: s.newlineBeforeJoin },
      });
    default:
      return assertNever(dialect);
  }
}

let installed = false;

export function installProviders() {
  if (installed) return;
  installed = true;
  monaco.editor.registerCommand("querithm.noteUsage", (_accessor, item: string, profileId?: string, database?: string) => noteUsage(item, profileId, database));
  // Completion audit Phase 1 item 8: "Pick columns…" in the completion list opens the picker on the editor it was accepted in.
  monaco.editor.registerCommand("querithm.pickColumns", () => {
    const ed = focusedEditor(); // now: focus may move while the chunk loads
    void import("./editorActions").then((m) => m.pickColumnsIn(ed, { replaceWord: true })).catch((e: unknown) => {
      void import("../store/ui").then(({ toast }) => toast("error", `Pick columns failed: ${e instanceof Error ? e.message : String(e)}`));
    });
  });
  // Any editor with text focus: the rule is global, and an editor outside the groups (a dialog's) has lists too.
  monaco.editor.registerCommand(TAB_ACCEPTS_TOP_ROW.command, () =>
    acceptTopSuggestion(monaco.editor.getEditors().find((e) => e.hasTextFocus()) ?? focusedEditor()));
  monaco.editor.addKeybindingRule({ keybinding: monaco.KeyCode.Tab, ...TAB_ACCEPTS_TOP_ROW });
  // Uses still waiting for their batch are written before the window goes.
  if (typeof window !== "undefined") window.addEventListener("beforeunload", () => void flushUsage({ atQuit: true }));
  // A schema that arrives (or fails) while the list is open replaces the "Loading schema…" row with the real names;
  // row counts arriving add themselves to the open list's table items.
  const refreshOpenLists = () => {
    for (const editor of monaco.editor.getEditors()) {
      if (suggestWidgetVisible(editor) && mayRefresh(editor)) refreshSuggest(editor, "schema");
    }
  };
  useSnapshots.subscribe((s, prev) => { if (s.entries !== prev.entries) refreshOpenLists(); });
  onRowCounts(refreshOpenLists);
  // CTE names and schema prefixes (App Themes §5.3); answers only while semantic colours are switched on.
  installSemanticTokens(DIALECT_LIST.map((d) => DIALECTS[d].language), docContext);
  for (const d of DIALECT_LIST) {
    const lang = DIALECTS[d].language;
    monaco.languages.registerCompletionItemProvider(lang, {
      // `[` opens a bracketed name only where `[x]` is one (SQL Server, SQLite): elsewhere it is an array subscript or a
      // JSON path (`arr[1]`), and a list opened there took the next Enter (completion audit 2026-11-25, H8).
      triggerCharacters: BRACKET_NAMES.has(d) ? [".", " ", "@", "(", ",", "["] : [".", " ", "@", "(", ","],
      provideCompletionItems: (model, position, context) => provideCompletion(model, position, context),
      resolveCompletionItem: (item) => resolveCompletionItem(item),
    });
    monaco.languages.registerHoverProvider(lang, { provideHover: (model, position) => provideHover(model, position) });
    monaco.languages.registerFoldingRangeProvider(lang, {
      async provideFoldingRanges(model) {
        const ctx = docContext(model);
        if (!ctx) return [];
        try {
          const ranges = await rpc("lang.folding", { docId: ctx.docId ?? ctx.tabId, text: model.getValue(), dialect: ctx.dialect });
          return ranges.map((r) => ({
            start: r.startLine, end: r.endLine,
            kind: r.kind === "comment" ? monaco.languages.FoldingRangeKind.Comment : r.kind === "region" ? monaco.languages.FoldingRangeKind.Region : undefined,
          }));
        } catch {
          return [];
        }
      },
    });
    monaco.languages.registerDocumentFormattingEditProvider(lang, {
      async provideDocumentFormattingEdits(model) {
        const ctx = docContext(model);
        if (!ctx) return [];
        const r = await formatText(model.getValue(), ctx.dialect);
        if (r.error) {
          const { toast } = await import("../store/ui");
          toast("warn", r.error);
          return [];
        }
        return [{ range: model.getFullModelRange(), text: r.text }];
      },
    });
    monaco.languages.registerDocumentRangeFormattingEditProvider(lang, {
      async provideDocumentRangeFormattingEdits(model, range) {
        const ctx = docContext(model);
        if (!ctx) return [];
        const r = await formatText(model.getValueInRange(range), ctx.dialect);
        return r.error ? [] : [{ range, text: r.text }];
      },
    });
    monaco.languages.registerDocumentHighlightProvider(lang, {
      provideDocumentHighlights(model, position) {
        const ctx = docContext(model);
        const dialect = ctx?.dialect ?? dialectForLanguage(lang);
        const text = model.getValue();
        const region = sqlRegionAtOffset(text, model.getOffsetAt(position), dialect);
        const offset = region.offset;
        const stream = getStream(region.text, dialect);
        const T = stream.code;
        const idx = lastStartingBefore(T, offset + 1);
        if (idx < 0) return [];
        const cur = T[idx];
        if (offset < cur.start || offset > cur.end) return [];
        if (cur.kind !== "ident" && cur.kind !== "qident" && cur.kind !== "variable" && cur.kind !== "param") {
          return [];
        }
        // Folding dialects: a name's key is its catalog spelling (a quoted name exact); otherwise names match case-insensitively.
        const folds = DIALECTS[dialect].identifierFold !== null;
        const nameKey = (t: typeof cur) => folds && (t.kind === "ident" || t.kind === "qident") ? foldIdentifier(t.value, t.kind === "qident", dialect) : t.value.toLowerCase();
        const target = nameKey(cur);
        const highlights: monaco.languages.DocumentHighlight[] = [];
        for (const t of T) {
          if (t.kind === "ident" || t.kind === "qident" || t.kind === "variable" || t.kind === "param") {
            if (nameKey(t) === target) {
              const start = model.getPositionAt(t.start + region.base);
              const end = model.getPositionAt(t.end + region.base);
              highlights.push({
                range: new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column),
                kind: monaco.languages.DocumentHighlightKind.Text,
              });
            }
          }
        }
        return highlights;
      },
    });
    monaco.languages.registerCodeActionProvider(lang, {
      provideCodeActions(model, range) {
        const ctx = docContext(model);
        if (!ctx) return { actions: [], dispose() {} };
        const text = model.getValue();
        const offset = model.getOffsetAt({ lineNumber: range.startLineNumber, column: range.startColumn });
        const exp = expandWildcardAtOffset(text, offset, ctx.dialect, schemaAtOffset(ctx, text, offset));
        if (!exp) return { actions: [], dispose() {} };
        const start = model.getPositionAt(exp.start);
        const end = model.getPositionAt(exp.end);
        const editRange = new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column);
        const versionId = model.getVersionId();
        const actions: monaco.languages.CodeAction[] = [
          {
            title: "Expand '*' to column list",
            kind: "refactor.rewrite",
            edit: { edits: [{ resource: model.uri, textEdit: { range: editRange, text: exp.text }, versionId }] },
          },
        ];
        // Completion audit Phase 1 item 8: every `*` of the script, in one edit — offered only on a `*` that expands, so
        // the whole script is read only then, never on every cursor move.
        const all = expandAllWildcards(text, ctx.dialect, (at) => schemaAtOffset(ctx, text, at));
        if (all.length > 1) {
          actions.push({
            title: `Expand every '*' in the script (${all.length})`,
            kind: "refactor.rewrite",
            edit: {
              edits: all.map((x) => {
                const s = model.getPositionAt(x.start);
                const e = model.getPositionAt(x.end);
                return { resource: model.uri, textEdit: { range: new monaco.Range(s.lineNumber, s.column, e.lineNumber, e.column), text: x.text }, versionId };
              }),
            },
          });
        }
        return { actions, dispose() {} };
      },
    });
    monaco.languages.registerSignatureHelpProvider(lang, {
      signatureHelpTriggerCharacters: ["(", ",", " "],
      signatureHelpRetriggerCharacters: [","],
      async provideSignatureHelp(model, position, token) {
        const ctx = docContext(model);
        if (!ctx) return null;
        if (token?.isCancellationRequested) return null;
        const version = model.getVersionId();
        const offset = model.getOffsetAt(position);
        const text = model.getValue();

        const used = useSchemaAt(ctx, text, offset); // M6: a USE above the cursor
        const t1 = tier1SignatureHelp(text, offset, ctx.dialect, used ? used.schema : ctx.schema);

        if (t1) {
          return {
            value: {
              signatures: [
                {
                  label: t1.label,
                  documentation: t1.documentation,
                  parameters: t1.parameters,
                },
              ],
              activeSignature: 0,
              activeParameter: t1.activeParameter,
            },
            dispose() {},
          };
        }

        try {
          const help = await rpc("lang.signature", {
            docId: ctx.docId ?? ctx.tabId, text, offset, dialect: ctx.dialect,
            profileId: ctx.profileId ?? null, database: ctx.database ?? null, ...(ctx.sessionId ? { sessionId: ctx.sessionId } : {}),
            ...schemaParam(ctx.profileId),
          });
          if (token?.isCancellationRequested || model.getVersionId() !== version) return null;
          if (help.signatures?.length) {
            return {
              value: {
                signatures: help.signatures.map((s) => ({
                  label: s.label, documentation: s.documentation ?? undefined,
                  parameters: s.parameters.map((p) => ({ label: p.label, documentation: p.documentation ?? undefined })),
                })),
                activeSignature: help.activeSignature,
                activeParameter: help.activeParameter,
              },
              dispose() {},
            };
          }
        } catch {
          /* sidecar unavailable */
        }
        return null;
      },
    });
  }
  onModelContent((tabId, model) => scheduleDiagnostics(tabId, model));
  // M12: the sidecar keeps each document's parse and tokens by docId (the model key); a model that goes away is
  // forgotten there at once instead of waiting for the cache bound. Best effort: a sidecar that is down has nothing cached.
  onModelDisposed((key) => {
    clearTimeout(diagTimers.get(key));
    diagTimers.delete(key);
    lastDiagnosed.delete(key);
    // M4: the token cache keeps the texts it lexed; drop those no open model still has (matched by length, cheap).
    const live = new Set<number>();
    for (const m of monaco.editor.getModels()) if (!m.isDisposed()) live.add(m.getValueLength());
    retainTokenStreams((n) => live.has(n));
    cancelTier2(key);
    rpc("lang.forget", { docId: key }).catch(() => {});
  });
  onEditorCreated((editor) => {
    installKeywordCaseOnType(editor);
    editor.onKeyDown((e) => {
      const model = editor.getModel();
      if (model && e.keyCode === monaco.KeyCode.Escape) escapes.set(model, escapesOf(model) + 1);
      if (model && isNavKey(e.keyCode) && suggestWidgetVisible(editor)) navigated.add(model);
    });
    const keyMod = monaco.KeyMod as typeof monaco.KeyMod | undefined;
    const chords =
      typeof keyMod?.chord === "function"
        ? {
            add: [keyMod.chord(keyMod.CtrlCmd | monaco.KeyCode.KeyK, keyMod.CtrlCmd | monaco.KeyCode.KeyC)],
            remove: [keyMod.chord(keyMod.CtrlCmd | monaco.KeyCode.KeyK, keyMod.CtrlCmd | monaco.KeyCode.KeyU)],
          }
        : undefined;
    addCommentMenu(editor, chords);

    const pairDecos = editor.createDecorationsCollection([]);
    let pairTimer: ReturnType<typeof setTimeout> | undefined;
    const updatePairs = (position: monaco.IPosition) => {
      const model = editor.getModel();
      if (!model) {
        pairDecos.clear();
        return;
      }
      const ctx = docContext(model);
      const dialect = ctx?.dialect ?? dialectForLanguage(model.getLanguageId());
      const offset = model.getOffsetAt(position);
      const text = model.getValue();

      const insertMatch = findInsertMatchingHighlight(text, offset, dialect);
      if (insertMatch) {
        const spans = [insertMatch.col, ...insertMatch.vals];
        pairDecos.set(
          spans.map((s) => {
            const start = model.getPositionAt(s.start);
            const end = model.getPositionAt(s.end);
            return {
              range: new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column),
              options: { className: "q-insert-match" },
            };
          }),
        );
        return;
      }

      const syntaxPairs = findSyntaxPairHighlight(text, offset, dialect);
      if (syntaxPairs && syntaxPairs.length) {
        const decos = syntaxPairs.map((p) => {
          const start = model.getPositionAt(p.start);
          const end = model.getPositionAt(p.end);
          return {
            range: new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column),
            options: { className: "q-pair-match" },
          };
        });
        pairDecos.set(decos);
        return;
      }

      pairDecos.clear();
    };
    const cancelPairs = () => { clearTimeout(pairTimer); pairDecos.clear(); };
    editor.onDidChangeCursorPosition((e) => {
      clearTimeout(pairTimer);
      pairTimer = setTimeout(() => updatePairs(e.position), 75);
    });
    editor.onDidDispose(cancelPairs);

    editor.onDidChangeModel(() => {
      cancelPairs();
      const m = editor.getModel();
      const tabId = tabIdOfModel(m);
      if (m && tabId) scheduleDiagnostics(tabId, m, true);
    });
    // An engine switch changes the model's language without an edit: re-check so markers follow the new dialect.
    editor.onDidChangeModelLanguage?.(() => {
      const m = editor.getModel();
      const tabId = tabIdOfModel(m);
      if (m && tabId) scheduleDiagnostics(tabId, m, true);
    });
  });
}

export function lastTier1Latency() {
  return lastTier1Ms;
}
