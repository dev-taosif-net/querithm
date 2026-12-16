// A large schema's objects come by name (SchemaSnapshot.namesOnly): what an editor action reads of the tables and routines
// around the cursor (hover, expand '*', pick columns, parameter hints) is read first, when it is not there yet.
import type { Dialect, SnapObject } from "../ipc/contract";
import { detailsPending } from "../ipc/snapObject";
import { resolveObjectAt } from "./completion/sqlText";
import { scan } from "./completion/scanner";
import { sqlRegionAtOffset } from "./completion/sqlRegion";
import { findObject, synonymTarget, tableHit } from "./completion/schemaIndex";
import type { SchemaIndex, TableInScope } from "./completion/types";

/** The objects the statement at `offset` names, or the name there, whose details are not read; none for a schema sent whole. */
export function pendingAt(text: string, offset: number, dialect: Dialect, schema: SchemaIndex | null): Map<SchemaIndex, Set<SnapObject>> {
  const out = new Map<SchemaIndex, Set<SnapObject>>();
  if (!schema || (!schema.details && !schema.otherDatabase)) return out;
  const add = (idx: SchemaIndex, o: SnapObject | undefined) => {
    const of = o && synonymTarget(idx, o);
    if (!of || !idx.details || !detailsPending(of)) return;
    const list = out.get(idx);
    if (list) list.add(of); else out.set(idx, new Set([of]));
  };
  const table = (t: TableInScope) => {
    if (t.isCte || t.isDerived) { for (const s of t.starSources ?? []) table(s); return; }
    const hit = tableHit(schema, t);
    if (hit) add(hit.idx, hit.obj);
  };
  const region = sqlRegionAtOffset(text, offset, dialect);
  const ctx = scan(region.text, region.offset, dialect, schema);
  for (const t of ctx.tablesInScope) table(t);
  if (ctx.insertTarget) table({ ...ctx.insertTarget, isCte: false, isDerived: false });
  if (ctx.execTarget) {
    const parts = ctx.execTarget.split(".");
    add(schema, findObject(schema, parts[parts.length - 1], parts.length > 1 ? parts[parts.length - 2] : undefined, new Set(["proc", "func", "tvf"])));
  }
  const at = resolveObjectAt(text, offset, dialect, schema);
  if (at?.object) add(at.elsewhere ?? schema, at.object);
  return out;
}

/**
 * Reads what is pending at the offsets: undefined at once where nothing is (every schema sent whole), else a promise of the
 * first error, or of undefined once all of it is read. The objects get their details in place, so the same index answers after it.
 */
export function readPending(text: string, offsets: readonly number[], dialect: Dialect, schemaAt: (offset: number) => SchemaIndex | null): Promise<string | undefined> | undefined {
  const all = new Map<SchemaIndex, Set<SnapObject>>();
  for (const at of offsets) {
    for (const [idx, objects] of pendingAt(text, at, dialect, schemaAt(at))) {
      const list = all.get(idx);
      if (list) for (const o of objects) list.add(o); else all.set(idx, objects);
    }
  }
  if (!all.size) return undefined;
  return Promise.all([...all].map(([idx, objects]) => idx.details!.load([...objects]))).then((errors) => errors.find((e) => e !== undefined));
}
