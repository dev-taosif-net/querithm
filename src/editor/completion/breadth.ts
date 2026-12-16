// Context breadth (completion audit 2026-11-25, Phase 1 item 5): the slots of DDL, DCL and session statements, hints,
// date parts, collations, CONVERT styles and sequences, read on the lexer's tokens (CLAUDE.md §2: never a regex over
// SQL). Each answers what fits there — the views after DROP VIEW, a table's columns after ALTER TABLE t DROP COLUMN,
// the date parts in DATEADD(| — where the general clause model offered statement templates or every function. A slot it
// does not know returns undefined, and the general model answers as before.
import { foldIdentifier, grammarDialect } from "../../engines";
import type { Dialect, ObjectKind } from "../../ipc/contract";
import type { Token } from "./lexer";
import * as L from "./wordLists";
import type { Word } from "./wordLists";

export interface TableRef {
  name: string; schema?: string; database?: string; quoted?: boolean; schemaQuoted?: boolean; databaseQuoted?: boolean;
  /** `server.db.schema.t` (TableInScope.remote). */
  remote?: boolean;
  /** Columns known from the script (a T-SQL #temp table or table variable): used when the snapshot has no such table. */
  columns?: string[];
}

export type Special =
  /** Schema objects of these kinds (and the schemas, to qualify them). */
  | {
    kind: "objects"; kinds: ObjectKind[];
    /** Fixed words beside the objects (`IF EXISTS` after `DROP TABLE`). */
    words?: Word[];
    /**
     * The sidecar reads this slot too (`DROP | TRUNCATE | ALTER | LOCK TABLE |`: an object position there), and adds the
     * script's temp tables and created tables, which the snapshot does not hold (review 2026-12-02).
     */
    tier2?: boolean;
  }
  | { kind: "schemas" }
  | { kind: "databases" }
  /** A table's columns; `listed`: names already written in the list, left out. `words`: offered beside them. */
  | { kind: "columns"; table: TableRef; listed: string[]; words?: Word[] }
  /** Columns a CREATE TABLE above the cursor defines (PRIMARY KEY (| inside the same statement). */
  | { kind: "definedColumns"; names: string[]; listed: string[] }
  | { kind: "constraints"; table: TableRef }
  | { kind: "indexes"; table?: TableRef; words?: Word[] }
  | { kind: "types" }
  /** Fixed words; `variables`: the script's variables too (T-SQL `SET |`). */
  | { kind: "words"; words: Word[]; variables?: boolean }
  /** A new name is typed, or nothing fits: no list. */
  | { kind: "none" };

// ---- token helpers (local: scanner.ts imports this module) ----

function W(t: Token | undefined): string {
  return t !== undefined && (t.kind === "keyword" || t.kind === "ident") ? t.upper : "";
}
function P(t: Token | undefined, ch: string): boolean {
  return t !== undefined && t.kind === "punct" && t.value === ch;
}
function isName(t: Token | undefined): boolean {
  return t !== undefined && (t.kind === "ident" || t.kind === "qident");
}

const words = (list: Word[]): Special => (list.length ? { kind: "words", words: list } : { kind: "none" });
const objects = (...kinds: ObjectKind[]): Special => ({ kind: "objects", kinds });
const NONE: Special = { kind: "none" };

/** A dotted name chain starting at `j` (at most `end`): the reference and the index after it. */
function chainAt(T: Token[], j: number, end: number): { ref: TableRef; next: number } | null {
  const parts: Token[] = [];
  while (j <= end && isName(T[j])) {
    parts.push(T[j]);
    j++;
    if (j <= end && P(T[j], ".") && isName(T[j + 1]) && j + 1 <= end) { j++; continue; }
    break;
  }
  if (!parts.length) return null;
  const last = parts[parts.length - 1];
  const sch = parts.length >= 2 ? parts[parts.length - 2] : undefined;
  const ref: TableRef = { name: last.value };
  if (sch) ref.schema = sch.value;
  if (last.kind === "qident") ref.quoted = true;
  if (sch?.kind === "qident") ref.schemaQuoted = true;
  const db = parts.length >= 3 ? parts[parts.length - 3] : undefined;
  if (db) ref.database = db.value;
  if (db?.kind === "qident") ref.databaseQuoted = true;
  if (parts.length >= 4) ref.remote = true;
  return { ref, next: j };
}

/** A dotted name chain ending at `end`, read backwards (no further back than `s`). */
function chainEndingAt(T: Token[], end: number, s: number): { ref: TableRef; start: number } | null {
  if (end < s || !isName(T[end])) return null;
  let start = end;
  while (start - 2 >= s && P(T[start - 1], ".") && isName(T[start - 2])) start -= 2;
  const c = chainAt(T, start, end);
  return c && c.next === end + 1 ? { ref: c.ref, start } : null;
}

/** The names written in a parenthesized list from `open` to the cursor (its first name of each item), as the server reads them. */
function listedNames(T: Token[], open: number, k: number, d: Dialect): string[] {
  const out: string[] = [];
  let depth = 0, itemStart = true;
  for (let i = open + 1; i <= k; i++) {
    const t = T[i];
    if (P(t, "(")) { depth++; continue; }
    if (P(t, ")")) { depth--; continue; }
    if (depth === 0 && P(t, ",")) { itemStart = true; continue; }
    if (itemStart && depth === 0 && isName(t)) out.push(foldIdentifier(t.value, t.kind === "qident", d));
    itemStart = false;
  }
  return out;
}

const NOT_A_COLUMN = new Set(["CONSTRAINT", "PRIMARY", "FOREIGN", "UNIQUE", "CHECK", "INDEX", "KEY", "PERIOD", "EXCLUDE", "LIKE", "FULLTEXT", "SPATIAL"]);

/** The column names a CREATE TABLE list (opened at `open`) defines before `k`. */
function definedNames(T: Token[], open: number, k: number): string[] {
  const out: string[] = [];
  let depth = 0, itemStart = true;
  for (let i = open + 1; i <= k; i++) {
    const t = T[i];
    if (P(t, "(")) { depth++; itemStart = false; continue; }
    if (P(t, ")")) { depth--; continue; }
    if (depth === 0 && P(t, ",")) { itemStart = true; continue; }
    if (itemStart && depth === 0 && isName(t) && !NOT_A_COLUMN.has(t.upper)) out.push(t.value);
    itemStart = false;
  }
  return out;
}

