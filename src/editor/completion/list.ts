// The completion list an editor shows, assembled without Monaco (§9 "Monaco wiring"): when a typed character opens it,
// the text an accepted item replaces, and tier 1's items merged with tier 2's. providers.ts turns the rows into Monaco
// items; the completion benchmark (scripts/bench/completion) replays the same functions, so it scores the list a user
// sees. Pure: no store, no timers, no Monaco.
import type { CompletionItem, CompletionKind, Dialect, Snippet } from "../../ipc/contract";
import type { AddedTable, CompletionResult, RowCells, RowInfo, SchemaIndex, Tier1Item } from "./types";
import { DIALECTS } from "../../engines";
import { escapeForDisplay } from "../../monitor/format";
import { expressionStartsAt } from "./expressionStart";
import { cannotStand, closeQuoteOf, IDLE, monacoFilterText, objectForItem, objectRow, openQuoteToken } from "./complete";
import { getStream, isSpace, type Token } from "./lexer";
import { MATCH_HUMP, MATCH_NONE, MATCH_PREFIX, MATCH_TYPO, bestMatch, sortText } from "./rank";
import { oneTypo, TYPO_MIN, typoOfWord } from "./typo";
import { followRank, isLeftOut, isWritten, itemFit, keywordFit, missingWords, type Fit, type Follow } from "./follow";
import { lastStartingBefore } from "./scanner";
import { postfixBody, postfixLabel } from "./postfix";
import type { SinglePlace } from "./singleTable";
import { withoutSelection } from "./surround";
import { sqlRegionAtOffset } from "./sqlRegion";

// ---- when a list opens ----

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
 * anywhere (`triggerCharacter` undefined). `startsExpression` is asked last, and only then (it reads the tokens before
 * the caret).
 */
export function opensList(triggerCharacter: string | undefined, ctx: { clause: string; slot?: string; prefix: string; qualifier?: string; special?: { kind: string }; single?: SinglePlace }, startsExpression: () => boolean): boolean {
  if (triggerCharacter !== " " && triggerCharacter !== ",") return true;
  if (ctx.prefix || ctx.qualifier !== undefined) return true;
  // A context-breadth slot (`DROP VIEW |`, `COLLATE |`, `SET |`) has its own list; "none" is a new name.
  if (ctx.special) return ctx.special.kind !== "none";
  if (triggerCharacter !== " " || ctx.slot !== undefined) return false;
  // One table a statement: a space opens the list where a name goes (singleTable.ts), not for the next word nor a literal.
  if (ctx.single) { const p = ctx.single; return !!(p.columns || p.tables || p.objects || p.types || (p.keyspaces && !p.start)); }
  if (SPACE_TRIGGER_CLAUSES.has(ctx.clause)) return true;
  return EXPRESSION_CLAUSES.has(ctx.clause) && startsExpression();
}

/** opensList for tier 1's answer at `offset`: in a `$$` body its own text is read (the outer text holds it as one string). */
export function listOpensAt(triggerCharacter: string | undefined, result: CompletionResult, text: string, offset: number, dialect: Dialect): boolean {
  return opensList(triggerCharacter, result.context, () => {
    const b = result.context.body;
    return b ? expressionStartsAt(b.text, offset - b.base, dialect) : expressionStartsAt(text, offset, dialect);
  });
}

/**
 * The characters that open a list when typed. `[` opens a bracketed name only where `[x]` is one (SQL Server, SQLite):
 * elsewhere it is an array subscript or a JSON path (`arr[1]`), and a list opened there took the next Enter (completion
 * audit 2026-11-25, H8).
 */
export function triggerCharacters(dialect: Dialect): string[] {
  return BRACKET_NAMES.has(dialect) ? [".", " ", "@", "(", ",", "["] : [".", " ", "@", "(", ","];
}

// ---- what an accepted item replaces ----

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

/** The cursor is inside a `$tag$ … $tag$` body: the only string a PL/pgSQL tier 2 can answer for ('…' and comments never). */
export function inDollarBody(text: string, offset: number, dialect: Dialect): boolean {
  return dollarBodyStart(text, offset, dialect) >= 0;
}

