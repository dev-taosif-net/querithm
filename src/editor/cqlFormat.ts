// Formatting CQL scripts (Phase D8 S6): sql-formatter with a CQL dialect, offline like the other local formatters. The
// library reads SQL with patterns of its own and knows no uuid, duration, `//` comment, `$$` body or `list<text>`. So the
// editor's lexer reads each statement first, and the library lays out stand-ins of the same length: only the words that
// shape a statement are the real ones, and every name, value and comment is put back as it was written. The result is taken
// only when it holds the tokens the text had: whatever else happens, formatting changes line breaks, spaces and the case of
// keywords, and nothing more.
import { CHANGED } from "./formatParts";
import { isSign, standAlone } from "./formatOperators";
import type { DialectOptions } from "sql-formatter";
import { cqlStatements } from "./completion/cqlStatements";
import { isNameChar, tokenize, type Token } from "./completion/lexer";

export interface CqlFormatOptions { keywordCase: "upper" | "lower" | "preserve"; tabWidth: number }
/** sql-formatter's formatDialect, which loads on the first format. */
export type FormatDialect = (text: string, options: { dialect: DialectOptions; tabWidth: number; logicalOperatorNewline: "before" }) => string;

/** One or more tokens of the source: what stands for them in the library's text, and what is written in the end. */
interface Piece { start: number; end: number; shown: string; text: string }

const lex = (text: string): Token[] => tokenize(text, "cql", { longNames: true });
const isWord = (t: Token | undefined): boolean => !!t && (t.kind === "keyword" || t.kind === "ident");
const is = (t: Token | undefined, ...words: string[]): boolean => isWord(t) && words.includes(t!.upper);
const sign = (t: Token | undefined): string => (t && (t.kind === "punct" || t.kind === "operator") ? t.value : "");
const closes = (t: Token): boolean => [")", "]", "}"].includes(sign(t));

// ---- the dialect ----

/** Names of stand-ins for a function, which the library writes without a space before its parenthesis: `f`, `ff`, … */
const LONGEST = 48;
const FUNCTIONS = Array.from({ length: LONGEST }, (_, i) => "f".repeat(i + 1));
const CLAUSES = ["FROM", "WHERE", "GROUP BY", "ORDER BY", "VALUES", "SET", "WITH", "DELETE", "IF"];
const ONE_LINE = ["INSERT INTO", "UPDATE", "DELETE FROM", "USING", "PER PARTITION LIMIT", "LIMIT", "ALLOW FILTERING"];
const PHRASES = ["CONTAINS KEY", "IS NOT NULL", "CLUSTERING ORDER BY", "NOT IN", "ANN OF"];

function dialect(name: string, oneLine: string[], phrases: string[]): DialectOptions {
  const clauses = [...ONE_LINE, ...oneLine];
  return {
    name,
    tokenizerOptions: {
      reservedSelect: ["SELECT", "SELECT DISTINCT", "SELECT JSON", "SELECT JSON DISTINCT"],
      reservedClauses: [...CLAUSES, ...clauses], reservedSetOperations: [], reservedJoins: [], reservedKeywordPhrases: [...PHRASES, ...phrases],
      reservedFunctionNames: FUNCTIONS, reservedDataTypes: [], reservedKeywords: ["AND", "AS", "IN", "CONTAINS", "LIKE", "NOT", "NULL", "ON", "TOKEN"],
      stringTypes: ["''-qq"], identTypes: ['""-qq'], extraParens: ["[]", "{}"], lineCommentTypes: ["--"], operators: ["+=", "-=", "!=", ":", "%"],
    },
    formatOptions: { onelineClauses: clauses, tabularOnelineClauses: [] },
  };
}
/** `IF [NOT] EXISTS` ends a write on a line of its own, and stands inside a definition; a view's key is a clause of it. */
const WRITE = dialect("cql", ["IF NOT EXISTS", "IF EXISTS"], []);
const TABLE = dialect("cql-definition", [], ["IF NOT EXISTS", "IF EXISTS", "PRIMARY KEY"]);
const VIEW = dialect("cql-view", ["PRIMARY KEY"], ["IF NOT EXISTS"]);