// ---- object kinds by keyword ----

const KIND_WORDS: Record<string, ObjectKind[]> = {
  TABLE: ["table"], VIEW: ["view"], PROCEDURE: ["proc"], PROC: ["proc"], FUNCTION: ["func", "tvf"], SEQUENCE: ["sequence"],
  SYNONYM: ["synonym"], TYPE: ["type"], PACKAGE: ["package"],
};

/** `ALTER` / `DROP` / `COMMENT ON` kind word at `j`: the kinds it names and the index after it (MATERIALIZED VIEW, PACKAGE BODY). */
function kindAt(T: Token[], j: number, dialect: Dialect): { special: Special; next: number } | null {
  let w = W(T[j]);
  if (w === "MATERIALIZED" && W(T[j + 1]) === "VIEW") { j++; w = "VIEW"; }
  if ((w === "TEMPORARY" || w === "TEMP") && W(T[j + 1]) === "TABLE") { j++; w = "TABLE"; }
  if (w === "PACKAGE" && W(T[j + 1]) === "BODY") return { special: objects("package"), next: j + 2 };
  if (w === "FOREIGN" && W(T[j + 1]) === "TABLE") return { special: objects("table"), next: j + 2 };
  const kinds = KIND_WORDS[w];
  if (kinds) {
    // Oracle PROC is no keyword; SQLite / DuckDB have neither procedures nor synonyms (DuckDB: no triggers either).
    if (w === "PROC" && dialect !== "tsql") return null;
    return { special: objects(...kinds), next: j + 1 };
  }
  if (w === "SCHEMA") return { special: { kind: "schemas" }, next: j + 1 };
  if (w === "DATABASE" && dialect !== "oracle") return { special: { kind: "databases" }, next: j + 1 };
  if (w === "INDEX") return { special: { kind: "indexes" }, next: j + 1 };
  return null;
}

function skipIfExists(T: Token[], j: number): number {
  if (W(T[j]) === "IF" && W(T[j + 1]) === "EXISTS") return j + 2;
  if (W(T[j]) === "IF" && W(T[j + 1]) === "NOT" && W(T[j + 2]) === "EXISTS") return j + 3;
  return j;
}

/**
 * The slot at the cursor, when it is one of context breadth's. `T`: the code tokens; `s`: the statement's first token;
 * `k`: the token before the word being typed (before its qualifier, when one is typed); `prefix`: the word.
 */
export function breadthAt(T: Token[], s: number, k: number, asked: Dialect, prefix: string, text = "", at = -1): Special | undefined {
  if (s < 0 || k < s) return undefined;
  const dialect = grammarDialect(asked);
  const local1 = local(T, s, k, dialect, text);
  if (local1) return local1;
  const open = innermostOpen(T, s, k);
  if (open === FAR) return undefined;
  if (open.o >= 0) return inParens(T, s, k, dialect, open.o, open.commas);
  const sp = statement(T, s, k, dialect, prefix, newLineAfter(text, T[k], at));
  // A statement that may be complete (`SET NOCOUNT ON`, `DROP TABLE t`) with the word on a new line: the next statement
  // may start there, which is the general model's (review 2026-12-02: a T-SQL procedure's `SET NOCOUNT ON` then a new
  // line offered nothing, the sidecar not asked).
  if (sp?.kind === "none" && newLineAfter(text, T[k], at)) return undefined;
  return sp;
}

/** A line break between token `t` and the word being typed at `at` (characters of the text, not SQL tokens). */
function newLineAfter(text: string, t: Token | undefined, at: number): boolean {
  if (!text || !t || at < t.end) return false;
  for (let i = t.end; i < at && i < text.length; i++) if (text[i] === "\n" || text[i] === "\r") return true;
  return false;
}

/**
 * How far back from the cursor the parenthesis around it is looked for. Every slot here sits near its opening word or
 * parenthesis; walking back to the start of a 458 KB one-line statement on each keystroke cost tier 1 its §14 #4 budget.
 */
const MAX_BACK = 2048;
const FAR = { o: -2, commas: 0 } as const;

/** The innermost unclosed `(` before the cursor in the statement (-1: none) and the commas after it at its depth. */
function innermostOpen(T: Token[], s: number, k: number): { o: number; commas: number } {
  let depth = 0, commas = 0;
  const stop = Math.max(s, k - MAX_BACK);
  for (let i = k; i >= stop; i--) {
    if (P(T[i], ")")) depth++;
    else if (P(T[i], "(")) { if (depth === 0) return { o: i, commas }; depth--; }
    else if (depth === 0 && P(T[i], ",")) commas++;
  }
  return stop > s ? FAR : { o: -1, commas };
}

/** Slots that depend on the few tokens before the cursor only, wherever they are. */
function local(T: Token[], s: number, k: number, d: Dialect, text: string): Special | undefined {
  const p = T[k], u = W(p), u1 = W(T[k - 1]), u2 = W(T[k - 2]);
  if (u === "COLLATE") return words(L.COLLATIONS[d]);
  // REFERENCES t (a foreign key) — not GRANT REFERENCES, a privilege.
  if (u === "REFERENCES" && !["GRANT", "REVOKE", "DENY"].includes(W(T[s]))) return objects("table");
  if ((d === "tsql" || d === "mySql") && u === "FOR" && u1 === "VALUE" && (u2 === "NEXT" || (d === "mySql" && u2 === "PREVIOUS"))) return objects("sequence");
  // INTERVAL 1 | (MySQL, DuckDB) / INTERVAL '1' | (PostgreSQL, Oracle, DuckDB).
  if (k - 1 >= s && u1 === "INTERVAL" && L.INTERVAL_UNITS[d].length) {
    // A string must hold a bare number: `INTERVAL '1 day'` is complete, and what follows is the general model's
    // (review 2026-12-02: FROM was no longer offered after it).
    const valueOk = (p.kind === "string" && bareNumberString(text, p)) || ((d === "mySql" || d === "duckDb") && (p.kind === "number" || p.kind === "variable" || isName(p)));
    if (valueOk) return words(L.INTERVAL_UNITS[d]);
  }
  return undefined;
}

