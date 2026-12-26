// @vitest-environment jsdom
// The edit keys of the results grid as a Mac keyboard sends them.
import { act, cleanup, render } from "@testing-library/react";
import { forwardRef } from "react";
import { Int32, Utf8 } from "apache-arrow";
import { afterEach, expect, it, vi } from "vitest";

// isMac is read once at import; pin macOS so these run the same on every host.
const { latest } = vi.hoisted(() => {
  Object.defineProperty(navigator, "platform", { value: "MacIntel", configurable: true });
  return { latest: { props: null as any } };
});
vi.mock("@glideapps/glide-data-grid", async (orig) => ({
  ...(await orig<typeof import("@glideapps/glide-data-grid")>()),
  DataEditor: forwardRef(function FakeEditor(props: unknown, _ref) {
    latest.props = props;
    return <canvas />;
  }),
}));
vi.mock("@glideapps/glide-data-grid/dist/index.css", () => ({}));
vi.mock("../../ipc/client", () => ({ rpc: vi.fn() }));

import { CompactSelection } from "@glideapps/glide-data-grid";
import { useUi } from "../../store/ui";
import { ArrowResultSet } from "../model";
import { ResultGrid } from "../ResultGrid";
import { GridStaging } from "../staging";
import { editInfo, makeBatch } from "./fixtures";

afterEach(cleanup);

function setup() {
  const rs = new ArrowResultSet(0);
  rs.append(makeBatch([
    { name: "id", type: new Int32(), values: [1, 2], meta: { "q:pk": "1", "q:typeName": "int", "q:ordinal": "0" } },
    { name: "name", type: new Utf8(), values: ["one", "two"], meta: { "q:typeName": "nvarchar", "q:ordinal": "1" } },
  ]));
  rs.finish(false);
  const staging = new GridStaging(editInfo(), rs, "pg");
  render(<ResultGrid rs={rs} executionId="mac" staging={staging} />);
  const press = (key: string, extra: Record<string, unknown> = {}) => {
    const e = { key, ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, preventDefault: vi.fn(), cancel: vi.fn(), ...extra };
    act(() => latest.props.onKeyDown(e));
    return e;
  };
  return { staging, press };
}

it("⌘ or Ctrl with the delete key (it sends Backspace) marks the selected rows for deletion", () => {
  const { staging, press } = setup();
  act(() => latest.props.onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(1), current: undefined }));
  expect(press("Backspace", { metaKey: true }).cancel).toHaveBeenCalled();
  expect(staging.isDeleted(1)).toBe(true);
  press("Backspace", { ctrlKey: true });
  expect(staging.isDeleted(1)).toBe(false);
  press("Delete", { metaKey: true }); // with Fn, or on a full keyboard
  expect(staging.isDeleted(1)).toBe(true);
});

it("in a text box (the grid's search) the same keys delete text, never rows", () => {
  const { staging, press } = setup();
  act(() => latest.props.onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(1), current: undefined }));
  const box = document.createElement("input");
  document.body.append(box);
  box.focus();
  for (const key of ["Backspace", "Delete"]) expect(press(key, { metaKey: true }).cancel).not.toHaveBeenCalled();
  box.remove();
  expect(staging.hasChanges).toBe(false);
});

it("messages name the keys with the Mac's signs", () => {
  const { press } = setup();
  act(() => latest.props.onGridSelectionChange({ columns: CompactSelection.empty(), rows: CompactSelection.fromSingleSelection(0), current: undefined }));
  press("Backspace");
  expect(useUi.getState().toasts.at(-1)?.text).toBe("Delete sets the selected cells to NULL. To delete rows press ⌘Delete; to set whole rows to NULL press ⌘0.");
});
