// Monitor exports are written by the sidecar under <data dir>/exports (it never writes into user folders). The webview
// copies the file, a part at a time, to where the user picks (N-S7: the whole file is never held).
import { saveStaged } from "../app/stagedExport";

export function saveExport(
  path: string,
  fileName: string,
  filter: { name: string; extension: string; mime: string },
  work?: <T>(f: () => Promise<T>) => Promise<T>,
): Promise<string | null> {
  return saveStaged(path, fileName, filter, work);
}
