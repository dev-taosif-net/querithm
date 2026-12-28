// Grid edit actions: token reads, preview, apply with the sidecar's guards, conflicts. Components call these;
// they never call data.* directly, so the Prod/destructive confirmations and conflict handling live in one place.
import type { Engine, GridApplyResult, GridConflictRow, GridPatchParams, GridValue, ResultEditInfo } from "../ipc/contract";
import { knownEngine } from "../engines";
import { rpc, RpcError } from "../ipc/client";
import { useTabs } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { ask, toast } from "../store/ui";
import { useExecutions } from "../store/executions";
import { executionData, type ArrowResultSet } from "./model";
import { GridStaging, MAX_DUPLICATE, pendingIn, ROW_BYTES, stagingKey, stagings, valueBytes, type RowRef } from "./staging";
import { escapeForDisplay } from "../monitor/format";
import { plural } from "../app/plural";
import { base64ToBytes, hexLiteral } from "./viewers/detect";

export function editInfo(executionId: string, resultIndex: number): ResultEditInfo | undefined {
  return useExecutions.getState().views[executionId]?.edits?.[resultIndex];
}

/**
 * The staging of an editable result set, created on first use. A verdict can be taken back while the run goes on (a later
 * statement replaced the table): changes staged before that stay, to be discarded; the sidecar refuses to apply them.
 */
export function stagingFor(executionId: string, rs: ArrowResultSet, engine: Engine): GridStaging | undefined {
  const edit = editInfo(executionId, rs.index);
  const key = stagingKey(executionId, rs.index);
  let s = stagings.get(key);
  if (!edit?.editable) return s?.hasChanges ? s : undefined;
  if (!s) stagings.set(key, (s = new GridStaging(edit, rs, engine)));
  return s;
}

function sessionOf(executionId: string): string | undefined {
  return useExecutions.getState().views[executionId]?.sessionId;
}

/**
 * The bytes of values that one check or one patch may hold: it travels to the sidecar in one request, which it takes up
 * to 64 MB of (Infrastructure.cs). The rest is room for what `bytesOf` only estimates.
 */
export const MAX_VALUE_BYTES = 56 * 1024 * 1024;

/** The bytes that one Duplicate copies at most: the rest of a request is room for the keys that the user types into the new rows. */
const MAX_DUPLICATE_BYTES = 48 * 1024 * 1024;

/** Refuses values that one request may not carry, and says what to do instead. */
function refuseTooMany(bytes: number) {
  if (bytes > MAX_VALUE_BYTES)
    throw new Error(`These rows hold more than ${(MAX_VALUE_BYTES / 1024 / 1024).toFixed(0)} MB of values, too much to send to the server at once. Change fewer rows at a time, or use an UPDATE or DELETE statement.`);
}

/**
 * The bytes of these rows in a request: every value with its name and its two flags; a row's key and token are estimated.
 * Counted until they are too many: one long value filled into 100,000 cells is not read 100,000 times.
 */
function bytesOf(rows: readonly (Record<string, GridValue> | null | undefined)[]): number {
  let n = 0;
  for (const row of rows) {
    n += ROW_BYTES;
    for (const name in row) n += valueBytes(name, row[name].text);
    if (n > MAX_VALUE_BYTES) break;
  }
  return n;
}

/**
 * Reads the whole value of every edited or deleted cell that the grid holds only shortened, for the lost-update check
 * (GridStaging.wholeToRead). A value that is gone refuses: without it nobody can say whether the row changed.
 */
