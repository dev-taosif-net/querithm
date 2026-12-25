// Format: which parts of a script the bundled sql-formatter gets (all engines but SQL Server and CQL), whether what it gives back
// still means the same (CQL too), and whether a quote looks misplaced (`strayQuote`, every engine). The formatter reads a client's own
// lines (clientLines.ts) and the rows below a statement as SQL, so they stay as written and only the SQL between them is laid
// out. The boundaries are the tier-1 lexer's (§15 rule 6).
import type { Dialect } from "../ipc/contract";
import { ClientLines, lineBreak, rowsReader, type Span } from "./completion/clientLines";
import { clientOf, firstStartingAtOrAfter, getStream, rowsWordOf, tokenize, type Token } from "./completion/lexer";
import { NEWLINE_VERBS } from "./completion/keywords";
import { oracleStatements } from "./completion/oracleStatements";
import { lastStartingBefore } from "./completion/scanner";

export const CHANGED = "This script stays as it is: formatting it would change more than its layout.";

/**
 * The parts of `text` that are no SQL to lay out, in order: a client's lines, a statement with rows below it, `;` included, and
 * what stands between mysql's `DELIMITER //` and `DELIMITER ;`, whose `//` the formatter would take apart.
 */
export function keptParts(text: string, dialect: Dialect): Span[] {
  const { code: T, rows } = getStream(text, dialect), parts = clientLinesOf(text, dialect), word = rowsWordOf(dialect);
  if (rows.length && word) {
    const reader = rowsReader(text, word);
    for (let i = 0; i < T.length; i++) {
      const found = reader.read((k) => T[k], i + 1);
      if (!found) continue;
      const next = word === "FORMAT" ? T[firstStartingAtOrAfter(T, found.end)] : undefined;
      parts.push({ start: reader.head, end: isSemicolon(next) ? next!.end : found.end });
    }
  }
  if (dialect === "mySql") {
    let open: Span | undefined;
    for (const line of [...parts]) {
      const first = T[firstStartingAtOrAfter(T, line.start)];
      if (first.upper !== "DELIMITER") continue;
      const own = text.slice(first.end, line.end).trim() !== ";";
      if (open) open.end = line.end;
      if (!own) open = undefined;
      else if (!open) parts.push((open = { start: line.start, end: line.end }));
    }
    if (open) open.end = text.length;
  }
  // One may stand in another: psql's `\copy` line in its rows' part, `source` between two DELIMITER lines.
  return merged(parts);
}

/** The spans in order, those that overlap as one. */
function merged(spans: Span[]): Span[] {
  const out: Span[] = [];
  for (const span of spans.sort((a, b) => a.start - b.start)) {
    const last = out[out.length - 1];
    if (last && span.start < last.end) last.end = Math.max(last.end, span.end);
    else out.push({ start: span.start, end: span.end });
  }
  return out;
}

const isSemicolon = (t: Token | undefined) => t?.kind === "punct" && t.value === ";";

/** The lines of `text` that only a command-line client reads, in order. */
export function clientLinesOf(text: string, dialect: Dialect): Span[] {
  const syntax = clientOf(dialect);
  if (!syntax) return [];
  const T = getStream(text, dialect).code, lines = new ClientLines(text, syntax);
  lines.read((i) => T[i], T.length);
  return lines.spans;
}

/** `text` with the SQL between its kept parts laid out by `layOut`. An error names the place in the whole text. */
export function formatBetween(text: string, parts: readonly Span[], layOut: (sql: string) => string): string {
  if (!parts.length) return layOut(text);
  let out = "", at = 0;
  for (const part of [...parts, { start: text.length, end: text.length }]) {
    const sql = text.slice(at, part.start), body = sql.trim();
    if (body === "") out += sql;
    else {
      const before = sql.indexOf(body);
      let done: string;
      try {
        done = layOut(body);
      } catch {
        // Once more on its own line, so that the message has the right one.
        const from = at + before, line = text.lastIndexOf("\n", from - 1) + 1;
        done = layOut((from === 0 ? "" : "\n".repeat(text.slice(0, line).split("\n").length - 1) + " ".repeat(from - line)) + body);
      }
      out += sql.slice(0, before) + done.trim() + sql.slice(before + body.length);
    }
    out += text.slice(part.start, part.end);
    at = part.end;
  }
  return out;
}

