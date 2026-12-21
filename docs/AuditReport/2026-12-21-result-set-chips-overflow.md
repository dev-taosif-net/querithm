# Results panel: result set chips that do not fit (audit and plan, 2026-12-21)

**Status:** done 2026-12-22: S1 (the scrolling strip, the selected chip kept in view), S2 (the "≡ N" list, the error
pin, "Show all, stacked"), S3 (the wide row's split) and S4 (smoke, `37ledger`, spec). The owner asked for the best
option at each decision ("jeta best hoy"); those choices are recorded in §4. What the slices did beyond the text of §5 is
in §8–§10. Left (CI smoke and bench reads, `37ledgerend` near its target, small gaps): `docs/OPEN-ITEMS.md`, "Left by the
result set chips plan".

## 1. What the owner reported

A run that returns about 10 result sets cannot be read in the **Tabs** layout: only a few result set chips show, and
the rest cannot be reached.

## 2. How it was checked

Read in code by three agents in parallel (UX design, impact on tests/spec/bench, devil's advocate) and cross-checked by
hand. Not yet reproduced in the running app; slice S4's smoke step is the reproduction (it fails before S1).

## 3. Findings

1. **The chip row clips and says nothing.** `Chips` draws a `role="tablist"` with `overflow-hidden`
   ([panelKit.tsx:286](../../src/app/panelKit.tsx#L286)) and every chip is `shrink-0`
   ([panelKit.tsx:301](../../src/app/panelKit.tsx#L301)). Chips past the edge are cut off: no scroll, no count, no list.
   Only the `narrow` bucket (< 760 px) folds the ledger into one chip that lists every chip
   ([panelKit.tsx:235-267](../../src/app/panelKit.tsx#L235-L267)). The comment at
   [panelKit.tsx:55](../../src/app/panelKit.tsx#L55) ("the ledger clips them; ←/→ reach every chip") describes the
   clipping as intended.
2. **A wider panel shows fewer chips.** In the `wide` bucket (≥ 1100 px) the ledger and the tools share one 28 px row
   ([panelKit.tsx:51-61](../../src/app/panelKit.tsx#L51-L61)) and the tools are `ml-auto shrink-0`: the layout switch,
   Grid/Chart, the 260 px filter box, Go to column, Edit, Copy and Export take about 750–800 px. That leaves room for
   about 3 chips. In the `mid` bucket (760–1100 px) the ledger gets its own row and about 8 chips fit. With the explorer
   open, a 1440 px window is `wide` (few chips) and a 1280 px window is `mid` (more chips).
3. **The keyboard reaches clipped chips, but the mouse cannot follow.** `move()` calls `focus()`
   ([panelKit.tsx:280](../../src/app/panelKit.tsx#L280)), which scrolls the clipped box sideways. The chips on the left
   are then hidden, there is no sign of it, and the mouse has no way back. Selection that does not focus a chip
   (Alt+PageDown / Alt+PageUp, F4 / Shift+F4, the palette, a click on a Stacked or Side by side pane;
   [commands.ts:83-97](../../src/app/commands.ts#L83-L97), [panelActions.ts](../../src/results/panelActions.ts))
   leaves the selected chip out of view.
4. **An error can leave the screen.** Error chips sit in ledger order among the sets. Only the `narrow` fold pins the
   first error beside the list ([panelKit.tsx:236](../../src/app/panelKit.tsx#L236)). In `wide` and `mid` a clipped
   error chip is gone, against §12 "Errors never take the view away … the error reaches the user through the red chip".
   The compared chip (dashed border) can be clipped the same way.
5. **The same component serves three views.** `Chips` is used by Results
   ([ResultsPanel.tsx:388](../../src/results/ResultsPanel.tsx#L388), all props), Messages
   ([MessagesPanel.tsx:74](../../src/results/MessagesPanel.tsx#L74)) and Plan
   ([PlanView.tsx:153](../../src/plans/PlanView.tsx#L153)). All three have the bug, and one fix in `Chips` /
   `PanelRow` fixes all three.
6. **Stacked is hard to find.** Stacked shows every set one under another (the SSMS model, at most 8 grids mounted,
   sets after the 20th collapsed), but its switch is icons only ([ResultsPanel.tsx:412](../../src/results/ResultsPanel.tsx#L412)),
   its palette commands have no default shortcut, and the default layout is Tabs.
7. **Nothing tests more than 3 chips.** The Chips suite ([panelKit.test.tsx:70-119](../../src/app/__tests__/panelKit.test.tsx#L70-L119)),
   the ResultsPanel suites and the smoke ([smoke-ui.mjs:1415-1465](../../scripts/bench/smoke-ui.mjs#L1415-L1465))
   use 2–3 sets. §14 metric 37 draws 500 chips but only times the layout switch.

## 4. Decisions (best option chosen for the owner, 2026-12-21)

| # | Question | Chosen | Why not the others |
|---|---|---|---|
| D1 | How the chips overflow | **A scrolling strip** (no scrollbar, edge fades, wheel scrolls it sideways) **+ an always-present "≡ N" list button + an error pin**, the pattern the editor tab strip already ships ([hiddenTabs.ts](../../src/app/hiddenTabs.ts) `useStripLayout`, [Workspace.tsx](../../src/app/Workspace.tsx) `StripEnd`) | "Show what fits + *+N more*" needs every chip's width, and set chips grow while rows stream ("12 rows…" → "12,400 rows"), so chips would jump in and out of the menu up to 4 times a second and ←/→ onto a chip not in the DOM needs a render first. Wrapping breaks "toolbars never wrap" and the fixed 28 px row. The narrow list at every width drops the at-a-glance ledger §12 is built around. Scroll arrows ‹ › cost 44 px and are useless at 500 chips. |
| D2 | The wide row's space | **The ledger takes its own row in `wide` too, when its chips do not fit beside the tools** (measured, one way per run, §5 S3) | Moving the filter box or the layout switch into ⋯ hides controls used on every result; a fixed "two rows from N chips" ignores the width (4 chips fit fine at 2,400 px). |
| D3 | Finding all sets at once | **The list's last entry is "Show all, stacked"** (Results only, Tabs layout, 2+ sets) | A toast or banner hint nags on every multi-set run; a jump-to-set-N shortcut is not planned: the list, Alt+PageDown and the palette cover it (add one only if users ask). |

## 5. Plan

UI only: no RPC, contract, sidecar or engine code changes, so there are no per-engine cases. The smoke runs on SQLite.
All three callers keep their props; one optional prop is added (S2).

### S1: the scrolling strip and "the selected chip is always in view"

- `Chips` (wide and mid): `div[data-q-ledger]` becomes `flex min-w-0 flex-1` and holds
  - `div.q-ledger-scroller`: `overflow-x: auto` with the scrollbar hidden (the smoke's clipped audit,
    [layout-check.mjs:63-67](../../scripts/bench/layout-check.mjs#L63-L67), already counts an `auto` box as
    scrollable), `data-q-fade-l` / `data-q-fade-r` for the edge fades (CSS beside the tab strip's in
    [tokens.css:915-938](../../src/theme/tokens.css#L915-L938); hidden under forced colours);
  - inside it the `role="tablist"` with `w-max` and the chips as today.
- A new hook `useLedgerStrip(scroller, tablist, selectedKey)` (new file `src/app/ledgerStrip.ts`, modelled on
  `useStripLayout`):
  - one `ResizeObserver` on the scroller and the tablist (the tablist resizes when chip text grows), plus a passive
    `scroll` listener, coalesced into one `requestAnimationFrame`: at most one measure per frame;
  - the first and last fully visible chip by binary search over `offsetLeft` (about 9 reads for 500 chips, 1 px slack
    for 125 % / 150 % scale, as `hiddenIds` does); the error chips and the compared chip are checked against that range
    only;
  - returns `{ hidden, hiddenErrors, firstHiddenError }` from one `useState`, set only when a value changes: scrolling
    and streaming re-render nothing otherwise (§14 metric 35 keeps its counts); the fades are DOM attributes, no state.
- `reveal(chip)`: sets `scroller.scrollLeft` from the chip's `offsetLeft` / `offsetWidth` (never `scrollIntoView` or a
  bare `focus()`: `PanelRow` is `overflow-hidden` and either would also scroll the row and push the tools off).
  - `move()` becomes `focus({ preventScroll: true })` + `reveal`;
  - a `useLayoutEffect` on the selected key, and the resize path, reveal the selected chip: this covers Alt+PageDown,
    F4, the palette, a pane click in Stacked or Side by side, and a re-run that keeps the same set index;
  - chips that arrive while the run streams never scroll the strip by themselves;
  - a new run (the first chip's key or the chip count dropping) puts `scrollLeft` back to 0.
- A non-passive `wheel` listener on the scroller only, acting only when `deltaX === 0`: the vertical wheel scrolls the
  strip sideways and calls `preventDefault` only when the strip can still move that way.
- Locked (staged edits, [panelKit.tsx:226](../../src/app/panelKit.tsx#L226)) and narrow stay as they are.
- Comments at [panelKit.tsx:37](../../src/app/panelKit.tsx#L37) and [:55](../../src/app/panelKit.tsx#L55) say what the row
  does now.

**Tests (Vitest, [panelKit.test.tsx](../../src/app/__tests__/panelKit.test.tsx)):** stub `offsetLeft` / `offsetWidth` /
`clientWidth` and drive the existing `ResizeObserver` stub. End reveals the last of 10 chips (`scrollLeft`); ←
from the first visible chip reveals the one before; a selection change from outside (re-render with a new `selected`)
reveals it; a chip added while streaming does not move `scrollLeft`; focus uses `preventScroll`; one Tab stop and
←/→/Home/End/Shift+F10 still pass the existing cases ([panelKit.test.tsx:71-92](../../src/app/__tests__/panelKit.test.tsx#L71-L92)).

### S2: the "≡ N" list and the error pin

- Two buttons after the scroller, **outside** the tablist (Tab order: tablist, list, error pin, tools), so
  `getAllByRole("tab")` in the existing tests is unchanged:
  - `button[data-q-ledger-list]` "≡ N", `aria-haspopup="menu"`: N is the number of chips not fully in view, the icon
    alone when 0 (it stays, with a fixed min-width and `tabular-nums`, so the row does not jitter). Its label: "3 result
    sets or errors out of view" / "All result sets and errors". It opens a `DropMenu` (rendered outside the row, as the
    popup-clipped audit requires) of every chip: `n · text`, the meta as detail, "Error" on error chips, "compared" on
    the compared one, a check on the selected one. A pick selects and reveals.
  - `button[data-q-ledger-err]` "⊗ K", only while K error chips are out of view: selects the first hidden error and
    reveals it. The same look as the narrow pin.
- The list items come from one function `ledgerListItems(chips, selected, compared)`, used by the narrow fold too (it
  replaces the inline map at [panelKit.tsx:262](../../src/app/panelKit.tsx#L262)).
- New optional prop `listFooter?: MenuEntry[]`, appended after a separator. ResultsPanel passes "Show all, stacked"
  (runs `setResultLayout(tab.id, "stacked")`) when the chosen layout is Tabs and there are 2+ sets (D3). Messages and
  Plan pass nothing.
- While locked, neither button is drawn (the locked chip stays the only thing, as today).

**Tests:** [panelKit.test.tsx](../../src/app/__tests__/panelKit.test.tsx): the count shows the hidden chips; the list
holds every chip in order with Error / compared details and selects on pick; the error pin shows only while an error
chip is out of view and selects it; no buttons while locked; the narrow fold still reads "1 of 3 · …".
[ResultsPanel.layouts.test.tsx](../../src/results/__tests__/ResultsPanel.layouts.test.tsx): a run of 10 sets in Tabs
offers "Show all, stacked" and it switches the layout; not offered in Stacked or with 1 set.
[MessagesPanel.test.tsx](../../src/results/__tests__/MessagesPanel.test.tsx) and
[PlanView.test.tsx](../../src/plans/__tests__/PlanView.test.tsx): no footer entry.

### S3: the wide row gives the chips their own row when they do not fit (D2)

- `PanelRow` in `wide`: measure, with one `ResizeObserver`, the ledger tablist's natural width (`w-max`, so it reads the
  same in one row or two), the tools' natural width and the row's width. Two rows when
  `chips + tools + gaps > row`, one row when they fit with 24 px to spare (hysteresis, so a width at the border does
  not flicker).
- Within a run the chips only grow (more sets, longer counts), so the row goes from one to two at most once per run;
  a new run, a panel resize or a dock change decide again. The split is `useState`, set only when it flips.
- The two-row markup is the one `mid` uses today ([panelKit.tsx:43-49](../../src/app/panelKit.tsx#L43-L49)), so the
  tools look the same. Messages and Plan get the same rule.
- §12's "below 1100 px the ledger and the tools take a row each" becomes "below 1100 px, or wider when the chips do not
  fit beside the tools".

**Tests:** [panelKit.test.tsx](../../src/app/__tests__/panelKit.test.tsx): with stubbed widths, chips that fit stay on
one row (`data-q-panel-row="both"`); chips that do not fit give two rows (`ledger` + `tools`); widths inside the 24 px
band do not flip; the tools keep `shrink-0` ([panelKit.test.tsx:58-67](../../src/app/__tests__/panelKit.test.tsx#L58-L67)).
A ResultsPanel case at `wide` with 10 sets draws two rows.

### S4: end-to-end, performance, spec

- **Smoke** ([smoke-ui.mjs](../../scripts/bench/smoke-ui.mjs), after the layout steps at ~1465): run 10 `SELECT`s on
  SQLite, wait for `[data-q-chip="s9"]`, then at a 1440 × 900 and a 1280 × 800 window:
  - focus the tablist, End: `s9` is `aria-selected` and inside the scroller's box;
  - open "≡ N", pick set 1: selected and in view;
  - the tools (Export, the layout switch) are still inside the row's box;
  - a run with an error in the middle of 10 sets, strip scrolled to the start: the error pin shows;
  - shot `03b-results-ten`, added to `NARROW` so the 960 × 560 audit (clipped / popup-clipped) covers it.
- **Performance (§14):** the chip strip is on two critical paths (streaming chrome, metric 35; 500 sets, metric 37).
  - Metric 35: the ledger / badge / footer render counts while rows stream must not rise.
  - Metric 37: `37switch` stays ≤ 100 ms (87.5 ms today, little headroom).
  - New row `37ledger` in the §14 table: with 500 chips in Tabs, one layout pass of `useLedgerStrip` (resize → state)
    and End → strip revealed and painted. Target: the pass ≤ 2 ms, End → painted ≤ 1 frame (16.7 ms at 60 Hz), 0 long
    tasks while 50 batches stream. Measured through `window.__bench.resultLayouts(500)`
    ([bench.ts:656](../../src/app/bench.ts#L656)) in `scripts/bench/run.mjs`.
  - Profile first if any number misses (browser Performance panel), and cite the profile in the change.
- **Spec:** ARCHITECTURE §12 bottom panel ([lines 2057-2059](../ARCHITECTURE.md) and the ledger paragraph from 2071):
  the scrolling strip, "≡ N", the error pin in every bucket, the selected chip kept in view, the wide-row split and
  "Show all, stacked". §14: the `37ledger` row.
- **Release note line** (next version, Results grid): "When a run returns more result sets than fit in a row, you can
  now scroll the row, and a list button at its end shows all of them. An error is never hidden: a red button takes you
  to it."

### Not changing

- Narrow (< 760 px) keeps its one-chip fold; only its list items now come from the shared function.
- Stacked and Side by side layouts, pins, compare and the locked state behave as today.
- No new shortcut (D3).

## 6. Failure and edge cases

- `ResizeObserver` missing or a 0 width (hidden tab, panel collapsed): no measure; the list button still lists every
  chip, so nothing is unreachable. Measure again when the width comes back (as `useWidthBucket` ignores 0).
- 500 chips: the list renders only when opened (the narrow fold does the same today); the strip measures by binary
  search, never every chip.
- A chip's text growing while rows stream may hide the next chip: the count updates within one frame; the strip does
  not scroll by itself.
- Ctrl+click Compare needs the chip on screen: the strip, the wheel, the chip menu (Shift+F10) and the palette's
  "Compare the shown result set with another" reach it; list entries only select (a `DropMenu` pick has no Ctrl state).
- 125 % / 150 % scale: 1 px slack in every fit test.

## 7. Gate for each slice

`pnpm test`; `node scripts/bench/smoke-ui.mjs out/` (S4, and after S1–S3 to keep the existing steps green);
`pnpm bench` for metrics 35 and 37 (S1, S3, S4); `/review-fix`. No new dependency (no audit run needed), no §13 rule
touched (Security suite unaffected), no sidecar change (`QUERITHM_IT` not needed).

## 8. Implementation notes (S1–S2, 2026-12-22)

- **The ledger box is sized by its content, not `flex-1`.** `div[data-q-ledger]` stays `flex min-w-0` (shrinks, does not
  grow), so "≡ N" sits right after the last chip when they all fit, and at the ledger's end when they do not; in edit
  mode (`PanelRow fill`) the row splits as before. The scroller (`q-ledger-scroller`) is positioned, so a chip's
  `offsetLeft` is its place in the strip; the fades are on a frame around it (`q-ledger-frame`), which does not scroll.
- **Fades only over a cut chip** (as the tab strip's D14), and a revealed chip keeps 24 px of its neighbour in view when
  there is one, so the cut neighbour and its fade show that the strip goes on.
- **"≡ N" is drawn from two chips**, not for a single chip (a list of one says nothing; nothing can be out of view).
  Its label is built from the ledger's own label: "8 of 10 result sets and errors out of view" / "All result sets and
  errors", "All plan statements" in Plan; ", the compared one among them" when the compared chip is out of view.
- **A new run is a new strip.** Results and Messages key `Chips` by the run (`key={executionId}`), so the strip starts at
  its start and shows the selected chip. §5's guess from the first chip's key and a falling count was dropped (review
  round 3): chip keys (`s0`, `e0`) repeat from run to run, so switching to a kept run with the same sets was not seen,
  and a chip moving to the front mid-run (a set whose position arrives after its rows) reset the strip while rows
  streamed. Plan's ledger is not keyed (`PlanDiagram` has no run id); see OPEN-ITEMS.
- **A resize keeps the selected chip in view only if it was in view** at the last measure (or was just revealed). A
  selected chip the user scrolled away stays away: the error pin or the count changing width resizes the strip too,
  and bringing the chip back each time snapped the strip away from the error the user was scrolling to (review round 1).
- **Other error chips or another compared chip** (same widths, so no observer fires) are measured again from the
  per-render effect; Ctrl+wheel is left to zoom; a chip wider than the strip is shown from its start; a pick from the
  list or the pin moves focus to the chip, since the menu item or the pin goes (review rounds 1–2).
- **The fit is compared in a ref before `setState`**: a state updater that returns the same value can still cost React one
  more render, which the panelKit render-count case caught.
- **List entries** say "Error" only when the chip's text does not already (Results and Messages error chips read
  "Error · line 12"); "compared" marks the compared chip; `title` carries the chip's tooltip (the whole error text).
- **"Show all, stacked"** is offered when the tab's chosen layout is Tabs and the run has two sets or more, in the strip's
  list and in the narrow fold's list.
- **Tests** of the strip stub the layout jsdom lacks (`src/app/__tests__/ledgerLayout.ts`: chip widths, the strip's width,
  queued frames, recorded ResizeObservers). The per-engine cases (F4 to an error chip, the error pin) use each engine's
  usual "no such table" error text; the ledger itself does not depend on the engine.
- **§14 metrics, measured 2026-12-22 on the development machine** (Windows 11, headless Chrome, 1440 × 900, dev bridge
  with synthetic rows; an ad-hoc script with the bench's launch, since `pnpm bench`'s UI part needs the SQL Server fixture
  before it reaches metric 37). `window.__bench.resultLayouts(500)`, three runs each, before (a934beb's UI files) and
  after (S1–S2): `37switch` medians 60.7 / 47.2 / 48.2 ms before, 50.3 / 41.3 / 38.8 ms after (target ≤ 100 ms);
  `37frames` 1 / 0 / 1 frames over 32 ms before, 0 / 0 / 0 after; `37mounted` 3–4 grids both; `37memory` +2.9 to +7.1 MB
  before, +1.9 to +9.3 MB after. The runs vary by more than the difference, so this shows no regression, not a gain.
  Metric 35 (chrome renders while rows stream) is a Vitest measure and passed in `pnpm test`; the panelKit case
  "scrolling and streaming re-render the ledger only when what is out of view changes" adds the strip's own count.

## 9. Implementation notes (S3, 2026-12-22)

- **One set of elements in every layout.** §5 said the two rows reuse the `mid` markup; they keep its look, but the DOM
  is now one box (`data-q-panel-box`) holding the ledger and the tools in every bucket: one 28 px row
  (`data-q-panel-row="both"`), or a column of two rows (`ledger`, `tools`) without a row of its own. Moving the ledger
  and the tools between two different parents (the `mid` fragment) remounts them, so a split while rows stream dropped
  focus from a chip, put the strip back at its start and lost a half-typed filter. `mid` uses the same box, so a resize
  across 1100 px no longer remounts them either.
- **What is measured:** the tablist's width (`w-max`: every chip's, in one row or two), "≡" (its own width plus the
  4 px gap) and the tools' natural width (`max(offsetWidth, scrollWidth)`), against the row's inner width. The error pin
  is left out: it shows only while chips are out of view, which is what the split ends, so counting it would flip the
  row back and forth by its width.
- **"Free to go back"** is a new tablist element (a new run: Results and Messages key the ledger by run; also the ledger
  coming back after edit mode locked it) or a new row width. Tools that shrink within a run (a chart shown, a set with one
  column hides Go to column) keep the split: going back on them made the row jump each time the user picked another set.
- **Edit mode** (its tools fill the row, so their natural width cannot be read) decides with the last width the normal
  tools had, measured in `wide` or `mid` (review round 1: an edit started on a `mid` panel and then widened kept one row
  and squeezed the edit tools). With no width known yet nothing is decided. In edit mode a new tablist is not a new run:
  staging the first change locks the ledger into one chip and Apply or Discard unlocks it, and taking those as new runs
  put the row back on one line under the cell just edited and split it again after (review round 2); the locked chip's
  own width counts. This settles the S1–S2 open gap (7): chips
  that do not fit beside the tools give the edit tools a row of their own instead of squeezing them to 0 px.
- **Plan** is not keyed by run (OPEN-ITEMS, gap (6)), so a new plan run decides again only on a resize.
- **Tests:** panelKit (fit / no fit, growth splits once and never goes back in the run, no re-render for a measure that
  changes nothing, a new run, a resize with the 24 px band and the 1 px slack, no element moved by a split, mid / narrow /
  hidden / edit mode) and one case each in Results (10 sets: two rows; 2: one), Messages and Plan. Written first: the 9
  new cases failed against S2's code (6 panelKit, 1 each in Results, Messages and Plan). Review round 1 added the case
  "edit mode started on a mid panel, then widened" and round 2 "staging an edit locks the ledger and unlocks it later"
  (each failed before its fix).

## 10. Implementation notes (S4, 2026-12-22)

- **Where the smoke step runs.** The plan put it after the results layout steps, on SQLite; those come after the SQL
  Server steps, which a machine without the Docker fixture never passes. So the step is in two halves sharing one check
  (`checkManyChips` in `smoke-ui.mjs`): a synthetic run of 10 sets with an error after the 9th
  (`__bench.manyResultSets`: the sidecar's synthetic rows, no database) right after the update dialog, before any
  fixture step, so every default run checks it; and 10 real `SELECT`s on SQLite in the file engine step (CI). The check,
  at 1440 × 900 and 1280 × 800: End selects and shows the last chip; "≡ N" → set 1 selects and shows it; Export and the
  layout switch are inside their row; a row shared with the tools has every chip in view; the pin shows exactly while an
  error chip is out of view, and takes you to it (the synthetic half fails if the pin never showed). Screenshot
  `03b-results-ten` is in `NARROW` and its row popups are audited. The error sits after set 9, not in the middle: at
  1440 px the split row shows all 11 chips, and at 1280 px only the last two are out of view.
- **`37ledger*` is measured by its own bench function**, `__bench.ledgerStrip(500)`, which shares `resultLayouts`' set-up
  (`syntheticSets`), not inside `resultLayouts`: four metrics (§14 row `37ledger`). The pass time comes from a
  `ledgerBench` hook in `ledgerStrip.ts` (as `benchMarks` in actions.ts), on only while the bench measures. End → painted
  includes the new set's grid; one warm-up press, then 7 samples.
- **Measured 2026-12-22** (development machine, Windows 11, headless Chrome 1440 × 900, dev bridge with the Release
  sidecar and synthetic rows; an ad-hoc script with `run.mjs`'s UI launch, since its UI part needs the SQL Server fixture
  before metric 37; `dotnet build-server shutdown` first). Three runs each, S2's `panelKit.tsx` (before S3) against
  this change: `37switch` medians 45.1 / 41.2 / 51.1 ms before, 49.5 / 53.8 / 46.7 ms after (≤ 100 ms); `37frames` 0 / 0 /
  0 before, 0 / 0 / 0 after; `37mounted` 3 before, 4 after (≤ 8); `37memory` +9.0 to +9.7 MB before, +9.9 to +10.2 MB
  after (≤ 60); `37ledger` pass p95 0.1–0.3 ms both (≤ 2); `37ledgerscroll` 0 frames > 32 ms both; `37ledgerlong` 0 long
  tasks both; `37ledgerend` 8.5 / 15.9 / 17.1 ms before (5 samples), 18.9 / 14.6 / 14.8 ms after (7 samples after a
  warm-up). The runs vary by more than the differences. `37ledgerend` misses its 16.7 ms in some runs before and after
  alike; a CPU profile of 5 presses (scratch CDP profile, not kept) puts 1–3 ms in the key handler and the rest in the new
  set's grid draw (`ResultGrid`, `textPhysical`, canvas `fillText`) and the style and layout of the 500 re-rendered chips.
  Not optimised here: OPEN-ITEMS names the next step (memoised chip buttons). Metric 35 is a Vitest measure and passed in
  `pnpm test`.
