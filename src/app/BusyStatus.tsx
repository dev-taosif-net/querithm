import { Icon } from "./icons";
import { Elapsed, useShowAfter } from "./LoadingStatus";
import { useBusy } from "./busy";

/**
 * The status bar's "working…" item (plans/2026-12-03-busy-feedback.md): the oldest action that waits on the
 * background service, its seconds after the first one, and how many more run. It appears 180 ms after the action
 * starts, so a quick one never flashes, takes no room and is not spoken. The live region is always mounted (empty when
 * idle) and filled at the same moment, so screen readers hear each label once, never the seconds.
 */
export function BusyStatus() {
  const first = useBusy((s) => s.entries[0]);
  const more = useBusy((s) => Math.max(0, s.entries.length - 1));
  const shown = useShowAfter(!!first);
  return (
    <>
      <span role="status" className="sr-only">{shown && first ? first.label : ""}</span>
      {shown && first && (
        <span className="flex items-center gap-1 text-fg min-w-0" data-q-busy-status aria-hidden="true">
          <Icon name="spinner" size={12} className="q-spin" />
          <span className="truncate max-w-[320px]" title={first.label}>{first.label}</span>
          <Elapsed key={first.id} startedAt={first.startedAt} from={1} />
          {more > 0 && <span className="text-muted">+{more} more</span>}
        </span>
      )}
    </>
  );
}
