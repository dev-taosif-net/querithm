// Tier-1 completion contract (§9). Synchronous, in the webview, from the cached SchemaSnapshot. Never throws.
import type { CompletionKind, Dialect, Engine, SchemaSnapshot, SnapColumn, SnapFk, SnapObject } from "../../ipc/contract";
import type { Special } from "./breadth";
import type { Expected } from "./expected";
import type { Follow } from "./follow";
import type { Postfix } from "./postfix";
import type { SinglePlace } from "./singleTable";

export type Clause =
  | "select" | "from" | "join" | "on" | "where" | "groupBy" | "having" | "orderBy" | "exec" | "execArgs"
  | "insertInto" | "insertColumns" | "values" | "update" | "set" | "delete" | "declare" | "use" | "unknown";

export interface StarMods { exclude: string[]; rename: [string, string][] }

/** A named select item beside a `*` (TableInScope.starExtra): its name, written quoted or not, after the star or before. */
export interface StarExtra { name: string; quoted?: boolean; after?: boolean }

export interface TableInScope {
  name: string;
  schema?: string;
  database?: string;
  alias?: string;
  isCte: boolean;
  isDerived: boolean;
  /** Column names known from the source text (CTE column list, derived-table projection), when tier 1 can see them. */
  columns?: string[];
  /**
   * The ones of `columns` written quoted in the source text. A source-text column is inserted as written — re-quoting
   * it by catalog rules made Oracle's unquoted `id` into `"id"`, a column that does not exist (completion audit H7).
   */
  quotedColumns?: string[];
  /** Offset of the reference in the source text (used to rank columns of the nearest table first). */
  offset?: number;
  /** The name / schema was written quoted: exact, never folded (D4 S12, dialects that fold unquoted names). */
  quoted?: boolean;
  schemaQuoted?: boolean;
  databaseQuoted?: boolean;
  /** The alias was written quoted. */
  aliasQuoted?: boolean;
  /** A derived table or CTE whose select list is `*`: the tables its query reads (their columns are its columns). */
  starSources?: TableInScope[];
  /** DuckDB modifiers of that `*`: the columns EXCLUDE drops, and RENAME's old → new names. */
  starMods?: StarMods;
  /**
   * The named items beside that `*` (`SELECT total AS y, * …`): columns of their own, before or after the star's as
   * written (OPEN-ITEMS 2026-12-08 (3): they were lost, only the star's columns were offered).
   */
  starExtra?: StarExtra[];
  /** A derived table's or CTE's query: the offset of its `(` in the text the scanner read (a `$$` body's own). */
  bodyOpen?: number;
  /** How deeply nested the query level that names it is (0: the statement's own); an inner name hides an outer one. */
  depth?: number;
  /**
   * Oracle `name@link`, T-SQL `server.db.schema.name`: an object of another server, whose columns are unknown; never
   * resolved here.
   */
  remote?: boolean;
  /** Where the same table stands further out, when this entry stands for those too (scanner.ts tables): each one's depth and offset. */
  merged?: { depth: number; offset: number }[];
}

