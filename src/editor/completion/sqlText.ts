// Token-based SQL text helpers for the UI (execute current statement, USE detection, parameter prompts,
// hover / go-to-definition). Built on the tier-1 tokenizer (§15 rule 6: never regex over raw query text).
import type { Dialect, SnapObject } from "../../ipc/contract";
import type { SchemaIndex, TableInScope } from "./types";
import { getStream, isSpace, type Token, type TokenStream } from "./lexer";
import { sqlRegionAtOffset } from "./sqlRegion";
import { CONTINUATION_PREV, statementKeywords } from "./keywords";
import {
  collectVariables, isNameTok, isOp, isPunct, lastStartingBefore, locateStatement, scan, W,
} from "./scanner";
import { ALL_KINDS, findObject, tableHit, type TableHit } from "./schemaIndex";
import { assertNever, DIALECTS, foldIdentifier, knownDialect, nameKey, pgFamily } from "../../engines";
import { cqlParams } from "./cqlParams";
import { cqlStatementAt } from "./cqlStatements";
import { oracleBinds, oracleStatementAt } from "./oracleStatements";

const norm = knownDialect;
/** The prefixes that mark a variable or parameter name under the cursor (hover shows it as one). */
const VARIABLE_PREFIXES: Record<Dialect, string[]> = pgFamily({ tsql: ["@"], pg: ["$", ":"], sqlite: ["?", ":", "@", "$"], mySql: ["@"], duckDb: ["$", "?"], oracle: [":"], clickHouse: [], cql: [":", "?"] });

/** Offsets of the statement around `offset` (for "execute current statement"); empty range at offset if none. */
export function statementBoundsAt(text: string, offset: number, dialect: Dialect): { start: number; end: number } {
  const src = typeof text === "string" ? text : "";
  const off = Math.max(0, Math.min(Number.isFinite(offset) ? offset : 0, src.length));
  try {
    // Oracle: SQL*Plus boundaries (a PL/SQL unit runs to its / line, ; inside it ends nothing), as the sidecar splits.
    if (norm(dialect) === "oracle") return oracleStatementAt(src, off) ?? { start: off, end: off };
    // CQL: only `;` ends a statement, and a batch is one, its writes included.
    if (norm(dialect) === "cql") return cqlStatementAt(src, off) ?? { start: off, end: off };
    const T = getStream(src, norm(dialect)).code;
    let k = lastStartingBefore(T, off);
    if (k >= 0 && T[k].end < off) {
      // Cursor in whitespace: prefer the statement starting right at / later on the cursor's line.
      const next = T[k + 1];
      const gapBefore = src.slice(T[k].end, off);
      if (next && (next.start === off || (gapBefore.includes("\n") && !src.slice(off, next.start).includes("\n")))) k = k + 1;
      else if (isPunct(T[k], ";")) k = k - 1;
    } else if (k >= 0 && isPunct(T[k], ";") && off >= T[k].end) {
      k = k - 1;
    }
    if (k >= 0 && T[k].kind === "go") {
      const next = T[k + 1];
      if (!next || next.kind === "go") return { start: off, end: off };
    }
    // When the cursor token itself starts a statement, locate from it (k points at it, so it is "before" the cursor).
    const loc = locateStatement(T, k, -1, norm(dialect), src);
    if (loc.start < 0) return { start: off, end: off };
    return { start: T[loc.start].start, end: T[loc.end].end };
  } catch {
    return { start: off, end: off };
  }
}

/** The database named by the last `USE db` in the text, as the server reads the name (dialects with a USE statement: T-SQL, MySQL, CQL). */
export function detectUse(text: string, dialect: Dialect): string | undefined {
  const d = norm(dialect);
  if (!DIALECTS[d].useStatement || typeof text !== "string") return undefined;
  try {
    const T = getStream(text, d).code;
    let depth = 0;
    let found: string | undefined;
    for (let i = 0; i < T.length; i++) {
      const t = T[i];
      if (isPunct(t, "(")) depth++;
      else if (isPunct(t, ")")) depth = Math.max(0, depth - 1);
      else if (t.kind === "go" || isPunct(t, ";")) depth = 0;
      else if (depth === 0 && isUseStatement(T, i)) found = foldIdentifier(T[i + 1].value, T[i + 1].kind === "qident", d);
    }
    return found;
  } catch {
    return undefined;
  }
}

