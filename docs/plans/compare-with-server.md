# Compare with server: a diff that goes straight to the changes

A bound tab (Modify on a procedure, function, view, package or trigger) has **⇄ Compare with server**. This plan makes that diff work like VS Code's source-control diff: it opens on the first change, steps between changes, says how much changed, colours the changes so they stand out, and lets the user act on a change from inside the diff.

The work is UI only. The server read ([`compareWithServer`](../../src/app/actions.ts), `readBound` / `definitionOf`) stays as it is: no contract, sidecar or Rust change.

## Today

- [`QueryTab.tsx`](../../src/app/QueryTab.tsx) header button → [`compareWithServer`](../../src/app/actions.ts) → `ask({ kind: "diff" })` → [`DiffDialog`](../../src/app/Dialogs.tsx), a 1100 px × 60vh modal.
- The diff opens at line 1. It has no next/previous control and no change count.
- Tints are deliberately faint so syntax colours keep 4.5:1. In [`tokens.css`](../../src/theme/tokens.css), `--q-diff-insert` is 4.5 % in the dark theme and 3.8 % in the light theme. A change is easy to miss.
- When the tab matches the server, an empty diff opens anyway.
- The right side is a read-only copy of the tab, so nothing can be fixed from the diff.
- The Apply conflict ("Server definition changed") uses the same dialog with an `okLabel`.
- The bound header labels anything other than a procedure or a view as `BOUND FUNCTION`, including a trigger or a package.

Monaco 0.52.2 already has everything needed: `goToDiff`, `getLineChanges`, `onDidUpdateDiff`, `hideUnchangedRegions`, `renderMarginRevertIcon`, `renderSideBySide`.

## Owner decisions

The plan follows the recommended choice unless the owner picks the other one.

| # | Question | Recommended | Alternative |
| --- | --- | --- | --- |
| 1 | When the tab matches the server | No dialog; a success toast ("matches the server") | Open the dialog with a "Same as server" banner |
| 2 | Editing inside the diff (Slice 3) | Yes, in this workstream | Read-only diff only |
| 3 | Quick-diff bars in the main editor (Slice 4) | A separate later workstream | Ship with Slices 1–3 |
| 4 | Where the compare opens | A larger modal (≈92vw × 85vh) | Its own editor tab, as VS Code does (much more work: tab kind, persistence, restore) |

## Status (2026-12-20)

Slices 1, 2 and 3 are done, with the recommended answer to every decision (owner, 2026-12-20): a toast when the tab matches the server (1), editing inside the diff in this workstream (2), quick-diff bars left to a later workstream (3), a 92vw × 85vh modal (4). The dialog is [`DiffDialog.tsx`](../../src/app/DiffDialog.tsx); it serves the Apply conflict too. Open from the gate: the smoke step, the §14 row and a look at the colours in the running app ([OPEN-ITEMS](../OPEN-ITEMS.md)). Next: Slice 4 as its own workstream.

## Slice 1: go straight to the changes

- [x] **Open on the first change.** After the first `onDidUpdateDiff`, reveal the first change in the middle of the view and put the cursor on it. A diff that never computes (a disposed dialog, a cancelled diff) leaves the view at the top. Nothing waits on it.
- [x] **Toolbar:** `↑ Previous` / `↓ Next` buttons and a counter ("Change 2 of 5"). Keys: F7 / Shift+F7, plus Alt+F5 / Shift+Alt+F5 as VS Code has them. At the last change, Next wraps to the first. *F7 was Monaco's accessible diff viewer in this dialog; an "Accessible view" button opens it now.*
- [x] **Fold unchanged text** with `hideUnchangedRegions` (3 context lines, "⋯ N hidden lines" to expand). A "Show full text" toggle turns folding off.
- [x] **Side by side / Inline** toggle. The choice is saved in settings and used by every diff dialog.
- [x] **No difference:** `compareWithServer` compares the two texts before opening anything.
  - Identical: a success toast, no dialog (decision 1).
  - Whitespace only: a toast "Only whitespace differs" with a **Show** action that opens the diff with Ignore whitespace off.
  - Decide which case applies on the same normalisation Monaco's `ignoreTrimWhitespace` uses (trim each line, compare line by line). The toast must never say "same" when the diff would show a change.
- [x] **Larger dialog:** about 92vw × 85vh. The editor fills the height, so the 60vh fixed height goes.

## Slice 2: colour and clarity

- [x] **Header chips:**
  - Left, in the removal colour: `● SERVER · <profile> / <database>`.
  - Right, in the insert colour: `● THIS TAB`, with `unsaved` when the tab is dirty. *Done for a tab with a file: only such a tab is ever dirty (`unsaved` = its file is not saved); a Modify tab without one has nothing to save.*
  - Between them, the summary: **+12** in the insert colour, **−3** in the removal colour, then `· 4 changes`. It is computed from `getLineChanges()` and updates when the diff does.
- [x] **Colour outside the text** (all but the changed-word borders, see below). The text tints stay at their contrast-checked strength. The stronger colour goes where it cannot lower text contrast:
  - gutter bars: `diffEditorGutter.insertedLineBackground` / `removedLineBackground`; *done as a 3 px CSS bar on the gutter's edge instead: Monaco's gutter fill covers the whole margin, line numbers included (§16 "Compare with server colours");*
  - overview ruler marks: `diffEditorOverview.insertedForeground` / `removedForeground`, so the scrollbar shows where every change is, as in VS Code;
  - borders on changed words: `diffEditor.insertedTextBorder` / `removedTextBorder`. *Not done: those keys box every line of a whole-line change, and a CSS mark striped blocks of new lines (Monaco draws them like a changed word). Open in [OPEN-ITEMS](../OPEN-ITEMS.md).*