/** Offset just after the opening `$tag$` of the body holding the cursor, or -1 outside one (or without such bodies). */
function dollarBodyStart(text: string, offset: number, dialect: Dialect): number {
  return dollarBody(text, offset, dialect)?.start ?? -1;
}

/** The body holding the cursor: after its opening `$tag$` up to its closing one (the text's end while it is open). */
export function dollarBody(text: string, offset: number, dialect: Dialect): { start: number; end: number } | undefined {
  if (!DIALECTS[dialect].dollarQuotedBodies) return undefined;
  const code = getStream(text, dialect).code;
  const t = code[lastStartingBefore(code, offset)];
  if (!t || t.kind !== "string" || !t.tag) return undefined;
  const start = t.start + t.tag, end = t.open ? t.end : t.end - t.tag;
  return offset >= start && offset <= end ? { start, end } : undefined;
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

/** The text an accepted item replaces: `start` to the cursor (Insert) or to `end` (Replace, the product's mode). */
export interface WordRange {
  start: number;
  end: number;
  /** The quote the user opened (`[`, `"`, a backtick), or "". */
  open: string;
}

export function wordRange(text: string, offset: number, dialect: Dialect, context: CompletionResult["context"]): WordRange {
  // In a routine body tier 2 answers `$1` and `"Quoted"`: the range must cover a typed `$` or opening `"` too. The body
  // tier 1 read (context.body) is the one used: no second slice of it per keystroke (R4).
  const read = context.body;
  const body = read ? { start: read.base, end: read.base + read.text.length } : dollarBody(text, offset, dialect);
  // An opened quote (`[Ord|`, `"Ord|`) is replaced with the item's fully quoted name, its closing quote included. In a
  // routine body it is read on the body's own tokens, as tier 1 reads it: the outer text holds the body as one string,
  // so no quote was seen there and `"Order|Arc"` became `"OrderArchive"Arc"` (M15).
  const region = read ? { text: read.text, offset: offset - read.base, base: read.base } : body ? sqlRegionAtOffset(text, offset, dialect) : { text, offset, base: 0 };
  const quoted = openQuoteToken(region.text, context.prefixStart - region.base, dialect);
  const open = quoted ? region.text[quoted.start] : "";
  const start = open ? context.prefixStart - 1
    : body ? Math.min(context.prefixStart, dollarWordStart(text, offset, body.start, body.end, read?.text)) : context.prefixStart;
  // A quoted name closed by the next name's opening quote (`"Cust|, "Name"` lexes `"Cust, "` as one name) is replaced
  // up to the word only: its "closing" quote is not its own (R3-4).
  const ownClose = !!quoted && !quoted.open && closesOwnName(region.text, region.offset, quoted, dialect);
  const end = quoted && !ownClose ? wordEndAt(text, offset) : wordEndAt(text, offset, open, ownClose ? quoted!.end + region.base : -1);
  return { start, end, open };
}

// ---- the list's rows ----

/** One row of the list, as providers.ts gives it to Monaco. */
export interface ListRow {
  /** What the row shows: an object's bare name, its schema leading the description on the right (§9). */
  label: string;
  /** Right after the name, in a column of its own (RowCells.mid): a column's type, an object's kind. */
  labelDetail?: string;
  /** At the row's right: RowCells.end where the item has cells, else its whole detail. */
  description?: string;
  /** The row has cells (labelDetail, description): with the setting off it shows `detail` whole at the right instead. */
  asTable?: boolean;
  kind: CompletionKind;
  detail?: string;
  documentation?: string;
  /** Documentation not built yet (Tier1Item.resolveDocumentation). */
  resolveDocumentation?: () => string;
  /** Documentation whose details are read first (Tier1Item.loadDocumentation). */
  loadDocumentation?: () => Promise<string>;
  insertText: string;
  /** `insertText` is a snippet. */
  isSnippet?: boolean;
  sortText?: string;
  filterText?: string;
  /** Where the text it replaces starts, when that is before the word (a postfix word's operand and dot). */
  replaceFrom?: number;
  /** A table accepting it adds to the statement (Tier1Item.adds). */
  adds?: AddedTable;
  /** The inserted text keeps its own indentation: it holds the script's lines. */
  keepWhitespace?: boolean;
  /** Opens the column picker instead of only inserting text. */
  pickColumns?: boolean;
  /** What accepting it counts as for usage ranking. */
  usageKey: string;
}

/** The row for one tier's item. `keywordText`: a keyword in the user's keyword case. */
export function listRow(item: Tier1Item | CompletionItem, tier: 1 | 2, keywordText: (label: string) => string): ListRow {
  const doc = "resolveDocumentation" in item && item.resolveDocumentation && !item.documentation ? item.resolveDocumentation : undefined;
  // A column or table row reads as a table: its type or kind in a column of its own, the rest at the right. A tier-2
  // column's text is split where that is sure (cellsOfColumnDetail).
  const cells = "cells" in item && item.cells ? item.cells : tier === 2 && item.kind === "column" ? cellsOfColumnDetail(item.detail ?? undefined) : undefined;
  return {
    // An object shows its bare name, its schema leading the description on the right (§9); `label` stays its identity.
    label: ("display" in item && item.display) || item.label,
    // As cellFields, written out: no object spread for each of up to 500 rows a key (§14 #4h).
    labelDetail: cells ? cells.mid || undefined : undefined,
    description: cells ? cells.end || undefined : item.detail ?? undefined,
    asTable: cells ? true : undefined,
    kind: item.kind,
    detail: item.detail ?? undefined,
    documentation: item.documentation ?? undefined,
    resolveDocumentation: doc,
    loadDocumentation: "loadDocumentation" in item && !item.documentation ? item.loadDocumentation : undefined,
    insertText: item.insertText ?? (item.kind === "keyword" ? keywordText(item.label) : item.label),
    isSnippet: !!item.isSnippet,
    // A guess at another table's column stands below every other row, the library's snippets (`9…`) too.
    sortText: "adds" in item && item.adds && !item.adds.leads ? `:${item.sortText}` : item.sortText ?? (tier === 2 ? `5${item.label}` : undefined),
    filterText: "filterText" in item ? (item.filterText ?? undefined) : undefined,
    ...("replaceFrom" in item && item.replaceFrom !== undefined ? { replaceFrom: item.replaceFrom } : {}),
    ...("adds" in item && item.adds ? { adds: item.adds } : {}),
    pickColumns: "action" in item && item.action === "pickColumns",
    usageKey: "usageKey" in item && item.usageKey ? item.usageKey : item.label,
  };
}

/** A row's `labelDetail` and `description`: the cells where there are some, else the whole detail at the right. */
function cellFields(cells: RowCells | undefined, detail: string | undefined): Pick<ListRow, "labelDetail" | "description" | "asTable"> {
  return cells ? { labelDetail: cells.mid || undefined, description: cells.end || undefined, asTable: true } : { labelDetail: undefined, description: detail, asTable: undefined };
}

/**
 * A tier-2 column's text (sidecar ColumnDetail: `type [NULL|NOT NULL][ PK] · source`, either part may be missing) as its
 * row cells, the flags in tier 1's words (complete.ts columnFlags). With a ` · `, the part before the first one is the
 * type and its flags (a CTE's column: `int · r: CTE x`, nulls not known); without one, only a text that ends in its NULL
 * words is a type for sure (`bigint` alone might be a source). Undefined where it cannot be read for sure, so the row
 * shows the text as one: no ` · ` and no NULL word, or an odd number of quotes before the first ` · ` (an enum value
 * holding ` · `, MySQL `enum('a · b')`).
 */
export function cellsOfColumnDetail(detail: string | undefined): RowCells | undefined {
  if (!detail) return undefined;
  const at = detail.indexOf(" · ");
  let own = at < 0 ? detail : detail.slice(0, at);
  const source = at < 0 ? "" : detail.slice(at + 3);
  if (own.split("'").length % 2 === 0) return undefined;
  const pk = own.endsWith(" PK") || own === "PK";
  if (pk) own = own.slice(0, -2).trimEnd();
  let nulls = "";
  if (own === "NOT NULL" || own.endsWith(" NOT NULL")) { nulls = "not null"; own = own.slice(0, -8); }
  else if (own === "NULL" || own.endsWith(" NULL")) { nulls = "null"; own = own.slice(0, -4); }
  else if (at < 0) return undefined;
  const flags = pk ? (nulls === "null" ? "PK · null" : "PK") : nulls;
  return { mid: own.trim(), end: flags && source ? `${flags} · ${source}` : flags || source };
}

/** The kinds whose rows the list lays out as a table (tokens.css picks them by their icon): every one is measured. */
const TABLE_KINDS: ReadonlySet<CompletionKind> = new Set<CompletionKind>(["column", "table", "view", "synonym", "tableFunction", "tempTable", "cte"]);

/**
 * The widths of a list's name and type columns in characters (the editor font is monospaced): the longest name of every
 * row the list lays out as a table (TABLE_KINDS, with cells or not: an alias, a table in scope, a temp table) and the
 * longest type or kind, so every row's type and the rest start at the same place. Clamped; a name past the column ends
 * in "…" (tokens.css). Undefined when no row has cells: the list then keeps the names' own widths.
 */
export function tableColumns(rows: Iterable<ListRow>): { name: number; type: number } | undefined {
  let name = 0, type = 0, any = false;
  for (const r of rows) {
    if (!TABLE_KINDS.has(r.kind)) continue;
    if (r.asTable) any = true;
    const n = shownWidth(escapeForDisplay(r.label));
    if (n > name) name = n;
    const t = r.labelDetail ? shownWidth(escapeForDisplay(r.labelDetail)) : 0;
    if (t > type) type = t;
  }
  if (!any) return undefined;
  return { name: Math.min(NAME_CH_MAX, Math.max(NAME_CH_MIN, name + 1)), type: Math.min(TYPE_CH_MAX, Math.max(TYPE_CH_MIN, type)) };
}
const NAME_CH_MIN = 8, NAME_CH_MAX = 40, TYPE_CH_MIN = 4, TYPE_CH_MAX = 22;

/**
 * How many monospace cells a text takes: two for an East Asian wide character (CJK, Hangul, full-width forms), one for
 * anything else (a combining mark counted as one only makes the column a little wider). A name of ASCII and Latin
 * letters, nearly all of them, is its length.
 */
export function shownWidth(text: string): number {
  let w = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text.charCodeAt(i);
    if (c < 0x1100) { w++; continue; }
    if (c >= 0xd800 && c <= 0xdbff && i + 1 < text.length && (text.charCodeAt(i + 1) & 0xfc00) === 0xdc00) {
      const cp = ((c - 0xd800) << 10) + (text.charCodeAt(i + 1) - 0xdc00) + 0x10000;
      i++;
      w += cp >= 0x1f300 && cp <= 0x1faff ? 2 : cp >= 0x20000 && cp <= 0x3fffd ? 2 : 1; // emoji, CJK extension planes
      continue;
    }
    w += (c <= 0x115f) || (c >= 0x2e80 && c <= 0xa4cf) || (c >= 0xac00 && c <= 0xd7a3) || (c >= 0xf900 && c <= 0xfaff) || (c >= 0xfe30 && c <= 0xfe4f) || (c >= 0xff00 && c <= 0xff60) || (c >= 0xffe0 && c <= 0xffe6) ? 2 : 1;
  }
  return w;
}

