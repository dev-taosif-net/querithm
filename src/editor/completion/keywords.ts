// Static word tables for the tier-1 scanner and completion (§9). Pure data, per dialect.
import type { Dialect, Engine, ObjectKind } from "../../ipc/contract";
import { pgFamily } from "../../engines";

const set = (s: string): Set<string> => new Set(s.trim().split(/\s+/));

/** T-SQL reserved words (SQL Server docs) plus the non-reserved words that can never be an unquoted alias. */
const TSQL_RESERVED = set(`
ADD ALL ALTER AND ANY AS ASC AUTHORIZATION BACKUP BEGIN BETWEEN BREAK BROWSE BULK BY CASCADE CASE CHECK
CHECKPOINT CLOSE CLUSTERED COALESCE COLLATE COLUMN COMMIT COMPUTE CONSTRAINT CONTAINS CONTAINSTABLE CONTINUE
CONVERT CREATE CROSS CURRENT CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR DATABASE DBCC
DEALLOCATE DECLARE DEFAULT DELETE DENY DESC DISK DISTINCT DISTRIBUTED DOUBLE DROP DUMP ELSE END ERRLVL ESCAPE
EXCEPT EXEC EXECUTE EXISTS EXIT EXTERNAL FETCH FILE FILLFACTOR FOR FOREIGN FREETEXT FREETEXTTABLE FROM FULL
FUNCTION GOTO GRANT GROUP HAVING HOLDLOCK IDENTITY IDENTITY_INSERT IDENTITYCOL IF IN INDEX INNER INSERT
INTERSECT INTO IS JOIN KEY KILL LEFT LIKE LINENO LOAD MERGE NATIONAL NOCHECK NONCLUSTERED NOT NULL NULLIF OF
OFF OFFSETS ON OPEN OPENDATASOURCE OPENQUERY OPENROWSET OPENXML OPTION OR ORDER OUTER OVER PERCENT PIVOT PLAN
PRECISION PRIMARY PRINT PROC PROCEDURE PUBLIC RAISERROR READ READTEXT RECONFIGURE REFERENCES REPLICATION
RESTORE RESTRICT RETURN REVERT REVOKE RIGHT ROLLBACK ROWCOUNT ROWGUIDCOL RULE SAVE SCHEMA SECURITYAUDIT SELECT
SESSION_USER SET SETUSER SHUTDOWN SOME STATISTICS SYSTEM_USER TABLE TABLESAMPLE TEXTSIZE THEN TO TOP TRAN
TRANSACTION TRIGGER TRUNCATE TRY_CONVERT TSEQUAL UNION UNIQUE UNPIVOT UPDATE UPDATETEXT USE USER VALUES
VARYING VIEW WAITFOR WHEN WHERE WHILE WITH WRITETEXT
APPLY OUTPUT MATCHED THROW TRY CATCH WINDOW USING OFFSET NEXT ROWS ONLY
`);

const PG_RESERVED = set(`
ALL ANALYSE ANALYZE AND ANY ARRAY AS ASC ASYMMETRIC BOTH CASE CAST CHECK COLLATE COLUMN CONSTRAINT CREATE
CURRENT_CATALOG CURRENT_DATE CURRENT_ROLE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER DEFAULT DEFERRABLE DESC
DISTINCT DO ELSE END EXCEPT FALSE FETCH FOR FOREIGN FROM GRANT GROUP HAVING IN INITIALLY INTERSECT INTO LATERAL
LEADING LIMIT LOCALTIME LOCALTIMESTAMP NOT NULL OFFSET ON ONLY OR ORDER PLACING PRIMARY REFERENCES RETURNING
SELECT SESSION_USER SOME SYMMETRIC SYSTEM_USER TABLE THEN TO TRAILING TRUE UNION UNIQUE USER USING VARIADIC
WHEN WHERE WINDOW WITH AUTHORIZATION BINARY COLLATION CONCURRENTLY CROSS CURRENT_SCHEMA FREEZE FULL ILIKE INNER
IS ISNULL JOIN LEFT LIKE NATURAL NOTNULL OUTER OVERLAPS RIGHT SIMILAR TABLESAMPLE VERBOSE
INSERT UPDATE DELETE MERGE SET VALUES BEGIN COMMIT ROLLBACK DECLARE CALL IF ELSIF LOOP RAISE PERFORM RETURN
CONFLICT NOTHING EXPLAIN VACUUM COPY TRUNCATE DROP ALTER
`);

/** SQLite's keywords (sqlite.org/lang_keywords.html) that cannot be an unquoted name or alias in practice. */
const SQLITE_RESERVED = set(`
ABORT ACTION ADD AFTER ALL ALTER ALWAYS ANALYZE AND AS ASC ATTACH AUTOINCREMENT BEFORE BEGIN BETWEEN BY CASCADE CASE
CAST CHECK COLLATE COLUMN COMMIT CONFLICT CONSTRAINT CREATE CROSS CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP DATABASE
DEFAULT DEFERRABLE DEFERRED DELETE DESC DETACH DISTINCT DO DROP EACH ELSE END ESCAPE EXCEPT EXCLUSIVE EXISTS EXPLAIN
FAIL FILTER FOREIGN FROM FULL GENERATED GLOB GROUP HAVING IF IGNORE IMMEDIATE IN INDEX INDEXED INITIALLY INNER INSERT
INSTEAD INTERSECT INTO IS ISNULL JOIN KEY LEFT LIKE LIMIT MATCH NATURAL NOT NOTHING NOTNULL NULL OF OFFSET ON OR
ORDER OUTER OVER PRAGMA PRIMARY QUERY RAISE RECURSIVE REFERENCES REGEXP REINDEX RELEASE RENAME REPLACE RESTRICT
RETURNING RIGHT ROLLBACK SAVEPOINT SELECT SET TABLE TEMP TEMPORARY THEN TO TRANSACTION TRIGGER UNION UNIQUE UPDATE
USING VACUUM VALUES VIEW VIRTUAL WHEN WHERE WINDOW WITH WITHOUT
`);

/** MySQL 8 reserved words (dev.mysql.com, "Keywords and Reserved Words") that statement analysis meets. */
const MYSQL_RESERVED = set(`
ACCESSIBLE ADD ALL ALTER ANALYZE AND AS ASC ASENSITIVE BEFORE BETWEEN BIGINT BINARY BLOB BOTH BY CALL CASCADE CASE
CHANGE CHAR CHARACTER CHECK COLLATE COLUMN CONDITION CONSTRAINT CONTINUE CONVERT CREATE CROSS CUBE CURRENT_DATE
CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR DATABASE DATABASES DAY_HOUR DAY_MICROSECOND DAY_MINUTE DAY_SECOND
DEC DECIMAL DECLARE DEFAULT DELAYED DELETE DESC DESCRIBE DETERMINISTIC DISTINCT DISTINCTROW DIV DOUBLE DROP DUAL EACH
ELSE ELSEIF ENCLOSED ESCAPED EXCEPT EXISTS EXIT EXPLAIN FALSE FETCH FLOAT FOR FORCE FOREIGN FROM FULLTEXT FUNCTION
GENERATED GET GRANT GROUP GROUPING GROUPS HAVING HIGH_PRIORITY IF IGNORE IN INDEX INFILE INNER INOUT INSENSITIVE
INSERT INT INTEGER INTERSECT INTERVAL INTO IS ITERATE JOIN KEY KEYS KILL LATERAL LEADING LEAVE LEFT LIKE LIMIT LINES
LOAD LOCALTIME LOCALTIMESTAMP LOCK LONG LOOP LOW_PRIORITY MATCH MOD MODIFIES NATURAL NOT NULL NUMERIC OF ON OPTIMIZE
OPTION OPTIONALLY OR ORDER OUT OUTER OUTFILE OVER PARTITION PRECISION PRIMARY PROCEDURE PURGE RANGE READ READS REAL
RECURSIVE REFERENCES REGEXP RELEASE RENAME REPEAT REPLACE REQUIRE RESIGNAL RESTRICT RETURN REVOKE RIGHT RLIKE ROW ROWS
SCHEMA SCHEMAS SELECT SENSITIVE SEPARATOR SET SHOW SIGNAL SMALLINT SPATIAL SPECIFIC SQL SQLEXCEPTION SQLSTATE
SQLWARNING STARTING STORED STRAIGHT_JOIN TABLE TERMINATED THEN TO TRAILING TRIGGER TRUE UNDO UNION UNIQUE UNLOCK
UNSIGNED UPDATE USAGE USE USING UTC_DATE UTC_TIME UTC_TIMESTAMP VALUES VARCHAR VARYING VIRTUAL WHEN WHERE WHILE WINDOW
WITH WRITE XOR YEAR_MONTH ZEROFILL BEGIN END COMMIT ROLLBACK START TRUNCATE
`);

/**
 * DuckDB 1.5.6's reserved and type/function-name keywords (duckdb_keywords(), categories "reserved" and "type_function"),
 * plus the statement verbs statement analysis meets.
 */
