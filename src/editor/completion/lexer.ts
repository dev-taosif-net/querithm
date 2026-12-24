// Hand-written tolerant SQL tokenizer for the tier-1 engine (§9), with an incremental per-text token cache.
// Never throws: unterminated strings/comments/identifiers become tokens flagged `open`.
import type { Dialect } from "../../ipc/contract";
import { reservedWords } from "./keywords";
import { pgFamily } from "../../engines";

export type TokenKind =
  | "keyword" | "ident" | "qident" | "variable" | "param" | "string" | "number" | "comment" | "operator" | "punct" | "go";

export interface Token {
  kind: TokenKind;
  start: number;
  end: number;
  /** Uppercased text for keyword/ident tokens ('' otherwise). */
  upper: string;
  /** Identifier value without brackets/quotes (ident, qident, variable, param); operator/punct text; GO text. */
  value: string;
  /** The closing delimiter is missing (string, comment, qident). */
  open?: boolean;
  /** Dollar-quote tag length, e.g. 2 for `$$` (pg strings only). */
  tag?: number;
  /** Line comment (`--`). */
  line?: boolean;
  /** GO repeat count. */
  count?: number;
}

export interface TokenStream {
  text: string;
  dialect: Dialect;
  /** Lexed with MySQL's ANSI_QUOTES (`"…"` a name): its own cache entry beside the default stream of the same text. */
  ansi?: true;
  /** Code tokens (no comments), sorted by start. */
  code: Token[];
  /** Comment tokens, sorted by start. */
  comments: Token[];
  /** Code tokens that are DECLARE / CREATE / ALTER words or GO separators, sorted (fast batch/declaration lookup). CQL: the BATCH words too. */
  marks: Token[];
}

function isMark(t: Token, dialect: Dialect): boolean {
  if (t.kind === "go") return true;
  if (t.kind !== "keyword" && t.kind !== "ident") return false;
  const u = t.upper;
  return u === "DECLARE" || u === "CREATE" || u === "ALTER" || (u === "BATCH" && dialect === "cql");
}

const C_NL = 10, C_CR = 13, C_SP = 32, C_TAB = 9;

export function isSpace(c: number): boolean {
  return c === C_SP || c === C_TAB || c === C_NL || c === C_CR || c === 11 || c === 12 || c === 0xa0 || c === 0xfeff ||
    c === 0x2028 || c === 0x2029;
}
function isDigit(c: number): boolean { return c >= 48 && c <= 57; }
function isAlpha(c: number): boolean { return (c >= 65 && c <= 90) || (c >= 97 && c <= 122); }
/** `tsql`: names may start with `#` and hold `@`/`#` (temp tables, `@vars` stay variables). `dollarStart`: MySQL `$`. */
function isIdentStart(c: number, tsql: boolean, dollarStart = false): boolean {
  return isAlpha(c) || c === 95 || (tsql && c === 35) || (dollarStart && c === 36) || (c > 127 && !isSpace(c));
}
function isIdentPart(c: number, tsql: boolean, hash = false, dollar = true): boolean {
  return isAlpha(c) || isDigit(c) || c === 95 || (dollar && c === 36) || (tsql && (c === 64 || c === 35)) || (hash && c === 35) || (c > 127 && !isSpace(c));
}
/** Whether a UTF-16 unit can be part of an unquoted name or variable in some dialect (`$ # @`, any letter or mark above 127). */
export function isNameChar(c: number): boolean {
  return isIdentPart(c, true);
}

/** Oracle `q'X` / `nq'X`: the length of the prefix up to and including the delimiter X, else 0. */
function alternativeQuote(text: string, pos: number): number {
  let j = pos;
  const c = text.charCodeAt(j);
  if (c === 78 || c === 110) j++; // N / n
  const q = text.charCodeAt(j);
  if ((q !== 81 && q !== 113) || text.charCodeAt(j + 1) !== 39) return 0;
  const d = text.charCodeAt(j + 2);
  if (Number.isNaN(d) || d === C_SP || d === C_TAB || d === C_NL || d === C_CR) return 0;
  return j + 3 - pos;
}

const ALT_CLOSE: Record<string, string> = { "[": "]", "{": "}", "(": ")", "<": ">" };

const OPS_T = ["<=", ">=", "<>", "!=", "!<", "!>", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "||"];
const OPS_P = ["->>", "#>>", "<=", ">=", "<>", "!=", "||", "::", "->", "#>", "@>", "<@", "=>", "~~", "!~", "~*", "&&", "<<", ">>", ":="];
const OPS_S = ["->>", "->", "||", "==", "!=", "<>", "<=", ">=", "<<", ">>"];
const OPS_M = ["<=>", "->>", "->", ":=", "||", "&&", "<=", ">=", "<>", "!=", "<<", ">>"];
const OPS_O = ["||", ":=", "=>", "<>", "!=", "^=", "~=", "<=", ">=", "**", "..", "<<", ">>"];
const OPS_D = ["->>", "->", "::", "//", "**", "||", "==", "!=", "<>", "<=", ">=", "<<", ">>", ":=", "=>"];
const OPS_CQL = ["<=", ">=", "!=", "+=", "-="];
const OPS_C = ["->", "::", "||", "==", "!=", "<>", "<=", ">="];