/** A row given the detail tier 2 read: its cells again from that text (a column), or the text as one. Unchanged: itself. */
function withDetail(row: ListRow, detail: string | undefined, tier2: ListRow): ListRow {
  if (detail === undefined || detail === row.detail) return row;
  // Tier 2's own row split this text already (listRow): its cells, not a second split.
  if (detail === tier2.detail && row.kind === tier2.kind) return { ...row, detail, labelDetail: tier2.labelDetail, description: tier2.description, asTable: tier2.asTable };
  return { ...row, detail, ...cellFields(row.kind === "column" ? cellsOfColumnDetail(detail) : undefined, detail) };
}

/** Merge key: one entry per name and kind family, so a column `Count` and the function COUNT both stay (§9). */
export function mergeKey(kind: CompletionKind, label: string): string {
  const family = kind === "table" || kind === "view" || kind === "cte" || kind === "tempTable" || kind === "synonym" || kind === "tableFunction" ? "rel"
    : kind === "proc" || kind === "func" ? "call" : kind;
  return `${family}|${label.toLowerCase()}`;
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
 * A context-breadth slot is tier 1's alone: tier 2 reads none of them and would add expression items (functions,
 * columns) where only a date part, a hint or an object of one kind fits (completion audit Phase 1 item 5).
 */
