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