/** The lexical rules of a dialect. Each flag is one rule; the T-SQL and PostgreSQL rows reproduce the older two modes. */
interface LexRules {
  /** T-SQL names: `#temp` starts a name and `@`/`#` continue one. */
  tsql: boolean;
  ops: string[];
  /** Letters that prefix a '…' string (N'..', E'..', X'..'), and those whose string takes backslash escapes. */
  prefixes: string;
  backslashPrefixes: string;
  /** Backslash escapes in every string (MySQL), and "…" is a string rather than a name (MySQL's default sql_mode). */
  backslashStrings: boolean;
  doubleQuoteStrings: boolean;
  /** [bracketed] and `backtick` names. */
  brackets: boolean;
  backticks: boolean;
  /**
   * `$n` parameters and `$tag$` bodies (PostgreSQL), `$name` parameters (SQLite), all three (DuckDB), or only `$$ … $$` strings,
   * with no `$` inside a name, so `AS$$` is AS and a string (CQL).
   */
  dollar: "numberedAndBodies" | "named" | "all" | "strings" | null;
  /** `@x` / `@@x`: a variable (T-SQL, MySQL) or a parameter (SQLite). */
  at: "variable" | "param" | null;
  /** `:name` parameters, and `?` / `?NNN` parameters. */
  colonParams: boolean;
  questionParams: boolean;
  /** `#` starts a line comment, and `--` needs whitespace after it to be one (MySQL). */
  hashComments: boolean;
  dashNeedsSpace: boolean;
  /** `//` starts a line comment too (CQL). */
  slashComments: boolean;
  /** Block comments nest (SQL Server, PostgreSQL); in SQLite and MySQL the first `*\/` ends one. */
  nestedComments: boolean;
  /** `0x…` binary literals. */
  hexLiterals: boolean;
  /** `GO` batch separators. */
  go: boolean;
  /** Names may start with `$` (MySQL). */
  dollarStart: boolean;
  /**
   * Oracle: alternative quoting `q'X…X'` / `nq'X…X'` (X any character but space, tab and line breaks; `[ { ( <` close
   * with their partner), `:1` / `:"name"` binds, `#` inside names, and no fraction in `1..10` (a PL/SQL range).
   */
  oracle: boolean;
  /** A uuid and a duration (`1h30m`, `P1Y2M`) are one constant each (CQL, cqlConstantEnd). */
  cqlConstants?: true;
  /** A quoted name runs over line ends to its closing quote. Only for cutting a finished script (LexOptions.longNames). */
  longNames?: true;
}

const LEXING: Record<Dialect, LexRules> = pgFamily({
  tsql: {
    tsql: true, ops: OPS_T, prefixes: "Nn", backslashPrefixes: "", backslashStrings: false, doubleQuoteStrings: false, brackets: true,
    backticks: false, dollar: null, at: "variable", colonParams: false, questionParams: false, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: true, hexLiterals: true, go: true, dollarStart: false, oracle: false,
  },
  pg: {
    tsql: false, ops: OPS_P, prefixes: "NnEeBbXx", backslashPrefixes: "Ee", backslashStrings: false, doubleQuoteStrings: false,
    brackets: false, backticks: false, dollar: "numberedAndBodies", at: null, colonParams: true, questionParams: false, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: true, hexLiterals: false, go: false, dollarStart: false, oracle: false,
  },
  sqlite: {
    tsql: false, ops: OPS_S, prefixes: "Xx", backslashPrefixes: "", backslashStrings: false, doubleQuoteStrings: false, brackets: true,
    backticks: true, dollar: "named", at: "param", colonParams: true, questionParams: true, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: false, hexLiterals: true, go: false, dollarStart: false, oracle: false,
  },
  mySql: {
    tsql: false, ops: OPS_M, prefixes: "NnXxBb", backslashPrefixes: "", backslashStrings: true, doubleQuoteStrings: true,
    brackets: false, backticks: true, dollar: null, at: "variable", colonParams: false, questionParams: false, hashComments: true,
    dashNeedsSpace: true, slashComments: false, nestedComments: false, hexLiterals: true, go: false, dollarStart: true, oracle: false,
  },
  // DuckDB's scanner is PostgreSQL's (nested comments, E'' strings, $tag$ bodies) plus $name parameters, ?, //, ** and ==;
  // [ ] are lists and { } structs, never names.
  duckDb: {
    tsql: false, ops: OPS_D, prefixes: "EeXx", backslashPrefixes: "Ee", backslashStrings: false, doubleQuoteStrings: false,
    brackets: false, backticks: false, dollar: "all", at: null, colonParams: false, questionParams: true, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: true, hexLiterals: true, go: false, dollarStart: false, oracle: false,
  },
  // Oracle (D4 S06), as the sidecar's OracleTokenizer reads it: N'' and q'…' / nq'…' strings, "" names (no escape inside),
  // :name / :1 / :"name" binds (:= is an operator), non-nesting comments (/*+ hints */ are comments here). A / alone on a
  // line is an operator token; oracleStatements.ts makes it the terminator.
  oracle: {
    tsql: false, ops: OPS_O, prefixes: "Nn", backslashPrefixes: "", backslashStrings: false, doubleQuoteStrings: false,
    brackets: false, backticks: false, dollar: null, at: null, colonParams: true, questionParams: false, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: false, hexLiterals: false, go: false, dollarStart: false, oracle: true,
  },
  // ClickHouse (Phase D5), as the sidecar's ClickHouseTokenizer reads it: '' strings with backslash escapes, `` and "" names,
  // nesting block comments, # comments, names that may start with $. [ ] are arrays and { } parameters, never names.
  clickHouse: {
    tsql: false, ops: OPS_C, prefixes: "", backslashPrefixes: "", backslashStrings: true, doubleQuoteStrings: false,
    brackets: false, backticks: true, dollar: null, at: null, colonParams: false, questionParams: false, hashComments: true,
    dashNeedsSpace: false, slashComments: false, nestedComments: true, hexLiterals: true, go: false, dollarStart: true, oracle: false,
  },
  // CQL (Phase D8), as the sidecar's CqlTokenizer reads it: '' strings without escapes, $$ … $$ strings, "" names, comments
  // that do not nest, -- and // comments, ? and :name markers. A ':' inside { } may be a map's separator instead, which only
  // the text around it says (cqlParams.ts). [ ] and { } are lists, sets and maps, never names.
  cql: {
    tsql: false, ops: OPS_CQL, prefixes: "", backslashPrefixes: "", backslashStrings: false, doubleQuoteStrings: false,
    brackets: false, backticks: false, dollar: "strings", at: null, colonParams: true, questionParams: true, hashComments: false,
    dashNeedsSpace: false, slashComments: true, nestedComments: false, hexLiterals: true, go: false, dollarStart: false, oracle: false,
    cqlConstants: true,
  },
});