export function asksTier2(context: CompletionResult["context"]): boolean {
  const sp = context.special;
  if (context.afterOperand) return false; // `f(x).|`: no name goes there
  // Tier 2 gives values and tables, never the keyword that has to follow one.
  const f = context.follow;
  if (sp === undefined && f?.certain && (f.state === "after" || (f.state === "words" && !f.objects))) return false;
  return sp === undefined || (sp.kind === "objects" && !!sp.tier2);
}

export interface MergeInput {
  text: string;
  offset: number;
  result: CompletionResult;
  range: WordRange;
  /** Tier 2's items for the word, or undefined before any answer. */
  tier2?: CompletionItem[];
  /** The schema tier 2's items are named in (after a USE, the other database's). */
  schema: SchemaIndex | null;
  rowCounts?: Map<number, RowInfo>;
  keywordText: (label: string) => string;
}

/**
 * Tier 2's item as it can come here and how it suits the place (follow.ts): a keyword without the words already written,
 * so one tier's compound and the other's rest are one row.
 */
function followed(i: CompletionItem, f: Follow | undefined): { item: CompletionItem; fit: Fit } {
  if (!f || (f.state === undefined && !f.written.length)) return { item: i, fit: "fits" };
  if (i.kind !== "keyword") return { item: i, fit: itemFit(f, i.kind) };
  const words = i.label.split(" ");
  const rest = missingWords(f, words.map((w) => w.toUpperCase()));
  // A keyword of tier 2's is the grammar's at that place ($action, TABLE): never unlikely as a value.
  const fit = f.state === "value" ? "fits" : keywordFit(f, rest);
  return { item: rest.length === words.length ? i : { ...i, label: words.slice(words.length - rest.length).join(" "), insertText: null }, fit };
}

