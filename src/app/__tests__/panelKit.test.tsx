// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import "./domPolyfills";
import { Chips, PanelRow, PanelWidthContext, Seg, useWidthBucket, widthBucket, type ChipModel, type PanelWidth } from "../panelKit";
import { useRef, useState } from "react";
import { stubLedgerLayout } from "./ledgerLayout";

afterEach(cleanup);

const chips: ChipModel[] = [
  { key: "s0", n: "1", icon: "results", text: "1,234 rows", delta: "+4", aria: "Result set 1, 1,234 rows" },
  { key: "s1", n: "2", icon: "results", text: "18 rows", aria: "Result set 2, 18 rows" },
  { key: "e0", n: "!", icon: "errorCircle", text: "Error · line 12", error: true, aria: "Error 1, line 12: Invalid object name" },
];
const at = (width: PanelWidth, ui: React.ReactNode) => render(<PanelWidthContext.Provider value={width}>{ui}</PanelWidthContext.Provider>);

describe("widthBucket / useWidthBucket", () => {
  it("wide from 1100 px, mid from 760 px, narrow below", () => {
    expect([1600, 1100, 1099, 760, 759, 650].map(widthBucket)).toEqual(["wide", "wide", "mid", "mid", "narrow", "narrow"]);
  });

  it("re-renders only when the bucket changes", () => {
    let cb: ((e: { contentRect: { width: number } }[]) => void) | undefined;
    const RO = vi.fn(function (this: unknown, f: typeof cb) { cb = f; return { observe() {}, disconnect() {} }; });
    vi.stubGlobal("ResizeObserver", RO);
    let renders = 0;
    function Probe() {
      const ref = useRef<HTMLDivElement>(null);
      const b = useWidthBucket(ref);
      renders++;
      return <div ref={ref}>{b}</div>;
    }
    render(<Probe />);
    expect(screen.getByText("wide")).toBeTruthy();
    const before = renders;
    act(() => cb!([{ contentRect: { width: 1400 } }]));
    act(() => cb!([{ contentRect: { width: 1300 } }]));
    expect(renders).toBe(before);
    act(() => cb!([{ contentRect: { width: 900 } }]));
    expect(screen.getByText("mid")).toBeTruthy();
    vi.unstubAllGlobals();
  });
});

describe("PanelRow", () => {
  it("one row when wide, two below 1100 px (ledger, then tools); never a wrapping row", () => {
    const { container, unmount } = at("wide", <PanelRow label="Tools" ledger={<span>L</span>} tools={<span>T</span>} />);
    expect(container.querySelectorAll("[data-q-panel-row]")).toHaveLength(1);
    unmount();
    const mid = at("mid", <PanelRow label="Tools" ledger={<span>L</span>} tools={<span>T</span>} />);
    const rows = [...mid.container.querySelectorAll("[data-q-panel-row]")];
    expect(rows.map((r) => r.getAttribute("data-q-panel-row"))).toEqual(["ledger", "tools"]);
    for (const r of rows) expect(r.className).not.toMatch(/flex-wrap/);
    expect(rows[1].getAttribute("role")).toBe("toolbar");
    expect(rows[1].getAttribute("aria-label")).toBe("Tools");
  });

  it("on one row the tools never shrink: many chips give way instead (500 result sets pushed Export off the row)", () => {
    const { container, unmount } = at("wide", <PanelRow label="Tools" ledger={<span>L</span>} tools={<span>T</span>} />);
    const tools = container.querySelector("[role=toolbar]")!;
    expect(tools.className).toMatch(/\bshrink-0\b/);
    expect(tools.className).not.toMatch(/\bmin-w-0\b/);
    unmount();
    // Edit mode fills the row with its tools, which then may shrink (their own overflow rules apply).
    const fill = at("wide", <PanelRow label="Tools" ledger={<span>L</span>} tools={<span>T</span>} fill />);
    expect(fill.container.querySelector("[role=toolbar]")!.className).toMatch(/\bflex-1\b.*\bmin-w-0\b/);
  });
});

