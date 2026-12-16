// Surround-with snippets (completion Phase 2 slice 6): a snippet's `$SELECTEDTEXT$` takes the selection, as SSMS's snippets
// do; without one it is an empty tab stop. Pure: the text in, a Monaco snippet out.
import type { Dialect } from "../../ipc/contract";
import { getStream, type Token } from "./lexer";
import { lastStartingBefore } from "./scanner";
import { sqlRegionAtOffset } from "./sqlRegion";

export const SELECTED_TEXT = "$SELECTEDTEXT$";

/**
 * Escapes text so Monaco's snippet grammar inserts it verbatim: `$` (PostgreSQL `$$` bodies, `$1` parameters) would
 * start a placeholder, `}` would close one, and `\` escapes the next character.
 */
export function escapeSnippetText(text: string): string {
  let out = "";
  for (const ch of text) out += ch === "\\" || ch === "$" || ch === "}" ? `\\${ch}` : ch;
  return out;
}

/** The body around its markers; a marker whose `$` is escaped (`\$SELECTEDTEXT$`) is text. */
function partsOf(body: string): string[] {
  const parts: string[] = [];
  let from = 0;
  for (let i = 0; i < body.length; i++) {
    if (body[i] === "\\") { i++; continue; }
    if (!body.startsWith(SELECTED_TEXT, i)) continue;
    parts.push(body.slice(from, i));
    from = i + SELECTED_TEXT.length;
    i = from - 1;
  }
  return [...parts, body.slice(from)];
}

export const takesSelection = (body: string): boolean => partsOf(body).length > 1;

/**
 * The body where nothing is selected: the cursor ends at the marker (`$0`), so Tab in the block it is in is the editor's
 * own. A body with a `$0` of its own keeps it, and the marker is an empty tab stop after its others. Every marker is the
 * same stop.
 */
export function withoutSelection(body: string): string {
  const parts = partsOf(body);
  if (parts.length === 1) return body;
  let last = 0, ends = false;
  for (let i = 0; i < body.length; i++) {
    if (body[i] === "\\") { i++; continue; }
    if (body[i] !== "$") continue;
    const from = body[i + 1] === "{" ? i + 2 : i + 1;
    let j = from, n = 0;
    for (; body[j] >= "0" && body[j] <= "9"; j++) n = n * 10 + Number(body[j]);
    if (j > from && n === 0) ends = true;
    last = Math.max(last, n);
  }
  return parts.join(ends ? `\${${last + 1}}` : "$0");
}

/** A replacement of the text from `start` to `end` by a snippet whose indentation is already right. */
export interface Surround { start: number; end: number; snippet: string }

const WORD_AFTER = new Set(["END", "COMMIT", "ROLLBACK", "EXCEPTION"]);

/**
 * The snippet around the text from `start` to `end`, or undefined when that is only white space. The blanks around the
 * selection stay outside; its own indentation is kept, and the template's is added to each of its lines, but not to one
 * that starts inside a string (the value would change). Where the template takes an expression or a
 * query in parentheses, the selection's closing `;` goes; where it takes statements, a missing one is added. A selection
 * that ends in a `--` comment is followed by a line break, so the comment does not swallow the template's rest.
 * `indent`: the document's own form of a line's leading white space (Monaco's normalizeIndentation).
 */
export function surround(text: string, start: number, end: number, body: string, dialect: Dialect, indent: (ws: string) => string = (ws) => ws): Surround | undefined {
  while (start < end && text[start].trim() === "") start++;
  while (end > start && text[end - 1].trim() === "") end--;
  const parts = partsOf(body);
  if (start === end || parts.length === 1) return undefined;
  const lineStart = text.lastIndexOf("\n", start - 1) + 1;
  const base = leading(text.slice(lineStart, start));
  const region = sqlRegionAtOffset(text, start, dialect);
  const { code, comments } = getStream(region.text, dialect);
  const inside = (T: readonly Token[], at: number): Token | undefined => { const t = T[lastStartingBefore(T as Token[], at - region.base)]; return t && t.end > at - region.base ? t : undefined; };

  const lastCode = code[lastStartingBefore(code, end - region.base)];
  const codeEnd = lastCode ? lastCode.end + region.base : start;
  const ends = lastCode?.kind === "punct" && lastCode.value === ";" && codeEnd > start;
  const comment = comments[lastStartingBefore(comments, end - region.base)];
  const inLineComment = !!comment?.line && comment.end + region.base >= end && comment.start + region.base >= start;

  /** What goes in for the marker between `before` and `after`. */
  const fill = (before: string, after: string): string => {
    const own = before.slice(before.lastIndexOf("\n") + 1);
    const alone = own.trim() === "" && (before === "" || before.includes("\n")) && (after === "" || after.startsWith("\n") || after.startsWith("\r\n"));
    const ws = own.trim() === "" ? own : "";
    const inCase = openCase(before, dialect);
    const statements = alone && !inCase && WORD_AFTER.has(wordAfter(after));
    const value = !alone || inCase || after.trimStart().startsWith(")");
    let out = "";
    let from = start;
    for (let i = start; i <= end; i++) {
      if (i < end && text[i] !== "\n") continue;
      let line = text.slice(from, i < end ? i + 1 : i);
      const held = from > start && (() => { const t = inside(code, from); return t !== undefined && t.start + region.base < from && t.kind === "string"; })();
      const cut = codeEnd - 1 - from;
      if (ends && value && cut >= 0 && cut < line.length) line = line.slice(0, cut) + line.slice(cut + 1);
      else if (!ends && statements && lastCode && lastCode.kind !== "go" && lastCode.value !== "/" && codeEnd > from && codeEnd <= i) line = `${line.slice(0, codeEnd - from)};${line.slice(codeEnd - from)}`;
      out += (from > start && !held && line.trim() !== "" ? indent(ws) : "") + escapeSnippetText(line);
      from = i + 1;
    }
    const sameLine = after.split("\n", 1)[0].trim() !== "";
    return inLineComment && sameLine ? `${out}\n${base}${indent(ws)}` : out;
  };

  let snippet = "";
  parts.forEach((part, n) => {
    const lines = part.split("\n");
    snippet += lines.map((l, k) => (k === 0 || l.trim() === "" && k < lines.length - 1 ? l : `${indent(base + leading(l))}${l.slice(leading(l).length)}`)).join("\n");
    if (n < parts.length - 1) snippet += fill(parts.slice(0, n + 1).join(" "), parts[n + 1]);
  });
  return { start, end, snippet };
}

const leading = (line: string): string => line.slice(0, line.length - line.trimStart().length);

/** The word a template's text starts with, upper case; "" for another character. */
function wordAfter(after: string): string {
  const s = after.trimStart();
  let i = 0;
  while (i < s.length && s[i].toLowerCase() !== s[i].toUpperCase()) i++;
  return s.slice(0, i).toUpperCase();
}

/** The template has a CASE expression open at its end: an END after it ends that, not a block. */
function openCase(before: string, dialect: Dialect): boolean {
  let depth = 0;
  for (const t of getStream(before, dialect).code) {
    if (t.upper === "CASE") depth++;
    else if (t.upper === "END" && depth > 0) depth--;
  }
  return depth > 0;
}