/**
 * `detail` says all of `other` (`int NOT NULL PK · o: sales.orders`) and maybe more before its source. Case aside: Oracle's
 * tier 2 names an alias as the server folds it (`O`), tier 1 as it is written.
 */
function saysAll(detail: string | undefined, other: string): boolean {
  if (!detail) return false;
  const at = other.lastIndexOf(" · "), a = detail.toLowerCase(), b = other.toLowerCase();
  return at > 0 && a.startsWith(b.slice(0, at)) && a.endsWith(b.slice(at));
}

/** The list before the library's snippets and the schema status row. */
export interface MergedList {
  rows: Map<string, ListRow>;
  /** Whether Monaco may have a row to show for the word typed. */
  listed: boolean;
}

/**
 * Tier 1's items merged with tier 2's, by name and kind (§9), with the sort key and filter text Monaco ranks them by.
 */
export function mergeTiers({ text, offset, result, range, tier2, schema, rowCounts, keywordText }: MergeInput): MergedList {
  const open = range.open;
  const merged = new Map<string, ListRow>();
  // Tier 1 already matched (prefix, camel hump, substring) and ranked these items. Monaco sorts by its own fuzzy score
  // first and uses sortText only for ties, which put `ORDER BY` above `OrderId` for `ORD` and dropped `tblmenu` for
  // `menu`. A filter text that starts with what was typed gives every tier-1 item the same score, so tier 1's order
  // holds. (The text typed includes an opened quote: the range starts there.)
  const typed = text.slice(range.start, offset);
  // Only a word tier 1 read (or an opened quote) goes in front: a `$` typed in a routine body (`RETURN $|`) is no part of
  // tier 1's word, and with it every keyword's filter text matched it, so the list kept them all and accepting one
  // removed the `$` (H12).
  const typedWord = result.context.prefix || open ? typed : "";
  // Tier-1 items built from a snapshot object: their description (schema, columns, rows) is kept over tier 2's.
  // The value is the label: two tables (or schemas) whose names differ only in case (`"Orders"` and orders) stay two rows.
  const described = new Map<string, string>();
  // Names one typo away stand in only for a word that neither tier matches as it is written.
  const word = result.context.prefix;
  const names = (i: CompletionItem): string[] => [i.label, i.label.slice(i.label.lastIndexOf(".") + 1)];
  const typos = typedWord !== "" && word.length >= TYPO_MIN && (result.typos === true || !result.items.length) && !result.rightWord && !tier2?.some((i) => bestMatch(word, names(i)) !== MATCH_NONE);
  for (const i of result.typos && !typos ? [] : result.items) {
    const item = listRow(i, 1, keywordText);
    if (typedWord) item.filterText = monacoFilterText(typedWord, i);
    let k = mergeKey(i.kind, i.label);
    if (i.schemaObject || i.kind === "schema" || i.kind === "database") {
      const twin = described.get(k);
      if (twin !== undefined && twin !== i.label) k = `${k}|${i.label}`;
      described.set(k, i.label);
    }
    merged.set(k, item);
  }
  // Whether Monaco may have a row to show for the word before the answer asked for: an older answer's items that do not
  // match the word (`v`'s 500 under `v_smoke`) are in `merged`, but Monaco filters them out and closes the list.
  // The word Monaco filters on is the range's text: tier 1's word, or a `$` typed in a routine body that tier 1's word
  // leaves out (`RETURN $|`, L31): no keyword holds a `$`, so Monaco shows none of tier 1's items there.
  const shownWord = typedWord ? word : typed;
  let listed = shownWord === word ? result.items.length > 0 : result.items.some((i) => holdsInOrder(i.label, shownWord));
  // Merge by name and kind (§9). A name tier 1 already offers keeps tier 1's insert text, which follows the
  // dialect's quoting rules (a reserved word delimited, an alias as written); tier 2 refines the detail — except
  // for a table, view or routine, whose tier-1 description (schema, columns, rows) says more than tier 2's.
  const f = result.context.special ? undefined : result.context.follow;
  // A table in scope, by its alias or name, beside its own columns (complete.ts Cand.source): both lists say so, the clause is
  // no proof. Where an object is named (`GRANT … ON orders`) no column is offered, and its whole name goes first.
  const columnsListed = !result.context.special && [...result.items, ...(tier2 ?? [])].some((i) => i.kind === "column");
  const isSource = (i: CompletionItem): boolean => {
    if (!columnsListed || (i.kind !== "alias" && i.kind !== "cte" && i.kind !== "table")) return false;
    const name = i.label.toLowerCase();
    return result.context.tablesInScope.some((t) => (t.alias ?? t.name).toLowerCase() === name)
      || [...result.items, ...tier2!].some((c) => c.kind === "column" && c.label.toLowerCase().startsWith(`${name}.`));
  };
  let named = false;
  for (const item of tier2 ?? []) {
    const { item: i, fit } = followed(item, f);
    if (isLeftOut(f, fit, i.kind) || (f && item.kind === "keyword" && isWritten(f, fit, item.label.toUpperCase().split(" ")))) continue;
    const k = mergeKey(i.kind, i.label);
    if (!listed) listed = holdsInOrder(i.label, shownWord);
    const prev = merged.get(k);
    if (prev && described.has(k)) continue;
    const next = listRow(i, 2, keywordText);
    if (open) next.filterText = open + (next.filterText ?? i.label);
    // An object only tier 2 lists (past tier 1's 500, or a context tier 1 does not read) looks like tier 1's rows.
    // Not after a typed qualifier: tier 2's bare name there belongs to that schema, not to the default one.
    // After a USE, tier 2's items are the other database's: described from its schema, never the tab's (review 2026-12-03).
    const o = !prev && schema && result.context.qualifier === undefined ? objectForItem(schema, i.kind, i.label) : undefined;
    if (o) {
      const { detail: description, cells } = objectRow(o, rowCounts);
      next.label = o.name;
      Object.assign(next, cellFields(cells, description));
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
      let m = typedWord ? bestMatch(word, [i.label, bare]) : MATCH_PREFIX;
      if (m === MATCH_NONE && typos && i.kind !== "snippet" && ((i.kind !== "keyword" && i.kind !== "func") || typoOfWord(word, bare)) && names(i).some((n) => oneTypo(word.toLowerCase(), n.toLowerCase()))) { m = MATCH_TYPO; listed = true; }
      if (m !== MATCH_NONE) {
        named ||= i.kind === "column";
        // The opened quote is in `typed` already (it was put before the label above too: `[Ord[OrdersArchive`).
        if (typedWord) next.filterText = typedWord + (open ? i.label : next.filterText ?? i.label);
        const whole = !!word && m === MATCH_PREFIX && names(i).some((n) => n.length === word.length && n.toLowerCase() === word.toLowerCase());
        const source = whole && isSource(i), exact = whole && !source && !(i.kind === "func" && columnsListed && cannotStand(bare, result.context, schema?.dialect ?? "pg"));
        next.sortText = sortText({ tier: f?.state === undefined ? 0 : followRank(fit, false, m, i.kind === "keyword"), match: m, group: source ? IDLE : i.outer ? 5 : 4, pk: i.kind === "column" && i.pk === true, exact, usage: 0, order: 0, rest: word ? Math.max(0, i.label.length - word.length) : 0, label: i.label });
      }
    }
    // Tier 1 says more of a column both know alike (its foreign key, IDENTITY): type, NULL and source as tier 2 read them.
    const detail = prev && i.kind === "column" && i.detail && saysAll(prev.detail, i.detail) ? prev.detail : i.detail;
    merged.set(k, prev ? withDetail(prev, detail ?? undefined, next) : next);
  }
  // A column of the query that only tier 2 knows: a guess at another table's is no first row above it (complete.ts).
  if (named) for (const [k, r] of merged) if (r.adds?.leads) merged.set(k, { ...r, adds: { ...r.adds, leads: false }, sortText: `:${r.sortText}` });
  return { rows: merged, listed };
}

