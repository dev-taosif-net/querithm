import { describe, expect, it, vi } from "vitest";

const editors: { model: unknown; focus: boolean }[] = [];
vi.mock("../monaco", () => ({
  monaco: { editor: { getEditors: () => editors.map((e) => ({ getModel: () => e.model, hasTextFocus: () => e.focus, e })) } },
}));
const { editorShowing } = await import("../editorShowing");

describe("editorShowing (completion's late answers, name marks)", () => {
  it("the editor the user types in when two show the model (the main editor and the compare's right side)", () => {
    const tab = {}, other = {};
    editors.length = 0;
    editors.push({ model: other, focus: true }, { model: tab, focus: false }, { model: tab, focus: true });
    expect((editorShowing(tab as never) as any).e).toBe(editors[2]);
    // Nobody showing it has focus: the first that shows it, as before.
    editors[2].focus = false;
    expect((editorShowing(tab as never) as any).e).toBe(editors[1]);
    expect(editorShowing({} as never)).toBeUndefined();
  });
});
