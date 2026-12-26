// What stands in a script and is no SQL: a command-line client's own lines, and the rows below a statement that loads them.
// An apostrophe there begins no string, so the lexer (lexer.ts) asks here where such text ends:
//  - a string or a comment that starts on a client's line ends with that line. Its words stay ordinary tokens, so whatever
//    reads tokens still sees them, and nothing on the line reaches into the lines below;
//  - the rows are one token (Token.data).
// The sidecar reads both the same way (ClientLines.cs, OracleSplitter, ClickHouseTokenizer), held to it by one fixture both suites read
// (__tests__/fixtures/client-lines.json). COPY's rows are the exception: only the webview sets them apart, because the server
// would get them as SQL, and the write guard has to see what it gets.
// Tokens only, no lexer state: a line's first word counts where a statement may start, which the tokens before it say.
import type { Token } from "./lexer";

/** Whose lines a dialect's scripts may hold: psql's, mysql's, the SQLite and DuckDB shells', or SQL*Plus's. */
export type ClientSyntax = "psql" | "mysql" | "dot" | "sqlplus";

export interface Span { start: number; end: number }

/** The rows of a statement. `unclosed`: with a `"` that would open a value, but nothing closes it. */
export interface Rows extends Span { unclosed?: true }

export type TokenAt = (index: number) => Token | undefined;

/**
 * mysql's commands that take free text and are known without a `\`: the first word where a statement may start. Without HELP and USE,
 * which the server takes too: cut at the line's end, `help 'x⏎'; delete from t;` would hide a DELETE that runs.
 */
const MYSQL_WORDS = new Set(["SYSTEM", "SOURCE", "PROMPT", "PAGER", "TEE", "DELIMITER"]);

/** `PRO[MPT]`: PRO, PROM, PROMP and PROMPT, as SQL*Plus takes them. */
function everyLength(command: string): string[] {
  const [least, rest] = command.replace("]", "").split("[");
  return Array.from({ length: (rest ?? "").length + 1 }, (_, i) => least + (rest ?? "").slice(0, i));
}

/**
 * SQL*Plus commands: the first word of a line, before any statement text, makes the line a client command (OracleSplitter.ClientWords).
 * Without the one-letter forms and the commands that edit SQL*Plus's own buffer, which no script holds.
 */
const SQLPLUS_WORDS = new Set(`ACC[EPT] APPEND ARCHIVE ATTR[IBUTE] BRE[AK] BTI[TLE] CL[EAR] COL[UMN] COMP[UTE] CONN[ECT] COPY DEF[INE]
DESC[RIBE] DISC[ONNECT] ED[IT] EXEC[UTE] EXIT QUIT GET HELP HIST[ORY] HO[ST] INPUT LIST PASSW[ORD] PAU[SE] PRI[NT] PRO[MPT] RECOVER REM[ARK]
REPF[OOTER] REPH[EADER] RUN SAV[E] SET SHO[W] SHUTDOWN SPO[OL] STA[RT] STARTUP STORE TIMI[NG] TTI[TLE] UNDEF[INE] VAR[IABLE] WHENEVER
XQUERY`.split(/\s+/).flatMap(everyLength));
/** `SET x` forms that are SQL, not SQL*Plus. */
const SQL_SET_WORDS = new Set(["TRANSACTION", "ROLE", "CONSTRAINT", "CONSTRAINTS"]);
const PLSQL_UNITS = new Set(["PROCEDURE", "FUNCTION", "PACKAGE", "TRIGGER", "LIBRARY", "JAVA"]);
const CREATE_MODIFIERS = new Set(["EDITIONABLE", "NONEDITIONABLE", "EDITIONING", "FORCE", "NOFORCE", "SHARING", "AND", "RESOLVE", "COMPILE", "NO", "OR"]);
/** As many of a statement's first tokens as beginsPlSql looks at, with room for a few more of the modifiers. */
const UNIT_HEAD = 24;

