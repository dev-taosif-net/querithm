// Format with the bundled sql-formatter, offline (all engines but SQL Server, whose text the sidecar lays out, and CQL, cqlFormat.ts).
// The library reads SQL with patterns of its own: it takes `q'[…]'` over two lines, `n'…'` and a quoted name's `\"` apart, puts PostgreSQL's
// two strings on two lines on one, and writes ClickHouse's `name` as NAME. So the editor's lexer reads the script first, and the library
// gets a stand-in for every string, quoted name, such a name (formatNames.ts) and operator it does not know (formatOperators.ts). What it lays out is taken only when it
// holds the tokens of the text, each in its place; then every text is put back as it was written. An error names the place in the script.
import type { Dialect } from "../ipc/contract";
import type { SqlLanguage } from "sql-formatter";
import { keptParts, sameLiterals, strayQuote, stays } from "./formatParts";
import { namesIn } from "./formatNames";
import { isOwnOperator, isSign, standAlone, wholeOperators } from "./formatOperators";
import { firstStartingAtOrAfter, getStream, nestsBlockComments, tokenize, type Token } from "./completion/lexer";
import { oracleStatements } from "./completion/oracleStatements";

export interface LayoutOptions { keywordCase: "upper" | "lower" | "preserve"; tabWidth: number }
/** The sql-formatter module, which loads on the first format. */
export type Library = typeof import("sql-formatter");
export interface Formatted { text: string; error?: string | null }

type LocalDialect = Exclude<Dialect, "tsql" | "cql">;
const LANGUAGE = { pg: "postgresql", cockroachDb: "postgresql", sqlite: "sqlite", mySql: "mysql", duckDb: "duckdb", oracle: "plsql", clickHouse: "clickhouse" } as const satisfies Record<LocalDialect, SqlLanguage>;
export const formatsLocally = (dialect: Dialect): dialect is LocalDialect => dialect in LANGUAGE;

/** A token of the source, or two strings that are one value, and what the library gets for it. */
interface Piece { start: number; end: number; shown: string; token: Token }

class Refused extends Error {}

const isWord = (t: Token) => t.kind === "keyword" || t.kind === "ident";
const lineOf = (text: string, at: number) => text.slice(0, at).split("\n").length;
const inOneCase = (text: string) => text.toUpperCase();
/** A comment's own lines are indented anew with it. */
const inOneLine = (text: string) => text.split(/\s+/).join(" ").trim();

/** The words the library writes in one case where they are no function's or type's name, per language. Of its phrases only `EXECUTE AS` begins as a query's name can. */
const known = new Map<SqlLanguage, ReadonlySet<string>>();
function keywordsOf(lib: Library, language: SqlLanguage): ReadonlySet<string> {
  let words = known.get(language);
  if (!words) {
    const { tokenizerOptions: o } = (lib as unknown as Record<string, import("sql-formatter").DialectOptions>)[language];
    const lists = [o.reservedKeywords, o.reservedClauses, o.reservedSelect, o.reservedSetOperations, o.reservedJoins, o.reservedKeywordPhrases ?? []];
    known.set(language, (words = new Set([...lists.flat().filter((w) => !w.includes(" ")).map(inOneCase), ...(language === "clickhouse" ? ["EXECUTE"] : []), "CASE", "WHEN", "THEN", "ELSE", "END", "AND", "OR", "XOR", "BETWEEN", "LIMIT"])));
  }
  return words;
}

/** The operators the library reads, per language: `*` and these belong to every one. */
const signs = new Map<SqlLanguage, ReadonlySet<string>>();
function operatorsOf(lib: Library, language: SqlLanguage): ReadonlySet<string> {
  let own = signs.get(language);
  if (!own) signs.set(language, (own = new Set(["*", "+", "-", "/", ">", "<", "=", "<>", "<=", ">=", "!=", ...((lib as unknown as Record<string, import("sql-formatter").DialectOptions>)[language].tokenizerOptions.operators ?? [])])));
  return own;
}
/** What the library gets for one it does not know: an operator to every dialect, which none joins to its neighbours. */
const OPERATOR = "<>";

/**
 * Whether the lone `:` at `t` (`a[lo : hi]`, `json_object('k' : v)`) needs a stand-in. PostgreSQL's library takes the blank behind it away, and
 * `:hi` is a parameter, as `:'v'` and `:"v"` are to psql; Oracle's does not read one at all.
 */
