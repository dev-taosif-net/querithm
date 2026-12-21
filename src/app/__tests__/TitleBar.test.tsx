// @vitest-environment jsdom
// Row 1 of the two-row top bar (plan S3): its items and order, its drag areas (never on a button), and the one-row layout
// under `none`, where row 1's items stay at the right end of the one top bar.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import "./domPolyfills";

const h = vi.hoisted(() => ({
  a: { cancelQuery: vi.fn(), isRunStarting: vi.fn(() => false), newQueryTab: vi.fn(), runQuery: vi.fn(), showPlan: vi.fn(), txAction: vi.fn() },
}));
vi.mock("../actions", () => h.a);
vi.mock("../commands", () => {
  const keys: Record<string, string[]> = { "palette.objects": ["Ctrl+T"], "view.history": ["Ctrl+H"], "view.settings": ["Ctrl+,"], "nav.back": ["Alt+Left"], "nav.forward": ["Alt+Right"], "query.run": ["F5"] };
  return {
    displayKeys: (k: string) => k,
    commands: Object.entries(keys).map(([id, k]) => ({ id, keys: k, run: vi.fn() })),
    keysFor: (c: { keys?: string[] }) => c.keys ?? [],
  };
});
vi.mock("../navigation", async () => {
  const { create } = await import("zustand");
  return { goBack: vi.fn(), goForward: vi.fn(), useNav: create(() => ({ canBack: true, canForward: false })) };
});
vi.mock("../../editor/runScope", () => ({ showRunScope: vi.fn(), showCommentScope: vi.fn(), clearRunScope: vi.fn() }));

import { TitleBar, TopBars } from "../TitleBar";
import { useTabs } from "../../store/tabs";
import { useUi } from "../../store/ui";
import { useUpdates } from "../../store/updates";

beforeEach(() => {
  useUpdates.setState({ phase: "idle", info: null } as never);
  useUi.setState({ palette: null, dialogs: [] });
  useTabs.setState({ tabs: {}, order: [], activeId: undefined, mru: [], lastBinding: undefined } as never);
});
afterEach(cleanup);

const names = (root: HTMLElement) => within(root).getAllByRole("button").map((b) => b.getAttribute("aria-label"));

describe("TitleBar", () => {
  it("is the Application toolbar: logo, Back / Forward, the search, History, Settings", () => {
    render(<TitleBar chrome="custom" />);
    const bar = screen.getByRole("toolbar", { name: "Application" });
    expect(names(bar)).toEqual(["Go back", "Go forward", "Go to table, proc, or command", "Query history", "Settings"]);
    expect(bar.closest("[data-focus-region]")?.getAttribute("data-focus-region")).toBe("titlebar");
    expect(bar.textContent).toContain("Querithm");
    // One Tab stop (the roving toolbar).
    expect(within(bar).getAllByRole("button").filter((b) => b.tabIndex === 0)).toHaveLength(1);
  });

  it("centres the search on the window: a 1fr auto 1fr grid, Back / Forward at the right end of the left column", () => {
    render(<TitleBar chrome="custom" />);
    const bar = screen.getByRole("toolbar", { name: "Application" });
    expect(bar.className).toContain("grid-cols-[minmax(0,1fr)_auto_minmax(0,1fr)]");
    const [left, middle, right] = [...bar.children] as HTMLElement[];
    expect(names(left)).toEqual(["Go back", "Go forward"]);
    expect(left.lastElementChild).toContainElement(screen.getByRole("button", { name: "Go back" }));
    expect(names(middle)).toEqual(["Go to table, proc, or command"]);
    expect(names(right)).toEqual(["Query history", "Settings"]);
  });

  it("the search narrows 480 → 400 → 300 px, then icon + key", () => {
    render(<TitleBar chrome="custom" />);
    const search = screen.getByRole("button", { name: "Go to table, proc, or command" });
    expect(search.className).toContain("min-[1440px]:w-[480px]");
    expect(search.className).toContain("min-[1280px]:w-[400px]");
    expect(search.className).toContain("w-[300px]");
    expect(search.className).toContain("max-[1100px]:w-auto");
    expect(search.querySelector("kbd")?.className).not.toContain("hidden");
  });

  it("its empty space moves the window: at least 30 px each side of the search, and no button carries the drag mark", () => {
    useUpdates.setState({ phase: "available", info: { version: "9.9.9" } } as never);
    const { container } = render(<TitleBar chrome="custom" />);
    const drags = [...container.querySelectorAll("[data-tauri-drag-region]")];
    expect(drags.length).toBeGreaterThan(0);
    for (const el of drags) expect(el.closest("button"), el.outerHTML.slice(0, 80)).toBeNull();
    expect(screen.getByRole("button", { name: "Update to Querithm 9.9.9" })).toBeTruthy();
    for (const b of container.querySelectorAll("button")) expect(b.querySelector("[data-tauri-drag-region]")).toBeNull();
    for (const side of ["left", "right"]) {
      const spacer = container.querySelector(`[data-q-drag="${side}"]`)!;
      expect(spacer.hasAttribute("data-tauri-drag-region")).toBe(true);
      expect(spacer.className).toContain("min-w-[30px]");
      expect(spacer.className).toContain("flex-1");
    }
  });
});

describe("TopBars", () => {
  it("none: the one-row layout, row 1's items at the right end of the top bar", () => {
    render(<TopBars chrome="none" />);
    expect(screen.queryByRole("toolbar", { name: "Application" })).toBeNull();
    expect(names(screen.getByRole("toolbar", { name: "App" }))).toEqual(["Go to table, proc, or command", "Query history", "Settings"]);
    expect(names(screen.getByRole("toolbar", { name: "Query" }))).toContain("Go back");
    expect(document.querySelector("[data-tauri-drag-region]")).toBeNull();
    expect(document.querySelector('[data-focus-region="titlebar"]')).toBeNull();
  });

  for (const chrome of ["custom", "mac"] as const) {
    it(`${chrome}: row 1 above row 2; row 2 keeps the query's tools only`, () => {
      render(<TopBars chrome={chrome} />);
      const regions = [...document.querySelectorAll("[data-focus-region]")].map((r) => r.getAttribute("data-focus-region"));
      expect(regions).toEqual(["titlebar", "toolbar"]);
      expect(screen.queryByRole("toolbar", { name: "App" })).toBeNull();
      const row2 = names(screen.getByRole("toolbar", { name: "Query" }));
      expect(row2).not.toContain("Go back");
      expect(row2).not.toContain("Settings");
      expect(screen.getAllByRole("button", { name: "Settings" })).toHaveLength(1);
      expect(document.querySelector("[data-window-chrome]")?.getAttribute("data-window-chrome")).toBe(chrome);
    });
  }
});
