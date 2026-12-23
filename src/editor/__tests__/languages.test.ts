// The lexical token kinds of docs/app-themes §5.2, per dialect, through Monaco's own Monarch compiler and tokenizer.
// T1 (highlightGolden.test.ts) proves they look as before under the six syntax themes; these tests pin the kinds.
import { describe, expect, it } from "vitest";
import type * as Monaco from "monaco-editor/esm/vs/editor/editor.api";
import { OnEnterSupport } from "monaco-editor/esm/vs/editor/common/languages/supports/onEnter.js";
import { StandardAutoClosingPairConditional } from "monaco-editor/esm/vs/editor/common/languages/languageConfiguration.js";
import type { Dialect } from "../../ipc/contract";
import { DIALECT_LIST, DIALECTS, grammarDialect } from "../../engines";
import { LANGUAGES, LEXICAL_KINDS } from "../languages";
import { monarch, tokenLines } from "./monarch";

/** One line's tokens as "text→type" without the dialect postfix, whitespace dropped. */
function highlight(d: Dialect, text: string): string[] {
  const lang = LANGUAGES[d].tokens();
  const postfix = lang.tokenPostfix!;
  return tokenLines(monarch(DIALECTS[d].language, lang).tokenizer, text)
    .flat()
    .filter(([t, type]) => t.trim() !== "" && !type.startsWith("white"))
    .map(([t, type]) => `${t}→${type.endsWith(postfix) ? type.slice(0, -postfix.length) : type}`);
}
/** Dialects whose block comments nest (smartComment.ts supportsNestedBlockComments, plus ClickHouse's lexer). */
const NESTS_COMMENTS = new Set<Dialect>(["tsql", "pg", "duckDb", "clickHouse"]);
type WordLists = Record<"keywords" | "typeKeywords" | "builtinFunctions" | "constantKeywords" | "wordOperators" | "constantIdents", string[]>;
const lists = (d: Dialect) => LANGUAGES[d].tokens() as Monaco.languages.IMonarchLanguage & WordLists;

describe("lexical kinds: the word lists (T9)", () => {
  it.each(DIALECT_LIST)("%s: word operators and constant keywords are keywords; constant idents are not", (d) => {
    const l = lists(d);
    const keywords = new Set(l.keywords);
    expect(l.wordOperators.filter((w) => !keywords.has(w)), "wordOperators ⊆ keywords").toEqual([]);
    expect(l.constantKeywords.filter((w) => !keywords.has(w)), "constantKeywords ⊆ keywords").toEqual([]);
    expect(l.constantIdents.filter((w) => keywords.has(w)), "constantIdents ∩ keywords = ∅").toEqual([]);
    // Nor a type or a function: the word was a plain identifier before, which is what its legacy role says.
    expect(l.constantIdents.filter((w) => l.typeKeywords.includes(w) || l.builtinFunctions.includes(w))).toEqual([]);
    // CQL joins its conditions with AND only: no OR, no BETWEEN.
    expect(l.wordOperators).toEqual(expect.arrayContaining(d === "cql" ? ["and", "not", "in", "like", "is", "contains"] : ["and", "or", "not", "in", "like", "between", "is"]));
    if (d === "cql") expect(l.keywords).not.toContain("between");
  });

  it("follow the §5.2 table", () => {
    expect(LEXICAL_KINDS.tsql).toEqual({ constantKeywords: ["NULL"], constantIdents: [], wordOperators: ["AND", "OR", "NOT", "IN", "LIKE", "BETWEEN", "IS"] });
    expect(LEXICAL_KINDS.pg.constantKeywords).toEqual(["TRUE", "FALSE", "NULL"]);
    expect(LEXICAL_KINDS.pg.wordOperators.slice(7)).toEqual(["ILIKE", "SIMILAR", "ISNULL", "NOTNULL"]);
    expect(LEXICAL_KINDS.sqlite).toMatchObject({ constantKeywords: ["NULL"], constantIdents: ["TRUE", "FALSE"] });
    expect(LEXICAL_KINDS.sqlite.wordOperators.slice(7)).toEqual(["GLOB", "REGEXP", "MATCH", "ISNULL", "NOTNULL"]);
    expect(LEXICAL_KINDS.mySql.constantKeywords).toEqual(["TRUE", "FALSE", "NULL"]);
    expect(LEXICAL_KINDS.mySql.wordOperators.slice(7)).toEqual(["XOR", "DIV", "MOD", "REGEXP", "RLIKE"]);
    expect(LEXICAL_KINDS.duckDb.constantKeywords).toEqual(["TRUE", "FALSE", "NULL"]);
    expect(LEXICAL_KINDS.duckDb.wordOperators.slice(7)).toEqual(["ILIKE", "GLOB", "SIMILAR"]);
    expect(LEXICAL_KINDS.oracle).toEqual({ constantKeywords: ["NULL"], constantIdents: ["TRUE", "FALSE"], wordOperators: LEXICAL_KINDS.tsql.wordOperators });
  });
});