/** MySQL under the server's ANSI_QUOTES sql_mode: `"…"` is a name, as in the other dialects (SchemaSnapshot.nameRules). */
const LEXING_MYSQL_ANSI: LexRules = { ...LEXING.mySql, doubleQuoteStrings: false };
const LEXING_CQL_LONG_NAMES: LexRules = { ...LEXING.cql, longNames: true };

/** Per-call lexer options: the server's name rules where they change the tokens (MySQL ANSI_QUOTES). */
export interface LexOptions {
  ansiQuotes?: boolean;
  /**
   * CQL, tokenize only: a quoted name goes on over line ends, as the server reads it. Everywhere else one that is not
   * closed ends with its line, so the name being typed does not swallow the statements below it.
   */
  longNames?: boolean;
}

/**
 * The ANSI_QUOTES of the tier-1 completion running now (withLexOptions): read by a getStream / tokenize call that gives
 * no options of its own, so the scanner's and the builder's many calls follow the tab's snapshot without each taking it.
 */
let scopedAnsi = false;

/**
 * Runs `fn` with `opts` as the lexer options of every getStream / tokenize call in it that names none (synchronous: the
 * previous options are back when it returns or throws). Tier-1 completion runs in one, with the snapshot's name rules.
 */
export function withLexOptions<T>(opts: LexOptions | undefined, fn: () => T): T {
  const prev = scopedAnsi;
  scopedAnsi = !!opts?.ansiQuotes;
  try {
    return fn();
  } finally {
    scopedAnsi = prev;
  }
}

/** Whether `dialect` lexes with ANSI_QUOTES here: MySQL only, from the call's options, else the scope's. */
function ansiOf(dialect: Dialect, opts?: LexOptions): boolean {
  return dialect === "mySql" && (opts ? !!opts.ansiQuotes : scopedAnsi);
}

/** Whether the dialect's block comments nest: an opener inside one starts another level that needs its own closer. */
export function nestsBlockComments(dialect: Dialect): boolean {
  return LEXING[dialect].nestedComments;
}

/** Whether `"` delimits a name in `dialect` under the current withLexOptions scope (MySQL ANSI_QUOTES). */
export function ansiQuotesNow(dialect: Dialect): boolean {
  return ansiOf(dialect);
}

const rulesOf = (dialect: Dialect, ansi: boolean): LexRules => (ansi ? LEXING_MYSQL_ANSI : LEXING[dialect]);

// ---- CQL constants: the sidecar's CqlTokenizer (UuidEnd, DurationEnd, IsoDurationEnd), rule for rule ----

const isHexDigit = (c: number): boolean => isDigit(c) || (c >= 65 && c <= 70) || (c >= 97 && c <= 102);

function digitsEnd(s: string, i: number): number {
  while (i < s.length && isDigit(s.charCodeAt(i))) i++;
  return i;
}

function uuidEnd(s: string, i: number): number {
  if (i + 36 > s.length || !isHexDigit(s.charCodeAt(i))) return -1;
  for (let k = 0; k < 36; k++) {
    const c = s.charCodeAt(i + k);
    if (k === 8 || k === 13 || k === 18 || k === 23 ? c !== 45 : !isHexDigit(c)) return -1;
  }
  return i + 36;
}

/** The end of a duration's unit (y mo w d h m s ms us µs ns, any case), or -1. */
function unitEnd(s: string, i: number): number {
  const next = (s[i + 1] ?? "").toLowerCase();
  switch ((s[i] ?? "").toLowerCase()) {
    case "m": return next === "o" || next === "s" ? i + 2 : i + 1;
    case "y": case "w": case "d": case "h": case "s": return i + 1;
    case "u": case "n": case "\u00b5": return next === "s" ? i + 2 : -1;
    default: return -1;
  }
}

/** Digits and one of `designators`, each at most once and in their order; -1 without any. */
function isoParts(s: string, i: number, designators: string): number {
  let end = -1;
  for (const d of designators) {
    const at = digitsEnd(s, i);
    if (at === i || s[at] !== d) continue;
    end = i = at + 1;
  }
  return end;
}

const ISO_DATED = "P0000-00-00T00:00:00";

/** ISO 8601 from the `P`, capitals only: `P1Y2M10DT2H30M`, `PT1H`, `P1W`, `P0001-02-03T04:05:06`; -1 when it is none. */
function isoDurationEnd(s: string, i: number): number {
  let k = 0;
  while (k < ISO_DATED.length && (ISO_DATED[k] === "0" ? isDigit(s.charCodeAt(i + k)) : s[i + k] === ISO_DATED[k])) k++;
  if (k === ISO_DATED.length) return i + k;
  i++;
  const weeks = digitsEnd(s, i);
  if (weeks > i && s[weeks] === "W") return weeks + 1;
  const end = isoParts(s, i, "YMD");
  const from = end < 0 ? i : end;
  const time = s[from] === "T" ? isoParts(s, from + 1, "HMS") : -1;
  return time > 0 ? time : end;
}

