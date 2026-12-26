// Format: which parts of a script the bundled sql-formatter gets (all engines but SQL Server and CQL), whether what it gives back
// still means the same (CQL too), and whether a quote looks misplaced (`strayQuote`, every engine). The formatter reads a client's own
// lines (clientLines.ts) and the rows below a statement as SQL, so they stay as written and only the SQL between them is laid
// out. The boundaries are the tier-1 lexer's (§15 rule 6).
import type { Dialect } from "../ipc/contract";
import { ClientLines, delimiterSetBy, lineEnd, rowsReader, type Span } from "./completion/clientLines";
import { clientOf, firstStartingAtOrAfter, getStream, isSpace, rowsWordOf, tokenize, type Token } from "./completion/lexer";
import { NEWLINE_VERBS, RESERVED_SOMEWHERE } from "./completion/keywords";
import { oracleStatements } from "./completion/oracleStatements";
import { lastStartingBefore } from "./completion/scanner";

/** Why the script stays as it is when its layout would not be all that changes; `line`: where. */
export const stays = (line?: number): string => `This script stays as it is: formatting ${line ? `line ${line}` : "it"} would change more than its layout.`;
export const CHANGED = stays();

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
  parts.push(...delimitedParts(text, dialect));
  // One may stand in another: psql's `\copy` line in its rows' part, `source` between two DELIMITER lines.
  return merged(parts);
}

