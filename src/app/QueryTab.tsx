import { BlockingBanner } from "../monitor/BlockingBanner";
import { useEffect, useRef, useState } from "react";
import { useShallow } from "zustand/react/shallow";
import type { IDockviewPanelHeaderProps, IDockviewPanelProps } from "dockview";
import type { ObjectKind } from "../ipc/contract";
import { useTabs, type TabState } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { isSingleLineLayout, useSettings } from "../store/settings";
import { DIALECTS, dialectOf, engineTraits, nameKey } from "../engines";
import { useConnections } from "../store/connections";
import { attachEditor, getModel, onModelContent } from "../editor/editors";
import { detectUse } from "../editor/completion";
import { applyProcedure, changeDatabase, closeTab, compareWithServer, keepPreview, toggleBottom, toggleMaximize } from "./actions";
import { BusyButtonContent } from "./LoadingStatus";
import { BottomPanel } from "./BottomPanel";
import { useThemeKey } from "./tabStyle";
import { Icon } from "./icons";
import { TabLine1, TabLine2, tooltipText, useFullDatabase, useTabSemantics, type TabFacts } from "./TabIdentity";
import { TabContextMenu } from "./TabMenu";
import { folderSuffix, tabTitleText } from "./tabTitle";
import { middleClickClose } from "./tabActions";
import { TabVisibleContext } from "./tabVisibility";
import { applyBusyKey, busySource, compareBusyKey, useBusyKey, useBusyShort } from "./busy";


type Params = { tabId: string };

/** Keyboard steps of the panel separator (fraction of the tab). */
export const PANEL_MIN = 0.12;
export const PANEL_MAX = 0.85;
const PANEL_STEP = 0.05;

