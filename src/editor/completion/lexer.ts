// Hand-written tolerant SQL tokenizer for the tier-1 engine (§9), with an incremental per-text token cache.
// Never throws: unterminated strings/comments/identifiers become tokens flagged `open`.
import type { Dialect } from "../../ipc/contract";
import { reservedWords } from "./keywords";
import { DIALECTS, pgFamily } from "../../engines";
import {
  beginsAsClientLine, ClientLines, hasBackslashBefore, hasCopyEnd, lineContinues, lineStart, rowsReader, sameState, statementStart,
  type ClientState, type ClientSyntax, type Rows, type RowsReader, type TokenAt,
} from "./clientLines";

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
  /** `open` because a command-line client's line ends here, on which it starts (clientLines.ts): `REM don't`, `\\echo it's`. */
  cut?: true;
  /** The rows of ClickHouse's `INSERT … FORMAT x` (a string), or of PostgreSQL's `COPY … FROM STDIN;` (a comment). */
  data?: true;
  /** Rows with a `"` that nothing closes yet: one typed far below may, and the rows then end behind it. */
  unclosed?: true;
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
  /**
   * Code tokens that are DECLARE / CREATE / ALTER words or GO separators, sorted (fast batch/declaration lookup). CQL: the
   * BATCH words too; ClickHouse: FORMAT; PostgreSQL: STDIN (what rows may stand below).
   */
  marks: Token[];
  /** Tokens over a line's end whose line begins as a client's does: what stands above the line decides whether it is one. */
  asked: Token[];
  /** What stood above some of the tokens (ClientLines.checks), as far as `asked` needed it, sorted. */
  checks: ClientState[];
  /** The tokens that are rows (Token.data). */
  rows: Token[];
}

