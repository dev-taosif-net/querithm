# Grid edit: setting NULL on existing rows (audit and plan, 2026-12-21)

**Status:** implemented 2026-12-22 (items 1–5 of the plan, with the tests and the smoke step below). Item 6 (Ctrl+0 inside the
open cell editor) stays open by design: [OPEN-ITEMS.md](../OPEN-ITEMS.md). Choices made while implementing: the cell
viewer keeps the word `NULL` as text (the one place it can be written) and maps only a cleared number, date… to NULL;
Delete and Backspace set NULL on a cell range only, and on whole selected rows say to use Ctrl+Delete (Ctrl+0 still sets
whole rows); the ⋯ menu item with nothing selected says to select the cells first. From the review rounds: Delete and Backspace are
handled in the grid's `onKeyDown` and Glide's `onDelete` stays "clear nothing" (Glide's cut calls it, and a cut must only
copy); cells already NULL are left out (no empty undo step); more than 100,000 cells at once (the fill handle's limit)
are refused with a toast; on a new row an emptied number, date… cell goes back to DEFAULT when the column has one.

## What the owner reported

Inserting rows from the results grid handles NULL as expected. On existing rows (UPDATE), NULL does not work: a cell
cannot be set to NULL, and a cell that should read NULL is not drawn in the NULL colour.

## How it was checked

The browser build (`pnpm build:web` + `scripts/dev-bridge.mjs` + `vite preview`, headless Chrome through
puppeteer-core) on an in-memory SQLite table `t (id INTEGER PRIMARY KEY, name TEXT, qty INTEGER, note TEXT NOT NULL
DEFAULT 'x')`, real Glide grid (the Vitest suite mocks Glide, so it cannot show these). Each action below was done on an
existing row in edit mode, then the staged counts, the grid's accessible table and a screenshot were read.

| Action on an existing row | Result |
|---|---|
| Ctrl+0 on a selected cell | NULL staged, NULL chip drawn. Works. |
| Ctrl+0 on a NOT NULL column | NULL staged, cell red, "does not allow NULL". Works. |
| Type `NULL` in the cell editor, Enter | **Text `'NULL'` staged**: drawn as plain text, no chip; on SQLite's INTEGER column accepted as is (the string would be written). |
| Clear the cell editor, Enter | `''` staged (blank cell); on a number or date column the cell goes red ("Not a number", "Use yyyy-mm-dd"). |
| Delete (no editor open) | **Nothing.** |
| Backspace (no editor open) | **Nothing** (Glide maps its delete key to Delete only on Windows/Linux, `Backspace\|Delete` on macOS). |
| Ctrl+0 with the cell editor open | **Nothing**; the editor keeps its text. |
| Type `5` into a NULL cell of SQLite's INTEGER column | Staged, but drawn **left-aligned** while the column's other numbers are right-aligned. |

Insert feels right only because a new row's untouched cells already are NULL (`staging.cell`). The sidecar is not at
fault: `PatchBuilder.Build` sends `IsNull` as a NULL parameter in UPDATE and refuses it on a NOT NULL column
([PatchBuilder.cs:47](../../sidecar/Querithm.Core/Execution/PatchBuilder.cs#L47)).

## Findings

1. **Typed `NULL` is text.** `onCellEdited` stages `nv.data` as it is
   ([ResultGrid.tsx:1379](../../src/results/ResultGrid.tsx#L1379)), while paste maps a cell reading exactly `NULL` to SQL
   NULL ([ResultGrid.tsx:1477](../../src/results/ResultGrid.tsx#L1477)). The two ways of entering a value disagree. This
   is what the owner saw as "the colour is wrong": the cell shows the word, not the chip.
2. **Delete / Backspace do nothing in edit mode.** `onDelete={staging ? () => false : undefined}`
   ([ResultGrid.tsx:1930](../../src/results/ResultGrid.tsx#L1930)) swallows Glide's delete.
3. **Ctrl+0 is the only way to NULL, and it is hard to find.** It is named only in the hint line
   ([ResultsPanel.tsx:750](../../src/results/ResultsPanel.tsx#L750)); the edit row's ⋯ menu
   ([ResultsPanel.tsx:979](../../src/results/ResultsPanel.tsx#L979)) has no "Set NULL".
4. **Clearing a cell of a type that has no empty value stages `''`**, which that type cannot hold (an error at the
   cell, or on SQLite a stored `''` in an INTEGER column).
5. **Ctrl+0 inside the open cell editor does nothing.** Glide's overlay owns the keys, and the app's keydown handler lets
   grid keys pass to it ([commands.ts:263](../../src/app/commands.ts#L263)).
6. **A staged number in a dynamically typed column is left-aligned.** `stagedCell` right-aligns only by the column kind,
   or by the storage class of an unstaged Arrow value ([ResultGrid.tsx:1110](../../src/results/ResultGrid.tsx#L1110)).

## Decisions (owner, 2026-12-21)

- **Delete** (and Backspace on Windows/Linux) on selected cells **sets them to NULL**, as Ctrl+0 does. Staged only,
  undoable; Ctrl+Delete still marks rows for deletion.
- **Clearing a cell depends on the column type:**
  - text types keep `''` (empty string and NULL stay distinct);
  - types that have no empty value (numbers, dates and times, booleans, GUIDs, binary, JSON, arrays…) get **NULL**.
- Typing exactly `NULL` stages SQL NULL (the same rule paste already has).

## Plan

One vertical slice, UI only (no contract or sidecar change).

### 1. "Has an empty value" per type and engine — `src/results/cellInput.ts`

Add `emptyIsNull(type: string, engine: Engine): boolean` beside `validateCellInput`, reusing `parseType`,
`INT_RANGES` and each engine's `intRanges`:

| Clearing gives NULL | Clearing keeps `''` |
|---|---|
| every integer name (`INT_RANGES`, the engine's `intRanges`, `year`), `decimal`, `numeric`, `number` (Oracle), `money`, `smallmoney`, `float*`, `real`, `double*`, `binary_float`, `binary_double`, `bit`, `bool`, `boolean`, `date`, `time*`, `datetime*`, `smalldatetime`, `timestamp*`, `timestamptz`, `datetimeoffset`, `interval*`, `uuid`, `uniqueidentifier`, `binary`, `varbinary`, `image`, `bytea`, `blob`/`bytes` where the engine's input form is hex (empty bytes are written `0x`), `json`, `jsonb`, any array type (`int[]`) | `char`, `nchar`, `varchar`, `nvarchar`, `character*`, `text`, `ntext`, `string`, `clob`, `nclob`, `varchar2`, `nvarchar2`, MySQL `enum` / `set` (`''` is a value there), SQL Server `xml` (it takes `''`), and **every type not in the left column** (a PostgreSQL domain, a user-defined type): when in doubt, keep what the user typed |

- **SQLite** (`anyValue`): decide by the declared type's affinity, by the same substrings SQLite itself uses: `INT`,
  `REAL`, `FLOA`, `DOUB`, `NUM`, `DEC`, `BOOL`, `DATE`, `TIME` → NULL; `CHAR`, `CLOB`, `TEXT`, `BLOB` or no declared
  type → `''`. Check first what `EditColumn.type` holds for SQLite (the declared type text, or empty).
- **Oracle:** no special case; the server already stores `''` as NULL in `VARCHAR2`.
- **DuckDB / ClickHouse / CockroachDB / TiDB:** their type names go through the same table (`String` in ClickHouse is
  text; ClickHouse grid edit is refused today, but keep the rule right).

### 2. One way to turn typed text into a staged cell — `src/results/staging.ts`

Add `typedCell(text: string, col: EditColumn | undefined, engine: Engine): Cell`:

- `text === "NULL"` → `{ value: null }` (exact upper case: what Copy writes and the chip shows; `null` lower case stays
  text, it is a common JSON / code value);
- `text === ""` and `emptyIsNull(col.type, engine)` → `{ value: null }`;
- else `{ value: text }`.

Use it in `onCellEdited`, in `onPaste` (in place of its own `v === "NULL"` check), and in the cell viewer's `onSave`
(after its existing "saved unchanged stays NULL / DEFAULT" rule). Writing the literal text `NULL` remains possible only
through the cell viewer (multi-line and long values) — say so in the hint's tooltip, not as new UI.

### 3. Delete / Backspace — `src/results/ResultGrid.tsx`

- `onDelete`: when `rs.complete`, stage `{ value: null }` for `selectedCells()` through `stage()` (the same path as
  Ctrl+0: locked cells skipped with the existing toast, one undo step); always return `false` so Glide clears nothing
  itself.
- Backspace on Windows/Linux: handle it in `onKeyDown` when no editor is open (plain Backspace, no modifier), same
  action; add it to the "rows still loading" key guard there.
- Extract the Ctrl+0 body into one `setNull()` used by Ctrl+0, Delete, Backspace and the menu item.

### 4. Discoverable — `ResultGridHandle` and `ResultsPanel.tsx`

- `ResultGridHandle.setNull?(): void`.
- ⋯ menu: "Set selected cells to NULL", hint `Ctrl+0`, unavailable while loading or applying (same reasons as the other
  items).
- Hint line: `Type or double-click to edit · Ctrl+0 or Delete NULL · …` (keep the leading `Type or double-click to edit`,
  the UI smoke waits for it).

### 5. Alignment of a staged number — `stagedCell`

Right-align a staged value in a dynamically typed column (`c.classField != null`) when the column reads as numbers so far
(`memory.auto?.num[col] === true`) and the staged text is a number (`isDecimal`-style check on the value, not on SQL).

### 6. Not fixed here: Ctrl+0 inside the open editor

Needs a custom Glide editor (`provideEditor`) or a portal key listener that closes the overlay; after step 2, typing
`NULL` in the editor does the same. Record it in `docs/OPEN-ITEMS.md` when this change lands.

## Tests

Vitest (each must fail before its fix where it is a bug):

- `cellInput.test.ts`: `emptyIsNull` for each active engine — SQL Server, PostgreSQL, MySQL / MariaDB, Oracle, SQLite,
  DuckDB, ClickHouse, CockroachDB, TiDB — covering a number, a date, a boolean, a GUID, a binary, JSON, an array, a text
  type, MySQL `enum`, SQL Server `xml`, an unknown type (keeps `''`), and SQLite affinities (`INTEGER`, `VARCHAR(10)`,
  `DATETIME`, no type).
- `staging.test.ts`: `typedCell` (`NULL`, `null`, `''` on a number and on a text column, plain text).
- `ResultGrid.test.tsx`: typed `NULL` on an existing row stages NULL and draws the chip (`displayData` `NULL`, `data`
  `""`); clearing a number cell stages NULL, clearing a text cell stages `''`; `onDelete` stages NULL for the selection
  and returns `false`; Backspace does the same, and nothing while rows are loading; a locked cell is skipped with the
  toast; the staged number is right-aligned in a dynamic column; paste of an empty cell into a date column stages NULL.
- `ResultsPanel.test.tsx`: the ⋯ menu item calls `setNull`, and is unavailable while loading.

Sidecar (no code change expected; guard the behaviour the UI now relies on):

- `sidecar/Querithm.Tests/FileEngines/` (SQLite, DuckDB, temp-dir files, plain `pnpm test`): an UPDATE patch with
  `IsNull` writes NULL (`SELECT x IS NULL`), and one with text `NULL` writes the text.
- Integration (`QUERITHM_IT=1`, Docker fixture): the same UPDATE-to-NULL on SQL Server, PostgreSQL, MySQL, MariaDB,
  Oracle, CockroachDB and TiDB, on a date and a number column, through `data.apply`.

UI smoke (`scripts/bench/smoke-ui.mjs`, grid edit step): type `NULL` into a cell, press Delete on another, then Review
SQL shows `= NULL` for both.

## Gate

`pnpm test`; `QUERITHM_IT=1 dotnet test sidecar` (fixture up) for the integration cases;
`node scripts/bench/smoke-ui.mjs out/`; `/review-fix`. No dependency, contract, security rule or §14 critical path
changes are expected. Grid typing/scroll is untouched apart from one more check in `stagedCell` for staged cells only.

## Release note lines (when it lands)

Results grid: "You can now set a cell to NULL by pressing Delete, by typing NULL, or from the ⋯ menu (Set selected cells
to NULL), as well as with Ctrl+0." / "Clearing a number, date, yes/no or similar cell now sets it to NULL. A text cell
you clear stays an empty text." / "Typing NULL into a cell now sets NULL. Before, it saved the word NULL as text."
