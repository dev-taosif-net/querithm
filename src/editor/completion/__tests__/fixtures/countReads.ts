import type { Token } from "../../lexer";

// Work counted instead of timed: the same on any machine (ARCHITECTURE §16 "Timing tests that count work").

/** Counts how often `field` of any of `objects` is read from now on. The objects themselves stay what they were. */
export function countReads<T extends object>(objects: readonly T[], field: keyof T): { reads: number } {
  const count = { reads: 0 };
  for (const o of objects) {
    let value = o[field];
    Object.defineProperty(o, field, { enumerable: true, configurable: true, get: () => { count.reads++; return value; }, set: (v: T[keyof T]) => { value = v; } });
  }
  return count;
}

/**
 * How often `run` looks at the tokens further than `near` from the cursor, at any of their fields, as a share of how many they
 * are: one pass over the script that reads one field is 1.
 */
export function farPasses(code: readonly Token[], offset: number, run: () => void, near = 2_000): number {
  let at = code.findIndex((t) => t.start >= offset);
  if (at < 0) at = code.length;
  const far = code.filter((_, i) => Math.abs(i - at) > near);
  if (far.length < 10 * near) throw new Error(`the script is too short to tell: ${far.length} tokens`);
  const counts = (["kind", "start", "end", "upper", "value"] as const).map((f) => countReads(far, f));
  run();
  return counts.reduce((n, c) => n + c.reads, 0) / far.length;
}
