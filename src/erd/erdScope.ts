// The current-statement scope of an ER diagram. Kept apart from erdLayout so the command that opens a diagram
// does not pull dagre into the startup bundle (§15 rule 9).
import type { Dialect } from "../ipc/contract";
import { scan } from "../editor/completion/scanner";
import { cqlStatementStart } from "../editor/completion/cqlStatements";
import { statementBoundsAt } from "../editor/completion/sqlText";
import { resolveTable } from "../editor/completion/schemaIndex";
import type { SchemaIndex } from "../editor/completion/types";

/**
 * Tables referenced by the statement at `offset` (the tier-1 scanner's tablesInScope), resolved against the schema.
 * Scanned from the statement's start: at the cursor the scanner treats the word being typed as a prefix, not a table.
 */
export function statementTables(idx: SchemaIndex, text: string, offset: number, dialect: Dialect): number[] {
  // A CQL batch runs whole, but its tables are read write by write: from the one at the cursor, without the BEGIN BATCH before it.
  const ctx = dialect === "cql"
    ? scan(text.slice(cqlStatementStart(text, offset)), 0, dialect, idx)
    : scan(text, statementBoundsAt(text, offset, dialect).start, dialect, idx);
  const ids = ctx.tablesInScope.map((t) => resolveTable(idx, t)).filter((o) => o?.kind === "table").map((o) => o!.id);
  return [...new Set(ids)];
}
