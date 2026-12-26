import type { monaco } from "./monaco";

/** `editor.addAction` for an editor that may close while the app runs: Monaco keeps the action's command and key after that, and with them the editor. */
export function addAction(editor: monaco.editor.IStandaloneCodeEditor, action: monaco.editor.IActionDescriptor): void {
  const bound = editor.addAction(action);
  editor.onDidDispose(() => bound.dispose());
}