export function QueryTabPanel(props: IDockviewPanelProps<Params>) {
  const tabId = props.params.tabId;
  const tab = useTabs((s) => s.tabs[tabId]);
  const dock = useSettings((s) => s.panelDock);
  const slot = useRef<HTMLDivElement>(null);
  const root = useRef<HTMLDivElement>(null);
  const results = useRef<HTMLDivElement>(null);
  const wasBottomOpen = useRef(!!tab?.bottomOpen);

  // Animate an explicit panel opening, not DOM reattachment when Dockview removes a sibling tab.
  useEffect(() => {
    const opened = !!tab?.bottomOpen && !wasBottomOpen.current;
    wasBottomOpen.current = !!tab?.bottomOpen;
    if (!opened || !props.api.isVisible || !results.current?.animate ||
        window.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches) return;
    const animation = results.current.animate([
      { opacity: 0, transform: "translateY(4px)" },
      { opacity: 1, transform: "none" },
    ], { duration: 150, easing: "cubic-bezier(0.22, 1, 0.36, 1)" });
    return () => animation.cancel();
  }, [tab?.bottomOpen, props.api]);
  const [visible, setVisible] = useState(props.api.isVisible);
  const [groupId, setGroupId] = useState(props.api.group.id);

  useEffect(() => {
    const a = props.api.onDidVisibilityChange((e) => setVisible(e.isVisible));
    const b = props.api.onDidGroupChange(() => setGroupId(props.api.group.id));
    return () => {
      a.dispose();
      b.dispose();
    };
  }, [props.api]);

  useEffect(() => {
    if (!visible || !slot.current || !tab) return;
    const editor = attachEditor(groupId, slot.current, tabId, !!tab.readOnly);
    // The active tab's editor takes the keyboard (new tab, tab switch), unless a dialog or input owns it.
    if (useTabs.getState().activeId === tabId && !(document.activeElement instanceof HTMLInputElement)) editor.focus();
  }, [visible, groupId, tabId, tab?.readOnly, !!tab]);

  if (!tab) return null;
  const right = dock === "right";
  const max = tab.bottomOpen && !!tab.bottomMax;
  const setSize = (frac: number) => useTabs.getState().update(tabId, { bottomSize: Math.min(PANEL_MAX, Math.max(PANEL_MIN, frac)), bottomOpen: true });

  const startDrag = (e: React.MouseEvent) => {
    e.preventDefault();
    const rect = root.current!.getBoundingClientRect();
    const move = (ev: MouseEvent) => setSize(right ? 1 - (ev.clientX - rect.left) / rect.width : 1 - (ev.clientY - rect.top) / rect.height);
    const up = () => {
      window.removeEventListener("mousemove", move);
      window.removeEventListener("mouseup", up);
    };
    window.addEventListener("mousemove", move);
    window.addEventListener("mouseup", up);
  };
  // The separator is a focusable WAI-ARIA separator: arrows grow or shrink the panel by 5 %, Home/End go to the
  // limits, Enter hides it (Ctrl+R brings it back).
  const separatorKey = (e: React.KeyboardEvent) => {
    const grow = right ? "ArrowLeft" : "ArrowUp";
    const shrink = right ? "ArrowRight" : "ArrowDown";
    let to: number | null = null;
    if (e.key === grow) to = tab.bottomSize + PANEL_STEP;
    else if (e.key === shrink) to = tab.bottomSize - PANEL_STEP;
    else if (e.key === "Home") to = PANEL_MIN;
    else if (e.key === "End") to = PANEL_MAX;
    else if (e.key === "Enter") {
      e.preventDefault();
      toggleBottom(tabId);
      return;
    }
    if (to == null) return;
    e.preventDefault();
    setSize(to);
  };
  const size = `${tab.bottomSize * 100}%`;

  return (
    <div ref={root} className={`h-full flex ${right ? "flex-row" : "flex-col"} bg-bg overflow-hidden`} data-q-dock={right ? "right" : "bottom"}>
      <div
        className={`relative flex flex-col min-h-0 min-w-0 overflow-hidden ${max ? "shrink-0" : "flex-1"}`}
        style={max ? (right ? { width: 32 } : { height: 28 }) : undefined}
        data-q-editor-column
      >
        <ContextBar tab={tab} />
        <BlockingBanner tab={tab} />
        <div className="flex-1 relative min-h-0" ref={slot} />
        {max && <EditorStrip tabId={tabId} vertical={right} />}
      </div>
      {tab.bottomOpen && (
        <>
          {!max && (
            <div
              role="separator"
              aria-orientation={right ? "vertical" : "horizontal"}
              aria-label="Resize the results panel"
              aria-valuemin={Math.round(PANEL_MIN * 100)}
              aria-valuemax={Math.round(PANEL_MAX * 100)}
              aria-valuenow={Math.round(tab.bottomSize * 100)}
              tabIndex={0}
              className={right
                ? "w-[5px] -ml-[2px] -mr-[3px] z-10 cursor-col-resize hover:bg-accent/60 focus-visible:bg-accent outline-none"
                : "h-[5px] -mt-[2px] -mb-[3px] z-10 cursor-row-resize hover:bg-accent/60 focus-visible:bg-accent outline-none"}
              onMouseDown={startDrag}
              onDoubleClick={() => toggleBottom(tabId)}
              onKeyDown={separatorKey}
            />
          )}
          <div
            ref={results}
            data-focus-region="results"
            className={`bg-panel flex flex-col min-h-0 min-w-0 ${max ? "flex-1" : "shrink-0"} ${right ? "border-l border-line" : "border-t border-line"}`}
            style={max ? undefined : right ? { width: size, minWidth: 420 } : { height: size }}
          >
            {/* A hidden tab keeps its panel's state but not its grids and charts (N-W1). */}
            <TabVisibleContext.Provider value={visible}>
              <BottomPanel tab={tab} />
            </TabVisibleContext.Provider>
          </div>
        </>
      )}
    </div>
  );
}

/** The editor while the panel is maximized: its first line and Restore, in one 28 px strip. */
function EditorStrip({ tabId, vertical }: { tabId: string; vertical: boolean }) {
  const model = getModel(tabId);
  const first = model ? (model.getValue().split("\n").find((l) => l.trim()) ?? "").trim() : "";
  if (vertical) {
    return (
      <button type="button" className="absolute inset-0 z-10 bg-panel border-r border-line flex items-center justify-center text-muted hover:text-fg" title="Restore the editor (Ctrl+Shift+R)" aria-label="Restore the editor" onClick={() => toggleMaximize(tabId)}>
        <Icon name="restore" size={14} strokeWidth={2} />
      </button>
    );
  }
  return (
    <div className="absolute inset-0 z-10 bg-panel border-b border-line px-3 flex items-center gap-3 text-[12px]" data-q-editor-strip>
      <span className="text-muted shrink-0">Editor</span>
      <span className="q-mono text-fg truncate min-w-0">{first || "(empty)"}</span>
      <button type="button" className="q-btn h-[20px] ml-auto shrink-0" onClick={() => toggleMaximize(tabId)} title="Restore the editor (Ctrl+Shift+R)">
        <Icon name="restore" size={12} strokeWidth={2} />Restore
      </button>
    </div>
  );
}

