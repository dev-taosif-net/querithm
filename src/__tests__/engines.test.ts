// Phase D0e: the engine and dialect tables cover every value of the generated unions, every entry answers every trait,
// the helpers keep today's SQL Server / PostgreSQL decisions, and SQLite / MySQL get their own.
import { describe, expect, it } from "vitest";
import { DialectValues, EngineValues, type Dialect, type Engine } from "../ipc/contract";
import { actualPlanWithRun, assertNever, databaseIsSchema, DEFAULT_DIALECT, DEFAULT_ENGINE, DELIMIT, DIALECT_LIST, dialectForLanguage, dialectOf, dialectOfLanguage, DIALECTS, type DialectTraits, ENGINE_LIST, engineNames, ENGINES, ENGINES_BY_PLACE, engineTraits, type EngineTraits, foldIdentifier, isDialect, isEngine, isLocalEngine, knownDialect, knownEngine, languageOf, LOCAL_ENGINES, pgFamily, SERVER_ENGINES } from "../engines";

// One name per trait: a trait added to the interfaces without a test fails `satisfies` below.
const ENGINE_TRAITS = {
  label: "string", shortLabel: "string", listLabel: "string", badge: "string", dialect: "string", language: "string", defaultSchema: "string|null",
  defaultPort: "number|null", defaultAuth: "string", defaultUser: "string|null", defaultDatabase: "string|null", statisticsIo: "boolean",
  statisticsTime: "boolean", actualPlan: "string", actualPlanConfirm: "string|null", actualPlanRun: "string|null", trace: "boolean", debugger: "boolean",
  synonyms: "boolean", packages: "boolean", foreignServers: "boolean", dbLinks: "boolean", serverObjects: "boolean", linkedServersLabel: "string|null", triggerFunctions: "boolean",
  procedures: "boolean", monitor: "boolean", serverOutput: "boolean", locations: "object", hidden: "boolean",
  databaseNoun: "string", consistency: "boolean", queryTracing: "boolean", selectTopRows: "number", countRowsRefusal: "string|null", foreignKeysRefusal: "string|null",
  typeFields: "boolean",
  databaseOptional: "boolean",
} satisfies Record<keyof EngineTraits, string>;

const DIALECT_TRAITS = {
  label: "string", language: "string", defaultSchema: "string|null", quote: "function", regularIdentifier: "object", identifierFold: "string|null",
  stringLiteral: "function", useStatement: "boolean", serverDiagnostics: "boolean", dollarQuotedBodies: "boolean", loginSchema: "boolean",
  sharedSnippets: "boolean",
  singleTableQueries: "boolean",
  commandLines: "boolean",
} satisfies Record<keyof DialectTraits, string>;

const typeOf = (v: unknown) => (v === null ? "null" : typeof v);