async function readWhole(executionId: string, staging: GridStaging, resultIndex: number): Promise<void> {
  // Again after a read: a cell edited meanwhile may need one too.
  for (let todo = staging.wholeToRead(); todo.length; todo = staging.wholeToRead()) {
    let bytes = staging.wholeBytes; // counted on from here: it looks at every changed row
    for (const { row, ordinal } of todo) {
      const name = escapeForDisplay(staging.column(ordinal)?.column ?? "");
      const full = await rpc("query.cell", { executionId, resultIndex, row, col: ordinal }).catch(() => null);
      if (!full || full.unavailable || full.value == null)
        throw new Error(`The full value of ${name} in row ${row + 1} is no longer available, so the change cannot be checked against the server. Undo it, or re-run the query and make it again.`);
      bytes += staging.setWhole(row, ordinal, full.isBinary ? hexLiteral(base64ToBytes(full.value)) : full.value);
      refuseTooMany(bytes);
    }
  }
}

/** Duplicate (the button and Ctrl+D): copies rows into new ones, returns their indexes and says what was left out. */
export function duplicateRows(staging: GridStaging, refs: RowRef[]): number[] {
  const made = staging.duplicateRows(refs, MAX_DUPLICATE_BYTES);
  if (staging.duplicateCut) toast("info", `Duplicated the first ${plural(made.length, "row")}. More would be too large for one Apply.`);
  else if (refs.length > made.length && made.length === MAX_DUPLICATE) toast("info", `Duplicated the first ${MAX_DUPLICATE.toLocaleString("en-US")} rows.`);
  const n = made.length ? staging.notCopied : 0;
  if (n) toast("warn", `Not copied: ${n === 1 ? "1 value" : `${n.toLocaleString("en-US")} values`} that the grid holds only shortened. ${made.length === 1 ? "The new row has" : "The new rows have"} NULL or the column's default there.`);
  return made;
}

const pendingTokenReads = new Map<GridStaging, Promise<void>>();

/**
 * Reads the version token of every edited or deleted row that has none yet, checking that the displayed values still
 * hold on the server. A row that no longer matches is marked as changed on the server (it cannot be edited until the
 * query is re-run), so a stale grid never overwrites someone else's change.
 */
export async function ensureTokens(executionId: string, staging: GridStaging): Promise<void> {
  const running = pendingTokenReads.get(staging);
  if (running) return running.then(() => ensureTokens(executionId, staging));
  const sessionId = sessionOf(executionId);
  const resultIndex = indexOf(executionId, staging);
  if (!sessionId) return;
  // Also when every value is held already: an earlier try or the cell viewer read them.
  const toRead = staging.wholeToRead();
  refuseTooMany(staging.wholeBytes);
  if (!toRead.length && !staging.needsTokens) return;
  if (resultIndex < 0) throw new Error(CLOSED);
  const p = readTokens(sessionId, executionId, staging, resultIndex).finally(() => pendingTokenReads.delete(staging));
  pendingTokenReads.set(staging, p);
  return p;
}

async function readTokens(sessionId: string, executionId: string, staging: GridStaging, resultIndex: number): Promise<void> {
  await readWhole(executionId, staging, resultIndex);
  const need = staging.rowsNeedingTokens();
  if (!need.length) return;
  refuseTooMany(bytesOf(need.map((n) => n.expect)));
  const r = await rpc("data.rowTokens", {
    sessionId, executionId, resultIndex, keys: need.map((n) => staging.keyOf(n.row)), expect: need.map((n) => n.expect),
  });
  staging.setTokens(need.map((n) => n.row), r.tokens);
  const lost = r.tokens.filter((t) => t == null).length;
  if (lost) toast("warn", `${lost} edited row${lost === 1 ? " has" : "s have"} changed on the server since the query ran. Re-run the query to edit ${lost === 1 ? "it" : "them"}.`);
}

/** The result set a staging edits; -1 once its execution was disposed (never a guess: a patch must not reach another set). */
function indexOf(executionId: string, staging: GridStaging): number {
  for (const [k, s] of stagings) if (s === staging && k.startsWith(`${executionId}:`)) return Number(k.slice(executionId.length + 1));
  return -1;
}

const CLOSED = "These results were closed. Re-run the query to edit them.";

