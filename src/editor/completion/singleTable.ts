// Where the cursor stands in a statement of a dialect whose queries read one table (DialectTraits.singleTableQueries). CQL
// has no alias, join, subquery or CTE, so there is no scope to resolve: the statement is read flat, once, and what can stand
// at the cursor follows from the clause alone. It is the webview's side of the sidecar's CqlStatement and CqlCompletion
// (same clauses, same places, same words), so tier 2 refines tier 1's list and never contradicts it. scan() enters here;
// the list is built from the place by complete.ts (Builder.single). Tokens only, never throws.
import type { Dialect, SnapColumn, SnapObject } from "../../ipc/contract";
import { foldIdentifier } from "../../engines";
import { endsInMarker } from "./cqlParams";
import { getStream, tokenize, type Token, type TokenStream } from "./lexer";
import type { Clause, CursorContext, TableInScope } from "./types";

/** What a column would be used for, which is what the table's key decides on (complete.ts columnGroup). */
export type ColumnUse =
  /** Any column does: a select list, an index. */
  | "any"
  /** SELECT DISTINCT: the partition key and what is kept once per partition. */
  | "distinct"
  /** The WHERE of a SELECT: the key first, since it is what finds rows. */
  | "filter"
  /** The WHERE of an UPDATE or DELETE, which takes nothing but the key. */
  | "keyFilter"
  /** `(c1, c2) > (…)`: clustering columns. */
  | "tuple"
  | "token"
  /** What a statement sets, clears, drops or puts a condition on: never the key. */
  | "value"
  | "groupBy"
  | "orderBy"
  | "insert"
  /** ALTER TABLE … RENAME: only the key's columns. */
  | "rename";

/** What a WHERE already says about a column: one end of a range, or all there is to say. */
export type Bounds = "one" | "both";

/** What can stand at the cursor. */
export interface SinglePlace {
  /** The words that can follow, in the grammar's order. */
  words: string[];
  /** They are likelier than the names beside them (`DELETE |`: FROM). */
  wordsFirst?: true;
  /** Columns of the statement's table: for what, those a list names already, and what the WHERE says of each. */
  columns?: { use: ColumnUse; written: ReadonlySet<string>; bounds: ReadonlyMap<string, Bounds> };
  /** The words that compare a column go by its type; `column` is null where more than one name is compared. */
  operators?: { column: string; view: boolean };
  /** A table's name; "read" takes a view's too. */
  tables?: "read" | "write";
  keyspaces?: true;
  /** Functions; "value" leaves out those only a select list can hold. */
  functions?: "selection" | "value";
  /** `token( … )` of the partition key. */
  token?: true;
  types?: true;
  objects?: "view" | "type" | "func" | "index";
  /** A statement starts here. */
  start?: "script" | "batch";
  /** Its first words are no statement yet (`BEGIN COUNTER |`): no other one can start here. */
  begun?: true;
  /** After `col.`: the fields of that column, where its type is a user type. */
  fields?: true;
  /** An item of a select list, or a column to set. */
  item?: "select" | "set";
  /** `INSERT INTO t |` and `INSERT INTO t (…) |`: the rest as one item. */
  rows?: true;
  /** In a statement of a batch that is still open: only another write or its end can come next. */
  inBatch?: true;
}

const set = (words: string): ReadonlySet<string> => new Set(words.split(" "));

const is = (t: Token | undefined, word: string): boolean => !!t && t.upper === word && (t.kind === "keyword" || t.kind === "ident");
const isWord = (t: Token | undefined): boolean => !!t && (t.kind === "keyword" || t.kind === "ident");
/** A token that can stand for a name: quoted, or a word that is not reserved. */
const isName = (t: Token | undefined): t is Token => !!t && (t.kind === "ident" || t.kind === "qident");
/** The lexer gives brackets, ':' and the comparisons as operators, and parentheses, ',', ';' and '.' as punctuation. */
const sign = (t: Token | undefined): string => (t && (t.kind === "punct" || t.kind === "operator") ? t.value : "");
const opens = (t: Token | undefined): boolean => { const s = sign(t); return s === "(" || s === "[" || s === "{"; };
const closes = (t: Token | undefined): boolean => { const s = sign(t); return s === ")" || s === "]" || s === "}"; };

// ---- the statement ----

type Part =
  /** The verb and what stands before the first clause word. */
  | "head" | "selection"
  /** The table's name, from the word before it on. */
  | "table" | "insertColumns" | "values" | "set" | "using" | "where" | "conditions" | "groupBy" | "orderBy" | "limit" | "filtering";

interface Span { part: Part; from: number; to: number }
interface ObjectName { keyspace?: Token; name: Token }
/** One condition between two ANDs; `op` is the place of what compares, -1 without it. */
interface Relation { from: number; to: number; op: number; token: boolean }

const OBJECT_TYPES: Readonly<Record<string, string>> = {
  KEYSPACE: "KEYSPACE", SCHEMA: "KEYSPACE", TABLE: "TABLE", COLUMNFAMILY: "TABLE", INDEX: "INDEX", VIEW: "VIEW", TYPE: "TYPE",
  FUNCTION: "FUNCTION", AGGREGATE: "AGGREGATE", ROLE: "ROLE", USER: "USER", TRIGGER: "TRIGGER",
};
const objectTypeOf = (t: Token | undefined): string | undefined => (isWord(t) && Object.hasOwn(OBJECT_TYPES, t!.upper) ? OBJECT_TYPES[t!.upper] : undefined);

/** Reserved words no bracket can hold: one there says the bracket before it is still being typed (`SELECT max(| FROM t`). */
const ENDS_BRACKETS = set("FROM WHERE ORDER LIMIT ALLOW");
const COMPARES = set("= < > <= >= !=");
/** BETWEEN is read where someone writes it, and never offered: Cassandra 4.1 and 5.0 do not have it. */
const COMPARES_BY_WORD = set("CONTAINS LIKE BETWEEN");
const BEFORE_TYPE = set("OR REPLACE CUSTOM MATERIALIZED FULL ONLY");