/** A closed string literal holding only a number (`'1'`, `' 2.5 '`, `'-3'`): its characters, not SQL tokens. */
function bareNumberString(text: string, t: Token): boolean {
  if (!text || t.open || t.end - t.start < 3 || text[t.start] !== "'" || text[t.end - 1] !== "'") return false;
  let digits = 0;
  for (let i = t.start + 1; i < t.end - 1; i++) {
    const c = text[i];
    if (c >= "0" && c <= "9") digits++;
    else if (c !== " " && c !== "." && c !== "-" && c !== "+") return false;
  }
  return digits > 0;
}

const TSQL_DATEPART_FUNCS = new Set(["DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET"]);

/** Slots inside the innermost parenthesis that holds the cursor. */
function inParens(T: Token[], s: number, k: number, d: Dialect, o: number, commas: number): Special | undefined {
  const p = T[k];
  const first = k === o; // the cursor starts the first argument
  const listSlot = first || P(p, ",");
  const fn = W(T[o - 1]);
  if (d === "tsql" && TSQL_DATEPART_FUNCS.has(fn) && first) {
    return words(fn === "DATEPART" ? L.TSQL_DATEPARTS : L.TSQL_DATEPARTS.filter((w) => w.label !== "tzoffset"));
  }
  if (d === "tsql" && (fn === "CONVERT" || fn === "TRY_CONVERT") && commas === 2 && P(p, ",")) return words(L.TSQL_CONVERT_STYLES);
  if (fn === "EXTRACT" && first && L.EXTRACT_FIELDS[d].length) return words(L.EXTRACT_FIELDS[d]);
  if (d === "mySql" && (fn === "TIMESTAMPDIFF" || fn === "TIMESTAMPADD") && first) return words(L.MYSQL_TIMESTAMP_UNITS);
  if (d === "mySql" && (fn === "NEXTVAL" || fn === "LASTVAL" || fn === "SETVAL") && first) return objects("sequence");
  if ((d === "sqlite" || d === "duckDb") && first && L.TABLE_PRAGMAS.has(fn)) {
    let j = o - 2;
    if (P(T[j], ".")) j -= 2; // PRAGMA main.table_info(
    if (W(T[j]) === "PRAGMA") return objects("table", "view");
  }
  if (d === "tsql" && listSlot) {
    // FROM t [AS] x WITH (| — a table hint list; never a CTE (`WITH x AS (`, or WITH starting the statement).
    if (fn === "WITH" && o - 1 > s && tableRefBefore(T, o - 2, s)) return words(L.TSQL_TABLE_HINTS);
    if (fn === "OPTION") return words(L.TSQL_QUERY_HINTS);
  }
  // MySQL USE | FORCE | IGNORE INDEX (|  [FOR JOIN | ORDER BY | GROUP BY]
  if (d === "mySql" && listSlot) {
    let j = o - 1;
    if (W(T[j]) === "JOIN" || W(T[j]) === "BY") j -= W(T[j]) === "BY" ? 3 : 2; // … FOR ORDER BY ( / FOR JOIN (
    if ((W(T[j]) === "INDEX" || W(T[j]) === "KEY") && ["USE", "FORCE", "IGNORE"].includes(W(T[j - 1]))) {
      const ref = tableRefBefore(T, j - 2, s);
      return { kind: "indexes", ...(ref ? { table: ref } : {}), words: [{ label: "PRIMARY", detail: "primary key" }] };
    }
  }
  if (!listSlot) {
    // Oracle ALTER TABLE t MODIFY (c | / ADD (c |: the column's type.
    if (d === "oracle" && (fn === "MODIFY" || fn === "ADD") && isName(p) && (k - 1 === o || P(T[k - 1], ",")) && alterTarget(T, s)) return { kind: "types" };
    return undefined;
  }
  const listed = listedNames(T, o, k, d);
  const head = W(T[s]);
  // CREATE [UNIQUE] … INDEX | STATISTICS name ON t [USING m] (| — and T-SQL / PostgreSQL INCLUDE (|.
  // The rules below read the statement from its start: only for a statement of DDL size (a MySQL CREATE PROCEDURE is
  // one statement of any length).
  if (o - s > MAX_BACK) return undefined;
  if (head === "CREATE") {
    const on = findTop(T, s, o, "ON");
    if (on >= 0 && hasWord(T, s, on, ["INDEX", "STATISTICS"])) {
      let j = on + 1;
      if (W(T[j]) === "ONLY") j++;
      const c = chainAt(T, j, o - 1);
      if (c) {
        let after = c.next;
        if (W(T[after]) === "USING" && isName(T[after + 1])) after += 2;
        if (after === o || fn === "INCLUDE") return { kind: "columns", table: c.ref, listed };
      }
    }
  }
  // REFERENCES t (|
  const refd = chainEndingAt(T, o - 1, s);
  if (refd && W(T[refd.start - 1]) === "REFERENCES") return { kind: "columns", table: refd.ref, listed };
  // PRIMARY KEY (| , FOREIGN KEY (| , UNIQUE [KEY | INDEX] [name] (| , MySQL KEY | INDEX name (| , T-SQL … CLUSTERED (|
  if (keyList(T, o, d)) {
    // Inside CREATE TABLE t ( … ): the columns defined above; in ALTER TABLE t ADD …: the table's.
    const outer = enclosingParen(T, s, o);
    if (outer >= 0 && head === "CREATE" && hasWord(T, s, outer, ["TABLE"])) return { kind: "definedColumns", names: definedNames(T, outer, o), listed };
    const target = alterTarget(T, s);
    if (target && outer < 0) return { kind: "columns", table: target.ref, listed };
  }
  // Oracle ALTER TABLE t MODIFY (| / DROP (|: the table's columns.
  if (d === "oracle" && (fn === "MODIFY" || fn === "DROP") && alterTarget(T, s)) return { kind: "columns", table: alterTarget(T, s)!.ref, listed };
  if (d === "oracle" && fn === "ADD" && alterTarget(T, s)) return NONE;
  return undefined;
}

