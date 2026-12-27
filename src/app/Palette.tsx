// Command palette (Ctrl+Shift+P), Go to object (Ctrl+T), Change database (Ctrl+U), Change connection (Ctrl+Shift+U).
// Lists every command with its shortcut, plus recent connections and scripts (§12).
import { useEffect, useMemo, useRef, useState } from "react";
import { useUi, toast, type Toast } from "../store/ui";
import { useActiveTab } from "../store/tabs";
import { engineBadge, envColor, envLabel, useProfiles } from "../store/profiles";
import { dialectOf, engineTraits, markEngine, type MarkEngine } from "../engines";
import { EngineLogo, UNKNOWN_ENGINE_NAME } from "../connections/EngineLogo";
import { escapeForDisplay } from "../monitor/format";
import { useConnections } from "../store/connections";
import { ensureTabSnapshot, tabSnapKey, useSnapshots } from "../store/snapshots";
import { commands, displayKeys, keysFor } from "./commands";
import { activateTab, changeConnection, changeDatabase, newQueryTab, openDefinition, scriptObject } from "./actions";
import { useTabs } from "../store/tabs";
import { TabList } from "./TabList";
import { useLastBinding } from "./lastBinding";
import { Icon, type IconName } from "./icons";
import { snippetsFor, useSnippets } from "../snippets/snippetStore";

interface Item {
  id: string;
  label: string;
  detail?: string;
  hint?: string;
  color?: string;
  /** A connection's engine: its mark shows before the label. */
  engine?: MarkEngine;
  /**
   * Lower-case text a query word of 3+ characters may also match, which may repeat the label (a connection: "[pg] dev -
   * sales postgresql …", its old badge, label and engine names, so "postgresql sales" still finds it). A row whose
   * label has no match of its own, where every query word is found here or in the label (or, under 3 characters,
   * equals one of `alsoWords`), scores ALSO_MATCH_SCORE.
   */
  alsoMatches?: string;
  /** Lower-case words a short query word (1–2 characters) matches only whole: a connection's old badge ("pg"). */
  alsoWords?: readonly string[];
  /**
   * Lower-case text whose letters, in order, may match like the label's own (a connection: its old label "[pg] dev -
   * sales", so "pgdev" still finds it). Never the engine names: their many letters would match nearly any short word.
   */
  alsoFuzzy?: string;
  run: () => void;
}

/**
 * A match through `alsoMatches` / `alsoWords` (the engine's names, the old badge): below every match in the row's own
 * label (prefix near 100, substring 40–60, letters in order 20), so "post" lists "Dev - Pos totals" before a PostgreSQL
 * "Prod - Orders". Shorter labels first among them, as among prefix matches (6–15). `alsoFuzzy` letters in order: 5.
 */
const ALSO_MATCH_SCORE = 15;
const ALSO_FUZZY_SCORE = 5;
/** A query word shorter than this matches an engine's names only as a whole badge: "se" or "te" while typing would
 *  otherwise pull in every SQL Server, SQLite and ClickHouse row. */
const ENGINE_WORD_MIN = 3;

function itemScore(i: Item, q: string): number {
  const own = score(i.label, q);
  const also = i.alsoMatches;
  if (!q || !also || own > 0) return own;
  // Every word of the query, in any order, in the label or (3+ characters) the engine's names and old badge, or equal
  // to the old badge: "pg dev", "postgresql analytics".
  const label = i.label.toLowerCase();
  const found = (w: string) => label.includes(w) || (w.length >= ENGINE_WORD_MIN ? also.includes(w) : !!i.alsoWords?.includes(w));
  if (q.split(" ").filter(Boolean).every(found)) return ALSO_MATCH_SCORE - Math.min(label.length, 900) / 100;
  // Its letters in order, as the label's own subsequence match: "pgdev" still finds "[pg] dev - …". Not under 3
  // characters either: "se" would find the "s" of "[sl]" and the "e" of "dev".
  return q.length >= ENGINE_WORD_MIN && i.alsoFuzzy && isSubsequence(i.alsoFuzzy, q) ? ALSO_FUZZY_SCORE : 0;
}

function isSubsequence(l: string, q: string): boolean {
  let j = 0;
  for (const ch of l) if (ch === q[j]) j++;
  return j === q.length;
}