/** One statement read flat, once (the sidecar's CqlStatement): the text may still be being typed. */
class Statement {
  readonly verb: string;
  objectType?: string;
  object?: ObjectName;
  table?: ObjectName;
  /** The SELECT of a CREATE MATERIALIZED VIEW … AS. */
  query?: Statement;
  readonly spans: Span[] = [];

  constructor(readonly code: readonly Token[]) {
    let at = 0;
    while (at < code.length && !isWord(code[at])) at++;
    const verb = code[at]?.upper ?? "";
    this.verb = verb === "DESC" ? "DESCRIBE" : verb;
    switch (this.verb) {
      case "SELECT": case "INSERT": case "UPDATE": case "DELETE": this.readClauses(at); break;
      case "TRUNCATE":
        this.spans.push({ part: "table", from: at, to: code.length });
        this.table = this.nameAt(objectTypeOf(code[at + 1]) === "TABLE" ? at + 2 : at + 1);
        break;
      case "USE":
        this.objectType = "KEYSPACE";
        this.object = this.nameAt(at + 1);
        break;
      case "CREATE": case "ALTER": case "DROP": case "DESCRIBE": this.readDefinition(at); break;
      case "GRANT": case "REVOKE": this.readGrant(at); break;
    }
  }

  /** The clause a token at `index` belongs to; the last one for the end of the statement. */
  partAt(index: number): Part {
    for (let k = this.spans.length - 1; k >= 0; k--) if (this.spans[k].from <= index) return this.spans[k].part;
    return "head";
  }

  private readClauses(verbAt: number): void {
    const { code, verb } = this;
    let part: Part = verb === "UPDATE" ? "table" : verb === "INSERT" ? "head" : "selection";
    let from = verbAt, depth = 0, i = verbAt + 1;
    const next = (p: Part, at: number) => { this.spans.push({ part, from, to: at }); part = p; from = at; };
    if (verb === "UPDATE") { this.table = this.nameAt(i); i += this.lengthAt(i); }
    while (i < code.length) {
      const t = code[i];
      if (opens(t)) {
        // INSERT INTO t ( — the table's own name was read, so this is its column list.
        if (depth === 0 && sign(t) === "(" && verb === "INSERT" && part === "table" && this.table) next("insertColumns", i);
        depth++;
      } else if (closes(t)) depth = Math.max(0, depth - 1);
      else if (isWord(t) && (depth === 0 || ENDS_BRACKETS.has(t.upper))) {
        const p = this.startsPart(i);
        if (p) {
          depth = 0;
          next(p, i);
          if (p === "table") {
            // The name is read here, so a table called values or group starts no clause.
            this.table = this.nameAt(i + 1);
            i += 1 + this.lengthAt(i + 1);
            continue;
          }
        }
      }
      i++;
    }
    this.spans.push({ part, from, to: code.length });
  }

  /** GROUP, PER, VALUES and JSON are names too: they count only where the clause can stand and with the word that follows them. */
  private startsPart(i: number): Part | undefined {
    const { code, verb } = this, then = (word: string) => i + 1 >= code.length || is(code[i + 1], word);
    switch (code[i].upper) {
      case "FROM": return verb === "SELECT" || verb === "DELETE" ? "table" : undefined;
      case "INTO": return verb === "INSERT" ? "table" : undefined;
      case "WHERE": return "where";
      case "SET": return verb === "UPDATE" ? "set" : undefined;
      case "USING": return "using";
      case "IF": return "conditions";
      case "ORDER": return "orderBy";
      case "LIMIT": return is(code[i - 1], "PARTITION") ? undefined : "limit";
      case "ALLOW": return "filtering";
      case "GROUP": return this.table && verb === "SELECT" && then("BY") ? "groupBy" : undefined;
      case "PER": return this.table && verb === "SELECT" && then("PARTITION") ? "limit" : undefined;
      case "VALUES": case "JSON": return this.table && verb === "INSERT" ? "values" : undefined;
      default: return undefined;
    }
  }

  private readDefinition(verbAt: number): void {
    const { code } = this;
    let i = verbAt + 1;
    while (isWord(code[i]) && BEFORE_TYPE.has(code[i].upper)) i++;
    this.objectType = objectTypeOf(code[i]);
    if (!this.objectType) return;
    i++;
    if (is(code[i], "IF")) {
      i++;
      if (is(code[i], "NOT")) i++;
      if (is(code[i], "EXISTS")) i++;
    }
    this.object = this.nameAt(i);
    i += this.lengthAt(i);
    if (this.objectType === "TABLE" || this.objectType === "VIEW") this.table = this.object;
    if (this.objectType === "INDEX" || this.objectType === "TRIGGER") {
      let on = i;
      while (on < code.length && !is(code[on], "ON")) on++;
      this.table = this.nameAt(on + 1);
    }
    if (this.verb !== "CREATE" || this.objectType !== "VIEW") return;
    const select = code.findIndex((t, k) => k >= i && is(t, "SELECT"));
    if (select >= 0) this.query = new Statement(code.slice(select));
  }

  private readGrant(verbAt: number): void {
    const { code } = this;
    let on = verbAt + 1;
    while (on < code.length && !is(code[on], "ON")) on++;
    if (++on >= code.length || is(code[on], "ALL")) return;
    this.objectType = objectTypeOf(code[on]);
    this.object = this.nameAt(this.objectType ? on + 1 : on);
    this.objectType ??= "TABLE";
    if (this.objectType === "TABLE") this.table = this.object;
  }

  /** The name at `i`, with its keyspace when one stands before a '.'. */
  private nameAt(i: number): ObjectName | undefined {
    const { code } = this;
    if (!isName(code[i])) return undefined;
    return this.lengthAt(i) === 3 ? { keyspace: code[i], name: code[i + 2] } : { name: code[i] };
  }

  /** How many tokens that name has. */
  private lengthAt(i: number): number {
    const { code } = this;
    return !isName(code[i]) ? 0 : sign(code[i + 1]) === "." && isName(code[i + 2]) ? 3 : 1;
  }