/** One pending token read per staging: an edit in another result set never cancels this one's. */
const tokenTimers = new WeakMap<GridStaging, ReturnType<typeof setTimeout>>();

/** Token reads after edits are batched (a paste of 500 cells is one roundtrip). */
export function scheduleTokens(executionId: string, staging: GridStaging) {
  clearTimeout(tokenTimers.get(staging));
  tokenTimers.set(staging, setTimeout(() => {
    tokenTimers.delete(staging);
    // Closing the tab stops the read: nobody is left to tell.
    void ensureTokens(executionId, staging).catch((e) => { if (sessionOf(executionId)) toast("error", (e as Error).message); });
  }, 300));
}

/**
 * Review SQL: shows the statements Apply would run (values as literals, read-only) and asks first. Resolves with the
 * patch that was shown when the user chose Apply (Apply sends exactly that one), or null.
 *
 * On a Production connection the preview also says which confirmation the server's guard asks for (§13 rule 7). The
 * dialog then shows the target with the SQL, and its Apply is that confirmation, so the user is asked once, not twice.
 * The server still refuses the patch without the flag; anything it asks beyond what was shown still opens the guard dialog.
 *
 * `onReading(true)` right before the SQL is read from the server and `onReading(false)` once it arrived (or failed):
 * the caller's "Preparing the SQL…" covers that read only, never a dialog (neither the rows-changed confirm before it
 * nor the review after it).
 *
 * `force`: the patch that overwrites conflicting rows (the conflict dialog's "Overwrite with my values"). Its WHERE
 * differs from the reviewed one, so on Prod and staging it is shown again, and on Prod that review is its one
 * confirmation too.
 */
export async function reviewChanges(tabId: string, executionId: string, staging: GridStaging, onReading?: (reading: boolean) => void, force = false): Promise<GridPatchParams | null> {
  const patch = await preparePatch(executionId, staging, force);
  if (!patch) return null;
  try {
    let preview;
    onReading?.(true);
    try {
      preview = await rpc("data.previewPatch", patch);
    } finally {
      onReading?.(false);
    }
    const guard = preview.guard ?? undefined;
    const apply = await ask<boolean>((resolve) => ({ kind: "gridPreview", title: titleOf(staging, patch), sql: preview.sql, notes: preview.notes.map(escapeForDisplay), engine: engineOf(tabId), guard, resolve }));
    if (!apply) return null;
    if (guard?.reason === "destructive") patch.confirmedDestructive = true;
    else if (guard?.reason === "prodWrite") patch.confirmedProd = true;
    return patch;
  } catch (e) {
    toast("error", (e as Error).message);
    return null;
  }
}

/**
 * The review's header, counted from the patch it shows (an edit staged while the SQL was read is not in it). Server
 * names are escaped (PT9-2): no bidi override or line separator reaches the dialog.
 */
function titleOf(s: GridStaging, p: GridPatchParams) {
  return `Changes to ${escapeForDisplay(`${s.edit.schema}.${s.edit.table}`)}: ${p.updates.length} updated, ${p.inserts.length} new, ${p.deletes.length} deleted`;
}

function engineOf(tabId: string): Engine {
  const t = useTabs.getState().tabs[tabId];
  return knownEngine(useProfiles.getState().byId(t?.profileId)?.engine);
}

