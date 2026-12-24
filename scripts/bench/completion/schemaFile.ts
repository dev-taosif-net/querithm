// The benchmark's schemas: schemas/common.txt (78 tables every engine starts from) and one file per engine, which says how
// the names are spelled there and adds the engine's own tables. Read into the SchemaSnapshot both tiers complete from.
import type { Engine, SchemaSnapshot, SnapColumn, SnapFk, SnapObject, SnapParam } from "../../../src/ipc/contract";

/** A schema as the files give it. */
export interface BenchSchema {
  engine: Engine;
  snapshot: SchemaSnapshot;
  /** Oracle: the signed-in user's schema. */
  loginSchema: string | null;
}

/** The text between top-level commas: `a text(20), m map<text, int>, key(b, c)` → three parts. Quotes keep theirs. */
export function splitTop(s: string): string[] {
  const out: string[] = [];
  let depth = 0, angles = 0, quote = "", from = 0;
  for (let i = 0; i < s.length; i++) {
    const c = s[i];
    if (quote) { if (c === quote) quote = ""; continue; }
    if (c === '"' || c === "`") quote = c;
    else if (c === "(") depth++;
    else if (c === ")") depth--;
    else if (c === "<") { depth++; angles++; }
    else if (c === ">" && angles > 0) { depth--; angles--; } // else the end of an arrow
    else if (c === "," && depth === 0) { out.push(s.slice(from, i).trim()); from = i + 1; }
  }
  out.push(s.slice(from).trim());
  return out.filter((x) => x !== "");
}

/** The words of a declaration, a quoted name, `type(a, b)` or `map<a, b>` being one. */
function words(s: string): string[] {
  const out: string[] = [];
  let depth = 0, angles = 0, quote = "", cur = "";
  for (const c of s) {
    if (quote) { cur += c; if (c === quote) quote = ""; continue; }
    if (c === '"' || c === "`") { quote = c; cur += c; continue; }
    if (c === "(") depth++;
    if (c === ")") depth--;
    if (c === "<") { depth++; angles++; }
    if (c === ">" && angles > 0) { depth--; angles--; }
    if (c === " " && depth === 0) { if (cur) out.push(cur); cur = ""; } else cur += c;
  }
  if (cur) out.push(cur);
  return out;
}

/** The name a part of a dotted, possibly quoted path stands for. */
const bare = (s: string): string => (s.length > 1 && (s[0] === '"' || s[0] === "`") && s.endsWith(s[0]) ? s.slice(1, -1) : s);
/** `Sales."Order Details"` → [Sales, Order Details]. */
function path(s: string): string[] {
  const out: string[] = [];
  let quote = "", cur = "";
  for (const c of s) {
    if (quote) { cur += c; if (c === quote) quote = ""; } else if (c === '"' || c === "`") { quote = c; cur += c; } else if (c === ".") { out.push(bare(cur)); cur = ""; } else cur += c;
  }
  out.push(bare(cur));
  return out;
}

const pascal = (s: string): string => s.split("_").map((w) => w.charAt(0).toUpperCase() + w.slice(1)).join("");

/** The type a column has when the file gives none (the rule at the top of common.txt). */
function typeByName(name: string): string {
  const n = name.toLowerCase();
  if (n === "id" || n.endsWith("_id")) return "bigint";
  if (n.endsWith("_at")) return "timestamp";
  if (n.endsWith("_date") || n.endsWith("_on")) return "date";
  if (n.startsWith("is_") || n.startsWith("has_")) return "bool";
  if (n === "quantity" || n.endsWith("_count")) return "int";
  if (n === "total" || n.endsWith("_amount") || n.endsWith("_price")) return "money";
  return "text(80)";
}

interface Directives {
  engine: Engine;
  database: string;
  login: string | null;
  names: (s: string) => string;
  schemaOf: Map<string, string>;
  types: Map<string, string>;
  useCommon: boolean;
  noFks: boolean;
}

interface RawColumn {
  name: string; type: string | null; pk: boolean; identity: boolean; nullable: boolean; ref: string[] | null;
  /** Cassandra: the part of the table's key it is, from 1 in the partition key and again in the clustering columns. */
  key?: { role: "partition" | "clustering"; position: number; descending: boolean };
  isStatic?: boolean;
}
interface RawTable { kind: SnapObject["kind"]; schema: string; name: string; key: string; columns: RawColumn[]; fks: { columns: string[]; table: string; refs: string[] }[]; params: SnapParam[]; returns: string | null }

const fail = (line: string, why: string): never => { throw new Error(`schema file: ${why}: ${line}`); };

