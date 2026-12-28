// Engine and dialect traits for the webview (Phase D0e). Every UI decision that depends on the engine or the SQL
// dialect reads one of these tables or switches exhaustively over `Engine` / `Dialect`, so appending a value to the
// generated union (src/ipc/contract.ts) fails to compile wherever a decision is missing, instead of silently treating
// the new engine as SQL Server. Facts the sidecar owns (capabilities, quoting of generated SQL) stay in the sidecar.
import type { AuthKind, Dialect, Engine, LocationKind } from "./ipc/contract";

/** Compile-time exhaustiveness for `switch` statements over a union: the `default` branch receives `never`. */
export function assertNever(x: never): never {
  throw new Error(`Unhandled value: ${String(x)}`);
}

export interface DialectTraits {
  /** The language's name in the UI ("T-SQL"). */
  label: string;
  /** Monaco language id (registered in editor/monaco.ts). */
  language: string;
  /**
   * The schema an unqualified name resolves to, and that titles and completion leave out. Null where the database is
   * the schema (MySQL): nothing is left out of titles, and completion treats the current database as the default.
   */
  defaultSchema: string | null;
  /** Delimits an identifier, doubling the closing delimiter inside it: `[a]]b]`, `"a""b"`, `` `a``b` ``. */
  quote(name: string): string;
  /** A name that needs no delimiters (reserved words aside, see quoteIdentifier). */
  regularIdentifier: RegExp;
  /**
   * How the server spells an unquoted identifier: folded to lower case (PostgreSQL; CockroachDB, whose fold takes every
   * letter and NFC, foldIdentifier) or upper case (Oracle), after which
   * names compare exactly and a quoted name is exact; `exact` where nothing is folded and names compare exactly, quoted or
   * not (ClickHouse); null where names compare case-insensitively, quoted or not, and keep the case they were written in
   * (SQL Server's default collation, SQLite, MySQL on its default settings, DuckDB).
   */
  identifierFold: "lower" | "upper" | "exact" | null;
  /** A string literal holding `text` for SQL the user copies (values sent to the server travel as parameters). */
  stringLiteral(text: string): string;
  /** `USE db` changes the session's database, and the editor shows the database the script switches to. */
  useStatement: boolean;
  /** The sidecar parses the text for syntax diagnostics (`lang.diagnostics`). */
  serverDiagnostics: boolean;
  /** Routine and DO bodies are dollar-quoted strings (`AS $$ … $$`) holding code the editor reads as SQL. */
  dollarQuotedBodies: boolean;
  /**
   * Unqualified names resolve to the signed-in user's own schema (Oracle: the user is the schema), so tier-1 completion
   * takes the profile's user name, folded, as the default schema; `defaultSchema` is then null.
   */
  loginSchema: boolean;
  /**
   * The built-in snippets for every dialect are statements of this one too: they put a selection into CASE, COALESCE,
   * EXISTS, a subquery or a CTE, and CQL has none of these.
   */
  sharedSnippets: boolean;
  /**
   * A statement reads or writes one table by its own name: no alias, join, subquery, UNION, HAVING, WITH, CASE or OR
   * (CQL). Tier-1 completion then reads the statement flat (completion/singleTable.ts), not with the general scanner.
   */
  singleTableQueries: boolean;
  /**
   * The language is commands, one on each line, and not SQL (Redis, Phase D9). What reads SQL is then off, by this trait and
   * never by a dialect's name: the SQL lexer finds no tokens, so completion, hover, name checks, pair marks and Expand * have
   * nothing to read; Format, the comment commands, the shared snippets, the ER diagram and the empty Tables and Views folders
   * are off too. Run sends the text as it is: the sidecar reads it (ARCHITECTURE §12 "Command dialects").
   */
  commandLines: boolean;
}

/**
 * The catalog spelling of a name as written: a quoted name is exact; an unquoted one is folded as the server folds it
 * (`identifierFold`), or kept as written where the dialect compares names case-insensitively instead.
 */
export function foldIdentifier(name: string, quoted: boolean, dialect: Dialect): string {
  if (dialect === "cockroachDb" && !ASCII.test(name)) return foldCockroach(name, quoted);
  if (quoted) return name;
  const fold = DIALECTS[dialect].identifierFold;
  // PostgreSQL lowers A–Z only (downcase_identifier on a UTF-8 server): `Äpfel` stays `Äpfel` (completion audit, low item).
  return fold === "lower" ? name.replace(/[A-Z]+/g, (s) => s.toLowerCase()) : fold === "upper" ? mapLetters(name, (c) => c.toUpperCase()) : name;
}

const ASCII = /^[\x00-\x7f]*$/;

