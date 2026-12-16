// The remembered joins of a database (completion Phase 2 slice 3): what "Remember this join" kept, each with Remove. Opened
// from a table's menu in the Explorer (that table's first) and the command palette; loaded on first use (Dialogs.tsx).
import { useEffect, useState } from "react";
import type { UserJoin } from "../ipc/contract";
import { Modal } from "../app/Modal";
import { toast } from "../store/ui";
import { useUserJoins, userJoinsKey } from "../store/userJoins";
import { joinText } from "./completion/joinAt";

export interface JoinsDialogProps { profileId: string; database: string; table?: { schema: string; name: string }; onClose: () => void }

export function JoinsDialog({ profileId, database, table, onClose }: JoinsDialogProps) {
  const entry = useUserJoins((s) => s.entries[userJoinsKey(profileId, database)]);
  const [removing, setRemoving] = useState<string | null>(null);
  // Opening the list retries a failed read at once.
  useEffect(() => { void useUserJoins.getState().load(profileId, database, !!useUserJoins.getState().entries[userJoinsKey(profileId, database)]?.error); }, [profileId, database]);
  const about = (j: UserJoin) => !!table && ((j.schema === table.schema && j.table === table.name) || (j.refSchema === table.schema && j.refTable === table.name));
  const joins = [...(entry?.joins ?? [])].sort((a, b) => Number(about(b)) - Number(about(a)));
  const remove = async (j: UserJoin) => {
    if (removing) return;
    setRemoving(j.id);
    try {
      await useUserJoins.getState().remove(j);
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
      footer={<button className="q-btn" onClick={onClose}>Close</button>}
    >
      <div className="max-h-[50vh] overflow-auto">
        {entry?.error && !entry.loaded && <div className="p-4 text-err" role="alert">The joins could not be read: {entry.error}</div>}
        {!entry?.loaded && !entry?.error && <div className="p-4 text-muted">Loading…</div>}
        {entry?.loaded && !joins.length && (
          <div className="p-4 text-muted">None yet. Put the cursor in a JOIN’s ON condition and choose “Remember this join” (command palette, or the light bulb).</div>
        )}
        {!!joins.length && (
          <ul aria-label="Remembered joins">
            {joins.map((j) => (
              <li key={j.id} className="px-4 py-1.5 flex items-center gap-3 border-b border-line last:border-b-0">
                <span className="q-mono text-[12px] text-fg break-all">{joinText(j)}</span>
                <button className="q-btn ml-auto" aria-label={`Remove ${joinText(j)}`} disabled={removing !== null} aria-busy={removing === j.id || undefined} onClick={() => void remove(j)}>Remove</button>
              </li>
            ))}
          </ul>
        )}
      </div>
    </Modal>
  );
}
