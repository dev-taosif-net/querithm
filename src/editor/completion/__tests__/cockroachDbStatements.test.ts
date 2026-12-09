// Phase D6: CockroachDB statements in the editor (Execute current statement, parameters), on PostgreSQL's scanner with
// CockroachDB's own statement forms: UPSERT starts a statement as INSERT does; SHOW CREATE … and SET / RESET / SHOW
// CLUSTER SETTING stay one statement (MySQL's SHOW CREATE split before CREATE too, found here). The sidecar's splitter
// keeps the same boundaries (CockroachDbTests).
import { describe, expect, it } from "vitest";
import type { Dialect } from "../../../ipc/contract";
import { statementBoundsAt, undeclaredParameters } from "../sqlText";

const at = (sql: string, marker: string, d: Dialect = "cockroachDb") => {
  const b = statementBoundsAt(sql, sql.indexOf(marker) + 1, d);
  return sql.slice(b.start, b.end);
};

describe("CockroachDB statement bounds", () => {
  it.each([
    ["SHOW CREATE TABLE app.users", "users"],
    ["SELECT create_statement FROM [SHOW CREATE app.users]", "users"],
    ["SET CLUSTER SETTING sql.defaults.distsql = off", "distsql"],
    ["RESET CLUSTER SETTING kv.rangefeed.enabled", "rangefeed"],
    ["SHOW CLUSTER SETTING diagnostics.reporting.enabled", "reporting"],
    ["SHOW PUBLIC CLUSTER SETTINGS", "SETTINGS"],
    ["CANCEL SESSIONS SELECT session_id FROM [SHOW SESSIONS]", "session_id"],
    ["PAUSE JOBS FOR SCHEDULES SELECT id FROM [SHOW SCHEDULES]", "id FROM"],
    ["ALTER TABLE t SPLIT AT SELECT generate_series(1, 10)", "generate"],
    ["CANCEL QUERIES IF EXISTS SELECT query_id FROM [SHOW CLUSTER QUERIES]", "query_id"],
    ["RESUME JOBS FOR SCHEDULES SELECT id FROM [SHOW SCHEDULES]", "id FROM"],
    ["PAUSE ALL JOBS FOR SCHEDULES\nSELECT id FROM [SHOW SCHEDULES]", "id FROM"],
    ["ALTER TABLE t EXPERIMENTAL_RELOCATE LEASE SELECT 1, 1", "1, 1"],
    ["SELECT * FROM [SHOW PUBLIC CLUSTER SETTINGS]", "SETTINGS"],
  ])("%s is one statement", (sql, marker) => {
    expect(at(sql, marker)).toBe(sql);
  });

  it("UPSERT INTO starts a statement after one without ';', and its SELECT belongs to it", () => {
    const sql = "SELECT 1\nUPSERT INTO t (id, v) SELECT id, v FROM s";
    expect(at(sql, "UPSERT")).toBe("UPSERT INTO t (id, v) SELECT id, v FROM s");
    expect(at(sql, "1")).toBe("SELECT 1");
  });

  it("a statement after SHOW CREATE on the next line is still its own", () => {
    const sql = "SHOW CREATE TABLE t;\nCREATE TABLE u (id INT8 PRIMARY KEY)";
    expect(at(sql, "u (")).toBe("CREATE TABLE u (id INT8 PRIMARY KEY)");
  });

  // Review of D6: only SHOW opening the statement (or a `[SHOW …]`) keeps CREATE in it; a table named show does not.
  it.each(["tsql", "pg", "cockroachDb", "mySql"] as const)("%s: a table named show before CREATE on the next line ends its statement", (d) => {
    const sql = "SELECT * FROM dbo.Show\nCREATE TABLE x (a int)";
    expect(at(sql, "x (", d)).toBe("CREATE TABLE x (a int)");
  });

  it.each(["pg", "cockroachDb", "tsql"] as const)("%s: a table named jobs before a SELECT on the next line ends its statement", (d) => {
    expect(at("DROP TABLE jobs\nSELECT 1", "1", d)).toBe("SELECT 1");
  });

  // Lead review of D6 (regression): CockroachDB's own forms are read only for CockroachDB text; PostgreSQL splits as before.
  it.each([
    ["SELECT f(x) upsert INTO t2 FROM s", "t2"],
    ["SELECT f(x) upsert\nINTO t2 FROM s", "t2"],
    ["WITH upsert AS (UPDATE t SET v = 1 RETURNING *) INSERT INTO t2 SELECT * FROM upsert", "t2"],
  ])("pg: %s is one statement", (sql, marker) => {
    expect(at(sql, marker, "pg")).toBe(sql);
  });

  it.each([
    ["CANCEL JOB 123\nSELECT 2", "SELECT 2"],
    ["CANCEL JOBS (SELECT 1)\nSELECT 2", "2"],
    ["PAUSE JOB 1\nSELECT 2", "2"],
  ])("%s: the SELECT on the next line is its own statement", (sql, marker) => {
    expect(at(sql, marker)).toBe("SELECT 2");
  });

  it("a CTE with UPSERT INTO is one statement", () => {
    const sql = "WITH s AS (SELECT 1 AS id) UPSERT INTO t (id) SELECT id FROM s";
    expect(at(sql, "id FROM")).toBe(sql);
  });

  it("MySQL's SHOW CREATE TABLE is one statement too", () => {
    expect(at("SHOW CREATE TABLE shop.orders", "orders", "mySql")).toBe("SHOW CREATE TABLE shop.orders");
  });

  it("$1 and :name parameters are found as on PostgreSQL", () => {
    expect(undeclaredParameters("SELECT * FROM t WHERE id = $1 AND v = $2", "cockroachDb")).toEqual(
      undeclaredParameters("SELECT * FROM t WHERE id = $1 AND v = $2", "pg"),
    );
  });
});
