import { Table, tableToIPC } from "apache-arrow";
import { ipcBuffer, type ArrowResultSet } from "./model";
import ExportWorker from "./export.worker?worker";
import type { ExportFormat, ExportNotes, ExportRequest } from "./export.worker";
import { isTauri } from "../ipc/transport";
import { toast } from "../store/ui";
import { saveChunks } from "../app/saveBytes";
import { busyKey, trackBusy } from "../app/busy";
import { useSettings } from "../store/settings";

/**
 * One number per result set object, for export busy keys: tab titles repeat ("SELECT Orders.sql" twice) and a re-run
 * reuses the title, so only the set itself says which rows an export holds.
 */
const setIds = new WeakMap<ArrowResultSet, number>();
let lastSetId = 0;
function setId(rs: ArrowResultSet): number {
  let id = setIds.get(rs);
  if (id == null) setIds.set(rs, (id = ++lastSetId));
  return id;
}

export const exportFormats: { format: ExportFormat; label: string; filter: string; mime: string }[] = [
  { format: "xlsx", label: "Excel (.xlsx)", filter: "Excel workbook", mime: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
  { format: "csv", label: "CSV", filter: "CSV", mime: "text/csv" },
  { format: "tsv", label: "TSV", filter: "TSV", mime: "text/tab-separated-values" },
  { format: "json", label: "JSON", filter: "JSON", mime: "application/json" },
];

const toBuffer = ipcBuffer;

/** The setting as part of a request (CSV and TSV only: the worker ignores it for the other formats). */
const formulaGuard = () => (useSettings.getState().exportFormulaGuard ? { formulaGuard: true } : {});

/** A set's rows as Arrow IPC streams; a set without rows sends its schema, so its export still has the header. */
function setBuffers(rs: ArrowResultSet): ArrayBuffer[] {
  if (rs.batches.length) return rs.batches.map((b) => toBuffer(tableToIPC(new Table([b]), "stream")));
  return rs.schema ? [toBuffer(tableToIPC(new Table(rs.schema), "stream"))] : [];
}

/**
 * The export's bytes from a worker, a part per call (memory audit 2026-11-27 M3): each `next` asks the worker for one
 * part, so nothing is built ahead of the file writer. Null at the end. `close` ends the worker (also after an error).
 * The worker starts only on the first `next`, after the save dialog, so a cancelled dialog formats nothing.
 * `notes` holds what the file does not have whole, once the last part came.
 */
export function workerChunks(
  prepare: () => { request: ExportRequest; transfer: ArrayBuffer[] },
  make: () => Worker = () => new ExportWorker(),
) {
  let worker: Worker | undefined;
  let finished = false;
  const notes: ExportNotes = { shortened: 0, both: 0, cut: 0 };
  let settlePending: (() => void) | undefined;
  const close = () => {
    finished = true;
    worker?.terminate();
    worker = undefined;
    const settle = settlePending;
    settlePending = undefined;
    settle?.();
  };
  const next = (): Promise<Uint8Array | null> => {
    if (finished) return Promise.resolve(null);
    if (!worker) {
      const { request, transfer } = prepare();
      const w = make();
      try {
        w.postMessage(request, transfer);
      } catch (e) {
        w.terminate();
        finished = true;
        return Promise.reject(e);
      }
      worker = w;
    }
    const w = worker;
    return new Promise<Uint8Array | null>((resolve, reject) => {
      settlePending = () => resolve(null);
      w.onmessage = (e) => {
        settlePending = undefined;
        const d = e.data as { chunk?: Uint8Array; done?: boolean; error?: string } & Partial<ExportNotes>;
        if (d.chunk) return resolve(d.chunk);
        close();
        if (d.done) {
          notes.shortened = d.shortened ?? 0;
          notes.both = d.both ?? 0;
          notes.cut = d.cut ?? 0;
          resolve(null);
        }
        else reject(new Error(d.error ?? "The export failed."));
      };
      w.onerror = (e) => {
        settlePending = undefined;
        close();
        reject(new Error(e.message || "The export worker failed."));
      };
      w.onmessageerror = () => {
        settlePending = undefined;
        close();
        reject(new Error("The export worker sent an unreadable message."));
      };
      w.postMessage("next");
    });
  };
  return { next, close, notes };
}

/** What a saved file does not hold whole, as sentences for its toast; empty when it holds everything. */
function notWhole({ shortened, both, cut }: ExportNotes): string {
  const values = (n: number) => (n === 1 ? "1 value is" : `${n.toLocaleString("en-US")} values are`);
  const less = both ? ", and an Excel cell at most 32,767 characters of it (CSV, TSV and JSON have no such limit)" : "";
  return [
    shortened ? `${values(shortened)} in the file only in part: a result holds only the start of a very long value${less}. Open its cell to read all of it.` : "",
    cut ? `${values(cut)} longer than the 32,767 characters an Excel cell holds and ${cut === 1 ? "was" : "were"} cut; CSV, TSV and JSON have no such limit.` : "",
  ].filter(Boolean).join(" ");
}

/** Exports being built or saved; a second click on the same one while it is open is ignored. */
const exporting = new Set<string>();

/**
 * Exports a result set to Excel/CSV/TSV/JSON in a web worker, then saves it through the shell's dialog + fs plugins.
 * Building a large workbook takes seconds: the status bar says so while the worker runs, not while the save dialog is
 * open (the work is done by then). True when the file was saved.
 *
 * `columns`: only these grid columns (indices into `rs.columns`), in this order; absent or empty means every column. The
 * worker picks them from its own column list, so each keeps its hidden sibling fields (export.worker.ts `pickColumns`).
 */
export async function exportResultSet(rs: ArrowResultSet, format: ExportFormat, baseName: string, columns?: readonly number[]): Promise<boolean> {
  if (!rs.batches.length) return false;
  // The worker skips what is not a column of the set (export.worker.ts `pickColumns`): the count said below matches it.
  const valid = [...new Set(columns ?? [])].filter((c) => Number.isInteger(c) && c >= 0 && c < rs.columns.length);
  const picked = valid.length ? valid : undefined;
  // A full export and a selected-columns export of one set are two exports; the same one clicked twice is one.
  const key = busyKey("export", setId(rs), format, picked?.join("-") ?? "all");
  if (exporting.has(key)) return false;
  exporting.add(key);
  try {
    const info = exportFormats.find((f) => f.format === format)!;
    const chunks = workerChunks(() => {
      const batches = setBuffers(rs);
      return { request: { format, batches, sheetName: baseName, ...(picked ? { columns: picked } : {}), ...formulaGuard() }, transfer: batches };
    });
    try {
      const of = picked ? ` (${picked.length.toLocaleString()} of ${rs.columns.length.toLocaleString()} columns)` : "";
      const path = await saveChunks(`${baseName}.${format}`, chunks.next, { name: info.filter, extension: format, mime: info.mime },
        (f) => trackBusy(key, `Exporting ${rs.rowCount.toLocaleString()} rows${of} to ${format.toUpperCase()}…`, f, { short: "Exporting…" }));
      const lacks = path ? notWhole(chunks.notes) : "";
      if (path && isTauri) toast(lacks ? "warn" : "success", `Exported ${rs.rowCount.toLocaleString()} rows${of} to ${path}${lacks && `. ${lacks}`}`);
      else if (lacks) toast("warn", lacks);
      return !!path;
    } finally {
      chunks.close();
    }
  } finally {
    exporting.delete(key);
  }
}

/** The formats "Export all result sets" offers: Excel holds a sheet per set; the others are one file per set in a .zip. */
export const exportAllFormats: { format: ExportFormat; label: string }[] = [
  { format: "xlsx", label: "Excel (.xlsx), a sheet per result set" },
  { format: "csv", label: "CSV files (.zip), one per result set" },
  { format: "tsv", label: "TSV files (.zip), one per result set" },
  { format: "json", label: "JSON files (.zip), one per result set" },
];

/**
 * Every result set of a run in one saved file (one save dialog, so the shell's picked-path rule holds): a workbook with
 * a sheet per set, or a .zip with a file per set. Sets the row limit cut hold their fetched rows, and the toast says so.
 */
/** `note`: what else the file lacks, said with the rest once it is saved. */
export async function exportAllResultSets(sets: readonly ArrowResultSet[], format: ExportFormat, baseName: string, note?: string): Promise<void> {
  if (!sets.length) return;
  const key = busyKey("exportAll", sets.map(setId).join(","), format);
  if (exporting.has(key)) return;
  exporting.add(key);
  try {
    await exportAllNow(sets, format, baseName, key, note);
  } finally {
    exporting.delete(key);
  }
}

async function exportAllNow(sets: readonly ArrowResultSet[], format: ExportFormat, baseName: string, key: string, note?: string) {
  const ext = format === "xlsx" ? "xlsx" : "zip";
  const filter = format === "xlsx" ? exportFormats.find((f) => f.format === "xlsx")! : { filter: `${format.toUpperCase()} files (zip)`, mime: "application/zip" };
  const chunks = workerChunks(() => {
    const all = sets.map((rs) => ({ name: `Result set ${rs.index + 1}`, batches: setBuffers(rs) }));
    return { request: { format, batches: [], all, ...formulaGuard() }, transfer: all.flatMap((a) => a.batches as ArrayBuffer[]) };
  });
  let path: string | null;
  try {
    path = await saveChunks(`${baseName}-all-results.${ext}`, chunks.next, { name: filter.filter, extension: ext, mime: filter.mime },
      (f) => trackBusy(key, `Exporting ${sets.length} result sets…`, f, { short: "Exporting…" }));
  } finally {
    chunks.close();
  }
  const rows = sets.reduce((n, rs) => n + rs.rowCount, 0);
  const cut = sets.filter((rs) => rs.truncated).length;
  if (!path) return;
  const lacks = notWhole(chunks.notes);
  if (isTauri) {
    const limit = cut ? `The row limit cut ${cut === 1 ? "one of them" : `${cut} of them`}: they hold the fetched rows only.` : "";
    const more = [limit, lacks, note].filter(Boolean).join(" ");
    toast(more ? "warn" : "success", `Exported ${sets.length} result sets (${rows.toLocaleString()} rows) to ${path}${more && `. ${more}`}`);
  } else {
    const limit = cut ? `The row limit cut ${cut === 1 ? "one result set" : `${cut} result sets`}: the export holds the fetched rows only.` : "";
    const more = [limit, lacks, note].filter(Boolean).join(" ");
    if (more) toast("warn", more);
  }
}
