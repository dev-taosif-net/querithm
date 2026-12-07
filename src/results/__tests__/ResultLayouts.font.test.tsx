// @vitest-environment jsdom
// A stacked pane's fitted height follows a new results grid font at once (docs/plans/font-picker.md, OPEN-ITEMS
// "font picker: what is left" (6)): the panes are memoized, so the row size is one of the props they compare.
import { afterEach, describe, expect, it } from "vitest";
import { act, cleanup, render } from "@testing-library/react";
import { StackedSets, type PaneModel } from "../ResultLayouts";
import { DEFAULT_GRID_FONT, gridFontOf, useGridFont } from "../gridScale";
import { fitHeight } from "../resultLayout";
import { gridMetrics, MONO_FALLBACK } from "../../theme/fonts";
import { ordersSet } from "./fixtures";

afterEach(() => {
  cleanup();
  useGridFont.setState(DEFAULT_GRID_FONT, true);
});

const pane = (i: number): PaneModel => ({ key: `e1:${i}`, executionId: "e1", rs: ordersSet(i), current: true, pinned: false });

function renderStack(panes: PaneModel[]) {
  return render(
    <StackedSets
      items={panes.map((p) => ({ kind: "pane" as const, pane: p }))}
      chartKeys={new Set()}
      selectedKey={panes[0].key}
      renderBody={() => <div data-testid="body" />}
      onSelect={() => {}}
      tools={() => null}
    />,
  );
}

const bodyHeights = () => [...document.querySelectorAll<HTMLElement>("[data-q-pane-body]")].map((b) => parseInt(b.style.height));

describe("stacked panes and the grid font", () => {
  it("every fitted pane, selected or not, takes the new row height at once", () => {
    const panes = [pane(0), pane(1), pane(2)];
    renderStack(panes);
    const rows = panes[0].rs.rowCount;
    // The panel's height before its ResizeObserver reports: 400 px (StackedSets' first value).
    expect(bodyHeights()).toEqual([fitHeight(rows, 400), fitHeight(rows, 400), fitHeight(rows, 400)]);
    const before = bodyHeights()[1];
    act(() => useGridFont.setState(gridFontOf(MONO_FALLBACK, gridMetrics({ gridFontSize: 18, gridFontWeight: "400", gridRowDensity: "roomy" }), true), true));
    const after = bodyHeights();
    expect(after[1]).toBeGreaterThan(before);
    expect(after).toEqual([fitHeight(rows, 400), fitHeight(rows, 400), fitHeight(rows, 400)]);
    // The same row and header height again (another font family): no pane changes.
    act(() => useGridFont.setState(gridFontOf('"Hack", monospace', gridMetrics({ gridFontSize: 18, gridFontWeight: "400", gridRowDensity: "roomy" }), true), true));
    expect(bodyHeights()).toEqual(after);
  });
});