describe("engine table", () => {
  it("has exactly the generated engines, in a stable list", () => {
    expect([...ENGINE_LIST].sort()).toEqual([...EngineValues].sort());
    expect(ENGINE_LIST.every(isEngine)).toBe(true);
  });

  it.each(ENGINE_LIST)("%s answers every trait with a value of the right type", (e) => {
    const t = ENGINES[e];
    // `hidden` is set only on an engine behind the sidecar's flag (Phase D7).
    expect(Object.keys(t).sort()).toEqual(Object.keys(ENGINE_TRAITS).filter((k) => k !== "hidden" || t.hidden !== undefined).sort());
    for (const [k, want] of Object.entries(ENGINE_TRAITS)) expect(want.split("|"), `${e}.${k}`).toContain(typeOf(t[k as keyof EngineTraits]));
    expect(t.label && t.shortLabel && t.badge).toBeTruthy();
    expect(["withRun", "explainAnalyze", "none"]).toContain(t.actualPlan);
    // Only an engine that asks before EXPLAIN ANALYZE has the confirm's text, and it says the run is rolled back.
    expect(t.actualPlanConfirm !== null).toBe(t.actualPlan === "explainAnalyze");
    expect(t.actualPlanRun !== null).toBe(t.actualPlan === "explainAnalyze");
    if (t.actualPlanConfirm) expect(t.actualPlanConfirm).toContain("rolls it back");
    expect(t.locations.length).toBeGreaterThan(0);
    // A server engine has a port and a default user; a database on this computer has neither.
    const server = t.locations.includes("server");
    expect(t.defaultPort === null).toBe(!server);
    expect(t.defaultUser === null).toBe(!server);
    if (server) expect(t.defaultPort).toBeGreaterThan(0);
  });

  it.each(ENGINE_LIST)("%s: language and default schema come from its dialect", (e) => {
    const t = ENGINES[e];
    expect(isDialect(t.dialect)).toBe(true);
    expect(t.language).toBe(DIALECTS[t.dialect].language);
    expect(t.defaultSchema).toBe(DIALECTS[t.dialect].defaultSchema);
  });

  it("keeps today's SQL Server and PostgreSQL facts", () => {
    expect(ENGINES.mssql).toMatchObject({
      label: "Microsoft SQL Server", shortLabel: "SQL Server", listLabel: "SQL Server", badge: "MS", dialect: "tsql", language: "tsql", defaultSchema: "dbo",
      defaultPort: 1433, defaultAuth: "sql", defaultUser: "sa", defaultDatabase: null, statisticsIo: true, statisticsTime: true,
      actualPlan: "withRun", trace: true, debugger: false, synonyms: true, triggerFunctions: false, procedures: true, monitor: true,
      locations: ["server"],
    });
    expect(ENGINES.pg).toMatchObject({
      label: "PostgreSQL", shortLabel: "PostgreSQL", listLabel: "PostgreSQL", badge: "PG", dialect: "pg", language: "pgsql", defaultSchema: "public",
      defaultPort: 5432, defaultAuth: "password", defaultUser: "postgres", defaultDatabase: "postgres", statisticsIo: false,
      statisticsTime: false, actualPlan: "explainAnalyze", trace: false, debugger: true, synonyms: false, triggerFunctions: true,
      procedures: true, monitor: true, locations: ["server"],
    });
  });

  it("SQLite: a database file or memory, no sign-in, no actual plans, procedures, monitor, trace or debugger", () => {
    expect(ENGINES.sqlite).toEqual({
      label: "SQLite", shortLabel: "SQLite", listLabel: "SQLite", badge: "SL", dialect: "sqlite", language: "sqlite", defaultSchema: "main", defaultPort: null,
      defaultAuth: "none", defaultUser: null, defaultDatabase: "main", statisticsIo: false, statisticsTime: false, actualPlan: "none",
      actualPlanConfirm: null, actualPlanRun: null, trace: false, debugger: false, synonyms: false, packages: false, foreignServers: false, dbLinks: false, serverObjects: false, linkedServersLabel: null,
      triggerFunctions: false, procedures: false, monitor: false, serverOutput: false, locations: ["file", "memory"], hidden: false,
      databaseNoun: "database", consistency: false, queryTracing: false, selectTopRows: 100, countRowsRefusal: null, foreignKeysRefusal: null, typeFields: false, databaseOptional: false,
    });
  });

  it("MySQL / MariaDB: a server engine with procedures; no default schema (the database is the schema), actual plans of what reads", () => {
    expect(ENGINES.mySql).toEqual({
      label: "MySQL / MariaDB", shortLabel: "MySQL", listLabel: "MySQL / MariaDB", badge: "MY", dialect: "mySql", language: "mysql", defaultSchema: null, defaultPort: 3306,
      defaultAuth: "password", defaultUser: "root", defaultDatabase: null, statisticsIo: false, statisticsTime: false, actualPlan: "explainAnalyze",
      actualPlanConfirm: ENGINES.mySql.actualPlanConfirm, actualPlanRun: "Run for the actual plan", trace: false, debugger: false, synonyms: false, packages: false, foreignServers: false, dbLinks: false, serverObjects: true, linkedServersLabel: "External servers",
      triggerFunctions: false, procedures: true, monitor: true, serverOutput: false, locations: ["server"], hidden: false,
      databaseNoun: "database", consistency: false, queryTracing: false, selectTopRows: 100, countRowsRefusal: null, foreignKeysRefusal: null, typeFields: false, databaseOptional: false,
    });
  });
});