/**
 * Why `text` is better not laid out, or undefined: a quote on a line that the lexer does not know for a client's seems to begin a
 * string. Below `R it's` the string ends at the next `'`, and from there on code and strings are the wrong way round. A comment is
 * cut where such a string ends in it: `-- the users' table; delete from b;`, whose `delete` the formatter would make code. So in a
 * text with a string over several lines each string is looked at, and the text refused when
 * - a word that is no keyword stands directly behind the string (`-- it's old`): hardly any SQL has one,
 * - or the string's text, read alone, ends in a comment, and either a string over several lines begins directly behind a word, as
 *   `it's` does, or the comment goes on behind the string: with a `*\/`, or on the `--` line with a statement's first word or with
 *   a `;` and more code. SQL Server's scripts often hold SQL in strings (`N'select 1⏎-- x'; exec (@s);`): there the comment going
 *   on does not count.
 * So is a text with a `*\/` in its code. What Format leaves as it is may hold anything (`keptParts`, a PL/SQL unit).
 * A selection goes from `from` to `until`: strings behind it are not looked at, and a part that it cuts is not left as it is.
 * `above`: what stands before `text`, for the numbers of its lines.
 */
export function strayQuote(text: string, dialect: Dialect, from = text.length, until = text.length, above = ""): string | undefined {
  const { code, comments } = getStream(text, dialect), lineOf = (offset: number) => (above + text.slice(0, offset)).split("\n").length;
  let parts: Span[] | undefined, executable: number | undefined, close = -1, open = -1, nl = -1, several = false, astray = false;
  const isString = (t: Token) => t.kind === "string" && !t.data;
  const isLong = (t: Token) => text.slice(t.start, t.end).includes("\n");
  const kept = (t: Token) => {
    parts ??= merged([...partsLeftAlone(text, dialect).filter((p) => p.end <= from || (p.start >= from && p.end <= until)), ...clientLinesOf(text, dialect)]);
    return t.end <= (parts[lastStartingBefore(parts, t.start + 1)]?.end ?? -1);
  };
  /**
   * Whether the first `*\/` behind `t` has no `/*` of its own there. None counts in a string on one line, or right before a digit
   * (cron's `*\/5`) or a `*` (HTTP's `*\/*`).
   */
  const closesNone = (t: Token) => {
    for (let at = t.end; close < t.end;) {
      const next = text.indexOf("*/", at), held = code[lastStartingBefore(code, next)], c = text.charCodeAt(next + 2);
      if (next < 0) close = text.length;
      else if (held && next < held.end && isString(held) && !held.open && !isLong(held)) at = held.end;
      else if (c === 42 || (c >= 48 && c <= 57)) at = next + 2;
      else close = next;
    }
    if (open < t.end) open = text.indexOf("/*", t.end) >>> 0; // none: past every text
    return close < Math.min(open, text.length);
  };
  /** The first token behind token `i` that passes `test`. `i` only grows, so each token is looked at once. */
  const firstBehind = (test: (k: number) => boolean) => { let at = -1; return (i: number) => { if (at <= i) for (at = i + 1; at < code.length && !test(at);) at++; return at; }; };
  const semicolon = firstBehind((k) => isSemicolon(code[k])), statement = firstBehind((k) => beginsStatement(code, k));
  /** Whether a statement, or more code behind a `;`, stands on the line on which token `i` ends. */
  const goesOn = (i: number) => {
    if (nl < code[i].end) nl = lineBreak(text, code[i].end);
    return Math.min(code[statement(i)]?.start ?? nl, code[semicolon(i) + 1]?.start ?? nl) < nl;
  };
  /** Whether a `*\/` at `at` may end MySQL's `/*! … *\/`: the lexer ends that at the first one, a comment's in it. */
  const endsExecutable = (at: number) => {
    executable ??= comments.find((c) => dialect === "mySql" && text.startsWith("/*!", c.start) && text.slice(c.start + 2, c.end).includes("/*"))?.start ?? Infinity;
    return executable < at;
  };
  for (const t of code) {
    if (!isString(t) || !isLong(t) || kept(t)) continue;
    several = true;
    if (!t.tag && behindWord(text, t.start, dialect)) { astray = true; break; }
  }
  for (let i = 0; i < code.length && code[i].start < until; i++) {
    const t = code[i];
    if (t.value === "*" && code[i + 1]?.value === "/" && code[i + 1].start === t.end && !kept(t) && !endsExecutable(t.start))
      return `Line ${lineOf(t.start)} ends a comment that begins nowhere. Check the quotes and comments above it to format the text.`;
    if (!several || !isString(t) || t.open) continue;
    const word = !t.tag && isWordChar(text.charCodeAt(t.end)) && code[i + 1]?.kind !== "keyword";
    if (!word) {
      const found = cutComment(text, t, astray, dialect);
      if (!found || (!astray && (dialect === "tsql" || !(found.open ? closesNone(t) : goesOn(i))))) continue;
    }
    if (kept(t)) continue;
    const last = lineOf(t.end), first = lineOf(t.start);
    return last === first ? `A quote on line ${last} may stand in a comment. Check the quotes up to that line to format the text.`
      : `The quote on line ${last} ends a text that starts on line ${first}, ${word ? "and a word follows it directly" : "but it may stand in a comment"}. Check the quotes on both lines to format the text.`;
  }
  return undefined;
}

