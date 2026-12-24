// Word lists for the slots no schema object fills (completion audit 2026-11-25, Phase 1 item 5 "context breadth"): table
// and query hints, SET / PRAGMA / session options, date parts and interval units, collations, CONVERT styles, ALTER
// TABLE actions. Bundled and offline (CLAUDE.md §1): nothing is read from the server. Each list is per dialect; a dialect
// without the feature has none, and the slot offers nothing (breadth.ts).
import type { Dialect } from "../../ipc/contract";
import { pgFamily } from "../../engines";

export interface Word {
  label: string;
  detail?: string;
  /** Text inserted when it differs from the label (snippet syntax when `snippet`). */
  insert?: string;
  snippet?: boolean;
}

/** `A B C` → words with one detail; `NAME(` → a snippet `NAME($0)` (a hint or option that takes arguments). */
function words(spec: string, detail: string): Word[] {
  return spec.trim().split(/\s+/).map((w) => {
    if (w.endsWith("(")) {
      const label = w.slice(0, -1);
      return { label, detail, insert: `${label}($0)`, snippet: true };
    }
    return { label: w.replace(/_SP_/g, " "), detail };
  });
}

/** `label=detail;label=detail` (labels may hold spaces). */
function pairs(spec: string): Word[] {
  return spec.trim().split(/\s*;\s*/).filter(Boolean).map((p) => {
    const eq = p.indexOf("=");
    return eq < 0 ? { label: p } : { label: p.slice(0, eq).trim(), detail: p.slice(eq + 1).trim() };
  });
}

// ---------------------------------------------------------------------------------------------- hints

/** T-SQL `FROM t WITH (|`. */
export const TSQL_TABLE_HINTS = words(`
NOLOCK READUNCOMMITTED READCOMMITTED READCOMMITTEDLOCK REPEATABLEREAD SERIALIZABLE SNAPSHOT HOLDLOCK UPDLOCK XLOCK
ROWLOCK PAGLOCK TABLOCK TABLOCKX NOWAIT READPAST FORCESEEK FORCESCAN NOEXPAND INDEX( KEEPIDENTITY KEEPDEFAULTS
IGNORE_CONSTRAINTS IGNORE_TRIGGERS SPATIAL_WINDOW_MAX_CELLS
`, "table hint");

/** T-SQL `OPTION (|`. */
export const TSQL_QUERY_HINTS: Word[] = [
  ...words(`RECOMPILE FORCE_SP_ORDER KEEP_SP_PLAN KEEPFIXED_SP_PLAN EXPAND_SP_VIEWS ROBUST_SP_PLAN HASH_SP_JOIN MERGE_SP_JOIN LOOP_SP_JOIN
HASH_SP_GROUP ORDER_SP_GROUP CONCAT_SP_UNION HASH_SP_UNION MERGE_SP_UNION NO_PERFORMANCE_SPOOL DISABLE_OPTIMIZED_PLAN_FORCING
IGNORE_NONCLUSTERED_COLUMNSTORE_INDEX`, "query hint"),
  { label: "OPTIMIZE FOR UNKNOWN", detail: "query hint" },
  { label: "OPTIMIZE FOR (…)", detail: "query hint", insert: "OPTIMIZE FOR (${1:@p} = ${2:value})", snippet: true },
  { label: "MAXDOP", detail: "query hint", insert: "MAXDOP ${1:1}", snippet: true },
  { label: "MAXRECURSION", detail: "query hint", insert: "MAXRECURSION ${1:100}", snippet: true },
  { label: "FAST", detail: "query hint", insert: "FAST ${1:10}", snippet: true },
  { label: "QUERYTRACEON", detail: "query hint", insert: "QUERYTRACEON ${1:9481}", snippet: true },
  { label: "USE HINT (…)", detail: "query hint", insert: "USE HINT ('${1:ENABLE_QUERY_OPTIMIZER_HOTFIXES}')", snippet: true },
  { label: "LABEL", detail: "query hint", insert: "LABEL = '${1:label}'", snippet: true },
];

