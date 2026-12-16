// The completion benchmark (§14 #43): types a corpus of real-world queries one character at a time on every engine and
// scores the lists a user would see. The replay (scripts/bench/completion, bundled with the repo's esbuild) runs the
// product's tier 1, merge and Monaco's own ranking under node; tier 2 answers in process from the sidecar's test project.
// No Docker, no sidecar, no network.
import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { createRequire } from "node:module";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, "..", "..");
const data = path.join(here, "completion");

/** Runs a step and fails with its output; every step has a time limit, so a loop fails the bench instead of hanging it. */
function step(name, command, args, options = {}) {
  const t0 = performance.now();
  const r = spawnSync(command, args, { encoding: "utf8", maxBuffer: 64 * 2 ** 20, timeout: 600_000, ...options });
  if (r.status !== 0) throw new Error(`completion bench, ${name} (exit ${r.status}): ${(r.stdout ?? "").slice(-4000)}${r.stderr || r.error?.message || ""}`);
  console.log(`  ${name}: ${Math.round((performance.now() - t0) / 100) / 10} s`);
}

/** Bundles the replay for node into `dir`. */
export async function bundleReplay(dir) {
  const vite = createRequire(fileURLToPath(import.meta.resolve("vite/package.json")));
  const esbuild = await import(pathToFileURL(vite.resolve("esbuild")).href);
  const outfile = path.join(dir, "completion.mjs");
  await esbuild.build({ entryPoints: [path.join(data, "main.ts")], bundle: true, platform: "node", format: "esm", outfile, logLevel: "error" });
  return outfile;
}

/** Runs the benchmark and returns its scores (measure.ts EngineScore per engine, and the summaries) and fixtures' times. */
export async function runCompletionBench() {
  const dir = process.env.QUERITHM_BENCH_COMPLETION_KEEP || mkdtempSync(path.join(os.tmpdir(), "qbench-completion-"));
  try {
    const bundle = await bundleReplay(dir);
    step("replay, what to ask tier 2", process.execPath, [bundle, "plan", data, dir]);
    step("tier 2, nine engines", "dotnet", ["test", path.join(root, "sidecar", "Querithm.Tests"), "-c", "Release", "--nologo", "--filter", "FullyQualifiedName~CompletionBenchTests.Answers_the_replays_requests"],
      { env: { ...process.env, QUERITHM_BENCH_COMPLETION: dir } });
    step("replay, scores", process.execPath, [bundle, "score", data, dir]);
    const read = (f) => JSON.parse(readFileSync(path.join(dir, f), "utf8"));
    return { score: read("score.json"), fixtures: read("fixtures.json") };
  } finally {
    if (!process.env.QUERITHM_BENCH_COMPLETION_KEEP) rmSync(dir, { recursive: true, force: true });
  }
}

const p95 = (a) => { const s = [...a].sort((x, y) => x - y); return s.length ? s[Math.min(s.length - 1, Math.ceil(s.length * 0.95) - 1)] : NaN; };
const round = (x) => Math.round(x * 100) / 100;
const caseText = (c) => `${c.query} \`${c.at}\` ${c.row}: ${c.why}${c.times > 1 ? ` (${c.times}×)` : ""}`;

/** The hold-out set's result per engine, apart from the corpus' metrics: what each list lacks (completion/holdout.ts). */
export const holdoutOfRun = ({ score }) => score.holdout;

/**
 * The run as §14's metrics: [id, value, extra fields of the result]. An `exact` one is the same for a commit on any
 * machine, and is held to the committed baseline by its rule (completion/baseline.mjs ALLOWED): a "share" of misses, a
 * "count" of wrong insertions, or a number "perThousand" characters.
 */
