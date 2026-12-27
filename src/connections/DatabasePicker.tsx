import { useEffect, useId, useLayoutEffect, useRef, useState, type InputHTMLAttributes, type KeyboardEvent, type Ref } from "react";
import { createPortal } from "react-dom";
import { Icon } from "../app/icons";
import type { DatabaseInfo } from "../ipc/contract";

/** What a test listed for the Database field: the names (possibly none) and why the list is missing or shortened. */
export type DatabaseChoices = { items: DatabaseInfo[]; note: string | null };

/** A state worth showing next to a name (anything but online). */
function shownState(d: DatabaseInfo): string | null {
  const s = (d.state ?? "").trim();
  return s && s.toUpperCase() !== "ONLINE" ? s : null;
}

/** The names that match the search, the user's databases before the server's own. */
export function databaseMatches(items: DatabaseInfo[], query: string): DatabaseInfo[] {
  const q = query.trim().toLowerCase();
  const hit = q ? items.filter((d) => d.name.toLowerCase().includes(q)) : items;
  return [...hit.filter((d) => !d.isSystem), ...hit.filter((d) => d.isSystem)];
}

/** The listed name that the field's text means: itself, or on a server that ignores case the only one that differs in case. */
export function listedName(items: DatabaseInfo[], value: string, ignoreCase = false): string | undefined {
  if (!value) return undefined;
  if (items.some((d) => d.name === value)) return value;
  const same = ignoreCase ? items.filter((d) => d.name.toLowerCase() === value.toLowerCase()) : [];
  return same.length === 1 ? same[0].name : undefined;
}

/**
 * The profile editor's Database field: a text box (a combobox once a test listed the server's databases) with a button at
 * its end. Test connection only loads the list; it opens when the user clicks the field (or presses ↓ in it), or from
 * the button, which runs the test first when there is no list yet. Focus stays in the field: typing filters the list
 * and is the name, ↑↓ and Enter pick one, Escape closes the list. A name that is not listed (no permission to see it,
 * made later) can always be typed. Escape and Enter are left to the list while it is open (see Modal).
 */