/** `(` at `o` opens a key's column list. */
function keyList(T: Token[], o: number, d: Dialect): boolean {
  const a = W(T[o - 1]), b = W(T[o - 2]);
  if (a === "KEY" && (b === "PRIMARY" || b === "FOREIGN")) return true;
  if (a === "UNIQUE") return true;
  if (d === "tsql" && (a === "CLUSTERED" || a === "NONCLUSTERED") && (b === "KEY" || b === "UNIQUE")) return true;
  // UNIQUE KEY name ( / KEY name ( / INDEX name ( (MySQL), UNIQUE INDEX (
  if ((a === "KEY" || a === "INDEX") && b === "UNIQUE") return true;
  if (d === "mySql" && isName(T[o - 1]) && (b === "KEY" || b === "INDEX")) return true;
  return false;
}

/** The parenthesis around `o` (at the statement's top level, -1 when none). */
function enclosingParen(T: Token[], s: number, o: number): number {
  let depth = 0;
  for (let i = o - 1; i >= s; i--) {
    if (P(T[i], ")")) depth++;
    else if (P(T[i], "(")) { if (depth === 0) return i; depth--; }
  }
  return -1;
}

/** Index of `word` at parenthesis depth 0 between `from` and `to` (exclusive), the last one; -1 when none. */
function findTop(T: Token[], from: number, to: number, word: string): number {
  let depth = 0, found = -1;
  for (let i = from; i < to; i++) {
    if (P(T[i], "(")) depth++;
    else if (P(T[i], ")")) depth--;
    else if (depth === 0 && W(T[i]) === word) found = i;
  }
  return found;
}

function hasWord(T: Token[], from: number, to: number, list: string[]): boolean {
  for (let i = from; i < to; i++) if (list.includes(W(T[i]))) return true;
  return false;
}

/** A table reference ends at `end` (`t`, `s.t`, `t x`, `t AS x`) after FROM / JOIN / UPDATE / INTO / a FROM list's comma. */
function tableRefBefore(T: Token[], end: number, s: number): TableRef | null {
  let e = end;
  const c = chainEndingAt(T, e, s);
  if (!c) return null;
  // `t x` / `t AS x`: the alias is the last name.
  const intro = (i: number) => ["FROM", "JOIN", "UPDATE", "INTO", "APPLY", "STRAIGHT_JOIN"].includes(W(T[i])) || P(T[i], ",");
  if (intro(c.start - 1)) return c.ref;
  if (c.ref.schema === undefined) {
    e = c.start - 1;
    if (W(T[e]) === "AS") e--;
    const t = chainEndingAt(T, e, s);
    if (t && intro(t.start - 1)) return t.ref;
  }
  return null;
}

/** ALTER TABLE [IF EXISTS] [ONLY] t …: the target and the index after it. */
function alterTarget(T: Token[], s: number): { ref: TableRef; next: number } | null {
  if (W(T[s]) !== "ALTER" || W(T[s + 1]) !== "TABLE") return null;
  let j = skipIfExists(T, s + 2);
  if (W(T[j]) === "ONLY") j++;
  return chainAt(T, j, T.length - 1);
}

const PRIVILEGES: Partial<Record<Dialect, Word[]>> = {
  tsql: [..."SELECT INSERT UPDATE DELETE EXECUTE REFERENCES ALTER CONTROL VIEW_SP_DEFINITION TAKE_SP_OWNERSHIP ALL".split(" ")].map((w) => ({ label: w.replace(/_SP_/g, " "), detail: "permission" })),
  pg: [..."SELECT INSERT UPDATE DELETE TRUNCATE REFERENCES TRIGGER USAGE EXECUTE CREATE CONNECT TEMPORARY ALL_SP_PRIVILEGES".split(" ")].map((w) => ({ label: w.replace(/_SP_/g, " "), detail: "privilege" })),
  mySql: [..."SELECT INSERT UPDATE DELETE EXECUTE CREATE ALTER DROP INDEX REFERENCES TRIGGER EVENT SHOW_SP_VIEW CREATE_SP_VIEW ALL_SP_PRIVILEGES".split(" ")].map((w) => ({ label: w.replace(/_SP_/g, " "), detail: "privilege" })),
  oracle: [..."SELECT INSERT UPDATE DELETE EXECUTE REFERENCES ALTER INDEX READ DEBUG ALL_SP_PRIVILEGES".split(" ")].map((w) => ({ label: w.replace(/_SP_/g, " "), detail: "privilege" })),
};

const IF_EXISTS: Word[] = [{ label: "IF EXISTS" }];

const SET_SCOPE = new Set(["SESSION", "LOCAL", "GLOBAL", "PERSIST", "PERSIST_ONLY"]);

