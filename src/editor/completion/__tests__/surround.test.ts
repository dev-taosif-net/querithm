// Surround-with snippets (completion Phase 2 slice 6): `$SELECTEDTEXT$` takes the selection, its indentation kept and its
// text literal; an empty tab stop without one.
import { describe, expect, it } from "vitest";
// @ts-expect-error -- Monaco ships no types for its internal snippet parser; the test uses it to check the real grammar.
import { SnippetParser } from "monaco-editor/esm/vs/editor/contrib/snippet/browser/snippetParser.js";
import type { Dialect } from "../../../ipc/contract";
import { escapeSnippetText, surround, takesSelection, withoutSelection } from "../surround";

/** The document after the selection between the two `¦` is surrounded, as Monaco's parser expands the snippet. */
function around(sql: string, body: string, dialect: Dialect = "tsql"): string | undefined {
  const a = sql.indexOf("¦"), b = sql.indexOf("¦", a + 1) - 1;
  const text = sql.replaceAll("¦", "");
  const r = surround(text, a, b, body, dialect);
  return r && text.slice(0, r.start) + new SnippetParser().parse(r.snippet).toString() + text.slice(r.end);
}

const TRY = "BEGIN TRY\n    $SELECTEDTEXT$\nEND TRY\nBEGIN CATCH\n    THROW;\nEND CATCH;";
const CASE = "CASE WHEN ${1:c} THEN $SELECTEDTEXT$ ELSE ${2:NULL} END";
const SUB = "SELECT *\nFROM (\n    $SELECTEDTEXT$\n) ${1:q}";