/**
 * Completion audit M6: the database the last `USE db` that ends before `offset` chose (T-SQL), or undefined. "Ends": the
 * name is followed by something before the cursor, or by a line break — `USE Sal|` is still being typed, and its own
 * slot lists the databases of the current one.
 */
export function useBefore(text: string, offset: number, dialect: Dialect): string | undefined {
  const d = norm(dialect);
  if (!DIALECTS[d].useStatement || typeof text !== "string") return undefined;
  try {
    const stream = getStream(text, d);
    const T = stream.code;
    let found: string | undefined;
    for (const u of useStatements(stream)) {
      const n = T[u + 1];
      if (n.start >= offset) break;
      if (n.end >= offset) continue;
      const next = T[u + 2];
      let ended = !!next && next.start < offset;
      for (let p = n.end; !ended && p < offset; p++) ended = text.charCodeAt(p) === 10 || text.charCodeAt(p) === 13;
      if (ended) found = foldIdentifier(n.value, n.kind === "qident", d);
    }
    return found;
  } catch {
    return undefined;
  }
}

/**
 * Each text version's `USE name` statements (the USE token's index), found once: completion asks on every keystroke.
 * Keyed on the stream, never its `code` array: the next version of a long script splices that array in place
 * (lexer.ts spliceShift), which would leave the cached indexes pointing at other tokens.
 */
const USE_CACHE = new WeakMap<TokenStream, number[]>();

/**
 * The USE tokens of `T` that start a `USE name` statement: at parenthesis depth 0, never a query hint (T-SQL `OPTION
 * (USE PLAN …)` / `USE HINT`, MySQL `FROM t USE INDEX (…)` / `USE KEY`).
 */
function useStatements(stream: TokenStream): number[] {
  const hit = USE_CACHE.get(stream);
  if (hit) return hit;
  const T = stream.code;
  const out: number[] = [];
  let depth = 0;
  for (let i = 0; i < T.length; i++) {
    const t = T[i];
    if (isPunct(t, "(")) depth++;
    else if (isPunct(t, ")")) depth = Math.max(0, depth - 1);
    else if (t.kind === "go" || isPunct(t, ";")) depth = 0;
    else if (depth === 0 && isUseStatement(T, i)) out.push(i);
  }
  USE_CACHE.set(stream, out);
  return out;
}

/**
 * Words after USE that never name a database: query hints (T-SQL `OPTION (USE PLAN …)` / `USE HINT`, MySQL `FROM t USE
 * INDEX (…)` / `USE KEY`) and the clause words that follow a column or alias spelled `use` (`SELECT t.use FROM t`,
 * half-typed `SELECT use AS u`).
 */
const NOT_A_DATABASE = new Set([
  "PLAN", "HINT", "INDEX", "KEY", "FROM", "WHERE", "AS", "SET", "AND", "OR", "ON", "JOIN", "INTO", "VALUES", "GROUP",
  "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "LIMIT", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "IS",
  "IN", "NOT", "LIKE", "BETWEEN", "ASC", "DESC", "SELECT", "FOR",
]);

/** `T[i]` is the USE of a `USE name` statement: not a qualified name's part (`t.use`), followed by a database name. */
function isUseStatement(T: Token[], i: number): boolean {
  if (W(T[i]) !== "USE" || (i > 0 && isPunct(T[i - 1], "."))) return false;
  const n = T[i + 1];
  return !!n && (isNameTok(n) || n.kind === "keyword") && !NOT_A_DATABASE.has(W(n));
}

