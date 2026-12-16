// The objects a name slot lists, found without looking at every one of them (§9, §14 #4b, #4f): a schema of 100,000
// objects ranks its 500 best for each key typed from sorted names instead of building and sorting 100,000 candidates.
import type { ObjectKind, SnapObject } from "../../ipc/contract";
import type { SchemaIndex } from "./types";
import { sameSchema } from "./schemaIndex";
import { typoNames } from "./typo";
import { humpMatch, MATCH_HUMP, MATCH_PREFIX, MATCH_SUBSTRING } from "./rank";

/** Which objects a slot lists and how it names them. The functions must depend on the index and `id` alone. */
export interface NameSlot {
  /** Names the slot for the cache: the same id gives the same list for one index. */
  id: string;
  kinds: ReadonlySet<ObjectKind>;
  /** Only this schema's objects, named bare (`sales.|`); undefined lists every schema's. */
  schema?: string;
  /** The object is named without its schema (always, when `schema` is given). */
  unqualified(o: SnapObject): boolean;
  /** The rank group (rank.ts RankKey.group), a small number. */
  group(o: SnapObject): number;
}

export interface NameHit { obj: SnapObject; match: number }

/** Fewer objects than this are looked at one by one (complete.ts): building the sorted names costs more than it saves. */
export const NAME_INDEX_MIN = 2_000;

/** Sorted names kept per index: the FROM and DML lists, procedures, and the last schemas typed. */
const MAX_LISTS = 8;

/** By the index's map of ids, which a copy keeps: an index whose objects got their details (store/objectDetails.ts) has the same names. */
const LISTS = new WeakMap<SchemaIndex["byId"], Map<string, NameList>>();

/**
 * The `limit` best objects of a slot for the typed word, in no order but with equal names in the index's order: what
 * ranking every object of the slot by rank.ts (match, group, usage, length beyond the word, label) would keep.
 */
export function bestNames(idx: SchemaIndex, slot: NameSlot, prefix: string, usage: ReadonlyMap<string, number> | undefined, limit: number): NameHit[] {
  return nameList(idx, slot).best(prefix, usage, limit);
}

/** At most `limit` objects of a slot whose label or name is one typo away from the word (lower case; typo.ts). */
export function typoHits(idx: SchemaIndex, slot: NameSlot, word: string, limit: number): SnapObject[] {
  return nameList(idx, slot).typos(word, limit);
}

/** Builds a slot's sorted names ahead of the first key typed (100,000 objects: about 100 ms). */
export function nameList(idx: SchemaIndex, slot: NameSlot): NameList {
  let lists = LISTS.get(idx.byId);
  if (!lists) LISTS.set(idx.byId, (lists = new Map()));
  const key = slot.schema === undefined ? slot.id : `${slot.id}\u001f${slot.schema}`;
  let l = lists.get(key);
  if (l) return l;
  if (lists.size >= MAX_LISTS) lists.delete(lists.keys().next().value!);
  lists.set(key, (l = new NameList(idx, slot)));
  return l;
}

/** A position take() has added (`marks`): the stages are 1 to 3. */
const DONE = 255;

class NameList {
  /** The objects by the lower-case label the list shows (the name, or `schema.name`), equal labels in the index's order. */
  private readonly objs: SnapObject[] = [];
  private readonly labels: string[];
  /** The lower-case names, by the same positions (the label itself where that is the name). */
  private readonly names: string[];
  private readonly groups: Uint8Array;
  private readonly maxGroup: number;
  /** Which characters each label holds (charsOf): passes over most names a word is not in. */
  private readonly chars: Uint32Array;
  /** Positions by lower-case name, where the labels are not the names. */
  private readonly byName: Uint32Array | null;
  /** The labels in one string, and where each starts: one search finds every label that holds a word. */
  private readonly text: string;
  private readonly starts: Uint32Array;