describe("Oracle (Phase D4, hidden engine)", () => {
  it("is a server engine on the TCPS port with every not-yet-implemented feature off", () => {
    expect(ENGINES.oracle).toEqual({
      label: "Oracle Database", shortLabel: "Oracle", listLabel: "Oracle", badge: "OR", dialect: "oracle", language: "oracle", defaultSchema: null,
      defaultPort: 2484, defaultAuth: "password", defaultUser: "system", defaultDatabase: null, statisticsIo: false,
      statisticsTime: false, actualPlan: "explainAnalyze", actualPlanConfirm: ENGINES.oracle.actualPlanConfirm, actualPlanRun: "Run for the actual plan",
      trace: false, debugger: false, synonyms: false, packages: true, foreignServers: false, dbLinks: true, serverObjects: false, linkedServersLabel: null,
      triggerFunctions: false, procedures: true, monitor: true, serverOutput: true,
      locations: ["server"], hidden: false, databaseNoun: "database", consistency: false, queryTracing: false, selectTopRows: 1000, countRowsRefusal: null, foreignKeysRefusal: null, typeFields: false, databaseOptional: false,
    });
    // D4 S09: actual plans run the statement (GATHER_PLAN_STATISTICS) and are rolled back; DDL is refused, since Oracle commits it.
    expect(ENGINES.oracle.actualPlanConfirm).toContain("DDL is refused");
    // D4 S08: the one engine whose explorer lists packages.
    expect(ENGINE_LIST.filter((e) => ENGINES[e].packages)).toEqual(["oracle"]);
    expect(isLocalEngine("oracle")).toBe(false);
    expect(actualPlanWithRun("oracle")).toBe(false);
  });

  it("quotes with \"\", has no USE statement, and only an upper-case name is a regular identifier", () => {
    expect(DIALECTS.oracle).toMatchObject({ label: "Oracle SQL", defaultSchema: null, identifierFold: "upper", useStatement: false, serverDiagnostics: false, dollarQuotedBodies: false, loginSchema: true });
    expect(DIALECTS.oracle.quote).toBe(DELIMIT.doubleQuote);
    expect(DIALECTS.oracle.regularIdentifier.test("ORDER_LINES$2")).toBe(true);
    expect(DIALECTS.oracle.regularIdentifier.test("T#1")).toBe(true);
    expect(DIALECTS.oracle.regularIdentifier.test("Orders")).toBe(false);
    expect(DIALECTS.oracle.regularIdentifier.test("_X")).toBe(false);
    // No backslash escapes: only quotes are doubled.
    expect(DIALECTS.oracle.stringLiteral("C:\\temp's")).toBe("'C:\\temp''s'");
    expect(languageOf("oracle")).toBe("oracle");
    expect(dialectOf("oracle")).toBe("oracle");
  });

  it("is the only dialect whose default schema is the signed-in user's", () => {
    expect(DIALECT_LIST.filter((d) => DIALECTS[d].loginSchema)).toEqual(["oracle"]);
  });

  it("is the only engine with a server-output (DBMS_OUTPUT) toggle", () => {
    expect(ENGINE_LIST.filter((e) => ENGINES[e].serverOutput)).toEqual(["oracle"]);
  });

  it("folds an unquoted name to upper case and keeps a quoted one exact, as the server spells them", () => {
    expect(foldIdentifier("emp", false, "oracle")).toBe("EMP");
    expect(foldIdentifier("Emp", true, "oracle")).toBe("Emp");
    expect(foldIdentifier("Emp", false, "pg")).toBe("emp");
    expect(foldIdentifier("Emp", true, "pg")).toBe("Emp");
    for (const d of ["tsql", "sqlite", "mySql", "duckDb"] as const) expect(foldIdentifier("Emp", false, d)).toBe("Emp");
  });

  it("PostgreSQL lowers A–Z only: a non-ASCII letter keeps its case (audit low item)", () => {
    // Before: `Äpfel` folded to `äpfel`, a name the catalog does not hold.
    expect(foldIdentifier("Äpfel", false, "pg")).toBe("Äpfel");
    expect(foldIdentifier("ÄPFEL_Kiste", false, "pg")).toBe("Äpfel_kiste");
    expect(foldIdentifier("ÉcoleNum", false, "pg")).toBe("Écolenum");
  });

  it("Oracle's upper case maps letters one to one: ß stays ß (completion C4 review)", () => {
    // Before: JavaScript's `STRASSE`, another name, so the table lost its columns and its hover.
    expect(foldIdentifier("straße", false, "oracle")).toBe("STRAßE");
    expect(foldIdentifier("STRAßE", false, "oracle")).toBe("STRAßE");
    expect(foldIdentifier("äpfel_ﬁx", false, "oracle")).toBe("ÄPFEL_ﬁX");
  });

  // Read from CockroachDB v26.2.13 (the fixture): what `CREATE TABLE t (<name> INT8, "<name>q" INT8)` stored. The sidecar's
  // PgCompletionRules.FoldCockroach has the same table (CockroachDbTests).
  it.each([
    ["ÄPFEL", "äpfel"], ["A\u0308pfel_D", "\u00e4pfel_d"], ["İST", "ist"], ["ISIK_ı", "isik_i"], ["ẞTRASSE", "ßtrasse"], ["STRAßE", "straße"], ["ΟΔΟΣ", "οδοσ"],
    ["\u212Aelvin", "kelvin"], ["\u{10400}x", "\u{10428}x"], ["ÉÀ_Ж", "éà_ж"], ["ǅx", "ǆx"], ["Ω\u2126", "ωω"], ["ﬁX", "ﬁx"], ["Ⅷx", "ⅷx"], ["Orders_1$", "orders_1$"],
  ])("CockroachDB lowers every letter and normalizes to NFC: %s", (name, stored) => {
    expect(foldIdentifier(name, false, "cockroachDb")).toBe(stored);
    expect(foldIdentifier(stored, false, "cockroachDb")).toBe(stored);
  });

  it("CockroachDB normalizes a quoted name to NFC and keeps its case", () => {
    expect(foldIdentifier("A\u0308pfel", true, "cockroachDb")).toBe("\u00c4pfel");
    expect(foldIdentifier("\u212Aelvin", true, "cockroachDb")).toBe("Kelvin");
    expect(foldIdentifier("İst", true, "cockroachDb")).toBe("İst");
    expect(foldIdentifier("A\u0308pfel", true, "pg")).toBe("A\u0308pfel");
  });
});

