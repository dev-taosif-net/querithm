import { Icon } from "./icons";
import { Elapsed, useShowAfter } from "./LoadingStatus";
import { cancelBusy, useBusy } from "./busy";

/** The room a truncated text keeps when its row is squeezed: `px`, or all of it when it is shorter (3ch for an icon before it). */
export const leastWidth = (text: string, px: number) => `min(${px}px, ${text.length + 3}ch)`;

/**
 * The status bar's "working…" item (ARCHITECTURE §16 "Busy feedback for actions"): the oldest action that waits on the
 * background service — the oldest one Cancel can stop, when any can — its seconds after the first one, and how many
 * more run. It appears 180 ms after the action starts, so a quick one never flashes, takes no room and is not spoken.
 * The live region is always mounted (empty when idle) and filled at the same moment, so screen readers hear each label
 * once, never the seconds. Script as, Modify, Count rows and a tab's "Connecting…" offer Cancel.
 */
export function BusyStatus() {
  const first = useBusy((s) => s.entries.find((e) => e.cancellable) ?? s.entries[0]);
  const more = useBusy((s) => Math.max(0, s.entries.length - 1));
  const shown = useShowAfter(!!first);
  return (
    <>
      <span role="status" className="sr-only">{shown && first ? first.label : ""}</span>
      {shown && first && (
        // No `min-w-0` from here to the bar: each box ends where its content does. The label's own column gives way, from its
        // whole text (320 px at most) down to its least width, and nothing else does.
        <span className="flex items-center gap-1 text-fg" data-q-busy-status>
          <span
            className="grid grid-flow-col items-center gap-1" aria-hidden="true"
            style={{ gridTemplateColumns: `auto minmax(${leastWidth(first.label, 96)}, max-content)` }}
          >
            <Icon name="spinner" size={12} className="q-spin" />
            <span className="truncate max-w-[320px]" title={first.label} data-q-busy-label>{first.label}</span>
            <Elapsed key={first.id} startedAt={first.startedAt} from={1} />
            {more > 0 && <span className="text-muted">+{more} more</span>}
          </span>
          {first.cancellable && (
            <button
              type="button" className="q-btn h-[18px] px-1.5 text-[11px] shrink-0" data-q-busy-cancel
              aria-label={`Cancel: ${first.label}`} title="Stop it (nothing opens)"
              onClick={() => cancelBusy(first.id)}
            >
              Cancel
            </button>
          )}
        </span>
      )}
    </>
  );
}