/** Slots at the statement's top level, by how it starts. */
function statement(T: Token[], s: number, k: number, d: Dialect, prefix: string, newLine: boolean): Special | undefined {
  const v = (i: number) => W(T[i]);
  const p = T[k];
  const head = v(s);
  switch (head) {
    case "DROP": return drop(T, s, k, d);
    case "ALTER": {
      if (d === "oracle" && v(s + 1) === "SESSION") return alterSession(T, s, k, newLine);
      if (v(s + 1) === "TABLE") return alterTable(T, s, k, d);
      if (k === s) return undefined;
      const kind = kindAt(T, s + 1, d);
      if (kind && k === kind.next - 1) return kind.special;
      return undefined;
    }
    case "TRUNCATE": {
      let j = s + 1;
      if (v(j) === "TABLE") j++;
      else if (d === "tsql" || d === "oracle") return k === s ? words([{ label: "TABLE" }]) : undefined;
      j = skipIfExists(T, j);
      if (v(j) === "ONLY") j++;
      if (k === j - 1 || (P(p, ",") && d === "pg")) return { kind: "objects", kinds: ["table"], tier2: true };
      return NONE;
    }
    case "GRANT": case "REVOKE": case "DENY": return grant(T, s, k, d);
    case "COMMENT": {
      if (d !== "pg" && d !== "oracle" && d !== "duckDb") return undefined;
      if (v(s + 1) !== "ON") return undefined;
      if (k === s + 1) return words(["TABLE", "VIEW", "COLUMN", "FUNCTION", "SEQUENCE", "SCHEMA", "INDEX", "TYPE"].map((w) => ({ label: w })));
      if (v(s + 2) === "COLUMN" && k === s + 2) return objects("table", "view");
      const kind = kindAt(T, s + 2, d);
      if (kind && k === kind.next - 1) return kind.special;
      return k > s + 2 ? NONE : undefined;
    }
    case "CREATE": return create(T, s, k, d);
    case "SET": return set(T, s, k, d, prefix);
    case "SHOW": case "RESET": {
      if (d === "pg" && k === s) return words([...L.PG_SETTINGS, ...(head === "RESET" || head === "SHOW" ? [{ label: "ALL", detail: "every setting" }] : [])]);
      if (d === "duckDb" && head === "RESET" && (k === s || (k === s + 1 && SET_SCOPE.has(v(s + 1))))) return words(L.DUCKDB_SETTINGS);
      return undefined;
    }
    case "PRAGMA": {
      if (d === "sqlite" && k === s) return words(L.SQLITE_PRAGMAS);
      if (d === "duckDb" && k === s) return words(L.DUCKDB_PRAGMAS);
      return undefined;
    }
    case "UPDATE": {
      if (d === "tsql" && v(s + 1) === "STATISTICS") return k === s + 1 ? objects("table", "view") : NONE;
      return undefined;
    }
    case "ANALYZE": case "VACUUM": {
      if (d === "mySql" || d === "tsql" || d === "oracle") break;
      if (d === "sqlite" && head === "VACUUM") return undefined;
      let j = s + 1;
      while (["VERBOSE", "FULL", "FREEZE", "ANALYZE", "SKIP_LOCKED"].includes(v(j))) j++;
      if (k === j - 1 || (P(p, ",") && d === "pg")) return objects("table");
      return undefined;
    }
    case "DESCRIBE": case "DESC": {
      if ((d === "mySql" || d === "duckDb") && k === s) return objects("table", "view");
      return undefined;
    }
    case "LOCK": {
      if (d === "sqlite" || d === "duckDb" || d === "tsql") return undefined;
      let j = s + 1;
      if (v(j) === "TABLE" || v(j) === "TABLES") j++;
      if (k === j - 1 || P(p, ",")) return { kind: "objects", kinds: ["table"], tier2: true };
      return undefined;
    }
  }
  // MySQL ANALYZE | OPTIMIZE | CHECK | REPAIR | CHECKSUM TABLE |
  if (d === "mySql" && ["ANALYZE", "OPTIMIZE", "CHECK", "REPAIR", "CHECKSUM"].includes(head) && v(s + 1) === "TABLE") {
    if (k === s + 1 || P(p, ",")) return objects("table");
  }
  return undefined;
}

function drop(T: Token[], s: number, k: number, d: Dialect): Special | undefined {
  if (k === s) return undefined; // DROP |: the object kind words are the general model's
  const kind = kindAt(T, s + 1, d);
  if (!kind) return NONE;
  const j = skipIfExists(T, kind.next);
  const p = T[k];
  const sp: Special = kind.special.kind === "objects" && kind.special.kinds.includes("table") ? { ...kind.special, tier2: true } : kind.special;
  // DROP TABLE |: the objects and IF EXISTS (T-SQL 2016+, PostgreSQL, MySQL, SQLite, DuckDB, Oracle 23ai).
  if (k === kind.next - 1) return sp.kind === "objects" ? { ...sp, words: IF_EXISTS } : sp;
  if (W(p) === "IF" && k === kind.next) return words([{ label: "EXISTS" }]);
  if (k === j - 1) return sp;
  // DROP TABLE a, | (a list of names).
  if (P(p, ",")) return sp;
  // DROP INDEX ix ON | (T-SQL, MySQL).
  if (kind.special.kind === "indexes" && W(p) === "ON") return objects("table", "view");
  return NONE;
}

function create(T: Token[], s: number, k: number, d: Dialect): Special | undefined {
  const v = (i: number) => W(T[i]);
  const p = T[k];
  let j = s + 1;
  let replace = false;
  if (v(j) === "OR" && (v(j + 1) === "REPLACE" || v(j + 1) === "ALTER")) { replace = true; j += 2; }
  if (k - s > MAX_BACK) return undefined;
  while (["UNIQUE", "CLUSTERED", "NONCLUSTERED", "BITMAP", "FULLTEXT", "SPATIAL", "TEMP", "TEMPORARY", "GLOBAL", "LOCAL", "UNLOGGED", "MATERIALIZED", "EDITIONABLE", "NONEDITIONABLE", "FORCE", "NOFORCE", "VIRTUAL"].includes(v(j))) j++;
  const w = v(j);
  // Decided on what is created, in its header only: a view's or routine's body (`CREATE VIEW v AS SELECT … FROM o USE
  // INDEX (ix) JOIN c ON |`) is a query, whose ON lists columns (review 2026-12-03).
  const header = !hasWord(T, j + 1, k, ["AS", "BEGIN", "IS"]);
  // ON |: an index's, a trigger's or statistics' table.
  if (W(p) === "ON" && header && (w === "INDEX" || w === "TRIGGER" || (d === "tsql" && w === "STATISTICS"))) return objects("table", "view");
  // CREATE SYNONYM s FOR | (T-SQL, Oracle).
  if (W(p) === "FOR" && w === "SYNONYM") return objects("table", "view", "proc", "func");
  if (!["TABLE", "VIEW", "INDEX", "SEQUENCE", "PROCEDURE", "PROC", "FUNCTION", "TRIGGER", "SCHEMA", "TYPE", "SYNONYM", "PACKAGE", "DATABASE", "STATISTICS"].includes(w)) return undefined;
  let after = j + 1;
  if (w === "PACKAGE" && v(after) === "BODY") after++;
  if (w === "INDEX" && v(after) === "CONCURRENTLY") after++;
  after = skipIfExists(T, after);
  if (k !== after - 1) {
    // CREATE INDEX ix |: ON.
    if ((w === "INDEX" || w === "STATISTICS") && k === after && isName(p)) return words([{ label: "ON" }]);
    return undefined;
  }
  // The name of what is created: a new one, except when an existing one is replaced (CREATE OR REPLACE VIEW |).
  if (replace) {
    const kind = kindAt(T, j, d);
    if (kind && kind.special.kind === "objects") return kind.special;
  }
  return NONE;
}

