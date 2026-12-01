#!/usr/bin/env node
// Review gate for Claude Code (SessionStart + Stop hooks, see .claude/settings.json).
//
// Rule: Claude may stop only after a review round that changed no code.
//   SessionStart  -> remember each repo's fingerprint as "already reviewed"
//                    (so pre-existing user changes never force a review).
//   Stop          -> fingerprint unchanged since the last review  -> allow stop.
//                    fingerprint changed and rounds < MAX_ROUNDS  -> block, ask for /review-fix.
//                    rounds reached MAX_ROUNDS                    -> allow stop, warn the user.
// Repos checked: the project root ($CLAUDE_PROJECT_DIR) and the repo of the current
// cwd (e.g. a worktree), each with its own state. Fingerprint = HEAD's tree id +
// diff vs HEAD + untracked files, so commits and branch switches count as changes.
// Fails open: any error (not a git repo, git missing, timeout, state not writable)
// allows the stop — and on Stop says so in a systemMessage, never silently.

import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const EMPTY_TREE = '4b825dc642cb6eb9a060e54bf8d69288fbee4904';
const MAX_ROUNDS = (() => {
  const raw = (process.env.REVIEW_GATE_MAX_ROUNDS ?? '').trim();
  const n = /^\d+$/.test(raw) ? Number(raw) : NaN;
  return Number.isInteger(n) && n >= 1 && n <= 10 ? n : 3;
})();
const STATE_DIR = process.env.REVIEW_GATE_STATE_DIR ?? join(tmpdir(), 'querithm-review-gate');
// One overall deadline keeps the whole run inside the 30 s hook timeout in settings.json.
const DEADLINE = Date.now() + 22_000;
const READ_BUDGET_BYTES = 128 * 1024 * 1024; // total untracked bytes read per repo
const HUGE_FILE_BYTES = 16 * 1024 * 1024; // above this: size + mtime only

function readStdin() {
  try {
    return JSON.parse(readFileSync(0, 'utf8') || '{}');
  } catch {
    return {};
  }
}

function git(cwd, args) {
  const left = DEADLINE - Date.now();
  if (left <= 0) throw new Error('time limit reached');
  return execFileSync('git', args, {
    cwd,
    timeout: Math.min(8_000, left),
    maxBuffer: 512 * 1024 * 1024,
    stdio: ['ignore', 'pipe', 'ignore'],
  });
}

// Length-prefixed framing: moving bytes between sections/files can't collide.
function frame(h, tag, data) {
  const buf = typeof data === 'string' ? Buffer.from(data, 'utf8') : data;
  h.update(`${tag}\0${buf.length}\0`);
  h.update(buf);
}

function repoRoot(dir) {
  return git(dir, ['rev-parse', '--show-toplevel']).toString('utf8').trim();
}

// Never touches the index or the object store.
function fingerprint(root) {
  let tree = EMPTY_TREE; // repo with no commits yet
  try {
    tree = git(root, ['rev-parse', '--verify', '--quiet', 'HEAD^{tree}']).toString('utf8').trim();
  } catch {
    // keep EMPTY_TREE
  }
  const h = createHash('sha256');
  frame(h, 'tree', tree);
  frame(h, 'diff', git(root, ['diff', tree, '--binary', '--no-ext-diff', '--no-textconv']));
  const untracked = git(root, ['ls-files', '--others', '--exclude-standard', '-z'])
    .toString('utf8')
    .split('\0')
    .filter(Boolean)
    .sort();
  let budget = READ_BUDGET_BYTES;
  for (const rel of untracked) {
    if (Date.now() > DEADLINE) throw new Error('time limit reached');
    frame(h, 'path', rel);
    if (rel.endsWith('/')) continue; // nested repo / worktree: counts by name only
    try {
      const st = statSync(join(root, rel));
      if (!st.isFile()) continue;
      if (st.size > HUGE_FILE_BYTES || st.size > budget) {
        frame(h, 'meta', `${st.size}:${st.mtimeMs}`);
      } else {
        budget -= st.size;
        frame(h, 'body', readFileSync(join(root, rel)));
      }
    } catch {
      frame(h, 'gone', ''); // deleted between listing and reading
    }
  }
  return h.digest('hex');
}

function statePath(sessionId) {
  const safe = String(sessionId ?? 'default').replace(/[^A-Za-z0-9_-]/g, '_').slice(0, 128);
  return join(STATE_DIR, `${safe}.json`);
}

