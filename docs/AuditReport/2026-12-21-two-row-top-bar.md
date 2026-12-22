# Two-row top bar (option B, final): audit and implementation plan (2026-12-21)

**Status:** done. S0 to S6 were built on 2026-12-22 (§4); what is left is in [OPEN-ITEMS](../OPEN-ITEMS.md) (§11). The
owner approved the design (§2, decision log §10) on 2026-12-21. On 2026-12-22 the owner answered the four window
questions in §3 (each recommended option).
The §3.2 resize check did not need CI: the shell builds the window without its frame instead of switching it at run
time, and resize from the edges was checked on Windows 11 (§4 S4). This is the one document for this work: the design history (options A, B, C and the reviews) is in §9, and
§11 says how to pick it up. The mockup is the owner's "Querithm title bar merge" design canvas (claude.ai artifacts):
full windows at 1920×1080 dark and 1440×900 light, every state of the two bars, and the row-limit menu.

## 1. What the owner asked

- **The complaint:** the Windows title bar (about 30 px) shows only "Querithm" and three buttons, and the 40 px toolbar
  leaves about 500 px empty at 1920 px.
- **The owner's choice:** two bars, both drawn by the app, each with its own job, with user-friendliness as the top
  priority.
- **The fast loop to keep in mind:** select lines, comment them, run. Users repeat it many times a day.

## 2. The design to build

**Row 1, 32 px.** Drawn by the app in the App Theme's `--q-panel-2`. Its empty space moves the window, and a
double-click on it maximizes or restores.

```
[logo Querithm]   ……drag……   [‹ ›] [ search, centred on the window ]   ……drag……   [History] [Settings] [Update] [─ ▢ ✕]
```

**Row 2, 40 px** (`--q-panel`): the active tab.

```
[+ New query ▾] | [Format] [Comment ▾] | [ENV profile › db │ ▶ Run ▾] [row-limit icon 50k ▾] | [Plan ▾] [Tx]   ……   [ER diagram] [Import] [Compare ▾] [Monitor]
```

**In the editor:** a selection bar appears after a mouse selection. It reads `[comment icon] Comment Ctrl+/ │ ▶ Run selection F5`
(the shortcut hints stay here: the bar exists to teach them).

The rules behind the design (the build detail for each is in its slice, §4):

| Rule | Why |
|---|---|
| The connection strip (environment, profile, database) and Run stay together in row 2, never in row 1 (owner, 2026-12-21) | The connection belongs to the tab, and the eye must see environment and database at the moment it presses Run; Production is loud in this one place only. |
| Comment sits left of the connection strip, next to Format; never beside Run | A mis-click onto Run would run the lines being switched off. On Production a plain SELECT runs without a prompt (default "risky"). |
| Format and Comment are icon-only buttons at every width (owner, 2026-12-21) | Their name and shortcut are in the tooltip and `aria-label`; the icons save room in row 2. |
| Every button uses the app's own icon from [icons.tsx](../../src/app/icons.tsx): `comment` (never `//`), `settings`, `history`, `back`, `forward`, `search`, `download`, `format`, `plan`, `transaction`. The one new icon is `rowLimit`, drawn in the same style | `//` is not SQL; the mockup's first gear looked like a dark-mode sun. Users already know these icons. |
| Run shows no `F5` text (owner, 2026-12-21); the shortcut is in its tooltip and `aria-label`. The freed width (about 24 px at each breakpoint) goes to the connection profile name, now `--q-fg` at 12 px instead of muted 11 px | The profile name is what people read to know where they are; Run's width now fits only `■ Cancel`, so Run ⇄ Cancel never shifts. |
| Run shows its scope with a small count on its corner: none / `2` / `2 --` (comments only, warn colour) | The user sees what F5 will send before pressing it, and the corner count never changes the button's width. |
| The row limit is an icon and a number, no words (owner, 2026-12-21): rows stopping at a line, then `50k ▾`. Always in quiet colours (owner, 2026-12-21): the same look at the default, at a changed value and at No limit (`∞`) | "Rows 50,000" read as a count; the word "Max rows" took room. The tooltip and `aria-label` give the words. |
| The row limit is set **only** from this chip; the Settings row "Rows fetched per result set" is removed (owner, 2026-12-21) | One place to set it, beside Run, which it affects. |
| TX chip last in its group; Commit and Roll back separate, 4 px apart | Opening a transaction moves no button under the pointer. |
| History, Settings and Update in row 1; Update accent blue, only while waiting. Back and Forward sit just left of the search (owner, 2026-12-21) | History is app-wide (see §3.4). Amber stays for TX and warnings. The arrows belong with navigation, next to the search. |
| Settings opens from the gear in row 1, from Ctrl+, and from the palette (`> Settings`); it stays a dialog, as today | Only the button's place changes. |
| Controls never hide: greyed in place with the reason in the tooltip | A stable layout and an honest reason. |
| Labels drop below 1440 px; the database tools fold into `Tools ▾` below 1280 px; below 1100 px Commit, Roll back and Update show icons only | It fits 960 px with Production, an open transaction and an update waiting (checked on paper; measured in S6 for both layouts: the two-row layout fits as planned, with Update keeping its word; the one-row layout needed later steps, ARCHITECTURE §16 "The one-row layout's widths"). |

