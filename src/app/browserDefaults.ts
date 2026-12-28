// The webview is a browser, and its own menu and keys act on the page, not on Querithm: Refresh (also F5 and Ctrl+R while
// a dialog is open, when the app's shortcuts rest) reloads the window, and the results and staged edits go with it.
// Installed before the first render, so the start and error screens are covered too.
import { isMac } from "./shortcuts";

type Listen = Pick<Window, "addEventListener" | "removeEventListener">;

/** Inputs that hold no text: the browser's menu has nothing to cut, copy or paste there. */
const NO_TEXT = new Set(["button", "checkbox", "color", "file", "image", "radio", "range", "reset", "submit"]);

/** Whether (x, y) lies on text of `el` itself that is selected. Its text only: a selected block's own box is as wide as its panel. */
function onSelectedText(el: Element, x: number, y: number, selection: Selection | null): boolean {
  if (!selection || selection.isCollapsed || !selection.rangeCount) return false;
  const all = selection.getRangeAt(0);
  for (const node of el.childNodes) {
    if (!(node instanceof Text) || !all.intersectsNode(node)) continue;
    const part = document.createRange();
    part.setStart(node, node === all.startContainer ? all.startOffset : 0);
    part.setEnd(node, node === all.endContainer ? all.endOffset : node.length);
    if ([...part.getClientRects()].some((r) => x >= r.left && x <= r.right && y >= r.top && y <= r.bottom)) return true;
  }
  return false;
}

/**
 * Where the browser's menu stays, for Cut, Copy and Paste: a text field that can be edited or has text selected, and the
 * point of selected text. Anywhere else, also in a disabled field, the browser would offer its page menu with Refresh.
 */
export function keepsBrowserMenu(target: EventTarget | null, x: number, y: number, selection: Selection | null = window.getSelection()): boolean {
  if (!(target instanceof Element)) return false;
  const field = target.closest<HTMLInputElement | HTMLTextAreaElement>("input, textarea");
  if (!field) return onSelectedText(target, x, y, selection);
  if (field.disabled || NO_TEXT.has(field.type)) return false;
  return !field.readOnly || (field.selectionStart ?? 0) !== (field.selectionEnd ?? 0);
}

/** F5 and Ctrl+R (reload) or Ctrl+P (print), with or without Shift; Cmd on a Mac, where Ctrl+P moves the caret in a field. */
export function isPageKey(e: Pick<KeyboardEvent, "key" | "code" | "ctrlKey" | "metaKey" | "altKey">, mac = isMac): boolean {
  if (e.altKey) return false;
  if (e.key === "F5") return true;
  if (!(mac ? e.metaKey : e.ctrlKey)) return false;
  // By the letter; a layout without Latin letters (Bangla, Russian) goes by the key's place, as the browser does.
  const letter = /^[a-z]$/i.test(e.key) ? e.key.toLowerCase() : e.code.replace(/^Key/, "").toLowerCase();
  return letter === "r" || letter === "p";
}

/**
 * Turns off the browser's context menu and its reload and print keys. Only the browser's part is cancelled: the events go
 * on, so the app's menus and shortcuts work as before. In the capture phase: a handler that stops an event cannot let
 * the browser's action through.
 */
export function installBrowserDefaultsGuard(win: Listen = window): () => void {
  const menu = (e: Event) => {
    const { clientX, clientY } = e as MouseEvent;
    if (!keepsBrowserMenu(e.target, clientX, clientY)) e.preventDefault();
  };
  const key = (e: Event) => {
    if (isPageKey(e as KeyboardEvent)) e.preventDefault();
  };
  win.addEventListener("contextmenu", menu, true);
  win.addEventListener("keydown", key, true);
  return () => {
    win.removeEventListener("contextmenu", menu, true);
    win.removeEventListener("keydown", key, true);
  };
}
