// The join written at the cursor, to remember it (completion Phase 2 slice 3): the columns its ON compares, as the catalog
// stores them, and which of the two tables points at the other. Read on the lexer's tokens (CLAUDE.md §2).
import type { Dialect, SnapObject } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { detailsPending } from "../../ipc/snapObject";
import { isWord } from "./expressionStart";
import { getStream, type Token } from "./lexer";
import { joinGraph, singleKeys, tableColumnsOf } from "./joinGraph";
import { onPlace } from "./joins";
import { chainAt, isId } from "./joinSources";
import { W, isPunct, lastStartingBefore, scan } from "./scanner";
import { synonymTarget, tableHit } from "./schemaIndex";
import { sqlRegionAtOffset } from "./sqlRegion";
import type { DeclaredJoin, SchemaIndex, TableInScope } from "./types";

/** Words that go on with a condition after `a.x = b.y`: it is more than that comparison. */
const GOES_ON = new Set([
  "OR", "XOR", "NOT", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "COLLATE", "AT", "DIV", "MOD", "ISNULL", "NOTNULL", "SIMILAR", "REGEXP", "RLIKE", "GLOB", "MATCH", "ESCAPE", "OVERLAPS", "MEMBER", "SOUNDS",
]);

/** An `a.x = b.y` of a condition: where its names and the whole of it are (token indexes, the ends not in it). */
interface Term { left: [number, number]; right: [number, number] }

/**
 * The comparisons of the condition after the token `on`; undefined unless it is nothing but `a.x = b.y` terms joined by AND
 * (parentheses around them allowed): an OR, a NOT, a literal, arithmetic or a function make it another condition than the
 * one that would be remembered.
 */
function plainTerms(T: readonly Token[], on: number): Term[] | undefined {
  const out: Term[] = [];
  let i = on + 1;
  const name = (): [number, number] | undefined => {
    if (!isId(T[i])) return undefined;
    const from = i++;
    while (isPunct(T[i], ".") && isId(T[i + 1])) i += 2;
    return [from, i];
  };
  const terms = (): boolean => {
    for (;;) {
      if (isPunct(T[i], "(")) {
        i++;
        if (!terms() || !isPunct(T[i], ")")) return false;
        i++;
      } else {
        const left = name();
        if (!left || T[i]?.kind !== "operator" || T[i].value !== "=") return false;
        i++;
        const right = name();
        if (!right) return false;
        out.push({ left, right });
      }
      if (W(T[i]) !== "AND" || !isWord(T, i)) return true;
      i++;
    }
  };
  if (!terms()) return undefined;
  const next = T[i];
  if (!next) return out;
  if (next.kind === "keyword" || next.kind === "ident") return GOES_ON.has(next.upper) ? undefined : out;
  return next.kind === "go" || isPunct(next, ")") || isPunct(next, ";") || isPunct(next, ",") ? out : undefined;
}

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
  const terms = plainTerms(T, place.on);
  if (!terms) return null;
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
  for (const { left, right } of terms) {
    const a = side(...left), b = side(...right);
    if (a && b && a.t !== b.t) pairs.push({ a, b, from: T[left[0]].start, to: T[right[1] - 1].end });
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
  if (new Set(columns).size !== columns.length || new Set(refColumns).size !== columns.length || known(child, parent, columns, refColumns) || known(parent, child, refColumns, columns)) return null;
  return { schema: child.schema, table: child.name, columns, refSchema: parent.schema, refTable: parent.name, refColumns };
}

/** `tickets.opened_by → employees.id`, its schemas only where they differ (or `always`, to tell it from another one's). */
export function joinText(j: DeclaredJoin, always = false): string {
  const apart = always || j.schema !== j.refSchema;
  const side = (schema: string, table: string, columns: readonly string[]) => `${apart ? `${schema}.` : ""}${table}.${columns.length > 1 ? `(${columns.join(", ")})` : columns[0]}`;
  return `${side(j.schema, j.table, j.columns)} → ${side(j.refSchema, j.refTable, j.refColumns)}`;
}
