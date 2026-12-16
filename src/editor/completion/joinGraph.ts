// How the tables of a schema link (completion Phase 2 slice 3): the declared foreign keys, the links the user declared
// ("Remember this join") and the ones the names say, all read both ways. One graph per schema index. A schema sent by name
// (SchemaIndex.details) has its foreign keys at once, and links by name between the tables read so far. Names are compared
// as identifiers, never as SQL text (CLAUDE.md §2).
import type { SnapColumn, SnapObject } from "../../ipc/contract";
import { columnCount, detailsPending } from "../../ipc/snapObject";
import { inSlices } from "./slices";
import { NAME_INDEX_MIN } from "./nameIndex";
import { fkLookup } from "./schemaIndex";
import type { SchemaIndex } from "./types";

/** `fk` declared in the database, `user` declared by the user, `name` told by the names. */
export type LinkKind = "fk" | "user" | "name";

/** One way two tables join: `child`'s columns hold the values of `parent`'s. */
export interface Link {
  kind: LinkKind;
  /** The constraint's name; "" for another link. */
  name: string;
  child: SnapObject;
  parent: SnapObject;
  /** Column pairs: the child's, the parent's. */
  pairs: readonly (readonly [string, string])[];
}

/** The one place a table's columns are read from; none while a large schema's are not read yet (snapObject.ts detailsPending). */
export const tableColumnsOf = (o: SnapObject): readonly SnapColumn[] => o.columns ?? [];

/** By the index's map of ids, which a copy keeps: an index whose objects got their details is the same schema. */
const GRAPHS = new WeakMap<SchemaIndex["byId"], JoinGraph>();

/**
 * The schema's join graph. Foreign keys answer at once. What the names say is worked out at the first question in a small
 * schema; in a large one (NAME_INDEX_MIN) a little at a time, begun when the schema arrives (store/snapshots.ts warmSoon):
 * until it is done the graph says nothing by name, and no keystroke waits for it.
 */
export function joinGraph(idx: SchemaIndex): JoinGraph {
  const g = graphOf(idx);
  g.look(idx);
  return g;
}

function graphOf(idx: SchemaIndex): JoinGraph {
  let g = GRAPHS.get(idx.byId);
  if (!g) GRAPHS.set(idx.byId, (g = new JoinGraph(idx)));
  return g;
}

/** Works the graph's names out ahead, in slices; `held`: the schema is still the one in use. Resolves when it is done. */
export async function warmJoins(idx: SchemaIndex, held: () => boolean = () => true): Promise<void> {
  fkLookup(idx);
  await graphOf(idx).warm(held);
}

export interface NameTarget { obj: SnapObject; key: string }

export class JoinGraph {
  private readonly names: NameLinks;
  private building: Promise<void> | undefined;
  private links: { fks: SchemaIndex["fks"]; from: Map<number, Link[]>; to: Map<number, Link[]> };
  private declared: { of: unknown; from: Map<number, Link[]>; to: Map<number, Link[]> } = { of: undefined, from: new Map(), to: new Map() };

  constructor(private idx: SchemaIndex) {
    this.names = new NameLinks(idx, (o) => this.keyed(o));
    this.links = { fks: idx.fks, from: new Map(), to: new Map() };
  }

  /** The index asked from: a copy of the one before, with more of a large schema's tables read. */
  look(idx: SchemaIndex): void {
    this.idx = idx;
    if (this.links.fks !== idx.fks) this.links = { fks: idx.fks, from: new Map(), to: new Map() };
    if (idx.objects.length < NAME_INDEX_MIN) this.names.finish();
    else if (!this.names.ready) void this.warm();
    this.names.take(idx);
  }

  warm(held: () => boolean = () => true): Promise<void> {
    return (this.building ??= inSlices(this.names.steps(), held).then((done) => { if (!done) this.building = undefined; }));
  }

  /** The links whose columns are this table's: a declared key, the user's, what the names say. */
  from(o: SnapObject): readonly Link[] {
    const told = this.user().from.get(o.id) ?? [], fks = this.fks(o, "from");
    const names = this.names.from.get(o.id);
    if (!told.length && !names) return fks;
    const own = new Set(told.flatMap((l) => l.pairs.map(([c]) => c)));
    return [...fks, ...told, ...(names ?? []).filter((l) => !own.has(l.pairs[0][0]))];
  }