- [x] **New tokens** (`--q-diff-insert-bar`, `--q-diff-remove-bar` and any changed-word tint) in **every** app theme in [`tokens.css`](../../src/theme/tokens.css) and [`appThemes.ts`](../../src/theme/appThemes.ts). [`contrast.test.ts`](../../src/theme/__tests__/contrast.test.ts) checks each one:
  - bars at least 3:1 against `--q-bg` (non-text UI);
  - any tint behind text keeps every syntax token at 4.5:1.
  - Insert and removal must stay apart for deuteranopes, as the warning mark already does (app-themes §4.3). Each chip also carries a sign (`+` / `−`), so the meaning never depends on colour alone.
- [x] **Prod profile:** the dialog gets the red prod border that the bound header already has. *Done as the dialogs' Production rule (`topRule`, 3 px of `--q-env-prod` along the top), as the profile editor has it: a full red border is the destructive-confirmation look.*
- [x] **Header label:** the bound header names the real kind (`BOUND TRIGGER`, `BOUND PACKAGE`, …) instead of `FUNCTION`.

## Slice 3: act from the diff

- [x] **The right side is the tab's own model, not a copy.** Edits in the diff land in the tab, and Ctrl+Z works. On close, the dialog disposes only the server model, never the tab's. A test checks that the tab's model is alive and still attached to the main editor after the dialog closes.
  - The main editor stays the single shared Monaco instance (§12). The diff widget is the separate viewer it already is today.
- [x] **Per-change revert arrow** (`renderMarginRevertIcon`) replaces that change in the tab with the server's text. *Monaco draws these arrows in Side by side only, and only with its newer gutter menu off (`renderGutterMenu: false`); in Inline, Reset tab to server and the tab's own editing are the way back.*
- [x] **Footer actions:**
  - **Reset tab to server** asks for confirmation, then replaces the whole tab with the server text in a single undo step.
  - **Apply…** closes the dialog and calls [`applyProcedure`](../../src/app/actions.ts). The production guard and destructive checks run in the sidecar as today; this adds no new path around them.
- [x] **Read-only tab:** the right side stays read-only and the revert arrows are hidden.
- [x] **Apply conflict dialog:** it gets Slice 1's navigation and Slice 2's colours. It stays read-only because it is a yes/no decision. *Done with Slices 1–2: it is the same dialog.*
- [x] **The tab changes while the dialog is open** (another apply ends, the tab closes):
  - if the tab closes, the dialog closes;
  - if the bound object is re-bound, the summary recomputes and nothing is written to a stale model. *Done as: once the tab is applied or bound otherwise (`sameBinding`), the dialog says so, the right side goes read-only, and the arrows, Reset and Apply… go: the left text is no longer the server's.*

## Slice 4 (separate workstream, decision 3): quick-diff bars in the editor

- [ ] Green, blue and red bars in the main editor's gutter on a bound tab, against the definition as it was opened (a stored baseline, no server read). Clicking a bar opens the compare at that change.
- [ ] The diff runs in a worker, debounced, with no React render on a keystroke (§12). It needs a new §14 row (typing latency on a 5,000-line procedure with bars on) and a `pnpm bench` run against the previous result. Fail the change on a regression over 20 %.

## Engines

Compare is available wherever Modify is: views on every engine, routines and packages where the engine has them, and triggers. That covers SQL Server, PostgreSQL, MySQL / MariaDB, Oracle, SQLite, DuckDB, ClickHouse, CockroachDB and TiDB.

The change is engine-neutral except for the Monaco language id. Each engine gets a Vitest case that opens the compare with its language id and gets navigation and the summary. An engine with no routines shows no Modify, so it shows no compare button either. A test keeps that so.

## Tests and gate

- **Vitest, [`Dialogs.test.tsx`](../../src/app/__tests__/Dialogs.test.tsx):**
  - reveal the first change;
  - next/previous, wrap, counter;
  - fold toggle and inline toggle (setting saved);
  - summary counts;
  - Slice 3: revert edits the tab's model, the tab's model is still alive after dispose, read-only hides the revert arrows;
  - the prod border.
- **Vitest, [`actions.test.ts`](../../src/app/__tests__/actions.test.ts):**
  - identical → toast and no dialog;
  - whitespace-only → toast with Show;
  - failure paths stay covered: tab closed during the read, object not found, session gone, a second click while reading.
- **Vitest, [`contrast.test.ts`](../../src/theme/__tests__/contrast.test.ts):** the new tokens in every theme.
- **E2E:** add a compare step to `node scripts/bench/smoke-ui.mjs out/`: open a bound view, edit it, compare, land on the change, revert it.
- **§14:** add a row "compare dialog: open to first change shown", measured on a 5,000-line procedure, with a target set from the first measurement.
- **Gate:** `pnpm test`, the smoke step, then `/review-fix`. No dependency is added, so no audit run is needed.
- **Docs and release notes:** update the §16 / spec text if the dialog's behaviour is described there. Add a release-notes entry in easy English, for example: "Compare with server now opens on the first change and shows how many lines changed."