/** The end of the uuid or the duration that starts at `i`, or -1: `P1` is a name, `1` a number. */
function cqlConstantEnd(s: string, i: number): number {
  const c = s.charCodeAt(i);
  if (c === 80) {
    const iso = isoDurationEnd(s, i);
    // P1Y2M is a duration, P1Yx a name: the longer reading wins.
    return iso > 0 && !(iso < s.length && isIdentPart(s.charCodeAt(iso), false, false, false)) ? iso : -1;
  }
  if (!isHexDigit(c)) return -1;
  const uuid = uuidEnd(s, i);
  if (uuid > 0 || !isDigit(c)) return uuid;
  let end = -1;
  for (let at = i; ;) {
    const unit = digitsEnd(s, at), after = unit === at ? -1 : unitEnd(s, unit);
    if (after < 0) return end;
    end = at = after;
  }
}

interface SyncState {
  min: number;
  /** Before this position (the end of the edited line), an old `GO` word is lexed again, never reused: GO depends on its line. */
  goUntil: number;
  delta: number;
  oldCode: Token[];
  oldCom: Token[];
  ci: number;
  mi: number;
  /** Set when synced: the new-text position where old tokens resume. */
  at: number;
}

/**
 * Lex `text` from `pos` appending to `code`/`comments`. With `sync`, stops at the first token start
 * (>= sync.min) that coincides with an old token start shifted by `delta` (lexer state is stateless between tokens).
 */