/** The dialect a statement is laid out in; undefined for one kept as it is written (a function's body, a GRANT, a USE). */
function dialectFor(T: readonly Token[]): DialectOptions | undefined {
  const [verb, what] = T;
  if (is(verb, "SELECT", "INSERT", "UPDATE", "DELETE")) return WRITE;
  if (!is(verb, "CREATE")) return undefined;
  if (is(what, "MATERIALIZED")) return VIEW;
  return is(what, "TABLE", "COLUMNFAMILY", "KEYSPACE", "TYPE") ? TABLE : undefined;
}

// ---- the stand-ins ----

/** What DESCRIBE takes besides a name. */
const DESCRIBED = "KEYSPACE KEYSPACES SCHEMA TABLE TABLES COLUMNFAMILY COLUMNFAMILIES TYPE TYPES FUNCTION FUNCTIONS AGGREGATE AGGREGATES INDEX MATERIALIZED CLUSTER FULL ONLY".split(" ");

/** Whether the word at `i` is one of the grammar's here: most of CQL's words are plain names elsewhere (`key`, `values`). */
function isSyntax(T: readonly Token[], i: number, using: boolean): boolean {
  const t = T[i], prev = T[i - 1], next = T[i + 1];
  if (t.kind === "keyword") return sign(prev) !== "." && sign(next) !== ".";
  if (t.kind !== "ident") return false;
  switch (t.upper) {
    case "AS": return !!prev && !is(prev, "SELECT") && !["(", ",", "."].includes(sign(prev)) && (isWord(next) || next?.kind === "qident" || next?.kind === "string");
    case "GROUP": return is(next, "BY");
    case "ANN": return is(next, "OF");
    case "PER": return is(next, "PARTITION");
    case "PARTITION": return is(prev, "PER");
    case "FILTERING": return is(prev, "ALLOW");
    case "CLUSTERING": return is(next, "ORDER");
    case "KEY": return is(prev, "PRIMARY", "CONTAINS");
    case "EXISTS": return is(prev, "IF", "NOT");
    // SELECT [JSON] [DISTINCT], in this order.
    case "DISTINCT": case "JSON": return is(prev, "SELECT") || (is(t, "DISTINCT") && is(prev, "JSON") && is(T[i - 2], "SELECT")) ? !!next && ![",", "("].includes(sign(next)) && !is(next, "FROM") : is(T[0], "INSERT") && next?.kind === "string";
    case "VALUES": return is(T[0], "INSERT") && sign(next) === "(";
    case "CONTAINS": case "LIKE": return !!prev && (isWord(prev) || prev.kind === "qident") && !is(prev, "WHERE", "AND", "SELECT", "IF") && !!next && ["", "-"].includes(sign(next));
    case "STATIC": return is(T[0], "CREATE") && (sign(next) === "," || sign(next) === ")");
    case "TTL": case "TIMESTAMP": return using;
    case "DEFAULT": return is(T[0], "INSERT") && is(next, "UNSET", "NULL");
    case "UNSET": return is(prev, "DEFAULT");
    // After the arguments of a function or an aggregate, where only its type is a name.
    case "CALLED": case "INPUT": case "RETURNS": case "LANGUAGE": case "SFUNC": case "STYPE": case "FINALFUNC": case "INITCOND":
      return is(T[0], "CREATE") && !is(prev, "RETURNS", "STYPE", "SFUNC", "FINALFUNC") && T.findIndex((x) => sign(x) === ")") < i && T.slice(1, 4).some((x) => is(x, "FUNCTION", "AGGREGATE"));
    default: return is(T[0], "DESCRIBE") ? i === 1 && DESCRIBED.includes(t.upper) : is(T[0], "CREATE", "ALTER", "DROP") && (i === 1 || is(prev, "OR") || (i === 3 && is(prev, "REPLACE")));
  }
}