function isLoneColon(text: string, t: Token, next: Token | undefined, dialect: Dialect): boolean {
  if (t.value !== ":") return false;
  if (dialect === "oracle") return true;
  return (dialect === "pg" || dialect === "cockroachDb") && !!next && next.start > t.end && text[t.start - 1] !== ":"
    && (next.kind === "string" || next.kind === "qident" || tokenize(`:${text.slice(next.start, next.start + 2)}`, dialect)[0].kind === "param");
}

/** Whether only blanks, with a line break in them, and `--` comments stand between two tokens. */
function onTwoLines(text: string, a: Token, b: Token, between: readonly Token[]): boolean {
  return between.every((c) => c.kind === "comment" && c.line) && text.slice(a.end, b.start).includes("\n");
}

const joinsStrings = (dialect: Dialect) => dialect === "pg" || dialect === "cockroachDb" || dialect === "duckDb";
/** `'…'`, `"…"`, a prefix or `$tag$` gone: a literal of the same length that every dialect of the library reads. */
function standIn(text: string, t: Token): string {
  const own = text.slice(t.start, t.end), quote = own[0] === '"' || own[0] === "`" || own[0] === "[" ? own[0] : "'";
  return quote + "_".repeat(Math.max(0, own.length - 2)) + (quote === "[" ? "]" : quote);
}

/** The tokens of `text` from `from` to `to`, in order, with what the library gets for each. */
function piecesOf(text: string, from: number, to: number, dialect: LocalDialect, lib: Library): Piece[] {
  const { code: all, comments } = getStream(text, dialect), words = keywordsOf(lib, LANGUAGE[dialect]), operators = operatorsOf(lib, LANGUAGE[dialect]), out: Piece[] = [];
  const own = all.slice(firstStartingAtOrAfter(all, from), firstStartingAtOrAfter(all, to)), names = namesIn(own, dialect), code = wholeOperators(text, own, dialect);
  let c = 0, m = firstStartingAtOrAfter(comments, from);
  /** The library's own reading of `/* /* *\/ *\/` is another one. */
  const nests = nestsBlockComments(dialect) && dialect === "clickHouse";
  for (;;) {
    const t = !comments[m] || (code[c] && code[c].start < comments[m].start) ? code[c++] : comments[m++];
    if (!t || t.start >= to) return out;
    const source = text.slice(t.start, t.end), piece: Piece = { start: t.start, end: t.end, shown: source, token: t };
    if (t.kind === "string" || t.kind === "qident") {
      // One without an end stays: the library says that it has none.
      if (!t.open) piece.shown = standIn(text, t);
      let last = t;
      while (joinsStrings(dialect) && t.kind === "string" && !t.tag && code[c]?.kind === "string" && text[code[c].start] === "'" && !code[c].open && code[c].end <= to) {
        const next = code[c], end = firstStartingAtOrAfter(comments, next.start);
        if (!onTwoLines(text, last, next, comments.slice(m, end))) break;
        last = next;
        c++;
        m = end;
        piece.end = next.end;
      }
    } else if (t.kind === "param" && source.includes('"')) piece.shown = `:${"_".repeat(source.length - 1)}`;
    else if (t.kind === "param" && source[0] === "#") piece.shown = "1".repeat(source.length);
    else if (t.kind === "operator" && ((!operators.has(source) && isOwnOperator(source, dialect)) || isLoneColon(text, t, code[c], dialect))) piece.shown = OPERATOR;
    // Beside a `.` the library takes every word for a name, but not in `source.1`: a word and the number `.1`.
    else if (names.has(t) && words.has(t.upper) && (text[t.end] !== "." || (code[c]?.kind === "number" && code[c].start === t.end)) && text[t.start - 1] !== ".") piece.shown = text[t.end] === "(" ? "count" : "z".repeat(source.length);
    else if (t.kind === "comment" && nests && source.includes("/*", 2)) piece.shown = `/*${"_".repeat(source.length - 4)}*/`;
    out.push(piece);
  }
}

/**
 * `text` with the line breaks in its quoted names as `_`, which leaves every offset. A name without its closing quote ends with its line for the
 * editor's lexer, so that the one being typed takes no statement below it; to the servers it goes on. With a word directly beside a quote of
 * such a name, two closing quotes are rather forgotten (`select "a from t;⏎select "b", "c from u;`): the text comes back as it is, and is refused.
 */
