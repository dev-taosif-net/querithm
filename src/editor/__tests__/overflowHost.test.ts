// @vitest-environment jsdom
import { describe, expect, it } from "vitest";
import { createOverflowHost, pruneOverflowHost } from "../overflowHost";

/** Minimal document stand-in: elements with className/style and a body that records children. */
function fakeDocument() {
  const children: unknown[] = [];
  const body = { appendChild: (c: unknown) => (children.push(c), c) };
  const createElement = (tag: string) => ({ tagName: tag.toUpperCase(), className: "", style: {} as Record<string, string> });
  return { doc: { body, createElement } as unknown as Pick<Document, "createElement" | "body">, children };
}

// Regression: the suggest list rendered far from the cursor because Dockview's `contain: layout` re-anchored
// Monaco's fixed widgets to the panel; they must live in a body-level host instead.
describe("createOverflowHost", () => {
  it("appends a fresh host to <body>, outside any dock panel", () => {
    const { doc, children } = fakeDocument();
    const a = createOverflowHost(doc);
    const b = createOverflowHost(doc);
    expect(children).toEqual([a, b]);
    expect(a).not.toBe(b);
  });

  it("is a .monaco-editor so theme variables and widget styles still apply", () => {
    const { doc } = fakeDocument();
    expect(createOverflowHost(doc).className.split(" ")).toContain("monaco-editor");
  });

  it("is a zero-size origin layer above the dock and below modals", () => {
    const { doc } = fakeDocument();
    const s = createOverflowHost(doc).style;
    expect([s.position, s.top, s.left, s.width, s.height]).toEqual(["absolute", "0", "0", "0", "0"]);
    expect(Number(s.zIndex)).toBeGreaterThan(0);
    expect(Number(s.zIndex)).toBeLessThan(40);
  });
});

// Regression (stress 2026-12-01): Monaco 0.52.2 leaves each disposed view's overflowing overlay-widget node in the host,
// one per setModel (every tab switch), so <body> grew by 18 elements per 10 tabs opened and closed, without end.
describe("pruneOverflowHost", () => {
  /** A host as Monaco leaves it after views come and go: [content, overlay] per view, a widget in one old overlay. */
  function host(views: number, widgetIn?: number) {
    const el = createOverflowHost(document);
    const overlays: HTMLElement[] = [];
    for (let v = 0; v < views; v++) {
      const content = document.createElement("div");
      content.className = "overflowingContentWidgets";
      const overlay = document.createElement("div");
      overlay.className = "overflowingOverlayWidgets";
      if (v === widgetIn) overlay.appendChild(document.createElement("div"));
      el.append(content, overlay);
      overlays.push(overlay);
    }
    return { el, overlays };
  }

  it("removes the empty overlay nodes of views that are gone and keeps the live view's (the last)", () => {
    const { el, overlays } = host(4);
    expect(pruneOverflowHost(el)).toBe(3);
    expect([...el.querySelectorAll(".overflowingOverlayWidgets")]).toEqual([overlays[3]]);
    // Content-widget nodes are Monaco's own to remove: untouched.
    expect(el.querySelectorAll(".overflowingContentWidgets")).toHaveLength(4);
  });

  it("never removes a node that still holds a widget, nor the only one", () => {
    const { el, overlays } = host(3, 1);
    expect(pruneOverflowHost(el)).toBe(1);
    expect([...el.querySelectorAll(".overflowingOverlayWidgets")]).toEqual([overlays[1], overlays[2]]);
    const single = host(1);
    expect(pruneOverflowHost(single.el)).toBe(0);
    expect(single.el.querySelectorAll(".overflowingOverlayWidgets")).toHaveLength(1);
  });
});