describe("surround", () => {
  it("keeps the selection's indentation and adds the template's", () => {
    expect(around("  ¦UPDATE t\n  SET a = 1\n\n    WHERE b = 2;\n¦SELECT 1", TRY)).toBe(
      "  BEGIN TRY\n      UPDATE t\n      SET a = 1\n\n        WHERE b = 2;\n  END TRY\n  BEGIN CATCH\n      THROW;\n  END CATCH;\nSELECT 1");
    // Selected from the line's first character: the line's own indentation is the block's.
    expect(around("BEGIN\n¦    SELECT 1;\n    SELECT 2;¦\nEND", TRY)).toBe("BEGIN\n    BEGIN TRY\n        SELECT 1;\n        SELECT 2;\n    END TRY\n    BEGIN CATCH\n        THROW;\n    END CATCH;\nEND");
  });

  it("a line inside a string is not indented: the value would change", () => {
    expect(around("¦INSERT t VALUES ('a\n  b');\nSELECT 1;¦", TRY)).toContain("INSERT t VALUES ('a\n  b');\n    SELECT 1;");
    expect(around("¦SELECT /* a\nb */ 2;¦", TRY)).toContain("SELECT /* a\n    b */ 2;");
    expect(around("¦DO $$\nBEGIN\n  NULL;\nEND $$;¦", "BEGIN;\n    $SELECTEDTEXT$\nCOMMIT;", "pg")).toBe("BEGIN;\n    DO $$\nBEGIN\n  NULL;\nEND $$;\nCOMMIT;");
  });

  it("text that holds snippet characters goes in literally", () => {
    expect(around("SELECT ¦'$1 ${x} \\} $0 $SELECTEDTEXT$'¦", "COALESCE($SELECTEDTEXT$, ${1:0})")).toBe("SELECT COALESCE('$1 ${x} \\} $0 $SELECTEDTEXT$', 0)");
    expect(new SnippetParser().parse(escapeSnippetText("$$ } \\ ${1:a}")).toString()).toBe("$$ } \\ ${1:a}");
  });

  it("a value or a query in parentheses loses its closing `;`, a statement before END or COMMIT gets one", () => {
    expect(around("¦SELECT a FROM t;¦", SUB)).toBe("SELECT *\nFROM (\n    SELECT a FROM t\n) q");
    expect(around("¦SELECT a FROM t; -- all¦", SUB)).toBe("SELECT *\nFROM (\n    SELECT a FROM t -- all\n) q");
    expect(around("¦SELECT a FROM t¦", "BEGIN;\n$SELECTEDTEXT$\nCOMMIT;", "pg")).toBe("BEGIN;\nSELECT a FROM t;\nCOMMIT;");
    expect(around("¦SELECT a FROM t -- all¦", "BEGIN;\n$SELECTEDTEXT$\nCOMMIT;", "pg")).toBe("BEGIN;\nSELECT a FROM t; -- all\nCOMMIT;");
    expect(around("SELECT ¦a¦", "CASE\n    WHEN 1 = 1 THEN\n        $SELECTEDTEXT$\nEND")).toBe("SELECT CASE\n    WHEN 1 = 1 THEN\n        a\nEND");
    expect(around("¦SELECT 1;¦", "/*\n$SELECTEDTEXT$\n*/")).toBe("/*\nSELECT 1;\n*/"); // neither: as it is
  });

  it("a line comment at the end of the selection does not take the template's rest", () => {
    expect(around("SELECT ¦a -- why¦\nFROM t", CASE)).toBe("SELECT CASE WHEN c THEN a -- why\n ELSE NULL END\nFROM t");
    expect(around("SELECT ¦a -- why\n  + b¦\nFROM t", CASE)).toBe("SELECT CASE WHEN c THEN a -- why\n  + b ELSE NULL END\nFROM t");
  });

  it("every marker takes the selection, an escaped one is text, and white space alone is no selection", () => {
    expect(around("¦a¦", "NULLIF($SELECTEDTEXT$, $SELECTEDTEXT$)")).toBe("NULLIF(a, a)");
    expect(takesSelection("SELECT '\\$SELECTEDTEXT$'")).toBe(false);
    expect(takesSelection("SELECT 1")).toBe(false);
    expect(around("a¦ \n ¦b", TRY)).toBeUndefined();
  });

  it.each<[Dialect, string, string]>([
    ["pg", "SELECT ¦\"a;\nb\"¦", "SELECT COALESCE(\"a;\nb\", 0)"], ["mySql", "SELECT ¦`a`¦ # c", "SELECT COALESCE(`a`, 0) # c"], ["oracle", "SELECT ¦q'[a;]'¦ FROM DUAL", "SELECT COALESCE(q'[a;]', 0) FROM DUAL"],
    ["sqlite", "SELECT ¦[a b];¦", "SELECT COALESCE([a b], 0)"], ["duckDb", "SELECT ¦a -- x¦", "SELECT COALESCE(a -- x\n, 0)"], ["clickHouse", "SELECT ¦a;¦", "SELECT COALESCE(a, 0)"], ["cockroachDb", "SELECT ¦a::INT8¦", "SELECT COALESCE(a::INT8, 0)"],
  ])("%s: %s", (d, sql, want) => expect(around(sql, "COALESCE($SELECTEDTEXT$, ${1:0})", d)).toBe(want));
});

describe("withoutSelection", () => {
  it("leaves the place the cursor ends at, so Tab in the block is the editor's own", () => {
    expect(withoutSelection(TRY)).toBe(TRY.replace("$SELECTEDTEXT$", "$0"));
    expect(withoutSelection(CASE)).toBe("CASE WHEN ${1:c} THEN $0 ELSE ${2:NULL} END");
    // A snippet with a last stop of its own keeps it: the place is a stop before it.
    expect(withoutSelection("a ${1:b} $SELECTEDTEXT$ $0")).toBe("a ${1:b} ${2} $0");
    expect(withoutSelection("$SELECTEDTEXT$ ${0:x}")).toBe("${1} ${0:x}");
    expect(withoutSelection("\\$0 $SELECTEDTEXT$")).toBe("\\$0 $0");
  });

  it("every place is the same stop, after the snippet's own", () => {
    expect(withoutSelection("${12:a} $SELECTEDTEXT$ $2 $SELECTEDTEXT$ $0")).toBe("${12:a} ${13} $2 ${13} $0");
    expect(withoutSelection("SELECT \\$5, $1")).toBe("SELECT \\$5, $1");
  });
});