const ALTER_ACTIONS = new Set(["ADD", "ALTER", "DROP", "MODIFY", "CHANGE", "RENAME", "SET", "ENABLE", "DISABLE", "WITH", "NOCHECK", "CHECK", "SWITCH", "REBUILD", "OWNER", "ATTACH", "DETACH", "VALIDATE"]);

function alterTable(T: Token[], s: number, k: number, d: Dialect): Special | undefined {
  const v = (i: number) => W(T[i]);
  const p = T[k];
  let j = skipIfExists(T, s + 2);
  if (v(j) === "ONLY") j++;
  const tables: Special = { kind: "objects", kinds: ["table"], tier2: true };
  if (k < j) return k === s + 1 || k === j - 1 ? tables : undefined;
  const target = chainAt(T, j, k);
  if (!target) return k === j - 1 ? tables : undefined;
  if (k === target.next - 1) return words(L.ALTER_TABLE_ACTIONS[d]);
  if (k < target.next) return undefined;
  const t = target.ref;
  if (k - target.next > MAX_BACK) return undefined;
  // The action the cursor is in: it starts right after the target or after a comma outside parentheses
  // (`ADD c numeric(10, 2)` is one action).
  // `act`: where the item holding the cursor starts (right after the target, or after a comma outside parentheses: `ADD c
  // numeric(10, 2)` is one item); `action`: the last item that starts with an action word. T-SQL lists several columns
  // under one ADD / DROP COLUMN (`ADD a int, b int, |`), whose later items start with a name.
  let act = target.next, action = target.next;
  for (let i = target.next, depth = 0; i <= k; i++) {
    if (P(T[i], "(")) depth++;
    else if (P(T[i], ")")) depth--;
    else if (depth === 0 && P(T[i], ",")) {
      act = i + 1;
      if (i + 1 <= k && ALTER_ACTIONS.has(v(i + 1))) action = i + 1;
    }
  }
  const listAction = d === "tsql" && act !== action;
  if (act === k + 1 || listAction) {
    if (d === "tsql" && v(action) === "DROP" && v(action + 1) === "COLUMN") {
      if (act !== k + 1) return NONE;
      // DROP COLUMN a, b, |: the other columns.
      const listed: string[] = [];
      for (let i = skipIfExists(T, action + 2); i <= k; i++) if (isName(T[i]) && (P(T[i - 1], ",") || i === skipIfExists(T, action + 2))) listed.push(T[i].value);
      return { kind: "columns", table: t, listed };
    }
    if ((d === "tsql" || d === "oracle") && v(action) === "ADD" && v(action + 1) !== "CONSTRAINT") {
      if (act === k + 1) return NONE; // ADD a int, |: a new column's name
      // ADD a int, b |: its type.
      if (k === act && isName(T[act])) return { kind: "types" };
      return undefined;
    }
    if (act === k + 1) return words(L.ALTER_TABLE_ACTIONS[d]);
  }
  const a = v(act);
  const at = (n: number) => act + n;
  const columns = (extra?: Word[]): Special => ({ kind: "columns", table: t, listed: [], ...(extra ? { words: extra } : {}) });
  switch (a) {
    case "ADD": {
      if (k === act) return words(L.ADD_WORDS[d]);
      if (v(at(1)) === "CONSTRAINT") {
        if (k === at(1)) return NONE;
        if (k === at(2)) return words(L.CONSTRAINT_KINDS[d]);
        return undefined;
      }
      let n = at(1);
      if (v(n) === "COLUMN") n = skipIfExists(T, n + 1);
      if (k === n - 1) return NONE; // ADD COLUMN |: a new name
      if (k === n && isName(T[n]) && !["PRIMARY", "FOREIGN", "UNIQUE", "CHECK", "INDEX", "KEY", "CONSTRAINT", "PARTITION", "FULLTEXT", "SPATIAL", "PERIOD", "DEFAULT"].includes(v(n))) return { kind: "types" };
      return undefined;
    }
    case "ALTER": {
      if (k === act) return d === "tsql" ? words([{ label: "COLUMN" }]) : d === "oracle" ? undefined : columns([{ label: "COLUMN" }]);
      let n = at(1);
      if (v(n) === "COLUMN") {
        if (k === n) return columns();
        n++;
      }
      if (k === n && isName(T[n])) {
        if (d === "tsql") return { kind: "types" };
        if (d === "pg" || d === "duckDb") return words(L.ALTER_COLUMN_ACTIONS);
        if (d === "mySql") return words(["SET DEFAULT", "DROP DEFAULT", "SET VISIBLE", "SET INVISIBLE"].map((label) => ({ label, detail: "ALTER COLUMN" })));
      }
      // PostgreSQL / DuckDB ALTER COLUMN c [SET DATA] TYPE |
      if ((d === "pg" || d === "duckDb") && W(p) === "TYPE" && k > n) return { kind: "types" };
      return undefined;
    }
    case "DROP": {
      if (k === act) return words(L.DROP_WORDS[d]);
      if (v(at(1)) === "COLUMN" || v(at(1)) === "CONSTRAINT") {
        const n = skipIfExists(T, at(2));
        if (W(p) === "IF" && k === at(2)) return words([{ label: "EXISTS" }]);
        if (k === at(1) || k === n - 1) return v(at(1)) === "COLUMN" ? columns(k === at(1) && d !== "oracle" ? IF_EXISTS : undefined) : { kind: "constraints", table: t };
        return NONE;
      }
      if (d === "mySql" && (v(at(1)) === "INDEX" || v(at(1)) === "KEY") && k === at(1)) return { kind: "indexes", table: t };
      if (d === "mySql" && v(at(1)) === "FOREIGN" && v(at(2)) === "KEY" && k === at(2)) return { kind: "constraints", table: t };
      return NONE;
    }
    case "MODIFY": case "CHANGE": {
      if (d !== "mySql" && !(d === "oracle" && a === "MODIFY")) return undefined;
      if (k === act) return d === "mySql" ? columns([{ label: "COLUMN" }]) : columns();
      let n = at(1);
      if (v(n) === "COLUMN") {
        if (k === n) return columns();
        n++;
      }
      // MODIFY c | (a type); CHANGE old new | (a type; old's new name first).
      if (a === "MODIFY" && k === n && isName(T[n])) return { kind: "types" };
      if (a === "CHANGE" && k === n) return NONE;
      if (a === "CHANGE" && k === n + 1 && isName(T[n + 1])) return { kind: "types" };
      return undefined;
    }
    case "RENAME": {
      if (k === act) return words((d === "mySql" ? ["COLUMN", "TO", "INDEX", "KEY"] : d === "pg" || d === "oracle" ? ["COLUMN", "TO", "CONSTRAINT"] : ["COLUMN", "TO"]).map((label) => ({ label })));
      if (v(at(1)) === "COLUMN" && k === at(1)) return columns();
      if (v(at(1)) === "CONSTRAINT" && k === at(1)) return { kind: "constraints", table: t };
      if (d === "mySql" && (v(at(1)) === "INDEX" || v(at(1)) === "KEY") && k === at(1)) return { kind: "indexes", table: t };
      return NONE;
    }
    case "SET": {
      if (d === "pg" && v(at(1)) === "SCHEMA" && k === at(1)) return { kind: "schemas" };
      return undefined;
    }
    case "ENABLE": case "DISABLE": {
      if (v(at(1)) === "CONSTRAINT" && k === at(1)) return { kind: "constraints", table: t };
      return undefined;
    }
    case "WITH": case "NOCHECK": case "CHECK": {
      if (d === "tsql" && W(p) === "CONSTRAINT") return { kind: "constraints", table: t };
      return undefined;
    }
  }
  return undefined;
}