## 3. Window decisions (owner, 2026-12-22: the recommended option on all four)

1. **Windows 11 snap-layout flyout: accepted as lost for v1.** With app-drawn window buttons, hovering Maximize no
   longer shows the layout menu. Win+Z, drag-to-top snap and Win+arrows keep working.
   - S4 records the loss in OPEN-ITEMS (§8) and the release notes name it (S6).
   - The fix is a Win32 "input sink" child window, about 200 lines of unsafe Rust, testable only in CI. It is a
     separate spike, not part of this plan.
2. **A "Title bar" setting: `Querithm (two rows)` / `System`, applied at the next start: yes.** VS Code has the same
   switch.
   - It is the escape hatch if the frameless window misbehaves on someone's machine: odd DPI, a remote desktop, a
     window manager.
   - It follows the `theme.rs` pattern: the webview tells the shell, the shell keeps one line in `<config>/chrome`, and
     it applies `set_decorations` before the window is shown. About 30 Rust lines.
   - **Verify in CI** that resize borders work when decorations are switched off at runtime before the window is
     shown. If they do not, fall back to two config files plus a restart that picks the file.
   - **As built (S4):** neither. The shell builds the main window itself, from its `tauri.conf.json` entry, with the kept
     frame (ARCHITECTURE §16 "Two-row title bar"), so nothing is switched at run time; resize from the edges was checked on
     Windows 11 with a local build.
3. **Linux and the "System" style: the native frame stays on Linux by default**, because without it there is no shadow
   and resize edges are unreliable on Wayland.
   - With the native frame, row 1 would only add height. So under "System" the app uses a **one-row layout**: row 1's
     items (search, History, Settings, Update) join the right end of row 2, as today.
   - The same rule applies in the browser dev mode.
4. **History's row: row 1.** The owner first placed it in row 2; the review moved it to row 1 because its dialog lists
   every connection, and the owner kept it there. Moving it back is one line.

## 4. Slices, in order (each one shippable alone, with its tests)

The order puts the user-visible wins that need no frameless window first, so the risky part (S4) lands last and alone.

### S0: bug, F5 on a comments-only selection (first, independent)

- **Done 2026-12-22.** [runnable.ts](../../src/editor/runnable.ts) reads the text with the engine's lexer tokens; Run,
  Run current statement, Explain / actual plan and notebook cells send nothing for a comments-only text and say why
  (ARCHITECTURE §7 "A text with no code is not sent"). The sidecar needed no refusal: every engine's classifier reads such
  a text as no statement (`CommentsOnlyRunTests`). The UI smoke has the select, Ctrl+/, F5 step on SQLite.