function score(label: string, q: string): number {
  if (!q) return 1;
  const l = label.toLowerCase();
  if (l.startsWith(q)) return 100 - l.length / 100;
  const i = l.indexOf(q);
  // Floored: a match far into a long label (a snippet's title) still ranks above letters in order, and is never dropped.
  if (i >= 0) return Math.max(40, 60 - i / 10);
  return isSubsequence(l, q) ? 20 : 0;
}

export function Palette() {
  const palette = useUi((s) => s.palette);
  const tab = useActiveTab();
  const profiles = useProfiles((s) => s.profiles);
  const servers = useConnections((s) => s.servers);
  // Go to object searches the active query tab's database; with none in front, the last tab's, the one the top bar
  // shows and a new query opens in (a pick opens a new query there either way).
  const lastShown = useLastBinding(!!tab);
  const objTarget = tab ?? (lastShown?.database ? lastShown : undefined);
  const disconnected = useConnections((s) => (objTarget?.profileId ? !!s.disconnected[objTarget.profileId] : false));
  // Change database with no query tab in front lists the databases of the server a new query opens on (the last tab's,
  // as the top bar shows it); a pick opens a new query there. Not useLastBinding on purpose: it needs no database, and
  // a server the user disconnected stays the target so the list can offer "Connect" (Palette.test "offers to connect").
  const last = useTabs((s) => (tab ? undefined : s.lastBinding));
  const dbTarget = tab ?? (last?.profileId && profiles.some((p) => p.id === last.profileId) ? last : undefined);
  const dbOffline = useConnections((s) => (dbTarget?.profileId ? !!s.disconnected[dbTarget.profileId] : false));
  // A session-owned engine's tab (SQLite) searches its own session's view (Phase D0d).
  const snapKey = tabSnapKey(objTarget);
  const snap = useSnapshots((s) => (snapKey ? s.entries[snapKey] : undefined));
  const tabs = useTabs((s) => s.tabs);
  const snippetLib = useSnippets();
  const [q, setQ] = useState("");
  const [sel, setSel] = useState(0);
  const input = useRef<HTMLInputElement>(null);
  const [mode, setMode] = useState(palette?.mode ?? "commands");

  useEffect(() => {
    if (!palette) return;
    setMode(palette.mode);
    setQ(palette.initial ?? (palette.mode === "commands" ? ">" : ""));
    setSel(0);
    setTimeout(() => input.current?.focus(), 0);
    // Opening the list reconnects a server that was never connected, never one the user disconnected.
    if (palette.mode === "databases" && dbTarget?.profileId && !servers[dbTarget.profileId] && !dbOffline) void useConnections.getState().connect(dbTarget.profileId);
    if (palette.mode === "snippets") void useSnippets.getState().load();
    // A tab loads its schema when it opens; the last tab's may not be loaded (closed before it was, or a restart since).
    if (!tab && (palette.mode === "objects" || palette.mode === "commands")) ensureTabSnapshot(objTarget);
  }, [palette]);

  const close = () => useUi.getState().setPalette(null);

  const items: Item[] = useMemo(() => {
    if (!palette) return [];
    const query = q.replace(/^>/, "").trim().toLowerCase();
    const effective = q.startsWith(">") ? "commands" : mode === "commands" ? "objects" : mode;
    let list: Item[] = [];
    if (effective === "commands") {
      list = commands.filter((c) => c.enabled?.() !== false).map((c) => ({
        id: c.id, label: c.title, detail: c.category, hint: keysFor(c).map(displayKeys).join("  "), run: () => void c.run(),
        alsoMatches: c.keywords ? `${c.title} ${c.keywords.join(" ")}`.toLowerCase() : undefined,
        alsoWords: c.keywords?.flatMap((k) => k.toLowerCase().split(" ")).filter((w) => w.length < ENGINE_WORD_MIN), // ">no limit"
      }));
    } else if (effective === "objects") {
      const objs = disconnected ? [] : (snap?.snapshot?.objects ?? []);
      list = objs.map((o) => ({
        id: `o${o.id}`,
        label: `${o.schema}.${o.name}`,
        detail: o.kind,
        hint: o.kind === "table" || o.kind === "view" ? "Enter: select top 1000" : "Enter: modify",
        run: () => {
          if (!objTarget?.profileId || !objTarget.database) return;
          const ref = { schema: o.schema, name: o.name, kind: o.kind, objectId: o.id };
          if (o.kind === "table" || o.kind === "view") void scriptObject(objTarget.profileId, objTarget.database, ref, "selectTop", true);
          else void openDefinition(objTarget.profileId, objTarget.database, ref, true);
        },
      }));
      // Open tabs are also navigable.
      list.push(...Object.values(tabs).map((t) => ({ id: `t${t.id}`, label: t.title, detail: "open tab", run: () => activateTab(t.id) })));
      const why = disconnected ? "Disconnected: connect the server to search its objects" : objTarget?.profileId ? "Metadata is loading…" : tab ? "Connect the tab to a database to search objects" : "Open a query on a database to search its objects";
      if (!objs.length && !query) list.unshift({ id: "none", label: why, run: () => {} });
    } else if (effective === "databases") {
      const pid = dbTarget?.profileId;
      const conn = pid && !dbOffline ? servers[pid] : undefined;
      const currentDb = dbTarget?.database ?? (pid ? (profiles.find((p) => p.id === pid)?.databaseDefault ?? conn?.database) : undefined);
      list = (conn?.status === "connected" ? conn.databases : []).map((d) => ({
        id: d.name, label: d.name, detail: d.isSystem ? "system" : d.state ?? "", hint: d.name === currentDb ? "current" : undefined,
        run: () => {
          if (tab) void changeDatabase(tab.id, d.name);
          else if (pid) newQueryTab({ profileId: pid, database: d.name });
        },
      }));
      if (!pid) {
        list = [{ id: "c", label: "Choose a connection first", detail: "Enter: connections", run: () => useUi.getState().setPalette({ mode: "connections" }) }];
      } else if (dbOffline) {
        list = [{ id: "c", label: "Disconnected. Connect to list databases", detail: "Enter: connect", run: () => void useConnections.getState().connect(pid).then((ok) => ok && useUi.getState().setPalette({ mode: "databases" })) }];
      } else if (conn?.status === "error") list = [{ id: "c", label: conn.error ?? "Connection failed", run: () => {} }];
      else if (conn?.status !== "connected") list = [{ id: "c", label: "Connecting…", run: () => {} }];
    } else if (effective === "snippets") {
      const pid = tab ? tab.profileId : lastShown?.profileId;
      const dialect = dialectOf(profiles.find((p) => p.id === pid)?.engine);
      list = snippetsFor(snippetLib.snippets, dialect).map((s) => ({
        id: s.id, label: `${s.prefix} — ${s.title}`, detail: s.builtIn ? "built-in" : s.tags.join(", "), hint: "Enter: insert",
        run: () => void import("../snippets/snippetActions").then((m) => m.insertSnippet(s)),
      }));
      if (!list.length) list = [{ id: "none", label: snippetLib.error ?? (snippetLib.loaded ? "No snippets yet: use \"Save selection as snippet\"" : "Loading snippets…"), run: () => {} }];
    } else if (effective === "surround") {
      list = (palette.choices ?? []).map((c) => ({ ...c, hint: "Enter: surround" }));
    } else if (effective === "connections") {
      list = profiles.map((p) => {
        const label = `${envLabel[p.environment]} - ${p.name}`;
        // An engine this build does not know is searched as "unknown engine", never as the default engine (SQL Server).
        const mark = markEngine(p);
        const traits = mark === "unknown" ? undefined : engineTraits(p.engine);
        const badge = traits ? engineBadge(p).toLowerCase() : undefined;
        const oldLabel = badge ? `[${badge}] ${label}`.toLowerCase() : label.toLowerCase();
        const names = traits ? `${traits.label} ${traits.shortLabel}` : UNKNOWN_ENGINE_NAME;
        return {
        id: p.id, label, engine: mark, alsoMatches: `${oldLabel} ${names}`.toLowerCase(), alsoWords: badge ? [badge] : undefined, alsoFuzzy: oldLabel,
        detail: `${p.host ?? ""}${p.port ? `:${p.port}` : ""}`, color: envColor(p),
        hint: servers[p.id]?.status === "connected" ? "connected" : undefined,
        run: () => {
          if (tab) void changeConnection(tab.id, p.id);
          else newQueryTab({ profileId: p.id });
        },
        };
      });
      list.push({ id: "new", label: "+ New connection profile…", run: () => useUi.getState().openDialog({ kind: "profile" }) });
    }
    return list
      .map((i) => ({ i, s: itemScore(i, query) }))
      .filter((x) => x.s > 0)
      .sort((a, b) => b.s - a.s)
      .slice(0, 200)
      .map((x) => x.i);
  }, [palette, q, mode, snap?.version, profiles, servers, disconnected, tab?.id, tab?.profileId, tab?.database, lastShown?.profileId, objTarget?.profileId, objTarget?.database, dbTarget?.profileId, dbTarget?.database, dbOffline, tabs, snippetLib]);

  if (!palette) return null;
  if (palette.mode === "tabs") return <TabList onClose={close} only={palette.only} />;
  const placeholder =
    mode === "commands" ? "Type a command…" : mode === "objects" ? `Go to object in ${escapeForDisplay(objTarget?.database ?? "…")} (type > for commands)` : mode === "databases" ? "Switch database…" : mode === "snippets" ? "Insert snippet…" : mode === "surround" ? "Surround the selection with…" : "Switch connection…";
  const run = (i: Item | undefined) => {
    if (!i) return;
    close();
    try {
      i.run();
    } catch (e) {
      toast("error", String(e));
    }
  };
  return (
    <div className="q-modal-backdrop fixed inset-0 z-40" onMouseDown={(e) => e.target === e.currentTarget && close()}>
      <div className="q-palette-in absolute left-1/2 top-[64px] -translate-x-1/2 w-[620px] max-w-[92vw] bg-raised border border-line rounded-lg shadow-2xl overflow-hidden">
        <input
          ref={input}
          className="w-full bg-panel px-3 py-2.5 text-[13px] text-fg outline-none border-b border-line-strong"
          placeholder={placeholder}
          aria-label={placeholder}
          role="combobox"
          aria-expanded="true"
          aria-autocomplete="list"
          aria-controls="q-palette-list"
          aria-activedescendant={items[sel] ? `q-palette-${sel}` : undefined}
          value={q}
          onChange={(e) => {
            setQ(e.target.value);
            setSel(0);
          }}
          onKeyDown={(e) => {
            if (e.key === "Escape") close();
            else if (e.key === "ArrowDown") { e.preventDefault(); setSel((s) => Math.min(items.length - 1, s + 1)); }
            else if (e.key === "ArrowUp") { e.preventDefault(); setSel((s) => Math.max(0, s - 1)); }
            else if (e.key === "Enter") { e.preventDefault(); run(items[sel]); }
          }}
        />
        <div id="q-palette-list" role="listbox" aria-label={placeholder} className="max-h-[50vh] overflow-y-auto py-1">
          {items.map((i, k) => (
            <div
              key={i.id}
              id={`q-palette-${k}`}
              role="option"
              aria-selected={k === sel}
              ref={(el) => { if (k === sel && el) el.scrollIntoView({ block: "nearest" }); }}
              className={`px-3 py-1.5 flex items-center justify-between gap-3 cursor-default ${k === sel ? "bg-accent/25 q-hl" : "hover:bg-hover"}`}
              onMouseEnter={() => setSel(k)}
              onMouseDown={(e) => { e.preventDefault(); run(i); }}
            >
              <span className="truncate flex flex-1 items-center gap-2 min-w-0" style={i.color ? { color: i.color } : undefined}>
                {i.engine && <EngineLogo engine={i.engine} size={14} />}
                {/* Beside a detail the label keeps its whole width up to 75 % of the row and the detail takes the rest, so
                    the label never loses a sliver to it and the detail never shrinks to nothing behind a dangling gap.
                    The share is of the row because the parent fills it (flex-1): sized to its content instead, it would
                    cut labels that have room. */}
                <span className={`${i.detail ? "shrink-0 max-w-[75%]" : "min-w-0"} truncate text-fg q-mono text-[12px]`} style={i.color ? { color: i.color } : undefined}>{escapeForDisplay(i.label)}</span>
                {i.detail && <span className="min-w-0 truncate text-muted text-[11px]">{escapeForDisplay(i.detail)}</span>}
              </span>
              {i.hint && <span className="q-kbd shrink-0">{i.hint}</span>}
            </div>
          ))}
          {!items.length && <div className="px-3 py-3 text-muted">No matches.</div>}
        </div>
      </div>
    </div>
  );
}