const isWord = (t: Token | undefined, w?: string) => !!t && (t.kind === "keyword" || t.kind === "ident") && (w === undefined || t.upper === w);
const isQuoted = (t: Token) => t.kind === "string" || t.kind === "qident";
const isPunct = (t: Token | undefined, v: string) => !!t && t.kind === "punct" && t.value === v;
const isBlank = (c: number) => c === 32 || c === 9 || c === 13 || c === 11 || c === 12;
/** The first character from `i` on that is no blank of the line. */
export const skipBlanks = (text: string, i: number): number => {
  while (isBlank(text.charCodeAt(i))) i++;
  return i;
};
const isLetter = (c: number) => (c >= 65 && c <= 90) || (c >= 97 && c <= 122);

/** Only spaces, tabs and carriage returns between `offset` and the start of its line. */
export function startsLine(text: string, offset: number): boolean {
  for (let i = offset - 1; i >= 0; i--) {
    const c = text.charCodeAt(i);
    if (c === 10) return true;
    if (c !== 32 && c !== 9 && c !== 13) return false;
  }
  return true;
}

/** Only spaces, tabs and carriage returns between `offset` and the end of its line. */
export function endsLine(text: string, offset: number): boolean {
  for (let i = offset; i < text.length; i++) {
    const c = text.charCodeAt(i);
    if (c === 10) return true;
    if (c !== 32 && c !== 9 && c !== 13) return false;
  }
  return true;
}

export const lineStart = (text: string, offset: number): number => (offset <= 0 ? 0 : text.lastIndexOf("\n", offset - 1) + 1);

/** The end of the line holding `offset`, before its line break. */
export function lineEnd(text: string, offset: number, nl = lineBreak(text, offset)): number {
  return nl > offset && nl < text.length && text.charCodeAt(nl - 1) === 13 ? nl - 1 : nl;
}

/** The first line break from `offset` on, or the text's end. */
export const lineBreak = (text: string, offset: number): number => {
  const nl = text.indexOf("\n", offset);
  return nl < 0 ? text.length : nl;
};

/** Whether SQL*Plus goes on on the next line: this one ends in a `-`, but not in `--`, which starts a comment. */
function continues(text: string, from: number, end: number): boolean {
  let last = end - 1;
  while (last >= from && isBlank(text.charCodeAt(last))) last--;
  return last >= from && text.charCodeAt(last) === 45 && !(last > from && text.charCodeAt(last - 1) === 45);
}

/** The end of the SQL*Plus command that starts at `start`: its line's, or that of the last line a trailing `-` adds to it. */
export function sqlplusCommandEnd(text: string, start: number): number {
  for (let from = start; ;) {
    const nl = text.indexOf("\n", from);
    if (nl < 0 || !continues(text, from, nl)) return lineEnd(text, from);
    from = nl + 1;
  }
}

/** How far a statement's tokens have come to `WITH FUNCTION name`: 1 behind WITH, 2 behind FUNCTION, 3 behind the name and from there on. */
type Declares = 0 | 1 | 2 | 3;
/**
 * `WITH FUNCTION | PROCEDURE f …` opens a query with PL/SQL in it, also behind the start of another statement (`INSERT INTO t WITH
 * FUNCTION f …`). `WITH function AS (…)` and `WITH function (a) AS (…)` are queries with that name.
 */
const declares = (step: Declares, t: Token): Declares =>
  step === 3 || (step === 2 && (t.kind === "qident" || (isWord(t) && t.upper !== "AS"))) ? 3
    : isWord(t, "WITH") ? 1 : step === 1 && (isWord(t, "FUNCTION") || isWord(t, "PROCEDURE")) ? 2 : 0;

/** Whether a statement is a PL/SQL unit: an anonymous block, stored PL/SQL, `TYPE BODY`, `WITH FUNCTION` (OracleSplitter.IsPlSql). */
export const isPlSql = (code: readonly Token[]): boolean => beginsPlSql(code) || code.reduce(declares, 0) === 3;

/** The unit kind from the first words alone. */
function beginsPlSql(code: readonly Token[]): boolean {
  if (!code.length) return false;
  const first = code[0];
  if (isWord(first, "DECLARE") || isWord(first, "BEGIN") || (first.kind === "operator" && first.value === "<<")) return true;
  if (!isWord(first, "CREATE")) return false;
  let i = 1;
  if (isWord(code[i], "OR") && isWord(code[i + 1], "REPLACE")) i += 2;
  while (i < code.length && isWord(code[i]) && CREATE_MODIFIERS.has(code[i].upper)) i++;
  if (i >= code.length) return false;
  if (isWord(code[i], "TYPE")) return isWord(code[i + 1], "BODY");
  return isWord(code[i]) && PLSQL_UNITS.has(code[i].upper);
}

