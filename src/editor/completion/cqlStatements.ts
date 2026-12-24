// CQL statement boundaries in the webview (Phase D8), on tier-1 tokens: a port of the sidecar's CqlScript.Split, held to
// the same answers by one fixture both suites read (__tests__/fixtures/cql-statements.json; CqlClassifierTests on the .NET
// side). The sidecar still decides what runs: this only places the cursor's request (Execute current statement).
import { getStream, tokenize, type Token } from "./lexer";
import { statementHolding } from "./oracleStatements";

const isWord = (t: Token | undefined, w: string) => !!t && (t.kind === "keyword" || t.kind === "ident") && t.upper === w;
const isPlainWord = (t: Token | undefined) => !!t && (t.kind === "keyword" || t.kind === "ident");

/**
 * The requests of a CQL script. They end at `;`, except that a batch runs to its `APPLY BATCH`: one of its writes sent alone would
 * lose the others, and the batch's timestamp, without a word. Never throws.
 */
export function cqlStatements(text: string): { start: number; end: number }[] {
  const src = typeof text === "string" ? text : "";
  let { code: T, comments } = getStream(src, "cql");
  // The shared stream ends an unclosed quoted name with its line; the server reads it to its closing quote, a `;` in it too.
  if (T.some((t) => t.open && t.kind === "qident")) {
    const all = tokenize(src, "cql", { longNames: true });
    T = all.filter((t) => t.kind !== "comment");
    comments = all.filter((t) => t.kind === "comment");
  }
  const out: { start: number; end: number }[] = [];
  let start = -1, end = -1;
  let batch = false;
  const close = () => {
    if (start >= 0) out.push({ start, end });
    start = -1;
    batch = false;
  };
  for (let i = 0, from = 0; i < T.length; i++) {
    const t = T[i];
    if (t.kind === "punct" && t.value === ";" && !batch) { close(); from = i + 1; continue; }
    if (start < 0) { start = t.start; from = i; }
    end = t.end;
    if (!isWord(t, "BATCH") || i === from) continue;
    if (batch && isWord(T[i - 1], "APPLY")) { close(); from = i + 1; }
    // Wherever the BEGIN stands, as in the sidecar: after a statement without its `;` too. BEGIN UNLOGGED BATCH has a word between.
    else if (isWord(T[i - 1], "BEGIN") || (i - from > 1 && isWord(T[i - 2], "BEGIN") && isPlainWord(T[i - 1]))) batch = true;
  }
  // A comment nothing closes goes along: without it `DELETE … WHERE id = 1 /* AND ck = 2` would run, and delete more than is read.
  const last = comments[comments.length - 1];
  if (start >= 0 && last?.open && !last.line && last.start >= end) end = last.end;
  close();
  return out;
}

/** The request Execute current statement sends for the cursor at `offset`; null without any. */
export const cqlStatementAt = (text: string, offset: number) => statementHolding(cqlStatements(text), text, offset);

const WRITES = new Set(["INSERT", "UPDATE", "DELETE"]);

/**
 * Where the statement at `offset` starts, for what reads one statement and not a request (its tables): inside a batch the
 * write there, or the first one when the cursor stands before it. INSERT, UPDATE and DELETE are reserved, so none is a name.
 */
export function cqlStatementStart(text: string, offset: number): number {
  const list = cqlStatements(text);
  // On a comment above the first statement: that statement.
  const at = statementHolding(list, text, offset) ?? list.find((s) => s.start > offset);
  if (!at) return offset;
  let found = -1;
  for (const t of getStream(text, "cql").code) {
    if (t.start < at.start) continue;
    if (t.start >= at.end || (t.start > offset && found >= 0)) break;
    if (found < 0 && t.start === at.start && !isWord(t, "BEGIN")) return at.start;
    if (t.kind === "keyword" && WRITES.has(t.upper)) found = t.start;
  }
  return found < 0 ? at.start : found;
}