  constructor(idx: SchemaIndex, slot: NameSlot) {
    const rows: { o: SnapObject; name: string; label: string }[] = [];
    let qualified = false;
    for (const o of idx.objects) {
      if (!slot.kinds.has(o.kind) || (slot.schema !== undefined && !sameSchema(idx, o.schema, slot.schema))) continue;
      const name = o.name.toLowerCase();
      const bare = slot.schema !== undefined || slot.unqualified(o);
      if (!bare) qualified = true;
      rows.push({ o, name, label: bare ? name : `${o.schema}.${o.name}`.toLowerCase() });
    }
    rows.sort((a, b) => (a.label < b.label ? -1 : a.label > b.label ? 1 : 0));
    const n = rows.length;
    this.labels = new Array(n);
    this.names = new Array(n);
    this.groups = new Uint8Array(n);
    this.chars = new Uint32Array(n);
    this.starts = new Uint32Array(n + 1);
    let at = 0;
    for (let i = 0; i < n; i++) {
      const r = rows[i];
      this.objs.push(r.o);
      this.labels[i] = r.label;
      this.names[i] = r.name;
      this.groups[i] = slot.group(r.o);
      this.chars[i] = charsOf(r.label);
      this.starts[i] = at;
      at += r.label.length + 1;
    }
    this.starts[n] = at;
    this.maxGroup = this.groups.reduce((a, b) => Math.max(a, b), 0);
    this.text = this.labels.join("\n");
    this.byName = qualified ? Uint32Array.from(this.names.keys()).sort((a, b) => (this.names[a] < this.names[b] ? -1 : this.names[a] > this.names[b] ? 1 : a - b)) : null;
  }

  best(prefix: string, usage: ReadonlyMap<string, number> | undefined, limit: number): NameHit[] {
    const n = this.objs.length;
    const out: NameHit[] = [];
    const used = usage?.size ? this.usedAt(usage) : undefined;
    const taken = new Uint8Array(n);
    if (!prefix) {
      taken.fill(1);
      this.take(taken, 1, MATCH_PREFIX, 0, used, limit, out);
      return out;
    }
    // The ranks one after another (rank.ts matchRank): a worse one is looked for only while the better ones leave room.
    const low = prefix.toLowerCase();
    this.startingWith(low, (i) => { taken[i] = 1; });
    this.take(taken, 1, MATCH_PREFIX, prefix.length, used, limit, out);
    if (out.length >= limit) return out;
    const need = charsOf(low);
    this.startingWith(low[0], (i) => {
      if (taken[i] || ((this.chars[i] & need) >>> 0) !== need) return;
      const o = this.objs[i], label = this.labels[i], name = this.names[i];
      if ((holdsInOrder(name, low) && humpMatch(prefix, o.name)) || (label !== name && holdsInOrder(label, low) && humpMatch(prefix, `${o.schema}.${o.name}`))) taken[i] = 2;
    });
    this.take(taken, 2, MATCH_HUMP, prefix.length, used, limit, out);
    if (out.length >= limit) return out;
    for (let i = 0, at = this.text.indexOf(low); at >= 0;) {
      while (this.starts[i + 1] <= at) i++;
      if (!taken[i]) taken[i] = 3;
      if (++i >= n) break;
      at = this.text.indexOf(low, this.starts[i]);
    }
    this.take(taken, 3, MATCH_SUBSTRING, prefix.length, used, limit, out);
    return out;
  }

  typos(word: string, limit: number): SnapObject[] {
    const { labels, names, byName } = this;
    const at = new Set(typoNames({ length: labels.length, at: (i) => labels[i] }, word, limit));
    if (byName) for (const i of typoNames({ length: names.length, at: (i) => names[byName[i]] }, word, limit)) at.add(byName[i]);
    return [...at].slice(0, limit).map((i) => this.objs[i]);
  }

  /** Every position whose label, or whose name, starts with `low`. */
  private startingWith(low: string, visit: (i: number) => void): void {
    const { labels, names, byName } = this;
    const starts = (s: string) => s.startsWith(low);
    const from = this.firstAt((i) => labels[i], (s) => s >= low);
    const to = this.firstAt((i) => labels[i], (s) => s >= low && !starts(s));
    for (let i = from; i < to; i++) visit(i);
    if (!byName) return;
    const nameFrom = this.firstAt((i) => names[byName[i]], (s) => s >= low);
    const nameTo = this.firstAt((i) => names[byName[i]], (s) => s >= low && !starts(s));
    for (let i = nameFrom; i < nameTo; i++) visit(byName[i]);
  }

  /** The first place of a sorted list whose text passes `test` (every later one does too), or its length. */
  private firstAt(at: (i: number) => string, test: (s: string) => boolean): number {
    let lo = 0, hi = this.objs.length;
    while (lo < hi) { const mid = (lo + hi) >> 1; if (test(at(mid))) hi = mid; else lo = mid + 1; }
    return lo;
  }

