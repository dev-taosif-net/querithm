import { describe, expect, it, vi } from "vitest";

vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined) }));

import { defaultSettings, type Settings } from "../../store/settings";
import { platformOf } from "../../app/platform";
import { titleBarDescription } from "../../app/windowChrome";
import { ENGINE_LIST, ENGINES } from "../../engines";
import { defaultsOf, defOf, isModified, notRows, pages, searchElsewhere, searchPages, searchSettings, settingDefs } from "../registry";

const s = (over: Partial<Settings> = {}): Settings => ({ ...defaultSettings, ...over });

describe("settings registry", () => {
  it("every stored setting is a row or deliberately not one, exactly once", () => {
    const shown = settingDefs.flatMap((d) => d.keys);
    expect(new Set(shown).size).toBe(shown.length);
    expect([...shown, ...notRows].sort()).toEqual(Object.keys(defaultSettings).sort());
  });

  // Two-row top bar plan S1 (owner 2026-12-21): the row limit is set only from the toolbar's row-limit button.
  it("the row limit is no Settings row; a search for it finds where it lives instead of nothing", () => {
    expect(settingDefs.some((d) => d.keys.includes("maxRows"))).toBe(false);
    expect(notRows).toContain("maxRows");
    for (const q of ["row limit", "max rows", "unlimited", "Rows fetched", "no limit"]) {
      expect(searchSettings(q).some((d) => d.keys.includes("maxRows")), q).toBe(false);
      expect(searchElsewhere(q).map((d) => d.id), q).toEqual(["rowLimit"]);
    }
    expect(searchElsewhere("font")).toEqual([]);
    expect(searchElsewhere("  ")).toEqual([]);
  });

  // Two-row top bar plan S2: the selection bar's switch, on by default, found by the words people use for it.
  it("Show selection actions is an Editor switch, on by default", () => {
    const d = defOf("selectionActions");
    expect(d.page).toBe("editor");
    expect(d.label).toBe("Show selection actions");
    expect(d.control.kind).toBe("switch");
    expect(defaultSettings.selectionActions).toBe(true);
    for (const q of ["selection bar", "run selection", "don't show again"]) expect(searchSettings(q).map((x) => x.id), q).toContain("selectionActions");
  });

  // Two-row top bar plan S3/S4 (§3.2): Querithm (two rows) / System, two rows by default on Windows and macOS (System on
  // Linux, which keeps its frame by default but may choose either), applied at the next start.
  it("Title bar offers Querithm (two rows) and System, two rows by default except on Linux, and says why it does nothing in the browser", () => {
    const d = defOf("titleBar");
    expect(d.page).toBe("appearance");
    expect(d.control).toEqual({ kind: "segmented", options: [{ value: "app", label: "Querithm (two rows)" }, { value: "system", label: "System" }] });
    expect(defaultSettings.titleBar).toBe(platformOf() === "linux" ? "system" : "app");
    expect(d.description).toMatch(/next start/);
    expect(d.description).toMatch(/window buttons/);
    // The platform's own description (the Linux note there: windowChrome.test.ts titleBarDescription).
    expect(d.description).toBe(titleBarDescription());
    // The tests run outside the desktop app, as the browser dev mode does.
    expect(d.disabledWhy?.(s())).toMatch(/desktop app/);
    // Unavailable here, so no "Restart" note whatever the value.
    expect(d.note?.({ ...s(), titleBar: "system" })).toBeNull();
    for (const q of ["title bar", "two rows", "window frame", "maximize", "snap"]) expect(searchSettings(q).map((x) => x.id), q).toContain("titleBar");
  });

  it("rows have unique ids, known pages and their defaults inside their own range and choices", () => {
    expect(new Set(settingDefs.map((d) => d.id)).size).toBe(settingDefs.length);
    for (const d of settingDefs) {
      expect(pages.map((p) => p.id)).toContain(d.page);
      expect(d.description.length).toBeGreaterThan(10);
      const v = defaultSettings[d.keys[0]];
      if (d.control.kind === "number") expect(v).toBeGreaterThanOrEqual(d.control.min), expect(v).toBeLessThanOrEqual(d.control.max);
      if (d.control.kind === "segmented") expect(d.control.options.map((o) => o.value)).toContain(v);
      if (d.control.kind === "switch") expect(typeof v).toBe("boolean");
    }
  });

  it("settings that act on a single engine say so and what the other engines do instead", () => {
    const only = settingDefs.filter((d) => d.engine).map((d) => d.id).sort();
    expect(only).toEqual(["leadingCommas", "mysqlLineCommentStyle", "newlineBeforeJoin", "statisticsIo", "statisticsTime"]);
    expect(defOf("leadingCommas").engine!.other).toMatch(/^On the other engines, Format document keeps commas/);
    expect(defOf("mysqlLineCommentStyle").engine).toEqual({ only: "mySql", other: "The other engines always use -- for line comments." });
    expect(defOf("newlineBeforeJoin").engine!.other).toMatch(/^On the other engines, Format document decides JOIN/);
    // Every engine with Explain analyze… is named, by the menu item it really has (not "Actual plan").
    // A hidden engine would not be named in these fixed texts until it is exposed (none is since 2026-12-25).
    const analyze = ENGINE_LIST.filter((e) => !ENGINES[e].hidden && ENGINES[e].actualPlan === "explainAnalyze");
    expect(analyze).toEqual(expect.arrayContaining(["pg", "duckDb", "oracle", "cockroachDb", "tiDb"]));
    for (const e of analyze) expect(defOf("statisticsTime").engine!.other).toContain(ENGINES[e].listLabel);
    expect(defOf("statisticsTime").engine!.other).toBe("PostgreSQL, MySQL / MariaDB, Oracle, CockroachDB, TiDB and DuckDB: use Plan ▸ Explain analyze… for server timings.");
    expect(defOf("statisticsIo").engine!.other).toBe("PostgreSQL and Oracle: use Plan ▸ Explain analyze… for reads.");
  });

  it("dependent rows say why they are off", () => {
    expect(defOf("minimap").disabledWhy!(s({ reducedDecorations: true }))).toMatch(/Reduce visual effects/);
    expect(defOf("minimap").disabledWhy!(s())).toBeNull();
    expect(defOf("keywordCaseOnType").disabledWhy!(s({ keywordCase: "preserve" }))).toMatch(/Preserve/);
    expect(defOf("explorerHoverOpen").disabledWhy!(s())).toMatch(/auto hides/);
    expect(defOf("explorerHoverOpen").disabledWhy!(s({ explorerAutoHide: true }))).toBeNull();
  });

  it("risky values carry a warning; safe ones don't", () => {
    expect(defOf("autosave").warning!(s({ autosave: false }))).toMatch(/lost/);
    expect(defOf("autoUpdateCheck").warning!(s({ autoUpdateCheck: false }))).toMatch(/fixes/);
    expect(defOf("autoUpdateCheck").warning!(s())).toBeNull();
    expect(defOf("prodConfirmations").warning!(s({ prodConfirmations: "off" }))).toMatch(/No confirmations/);
    expect(defOf("prodConfirmations").warning!(s({ prodConfirmations: "risky" }))).toBeNull();
    expect(defOf("prodConfirmations").warning!(s({ prodConfirmations: "strict" }))).toBeNull();
    expect(defOf("prodConfirmations").checklist!(s({ prodConfirmations: "strict" }))?.every((c) => c.checked)).toBe(true);
    expect(defOf("prodConfirmations").checklist!(s({ prodConfirmations: "risky" }))?.some((c) => !c.checked)).toBe(true);
    expect(defOf("prodConfirmations").checklist!(s({ prodConfirmations: "off" }))).toBeNull();
  });

  it("SQL Server's Preserve keyword case is described honestly", () => {
    expect(defOf("keywordCase").note!(s({ keywordCase: "preserve" }))).toMatch(/Pascal case/);
    expect(defOf("keywordCase").note!(s({ keywordCase: "preserve" }))).toMatch(/The other engines keep them as typed/);
    expect(defOf("keywordCase").note!(s())).toBeNull();
  });

  it("modified compares with the defaults; the Explorer mode compares as a mode", () => {
    expect(isModified(defOf("wordWrap"), s({ wordWrap: true }))).toBe(true);
    expect(isModified(defOf("wordWrap"), s())).toBe(false);
    expect(isModified(defOf("explorerMode"), s({ explorerVisible: false }))).toBe(true);
    // A closed window keeps its auto-hide flag (Visual Studio); closed reads as one mode either way.
    expect(isModified(defOf("explorerMode"), s({ explorerVisible: false, explorerAutoHide: true }))).toBe(true);
    expect(isModified(defOf("explorerMode"), s({ explorerAutoHide: true }))).toBe(true);
    expect(defaultsOf(defOf("explorerMode"))).toEqual({ explorerVisible: true, explorerAutoHide: false });
  });

  it("search matches every word in labels, descriptions and keywords", () => {
    // Larger text: the whole interface's scale (L26), the Readability preset and every font row.
    expect(searchSettings("font").map((d) => d.id)).toEqual([
      "uiScale", "readability", "editorFontFamily", "editorFontSize", "editorLineHeight", "editorFontWeight", "gridFontFamily", "gridFontSize", "gridRowDensity", "gridFontWeight",
    ]);
    expect(searchSettings("zoom").map((d) => d.id)).toEqual(expect.arrayContaining(["uiScale", "editorFontSize"]));
    expect(searchSettings("statistics").map((d) => d.id)).toEqual(["statisticsTime", "statisticsIo"]);
    expect(searchSettings("sql server").map((d) => d.id)).toEqual(expect.arrayContaining(["leadingCommas", "statisticsIo"]));
    expect(searchSettings("dark THEME").map((d) => d.id)).toEqual(["theme", "syntaxColors"]);
    expect(searchSettings("color blind").map((d) => d.id)).toEqual(["syntaxColors"]);
    expect(searchSettings("highlighting").map((d) => d.id)).toEqual(["syntaxColors"]);
    expect(searchSettings("vellum").map((d) => d.id)).toEqual(["theme"]);
    expect(searchSettings("italic").map((d) => d.id)).toEqual(["italicComments"]);
    expect(searchSettings("zzz")).toEqual([]);
    expect(searchSettings("  ")).toEqual([]);
  });

  it("search finds pages by title and keywords", () => {
    expect(searchPages("version").map((p) => p.id)).toEqual(["about"]);
    expect(searchPages("Keyboard").map((p) => p.id)).toEqual(["keyboard"]);
    expect(searchPages("")).toEqual([]);
  });
});
