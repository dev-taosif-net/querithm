// Tier-1 completion (§9 context table). Synchronous, from the cached SchemaIndex; never throws.
import type { CompletionKind, Dialect, Engine, ObjectKind, SnapColumn, SnapObject } from "../../ipc/contract";
import type { AddedTable, CompletionRequest, CompletionResult, CursorContext, RowCells, RowInfo, SchemaIndex, TableInScope, Tier1Item } from "./types";
import { isPunct, lastStartingBefore, neverAlias, scan } from "./scanner";
import { betweenRows, joinReach, joinRows, joinWords, onAnswer, onPlace, onReach, wantedNames, writtenPairs, type OnSource } from "./joins";
import { joinGraph } from "./joinGraph";
import { countsRows, joinSides, placeFor, valueStarts } from "./addPlace";
import { levelNames } from "./levelNames";
import { bareColumns, FOREIGN_LETTERS, foreignColumns, LEAD_LETTERS, type ForeignColumn, type ForeignPlace, type LevelSource, namedTables, plainAlias, startsCommonWord } from "./columnFirst";
import { columnKey, cteReadable, ownColumns, queryColumns, type SourceColumn, type SourceEnv } from "./joinSources";
import { operandBefore, usesOf, type Postfix } from "./postfix";
import { findObject, fkLookup, fkReference, isDefaultSchema, reachedUnqualified, objectPath, sameSchema, databasesNamed, scopeNames, synonymTarget, tableOf, type TableHit } from "./schemaIndex";
import { columnLines, columnsTable, commentLine, mdCode, mdText, notRead, objectExtras, objectHeader } from "../hoverMarkdown";
import { bestNames, NAME_INDEX_MIN, objectsOfKind, typoHits, type NameSlot } from "./nameIndex";
import { bestMatch, keyRank, MATCH_NONE, MATCH_PREFIX, MATCH_SUBSTRING, MATCH_TYPO, matchRankLower, sortText, wordRank } from "./rank";
import { oneTypo, TYPO_MIN, typoOfWord } from "./typo";
import { isBuiltin, startsWord } from "./recognise";
import { suggestAlias } from "./alias";
import { ansiQuotesNow, firstEndingAfter, getStream, withLexOptions, type Token } from "./lexer";
import {
  afterCallKeywords, afterReferenceKeywords, argValueKeywords, builtinFunctions, clauseKeywords, dataTypes, declareKeywords,
  bareValues, execArgsKeywords, hasBooleans, niladicFunctions, queryTailKeywords, quotedAs, reservedWords, statementStartKeywords, tableContextKeywords, valuesKeywords,
} from "./keywords";
import { columnCount, detailsPending } from "../../ipc/snapObject";
import { DIALECTS, databaseIsSchema, foldIdentifier, hasFields, knownDialect, nameKey, pgFamily } from "../../engines";
import type { Special } from "./breadth";
import { aggregatesQuantity, argumentFamily, fits, isOfRows, typeFamily, type Family } from "./typeFamily";
import { AFTER_ROWS, endsList, followRank, goesOn, isWritten, isLeftOut, itemFit, keywordFit, missingWords, type Fit } from "./follow";
import type { Word } from "./wordLists";
import { ORACLE_SEQUENCE_COLUMNS } from "./wordLists";
import { cqlBuiltins, CQL_SELECTION_ONLY, hasVectors } from "./cqlBuiltins";
import { columnGroup, comparingWords, coreType, indexedColumns, type SinglePlace } from "./singleTable";
import { keyRoleText } from "../../explorer/keyRole";

const MAX_ITEMS = 500;

/**
 * A name from the source text that may have been written without delimiters (letters, digits, _, $, #, and a T-SQL
 * `#temp` / `@tableVar` start). Tested on one identifier's value, never on SQL text.
 */
