// @vitest-environment jsdom
import { describe, expect, it } from "vitest";
import { ENGINE_LIST } from "../../engines";
import { createElement } from "react";
import { render } from "@testing-library/react";
import "./domPolyfills";
import { spokenName, TabLine1, TabLine2, tooltipText } from "../TabIdentity";

const prof = (extra: any): any => ({ id: "p", name: "Billing", environment: "prod", auth: "sql", ...extra });

describe("tab tooltip: server address", () => {
  it.each([
    ["mssql", 1444, "Server 10.0.4.12:1444"],
    ["pg", 5432, "Server 10.0.4.12"],
    ["mySql", 3307, "Server 10.0.4.12:3307"],
  ] as const)("%s: the address follows the connection line", (engine, port, line) => {
    const t = tooltipText({ kind: "query", title: "a.sql", profile: prof({ engine, host: "10.0.4.12", port }), database: "Billing" });
    expect(t.split("\n")).toEqual(["a.sql", "PROD Billing › Billing", line]);
  });

  it.each(["sqlite", "duckDb"] as const)("%s: a local database has no server line", (engine) => {
    const t = tooltipText({ kind: "query", title: "a.sql", profile: prof({ engine, location: "file" }), database: "main" });
    expect(t).not.toContain("Server");
  });

  it("says when the connection goes through an SSH bastion, and keeps the transaction line after it", () => {
    const t = tooltipText({ kind: "query", title: "a.sql", profile: prof({ engine: "pg", host: "10.0.4.12", ssh: { host: "jump-01" } }), txOpen: true, spid: 53 });
    expect(t.split("\n")).toEqual(["a.sql", "PROD Billing", "Server 10.0.4.12 via SSH jump-01", "Transaction open · SPID 53"]);
  });

  it("a compare tab shows source → target addresses", () => {
    const t = tooltipText({
      kind: "dataCompare", title: "Data compare", profile: prof({ engine: "pg", host: "10.0.0.1" }), database: "a",
      target: { profile: prof({ engine: "pg", host: "10.0.0.2", port: 5433 }), database: "b" },
    });
    expect(t).toContain("Server 10.0.0.1 → 10.0.0.2:5433");
    const fileTarget = tooltipText({ kind: "schemaCompare", title: "Schema compare", profile: prof({ engine: "mssql", host: "sql1" }), target: { file: "model.qschema.json" } });
    expect(fileTarget).toContain("Server sql1 → (none)");
  });
});

describe("a name with an invisible or right-to-left character (S16)", () => {
  const f = { kind: "query" as const, title: "a\u202elqs.exe", profile: prof({ engine: "pg", host: "h", name: "Bil\u200bling" }), database: "sh\u200bop", filePath: "C:\\x\\a\u202elqs.exe" };
  const compare = { ...f, kind: "dataCompare" as const, title: "Data compare", target: { profile: prof({ engine: "pg", name: "Tar\u2066get" }), database: "o\u200bther" } };
  it("is written out in the tooltip and in the spoken name", () => {
    for (const x of [f, compare]) expect(tooltipText(x) + spokenName(x)).not.toMatch(/[\u200b\u202e\u2066]/);
    expect(tooltipText(f).split("\n").slice(0, 3)).toEqual(["a\\u202elqs.exe", "C:\\x\\a\\u202elqs.exe", "PROD Bil\\u200bling › sh\\u200bop"]);
    expect(spokenName(f)).toContain("a\\u202elqs.exe, Production, Bil\\u200bling, database sh\\u200bop");
    expect(spokenName(compare)).toContain("to database o\\u200bther");
  });
  it("and on the tab itself", () => {
    const draw = (x: typeof f | typeof compare) => render(createElement("div", null, createElement(TabLine1, { f: x }), createElement(TabLine2, { f: x, fullDatabase: true }), createElement(TabLine2, { f: x }))).container.innerHTML;
    for (const x of [f, compare]) expect(draw(x)).not.toMatch(/[\u200b\u202e\u2066]/);
    expect(draw(f)).toContain("sh\\u200bop</span>");
  });
});

describe("a tab's spoken name", () => {
  it.each(ENGINE_LIST)("%s: names the database, or the keyspace, as the engine does", (engine) => {
    const noun = engine === "cassandra" ? "keyspace" : "database";
    expect(spokenName({ kind: "query", title: "a.sql", profile: prof({ engine }), database: "shop" })).toContain(`, ${noun} shop`);
    expect(spokenName({ kind: "dataCompare", title: "Data compare", profile: prof({ engine: "pg" }), database: "a", target: { profile: prof({ engine }), database: "b" } })).toContain(`, to ${noun} b`);
  });
});