const DUCKDB_RESERVED = set(`
ALL ANALYSE ANALYZE AND ANY ARRAY AS ASC ASYMMETRIC BOTH CASE CAST CHECK COLLATE COLUMN CONSTRAINT CREATE DEFAULT
DEFERRABLE DESC DESCRIBE DISTINCT DO ELSE END EXCEPT FALSE FETCH FOR FOREIGN FROM GROUP HAVING IN INITIALLY INTERSECT
INTO LAMBDA LATERAL LEADING LIMIT NOT NULL OFFSET ON ONLY OR ORDER PIVOT PIVOT_LONGER PIVOT_WIDER PLACING PRIMARY
QUALIFY REFERENCES RETURNING SELECT SHOW SOME SUMMARIZE SYMMETRIC TABLE THEN TO TRAILING TRUE UNION UNIQUE UNPIVOT
USING VARIADIC WHEN WHERE WINDOW WITH
ANTI ASOF AT AUTHORIZATION BINARY BY COLLATION COLUMNS CONCURRENTLY CROSS FREEZE FULL GENERATED GLOB ILIKE INNER IS
ISNULL JOIN LEFT LIKE MAP NATURAL NOTNULL OUTER OVERLAPS POSITIONAL RIGHT SEMI SIMILAR STRUCT TABLESAMPLE TRY_CAST
UNPACK VERBOSE
INSERT UPDATE DELETE SET VALUES BEGIN COMMIT ROLLBACK CALL EXPLAIN VACUUM CHECKPOINT TRUNCATE DROP ALTER PRAGMA USE
`);

/**
 * Oracle's reserved words, exactly the sidecar's OracleKeywords (SQL reserved words from V$RESERVED_WORDS / the SQL
 * Language Reference, plus the PL/SQL reserved words): a catalog name that is one of them is quoted, as
 * OracleIdentifiers.QuoteIfNeeded does (keywords.test.ts reads the C# file to keep the two the same). Statement verbs
 * that are not reserved (COMMIT, MERGE, …) stay names; statement analysis reads words, not this set.
 */
const ORACLE_RESERVED = set(`
ACCESS ADD ALL ALTER AND ANY AS ASC AUDIT BETWEEN BY CHAR CHECK CLUSTER COLUMN COMMENT COMPRESS CONNECT CREATE CURRENT
DATE DECIMAL DEFAULT DELETE DESC DISTINCT DROP ELSE EXCEPT EXCLUSIVE EXISTS FILE FLOAT FOR FROM GRANT GROUP HAVING IDENTIFIED
IMMEDIATE IN INCREMENT INDEX INITIAL INSERT INTEGER INTERSECT INTO IS LEVEL LIKE LOCK LONG MAXEXTENTS MINUS MLSLABEL MODE
MODIFY NOAUDIT NOCOMPRESS NOT NOWAIT NULL NUMBER OF OFFLINE ON ONLINE OPTION OR ORDER PCTFREE PRIOR PUBLIC RAW RENAME
RESOURCE REVOKE ROW ROWID ROWNUM ROWS SELECT SESSION SET SHARE SIZE SMALLINT START SUCCESSFUL SYNONYM SYSDATE TABLE THEN
TO TRIGGER UID UNION UNIQUE UPDATE USER VALIDATE VALUES VARCHAR VARCHAR2 VIEW WHENEVER WHERE WITH
BEGIN CASE CURSOR DECLARE END EXCEPTION FETCH FUNCTION GOTO LOOP OPEN PACKAGE PROCEDURE RAISE RETURN TYPE WHEN WHILE
ELSIF EXIT IF OUT PRAGMA RECORD SUBTYPE
`);

/**
 * Phase D5: ClickHouse reserves few words; these start or end a clause, so a name spelled as one is quoted (as the sidecar's
 * ClickHouseLanguageService.ReservedWords).
 */
const CLICKHOUSE_RESERVED = set(`
ALL AND ANTI ANY ARRAY AS ASC ASOF BETWEEN BY CASE CAST CROSS DESC DISTINCT ELSE END EXCEPT EXISTS FALSE FINAL FORMAT FROM FULL
GLOBAL GROUP HAVING ILIKE IN INNER INTERSECT INTERVAL INTO IS JOIN LEFT LIKE LIMIT NOT NULL OFFSET ON OR ORDER OUTER PASTE
PREWHERE QUALIFY RIGHT SAMPLE SELECT SEMI SETTINGS THEN TO TOP TOTALS TRUE UNION USING WHEN WHERE WINDOW WITH
`);

/**
 * Phase D8: the words CQL lets no name be without quotes (the sidecar's CqlKeywords.Reserved, tried one by one on 4.1 and
 * 5.0). Most of CQL's keywords are plain names too (key, type, values), so a list of all of them would quote far too much.
 */
const CQL_RESERVED = set(`
ADD ALLOW ALTER AND APPLY ASC AUTHORIZE BATCH BEGIN BY COLUMNFAMILY CREATE DELETE DESC DESCRIBE DROP ENTRIES EXECUTE FALSE
FROM FULL GRANT IF IN INDEX INFINITY INSERT INTO IS KEYSPACE LIMIT MATERIALIZED MODIFY NAN NORECURSIVE NOT NULL OF ON OR ORDER
PRIMARY RENAME REVOKE SCHEMA SELECT SET TABLE TO TOKEN TRUE TRUNCATE UNLOGGED UPDATE USE USING VIEW WHERE WITH
`);

/**
 * Words CQL refuses as the bare name of a user type, and of a function or an aggregate, beside the reserved ones (the
 * sidecar's CqlKeywords; cqlBuiltins.test.ts holds the two together).
 */
const CQL_NOT_BARE: Partial<Record<ObjectKind, ReadonlySet<string>>> = {
  type: new Set(("ascii bigint bitstring blob boolean byte cast complex count counter date decimal distinct double duration enum float inet int interval json macaddr " +
    "maxwritetime smallint text time timestamp timeuuid tinyint ttl uuid varchar varint writetime").split(" ")),
  func: new Set("cast distinct json key maxwritetime ttl writetime".split(" ")),
};

/** Whether an object of `kind` called `name` needs quotes although a table of that name would not. */
export const quotedAs = (kind: ObjectKind, name: string, dialect: Dialect): boolean => dialect === "cql" && !!CQL_NOT_BARE[kind]?.has(name);

const RESERVED: Record<Dialect, Set<string>> = pgFamily({
  tsql: TSQL_RESERVED, pg: PG_RESERVED, sqlite: SQLITE_RESERVED, mySql: MYSQL_RESERVED, duckDb: DUCKDB_RESERVED, oracle: ORACLE_RESERVED,
  clickHouse: CLICKHOUSE_RESERVED, cql: CQL_RESERVED,
});

export function reservedWords(dialect: Dialect): Set<string> {
  return RESERVED[dialect];
}

/** Every word that is reserved on some engine. */
export const RESERVED_SOMEWHERE = new Set(Object.values(RESERVED).flatMap((words) => [...words]));

/** Keywords that start a statement when met at paren depth 0 in the middle of another one (subject to context rules). */
const TSQL_STMT = set(`
SELECT INSERT UPDATE DELETE MERGE WITH DECLARE SET EXEC EXECUTE IF WHILE BEGIN END ELSE CREATE ALTER DROP USE
PRINT RETURN RAISERROR THROW TRUNCATE GOTO WAITFOR BREAK CONTINUE DEALLOCATE OPEN CLOSE FETCH COMMIT ROLLBACK
SAVE GRANT REVOKE DENY DBCC BACKUP RESTORE BULK CHECKPOINT KILL RECONFIGURE REVERT SHUTDOWN
`);
const PG_STMT = set(`
SELECT INSERT UPDATE DELETE MERGE WITH DECLARE SET CALL IF ELSIF ELSE END BEGIN CREATE ALTER DROP TRUNCATE
COMMIT ROLLBACK GRANT REVOKE COPY VACUUM ANALYZE EXPLAIN PERFORM RAISE RETURN EXIT CONTINUE OPEN CLOSE FETCH
MOVE LISTEN NOTIFY REFRESH REINDEX CLUSTER LOCK COMMENT SHOW RESET DISCARD
`);

const SQLITE_STMT = set(`
SELECT INSERT REPLACE UPDATE DELETE WITH CREATE ALTER DROP BEGIN COMMIT END ROLLBACK SAVEPOINT RELEASE ATTACH DETACH
PRAGMA VACUUM ANALYZE REINDEX EXPLAIN
`);
const MYSQL_STMT = set(`
SELECT INSERT REPLACE UPDATE DELETE WITH SET CALL CREATE ALTER DROP TRUNCATE RENAME USE SHOW DESCRIBE DESC EXPLAIN
BEGIN START COMMIT ROLLBACK SAVEPOINT RELEASE GRANT REVOKE LOCK UNLOCK DECLARE IF ELSEIF ELSE END WHILE REPEAT LOOP
LEAVE ITERATE RETURN OPEN CLOSE FETCH SIGNAL RESIGNAL ANALYZE OPTIMIZE CHECK HANDLER LOAD DO KILL FLUSH PREPARE
EXECUTE DEALLOCATE
`);

