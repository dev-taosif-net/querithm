// CQL statement boundaries in the webview (Phase D8), on tier-1 tokens: a port of the sidecar's CqlScript.Split, held to
// the same answers by one fixture both suites read (__tests__/fixtures/cql-statements.json; CqlClassifierTests on the .NET
// side). The sidecar still decides what runs: this only places the cursor's request (Execute current statement).
import { getStream, type Token } from "./lexer";
import { statementHolding } from "./oracleStatements";

const isWord = (t: Token | undefined, w: string) => !!t && (t.kind === "keyword" || t.kind === "ident") && t.upper === w;
const isPlainWord = (t: Token | undefined) => !!t && (t.kind === "keyword" || t.kind === "ident");

/**
 * The requests of a CQL script. They end at `;`, except that a batch runs to its `APPLY BATCH`: one of its writes sent alone would
 * lose the others, and the batch's timestamp, without a word. Never throws.
 */
export function cqlStatements(text: string): { start: number; end: number }[] {
  const src = typeof text === "string" ? text : "";
  const { code: T, comments } = getStream(src, "cql");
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