/**
 * Parameters the user must supply before running the text.
 * T-SQL: `@names` used but neither DECLAREd in their batch nor parameters of a CREATE/ALTER PROCEDURE/FUNCTION
 * header in that batch (excludes @@globals, DECLAREd table variables and named EXEC arguments `@p = ...`).
 * PostgreSQL: `$1..$n` (numeric order) then `:name` placeholders (first-appearance order).
 * SQLite: `?`, `?NNN`, `:name`, `@name`, `$name`, in SQLite's own index order (see sqliteParams).
 * MySQL: none. `@x` is a user variable there, which the script sets itself (`SET @x = …`) and the session keeps; a
 * prompt would bind nothing.
 * Oracle: `:name`, `:1` and `:"name"` binds in first-use order (names compare as the server folds them), none in SQL*Plus
 * commands or in stored PL/SQL (a trigger's `:NEW` / `:OLD`), exactly as the sidecar binds them (oracleStatements.ts).
 * ClickHouse: `{name:Type}` placeholders, each name once in first-use order (names keep their case), shown as written so
 * the dialog says the type the server reads the value as.
 * CQL: `?` markers by position as `?1`, `?2`…, and `:name` markers, each name once in first-use order (cqlParams.ts).
 */
export function undeclaredParameters(text: string, dialect: Dialect): string[] {
  if (typeof text !== "string") return [];
  try {
    const d = norm(dialect);
    const T = getStream(text, d).code;
    switch (d) {
      case "pg":
      case "cockroachDb":
        return pgParams(T);
      case "tsql": return tsqlUndeclared(text, T);
      case "sqlite": return sqliteParams(T);
      case "mySql": return [];
      case "duckDb": return duckDbParams(T);
      case "oracle": return oracleBinds(text);
      case "clickHouse": return clickHouseParams(text, T);
      case "cql": return cqlParams(T);
      default: return assertNever(d);
    }
  } catch {
    return [];
  }
}

/**
 * MySQL user variables (`@name`) the text reads but never assigns, each once in first-appearance order (names compare
 * case-insensitively, as MySQL's do). MySQL binds no parameters by name, so a script that means `@name` as a parameter
 * reads NULL unless it sets it first; the run says so instead of prompting. Assignments are read from tokens:
 * `SET @a = …` / `SET … , @b = …`, `@a := …` anywhere, and `… INTO @a, @b`. `@@system` variables are not user ones.
 * Other dialects: none (their parameters are prompted for, see undeclaredParameters).
 */
export function unsetUserVariables(text: string, dialect: Dialect): string[] {
  if (typeof text !== "string" || norm(dialect) !== "mySql") return [];
  try {
    const T = getStream(text, "mySql").code;
    const assigned = new Set<string>();
    const read: string[] = [];
    let inSet = false;
    let inInto = false;
    for (let i = 0; i < T.length; i++) {
      const t = T[i];
      if (isPunct(t, ";")) {
        inSet = inInto = false;
        continue;
      }
      if (t.kind !== "variable") {
        const w = W(t);
        if (w === "SET") inSet = true;
        else if (w === "WHERE") inSet = false;
        inInto = w === "INTO" || (inInto && isPunct(t, ","));
        continue;
      }
      if (t.value.startsWith("@@") || t.value.length < 2) continue;
      const key = t.value.toLowerCase();
      const next = T[i + 1];
      if (inInto || isOp(next, ":=") || (inSet && isOp(next, "="))) assigned.add(key);
      else read.push(t.value);
    }
    const seen = new Set<string>();
    return read.filter((v) => {
      const key = v.toLowerCase();
      if (assigned.has(key) || seen.has(key)) return false;
      seen.add(key);
      return true;
    });
  } catch {
    return [];
  }
}

/**
 * SQLite numbers parameters as it compiles: `?NNN` takes index NNN; a bare `?` takes one more than the largest index
 * so far (named here `?<index>`); a name (`:a`, `@a`, `$a`, distinct by prefix) takes the next index the first time.
 * Returned in index order, each once.
 */
function sqliteParams(T: Token[]): string[] {
  const byName = new Map<string, number>();
  let max = 0;
  for (const t of T) {
    if (t.kind !== "param") continue;
    const v = t.value;
    if (v === "?") {
      max++;
      byName.set(`?${max}`, max);
    } else if (v.startsWith("?")) {
      const index = Number(v.slice(1));
      if (!Number.isSafeInteger(index) || index < 1) continue;
      if (!byName.has(`?${index}`)) byName.set(`?${index}`, index);
      max = Math.max(max, index);
    } else if (!byName.has(v)) {
      byName.set(v, ++max);
    }
  }
  return [...byName].sort((a, b) => a[1] - b[1]).map(([name]) => name);
}

