# Show that the app is working (busy feedback for actions)

Status (2026-12-03): **slices A, B and C built** (`src/app/busy.ts`, `BusyStatus.tsx`; tests in
`src/app/__tests__/busy.test.tsx`, `actions.test.ts` "busy feedback", `Bars.test.tsx`, `Explorer.test.tsx`,
`SchemaCompareTab.test.tsx`). Left open (docs/OPEN-ITEMS.md "Busy feedback"): a browser check and smoke step.
2026-12-07: Cancel for Script as / Modify / Count rows and a tab's "Connecting…" (decision 4 superseded, §16 "Cancel
for metadata calls"), closed tabs leave the status bar, database switches serialized per tab, and the grid's Review SQL
says "Preparing the SQL…" during its first read. Owner request: "Many places have no loading. Script as takes a
while, but there is no way to tell that it is working."

## 1. Problem

The 2026-11-06 loading pass (§16 "Loading feedback") covered startup, Run, import, ERD and cell values. Everything
else that waits on the background service still shows **nothing** between the click and the result:

- **The menu closes, then nothing happens until a tab opens.** Script as ▸ any kind, Modify, Select top 1000,
  Go to definition (F12), palette object Enter all call `scriptObject` / `openDefinition`
  (`src/app/actions.ts:1152`, `:1186`) fire-and-forget. If the Explorer has no session, `sessionFor`
  (`src/store/connections.ts:286`) first runs a full connect, which can take seconds over SSH or TLS.
- **Clicking again opens it again.** There is no in-flight guard. A second click on Script as / Modify opens a
  duplicate tab, and a second Select top 1000 also runs twice.
- **A tab's first Run has a gap.** `ensureSession` (`actions.ts:339`) opens a session before `startExecutionView`
  sets `busy`. While it runs, the Run button still says Run, the tab shows no spinner, and a second F5 can open a
  second session and run the query twice.
- **Nothing shows that something is running.** The status bar shows only the active tab's run, TX, trace and engine
  health. There is no pending toast.

The full list (about 45 actions, with `file:line`, RPC and expected speed) is in §6.

## 2. Decisions

1. **One shared tracker, not one-off flags.** Add `src/app/busy.ts`: `trackBusy(key, label, work, opts)`. It
   - **dedupes**: if the same key is already running, it returns that promise, so the duplicate tab can't happen. Keys
     look like `script:<profile>:<db>:<objectId|schema.name>:<kind>`.
   - **delays the indicator by 180 ms**, the same delay as `BusySpinner`, so fast actions never flash.
   - **always clears**, in `finally`, on success, error, a closed tab or a sidecar restart (pending RPCs reject).
   - **stores only `{key, label, startedAt, source}`** in a small Zustand slice, updated at start and end only.
     There is no per-frame update; the elapsed seconds tick inside the one component that shows them.
2. **Show it in two places:**
   - **Where you clicked.** The Explorer row that started the action gets the same spinner as "Connecting…", with
     a short label ("Scripting…", "Opening…", "Counting rows…"). The row is found by `source` (profile/db/object).
   - **One place you can always see.** A status bar item: spinner + label + elapsed seconds after 1 s
     ("Scripting CREATE sales.Orders… 3 s"), and "+2 more" when several run. It has `role="status"`, and
     `aria-live` is polite only on start.
3. **No placeholder tab.** Opening an empty "Scripting…" tab right away was rejected. It flickers on fast actions,
   has to be closed again on errors, and pushes the preview-tab logic (`actions.ts:1120`) into a third state.
4. **No Cancel in this plan** (superseded 2026-12-07: `meta.cancel` with a `cancelId`, ARCHITECTURE §16). `meta.script` / `meta.definition` take no cancellation today. Adding it means
   contract and sidecar work on all six engines. That becomes an OPEN-ITEMS entry. `src/ipc/client.ts` has no
   timeout of its own, so a hung metadata call shows a busy item that keeps counting. That is still better than
   showing nothing, and the Cancel entry covers it.