  /** The columns an INSERT's list, a GROUP BY or an ORDER BY names. */
  listed(part: "insertColumns" | "groupBy" | "orderBy"): Token[] {
    const { code } = this, out: Token[] = [];
    for (const s of this.spans) {
      if (s.part !== part) continue;
      let depth = 0;
      for (let i = s.from + 1; i < s.to; i++) {
        const t = code[i];
        if (part === "insertColumns") {
          if (sign(t) === ")") break;
          if (isName(t)) out.push(t);
        } else if (opens(t)) depth++;
        else if (closes(t)) depth = Math.max(0, depth - 1);
        else if (depth === 0 && isName(t) && (is(code[i - 1], "BY") || sign(code[i - 1]) === ",") && sign(code[i + 1]) !== "(") out.push(t);
      }
    }
    return out;
  }
}

/** The conditions from `from` (after WHERE) to `to`, cut at every AND: parentheses only group one condition or a tuple. */
function relations(code: readonly Token[], from: number, to: number): Relation[] {
  const out: Relation[] = [];
  let start = from;
  for (let i = from; i <= to; i++) {
    if (i < to && !is(code[i], "AND")) continue;
    let op = -1, token = false;
    for (let k = start; k < i; k++) {
      if (op < 0 && compares(code, k, start)) op = k;
      token ||= is(code[k], "TOKEN");
    }
    out.push({ from: start, to: i, op, token });
    start = i + 1;
  }
  return out;
}

/** CONTAINS, LIKE and BETWEEN are plain names too, so they count only after a column: `contains = 1` compares with '='. */
function compares(code: readonly Token[], i: number, start: number): boolean {
  const t = code[i];
  if (t.kind === "operator") return COMPARES.has(t.value);
  if (is(t, "IN") || is(t, "IS") || is(t, "NOT")) return true;
  const before = code[i - 1];
  return i > start && isWord(t) && COMPARES_BY_WORD.has(t.upper) && (isName(before) || sign(before) === "]" || sign(before) === ")");
}

// ---- which statement the cursor is in (the sidecar's CqlScript and Cursor) ----

/** The words that start a statement inside a batch, whether or not a ';' stands before them: all are reserved. */
const BATCH_VERBS = set("INSERT UPDATE DELETE SELECT DROP TRUNCATE ALTER CREATE GRANT REVOKE USE");
/** Those that begin the next statement at the start of a line although the ';' is missing. */
const LINE_STARTS = set("SELECT INSERT UPDATE DELETE TRUNCATE CREATE USE GRANT REVOKE DESCRIBE BEGIN APPLY");
/** How much text after the cursor is read for the rest of its statement. */
const MAX_TAIL = 20_000;

function startsLine(text: string, t: Token, previousEnd: number, previous: Token | undefined): boolean {
  return isWord(t) && LINE_STARTS.has(t.upper) && !is(previous, "AS") && !is(previous, "GRANT") && !is(previous, "REVOKE") && sign(previous) !== ","
    && text.slice(previousEnd, t.start).includes("\n");
}

interface Located {
  /** The first token of the cursor's statement; one past `k` where the next one starts. */
  from: number;
  batch: boolean;
  /** Right after the BATCH of a BEGIN BATCH, where the batch's own USING TIMESTAMP goes. */
  opened: boolean;
}

/**
 * The statement that holds the token at `k`, the last one before the cursor. Runs on each keystroke, so nothing here reads
 * the script's tokens: whether a batch is open is told by the BATCH words among the lexer's `marks` (the few words it keeps
 * apart, such as each CREATE), and the rest looks back to one start.
 */
function locate(text: string, { code: T, marks }: TokenStream, k: number): Located {
  let applied = -1;
  for (let m = k < 0 ? -1 : lastBefore(marks, T[k].end); m >= 0 && applied < 0; m--) {
    if (marks[m].kind !== "keyword" || marks[m].upper !== "BATCH") continue;
    const i = lastBefore(T, marks[m].start + 1);
    if (is(T[i - 1], "APPLY")) applied = i;
    else if (is(T[i - 1], "BEGIN") || (is(T[i - 2], "BEGIN") && isWord(T[i - 1]))) return { from: inBatch(T, i, k), batch: true, opened: i === k };
  }
  let from = k + 1;
  while (from > applied + 1 && sign(T[from - 1]) !== ";") {
    from--;
    if (from > 0 && startsLine(text, T[from], T[from - 1].end, T[from - 1])) break;
  }
  return { from, batch: false, opened: false };
}

/** Inside a batch only what follows its last ';' or statement word; the batch's own words, half written, stand for themselves. */
function inBatch(T: readonly Token[], batch: number, k: number): number {
  if (is(T[k], "APPLY") || (is(T[k], "USING") && k - 1 === batch)) return k;
  if (is(T[k], "TIMESTAMP") && is(T[k - 1], "USING") && k - 2 === batch) return k - 1;
  for (let i = k; i > batch; i--) {
    if (sign(T[i]) === ";") return i + 1;
    if (isWord(T[i]) && BATCH_VERBS.has(T[i].upper)) return i;
  }
  return k + 1;
}

/** The rest of the statement: the tokens from `at` on, `end` being where the cursor's word ends. */
function rest(text: string, T: readonly Token[], at: number, end: number): Token[] {
  const out: Token[] = [];
  let previous: Token | undefined;
  for (let i = at; i < T.length && T[i].start < end + MAX_TAIL; i++) {
    const t = T[i];
    if (sign(t) === ";" || is(t, "APPLY") || startsLine(text, t, previous?.end ?? end, previous)) break;
    out.push((previous = t));
  }
  return out;
}

// ---- the place ----

const NOTHING: ReadonlySet<string> = new Set();
const NO_BOUNDS: ReadonlyMap<string, Bounds> = new Map();
const AFTER_TABLE = ["GROUP BY", "ORDER BY", "PER PARTITION LIMIT", "LIMIT", "ALLOW FILTERING"];
/** Operators and signs after which a value or a name comes. */
const EXPECT = set("= < > <= >= != += -= + - * / % ( , [ { :");

