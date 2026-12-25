// Oracle statement boundaries and bind variables in the webview (D4 S06), on tier-1 tokens: a port of the sidecar's
// OracleSplitter and OracleLanguageService.Binds, held to the same answers by one fixture both suites read
// (__tests__/fixtures/oracle-statements.json; OracleEditorSupportTests on the .NET side). The sidecar still decides what
// runs: this only places the cursor's statement (Execute current statement) and asks for the parameters a run needs.
import { endsLine, isPlSql, sqlplusCommandAt, startsLine } from "./clientLines";
import { getStream, type Token } from "./lexer";

export type OracleStatementKind = "sql" | "plsql" | "client";

export interface OracleStatement {
  kind: OracleStatementKind;
  /** The text the driver gets: a SQL statement without its `;`, a PL/SQL unit with its final `END;`, no `/` line. */
  start: number;
  end: number;
  /** Code tokens (no comments) of the statement, terminator excluded. */
  code: Token[];
}

const isWord = (t: Token | undefined, w?: string) => !!t && (t.kind === "keyword" || t.kind === "ident") && (w === undefined || t.upper === w);
const isPunct = (t: Token, v: string) => t.kind === "punct" && t.value === v;

/** The statements of an Oracle script, as SQL*Plus and the sidecar draw them. Never throws. */
export function oracleStatements(text: string): OracleStatement[] {
  const src = typeof text === "string" ? text : "";
  const T = getStream(src, "oracle").code;
  const out: OracleStatement[] = [];
  let code: Token[] = [];
  let plsql: boolean | null = null;
  const close = () => {
    if (code.length) {
      const kind = (plsql ??= isPlSql(code)) ? "plsql" : "sql";
      out.push({ kind, start: code[0].start, end: code[code.length - 1].end, code });
    }
    code = [];
    plsql = null;
  };
  for (let i = 0; i < T.length; i++) {
    const t = T[i];
    if (t.kind === "operator" && t.value === "/" && startsLine(src, t.start) && endsLine(src, t.end)) {
      close();
      continue;
    }
    const end = code.length ? -1 : sqlplusCommandAt(src, t, T[i + 1]);
    if (end >= 0) {
      // To the end of its line; a trailing "-" continues it on the next one.
      let raw = src.slice(t.start, end).trimEnd();
      if (raw.endsWith(";")) raw = raw.slice(0, -1).trimEnd();
      const own: Token[] = [];
      let k = i;
      while (k < T.length && T[k].start < end) own.push(T[k++]);
      out.push({ kind: "client", start: t.start, end: t.start + raw.length, code: own });
      i = k - 1;
      continue;
    }
    if (isPunct(t, ";")) {
      plsql ??= isPlSql(code);
      if (!plsql) { close(); continue; }
    }
    code.push(t);
  }
  close();
  return out;
}

/** A bind's dictionary spelling: `:emp` → `EMP`, `:"Emp"` → `Emp`, `:1` → `1` (OracleIdentifiers.Identity). */
export function bindIdentity(token: string): string {
  const name = token.startsWith(":") ? token.slice(1) : token;
  if (name.startsWith('"')) return name.slice(1, name.endsWith('"') && name.length > 1 ? -1 : undefined);
  return name.toUpperCase();
}

/**
 * The bind variables a script takes, each once in order of first use, as written the first time: SQL*Plus commands and
 * stored PL/SQL (`CREATE …`, where a trigger's `:NEW` / `:OLD` are row records) take none.
 */
export function oracleBinds(text: string): string[] {
  const seen = new Set<string>();
  const out: string[] = [];
  for (const st of oracleStatements(text)) {
    if (st.kind === "client" || isWord(st.code[0], "CREATE")) continue;
    for (const t of st.code) {
      if (t.kind !== "param") continue;
      const id = bindIdentity(t.value);
      if (seen.has(id)) continue;
      seen.add(id);
      out.push(t.value);
    }
  }
  return out;
}

/** The statement Execute current statement runs for the cursor at `offset`. */
export const oracleStatementAt = (text: string, offset: number) => statementHolding(oracleStatements(text), text, offset);

/**
 * Of a script's statements in order, the one holding `offset` (or right after its `;`); in the space between statements, one
 * starting later on the cursor's line, else the one before. Null for an empty list.
 */
export function statementHolding(list: readonly { start: number; end: number }[], text: string, offset: number): { start: number; end: number } | null {
  const src = typeof text === "string" ? text : "";
  let before: { start: number; end: number } | null = null;
  for (const st of list) {
    // Right after its ; still belongs to the statement it ends (as on the other engines).
    if (offset >= st.start && (offset <= st.end || src.slice(st.end, offset) === ";")) return { start: st.start, end: st.end };
    if (st.start > offset) {
      if (!src.slice(offset, st.start).includes("\n")) return { start: st.start, end: st.end };
      break;
    }
    before = st;
  }
  return before ? { start: before.start, end: before.end } : null;
}
