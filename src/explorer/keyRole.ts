import type { SnapColumn } from "../ipc/contract";

/**
 * What a column is in Cassandra's key, in words: "partition key 1", "clustering ↓", "static". Null for a column outside the
 * key, and on every engine without such parts. The arrow is the order the rows of a partition are stored in.
 */
export function keyRoleText(col: Pick<SnapColumn, "keyRole" | "keyPosition" | "keyDescending">): string | null {
  switch (col.keyRole) {
    case "partition": return col.keyPosition ? `partition key ${col.keyPosition}` : "partition key";
    case "clustering": return `clustering ${col.keyDescending ? "↓" : "↑"}`;
    case "static": return "static";
    default: return null;
  }
}

/** A column's type and, where it has one, its part in the key: "uuid · partition key 1". */
export function typeWithRole(col: Pick<SnapColumn, "type" | "keyRole" | "keyPosition" | "keyDescending">): string {
  const role = keyRoleText(col);
  return role ? `${col.type} · ${role}` : col.type;
}