describe("Chips (the ledger)", () => {
  it("a tablist with one Tab stop; ←/→/Home/End move and select; the change since the last run is text", () => {
    const onSelect = vi.fn();
    at("wide", <Chips label="Result sets and errors" chips={chips} selected="s0" onSelect={onSelect} />);
    const tabs = within(screen.getByRole("tablist", { name: "Result sets and errors" })).getAllByRole("tab");
    expect(tabs.map((t) => t.getAttribute("tabindex"))).toEqual(["0", "-1", "-1"]);
    expect(tabs[0].textContent).toContain("+4");
    fireEvent.keyDown(tabs[0], { key: "ArrowRight" });
    fireEvent.keyDown(tabs[0], { key: "End" });
    fireEvent.keyDown(tabs[0], { key: "ArrowLeft" }); // stays at the first
    expect(onSelect.mock.calls.map((c) => c[0])).toEqual(["s1", "e0", "s0"]);
  });

  it("Ctrl+click passes the modifier (compare); the chip menu opens from Shift+F10 or the context-menu key", () => {
    const onSelect = vi.fn();
    const run = vi.fn();
    at("wide", <Chips label="L" chips={chips} selected="s0" onSelect={onSelect} menuFor={(k) => [{ label: `Act on ${k}`, run }]} />);
    fireEvent.click(screen.getByRole("tab", { name: "Result set 2, 18 rows" }), { ctrlKey: true });
    expect(onSelect).toHaveBeenCalledWith("s1", { ctrl: true });
    fireEvent.keyDown(screen.getByRole("tab", { name: "Result set 2, 18 rows" }), { key: "F10", shiftKey: true });
    fireEvent.click(screen.getByRole("menuitem", { name: "Act on s1" }));
    expect(run).toHaveBeenCalled();
  });

  it("locked (staged edits): one chip that says why and does nothing", () => {
    const onSelect = vi.fn();
    const { container } = at("wide", <Chips label="L" chips={chips} selected="s1" onSelect={onSelect} locked="Apply or discard the staged changes" />);
    const locked = container.querySelector("[data-q-ledger-locked]") as HTMLElement;
    expect(locked.textContent).toBe("18 rows");
    expect(locked.title).toBe("Apply or discard the staged changes");
    expect(screen.queryByRole("tab")).toBeNull();
  });

  it("narrow: folds into one chip that opens the list, with the first error pinned beside it", () => {
    const onSelect = vi.fn();
    at("narrow", <Chips label="Result sets and errors" chips={chips} selected="s0" onSelect={onSelect} />);
    const fold = screen.getByRole("button", { name: "Result sets and errors: Result set 1, 1,234 rows. 3 in all" });
    expect(fold.textContent).toContain("1 of 3 · 1,234 rows");
    fireEvent.click(screen.getByRole("button", { name: /Error 1, line 12/ }));
    expect(onSelect).toHaveBeenCalledWith("e0", { ctrl: false });
    fireEvent.click(fold);
    fireEvent.click(screen.getByRole("menuitemcheckbox", { name: /2 · 18 rows/ }));
    expect(onSelect).toHaveBeenLastCalledWith("s1", { ctrl: false });
  });

  it("nothing to show, nothing drawn", () => {
    const { container } = at("wide", <Chips label="L" chips={[]} onSelect={() => {}} />);
    expect(container.innerHTML).toBe("");
  });
});

/** n result set chips s0…s(n-1), with error chips at the given indices. */
const many = (n: number, errorsAt: number[] = []): ChipModel[] =>
  Array.from({ length: n }, (_, i) =>
    errorsAt.includes(i)
      ? { key: `e${i}`, n: "!", icon: "errorCircle", text: `Error · line ${i + 1}`, error: true, aria: `Error at line ${i + 1}` }
      : { key: `s${i}`, n: String(i + 1), icon: "results", text: `${i + 1} rows`, aria: `Result set ${i + 1}` },
  );

/** The ledger as a panel holds it: the selection lives outside and comes back as `selected`. */
function Ledger({ items, start, width = "wide", onSelect, compared }: { items: ChipModel[]; start?: string; width?: PanelWidth; onSelect?: (k: string) => void; compared?: string }) {
  const [sel, setSel] = useState(start);
  return (
    <PanelWidthContext.Provider value={width}>
      <Chips label="Result sets and errors" chips={items} selected={sel} compared={compared} onSelect={(k) => { setSel(k); onSelect?.(k); }} />
    </PanelWidthContext.Provider>
  );
}