/** Oracle `SELECT /*+ |`: hints inside the comment that follows the verb. */
export const ORACLE_HINTS = words(`
ALL_ROWS FIRST_ROWS( FULL( INDEX( INDEX_ASC( INDEX_DESC( INDEX_FFS( INDEX_SS( NO_INDEX( LEADING( ORDERED USE_NL( USE_HASH(
USE_MERGE( NO_USE_NL( NO_USE_HASH( PARALLEL( NO_PARALLEL( APPEND APPEND_VALUES NOAPPEND MERGE( NO_MERGE( PUSH_PRED(
NO_PUSH_PRED( UNNEST NO_UNNEST MATERIALIZE INLINE RESULT_CACHE NO_RESULT_CACHE DRIVING_SITE( CARDINALITY(
DYNAMIC_SAMPLING( GATHER_PLAN_STATISTICS MONITOR NO_MONITOR QB_NAME( OPT_PARAM( CURSOR_SHARING_EXACT STAR_TRANSFORMATION
USE_CONCAT NO_EXPAND REWRITE NO_REWRITE PQ_DISTRIBUTE( ENABLE_PARALLEL_DML DISABLE_PARALLEL_DML
`, "optimizer hint");

/** MySQL `SELECT /*+ |` optimizer hints (8.0). */
export const MYSQL_HINTS = words(`
BKA( NO_BKA( BNL( NO_BNL( HASH_JOIN( NO_HASH_JOIN( INDEX_MERGE( NO_INDEX_MERGE( JOIN_FIXED_ORDER( JOIN_ORDER( JOIN_PREFIX(
JOIN_SUFFIX( MAX_EXECUTION_TIME( MERGE( NO_MERGE( MRR( NO_MRR( NO_ICP( NO_RANGE_OPTIMIZATION( QB_NAME( RESOURCE_GROUP(
SEMIJOIN( NO_SEMIJOIN( SKIP_SCAN( NO_SKIP_SCAN( SET_VAR( SUBQUERY( INDEX( NO_INDEX( GROUP_INDEX( NO_GROUP_INDEX( JOIN_INDEX(
NO_JOIN_INDEX( ORDER_INDEX( NO_ORDER_INDEX( DERIVED_CONDITION_PUSHDOWN( NO_DERIVED_CONDITION_PUSHDOWN(
`, "optimizer hint");

// ---------------------------------------------------------------------------------------------- SET / session options

/** T-SQL `SET |` (statement start). */
export const TSQL_SET_OPTIONS = words(`
NOCOUNT XACT_ABORT ANSI_NULLS QUOTED_IDENTIFIER ANSI_PADDING ANSI_WARNINGS ARITHABORT ARITHIGNORE CONCAT_NULL_YIELDS_NULL
NUMERIC_ROUNDABORT IMPLICIT_TRANSACTIONS ANSI_DEFAULTS ANSI_NULL_DFLT_ON ANSI_NULL_DFLT_OFF CURSOR_CLOSE_ON_COMMIT
TRANSACTION_SP_ISOLATION_SP_LEVEL DEADLOCK_PRIORITY LOCK_TIMEOUT ROWCOUNT TEXTSIZE DATEFIRST DATEFORMAT LANGUAGE
STATISTICS_SP_IO STATISTICS_SP_TIME STATISTICS_SP_XML STATISTICS_SP_PROFILE SHOWPLAN_XML SHOWPLAN_ALL SHOWPLAN_TEXT NOEXEC
PARSEONLY FMTONLY FORCEPLAN IDENTITY_INSERT CONTEXT_INFO QUERY_GOVERNOR_COST_LIMIT REMOTE_PROC_TRANSACTIONS
`, "SET option");

