// Result data held as Arrow batches (§7 Grid wiring): no row objects are materialized. Sorting and filtering
// build an index array over the batches. Instances live outside React state; components subscribe to `version`.
import { Precision, Type, type Data, type DataType, type RecordBatch, type Schema, type Vector } from "apache-arrow";
import { hexLiteral } from "./viewers/detect";

export type CellKind = "number" | "text" | "bool" | "temporal" | "binary";

/**
 * Storage class of one cell of a dynamically typed column (Phase D0f, SQLite): the value of the column's hidden
 * `<col>__class` sibling. The cell's text is lossless: integers in decimal, reals in round-trip form, blobs in hex.
 */
export const StorageClass = { Null: 0, Integer: 1, Real: 2, Text: 3, Blob: 4 } as const;
export type StorageClass = (typeof StorageClass)[keyof typeof StorageClass];

/** Bit of a storage class in the masks `classesSeen` returns. */
export const classBit = (cls: StorageClass) => 1 << cls;

export interface ColumnModel {
  name: string;
  typeName: string;
  /** Child index in each batch. */
  field: number;
  kind: CellKind;
  arrowTypeId: Type;
  /** Child index of the <col>__truncated flag, if any. */
  flagField?: number;
  /** Child index of the <col>__offset (datetimeoffset minutes), if any. */
  offsetField?: number;
  /** Child index of the <col>__class storage-class sibling (UInt8) of a dynamically typed column; `field` holds its text. */
  classField?: number;
  /** Server ordinal (for query.cell). */
  ordinal: number;
  /** null when neither the driver nor the source table says. */
  nullable: boolean | null;
  /** Table column this column reads ("schema.table.column"), when the sidecar could tell exactly. */
  source: string | null;
  pk: boolean;
  /** "schema.table.column" referenced through a foreign key. */
  fk: string | null;
  scale: number;
  tz: string | null;
  /** A Float column of single precision (Float32): shown as the shortest decimal that reads back as the same float (L12). */
  single?: boolean;
}

const NULL = null;

function decimalToString(words: Uint32Array, scale: number): string {
  let v = 0n;
  for (let k = words.length - 1; k >= 0; k--) v = (v << 32n) | BigInt(words[k]);
  const bits = BigInt(words.length * 32);
  if (words[words.length - 1] & 0x80000000) v -= 1n << bits;
  const neg = v < 0n;
  let s = (neg ? -v : v).toString();
  if (scale > 0) {
    s = s.padStart(scale + 1, "0");
    s = `${s.slice(0, -scale)}.${s.slice(-scale)}`;
  }
  return neg ? `-${s}` : s;
}

/** Decimal digits of a non-negative integer below 1e21 (1 for 0). */
function digits(v: number): number {
  let n = 1;
  for (let p = 10; p <= v; p *= 10) n++;
  return n;
}

/** Orders two decimals of one column (two's complement words, least significant first) without building a BigInt. */
function compareDecimal(words: Uint32Array, a: number, b: number, stride: number): number {
  const top = stride - 1;
  const x = words[a * stride + top] | 0, y = words[b * stride + top] | 0; // the sign word, signed
  if (x !== y) return x < y ? -1 : 1;
  for (let k = top - 1; k >= 0; k--) {
    const p = words[a * stride + k], q = words[b * stride + k];
    if (p !== q) return p < q ? -1 : 1;
  }
  return 0;
}

/** A Decimal128's unscaled value: exact, and within one column (one scale) it orders like the decimals (M11). */
function decimalToBigInt(words: Uint32Array): bigint {
  let v = 0n;
  for (let k = words.length - 1; k >= 0; k--) v = (v << 32n) | BigInt(words[k]);
  if (words[words.length - 1] & 0x80000000) v -= 1n << BigInt(words.length * 32);
  return v;
}