/**
 * Whether the library's snippets join the list: only where a statement or an expression may start, never where a new
 * name is typed (an alias after AS, a column definition), in a context-breadth slot, or inside an opened quote, whose
 * name they would replace (completion audit, low).
 */
export function offersSnippets(context: CompletionResult["context"], range: WordRange): boolean {
  // A snippet is a statement: none after a finished value (unless another statement may start), nor for the rest of a
  // compound, nor as a value, but for the query in parentheses.
  const f = context.follow;
  if (context.single && !(context.single.start || context.single.columns || context.single.functions)) return false;
  if (f?.certain && ((f.state === "after" && !f.nextStatement) || f.state === "words" || (f.state === "value" && !f.place!.opened))) return false;
  return context.slot !== "alias" && context.slot !== "name" && !range.open && context.special === undefined && !context.afterOperand;
}

/**
 * Library snippets for a dialect (Phase A3), matched by prefix while a word is typed — never after a qualifier (`o.|`).
 * Bodies use Monaco snippet syntax (`${1:name}`). The built-in surrounds are for a selection: the Surround With and Insert
 * snippet lists have them, not the typed list, where they only took the top row (`ORDER SI|` → Oracle's `IF … END IF`,
 * §14 `43tab`).
 */
export function snippetRows(snippets: readonly Snippet[], text: string, wordStart: number, offset: number): ListRow[] {
  if (offset <= wordStart || text[wordStart - 1] === ".") return [];
  return snippets.filter((s) => !(s.builtIn && s.tags.includes("surround"))).map((s) => ({
    label: s.prefix,
    description: s.title,
    kind: "snippet",
    detail: s.builtIn ? `${s.title} (built-in snippet)` : `${s.title} (snippet)`,
    documentation: "```sql\n" + s.body + "\n```",
    insertText: withoutSelection(s.body),
    isSnippet: true,
    sortText: `9${s.prefix}`,
    filterText: s.prefix,
    usageKey: s.prefix,
  }));
}

