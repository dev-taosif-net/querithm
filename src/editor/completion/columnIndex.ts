// A schema's columns by name (completion Phase 2 slice 4): which tables have a column that starts with the letters typed,
// found without looking at every column of every table. One per schema, worked out ahead (slices.ts).
import type { SnapColumn, SnapObject } from "../../ipc/contract";
import { aliasReads } from "./joins";
import { fkLookup } from "./schemaIndex";
import { inSlices, smallSchema } from "./slices";
import { singulars, wordsOf } from "./joinGraph";
import type { SchemaIndex } from "./types";

/** Tables looked at between two looks at the clock (slices.ts). */
const STEP = 50;

/** A column name (lower case), the tables and views that have it, and those whose name it carries (ownWord). */
export interface ColumnName { name: string; tables: SnapObject[]; own: SnapObject[] }

const INDEXES = new WeakMap<SchemaIndex["byId"], ColumnIndex>();

/**
 * The schema's columns by name; undefined while they are still being worked out (slices.ts smallSchema: a few are at once).
 * None for a schema sent by name, whose columns the sidecar has (SchemaIndex.searchColumns).
 */
export function columnIndex(idx: SchemaIndex): ColumnIndex | undefined {
  if (idx.details) return undefined;
  const c = indexOf(idx);
  if (!c.ready && smallSchema(idx)) c.finish();
  else if (!c.ready) void c.warm(() => true);
  return c.ready ? c : undefined;
}

/** Works it out ahead, in slices; `held`: the schema is still the one in use. Resolves when it is done. */
export async function warmColumns(idx: SchemaIndex, held: () => boolean = () => true): Promise<void> {
  if (!idx.details) await indexOf(idx).warm(held);
}

function indexOf(idx: SchemaIndex): ColumnIndex {
  let c = INDEXES.get(idx.byId);
  if (!c) INDEXES.set(idx.byId, (c = new ColumnIndex(idx)));
  return c;
}

export class ColumnIndex {
  ready = false;
  /** Column names by their first two letters. */
  private readonly byStart = new Map<string, Map<string, ColumnName>>();
  /** Tables and views by the first letters of their names' words: what an alias can stand for. */
  private readonly byLetter = new Map<string, SnapObject[]>();
  private readonly run: Generator<void, void>;
  private building: Promise<void> | undefined;

  constructor(private readonly idx: SchemaIndex) { this.run = this.build(); }

  finish(): void { while (!this.ready && !this.run.next().done); }
  warm(held: () => boolean): Promise<void> {
    return (this.building ??= inSlices(this.run, held).then((done) => { if (!done) this.building = undefined; }));
  }

  private *build(): Generator<void, void> {
    let n = 0;
    for (const o of this.idx.objects) {
      if (++n % STEP === 0) yield;
      if (o.kind !== "table" && o.kind !== "view") continue;
      for (const letter of new Set(wordsOf(o.name).map((w) => w[0]))) {
        const list = this.byLetter.get(letter);
        if (list) list.push(o); else this.byLetter.set(letter, [o]);
      }
      for (const c of o.columns ?? []) {
        const name = c.name.toLowerCase(), start = name.slice(0, 2);
        let names = this.byStart.get(start);
        if (!names) this.byStart.set(start, (names = new Map()));
        let entry = names.get(name);
        if (!entry) names.set(name, (entry = { name, tables: [], own: [] }));
        entry.tables.push(o);
        if (ownWord(o, c.name)) entry.own.push(o);
      }
    }
    fkLookup(this.idx);
    this.ready = true;
  }

  /** The names that start with `prefix` (lower case), the shortest first, at most `limit`: no more of them are looked at. */
  starting(prefix: string, limit: number): ColumnName[] {
    const key = prefix.slice(0, 2);
    let names = this.sorted.get(key);
    if (!names) {
      names = [];
      if (key.length > 1) names.push(...(this.byStart.get(key)?.values() ?? []));
      else for (const [start, some] of this.byStart) if (start.startsWith(key)) names.push(...some.values());
      names.sort((a, b) => a.name.length - b.name.length || (a.name < b.name ? -1 : 1));
      this.sorted.set(key, names);
    }
    const out: ColumnName[] = [];
    for (const n of names) if (n.name.startsWith(prefix) && out.push(n) >= limit) break;
    return out;
  }
  /** The names by their first letters, the shortest first: sorted when first asked. */
  private readonly sorted = new Map<string, ColumnName[]>();

  /** The tables and views that have a column of this name (lower case). */
  tablesOf(name: string): readonly SnapObject[] { return this.byStart.get(name.slice(0, 2))?.get(name)?.tables ?? []; }

  /** The tables and views the alias can stand for, the best reading first, then the most referenced and the shortest name. */
  readAs(alias: string): readonly { obj: SnapObject; reads: number }[] {
    if (this.read?.alias === alias) return this.read.tables;
    const { byReferenced } = fkLookup(this.idx);
    const tables = (this.byLetter.get(alias[0].toLowerCase()) ?? []).flatMap((obj) => { const reads = aliasReads(alias, obj.name); return reads ? [{ obj, reads, hub: byReferenced.get(obj.id)?.length ?? 0 }] : []; });
    tables.sort((a, b) => b.reads - a.reads || b.hub - a.hub || a.obj.name.length - b.obj.name.length);
    this.read = { alias, tables };
    return tables;
  }
  /** Of the alias asked last: it stays the same while its column is typed. */
  private read?: { alias: string; tables: readonly { obj: SnapObject; reads: number }[] };
}

/** The table's column of this lower-case name. */
export const columnNamed = (o: SnapObject, name: string): SnapColumn | undefined => o.columns?.find((c) => c.name.toLowerCase() === name);

/** The column's name begins with what the table holds: `order_no` of orders, `CustomerName` of tblCustomer. */
export function ownWord(o: SnapObject, column: string): boolean {
  const w = wordsOf(column), t = wordsOf(o.name);
  return w.length > 1 && t.length > 0 && (singulars(t[0]).includes(w[0]) || singulars(t[t.length - 1]).includes(w[0]));
}
