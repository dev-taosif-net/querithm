// @vitest-environment jsdom
// The cell editor of Glide Data Grid as patched (patches/@glideapps__glide-data-grid@6.0.3.patch, ARCHITECTURE §16).
// Unpatched, every key armed a timer that ends the edit once some key has asked for it. While the page is busy the browser runs the
// waiting key presses before the waiting timers, so a letter's timer could see the Enter typed after it and end the edit
// without a value: the typed text was gone with no message (CI run 50946461931, UI smoke "grid NULL").
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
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
