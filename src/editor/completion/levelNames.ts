// The names a query writes without a table, which a table added to it may have too (column-first completion, completion
// Phase 2 slice 4). An allow-list on the lexer's tokens (CLAUDE.md §2): the query is read by the few forms below, from its
// SELECT to its end, and where one token of it is anything else it is not understood. Its names are told apart only in a
// query that is (columnFirst.ts); in any other the table is added only where none of its words is a column of that table.
import type { Dialect } from "../../ipc/contract";
import { nameKey } from "../../engines";
import { isReferenceWord, leadsOn, type Place } from "./addPlace";
import { isWord } from "./expressionStart";
import { W, isPunct } from "./scanner";
import type { Token } from "./lexer";

export interface BareName {
  /** Where it starts. */
  at: number;
  key: string;
  /** The whole of an ORDER BY's item, where a column the select list names comes first. */
  order?: boolean;
  /** Written where no table can be put before it: in a query inside this one, as an alias without AS, before a dot. */
  fixed?: boolean;
}
export interface LevelNames {
  /** Every token of the query is one this reader knows; else `names` are all its words. */
  understood: boolean;
  names: readonly BareName[];
  /** The select list's stars without a table (offsets). */
  stars: readonly number[];
  /** The names the select list gives its columns, and those an engine may give the ones without (`total::int` → `total`). */
  outputs: ReadonlySet<string>;
  implied: ReadonlySet<string>;
  /** What stands before a dot and is no table of the query (a column's field): no alias of a new table. */
  heads: ReadonlySet<string>;
  /** How many tables and queries its FROM names. */
  tables: number;
}