function lexFrom(text: string, pos: number, dialect: Dialect, code: Token[], comments: Token[], sync?: SyncState, rules: LexRules = LEXING[dialect]): void {
  const n = text.length;
  const { tsql, ops } = rules;
  const reserved = reservedWords(dialect);
  while (pos < n) {
    const c = text.charCodeAt(pos);
    if (isSpace(c)) { pos++; continue; }
    if (sync && pos >= sync.min) {
      const target = pos - sync.delta;
      const oc = sync.oldCode, om = sync.oldCom;
      while (sync.ci < oc.length && oc[sync.ci].start < target) sync.ci++;
      while (sync.mi < om.length && om[sync.mi].start < target) sync.mi++;
      const atCode = sync.ci < oc.length && oc[sync.ci].start === target;
      const goWord = atCode && pos < sync.goUntil && (oc[sync.ci].kind === "go" || oc[sync.ci].upper === "GO");
      if ((atCode && !goWord) || (sync.mi < om.length && om[sync.mi].start === target)) {
        sync.at = pos;
        return;
      }
    }
    const start = pos;
    const c1 = pos + 1 < n ? text.charCodeAt(pos + 1) : -1;
    // -- line comment (MySQL: only when whitespace or the end follows), # line comment (MySQL), // line comment (CQL)
    const dash = c === 45 && c1 === 45 && (!rules.dashNeedsSpace || pos + 2 >= n || isSpace(text.charCodeAt(pos + 2)));
    if (dash || (c === 35 && rules.hashComments) || (c === 47 && c1 === 47 && rules.slashComments)) {
      let e = text.indexOf("\n", pos + 1);
      if (e < 0) e = n;
      else if (e > pos && text.charCodeAt(e - 1) === C_CR) e--;
      comments.push({ kind: "comment", start, end: e, upper: "", value: "", line: true });
      pos = e;
      continue;
    }
    // /* block comment */ (SQL Server and PostgreSQL nest them). MySQL's /*! … */ code is read as a comment for now.
    if (c === 47 && c1 === 42) {
      let depth = 1;
      pos += 2;
      while (pos < n && depth > 0) {
        const d = text.charCodeAt(pos);
        if (d === 42 && text.charCodeAt(pos + 1) === 47) { depth--; pos += 2; }
        else if (rules.nestedComments && d === 47 && text.charCodeAt(pos + 1) === 42) { depth++; pos += 2; }
        else pos++;
      }
      const tok: Token = { kind: "comment", start, end: Math.min(pos, n), upper: "", value: "" };
      if (depth > 0) tok.open = true;
      comments.push(tok);
      continue;
    }
    // Oracle alternative quoting: q'[ … ]', nq'! … !' — the only literal a lone ' may stand inside.
    if (rules.oracle) {
      const alt = alternativeQuote(text, pos);
      if (alt > 0) {
        const open = text[pos + alt - 1];
        const close = ALT_CLOSE[open] ?? open;
        let q = pos + alt;
        let closed = false;
        while (q < n) {
          if (text[q] === close && text.charCodeAt(q + 1) === 39) { q += 2; closed = true; break; }
          q++;
        }
        const tok: Token = { kind: "string", start, end: Math.min(q, n), upper: "", value: "" };
        if (!closed) tok.open = true;
        code.push(tok);
        pos = tok.end;
        continue;
      }
    }
    // strings: '..', prefixed N'..' / E'..' (pg, backslash escapes) / B'..' / X'..', MySQL "..." and backslash escapes
    let strStart = -1;
    let backslash = rules.backslashStrings;
    let quote = 39;
    if (c === 39 || (c === 34 && rules.doubleQuoteStrings)) { strStart = pos; quote = c; }
    else if (c1 === 39 && c < 128 && rules.prefixes.includes(text[pos])) {
      strStart = pos + 1;
      backslash ||= rules.backslashPrefixes.includes(text[pos]);
    }
    if (strStart >= 0) {
      pos = strStart + 1;
      let closed = false;
      while (pos < n) {
        const d = text.charCodeAt(pos);
        if (backslash && d === 92) { pos += 2; continue; }
        if (d === quote) {
          if (text.charCodeAt(pos + 1) === quote) { pos += 2; continue; }
          pos++;
          closed = true;
          break;
        }
        pos++;
      }
      if (pos > n) pos = n;
      const tok: Token = { kind: "string", start, end: pos, upper: "", value: "" };
      if (!closed) tok.open = true;
      code.push(tok);
      continue;
    }
    // "quoted identifier", [bracketed], `backtick`
    if (c === 34 || (rules.brackets && c === 91) || (rules.backticks && c === 96)) {
      const close = c === 91 ? 93 : c;
      pos++;
      let val = "";
      let segStart = pos;
      let closed = false;
      while (pos < n) {
        const d = text.charCodeAt(pos);
        if (d === close) {
          if (text.charCodeAt(pos + 1) === close) { val += text.slice(segStart, pos + 1); pos += 2; segStart = pos; continue; }
          val += text.slice(segStart, pos);
          pos++;
          closed = true;
          break;
        }
        if ((d === C_NL || d === C_CR) && !rules.longNames) break; // unterminated: stop at end of line
        pos++;
      }
      if (!closed) val += text.slice(segStart, pos);
      const tok: Token = { kind: "qident", start, end: pos, upper: val.toUpperCase(), value: val };
      if (!closed) tok.open = true;
      code.push(tok);
      continue;
    }
    // SQLite: $name parameters
    if (c === 36 && rules.dollar === "named" && isIdentStart(c1, false)) {
      pos += 2;
      while (pos < n && isIdentPart(text.charCodeAt(pos), false)) pos++;
      code.push({ kind: "param", start, end: pos, upper: "", value: text.slice(start, pos) });
      continue;
    }
    // CQL: $$ … $$ strings
    if (c === 36 && c1 === 36 && rules.dollar === "strings") {
      const close = text.indexOf("$$", pos + 2);
      const tok: Token = { kind: "string", start, end: close < 0 ? n : close + 2, upper: "", value: "", tag: 2 };
      if (close < 0) tok.open = true;
      code.push(tok);
      pos = tok.end;
      continue;
    }
    // pg: $n params and $tag$ dollar-quoted strings
    if (c === 36 && (rules.dollar === "numberedAndBodies" || rules.dollar === "all")) {
      if (isDigit(c1)) {
        pos += 2;
        while (pos < n && isDigit(text.charCodeAt(pos))) pos++;
        code.push({ kind: "param", start, end: pos, upper: "", value: text.slice(start, pos) });
        continue;
      }
      let j = pos + 1;
      if (c1 !== 36) {
        if (isAlpha(c1) || c1 === 95) {
          j++;
          while (j < n && (isAlpha(text.charCodeAt(j)) || isDigit(text.charCodeAt(j)) || text.charCodeAt(j) === 95)) j++;
        }
      }
      if (j < n && text.charCodeAt(j) === 36) {
        const tag = text.slice(pos, j + 1);
        const close = text.indexOf(tag, j + 1);
        const tok: Token = { kind: "string", start, end: close < 0 ? n : close + tag.length, upper: "", value: "", tag: tag.length };
        if (close < 0) tok.open = true;
        code.push(tok);
        pos = tok.end;
        continue;
      }
      // DuckDB: $name without a closing $ is a named parameter.
      if (rules.dollar === "all" && j > pos + 1) {
        code.push({ kind: "param", start, end: j, upper: "", value: text.slice(start, j) });
        pos = j;
        continue;
      }
    }
    // @variables / @@globals (T-SQL, MySQL); SQLite @name parameters
    if (c === 64 && rules.at === "variable") {
      pos++;
      if (pos < n && text.charCodeAt(pos) === 64) pos++;
      while (pos < n && isIdentPart(text.charCodeAt(pos), true)) pos++;
      const v = text.slice(start, pos);
      code.push({ kind: "variable", start, end: pos, upper: v.toUpperCase(), value: v });
      continue;
    }
    if (c === 64 && rules.at === "param" && isIdentStart(c1, false)) {
      pos += 2;
      while (pos < n && isIdentPart(text.charCodeAt(pos), false)) pos++;
      code.push({ kind: "param", start, end: pos, upper: "", value: text.slice(start, pos) });
      continue;
    }
    // SQLite ? and ?NNN parameters
    if (c === 63 && rules.questionParams) {
      pos++;
      while (pos < n && isDigit(text.charCodeAt(pos))) pos++;
      code.push({ kind: "param", start, end: pos, upper: "", value: text.slice(start, pos) });
      continue;
    }
    // Oracle :1 and :"name" binds
    if (c === 58 && rules.oracle && (isDigit(c1) || c1 === 34)) {
      if (c1 === 34) {
        pos += 2;
        while (pos < n && text.charCodeAt(pos) !== 34 && text.charCodeAt(pos) !== C_NL) pos++;
        if (pos < n && text.charCodeAt(pos) === 34) pos++;
      } else {
        pos++;
        while (pos < n && isIdentPart(text.charCodeAt(pos), false, true)) pos++;
      }
      code.push({ kind: "param", start, end: pos, upper: "", value: text.slice(start, pos) });
      continue;
    }
    // CQL: a uuid, a duration
    if (rules.cqlConstants) {
      const end = cqlConstantEnd(text, pos);
      if (end > 0) {
        code.push({ kind: "number", start, end, upper: "", value: text.slice(start, end) });
        pos = end;
        continue;
      }
    }
    // :name parameters (not :: casts). In a CQL map the ':' may stand before a constant that starts with a letter instead.
    if (c === 58 && rules.colonParams && c1 !== 58 && isIdentStart(c1, false) && (start === 0 || text.charCodeAt(start - 1) !== 58)
      && !(rules.cqlConstants && cqlConstantEnd(text, pos + 1) > 0)) {
      pos += 2;
      while (pos < n && isIdentPart(text.charCodeAt(pos), false, rules.oracle, rules.dollar !== "strings")) pos++;
      code.push({ kind: "param", start, end: pos, upper: "", value: text.slice(start, pos) });
      continue;
    }
    // Oracle: .. is the range operator (1..10), never the start of the number .10
    if (rules.oracle && c === 46 && c1 === 46) {
      pos += 2;
      code.push({ kind: "operator", start, end: pos, upper: "", value: ".." });
      continue;
    }
    // numbers
    if (isDigit(c) || (c === 46 && isDigit(c1))) {
      if (rules.hexLiterals && c === 48 && (c1 === 120 || c1 === 88)) {
        pos += 2;
        while (pos < n && (isDigit(text.charCodeAt(pos)) || isAlpha(text.charCodeAt(pos)))) pos++;
      } else {
        while (pos < n && isDigit(text.charCodeAt(pos))) pos++;
        // Oracle: 1..10 is a range (number, .., number), never the number "1."
        if (pos < n && text.charCodeAt(pos) === 46 && !(rules.oracle && text.charCodeAt(pos + 1) === 46)) {
          pos++;
          while (pos < n && isDigit(text.charCodeAt(pos))) pos++;
        }
        const e = pos < n ? text.charCodeAt(pos) : -1;
        if (e === 101 || e === 69) {
          let q = pos + 1;
          const s = q < n ? text.charCodeAt(q) : -1;
          if (s === 43 || s === 45) q++;
          if (q < n && isDigit(text.charCodeAt(q))) { pos = q; while (pos < n && isDigit(text.charCodeAt(pos))) pos++; }
        }
      }
      code.push({ kind: "number", start, end: pos, upper: "", value: text.slice(start, pos) });
      continue;
    }
    // words
    if (isIdentStart(c, tsql, rules.dollarStart)) {
      pos++;
      while (pos < n && isIdentPart(text.charCodeAt(pos), tsql, rules.oracle, rules.dollar !== "strings")) pos++;
      const word = text.slice(start, pos);
      const upper = word.toUpperCase();
      if (rules.go && upper === "GO" && isGoLine(text, start, pos)) {
        let q = pos;
        while (q < n && (text.charCodeAt(q) === C_SP || text.charCodeAt(q) === C_TAB)) q++;
        let count: number | undefined;
        if (q < n && isDigit(text.charCodeAt(q))) {
          const ds = q;
          while (q < n && isDigit(text.charCodeAt(q))) q++;
          count = Number(text.slice(ds, q));
          pos = q;
        }
        const tok: Token = { kind: "go", start, end: pos, upper: "GO", value: text.slice(start, pos) };
        if (count !== undefined) tok.count = count;
        code.push(tok);
        continue;
      }
      code.push({ kind: reserved.has(upper) ? "keyword" : "ident", start, end: pos, upper, value: word });
      continue;
    }
    // punctuation
    if (c === 40 || c === 41 || c === 44 || c === 59 || c === 46) {
      pos++;
      code.push({ kind: "punct", start, end: pos, upper: "", value: text[start] });
      continue;
    }
    // operators
    let op = "";
    for (const o of ops) {
      if (text.startsWith(o, pos)) { op = o; break; }
    }
    if (!op) op = text[pos];
    pos += op.length;
    code.push({ kind: "operator", start, end: pos, upper: "", value: op });
  }
}

