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