function namesOnOneLine(text: string, dialect: LocalDialect): string {
  if (!getStream(text, dialect).code.some((t) => t.kind === "qident" && t.open)) return text;
  let out = "", at = 0;
  const all = tokenize(text, dialect, { longNames: true }), touches = (t: Token | undefined, a: number, b: number) => !!t && a === b && !["punct", "operator", "comment"].includes(t.kind);
  for (const [i, t] of all.entries()) {
    if (t.kind !== "qident" || t.open || !text.slice(t.start, t.end).includes("\n")) continue;
    if (touches(all[i - 1], all[i - 1]?.end, t.start) || touches(all[i + 1], all[i + 1]?.start, t.end)) return text;
    out += text.slice(at, t.start) + text.slice(t.start, t.end).replaceAll("\r", "_").replaceAll("\n", "_");
    at = t.end;
  }
  return out + text.slice(at);
}

/** `laid`, the layout of `flat`, with the names as `text` has them; undefined where they are not all there. */
function ownNames(text: string, flat: string, laid: string, dialect: LocalDialect): string | undefined {
  if (flat === text) return laid;
  const isName = (t: Token) => t.kind === "qident", names = getStream(flat, dialect).code.filter(isName), now = tokenize(laid, dialect).filter(isName);
  if (now.length !== names.length) return undefined;
  let out = "", at = 0;
  now.forEach((t, i) => {
    out += laid.slice(at, t.start) + text.slice(names[i].start, names[i].end);
    at = t.end;
  });
  return out + laid.slice(at);
}

/** The source from `from` to `to` laid out; `written`: the same with every name's line breaks, for the numbers of the lines. */
function layOut(text: string, written: string, from: number, to: number, dialect: LocalDialect, o: LayoutOptions, lib: Library): string {
  const pieces = piecesOf(text, from, to, dialect, lib);
  let shown = "", at = from;
  const starts = pieces.map((p) => {
    shown += text.slice(at, p.start);
    const start = shown.length;
    shown += p.shown;
    at = p.end;
    return start;
  });
  shown += text.slice(at, to);
  let laid: string;
  try {
    laid = lib.format(shown, { language: LANGUAGE[dialect], keywordCase: o.keywordCase, tabWidth: o.tabWidth, logicalOperatorNewline: "before" });
  } catch (e) {
    throw new Refused(unread(e, shown, (offset) => {
      let i = starts.length - 1;
      while (i >= 0 && starts[i] > offset) i--;
      return i < 0 ? from + offset : Math.min(to, offset < starts[i] + pieces[i].shown.length ? pieces[i].start + (pieces[i].shown === text.slice(pieces[i].start, pieces[i].end) ? offset - starts[i] : 0) : pieces[i].end + offset - starts[i] - pieces[i].shown.length);
    }, written));
  }
  return putBack(text, written, laid, pieces, dialect);
}

/** What the library laid out, with the texts that its stand-ins stand for. It must hold them all, in their order, and so the comments; and a blank may come or go between two signs only where they are no operator together. */
function putBack(text: string, written: string, laid: string, pieces: readonly Piece[], dialect: Dialect): string {
  const comments = pieces.filter((p) => p.token.kind === "comment"), code = pieces.filter((p) => p.token.kind !== "comment");
  let out = "", at = 0, c = 0, m = 0, last: Piece | undefined, end = -1;
  const refuse = (p: Piece | undefined) => new Refused(stays(p && lineOf(written, p.start)));
  for (const t of wholeOperators(laid, tokenize(laid, dialect), dialect)) {
    const p = t.kind === "comment" ? comments[m++] : code[c++], now = laid.slice(t.start, t.end);
    if (!p) throw refuse(pieces.at(-1));
    let own = text.slice(p.start, p.end);
    // The library changes a keyword's case, and the blanks at the beginning of a comment's lines.
    if (now !== p.shown) {
      if (!(isWord(t) && inOneCase(now) === inOneCase(p.shown)) && !(t.kind === "comment" && inOneLine(now) === inOneLine(p.shown))) throw refuse(p);
      own = now;
    }
    if (isSign(p.token) && isSign(last?.token) && (last.end === p.start) !== (end === t.start) && !standAlone(last.token.value, p.token.value, dialect)) throw refuse(p);
    // `(1, 2).1`: a tuple's element, but behind a blank a number.
    const glued = t.kind === "number" && now[0] === "." && last?.end === p.start;
    out += (glued ? "" : laid.slice(at, t.start)) + own;
    at = t.end;
    if (t.kind !== "comment") [last, end] = [p, t.end];
  }
  if (c < code.length || m < comments.length) throw refuse(code[c] ?? comments[m]);
  return out + laid.slice(at);
}