/** `GO` must be alone on its line, optionally followed by a count and/or a line comment. */
function isGoLine(text: string, start: number, end: number): boolean {
  for (let i = start - 1; i >= 0; i--) {
    const c = text.charCodeAt(i);
    if (c === C_NL) break;
    if (c !== C_SP && c !== C_TAB && c !== C_CR && c !== 0xfeff) return false;
  }
  const n = text.length;
  let q = end;
  while (q < n && (text.charCodeAt(q) === C_SP || text.charCodeAt(q) === C_TAB)) q++;
  while (q < n && isDigit(text.charCodeAt(q))) q++;
  while (q < n && (text.charCodeAt(q) === C_SP || text.charCodeAt(q) === C_TAB)) q++;
  if (q >= n) return true;
  const c = text.charCodeAt(q);
  if (c === C_NL || c === C_CR) return true;
  return c === 45 && text.charCodeAt(q + 1) === 45;
}

/** Tokenize the whole text (fresh arrays; comments included, in source order). */
export function tokenize(text: string, dialect: Dialect, opts?: LexOptions): Token[] {
  const code: Token[] = [];
  const comments: Token[] = [];
  try {
    lexFrom(text ?? "", 0, dialect, code, comments, undefined, opts?.longNames && dialect === "cql" ? LEXING_CQL_LONG_NAMES : rulesOf(dialect, ansiOf(dialect, opts)));
  } catch {
    /* tolerant: return what we have */
  }
  if (comments.length === 0) return code;
  const all: Token[] = new Array(code.length + comments.length);
  let i = 0, j = 0, k = 0;
  while (i < code.length || j < comments.length) {
    if (j >= comments.length || (i < code.length && code[i].start < comments[j].start)) all[k++] = code[i++];
    else all[k++] = comments[j++];
  }
  return all;
}

