// Settings → Appearance → Editor font / Results grid font → Font (docs/plans/font-picker.md §5). A select-only combobox
// (WAI-ARIA APG pattern: focus stays on the combobox, the active option is aria-activedescendant), each option drawn in
// its own face. Fonts that are not on this computer show "— not installed" and cannot be chosen; that is checked when
// the list opens, never at start. "Other installed font…" shows a field for a typed family name, which is stored only
// once it is a valid name (and, for the grid, a monospace one). The grid's picker has "Use the editor font" above it.
import { useEffect, useRef, useState, type KeyboardEvent, type Ref } from "react";
import { useShallow } from "zustand/react/shallow";
import { Icon } from "../app/icons";
import { useSettings, type Settings } from "../store/settings";
import { FONT_NAME_MAX, isMonospace, MONO_PRESETS, monoPreset, monoStack, sanitizeFontFamily } from "../theme/fonts";
import { forgetFontChecks, presetAvailable } from "./fontSettings";

type Surface = "editor" | "grid";
const FAMILY_KEY = { editor: "editorFontFamily", grid: "gridFontFamily" } as const;
const CUSTOM_KEY = { editor: "editorFontCustom", grid: "gridFontCustom" } as const;

/** The sample every option is drawn with: letters that are easy to mix up in a poor monospace font. */
export const FONT_SAMPLE = "SELECT 0Oo 1lI";

interface Option {
  value: string;
  label: string;
  /** The stack the option's sample is drawn in (none for "Other installed font…" with no name yet). */
  stack: string | null;
  missing: boolean;
}

const nameProblem = (raw: string, surface: Surface): string | null => {
  const t = raw.trim();
  if (!t) return "Type the name of a font installed on this computer.";
  const name = sanitizeFontFamily(t);
  if (!name) return `Use letters, digits, spaces and . _ - + & ' only, at most ${FONT_NAME_MAX} characters, and not a generic name such as monospace.`;
  // Only a proportional font the canvas can measure is refused: a font that is not installed measures as the fallback.
  if (surface === "grid" && isMonospace(name) === false) return `${name} is not a monospace font. The results grid needs one whose letters all have the same width.`;
  return null;
};

export function FontPicker({
  surface, id, labelledBy, describedBy, disabledWhy,
}: { surface: Surface; id: string; labelledBy: string; describedBy: string; disabledWhy: string | null }) {
  const s = useSettings(
    useShallow((x: Settings) => ({ family: x[FAMILY_KEY[surface]], custom: x[CUSTOM_KEY[surface]], editorFamily: x.editorFontFamily, editorCustom: x.editorFontCustom })),
  );
  const set = (patch: Partial<Settings>) => useSettings.getState().set(patch);
  const following = surface === "grid" && s.family === "editor";
  // While the grid follows the editor, its picker shows the editor's font (inactive).
  const shownId = following ? s.editorFamily : s.family;
  const shownCustom = following ? s.editorCustom : s.custom;
  // The last font the grid had of its own while this picker is shown, so unticking "Use the editor font" brings it back.
  const lastGridFont = useRef<{ id: string; custom: string } | null>(null);
  useEffect(() => {
    if (surface === "grid" && !following) lastGridFont.current = { id: s.family, custom: s.custom };
  }, [surface, following, s.family, s.custom]);
  const [wantCustom, setWantCustom] = useState(false);
  const fieldRef = useRef<HTMLInputElement>(null);
  const showField = !following && (s.family === "custom" || wantCustom);
  const fieldId = `${id}-custom`;

  const pick = (v: string) => {
    if (v === "custom") {
      setWantCustom(true);
      if (sanitizeFontFamily(s.custom)) set({ [FAMILY_KEY[surface]]: "custom" } as Partial<Settings>);
      requestAnimationFrame(() => fieldRef.current?.focus());
      return;
    }
    setWantCustom(false);
    set({ [FAMILY_KEY[surface]]: v } as Partial<Settings>);
  };

  const follow = (on: boolean) => {
    if (on) return set({ gridFontFamily: "editor" });
    // Off: the grid's own last font, else the editor's (so nothing visibly changes), else the default.
    const from = lastGridFont.current ?? { id: s.editorFamily, custom: s.editorCustom };
    const ok = from.id !== "custom" || (sanitizeFontFamily(from.custom) && isMonospace(sanitizeFontFamily(from.custom)) !== false);
    set(ok ? { gridFontFamily: from.id, gridFontCustom: from.id === "custom" ? from.custom : s.custom } : { gridFontFamily: MONO_PRESETS[0].id });
  };

  return (
    <div className="flex flex-col items-end gap-1.5">
      {surface === "grid" && (
        <label className="inline-flex items-center gap-1.5 h-6 text-[12px] text-fg">
          <input type="checkbox" checked={following} aria-describedby={describedBy} onChange={(e) => follow(e.target.checked)} />
          Use the editor font
        </label>
      )}
      <FontCombobox
        id={id}
        value={shownId}
        custom={shownCustom}
        labelledBy={labelledBy}
        describedBy={describedBy}
        disabled={!!disabledWhy}
        onPick={pick}
      />
      {showField && (
        <CustomFontField
          ref={fieldRef}
          id={fieldId}
          surface={surface}
          value={s.custom}
          describedBy={describedBy}
          onCommit={(name) => set({ [FAMILY_KEY[surface]]: "custom", [CUSTOM_KEY[surface]]: name } as Partial<Settings>)}
        />
      )}
    </div>
  );
}