async function preparePatch(executionId: string, staging: GridStaging, force: boolean): Promise<GridPatchParams | null> {
  // A commit whose outcome is unknown may have written these rows: sending them again could insert them twice (H5).
  if (staging.outcomeUnknown) {
    toast("error", staging.outcomeUnknown);
    return null;
  }
  const problems = staging.problems();
  if (problems.length) {
    toast("error", `Fix ${problems.length === 1 ? "this value" : `${problems.length} values`} first: ${problems.slice(0, 3).join("; ")}${problems.length > 3 ? "…" : ""}`);
    return null;
  }
  const sessionId = sessionOf(executionId);
  if (!sessionId) {
    toast("error", "The tab's session is closed. Re-run the query.");
    return null;
  }
  if (indexOf(executionId, staging) < 0) {
    toast("error", CLOSED);
    return null;
  }
  if (!force) {
    try {
      await ensureTokens(executionId, staging);
    } catch (e) {
      toast("error", (e as Error).message);
      return null;
    }
    const stale = [...staging.conflicted.keys()].filter((r) => staging.edits.has(r) || staging.deleted.has(r));
    if (stale.length) {
      const drop = await ask<boolean>((resolve) => ({
        kind: "confirm", title: "Rows changed on the server",
        body: `${stale.length} row${stale.length === 1 ? "" : "s"} you edited changed on the server after the query ran. Apply the other changes and drop the edits of ${stale.length === 1 ? "that row" : "those rows"}? (Re-run the query to see the current values.)`,
        ok: "Drop those edits", resolve,
      }));
      if (!drop) return null;
      staging.dropRows(stale);
      if (!staging.hasChanges) return null;
    }
  }
  const patch = staging.buildPatch(sessionId, executionId, indexOf(executionId, staging), force);
  try {
    refuseTooMany(bytesOf([...patch.updates.flatMap((u) => [u.changes, u.original]), ...patch.inserts.map((i) => i.values), ...patch.deletes.map((d) => d.original)]));
  } catch (e) {
    toast("error", (e as Error).message);
    return null;
  }
  return patch;
}

/** The Apply in flight per staging (H6): a second Ctrl+S, a key repeat or the button joins it instead of writing again. */
const applying = new WeakMap<GridStaging, Promise<boolean>>();

/** Review SQL (the ⋯ menu off Prod and staging): show the SQL first, as Prod always does. */
export interface ReviewFirst {
  /** See `reviewChanges`: true right before the SQL is read, false once it arrived or failed. */
  onReading?: (reading: boolean) => void;
}

/**
 * Apply (Ctrl+S in the grid). Prod and staging show the preview first; on Prod that one dialog is also the guard's
 * confirmation. `review`: show the preview first anywhere (Review SQL). The review runs inside this Apply, so a Ctrl+S
 * pressed meanwhile joins it: a patch the review showed is never sent after another Apply wrote the same rows.
 */
export function applyChanges(tabId: string, executionId: string, staging: GridStaging, force = false, review?: ReviewFirst): Promise<boolean> {
  const running = applying.get(staging);
  if (running) return running;
  // The edit bar shows "Applying…" and locks its buttons for an Apply started anywhere (button, Ctrl+S, prompts).
  staging.setBusy(true);
  const p = applyOnce(tabId, executionId, staging, force, review).finally(() => {
    applying.delete(staging);
    staging.setBusy(false);
  });
  applying.set(staging, p);
  return p;
}