/** T-SQL options whose value is ON / OFF. */
export const TSQL_ON_OFF_OPTIONS = new Set(`
NOCOUNT XACT_ABORT ANSI_NULLS QUOTED_IDENTIFIER ANSI_PADDING ANSI_WARNINGS ARITHABORT ARITHIGNORE CONCAT_NULL_YIELDS_NULL
NUMERIC_ROUNDABORT IMPLICIT_TRANSACTIONS ANSI_DEFAULTS ANSI_NULL_DFLT_ON ANSI_NULL_DFLT_OFF CURSOR_CLOSE_ON_COMMIT
SHOWPLAN_XML SHOWPLAN_ALL SHOWPLAN_TEXT NOEXEC PARSEONLY FMTONLY FORCEPLAN REMOTE_PROC_TRANSACTIONS
`.trim().split(/\s+/));

export const ON_OFF = words("ON OFF", "value");
export const TSQL_STATISTICS = words("IO TIME XML PROFILE", "statistics");
export const TSQL_DEADLOCK_PRIORITY = words("LOW NORMAL HIGH", "deadlock priority");
export const TSQL_DATEFORMAT = words("mdy dmy ymd ydm myd dym", "date format");

export const ISOLATION_LEVELS: Record<Dialect, Word[]> = pgFamily({
  tsql: words("READ_SP_UNCOMMITTED READ_SP_COMMITTED REPEATABLE_SP_READ SNAPSHOT SERIALIZABLE", "isolation level"),
  pg: words("READ_SP_UNCOMMITTED READ_SP_COMMITTED REPEATABLE_SP_READ SERIALIZABLE", "isolation level"),
  mySql: words("READ_SP_UNCOMMITTED READ_SP_COMMITTED REPEATABLE_SP_READ SERIALIZABLE", "isolation level"),
  oracle: words("READ_SP_COMMITTED SERIALIZABLE", "isolation level"),
  sqlite: [],
  duckDb: [],
  clickHouse: [],
  cql: [],
});

/** PostgreSQL `SET |` / `SHOW |` / `RESET |`: the settings a session may change. */
export const PG_SETTINGS = words(`
search_path statement_timeout lock_timeout idle_in_transaction_session_timeout work_mem maintenance_work_mem temp_buffers
TimeZone TIME_SP_ZONE client_encoding application_name DateStyle IntervalStyle role session_authorization
default_transaction_isolation default_transaction_read_only transaction_isolation enable_seqscan enable_indexscan
enable_bitmapscan enable_hashjoin enable_mergejoin enable_nestloop enable_partitionwise_join random_page_cost
seq_page_cost effective_cache_size effective_io_concurrency jit client_min_messages row_security synchronous_commit
max_parallel_workers_per_gather standard_conforming_strings check_function_bodies plan_cache_mode default_statistics_target
extra_float_digits bytea_output xmloption lc_messages lc_monetary lc_numeric lc_time vacuum_cost_delay
SCHEMA TRANSACTION SESSION_SP_CHARACTERISTICS_SP_AS_SP_TRANSACTION CONSTRAINTS
`, "setting");

export const PG_TRANSACTION_MODES = words("ISOLATION_SP_LEVEL READ_SP_ONLY READ_SP_WRITE DEFERRABLE NOT_SP_DEFERRABLE", "transaction mode");

/** MySQL / MariaDB `SET |` (statement start). */
export const MYSQL_SET_OPTIONS = words(`
sql_mode autocommit time_zone NAMES CHARACTER_SP_SET TRANSACTION foreign_key_checks unique_checks sql_safe_updates
max_execution_time group_concat_max_len innodb_lock_wait_timeout lock_wait_timeout wait_timeout interactive_timeout
net_read_timeout net_write_timeout sql_select_limit transaction_isolation transaction_read_only optimizer_switch profiling
character_set_client character_set_connection character_set_results collation_connection lc_time_names
div_precision_increment sql_big_selects sql_log_bin cte_max_recursion_depth max_heap_table_size tmp_table_size
sort_buffer_size join_buffer_size PASSWORD ROLE DEFAULT_SP_ROLE GLOBAL SESSION PERSIST
`, "variable");

