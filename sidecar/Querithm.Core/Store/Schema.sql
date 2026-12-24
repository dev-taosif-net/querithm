-- Local store (§8). One SQLite file, WAL mode, owned by the sidecar. The current schema (user_version = LocalStore.Version);
-- LocalStore migrates older files to it before this script runs.
CREATE TABLE IF NOT EXISTS profile (
  id TEXT PRIMARY KEY, name TEXT NOT NULL, engine TEXT NOT NULL,          -- EnumText of Engine; unknown text = unsupported profile
  host TEXT, port INTEGER, auth TEXT, username TEXT,                      -- no password column, ever
  database_default TEXT, environment TEXT, color TEXT, group_name TEXT,
  tls_mode TEXT, trust_cert INTEGER, timeout_s INTEGER, options_json TEXT,
  created_at INTEGER, updated_at INTEGER,
  location TEXT,                                                          -- NULL = server | 'file' | 'memory' (v4)
  file_grant_id TEXT                                                      -- the shell's grant for a file database; never a path (v4)
);

-- Connection groups (v12). A group is a row here (an empty group made with New) or a name at least one profile carries
-- in group_name; name_key is GroupNames.Key (NFKC, upper case), so spellings that differ only in case or form are one group.
CREATE TABLE IF NOT EXISTS profile_group (
  name_key TEXT PRIMARY KEY, name TEXT NOT NULL,
  created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS schema_snapshot (
  profile_id TEXT, database TEXT, refreshed_at INTEGER, server_version TEXT,
  status TEXT,                                                            -- 'fresh' | 'stale' | 'refreshing' | 'error'
  error TEXT,
  notes TEXT,                                                             -- JSON array: what the last refresh could not read (v7)
  search_path TEXT,                                                       -- JSON array: where unqualified names resolve for the login (v14)
  ansi_quotes INTEGER, table_names_case_sensitive INTEGER,                -- MySQL / MariaDB name reading, NULL when not read (v16)
  only_full_group_by INTEGER,                                             -- MySQL / MariaDB / TiDB sql_mode ONLY_FULL_GROUP_BY, NULL when not read (v19)
  PRIMARY KEY (profile_id, database)
);

CREATE TABLE IF NOT EXISTS obj (
  profile_id TEXT, database TEXT, object_id INTEGER,
  schema_name TEXT, name TEXT, kind TEXT,                                 -- 'table','view','proc','func','tvf','type','sequence','synonym','trigger','package','packageBody'
  modify_date INTEGER, definition_hash TEXT, return_type TEXT,
  parent_object_id INTEGER,                                               -- a trigger's table or view (v2)
  no_rollback_engine TEXT,                                                -- MySQL / MariaDB: a table engine without transactions (v6)
  note TEXT,                                                              -- shown beside the name: invalid, materialized view … (v7)
  spec_object_id INTEGER,                                                 -- Oracle: a package body's specification (v8)
  members TEXT,                                                           -- Oracle: a package specification's subprograms, JSON array of display text (v8)
  target_object_id INTEGER,                                               -- Oracle: the listed object a synonym names (v9)
  row_address TEXT,                                                       -- Oracle: whether a table's ROWID stays put: heap | iot | moves (v10)
  comment TEXT,                                                           -- the object's description, bounded (v14)
  PRIMARY KEY (profile_id, database, object_id)
);
CREATE INDEX IF NOT EXISTS obj_name ON obj (profile_id, database, name COLLATE NOCASE);

CREATE TABLE IF NOT EXISTS col (
  profile_id TEXT, database TEXT, object_id INTEGER, ordinal INTEGER,
  name TEXT, type_name TEXT, max_len INTEGER, precision INTEGER, scale INTEGER,
  nullable INTEGER, is_identity INTEGER, is_computed INTEGER, default_expr TEXT,
  comment TEXT,                                                           -- the column's description, bounded (v14)
  key_role TEXT, key_position INTEGER, key_descending INTEGER,            -- Cassandra: partition | clustering | static, place in that part from 1, DESC (v20)
  PRIMARY KEY (profile_id, database, object_id, ordinal)
);

CREATE TABLE IF NOT EXISTS param (
  profile_id TEXT, database TEXT, object_id INTEGER, ordinal INTEGER,
  name TEXT, type_name TEXT, max_len INTEGER, is_output INTEGER, has_default INTEGER,
  default_expr TEXT,                                                      -- the default as written, when known (v14)
  PRIMARY KEY (profile_id, database, object_id, ordinal)
);

CREATE TABLE IF NOT EXISTS fk (
  profile_id TEXT, database TEXT, name TEXT, parent_object_id INTEGER, referenced_object_id INTEGER,
  columns_json TEXT,                                                      -- [{parent:'x', referenced:'y'}]
  PRIMARY KEY (profile_id, database, parent_object_id, name)              -- v13: a name is unique per table, not per database
);

CREATE TABLE IF NOT EXISTS idx (
  profile_id TEXT, database TEXT, object_id INTEGER, name TEXT, is_unique INTEGER, is_primary INTEGER,
  columns_json TEXT,
  not_key INTEGER,                                                        -- partial / filtered, expression part, disabled: never a grid row key (v6)
  from_constraint INTEGER,                                                -- a PRIMARY KEY / UNIQUE constraint, not CREATE INDEX (v15)
  PRIMARY KEY (profile_id, database, object_id, name)
);

CREATE TABLE IF NOT EXISTS definition_cache (
  profile_id TEXT, database TEXT, object_id INTEGER, definition TEXT, fetched_at INTEGER,
  PRIMARY KEY (profile_id, database, object_id)
);

-- v5 (L17): preview (the first 500 characters) and sql_length, so lists never read whole texts; NULL in rows an older
-- build wrote (read with substr / length instead).
CREATE TABLE IF NOT EXISTS history (
  id INTEGER PRIMARY KEY, profile_id TEXT, database TEXT, executed_at INTEGER,
  sql TEXT, elapsed_ms INTEGER, rows_affected INTEGER, status TEXT, error TEXT,
  preview TEXT, sql_length INTEGER
);
CREATE VIRTUAL TABLE IF NOT EXISTS history_fts USING fts5(sql, content='history', content_rowid='id');
CREATE TRIGGER IF NOT EXISTS history_ai AFTER INSERT ON history BEGIN
  INSERT INTO history_fts(rowid, sql) VALUES (new.id, new.sql);
END;
CREATE TRIGGER IF NOT EXISTS history_ad AFTER DELETE ON history BEGIN
  INSERT INTO history_fts(history_fts, rowid, sql) VALUES ('delete', old.id, old.sql);
END;

CREATE TABLE IF NOT EXISTS script (
  id TEXT PRIMARY KEY, path TEXT, title TEXT, profile_id TEXT, database TEXT,
  last_opened_at INTEGER, cursor_offset INTEGER
);

CREATE TABLE IF NOT EXISTS setting (key TEXT PRIMARY KEY, value_json TEXT);

-- Completion usage (v11): how often and how lately an editor item was accepted, per database, to rank completion.
-- User data (object names): local only, never logged; deleted with its profile; at most 2,000 rows per database.
-- score (v16): the decayed weight at last_used_at; each use halves it per half-life since the last one, then adds 1.
-- NULL in a row an older build wrote: read as uses.
CREATE TABLE IF NOT EXISTS completion_usage (
  profile_id TEXT NOT NULL, database TEXT NOT NULL, item TEXT NOT NULL,
  uses INTEGER NOT NULL, last_used_at INTEGER NOT NULL, score REAL,
  PRIMARY KEY (profile_id, database, item)
);

-- Activity monitor alert rules (v17): only the rules the user changed; numbers, no server data. Deleted with the profile.
CREATE TABLE IF NOT EXISTS monitor_alert_rule (
  profile_id TEXT NOT NULL, rule TEXT NOT NULL,                           -- EnumText of AlertRuleKind; unknown text = skipped
  enabled INTEGER NOT NULL, threshold REAL NOT NULL, for_s INTEGER NOT NULL, updated_at INTEGER NOT NULL,
  PRIMARY KEY (profile_id, rule)
);

-- Joins the user declared (v18), as stored names; JSON arrays of columns. User data: never logged; deleted with the profile.
CREATE TABLE IF NOT EXISTS user_join (
  id TEXT PRIMARY KEY, profile_id TEXT NOT NULL, database TEXT NOT NULL,
  schema_name TEXT NOT NULL, table_name TEXT NOT NULL, columns_json TEXT NOT NULL,
  ref_schema TEXT NOT NULL, ref_table TEXT NOT NULL, ref_columns_json TEXT NOT NULL, created_at INTEGER NOT NULL,
  UNIQUE (profile_id, database, schema_name, table_name, columns_json, ref_schema, ref_table, ref_columns_json)
);

-- Snippet library (v3). User data: bodies are never logged.
CREATE TABLE IF NOT EXISTS snippet (
  id TEXT PRIMARY KEY, title TEXT NOT NULL, prefix TEXT NOT NULL, body TEXT NOT NULL,
  dialect TEXT,                                                           -- 'tsql' | 'pg' | NULL (any)
  tags_json TEXT, created_at INTEGER, updated_at INTEGER
);
-- Prefixes are unique per dialect, where a NULL dialect overlaps every dialect: SnippetStore.Save checks that inside
-- its write transaction, which a plain index cannot express. (snippet_prefix was a global UNIQUE index in dev builds.)
DROP INDEX IF EXISTS snippet_prefix;
CREATE INDEX IF NOT EXISTS snippet_prefix_lookup ON snippet (prefix COLLATE NOCASE);