/** The end of the SQL*Plus command that `t` starts, where a statement may start; -1 when it starts none. `next`: the token behind it. */
export function sqlplusCommandAt(text: string, t: Token, next: Token | undefined): number {
  if (!(t.kind === "operator" ? t.value[0] === "@" || t.value[0] === "!" : isWord(t) && SQLPLUS_WORDS.has(t.upper)) || !startsLine(text, t.start)) return -1;
  const end = sqlplusCommandEnd(text, t.start);
  return isWord(t, "SET") && ((isWord(next) && SQL_SET_WORDS.has(next!.upper)) || commentRunsOver(text, t.end, end)) ? -1 : end;
}

/** Whether one of the comments that follow `from` directly runs over `end`: SQL*Plus has no command with one, SQL may, as between SET and TRANSACTION. */
function commentRunsOver(text: string, from: number, end: number): boolean {
  for (let i = skipBlanks(text, from); text.startsWith("/*", i); ) {
    const close = text.indexOf("*/", i + 2);
    if (close < 0 || close + 2 > end) return true;
    i = skipBlanks(text, close + 2);
  }
  return false;
}

/** The end of the command a `\` starts, or -1 when it starts none. `nl`: the line's break. */
function backslashEnd(text: string, at: number, syntax: ClientSyntax, nl: () => number): number {
  const c = text[at + 1] ?? " ";
  if (syntax === "mysql") {
    // \N is NULL; \G, \g and \c end the statement, and SQL may go on behind them. The others take the rest of the line.
    if (c === "G" || c === "g" || c === "c") return at + 2;
    return c !== "N" && (isLetter(c.charCodeAt(0)) || "!.#?".includes(c)) ? lineEnd(text, at, nl()) : -1;
  }
  // psql: \; and \: are SQL's, \\ goes back to it.
  return ";:\\".includes(c) || /\s/.test(c) || text[at - 1] === "\\" ? -1 : lineEnd(text, at, nl());
}

/** The delimiter that mysql's `DELIMITER` or `\d` line sets, from behind that word to the line's end; "" for none, and for one with a `\`, which mysql refuses. */
const delimiterOf = (text: string, from: number, end: number): string => {
  const said = text.slice(from, end).trim();
  return said.includes("\\") ? "" : said;
};

/** The delimiter that the client's line `line` of a MySQL script sets, `first` its first token; undefined when it sets none. */
export function delimiterSetBy(text: string, line: Span, first: Token): string | undefined {
  const from = first.upper === "DELIMITER" ? first.end : first.value === "\\" && text[first.end] === "d" ? first.end + 1 : -1;
  return from < 0 ? undefined : delimiterOf(text, from, line.end) || undefined;
}

/** What `ClientLines` knows where `token` starts, outside every client's line: enough to read on from there. */
export interface ClientState { token: Token; fresh: boolean; delimiter: string; head: readonly Token[]; declares: Declares; plsql: boolean | null }

/** Whether everything behind the two reads the same, given the same tokens. Inside a PL/SQL unit its first words count no more. */
export function sameState(a: ClientState, b: ClientState): boolean {
  if (a.fresh !== b.fresh || a.plsql !== b.plsql || a.delimiter !== b.delimiter) return false;
  return a.plsql === true || (a.declares === b.declares && a.head.length === b.head.length && a.head.every((t, i) => t === b.head[i]));
}

/** Tokens between two of `ClientLines.checks`. */
const CHECK_EVERY = 256;

/**
 * The client's lines among a script's tokens, read in order. `spans` holds those passed so far; `read` goes on to a later
 * token, so the lexer may ask as it goes along.
 */
