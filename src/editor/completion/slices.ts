// Work on a whole schema that no keystroke waits for (completion Phase 2 slices 3 and 4): done a slice at a time, the page's
// other work between two slices.

/** The longest one slice runs (ms): less than a frame, with the keystroke's own work beside it. */
const SLICE_MS = 5;

/**
 * Runs `steps` to its end in slices; `held` is asked before each: false stops it (the schema was replaced). Resolves with
 * whether it ended. The generator may be run on, or ended, by someone who needs its result at once.
 */
export function inSlices(steps: Iterator<void>, held: () => boolean): Promise<boolean> {
  return new Promise((resolve, reject) => {
    const run = () => {
      try {
        if (!held()) return resolve(false);
        for (const until = performance.now() + SLICE_MS; performance.now() < until;) if (steps.next().done) return resolve(true);
      } catch (e) {
        return reject(e instanceof Error ? e : new Error(String(e)));
      }
      setTimeout(run, 0);
    };
    setTimeout(run, 0); // never in the caller's own turn: it may be a keystroke
  });
}
