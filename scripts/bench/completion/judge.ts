// Judges one row of a list at one word of a query: is it what the query needs there (and how much of the query does it
// write), does it stand for the right thing but insert the wrong text, and could the statement take it at all. By the
// benchmark's own reading of the query (statement.ts) and the engine's naming rules, never by the product's.
import type { Dialect } from "../../../src/ipc/contract";
import type { Token } from "../../../src/editor/completion/lexer";
import type { ListRow } from "../../../src/editor/completion/list";
import { ENDS_OPERAND, following, keywordProblem } from "./grammar";
import type { BenchSchema } from "./schemaFile";
import {
  PSEUDO, RELATIONS, ROUTINES, codeTokens, columnSources, columnsOf, dmlTarget, findObject, findSource, foldName, isName, isSchema, isSign, selectNames,
  fieldsOf, type Source, type Statement, type Word,
} from "./statement";

// ---- the text a row inserts ----

export interface Inserted {
  /** The text with its placeholders' default texts. */
  text: string;
  /** Where the first placeholder is, -1 without one. */
  stop: number;
  /** Text after the first placeholder that the user keeps or steps over: only commas, closing brackets and placeholders. */
  closersOnly: boolean;
  /** Placeholders to leave with Tab (`$0` alone needs none). */
  fields: number;
}

/** Expands a Monaco snippet (`${1:name}`, `$0`, `\$`) to the text it puts in the editor. */
export function expandSnippet(snippet: string): Inserted {
  const defaults = new Map<string, string>();
  const fields = new Set<string>();
  let stop = -1, closersOnly = true;
  let out = "";
  const literal = (c: string) => { if (stop >= 0 && !" ,)\n\t]}".includes(c)) closersOnly = false; out += c; };
  for (let i = 0; i < snippet.length; i++) {
    const c = snippet[i];
    if (c === "\\" && i + 1 < snippet.length && "$}\\".includes(snippet[i + 1])) { literal(snippet[++i]); continue; }
    if (c !== "$" || i + 1 >= snippet.length) { literal(c); continue; }
    let id = "", body: string | undefined;
    let j = i + 1;
    const brace = snippet[j] === "{";
    if (brace) j++;
    while (j < snippet.length && snippet[j] >= "0" && snippet[j] <= "9") id += snippet[j++];
    if (!id) { literal(c); continue; }
    if (brace) {
      if (snippet[j] === ":") {
        body = "";
        for (j++; j < snippet.length && snippet[j] !== "}"; j++) { if (snippet[j] === "\\") j++; body += snippet[j]; }
      }
      j++;
    }
    if (stop < 0) stop = out.length;
    if (body !== undefined) defaults.set(id, body);
    if (id !== "0") fields.add(id);
    out += defaults.get(id) ?? "";
    i = j - 1;
  }
  return { text: out, stop, closersOnly, fields: fields.size };
}

export const inserted = (row: ListRow): Inserted => (row.isSnippet ? expandSnippet(row.insertText) : { text: row.insertText, stop: -1, closersOnly: true, fields: 0 });

/** What the list says of a statement template (complete.ts statementTemplates). */
export const STATEMENT_TEMPLATE = "statement template";

// ---- comparing it with the query ----

/** A row that gives what the query needs at a word. */
export interface Match {
  /** Where the query's text it writes ends. */
  end: number;
  /** Keys to bring the inserted text to the query's (another alias than the generated one), and to leave its fields. */
  repair: number;
  /** The inserted alias is not the query's (or the query has none). */
  alias: boolean;
}

/** The words of a join before its table. */
const JOIN_WORDS = new Set(["JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER"]);
const OBJECT_KINDS = new Set(["table", "view", "cte", "tempTable", "synonym", "tableFunction"]);
/** ClickHouse functions whose name any case finds (the SQL standard's); the others match exactly. */
const ANY_CASE = new Set(["COUNT", "SUM", "AVG", "MIN", "MAX", "ROUND", "COALESCE", "NOW"]);

/** SQLite's PRAGMAs read as tables so far, one object a name. */
const PRAGMAS = new Map<string, object>();

/** A row that joins: a table, its alias if any, and ON. */
const joins = (row: ListRow, T: Token[], next: number): boolean => row.kind === "snippet" && (T[next]?.upper === "ON" || T[next + 1]?.upper === "ON");
const isWord = (t: Token): boolean => t.kind === "ident" || t.kind === "keyword" || t.kind === "qident";
const signText = (t: Token): string => (t.kind === "punct" || t.kind === "operator" ? t.value : "");

