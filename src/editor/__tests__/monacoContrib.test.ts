import { describe, expect, it } from "vitest";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";

// Memory audit 2026-11-27 (H5): monacoContrib.ts imports Monaco's contributions one by one instead of edcore.main. This
// keeps the list honest when monaco-editor is upgraded: every contribution edcore.main loads is either imported or
// left out on purpose (with its reason in monacoContrib.ts).
const LEFT_OUT = [
  "contrib/colorPicker/browser/colorContributions.js",
  "contrib/colorPicker/browser/standaloneColorPickerActions.js",
  "contrib/codelens/browser/codelensController.js",
  "contrib/documentSymbols/browser/documentSymbols.js",
  "contrib/gotoSymbol/browser/goToCommands.js",
  "contrib/gotoSymbol/browser/link/goToDefinitionAtPosition.js",
  "contrib/inlayHints/browser/inlayHintsContribution.js",
  "contrib/inPlaceReplace/browser/inPlaceReplace.js",
  "contrib/linkedEditing/browser/linkedEditing.js",
  "contrib/inlineEdit/browser/inlineEdit.contribution.js",
  "contrib/inlineEdits/browser/inlineEdits.contribution.js",
  "contrib/rename/browser/rename.js",
  "standalone/browser/iPadShowKeyboard/iPadShowKeyboard.js",
  "standalone/browser/inspectTokens/inspectTokens.js",
  "standalone/browser/quickAccess/standaloneGotoSymbolQuickAccess.js",
  "standalone/browser/referenceSearch/standaloneReferenceSearch.js",
];

const require = createRequire(import.meta.url);
const editorDir = join(dirname(require.resolve("monaco-editor/package.json")), "esm/vs/editor");

/** Side-effect imports of a Monaco module, as paths relative to esm/vs/editor. */
function imports(file: string, from: string): string[] {
  return [...readFileSync(file, "utf8").matchAll(/^import '([^']+)';/gm)].map((m) => join(from, m[1]).replace(/\\/g, "/"));
}

function upstream(): string[] {
  const all = imports(join(editorDir, "editor.all.js"), ".");
  const main = imports(join(editorDir, "edcore.main.js"), ".").filter((p) => p !== "editor.all.js");
  return [...new Set([...all, ...main])];
}

function ours(): string[] {
  const src = readFileSync(join(__dirname, "..", "monacoContrib.ts"), "utf8");
  return [...src.matchAll(/^import "monaco-editor\/esm\/vs\/editor\/([^"]+)";/gm)].map((m) => m[1])
    .concat([...src.matchAll(/^import "monaco-editor\/esm\/vs\/(base\/[^"]+)";/gm)].map((m) => `../${m[1]}`));
}

describe("monacoContrib", () => {
  it("imports every contribution edcore.main loads except the ones left out on purpose", () => {
    const want = upstream().filter((p) => !LEFT_OUT.includes(p)).sort();
    expect([...new Set(ours())].sort()).toEqual(want);
  });

  it("leaves out only modules edcore.main still loads", () => {
    const up = upstream();
    expect(LEFT_OUT.filter((p) => !up.includes(p))).toEqual([]);
  });
});
