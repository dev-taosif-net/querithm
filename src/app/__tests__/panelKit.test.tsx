// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import "./domPolyfills";
import { Chips, CHIPS_ALL, CHIPS_DRAWN, ledgerListItems, PanelRow, PanelWidthContext, Seg, useChipModels, useWidthBucket, widthBucket, type ChipModel, type PanelWidth } from "../panelKit";
import { Profiler, useRef, useState } from "react";
import { stubLedgerLayout } from "./ledgerLayout";
import { revealLeft } from "../ledgerStrip";
import * as iconModule from "../icons";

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
    const { container } = at("wide", <PanelRow label="Tools" ledger={<span>L</span>} tools={<span>T</span>} />);
    const tools = container.querySelector("[role=toolbar]")!;
    expect(tools.className).toMatch(/\bshrink-0\b/);
    expect(tools.className).not.toMatch(/\bmin-w-0\b/);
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

  it("locked (staged edits): every chip keeps its place and its size, the selected one shows a lock, and all say why", () => {
    const why = "Apply or discard the staged changes";
    const onSelect = vi.fn();
    const menuFor = vi.fn(() => [{ label: "Act", run: () => {} }]);
    const wrap = (locked?: string) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={chips} selected="s1" onSelect={onSelect} menuFor={menuFor} locked={locked} /></PanelWidthContext.Provider>;
    const { container, rerender } = render(wrap());
    const texts = () => screen.getAllByRole("tab").map((t) => t.textContent);
    const before = texts();
    rerender(wrap(why));
    expect(texts()).toEqual(before);
    expect(container.querySelector("[data-q-ledger-locked]")!.getAttribute("title")).toBe(why);
    expect(screen.getAllByRole("tab").map((t) => [t.getAttribute("aria-selected"), t.getAttribute("aria-disabled"), t.title])).toEqual([["false", "true", why], ["true", null, why], ["false", "true", why]]);
    // A click is the owner's to answer (it says why); the keys, the menu and the list do nothing.
    fireEvent.click(screen.getAllByRole("tab")[0]);
    expect(onSelect).toHaveBeenCalledTimes(1);
    fireEvent.keyDown(screen.getAllByRole("tab")[1], { key: "ArrowRight" });
    fireEvent.contextMenu(screen.getAllByRole("tab")[0]);
    fireEvent.keyDown(screen.getAllByRole("tab")[1], { key: "F10", shiftKey: true });
    fireEvent.click(container.querySelector("[data-q-ledger-list]")!);
    expect(onSelect).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole("menu")).toBeNull();
    rerender(wrap());
    expect(container.querySelector("[data-q-ledger-locked]")).toBeNull();
    fireEvent.keyDown(screen.getAllByRole("tab")[1], { key: "ArrowRight" });
    expect(onSelect).toHaveBeenCalledTimes(2);
  });

  it("locked on a narrow panel: the fold stays, says why and opens nothing", () => {
    const { container } = at("narrow", <Chips label="L" chips={chips} selected="s1" onSelect={() => {}} locked="Apply or discard the staged changes" />);
    const fold = screen.getByRole("button", { name: /3 in all/ });
    expect(fold.getAttribute("aria-disabled")).toBe("true");
    expect(container.querySelector("[data-q-ledger-locked]")!.getAttribute("title")).toBe("Apply or discard the staged changes");
    fireEvent.click(fold);
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("narrow: folds into one chip that opens the list, with the first error pinned beside it", () => {
    const onSelect = vi.fn();
    at("narrow", <Chips label="Result sets and errors" chips={chips} selected="s0" onSelect={onSelect} />);
    const fold = screen.getByRole("button", { name: "Result sets and errors: Result set 1, 1,234 rows. 3 in all" });
    expect(fold.textContent).toContain("1 of 3 · 1,234 rows");
    fireEvent.click(screen.getByRole("button", { name: /Error 1, line 12/ }));
    expect(onSelect).toHaveBeenCalledWith("e0", { ctrl: false });
    fireEvent.click(fold);
    fireEvent.click(screen.getByRole("menuitemradio", { name: /2 · 18 rows/ }));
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

  it("a new run (the ledger keyed by run: chip keys repeat) starts at its start and shows the selected chip", () => {
    const wrap = (run: string, items: ChipModel[], sel: string) => <PanelWidthContext.Provider value="wide"><Chips key={run} label="L" chips={items} selected={sel} onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap("r1", many(10), "s0"));
    lay.scrollTo(600);
    // Another run with the same first chip, count and selection (a kept run, Back to latest).
    rerender(wrap("r2", many(10), "s0"));
    expect(lay.scroller().scrollLeft).toBe(0);
    // A run that keeps the same set index: the strip shows it.
    rerender(wrap("r3", many(10), "s7"));
    expect(lay.scroller().scrollLeft).toBe(7 * 104 + 100 + 24 - 300);
    // In one run, a chip that moves to the front (a set whose position arrives after its rows) does not reset the strip.
    lay.scrollTo(400);
    rerender(wrap("r3", many(10, [0]), "s7"));
    expect(lay.scroller().scrollLeft).toBe(400);
  });

  it("a resize of the strip keeps the selected chip in view; one the user scrolled away is left where it is", () => {
    render(<Ledger items={many(10)} start="s2" />);
    expect(lay.inView()).toContain("s2"); // [32, 332]
    lay.setView(150); // s2 [208, 308] now past the right edge
    lay.resized(lay.scroller());
    lay.flush();
    expect(lay.inView()).toContain("s2");
    // Scrolled away on purpose: a resize (the error pin or the count changing width, the panel) does not snap back.
    lay.scrollTo(700);
    expect(lay.inView()).not.toContain("s2");
    lay.setView(200);
    lay.resized(lay.scroller());
    lay.flush();
    expect(lay.scroller().scrollLeft).toBe(700);
  });

  it("a strip that shrank is a resize also for the frame that runs before its observer tells", () => {
    render(<Ledger items={many(10)} start="s0" />);
    lay.flush();
    fireEvent.keyDown(screen.getByRole("tab", { name: "Result set 1" }), { key: "End" });
    expect(lay.inView()).toContain("s9");
    lay.scroller().dispatchEvent(new Event("scroll")); // the reveal's own scroll: its frame is asked for
    lay.setView(260); // the last set's tools are wider: the strip shows less at its right edge
    expect(lay.inView()).not.toContain("s9");
    lay.flush();
    lay.resized(lay.scroller());
    lay.flush();
    expect(lay.inView()).toContain("s9");
    // The user scrolled in the same frame: theirs.
    lay.setView(300);
    lay.scrollTo(200);
    fireEvent.click(screen.getByRole("tab", { name: "Result set 3" }));
    lay.flush();
    lay.setView(280);
    lay.scrollTo(700);
    lay.resized(lay.scroller());
    lay.flush();
    expect(lay.scroller().scrollLeft).toBe(700);
  });

  it("a strip the tools left no room for a moment still brings the selected chip back into view", () => {
    render(<Ledger items={many(10)} start="s2" />);
    expect(lay.inView()).toContain("s2");
    for (const width of [0, 150]) {
      lay.setView(width);
      lay.resized(lay.scroller());
      lay.flush();
    }
    expect(lay.inView()).toContain("s2");
  });

  it("a chip wider than the strip is shown from its start", () => {
    lay.widths.set("s5", 400);
    render(<Ledger items={many(10)} start="s0" />);
    fireEvent.click(screen.getByRole("tab", { name: "Result set 6" }));
    expect(lay.scroller().scrollLeft).toBe(5 * 104);
    expect(revealLeft(520, 400, 0, 300, 2000)).toBe(520);
    expect(revealLeft(520, 400, 600, 300, 2000)).toBe(520);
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
    // Ctrl+wheel (a touchpad pinch too) is zoom: left alone.
    const zoom = new WheelEvent("wheel", { deltaY: -120, ctrlKey: true, cancelable: true, bubbles: true });
    lay.scroller().dispatchEvent(zoom);
    expect(zoom.defaultPrevented).toBe(false);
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
    lay.setHidden(true);
    lay.setView(0);
    render(<Ledger items={many(10)} start="s9" />);
    expect(lay.scroller().scrollLeft).toBe(0);
    lay.setHidden(false);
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

  it("narrow draws no strip", () => {
    at("narrow", <Chips label="L" chips={many(10)} selected="s1" onSelect={() => {}} />);
    expect(document.querySelector(".q-ledger-scroller")).toBeNull();
  });
});

describe("Chips: the ≡ N list and the error pin (chips overflow S2)", () => {
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout()));
  afterEach(() => lay.restore());
  const listButton = () => document.querySelector<HTMLElement>("[data-q-ledger-list]")!;
  const pin = () => document.querySelector<HTMLElement>("[data-q-ledger-err]");
  const listItems = () => screen.getAllByRole("menuitemradio").map((x) => x.getAttribute("aria-label"));

  it("≡ N counts the chips out of view, follows the scroll, and is the icon alone when every chip fits", () => {
    render(<Ledger items={many(10)} start="s0" />);
    expect(listButton().getAttribute("aria-label")).toBe("8 of 10 result sets and errors out of view");
    expect(listButton().textContent).toBe("8");
    expect(listButton().getAttribute("aria-haspopup")).toBe("menu");
    lay.scrollTo(250); // s3, s4 in view
    expect(listButton().textContent).toBe("8");
    lay.scrollTo(260);
    expect(listButton().textContent).toBe("8");
    cleanup();
    lay.setView(2000);
    render(<Ledger items={many(10)} start="s0" />);
    expect(listButton().getAttribute("aria-label")).toBe("All result sets and errors");
    expect(listButton().textContent).toBe("");
  });

  it("scrolling and streaming re-render the ledger only when what is out of view changes", () => {
    let commits = 0;
    const wrap = (items: ChipModel[]) => (
      <Profiler id="ledger" onRender={() => void commits++}>
        <PanelWidthContext.Provider value="wide"><Chips label="L" chips={items} selected="s0" onSelect={() => {}} /></PanelWidthContext.Provider>
      </Profiler>
    );
    const { rerender } = render(wrap(many(10)));
    commits = 0;
    for (const x of [1, 0, 1, 0]) lay.scrollTo(x); // s0, s1 still entirely in view (1 px of slack)
    lay.resized(lay.tablist());
    lay.flush();
    expect(commits).toBe(0);
    lay.scrollTo(104); // s1, s2: the same count, nothing to draw
    expect(commits).toBe(0);
    rerender(wrap(many(11))); // the panel's own render (a throttled batch) …
    expect(commits).toBe(1);
    lay.resized(lay.tablist()); // … and its measure: one more chip out of view, one more render
    lay.flush();
    expect(commits).toBe(2);
    expect(listButton().textContent).toBe("9");
  });

  it("the list holds every chip in order, says Error and compared, checks the selected one, and a pick selects and reveals", () => {
    const onSelect = vi.fn();
    const items = many(10, [6]);
    render(<Ledger items={items} start="s1" compared="s8" onSelect={onSelect} />);
    expect(listButton().getAttribute("aria-label")).toBe("8 of 10 result sets and errors out of view, the compared one among them");
    fireEvent.click(listButton());
    expect(listItems()).toEqual(["1 · 1 rows", "2 · 2 rows", "3 · 3 rows", "4 · 4 rows", "5 · 5 rows", "6 · 6 rows", "! · Error · line 7", "8 · 8 rows", "9 · 9 rows, compared", "10 · 10 rows"]);
    expect(screen.getByRole("menuitemradio", { name: "2 · 2 rows" }).getAttribute("aria-checked")).toBe("true");
    fireEvent.click(screen.getByRole("menuitemradio", { name: "9 · 9 rows, compared" }));
    expect(onSelect).toHaveBeenLastCalledWith("s8");
    expect(lay.inView()).toContain("s8");
    expect(screen.queryByRole("menu")).toBeNull();
    expect(document.activeElement).toBe(screen.getByRole("tab", { name: "Result set 9, compared" }));
    // Picking the selected chip after scrolling it away brings it back.
    lay.scrollTo(0);
    fireEvent.click(listButton());
    fireEvent.click(screen.getByRole("menuitemradio", { name: "9 · 9 rows, compared" }));
    expect(lay.inView()).toContain("s8");
  });

  it("the list's footer entries come after every chip, past a separator (and in the narrow fold's list)", () => {
    const run = vi.fn();
    const footer = [{ label: "Show all, stacked", run }];
    const { unmount } = at("wide", <Chips label="L" chips={many(10)} selected="s0" onSelect={() => {}} listFooter={footer} />);
    fireEvent.click(listButton());
    const menu = screen.getByRole("menu");
    const kids = [...menu.children];
    expect(kids.at(-2)?.getAttribute("role")).toBe("separator");
    expect(kids.at(-1)?.textContent).toBe("Show all, stacked");
    fireEvent.click(screen.getByRole("menuitem", { name: "Show all, stacked" }));
    expect(run).toHaveBeenCalled();
    unmount();
    at("narrow", <Chips label="L" chips={many(10)} selected="s0" onSelect={() => {}} listFooter={footer} />);
    fireEvent.click(screen.getByRole("button", { name: /10 in all/ }));
    expect(screen.getByRole("menuitem", { name: "Show all, stacked" })).toBeTruthy();
    expect(screen.getAllByRole("menuitemradio")).toHaveLength(10);
  });

  it("the error pin shows only while error chips are out of view, and shows the first of them", () => {
    const onSelect = vi.fn();
    render(<Ledger items={many(10, [6, 8])} start="s0" onSelect={onSelect} />);
    expect(pin()?.getAttribute("aria-label")).toBe("2 errors out of view: show Error at line 7");
    expect(pin()?.textContent).toBe("2");
    fireEvent.click(pin()!);
    expect(onSelect).toHaveBeenLastCalledWith("e6");
    expect(lay.inView()).toContain("e6");
    // The pin is about to go: focus is on the chip it showed, not on the page.
    expect(document.activeElement).toBe(screen.getByRole("tab", { name: "Error at line 7" }));
    lay.scrollTo(lay.scroller().scrollLeft); // the scroll's measure
    // e6 in view, e8 not: the pin now leads to e8.
    expect(pin()?.getAttribute("aria-label")).toBe("1 error out of view: show Error at line 9");
    lay.scrollTo(6 * 104);
    expect(lay.inView()).toEqual(expect.arrayContaining(["e6", "s7"]));
    lay.scrollTo(736);
    expect(lay.inView()).toContain("e8");
    expect(pin()?.getAttribute("aria-label")).toBe("1 error out of view: show Error at line 7");
    lay.setView(2000);
    lay.resized(lay.scroller());
    lay.flush();
    expect(pin()).toBeNull();
  });

  it("Tab order: the chips (one stop), then ≡ N, then the error pin; both outside the tablist", () => {
    render(<Ledger items={many(10, [9])} start="s0" />);
    const list = screen.getByRole("tablist");
    expect(within(list).getAllByRole("tab")).toHaveLength(10);
    expect(list.contains(listButton())).toBe(false);
    expect(list.contains(pin())).toBe(false);
    const order = [...document.querySelectorAll<HTMLElement>("[tabindex='0'][role=tab], [data-q-ledger-list], [data-q-ledger-err]")];
    expect(order.map((x) => (x.hasAttribute("data-q-ledger-list") ? "list" : x.hasAttribute("data-q-ledger-err") ? "pin" : "tab"))).toEqual(["tab", "list", "pin"]);
  });

  it("the list and the error pin stay while locked and go nowhere; none for a single chip; the narrow fold still reads 1 of 3", () => {
    const onSelect = vi.fn();
    const { unmount } = at("wide", <Chips label="L" chips={many(10, [8])} selected="s1" onSelect={onSelect} locked="Apply or discard the staged changes" />);
    for (const b of [listButton(), pin()!]) {
      expect([b.getAttribute("aria-disabled"), b.title]).toEqual(["true", "Apply or discard the staged changes"]);
      fireEvent.click(b);
    }
    expect(onSelect).not.toHaveBeenCalled();
    expect(screen.queryByRole("menu")).toBeNull();
    unmount();
    const one = at("wide", <Chips label="L" chips={many(1)} selected="s0" onSelect={() => {}} />);
    expect(document.querySelector("[data-q-ledger-list]")).toBeNull();
    one.unmount();
    at("narrow", <Chips label="Result sets and errors" chips={chips} selected="s0" onSelect={() => {}} />);
    expect(screen.getByRole("button", { name: /3 in all/ }).textContent).toContain("1 of 3 · 1,234 rows");
    expect(document.querySelector("[data-q-ledger-list]")).toBeNull();
  });

  it("another compared chip or other error chips (same widths, no observer fires) are counted again", () => {
    const wrap = (items: ChipModel[], compared?: string) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={items} selected="s0" compared={compared} onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(many(10)));
    expect(listButton().getAttribute("aria-label")).toBe("8 of 10 l out of view");
    rerender(wrap(many(10), "s7"));
    lay.flush();
    expect(listButton().getAttribute("aria-label")).toBe("8 of 10 l out of view, the compared one among them");
    rerender(wrap(many(10)));
    lay.flush();
    expect(listButton().getAttribute("aria-label")).toBe("8 of 10 l out of view");
    expect(pin()).toBeNull();
    rerender(wrap(many(10, [7])));
    lay.flush();
    expect(pin()?.textContent).toBe("1");
  });

  it("a list left open when a new run empties the ledger does not open again when the chips come back", () => {
    const wrap = (items: ChipModel[]) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={items} selected="s0" onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(many(10)));
    fireEvent.click(listButton());
    expect(screen.getByRole("menu")).toBeTruthy();
    rerender(wrap([]));
    rerender(wrap(many(3)));
    expect(screen.queryByRole("menu")).toBeNull();
    expect(listButton().getAttribute("aria-expanded")).toBe("false");
  });

  it("a chip wider than the strip counts as shown while it fills it; its cut end has the shade", () => {
    lay.widths.set("e2", 420); // 208 … 628, in a strip of 300
    render(<Ledger items={many(5, [2])} start="s0" />);
    expect(pin()?.textContent).toBe("1");
    lay.scrollTo(150); // s1 is cut on the left, the wide one ends past the right edge: neither is shown whole
    expect(listButton().textContent).toBe("5");
    for (const x of [208, 260, 328]) {
      lay.scrollTo(x);
      expect(listButton().textContent, `scrolled to ${x}`).toBe("4");
      expect(pin(), `scrolled to ${x}`).toBeNull();
    }
    const fades = () => [lay.frame().hasAttribute("data-q-fade-l"), lay.frame().hasAttribute("data-q-fade-r")];
    lay.scrollTo(208);
    expect(fades()).toEqual([false, true]);
    lay.scrollTo(260);
    expect(fades()).toEqual([true, true]);
    lay.scrollTo(328);
    expect(fades()).toEqual([true, false]);
  });

  it("a strip the tools leave no room keeps the error pin and counts every chip as out of view; a hidden one keeps what it had", () => {
    render(<Ledger items={many(5, [4])} start="s0" />);
    lay.setView(0);
    lay.resized(lay.scroller());
    lay.flush();
    expect(pin()?.getAttribute("aria-label")).toBe("1 error out of view: show Error at line 5");
    expect(listButton().textContent).toBe("5");
    lay.setView(2000);
    lay.resized(lay.scroller());
    lay.flush();
    expect(pin()).toBeNull();
    lay.setHidden(true);
    lay.setView(0);
    lay.resized(lay.scroller());
    lay.flush();
    expect(pin()).toBeNull();
    expect(listButton().getAttribute("aria-label")).toBe("All result sets and errors");
  });

  it("an error pin that goes while it has the focus hands it to the list button; one without the focus takes nothing", () => {
    render(<Ledger items={many(10, [9])} start="s0" />);
    const widen = (px: number) => { lay.setView(px); lay.resized(lay.scroller()); lay.flush(); };
    pin()!.focus();
    widen(2000);
    expect(pin()).toBeNull();
    expect(document.activeElement).toBe(listButton());
    listButton().blur();
    widen(300);
    expect(pin()).toBeTruthy();
    widen(2000);
    expect(document.activeElement).toBe(document.body);
  });

  it("the list is a pick of one: radio items, opened on the selected one", () => {
    render(<Ledger items={many(10)} start="s6" />);
    fireEvent.click(listButton());
    const on = screen.getByRole("menuitemradio", { checked: true });
    expect(on.getAttribute("aria-label")).toBe("7 · 7 rows");
    expect(document.activeElement).toBe(on);
    expect(screen.queryByRole("menuitemcheckbox")).toBeNull();
  });

  it("draws again only the chips that change: a selection two, a new count one, the panel's own render none", () => {
    const icons = vi.spyOn(iconModule, "Icon");
    // Every drawn chip draws one icon of its own name; the caller builds all of them anew, as the panel does.
    const drawn = () => { const n = icons.mock.calls.filter(([p]) => p.name === "results").length; icons.mockClear(); return n; };
    const wrap = (items: ChipModel[], selected: string, onSelect = () => {}) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={items} selected={selected} onSelect={onSelect} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(many(200), "s0"));
    expect(drawn()).toBeGreaterThanOrEqual(200);
    rerender(wrap(many(200), "s0"));
    expect(drawn()).toBe(0);
    rerender(wrap(many(200), "s1"));
    expect(drawn()).toBe(2);
    const more = many(200);
    more[7] = { ...more[7], text: "8,000 rows" };
    const latest = vi.fn();
    rerender(wrap(more, "s1", latest));
    expect(drawn()).toBe(1);
    // A chip that was not drawn again still calls the newest handler.
    fireEvent.click(screen.getByRole("tab", { name: "Result set 4" }));
    expect(latest).toHaveBeenCalledWith("s3", { ctrl: false });
    icons.mockRestore();
  });

  it("500 chips: the count, the error pin and the list cover every chip", () => {
    render(<Ledger items={many(500, [250, 499])} start="s0" />);
    expect(listButton().textContent).toBe("498");
    expect(pin()?.textContent).toBe("2");
    fireEvent.click(listButton());
    expect(screen.getAllByRole("menuitemradio")).toHaveLength(500);
    fireEvent.click(screen.getByRole("menuitemradio", { name: "! · Error · line 500" }));
    expect(lay.inView()).toContain("e499");
  });
});