/**
 * ClickHouse `{name:Type}` placeholders on tokens: `{`, a name, `:`, the type's tokens up to the `}` that closes at the
 * same depth (types nest: `{d:DateTime64(3, 'UTC')}`). A map literal `{'k': 1}` starts with a string, so it is no
 * placeholder; a brace that never closes is still being typed.
 */
function clickHouseParams(text: string, T: Token[]): string[] {
  // The lexer gives braces and the colon as operators and parentheses as punctuation; either is read.
  const is = (t: Token, v: string) => isPunct(t, v) || isOp(t, v);
  const out: string[] = [];
  const seen = new Set<string>();
  for (let i = 0; i + 3 < T.length; i++) {
    // A word between { and : is always a parameter name, reserved or not ({from:DateTime}, {limit:UInt32}).
    if (!is(T[i], "{") || !(isNameTok(T[i + 1]) || T[i + 1].kind === "keyword") || !is(T[i + 2], ":")) continue;
    let depth = 0;
    let close = -1;
    for (let k = i + 3; k < T.length; k++) {
      if (is(T[k], "(")) depth++;
      else if (is(T[k], ")")) depth--;
      else if (is(T[k], "{") || is(T[k], ";")) break;
      else if (is(T[k], "}") && depth === 0) { close = k; break; }
    }
    if (close < 0 || close === i + 3) continue;
    const name = text.slice(T[i + 1].start, T[i + 1].end);
    if (!seen.has(name)) {
      seen.add(name);
      out.push(text.slice(T[i].start, T[close].end));
    }
    i = close;
  }
  return out;
}

/**
 * DuckDB binds by position (`?` in order as ?1, ?2…; `$1`, `$2`) or by name (`$name`, compared case-insensitively); the
 * sidecar binds names starting with ? or a digit by position, in this order.
 */
function duckDbParams(T: Token[]): string[] {
  let question = 0;
  const nums = new Set<number>();
  const named: string[] = [];
  const seen = new Set<string>();
  for (const t of T) {
    if (t.kind !== "param") continue;
    const v = t.value;
    if (v === "?") question++;
    else if (/^\$\d+$/.test(v)) nums.add(Number(v.slice(1)));
    else if (v.startsWith("$") && !seen.has(v.toLowerCase())) { seen.add(v.toLowerCase()); named.push(v); }
  }
  const positional = [...Array(question).keys()].map((i) => `?${i + 1}`);
  return positional.concat([...nums].sort((a, b) => a - b).map((n) => `$${n}`), named);
}

function pgParams(T: Token[]): string[] {
  const nums = new Set<number>();
  const named: string[] = [];
  const seen = new Set<string>();
  for (const t of T) {
    if (t.kind !== "param") continue;
    if (t.value.startsWith("$")) nums.add(Number(t.value.slice(1)));
    else if (!seen.has(t.value.toLowerCase())) { seen.add(t.value.toLowerCase()); named.push(t.value); }
  }
  return [...nums].sort((a, b) => a - b).map((n) => `$${n}`).concat(named);
}