describe("naming the engines Querithm works with", () => {
  it("lists every engine once, servers first, then databases on this computer", () => {
    expect(SERVER_ENGINES).toEqual(["mssql", "pg", "mySql", "oracle", "cockroachDb", "tiDb", "clickHouse", "cassandra"]);
    expect(LOCAL_ENGINES).toEqual(["sqlite", "duckDb"]);
    // A hidden engine is in none of the lists Querithm names itself by until it is exposed. No engine is
    // behind the sidecar's dev setting now.
    expect([...ENGINES_BY_PLACE].sort()).toEqual(ENGINE_LIST.filter((e) => !ENGINES[e].hidden).sort());
    expect(ENGINE_LIST.filter((e) => ENGINES[e].hidden)).toEqual([]);
    for (const e of ENGINE_LIST) expect(SERVER_ENGINES.includes(e)).toBe(!isLocalEngine(e) && !ENGINES[e].hidden);
  });

  it("joins list labels without a serial comma, with and / or", () => {
    expect(engineNames(ENGINES_BY_PLACE)).toBe("SQL Server, PostgreSQL, MySQL / MariaDB, Oracle, CockroachDB, TiDB, ClickHouse, Cassandra, SQLite and DuckDB");
    expect(engineNames(SERVER_ENGINES, "or")).toBe("SQL Server, PostgreSQL, MySQL / MariaDB, Oracle, CockroachDB, TiDB, ClickHouse or Cassandra");
    expect(engineNames(["sqlite", "duckDb"], "or")).toBe("SQLite or DuckDB");
    expect(engineNames(["pg"])).toBe("PostgreSQL");
    expect(engineNames([])).toBe("");
  });

  it("wholeNames keeps each name on one line: no-break spaces inside names, ordinary ones between them", () => {
    expect(engineNames(["mssql", "mySql", "duckDb"], "or", { wholeNames: true })).toBe("SQL\u00a0Server, MySQL\u00a0/\u00a0MariaDB or DuckDB");
  });

  it("names MariaDB beside MySQL wherever engines are listed", () => {
    expect(ENGINES.mySql.listLabel).toBe("MySQL / MariaDB");
    for (const e of ENGINE_LIST) expect(ENGINES[e].listLabel.length).toBeLessThanOrEqual(ENGINES[e].label.length);
  });
});