  /** The links that point at this table. */
  to(o: SnapObject): readonly Link[] {
    const told = this.user().to.get(o.id) ?? [], fks = this.fks(o, "to"), names = this.names.to.get(o.id);
    if (!told.length && !names) return fks;
    const { from } = this.user();
    return [...fks, ...told, ...(names ?? []).filter((l) => !from.get(l.child.id)?.some((x) => x.pairs.some(([c]) => c === l.pairs[0][0])))];
  }

  /** The tables whose key a column of this name (and type, when known) holds. */
  targets(column: string, type: string | undefined): NameTarget[] {
    return this.names.ready ? this.names.of(column, type).found : [];
  }

  /** The tables of a large schema whose key must be read to say where this table's columns point. */
  waitsFor(o: SnapObject): readonly SnapObject[] {
    return [...(this.names.waits.get(o.id) ?? [])];
  }

  /** The columns a foreign key holds: their names are not asked. */
  private keyed(o: SnapObject): Set<string> {
    return new Set(this.fks(o, "from").flatMap((l) => l.pairs.map(([c]) => c)));
  }

  private fks(o: SnapObject, way: "from" | "to"): readonly Link[] {
    let l = this.links[way].get(o.id);
    if (l) return l;
    const lookup = fkLookup(this.idx);
    l = ((way === "from" ? lookup.byParent : lookup.byReferenced).get(o.id) ?? []).flatMap((fk): Link[] => {
      const child = this.idx.byId.get(fk.parent), parent = this.idx.byId.get(fk.referenced);
      // Every column pair known on both sides: SQLite's `REFERENCES customers` may arrive without the referenced column,
      // which wrote `o.customer_id = c.""` (completion audit 2026-11-25, M26).
      if (!child || !parent || !fk.columns?.length || !fk.columns.every((p) => p.parent && p.referenced)) return [];
      return [{ kind: "fk", name: fk.name, child, parent, pairs: fk.columns.map((p) => [p.parent, p.referenced] as const) }];
    });
    this.links[way].set(o.id, l);
    return l;
  }

  /** The user's links whose tables and columns the snapshot still has. */
  private user(): JoinGraph["declared"] {
    const joins = this.idx.declaredJoins?.();
    if (this.declared.of === joins) return this.declared;
    const from = new Map<number, Link[]>(), to = new Map<number, Link[]>();
    const put = (m: Map<number, Link[]>, id: number, l: Link) => { const list = m.get(id); if (list) list.push(l); else m.set(id, [l]); };
    const table = (schema: string, name: string) => this.idx.byName.get(name.toLowerCase())?.find((o) => o.schema === schema && o.name === name && (o.kind === "table" || o.kind === "view"));
    const has = (o: SnapObject, names: readonly string[]) => detailsPending(o) || names.every((n) => tableColumnsOf(o).some((c) => c.name === n));
    for (const j of joins ?? []) {
      const child = table(j.schema, j.table), parent = table(j.refSchema, j.refTable);
      if (!child || !parent || !j.columns.length || j.columns.length !== j.refColumns.length || !has(child, j.columns) || !has(parent, j.refColumns)) continue;
      const l: Link = { kind: "user", name: "", child, parent, pairs: j.columns.map((c, i) => [c, j.refColumns[i]] as const) };
      put(from, child.id, l);
      put(to, parent.id, l);
    }
    return (this.declared = { of: joins, from, to });
  }
}

/** The columns a table's links name, known also while its own are not read. */
export function linkedColumns(g: JoinGraph, o: SnapObject): string[] {
  const own = (l: Link, i: 0 | 1) => l.pairs.map((p) => p[i]);
  return [...new Set([...g.from(o).flatMap((l) => own(l, 0)), ...g.to(o).slice(0, 200).flatMap((l) => own(l, 1))])];
}

/**
 * A table that stands between two others (`user_roles`): its key is made of its links, or it holds little beside two of
 * them.
 */
export function isLinkTable(o: SnapObject, g: JoinGraph): boolean {
  const links = g.from(o).filter((l) => l.kind !== "name");
  if (links.length < 2) return false;
  const linked = new Set(links.flatMap((l) => l.pairs.map(([c]) => c)));
  if (detailsPending(o)) return columnCount(o) - linked.size <= 2;
  const cols = tableColumnsOf(o), pk = cols.filter((c) => c.pk);
  if (pk.length > 1 && pk.filter((c) => linked.has(c.name)).length > 1) return true;
  return cols.filter((c) => !linked.has(c.name) && !c.pk).length <= 2;
}

// ---- links the names say ----