/** Columns an engine adds to every table: two tables have two. */
const HIDDEN: Partial<Record<Dialect, ReadonlySet<string>>> = {
  oracle: new Set(["ROWID", "ORA_ROWSCN"]), sqlite: new Set(["ROWID", "OID", "_ROWID_"]), duckDb: new Set(["ROWID"]), mySql: new Set(["_ROWID", "_TIDB_ROWID"]),
  pg: new Set(["CTID", "XMIN", "XMAX", "CMIN", "CMAX", "TABLEOID"]), cockroachDb: new Set(["CTID", "TABLEOID", "ROWID", "CRDB_INTERNAL_MVCC_TIMESTAMP"]),
};
const OPERATORS = new Set(["+", "-", "*", "/", "%", "=", "<>", "!=", "<", ">", "<=", ">=", "||", "&&", "&", "|", "^", "<<", ">>", "==", "<=>", "!<", "!>", "//", "**", "->>", "#>>", "#>", "@>", "<@", "~~", "!~", "~*", "~"]);
/** Where `->` takes a field of a JSON value; elsewhere it writes a function whose names are its own. */
const JSON_ARROW: ReadonlySet<Dialect> = new Set<Dialect>(["pg", "cockroachDb", "mySql", "sqlite"]);
const BETWEEN_OPERANDS = new Set(["AND", "OR", "XOR", "LIKE", "ILIKE", "RLIKE", "REGEXP", "GLOB", "DIV", "MOD", "ESCAPE", "BETWEEN"]);
const AFTER_NOT = new Set(["LIKE", "ILIKE", "RLIKE", "REGEXP", "GLOB", "BETWEEN", "IN"]);
/** Words without parentheses that are functions there, not columns. */
const PG_FUNCTIONS = new Set(["USER", "CURRENT_USER", "SESSION_USER", "CURRENT_ROLE", "CURRENT_SCHEMA", "CURRENT_CATALOG", "LOCALTIME", "LOCALTIMESTAMP"]);
const FUNCTIONS_AS_NAMES: Partial<Record<Dialect, ReadonlySet<string>>> = {
  oracle: new Set(["USER", "UID", "LEVEL", "ROWNUM", "SYSDATE", "SYSTIMESTAMP", "LOCALTIMESTAMP"]), tsql: new Set(["USER", "CURRENT_USER", "SESSION_USER", "SYSTEM_USER"]),
  pg: PG_FUNCTIONS, cockroachDb: PG_FUNCTIONS, mySql: new Set(["LOCALTIME", "LOCALTIMESTAMP", "CURRENT_USER"]),
};
const CONSTANTS = new Set(["NULL", "TRUE", "FALSE", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP"]);
/** Functions whose names some lexer keeps as words of the language. */
const KEPT_FUNCTIONS = new Set(["COALESCE", "NULLIF", "LEFT", "RIGHT", "REPLACE", "IF", "DATE", "CHAR", "MOD", "CAST", "TRY_CAST", "CONVERT", "TRY_CONVERT", "TRUNCATE", "REPEAT", "GROUPING"]);
/** Their first argument is a part of a date, as a word. */
const PART_FIRST: Partial<Record<Dialect, ReadonlySet<string>>> = {
  tsql: new Set(["DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC", "DATE_BUCKET"]), mySql: new Set(["TIMESTAMPDIFF", "TIMESTAMPADD"]),
};
/** Their arguments are not all values: a type, a dictionary, a table, an element's name. */
const OWN_ARGUMENTS = ["CONVERT", "TRY_CONVERT", "GET_FORMAT", "DICT", "JOINGET", "XML"];
/** The star in these is every row; in another function (`JSON_OBJECT(*)`) it is every column. */
const COUNTS = new Set(["COUNT", "COUNT_BIG"]);
const UNITS = new Set(["YEAR", "YEARS", "QUARTER", "QUARTERS", "MONTH", "MONTHS", "WEEK", "WEEKS", "DAY", "DAYS", "HOUR", "HOURS", "MINUTE", "MINUTES", "SECOND", "SECONDS"]);
const JOIN_WORDS = new Set(["LEFT", "RIGHT", "FULL", "INNER", "OUTER", "CROSS", "SEMI", "ANTI", "HASH", "LOOP", "MERGE"]);
const JOINS = new Set(["JOIN", "APPLY", "STRAIGHT_JOIN"]);
/** Words that are no alias and no column where one may stand, though a lexer may take them for names. */
const NO_NAME = new Set(["FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "EXCEPT", "INTERSECT", "MINUS", "LIMIT", "WINDOW", "QUALIFY", "PREWHERE", "OFFSET", "FETCH", "FOR", "OPTION", "WITH", "SELECT", "VALUES", "INTERVAL", "ARRAY", "CASE", "EXISTS", "END", "ELSE"]);
const QUERY = new Set(["SELECT", "WITH", "VALUES", "FROM"]);
const STAR_PARTS = new Set(["EXCLUDE", "EXCEPT", "RENAME", "REPLACE", "APPLY"]);

const isOp = (t: Token | undefined, v: string): boolean => t?.kind === "operator" && t.value === v;
const isName = (t: Token | undefined): boolean => t?.kind === "ident" || t?.kind === "qident";
const opensQuery = (T: readonly Token[], i: number): boolean => isPunct(T[i], "(") && QUERY.has(W(T[i + 1]));

/**
 * The names the query writes without a table, but the word typed. Undefined where a table more changes what the query says
 * whatever its names are, or its own tables' columns go by other names: a star or a column of every table that cannot be
 * given one, a natural join, Oracle's `(+)`, a list of names after an alias; and where a clause at its end takes no outer
 * join or is about its tables: FOR (UPDATE, SHARE, XML, …), LOCK IN SHARE MODE, a view's WITH CHECK OPTION.
 */
export function levelNames(T: readonly Token[], place: Place, word: number, dialect: Dialect): LevelNames | undefined {
  let tables = 1;
  for (let i = place.select + 1, depth = 0, query = 0; i < place.end; i++) {
    if (isPunct(T[i], "(")) {
      depth++;
      if (dialect === "oracle" && isOp(T[i + 1], "+") && isPunct(T[i + 2], ")")) return undefined;
      if (!query && W(T[i - 1]) === "COLUMNS") return undefined;
      if (!query && opensQuery(T, i)) query = depth;
      // `orders o(id, total)`: the query's columns are called otherwise than the table's, and a join goes by the table's.
      if (depth === 1 && i > place.from && i <= place.after && isName(T[i - 1]) && !isReferenceWord(T[i - 1].upper) && (W(T[i - 2]) === "AS" || (isName(T[i - 2]) && !leadsOn(T, i - 2) && !isReferenceWord(T[i - 2].upper)) || isPunct(T[i - 2], ")"))) return undefined;
      continue;
    }
    if (isPunct(T[i], ")")) { if (depth-- === query) query = 0; continue; }
    if (!query && i > place.from && i <= place.after && ((depth === 0 && isPunct(T[i], ",")) || JOINS.has(W(T[i])))) tables++;
    if (query || i === word || !(isWord(T, i) || (T[i].kind === "qident" && !isPunct(T[i - 1], ".")))) continue;
    const w = T[i].upper;
    if (HIDDEN[dialect]?.has(w) || (dialect === "clickHouse" && w.startsWith("_"))) return undefined;
    if (depth || i <= place.after || T[i].kind === "qident") { if (w === "NATURAL" && i > place.from && !depth && JOINS.has(W(T[i + 1]))) return undefined; continue; }
    if (w === "FOR" || (w === "LOCK" && W(T[i + 1]) === "IN") || (w === "CHECK" && W(T[i + 1]) === "OPTION")) return undefined;
  }
  // ClickHouse calls a column otherwise with two joins than with one (`o.total`, not `total`), and takes no bare name then
  // that two tables have: what is true of the query as it is need not be with one more.
  if (dialect === "clickHouse" && tables > 1) return undefined;
  const read = new Reader(T, place, word, dialect);
  if (dialect === "clickHouse") read.valuesBefore();
  if (read.level()) return { understood: true, names: read.names, stars: read.stars, outputs: read.outputs, implied: read.implied, heads: read.heads, tables };
  if (ownStar(T, place, word)) return undefined;
  const all = new Reader(T, place, word, dialect);
  all.words(place.select + 1, place.end);
  return { understood: false, names: all.names, stars: [], outputs: all.outputs, implied: all.implied, heads: new Set(all.names.map((n) => n.key)), tables };
}

/** A query that is not understood has a star of its own: one that is no product, no `COUNT(*)` and no `t.*`. */
function ownStar(T: readonly Token[], place: Place, word: number): boolean {
  for (let i = place.select + 1, depth = 0, query = 0; i < place.end; i++) {
    if (isPunct(T[i], "(")) { depth++; if (!query && opensQuery(T, i)) query = depth; } else if (isPunct(T[i], ")")) { if (depth-- === query) query = 0; } else if (!query && isOp(T[i], "*")) {
      const before = T[i - 1], next = T[i + 1];
      if (isPunct(before, ".") || (isPunct(before, "(") && isPunct(next, ")") && COUNTS.has(W(T[i - 2])))) continue;
      if (next && (i + 1 === word || next.kind === "number" || isPunct(next, "(") || (isName(next) && !STAR_PARTS.has(next.upper) && !NO_NAME.has(next.upper)))) continue;
      return true;
    }
  }
  return false;
}

class Reader {
  readonly names: BareName[] = [];
  readonly stars: number[] = [];
  readonly outputs = new Set<string>();
  readonly implied = new Set<string>();
  readonly heads = new Set<string>();
  /** What stands before a dot. */
  private readonly before: BareName[] = [];
  /** The names the query's tables go by. */
  private readonly refs = new Set<string>();
  private i: number;

  constructor(private readonly T: readonly Token[], private readonly place: Place, private readonly word: number, private readonly dialect: Dialect) {
    this.i = place.select + 1;
  }

  // Each of these reads one thing from `i` on and leaves `i` behind it, or is false: not understood.

  level(): boolean {
    const qualified: { head: string; key: string }[] = [];
    if (!this.modifiers()) return false;
    do if (!this.item(qualified)) return false; while (this.punct(","));
    if (this.i !== this.place.from) return false;
    this.i++;
    // SQLite's ORDER BY of a UNION finds `id` as it is written in a select list, not as `orders.id`.
    if (this.dialect === "sqlite" && this.place.set) for (const n of this.names) n.fixed = true;
    if (!this.tables() || this.i !== this.place.after + 1 || !this.clauses()) return false;
    for (const q of qualified) if (!this.refs.has(q.head)) this.implied.add(q.key);
    for (const n of this.before) if (!this.refs.has(n.key)) { this.names.push(n); this.heads.add(n.key); }
    return true;
  }

  /** Every word from `i` to `to`, as names nothing can be put before. */
  words(i: number, to: number): void {
    for (; i < to; i++) {
      const t = this.T[i];
      if (i === this.word || i + 2 === this.word && isPunct(this.T[i + 1], ".") || (!isName(t) && t.kind !== "keyword") || isPunct(this.T[i - 1], ".") || isPunct(this.T[i + 1], "(")) continue;
      this.names.push({ at: t.start, key: this.key(t), fixed: true });
    }
  }

  /** ClickHouse's `WITH 5 AS total SELECT total`: the name is that value, whatever column is called so. */
  valuesBefore(): void {
    for (let i = this.place.select - 1; i > 0 && !isPunct(this.T[i], ";"); i--) if (isName(this.T[i]) && W(this.T[i - 1]) === "AS") this.names.push({ at: this.T[i].start, key: this.key(this.T[i]), fixed: true });
  }

  private key(t: Token): string { return nameKey(t.value, t.kind === "qident", this.dialect); }
  private get t(): Token | undefined { return this.i < this.place.end ? this.T[this.i] : undefined; }
  private w(k = 0): string { return this.i + k < this.place.end && isWord(this.T, this.i + k) ? this.T[this.i + k].upper : ""; }
  private punct(ch: string): boolean { if (!isPunct(this.t, ch)) return false; this.i++; return true; }
  private take(...words: string[]): boolean { if (!words.every((x, k) => this.w(k) === x)) return false; this.i += words.length; return true; }
  /** A name that can stand here as a column, an alias or a table. */
  private name(k = 0): boolean {
    const t = this.i + k < this.place.end ? this.T[this.i + k] : undefined;
    return t?.kind === "qident" ? !t.open : t?.kind === "ident" && !leadsOn(this.T, this.i + k) && !NO_NAME.has(t.upper);
  }
  /** Behind the parenthesis that opens at `i`. */
  private group(): boolean {
    for (let d = 0; this.i < this.place.end; this.i++) if (isPunct(this.t, "(")) d++; else if (isPunct(this.t, ")") && --d === 0) { this.i++; return true; }
    return false;
  }

  // ---- the select list ----

  private modifiers(): boolean {
    if (this.take("ALL")) return true;
    if (this.take("DISTINCT", "ON")) return this.punct("(") && this.values() && this.punct(")");
    this.take("DISTINCT");
    if (this.dialect !== "tsql" || !this.take("TOP")) return true;
    const open = this.punct("(");
    if (this.t?.kind !== "number" && this.t?.kind !== "variable") return false;
    this.i++;
    if (open && !this.punct(")")) return false;
    this.take("PERCENT");
    this.take("WITH", "TIES");
    return true;
  }

  private item(qualified: { head: string; key: string }[]): boolean {
    const { T, i: from } = this;
    if (isOp(this.t, "*")) { this.stars.push(T[this.i++].start); return this.starList(); }
    if (this.dialect === "tsql" && this.name() && isOp(T[from + 1], "=")) { this.outputs.add(this.key(T[from])); this.i += 2; return this.value(); } // `x = total`
    const before = this.names.length;
    if (!this.value()) return false;
    if (isOp(T[this.i - 1], "*")) return this.starList(); // `o.*`
    if (this.take("AS")) {
      const t = this.t;
      if (!t || (!isName(t) && t.kind !== "keyword")) return false;
      this.outputs.add(this.key(t));
      this.i++;
    } else if (this.name()) {
      // `total region` names the column, `BINARY region` reads it: told apart by nothing here, so the name stays as it is.
      const t = T[this.i++];
      this.outputs.add(this.key(t));
      this.names.push({ at: t.start, key: this.key(t), fixed: true });
    } else if (this.i > from + 1) {
      // Without a name of its own: an engine may call it by any of its words.
      const chain = T.slice(from, this.i).every((t, k) => (k % 2 ? isPunct(t, ".") : isName(t)));
      if (chain) qualified.push({ head: this.key(T[this.i - 3]), key: this.key(T[this.i - 1]) });
      else {
        // What reads this query may call the column by its text: `(SELECT total * 2 …) q` by `q."total * 2"`.
        if (!this.place.alone) for (const n of this.names.slice(before)) n.fixed = true;
        for (const n of this.names.slice(before)) this.implied.add(n.key); for (let k = from; k < this.i; k++) if (isName(T[k])) this.implied.add(this.key(T[k])); }
    }
    return true;
  }

  /** `* EXCLUDE (a, b)`: names of the star's own. */
  private starList(): boolean {
    if (this.w() !== "EXCLUDE" || !isPunct(this.T[this.i + 1], "(")) return true;
    const from = this.i + 2;
    this.i++;
    return this.group() && this.T.slice(from, this.i - 1).every((t) => isName(t) || isPunct(t, ","));
  }

  // ---- values ----

  private values(): boolean {
    do if (!this.value()) return false; while (this.punct(","));
    return true;
  }

  private value(): boolean {
    for (;;) {
      if (!this.operand()) return false;
      for (;;) {
        if (this.take("IS")) {
          this.take("NOT");
          if (this.take("DISTINCT", "FROM")) break;
          if (!["NULL", "TRUE", "FALSE", "UNKNOWN"].includes(this.w())) return false;
          this.i++;
          continue;
        }
        const t = this.t, w = this.w();
        if (t?.kind === "operator") {
          if (!OPERATORS.has(t.value) && !(t.value === "->" && JSON_ARROW.has(this.dialect))) return false;
          this.i++;
          if (["ANY", "ALL", "SOME"].includes(this.w())) { this.i++; if (!isPunct(this.t, "(")) return false; }
          break;
        }
        if (w === "NOT" && AFTER_NOT.has(this.w(1))) { this.i++; continue; }
        if (w === "IN") { this.i++; if (!isPunct(this.t, "(")) return false; break; }
        if (!BETWEEN_OPERANDS.has(w)) return true;
        this.i++;
        break;
      }
    }
  }

  private operand(): boolean {
    const { T } = this;
    while (isOp(this.t, "+") || isOp(this.t, "-") || isOp(this.t, "~") || this.w() === "NOT") this.i++;
    const t = this.t;
    if (!t) return false;
    if (t.kind === "string" || t.kind === "number" || t.kind === "param" || t.kind === "variable") this.i++;
    else if (isPunct(t, "(")) { if (!this.parenthesis()) return false; }
    else if (this.take("EXISTS")) { if (!opensQuery(T, this.i) || !this.parenthesis()) return false; }
    else if (this.take("CASE")) { if (!this.cases()) return false; }
    else if (CONSTANTS.has(this.w()) && !isPunct(T[this.i + 1], "(")) this.i++;
    else if (this.take("INTERVAL")) {
      if (this.t?.kind !== "string" && this.t?.kind !== "number") return false;
      this.i++;
      if (UNITS.has(this.w())) this.i++;
    } else if (["DATE", "TIME", "TIMESTAMP"].includes(this.w()) && T[this.i + 1]?.kind === "string") this.i += 2;
    else if (!this.chain()) return false;
    while (isOp(this.t, "::")) { this.i++; if (!this.type()) return false; }
    return true;
  }

  /** A group of values, or a query whose own names are only looked at. */
  private parenthesis(): boolean {
    if (opensQuery(this.T, this.i)) {
      const from = this.i + 1;
      if (!this.group()) return false;
      this.words(from, this.i - 1);
      return true;
    }
    this.i++;
    return this.values() && this.punct(")");
  }

  private cases(): boolean {
    if (this.w() !== "WHEN" && !this.value()) return false;
    if (this.w() !== "WHEN") return false;
    while (this.take("WHEN")) if (!this.value() || !this.take("THEN") || !this.value()) return false;
    return (!this.take("ELSE") || this.value()) && this.take("END");
  }

  /** `int`, `numeric(10, 2)`. */
  private type(): boolean {
    if (!isName(this.t) && this.t?.kind !== "keyword") return false;
    this.i++;
    if (!isPunct(this.t, "(")) return true;
    const from = this.i + 1;
    return this.group() && this.T.slice(from, this.i - 1).every((t) => t.kind === "number" || isPunct(t, ","));
  }

  /** `name`, `o.name`, `o.*`, `f(…)`. */
  private chain(): boolean {
    const { T } = this, first = this.i;
    const typed = first === this.word;
    if (!typed && !this.name() && !(this.t!.kind === "keyword" && KEPT_FUNCTIONS.has(this.t!.upper) && isPunct(T[first + 1], "("))) return false;
    this.i++;
    let mine = typed;
    while (isPunct(this.t, ".")) {
      this.i++;
      if (isOp(this.t, "*")) { this.i++; break; }
      const part = this.t;
      if (this.i !== this.word && !isName(part) && part?.kind !== "keyword") return false;
      mine ||= this.i === this.word;
      this.i++;
    }
    const called = isPunct(this.t, "("), one = this.i === first + 1;
    if (!one && !mine) this.before.push({ at: T[first].start, key: this.key(T[first]), fixed: true });
    if (called) return !mine && this.call(T[this.i - 1].upper, one);
    if (one && !typed) {
      if (this.t?.kind === "string") return false; // `_utf8'x'`
      this.names.push({ at: T[first].start, key: this.key(T[first]), ...(T[first].kind === "ident" && FUNCTIONS_AS_NAMES[this.dialect]?.has(T[first].upper) ? { fixed: true } : {}) });
    }
    return true;
  }

  private call(f: string, one: boolean): boolean {
    const converts = one && this.dialect === "tsql" && (f === "CONVERT" || f === "TRY_CONVERT"); // its type comes first
    if (one && this.dialect === "mySql" && f === "CONVERT") { // `CONVERT(total, CHAR(10))`, `CONVERT(name USING utf8mb4)`
      this.i++;
      return this.value() && (this.take("USING") || this.punct(",")) && this.type() && this.punct(")");
    }
    if (one && !converts && OWN_ARGUMENTS.some((s) => f.startsWith(s))) return false;
    this.i++;
    if (this.punct(")")) return this.over();
    if (isOp(this.t, "*") && COUNTS.has(f)) { this.i++; return this.punct(")") && this.over(); }
    if (!this.take("DISTINCT")) this.take("ALL");
    if (converts) { if (!this.type() || !this.punct(",")) return false; } else if (one && PART_FIRST[this.dialect]?.has(f)) {
      if (!isWord(this.T, this.i) || !isPunct(this.T[this.i + 1], ",")) return false;
      this.i += 2;
    }
    if (!this.values()) return false;
    if (one && (f === "CAST" || f === "TRY_CAST") && this.take("AS")) {
      // A type to the end of the call.
      for (let d = 0; this.t; this.i++) if (isPunct(this.t, "(")) d++; else if (isPunct(this.t, ")") && d-- === 0) break;
    }
    return this.punct(")") && this.over();
  }

  /** `OVER (PARTITION BY a ORDER BY b)`; a frame, a window's name, FILTER and WITHIN GROUP are not read. */
  private over(): boolean {
    if (!this.take("OVER")) return true;
    if (!this.punct("(")) return false;
    if (this.take("PARTITION", "BY") && !this.values()) return false;
    if (this.take("ORDER", "BY") && !this.order(false)) return false;
    return this.punct(")");
  }

  private order(own: boolean): boolean {
    do {
      const from = this.i, before = this.names.length;
      if (!this.value()) return false;
      // `ORDER BY region` alone means the select list's column of that name first; in an expression engines differ.
      if (own && this.i === from + 1 && this.names.length === before + 1) this.names[before].order = true;
      if (!this.take("ASC")) this.take("DESC");
      if (this.take("NULLS") && !this.take("FIRST") && !this.take("LAST")) return false;
    } while (this.punct(","));
    return true;
  }

  // ---- the tables ----

  private tables(): boolean {
    if (!this.table()) return false;
    while (this.i <= this.place.after) {
      if (this.punct(",")) { if (!this.table()) return false; continue; }
      if (this.take("ON")) { if (!this.value()) return false; continue; }
      if (this.take("USING")) { if (!isPunct(this.t, "(") || !this.group()) return false; continue; }
      if (isPunct(this.t, ")")) return true;
      while (JOIN_WORDS.has(this.w())) this.i++;
      if (!JOINS.has(this.w())) return false;
      this.i++;
      if (!this.table()) return false;
    }
    return true;
  }

  private table(): boolean {
    if (isPunct(this.t, "(")) {
      if (opensQuery(this.T, this.i)) { if (!this.group()) return false; } else { this.i++; if (!this.tables() || !this.punct(")")) return false; return true; }
    } else {
      if (!this.name()) return false;
      this.i++;
      while (this.punct(".")) { if (!isName(this.t) && this.t?.kind !== "keyword") return false; this.i++; }
      this.refs.add(this.key(this.T[this.i - 1]));
    }
    const as = this.take("AS");
    if (this.i <= this.place.after && this.name() && !JOIN_WORDS.has(this.w()) && !JOINS.has(this.w()) && this.w() !== "USING" && this.w() !== "FINAL") { this.refs.add(this.key(this.t!)); this.i++; } else if (as) return false;
    if (this.dialect === "clickHouse") this.take("FINAL");
    if (this.dialect === "tsql" && this.w() === "WITH" && isPunct(this.T[this.i + 1], "(")) { this.i++; return this.group(); }
    return !isPunct(this.t, "("); // a function's arguments, the names of its columns
  }

  // ---- the clauses after them ----

  private clauses(): boolean {
    while (this.i < this.place.end) {
      if (this.take("WHERE") || this.take("HAVING") || this.take("QUALIFY")) { if (!this.value()) return false; }
      else if (this.take("GROUP", "BY")) { if (!this.values()) return false; }
      else if (this.take("ORDER", "BY")) {
        // Of a UNION the names are the whole's, not this query's.
        if (this.place.set) return true;
        if (!this.order(true)) return false;
      } else if (this.take("LIMIT")) { if (!this.values()) return false; }
      else if (this.take("OFFSET")) { if (!this.value()) return false; if (!this.take("ROWS")) this.take("ROW"); }
      else if (this.take("FETCH")) {
        if (!this.take("NEXT") && !this.take("FIRST")) return false;
        if (this.t?.kind === "number" || this.t?.kind === "variable" || this.t?.kind === "param") this.i++;
        if ((!this.take("ROWS") && !this.take("ROW")) || !this.take("ONLY")) return false;
      } else if (this.dialect === "tsql" && this.w() === "OPTION") { this.i++; if (!isPunct(this.t, "(") || !this.group()) return false; }
      else {
        // What follows is of the statement around the query: no name of it is the query's.
        return this.w() === "RETURNING" || (this.w() === "ON" && this.w(1) === "CONFLICT");
      }
    }
    return true;
  }
}