// State file: { roots: { "<repo root>": { reviewed: "<fp>", rounds: <int> } } }
function loadState(path) {
  try {
    const s = JSON.parse(readFileSync(path, 'utf8'));
    return s && typeof s.roots === 'object' && s.roots !== null ? s : { roots: {} };
  } catch {
    return { roots: {} };
  }
}

function entryFor(state, root) {
  const e = state.roots[root];
  if (!e || typeof e.reviewed !== 'string') return null;
  return { reviewed: e.reviewed, rounds: Number.isInteger(e.rounds) && e.rounds >= 0 ? e.rounds : 0 };
}

// Atomic: write a temp file, then rename over the old one.
function saveState(path, state) {
  mkdirSync(STATE_DIR, { recursive: true });
  const tmp = `${path}.${process.pid}.tmp`;
  writeFileSync(tmp, JSON.stringify(state));
  renameSync(tmp, path);
}

function firstLine(e) {
  return String(e?.message ?? e).split('\n')[0].slice(0, 200);
}

function main() {
  const input = readStdin();
  const event = input.hook_event_name;
  if (event !== 'SessionStart' && event !== 'Stop') return;
  const isStop = event === 'Stop';
  const warnings = [];
  const emit = (obj) => {
    if (warnings.length) obj.systemMessage = warnings.join(' | ');
    if (Object.keys(obj).length) process.stdout.write(JSON.stringify(obj));
  };

  // Which repos to check: the project root and the cwd's repo (deduplicated).
  const dirs = [process.env.CLAUDE_PROJECT_DIR, input.cwd || process.cwd()].filter(Boolean);
  const roots = new Map(); // root -> fingerprint
  for (const dir of dirs) {
    try {
      const root = resolve(repoRoot(dir));
      if (!roots.has(root)) roots.set(root, fingerprint(root));
    } catch (e) {
      warnings.push(`Review gate skipped ${dir} (could not read git state): ${firstLine(e)}`);
    }
  }

  const path = statePath(input.session_id);
  const state = loadState(path);
  const changed = []; // [root, fp, rounds]

  for (const [root, fp] of roots) {
    const entry = entryFor(state, root);
    if (!isStop) {
      // Fresh session, or a resume with no review in progress: changes made outside
      // this session are the user's, not ours — take them as the baseline.
      // On compact (or a resume mid-review) keep the existing state.
      if (!entry || (input.source === 'resume' && entry.rounds === 0)) state.roots[root] = { reviewed: fp, rounds: 0 };
    } else if (!entry) {
      // First time this repo is seen in the session: no baseline to compare with.
      state.roots[root] = { reviewed: fp, rounds: 0 };
      warnings.push(`Review gate: first time seeing ${root} in this session — changes already made there were not gated.`);
    } else if (entry.reviewed === fp) {
      state.roots[root] = { reviewed: fp, rounds: 0 }; // reviewed and unchanged
    } else {
      changed.push([root, fp, entry.rounds]);
    }
  }

  let block = null;
  if (isStop && changed.length) {
    if (changed.some(([, , rounds]) => rounds >= MAX_ROUNDS)) {
      for (const [root, fp] of changed) state.roots[root] = { reviewed: fp, rounds: 0 };
      warnings.push(
        `Review gate: stopped after ${MAX_ROUNDS} review rounds while code was still changing. ` +
          'The last fixes were not re-reviewed — check the remaining issues in the final report.',
      );
    } else {
      let round = 0;
      for (const [root, fp, rounds] of changed) {
        state.roots[root] = { reviewed: fp, rounds: rounds + 1 };
        round = Math.max(round, rounds + 1);
      }
      block = round;
    }
  }

  try {
    saveState(path, state);
  } catch (e) {
    // Never block without a recorded round — otherwise the cap could never be reached.
    if (isStop) {
      warnings.push(`Review gate skipped (could not save state in ${STATE_DIR}): ${firstLine(e)}`);
      emit({});
    }
    return;
  }

  if (!isStop) return;
  if (block === null) return emit({});
  emit({
    decision: 'block',
    reason:
      `Review gate round ${block}/${MAX_ROUNDS}: the code changed since the last review ` +
      `(${changed.map(([r]) => r).join(', ')}). ` +
      'Before finishing, run the /review-fix skill on the current diff: review it with a fresh subagent ' +
      'against the 6-point checklist, fix every confirmed in-scope issue, run the relevant tests, then stop. ' +
      'If the review finds nothing to fix, change no files and stop — that ends the loop. ' +
      'If this turn changed no code that needs review (e.g. only docs you were asked to write, or a commit of ' +
      'already-reviewed code), say so briefly and stop.',
  });
}

main();