// The wide row's split (S3, D2): the panel row is 1,200 px (1,184 inside its padding), the tools 700 px. n chips of 100 px,
// 4 apart, and "≡" (44 px, 4 after the strip) need 104 n + 750 px beside the tools: 4 chips fit (1,166), 5 do not (1,270).
describe("PanelRow: the wide row's split (chips overflow S3)", () => {
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout({ row: 1200, tools: 700 })));
  afterEach(() => lay.restore());
  const rows = () => [...document.querySelectorAll("[data-q-panel-row]")].map((r) => r.getAttribute("data-q-panel-row"));
  const Row = ({ items, run = "r1", width = "wide", locked, onRender }: { items: ChipModel[]; run?: string; width?: PanelWidth; locked?: string; onRender?: () => void }) => (
    <Profiler id="row" onRender={() => onRender?.()}>
      <PanelWidthContext.Provider value={width}>
        <PanelRow
          label="Result tools"
          ledger={<Chips key={run} label="Result sets and errors" chips={items} selected="s0" onSelect={() => {}} locked={locked} />}
          tools={<button type="button">Export</button>}
        />
      </PanelWidthContext.Provider>
    </Profiler>
  );

  it("wide: chips that fit beside the tools share their row; chips that do not get a row of their own, above the tools", () => {
    const { unmount } = render(<Row items={many(4)} />);
    expect(rows()).toEqual(["both"]);
    unmount();
    render(<Row items={many(10)} />);
    expect(rows()).toEqual(["ledger", "tools"]);
    const tools = document.querySelector("[data-q-panel-row=tools]")!;
    expect(tools.getAttribute("role")).toBe("toolbar");
    expect(tools.getAttribute("aria-label")).toBe("Result tools");
    expect(within(tools as HTMLElement).getByRole("button", { name: "Export" })).toBeTruthy();
    expect(document.querySelector("[data-q-panel-row=ledger] [role=tablist]")).toBeTruthy();
    for (const r of document.querySelectorAll("[data-q-panel-row]")) expect(r.className).not.toMatch(/flex-wrap/);
  });

  it("useChipModels: an item that did not change keeps its chip, so its texts are not written again", () => {
    const written: string[] = [];
    const chipOf = (i: { key: string; rows: number }): ChipModel => ({ key: i.key, n: "1", icon: "results", aria: i.key, get text() { written.push(i.key); return `${i.rows}`; } });
    const same = (a: { rows: number }, b: { rows: number }) => a.rows === b.rows;
    let got: ChipModel[] = [];
    const Strip = ({ items, sel }: { items: { key: string; rows: number }[]; sel: string }) => {
      got = useChipModels(items, same, chipOf);
      return <PanelWidthContext.Provider value="wide"><Chips label="L" chips={got} selected={sel} onSelect={() => {}} /></PanelWidthContext.Provider>;
    };
    const items = (rows: number) => Array.from({ length: 50 }, (_, i) => ({ key: `s${i}`, rows: i === 3 ? rows : 1 }));
    const { rerender } = render(<Strip items={items(1)} sel="s0" />);
    const first = got;
    written.length = 0;
    rerender(<Strip items={items(1)} sel="s1" />);
    expect(got.every((c, i) => c === first[i])).toBe(true);
    expect(written.sort()).toEqual(["s0", "s1"]); // the two that the selection changes
    rerender(<Strip items={items(9)} sel="s1" />);
    expect(got.map((c, i) => c === first[i]).indexOf(false)).toBe(3);
    expect(screen.getAllByRole("tab")[3].textContent).toContain("9");
    // Fewer items, and another key in a place: no chip of another item.
    rerender(<Strip items={items(9).slice(5, 8)} sel="s5" />);
    expect(got.map((c) => c.key)).toEqual(["s5", "s6", "s7"]);
  });

  it("chips that arrive while rows stream split the row once; it never goes back within the run, and a measure that changes nothing renders nothing", () => {
    let renders = 0;
    const onRender = () => void renders++;
    const { rerender } = render(<Row items={many(2)} onRender={onRender} />);
    const seen: string[] = [];
    for (let n = 3; n <= 12; n++) {
      rerender(<Row items={many(n)} onRender={onRender} />);
      lay.resized(lay.tablist());
      seen.push(rows().join("+"));
    }
    expect(seen).toEqual([...Array(2).fill("both"), ...Array(8).fill("ledger+tools")]);
    renders = 0;
    // The tools shrink (a chart is shown, Copy and the filter go) and the chips shrink: still the same run, so the row stays.
    lay.setTools(150);
    lay.resized(lay.panelTools());
    rerender(<Row items={many(3)} onRender={onRender} />);
    lay.resized(lay.tablist());
    expect(rows()).toEqual(["ledger", "tools"]);
    expect(renders).toBe(1); // the panel's own render; the measures render nothing
    for (let i = 0; i < 3; i++) lay.resized(lay.tablist());
    expect(renders).toBe(1);
  });

  it("chips that no longer fit split the row in the render that brings them, before any observer runs", () => {
    const { rerender } = render(<Row items={many(2)} />);
    expect(rows()).toEqual(["both"]);
    rerender(<Row items={many(8)} />);
    expect(rows()).toEqual(["ledger", "tools"]);
  });

  it("widths are added up with their fractions: three parts 0.4 px over (125 % scale) together do not fit one row", () => {
    // 104 n + 750 for 4 chips and 700 px of tools is 1,166; the row has 1,184.
    lay.setTools(718);
    const { unmount } = render(<Row items={many(4)} />);
    expect(rows()).toEqual(["both"]);
    unmount();
    lay.restore();
    lay = stubLedgerLayout({ chip: 100.1, row: 1200, tools: 718.4, list: 44.4 }); // 1,185.2; 1,184 in whole pixels
    render(<Row items={many(4)} />);
    expect(rows()).toEqual(["ledger", "tools"]);
  });

  it("an item without tools (an error) keeps the tools' row when the others have them, empty and silent", () => {
    const Err = ({ tools, keep = true, width = "mid" }: { tools: boolean; keep?: boolean; width?: PanelWidth }) => (
      <PanelWidthContext.Provider value={width}>
        <PanelRow label="Result tools" ledger={<Chips key="r" label="L" chips={many(10)} selected="s0" onSelect={() => {}} />} tools={tools ? <button type="button">Export</button> : undefined} keepTools={keep} />
      </PanelWidthContext.Provider>
    );
    const { rerender, unmount } = render(<Err tools />);
    expect(rows()).toEqual(["ledger", "tools"]);
    rerender(<Err tools={false} />);
    expect(rows()).toEqual(["ledger", "tools"]);
    expect(screen.queryByRole("toolbar")).toBeNull();
    expect(document.querySelector("[data-q-panel-row=tools]")?.getAttribute("aria-hidden")).toBe("true");
    rerender(<Err tools={false} keep={false} />);
    expect(rows()).toHaveLength(1);
    unmount();
    // Wide: the row that was split for the chips stays split too.
    const wide = render(<Err tools width="wide" />);
    expect(rows()).toEqual(["ledger", "tools"]);
    wide.rerender(<Err tools={false} width="wide" />);
    expect(rows()).toEqual(["ledger", "tools"]);
  });

  it("a new run decides again: it starts on one row and splits once its chips no longer fit", () => {
    const { rerender } = render(<Row items={many(10)} />);
    expect(rows()).toEqual(["ledger", "tools"]);
    rerender(<Row run="r2" items={many(2)} />);
    expect(rows()).toEqual(["both"]);
    rerender(<Row run="r2" items={many(6)} />);
    lay.resized(lay.tablist());
    expect(rows()).toEqual(["ledger", "tools"]);
  });

  it("a panel resize decides again, with 24 px to spare before two rows go back to one (no flicker at the border)", () => {
    render(<Row items={many(5)} />); // needs 1,270 px
    expect(rows()).toEqual(["ledger", "tools"]);
    const resize = (px: number) => {
      lay.setRow(px);
      lay.resized(lay.panelBox());
      return rows().join("+");
    };
    expect(resize(1296)).toBe("ledger+tools"); // 1,280 inside: fits by 10, not by 24
    expect(resize(1310)).toBe("both"); // fits by 24
    expect(resize(1286)).toBe("both"); // fits exactly
    expect(resize(1285)).toBe("both"); // 1 px short: the 125 % / 150 % slack
    expect(resize(1284)).toBe("ledger+tools");
    expect(resize(1290)).toBe("ledger+tools");
  });

  it("the split moves no element: focus, the strip and the tools stay as they were", () => {
    const { rerender } = render(<Row items={many(4)} />);
    const tablist = lay.tablist();
    const chip = within(tablist).getAllByRole("tab")[0];
    const exportButton = screen.getByRole("button", { name: "Export" });
    chip.focus();
    rerender(<Row items={many(8)} />);
    lay.resized(lay.tablist());
    expect(rows()).toEqual(["ledger", "tools"]);
    expect(lay.tablist()).toBe(tablist);
    expect(document.activeElement).toBe(chip);
    expect(screen.getByRole("button", { name: "Export" })).toBe(exportButton);
  });

  it.each([4, 10])("staging an edit locks the ledger and unlocks it later: the row keeps its split (no jump under the edited cell), %i chips", (n) => {
    const { rerender } = render(<Row items={many(n)} />);
    const first = rows().join("+");
    const seen: string[] = [];
    for (const locked of ["Apply or discard the staged changes", undefined]) {
      rerender(<Row items={many(n)} locked={locked} />);
      lay.resized(lay.panelTools());
      lay.resized(lay.tablist());
      seen.push(rows().join("+"));
    }
    expect(first).toBe(n === 4 ? "both" : "ledger+tools");
    expect(seen).toEqual([first, first]);
  });

  it("mid always gives two rows and narrow one; a hidden row (0 px) measures nothing", () => {
    const { rerender } = render(<Row items={many(2)} width="mid" />);
    expect(rows()).toEqual(["ledger", "tools"]);
    rerender(<Row items={many(10)} width="narrow" />);
    expect(rows()).toEqual(["both"]);
    rerender(<Row items={many(10)} />);
    expect(rows()).toEqual(["ledger", "tools"]);
    cleanup();
    lay.restore();
    lay = stubLedgerLayout({ row: 0, tools: 700 });
    render(<Row run="r3" items={many(10)} />);
    expect(rows()).toEqual(["both"]);
  });
});