const SOURCE_NAME = /^[\p{L}_#@][\p{L}\p{N}_$#@]*$/u;

/** Keywords that can be the last word of a statement (`... IS NULL`, `ORDER BY x DESC`, `CASE ... END`). */
/** Qualifiers that name the row a DML statement writes (lower case). Oracle and MySQL have none outside triggers. */
const PSEUDO_TABLES: Record<Dialect, Set<string>> = pgFamily({
  tsql: new Set(["inserted", "deleted"]),
  pg: new Set(["excluded"]),
  sqlite: new Set(["excluded"]),
  duckDb: new Set(["excluded"]),
  mySql: new Set(),
  oracle: new Set(),
  clickHouse: new Set(),
  cql: new Set(),
});

const STATEMENT_END_WORDS =new Set(["NULL", "TRUE", "FALSE", "END", "ASC", "DESC", "DEFAULT", "ONLY", "CURRENT_TIMESTAMP", "CURRENT_DATE", "CURRENT_USER"]);

/** T-SQL words the lexer reads as names after which a name follows (`MERGE t USING s`, `CROSS APPLY f`). */
const TSQL_NAME_FOLLOWS = new Set(["USING", "APPLY", "TYPE", "SYNONYM", "SEQUENCE", "AGGREGATE", "QUEUE", "SERVICE", "CONTRACT", "ASSEMBLY", "OFFSETS", "REMOTE"]);

interface Cand {
  label: string;
  /** Shown instead of the label (Tier1Item.display). */
  display?: string;
  /** Built from a snapshot object (Tier1Item.schemaObject). */
  schemaObject?: boolean;
  kind: CompletionKind;
  detail?: string;
  /** Tier1Item.cells. */
  cells?: RowCells;
  insertText?: string;
  isSnippet?: boolean;
  /**
   * A table in scope by its alias or name, beside its columns (expression()): typed whole it is there already and says no
   * more. Set only where the item is made: the clause is no proof, GRANT's `ON orders` reads as a select list.
   */
  source?: boolean;
  /** Tier1Item.adds. */
  adds?: AddedTable;
  /** Tier1Item.replaceFrom. */
  replaceFrom?: number;
  /** Tier1Item.action. */
  action?: "pickColumns";
  filterText?: string;
  documentation?: string;
  /**
   * Documentation built only for the items the list keeps (MAX_ITEMS): an object's column table costs more than the
   * rest of its item, and FROM on a large schema has thousands of candidates.
   */
  doc?: () => string;
  /** The same for an object of a large schema, whose details are read first (SchemaIndex.details). */
  later?: () => Promise<string>;
  /** The index `obj` belongs to where that is another database's. */
  idx?: SchemaIndex;
  group: number;
  /** A primary-key column of a table in scope: first among its group's columns (rank.ts RankKey.pk). */
  pk?: boolean;
  order?: number;
  /** Strings the prefix is matched against (default: [label]). */
  match?: string[];
  /** Lowercase keys looked up in `usage` (default: [label]). */
  usageKeys?: string[];
  /** Alias appended to insertText (auto-alias). */
  alias?: string;
  /**
   * The name an auto-alias is generated from, once the item is kept (finalize): generating one for each of 5,000
   * FROM candidates cost about 3 ms a keystroke (2026-11-25 profile), for the 500 the list keeps.
   */
  aliasFor?: string;
  /**
   * The snapshot object an object item stands for (objectCand). Ranked on its label and names alone; its detail,
   * insert text and documentation are made in finalize for the items the list keeps (fillObject). Each object gives one
   * candidate per list, so it is never de-duplicated.
   */
  obj?: SnapObject;
  /** `obj` is named without its schema (a schema was typed before it). */
  bare?: boolean;
  /** A column's key (colKey) after its qualifier, where the label does not give it: one the statement writes unquoted. */
  key?: string;
  /** The match rank, when the loop that made the candidate computed it already. */
  m?: number;
  /** Starts another statement: below what continues this one, for the same match (follow.ts followRank). */
  next?: boolean;
  /** A keyword that belongs above the objects here. */
  lead?: boolean;
  /** How it suits the place (follow.ts); without it, as its kind does. */
  fit?: Fit;
}

/** A ranked candidate: the sortText fields as numbers (k1, k2) and the lower-case label that breaks their ties. */
interface Scored { c: Cand; k1: number; k2: number; low: string; tier: number; m: number; u: number; rest: number; exact: boolean }

/**
 * Lower-case forms of an object's name and `schema.name`, kept per snapshot object (an indexed snapshot never changes:
 * a refresh builds new objects). Ranking and usage look them up for every object on every keystroke.
 */
const OBJ_KEYS = new WeakMap<SnapObject, { name: string; qualified: string }>();
function objKeys(o: SnapObject): { name: string; qualified: string } {
  let k = OBJ_KEYS.get(o);
  if (!k) {
    k = { name: o.name.toLowerCase(), qualified: `${o.schema}.${o.name}`.toLowerCase() };
    OBJ_KEYS.set(o, k);
  }
  return k;
}

/**
 * The candidates of the schema's scalar functions, made once: an expression slot lists every one for each key typed, and
 * a schema with 2,000 of them spent 8 ms a key writing their calls again (§14 #4f).
 */
const FUNCTION_CANDS = new WeakMap<SnapObject, { ids: SchemaIndex["byId"]; bare: boolean; dialect: Dialect; params: SnapObject["params"]; cand: Omit<Cand, "group"> }>();

/**
 * Items whose documentation finalize builds: the visible rows and a margin. The rest carry it as a thunk that the
 * provider's resolveCompletionItem runs when Monaco shows that item's details (completion audit 2026-11-25, H9).
 */
const EAGER_DOCS = 50;

/** A column item's details pane (its one-row table), built only when finalize or Monaco asks for it. */
const columnDoc = (qualified: string, col: SnapColumn, references: string | undefined) => () => columnLines(qualified, col, references).join("\n\n");

/**
 * Whether a name needs delimiters, per dialect: depends on the name and the dialect only, and is asked for every
 * candidate on every keystroke (about 1.3 ms of a `FROM |` on 5,000 tables, 2026-11-25 profile). Bounded: cleared at 50,000.
 */
const QUOTE_MEMO: Partial<Record<Dialect, Map<string, boolean>>> = {};

/** A column; `fromSource`: named in the statement text (a CTE or derived table), `quoted` there (TableInScope.quotedColumns). */
/** The column on the other side of a comparison or an assignment, as a table in scope has it. */
interface OtherColumn extends ShownColumn { t: TableInScope; name: string; col?: SnapColumn }
/** A column of a table in scope: its type, and the table column it is or (a CTE's, a derived table's) shows as it is. */
interface ShownColumn { type?: string; obj?: SnapObject; idx?: SchemaIndex; column?: string }

interface TableColumns { cols: ColInfo[]; display: string; obj?: SnapObject; idx?: SchemaIndex }

interface ColInfo { name: string; col?: SnapColumn; fromSource?: boolean; quoted?: boolean }

const SEQUENCE_KINDS = new Set<ObjectKind>(["sequence"]);

const KIND_SETS = {
  from: new Set<ObjectKind>(["table", "view", "tvf", "synonym"]),
  dml: new Set<ObjectKind>(["table", "view", "synonym"]),
  procs: new Set<ObjectKind>(["proc"]),
  callable: new Set<ObjectKind>(["proc", "func"]),
  type: new Set<ObjectKind>(["type"]),
};

/** What a place of a one-table statement takes (SinglePlace.tables, objects). */
const SINGLE_KINDS = {
  read: new Set<ObjectKind>(["table", "view"]), write: new Set<ObjectKind>(["table"]),
  view: new Set<ObjectKind>(["view"]), type: KIND_SETS.type, func: new Set<ObjectKind>(["func"]),
};
/** ALLOW FILTERING makes every node read the whole table: behind everything else, and it says so. */
const FILTERING = "ALLOW FILTERING";
const FILTERING_DOC = "The server reads every row of the table and throws away those that do not match. It can be very slow on a large table.";

/** FROM and DML slots list tables and views first, then the rest. */
const relationGroup = (o: SnapObject): number => (o.kind === "table" || o.kind === "view" ? 2 : 3);
/**
 * Rank groups of an expression slot where a value is compared with a column (Builder.comparedGroup), in order: the columns
 * that fit, then the tables' names, variables and parameters, functions, the columns less likely meant. Keywords are 8.
 */
const COMPARED = { partner: 0, sameName: 1, fits: 2, unsure: 3, alias: 3, variables: 4, functions: 5, own: 5, misfit: 7 } as const;

/**
 * A function that gains nothing by being the whole word typed in an expression (both tiers), since it cannot stand there. It
 * ranks among what the word starts.
 */
export function cannotStand(label: string, ctx: Pick<CursorContext, "clause" | "atSetTarget">, dialect: Dialect): boolean {
  return ctx.atSetTarget === true || (NO_AGGREGATE.has(ctx.clause) && isOfRows(label.toUpperCase(), dialect));
}
/** The group of an alias or a table's name typed whole: below every column and function the word starts. */
export const IDLE = 7;
/** Bare values (`current_user`, TRUE): first when typed whole, else after the keywords, the likelier end of `se|`. */
const VALUE_GROUP = 9;
/** Clauses read row by row: an aggregate or a window function has no place in them. */
const NO_AGGREGATE = new Set(["where", "on", "groupBy", "set"]);

/** The group of what the queries around the cursor's own give (C5): below its tables, their names and the variables. */
const OUTER = 5;

const OBJECT_CLAUSES = new Set(["from", "join", "update", "insertInto", "delete", "exec", "insertColumns", "use"]);

export function emptyResultContext(offset: number): CursorContext {
  return {
    clause: "unknown", statementStart: offset, statementEnd: offset, tablesInScope: [], ctes: [], variables: [],
    prefix: "", prefixStart: offset, inStringOrComment: false,
  };
}


interface CompletionRules {
  /** Names inserted without delimiters (a T-SQL `@parameter` too); a reserved word is always delimited. */
  plainName: RegExp;
  /** Scalar functions are inserted schema-qualified (T-SQL calls a scalar UDF only by its two-part name). */
  qualifyScalarFunctions: boolean;
  /** The procedure-call statement template; null without stored procedures (SQLite). */
  call: { label: string; insertText: string; filter: string; match: string[] } | null;
  /**
   * Named arguments: `name => value` (PostgreSQL), `@name = value [OUTPUT]` (T-SQL), or none, where arguments are
   * positional only (MySQL; SQLite has no procedures) and no parameter names are offered.
   */
  namedArguments: "arrow" | "assign" | null;
}

const RULES: Record<Dialect, CompletionRules> = pgFamily({
  tsql: {
    plainName: /^[A-Za-z_#@][A-Za-z0-9_@#$]*$/,
    qualifyScalarFunctions: true,
    call: { label: "EXEC …", insertText: "EXEC ${1:procedure_name} $0", filter: "EXEC", match: ["EXEC", "EXECUTE"] },
    namedArguments: "assign",
  },
  pg: {
    plainName: DIALECTS.pg.regularIdentifier,
    qualifyScalarFunctions: false,
    call: { label: "CALL …", insertText: "CALL ${1:procedure_name}($0)", filter: "CALL", match: ["CALL"] },
    namedArguments: "arrow",
  },
  sqlite: {
    plainName: DIALECTS.sqlite.regularIdentifier,
    qualifyScalarFunctions: false,
    call: null,
    namedArguments: null,
  },
  mySql: {
    // User variables (`@x`, `@@x`) are inserted as written.
    plainName: /^@{0,2}[A-Za-z_$][A-Za-z0-9_$]*$/,
    qualifyScalarFunctions: false,
    call: { label: "CALL …", insertText: "CALL ${1:procedure_name}($0)", filter: "CALL", match: ["CALL"] },
    namedArguments: null,
  },
  duckDb: {
    plainName: DIALECTS.duckDb.regularIdentifier,
    qualifyScalarFunctions: false,
    // No stored procedures (macros are functions); CALL runs table functions.
    call: null,
    namedArguments: null,
  },
  // Phase D4 placeholder (hidden engine): no procedure call snippet until S06; PL/SQL names arguments with =>.
  oracle: {
    plainName: DIALECTS.oracle.regularIdentifier,
    qualifyScalarFunctions: false,
    call: null,
    namedArguments: "arrow",
  },
  // Phase D8: no CALL and no named arguments.
  cql: {
    plainName: DIALECTS.cql.regularIdentifier,
    qualifyScalarFunctions: false,
    call: null,
    namedArguments: null,
  },
  // Phase D5: no stored procedures; arguments are positional.
  clickHouse: {
    plainName: DIALECTS.clickHouse.regularIdentifier,
    qualifyScalarFunctions: false,
    call: null,
    namedArguments: null,
  },
});
/**
 * Tier-1 completion items for the cursor in `req` (§9). Never throws. MySQL under the server's ANSI_QUOTES (the schema's
 * `ansiQuotes`) lexes `"…"` as a name throughout (lexer.ts withLexOptions); every other case lexes as before.
 */
export function complete(req: CompletionRequest): CompletionResult {
  return req?.schema?.ansiQuotes ? withLexOptions({ ansiQuotes: true }, () => completeLexed(req)) : completeLexed(req);
}

function completeLexed(req: CompletionRequest): CompletionResult {
  const dialect: Dialect = knownDialect(req?.dialect);
  const text = typeof req?.text === "string" ? req.text : "";
  const offset = Math.max(0, Math.min(Number.isFinite(req?.offset) ? req.offset : 0, text.length));
  // Without tokens the cursor would stand at the start of a statement, where SQL's first words are offered.
  if (DIALECTS[dialect].commandLines) return { context: emptyResultContext(offset), items: [] };
  let ctx: CursorContext;
  try {
    ctx = scan(text, offset, dialect, req.schema);
  } catch {
    ctx = emptyResultContext(offset);
  }
  // Inside or right after a number (`> 1.|`) no list opens (audit H8), so none is built.
  if (ctx.inStringOrComment || ctx.inNumber) return { context: ctx, items: [] };
  let items: Tier1Item[] = [];
  let unread: string[] = [];
  let postfix: Postfix | undefined;
  let pending: CompletionResult["pending"];
  let partial: CompletionResult["partial"];
  let typos = false;
  let rightWord = false;
  let searching = false;
  try {
    // Inside a PostgreSQL AS / DO $$ body the scanner read the body's own tokens (scanBody); so does the builder, whose
    // checks (an opened quote, a free alias slot, a statement starting at the prefix) found the body as one string token
    // of the outer text (code audit 2026-11-26, M15).
    const region = ctx.body ? { text: ctx.body.text, offset: offset - ctx.body.base, base: ctx.body.base } : { text, offset, base: 0 };
    const columns = new Map<TableInScope, TableColumns>();
    const aliases = req.autoAlias !== false && !DIALECTS[dialect].singleTableQueries;
    const build = (typo: boolean): Builder => new Builder(ctx, req.schema ?? null, dialect, region, req.usage, aliases, req.rowCounts, req.aliasMask ?? "", req.otherDatabase ?? req.schema?.otherDatabase, req.engine, typo,
      typo || req.foreignColumns === false ? "no" : req.manual ? "atOnce" : "letters", columns);
    const builder = build(false);
    if (req.schema?.namesDatabases) req.schema.namesDatabases(databasesNamed(req.schema, ctx.tablesInScope));
    postfix = builder.postfix(region.text, region.base);
    items = ctx.afterOperand ? [] : builder.build();
    unread = [...builder.unread];
    pending = builder.pending();
    partial = builder.partial;
    searching = builder.searching;
    // Nothing matches the word as it stands: the names one typo away (typo.ts), unless it may well be right. Guesses at
    // other tables' columns (foreignItems) match nothing here: they stay, below those names and never first with them.
    const real = items.some((i) => !i.adds);
    // The first row is no guess where the word is in the name of a column of the query (`stat` in order_status).
    if (items.some((i) => i.adds?.leads) && items.some((i) => i.kind === "column" && !i.adds)) {
      items = [...items.filter((i) => !i.adds), ...items.filter((i) => i.adds).map((i) => ({ ...i, adds: { ...i.adds!, leads: false } }))];
    }
    rightWord = !real && ctx.prefix.length >= TYPO_MIN && mayBeRight(ctx, region.text, region.base, dialect);
    if (!real && !ctx.afterOperand && ctx.prefix.length >= TYPO_MIN && !rightWord) {
      const close = build(true).build();
      typos = close.length > 0;
      if (typos) items = [...close, ...items.map((i) => ({ ...i, adds: { ...i.adds!, leads: false } }))];
    }
  } catch {
    items = [];
    delete ctx.special; // a slot that failed to build leaves the sidecar's answer and the snippets in place
  }
  return { context: ctx, items, ...(typos ? { typos } : {}), ...(rightWord ? { rightWord } : {}), ...(unread.length ? { unread } : {}), ...(pending?.length ? { pending } : {}), ...(partial ? { partial } : {}), ...(searching ? { searching } : {}), ...(postfix ? { postfix } : {}) };
}

/**
 * A word no list item matches that is no typo for all we know: the language has it, the statement writes it elsewhere, or it
 * stands in a select list whose FROM is still to come, so that its names are not known yet.
 */
function mayBeRight(ctx: CursorContext, text: string, base: number, dialect: Dialect): boolean {
  if (startsWord(ctx.prefix, dialect)) return true;
  if (ctx.clause === "select" && ctx.qualifier === undefined && !ctx.tablesInScope.some((t) => (t.offset ?? 0) > ctx.prefixStart)) return true;
  const T = getStream(text, dialect).code, word = ctx.prefix.toLowerCase(), end = ctx.statementEnd - base, own = ctx.prefixStart - base;
  for (let i = Math.max(0, lastStartingBefore(T, ctx.statementStart - base)); i < T.length && T[i].start < end; i++) {
    if ((T[i].kind === "ident" || T[i].kind === "qident") && (own < T[i].start || own > T[i].end) && T[i].value.toLowerCase().startsWith(word)) return true;
  }
  return false;
}

/** Characters that open a quoted identifier per dialect (the lexer reads what follows as one name). */
const OPEN_QUOTES: Record<Dialect, string> = pgFamily({ tsql: '["', sqlite: '["`', mySql: "`", pg: '"', duckDb: '"', oracle: '"', clickHouse: '`"', cql: '"' });
const CLOSE_QUOTE: Record<string, string> = { "[": "]", '"': '"', "`": "`" };

/**
 * The opening quote just before the prefix (`[Ord|`, `"Ord|`, a backtick), or "" when the prefix is not quoted. The
 * character alone does not tell: right after `"orders"|` the quote before the cursor closes a name (a `"` or backtick
 * opens and closes alike), so the delimited name's token must start there.
 */
export function openQuoteAt(text: string, prefixStart: number, dialect: Dialect): string {
  return openQuoteToken(text, prefixStart, dialect) ? text[prefixStart - 1] : "";
}

/**
 * The delimited name opened just before the prefix (openQuoteAt), as the lexer reads it: `[Ord|]]x]` is one name up to
 * its last `]`, a doubled closing quote inside it included. Undefined when the prefix is not quoted.
 */
export function openQuoteToken(text: string, prefixStart: number, dialect: Dialect): Token | undefined {
  const c = prefixStart > 0 ? text[prefixStart - 1] : "";
  // MySQL under ANSI_QUOTES (lexer.ts withLexOptions): `"` opens a name there too.
  if (!c || !(OPEN_QUOTES[dialect].includes(c) || (c === '"' && ansiQuotesNow(dialect)))) return undefined;
  const T = getStream(text, dialect).code;
  const t = T[lastStartingBefore(T, prefixStart)];
  return t !== undefined && t.kind === "qident" && t.start === prefixStart - 1 ? t : undefined;
}

/**
 * The filter text the editor gives a tier-1 item: what was typed, then the item's own filter text. Monaco ranks by its
 * fuzzy score before sortText; the same score for every item keeps tier 1's ranking (providers.ts).
 */
export function monacoFilterText(typed: string, item: Pick<Tier1Item, "label" | "filterText">): string {
  return typed + (item.filterText ?? item.label);
}

/**
 * What the list shows right of an object's name (§9): its schema, then its kind unless it is a table (the icon says
 * so), then its columns and rows or what it returns: `sales · 42 cols · ~12k rows`, `sales · view · 8 cols`,
 * `dbo · function → int`. `withSchema` false where the list holds one schema only (the user typed `sales.`).
 */
export function objectDescription(o: SnapObject, rowCounts?: Map<number, RowInfo>, withSchema = true): string {
  return describe(o, o.returnType ? "" : sizeText(o, rowCounts), withSchema);
}

/** objectDescription with the size worked out already. */
function describe(o: SnapObject, size: string, withSchema: boolean): string {
  const k = o.kind === "table" ? "" : o.kind === "tvf" ? "table function" : o.kind === "func" ? "function" : o.kind === "proc" ? "procedure" : o.kind;
  let s = withSchema ? o.schema : "";
  if (k) s = s ? `${s} · ${k}` : k;
  if (o.returnType) return `${s} → ${o.returnType}`;
  if (size) s = s ? `${s} · ${size}` : size;
  return s || "table";
}

/**
 * An object's description and its list row cells (cellsOf) at once: its columns counted once (a large schema's
 * columns are read on demand, joins.test.ts counts each read).
 */
export function objectRow(o: SnapObject, rowCounts?: Map<number, RowInfo>, withSchema = true): { detail: string; cells?: RowCells } {
  const size = o.returnType ? "" : sizeText(o, rowCounts);
  return { detail: describe(o, size, withSchema), cells: cellsOf(o, size, withSchema) };
}

/** An object's size for its description: `42 cols · ~12k rows` (rows of a table whose rows were counted), or empty. */
function sizeText(o: SnapObject, rowCounts?: Map<number, RowInfo>): string {
  const n = o.kind === "table" || o.kind === "view" || o.kind === "synonym" ? columnCount(o) : 0;
  const cols = n ? (n === 1 ? "1 col" : `${n} cols`) : "";
  const rc = o.kind === "table" ? rowCounts?.get(o.id) : undefined;
  if (!rc) return cols;
  const rows = rc.rows == null ? "rows n/a" : `${rc.estimated ? "~" : ""}${formatRows(rc.rows)} ${rc.rows === 1 ? "row" : "rows"}`;
  return cols ? `${cols} · ${rows}` : rows;
}

/** The kind word of an object the list shows as a table row (RowCells.mid); functions and procedures keep one description. */
const ROW_KIND: Partial<Record<ObjectKind, string>> = { table: "table", view: "view", synonym: "synonym", tvf: "table function" };

/**
 * A table, view, synonym or table function as the list's table row: its kind beside the name, its schema and size (or
 * what it returns) at the right — objectDescription's text in two cells, with the word `table` the icon alone said
 * before (a screen reader does not hear the icon). Undefined for any other kind. `size`: sizeText's.
 */
function cellsOf(o: SnapObject, size: string, withSchema: boolean): RowCells | undefined {
  const mid = ROW_KIND[o.kind];
  if (!mid) return undefined;
  const schema = withSchema ? o.schema : "";
  if (o.returnType) return { mid, end: schema ? `${schema} → ${o.returnType}` : `→ ${o.returnType}` };
  return { mid, end: schema && size ? `${schema} · ${size}` : schema || size };
}

/** The snapshot object kind each object completion kind stands for. */
const ITEM_OBJECT_KIND: Partial<Record<CompletionKind, ObjectKind>> = {
  table: "table", view: "view", synonym: "synonym", tableFunction: "tvf", proc: "proc", func: "func", type: "type",
};

/**
 * The snapshot object a tier-2 item names, found by its label as tier 2 writes it — `schema.name`, or the bare name of
 * a default-schema object — and its kind; undefined for anything else (a delimited name, a temp table). A bare function
 * name is never looked up: it may be a built-in of the same name.
 */
export function objectForItem(idx: SchemaIndex, kind: CompletionKind, label: string): SnapObject | undefined {
  const want = ITEM_OBJECT_KIND[kind];
  if (!want) return undefined;
  const lower = label.toLowerCase();
  // Where the server tells names apart by case, the label's own spelling decides: `Orders` is not `orders`.
  const spelled = (text: string) => idx.nameMatch === "ignoreCase" || text === label;
  const q = idx.byQualified.get(lower);
  if (q) {
    if (q.kind === want && spelled(`${q.schema}.${q.name}`)) return q;
    // Another kind under the same schema.name (a function beside a table): the one of this item's kind, if any. Found by
    // the hit's own schema and name, never by splitting the label (a name may hold a dot; Gemini review 2026-12-08).
    return idx.byName.get(q.name.toLowerCase())?.find((o) => o.kind === want && o.schema.toLowerCase() === q.schema.toLowerCase() && spelled(`${o.schema}.${o.name}`));
  }
  if (want === "func") return undefined;
  return idx.byName.get(lower)?.find((o) => o.kind === want && isDefaultSchema(idx, o.schema) && spelled(o.name));
}

/** A row count for an item's description: `1234` → `1.2k`, `5600000` → `5.6M`. */
export function formatRows(n: number): string {
  for (const [v, u] of [[1e9, "B"], [1e6, "M"], [1e3, "k"]] as const) {
    if (n >= v) { const x = n / v; return `${x < 10 ? x.toFixed(1).replace(/\.0$/, "") : Math.round(x)}${u}`; }
  }
  return String(n);
}

/** The closing quote matching `open`. */
export function closeQuoteOf(open: string): string {
  return CLOSE_QUOTE[open] ?? "";
}

/** `name` delimited with the quote style the user opened (its closing character doubled inside). */
function quoteWith(open: string, name: string): string {
  const close = CLOSE_QUOTE[open];
  return `${open}${name.split(close).join(close + close)}${close}`;
}

const escSnippet = (s: string): string => s.replace(/[\\$}]/g, "\\$&");

/** PostgreSQL and CockroachDB keep no NOT NULL for a view's columns: their catalog says every one takes NULL, which is not known. */
export const knowsNull = (o: SnapObject | undefined, dialect: Dialect): boolean => !(o?.kind === "view" && (dialect === "pg" || dialect === "cockroachDb"));

/** A column's one-line description: type, nullability, key and generation flags, and the table an FK column references. */
export function columnDetail(c: SnapColumn, references?: string, nullKnown = true): string {
  const role = keyRoleText(c);
  if (role) return `${c.type} · ${role}`; // Cassandra: a column's part in the key says what matters of it
  let d = nullKnown ? `${c.type} ${c.nullable ? "NULL" : "NOT NULL"}` : c.type;
  if (c.pk) d += " PK";
  if (references) d += ` FK→${references}`;
  if (c.identity) d += " IDENTITY";
  if (c.computed) d += " COMPUTED";
  return d;
}

/**
 * A column's flags in its list row (RowCells.end), in the hover's words: `PK`, `not null` or `null`, `FK→Orders`,
 * `identity`, `computed`. A key says no `not null` (it holds none), which keeps the row short; `null` still shows (a
 * SQLite key may take one). Nothing about nulls where they are not known (knowsNull).
 */
export function columnFlags(c: SnapColumn, references?: string, nullKnown = true): string {
  // Strings joined as they come, no array: this runs for every column in scope on each key.
  const role = keyRoleText(c);
  if (role) return role;
  let s = c.pk ? "PK" : "";
  if (nullKnown && (c.nullable || !c.pk)) s = withFlag(s, c.nullable ? "null" : "not null");
  if (references) s = withFlag(s, `FK→${references}`);
  if (c.identity) s = withFlag(s, "identity");
  if (c.computed) s = withFlag(s, "computed");
  return s;
}

/** `s`, then ` · ` and `flag` (just `flag` when `s` is empty). */
const withFlag = (s: string, flag: string): string => (s ? `${s} · ${flag}` : flag);

/** A column's row cells: its type, then its flags and where it comes from (either may be empty). */
export function columnCells(type: string | undefined, flags: string, source = ""): RowCells {
  return { mid: type?.trim() ?? "", end: source ? withFlag(flags, source) : flags };
}

/**
 * Where a table's columns come from, beside each of them: `ebi: saas.empEmployeeBasicInfo`, `r: CTE recent`, the same words
 * as tier 2's (sidecar ColumnDetail; completion Phase 2 C5). `path`: the table as the schema names it.
 */
function sourceText(t: TableInScope, path: string): string {
  const name = t.isCte ? `CTE ${t.name}` : t.isDerived ? "derived table" : path;
  return t.alias !== undefined ? `${t.alias}: ${name}` : name;
}

/**
 * Completion audit Phase 1 item 8: a column's type, nullability and default as an end-of-line SQL comment for the expanded
 * INSERT / UPDATE forms (`-- int NOT NULL DEFAULT 0`). One line, and nothing that would close or escape the snippet.
 */
export function columnComment(c: SnapColumn): string {
  const role = keyRoleText(c);
  const parts = role ? [c.type, "·", role] : [c.type || "", c.nullable ? "NULL" : "NOT NULL"];
  if (c.pk && !role) parts.push("PK");
  if (c.default) parts.push(`DEFAULT ${c.default}`);
  const text = parts.filter(Boolean).join(" ").replace(/[\r\n\u0085\u2028\u2029]+/g, " ");
  return `-- ${text.length > 80 ? `${text.slice(0, 79)}…` : text}`;
}

/** `schema.table.column` (or `schema.table`, no referenced column known) → `table`, short enough for the list. */
function refName(fk: string | undefined): string | undefined {
  if (!fk) return undefined;
  const parts = fk.split(".");
  return parts.length >= 3 ? parts[parts.length - 2] : parts.length === 2 ? parts[1] : fk;
}

/** Columns of the engine's built-in row sources (table functions the snapshot does not list). */
const BUILTIN_ROW_SOURCES: Partial<Record<Dialect, Record<string, string[] | "alias">>> = {
  sqlite: {
    pragma_table_info: ["cid", "name", "type", "notnull", "dflt_value", "pk"],
    pragma_table_xinfo: ["cid", "name", "type", "notnull", "dflt_value", "pk", "hidden"],
    pragma_index_list: ["seq", "name", "unique", "origin", "partial"],
    pragma_index_info: ["seqno", "cid", "name"],
    pragma_foreign_key_list: ["id", "seq", "table", "from", "to", "on_update", "on_delete", "match"],
    json_each: ["key", "value", "type", "atom", "id", "parent", "fullkey", "path"],
    json_tree: ["key", "value", "type", "atom", "id", "parent", "fullkey", "path"],
  },
  // A set-returning function with a table alias and no column list names its one column after the alias.
  pg: { generate_series: "alias", unnest: "alias", generate_subscripts: "alias", json_each: ["key", "value"], jsonb_each: ["key", "value"], json_each_text: ["key", "value"], jsonb_each_text: ["key", "value"] },
  duckDb: { generate_series: ["generate_series"], range: ["range"], unnest: "alias" },
  oracle: { dual: ["DUMMY"] },
  clickHouse: { numbers: ["number"], one: ["dummy"] },
};

function builtinRowSource(dialect: Dialect, t: TableInScope): string[] | undefined {
  // An own property only: a table named `constructor` or `__proto__` found Object.prototype's, and completion threw (H11).
  const map = BUILTIN_ROW_SOURCES[dialect], key = t.name.toLowerCase();
  const spec = map && Object.hasOwn(map, key) ? map[key] : undefined;
  if (spec === undefined) return undefined;
  if (spec === "alias") return [t.alias ?? t.name];
  return spec;
}

/** The one key column of a table with a single-column primary key. */
function singleKey(o: SnapObject): string | undefined {
  const pks = (o.columns ?? []).filter((c) => c.pk);
  return pks.length === 1 ? pks[0].name : undefined;
}

class Builder {
  private readonly cands: Cand[] = [];
  /** The list is an expression's (expression()). */
  private ofRows = false;
  /**
   * The user typed an opening quote before the prefix: names are inserted fully delimited in that style, and the
   * replace range (providers.ts) starts at the quote.
   */
  private readonly openQuote: string;
  /** A name is written into the quote opened before it; off while a row's other names are written (foreignItems). */
  private typedOpenQuote: boolean;
  private readonly reserved: Set<string>;
  /** The typed word in lower case, for matching thousands of names without lower-casing it again (objectMatch). */
  private readonly prefixLower: string;
  /** Other databases whose columns or tables this list wants and whose schema is not read yet (CompletionResult.unread). */
  readonly unread = new Set<string>();
  /** The objects of a large schema this list needs the details of, which are not read yet (CompletionResult.pending). */
  private readonly waiting = new Map<SnapObject, { idx: SchemaIndex; what: "columns" | "parameters" | "indexes" }>();
  /** Aliases to avoid for an auto-aliased FROM/JOIN reference; null when no alias is appended here. */
  private readonly aliasTaken: string[] | null;
  /** The statement may end before the prefix, so the prefix may start the next one (`FROM t emp\nsele`). */
  private readonly nextStatement: boolean;
  private otherColumn?: OtherColumn | null;
  /** partnersOf: per table id. */
  private partners?: Map<number, ReadonlySet<string>>;
  /** The qualifier names the row an upsert was to insert (`excluded.|`). */
  private proposedRow = false;
  /** How deep the cursor's own query is nested (the deepest table in scope). */
  private ownDepth?: number;
  /** That statement would start on the line the one before it ends on. */
  private sameLine = false;
  /** SQL Server: a blank line stands before the word. */
  private blankLine = false;
  private readonly region: { text: string; base: number };

  constructor(
    private readonly ctx: CursorContext,
    private readonly idx: SchemaIndex | null,
    private readonly dialect: Dialect,
    /** The text the cursor's code is in (a PostgreSQL body's own, at `base` in the document) and the cursor in it. */
    region: { text: string; offset: number; base: number },
    private readonly usage?: Map<string, number>,
    private readonly autoAlias = false,
    private readonly rowCounts?: Map<number, RowInfo>,
    private readonly aliasMask = "",
    private readonly otherDatabase?: SchemaIndex["otherDatabase"],
    private readonly engine?: Engine,
    /** List what is one typo away from the word instead of what it matches. */
    private readonly typo = false,
    /** Columns of tables the statement does not read (foreignItems). */
    private readonly foreign: "no" | "letters" | "atOnce" = "letters",
    private readonly columnsByTable = new Map<TableInScope, TableColumns>(),
  ) {
    this.region = region;
    const { text, base } = region;
    this.openQuote = openQuoteAt(text, ctx.prefixStart - base, dialect);
    this.typedOpenQuote = this.openQuote !== "";
    this.reserved = reservedWords(dialect);
    this.prefixLower = ctx.prefix.toLowerCase();
    this.aliasTaken = autoAlias && this.aliasSlotFree(text, region.offset)
      ? ctx.tablesInScope.flatMap((t) => (t.alias ? [t.alias, t.name] : [t.name]))
      : null;
    this.nextStatement = this.mayStartStatement(text, base);
    const f = ctx.follow;
    if (f && this.nextStatement && (!this.sameLine || this.dialect === "tsql")) f.nextStatement = true;
    // A bare name recognise.ts took for a column may be a word of the engine it does not know (`SELECT SQL_NO_CACHE |`).
    if (f?.certain && f.names!.length > 0) {
      const columns = this.columnsInScope();
      f.certain = f.names!.every((n) => columns.has(n.toLowerCase()));
    }
  }

  /** The names of every column of the tables in scope, lower case: made once for all the names asked about. */
  private columnsInScope(): ReadonlySet<string> {
    const out = new Set<string>();
    for (const t of this.ctx.tablesInScope) for (const c of this.columnsOf(t).cols) out.add(c.name.toLowerCase());
    return out;
  }

  /**
   * True when a new statement can begin at the prefix without ';' (both dialects split there, §9): paren depth 0 in
   * the current statement, the previous token can end a statement, and the user typed a prefix or started a new line.
   */
  private mayStartStatement(text: string, base: number): boolean {
    const { clause, slot, prefix } = this.ctx;
    const prefixStart = this.ctx.prefixStart - base, statementStart = this.ctx.statementStart - base;
    if (slot !== undefined && slot !== "afterReference") return false;
    if (clause === "update" || clause === "insertInto" || clause === "insertColumns") return false;
    if (/^[@:$]/.test(prefix)) return false;
    const T = getStream(text, this.dialect).code;
    let depth = 0;
    let prev: Token | undefined;
    // The statement's tokens only (found by binary search): a walk from the script's first token cost a 12,000-line
    // script's every token per keystroke (completion audit M16).
    for (let i = lastStartingBefore(T, statementStart) + 1; i < T.length; i++) {
      const t = T[i];
      if (t.start >= prefixStart) break;
      if (t.start < statementStart) continue;
      if (t.kind === "punct" && t.value === "(") depth++;
      else if (t.kind === "punct" && t.value === ")") depth = Math.max(0, depth - 1);
      else if (this.dialect === "cql" && t.kind === "operator") { // {'a': [1, 2] ⏎: the map is still open
        if (t.value === "{" || t.value === "[") depth++;
        else if (t.value === "}" || t.value === "]") depth = Math.max(0, depth - 1);
      }
      prev = t;
    }
    if (!prev || depth > 0) return false;
    const between = text.slice(prev.end, prefixStart);
    this.sameLine = !between.includes("\n");
    this.blankLine = this.dialect === "tsql" && between.split("\n").length > 2;
    if (!prefix && this.sameLine) return false;
    switch (prev.kind) {
      case "ident": case "qident": case "number": case "string": case "variable": case "param": return true;
      case "punct": return prev.value === ")";
      case "operator": return prev.value === "*" || (this.dialect === "cql" && (prev.value === "}" || prev.value === "]")); // {'k': v}, m['k']
      case "keyword": return STATEMENT_END_WORDS.has(prev.upper) || (this.dialect === "tsql" && (prev.upper === "ON" || prev.upper === "OFF") && clause !== "on"); // SET NOCOUNT ON
      default: return false;
    }
  }

  /** FROM/JOIN reference with nothing after the cursor that already continues it (an alias, AS, '.', '('). */
  private aliasSlotFree(text: string, offset: number): boolean {
    const { clause, slot } = this.ctx;
    if ((clause !== "from" && clause !== "join") || slot !== undefined || this.typedOpenQuote) return false;
    if (this.ctx.prefix.startsWith("@")) return false;
    const code = getStream(text, this.dialect).code;
    const next = code[firstEndingAfter(code, offset)];
    if (!next) return true;
    if (next.start < offset) return false; // cursor inside a word
    // A clause word the dialect does not reserve (Oracle's JOIN, LEFT, …) is lexed as a name, and is no alias (L10).
    if ((next.kind === "ident" && !neverAlias(next, this.dialect)) || next.kind === "qident") return false;
    if (next.kind === "keyword" && next.upper === "AS") return false;
    return !(next.kind === "punct" || next.kind === "operator") || (next.value !== "." && next.value !== "(");
  }

  /** Append a generated alias to a FROM/JOIN reference's insert text (generated in finalize, for the kept items only). */
  private withAlias(c: Cand, name: string): Cand {
    if (this.aliasTaken) c.aliasFor = name;
    return c;
  }

  build(): Tier1Item[] {
    const { clause, slot, qualifier } = this.ctx;
    if (this.ctx.single) return this.single(this.ctx.single);
    // An object slot after a qualifier that is no schema (`COMMENT ON COLUMN orders.|`, `DROP TABLE app.dbo.|`) is the
    // general model's: a table's columns, a database's schemas (review 2026-12-02). The slot is dropped, so tier 2 is asked.
    // Never inside a string (`nextval('orders.|')`): there the qualifier only names a schema, so nothing is listed.
    if (this.ctx.special?.kind === "objects" && qualifier !== undefined && !this.ctx.specialInText && this.schemaNamed(qualifier) === undefined) delete this.ctx.special;
    if (this.ctx.special) {
      this.special(this.ctx.special);
      return this.finalize(this.ctx.special.kind === "objects");
    }
    if (slot === "alias" || slot === "name") return [];
    let objectContext = OBJECT_CLAUSES.has(clause) && slot !== "afterReference";
    if (qualifier !== undefined) {
      this.qualified(qualifier);
      // `SELECT c.full|`: a table the statement does not name yet.
      if (!this.cands.length) this.foreignItems(qualifier);
      objectContext = true;
    } else {
      // What can follow comes first; the clause's own items stay below it, unless the place is certain (follow.ts).
      const f = this.ctx.follow;
      if (f?.state === "words") {
        // The rest of a compound (`GROUP |` → BY); a table where the engine lets INTO or FROM out (T-SQL `DELETE t`).
        this.keywords(f.words!, 1, true);
        if (f.objects) this.tableObjects();
      } else if (f?.state === "after") this.afterValue(clause);
      if (f?.state !== undefined) objectContext = false;
      // Only names are certain to have no place there, never a word of the clause (follow.ts).
      if (f?.certain && f.state !== "value") this.clauseWords(clause, slot);
      if (!f?.certain || f.state === "value") switch (clause) {
        case "from": case "join": case "update": case "insertInto": case "delete":
          if (slot === "afterReference") this.keywords(afterReferenceKeywords(clause, this.dialect), 1);
          else {
            this.tableObjects();
            if (this.ctx.prefix.startsWith("@")) this.variables(4);
          }
          break;
        case "select": case "where": case "on": case "groupBy": case "having": case "orderBy": case "set":
          this.expression(clause);
          break;
        case "exec": this.procs(); break;
        case "execArgs": if (slot === "argValue") this.argValue(); else this.execArgs(); break;
        case "declare": this.types(); break;
        case "use": this.databases(); break;
        case "insertColumns": this.insertColumns(); break;
        case "values": if (slot === "argValue") this.argValue(); else this.values(); break;
        default:
          this.statementTemplates();
          this.keywords(statementStartKeywords(this.dialect, this.engine), 8);
          if (/^[@:$]/.test(this.ctx.prefix)) this.variables(1);
          break;
      }
      if (this.nextStatement && clause !== "unknown") this.startNextStatement();
    }
    return this.finalize(objectContext);
  }

  // ---- one table a statement (singleTable.ts) ----

  /** The list of such a place: what the table's key puts first, then names, functions and the words of the grammar. */
  private single(p: SinglePlace): Tier1Item[] {
    const { qualifier } = this.ctx, t = this.ctx.tablesInScope[0] as TableInScope | undefined;
    // A qualifier is the keyspace whose tables, types or functions are listed, this one or another of the connection.
    const at = qualifier === undefined ? this.idx : this.keyspace(qualifier), bare = qualifier !== undefined;
    if (p.start === "script") {
      this.statementTemplates();
      this.keywords(statementStartKeywords(this.dialect, this.engine), 91);
    } else if (p.start) this.statementTemplates(["INSERT", "UPDATE", "DELETE"]);
    if (p.columns && t) this.keyedColumns(t, p.columns);
    if (p.fields && t) this.fieldsOf(t);
    if (p.item === "select") {
      if (!t) this.foreignItems();
      else if (p.columns?.use === "any") { this.allColumnsCand(t, false); this.pickerCand(); }
    }
    if (p.item === "set") this.updateExpansion();
    if (p.rows) this.rowSnippets(true);
    const kinds = p.tables ? SINGLE_KINDS[p.tables] : p.objects && p.objects !== "index" ? SINGLE_KINDS[p.objects] : undefined;
    if (kinds && at) this.objectsOf(at, kinds, qualifier);
    if (p.objects === "index" && at) {
      for (const o of at.objects) for (const i of o.indexes ?? []) {
        if (!i.isPrimary && (!this.ctx.prefix || this.match([i.name]) !== MATCH_NONE)) this.cands.push({ label: i.name, kind: "index", detail: `index of ${o.name}`, group: 2, insertText: this.q(i.name) });
      }
    }
    if (p.keyspaces) for (const k of new Set([this.idx?.database, ...(this.idx?.databases ?? [])])) if (k) this.cands.push({ label: k, kind: "schema", detail: "keyspace", group: 70, insertText: this.q(k) });
    if (p.types) {
      if (!bare) this.types();
      else if (at) this.objectsOf(at, KIND_SETS.type, qualifier);
      if (!bare && hasVectors(this.idx?.serverVersion)) this.cands.push({ label: "vector", kind: "type", detail: "data type", group: 1, insertText: "vector<${1:float}, ${2:3}>", isSnippet: true });
    }
    if (p.token) this.cands.push({ label: "token", kind: "func", detail: "token(partition key columns…)", group: 79, insertText: "token($0)", isSnippet: true });
    if (p.functions) {
      // A large keyspace's best ones, as for its tables: a call never follows an opened quote (finalize).
      if (at && !this.typedOpenQuote) this.eachObject(at, SINGLE_KINDS.func, bare ? qualifier : undefined, () => 80, (o) => this.cands.push({ ...this.functionCand(at, o, bare), group: 80 }));
      if (!bare && !this.typedOpenQuote) for (const f of cqlBuiltins(this.idx?.serverVersion)) {
        const plain = f.endsWith("()"), label = plain ? f.slice(0, -2) : f;
        if (p.functions === "selection" || !CQL_SELECTION_ONLY.has(label)) this.cands.push({ label, kind: "func", detail: "built-in function", group: 81, insertText: plain ? f : `${f}($0)`, isSnippet: !plain });
      }
    }
    const words = p.operators ? comparingWords(this.typeOf(t, p.operators.column), p.operators.view, this.dialect) : p.words;
    this.keywords(words.filter((w) => w !== FILTERING), p.wordsFirst ? 0 : 90, true);
    if (words.includes(FILTERING)) this.cands.push({ label: FILTERING, kind: "keyword", group: 98, documentation: FILTERING_DOC });
    if (this.nextStatement && !p.start && !p.begun) this.startNextStatement(p.inBatch ? ["INSERT INTO", "UPDATE", "DELETE", "APPLY BATCH"] : undefined);
    return this.finalize(!!(p.tables || p.objects || p.keyspaces));
  }

  /** The snapshot of the keyspace a qualifier names; undefined while it is not read (which is then noted), or for no keyspace. */
  private keyspace(name: string): SchemaIndex | undefined {
    const idx = this.idx;
    if (!idx || sameSchema(idx, name, idx.database) || idx.schemas.some((s) => sameSchema(idx, s, name))) return idx ?? undefined;
    const db = idx.databases.find((d) => sameSchema(idx, d, name));
    const other = db === undefined ? undefined : this.otherDatabase?.(db);
    if (other === null) this.unread.add(db!);
    return other ?? undefined;
  }

  private objectsOf(at: SchemaIndex, kinds: ReadonlySet<ObjectKind>, keyspace: string | undefined): void {
    this.eachObject(at, kinds, keyspace, relationGroup, (o, m) => {
      const c = this.objectCand(o, keyspace !== undefined, relationGroup(o), m);
      if (at !== this.idx) {
        c.usageKeys = [`${o.schema}.${o.name}`.toLowerCase()];
        if (at.details) c.idx = at;
      }
      this.cands.push(c);
    });
  }

  /** The columns of the statement's table that can stand at a place, in the order its key gives them (singleTable.ts). */
  private keyedColumns(t: TableInScope, { use, written, bounds }: NonNullable<SinglePlace["columns"]>): void {
    const { obj } = this.columnsOf(t);
    const known = !!obj?.columns?.some((c) => c.keyRole === "partition"), indexed = obj && known ? indexedColumns(obj, this.dialect) : undefined;
    const first = this.cands.length;
    this.columnCands(t, 1, false, true, (c) => {
      if (written.has(c.name)) return null;
      const group = c.col && indexed ? columnGroup(use, c.col, indexed, bounds.get(c.name), this.dialect) : 1;
      return group === null ? null : { group, order: c.col?.ordinal ?? 0 };
    });
    if (use !== "insert") return;
    const names = this.columnsOf(t).cols.filter((c) => !written.has(c.name)).map((c) => this.colText(c));
    if (names.length < 2 || (this.cands.length === first && !this.ctx.prefix)) return;
    this.cands.push({ label: "(all columns)", kind: "snippet", detail: `${names.length} columns`, group: 65, insertText: names.join(", "), match: ["(all columns)", "all"] });
    this.pickerCand();
  }

  private typeOf(t: TableInScope | undefined, column: string): string | null {
    return (t && this.columnsOf(t).cols.find((c) => c.name === column)?.col?.type) ?? null;
  }

  /** `addr.|`: the fields of a column whose type is a user type of its keyspace. */
  private fieldsOf(t: TableInScope): void {
    const type = this.typeOf(t, this.ctx.qualifier!), at = this.columnsOf(t).idx;
    const udt = type && at ? findObject(at, coreType(type, this.dialect).name, at.database, KIND_SETS.type) : undefined;
    for (const f of udt?.columns ?? []) {
      this.cands.push({ label: f.name, kind: "column", detail: `${f.type} · field of ${udt!.name}`, cells: columnCells(f.type, "", `field of ${udt!.name}`), group: 1, order: f.ordinal, insertText: this.q(f.name) });
    }
  }

  // ---- context breadth (breadth.ts; completion audit Phase 1 item 5) ----

  private special(sp: Special): void {
    const idx = this.idx;
    switch (sp.kind) {
      case "objects": {
        const schema = this.ctx.qualifier !== undefined ? this.schemaNamed(this.ctx.qualifier) : undefined;
        if (this.ctx.qualifier !== undefined && schema === undefined) break; // a qualifier that names no schema: nothing
        const kinds = new Set(sp.kinds);
        if (idx) {
          this.eachObject(idx, kinds, schema, () => 1, (o, m) => this.cands.push(this.objectCand(o, schema !== undefined, 1, m)));
          if (schema === undefined) for (const s of idx.schemas) this.cands.push({ label: s, kind: "schema", detail: "schema", group: 5, insertText: this.q(s) });
        }
        if (sp.words && schema === undefined) this.words(sp.words, 6);
        break;
      }
      case "schemas":
        for (const s of idx?.schemas ?? []) this.cands.push({ label: s, kind: "schema", detail: "schema", group: 1, insertText: this.q(s) });
        break;
      case "databases": this.databases(); break;
      case "columns": {
        const before = this.cands.length;
        this.columnCands({ ...sp.table, isCte: false, isDerived: false }, 1);
        this.dropListed(before, sp.listed);
        if (sp.words) this.words(sp.words, 2);
        break;
      }
      case "definedColumns": {
        const listed = new Set(sp.listed.map((n) => n.toLowerCase()));
        for (const name of sp.names) {
          if (listed.has(name.toLowerCase())) continue;
          this.cands.push({ label: name, kind: "column", detail: "column (defined above)", group: 1, insertText: this.src(name) });
        }
        break;
      }
      case "constraints": {
        const hit = this.table({ ...sp.table, isCte: false, isDerived: false });
        if (!hit) break;
        const o = hit.obj;
        const seen = new Set<string>();
        for (const fk of fkLookup(hit.idx).byParent.get(o.id) ?? []) {
          if (!fk.name || seen.has(fk.name.toLowerCase())) continue;
          seen.add(fk.name.toLowerCase());
          const ref = hit.idx.byId.get(fk.referenced);
          this.cands.push({ label: fk.name, kind: "constraint", detail: ref ? `foreign key → ${ref.name}` : "foreign key", group: 1, insertText: this.q(fk.name) });
        }
        break;
      }
      case "indexes": {
        // Phase 1 item 7: the snapshot's indexes — the named table's when the slot has one (`USE INDEX (`, `ALTER TABLE t
        // DROP INDEX`), else every table's (`DROP INDEX`, `ALTER INDEX`), in the typed schema when there is a qualifier.
        const words = new Set((sp.words ?? []).map((w) => w.label.toLowerCase()));
        if (idx) {
          const hit = sp.table ? this.table({ ...sp.table, isCte: false, isDerived: false }) : undefined;
          const table = hit && this.detailed(hit.idx, hit.obj, "indexes");
          if (!sp.table || table) {
            const schema = !sp.table && this.ctx.qualifier !== undefined ? this.schemaNamed(this.ctx.qualifier) : undefined;
            if (sp.table || this.ctx.qualifier === undefined || schema !== undefined) {
              const seen = new Set<string>();
              // Not read for a list of them all: that is every table of a large schema.
              if (!table && idx.details && idx.objects.some((o) => o.kind === "table" && detailsPending(o))) this.partial = "indexes";
              for (const o of table ? [table] : idx.objects) {
                if (!o.indexes?.length || (schema !== undefined && !sameSchema(idx, o.schema, schema))) continue;
                for (const ix of o.indexes) {
                  const key = ix.name.toLowerCase();
                  if (!ix.name || seen.has(key) || words.has(key)) continue;
                  seen.add(key);
                  const cols = ix.columns.join(", ");
                  this.cands.push({
                    label: ix.name, kind: "index", group: 1, insertText: this.q(ix.name),
                    detail: `${ix.isPrimary ? "primary key" : ix.isUnique ? "unique index" : "index"} on ${o.name}${cols ? ` (${cols})` : ""}`,
                  });
                }
              }
            }
          }
        }
        if (sp.words && this.ctx.qualifier === undefined) this.words(sp.words, 2);
        break;
      }
      case "types": this.types(); break;
      case "words":
        this.words(sp.words, 1);
        if (sp.variables) this.variables(2);
        break;
      case "none": break;
    }
    // `DROP TABLE t` then a new line: the next statement may start (never inside a string or comment).
    if (sp.kind === "none" && this.nextStatement && !this.ctx.specialInText) this.startNextStatement();
  }

  /** Fixed words of a slot (hints, options, date parts, …): inserted as listed, a snippet where they take arguments. */
  private words(list: Word[], group: number): void {
    for (const w of list) {
      const c: Cand = { label: w.label, kind: "keyword", group, match: [w.label], usageKeys: [w.label.toLowerCase()] };
      if (w.detail) c.detail = w.detail;
      if (w.insert !== undefined) { c.insertText = w.insert; if (w.snippet) c.isSnippet = true; }
      // A setting's own case (`search_path`, `TimeZone`) is kept; an upper-case word follows the keyword-case setting.
      else if (w.label !== w.label.toUpperCase()) c.insertText = w.label;
      this.cands.push(c);
    }
  }

  /** A table, CTE or alias name's key: two names are one to the server exactly when their keys are equal. */
  private relKey(name: string, quoted?: boolean): string {
    return nameKey(name, !!quoted, this.dialect, this.idx?.nameMatch === "exactTables");
  }

  /** A stored column's key (or one already as the server reads it): its own spelling where names compare exactly. */
  private colKey(name: string): string {
    return nameKey(name, true, this.dialect);
  }

  /** Removes the column candidates added since `from` that `listed` already names. */
  private dropListed(from: number, listed: string[]): void {
    if (!listed.length) return;
    const names = new Set(listed.map((n) => this.colKey(n)));
    for (let i = this.cands.length - 1; i >= from; i--) if (this.cands[i].kind === "column" && names.has(this.colKey(this.cands[i].label))) this.cands.splice(i, 1);
  }

  /** The snapshot's schema a typed qualifier names, as stored; undefined when none. */
  private schemaNamed(q: string): string | undefined {
    if (q.includes(".")) return undefined;
    const idx = this.idx;
    return idx?.schemas.find((s) => sameSchema(idx, s, q));
  }

  // ---- naming ----

  private needsQuote(name: string): boolean {
    if (!name) return false;
    const memo = (QUOTE_MEMO[this.dialect] ??= new Map());
    let v = memo.get(name);
    if (v === undefined) {
      // SQLite's own schema names: TEMP is a keyword, but `temp.t` is how a temporary table is named.
      v = this.dialect === "sqlite" && (name === "temp" || name === "main") ? false
        : !RULES[this.dialect].plainName.test(name) || this.reserved.has(name.toUpperCase());
      if (memo.size >= 50_000) memo.clear();
      memo.set(name, v);
    }
    return v;
  }

  /** A catalog name as inserted: delimited when the dialect needs it, or in the quote style the user opened. */
  private q(name: string): string {
    if (this.typedOpenQuote) return quoteWith(this.openQuote, name);
    if (!this.needsQuote(name)) return name;
    return DIALECTS[this.dialect].quote(name);
  }

  /**
   * A column as inserted. One the statement itself names (a CTE's or derived table's) is written as it is there on
   * engines that fold unquoted names: by catalog rules Oracle's unquoted `id` became `"id"` and PostgreSQL's
   * `CustomerId` became `"CustomerId"`, names that do not exist (completion audit 2026-11-25, H7). A catalog column, or
   * any column on an engine that does not fold, follows the catalog rules (`q`).
   */
  private colText(c: ColInfo): string {
    const fold = DIALECTS[this.dialect].identifierFold;
    if (!c.fromSource || (fold !== "lower" && fold !== "upper")) return this.q(c.name);
    return this.src(c.name, c.quoted);
  }

  /**
   * A name taken from the source text (alias, CTE, table written in the statement): as the user wrote it, delimited
   * only when they delimited it. Re-quoting it by catalog rules would change it on engines that fold unquoted names
   * (Oracle `o` -> `"o"`, PostgreSQL `O` -> `"O"`).
   */
  private src(name: string, quoted?: boolean): string {
    // A name written bare is stored folded (Oracle `type` is TYPE, PostgreSQL `Order` is order): delimited, it is that
    // form that must be written, else the delimited name names nothing (code audit 2026-11-26, R1: `"type"`, `"Order"`).
    const stored = quoted || !SOURCE_NAME.test(name) ? name : foldIdentifier(name, false, this.dialect);
    if (this.typedOpenQuote) return quoteWith(this.openQuote, stored);
    // A reserved word written bare is a select-list label PostgreSQL allows (`SELECT 1 AS order`): referred to quoted.
    if (quoted || !SOURCE_NAME.test(name)) return DIALECTS[this.dialect].quote(name);
    return this.reserved.has(name.toUpperCase()) ? DIALECTS[this.dialect].quote(stored) : name;
  }

  /** The object, whose details the list reads: asked for, and noted, while they are not there (SchemaIndex.details). */
  private detailed<T extends SnapObject | undefined>(idx: SchemaIndex | null, o: T, what: "columns" | "parameters" | "indexes" = "columns"): T {
    if (o && idx?.details && detailsPending(o)) {
      idx.details.want([o]);
      this.waiting.set(o, { idx, what });
    }
    return o;
  }

  partial?: "indexes";
  searching = false;

  pending(): NonNullable<CompletionResult["pending"]> {
    return [...this.waiting].map(([o, { idx, what }]) => {
      const error = idx.details!.error(o);
      return { name: objectPath(this.idx ?? idx, idx, o), what, ...(error !== undefined ? { error } : {}), ...(error !== undefined && idx.details!.gaveUp?.(o) ? { gaveUp: true } : {}) };
    });
  }

  /** The table a reference names, in this database or another one of the connection; notes a schema not read yet. */
  private table(t: TableInScope, kinds?: ReadonlySet<ObjectKind>): TableHit | undefined {
    const r = tableOf(this.idx, t, kinds, this.otherDatabase);
    if (r && "unread" in r) { this.unread.add(r.unread); return undefined; }
    return r;
  }

  /** The tables in scope whose short name does not mean them: their full name, or null for one that has none (scopeNames). */
  private get fullNames(): Map<TableInScope, string[] | null> {
    return (this._fullNames ??= scopeNames(this.idx, this.ctx.tablesInScope, (t) => this.table(t), this.dialect));
  }
  private _fullNames?: Map<TableInScope, string[] | null>;

  /** A table in scope that another source hides and no name reaches: its columns cannot be written. */
  private hidden(t: TableInScope): boolean {
    return this.fullNames.get(t) === null;
  }

  /** The word is the whole name of a table in scope, and only the start of this one's: the other is meant (`v|` of v and vv). */
  private outnamed(t: TableInScope): boolean {
    const word = this.prefixLower, name = (x: TableInScope) => (x.alias ?? x.name).toLowerCase();
    return word !== "" && name(t) !== word && name(t).startsWith(word) && this.ctx.tablesInScope.some((x) => name(x) === word);
  }

  /** Whether the tables in scope need more than one name between them: then every column is qualified. */
  private get severalNames(): boolean {
    const names = new Set(this.ctx.tablesInScope.map((t) => {
      const full = this.fullNames.get(t);
      return full === null ? t : full ? full.join("\u0001") : t.alias !== undefined ? this.relKey(t.alias, t.aliasQuoted) : this.relKey(t.name, t.quoted);
    }));
    return names.size > 1;
  }

  /** How a table in scope is referred to: its alias, else its name, as written (its full name where that is ambiguous). */
  private refText(t: TableInScope): string {
    const full = this.fullNames.get(t);
    if (full) return full.map((n) => this.q(n)).join(".");
    return t.alias !== undefined ? this.src(t.alias, t.aliasQuoted) : this.src(t.name, t.quoted);
  }

  private isDefault(schema: string): boolean {
    return this.idx ? isDefaultSchema(this.idx, schema) : schema.toLowerCase() === DIALECTS[this.dialect].defaultSchema;
  }

  /** Referred to without a schema: the default schema's objects, and Oracle's public synonyms (PUBLIC.x is invalid). */
  private unqualified(o: SnapObject): boolean {
    return (this.idx ? reachedUnqualified(this.idx, o) : this.isDefault(o.schema)) || (this.dialect === "oracle" && o.kind === "synonym" && o.schema.toUpperCase() === "PUBLIC");
  }

  private labelFor(o: SnapObject): string {
    return this.unqualified(o) ? o.name : `${o.schema}.${o.name}`;
  }

  private insertFor(o: SnapObject, forceQualified = false): string {
    return this.unqualified(o) && !forceQualified ? this.nameOf(o) : `${this.q(o.schema)}.${this.nameOf(o)}`;
  }

  /** An object's own name as inserted: CQL takes fewer words bare for a type or a function than for a table. */
  private nameOf(o: SnapObject): string {
    return !this.typedOpenQuote && quotedAs(o.kind, o.name, this.dialect) ? DIALECTS[this.dialect].quote(o.name) : this.q(o.name);
  }

  private objectDetail(o: SnapObject, withSchema = true): string {
    return objectDescription(o, this.rowCounts, withSchema);
  }

  private objectKind(o: SnapObject): CompletionKind {
    switch (o.kind) {
      case "table": return "table";
      case "synonym": return "synonym";
      case "tvf": return "tableFunction";
      case "view": return "view";
      case "proc": return "proc";
      case "type": return "type";
      case "sequence": return "sequence";
      case "package": case "packageBody": return "package";
      default: return "func";
    }
  }

  private paramsSnippet(o: SnapObject): string {
    const ps = (o.params ?? []).filter((p) => p.name && !p.output).sort((a, b) => a.ordinal - b.ordinal);
    return ps.map((p, i) => `\${${i + 1}:${escSnippet(p.name)}}`).join(", ") || "$0";
  }

  // ---- item groups ----

  /** The keywords of a place, each without the words already written before the cursor and ranked by how it fits (follow.ts). `inOrder`: as listed. */
  private keywords(list: readonly string[], group: number, inOrder = false): void {
    const f = this.ctx.follow;
    for (const [order, whole] of list.entries()) {
      let label = whole;
      let fit: Fit = "fits";
      if (f && (f.state !== undefined || f.written.length > 0)) {
        const words = whole.split(" ");
        const rest = missingWords(f, words);
        fit = keywordFit(f, rest);
        if (isWritten(f, fit, words)) continue;
        if (rest !== words) label = rest.join(" ");
      }
      // The clause after a list that ends with a `,` (DuckDB, ClickHouse), DISTINCT's ON: before the functions once a letter
      // of it is typed; until then another column is what comes.
      const early = fit === "fits" && f !== undefined && this.ctx.prefix !== "" && (endsList(f, label.split(" ")[0]) || (label === "ON" && f.place?.distinct));
      this.cands.push({ fit, label, kind: "keyword", group: early ? Math.min(group, 4) : group, ...(inOrder ? { order } : {}), match: [label], usageKeys: [label.toLowerCase()] });
    }
  }

  /** The keywords the clause's list has anywhere else. */
  private clauseWords(clause: string, slot: CursorContext["slot"]): void {
    switch (clause) {
      case "from": case "join": case "update": case "insertInto": case "delete":
        this.keywords(afterReferenceKeywords(clause, this.dialect), 8);
        if (slot !== "afterReference") this.keywords(tableContextKeywords(this.dialect), 8);
        break;
      case "select": case "where": case "on": case "groupBy": case "having": case "orderBy": case "set":
        this.keywords(clauseKeywords(clause, this.dialect, this.engine), 8);
        break;
      case "unknown": this.keywords(statementStartKeywords(this.dialect, this.engine), 8);
    }
  }

  /** What can follow a finished value, name or table: the clause's keywords, and a window after a call. */
  private afterValue(clause: string): void {
    const f = this.ctx.follow!;
    const table = clause === "from" || clause === "join" || clause === "update" || clause === "delete" || clause === "insertInto";
    this.keywords(table ? afterReferenceKeywords(clause, this.dialect) : clauseKeywords(clause, this.dialect, this.engine), 1);
    // `a JOIN b JOIN c ON … |`: the other join's condition.
    if (f.place!.openJoins > 0 && !table) this.keywords(afterReferenceKeywords("join", this.dialect).filter((w) => w === "ON" || w === "USING"), 1);
    // `INSERT … SELECT … FROM t |`: the upsert.
    if (f.place!.insert && !f.place!.merge && f.place!.call === null) this.keywords((AFTER_ROWS[this.dialect] ?? []).filter((w) => w !== "AS"), 1);
    const call = f.place!.call;
    if (call === "OVER") this.keywords(["ORDER BY", "ROWS BETWEEN", "RANGE BETWEEN"], 1);
    else if (call === "CAST" || call === "TRY_CAST") this.keywords(["AS"], 1);
    else if (call === "GROUP_CONCAT") this.keywords(["ORDER BY", "SEPARATOR"], 1);
    if (call === null) this.keywords(["SELECT"], 1); // DuckDB, ClickHouse `FROM t |`
    if (call === null) this.keywords([...queryTailKeywords(this.dialect), ...(this.dialect === "cockroachDb" ? ["AS OF SYSTEM TIME"] : [])], 2);
    if (f.place!.pivotList || call === "PIVOT" || call === "UNPIVOT" || call === "REPLACE") this.keywords(["FOR", "AS"], 1);
    if (f.place!.update && f.place!.clause !== "SET") this.keywords(this.dialect === "clickHouse" ? ["WHERE"] : ["SET"], 1); // ALTER TABLE t UPDATE a = 1 |
    if (f.place!.afterCall) {
      // In a select list a call is more often a window's than half of an OR.
      this.keywords(afterCallKeywords(this.dialect), clause === "select" ? 0 : 1);
      const from = this.cands.length;
      this.expressionSnippets(clause, true);
      for (let i = from; i < this.cands.length; i++) this.cands[i].fit = "fits";
    }
  }

  /** Another statement's first words and templates. `only`: the words that can come there (a CQL batch takes only writes). */
  private startNextStatement(only?: readonly string[]): void {
    const from = this.cands.length;
    // Only SQL Server runs two statements on one line without a `;` between them; a block's words do come there
    // (PL/pgSQL `WHILE a LOOP`, Oracle `INSERT ALL INTO … SELECT`, a trigger's BEGIN), so on one line they are unlikely.
    const fit: Fit = this.sameLine && this.dialect !== "tsql" ? "unlikely" : "fits";
    this.statementTemplates(only && ["INSERT", "UPDATE", "DELETE"]);
    for (const whole of only ?? statementStartKeywords(this.dialect, this.engine)) {
      const label = this.ctx.follow ? missingWords(this.ctx.follow, whole.split(" ")).join(" ") : whole; // MERGE I| → INTO
      this.cands.push({ label, kind: "keyword", group: 9, match: [label], usageKeys: [label.toLowerCase()] });
    }
    for (let i = from; i < this.cands.length; i++) { this.cands[i].next = true; this.cands[i].fit = fit; }
  }

  private variables(group: number): void {
    for (const v of this.ctx.variables) {
      const c: Cand = { label: v.name, kind: v.kind === "parameter" ? "parameter" : "variable", group };
      if (v.type) c.detail = v.type;
      this.cands.push(c);
    }
  }

  /**
   * An object's candidate: its label, kind and group now, the rest when the list keeps it (fillObject). `unqualified`:
   * named bare because its schema was typed (`sales.|`). `m`: the match rank, when the caller filtered on it already.
   */
  private objectCand(o: SnapObject, unqualified: boolean, group: number, m?: number): Cand {
    const label = unqualified ? o.name : this.labelFor(o);
    // Every object candidate gets the same fields, set or undefined: one object shape for the engine.
    return {
      label, display: label !== o.name ? o.name : undefined, kind: this.objectKind(o), group, schemaObject: true,
      obj: o, bare: unqualified, m, detail: undefined, cells: undefined, insertText: undefined, isSnippet: undefined, aliasFor: undefined, usageKeys: undefined,
    };
  }

  /** How the typed word matches a candidate by any of its strings. */
  private match(names: readonly string[]): number {
    if (!this.typo) return bestMatch(this.ctx.prefix, names);
    return names.some((n) => oneTypo(this.prefixLower, n.toLowerCase())) ? MATCH_TYPO : MATCH_NONE;
  }

  /** How the typed word matches an object's candidate (its label, or its bare name), without building a list for it. */
  private objectMatch(o: SnapObject, unqualified: boolean): number {
    const prefix = this.ctx.prefix;
    if (!prefix) return MATCH_PREFIX;
    const k = objKeys(o);
    if (this.typo) return oneTypo(this.prefixLower, k.name) || (!unqualified && !this.unqualified(o) && oneTypo(this.prefixLower, k.qualified)) ? MATCH_TYPO : MATCH_NONE;
    const byName = matchRankLower(this.prefixLower, prefix, o.name, k.name);
    if (byName === MATCH_PREFIX || unqualified || this.unqualified(o)) return byName;
    const byLabel = matchRankLower(this.prefixLower, prefix, `${o.schema}.${o.name}`, k.qualified);
    return byName === MATCH_NONE ? byLabel : byLabel === MATCH_NONE ? byName : Math.min(byName, byLabel);
  }

  /**
   * The objects of a name slot the typed word matches, with their match rank: every one of a small schema, the MAX_ITEMS
   * best of a large one (nameIndex.ts), which are all finalize could keep. `group` must be the candidate's own.
   */
  private eachObject(
    idx: SchemaIndex, kinds: ReadonlySet<ObjectKind>, schema: string | undefined, group: (o: SnapObject) => number,
    add: (o: SnapObject, match: number) => void, usage = this.usage,
  ): void {
    const bare = schema !== undefined;
    if (idx.objects.length < NAME_INDEX_MIN) {
      for (const o of idx.objects) {
        if (!kinds.has(o.kind) || (bare && !sameSchema(idx, o.schema, schema))) continue;
        const m = this.objectMatch(o, bare);
        if (m !== MATCH_NONE) add(o, m);
      }
      return;
    }
    // Inside an opened quote no call can follow (finalize drops table functions): they must not take the places of names.
    const listed = this.typedOpenQuote && kinds.has("tvf") ? new Set([...kinds].filter((k) => k !== "tvf")) : kinds;
    const slot: NameSlot = {
      id: `${[...listed].join()}|${group === relationGroup ? "relations" : "one"}`, kinds: listed, schema,
      unqualified: (o) => this.unqualified(o), group: group === relationGroup ? relationGroup : () => 0,
    };
    if (this.typo) for (const o of typoHits(idx, slot, this.prefixLower, MAX_ITEMS)) add(o, MATCH_TYPO);
    else for (const hit of bestNames(idx, slot, this.ctx.prefix, usage, MAX_ITEMS)) add(hit.obj, hit.match);
  }

  /** The detail, insert text and documentation of a kept object item (objectCand left them out). */
  private fillObject(c: Cand): void {
    const o = c.obj!;
    const unqualified = !!c.bare;
    let insertText = unqualified ? this.nameOf(o) : this.insertFor(o);
    if (o.kind === "tvf") {
      insertText = `${escSnippet(insertText)}(${this.paramsSnippet(o)})`;
      c.isSnippet = true;
    }
    if (insertText !== c.label) c.insertText = insertText;
    const row = objectRow(o, this.rowCounts, !unqualified);
    c.detail = row.detail;
    c.cells = row.cells;
    const cols = o.columns;
    // Phase 1 item 7: the description, an enum's values, a domain's base type and a table's indexes join the columns.
    const doc = () => [objectHeader(o, hasFields(o, this.engine)), ...commentLine(o.comment), ...objectExtras(o), ...columnsTable(o.columns ?? [], 15, hasFields(o, this.engine))].join("\n\n");
    const details = (c.idx ?? this.idx)?.details;
    // A large schema's object: its details are read when its documentation is shown, not for every row of the list.
    if (details && detailsPending(o)) {
      c.later = async () => {
        const error = await details.load([o]);
        return error === undefined ? doc() : `${objectHeader(o, hasFields(o, this.engine))}\n\n${notRead(error)}`;
      };
    } else if (cols?.length || o.comment || o.kind === "type") c.doc = doc;
  }

  /** Tables, views, TVFs, CTEs, synonyms (+ schemas) for FROM/JOIN/UPDATE/INSERT INTO/DELETE. */
  private tableObjects(schema?: string): void {
    const clause = this.ctx.clause;
    const kinds = clause === "from" || clause === "join" ? KIND_SETS.from : KIND_SETS.dml;
    if (schema === undefined) {
      // `FROM (|`, `JOIN (|`: a query nearly always, so above the tables (a join in parentheses may start with one); the
      // items that write a whole `t ON …` cannot stand there.
      if (this.ctx.opensQuery) this.cands.push({ label: "SELECT", kind: "keyword", group: 0, lead: true, match: ["SELECT"], usageKeys: ["select"] });
      for (const c of this.ctx.ctes) this.cands.push(this.withAlias({ label: c.name, kind: "cte", detail: "CTE", group: 1, insertText: this.src(c.name, c.quoted) }, c.name));
      this.writtenAliases();
    }
    const idx = this.idx;
    if (!idx) return;
    if (clause === "join" && !this.ctx.opensQuery) this.joinItems(schema);
    this.eachObject(idx, kinds, schema, relationGroup, (o, m) => this.cands.push(this.withAlias(this.objectCand(o, schema !== undefined, relationGroup(o), m), o.name)));
    if (schema === undefined) {
      for (const s of idx.schemas) this.cands.push({ label: s, kind: "schema", detail: "schema", group: 5, insertText: this.q(s) });
      // Oracle's one-row DUAL lives in SYS, which the snapshot does not load.
      if (this.dialect === "oracle" && !idx.byName.has("dual")) {
        this.cands.push({ label: "DUAL", kind: "table", detail: "SYS · one row (DUMMY)", group: 6 });
      }
      this.keywords(tableContextKeywords(this.dialect), 8);
    }
  }

  /**
   * `UPDATE | SET … FROM cust o`, `DELETE | FROM cust o`: the aliases the statement's FROM has already. SQL Server and MySQL
   * take them for the table to write (MySQL in DELETE only), and a table the alias starts would be another one: every row of
   * `orders` was written where `o` was meant.
   */
  private writtenAliases(): void {
    const { clause, tablesInScope, prefixStart } = this.ctx;
    if (!(this.dialect === "tsql" && clause === "update") && !((this.dialect === "tsql" || this.dialect === "mySql") && clause === "delete")) return;
    for (const t of tablesInScope) {
      if (!t.alias || (t.isDerived && this.dialect !== "tsql") || t.offset === undefined || t.offset <= prefixStart) continue; // SQL Server writes through a derived table
      this.cands.push({ label: t.alias, kind: "alias", detail: `alias · ${t.isDerived ? "derived table" : t.schema ? `${t.schema}.${t.name}` : t.name}`, group: 0, fit: "fits", insertText: this.refText(t) });
    }
  }

  private procs(schema?: string): void {
    const idx = this.idx;
    if (!idx) return;
    this.eachObject(idx, KIND_SETS.procs, schema, () => 1, (o, m) => {
      const c = this.objectCand(o, schema !== undefined, 1, m);
      const ps = (o.params ?? []).filter((p) => p.name).sort((a, b) => a.ordinal - b.ordinal);
      // Inline code: the names and types come from the server, and the details pane renders markdown (M17).
      if (ps.length) c.documentation = mdCode(ps.map((p) => `${p.name} ${p.type}${p.output ? " OUTPUT" : ""}`).join(", "));
      this.cands.push(c);
    });
    if (schema === undefined) for (const s of idx.schemas) this.cands.push({ label: s, kind: "schema", detail: "schema", group: 5 });
  }

  /** The table, alias or CTE in scope that a qualifier names; each name in it as the server reads it (CursorContext.qualifier). */
  private sourceCalled(q: string): TableInScope | undefined {
    const parts = q.split(".");
    // Innermost query level first: an alias in a subquery hides the same alias outside it.
    const tables = [...this.ctx.tablesInScope].sort((a, b) => (b.depth ?? 0) - (a.depth ?? 0));
    // The qualifier is already as the server reads it (CursorContext.qualifier); the names in scope are as written.
    const key = this.relKey(q, true);
    const named = (x: TableInScope) => this.relKey(x.name, x.quoted) === key
      || (!!x.schema && `${this.relKey(x.schema, x.schemaQuoted)}.${this.relKey(x.name, x.quoted)}` === key)
      || (!!x.database && `${this.relKey(x.database, x.databaseQuoted)}.${this.relKey(x.schema ?? "", x.schemaQuoted)}.${this.relKey(x.name, x.quoted)}` === key);
    let t = tables.find((x) => (x.alias !== undefined ? this.relKey(x.alias, x.aliasQuoted) === key : named(x)));
    t ??= tables.find(named);
    // `shop.dbo.orders.|` where a linked server's table has the same full name: this server's, if it is in scope too.
    if (t?.remote && parts.length > 1) {
      t = tables.find((x) => {
        const h = x.alias === undefined && !x.remote ? this.table(x) : undefined;
        return h && [h.idx.database, h.obj.schema, h.obj.name].slice(-parts.length).map((p) => this.relKey(p, true)).join(".") === key;
      }) ?? t;
    }
    return t;
  }

  /**
   * What postfix completion can make of what stands before the dot at the cursor: a column in scope, a variable, a call or
   * a group where a value goes, or a table's name that is the whole statement so far. Undefined for a name it does not know.
   */
  postfix(text: string, base: number): Postfix | undefined {
    const { ctx, dialect } = this;
    const at = ctx.prefixStart - base;
    // One table a statement: what these words write (IS NULL, COALESCE, a subquery) is no part of the language.
    if (ctx.single || ctx.special || ctx.slot === "alias" || ctx.slot === "name" || this.openQuote || text[at - 1] !== ".") return undefined;
    const T = getStream(text, dialect).code;
    const dot = lastStartingBefore(T, at);
    if (!isPunct(T[dot], ".") || T[dot].end !== at) return undefined;
    const o = operandBefore(T, dot);
    if (!o) return undefined;
    if (o.kind === "call" || o.kind === "group") ctx.afterOperand = true;
    const glued = T[dot + 1]?.start === at ? T[dot + 1] : undefined;
    const word = glued && glued.kind !== "punct" ? glued : undefined;
    if (word && word.end !== at + ctx.prefix.length) return undefined; // inside a longer word
    const next = word ? dot + 2 : dot + 1;
    const start = T[o.from].start;
    const result = (uses: Postfix["uses"]): Postfix | undefined =>
      (uses.length ? { start: start + base, operand: text.slice(start, T[dot].start), uses } : undefined);
    if (o.kind === "variable" && ctx.tablesInScope.some((t) => this.relKey(t.name) === this.relKey(o.parts[0].value))) return undefined;
    if (o.kind !== "name") return result(usesOf(T, o, next, ctx.clause, dialect));
    if (!ctx.body && this.wholeStatement(T, o.from, next, word?.end ?? at, text)) return this.namesTable(o.parts) ? result(["select", "countrows"]) : undefined;
    const column = this.columnNamed(o.parts);
    return column && result(usesOf(T, o, next, ctx.clause, dialect, column === "alias"));
  }

  /**
   * The tokens from `from` up to `next` are a statement of their own, which ends the line. It starts after `;`, GO or `/`;
   * on SQL Server, whose scripts leave the `;` out, also on a new line after BEGIN or a token that ends an operand or a
   * table: a dotted name cannot go on there, not even as an alias.
   */
  private wholeStatement(T: Token[], from: number, next: number, end: number, text: string): boolean {
    const separates = (t: Token | undefined) => t === undefined || isPunct(t, ";") || t.kind === "go";
    const before = T[from - 1], after = T[next];
    const onNewLine = this.dialect === "tsql" && !!before && text.slice(before.end, T[from].start).includes("\n")
      && (before.kind === "qident" || before.kind === "number" || before.kind === "string" || before.kind === "variable" || isPunct(before, ")")
        || (before.kind === "ident" && !TSQL_NAME_FOLLOWS.has(before.upper)) || before.upper === "BEGIN");
    return (separates(before) || onNewLine || (this.dialect === "oracle" && before.kind === "operator" && before.value === "/"))
      && (separates(after) || text.slice(end, after.start).includes("\n"));
  }

  private namesTable(parts: Token[]): boolean {
    const n = parts.length;
    if (n > 3) return false;
    const [name, schema, database] = [parts[n - 1], parts[n - 2], parts[n - 3]];
    return !!this.table({
      name: name.value, quoted: name.kind === "qident", isCte: false, isDerived: false,
      ...(schema ? { schema: schema.value, schemaQuoted: schema.kind === "qident" } : {}),
      ...(database ? { database: database.value, databaseQuoted: database.kind === "qident" } : {}),
    }, KIND_SETS.from);
  }

  /** A written name that is a column of a table in scope, or (ORDER BY) a select-list alias; not one that names a table there. */
  private columnNamed(parts: Token[]): "column" | "alias" | undefined {
    const { ctx, dialect } = this;
    const last = parts[parts.length - 1];
    const key = nameKey(last.value, last.kind === "qident", dialect);
    const has = (t: TableInScope) => this.columnsOf(t).cols.some((c) => (c.col ? this.colKey(c.name) : nameKey(c.name, !!c.quoted, dialect)) === key);
    if (parts.length > 1) {
      const t = this.sourceCalled(parts.slice(0, -1).map((p) => foldIdentifier(p.value, p.kind === "qident", dialect)).join("."));
      return t && has(t) ? "column" : undefined;
    }
    const rel = this.relKey(last.value, last.kind === "qident");
    if (ctx.tablesInScope.some((t) => (t.alias !== undefined ? this.relKey(t.alias, t.aliasQuoted) : this.relKey(t.name, t.quoted)) === rel)) return undefined;
    if (ctx.tablesInScope.some(has)) return "column";
    return ctx.clause === "orderBy" && ctx.selectAliases?.some((a) => nameKey(a.name, a.quoted, dialect) === key) ? "alias" : undefined;
  }

  /** A table's columns, worked out once for the list (and for the one of near names after it). */
  private columnsOf(t: TableInScope): TableColumns {
    let c = this.columnsByTable.get(t);
    if (!c) this.columnsByTable.set(t, (c = this.readColumns(t)));
    return c;
  }

  private readColumns(t: TableInScope): TableColumns {
    if (t.isCte || t.isDerived) {
      if (!t.columns?.length && t.starSources?.length) {
        const seen = new Set<string>();
        const cols: ColInfo[] = [];
        const drop = new Set((t.starMods?.exclude ?? []).map((n) => this.colKey(n)));
        const rename = new Map((t.starMods?.rename ?? []).map(([a, b]) => [this.colKey(a), b]));
        // Named items beside the star (`SELECT total AS y, * …`): their own columns, where they were written.
        const extra = (after: boolean) => {
          for (const x of t.starExtra ?? []) {
            const key = nameKey(x.name, !!x.quoted, this.dialect);
            if (!!x.after !== after || seen.has(key)) continue;
            seen.add(key);
            cols.push({ name: x.name, fromSource: true, quoted: !!x.quoted });
          }
        };
        extra(false);
        for (const src of t.starSources) {
          for (const c of this.columnsOf(src).cols) {
            const key = nameKey(c.name, !c.fromSource || !!c.quoted, this.dialect);
            if (seen.has(key) || drop.has(key)) continue;
            seen.add(key);
            // A renamed column is a name the query wrote: inserted as written, without the source's column details.
            const to = rename.get(key);
            cols.push(to === undefined ? c : { name: to, fromSource: true });
          }
        }
        extra(true);
        return { cols, display: t.name };
      }
      const quoted = new Set(t.quotedColumns ?? []);
      return { cols: (t.columns ?? []).map((name) => ({ name, fromSource: true, quoted: quoted.has(name) })), display: t.name };
    }
    const hit = this.table(t);
    // A synonym has its target's columns (SQL Server, Oracle).
    const o = hit && this.detailed(hit.idx, synonymTarget(hit.idx, hit.obj));
    if (!o) {
      // A column list the statement writes (`generate_series(1, 3) AS g(Num)`) is named as written there, like a CTE's
      // (M21: by catalog rules PostgreSQL's bare `Num` became `"Num"`, a name that does not exist); a built-in row
      // source's columns are the engine's own.
      if (t.columns?.length) return { cols: this.writtenColumns(t), display: t.schema ? `${t.schema}.${t.name}` : t.name };
      const builtin = builtinRowSource(this.dialect, t);
      return { cols: (builtin ?? []).map((name) => ({ name })), display: t.schema ? `${t.schema}.${t.name}` : t.name };
    }
    const cols: ColInfo[] = (o.columns ?? []).map((col) => ({ name: col.name, col }));
    if (t.columns && t.columns.length && cols.length === 0) return { cols: this.writtenColumns(t), display: objectPath(this.idx, hit.idx, o), obj: o, idx: hit.idx };
    return { cols, display: objectPath(this.idx, hit.idx, o), obj: o, idx: hit.idx };
  }

  /** A table's columns as the statement's text lists them, each quoted or not as written there. */
  private writtenColumns(t: TableInScope): ColInfo[] {
    const quoted = new Set(t.quotedColumns ?? []);
    return (t.columns ?? []).map((name) => ({ name, fromSource: true, quoted: quoted.has(name) }));
  }

  private nearestTable(): TableInScope | undefined {
    const pos = this.ctx.prefixStart;
    let before: TableInScope | undefined;
    let after: TableInScope | undefined;
    for (const t of this.ctx.tablesInScope) {
      if (this.isOuter(t)) continue;
      const o = t.offset ?? 0;
      if (o < pos) { if (!before || o > (before.offset ?? 0)) before = t; }
      else if (!after || o < (after.offset ?? 0)) after = t;
    }
    return before ?? after;
  }

  /** The column the value is compared with or assigned to (ctx.expected), found among the tables in scope; null when it is none of theirs. */
  private other(): OtherColumn | null {
    if (this.otherColumn !== undefined) return this.otherColumn;
    const ref = this.ctx.expected?.column;
    const find = (): OtherColumn | null => {
      if (!ref) return null;
      const name = nameKey(ref.name, ref.quoted, this.dialect);
      const q = ref.qualifier === undefined ? undefined : this.relKey(ref.qualifier, ref.qualifierQuoted);
      const holds = (t: TableInScope) => {
        const { cols, obj, idx } = this.columnsOf(t);
        const c = cols.find((x) => nameKey(x.name, !x.fromSource || !!x.quoted, this.dialect) === name);
        return c && { t, name: c.name, ...(c.col ? { col: c.col } : {}), ...this.shown(t, c, obj, idx) };
      };
      const tables = [...this.ctx.tablesInScope].sort((a, b) => (b.depth ?? 0) - (a.depth ?? 0)); // an inner name hides an outer one
      if (this.ctx.expected!.assigned && q === undefined) { const target = this.dmlTarget(); if (target) return holds(target) ?? null; }
      if (q !== undefined) { const t = tables.find((x) => this.relKey(x.alias ?? x.name, x.alias ? x.aliasQuoted : x.quoted) === q); return (t && holds(t)) ?? null; }
      for (const t of tables) { const hit = holds(t); if (hit) return hit; }
      return null;
    };
    return (this.otherColumn = find());
  }

  /** What a column of a table in scope is, through the CTEs and derived tables that show it (joinSources.ts). */
  private shown(t: TableInScope, c: ColInfo, obj: SnapObject | undefined, idx: SchemaIndex | undefined): ShownColumn {
    if (obj && c.col) return { type: c.col.type, obj, idx, column: c.name };
    if (!this.idx) return { type: c.col?.type };
    let of = this.sources.get(t);
    if (!of) this.sources.set(t, (of = new Map((queryColumns(t, this.joinEnv) ?? []).map((x) => [columnKey(x, this.dialect), x]))));
    const x = of.get(nameKey(c.name, !c.fromSource || !!c.quoted, this.dialect));
    return { type: c.col?.type ?? x?.type, ...(x?.origin ? { obj: x.origin.obj, idx: x.origin.idx, column: x.origin.column } : {}) };
  }
  private readonly sources = new Map<TableInScope, Map<string, SourceColumn>>();

  /**
   * The columns of a table that are the other end of a link of the column compared with, either way round, as the JOIN items
   * have them (joinGraph.ts): a declared key, a remembered join, or what the names say where no key does. Worked out once for
   * the list, not for each of its columns.
   */
  private partnersOf(obj: SnapObject): ReadonlySet<string> {
    const a = this.other()!;
    const known = (this.partners ??= new Map()).get(obj.id);
    if (known) return known;
    const out = new Set<string>();
    this.partners.set(obj.id, out);
    if (!a.obj || !a.idx || a.column === undefined) return out;
    const idx = a.idx, of = a.obj, g = joinGraph(idx), key = (n: string) => nameKey(n, true, idx.dialect), x = key(a.column);
    // A large schema's: the tables whose keys the names may mean are read first.
    if (idx.details) idx.details.want([of, ...g.waitsFor(of)].filter(detailsPending));
    for (const l of g.from(of)) if (l.parent === obj) for (const [c, p] of l.pairs) if (key(c) === x) out.add(key(p));
    // From the other table's side: it has few links of its own, and `of` may have thousands that point at it.
    for (const l of g.from(obj)) if (l.parent === of) for (const [c, p] of l.pairs) if (key(p) === x) out.add(key(c));
    return out;
  }

  /**
   * Where a column goes when the value is compared with another column (`a.x = |`): the other end of its foreign key first;
   * then a column of the same name in another table, which is how SQL itself pairs columns (USING, NATURAL JOIN); then the
   * columns of other tables its type fits; then (with the names and the variables between, see COMPARED) those of its own table,
   * which compare two facts of one row (there are no others with one table); last what its type cannot be compared with, and the column itself, unless a number is
   * assigned from itself (`n = n + 1`). An upsert's values come from the row that was to be inserted and from the stored one
   * (its own table), so there the query's tables come after.
   */
  private comparedGroup(t: TableInScope, obj: SnapObject | undefined, idx: SchemaIndex | undefined): (c: ColInfo) => number {
    const other = this.other()!;
    const own = t === other.t, outer = this.isOuter(t);
    const { assigned, upsert } = this.ctx.expected!;
    const family = this.family(other.type), name = nameKey(other.name, true, this.dialect);
    const proposed = this.ctx.setTarget === true || this.proposedRow; // VALUES(|, excluded.|
    const itself = proposed ? COMPARED.partner : assigned && family === "number" ? COMPARED.fits : COMPARED.misfit;
    const rest = upsert ? (own ? COMPARED.fits : COMPARED.own) : own ? (this.oneTable ? COMPARED.fits : COMPARED.own) : undefined;
    const written = t.isCte || t.isDerived, query = written || other.t.isCte || other.t.isDerived;
    const otherIsKey = other.obj !== undefined && singleKey(other.obj) === other.column;
    // The key of the table a column is of: worked out once, for a table's columns are all of it.
    let of: SnapObject | undefined, key: string | undefined;
    return (c) => {
      if (own && c.name === other.name) return itself;
      const is = this.shown(t, c, obj, idx);
      if (is.obj && is.obj !== of) { of = is.obj; key = singleKey(of); }
      const isKey = is.obj !== undefined && key === is.column;
      const same = !own && is.obj !== undefined && is.obj === other.obj && is.column === other.column;
      // `recent.id = o.id`: a query joined back to the table whose key it shows.
      if (same && query && isKey) return COMPARED.partner;
      if (!own && is.obj && is.idx && is.idx === other.idx) {
        const partners = this.partnersOf(is.obj);
        if (partners.size && partners.has(nameKey(is.column!, true, is.idx.dialect))) return COMPARED.partner;
      }
      const fit = fits(this.family(is.type), family, this.dialect);
      if (fit === false) return COMPARED.misfit;
      if (rest !== undefined) return rest;
      // Two tables' own keys are no pair, whatever they are called (every table has its `id`), but for a declared one above;
      // nor is a column the pair of itself in another reading of its table (`e.boss_id = m.boss_id`).
      if ((isKey && otherIsKey) || (same && !query)) return COMPARED.unsure;
      if (nameKey(c.name, !c.fromSource || !!c.quoted, this.dialect) === name) return COMPARED.sameName;
      // What a query works out itself (`SUM(x) AS n`) has no known type: no worse a guess than its other columns.
      return (fit === undefined && !written) || outer ? COMPARED.unsure : COMPARED.fits;
    };
  }

  /** The query at the cursor reads one table. */
  private get oneTable(): boolean {
    return this.ctx.tablesInScope.filter((t) => !this.isOuter(t)).length === 1;
  }

  /**
   * A column's group `lower` than its own by a guess about what is meant. With a word typed the guess orders the columns that
   * match it and no more: none goes below the tables' names and the functions, an outer query's keep their place.
   */
  private below(own: number, lower: number): number {
    return !this.ctx.prefix ? lower : own >= OUTER ? own : Math.min(lower, 2);
  }

  private family(type: string | undefined): Family | undefined {
    return type === undefined ? undefined : typeFamily(type, this.dialect);
  }

  /** The family the argument being typed takes: a built-in's, or a function of the schema's by its parameter. */
  private argumentFamily(): Family | undefined {
    const call = this.ctx.expected?.call;
    if (!call) return undefined;
    const known = argumentFamily(call.name, call.argument, this.dialect);
    if (known !== undefined || !this.idx) return known;
    const own = this.idx.byName.get(call.name.toLowerCase())?.find((o) => o.kind === "func" || o.kind === "tvf");
    const param = own?.params?.filter((p) => p.name && !p.output).sort((a, b) => a.ordinal - b.ordinal)[call.argument];
    return param && typeFamily(param.type, this.dialect);
  }

  /** A column's group as the argument of a call: one whose type the call cannot take goes last, a key below the quantities in a SUM. */
  private argumentGroup(group: number, wanted: Family | undefined, t: TableInScope, c: ColInfo, references: boolean): number {
    if (wanted === undefined) return group;
    const fit = fits(this.family(c.col?.type ?? this.shown(t, c, undefined, undefined).type), wanted, this.dialect);
    if (fit === false) return COMPARED.misfit;
    if (fit === undefined) return t.isCte || t.isDerived ? group : group + 1;
    return aggregatesQuantity(this.ctx.expected!.call!.name) && (c.col?.pk || references) ? group + 2 : group;
  }

  /** The proposed row's value of the column an upsert sets (`total = |`): `excluded.total`, `VALUES(total)`, `new.total`. */
  private proposedValue(): void {
    const { upsert, assigned } = this.ctx.expected ?? {};
    const other = this.other();
    if (!upsert || !assigned || !other || this.ctx.setTarget) return;
    const column = this.colText({ name: other.name, ...(other.col ? { col: other.col } : {}) });
    const label = upsert === "values" ? `VALUES(${column})` : `${upsert === "excluded" ? "excluded" : this.src(upsert.alias)}.${column}`;
    this.cands.push({ label, kind: "column", detail: "the value that was to be inserted", group: COMPARED.partner, match: [other.name, label], filterText: label });
  }

  /** The column candidate is one of `names` (as written: `o.status`, or bare where one table in scope has it). */
  private isNamed(c: Cand, names: ReadonlySet<string>): boolean {
    const label = c.label.toLowerCase(), bare = label.slice(label.lastIndexOf(".") + 1);
    return names.has(label) || names.has(bare) || (label === bare && this.ctx.tablesInScope.some((t) => names.has(`${(t.alias ?? t.name).toLowerCase()}.${bare}`)));
  }

  /** A table of a query around the one the cursor is in (a correlated subquery sees it). */
  private isOuter(t: TableInScope): boolean {
    this.ownDepth ??= Math.max(0, ...this.ctx.tablesInScope.map((x) => x.depth ?? 0));
    return (t.depth ?? 0) < this.ownDepth;
  }

  /**
   * `keyFirst`: the table's primary-key columns rank first in the group (owner request 2026-12-14; not in a SET list).
   * `placed`: the caller's own group and order for a column, or null to leave it out.
   */
  private columnCands(t: TableInScope, group: number, qualify = false, keyFirst = true, placed?: (c: ColInfo) => { group: number; order: number } | null): void {
    if (qualify && this.hidden(t)) return;
    const { cols, display, obj, idx } = this.columnsOf(t);
    const elsewhere = idx !== undefined && idx !== this.idx;
    const source = sourceText(t, display);
    const prefixWith = qualify ? t.alias ?? this.fullNames.get(t)?.join(".") ?? t.name : undefined;
    const prefixText = qualify ? this.refText(t) : "";
    const compared = this.other() !== null, argument = compared ? undefined : this.argumentFamily();
    const suits = compared ? this.comparedGroup(t, obj, idx) : undefined;
    /** The column's group, and its order in there: with a word typed all that is left of what suits the place less. */
    const place = (c: ColInfo, references: boolean): { group: number; order?: number } => {
      const wanted = suits ? suits(c) : this.argumentGroup(group, argument, t, c, references);
      if (!this.ctx.prefix || (!compared && argument === undefined)) return { group: wanted };
      const first = compared ? wanted <= COMPARED.fits : wanted <= group;
      return { group: wanted === COMPARED.partner ? 0 : group >= OUTER ? group : first ? 1 : this.below(group, wanted), order: wanted * 10 + group };
    };
    const typed = this.ctx.prefix !== "", outnamed = this.outnamed(t), nullKnown = knowsNull(obj, this.dialect), plain = t.isCte || t.isDerived;
    for (const c of cols) {
      const name = c.name;
      // One the word does not match makes no item: of a wide table's that is nearly all of them.
      if (typed && this.match(prefixWith ? [name, `${prefixWith}.${name}`] : [name]) === MATCH_NONE) continue;
      const own = placed?.(c);
      if (own === null) continue;
      const fk = obj && c.col ? fkReference(idx ?? null, obj.id, name) : undefined;
      const label = prefixWith ? `${prefixWith}.${name}` : name;
      const ins = prefixWith ? `${prefixText}.${this.colText(c)}` : this.colText(c);
      const cand: Cand = {
        label, kind: "column", ...(own ?? place(c, fk !== undefined)), match: prefixWith ? [name, label] : [name],
        // A column of a CTE or a derived table (`*` of a table) has its type; NULL or NOT NULL is the table's to say.
        detail: !c.col ? source : `${plain ? c.col.type : columnDetail(c.col, refName(fk), nullKnown)} · ${source}`,
        // The same text as the list row's cells: the type, then the flags (none for a CTE's or derived table's) and source.
        ...(c.col ? { cells: columnCells(c.col.type, plain ? "" : columnFlags(c.col, refName(fk), nullKnown), source) } : {}),
        // Markdown, rendered untrusted: server names escaped (L10). A column's one-row table is built in finalize, and
        // only for the rows the list shows first (EAGER_DOCS); the rest when Monaco shows their details, like an object's.
        ...(c.col ? { doc: columnDoc(`${display}.${name}`, c.col, fk) } : { documentation: `**${mdText(`${display}.${name}`)}**` }),
        // A column of another database counts for itself, never for this database's columns of the same name.
        usageKeys: elsewhere ? [`${display}.${name}`.toLowerCase()] : [name.toLowerCase(), label.toLowerCase()],
      };
      if (outnamed && this.match([name]) === MATCH_NONE) cand.group = IDLE;
      if (c.fromSource) cand.key = `${prefixWith ?? ""}.${nameKey(name, !!c.quoted, this.dialect)}`;
      if (keyFirst && c.col?.pk) cand.pk = true;
      if (prefixWith) cand.filterText = name;
      if (ins !== label) cand.insertText = ins;
      this.cands.push(cand);
    }
  }

  /** A scalar function's candidate (its group aside), kept while its index, its naming and its parameters stay. */
  private functionCand(idx: SchemaIndex, o: SnapObject, bare: boolean): Omit<Cand, "group"> {
    const hit = FUNCTION_CANDS.get(o);
    if (hit && hit.ids === idx.byId && hit.bare === bare && hit.dialect === this.dialect && hit.params === o.params) return hit.cand;
    // T-SQL calls a scalar function by its two-part name: the label is that name in every schema, dbo too, so the
    // sidecar's item for it (always `schema.name`) merges with this one instead of listing the function twice.
    const qualify = RULES[this.dialect].qualifyScalarFunctions;
    const label = bare ? o.name : qualify ? `${o.schema}.${o.name}` : this.labelFor(o);
    const base = bare ? this.nameOf(o) : qualify ? this.insertFor(o, true) : this.insertFor(o);
    const usageKeys = [label.toLowerCase(), `${o.schema}.${o.name}`.toLowerCase()];
    // A T-SQL dbo function used to be listed by its bare name: uses counted under that name still count.
    if (qualify && !bare && this.unqualified(o)) usageKeys.push(o.name.toLowerCase());
    const cand: Omit<Cand, "group"> = {
      label, display: label !== o.name ? o.name : undefined, kind: "func", detail: this.objectDetail(o, !bare),
      isSnippet: true, insertText: `${escSnippet(base)}(${this.paramsSnippet(o)})`, match: [label, o.name], usageKeys, schemaObject: true,
    };
    FUNCTION_CANDS.set(o, { ids: idx.byId, bare, dialect: this.dialect, params: o.params, cand });
    return cand;
  }

  /** The functions of a schema (`schema`, then named bare), or of every one. */
  private userFunctions(idx: SchemaIndex, group: number, bare: boolean, schema?: string): void {
    if (this.typedOpenQuote) return; // a call never follows an opened quote (finalize)
    for (const o of objectsOfKind(idx, "func")) {
      if (schema !== undefined && !sameSchema(idx, o.schema, schema)) continue;
      if (this.ctx.prefix && this.match([o.name, `${o.schema}.${o.name}`]) === MATCH_NONE) continue;
      this.cands.push({ ...this.functionCand(idx, o, bare), group });
    }
  }

  private scalarFunctions(group: number, schema?: string): void {
    if (this.idx) this.userFunctions(this.idx, group, schema !== undefined, schema);
    if (schema === undefined) {
      for (const f of builtinFunctions(this.dialect, this.engine)) {
        const bare = niladicFunctions(this.dialect).has(f);
        this.cands.push({ label: f, kind: "func", detail: "built-in function", group: group + 1, insertText: bare ? f : `${f}($0)`, isSnippet: !bare });
      }
      for (const label of bareValues(this.dialect)) this.cands.push({ label, kind: "func", detail: "built-in value", group: VALUE_GROUP });
      if (hasBooleans(this.dialect)) this.keywords(["TRUE", "FALSE"], VALUE_GROUP);
    }
  }

  /** What joins.ts reads of this statement. */
  private get joinEnv(): SourceEnv {
    return (this._joinEnv ??= {
      text: this.region.text, dialect: this.dialect, idx: this.idx!,
      resolve: (t) => {
        // Not through table(): a database not read yet is the columns' news, where they belong (unread).
        const hit = tableOf(this.idx, t, undefined, this.otherDatabase);
        const target = hit && "obj" in hit ? synonymTarget(hit.idx, hit.obj) : undefined;
        return hit && "obj" in hit && target ? { obj: target, idx: hit.idx } : undefined;
      },
      written: (name, quoted) => this.src(name, quoted), stored: (name) => this.q(name),
    });
  }
  private _joinEnv?: SourceEnv;

  /** A table in scope with its columns and what each shows (joinSources.ts); its name is what the statement calls it. */
  private joinSource(t: TableInScope): OnSource {
    const env = this.joinEnv;
    const hit = t.isCte || t.isDerived ? undefined : env.resolve(t);
    // A large schema's table: its columns, then the keys they may name, are read for the links by name.
    if (hit?.idx.details) hit.idx.details.want(detailsPending(hit.obj) ? [hit.obj] : joinGraph(hit.idx).waitsFor(hit.obj));
    // (Nothing of a database that is not read yet: columnsOf would note it for this list, wherever the cursor is.)
    const unread = !hit && !t.isCte && !t.isDerived && "unread" in (tableOf(this.idx, t, undefined, this.otherDatabase) ?? {});
    const columns = hit ? ownColumns(hit, env) : unread ? []
      : queryColumns(t, env) ?? this.columnsOf(t).cols.map((c): SourceColumn => ({ name: c.name, text: this.colText(c), exact: !!c.col || !!c.quoted }));
    return { ref: this.refText(t), columns, key: t.alias !== undefined ? this.relKey(t.alias, t.aliasQuoted) : this.relKey(t.name, t.quoted), ...(hit ? { obj: hit.obj } : {}) };
  }

  /** The tables of the query the cursor is in between two offsets of its text, before the cursor, first to last. */
  private tablesBetween(from: number, to: number): TableInScope[] {
    const { base } = this.region, level = this.nearestTable()?.depth ?? 0;
    const at = (t: TableInScope) => (t.offset ?? 0) - base;
    return this.ctx.tablesInScope.filter((t) => at(t) >= from && at(t) < Math.min(to, this.ctx.prefixStart - base) && (t.depth ?? 0) === level && !this.hidden(t)).sort((a, b) => at(a) - at(b));
  }

  /** `JOIN <table> <alias> ON <condition>` rows (joins.ts): the alias is one placeholder, so renaming it renames the condition too. */
  private joinItems(schema?: string): void {
    const { ctx, idx, dialect } = this;
    if (!idx) return;
    const T = getStream(this.region.text, dialect).code, { base } = this.region;
    let at = lastStartingBefore(T, ctx.prefixStart - base);
    while (isPunct(T[at], ".")) at -= 2; // `JOIN dbo.|`
    const level = this.tablesBetween(joinReach(T, at, dialect).from, Infinity);
    if (!level.length) return;
    const here = new Set(level.filter((t) => t.isCte).map((t) => this.relKey(t.name, t.quoted)));
    const rows = joinRows({
      env: this.joinEnv, sources: level.map((t) => this.joinSource(t)), words: joinWords(T, at), schema, aliasMask: this.aliasMask,
      ctes: ctx.ctes.filter((c) => !here.has(this.relKey(c.name, c.quoted)) && cteReadable(T, c.bodyOpen, at)).map((c) => ({ name: c.name, quoted: !!c.quoted, source: this.joinSource({ ...c, isCte: true, isDerived: false }) })),
      taken: this.takenNames(),
      written: writtenPairs(T, ctx.statementStart - base, ctx.statementEnd - base, dialect),
      wanted: wantedNames(T, ctx.statementStart - base, ctx.statementEnd - base, dialect, ctx.references ?? new Set()),
      matches: (o) => !ctx.prefix || bestMatch(ctx.prefix, [o.name, `${o.schema}.${o.name}`]) !== MATCH_NONE,
      target: (o) => (schema !== undefined ? this.q(o.name) : this.joinTarget(o)),
    });
    for (const row of rows) this.cands.push({ ...row, kind: "snippet", group: 0 });
  }

  /** After ON: the conditions that join the last table; after `a.x =` nothing but columns, the one it is equal to first. */
  private onItems(): string[] {
    const { ctx, idx, dialect } = this;
    if (!idx) return [];
    const T = getStream(this.region.text, dialect).code;
    let at = lastStartingBefore(T, ctx.prefixStart - this.region.base);
    while (isPunct(T[at], ".")) at -= 2; // `ON o.|`
    const place = onPlace(T, at, dialect, T[lastStartingBefore(T, ctx.prefixStart - this.region.base + ctx.prefix.length) + 1]);
    const reach = place && onReach(T, place.on, dialect);
    if (!place || !reach) return [];
    const joined = this.tablesBetween(T[reach.join].end, T[place.on].start), right = joined.map((t) => this.joinSource(t));
    const left = this.tablesBetween(reach.from, T[reach.join].start).map((t) => this.joinSource(t));
    if (!left.length || !right.length) return [];
    const { rows, columns } = onAnswer(right, left, place, dialect);
    if (ctx.qualifier === undefined) for (const row of rows) this.cands.push({ ...row, kind: "snippet", isSnippet: false, group: 0 });
    // Nothing links the two, right after ON: a table between them, where one table was written right after the JOIN.
    const { base } = this.region, words = joinWords(T, reach.join), target = T[reach.join + 1].start;
    if (ctx.qualifier === undefined && !rows.length && at === place.on && words.length && right.length === 1 && joined[0].offset === target + base) {
      for (const row of betweenRows(right[0], left, {
        env: this.joinEnv, taken: this.takenNames(), aliasMask: this.aliasMask, words, table: (o) => this.joinTarget(o), target, on: T[at].start,
      })) this.cands.push({ ...row, kind: "snippet", group: 0, replaceFrom: row.replaceFrom! + base });
    }
    return columns;
  }

  /**
   * Columns of tables the query does not read, each with the FROM or JOIN it needs (columnFirst.ts), from two letters on.
   * Below every column in scope, and below the functions and words a first few letters mean more often.
   */
  private foreignItems(qualifier?: string): void {
    const { ctx, idx, dialect } = this;
    const { text, base } = this.region;
    if (this.foreign === "no" || !idx || ctx.body || ctx.prefix.length < (this.foreign === "letters" ? FOREIGN_LETTERS : qualifier === undefined ? 1 : 0)) return;
    let T = getStream(text, dialect).code;
    // An opened quote (`[Li|`) belongs to the word, as long as it did not swallow what follows on the line.
    const start = ctx.prefixStart - base - (this.openQuote ? 1 : 0);
    let word = lastStartingBefore(T, start + 1);
    // Ctrl+Space right after `c.`: the word to come, so the place is read as with one.
    if (!ctx.prefix && !this.openQuote && T[word]?.start !== start) T = [...T.slice(0, ++word), { kind: "ident", start, end: start, upper: "", value: "" }, ...T.slice(word)];
    // `full|(1)`, `full|.x`: the word is a function's or a table's name.
    if (isPunct(T[word + 1], "(") || isPunct(T[word + 1], ".")) return;
    if (T[word]?.start !== start || (T[word].open && T[word].end > ctx.prefixStart - base + ctx.prefix.length)) return;
    let alias: { name: string; quoted: boolean } | undefined;
    let at = word - 1;
    if (qualifier !== undefined) {
      const q = T[word - 2];
      if (!q || (q.kind !== "ident" && q.kind !== "qident") || isPunct(T[word - 3], ".") || !plainAlias(q.value)) return;
      const key = this.relKey(q.value, q.kind === "qident");
      if (ctx.tablesInScope.some((t) => this.relKey(t.alias ?? t.name, t.alias !== undefined ? t.aliasQuoted : t.quoted) === key) || ctx.ctes.some((c) => this.relKey(c.name, c.quoted) === key)) return;
      if (this.schemaNamed(qualifier) !== undefined || idx.databases.some((d) => sameSchema(idx, d, qualifier))) return;
      alias = { name: q.value, quoted: q.kind === "qident" };
      at = word - 3;
    }
    if (!valueStarts(T, at, dialect)) return;
    const place = placeFor(text, T, at, word, ctx.statementStart - base, ctx.statementEnd - base, dialect);
    if (!place) return;
    const wanted = wantedNames(T, ctx.statementStart - base, ctx.statementEnd - base, dialect, ctx.references ?? new Set(), word);
    // The list names its columns with aliases: a word without one is no column of another table. Ctrl+Space asks all the same.
    if (place.kind === "from" && !alias && wanted.length && this.foreign === "letters") return;
    // What the joins do to the query's tables, and the names that a join would make mean two things.
    const sides = place.kind === "join" ? joinSides(T, place) : [], names = place.kind === "join" ? levelNames(T, place, word, dialect) : undefined;
    if (!sides || (place.kind === "join" && !names)) return;
    this.typedOpenQuote = false;
    const all = place.kind === "from" ? [] : ctx.tablesInScope.filter((t) => (t.offset ?? -1) - base > T[place.from].start && (t.offset ?? 0) - base < T[place.after].end && !this.hidden(t)).sort((x, y) => x.offset! - y.offset!)
      .map((t) => {
        const source = this.joinSource(t), at = t.offset! - base;
        const side = sides.find((x) => at >= T[x.from].start && at < (T[x.to]?.start ?? Infinity));
        return { ...source, nullable: !!side?.nullable, known: source.obj ? !detailsPending(source.obj) : source.columns.length > 0, start: !!side && !side.gone };
      });
    const ctes = place.kind === "from" ? ctx.ctes.filter((c) => c.columns?.length && cteReadable(T, c.bodyOpen, word)) : [];
    const asked: ForeignPlace = {
      env: this.joinEnv, place, prefix: ctx.prefix, alias, sources: all.filter((x) => x.start), all: all satisfies LevelSource[],
      names, counts: place.kind === "join" && countsRows(T, place, dialect),
      wanted,
      bare: place.kind === "from" ? bareColumns(T, word, place, dialect) : new Set(),
      taken: this.takenNames(), usage: this.usage,
      aliasFor: (o, taken) => (this.autoAlias ? suggestAlias(o.name, taken, this.aliasMask) : undefined),
      named: namedTables(T, ctx.statementStart - base, ctx.statementEnd - base, (t) => { const h = this.joinEnv.resolve(t); return h && h.idx === idx ? h.obj : undefined; }),
      ctes: ctes.map((c, i): SnapObject => ({
        id: -1 - i, schema: "", name: c.name, kind: "table", columns: c.columns!.map((name, k) => ({ name, type: "", nullable: true, identity: false, computed: false, pk: false, ordinal: k + 1 })),
      })),
      table: (o) => (o.id < 0 ? this.src(o.name, ctes[-1 - o.id].quoted) : this.joinTarget(o)),
      column: (o, c) => (this.openQuote ? quoteWith(this.openQuote, c.name) : o.id < 0 ? this.src(c.name, ctes[-1 - o.id].quotedColumns?.includes(c.name)) : this.q(c.name)),
    };
    const rows = foreignColumns(asked);
    this.typedOpenQuote = this.openQuote !== "";
    this.searching = !!asked.searching;
    const labelOf = (r: ForeignColumn, name = r.obj.name) => `${r.column.name} — ${name}${r.by ? ` (${r.by})` : ""}`;
    const labels = new Map<string, number>();
    for (const r of rows) labels.set(labelOf(r).toLowerCase(), (labels.get(labelOf(r).toLowerCase()) ?? 0) + 1);
    // The first row is what Tab takes: only where an alias says the table, or there is one such column and its letters begin
    // no function tier 1 lists and are no other one's whole name, but for the column of that very name. Every other guess stands
    // below all else, the surest first (list.ts).
    const one = !alias && rows.length === 1 && !asked.searching && ctx.prefix.length >= LEAD_LETTERS && !startsCommonWord(ctx.prefix, builtinFunctions(dialect, this.engine))
      && (!isBuiltin(ctx.prefix, dialect) || rows[0].column.name.toLowerCase() === this.prefixLower);
    rows.forEach((r, order) => {
      const cte = r.obj.id < 0, path = cte ? r.obj.name : `${r.obj.schema}.${r.obj.name}`, leads = (!!alias || one) && !r.several;
      this.cands.push({
        // The list shows one row of a label: tables of one name say their schema.
        label: labels.get(labelOf(r).toLowerCase())! > 1 ? labelOf(r, path) : labelOf(r), kind: "column",
        detail: `${cte ? "CTE" : `${path} · ${r.column.type}`} · adds ${r.adds.replace(/\s*\n\s*/g, " ")}${r.several ? ` · several rows per ${r.several}` : ""}`,
        insertText: r.text, match: [r.column.name], usageKeys: [path.toLowerCase()], order, group: leads ? 4 : 99, ...(leads ? {} : { m: MATCH_SUBSTRING }),
        ...(cte ? {} : { doc: columnDoc(`${path}.${r.column.name}`, r.column, fkReference(idx, r.obj.id, r.column.name)) }),
        adds: {
          at: T[place.after].end + base, text: place.close + place.gap + r.adds, here: place.after === word, leads,
          ...(r.also.length ? { also: r.also.map((x) => ({ at: x.at + base, text: x.text })) } : {}),
        },
      });
    });
  }

  /** Names no generated alias may take: every table's and CTE's in scope (lower case). */
  private takenNames(): Set<string> {
    const { tablesInScope, ctes } = this.ctx;
    return new Set([...tablesInScope.map((t) => (t.alias ?? t.name).toLowerCase()), ...ctes.map((c) => c.name.toLowerCase())]);
  }

  /** A table as it is written after JOIN: with its schema where its name alone does not reach it. */
  private joinTarget(o: SnapObject): string {
    // A CTE of the same name stands for it: with its schema it is the table.
    const hidden = o.id >= 0 && this.ctx.ctes.some((c) => this.relKey(c.name, c.quoted) === this.relKey(o.name, true));
    return this.isDefault(o.schema) && !hidden ? this.q(o.name) : `${this.q(o.schema)}.${this.q(o.name)}`;
  }

  /** The columns that come next in a join's condition (`ref.column`), before the rest of those listed since `from`. */
  private columnsFirst(from: number, wanted: readonly string[], ref?: string): void {
    if (!wanted.length) return;
    const order = new Map(wanted.map((w, i) => [w, i]));
    for (let i = from; i < this.cands.length; i++) {
      const c = this.cands[i];
      const at = c.kind === "column" ? order.get(ref === undefined ? c.insertText ?? c.label : `${ref}.${c.insertText ?? c.label}`) : undefined;
      if (at !== undefined) Object.assign(c, { group: 0, order: 100 + at, pk: undefined });
      else if (c.kind === "column" && c.group === 0) c.order = (c.order ?? 0) + 200;
    }
  }

  /**
   * Statement templates, offered only while the prefix starts one of their words (`ins` → INSERT…, never `t` or `u`
   * matching inside EXECUTE). The filter text is that word, not the prefix itself: a filter equal to the prefix gave
   * Monaco a perfect score and put the templates above a column the user was typing mid-statement.
   * None ends in a `;`: the statement mostly goes on after it (owner, 2026-12-28).
   * `only`: the words that can start one here (a CQL batch takes nothing but writes).
   */
  private statementTemplates(only?: readonly string[]): void {
    const prefix = this.ctx.prefix.toLowerCase();
    const add = (label: string, insertText: string, match: string[]) => {
      if (only && !only.includes(match[0])) return;
      const word = prefix ? match.find((m) => m.toLowerCase().startsWith(prefix)) : match[0];
      if (word === undefined) return;
      this.cands.push({ label, kind: "snippet", detail: "statement template", insertText, isSnippet: true, filterText: word, group: 0, match });
    };
    add("INSERT INTO … VALUES …", "INSERT INTO ${1:table} (${2:columns})\nVALUES ($0)", ["INSERT", "INSERT INTO", "ins"]);
    add("UPDATE … SET … WHERE …", "UPDATE ${1:table}\nSET ${2:column} = ${3:value}\nWHERE $0", ["UPDATE", "upd"]);
    const call = RULES[this.dialect].call;
    if (call) add(call.label, call.insertText, call.match);
    add("ALTER TABLE …", "ALTER TABLE ${1:table_name} $0", ["ALTER", "ALTER TABLE", "alt"]);
    add("SELECT … FROM …", "SELECT * FROM $0", ["SELECT", "ssf"]);
    add("DELETE FROM … WHERE …", "DELETE FROM ${1:table_name} WHERE $0", ["DELETE", "del"]);
  }

  private expression(clause: string): void {
    this.ofRows = true;
    const tables = this.ctx.tablesInScope;
    // A SET target (the scanner kept only the written table): its columns, bare (audit M9). T-SQL may assign a
    // variable there too (`UPDATE t SET @x = col`).
    if (clause === "set" && this.ctx.setTarget) {
      // Not key first: a key column is the one least likely to be set (updateExpansion leaves it out too).
      for (const t of tables) this.columnCands(t, 1, false, false);
      if (this.dialect === "tsql") this.variables(4);
      if (this.ctx.atSetTarget) this.updateExpansion();
      return;
    }
    const multi = this.severalNames;
    // A table the user gave an alias is referred to through it (`FROM emp e WHERE |` → `e.id`), also when it is the only
    // one. Not in SET: an UPDATE / ON CONFLICT / ON DUPLICATE KEY target column cannot be qualified on PostgreSQL,
    // SQLite and DuckDB.
    const qualify = (t: TableInScope) => multi || (t.alias !== undefined && clause !== "set");
    const nearest = this.nearestTable();
    this.proposedValue();
    // The join graph knows the partner of a join's column (joins.ts); elsewhere comparedGroup asks it.
    const next = clause === "on" ? this.onItems() : [];
    // GROUP BY: the select list's non-aggregated columns first. Each is one item — the column itself, ranked first —
    // not a second copy beside it (a column the tables in scope do not list still gets an item of its own).
    let grouped: Map<string, string> | undefined;
    if (clause === "groupBy" && this.ctx.nonAggregatedColumns?.length) {
      const nonAgg = this.ctx.nonAggregatedColumns;
      this.cands.push({
        label: "(all non-aggregated columns)",
        kind: "snippet",
        detail: `${nonAgg.length} non-aggregated column${nonAgg.length > 1 ? "s" : ""}`,
        insertText: nonAgg.join(", "),
        group: 0,
        order: 0,
        match: ["(all non-aggregated columns)", nonAgg[0]],
      });
      grouped = new Map(nonAgg.map((c) => [c.toLowerCase(), c]));
    }
    // Not inside an aggregate in HAVING (`HAVING SUM(|`): it reads the rows, before the select list is worked out.
    const call = clause === "having" ? this.ctx.expected?.call?.name : undefined;
    const compared = clause === "having" ? this.ctx.expected?.column : undefined;
    for (const a of (call && isOfRows(call.toUpperCase(), this.dialect) ? undefined : this.ctx.selectAliases) ?? []) {
      // (`tot > |`: anything but itself.)
      const itself = compared && compared.qualifier === undefined && nameKey(compared.name, compared.quoted, this.dialect) === nameKey(a.name, a.quoted, this.dialect);
      this.cands.push({ label: a.name, kind: "column", detail: "select-list alias", group: itself ? COMPARED.misfit : 0, order: 2, insertText: this.src(a.name, a.quoted) });
    }
    const first = this.cands.length;
    // The query's own FROM first; the columns and names of the queries around it after all of that and the variables (OUTER).
    for (const t of tables) this.columnCands(t, t === nearest ? 1 : this.isOuter(t) ? OUTER : 2, qualify(t));
    this.columnsFirst(first, next);
    if (grouped) {
      const promote = (c: Cand) => { c.group = 0; c.order = 1; };
      // A bare select-list column one table in scope has (`SELECT status … FROM orders o GROUP BY |`) is that table's
      // column item (`o.status`), not a second item beside it (M22).
      const byBare = new Map<string, Cand[]>();
      for (let i = first; i < this.cands.length; i++) {
        const c = this.cands[i];
        if (c.kind !== "column") continue;
        const key = c.label.toLowerCase();
        if (grouped.has(key)) { grouped.delete(key); promote(c); continue; }
        const bare = key.slice(key.lastIndexOf(".") + 1);
        let list = byBare.get(bare);
        if (!list) byBare.set(bare, (list = []));
        list.push(c);
      }
      for (const key of [...grouped.keys()]) {
        const only = !key.includes(".") ? byBare.get(key) : undefined;
        if (only?.length === 1) { grouped.delete(key); promote(only[0]); }
      }
      for (const col of grouped.values()) {
        this.cands.push({ label: col, kind: "column", detail: "non-aggregated column", insertText: col, group: 0, order: 1 });
      }
    }
    if (clause === "orderBy" && this.ctx.selectedColumns) {
      // The names the select list gives come first (group 0), then its plain columns, then the rest.
      const selected = new Set(this.ctx.selectedColumns.map((c) => c.toLowerCase()));
      for (let i = first; i < this.cands.length; i++) if (this.cands[i].kind === "column") this.cands[i].group = this.isNamed(this.cands[i], selected) ? 1 : this.below(this.cands[i].group, this.cands[i].group + 1);
    }
    // What the list names already is not meant again.
    if (this.ctx.listedColumns) {
      const listed = new Set(this.ctx.listedColumns);
      for (const c of this.cands) if (c.kind === "column" && this.isNamed(c, listed)) c.group = this.below(c.group, COMPARED.misfit);
    }
    if (clause === "select") for (const t of tables) this.allColumnsCand(t, qualify(t));
    this.foreignItems();
    // A one-table SET list the scanner keeps every source of (MySQL / MariaDB, whose UPDATE may join tables).
    if (clause === "set" && this.ctx.atSetTarget && tables.length === 1) this.updateExpansion();
    if ((clause === "select" || clause === "groupBy" || clause === "orderBy") && tables.some((t) => !t.isCte && !t.isDerived)) this.pickerCand();
    for (const t of tables) {
      if (this.hidden(t)) continue;
      if (t.alias) {
        const target = t.isDerived ? "derived table" : t.schema ? `${t.schema}.${t.name}` : t.name;
        this.cands.push({ label: t.alias, kind: "alias", source: true, detail: `alias · ${target}`, group: this.outnamed(t) ? IDLE : this.isOuter(t) ? OUTER : 3, insertText: this.refText(t) });
      } else {
        this.cands.push({ label: this.fullNames.get(t)?.join(".") ?? t.name, kind: t.isCte ? "cte" : "table", source: true, detail: t.isCte ? "CTE" : "table in scope", group: this.outnamed(t) ? IDLE : this.isOuter(t) ? OUTER : 3, insertText: this.refText(t) });
      }
    }
    this.variables(4);
    this.scalarFunctions(tables.some((t) => this.isOuter(t)) ? OUTER + 1 : 5);
    this.expressionSnippets(clause);
    // SQLite's `a IS |` takes any value, NULL before all.
    const written = this.ctx.follow?.written ?? [];
    if (this.ctx.follow?.state === "value" && (written.at(-1) === "IS" || (written.at(-1) === "NOT" && written.at(-2) === "IS"))) this.keywords(["NULL", "NOT NULL"], 0);
    this.keywords(clauseKeywords(clause, this.dialect, this.engine), 8);
    if (this.ctx.follow?.state === "value") this.keywords(["SELECT", "WITH", ...(this.dialect === "oracle" ? ["LEVEL", "ROWNUM", "PRIOR", "CONNECT_BY_ROOT"] : [])], 8);
  }

  /** Item 8: "Pick columns…", which opens the column picker (editorActions pickColumnsIn) instead of inserting text. */
  private pickerCand(): void {
    if (!this.idx) return;
    this.cands.push({
      label: "Pick columns…", kind: "snippet", detail: "choose columns with their types", group: 6, order: 9, insertText: "",
      action: "pickColumns", match: ["Pick columns…", "pick", "columns"],
    });
  }

  /**
   * Item 8: `UPDATE t SET |` → every column that can be set (not an identity, computed or key column), one a line as
   * `col = ${n:col}` with its type, nullability and default as a comment.
   */
  private updateExpansion(): void {
    const target = this.dmlTarget();
    if (!target || this.ctx.prefix) return;
    const { cols } = this.columnsOf(target);
    // Catalog columns only (a CTE's or derived table's carry no type): the ones that can be set.
    const settable = cols.filter((c): c is ColInfo & { col: SnapColumn } => !!c.col && !c.col.identity && !c.col.computed && !c.col.pk);
    if (settable.length < 2) return;
    const last = settable.length - 1;
    const text = settable.map((c, i) => {
      const name = escSnippet(this.colText(c));
      return `${i ? "\t" : ""}${name} = \${${i + 1}:${escSnippet(c.name)}}${i < last ? "," : ""}\t${escSnippet(columnComment(c.col))}`;
    }).join("\n") + "\n$0"; // the cursor ends below the comments: a WHERE typed there is code, never comment text
    this.cands.push({
      label: "(all columns) = …", kind: "snippet", detail: `${settable.length} columns, one a line, typed`, group: 2, isSnippet: true,
      insertText: text, match: ["(all columns) = …", "all"],
    });
  }

  /**
   * Item 8: CASE and OVER (…) as snippets, offered while the prefix starts their word (like the statement templates:
   * never ranked above a column the user is typing).
   */
  private expressionSnippets(clause: string, afterValue = false): void {
    const prefix = this.ctx.prefix.toUpperCase();
    if (!prefix) return;
    const add = (label: string, insertText: string, word: string, detail: string) => {
      if (!word.startsWith(prefix)) return;
      this.cands.push({ label, kind: "snippet", detail, insertText, isSnippet: true, filterText: word, group: 7, match: [word, label] });
    };
    // CASE starts a value, OVER follows one.
    if (!afterValue) add("CASE WHEN … THEN … ELSE … END", "CASE\n\tWHEN ${1:condition} THEN ${2:result}\n\tELSE ${3:other}\nEND$0", "CASE", "searched CASE");
    if (!afterValue) add("CASE … WHEN … THEN … END", "CASE ${1:expression}\n\tWHEN ${2:value} THEN ${3:result}\n\tELSE ${4:other}\nEND$0", "CASE", "simple CASE");
    if (afterValue || ((clause === "select" || clause === "orderBy") && this.ctx.follow?.state !== "value"))
      add("OVER (PARTITION BY … ORDER BY …)", "OVER (PARTITION BY ${1:column} ORDER BY ${2:column})$0", "OVER", "window");
  }

  /**
   * One item that inserts every column of `t` (`o.a, o.b, …`, qualified when several tables are in scope, or after a
   * typed `o.` its first column bare): an explicit list instead of `*`.
   */
  private allColumnsCand(t: TableInScope, qualify: boolean, afterQualifier = false): void {
    if (!afterQualifier && this.hidden(t)) return;
    const { cols } = this.columnsOf(t);
    if (cols.length < 2) return;
    const ref = this.refText(t);
    const names = cols.map((c) => this.colText(c));
    const text = afterQualifier ? [names[0], ...names.slice(1).map((n) => `${ref}.${n}`)].join(", ")
      : qualify ? names.map((n) => `${ref}.${n}`).join(", ") : names.join(", ");
    const who = t.alias ?? this.fullNames.get(t)?.join(".") ?? t.name;
    this.cands.push({
      label: afterQualifier ? "(all columns)" : `(all columns of ${who})`, kind: "snippet", detail: `${cols.length} columns`,
      insertText: text, group: 6, match: ["(all columns)", `(all columns of ${who})`, "all", "*"],
      documentation: mdCode(text.length > 300 ? `${text.slice(0, 300)}…` : text),
    });
  }

  private argValue(): void {
    this.variables(1);
    this.scalarFunctions(5);
    this.keywords(argValueKeywords(this.ctx.clause, this.dialect), 8);
  }

  private execArgs(): void {
    // Positional arguments only (MySQL `CALL p(|`): a value goes here, as in a function call (audit M19).
    if (RULES[this.dialect].namedArguments === null) {
      this.argValue();
      return;
    }
    const idx = this.idx;
    const target = this.ctx.execTarget ?? "";
    const parts = target.split(".");
    const name = parts[parts.length - 1];
    const schema = parts.length >= 2 ? parts[parts.length - 2] : undefined;
    const db = parts.length >= 3 ? parts[parts.length - 3] : undefined;
    const obj = this.detailed(idx, idx && parts.length < 4 && (!db || sameSchema(idx, db, idx.database)) ? findObject(idx, name, schema, KIND_SETS.callable) : undefined, "parameters");
    if (obj) {
      const used = new Set((this.ctx.execArgsUsed ?? []).map((u) => u.toLowerCase()));
      const style = RULES[this.dialect].namedArguments;
      const arrow = style === "arrow";
      // Positional-only arguments: no parameter names to offer.
      const params = style === null ? [] : (obj.params ?? []).filter((p) => p.name && !used.has(p.name.toLowerCase())).sort((a, b) => a.ordinal - b.ordinal);
      for (const p of params) {
        const pname = !arrow && !p.name.startsWith("@") ? `@${p.name}` : p.name;
        const detail = `${p.type}${p.hasDefault ? " = default" : ""}${p.output ? " OUTPUT" : ""}`;
        const c: Cand = { label: pname, kind: "parameter", detail, group: 1, order: p.ordinal };
        if (arrow) c.insertText = `${pname} => `;
        else if (p.output) { c.insertText = `${escSnippet(pname)} = \${1:${escSnippet(pname)}} OUTPUT`; c.isSnippet = true; }
        else c.insertText = `${pname} = `;
        this.cands.push(c);
      }
      if (used.size === 0 && params.length > 1) {
        let n = 0;
        const body = params.map((p) => {
          const pname = !arrow && !p.name.startsWith("@") ? `@${p.name}` : p.name;
          n++;
          if (arrow) return `${escSnippet(pname)} => \${${n}:${escSnippet(p.type)}}`;
          return p.output ? `${escSnippet(pname)} = \${${n}:${escSnippet(pname)}} OUTPUT` : `${escSnippet(pname)} = \${${n}:${escSnippet(p.type)}}`;
        }).join(", ");
        const first = params[0].name;
        this.cands.push({
          label: "(all parameters)", kind: "snippet", detail: obj.name, group: 2, insertText: body, isSnippet: true,
          filterText: first, match: [first, "(all parameters)"],
        });
      }
    }
    this.variables(4);
    this.keywords(execArgsKeywords(this.dialect), 8);
  }

  private types(schema?: string): void {
    if (schema === undefined) {
      for (const t of dataTypes(this.dialect)) {
        const c: Cand = { label: t.name, kind: "type", detail: "data type", group: 1 };
        if (t.snippet) { c.insertText = t.snippet; c.isSnippet = true; }
        this.cands.push(c);
      }
    }
    const idx = this.idx;
    if (idx) {
      for (const o of objectsOfKind(idx, "type")) {
        if (schema !== undefined && !sameSchema(idx, o.schema, schema)) continue;
        this.cands.push(this.objectCand(o, schema !== undefined, 2));
      }
    }
    if (schema === undefined) this.keywords(declareKeywords(this.dialect), 8);
  }

  private databases(): void {
    const idx = this.idx;
    if (!idx) return;
    const seen = new Set<string>();
    for (const d of [idx.database, ...idx.databases]) {
      const key = idx.nameMatch === "ignoreCase" ? d.toLowerCase() : d;
      if (!d || seen.has(key)) continue;
      seen.add(key);
      this.cands.push({ label: d, kind: "database", detail: sameSchema(idx, d, idx.database) ? "database (current)" : "database", group: 1, insertText: this.q(d) });
    }
  }

  /** The table a DML statement writes: the INSERT target, else the first reference (UPDATE t, DELETE FROM t, MERGE INTO t). */
  private dmlTarget(): TableInScope | undefined {
    const t = this.ctx.insertTarget;
    if (t) {
      const name = this.relKey(t.name, t.quoted), schema = t.schema === undefined ? undefined : this.relKey(t.schema, t.schemaQuoted);
      const database = this.relKey(t.database ?? "", t.databaseQuoted);
      return this.ctx.tablesInScope.find((x) => this.relKey(x.name, x.quoted) === name && this.relKey(x.database ?? "", x.databaseQuoted) === database && (schema === undefined || this.relKey(x.schema ?? "", x.schemaQuoted) === schema))
        ?? { ...t, isCte: false, isDerived: false };
    }
    return this.ctx.tablesInScope.find((x) => !x.isDerived);
  }

  private insertTargetObject(): SnapObject | undefined {
    const t = this.ctx.insertTarget;
    // Oracle `INSERT INTO emp@remote (|`: another database's table, whose columns are unknown, never the local EMP.
    if (!t || !this.idx || t.remote) return undefined;
    const cte = t.schema === undefined ? this.ctx.ctes.find((c) => this.relKey(c.name, c.quoted) === this.relKey(t.name, t.quoted)) : undefined;
    if (cte) return { id: -1, schema: "", name: cte.name, kind: "view", columns: (cte.columns ?? []).map((name, i) => ({ name, type: "", nullable: true, identity: false, computed: false, pk: false, ordinal: i + 1 })) };
    const hit = this.table({ ...t, isCte: false, isDerived: false }, KIND_SETS.dml);
    return hit && this.detailed(hit.idx, hit.obj);
  }

  private insertColumns(): void {
    const obj = this.insertTargetObject();
    if (!obj) return;
    const used = new Set((this.ctx.insertColumnList ?? []).map((c) => this.colKey(c)));
    const rest: string[] = [];
    // In the table's order, which is how a column list is written; a typed letter has an order of its own.
    for (const [order, col] of (obj.columns ?? []).entries()) {
      if (col.computed || used.has(this.colKey(col.name))) continue;
      const c: Cand = { label: col.name, kind: "column", detail: col.type ? columnDetail(col) : "column", group: col.identity ? 3 : 1, ...(this.ctx.prefix ? {} : { order }) };
      if (col.type) c.cells = columnCells(col.type, columnFlags(col));
      const ins = this.q(col.name);
      if (ins !== col.name) c.insertText = ins;
      this.cands.push(c);
      if (!col.identity) rest.push(ins);
    }
    if (rest.length > 1) {
      this.cands.push({ label: "(all columns)", kind: "snippet", detail: `${rest.length} columns`, group: 2, insertText: rest.join(", "), filterText: rest[0], match: [rest[0], "(all columns)"] });
      this.pickerCand();
    }
  }

  private values(): void {
    this.rowSnippets();
    this.keywords(valuesKeywords(this.dialect), 8);
  }

  /** The rest of an INSERT as one item: its values, with the column list where none is written. `listed`: it needs that list (CQL). */
  private rowSnippets(listed = false): void {
    const obj = this.insertTargetObject();
    if (obj) {
      const explicit = this.ctx.insertColumnList;
      const names = explicit && explicit.length
        ? explicit
        : (obj.columns ?? []).filter((c) => !c.identity && !c.computed).map((c) => c.name);
      if (names.length) {
        const ph = names.map((n, i) => `\${${i + 1}:${escSnippet(n)}}`).join(", ");
        if (explicit || !listed) this.cands.push({ label: "VALUES (…)", kind: "snippet", detail: `${names.length} values for ${obj.name}`, group: 0, insertText: `VALUES (${ph})`, isSnippet: true, filterText: "VALUES", match: ["VALUES"] });
        if (!explicit) {
          const cols = names.map((n) => escSnippet(this.q(n))).join(", ");
          this.cands.push({ label: "(columns) VALUES (…)", kind: "snippet", detail: `column list + values for ${obj.name}`, group: 0, order: 1, insertText: `(${cols}) VALUES (${ph})`, isSnippet: true, filterText: "VALUES", match: ["VALUES", "("] });
        }
        // Item 8: one column a line, each with its type, nullability and default as a comment.
        const byName = new Map((obj.columns ?? []).map((c) => [this.colKey(c.name), c]));
        const note = (n: string) => { const c = byName.get(this.colKey(n)); return c ? `\t${escSnippet(columnComment(c))}` : ""; };
        const last = names.length - 1;
        const valueLines = names.map((n, i) => `\t\${${i + 1}:${escSnippet(n)}}${i < last ? "," : ""}${note(n)}`).join("\n");
        const columnLines = names.map((n, i) => `\t${escSnippet(this.q(n))}${i < last ? "," : ""}${note(n)}`).join("\n");
        this.cands.push({
          label: explicit ? "VALUES (…) with column types" : "(columns) VALUES (…) with column types", kind: "snippet",
          detail: `one ${explicit ? "value" : "column"} a line, typed`, group: 0, order: 2, isSnippet: true, filterText: "VALUES", match: ["VALUES", "("],
          insertText: explicit ? `VALUES (\n${valueLines}\n)` : `(\n${columnLines}\n) VALUES (\n${valueLines}\n)`,
        });
      }
    }
  }

  /** Qualifier resolution order (§9): aliases, then CTEs, then schemas, then databases. */
  private qualified(q: string): void {
    const clause = this.ctx.clause;
    const idx = this.idx;
    const parts = q.split(".");
    const isTableCtx = clause === "from" || clause === "join" || clause === "update" || clause === "insertInto" || clause === "delete";
    if (!isTableCtx && clause !== "exec" && clause !== "declare" && clause !== "use") {
      // 1. alias / in-scope table name
      const key = this.relKey(q, true); // already as the server reads it (CursorContext.qualifier)
      const t = this.sourceCalled(q);
      if (t) {
        const first = this.cands.length;
        this.columnCands(t, 1);
        if (clause === "on") this.columnsFirst(first, this.onItems(), this.refText(t));
        if (clause === "select") this.allColumnsCand(t, false, true);
        return;
      }
      // 1b. a DML pseudo-table: T-SQL OUTPUT inserted.* / deleted.*, an upsert's excluded.* (PostgreSQL, SQLite, DuckDB)
      const { upsert } = this.ctx.expected ?? {};
      if (parts.length === 1 && (PSEUDO_TABLES[this.dialect].has(key) || (typeof upsert === "object" && this.relKey(upsert.alias) === key))) {
        const target = this.dmlTarget();
        this.proposedRow = true;
        if (target) { this.columnCands(target, 1); return; }
      }
      // 2. CTE
      const cte = this.ctx.ctes.find((c) => this.relKey(c.name, c.quoted) === key);
      if (cte) {
        // Its quoted columns too: they are inserted as written (H7; this path, before FROM is typed, dropped them).
        this.columnCands({
          name: cte.name, isCte: true, isDerived: false, columns: cte.columns,
          ...(cte.quotedColumns ? { quotedColumns: cte.quotedColumns } : {}), ...(cte.quoted ? { quoted: true } : {}),
        }, 1);
        return;
      }
    }
    if (!idx) return;
    // Oracle `seq.|`: a sequence's NEXTVAL / CURRVAL (completion audit Phase 1 item 5).
    if (this.dialect === "oracle" && !isTableCtx) {
      const name = parts[parts.length - 1];
      const sch = parts.length >= 2 ? parts[parts.length - 2] : undefined;
      if (parts.length <= 2 && findObject(idx, name, sch, SEQUENCE_KINDS)) {
        this.words(ORACLE_SEQUENCE_COLUMNS, 1);
        return;
      }
    }
    // 3. schema / 4. database / database.schema
    let schema: string | undefined;
    if (parts.length === 1 && idx.schemas.some((s) => sameSchema(idx, s, parts[0]))) schema = idx.schemas.find((s) => sameSchema(idx, s, parts[0]));
    // (MySQL, ClickHouse: `shop.orders.|` is the table orders, a database holds no schemas.)
    else if (parts.length === 2 && !databaseIsSchema(this.dialect) && sameSchema(idx, parts[0], idx.database)) schema = parts[1] === "" ? idx.defaultSchema : parts[1];
    else if (parts.length === 2 && parts[1] === "" && idx.databases.some((d) => sameSchema(idx, d, parts[0])) && !this.otherDatabase) return;
    if (schema !== undefined) {
      if (isTableCtx) this.tableObjects(schema);
      else if (clause === "exec") this.procs(schema);
      else if (clause === "declare") this.types(schema);
      else {
        this.scalarFunctions(1, schema);
        this.eachObject(idx, KIND_SETS.from, schema, () => 2, (o, m) => this.cands.push(this.objectCand(o, true, 2, m)));
      }
      return;
    }
    if (parts.length === 1 && sameSchema(idx, parts[0], idx.database)) {
      for (const s of idx.schemas) this.cands.push({ label: s, kind: "schema", detail: `schema · ${idx.database}`, group: 1, insertText: this.q(s) });
      // DuckDB resolves catalog.name in the catalog's default schema: `memory.orders` is memory.main.orders.
      if (this.dialect === "duckDb" && isTableCtx) this.tableObjects(idx.defaultSchema);
      return;
    }
    // Another database on the server (item 4): its own snapshot, when the caller has it loaded.
    if (this.crossDatabase(parts, isTableCtx)) return;
    if (parts.length === 1 && idx.databases.some((d) => sameSchema(idx, d, parts[0]))) return; // other database: not in this snapshot
    if (!isTableCtx && clause !== "exec") {
      // 5. a table referenced by name without being in scope (e.g. SELECT dbo.Orders.| before FROM)
      const n = parts.length;
      if (n >= 4) return; // `server.db.schema.t.|` (T-SQL): a linked server's table, whose columns are unknown
      const t: TableInScope = {
        name: parts[n - 1], quoted: true, schemaQuoted: true, databaseQuoted: true, isCte: false, isDerived: false,
        ...(n >= 2 ? { schema: parts[n - 2] } : {}), ...(n >= 3 ? { database: parts[n - 3] } : {}),
      };
      if (this.table(t)) this.columnCands(t, 1);
    }
  }

  /**
   * Item 4: `OtherDb.|` → its schemas, `OtherDb.schema.|` / `OtherDb..|` → its objects (T-SQL); MySQL / MariaDB
   * and ClickHouse `otherdb.|` → its tables (the database is the schema); CockroachDB `OtherDb.|` → its schemas and its
   * public tables (`OtherDb.t` is OtherDb.public.t there). True when the qualifier named another database, also while its
   * snapshot is still loading (then nothing is listed: this database's objects would be wrong there).
   */
  private crossDatabase(parts: string[], isTableCtx: boolean): boolean {
    const idx = this.idx;
    if (!idx || !this.otherDatabase || !["tsql", "mySql", "clickHouse", "cockroachDb"].includes(this.dialect)) return false;
    const isSchema = databaseIsSchema(this.dialect);
    const db = idx.databases.find((d) => sameSchema(idx, d, parts[0]));
    if (!db || sameSchema(idx, db, idx.database) || parts.length > (isSchema ? 1 : 2)) return false;
    const other = this.otherDatabase(db);
    if (other === null) this.unread.add(db);
    if (!other) return true;
    // CockroachDB `other.t.|` in an expression: the table other.public.t, not a schema of its own.
    if (this.dialect === "cockroachDb" && parts.length === 2 && !isTableCtx && !other.schemas.some((s) => sameSchema(other, s, parts[1]))) return false;
    const kinds = isTableCtx ? KIND_SETS.from : this.ctx.clause === "exec" ? KIND_SETS.procs : new Set<ObjectKind>([...KIND_SETS.from, "func"]);
    const list = (schema: string) => {
      // Counted for that database's object, never for this one's of the same name.
      const prefix = isSchema ? "" : `${db}.`.toLowerCase();
      const usage = new Map([...(this.usage ?? [])].filter(([k]) => k.startsWith(prefix) && k.includes(".", prefix.length)).map(([k, n]) => [k.slice(prefix.length), n]));
      this.eachObject(other, kinds, schema, () => 1, (o, m) => {
        const c = this.objectCand(o, true, 1, m);
        c.usageKeys = [`${prefix}${o.schema.toLowerCase()}.${o.name.toLowerCase()}`];
        if (other.details) c.idx = other;
        this.cands.push(c);
      }, usage);
    };
    if (isSchema) list(other.defaultSchema);
    else if (parts.length === 1) {
      for (const s of other.schemas) this.cands.push({ label: s, kind: "schema", detail: `schema · ${db}`, group: 1, insertText: this.q(s) });
      if (this.dialect === "cockroachDb") list("public");
    }
    else list(parts[1] === "" ? other.defaultSchema : parts[1]);
    return true;
  }

  // ---- ranking ----

  /**
   * Ranks every candidate and builds the MAX_ITEMS kept. Ranking reads numbers only — the sortText fields (rank.ts) as two
   * numbers, then the lower-case label —, and an object candidate's detail, insert text, alias and documentation are made
   * for the kept items alone: on a 5,000-table `FROM |`, building all of them and comparing their sort strings was most
   * of the keystroke (2026-11-25 profile: finalize 28 %, garbage collection 20 %, objectCand 12 %; completion audit H9).
   */
  private finalize(objectContext: boolean): Tier1Item[] {
    const prefix = this.ctx.prefix;
    const usage = this.usage && this.usage.size ? this.usage : undefined;
    const scored: Scored[] = [];
    const exactColumns = this.idx?.nameMatch === "exact";
    const exactSchemas = this.idx !== null && this.idx.nameMatch !== "ignoreCase";
    /** Where each entry is in `scored`: of two equal ones the first stays, at a known place the one that suits it better. */
    const seen = new Map<string, number>();
    const f = this.ctx.special ? undefined : this.ctx.follow;
    const known = f?.state !== undefined;
    for (const c of this.cands) {
      const o = c.obj;
      const fit = known ? c.fit ?? itemFit(f, c.kind) : "fits";
      if (isLeftOut(f, fit, c.kind)) continue;
      // A whole template is too much to write on a guess, and a keyword or a built-in is another word too often (typo.ts).
      if (this.typo && (c.kind === "snippet" || ((c.kind === "keyword" || c.kind === "func" || c.kind === "type") && !o && !c.schemaObject && !typoOfWord(prefix, c.label)))) continue;
      // Inside an opened quote only a name can follow: no keyword, template or call (a table function is one).
      if (this.typedOpenQuote && (c.kind === "keyword" || c.kind === "snippet" || c.isSnippet || o?.kind === "tvf")) continue;
      let m: number;
      let low: string;
      let u = 0;
      let shortest: number;
      let twin: number | undefined;
      // Whether a match string is the word typed, whole (`Status` for `status`), and accepting it says something: an action is
      // no word, a table in scope is there already by its alias or name, and a function must be able to stand there.
      let typedWhole = false;
      if (o) {
        m = c.m ?? this.objectMatch(o, !!c.bare);
        if (m === MATCH_NONE) continue;
        // The label is the object's name or `schema.name` (objectCand); it was matched on both.
        const k = objKeys(o);
        low = c.label === o.name ? k.name : k.qualified;
        if (usage) u = c.usageKeys ? usage.get(c.usageKeys[0]) ?? 0 : Math.max(usage.get(low) ?? 0, usage.get(k.qualified) ?? 0, usage.get(k.name) ?? 0);
        shortest = o.name.length;
        typedWhole = k.name === this.prefixLower;
      } else {
        const match = c.match ?? [c.label];
        m = c.m ?? this.match(match);
        if (m === MATCH_NONE) continue;
        low = c.label.toLowerCase();
        // Two columns whose names differ only in case are two where the server tells them apart (`"Id"` and id), and so are
        // two schemas or databases; two the statement writes as `Id` and `id` are one where an unquoted name folds.
        const apart = c.kind === "column" ? exactColumns : (c.kind === "schema" || c.kind === "database") && exactSchemas;
        const dedupe = `${c.kind}|${apart ? c.key ?? c.label : low}|${c.detail ?? ""}`;
        twin = seen.get(dedupe);
        if (twin !== undefined && !known) continue;
        if (twin === undefined) seen.set(dedupe, scored.length);
        if (usage) for (const key of c.usageKeys ?? [low]) u = Math.max(u, usage.get(key) ?? 0);
        shortest = Infinity;
        for (const x of match) {
          if (x.length < shortest) shortest = x.length;
          if (prefix && x.length === prefix.length && !c.action && x.toLowerCase() === prefix.toLowerCase()) typedWhole = true;
        }
      }
      if (typedWhole && c.source) { typedWhole = false; c.group = Math.max(c.group, IDLE); }
      else if (typedWhole && this.ofRows && c.kind === "func" && cannotStand(c.label, this.ctx, this.dialect)) typedWhole = false;
      // SQL Server writes no `;`: after a blank line a new statement comes before UNION or IN, not before WHERE.
      const later = this.blankLine ? !c.next && c.kind === "keyword" && goesOn(c.label.split(" ")[0]) : !!c.next;
      // An item that opens a dialog stands last once a word is typed, and alone it is not listed: Tab takes the first row.
      // Where a statement reads one table, what goes on with it stands before the next statement's first words too.
      const tier = prefix && c.action ? 7 : known || (this.ctx.single && this.nextStatement && !this.sameLine) ? followRank(fit, later, m, c.kind === "keyword") : c.fit === "unlikely" ? followRank("unlikely", true, m) : c.kind === "keyword" && objectContext && !c.lead ? 1 : 0;
      const rest = prefix ? Math.max(0, shortest - prefix.length) : 0;
      // What is named exactly as typed outranks all the word only starts (`Status` over `StatusId`). Read from the string
      // that is the word, not the shortest one: `or` matched `ord.No` through the alias, and the bare `No` is as long as
      // `or`, which ranked it above the key (OPEN-ITEMS 2026-12-14 (9)).
      const exact = !!prefix && m === MATCH_PREFIX && typedWhole;
      // sortText's fields in its order, widths and caps: tier, word rank, group, key rank, usage (most first), order, rest.
      const uc = Math.max(0, Math.min(999999, Math.floor(u)));
      const k1 = ((((tier * 10 + wordRank(m, exact)) * 100 + Math.min(c.group, 99)) * 3) + keyRank(c.pk)) * 1e6 + (999999 - uc);
      const k2 = Math.min(c.order ?? 0, 9999) * 1000 + Math.min(rest, 999);
      const entry: Scored = { c, k1, k2, low, tier, m, u, rest, exact };
      if (twin === undefined) scored.push(entry);
      else if (k1 < scored[twin].k1) scored[twin] = entry;
    }
    scored.sort((a, b) => a.k1 - b.k1 || a.k2 - b.k2 || (a.low < b.low ? -1 : a.low > b.low ? 1 : 0));
    const kept = prefix && !scored.some((s) => !s.c.action && !s.c.adds) ? scored.filter((s) => !s.c.action) : scored;
    const out: Tier1Item[] = new Array(Math.min(MAX_ITEMS, kept.length));
    for (let i = 0; i < out.length; i++) {
      const s = kept[i];
      const c = s.c;
      if (c.obj) this.fillObject(c);
      const key = sortText({ tier: s.tier, match: s.m, group: c.group, pk: c.pk, exact: s.exact, usage: s.u, order: c.order ?? 0, rest: s.rest, label: c.label });
      out[i] = this.item(c, key, i < EAGER_DOCS);
    }
    return out;
  }

  private item(c: Cand, sortKey: string, eagerDoc: boolean): Tier1Item {
    const item: Tier1Item = { label: c.label, kind: c.kind, sortText: sortKey };
    if (c.display !== undefined && c.display !== c.label) item.display = c.display;
    if (c.schemaObject) item.schemaObject = true;
    if (c.detail !== undefined) item.detail = c.detail;
    if (c.cells) item.cells = c.cells;
    if (c.insertText !== undefined) item.insertText = c.insertText;
    if (c.isSnippet) item.isSnippet = true;
    if (c.action) item.action = c.action;
    if (c.replaceFrom !== undefined) item.replaceFrom = c.replaceFrom;
    if (c.adds) item.adds = c.adds;
    if (c.aliasFor !== undefined && this.aliasTaken) {
      const alias = suggestAlias(c.aliasFor, this.aliasTaken, this.aliasMask);
      item.insertText = `${c.insertText ?? c.label} ${alias}`;
      item.alias = alias;
    } else if (c.alias !== undefined) item.alias = c.alias;
    const uk = c.usageKeys?.[0];
    if (uk !== undefined && uk !== c.label.toLowerCase()) item.usageKey = uk;
    if (c.filterText !== undefined) item.filterText = c.filterText;
    if (c.documentation !== undefined) item.documentation = c.documentation;
    else if (c.doc) {
      if (eagerDoc) item.documentation = c.doc();
      else item.resolveDocumentation = c.doc;
    } else if (c.later) item.loadDocumentation = c.later;
    return item;
  }
}

/**
 * Sorts a large schema's names before the first key is typed after FROM (100,000 objects: about 100 ms), by asking for that
 * list once (store/snapshots.ts calls it a moment after the schema came).
 */
export function warmNames(schema: SchemaIndex): void {
  const text = "SELECT * FROM ";
  complete({ text, offset: text.length, dialect: schema.dialect, schema });
}
