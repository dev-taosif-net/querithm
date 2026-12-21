import { monaco } from "./monaco";
import { forgetDiffEditor } from "./monacoInternals";

/** A diff editor made by openDiffEditor, with the one way to close it. */
export interface OpenDiffEditor {
  editor: monaco.editor.IStandaloneDiffEditor;
  /** Lets go of the models, disposes the editor and its view model, and takes it off Monaco's list. Models stay the caller's. */
  dispose(): void;
}

/**
 * A Monaco diff editor showing `original` and `modified` through a view model of its own, closed by `dispose()`. Every
 * diff editor of the app (Compare with server, schema compare, the rename preview) is made here, because Monaco 0.52
 * leaks two things a plain `createDiffEditor` + `setModel({ original, modified })` + `dispose()` leaves behind:
 * - the view model `setModel({ … })` makes is never disposed (its ref count stays at 1), and it listens to both models;
 * - the diff editor stays in `getDiffEditors()` for good, with its DOM, its last pair and the keybinding service's key
 *   listeners (forgetDiffEditor takes it off).
 * It also removes the `unchanged` decorations the view model puts on both models for folded regions, which Monaco
 * leaves there: a model that outlives the editor (a tab's, shown on the compare's right side) would gather them.
 */
export function openDiffEditor(
  host: HTMLElement, options: monaco.editor.IStandaloneDiffEditorConstructionOptions,
  original: monaco.editor.ITextModel, modified: monaco.editor.ITextModel,
): OpenDiffEditor {
  const editor = monaco.editor.createDiffEditor(host, options);
  let view: ReturnType<typeof editor.createViewModel>;
  try {
    view = editor.createViewModel({ original, modified });
    editor.setModel(view);
  } catch (e) {
    // Never left half made: the editor (and its place on Monaco's list) goes with the failure.
    forgetDiffEditor(editor);
    editor.dispose();
    throw e;
  }
  let disposed = false;
  return {
    editor,
    dispose() {
      if (disposed) return;
      disposed = true;
      // Models first: a model disposed under the editor makes Monaco report an error, and nothing may keep them.
      editor.setModel(null);
      forgetDiffEditor(editor);
      editor.dispose();
      view.dispose();
      for (const m of [original, modified]) dropUnchanged(m);
    },
  };
}

/** The view model's folded-region marks (description `unchanged`, no owner) on a model still alive. */
function dropUnchanged(model: monaco.editor.ITextModel) {
  try {
    if (model.isDisposed()) return;
    // `description` is on every decoration's options at runtime; the public typings leave it out.
    const ids = model.getAllDecorations().filter((d) => d.ownerId === 0 && (d.options as { description?: string }).description === "unchanged").map((d) => d.id);
    if (ids.length) model.deltaDecorations(ids, []);
  } catch {
    /* a tidy-up only: closing the editor never fails on it */
  }
}
