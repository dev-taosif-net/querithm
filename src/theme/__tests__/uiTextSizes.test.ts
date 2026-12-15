// UI text is drawn at whole pixels (ARCHITECTURE §12 "UI text"): a fractional size such as 11.5px lands between pixels
// at 100 % display scale. Reads the source, so a new fractional size fails here with its file and line.
import { readdirSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { describe, expect, it } from "vitest";

const root = process.cwd();
/** Files written for other people keep their own portable styles (ARCHITECTURE §12 "Fonts"). */
const EXPORTS = new Set(["src/notebook/exportNotebook.ts", "src/erd/erdExport.ts"]);
const FRACTIONAL = /text-\[\d*\.\d+px\]|font-size:\s*\d*\.\d+px|font:[^;]*?\b\d*\.\d+px|fontSize[:=]\s*[{"']*\d*\.\d+/;

function sources(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((e) => {
    if (e.isDirectory()) return e.name === "__tests__" ? [] : sources(join(dir, e.name));
    return /\.(tsx?|css)$/.test(e.name) ? [join(dir, e.name)] : [];
  });
}

describe("UI text sizes", () => {
  it("the check sees every way a size is written", () => {
    for (const s of ["text-[11.5px]", "font-size: 10.5px;", "font: 600 11.5px var(--font-sans)", "fontSize: 10.5", 'fontSize="9.5"']) expect(s).toMatch(FRACTIONAL);
    for (const s of ["text-[11px]", "font-size: 12px; line-height: 1.5", "fontSize: 11", "gap-[2.5px]"]) expect(s).not.toMatch(FRACTIONAL);
  });

  it("are whole pixels everywhere in the app", () => {
    const files = [...sources(join(root, "src")), join(root, "public", "boot-splash.css")];
    expect(files.length).toBeGreaterThan(100);
    const found = files.flatMap((f) => {
      const name = relative(root, f).replace(/\\/g, "/");
      if (EXPORTS.has(name)) return [];
      return readFileSync(f, "utf8").split("\n").flatMap((line, i) => (FRACTIONAL.test(line) ? [`${name}:${i + 1}: ${line.match(FRACTIONAL)![0]}`] : []));
    });
    expect(found).toEqual([]);
  });
});