export function DatabaseField({ inputProps, value, onType, noun = "database", ignoreCase, choices, loading, unavailable, open, onOpenChange, onLoad, onPick }: {
  /** The text box's own attributes (id, ref, class, placeholder, aria-describedby, …); value and onChange come from here. */
  inputProps: InputHTMLAttributes<HTMLInputElement> & { ref?: Ref<HTMLInputElement> };
  value: string;
  onType: (value: string) => void;
  /** What the engine calls it (EngineTraits.databaseNoun). */
  noun?: "database" | "keyspace";
  /** The server takes a database name in any case. */
  ignoreCase?: boolean;
  /** The list from the last test of this server, sign-in and encryption; null before one. */
  choices: DatabaseChoices | null;
  /** A test is running. */
  loading: boolean;
  /** Why this engine has no list (one database per connection): the button says so and does nothing. */
  unavailable?: string;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** Runs Test connection with the list. */
  onLoad: () => void;
  onPick: (name: string) => void;
}) {
  // What the user typed since the list opened (null: nothing yet, every name shows).
  const [query, setQuery] = useState<string | null>(null);
  const [active, setActive] = useState(0);
  const [pos, setPos] = useState<{ left: number; width: number; top?: number; bottom?: number; maxHeight?: number }>({ left: 0, width: 0 });
  const box = useRef<HTMLSpanElement>(null);
  const field = useRef<HTMLInputElement | null>(null);
  const pop = useRef<HTMLDivElement>(null);
  const id = useId();
  const listId = `${id}-list`;
  const items = choices?.items ?? [];
  const combobox = !unavailable;
  const shown = combobox && open && !!choices;
  // Filtered only while open (the editor renders on every keystroke in any field).
  const list = shown ? databaseMatches(items, query ?? "") : [];
  const current = shown ? listedName(items, value, ignoreCase) : undefined;
  // Each name's place in the list (names are unique), for its option id and the active row.
  const indexOf = new Map(list.map((d, i) => [d, i]));
  const optionId = (i: number) => `${id}-opt-${i}`;

  // Placed and reset each time it opens, whoever opened it; focus goes to (or stays in) the field.
  useLayoutEffect(() => {
    if (!shown) return;
    const r = box.current?.getBoundingClientRect();
    if (r) {
      const h = Math.min(items.length * 30 + 80, 320);
      const below = window.innerHeight - r.bottom;
      const above = below < h + 8 && r.top > below;
      // Never past the window: the list scrolls inside what is left above or below the field.
      const maxHeight = Math.max(96, (above ? r.top : below) - 12);
      setPos(above ? { left: r.left, width: r.width, bottom: window.innerHeight - r.top + 4, maxHeight } : { left: r.left, width: r.width, top: r.bottom + 4, maxHeight });
    }
    setQuery(null);
    setActive(Math.max(0, databaseMatches(items, "").findIndex((d) => d.name === current)));
    if (document.activeElement !== field.current) field.current?.focus();
  }, [shown]); // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    if (!shown) return;
    const away = (e: Event) => {
      if (!box.current?.contains(e.target as Node) && !pop.current?.contains(e.target as Node)) onOpenChange(false);
    };
    const resize = () => onOpenChange(false);
    window.addEventListener("mousedown", away, true);
    window.addEventListener("scroll", away, true);
    window.addEventListener("resize", resize);
    return () => {
      window.removeEventListener("mousedown", away, true);
      window.removeEventListener("scroll", away, true);
      window.removeEventListener("resize", resize);
    };
  }, [shown, onOpenChange]);

  const activeName = list[active]?.name;
  useEffect(() => {
    if (shown && activeName != null) document.getElementById(optionId(active))?.scrollIntoView?.({ block: "nearest" });
  }, [shown, activeName]); // eslint-disable-line react-hooks/exhaustive-deps

  const show = () => {
    if (choices) onOpenChange(true);
  };
  const close = () => {
    onOpenChange(false);
    field.current?.focus();
  };
  const choose = (name: string) => {
    onPick(name);
    close();
  };
  const onButton = () => {
    if (unavailable || loading) return;
    if (!choices) onLoad();
    else if (shown) close();
    else {
      field.current?.focus();
      show();
    }
  };
  const onFieldKey = (e: KeyboardEvent<HTMLInputElement>) => {
    if (!shown) {
      if (e.key === "ArrowDown" && choices?.items.length) {
        e.preventDefault();
        show();
      }
      return;
    }
    const move = (to: number) => {
      e.preventDefault();
      setActive(Math.min(list.length - 1, Math.max(0, to)));
    };
    if (e.key === "ArrowDown") move(active + 1);
    else if (e.key === "ArrowUp") move(active - 1);
    else if (e.key === "Enter") {
      e.preventDefault();
      if (list[active]) choose(list[active].name);
      else close();
    } else if (e.key === "Escape") {
      e.preventDefault();
      close();
    } else if (e.key === "Tab") onOpenChange(false);
  };

  const label = unavailable
    ? unavailable
    : loading
      ? `Listing the server's ${noun}s…`
      : !choices
        ? `List this server's ${noun}s (runs Test connection)`
        : items.length
          ? `Choose from ${items.length} ${noun}${items.length === 1 ? "" : "s"}`
          : `No ${noun}s were listed`;
  const groups = [
    { key: "user", title: noun === "keyspace" ? "Keyspaces" : "Databases", rows: list.filter((d) => !d.isSystem) },
    { key: "system", title: `System ${noun}s`, rows: list.filter((d) => d.isSystem) },
  ].filter((g) => g.rows.length);
  const { ref: inputRef, style, ...rest } = inputProps;
  const setField = (el: HTMLInputElement | null) => {
    field.current = el;
    if (typeof inputRef === "function") inputRef(el);
    else if (inputRef) (inputRef as { current: HTMLInputElement | null }).current = el;
  };

  return (
    <span ref={box} className="relative block">
      <input
        {...rest}
        ref={setField}
        style={{ ...style, paddingRight: 34 }}
        value={value}
        autoComplete="off"
        spellCheck={false}
        onChange={(e) => {
          onType(e.target.value);
          if (shown) {
            setQuery(e.target.value);
            setActive(0);
          }
        }}
        {...(combobox
          ? {
            role: "combobox",
            "aria-autocomplete": "list" as const,
            "aria-haspopup": "listbox" as const,
            "aria-expanded": shown,
            "aria-controls": shown ? listId : undefined,
            "aria-activedescendant": shown && list[active] ? optionId(active) : undefined,
            // Enter picks from the open list; closed, it saves the dialog as in any other field.
            "data-no-enter-save": shown || undefined,
            onClick: () => {
              if (!shown && choices?.items.length) show();
            },
            onKeyDown: onFieldKey,
          }
          : {})}
      />
      <button
        type="button"
        className={`q-icon-btn absolute right-1 top-1/2 -translate-y-1/2 w-7 h-6 ${unavailable ? "opacity-50 cursor-not-allowed" : choices?.items.length ? "text-accent" : ""}`}
        aria-label={label}
        title={label}
        // A button that can never open a list (Oracle) claims no popup.
        aria-haspopup={unavailable ? undefined : "listbox"}
        aria-expanded={unavailable ? undefined : shown}
        aria-controls={shown ? listId : undefined}
        aria-disabled={unavailable || loading ? true : undefined}
        aria-busy={loading || undefined}
        tabIndex={unavailable ? -1 : undefined}
        data-layout-adornment
        data-q-db-picker
        // Focus stays in the field (where the list is searched and the name is typed).
        onMouseDown={(e) => e.preventDefault()}
        onClick={onButton}
      >
        {loading ? <Icon name="spinner" size={14} className="q-spin" /> : <Icon name="database" size={15} strokeWidth={1.9} />}
      </button>
      {/* Drawn at the dialog box (still inside the aria-modal dialog for screen readers), not in the field's section: an
          animated section of the editor (q-profile-reveal keeps its transform) would make a fixed popup inside it relative
          to that section and clip it under the dialog body's overflow. The box keeps no transform once it has opened. */}
      {shown && createPortal(
        <div
          ref={pop} className="q-popover-in fixed z-50 rounded-md border border-line bg-panel shadow-xl p-1.5 flex flex-col gap-1" style={pos} data-q-db-list
          // A click on a heading, the padding or a note keeps focus in the field (Escape and Enter stay the list's).
          onMouseDown={(e) => e.preventDefault()}
        >
          {items.length > 0 ? (
            <ul id={listId} role="listbox" aria-label={noun === "keyspace" ? "Keyspaces on this server" : "Databases on this server"} className="min-h-0 max-h-[240px] overflow-auto">
              {groups.map((g) => (
                <li key={g.key} role="group" aria-labelledby={`${id}-g-${g.key}`}>
                  <div id={`${id}-g-${g.key}`} role="presentation" className="px-2.5 pt-1.5 pb-0.5 text-[11px] font-semibold tracking-wider uppercase text-muted">{g.title}</div>
                  <ul role="presentation">
                    {g.rows.map((d) => {
                      const i = indexOf.get(d)!;
                      const state = shownState(d);
                      return (
                        <li
                          key={d.name}
                          id={optionId(i)}
                          role="option"
                          aria-selected={i === active}
                          onMouseEnter={() => setActive(i)}
                          onMouseDown={(ev) => ev.preventDefault()}
                          onClick={() => choose(d.name)}
                          className={`flex items-center gap-2 min-h-[28px] px-2.5 rounded text-[12px] cursor-pointer text-fg ${i === active ? "bg-hover" : ""}`}
                        >
                          <span className="flex-1 min-w-0 truncate q-mono" title={d.name}>{d.name}</span>
                          {state && <span className="shrink-0 text-[11px] text-muted">{state.toLowerCase()}</span>}
                          {d.name === current && <span className="shrink-0 text-accent" aria-hidden>✓</span>}
                        </li>
                      );
                    })}
                  </ul>
                </li>
              ))}
              {!list.length && <li role="presentation" className="px-2.5 py-2 text-[12px] text-muted">No listed {noun} matches “{query}”. Keep it to use it anyway.</li>}
            </ul>
          ) : (
            <p id={listId} className="px-2.5 py-2 text-[12px] text-muted">{choices?.note ?? `The server listed no ${noun}s you can open. Type the name instead.`}</p>
          )}
          {items.length > 0 && choices?.note && <p className="px-2.5 pt-1 pb-0.5 text-[11px] text-muted leading-snug border-t border-line">{choices.note}</p>}
        </div>,
        box.current?.closest("[data-q-modal-box]") ?? document.body,
      )}
    </span>
  );
}