export const MYSQL_TRANSACTION_MODES = words("ISOLATION_SP_LEVEL READ_SP_ONLY READ_SP_WRITE", "transaction mode");
export const MYSQL_CHARSETS = words("utf8mb4 utf8mb3 utf8 latin1 ascii binary ucs2 utf16 utf32", "character set");

/** DuckDB `SET |` / `RESET |` / `PRAGMA |`-style settings. */
export const DUCKDB_SETTINGS = words(`
threads memory_limit max_memory temp_directory max_temp_directory_size default_order default_null_order
preserve_insertion_order enable_progress_bar enable_progress_bar_print enable_object_cache TimeZone Calendar search_path
schema null_order explain_output file_search_path enable_profiling profiling_mode profiling_output custom_profiling_settings
checkpoint_threshold wal_autocheckpoint immediate_transaction_mode worker_threads errors_as_json arrow_large_buffer_size
autoinstall_known_extensions autoload_known_extensions allow_unsigned_extensions enable_external_access lock_configuration
http_timeout http_retries ordered_aggregate_threshold integer_division late_materialization_max_rows
`, "setting");

/** SQLite `PRAGMA |`. */
export const SQLITE_PRAGMAS = words(`
foreign_keys journal_mode synchronous table_info( table_xinfo( table_list index_list( index_info( index_xinfo(
foreign_key_list( foreign_key_check integrity_check quick_check user_version application_id busy_timeout cache_size
page_size page_count freelist_count temp_store wal_checkpoint wal_autocheckpoint optimize recursive_triggers
case_sensitive_like defer_foreign_keys encoding auto_vacuum incremental_vacuum mmap_size compile_options database_list
function_list collation_list module_list pragma_list schema_version legacy_alter_table query_only cell_size_check
ignore_check_constraints secure_delete locking_mode max_page_count analysis_limit hard_heap_limit soft_heap_limit
threads trusted_schema
`, "pragma");

/** DuckDB `PRAGMA |`. */
export const DUCKDB_PRAGMAS = words(`
table_info( show_tables show_tables_expanded show_databases database_size storage_info( version platform threads
memory_limit enable_profiling disable_profiling profiling_output enable_progress_bar disable_progress_bar
enable_object_cache disable_object_cache force_checkpoint enable_checkpoint_on_shutdown disable_checkpoint_on_shutdown
collations functions metadata_info user_agent
`, "pragma");

/** Pragmas whose argument is a table: `PRAGMA table_info(|`. */
export const TABLE_PRAGMAS = new Set(["TABLE_INFO", "TABLE_XINFO", "INDEX_LIST", "FOREIGN_KEY_LIST", "STORAGE_INFO", "FOREIGN_KEY_CHECK"]);

/** Oracle `ALTER SESSION SET |`. */
export const ORACLE_SESSION_PARAMS = words(`
CURRENT_SCHEMA NLS_DATE_FORMAT NLS_TIMESTAMP_FORMAT NLS_TIMESTAMP_TZ_FORMAT NLS_LANGUAGE NLS_TERRITORY NLS_SORT NLS_COMP
NLS_NUMERIC_CHARACTERS NLS_CURRENCY NLS_DATE_LANGUAGE NLS_LENGTH_SEMANTICS TIME_ZONE OPTIMIZER_MODE
OPTIMIZER_FEATURES_ENABLE STATISTICS_LEVEL SQL_TRACE DDL_LOCK_TIMEOUT PLSQL_WARNINGS PLSQL_CODE_TYPE PLSQL_OPTIMIZE_LEVEL
EDITION CONTAINER ISOLATION_LEVEL CURSOR_SHARING QUERY_REWRITE_ENABLED PARALLEL_DEGREE_POLICY RESULT_CACHE_MODE
WORKAREA_SIZE_POLICY SORT_AREA_SIZE HASH_AREA_SIZE DB_FILE_MULTIBLOCK_READ_COUNT TRACEFILE_IDENTIFIER
`, "session parameter");

