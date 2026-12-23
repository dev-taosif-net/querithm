// What each engine's sidecar provider reports for the database tools (session.capabilities: import, schema / data compare,
// activity monitor), with its own words. Copied from the providers' `FeatureRefusal` and `FeatureGuard.Apply`
// (sidecar/Querithm.Providers.*/…Provider.cs, ClickHouseUnavailable.cs); the explorer-menu tests and the top bar's tool
// tests read it, so both say the same per engine. Change it with the provider.
import type { Capabilities, Engine } from "../ipc/contract";

export type ToolCaps = Pick<Capabilities, "import" | "schemaCompare" | "dataCompare" | "monitor">;

const yes = { available: true, reason: null };
const no = (reason: string) => ({ available: false, reason });
const all: ToolCaps = { import: yes, schemaCompare: yes, dataCompare: yes, monitor: yes };

export const CLICKHOUSE_IMPORT_REASON =
  "Import into ClickHouse is not available yet: ClickHouse stores an INSERT block by block with no transaction, so when an import fails or the connection drops part-way, some rows may already be stored and Querithm cannot tell how many (retrying would duplicate them). Use INSERT … SELECT from a table function (file, url, s3) on the server instead.";

export const ENGINE_TOOL_CAPS: Record<Engine, ToolCaps> = {
  mssql: all,
  pg: all,
  // MySQL and MariaDB: one provider (MariaDB's monitor degrades inside the tab, it still opens).
  mySql: all,
  oracle: all,
  sqlite: { ...all, monitor: no("A SQLite database is a file on this computer: there is no server activity to monitor.") },
  duckDb: {
    import: yes,
    schemaCompare: no("Schema compare is not available for DuckDB yet."),
    dataCompare: no("Data compare is not available for DuckDB yet."),
    monitor: no("A DuckDB database runs inside Querithm: there is no server activity to monitor."),
  },
  clickHouse: {
    import: no(CLICKHOUSE_IMPORT_REASON),
    schemaCompare: no("Schema compare is not available for ClickHouse yet."),
    dataCompare: no("Data compare is not available for ClickHouse yet: a table's sorting key does not make a row unique, so rows cannot be paired safely."),
    monitor: yes,
  },
  cockroachDb: all,
  tiDb: all,
};

export type RunCaps = Pick<Capabilities, "transactions" | "estimatedPlan" | "actualPlan">;

const runs: RunCaps = { transactions: yes, estimatedPlan: yes, actualPlan: yes };

/** The same for what runs in a tab: Begin transaction, the estimated and the actual plan (a login that may do all of it). */
export const ENGINE_RUN_CAPS: Record<Engine, RunCaps> = {
  mssql: runs,
  pg: runs,
  mySql: runs,
  oracle: runs,
  sqlite: { ...runs, actualPlan: no("SQLite has no actual plans: EXPLAIN QUERY PLAN shows the planner's choice only.") },
  duckDb: runs,
  clickHouse: {
    transactions: no(
      "Transactions are not available for ClickHouse in Querithm: the HTTP interface keeps no session to hold one, and the server's transactions are experimental. Each statement takes effect when it runs.",
    ),
    estimatedPlan: yes,
    actualPlan: no(
      "ClickHouse has no actual plan: EXPLAIN never runs the query, and the server does not report a plan with real row counts. The estimated plan shows each step and how many parts and granules the indexes select.",
    ),
  },
  cockroachDb: runs,
  tiDb: runs,
};