// Chips 100 px wide, 4 px apart, in a 300 px strip: chip i spans [104 i, 104 i + 100]; ten chips end at 1,036 px, so the
// strip scrolls up to 736 px. A revealed chip keeps 24 px of the next one in view when there is one.
describe("Chips: the scrolling strip (chips overflow S1)", () => {
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout()));
  afterEach(() => lay.restore());

  it("the tablist sits in a strip that scrolls; End reveals the last of 10 chips, and focus never scrolls the row itself", () => {
    const focus = vi.spyOn(HTMLElement.prototype, "focus");
    render(<Ledger items={many(10)} start="s0" />);
    const tabs = within(screen.getByRole("tablist", { name: "Result sets and errors" })).getAllByRole("tab");
    expect(tabs).toHaveLength(10);
    expect(lay.scroller().contains(tabs[0])).toBe(true);
    expect(lay.inView()).toEqual(["s0", "s1"]);
    fireEvent.keyDown(tabs[0], { key: "End" });
    expect(tabs[9].getAttribute("aria-selected")).toBe("true");
    expect(lay.scroller().scrollLeft).toBe(736);
    expect(lay.inView()).toContain("s9");
    expect(focus).toHaveBeenCalledWith({ preventScroll: true });
    expect(focus.mock.calls.every((c) => (c[0] as FocusOptions | undefined)?.preventScroll)).toBe(true);
    fireEvent.keyDown(tabs[9], { key: "Home" });
    expect(lay.scroller().scrollLeft).toBe(0);
    focus.mockRestore();
  });

  it("← from the first chip in view reveals the one before it", () => {
    render(<Ledger items={many(10)} start="s4" />);
    // s4 was revealed at mount: [416, 516] with 24 px of s5 after it.
    expect(lay.scroller().scrollLeft).toBe(240);
    lay.scrollTo(312); // the user scrolled: s3 is now the first chip in view
    expect(lay.inView()[0]).toBe("s3");
    fireEvent.click(screen.getByRole("tab", { name: "Result set 4" }));
    fireEvent.keyDown(screen.getByRole("tab", { name: "Result set 4" }), { key: "ArrowLeft" });
    expect(screen.getByRole("tab", { name: "Result set 3" }).getAttribute("aria-selected")).toBe("true");
    expect(lay.scroller().scrollLeft).toBe(208 - 24);
    expect(lay.inView()).toContain("s2");
  });

  it("a selection from outside the strip (Alt+PageDown, F4, the palette, a pane click) is revealed", () => {
    const { rerender } = at("wide", <Chips label="L" chips={many(10)} selected="s0" onSelect={() => {}} />);
    expect(lay.scroller().scrollLeft).toBe(0);
    rerender(<PanelWidthContext.Provider value="wide"><Chips label="L" chips={many(10)} selected="s8" onSelect={() => {}} /></PanelWidthContext.Provider>);
    expect(lay.scroller().scrollLeft).toBe(8 * 104 + 100 + 24 - 300);
    expect(lay.inView()).toContain("s8");
    rerender(<PanelWidthContext.Provider value="wide"><Chips label="L" chips={many(10)} selected="s1" onSelect={() => {}} /></PanelWidthContext.Provider>);
    expect(lay.scroller().scrollLeft).toBe(104 - 24);
  });

  it("chips that arrive or grow while rows stream never scroll the strip", () => {
    const wrap = (items: ChipModel[]) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={items} selected="s0" onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(many(3)));
    for (let n = 4; n <= 10; n++) {
      rerender(wrap(many(n)));
      lay.resized(lay.tablist());
      lay.flush();
    }
    expect(lay.scroller().scrollLeft).toBe(0);
    // Scrolled away by the user: a count that grows (a wider chip) and a new chip leave it there.
    lay.scrollTo(400);
    lay.widths.set("s0", 160);
    rerender(wrap(many(11)));
    lay.resized(lay.tablist());
    lay.flush();
    expect(lay.scroller().scrollLeft).toBe(400);
  });

  it("a new run (fewer chips, or another first chip) puts the strip back at its start, then shows the selected chip", () => {
    const wrap = (items: ChipModel[], sel: string) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={items} selected={sel} onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(many(10), "s0"));
    lay.scrollTo(600);
    rerender(wrap(many(4), "s0"));
    expect(lay.scroller().scrollLeft).toBe(0);
    // A re-run that keeps the same set index: the strip shows it.
    rerender(wrap(many(10), "s7"));
    lay.scrollTo(0);
    rerender(wrap(many(10, [0]), "s7"));
    expect(lay.scroller().scrollLeft).toBe(7 * 104 + 100 + 24 - 300);
  });

  it("a resize of the strip keeps the selected chip in view", () => {
    render(<Ledger items={many(10)} start="s2" />);
    expect(lay.inView()).toContain("s2");
    lay.scrollTo(700);
    expect(lay.inView()).not.toContain("s2");
    lay.setView(200);
    lay.resized(lay.scroller());
    lay.flush();
    expect(lay.inView()).toContain("s2");
  });

  it("the vertical wheel scrolls the strip sideways, and leaves the page alone at the strip's end", () => {
    render(<Ledger items={many(10)} start="s0" />);
    const down = new WheelEvent("wheel", { deltaY: 120, cancelable: true, bubbles: true });
    lay.scroller().dispatchEvent(down);
    expect(lay.scroller().scrollLeft).toBe(120);
    expect(down.defaultPrevented).toBe(true);
    const sideways = new WheelEvent("wheel", { deltaX: 50, deltaY: 10, cancelable: true, bubbles: true });
    lay.scroller().dispatchEvent(sideways);
    expect(sideways.defaultPrevented).toBe(false); // the browser scrolls a sideways wheel itself
    lay.scroller().scrollLeft = 736;
    const atEnd = new WheelEvent("wheel", { deltaY: 120, cancelable: true, bubbles: true });
    lay.scroller().dispatchEvent(atEnd);
    expect(atEnd.defaultPrevented).toBe(false);
    expect(lay.scroller().scrollLeft).toBe(736);
    const up = new WheelEvent("wheel", { deltaY: -3, deltaMode: 1, cancelable: true, bubbles: true });
    lay.scroller().dispatchEvent(up);
    expect(lay.scroller().scrollLeft).toBe(736 - 48);
  });

  it("edge fades sit only over a chip an edge cuts", () => {
    render(<Ledger items={many(10)} start="s0" />);
    // [0, 300]: s2 [208, 308] is cut on the right.
    expect(lay.frame().hasAttribute("data-q-fade-l")).toBe(false);
    expect(lay.frame().hasAttribute("data-q-fade-r")).toBe(true);
    lay.scrollTo(250);
    expect(lay.frame().hasAttribute("data-q-fade-l")).toBe(true);
    expect(lay.frame().hasAttribute("data-q-fade-r")).toBe(true);
    lay.scrollTo(736);
    expect(lay.frame().hasAttribute("data-q-fade-r")).toBe(false);
    // 312 → 612: s3 starts at the edge and s5 [520, 620] is cut.
    lay.scrollTo(312);
    expect(lay.frame().hasAttribute("data-q-fade-l")).toBe(false);
  });

  it("a hidden strip (0 px: a background tab, a collapsed panel) measures nothing and scrolls nothing", () => {
    lay.setView(0);
    render(<Ledger items={many(10)} start="s9" />);
    expect(lay.scroller().scrollLeft).toBe(0);
    lay.setView(300);
    lay.resized(lay.scroller());
    lay.flush();
    expect(lay.inView()).toContain("s9");
  });

  it("500 chips: End reveals the last one; the measure reads a handful of chips, not all of them", () => {
    render(<Ledger items={many(500)} start="s0" />);
    const left = Object.getOwnPropertyDescriptor(HTMLElement.prototype, "offsetLeft")!;
    let reads = 0;
    Object.defineProperty(HTMLElement.prototype, "offsetLeft", { configurable: true, get(this: HTMLElement) { reads++; return left.get!.call(this); } });
    try {
      fireEvent.keyDown(screen.getByRole("tab", { name: "Result set 1" }), { key: "End" });
      lay.scrollTo(lay.scroller().scrollLeft);
    } finally {
      Object.defineProperty(HTMLElement.prototype, "offsetLeft", left);
    }
    expect(lay.inView()).toContain("s499");
    expect(reads).toBeLessThan(60);
  });

  it("locked and narrow draw no strip", () => {
    const { unmount } = at("wide", <Chips label="L" chips={many(10)} selected="s1" onSelect={() => {}} locked="Apply or discard the staged changes" />);
    expect(document.querySelector(".q-ledger-scroller")).toBeNull();
    unmount();
    at("narrow", <Chips label="L" chips={many(10)} selected="s1" onSelect={() => {}} />);
    expect(document.querySelector(".q-ledger-scroller")).toBeNull();
  });
});

describe("Seg", () => {
  it("one option pressed; an unavailable option keeps its place, says why, and is still offered to onChange", () => {
    const onChange = vi.fn();
    at("wide", <Seg label="Tool" value="a" options={[{ value: "a", label: "Trace" }, { value: "b", label: "Debug", unavailable: "Not available on SQL Server" }]} onChange={onChange} />);
    const group = screen.getByRole("group", { name: "Tool" });
    const [a, b] = within(group).getAllByRole("button");
    expect(a.getAttribute("aria-pressed")).toBe("true");
    expect(b.title).toBe("Not available on SQL Server");
    fireEvent.click(a);
    expect(onChange).not.toHaveBeenCalled();
    fireEvent.click(b);
    expect(onChange).toHaveBeenCalledWith("b");
  });
});
