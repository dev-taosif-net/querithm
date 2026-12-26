// The Stacked and Side by side layouts of the Results panel (§12 bottom panel): the panes of several result sets,
// their captions, splitters and mount window. What a pane shows (grid or chart) and its tools come from the panel; the
// selected pane is the one the tool row, the footer, Edit and the cell viewer act on.
import { memo, useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import type { ArrowResultSet } from "./model";
import { Icon } from "../app/icons";
import { toast } from "../store/ui";
import { COLLAPSE_AFTER, drawnGroups, fitHeight, heightRange, heightStep, mountedPanes, STACK_ALL, STACK_GROUP, STACK_MARGIN_PX } from "./resultLayout";
import { useGridFont } from "./gridScale";

/** One result set on screen: of the shown run, or pinned from another kept run (read-only). */
export interface PaneModel {
  /** `${executionId}:${resultIndex}`. */
  key: string;
  executionId: string;
  rs: ArrowResultSet;
  /** A set of the shown run: it can be selected (and edited when it is the selected one). */
  current: boolean;
  pinned: boolean;
  /** "Run 2": the kept run a pinned set of another run comes from. */
  run?: string;
}

export type StackItem = { kind: "pane"; pane: PaneModel } | { kind: "error"; key: string; node: ReactNode };

// One formatter (toLocaleString() builds one per call: the top cost of 500 captions in the §14 metric 37 profile).
const NUMBER = new Intl.NumberFormat();
const fmt = (n: number) => NUMBER.format(n);
const rowsText = (n: number) => `${fmt(n)} ${n === 1 ? "row" : "rows"}`;

/** A pane's caption text: which set, its rows and its state; a pinned set of another run says where it is from. */
export function paneTitle(p: PaneModel): string {
  const rs = p.rs;
  const state = rs.interrupted ? " · stopped" : rs.truncated ? " · row limit" : rs.complete ? "" : " · streaming…";
  const from = p.current ? "" : `Pinned · ${p.run ?? "Older run"} · `;
  return `${from}Result set ${rs.index + 1} · ${rowsText(rs.rowCount)}${state}${p.current ? "" : " · read-only"}`;
}

interface PaneCallbacks {
  selectedKey?: string;
  /** Staged changes in the selected set: no other set can be selected until they are applied or discarded. */
  locked?: string;
  renderBody: (pane: PaneModel, selected: boolean) => ReactNode;
  onSelect: (pane: PaneModel) => void;
  /** The caption's buttons (pin, maximize, export); `gridShown`: the pane's body is drawn, not held back as a placeholder. */
  tools: (pane: PaneModel, gridShown: boolean) => ReactNode;
}

/**
 * Selecting a pane by pointer or keyboard focus. A locked panel keeps the selection: the other panes are dimmed, and
 * a click says why instead of switching. The collapse button acts on its pane without selecting it: selecting first
 * kept the pane open (the selected pane was never collapsed), so a click on it did nothing.
 */
function useSelectHandlers(p: PaneModel, selected: boolean, cb: PaneCallbacks) {
  const pick = (e: { target: EventTarget | null; preventDefault(): void; stopPropagation(): void }) => {
    if (!p.current || selected) return;
    if (e.target instanceof Element && e.target.closest("[data-q-pane-toggle]")) return;
    if (cb.locked) {
      e.preventDefault();
      e.stopPropagation();
      toast("info", cb.locked);
      return;
    }
    cb.onSelect(p);
  };
  return { onPointerDownCapture: pick, onFocusCapture: pick };
}

function Caption({ pane, selected, children, lead, title }: { pane: PaneModel; selected: boolean; children?: ReactNode; lead?: ReactNode; title?: ReactNode }) {
  return (
    <div
      className={`h-[24px] px-1.5 flex items-center gap-1.5 text-[11px] bg-panel border-b border-line shrink-0 min-w-0 ${selected ? "text-fg shadow-[inset_0_2px_0_var(--q-accent)]" : "text-muted"}`}
      data-q-pane-caption
    >
      {lead}
      {pane.pinned && <Icon name="pin" size={11} strokeWidth={2} className={pane.current ? "text-muted" : "text-accent"} />}
      {title ?? <span className={`truncate min-w-0 ${selected ? "font-semibold" : ""}`}>{paneTitle(pane)}</span>}
      <span className="flex-1" />
      {children}
    </div>
  );
}

/** Dims an unselectable pane while the panel is locked (the click itself is refused by the capture handler). */
function LockVeil({ why }: { why: string }) {
  return <div aria-hidden className="absolute inset-0 z-10 bg-bg/50 cursor-not-allowed" title={why} />;
}

/**
 * The splitter under a stacked pane: drag (the height follows the pointer on the element itself, so the grids do not
 * re-render per move; the new height is kept on release), double-click to fit the rows, arrows ±1 row, Home/End to
 * the limits, Enter to fit.
 */
function Splitter({ label, height, range, target, onChange, onFit }: {
  label: string; height: number; range: { min: number; max: number }; target: React.RefObject<HTMLDivElement | null>; onChange: (h: number) => void; onFit: () => void;
}) {
  const drag = useRef<{ y: number; h: number; now: number } | null>(null);
  const clamp = (h: number) => Math.round(Math.min(range.max, Math.max(range.min, h)));
  return (
    <div
      role="separator"
      aria-orientation="horizontal"
      aria-label={label}
      aria-valuemin={range.min}
      aria-valuemax={range.max}
      aria-valuenow={height}
      tabIndex={0}
      title="Drag to resize · double-click to fit the rows"
      className="h-[5px] shrink-0 cursor-row-resize border-b border-line hover:bg-accent/40 focus-visible:bg-accent/60 outline-none"
      data-q-pane-splitter
      onPointerDown={(e) => {
        e.currentTarget.setPointerCapture?.(e.pointerId);
        drag.current = { y: e.clientY, h: height, now: height };
      }}
      onPointerMove={(e) => {
        const d = drag.current;
        if (!d) return;
        d.now = clamp(d.h + e.clientY - d.y);
        if (target.current) target.current.style.height = `${d.now}px`;
      }}
      onPointerUp={() => {
        const d = drag.current;
        drag.current = null;
        if (d && d.now !== d.h) onChange(d.now);
      }}
      onDoubleClick={onFit}
      onKeyDown={(e) => {
        const step = heightStep();
        const to = e.key === "ArrowUp" ? height - step : e.key === "ArrowDown" ? height + step : e.key === "Home" ? range.min : e.key === "End" ? range.max : null;
        if (e.key === "Enter") {
          e.preventDefault();
          onFit();
        } else if (to != null) {
          e.preventDefault();
          onChange(clamp(to));
        }
      }}
    />
  );
}

interface StackPaneProps {
  pane: PaneModel; index: number; selected: boolean; mounted: boolean; avail: number; height?: number; collapsed: boolean;
  setHeight: (h: number | undefined) => void; setCollapsed: (c: boolean) => void; observe: (el: HTMLElement | null) => (() => void) | undefined; chart: boolean; cb: PaneCallbacks;
  /** What the caption shows of the set (rows and state): a pane re-renders when it changes. */
  stamp: string;
  /** The grid's row and header height (Settings → results grid font): a fitted pane takes a new size at once. */
  rowSize: string;
}

/**
 * A pane that is not selected re-renders only when what it shows changes (its set, rows, size, mount, lock): a pane
 * entering the view must not re-render the other 499. Its grid follows its rows by itself (it subscribes to the set).
 */
const samePane = (a: StackPaneProps, b: StackPaneProps) =>
  !a.selected && !b.selected && a.pane.key === b.pane.key && a.pane.rs === b.pane.rs && a.pane.pinned === b.pane.pinned && a.stamp === b.stamp &&
  a.index === b.index && a.mounted === b.mounted && a.avail === b.avail && a.height === b.height && a.collapsed === b.collapsed && a.chart === b.chart &&
  a.cb.locked === b.cb.locked && a.rowSize === b.rowSize;

/** A pane's caption, its splitter, and an error's line with its margins (InlineError), for the height of a pane that is not drawn. */
const CAPTION_PX = 24;
const SPLITTER_PX = 5;
const ERROR_PX = 34;
const paneFit = (rs: ArrowResultSet, avail: number, chart: boolean) => Math.max(fitHeight(rs.rowCount, avail), chart ? 240 : 0);

const StackPane = memo(function StackPane({ pane, index, selected, mounted, avail, height, collapsed, setHeight, setCollapsed, observe, chart, cb }: StackPaneProps) {
  const body = useRef<HTMLDivElement>(null);
  const handlers = useSelectHandlers(pane, selected, cb);
  const h = height ?? paneFit(pane.rs, avail, chart);
  const n = pane.rs.index + 1;
  // Staged edits live in the selected set's grid: it stays open until they are applied or discarded.
  const keepOpen = selected && !!cb.locked && !collapsed;
  return (
    <section
      ref={observe}
      role="group"
      aria-label={paneTitle(pane)}
      aria-current={selected || undefined}
      className={`flex flex-col min-w-0 ${index ? "border-t border-line" : ""}`}
      // Panes far from the view skip layout and paint (their size is reserved), so 500 sets lay out like the few in
      // view: laying out every pane was ~150 ms of a 500-set switch (CPU profile, §14 metric 37, 2026-11-14).
      style={{ contentVisibility: "auto", containIntrinsicSize: `auto ${CAPTION_PX + (collapsed ? 0 : h + SPLITTER_PX)}px` }}
      data-q-pane-key={pane.key}
      data-q-stack-key={pane.key}
      data-q-pane-selected={selected ? "" : undefined}
      {...handlers}
    >
      <Caption
        pane={pane}
        selected={selected}
        lead={
          <button
            type="button"
            className="q-icon-btn w-4 h-4 shrink-0 disabled:opacity-40 disabled:cursor-not-allowed disabled:hover:bg-transparent"
            aria-expanded={!collapsed}
            aria-label={`${collapsed ? "Expand" : "Collapse"} result set ${n}`}
            title={keepOpen ? "Apply or discard the staged changes first" : collapsed ? "Expand" : "Collapse"}
            disabled={keepOpen}
            data-q-pane-toggle
            onClick={() => setCollapsed(!collapsed)}
          >
            <Icon name="chevron" size={11} strokeWidth={2} className={collapsed ? "-rotate-90" : ""} />
          </button>
        }
      >
        {/* A collapsed pane is one line: its tools come with it when it opens (500 rows of buttons cost the switch). */}
        {!collapsed && cb.tools(pane, mounted)}
      </Caption>
      {!collapsed && (
        <>
          <div ref={body} className="relative flex min-h-0 shrink-0" style={{ height: h }} data-q-pane-body>
            {mounted ? cb.renderBody(pane, selected) : (
              <div className="flex-1 flex items-center justify-center text-muted text-[11px]" data-q-pane-placeholder>
                Result set {n} · {rowsText(pane.rs.rowCount)}
              </div>
            )}
            {cb.locked && !selected && pane.current && <LockVeil why={cb.locked} />}
          </div>
          <Splitter label={`Resize result set ${n}`} height={h} range={heightRange(avail)} target={body} onChange={setHeight} onFit={() => setHeight(undefined)} />
        </>
      )}
    </section>
  );
}, samePane);

/**
 * Stacked: every set of the run one under another in one scroll, its errors in place, pinned sets first. A grid's
 * height fits its rows (3 rows up to 60 % of the panel; its splitter changes it); sets after the 20th start collapsed;
 * only the panes near the view (and the selected one) hold a live grid. Selecting a set elsewhere (a chip,
 * Alt+PageDown) brings it into view; a run never scrolls the stack by itself. Above STACK_ALL items only the groups
 * near the view are drawn at all: 20,000 panes were 20,000 captions to build, observe and lay out (§14 metric 37).
 */
export function StackedSets({ items, chartKeys, ...cb }: PaneCallbacks & { items: StackItem[]; chartKeys: ReadonlySet<string> }) {
  const box = useRef<HTMLDivElement>(null);
  const [avail, setAvail] = useState(400);
  const [heights, setHeights] = useState<Record<string, number>>({});
  const [collapsed, setCollapsed] = useState<Record<string, boolean>>({});
  const [visible, setVisible] = useState<Set<string> | null>(null);
  const io = useRef<IntersectionObserver | null>(null);
  const seenPanes = useRef(new Set<string>());
  // The groups near the view, once their observer has reported; what a group's real height had more than its computed
  // one when it left (kept, so the scroll does not move when it is an empty box again).
  const [near, setNear] = useState<ReadonlySet<number> | null>(null);
  const seenGroups = useRef(new Set<number>());
  const groupEls = useRef<(HTMLDivElement | null)[]>([]);
  const extra = useRef(new Map<number, number>());
  const computed = useRef<number[]>([]);
  const [live, setLive] = useState<string[]>([]);
  const liveRef = useRef<string[]>([]);
  // A new grid row or header height re-fits every pane (fitHeight reads the grid font): a rare change, never a scroll.
  const rowSize = useGridFont((g) => `${g.metrics.row}|${g.metrics.headerRow}`);

  // The panel's height from the ResizeObserver's first report (after the browser's own layout): measuring it here
  // forced a synchronous layout of every pane, 150 ms of a 500-set switch (CPU profile, §14 metric 37, 2026-11-14).
  useEffect(() => {
    const el = box.current;
    if (!el) return;
    const measure = (h: number) => h > 0 && setAvail((a) => (Math.abs(a - h) > 1 ? Math.round(h) : a));
    if (typeof ResizeObserver === "undefined") {
      measure(el.clientHeight);
      return;
    }
    const ro = new ResizeObserver((entries) => measure(entries[0].contentRect.height));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  // Which panes are near the view: only entering and leaving re-render, never a scroll frame by itself.
  useEffect(() => {
    const root = box.current;
    if (!root || typeof IntersectionObserver === "undefined") return;
    const seen = seenPanes.current;
    const obs = new IntersectionObserver(
      (entries) => {
        let changed = false;
        for (const e of entries) {
          const k = (e.target as HTMLElement).dataset.qPaneKey;
          if (!k || e.isIntersecting === seen.has(k)) continue;
          if (e.isIntersecting) seen.add(k);
          else seen.delete(k);
          changed = true;
        }
        if (changed) setVisible(new Set(seen));
      },
      { root, rootMargin: "240px 0px" },
    );
    io.current = obs;
    root.querySelectorAll<HTMLElement>("[data-q-pane-key]").forEach((el) => obs.observe(el));
    return () => {
      obs.disconnect();
      io.current = null;
      seen.clear();
    };
  }, []);
  const observe = useCallback((el: HTMLElement | null) => {
    if (!el) return;
    io.current?.observe(el);
    return () => {
      io.current?.unobserve(el);
      seenPanes.current.delete(el.dataset.qPaneKey!);
    };
  }, []);

  // Which groups of a long stack are near the view: a far larger margin than the panes' own, and only 1/50 of the boxes.
  // Known before it is needed: a run that grows past STACK_ALL must not take away the panes on screen.
  const watched = items.length > STACK_ALL / 2;
  const groups = Math.ceil(items.length / STACK_GROUP);
  useEffect(() => {
    const root = box.current;
    if (!root || !watched || typeof IntersectionObserver === "undefined") return;
    const seen = seenGroups.current;
    const obs = new IntersectionObserver(
      (entries) => {
        for (const e of entries) {
          const g = Number((e.target as HTMLElement).dataset.qStackGroup);
          if (e.isIntersecting) seen.add(g);
          // Its height came with the report: no layout is forced for it.
          else if (seen.delete(g) && computed.current[g] !== undefined) extra.current.set(g, e.boundingClientRect.height - computed.current[g]);
        }
        // The group that holds the focus stays, however far it is scrolled away: the keys would be lost with it.
        const held = document.activeElement?.closest<HTMLElement>("[data-q-stack-group]");
        const next = new Set(seen);
        if (held && root.contains(held)) next.add(Number(held.dataset.qStackGroup));
        setNear((s) => (s && s.size === next.size && [...next].every((g) => s.has(g)) ? s : next));
      },
      { root, rootMargin: `${STACK_MARGIN_PX}px 0px` },
    );
    for (const el of groupEls.current) if (el) obs.observe(el);
    return () => obs.disconnect();
  }, [watched, groups]);

  // The selected item opens and comes into view when it changes (a chip, Alt+PageDown); nothing else scrolls the
  // stack. A set collapsed while selected stays collapsed until it is selected again.
  useEffect(() => {
    if (!cb.selectedKey) return;
    const k = cb.selectedKey;
    // Only a set that is collapsed costs a state change (a 500-set switch must not re-render for nothing).
    setCollapsed((s) => (s[k] ?? orderRef.current.indexOf(k) >= COLLAPSE_AFTER ? { ...s, [k]: false } : s));
    // Its group is drawn with the render that selected it.
    const at = selectedAt.current;
    groupEls.current[Math.floor(at / STACK_GROUP)]?.children[at % STACK_GROUP]?.scrollIntoView?.({ block: "nearest" });
  }, [cb.selectedKey]);

  const panes = items.filter((i): i is Extract<StackItem, { kind: "pane" }> => i.kind === "pane").map((i) => i.pane);
  const order = panes.map((p) => p.key);
  const orderRef = useRef(order);
  orderRef.current = order;
  const keep = new Set(cb.selectedKey && order.includes(cb.selectedKey) ? [cb.selectedKey] : []);
  // Grids coming into view mount one per frame (placeholders until then), so no frame builds several at once; the
  // selected one mounts at once. Grids leaving the window unmount at once.
  const target = [...mountedPanes(order, visible, keep)];
  const targetKey = target.join("|");
  useEffect(() => {
    const want = targetKey ? targetKey.split("|") : [];
    let id = 0;
    const step = () => {
      const cur = liveRef.current;
      const kept = cur.filter((k) => want.includes(k));
      const missing = want.filter((k) => !kept.includes(k));
      const next = missing.length ? [...kept, missing[0]] : kept;
      if (next.length !== cur.length || missing.length) {
        liveRef.current = next;
        setLive(next);
      }
      if (missing.length > 1) id = requestAnimationFrame(step);
    };
    step();
    return () => cancelAnimationFrame(id);
  }, [targetKey]);
  const mounted = new Set([...live.filter((k) => target.includes(k)), ...keep]);
  const at = cb.selectedKey === undefined ? -1 : items.findIndex((i) => (i.kind === "error" ? i.key : i.pane.key) === cb.selectedKey);
  const selectedAt = useRef(at);
  selectedAt.current = at;
  const drawn = drawnGroups(items.length, near, at < 0 ? [] : [Math.floor(at / STACK_GROUP)]);
  const isCollapsed = (key: string, i: number) => collapsed[key] ?? i >= COLLAPSE_AFTER;
  /** How high a group's items are, `n` panes before it. */
  const groupHeight = (from: number, n: number) => {
    let px = 0;
    for (const it of items.slice(from, from + STACK_GROUP)) {
      if (it.kind === "error") {
        px += ERROR_PX;
        continue;
      }
      const k = it.pane.key;
      px += CAPTION_PX + (n ? 1 : 0) + (isCollapsed(k, n) ? 0 : (heights[k] ?? paneFit(it.pane.rs, avail, chartKeys.has(k))) + SPLITTER_PX);
      n++;
    }
    return px;
  };
  let n = 0;

  return (
    <div ref={box} className="flex-1 min-h-0 min-w-0 overflow-y-auto overflow-x-hidden" role="group" aria-label={`Result sets, ${panes.length}, stacked`} data-q-layout="stacked">
      {Array.from({ length: groups }, (_, g) => {
        const from = g * STACK_GROUP;
        const part = items.slice(from, from + STACK_GROUP);
        const px = watched ? groupHeight(from, n) : 0;
        computed.current[g] = px;
        const show = drawn.has(g);
        if (!show) for (const it of part) if (it.kind === "pane") n++;
        return (
          <div key={g} ref={(el) => void (groupEls.current[g] = el)} data-q-stack-group={g} style={show ? undefined : { height: Math.max(0, px + (extra.current.get(g) ?? 0)) }}>
            {show && part.map((it) => {
              if (it.kind === "error") return <div key={it.key} data-q-stack-key={it.key}>{it.node}</div>;
              const p = it.pane;
              const i = n++;
              const selected = p.key === cb.selectedKey;
              return (
                <StackPane
                  key={p.key}
                  pane={p}
                  index={i}
                  selected={selected}
                  mounted={mounted.has(p.key)}
                  avail={avail}
                  height={heights[p.key]}
                  collapsed={isCollapsed(p.key, i)}
                  setHeight={(h) => setHeights((s) => {
                    const next = { ...s };
                    if (h === undefined) delete next[p.key];
                    else next[p.key] = h;
                    return next;
                  })}
                  setCollapsed={(c) => setCollapsed((s) => ({ ...s, [p.key]: c }))}
                  observe={observe}
                  chart={chartKeys.has(p.key)}
                  cb={cb}
                  stamp={`${p.rs.rowCount}|${p.rs.complete}|${p.rs.truncated}|${p.rs.interrupted}`}
                  rowSize={rowSize}
                />
              );
            })}
          </div>
        );
      })}
    </div>
  );
}

/** The set's number on a side pane's caption, so the columns read as different sets at a glance. */
function SetBadge({ pane, selected }: { pane: PaneModel; selected: boolean }) {
  return (
    <span
      aria-hidden
      className={`min-w-[18px] h-[16px] px-1 rounded text-[10px] font-semibold tabular-nums flex items-center justify-center shrink-0 ${selected ? "bg-accent-solid text-accent-fg" : "bg-hover text-muted"}`}
      data-q-pane-badge
    >
      {pane.rs.index + 1}
    </span>
  );
}

/**
 * A side pane is a card of its own (border, gutter around it), and the selected one's border is the accent: with
 * only a hairline between them, two grids read as one wide table.
 */
function SidePane({ pane, selected, picker, cb }: { pane: PaneModel; selected: boolean; picker?: ReactNode; cb: PaneCallbacks }) {
  const handlers = useSelectHandlers(pane, selected, cb);
  return (
    <section
      role="group"
      aria-label={paneTitle(pane)}
      aria-current={selected || undefined}
      className={`flex-1 basis-0 min-w-[280px] flex flex-col min-h-0 rounded-[3px] border overflow-hidden bg-bg ${selected ? "border-accent" : "border-line-strong"}`}
      data-q-pane-key={pane.key}
      data-q-pane-selected={selected ? "" : undefined}
      {...handlers}
    >
      <Caption pane={pane} selected={selected} title={picker} lead={<SetBadge pane={pane} selected={selected} />}>{cb.tools(pane, true)}</Caption>
      <div className="flex-1 min-h-0 relative flex" data-q-pane-body>
        {cb.renderBody(pane, selected)}
        {cb.locked && !selected && pane.current && <LockVeil why={cb.locked} />}
      </div>
    </section>
  );
}

/**
 * Side by side: up to three sets in equal columns (pinned sets first); each column of the shown run picks its set from
 * the caption's menu. Columns keep 280 px at least: a narrower panel scrolls them sideways (and below 760 px the panel
 * shows Stacked instead).
 */
export function SideSets({ columns, picker, ...cb }: PaneCallbacks & { columns: PaneModel[]; picker: (pane: PaneModel, slot: number) => ReactNode }) {
  let slot = 0;
  return (
    <div className="flex-1 min-h-0 min-w-0 flex gap-1.5 p-1.5 bg-panel-2 overflow-x-auto" role="group" aria-label={`Result sets side by side, ${columns.length}`} data-q-layout="side">
      {columns.map((p) => (
        <SidePane key={p.key} pane={p} selected={p.key === cb.selectedKey} picker={p.current ? picker(p, slot++) : undefined} cb={cb} />
      ))}
    </div>
  );
}
