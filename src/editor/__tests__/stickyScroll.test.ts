// @vitest-environment jsdom
import { expect, it, vi } from "vitest";
import { StickyScrollController } from "monaco-editor/esm/vs/editor/contrib/stickyScroll/browser/stickyScrollController.js";

it.each(["edit", "switch", "unchanged"])("sticky scroll checks the document again after awaiting folding (%s)", async (change) => {
  let version = 1;
  let model = { getVersionId: () => version };
  const draw = vi.fn();
  const controller = {
    _editor: { getModel: () => model, getContribution: () => null },
    _minRebuildFromLine: undefined as number | undefined,
    _updateAndGetMinRebuildFromLine: StickyScrollController.prototype._updateAndGetMinRebuildFromLine,
    findScrollWidgetState: () => ({ startLineNumbers: [] }),
    _stickyScrollVisibleContextKey: { set: vi.fn() },
    _stickyScrollWidget: { setState: draw },
  };
  const rendering = StickyScrollController.prototype._updateState.call(controller, 5);
  if (change === "edit") version++;
  if (change === "switch") model = { getVersionId: () => version };
  await rendering;
  expect(draw).toHaveBeenCalledTimes(change === "unchanged" ? 1 : 0);
  // A discarded render leaves its rebuild line for the render the change triggers; a drawn one used it up.
  expect(controller._minRebuildFromLine).toBe(change === "unchanged" ? undefined : 5);
});
