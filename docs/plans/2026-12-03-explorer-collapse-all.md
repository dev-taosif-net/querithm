# Object Explorer: Collapse all button (2026-12-03)

## Goal
One click folds the whole Object Explorer, like VS Code's "Collapse All". Today the action exists only as an item in
the header's ⋯ View options menu (`src/explorer/Explorer.tsx`, `viewItems`), which users do not find, and it leaves
group and environment rows open, so they still click row by row.

## User-visible behaviour
- A **Collapse all** icon button in the Explorer header, between Connect… (+) and View options (⋯).
- A click folds every row: servers, databases, folders and objects close, and every group row and environment row
  (Group by environment, Show groups) closes too. The tree shows only its top-level rows.
- Kept: search text, kind filter, folder filters ("Tables 6 / 686" shows again when the folder reopens), loaded
  catalogs and object details (reopening reads nothing that is cached).
- Selection moves to the nearest row still shown (existing fallback) and scrolls into view. Focus stays where it was.
- A server the user connects afterwards still opens one level and its group / environment rows (unchanged).
- The folded expansion is saved with the workspace like any other collapse.

## UI/UX spec
- Icon `collapseAll` in `src/app/icons.tsx`: two stacked boxes with a minus (house style: 24 px grid, round stroke,
  currentColor), drawn at 15 px like its neighbours. Class `q-tb !h-6 !min-w-6 !px-0`, `aria-label="Collapse all"`.
- **States**
  - No profiles (first run): the button is not shown (nothing to fold).
  - Nothing open: `aria-disabled`, title "Collapse all (nothing is expanded)"; a click does nothing.
  - Search showing results: `aria-disabled`, title "Collapse all (clear the search first)" — the result list ignores
    the tree's expansion, so a click would change nothing visible.
  - Normal: title "Collapse all (Ctrl+←)".
  - Owner decision (2026-12-03, after the first build): the old ⋯ menu item is removed, so the action is not offered twice.
- **Width**: the button stays at every width, because it is now the only pointer path; near 200 px the title is cut
  with "…". The full title "OBJECT EXPLORER" now needs 280 px (was 260) because the header holds one more
  button; below that it reads "EXPLORER".
- **Keyboard**: Ctrl+← (⌘+← on macOS) in the tree runs Collapse all (VS Code's `list.collapseAll`); it joins
  `EXPLORER_TREE_KEYS`. Plain ← is unchanged. No global default key: Ctrl+← is word-left in the editor.
  Palette: "Object explorer: collapse all" (`view.explorer.collapseAll`).
- Theme: existing tokens only (the button reuses `q-tb`).

## Design
- `src/explorer/collapseAll.ts`: `collapseAll()` reads every profile's group / environment head keys
  (`headsOf(p, { showGroups: true, groupByEnv: true })`, plus every environment kind) and does **one** store write
  `{ expanded: ∅, collapsedEnvs, collapsedGroups }`; it writes nothing when nothing would change (no tree rebuild, no
  workspace autosave). Its own module so `explorerState.ts` stays free of value imports from the profile / tree
  modules (no import cycle). The header button, Ctrl+← and the palette command all call it.
- Enabled state: `useMemo` over `expanded.size > 0 || tree.rows.some(r => r.expanded)`. Rows left open under a folded
  server count too, because ← on a server keeps them. The scan stops at the first open top-level row. Explorer already
  subscribes to the whole explorer store, so there is no new subscription.
- A server the user connects later opens its group and environment rows (the connect effect now also clears the
  environment row, as `openedHeads` does).

## Contract / sidecar
None. Pure webview change; no RPC, no Rust.

## Per-engine notes
Engine-agnostic (key-based), but tree shapes differ (SQL Server server objects, Oracle links/packages, PostgreSQL
foreign servers, file engines' flat databases). Vitest covers all six: mssql, pg, mySql, oracle, sqlite, duckDb.

## Failure paths
- Details / catalog loads in flight: a reply after collapse is cached (writes are keyed to their own request); the
  `need*` lists are empty, so nothing new loads. No cancel needed.
- Server reconnecting: its cached subtree folds like any other; the auto-connect effect reopens only on a user connect.

## Tests
- `src/explorer/__tests__/collapseAll.test.ts`: clears expanded; folds group, group-environment and environment heads;
  keeps query / kind / folderFilters / details; a second call writes nothing.
- `src/explorer/__tests__/Explorer.test.tsx`: per engine (6) — open several levels, click the button, only the server
  row remains and is selected; Ctrl+← does the same and keeps focus in the tree; plain ← still folds one row.
  Disabled states (nothing open, search), hidden with no profiles, kept at 200 px, absent from the ⋯ menu; groups + environments fold.
- `src/app/__tests__/commands.test.ts`: the palette command exists and has no default key.
- Smoke (`scripts/bench/smoke-ui.mjs`): after the Explorer steps, click Collapse all and assert no tree item is
  expanded.

## §14
Extend row 33 with `33collapse`: Collapse all with the 20,000-table folder open → next frame, median of 5, target
≤ 33 ms (`window.__bench.explorerTree`). The bench saves and restores the user's expansion around the step.

## §16
None: this follows §10 / §12; ARCHITECTURE.md header row, §10 text and the shortcut table are updated.
