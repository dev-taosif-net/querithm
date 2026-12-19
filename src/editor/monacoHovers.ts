import { setHoverDelegateFactory } from "monaco-editor/esm/vs/base/browser/ui/hover/hoverDelegateFactory.js";
import { StandaloneServices } from "monaco-editor/esm/vs/editor/standalone/browser/standaloneServices.js";
import { WorkbenchHoverDelegate } from "monaco-editor/esm/vs/platform/hover/browser/hover.js";

// Monaco 0.52.2 standaloneCodeEditor.js replaces the global hover factory for
// each pane of a diff. Its child service dies with the diff. Restore the same
// factory using the standalone root used by editor.create, so both suggest
// tooltips and Find's instant hovers still work after the preview closes.
export function restoreStandaloneHovers() {
  const root = StandaloneServices.initialize({});
  setHoverDelegateFactory((placement, instant) =>
    root.createInstance(WorkbenchHoverDelegate, placement, instant, {}));
}
