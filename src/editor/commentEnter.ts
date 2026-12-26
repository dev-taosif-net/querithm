// Enter in a block comment goes on with its ` * ` lines, in every dialect. Decided from the lexer's tokens: Monaco's own
// `onEnterRules` see the text of two lines only, and took ` * b` of a multiplication, or a `/*` inside a string, for a comment.
// The action is bound to Enter only while the cursor stands behind a line's leading `*` or `/*` (`LINE_KEY`); every other
// Enter stays Monaco's.
import type { monaco } from "./monaco";
import type { Dialect } from "../ipc/contract";
import { dialectForLanguage } from "../engines";
import { lineEnd, lineStart, skipBlanks } from "./completion/clientLines";
import { getStream } from "./completion/lexer";
import { lastStartingBefore } from "./completion/scanner";
import { isHintOrVersionedComment } from "./smartComment";

/** What Enter puts in place of `start` to `end`; the cursor goes to `caret` characters behind `start`. */
export interface CommentLine { start: number; end: number; text: string; caret: number }

/** What Enter types over the selection `start` to `end` where a block comment decides it; undefined where it is a plain line break. */
export function commentEnter(text: string, start: number, end: number, dialect: Dialect, eol = "\n"): CommentLine | undefined {
  const { comments } = getStream(text, dialect), c = comments[lastStartingBefore(comments, start)];
  if (!c || c.line || c.data || isHintOrVersionedComment(text, c, dialect)) return undefined;
  const from = lineStart(text, start), first = skipBlanks(text, from), indent = text.slice(from, first);
  const above = c.start < from, closing = c.open ? Infinity : c.end - 2;
  const typed = (begin: string, rest = "", to = end): CommentLine => ({ start, end: to, text: eol + begin + rest, caret: eol.length + begin.length });
  if (start >= c.end && !c.open) {
    // Behind a ` */` on a line of its own the indent is again the one of the line that opened the comment.
    const opening = lineStart(text, c.start), before = text.slice(opening, skipBlanks(text, opening));
    return above && first === closing && indent === `${before} ` && skipBlanks(text, c.end) >= start ? typed(before) : undefined;
  }
  if (start < c.start + 2 || end > closing) return undefined;
  if (c.start === first) {
    // `/*| */` opens up to three lines.
    return skipBlanks(text, end) === closing && skipBlanks(text, c.end) >= lineEnd(text, c.end)
      ? typed(`${indent} * `, `${eol}${indent} `, closing) : typed(`${indent} * `);
  }
  const star = above && first < start && text[first] === "*" && first !== closing;
  return star && (first + 1 >= lineEnd(text, first) || " \t".includes(text[first + 1])) ? typed(`${indent}* `) : undefined;
}

/** The context key: the cursor stands behind the `*` or `/*` that its line begins with. */
export const LINE_KEY = "querithm.commentLine";

/** Binds Enter in `editor` to `commentEnter`. `enter`: Monaco's key code. */
export function addCommentEnter(editor: monaco.editor.IStandaloneCodeEditor, enter: number): void {
  const key = editor.createContextKey<boolean>(LINE_KEY, false);
  const update = () => {
    const model = editor.getModel(), at = editor.getPosition();
    if (!model || !at) return key.set(false);
    const line = model.getLineContent(at.lineNumber), first = skipBlanks(line, 0);
    key.set(first < at.column - 1 && (line[first] === "*" || line.startsWith("/*", first)));
  };
  editor.onDidChangeCursorPosition(update);
  editor.onDidChangeModel(update);
  editor.addAction({
    id: "querithm.commentEnter", label: "New Line in Comment", keybindings: [enter], precondition: "!editorReadonly",
    keybindingContext: `${LINE_KEY} && editorTextFocus && !suggestWidgetVisible && !renameInputVisible`,
    run: (ed) => runCommentEnter(ed as monaco.editor.IStandaloneCodeEditor),
  });
}

/** Enter at every cursor: in comments their next line, else what Monaco types. */
export function runCommentEnter(ed: monaco.editor.IStandaloneCodeEditor): void {
  const model = ed.getModel();
  if (!model) return;
  const text = model.getValue(), dialect = dialectForLanguage(model.getLanguageId());
  const lines = (ed.getSelections() ?? []).map((s) => commentEnter(text, model.getOffsetAt({ lineNumber: s.startLineNumber, column: s.startColumn }),
    model.getOffsetAt({ lineNumber: s.endLineNumber, column: s.endColumn }), dialect, model.getEOL()));
  if (!lines.length || !lines.every((l) => l !== undefined)) {
    ed.trigger("keyboard", "type", { text: "\n" });
    return;
  }
  ed.pushUndoStop();
  ed.executeEdits("querithm.commentEnter", lines.map((l) => {
    const a = model.getPositionAt(l.start), b = model.getPositionAt(l.end);
    return { range: { startLineNumber: a.lineNumber, startColumn: a.column, endLineNumber: b.lineNumber, endColumn: b.column }, text: l.text };
  }));
  ed.pushUndoStop();
  // Each cursor moves by its own caret and by what the edits before it added.
  const carets = lines.map((l) => {
    const at = model.getPositionAt(lines.reduce((sum, o) => (o.start < l.start ? sum + o.text.length - (o.end - o.start) : sum), l.start + l.caret));
    return { selectionStartLineNumber: at.lineNumber, selectionStartColumn: at.column, positionLineNumber: at.lineNumber, positionColumn: at.column };
  });
  ed.setSelections(carets);
  ed.revealPosition({ lineNumber: carets[0].positionLineNumber, column: carets[0].positionColumn });
}