/** DuckDB statement verbs (DuckDB requires ';' between statements: the sidecar splits on it only, see DuckDbTokenizer). */
const DUCKDB_STMT = set(`
SELECT FROM INSERT UPDATE DELETE WITH CREATE ALTER DROP TRUNCATE BEGIN COMMIT END ROLLBACK ABORT SET RESET USE SHOW
DESCRIBE SUMMARIZE EXPLAIN PRAGMA CALL CHECKPOINT VACUUM ANALYZE PIVOT UNPIVOT COMMENT PREPARE EXECUTE DEALLOCATE
`);

/** Oracle statement verbs (statement boundaries are SQL*Plus's: oracleStatements.ts, as the sidecar's OracleSplitter). */
const ORACLE_STMT = set(`
SELECT INSERT UPDATE DELETE MERGE WITH CREATE ALTER DROP TRUNCATE RENAME COMMENT GRANT REVOKE COMMIT ROLLBACK SAVEPOINT
SET LOCK EXPLAIN CALL DECLARE BEGIN END IF ELSIF ELSE LOOP WHILE FOR EXIT RETURN RAISE OPEN CLOSE FETCH EXECUTE PURGE
FLASHBACK ANALYZE AUDIT NOAUDIT
`);

/** ClickHouse statement verbs (one statement per request over HTTP: the sidecar splits on ';' only, see ClickHouseTokenizer). */
const CLICKHOUSE_STMT = set(`
SELECT INSERT DELETE UPDATE WITH CREATE ALTER DROP TRUNCATE RENAME EXCHANGE ATTACH DETACH OPTIMIZE SHOW DESCRIBE DESC EXPLAIN
EXISTS CHECK KILL SYSTEM GRANT REVOKE UNDROP
`);

/**
 * CQL statement verbs. Not LIST (`ALTER TABLE t ADD tags list<text>`) or DESC (`ORDER BY at DESC`): both are more often
 * something else, and a `;` stands between statements anyway (the sidecar's CqlScript splits on it, and never in a batch).
 */
const CQL_STMT = set(`SELECT INSERT UPDATE DELETE BEGIN APPLY CREATE ALTER DROP TRUNCATE USE GRANT REVOKE DESCRIBE`);

/** CockroachDB (Phase D6): PostgreSQL's statement words plus UPSERT, which starts a statement as INSERT does. */
const CRDB_STMT = new Set([...PG_STMT, "UPSERT"]);
const STMT: Record<Dialect, Set<string>> = {
  tsql: TSQL_STMT, pg: PG_STMT, sqlite: SQLITE_STMT, mySql: MYSQL_STMT, duckDb: DUCKDB_STMT, oracle: ORACLE_STMT, clickHouse: CLICKHOUSE_STMT,
  cockroachDb: CRDB_STMT, cql: CQL_STMT,
};

export function statementKeywords(dialect: Dialect): Set<string> {
  return STMT[dialect];
}

/** Keywords that always start a statement at depth 0; safe restart points for a backward boundary search. */
export const ANCHOR_KEYWORDS = set(`DECLARE IF WHILE BEGIN PRINT RAISERROR TRUNCATE GOTO WAITFOR DEALLOCATE CREATE ELSIF`);

/** A statement keyword preceded by one of these words continues the current statement. */
export const CONTINUATION_PREV = set(`
UNION ALL INTERSECT EXCEPT MINUS AS FOR AFTER BEFORE OF OR INSTEAD DO GRANT REVOKE DENY QUERY IN WITH ROWS ROW
EXPLAIN ANALYZE ANALYSE VERBOSE VACUUM
`);

/**
 * Words after which the next word is an operand — a column, a value — never a statement verb (completion audit
 * 2026-11-25, H6): `SELECT comment, | FROM posts`, `WHERE p.open AND |`, `UPDATE posts SET comment = |`. An operator
 * before it counts the same (the scanner checks the token kind). Not ON: `SET NOCOUNT ON` ends a statement.
 */
export const OPERAND_PREV = set(`SELECT WHERE AND OR NOT BY WHEN HAVING DISTINCT IN LIKE ILIKE IS BETWEEN CASE RETURNING SET`);

/**
 * Verbs that begin the next statement even in an operand slot when they start a new line (`… WHERE ⏎UPDATE t`): no
 * engine takes one of them as an unquoted column there, unlike COMMENT, OPEN, START or BEGIN, which stay names.
 */
export const NEWLINE_VERBS = set(`SELECT INSERT UPDATE DELETE MERGE WITH CREATE ALTER DROP TRUNCATE DECLARE EXEC EXECUTE CALL SET`);

/** Words after which the next word names a routine (`CALL refresh(`, `EXEC open_orders`), never a statement verb. */
export const ROUTINE_PREV = set(`CALL EXEC EXECUTE PERFORM`);

/**
 * Statement verbs that are also functions of the dialect: followed by `(` they are a call (MySQL `IF(c, a, b)`,
 * `REPLACE(s, a, b)`, `INSERT(s, p, n, t)`, `REPEAT(s, n)`, `TRUNCATE(x, d)`; SQLite `replace(…)`), except where a block
 * starts a statement (MySQL's `THEN IF (…) THEN` inside a stored program, see BLOCK_PREV).
 */
const FUNCTION_VERBS: Record<Dialect, Set<string>> = pgFamily({
  tsql: new Set(), pg: new Set(), duckDb: new Set(), oracle: new Set(),
  sqlite: set(`REPLACE`), mySql: set(`IF REPLACE INSERT REPEAT TRUNCATE`), clickHouse: set(`EXISTS`), cql: new Set(),
});

export function functionVerbs(dialect: Dialect): Set<string> {
  return FUNCTION_VERBS[dialect];
}

/** Words that open a block of statements: a verb right after one starts a statement even when a `(` follows. */
export const BLOCK_PREV = set(`BEGIN THEN ELSE DO LOOP REPEAT`);

/** Object-kind words; `IF` after one of these is `IF [NOT] EXISTS`, not a statement. */
export const OBJECT_KIND_WORDS = set(`
TABLE VIEW PROCEDURE PROC FUNCTION INDEX SCHEMA DATABASE TRIGGER SEQUENCE TYPE COLUMN CONSTRAINT EXTENSION
ROLE USER SYNONYM LOGIN DOMAIN
`);

/** Words that end a SELECT projection list at its depth. */
export const PROJECTION_END = set(`FROM INTO WHERE GROUP ORDER HAVING UNION EXCEPT INTERSECT WINDOW LIMIT OFFSET FETCH FOR OPTION`);

/** T-SQL table hints accepted in `t (NOLOCK)` / `t WITH (...)`. */
export const TABLE_HINTS = set(`
NOLOCK READUNCOMMITTED UPDLOCK ROWLOCK HOLDLOCK TABLOCK TABLOCKX NOWAIT READPAST XLOCK PAGLOCK SERIALIZABLE
REPEATABLEREAD READCOMMITTED READCOMMITTEDLOCK SNAPSHOT FORCESEEK FORCESCAN NOEXPAND INDEX KEEPIDENTITY
KEEPDEFAULTS IGNORE_CONSTRAINTS IGNORE_TRIGGERS SPATIAL_WINDOW_MAX_CELLS
`);

export interface DataType { name: string; snippet?: string }

const TSQL_TYPES: DataType[] = [
  { name: "int" }, { name: "bigint" }, { name: "smallint" }, { name: "tinyint" }, { name: "bit" },
  { name: "decimal", snippet: "decimal(${1:18}, ${2:2})" }, { name: "numeric", snippet: "numeric(${1:18}, ${2:2})" },
  { name: "money" }, { name: "smallmoney" }, { name: "float" }, { name: "real" },
  { name: "date" }, { name: "time" }, { name: "datetime" }, { name: "datetime2", snippet: "datetime2(${1:7})" },
  { name: "datetimeoffset" }, { name: "smalldatetime" },
  { name: "char", snippet: "char(${1:10})" }, { name: "varchar", snippet: "varchar(${1:50})" },
  { name: "nchar", snippet: "nchar(${1:10})" }, { name: "nvarchar", snippet: "nvarchar(${1:50})" },
  { name: "nvarchar(max)" }, { name: "varchar(max)" }, { name: "varbinary", snippet: "varbinary(${1:max})" },
  { name: "binary", snippet: "binary(${1:16})" }, { name: "text" }, { name: "ntext" }, { name: "image" },
  { name: "uniqueidentifier" }, { name: "xml" }, { name: "sql_variant" }, { name: "hierarchyid" },
  { name: "geography" }, { name: "geometry" }, { name: "rowversion" }, { name: "sysname" }, { name: "json" },
];