export interface CursorContext {
  clause: Clause;
  /** Offset of the enclosing statement. */
  statementStart: number;
  statementEnd: number;
  tablesInScope: TableInScope[];
  ctes: { name: string; columns?: string[]; quotedColumns?: string[]; quoted?: boolean; bodyOpen?: number }[];
  /** The name every table reference of the statement goes by, at any level, as a key (nameKey). */
  references?: ReadonlySet<string>;
  /** DECLARE @x and proc params seen above the cursor (T-SQL), plpgsql DECLARE vars (pg). */
  variables: { name: string; type?: string; kind?: "variable" | "parameter" }[];
  /**
   * Text before the last '.', e.g. 'o' in 'o.Ord'; 'dbo' in 'dbo.Ord'; 'SalesDB.dbo' in 'SalesDB.dbo.Ord'. Each name as
   * the server reads it (foldIdentifier): PostgreSQL `Sales.` is 'sales', `"Sales".` is 'Sales'.
   */
  qualifier?: string;
  /** The partial word being typed (without brackets/quotes). */
  prefix: string;
  /** Offset where `prefix` starts (the replace range is [prefixStart, offset)). */
  prefixStart: number;
  /** Proc name after EXEC (T-SQL) or CALL (pg), each name as the server reads it (as `qualifier`). */
  execTarget?: string;
  /** Parameter names already written in the EXEC argument list. */
  execArgsUsed?: string[];
  /** INSERT INTO target for insertColumns/values; `remote`: Oracle `emp@remote`, a T-SQL linked server's table (its columns are unknown). */
  insertTarget?: { name: string; schema?: string; database?: string; quoted?: boolean; schemaQuoted?: boolean; databaseQuoted?: boolean; remote?: boolean };
  /** Cursor is inside a string or comment: offer nothing. */
  inStringOrComment: boolean;
  /**
   * Cursor is inside or right after a number (`> 1.|`): no completion list (completion audit 2026-11-25, H8: the `.`
   * of a decimal opened one, whose next Enter turned `1.5` into `1.5CustomerId`). Signature help still applies.
   */
  inNumber?: boolean;
  /**
   * The cursor is in a PostgreSQL AS / DO `$$` body (the innermost one): the body's text, as the scanner read it, and
   * where it starts in the document. The builder and the editor read the body's own tokens from it, without slicing and
   * comparing the body again per keystroke (code audit 2026-11-26, R4).
   */
  body?: { text: string; base: number };
  /**
   * Finer position inside the clause: 'afterReference' = right after a complete table reference (next is an alias
   * or a clause keyword); 'alias' = after AS (a new name is being typed); 'name' = a new variable/column name is
   * being typed (DECLARE @|, column definitions); 'argValue' = a value position (`@p = |`, inside VALUES (...)).
   */
  slot?: "afterReference" | "alias" | "name" | "argValue";
  /** Explicit INSERT column list, when present, each name as the server reads it (as `qualifier`). */
  insertColumnList?: string[];
  /**
   * The cursor names a SET list's target (`SET |`, `SET a = 1, |`): `tablesInScope` holds only the written table, whose
   * columns are offered bare (completion audit 2026-11-25, M9).
   */
  setTarget?: boolean;
  /** A column to set is named here, whatever is in scope (`SET |`, `SET a = 1, |`). */
  atSetTarget?: boolean;
  /** Aliases the select list defines, for ORDER BY (and GROUP BY and HAVING where the engine allows them). */
  selectAliases?: { name: string; quoted: boolean }[];
  /** Non-aggregated columns extracted from SELECT projection for GROUP BY. */
  nonAggregatedColumns?: string[];
  /** ORDER BY: the select list's plain columns, as they are written there. */
  selectedColumns?: string[];
  /** GROUP BY / ORDER BY: the columns the list names already (lower case, as written). */
  listedColumns?: string[];
  /**
   * A slot of context breadth (breadth.ts; completion audit Phase 1 item 5): DDL / DCL / session statements, hints, date
   * parts, collations, CONVERT styles, sequences. When set, it alone says what the list holds, and the sidecar's tier 2
   * is not asked (it reads none of these slots).
   */
  special?: Special;
  /** What kind of value the place wants, from the tokens before it (expected.ts). */
  expected?: Expected;
  /** A `(` was opened right before the word in a FROM clause (`FROM (|`, `JOIN (|`): a query comes there. */
  opensQuery?: boolean;
  /** What can stand here in a dialect whose statements have one table (singleTable.ts); it alone says what the list holds. */
  single?: SinglePlace;
  /** What can come next, from the tokens before the word (follow.ts); absent in a string or before any statement. */
  follow?: Follow;
  /** The special slot is inside a string literal or a comment (`nextval('|`, `SELECT /*+ |`). */
  specialInText?: boolean;
  /** Right after the `.` of a call or a group (`f(x).|`): no name of the schema goes there, only postfix words. */
  afterOperand?: boolean;
}

/** "These columns hold the values of those", declared by the user; stored names. */
export interface DeclaredJoin { schema: string; table: string; columns: string[]; refSchema: string; refTable: string; refColumns: string[] }

export type NameMatch = "exact" | "exactTables" | "ignoreCase";

/** What accepting a row writes beside the word: a FROM or a JOIN. */
export interface AddedTable {
  at: number;
  text: string;
  here: boolean;
  /** The query's own names that get their table in the same edit (`id` → `o.id`): what is put where, first to last. */
  also?: readonly { at: number; text: string }[];
  /** It may be the list's first row: what is typed says whose column it is. */
  leads: boolean;
}

/**
 * Columns asked for by the first letters of their names, of tables an alias may stand for, of these tables only, those that
 * have the other columns first.
 */
export interface ColumnQuery { prefix: string; alias?: string; ids?: readonly number[]; having?: readonly string[] }

/** A column the sidecar found in a schema sent by name; `tables`: how many have one of its name; `having`: how many of the other columns its table has. */
export interface ColumnHit { obj: SnapObject; column: SnapColumn; tables: number; having: number }