/** Method by method the sidecar's CqlCompletion.Answer; what it adds as items is noted here as the place. */
class Places {
  readonly place: SinglePlace = { words: [] };
  private readonly head: Statement;

  constructor(
    private readonly b: readonly Token[], private readonly whole: Statement, private readonly qualified: boolean,
    private readonly fold: (t: Token) => string, private readonly view: boolean,
  ) {
    this.head = new Statement(b);
  }

  private words(...words: string[]): void {
    if (!this.qualified) this.place.words.push(...words);
  }

  private columns(use: ColumnUse, listed?: "insertColumns" | "groupBy" | "orderBy"): void {
    if (this.qualified) {
      if (use === "any" || use === "value") this.place.fields = true; // addr.city: read, set, cleared or compared in an IF
      return;
    }
    let written = listed ? new Set(this.whole.listed(listed).map(this.fold)) : NOTHING;
    // token( … ) takes the partition key, in its order, wherever it stands. Neither it nor a tuple has a column twice.
    const open = this.openBracket();
    if (open > 0 && is(this.b[open - 1], "TOKEN")) use = "token";
    if (use === "token" || use === "tuple") written = new Set(this.b.slice(open + 1).filter(isName).map(this.fold));
    this.place.columns = { use, written, bounds: use === "filter" || use === "keyFilter" ? this.restricted() : NO_BOUNDS };
  }

  private restricted(): Map<string, Bounds> {
    const named = new Map<string, Bounds>(), { code, spans } = this.whole;
    for (const s of spans) {
      if (s.part !== "where") continue;
      for (const r of relations(code, s.from + 1, s.to)) {
        if (r.op < 0) continue;
        const range = !r.token && ["<", ">", "<=", ">="].includes(sign(code[r.op]));
        for (let i = r.from; i < r.op && sign(code[i]) !== "["; i++) {
          if (isName(code[i])) { const n = this.fold(code[i]); named.set(n, range && !named.has(n) ? "one" : "both"); }
        }
      }
    }
    return named;
  }

  private tables(kinds: "read" | "write"): void {
    this.place.tables = kinds;
    this.keyspaces();
  }

  private keyspaces(): void {
    if (!this.qualified) this.place.keyspaces = true;
  }

  private values(): void {
    this.place.functions = "value";
    this.words("NULL", "TRUE", "FALSE");
  }

  private get prev(): Token | undefined { return this.b[this.b.length - 1]; }
  private after(word: string): boolean { return is(this.prev, word); }
  private afterSign(s: string): boolean { return sign(this.prev) === s; }
  private get expects(): boolean { return EXPECT.has(sign(this.prev)); }

  /** The last bracket before the cursor that is still open, from `from` on; -1 without one. */
  private openBracket(from = 0): number {
    for (let i = this.b.length - 1, depth = 0; i >= from; i--) {
      if (closes(this.b[i])) depth++;
      else if (opens(this.b[i]) && depth-- === 0) return i;
    }
    return -1;
  }

  /** `batch`: inside a BEGIN BATCH that has no APPLY BATCH yet; `opened`: right after that BATCH. */
  fill(batch: boolean, opened: boolean): Clause {
    const { head, b } = this, first = b.length === 1;
    if (b.length === 0) {
      if (this.qualified) return "unknown"; // `shop.|`: no statement starts with a name
      this.place.start = batch ? "batch" : "script";
      if (batch) this.words("INSERT INTO", "UPDATE", "DELETE", ...(opened ? ["USING TIMESTAMP"] : []), "APPLY BATCH");
      return "unknown";
    }
    if (batch) this.place.inBatch = true;
    const part = head.partAt(b.length);
    switch (head.verb) {
      case "SELECT": return this.select(part);
      case "INSERT": return this.insert(part);
      case "UPDATE": return this.update(part);
      case "DELETE": return this.delete(part);
      case "TRUNCATE":
        if (first) this.words("TABLE");
        if (first || (b.length === 2 && objectTypeOf(this.prev) === "TABLE")) this.tables("write");
        return "delete";
      case "USE":
        if (first) this.keyspaces();
        return "use";
      case "BEGIN":
        this.place.begun = true;
        if (first) this.words("BATCH", "UNLOGGED BATCH", "COUNTER BATCH");
        else if (this.after("UNLOGGED") || this.after("COUNTER")) this.words("BATCH");
        return "unknown";
      case "APPLY":
        if (this.after("APPLY")) this.words("BATCH");
        return "unknown";
      case "USING":
        if (this.after("USING")) this.words("TIMESTAMP");
        return "unknown";
      case "CREATE": return this.create();
      case "ALTER": return this.alter();
      case "DROP": return this.drop();
      case "DESCRIBE": return this.describe();
      case "GRANT": case "REVOKE": return this.grant();
      case "LIST":
        if (first) this.words("ROLES", "USERS", "ALL PERMISSIONS");
        return "unknown";
      default: return "unknown";
    }
  }