/** Words that say "a key" and not of what: `customer_id`, `CustID`, `country_code`. */
const KEY_WORDS = new Set(["id", "key", "no", "nr", "num", "number", "code", "cd", "uuid", "guid"]);
/** The name ends in a key word and is not one: what a hundred thousand columns are asked before their words are split. */
function endsInKeyWord(name: string): boolean {
  if (name.length < 3) return false;
  const end = name.slice(-6).toLowerCase();
  for (const w of KEY_WORDS) if (name.length > w.length && end.endsWith(w)) return true;
  return false;
}
/** First words of table names that say nothing of what the table holds. */
const TABLE_PREFIXES = new Set(["tbl", "tb", "t", "dim", "fct", "fact", "stg", "raw", "mst"]);
/** A name that fits more tables than this says nothing. */
const MAX_TARGETS = 3;

/** A name's words, lower case: snake_case, camelCase, and capitals run together (`CustomerID`, `SLAPolicyId`). */
export function wordsOf(name: string): string[] {
  const out: string[] = [];
  let word = "";
  const push = () => { if (word) out.push(word.toLowerCase()); word = ""; };
  for (let i = 0; i < name.length; i++) {
    const c = name[i];
    const letter = c.toLowerCase() !== c.toUpperCase();
    if (!letter && !(c >= "0" && c <= "9")) { push(); continue; }
    const capital = letter && c === c.toUpperCase();
    if (capital && word) {
      const prev = name[i - 1], next = name[i + 1];
      if (prev !== prev.toUpperCase() || (next !== undefined && next !== next.toUpperCase())) push();
    }
    word += c;
  }
  push();
  return out;
}

export function singular(word: string): string {
  if (word.length < 4 || word.endsWith("ss") || word.endsWith("us") || word.endsWith("is")) return word;
  if (word.endsWith("ies")) return `${word.slice(0, -3)}y`;
  for (const end of ["sses", "xes", "ches", "shes", "zes"]) if (word.endsWith(end)) return word.slice(0, -2);
  return word.endsWith("s") ? word.slice(0, -1) : word;
}

export type TypeFamily = "number" | "text" | "uuid" | "time" | "other";
const FAMILIES: [TypeFamily, string[]][] = [
  ["uuid", ["uuid", "uniqueidentifier"]],
  ["number", ["int", "bigint", "smallint", "tinyint", "mediumint", "number", "numeric", "decimal", "serial", "bigserial", "smallserial", "uint", "ubigint", "usmallint", "utinyint", "hugeint", "float", "double", "real", "money", "year"]],
  ["text", ["char", "varchar", "nchar", "nvarchar", "text", "ntext", "string", "fixedstring", "citext", "clob", "nclob", "bpchar", "enum", "name", "sysname", "longtext", "mediumtext", "tinytext"]],
  ["time", ["date", "time", "smalldatetime"]],
];

/** What a type holds, for "can these two be equal"; undefined when it is not known. */
export function typeFamily(type: string | undefined): TypeFamily | undefined {
  if (!type) return undefined;
  let t = type.toLowerCase();
  // ClickHouse `LowCardinality(Nullable(String))`.
  for (let cut = true; cut;) {
    cut = false;
    for (const wrap of ["nullable(", "lowcardinality("]) if (t.startsWith(wrap)) { t = t.slice(wrap.length); cut = true; }
  }
  return FAMILIES.find(([, starts]) => starts.some((w) => t.startsWith(w)))?.[0] ?? "other";
}

const fits = (a: string | undefined, b: string | undefined): boolean => {
  const x = typeFamily(a), y = typeFamily(b);
  return x === undefined || y === undefined || x === y;
};

/** The columns that each tell a row of the table alone: a one-column primary key, or a one-column unique index. */
export function singleKeys(o: SnapObject): SnapColumn[] {
  const cols = tableColumnsOf(o), pk = cols.filter((c) => c.pk);
  const out = pk.length === 1 ? [pk[0]] : [];
  for (const i of o.indexes ?? []) {
    if (!i.isUnique || i.columns.length !== 1) continue;
    const c = cols.find((x) => x.name === i.columns[0]);
    if (c && !out.includes(c)) out.push(c);
  }
  return out;
}

/** Tables looked at between two looks at the clock (slices.ts). */
const STEP = 200;

interface Answer { found: NameTarget[]; waiting: SnapObject[] }
const NOTHING: Answer = { found: [], waiting: [] };