/**
 * Each letter mapped one to one, as the servers and the sidecar do; one whose other case is longer stays: Oracle keeps the
 * ß of `straße` (JavaScript's upper case is STRASSE, another name). Per letter also keeps Greek Σ from becoming a final ς.
 */
function mapLetters(name: string, map: (c: string) => string): string {
  if (ASCII.test(name)) return map(name);
  let out = "";
  for (const c of name) {
    const m = map(c);
    out += m.length === c.length ? m : c;
  }
  return out;
}

/**
 * CockroachDB lowers every letter of an unquoted name (PostgreSQL: A–Z), reads the Turkish İ and ı as i, and normalizes
 * any name to NFC, a quoted one too (measured on v26.2.13; the sidecar's PgCompletionRules.FoldCockroach).
 */
function foldCockroach(name: string, quoted: boolean): string {
  return (quoted ? name : mapLetters(name.replace(/[\u0130\u0131]/g, "i"), (c) => c.toLowerCase())).normalize("NFC");
}

/**
 * The key of a name as written: two names are one to the server exactly when their keys are equal. Folded (or kept) and
 * compared exactly where the dialect folds names (`identifierFold`), lower case where it ignores case. A name already
 * spelled as the server reads it is `quoted`. `exact`: a table, database or alias name on a MySQL / MariaDB server with
 * lower_case_table_names = 0 (SchemaIndex.nameMatch "exactTables"), whose columns and routines still ignore case.
 */
export function nameKey(name: string, quoted: boolean, dialect: Dialect, exact = false): string {
  if (DIALECTS[dialect].identifierFold) return foldIdentifier(name, quoted, dialect);
  return exact ? name : name.toLowerCase();
}

/**
 * A per-dialect table whose CockroachDB entry is PostgreSQL's (Phase D6): CockroachDB speaks PostgreSQL's lexical language
 * and most of its syntax, so a table with nothing CockroachDB-specific takes the `pg` entry by construction instead of a
 * copy. A table where CockroachDB differs lists `cockroachDb` itself.
 */
export function pgFamily<T>(table: Omit<Record<Dialect, T>, "cockroachDb">): Record<Dialect, T> {
  return { ...table, cockroachDb: table.pg } as Record<Dialect, T>;
}

/**
 * The dialect whose grammar rules a dialect reads where completion and the editor test a dialect by name: CockroachDB
 * reads PostgreSQL's (Phase D6), every other dialect its own.
 */
export function grammarDialect(d: Dialect): Exclude<Dialect, "cockroachDb"> {
  return d === "cockroachDb" ? "pg" : d;
}

/** Why a feature that reads SQL is off in this dialect (`commandLines`); undefined where it works. `what` begins the sentence. */
export const sqlOnlyRefusal = (what: string, d: Dialect): string | undefined =>
  DIALECTS[d].commandLines ? `${what} works on SQL only, and ${DIALECTS[d].label} is not SQL.` : undefined;

/** The database is the schema (MySQL, ClickHouse, CQL's keyspace): `x.t` is the table t of the database x. */
export const databaseIsSchema = (d: Dialect): boolean => DIALECTS[d].defaultSchema === null && !DIALECTS[d].loginSchema;

const bracket = (name: string) => `[${name.replace(/]/g, "]]")}]`;
const doubleQuote = (name: string) => `"${name.replace(/"/g, '""')}"`;
const backtick = (name: string) => `\`${name.replace(/`/g, "``")}\``;
const singleQuoted = (text: string) => `'${text.replace(/'/g, "''")}'`;

/** Identifier delimiters by style, for keeping the style of text the user wrote (`[x]`, `"x"` or `` `x` ``). */
export const DELIMIT = { bracket, doubleQuote, backtick } as const;

