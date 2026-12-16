// The committed baseline of the completion benchmark (bench/completion-baseline.json): what its accuracy numbers are held
// to. They are the same for a commit on every machine, so there is no noise to allow for, and no earlier run to look for.
import { createHash } from "node:crypto";
import { existsSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, "..", "..", "..");
export const BASELINE = path.join(root, "bench", "completion-baseline.json");
/** Per word of the hold-out set that some list lacks: at how many of its lengths. */
export const HOLDOUT = path.join(root, "bench", "completion-holdout.json");
export const UPDATE = "pnpm bench -- --completion --update-baseline";

/**
 * How much worse each kind of number may get, overall and on one engine. A share of misses is in points (one engine's
 * moves more: it has about a ninth of the positions); a count of wrong insertions may not grow at all; requests are per
 * 1,000 characters, so ten times a share's.
 */
export const ALLOWED = { share: { all: 0.5, part: 1.5 }, count: { all: 0, part: 0 }, perThousand: { all: 5, part: 15 } };

function hashOf(files) {
  const h = createHash("sha256");
  for (const f of files) h.update(`${path.relative(root, f).replaceAll("\\", "/")}\n${readFileSync(f, "utf8").replace(/\r\n/g, "\n")}\n`);
  return h.digest("hex").slice(0, 16);
}

/** What the numbers depend on beside the product: the corpus, and the code that reads, asks and judges. */
export function benchHash() {
  const list = (dir, ext) => readdirSync(path.join(here, dir)).filter((f) => f.endsWith(ext)).sort().map((f) => path.join(here, dir, f));
  return {
    corpus: hashOf([...list("schemas", ".txt"), ...list("queries", ".sql"), ...list("holdout", ".sql")]),
    scorer: hashOf([...list(".", ".ts"), path.join(here, "..", "completion.mjs"), path.join(root, "sidecar", "Querithm.Tests", "CompletionBenchTests.cs")]),
  };
}

/** The baseline a run would leave: its exact metrics, overall and per engine. */
export function baselineOf(results, hash) {
  const exact = Object.entries(results).filter(([, r]) => r?.exact && Number.isFinite(r.value));
  return { ...hash, metrics: Object.fromEntries(exact.map(([id, r]) => [id, { value: r.value, parts: r.parts ?? {} }])) };
}

/** The hold-out's file a run would leave, one statement a line: `"pg#3": "7:2 12e:1"` (word 7 lacks 2 lengths, word 12 edited 1). */
export function holdoutOf(holdout, hash) {
  const engines = Object.fromEntries(Object.entries(holdout).map(([file, h]) => {
    const by = {};
    for (const [id, n] of Object.entries(h.missing)) { const at = id.lastIndexOf(":"); (by[id.slice(0, at)] ??= []).push(`${id.slice(at + 1)}:${n}`); }
    return [file, Object.fromEntries(Object.entries(by).map(([s, words]) => [s, words.join(" ")]))];
  }));
  return { ...hash, engines };
}

/**
 * The words a list held when the file was written and lacks now, at any of their lengths: each is a regression, whatever
 * else was gained. `found`: the other way round. Not compared without a file of the same corpus and scorer.
 */
export function compareHoldout(holdout, old, hash) {
  if (!old || old.corpus !== hash.corpus || old.scorer !== hash.scorer) return { compared: false, lost: [], found: 0 };
  const lost = [];
  let found = 0;
  for (const [file, h] of Object.entries(holdout)) {
    const before = new Map(Object.entries(old.engines[file] ?? {}).flatMap(([s, words]) => words.split(" ").map((w) => { const at = w.indexOf(":"); return [`${s}:${w.slice(0, at)}`, Number(w.slice(at + 1))]; })));
    for (const [id, n] of Object.entries(h.missing)) if (n > (before.get(id) ?? 0)) lost.push({ engine: file, id, where: h.where[id] });
    for (const [id, n] of before) if (n > (h.missing[id] ?? 0)) found++;
  }
  return { compared: true, lost, found };
}

export const readHoldoutFile = () => (existsSync(HOLDOUT) ? JSON.parse(readFileSync(HOLDOUT, "utf8")) : null);
export const writeHoldoutFile = (holdout) => writeFileSync(HOLDOUT, JSON.stringify(holdout, null, 1) + "\n");

export const readBaseline = () => (existsSync(BASELINE) ? JSON.parse(readFileSync(BASELINE, "utf8")) : null);
export const writeBaseline = (baseline) => writeFileSync(BASELINE, JSON.stringify(baseline, null, 2) + "\n");

/**
 * The run against the baseline: what got `worse` by more than ALLOWED, what `slipped` (worse, within it: printed on every
 * run, so many small losses are not taken over unseen), and what got better at all (the baseline is then due in the same
 * commit: until it is rewritten, the gain can be lost unseen). Against a baseline of another corpus or scorer the lines are
 * there to read, and `compared` false says they are no regressions.
 */
export function compareWithBaseline(results, baseline, hash) {
  const none = (why) => ({ compared: false, why, worse: [], slipped: [], better: [] });
  if (!baseline) return none("there is no baseline");
  const why = baseline.corpus !== hash.corpus ? "the baseline is of another corpus" : baseline.scorer !== hash.scorer ? "the baseline is of another scorer" : "";
  const worse = [], slipped = [], better = [];
  for (const [id, r] of Object.entries(results)) {
    const old = baseline.metrics[id];
    if (!r?.exact || !old || !Number.isFinite(r.value)) continue;
    const hold = (name, value, before, allowed) => {
      if (!Number.isFinite(value) || !Number.isFinite(before)) return;
      const line = { id: name, metric: r.metric, unit: r.unit, from: before, to: value };
      if (value - before > allowed + 1e-9) worse.push(line);
      else if (value > before) slipped.push(line);
      else if (value < before) better.push(line);
    };
    hold(id, r.value, old.value, ALLOWED[r.exact].all);
    for (const [part, value] of Object.entries(r.parts ?? {})) hold(`${id} ${part}`, value, old.parts?.[part], ALLOWED[r.exact].part);
  }
  return { compared: !why, ...(why ? { why } : {}), worse, slipped, better };
}