function tsqlUndeclared(text: string, T: Token[]): string[] {
  const out: string[] = [];
  const reported = new Set<string>();
  const stmt = statementKeywords("tsql");
  let bs = 0;
  while (bs <= T.length) {
    let be = bs;
    while (be < T.length && T[be].kind !== "go") be++;
    // declared in this batch: header params + every DECLARE (variables are batch-scoped)
    const declared = new Set<string>();
    if (be > bs) for (const v of collectVariables(text, T, be - 1, "tsql")) declared.add(v.name.toLowerCase());
    // also DECLAREs that appear after a use in the batch are already included (collectVariables scans the batch)
    let execArgs = false;
    let chainEnd = -1;
    let depth = 0;
    for (let i = bs; i < be; i++) {
      const t = T[i];
      if (isPunct(t, ";")) { execArgs = false; depth = 0; continue; }
      if (isPunct(t, "(")) depth++;
      else if (isPunct(t, ")")) depth = Math.max(0, depth - 1);
      const u = W(t);
      if (u === "EXEC" || u === "EXECUTE") {
        if (!isPunct(T[i + 1], "(") && !CONTINUATION_PREV.has(W(T[i - 1])) && W(T[i + 1]) !== "AS") {
          let j = i + 1;
          if (T[j]?.kind === "variable" && isOp(T[j + 1], "=")) j += 2;
          while (j < be && (isNameTok(T[j]) || isPunct(T[j], "."))) j++;
          chainEnd = j - 1;
          execArgs = true;
        }
      } else if (execArgs && depth === 0 && u && stmt.has(u) && i > chainEnd) {
        execArgs = false;
      }
      if (t.kind !== "variable") continue;
      const v = t.value;
      if (v.length < 2 || v.startsWith("@@")) continue;
      if (execArgs && i > chainEnd && isOp(T[i + 1], "=") && (i === chainEnd + 1 || isPunct(T[i - 1], ","))) continue; // named argument
      const key = v.toLowerCase();
      if (declared.has(key) || reported.has(key)) continue;
      reported.add(key);
      out.push(v);
    }
    bs = be + 1;
    if (be >= T.length) break;
  }
  return out;
}

export interface IdentifierAt {
  parts: string[];
  start: number;
  end: number;
  /** Index into `parts` of the part under the cursor. */
  partIndex: number;
}

function nameLike(t: Token | undefined): boolean {
  return t !== undefined && (t.kind === "ident" || t.kind === "qident" || t.kind === "variable" || t.kind === "keyword" || t.kind === "param");
}

/** Multi-part dotted identifier under the cursor (brackets/quotes stripped), or null. */
export function identifierAt(text: string, offset: number, dialect: Dialect): IdentifierAt | null {
  const c = nameChainAt(text, offset, dialect);
  return c && { parts: c.tokens.map((t) => t?.value ?? ""), start: c.start, end: c.end, partIndex: c.partIndex };
}

/** identifierAt's parts as tokens (a missing one, `db..t`, undefined), which also say what was written quoted. */
function nameChainAt(text: string, offset: number, dialect: Dialect): { tokens: (Token | undefined)[]; start: number; end: number; partIndex: number } | null {
  if (typeof text !== "string") return null;
  try {
    const T = getStream(text, norm(dialect)).code;
    const idx = lastStartingBefore(T, offset);
    let i = -1;
    const a = idx >= 0 ? T[idx] : undefined;
    const b = T[idx + 1];
    if (a && a.end >= offset && nameLike(a)) i = idx;
    else if (b && b.start === offset && nameLike(b)) i = idx + 1;
    if (i < 0) return null;
    const glued = (x: number): boolean => T[x] !== undefined && T[x + 1] !== undefined && T[x].end === T[x + 1].start;
    const tok = T[i];
    const isChained = (isPunct(T[i - 1], ".") && glued(i - 1)) || (isPunct(T[i + 1], ".") && glued(i));
    if (tok.kind === "keyword" && !isChained) return null;
    // expand left
    let j = i;
    const left: (Token | undefined)[] = [];
    while (j - 1 >= 0 && isPunct(T[j - 1], ".") && glued(j - 1)) {
      if (j - 2 >= 0 && nameLike(T[j - 2]) && glued(j - 2) && !isPunct(T[j - 2], ".")) { left.unshift(T[j - 2]); j -= 2; }
      else if (j - 2 >= 0 && isPunct(T[j - 2], ".") && glued(j - 2)) { left.unshift(undefined); j -= 1; }
      else break;
    }
    // expand right
    let e = i;
    const right: (Token | undefined)[] = [];
    while (isPunct(T[e + 1], ".") && glued(e)) {
      if (nameLike(T[e + 2]) && glued(e + 1)) { right.push(T[e + 2]); e += 2; }
      else if (isPunct(T[e + 2], ".") && glued(e + 1)) { right.push(undefined); e += 1; }
      else break;
    }
    return { tokens: [...left, tok, ...right], start: T[j].start, end: T[e].end, partIndex: left.length };
  } catch {
    return null;
  }
}

