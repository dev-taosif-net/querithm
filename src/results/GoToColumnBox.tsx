// Go to column (Ctrl+G, §12): a combobox over the shown result set's column names, and the footer readout that opens
// it. The readout follows the grid's scroll without a React render: it writes its own text node.
import { useEffect, useId, useLayoutEffect, useRef, useState, type RefObject } from "react";
import { createPortal } from "react-dom";
import type { ColumnModel } from "./model";
import { useDismiss } from "../app/dismiss";
import { announce } from "../store/announce";
import { columnDetail, matchColumns, readoutText, type VisibleColumnsStore } from "./goToColumn";

const NUMBER = new Intl.NumberFormat("en-US");

/** How the box closed: Esc (focus goes back), Tab (focus goes to the grid) or a press elsewhere (focus stays there). */
export type GotoClose = "back" | "grid" | "stay";

/** Options the list renders at most; more say how many are left (typing narrows them). */
export const MAX_OPTIONS = 200;

/** The popover's place: under its anchor, or over it when the panel is too low for the list to fit below. */
function place(anchor: HTMLElement | null, width: number): { left: number; top?: number; bottom?: number; maxHeight: number } {
  const r = anchor?.getBoundingClientRect();
  if (!r) return { left: 8, top: 8, maxHeight: 320 };
  // No button to open next to (edit mode replaces the tools, the footer shows the edit counts): the panel's top right.
  if (anchor?.hasAttribute("data-q-results")) {
    return { left: Math.max(4, r.right - width - 8), top: r.top + 30, maxHeight: Math.max(120, Math.min(360, r.bottom - r.top - 40)) };
  }
  const left = Math.max(4, Math.min(r.left, window.innerWidth - width - 4));
  const below = window.innerHeight - r.bottom - 6;
  const above = r.top - 6;
  return below < 220 && above > below
    ? { left, bottom: window.innerHeight - r.top + 2, maxHeight: Math.min(360, above) }
    : { left, top: r.bottom + 2, maxHeight: Math.min(360, below) };
}

/**
 * The Go to column box: an ARIA 1.2 combobox (one tab stop, `aria-activedescendant`) over a listbox of the columns.
 * ↑/↓/Home/End move, Enter goes, Esc closes (focus goes back where it came from). Portaled: the tools row clips.
 */
