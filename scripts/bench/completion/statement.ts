// Reads a benchmark query: which word of it is a table, an alias, a column, a keyword …, and what each name stands for in
// the schema. It is the benchmark's own reader (not the product's scanner), so a mistake of the product's is not repeated
// in what the benchmark expects. It reads the dialect's tokens, and only as much SQL as the corpus uses: a name it cannot
// resolve is an error of the corpus (__tests__/corpus.test.ts), never skipped.
//
// The corpus' convention, as most people write SQL: keywords and data types in UPPER CASE, names as the schema spells
// them (Oracle: in lower case, which the server folds).
import type { Dialect, SnapObject } from "../../../src/ipc/contract";
import { tokenize, type Token } from "../../../src/editor/completion/lexer";
import type { BenchSchema } from "./schemaFile";

/** What stands at a position. `name`: a new name or a word no list is expected for; never scored. */
export type WordKind =
  | "table" | "joinTarget" | "column" | "qualifiedColumn" | "joinCondition" | "alias" | "function" | "keyword" | "type" | "variable" | "name";

/** A relation a query level can name columns of. `columns` null: not known from the schema or the text. */
export interface Source {
  alias?: string;
  aliasQuoted?: boolean;
  name?: string;
  schema?: string;
  object?: SnapObject;
  columns: string[] | null;
  /** The query it is (a derived table or CTE): its select list gives the columns. */
  query?: Level;
  /** Where the reference starts (a token). */
  at: number;
}

export interface Level {
  parent: Level | null;
  sources: Source[];
  ctes: Map<string, { query: Level; columns: string[] | null }>;
  /** The select list: token ranges of its items, [from, to). */
  items: [number, number][];
  /** The first operand of a UNION …: ORDER BY reads its names. */
  first: Level | null;
  /** A PIVOT: its columns are values, so any name may be one. */
  open: boolean;
}

export interface Word {
  /** The token's place in the statement's tokens. */
  at: number;
  start: number;
  end: number;
  kind: WordKind;
  clause: string;
  level: Level;
  /** Parentheses open around it inside its select item (edit mode closes them). */
  depth: number;
}

export interface Statement {
  text: string;
  dialect: Dialect;
  tokens: Token[];
  words: Word[];
  /** What could not be resolved: the corpus test lists them. */
  errors: string[];
}

const UPPER_WORD = /^[A-Z][A-Z0-9_]+$/;
export const isName = (t: Token | undefined): t is Token => !!t && (t.kind === "ident" || t.kind === "qident" || t.kind === "keyword");
export const isSign = (t: Token | undefined, v: string): boolean => !!t && (t.kind === "punct" || t.kind === "operator") && t.value === v;

/** Upper-case words that take a parenthesis without being a function. */
const NOT_A_CALL = new Set(`IN VALUES EXISTS AND OR NOT OVER ON AS FROM BY WHERE HAVING SELECT USING APPLY FILTER GROUP THEN WHEN ELSE CASE SET
  PIVOT ROLLUP CUBE EXCLUDE REPLACE CONFLICT ALL ANY UNION PERCENT INDEX INSERT LATERAL TOP LIMIT INTERVAL WINDOW OPTION JOIN INTO TABLE`.split(/\s+/));
const LITERAL_WORDS = new Set(["true", "false", "null"]);
/** Built-in row sources the corpus reads, with their columns. */
const ROW_SOURCES: Record<string, string[]> = {
  pragma_table_info: ["cid", "name", "type", "notnull", "dflt_value", "pk"],
  json_each: ["key", "value", "type", "atom", "id", "parent", "fullkey", "path"],
};
/** Qualifiers that name the row a DML statement writes. */
export const PSEUDO = new Set(["inserted", "deleted", "excluded"]);
/** Functions whose argument list holds a FROM of their own. */
const CALLS_WITH_FROM = new Set(["EXTRACT", "TRIM", "SUBSTRING"]);

/** A text's tokens without its comments: a fresh list each time (the editor's own cache reuses its arrays). */
export const codeTokens = (text: string, dialect: Dialect): Token[] => tokenize(text, dialect).filter((t) => t.kind !== "comment");