function parseColumns(list: string, line: string, spell: (s: string) => string): Pick<RawTable, "columns" | "fks"> {
  const columns: RawColumn[] = [];
  const fks: RawTable["fks"] = [];
  let key: string[] = [], keyed: string[] = [];
  const names = (s: string) => splitTop(s.slice(s.indexOf("(") + 1, s.lastIndexOf(")"))).map((n) => spell(bare(n)));
  for (const part of splitTop(list)) {
    const w = words(part);
    // key(a, b), and Cassandra's key((a, b), c desc): the parts of a composite partition key first.
    if (w[0].startsWith("key(")) { keyed = splitTop(w[0].slice(4, -1)); key = keyed.flatMap((k) => (k[0] === "(" ? names(k) : [spell(bare(words(k)[0]))])); continue; }
    if (w[0].startsWith("fk(")) {
      if (w[1] !== "->") fail(line, `no target in "${part}"`);
      fks.push({ columns: names(w[0]), table: path(w[2].slice(0, w[2].indexOf("("))).pop()!, refs: names(w[2]) });
      continue;
    }
    const c: RawColumn = { name: spell(bare(w[0])), type: null, pk: false, identity: false, nullable: false, ref: null };
    for (let i = 1; i < w.length; i++) {
      if (w[i] === "pk") c.pk = true;
      else if (w[i] === "identity") c.identity = true;
      else if (w[i] === "null") c.nullable = true;
      else if (w[i] === "static") c.isStatic = true;
      else if (w[i] === "->") c.ref = path(w[++i]);
      else if (c.type === null) c.type = w[i];
      else fail(line, `"${w[i]}" after the type in "${part}"`);
    }
    // The type by name is read from the file's own spelling, before it is respelled.
    if (c.type === null && c.ref === null) c.type = typeByName(bare(w[0]));
    columns.push(c);
  }
  for (const k of key) {
    const c = columns.find((x) => x.name === k) ?? fail(line, `key column ${k} is not declared`);
    c.pk = true;
  }
  const partition = keyed[0]?.[0] === "(" ? names(keyed[0]).length : 1;
  key.forEach((k, i) => {
    const clustering = i >= partition;
    columns.find((x) => x.name === k)!.key = { role: clustering ? "clustering" : "partition", position: clustering ? i - partition + 1 : i + 1, descending: clustering && words(keyed[i - partition + 1])[1] === "desc" };
  });
  for (const c of columns) if (c.pk) c.key ??= { role: "partition", position: 1, descending: false };
  return { columns, fks };
}

/** Reads one file's lines: directives into `d`, objects into `tables`. `spell` renames the common file's names. */
function read(text: string, d: Directives, tables: RawTable[], common: boolean): void {
  const spell = common ? d.names : (s: string) => s;
  for (const raw of text.split("\n")) {
    const line = raw.trim();
    if (!line || line.startsWith("#")) continue;
    const word = line.slice(0, line.indexOf(" ") < 0 ? line.length : line.indexOf(" "));
    const rest = line.slice(word.length).trim();
    if (!common) {
      if (word === "engine") { d.engine = rest as Engine; continue; }
      if (word === "database") { d.database = rest; continue; }
      if (word === "login") { d.login = rest; continue; }
      if (word === "names") { d.names = rest === "pascal" ? pascal : rest === "upper" ? (s) => s.toUpperCase() : (s) => s; continue; }
      if (word === "use") { d.useCommon = true; continue; }
      if (word === "nofk") { d.noFks = true; continue; }
      if (word === "schema") {
        const [groups, target] = rest.split("->").map((x) => x.trim());
        for (const g of groups.split(",")) d.schemaOf.set(g.trim(), target);
        continue;
      }
      if (word === "type") {
        for (const t of splitTop(rest)) { const [from, to] = t.split("->").map((x) => x.trim()); d.types.set(from, to); }
        continue;
      }
    }
    if (word === "func" || word === "tvf" || word === "proc" || word === "sequence") {
      const open = rest.indexOf("("), close = closeOf(rest, open);
      const p = path(open < 0 ? rest : rest.slice(0, open));
      const params = open < 0 ? [] : splitTop(rest.slice(open + 1, close)).map((x, i): SnapParam => {
        const [name, type] = words(x);
        return { name, type: typeText(d, type), ordinal: i + 1, output: false, hasDefault: false };
      });
      const after = rest.slice(close + 1).trim();
      const cols = word === "tvf" ? parseColumns(after.slice(after.indexOf(":") + 1), line, spell).columns : [];
      tables.push({ kind: word, schema: p[0], name: p[1], key: p[1], columns: cols, fks: [], params, returns: after.startsWith("->") ? after.slice(2).trim() : null });
      continue;
    }
    const colon = colonOf(line);
    if (colon < 0) fail(line, "no ':' after the name");
    const head = line.slice(0, colon), view = word === "view", type = word === "udt";
    const p = path(view || type ? head.slice(word.length).trim() : head);
    if (p.length !== 2) fail(line, "a table is written group.name");
    const schema = common ? d.schemaOf.get(p[0]) ?? d.schemaOf.get("*") ?? fail(line, `no schema for the group ${p[0]}`) : p[0];
    tables.push({ kind: view ? "view" : type ? "type" : "table", schema, name: spell(p[1]), key: p[1], ...parseColumns(line.slice(colon + 1), line, spell), params: [], returns: null });
  }
}