export const ORACLE_ALTER_SESSION = words(`
SET ENABLE_SP_PARALLEL_SP_DML DISABLE_SP_PARALLEL_SP_DML FORCE_SP_PARALLEL_SP_DML ENABLE_SP_PARALLEL_SP_QUERY
DISABLE_SP_PARALLEL_SP_QUERY ENABLE_SP_PARALLEL_SP_DDL DISABLE_SP_PARALLEL_SP_DDL CLOSE_SP_DATABASE_SP_LINK ADVISE_SP_COMMIT
ADVISE_SP_ROLLBACK ENABLE_SP_RESUMABLE DISABLE_SP_RESUMABLE SYNC_SP_WITH_SP_PRIMARY
`, "ALTER SESSION");

export const ORACLE_TRANSACTION_MODES = words("READ_SP_ONLY READ_SP_WRITE ISOLATION_SP_LEVEL USE_SP_ROLLBACK_SP_SEGMENT NAME", "transaction mode");

// ---------------------------------------------------------------------------------------------- dates

/** T-SQL DATEADD / DATEDIFF / DATEPART / DATENAME / DATETRUNC / DATE_BUCKET's first argument. */
export const TSQL_DATEPARTS = pairs(`
year=date part (yy, yyyy); quarter=date part (qq, q); month=date part (mm, m); dayofyear=date part (dy, y);
day=date part (dd, d); week=date part (wk, ww); weekday=date part (dw, w); hour=date part (hh); minute=date part (mi, n);
second=date part (ss, s); millisecond=date part (ms); microsecond=date part (mcs); nanosecond=date part (ns);
iso_week=date part (isowk, isoww); tzoffset=date part (tz), DATEPART only
`);

/** `EXTRACT(| FROM …)` per dialect. */
export const EXTRACT_FIELDS: Record<Dialect, Word[]> = pgFamily({
  tsql: [],
  pg: words(`century day decade dow doy epoch hour isodow isoyear julian microseconds millennium milliseconds minute month
quarter second timezone timezone_hour timezone_minute week year`, "field"),
  mySql: words(`MICROSECOND SECOND MINUTE HOUR DAY WEEK MONTH QUARTER YEAR SECOND_MICROSECOND MINUTE_MICROSECOND MINUTE_SECOND
HOUR_MICROSECOND HOUR_SECOND HOUR_MINUTE DAY_MICROSECOND DAY_SECOND DAY_MINUTE DAY_HOUR YEAR_MONTH`, "unit"),
  oracle: words("YEAR MONTH DAY HOUR MINUTE SECOND TIMEZONE_HOUR TIMEZONE_MINUTE TIMEZONE_REGION TIMEZONE_ABBR", "field"),
  duckDb: words(`year month day hour minute second millisecond microsecond quarter week dayofweek dayofyear isodow isoyear
yearweek epoch century decade millennium era julian timezone timezone_hour timezone_minute`, "field"),
  sqlite: [],
  clickHouse: words("YEAR QUARTER MONTH WEEK DAY HOUR MINUTE SECOND", "field"),
  cql: [],
});

/** `INTERVAL n |` / `INTERVAL '1' |` units per dialect; MySQL's also for TIMESTAMPADD / TIMESTAMPDIFF's first argument. */
export const INTERVAL_UNITS: Record<Dialect, Word[]> = pgFamily({
  tsql: [],
  pg: words("YEAR MONTH DAY HOUR MINUTE SECOND YEAR_SP_TO_SP_MONTH DAY_SP_TO_SP_HOUR DAY_SP_TO_SP_MINUTE DAY_SP_TO_SP_SECOND HOUR_SP_TO_SP_MINUTE HOUR_SP_TO_SP_SECOND MINUTE_SP_TO_SP_SECOND", "interval unit"),
  mySql: EXTRACT_FIELDS.mySql.map((w) => ({ ...w, detail: "interval unit" })),
  oracle: words("YEAR MONTH DAY HOUR MINUTE SECOND YEAR_SP_TO_SP_MONTH DAY_SP_TO_SP_SECOND", "interval unit"),
  duckDb: words("YEAR YEARS MONTH MONTHS DAY DAYS HOUR HOURS MINUTE MINUTES SECOND SECONDS MILLISECOND MILLISECONDS MICROSECOND MICROSECONDS WEEK WEEKS QUARTER QUARTERS DECADE CENTURY MILLENNIUM", "interval unit"),
  sqlite: [],
  clickHouse: words("NANOSECOND MICROSECOND MILLISECOND SECOND MINUTE HOUR DAY WEEK MONTH QUARTER YEAR", "interval unit"),
  cql: [],
});