describe("lexical kinds: what the tokenizer emits", () => {
  it.each(DIALECT_LIST)("%s: every constant and word operator, in any case, gets its kind", (d) => {
    const k = LEXICAL_KINDS[d];
    const words = [...k.constantKeywords, ...k.constantIdents, ...k.wordOperators];
    const line = highlight(d, `SELECT ${words.join(" ")} ${words.map((w) => w.toLowerCase()).join(" ")}`);
    for (const w of [...k.constantKeywords, ...k.constantKeywords.map((x) => x.toLowerCase())]) expect(line).toContain(`${w}→keyword.constant`);
    for (const w of [...k.constantIdents, ...k.constantIdents.map((x) => x.toLowerCase())]) expect(line).toContain(`${w}→identifier.constant`);
    for (const w of [...k.wordOperators, ...k.wordOperators.map((x) => x.toLowerCase())]) expect(line).toContain(`${w}→keyword.operator`);
    // Other words keep their kinds.
    expect(highlight(d, "SELECT x FROM t")).toEqual(["SELECT→keyword", "x→identifier", "FROM→keyword", "t→identifier"]);
  });

  it("T-SQL: TRUE and FALSE stay names; NOT NULL in DDL reads as operator + constant", () => {
    expect(highlight("tsql", "SELECT TRUE, FALSE")).toEqual(["SELECT→keyword", "TRUE→identifier", ",→delimiter", "FALSE→identifier"]);
    expect(highlight("tsql", "id INT NOT NULL")).toEqual(["id→identifier", "INT→type", "NOT→keyword.operator", "NULL→keyword.constant"]);
  });

  it("T-SQL and MySQL: @x is a variable and @@x one system-variable token (Monarch reads @@ in a rule as one @)", () => {
    expect(highlight("tsql", "SELECT @n, @@ROWCOUNT, @#t, @$c, @since")).toEqual([
      "SELECT→keyword", "@n→variable", ",→delimiter", "@@ROWCOUNT→predefined.global", ",→delimiter", "@#t→variable", ",→delimiter",
      "@$c→variable", ",→delimiter", "@since→variable",
    ]);
    expect(highlight("mySql", "SELECT @n, @@version, @@global.max_connections, @a.b")).toEqual([
      "SELECT→keyword", "@n→variable", ",→delimiter", "@@version→predefined.global", ",→delimiter", "@@global.max_connections→predefined.global",
      ",→delimiter", "@a.b→variable",
    ]);
    // A lone @@ is no name: plain text, as before.
    expect(highlight("tsql", "SELECT @@ + 1")).toEqual(["SELECT→keyword", "@@→", "+→operator", "1→number"]);
  });

  it("PostgreSQL: $1 and :name are binds; :: is a cast before its type; dollar bodies use the same word kinds", () => {
    expect(highlight("pg", "SELECT $1, :name")).toEqual(["SELECT→keyword", "$1→variable.bind", ",→delimiter", ":name→variable.bind"]);
    // Monaco merges the adjacent `type` groups (spaces and name) into one token.
    expect(highlight("pg", "a::int, b ::  \"T\"[], c::int4[]")).toEqual([
      "a→identifier", "::→type.cast", "int→type", ",→delimiter", "b→identifier", "::→type.cast", "  \"T\"[]→type", ",→delimiter",
      "c→identifier", "::→type.cast", "int4[]→type",
    ]);
    const body = highlight("pg", "DO $$ BEGIN IF x IS NULL AND TRUE THEN NULL; END IF; END $$");
    for (const k of ["IS→keyword.operator", "NULL→keyword.constant", "AND→keyword.operator", "TRUE→keyword.constant", "BEGIN→keyword"]) expect(body).toContain(k);
    // PL/pgSQL `FOR r IN` takes the operator kind (accepted, §5.2).
    expect(highlight("pg", "FOR r IN SELECT 1")).toContain("IN→keyword.operator");
  });

  it("SQLite: ? ?N :x @x $x are binds; TRUE and FALSE are constants that are not keywords", () => {
    expect(highlight("sqlite", "SELECT ?, ?12, :x, @x, $x, TRUE, NULL")).toEqual([
      "SELECT→keyword", "?→variable.bind", ",→delimiter", "?12→variable.bind", ",→delimiter", ":x→variable.bind", ",→delimiter",
      "@x→variable.bind", ",→delimiter", "$x→variable.bind", ",→delimiter", "TRUE→identifier.constant", ",→delimiter", "NULL→keyword.constant",
    ]);
  });

  it("MySQL: ? is a bind delimiter (it had no token: editor fg); @x stays as it was", () => {
    expect(highlight("mySql", "SELECT a FROM t WHERE id = ? LIMIT ?, ?")).toEqual([
      "SELECT→keyword", "a→identifier", "FROM→keyword", "t→identifier", "WHERE→keyword", "id→identifier", "=→operator", "?→delimiter.bind",
      "LIMIT→keyword", "?→delimiter.bind", ",→delimiter", "?→delimiter.bind",
    ]);
    expect(highlight("mySql", "SELECT 7 DIV 2 XOR TRUE")).toEqual(["SELECT→keyword", "7→number", "DIV→keyword.operator", "2→number", "XOR→keyword.operator", "TRUE→keyword.constant"]);
  });

  it("DuckDB: $1 $name ? are binds; :: is a cast; $$ stays a string", () => {
    expect(highlight("duckDb", "SELECT $1, $name, ?, a::INTEGER, $$ TRUE AND x $$")).toEqual([
      "SELECT→keyword", "$1→variable.bind", ",→delimiter", "$name→variable.bind", ",→delimiter", "?→variable.bind", ",→delimiter",
      "a→identifier", "::→type.cast", "INTEGER→type", ",→delimiter", "$$→string.dollar", " TRUE AND x →string", "$$→string.dollar",
    ]);
  });

  it("Oracle: :name :1 :\"x\" are binds; := stays an operator", () => {
    expect(highlight("oracle", "x := :name + :1 + :\"x\"")).toEqual([
      "x→identifier", ":=→operator", ":name→variable.bind", "+→operator", ":1→variable.bind", "+→operator", ":\"x\"→variable.bind",
    ]);
  });

  it("CQL: both line comments, $$ strings, uuids, durations and blobs as one constant, and markers beside a map's separators", () => {
    expect(highlight("cql", "SELECT a FROM t // note")).toEqual(["SELECT→keyword", "a→identifier", "FROM→keyword", "t→identifier", "// note→comment"]);
    expect(highlight("cql", "id = 5f2e8400-e29b-41d4-a716-446655440000 AND d = 1h30m AND b = 0xCAFE AND n = -1.5e3")).toEqual([
      "id→identifier", "=→operator", "5f2e8400-e29b-41d4-a716-446655440000→number", "AND→keyword.operator", "d→identifier", "=→operator", "1h30m→number",
      "AND→keyword.operator", "b→identifier", "=→operator", "0xCAFE→number.hex", "AND→keyword.operator", "n→identifier", "=→operator", "-→operator", "1.5e3→number",
    ]);
    expect(highlight("cql", "$$ it's $1 $$ ?")).toEqual(["$$→string.quote", " it's $1 →string", "$$→string.quote", "?→variable.bind"]);
    // Only what the text around a ':' says tells a marker from a map's separator.
    const binds = (text: string) => highlight("cql", text).filter((t) => t.endsWith("→variable.bind")).map((t) => t.slice(0, t.indexOf("→")));
    expect(binds("a = :a AND b = :\"B\"")).toEqual([":a", ':"B"']);
    expect(binds("{'k':now(), 'l'::v, :m: :n, x:y}")).toEqual([":v", ":m", ":n"]);
    expect(binds("{'k': {'j':x, 'i': :w}, 'z':x} + {:s, :t} = :u")).toEqual([":w", ":s", ":t", ":u"]);
  });

  it.each(DIALECT_LIST)("%s: language configuration includes block-comment auto-close and Enter continuation rules", (d) => {
    const cfg = LANGUAGES[d].configuration;
    expect(cfg.autoClosingPairs?.filter((p) => p.open === "/*")).toEqual([
      { open: "/*", close: " */", notIn: NESTS_COMMENTS.has(grammarDialect(d)) ? ["string"] : ["string", "comment"] },
    ]);
    expect(cfg.onEnterRules?.length).toBeGreaterThanOrEqual(4);
  });

  // The tokenizers above: T-SQL, PostgreSQL, DuckDB and ClickHouse comments push a level on /*; MySQL, SQLite, Oracle do not.
  it.each(DIALECT_LIST)("%s: /* closes itself in code, and in a comment only where comments nest (Monaco's own pair check)", (d) => {
    const open = (cfg: Monaco.languages.IAutoClosingPairConditional) => new StandardAutoClosingPairConditional(cfg);
    const pair = open(LANGUAGES[d].configuration.autoClosingPairs!.find((p) => p.open === "/*") as Monaco.languages.IAutoClosingPairConditional);
    // Monaco's StandardTokenType: 0 = other (code), 1 = comment, 2 = string.
    expect(pair.isOK(0)).toBe(true);
    expect(pair.isOK(2)).toBe(false);
    // In MySQL `/* a /* */ b */` ends at the first */: an added */ would make `b */` code.
    expect(pair.isOK(1)).toBe(NESTS_COMMENTS.has(grammarDialect(d)));
    // Monaco asks the token of the `/` before the `*`: in code it must not be a comment, or /* would never close itself.
    expect(highlight(d, "SELECT a /").slice(-1)[0]).toBe("/→operator");
    // The tokenizer agrees: `c` is still comment only where a /* inside a comment opens a level.
    expect(highlight(d, "/* a /* b */ c */").includes("c→identifier")).toBe(!NESTS_COMMENTS.has(grammarDialect(d)));
  });

  // A run of operator characters ends where a comment starts, as in the servers' lexers (regression: T-SQL, PostgreSQL and
  // DuckDB read `=/*` and `=--` as one operator, so the comment after it was painted as code).
  it.each(DIALECT_LIST)("%s: a comment right after an operator is a comment", (d) => {
    expect(highlight(d, "WHERE x=/* note */1")).toEqual([
      "WHERE→keyword", "x→identifier", "=→operator", "/*→comment.quote", " note →comment", "*/→comment.quote", "1→number",
    ]);
    expect(highlight(d, "WHERE x<>-- note").slice(-2)).toEqual(["<>→operator", "-- note→comment"]);
    // Other runs stay operators (Monaco merges adjacent tokens of one type, so `/-` reads as one in every dialect).
    expect(highlight(d, "SELECT 4/-2, 3 - -1").filter((t) => t.endsWith("→operator"))).toEqual(["/-→operator", "-→operator", "-→operator"]);
  });

  describe.each(DIALECT_LIST)("%s: Enter through Monaco's own rule matcher", (d) => {
    const support = new OnEnterSupport({ brackets: LANGUAGES[d].configuration.brackets, onEnterRules: LANGUAGES[d].configuration.onEnterRules });
    // 4 = EditorAutoIndentStrategy.Full, the editor's default.
    const enter = (previousLine: string, before: string, after = "") => support.onEnter(4, previousLine, before, after);

    it("continues a block comment", () => {
      expect(enter("", "/*", " */")).toEqual({ indentAction: 2, appendText: " * " });
      expect(enter("", "/** note")).toEqual({ indentAction: 0, appendText: " * " });
      expect(enter("/*", " * first")).toEqual({ indentAction: 0, appendText: "* " });
      expect(enter(" * first", " * second")).toEqual({ indentAction: 0, appendText: "* " });
      expect(enter("  /*", "   *")).toEqual({ indentAction: 0, appendText: "* " });
      expect(enter(" * last", " */")).toEqual({ indentAction: 0, removeText: 1 });
    });

    it("does not put * on the next line after SELECT's * on a line of its own (regression)", () => {
      const select = "SELECT sgh.intBankBranchId, sgh.strBankBranchName,";
      expect(enter(select, " * FROM saas.pyrSalaryGenerateHeader sgh WHERE sgh.isActive = 1")).toBeNull();
      expect(enter(select, " *")).toBeNull();
      // A closed comment above is no comment to continue.
      expect(enter("/* note */ SELECT a,", " * FROM t")).toBeNull();
      expect(enter(" * text */", " * FROM t")).toBeNull();
    });
  });
});