export function GoToColumnPopover({ columns, anchor, inside, onPick, onClose }: {
  columns: readonly ColumnModel[];
  /** The element the box opens next to (the tools button, else the footer readout, else the panel). */
  anchor: HTMLElement | null;
  /** Elements whose presses do not close the box (the buttons that toggle it). */
  inside: RefObject<HTMLElement | null>[];
  onPick: (col: number) => void;
  onClose: (how: GotoClose) => void;
}) {
  const [q, setQ] = useState("");
  const [active, setActive] = useState(0);
  const pop = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const id = useId();
  const listId = `${id}-list`;
  const optId = (k: number) => `${id}-opt-${k}`;
  const WIDTH = 400;
  const [pos, setPos] = useState(() => place(anchor, WIDTH));
  useLayoutEffect(() => setPos(place(anchor, WIDTH)), [anchor]);
  // A click on a cell asks for the grid's focus in the next frame (Glide's focus()). With the box opened in between
  // (Ctrl+G right after the click), that frame takes the focus from it: until the frame is over, the box takes it back.
  const opening = useRef(true);
  useEffect(() => {
    input.current?.focus();
    const frame = requestAnimationFrame(() => (opening.current = false));
    return () => cancelAnimationFrame(frame);
  }, []);
  useDismiss(true, [pop, ...inside], () => onClose("stay"), () => {
    onClose("back");
    return true;
  });

  const matches = matchColumns(columns, q);
  const shown = Math.min(matches.length, MAX_OPTIONS);
  const total = columns.length;
  const cur = Math.min(active, Math.max(0, shown - 1));
  const needleLen = q.trim().length;

  // The match count is read politely when the text changes (the app's one status region, no live region of its own).
  const typed = useRef(false);
  useEffect(() => {
    if (!typed.current) return;
    announce(matches.length ? `${NUMBER.format(matches.length)} of ${NUMBER.format(total)} columns match` : "No column matches");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [q]);

  useLayoutEffect(() => {
    document.getElementById(optId(cur))?.scrollIntoView?.({ block: "nearest" });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [cur, q]);

  const pick = (k: number) => {
    const m = matches[k];
    if (m) onPick(m.col);
  };

  return createPortal(
    <div
      ref={pop}
      role="dialog"
      aria-label="Go to column"
      className="q-popover-in fixed z-50 bg-raised border border-line rounded shadow-xl flex flex-col text-[12px]"
      style={{ ...pos, width: WIDTH, maxWidth: "calc(100vw - 8px)" }}
      data-q-goto-column-box
      onBlur={(e) => {
        const next = e.relatedTarget as Node | null;
        // Focus moving to the box's own toggles (the tools button, the readout) is not "elsewhere": their click closes
        // the box. Closing here first would let that click open it again (WebView2 focuses a button on mousedown).
        if (!next || pop.current?.contains(next) || inside.some((r) => r.current?.contains(next))) return;
        // A press outside has closed the box already (useDismiss), so in its first frame this is no wish to leave it.
        if (opening.current) queueMicrotask(() => input.current?.focus());
        else onClose("stay");
      }}
    >
      <input
        ref={input}
        className="q-input h-[24px] m-1.5"
        role="combobox"
        aria-label="Go to column"
        aria-expanded={matches.length > 0}
        aria-controls={listId}
        aria-autocomplete="list"
        aria-activedescendant={matches.length ? optId(cur) : undefined}
        placeholder={`Find one of ${NUMBER.format(total)} columns…`}
        spellCheck={false}
        autoComplete="off"
        value={q}
        onChange={(e) => {
          typed.current = true;
          setQ(e.target.value);
          setActive(0);
        }}
        onKeyDown={(e) => {
          let next: number | null = null;
          if (e.key === "ArrowDown") next = Math.min(shown - 1, cur + 1);
          else if (e.key === "ArrowUp") next = Math.max(0, cur - 1);
          else if (e.key === "Home") next = 0;
          else if (e.key === "End") next = Math.max(0, shown - 1);
          else if (e.key === "Tab") {
            // The box has one tab stop: Tab leaves it for the grid, never for whatever follows the portal (the page).
            e.preventDefault();
            onClose("grid");
            return;
          } else if (e.key === "Enter") {
            e.preventDefault();
            pick(cur);
            return;
          } else return;
          e.preventDefault();
          setActive(next);
        }}
      />
      <div id={listId} role="listbox" aria-label="Columns" className="overflow-y-auto py-0.5 border-t border-line min-h-0">
        {matches.slice(0, MAX_OPTIONS).map((m, k) => {
          const c = columns[m.col];
          const detail = columnDetail(c);
          const position = `col ${NUMBER.format(m.col + 1)} of ${NUMBER.format(total)}`;
          return (
            <div
              key={m.col}
              id={optId(k)}
              role="option"
              aria-selected={k === cur}
              aria-label={`${c.name}, ${detail}, column ${NUMBER.format(m.col + 1)} of ${NUMBER.format(total)}`}
              className={`mx-1 px-2 h-[24px] rounded flex items-center gap-2 cursor-default ${k === cur ? "bg-overlay-sel q-hl" : "hover:bg-hover"}`}
              onMouseDown={(e) => {
                if (e.button !== 0) return;
                e.preventDefault();
                pick(k);
              }}
              onMouseMove={() => k !== cur && setActive(k)}
              data-q-goto-option={m.col}
            >
              <span className="q-mono text-fg truncate min-w-0 shrink">
                {m.at >= 0 && needleLen ? (
                  <>
                    {c.name.slice(0, m.at)}
                    {/* --q-accent on the selected row's fill is under 4.5:1 in every App Theme: the match there is the
                        text color, bold and underlined (contrast.test.ts). */}
                    <b className={k === cur ? "text-fg font-bold underline" : "text-accent font-bold"}>{c.name.slice(m.at, m.at + needleLen)}</b>
                    {c.name.slice(m.at + needleLen)}
                  </>
                ) : c.name}
              </span>
              <span className="text-muted truncate min-w-0 shrink-[2]">{detail}</span>
              <span className="ml-auto text-muted shrink-0 tabular-nums">{position}</span>
            </div>
          );
        })}
        {!matches.length && <div className="px-3 py-1.5 text-muted">No column matches</div>}
        {matches.length > MAX_OPTIONS && (
          <div className="px-3 py-1.5 text-muted" data-q-goto-more>
            {NUMBER.format(matches.length - MAX_OPTIONS)} more — keep typing
          </div>
        )}
      </div>
      <div className="px-2.5 h-[22px] border-t border-line flex items-center gap-2 text-[11px] text-muted shrink-0">
        <span>{q.trim() ? `${NUMBER.format(matches.length)} of ${NUMBER.format(total)} columns match` : `${NUMBER.format(total)} columns`}</span>
        <span aria-hidden className="ml-auto">↑↓ choose · Enter go · Esc close</span>
      </div>
    </div>,
    document.body,
  );
}

/**
 * The footer's "Cols a–b of N": first to last fully visible column of the shown grid, a button that opens Go to column.
 * It listens to the grid's store and writes its own text node (at most once a frame), so scrolling never renders React.
 * Not a live region: it changes on every scroll step.
 */
export function ColumnReadout({ store, owner, total, open, onOpen, keys, buttonRef }: {
  store: VisibleColumnsStore;
  /** The shown result set: a value the store holds for another set is not shown. */
  owner: object;
  total: number;
  open: boolean;
  onOpen: () => void;
  keys?: string;
  buttonRef: RefObject<HTMLButtonElement | null>;
}) {
  const text = useRef<HTMLSpanElement>(null);
  useLayoutEffect(() => {
    let frame = 0;
    const write = () => {
      frame = 0;
      const v = store.get();
      const t = readoutText(total, v && v.owner === owner ? v : null);
      if (text.current && text.current.textContent !== t) text.current.textContent = t;
    };
    write();
    const off = store.subscribe(() => {
      if (!frame) frame = requestAnimationFrame(write);
    });
    return () => {
      off();
      if (frame) cancelAnimationFrame(frame);
    };
  }, [store, owner, total]);
  return (
    <button
      ref={buttonRef}
      type="button"
      className="hover:text-fg hover:underline shrink-0 tabular-nums"
      aria-haspopup="dialog"
      aria-expanded={open}
      title={`Go to column${keys ? ` (${keys})` : ""}`}
      onClick={onOpen}
      data-q-column-readout
    >
      <span ref={text} />
    </button>
  );
}
