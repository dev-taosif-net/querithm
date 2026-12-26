// Export runs off the main thread over the same Arrow data (§7 Grid wiring): CSV, TSV, JSON or Excel.
import { tableFromIPC, Type, type Vector } from "apache-arrow";
import { buildColumns, exactNumber, formatValue, isCut, StorageClass, storageClassAt, type ColumnModel } from "./model";
import { MAX_CELL_CHARS, XlsxWriter, zipParts } from "./xlsx";
import { guardFormula } from "./formulaGuard";

export type ExportFormat = "csv" | "json" | "tsv" | "xlsx";

export interface ExportRequest {
  format: ExportFormat;
  sheetName?: string;
  batches: (ArrayBuffer | null)[];
  /**
   * "Export all result sets": every set of the run, each as Arrow IPC streams (a set without rows sends its schema).
   * Excel gets a sheet per set; CSV, TSV and JSON a file per set in one .zip. `batches` is then unused.
   */
  all?: { name: string; batches: (ArrayBuffer | null)[] }[];
  /**
   * Only these columns, in this order: indices into `buildColumns(schema)`, the grid's column indices. Absent or empty
   * means every column. Not used with `all` (a selection belongs to one result set).
   */
  columns?: number[];
  /** CSV and TSV: `'` before a text cell a spreadsheet would run as a formula ({@link guardFormula}). Absent: off. */
  formulaGuard?: boolean;
}

/** The values that a file does not hold whole; the page says so (export.ts). */
export interface ExportNotes {
  /** The sidecar cut them: the grid has only their start. */
  shortened: number;
  /** Of those, the ones that an Excel cell cannot hold either: the file has less of them than the grid. */
  both: number;
  /** Longer than an Excel cell holds; not those counted above. */
  cut: number;
}

/** A row's texts (null = NULL). */
function rowTexts(cols: ColumnModel[], vectors: Vector[], i: number, notes: ExportNotes): (string | null)[] {
  return cols.map((c) => {
    const vec = vectors[c.field];
    if (!vec.isValid(i)) return null;
    if (isCut(c, vectors, i)) notes.shortened++;
    return formatValue(c, vec, i, vectors);
  });
}

/** The values of a row that the sidecar cut and that are too long for an Excel cell as well: one notice is enough for them. */
const shortenedLong = (cols: ColumnModel[], vectors: Vector[], i: number, values: (string | null)[]): number =>
  values.reduce((n, v, k) => (v != null && v.length > MAX_CELL_CHARS && isCut(cols[k], vectors, i) ? n + 1 : n), 0);

/**
 * The columns to write: `cols` picked by `columns` (the grid's column indices), in the order given. The request is
 * untrusted input to the worker: an index that is not a whole number in range, or one already picked, is skipped. When
 * nothing is left, every column is written, so a stale selection never gives a file without columns. Hidden sibling
 * fields (`__truncated`, `__offset`, `__class`) are not grid columns: a picked column still reads its own through the
 * batch's whole `vectors`.
 */
export function pickColumns(cols: ColumnModel[], columns: readonly unknown[] | undefined): ColumnModel[] {
  if (!Array.isArray(columns) || !columns.length) return cols;
  const seen = new Set<number>();
  const picked: ColumnModel[] = [];
  for (const c of columns) {
    if (typeof c !== "number" || !Number.isInteger(c) || c < 0 || c >= cols.length || seen.has(c)) continue;
    seen.add(c);
    picked.push(cols[c]);
  }
  return picked.length ? picked : cols;
}

