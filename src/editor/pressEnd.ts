// The end of a mouse press that began in an editor, wherever the pointer is then. Monaco's onMouseUp fires only over the
// editor, so it never tells of a drag-select released below it, over the results panel.
import type { monaco } from "./monaco";

/** Calls `end` once per press in `editor` as the window sees the button go up (before the editor's own mouse-up). */
export function onPressEnd(editor: monaco.editor.ICodeEditor, end: () => void): { dispose(): void } {
  let win: Window | null | undefined;
  const stop = () => {
    win?.removeEventListener("mouseup", up, true);
    win = undefined;
  };
  const up = () => {
    stop();
    end();
  };
  const down = editor.onMouseDown(() => {
    stop();
    win = editor.getDomNode()?.ownerDocument?.defaultView;
    win?.addEventListener("mouseup", up, true);
  });
  return { dispose: () => { down.dispose(); stop(); } };
}