export class ClientLines {
  readonly spans: Span[] = [];
  /** States on the way, one every few hundred tokens: after an edit the tokens are read from the one before it, not from the top. */
  readonly checks: ClientState[] = [];
  private checkAt: number;
  /** A statement may start here. SQL*Plus: `head` is empty instead. */
  private fresh: boolean;
  /** What ends a statement: `;`, or what mysql's last `DELIMITER` or `\d` line says. */
  private delimiter = ";";
  private head: Token[] = [];
  private declares: Declares = 0;
  private plsql: boolean | null = null;
  /** The line break found last, for the commands before it: a text on one line may hold thousands. */
  private nl = -1;

  /** From token `next` on, where `from` was the state, or a statement may start (`true`) or not. */
  constructor(private readonly text: string, private readonly syntax: ClientSyntax, private next = 0, from: ClientState | boolean = true) {
    this.fresh = typeof from === "boolean" ? from : from.fresh;
    if (typeof from !== "boolean") {
      this.delimiter = from.delimiter;
      this.head = from.head.slice();
      this.declares = from.declares;
      this.plsql = from.plsql;
    }
    this.checkAt = next + CHECK_EVERY;
  }

  /** The state where `token`, the next one to read, starts; undefined on a client's line. */
  stateAt(token: Token): ClientState | undefined {
    return this.endAt(token.start) >= 0 ? undefined : { token, fresh: this.fresh, delimiter: this.delimiter, head: this.head.slice(), declares: this.declares, plsql: this.plsql };
  }

  /** Reads the tokens before index `n`. */
  read(at: TokenAt, n: number): void {
    for (; this.next < n; this.next++) {
      const t = at(this.next)!, line = this.spans[this.spans.length - 1];
      if (line && t.start < line.end) {
        // psql: the arguments end at a `\\`, and SQL goes on behind it.
        if (this.syntax === "psql" && this.isBackslash(t) && this.text[t.end] === "\\") line.end = t.end + 1;
        continue;
      }
      if (this.next >= this.checkAt) {
        this.checks.push(this.stateAt(t)!);
        this.checkAt = this.next + CHECK_EVERY;
      }
      const end = this.endOf(t, at);
      if (end >= 0) this.spans.push({ start: t.start, end });
      else this.pass(t);
    }
  }

  /** The end of the client's line that holds `offset`, which lies behind every token read; -1 when it stands in SQL. */
  endAt(offset: number): number {
    const line = this.spans[this.spans.length - 1];
    return line && offset < line.end ? line.end : -1;
  }

  private isBackslash(t: Token): boolean {
    return t.kind === "operator" && t.value === "\\";
  }

  private endOf(t: Token, at: TokenAt): number {
    const { text, syntax } = this;
    switch (syntax) {
      case "sqlplus":
        return this.head.length ? -1 : sqlplusCommandAt(text, t, at(this.next + 1));
      case "dot":
        return this.fresh && isPunct(t, ".") && isLetter(text.charCodeAt(t.end)) && startsLine(text, t.start) ? lineEnd(text, t.start) : -1;
      case "mysql":
        if (this.fresh && isWord(t) && MYSQL_WORDS.has(t.upper) && startsLine(text, t.start)) {
          const end = lineEnd(text, t.start), after = skipBlanks(text, t.end);
          if (t.upper === "DELIMITER") {
            this.delimiter = delimiterOf(text, t.end, end) || this.delimiter;
            return end;
          }
          // `prompt: loop` is a label, and behind a comment a `:` may still come.
          if (text[after] !== ":" && !text.startsWith("/*", after)) return end;
        }
    }
    if (!this.isBackslash(t)) return -1;
    const end = backslashEnd(text, t.start, syntax, () => (this.nl = this.nl < t.start ? lineBreak(text, t.start) : this.nl));
    if (syntax === "mysql" && end >= 0) {
      if (end === t.start + 2 && "Ggc".includes(text[t.end])) this.fresh = true;
      else if (text[t.end] === "d") this.delimiter = delimiterOf(text, t.end + 1, end) || this.delimiter;
    }
    return end;
  }