describe("dialect table", () => {
  it("has exactly the generated dialects", () => {
    expect([...DIALECT_LIST].sort()).toEqual([...DialectValues].sort());
  });

  it.each(DIALECT_LIST)("%s answers every trait with a value of the right type", (d) => {
    const t = DIALECTS[d];
    expect(Object.keys(t).sort()).toEqual(Object.keys(DIALECT_TRAITS).sort());
    for (const [k, want] of Object.entries(DIALECT_TRAITS)) expect(want.split("|"), `${d}.${k}`).toContain(typeOf(t[k as keyof DialectTraits]));
    expect(t.regularIdentifier).toBeInstanceOf(RegExp);
  });

  it("gives every dialect its own Monaco language id", () => {
    const ids = DIALECT_LIST.map((d) => DIALECTS[d].language);
    expect(new Set(ids).size).toBe(ids.length);
    expect(DIALECTS.tsql.language).toBe("tsql");
    expect(DIALECTS.pg.language).toBe("pgsql");
    expect(DIALECTS.sqlite.language).toBe("sqlite");
    expect(DIALECTS.mySql.language).toBe("mysql");
  });

  it("keeps today's per-dialect facts", () => {
    expect(DIALECTS.tsql).toMatchObject({ label: "T-SQL", defaultSchema: "dbo", identifierFold: null, useStatement: true, serverDiagnostics: true, dollarQuotedBodies: false });
    expect(DIALECTS.pg).toMatchObject({ label: "PostgreSQL", defaultSchema: "public", identifierFold: "lower", useStatement: false, serverDiagnostics: false, dollarQuotedBodies: true });
    expect(DIALECTS.sqlite).toMatchObject({ label: "SQLite", defaultSchema: "main", identifierFold: null, useStatement: false, serverDiagnostics: false, dollarQuotedBodies: false });
    expect(DIALECTS.mySql).toMatchObject({ label: "MySQL", defaultSchema: null, identifierFold: null, useStatement: true, serverDiagnostics: false, dollarQuotedBodies: false });
    expect(DIALECTS.duckDb).toMatchObject({ label: "DuckDB", defaultSchema: "main", identifierFold: null, useStatement: false, serverDiagnostics: false, dollarQuotedBodies: false });
  });
});

describe("ClickHouse (Phase D5)", () => {
  it("is named where Querithm lists the engines it works with since it left the dev setting", () => {
    expect(ENGINE_LIST).toContain("clickHouse");
    expect(ENGINES.clickHouse.hidden).toBe(false);
    expect(ENGINES_BY_PLACE).toContain("clickHouse");
    expect(SERVER_ENGINES).toContain("clickHouse");
    expect(engineNames(ENGINES_BY_PLACE)).toContain("ClickHouse");
  });

  it("names compare exactly, backticks escape with a backslash, a USE is not offered (no session)", () => {
    expect(DIALECTS.clickHouse).toMatchObject({ label: "ClickHouse SQL", defaultSchema: null, identifierFold: "exact", useStatement: false, serverDiagnostics: false });
    expect(foldIdentifier("Orders", false, "clickHouse")).toBe("Orders");
    expect(DIALECTS.clickHouse.stringLiteral("it's a \\ path")).toBe("'it\\'s a \\\\ path'");
    expect(ENGINES.clickHouse).toMatchObject({ defaultPort: 8443, defaultAuth: "password", actualPlan: "none", procedures: false, monitor: true, locations: ["server"] });
  });
});

describe("Cassandra (Phase D8)", () => {
  it("a keyspace is its database, a run has a consistency level, and plans, transactions' tools and routines are off", () => {
    expect(ENGINES.cassandra).toEqual({
      label: "Apache Cassandra", shortLabel: "Cassandra", listLabel: "Cassandra", badge: "CA", dialect: "cql", language: "cql", defaultSchema: null,
      defaultPort: 9042, defaultAuth: "password", defaultUser: "cassandra", defaultDatabase: null, statisticsIo: false, statisticsTime: false, actualPlan: "none",
      actualPlanConfirm: null, actualPlanRun: null, trace: false, debugger: false, synonyms: false, packages: false, foreignServers: false, dbLinks: false,
      serverObjects: false, linkedServersLabel: null, triggerFunctions: false, procedures: false, monitor: false, serverOutput: false, locations: ["server"],
      hidden: false, databaseNoun: "keyspace", consistency: true, queryTracing: true, selectTopRows: 100,
      countRowsRefusal: "Counting reads every partition on the cluster. Run SELECT COUNT(*) yourself if you need it.",
      foreignKeysRefusal: "Cassandra has no foreign keys, so no links are drawn.", typeFields: true, databaseOptional: true,
    });
    // Alone in each of these until another engine has one.
    for (const trait of ["consistency", "queryTracing", "countRowsRefusal", "foreignKeysRefusal", "typeFields", "databaseOptional"] as const) expect(ENGINE_LIST.filter((e) => ENGINES[e][trait])).toEqual(["cassandra"]);
    expect(ENGINE_LIST.filter((e) => ENGINES[e].databaseNoun !== "database")).toEqual(["cassandra"]);
  });

  it("CQL: names fold to lower case, strings double their quote and nothing else, and SQL's shared snippets do not fit", () => {
    expect(DIALECTS.cql).toMatchObject({ label: "CQL", defaultSchema: null, identifierFold: "lower", useStatement: true, serverDiagnostics: false, dollarQuotedBodies: false });
    expect(foldIdentifier("Orders", false, "cql")).toBe("orders");
    expect(foldIdentifier("Orders", true, "cql")).toBe("Orders");
    expect(DIALECTS.cql.stringLiteral("it's a \\ path")).toBe("'it''s a \\ path'");
    for (const [name, plain] of [["order_lines", true], ["o1", true], ["Orders", false], ["_x", false], ["1st", false], ["a$b", false]] as const) expect(DIALECTS.cql.regularIdentifier.test(name), name).toBe(plain);
    expect(DIALECT_LIST.filter((d) => !DIALECTS[d].sharedSnippets)).toEqual(["cql"]);
    expect(DIALECT_LIST.filter((d) => DIALECTS[d].singleTableQueries)).toEqual(["cql"]);
    expect(DIALECT_LIST.filter(databaseIsSchema)).toEqual(["mySql", "clickHouse", "cql"]);
  });
});