5. **Buttons use what exists.** Every dialog or toolbar button that waits uses `BusyButtonContent` and is disabled
   while busy (no width change, §16). Don't add a new spinner style.
6. **No regex, no new dependency, no sidecar or contract change** for slices A–C. This is UI only.

## 3. Slices

### Slice A: the tracker + Explorer actions (biggest gap)

- `src/app/busy.ts` + store slice + `ActivityStatus` in `StatusBar.tsx`; Explorer row label/spinner from `source`.
- Wire through `trackBusy`: Script as (all kinds, "CREATE with body"), Modify, Modify trigger function (two RPCs, one
  busy entry), Select top 1000 (menu, double-click, Enter), dbLink/foreignServer CREATE, Count rows, linked-server
  Test connection (replace its own `testingLinked` set), Use in active tab / Change database, Disconnect,
  Dependencies ▸ item, Go to definition (F12), palette object Enter, Usages-panel object hit.
- Change database: the top bar shows "Switching to <db>…" until the reply arrives.

### Slice B: query tab

- `ensureSession` sets a tab state `connecting`. The Run button shows "Connecting…" (`BusyButtonContent`), the tab
  header shows its spinner, and the status bar shows "Connecting to <profile>…". It is deduped per tab, so a double F5
  waits on the same open and runs once.
- Same tracker for: Explain / Actual plan, Tx Begin / Commit / Rollback (buttons disabled while waiting), Start/stop
  Trace, Apply procedure (no second ALTER), Compare with server, Find usages / Rename at the cursor, USE banner
  "Switch tab to <db>".
- **Bugs fixed in this slice** (each gets a failing test first):
  - `compareWithServer` (`actions.ts:1266`) has no try/catch, so an error is silent. It should show a toast.
  - `applyProcedure` (`actions.ts:1208`) calls `sessionFor` outside its try, so a failed connect is an unhandled
    rejection with no toast.

### Slice C: tools, results and dialogs

- Results: export (xlsx/csv/tsv/json, all sets) shows "Building export…" while the worker runs; Review SQL gets a
  label; opening a truncated cell shows "Loading value…" on the cell's row.
- Data compare: Compare keeps the old results visible and dims them, with "Starting…" (today `setStart(null)`
  blanks them). The button is disabled while starting, and Open sync script is busy.
- Schema compare: object diff / migration SQL show "Updating…" over the stale text. **Bug:** "Open in query tab"
  stays enabled on the stale migration (`SchemaCompareTab.tsx:351`); it should be disabled until the new SQL arrives.
  Save… is busy.
- ERD: Load row counts and PNG/SVG export are busy. Monitor: History Export, Deadlocks .xdl and the history scrubber
  are busy. Notebook Export is busy.
- Dialogs: ExecProc (Oracle) Execute / Script to new tab; History dialog list ("Loading…", not "Nothing found."
  while waiting), opening an entry, and retention Save; Import wizard "Regenerate CREATE TABLE" shows status on the
  target step and "Import N rows" shows its label; GroupManager buttons; About ▸ Copy diagnostics.

## 4. Failure behaviour (CLAUDE.md §4)

| Case | What happens |
|---|---|
| RPC fails | busy clears in `finally`; the existing error toast shows; no tab is opened |
| Sidecar crash / restart | pending RPCs reject → busy clears; the status item never sticks |
| Tab closed while its first session opens | `connecting` cleared; the opened session is closed (already the `ensureSession` path) |
| Disconnect while scripting | `sessionFor` / the RPC rejects → busy clears, toast "Disconnected…" |
| Same action clicked twice | second click joins the first: one tab, one run |
| Very slow server | the status item counts seconds; nothing blocks other tabs |

## 5. Tests and measurement

