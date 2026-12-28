// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { installBrowserDefaultsGuard, isPageKey, keepsBrowserMenu } from "../browserDefaults";

let off: () => void;
beforeEach(() => {
  off = installBrowserDefaultsGuard();
});
afterEach(() => {
  off();
  window.getSelection()?.removeAllRanges();
  document.body.innerHTML = "";
});

const add = (html: string) => {
  document.body.innerHTML = html;
  return document.body.firstElementChild as HTMLElement;
};
/** Whether the browser would still do its own part. */
const goesOn = (el: Element, e: Event) => el.dispatchEvent(e);
const rightClick = (el: Element, clientX = 0, clientY = 0) => goesOn(el, new MouseEvent("contextmenu", { bubbles: true, cancelable: true, clientX, clientY }));
const press = (el: Element, init: KeyboardEventInit) => goesOn(el, new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init }));

describe("the browser's own context menu", () => {
  it("does not open over the app: panels, buttons, canvases", () => {
    for (const html of ["<div>Run a query to see results here.</div>", "<button>Run</button>", "<canvas></canvas>"]) expect(rightClick(add(html)), html).toBe(false);
  });

  it("does not open where a handler stops the event, and the app's own menu still gets it", () => {
    const el = add("<div></div>");
    const own = vi.fn((e: Event) => e.stopPropagation());
    el.addEventListener("contextmenu", own);
    expect(rightClick(el)).toBe(false);
    expect(own).toHaveBeenCalledTimes(1);
  });

  it("stays in text fields, for Cut, Copy and Paste, and not on inputs without text", () => {
    for (const html of ["<input>", '<input type="password">', '<input type="number">', "<textarea></textarea>"]) expect(rightClick(add(html)), html).toBe(true);
    for (const html of ["<input disabled>", "<textarea disabled></textarea>", '<input readonly value="abc">']) expect(rightClick(add(html)), html).toBe(false);
    const readonly = add('<input readonly value="abc">') as HTMLInputElement;
    readonly.setSelectionRange(0, 2);
    expect(rightClick(readonly)).toBe(true);
    for (const type of ["checkbox", "radio", "button", "range", "file"]) expect(rightClick(add(`<input type="${type}">`)), type).toBe(false);
  });

  it("stays on selected text only, for Copy", () => {
    const root = add("<div><p>Invalid column name</p><p>other</p></div>");
    const message = root.querySelector("p")!;
    // jsdom lays nothing out: the selected text is 100 x 16 px at (10, 10).
    Range.prototype.getClientRects = () => [{ left: 10, top: 10, right: 110, bottom: 26 }] as unknown as DOMRectList;
    expect(rightClick(message, 50, 15)).toBe(false);
    window.getSelection()!.selectAllChildren(message);
    expect(rightClick(message, 50, 15)).toBe(true);
    // The same point over something else: a button that selected text scrolled under.
    expect(rightClick(root.lastElementChild!, 50, 15)).toBe(false);
    // Beside the text, in the same element and in the panel around it, the browser would offer Refresh.
    expect(rightClick(message, 300, 15)).toBe(false);
    expect(rightClick(root, 50, 200)).toBe(false);
    window.getSelection()!.collapseToStart();
    expect(rightClick(message, 50, 15)).toBe(false);
    expect(keepsBrowserMenu(null, 50, 15)).toBe(false);
  });
});

describe("the browser's reload and print keys", () => {
  it("never reach the browser, in a dialog's field too; the app still gets the key", () => {
    const field = add('<div role="dialog"><input></div>').querySelector("input")!;
    const app = vi.fn();
    field.addEventListener("keydown", app);
    const keys = [{ key: "F5", code: "F5" }, { key: "F5", code: "F5", ctrlKey: true }, { key: "F5", code: "F5", shiftKey: true }, { key: "r", code: "KeyR", ctrlKey: true },
      { key: "R", code: "KeyR", ctrlKey: true, shiftKey: true }, { key: "p", code: "KeyP", ctrlKey: true }];
    for (const k of keys) expect(press(field, k), JSON.stringify(k)).toBe(false);
    expect(app).toHaveBeenCalledTimes(keys.length);
  });

  it("leaves every other key alone", () => {
    const field = add("<input>");
    for (const k of [{ key: "r", code: "KeyR" }, { key: "p", code: "KeyP", altKey: true, ctrlKey: true }, { key: "F5", code: "F5", altKey: true }, { key: "v", code: "KeyV", ctrlKey: true }, { key: "F4", code: "F4" }])
      expect(press(field, k), JSON.stringify(k)).toBe(true);
  });

  it("goes by the letter, or by the key's place on a layout without Latin letters", () => {
    const at = (key: string, code: string, over = {}) => ({ key, code, ctrlKey: true, metaKey: false, altKey: false, ...over });
    expect(isPageKey(at("r", "KeyO"), false)).toBe(true); // Dvorak
    expect(isPageKey(at("o", "KeyR"), false)).toBe(false);
    expect(isPageKey(at("к", "KeyR"), false)).toBe(true); // Russian
    // On a Mac Cmd is the browser's; Ctrl+P moves the caret in a field.
    expect(isPageKey(at("p", "KeyP"), true)).toBe(false);
    expect(isPageKey(at("r", "KeyR", { ctrlKey: false, metaKey: true }), true)).toBe(true);
  });

  it("stops with its uninstaller", () => {
    off();
    const el = add("<div></div>");
    expect(rightClick(el)).toBe(true);
    expect(press(el, { key: "F5", code: "F5" })).toBe(true);
  });
});
