// Whether a text to run holds code, or nothing but comments (S0 of the two-row top bar, ARCHITECTURE §7):
// after Ctrl+/ the selection stays, and F5 used to send the now commented lines. Read from the tier-1 lexer's tokens with
// each engine's rules (MySQL / TiDB `#` and `-- ` with whitespace, ClickHouse `# ` and `#!`, nesting or not), the scanner
// smartComment reads comments with: never a regex over SQL (CLAUDE.md §2).
import type { Dialect } from "../ipc/contract";
import { DIALECTS } from "../engines";
import { getStream, tokenize, type Token } from "./completion/lexer";
import { isHintOrVersionedComment } from "./smartComment";

/** `code`: something the server runs; `commentsOnly`: comments (and terminators) only; `blank`: not even a comment. */
export type RunnableKind = "code" | "commentsOnly" | "blank";

/** A token that runs nothing on its own: a statement terminator, a T-SQL GO, or Oracle's `/` terminator. */
function separatorOnly(tok: Token, dialect: Dialect): boolean {
  return tok.kind === "go" || (tok.kind === "punct" && tok.value === ";") || (dialect === "oracle" && tok.kind === "operator" && tok.value === "/");
}

/** How much of a long text is read first: a selection of code says so in its first lines. */
const HEAD_CHARS = 4_000;
/**
 * Whether the first lines of a long text hold code, read without the rest. The last token is left out: the cut can make
 * something else of it (an open comment or string). False says nothing.
 */
function startsWithCode(text: string, dialect: Dialect): boolean {
  if (text.length < 2 * HEAD_CHARS) return false;
  const cut = text.lastIndexOf("\n", HEAD_CHARS);
  const head = cut > 0 ? tokenize(text.slice(0, cut), dialect) : [];
  return head.slice(0, -1).some((t) => t.kind !== "comment" && !t.open && !separatorOnly(t, dialect));
}

/**
 * What running `text` would send. The shared token stream: the editor's own text is usually cached already, and a
 * selection is lexed once here and found again by the run's parameter scan (undeclaredParameters) right after.
 * `cache: false` lexes without the shared cache: for a look ahead of a run (Run's mark, its count on the top bar), where
 * a long selection must not take over the editor's cached stream and cost the next keystroke a full lex.
 */
export function runnableKind(text: string, dialect: Dialect, { cache = true }: { cache?: boolean } = {}): RunnableKind {
  if (!text.trim()) return "blank";
  // Commands have no SQL tokens to tell by: the sidecar reads the text and says what it holds. Run is never held back here.
  if (DIALECTS[dialect].commandLines) return "code";
  let code: Token[];
  let comments: Token[];
  if (cache) ({ code, comments } = getStream(text, dialect));
  else {
    if (startsWithCode(text, dialect)) return "code";
    const all = tokenize(text, dialect);
    code = all.filter((t) => t.kind !== "comment");
    comments = all.filter((t) => t.kind === "comment");
  }
  for (const tok of code) if (!separatorOnly(tok, dialect)) return "code";
  for (const tok of comments) if (isHintOrVersionedComment(text, tok, dialect)) return "code";
  return comments.length ? "commentsOnly" : "blank";
}