  private pass(t: Token): void {
    if (this.syntax !== "sqlplus") {
      // `END$$` is one word with the delimiter `$$`, and `//` is two operators.
      this.fresh = this.delimiter === ";" ? isPunct(t, ";") : !isQuoted(t) && this.text.endsWith(this.delimiter, t.end);
      return;
    }
    if ((t.kind === "operator" && t.value === "/" && startsLine(this.text, t.start) && endsLine(this.text, t.end))
      || (isPunct(t, ";") && !(this.plsql ??= this.declares === 3 || beginsPlSql(this.head)))) {
      this.head = [];
      this.declares = 0;
      this.plsql = null;
      return;
    }
    this.declares = declares(this.declares, t);
    if (this.head.length < UNIT_HEAD) this.head.push(t);
  }
}

/**
 * Whether the line at `offset` begins as a client's line does, or SQL*Plus adds it to the one above, which ends in a `-`: what
 * stands above it decides whether it is one.
 */
export function beginsAsClientLine(text: string, offset: number, syntax: ClientSyntax): boolean {
  if (syntax === "psql") return false;
  const start = lineStart(text, offset), i = skipBlanks(text, start);
  if (i < offset) {
    const c = text[i];
    if (syntax === "dot") return c === "." && isLetter(text.charCodeAt(i + 1));
    let e = i;
    while (isLetter(text.charCodeAt(e))) e++;
    const word = text.slice(i, e).toUpperCase();
    if (syntax === "mysql") return MYSQL_WORDS.has(word);
    if (c === "@" || c === "!" || SQLPLUS_WORDS.has(word)) return true;
  }
  return syntax === "sqlplus" && start > 0 && continues(text, lineStart(text, start - 1), start - 1);
}

/** Whether a `\` stands before `offset` on its line: psql and mysql take a command anywhere on it. */
export function hasBackslashBefore(text: string, offset: number, syntax: ClientSyntax): boolean {
  if (syntax !== "psql" && syntax !== "mysql") return false;
  return text.slice(lineStart(text, offset), offset).includes("\\");
}

/** Whether the line that ends at the line break `nl` goes on on the next one (SQL*Plus). */
export const lineContinues = (text: string, nl: number, syntax: ClientSyntax): boolean =>
  syntax === "sqlplus" && continues(text, lineStart(text, nl), nl);

// ---- rows ----

/** Finds the rows of a script's statements as its tokens go by. */
export interface RowsReader {
  /** Reads the tokens before index `n`: the rows that stand behind the last of them, or null. */
  read(at: TokenAt, n: number): Rows | null;
  /** The next token starts a statement. */
  readonly between: boolean;
  /** Where the statement starts whose rows were found last. */
  readonly head: number;
}

/** Reads from token `next` on, a statement's first. `word`: what the rows may follow (LexRules.rowsWord). */
export const rowsReader = (text: string, word: "FORMAT" | "STDIN", next = 0): RowsReader =>
  word === "FORMAT" ? new InsertRows(text, next) : new CopyRows(text, next);

/** The index of the first token of the statement that token `i` stands in. A `;` on psql's line ends none. */
export function statementStart(text: string, at: TokenAt, i: number, syntax: ClientSyntax | undefined): number {
  for (;;) {
    while (i > 0 && !isPunct(at(i - 1), ";")) i--;
    if (i === 0 || syntax !== "psql") return i;
    const semicolon = at(i - 1)!.start, line = lineStart(text, semicolon);
    let first = i - 1;
    while (first > 0 && at(first - 1)!.start >= line) first--;
    const lines = new ClientLines(text, syntax, first, false);
    lines.read(at, i);
    if (lines.endAt(semicolon) < 0) return i;
    i = first;
  }
}

/** Never a format's name: the statement that stands below an `INSERT … FORMAT` whose name is still to be typed. */
const STATEMENT_WORDS = new Set(["SELECT", "WITH", "INSERT", "CREATE", "ALTER", "DROP", "DELETE", "UPDATE", "TRUNCATE", "SET", "USE", "SHOW", "EXPLAIN", "SYSTEM", "OPTIMIZE", "SETTINGS"]);

/** ClickHouse: the rows behind `INSERT … FORMAT name`. `Values` has SQL literals and is left to the lexer. */
class InsertRows implements RowsReader {
  head = 0;
  private place: "start" | "insert" | "name" | "other" = "start";
  /** Behind INSERT's SELECT: the rows come from there, not from the text, unless it reads them through `input('…')`. */
  private select = false;
  private input = false;
  private depth = 0;
  /** The line break found last (ClientLines.nl). */
  private nl = -1;