describe("identifier quoting table", () => {
  const cases: Record<Dialect, [name: string, quoted: string][]> = pgFamily({
    tsql: [["Orders", "[Orders]"], ["Odd]Name", "[Odd]]Name]"], ["a]]b", "[a]]]]b]"], ["]", "[]]]"], ['say "hi"', '[say "hi"]'], ["", "[]"]],
    pg: [["orders", '"orders"'], ['we"ird', '"we""ird"'], ['a""b', '"a""""b"'], ['"', '""""'], ["x]y", '"x]y"'], ["", '""']],
    sqlite: [["Orders", '"Orders"'], ['we"ird', '"we""ird"'], ["x]y", '"x]y"'], ["a`b", '"a`b"'], ["", '""']],
    mySql: [["Orders", "`Orders`"], ["we`ird", "`we``ird`"], ["``", "``````"], ['say "hi"', '`say "hi"`'], ["x]y", "`x]y`"], ["", "``"]],
    duckDb: [["Orders", '"Orders"'], ['we"ird', '"we""ird"'], ["x]y", '"x]y"'], ["{a}", '"{a}"'], ["", '""']],
    oracle: [["ORDERS", '"ORDERS"'], ['we"ird', '"we""ird"'], ["x]y", '"x]y"'], ["", '""']],
    clickHouse: [["Orders", "`Orders`"], ["we`ird", "`we\\`ird`"], ["a\\b", "`a\\\\b`"], ['say "hi"', '`say "hi"`'], ["", "``"]],
    cql: [["Orders", '"Orders"'], ['we"ird', '"we""ird"'], ["a\\b", '"a\\b"'], ["x]y", '"x]y"'], ["", '""']],
  });
  it.each(DIALECT_LIST)("%s delimits and doubles its closing delimiter", (d) => {
    for (const [name, quoted] of cases[d]) expect(DIALECTS[d].quote(name)).toBe(quoted);
  });

  it("keeps the style of text the user wrote whatever the dialect", () => {
    expect(DELIMIT.bracket("a]b")).toBe("[a]]b]");
    expect(DELIMIT.doubleQuote('a"b')).toBe('"a""b"');
    expect(DELIMIT.backtick("a`b")).toBe("`a``b`");
    expect(DIALECTS.tsql.quote).toBe(DELIMIT.bracket);
    expect(DIALECTS.pg.quote).toBe(DELIMIT.doubleQuote);
    expect(DIALECTS.sqlite.quote).toBe(DELIMIT.doubleQuote);
    expect(DIALECTS.mySql.quote).toBe(DELIMIT.backtick);
    expect(DIALECTS.duckDb.quote).toBe(DELIMIT.doubleQuote);
  });

  it("regular identifiers: T-SQL is case-insensitive and takes #temp names; PostgreSQL only folded lower case", () => {
    expect(DIALECTS.tsql.regularIdentifier.test("OrderLines")).toBe(true);
    expect(DIALECTS.tsql.regularIdentifier.test("#tmp")).toBe(true);
    expect(DIALECTS.tsql.regularIdentifier.test("@v")).toBe(false);
    expect(DIALECTS.tsql.regularIdentifier.test("my col")).toBe(false);
    expect(DIALECTS.pg.regularIdentifier.test("order_lines$1")).toBe(true);
    expect(DIALECTS.pg.regularIdentifier.test("Orders")).toBe(false);
    expect(DIALECTS.pg.regularIdentifier.test("1x")).toBe(false);
    expect(DIALECTS.sqlite.regularIdentifier.test("OrderLines")).toBe(true);
    expect(DIALECTS.sqlite.regularIdentifier.test("a$b")).toBe(false);
    expect(DIALECTS.sqlite.regularIdentifier.test("#t")).toBe(false);
    expect(DIALECTS.mySql.regularIdentifier.test("$total_2")).toBe(true);
    expect(DIALECTS.mySql.regularIdentifier.test("Order Lines")).toBe(false);
  });
});