function csvCell(v: string | null, sep: string): string {
  if (v == null) return "";
  return /["\n\r]/.test(v) || v.includes(sep) ? `"${v.replace(/"/g, '""')}"` : v;
}

/**
 * The JSON key of each column. The sidecar names repeated columns apart (`id`, `id_1`); names that still repeat follow
 * the same rule, so no value of a row is lost.
 */
export function jsonKeys(names: readonly string[]): string[] {
  const used = new Set<string>();
  return names.map((name) => {
    let key = name;
    for (let k = 1; used.has(key); k++) key = `${name}_${k}`;
    used.add(key);
    return key;
  });
}

/** A dynamically typed cell's kind (Phase D0f, SQLite): integers and reals are numbers, everything else stays text. */
function dynamicKind(c: ColumnModel, vectors: Vector[], i: number): ColumnModel["kind"] | undefined {
  if (c.classField == null) return undefined;
  const cls = storageClassAt(c, vectors, i);
  return cls === StorageClass.Integer || cls === StorageClass.Real ? "number" : "text";
}

/**
 * Each input stream in turn, let go of as soon as it is handed out (memory audit 2026-11-27, M3): a formatted batch is no
 * longer held while the rest of the file is written. The array is the worker's own (transferred), so emptying it is safe.
 */
export function* drain(batches: (ArrayBuffer | null)[]): Generator<ArrayBuffer> {
  for (let i = 0; i < batches.length; i++) {
    const buf = batches[i];
    batches[i] = null;
    if (buf) yield buf;
  }
}

async function xlsx({ batches, sheetName, columns }: ExportRequest, notes: ExportNotes): Promise<Uint8Array[]> {
  let writer: XlsxWriter | undefined;
  for (const buf of drain(batches)) {
    const table = tableFromIPC(new Uint8Array(buf));
    const cols = pickColumns(buildColumns(table.schema), columns);
    const dynamic = cols.some((c) => c.classField != null);
    writer ??= new XlsxWriter(cols, { sheetName });
    for (const batch of table.batches) {
      const vectors = batch.schema.fields.map((_, i) => batch.getChildAt(i)!);
      for (let i = 0; i < batch.numRows; i++) {
        const values = rowTexts(cols, vectors, i, notes);
        notes.both += shortenedLong(cols, vectors, i, values);
        // A number Excel cannot hold exactly (beyond 15 digits, NaN) stays text: the writer checks each one.
        writer.addRow(values, dynamic ? cols.map((c) => dynamicKind(c, vectors, i)) : undefined);
      }
    }
  }
  notes.cut = (writer?.cutValues ?? 0) - notes.both;
  return (writer ?? new XlsxWriter([], { sheetName })).finishParts();
}

/** Every result set in one workbook, a sheet each (more when a set passes Excel's row limit). */
async function xlsxAll(all: NonNullable<ExportRequest["all"]>, notes: ExportNotes): Promise<Uint8Array[]> {
  const writer = new XlsxWriter([]);
  for (const set of all) {
    let started = false;
    for (const buf of drain(set.batches)) {
      const table = tableFromIPC(new Uint8Array(buf));
      const cols = buildColumns(table.schema);
      const dynamic = cols.some((c) => c.classField != null);
      if (!started) writer.nextResult(cols, set.name);
      started = true;
      for (const batch of table.batches) {
        const vectors = batch.schema.fields.map((_, i) => batch.getChildAt(i)!);
        for (let i = 0; i < batch.numRows; i++) {
          const values = rowTexts(cols, vectors, i, notes);
          notes.both += shortenedLong(cols, vectors, i, values);
          writer.addRow(values, dynamic ? cols.map((c) => dynamicKind(c, vectors, i)) : undefined);
        }
      }
    }
    if (!started) writer.nextResult([], set.name);
  }
  notes.cut = writer.cutValues - notes.both;
  return writer.finishParts();
}

/** File names inside the .zip: the set's name, made safe for every file system, and unique. */
export function zipEntryNames(names: readonly string[], ext: string): string[] {
  const seen = new Set<string>();
  return names.map((n) => {
    const base = n.replace(/[<>:"/\\|?*\u0000-\u001f]/g, "_").replace(/[. ]+$/, "").slice(0, 100) || "result";
    let name = `${base}.${ext}`;
    for (let i = 2; seen.has(name.toLowerCase()); i++) name = `${base} (${i}).${ext}`;
    seen.add(name.toLowerCase());
    return name;
  });
}

/**
 * The export's bytes in order (memory audit 2026-11-27 M3). CSV, TSV and JSON of one set come a batch at a time, so the
 * whole file is never held; a workbook or a .zip is built (its entries are deflated whole), then handed out in parts,
 * never joined into one more buffer. `notes` is complete when the last part is out.
 */
export async function* exportChunks(request: ExportRequest, notes: ExportNotes = { shortened: 0, both: 0, cut: 0 }): AsyncGenerator<Uint8Array> {
  const { format, batches, all } = request;
  if (all) {
    if (format === "xlsx") yield* await xlsxAll(all, notes);
    else {
      const names = zipEntryNames(all.map((a) => a.name), format);
      yield* await zipParts(all.map((a, i) => [names[i], [...textParts(format, a.batches, undefined, request.formulaGuard, notes)]]));
    }
  } else if (format === "xlsx") yield* await xlsx(request, notes);
  else yield* textParts(format, batches, request.columns, request.formulaGuard, notes);
}

/**
 * Pull protocol: the page sends the request, then `"next"` for each chunk it is ready to write; the worker answers
 * `{ chunk }` (transferred), `{ done: true, ...ExportNotes }` or `{ error }`. Nothing is produced ahead of the writer, so a slow disk
 * never lets chunks pile up in memory.
 */
let stream: AsyncGenerator<Uint8Array> | undefined;
let notes: ExportNotes = { shortened: 0, both: 0, cut: 0 };
self.onmessage = async (e: MessageEvent<ExportRequest | "next">) => {
  const post = (m: unknown, transfer: Transferable[] = []) => (self as unknown as Worker).postMessage(m, transfer);
  try {
    if (e.data !== "next") {
      notes = { shortened: 0, both: 0, cut: 0 };
      stream = exportChunks(e.data, notes);
      return;
    }
    const r = await stream!.next();
    if (r.done) post({ done: true, ...notes });
    else {
      // A part may be a view into a larger buffer: send only its own bytes.
      const c = r.value.byteOffset === 0 && r.value.byteLength === r.value.buffer.byteLength ? r.value : r.value.slice();
      post({ chunk: c }, [c.buffer]);
    }
  } catch (err) {
    post({ error: err instanceof Error ? err.message : String(err) });
  }
};

/** CSV, TSV or JSON of one result set. The header comes from the schema, so a set without rows still has one. */
export function textFile(format: Exclude<ExportFormat, "xlsx">, batches: (ArrayBuffer | null)[], columns?: number[]): Uint8Array {
  const parts = [...textParts(format, batches, columns)];
  const total = parts.reduce((n, p) => n + p.length, 0);
  const out = new Uint8Array(total);
  let off = 0;
  for (const p of parts) {
    out.set(p, off);
    off += p.length;
  }
  return out;
}

/**
 * {@link textFile} a batch at a time: the header, then each batch's lines, as each is formatted. `columns`:
 * {@link pickColumns}; `guard`: {@link guardFormula} on the header and on every cell that is no number (CSV and TSV).
 */
export function* textParts(format: Exclude<ExportFormat, "xlsx">, batches: (ArrayBuffer | null)[], columns?: number[], guard = false, notes: ExportNotes = { shortened: 0, both: 0, cut: 0 }): Generator<Uint8Array> {
  const encoder = new TextEncoder();
  let header = false;
  const sep = format === "tsv" ? "\t" : ",";
  if (format === "json") yield encoder.encode("[\n");
  let firstRow = true;
  for (const buf of drain(batches)) {
    const table = tableFromIPC(new Uint8Array(buf));
    const cols = pickColumns(buildColumns(table.schema), columns);
    const keys = format === "json" ? jsonKeys(cols.map((c) => c.name)).map((k) => JSON.stringify(k)) : [];
    if (!header && format !== "json") {
      yield encoder.encode(cols.map((c) => csvCell(guard ? guardFormula(c.name) : c.name, sep)).join(sep) + "\r\n");
      header = true;
    }
    for (const batch of table.batches) {
      const vectors = batch.schema.fields.map((_, i) => batch.getChildAt(i)!);
      const lines: string[] = [];
      for (let i = 0; i < batch.numRows; i++) {
        const values = rowTexts(cols, vectors, i, notes);
        if (format === "json") {
          // Written key by key: on an object a column named "__proto__" would be lost, and names like "2024" would move first.
          const row = cols.map((c, k) => {
            const v = values[k];
            let out: string | number | null = v;
            // A dynamically typed cell (SQLite) is a number when its class says so and its text converts exactly.
            if (v != null && c.classField != null) out = exactNumber(storageClassAt(c, vectors, i), v) ?? v;
            // A number sent as exact text (M11: wide decimals, unsigned BIGINT) stays the exact string it is.
            else if (v != null && c.kind === "number" && c.arrowTypeId !== Type.Utf8 && c.scale === 0 && /^-?\d{1,15}$/.test(v)) out = Number(v);
            return `${keys[k]}:${JSON.stringify(out)}`;
          });
          lines.push(`${firstRow ? "  " : ",\n  "}{${row.join(",")}}`);
          firstRow = false;
        } else if (guard) {
          lines.push(cols.map((c, k) => {
            const v = values[k];
            return csvCell(v == null || (c.classField == null ? c.kind : dynamicKind(c, vectors, i)) === "number" ? v : guardFormula(v), sep);
          }).join(sep));
        } else lines.push(values.map((v) => csvCell(v, sep)).join(sep));
      }
      yield encoder.encode(format === "json" ? lines.join("") : lines.join("\r\n") + (lines.length ? "\r\n" : ""));
    }
  }
  if (format === "json") yield encoder.encode("\n]\n");
}
