// Whether a text to run holds code, or nothing but comments (S0 of docs/AuditReport/2026-12-21-two-row-top-bar.md):
// after Ctrl+/ the selection stays, and F5 used to send the now commented lines. Read from the tier-1 lexer's tokens with
// each engine's rules (MySQL / TiDB `#` and `-- ` with whitespace, ClickHouse `#`, nesting or not), the scanner
// smartComment reads comments with: never a regex over SQL (CLAUDE.md §2).
import type { Dialect } from "../ipc/contract";
import { tokenize, type Token } from "./completion/lexer";
import { isHintOrVersionedComment } from "./smartComment";

/** `code`: something the server runs; `commentsOnly`: comments (and terminators) only; `blank`: not even a comment. */
export type RunnableKind = "code" | "commentsOnly" | "blank";

/**
 * A comment the server reads as code: smartComment's Oracle and MySQL hints and `/*!` comments, MariaDB's `/*M!` and
 * TiDB's `/*T!` executable comments (MySQL dialect), and pg_hint_plan's `/*+` (PostgreSQL). Sending one alone is the
 * server's to answer; holding back a text that would run is the worse mistake.
 */
function runsAsCode(text: string, tok: Token, dialect: Dialect): boolean {
  if (isHintOrVersionedComment(text, tok, dialect)) return true;
  if (tok.line) return false;
  if (dialect === "mySql") return text.startsWith("/*M!", tok.start) || text.startsWith("/*T!", tok.start);
  if (dialect === "pg") return text.startsWith("/*+", tok.start);
  return false;
}

/** A token that runs nothing on its own: a statement terminator or a T-SQL GO. */
function separatorOnly(tok: Token): boolean {
  return tok.kind === "go" || (tok.kind === "punct" && tok.value === ";");
}

/**
 * What running `text` would send. Lexed afresh (`tokenize`, not the shared cache): a selection is not the editor's text,
 * and a cache entry for it would push out the stream the editor types in.
 */
export function runnableKind(text: string, dialect: Dialect): RunnableKind {
  if (!text.trim()) return "blank";
  let comments = false;
  for (const tok of tokenize(text, dialect)) {
    if (tok.kind === "comment") {
      if (runsAsCode(text, tok, dialect)) return "code";
      comments = true;
    } else if (!separatorOnly(tok)) {
      return "code";
    }
  }
  return comments ? "commentsOnly" : "blank";
}
