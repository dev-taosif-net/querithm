// Monaco's fixed overflow widgets (suggest list, hover, parameter hints) are placed in viewport coordinates, but
// Dockview's `contain: layout` makes the panel their containing block, so they landed offset by the explorer width
// and tab strip. Hosting them under <body> keeps them at the cursor; z-index 30 sits above the dock, below modals (z-40).

/** A body-level container for one editor's overflow widgets; `.monaco-editor` scopes the theme variables and widget CSS. */
export function createOverflowHost(doc: Pick<Document, "createElement" | "body">): HTMLDivElement {
  const el = doc.createElement("div");
  el.className = "monaco-editor querithm-overflow-widgets";
  Object.assign(el.style, { position: "absolute", top: "0", left: "0", width: "0", height: "0", zIndex: "30" });
  doc.body.appendChild(el);
  return el;
}

/**
 * Monaco (0.52.2) builds a new view on every setModel, and disposing the old view removes that view's overflowing
 * content-widget node from this host but not its overflowing overlay-widget node: every tab switch left one empty div
 * under <body> for good (stress 2026-12-01: 18 elements per 10 tabs opened and closed, cycle after cycle). The live
 * view's node is the last one appended; empty ones before it belong to views that are gone. Returns how many went.
 */
export function pruneOverflowHost(el: Pick<HTMLElement, "children">): number {
  const overlays = [...el.children].filter((c) => c.classList.contains("overflowingOverlayWidgets"));
  overlays.pop();
  let removed = 0;
  for (const c of overlays)
    if (!c.childElementCount) {
      c.remove();
      removed++;
    }
  return removed;
}