export const MYSQL_TIMESTAMP_UNITS = words("MICROSECOND SECOND MINUTE HOUR DAY WEEK MONTH QUARTER YEAR", "unit");

/** PostgreSQL / DuckDB `date_trunc('|'` / `date_part('|'` (inside the string: no quotes inserted). */
export const STRING_DATEPARTS: Record<Dialect, Word[]> = pgFamily({
  tsql: [],
  pg: words("microseconds milliseconds second minute hour day week month quarter year decade century millennium", "date part"),
  duckDb: words("microseconds milliseconds second minute hour day week month quarter year decade century millennium isoyear dow doy epoch", "date part"),
  mySql: [],
  oracle: [],
  sqlite: [],
  clickHouse: words("nanosecond microsecond millisecond second minute hour day week month quarter year", "date part"),
  cql: [],
});

// ---------------------------------------------------------------------------------------------- collations

export const COLLATIONS: Record<Dialect, Word[]> = pgFamily({
  tsql: words(`DATABASE_DEFAULT SQL_Latin1_General_CP1_CI_AS SQL_Latin1_General_CP1_CS_AS Latin1_General_CI_AS Latin1_General_CS_AS
Latin1_General_CI_AI Latin1_General_100_CI_AS Latin1_General_100_CI_AS_SC Latin1_General_100_CI_AS_SC_UTF8
Latin1_General_100_BIN2 Latin1_General_100_BIN2_UTF8 Latin1_General_BIN Latin1_General_BIN2 SQL_Latin1_General_CP1_CI_AI`, "collation"),
  pg: [
    { label: "C", detail: "collation", insert: '"C"' },
    { label: "POSIX", detail: "collation", insert: '"POSIX"' },
    { label: "default", detail: "collation", insert: '"default"' },
    { label: "ucs_basic", detail: "collation" },
    { label: "unicode", detail: "collation (ICU)" },
    { label: "und-x-icu", detail: "collation (ICU)", insert: '"und-x-icu"' },
    { label: "en-US-x-icu", detail: "collation (ICU)", insert: '"en-US-x-icu"' },
  ],
  mySql: words(`utf8mb4_0900_ai_ci utf8mb4_0900_as_cs utf8mb4_0900_as_ci utf8mb4_0900_bin utf8mb4_general_ci utf8mb4_unicode_ci
utf8mb4_unicode_520_ci utf8mb4_bin utf8mb4_uca1400_ai_ci utf8mb3_general_ci utf8mb3_bin latin1_swedish_ci latin1_general_ci
latin1_bin ascii_general_ci binary`, "collation"),
  sqlite: words("BINARY NOCASE RTRIM", "collation"),
  duckDb: [...words("binary nocase noaccent nfc", "collation"), { label: "nocase.noaccent", detail: "collation", insert: '"nocase.noaccent"' }],
  oracle: words("BINARY BINARY_CI BINARY_AI USING_NLS_COMP USING_NLS_SORT USING_NLS_SORT_CI USING_NLS_SORT_AI GENERIC_M GENERIC_M_CI GENERIC_M_AI", "collation"),
  clickHouse: [],
  cql: [],
});

// ---------------------------------------------------------------------------------------------- CONVERT styles