// M11: a sort key for a number sent as exact text (q:numeric): a string that compares (code unit order) like the numbers,
// with no float conversion, so 9 < 10, -0.5 < -0.05 and 40-digit values keep their order. Layout: a class letter
// ("0" -Infinity, "1" negative, "2" zero, "3" positive, "4" NaN, as PostgreSQL orders them; "5" text that is not a number),
// then for nonzero values the decimal exponent as 7 digits and the significant digits; a negative value stores both
// complemented (9 - digit) and ends in ":" (above every digit), so a longer magnitude sorts first.
const EXP_BIAS = 5_000_000;
const NUMERIC_TEXT = /^([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/;

function complement(digits: string): string {
  let out = "";
  for (let i = 0; i < digits.length; i++) out += String.fromCharCode(105 - digits.charCodeAt(i)); // "0"↔"9" ("0" is 48)
  return out;
}

export function numericTextKey(text: string): string {
  const t = text.trim();
  const lower = t.toLowerCase();
  if (lower === "nan") return "4";
  if (lower === "infinity" || lower === "+infinity" || lower === "inf") return "3~";
  if (lower === "-infinity" || lower === "-inf") return "0";
  const m = NUMERIC_TEXT.exec(t);
  if (!m || (m[2] === "" && (m[3] ?? "") === "")) return `5${text}`;
  const intPart = m[2];
  const frac = m[3] ?? "";
  const all = intPart + frac;
  const first = all.search(/[1-9]/);
  if (first < 0) return "2";
  // Significant digits without the trailing zeros, and the exponent of the first one (123.4 → "1234", 3; 0.05 → "5", -1).
  const digits = all.slice(first).replace(/0+$/, "");
  const exp = intPart.length - first + (m[4] ? Number(m[4]) : 0);
  const e = String(Math.min(Math.max(exp + EXP_BIAS, 0), 9_999_999)).padStart(7, "0");
  if (m[1] !== "-") return `3${e}${digits}`;
  return `1${complement(e)}${complement(digits)}:`;
}

const pad = (n: number, w = 2) => String(n).padStart(w, "0");

/**
 * An ISO 8601 year: four digits, with a sign before year 0 (astronomical numbering, 0 = 1 BC, which is how the sidecar
 * sends Oracle's BC dates). Without it year -45 printed as "0-45".
 */
export const isoYear = (y: number) => (y < 0 ? `-${String(-y).padStart(4, "0")}` : String(y).padStart(4, "0"));

function formatMicros(us: bigint, offsetMinutes: number | null, tz: string | null): string {
  const shifted = offsetMinutes != null ? us + BigInt(offsetMinutes) * 60_000_000n : us;
  let ms = Number(shifted / 1000n);
  let micro = Number(shifted % 1000n);
  if (micro < 0) {
    micro += 1000;
    ms -= 1;
  }
  const d = new Date(ms);
  const base = `${isoYear(d.getUTCFullYear())}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())} ${pad(d.getUTCHours())}:${pad(d.getUTCMinutes())}:${pad(d.getUTCSeconds())}`;
  let frac = `${pad(d.getUTCMilliseconds(), 3)}${micro ? pad(micro, 3) : ""}`;
  frac = frac.replace(/0+$/, "");
  const fraction = frac ? `.${frac}` : "";
  if (offsetMinutes != null) {
    const sign = offsetMinutes < 0 ? "-" : "+";
    const a = Math.abs(offsetMinutes);
    return `${base}${fraction} ${sign}${pad(Math.floor(a / 60))}:${pad(a % 60)}`;
  }
  return tz ? `${base}${fraction} +00:00` : `${base}${fraction}`;
}

/**
 * A time of day, or a MySQL / MariaDB TIME duration (L11): the sign goes in front once, hours may pass 24 (up to 838), and
 * the fraction keeps its microseconds — -02:30:00, 838:59:59.999999.
 */
function formatTimeMicros(us: bigint): string {
  const neg = us < 0n;
  const abs = neg ? -us : us;
  const s = Number(abs / 1_000_000n);
  const frac = Number(abs % 1_000_000n);
  const base = `${neg ? "-" : ""}${pad(Math.floor(s / 3600))}:${pad(Math.floor((s % 3600) / 60))}:${pad(s % 60)}`;
  return frac ? `${base}.${String(frac).padStart(6, "0").replace(/0+$/, "")}` : base;
}

/**
 * The shortest decimal that reads back as the same Float32 (L12): a REAL holding 0.1 shows 0.1, not the double
 * 0.10000000149011612 it widens to. At most 9 significant digits always round-trip.
 *
 * W9: the search costs up to 9 `toPrecision` calls. Measured (Node 24.22 on the Ryzen 7 4700U dev laptop, 1 M values
 * each): 1,174 ns per call for random float32 bit patterns, 877 ns for uniform values in [0, 1000), 560 ns for 2-decimal
 * prices — about 1 ms for 1,000 visible REAL cells each time the grid draws them all (a scroll or hover frame). So answers
 * are kept in a direct-mapped cache of F32_CACHE slots (two Float64Arrays, 256 KB): a redraw of 1,000 visible cells
 * whose window moves by 20 new cells per frame costs 98 ns per call (12× less), and a value never seen costs the same
 * as before (1,184 vs 1,179 ns). The output is the uncached function's, value for value.
 */
export function shortestFloat32(v: number): number {
  if (!Number.isFinite(v) || v === 0) return v;
  f32[0] = v;
  const bits = f32Bits[0];
  const slot = (Math.imul(bits ^ (bits >>> 15), 0x2c1b3c6d) >>> 18) & (F32_CACHE - 1);
  if (f32Keys[slot] === v) return f32Values[slot];
  const s = shortestFloat32Uncached(v);
  f32Keys[slot] = v;
  f32Values[slot] = s;
  return s;
}

/** Slots of shortestFloat32's cache (a power of two; the hash keeps 14 bits). */
const F32_CACHE = 1 << 14;
/** NaN never equals itself, so an empty slot always misses. */
const f32Keys = new Float64Array(F32_CACHE).fill(Number.NaN);
const f32Values = new Float64Array(F32_CACHE);
const f32 = new Float32Array(1);
const f32Bits = new Uint32Array(f32.buffer);

/** The search itself (exported for the test that keeps the cached answers equal to it). */
export function shortestFloat32Uncached(v: number): number {
  if (!Number.isFinite(v) || v === 0) return v;
  for (let p = 1; p < 9; p++) {
    const s = Number(v.toPrecision(p));
    if (Math.fround(s) === v) return s;
  }
  return Number(v.toPrecision(9));
}

/** The bytes of a binary value that the grid draws. */
const SHOWN_BYTES = 64;

/** The first `max` bytes as a hex literal; "…" says that there are more. */
function hexStart(bytes: Uint8Array, max: number): string {
  return bytes.length > max ? `${hexLiteral(bytes.subarray(0, max))}…` : hexLiteral(bytes);
}

function kindOf(t: DataType): CellKind {
  switch (t.typeId) {
    case Type.Int:
    case Type.Float:
    case Type.Decimal:
      return "number";
    case Type.Bool:
      return "bool";
    case Type.Timestamp:
    case Type.Date:
    case Type.Time:
      return "temporal";
    case Type.Binary:
    case Type.LargeBinary:
      return "binary";
    default:
      return "text";
  }
}

function rawBigInt(vec: Vector, i: number): bigint {
  const data = vec.data[0];
  return (data.values as BigInt64Array)[data.offset + i];
}

export function buildColumns(schema: Schema): ColumnModel[] {
  const fields = schema.fields;
  const byName = new Map(fields.map((f, i) => [f.name, i]));
  // The sidecar names the class sibling "<col>__class" but makes the name unique on a clash; "q:of" always names its column.
  const classOf = new Map<string, number>();
  fields.forEach((f, i) => {
    const of = f.metadata.get("q:of");
    if (f.metadata.get("q:hidden") === "class" && of != null) classOf.set(of, i);
  });
  const cols: ColumnModel[] = [];
  fields.forEach((f, i) => {
    if (f.metadata.get("q:hidden")) return;
    const t = f.type as DataType & { scale?: number; timezone?: string | null; precision?: Precision };
    const dynamic = f.metadata.get("q:dynamic") === "1";
    // M11: a number the sidecar sent as exact text (beyond Decimal128 / Int64) is still a number.
    const numericText = f.metadata.get("q:numeric") === "1" && !dynamic;
    cols.push({
      name: f.name,
      typeName: f.metadata.get("q:typeName") ?? String(f.type),
      field: i,
      kind: numericText ? "number" : kindOf(f.type),
      arrowTypeId: f.type.typeId,
      flagField: byName.get(`${f.name}__truncated`),
      offsetField: byName.get(`${f.name}__offset`),
      classField: dynamic ? classOf.get(f.name) ?? byName.get(`${f.name}__class`) : undefined,
      ordinal: Number(f.metadata.get("q:ordinal") ?? cols.length),
      nullable: f.metadata.has("q:nullable") ? f.metadata.get("q:nullable") === "1" : null,
      source: f.metadata.get("q:source") ?? null,
      pk: f.metadata.get("q:pk") === "1",
      fk: f.metadata.get("q:fk") ?? null,
      scale: t.scale ?? 0,
      tz: t.timezone ?? null,
      ...(f.type.typeId === Type.Float && t.precision === Precision.SINGLE ? { single: true } : {}),
    });
  });
  return cols;
}

/**
 * Bytes a batch keeps alive: the sizes of the distinct ArrayBuffers under its columns (a decoded frame's columns are
 * views into the frame's one buffer). `seen` skips buffers counted before, by this batch or an earlier one of the set.
 */
export function batchBytes(batch: RecordBatch, seen: WeakSet<ArrayBufferLike> = new WeakSet()): number {
  let bytes = 0;
  const add = (a: ArrayBufferView | undefined) => {
    const buf = a?.buffer;
    if (!buf || seen.has(buf)) return;
    seen.add(buf);
    bytes += buf.byteLength;
  };
  const walk = (d: Data) => {
    add(d.values as ArrayBufferView | undefined);
    add(d.valueOffsets as ArrayBufferView | undefined);
    add(d.nullBitmap);
    add(d.typeIds as ArrayBufferView | undefined);
    for (const c of d.children) walk(c);
    for (const dd of d.dictionary?.data ?? []) walk(dd);
  };
  walk(batch.data);
  return bytes;
}

/** One result set: Arrow batches + an optional view (sorted/filtered row indices). */
export class ArrowResultSet {
  schema: Schema | null = null;
  columns: ColumnModel[] = [];
  batches: RecordBatch[] = [];
  /** Physical row index where each batch starts. */
  starts: number[] = [];
  rowCount = 0;
  truncated = false;
  complete = false;
  interrupted = false;
  version = 0;
  sort: { col: number; dir: "asc" | "desc" } | null = null;
  filter = "";
  /** Columns the filter searches (indices into `columns`); null = every column. */
  filterColumns: number[] | null = null;
  /** Bumped whenever view rows are re-ordered or re-filtered: a grid selection made before refers to other rows. */
  viewVersion = 0;
  /** Bytes the set's batches keep alive (`batchBytes`), for the result memory budget across tabs. */
  bytes = 0;
  private buffers = new WeakSet<ArrayBufferLike>();
  private view: Uint32Array | null = null;
  private lastBatch = 0;
  private vectors: Vector[][] = [];
  private classScan = new Map<number, { batches: number; mask: number }>();
  private listeners = new Set<() => void>();

  constructor(readonly index: number) {}

  subscribe = (cb: () => void) => {
    this.listeners.add(cb);
    return () => this.listeners.delete(cb);
  };

  getVersion = () => this.version;

  private changed() {
    this.version++;
    this.listeners.forEach((l) => l());
  }

  setSchema(schema: Schema) {
    if (this.schema) return;
    this.schema = schema;
    this.columns = buildColumns(schema);
    this.changed();
  }

  append(batch: RecordBatch) {
    if (!this.schema) this.setSchema(batch.schema);
    this.starts.push(this.rowCount);
    this.batches.push(batch);
    this.bytes += batchBytes(batch, this.buffers);
    this.vectors.push(batch.schema.fields.map((_, i) => batch.getChildAt(i)!));
    this.rowCount += batch.numRows;
    if (this.view && !this.filter && this.sort == null) this.view = null;
    this.changed();
  }

  finish(truncated: boolean) {
    this.truncated = truncated;
    this.complete = true;
    if (this.sort || this.filter) this.rebuildView();
    this.changed();
  }

  get visibleRows(): number {
    return this.view ? this.view.length : this.rowCount;
  }

  physicalRow(viewRow: number): number {
    return this.view ? this.view[viewRow] : viewRow;
  }

  private locate(row: number): [number, number] {
    const starts = this.starts;
    let b = this.lastBatch;
    if (!(b < starts.length && starts[b] <= row && (b + 1 >= starts.length || starts[b + 1] > row))) {
      let lo = 0;
      let hi = starts.length - 1;
      while (lo < hi) {
        const mid = (lo + hi + 1) >> 1;
        if (starts[mid] <= row) lo = mid;
        else hi = mid - 1;
      }
      b = lo;
      this.lastBatch = b;
    }
    return [b, row - starts[b]];
  }

  /** A cell's whole value as text; null = SQL NULL. A value that the sidecar cut ({@link isTruncated}) is all of it that is here. */
  text(viewRow: number, colIndex: number): string | null {
    return this.textPhysical(this.physicalRow(viewRow), colIndex);
  }

  textPhysical(row: number, colIndex: number): string | null {
    const col = this.columns[colIndex];
    const [b, i] = this.locate(row);
    const vec = this.vectors[b][col.field];
    if (!vec.isValid(i)) return NULL;
    return formatValue(col, vec, i, this.vectors[b]);
  }

  /**
   * A cell as the grid draws it: {@link text}, but of a binary value only the first 64 bytes, with "…". For drawing, column
   * widths, the quick filter and previews; never for a value that is copied, exported, compared or edited. (The whole
   * text of one 64 KB value takes 1.2 ms, so a drawn frame cannot build it for each cell.)
   */
  shownText(viewRow: number, colIndex: number): string | null {
    return this.shownPhysical(this.physicalRow(viewRow), colIndex);
  }

  shownPhysical(row: number, colIndex: number): string | null {
    const col = this.columns[colIndex];
    if (col.kind !== "binary") return this.textPhysical(row, colIndex);
    const [b, i] = this.locate(row);
    const bytes = this.vectors[b][col.field].get(i) as Uint8Array | null;
    return bytes && hexStart(bytes, SHOWN_BYTES);
  }

  /** The two cells hold the same value (the same view row and column of two result sets). Bytes are compared as they are. */
  sameCell(viewRow: number, colIndex: number, other: ArrowResultSet): boolean {
    const mine = this.columns[colIndex], theirs = other.columns[colIndex];
    if (mine.kind !== "binary" || theirs.kind !== "binary") return this.text(viewRow, colIndex) === other.text(viewRow, colIndex);
    const a = this.raw(viewRow, mine.field) as Uint8Array | null, b = other.raw(viewRow, theirs.field) as Uint8Array | null;
    if (!a || !b) return a === b;
    if (a.length !== b.length || this.isTruncated(viewRow, colIndex) !== other.isTruncated(viewRow, colIndex)) return false;
    for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
    return true;
  }

  /** A small preview can decode an Arrow UTF-8 prefix without materializing the whole cell. */
  previewText(row: number, colIndex: number, maxChars: number): string | null {
    const col = this.columns[colIndex];
    const [b, i] = this.locate(row);
    const vec = this.vectors[b][col.field];
    if (!vec.isValid(i)) return null;
    if (col.arrowTypeId === Type.Utf8 || col.arrowTypeId === Type.LargeUtf8) {
      const data = vec.data[0];
      const start = Number(data.valueOffsets[i]);
      const end = Number(data.valueOffsets[i + 1]);
      const bytes = data.values as Uint8Array;
      const stop = Math.min(end, start + 3 * maxChars);
      const text = new TextDecoder().decode(bytes.subarray(start, stop), { stream: stop < end });
      return text.slice(0, maxChars);
    }
    return this.shownPhysical(row, colIndex)!.slice(0, maxChars);
  }

  /** The raw Arrow value of any field (hidden ones included) at a view row; null for SQL NULL. */
  raw(viewRow: number, field: number): unknown {
    const [b, i] = this.locate(this.physicalRow(viewRow));
    const vec = this.vectors[b][field];
    return vec && vec.isValid(i) ? vec.get(i) : null;
  }

  isTruncated(viewRow: number, colIndex: number): boolean {
    return this.isTruncatedPhysical(this.physicalRow(viewRow), colIndex);
  }

  /** Storage class of a cell of a dynamically typed column (Phase D0f); null for every other column. */
  storageClass(viewRow: number, colIndex: number): StorageClass | null {
    return this.storageClassPhysical(this.physicalRow(viewRow), colIndex);
  }

  storageClassPhysical(row: number, colIndex: number): StorageClass | null {
    const col = this.columns[colIndex];
    if (col?.classField == null) return null;
    const [b, i] = this.locate(row);
    return storageClassAt(col, this.vectors[b], i);
  }

  /**
   * The storage classes found so far in a dynamically typed column, as a mask of `classBit`s (0 for other columns).
   * Each batch is scanned once; later calls only read the batches that arrived since.
   */
  classesSeen(colIndex: number): number {
    const col = this.columns[colIndex];
    if (col?.classField == null) return 0;
    let seen = this.classScan.get(colIndex);
    if (!seen) this.classScan.set(colIndex, (seen = { batches: 0, mask: 0 }));
    for (; seen.batches < this.vectors.length; seen.batches++) {
      for (const data of this.vectors[seen.batches][col.classField].data) {
        const values = data.values as Uint8Array;
        for (let i = 0; i < data.length; i++) seen.mask |= classBit(classOrText(values[data.offset + i]));
      }
    }
    return seen.mask;
  }

  /** NULLs of column `colIndex` in batch `b`: the Arrow null count, no row is read (a text column's first NULL). */
  nullCount(colIndex: number, b: number): number {
    const col = this.columns[colIndex];
    const vec = col ? this.vectors[b]?.[col.field] : undefined;
    return vec ? vec.nullCount : 0;
  }

  /**
   * Whether `numberWidth` builds a string per row for this column (a float, or a number type without a fast path):
   * the grid reads those in time-bounded slices instead of all at once. Integers, decimals and number text are cheap.
   */
  slowNumberScan(colIndex: number): boolean {
    const col = this.columns[colIndex];
    if (!col || col.kind !== "number" || col.classField != null) return false;
    return !(col.arrowTypeId === Type.Int || col.arrowTypeId === Type.Decimal || col.arrowTypeId === Type.Utf8);
  }

  /**
   * The widest number of column `colIndex` in batch `b`, in characters, read over every row (the grid sizes number
   * columns so no number is ever cut, §12). Integers and decimals compare values and format only the two extremes (a
   * number's text is longest at its largest or its most negative value); a number sent as text (M11) and a dynamically
   * typed column's integer and real cells are ASCII, so their length is the byte length; a float is formatted per row.
   * `numbers` counts number cells (integer / real cells of a dynamically typed column), `others` its non-NULL cells of
   * another class, `nulls` the NULLs (not in `chars`: the caller sizes NULL itself). `from` / `to` read part of the
   * batch (a slice of a chunked scan).
   */
  numberWidth(colIndex: number, b: number, from = 0, to?: number): { chars: number; numbers: number; others: number; nulls: number } {
    const col = this.columns[colIndex];
    const row = this.vectors[b];
    const vec = row?.[col?.field];
    const out = { chars: 0, numbers: 0, others: 0, nulls: 0 };
    if (!vec) return out;
    const n = Math.min(to ?? vec.length, vec.length);
    const data = vec.data[0];
    const plain = vec.data.length === 1 && data.nullCount === 0;
    const valid = (i: number) => plain || vec.isValid(i);
    const utf8 = col.arrowTypeId === Type.Utf8 && vec.data.length === 1;
    if (col.classField != null) {
      for (let i = from; i < n; i++) {
        const cls = storageClassAt(col, row, i);
        if (cls === StorageClass.Null) out.nulls++;
        else if (cls === StorageClass.Integer || cls === StorageClass.Real) {
          out.numbers++;
          const len = utf8 ? Number(data.valueOffsets[i + 1]) - Number(data.valueOffsets[i]) : formatValue(col, vec, i, row).length;
          if (len > out.chars) out.chars = len;
        } else out.others++;
      }
      return out;
    }
    if (col.kind !== "number") return out;
    if (utf8) {
      const offsets = data.valueOffsets;
      for (let i = from; i < n; i++) {
        if (!valid(i)) {
          out.nulls++;
          continue;
        }
        out.numbers++;
        const len = Number(offsets[i + 1]) - Number(offsets[i]);
        if (len > out.chars) out.chars = len;
      }
      return out;
    }
    if (vec.data.length === 1 && (col.arrowTypeId === Type.Int || col.arrowTypeId === Type.Decimal)) {
      const decimal = col.arrowTypeId === Type.Decimal;
      const values = data.values as ArrayLike<number | bigint>;
      const stride = decimal ? (data.values as Uint32Array).length / Math.max(1, data.length) : 1;
      let lo = -1, hi = -1;
      for (let i = from; i < n; i++) {
        if (!valid(i)) {
          out.nulls++;
          continue;
        }
        out.numbers++;
        if (lo < 0) lo = hi = i;
        else if (decimal) {
          if (compareDecimal(values as Uint32Array, i, lo, stride) < 0) lo = i;
          else if (compareDecimal(values as Uint32Array, i, hi, stride) > 0) hi = i;
        } else {
          const v = values[i];
          if (v < values[lo]) lo = i;
          else if (v > values[hi]) hi = i;
        }
      }
      if (lo >= 0) out.chars = Math.max(formatValue(col, vec, lo, row).length, formatValue(col, vec, hi, row).length);
      return out;
    }
    const floats = data.values;
    if (vec.data.length === 1 && col.arrowTypeId === Type.Float && (floats instanceof Float64Array || floats instanceof Float32Array)) {
      // formatValue's text, by length: an integral float below 1e21 prints its digits (counted, no string); any other
      // float prints as String(v) (formatValue's toFixed path gives the same length). A repeated value is not re-read.
      let last = Number.NaN;
      for (let i = from; i < n; i++) {
        if (!valid(i)) {
          out.nulls++;
          continue;
        }
        out.numbers++;
        let v = floats[i];
        if (v === last) continue;
        last = v;
        if (col.single) v = shortestFloat32(v);
        const len = Number.isInteger(v) && Math.abs(v) < 1e21 ? (v < 0 ? 1 : 0) + digits(Math.abs(v)) : String(v).length;
        if (len > out.chars) out.chars = len;
      }
      return out;
    }
    for (let i = from; i < n; i++) {
      if (!valid(i)) {
        out.nulls++;
        continue;
      }
      out.numbers++;
      const len = formatValue(col, vec, i, row).length;
      if (len > out.chars) out.chars = len;
    }
    return out;
  }

  /** The bytes of a binary cell; 0 for NULL. */
  binaryLengthPhysical(row: number, colIndex: number): number {
    const col = this.columns[colIndex];
    if (col.kind !== "binary") return 0;
    const [b, i] = this.locate(row);
    return (this.vectors[b][col.field].get(i) as Uint8Array | null)?.length ?? 0;
  }

  isTruncatedPhysical(row: number, colIndex: number): boolean {
    const col = this.columns[colIndex];
    if (col.flagField == null) return false;
    const [b, i] = this.locate(row);
    return isCut(col, this.vectors[b], i);
  }

  /** Sort key: number | bigint | string | null. */
  private key(row: number, col: ColumnModel): number | bigint | string | null {
    const [b, i] = this.locate(row);
    const vec = this.vectors[b][col.field];
    if (!vec.isValid(i)) return null;
    switch (col.arrowTypeId) {
      case Type.Decimal:
        return decimalToBigInt(vec.get(i) as Uint32Array);
      case Type.Utf8:
      case Type.LargeUtf8:
        return col.kind === "number" ? numericTextKey(vec.get(i) as string) : (vec.get(i) as string);
      case Type.Timestamp:
      case Type.Time:
        return rawBigInt(vec, i);
      case Type.Bool:
        return vec.get(i) ? 1 : 0;
      case Type.Binary:
        return hexStart(vec.get(i) as Uint8Array, 16);
      default: {
        const v = vec.get(i);
        return typeof v === "number" || typeof v === "bigint" || typeof v === "string" ? v : String(v);
      }
    }
  }

  setSort(col: number | null, dir: "asc" | "desc" = "asc") {
    this.sort = col == null ? null : { col, dir };
    this.rebuildView();
    this.changed();
  }

  /** Filter text and, optionally, the columns it searches (omitted = keep the current choice; null or [] = all). */
  setFilter(text: string, columns?: number[] | null) {
    this.filter = text;
    if (columns !== undefined) this.filterColumns = columns?.length ? [...columns].sort((a, b) => a - b) : null;
    this.rebuildView();
    this.changed();
  }

  private rebuildView() {
    this.viewVersion++;
    if (!this.sort && !this.filter) {
      this.view = null;
      return;
    }
    let rows: number[];
    if (this.filter) {
      const needle = this.filter.toLowerCase();
      rows = [];
      const cols = this.filterColumns?.filter((c) => c < this.columns.length) ?? this.columns.map((_, i) => i);
      for (let r = 0; r < this.rowCount; r++) {
        for (const c of cols) {
          const t = this.shownPhysical(r, c);
          if (t != null && t.toLowerCase().includes(needle)) {
            rows.push(r);
            break;
          }
        }
      }
    } else {
      rows = Array.from({ length: this.rowCount }, (_, i) => i);
    }
    if (this.sort && this.columns[this.sort.col]?.classField != null) {
      this.sortDynamic(rows, this.columns[this.sort.col], this.sort.dir === "asc" ? 1 : -1);
    } else if (this.sort) {
      const col = this.columns[this.sort.col];
      // Keys by physical row in a plain array (L1): no Map entry per row on a 1M-row sort.
      const sparseKeys = rows.length < this.rowCount / 4
        ? new Map(rows.map(r => [r, this.key(r, col)]))
        : undefined;
      const keys = sparseKeys ? undefined : new Array<number | bigint | string | null>(this.rowCount);
      if (keys) for (const r of rows) keys[r] = this.key(r, col);
      const key = (r: number) => keys ? keys[r] : sparseKeys!.get(r)!;
      const dir = this.sort.dir === "asc" ? 1 : -1;
      rows.sort((a, b) => {
        const ka = key(a);
        const kb = key(b);
        if (ka === kb) return a - b;
        if (ka === null) return 1;
        if (kb === null) return -1;
        return (ka < kb ? -1 : 1) * dir;
      });
    }
    this.view = Uint32Array.from(rows);
  }

  /**
   * SQLite's order for a dynamically typed column: NULL < numbers (integers and reals compared by value) < text < blob.
   * Text compares as the grid compares any text; blobs compare by their hex, which orders like their bytes. Descending
   * reverses all of it; equal keys keep row order.
   */
  private sortDynamic(rows: number[], col: ColumnModel, dir: 1 | -1) {
    const rank = new Uint8Array(this.rowCount);
    const value: (number | bigint | string | null)[] = new Array(this.rowCount);
    for (const r of rows) {
      const [b, i] = this.locate(r);
      const cls = storageClassAt(col, this.vectors[b], i);
      const text = cls === StorageClass.Null ? null : (this.vectors[b][col.field].get(i) as string);
      if (text == null) continue; // rank 0, the lowest
      if (cls === StorageClass.Integer || cls === StorageClass.Real) {
        rank[r] = 1;
        value[r] = numberKey(cls, text);
      } else {
        rank[r] = cls === StorageClass.Blob ? 3 : 2;
        value[r] = text;
      }
    }
    rows.sort((a, b) => {
      const va = value[a];
      const vb = value[b];
      const c = rank[a] - rank[b] || (va == null || vb == null ? 0 : va < vb ? -1 : va > vb ? 1 : 0);
      return c ? c * dir : a - b;
    });
  }

  /** Tab-separated text of a rectangular selection (for copy). */
  copyText(rows: number[], cols: number[], withHeaders: boolean): string {
    const lines: string[] = [];
    if (withHeaders) lines.push(cols.map((c) => this.columns[c].name).join("\t"));
    for (const r of rows) lines.push(cols.map((c) => this.text(r, c) ?? "NULL").join("\t"));
    return lines.join("\n");
  }
}

/** A value (not NULL) as text, whole. A binary value that the sidecar cut ends with "…"; a cut text's flag says it alone. */
export function formatValue(col: ColumnModel, vec: Vector, i: number, row: Vector[]): string {
  switch (col.arrowTypeId) {
    case Type.Decimal:
      return decimalToString(vec.get(i) as Uint32Array, col.scale);
    case Type.Timestamp: {
      const offset = col.offsetField != null && row[col.offsetField].isValid(i) ? (row[col.offsetField].get(i) as number) : null;
      return formatMicros(rawBigInt(vec, i), offset, col.tz);
    }
    case Type.Date: {
      const d = new Date(vec.get(i) as number);
      return `${isoYear(d.getUTCFullYear())}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())}`;
    }
    case Type.Time:
      return formatTimeMicros(vec.get(i) as bigint);
    case Type.Bool:
      return vec.get(i) ? "1" : "0";
    case Type.Binary:
    case Type.LargeBinary: {
      const text = hexLiteral(vec.get(i) as Uint8Array);
      return isCut(col, row, i) ? `${text}…` : text;
    }
    case Type.Float: {
      const v = col.single ? shortestFloat32(vec.get(i) as number) : (vec.get(i) as number);
      return Number.isInteger(v) ? v.toFixed(1).replace(/\.0$/, "") : String(v);
    }
    default: {
      const v = vec.get(i);
      return typeof v === "string" ? v : String(v);
    }
  }
}

/** The sidecar sent only the start of cell `i` (`row` = the batch's vectors). */
export function isCut(col: ColumnModel, row: Vector[], i: number): boolean {
  return col.flagField != null && row[col.flagField]?.get(i) === true;
}

/** A class byte the sidecar does not define (a newer sidecar) reads as text: shown and sorted as the text it carries. */
function classOrText(v: number): StorageClass {
  return v <= StorageClass.Blob ? (v as StorageClass) : StorageClass.Text;
}

/**
 * Storage class of cell `i` of a dynamically typed column, from its sibling in the same batch (`row` = the batch's
 * vectors); null when the column is not dynamic. A cell whose class is missing reads as NULL or text by its validity.
 */
export function storageClassAt(col: ColumnModel, row: Vector[], i: number): StorageClass | null {
  if (col.classField == null) return null;
  const cls = row[col.classField];
  if (cls?.isValid(i)) return classOrText(cls.get(i) as number);
  return row[col.field].isValid(i) ? StorageClass.Text : StorageClass.Null;
}

/** Sort key of an integer or real cell: integers beyond 2^53 as bigint (exact; JS compares bigint with number by value). */
function numberKey(cls: StorageClass, text: string): number | bigint {
  const n = Number(text);
  if (cls === StorageClass.Integer && !Number.isSafeInteger(n)) {
    try {
      return BigInt(text);
    } catch {
      // not an integer literal: fall through to the double
    }
  }
  return Number.isNaN(n) ? -Infinity : n; // NaN would make the comparator inconsistent; SQLite keeps none anyway
}

/** A decimal literal (sign, digits, optional fraction and exponent): no hex, no blanks, no Infinity or NaN. */
const DECIMAL_LITERAL = /^-?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$/;

/**
 * The number a dynamically typed cell's text stands for, or null when the text must stay text: integers beyond 2^53
 * (a double would round them), NaN and infinities (JSON cannot write them), and every text or blob cell. A real's text
 * is the round-trip form of a double, so parsing it gives back that very double.
 */
export function exactNumber(cls: StorageClass | null, text: string): number | null {
  if (cls === StorageClass.Integer) {
    const n = Number(text);
    return Number.isSafeInteger(n) && String(n) === text ? n : null;
  }
  if (cls === StorageClass.Real && DECIMAL_LITERAL.test(text)) {
    const n = Number(text);
    return Number.isFinite(n) ? n : null;
  }
  return null;
}

/** What a query tab's run sent, and where: "Fetch all rows" runs that again (actions.ts fetchAllRows). */
export interface RunSource {
  sql: string;
  lineOffset: number;
  profileId: string | undefined;
  /** The tab's database when the run was sent: the text runs again only there (a USE in it moves on from there). */
  database: string | undefined;
  /** The levels it asked for (null = the connection's own): the rows are read again the way they were read first. */
  consistency?: string | null;
  serialConsistency?: string | null;
}

/** Per-execution data outside React: result sets in order of arrival. */
export class ExecutionData {
  resultSets: ArrowResultSet[] = [];
  streamEnded = false;
  version = 0;
  /**
   * A query tab's run: its text, kept only while the row limit may have cut it (dropped when the stream ends with no
   * set cut, the same per-set mark the row-limit notice reads), so the views a tab keeps do not each hold a copy of a
   * long script. Never set for a notebook cell or a plan.
   */
  source?: RunSource;
  private listeners = new Set<() => void>();

  constructor(readonly executionId: string) {}

  subscribe = (cb: () => void) => {
    this.listeners.add(cb);
    return () => this.listeners.delete(cb);
  };

  getVersion = () => this.version;

  notify() {
    this.version++;
    this.listeners.forEach((l) => l());
  }

  get(resultIndex: number): ArrowResultSet {
    const at = this.place(resultIndex);
    let rs: ArrowResultSet | undefined = this.resultSets[at];
    if (rs?.index !== resultIndex) {
      rs = new ArrowResultSet(resultIndex);
      this.resultSets.splice(at, 0, rs);
      this.notify();
    }
    return rs;
  }

  /** Where the set with this index is, or belongs: `resultSets` stays in the order of the indexes. */
  private place(resultIndex: number): number {
    let lo = 0;
    let hi = this.resultSets.length;
    // A frame nearly always belongs to the newest set, or begins the next one.
    if (hi && this.resultSets[hi - 1].index <= resultIndex) lo = this.resultSets[hi - 1].index === resultIndex ? hi - 1 : hi;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (this.resultSets[mid].index < resultIndex) lo = mid + 1;
      else hi = mid;
    }
    return lo;
  }

  /**
   * The result set with this sidecar index, or undefined. Never look a set up by array position: `finishStream` drops
   * aborted sets, so positions shift and would show one set's rows under another set's chip and edit rule.
   */
  byIndex(resultIndex: number): ArrowResultSet | undefined {
    const rs = this.resultSets[this.place(resultIndex)];
    return rs?.index === resultIndex ? rs : undefined;
  }

  finishStream() {
    this.streamEnded = true;
    // A schema without rows or an end marker is an aborted result. Keep completed
    // empty sets and any partial rows; never prune while frames can still arrive.
    this.resultSets = this.resultSets.filter((r) => r.complete || r.rowCount > 0);
    for (const result of this.resultSets) if (!result.complete) result.interrupted = true;
    if (this.source && !this.resultSets.some((r) => r.truncated)) this.source = undefined;
    this.notify();
  }

  get totalRows(): number {
    return this.resultSets.reduce((n, r) => n + r.rowCount, 0);
  }

  /** Bytes the run's result sets keep alive (the result memory budget). */
  get bytes(): number {
    return this.resultSets.reduce((n, r) => n + r.bytes, 0);
  }
}

export const executionData = new Map<string, ExecutionData>();

/**
 * The ArrayBuffer to transfer for Arrow IPC bytes: the bytes' own buffer when they fill it (what `tableToIPC` returns,
 * a freshly joined buffer), else a copy of just these bytes (a view into a larger buffer must not hand all of it over).
 */
export function ipcBuffer(ipc: Uint8Array): ArrayBuffer {
  const buf = ipc.buffer as ArrayBuffer;
  return ipc.byteOffset === 0 && ipc.byteLength === buf.byteLength ? buf : buf.slice(ipc.byteOffset, ipc.byteOffset + ipc.byteLength);
}

export const __test = { decimalToString, decimalToBigInt, formatMicros, formatTimeMicros };