const PG_TYPES: DataType[] = [
  { name: "integer" }, { name: "int" }, { name: "bigint" }, { name: "smallint" }, { name: "serial" },
  { name: "bigserial" }, { name: "numeric", snippet: "numeric(${1:18}, ${2:2})" }, { name: "decimal" },
  { name: "real" }, { name: "double precision" }, { name: "money" }, { name: "text" },
  { name: "varchar", snippet: "varchar(${1:50})" }, { name: "char", snippet: "char(${1:10})" },
  { name: "boolean" }, { name: "bytea" }, { name: "date" }, { name: "time" }, { name: "timestamp" },
  { name: "timestamptz" }, { name: "interval" }, { name: "uuid" }, { name: "json" }, { name: "jsonb" },
  { name: "xml" }, { name: "inet" }, { name: "cidr" }, { name: "tsvector" }, { name: "record" },
  { name: "void" }, { name: "anyelement" }, { name: "text[]" }, { name: "integer[]" },
];

/** SQLite's storage classes and the type names that give its affinities. */
const SQLITE_TYPES: DataType[] = [
  { name: "INTEGER" }, { name: "REAL" }, { name: "TEXT" }, { name: "BLOB" }, { name: "NUMERIC" }, { name: "ANY" },
  { name: "INTEGER PRIMARY KEY" }, { name: "BOOLEAN" }, { name: "DATE" }, { name: "DATETIME" },
  { name: "VARCHAR", snippet: "VARCHAR(${1:50})" }, { name: "DECIMAL", snippet: "DECIMAL(${1:18}, ${2:2})" },
];

const MYSQL_TYPES: DataType[] = [
  { name: "int" }, { name: "bigint" }, { name: "smallint" }, { name: "tinyint" }, { name: "mediumint" },
  { name: "int unsigned" }, { name: "bigint unsigned" }, { name: "decimal", snippet: "decimal(${1:18}, ${2:2})" },
  { name: "float" }, { name: "double" }, { name: "bit" }, { name: "boolean" },
  { name: "date" }, { name: "time" }, { name: "datetime" }, { name: "timestamp" }, { name: "year" },
  { name: "char", snippet: "char(${1:10})" }, { name: "varchar", snippet: "varchar(${1:255})" },
  { name: "text" }, { name: "mediumtext" }, { name: "longtext" }, { name: "binary", snippet: "binary(${1:16})" },
  { name: "varbinary", snippet: "varbinary(${1:255})" }, { name: "blob" }, { name: "longblob" },
  { name: "enum", snippet: "enum(${1:'a', 'b'})" }, { name: "set", snippet: "set(${1:'a', 'b'})" }, { name: "json" },
  { name: "geometry" },
];

const DUCKDB_TYPES: DataType[] = [
  { name: "INTEGER" }, { name: "BIGINT" }, { name: "SMALLINT" }, { name: "TINYINT" }, { name: "HUGEINT" },
  { name: "UINTEGER" }, { name: "UBIGINT" }, { name: "DECIMAL", snippet: "DECIMAL(${1:18}, ${2:3})" }, { name: "DOUBLE" },
  { name: "FLOAT" }, { name: "BOOLEAN" }, { name: "VARCHAR" }, { name: "BLOB" }, { name: "DATE" }, { name: "TIME" },
  { name: "TIMESTAMP" }, { name: "TIMESTAMPTZ" }, { name: "INTERVAL" }, { name: "UUID" }, { name: "JSON" },
  { name: "BIT" }, { name: "INTEGER[]" }, { name: "VARCHAR[]" }, { name: "STRUCT", snippet: "STRUCT(${1:a} ${2:INTEGER})" },
  { name: "MAP", snippet: "MAP(${1:VARCHAR}, ${2:INTEGER})" }, { name: "ENUM", snippet: "ENUM(${1:'a', 'b'})" },
  { name: "UNION", snippet: "UNION(${1:n} ${2:INTEGER}, ${3:s} ${4:VARCHAR})" },
];

const ORACLE_TYPES: DataType[] = [
  { name: "NUMBER", snippet: "NUMBER(${1:10}, ${2:0})" }, { name: "INTEGER" }, { name: "BINARY_FLOAT" }, { name: "BINARY_DOUBLE" },
  { name: "VARCHAR2", snippet: "VARCHAR2(${1:100} CHAR)" }, { name: "NVARCHAR2", snippet: "NVARCHAR2(${1:100})" },
  { name: "CHAR", snippet: "CHAR(${1:1})" }, { name: "CLOB" }, { name: "NCLOB" }, { name: "BLOB" }, { name: "RAW", snippet: "RAW(${1:16})" },
  { name: "DATE" }, { name: "TIMESTAMP" }, { name: "TIMESTAMP WITH TIME ZONE" }, { name: "TIMESTAMP WITH LOCAL TIME ZONE" },
  { name: "INTERVAL YEAR TO MONTH" }, { name: "INTERVAL DAY TO SECOND" }, { name: "BOOLEAN" }, { name: "JSON" }, { name: "ROWID" },
];

const CLICKHOUSE_TYPES: DataType[] = [
  { name: "UInt8" }, { name: "UInt16" }, { name: "UInt32" }, { name: "UInt64" }, { name: "UInt128" }, { name: "UInt256" }, { name: "Int8" },
  { name: "Int16" }, { name: "Int32" }, { name: "Int64" }, { name: "Int128" }, { name: "Int256" }, { name: "Float32" }, { name: "Float64" },
  { name: "Decimal", snippet: "Decimal(${1:18}, ${2:4})" }, { name: "Bool" }, { name: "String" }, { name: "FixedString", snippet: "FixedString(${1:16})" },
  { name: "UUID" }, { name: "Date" }, { name: "Date32" }, { name: "DateTime" }, { name: "DateTime64", snippet: "DateTime64(${1:3})" },
  { name: "Enum8", snippet: "Enum8(${1:'a'} = 1)" }, { name: "LowCardinality", snippet: "LowCardinality(${1:String})" },
  { name: "Nullable", snippet: "Nullable(${1:String})" }, { name: "Array", snippet: "Array(${1:String})" },
  { name: "Tuple", snippet: "Tuple(${1:a} ${2:String})" }, { name: "Map", snippet: "Map(${1:String}, ${2:UInt64})" }, { name: "JSON" },
  { name: "IPv4" }, { name: "IPv6" },
];

/** CQL's native types and the ones that hold others. `vector` is from 5.0: the sidecar offers it where the server has it. */
const CQL_TYPES: DataType[] = [
  { name: "text" }, { name: "int" }, { name: "bigint" }, { name: "uuid" }, { name: "timeuuid" }, { name: "timestamp" }, { name: "date" },
  { name: "time" }, { name: "boolean" }, { name: "decimal" }, { name: "double" }, { name: "float" }, { name: "smallint" }, { name: "tinyint" },
  { name: "varint" }, { name: "counter" }, { name: "blob" }, { name: "inet" }, { name: "duration" }, { name: "ascii" }, { name: "varchar" },
  { name: "list", snippet: "list<${1:text}>" }, { name: "set", snippet: "set<${1:text}>" }, { name: "map", snippet: "map<${1:text}, ${2:text}>" },
  { name: "tuple", snippet: "tuple<${1:text}, ${2:int}>" }, { name: "frozen", snippet: "frozen<${1:list<text>}>" },
];

const TYPES: Record<Dialect, DataType[]> = pgFamily({
  tsql: TSQL_TYPES, pg: PG_TYPES, sqlite: SQLITE_TYPES, mySql: MYSQL_TYPES, duckDb: DUCKDB_TYPES, oracle: ORACLE_TYPES, clickHouse: CLICKHOUSE_TYPES,
  cql: CQL_TYPES,
});

export function dataTypes(dialect: Dialect): DataType[] {
  return TYPES[dialect];
}

const TSQL_FUNCS = `COUNT SUM AVG MIN MAX COUNT_BIG STRING_AGG GETDATE GETUTCDATE SYSDATETIME SYSUTCDATETIME DATEADD DATEDIFF
DATEPART DATENAME EOMONTH DATEFROMPARTS FORMAT ISNULL COALESCE NULLIF IIF CAST CONVERT TRY_CAST TRY_CONVERT LEN
DATALENGTH LEFT RIGHT SUBSTRING CHARINDEX PATINDEX REPLACE LTRIM RTRIM TRIM UPPER LOWER CONCAT CONCAT_WS STUFF
REPLICATE ROUND ABS CEILING FLOOR POWER SQRT ROW_NUMBER RANK DENSE_RANK NTILE LAG LEAD FIRST_VALUE LAST_VALUE
NEWID NEWSEQUENTIALID SCOPE_IDENTITY OBJECT_ID OBJECT_NAME DB_NAME SCHEMA_NAME SUSER_SNAME JSON_VALUE JSON_QUERY
JSON_MODIFY ISJSON OPENJSON STRING_SPLIT ISNUMERIC CHOOSE ERROR_MESSAGE ERROR_NUMBER ERROR_LINE`;
const PG_FUNCS = `count sum avg min max string_agg array_agg now current_date current_timestamp date_trunc date_part
extract age coalesce nullif greatest least length lower upper substring position replace trim btrim ltrim rtrim
concat concat_ws to_char to_date to_timestamp to_number round abs ceil floor power sqrt row_number rank
dense_rank ntile lag lead first_value last_value jsonb_build_object json_build_object json_agg jsonb_agg
jsonb_set to_jsonb generate_series unnest gen_random_uuid random format split_part regexp_replace left right`;

