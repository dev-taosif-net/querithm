---
name: qrm-release
description: Release Querithm — take everything on dev since the last release tag, bump the version (given, or next patch), write user-friendly release notes, fast-forward main, push, wait for CI on main, tag vX.Y.Z, watch release.yml, and fix any CI/release failure until the release is published. Use only when the user types /qrm-release [version].
argument-hint: "[X.Y.Z — blank = next patch]"
disable-model-invocation: true
---

# /qrm-release — dev → main → tag → published

Version argument: **$ARGUMENTS**

The user typing this command **is** the approval to commit, push dev and main, and push the tag. Don't ask again for
those. Still stop and ask before: force-pushing any branch, deleting/moving a tag whose release is already published,
or skipping/weakening a check.

## How releases work here (don't change it)
- `main` only moves by **fast-forward** to `dev`. Never merge main into dev, never rewrite main.
- `ci.yml` runs on every push to main. `release.yml` runs on a `v*` tag and its `gate` job requires: tagged commit on
  main **and** a successful `ci.yml` run on that exact commit. Then build → sign → publish (to the releases repo).
- Version lives in 4 places and must match the tag: `package.json`, `src-tauri/tauri.conf.json`,
  `src-tauri/Cargo.toml`, and the `querithm` entry in `src-tauri/Cargo.lock` (hand-edit; no local Rust toolchain).
- Release commit message: `release: X.Y.Z`. Tag: annotated `vX.Y.Z`, message `Querithm X.Y.Z`.
- Notes: `docs/release-notes/vX.Y.Z.md`, written to CLAUDE.md §6 (easy English, no jargon, grouped by area, new →
  improvements → fixes, things users must act on called out). Use the previous notes file as the style model.

## Step 1 — Preconditions
- `git fetch origin --tags`. On branch `dev`, working tree clean (if not clean: stop, show `git status`, ask).
- `dev` up to date with `origin/dev` (pull --ff-only if behind; stop if diverged).
- `origin/main` is an ancestor of `dev` (`git merge-base --is-ancestor origin/main dev`). If not, stop and explain.
- `gh auth status` works.

## Step 2 — Version
- Last release = `git describe --tags --abbrev=0 --match "v*"`.
- Argument given → validate `X.Y.Z` (or `X.Y.Z-pre`), must be greater than the last tag and not already a tag.
- Blank → next patch of the last tag (0.1.7 → 0.1.8).
- Nothing new since the last tag (`git log <last>..dev` empty) → say so and stop.

## Step 3 — Local gate
Run `pnpm typecheck` and `pnpm test`. Red → fix on dev (with a regression test), commit `fix: …`, re-run until green.
Run the UI smoke if the release includes UI workflow changes. Note anything you couldn't run locally (Docker IT, Rust).

## Step 4 — Notes + bump
- Read `git log <last>..dev` (and the diffs where the message is unclear). Write `docs/release-notes/vX.Y.Z.md` for
  users, not developers.
- Bump the 4 version places. Commit both together: `release: X.Y.Z`.

## Step 5 — Push dev, fast-forward main
```
git push origin dev
git push origin dev:main        # fast-forward only; a rejection means main moved — stop and investigate
```

## Step 6 — Wait for CI on main
- Find the run: `gh run list --workflow ci.yml --branch main --commit <sha> --json databaseId,status,conclusion`.
- `gh run watch <id> --exit-status` in the background (it can take up to ~2 h); don't poll in a tight loop.
- **Failed** → `gh run view <id> --log-failed`, find the real cause, fix it on dev with a test (never disable, skip, or
  loosen a check or timeout just to pass), keep the release commit's version, commit `fix(ci): …`, push dev, push
  `dev:main` again, watch the new run. Repeat until green. Flaky test? Prove it (re-run once with
  `gh run rerun <id> --failed`); if it fails again, fix it for real.

## Step 7 — Tag
Only on the commit whose CI passed:
```
git tag -a vX.Y.Z -m "Querithm X.Y.Z" <green-sha>
git push origin vX.Y.Z
```

## Step 8 — Watch release.yml until published
- Watch the `release` run for the tag (`gh run list --workflow release.yml --branch vX.Y.Z`).
- **Fails before the `publish` job succeeded** (nothing published yet): fix on dev, push dev, push `dev:main`, wait for
  CI green on the new commit, then move the tag to it (`git tag -fa vX.Y.Z -m "Querithm X.Y.Z" <new-sha>`,
  `git push origin -f vX.Y.Z`). Moving an unpublished tag is part of this command's approval.
- **Infra/transient failure** (runner lost, network, timeout with no code cause) → `gh run rerun <id> --failed`.
- **Fails after a release was published**, or the fix needs a code change to an already published release → do **not**
  move the tag; ask the user whether to ship the fix as the next patch.
- Missing secret (e.g. `RELEASES_REPO_TOKEN`, signing key) → can't be fixed from code: stop and tell the user exactly
  which secret.
- Done when the `publish` job is green. Confirm with
  `gh release view vX.Y.Z --repo dev-taosif-net/querithm-releases`.

## Step 9 — Report
Version, release link, commits included (count), CI runs needed and every fix made on the way (one line each), anything
skipped and why. Switch back to `dev` at the end.
