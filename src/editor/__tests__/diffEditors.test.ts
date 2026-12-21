import { describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({ order: [] as string[], forgot: [] as unknown[] }));
vi.mock("../monaco", () => ({
  monaco: {
    editor: {
      createDiffEditor: vi.fn((_host: unknown, opts: unknown) => {
        const view = { dispose: vi.fn(() => h.order.push("view.dispose")) };
        return {
          opts, view,
          createViewModel: vi.fn(() => view),
          setModel: vi.fn((m: unknown) => h.order.push(m ? "setModel(view)" : "setModel(null)")),
          dispose: vi.fn(() => h.order.push("editor.dispose")),
        };
      }),
    },
  },
}));
vi.mock("../monacoInternals", () => ({ forgetDiffEditor: (e: unknown) => { h.order.push("forget"); h.forgot.push(e); return true; } }));

const { openDiffEditor } = await import("../diffEditors");

/** A model with the decorations Monaco's view model left (`unchanged`) and others that are not its to remove. */
function model(disposed = false) {
  const decorations = [
    { id: "u1", ownerId: 0, options: { description: "unchanged" } },
    { id: "u2", ownerId: 0, options: { description: "unchanged" } },
    { id: "bar", ownerId: 7, options: { description: "unchanged" } }, // an editor's own: not the view model's
    { id: "w", ownerId: 0, options: { description: "word-highlight" } },
  ];
  return {
    removed: [] as string[][],
    isDisposed: () => disposed,
    getAllDecorations: () => decorations,
    deltaDecorations(ids: string[], add: unknown[]) { this.removed.push(ids); expect(add).toEqual([]); return []; },
  };
}

describe("openDiffEditor (every diff editor of the app)", () => {
  it("shows the pair through its own view model and closes in the order Monaco needs, taking the editor off its list", () => {
    h.order.length = 0;
    const original = model(), modified = model();
    const d = openDiffEditor({} as never, { readOnly: true }, original as never, modified as never);
    const ed = d.editor as any;
    expect(ed.createViewModel).toHaveBeenCalledWith({ original, modified });
    expect(ed.setModel).toHaveBeenCalledWith(ed.view);
    d.dispose();
    expect(h.order).toEqual(["setModel(view)", "setModel(null)", "forget", "editor.dispose", "view.dispose"]);
    expect(h.forgot).toContain(ed);
    // The view model's folded-region marks go from both models (Monaco leaves them); nobody else's do.
    expect(original.removed).toEqual([["u1", "u2"]]);
    expect(modified.removed).toEqual([["u1", "u2"]]);
    // A second dispose does nothing.
    d.dispose();
    expect(h.order).toHaveLength(5);
  });
  it("a model already disposed, or one that throws, never fails the close", () => {
    const thrower = { isDisposed: () => false, getAllDecorations: () => { throw new Error("disposed"); } };
    const d = openDiffEditor({} as never, {}, model(true) as never, thrower as never);
    expect(() => d.dispose()).not.toThrow();
  });
});