/** The library's error in a sentence, with the place in the script. Its own message quotes the stand-ins and ends with its whole grammar, about 75,000 characters. */
function unread(e: unknown, shown: string, placeOf: (offset: number) => number, text: string): string {
  const message = e instanceof Error ? e.message : String(e), place = / at line (\d+) column (\d+)/.exec(message);
  if (!place) return message.split("\n", 1)[0].slice(0, 160);
  let start = 0;
  for (let line = Number(place[1]); line > 1; line--) start = shown.indexOf("\n", start) + 1;
  const at = placeOf(Math.min(shown.length, start + Number(place[2]) - 1)), above = text.slice(0, at);
  const what = inOneLine(text.slice(at, at + 10));
  return `Parse error: Unexpected ${what ? `"${what}"` : "end of the text"} at line ${above.split("\n").length} column ${at - above.lastIndexOf("\n")}`;
}

/** `text` with the SQL between its kept parts laid out, and the parts as they are. */
function formatBetween(text: string, dialect: LocalDialect, one: (from: number, to: number) => string): string {
  const parts = keptParts(text, dialect);
  if (!parts.length) return one(0, text.length);
  let out = "", at = 0;
  for (const part of [...parts, { start: text.length, end: text.length }]) {
    const sql = text.slice(at, part.start), body = sql.trim(), before = at + sql.indexOf(body);
    out += body === "" ? sql : text.slice(at, before) + one(before, before + body.length).trim() + text.slice(before + body.length, part.start);
    out += text.slice(part.start, part.end);
    at = part.end;
  }
  return out;
}

/**
 * Oracle (D4 S06): each plain SQL statement laid out alone, with the boundaries of the sidecar's splitter (oracleStatements.ts):
 *  - a / alone on its line stays alone on its line (the library glued it to the statement: `dual /`, which is division, and the next
 *    unit then ran together with this one);
 *  - PL/SQL units (blocks, CREATE PROCEDURE / PACKAGE / TRIGGER …, WITH FUNCTION) and SQL*Plus lines are kept as written: the library
 *    splits `CREATE OR REPLACE` and re-flows bodies, and a body is code the user laid out;
 *  - comments and blank lines between statements are kept.
 */
function formatOracle(text: string, one: (from: number, to: number) => string): string {
  const parts: string[] = [];
  let at = 0;
  for (const st of oracleStatements(text)) {
    parts.push(betweenStatements(text.slice(at, st.start), at === 0), st.kind === "sql" ? one(st.start, st.end).trim() : text.slice(st.start, st.end));
    at = st.end;
  }
  return parts.join("") + text.slice(at);
}

/**
 * The text between two statements: only whitespace, terminators (`;`, a `/` line) and comments. A bare `;` or `/`
 * between statements gets one blank line after it (as the other engines' formatters leave); anything else is kept.
 */
function betweenStatements(gap: string, first: boolean): string {
  const t = gap.trim();
  return first || (t !== ";" && t !== "/") ? gap : t === ";" ? ";\n\n" : "\n/\n\n";
}

/** The script laid out, or as it was with the reason. */
export function formatLocally(text: string, dialect: LocalDialect, o: LayoutOptions, lib: Library): Formatted {
  const stray = strayQuote(text, dialect);
  if (stray) return { text, error: stray };
  try {
    const flat = namesOnOneLine(text, dialect), one = (from: number, to: number) => layOut(flat, text, from, to, dialect, o, lib);
    const laid = dialect === "oracle" ? formatOracle(flat, one) : formatBetween(flat, dialect, one);
    // Each part was looked at alone. Together they must read the same too.
    const out = sameLiterals(flat, laid, dialect) ? ownNames(text, flat, laid, dialect) : undefined;
    return out === undefined ? { text, error: stays() } : { text: out };
  } catch (e) {
    return { text, error: e instanceof Error ? e.message : String(e) };
  }
}
