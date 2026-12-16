// The join written at the cursor, to remember it (completion Phase 2 slice 3): the columns its ON compares, as the catalog
// stores them, and which of the two tables points at the other. Read on the lexer's tokens (CLAUDE.md §2).
import type { Dialect, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { isWord } from "./expressionStart";
import { getStream } from "./lexer";
import { joinGraph, singleKeys, tableColumnsOf } from "./joinGraph";
import { onPlace } from "./joins";
import { chainAt, isId } from "./joinSources";
import { W, isPunct, lastStartingBefore, scan } from "./scanner";
import { synonymTarget, tableHit } from "./schemaIndex";
import { sqlRegionAtOffset } from "./sqlRegion";
import type { DeclaredJoin, SchemaIndex, TableInScope } from "./types";

/** Words that end an ON condition, and those that make it more than equalities. */
const ENDS = new Set(["JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "NATURAL", "STRAIGHT_JOIN", "OUTER", "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "LIMIT", "WHEN", "SET", "WINDOW", "QUALIFY", "PREWHERE"]);
const NOT_PLAIN = new Set(["OR", "NOT"]);

interface Side { t: TableInScope; obj: SnapObject; column: string }

/**
 * The join whose ON the offset is in, when it compares columns of two tables of this database and no foreign key or
 * remembered join says so already. A composite one gives all its pairs.
 */
export function joinToRemember(docText: string, docOffset: number, dialect: Dialect, schema: SchemaIndex | null): DeclaredJoin | null {
  if (!schema) return null;
  const { text, offset } = sqlRegionAtOffset(docText, docOffset, dialect);
  const T = getStream(text, dialect).code;
  const place = onPlace(T, lastStartingBefore(T, offset + 1), dialect);
  if (!place) return null;
  let end = place.on + 1;
  for (let depth = 0; end < T.length; end++) {
    const t = T[end];
    if (isPunct(t, "(")) depth++;
    else if (isPunct(t, ")")) { if (depth-- === 0) break; } else if (isPunct(t, ";")) break;
    else if (depth === 0 && isWord(T, end)) {
      if (ENDS.has(t.upper)) break;
      if (NOT_PLAIN.has(W(t))) return null;
    }
  }
  const tables = [...scan(text, T[place.on].end, dialect, schema).tablesInScope].sort((a, b) => (b.depth ?? 0) - (a.depth ?? 0));
  const side = (a: number, b: number): Side | undefined => {
    const parts = chainAt(T, a, b);
    if (!parts || parts.length < 2) return undefined;
    const key = (i: number) => nameKey(parts[i].value, parts[i].kind === "qident", dialect);
    const t = tables.find((x) => (x.alias !== undefined ? nameKey(x.alias, !!x.aliasQuoted, dialect) : nameKey(x.name, !!x.quoted, dialect)) === key(parts.length - 2));
    const hit = t && tableHit(schema, t);
    const obj = hit && hit.idx === schema ? synonymTarget(schema, hit.obj) : undefined;
    if (obj && detailsPending(obj)) schema.details?.want([obj]); // a large schema's: there at the next look
    const column = obj && tableColumnsOf(obj).find((c) => nameKey(c.name, true, dialect) === key(parts.length - 1));
    return obj && column && t ? { t, obj, column: column.name } : undefined;
  };
  const pairs: { a: Side; b: Side; from: number; to: number }[] = [];
  for (let i = place.on + 1; i < end; i++) {
    if (T[i].kind !== "operator" || T[i].value !== "=") continue;
    let s = i - 1, e = i + 1;
    while (s - 2 > place.on && isPunct(T[s - 1], ".") && isId(T[s - 2])) s -= 2;
    while (e + 2 < end && isPunct(T[e + 1], ".") && isId(T[e + 2])) e += 2;
    const a = side(s, i), b = side(i + 1, e + 1);
    if (a && b && a.t !== b.t) pairs.push({ a, b, from: T[s].start, to: T[e].end });
  }
  const at = pairs.find((p) => offset >= p.from && offset <= p.to) ?? pairs[0];
  if (!at) return null;
  // Every pair of the same two tables is one join.
  const same = pairs.flatMap((p) => (p.a.t === at.a.t && p.b.t === at.b.t ? [[p.a, p.b]] : p.a.t === at.b.t && p.b.t === at.a.t ? [[p.b, p.a]] : []));
  const isKey = (o: SnapObject, columns: string[]) => {
    const pk = tableColumnsOf(o).filter((c) => c.pk).map((c) => c.name);
    return (pk.length > 0 && pk.length === columns.length && pk.every((c) => columns.includes(c))) || (columns.length === 1 && singleKeys(o).some((c) => c.name === columns[0]));
  };
  const [left, right] = [at.a.obj, at.b.obj], [l, r] = [same.map(([x]) => x.column), same.map(([, x]) => x.column)];
  // The side whose columns are its key is pointed at; with both or neither, the one joined later.
  const up = isKey(right, r) !== isKey(left, l) ? isKey(right, r) : (at.b.t.offset ?? 0) >= (at.a.t.offset ?? 0);
  const [child, columns, parent, refColumns] = up ? [left, l, right, r] : [right, r, left, l];
  if (child === parent && columns.every((c, i) => c === refColumns[i])) return null;
  const pairKey = (c: readonly string[], p: readonly string[]) => c.map((x, i) => `${x}=${p[i]}`).sort().join("&");
  const g = joinGraph(schema);
  const known = (from: SnapObject, to: SnapObject, c: string[], p: string[]) =>
    g.from(from).some((x) => x.kind !== "name" && x.parent === to && pairKey(x.pairs.map(([a]) => a), x.pairs.map(([, b]) => b)) === pairKey(c, p));
  if (new Set(columns).size !== columns.length || known(child, parent, columns, refColumns) || known(parent, child, refColumns, columns)) return null;
  return { schema: child.schema, table: child.name, columns, refSchema: parent.schema, refTable: parent.name, refColumns };
}

/** `tickets.opened_by → employees.id`, its schemas only where they differ. */
export function joinText(j: DeclaredJoin): string {
  const apart = j.schema !== j.refSchema;
  const side = (schema: string, table: string, columns: readonly string[]) => `${apart ? `${schema}.` : ""}${table}.${columns.length > 1 ? `(${columns.join(", ")})` : columns[0]}`;
  return `${side(j.schema, j.table, j.columns)} → ${side(j.refSchema, j.refTable, j.refColumns)}`;
}
