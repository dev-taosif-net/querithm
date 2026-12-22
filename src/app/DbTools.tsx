// The database tools at the right end of row 2 (two-row top bar plan S5): ER diagram, Import, Compare ▾ (schema / data)
// and Monitor, acting on the connection the strip shows (the active query tab's, else the last tab's, as the palette's
// commands do: they are what the buttons run). Labelled from 1600 px, icons only from 1280 px, one `Tools ▾` below. The
// one-row layout (Title bar › System, Linux by default, the browser) also holds row 1's search, History, Settings and Update, so
// there the steps come later: labels from 1920 px, icons from 1600 px, `Tools ▾` below and its icon alone below 1280 px.
// A tool the target cannot use is greyed in place with the reason in its tooltip (toolRefusal.ts, shared with the Object
// Explorer's menus); nothing hides. Its own subscriptions: a keystroke, a cursor move or a selection re-renders none of it.
import { useCallback, useRef, useState, useSyncExternalStore, type ReactNode } from "react";
import { useTabs } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { useConnections } from "../store/connections";
import { useLastBinding } from "./lastBinding";
import { guarded, keyOf, runCommand, tip } from "./appControls";
import { Icon, type IconName } from "./icons";
import { DropMenu, type MenuEntry } from "./ToolbarMenu";
import { toolRefusal, type DbTool, type ToolTarget } from "./toolRefusal";

/** Labels from this width; icons only below it. */
export const TOOLS_LABEL_PX = 1600;
/** The four tools from this width; one `Tools ▾` below it. */
export const TOOLS_FOLD_PX = 1280;
/** The one-row layout's steps (measured with Production, an open transaction and an update waiting, plan S6). */
export const ONE_ROW_TOOLS_LABEL_PX = 1920;
export const ONE_ROW_TOOLS_FOLD_PX = 1600;
/** Below this, the one-row layout's `Tools ▾` shows its icon only. */
export const ONE_ROW_COMPACT_PX = 1280;

/** True while the window is at least `px` wide: the same test as the bar's CSS breakpoints (min-width media query). */
export function useMinWidth(px: number): boolean {
  const query = `(min-width: ${px}px)`;
  // One subscription per width, not one per render.
  const subscribe = useCallback(
    (changed: () => void) => {
      const mq = window.matchMedia?.(query);
      if (!mq) {
        window.addEventListener("resize", changed);
        return () => window.removeEventListener("resize", changed);
      }
      mq.addEventListener("change", changed);
      return () => mq.removeEventListener("change", changed);
    },
    [query],
  );
  return useSyncExternalStore(subscribe, () => window.matchMedia?.(query)?.matches ?? window.innerWidth >= px);
}

/** The connection the tools act on, from narrow subscriptions (a running query or a cursor move changes none of them). */
export function useToolTarget(): ToolTarget {
  const hasTab = useTabs((s) => !!s.activeId && !!s.tabs[s.activeId]);
  const tabProfile = useTabs((s) => (s.activeId ? s.tabs[s.activeId]?.profileId : undefined));
  const tabDatabase = useTabs((s) => (s.activeId ? s.tabs[s.activeId]?.database : undefined));
  const last = useLastBinding(hasTab);
  const id = hasTab ? tabProfile : last?.profileId;
  const profile = useProfiles((s) => (id ? s.profiles.find((p) => p.id === id) : undefined));
  // A deleted profile is no target: the strip offers Connect… there.
  const profileId = profile ? id : undefined;
  const disconnected = useConnections((s) => !!profileId && !!s.disconnected[profileId]);
  const lost = useConnections((s) => !!profileId && !s.disconnected[profileId] && s.servers[profileId]?.status === "error");
  return { hasTab, profileId, database: (hasTab ? tabDatabase : last?.database) ?? undefined, engine: profile?.engine, name: profile?.name, disconnected, lost };
}

interface Tool {
  id: DbTool;
  label: string;
  /** The menu's wording. */
  item: string;
  icon: IconName;
  command: string;
  /** The tooltip while it can open. */
  what: string;
}

const TOOLS: Record<DbTool, Tool> = {
  erd: { id: "erd", label: "ER diagram", item: "ER diagram", icon: "erd", command: "erd.open", what: "ER diagram: the tables of the statement at the cursor, else the whole database" },
  import: { id: "import", label: "Import", item: "Import data…", icon: "import", command: "import.open", what: "Import data from a file into this database" },
  schemaCompare: { id: "schemaCompare", label: "Schema compare", item: "Schema compare…", icon: "compare", command: "compare.schema", what: "Schema compare: this database as the source" },
  dataCompare: { id: "dataCompare", label: "Data compare", item: "Data compare…", icon: "dataCompare", command: "compare.data", what: "Data compare: two tables or queries" },
  monitor: { id: "monitor", label: "Monitor", item: "Activity monitor", icon: "activity", command: "monitor.open", what: "Activity monitor of this server: sessions, waits, top queries" },
};