  constructor(private readonly text: string, private next: number) {}

  get between(): boolean {
    return this.place === "start";
  }

  read(at: TokenAt, n: number): Rows | null {
    let rows: Rows | null = null;
    for (; this.next < n; this.next++) {
      const t = at(this.next)!, { place } = this;
      rows = null;
      if (isPunct(t, ";")) {
        this.place = "start";
        this.depth = 0;
        this.select = this.input = false;
      } else if (place === "start") {
        this.place = isWord(t, "INSERT") ? "insert" : "other";
        this.head = t.start;
      } else if (place === "name" && (isWord(t) || t.kind === "qident" || !this.select)) {
        this.place = "other";
        // The server takes `FORMAT "CSV"` too.
        if ((isWord(t) && !STATEMENT_WORDS.has(t.upper) || t.kind === "qident" && !t.open) && t.upper !== "VALUES") {
          if (this.nl < t.end) this.nl = lineBreak(this.text, t.end);
          rows = formatRows(this.text, t, this.nl);
        }
      } else if (place === "other") continue;
      else {
        const prev = at(this.next - 1);
        this.place = "insert"; // `format(…)` and `format = 1` in a SELECT name no format
        if (t.kind === "punct") {
          this.depth = t.value === "(" ? this.depth + 1 : t.value === ")" ? Math.max(0, this.depth - 1) : this.depth;
          if (this.select && t.value === "(" && isWord(prev, "INPUT")) this.input = true;
        } else if (!isWord(t) || this.depth > 0) continue;
        else if (t.upper === "SELECT" || t.upper === "WITH") this.select = true;
        else if (!this.select && (t.upper === "VALUES" || t.upper === "WATCH")) this.place = "other";
        else if (t.upper === "FORMAT" && (!this.select || this.input) && !isPunct(prev, ".") && !isPunct(prev, ",") && !isWord(prev, "INTO") && !isWord(prev, "TABLE")) this.place = "name";
      }
    }
    return rows;
  }
}

/**
 * The rows behind the format's name; null when there are none. To the server everything behind the name is data. Here it ends
 * at the first `;` that ends its line (a `--` comment may follow) or starts it, and for rows on FORMAT's own line at the first
 * one. In CSV and JSON a `;` in `"…"` is a value's, on whichever line. `nl`: the break of FORMAT's line.
 */
function formatRows(text: string, name: Token, nl: number): Rows | null {
  let start = skipBlanks(text, name.end);
  const own = start < nl ? nl : -1;
  while (start < text.length && (isBlank(text.charCodeAt(start)) || text.charCodeAt(start) === 10)) start++;
  if (start >= text.length || text[start] === ";") return null;
  let quotes = name.upper.includes("JSON") ? "json" : name.upper.startsWith("CSV") ? "csv" : "";
  let end = text.length, unclosed = false;
  for (let p = start; p < text.length; p++) {
    const c = text.charCodeAt(p);
    // Outside a value a `\"` opens none: one that nothing closes would be read to the text's end by each statement.
    if (c === 92 && quotes === "json" && '"\\'.includes(text[p + 1] ?? " ")) p++;
    else if (c === 34 && quotes && (quotes === "json" || startsField(text, p, start))) {
      const close = closingQuote(text, p, quotes === "json");
      if (close >= 0) p = close;
      else {
        quotes = ""; // a `"` that opens nothing
        unclosed = true;
      }
    } else if (c === 59) {
      const after = skipBlanks(text, p + 1);
      if (p < own || after >= text.length || text.charCodeAt(after) === 10 || text.startsWith("--", after) || startsLine(text, p)) { end = p; break; }
    }
  }
  while (isBlank(text.charCodeAt(end - 1)) || text.charCodeAt(end - 1) === 10) end--;
  return unclosed ? { start, end, unclosed } : { start, end };
}

/** CSV: a `"` opens a value only at a field's start; `5" pipe` holds one. */
function startsField(text: string, p: number, start: number): boolean {
  let i = p - 1;
  while (i >= start && isBlank(text.charCodeAt(i))) i--;
  return i < start || "\n,;|:".includes(text[i]);
}

