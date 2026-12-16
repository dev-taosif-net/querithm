// Columns by the first letters of their names in a schema sent by name (completion Phase 2 slice 4): the sidecar has them
// all (meta.columns). Completion asks on a keystroke and never waits: it gets what is known, and the open lists are built
// again when an answer arrives (providers.ts).
import type { SnapColumn, SnapObject } from "../ipc/contract";
import { rpc } from "../ipc/client";
import { withTimeLimit } from "../ipc/timeLimit";
import type { ColumnHit, ColumnQuery, SchemaIndex } from "../editor/completion/types";
import { sessionParam, useSnapshots } from "./snapshots";

/** The longest one request is waited for (CLAUDE §4); after a failed one, the same question waits this long. */
export const SEARCH_WAIT_MS = 15_000;
export const SEARCH_RETRY_MS = 10_000;
/** What the sidecar answers at most (MetadataService.Columns): an answer that long is not all there is. */
const LIMIT = 200;
/** Answers kept per schema, and requests at a time: an older question is dropped for the newest. */
const MAX_HELD = 100;

interface Held { hits?: readonly ColumnHit[]; whole: boolean; failedAt?: number }
interface Searches { held: Map<string, Held>; running: boolean; asking?: string; next?: { query: ColumnQuery; key: string } }

/** Per schema, by the index's map of ids: a changed schema starts anew. */
const searches = new WeakMap<SchemaIndex["byId"], Searches>();
const listeners = new Set<() => void>();
/** Called when an answer arrived. */
export function onColumnsFound(cb: () => void): () => void {
  listeners.add(cb);
  return () => listeners.delete(cb);
}

const questionOf = (q: ColumnQuery) => [q.alias ?? "", (q.ids ?? []).join(","), (q.having ?? []).join("\u0001")].join("\u0002");

/** SchemaIndex.searchColumns of the entry `key`: the answer, or the best one known while it is asked; undefined for none yet. */
export function searchColumns(key: string, byId: SchemaIndex["byId"], query: ColumnQuery): readonly ColumnHit[] | undefined {
  let s = searches.get(byId);
  if (!s) searches.set(byId, (s = { held: new Map(), running: false }));
  const rest = questionOf(query), prefix = query.prefix.toLowerCase();
  let known: readonly ColumnHit[] | undefined;
  for (let n = prefix.length; n >= 0; n--) {
    const h = s.held.get(`${prefix.slice(0, n)}\u0003${rest}`);
    if (!h) continue;
    if (n === prefix.length && h.failedAt !== undefined && Date.now() - h.failedAt < SEARCH_RETRY_MS) return [];
    if (!h.hits) continue;
    const hits = n === prefix.length ? h.hits : h.hits.filter((x) => x.column.name.toLowerCase().startsWith(prefix));
    if (n === prefix.length || h.whole) return hits;
    known = hits;
    break;
  }
  const question = `${prefix}\u0003${rest}`;
  if (s.asking === question) return known;
  s.next = { query: { ...query, prefix }, key: question };
  if (!s.running) void run(key, byId, s);
  return known;
}

async function run(key: string, byId: SchemaIndex["byId"], s: Searches): Promise<void> {
  s.running = true;
  try {
    for (let ask = s.next; ask; ask = s.next) {
      s.next = undefined;
      s.asking = ask.key;
      const entry = useSnapshots.getState().entries[key];
      if (entry?.index?.byId !== byId) return; // the schema was replaced, or its connection closed
      const held: Held = { whole: false };
      try {
        const { prefix, alias, ids, having } = ask.query;
        const found = await withTimeLimit(rpc("meta.columns", {
          profileId: entry.profileId, database: entry.database, prefix, ...(alias ? { alias } : {}), ...(ids ? { ids: [...ids] } : {}), ...(having?.length ? { having: [...having] } : {}), limit: LIMIT, ...sessionParam(entry.sessionId),
        }), SEARCH_WAIT_MS, "the background service did not answer in time");
        held.hits = found.flatMap((m): ColumnHit[] => {
          const obj: SnapObject | undefined = byId.get(m.objectId), column: SnapColumn = m.column;
          return obj ? [{ obj, column, tables: m.tables, having: m.having }] : [];
        });
        held.whole = found.length < LIMIT;
      } catch {
        held.failedAt = Date.now(); // the list is there without these columns; the next word asks again
      }
      if (s.held.size >= MAX_HELD) s.held.delete(s.held.keys().next().value!);
      s.held.set(ask.key, held);
      if (held.hits) for (const cb of listeners) cb();
    }
  } finally {
    s.running = false;
    s.asking = undefined;
  }
}