  /**
   * Adds the best of the positions marked `stage` until `out` holds `limit`: by group, usage, the length the name has
   * beyond the word (`typed` characters; none without a word), then position, which is the label's order.
   */
  private take(marks: Uint8Array, stage: number, match: number, typed: number, used: ReadonlyMap<number, number> | undefined, limit: number, out: NameHit[]): void {
    const room = limit - out.length;
    const n = this.objs.length;
    // One bucket per group and length (both small), the positions in each in order: no sort of the thousands that match.
    const width = typed ? 1_000 : 1;
    const bucket = (i: number) => this.groups[i] * width + (typed ? Math.min(999, Math.max(0, this.objs[i].name.length - typed)) : 0);
    const kept: { i: number; g: number; u: number; b: number }[] = [];
    if (used) {
      for (const [i, u] of used) {
        if (marks[i] !== stage) continue;
        marks[i] = DONE;
        kept.push({ i, g: this.groups[i], u, b: bucket(i) });
      }
    }
    const left = new Uint32Array((this.maxGroup + 1) * width);
    for (let i = 0; i < n; i++) if (marks[i] === stage) left[bucket(i)]++;
    // A used object goes before the unused ones of its group, so `room` of these are enough for every group.
    let open = 0;
    for (let g = 0; g <= this.maxGroup; g++) {
      let more = room;
      for (let b = g * width; b < (g + 1) * width; b++) {
        left[b] = Math.min(more, left[b]);
        more -= left[b];
        open += left[b];
      }
    }
    for (let i = 0; i < n && open > 0; i++) {
      if (marks[i] !== stage) continue;
      const b = bucket(i);
      if (left[b] === 0) continue;
      left[b]--;
      open--;
      kept.push({ i, g: this.groups[i], u: 0, b });
    }
    kept.sort((x, y) => x.g - y.g || y.u - x.u || x.b - y.b || x.i - y.i);
    for (const k of kept.slice(0, room)) out.push({ obj: this.objs[k.i], match });
  }

  /** Positions of the objects accepted before, with how much (the highest of their names' scores, as complete.ts counts). */
  private usedAt(usage: ReadonlyMap<string, number>): Map<number, number> {
    const out = new Map<number, number>();
    const add = (i: number, u: number) => {
      const c = Math.max(0, Math.min(999_999, Math.floor(u)));
      if (c > (out.get(i) ?? 0)) out.set(i, c);
    };
    const each = (at: (i: number) => string, key: string, visit: (i: number) => void) => {
      for (let i = this.firstAt(at, (s) => s >= key); i < this.objs.length && at(i) === key; i++) visit(i);
    };
    const byName = this.byName;
    const named = (name: string, visit: (i: number) => void) =>
      byName ? each((i) => this.names[byName[i]], name, (i) => visit(byName[i])) : each((i) => this.labels[i], name, visit);
    for (const [key, u] of usage) {
      named(key, (i) => add(i, u));
      // `schema.name`, whatever the list shows; either part may hold a dot of its own.
      for (let dot = key.indexOf("."); dot >= 0; dot = key.indexOf(".", dot + 1)) {
        named(key.slice(dot + 1), (i) => { if (this.objs[i].schema.toLowerCase() === key.slice(0, dot)) add(i, u); });
      }
    }
    return out;
  }
}

/** One of 32 bits per character, shared by those equal in their last five bits: a text without a word's bits does not hold the word. */
function charsOf(text: string): number {
  let bits = 0;
  for (let i = 0; i < text.length; i++) bits |= 1 << (text.charCodeAt(i) & 31);
  return bits >>> 0;
}

/** `word`'s characters in `name` in their order: what a camel-hump match needs at least, for a fraction of its cost. */
function holdsInOrder(name: string, word: string): boolean {
  for (let i = 0, at = -1; i < word.length; i++) {
    at = name.indexOf(word[i], at + 1);
    if (at < 0) return false;
  }
  return true;
}

const BY_KIND = new WeakMap<SchemaIndex["byId"], Map<ObjectKind, SnapObject[]>>();

/** The index's objects of one kind, in its order, found once per index: a list of functions need not pass 90,000 tables. */
export function objectsOfKind(idx: SchemaIndex, kind: ObjectKind): readonly SnapObject[] {
  let m = BY_KIND.get(idx.byId);
  if (!m) {
    m = new Map();
    for (const o of idx.objects) {
      const list = m.get(o.kind);
      if (list) list.push(o); else m.set(o.kind, [o]);
    }
    BY_KIND.set(idx.byId, m);
  }
  return m.get(kind) ?? [];
}
