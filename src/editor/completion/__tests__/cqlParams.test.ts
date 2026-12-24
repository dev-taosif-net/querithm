import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { undeclaredParameters } from "../sqlText";

const markers = (cql: string) => undeclaredParameters(cql, "cql");

describe("CQL bind markers", () => {
  it("? by position, then :name once each, in first-use order", () => {
    expect(markers("SELECT * FROM t WHERE a = ? AND b = :b AND c = ? AND d = :a AND e = :b")).toEqual(["?1", "?2", ":b", ":a"]);
    expect(markers("SELECT * FROM t WHERE id IN (?, ?) LIMIT ?")).toEqual(["?1", "?2", "?3"]);
  });

  it("an unquoted name folds to lower case, a quoted one keeps its case", () => {
    expect(markers('SELECT * FROM t WHERE a = :Id AND b = :id AND c = :"Id" AND d = :"id"')).toEqual([":Id", ':"Id"']);
    expect(markers('SELECT :"we""ird" FROM t')).toEqual([':"we""ird"']);
  });

  it("in a map the first ':' after a key is the separator, whatever follows it", () => {
    expect(markers("SELECT {'k':now(), 'l':v} FROM t")).toEqual([]);
    expect(markers("SELECT {'k'::v} FROM t")).toEqual([":v"]);
    expect(markers("SELECT {'k': :v, 'l' : :w} FROM t")).toEqual([":v", ":w"]);
    expect(markers("SELECT {:k : :v} FROM t")).toEqual([":k", ":v"]);
    expect(markers("SELECT {:a, :b} FROM t")).toEqual([":a", ":b"]);
    expect(markers("SELECT {?: ?} FROM t")).toEqual(["?1", "?2"]);
    expect(markers("SELECT {'a': {'b':c, 'd': :e}, 'f':g} FROM t WHERE h = :i")).toEqual([":e", ":i"]);
    expect(markers("SELECT {street:x, city: :c} FROM t")).toEqual([":c"]);
  });

  it("none in a function's body, also when it stands right after AS", () => {
    expect(markers("CREATE FUNCTION f (x int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS$$ return x > 0 ? 1 : 2; $$")).toEqual([]);
  });

  it("a tuple whose first value is a uuid is a value, whatever character it starts with", () => {
    expect(markers("SELECT {(50e84000-e29b-41d4-a716-446655440000, 1): :v} FROM t")).toEqual([":v"]);
    expect(markers("SELECT {(a50e8400-e29b-41d4-a716-446655440000, 1): :v} FROM t")).toEqual([":v"]);
  });

  it("a tuple whose first value is a duration is a value too, and a duration or a uuid after ':' is no marker", () => {
    expect(markers("SELECT {(P1Y2M, 1): :v} FROM t")).toEqual([":v"]);
    expect(markers("SELECT {(1h30m, 1): :v} FROM t")).toEqual([":v"]);
    expect(markers("SELECT {'a':P1Y, 'b':a50e8400-e29b-41d4-a716-446655440000, 'c': :v} FROM t")).toEqual([":v"]);
  });

  it("a cast in front of a map's value or a marker is no value of its own", () => {
    expect(markers("SELECT {(int) :k : (text) :v} FROM t")).toEqual([":k", ":v"]);
    expect(markers("SELECT (frozen<list<text>>) :v FROM t")).toEqual([":v"]);
    expect(markers("SELECT {(1, 2):x} FROM t")).toEqual([]); // a tuple as the key
    expect(markers("SELECT {f(a):x} FROM t")).toEqual([]); // a call as the key
  });

  it("a reserved word, a digit or a type after ':' names none", () => {
    expect(markers("SELECT * FROM t WHERE a = :select AND b = :1")).toEqual([]);
    expect(markers("SELECT * FROM t WHERE a = :key AND b = :type")).toEqual([":key", ":type"]);
  });

  it("strings, quoted names and comments hold none", () => {
    expect(markers("SELECT ':a ?', \"b ?\", $$ :c ? $$ FROM t -- ? :d\n// ? :e\n/* ? :f */")).toEqual([]);
  });

  it("an unfinished text never throws", () => {
    for (const cql of ["SELECT {", "SELECT {'a':", "SELECT }", "SELECT :", "?", "{:", "{'a'::", ")(", "(int)"]) expect(() => markers(cql), cql).not.toThrow();
  });
});

// The same 177 texts the sidecar's tokenizer is tested with (CqlTokenizerTests): what Cassandra 4.1 and 5.0 themselves
// said the markers of a prepared statement are. The run dialog must ask for exactly those.
describe("CQL bind markers are the server's own", () => {
  interface Probe { text: string; prepare?: boolean; answer?: string }
  const probes = JSON.parse(readFileSync(fileURLToPath(new URL("../../../../sidecar/Querithm.Tests/cql-probes.json", import.meta.url)), "utf8")) as Probe[];
  const prepared = probes.filter((p) => p.prepare && p.answer?.startsWith("markers: "));

  it("there are prepared probes to compare with", () => expect(prepared.length).toBeGreaterThan(10));

  it.each(prepared.map((p) => [p.text, p.answer!.slice("markers: ".length)]))("%s", (text, answer) => {
    // "name type, name type"; the server names a '?' after the column it is compared with.
    const names = answer === "none" ? [] : answer.split(", ").map((m) => m.slice(0, m.indexOf(" ")));
    const found = markers(text);
    const named = found.filter((m) => m[0] === ":").map((m) => (m[1] === '"' ? m.slice(2, -1).replaceAll('""', '"') : m.slice(1).toLowerCase()));
    for (const n of named) expect(names).toContain(n);
    expect(found.length - named.length).toBe(names.filter((n) => !named.includes(n)).length);
  });
});