function ContextBar({ tab }: { tab: TabState }) {
  const profile = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId));
  const [useDb, setUseDb] = useState<string | undefined>();

  useEffect(() => {
    // Only a dialect whose USE switches the database shows the database the script moves to.
    const dialect = profile?.engine ? dialectOf(profile.engine) : undefined;
    if (!dialect || !DIALECTS[dialect].useStatement) return;
    let timer: ReturnType<typeof setTimeout>;
    const check = () => {
      const m = getModel(tab.id);
      setUseDb(m ? detectUse(m.getValue(), dialect) : undefined);
    };
    check();
    const off = onModelContent((id) => {
      if (id !== tab.id) return;
      clearTimeout(timer);
      timer = setTimeout(check, 400);
    });
    return () => {
      off();
      clearTimeout(timer);
    };
  }, [tab.id, profile?.engine]);

  const comparing = useBusyKey(compareBusyKey(tab.id));
  const applying = useBusyKey(applyBusyKey(tab.id));
  const b = tab.boundObject;
  const prod = profile?.environment === "prod";
  // Both names as the server has them: CQL's `USE "Shop"` is not shop, SQL Server and MySQL ignore case.
  const dialect = dialectOf(profile?.engine);
  const showUse = useDb && tab.database && nameKey(useDb, true, dialect) !== nameKey(tab.database, true, dialect);
  if (!b && !tab.readOnly && !showUse) return null;
  return (
    <div className={`h-[30px] border-b border-line px-3.5 flex items-center justify-between text-xs shrink-0 ${prod ? "bg-err/(--q-err-row-alpha) q-hl" : "bg-panel-2"}`}>
      <div className="flex items-center gap-2 min-w-0">
        {b && (
          <>
            <span className={`px-1.5 py-0.5 rounded text-[10px] font-bold tracking-wide border ${prod ? "bg-err/(--q-toast-alpha) border-err/40 text-err" : "bg-accent/15 border-accent/40 text-accent"}`}>
              BOUND {BOUND_KIND[b.kind] ?? "OBJECT"}
            </span>
            <span className="q-mono text-fg font-medium truncate">
              {b.database}.{b.schema}.{b.name}
            </span>
            <span className="text-[11px] text-muted truncate">definition hash {b.definitionHash.slice(0, 8)}</span>
          </>
        )}
        {tab.readOnly && <span className="text-muted">Read-only definition — use Modify in the explorer to edit.</span>}
        {showUse && (
          <span className="text-warn rounded px-1.5 py-0.5 bg-panel-2">
            USE <b>{useDb}</b> in this script differs from the tab's {engineTraits(profile?.engine).databaseNoun} <b>{tab.database}</b>.
            <button className="ml-2 q-btn h-[20px]" onClick={() => void changeDatabase(tab.id, useDb!)}>
              Switch tab to {useDb}
            </button>
          </span>
        )}
      </div>
      {b && (
        <div className="flex items-center gap-2 shrink-0">
          <button className="q-btn h-[22px]" aria-disabled={comparing || undefined} aria-busy={comparing || undefined} onClick={() => void compareWithServer(tab.id)}>
            <BusyButtonContent busy={comparing} label="⇄ Compare with server" busyLabel="Reading…" />
          </button>
          <button className="q-btn q-btn-primary h-[22px]" aria-disabled={applying || undefined} aria-busy={applying || undefined} onClick={() => void applyProcedure(tab.id)}>
            <BusyButtonContent busy={applying} label="✓ Apply (Ctrl+Shift+S)" busyLabel="Checking…" />
          </button>
        </div>
      )}
    </div>
  );
}