  private select(part: Part): Clause {
    const { b, head } = this;
    switch (part) {
      case "selection": {
        const open = this.openBracket();
        if (this.after("AS")) {
          // CAST(x AS int); any other AS gives a name of the user's own.
          if (open <= 0 || !is(b[open - 1], "CAST")) return "select";
          this.place.types = true;
          return "declare";
        }
        if (this.after("SELECT") || this.after("DISTINCT") || (this.after("JSON") && b.length === 2) || (this.expects && !this.allColumns())) {
          // SELECT [JSON] DISTINCT …, not a column of that name (SELECT distinct, id).
          const word = is(b[1], "JSON") ? 2 : 1;
          this.columns(is(b[word], "DISTINCT") && sign(b[word + 1]) !== "," ? "distinct" : "any");
          this.place.functions = "selection";
          if (open < 0) this.place.item = "select";
          if (this.after("SELECT")) this.words("DISTINCT", "JSON");
          else if (this.after("JSON")) this.words("DISTINCT");
        } else if (open < 0) this.words("FROM", "AS");
        else if (is(b[open - 1], "CAST")) this.words("AS");
        return "select";
      }
      case "table":
        if (this.after("FROM")) this.tables("read");
        else this.words("WHERE", ...AFTER_TABLE);
        return "from";
      case "where":
        this.where(false, ["AND", ...AFTER_TABLE]);
        return "where";
      case "groupBy":
        if (this.after("GROUP")) this.words("BY");
        else if (this.after("BY") || this.afterSign(",")) { this.columns("groupBy", "groupBy"); this.place.functions = "value"; }
        else if (this.openBracket() < 0) this.words(...AFTER_TABLE.slice(1));
        return "groupBy";
      case "orderBy":
        if (this.after("ORDER")) this.words("BY");
        else if (this.after("BY") || this.afterSign(",")) this.columns("orderBy", "orderBy");
        else if (this.after("ASC") || this.after("DESC")) this.words(...AFTER_TABLE.slice(2));
        else if (this.openBracket() < 0) this.words("ASC", "DESC", ...AFTER_TABLE.slice(2));
        return "orderBy";
      case "limit":
        if (this.after("PER")) this.words("PARTITION LIMIT");
        else if (this.after("PARTITION")) this.words("LIMIT");
        else if (!this.after("LIMIT")) this.words(...(is(b[head.spans[head.spans.length - 1].from], "PER") ? ["LIMIT", "ALLOW FILTERING"] : ["ALLOW FILTERING"]));
        return "unknown";
      default:
        if (this.after("ALLOW")) this.words("FILTERING");
        return "unknown";
    }
  }

  /** The '*' before the cursor is the one of `SELECT *` or `count(*`, not a multiplication. */
  private allColumns(): boolean {
    const before = this.b[this.b.length - 2];
    return this.afterSign("*") && (!before || is(before, "SELECT") || is(before, "DISTINCT") || sign(before) === "(" || sign(before) === ",");
  }

  private insert(part: Part): Clause {
    switch (part) {
      case "head":
        if (this.after("INSERT")) this.words("INTO");
        return "unknown";
      case "table":
        if (this.after("INTO")) this.tables("write");
        else { this.words("JSON"); this.place.rows = true; }
        return "insertInto";
      case "insertColumns":
        if (this.afterSign("(") || this.afterSign(",")) this.columns("insert", "insertColumns");
        else if (this.afterSign(")")) { this.words("VALUES"); this.place.rows = true; return "values"; }
        return "insertColumns";
      case "values":
        if (this.openBracket() >= 0) { if (this.expects) this.values(); }
        else if (!this.after("VALUES") && !this.after("JSON")) this.words("IF NOT EXISTS", "USING TTL", "USING TIMESTAMP");
        return "values";
      case "conditions":
        if (this.after("IF")) this.words("NOT EXISTS");
        else if (this.after("NOT")) this.words("EXISTS");
        else if (this.after("EXISTS")) this.words("USING TTL", "USING TIMESTAMP");
        return "unknown";
      case "using": this.using(); return "unknown";
      default: return "unknown";
    }
  }

  private update(part: Part): Clause {
    const { head } = this;
    switch (part) {
      case "table":
        if (this.after("UPDATE")) this.tables("write");
        else this.words("SET", "USING TTL", "USING TIMESTAMP");
        return "update";
      case "using": this.using("SET"); return "unknown";
      case "set": {
        const bracket = this.openBracket(head.spans[head.spans.length - 1].from);
        if (this.after("SET") || (this.afterSign(",") && bracket < 0)) { this.columns("value"); this.place.item = "set"; }
        else if (this.expects) {
          // c = c + 1, l = l + ['x']: a counter and a collection change by their own value.
          if (bracket < 0) this.columns("value");
          this.values();
        } else if (bracket < 0) this.words("WHERE");
        return "set";
      }
      case "where": this.where(false, ["AND", "IF", "IF EXISTS"]); return "where";
      case "conditions": this.conditions(); return "where";
      default: return "unknown";
    }
  }

  private delete(part: Part): Clause {
    switch (part) {
      case "selection":
        if (this.after("DELETE")) { this.words("FROM"); this.place.wordsFirst = true; this.columns("value"); }
        else if (this.afterSign(",")) this.columns("value");
        else if (this.afterSign("[")) this.values();
        else if (this.openBracket() < 0) this.words("FROM");
        return "unknown";
      case "table":
        if (this.after("FROM")) this.tables("write");
        else this.words("WHERE", "USING TIMESTAMP");
        return "delete";
      case "using": // a DELETE takes no TTL
        if (this.after("USING")) this.words("TIMESTAMP");
        else if (!this.after("TIMESTAMP")) this.words("WHERE");
        return "unknown";
      case "where": this.where(false, ["AND", "IF", "IF EXISTS"]); return "where";
      case "conditions": this.conditions(); return "where";
      default: return "unknown";
    }
  }

  private using(...after: string[]): void {
    if (this.after("USING") || this.after("AND")) this.words("TTL", "TIMESTAMP");
    else if (!this.after("TTL") && !this.after("TIMESTAMP")) this.words("AND", ...after);
  }

  private conditions(): void {
    if (this.after("IF")) this.words("EXISTS");
    if (!this.after("EXISTS")) this.where(true, ["AND"]);
  }

  /** One condition of a WHERE or an IF: a column, then what compares it, then a value, then what may follow. */
  private where(condition: boolean, after: string[]): void {
    const { b, head } = this, n = b.length;
    let from = n;
    while (from > 0 && !is(b[from - 1], "AND") && !is(b[from - 1], "WHERE") && !is(b[from - 1], "IF")) from--;
    const { op } = relations(b, from, n).at(-1)!;
    const bracket = this.openBracket(from);
    if (op < 0) {
      if (n === from || this.afterSign("(") || this.afterSign(",")) {
        this.columns(condition ? "value" : this.afterSign(",") ? "tuple" : head.verb === "SELECT" ? "filter" : "keyFilter");
        // Only a SELECT may ask by token.
        if (head.verb === "SELECT" && n === from && !this.qualified) this.place.token = true;
      } else if (this.afterSign("[")) this.values();
      else if (bracket < 0) this.operators(from);
    } else if (this.after("IS")) this.words("NOT NULL");
    else if (this.after("NOT")) this.words(is(b[op], "IS") ? "NULL" : "IN");
    else if (op === n - 1 || this.expects || (this.after("KEY") && op === n - 2)) this.values();
    else if (bracket < 0) this.words(...after);
  }

