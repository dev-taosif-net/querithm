// One setting as a row (label and description left, control right) and a page of them under group headings.
// Each row subscribes to its own values only, so a change re-renders that row, not the dialog.
import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { useShallow } from "zustand/react/shallow";
import { defaultSettings, settingLimits, useSettings, type Settings } from "../store/settings";
import { explorerAction } from "../explorer/explorerWindow";
import { modeOf, type ExplorerMode } from "../explorer/layoutState";
import { EngineChip, NumberField, Segmented, Switch } from "../app/controls";
import { Icon } from "../app/icons";
import { syntaxThemeById, type SyntaxChoice } from "../editor/syntaxTheme";
import { appThemeById } from "../theme/appThemes";
import { AppThemePicker } from "./AppThemePicker";
import { SyntaxThemePicker } from "./SyntaxThemePicker";
import { FontPicker } from "./FontPicker";
import { useFontStatus } from "../app/fontEffects";
import { LineSpacingControl, ReadabilityControl } from "./Readability";
import { forgetFontChecks, LINE_SPACINGS, READABILITY, useFontChecks } from "./fontSettings";
import { monoPreset } from "../theme/fonts";
import { defaultsOf, isModified, pages, settingDefs, type PageId, type SettingDef } from "./registry";

const set = (patch: Partial<Settings>) => useSettings.getState().set(patch);
const modeNow = (s: Settings) => modeOf({ visible: s.explorerVisible, autoHide: s.explorerAutoHide });
const EXPLORER_MODES: { value: ExplorerMode; label: string }[] = [
  { value: "pinned", label: "Docked" },
  { value: "autoHide", label: "Auto hide" },
  { value: "hidden", label: "Closed" },
];

export const controlId = (id: SettingDef["id"]) => `setting-${id}`;

/** Puts focus on a row's control: the input itself, or the checked choice of a radio group. */
export function focusControl(id: SettingDef["id"]) {
  const el = document.getElementById(controlId(id));
  const target = el?.matches("input, [role='combobox']") ? el : (el?.querySelector<HTMLElement>("input:checked") ?? el?.querySelector<HTMLElement>("input:not([disabled])"));
  target?.focus();
}

/** The default in words, for the reset button ("Reset Font size to 13 px"). */
function defaultText(def: SettingDef): string {
  const v = defaultSettings[def.keys[0]];
  switch (def.control.kind) {
    case "switch":
      return v ? "on" : "off";
    case "segmented":
      return def.control.options.find((o) => o.value === v)?.label ?? String(v);
    case "number":
      return `${v} ${def.control.unit}`;
    case "rowLimit":
      return `${(v as number).toLocaleString("en-US")} rows`;
    case "explorerMode":
      return EXPLORER_MODES.find((m) => m.value === modeNow(defaultSettings))!.label;
    case "appTheme":
      return appThemeById(defaultSettings.darkTheme)?.name ?? "Querithm Dark";
    case "syntaxTheme":
      return v === "default" ? "Default" : syntaxThemeById(v as string).label;
    case "text":
      return v ? String(v) : def.control.placeholder;
    case "readability":
      return READABILITY.find((r) => r.id === "comfortable")!.label;
    case "fontFamily":
      return v === "editor" ? "the editor font" : monoPreset(String(v)).label;
    case "lineSpacing":
      return LINE_SPACINGS.find((o) => o.value === v)?.label ?? `${v} %`;
  }
}

/** Units as a screen reader should say them (aria-valuetext: "13 pixels", not "13 p x"). */
const SPOKEN_UNIT: Record<string, string> = { px: "pixels", "%": "percent" };

/** A short text setting, committed on Enter or when it loses focus; Escape puts the saved value back. */
function TextField({ id, value, placeholder, maxLength, width, describedBy, disabledWhy, onCommit }: {
  id: string; value: string; placeholder: string; maxLength: number; width?: number; describedBy: string; disabledWhy: string | null; onCommit: (v: string) => void;
}) {
  const [draft, setDraft] = useState(value);
  useEffect(() => setDraft(value), [value]);
  const commit = () => { if (draft !== value) onCommit(draft); };
  return (
    <input
      id={id}
      type="text"
      className="q-input h-7 px-2 text-[12px] font-mono disabled:opacity-45"
      style={{ width: width ?? 160 }}
      value={draft}
      placeholder={placeholder}
      maxLength={maxLength}
      spellCheck={false}
      disabled={!!disabledWhy}
      title={disabledWhy ?? undefined}
      aria-describedby={describedBy}
      // While the draft differs, Escape is this field's (the dialog's capture listener leaves it): the first Escape puts
      // the saved value back, so the blur when the dialog then closes commits nothing (review 2026-12-03).
      data-own-escape={draft !== value ? "" : undefined}
      onChange={(e) => setDraft(e.target.value)}
      onBlur={commit}
      onKeyDown={(e) => {
        if (e.key === "Enter") commit();
        else if (e.key === "Escape" && draft !== value) { e.stopPropagation(); setDraft(value); }
      }}
    />
  );
}