/** The end of `map<text, frozen<…>>` that starts at `i`, or `i` itself. */
function typeEnd(T: readonly Token[], i: number): number {
  if (sign(T[i + 1]) !== "<" || !is(T[i], "LIST", "SET", "MAP", "TUPLE", "FROZEN", "VECTOR")) return i;
  for (let k = i + 1, depth = 0; k < T.length; k++) {
    // `>>` may be one token.
    for (const c of sign(T[k])) if (c === "<") depth++; else if (c === ">" && --depth === 0) return k;
    if (["(", ")", ";", "="].includes(sign(T[k]))) return i;
  }
  return i;
}

/**
 * The end of what stands in the brackets of `m['a'..'c']`, when that starts at `i`, or `i` itself: the library has no `..`,
 * and the lexer gives `1..3` as the numbers `1.` and `.3`.
 */
function sliceEnd(src: string, T: readonly Token[], i: number): number {
  if (sign(T[i - 1]) !== "[") return i;
  let slice = false;
  for (let k = i, depth = 0; k < T.length; k++) {
    const s = sign(T[k]);
    if (s === "(" || s === "[" || s === "{") depth++;
    else if (closes(T[k]) && depth-- === 0) return slice ? k - 1 : i;
    else if (s === ";" || (s === "," && depth === 0)) return i;
    if (depth === 0 && T[k].kind !== "string") slice ||= src[T[k].start] === "." || src[T[k].end - 1] === ".";
  }
  return i;
}

/** The tokens with the colon of a map apart from its value: the lexer reads the `:null` of `{'k':null}` as one marker. */
function mapColons(src: string, all: readonly Token[]): Token[] {
  let braces = 0, last: Token | undefined;
  return all.flatMap((t) => {
    if (t.kind === "comment") return [t];
    const prev = last;
    last = t;
    if (sign(t) === "{") braces++;
    else if (sign(t) === "}") braces--;
    const value = !!prev && (sign(prev) === "" || closes(prev));
    if (braces <= 0 || !value || t.kind !== "param" || src[t.start] !== ":" || t.end - t.start < 2) return [t];
    const at = t.start + 1;
    return [{ kind: "operator", start: t.start, end: at, upper: ":", value: ":" }, ...lex(src.slice(at, t.end)).map((w) => ({ ...w, start: w.start + at, end: w.end + at }))];
  });
}

/** A number to the server; the lexer gives NaN and Infinity as words. */
const isNumber = (t: Token): boolean => t.kind === "number" || is(t, "NAN", "INFINITY");

const standIn = (letter: string, length: number): string => letter.repeat(Math.max(1, Math.min(LONGEST, length)));

const LINE = "--";
const standInComment = (t: Token): string => (t.line ? `${LINE}${standIn("q", t.end - t.start)}` : `/*${standIn("q", t.end - t.start)}*/`);