  /** The words that can compare what stands from `from` on; a single column's go by its type (complete.ts). */
  private operators(from: number): void {
    const { b, head } = this;
    if (head.verb !== "SELECT") this.words("IN");
    // m['k'] and token(…) are compared with an operator only; a tuple can be one of several.
    else if (this.afterSign("]") || is(b[from], "TOKEN")) return;
    else if (b.length - from !== 1 || !isName(b[from])) this.words("IN");
    else if (!this.qualified) this.place.operators = { column: this.fold(b[from]), view: this.view };
  }

  // ---- CREATE, ALTER, DROP, DESCRIBE, GRANT ----

  private create(): Clause {
    const { b, head } = this, type = head.objectType;
    // CREATE MATERIALIZED VIEW v AS SELECT …: the rest is that SELECT.
    const select = b.findIndex((t) => is(t, "SELECT"));
    if (type === "VIEW" && select >= 0) {
      const inner = new Places(b.slice(select), this.whole.query ?? this.whole, this.qualified, this.fold, true);
      const clause = inner.fill(false, false);
      Object.assign(this.place, inner.place);
      return clause;
    }
    if (this.after("CREATE")) this.words("TABLE", "KEYSPACE", "INDEX", "CUSTOM INDEX", "MATERIALIZED VIEW", "TYPE", "FUNCTION", "AGGREGATE", "OR REPLACE FUNCTION", "OR REPLACE AGGREGATE", "ROLE", "USER", "TRIGGER");
    else if (this.after("OR")) this.words("REPLACE FUNCTION", "REPLACE AGGREGATE");
    else if (this.after("REPLACE")) this.words("FUNCTION", "AGGREGATE");
    else if (this.after("CUSTOM")) this.words("INDEX");
    else if (this.after("MATERIALIZED")) this.words("VIEW");
    else if (type && !head.object && objectTypeOf(this.prev)) this.words("IF NOT EXISTS");
    else if (type === "INDEX" || type === "TRIGGER") {
      if (this.after("ON")) { this.tables("write"); return "from"; }
      if (type === "INDEX" && head.table && (this.afterSign("(") || this.afterSign(","))) { this.columns("any"); return "insertColumns"; }
      if (!head.table && head.object) this.words("ON");
      else if (type === "INDEX" && head.table && this.afterSign(")")) this.words("USING");
    } else if (type === "VIEW" && this.after("AS")) this.words("SELECT");
    else if (type === "VIEW" && head.object) this.words("AS SELECT");
    else if (this.typePlace()) { this.place.types = true; return "declare"; }
    else if (type === "TABLE" && this.openBracket() >= 0 && !this.expects) this.words("PRIMARY KEY", "STATIC");
    else if (type === "TABLE" && this.afterSign(")") && this.openBracket() < 0) this.words("WITH", "WITH CLUSTERING ORDER BY");
    else if (type === "KEYSPACE" && head.object && this.endsName()) this.words("WITH REPLICATION =");
    return "unknown";
  }

  /** The last token is the end of the name the statement defines. */
  private endsName(): boolean {
    return this.prev === this.head.object?.name;
  }

  /**
   * A type comes next: inside `list<` … `>`, after RETURNS or STYPE, after the name of a column, field or argument in the
   * definition's own list, and after the name in ADD name.
   */
  private typePlace(): boolean {
    const { b, head } = this;
    if (this.after("RETURNS") || this.after("STYPE")) return true;
    for (let i = b.length - 1, angle = 0; i >= 0; i--) {
      const s = sign(b[i]);
      if (s === "(" || s === ")" || s === "{" || s === "}" || s === "=") break;
      if (s === ">") angle++;
      else if (s === "<" && angle-- === 0) return this.afterSign("<") || this.afterSign(",");
    }
    if (b.length < 2 || !isName(this.prev)) return false;
    const before = b[b.length - 2];
    if (head.verb === "ALTER") return is(before, "ADD") || (sign(before) === "," && this.action() === "ADD");
    const open = this.openBracket();
    return open > 0 && b.reduce((n, t) => n + (opens(t) ? 1 : closes(t) ? -1 : 0), 0) === 1 && (sign(before) === "," || b.length - 2 === open)
      && (head.objectType === "TABLE" || head.objectType === "TYPE" || head.objectType === "FUNCTION");
  }

  /** ADD, DROP, RENAME …: the word after the name in an ALTER. */
  private action(): string | undefined {
    return this.b[this.b.indexOf(this.head.object!.name) + 1]?.upper;
  }

  private alter(): Clause {
    const { b, head } = this, type = head.objectType;
    if (b.length === 1) this.words("TABLE", "KEYSPACE", "TYPE", "MATERIALIZED VIEW", "ROLE", "USER");
    else if (this.after("MATERIALIZED")) this.words("VIEW");
    else if (!head.object) return this.named();
    else if (this.endsName()) this.words(...(type === "TABLE" ? ["ADD", "DROP", "RENAME", "WITH"] : type === "TYPE" ? ["ADD", "RENAME"] : ["WITH"]));
    else if (this.typePlace()) { this.place.types = true; return "declare"; }
    else if (type === "TABLE" && (this.after("DROP") || (this.afterSign(",") && this.action() === "DROP"))) { this.columns("value"); return "insertColumns"; }
    else if (type === "TABLE" && this.after("RENAME")) { this.columns("rename"); return "insertColumns"; }
    else if (is(b[b.length - 2], "RENAME")) this.words("TO");
    return "unknown";
  }