// ---------------------------------------------------------------------------------------------
// Incremental token cache. Typing in a 12k-line script re-lexes only the edited line(s): the common
// prefix/suffix with the previous text is found with chunked native compares, old tokens before the edit
// are kept, and old tokens after the edit are reused (offset-shifted in place) once the lexer re-syncs.
// ---------------------------------------------------------------------------------------------

const CACHE_SIZE = 4;
/**
 * M4: older entries are kept only while the cache holds at most this many characters in all. The newest entry is always
 * kept (it is the one being typed in), so a single large script still lexes incrementally; a large text that is no
 * longer typed in does not stay pinned behind it.
 */
export const CACHE_MAX_CHARS = 2_000_000;
const cache: TokenStream[] = [];

function trimCache(): void {
  // The newest stream of each variant is kept whatever its size: on a MySQL tab under ANSI_QUOTES completion lexes the
  // ANSI variant and highlighting, pairs and signature help the default one on the same keystroke, and with one cap a
  // large script's two streams evicted each other (two full lexes a keystroke, review of the ANSI change). Without an
  // ANSI stream this is the cap as before.
  // The newest stream of the other variant than the newest one (none when no ANSI stream is cached).
  const pinned = cache.length ? cache.findIndex((e) => !!e.ansi !== !!cache[0].ansi) : -1;
  const max = CACHE_SIZE + (pinned > 0 ? 1 : 0);
  let total = cache.length ? cache[0].text.length : 0;
  if (pinned > 0) total += cache[pinned].text.length;
  let kept = 1;
  for (let i = 1; i < cache.length; i++) {
    if (i === pinned) { kept++; continue; }
    total += cache[i].text.length;
    if (kept >= max || total > CACHE_MAX_CHARS) {
      // Drop this one and every older one but the pinned stream.
      const keepPinned = pinned > i ? cache[pinned] : undefined;
      cache.length = i;
      if (keepPinned) cache.push(keepPinned);
      return;
    }
    kept++;
  }
}

/** Length of the common prefix of two strings, compared 2,048 characters at a time. */
export function commonPrefix(a: string, b: string): number {
  const n = Math.min(a.length, b.length);
  const C = 2048;
  let i = 0;
  while (i + C <= n && a.slice(i, i + C) === b.slice(i, i + C)) i += C;
  while (i < n && a.charCodeAt(i) === b.charCodeAt(i)) i++;
  return i;
}

function commonSuffix(a: string, b: string, max: number): number {
  const la = a.length, lb = b.length;
  const C = 2048;
  let i = 0;
  while (i + C <= max && a.slice(la - i - C, la - i) === b.slice(lb - i - C, lb - i)) i += C;
  while (i < max && a.charCodeAt(la - 1 - i) === b.charCodeAt(lb - 1 - i)) i++;
  return i;
}

function fullLex(text: string, dialect: Dialect, ansi = false): TokenStream {
  const code: Token[] = [];
  const comments: Token[] = [];
  try { lexFrom(text, 0, dialect, code, comments, undefined, rulesOf(dialect, ansi)); } catch { /* tolerant */ }
  const stream: TokenStream = { text, dialect, code, comments, marks: code.filter((t) => isMark(t, dialect)) };
  if (ansi) stream.ansi = true;
  return stream;
}

/** First index in `arr` whose token ends after `pos` (i.e. contains or follows pos). */
export function firstEndingAfter(arr: Token[], pos: number): number {
  let lo = 0, hi = arr.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (arr[mid].end <= pos) lo = mid + 1; else hi = mid;
  }
  return lo;
}

function firstStartingAtOrAfter(arr: Token[], pos: number): number {
  let lo = 0, hi = arr.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (arr[mid].start < pos) lo = mid + 1; else hi = mid;
  }
  return lo;
}

/**
 * The line `[lineStart, end)` starts with an old `GO` word (a separator, or a name spelled GO). Only a line's first word
 * can be a separator (isGoLine: nothing but whitespace before it), so later ones never change with an edit after them.
 */
function goWordOnLine(code: Token[], lineStart: number, end: number): boolean {
  const i = firstStartingAtOrAfter(code, lineStart);
  return i < code.length && code[i].start < end && (code[i].kind === "go" || code[i].upper === "GO");
}

