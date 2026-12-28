// Staged grid edits. Nothing reaches the server on blur: edits, inserted rows and deletions are held
// here per result set until Apply. Old values are read from the Arrow data, never copied. Instances live outside React;
// components subscribe to `version`.
import type { EditColumn, Engine, GridApplyResult, GridPatchParams, GridValue, ResultEditInfo } from "../ipc/contract";
import { DEFAULT_ENGINE } from "../engines";
import { emptyIsNull, validateCellInput } from "./cellInput";

/** What the grid reads from the result set (ArrowResultSet implements it). */
export interface StagingSource {
  rowCount: number;
  columns: { ordinal: number; name: string; typeName: string; kind?: string }[];
  /** The whole value as text. */
  textPhysical(row: number, col: number): string | null;
  /** The value as the grid draws it: of a long binary value only the start. */
  shownPhysical?(row: number, col: number): string | null;
  /** The source has only the start of this value. */
  isTruncatedPhysical(row: number, col: number): boolean;
  /** The bytes of a binary cell; 0 for NULL and for every other column. */
  binaryLengthPhysical?(row: number, col: number): number;
}

/** A staged value: text (the grid's invariant form), SQL NULL (value null), or the server default (inserts only). */
export interface Cell {
  readonly value: string | null;
  readonly isDefault?: boolean;
}