/**
 * Postfix completion's rows (completion Phase 2 slice 6): the words typed so far is a prefix of, below every other row of the
 * list. The caller offers them once tier 2 has answered for this word, or is not asked: so a Tab meant for a name that is
 * still on its way never takes one.
 */
export function postfixRows(result: CompletionResult, dialect: Dialect, keywordText: (label: string) => string): ListRow[] {
  const p = result.postfix;
  if (!p) return [];
  const word = result.context.prefix;
  return p.uses.flatMap((use, n): ListRow[] => {
    const label = postfixLabel(use);
    if (!label.startsWith(word.toLowerCase())) return [];
    const insertText = postfixBody(use, p, dialect, keywordText);
    const shown = postfixBody(use, { ...p, operand: p.operand.length > 40 ? "…" : p.operand }, dialect, keywordText);
    return [{
      label,
      description: shownText(shown),
      kind: "snippet",
      detail: shownText(shown),
      insertText,
      isSnippet: true,
      // As tier 1's rows (monacoFilterText), so Monaco scores them alike and the sort text decides: after all of them.
      filterText: word + label,
      sortText: `~${String(n).padStart(2, "0")}`,
      replaceFrom: p.start,
      keepWhitespace: p.operand.includes("\n"),
      usageKey: `postfix:${label}`,
    }];
  });
}