/** The way to the details of a large schema's objects (SchemaSnapshot.namesOnly; store/objectDetails.ts). */
export interface ObjectDetailsSource {
  /** Asks for the details of the objects that have none yet; never waits, and may be called on every keystroke. */
  want(objects: Iterable<SnapObject>): void;
  /** Why an object's details could not be read; undefined while they are on their way. */
  error(o: SnapObject): string | undefined;
  /** Nothing tries again by itself any more; a refresh of the database does. */
  gaveUp?(o: SnapObject): boolean;
  /** Asks for them now, a failed read again too, and resolves once each is read or has failed (with the first reason one has none). */
  load(objects: readonly SnapObject[]): Promise<string | undefined>;
}

/** O(1) lookups over one (profile, database) snapshot. Built once per snapshot version. */
export interface SchemaIndex {
  /** Set for a schema sent by name: an object's columns, parameters and indexes are read when something asks (snapObject.ts detailsPending). */
  details?: ObjectDetailsSource;
  /**
   * The columns of a schema sent by name that start with the letters typed: the sidecar has them all. Undefined, or an
   * earlier answer, while it is asked; the list is built again when it answers (store/columnSearch.ts).
   */
  searchColumns?: (query: ColumnQuery) => readonly ColumnHit[] | undefined;
  profileId: string;
  database: string;
  dialect: Dialect;
  objects: SnapObject[];
  /** lowercase name → objects with that name (any schema). */
  byName: Map<string, SnapObject[]>;
  /** lowercase "schema.name" → object; one per key, so a same-named object of another kind is found through byName. */
  byQualified: Map<string, SnapObject>;
  byId: Map<number, SnapObject>;
  /**
   * How the server compares names once read from the text: `exact` (PostgreSQL, CockroachDB and Oracle after folding an
   * unquoted one, ClickHouse as written), `ignoreCase` (SQL Server, SQLite, DuckDB, MySQL / MariaDB / TiDB by default), or
   * `exactTables` (MySQL / MariaDB with lower_case_table_names = 0: tables, views, databases and aliases exactly, columns
   * and routines in any case). The maps above are keyed in lower case; schemaIndex.ts findObject checks the spelling.
   */
  nameMatch: NameMatch;
  /**
   * Another database of the connection by its name in `databases` (completion Phase 2 C6): its index, or null while nothing
   * of it is read (asking starts that read once, store/snapshots.ts otherDatabase). Absent where a script cannot name
   * another database's table, or the index belongs to no connection.
   */
  otherDatabase?: (database: string) => SchemaIndex | null | undefined;
  /** Says which other databases a statement names, before any of them is asked for: none makes room for another one. */
  namesDatabases?: (databases: readonly string[]) => void;
  /** The joins the user declared for this database (completion Phase 2 slice 3); the same list until one changes. */
  declaredJoins?: () => readonly DeclaredJoin[];
  /** Distinct schema names present in the snapshot. */
  schemas: string[];
  fks: SnapFk[];
  /** Other databases on the same server (for USE and db.schema.object qualifiers). */
  databases: string[];
  /** 'dbo' for T-SQL, 'public' for pg — or the login's own (SchemaSnapshot.searchPath, completion audit M6). */
  defaultSchema: string;
  /**
   * Schemas after `defaultSchema` that an unqualified name still reaches, in order (M6): the rest of a PostgreSQL search
   * path, dbo after a SQL Server login's own default schema. Empty elsewhere.
   */
  searchPath?: string[];
  /** The server's version text, where the snapshot has it (CQL's built-in functions go by it, cqlBuiltins.ts). */
  serverVersion?: string;
  /**
   * MySQL / MariaDB / TiDB: the server's ANSI_QUOTES sql_mode (SchemaSnapshot.nameRules), so tier 1 lexes `"…"` as a name
   * as tier 2 does (lexer.ts withLexOptions). Absent elsewhere and without it.
   */
  ansiQuotes?: boolean;
}

/**
 * A column or table row of the suggestion list as two cells beside its name, so the list reads as a table (Monaco's
 * `label.detail` and `label.description`): a column's type and its key, nulls and source (`bigint` | `PK · identity`),
 * an object's kind and its schema and size (`table` | `sales · 5 cols · ~12k rows`). Built where the text is made:
 * a type may hold spaces (`double precision`), so the joined text is never split again.
 */
export interface RowCells {
  /** Shown right after the name, in a column of its own: a column's type, an object's kind. Empty: none known. */
  mid: string;
  /** Shown at the row's right: flags and source, or schema and size. Empty: nothing more. */
  end: string;
}