describe("string literals for copied SQL", () => {
  it("T-SQL: N'' only for text outside ASCII, quotes doubled", () => {
    expect(DIALECTS.tsql.stringLiteral("it's")).toBe("'it''s'");
    expect(DIALECTS.tsql.stringLiteral("Größe")).toBe("N'Größe'");
    expect(DIALECTS.tsql.stringLiteral("C:\\temp")).toBe("'C:\\temp'");
  });
  it("PostgreSQL: E'' with doubled backslashes only when the text holds one", () => {
    expect(DIALECTS.pg.stringLiteral("it's")).toBe("'it''s'");
    expect(DIALECTS.pg.stringLiteral("Größe")).toBe("'Größe'");
    expect(DIALECTS.pg.stringLiteral("C:\\temp's")).toBe("E'C:\\\\temp''s'");
  });
  it("SQLite: plain '…' with quotes doubled; no prefix and backslashes as they are", () => {
    expect(DIALECTS.sqlite.stringLiteral("it's")).toBe("'it''s'");
    expect(DIALECTS.sqlite.stringLiteral("Größe")).toBe("'Größe'");
    expect(DIALECTS.sqlite.stringLiteral("C:\\temp")).toBe("'C:\\temp'");
  });
  it("MySQL: '…' with quotes and backslashes doubled", () => {
    expect(DIALECTS.mySql.stringLiteral("it's")).toBe("'it''s'");
    expect(DIALECTS.mySql.stringLiteral("C:\\temp's")).toBe("'C:\\\\temp''s'");
  });
});

