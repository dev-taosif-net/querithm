// The benchmark's data, read: every engine's schema and queries.
import { readFileSync } from "node:fs";
import { createHash } from "node:crypto";
import path from "node:path";
import type { Dialect } from "../../../src/ipc/contract";
import { BENCH_ENGINES, parseQueries, type BenchQuery } from "./corpusFile";
import { buildSchema, type BenchSchema } from "./schemaFile";

export interface EngineCorpus { file: string; label: string; dialect: Dialect; schema: BenchSchema; queries: BenchQuery[] }

/** `hash` names the data: two runs compare their accuracy only when it is the same. */
export function readCorpus(dir: string): { engines: EngineCorpus[]; hash: string } {
  const hash = createHash("sha256");
  const file = (name: string): string => {
    const text = readFileSync(path.join(dir, name), "utf8").replace(/\r\n/g, "\n");
    hash.update(`${name}\n${text}\n`);
    return text;
  };
  const common = file("schemas/common.txt");
  const engines = BENCH_ENGINES.map((e): EngineCorpus => ({
    file: e.file, label: e.label, dialect: e.dialect,
    schema: buildSchema(file(`schemas/${e.file}.txt`), common),
    queries: parseQueries(e.file, file(`queries/${e.file}.sql`)),
  }));
  return { engines, hash: hash.digest("hex").slice(0, 16) };
}