- **Read in code, not yet reproduced** (OPEN-ITEMS 2026-12-21, "Editor + Run"):
  - After Ctrl+/ the selection stays ([smartComment.ts:1056](../../src/editor/smartComment.ts#L1056)).
  - `executableText` returns it ([editors.ts:447](../../src/editor/editors.ts#L447)).
  - `runQuery` skips only empty text ([actions.ts:655](../../src/app/actions.ts#L655)).
  - So comments alone reach the server.
- **Step 1:** reproduce in the app on SQLite.
- **Step 2:** write a regression test that fails before the fix.
- **Step 3, the fix:** when the text to run has **no executable token**, run nothing and toast "The selection is only
  comments. Press Esc, then F5 to run the script."
  - Never fall back silently to the whole script: on Production that would be dangerous.
- **Detection uses each engine's lexer tokens, never a regex over SQL (CLAUDE.md §2).**
  - The rules differ by engine: MySQL / MariaDB / TiDB take `#` and need a space after `--`; the others have their own
    block-comment and hint rules.
  - Reuse the dialect scanners `smartComment` already uses.
- **Tests:** one case per active engine (SqlServer, Postgres, MySql, Oracle, Sqlite, DuckDb, ClickHouse, CockroachDb,
  TiDb) for `--`, block comments, `#` where valid, and a hint comment, which counts as code.
  - Also the toast path, and that a selection holding one real statement still runs.

### S1: row 2's order and the run-scope feedback (in today's single bar)

- **Done 2026-12-22.** The Query toolbar has row 2's order; Run's face, the strip, the scope count
  ([selectionScope.ts](../../src/editor/selectionScope.ts)), the Comment and Format faces, the TX buttons and the
  row-limit button ([RowLimitChip.tsx](../../src/app/RowLimitChip.tsx)) are as below; the Settings row is gone and the
  palette's "Row limit…" opens the button's menu. Run's mark shows nothing for a selection of comments or blank space
  only (S0's rule). `TabState.maxRows` is gone: "Fetch all rows" lifts the limit for its own run only (it used to stay
  on the tab, so every later run there read without a limit while the button showed the app-wide value). Beyond the plan, and why: ARCHITECTURE §16 "Row 2 of the two-row top bar in today's bar".
  Open items it left: [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by the two-row top bar S1".

- **Comment:** move `CommentButton` from the App toolbar into the Query toolbar, between New ▾ and the connection
  strip. Format joins it as a button (`query.format`, Ctrl+Shift+F). The roving-focus order follows.
- **Run face:** `▶ Run` only, no `F5` text (owner, 2026-12-21); the shortcut lives in the tooltip and `aria-label`. Run's minimum width is the width of `■ Cancel` (about 72 px), so the two never shift the row.
- **Connection strip:** gains the width the F5 text used (strip 325 px at ≥1440, 285 at ≥1280, 223 at ≥1100, 202 below). The profile name is drawn in `--q-fg`, 12 px, weight 500 (was muted 11 px) and truncates before the database name, which never truncates.
- **Run scope count:** a 16 px pill on Run's top-right corner, absent with no selection, `2` with a selection, `2 --` in warn colour when the selection is only comments. It overlays the corner, so the button never changes width. `aria-label` reads "Run selection: 2 lines".
  - Source: one `onDidChangeCursorSelection` listener per editor, rAF-throttled, writing `{lines, commentsOnly}` to a
    small store **only when the value changes**. Only the Run face and the Comment face subscribe.
  - `commentsOnly` is computed lazily: at mouse-up and before Run, from tokens, never on each keystroke.
- **Format and Comment are icon-only** (owner, 2026-12-21): 30 px square buttons with no text at any width. The name and shortcut live in the tooltip and the `aria-label`.
- **Comment face** (icon colour only, no text):
  - Muted at rest.
  - Accent while lines are selected.
  - Warn when every non-blank selected line is already a comment; the tooltip and `aria-label` then read "Uncomment the selected lines (Ctrl+/)".
- **TX chip:** last in its group; Commit and Roll back become two 22 px buttons, 4 px apart.
- **Row limit chip (icon + `50k ▾`, no words):**
  - A new icon `rowLimit` in [icons.tsx](../../src/app/icons.tsx): three row lines over a heavier bar ("rows stopping at a line"), same 24-grid and stroke as the set.
  - It reads and writes the **app-wide** `settings.maxRows` ([settings.ts:56](../../src/store/settings.ts#L56)), the same key the Settings row used, so a saved value carries over. `TabState.maxRows` stays only for RunNotice's one-off "fetch all".
  - Menu "Rows read per result set": 1,000 / 10,000 / 50,000 (default) / 100,000 / Custom… (number field, 1 to 10,000,000) / **No limit**.
  - Face: always quiet colours (`--q-fg` text, `--q-line` border), whatever the value: `50k`, `10k`, or `∞` for No limit (owner, 2026-12-21). The warning lives in the menu item and the tooltip, never in the bar.
  - The No limit item carries the warning the Settings row had, in its own text: "Every row is read and kept in memory. A very large result can run Querithm out of memory." A Custom value above 1,000,000 shows the same warning under the field.
  - Tooltip and `aria-label` in words: "Row limit: Querithm stops reading after 50,000 rows per result set. The server still runs the whole query." For No limit: "Row limit: no limit".
- **Remove the Settings row** "Rows fetched per result set":
  - The registry entry ([registry.ts:304](../../src/settings/registry.ts#L304)) and the `rowLimit` control ([SettingRow.tsx:108](../../src/settings/SettingRow.tsx#L108)) go; the number field and No-limit logic move into the chip's Custom… popover.
  - Settings search for "row limit", "max rows" or "unlimited" should not come back empty: a palette command "Row limit…" opens the chip's menu.
  - Tests: the Settings tests for the row drop; new chip tests cover each preset, Custom (bounds, the 1,000,000 warning), No limit (∞ face, warning text), and that the value persists across restarts through the existing settings store.
- **Tests:** Bars.test (order, labels, aria, states: no tab, running, PROD + TX); a Profiler case proving cursor
  moves do not re-render TopBar; the row-limit menu (each choice sets `maxRows`; No limit shows its warning text).

### S2: the selection bar in the editor

- **Done 2026-12-22.** [selectionBar.ts](../../src/editor/selectionBar.ts) (the app's side in
  [selectionBarHost.ts](../../src/app/selectionBarHost.ts)), as below; the setting is Editor › Text › "Show selection
  actions". Beyond the plan, and why: ARCHITECTURE §16 "Selection bar". Open items it left:
  [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by the two-row top bar S2".

- **Built as:** a Monaco content widget of plain DOM, one per editor, no React.
- **When it shows:** 200 ms after a mouse-up that leaves a selection. Never for keyboard selections.
- **Placement:** at the active end of the selection, flipped to stay in view, never over the selection.
- **Contents:** Comment (Ctrl+/) │ Run selection (F5). On Production it reads "Run selection on PROD" in the
  environment colour. Clicks are ignored for the first 300 ms.
- **Hides on:** Esc (the first Esc), typing, scroll, blur, a model change, a run starting, or tab close (disposed with
  the editor's model).
- **Setting:** "Show selection actions" (Editor section, on by default), plus a "Don't show again" item on the bar.
- **Tests:** a widget unit test with the fake Monaco (show/hide on each trigger, the guard time, PROD label, disposal);
  a smoke step (drag-select two lines, see the bar, click Comment, see the lines commented and the bar gone).

### S3: row 1 in the webview (behind the "Title bar" setting, default `System` until S4)

- **Done 2026-12-22.** [TitleBar.tsx](../../src/app/TitleBar.tsx), [windowChrome.ts](../../src/app/windowChrome.ts) and the
  setting Appearance › Window › Title bar (default `System`), as below. Until S4 the system frame stays, so
  "Querithm (two rows)" shows row 1 under it, and a press on its drag areas does not move the window (no `start-dragging`
  permission yet; a double-click there already maximizes, `core:default` grants that). Beyond the plan,
  and why: ARCHITECTURE §16 "Title bar row in the webview". Open items it left: [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by
  the two-row top bar S3".

- **New `src/app/TitleBar.tsx`:**
  - Logo on the left; Back/Forward at the right end of the left column, so they sit just left of the search (owner, 2026-12-21) while the search stays centred on the window (a `1fr auto 1fr` grid); History, Settings, `UpdateButton` on the right.
  - These move out of TopBar's App toolbar.
  - `role="toolbar"` "Application"; a new F6 region `titlebar` before `toolbar` (`focusRegions.ts`).
- **Layout switch:** `windowChrome()` returns `custom | mac | none`:
  - not Tauri → `none`;
  - the setting is `System` → `none`;
  - Linux → `none` by default;
  - otherwise `custom` or `mac`.
  - `none` gives the **one-row layout** (§3.3).
- **Narrow widths:** the search shrinks 480 → 400 → 300 px, then to icon + key; at least 30 px of drag on each side.
- **Tests:** TitleBar unit tests; the F6 order; the one-row layout under `none`; no button carries the drag attribute.

### S4: the frameless window (Windows + macOS), the window buttons, the setting goes live

- **Done 2026-12-22.** [chrome.rs](../../src-tauri/src/chrome.rs) (the `<config>/chrome` file; the window built with its
  frame and the frame named to the page), [WindowControls.tsx](../../src/app/WindowControls.tsx), the four permissions,
  the start and error screens, the default `Querithm (two rows)` (System on Linux), and the smoke's `?chrome=win` step at
  960 px. Beyond the plan, and why: ARCHITECTURE §16 "Two-row title bar" (the window is built with its frame instead of
  a runtime `set_decorations`; the layout follows the frame the shell built, not the store). Checked on Windows 11 with a
  local build; what was not: [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by the two-row top bar S3 and S4".

- **Rust / config:**
  - The `<config>/chrome` file and `set_decorations` before show (§3.2), or the platform config files.
  - macOS: `titleBarStyle: "Overlay"`, `hiddenTitle`, `trafficLightPosition`, and a 78 px inset in row 1.
  - Capabilities add exactly `core:window:allow-start-dragging`, `allow-minimize`, `allow-toggle-maximize` and
    `allow-close`.
  - Never `allow-destroy`.
- **`WindowControls.tsx`:**
  - 46×32 buttons; Close hover `#c42b1c` with a white glyph.
  - `tabIndex=-1`, and mousedown default prevented so the editor keeps focus.
  - The maximized state is read in the leaf only (an `onResized` re-read on a 100 ms trailing timer).
  - Window focus goes to a `data-window-focused` attribute, so dimming needs no React state.
  - `z-50`, above dialog backdrops.
  - Glyphs are inline SVG, 10 px, 1 px stroke, `crispEdges`. The Segoe Fluent font is not used: it is missing on
    Windows 10 and Linux.
  - Tokens go in the `html {}` defaults, so every App Theme inherits them:
    `--q-caption-hover` (ghost hover), `--q-caption-pressed`, `--q-caption-close-hover: #c42b1c`,
    `--q-caption-close-pressed: #a8251a`, `--q-caption-close-fg: #fff`.
  - Contrast: white on the close fills is 5.66:1 and 7.13:1.
- **Close** calls `getCurrentWindow().close()`, which emits `CloseRequested` and so goes through the H4 hold in
  [close.rs](../../src-tauri/src/close.rs). A test proves `destroy` is never called.
- **Startup and the error screen:**
  - `#splash` gets a drag region.
  - The boot error screen gets a drag strip and the window buttons ([App.tsx:231](../../src/app/App.tsx#L231)).
- **Tests:**
  - `capabilities.test.ts`: the exact `core:` list.
  - `WebviewBoundarySecurityTests.cs`: the exact list.
  - `contrast.test.ts`: caption tokens over all 9 App Themes.
  - WindowControls unit tests.
  - Smoke with `?chrome=win` (the buttons are inert in the browser): a 960 px audit with Production + TX + Update.

### S5: the database tools in row 2

- **Done 2026-12-22.** [DbTools.tsx](../../src/app/DbTools.tsx) runs the palette's commands on the strip's connection;
  [toolRefusal.ts](../../src/app/toolRefusal.ts) gives each tool's reason, and the Object Explorer's menus now use it
  too. Beyond the plan, and why: ARCHITECTURE §16 "Database tools in row 2" (the Explorer's MySQL / MariaDB monitor and
  ClickHouse import fixed rather than copied, one new icon `import`, the compares open without a connection). Open
  items it left: [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by the two-row top bar S5 and S6".

- **Buttons:** ER diagram, Import, Compare ▾ (schema / data) and Monitor, acting on the active tab's connection.
- **Labels and folding:** labelled from 1600 px, icons from 1280 px, `Tools ▾` below 1280 px.
- **Engine gaps:** each engine's existing capability checks decide disabled-with-reason. For example, Monitor where an
  engine has no sessions view, and file engines (SQLite, DuckDB) where a tool does not apply.
- **Tests:** per active engine, each tool enabled or disabled with the engine's reason (reuse the explorer-menu
  capability tests); the fold at 1280 px.

### S6: docs, measurements, release

- **Done 2026-12-22.** ARCHITECTURE §12 (the region table, "The two-row layout and the keyboard", "The database tools"),
  §13 rule 6 and §16 ("Closing the window", "Two-row title bar", "Database tools in row 2", "The one-row layout's
  widths"); the smoke's widths step in both layouts. The step found the one-row layout overfull with Production, a
  transaction and an update (most of it since S1); it now steps later there (§16 "The one-row layout's widths"). The
  measurements and what could not run on this machine: [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by the two-row top bar S5
  and S6". The release-note lines are in OPEN-ITEMS "Release notes for the next version" (the release's file is written
  with the release).

- **`docs/ARCHITECTURE.md`:**
  - §12: the region table, the top-bar paragraph and the F6 keyboard model.
  - §13 rule 6: the four window permissions.
  - §16: amend the H4 "Closing the window" row ("no `core:window:*`") and add a "Two-row title bar" row with reasons.
- **§14:**
  - Cold start (≤ 1.5 s) and idle RSS against the last `bench/results/` run.
  - Typing latency with the selection listener on (the §14 typing gate).
  - No new performance claim; add a row only if a new measured target appears.
- **Smoke:** widths 960 / 1100 / 1440 / 1920 with no overlap and at least 30 px of drag area per side.
- **Release notes,** in plain words. Name the Windows 11 layout-menu loss and the "Title bar: System" setting.

## 5. Failure paths (CLAUDE.md §4)

| Failure | What happens | Test |
|---|---|---|
| Webview hangs or crashes | Our ✕ dies with it. Alt+F4 and the taskbar's Close still raise `CloseRequested`; `close.rs` closes after `ACK_LIMIT` (3 s) | Existing `close.rs` tests; §16 row states the loss |
| The frameless window misbehaves on a machine | Settings › Title bar › System, applied at the next start | Unit test for the setting → shell call; CI check of resize after a runtime `set_decorations` |
| Before the first paint | The splash can be dragged; no window buttons until the bundle runs (under a second) | Manual matrix |
| Update download fails | Update stays in row 1 in its error state, as today (`UpdateButton`) | Existing update tests |
| A query runs on a comments-only selection | Nothing is sent; a toast says why | S0 per-engine tests |
| The selection bar while the tab closes or the model changes | Disposed with the editor; no leaked listener | S2 disposal test |
| A dialog is open | The window buttons stay clickable (`z-50`); dragging under a backdrop is not possible | OPEN-ITEMS entry |
| Restored maximized or full-screen state | Restored as today; full screen hides the window buttons and drag areas | Manual matrix |

## 6. Manual check matrix (a local build or a CI-built installer)

A local Rust toolchain exists since 2026-12-22, so Windows 11 rows can be checked with a local build; Windows 10 and macOS
still need their machines. What S4 checked and what is left: [OPEN-ITEMS](../OPEN-ITEMS.md) "Left by the two-row top bar
S3 and S4".

| Check | Win 11 | Win 10 | macOS |
|---|---|---|---|
| Drag; double-click maximizes and restores | ✓ | ✓ | ✓ |
| Resize on every edge; the grid's right-edge scrollbar still clickable | ✓ | ✓ | native |
| Aero snap, drag-to-top, Win+arrows, Win+Z | ✓ | (no Win+Z) | – |
| Shadow and corners; Windows 10 1 px top line | ✓ | ✓ | – |
| Maximized fills the work area, not the taskbar; two monitors at 100 % and 150 % | ✓ | ✓ | – |
| Close → held-close prompt; Alt+F4; taskbar Close; Cmd+Q | ✓ | ✓ | ✓ |
| Title bar › System → native frame and one-row layout after restart | ✓ | ✓ | ✓ |
| Traffic lights centred at 100 % and 150 % Interface scale; hidden in full screen | – | – | ✓ |

## 7. Gate (each slice)

- `pnpm test`.
- `node scripts/bench/smoke-ui.mjs out/`.
- `pnpm bench` for S1, S2 and S4 (typing and startup).
- `QUERITHM_IT=1 dotnet test sidecar` if the Docker fixture is up. S0 and S5 touch per-engine behaviour; otherwise
  name it as skipped.
- `/review-fix`.
- Rust: `cargo check --locked --all-targets`, `cargo clippy --locked --all-targets` (no new warning) and `cargo test
  --locked` locally (a toolchain exists since 2026-12-22), and `cargo check --locked` again in CI on Windows, macOS and
  Linux. No new crate, so `cargo audit` is unchanged.

## 8. Open items this plan adds or keeps (`docs/OPEN-ITEMS.md`)

**Kept:** the comments-only F5 entry (2026-12-21), until S0 removes it.

**Added with S4:**
- The Windows 11 snap-layout flyout.
- The right-click system menu on row 1.
- Dragging under a modal backdrop.
- macOS traffic lights at Interface scale other than 100 %.
- The Windows 10 1 px border.
- Every manual-matrix row not checked before the release.

**Critic findings deferred (not in this plan):**
- The status bar repeats environment, name and database. Suggestion: show address, SPID and SSH instead.
- On tool tabs, the strip should show that tab's own connection, read-only.
- Row 1 counter-zoomed at 150 % Interface scale.

## 9. Design history: why option B

**The ask.** The owner showed the 1920 px window: the empty Windows title bar and the toolbar's empty middle.

**Round 1: four agents** (devil's advocate, UI/UX, Rust shell, frontend + tests).

**Option A**, one merged 40 px bar:

| Aspect | Option A |
|---|---|
| Window | `decorations:false` on Windows; macOS overlay traffic lights; Linux native by default (`decorations:false` when chosen) |
| Window buttons | Our own |
| Search | Centred in the free space |
| Editor | Gains 30 px |
| Costs | Four window permissions; the Windows 11 snap-layout flyout; an ✕ that dies with a hung webview; a hand-checked matrix on CI-built installers |

**Round 2: three agents** (an action inventory, a two-bar designer, and a comparison).

| | A: one bar | B: two app-drawn bars | C: native bar made useful |
|---|---|---|---|
| Height (today 70 px) | 40 px | 72 px | 70 px |
| Lost Windows behaviour | Snap flyout, ✕ on hang | Same as A | None |
| New permissions | 4 | 4 | 1 (`set-title`) |
| Rust | Config | Config | About 50 lines (theme colour, Windows 11 caption colour) |

Option C means:
- keep the native bar,
- colour it from the App Theme,
- set a useful window title,
- grow the search.

**The reviewers' recommendation** was C now and A later. **The owner chose B** for its layout. The native bar cannot
hold buttons or a search box, so B's row 1 has to be app-drawn and carries A's window costs.

**Round 3: four agents** (row-1 content, the comment-and-run workflow, a usability critic, a check against the real
app's look). They shaped the final design in §2:
- History moved to row 1.
- Comment sits left of the connection strip.
- A selection bar in the editor.
- The Run scope badge.
- "Max rows" (later an icon and a number, §10).
- The TX chip comes last.
- Controls are disabled, never hidden.

The round also found the comments-only F5 bug (S0).

The owner then refined the design over several rounds; §10 lists every decision.

## 10. Decision log (owner, 2026-12-21)

| # | Decision |
|---|---|
| 1 | Option B: two app-drawn bars (not one merged bar, not the native bar). |
| 2 | Row 1: logo and "Querithm"; Back and Forward just left of the search; the search centred on the window; History, Settings, Update (only while waiting, left of Minimize); the window buttons. No tab, connection or database text in row 1. |
| 3 | The connection strip and Run stay in row 2. |
| 4 | Format and Comment: icon-only buttons, no words, left of the connection strip. |
| 5 | The app's existing icons only; no new comment or settings glyph. |
| 6 | Run: no `F5` text on the button; the freed width goes to the connection profile name (12 px, full colour). |
| 7 | Row limit: an icon and a number, no words; always quiet colours; `∞` for No limit. |
| 8 | The row limit's Settings row is removed; the chip is the one place to set it. |
| 9 | One plan document, in `docs/AuditReport/`. |
| 10 | (2026-12-22) The Windows 11 snap-layout flyout is accepted as lost for v1; recorded in OPEN-ITEMS with S4; the fix is a separate spike. |
| 11 | (2026-12-22) A "Title bar" setting, `Querithm (two rows)` / `System`, applied at the next start. |
| 12 | (2026-12-22) Linux keeps the native frame by default; under `System` (and in the browser dev mode) the app uses the one-row layout. |
| 13 | (2026-12-22) History stays in row 1. |

## 11. What is left

Every slice is built (2026-12-22). This document stays as the design record: §2 and §10 say why the bars look as they
do, §9 why option B. The work left is in [docs/OPEN-ITEMS.md](../OPEN-ITEMS.md), in the sections "Found while designing
the two-row top bar" (three deferred findings: status bar repetition, the tool tab's connection, 150 % Interface scale)
and "Left by the two-row top bar" S1, S2, S3 and S4, S5 and S6 (manual checks on Windows 10 and macOS, the Windows 11
snap layouts, the notebook gaps, the bench with the SQL Server fixture, and the CI runs of the smoke and integration
tests). Each entry names its next step; remove it there when it is done.

