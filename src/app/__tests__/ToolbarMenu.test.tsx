// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useRef, useState } from "react";
import "./domPolyfills";
import { DropMenu, type MenuEntry } from "../ToolbarMenu";

afterEach(cleanup);

function Harness({ items }: { items: MenuEntry[] }) {
  const [open, setOpen] = useState(true);
  const anchor = useRef<HTMLButtonElement>(null);
  return (
    <>
      <button ref={anchor} onClick={() => setOpen((o) => !o)}>
        caret
      </button>
      <button>elsewhere</button>
      {open && <DropMenu anchor={anchor} label="Run" items={items} onClose={() => setOpen(false)} />}
    </>
  );
}

const make = () => {
  const run = { a: vi.fn(), b: vi.fn(), c: vi.fn() };
  const hl = vi.fn();
  const items: MenuEntry[] = [
    { label: "Run selection or whole script", hint: "F5", run: run.a, onHighlight: hl },
    { label: "Explain analyze…", detail: "runs, asks first", run: run.b },
    "sep",
    { label: "Include actual plan on every run", checked: false, unavailable: "SQL Server only", run: run.c },
  ];
  return { run, hl, items };
};

describe("toolbar drop-down menu", () => {
  it("a press on its trigger does not dismiss it (the trigger toggles it); a press elsewhere does", () => {
    render(<Harness items={make().items} />);
    fireEvent.pointerDown(screen.getByText("caret"));
    expect(screen.getByRole("menu", { name: "Run" })).toBeInTheDocument();
    fireEvent.pointerDown(screen.getByText("elsewhere"));
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("opens with focus on the first item; ↑/↓/Home/End move and wrap; the separator is skipped", () => {
    render(<Harness items={make().items} />);
    expect(screen.getByRole("menu", { name: "Run" })).toBeInTheDocument();
    const items = [...screen.getByRole("menu").querySelectorAll<HTMLElement>('[role^="menuitem"]')];
    expect(document.activeElement).toBe(items[0]);
    fireEvent.keyDown(items[0], { key: "ArrowDown" });
    expect(document.activeElement).toBe(items[1]);
    fireEvent.keyDown(items[1], { key: "ArrowDown" });
    expect(document.activeElement).toBe(items[2]);
    fireEvent.keyDown(items[2], { key: "ArrowDown" });
    expect(document.activeElement).toBe(items[0]);
    fireEvent.keyDown(items[0], { key: "ArrowUp" });
    expect(document.activeElement).toBe(items[2]);
    fireEvent.keyDown(items[2], { key: "Home" });
    expect(document.activeElement).toBe(items[0]);
    fireEvent.keyDown(items[0], { key: "End" });
    expect(document.activeElement).toBe(items[2]);
  });

  it("shows detail and shortcut, and names each item cleanly; a checkable item is a menuitemcheckbox", () => {
    render(<Harness items={make().items} />);
    expect(screen.getByText("F5")).toBeInTheDocument();
    expect(screen.getByText(/runs, asks first/)).toBeInTheDocument();
    expect(screen.getByRole("menuitem", { name: "Run selection or whole script" })).toHaveAttribute("aria-keyshortcuts", "F5");
    expect(screen.getByRole("menuitem", { name: "Explain analyze…, runs, asks first" })).toBeInTheDocument();
    expect(screen.getByRole("menuitemcheckbox", { name: "Include actual plan on every run, SQL Server only" })).toHaveAttribute("aria-checked", "false");
  });

  it("clicking an item closes the menu, restores focus to the trigger when the action does not move focus, and runs it", async () => {
    const { run, items } = make();
    render(<Harness items={items} />);
    await userEvent.setup().click(screen.getByRole("menuitem", { name: /Explain analyze/ }));
    expect(run.b).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("menu")).toBeNull();
    expect(document.activeElement).toBe(screen.getByText("caret"));
  });

  it("activating a menuitemcheckbox restores focus to the trigger instead of dropping it to body", async () => {
    const toggle = vi.fn();
    render(<Harness items={[{ label: "Advance cursor", checked: false, run: toggle }]} />);
    const cb = screen.getByRole("menuitemcheckbox", { name: "Advance cursor" });
    expect(document.activeElement).toBe(cb);
    await userEvent.setup().click(cb);
    expect(toggle).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("menu")).toBeNull();
    expect(document.activeElement).toBe(screen.getByText("caret"));
  });

  it("an unavailable item stays focusable, says why and does nothing", async () => {
    const { run, items } = make();
    render(<Harness items={items} />);
    const off = screen.getByRole("menuitemcheckbox");
    expect(off).toHaveAttribute("aria-disabled", "true");
    expect(off).toHaveTextContent("SQL Server only");
    await userEvent.setup().click(off);
    expect(run.c).not.toHaveBeenCalled();
    expect(screen.getByRole("menu")).toBeInTheDocument();
  });

  it("Escape closes and gives focus back to the trigger; Tab closes", () => {
    const { unmount } = render(<Harness items={make().items} />);
    fireEvent.keyDown(screen.getAllByRole("menuitem")[0], { key: "Escape" });
    expect(screen.queryByRole("menu")).toBeNull();
    expect(document.activeElement).toBe(screen.getByText("caret"));
    unmount();
    render(<Harness items={make().items} />);
    fireEvent.keyDown(screen.getAllByRole("menuitem")[0], { key: "Tab" });
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("a press outside closes it", () => {
    render(<Harness items={make().items} />);
    fireEvent.pointerDown(screen.getByText("elsewhere"));
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("highlight follows pointer and focus, and is released when the menu goes", () => {
    const { hl, items } = make();
    render(<Harness items={items} />);
    expect(hl).toHaveBeenLastCalledWith(true); // focused on open
    const first = screen.getAllByRole("menuitem")[0];
    fireEvent.pointerLeave(first);
    expect(hl).toHaveBeenLastCalledWith(false);
    fireEvent.pointerEnter(first);
    expect(hl).toHaveBeenLastCalledWith(true);
    fireEvent.keyDown(first, { key: "Escape" });
    expect(hl).toHaveBeenLastCalledWith(false);
  });
});

function ContextHarness({ items, at = { x: 40, y: 50 } }: { items: MenuEntry[]; at?: { x: number; y: number } }) {
  const [open, setOpen] = useState(true);
  const anchor = useRef<HTMLButtonElement>(null);
  return (
    <>
      <button ref={anchor}>row</button>
      {open && <DropMenu anchor={anchor} at={at} label="Actions for dbo.Orders" header={<span>DEV · Bench › SalesDB · dbo.Orders</span>} items={items} onClose={() => setOpen(false)} />}
    </>
  );
}

describe("context menu (at a point, with a header and a submenu)", () => {
  const make = () => {
    const run = { select: vi.fn(), create: vi.fn(), drop: vi.fn() };
    const items: MenuEntry[] = [
      { label: "Select top 1000", hint: "Double-click", bold: true, run: run.select },
      "sep",
      { label: "Script as", detail: "new tab, nothing runs", run: () => {}, sub: [{ label: "CREATE", run: run.create }, "sep", { label: "DROP", run: run.drop }] },
    ];
    return { run, items };
  };

  it("opens at the point, names its target in a header that is not an item, and bolds the default action", () => {
    render(<ContextHarness items={make().items} />);
    const menu = screen.getByRole("menu", { name: "Actions for dbo.Orders" });
    expect(menu.style.left).toBe("40px");
    expect(menu.style.top).toBe("50px");
    expect(screen.getByText("DEV · Bench › SalesDB · dbo.Orders").closest('[role^="menuitem"]')).toBeNull();
    expect(screen.getByRole("menuitem", { name: "Select top 1000" }).className).toMatch(/font-semibold/);
    expect(document.activeElement).toBe(screen.getByRole("menuitem", { name: "Select top 1000" }));
  });

  it("a press inside its anchor (the tree or tab it was opened on) but outside the menu closes it", () => {
    render(<ContextHarness items={make().items} />);
    expect(screen.getByRole("menu", { name: "Actions for dbo.Orders" })).toBeInTheDocument();
    fireEvent.pointerDown(screen.getByText("row"));
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("a press inside the menu keeps it open", () => {
    render(<ContextHarness items={make().items} />);
    fireEvent.pointerDown(screen.getByRole("menuitem", { name: "Select top 1000" }));
    expect(screen.getByRole("menu", { name: "Actions for dbo.Orders" })).toBeInTheDocument();
  });

  it("a dropdown opens above a trigger low in the window when it does not fit below, capped to the room there", () => {
    const rect = vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      return { top: window.innerHeight - 40, bottom: window.innerHeight - 18, left: 100, right: 160, width: 60, height: 22, x: 100, y: window.innerHeight - 40, toJSON: () => ({}) } as DOMRect;
    });
    const tall = vi.spyOn(HTMLElement.prototype, "offsetHeight", "get").mockReturnValue(370);
    try {
      render(<Harness items={make().items} />);
      const menu = screen.getByRole("menu");
      // Held by its bottom edge 4 px above the trigger, so items added while it is open grow it upward.
      expect(menu.style.top).toBe("");
      expect(parseFloat(menu.style.bottom)).toBe(40 + 4);
      expect(parseFloat(menu.style.maxHeight)).toBe(window.innerHeight - 48);
      cleanup();
      // Room below: it opens below as before.
      rect.mockImplementation(() => ({ top: 20, bottom: 42, left: 100, right: 160, width: 60, height: 22, x: 100, y: 20, toJSON: () => ({}) }) as DOMRect);
      render(<Harness items={make().items} />);
      expect(parseFloat(screen.getByRole("menu").style.top)).toBe(46);
    } finally {
      rect.mockRestore();
      tall.mockRestore();
    }
  });

  // OPEN-ITEMS 2026-12-22 (1) and (2).
  it("in a window too short for either side it lies whole inside the window; above its trigger it opens upward", () => {
    const at = (top: number) => ({ top, bottom: top + 22, left: 100, right: 160, width: 60, height: 22, x: 100, y: top, toJSON: () => ({}) }) as DOMRect;
    const full = window.innerHeight;
    const rect = vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(() => at(60));
    const height = vi.spyOn(HTMLElement.prototype, "offsetHeight", "get").mockReturnValue(120);
    try {
      window.innerHeight = 150; // 52 px above, 60 px below
      render(<Harness items={make().items} />);
      let menu = screen.getByRole("menu");
      expect(menu.style).toMatchObject({ top: `${150 - 120 - 4}px`, bottom: "", maxHeight: "142px" });
      expect(menu).not.toHaveAttribute("data-up");
      cleanup();
      height.mockReturnValue(400); // taller than the window: from edge to edge, and it scrolls
      render(<Harness items={make().items} />);
      expect(screen.getByRole("menu").style).toMatchObject({ top: "4px", maxHeight: "142px" });
      cleanup();
      height.mockReturnValue(50); // small enough for the room below: its own place, never less than its height
      render(<Harness items={make().items} />);
      expect(screen.getByRole("menu").style).toMatchObject({ top: "86px", maxHeight: "60px" });
      cleanup();
      window.innerHeight = 480;
      height.mockReturnValue(300);
      rect.mockImplementation(() => at(400));
      render(<Harness items={make().items} />);
      menu = screen.getByRole("menu");
      expect(menu.style).toMatchObject({ top: "", bottom: "84px", maxHeight: "392px" });
      expect(menu).toHaveAttribute("data-up");
    } finally {
      window.innerHeight = full;
      rect.mockRestore();
      height.mockRestore();
    }
  });

  it("an open submenu follows its item while the menu scrolls, and closes when the item is scrolled away", async () => {
    let itemTop = 200;
    const rect = vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      const [top, h] = this.getAttribute("role") === "menu" ? [50, 200] : [itemTop, 28];
      return { top, bottom: top + h, left: 40, right: 300, width: 260, height: h, x: 40, y: top, toJSON: () => ({}) } as DOMRect;
    });
    try {
      render(<ContextHarness items={make().items} />);
      const parent = screen.getByRole("menuitem", { name: /Script as/ });
      fireEvent.keyDown(parent, { key: "Enter" });
      parent.focus();
      fireEvent.keyDown(parent, { key: "ArrowRight" });
      await new Promise((r) => requestAnimationFrame(() => r(null)));
      const subMenu = screen.getByRole("menu", { name: "Script as" });
      expect(subMenu.style.top).toBe("196px");
      expect(subMenu.contains(document.activeElement)).toBe(true);
      itemTop = 120;
      fireEvent.scroll(screen.getByRole("menu", { name: "Actions for dbo.Orders" }));
      expect(screen.getByRole("menu", { name: "Script as" }).style.top).toBe("116px");
      itemTop = 10;
      fireEvent.scroll(screen.getByRole("menu", { name: "Actions for dbo.Orders" }));
      expect(screen.queryByRole("menu", { name: "Script as" })).toBeNull();
      expect(document.activeElement).toBe(parent); // the keys go on from there
      expect(screen.getByRole("menu", { name: "Actions for dbo.Orders" })).toBeInTheDocument();
    } finally {
      rect.mockRestore();
    }
  });

  it("is kept inside the window", () => {
    render(<ContextHarness items={make().items} at={{ x: 5000, y: 5000 }} />);
    const menu = screen.getByRole("menu");
    expect(parseFloat(menu.style.left)).toBeLessThanOrEqual(window.innerWidth);
    expect(parseFloat(menu.style.top)).toBeLessThanOrEqual(window.innerHeight);
  });

  it("→ opens the submenu on its first item, ← and Esc close only the submenu, a sub item runs and closes everything", async () => {
    const { run, items } = make();
    render(<ContextHarness items={items} />);
    const scriptAs = screen.getByRole("menuitem", { name: "Script as, new tab, nothing runs" });
    expect(scriptAs).toHaveAttribute("aria-haspopup", "menu");
    scriptAs.focus();
    fireEvent.keyDown(scriptAs, { key: "ArrowRight" });
    expect(scriptAs).toHaveAttribute("aria-expanded", "true");
    const subMenu = screen.getByRole("menu", { name: "Script as" });
    await new Promise((r) => requestAnimationFrame(() => r(null)));
    expect(document.activeElement).toBe(within(subMenu).getByRole("menuitem", { name: "CREATE" }));
    fireEvent.keyDown(document.activeElement!, { key: "ArrowDown" });
    expect(document.activeElement).toBe(within(subMenu).getByRole("menuitem", { name: "DROP" }));
    fireEvent.keyDown(document.activeElement!, { key: "ArrowLeft" });
    expect(screen.queryByRole("menu", { name: "Script as" })).toBeNull();
    expect(document.activeElement).toBe(scriptAs);
    // Esc inside the submenu closes it alone; Esc again closes the menu.
    fireEvent.keyDown(scriptAs, { key: "Enter" });
    await new Promise((r) => requestAnimationFrame(() => r(null)));
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(screen.queryByRole("menu", { name: "Script as" })).toBeNull();
    expect(screen.getByRole("menu", { name: "Actions for dbo.Orders" })).toBeInTheDocument();
    fireEvent.keyDown(scriptAs, { key: "Escape" });
    expect(screen.queryByRole("menu")).toBeNull();
    expect(run.create).not.toHaveBeenCalled();
  });

  it("hovering the parent opens the submenu, hovering another item closes it; clicking a sub item runs it", async () => {
    const { run, items } = make();
    render(<ContextHarness items={items} />);
    fireEvent.pointerEnter(screen.getByRole("menuitem", { name: /Script as/ }));
    expect(screen.getByRole("menu", { name: "Script as" })).toBeInTheDocument();
    fireEvent.pointerEnter(screen.getByRole("menuitem", { name: "Select top 1000" }));
    expect(screen.queryByRole("menu", { name: "Script as" })).toBeNull();
    await userEvent.setup().click(screen.getByRole("menuitem", { name: /Script as/ }));
    await userEvent.setup().click(within(screen.getByRole("menu", { name: "Script as" })).getByRole("menuitem", { name: "DROP" }));
    expect(run.drop).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("menu")).toBeNull();
  });
});

describe("context menu re-rendered while open", () => {
  it("a caller passing a new {x, y} object with the same point does not move focus back to the first item", () => {
    const items: MenuEntry[] = [{ label: "One", run: vi.fn() }, { label: "Two", run: vi.fn() }];
    function Rerender() {
      const anchor = useRef<HTMLButtonElement>(null);
      const [, setN] = useState(0);
      return (
        <>
          <button ref={anchor} onClick={() => setN((n) => n + 1)}>
            rerender
          </button>
          <DropMenu anchor={anchor} at={{ x: 10, y: 10 }} label="Ctx" items={items} onClose={() => {}} />
        </>
      );
    }
    render(<Rerender />);
    const [one, two] = screen.getAllByRole("menuitem");
    expect(document.activeElement).toBe(one);
    fireEvent.keyDown(one, { key: "ArrowDown" });
    expect(document.activeElement).toBe(two);
    fireEvent.click(screen.getByText("rerender"));
    expect(document.activeElement).toBe(two);
  });
});