const SQLITE_FUNCS = `count sum total avg min max group_concat abs changes char coalesce format glob hex ifnull iif instr
last_insert_rowid length like lower ltrim nullif printf quote random randomblob replace round rtrim sign substr substring
trim typeof unhex unicode upper zeroblob date time datetime julianday unixepoch strftime json json_extract json_object
json_array json_group_array json_group_object json_each json_tree row_number rank dense_rank ntile lag lead
first_value last_value`;
const MYSQL_FUNCS = `COUNT SUM AVG MIN MAX GROUP_CONCAT JSON_ARRAYAGG JSON_OBJECTAGG NOW CURDATE CURTIME SYSDATE DATE_ADD
DATE_SUB DATEDIFF DATE_FORMAT STR_TO_DATE TIMESTAMPDIFF EXTRACT YEAR MONTH DAY IFNULL COALESCE NULLIF IF CAST CONVERT
LENGTH CHAR_LENGTH CONCAT CONCAT_WS SUBSTRING SUBSTRING_INDEX LOCATE REPLACE LOWER UPPER TRIM LTRIM RTRIM LPAD RPAD
LEFT RIGHT ROUND ABS CEIL FLOOR POWER SQRT RAND UUID LAST_INSERT_ID ROW_COUNT FOUND_ROWS DATABASE USER JSON_EXTRACT
JSON_UNQUOTE JSON_OBJECT JSON_ARRAY JSON_CONTAINS JSON_SET ROW_NUMBER RANK DENSE_RANK NTILE LAG LEAD FIRST_VALUE
LAST_VALUE`;

const DUCKDB_FUNCS = `count sum avg min max string_agg list array_agg first last arg_min arg_max any_value median mode
quantile_cont approx_count_distinct now current_date current_timestamp date_trunc date_part date_diff date_add strftime
strptime epoch make_date age coalesce nullif greatest least ifnull length lower upper substring position replace trim
concat concat_ws regexp_matches regexp_replace regexp_extract split_part string_split starts_with ends_with contains
format printf round abs ceil floor power sqrt row_number rank dense_rank ntile lag lead first_value last_value
list_value list_transform list_filter list_sort list_contains unnest range generate_series struct_pack map
json_extract json_extract_string to_json from_json gen_random_uuid random hash md5 typeof try_cast`;

const ORACLE_FUNCS = `COUNT SUM AVG MIN MAX LISTAGG SYSDATE SYSTIMESTAMP CURRENT_DATE CURRENT_TIMESTAMP ADD_MONTHS MONTHS_BETWEEN
LAST_DAY NEXT_DAY TRUNC ROUND EXTRACT TO_CHAR TO_DATE TO_TIMESTAMP TO_NUMBER CAST NVL NVL2 COALESCE NULLIF DECODE GREATEST
LEAST LENGTH LOWER UPPER INITCAP SUBSTR INSTR REPLACE TRIM LTRIM RTRIM LPAD RPAD CONCAT REGEXP_LIKE REGEXP_SUBSTR
REGEXP_REPLACE ABS CEIL FLOOR POWER SQRT MOD ROW_NUMBER RANK DENSE_RANK NTILE LAG LEAD FIRST_VALUE LAST_VALUE SYS_GUID
SYS_CONTEXT USER JSON_VALUE JSON_QUERY JSON_OBJECT JSON_ARRAY`;

const CLICKHOUSE_FUNCS = `count sum avg min max uniq uniqExact any anyLast argMin argMax groupArray groupUniqArray quantile quantiles
median topK countIf sumIf avgIf now today yesterday toDate toDateTime toDateTime64 toStartOfDay toStartOfHour toStartOfMonth
toStartOfInterval toYYYYMM toYear toMonth dateDiff dateAdd formatDateTime parseDateTimeBestEffort toString toUInt64 toInt64
toFloat64 toDecimal128 toTypeName coalesce ifNull nullIf if multiIf length lower upper substring position replaceAll trim
concat splitByChar arrayJoin arrayMap arrayFilter has hasAny indexOf arrayElement tuple tupleElement map mapKeys mapValues
JSONExtractString JSONExtractInt round abs floor ceil sqrt rand cityHash64 sipHash64 generateUUIDv4 row_number rank dense_rank
lagInFrame leadInFrame numbers greatest least empty notEmpty first_value last_value`;

/** The names 4.0 to 5.0 all have; the sidecar adds the ones only the connected version has (`to_date`, `current_date`). */
const CQL_FUNCS = `count min max sum avg token ttl writetime uuid now todate totimestamp tounixtimestamp mintimeuuid maxtimeuuid
currentdate currenttime currenttimestamp currenttimeuuid cast tojson fromjson`;

const FUNCS: Record<Dialect, string[]> = pgFamily({
  tsql: TSQL_FUNCS.split(/\s+/), pg: PG_FUNCS.split(/\s+/), sqlite: SQLITE_FUNCS.split(/\s+/), mySql: MYSQL_FUNCS.split(/\s+/),
  duckDb: DUCKDB_FUNCS.split(/\s+/), oracle: ORACLE_FUNCS.split(/\s+/), clickHouse: CLICKHOUSE_FUNCS.split(/\s+/),
  cql: CQL_FUNCS.split(/\s+/),
});
export function builtinFunctions(dialect: Dialect, engine?: Engine): string[] {
  return plus(FUNCS[dialect], "func", dialect, engine, ENGINE_FUNCS);
}

/**
 * Built-ins written without parentheses (the SQL standard's niladic functions): Oracle rejects `SYSDATE()` and
 * PostgreSQL `current_date()` (completion audit 2026-11-25, M18). MySQL's `SYSDATE()` and `USER()` take them.
 */
const NILADIC: Record<Dialect, Set<string>> = pgFamily({
  tsql: new Set(), sqlite: new Set(), mySql: new Set(),
  pg: set(`current_date current_timestamp`), duckDb: set(`current_date current_timestamp`),
  oracle: set(`SYSDATE SYSTIMESTAMP CURRENT_DATE CURRENT_TIMESTAMP USER`),
  clickHouse: new Set(), cql: new Set(),
});
/**
 * The other values written as one bare word, in the case their engine's functions have here. Apart from the functions, so that
 * `us|` is not the start of one (columnFirst.ts startsCommonWord): each is offered, and goes first when it is typed whole.
 */
const PG_VALUES = `current_time localtime localtimestamp current_user session_user user current_role current_catalog current_schema`.split(" ");
const VALUES: Record<Dialect, string[]> = pgFamily({
  tsql: `CURRENT_TIMESTAMP CURRENT_USER SESSION_USER SYSTEM_USER USER`.split(" "), pg: PG_VALUES, duckDb: [...PG_VALUES, "rowid"],
  mySql: `CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP LOCALTIME LOCALTIMESTAMP CURRENT_USER UTC_DATE UTC_TIME UTC_TIMESTAMP`.split(" "),
  oracle: `LOCALTIMESTAMP ROWNUM ROWID LEVEL UID DBTIMEZONE SESSIONTIMEZONE`.split(" "),
  sqlite: `CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP rowid`.split(" "), clickHouse: `current_timestamp current_date`.split(" "), cql: [],
});
export const bareValues = (dialect: Dialect): string[] => VALUES[dialect];
/** Engines without a boolean literal in SQL: SQL Server, Oracle before 23. */
export const hasBooleans = (dialect: Dialect): boolean => dialect !== "tsql" && dialect !== "oracle";
export function niladicFunctions(dialect: Dialect): Set<string> {
  return NILADIC[dialect];
}

/** `A | B C` as a list; none of an empty text (CQL has no words for some slots), never one empty keyword. */
const kw = (s: string): string[] => (s.trim() ? s.trim().split(/\s*\|\s*/) : []);