export const DIALECTS: Record<Dialect, DialectTraits> = {
  tsql: {
    label: "T-SQL",
    language: "tsql",
    defaultSchema: "dbo",
    quote: bracket,
    regularIdentifier: /^[A-Za-z_#][A-Za-z0-9_@#$]*$/,
    identifierFold: null,
    // N'' keeps characters outside the code page of a varchar literal.
    stringLiteral: (text) => (/[^\x00-\x7f]/.test(text) ? `N${singleQuoted(text)}` : singleQuoted(text)),
    useStatement: true,
    serverDiagnostics: true,
    dollarQuotedBodies: false,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  pg: {
    label: "PostgreSQL",
    language: "pgsql",
    defaultSchema: "public",
    quote: doubleQuote,
    regularIdentifier: /^[a-z_][a-z0-9_$]*$/,
    identifierFold: "lower",
    // E'' with doubled backslashes reads the same whatever standard_conforming_strings is.
    stringLiteral: (text) => (text.includes("\\") ? `E${singleQuoted(text).replace(/\\/g, "\\\\")}` : singleQuoted(text)),
    useStatement: false,
    serverDiagnostics: false,
    dollarQuotedBodies: true,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  sqlite: {
    label: "SQLite",
    language: "sqlite",
    defaultSchema: "main",
    quote: doubleQuote,
    regularIdentifier: /^[A-Za-z_][A-Za-z0-9_]*$/,
    identifierFold: null,
    stringLiteral: singleQuoted,
    useStatement: false,
    serverDiagnostics: false,
    dollarQuotedBodies: false,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  mySql: {
    label: "MySQL",
    language: "mysql",
    defaultSchema: null,
    quote: backtick,
    regularIdentifier: /^[A-Za-z_$][A-Za-z0-9_$]*$/,
    identifierFold: null,
    // A backslash escapes in MySQL strings (unless NO_BACKSLASH_ESCAPES): doubled, it reads as itself either way.
    stringLiteral: (text) => singleQuoted(text).replace(/\\/g, "\\\\"),
    useStatement: true,
    serverDiagnostics: false,
    dollarQuotedBodies: false,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  duckDb: {
    label: "DuckDB",
    language: "duckdb",
    defaultSchema: "main",
    quote: doubleQuote,
    regularIdentifier: /^[A-Za-z_][A-Za-z0-9_$]*$/,
    // DuckDB keeps the case of names and compares them case-insensitively, quoted or not.
    identifierFold: null,
    stringLiteral: singleQuoted,
    // USE changes the default catalog / schema of the session, never the connection's database.
    useStatement: false,
    serverDiagnostics: false,
    dollarQuotedBodies: false,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  // Phase D4 (hidden engine). Unquoted names fold to UPPER case; the schema is the signed-in user's (or the one ALTER
  // SESSION SET CURRENT_SCHEMA names), which the sidecar reports, so none is assumed here. Oracle names cannot hold '"' at
  // all (the sidecar's quoting refuses one), so the doubling below never reaches the server.
  oracle: {
    label: "Oracle SQL",
    language: "oracle",
    defaultSchema: null,
    quote: doubleQuote,
    regularIdentifier: /^[A-Z][A-Z0-9_$#]*$/,
    identifierFold: "upper",
    // No backslash escapes in Oracle strings: quotes doubled is the whole rule.
    stringLiteral: singleQuoted,
    // ALTER SESSION SET CURRENT_SCHEMA selects a schema; the service is the connection target, never switched.
    useStatement: false,
    serverDiagnostics: false,
    dollarQuotedBodies: false,
    loginSchema: true,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  // Phase D5. A database is the schema level (as MySQL); names keep their case and compare exactly, quoted
  // or not; backticks (or double quotes) delimit them, and a backslash escapes inside strings and quoted names.
  clickHouse: {
    label: "ClickHouse SQL",
    language: "clickhouse",
    defaultSchema: null,
    quote: (name) => "`" + name.replace(/\\/g, "\\\\").replace(/`/g, "\\`") + "`",
    regularIdentifier: /^[A-Za-z_][A-Za-z0-9_$]*$/,
    identifierFold: "exact",
    // A backslash escapes in ClickHouse strings: doubled, it reads as itself.
    stringLiteral: (text) => "'" + text.replace(/\\/g, "\\\\").replace(/'/g, "\\'") + "'",
    // USE has no effect over HTTP (no session): the sidecar refuses it and the toolbar picks the database.
    useStatement: false,
    serverDiagnostics: false,
    dollarQuotedBodies: false,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  // Phase D6: PostgreSQL's lexical language (the sidecar's CockroachDB dialect reuses its scanner) under a
  // Monaco language of its own, so a tab's completion and checks reach the CockroachDB provider. Names fold to lower case;
  // standard_conforming_strings is always on, so a backslash is literal and needs no E'' string.
  cockroachDb: {
    label: "CockroachDB SQL",
    language: "cockroachdb",
    defaultSchema: "public",
    quote: doubleQuote,
    regularIdentifier: /^[a-z_][a-z0-9_$]*$/,
    identifierFold: "lower",
    stringLiteral: singleQuoted,
    useStatement: false,
    serverDiagnostics: false,
    dollarQuotedBodies: true,
    loginSchema: false,
    sharedSnippets: true,
    singleTableQueries: false,
    commandLines: false,
  },
  // Phase D8. A keyspace is the schema level; an unquoted name folds to lower case, a quoted one is exact.
  // Apostrophes and double quotes are doubled inside, and a backslash is itself.
  cql: {
    label: "CQL",
    language: "cql",
    defaultSchema: null,
    quote: doubleQuote,
    regularIdentifier: /^[a-z][a-z0-9_]*$/,
    identifierFold: "lower",
    stringLiteral: singleQuoted,
    useStatement: true,
    serverDiagnostics: false,
    // $$ … $$ holds a function's Java, or any text: never CQL.
    dollarQuotedBodies: false,
    loginSchema: false,
    sharedSnippets: false,
    singleTableQueries: true,
    commandLines: false,
  },
};

export interface EngineTraits {
  /** Full product name ("Microsoft SQL Server"). */
  label: string;
  /** Short name for chips and screen-reader text ("SQL Server"). */
  shortLabel: string;
  /**
   * The name where Querithm lists the engines it works with (welcome screen, empty states, settings notes): short, and
   * naming every product the engine covers ("MySQL / MariaDB"). `engineNames` joins these.
   */
  listLabel: string;
  /** Two-letter badge for compact lists. */
  badge: string;
  dialect: Dialect;
  /** Monaco language id of the engine's dialect. */
  language: string;
  /** The engine's default schema (dbo, public, main); null where the database is the schema (MySQL). */
  defaultSchema: string | null;
  /** The profile editor's new-profile defaults. Port and user are null for a database on this computer (SQLite). */
  defaultPort: number | null;
  defaultAuth: AuthKind;
  defaultUser: string | null;
  /** Null: the login's default database. */
  defaultDatabase: string | null;
  /** SET STATISTICS IO / TIME output in Messages (Settings ▸ Query). */
  statisticsIo: boolean;
  statisticsTime: boolean;
  /**
   * How an actual plan is collected. `withRun`: the server returns it while the query runs (SET STATISTICS XML), so it
   * can be included on every run. `explainAnalyze`: EXPLAIN ANALYZE executes the statement, so the user is asked first.
   * `none`: Querithm shows only the estimated plan (the sidecar refuses actual plans).
   */
  actualPlan: "withRun" | "explainAnalyze" | "none";
  /**
   * `explainAnalyze` engines: the confirm before an actual plan, true for what the sidecar does on this engine (§11) —
   * the statement runs inside a transaction that is always rolled back (a savepoint inside the user's open one where the
   * engine has savepoints; refused there where it has none). Null for the other modes.
   */
  actualPlanConfirm: string | null;
  /** `explainAnalyze` engines: the confirm's button (D4 S09: Oracle runs no EXPLAIN ANALYZE). Null for the other modes. */
  actualPlanRun: string | null;
  /** Extended Events trace (Trace tab). */
  trace: boolean;
  /** Step debugger for routines (Debug tab). */
  debugger: boolean;
  /** Synonym objects in the Object Explorer. */
  synonyms: boolean;
  /** Packages (a specification and its body) in the Object Explorer: Oracle (D4 S08). */
  packages: boolean;
  /** Database-scoped foreign servers in the Object Explorer (PostgreSQL). */
  foreignServers: boolean;
  /** Database-scoped database links in the Object Explorer (Oracle). */
  dbLinks: boolean;
  /** Server-level Server Objects folder (Linked / External Servers) in the Object Explorer (SQL Server, MySQL / MariaDB). */
  serverObjects: boolean;
  /** Label of the server-level linked/external servers folder, or null when the engine has none. */
  linkedServersLabel: string | null;
  /** A trigger's body is a separate trigger function, which Modify opens (PostgreSQL); else the trigger itself. */
  triggerFunctions: boolean;
  /** Stored procedures and functions that a statement calls (Execute…, Script as ▸ EXECUTE). */
  procedures: boolean;
  /** The Activity monitor (sessions, waits, top queries). */
  monitor: boolean;
  /**
   * Server output a run collects when asked (Oracle DBMS_OUTPUT): the Messages pane shows a per-tab toggle, sent as
   * ExecuteOptions.serverOutput. Other engines' PRINT / NOTICE / warnings always arrive and have no toggle.
   */
  serverOutput: boolean;
  /** What the thing a connection picks to work in is called: a database, or Cassandra's keyspace. */
  databaseNoun: "database" | "keyspace";
  /**
   * A tab often has none chosen (Cassandra): names are written with it, or follow a USE above them. Completion then knows
   * the server's list (store/snapshots.ts serverIndex); on the other engines such a tab completes from the server alone.
   */
  databaseOptional: boolean;
  /** Each statement goes with a consistency level (Cassandra): the connection dialog offers one for the profile, the toolbar one per tab. */
  consistency: boolean;
  /** The server traces a single statement when asked (Cassandra's query tracing): Messages has a switch per tab. */
  queryTracing: boolean;
  /** How many rows the sidecar's "Select top" statement asks for (IObjectScripter): the menu names the same number. */
  selectTopRows: number;
  /** Why neither the Explorer nor the ER diagram counts a table's rows, or null where they do. */
  countRowsRefusal: string | null;
  /** What the ER diagram says instead of links on an engine without foreign keys, or null where it has them. */
  foreignKeysRefusal: string | null;
  /** A user-defined type's fields are listed under it in the Object Explorer. */
  typeFields: boolean;
  /**
   * Where the engine's databases live: on a server, or on this computer (a granted file, or memory). The sidecar's
   * `system.engines` says the same; this is the fallback when it cannot be asked.
   */
  locations: LocationKind[];
  /**
   * The engine ships behind the dev setting (Phase D merge model): the profile picker offers it only when the sidecar
   * exposes it (`system.engines`), and the fixed lists of the engines Querithm works with (welcome screen, empty Explorer,
   * settings hints) leave it out. Exposing an engine is an owner decision; it then drops this flag. Today none:
   * ClickHouse (Phase D5), CockroachDB (Phase D6) and TiDB (Phase D7) left it on 2026-12-14, Cassandra (Phase D8) on 2026-12-25.
   */
  hidden: boolean;
}

export const ENGINES: Record<Engine, EngineTraits> = {
  mssql: {
    label: "Microsoft SQL Server",
    shortLabel: "SQL Server",
    listLabel: "SQL Server",
    badge: "MS",
    dialect: "tsql",
    language: DIALECTS.tsql.language,
    defaultSchema: DIALECTS.tsql.defaultSchema,
    defaultPort: 1433,
    defaultAuth: "sql",
    defaultUser: "sa",
    defaultDatabase: null,
    statisticsIo: true,
    statisticsTime: true,
    actualPlan: "withRun",
    actualPlanConfirm: null,
    actualPlanRun: null,
    trace: true,
    debugger: false,
    synonyms: true,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: true,
    linkedServersLabel: "Linked servers",
    triggerFunctions: false,
    procedures: true,
    monitor: true,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 1000,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  pg: {
    label: "PostgreSQL",
    shortLabel: "PostgreSQL",
    listLabel: "PostgreSQL",
    badge: "PG",
    dialect: "pg",
    language: DIALECTS.pg.language,
    defaultSchema: DIALECTS.pg.defaultSchema,
    defaultPort: 5432,
    defaultAuth: "password",
    defaultUser: "postgres",
    defaultDatabase: "postgres",
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "explainAnalyze",
    actualPlanConfirm:
      "EXPLAIN ANALYZE executes the statement. Querithm runs it inside a transaction and rolls it back; inside your open transaction it goes back to a savepoint, so your own changes stay. Sequence values it draws and anything it does outside this database (dblink, extensions that call out) are not undone.",
    actualPlanRun: "Run EXPLAIN ANALYZE",
    trace: false,
    debugger: true,
    synonyms: false,
    packages: false,
    foreignServers: true,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: true,
    procedures: true,
    monitor: true,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 1000,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  sqlite: {
    label: "SQLite",
    shortLabel: "SQLite",
    listLabel: "SQLite",
    badge: "SL",
    dialect: "sqlite",
    language: DIALECTS.sqlite.language,
    defaultSchema: DIALECTS.sqlite.defaultSchema,
    defaultPort: null,
    defaultAuth: "none",
    defaultUser: null,
    defaultDatabase: "main",
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "none",
    actualPlanConfirm: null,
    actualPlanRun: null,
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: false,
    procedures: false,
    monitor: false,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 100,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["file", "memory"],
    hidden: false,
  },
  mySql: {
    label: "MySQL / MariaDB",
    shortLabel: "MySQL",
    listLabel: "MySQL / MariaDB",
    badge: "MY",
    dialect: "mySql",
    language: DIALECTS.mySql.language,
    defaultSchema: DIALECTS.mySql.defaultSchema,
    defaultPort: 3306,
    defaultAuth: "password",
    defaultUser: "root",
    defaultDatabase: null,
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "explainAnalyze",
    actualPlanConfirm:
      "An actual plan executes the statement and reads every row it returns. Querithm allows it only for SELECT and TABLE statements, runs it inside a transaction and rolls it back; inside your open transaction it goes back to a savepoint, so your own changes stay. What a function it calls writes to a table without transactions (MyISAM) is not undone, nor are the values it takes from a MariaDB sequence.",
    actualPlanRun: "Run for the actual plan",
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: true,
    linkedServersLabel: "External servers",
    triggerFunctions: false,
    procedures: true,
    monitor: true,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 100,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  duckDb: {
    label: "DuckDB",
    shortLabel: "DuckDB",
    listLabel: "DuckDB",
    badge: "DK",
    dialect: "duckDb",
    language: DIALECTS.duckDb.language,
    defaultSchema: DIALECTS.duckDb.defaultSchema,
    defaultPort: null,
    defaultAuth: "none",
    defaultUser: null,
    // The catalog is named after the file (memory for an in-memory database): the sidecar reports it.
    defaultDatabase: null,
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "explainAnalyze",
    actualPlanConfirm:
      "EXPLAIN ANALYZE executes the statement. Querithm runs it inside a transaction and rolls it back, so its changes to data and tables are undone. DuckDB has no savepoints: while a transaction of yours is open, the actual plan is refused instead.",
    actualPlanRun: "Run EXPLAIN ANALYZE",
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: false,
    procedures: false,
    monitor: false,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 100,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["file", "memory"],
    hidden: false,
  },
  // Phase D4, hidden engine (the picker offers only what the sidecar exposes). Since S06 the editor, profile dialog and
  // Messages know it, since S09 plans, since S11 procedures (Execute), compare and rename, since S12 the activity monitor
  // (where the account may read V$SESSION; the sidecar says which grant a pane needs). Trace and the debugger stay off.
  oracle: {
    label: "Oracle Database",
    shortLabel: "Oracle",
    listLabel: "Oracle",
    badge: "OR",
    dialect: "oracle",
    language: DIALECTS.oracle.language,
    defaultSchema: DIALECTS.oracle.defaultSchema,
    // TCPS is the default transport (§13.2), so the default port is the TCPS listener's; a profile that downgrades to
    // plain TCP defaults to 1521 (the sidecar's OracleConnectionStrings, the profile dialog's placeholder).
    defaultPort: 2484,
    defaultAuth: "password",
    defaultUser: "system",
    // The service name (Easy Connect host:port/service) is the connection target; the profile names it.
    defaultDatabase: null,
    statisticsIo: false,
    statisticsTime: false,
    // D4 S09: the statement runs with GATHER_PLAN_STATISTICS inside a transaction Core rolls back (a savepoint inside the
    // user's), and its statistics come from V$SQL_PLAN_STATISTICS_ALL.
    actualPlan: "explainAnalyze",
    actualPlanConfirm:
      "An actual plan executes the statement and reads every row it returns. Querithm runs it inside a transaction and rolls it back; inside your open transaction it goes back to a savepoint, so your own changes stay. DDL is refused (Oracle commits it), and sequence values it draws are not undone.",
    actualPlanRun: "Run for the actual plan",
    trace: false,
    debugger: false,
    synonyms: false,
    packages: true,
    foreignServers: false,
    dbLinks: true,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: false,
    // D4 S11: Execute… and Script as ▸ EXECUTE build an anonymous block in the sidecar from the live ALL_ARGUMENTS.
    procedures: true,
    monitor: true,
    serverOutput: true,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 1000,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  // Phase D6 (exposed 2026-12-14). Execution, explorer, scripting, completion and estimated / actual text plans; editing, import,
  // compare, rename and the monitor work as proven on the fixture; trace and the debugger are off (ARCHITECTURE §16 D6).
  cockroachDb: {
    label: "CockroachDB",
    shortLabel: "CockroachDB",
    listLabel: "CockroachDB",
    badge: "CR",
    dialect: "cockroachDb",
    language: DIALECTS.cockroachDb.language,
    defaultSchema: DIALECTS.cockroachDb.defaultSchema,
    defaultPort: 26257,
    defaultAuth: "password",
    defaultUser: "root",
    defaultDatabase: "defaultdb",
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "explainAnalyze",
    actualPlanConfirm:
      "EXPLAIN ANALYZE executes the statement. Querithm runs it inside a transaction and rolls it back; inside your open transaction it goes back to a savepoint, so your own changes stay. DDL and TRUNCATE are refused (CockroachDB commits the transaction before them), and sequence values it draws are not undone.",
    actualPlanRun: "Run EXPLAIN ANALYZE",
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    // Triggers run a trigger function, which Modify opens, as on PostgreSQL.
    triggerFunctions: true,
    procedures: true,
    // The activity monitor reads CockroachDB's cluster-wide session, query, transaction and lock views; waits, metrics,
    // I/O and deadlocks have no source there and say why (the sidecar's capabilities).
    monitor: true,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 1000,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  // Phase D7 (exposed 2026-12-14; the picker offers only what the sidecar exposes). TiDB speaks
  // MySQL's dialect: the editor's lang.* calls go to MySQL's service; the run's guard, plans, history redaction and the
  // row-limit stop use TiDB's reading in the sidecar (its /*T! comments as code). No stored routines, triggers or events;
  // actual plans are EXPLAIN ANALYZE of SELECT / TABLE only, in a transaction rolled back. Completion adds TiDB's own
  // statements and functions (engine words in completion/keywords.ts); the monitor reads TiDB's cluster tables.
  tiDb: {
    label: "TiDB",
    shortLabel: "TiDB",
    listLabel: "TiDB",
    badge: "TI",
    dialect: "mySql",
    language: DIALECTS.mySql.language,
    defaultSchema: DIALECTS.mySql.defaultSchema,
    defaultPort: 4000,
    defaultAuth: "password",
    defaultUser: "root",
    defaultDatabase: null,
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "explainAnalyze",
    actualPlanConfirm:
      "EXPLAIN ANALYZE executes the statement and reads every row it returns. Querithm allows it only for SELECT and TABLE statements, runs it inside a transaction and rolls it back; inside your open transaction it goes back to a savepoint, so your own changes stay.",
    actualPlanRun: "Run EXPLAIN ANALYZE",
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: false,
    procedures: false,
    monitor: true,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 100,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  // Phase D5 (exposed 2026-12-14). HTTPS on 8443 by
  // default; the sidecar refuses transactions, grid edits, import and compare with the reason, and EXPLAIN never
  // runs the query, so there is only the estimated plan.
  clickHouse: {
    label: "ClickHouse",
    shortLabel: "ClickHouse",
    listLabel: "ClickHouse",
    badge: "CH",
    dialect: "clickHouse",
    language: DIALECTS.clickHouse.language,
    defaultSchema: DIALECTS.clickHouse.defaultSchema,
    defaultPort: 8443,
    defaultAuth: "password",
    defaultUser: "default",
    defaultDatabase: null,
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "none",
    actualPlanConfirm: null,
    actualPlanRun: null,
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: false,
    procedures: false,
    // Phase D5: running queries (system.processes), top queries (system.query_log) and metrics; cancel by query id.
    monitor: true,
    serverOutput: false,
    databaseNoun: "database",
    databaseOptional: false,
    consistency: false,
    queryTracing: false,
    selectTopRows: 100,
    countRowsRefusal: null,
    foreignKeysRefusal: null,
    typeFields: false,
    locations: ["server"],
    hidden: false,
  },
  // Phase D8. One node over Cassandra's own protocol; the
  // sidecar refuses transactions, plans, grid edits, import, compare, find usages and the monitor, each with its reason.
  cassandra: {
    label: "Apache Cassandra",
    shortLabel: "Cassandra",
    listLabel: "Cassandra",
    badge: "CA",
    dialect: "cql",
    language: DIALECTS.cql.language,
    defaultSchema: DIALECTS.cql.defaultSchema,
    defaultPort: 9042,
    defaultAuth: "password",
    defaultUser: "cassandra",
    // A connection may work without a keyspace.
    defaultDatabase: null,
    statisticsIo: false,
    statisticsTime: false,
    actualPlan: "none",
    actualPlanConfirm: null,
    actualPlanRun: null,
    trace: false,
    debugger: false,
    synonyms: false,
    packages: false,
    foreignServers: false,
    dbLinks: false,
    serverObjects: false,
    linkedServersLabel: null,
    triggerFunctions: false,
    procedures: false,
    monitor: false,
    serverOutput: false,
    databaseNoun: "keyspace",
    databaseOptional: true,
    consistency: true,
    queryTracing: true,
    selectTopRows: 100,
    countRowsRefusal: "Counting reads every partition on the cluster. Run SELECT COUNT(*) yourself if you need it.",
    foreignKeysRefusal: "Cassandra has no foreign keys, so no links are drawn.",
    typeFields: true,
    locations: ["server"],
    hidden: false,
  },
};

/** Engines in display order (the profile editor's picker, the empty explorer). */
export const ENGINE_LIST = Object.keys(ENGINES) as Engine[];
export const DIALECT_LIST = Object.keys(DIALECTS) as Dialect[];

/** Engines whose databases live on a server, in display order (hidden engines left out). */
export const SERVER_ENGINES: Engine[] = ENGINE_LIST.filter((e) => !ENGINES[e].hidden && ENGINES[e].locations.includes("server"));
/** Engines whose databases live on this computer (a file, or memory), in display order (hidden engines left out). */
export const LOCAL_ENGINES: Engine[] = ENGINE_LIST.filter((e) => !ENGINES[e].hidden && !ENGINES[e].locations.includes("server"));
/**
 * Every engine Querithm works with, servers first: the one list the welcome screen, the empty Explorer and the product
 * description name, so a new engine shows up in all of them at once — once it leaves the hidden-engine flag.
 */
export const ENGINES_BY_PLACE: Engine[] = [...SERVER_ENGINES, ...LOCAL_ENGINES];

/**
 * Engines as an English list of their `listLabel`, without a serial comma (the house style):
 * "SQL Server, PostgreSQL and Oracle", or with "or". `wholeNames` joins the words of each name with no-break spaces, so
 * wrapped text breaks between engines and never inside one ("MySQL" / "/ MariaDB" on two lines).
 */
export function engineNames(engines: readonly Engine[], conjunction: "and" | "or" = "and", { wholeNames = false } = {}): string {
  const names = engines.map((e) => (wholeNames ? ENGINES[e].listLabel.replaceAll(" ", "\u00a0") : ENGINES[e].listLabel));
  if (names.length < 2) return names.join("");
  return `${names.slice(0, -1).join(", ")} ${conjunction} ${names[names.length - 1]}`;
}

/**
 * The engine assumed where none is known yet: a tab without a connection, a new profile. Its dialect is the editor's
 * language before a connection is picked.
 */
export const DEFAULT_ENGINE: Engine = "mssql";
export const DEFAULT_DIALECT: Dialect = ENGINES[DEFAULT_ENGINE].dialect;

/**
 * The traits of an engine; no engine (no connection) reads as the default engine. A value outside the union (text a
 * newer build stored that reached the webview without the sidecar's `unsupported` mapping) also reads as the default
 * rather than failing a render; the sidecar never opens such a profile.
 */
export function engineTraits(engine: Engine | null | undefined): EngineTraits {
  return ENGINES[knownEngine(engine)];
}

/** Whether an object's "columns" are the fields of a type (trait `typeFields`): nothing selects them, so they are no column list. */
export const hasFields = (o: { kind: string }, engine: Engine | null | undefined): boolean => o.kind === "type" && engineTraits(engine).typeFields;

export function dialectOf(engine: Engine | null | undefined): Dialect {
  return engineTraits(engine).dialect;
}

/** A dialect from untyped input (a stored snippet, a request): unknown text is the default dialect. */
export function knownDialect(d: unknown): Dialect {
  return isDialect(d) ? d : DEFAULT_DIALECT;
}

export function isEngine(x: unknown): x is Engine {
  return typeof x === "string" && Object.prototype.hasOwnProperty.call(ENGINES, x);
}

/** What `EngineLogo` draws for a profile: undefined for none, "unknown" when this build does not know its engine. */
export type MarkEngine = Engine | "unknown";
export function markEngine(p: { engine: Engine; unknownEngine?: boolean | null } | undefined): MarkEngine | undefined {
  return p && (p.unknownEngine || !isEngine(p.engine) ? "unknown" : p.engine);
}

/** An engine from untyped input; anything else (or none) is the default engine. */
export function knownEngine(e: unknown): Engine {
  return isEngine(e) ? e : DEFAULT_ENGINE;
}

export function isDialect(x: unknown): x is Dialect {
  return typeof x === "string" && Object.prototype.hasOwnProperty.call(DIALECTS, x);
}

/** The dialect a Monaco language id belongs to, if any. */
export function dialectOfLanguage(languageId: string): Dialect | undefined {
  return DIALECT_LIST.find((d) => DIALECTS[d].language === languageId);
}

/** The dialect of a model's language; another language (plain text) reads as the default dialect. */
export function dialectForLanguage(languageId: string): Dialect {
  return dialectOfLanguage(languageId) ?? DEFAULT_DIALECT;
}

/** The actual plan comes back with the query's own run (SET STATISTICS XML), so a run can include it (Plan ▾). */
export function actualPlanWithRun(engine: Engine | null | undefined): boolean {
  const mode = engineTraits(engine).actualPlan;
  switch (mode) {
    case "withRun": return true;
    case "explainAnalyze": return false;
    case "none": return false;
    default: return assertNever(mode);
  }
}

/** Monaco language id for an engine; no engine is the default engine's. */
export function languageOf(engine: Engine | null | undefined): string {
  return engineTraits(engine).language;
}

/**
 * A database on this computer (SQLite: a granted file or memory): the sidecar gives each tab one connection of its own
 * ("session-owned", Phase D0d), so a tab's schema view is its session's — an in-memory database's own objects, or the
 * shared file snapshot plus that session's temporary objects. Server engines share one snapshot per profile + database.
 */
export function isLocalEngine(engine: Engine | null | undefined): boolean {
  return !engineTraits(engine).locations.includes("server");
}
