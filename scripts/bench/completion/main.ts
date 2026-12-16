// The completion benchmark under node (bundled by ../completion.mjs): `plan <data> <work>` writes what tier 2 is asked,
// `score <data> <work>` reads its answers and writes score.json.
import { readFileSync, writeFileSync } from "node:fs";
import path from "node:path";
import type { Snippet } from "../../../src/ipc/contract";
import { readCorpus } from "./corpus";
import { scoreExtra, scoreWords } from "./extra";
import { planHoldout, readHoldout, scoreHoldout } from "./holdout";
import { byKind, plan, score, summarize, type EngineScore, type Tier2Answers } from "./measure";

const [step, data, work] = process.argv.slice(2);
const file = (name: string): string => path.join(work, name);
const { engines } = readCorpus(data);

if (step === "plan") {
  const plans = engines.map((e) => ({ e, ...plan(e), holdout: planHoldout(e, readHoldout(data, e.file)) }));
  writeFileSync(file("plan.json"), JSON.stringify(Object.fromEntries(plans.map((p) => [p.e.file, p.from]))));
  writeFileSync(file("plan-holdout.json"), JSON.stringify(Object.fromEntries(plans.map((p) => [p.e.file, p.holdout.from]))));
  writeFileSync(file("requests.json"), JSON.stringify(plans.map(({ e, requests, holdout }) => ({
    file: e.file, engine: e.schema.engine, dialect: e.dialect, database: e.schema.snapshot.database, schema: e.schema.loginSchema, snapshot: e.schema.snapshot,
    queries: e.queries.map((q) => q.sql), requests, holdout: holdout.requests,
  }))));
} else if (step === "score") {
  const from = JSON.parse(readFileSync(file("plan.json"), "utf8")) as Record<string, number[]>;
  const snippets = JSON.parse(readFileSync(file("snippets.json"), "utf8")) as Snippet[];
  const scores = engines.map((e): EngineScore => score(e, from[e.file], JSON.parse(readFileSync(file(`answers-${e.file}.json`), "utf8")) as Tier2Answers, snippets));
  const extra = Object.fromEntries(engines.map((e) => [e.file, { ...scoreExtra(e, from[e.file], JSON.parse(readFileSync(file(`answers-${e.file}.json`), "utf8")) as Tier2Answers, snippets), ...scoreWords(e, snippets) }]));
  const fromHoldout = JSON.parse(readFileSync(file("plan-holdout.json"), "utf8")) as Record<string, number[]>;
  const holdout = Object.fromEntries(engines.map((e) => [e.file, scoreHoldout(e, readHoldout(data, e.file), fromHoldout[e.file], JSON.parse(readFileSync(file(`holdout-${e.file}.json`), "utf8")) as Tier2Answers, snippets)]));
  writeFileSync(file("score.json"), JSON.stringify({ holdout, extra, all: summarize(scores), kinds: byKind(scores), engines: scores.map((s, i) => ({ file: engines[i].file, ...s, summary: summarize([s]), kinds: byKind([s]) })) }));
} else throw new Error(`unknown step ${step}`);