/** Statement-start keywords (clause 'unknown'). */
const STMT_KW_T = kw(`SELECT | INSERT INTO | UPDATE | DELETE FROM | MERGE | WITH | DECLARE | SET | EXEC | IF | ELSE | WHILE |
BEGIN | END | BEGIN TRAN | BEGIN TRY | BEGIN CATCH | END TRY | END CATCH | COMMIT | ROLLBACK | CREATE TABLE |
CREATE PROCEDURE | CREATE OR ALTER PROCEDURE | CREATE VIEW | CREATE FUNCTION | CREATE INDEX | ALTER TABLE | DROP TABLE |
TRUNCATE TABLE | USE | PRINT | RETURN | RAISERROR | THROW | GO | SET NOCOUNT ON`);
const STMT_KW_P = kw(`SELECT | INSERT INTO | UPDATE | DELETE FROM | MERGE INTO | WITH | CALL | DO | BEGIN | COMMIT | ROLLBACK |
CREATE TABLE | CREATE OR REPLACE FUNCTION | CREATE OR REPLACE PROCEDURE | CREATE VIEW | CREATE INDEX | ALTER TABLE |
DROP TABLE | TRUNCATE | EXPLAIN | EXPLAIN ANALYZE | COPY | VACUUM | ANALYZE | SET | SHOW | GRANT | DECLARE | IF |
ELSIF | ELSE | END IF | LOOP | END LOOP | RETURN | RETURN QUERY | PERFORM | RAISE NOTICE`);
const STMT_KW_S = kw(`SELECT | INSERT INTO | INSERT OR REPLACE INTO | REPLACE INTO | UPDATE | DELETE FROM | WITH | WITH RECURSIVE |
BEGIN | BEGIN IMMEDIATE | COMMIT | ROLLBACK | SAVEPOINT | RELEASE | CREATE TABLE | CREATE TABLE IF NOT EXISTS |
CREATE VIEW | CREATE INDEX | CREATE UNIQUE INDEX | CREATE TRIGGER | ALTER TABLE | DROP TABLE | DROP VIEW | DROP INDEX |
PRAGMA | VACUUM | ANALYZE | REINDEX | EXPLAIN | EXPLAIN QUERY PLAN | ATTACH DATABASE | DETACH DATABASE`);
const STMT_KW_M = kw(`SELECT | INSERT INTO | INSERT IGNORE INTO | REPLACE INTO | UPDATE | DELETE FROM | WITH | SET | CALL | USE |
START TRANSACTION | BEGIN | COMMIT | ROLLBACK | CREATE TABLE | CREATE TABLE IF NOT EXISTS | CREATE VIEW | CREATE INDEX |
CREATE PROCEDURE | CREATE FUNCTION | CREATE TRIGGER | ALTER TABLE | DROP TABLE | TRUNCATE TABLE | RENAME TABLE |
SHOW TABLES | SHOW DATABASES | SHOW CREATE TABLE | SHOW COLUMNS FROM | DESCRIBE | EXPLAIN | EXPLAIN FORMAT=JSON |
DECLARE | IF | ELSEIF | ELSE | END IF | WHILE | END WHILE | REPEAT | LOOP | END LOOP | LEAVE | RETURN | SIGNAL SQLSTATE`);
const STMT_KW_D = kw(`SELECT | FROM | INSERT INTO | INSERT OR REPLACE INTO | UPDATE | DELETE FROM | WITH | WITH RECURSIVE | BEGIN TRANSACTION |
COMMIT | ROLLBACK | CREATE TABLE | CREATE TABLE IF NOT EXISTS | CREATE OR REPLACE TABLE | CREATE VIEW | CREATE OR REPLACE VIEW |
CREATE INDEX | CREATE SEQUENCE | CREATE MACRO | CREATE TYPE | CREATE SCHEMA | ALTER TABLE | DROP TABLE | DROP VIEW | TRUNCATE |
DESCRIBE | SUMMARIZE | SHOW TABLES | PIVOT | UNPIVOT | EXPLAIN | EXPLAIN ANALYZE | CHECKPOINT | USE | SET schema`);

const EXPR_KW = kw(`AND | OR | NOT | NULL | IS NULL | IS NOT NULL | IN | LIKE | BETWEEN | EXISTS | CASE | WHEN | THEN | ELSE | END`);

/** With the engines' `INTERVAL '1 day'`. */
const EXPR_INTERVAL_KW = EXPR_KW.concat("INTERVAL");

const CLAUSE_KW: Record<string, Record<Dialect, string[]>> = {
  select: pgFamily({
    tsql: kw(`FROM | AS | DISTINCT | TOP | INTO | OVER | PARTITION BY | WHERE | GROUP BY | ORDER BY | UNION | UNION ALL`),
    pg: kw(`FROM | AS | DISTINCT | DISTINCT ON | INTO | OVER | PARTITION BY | WHERE | GROUP BY | ORDER BY | UNION | UNION ALL | LIMIT`),
    sqlite: kw(`FROM | AS | DISTINCT | OVER | PARTITION BY | WHERE | GROUP BY | ORDER BY | UNION | UNION ALL | LIMIT`),
    mySql: kw(`FROM | AS | DISTINCT | INTO | OVER | PARTITION BY | WHERE | GROUP BY | ORDER BY | UNION | UNION ALL | LIMIT`),
    duckDb: kw(`FROM | AS | DISTINCT | DISTINCT ON | EXCLUDE | REPLACE | OVER | PARTITION BY | WHERE | GROUP BY | GROUP BY ALL | ORDER BY | QUALIFY | UNION | UNION ALL | UNION BY NAME | LIMIT`),
    oracle: kw(`FROM | AS | DISTINCT | INTO | BULK COLLECT INTO | OVER | PARTITION BY | WHERE | GROUP BY | ORDER BY | UNION | UNION ALL | MINUS | FETCH FIRST`),
    clickHouse: kw(`FROM | AS | DISTINCT | DISTINCT ON | EXCEPT | REPLACE | OVER | PARTITION BY | PREWHERE | WHERE | GROUP BY | ORDER BY | UNION ALL | LIMIT | SETTINGS`),
    cql: kw(`FROM | AS | DISTINCT | JSON`),
  }),
  where: pgFamily({
    tsql: kw(`GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | OPTION`),
    pg: kw(`GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET | RETURNING | ILIKE`),
    sqlite: kw(`GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET | RETURNING | GLOB`),
    mySql: kw(`GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | REGEXP | FOR UPDATE`),
    duckDb: kw(`GROUP BY | GROUP BY ALL | ORDER BY | HAVING | QUALIFY | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET | RETURNING | ILIKE | GLOB`),
    oracle: kw(`GROUP BY | ORDER BY | HAVING | CONNECT BY | START WITH | UNION | UNION ALL | MINUS | INTERSECT | FETCH FIRST | FOR UPDATE | RETURNING`),
    clickHouse: kw(`GROUP BY | ORDER BY | HAVING | QUALIFY | UNION ALL | EXCEPT | INTERSECT | LIMIT | LIMIT BY | SETTINGS | ILIKE`),
    cql: kw(`GROUP BY | ORDER BY | PER PARTITION LIMIT | LIMIT | ALLOW FILTERING | IF`),
  }),
  on: pgFamily({
    tsql: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | JOIN | CROSS APPLY | OUTER APPLY | GROUP BY | ORDER BY`),
    pg: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | JOIN | GROUP BY | ORDER BY | LIMIT`),
    sqlite: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | JOIN | GROUP BY | ORDER BY | LIMIT`),
    mySql: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | CROSS JOIN | STRAIGHT_JOIN | JOIN | GROUP BY | ORDER BY | LIMIT`),
    duckDb: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | ASOF JOIN | POSITIONAL JOIN | JOIN | GROUP BY | ORDER BY | LIMIT`),
    oracle: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | JOIN | CROSS APPLY | OUTER APPLY | GROUP BY | ORDER BY`),
    clickHouse: kw(`WHERE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | ANY JOIN | ASOF JOIN | ARRAY JOIN | GLOBAL JOIN | JOIN | GROUP BY | ORDER BY | LIMIT`),
    cql: [],
  }),
  groupBy: pgFamily({
    tsql: kw(`HAVING | ORDER BY | ROLLUP | CUBE | GROUPING SETS`), pg: kw(`HAVING | ORDER BY | ROLLUP | CUBE | GROUPING SETS | LIMIT`),
    sqlite: kw(`HAVING | ORDER BY | LIMIT`), mySql: kw(`HAVING | ORDER BY | WITH ROLLUP | LIMIT`),
    duckDb: kw(`HAVING | QUALIFY | ORDER BY | ROLLUP | CUBE | GROUPING SETS | LIMIT`),
    oracle: kw(`HAVING | ORDER BY | ROLLUP | CUBE | GROUPING SETS`),
    clickHouse: kw(`HAVING | ORDER BY | WITH ROLLUP | WITH CUBE | WITH TOTALS | GROUPING SETS | LIMIT`),
    cql: kw(`ORDER BY | PER PARTITION LIMIT | LIMIT | ALLOW FILTERING`),
  }),
  having: pgFamily({ tsql: kw(`ORDER BY | UNION`), pg: kw(`ORDER BY | UNION | LIMIT`), sqlite: kw(`ORDER BY | UNION | LIMIT`), mySql: kw(`ORDER BY | UNION | LIMIT`),
    duckDb: kw(`QUALIFY | ORDER BY | UNION | LIMIT`), oracle: kw(`GROUP BY | ORDER BY | UNION | MINUS`), clickHouse: kw(`QUALIFY | ORDER BY | UNION ALL | LIMIT`), cql: [] }),
  orderBy: pgFamily({
    tsql: kw(`ASC | DESC | OFFSET | FETCH NEXT | ROWS | ONLY | OPTION`),
    pg: kw(`ASC | DESC | NULLS FIRST | NULLS LAST | LIMIT | OFFSET | FETCH FIRST`),
    sqlite: kw(`ASC | DESC | NULLS FIRST | NULLS LAST | COLLATE NOCASE | LIMIT | OFFSET`),
    mySql: kw(`ASC | DESC | LIMIT | FOR UPDATE`),
    duckDb: kw(`ASC | DESC | NULLS FIRST | NULLS LAST | LIMIT | OFFSET`),
    oracle: kw(`ASC | DESC | NULLS FIRST | NULLS LAST | OFFSET | FETCH FIRST | FOR UPDATE`),
    clickHouse: kw(`ASC | DESC | NULLS FIRST | NULLS LAST | WITH FILL | COLLATE | LIMIT | LIMIT BY | OFFSET | SETTINGS`),
    cql: kw(`ASC | DESC | PER PARTITION LIMIT | LIMIT | ALLOW FILTERING`),
  }),
  set: pgFamily({
    tsql: kw(`WHERE | FROM | OUTPUT | DEFAULT`), pg: kw(`WHERE | FROM | RETURNING | DEFAULT`),
    sqlite: kw(`WHERE | FROM | RETURNING | DEFAULT`), mySql: kw(`WHERE | ORDER BY | LIMIT | DEFAULT | VALUES`),
    duckDb: kw(`WHERE | FROM | RETURNING | DEFAULT`),
    oracle: kw(`WHERE | RETURNING | DEFAULT`),
    clickHouse: kw(`WHERE`),
    cql: kw(`WHERE`),
  }),
};

