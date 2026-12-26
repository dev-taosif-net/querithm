// @vitest-environment jsdom
// The cell editor of Glide Data Grid as patched (patches/@glideapps__glide-data-grid@6.0.3.patch, ARCHITECTURE §16).
// Unpatched, every key armed a timer that ends the edit once some key has asked for it. The browser runs waiting key presses
// before waiting timers, so a letter's timer could see the Enter typed after it and end the edit without a value: the typed
// text was gone with no message (CI run 50946461931, UI smoke "grid NULL"). With a timer for Enter alone, the keys typed after
// it still went to the cell being closed: `5` Enter `6` Enter kept only the 5 (measured in Chrome, 2026-12-26).
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readFileSync } from "node:fs";
import { GridCellKind, type GridCell } from "@glideapps/glide-data-grid";
// The package exports only its entry point; the editor is tested by its file, the one the entry point loads.
// @ts-expect-error no declaration is exported for it
import OverlayEditor from "../../../node_modules/@glideapps/glide-data-grid/dist/esm/internal/data-grid-overlay-editor/data-grid-overlay-editor.js";

const cell: GridCell = { kind: GridCellKind.Text, data: "1", displayData: "1", allowOverlay: true };
const theme = { cellHorizontalPadding: 8, cellVerticalPadding: 3 };

function open() {
  const portal = document.createElement("div");
  portal.id = "portal";
  document.body.append(portal);
  const finish = vi.fn();
  const provideEditor = () => ({
    editor: (p: any) => <textarea value={p.value.data} onChange={(e) => p.onChange({ ...p.value, data: e.target.value })} />,
  });
  render(
    <OverlayEditor
      target={{ x: 0, y: 0, width: 80, height: 22 }} content={cell} cell={[1, 0]} id="t" theme={theme} highlight forceEditMode={false}
      onFinishEditing={finish} getCellRenderer={() => undefined} provideEditor={provideEditor} markdownDivCreateNode={undefined}
    />,
  );
  const box = portal.querySelector("textarea")!;
  /** One letter as the browser sends it: the key, then the new text. */
  const letter = (text: string) => {
    fireEvent.keyDown(box, { key: text.at(-1) });
    fireEvent.change(box, { target: { value: text } });
  };
  return { box, finish, letter };
}

beforeEach(() => void vi.useFakeTimers());
afterEach(() => {
  cleanup();
  document.getElementById("portal")?.remove();
  vi.useRealTimers();
});

describe("Glide's cell editor", () => {
  it.each([["Enter", {}, [0, 1], true], ["Tab", {}, [1, 0], true], ["Tab", { shiftKey: true }, [-1, 0], true], ["Escape", {}, [0, 0], false]] as const)(
    "%s %j ends the edit with the key itself, before any timer, and only once", (key, mods, motion, saves) => {
      const { box, finish, letter } = open();
      letter("5");
      fireEvent.keyDown(box, { key, ...mods });
      expect(finish).toHaveBeenCalledTimes(1);
      expect(finish.mock.calls[0]).toEqual([saves ? expect.objectContaining({ data: "5" }) : undefined, motion]);
      // A key that still reaches the closing editor ends nothing again.
      fireEvent.keyDown(box, { key: "Enter" });
      act(() => void vi.runAllTimers());
      expect(finish).toHaveBeenCalledTimes(1);
    });

  // A lazy editor had an empty fallback: until its file came, each letter opened the edit anew and Enter closed it empty.
  it.each(["esm", "cjs"])("comes with the grid, not on the first edit (%s)", (build) => {
    const grid = readFileSync(`node_modules/@glideapps/glide-data-grid/dist/${build}/data-editor/data-editor.js`, "utf8");
    expect(grid).toContain("data-grid-overlay-editor.js");
    expect(grid).not.toContain("React.lazy");
  });

  it("Enter saves the typed text when the letters' timers run only after it (regression: the edit was lost)", () => {
    const { box, finish, letter } = open();
    for (const t of ["N", "NU", "NUL", "NULL"]) letter(t);
    fireEvent.keyDown(box, { key: "Enter" });
    act(() => void vi.runAllTimers()); // the busy page: every timer waited until here
    expect(finish).toHaveBeenCalledTimes(1);
    expect(finish.mock.calls[0][0]).toMatchObject({ data: "NULL" });
    expect(finish.mock.calls[0][1]).toEqual([0, 1]);
  });
  it("Tab does too, and moves right", () => {
    const { box, finish, letter } = open();
    letter("7");
    fireEvent.keyDown(box, { key: "Tab" });
    act(() => void vi.runAllTimers());
    expect(finish).toHaveBeenCalledTimes(1);
    expect(finish.mock.calls[0][0]).toMatchObject({ data: "7" });
    expect(finish.mock.calls[0][1]).toEqual([1, 0]);
  });
  it("Esc still ends the edit without a value, and a letter alone ends nothing", () => {
    const { box, finish, letter } = open();
    letter("7");
    act(() => void vi.runAllTimers());
    expect(finish).not.toHaveBeenCalled();
    fireEvent.keyDown(box, { key: "Escape" });
    act(() => void vi.runAllTimers());
    expect(finish).toHaveBeenCalledTimes(1);
    expect(finish.mock.calls[0]).toEqual([undefined, [0, 0]]);
  });
});