function grant(T: Token[], s: number, k: number, d: Dialect): Special | undefined {
  if (d === "sqlite" || d === "duckDb") return NONE;
  if (k - s > MAX_BACK) return undefined;
  const v = (i: number) => W(T[i]);
  const p = T[k];
  const on = findTop(T, s, k + 1, "ON");
  if (on < 0) {
    // GRANT | / GRANT SELECT, |: the privileges.
    if (k === s || P(p, ",")) return words(PRIVILEGES[d] ?? []);
    return undefined;
  }
  if (findTop(T, on, k + 1, "TO") >= 0 || findTop(T, on, k + 1, "FROM") >= 0) return NONE;
  const execute = hasWord(T, s, on, ["EXECUTE", "EXEC"]);
  const defaultKinds: ObjectKind[] = execute ? ["proc", "func"] : ["table", "view"];
  if (k === on) return objects(...defaultKinds);
  // T-SQL ON OBJECT::| / SCHEMA::| (`::` lexes as two ':' there).
  if (d === "tsql" && p.kind === "operator" && p.value === ":" && T[k - 1]?.kind === "operator" && T[k - 1].value === ":") {
    if (v(k - 2) === "SCHEMA") return { kind: "schemas" };
    if (v(k - 2) === "OBJECT") return objects("table", "view", "proc", "func");
    return NONE;
  }
  // PostgreSQL ON ALL TABLES IN SCHEMA |
  if (v(k) === "SCHEMA" && v(k - 1) === "IN") return { kind: "schemas" };
  if (k === on + 1) {
    const w = v(on + 1);
    if (w === "ROUTINE") return objects("proc", "func");
    if (w === "ALL") return words(["TABLES IN SCHEMA", "SEQUENCES IN SCHEMA", "FUNCTIONS IN SCHEMA", "PROCEDURES IN SCHEMA"].map((label) => ({ label })));
    const kind = kindAt(T, on + 1, d);
    if (kind) return kind.special;
  }
  if (P(p, ",")) return objects(...defaultKinds);
  return NONE;
}