/** T-SQL `CONVERT(type, expr, |`: the style numbers with the format each gives. */
export const TSQL_CONVERT_STYLES = pairs(`
0=mon dd yyyy hh:miAM (default); 1=mm/dd/yy; 101=mm/dd/yyyy (US); 2=yy.mm.dd; 102=yyyy.mm.dd (ANSI); 3=dd/mm/yy;
103=dd/mm/yyyy (British/French); 104=dd.mm.yyyy (German); 105=dd-mm-yyyy (Italian); 106=dd mon yyyy; 107=Mon dd, yyyy;
108=hh:mi:ss; 109=mon dd yyyy hh:mi:ss:mmmAM; 110=mm-dd-yyyy (USA); 111=yyyy/mm/dd (Japan); 112=yyyymmdd (ISO);
113=dd mon yyyy hh:mi:ss:mmm (Europe); 114=hh:mi:ss:mmm; 120=yyyy-mm-dd hh:mi:ss (ODBC canonical);
121=yyyy-mm-dd hh:mi:ss.mmm (ODBC with ms); 23=yyyy-mm-dd; 126=yyyy-mm-ddThh:mi:ss.mmm (ISO 8601);
127=yyyy-mm-ddThh:mi:ss.mmmZ (ISO 8601 with time zone); 130=dd mon yyyy hh:mi:ss:mmmAM (Hijri); 131=dd/mm/yyyy hh:mi:ss:mmmAM (Hijri)
`);

// ---------------------------------------------------------------------------------------------- DDL actions

/** `ALTER TABLE t |`. */
export const ALTER_TABLE_ACTIONS: Record<Dialect, Word[]> = pgFamily({
  tsql: words("ADD ALTER_SP_COLUMN DROP_SP_COLUMN DROP_SP_CONSTRAINT ADD_SP_CONSTRAINT WITH_SP_CHECK NOCHECK_SP_CONSTRAINT CHECK_SP_CONSTRAINT ENABLE_SP_TRIGGER DISABLE_SP_TRIGGER SWITCH REBUILD SET", "ALTER TABLE"),
  pg: words("ADD_SP_COLUMN ADD_SP_CONSTRAINT ALTER_SP_COLUMN DROP_SP_COLUMN DROP_SP_CONSTRAINT RENAME_SP_COLUMN RENAME_SP_TO RENAME_SP_CONSTRAINT SET_SP_SCHEMA OWNER_SP_TO ENABLE_SP_TRIGGER DISABLE_SP_TRIGGER ENABLE_SP_ROW_SP_LEVEL_SP_SECURITY ATTACH_SP_PARTITION DETACH_SP_PARTITION VALIDATE_SP_CONSTRAINT", "ALTER TABLE"),
  mySql: words("ADD_SP_COLUMN ADD_SP_INDEX ADD_SP_CONSTRAINT ADD_SP_PRIMARY_SP_KEY ADD_SP_FOREIGN_SP_KEY ALTER_SP_COLUMN MODIFY_SP_COLUMN CHANGE_SP_COLUMN DROP_SP_COLUMN DROP_SP_INDEX DROP_SP_FOREIGN_SP_KEY DROP_SP_PRIMARY_SP_KEY RENAME_SP_COLUMN RENAME_SP_INDEX RENAME_SP_TO ENGINE CONVERT_SP_TO_SP_CHARACTER_SP_SET AUTO_INCREMENT", "ALTER TABLE"),
  sqlite: words("ADD_SP_COLUMN DROP_SP_COLUMN RENAME_SP_COLUMN RENAME_SP_TO", "ALTER TABLE"),
  duckDb: words("ADD_SP_COLUMN ALTER_SP_COLUMN DROP_SP_COLUMN RENAME_SP_COLUMN RENAME_SP_TO ADD_SP_PRIMARY_SP_KEY", "ALTER TABLE"),
  oracle: words("ADD MODIFY DROP_SP_COLUMN DROP_SP_CONSTRAINT ADD_SP_CONSTRAINT RENAME_SP_COLUMN RENAME_SP_TO RENAME_SP_CONSTRAINT ENABLE_SP_CONSTRAINT DISABLE_SP_CONSTRAINT SET_SP_UNUSED_SP_COLUMN DROP_SP_UNUSED_SP_COLUMNS MOVE SHRINK_SP_SPACE", "ALTER TABLE"),
  clickHouse: words("ADD_SP_COLUMN DROP_SP_COLUMN MODIFY_SP_COLUMN RENAME_SP_COLUMN COMMENT_SP_COLUMN ADD_SP_INDEX DROP_SP_INDEX MODIFY_SP_ORDER_SP_BY MODIFY_SP_TTL UPDATE DELETE_SP_WHERE DROP_SP_PARTITION DETACH_SP_PARTITION ATTACH_SP_PARTITION FREEZE MODIFY_SP_SETTING", "ALTER TABLE"),
  cql: words("ADD DROP RENAME WITH", "ALTER TABLE"),
});

