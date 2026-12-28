// Copying a grid's selection to the clipboard, with what the user is told: the results panel's Copy and the grid's own menu.
import { toast } from "../store/ui";
import type { CopyFormat, ResultGridHandle } from "./ResultGrid";

/** Copies the selection of `grid`; `truncated`: the row limit cut its result set, so the copy says that it is not whole. */
export async function copyGrid(grid: ResultGridHandle | null, format: CopyFormat | boolean, truncated: boolean): Promise<void> {
  try {
    const text = grid?.copySelection(format);
    const part = grid?.copyNote?.();
    if (text == null) return toast("info", "Select cells, rows or columns first.");
    await navigator.clipboard.writeText(text);
    const msg = format === "in" ? "Copied as IN clause." : format === "markdown" ? "Copied as Markdown table." : format === true || format === "headers" ? "Copied with headers." : "Copied to clipboard.";
    // A cut-off result set: the copy holds the rows that were fetched, and the user is told so. The same for a shortened value.
    const lacks = [truncated ? "The row limit cut this result set; the copy holds the fetched rows only." : "", part ?? ""].filter(Boolean);
    toast(lacks.length ? "warn" : "success", [msg, ...lacks].join(" "));
  } catch (error) {
    toast("error", error instanceof Error ? error.message : "Could not copy the selection.");
  }
}
