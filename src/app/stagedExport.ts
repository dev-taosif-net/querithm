// Files the sidecar stages under <data dir>/exports (schema models, monitor history, deadlock graphs) reach the file the
// user picks a part at a time (memory audit 2026-11-27 N-S7): export.readChunk reads up to 1 MiB, the shell appends it.
// Neither process holds the whole file, and the webview needs no read access to the app's folders.
import { rpc } from "../ipc/client";
import { saveChunks, type SaveFilter } from "./saveBytes";

function fromBase64(s: string): Uint8Array {
  const bin = atob(s);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}

/** The staged file's parts in order, then null. */
export function stagedChunks(path: string): () => Promise<Uint8Array | null> {
  let offset = 0;
  let done = false;
  return async () => {
    if (done) return null;
    const c = await rpc("export.readChunk", { path, offset });
    // A part that does not move on (or returns NaN/undefined) would repeat forever: the file changed under us.
    if (!c.done && !(c.next > offset)) throw new Error("The exported file changed while it was being saved. Export it again.");
    offset = c.next;
    done = c.done;
    return fromBase64(c.data);
  };
}

/**
 * Saves a staged export where the user picks; null when the dialog was cancelled. The first part is read before the
 * dialog opens: a file already gone fails at once, and each read restarts the sidecar's 10-minute sweep clock for it.
 */
export async function saveStaged(path: string, fileName: string, filter: SaveFilter, work?: <T>(f: () => Promise<T>) => Promise<T>): Promise<string | null> {
  const next = stagedChunks(path);
  let first: Uint8Array | null | undefined = await next();
  return saveChunks(fileName, async () => {
    if (first === undefined) return next();
    const f = first;
    first = undefined;
    return f;
  }, filter, work);
}