/** The form a written name is looked up by on the engine (its folding; the engines that ignore case: lower case). */
export function foldName(value: string, quoted: boolean, dialect: Dialect): string {
  if (dialect === "oracle") return quoted ? value : value.toUpperCase();
  if (dialect === "pg" || dialect === "cockroachDb" || dialect === "cql") return quoted ? value : value.toLowerCase();
  if (dialect === "clickHouse") return value;
  return value.toLowerCase();
}
/** The same form of a name as the catalog stores it. */
const stored = (name: string, dialect: Dialect): string => foldName(name, true, dialect);
const foldToken = (t: Pick<Token, "value" | "kind">, dialect: Dialect): string => foldName(t.value, t.kind === "qident", dialect);

/** A query's column names, "" for an unnamed one; null when not known. */
function outputsOf(level: Level, st: Statement, seen: Set<Level> = new Set()): string[] | null {
  if (level.open || seen.has(level)) return null;
  seen.add(level);
  const T = st.tokens, out: string[] = [];
  for (const [from, to] of level.items) {
    if (to <= from) continue;
    const last = T[to - 1];
    let star = -1;
    for (let i = from; i < to && star < 0; i++) if (isSign(T[i], "*") && (i === from || isSign(T[i - 1], "."))) star = i;
    if (star >= 0 && (star === to - 1 || isName(T[star + 1]))) {
      const q = star > from ? T[star - 2] : undefined;
      for (const s of level.sources) {
        if (q && !sameSource(s, q, st)) continue;
        const cols = columnsOf(s, st, seen);
        if (cols === null) return null;
        out.push(...cols);
      }
      continue;
    }
    out.push(isName(last) ? foldToken(last, st.dialect) : "");
  }
  return out;
}

/** A source's columns in the form names are looked up by; null when not known. */
export function columnsOf(s: Source, st: Statement, seen?: Set<Level>): string[] | null {
  if (s.columns) return s.columns.map((c) => stored(c, st.dialect));
  if (s.query) return outputsOf(s.query, st, seen);
  return s.object?.columns ? s.object.columns.map((c) => stored(c.name, st.dialect)) : null;
}

/** Whether the word `q` names the source: its alias, or its name when it has none. */
function sameSource(s: Source, q: Pick<Token, "value" | "kind">, st: Statement): boolean {
  const want = foldToken(q, st.dialect);
  if (s.alias !== undefined) return foldName(s.alias, !!s.aliasQuoted, st.dialect) === want;
  return s.name !== undefined && (s.object ? stored(s.object.name, st.dialect) : foldName(s.name, false, st.dialect)) === want;
}

/** The schema an unqualified name is looked up in. */
export function defaultSchema(schema: BenchSchema): string {
  switch (schema.engine) {
    case "mssql": return "dbo";
    case "pg": case "cockroachDb": return "public";
    case "sqlite": case "duckDb": return "main";
    case "oracle": return schema.loginSchema ?? "";
    default: return schema.snapshot.database;
  }
}

export const RELATIONS: readonly SnapObject["kind"][] = ["table", "view", "tvf"];
export const ROUTINES: readonly SnapObject["kind"][] = ["func", "proc", "tvf", "sequence"];

/** The schema's object a written name stands for, by the engine's own rules. */
export function findObject(schema: BenchSchema, dialect: Dialect, name: Pick<Token, "value" | "kind">, inSchema: Pick<Token, "value" | "kind"> | undefined, kinds = RELATIONS): SnapObject | undefined {
  const want = foldToken(name, dialect);
  const where = inSchema ? foldToken(inSchema, dialect) : stored(defaultSchema(schema), dialect);
  return schema.snapshot.objects.find((o) => kinds.includes(o.kind) && stored(o.name, dialect) === want && stored(o.schema, dialect) === where);
}

/** Whether a written name is one of the schema's schemas. */
export const isSchema = (schema: BenchSchema, dialect: Dialect, t: Pick<Token, "value" | "kind">): boolean =>
  schema.snapshot.objects.some((o) => stored(o.schema, dialect) === foldToken(t, dialect));

