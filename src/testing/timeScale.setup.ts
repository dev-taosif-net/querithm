// Vitest setup: Testing Library's async waits (findBy* / waitFor) end after 5 s, not its own 1 s, times
// QUERITHM_TEST_TIME_SCALE (ci.yml sets 4 on the slow macos-15-intel runner, 1 elsewhere; the sidecar tests' TestTime). They
// only end a wait for what never comes: a 300 ms debounce plus a render missed 1 s there (RenameDialog, CI run 43577279333),
// and a toast did beside other programs' load (Palette, 2026-12-16). Loaded only where there is a document, so
// node-environment test files do not pay for it.
export const timeScale = Math.max(1, Number(process.env.QUERITHM_TEST_TIME_SCALE) || 1);

if (typeof document !== "undefined") {
  const { configure } = await import("@testing-library/react");
  configure({ asyncUtilTimeout: 5_000 * timeScale });
}