function isMark(t: Token, dialect: Dialect): boolean {
  if (t.kind === "go") return true;
  if (t.kind !== "keyword" && t.kind !== "ident") return false;
  const u = t.upper;
  return u === "DECLARE" || u === "CREATE" || u === "ALTER" || (u === "BATCH" && dialect === "cql") || u === LEXING[dialect].rowsWord;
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
   * with no `$` inside a name, so `AS$$` is AS and a string (CQL), or `$tag$ … $tag$` strings, where a `$tag$` that nothing
   * closes is a name (ClickHouse).
   */
  dollar: "numberedAndBodies" | "named" | "all" | "strings" | "heredocs" | null;
  /** `@x` / `@@x`: a variable (T-SQL, MySQL) or a parameter (SQLite). */
  at: "variable" | "param" | null;
  /** `:name` parameters, and `?` / `?NNN` parameters. */
  colonParams: boolean;
  questionParams: boolean;
  /** `#` starts a line comment, and `--` needs whitespace after it to be one (MySQL). */
  hashComments: boolean;
  dashNeedsSpace: boolean;
  /** Such a `#` comment needs a space or a `!` right behind the `#`; any other is code (ClickHouse). */
  hashNeedsSpaceOrBang?: true;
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
  /** The command-line client whose own lines a script may hold (clientLines.ts). */
  client?: ClientSyntax;
  /** A `\` escapes the next character of a quoted name. */
  backslashNames?: true;
  /** The word that rows may follow: `FORMAT x` (ClickHouse), `FROM STDIN;` (PostgreSQL). */
  rowsWord?: "FORMAT" | "STDIN";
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
    client: "psql", rowsWord: "STDIN",
  },
  sqlite: {
    tsql: false, ops: OPS_S, prefixes: "Xx", backslashPrefixes: "", backslashStrings: false, doubleQuoteStrings: false, brackets: true,
    backticks: true, dollar: "named", at: "param", colonParams: true, questionParams: true, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: false, hexLiterals: true, go: false, dollarStart: false, oracle: false,
    client: "dot",
  },
  mySql: {
    tsql: false, ops: OPS_M, prefixes: "NnXxBb", backslashPrefixes: "", backslashStrings: true, doubleQuoteStrings: true,
    brackets: false, backticks: true, dollar: null, at: "variable", colonParams: false, questionParams: false, hashComments: true,
    dashNeedsSpace: true, slashComments: false, nestedComments: false, hexLiterals: true, go: false, dollarStart: true, oracle: false,
    client: "mysql",
  },
  // DuckDB's scanner is PostgreSQL's (nested comments, E'' strings, $tag$ bodies) plus $name parameters, ?, //, ** and ==;
  // [ ] are lists and { } structs, never names.
  duckDb: {
    tsql: false, ops: OPS_D, prefixes: "EeXx", backslashPrefixes: "Ee", backslashStrings: false, doubleQuoteStrings: false,
    brackets: false, backticks: false, dollar: "all", at: null, colonParams: false, questionParams: true, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: true, hexLiterals: true, go: false, dollarStart: false, oracle: false,
    client: "dot",
  },
  // Oracle (D4 S06), as the sidecar's OracleTokenizer reads it: N'' and q'…' / nq'…' strings, "" names (no escape inside),
  // :name / :1 / :"name" binds (:= is an operator), non-nesting comments (/*+ hints */ are comments here). A / alone on a
  // line is an operator token; oracleStatements.ts makes it the terminator.
  oracle: {
    tsql: false, ops: OPS_O, prefixes: "Nn", backslashPrefixes: "", backslashStrings: false, doubleQuoteStrings: false,
    brackets: false, backticks: false, dollar: null, at: null, colonParams: true, questionParams: false, hashComments: false,
    dashNeedsSpace: false, slashComments: false, nestedComments: false, hexLiterals: false, go: false, dollarStart: false, oracle: true,
    client: "sqlplus",
  },
  // ClickHouse (Phase D5), as the sidecar's ClickHouseTokenizer reads it: '' strings with backslash escapes, `` and "" names,
  // $tag$ … $tag$ strings, nesting block comments, `# ` and `#!` comments, names that may start with $. [ ] are arrays and { } parameters,
  // never names.
  clickHouse: {
    tsql: false, ops: OPS_C, prefixes: "", backslashPrefixes: "", backslashStrings: true, doubleQuoteStrings: false,
    brackets: false, backticks: true, dollar: "heredocs", at: null, colonParams: false, questionParams: false, hashComments: true,
    dashNeedsSpace: false, slashComments: false, nestedComments: true, hexLiterals: true, go: false, dollarStart: true, oracle: false,
    hashNeedsSpaceOrBang: true, backslashNames: true, rowsWord: "FORMAT",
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
/** Each engine's rules with `longNames`, made on first use. */
const LONG_NAMES = new Map<LexRules, LexRules>();
function withLongNames(rules: LexRules): LexRules {
  let own = LONG_NAMES.get(rules);
  if (!own) LONG_NAMES.set(rules, (own = { ...rules, longNames: true }));
  return own;
}

/** Per-call lexer options: the server's name rules where they change the tokens (MySQL ANSI_QUOTES). */
export interface LexOptions {
  ansiQuotes?: boolean;
  /**
   * tokenize only (CQL's statements, Format): a quoted name goes on over line ends, as the servers read it. Everywhere else one that is not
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

/** The command-line client whose own lines a script of `dialect` may hold (clientLines.ts); undefined for the others. */
export function clientOf(dialect: Dialect): ClientSyntax | undefined {
  return LEXING[dialect].client;
}

/** The word that rows may follow in the dialect's scripts (Token.data); undefined when none do. */
export const rowsWordOf = (dialect: Dialect): "FORMAT" | "STDIN" | undefined => LEXING[dialect].rowsWord;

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
  /** How many of `oldCode` stand before the text lexed here: a client's line is told by the tokens above it, from the last of `checks` on. */
  keep: number;
  checks: ClientState[];
}

/** ClickHouse: what the letter behind a `\` stands for, as in its strings; any other character for itself (ClickHouseTokenizer.Unescape). */
const NAME_ESCAPES: Record<string, string | undefined> = { n: "\n", t: "\t", r: "\r", 0: "\0", b: "\b", f: "\f", a: "\x07", v: "\v", e: "\x1b" };

/** What a client's line holding `pos` makes of a token that starts there and runs over the line's end. */
interface ClientLimit {
  /** The end of the client's line, or -1 when `pos` stands in SQL. */
  end: number;
  /** The line begins as a client's does, so the answer may change with the text above it. */
  asked: boolean;
}

/** Asks where a client's line ends for one token after the other, in the order of the text. */
class ClientLimits {
  /** `checks` and `code`: states known from an earlier read, and the tokens to find their places in; the last one before `before` counts. */
  constructor(private readonly text: string, private readonly syntax: ClientSyntax, private readonly at: TokenAt, checks: readonly ClientState[] = [], code: Token[] = [], before = 0) {
    const from = checks[checksBefore(checks, before) - 1];
    this.lines = from ? new ClientLines(text, syntax, firstStartingAtOrAfter(code, from.token.start), from) : new ClientLines(text, syntax);
  }

  /** The script's lines, as far as a token was asked about whose line begins as a client's does. */
  readonly lines: ClientLines;

  /** For a token that starts at `pos`, with `n` code tokens before it. */
  of(pos: number, n: number): ClientLimit {
    const { text, syntax, at, lines } = this;
    if (beginsAsClientLine(text, pos, syntax)) {
      lines.read(at, n);
      return { end: lines.endAt(pos), asked: true };
    }
    if (!hasBackslashBefore(text, pos, syntax)) return { end: -1, asked: false };
    let first = n;
    for (const line = text.lastIndexOf("\n", pos - 1); first > 0 && at(first - 1)!.start > line; ) first--;
    const own = new ClientLines(text, syntax, first, false);
    own.read(at, n);
    return { end: own.endAt(pos), asked: false };
  }
}

/** How many of `checks` are of a token that starts before `pos`. */
function checksBefore(checks: readonly ClientState[], pos: number): number {
  let lo = 0, hi = checks.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (checks[mid].token.start < pos) lo = mid + 1; else hi = mid;
  }
  return lo;
}