const TB = "q-tb text-muted hover:text-fg";
const ICON_ONLY = "!w-[30px] !min-w-[30px] !px-0";

function ToolButton({ tool, why, labelled }: { tool: Tool; why: string | undefined; labelled: boolean }) {
  const name = tip(tool.label === "Monitor" ? "Activity monitor" : tool.label, tool.command);
  return (
    <button
      type="button"
      data-q-tool={tool.id}
      className={`${TB} ${labelled ? "" : ICON_ONLY}`}
      aria-disabled={!!why || undefined}
      aria-keyshortcuts={keyOf(tool.command) || undefined}
      onClick={guarded(!!why, () => runCommand(tool.command))}
      title={why ?? tip(tool.what, tool.command)}
      aria-label={name}
    >
      <Icon name={tool.icon} />
      {labelled && <span>{tool.label}</span>}
    </button>
  );
}

/** A button that opens a menu (Compare ▾, Tools ▾); ArrowDown opens it too, as the bar's other ▾ do. */
function MenuTool({ name, title, why, items, className, children, testId, caret = true }: {
  name: string; title: string; why?: string; items: () => MenuEntry[]; className: string; children: ReactNode; testId: string; caret?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLButtonElement>(null);
  return (
    <>
      <button
        ref={ref}
        type="button"
        data-q-tool={testId}
        className={className}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-disabled={!!why || undefined}
        aria-label={name}
        title={why ?? title}
        onClick={guarded(!!why, () => setOpen((o) => !o))}
        onKeyDown={(e) => {
          if (!why && e.key === "ArrowDown") {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        {children}
        {caret && <Icon name="chevron" size={12} strokeWidth={2} />}
      </button>
      {open && <DropMenu anchor={ref} label={name} items={items()} onClose={() => setOpen(false)} />}
    </>
  );
}

const entry = (tool: Tool, why: string | undefined): MenuEntry => ({ label: tool.item, hint: keyOf(tool.command) || undefined, unavailable: why, run: () => runCommand(tool.command) });

/** Row 2's database tools, in their own toolbar (one Tab stop, ←/→ inside, as the Query and App toolbars). */
export function DbTools({ oneRow = false }: { oneRow?: boolean }) {
  const target = useToolTarget();
  // Each reason is a string (or undefined): a change elsewhere in the stores that leaves them equal re-renders nothing.
  const why = {
    erd: useConnections((s) => toolRefusal(target, s.servers, "erd")),
    import: useConnections((s) => toolRefusal(target, s.servers, "import")),
    schemaCompare: useConnections((s) => toolRefusal(target, s.servers, "schemaCompare")),
    dataCompare: useConnections((s) => toolRefusal(target, s.servers, "dataCompare")),
    monitor: useConnections((s) => toolRefusal(target, s.servers, "monitor")),
  } satisfies Record<DbTool, string | undefined>;
  const labelled = useMinWidth(oneRow ? ONE_ROW_TOOLS_LABEL_PX : TOOLS_LABEL_PX);
  const spread = useMinWidth(oneRow ? ONE_ROW_TOOLS_FOLD_PX : TOOLS_FOLD_PX);
  const roomy = useMinWidth(ONE_ROW_COMPACT_PX) || !oneRow;
  // Compare ▾ is greyed only when neither compare can open; its menu then is not needed to read why.
  const compareWhy = why.schemaCompare && why.dataCompare ? (why.schemaCompare === why.dataCompare ? why.schemaCompare : `${why.schemaCompare} ${why.dataCompare}`) : undefined;
  if (!spread)
    return (
      <MenuTool
        name="Database tools"
        title="Database tools: ER diagram, import, compare, activity monitor"
        testId="tools"
        className={`${TB} !gap-1 ${roomy ? "!pr-1" : ICON_ONLY}`}
        caret={roomy}
        items={() => [entry(TOOLS.erd, why.erd), entry(TOOLS.import, why.import), "sep", entry(TOOLS.schemaCompare, why.schemaCompare), entry(TOOLS.dataCompare, why.dataCompare), "sep", entry(TOOLS.monitor, why.monitor)]}
      >
        {roomy ? <span>Tools</span> : <Icon name="database" />}
      </MenuTool>
    );
  return (
    <>
      <ToolButton tool={TOOLS.erd} why={why.erd} labelled={labelled} />
      <ToolButton tool={TOOLS.import} why={why.import} labelled={labelled} />
      <MenuTool
        name="Compare"
        title="Compare: schema or data"
        why={compareWhy}
        testId="compare"
        className={`${TB} !gap-0.5 ${labelled ? "" : "!px-1"}`}
        items={() => [entry(TOOLS.schemaCompare, why.schemaCompare), entry(TOOLS.dataCompare, why.dataCompare)]}
      >
        <Icon name="compare" />
        {labelled && <span className="ml-1">Compare</span>}
      </MenuTool>
      <ToolButton tool={TOOLS.monitor} why={why.monitor} labelled={labelled} />
    </>
  );
}