/**
 * Offsets of the name the user typed that touches `offset` (inside it, or at its start or end): a dotted, quoted or
 * bracketed identifier as a whole, a variable, a keyword or a number. Read in the SQL region at `offset` (a PostgreSQL
 * `$$` body is code, as the column picker and completion read it). Null when none touches, inside a string or a
 * comment, or when a quoted name is left unclosed, at the caret or before it: its end is then only where the lexer gave
 * up (the line's end, or the next name's opening quote: `"ord|, "name"` lexes `"ord, "` as one name and leaves the last
 * quote open; `[Ord|, [Name]` closes at the next name's `]`). Lets an insertion at the caret neither split nor join such
 * a name ("Pick columns…").
 */
export function wordSpanAt(text: string, offset: number, dialect: Dialect): { start: number; end: number } | null {
  if (typeof text !== "string" || !Number.isFinite(offset) || offset < 0 || offset > text.length) return null;
  try {
    const d = norm(dialect);
    const region = sqlRegionAtOffset(text, offset, d);
    const src = region.text;
    const at = region.offset;
    const T = getStream(src, d).code;
    const whole = (span: { start: number; end: number }) => {
      // An open token over the name, or starting later on its line (the quote the lexer left over when it closed this
      // name at the next one's opening quote). One on a later line cannot have changed how this name was read: an
      // open quoted name stops at its line's end (an Oracle `PROMPT Don't…` further down leaves this one alone).
      let lineEnd = span.end;
      while (lineEnd < src.length && src[lineEnd] !== "\n" && src[lineEnd] !== "\r") lineEnd++;
      if (T.some((t) => t.open && t.end > span.start && t.start < lineEnd)) return null;
      const quoted = T.find((t) => t.kind === "qident" && t.start < at && at < t.end);
      // A `"…"` or `` `…` `` name the lexer closed at the next name's opening quote, whatever the rest of the line holds
      // (`-- note "` can pair the leftover quote): it ends in what came before that quote, a comma, `(` or a space
      // (`"ord|, "name"` reads `"ord, "`, `"ord|, upper("name")` reads `"ord, upper("`), or a plain name is glued to it
      // and then the same quote (`"ord|, t."name"` reads `"ord, t."`, `name`, `"…`). A real name almost never ends so,
      // and a keyword glued to a closed one (`"col"AS"alias"`) is no plain name.
      if (quoted && src[quoted.start] !== "[" && quoted.end - quoted.start > 2) {
        const last = src.charCodeAt(quoted.end - 2);
        if (last === 44 /* , */ || last === 40 /* ( */ || isSpace(last)) return null;
        const next = T[T.indexOf(quoted) + 1];
        const after = T[T.indexOf(quoted) + 2];
        if (next?.kind === "ident" && next.start === quoted.end && after?.start === next.end && src[after.start] === src[quoted.start]) return null;
      }
      // A `[` between the caret and the closing `]` opens the next name: this one was left unclosed.
      if (quoted && src[quoted.start] === "[" && src.slice(at, quoted.end - 1).includes("[")) return null;
      return { start: span.start + region.base, end: span.end + region.base };
    };
    const id = identifierAt(src, at, d);
    if (id) return whole({ start: id.start, end: id.end });
    const k = lastStartingBefore(T, at);
    const word = (t: Token | undefined): t is Token => t !== undefined && (nameLike(t) || t.kind === "number");
    const a = k >= 0 ? T[k] : undefined;
    const b = T[k + 1];
    if (word(a) && a.end >= at) return whole({ start: a.start, end: a.end });
    if (word(b) && b.start === at) return whole({ start: b.start, end: b.end });
    return null;
  } catch {
    return null;
  }
}

/** Whether a database link's `@` follows the name ending at `end` (Oracle `emp@remote`). */
function linkFollows(text: string, end: number, dialect: Dialect): boolean {
  const T = getStream(text, dialect).code;
  const t = T[lastStartingBefore(T, end) + 1];
  return t !== undefined && t.start === end && t.kind === "operator" && t.value === "@";
}