/** The ')' that closes the '(' at `open`; -1 without one. */
function closeOf(s: string, open: number): number {
  for (let i = open, depth = 0; open >= 0 && i < s.length; i++) {
    if (s[i] === "(") depth++;
    else if (s[i] === ")" && --depth === 0) return i;
  }
  return -1;
}

/** The ':' that ends a table's name (not one inside a quoted name). */
function colonOf(line: string): number {
  let quote = "";
  for (let i = 0; i < line.length; i++) {
    if (quote) { if (line[i] === quote) quote = ""; } else if (line[i] === '"' || line[i] === "`") quote = line[i];
    else if (line[i] === ":") return i;
  }
  return -1;
}

/** A neutral type in the engine's words: `text(20)` → `nvarchar(20)`. A type the engine's file writes itself stays. */
function typeText(d: Directives, type: string): string {
  const open = type.indexOf("(");
  const to = d.types.get(open < 0 ? type : type.slice(0, open));
  if (to === undefined) return type;
  return to.replace("(N)", `(${open < 0 ? "80" : type.slice(open + 1, -1)})`);
}

/** What the driver says of a column there: its place in the key; no identity; all but a key may be null. */
function cassandraColumn(t: RawTable, c: RawColumn): Partial<SnapColumn> {
  if (t.kind === "type") return { identity: false, nullable: true, pk: false };
  return {
    identity: false, nullable: !c.key,
    ...(c.key ? { keyRole: c.key.role, keyPosition: c.key.position, ...(c.key.role === "clustering" ? { keyDescending: c.key.descending } : {}) } : c.isStatic ? { keyRole: "static" as const } : {}),
  };
}

/** Builds an engine's schema from its file and the common one. Throws on a key to a table or column that is not there. */
export function buildSchema(engineText: string, commonText: string): BenchSchema {
  const d: Directives = { engine: "pg", database: "db", login: null, names: (s) => s, schemaOf: new Map(), types: new Map(), useCommon: false, noFks: false };
  const own: RawTable[] = [];
  read(engineText, d, own, false);
  const common: RawTable[] = [];
  if (d.useCommon) read(commonText, d, common, true);
  const all = [...common, ...own];
  const byKey = new Map<string, number>();
  all.forEach((t, i) => {
    if (byKey.has(t.key)) throw new Error(`schema file: ${t.key} is declared twice`);
    byKey.set(t.key, i);
  });
  const target = (t: RawTable, name: string) => all[byKey.get(name) ?? fail(`${t.schema}.${t.name}`, `a key to ${name}, which is not declared`)];
  const refColumn = (t: RawTable, ref: string[]): RawColumn => {
    const to = target(t, ref[0]);
    const spell = common.includes(to) ? d.names : (s: string) => s;
    const c = ref[1] ? to.columns.find((x) => x.name === spell(ref[1])) : to.columns.find((x) => x.pk);
    return c ?? fail(`${t.schema}.${t.name}`, `a key to ${ref.join(".")}, which is not declared`);
  };
  const typeOf = (t: RawTable, c: RawColumn): string => c.type ?? typeOf(target(t, c.ref![0]), refColumn(t, c.ref!));
  const fks: SnapFk[] = [];
  const objects = all.map((t, i): SnapObject => {
    const id = i + 1;
    const columns = t.columns.map((c, o): SnapColumn => ({
      name: c.name, type: typeText(d, typeOf(t, c)), nullable: c.nullable, identity: c.identity, computed: false, pk: c.pk, ordinal: o + 1,
      ...(d.engine === "cassandra" ? cassandraColumn(t, c) : {}),
    }));
    if (!d.noFks) {
      for (const c of t.columns) if (c.ref) fks.push({ name: `fk_${t.key}_${c.name}`.toLowerCase(), parent: id, referenced: byKey.get(c.ref[0])! + 1, columns: [{ parent: c.name, referenced: refColumn(t, c.ref).name }] });
      for (const f of t.fks) {
        const to = target(t, f.table);
        for (const r of f.refs) if (!to.columns.some((x) => x.name === r)) fail(t.name, `a key to ${f.table}.${r}, which is not declared`);
        fks.push({ name: `fk_${t.key}_${f.table}`.toLowerCase(), parent: id, referenced: byKey.get(f.table)! + 1, columns: f.columns.map((parent, k) => ({ parent, referenced: f.refs[k] })) });
      }
    }
    return { id, schema: t.schema, name: t.name, kind: t.kind, columns, ...(t.params.length ? { params: t.params } : {}), ...(t.returns ? { returnType: t.returns } : {}) };
  });
  return { engine: d.engine, loginSchema: d.login, snapshot: { profileId: "bench", database: d.database, status: "fresh", objects, fks } };
}