function set(T: Token[], s: number, k: number, d: Dialect, prefix: string): Special | undefined {
  const v = (i: number) => W(T[i]);
  const p = T[k];
  if (prefix.startsWith("@")) return undefined; // a user variable (`SET @x`): the general model
  if (T[s + 1]?.kind === "variable") return undefined;
  let j = s + 1;
  if ((d === "pg" || d === "mySql" || d === "duckDb") && SET_SCOPE.has(v(j))) j++;
  const transaction = (at: number): Special | undefined => {
    // SET TRANSACTION | / … ISOLATION LEVEL |
    if (k === at) {
      if (d === "tsql") return words([{ label: "ISOLATION LEVEL", detail: "transaction" }]);
      if (d === "pg") return words(L.PG_TRANSACTION_MODES);
      if (d === "mySql") return words(L.MYSQL_TRANSACTION_MODES);
      if (d === "oracle") return words(L.ORACLE_TRANSACTION_MODES);
      return undefined;
    }
    if (v(k) === "LEVEL" && v(k - 1) === "ISOLATION") return words(L.ISOLATION_LEVELS[d]);
    if (P(p, ",") && (d === "pg" || d === "mySql")) return words(d === "pg" ? L.PG_TRANSACTION_MODES : L.MYSQL_TRANSACTION_MODES);
    return NONE;
  };
  // Past `=` / `:=` / TO of the current assignment the value is an expression (a routine's `SET v = v + |`): the general
  // model's, with its variables, columns and functions (review 2026-12-02). pg `SET search_path TO |` is read below.
  if (d !== "tsql" && !(d === "pg" && v(j) === "SEARCH_PATH")) {
    for (let i = k; i > s; i--) {
      if (P(T[i], ",")) break;
      if ((T[i].kind === "operator" && (T[i].value === "=" || T[i].value === ":=")) || W(T[i]) === "TO") return undefined;
    }
  }
  switch (d) {
    case "tsql": {
      if (k === s) return { kind: "words", words: L.TSQL_SET_OPTIONS, variables: true };
      const opt = v(s + 1);
      if (opt === "TRANSACTION") return transaction(s + 1);
      if (k === s + 1) {
        if (L.TSQL_ON_OFF_OPTIONS.has(opt)) return words(L.ON_OFF);
        if (opt === "STATISTICS") return words(L.TSQL_STATISTICS);
        if (opt === "IDENTITY_INSERT") return objects("table");
        if (opt === "DEADLOCK_PRIORITY") return words(L.TSQL_DEADLOCK_PRIORITY);
        if (opt === "DATEFORMAT") return words(L.TSQL_DATEFORMAT);
        return undefined; // SET ROWCOUNT | / LANGUAGE | …: a value, the general model's (variables too)
      }
      if (opt === "STATISTICS" && k === s + 2) return words(L.ON_OFF);
      if (opt === "IDENTITY_INSERT" && chainAt(T, s + 2, k)?.next === k + 1) return words(L.ON_OFF);
      // SET NOCOUNT, XACT_ABORT ON: a comma-separated option list.
      if (P(p, ",") && L.TSQL_ON_OFF_OPTIONS.has(opt)) return words(L.TSQL_SET_OPTIONS.filter((w) => L.TSQL_ON_OFF_OPTIONS.has(w.label)));
      return NONE;
    }
    case "pg": {
      if (k === j - 1) return words(L.PG_SETTINGS);
      const opt = v(j);
      if (opt === "TRANSACTION") return transaction(j);
      if (opt === "SESSION" && v(j + 1) === "CHARACTERISTICS" && v(j + 2) === "AS" && v(j + 3) === "TRANSACTION") return transaction(j + 3);
      if (opt === "SEARCH_PATH" && (v(j + 1) === "TO" || (T[j + 1]?.kind === "operator" && T[j + 1].value === "="))) {
        if (k === j + 1 || P(p, ",")) return { kind: "schemas" };
        return NONE;
      }
      if (opt === "TIME" && v(j + 1) === "ZONE" && k === j + 1) return words(["LOCAL", "DEFAULT", "'UTC'"].map((label) => ({ label })));
      if (k === j) return words(["TO", "="].map((label) => ({ label })));
      return NONE;
    }
    case "mySql": {
      // A stored program's local variables are SET too (`SET total = 1, |`): the script's variables beside the options.
      if (k === j - 1) return { kind: "words", words: L.MYSQL_SET_OPTIONS, variables: true };
      const opt = v(j);
      if (opt === "TRANSACTION") return transaction(j);
      if ((opt === "NAMES" && k === j) || (opt === "CHARACTER" && v(j + 1) === "SET" && k === j + 1)) return words(L.MYSQL_CHARSETS);
      if (P(p, ",")) return { kind: "words", words: L.MYSQL_SET_OPTIONS, variables: true };
      return NONE;
    }
    case "duckDb": {
      if (k === j - 1) return words(L.DUCKDB_SETTINGS);
      return NONE;
    }
    case "oracle": {
      if (v(s + 1) === "TRANSACTION") return transaction(s + 1);
      return undefined;
    }
    default: return undefined;
  }
}

function alterSession(T: Token[], s: number, k: number, newLine: boolean): Special | undefined {
  const v = (i: number) => W(T[i]);
  const p = T[k];
  if (k === s + 1) return words(L.ORACLE_ALTER_SESSION);
  if (v(s + 2) !== "SET") return NONE;
  if (k === s + 2) return words(L.ORACLE_SESSION_PARAMS);
  if (p.kind === "operator" && p.value === "=") {
    if (v(k - 1) === "CURRENT_SCHEMA") return { kind: "schemas" };
    if (v(k - 1) === "ISOLATION_LEVEL") return words(L.ISOLATION_LEVELS.oracle);
    return NONE;
  }
  // ALTER SESSION SET A = x |: the next parameter — on a new line, the next statement may start (the general model).
  if (k >= s + 5 && T[k - 1]?.kind === "operator" && T[k - 1].value === "=") return newLine ? undefined : words(L.ORACLE_SESSION_PARAMS);
  return NONE;
}

// ---- strings and comments ----

const SEQUENCE_STRING_FUNCS = new Set(["NEXTVAL", "CURRVAL", "SETVAL"]);
const DATEPART_STRING_FUNCS = new Set(["DATE_TRUNC", "DATE_PART", "DATEDIFF", "DATE_DIFF", "DATETRUNC", "DATE_SUB", "DATESUB"]);

/**
 * Inside the string at `idx` (its text up to the cursor in `inside`): PostgreSQL / DuckDB `nextval('|` (a sequence) and
 * `date_trunc('|` (a date part), the first argument of the call.
 */
export function stringSlot(T: Token[], idx: number, asked: Dialect): Special | undefined {
  const d = grammarDialect(asked);
  if (d !== "pg" && d !== "duckDb") return undefined;
  if (!P(T[idx - 1], "(")) return undefined;
  const fn = W(T[idx - 2]);
  if (SEQUENCE_STRING_FUNCS.has(fn)) return objects("sequence");
  if (DATEPART_STRING_FUNCS.has(fn) && L.STRING_DATEPARTS[d].length) return words(L.STRING_DATEPARTS[d]);
  return undefined;
}

/** Inside an optimizer-hint comment (`SELECT /*+ |`, Oracle and MySQL): the hints. `before`: the code token before it. */
export function hintSlot(commentText: string, before: Token | undefined, d: Dialect): Special | undefined {
  if (d !== "oracle" && d !== "mySql") return undefined;
  if (!commentText.startsWith("/*+") && !(d === "oracle" && commentText.startsWith("--+"))) return undefined;
  if (!["SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "REPLACE"].includes(W(before))) return undefined;
  // Inside a hint's own parentheses (`INDEX(o |`) the arguments are names: no list.
  let depth = 0;
  for (const ch of commentText) {
    if (ch === "(") depth++;
    else if (ch === ")") depth = Math.max(0, depth - 1);
  }
  if (depth > 0) return NONE;
  return words(d === "oracle" ? L.ORACLE_HINTS : L.MYSQL_HINTS);
}