export function completionResults({ score, fixtures }) {
  const exact = (id, key, extra = {}, rule = "share") => [id, score.all[key], { exact: rule, parts: Object.fromEntries(score.engines.map((e) => [e.file, e.summary[key]])), ...extra }];
  const slowest = (id, parts, extra = {}) => {
    const worst = Object.entries(parts).sort((a, b) => b[1] - a[1])[0];
    return [id, worst[1], { slowest: worst[0], parts, ...extra }];
  };
  const times = (key) => Object.fromEntries(score.engines.map((e) => [e.file, round(p95(e[key]))]));
  const sum = (f) => score.engines.reduce((n, e) => n + f(e), 0);
  const kinds = { all: score.kinds, ...Object.fromEntries(score.engines.map((e) => [e.file, e.kinds])) };
  return [
    // Per kind of position, `start` and `typed`: [positions, first %, top five %, no list %].
    exact("43start", "startFirst", { queries: sum((e) => e.queries), words: sum((e) => e.words), kinds: Object.fromEntries(Object.entries(kinds).map(([k, v]) => [k, Object.fromEntries(Object.entries(v).map(([kind, c]) => [kind, `start ${c.start.join(" / ")} · typed ${c.typed.join(" / ")}`]))])) }),
    exact("43start5", "startTop5"),
    exact("43typed", "typedFirst"),
    exact("43typed5", "typedTop5"),
    exact("43before", "beforeFirst"),
    exact("43before5", "beforeTop5"),
    exact("43keys", "keys", { detail: Object.fromEntries(score.engines.map((e) => [e.file, e.keys])) }),
    exact("43wrong", "wrongIntended", { cases: score.engines.flatMap((e) => e.wrongIntended.map(caseText)) }, "count"),
    exact("43tab", "wrongTop", { positionsWithList: sum((e) => e.topRows), cases: score.engines.flatMap((e) => e.wrongTop.map(caseText)) }, "count"),
    exact("43foreign", "wrongGuess", {}, "count"),
    // extra.ts: percent of the positions whose right row is not the first (not in the first five where nothing is typed).
    ...(() => {
      const engines = Object.entries(score.extra);
      const misses = (pick, hits) => { const c = (es) => es.reduce((a, [, e]) => { const s = pick(e); return [a[0] + s.positions, a[1] + s[hits]]; }, [0, 0]); const pc = ([all, hit]) => (all ? round((100 * (all - hit)) / all) : 0); return { value: pc(c(engines)), parts: Object.fromEntries(engines.map((e) => [e[0], pc(c([e]))])) }; };
      const metric = (id, pick, hits, more = {}) => { const m = misses(pick, hits); return [id, m.value, { exact: "share", parts: m.parts, ...more }]; };
      return [
        metric("43used", (e) => e.used.typed, "first", { withoutHistory: misses((e) => e.unused.typed, "first").value }),
        metric("43usedstart5", (e) => e.used.start, "top5", { withoutHistory: misses((e) => e.unused.start, "top5").value }),
        metric("43typo", (e) => e.typo, "top5", { names: engines.reduce((n, [, e]) => n + e.typo.positions, 0), functions: misses((e) => e.typoFunctions, "top5").value, missed: engines.flatMap(([, e]) => e.typoMissed).slice(0, 200) }),
      ];
    })(),
    ["43holdout", Object.values(score.holdout).reduce((n, h) => n + Object.keys(h.missing).length, 0), {
      exact: "count", parts: Object.fromEntries(Object.entries(score.holdout).map(([file, h]) => [file, Object.keys(h.missing).length])),
      statements: Object.values(score.holdout).reduce((n, h) => n + h.statements, 0), words: Object.values(score.holdout).reduce((n, h) => n + h.words, 0),
    }],
    exact("43empty", "empty"),
    // Guesses at a word of the corpus (measure.ts) and at one of the engine's own words (extra.ts).
    (() => {
      const parts = Object.fromEntries(score.engines.map((e) => [e.file, e.summary.guessed + score.extra[e.file].wordsGuessed.length]));
      const extras = Object.values(score.extra);
      return ["43guess", Object.values(parts).reduce((a, b) => a + b, 0), { exact: "count", parts, words: extras.reduce((n, e) => n + e.words, 0), cases: extras.flatMap((e) => e.wordsGuessed).slice(0, 200) }];
    })(),
    ["43alias", Object.values(score.extra).reduce((n, e) => n + e.bareAliases.length, 0), {
      exact: "count", parts: Object.fromEntries(Object.entries(score.extra).map(([file, e]) => [file, e.bareAliases.length])),
      positions: Object.values(score.extra).reduce((n, e) => n + e.aliases, 0), cases: Object.values(score.extra).flatMap((e) => e.bareAliases).slice(0, 200),
    }],
    exact("43requests", "requests", { fastTyping: Math.round((1000 * sum((e) => e.requests.fast)) / sum((e) => e.requests.characters)), afterSpace: Math.round((1000 * sum((e) => e.requests.afterSpace)) / sum((e) => e.requests.characters)), characters: sum((e) => e.requests.characters) }, "perThousand"),
    slowest("43tier1", times("tier1Ms"), { mergeAndMonacoOrder: times("listMs") }),
    slowest("43tier2", times("tier2Ms")),
    slowest("43tier2large", fixtures.large),
    slowest("43tier2ctes", fixtures.ctes),
    slowest("5e", fixtures.declarations),
  ];
}
