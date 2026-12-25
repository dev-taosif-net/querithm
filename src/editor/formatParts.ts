// Format, all engines but SQL Server and CQL: which parts of a script the bundled sql-formatter gets, and whether what it gives
// back still means the same. It reads a client's own lines (clientLines.ts) and the rows below a statement as SQL, so they stay
// as written and only the SQL between them is laid out. The boundaries are the tier-1 lexer's (§15 rule 6).
import type { Dialect } from "../ipc/contract";
import { ClientLines, rowsReader, type Span } from "./completion/clientLines";
import { clientOf, firstStartingAtOrAfter, getStream, rowsWordOf, tokenize, type Token } from "./completion/lexer";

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
  const kept: Span[] = [];
  for (const part of parts.sort((a, b) => a.start - b.start)) {
    const last = kept[kept.length - 1];
    if (last && part.start < last.end) last.end = Math.max(last.end, part.end);
    else kept.push({ ...part });
  }
  return kept;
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
 * Why `text` is better not laid out, or undefined: a string runs over a line's end, and a word that is no keyword follows its last
 * `'` directly. No SQL has that (`'…'from` it may have). It is what comes of an apostrophe that begins no string, on a line the lexer does not know for a client's:
 * `R it's` / `-- it's old; delete from b;`, whose `delete` the formatter would make code.
 */
export function strayQuote(text: string, dialect: Dialect): string | undefined {
  let lines: readonly Span[] | undefined;
  const lineOf = (offset: number) => text.slice(0, offset).split("\n").length;
  const { code } = getStream(text, dialect);
  for (let i = 0; i < code.length; i++) {
    const t = code[i];
    if (t.kind !== "string" || code[i + 1]?.kind === "keyword" || t.tag || t.data || t.open || !isWordChar(text.charCodeAt(t.end)) || !text.slice(t.start, t.end).includes("\n")) continue;
    // SQL*Plus: a command over several lines may hold any quotes, and stays as it is.
    if ((lines ??= clientLinesOf(text, dialect)).some((l) => l.start <= t.start && t.end <= l.end)) continue;
    return `The quote on line ${lineOf(t.end)} ends a text that starts on line ${lineOf(t.start)}, and a word follows it directly. Check the quotes on both lines to format the text.`;
  }
  return undefined;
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