/** Keywords offered after a complete table reference in FROM/JOIN/UPDATE/DELETE/INTO. */
const AFTER_REF_T = kw(`WHERE | AS | INNER JOIN | LEFT JOIN | LEFT OUTER JOIN | RIGHT JOIN | FULL OUTER JOIN | CROSS JOIN | JOIN |
CROSS APPLY | OUTER APPLY | ON | WITH (NOLOCK) | GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT |
OPTION | FOR | PIVOT | UNPIVOT`);
const AFTER_REF_P = kw(`WHERE | AS | INNER JOIN | LEFT JOIN | LEFT OUTER JOIN | RIGHT JOIN | FULL OUTER JOIN | CROSS JOIN | JOIN |
JOIN LATERAL | ON | USING | GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET |
RETURNING | FOR UPDATE | TABLESAMPLE`);
const AFTER_REF_S = kw(`WHERE | AS | INNER JOIN | LEFT JOIN | LEFT OUTER JOIN | RIGHT JOIN | FULL OUTER JOIN | CROSS JOIN | JOIN |
ON | USING | INDEXED BY | NOT INDEXED | GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | RETURNING`);
const AFTER_REF_M = kw(`WHERE | AS | INNER JOIN | LEFT JOIN | LEFT OUTER JOIN | RIGHT JOIN | CROSS JOIN | STRAIGHT_JOIN | JOIN |
ON | USING | USE INDEX | FORCE INDEX | IGNORE INDEX | GROUP BY | ORDER BY | HAVING | UNION | UNION ALL | LIMIT | FOR UPDATE`);
const AFTER_REF_D = kw(`WHERE | AS | INNER JOIN | LEFT JOIN | LEFT OUTER JOIN | RIGHT JOIN | FULL OUTER JOIN | CROSS JOIN | JOIN |
ASOF JOIN | POSITIONAL JOIN | ANTI JOIN | SEMI JOIN | JOIN LATERAL | ON | USING | GROUP BY | GROUP BY ALL | ORDER BY | HAVING |
QUALIFY | UNION | UNION ALL | UNION BY NAME | EXCEPT | INTERSECT | LIMIT | OFFSET | RETURNING | USING SAMPLE | PIVOT | UNPIVOT`);
const AFTER_REF_O = kw(`WHERE | INNER JOIN | LEFT JOIN | LEFT OUTER JOIN | RIGHT JOIN | FULL OUTER JOIN | CROSS JOIN | JOIN |
CROSS APPLY | OUTER APPLY | ON | USING | GROUP BY | ORDER BY | HAVING | CONNECT BY | START WITH | UNION | UNION ALL | MINUS |
INTERSECT | FETCH FIRST | FOR UPDATE | PIVOT | UNPIVOT | SAMPLE | AS OF`);
const AFTER_REF_C = kw(`WHERE | PREWHERE | AS | FINAL | SAMPLE | INNER JOIN | LEFT JOIN | RIGHT JOIN | FULL JOIN | CROSS JOIN | ANY LEFT JOIN |
ASOF JOIN | SEMI JOIN | ANTI JOIN | ARRAY JOIN | LEFT ARRAY JOIN | GLOBAL JOIN | JOIN | ON | USING | GROUP BY | ORDER BY | HAVING |
UNION ALL | EXCEPT | INTERSECT | LIMIT | SETTINGS`);
const AFTER_REF_CQL = kw(`WHERE | GROUP BY | ORDER BY | PER PARTITION LIMIT | LIMIT | ALLOW FILTERING`);
const AFTER_REF: Record<Dialect, string[]> = pgFamily({
  tsql: AFTER_REF_T, pg: AFTER_REF_P, sqlite: AFTER_REF_S, mySql: AFTER_REF_M, duckDb: AFTER_REF_D, oracle: AFTER_REF_O, clickHouse: AFTER_REF_C,
  cql: AFTER_REF_CQL,
});
const AFTER_UPDATE: Record<Dialect, string[]> = pgFamily({
  tsql: kw(`SET | AS | WITH (ROWLOCK)`), pg: kw(`SET | AS`), sqlite: kw(`SET | AS`), mySql: kw(`SET | AS`), duckDb: kw(`SET | AS`), oracle: kw(`SET`),
  clickHouse: kw(`SET`), cql: kw(`SET | USING TTL | USING TIMESTAMP`),
});
const AFTER_DELETE: Record<Dialect, string[]> = pgFamily({
  tsql: kw(`FROM | WHERE | OUTPUT | AS`), pg: kw(`WHERE | USING | RETURNING | AS`), sqlite: kw(`WHERE | RETURNING | AS`),
  mySql: kw(`WHERE | ORDER BY | LIMIT | AS`), duckDb: kw(`WHERE | USING | RETURNING | AS`), oracle: kw(`WHERE | RETURNING`),
  clickHouse: kw(`WHERE | ON CLUSTER`), cql: kw(`WHERE | USING TIMESTAMP`),
});
const AFTER_INSERT_INTO: Record<Dialect, string> = pgFamily({
  tsql: `VALUES | SELECT | DEFAULT VALUES | EXEC | OUTPUT`, pg: `VALUES | SELECT | DEFAULT VALUES`, sqlite: `VALUES | SELECT | DEFAULT VALUES`,
  mySql: `VALUES | SELECT | SET`, duckDb: `VALUES | SELECT | DEFAULT VALUES | BY NAME`, oracle: `VALUES | SELECT`,
  clickHouse: `VALUES | SELECT | SETTINGS | FORMAT`, cql: `VALUES | JSON`,
});
const STMT_KW_O = kw(`SELECT | INSERT INTO | INSERT ALL | UPDATE | DELETE FROM | MERGE INTO | WITH | CREATE TABLE | CREATE OR REPLACE VIEW |
CREATE INDEX | CREATE SEQUENCE | CREATE OR REPLACE PROCEDURE | CREATE OR REPLACE FUNCTION | CREATE OR REPLACE PACKAGE |
CREATE OR REPLACE PACKAGE BODY | CREATE OR REPLACE TRIGGER | ALTER TABLE | DROP TABLE | DROP VIEW | TRUNCATE TABLE | COMMIT |
ROLLBACK | SAVEPOINT | DECLARE | BEGIN | EXPLAIN PLAN FOR | ALTER SESSION SET CURRENT_SCHEMA`);
const STMT_KW_C = kw(`SELECT | INSERT INTO | DELETE FROM | ALTER TABLE | WITH | CREATE TABLE | CREATE TABLE IF NOT EXISTS | CREATE VIEW |
CREATE OR REPLACE VIEW | CREATE MATERIALIZED VIEW | CREATE DATABASE | CREATE DICTIONARY | DROP TABLE | DROP VIEW | TRUNCATE TABLE |
RENAME TABLE | EXCHANGE TABLES | OPTIMIZE TABLE | SHOW TABLES | SHOW DATABASES | SHOW CREATE TABLE | DESCRIBE TABLE | EXPLAIN |
EXPLAIN PIPELINE | EXPLAIN ESTIMATE | EXISTS TABLE | KILL QUERY WHERE | SYSTEM`);
// What ends a batch is offered inside one (singleTable.ts), not at the start of a script.
const STMT_KW_CQL = kw(`SELECT | INSERT INTO | UPDATE | DELETE FROM | DELETE | BEGIN BATCH | BEGIN UNLOGGED BATCH | BEGIN COUNTER BATCH | USE | DESCRIBE |
CREATE TABLE | CREATE TABLE IF NOT EXISTS | CREATE KEYSPACE | CREATE INDEX | CREATE TYPE | CREATE MATERIALIZED VIEW | CREATE FUNCTION |
CREATE AGGREGATE | CREATE ROLE | ALTER TABLE | ALTER KEYSPACE | ALTER TYPE | DROP TABLE | DROP KEYSPACE | DROP INDEX | DROP TYPE |
DROP MATERIALIZED VIEW | DROP FUNCTION | TRUNCATE | GRANT | REVOKE | LIST ROLES`);
const STMT_KW: Record<Dialect, string[]> = pgFamily({
  tsql: STMT_KW_T, pg: STMT_KW_P, sqlite: STMT_KW_S, mySql: STMT_KW_M, duckDb: STMT_KW_D, oracle: STMT_KW_O, clickHouse: STMT_KW_C,
  cql: STMT_KW_CQL,
});

