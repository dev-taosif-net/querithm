// The formula protection of the CSV and TSV exports, a result's and a chart's (setting exportFormulaGuard).
/** What a spreadsheet starts a formula with, the full-width forms included (some programs read them alike). */
const FORMULA_START = "=+-@\uff1d\uff0b\uff0d\uff20";
const PLAIN_NUMBER = /^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$/;

/**
 * A text that a spreadsheet would run as a formula, with `'` before it: it starts with `=`, `+`, `-` or `@`, also after
 * tabs or line breaks (some programs drop them). A text that is a plain number ("-5") stays: it is read as that number.
 */
export function guardFormula(v: string): string {
  let i = 0;
  while (i < v.length && (v[i] === "\t" || v[i] === "\r" || v[i] === "\n")) i++;
  return i < v.length && FORMULA_START.includes(v[i]) && !PLAIN_NUMBER.test(v) ? `'${v}` : v;
}