export interface Tier1Item {
  /** The item's identity: merged with tier 2, counted for usage and ranked by it (`sales.Orders`, `Orders` in dbo). */
  label: string;
  /**
   * What the list shows when it differs from `label`: an object's bare name, its schema being in `detail` (§9). The
   * label's qualified form stays the identity, so two tables of one name in two schemas remain two items.
   */
  display?: string;
  /** Built from a schema object of the snapshot: its detail (schema, columns, rows) is kept over tier 2's. */
  schemaObject?: boolean;
  /**
   * Documentation not built yet (an item past the first rows of a long list): the provider's resolveCompletionItem runs
   * it when Monaco shows the item's details (completion audit 2026-11-25, H9).
   */
  resolveDocumentation?: () => string;
  /** The documentation of a large schema's object, whose details are read first (SchemaIndex.details); says so when they cannot be. */
  loadDocumentation?: () => Promise<string>;
  kind: CompletionKind;
  detail?: string;
  /** The list row's two text cells beside the name (RowCells); `detail` keeps the whole text. */
  cells?: RowCells;
  /** Text inserted; defaults to label. Snippet syntax when isSnippet. */
  insertText?: string;
  isSnippet?: boolean;
  /** Completion audit Phase 1 item 8: an editor action run instead of inserting text ("Pick columns…"). */
  action?: "pickColumns";
  /** Where the text it replaces starts in the document, when that is before the word typed. */
  replaceFrom?: number;
  /** The table a column of another one brings (completion Phase 2 slice 4): `text` goes in at `at`, at the end of the word typed (`here`) or after it. */
  adds?: AddedTable;
  /** Alias appended to insertText for a FROM/JOIN reference (auto-alias). */
  alias?: string;
  /** What accepting it counts as for usage ranking (lower case): a JOIN item counts for the table it joins. */
  usageKey?: string;
  /** Lexicographic rank key; lower sorts first (§9 Ranking). */
  sortText: string;
  filterText?: string;
  documentation?: string;
}

/** A table's row count from catalog statistics (meta.rowCounts); null rows: the engine has none (SQLite before ANALYZE). */
export interface RowInfo { rows: number | null; estimated: boolean }

export interface CompletionRequest {
  text: string;
  offset: number;
  dialect: Dialect;
  /** Phase D7: the tab's engine where it adds words to its dialect's (TiDB on MySQL's). */
  engine?: Engine;
  schema: SchemaIndex | null;
  /** Usage counts by lowercase label (procs recently used, accepted items). */
  usage?: Map<string, number>;
  /** Asked for with Ctrl+Space: guesses that wait for two letters otherwise are made at once. */
  manual?: boolean;
  /** Offer columns of tables the statement does not read, with the table they need (default true). */
  foreignColumns?: boolean;
  /** Append a generated alias to tables accepted in FROM/JOIN (default true). */
  autoAlias?: boolean;
  /** Completion audit Phase 1 item 8: the user's alias pattern (alias.ts fromMask); empty or absent: the automatic alias. */
  aliasMask?: string;
  /**
   * Completion audit Phase 1 item 4: another database's index on the same server, for `OtherDb.dbo.|` (T-SQL) and
   * `otherdb.|` (MySQL / MariaDB) — loaded on first use by the caller; null / undefined while it is not.
   */
  otherDatabase?: SchemaIndex["otherDatabase"];
  /** Row counts by object id, once loaded (table items show them; "rows n/a" where the engine has none). */
  rowCounts?: Map<number, RowInfo>;
}

export interface CompletionResult {
  context: CursorContext;
  items: Tier1Item[];
  /** Nothing matches the word as it stands: the items are one typo away from it (typo.ts). */
  typos?: boolean;
  /** Nothing matches the word, and it may well be right as it stands (complete.ts mayBeRight): never a typo. */
  rightWord?: boolean;
  /**
   * Other databases the statement names whose columns (or, after `otherdb.`, tables) belong in this list and whose schema
   * is not read yet: the list says so (completion Phase 2 C6).
   */
  unread?: string[];
  /** The cursor follows the dot after a finished operand or a table's name: what postfix completion can make of it (postfix.ts). */
  postfix?: Postfix;
  /** Tables and routines the list needs whose details (a large schema's, SchemaIndex.details) are not read yet, with why where that failed. */
  pending?: { name: string; what: "columns" | "parameters" | "indexes"; error?: string; gaveUp?: boolean }[];
  /** `DROP INDEX |` in a large schema: only the indexes of tables read so far are listed. */
  partial?: "indexes";
  /** Columns of tables not in the statement are being looked for (SchemaIndex.searchColumns): more rows may come. */
  searching?: boolean;
}

export type { SchemaSnapshot };