/**
 * What key-like column names refer to: another table's key by its own name (`customer_key`, `TrackId`), or a table by its
 * name's words, singular or plural, and the same kind of key (`customer_id` → customers.id, `CountryCode` → countries.code,
 * `billing_customer_id` → customers.id), the types alike. Nothing where more than three tables fit. A large schema's
 * tables come into it as their columns are read.
 */
class NameLinks {
  readonly from = new Map<number, Link[]>();
  readonly to = new Map<number, Link[]>();
  /** Per table, those whose key is not read yet that a column of it may hold. */
  readonly waits = new Map<number, Set<SnapObject>>();
  ready = false;
  /** Tables by their name's words, the last word singular, a prefix left out; and by the last word of several. */
  private readonly byEntity = new Map<string, SnapObject[]>();
  private readonly byLast = new Map<string, SnapObject[]>();
  /** Keys that say what they are the key of, by their words. */
  private readonly byKeyName = new Map<string, NameTarget[]>();
  private readonly entity = new Map<SnapObject, string>();
  private readonly read = new Set<SnapObject>();
  /** Tables with a column named by these words, none of whose tables has such a key (yet). */
  private readonly open = new Map<string, Set<SnapObject>>();
  private seen: SchemaIndex;
  private readonly run: Generator<void, void>;

  constructor(private readonly idx: SchemaIndex, private readonly keyed: (o: SnapObject) => ReadonlySet<string>) {
    this.seen = idx;
    this.run = this.build();
  }

  /** One build, whoever runs it: a slice at a time, or the rest at once (finish). */
  steps(): Generator<void, void> { return this.run; }
  finish(): void { while (!this.ready && !this.run.next().done); }

  private *build(): Generator<void, void> {
    const tables: { o: SnapObject; words: string[] }[] = [];
    const firstWords = new Map<string, number>(), alone = new Set<string>();
    let n = 0;
    for (const o of this.idx.objects) {
      if (++n % STEP === 0) yield;
      if (o.kind !== "table") continue;
      let words = wordsOf(o.name);
      if (words.length > 1 && TABLE_PREFIXES.has(words[0])) words = words.slice(1);
      // `tblcustomers`, all in lower case: one word, the prefix glued to it.
      else if (words.length === 1 && words[0].length > 5 && words[0].startsWith("tbl")) words = [words[0].slice(3)];
      if (!words.length) continue;
      words[words.length - 1] = singular(words[words.length - 1]);
      tables.push({ o, words });
      if (words.length === 1) alone.add(words[0]);
      else firstWords.set(words[0], (firstWords.get(words[0]) ?? 0) + 1);
    }
    for (const { o, words } of tables) {
      if (++n % STEP === 0) yield;
      // A word many tables start with that is no table itself (`wp_posts`, `wp_users`): the application's prefix.
      const own = words.length > 1 && (firstWords.get(words[0]) ?? 0) >= 3 && !alone.has(words[0]) ? words.slice(1) : words;
      const key = own.join(" ");
      this.entity.set(o, key);
      push(this.byEntity, key, o);
      if (own.length > 1) push(this.byLast, own[own.length - 1], o);
    }
    const known = this.idx.objects.filter((o) => (o.kind === "table" || o.kind === "view") && o.columns?.length);
    for (const o of known) { if (++n % STEP === 0) yield; this.addKeys(o); }
    for (const o of known) { if (++n % STEP === 0) yield; this.link(o); }
    this.ready = true;
  }

  /** Takes in the tables read since the last look: a copy of the index says there may be some (store/objectDetails.ts). */
  take(idx: SchemaIndex): void {
    if (!this.ready || idx === this.seen) return;
    this.seen = idx;
    if (!idx.details) return;
    const again = new Set<SnapObject>();
    for (const o of idx.objects) {
      if (!o.columns?.length || this.read.has(o) || (o.kind !== "table" && o.kind !== "view")) continue;
      for (const words of this.addKeys(o)) for (const x of this.open.get(words) ?? []) again.add(x);
      for (const [id, targets] of this.waits) if (targets.has(o)) { const x = idx.byId.get(id); if (x) again.add(x); }
      again.add(o);
    }
    for (const o of again) this.link(o);
  }

  /** Adds a table's keys; the words of those that name what they are the key of. */
  private addKeys(o: SnapObject): string[] {
    this.read.add(o);
    if (o.kind !== "table") return [];
    const out: string[] = [];
    for (const key of singleKeys(o)) {
      const words = wordsOf(key.name);
      if (words.length < 2) continue;
      push(this.byKeyName, words.join(" "), { obj: o, key: key.name });
      out.push(words.join(" "));
    }
    return out;
  }

