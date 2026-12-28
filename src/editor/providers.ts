// Monaco providers (§9 Monaco wiring). Tier 1 answers synchronously; tier 2 (sidecar AST) refines in place.
import type { CompletionItem, CompletionKind, Dialect, Engine } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { applyKeywordCase, complete, keywordCaseEdit, identifierAt, resolveObjectAt, useBefore } from "./completion";
import type { CompletionResult, DeclaredJoin, SchemaIndex } from "./completion/types";
import { joinText, joinToRemember } from "./completion/joinAt";
import { rememberJoin } from "./rememberJoin";
import { readPending } from "./statementDetails";
import { detailsPending } from "../ipc/snapObject";
import { sqlRegionAtOffset } from "./completion/sqlRegion";
import { closeQuoteOf } from "./completion/complete";
import { escapeSnippetText } from "./completion/surround";
import { getStream, isNameChar, retainTokenStreams, tokenize, withLexOptions, type Token } from "./completion/lexer";
import {
  TIER2_CAP, asksTier2, covers, dollarBody, dollarWordStart, holdsInOrder, inDollarBody, listOpensAt, listRow, mergeKey, mergeTiers,
  GUESSES_ROW, guessesOnTop, offersSnippets, opensList, postfixRows, showsSnippet, snippetRows, tableColumns, triggerCharacters, wordEndAt, wordRange, type ListRow,
} from "./completion/list";
import { prefixHash, tailHash } from "./prefixHash";
import { lastStartingBefore } from "./completion/scanner";
import { expandAllWildcards, expandWildcardAtOffset } from "./expandWildcard";
import { findInsertMatchingHighlight, findSyntaxPairHighlight } from "./syntaxPairs";
import { tier1SignatureHelp } from "./signature";
import { addAction } from "./addAction";
import { addCommentEnter } from "./commentEnter";
import { addCommentMenu, isApplyingCommentEdit } from "./commentMenu";
import { SUGGEST_FOCUSED_KEY, SUGGEST_VISIBLE_KEY, retriggerOpenSuggest, suggestListManual, suggestRowFocused, suggestWidgetVisible } from "./monacoInternals";
import { installSemanticTokens } from "./semanticTokens";
import { installNameChecks } from "./nameChecks";
import { monaco } from "./monaco";
import { focusedEditor, modelOwner, onEditorCreated, onModelContent, onModelDisposed, overflowHostOf, tabIdOfModel } from "./editors";
import { editorShowing } from "./editorShowing";
import { useTabs } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { onColumnsFound } from "../store/columnSearch";
import { ensureTabSnapshot, loginSchemaOf, MAX_OTHER_DATABASES, otherDatabaseOf, otherDatabaseWaits, serverIndex, snapKey, tabScope, tabSnapshot, useSnapshots, willRetry, type SnapEntry } from "../store/snapshots";
import { isDisconnected } from "../store/connections";
import { useSettings } from "../store/settings";
import { snippetsFor, useSnippets } from "../snippets/snippetStore";
import { assertNever, DEFAULT_DIALECT, DIALECT_LIST, DIALECTS, dialectForLanguage, dialectOf, dialectOfLanguage, foldIdentifier, hasFields, sqlOnlyRefusal } from "../engines";
import { lineStart } from "./completion/clientLines";
import { CHANGED, clientLinesOf, delimitedParts, isLiteral, keptParts, sameLiterals, strayQuote } from "./formatParts";
import { columnLines, columnsTable, commentLine, mdCode, mdFence, notRead, objectExtras, objectHeader, oneLine, paramText, plainText } from "./hoverMarkdown";
import { escapeBlock, escapeForDisplay } from "../monitor/format";
import { fkReference, objectPath, sameSchema } from "./completion/schemaIndex";
import { flushUsage, recordUsage, usageScores } from "./usage";
import { onRowCounts, rowCountsFor } from "./rowCounts";

export { BRACKET_NAMES, closesOwnName, dollarWordStart, holdsInOrder, inDollarBody, wordEndAt } from "./completion/list";

const isNameToken = (t: Token) => t.kind === "ident" || t.kind === "qident" || t.kind === "variable" || t.kind === "param";

/** The name at `offset`, its end included: at `id|,` the token that starts there is the comma, and the name is the one before. */
function nameTokenAt(code: Token[], offset: number): Token | null {
  const idx = lastStartingBefore(code, offset + 1);
  for (const t of [code[idx], code[idx - 1]]) if (t && isNameToken(t) && offset >= t.start && offset <= t.end) return t;
  return null;
}

/** On the editor's element while an INSERT's column and its values are marked (tokens.css). */
export const INSERT_PAIR_ATTR = "data-q-insert-pair";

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
  return { tabId, ...(docId ? { docId } : {}), dialect, ...(profile?.engine && dialectOf(profile.engine) === dialect ? { engine: profile.engine } : {}), profileId: tab?.profileId, database: tab?.database, ...(sessionId ? { sessionId } : {}), ...(snap ? { snapVersion: snap.version } : {}), schema: snap?.index ?? (tab?.database ? null : serverIndex(tab?.profileId)) ?? null };
}

/** docContext for what reads the text as SQL: null for a dialect of commands too (`commandLines`). */
export function sqlContext(model: monaco.editor.ITextModel): DocContext | null {
  const ctx = docContext(model);
  return ctx && !DIALECTS[ctx.dialect].commandLines ? ctx : null;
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
/**
 * Per model: its debounce timer, the request in flight, and the newest request (an older answer is never cached over it).
 * A request in flight also serves the longer word typed meanwhile, so `listed` follows the keystrokes: whether the list
 * last provided for that word had rows to show before tier 2's answer.
 */
const tier2Timers = new Map<string, ReturnType<typeof setTimeout>>();
/** `latest`: the word typed by now; `waits`: postfix words are shown once the answer is in. */
const tier2Pending = new Map<string, { base: string; typed: string; latest: string; listed: boolean; waits: boolean }>();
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

/** Per model, the word whose last request the sidecar failed: what waits for its answer waits no longer. */
const tier2Failed = new Map<string, string>();
const wordKey = (base: string, typed: string) => `${base}\u001f${typed}`;

function cacheTier2(base: string, typed: string, items: CompletionItem[]) {
  const k = wordKey(base, typed);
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
    tier2Failed.delete(k);
  }
}