/** The glyph each status kind shows before its text (§13 S6): the kind never rests on its color alone. */
export const KIND_ICON: Record<Toast["kind"], IconName> = { error: "errorCircle", warn: "alert", success: "check", info: "info" };
/** Said before an error or a warning, so its kind does not rest on its color alone. */
const TOAST_PREFIX: Partial<Record<Toast["kind"], string>> = { error: "Error: ", warn: "Warning: " };

/**
 * The toasts (M20): screen readers hear each one through the app's Announcer (store/ui); this list is what is seen.
 * Their time stops while the pointer is over them or focus is inside them; each has a Dismiss button, and a click on
 * one that selects no text dismisses it too.
 */
export function Toasts() {
  const toasts = useUi((s) => s.toasts);
  const box = useRef<HTMLDivElement>(null);
  const hold = useUi.getState().holdToasts;
  // A dismissed toast took focus with it (no blur follows a removed element): the time runs again.
  useEffect(() => {
    if (!box.current?.contains(document.activeElement)) hold("focus", false);
  }, [toasts, hold]);
  const dismiss = (id: number, fromKeyboard: boolean) => {
    const next = toasts[toasts.findIndex((t) => t.id === id) + 1] ?? toasts.at(-2);
    useUi.getState().dismissToast(id);
    if (fromKeyboard && next && next.id !== id) requestAnimationFrame(() => box.current?.querySelector<HTMLElement>(`[data-q-toast="${next.id}"] button`)?.focus());
  };
  return (
    <div
      ref={box}
      role="region"
      aria-label="Notifications"
      className="fixed right-4 bottom-8 z-50 space-y-2 w-[380px]"
      onPointerEnter={() => hold("pointer", true)}
      onPointerLeave={() => hold("pointer", false)}
      onFocus={() => hold("focus", true)}
      onBlur={(e) => !box.current?.contains(e.relatedTarget as Node | null) && hold("focus", false)}
    >
      {toasts.map((t) => (
        <div
          key={t.id}
          data-q-toast={t.id}
          onClick={(e) => {
            if (e.target instanceof Element && e.target.closest("button")) return;
            if (window.getSelection()?.isCollapsed !== false) useUi.getState().dismissToast(t.id);
          }}
          data-kind={t.kind}
          className="q-toast q-toast-in pl-2.5 pr-1 py-1.5 rounded-lg shadow-xl text-[12px] select-text cursor-default flex items-start gap-2"
        >
          <span aria-hidden className="q-kind-glyph pt-[3px]">
            <Icon name={KIND_ICON[t.kind]} size={13} strokeWidth={2.2} />
          </span>
          <span className="flex-1 min-w-0 py-0.5 break-words">
            {TOAST_PREFIX[t.kind] && <span className="sr-only">{TOAST_PREFIX[t.kind]}</span>}
            {t.text}
            {(t.count ?? 1) > 1 && (
              <>
                <span aria-hidden className="ml-1.5 opacity-75 tabular-nums">×{t.count}</span>
                <span className="sr-only">, {t.count} times</span>
              </>
            )}
          </span>
          {t.action && (
            <button
              type="button"
              className="q-btn h-[22px] shrink-0 self-center"
              onClick={(e) => {
                // Dismissed even if the action throws; from the keyboard, focus moves on as Dismiss moves it.
                try {
                  t.action!.run();
                } finally {
                  dismiss(t.id, e.detail === 0);
                }
              }}
            >
              {t.action.label}
            </button>
          )}
          <button
            type="button"
            className="q-icon-btn shrink-0"
            aria-label="Dismiss"
            title="Dismiss"
            onClick={(e) => dismiss(t.id, e.detail === 0)}
          >
            <Icon name="close" size={12} strokeWidth={2.2} />
          </button>
        </div>
      ))}
    </div>
  );
}

/** The one-line notice under the top bar (engine stopped or restarted, a damaged file); read at once when it appears (store/ui). */
export function Banner() {
  const banner = useUi((s) => s.banner);
  if (!banner) return null;
  return (
    <div
      role="region"
      aria-label={banner.kind === "error" ? "Error notice" : "Notice"}
      data-kind={banner.kind}
      className="q-banner q-banner-in min-h-[30px] py-1 pl-3.5 pr-4 flex items-center justify-between gap-3 text-xs shrink-0"
    >
      <span className="min-w-0 select-text flex items-center gap-2">
        <span aria-hidden className="q-kind-glyph">
          <Icon name={KIND_ICON[banner.kind]} size={13} strokeWidth={2.2} />
        </span>
        <span>{banner.text}</span>
      </span>
      <div className="flex gap-2 shrink-0">
        {banner.action && <button className="q-btn h-[22px]" onClick={banner.action.run}>{banner.action.label}</button>}
        <button className="q-btn q-btn-ghost h-[22px]" onClick={() => useUi.getState().setBanner(null)}>Dismiss</button>
      </div>
    </div>
  );
}