/** The `"` that closes the one at `open`, or -1: JSON escapes one with a `\`, CSV doubles it. */
function closingQuote(text: string, open: number, json: boolean): number {
  for (let i = text.indexOf('"', open + 1); i >= 0; i = text.indexOf('"', i + 1)) {
    if (json) {
      let from = i;
      while (from > open + 1 && text.charCodeAt(from - 1) === 92) from--;
      if ((i - from) % 2 === 0) return i;
    } else if (text.charCodeAt(i + 1) !== 34) return i;
    else i++;
  }
  return -1;
}

/**
 * psql: the rows below `COPY … FROM STDIN` and its `;` or `\g`, and below `\copy … from stdin`, up to and with the `\.` line
 * that ends them. Without such a line the text is read as SQL, as psql would never get to it.
 */
class CopyRows implements RowsReader {
  head = 0;
  private readonly lines: ClientLines;
  /** The statement's first token, and whether COPY … FROM STDIN was read. psql's lines are no part of it. */
  private first: Token | undefined;
  private stdin = false;
  /** psql's command that is being read: `\` and its name. */
  private command = { start: -1, name: "" };
  private last: number | undefined;

  constructor(private readonly text: string, private next: number) {
    this.lines = new ClientLines(text, "psql", next);
  }

  get between(): boolean {
    return !this.first;
  }

  read(at: TokenAt, n: number): Span | null {
    let rows: Span | null = null;
    for (; this.next < n; this.next++) {
      const t = at(this.next)!, stdin = isWord(t, "STDIN") && isWord(at(this.next - 1), "FROM");
      rows = null;
      this.lines.read(at, this.next + 1);
      if (this.lines.endAt(t.start) >= 0) {
        const { command } = this;
        if (t.start === this.lines.spans[this.lines.spans.length - 1].start) this.command = { start: t.start, name: "" };
        else if (t.start === command.start + 1 && isWord(t)) {
          command.name = t.upper;
          // They send what was typed so far, or forget it.
          if (t.upper[0] === "G" || SENDING.has(t.upper)) {
            if (this.stdin) rows = this.below(t, this.first!.start);
            this.first = undefined;
            this.stdin = false;
          }
        } else if (stdin && command.name === "COPY") rows = this.below(t, command.start);
      } else if (isPunct(t, ";")) {
        if (this.stdin) rows = this.below(t, this.first!.start);
        this.first = undefined;
        this.stdin = false;
      } else {
        this.first ??= t;
        if (stdin && isWord(this.first, "COPY")) this.stdin = true;
      }
    }
    return rows;
  }

  /** The rows below the line of `t`. */
  private below(t: Token, head: number): Span | null {
    const { text } = this, nl = text.indexOf("\n", t.end);
    if (nl < 0 || (this.last ??= lastCopyEnd(text)) < nl) return null;
    let p = text.indexOf("\n\\.", nl), start = nl + 1;
    while (!isCopyEnd(text, p)) p = text.indexOf("\n\\.", p + 1);
    while (isBlank(text.charCodeAt(start)) || text.charCodeAt(start) === 10) start++;
    this.head = head;
    return { start, end: p + 3 };
  }
}

/** psql's commands beside `\g…` that end what was typed so far. */
const SENDING = new Set(["CROSSTABVIEW", "R", "RESET", "WATCH"]);

/** Whether the `\.` behind the line break `p` stands alone on its line, which ends COPY's rows. */
const isCopyEnd = (text: string, p: number): boolean => p + 3 >= text.length || lineEnd(text, p + 3) === p + 3;

/** The line break before the last line that ends COPY's rows; -1 when the text has none. */
function lastCopyEnd(text: string): number {
  let p = text.lastIndexOf("\n\\.");
  while (p > 0 && !isCopyEnd(text, p)) p = text.lastIndexOf("\n\\.", p - 1);
  return p > 0 || (p === 0 && isCopyEnd(text, 0)) ? p : -1;
}

/** Whether a line that begins with `\.`, as the one that ends COPY's rows does, starts from the line of `from` up to `to`. */
export function hasCopyEnd(text: string, from: number, to: number): boolean {
  const line = Math.max(0, lineStart(text, from) - 1);
  return text.slice(line, to + 3).includes("\n\\.");
}