/** A token a picked column list would join into one word with, glued before it (`Total[b]`, `'x'OrderId`, `COUNT(*)X`). */
function gluesBefore(t: Token): boolean {
  switch (t.kind) {
    case "ident": case "qident": case "keyword": case "variable": case "param": case "number": case "string": return true;
    case "punct": return t.value === ")";
    case "operator": return t.value === "*"; // `t.*|`
    default: return false;
  }
}

/** A token a picked column list would join into one word with, glued after it (`Total[b]`, `TotalFROM`, `Total(…)`). */
function gluesAfter(t: Token): boolean {
  switch (t.kind) {
    case "ident": case "qident": case "keyword": case "variable": case "param": case "number": case "string": return true;
    case "punct": return t.value === "(";
    default: return false;
  }
}

/**
 * Where a list of picked columns goes for a caret at `offset` ("Pick columns…", from the command palette or from the
 * completion list once its item removed the word typed), and whether a space must come before (`lead`) or after it
 * (`trail`). The name touching the caret is the user's, read on the engine's tokens (wordSpanAt): with the caret inside
 * it or at its end the columns go after it, past a call's parentheses or a dangling dot glued to it (`COUNT|(*)`,
 * `dbo|.`); at its start, at the caret. A space keeps them apart from any token they would join on either side: a name,
 * a literal, `)` or `t.*` before, a name, a literal or `(` after (`[a]|[b]`, T-SQL `1|abc`). Inside a string, a comment
 * or an unclosed quoted name the caret's place is kept as it is.
 */
export function columnsInsertion(text: string, offset: number, dialect: Dialect): { at: number; lead: boolean; trail: boolean } {
  const plain = { at: offset, lead: false, trail: false };
  if (typeof text !== "string" || !Number.isFinite(offset) || offset < 0 || offset > text.length) return plain;
  try {
    const d = norm(dialect);
    const region = sqlRegionAtOffset(text, offset, d);
    const src = region.text;
    const T = getStream(src, d).code;
    const span = wordSpanAt(text, offset, d);
    let at = region.offset;
    let pastGlued = false;
    if (span && span.start < offset) {
      at = span.end - region.base;
      const k = firstStartingAtOrAfter(T, at);
      const next = T[k];
      if (next && next.start === at && isPunct(next, "(")) {
        // `COUNT|(*)`: the call's arguments belong to the name; a list left open (`COUNT|(`): just inside it.
        let depth = 0;
        let j = k;
        for (; j < T.length; j++) {
          if (isPunct(T[j], "(")) depth++;
          else if (isPunct(T[j], ")") && --depth === 0) break;
        }
        at = j < T.length ? T[j].end : next.end;
        pastGlued = true;
      } else if (next && next.start === at && isPunct(next, ".")) {
        at = next.end; // `dbo|. FROM`: a qualifier whose name is not typed yet
        pastGlued = true;
      }
    }
    const k = firstStartingAtOrAfter(T, at);
    const before = T[k - 1];
    const after = T[k];
    // The caret inside a token (a string, an unclosed quoted name): its place is kept, nothing glued to it.
    if (before && before.end > at) return plain;
    return {
      at: at + region.base,
      lead: pastGlued || (!!before && before.end === at && gluesBefore(before)),
      trail: !!after && after.start === at && gluesAfter(after),
    };
  } catch {
    return plain;
  }
}

/** First index in `T` whose token starts at or after `pos`. */
function firstStartingAtOrAfter(T: Token[], pos: number): number {
  let lo = 0, hi = T.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (T[mid].start < pos) lo = mid + 1; else hi = mid;
  }
  return lo;
}

export interface ResolvedAt {
  object?: SnapObject;
  column?: { table: SnapObject; name: string };
  variable?: string;
  /** The index holding the object or the column's table when it is another database's (`otherdb.t`, completion Phase 2 C6). */
  elsewhere?: SchemaIndex;
}