export function resetRow(def: SettingDef) {
  if (def.id === "explorerMode") explorerAction({ mode: modeNow(defaultSettings) });
  else set(defaultsOf(def));
}

/** The last number of rows used before "No limit" was ticked, so unticking it brings that number back. */
let lastRowLimit = defaultSettings.maxRows;

function RowLimit({ id, describedBy }: { id: string; describedBy: string }) {
  const v = useSettings((s) => s.maxRows);
  if (v > 0) lastRowLimit = v;
  const none = v === 0;
  return (
    <span className="inline-flex items-start gap-3">
      <NumberField
        id={id}
        label="Rows fetched per result set"
        value={none ? lastRowLimit : v}
        min={1}
        max={settingLimits.maxRows.max}
        unit="rows"
        width={104}
        disabled={none}
        describedBy={describedBy}
        onCommit={(n) => set({ maxRows: n })}
      />
      <label className="inline-flex items-center gap-1.5 h-7 text-[12px] text-fg">
        <input type="checkbox" checked={none} aria-describedby={describedBy} onChange={(e) => set({ maxRows: e.target.checked ? 0 : lastRowLimit })} />
        No limit
      </label>
    </span>
  );
}

export function SettingRow({ def, announce }: { def: SettingDef; announce: (text: string) => void }) {
  // A font that finishes (or fails) loading changes a font row's warning without a settings change.
  const fontRow = def.keys.some((k) => k === "editorFontFamily" || k === "gridFontFamily");
  useFontStatus((f) => (fontRow ? `${f.editor}|${f.grid}|${f.editorFor}|${f.gridFor}|${f.editorUsing}|${f.gridUsing}` : ""));
  // Reopening Settings checks installed fonts afresh (the row draws again with the fresh checks) and tries a font that
  // failed again.
  useFontChecks((c) => (fontRow ? c.version : 0));
  useEffect(() => void (fontRow && forgetFontChecks()), [fontRow]);
  const st = useSettings(
    useShallow((s) => ({
      value: def.id === "explorerMode" ? modeNow(s) : (s[def.keys[0]] as unknown),
      modified: isModified(def, s),
      why: def.disabledWhy?.(s) ?? null,
      warning: def.warning?.(s) ?? null,
      // A fix that would store what is already stored (the default font itself failed to load) is not offered.
      fixChanges: !!def.warningFix && Object.entries(def.warningFix.patch).some(([k, v]) => s[k as keyof Settings] !== v),
      note: def.note?.(s) ?? null,
      checklist: def.checklist?.(s) ?? null,
    })),
  );
  const id = controlId(def.id);
  const labelId = `${id}-label`;
  const ids = { desc: `${id}-desc`, why: `${id}-why`, warning: `${id}-warn`, note: `${id}-note`, checklist: `${id}-list`, modified: `${id}-mod` };
  const describedBy = [ids.desc, st.checklist && ids.checklist, st.why && ids.why, st.warning && ids.warning, st.note && ids.note, st.modified && ids.modified].filter(Boolean).join(" ");
  const key = def.keys[0];
  const c = def.control;
  // Number fields say their value with its unit in words. NumberField has no prop for it; the attribute is set on the
  // input it renders with the row's id (React never manages it, so it is not overwritten).
  const valueText = c.kind === "number" ? `${st.value as number} ${SPOKEN_UNIT[c.unit] ?? c.unit}` : null;
  useEffect(() => {
    if (valueText) document.getElementById(id)?.setAttribute("aria-valuetext", valueText);
  }, [id, valueText]);
  let control: ReactNode;
  switch (c.kind) {
    case "switch":
      control = <Switch id={id} checked={!!st.value} disabledWhy={st.why} describedBy={describedBy} onChange={(on) => set({ [key]: on })} />;
      break;
    case "segmented":
      control = (
        <span id={id}>
          <Segmented name={id} value={String(st.value)} options={c.options} labelledBy={labelId} describedBy={describedBy} disabledWhy={st.why} onChange={(v) => set({ [key]: v } as Partial<Settings>)} />
        </span>
      );
      break;
    case "number":
      control = <NumberField id={id} value={st.value as number} min={c.min} max={c.max} unit={c.unit} width={c.width} describedBy={describedBy} onCommit={(n) => set({ [key]: n })} />;
      break;
    case "text":
      control = (
        <TextField id={id} value={String(st.value ?? "")} placeholder={c.placeholder} maxLength={c.maxLength} width={c.width} describedBy={describedBy} disabledWhy={st.why}
          onCommit={(v) => set({ [key]: v } as Partial<Settings>)} />
      );
      break;
    case "rowLimit":
      control = <RowLimit id={id} describedBy={describedBy} />;
      break;
    case "explorerMode":
      control = (
        <span id={id}>
          <Segmented name={id} value={st.value as ExplorerMode} options={EXPLORER_MODES} labelledBy={labelId} describedBy={describedBy} onChange={(mode) => explorerAction({ mode })} />
        </span>
      );
      break;
    case "appTheme":
      control = (
        <div id={id}>
          <AppThemePicker name={id} labelledBy={labelId} describedBy={describedBy} />
        </div>
      );
      break;
    case "readability":
      control = (
        <div id={id}>
          <ReadabilityControl name={id} labelledBy={labelId} describedBy={describedBy} announce={announce} />
        </div>
      );
      break;
    case "fontFamily":
      control = <FontPicker surface={c.surface} id={id} labelledBy={labelId} describedBy={describedBy} disabledWhy={st.why} />;
      break;
    case "lineSpacing":
      control = (
        <span id={id}>
          <LineSpacingControl name={id} labelledBy={labelId} describedBy={describedBy} />
        </span>
      );
      break;
    case "syntaxTheme":
      control = (
        <div id={id}>
          <SyntaxThemePicker name={id} value={st.value as SyntaxChoice} labelledBy={labelId} describedBy={describedBy} onChange={(v) => set({ syntaxColors: v })} />
        </div>
      );
      break;
  }
  const labelled = c.kind === "switch" || c.kind === "number" || c.kind === "text";
  // The theme cards need the row's width: they sit under the label instead of beside it.
  const wide = c.kind === "syntaxTheme" || c.kind === "appTheme" || c.kind === "readability";
  const reset = () => {
    resetRow(def);
    announce(`${def.label} reset to ${defaultText(def)}.`);
    requestAnimationFrame(() => focusControl(def.id));
  };
  return (
    <div className={`group grid ${wide || def.checklist ? "grid-cols-[minmax(0,1fr)_auto] items-start" : "grid-cols-[minmax(0,1fr)_auto] items-center"} gap-x-6 py-2.5 min-h-[44px]`} data-setting={def.id}>
      <div className="min-w-0">
        <div className="flex items-center gap-2 flex-wrap">
          {labelled ? (
            <label id={labelId} htmlFor={id} className="text-[12px] font-medium text-fg">
              {def.context && <><span className="sr-only">{def.context}</span>{" "}</>}
              {def.label}
            </label>
          ) : (
            <span id={labelId} className="text-[12px] font-medium text-fg">
              {def.context && <><span className="sr-only">{def.context}</span>{" "}</>}
              {def.label}
            </span>
          )}
          {def.engine && <EngineChip engine={def.engine.only} />}
          {st.modified && (
            <span className="w-1.5 h-1.5 rounded-full bg-muted" title="Changed from the default" aria-hidden />
          )}
          {st.modified && (
            <span id={ids.modified} className="sr-only">
              Changed from the default.
            </span>
          )}
        </div>
        <div id={ids.desc} className="text-[11px] leading-[15px] text-muted max-w-[460px] mt-0.5">
          {def.description}
          {def.engine && <> {def.engine.other}</>}
        </div>
        {st.checklist && (
          <ul id={ids.checklist} className="mt-1.5 space-y-0.5 text-[11px] leading-[15px] max-w-[460px]">
            {st.checklist.map((item) => (
              <li key={item.text} className={`flex items-start gap-1.5 ${item.checked ? "text-fg" : "text-muted"}`}>
                <Icon name={item.checked ? "check" : "close"} size={12} className={`mt-px shrink-0 ${item.checked ? "text-ok" : "text-muted"}`} />
                <span>
                  <span className="sr-only">{item.checked ? "Confirmed: " : "Not confirmed: "}</span>
                  {item.text}
                </span>
              </li>
            ))}
          </ul>
        )}
        {st.why && (
          <div id={ids.why} className="text-[11px] leading-[15px] text-muted max-w-[460px] mt-1 italic">
            {st.why}
          </div>
        )}
        {st.note && (
          <div id={ids.note} className="text-[11px] leading-[15px] text-muted max-w-[460px] mt-1">
            {st.note}
          </div>
        )}
        {st.warning && (
          <div id={ids.warning} className="flex items-start gap-1.5 text-[11px] leading-[15px] text-warn max-w-[460px] mt-1">
            <Icon name="alert" size={12} className="mt-px shrink-0" />
            {st.warning}
          </div>
        )}
        {st.warning && def.warningFix && st.fixChanges && (
          <button
            type="button"
            className="q-btn mt-1.5"
            onClick={() => {
              set(def.warningFix!.patch);
              announce(`${def.context ?? def.label} font: ${def.warningFix!.label.replace(/^Use /, "")}.`);
              requestAnimationFrame(() => focusControl(def.id));
            }}
          >
            {def.warningFix.label}
          </button>
        )}
      </div>
      <div className="flex items-center gap-1.5 justify-end">
        {st.modified && (
          <button
            type="button"
            className="q-btn q-btn-ghost w-6 !px-0 justify-center text-muted hover:text-fg opacity-0 group-hover:opacity-100 focus-visible:opacity-100"
            aria-label={`Reset ${def.label} to the default, ${defaultText(def)}`}
            title={`Reset to the default (${defaultText(def)})`}
            onClick={reset}
          >
            <Icon name="undo" size={12} />
          </button>
        )}
        {!wide && control}
      </div>
      {wide && <div className="col-span-2">{control}</div>}
    </div>
  );
}

