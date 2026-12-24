// Completion audit Phase 1 item 8: the column picker's choices at the cursor — every column of the tables in scope (a
// select list, GROUP BY, ORDER BY, WHERE …) or of an INSERT's target (its column list), with types, as they would be
// inserted. Pure; the dialog (ColumnPicker.tsx) shows them and the editor action inserts the picked ones.
import type { Dialect, SnapColumn } from "../ipc/contract";
import type { SchemaIndex, TableInScope } from "./completion/types";
import { scan } from "./completion/scanner";
import { objectPath, scopeNames, synonymTarget, tableHit } from "./completion/schemaIndex";
import { quoteIdentifier } from "./completion/quoteIdentifier";
import { sqlRegionAtOffset } from "./completion/sqlRegion";
import { DIALECTS, nameKey } from "../engines";
import { typeWithRole } from "../explorer/keyRole";

export interface PickerColumn {
  name: string;
  /** What is inserted for it: quoted as the dialect needs, qualified when several tables are in scope or the one has an alias. */
  insert: string;
  /** With its part in the key where the engine has such parts (keyRole.ts). */
  type: string;
  nullable: boolean;
  pk: boolean;
}

export interface PickerGroup {
  /** The table as the statement refers to it (`o` → `dbo.Orders`). */
  label: string;
  columns: PickerColumn[];
}

export interface PickerChoices {
  title: string;
  groups: PickerGroup[];
}

const MAX_TABLES = 20;

const quoteRef = (t: TableInScope, dialect: Dialect): string =>
  t.alias !== undefined ? (t.aliasQuoted ? DIALECTS[dialect].quote(t.alias) : t.alias) : t.quoted ? DIALECTS[dialect].quote(t.name) : t.name;

/**
 * The columns a picker at `offset` offers, or null when there is nothing to pick from (no table in scope, or none the
 * snapshot knows). An INSERT's column list offers its target's columns bare, computed ones left out and those already
 * listed unchecked-out; elsewhere every table in scope, qualified when there are several or the one has an alias.
 */
export function columnChoices(text: string, offset: number, dialect: Dialect, schema: SchemaIndex | null): PickerChoices | null {
  const region = sqlRegionAtOffset(text, offset, dialect);
  const ctx = scan(region.text, region.offset, dialect, schema);
  if (!schema) return null;
  const col = (c: SnapColumn, insert: string): PickerColumn => ({ name: c.name, insert, type: typeWithRole(c), nullable: c.nullable, pk: c.pk });

  if (ctx.clause === "insertColumns" && ctx.insertTarget) {
    // Oracle `emp@remote`: another database's table, whose columns the snapshot does not hold.
    if (ctx.insertTarget.remote) return null;
    const found = tableHit(schema, { ...ctx.insertTarget, isCte: false, isDerived: false });
    const obj = found && synonymTarget(found.idx, found.obj);
    if (!found || !obj?.columns?.length) return null;
    const listed = new Set((ctx.insertColumnList ?? []).map((n) => nameKey(n, true, dialect)));
    const columns = obj.columns.filter((c) => !c.computed && !listed.has(nameKey(c.name, true, dialect))).map((c) => col(c, quoteIdentifier(c.name, dialect)));
    const path = objectPath(schema, found.idx, obj);
    return columns.length ? { title: `Columns of ${path}`, groups: [{ label: path, columns }] } : null;
  }

  // A table whose short name means another source goes by its full name, or is left out where it has none.
  const full = scopeNames(schema, ctx.tablesInScope, (t) => tableHit(schema, t), dialect);
  const tables = ctx.tablesInScope.filter((t) => !t.isCte && !t.isDerived).slice(0, MAX_TABLES);
  const groups: PickerGroup[] = [];
  const qualifyAll = ctx.tablesInScope.length > 1;
  const seen = new Set<string>();
  for (const t of tables) {
    if (full.get(t) === null) continue;
    const found = tableHit(schema, t);
    // A synonym's columns are its target's (SQL Server, Oracle), as completion lists them.
    const obj = found && synonymTarget(found.idx, found.obj);
    if (!found || !obj?.columns?.length) continue;
    const ref = full.get(t)?.map((n) => quoteIdentifier(n, dialect)).join(".") ?? quoteRef(t, dialect);
    // The same table under the same name twice (invalid SQL, still typed) would offer the same inserts twice.
    const path = objectPath(schema, found.idx, obj);
    const key = `${path}\u0001${nameKey(ref, true, dialect, schema.nameMatch === "exactTables")}`;
    if (seen.has(key)) continue;
    seen.add(key);
    // UPDATE … SET |: the target's columns go bare (`o.status = …` is no valid SET target on PostgreSQL, SQLite, DuckDB).
    const qualify = !ctx.setTarget && (qualifyAll || t.alias !== undefined);
    groups.push({
      label: t.alias !== undefined ? `${t.alias} → ${path}` : path,
      columns: obj.columns.map((c) => col(c, qualify ? `${ref}.${quoteIdentifier(c.name, dialect)}` : quoteIdentifier(c.name, dialect))),
    });
  }
  if (!groups.length) return null;
  return { title: groups.length === 1 ? `Columns of ${groups[0].label}` : `Columns of ${groups.length} tables`, groups };
}