/** The fields of a column whose type a user made (`ship_to.city`), in the form names are looked up by; undefined for any other word. */
export function fieldsOf(schema: BenchSchema, st: Statement, level: Level, column: Pick<Token, "value" | "kind">): string[] | undefined {
  const want = foldToken(column, st.dialect);
  const type = level.sources.flatMap((s) => s.object?.columns ?? []).find((c) => stored(c.name, st.dialect) === want)?.type;
  const name = type?.startsWith("frozen<") ? type.slice(7, -1) : type;
  return schema.snapshot.objects.find((o) => o.kind === "type" && o.name === name)?.columns?.map((c) => stored(c.name, st.dialect));
}

/** The source a qualifier names, the innermost level's first. */
export function findSource(level: Level, q: Pick<Token, "value" | "kind">, st: Statement): Source | undefined {
  for (let l: Level | null = level; l; l = l.parent) {
    const s = l.sources.find((x) => sameSource(x, q, st));
    if (s) return s;
  }
  return undefined;
}

/** The sources of the innermost level that hold an unqualified column; empty when none does, null when a level may. */
export function columnSources(st: Statement, level: Level, name: Pick<Token, "value" | "kind">): Source[] | null {
  const want = foldToken(name, st.dialect);
  for (let l: Level | null = level; l; l = l.parent) {
    const hits = l.sources.filter((s) => columnsOf(s, st)?.includes(want));
    if (hits.length) return hits;
    if (l.open || l.sources.some((s) => columnsOf(s, st) === null)) return null;
  }
  return [];
}

/**
 * The word names a table, or a column of one, that the statement names only further on (`SELECT o.|status … FROM orders
 * o`): typed from the left, nothing before it says what it is.
 */
export function namedLater(st: Statement, w: Word): boolean {
  const t = st.tokens[w.at];
  const later = (s: Source | undefined): boolean => !!s && s.at > w.at;
  switch (w.kind) {
    case "alias": return later(findSource(w.level, t, st));
    case "qualifiedColumn": return later(findSource(w.level, st.tokens[w.at - 2], st));
    case "column": {
      const from = columnSources(st, w.level, t);
      return from === null ? later(w.level.sources[0]) : from.length > 0 && from.every(later);
    }
    default: return false;
  }
}

/** The names the level's select list gives with AS (its first operand's too: ORDER BY after a UNION reads those). */
export function selectNames(st: Statement, level: Level): string[] {
  const out: string[] = [];
  for (const l of [level, level.first]) {
    for (const [from, to] of l?.items ?? []) {
      const last = st.tokens[to - 1];
      if (to - from > 1 && isName(last) && st.tokens[to - 2]?.upper === "AS") out.push(foldToken(last, st.dialect));
    }
  }
  return out;
}

/** The table a DML statement writes, seen from one of its levels. */
export function dmlTarget(level: Level): Source | undefined {
  for (let l: Level | null = level; l; l = l.parent) if (l.sources[0]) return l.sources[0];
  return undefined;
}

interface Note { level: Level; clause: string; role?: WordKind; depth: number }

