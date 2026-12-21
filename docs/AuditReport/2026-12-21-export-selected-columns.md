# Results grid: export only the selected columns (audit and plan, 2026-12-21)

**Status:** implemented on 2026-12-22, as planned, in one change (`feat(results): export only the selected columns`).
The owner took the recommended answer to all four questions on 2026-12-22 (see "Owner's decisions" at the end). Where
the change differs from the plan's wording:

- `selectedColumns` and the read-only lookup (`peekGridView`) live in `src/results/gridMemory.ts`, with the grid's
  memory types and map, and `ResultGrid.tsx` re-exports `selectedColumns`. The Results panel loads the grid lazily;
  importing a value from `ResultGrid.tsx` would have pulled the grid (and Glide) into the startup chunk.
- The entries' tooltip needed a `title` field on menu entries (`src/app/ToolbarMenu.tsx`). It lists the column names,
  at most 20, then "and N more".
- Review round 1: the longer Export menu could run past the window bottom, since menus opened from a button always
  opened downward with no height cap. Such a menu now opens above its button when it does not fit below and there is
  more room above, and is capped to the room on its side (it scrolls).
- The busy text in the status bar names the columns too (`Exporting 1,234 rows (3 of 12 columns) to CSV…`).
- The pane cases ("a pane's download button uses that pane's selection") are in `ResultsPanel.layouts.test.tsx`, which
  already lays out several sets; the other panel cases are in `ResultsPanel.test.tsx`.

What was left open is in [OPEN-ITEMS](../OPEN-ITEMS.md) ("Left by exporting the selected columns").

## What the owner asked

Columns can be selected in the results grid with Ctrl+click on the headers (and Shift+click for a range). When one or
more columns are selected and the user exports, can the file hold only those columns?

## What happens today

Export always writes **every column and every fetched row** of the result set, whatever is selected.