/** A snippet as one line of text: its placeholders' hints in place. */
function shownText(snippet: string): string {
  let out = "";
  for (let i = 0; i < snippet.length; i++) {
    const c = snippet[i];
    if (c === "\\") out += snippet[++i] ?? "";
    else if (c === "$" && snippet[i + 1] === "{") {
      const end = snippet.indexOf("}", i), hint = snippet.slice(i + 2, end);
      out += hint.includes(":") ? hint.slice(hint.indexOf(":") + 1) : "…";
      i = end;
    } else out += c === "\n" ? " " : c;
  }
  return out;
}

/** The row above guesses at other tables' columns that are alone in the list (guessesOnTop). */
export const GUESSES_ROW = { label: "Columns of tables not in the query", description: "arrow keys to choose one" };

/**
 * Whether the list's first row would be a guess at another table's column only because nothing else matches the word
 * `typed`. Tab takes a list's first row, and a guess is not what the user asked for: the list starts with GUESSES_ROW then,
 * which inserts nothing, and Tab closes the list as it does on the other rows that only say something (providers.ts).
 */
export function guessesOnTop(rows: Iterable<ListRow>, typed: string): boolean {
  const low = typed.toLowerCase();
  let guesses = false;
  for (const r of rows) {
    if (r.adds && !r.adds.leads) guesses = true;
    // A row Monaco scores as high: its filter text, or its label, starts with the word. Postfix words stand below all.
    else if (!r.sortText?.startsWith("~") && (r.filterText ?? r.label).toLowerCase().startsWith(low)) return false;
  }
  return guesses;
}

/** Monaco shows no snippet that matches only in the middle of a word (`plfn` for `fn`). */
export function showsSnippet(row: ListRow, word: string): boolean {
  const m = bestMatch(word, [row.filterText!]);
  return m === MATCH_PREFIX || m === MATCH_HUMP;
}

// ---- which tier-2 answer serves a word ----

/** The sidecar's cap on one answer (CompletionFilter.MaxItems). */
export const TIER2_CAP = 500;

/**
 * Whether tier 2's answer for `askedFor` serves the word `typed` too: the same word, or one that extends it, unless the
 * answer hit the cap (matching is monotone: a name matching `ord` matches `or`). Not a word long enough for a typo that
 * nothing of it matches, when it was asked for with fewer letters: the names one typo away were not looked for then.
 * Either word may start with the quote the user opened, which is no letter of the name.
 */
export function covers(askedFor: string, items: readonly Pick<CompletionItem, "label">[], typed: string): boolean {
  if (askedFor === typed) return true;
  if (items.length >= TIER2_CAP || !typed.startsWith(askedFor)) return false;
  const name = (s: string): string => (s !== "" && "[\"`".includes(s[0]) ? s.slice(1) : s);
  const word = name(typed);
  return name(askedFor).length >= TYPO_MIN || word.length < TYPO_MIN
    || items.some((i) => bestMatch(word, [i.label, i.label.slice(i.label.lastIndexOf(".") + 1)]) !== MATCH_NONE);
}
