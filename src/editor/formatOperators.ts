// Where an operator of the script begins and ends, for Format: a blank inside one breaks it. The editor's lexer cuts a run of signs by a short
// list per engine (`<->` is `<` and `->` on DuckDB). That is enough for completion, which reads it at every key, so the rest is done here.
import type { Dialect } from "../ipc/contract";
import type { Token } from "./completion/lexer";

/** The signs of PostgreSQL's operators. An operator with a SPECIAL one may end in `+` or `-`: `@-` is one, `*-` is `*` and `-`. */
const SIGNS = "+-*/<>=~!@#%^&|`?", SPECIAL = "~!@#%^&|`?";
/** Any run of the signs is one operator there, also one the user made; DuckDB's scanner is PostgreSQL's, but for `#1`, a column by its place. */
const takesRuns = (dialect: Dialect) => dialect === "pg" || dialect === "duckDb";
/** The operators of the other engines that the lexer's list cuts. */
const LONGER: Partial<Record<Dialect, readonly string[]>> = {
  cockroachDb: ["<=>", "<->", "<#>", "<<=", ">>=", "||/", "!~*", "?|", "?&", "|/", "//", "@@", "@?", "#-"],
  oracle: ["<=>", "<->", "<#>"],
  clickHouse: ["<=>"],
};
/** The signs that begin an operand, so that one behind an operator is not a part of it: `a=-1`, Oracle's `a=&value`, psql's `a=:'value'`. */
const FIRST: Partial<Record<Dialect, readonly string[]>> = { cockroachDb: ["|/", "||/"], oracle: ["&", "&&"] };
const BEFORE_OPERAND = ["-", "+", "~", "!", "@", ":"];

const isSigns = (s: string, dialect: Dialect) => [...s].every((c) => SIGNS.includes(c)) && !(dialect === "duckDb" && s.includes("#"));

/** Whether `s` is an operator that wholeOperators finds and the formatter's library may not know. */
export const isOwnOperator = (s: string, dialect: Dialect): boolean => (takesRuns(dialect) ? isSigns(s, dialect) : !!LONGER[dialect]?.includes(s));

/** A sign that may be a part of an operator: the lexer gives brackets the same kind. */
export const isSign = (t: Token | undefined): t is Token => t?.kind === "operator" && !"[]{}".includes(t.value);

/** Whether two signs side by side say the same with a blank between them as without one. */
export function standAlone(a: string, b: string, dialect: Dialect): boolean {
  // `::`, `:::` and `:=` are operators; nothing goes on a `:=`.
  return a.endsWith(":") ? b[0] !== ":" && b[0] !== "=" : a === ":=" || BEFORE_OPERAND.includes(b) || !!FIRST[dialect]?.includes(b);
}

/** Whether an operand, no operator, stands behind `before`: a `?` is a value there, else JSON's operator (CockroachDB) or `a ? b : c` (ClickHouse). */
const beginsOperand = (before: Token | undefined) => !before || before.kind === "keyword" || (before.kind === "operator" ? isSign(before) : before.kind === "punct" && "(,".includes(before.value));

/** `tokens` of `text` with each operator in one token, and DuckDB's `#1` too. The `*` of `t.*` is no operator, and a `?` for a value neither. */
export function wholeOperators(text: string, tokens: readonly Token[], dialect: Dialect): Token[] {
  const out: Token[] = [], runs = takesRuns(dialect), longer = LONGER[dialect] ?? [];
  let before: Token | undefined;
  /** One token of those from `i` on that begin before `end`; the index behind them. */
  const join = (i: number, end: number, kind: Token["kind"] = "operator"): number => {
    const { start } = tokens[i];
    let to = i + 1;
    while (tokens[to]?.start < end) to++;
    out.push((before = to === i + 1 ? tokens[i] : { kind, start, end: tokens[to - 1].end, upper: "", value: text.slice(start, tokens[to - 1].end) }));
    return to;
  };
  for (let i = 0; i < tokens.length;) {
    const t = tokens[i], next = tokens[i + 1];
    if (t.kind !== "operator") {
      out.push(t);
      if (t.kind !== "comment") before = t;
      i++;
    } else if (t.value === "*" && before?.value === "." && before.kind === "punct" && !(runs && next?.start === t.end && next.kind === "operator" && isSigns(next.value, dialect))) {
      // PostgreSQL has operators like `pg_catalog.*<>`, and reads `t.*=u.*` that way too.
      out.push((before = { ...t, kind: "punct" }));
      i++;
    } else if (t.value === "?" && (dialect === "mySql" || (!runs && beginsOperand(before)))) {
      out.push((before = { ...t, kind: "param" }));
      i++;
    } else if (dialect === "duckDb" && t.value === "#" && next?.kind === "number" && next.start === t.end) i = join(i, next.end, "param");
    else if (runs && isSigns(t.value, dialect)) {
      let to = i + 1;
      while (tokens[to]?.kind === "operator" && tokens[to].start === tokens[to - 1].end && isSigns(tokens[to].value, dialect)) to++;
      const { end } = tokens[to - 1];
      let special = end - 1, other = end - 1;
      while (special >= t.start && !SPECIAL.includes(text[special])) special--;
      while (other >= t.start && "+-".includes(text[other])) other--;
      while (i < to) i = join(i, special >= tokens[i].start ? end : Math.max(other, tokens[i].start) + 1);
    } else {
      const op = longer.find((o) => o.length > t.end - t.start && text.startsWith(o, t.start)), end = t.start + (op?.length ?? 0);
      let to = i;
      while (op && tokens[to]?.end < end) to++;
      i = join(i, op && tokens[to]?.end === end ? end : t.end);
    }
  }
  return out;
}
