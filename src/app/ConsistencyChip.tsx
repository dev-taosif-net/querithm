// The consistency button beside the row limit (Phase D8 S7; EngineTraits.consistency, so Cassandra only): the level the
// tab's next run gets, with a menu that sets it for this tab. The same look and keys as the row-limit button; where the
// level comes from, and what it asks for, are in the tooltip and the accessible name.
import { useEffect, useRef, useState } from "react";
import { engineTraits } from "../engines";
import { useProfiles } from "../store/profiles";
import { useTabs, type TabState } from "../store/tabs";
import {
  ANY_WARNING, CONSISTENCY_LEVELS, consistencyLabel, levelInForce, onConsistencyMenuRequest, SERIAL_LEVELS,
} from "./consistency";
import { Icon } from "./icons";
import { DropMenu, type MenuEntry } from "./ToolbarMenu";

const HEADER = "Consistency level of this tab's runs";

export function ConsistencyChip({ tab }: { tab: TabState | undefined }) {
  const profile = useProfiles((s) => (tab?.profileId ? s.profiles.find((p) => p.id === tab.profileId) : undefined));
  if (!tab || !profile || !engineTraits(profile.engine).consistency) return null;
  // Its own tab's menu: another tab in front closes it.
  return <Chip key={tab.id} tab={tab} options={profile.options} />;
}

function Chip({ tab, options }: { tab: TabState; options: Record<string, string> | null | undefined }) {
  const [open, setOpen] = useState(false);
  const button = useRef<HTMLButtonElement>(null);
  useEffect(() => onConsistencyMenuRequest(() => setOpen(true)), []);
  const { level } = levelInForce(tab, { options });
  const inherited = levelInForce(undefined, { options });
  const label = consistencyLabel(tab, { options });
  const set = (patch: Pick<Partial<TabState>, "consistency" | "serialConsistency">) => useTabs.getState().update(tab.id, patch);
  const items = (): MenuEntry[] => [
    {
      label: "The connection's level", detail: `${inherited.level}${inherited.from === "default" ? ", the default" : ""}`, checked: !tab.consistency,
      run: () => set({ consistency: undefined }),
    },
    "sep",
    ...CONSISTENCY_LEVELS.map((l): MenuEntry => ({
      label: l.id, detail: l.what, checked: tab.consistency === l.id, note: l.id === "ANY" ? ANY_WARNING : undefined, run: () => set({ consistency: l.id }),
    })),
    "sep",
    { label: "Serial level: off", detail: "the server uses SERIAL", checked: !tab.serialConsistency, run: () => set({ serialConsistency: undefined }) },
    ...SERIAL_LEVELS.map((l): MenuEntry => ({
      label: `Serial level: ${l.id}`, detail: l.what, checked: tab.serialConsistency === l.id, run: () => set({ serialConsistency: l.id }),
    })),
  ];
  return (
    <>
      <button
        ref={button}
        type="button"
        data-q-consistency={level}
        className="q-tb !h-[28px] !px-1.5 !gap-1 border border-line text-fg shrink-0"
        title={label}
        aria-label={label}
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={() => setOpen((o) => !o)}
        onKeyDown={(e) => {
          if (e.key === "ArrowDown") {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        <Icon name="consistency" size={14} className="text-muted" />
        <span className="q-mono text-[11px]">{level}</span>
        <Icon name="chevron" size={12} strokeWidth={2.25} className="text-muted" />
      </button>
      {open && <DropMenu anchor={button} label={HEADER} header={HEADER} items={items()} onClose={() => setOpen(false)} />}
    </>
  );
}

