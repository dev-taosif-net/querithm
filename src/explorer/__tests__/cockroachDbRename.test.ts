// @vitest-environment jsdom
// Phase D6 (lead review): CockroachDB renames objects with ALTER … RENAME; the sidecar refuses a rename that a view or
// routine reads, with their names. The explorer offers Rename, and refuses a view's column as the sidecar does.
import { describe, expect, it, vi } from "vitest";
// The tables under test are plain data; the menu actions menus.ts imports load Monaco and the IPC client (as in menus.test.ts).
vi.mock("../../ipc/client", () => ({}));
vi.mock("../../app/actions", () => ({}));
vi.mock("../../app/tabActions", () => ({}));
vi.mock("../../debug/startDebug", () => ({}));
vi.mock("../../erd/erdActions", () => ({}));
vi.mock("../../compare/compareActions", () => ({}));
vi.mock("../../monitor/monitorActions", () => ({}));
vi.mock("../../refactor/refactorActions", () => ({}));
vi.mock("../../editor/editors", () => ({}));
vi.mock("../../connections/fileAccess", () => ({}));
import { COLUMN_RENAME_REFUSAL, RENAME_REFUSAL } from "../menus";

describe("CockroachDB rename in the explorer", () => {
  it.each(["table", "view", "func", "proc", "sequence", "type"] as const)("offers Rename on a %s", (kind) => {
    expect(RENAME_REFUSAL.cockroachDb(kind)).toBeUndefined();
  });

  it("refuses to rename a view's column, and offers a table's", () => {
    expect(COLUMN_RENAME_REFUSAL.cockroachDb?.("view")).toContain("cannot rename a column of a view");
    expect(COLUMN_RENAME_REFUSAL.cockroachDb?.("table")).toBeUndefined();
  });

  // OPEN-ITEMS 2026-12-06: the engines without a lasting RENAME COLUMN for a view refuse it as the sidecar does; PostgreSQL has one.
  it.each(["mssql", "mySql", "tiDb", "oracle", "sqlite", "duckDb", "clickHouse", "cockroachDb"] as const)("refuses a view's column on %s", (engine) => {
    expect(COLUMN_RENAME_REFUSAL[engine]?.("view")).toContain("cannot rename a column of a view");
    expect(COLUMN_RENAME_REFUSAL[engine]?.("table")).toBeUndefined();
  });

  it("offers a view's column on PostgreSQL", () => {
    expect(COLUMN_RENAME_REFUSAL.pg?.("view")).toBeUndefined();
  });
});
