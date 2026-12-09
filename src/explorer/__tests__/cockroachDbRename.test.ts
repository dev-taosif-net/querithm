// Phase D6 (lead review): CockroachDB renames objects with ALTER … RENAME; the sidecar refuses a rename that a view or
// routine reads, with their names. The explorer offers Rename, and refuses a view's column as the sidecar does.
import { describe, expect, it } from "vitest";
import { COLUMN_RENAME_REFUSAL, RENAME_REFUSAL } from "../menus";

describe("CockroachDB rename in the explorer", () => {
  it.each(["table", "view", "func", "proc", "sequence", "type"] as const)("offers Rename on a %s", (kind) => {
    expect(RENAME_REFUSAL.cockroachDb(kind)).toBeUndefined();
  });

  it("refuses to rename a view's column, and offers a table's", () => {
    expect(COLUMN_RENAME_REFUSAL.cockroachDb?.("view")).toContain("cannot rename a column of a view");
    expect(COLUMN_RENAME_REFUSAL.cockroachDb?.("table")).toBeUndefined();
  });
});