/** The bound header's name of each kind (a trigger or a package is no FUNCTION). */
const BOUND_KIND: Record<ObjectKind, string> = {
  proc: "STORED PROCEDURE", func: "FUNCTION", tvf: "FUNCTION", view: "VIEW", trigger: "TRIGGER", package: "PACKAGE", packageBody: "PACKAGE BODY",
  table: "TABLE", type: "TYPE", sequence: "SEQUENCE", synonym: "SYNONYM", dbLink: "DATABASE LINK", foreignServer: "FOREIGN SERVER",
};

/** Fields of a tab its header shows. Results, executions and the bottom panel change often and never re-render it (D26). */
function headerFields(t: TabState | undefined) {
  if (!t) return undefined;
  return {
    title: t.title, profileId: t.profileId, database: t.database, busy: t.busy, txOpen: t.txState === "open", txStartedAt: t.txStartedAt,
    spid: t.spid, dirty: t.dirty, readOnly: !!t.readOnly, pinned: !!t.pinned, filePath: t.filePath, preview: !!t.preview, notebook: !!t.notebook,
  };
}

/** Renders of tab headers (tests: switching tabs and run bookkeeping must not re-render them). */
export const headerRenders = { count: 0 };

/**
 * Tab header (§12, strip redesign): two lines from TabIdentity and the close slot (no Prod band, owner revision 5). Active, hover and
 * split states are CSS on Dockview's classes, so activation re-renders nothing here. The accessible name goes on
 * Dockview's tab element, which is what takes focus.
 */
export function QueryTabHeader(props: IDockviewPanelHeaderProps<Params>) {
  headerRenders.count++;
  const tabId = props.params.tabId;
  const v = useTabs(useShallow((s) => headerFields(s.tabs[tabId])));
  const suffix = useTabs((s) => folderSuffix(s.tabs, tabId));
  const profile = useProfiles((s) => (v?.profileId ? s.profiles.find((p) => p.id === v.profileId) : undefined));
  const disconnected = useConnections((s) => !!v?.profileId && !!s.disconnected[v.profileId]);
  const working = useBusyShort(busySource.tab(tabId));
  const layout = useSettings((s) => s.tabLayout);
  const single = isSingleLineLayout(layout);
  useThemeKey();
  const [menu, setMenu] = useState<{ x: number; y: number } | null>(null);
  const [editing, setEditing] = useState(false);
  const root = useRef<HTMLDivElement>(null);
  const tabEl = useRef<HTMLElement | null>(null);
  const facts: TabFacts | undefined = v && { kind: "query", ...v, profile, disconnected: !!profile && disconnected, suffix, working };
  // A move to another group (a split, a drag) puts this header in a new tab element without re-rendering it: the group
  // is part of the measuring key so the new element gets the header's min-width.
  const [groupId, setGroupId] = useState(() => props.api.group?.id ?? "");
  useEffect(() => {
    const d = props.api.onDidGroupChange?.(() => setGroupId(props.api.group?.id ?? ""));
    return () => d?.dispose();
  }, [props.api]);
  // A rename swaps line 1 (and, on one line, the database) for the field and back: new elements, so the tab is measured
  // again when it ends (committed or not), or a longer name would run under the pin or the dot.
  const [renames, setRenames] = useState(0);
  useTabSemantics(root, tabEl, facts, setMenu, () => setEditing(true));
  useFullDatabase(root, tabEl, `${profile?.id ?? ""}|${facts?.database ?? ""}|${facts?.disconnected ?? false}|${layout}|${!!v?.dirty}|${!!v?.pinned}|${groupId}|${renames}`);
  if (!v || !facts) return null;
  const finishRename = (value: string | null, refocus: boolean) => {
    setEditing(false);
    setRenames((n) => n + 1);
    if (value != null && useTabs.getState().rename(tabId, value)) props.api.setTitle(useTabs.getState().tabs[tabId].title);
    // Focus goes back to the tab (D22), whichever way the rename started, unless the rename ended because focus moved
    // somewhere else (a click on another tab, the editor): that element keeps it.
    if (refocus) tabEl.current?.focus();
  };
  return (
    <div
      ref={root}
      className="q-tab"
      data-pinned={v.pinned || undefined}
      data-disc={facts.disconnected || undefined}
      data-dirty={v.dirty || undefined}
      data-editing={editing || undefined}
      data-layout={layout}
      title={tooltipText(facts)}
      // The transaction's age in the tooltip is read when the pointer arrives, not when the header last rendered.
      onPointerEnter={(e) => void (e.currentTarget.title = tooltipText(facts))}
      onContextMenu={(e) => {
        e.preventDefault();
        e.stopPropagation();
        setMenu({ x: e.clientX, y: e.clientY });
      }}
      onMouseDown={(e) => {
        if (e.button === 1) {
          e.preventDefault();
          middleClickClose(tabId);
        }
      }}
    >
      <span className="q-tab-sep" aria-hidden />
      {/* Double-click renames; on a preview tab it keeps the tab instead (D25), as editors do. */}
      <span className="q-tab-main" onDoubleClick={(e) => { e.stopPropagation(); if (v.preview) keepPreview(tabId); else setEditing(true); }}>
        {/* The close slot sits at the end of line 1 (D12), so line 2 runs the tab's full width. */}
        <span className="q-tab-top">
          {editing ? <TitleEditor initial={v.title} onDone={finishRename} /> : <TabLine1 f={facts} layout={layout} />}
          {/* One-line layouts: the database closes the line, before the close slot. */}
          {single && !editing && <TabLine2 f={facts} fullDatabase layout={layout} />}
          <span className="q-tab-slot" onDoubleClick={(e) => e.stopPropagation()}>
            {v.pinned ? (
              <span aria-label="Pinned" className="flex"><Icon name="pin" size={13} strokeWidth={1.9} /></span>
            ) : (
              <>
                {v.dirty && <span className="q-tab-dot" aria-hidden />}
                <button
                  type="button"
                  // Not a Tab stop: Delete closes the focused tab from the keyboard (D12).
                  tabIndex={-1}
                  className="q-tab-x"
                  onClick={(e) => {
                    e.stopPropagation();
                    void closeTab(tabId);
                  }}
                  title="Close (Ctrl+W)"
                  aria-label={`Close ${tabTitleText(v.title)}`}
                >
                  <Icon name="close" size={12} strokeWidth={2.2} />
                </button>
              </>
            )}
          </span>
        </span>
        {!single && <TabLine2 f={facts} fullDatabase layout={layout} />}
      </span>
      {menu && <TabContextMenu tabId={tabId} at={menu} anchor={tabEl} onClose={() => setMenu(null)} onRename={() => setEditing(true)} />}
    </div>
  );
}

