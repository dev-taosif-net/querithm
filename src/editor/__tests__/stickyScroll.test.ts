// @vitest-environment jsdom
import { expect, it, vi } from "vitest";
import { StickyScrollController } from "monaco-editor/esm/vs/editor/contrib/stickyScroll/browser/stickyScrollController.js";

it.each(["edit", "switch", "unchanged"])("sticky scroll checks the document again after awaiting folding (%s)", async (change) => {
  let version = 1;
  let model = { getVersionId: () => version };
  const draw = vi.fn();
  const controller = {
    _editor: { getModel: () => model, getContribution: () => null },
    findScrollWidgetState: () => ({ startLineNumbers: [] }),
    _stickyScrollVisibleContextKey: { set: vi.fn() },
    _stickyScrollWidget: { setState: draw },
  };
  const rendering = StickyScrollController.prototype._updateState.call(controller);
  if (change === "edit") version++;
  if (change === "switch") model = { getVersionId: () => version };
  await rendering;
  expect(draw).toHaveBeenCalledTimes(change === "unchanged" ? 1 : 0);
});
