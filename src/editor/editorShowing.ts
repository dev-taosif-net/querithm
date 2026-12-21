import { monaco } from "./monaco";

/**
 * The editor showing a model, for features that act where the user is (completion's late answers, name marks): the one
 * with text focus first, else the first that shows it. While Compare with server is open the tab's model is shown twice
 * (the main editor and the compare's right side); the first one listed is the main editor, which is not where the user
 * types then.
 */
export function editorShowing(model: monaco.editor.ITextModel): monaco.editor.ICodeEditor | undefined {
  let first: monaco.editor.ICodeEditor | undefined;
  for (const e of monaco.editor.getEditors()) {
    if (e.getModel() !== model) continue;
    if (e.hasTextFocus()) return e;
    first ??= e;
  }
  return first;
}