/** The parts of `text` that Format leaves as they are: Oracle's PL/SQL units and SQL*Plus lines, the other engines' `keptParts`. */
const partsLeftAlone = (text: string, dialect: Dialect): Span[] =>
  dialect === "oracle" ? oracleStatements(text).filter((s) => s.kind !== "sql") : keptParts(text, dialect);

/**
 * The comment that string `t`'s text ends inside of. Behind a stray quote its own line is the client's, so the text is read from
 * the next line on too, and its last line alone, as a line between may hold another quote. Unless the text has a stray quote, a
 * comment counts only as people write one: with a word in it, and behind a blank or a `;`. `'-----'`, `'-- done'`, `'image/*'`,
 * `'a--b'`, `'Apt. #4'` and a URL's `//` or `#` are values, and `/*+` begins a hint.
 */
function cutComment(text: string, t: Token, astray: boolean, dialect: Dialect): Token | undefined {
  const end = t.end - (t.tag ?? 1), begin = opening(text, t), nl = text.slice(begin, end).indexOf("\n");
  const lastIn = (from: number) => {
    const own = text.slice(from, end), last = tokenize(own, dialect).at(-1);
    if (last?.kind !== "comment" || last.end < own.length || !(last.line || last.open)) return undefined;
    if (astray) return last;
    const at = from + last.start;
    if (at === begin ? nl < 0 : !" \t\r\n;".includes(text[at - 1])) return undefined;
    const c = text.charCodeAt(at + 1);
    if ((text[at] === "#" && c >= 48 && c <= 57) || text.startsWith("/*+", at)) return undefined;
    for (let k = at; k < end; k++) if (isWordChar(text.charCodeAt(k))) return last;
    return undefined;
  };
  return nl < 0 ? lastIn(begin) : lastIn(text.lastIndexOf("\n", end - 1) + 1) ?? lastIn(begin + nl + 1) ?? lastIn(begin);
}

/** Where a string's text begins, behind its prefix and quote or its `$tag$`. */
function opening(text: string, t: Token): number {
  let at = t.start;
  if (t.tag) return at + t.tag;
  while (at < t.end && text[at] !== "'" && text[at] !== '"') at++;
  return at + 1;
}

/** Whether a word ends right before a string's start `at`. The string has its prefix (`N'…'`) but for MySQL's `_utf8'…'`. */
function behindWord(text: string, at: number, dialect: Dialect): boolean {
  let from = at;
  while (from > 0 && isWordChar(text.charCodeAt(from - 1))) from--;
  return from < at && !(dialect === "mySql" && text[from] === "_");
}

const FIRST_WORDS = new Set([...NEWLINE_VERBS, "REPLACE", "GRANT", "REVOKE", "RENAME", "COMMIT", "ROLLBACK", "OPTIMIZE"].filter((w) => w !== "WITH" && w !== "DECLARE"));
/** What stands before such a word inside a statement: `ON CONFLICT DO UPDATE SET`, `FOR UPDATE`, `UNION ALL SELECT`, `ON COMMIT DROP`. */
const GOES_BEFORE = new Set(["DO", "KEY", "FOR", "ON", "UPDATE", "UNION", "ALL", "DISTINCT", "EXCEPT", "INTERSECT", "MINUS", "AS", "THEN", "OR", "COMMIT", "WITH", "CHARACTER"]);
const wordAt = (code: Token[], k: number): string => (code[k]?.kind === "keyword" || code[k]?.kind === "ident" ? code[k].value.toUpperCase() : "");

/** Whether token `k` is a statement's first word: no function's name, and no part of the expression or statement before it. */
function beginsStatement(code: Token[], k: number): boolean {
  if (!FIRST_WORDS.has(wordAt(code, k)) || code[k + 1]?.value === "(") return false;
  const before = code[k - 1];
  return !before || (before.kind !== "operator" && !["(", ",", "."].includes(before.value) && !GOES_BEFORE.has(wordAt(code, k - 1)));
}

const isWordChar = (c: number): boolean => (c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || c === 95 || c > 127;

/**
 * Whether two texts hold the same comments, strings and quoted names, in the same order. A layout moves only what stands between
 * them; when one is gone or new, the text was read in two ways, and a comment may have become a statement.
 */
export function sameLiterals(a: string, b: string, dialect: Dialect): boolean {
  const x = literals(a, dialect), y = literals(b, dialect);
  return x.length === y.length && x.every((s, i) => s === y[i]);
}

/** A comment's own lines are indented anew with it, so its blanks do not count. */
const literals = (text: string, dialect: Dialect): string[] =>
  tokenize(text, dialect).filter(isLiteral).map((t) => (t.kind === "comment" ? text.slice(t.start, t.end).split(/\s+/).join(" ").trim() : text.slice(t.start, t.end)));

/** A token whose start and end decide what the text around it means. */
export const isLiteral = (t: Token): boolean => t.kind === "comment" || t.kind === "string" || t.kind === "qident";