function optionsFor(custom: string, checks: Record<string, boolean | null> | null): Option[] {
  return MONO_PRESETS.map((p) => {
    const name = p.id === "custom" ? sanitizeFontFamily(custom) : "";
    return {
      value: p.id,
      label: p.label,
      stack: p.id === "custom" ? (name ? monoStack("custom", name) : null) : monoStack(p.id),
      // "Other installed font…" stays choosable: its field is where a missing name gets fixed.
      missing: p.id !== "custom" && checks?.[p.id] === false,
    };
  });
}

/** The select-only combobox. Focus never leaves it; arrow keys move the active option, Enter or Space chooses it. */
export function FontCombobox({
  id, value, custom, labelledBy, describedBy, disabled, onPick,
}: { id: string; value: string; custom: string; labelledBy: string; describedBy: string; disabled: boolean; onPick: (v: string) => void }) {
  const [open, setOpen] = useState(false);
  // Installed-or-not, read when the list opens (never at start): null until then.
  const [checks, setChecks] = useState<Record<string, boolean | null> | null>(null);
  const options = optionsFor(custom, checks);
  const current = Math.max(0, options.findIndex((o) => o.value === monoPreset(value).id));
  const [active, setActive] = useState(current);
  const typed = useRef({ text: "", at: 0 });
  const listId = `${id}-list`;
  const optId = (i: number) => `${id}-opt-${i}`;

  const enabled = (i: number) => !options[i]?.missing;
  const step = (from: number, dir: 1 | -1) => {
    for (let i = from + dir; i >= 0 && i < options.length; i += dir) if (enabled(i)) return i;
    return from;
  };
  const first = () => step(-1, 1);
  const last = () => step(options.length, -1);

  const openList = (to?: (opts: Option[]) => number) => {
    if (disabled) return;
    forgetFontChecks();
    const fresh: Record<string, boolean | null> = {};
    for (const p of MONO_PRESETS) fresh[p.id] = p.id === "custom" ? true : presetAvailable(p.id);
    setChecks(fresh);
    setOpen(true);
    setActive(to ? to(optionsFor(custom, fresh)) : current);
  };
  const close = () => setOpen(false);
  const choose = (i: number) => {
    if (!enabled(i)) return;
    close();
    if (options[i].value !== monoPreset(value).id || options[i].value === "custom") onPick(options[i].value);
  };

  /** Type to jump: the next option whose name starts with what was typed in the last half second. */
  const typeahead = (ch: string, from: number, opts: Option[]) => {
    const now = Date.now();
    typed.current = { text: now - typed.current.at < 500 ? typed.current.text + ch.toLowerCase() : ch.toLowerCase(), at: now };
    const q = typed.current.text;
    const order = [...opts.keys()].map((k) => (from + (q.length === 1 ? 1 : 0) + k) % opts.length);
    return order.find((i) => !opts[i].missing && opts[i].label.toLowerCase().startsWith(q)) ?? from;
  };

  const onKeyDown = (e: KeyboardEvent) => {
    if (disabled) return;
    const printable = e.key.length === 1 && e.key !== " " && !e.ctrlKey && !e.metaKey && !e.altKey;
    if (!open) {
      if (["ArrowDown", "ArrowUp", "Enter", " "].includes(e.key)) {
        e.preventDefault();
        openList();
      } else if (e.key === "Home" || e.key === "End") {
        e.preventDefault();
        openList((o) => (e.key === "Home" ? o.findIndex((x) => !x.missing) : o.length - 1 - [...o].reverse().findIndex((x) => !x.missing)));
      } else if (printable) {
        openList((o) => typeahead(e.key, current, o));
      }
      return;
    }
    switch (e.key) {
      case "ArrowDown":
        e.preventDefault();
        setActive((a) => step(a, 1));
        break;
      case "ArrowUp":
        e.preventDefault();
        if (e.altKey) choose(active);
        else setActive((a) => step(a, -1));
        break;
      case "Home":
        e.preventDefault();
        setActive(first());
        break;
      case "End":
        e.preventDefault();
        setActive(last());
        break;
      case "Enter":
      case " ":
        e.preventDefault();
        choose(active);
        break;
      case "Escape":
        // The dialog leaves Escape to a control whose popup is open (aria-expanded): this closes the list only.
        e.preventDefault();
        close();
        break;
      case "Tab":
        choose(active);
        break;
      default:
        if (printable) setActive(typeahead(e.key, active, options));
    }
  };

  const shown = options[current];
  const shownLabel = shown.value === "custom" && sanitizeFontFamily(custom) ? sanitizeFontFamily(custom) : shown.label;
  return (
    <div className="relative inline-block">
      <div
        id={id}
        role="combobox"
        tabIndex={0}
        aria-controls={listId}
        aria-expanded={open}
        aria-haspopup="listbox"
        aria-labelledby={labelledBy}
        aria-describedby={describedBy}
        aria-activedescendant={open ? optId(active) : undefined}
        aria-disabled={disabled || undefined}
        data-font-picker
        className={`q-input h-7 w-[220px] flex items-center gap-2 cursor-default select-none ${disabled ? "opacity-45" : ""}`}
        onClick={() => (open ? close() : openList())}
        onKeyDown={onKeyDown}
        onBlur={close}
      >
        <span className="flex-1 min-w-0 truncate" style={shown.stack ? { fontFamily: shown.stack } : undefined}>
          {shownLabel}
        </span>
        <Icon name="chevron" size={11} strokeWidth={2} className="text-muted shrink-0" />
      </div>
      {open && (
        <ul
          id={listId}
          role="listbox"
          aria-labelledby={labelledBy}
          tabIndex={-1}
          className="absolute right-0 top-8 z-30 w-[260px] m-0 p-1 list-none bg-raised border border-line rounded shadow-xl"
          // Keeps focus on the combobox while the pointer chooses.
          onMouseDown={(e) => e.preventDefault()}
        >
          {options.map((o, i) => (
            <li
              key={o.value}
              id={optId(i)}
              role="option"
              aria-selected={i === active}
              aria-disabled={o.missing || undefined}
              data-value={o.value}
              className={`px-2 py-1 rounded flex flex-col gap-0.5 ${i === active ? "bg-row-sel q-hl" : ""} ${o.missing ? "opacity-60 cursor-not-allowed" : "cursor-default"}`}
              onMouseMove={() => enabled(i) && active !== i && setActive(i)}
              onClick={() => choose(i)}
            >
              <span className="text-[12px] text-fg">
                {o.label}
                {o.value === monoPreset(value).id && <span className="sr-only"> (current)</span>}
                {o.missing && <span className="text-muted"> — not installed</span>}
              </span>
              {o.stack && (
                <span aria-hidden className="text-[13px] text-muted whitespace-pre" style={{ fontFamily: o.stack, fontVariantLigatures: "none" }}>
                  {FONT_SAMPLE}
                </span>
              )}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** The typed family name: a draft until it is valid, committed on Enter or when it loses focus; Escape puts back the saved one. */
function CustomFontField({
  id, surface, value, describedBy, onCommit, ref,
}: { id: string; surface: Surface; value: string; describedBy: string; onCommit: (name: string) => void; ref: Ref<HTMLInputElement> }) {
  const [draft, setDraft] = useState(value);
  const [problem, setProblem] = useState<string | null>(null);
  useEffect(() => {
    setDraft(value);
    setProblem(null);
  }, [value]);
  const errId = `${id}-err`;
  const commit = () => {
    const p = nameProblem(draft, surface);
    setProblem(p);
    if (p) return;
    const name = sanitizeFontFamily(draft);
    if (name !== value) onCommit(name);
    else setDraft(name); // the stored name, as stored ("Fira  Code" → "Fira Code")
  };
  return (
    <span className="inline-flex flex-col items-end max-w-[260px]">
      <label htmlFor={id} className="sr-only">
        {surface === "editor" ? "Editor font name" : "Results grid font name"}
      </label>
      <input
        ref={ref}
        id={id}
        type="text"
        className="q-input h-7 w-[220px] px-2 text-[12px]"
        value={draft}
        placeholder="Font name, as in Consolas"
        maxLength={FONT_NAME_MAX}
        spellCheck={false}
        autoComplete="off"
        aria-invalid={problem ? true : undefined}
        aria-describedby={[problem ? errId : "", describedBy].filter(Boolean).join(" ")}
        data-own-escape={draft !== value ? "" : undefined}
        onChange={(e) => {
          setDraft(e.target.value);
          if (problem) setProblem(null);
        }}
        onBlur={commit}
        onKeyDown={(e) => {
          if (e.key === "Enter") commit();
          else if (e.key === "Escape" && draft !== value) {
            e.stopPropagation();
            setDraft(value);
            setProblem(null);
          }
        }}
      />
      {problem && (
        <span id={errId} className="text-[11px] leading-[15px] text-err mt-0.5 text-right">
          {problem}
        </span>
      )}
    </span>
  );
}