- The Export menu (the bottom bar's **Export** button, and each pane's download button in a split layout) calls
  `exportResultSet(rs, format, name)` ([ResultsPanel.tsx:250](../../src/results/ResultsPanel.tsx#L250)). It gets the
  result set only, no selection.
- `exportResultSet` sends all of the set's Arrow batches to the export worker
  ([export.ts:113](../../src/results/export.ts#L113)).
- The worker builds the column list from the schema (`buildColumns`) and writes each of them
  ([export.worker.ts:47](../../src/results/export.worker.ts#L47) for Excel,
  [export.worker.ts:162](../../src/results/export.worker.ts#L162) for CSV, TSV and JSON).
- The closest thing today is copy: Ctrl+C / **Copy with headers** copy only the selection. It goes to the clipboard,
  not to a file, so it does not suit a large result.

Facts the plan depends on:

1. **A grid column is not an Arrow field.** The grid's column `i` is `rs.columns[i]` (`buildColumns`), and its
   `field` is the Arrow child index. Hidden sibling fields sit beside it: `<col>__truncated` (a cut LOB),
   `<col>__offset` (SQL Server `datetimeoffset` minutes) and `<col>__class` (SQLite's storage class), and
   `formatValue` reads them through the whole `vectors` array ([model.ts:238](../../src/results/model.ts#L238)).
   Dropping Arrow fields before the worker would lose them; picking from the worker's `cols` list keeps them.
2. **The selection is readable without the grid's handle.** Each grid keeps its selection in its view memory,
   `gridView(rs, viewKey).selection` ([ResultGrid.tsx:73](../../src/results/ResultGrid.tsx#L73), written at
   [ResultGrid.tsx:988](../../src/results/ResultGrid.tsx#L988)). Only the selected pane's grid gets `handleRef`
   ([ResultsPanel.tsx:325](../../src/results/ResultsPanel.tsx#L325)), so a pane's own Export button must read the
   memory, not the handle. The memory is cleared when the rows are re-sorted or re-filtered (`viewVersion`).
3. **Columns cannot be reordered or hidden in the grid**, so "grid order" and "query order" are the same today.
4. **Export ignores the grid's sort and filter** (it writes `rs.batches` in fetched order). See "Related finding".

## Plan

One vertical slice, UI only: no contract, sidecar or Rust change, and it works the same on every engine (SQL Server,
PostgreSQL, MySQL / MariaDB, Oracle, SQLite, DuckDB, ClickHouse, CockroachDB, TiDB), because the export already runs
over the Arrow data the grid holds.

### 1. The worker writes a subset of columns — `src/results/export.worker.ts`

- `ExportRequest.columns?: number[]`: indices into `buildColumns(schema)` (the grid's column indices), in the order to
  write. Absent means every column (today's behaviour).
- One helper, `pickColumns(cols, columns)`, used by `xlsx` and `textParts`: returns `cols` filtered to the given
  indices, in the order given; ignores an index out of range or repeated (untrusted input to the worker); an empty
  result after that means every column, so a stale selection never writes an empty file.
- Keep `vectors` whole, so `flagField`, `offsetField` and `classField` still work for the kept columns.
- Header (CSV/TSV), JSON keys and the Excel header row and column widths all come from the picked list.
- `exportAll` (every result set of a run) does not take `columns`: a selection belongs to one set.

### 2. `exportResultSet` passes the columns — `src/results/export.ts`

- `exportResultSet(rs, format, baseName, columns?: number[])`, sent in the request.
- Busy key: add the columns (`busyKey("export", setId(rs), format, columns?.join("-") ?? "all")`), so a full export
  and a selected-columns export of the same set can run at the same time, and a second click on the same one is still
  ignored.
- Success toast: `Exported 1,234 rows (3 of 12 columns) to …` when columns were given.

### 3. Reading the selection — `src/results/ResultGrid.tsx`

- Export `selectedColumns(rs: ArrowResultSet, viewKey = "primary"): number[]`: the whole-column selection from
  `gridView(rs, viewKey).selection.columns`, sorted ascending (grid order), indices below `rs.columns.length` only.
  Do not create a view memory when there is none (return `[]`): add a read-only lookup beside `gridView` so the panel
  does not leave an entry behind for a set that was never shown.

### 4. The menu entries — `src/results/ResultsPanel.tsx`

- `exportItems(s)` adds, when `selectedColumns(s)` is not empty and the set's grid is shown (not the chart view):

  ```
  Excel (.xlsx)
  CSV
  TSV
  JSON
  ─────────
  Selected 3 columns: Excel (.xlsx)
  Selected 3 columns: CSV
  Selected 3 columns: TSV
  Selected 3 columns: JSON
  ─────────
  All 2 result sets: …          (unchanged)
  ```

  One column reads `Selected column "name": Excel (.xlsx)` (name cut to about 30 characters). The entries' tooltip lists
  the column names.
- The full-export entries stay first and unchanged, so nothing a user does today writes a different file.
- The same list serves the bottom bar's **Export** button and each pane's download button, so both get it. A pane reads
  its own grid's selection (fact 2).
- File name: unchanged (`<tab>-result1.csv`).
- The truncated-set warning toast stays as it is.

### 5. Docs

- `docs/ARCHITECTURE.md` §7 ("Export to CSV/JSON runs in a web worker over the same Arrow data", around line 1004):
  add that the user can export only the selected columns, picked in the worker so hidden sibling fields stay readable.
- Remove this plan's entry from `docs/OPEN-ITEMS.md` in the same change.

## Tests

Vitest; every new behaviour gets a case, and the engine cases go through the existing per-engine fixtures.

- `export.worker.test.ts`:
  - CSV / TSV / JSON / Excel with `columns: [2, 0]` write only those two, in that order (header, values, JSON keys,
    Excel header row);
  - `columns` absent, empty, or only out-of-range / repeated indices: every column, as today;
  - a set with no rows and `columns`: header of the picked columns only;
  - batches are still released one at a time with `columns` (the existing drain cases, one more `it.each` row).
- `export.engines.test.ts`: for each active engine, export a subset that includes the column with a hidden sibling
  where the engine has one: a cut LOB (`__truncated`), SQL Server `datetimeoffset` (`__offset`), a SQLite dynamically
  typed column (`__class`, JSON numbers stay numbers). The values must match the full export's values for those columns.
  `fixtures.ts` has shapes for MySQL, SQLite, DuckDB and Oracle only (`mySqlShapes`, `sqliteShapes`, `duckDbShapes`,
  `oracleShapes`); add `sqlServerShapes` (with a `datetimeoffset` and its `__offset`), `postgresShapes` and
  `clickHouseShapes` as the sidecar's encoder sends them. CockroachDB and TiDB are encoded by the PostgreSQL and MySQL
  providers, so they run the PostgreSQL and MySQL shapes under their own engine name (a case each, not a skip).
- `export.test.ts`: `exportResultSet` sends `columns` in the request; a full export and a selected-columns export of the
  same set and format both start (different busy keys); the same selected export twice starts once; the toast names
  `3 of 12 columns`.
- `ResultGrid.test.tsx`: `selectedColumns` returns the Ctrl+click selection sorted; `[]` after a sort clears the
  selection; `[]` for a set never shown, and it leaves no view memory behind.
- `ResultsPanel.test.tsx`: no selection → the menu is as today; two columns selected → the four `Selected 2 columns`
  entries, after the full ones, and one runs `exportResultSet` with those indices; one column → `Selected column "x"`;
  a cell range with no whole column selected → the menu is as today (decision 3); chart view → no selected entries;
  a pane's download button uses that pane's selection, not the selected pane's.

UI smoke (`scripts/bench/smoke-ui.mjs`): the Export popup audit already opens the menu; add a step that Ctrl+clicks two
headers, opens Export, and checks the `Selected 2 columns` entries are there and not clipped. Saving the file is not
driven there (the browser build's save path is a download).

No sidecar test is needed: nothing in the sidecar changes.

## Gate

`pnpm test`; `node scripts/bench/smoke-ui.mjs out/` (the Export menu is touched); `/review-fix`.
Not affected: contract, sidecar, Rust, dependencies, security rules (§13: the file still goes through the shell's save
dialog), and the §14 critical paths (grid typing and scroll are untouched; the export runs in its worker as before).
No speed claim is made: writing fewer columns does less work, but no number is measured for it.

## Related finding (not in this plan)

**Export ignores the grid's sort and filter.** A sorted or filtered grid exports every fetched row in fetched order
(`setBuffers` sends `rs.batches`; the view's row order `rs.view` is never used). A user who filters to 10 rows and
exports gets all of them. This is older than this plan and the owner has not decided whether export should follow the
view. Exporting only the selected rows (decision 4) is left to the same decision. Recorded in `docs/OPEN-ITEMS.md`.

## Owner's decisions (2026-12-22)

The owner took the recommended answer to each question. The rejected alternatives are kept for the record.

1. **Separate entries, not a different Export.** `Selected N columns: …` entries sit below the full ones (plan step 4);
   the full entries keep writing every column. Rejected: making the normal entries export only the selected columns,
   because a selection left from earlier would silently give a file with fewer columns.
2. **Column order: grid order (left to right).** This is the query's order today, since columns cannot be moved
   (fact 3); `selectedColumns` sorts ascending (plan step 3). Rejected: the order of the Ctrl+clicks, because the
   selection does not keep that order and it would need extra state.
3. **A cell range selection is not covered.** Only whole-column selections (Ctrl+click / Shift+click on headers) give
   the `Selected …` entries; a range dragged over cells adds none. `selectedColumns` reads only
   `selection.columns`, never the range. Rejected: exporting the range's columns (every row), or only the range's
   rows and columns. Add a `ResultsPanel.test.tsx` case: a cell range with no whole column selected → the menu is as
   today.
4. **Selected rows are not in this change.** They belong with the sort / filter question in "Related finding" and are
   recorded with it in `docs/OPEN-ITEMS.md`.

## Release note lines (when it lands)

Results grid: "You can now export only some columns. Select the columns (Ctrl+click their headers, Shift+click for a
range), open Export, and pick one of the "Selected columns" options. The normal export still saves every column."