async function applyOnce(tabId: string, executionId: string, staging: GridStaging, force = false, review?: ReviewFirst): Promise<boolean> {
  if (!staging.hasChanges) return true;
  const t = useTabs.getState().tabs[tabId];
  // Prod and staging show the SQL before writing (Apply and Ctrl+S alike); the sidecar's ProdWrite guard still decides.
  const env = useProfiles.getState().byId(t?.profileId)?.environment;
  const reviewFirst = env === "prod" || env === "staging";
  // What the review showed is what is written: the patch is not built again after it (its confirmation covers that one).
  // An overwrite (force) is reviewed on Prod and staging too: the review is its one Prod confirmation, never the
  // target-only guard dialog without the SQL. Off those, it is written as the conflict dialog's choice asked.
  const patch = reviewFirst || (review && !force) ? await reviewChanges(tabId, executionId, staging, review?.onReading, force) : await preparePatch(executionId, staging, force);
  if (!patch) return false;
  let result: GridApplyResult | undefined;
  for (let round = 0; round < 3; round++) {
    try {
      result = await rpc("data.applyPatch", patch);
    } catch (e) {
      const code = e instanceof RpcError ? e.appCode : undefined;
      const message = (e as Error).message;
      // The COMMIT was cut short: the rows may be in the table. Applying the same staging again is refused until a re-run.
      if (code === "outcomeUnknown") staging.outcomeUnknown = message;
      toast(code === "cancelled" ? "warn" : "error", code && DIRECT.has(code) ? message : `Could not apply: ${message}`);
      return false;
    }
    if (!result.blocked) break;
    if (!(await ask<boolean>((resolve) => ({ kind: "guard", block: result!.blocked!, resolve })))) return false;
    if (result.blocked.reason === "destructive") patch.confirmedDestructive = true;
    else patch.confirmedProd = true;
    result = undefined;
  }
  if (!result) return false;
  if (result.ok) {
    staging.commit(patch, result);
    const n = result.appliedUpdates + result.appliedInserts + result.appliedDeletes;
    toast("success", `${n} row${n === 1 ? "" : "s"} written to ${staging.edit.schema}.${staging.edit.table}.`);
    executionData.get(executionId)?.notify();
    return true;
  }
  return handleFailure(tabId, executionId, staging, result.conflicts ?? [], result.error ?? "Nothing was written.");
}

/** Errors whose message says it all (no "Could not apply:" in front). */
const DIRECT = new Set(["resultClosed", "schemaChanged", "databaseChanged", "cancelled", "outcomeUnknown"]);

async function handleFailure(tabId: string, executionId: string, staging: GridStaging, conflicts: GridConflictRow[], error: string): Promise<boolean> {
  const errors = conflicts.filter((c) => c.reason === "error");
  if (errors.length) {
    const c = errors[0];
    toast("error", `${c.insert ? `New row ${c.rowIndex + 1}` : `Row ${c.rowIndex + 1}`}: ${c.message ?? error} Nothing was written.`);
    return false;
  }
  const choice = await ask<"overwrite" | "discard" | "cancel">((resolve) => ({ kind: "gridConflicts", conflicts, staging, resolve }));
  const changedRows = conflicts.map((c) => c.rowIndex);
  // Still inside the first Apply's in-flight guard: the retry runs directly.
  if (choice === "discard") {
    staging.dropRows(changedRows);
    staging.markConflicts(changedRows);
    return staging.hasChanges ? applyOnce(tabId, executionId, staging) : false;
  }
  if (choice === "overwrite") {
    // Rows deleted on the server cannot be overwritten; their edits are dropped first.
    const gone = conflicts.filter((c) => c.reason === "deletedOnServer").map((c) => c.rowIndex);
    if (gone.length) staging.dropRows(gone);
    return staging.hasChanges ? applyOnce(tabId, executionId, staging, true) : false;
  }
  return false;
}

/** Tab close / re-run with staged grid changes: Apply, Discard or Cancel (like open transactions, §6 rule 5). */
export async function resolvePendingEdits(tabId: string): Promise<boolean> {
  const t = useTabs.getState().tabs[tabId];
  if (!t) return true;
  const pending = pendingIn(t.executions);
  if (!pending.length) return true;
  const c = pending.reduce((a, s) => ({ u: a.u + s.counts.updates, i: a.i + s.counts.inserts, d: a.d + s.counts.deletes }), { u: 0, i: 0, d: 0 });
  const choice = await ask<"apply" | "discard" | "cancel">((resolve) => ({ kind: "gridPending", tabId, summary: `${c.u} updated, ${c.i} new and ${c.d} deleted row(s) are staged in the grid and not written yet.`, resolve }));
  if (choice === "cancel") return false;
  if (choice === "discard") {
    for (const s of pending) s.discardAll();
    return true;
  }
  for (const [key, s] of stagings) {
    if (!pending.includes(s)) continue;
    const executionId = key.slice(0, key.lastIndexOf(":"));
    if (!(await applyChanges(tabId, executionId, s))) return false;
  }
  return true;
}