  private drop(): Clause {
    if (this.b.length === 1) this.words("TABLE", "KEYSPACE", "INDEX", "MATERIALIZED VIEW", "TYPE", "FUNCTION", "AGGREGATE", "ROLE", "USER", "TRIGGER");
    else if (this.after("MATERIALIZED")) this.words("VIEW");
    else if (!this.head.object) return this.named();
    else if (this.head.objectType === "TRIGGER" && this.after("ON")) { this.tables("write"); return "from"; }
    return "unknown";
  }

  private describe(): Clause {
    if (this.b.length === 1) {
      this.tables("read");
      this.words("TABLE", "TABLES", "KEYSPACE", "KEYSPACES", "TYPE", "TYPES", "MATERIALIZED VIEW", "INDEX", "FUNCTION", "FUNCTIONS", "AGGREGATE", "AGGREGATES", "SCHEMA", "FULL SCHEMA", "CLUSTER");
      return "from";
    }
    if (this.after("MATERIALIZED")) this.words("VIEW");
    else if (!this.head.object) return this.named();
    return "unknown";
  }

  /** After an object type (and IF EXISTS): the names of that type. */
  private named(): Clause {
    const type = objectTypeOf(this.prev);
    if (!type && !this.after("EXISTS")) return "unknown";
    if (type && this.head.verb !== "DESCRIBE") this.words("IF EXISTS");
    switch (this.head.objectType) {
      case "KEYSPACE": this.keyspaces(); return "use";
      case "TABLE": this.tables("write"); return "from";
      case "VIEW": this.place.objects = "view"; break;
      case "TYPE": this.place.objects = "type"; break;
      case "FUNCTION": case "AGGREGATE": this.place.objects = "func"; break;
      case "INDEX": this.place.objects = "index"; break;
      default: return "unknown"; // roles and users are not in the snapshot
    }
    this.keyspaces();
    return "from";
  }

  private grant(): Clause {
    const { b, head } = this, type = objectTypeOf(this.prev);
    if (b.length === 1) this.words("SELECT", "MODIFY", "ALL PERMISSIONS", "CREATE", "ALTER", "DROP", "AUTHORIZE", "DESCRIBE", "EXECUTE");
    else if (this.after("ON")) {
      this.tables("write");
      this.words("TABLE", "KEYSPACE", "ALL KEYSPACES", "ROLE", "ALL ROLES", "FUNCTION", "ALL FUNCTIONS");
      return "from";
    } else if (!head.object && type) {
      if (type === "KEYSPACE") { this.keyspaces(); return "use"; }
      if (type === "TABLE") { this.tables("write"); return "from"; }
      if (type === "FUNCTION") { this.place.objects = "func"; return "from"; }
    } else if (!b.some((t) => is(t, "ON"))) this.words("ON");
    else if (!b.some((t, i) => i > 0 && (is(t, "TO") || is(t, "FROM")))) this.words(head.verb === "GRANT" ? "TO" : "FROM");
    return "unknown";
  }
}

// ---- the table's key (the sidecar's CqlKey and Answer.Place) ----

const INDEXED = new WeakMap<object, ReadonlySet<string>>();

/** The columns an index beside the key covers, also where only the keys or values of one are indexed (`values(tags)`). */
export function indexedColumns(o: SnapObject, dialect: Dialect): ReadonlySet<string> {
  if (!o.indexes?.length) return NOTHING;
  let out = INDEXED.get(o.indexes);
  if (!out) {
    const own = new Set((o.columns ?? []).map((c) => c.name));
    out = new Set(o.indexes.filter((i) => !i.isPrimary).flatMap((i) => i.columns).flatMap((target) => {
      if (own.has(target)) return [target];
      const T = tokenize(target, dialect);
      return T.length === 4 && isWord(T[0]) && sign(T[1]) === "(" && (isWord(T[2]) || T[2].kind === "qident") ? [foldIdentifier(T[2].value, T[2].kind === "qident", dialect)] : [];
    }));
    INDEXED.set(o.indexes, out);
  }
  return out;
}

/** What a type is at its core: `frozen<list<int>>` is a list; a user type's name as the server reads it. */
export function coreType(type: string, dialect: Dialect): { name: string; quoted: boolean } {
  const t = tokenize(type, dialect).find((x) => x.kind === "qident" || (isWord(x) && x.upper !== "FROZEN"));
  return t ? { name: foldIdentifier(t.value, t.kind === "qident", dialect), quoted: t.kind === "qident" } : { name: "", quoted: false };
}

/** The groups of the list its columns go in, the likeliest first: a key column has one of its own, by its place in the key. */
const KEY_GROUPS = { first: 1, second: 20, third: 39 } as const;
const PLAIN = 60, UNINDEXED = 61, DONE = 62;

/**
 * Which group of the list a column belongs to for a use, or null when it cannot stand there. Only for a table whose key is
 * known: a snapshot from before key roles were kept has none.
 */
export function columnGroup(use: ColumnUse, c: SnapColumn, indexed: ReadonlySet<string>, bound: Bounds | undefined, dialect: Dialect): number | null {
  const role = c.keyRole, partition = role === "partition", clustering = role === "clustering";
  const at = (group: number) => group + Math.min(18, Math.max(0, (c.keyPosition ?? c.ordinal) - 1));
  const key = (second: number) => (partition ? at(KEY_GROUPS.first) : clustering ? at(second) : null);
  switch (use) {
    case "distinct": return partition ? at(KEY_GROUPS.first) : role === "static" ? PLAIN : null;
    case "filter": case "keyFilter":
      if (use === "keyFilter" && !partition && !clustering) return null;
      // x > 1 AND …: the other end of the range is what is written most.
      if (bound) return bound === "one" && clustering ? at(KEY_GROUPS.second) : DONE;
      return key(KEY_GROUPS.third) ?? (indexed.has(c.name) ? PLAIN : UNINDEXED);
    case "tuple": return clustering ? at(KEY_GROUPS.first) : null;
    case "token": return partition ? at(KEY_GROUPS.first) : null;
    case "value": return partition || clustering ? null : PLAIN;
    case "groupBy": case "rename": return key(KEY_GROUPS.second);
    // … ORDER BY embedding ANN OF [ … ] (5.0): a vector with an index.
    case "orderBy": return clustering ? at(KEY_GROUPS.first) : indexed.has(c.name) && coreType(c.type, dialect).name === "vector" ? PLAIN : null;
    case "insert": return key(KEY_GROUPS.second) ?? PLAIN;
    case "any": return PLAIN;
  }
}