/** The pieces of `all`, the tokens of one statement or of one write of a batch, its comments among them. */
function piecesOf(src: string, tokens: readonly Token[], cased: (word: string) => string): Piece[] {
  const all = mapColons(src, tokens), T = all.filter((t) => t.kind !== "comment"), out: Piece[] = [];
  let using = false, i = 0;
  for (let a = 0; a < all.length; a++) {
    const t = all[a], text = src.slice(t.start, t.end);
    if (t.kind === "comment") { out.push({ start: t.start, end: t.end, shown: standInComment(t), text }); continue; }
    const prev = T[i - 1], next = T[i + 1], touches = !!next && next.start === t.end;
    if (is(t, "USING")) using = true;
    else if (is(t, "SET", "WHERE")) using = false;
    // -5, -1h30m and -NaN: the server takes a minus that touches the number into it, whatever stands before it (`(int)-5`).
    // `::v`: a marker right after a map's colon. `list<text>`: a type. A slice may start with such a number.
    const one = touches && ((sign(t) === "-" && isNumber(next)) || (sign(t) === ":" && sign(prev) === ":" && isWord(next)));
    const to = Math.max(one ? i + 1 : i, typeEnd(T, i), sliceEnd(src, T, i));
    if (to > i) {
      const { end } = T[to];
      out.push({ start: t.start, end, shown: standIn("q", end - t.start), text: src.slice(t.start, end) });
      while (a + 1 < all.length && all[a + 1].start < end) a++;
      i = to + 1;
      continue;
    }
    const calls = touches && sign(next) === "(", syntax = isSyntax(T, i, using) && !(calls && is(t, "TOKEN"));
    const shown = sign(t) !== "" ? text
      // A USING with two values stays on one line: its AND joins no conditions.
      : syntax ? (using && !is(t, "USING") ? standIn("q", text.length) : text)
      : standIn(calls && isWord(t) ? "f" : "q", text.length);
    out.push({ start: t.start, end: t.end, shown, text: syntax ? cased(text) : text });
    i++;
  }
  return out;
}

/** The pieces in one line, a space where the source has any or two words would become one; a line comment ends its line. */
function inOneLine(src: string, pieces: readonly Piece[], write: (p: Piece) => string): string {
  let out = "";
  pieces.forEach((p, i) => {
    const before = pieces[i - 1], text = write(p);
    const joined = isNameChar(out.charCodeAt(out.length - 1)) && isNameChar(text.charCodeAt(0));
    if (before) out += src.startsWith(LINE, before.start) || src.startsWith("//", before.start) ? "\n" : before.end === p.start && !joined ? "" : " ";
    out += text;
  });
  return out;
}

/** The library's text of the stand-ins with what they stand for; it must have them all, in their order, and no operator in two. */
function putBack(laid: string, pieces: readonly Piece[]): string {
  let out = "", at = 0, n = 0, last: Token | undefined;
  for (const t of lex(laid)) {
    const before = pieces[n - 1], p = pieces[n++];
    if (!p || laid.slice(t.start, t.end) !== p.shown) throw new Error(CHANGED);
    if (isSign(t) && isSign(last) && (before.end === p.start) !== (last.end === t.start) && !standAlone(last.value, t.value, "cql")) throw new Error(CHANGED);
    last = t;
    out += laid.slice(at, t.start) + p.text;
    at = t.end;
  }
  if (n !== pieces.length) throw new Error(CHANGED);
  return out + laid.slice(at);
}

// ---- the script ----

const unread = (line: number) => `This script stays as it is: the statement on line ${line} has a mistake, or is written in a way Format does not know.`;
const OPEN = "This script stays as it is: a string, a quoted name or a comment in it is not closed.";

/**
 * What a text says apart from its layout: every token as written, unquoted words in one case (`: :v` is `::v`). The server's
 * lexer reads `-5`, `-NaN`, `..` and `1..3` as one where the editor's gives two, so there it counts that nothing stands between them.
 */
function meaning(text: string): string[] {
  return lex(text).flatMap((t, i, all) => {
    const s = text.slice(t.start, t.end), before = all[i - 1]?.end === t.start ? text[t.start - 1] : "";
    if ((isNumber(t) && before === "-") || ((t.kind === "number" || s === ".") && before === ".")) return ["", isWord(t) ? s.toUpperCase() : s];
    if (t.kind === "param" && s.length > 1 && s[0] === ":") return [":", s.slice(1).toUpperCase()];
    return [isWord(t) ? s.toUpperCase() : s];
  });
}