/**
 * Phase D7: an engine's own words on top of its dialect's (TiDB reads MySQL's dialect): statement starts and built-in
 * functions only that engine runs. Checked on TiDB 8.5.8 (every function answers, none is unknown).
 */
const ENGINE_STMT_KW: Partial<Record<Engine, string[]>> = {
  tiDb: kw(`BATCH ON | FLASHBACK TABLE | FLASHBACK DATABASE | RECOVER TABLE | SPLIT TABLE | IMPORT INTO | ADMIN SHOW DDL JOBS |
TRACE | PLAN REPLAYER DUMP EXPLAIN | BACKUP DATABASE | RESTORE DATABASE`),
};
const ENGINE_FUNCS: Partial<Record<Engine, string[]>> = {
  tiDb: `TIDB_VERSION TIDB_IS_DDL_OWNER TIDB_PARSE_TSO TIDB_PARSE_TSO_LOGICAL TIDB_CURRENT_TSO TIDB_BOUNDED_STALENESS
TIDB_DECODE_KEY TIDB_DECODE_PLAN TIDB_DECODE_BINARY_PLAN TIDB_DECODE_SQL_DIGESTS TIDB_ENCODE_SQL_DIGEST TIDB_SHARD
TIDB_ROW_CHECKSUM CURRENT_RESOURCE_GROUP`.split(/\s+/),
};
const withEngine = new Map<string, string[]>();
function plus(base: string[], kind: string, dialect: Dialect, engine: Engine | undefined, extra: Partial<Record<Engine, string[]>>): string[] {
  const own = engine ? extra[engine] : undefined;
  if (!own) return base;
  const key = `${kind}:${dialect}:${engine}`;
  let list = withEngine.get(key);
  if (!list) withEngine.set(key, (list = base.concat(own)));
  return list;
}

export function statementStartKeywords(dialect: Dialect, engine?: Engine): string[] {
  return plus(STMT_KW[dialect], "stmt", dialect, engine, ENGINE_STMT_KW);
}

export function clauseKeywords(clause: string, dialect: Dialect, engine?: Engine): string[] {
  const c = CLAUSE_KW[clause];
  const own = c ? c[dialect] : [];
  if (clause === "orderBy" || clause === "groupBy") return own;
  const list = own.concat(dialect === "tsql" || dialect === "sqlite" ? EXPR_KW : EXPR_INTERVAL_KW);
  return dialect === "mySql" && engine !== "tiDb" ? list.concat("SOUNDS LIKE") : list; // TiDB does not have it
}

const TAIL: Record<Dialect, string[]> = pgFamily({
  tsql: kw(`HAVING | UNION | UNION ALL | EXCEPT | INTERSECT | OPTION`), pg: kw(`HAVING | WINDOW | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET | FOR UPDATE`),
  sqlite: kw(`HAVING | WINDOW | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET`), mySql: kw(`HAVING | WINDOW | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | FOR UPDATE`),
  duckDb: kw(`HAVING | WINDOW | QUALIFY | UNION | UNION ALL | EXCEPT | INTERSECT | LIMIT | OFFSET`), oracle: kw(`HAVING | UNION | UNION ALL | MINUS | INTERSECT | FETCH FIRST | FOR UPDATE`),
  clickHouse: kw(`HAVING | WINDOW | QUALIFY | UNION ALL | EXCEPT | INTERSECT | LIMIT | SETTINGS | FORMAT`),
  cql: kw(`PER PARTITION LIMIT | LIMIT | ALLOW FILTERING`),
});
/** What may come late in a query, after any clause before it (follow.ts says where). */
export function queryTailKeywords(dialect: Dialect): string[] {
  return TAIL[dialect];
}

const AFTER_CALL: Record<Dialect, string[]> = pgFamily({
  tsql: kw(`OVER | WITHIN GROUP`), pg: kw(`OVER | FILTER | WITHIN GROUP`), sqlite: kw(`OVER | FILTER`), mySql: kw(`OVER`), duckDb: kw(`OVER | FILTER | WITHIN GROUP`),
  oracle: kw(`OVER | WITHIN GROUP`), clickHouse: kw(`OVER`), cql: [],
});
/** What an aggregate's call can go on with. */
export function afterCallKeywords(dialect: Dialect): string[] {
  return AFTER_CALL[dialect];
}

export function afterReferenceKeywords(clause: string, dialect: Dialect): string[] {
  if (clause === "update") return AFTER_UPDATE[dialect];
  if (clause === "delete") return AFTER_DELETE[dialect];
  if (clause === "insertInto") return kw(AFTER_INSERT_INTO[dialect]);
  return AFTER_REF[dialect];
}

const TABLE_CONTEXT: Record<Dialect, string> = pgFamily({
  tsql: `OPENJSON | OPENROWSET | OPENQUERY | STRING_SPLIT | SELECT`, pg: `LATERAL | ONLY | SELECT`, sqlite: `json_each | json_tree | SELECT`,
  mySql: `LATERAL | JSON_TABLE | SELECT`, duckDb: `LATERAL | range | generate_series | unnest | SELECT`, oracle: `LATERAL | TABLE | JSON_TABLE | XMLTABLE | SELECT`,
  clickHouse: `numbers | system.numbers | remote | url | file | s3 | SELECT`,
  cql: "", // no table functions and no subqueries
});
export function tableContextKeywords(dialect: Dialect): string[] {
  return kw(TABLE_CONTEXT[dialect]);
}

const VALUES_KW: Record<Dialect, string> = pgFamily({
  tsql: `VALUES | SELECT | DEFAULT VALUES | EXEC | OUTPUT`, pg: `VALUES | SELECT | DEFAULT VALUES | RETURNING`,
  sqlite: `VALUES | SELECT | DEFAULT VALUES | RETURNING`, mySql: `VALUES | SELECT | SET`, duckDb: `VALUES | SELECT | DEFAULT VALUES | RETURNING`, oracle: `VALUES | SELECT`,
  clickHouse: `VALUES | SELECT | SETTINGS`, cql: `VALUES | JSON`,
});
export function valuesKeywords(dialect: Dialect): string[] {
  return kw(VALUES_KW[dialect]);
}

const EXEC_ARG_VALUE: Record<Dialect, string> = pgFamily({
  tsql: `NULL | DEFAULT | OUTPUT`, pg: `NULL | DEFAULT`, sqlite: `NULL`, mySql: `NULL`, duckDb: `NULL`, oracle: `NULL | DEFAULT`, clickHouse: `NULL`,
  cql: `NULL`,
});
export function argValueKeywords(clause: string, dialect: Dialect): string[] {
  if (clause === "execArgs") return kw(EXEC_ARG_VALUE[dialect]);
  return kw(`NULL | DEFAULT`);
}

const EXEC_ARGS: Record<Dialect, string | null> = pgFamily({
  tsql: `OUTPUT | DEFAULT | NULL | WITH RECOMPILE`, pg: null, sqlite: null, mySql: null, duckDb: null, oracle: null, clickHouse: null, cql: null,
});
export function execArgsKeywords(dialect: Dialect): string[] {
  const k = EXEC_ARGS[dialect];
  return k ? kw(k) : [];
}

const DECLARE_KW: Record<Dialect, string> = pgFamily({
  tsql: `TABLE | CURSOR FOR | AS`, pg: `CONSTANT | NOT NULL | DEFAULT`, sqlite: `DEFAULT`, mySql: `DEFAULT | CURSOR FOR | CONDITION FOR | HANDLER FOR`,
  duckDb: `DEFAULT`, oracle: `CONSTANT | NOT NULL | DEFAULT | CURSOR IS | EXCEPTION`, clickHouse: `DEFAULT`, cql: "",
});
export function declareKeywords(dialect: Dialect): string[] {
  return kw(DECLARE_KW[dialect]);
}
