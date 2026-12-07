// Settings → Appearance → Readability (docs/plans/font-picker.md §5): the Compact / Comfortable / Large text size
// presets with Custom chosen by itself when the sizes match none, the live preview, and "Reset fonts to defaults".
// Also the editor's Line spacing choice, which has a Custom state for the same reason.
import { useEffect, useRef, useState } from "react";
import { useShallow } from "zustand/react/shallow";
import { useSettings } from "../store/settings";
import { FontPreview } from "./FontPreview";
import { applyReadability, changedFontKeys, LINE_SPACINGS, READABILITY, readabilityOf, resetFonts, type ReadabilityId } from "./fontSettings";

/**
 * Native radios drawn as a segmented control (as app/controls Segmented), where an option can be shown but not
 * chosen: "Custom" is checked when the values match no preset, and is otherwise only a hint that one exists.
 */
export function Choices<T extends string>({
  name, value, options, onChange, labelledBy, describedBy,
}: {
  name: string; value: T; options: { value: T; label: string; disabled?: boolean; title?: string }[]; onChange: (v: T) => void; labelledBy?: string; describedBy?: string;
}) {
  return (
    <div role="radiogroup" aria-labelledby={labelledBy} aria-describedby={describedBy} className="inline-flex p-0.5 gap-0.5 rounded-md bg-panel-2 border border-line">
      {options.map((o) => (
        <label key={o.value} className="relative" title={o.title}>
          <input
            type="radio"
            name={name}
            value={o.value}
            checked={value === o.value}
            disabled={o.disabled && value !== o.value}
            onChange={() => onChange(o.value)}
            className="peer sr-only"
          />
          <span className="h-6 px-2.5 flex items-center rounded text-[11px] font-medium text-muted hover:text-fg peer-checked:bg-raised peer-checked:text-fg peer-checked:ring-1 peer-checked:ring-line-strong peer-disabled:opacity-45 peer-disabled:hover:text-muted peer-focus-visible:outline-2 peer-focus-visible:outline-accent peer-focus-visible:outline-offset-1 peer-focus-visible:outline">
            {o.label}
          </span>
        </label>
      ))}
    </div>
  );
}

const CUSTOM_TITLE = "Change a size below to make your own.";

export function ReadabilityControl({ name, labelledBy, describedBy, announce }: { name: string; labelledBy: string; describedBy: string; announce: (text: string) => void }) {
  const preset = useSettings((s) => readabilityOf(s));
  return (
    <div className="mt-2 flex flex-col gap-2">
      <div className="flex items-center gap-3 flex-wrap">
        <Choices<ReadabilityId | "custom">
            name={name}
            value={preset}
            labelledBy={labelledBy}
            describedBy={describedBy}
            options={[...READABILITY.map((r) => ({ value: r.id, label: r.label })), { value: "custom", label: "Custom", disabled: true, title: CUSTOM_TITLE }]}
            onChange={(v) => {
              if (v !== "custom") applyReadability(v, announce);
            }}
          />
        <span className="ml-auto">
          <ResetFonts announce={announce} />
        </span>
      </div>
      <FontPreview />
    </div>
  );
}

/** "Reset fonts to defaults": asks once inline, as the page's Restore defaults does, and puts back the font keys only. */
export function ResetFonts({ announce }: { announce: (text: string) => void }) {
  const n = useSettings((s) => changedFontKeys(s).length);
  const [asking, setAsking] = useState(false);
  const confirmRef = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (asking) confirmRef.current?.focus();
  }, [asking]);
  useEffect(() => {
    if (!n) setAsking(false);
  }, [n]);
  if (!n) return null;
  if (!asking)
    return (
      <button type="button" className="q-btn" onClick={() => setAsking(true)}>
        Reset fonts to defaults
      </button>
    );
  return (
    <span className="inline-flex items-center gap-2 text-[11px] text-fg">
      Reset {n} font {n === 1 ? "setting" : "settings"}?
      <button
        ref={confirmRef}
        type="button"
        className="q-btn q-btn-primary"
        onClick={() => {
          resetFonts();
          setAsking(false);
          announce(`${n} font ${n === 1 ? "setting" : "settings"} reset to the defaults.`);
        }}
      >
        Reset
      </button>
      <button type="button" className="q-btn" onClick={() => setAsking(false)}>
        Cancel
      </button>
    </span>
  );
}

export function LineSpacingControl({ name, labelledBy, describedBy }: { name: string; labelledBy: string; describedBy: string }) {
  const { v, set } = useSettings(useShallow((s) => ({ v: s.editorLineHeight, set: s.set })));
  const known = LINE_SPACINGS.some((o) => o.value === v);
  const options = [
    ...LINE_SPACINGS.map((o) => ({ value: String(o.value), label: o.label, title: `${o.value} % of the font size` })),
    ...(known ? [] : [{ value: String(v), label: `Custom (${v} %)`, title: "Set by a Readability preset. Pick one of the others to change it." }]),
  ];
  return (
    <Choices name={name} value={String(v)} options={options} labelledBy={labelledBy} describedBy={describedBy} onChange={(x) => set({ editorLineHeight: Number(x) })} />
  );
}