/** Inline rename in the tab header: Enter or leaving the field keeps the name, Escape cancels. */
function TitleEditor({ initial, onDone }: { initial: string; onDone: (value: string | null, refocus: boolean) => void }) {
  const input = useRef<HTMLInputElement>(null);
  const done = useRef(false);
  const finish = (v: string | null, refocus = true) => {
    if (done.current) return;
    done.current = true;
    onDone(v, refocus);
  };
  useEffect(() => {
    const el = input.current;
    if (!el) return;
    el.focus();
    // Select the name without its extension, as file renames do.
    const dot = initial.lastIndexOf(".");
    el.setSelectionRange(0, dot > 0 ? dot : initial.length);
    // Dockview tabs are HTML5-draggable: while typing, a drag must select text, not move the tab.
    const tabEl = el.closest<HTMLElement>(".dv-tab");
    const draggable = tabEl?.draggable;
    if (tabEl) tabEl.draggable = false;
    return () => void (tabEl && (tabEl.draggable = !!draggable));
  }, [initial]);
  return (
    <input
      ref={input}
      aria-label="Tab name"
      className="q-input h-[18px] w-full min-w-0 text-xs px-1"
      defaultValue={initial}
      maxLength={120}
      // The header is a drag handle and closes on middle click: keep pointer and key events in the field.
      onMouseDown={(e) => e.stopPropagation()}
      onPointerDown={(e) => e.stopPropagation()}
      onDoubleClick={(e) => e.stopPropagation()}
      onKeyDown={(e) => {
        e.stopPropagation();
        if (e.key === "Enter") finish(e.currentTarget.value);
        if (e.key === "Escape") finish(null);
      }}
      // Focus that left for another element stays there; focus that went nowhere (a click on empty space) returns to the tab.
      onBlur={(e) => finish(e.currentTarget.value, !e.relatedTarget)}
    />
  );
}