/** The editor showing the model where the user types (the compare's right side over the main editor while it has focus). */
function findEditor(model: monaco.editor.ITextModel) {
  return editorShowing(model);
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
 * A request in flight for a shorter form of `typed` at `base` serves this word too: it takes the word's `listed` (whether
 * the list provided for it had rows to show). True when there is one; scheduleTier2 then sends nothing. A word answered
 * from the cache calls this too (L32): the shorter word's request is still out, and with the older `listed` its answer
 * opened a list right after Tab accepted the cached word's row.
 */
function noteListed(ctx: DocContext, base: string, typed: string, listed: boolean, waits = false): boolean {
  const inFlight = tier2Pending.get(ctx.docId ?? ctx.tabId);
  if (!inFlight || inFlight.base !== base || !typed.startsWith(inFlight.typed)) return false;
  // `v` had keywords, `v_smoke` has none: Monaco closed that list by itself, so the answer may open one (mayOpen).
  inFlight.listed = listed;
  inFlight.waits = waits;
  inFlight.latest = typed;
  return true;
}

function scheduleTier2(model: monaco.editor.ITextModel, ctx: DocContext, text: string, offset: number, base: string, tier1Labels: Set<string>, wordStart = offset, listed = tier1Labels.size > 0, waits = false) {
  if (!useSettings.getState().tier2) return;
  const m = ctx.docId ?? ctx.tabId; // the model key (a notebook cell's own)
  // The text and the offset are sent as they are now, together: the word the sidecar filters on is the word the entry is
  // cached under (an offset from now with the text 120 ms later could point past a shortened document). `text` is the
  // keystroke's own model.getValue(): a second copy cost a full read, and prefixHash then compared the two whole (M18).
  const typed = text.slice(wordStart, offset).toLowerCase();
  // A request for a shorter form of this word covers it (unless its answer hits the cap: then the next keystroke asks).
  if (noteListed(ctx, base, typed, listed, waits)) return;
  const pending = { base, typed, latest: typed, listed, waits };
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
      tier2Failed.delete(m);
      // Done before re-triggering, so the list it opens can ask for a longer word this capped answer does not cover.
      if (tier2Pending.get(m) === pending) tier2Pending.delete(m);
      const editor = findEditor(model);
      // A capped answer re-triggers too: the word typed meanwhile may need its own request.
      // Postfix rows wait for the answer, whatever is in it (list.ts postfixRows).
      const changed = pending.waits || items.length >= TIER2_CAP || items.some((i) => !tier1Labels.has(mergeKey(i.kind, i.label)) || i.detail);
      // Replace the open popup's items in place (§9): re-trigger only while the user is still on the same word (the text
      // before it unchanged) — or, when tier 1 had nothing to show for the word as it is now (so no popup is open, or
      // Monaco closed it when its last item stopped matching), open it with tier 2's items.
      // A new list opens only while the cursor is still in that word and the user has not closed a list with Escape
      // since: a list opened on the next line (Enter typed meanwhile) or after Escape would take the next Enter.
      const curText = model.getValue();
      const sameWord = curText.length >= wordStart && prefixHash(model, curText, wordStart) === before;
      const mayOpen = () => !!editor && !pending.listed && (items.length > 0 || pending.waits) && editor.hasTextFocus()
        && escapesOf(model) === escapesBefore && cursorInWord(editor, model, wordStart, typed);
      if (editor && changed && sameWord && (suggestWidgetVisible(editor) ? mayRefresh(editor) : mayOpen())) refreshSuggest(editor, "tier2");
    } catch {
      // Tier 2 is best effort. The postfix words that waited for it are shown: once, the list asks again by itself.
      if (tier2Latest.get(m) !== seq || model.isDisposed()) return;
      tier2Failed.set(m, wordKey(base, pending.latest));
      const editor = findEditor(model);
      if (editor && pending.waits && editor.hasTextFocus() && escapesOf(model) === escapesBefore && cursorInWord(editor, model, wordStart, typed) && mayRefresh(editor)) refreshSuggest(editor, "tier2");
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
    const ctx = model && sqlContext(model);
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
/** The same for a large schema's objects, whose columns are read first (complete.ts Cand.later). */
const laterDocs = new WeakMap<monaco.languages.CompletionItem, () => Promise<string>>();

export function resolveCompletionItem(item: monaco.languages.CompletionItem): monaco.languages.CompletionItem {
  const doc = lazyDocs.get(item);
  if (doc && !item.documentation) item.documentation = untrusted(doc());
  // Monaco resolves the focused item, then (details pane open) reads its documentation in the list's label for a screen
  // reader (suggestWidget.js getAriaLabel), raw: a table read as "| Column | Type |…" (OPEN-ITEMS 2026-12-08 (2)). With
  // a screen reader on, plain text instead; the pane shows it as text.
  if (item.documentation && typeof item.documentation !== "string" && screenReaderOn()) item.documentation = plainText(item.documentation.value);
  return item;
}

/** resolveCompletionItem, after the read an item's documentation waits for. */
export function resolveItem(item: monaco.languages.CompletionItem): monaco.languages.CompletionItem | Promise<monaco.languages.CompletionItem> {
  const later = item.documentation ? undefined : laterDocs.get(item);
  return later ? later().then((text) => { item.documentation = untrusted(text); return resolveCompletionItem(item); }) : resolveCompletionItem(item);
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

/** The widths last set on each overflow host, so a list whose columns are as wide as the last one's writes nothing. */
const columnWidths = new WeakMap<HTMLElement, string>();

/**
 * Suggestion rows as a table: the name and type columns as wide as this answer's longest (list.ts tableColumns), as CSS
 * variables on the editor's overflow host, where its suggest list lives (tokens.css). Once per answer, never per row or
 * key; written only when the widths change, and the style change stays in that host.
 */
export function setTableColumns(editor: monaco.editor.ICodeEditor | null | undefined, rows: Iterable<ListRow>): void {
  const host = editor ? overflowHostOf(editor) : undefined;
  if (!host) return;
  const cols = tableColumns(rows);
  const key = cols ? `${cols.name}|${cols.type}` : "";
  if ((columnWidths.get(host) ?? "") === key) return;
  columnWidths.set(host, key);
  // An answer without cells takes the last one's widths away: they would cut its names (a CTE's untyped columns).
  if (!cols) {
    host.style.removeProperty("--q-sug-name-w");
    host.style.removeProperty("--q-sug-type-w");
    return;
  }
  host.style.setProperty("--q-sug-name-w", `${cols.name}ch`);
  host.style.setProperty("--q-sug-type-w", `${cols.type}ch`);
}

/** A routine's signature as it is shown: its names as in the list (S16). A parameter's label stays a part of the whole one, by which Monaco marks it. */
function signatureShown(s: { label: string; documentation?: string | null; parameters: { label: string; documentation?: string | null }[] }): monaco.languages.SignatureInformation {
  const documentation = (d: string | null | undefined) => (d ? escapeBlock(d) : undefined);
  return {
    label: escapeForDisplay(s.label), documentation: documentation(s.documentation),
    parameters: s.parameters.map((p) => ({ label: escapeForDisplay(p.label), documentation: documentation(p.documentation) })),
  };
}

function toMonaco(row: ListRow, range: monaco.IRange | monaco.languages.CompletionItemRanges, usageScope?: [string, string]): monaco.languages.CompletionItem {
  // Names of the server as they are shown (S16): an invisible or right-to-left character is written out, in the list only.
  const label = escapeForDisplay(row.label);
  const detail = row.detail && escapeForDisplay(row.detail);
  const out: monaco.languages.CompletionItem = {
    // labelDetail: a column's type or an object's kind, lined up after the name (tokens.css "Suggestion rows as a table").
    // With the setting off, the whole text at the right as before: Monaco would put the type against the name.
    label: row.asTable && !useSettings.getState().suggestTable ? { label, description: detail } : { label, detail: row.labelDetail && escapeForDisplay(row.labelDetail), description: row.description && escapeForDisplay(row.description) },
    kind: kindMap[row.kind] ?? monaco.languages.CompletionItemKind.Text,
    detail,
    documentation: row.documentation ? untrusted(row.documentation) : undefined,
    insertText: row.insertText,
    insertTextRules: row.isSnippet ? monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet | (row.keepWhitespace ? monaco.languages.CompletionItemInsertTextRule.KeepWhitespace : 0) : undefined,
    sortText: row.sortText,
    filterText: row.filterText ?? (label === row.label ? undefined : row.label), // found by the name as it is
    range,
    command: row.pickColumns
      ? { id: "querithm.pickColumns", title: "Pick columns…" }
      : { id: "querithm.noteUsage", title: "", arguments: [row.usageKey, ...(usageScope ?? [])] },
  };
  if (row.resolveDocumentation && !row.documentation) lazyDocs.set(out, row.resolveDocumentation);
  if (row.loadDocumentation && !row.documentation) laterDocs.set(out, row.loadDocumentation);
  return out;
}

/**
 * Completion audit M6: a T-SQL or MySQL / MariaDB `USE db` above the cursor that names another database than the tab's. Names then resolve
 * in that database: its cached snapshot, loaded on first use (none meanwhile — the tab's own objects would be wrong
 * there, and tier 2 answers from the sidecar's cache). A name the server's database list does not hold has no snapshot.
 * Undefined when nothing is switched. A tab with no database moves too where completion knows the server's (serverIndex).
 */
export function useSchemaAt(ctx: DocContext, text: string, offset: number): { database: string; schema: SchemaIndex | null } | undefined {
  if (!DIALECTS[ctx.dialect].useStatement || !ctx.profileId || !(ctx.database || ctx.schema) || ctx.sessionId) return undefined;
  const named = useBefore(text, offset, ctx.dialect);
  // MySQL / MariaDB with lower_case_table_names = 0: `USE Shop` is not the database shop (SchemaIndex.nameMatch).
  const same = (a: string, b: string) => (ctx.schema ? sameSchema(ctx.schema, a, b) : a.toLowerCase() === b.toLowerCase());
  if (!named || same(named, ctx.database ?? "")) return undefined;
  const known = ctx.schema?.databases ?? [];
  const database = known.find((d) => same(d, named));
  // No objects of its own meanwhile, but the server's database list stays (USE |, Other.dbo.|: review 2026-12-02).
  // Nor the way to the tab's own details, columns and joins (SchemaIndex.details, searchColumns, declaredJoins).
  const empty = (db: string): SchemaIndex | null => (ctx.schema ? { ...ctx.schema, details: undefined, searchColumns: undefined, declaredJoins: undefined, database: db, objects: [], byName: new Map(), byQualified: new Map(), byId: new Map(), schemas: [], fks: [] } : null);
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

/** The character whose typing asked for the list; undefined for a letter or Ctrl+Space. */
const typedTrigger = (trigger: monaco.languages.CompletionContext | undefined): string | undefined =>
  trigger?.triggerKind === monaco.languages.CompletionTriggerKind.TriggerCharacter ? trigger.triggerCharacter ?? "" : undefined;

/** list.ts opensList on Monaco's trigger. */
export const wantsList = (trigger: monaco.languages.CompletionContext | undefined, ctx: Parameters<typeof opensList>[1], startsExpression: () => boolean): boolean =>
  opensList(typedTrigger(trigger), ctx, startsExpression);

function provideCompletion(model: monaco.editor.ITextModel, position: monaco.Position, trigger?: monaco.languages.CompletionContext): monaco.languages.CompletionList {
  navigated.delete(model); // Monaco asks again: the list it shows next is focused anew anyway
  statusOnTop.delete(model); // set again below when this list holds the status row
  const ctx = sqlContext(model);
  if (!ctx) return { suggestions: [] };
  // MySQL under the server's ANSI_QUOTES: every token read for this list (tier 1, the quote and range checks below)
  // takes `"…"` for a name (lexer.ts withLexOptions); the default lexing otherwise, at no cost.
  return ctx.schema?.ansiQuotes
    ? withLexOptions({ ansiQuotes: true }, () => provideCompletionIn(model, position, trigger, ctx))
    : provideCompletionIn(model, position, trigger, ctx);
}

/** The list being built was asked for with Ctrl+Space. */
function manualList(model: monaco.editor.ITextModel): boolean {
  const editor = findEditor(model);
  return !!editor && suggestListManual(editor);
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
  const result = complete({ text, offset, dialect: ctx.dialect, engine: ctx.engine, schema: used ? used.schema : ctx.schema, usage, autoAlias: useSettings.getState().autoAlias, aliasMask: useSettings.getState().aliasMask, foreignColumns: useSettings.getState().foreignColumns, manual: manualList(model), rowCounts,
    ...(ctx.profileId && !ctx.sessionId ? { otherDatabase: otherDatabaseOf(ctx.profileId) } : {}) });
  lastTier1Ms = performance.now() - t0;
  pushStat(completionStats.tier1, lastTier1Ms);
  if (result.context.inStringOrComment) {
    return inDollarBody(text, offset, ctx.dialect) ? dollarBodyCompletion(model, ctx, text, offset, position) : { suggestions: [] };
  }
  if (result.context.inNumber) return { suggestions: [] };
  if (!listOpensAt(typedTrigger(trigger), result, text, offset, ctx.dialect)) return { suggestions: [], incomplete: true };
  const word = wordRange(text, offset, ctx.dialect, result.context);
  const start = model.getPositionAt(word.start);
  const end = model.getPositionAt(word.end);
  const insert = new monaco.Range(start.lineNumber, start.column, position.lineNumber, position.column);
  const range = { insert, replace: new monaco.Range(start.lineNumber, start.column, end.lineNumber, end.column) };
  const baseKey = tier2Key(model, ctx, text, word.start, word.end, Math.max(word.end, result.context.statementEnd));
  const typed = text.slice(word.start, offset);
  // The sidecar sends at most TIER2_CAP items, those matching the word (CompletionFilter): a word no cached answer covers
  // asks again, and the newest answer at this place is shown meanwhile (lookupTier2).
  const fromTier2 = asksTier2(result.context);
  const { exact, stale } = fromTier2 ? lookupTier2(baseKey, typed.toLowerCase()) : { exact: undefined, stale: undefined };
  const ask = !exact && fromTier2;
  const { rows, listed } = mergeTiers({ text, offset, result, range: word, tier2: exact ?? stale, schema: itemSchema, rowCounts, keywordText });
  setTableColumns(findEditor(model), rows.values());
  const merged = new Map<string, monaco.languages.CompletionItem>();
  // With several cursors Monaco writes one item's edits at each: the text before the first is not the others'.
  const oneCursor = (findEditor(model)?.getSelections()?.length ?? 1) < 2;
  const item = (row: ListRow, usageScope?: [string, string]): monaco.languages.CompletionItem => {
    // A column of another table, with the FROM or JOIN it needs: one edit where that follows the word, the cursor between
    // them; else a second edit further on. Monaco makes one undo step of both.
    if (row.adds) {
      const { at, text: added, here, also = [] } = row.adds;
      const put = (offset: number, text: string) => { const p = model.getPositionAt(offset); return { range: new monaco.Range(p.lineNumber, p.column, p.lineNumber, p.column), text }; };
      const edits = [...also.map((x) => put(x.at, x.text)), ...(here ? [] : [put(at, added)])];
      const out = toMonaco(here ? { ...row, isSnippet: true, insertText: `${escapeSnippetText(row.insertText)}$0${escapeSnippetText(added)}`, keepWhitespace: true } : row, range, usageScope);
      return edits.length ? { ...out, additionalTextEdits: edits } : out;
    }
    const out = toMonaco(row, range, usageScope);
    if (row.replaceFrom === undefined) return out;
    const from = model.getPositionAt(row.replaceFrom);
    return { ...out, additionalTextEdits: [{ range: new monaco.Range(from.lineNumber, from.column, start.lineNumber, start.column), text: "" }] };
  };
  for (const [k, row] of rows) if ((row.replaceFrom === undefined && !row.adds) || oneCursor) merged.set(k, item(row, scope));
  const answered = ask ? new Set(merged.keys()) : undefined; // without the snippets and the status row below
  const snippets = offersSnippets(result.context, word) ? librarySnippets(ctx.dialect, text, result.context.prefixStart, offset) : [];
  for (const row of snippets) merged.set(`snippet:${row.filterText}`, snippetItem(row, insert));
  const settings = useSettings.getState();
  // Tier 2's answer is here, or none comes.
  const answers = !ask || !settings.tier2 || tier2Failed.get(ctx.docId ?? ctx.tabId) === wordKey(baseKey, typed.toLowerCase());
  const words = settings.postfixCompletion && oneCursor ? postfixRows(result, ctx.dialect, keywordText) : [];
  const postfix = answers ? words : [];
  for (const row of postfix) merged.set(`postfix:${row.label}`, item(row));
  // Guesses alone, in a list that opened by itself: a row above them says so, and Tab takes none (statusOnTop).
  if (!manualList(model) && guessesOnTop([...rows.values(), ...snippets, ...postfix].filter((r) => !r.adds || oneCursor), typed)) {
    const K = monaco.languages.CompletionItemKind;
    merged.set("guesses:", { label: { ...GUESSES_ROW }, kind: K.Issue, detail: GUESSES_ROW.description, insertText: typed, filterText: typed, sortText: "!", range: insert });
    statusOnTop.add(model);
  }
  const status = schemaStatusItem(ctx, result.context, typed, insert);
  if (status) {
    merged.set("status:", status);
    statusOnTop.add(model);
  }
  // Another database the statement names is not read yet (completion Phase 2 C6): the list says so, above nothing else or
  // below the columns it does have. Monaco asks again when the schema arrives (refreshOpenLists).
  const others = typed || !ctx.profileId ? [] : otherDatabaseRows(ctx.profileId, result.unread ?? [], result.context, insert);
  if (others.length) {
    const named = [...merged.values()].some((i) => i.kind === monaco.languages.CompletionItemKind.Field);
    others.forEach((row, n) => merged.set(`status:${n}`, { ...row, sortText: named ? "~" : `!${n}` }));
    if (!named) statusOnTop.add(model);
  }
  // So is a large schema's table whose columns are not read yet (store/objectDetails.ts); tier 2 has them, so the row goes
  // once its answer lists some.
  const unreadRows = typed || exact?.some((i) => i.kind === "column") ? [] : detailRows(result, insert);
  if (unreadRows.length) {
    const named = [...merged.values()].some((i) => i.kind === monaco.languages.CompletionItemKind.Field) || (!!result.partial && result.items.some((i) => i.kind === "index"));
    unreadRows.forEach((row, n) => merged.set(`details:${n}`, { ...row, sortText: named ? "~" : `!${n}` }));
    if (!named) statusOnTop.add(model);
  }
  const shows = listed || !!status || others.length > 0 || unreadRows.length > 0 || postfix.length > 0 || snippets.some((s) => showsSnippet(s, result.context.prefix));
  if (answered) scheduleTier2(model, ctx, text, offset, baseKey, answered, word.start, shows, (!answers && words.length > 0) || !!result.searching);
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

/** Past this many databases not read yet, one row speaks for all of them. */
const OTHER_DATABASE_ROWS = 2;

/** Why a large schema's columns (parameters, indexes) are missing from the list: being read, or why they could not be. */
function detailRows({ pending = [], partial }: Pick<CompletionResult, "pending" | "partial">, range: monaco.IRange): monaco.languages.CompletionItem[] {
  const rows = pending.slice(0, OTHER_DATABASE_ROWS).map(({ name, what, error, gaveUp }) => error === undefined
    ? [`Reading the ${what} of ${name}…`, "they appear when they arrive"]
    : [`The ${what} of ${name} could not be read`, `${error.split(/[\r\n]/, 1)[0].slice(0, 160)} · ${gaveUp ? "refresh the database in the Explorer to try again" : "trying again"}`]);
  if (partial) rows.push(["Not every index is listed", "this schema is large: only the indexes of tables used so far are here; type the name of another one"]);
  return rows.map((texts) => texts.map(escapeForDisplay)).map(([label, detail]) => ({
    label: { label, description: detail }, kind: monaco.languages.CompletionItemKind.Issue, detail,
    insertText: "", filterText: label, sortText: "!", range,
  }));
}

/**
 * Why the columns of tables in other databases are missing from the list (completion Phase 2 C6): their schema is being
 * read, could not be read, does not fit (snapshots.ts MAX_OTHER_DATABASES), or holds nothing this login can see. Like
 * schemaStatusItem's row these insert nothing.
 */
function otherDatabaseRows(profileId: string, databases: readonly string[], c: { clause: string }, range: monaco.IRange): monaco.languages.CompletionItem[] {
  const what = ["from", "join", "update", "insertInto", "delete", "exec"].includes(c.clause) ? "Tables" : "Columns";
  const failed = (e: SnapEntry) => e.status !== "loading" && e.status !== "refreshing" && (!!e.failedAt || e.status === "error");
  const entry = (db: string) => useSnapshots.getState().entries[snapKey(profileId, db)];
  const row = (...texts: [string, string]): monaco.languages.CompletionItem => {
    const [label, detail] = texts.map(escapeForDisplay);
    return { label: { label, description: detail }, kind: monaco.languages.CompletionItemKind.Issue, detail, insertText: "", filterText: label, sortText: "!", range };
  };
  if (databases.length > OTHER_DATABASE_ROWS) {
    const bad = databases.filter((db) => { const e = entry(db); return !!e && failed(e); }).length;
    const full = databases.filter((db) => otherDatabaseWaits(profileId, db) === "full").length;
    const names = `${databases.slice(0, 5).join(", ")}${databases.length > 5 ? " …" : ""}`;
    return [row(`${what} of ${databases.length} databases are not here yet`, [names, bad ? `${bad} could not be read` : "", full ? `${full} past the ${MAX_OTHER_DATABASES} kept at a time` : ""].filter(Boolean).join(" · "))];
  }
  return databases.map((database) => {
    const e = entry(database);
    if (!e) {
      const waits = otherDatabaseWaits(profileId, database);
      if (waits === "full") return row(`${what} of ${database} are not read`, `${MAX_OTHER_DATABASES} other databases are in use; it is read a minute after a script stops naming one of them`);
      return row(`${what} of ${database} load after its schema is read`, waits === "session" ? "connect to the server to read it" : "waiting for another database's");
    }
    if (failed(e)) {
      const why = (e.error ?? "").split(/[\r\n]/, 1)[0].slice(0, 160);
      return row(`${what} of ${database} could not be read`, `${why ? `${why} · ` : ""}${willRetry(e) ? "trying again" : "refresh the database in the Explorer to try again"}`);
    }
    if (e.status === "fresh" || (e.status === "stale" && e.snapshot?.refreshedAt != null)) return row(`${database} has no tables this login can see`, "");
    return row(`${what} of ${database} load after its schema is read`, "reading it now");
  });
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
  // Its own column widths, as every answer: the last list's would cut these names and types (setTableColumns).
  const rows = (t2 ?? []).map((i) => listRow(i, 2, keywordText));
  setTableColumns(findEditor(model), rows);
  return { suggestions: rows.map((r) => toMonaco(r, range)), incomplete: true };
}

/** The library's snippets for the tab's dialect (list.ts snippetRows). The library loads on first use. */
function librarySnippets(dialect: Dialect, text: string, wordStart: number, offset: number): ListRow[] {
  const lib = useSnippets.getState();
  if (!lib.loaded) void lib.load();
  return snippetRows(snippetsFor(lib.snippets, dialect), text, wordStart, offset);
}

/** A library snippet counts no use and replaces only what was typed. */
const snippetItem = (row: ListRow, range: monaco.IRange): monaco.languages.CompletionItem => ({ ...toMonaco(row, range), command: undefined });

function provideHover(model: monaco.editor.ITextModel, position: monaco.Position): monaco.languages.Hover | null | Promise<monaco.languages.Hover | null> {
  const ctx = sqlContext(model);
  if (!ctx) return null;
  const offset = model.getOffsetAt(position);
  const text = model.getValue();
  const used = useSchemaAt(ctx, text, offset); // M6: a USE above the hovered name
  const schema = used ? used.schema : ctx.schema;
  // A large schema's tables: what the name is (a column of which one) and what it has are read first.
  const reading = readPending(text, [offset], ctx.dialect, () => schema);
  if (reading) return reading.then((error) => hoverOf(text, offset, ctx, schema, error));
  return hoverOf(text, offset, ctx, schema);
}

function hoverOf(text: string, offset: number, ctx: DocContext, schema: SchemaIndex | null, error?: string): monaco.languages.Hover | null {
  const r = resolveObjectAt(text, offset, ctx.dialect, schema);
  // A name nothing here has: maybe a column of the table that could not be read.
  if (!r) return error !== undefined && identifierAt(text, offset, ctx.dialect) ? { contents: [{ value: notRead(error), isTrusted: false, supportHtml: false }] } : null;
  const lines: string[] = [];
  if (r.column) {
    const col = r.column.table.columns?.find((c) => c.name === r.column!.name);
    if (!col) return null;
    const t = r.column.table, at = r.elsewhere ?? schema;
    lines.push(...columnLines(`${at ? objectPath(schema, at, t) : `${t.schema}.${t.name}`}.${col.name}`, col, fkReference(at, t.id, col.name)));
  } else if (r.object) {
    const o = r.object, fields = hasFields(o, ctx.engine);
    lines.push(objectHeader(o, fields), ...commentLine(o.comment));
    if (error !== undefined && detailsPending(o)) lines.push(notRead(error));
    if (o.params?.length) {
      lines.push(mdFence("sql", o.params.map(paramText).join(",\n") + (o.returnType ? `\nRETURNS ${oneLine(o.returnType)}` : "")));
    } else if (o.returnType && o.kind !== "type") lines.push(`returns ${mdCode(o.returnType)}`);
    lines.push(...objectExtras(o));
    if (o.columns?.length) lines.push(...columnsTable(o.columns, 25, fields));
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

const warn = async (reason: string) => (await import("../store/ui")).toast("warn", reason);

const STARTS_INSIDE = "The selection starts inside a comment or a string. Select whole statements to format them.";
const CUTS_NO_SQL = "The selection leaves out a part of a line or of rows that are no SQL. Select whole lines and statements to format them.";
const BESIDE_COMMENT = "What stands before the selection on its line may be a comment. Select whole lines to format them.";
const IN_DELIMITERS = "The selection stands between two DELIMITER lines, where Format leaves the text as it is. Select statements outside of them to format them.";
const HELD: Partial<Record<Token["kind"], string>> = { comment: "a comment", string: "a string", qident: "a quoted name" };

/**
 * Why the text from `from` to `to` cannot be laid out alone, or undefined. Read alone, its comments, strings and quoted names must
 * start and end where they do in the whole text: when the start of a comment stays behind, the rest of it would be code, and
 * between two strings the quotes would pair up the wrong way round. Below a line the lexer misreads, both may take a comment for
 * code: so a selection is refused too when the line before it, read alone, is a comment, and below a misplaced quote.
 */
function cutBySelection(text: string, from: number, to: number, dialect: Dialect): string | undefined {
  const region = sqlRegionAtOffset(text, from, dialect);
  let code = region.text, start = region.offset;
  const stray = code === text ? undefined : strayQuote(text, dialect, from, to);
  if (stray) return stray;
  // In a function's or DO block's `$$ … $$` the body is the text. Any other `$$ … $$` is a value.
  for (;;) {
    if (start + to - from > code.length) return STARTS_INSIDE; // out of a body
    const { code: T, comments } = getStream(code, dialect), at = start;
    const held = [T, comments].map((list) => list[lastStartingBefore(list, at)]).find((t) => t && isLiteral(t) && at < t.end);
    if (!held) break;
    const body = held.start + (held.tag ?? 0), end = held.open ? held.end : held.end - (held.tag ?? 0);
    if (held.data) return CUTS_NO_SQL;
    if (!isBody(T, held, dialect) || body > start || start + to - from > end) return STARTS_INSIDE;
    code = code.slice(body, end);
    start -= body;
  }
  if (!"\r\n".includes(text[from] ?? "\n")) {
    const { comments } = getStream(code, dialect), last = comments[lastStartingBefore(comments, start)];
    // From the start of the line, or from the end of a block comment that ends on it.
    const before = tokenize(code.slice(Math.max(lineStart(code, start), last && !last.line ? last.end : 0), start), dialect).at(-1);
    if (before?.kind === "comment" && (before.line || before.open)) return BESIDE_COMMENT;
  }
  const end = start + to - from, misplaced = strayQuote(code, dialect, start, end, text.slice(0, from - start));
  if (misplaced) return misplaced;
  const alone = code.slice(start, end), inside = (t: { start: number }) => t.start >= start && t.start < end;
  // Read alone it would have `;` for its delimiter, and `select 1//` would become a division.
  if (delimitedParts(code, dialect).some((p) => p.start < start && start < p.end)) return IN_DELIMITERS;
  const lines = clientLinesOf(code, dialect), aloneLines = new Set(clientLinesOf(alone, dialect).map((l) => l.start + start));
  if (lines.some((l) => (l.start < start && start < l.end) || (inside(l) && !aloneLines.has(l.start)))) return CUTS_NO_SQL;
  const there = tokenize(code, dialect).filter((t) => isLiteral(t) && inside(t)), here = tokenize(alone, dialect).filter(isLiteral);
  for (let i = 0; i < Math.max(there.length, here.length); i++) {
    const t = there[i], own = here[i];
    // What is there of a `--` comment, or of a client's line, is still one.
    const same = t && own && own.kind === t.kind && own.start + start === t.start && own.end + start === (t.line || t.cut ? Math.min(t.end, end) : t.end);
    if (!same) return t && t.end > end ? `The selection ends inside ${t.data ? "rows that are no SQL" : HELD[t.kind]}. Select whole statements to format them.` : CUTS_NO_SQL;
  }
  return undefined;
}

/** Whether the string is code: PostgreSQL's `AS $$ … $$`, `DO $$ … $$` and `DO LANGUAGE plpgsql $$ … $$`. */
function isBody(T: Token[], string: Token, dialect: Dialect): boolean {
  if (!string.tag || !DIALECTS[dialect].dollarQuotedBodies) return false;
  const i = T.indexOf(string), word = (back: number) => T[i - back]?.upper;
  return word(1) === "AS" || word(1) === "DO" || (word(2) === "LANGUAGE" && word(3) === "DO");
}

/** Formats SQL: T-SQL in the sidecar (ScriptDom); the others with the bundled sql-formatter. */
export async function formatText(text: string, dialect: Dialect): Promise<{ text: string; error?: string | null }> {
  const refusal = sqlOnlyRefusal("Format", dialect);
  if (refusal) return { text, error: refusal };
  const s = useSettings.getState();
  // sql-formatter takes a comment without an end for code. The other three say it themselves or leave the comment as it is.
  if (dialect !== "tsql" && dialect !== "oracle" && dialect !== "cql") {
    const last = getStream(text, dialect).comments.at(-1);
    if (last?.open && !keptParts(text, dialect).some((p) => p.start <= last.start && last.end <= p.end)) return { text, error: "The last comment has no end. Close it with */ to format the text." };
  }
  switch (dialect) {
    case "pg": case "cockroachDb": case "sqlite": case "mySql": case "duckDb": case "oracle": case "clickHouse": {
      const [lib, { formatLocally }] = await Promise.all([import("sql-formatter"), import("./localFormat")]);
      return formatLocally(text, dialect, { keywordCase: s.keywordCase, tabWidth: s.indentSize }, lib);
    }
    // sql-formatter with a dialect of ours, on stand-ins for what it cannot read (cqlFormat.ts, Phase D8 S6).
    case "cql": {
      const stray = strayQuote(text, dialect);
      if (stray) return { text, error: stray };
      const [{ formatDialect }, { formatCqlScript }] = await Promise.all([import("sql-formatter"), import("./cqlFormat")]);
      const r = formatCqlScript(text, { keywordCase: s.keywordCase, tabWidth: s.indentSize }, formatDialect);
      return r.error || sameLiterals(text, r.text, "cql") ? r : { text, error: CHANGED };
    }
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
  monaco.editor.registerCommand("querithm.rememberJoin", (_accessor: unknown, profileId: string, database: string, join: DeclaredJoin) => void rememberJoin(profileId, database, join));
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
  onColumnsFound(refreshOpenLists);
  // CTE names and schema prefixes (App Themes §5.3); answers only while semantic colours are switched on.
  installSemanticTokens(DIALECT_LIST.map((d) => DIALECTS[d].language), sqlContext);
  installNameChecks(DIALECT_LIST.map((d) => DIALECTS[d].language), sqlContext, schemaParam);
  for (const d of DIALECT_LIST) {
    const lang = DIALECTS[d].language;
    monaco.languages.registerCompletionItemProvider(lang, {
      triggerCharacters: triggerCharacters(d),
      provideCompletionItems: (model, position, context) => provideCompletion(model, position, context),
      resolveCompletionItem: (item) => resolveItem(item),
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
          await warn(r.error);
          return [];
        }
        return [{ range: model.getFullModelRange(), text: r.text }];
      },
    });
    monaco.languages.registerDocumentRangeFormattingEditProvider(lang, {
      async provideDocumentRangeFormattingEdits(model, range) {
        const ctx = docContext(model);
        if (!ctx) return [];
        const refusal = sqlOnlyRefusal("Format", ctx.dialect);
        if (refusal) {
          await warn(refusal);
          return [];
        }
        const offset = (lineNumber: number, column: number) => model.getOffsetAt({ lineNumber, column }), selected = model.getValueInRange(range);
        if (selected.trim() === "") return [];
        const text = model.getValue(), from = offset(range.startLineNumber, range.startColumn);
        const cut = cutBySelection(text, from, offset(range.endLineNumber, range.endColumn), ctx.dialect);
        if (cut) {
          await warn(cut);
          return [];
        }
        const r = await formatText(selected, ctx.dialect);
        if (r.error) {
          // Once more where it stands, so that the message has the script's own line and column.
          const where = "\n".repeat(range.startLineNumber - 1) + " ".repeat(range.startColumn - 1);
          await warn((await formatText(where + selected, ctx.dialect)).error ?? r.error);
          return [];
        }
        // Most formatters drop the blanks around the text. Without them two words would join, or the next statement the line, even behind
        // a `--`. Only the first line's indentation goes: the formatter takes it from the other lines too.
        const blanks = selected.slice(0, selected.length - selected.trimStart().length), startsLine = text.slice(text.lastIndexOf("\n", from - 1) + 1, from).trim() === "";
        const before = blanks.slice(0, blanks.lastIndexOf("\n") + 1) || (startsLine ? "" : blanks);
        return [{ range, text: before + r.text.trim() + selected.slice(selected.trimEnd().length) }];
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
        const cur = nameTokenAt(T, offset);
        if (!cur) return [];
        // Folding dialects: a name's key is its catalog spelling (a quoted name exact); otherwise names match case-insensitively.
        const folds = DIALECTS[dialect].identifierFold !== null;
        const nameKey = (t: typeof cur) => folds && (t.kind === "ident" || t.kind === "qident") ? foldIdentifier(t.value, t.kind === "qident", dialect) : t.value.toLowerCase();
        const target = nameKey(cur);
        const highlights: monaco.languages.DocumentHighlight[] = [];
        for (const t of T) {
          if (isNameToken(t)) {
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
        const ctx = sqlContext(model);
        if (!ctx) return { actions: [], dispose() {} };
        const text = model.getValue();
        const offset = model.getOffsetAt({ lineNumber: range.startLineNumber, column: range.startColumn });
        const schema = schemaAtOffset(ctx, text, offset);
        const join = ctx.profileId ? joinToRemember(text, offset, ctx.dialect, schema) : null;
        const remember: monaco.languages.CodeAction[] = join
          ? [{ title: `Remember this join: ${joinText(join)}`, kind: "refactor", command: { id: "querithm.rememberJoin", title: "Remember this join", arguments: [ctx.profileId, schema!.database, join] } }]
          : [];
        const exp = expandWildcardAtOffset(text, offset, ctx.dialect, schema);
        // Offered once the columns are there: a large schema's are read now, and Monaco asks again at the next cursor move.
        if (!exp && text.slice(Math.max(0, offset - 1), offset + 1).includes("*")) void readPending(text, [offset], ctx.dialect, (at) => schemaAtOffset(ctx, text, at));
        if (!exp) return { actions: remember, dispose() {} };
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
        return { actions: [...actions, ...remember], dispose() {} };
      },
    });
    monaco.languages.registerSignatureHelpProvider(lang, {
      signatureHelpTriggerCharacters: ["(", ",", " "],
      signatureHelpRetriggerCharacters: [","],
      async provideSignatureHelp(model, position, token) {
        const ctx = sqlContext(model);
        if (!ctx) return null;
        if (token?.isCancellationRequested) return null;
        const version = model.getVersionId();
        const offset = model.getOffsetAt(position);
        const text = model.getValue();

        const used = useSchemaAt(ctx, text, offset); // M6: a USE above the cursor
        // A large schema's table or routine: its columns or parameters are read first; tier 2 answers where they cannot be.
        await readPending(text, [offset], ctx.dialect, () => (used ? used.schema : ctx.schema));
        if (token?.isCancellationRequested || model.isDisposed() || model.getVersionId() !== version) return null;
        const t1 = tier1SignatureHelp(text, offset, ctx.dialect, used ? used.schema : ctx.schema);

        if (t1) {
          return {
            value: {
              signatures: [
                {
                  ...signatureShown(t1),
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
                signatures: help.signatures.map(signatureShown),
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
    // Not the plain ones: the closed tab's quick-diff baseline can still be there, as long as its text, and is never lexed.
    for (const m of monaco.editor.getModels()) if (!m.isDisposed() && m.getLanguageId() !== "plaintext") live.add(m.getValueLength());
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
            surround: [keyMod.chord(keyMod.CtrlCmd | monaco.KeyCode.KeyK, keyMod.CtrlCmd | monaco.KeyCode.KeyS)],
          }
        : undefined;
    addCommentMenu(editor, chords);
    addCommentEnter(editor, monaco.KeyCode.Enter);
    addAction(editor, {
      id: "querithm.surroundWith", label: "Surround With…", ...(chords ? { keybindings: chords.surround } : {}),
      precondition: "!editorReadonly", contextMenuGroupId: "1_modification", contextMenuOrder: 9,
      run: (ed) => void import("../snippets/snippetActions").then((m) => m.surroundWith(ed as monaco.editor.IStandaloneCodeEditor)),
    });

    const pairDecos = editor.createDecorationsCollection([]);
    let pairTimer: ReturnType<typeof setTimeout> | undefined;
    // While an INSERT's column and its values are marked, tokens.css hides the marks of the same name elsewhere: the two
    // looked alike, and only one says what goes where. Hidden, not left out by the highlight provider: Monaco does not ask
    // it again for a word it already asked about, so a double-click after a click would show nothing.
    const markInsertPair = (on: boolean) => {
      const dom = editor.getDomNode();
      if (on) dom?.setAttribute(INSERT_PAIR_ATTR, "");
      else dom?.removeAttribute(INSERT_PAIR_ATTR);
    };
    // A selected name (a double-click) asks for the same name everywhere, not for the pair. Only where Monaco marks it
    // (wordHighlighter.js): selected by the user, not by a snippet's Tab or Find, and within one word, which holds no quote
    // or blank. Everything else keeps the pair, or there would be no mark at all.
    const marksSelectedName = (text: string, offset: number, dialect: Dialect, reason: monaco.editor.CursorChangeReason) => {
      const model = editor.getModel(), selection = editor.getSelection();
      if (!model || !selection || selection.isEmpty() || selection.startLineNumber !== selection.endLineNumber) return false;
      if (reason !== monaco.editor.CursorChangeReason.Explicit || useSettings.getState().reducedDecorations) return false;
      const word = model.getWordAtPosition({ lineNumber: selection.startLineNumber, column: selection.startColumn });
      if (!word || word.endColumn < selection.endColumn) return false;
      const region = sqlRegionAtOffset(text, offset, dialect);
      return nameTokenAt(getStream(region.text, dialect).code, region.offset) !== null;
    };
    const updatePairs = (position: monaco.IPosition, reason: monaco.editor.CursorChangeReason) => {
      markInsertPair(false);
      const model = editor.getModel();
      if (!model) {
        pairDecos.clear();
        return;
      }
      const ctx = docContext(model);
      const dialect = ctx?.dialect ?? dialectForLanguage(model.getLanguageId());
      const offset = model.getOffsetAt(position);
      const text = model.getValue();

      const insertMatch = marksSelectedName(text, offset, dialect, reason) ? null : findInsertMatchingHighlight(text, offset, dialect);
      if (insertMatch) {
        markInsertPair(true);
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
    const cancelPairs = () => { clearTimeout(pairTimer); pairDecos.clear(); markInsertPair(false); };
    editor.onDidChangeCursorPosition((e) => {
      clearTimeout(pairTimer);
      pairTimer = setTimeout(() => updatePairs(e.position, e.reason), 75);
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