/** A text being typed: where its word starts, and the cursor. */
export interface Typed { text: string; start: number; offset: number }
const CLAUSES = new Set(["WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "EXCEPT", "INTERSECT", "MINUS", "WINDOW", "QUALIFY", "PREWHERE", "OFFSET", "FETCH", "FOR", "RETURNING", "SETTINGS", "FORMAT", "OPTION"]);
const AFTER_FROM = new Set(["ON", "WITH", "START", "CONNECT", "AS", "LOCK", "INTO"]);

export class Judge {
  private readonly dialect: Dialect;
  /** The words by the token they are. */
  private readonly wordAt = new Map<number, Word>();
  constructor(readonly st: Statement, private readonly schema: BenchSchema) {
    this.dialect = st.dialect;
    for (const w of st.words) this.wordAt.set(w.at, w);
  }

  /** The same few hundred rows are read at every position: their tokens are kept. */
  private readonly lexed = new Map<string, Token[]>();
  private lex(text: string): Token[] {
    let t = this.lexed.get(text);
    if (!t) this.lexed.set(text, (t = codeTokens(text, this.dialect)));
    return t;
  }
  private sameName(a: Token, b: Token): boolean {
    return foldName(a.value, a.kind === "qident", this.dialect) === foldName(b.value, b.kind === "qident", this.dialect);
  }
  /** A keyword, type or built-in function: any case, except ClickHouse's own function names. */
  private sameWord(a: Token, b: Token, fn: boolean): boolean {
    if (a.kind === "qident" || b.kind === "qident") return false;
    return fn && this.dialect === "clickHouse" && !ANY_CASE.has(a.upper) ? a.value === b.value : a.upper === b.upper;
  }

  /** The query's token `q` and an inserted one say the same. */
  private sameToken(ins: Token, at: number): boolean {
    const q = this.st.tokens[at];
    if (!q) return false;
    if (!isWord(q) && q.kind !== "variable") return ins.kind === q.kind && (signText(q) ? signText(ins) === signText(q) : ins.value === q.value);
    if (q.kind === "variable") return ins.kind === "variable" && ins.value.toLowerCase() === q.value.toLowerCase();
    if (!isWord(ins)) return false;
    const kind = this.wordAt.get(at)?.kind;
    return kind === "keyword" || kind === "type" ? this.sameWord(ins, q, false) : kind === "function" ? this.sameWord(ins, q, true) || this.sameName(ins, q) : this.sameName(ins, q);
  }

  /** The query's tokens from `at` on say the same as `ins`: the token after them, or -1. */
  private follows(ins: Token[], at: number): number {
    for (let i = 0; i < ins.length; i++) if (!this.sameToken(ins[i], at + i)) return -1;
    return at + ins.length;
  }

  private endOf(at: number): number { return this.st.tokens[at - 1].end; }

  /** The dotted name at token `at` of `T`: its parts, and the token after it. */
  private chain(T: Token[], at: number): { parts: Token[]; next: number } {
    const parts: Token[] = [];
    let i = at;
    if (T[i] && isWord(T[i])) {
      parts.push(T[i++]);
      while (isSign(T[i], ".") && T[i + 1] && isWord(T[i + 1])) { parts.push(T[i + 1]); i += 2; }
    }
    return { parts, next: i };
  }

  /** What the row gives the query at a word, or null when it is not what the query needs there. */
  match(row: ListRow, w: Word, at?: Typed): Match | null {
    // One that rewrites what stands before the word gives the query another text than its own.
    if (row.pickColumns || !row.insertText || row.replaceFrom !== undefined) return null;
    // A whole statement's frame is no right row (§14 #43), also where the query happens to start as it does.
    if (row.detail === STATEMENT_TEMPLATE) return null;
    if (row.adds) return at && this.misplaced(row, at) ? null : this.matchForeign(row, row.adds.text, w);
    const ins = inserted(row);
    const T = this.lex(ins.text);
    if (!T.length) return null;
    const q = this.st.tokens;
    if (w.kind === "table" || w.kind === "joinTarget") return this.matchTable(row, w, T, ins);
    // A call: what stands before its first argument.
    if (ins.stop >= 0) {
      if (!ins.closersOnly) {
        const whole = this.follows(T, w.at);
        return whole < 0 ? null : { end: this.endOf(whole), repair: 1, alias: false };
      }
      const head = this.lex(ins.text.slice(0, ins.stop));
      const next = head.length && !this.oversized(T, w) ? this.follows(head, w.at) : -1;
      if (next >= 0) return { end: this.endOf(next), repair: 0, alias: false };
      // The same function named with its schema, or without.
      const a = this.chain(head, 0), b = this.chain(q, w.at);
      if (w.kind === "function" && this.sameRoutine(a.parts, b.parts) && isSign(head[a.next], "(") && isSign(q[b.next], "(") && head.length === a.next + 1) return { end: this.endOf(b.next + 1), repair: 0, alias: false };
      // `numeric(18, 2)` for `numeric`: the type, its size (a field) taken out again.
      if (w.kind === "type" && row.kind === "type" && this.sameToken(T[0], w.at) && isSign(T[1], "(")) return { end: q[w.at].end, repair: 1 + ins.text.length - T[0].end, alias: false };
      return null;
    }
    const next = this.follows(T, w.at);
    if (next >= 0) return { end: this.endOf(next), repair: 0, alias: false };
    const a = this.chain(T, 0), b = this.chain(q, w.at);
    // `o.status` for `status`: the same column, named with its table.
    if (w.kind === "column" && row.kind === "column" && a.next === T.length && a.parts.length > b.parts.length && b.parts.length === 1) {
      if (this.sameColumn(a.parts, w)) return { end: q[w.at].end, repair: 0, alias: false };
    }
    const cond = this.matchCondition(T, 0, w.at, new Map());
    return cond >= 0 ? { end: this.endOf(cond), repair: 0, alias: false } : null;
  }

  /**
   * Why the FROM or JOIN a row adds does not stand where the query of the word typed takes one, read on the text the row
   * leaves: the first FROM of the word's own query, or a JOIN of it, before every other clause, with nothing left behind it.
   */
  private misplaced(row: ListRow, { text, start, offset }: Typed): string | null {
    const { at, text: added, here, also = [] } = row.adds!;
    if (!here && at < offset) return "its table goes before the word";
    const shift = start + row.insertText.length - offset, place = here ? offset : at;
    let out = text.slice(0, start) + row.insertText + text.slice(offset, place) + added + text.slice(place);
    let word = start, from = place + shift;
    // The last one first: the places before it stay.
    for (const x of [...also].sort((a, b) => b.at - a.at)) {
      const to = x.at < start ? x.at : x.at + shift + (x.at >= place ? added.length : 0);
      out = out.slice(0, to) + x.text + out.slice(to);
      if (to <= word) word += x.text.length;
      if (to <= from) from += x.text.length;
    }
    const T = codeTokens(out, this.dialect);
    const w = T.findIndex((t) => t.start >= word), a = T.findIndex((t) => t.start >= from && (t.upper === "FROM" || t.upper === "JOIN" || t.upper === "LEFT"));
    let select = w;
    for (let d = 0; select >= 0; select--) { if (isSign(T[select], ")")) d++; else if (isSign(T[select], "(")) { if (d > 0) d--; } else if (d === 0 && T[select].upper === "SELECT") break; }
    if (select < 0 || a < 0) return "its table is in no query";
    const join = T[a].upper !== "FROM", length = codeTokens(added.replace(/^[)\s]+/, ""), this.dialect).length;
    let froms = 0;
    for (let k = select + 1, d = 0; k < T.length; k++) {
      if (isSign(T[k], "(")) d++;
      else if (isSign(T[k], ")")) { if (d-- === 0) return "its table is in another query"; }
      if (k === a) { if (d !== 0 || froms !== (join ? 1 : 0)) return "its table goes to the wrong place"; break; }
      if (d !== 0 || !isWord(T[k]) || T[k].kind === "qident" || isSign(T[k - 1], ".")) continue;
      if (T[k].upper === "FROM" && T[k - 1].upper !== "DISTINCT") froms++;
      else if (CLAUSES.has(T[k].upper) && !(this.dialect === "cql" && T[k].upper === "SETTINGS")) return `its table goes after ${T[k].upper}`;
    }
    const next = T[a + length];
    return next && isWord(next) && !CLAUSES.has(next.upper) && !AFTER_FROM.has(next.upper) ? `${next.value} is left behind its table` : null;
  }

  /** What a row of column-first completion adds: each FROM's or JOIN's table, the name its columns go by, its condition. */
  private added(text: string): { parts: Token[]; name: Token; from: number; to: number }[] {
    const A = this.lex(text.trim());
    const out: { parts: Token[]; name: Token; from: number; to: number }[] = [];
    for (let i = 0; i < A.length; i++) {
      if (A[i].upper !== "FROM" && A[i].upper !== "JOIN") continue;
      const c = this.chain(A, i + 1);
      const name = A[c.next] && A[c.next].upper !== "ON" && !JOIN_WORDS.has(A[c.next].upper) ? A[c.next] : c.parts[c.parts.length - 1];
      let to = c.next;
      while (to < A.length && !JOIN_WORDS.has(A[to].upper)) to++;
      if (name) out.push({ parts: c.parts, name, from: c.next, to });
    }
    return out;
  }

  /** The query's column, and the table the row adds is the one the query takes it from, under the query's name for it. */
  private matchForeign(row: ListRow, adds: string, w: Word): Match | null {
    if (w.kind !== "column" && w.kind !== "qualifiedColumn") return null;
    const q = this.st.tokens, T = this.lex(row.insertText), tables = this.added(adds);
    const table = tables[tables.length - 1];
    if (!T.length || !table || !this.sameName(T[T.length - 1], q[w.at]) || this.foreignProblem(row, adds, w)) return null;
    const s = w.kind === "qualifiedColumn" ? findSource(w.level, q[w.at - 2], this.st) : columnSources(this.st, w.level, q[w.at])?.[0];
    const read = s && this.relation(this.chain(q, s.at).parts, w);
    if (!s || !read || read !== this.relation(table.parts, w)) return null;
    const own = s.alias !== undefined ? foldName(s.alias, !!s.aliasQuoted, this.dialect) : undefined;
    const alias = own !== undefined && own !== foldName(table.name.value, table.name.kind === "qident", this.dialect);
    if (w.kind === "qualifiedColumn" && alias) return null;
    return { end: q[w.at].end, repair: alias ? s.alias!.length : 0, alias };
  }

  /** Why what it adds cannot stand: no such table or column, or a condition that names one that is not there. */
  private foreignProblem(row: ListRow, adds: string, w: Word): string | null {
    const A = this.lex(adds.trim()), T = this.lex(row.insertText), tables = this.added(adds);
    if (!tables.length) return "adds no table";
    const own = new Map<string, Token[]>();
    for (const t of tables) {
      if (!this.relation(t.parts, w)) return `adds no table ${t.parts.map((p) => p.value).join(".")}`;
      own.set(foldName(t.name.value, t.name.kind === "qident", this.dialect), t.parts);
    }
    const has = (parts: Token[], c: Token) => {
      const o = findObject(this.schema, this.dialect, parts[parts.length - 1], parts[parts.length - 2], RELATIONS);
      const key = foldName(c.value, c.kind === "qident", this.dialect);
      return !o || (o.columns ?? []).some((x) => foldName(x.name, true, this.dialect) === key);
    };
    if (!has(tables[tables.length - 1].parts, T[T.length - 1])) return `no column ${T[T.length - 1].value} in what it adds`;
    for (const t of tables) {
      for (let i = t.from; i < t.to; i++) {
        const c = isWord(A[i]) ? this.chain(A, i) : undefined;
        if (!c || c.parts.length < 2) continue;
        const [by, column] = c.parts.slice(-2);
        const parts = own.get(foldName(by.value, by.kind === "qident", this.dialect));
        if (parts ? !has(parts, column) : this.columnProblem(c.parts, w, "operand")) return `no column ${by.value}.${column.value} in its condition`;
        i = c.next - 1;
      }
    }
    return null;
  }

  /** The row's list of values has more of them than the query's (`VALUES (id, quantity)` for MySQL's `VALUES(id)`). */
  private oversized(T: Token[], w: Word): boolean {
    if (T[0]?.upper !== "VALUES" || this.st.tokens[w.at].upper !== "VALUES") return false;
    const commas = (S: Token[], at: number): number => {
      let n = 0, depth = 0;
      for (let i = at; i < S.length; i++) {
        if (isSign(S[i], "(")) depth++;
        else if (isSign(S[i], ")")) { if (--depth === 0) break; } else if (depth === 1 && isSign(S[i], ",")) n++;
      }
      return n;
    };
    return commas(T, 1) > commas(this.st.tokens, w.at + 1);
  }

  private sameRoutine(a: Token[], b: Token[]): boolean {
    const o = (p: Token[]) => (p.length ? findObject(this.schema, this.dialect, p[p.length - 1], p[p.length - 2], ROUTINES) : undefined);
    return o(a) !== undefined && o(a) === o(b);
  }

  /** `alias.column` names the column the query's word does (the one source its level has it from). */
  private sameColumn(parts: Token[], w: Word): boolean {
    const name = this.st.tokens[w.at];
    const s = findSource(w.level, parts[parts.length - 2], this.st);
    if (!s || !this.sameName(parts[parts.length - 1], name)) return false;
    const from = columnSources(this.st, w.level, name);
    return from === null || from.includes(s);
  }

  /** The object a dotted name stands for where a table is named: a CTE (its query) or the schema's object. */
  private relation(parts: Token[], w: Word): object | undefined {
    const last = parts[parts.length - 1];
    if (!last) return undefined;
    if (parts.length === 1) {
      const want = foldName(last.value, last.kind === "qident", this.dialect);
      for (let l: Word["level"] | null = w.level; l; l = l.parent) { const c = l.ctes.get(want); if (c) return c.query; }
      // SELECT … INTO #t earlier in the script.
      const temp = this.sourceAt(w);
      if (temp?.query && temp.name?.toLowerCase() === last.value.toLowerCase()) return temp.query;
    }
    // SQLite reads every PRAGMA as a table function (`pragma_table_info('t')`); no schema lists them.
    const pragma = last.value.toLowerCase();
    if (this.dialect === "sqlite" && parts.length === 1 && pragma.startsWith("pragma_")) {
      let known = PRAGMAS.get(pragma);
      if (!known) PRAGMAS.set(pragma, (known = { pragma }));
      return known;
    }
    return findObject(this.schema, this.dialect, last, parts[parts.length - 2], RELATIONS);
  }

  /** The source whose reference holds the word. */
  private sourceAt(w: Word): Source | undefined {
    const b = this.chainStart(w.at);
    return w.level.sources.find((s) => s.at === b);
  }
  private chainStart(at: number): number {
    let i = at;
    while (isSign(this.st.tokens[i - 1], ".")) i -= 2;
    return i;
  }

  private matchTable(row: ListRow, w: Word, T: Token[], ins: Inserted): Match | null {
    const q = this.st.tokens;
    const start = this.chainStart(w.at);
    const a = this.chain(T, 0), b = this.chain(q, start);
    // A schema on its way to the table: `Sales` before `.Orders`.
    if (row.kind === "schema") return a.next === T.length && this.sameToken(T[0], w.at) ? { end: q[w.at].end, repair: 0, alias: false } : null;
    if (!a.parts.length) return null;
    // After a typed schema only the table's own name is inserted.
    const full = [...b.parts.slice(0, (w.at - start) / 2), ...a.parts];
    const wanted = this.relation(b.parts, w);
    if (!wanted || this.relation(full, w) !== wanted) return null;
    if (ins.stop >= 0 && row.kind === "tableFunction") return isSign(q[b.next], "(") ? { end: q[b.next].end, repair: 0, alias: false } : null;
    let next = b.next;
    if (a.next === T.length) return { end: this.endOf(next), repair: 0, alias: false };
    // The alias that was generated with it, against the query's.
    const alias = T[a.next];
    if (!isWord(alias)) return null;
    const as = isSign(q[next], "@") ? -1 : q[next]?.upper === "AS" ? next + 1 : next;
    const own = as >= 0 && isName(q[as]) && this.wordAt.get(as)?.kind === "name" ? as : -1;
    const same = own >= 0 && this.sameName(alias, q[own]);
    if (a.next + 1 === T.length) {
      if (same) return { end: q[own].end, repair: 0, alias: false };
      // Taken back with Backspace: the alias and, when the query has none, its space.
      return { end: own >= 0 ? q[b.next].start : this.endOf(next), repair: alias.value.length + (own >= 0 ? 0 : 1), alias: true };
    }
    // `customers c ON o.customer_id = c.id`: the alias is a field, typed over when the query's is another.
    if (own < 0 || T[a.next + 1].upper !== "ON" || q[own + 1]?.upper !== "ON") return null;
    const rename = new Map([[foldName(alias.value, false, this.dialect), foldName(q[own].value, q[own].kind === "qident", this.dialect)]]);
    next = this.matchCondition(T, a.next + 2, own + 2, rename);
    if (next >= 0) return { end: this.endOf(next), repair: ins.fields ? 1 + (same ? 0 : q[own].value.length) : 0, alias: !same };
    return this.matchJoins(T, a.next + 2, own + 2, rename, w, ins.fields, same ? 0 : q[own].value.length);
  }

  /**
   * `user_roles ur ON u.id = ur.user_id JOIN roles r ON …` against the query's next joins: every join word, table and
   * condition the query's. `repair`: the characters its aliases need so far.
   */
  private matchJoins(T: Token[], i: number, at: number, rename: Map<string, string>, w: Word, fields: number, repair: number): Match | null {
    const q = this.st.tokens;
    let alias = repair > 0;
    for (;;) {
      // The condition up to the next join's words, in `T`.
      let end = i;
      while (end < T.length && !JOIN_WORDS.has(T[end].upper)) end++;
      const next = this.matchCondition(T.slice(i, end), 0, at, rename);
      if (next < 0) return null;
      if (end === T.length) return { end: this.endOf(next), repair: fields ? fields + repair : 0, alias };
      let t = end, k = next;
      while (T[t] && JOIN_WORDS.has(T[t].upper)) if (T[t++].upper !== q[k++]?.upper) return null;
      const a = this.chain(T, t), b = this.chain(q, k);
      const wanted = this.relation(b.parts, w);
      if (!wanted || this.relation(a.parts, w) !== wanted || T[a.next + 1]?.upper !== "ON") return null;
      const own = q[b.next]?.upper === "AS" ? b.next + 1 : b.next;
      if (q[own + 1]?.upper !== "ON") return null;
      if (!this.sameName(T[a.next], q[own])) { repair += q[own].value.length; alias = true; }
      rename.set(foldName(T[a.next].value, false, this.dialect), foldName(q[own].value, q[own].kind === "qident", this.dialect));
      i = a.next + 2; at = own + 2;
    }
  }

  /** `a.x = b.y AND …` in `T` from `i` against the query's from `at`, each pair in either order; the query's next token, or -1. */
  private matchCondition(T: Token[], i: number, at: number, rename: Map<string, string>): number {
    const read = (S: Token[], k: number, map: Map<string, string>): { pair: string; next: number } | null => {
      const side = (j: number) => {
        const c = this.chain(S, j);
        if (c.parts.length < 2) return null;
        const names = c.parts.map((p) => foldName(p.value, p.kind === "qident", this.dialect));
        const n = names.length - 2;
        names[n] = map.get(names[n]) ?? names[n];
        return { text: names.join("."), next: c.next };
      };
      const l = side(k);
      if (!l || !isSign(S[l.next], "=")) return null;
      const r = side(l.next + 1);
      return r ? { pair: [l.text, r.text].sort().join("="), next: r.next } : null;
    };
    const mine: string[] = [], theirs: string[] = [];
    let end = -1;
    for (;;) {
      const a = read(T, i, rename), b = read(this.st.tokens, at, new Map());
      if (!a || !b) return -1;
      mine.push(a.pair); theirs.push(b.pair); end = b.next;
      if (a.next === T.length) break;
      if (T[a.next].upper !== "AND" || this.st.tokens[b.next]?.upper !== "AND") return -1;
      i = a.next + 1; at = b.next + 1;
    }
    return mine.sort().join("&") === theirs.sort().join("&") ? end : -1;
  }

  // ---- wrong insertions ----

  /** Whether the row stands for what the query names at the word, whatever it inserts: the user would pick it. */
  intends(row: ListRow, w: Word): boolean {
    if (row.adds) return false; // a column of one table; which one is what match asks
    const q = this.st.tokens;
    if (w.kind === "keyword") {
      if (row.kind === "snippet") return this.oversized(this.lex(inserted(row).text), w);
      // `UNION ALL` offered for the ALL of a typed `UNION AL`: its words are the query's, the first ones typed already.
      if (row.kind !== "keyword") return false;
      const words = this.lex(row.label);
      for (let i = 1; i < words.length; i++) if (words.every((t, k) => q[w.at - i + k]?.upper === t.upper)) return true;
      return false;
    }
    const name = q[w.kind === "table" || w.kind === "joinTarget" ? this.chain(q, this.chainStart(w.at)).next - 1 : w.at];
    const label = this.lex(row.label);
    const last = label[label.length - 1];
    if (!last || !isWord(last) || last.value.toLowerCase() !== name.value.toLowerCase()) return false;
    switch (w.kind) {
      case "table": case "joinTarget": return OBJECT_KINDS.has(row.kind);
      case "function": return row.kind === "func" || row.kind === "proc";
      case "type": return row.kind === "type";
      case "column": case "qualifiedColumn": case "joinCondition": {
        if (row.kind !== "column") return false;
        if (label.length < 3) return true;
        // Another table's column of the same name is another column; one of a name that is no table is this one, misread.
        const s = findSource(w.level, label[label.length - 3], this.st);
        if (!s) return true;
        return isSign(q[w.at - 1], ".") ? findSource(w.level, q[w.at - 2], this.st) === s : !!columnSources(this.st, w.level, name)?.includes(s);
      }
      default: return false;
    }
  }

  /**
   * Why the statement cannot take the row's text at the word: a name in it stands for nothing there, or the grammar has
   * no place for it. Null when nothing is wrong with it (it may still not be what the query needs). `atEnd`: nothing of
   * the statement stands after the cursor.
   */
  problem(row: ListRow, w: Word, atEnd: boolean, at?: Typed): string | null {
    if (row.pickColumns || !row.insertText || row.replaceFrom !== undefined) return null;
    if (row.adds) return this.foreignProblem(row, row.adds.text, w) ?? (at ? this.misplaced(row, at) : null);
    const ins = inserted(row);
    const T = this.lex(ins.text);
    if (!T.length) return null;
    const slot = this.slot(w);
    const a = this.chain(T, 0);
    const word = row.kind === "keyword" ? T[0].upper : "";
    if (slot === "member") {
      const q = this.st.tokens[w.at - 2];
      if (findObject(this.schema, this.dialect, q, undefined, ["sequence"])) return null; // quote_seq.NEXTVAL
      if (row.kind === "keyword") return "a keyword after the dot";
      if (w.kind === "table" || w.kind === "joinTarget") return OBJECT_KINDS.has(row.kind) || joins(row, T, a.next) ? this.tableProblem(row, T, w, [...this.chain(this.st.tokens, this.chainStart(w.at)).parts.slice(0, (w.at - this.chainStart(w.at)) / 2), ...a.parts], a.next) : "not a table";
      if (row.kind !== "column") return null;
      const fields = this.dialect === "cql" ? fieldsOf(this.schema, this.st, w.level, q) : undefined;
      if (fields) return fields.includes(foldName(T[0].value, T[0].kind === "qident", this.dialect)) ? null : "no such field";
      const s = findSource(w.level, q, this.st) ?? (w.level && dmlTarget(w.level));
      const cols = s && columnsOf(s, this.st);
      return cols && !cols.includes(foldName(T[0].value, T[0].kind === "qident", this.dialect)) ? "no such column" : null;
    }
    if (slot === "statement") return row.kind === "keyword" || row.kind === "snippet" ? null : "a name where a statement starts";
    if (slot === "after") {
      const follow = this.st.tokens[w.at - 1].upper, next = following(follow, this.dialect);
      if (OBJECT_KINDS.has(row.kind) && LEFT_OUT[follow]?.includes(this.dialect)) return this.tableProblem(row, T, w, a.parts, a.next);
      if (next && !next.includes(T[0].upper) && !isSign(T[0], "(")) return `${follow} must be followed by ${next.join(" / ")}`;
      if (row.kind === "keyword") {
        if (T.length > 1 && T[0].upper === follow) return "the keyword's first word is typed already";
        return keywordProblem(this.st.tokens, w.at, T.map((t) => t.upper), this.dialect, this.wordAt.get(w.at - 1)?.kind === "name");
      }
      if (row.kind === "snippet") {
        const starts = T[0].upper;
        if (STATEMENTS.has(starts)) return this.dialect === "tsql" && atEnd && w.depth === 0 ? null : "a new statement without a ';' before it";
        return starts === "OVER" ? null : "an operand after an operand";
      }
      // A bare new name after a select item or a table is its alias, unless it has one.
      const last = this.wordAt.get(w.at - 1)?.kind;
      if (a.next === T.length && a.parts.length === 1 && ["select", "from"].includes(w.clause) && last !== "name" && (last !== "keyword" || ENDS_OPERAND.has(follow))) return null;
      return "an operand after an operand";
    }
    if (slot === "source") {
      if (row.kind === "keyword") return NO_OPERAND.has(word) && !(word === "FROM" && w.kind === "alias") ? "a clause word where a table goes" : null; // DELETE |FROM t
      if (row.kind === "schema") return isSchema(this.schema, this.dialect, T[0]) ? null : "no such schema";
      if (row.kind === "column" || row.kind === "alias" || row.kind === "func") return "not a table";
      if (row.kind === "snippet" && STATEMENTS.has(T[0].upper)) return "a statement where a table goes";
      return a.parts.length ? this.tableProblem(row, T, w, a.parts, a.next) : null;
    }
    // `FROM (|SELECT …`: a join may stand in the parentheses, except after LATERAL and APPLY.
    if (this.st.tokens[w.at].upper === "SELECT" && w.level.parent?.sources.some((s) => s.at === w.at - 1)) {
      const lateral = ["LATERAL", "APPLY"].includes(this.st.tokens[w.at - 2]?.upper);
      if (OBJECT_KINDS.has(row.kind)) return lateral ? "a table where a query goes" : this.tableProblem(row, T, w, a.parts, a.next);
      if (row.kind === "snippet" && !STATEMENTS.has(T[0].upper)) return "a table where a query goes";
    }
    // An expression, or a column of the written table (`columnName`).
    switch (row.kind) {
      case "keyword": return NO_OPERAND.has(word) && !(this.dialect === "cql" && word === "FROM" && this.st.tokens[w.at - 1]?.upper === "DELETE") ? "a clause word where a value goes" : slot === "columnName" ? "a keyword where a column goes" : null;
      case "column": return a.next === T.length ? this.columnProblem(a.parts, w, slot) : null;
      case "func": case "variable": case "parameter": return slot === "columnName" ? "not a column" : null;
      case "alias": case "table": case "view": case "cte": case "tableFunction": case "synonym": {
        if (slot === "columnName") return "not a column";
        if (this.dialect === "cql") return "a table where a value goes"; // no column is named with its table there
        return findSource(w.level, a.parts[a.parts.length - 1], this.st) ? null : "a table the statement does not read";
      }
      case "snippet":
        // A template's names are placeholders to type over; whether a statement goes there is all there is to ask.
        if (STATEMENTS.has(T[0].upper)) return this.st.tokens[w.at].upper === "SELECT" ? null : "a statement where a value goes";
        // `(all columns) = …`: a SET list's own template, after `price = |`.
        if (slot !== "columnName" && isSign(T[a.next], "=") && T.some((t) => isSign(t, ","))) return "assignments where a value goes";
        return w.clause === "set" && this.oversized(T, w) ? "a list of values where one value goes" : this.namesProblem(T, w);
      default: return null;
    }
  }

  private tableProblem(row: ListRow, T: Token[], w: Word, parts: Token[], next: number): string | null {
    if (!this.relation(parts, w)) return `no table ${parts.map((p) => p.value).join(".")}`;
    if (next >= T.length || isSign(T[next], "(")) return null;
    // `roles ON …`: joined by its own name.
    if (T[next].upper === "ON") return this.namesProblem(T.slice(next + 1), w, this.joinedNames(T));
    const start = this.chainStart(w.at);
    const verb = this.st.tokens[start - 1]?.upper, before = this.st.tokens[start - 2]?.upper;
    // SQL Server, SQLite (which wants AS) and ClickHouse take no bare alias after DELETE FROM; no engine's INSERT INTO does.
    const noAlias = this.dialect === "cql" || (verb === "INTO" && before !== "MERGE") || verb === "INSERT" || (verb === "DELETE" && this.dialect === "tsql") || (verb === "FROM" && before === "DELETE" && ["tsql", "sqlite", "clickHouse"].includes(this.dialect));
    if (noAlias) return "an alias where the statement takes none";
    const alias = foldName(T[next].value, T[next].kind === "qident", this.dialect);
    const taken = w.level.sources.some((s) => s.at < start && foldName(s.alias ?? s.name ?? "", !!s.aliasQuoted, this.dialect) === alias);
    if (taken) return `the alias ${T[next].value} is taken`;
    return row.kind === "snippet" || T.length > next + 1 ? this.namesProblem(T.slice(next + 1), w, this.joinedNames(T)) : null;
  }

  /** The names the tables a row joins go by: each alias, else the table's own. */
  private joinedNames(T: Token[]): Set<string> {
    const out = new Set<string>();
    for (let i = 0; i < T.length; i++) {
      if (i > 0 && T[i - 1].upper !== "JOIN") continue;
      const c = this.chain(T, i);
      const name = T[c.next] && T[c.next].upper !== "ON" ? T[c.next] : c.parts[c.parts.length - 1];
      if (name) out.add(foldName(name.value, name.kind === "qident", this.dialect));
    }
    return out;
  }

  /** The first `a.b` in the text whose `a` names no source, or whose `b` is not its column. */
  private namesProblem(T: Token[], w: Word, own: ReadonlySet<string> = new Set()): string | null {
    for (let i = 0; i < T.length; i++) {
      if (!isWord(T[i])) continue;
      const c = this.chain(T, i);
      if (c.parts.length >= 2) {
        const q = c.parts[c.parts.length - 2];
        // (A second join's table is named with its schema, `JOIN hr.roles r`: no column.)
        if (T[i - 1]?.upper !== "JOIN" && !own.has(foldName(q.value, q.kind === "qident", this.dialect))) {
          const why = this.columnProblem(c.parts, w, "operand");
          if (why) return why;
        }
      }
      i = c.next - 1;
    }
    return null;
  }

  private columnProblem(parts: Token[], w: Word, slot: string): string | null {
    const name = parts[parts.length - 1];
    if (parts.length > 1) {
      if (slot === "columnName" && w.clause !== "set") return "a qualified name in a column list";
      const q = parts[parts.length - 2];
      const s = findSource(w.level, q, this.st) ?? (PSEUDO.has(q.value.toLowerCase()) ? dmlTarget(w.level) : undefined);
      if (!s) return `no source ${parts[parts.length - 2].value}`;
      const cols = columnsOf(s, this.st);
      return cols && !cols.includes(foldName(name.value, name.kind === "qident", this.dialect)) ? `no column ${parts[parts.length - 2].value}.${name.value}` : null;
    }
    const want = foldName(name.value, name.kind === "qident", this.dialect);
    if (slot === "columnName") {
      const target = dmlTarget(w.level);
      const cols = target && columnsOf(target, this.st);
      if (cols && !cols.includes(want)) return `no column ${name.value} in the written table`;
      return w.clause === "set" && ["partition", "clustering"].includes(this.keyRole(target, want) ?? "") ? `SET cannot change ${name.value}, a part of the key` : null;
    }
    const hits = columnSources(this.st, w.level, name);
    // A table the statement reads only later (`UPDATE t SET a = | … FROM u`) does not make the name ambiguous yet.
    if (hits && hits.length > 1 && hits.filter((h) => h.at < w.at).length !== 1) return `the column ${name.value} is ambiguous`;
    if (hits && !hits.length) {
      if (!selectNames(this.st, w.level).includes(want)) return `no column ${name.value}`;
      if (!aliasAllowed(this.dialect, w.clause)) return `the select list's name ${name.value} cannot be read here`;
    }
    if (this.dialect === "cql" && w.clause === "orderBy" && hits?.length && this.keyRole(hits[0], want) !== "clustering") return `ORDER BY takes clustering columns, not ${name.value}`;
    return null;
  }

  /** Cassandra: the part a column has in its table's key. */
  private keyRole(s: Source | undefined, column: string) {
    return this.dialect === "cql" ? s?.object?.columns?.find((c) => foldName(c.name, true, "cql") === column)?.keyRole : undefined;
  }

  /** What the grammar takes at the word, read from the query itself. */
  slot(w: Word): "statement" | "source" | "member" | "columnName" | "operand" | "after" {
    const q = this.st.tokens, p = q[w.at - 1];
    if (!p || isSign(p, ";") || ["BEGIN", "LOOP"].includes(p.upper) || (q[w.at].upper === "SELECT" && !isSign(p, "("))) return "statement";
    if (isSign(p, "(") && q[w.at - 2]?.upper === "AS" && STATEMENTS.has(q[w.at].upper)) return "statement"; // a CTE's body
    if (this.dialect === "cql" && w.kind === "keyword" && ["INSERT", "UPDATE", "DELETE", "APPLY"].includes(q[w.at].upper)) return "statement"; // a batch's writes need no ';'
    if (isSign(p, ".")) return "member";
    // `OVER (|`, `WINDOW w AS (|`: PARTITION BY, ORDER BY or a frame, never a value.
    if (isSign(p, "(") && (q[w.at - 2]?.upper === "OVER" || (q[w.at - 2]?.upper === "AS" && q[w.at - 4]?.upper === "WINDOW"))) return "after";
    if (w.kind === "table" || w.kind === "joinTarget" || q[w.at].upper === "LATERAL") return "source";
    // A table function, or the alias an UPDATE / DELETE names before its FROM.
    if (w.kind === "function" && w.level.sources.some((s) => s.at === w.at)) return "source";
    if (w.kind === "alias" && (p.upper === "UPDATE" || p.upper === "DELETE")) return "source";
    if (["insertColumns", "conflict"].includes(w.clause) && w.kind === "column") return "columnName";
    if (w.clause === "set" && (w.kind === "column" || w.kind === "alias") && (p.upper === "SET" || isSign(p, ","))) return "columnName";
    if (w.kind !== "keyword" && w.kind !== "type") return "operand";
    if (w.kind === "type") return "operand";
    // A keyword: after an operand, or at the start of one (NOT, CASE, NULL, DISTINCT, SELECT …).
    if (isSign(p, "*")) return isSign(q[w.at - 2], ".") || isSign(q[w.at - 2], ",") || ["SELECT", "DISTINCT"].includes(q[w.at - 2]?.upper ?? "") ? "after" : "operand";
    if (p.kind === "operator" || isSign(p, "(") || isSign(p, ",")) return "operand";
    if (p.upper === "IS" && this.dialect === "sqlite") return "operand"; // compares any two values
    return isWord(p) && this.wordAt.get(w.at - 1)?.kind === "keyword" && STARTS_OPERAND.has(p.upper) ? "operand" : "after";
  }
}

/** Engines that read a select-list name outside ORDER BY, and where. */
function aliasAllowed(dialect: Dialect, clause: string): boolean {
  if (dialect === "cql") return false;
  if (clause === "orderBy") return true;
  switch (dialect) {
    case "duckDb": case "clickHouse": case "sqlite": return true;
    case "mySql": return clause === "groupBy" || clause === "having";
    case "pg": case "cockroachDb": return clause === "groupBy";
    default: return false; // SQL Server; Oracle (GROUP BY alias since 23ai only)
  }
}

/** Engines that take the table right after the verb, without its INTO or FROM (MySQL's `DELETE t FROM t …`). */
const LEFT_OUT: Readonly<Record<string, readonly Dialect[]>> = { INSERT: ["tsql", "mySql"], MERGE: ["tsql"], DELETE: ["tsql", "mySql", "oracle"] };
const STATEMENTS = new Set(["INSERT", "UPDATE", "DELETE", "SELECT", "ALTER", "EXEC", "CALL"]);
const STARTS_OPERAND = new Set("SELECT DISTINCT ALL WHERE PREWHERE AND OR NOT ON BY HAVING QUALIFY WHEN THEN ELSE CASE SET RETURNING LIKE IN BETWEEN PRIOR VALUES".split(" "));
/** Keywords no table and no value starts with. */
const NO_OPERAND = new Set(`FROM WHERE GROUP ORDER HAVING AND OR IS IN LIKE BETWEEN ASC DESC LIMIT OFFSET ON JOIN LEFT RIGHT INNER FULL CROSS OUTER SET THEN
  ELSE WHEN END AS UNION INTERSECT EXCEPT MINUS USING RETURNING QUALIFY WINDOW FETCH`.split(/\s+/));
