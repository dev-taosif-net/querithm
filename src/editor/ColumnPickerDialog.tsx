// Completion audit Phase 1 item 8: the column picker — every column of the tables at the cursor with its type, ticked
// one by one or a table at a time, then inserted as one comma-separated list. Opened by "Pick columns…" (completion
// list, command palette); loaded on first use (Dialogs.tsx lazyDialog); the choices come from columnPicker.ts.
import { useMemo, useState } from "react";
import { Modal } from "../app/Modal";
import type { PickerChoices } from "./columnPicker";

export function ColumnPickerDialog({ choices, resolve }: { choices: PickerChoices; resolve: (picked: string[] | null) => void }) {
  const [filter, setFilter] = useState("");
  // Ticked inserts, in the order they were ticked: the list is inserted in that order (a select list's order matters).
  const [picked, setPicked] = useState<string[]>([]);
  const f = filter.trim().toLowerCase();
  const groups = useMemo(
    () => choices.groups.map((g) => ({ ...g, columns: f ? g.columns.filter((c) => c.name.toLowerCase().includes(f) || c.type.toLowerCase().includes(f)) : g.columns }))
      .filter((g) => g.columns.length),
    [choices, f],
  );
  const has = (insert: string) => picked.includes(insert);
  const toggle = (insert: string) => setPicked((p) => (p.includes(insert) ? p.filter((x) => x !== insert) : [...p, insert]));
  const setGroup = (inserts: string[], on: boolean) =>
    setPicked((p) => (on ? [...p, ...inserts.filter((i) => !p.includes(i))] : p.filter((x) => !inserts.includes(x))));
  // Enter with nothing picked (in the filter box) keeps the picker open: Cancel / Escape close it.
  const insert = () => { if (picked.length) resolve(picked); };

  return (
    <Modal
      title="Pick columns"
      subtitle={choices.title}
      width={560}
      onClose={() => resolve(null)}
      onEnter={insert}
      onEscape={() => { if (!filter) return false; setFilter(""); return true; }}
      bodyClassName="p-0 overflow-hidden flex flex-col max-h-[60vh]"
      footer={
        <>
          <span className="mr-auto self-center text-[12px] text-muted" aria-live="polite">
            {picked.length ? `${picked.length} column${picked.length === 1 ? "" : "s"} picked` : "No column picked"}
          </span>
          <button className="q-btn" data-modal-cancel onClick={() => resolve(null)}>Cancel</button>
          <button className="q-btn q-btn-primary" disabled={!picked.length} onClick={insert}>Insert</button>
        </>
      }
    >
      <div className="px-4 py-2 border-b border-line">
        <input
          autoFocus
          className="q-input h-7 w-full px-2 text-[12px]"
          placeholder="Filter by name or type"
          aria-label="Filter columns"
          value={filter}
          onChange={(e) => setFilter(e.target.value)}
        />
      </div>
      <div className="overflow-auto px-4 py-2" role="group" aria-label="Columns">
        {groups.length === 0 && <div className="py-6 text-center text-[12px] text-muted">No column matches “{filter}”.</div>}
        {groups.map((g) => {
          const inserts = g.columns.map((c) => c.insert);
          const all = inserts.every(has);
          return (
            <fieldset key={g.label} className="mb-3 last:mb-0">
              <legend className="flex items-center gap-2 w-full text-[12px] font-medium text-fg mb-1">
                <span className="truncate">{g.label}</span>
                <button type="button" className="q-btn h-[20px] px-2 text-[11px] ml-auto" onClick={() => setGroup(inserts, !all)}>
                  {all ? "None" : "All"}
                </button>
              </legend>
              {g.columns.map((c) => (
                <label key={c.insert} className="flex items-center gap-2 h-7 px-1 rounded hover:bg-panel-2 text-[12px]">
                  <input type="checkbox" checked={has(c.insert)} onChange={() => toggle(c.insert)} />
                  <span className={`font-mono truncate ${c.pk ? "font-semibold" : ""}`}>{c.name}</span>
                  {c.pk && <span className="text-[10px] text-muted" aria-label="primary key">PK</span>}
                  <span className="ml-auto font-mono text-muted truncate">{c.type}</span>
                  <span className={`w-[64px] text-right ${c.nullable ? "italic text-muted" : "text-fg"}`}>{c.nullable ? "null" : "not null"}</span>
                </label>
              ))}
            </fieldset>
          );
        })}
      </div>
    </Modal>
  );
}