// Performance stress 2026-12-25: a script of 20,000 SELECTs gave 20,000 chips, 200,000 elements drawn again with every change.
describe("Chips: a ledger of thousands draws the chips around the view", () => {
  let lay: ReturnType<typeof stubLedgerLayout>;
  beforeEach(() => void (lay = stubLedgerLayout()));
  afterEach(() => lay.restore());
  const drawn = () => [...document.querySelectorAll("[data-q-chip]")].map((c) => c.getAttribute("data-q-chip")!);
  const N = 20_000;
  const keys = (from: number) => Array.from({ length: CHIPS_DRAWN }, (_, i) => `s${from + i}`);

  it(`draws every chip up to ${CHIPS_ALL}, and ${CHIPS_DRAWN} of more, with their place in the whole for a screen reader`, () => {
    render(<Ledger items={many(CHIPS_ALL)} start="s0" />);
    expect(drawn()).toHaveLength(CHIPS_ALL);
    expect(screen.getAllByRole("tab")[0].hasAttribute("aria-setsize")).toBe(false);
    cleanup();
    render(<Ledger items={many(N)} start="s0" />);
    expect(drawn()).toEqual(keys(0));
    expect(screen.getAllByRole("tab")[7].getAttribute("aria-posinset")).toBe("8");
    expect(screen.getAllByRole("tab")[7].getAttribute("aria-setsize")).toBe(String(N));
    expect(document.querySelector("[data-q-ledger-list]")!.textContent).toBe(String(N - 2));
  });

  it("a selected chip far away is drawn and in view at the first draw, and after End, Home, ← and →", () => {
    render(<Ledger items={many(N)} start="s15000" />);
    expect(lay.inView()).toContain("s15000");
    fireEvent.keyDown(screen.getByRole("tab", { selected: true }), { key: "End" });
    expect(screen.getByRole("tab", { selected: true }).getAttribute("data-q-chip")).toBe(`s${N - 1}`);
    expect(document.activeElement).toBe(screen.getByRole("tab", { selected: true }));
    expect(lay.inView()).toContain(`s${N - 1}`);
    expect(drawn()).toEqual(keys(N - CHIPS_DRAWN));
    fireEvent.keyDown(document.activeElement!, { key: "Home" });
    expect(drawn()).toEqual(keys(0));
    expect(document.activeElement!.getAttribute("data-q-chip")).toBe("s0");
    expect(lay.inView()).toContain("s0");
    fireEvent.keyDown(document.activeElement!, { key: "ArrowRight" });
    expect(document.activeElement!.getAttribute("data-q-chip")).toBe("s1");
  });

  it("a selection from outside (Alt+PageDown, F4, the palette) brings its chip", () => {
    const wrap = (sel: string) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={many(N)} selected={sel} onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap("s0"));
    rerender(wrap("s9000"));
    lay.flush();
    expect(lay.inView()).toContain("s9000");
    expect(drawn()).toHaveLength(CHIPS_DRAWN);
  });

  it("scrolling draws on in both directions and what the strip shows stays where it is", () => {
    render(<Ledger items={many(N)} start="s0" />);
    const steps: string[] = [];
    for (let i = 0; i < 400; i++) {
      const before = lay.inView();
      lay.scrollTo(lay.scroller().scrollLeft + 104);
      const now = lay.inView();
      if (now[0] !== `s${Number(before[0].slice(1)) + 1}`) steps.push(`${before[0]} then ${now[0]}`);
      expect(drawn()).toHaveLength(CHIPS_DRAWN);
    }
    expect(steps).toEqual([]);
    expect(lay.inView()[0]).toBe("s400");
    for (let i = 0; i < 400; i++) lay.scrollTo(lay.scroller().scrollLeft - 104);
    expect(lay.inView()[0]).toBe("s0");
    expect(drawn()).toEqual(keys(0));
  });

  it("scrolled away from the selected chip, the ledger keeps one Tab stop and the keyboard focus", () => {
    render(<Ledger items={many(N)} start="s0" />);
    act(() => screen.getByRole("tab", { selected: true }).focus());
    for (let i = 0; i < 300; i++) lay.scrollTo(lay.scroller().scrollLeft + 104);
    expect(drawn()).not.toContain("s0");
    const stops = [...document.querySelectorAll<HTMLElement>("[role=tab][tabindex='0']")];
    expect(stops).toHaveLength(1);
    expect(document.querySelector("[role=tablist]")!.contains(document.activeElement)).toBe(true);
  });

  it("chips that arrive keep the view: at the first draw as a part it is drawn around what the strip shows", () => {
    const wrap = (n: number) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={many(n)} selected="s0" onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(CHIPS_ALL));
    lay.scrollTo(104 * 300);
    expect(lay.inView()[0]).toBe("s300");
    rerender(wrap(CHIPS_ALL + 1));
    lay.flush();
    expect(lay.inView()[0]).toBe("s300");
    expect(drawn()).toHaveLength(CHIPS_DRAWN);
    rerender(wrap(CHIPS_ALL + 5_000));
    lay.flush();
    expect(lay.inView()[0]).toBe("s300");
  });

  it("the moment only a part is drawn: a chip selected in it is drawn and keeps the focus; one that is not hands the focus on", () => {
    const wrap = (n: number, sel: string) => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={many(n)} selected={sel} onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender, unmount } = render(wrap(500, "s0"));
    lay.flush();
    // End on the last of 500 chips, while the run's next ones arrive: the strip's last measure is still the start's.
    act(() => screen.getByRole("tab", { name: "Result set 500" }).focus());
    rerender(wrap(560, "s499"));
    expect(drawn()).toContain("s499");
    expect(document.activeElement).toBe(screen.getByRole("tab", { name: "Result set 500" }));
    lay.flush();
    expect(lay.inView()).toContain("s499");
    unmount();

    // The same, with the selection drawn first and the next chips before the strip's next measure.
    const between = render(wrap(500, "s0"));
    lay.flush();
    between.rerender(wrap(500, "s499"));
    between.rerender(wrap(560, "s499"));
    expect(drawn()).toContain("s499");
    lay.flush();
    expect(lay.inView()).toContain("s499");
    between.unmount();

    const next = render(wrap(500, "s300"));
    lay.flush();
    act(() => screen.getByRole("tab", { name: "Result set 301" }).focus());
    lay.scrollTo(0);
    next.rerender(wrap(501, "s300"));
    expect(drawn()).not.toContain("s300");
    expect(document.querySelector("[role=tablist]")!.contains(document.activeElement)).toBe(true);
  });

  it("chips that arrive past the drawn ones count at once, and after End the wheel still reaches them", () => {
    const wrap = (n: number, sel = "s0") => <PanelWidthContext.Provider value="wide"><Chips label="L" chips={many(n)} selected={sel} onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap(1_000));
    lay.flush();
    expect(document.querySelector("[data-q-ledger-list]")!.textContent).toBe("998");
    rerender(wrap(N));
    lay.flush();
    expect(document.querySelector("[data-q-ledger-list]")!.textContent).toBe(String(N - 2));
    rerender(wrap(N, `s${N - 1}`));
    lay.flush();
    expect(drawn()).toEqual(keys(N - CHIPS_DRAWN));
    rerender(wrap(N + 1_000, `s${N - 1}`));
    lay.flush();
    expect(lay.inView()).toContain(`s${N - 1}`);
    expect(drawn()).toContain(`s${N + 20}`);
  });

  it("the strip set up again (the panel widened) shows the selected chip", () => {
    const wrap = (width: PanelWidth = "wide") => <PanelWidthContext.Provider value={width}><Chips label="L" chips={many(N)} selected="s0" onSelect={() => {}} /></PanelWidthContext.Provider>;
    const { rerender } = render(wrap());
    for (const again of [() => rerender(wrap("narrow"))]) {
      for (let i = 0; i < 160; i++) lay.scrollTo(lay.scroller().scrollLeft + 104); // the drawn part has moved on, and s0 is not in it
      expect(drawn()).not.toContain("s0");
      again();
      rerender(wrap());
      lay.flush();
      expect(lay.inView()).toContain("s0");
    }
  });

  it("the list holds the drawn chips and the others as groups; a group and the error pin go to chips that are not drawn", () => {
    render(<Ledger items={many(N, [12_345])} start="s0" />);
    lay.flush();
    fireEvent.click(document.querySelector("[data-q-ledger-list]")!);
    const items = screen.getAllByRole("menuitemradio").length;
    expect(items).toBe(CHIPS_DRAWN);
    const group = screen.getByText("201 to 400 of 20,000", { exact: false }).closest<HTMLElement>("[role^=menuitem]")!;
    expect(screen.getAllByRole("menuitem")).toHaveLength(N / CHIPS_DRAWN - 1);
    fireEvent.click(group);
    expect(screen.getByRole("tab", { selected: true }).getAttribute("data-q-chip")).toBe("s200");
    expect(lay.inView()).toContain("s200");
    lay.flush();
    fireEvent.click(document.querySelector("[data-q-ledger-err]")!);
    expect(screen.getByRole("tab", { selected: true }).getAttribute("data-q-chip")).toBe("e12345");
    expect(lay.inView()).toContain("e12345");
  });
});

describe("ledgerListItems", () => {
  it("n · text, then the detail, Error (when the text does not say it) and compared; a check on the selected chip", () => {
    const pick = vi.fn();
    const items = ledgerListItems(
      [
        { key: "a", n: "1", icon: "plan", text: "SELECT 1", meta: "0.2 cost", aria: "a" },
        { key: "b", n: "!", icon: "errorCircle", text: "line 4", error: true, aria: "b" },
        { key: "c", n: "3", icon: "results", text: "Error · line 9", error: true, aria: "c" },
      ],
      "b", "a", pick,
    );
    expect(items).toMatchObject([
      { label: "1 · SELECT 1", detail: "0.2 cost · compared", checked: false },
      { label: "! · line 4", detail: "Error", checked: true },
      { label: "3 · Error · line 9", detail: undefined, checked: false },
    ]);
    (items[2] as { run: () => void }).run();
    expect(pick).toHaveBeenCalledWith("c", 2);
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
