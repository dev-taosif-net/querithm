// Whether a text to run holds code, or nothing but comments (S0 of docs/AuditReport/2026-12-21-two-row-top-bar.md):
// after Ctrl+/ the selection stays, and F5 used to send the now commented lines. Read from the tier-1 lexer's tokens with
// each engine's rules (MySQL / TiDB `#` and `-- ` with whitespace, ClickHouse `#`, nesting or not), the scanner
// smartComment reads comments with: never a regex over SQL (CLAUDE.md §2).
import type { Dialect } from "../ipc/contract";
import { getStream, type Token } from "./completion/lexer";
import { isHintOrVersionedComment } from "./smartComment";

/** `code`: something the server runs; `commentsOnly`: comments (and terminators) only; `blank`: not even a comment. */
export type RunnableKind = "code" | "commentsOnly" | "blank";

/**
 * A comment the server reads as code: smartComment's Oracle and MySQL hints and `/*!` comments, MariaDB's `/*M!` and
 * TiDB's `/*T!` executable comments (MySQL dialect), and pg_hint_plan's `/*+` (PostgreSQL). Sending one alone is the
 * server's to answer; holding back a text that would run is the worse mistake.
 *
 * ClickHouse: the tier-1 lexer reads every `#` as a comment, the server (and the sidecar's ClickHouseTokenizer) only `#`
 * followed by a space or `!`; any other `#…` is sent, for the server to answer.
 */
function runsAsCode(text: string, tok: Token, dialect: Dialect): boolean {
  if (isHintOrVersionedComment(text, tok, dialect)) return true;
  if (tok.line) {
    if (dialect === "clickHouse" && text.charCodeAt(tok.start) === 35) {
      const next = text.charCodeAt(tok.start + 1);
      return next !== 32 && next !== 33; // "#x" (or "#" at the end) is not a ClickHouse comment
    }
    return false;
  }
  if (dialect === "mySql") return text.startsWith("/*M!", tok.start) || text.startsWith("/*T!", tok.start);
  if (dialect === "pg") return text.startsWith("/*+", tok.start);
  return false;
}

/** A token that runs nothing on its own: a statement terminator, a T-SQL GO, or Oracle's `/` terminator. */
function separatorOnly(tok: Token, dialect: Dialect): boolean {
  return tok.kind === "go" || (tok.kind === "punct" && tok.value === ";") || (dialect === "oracle" && tok.kind === "operator" && tok.value === "/");
}

/**
 * What running `text` would send. The shared token stream: the editor's own text is usually cached already, and a
 * selection is lexed once here and found again by the run's parameter scan (undeclaredParameters) right after.
 */
export function runnableKind(text: string, dialect: Dialect): RunnableKind {
  if (!text.trim()) return "blank";
  const stream = getStream(text, dialect);
  for (const tok of stream.code) if (!separatorOnly(tok, dialect)) return "code";
  for (const tok of stream.comments) if (runsAsCode(text, tok, dialect)) return "code";
  return stream.comments.length ? "commentsOnly" : "blank";
}