function incremental(old: TokenStream, text: string, p: number, s: number): TokenStream {
  const ot = old.text;
  const delta = text.length - ot.length;
  const go = LEXING[old.dialect].go;
  // Restart at the start of the run of non-space characters holding the first change — no token is wider than its run
  // unless it holds whitespace itself (a string, a comment, a quoted name: then at that token's start, below). It was the
  // line's start, which on a one-line 458 KB script re-lexed all of it per keystroke (completion audit M16). T-SQL's GO
  // depends on its whole line: a line with a GO word before the change still restarts at its start.
  // Only T-SQL needs the line's start (its GO check): elsewhere the run's walk back stops at the first space, a line
  // break included, and the walk to the line's start read a whole one-line script per keystroke (code audit L9).
  let lineStart = 0;
  if (go) { lineStart = p; while (lineStart > 0 && ot.charCodeAt(lineStart - 1) !== C_NL) lineStart--; }
  // A CR does not end the run: a `--` comment stops before the CR of its CRLF, and an edit to the LF after it moves the
  // comment's end.
  let r = p;
  while (r > lineStart && (!isSpace(ot.charCodeAt(r - 1)) || ot.charCodeAt(r - 1) === C_CR)) r--;
  if (go && r > lineStart && goWordOnLine(old.code, lineStart, p)) r = lineStart;
  // A token that ends right at `r` is lexed again too: one that ends in whitespace there is unterminated (a quoted name
  // or a `--` comment stopped by the line's end), and what is typed after it extends it.
  const ic = firstEndingAfter(old.code, r - 1);
  const im = firstEndingAfter(old.comments, r - 1);
  if (ic < old.code.length && old.code[ic].start < r) r = old.code[ic].start;
  if (im < old.comments.length && old.comments[im].start < r) r = old.comments[im].start;
  const keepC = firstStartingAtOrAfter(old.code, r);
  const keepM = firstStartingAtOrAfter(old.comments, r);
  // Old tokens are reused from the first one past the edit's end and its first character (in new-text coordinates): the
  // text from there on is the old text, and the lexer keeps no state between tokens; a `:name` parameter looks one
  // character back. A GO word on the edited line is lexed again (goUntil).
  const editEndNew = text.length - s;
  let lineEnd = text.indexOf("\n", editEndNew);
  lineEnd = lineEnd < 0 ? text.length : lineEnd + 1;
  const newC: Token[] = [];
  const newM: Token[] = [];
  const sync: SyncState = { min: editEndNew + 1, goUntil: go ? lineEnd : -1, delta, oldCode: old.code, oldCom: old.comments, ci: keepC, mi: keepM, at: -1 };
  lexFrom(text, r, old.dialect, newC, newM, sync, rulesOf(old.dialect, !!old.ansi));
  let code: Token[];
  let comments: Token[];
  // marks: computed before the tail is shifted (old coordinates)
  const oldTarget = sync.at >= 0 ? sync.at - delta : Infinity;
  const marks: Token[] = [];
  for (const m of old.marks) { if (m.start < r) marks.push(m); else break; }
  for (const t of newC) if (isMark(t, old.dialect)) marks.push(t);
  if (sync.at >= 0) {
    let i = firstStartingAtOrAfter(old.marks, oldTarget);
    for (; i < old.marks.length; i++) marks.push(old.marks[i]);
  }
  if (sync.at >= 0) {
    // Splice in place: the old stream is evicted from the cache, so its arrays can be reused.
    code = spliceShift(old.code, keepC, sync.ci, newC, delta);
    comments = spliceShift(old.comments, keepM, sync.mi, newM, delta);
  } else {
    code = old.code.slice(0, keepC).concat(newC);
    comments = old.comments.slice(0, keepM).concat(newM);
  }
  const stream: TokenStream = { text, dialect: old.dialect, code, comments, marks };
  if (old.ansi) stream.ansi = true;
  return stream;
}

function spliceShift(arr: Token[], from: number, to: number, ins: Token[], delta: number): Token[] {
  const removed = to - from;
  if (ins.length <= 4096) arr.splice(from, removed, ...ins);
  else arr = arr.slice(0, from).concat(ins, arr.slice(to));
  if (delta !== 0) {
    for (let i = from + ins.length; i < arr.length; i++) {
      const t = arr[i];
      t.start += delta;
      t.end += delta;
    }
  }
  return arr;
}

/**
 * Cached token stream for `text` (shared, do not mutate). `opts` (else the withLexOptions scope's): MySQL's ANSI_QUOTES,
 * lexed and cached apart from the default stream of the same text; every other dialect ignores it.
 */
export function getStream(text: string, dialect: Dialect, opts?: LexOptions): TokenStream {
  const ansi = ansiOf(dialect, opts);
  for (let i = 0; i < cache.length; i++) {
    const e = cache[i];
    if (e.dialect === dialect && e.text === text && !!e.ansi === ansi) {
      if (i > 0) { cache.splice(i, 1); cache.unshift(e); }
      return e;
    }
  }
  let best = -1, bestP = 0, bestS = 0, bestScore = -1;
  for (let i = 0; i < cache.length; i++) {
    const e = cache[i];
    if (e.dialect !== dialect || !!e.ansi !== ansi) continue;
    const p = commonPrefix(e.text, text);
    const s = commonSuffix(e.text, text, Math.min(e.text.length, text.length) - p);
    // The new text is the old one's tail (an unclosed PostgreSQL `$$` body beside the document holding it): it matches
    // in full but shares no token with it — the body's code is one string there — so it was a full lex, chosen over
    // the body's own last stream (H13).
    if (p === 0 && s === text.length && e.text.length > text.length) continue;
    if (p + s > bestScore) { bestScore = p + s; best = i; bestP = p; bestS = s; }
  }
  let stream: TokenStream;
  if (best >= 0 && bestScore >= Math.min(text.length, cache[best].text.length) * 0.5 && text.length > 2000) {
    const old = cache[best];
    cache.splice(best, 1); // its tokens are mutated (shifted) below; the old text's entry is no longer valid
    try {
      stream = incremental(old, text, bestP, bestS);
    } catch {
      stream = fullLex(text, dialect, ansi);
    }
  } else {
    stream = fullLex(text, dialect, ansi);
  }
  cache.unshift(stream);
  trimCache();
  return stream;
}

/**
 * M4: drops the cached streams whose text length `isLive` rejects. Called when an editor model goes away, with the
 * lengths of the models still open, so a closed tab's text and tokens are not kept (a stream kept by mistake only
 * costs memory; one dropped by mistake only costs one full lex).
 */
export function retainTokenStreams(isLive: (textLength: number) => boolean): void {
  for (let i = cache.length - 1; i >= 0; i--) if (!isLive(cache[i].text.length)) cache.splice(i, 1);
}

/** Test hook: the number of cached token streams. */
export function tokenCacheSize(): number {
  return cache.length;
}

/** Test hook: drop all cached token streams. */
export function clearTokenCache(): void {
  cache.length = 0;
}