describe("helpers", () => {
  it("isLocalEngine: a database on this computer (session-owned, Phase D0d), never a server engine; no engine is the default's", () => {
    expect(isLocalEngine("sqlite")).toBe(true);
    for (const e of ["mssql", "pg", "mySql"] as Engine[]) expect(isLocalEngine(e)).toBe(false);
    for (const e of ENGINE_LIST) expect(isLocalEngine(e)).toBe(!ENGINES[e].locations.includes("server"));
    expect(isLocalEngine(undefined)).toBe(false);
  });

  it("dialectOf maps every engine to its dialect; no engine is the default engine's", () => {
    expect(dialectOf("mssql")).toBe("tsql");
    expect(dialectOf("pg")).toBe("pg");
    expect(dialectOf("sqlite")).toBe("sqlite");
    expect(dialectOf("mySql")).toBe("mySql");
    for (const e of ENGINE_LIST) expect(dialectOf(e)).toBe(ENGINES[e].dialect);
    expect(DEFAULT_ENGINE).toBe("mssql");
    expect(DEFAULT_DIALECT).toBe("tsql");
    expect(dialectOf(undefined)).toBe(DEFAULT_DIALECT);
    expect(dialectOf(null)).toBe(DEFAULT_DIALECT);
  });

  it("engineTraits reads unknown text as the default engine instead of failing", () => {
    expect(engineTraits(undefined)).toBe(ENGINES[DEFAULT_ENGINE]);
    expect(engineTraits("duckdb" as Engine)).toBe(ENGINES[DEFAULT_ENGINE]);
    expect(engineTraits("constructor" as Engine)).toBe(ENGINES[DEFAULT_ENGINE]);
    expect(engineTraits("pg")).toBe(ENGINES.pg);
  });

  it("knownEngine / knownDialect / isEngine / isDialect accept only the unions' values", () => {
    expect(knownEngine("pg")).toBe("pg");
    expect(knownEngine(undefined)).toBe(DEFAULT_ENGINE);
    expect(knownEngine("constructor")).toBe(DEFAULT_ENGINE);
    expect(knownDialect("pg")).toBe("pg");
    expect(knownDialect(null)).toBe(DEFAULT_DIALECT);
    expect(knownDialect("toString")).toBe(DEFAULT_DIALECT);
    expect(isEngine("tsql")).toBe(false);
    expect(isDialect("mssql")).toBe(false);
    expect(isDialect("pg")).toBe(true);
  });

  it("maps Monaco language ids back to dialects", () => {
    for (const d of DIALECT_LIST) expect(dialectOfLanguage(DIALECTS[d].language)).toBe(d);
    expect(dialectOfLanguage("plaintext")).toBeUndefined();
    expect(dialectForLanguage("pgsql")).toBe("pg");
    expect(dialectForLanguage("plaintext")).toBe(DEFAULT_DIALECT);
  });

  it("languageOf gives the engine's Monaco language", () => {
    expect(languageOf("mssql")).toBe("tsql");
    expect(languageOf("pg")).toBe("pgsql");
    expect(languageOf("sqlite")).toBe("sqlite");
    expect(languageOf("mySql")).toBe("mysql");
    expect(languageOf(undefined)).toBe("tsql");
  });

  it("actualPlanWithRun: SQL Server includes the actual plan with a run; the other engines never do", () => {
    expect(actualPlanWithRun("mssql")).toBe(true);
    expect(actualPlanWithRun("pg")).toBe(false);
    expect(actualPlanWithRun("sqlite")).toBe(false);
    expect(actualPlanWithRun("mySql")).toBe(false);
    for (const e of ENGINE_LIST) expect(actualPlanWithRun(e)).toBe(ENGINES[e].actualPlan === "withRun");
  });

  it("assertNever throws for a value the switch did not handle", () => {
    expect(() => assertNever("duckdb" as never)).toThrow(/duckdb/);
  });
});

// Phase D6: CockroachDB, an engine of its own on PostgreSQL's lexical language (exposed 2026-12-14).
describe("CockroachDB", () => {
  it("is a server engine with CockroachDB's defaults, its own dialect and Monaco language", () => {
    expect(ENGINES.cockroachDb).toMatchObject({
      label: "CockroachDB", shortLabel: "CockroachDB", dialect: "cockroachDb", language: "cockroachdb", defaultSchema: "public", defaultPort: 26257,
      defaultAuth: "password", defaultDatabase: "defaultdb", actualPlan: "explainAnalyze", trace: false, debugger: false, monitor: true,
      triggerFunctions: true, procedures: true, locations: ["server"], hidden: false,
    });
    expect(ENGINES.cockroachDb.actualPlanConfirm).toContain("DDL and TRUNCATE are refused");
    expect(dialectOf("cockroachDb")).toBe("cockroachDb");
    expect(languageOf("cockroachDb")).toBe("cockroachdb");
    expect(dialectForLanguage("cockroachdb")).toBe("cockroachDb");
  });

  it("is in the fixed lists of the engines Querithm works with", () => {
    expect(SERVER_ENGINES).toContain("cockroachDb");
    expect(ENGINES_BY_PLACE).toContain("cockroachDb");
    expect(engineNames(ENGINES_BY_PLACE)).toContain("CockroachDB");
    expect(engineNames(ENGINES_BY_PLACE)).toContain("TiDB");
  });

  it("reads names and strings as PostgreSQL does, without E'' (standard_conforming_strings is always on)", () => {
    const d = DIALECTS.cockroachDb;
    expect(d).toMatchObject({ defaultSchema: "public", identifierFold: "lower", useStatement: false, dollarQuotedBodies: true, loginSchema: false });
    expect(d.quote('Mixed"Name')).toBe('"Mixed""Name"');
    expect(d.stringLiteral("a\b'c")).toBe("'a\b''c'");
    expect(foldIdentifier("Users", false, "cockroachDb")).toBe("users");
  });

  it("pgFamily gives CockroachDB PostgreSQL's entry unless a table lists its own", () => {
    const t = pgFamily({ tsql: 1, pg: 2, sqlite: 3, mySql: 4, duckDb: 5, oracle: 6, clickHouse: 7, cql: 8 });
    expect(t.cockroachDb).toBe(2);
    expect(Object.keys(t).sort()).toEqual([...DialectValues].sort());
  });
});