/** `ALTER TABLE t ADD |`. */
export const ADD_WORDS: Record<Dialect, Word[]> = pgFamily({
  tsql: words("CONSTRAINT PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK DEFAULT", "ALTER TABLE ADD"),
  pg: words("COLUMN CONSTRAINT PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK EXCLUDE", "ALTER TABLE ADD"),
  mySql: words("COLUMN INDEX KEY CONSTRAINT PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK FULLTEXT SPATIAL PARTITION", "ALTER TABLE ADD"),
  sqlite: words("COLUMN", "ALTER TABLE ADD"),
  duckDb: words("COLUMN PRIMARY_SP_KEY", "ALTER TABLE ADD"),
  oracle: words("CONSTRAINT PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK PARTITION", "ALTER TABLE ADD"),
  clickHouse: words("COLUMN INDEX PROJECTION CONSTRAINT", "ALTER TABLE ADD"),
  cql: [], // the column's name follows at once: CQL writes no COLUMN
});

/** `ALTER TABLE t DROP |`. */
export const DROP_WORDS: Record<Dialect, Word[]> = pgFamily({
  tsql: words("COLUMN CONSTRAINT", "ALTER TABLE DROP"),
  pg: words("COLUMN CONSTRAINT", "ALTER TABLE DROP"),
  mySql: words("COLUMN INDEX KEY PRIMARY_SP_KEY FOREIGN_SP_KEY CONSTRAINT CHECK PARTITION", "ALTER TABLE DROP"),
  sqlite: words("COLUMN", "ALTER TABLE DROP"),
  duckDb: words("COLUMN", "ALTER TABLE DROP"),
  oracle: words("COLUMN CONSTRAINT PRIMARY_SP_KEY UNIQUE PARTITION UNUSED_SP_COLUMNS", "ALTER TABLE DROP"),
  clickHouse: words("COLUMN INDEX PROJECTION CONSTRAINT PARTITION", "ALTER TABLE DROP"),
  cql: [],
});

/** `ADD CONSTRAINT name |`. */
export const CONSTRAINT_KINDS: Record<Dialect, Word[]> = pgFamily({
  tsql: words("PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK DEFAULT", "constraint"),
  pg: words("PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK EXCLUDE", "constraint"),
  mySql: words("PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK", "constraint"),
  sqlite: words("PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK", "constraint"),
  duckDb: words("PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK", "constraint"),
  oracle: words("PRIMARY_SP_KEY FOREIGN_SP_KEY UNIQUE CHECK", "constraint"),
  clickHouse: words("CHECK ASSUME", "constraint"),
  cql: [],
});

/** PostgreSQL / DuckDB `ALTER TABLE t ALTER COLUMN c |`. */
export const ALTER_COLUMN_ACTIONS = words("TYPE SET_SP_DATA_SP_TYPE SET_SP_DEFAULT DROP_SP_DEFAULT SET_SP_NOT_SP_NULL DROP_SP_NOT_SP_NULL", "ALTER COLUMN");

/** Oracle `seq.|`. */
export const ORACLE_SEQUENCE_COLUMNS = words("NEXTVAL CURRVAL", "sequence");