/** The bytes a text takes in a request: UTF-8, with what JSON escapes. */
export function jsonBytes(s: string): number {
  if (!/[^ !#-[\]-~]/.test(s)) return s.length; // plain ASCII
  let n = s.length;
  for (let i = 0; i < s.length; i++) {
    const c = s.charCodeAt(i);
    if (c >= 0xd800 && c < 0xe000) {
      const pair = c < 0xdc00 && (s.charCodeAt(i + 1) & 0xfc00) === 0xdc00;
      n += pair ? 2 : 5; // four bytes for the two of them; half a pair is written as \ud800
      if (pair) i++;
    } else if (c >= 0x80) n += c < 0x800 ? 1 : 2;
    else if (c < 0x20) n += c === 10 || c === 13 || c === 9 || c === 8 || c === 12 ? 1 : 5;
    else if (c === 0x22 || c === 0x5c) n++;
  }
  return n;
}

/** The bytes a row takes in a request beside its values (its key and token), estimated. */
export const ROW_BYTES = 150;
/** The bytes of one value in a request, with its name and its two flags. */
export const valueBytes = (name: string, text: string | null | undefined): number => jsonBytes(name) + 50 + jsonBytes(text ?? "");

/** A text for a tooltip: a long one in part. */
export const brief = (text: string): string => (text.length > 300 ? `${text.slice(0, 300)}…` : text);

/**
 * The one way typed or pasted text becomes a staged cell: exactly `NULL` (what Copy writes and the chip shows) is SQL
 * NULL, and an empty value is NULL in a column whose type has no empty value (a number, a date…; see `emptyIsNull`);
 * anything else is the text. Lower-case `null` stays text (a common JSON / code value). `nullWord: false` (the cell
 * viewer) keeps the word NULL as text: the one place the literal text can still be written.
 */
export function typedCell(text: string, col: EditColumn | undefined, engine: Engine, opts: { nullWord?: boolean } = {}): Cell {
  if (text === "NULL" && opts.nullWord !== false) return { value: null };
  if (text === "" && col && emptyIsNull(col.type ?? "", engine)) return { value: null };
  return { value: text };
}

/** A grid row: an existing row (Arrow rows, then rows inserted by an earlier apply) or a pending inserted row. */
export type RowRef = { kind: "existing"; row: number } | { kind: "inserted"; index: number };

interface InsertedRow {
  id: number;
  values: Map<number, Cell>;
}

interface CommittedRow {
  values: Map<number, string | null>;
  /** Ordinals whose value the server generated and the grid does not know. */
  unknown: Set<number>;
}

interface StateSnapshot {
  edits: [number, [number, Cell][]][];
  inserted: { id: number; values: [number, Cell][] }[];
  deleted: number[];
}

/** What one patch carried (W2): the cells, rows and deletions as they were when it was built. */
interface Sent {
  updates: Map<number, Map<number, Cell>>;
  inserts: { id: number; values: Map<number, Cell> }[];
  deletes: number[];
}

export interface StagedCounts {
  updates: number;
  inserts: number;
  deletes: number;
}

const MAX_UNDO = 200;
/**
 * Undo steps are whole copies of the staged state (L1): past this many characters of copies (staged text plus a small
 * per-cell cost) the oldest steps go, so a large paste undone in place cannot hold 200 copies of itself.
 * The newest step always stays.
 */
export const MAX_UNDO_CHARS = 8_000_000;
const CELL_COST = 16;

/** The characters an undo step holds (its staged texts plus CELL_COST per cell or deleted row). */
function snapshotChars(s: StateSnapshot): number {
  let n = s.deleted.length * CELL_COST;
  // A fill puts one long text into many cells: it is held once, so it counts once.
  const long = new Set<string>();
  const cells = (list: [number, Cell][]) => {
    for (const [, { value }] of list) {
      n += CELL_COST;
      if (value == null || (value.length > 1000 && long.has(value))) continue;
      if (value.length > 1000) long.add(value);
      n += value.length;
    }
  };
  for (const [, list] of s.edits) if (n <= MAX_UNDO_CHARS) cells(list); // past the limit no more texts are compared
  for (const r of s.inserted) if (n <= MAX_UNDO_CHARS) cells(r.values);
  return n;
}
/** Long enough that reading it for every cell of a fill is seen. */
const isLong = (value: string | null): value is string => value != null && value.length > 1000;
/** Rows one Duplicate copies at most. */
export const MAX_DUPLICATE = 1000;
/** Why a binary value that the sidecar cut is not edited: the cell viewer writes text, and such a value can have megabytes. */
export const CUT_BINARY = "The grid holds only the start of this binary value: change it with an UPDATE statement";
export const CHANGED_ON_SERVER = "This row changed on the server after the query ran (or it was deleted). Re-run the query to edit it.";

export class GridStaging {
  edits = new Map<number, Map<number, Cell>>();
  inserted: InsertedRow[] = [];
  deleted = new Set<number>();
  /** Row-version token per existing row ("" when the table has none). */
  tokens = new Map<number, string>();
  /** Rows the server says changed since the query; editing them is refused. */
  conflicted = new Map<number, string>();
  /** Values written by earlier applies, shown instead of the Arrow values. */
  applied = new Map<number, Map<number, string | null>>();
  appliedDeleted = new Set<number>();
  committed: CommittedRow[] = [];
  /** Per-cell validation errors (key "row:ordinal" / "i<id>:ordinal"). */
  errors = new Map<string, string>();
  /** Why Apply is refused: a commit of these changes was cut short, so they may be written already (re-run the query). */
  outcomeUnknown?: string;
  /**
   * What the columns have had to show since editing began, by ordinal: the longest text and whether a NULL. The grid's
   * widths follow it and only grow, so an undo takes nothing back. Kept as values come: reading a paste of 50,000 rows
   * again on each later change was its largest cost there.
   */
  readonly shown = { chars: new Map<number, number>(), nulls: new Set<number>() };
  /** Columns that show NULL in a new row without a value (no default, not generated) and have not done so yet. */
  private unset: number[];
  version = 0;
  private undoStack: StateSnapshot[] = [];
  /** `snapshotChars` of every step in undoStack. */
  private undoChars = 0;
  private redoStack: StateSnapshot[] = [];
  private nextId = 1;
  private listeners = new Set<() => void>();
  private byOrdinal = new Map<number, EditColumn>();
  private colIndex = new Map<number, number>();
  /** Per patch built, what it carried: commit applies exactly that, whatever was staged while it was in flight (W2). */
  private sent = new WeakMap<GridPatchParams, Sent>();

  constructor(
    readonly edit: ResultEditInfo,
    readonly src: StagingSource,
    readonly engine: Engine = DEFAULT_ENGINE,
  ) {
    for (const c of edit.columns) this.byOrdinal.set(c.ordinal, c);
    src.columns.forEach((c, i) => this.colIndex.set(c.ordinal, i));
    this.unset = src.columns.map((c) => c.ordinal).filter((o) => !this.byOrdinal.get(o)?.hasDefault && !this.byOrdinal.get(o)?.generated);
  }

  /** A column shows this value now (DEFAULT shows "(default)", which needs no room of its own). */
  private show(ordinal: number, value: string | null, isDefault = false) {
    if (value == null) {
      if (!isDefault) this.shown.nulls.add(ordinal);
    } else if (value.length > (this.shown.chars.get(ordinal) ?? 0)) this.shown.chars.set(ordinal, value.length);
  }

  /** The columns a new row has no value for show NULL. */
  private showUnset(r: InsertedRow) {
    if (!this.unset.some((o) => !r.values.has(o))) return;
    for (const o of this.unset) if (!r.values.has(o)) this.shown.nulls.add(o);
    this.unset = this.unset.filter((o) => r.values.has(o));
  }

  subscribe = (cb: () => void) => {
    this.listeners.add(cb);
    return () => this.listeners.delete(cb);
  };

  getVersion = () => this.version;

  /** An Apply is in flight (started by the button, Ctrl+S or a prompt): the edit bar locks its buttons. */
  busy = false;

  /** Changes the last Apply wrote, until something is staged again or edit mode ends: the edit bar says so. */
  written = 0;

  setBusy(b: boolean) {
    if (this.busy === b) return;
    this.busy = b;
    this.changed();
  }

  private changed() {
    if (this.batching) return; // `batch` tells once, at its end: a paste of 50,000 rows told 50,001 times
    if (this.whole.size && !this.hasChanges) this.whole.clear(); // nothing left to check with them
    this.version++;
    this.listeners.forEach((l) => l());
  }

  /** Existing rows: the Arrow rows plus rows inserted by earlier applies. */
  get baseRows(): number {
    return this.src.rowCount + this.committed.length;
  }

  column(ordinal: number): EditColumn | undefined {
    return this.byOrdinal.get(ordinal);
  }

  get canInsert(): boolean {
    return this.edit.editable && !this.edit.insertBlockedReason;
  }

  // ------------------------------------------------------------------------------------------ reading

  /** The value the row has on the server as far as the grid knows (Arrow, or an earlier apply). `shown`: {@link StagingSource.shownPhysical}. */
  original(row: number, ordinal: number, shown = false): string | null {
    const ov = this.applied.get(row);
    if (ov?.has(ordinal)) return ov.get(ordinal)!;
    if (row >= this.src.rowCount) return this.committed[row - this.src.rowCount]?.values.get(ordinal) ?? null;
    const ci = this.colIndex.get(ordinal);
    if (ci == null) return null;
    return shown && this.src.shownPhysical ? this.src.shownPhysical(row, ci) : this.src.textPhysical(row, ci);
  }

  /** The row's original value is `value`. The whole text of a binary value is built only when it is as long and starts alike. */
  private isOriginal(row: number, ordinal: number, value: string | null): boolean {
    const shown = this.original(row, ordinal, true);
    const ci = this.colIndex.get(ordinal);
    if (value == null || shown == null || ci == null || this.src.columns[ci].kind !== "binary" || row >= this.src.rowCount || this.applied.get(row)?.has(ordinal))
      return value === shown; // shown whole
    if (this.src.binaryLengthPhysical && value.length !== 2 + 2 * this.src.binaryLengthPhysical(row, ci)) return false;
    if (shown.endsWith("…") && !value.startsWith(shown.slice(0, -1))) return false; // as long, but another start
    return value === this.original(row, ordinal);
  }

  /** The staged value if there is one, else the original; `shown`: that one as the grid draws it, for drawing alone. */
  cell(ref: RowRef, ordinal: number, shown = false): Cell & { staged: boolean; unknown?: boolean } {
    if (ref.kind === "inserted") {
      const r = this.insertedRow(ref.index);
      const c = r?.values.get(ordinal);
      if (c) return { ...c, staged: true };
      const col = this.column(ordinal);
      return col?.hasDefault || col?.generated ? { value: null, isDefault: true, staged: true } : { value: null, staged: true };
    }
    const staged = this.edits.get(ref.row)?.get(ordinal);
    if (staged) return { ...staged, staged: true };
    const committed = ref.row >= this.src.rowCount ? this.committed[ref.row - this.src.rowCount] : undefined;
    return { value: this.original(ref.row, ordinal, shown), staged: false, unknown: committed && this.isUnread(ref.row, ordinal) };
  }

  /** The server made this value of a row that an Apply added (a default, a trigger), and the grid never read it. */
  private isUnread(row: number, ordinal: number): boolean {
    return row >= this.src.rowCount && !!this.committed[row - this.src.rowCount]?.unknown.has(ordinal) && !this.applied.get(row)?.has(ordinal);
  }

  private insertedRow(index: number): InsertedRow | undefined {
    return this.inserted[index];
  }

  isDeleted(row: number): boolean {
    return this.deleted.has(row);
  }

  /** The cell's validation error; a new row's required column left empty counts too, so the cell itself shows it. */
  errorFor(ref: RowRef, ordinal: number): string | undefined {
    const err = this.errors.get(errKey(ref, ordinal));
    if (err || ref.kind !== "inserted") return err;
    const col = this.column(ordinal);
    return col && this.missing(this.inserted[ref.index], col) ? `${col.column} needs a value` : undefined;
  }

  /** A required column of a new row with no value: NOT NULL, no default, not generated or locked. */
  private missing(r: InsertedRow | undefined, c: EditColumn): boolean {
    if (!r || !c.column || c.locked || c.generated || c.nullable || c.hasDefault) return false;
    const v = r.values.get(c.ordinal);
    return !v || !!v.isDefault || v.value == null;
  }

  /** Why this cell cannot be edited, or null. `fullValue`: the edit needs no more than it carries (the cell viewer's whole value, NULL), so a shortened display is no obstacle. */
  lockReason(ref: RowRef, ordinal: number, fullValue = false): string | null {
    if (!this.edit.editable) return this.edit.reason ?? "Read-only";
    const col = this.column(ordinal);
    if (!col) return "Not part of the edited table";
    if (ref.kind === "inserted") {
      if (!this.insertedRow(ref.index)) return "The new row was removed";
      if (col.generated) return "Generated by the server on insert";
      if (col.locked) return col.lockReason ?? "Read-only column";
      return null;
    }
    if (this.appliedDeleted.has(ref.row)) return "This row was deleted";
    if (this.deleted.has(ref.row)) return "The row is marked for deletion";
    if (this.conflicted.has(ref.row)) return this.conflicted.get(ref.row)!;
    if (col.locked) return col.lockReason ?? "Read-only column";
    if (this.keyTruncated(ref.row)) return "The row's key is shortened in the grid, so the row cannot be matched";
    if (!fullValue && this.isTruncated(ref.row, ordinal) && !this.edits.get(ref.row)?.has(ordinal))
      return this.src.columns[this.colIndex.get(ordinal)!].kind === "binary" ? CUT_BINARY : "The value is shortened in the grid; open it in the cell viewer to edit the full value";
    return null;
  }

  /**
   * The value a copy of this cell carries (a fill-handle drag, Duplicate), or undefined when the grid does not hold it
   * whole: a value shown shortened, or one the server generated on an earlier apply and the grid never read back.
   */
  copyable(ref: RowRef, ordinal: number): Cell | undefined {
    if (this.isCut(ref, ordinal)) return undefined;
    const c = this.cell(ref, ordinal);
    if (c.unknown) return undefined;
    return c.isDefault ? { value: null, isDefault: true } : { value: c.value };
  }

  /** The value this cell shows is one the grid holds only the start of. */
  isCut(ref: RowRef, ordinal: number): boolean {
    return ref.kind === "existing" && !this.edits.get(ref.row)?.has(ordinal) && this.isTruncated(ref.row, ordinal);
  }

  /** An Apply wrote rows of this set: the run's own rows (sort, filter, chart, export) hold their old values. */
  get hasWritten(): boolean {
    return this.committed.length > 0 || this.applied.size > 0 || this.appliedDeleted.size > 0;
  }

  private writtenCount = { version: -1, changed: 0, added: 0 };

  /** How many of the run's rows an Apply changed or deleted, and how many it added that are still there. Counted once per version. */
  get writtenRows(): { changed: number; added: number } {
    if (this.writtenCount.version !== this.version) {
      const n = this.src.rowCount;
      let changed = 0, added = this.committed.length;
      // A later Apply keeps what it did to an added row under that row's number, past the run's own.
      for (const row of this.applied.keys()) if (row < n && !this.appliedDeleted.has(row)) changed++;
      for (const row of this.appliedDeleted) if (row < n) changed++; else added--;
      this.writtenCount = { version: this.version, changed, added };
    }
    return this.writtenCount;
  }

  /** An Apply changed, deleted or added this row. */
  isWritten(ref: RowRef): boolean {
    return ref.kind === "existing" && (ref.row >= this.src.rowCount || this.applied.has(ref.row) || this.appliedDeleted.has(ref.row));
  }

  /** An Apply wrote this cell, so the run's own value of it is an old one (or there is none: a row it added). */
  cellWritten(ref: RowRef, ordinal: number): boolean {
    return ref.kind === "existing" && (ref.row >= this.src.rowCount || !!this.applied.get(ref.row)?.has(ordinal));
  }

  /** The row is as the server sent it: nothing staged in it and nothing applied to it. */
  isUntouched(ref: RowRef): boolean {
    return ref.kind === "existing" && ref.row < this.src.rowCount && !this.edits.has(ref.row) && !this.applied.has(ref.row);
  }

  /**
   * The characters of a cell's text for the size limit of a copy: of a value staged or applied here, and of a binary one.
   * 0 for every other value that the server sent: counting its characters would read it.
   */
  copySize(ref: RowRef, ordinal: number): number {
    if (ref.kind === "inserted") return this.insertedRow(ref.index)?.values.get(ordinal)?.value?.length ?? 0;
    const staged = this.edits.get(ref.row)?.get(ordinal);
    if (staged) return staged.value?.length ?? 0;
    const ov = this.applied.get(ref.row);
    if (ov?.has(ordinal) || ref.row >= this.src.rowCount) return this.original(ref.row, ordinal)?.length ?? 0;
    const ci = this.colIndex.get(ordinal);
    return ci == null ? 0 : 2 * (this.src.binaryLengthPhysical?.(ref.row, ci) ?? 0);
  }

  /** The row's value is one the grid holds only shortened; not once an apply wrote it (the grid knows that one whole). */
  isTruncated(row: number, ordinal: number): boolean {
    const ci = this.colIndex.get(ordinal);
    return ci != null && row < this.src.rowCount && !this.applied.get(row)?.has(ordinal) && this.src.isTruncatedPhysical(row, ci);
  }

  private keyTruncated(row: number): boolean {
    return this.edit.keyOrdinals.some((o) => this.isTruncated(row, o));
  }

  // ------------------------------------------------------------------------------------------ editing

  /** A copy of the state that shares its cells: a cell is replaced (`put`), never changed. */
  private snapshot(): StateSnapshot {
    return {
      edits: [...this.edits].map(([r, m]) => [r, [...m]]),
      inserted: this.inserted.map((r) => ({ id: r.id, values: [...r.values] })),
      deleted: [...this.deleted],
    };
  }

  /** The staged state is the one `s` holds. */
  private isAt(s: StateSnapshot): boolean {
    if (s.edits.length !== this.edits.size || s.inserted.length !== this.inserted.length || s.deleted.length !== this.deleted.size) return false;
    const same = (list: [number, Cell][], now: Map<number, Cell> | undefined) =>
      now?.size === list.length && list.every(([o, c]) => {
        const n = now.get(o);
        return !!n && n.value === c.value && !n.isDefault === !c.isDefault;
      });
    return s.edits.every(([r, list]) => same(list, this.edits.get(r))) && s.inserted.every((r, i) => r.id === this.inserted[i].id && same(r.values, this.inserted[i].values)) && s.deleted.every((r) => this.deleted.has(r));
  }

  private restore(s: StateSnapshot) {
    this.edits = new Map(s.edits.map(([r, cells]) => [r, new Map(cells)]));
    this.inserted = s.inserted.map((r) => ({ id: r.id, values: new Map(r.values) }));
    this.deleted = new Set(s.deleted);
    this.revalidate();
  }

  /** Set while `batch` runs: the batch recorded its one undo step already. */
  private batching = false;

  /** Runs several changes (a paste that also adds rows) as one undo step with one notification. */
  batch<T>(f: () => T): T {
    if (this.batching) return f();
    const before = this.snapshot();
    const undoLen = this.undoStack.length;
    this.batching = true;
    let out: T;
    try {
      out = f();
    } catch (e) {
      // All or nothing: what was staged before the error is taken back.
      this.batching = false;
      this.restore(before);
      this.changed();
      throw e;
    }
    this.batching = false;
    // Nothing changed: no undo step, and redo survives.
    if (!this.isAt(before)) {
      while (this.undoStack.length > undoLen) this.undoChars -= snapshotChars(this.undoStack.pop()!);
      this.pushUndo(before);
      this.redoStack = [];
      this.changed();
    }
    return out;
  }

  /** Records the state before a change, for undo. */
  private record() {
    if (this.batching) return;
    this.pushUndo(this.snapshot());
    this.redoStack = [];
  }

  /** Adds an undo step; the oldest go past MAX_UNDO steps or MAX_UNDO_CHARS characters. */
  private pushUndo(s: StateSnapshot) {
    this.written = 0;
    this.undoStack.push(s);
    this.undoChars += snapshotChars(s);
    while (this.undoStack.length > 1 && (this.undoStack.length > MAX_UNDO || this.undoChars > MAX_UNDO_CHARS)) {
      this.undoChars -= snapshotChars(this.undoStack.shift()!);
    }
  }

  /** Undo steps held and their size (tests). */
  get undoDepth(): { steps: number; chars: number } {
    return { steps: this.undoStack.length, chars: this.undoChars };
  }

  /**
   * The changes that set these cells to NULL. Cells that already are NULL are left out (a second Delete, a held key): no
   * empty undo step, and redo is kept. A locked cell stays in, so the caller still says why it was not changed. A value
   * shown shortened can be NULL too: the check reads the whole one before the change is written (gridEdit readWhole).
   */
  toNull(cells: readonly { ref: RowRef; ordinal: number }[]): { ref: RowRef; ordinal: number; cell: Cell }[] {
    const out: { ref: RowRef; ordinal: number; cell: Cell }[] = [];
    for (const { ref, ordinal } of cells) {
      const now = this.cell(ref, ordinal, true);
      if (now.value != null || now.isDefault || now.unknown || this.lockReason(ref, ordinal, true) != null) out.push({ ref, ordinal, cell: { value: null } });
    }
    return out;
  }

  /** Stages one or more cell values as one undo step. Cells that cannot be edited are skipped; returns how many were staged. */
  setCells(changes: { ref: RowRef; ordinal: number; cell: Cell }[], fullValue = false): number {
    const ok = changes.filter((c) => this.lockReason(c.ref, c.ordinal, fullValue) == null);
    if (!ok.length) return 0;
    this.record();
    for (const { ref, ordinal, cell } of ok) this.put(ref, ordinal, cell);
    this.changed();
    return ok.length;
  }

  setCell(ref: RowRef, ordinal: number, cell: Cell, fullValue = false): boolean {
    return this.setCells([{ ref, ordinal, cell }], fullValue) === 1;
  }

  private put(ref: RowRef, ordinal: number, cell: Cell) {
    const col = this.column(ordinal)!;
    // A long value stays the object it came in: a fill hands one to many cells, and its check is remembered by it.
    const next: Cell = cell.isDefault ? { value: null, isDefault: true } : isLong(cell.value) ? cell : { value: cell.value };
    this.show(ordinal, next.value, next.isDefault);
    if (ref.kind === "inserted") {
      this.insertedRow(ref.index)?.values.set(ordinal, next);
    } else {
      const same = !next.isDefault && !this.isUnread(ref.row, ordinal) && this.isOriginal(ref.row, ordinal, next.value);
      let m = this.edits.get(ref.row);
      if (same) {
        m?.delete(ordinal);
        if (m && !m.size) this.edits.delete(ref.row);
      } else {
        if (!m) this.edits.set(ref.row, (m = new Map()));
        m.set(ordinal, next);
      }
    }
    this.validateCell(ref, ordinal, col, next);
  }

  private validateCell(ref: RowRef, ordinal: number, col: EditColumn, c: Cell | undefined) {
    const err = c ? this.cellError(ref, col, c) : null;
    // The key is a text of its own per cell: built only where there is an error to set or to clear.
    if (err) this.errors.set(errKey(ref, ordinal), err);
    else if (this.errors.size) this.errors.delete(errKey(ref, ordinal));
  }

  private cellError(ref: RowRef, col: EditColumn, c: Cell): string | null {
    if (c.isDefault) return ref.kind === "existing" ? "DEFAULT is only allowed on new rows" : null;
    if (c.value == null) return col.nullable ? null : `${col.column} does not allow NULL`;
    const type = col.type ?? "";
    if (!isLong(c.value)) return validateCellInput(type, c.value, this.engine);
    let checked = this.checkedLong.get(c);
    if (!checked) this.checkedLong.set(c, (checked = new Map()));
    let error = checked.get(type);
    if (error === undefined) checked.set(type, (error = validateCellInput(type, c.value, this.engine)));
    return error;
  }
  /**
   * The error of a long staged value by column type. A cell object is never changed, and the cells of a fill and the undo
   * steps share it: its text is read once, not for every cell and every undo, and forgotten with it.
   */
  private readonly checkedLong = new WeakMap<Cell, Map<string, string | null>>();

  private revalidate() {
    this.errors.clear();
    // A row marked for deletion is never sent with its edits (buildPatch skips them), so they cannot block Apply.
    for (const [row, m] of this.edits) if (!this.deleted.has(row)) for (const [o, c] of m) this.validateCell({ kind: "existing", row }, o, this.column(o)!, c);
    this.inserted.forEach((r, index) => {
      for (const [o, c] of r.values) this.validateCell({ kind: "inserted", index }, o, this.column(o)!, c);
    });
  }

  /** Appends an empty new row; returns its index among inserted rows. */
  addRow(values?: Map<number, Cell>): number {
    if (!this.canInsert) return -1;
    this.record();
    const row: InsertedRow = { id: this.nextId++, values: new Map() };
    this.inserted.push(row);
    const index = this.inserted.length - 1;
    if (values) for (const [o, c] of values) if (this.lockReason({ kind: "inserted", index }, o) == null) this.put({ kind: "inserted", index }, o, c);
    this.showUnset(row);
    this.changed();
    return index;
  }

  /** Marks existing rows for deletion (or unmarks them); removes pending inserted rows outright. */
  toggleDelete(refs: RowRef[]) {
    const existing = refs.filter((r): r is { kind: "existing"; row: number } => r.kind === "existing" && !this.appliedDeleted.has(r.row));
    const inserted = refs.filter((r): r is { kind: "inserted"; index: number } => r.kind === "inserted").map((r) => r.index);
    if (!existing.length && !inserted.length) return;
    this.record();
    const allDeleted = existing.length > 0 && existing.every((r) => this.deleted.has(r.row));
    for (const r of existing) {
      if (allDeleted) this.deleted.delete(r.row);
      else this.deleted.add(r.row);
    }
    if (inserted.length) {
      const drop = new Set(inserted);
      this.inserted = this.inserted.filter((_, i) => !drop.has(i));
    }
    this.revalidate();
    this.changed();
  }

  /** The values that the last {@link duplicateRows} left out because the grid holds only their start. */
  notCopied = 0;
  /** The last {@link duplicateRows} stopped at its limit of bytes. */
  duplicateCut = false;

  /**
   * Copies rows into new rows (one undo step) and returns their indexes among inserted rows. Server-generated and
   * locked columns are left to the server; a key column is never copied (it would collide): DEFAULT when it has one,
   * else empty so validation asks for a new value. A value the grid holds only shortened is not copied either
   * (`notCopied` counts them, for the notice). It stops before the copies take more than `maxBytes` in a request, after one row at least.
   */
  duplicateRows(refs: RowRef[], maxBytes = Infinity): number[] {
    if (!this.canInsert) return [];
    const seen = new Set<string>();
    const src = refs.filter((r) => {
      const k = r.kind === "inserted" ? `i${this.inserted[r.index]?.id}` : `e${r.row}`;
      if (seen.has(k) || (r.kind === "existing" && this.appliedDeleted.has(r.row)) || (r.kind === "inserted" && !this.inserted[r.index])) return false;
      seen.add(k);
      return true;
    }).slice(0, MAX_DUPLICATE);
    this.notCopied = 0;
    this.duplicateCut = false;
    if (!src.length) return [];
    // Read every source cell first: the copies are appended to `inserted`, which inserted-row refs index into.
    const copies: Map<number, Cell>[] = [];
    let bytes = 0;
    for (const ref of src) {
      bytes += ROW_BYTES;
      let notCopied = 0;
      const values = new Map<number, Cell>();
      for (const col of this.edit.columns) {
        const o = col.ordinal;
        if (!col.column || col.generated || col.locked) continue;
        if (col.key || this.edit.keyOrdinals.includes(o)) {
          values.set(o, col.hasDefault ? { value: null, isDefault: true } : { value: null });
          bytes += valueBytes(col.column, null);
          continue;
        }
        const copy = this.copyable(ref, o);
        if (!copy && this.isCut(ref, o)) notCopied++;
        bytes += valueBytes(col.column, copy?.value);
        values.set(o, copy ?? (col.hasDefault ? { value: null, isDefault: true } : { value: null }));
      }
      if (bytes > maxBytes && copies.length) {
        this.duplicateCut = true;
        break;
      }
      copies.push(values);
      this.notCopied += notCopied;
    }
    return this.batch(() => copies.map((values) => this.addRow(values)));
  }

  /** Reverts staged values of the given cells (or whole rows when ordinals is omitted); a new row goes back to empty. */
  revert(rows: RowRef[], ordinals?: number[]) {
    const touches = rows.some((ref) =>
      ref.kind === "inserted"
        ? (this.inserted[ref.index]?.values.size ?? 0) > 0
        : this.edits.has(ref.row) || (!ordinals && this.deleted.has(ref.row)),
    );
    if (!touches) return; // nothing to revert: keep the redo history
    this.record();
    for (const ref of rows) {
      if (ref.kind === "inserted") {
        const r = this.inserted[ref.index];
        if (!r) continue;
        if (!ordinals) r.values.clear();
        else for (const o of ordinals) r.values.delete(o);
        this.showUnset(r);
        continue;
      }
      if (!ordinals) {
        this.edits.delete(ref.row);
        this.deleted.delete(ref.row);
      } else {
        const m = this.edits.get(ref.row);
        for (const o of ordinals) m?.delete(o);
        if (m && !m.size) this.edits.delete(ref.row);
      }
    }
    this.revalidate();
    this.changed();
  }

  discardAll() {
    if (!this.hasChanges) return;
    this.record();
    this.edits.clear();
    this.inserted = [];
    this.deleted.clear();
    this.errors.clear();
    this.changed();
  }

  undo(): boolean {
    const s = this.undoStack.pop();
    if (!s) return false;
    this.undoChars -= snapshotChars(s);
    this.redoStack.push(this.snapshot());
    this.restore(s);
    this.changed();
    return true;
  }

  redo(): boolean {
    const s = this.redoStack.pop();
    if (!s) return false;
    this.pushUndo(this.snapshot());
    this.restore(s);
    this.changed();
    return true;
  }

  get canUndo() {
    return this.undoStack.length > 0;
  }

  get canRedo() {
    return this.redoStack.length > 0;
  }

  get hasChanges(): boolean {
    return this.edits.size > 0 || this.inserted.length > 0 || this.deleted.size > 0;
  }

  get counts(): StagedCounts {
    return { updates: [...this.edits.keys()].filter((r) => !this.deleted.has(r)).length, inserts: this.inserted.length, deletes: this.deleted.size };
  }

  /**
   * One entry per invalid cell (never merged: five bad numbers are five problems), and per required value a new row
   * lacks. Apply is refused while there are any.
   */
  problems(): string[] {
    const out: string[] = [];
    for (const [key, msg] of this.errors) {
      const [where] = key.split(":");
      out.push(where.startsWith("i") ? `New row ${Number(where.slice(1)) + 1}: ${msg}` : `Row ${Number(where) + 1}: ${msg}`);
    }
    this.inserted.forEach((r, i) => {
      for (const c of this.edit.columns) if (this.missing(r, c) && !this.errors.has(errKey({ kind: "inserted", index: i }, c.ordinal))) out.push(`New row ${i + 1}: ${c.column} needs a value`);
    });
    return out;
  }

  // ------------------------------------------------------------------------------------------ tokens

  /** Some edited or deleted row has no token yet ({@link rowsNeedingTokens} lists them with their values: costly). */
  get needsTokens(): boolean {
    const open = (row: number) => !this.tokens.has(row) && !this.conflicted.has(row);
    for (const row of this.edits.keys()) if (open(row)) return true;
    for (const row of this.deleted) if (open(row)) return true;
    return false;
  }

  /** Edited or deleted rows without a token yet, with the displayed values the server must still have. */
  rowsNeedingTokens(): { row: number; expect: Record<string, GridValue> }[] {
    const out: { row: number; expect: Record<string, GridValue> }[] = [];
    const rows = new Set([...this.edits.keys(), ...this.deleted]);
    for (const row of rows) {
      if (this.tokens.has(row) || this.conflicted.has(row)) continue;
      // A value the grid never read cannot be expected: the token read now covers the row from here on.
      out.push({ row, expect: Object.fromEntries(this.compared(row).filter((o) => !this.isUnread(row, o)).map((o) => [this.column(o)!.column!, this.checked(row, o)])) });
    }
    return out;
  }

  /**
   * The whole values of cells the grid holds only shortened, by row and ordinal, for the lost-update check: the shortened
   * text is another value than the row's, so with it a row nobody touched reads as changed on the server.
   */
  private whole = new Map<string, { value: string; bytes: number }>();

  /** The comparable columns whose original values go with this row: the changed ones, or all of a row to delete that the grid has read. */
  private compared(row: number): number[] {
    const ordinals = this.deleted.has(row) ? this.edit.columns.map((c) => c.ordinal).filter((o) => !this.isUnread(row, o)) : [...(this.edits.get(row)?.keys() ?? [])];
    return ordinals.filter((o) => {
      const c = this.column(o);
      return !!c?.column && c.comparable;
    });
  }

  /** Shortened cells whose whole value the check needs and does not have (gridEdit reads them); whole values no longer needed go. */
  wholeToRead(): { row: number; ordinal: number }[] {
    const out: { row: number; ordinal: number }[] = [];
    const needed = new Set<string>();
    this.eachChecked((row, ordinal) => {
      if (!this.isTruncated(row, ordinal)) return;
      const k = `${row}:${ordinal}`;
      needed.add(k);
      if (!this.whole.has(k)) out.push({ row, ordinal });
    });
    for (const k of this.whole.keys()) if (!needed.has(k)) this.whole.delete(k);
    return out;
  }

  /** The cells whose original value the next check sends: comparable, and in no row that a token already covers. */
  private eachChecked(visit: (row: number, ordinal: number) => void) {
    // A row's token says that it is unchanged; without one (no token kind) every patch compares the values again.
    const open = (row: number) => !this.conflicted.has(row) && !(this.edit.tokenKind && this.tokens.has(row));
    const comparable = new Set(this.edit.columns.filter((c) => c.column && c.comparable).map((c) => c.ordinal));
    for (const [row, cells] of this.edits) if (!this.deleted.has(row) && open(row)) for (const o of cells.keys()) if (comparable.has(o)) visit(row, o);
    for (const row of this.deleted) if (open(row)) for (const o of comparable) visit(row, o);
  }

  /** The bytes the next check sends beyond what the grid shows: the whole values held now, and binary cells as hex. */
  get wholeBytes(): number {
    let n = 0;
    for (const v of this.whole.values()) n += v.bytes;
    const binary = new Map<number, number>();
    if (this.src.binaryLengthPhysical)
      for (const c of this.edit.columns) {
        const ci = this.colIndex.get(c.ordinal);
        if (c.comparable && ci != null && this.src.columns[ci].kind === "binary") binary.set(c.ordinal, ci);
      }
    if (binary.size)
      this.eachChecked((row, ordinal) => {
        const ci = binary.get(ordinal);
        if (ci == null || row >= this.src.rowCount || this.applied.get(row)?.has(ordinal) || this.isTruncated(row, ordinal)) return;
        n += 2 + 2 * this.src.binaryLengthPhysical!(row, ci);
      });
    return n;
  }

  /** Keeps a cell's whole value for the check; returns its bytes. */
  setWhole(row: number, ordinal: number, value: string): number {
    const bytes = jsonBytes(value);
    this.whole.set(`${row}:${ordinal}`, { value, bytes });
    return bytes;
  }

  /** What the lost-update check compares the server's value with: the whole one of a value that the source has only the start of. */
  private checked(row: number, ordinal: number): GridValue {
    const ci = this.colIndex.get(ordinal);
    const shown = ci != null && row < this.src.rowCount && !this.applied.get(row)?.has(ordinal);
    const whole = shown ? this.whole.get(`${row}:${ordinal}`)?.value : undefined;
    return gridValue({ value: whole ?? this.original(row, ordinal) });
  }

  keyOf(row: number): GridValue[] {
    return this.edit.keyOrdinals.map((o) => gridValue({ value: this.original(row, o) }));
  }

  /** Stores tokens read by data.rowTokens; a null token means the row changed on the server since the query. */
  setTokens(rows: number[], tokens: (string | null)[]) {
    rows.forEach((row, i) => {
      const t = tokens[i];
      if (t == null) this.conflicted.set(row, CHANGED_ON_SERVER);
      else this.tokens.set(row, t);
    });
    this.changed();
  }

  // ------------------------------------------------------------------------------------------ patch

  buildPatch(sessionId: string, executionId: string, resultIndex: number, force = false): GridPatchParams {
    const name = (o: number) => this.column(o)!.column!;
    // What the check can compare: a changed image in a column that it cannot is never sent back to the server. Beside a
    // SQL Server rowversion too: a table can lose that column after the query, and then they are the only check (a value
    // whose whole text is no longer held goes as the grid shows it, and then counts as changed). PostgreSQL's and
    // CockroachDB's tokens belong to every row.
    const kind = this.edit.tokenKind;
    const originals = (row: number) => (force || (kind && kind !== "rowversion") ? {} : Object.fromEntries(this.compared(row).map((o) => [name(o), this.checked(row, o)])));
    const updates = [...this.edits]
      .filter(([row, m]) => !this.deleted.has(row) && m.size)
      .map(([row, m]) => ({
        rowIndex: row,
        key: this.keyOf(row),
        token: this.edit.tokenKind ? this.tokens.get(row) ?? null : null,
        changes: Object.fromEntries([...m].map(([o, c]) => [name(o), gridValue(c)])),
        original: originals(row),
      }));
    const inserts = this.inserted.map((r, i) => ({
      tempIndex: i,
      values: Object.fromEntries([...r.values].filter(([o]) => this.column(o)?.column && !this.column(o)!.generated).map(([o, c]) => [name(o), gridValue(c)])),
    }));
    const deletes = [...this.deleted].map((row) => ({
      rowIndex: row,
      key: this.keyOf(row),
      token: this.edit.tokenKind ? this.tokens.get(row) ?? null : null,
      original: originals(row),
    }));
    const patch: GridPatchParams = { sessionId, executionId, resultIndex, updates, inserts, deletes, confirmedProd: false, confirmedDestructive: false, forceOverwriteConflicts: force };
    this.sent.set(patch, this.carried());
    return patch;
  }

  /** What a patch built now carries (copies: later edits never change it). */
  private carried(): Sent {
    return {
      updates: new Map([...this.edits].filter(([row, m]) => !this.deleted.has(row) && m.size).map(([row, m]) => [row, new Map([...m].map(([o, c]) => [o, { ...c }]))])),
      inserts: this.inserted.map((r) => ({ id: r.id, values: new Map([...r.values].map(([o, c]) => [o, { ...c }])) })),
      deletes: [...this.deleted],
    };
  }

  /**
   * After a successful apply: what the patch carried becomes the rows' values — written cells the rows' values, deleted
   * rows stay deleted, new rows become existing rows. W2: only what it carried; what was staged while it was in flight
   * stays staged (a newer value of a written cell, now edited over the written one; a new row never sent; another
   * edit or deletion), and a sent new row edited meanwhile keeps those edits as edits of the row it became.
   */
  commit(patch: GridPatchParams, result: GridApplyResult) {
    const sent = this.sent.get(patch) ?? this.carried();
    this.sent.delete(patch);
    this.written = result.appliedUpdates + result.appliedInserts + result.appliedDeletes;
    for (const [row, cells] of sent.updates) {
      let ov = this.applied.get(row);
      if (!ov) this.applied.set(row, (ov = new Map()));
      const staged = this.edits.get(row);
      for (const [o, c] of cells) {
        ov.set(o, c.value);
        const now = staged?.get(o);
        if (now && !now.isDefault && !c.isDefault && now.value === c.value) staged!.delete(o); // written: no longer staged
      }
      if (staged && !staged.size) this.edits.delete(row);
      this.tokens.delete(row); // the row has a new version now
    }
    for (const row of sent.deletes) {
      this.appliedDeleted.add(row);
      this.tokens.delete(row);
      this.deleted.delete(row);
      this.edits.delete(row); // the row is gone: an edit made meanwhile has nothing to change
    }
    sent.inserts.forEach((r, i) => {
      const values = new Map<number, string | null>();
      const unknown = new Set<number>();
      for (const c of this.edit.columns) {
        const v = r.values.get(c.ordinal);
        if (v && !v.isDefault) values.set(c.ordinal, v.value);
        else unknown.add(c.ordinal);
      }
      const keys = result.insertedKeys?.[String(i)];
      this.edit.keyOrdinals.forEach((o, k) => {
        const kv = keys?.[k];
        if (kv) {
          values.set(o, kv.isNull ? null : kv.text ?? null);
          unknown.delete(o);
        }
      });
      for (const [o, v] of values) this.show(o, v); // the server's own key among them
      this.committed.push({ values, unknown });
      const at = this.inserted.findIndex((x) => x.id === r.id);
      if (at < 0) return; // removed from the grid meanwhile: it was written all the same, and shows as an existing row
      const [now] = this.inserted.splice(at, 1);
      const row = this.src.rowCount + this.committed.length - 1;
      for (const [o, c] of now.values) {
        const before = r.values.get(o);
        const same = !!before && !!before.isDefault === !!c.isDefault && before.value === c.value;
        if (!same && !c.isDefault && this.lockReason({ kind: "existing", row }, o, true) == null) this.put({ kind: "existing", row }, o, c);
      }
    });
    this.revalidate();
    this.whole.clear();
    this.undoStack = [];
    this.undoChars = 0;
    this.redoStack = [];
    this.changed();
  }

  /** After a conflict: rows the server changed are marked so they cannot be edited again until re-read. */
  markConflicts(rows: number[], message = CHANGED_ON_SERVER) {
    for (const r of rows) {
      this.conflicted.set(r, message);
      this.tokens.delete(r);
    }
    this.changed();
  }

  /** Drops the staged changes of rows (after the user discarded the conflicting ones). */
  dropRows(rows: number[]) {
    if (!rows.some((r) => this.edits.has(r) || this.deleted.has(r))) return;
    this.record();
    for (const r of rows) {
      this.edits.delete(r);
      this.deleted.delete(r);
    }
    this.revalidate();
    this.changed();
  }
}

export function gridValue(c: Cell): GridValue {
  if (c.isDefault) return { isNull: false, useDefault: true, text: null };
  return c.value == null ? { isNull: true, useDefault: false, text: null } : { isNull: false, useDefault: false, text: c.value };
}

function errKey(ref: RowRef, ordinal: number) {
  return ref.kind === "inserted" ? `i${ref.index}:${ordinal}` : `${ref.row}:${ordinal}`;
}

/** Staging per (execution, result set), created when the user first edits. */
export const stagings = new Map<string, GridStaging>();

export const stagingKey = (executionId: string, resultIndex: number) => `${executionId}:${resultIndex}`;

/** Staged changes anywhere in these executions (tab close / re-run prompt). */
export function pendingIn(executionIds: readonly string[]): GridStaging[] {
  const ids = new Set(executionIds);
  return [...stagings.entries()].filter(([k, s]) => ids.has(k.slice(0, k.lastIndexOf(":"))) && s.hasChanges).map(([, s]) => s);
}

export function dropStagings(executionId: string) {
  for (const k of [...stagings.keys()]) if (k.startsWith(`${executionId}:`)) stagings.delete(k);
}