  /** The links of a table's columns, in place of what was known of them. */
  private link(o: SnapObject): void {
    for (const l of this.from.get(o.id) ?? []) {
      const rest = this.to.get(l.parent.id)!.filter((x) => x !== l);
      if (rest.length) this.to.set(l.parent.id, rest); else this.to.delete(l.parent.id);
    }
    this.from.delete(o.id);
    this.waits.delete(o.id);
    let keyed: ReadonlySet<string> | undefined;
    for (const c of tableColumnsOf(o)) {
      if (!endsInKeyWord(c.name) || (keyed ??= this.keyed(o)).has(c.name)) continue;
      const { found, waiting } = this.of(c.name, c.type, o);
      for (const t of found) {
        const l: Link = { kind: "name", name: "", child: o, parent: t.obj, pairs: [[c.name, t.key]] };
        pushId(this.from, o.id, l);
        pushId(this.to, t.obj.id, l);
      }
      if (!waiting.length && (found.length || !this.idx.details)) continue;
      const words = wordsOf(c.name).join(" ");
      let open = this.open.get(words);
      if (!open) this.open.set(words, (open = new Set()));
      open.add(o);
      if (!waiting.length) continue;
      let w = this.waits.get(o.id);
      if (!w) this.waits.set(o.id, (w = new Set()));
      for (const x of waiting) w.add(x);
    }
  }

  /** The tables whose key a column of this name (and type, when known) holds; `holder`: the table it is in. */
  of(column: string, type: string | undefined, holder?: SnapObject): Answer {
    if (!endsInKeyWord(column)) return NOTHING;
    const w = wordsOf(column);
    const last = w[w.length - 1];
    if (w.length < 2 || !KEY_WORDS.has(last)) return NOTHING;
    const what = w.slice(0, -1);
    const typeOf = (t: NameTarget) => tableColumnsOf(t.obj).find((c) => c.name === t.key)?.type;
    // The name of another table's key, as it is.
    const named = (this.byKeyName.get(w.join(" ")) ?? []).filter((t) => !(t.obj === holder && t.key === column) && fits(type, typeOf(t)));
    if (named.length) {
      const own = named.filter((t) => this.entity.get(t.obj) === what.join(" "));
      const found = own.length ? own : named;
      return found.length <= MAX_TARGETS ? { found, waiting: [] } : NOTHING;
    }
    // `parent_id`, `parent_category_id`: the table's own key.
    if (holder && w[0] === "parent") {
      const key = singleKeys(holder)[0];
      if (key && key.name !== column && fits(type, key.type)) return { found: [{ obj: holder, key: key.name }], waiting: [] };
    }
    const keys = (objects: readonly SnapObject[]): Answer | undefined => {
      const found: NameTarget[] = [], waiting: SnapObject[] = [];
      for (const obj of objects.length > 50 ? [] : objects) {
        if (detailsPending(obj)) { waiting.push(obj); continue; }
        for (const key of singleKeys(obj)) {
          const words = wordsOf(key.name);
          if (obj === holder && key.name === column) continue;
          if (words[words.length - 1] === last && (words.length === 1 || words.slice(0, -1).join(" ") === this.entity.get(obj)) && fits(type, key.type)) found.push({ obj, key: key.name });
        }
      }
      if (!found.length && !waiting.length) return undefined;
      return found.length + waiting.length <= MAX_TARGETS ? { found, waiting } : NOTHING;
    };
    // The longest end of what stands before the key word that names a table: `billing_customer_id` → customers.
    what[what.length - 1] = singular(what[what.length - 1]);
    for (let from = 0; from < what.length; from++) {
      const hit = keys(this.byEntity.get(what.slice(from).join(" ")) ?? []);
      if (hit) return hit;
    }
    // `shipping_address_id` → customer_addresses, when that is the only table of addresses.
    const only = keys(this.byLast.get(what[what.length - 1]) ?? []);
    return only && only.found.length + only.waiting.length === 1 ? only : NOTHING;
  }
}

function push<T>(m: Map<string, T[]>, key: string, value: T): void {
  const list = m.get(key);
  if (list) list.push(value); else m.set(key, [value]);
}
function pushId(m: Map<number, Link[]>, id: number, l: Link): void {
  const list = m.get(id);
  if (list) list.push(l); else m.set(id, [l]);
}