/** The script with every statement laid out, or as it was with the reason. */
export function formatCqlScript(text: string, o: CqlFormatOptions, format: FormatDialect): { text: string; error?: string | null } {
  const src = typeof text === "string" ? text : "";
  try {
    const tokens = lex(src);
    if (tokens.some((t) => t.open)) return { text: src, error: OPEN };
    const cased = o.keywordCase === "upper" ? (w: string) => w.toUpperCase() : o.keywordCase === "lower" ? (w: string) => w.toLowerCase() : (w: string) => w;
    const layOut = (part: readonly Token[], how: DialectOptions, indent = "") => {
      const pieces = piecesOf(src, part, cased);
      let laid: string;
      try {
        laid = format(inOneLine(src, pieces, (p) => p.shown), { dialect: how, tabWidth: o.tabWidth, logicalOperatorNewline: "before" }).trim();
      } catch {
        // The library's own text names a place in the stand-ins and lists its whole grammar.
        const at = part.find((t) => t.kind !== "comment")!.start;
        throw new Error(unread(src.slice(0, at).split("\n").length));
      }
      // Before the texts are back: the lines inside a string, a body or a comment are no lines of the statement.
      return putBack(indent ? laid.split("\n").map((l) => (l ? indent + l : l)).join("\n") : laid, pieces);
    };

    /** BEGIN BATCH, each write further in, APPLY BATCH: one request, whatever `;` it holds. */
    const batch = (all: readonly Token[]): string => {
      const write = (t: Token) => t.kind === "keyword" && is(t, "INSERT", "UPDATE", "DELETE"), indent = " ".repeat(o.tabWidth);
      const line = (part: readonly Token[]) => inOneLine(src, piecesOf(src, part, cased), (p) => p.text);
      let first = all.findIndex((t) => write(t) || is(t, "APPLY"));
      while (first > 0 && all[first - 1].kind === "comment") first--;
      const lines = [line(all.slice(0, first))];
      for (let i = first; i < all.length;) {
        // The comments above a write go with it; one after its `;`, on the same line, stays there.
        let to = i, written = false;
        for (; to < all.length && sign(all[to]) !== ";" && !(is(all[to], "APPLY") || (written && write(all[to]))); to++) written ||= write(all[to]);
        if (to === i && is(all[to], "APPLY")) { lines.push(line(all.slice(to))); break; }
        const part = all.slice(i, to);
        let out = part.length ? (written ? layOut(part, WRITE, indent) : part.map((t) => indent + src.slice(t.start, t.end)).join("\n")) : indent;
        if (sign(all[to]) === ";") {
          if (part[part.length - 1]?.line) out += `\n${indent}`;
          out += ";";
          to++;
          for (; all[to]?.kind === "comment" && !src.slice(all[to - 1].end, all[to].start).includes("\n"); to++) out += ` ${src.slice(all[to].start, all[to].end)}`;
        }
        lines.push(out);
        i = to;
      }
      return lines.join("\n");
    };

    const parts: string[] = [];
    let at = 0, k = 0;
    for (const s of cqlStatements(src)) {
      const gap = src.slice(at, s.start);
      parts.push(at > 0 && gap.trim() === ";" ? ";\n\n" : gap); // else comments, or what stands before the first one
      while (k < tokens.length && tokens[k].start < s.start) k++;
      const from = k;
      while (k < tokens.length && tokens[k].start < s.end) k++;
      const all = tokens.slice(from, k), T = all.filter((t) => t.kind !== "comment"), how = dialectFor(T);
      if (how) parts.push(layOut(all, how));
      else if (is(T[0], "BEGIN") && is(T[T.length - 1], "BATCH") && is(T[T.length - 2], "APPLY")) parts.push(batch(all));
      else {
        // As written, but for the case of its keywords.
        let end = s.start;
        for (const p of piecesOf(src, all, cased)) { parts.push(src.slice(end, p.start), p.text); end = p.end; }
        parts.push(src.slice(end, s.end));
      }
      at = s.end;
    }
    parts.push(src.slice(at));
    const out = parts.join(""), before = meaning(src), after = meaning(out);
    return before.length === after.length && before.every((m, i) => m === after[i]) ? { text: out } : { text: src, error: CHANGED };
  } catch (e) {
    return { text: src, error: e instanceof Error ? e.message : String(e) };
  }
}