/** The words that can compare a column of `type` (null: not known), beside the operators. */
export function comparingWords(type: string | null, view: boolean, dialect: Dialect): string[] {
  const core = type === null ? null : coreType(type, dialect);
  const words = !core ? ["IN", "CONTAINS", "CONTAINS KEY", "LIKE"]
    : core.quoted ? ["IN"]
    : core.name === "map" ? ["CONTAINS", "CONTAINS KEY"]
    : core.name === "list" || core.name === "set" ? ["CONTAINS"]
    : core.name === "text" || core.name === "varchar" || core.name === "ascii" ? ["IN", "LIKE"] : ["IN"];
  return view ? ["IS NOT NULL", ...words] : words;
}

// ---- the context ----

/** What scan() answers for such a dialect. */
export function scanSingleTable(text: string, offset: number, dialect: Dialect): CursorContext {
  const stream = getStream(text, dialect), { code: T, comments } = stream;
  let k = lastBefore(T, offset);
  const cur: Token | undefined = T[k], comment: Token | undefined = comments[lastBefore(comments, offset)];
  const ctx: CursorContext = { clause: "unknown", statementStart: offset, statementEnd: offset, tablesInScope: [], ctes: [], variables: [], prefix: "", prefixStart: offset, inStringOrComment: false };
  // A finished $$ … $$ or '…' ends at the cursor; a line comment and what is not closed still hold it.
  const inside = (t: Token | undefined) => !!t && (offset < t.end || (offset === t.end && !!(t.open || t.line)));
  if ((cur?.kind === "string" && inside(cur)) || inside(comment)) ctx.inStringOrComment = true;

  // The word being typed.
  let word: Token | undefined;
  const code: Token[] = [];
  if (cur && !ctx.inStringOrComment && offset <= cur.end) {
    if (cur.kind === "qident" ? cur.open || offset < cur.end : isWord(cur)) {
      word = cur;
      ctx.prefixStart = cur.kind === "qident" ? cur.start + 1 : cur.start;
    } else if (cur.kind === "param" && cur.value.startsWith(":")) {
      word = cur;
      // In a batch it can stand where no statement has begun: BEGIN BATCH USING TIMESTAMP :ts|.
      const from = Math.min(locate(text, stream, k).from, k);
      // The name of a marker is the user's own; `{'k':no|` is a value after the map's ':'.
      if (endsInMarker(T.slice(from, k + 1))) ctx.slot = "name";
      ctx.prefixStart = ctx.slot ? cur.start : cur.start + 1;
      if (!ctx.slot) code.push({ kind: "operator", start: cur.start, end: cur.start + 1, upper: "", value: ":" });
    }
    if (word) { ctx.prefix = text.slice(ctx.prefixStart, offset); k--; }
  }

  const at = locate(text, stream, k);
  const b = T.slice(at.from, k + 1).concat(code);
  const tail = rest(text, T, k + (word ? 2 : 1), word?.end ?? offset);
  const fold = (t: Token) => foldIdentifier(t.value, t.kind === "qident", dialect);
  if (b.length) ctx.statementStart = b[0].start;
  else ctx.statementStart = ctx.prefixStart;
  ctx.statementEnd = Math.max(offset, word?.end ?? 0, tail[tail.length - 1]?.end ?? 0);

  // `ks.|`, `col.|`: the name before the '.', which is no part of what the place is read from.
  let q = b.length;
  while (q > 1 && sign(b[q - 1]) === "." && isName(b[q - 2])) q -= 2;
  if (q < b.length) ctx.qualifier = b.slice(q).filter(isName).map(fold).join(".");
  b.length = q;

  const whole = new Statement([...b, ...tail]);
  const table = whole.table ?? whole.query?.table;
  // CREATE TABLE t defines its name; everything else reads or writes the table it names.
  const named = whole.verb === "CREATE" && whole.objectType !== "INDEX" && whole.objectType !== "TRIGGER" ? whole.query?.table : table;
  if (named) {
    const scope: TableInScope = { name: named.name.value, isCte: false, isDerived: false, offset: (named.keyspace ?? named.name).start };
    if (named.name.kind === "qident") scope.quoted = true;
    if (named.keyspace) { scope.schema = named.keyspace.value; if (named.keyspace.kind === "qident") scope.schemaQuoted = true; }
    ctx.tablesInScope = [scope];
    if (whole.verb === "INSERT") {
      const { name, quoted, schema, schemaQuoted } = scope;
      ctx.insertTarget = { name, ...(quoted ? { quoted } : {}), ...(schema !== undefined ? { schema } : {}), ...(schemaQuoted ? { schemaQuoted } : {}) };
      if (whole.spans.some((s) => s.part === "insertColumns")) ctx.insertColumnList = whole.listed("insertColumns").map(fold);
    }
  }
  if (ctx.inStringOrComment || ctx.slot) return ctx;

  const places = new Places(b, whole, ctx.qualifier !== undefined, fold, false);
  ctx.clause = places.fill(at.batch, at.opened);
  ctx.single = places.place;
  if (places.place.item === "set") ctx.setTarget = ctx.atSetTarget = true;
  return ctx;
}

/** The last token that starts before `pos`, or -1. */
function lastBefore(arr: readonly Token[], pos: number): number {
  let lo = 0, hi = arr.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (arr[mid].start < pos) lo = mid + 1; else hi = mid;
  }
  return lo - 1;
}