- **Vitest, `src/app/__tests__/busy.test.ts`:** dedupe, the 180 ms delay with fake timers, clear on success/error,
  several entries plus "+N more", no store write between start and end.
- **Per action:** a delayed-RPC fake shows the row/status label, then exactly one tab. Script as / Modify cases for
  **each engine** (SQL Server, PostgreSQL, MySQL/MariaDB, Oracle incl. package body, SQLite where routines don't
  exist, DuckDB), because labels and available kinds differ.
- **Regression tests** for the three bugs above; for "double F5 on a fresh tab runs once"; and for "double-click
  Script as opens one tab".
- **E2E:** extend `scripts/bench/smoke-ui.mjs` with Script as ▸ CREATE: busy label visible, then one tab.
- **§14:** add a row "action feedback ≤ 200 ms after click (indicator visible after 180 ms)", measured with fake
  timers in Vitest plus one smoke-ui timing. Run `pnpm bench` for the typing and grid-scroll rows, to show that the
  status bar item causes no re-render on the hot paths.
- **§16:** extend the "Loading feedback" row with the tracker, dedupe and no-placeholder-tab decisions.

## 6. Inventory (from the 2026-12-03 sweep)

| Area | Action | Where | Today |
|---|---|---|---|
| Explorer | Script as ▸ all kinds | `menus.ts:95,99` → `actions.ts:1189` `meta.script` | nothing; re-click = duplicate tab |
| Explorer | Select top 1000 | `objectActions.ts:154` → `scriptObject(run)` | nothing, then a second gap on first run |
| Explorer | Modify / Modify trigger function | `objectActions.ts:136,157` → `meta.dependencies`, `meta.definition` | nothing |
| Explorer | Count rows | `menus.ts:177` `meta.rowCounts` | nothing until toast |
| Explorer | Test connection (linked) | `objectActions.ts:60` `meta.testLinkedServer` | nothing until toast (deduped) |
| Explorer | Use in active tab / Change database | `actions.ts:395` `session.changeDatabase` | old db shown until reply |
| Explorer | Disconnect | `actions.ts:310` | row stays "connected" until done |
| Editor | First Run / Plan / Tx Begin | `actions.ts:339` `session.open` | nothing; double F5 can run twice |
| Editor | Commit / Rollback | `tx.commit` / `tx.rollback` | no busy, re-clickable |
| Editor | Go to definition (F12) | `editorActions.ts:31` | nothing; races preview tab |
| Editor | Apply procedure | `actions.ts:1201` | nothing; can ALTER twice; unhandled reject |
| Editor | Compare with server | `actions.ts:1266` | nothing; errors silent |
| Editor | Start/stop Trace | `actions.ts:1356` | nothing until panel opens |
| Results | Export (all formats) | `export.ts:34,55` (worker) | nothing; re-clickable |
| Results | Open truncated cell | `ResultGrid.tsx:947` `query.cell` | nothing until viewer |
| Compare | Data compare start / sync script | `DataCompareTab.tsx:91,114` | results blanked; re-clickable |
| Compare | Schema migration / object diff / Save | `SchemaCompareTab.tsx:280,332,190` | stale text; stale "Open in query tab" |
| ERD | Row counts / PNG / SVG | `ErdTab.tsx:165,175` | nothing |
| Monitor | History export / scrubber / .xdl | `HistoryPane.tsx:28,23`, `DeadlocksPane.tsx:63` | nothing |
| Notebook | Export md/html | `exportNotebook.ts:163` | nothing |
| Dialogs | ExecProc (Oracle), History, Import regenerate, GroupManager, Copy diagnostics | see §3 C | no busy state |

Already fine (leave alone): Connect / Reconnect, Explorer refreshes, Find usages panel, Rename dialog, ERD / Compare /
Activity / Debug tab open, Import, ProfileEditor, PasswordDialog, MoveToGroup, SnippetEditor, Kill, Check for updates,
grid Apply.