/** Resolve the identifier under the cursor to a snapshot object / column / variable (hover, go-to-definition). */
export function resolveObjectAt(text: string, offset: number, dialect: Dialect, schema: SchemaIndex | null): ResolvedAt | null {
  try {
    const d = norm(dialect);
    const id = nameChainAt(text, offset, d);
    if (!id) return null;
    const parts = id.tokens.slice(0, id.partIndex + 1).map((t) => (t ? foldIdentifier(t.value, t.kind !== "ident" && t.kind !== "keyword", d) : ""));
    const cur = parts[parts.length - 1];
    if (VARIABLE_PREFIXES[d].some((p) => cur.startsWith(p))) return { variable: cur };
    if (!schema) return null;
    // Oracle `emp@remote` / `app.emp@remote.domain`: the name of another database's object, never the local one.
    if (d === "oracle" && linkFollows(text, id.end, d)) return null;
    const ctx = scan(text, id.start, d, schema);
    // The query level nearest the name first: what it calls `o` hides an outer `o`.
    const tables = [...ctx.tablesInScope].sort((a, b) => (b.depth ?? 0) - (a.depth ?? 0));
    // `parts` are the names as the server reads them; the tables in scope hold theirs as written (completion Phase 2 C4:
    // a wrong-case name the server refuses claims no table).
    const exactTables = schema.nameMatch === "exactTables";
    const findInScope = (q: string) => {
      const key = nameKey(q, true, d, exactTables);
      const named = (t: TableInScope) => nameKey(t.name, !!t.quoted, d, exactTables) === key;
      return tables.find((t) => (t.alias !== undefined ? nameKey(t.alias, !!t.aliasQuoted, d, exactTables) === key : named(t))) ?? tables.find(named);
    };
    const where = (h: TableHit) => (h.idx === schema ? {} : { elsewhere: h.idx });
    const colOf = (h: TableHit | undefined, name: string): ResolvedAt | null => {
      const key = nameKey(name, true, d);
      const c = h?.obj.columns?.find((x) => nameKey(x.name, true, d) === key);
      return h && c ? { column: { table: h.obj, name: c.name }, ...where(h) } : null;
    };
    const objectOf = (h: TableHit | undefined): ResolvedAt | null => (h ? { object: h.obj, ...where(h) } : null);
    // A dotted name the statement spells out, as the server reads it: this database's, or another one's of the connection.
    const named = (name: string, s?: string, database?: string, kinds?: typeof ALL_KINDS) => tableHit(schema, {
      name, quoted: true, schemaQuoted: true, databaseQuoted: true, isCte: false, isDerived: false,
      ...(s !== undefined ? { schema: s } : {}), ...(database !== undefined ? { database } : {}),
    }, kinds);
    const n = parts.length;
    if (n === 1) {
      const p = parts[0];
      const t = findInScope(p);
      if (t) {
        const o = objectOf(tableHit(schema, t));
        if (o) return o;
        if (t.isCte || t.isDerived || t.remote) return null;
      }
      for (const tt of tables) {
        // A remote table's columns are unknown: a bare name is no column of the local table of its name.
        if (tt.remote) continue;
        const r = colOf(tableHit(schema, tt), p);
        if (r) return r;
      }
      const o = findObject(schema, p, undefined, ALL_KINDS);
      return o ? { object: o } : null;
    }
    if (n === 2) {
      const [a, b] = parts;
      const t = findInScope(a);
      if (t) {
        const r = colOf(tableHit(schema, t), b);
        if (r) return r;
        if (t.isCte || t.isDerived || t.remote) return null;
      }
      const o = objectOf(named(b, a, undefined, ALL_KINDS));
      if (o) return o;
      return colOf(named(a), b);
    }
    if (n === 3) {
      const [a, b, c] = parts;
      const r = colOf(named(b, a), c);
      if (r) return r;
      return objectOf(named(c, b, a, ALL_KINDS));
    }
    // Five parts and more (T-SQL `server.db.schema.t.c`) name a linked server's, never this one's.
    if (n > 4) return null;
    const [db, s, t, c] = parts;
    return colOf(named(t, s, db), c);
  } catch {
    return null;
  }
}