/** Where lexFrom puts what it reads. */
interface Lexed { code: Token[]; comments: Token[]; asked: Token[]; checks: ClientState[]; rows: Token[] }

/**
 * Lex `text` from `pos` appending to `out`. With `sync`, stops at the first token start (>= sync.min) that coincides with an
 * old token start shifted by `delta`: the lexer keeps no state between tokens. The few readings that depend on more than
 * their own text (a client's line, rows, ClickHouse's `$tag$`) are looked at again by `outdated`.
 *
 * A dialect of commands (`commandLines`) has no SQL tokens: read as SQL, a quote or a `--` in a command would mean what it
 * does not mean there. Everything built on tokens then finds nothing, here in one place.
 */
function lexFrom(text: string, pos: number, dialect: Dialect, out: Lexed, sync?: SyncState, rules: LexRules = LEXING[dialect]): void {
  if (DIALECTS[dialect].commandLines) return;
  const n = text.length;
  const { code, comments } = out;
  const { tsql, ops } = rules;
  const reserved = reservedWords(dialect);
  const limits = !rules.client ? undefined
    : sync ? new ClientLimits(text, rules.client, (i) => (i < sync.keep ? sync.oldCode[i] : code[i - sync.keep]), sync.checks, sync.oldCode, pos)
    : new ClientLimits(text, rules.client, (i) => code[i]);
  if (limits) out.checks = limits.lines.checks;
  // A string or a comment ends with the client's line it starts on. Whether it stands on one is asked where it runs over its own
  // line's end (`goesOn`), before the text behind is read: a script of many such lines is read once, not from each of them on.
  /** As far as the string or comment being read may go, for all that is known. */
  let to = n;
  let mayAsk = false, asked = false;
  /** The first line break at or after the one read last. */
  let nl = -1;
  const begins = (start: number): void => {
    if (!limits) return;
    if (nl < start) { nl = text.indexOf("\n", start); if (nl < 0) nl = n; }
    to = nl;
    mayAsk = nl < n;
    asked = false;
  };
  /** Whether what begins at `start` goes on at `at`, which has reached `to`. */
  const goesOn = (start: number, at: number): boolean => {
    if (!mayAsk) return false;
    mayAsk = false;
    const limit = limits!.of(start, code.length + (sync?.keep ?? 0));
    asked = limit.asked;
    to = limit.end < 0 ? n : limit.end;
    return at < to;
  };
  /** `text.indexOf(what, from)`, as far as what begins at `start` may go. */
  const find = (what: string, start: number, from: number): number => {
    do {
      const at = to === n ? text.indexOf(what, from) : text.slice(from, to).indexOf(what);
      if (at >= 0) return to === n ? at : from + at;
    } while (goesOn(start, to));
    return -1;
  };
  /** The token of what began at `start`: up to `end`, or as far as it may go when nothing closes it (`end` < 0). */
  const ended = (kind: "string" | "comment", start: number, end: number): Token => {
    const tok: Token = { kind, start, end: end < 0 ? to : end, upper: "", value: "" };
    if (end < 0) {
      tok.open = true;
      if (to < n) tok.cut = true;
    }
    if (asked) out.asked.push(tok);
    return tok;
  };
  // Rows are found by reading a text from its start; after an edit `outdated` sees whether they changed.
  // The reader follows a statement from the word on that rows stand behind; it catches up with the text above there.
  const { rowsWord } = rules;
  let reader: RowsReader | undefined;
  let reading = false;
  /** The rows found last, until the text before them is read. */
  let rows = null as Rows | null;
  const findRows = (): void => {
    reader ??= rowsReader(text, rowsWord!);
    rows = reader.read((i) => code[i], code.length) ?? rows;
    reading = !reader.between;
  };
  const closing = rules.dollar === "heredocs" ? closingTags(text) : undefined;
  while (pos < n) {
    if (rows && pos >= rows.start) {
      const { start, end, unclosed } = rows;
      rows = null;
      if (pos > start) continue;
      // ClickHouse's are a value of the statement, COPY's stand behind it.
      const tok: Token = { kind: rules.rowsWord === "FORMAT" ? "string" : "comment", start, end, upper: "", value: "", data: true, unclosed };
      (tok.kind === "string" ? code : comments).push(tok);
      out.rows.push(tok);
      pos = end;
      continue;
    }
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
    // -- line comment (MySQL: only when whitespace or the end follows), # line comment (MySQL, ClickHouse), // line comment (CQL)
    const dash = c === 45 && c1 === 45 && (!rules.dashNeedsSpace || pos + 2 >= n || isSpace(text.charCodeAt(pos + 2)));
    const hash = c === 35 && rules.hashComments && (!rules.hashNeedsSpaceOrBang || c1 === C_SP || c1 === 33);
    if (dash || hash || (c === 47 && c1 === 47 && rules.slashComments)) {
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
      begins(start);
      while (depth > 0 && (pos < to || goesOn(start, pos))) {
        const d = text.charCodeAt(pos);
        if (d === 42 && text.charCodeAt(pos + 1) === 47) { depth--; pos += 2; }
        else if (rules.nestedComments && d === 47 && text.charCodeAt(pos + 1) === 42) { depth++; pos += 2; }
        else pos++;
      }
      const tok = ended("comment", start, depth > 0 ? -1 : pos);
      comments.push(tok);
      pos = tok.end;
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
        begins(start);
        while (q < to || goesOn(start, q)) {
          if (text[q] === close && text.charCodeAt(q + 1) === 39) { q += 2; closed = true; break; }
          q++;
        }
        const tok = ended("string", start, closed ? q : -1);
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
      begins(start);
      while (pos < to || goesOn(start, pos)) {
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
      const tok = ended("string", start, closed ? pos : -1);
      code.push(tok);
      pos = tok.end;
      continue;
    }
    // "quoted identifier", [bracketed], `backtick`
    if (c === 34 || (rules.brackets && c === 91) || (rules.backticks && c === 96)) {
      const close = c === 91 ? 93 : c;
      pos++;
      let val = "";
      let segStart = pos;
      let closed = false;
      if (rules.longNames) begins(start);
      while (pos < n) {
        const d = text.charCodeAt(pos);
        if (d === close) {
          if (text.charCodeAt(pos + 1) === close) { val += text.slice(segStart, pos + 1); pos += 2; segStart = pos; continue; }
          val += text.slice(segStart, pos);
          pos++;
          closed = true;
          break;
        }
        if (d === 92 && rules.backslashNames && pos + 1 < n && text.charCodeAt(pos + 1) !== C_NL) {
          const e = text[pos + 1];
          val += text.slice(segStart, pos) + (NAME_ESCAPES[e] ?? e);
          pos += 2;
          segStart = pos;
          continue;
        }
        // Unterminated: stop at the end of the line, as every name does on a client's line.
        if ((d === C_NL || d === C_CR) && (!rules.longNames || (pos >= to && !goesOn(start, pos)))) break;
        pos++;
      }
      if (!closed) val += text.slice(segStart, pos);
      const tok: Token = { kind: "qident", start, end: pos, upper: val.toUpperCase(), value: val };
      if (!closed) tok.open = true;
      code.push(tok);
      if (reading && rowsWord === "FORMAT") findRows(); // `FORMAT "CSV"`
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
    // ClickHouse: $tag$ … $tag$ strings. Without a closing tag it is a name (below).
    if (c === 36 && rules.dollar === "heredocs") {
      let j = pos + 1;
      while (j < n && isTagChar(text.charCodeAt(j))) j++;
      if (text.charCodeAt(j) === 36) {
        const tag = text.slice(pos, j + 1), close = closing!(tag, j + 1);
        if (close >= 0) {
          pos = close + tag.length;
          code.push({ kind: "string", start, end: pos, upper: "", value: "", tag: tag.length });
          continue;
        }
      }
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
        begins(start);
        const close = find(tag, start, j + 1);
        const tok = ended("string", start, close < 0 ? -1 : close + tag.length);
        tok.tag = tag.length;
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
      if (reading || (upper === rowsWord && !sync)) findRows();
      continue;
    }
    // punctuation
    if (c === 40 || c === 41 || c === 44 || c === 59 || c === 46) {
      pos++;
      code.push({ kind: "punct", start, end: pos, upper: "", value: text[start] });
      if (c === 59 && reading) findRows();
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

/**
 * ClickHouse: finds the closing `$tag$` from an offset on, -1 when there is none. A text with many tags that nothing closes is
 * searched to its end only a few times, then every tag's last place is noted.
 */
function closingTags(text: string): (tag: string, from: number) => number {
  let missed = 0;
  let last: Map<string, number> | undefined;
  return (tag, from) => {
    if (last && (last.get(tag) ?? -1) < from) return -1;
    const at = text.indexOf(tag, from);
    if (at < 0 && ++missed === 16) {
      last = new Map();
      for (let i = text.indexOf("$"); i >= 0; ) {
        let j = i + 1;
        while (j < text.length && isTagChar(text.charCodeAt(j))) j++;
        if (text.charCodeAt(j) === 36) last.set(text.slice(i, j + 1), i);
        i = text.indexOf("$", j);
      }
    }
    return at;
  };
}

function isTagChar(c: number): boolean { return isAlpha(c) || isDigit(c) || c === 95; }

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
  const out: Lexed = { code: [], comments: [], asked: [], checks: [], rows: [] }, { code, comments } = out;
  try {
    lexFrom(text ?? "", 0, dialect, out, undefined, opts?.longNames ? withLongNames(rulesOf(dialect, ansiOf(dialect, opts))) : rulesOf(dialect, ansiOf(dialect, opts)));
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
  const out: Lexed = { code: [], comments: [], asked: [], checks: [], rows: [] };
  try { lexFrom(text, 0, dialect, out, undefined, rulesOf(dialect, ansi)); } catch { /* tolerant */ }
  const stream: TokenStream = { text, dialect, ...out, marks: out.code.filter((t) => isMark(t, dialect)) };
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

/** First index in `arr` whose token starts at `pos` or later. */
export function firstStartingAtOrAfter(arr: Token[], pos: number): number {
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
  const rules = rulesOf(old.dialect, !!old.ansi), go = rules.go;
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
  const far = (rules.dollar === "heredocs" && touchesDollar(ot, text, p, s)) || closesRows(old, text, p, s);
  const inRows = far ? undefined : withinRows(old, rules, text, p, s);
  if (inRows) return inRows;
  // An edit that moves the ends of rows, or to a `$` that may open or close a string far away: what follows from it is found from the start only.
  if (old.code[ic]?.data && old.code[ic].start < p + 1 || old.comments[im]?.data && old.comments[im].start < p + 1 || far)
    return fullLex(text, old.dialect, !!old.ansi);
  if (ic < old.code.length && old.code[ic].start < r) r = old.code[ic].start;
  if (im < old.comments.length && old.comments[im].start < r) r = old.comments[im].start;
  const keepC = firstStartingAtOrAfter(old.code, r);
  const keepM = firstStartingAtOrAfter(old.comments, r);
  // Old tokens are reused from the first one past the edit's end and its first character (in new-text coordinates): the
  // text from there on is the old text, and the lexer keeps no state between tokens; a `:name` parameter looks one
  // character back. A GO word on the edited line is lexed again (goUntil).
  const editEndNew = text.length - s;
  let goEnd = text.indexOf("\n", editEndNew);
  goEnd = goEnd < 0 ? text.length : goEnd + 1;
  const out: Lexed = { code: [], comments: [], asked: [], checks: [], rows: [] }, newC = out.code, newM = out.comments;
  const sync: SyncState = { min: editEndNew + 1, goUntil: go ? goEnd : -1, delta, oldCode: old.code, oldCom: old.comments, ci: keepC, mi: keepM, at: -1, keep: keepC, checks: old.checks };
  lexFrom(text, r, old.dialect, out, sync, rules);
  let code: Token[];
  let comments: Token[];
  // marks: computed before the tail is shifted (old coordinates)
  const oldTarget = sync.at >= 0 ? sync.at - delta : Infinity;
  const splice = (from: Token[], own: Token[]): Token[] => {
    const all: Token[] = [];
    for (const m of from) { if (m.start < r) all.push(m); else break; }
    all.push(...own);
    if (sync.at >= 0) for (let i = firstStartingAtOrAfter(from, oldTarget); i < from.length; i++) all.push(from[i]);
    return all;
  };
  const marks = splice(old.marks, newC.filter((t) => isMark(t, old.dialect)));
  const asked = splice(old.asked, out.asked), rows = splice(old.rows, out.rows);
  // What was read above the edit just now is kept too, or each key on a new line of a client's reads it again.
  const checks = [old.checks, out.checks].flatMap((l) => l.slice(0, checksBefore(l, r))), behind = old.checks.slice(checksBefore(old.checks, oldTarget));
  if (sync.at >= 0) {
    // Splice in place: the old stream is evicted from the cache, so its arrays can be reused.
    code = spliceShift(old.code, keepC, sync.ci, newC, delta);
    comments = spliceShift(old.comments, keepM, sync.mi, newM, delta);
  } else {
    code = old.code.slice(0, keepC).concat(newC);
    comments = old.comments.slice(0, keepM).concat(newM);
  }
  const stream: TokenStream = { text, dialect: old.dialect, code, comments, marks, asked, checks, rows };
  if (old.ansi) stream.ansi = true;
  return outdated(stream, rules, r, sync.at, behind) ? fullLex(text, old.dialect, !!old.ansi) : stream;
}

/**
 * The stream after an edit inside rows, or in the blanks behind them, that leaves the token behind them the first one there: only
 * the rows' token changes, and what stands behind it moves.
 */
function withinRows(old: TokenStream, rules: LexRules, text: string, p: number, s: number): TokenStream | undefined {
  const { code, comments } = old, row = old.rows[firstStartingAtOrAfter(old.rows, p) - 1];
  if (!row) return undefined;
  const c = firstStartingAtOrAfter(code, row.end), m = firstStartingAtOrAfter(comments, row.end);
  const next = Math.min(code[c]?.start ?? old.text.length, comments[m]?.start ?? old.text.length);
  if (old.text.length - s > next) return undefined;
  const at: TokenAt = (i) => code[i], n = firstStartingAtOrAfter(code, row.start);
  // COPY's rows stand below the whole line of its `;`.
  let i = statementStart(text, at, rules.rowsWord === "STDIN" ? firstStartingAtOrAfter(code, lineStart(text, code[n - 1].start)) : n - 1, rules.client);
  const reader = rowsReader(text, rules.rowsWord!, i), delta = text.length - old.text.length;
  let now: Rows | null = null;
  while (i < n) now = reader.read(at, ++i) ?? now;
  if (!now || now.start !== row.start || now.end > next + delta || now.unclosed !== row.unclosed) return undefined;
  for (let k = now.end; k < next + delta; k++) if (!isSpace(text.charCodeAt(k))) return undefined;
  row.end = now.end;
  spliceShift(code, c, c, [], delta);
  spliceShift(comments, m, m, [], delta);
  return { ...old, text };
}

/** Whether an edit may close a `"` in rows above it that nothing closed: with a `"`, or by taking one from its `\` or its pair. */
function closesRows(old: TokenStream, text: string, p: number, s: number): boolean {
  if (!old.rows.some((t) => t.unclosed && t.start < p)) return false;
  return [old.text, text].some((x) => { const part = x.slice(Math.max(0, p - 1), x.length - s); return part.includes('"') || part.includes("\\"); });
}

/**
 * Whether an edit may change a `$tag$`: what stands from the first `$` to the last one in the run of names and `$` signs it touches.
 * `p` and `s`: what the two texts share.
 */
function touchesDollar(a: string, b: string, p: number, s: number): boolean {
  const part = (c: number) => c === 36 || isTagChar(c);
  let from = p;
  while (from > 0 && part(a.charCodeAt(from - 1))) from--;
  const tags = (text: string): string => {
    let to = text.length - s;
    while (to < text.length && part(text.charCodeAt(to))) to++;
    const run = text.slice(from, to);
    return run.slice(Math.max(0, run.indexOf("$")), run.lastIndexOf("$") + 1);
  };
  return tags(a) !== tags(b);
}

/**
 * Whether an edit changed how a token it did not touch is read: `stream` as the incremental lex left it, lexed
 * again from `begin` to `from`, where the old tokens go on (-1: they do not). A client's line depends on its own beginning and, for some clients, on what stands above it;
 * rows on the statement before them and on the line that ends them. `behind`: the old states of tokens from `from` on, of
 * which those that still hold are added to the stream's.
 */
function outdated(stream: TokenStream, rules: LexRules, begin: number, from: number, behind: ClientState[]): boolean {
  const { text, code, comments } = stream;
  const at: TokenAt = (i) => code[i];
  if (rules.client && from >= 0) {
    const wrong = (t: Token, limit: ClientLimit) => (limit.end >= 0 && (t.end > limit.end || !!t.cut) ? !t.cut || t.end !== limit.end : !!t.cut);
    // The token that runs over the end of the line the old tokens start on: the edit may have changed how that line begins.
    const first = new ClientLimits(text, rules.client, at, stream.checks, code, begin);
    for (let line = from; ;) {
      let nl = text.indexOf("\n", line);
      if (nl < 0) nl = text.length;
      for (const list of [code, comments]) {
        const t = list[firstStartingAtOrAfter(list, nl) - 1];
        if (!t || t.start < line || t.line || (t.kind !== "string" && t.kind !== "comment") || (t.end <= nl && !t.cut)) continue;
        const limit = first.of(t.start, firstStartingAtOrAfter(code, t.start));
        if (wrong(t, limit) || (limit.asked && !stream.asked.includes(t))) return true;
      }
      if (nl >= text.length || !lineContinues(text, nl, rules.client)) break;
      line = nl + 1;
    }
    const limits = new ClientLimits(text, rules.client, at, stream.checks, code, begin), { lines } = limits;
    // Where the state is the old one again, on a line the edit does not touch, the rest is as it was.
    let nl = text.indexOf("\n", from), k = 0;
    if (nl < 0) nl = text.length;
    let same = false;
    for (let i = firstStartingAtOrAfter(stream.asked, from); i < stream.asked.length && !same; i++) {
      const t = stream.asked[i];
      for (; k < behind.length && behind[k].token.start <= t.start; k++) {
        const { token } = behind[k];
        if (token.start < nl) continue;
        lines.read(at, firstStartingAtOrAfter(code, token.start));
        const now = lines.stateAt(token);
        if (now && sameState(now, behind[k])) { same = true; break; }
      }
      if (same) break;
      const limit = limits.of(t.start, firstStartingAtOrAfter(code, t.start));
      if (!limit.asked || wrong(t, limit)) return true;
    }
    stream.checks = stream.checks.concat(lines.checks, same ? behind.slice(k) : []);
  }
  const { rowsWord } = rules;
  if (rowsWord && (stream.rows.length > 0 || stream.marks.some((m) => m.upper === rowsWord))) {
    // A new line that ends COPY's rows may be the end of any COPY's above.
    if (rowsWord === "STDIN" && hasCopyEnd(text, begin, from < 0 ? text.length : from)) return true;
    // The rows of the statement around the edit, and of the last one above it that may have some: where they end is told below them.
    let nl = from < 0 ? text.length : text.indexOf("\n", from);
    if (nl < 0) nl = text.length;
    let above = firstStartingAtOrAfter(stream.marks, begin) - 1;
    while (above >= 0 && stream.marks[above].upper !== rowsWord) above--;
    if (above >= 0 && rowsChanged(stream, rules, stream.marks[above].start, stream.marks[above].start)) return true;
    return rowsChanged(stream, rules, begin, rowsWord === "STDIN" || from < 0 ? nl : from);
  }
  return false;
}

/** Whether `b` starts on the line that `a` ends on. */
const sameLine = (text: string, a: Token, b: Token | undefined): boolean => !!b && !text.slice(a.end, b.start).includes("\n");

/** Whether the statements from the one around `begin` to the first that ends behind `until` have other rows than `stream` says. */
function rowsChanged(stream: TokenStream, rules: LexRules, begin: number, until: number): boolean {
  const { text, code, rows } = stream;
  const at: TokenAt = (i) => code[i];
  // COPY's rows stand below the whole line of its `;`: one before `begin` on the line counts too.
  let i = statementStart(text, at, firstStartingAtOrAfter(code, rules.rowsWord === "STDIN" ? lineStart(text, begin) : begin), rules.client);
  // The statement above rows may be a comment now, and the first token at hand one behind them.
  let held = firstStartingAtOrAfter(rows, Math.min(begin, code[i]?.start ?? begin));
  if (i >= code.length) return held < rows.length;
  const reader = rowsReader(text, rules.rowsWord!, i);
  for (; i < code.length; i++) {
    const inStatement = !reader.between, found = reader.read(at, i + 1);
    if (found) {
      const has = rows[held++];
      if (!has || has.start !== found.start || has.end !== found.end || !has.unclosed !== !found.unclosed) return true;
    }
    // Where a statement ends behind the edit, the old reading and the new one are the same again. COPY's rows stand below the whole
    // line of its `;`.
    if (inStatement && reader.between && code[i].start >= until && !(rules.rowsWord === "STDIN" && sameLine(text, code[i], code[i + 1]))) break;
  }
  return held < rows.length && rows[held].start < (code[i + 1]?.start ?? text.length);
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
