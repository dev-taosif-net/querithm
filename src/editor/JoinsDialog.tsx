// The remembered joins of a database (completion Phase 2 slice 3): what "Remember this join" kept, each with Remove. Opened
// from a table's menu in the Explorer (that table's first) and the command palette; loaded on first use (Dialogs.tsx).
import { useEffect, useLayoutEffect, useRef, useState } from "react";
import type { UserJoin } from "../ipc/contract";
import { Modal } from "../app/Modal";
import { toast } from "../store/ui";
import { useUserJoins, userJoinsKey } from "../store/userJoins";
import { joinText } from "./completion/joinAt";

export interface JoinsDialogProps { profileId: string; database: string; table?: { schema: string; name: string }; onClose: () => void }

export function JoinsDialog({ profileId, database, table, onClose }: JoinsDialogProps) {
  const entry = useUserJoins((s) => s.entries[userJoinsKey(profileId, database)]);
  const [removing, setRemoving] = useState<string | null>(null);
  // Opening the list reads it again: another window may have changed it, or the last read failed.
  useEffect(() => { void useUserJoins.getState().load(profileId, database, true); }, [profileId, database]);
  const list = useRef<HTMLUListElement>(null), close = useRef<HTMLButtonElement>(null);
  /** The row a removal left its place to: the focus goes there, or to Close after the last one. */
  const [left, setLeft] = useState<number | null>(null);
  useLayoutEffect(() => {
    if (left === null) return;
    const buttons = list.current?.querySelectorAll("button");
    (buttons?.length ? buttons[Math.min(left, buttons.length - 1)] : close.current)?.focus();
    setLeft(null);
  }, [left]);
  const about = (j: UserJoin) => !!table && ((j.schema === table.schema && j.table === table.name) || (j.refSchema === table.schema && j.refTable === table.name));
  const joins = [...(entry?.joins ?? [])].sort((a, b) => Number(about(b)) - Number(about(a)));
  // Two that differ in their schemas alone say them.
  const texts = joins.map((j) => joinText(j));
  const text = (j: UserJoin, i: number) => (texts.indexOf(texts[i]) !== texts.lastIndexOf(texts[i]) ? joinText(j, true) : texts[i]);
  const remove = async (j: UserJoin, at: number) => {
    if (removing) return;
    setRemoving(j.id);
    try {
      await useUserJoins.getState().remove(j);
      setLeft(at);
    } catch (e) {
      toast("error", `The join could not be removed: ${e instanceof Error ? e.message : String(e)}`);
    } finally {
      setRemoving(null);
    }
  };
  return (
    <Modal
      title="Remembered joins"
      subtitle={`${table ? `${table.schema}.${table.name} · ` : ""}${database}. Completion uses them as it uses foreign keys; the database itself is not changed.`}
      width={620}
      onClose={onClose}
      bodyClassName="p-0"
      footer={<button ref={close} className="q-btn" onClick={onClose}>Close</button>}
    >
      <div className="max-h-[50vh] overflow-auto">
        {entry?.error && !entry.loaded && <div className="p-4 text-err" role="alert">The joins could not be read: {entry.error}</div>}
        {!entry?.loaded && !entry?.error && <div className="p-4 text-muted">Loading…</div>}
        {entry?.loaded && !joins.length && (
          <div className="p-4 text-muted">None yet. Put the cursor in a JOIN’s ON condition and choose “Remember this join” (command palette, or the light bulb).</div>
        )}
        {!!joins.length && (
          <ul ref={list} aria-label="Remembered joins">
            {joins.map((j, i) => (
              <li key={j.id} className="px-4 py-1.5 flex items-center gap-3 border-b border-line last:border-b-0">
                <span className="q-mono text-[12px] text-fg break-all">{text(j, i)}</span>
                <button className="q-btn ml-auto" aria-label={`Remove ${text(j, i)}`} disabled={removing !== null} aria-busy={removing === j.id || undefined} onClick={() => void remove(j, i)}>Remove</button>
              </li>
            ))}
          </ul>
        )}
      </div>
    </Modal>
  );
}