/** What stands between mysql's `DELIMITER //` and `DELIMITER ;` (or `\d //` and `\d ;`), or the text's end, with the two lines. */
export function delimitedParts(text: string, dialect: Dialect): Span[] {
  if (dialect !== "mySql") return [];
  const { code: T } = getStream(text, dialect), parts: Span[] = [];
  let open: Span | undefined;
  for (const line of clientLinesOf(text, dialect)) {
    const set = delimiterSetBy(text, line, T[firstStartingAtOrAfter(T, line.start)]);
    if (!set) continue;
    if (open) open.end = line.end;
    if (set === ";") open = undefined;
    else if (!open) parts.push((open = { start: line.start, end: line.end }));
  }
  if (open) open.end = text.length;
  return parts;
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
 * With both apostrophes on one line no string is a long one: `REM don't run, it's old; delete from b;`. There the text is refused when
 * - a word stands directly behind a string, or the string begins behind one as an apostrophe does (`isProse`), and the line goes on
 *   with a statement's first word or with a `;` and more code,
 * - or a word stands directly behind a string whose text ends in a comment (`'C:\', 1 -- it's old`),
 * - or, on MySQL, a string may end at a `\'` in it, as under NO_BACKSLASH_ESCAPES, and a word stands directly behind it, or on its line
 *   a string's text ends in a comment that goes on.
 * With one apostrophe on each of two such lines (`REM don't run`, `REM the users' list; delete from b;`) the string between them begins as
 * an apostrophe does, and is a long one: all in between was read inside out.
 * So is a text with a `*\/` in its code. What Format leaves as it is may hold anything (`keptParts`, a PL/SQL unit).
 * A selection goes from `from` to `until`: strings behind it are not looked at, and a part that it cuts is not left as it is. The signs
 * of one line, or of two, do not count above it, where everything is read right again; those of a text with a long string do.
 * `above`: what stands before `text`, for the numbers of its lines.
 */
export function strayQuote(text: string, dialect: Dialect, from = text.length, until = text.length, above = ""): string | undefined {
  const { code, comments } = getStream(text, dialect), lineOf = (offset: number) => (above + text.slice(0, offset)).split("\n").length;
  let parts: Span[] | undefined, executable: number | undefined, close = -1, open = -1, nl = -1, doubt = -1, several = false, astray = false;
  const selected = from < until ? from : 0;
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
  /** The end of the line on which token `i` ends. */
  const lineEndOf = (i: number) => (nl = nl < code[i].end ? lineEnd(text, code[i].end) : nl);
  /** Whether a statement, or more code behind a `;`, stands on the line on which token `i` ends. */
  const goesOn = (i: number) => Math.min(code[statement(i)]?.start ?? text.length, code[semicolon(i) + 1]?.start ?? text.length) < lineEndOf(i);
  /** Whether the text of string `i`, from `begin` on, ends in a comment that goes on behind the string. */
  const cutsComment = (i: number, begin?: number) => {
    const found = cutComment(text, code[i], astray, dialect, begin);
    return !!found && (astray || (dialect !== "tsql" && (found.open ? closesNone(code[i]) : goesOn(i))));
  };
  /** Whether a `*\/` at `at` may end MySQL's `/*! … *\/`, MariaDB's `/*M! … *\/` or TiDB's `/*T! … *\/`: the lexer ends that at the first one, a comment's in it. */
  const endsExecutable = (at: number) => {
    executable ??= comments.find((c) => dialect === "mySql" && ["/*!", "/*M!", "/*T!"].some((s) => text.startsWith(s, c.start)) && text.slice(c.start + 2, c.end).includes("/*"))?.start ?? Infinity;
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
    if (!isString(t) || t.open) continue;
    const word = !t.tag && isWordChar(text.charCodeAt(t.end)) && code[i + 1]?.kind !== "keyword";
    const early = dialect === "mySql" ? earlyEnd(text, t) : undefined;
    if (early) doubt = lineEndOf(i);
    // The signs of one line or two, where the selection reaches the string's end.
    const onLine = () => lineEndOf(i) > selected && (
      (word && !goesWithString(code, i + 1) && (!!early || (hasLetter(text, t) && goesOn(i)) || !!cutComment(text, t, false, dialect)))
      || (t.start < doubt && (cutsComment(i) || (!!early && cutsComment(i, early))))
      || (isProse(text, code, i, dialect) && (isLong(t) || goesOn(i))));
    if (!(several && (word || cutsComment(i))) && !onLine() || kept(t)) continue;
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
 * `'a--b'`, `'Apt. #4'` and a URL's `//` or `#` are values (not `#1 users'`), and `/*+` begins a hint.
 */
function cutComment(text: string, t: Token, astray: boolean, dialect: Dialect, begin = opening(text, t)): Token | undefined {
  const end = t.end - (t.tag ?? 1), nl = text.slice(begin, end).indexOf("\n");
  const lastIn = (from: number) => {
    const own = text.slice(from, end), last = tokenize(own, dialect).at(-1);
    if (last?.kind !== "comment" || last.end < own.length || !(last.line || last.open)) return undefined;
    if (astray) return last;
    const at = from + last.start;
    // `'-- done'` is a value; behind an early end (`'C:\'-- x'`) the comment stands in the code.
    if (at === begin ? nl < 0 && begin === opening(text, t) : !" \t\r\n;".includes(text[at - 1])) return undefined;
    if ((text[at] === "#" && isNumber(text, at + 1, end)) || text.startsWith("/*+", at)) return undefined;
    for (let k = at; k < end; k++) if (isWordChar(text.charCodeAt(k))) return last;
    return undefined;
  };
  return nl < 0 ? lastIn(begin) : lastIn(text.lastIndexOf("\n", end - 1) + 1) ?? lastIn(begin + nl + 1) ?? lastIn(begin);
}

/** Whether a number stands at `at` with no word behind it up to `end`: `4`, `12-B`. */
function isNumber(text: string, at: number, end: number): boolean {
  if (!isDigit(text.charCodeAt(at))) return false;
  while (at < end && !isSpace(text.charCodeAt(at))) at++;
  while (at < end && !isWordChar(text.charCodeAt(at))) at++;
  return at >= end;
}

/** What an apostrophe is followed by inside an English word: `don't`, `it's`, `we're`. */
const ENDINGS = new Set(["t", "s", "re", "ll", "ve", "d", "m"]);
/** Letters that some engine's string begins with: `N'…'`, `E'…'`, `X'…'`. */
const PREFIXES = new Set(["N", "E", "X", "B", "Q", "NQ"]);
/** What the word before an apostrophe inside a word ends in when it has more than three letters: `jusqu'à`, `dell'acqua`. */
const ELIDED = ["QU", "LL", "AUJOURD"];
/** Words that SQL also writes directly before or behind a string (`like'%a'escape'!'`), whether or not the engine's lexer knows them. */
const AROUND_STRINGS = new Set([...RESERVED_SOMEWHERE, "UESCAPE", "DELIMITER", "TIME", "TIMESTAMP", "TIMESTAMPTZ", "TEXT", "JSON", "JSONB", "PASSWORD", "NULLS",
  "PRECEDING", "FOLLOWING", "FIRST", "LAST", "AFTER", "ENGINE", "CHARSET", "HEADER", "YEAR", "MONTH", "WEEK", "DAY", "HOUR", "MINUTE", "SECOND"]);
/** Punctuation that stands behind a word, and so behind its apostrophe. */
const MARKS = ".,;:!?)]}-/\u2013\u2014\u2026";
const goesWithString = (code: Token[], k: number): boolean => code[k]?.kind === "keyword" || AROUND_STRINGS.has(wordAt(code, k));

/**
 * Whether string `i` looks like what stands between two apostrophes of lines that are no SQL. It begins directly behind a word, and with
 * - such an ending (`don't run, the users'`),
 * - a blank, also behind punctuation (`the users' list, the dogs'`, `the users', the dogs'`), or punctuation behind a plural (`users'/dogs'`);
 *   over several lines only behind a plural,
 * - or a word and more words behind a short one (`O'Brien and the users'`, `l'heure d'été`; not `password'my secret word'`).
 * Behind a number no string stands in SQL (`5'10, 6'2`).
 * SQL has `N'some text'`, `date'2024-01-01'`, `point'(1, 2)'` and, behind some words, `then'some text'` and `like't%'`: there only
 * what follows a noun counts (`the user's list`, `the rows' order`).
 */
function isProse(text: string, code: Token[], i: number, dialect: Dialect): boolean {
  const t = code[i], word = wordAt(code, i - 1);
  if (t.tag || !i || !behindWord(text, t.start, dialect) || PREFIXES.has(word)) return false;
  const from = opening(text, t), own = text.slice(from, t.end - 1), sql = goesWithString(code, i - 1);
  if (code[i - 1].kind === "number") return true;
  const blank = (k: number) => k < own.length && isSpace(own.charCodeAt(k));
  let end = 0, mark = 0;
  while (isWordChar(own.charCodeAt(end)) && !MARKS.includes(own[end])) end++;
  const ending = own.slice(0, end).toLowerCase();
  if (end < own.length && ENDINGS.has(ending) && (!sql || (ending === "s" && (blank(end) || (MARKS.includes(own[end]) && blank(end + 1)))))) return true;
  if (end) {
    if (sql || isDigit(own.charCodeAt(0)) || (word.length > 3 && !ELIDED.some((e) => word.endsWith(e)))) return false;
    for (let k = end; k < own.length; k++) if (blank(k)) return true;
    return false;
  }
  const plural = word.length > 2 && word.endsWith("S");
  // `hstore'⏎ a=>1'`: SQL writes a value over several lines so.
  if ((sql || own.includes("\n")) && !plural) return false;
  while (mark < own.length && MARKS.includes(own[mark])) mark++;
  const c = own.charCodeAt(mark);
  if (!blank(mark)) return plural && mark > 0 && isWordChar(c) && !isDigit(c);
  // `separator', '` holds no word.
  while (mark < own.length && !isWordChar(own.charCodeAt(mark))) mark++;
  return mark < own.length;
}

/** Whether string `t` holds a letter: behind `'1'` a word may stand directly (`interval'1'day`). */
function hasLetter(text: string, t: Token): boolean {
  for (let k = opening(text, t); k < t.end - 1; k++) if (isWordChar(text.charCodeAt(k)) && !isDigit(text.charCodeAt(k))) return true;
  return false;
}

/** MySQL: where string `t` ends under NO_BACKSLASH_ESCAPES, behind the first `\'` in it, if what follows can stand behind a string (`'C:\', 1`, `'C:\'-- x`). */
function earlyEnd(text: string, t: Token): number | undefined {
  const own = text.slice(t.start, t.end - 1), k = own.indexOf("\\" + text[t.end - 1]) + 2;
  return k > 1 && k < own.length && (" \t\r\n,;)#".includes(own[k]) || own.startsWith("--", k) || own.startsWith("/*", k)) ? t.start + k : undefined;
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

const isDigit = (c: number): boolean => c >= 48 && c <= 57;
const isWordChar = (c: number): boolean => isDigit(c) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || c === 95 || (c > 127 && !isSpace(c));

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
