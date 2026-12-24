// The benchmark's queries: queries/<engine>.sql, each a "-- what it is for" line and the statement(s) under it.
// This reads our own data file's lines; the SQL in them is only ever read by the engine's lexer (statement.ts).
import type { Dialect } from "../../../src/ipc/contract";

export interface BenchQuery {
  /** `pg:12` — the engine's file and the query's place in it, from 1. */
  id: string;
  title: string;
  sql: string;
}

export function parseQueries(file: string, text: string): BenchQuery[] {
  const out: BenchQuery[] = [];
  for (const line of text.replace(/\r\n/g, "\n").split("\n")) {
    if (line.startsWith("-- ")) out.push({ id: `${file}:${out.length + 1}`, title: line.slice(3).trim(), sql: "" });
    else if (out.length) out[out.length - 1].sql += `${line}\n`;
    else if (line.trim()) throw new Error(`${file}: text before the first "-- " line`);
  }
  for (const q of out) {
    q.sql = q.sql.trim();
    if (!q.sql) throw new Error(`${q.id} (${q.title}) has no statement`);
  }
  return out;
}

/** The engines of the benchmark: their data files, and the dialect their tabs complete in (TiDB's is MySQL's). */
export const BENCH_ENGINES: readonly { file: string; dialect: Dialect; label: string }[] = [
  { file: "mssql", dialect: "tsql", label: "SQL Server" },
  { file: "pg", dialect: "pg", label: "PostgreSQL" },
  { file: "mysql", dialect: "mySql", label: "MySQL" },
  { file: "oracle", dialect: "oracle", label: "Oracle" },
  { file: "sqlite", dialect: "sqlite", label: "SQLite" },
  { file: "duckdb", dialect: "duckDb", label: "DuckDB" },
  { file: "clickhouse", dialect: "clickHouse", label: "ClickHouse" },
  { file: "cockroachdb", dialect: "cockroachDb", label: "CockroachDB" },
  { file: "tidb", dialect: "mySql", label: "TiDB" },
  { file: "cassandra", dialect: "cql", label: "Cassandra" },
];