/** "Restore defaults" for a page: asks once inline, then resets every changed row on it. */
function RestoreDefaults({ defs, announce }: { defs: SettingDef[]; announce: (text: string) => void }) {
  const changed = useSettings(useShallow((s) => defs.filter((d) => isModified(d, s)).map((d) => d.id)));
  const [asking, setAsking] = useState(false);
  const confirmRef = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (asking) confirmRef.current?.focus();
  }, [asking]);
  useEffect(() => {
    if (!changed.length) setAsking(false);
  }, [changed.length]);
  if (!changed.length) return null;
  const n = changed.length;
  if (!asking)
    return (
      <button type="button" className="q-btn" onClick={() => setAsking(true)}>
        Restore defaults
      </button>
    );
  return (
    <span className="inline-flex items-center gap-2 text-[11px] text-fg">
      Reset {n} {n === 1 ? "setting" : "settings"} on this page?
      <button
        ref={confirmRef}
        type="button"
        className="q-btn q-btn-primary"
        onClick={() => {
          for (const d of defs) if (changed.includes(d.id)) resetRow(d);
          setAsking(false);
          announce(`${n} ${n === 1 ? "setting" : "settings"} reset to the defaults.`);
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

export function PageHeader({ title, children }: { title: string; children?: ReactNode }) {
  return (
    <div className="flex items-center gap-3 min-h-7 mb-3">
      <h2 className="text-[13px] font-semibold text-fg">{title}</h2>
      <span className="ml-auto">{children}</span>
    </div>
  );
}

export function GroupedRows({ defs, announce }: { defs: SettingDef[]; announce: (text: string) => void }) {
  const groups = [...new Set(defs.map((d) => d.group))];
  const base = useId();
  return (
    <>
      {groups.map((g, i) => (
        <section key={g} aria-labelledby={`${base}-${i}`} className={i ? "mt-6" : ""}>
          <h3 id={`${base}-${i}`} className="text-[11px] font-semibold uppercase tracking-wide text-muted pb-1.5 border-b border-line">
            {g}
          </h3>
          <div className="divide-y divide-line">
            {defs
              .filter((d) => d.group === g)
              .map((d) => (
                <SettingRow key={d.id} def={d} announce={announce} />
              ))}
          </div>
        </section>
      ))}
    </>
  );
}

/** A page of plain setting rows (every page but Keyboard shortcuts and About). */
export function SettingsPage({ page, announce }: { page: PageId; announce: (text: string) => void }) {
  const defs = settingDefs.filter((d) => d.page === page);
  return (
    <>
      <PageHeader title={pages.find((p) => p.id === page)!.title}>
        <RestoreDefaults defs={defs} announce={announce} />
      </PageHeader>
      <GroupedRows defs={defs} announce={announce} />
    </>
  );
}