/** Reads the query's statements, one level per SELECT and one for a DML statement's own tables. */
export function readStatement(text: string, dialect: Dialect, schema: BenchSchema): Statement {
  const T = codeTokens(text, dialect);
  const st: Statement = { text, dialect, tokens: T, words: [], errors: [] };
  const notes: (Note | undefined)[] = new Array(T.length);
  const temps = new Map<string, Level>();
  /** The upper-cased word at `i`, "" for anything else and for the last part of a dotted name. */
  const up = (i: number): string => (isName(T[i]) && T[i].kind !== "qident" && !isSign(T[i - 1], ".") ? T[i].upper : "");
  const newLevel = (parent: Level | null): Level => ({ parent, sources: [], ctes: new Map(), items: [], first: null, open: false });
  const queryStarts = (i: number): boolean => ["SELECT", "WITH"].includes(up(i)) || (up(i) === "FROM" && dialect === "duckDb");

  /**
   * One statement or query from token `i`: returns where it ends (its `;` or `)`, or past the last token). `owner`: the
   * INSERT whose SELECT it is; ON CONFLICT, ON DUPLICATE KEY and RETURNING after it are that statement's.
   */
  function query(i: number, level: Level, owner?: Level): number {
    let L = level;
    let clause = "start";
    /** What an object name here would be; null where none starts. */
    let expect: "table" | "joinTarget" | null = null;
    /** The statement's verb, where it decides how a later word is read. */
    let verb = "";
    let itemFrom = -1, selectDepth = 0;
    const stack: { clause: string; call: string }[] = [];
    const note = (at: number, role?: WordKind) => { notes[at] = { level: L, clause, role, depth: stack.length - selectDepth }; };
    const closeItem = (at: number) => { if (itemFrom >= 0) { L.items.push([itemFrom, at]); itemFrom = -1; } };
    /** A clause word at `at`: the select list ends there. */
    const turn = (next: string, at: number) => {
      if (clause === "select" && stack.length === selectDepth) closeItem(at);
      clause = next;
      expect = null;
      note(at);
    };

    /** The alias (and column list) after a source at `j`; returns the token after it. */
    const alias = (j: number, s: Source): number => {
      if (up(j) === "AS" && up(j + 1) === "OF") { // a read of the past (AS OF SYSTEM TIME f() / AS OF TIMESTAMP '…')
        note(j); note(j + 1);
        for (j += 2; ["SYSTEM", "TIME", "TIMESTAMP"].includes(up(j)); j++) note(j);
        if (isName(T[j]) && isSign(T[j + 1], "(")) { note(j); j = args(j + 1); } else if (T[j]?.kind === "string") j++;
      }
      if (up(j) === "AS") { note(j); j++; }
      const t = T[j];
      if (!isName(t) || (t.kind !== "qident" && UPPER_WORD.test(t.value)) || isSign(T[j + 1], ".")) return j;
      note(j, "name");
      s.alias = t.value;
      s.aliasQuoted = t.kind === "qident";
      j++;
      if (isSign(T[j], "(")) {
        s.columns = [];
        for (j++; j < T.length && !isSign(T[j], ")"); j++) if (isName(T[j])) { note(j, "name"); s.columns.push(T[j].value); }
        j++;
      }
      return j;
    };

    /** The argument list at `j` (its `(`): expressions of this clause; returns the token after its `)`. */
    const args = (j: number): number => {
      let depth = 0;
      for (; j < T.length; j++) {
        if (isSign(T[j], "(")) {
          if (queryStarts(j + 1)) j = query(j + 1, newLevel(L));
          else depth++;
        } else if (isSign(T[j], ")")) {
          if (--depth === 0) return j + 1;
        } else if (isName(T[j]) || T[j].kind === "variable") {
          // `header = true`: an option's name, not a column.
          note(j, isSign(T[j + 1], "=") ? "name" : T[j].kind === "variable" ? "variable" : undefined);
        }
      }
      return j;
    };

    /** A table reference at `j`; returns the token after it and its alias. */
    const source = (j: number, role: "table" | "joinTarget"): number => {
      while (up(j) === "LATERAL" || up(j) === "ONLY") note(j++);
      if (isSign(T[j], "(")) {
        if (!queryStarts(j + 1)) return j;
        const q = newLevel(L);
        const s: Source = { columns: null, query: q, at: j };
        const end = query(j + 1, q);
        L.sources.push(s);
        return alias(end + 1, s);
      }
      if (!isName(T[j])) return j;
      const first = j;
      const parts = [T[j]];
      while (isSign(T[j + 1], ".") && isName(T[j + 2])) { j += 2; parts.push(T[j]); }
      const last = parts[parts.length - 1], sch = parts.length > 1 ? parts[parts.length - 2] : undefined;
      if (verb === "UPDATE" && role === "table" && !sch && clause === "from" && dialect === "tsql" && !findObject(schema, dialect, last, undefined)) {
        note(j, "alias"); // UPDATE p SET … FROM dbo.Products p
        return j + 1;
      }
      const s: Source = { name: last.value, ...(sch ? { schema: sch.value } : {}), columns: null, at: first };
      const call = isSign(T[j + 1], "(") && clause !== "insertTarget"; // INSERT INTO t (columns)
      const cte = sch ? undefined : findCte(L, last);
      const temp = temps.get(last.value.toLowerCase());
      if (cte) { s.query = cte.query; s.columns = cte.columns; } else if (temp) s.query = temp;
      else s.object = findObject(schema, dialect, last, sch);
      for (let k = first; k <= j; k += 2) note(k, call && !s.object ? "function" : role);
      if (!cte && !temp && !s.object && !call) st.errors.push(`no table ${parts.map((p) => p.value).join(".")}`);
      L.sources.push(s);
      j++;
      if (call) {
        s.columns = ROW_SOURCES[last.value.toLowerCase()] ?? null;
        j = args(j);
      }
      if (isSign(T[j], "@") && isName(T[j + 1])) { note(j + 1, "name"); j += 2; } // CockroachDB table@index
      return alias(j, s);
    };

    for (; i < T.length; i++) {
      const t = T[i];
      if (stack.length === 0 && (isSign(t, ";") || isSign(t, ")"))) break;
      if (isSign(t, "(")) {
        if (queryStarts(i + 1)) {
          if (expect) { i = source(i, expect) - 1; expect = null; } else i = query(i + 1, newLevel(L));
          continue;
        }
        stack.push({ clause, call: isName(T[i - 1]) ? T[i - 1].upper : "" });
        if (clause === "insertTarget") clause = "insertColumns";
        continue;
      }
      if (isSign(t, ")")) { clause = stack.pop()!.clause; expect = null; continue; }
      if (isSign(t, ",")) {
        if (clause === "select" && stack.length === selectDepth) { closeItem(i); itemFrom = i + 1; }
        else if (clause === "from" && stack.length === 0) expect = "table";
        continue;
      }
      if (t.kind === "variable") { note(i, "variable"); continue; }
      if (!isName(t)) continue;
      if (expect && (t.kind === "qident" || !UPPER_WORD.test(t.value) || t.value === "LATERAL" || isSign(T[i + 1], "."))) { const role = expect; expect = null; i = source(i, role) - 1; continue; }

      const w = t.kind !== "qident" && UPPER_WORD.test(t.value) ? up(i) : "";
      const before = up(i - 1);
      switch (w) {
        case "WITH":
          note(i);
          if (clause !== "start") break; // WITH FILL, WITH TOTALS, START WITH
          i++;
          if (up(i) === "RECURSIVE") note(i++);
          for (;;) {
            const name = T[i];
            note(i++, "name");
            let columns: string[] | null = null;
            if (isSign(T[i], "(")) {
              columns = [];
              for (i++; !isSign(T[i], ")"); i++) if (isName(T[i])) { note(i, "name"); columns.push(T[i].value); }
              i++;
            }
            note(i++); // AS
            const body = newLevel(L);
            L.ctes.set(foldToken(name, dialect), { query: body, columns });
            i = query(i + 1, body) + 1;
            if (!isSign(T[i], ",")) break;
            i++;
          }
          i--;
          break;
        case "SELECT":
          if (verb === "INSERT") { // INSERT … SELECT: the SELECT does not see the target
            i = query(i, newLevel(L), L) - 1;
            clause = "insertTail";
            break;
          }
          clause = "select"; selectDepth = stack.length; note(i); itemFrom = i + 1;
          while (["DISTINCT", "ALL", "TOP"].includes(up(i + 1))) {
            note(++i);
            if (up(i) === "TOP") i++; // its count
            else if (up(i + 1) === "ON") { note(++i); i = args(i + 1) - 1; }
            itemFrom = i + 1;
          }
          break;
        case "UNION": case "INTERSECT": case "EXCEPT": case "MINUS": {
          turn("start", i);
          while (["ALL", "DISTINCT", "BY", "NAME"].includes(up(i + 1))) note(++i);
          const next = newLevel(L.parent);
          next.ctes = L.ctes;
          next.first = L.first ?? L;
          L = next;
          break;
        }
        case "FROM":
          if (before === "DISTINCT" || CALLS_WITH_FROM.has(stack[stack.length - 1]?.call)) { note(i); break; }
          turn("from", i); expect = "table";
          break;
        case "JOIN": case "APPLY": case "STRAIGHT_JOIN":
          if (dialect === "cql") { note(i); break; } // APPLY BATCH
          if (before === "ARRAY") { turn("arrayJoin", i); break; }
          turn("from", i); expect = "joinTarget";
          break;
        case "ON":
          turn(up(i + 1) === "CONFLICT" ? "conflict" : up(i + 1) === "DUPLICATE" ? "upsert" : verb === "PIVOT" ? "pivot" : "on", i);
          if (clause === "conflict" || clause === "upsert") L = owner ?? level;
          break;
        case "USING":
          note(i);
          if (up(i + 1) === "SAMPLE") {
            for (i++; i < T.length && !isSign(T[i], ";"); i++) if (isName(T[i])) note(i, UPPER_WORD.test(T[i].value) ? undefined : "name");
            i--;
          } else if ((verb === "MERGE" || verb === "DELETE") && dialect !== "cql") { clause = "from"; expect = "table"; } // CQL: USING TTL
          break;
        case "INTO":
          if (clause === "select") { // SELECT … INTO #t
            turn("into", i);
            note(++i, "name");
            temps.set(T[i].value.toLowerCase(), L);
          } else { note(i); expect = "table"; }
          break;
        case "INSERT": case "REPLACE": case "UPSERT":
          if (clause === "start") verb = "INSERT";
          if (clause === "start" || before === "THEN") clause = "insertTarget"; // also MERGE … THEN INSERT (columns)
          note(i);
          break;
        case "MERGE": verb = "MERGE"; clause = "from"; note(i); break;
        case "UPDATE":
          if (clause === "start") { verb = "UPDATE"; clause = "from"; expect = "table"; } else if (clause === "upsert") clause = "set";
          note(i);
          break;
        case "DELETE":
          if (clause === "start") { verb = "DELETE"; clause = "delete"; }
          note(i);
          break;
        case "SET": turn("set", i); break;
        case "VALUES": if (clause !== "set") clause = "values"; note(i); break;
        case "WHERE": case "PREWHERE": case "START": case "CONNECT": turn("where", i); break;
        case "GROUP": turn(before === "WITHIN" ? "within" : "groupBy", i); break;
        case "HAVING": case "QUALIFY": turn("having", i); break;
        case "ORDER": turn("orderBy", i); break;
        case "LIMIT": case "OFFSET": case "FETCH": case "OPTION": turn("tail", i); break;
        case "FORMAT": turn("tail", i); note(++i, "name"); break;
        case "INDEX": note(i); if (isSign(T[i + 1], "(")) for (i += 2; i < T.length && !isSign(T[i], ")"); i++) if (isName(T[i])) note(i, "name"); break;
        case "RETURNING": case "OUTPUT": turn("returning", i); if (owner) L = owner; break;
        case "WINDOW": turn("window", i); note(++i, "name"); break;
        case "OVER": note(i); if (isName(T[i + 1])) note(++i, "name"); break;
        case "SETTINGS": turn("tail", i); note(++i, "name"); break;
        case "AS":
          note(i);
          if (isName(T[i + 1]) && !queryStarts(i + 1)) {
            note(++i, ["CAST", "TRY_CAST"].includes(stack[stack.length - 1]?.call) ? "type" : "name");
            if (clause === "arrayJoin") L.sources.push({ columns: [T[i].value], at: i });
          }
          break;
        case "PIVOT":
          if (clause === "start") { verb = "PIVOT"; clause = "from"; note(i); expect = "table"; break; }
          note(i);
          L.open = true;
          L.sources.push({ columns: null, at: i });
          i = alias(args(i + 1), L.sources[L.sources.length - 1]) - 1;
          break;
        case "CREATE": case "ALTER":
          note(i);
          while (up(i) !== "TABLE") note(++i);
          if (w === "ALTER") { clause = "from"; expect = "table"; break; }
          for (i++; isName(T[i]) && up(i) !== "AS"; i += isSign(T[i + 1], ".") ? 2 : 1) note(i, isSign(T[i + 1], ".") ? "table" : "name");
          note(i); // AS
          break;
        case "DECLARE":
          note(i);
          while (i + 1 < T.length && !isSign(T[i + 1], ";")) { i++; if (isName(T[i])) note(i, "type"); else if (T[i].kind === "variable") note(i, "name"); }
          break;
        case "EXEC": case "CALL": clause = "call"; note(i); break;
        case "BEGIN": case "LOOP": note(i); return i; // the block's next statement
        case "FOR":
          note(i);
          if (clause === "start" && up(i + 2) === "IN") { // a cursor loop: its record has the query's columns
            const name = T[++i];
            note(i, "name"); note(++i);
            const q = newLevel(L);
            i = query(i + 2, q);
            L.parent?.sources.push({ alias: name.value, columns: null, query: q, at: i });
          }
          break;
        default:
          note(i);
      }
    }
    if (clause === "select") closeItem(i);
    return i;
  }

  function findCte(level: Level, name: Token): { query: Level; columns: string[] | null } | undefined {
    const want = foldToken(name, dialect);
    for (let l: Level | null = level; l; l = l.parent) { const c = l.ctes.get(want); if (c) return c; }
    return undefined;
  }

  // The statements one after the other; a PL/SQL block's share the block's level (its loop records).
  const block = newLevel(null);
  for (let i = 0; i < T.length; i++) i = query(i, newLevel(block));

  for (let i = 0; i < T.length; i++) {
    const t = T[i], n = notes[i];
    if (t.kind !== "variable" && !isName(t)) continue;
    if (!n) { st.errors.push(`"${t.value}" was not read`); continue; }
    st.words.push({ at: i, start: t.start, end: t.end, kind: n.role ?? classify(i, n), clause: n.clause, level: n.level, depth: n.depth });
  }
  return st;

  /** What an unassigned word is, by what it names. */
  function classify(i: number, n: Note): WordKind {
    const t = T[i];
    const column: WordKind = n.clause === "on" ? "joinCondition" : "qualifiedColumn";
    if (isSign(T[i - 1], ".") && isName(T[i - 2])) {
      const q = T[i - 2];
      const s = findSource(n.level, q, st) ?? (PSEUDO.has(q.value.toLowerCase()) ? dmlTarget(n.level) : undefined);
      if (s && !isSign(T[i - 3], ".")) {
        const cols = columnsOf(s, st);
        if (cols && !cols.includes(foldToken(t, dialect))) st.errors.push(`no column ${q.value}.${t.value}`);
        return column;
      }
      if (t.upper === "NEXTVAL") return "keyword";
      if (dialect === "cql" && fieldsOf(schema, st, n.level, q)?.includes(foldToken(t, dialect))) return "qualifiedColumn";
      if (findObject(schema, dialect, t, q, ROUTINES)) return "function";
      // `mart.dim_customer.customer_id`: a table named whole, then its column.
      if (isSign(T[i + 1], ".") && findObject(schema, dialect, t, q)) return "alias";
      if (isSign(T[i - 3], ".") && findObject(schema, dialect, q, T[i - 4])?.columns?.some((c) => stored(c.name, dialect) === foldToken(t, dialect))) return column;
      st.errors.push(`no ${q.value}.${t.value}`);
      return "name";
    }
    if (isSign(T[i - 1], "::")) return "type";
    if (t.kind !== "qident" && (UPPER_WORD.test(t.value) || LITERAL_WORDS.has(t.value))) {
      return isSign(T[i + 1], "(") && !NOT_A_CALL.has(t.upper) ? "function" : "keyword";
    }
    if (isSign(T[i + 1], ".")) {
      if (dialect === "cql" && fieldsOf(schema, st, n.level, t)) return "column"; // ship_to.city: a field of the column's type
      if (findSource(n.level, t, st) || PSEUDO.has(t.value.toLowerCase())) return n.clause === "on" ? "joinCondition" : "alias";
      if (findObject(schema, dialect, t, undefined, ROUTINES)) return "function";
      if (isSchema(schema, dialect, t)) return isSign(T[i + 3], "(") || n.clause === "call" ? "function" : "alias";
      st.errors.push(`no alias ${t.value}`);
      return "name";
    }
    if (isSign(T[i + 1], "(") || n.clause === "call") return "function";
    // MySQL DELETE a FROM t a; CQL names the columns to empty there.
    if (n.clause === "delete" && dialect !== "cql" && T.slice(i).some((x) => x.upper === "FROM")) return "alias";
    const hits = columnSources(st, n.level, t);
    if (hits?.length === 0 && !selectNames(st, n.level).includes(foldToken(t, dialect))) st.errors.push(`no column ${t.value}`);
    return n.clause === "on" ? "joinCondition" : "column";
  }
}
