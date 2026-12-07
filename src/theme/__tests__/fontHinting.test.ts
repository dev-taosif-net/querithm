// The default editor and grid font is Cascadia Mono because its hinting keeps text crisp at 10–11 px on Windows
// (docs/AuditReport/font-typography-crosscheck-2026-12-07.md §1). A package upgrade or a re-subset that drops the hint
// tables would make it as blurry as the unhinted JetBrains Mono build: this reads the shipped WOFF2 table directories
// and fails without fpgm, cvt and a real prep (an empty prep is 7 bytes or less, as in the unhinted JetBrains build).
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { describe, expect, it } from "vitest";

/** The WOFF2 known-table tags, by index (WOFF2 spec §5.2, "Known Table Tags"). */
const KNOWN_TAGS = [
  "cmap", "head", "hhea", "hmtx", "maxp", "name", "OS/2", "post", "cvt ", "fpgm", "glyf", "loca", "prep", "CFF ", "VORG", "EBDT",
  "EBLC", "gasp", "hdmx", "kern", "LTSH", "PCLT", "VDMX", "vhea", "vmtx", "BASE", "GDEF", "GPOS", "GSUB", "EBSC", "JSTF", "MATH",
  "CBDT", "CBLC", "COLR", "CPAL", "SVG ", "sbix", "acnt", "avar", "bdat", "bloc", "bsln", "cvar", "fdsc", "feat", "fmtx", "fvar",
  "gvar", "hsty", "just", "lcar", "mort", "morx", "opbd", "prop", "trak", "Zapf", "Silf", "Glat", "Gloc", "Feat", "Sill",
];

/** Table tag → its original (uncompressed) length, from a WOFF2 file's table directory. */
function woff2Tables(buf: Uint8Array): Record<string, number> {
  const view = new DataView(buf.buffer, buf.byteOffset, buf.byteLength);
  if (String.fromCharCode(...buf.subarray(0, 4)) !== "wOF2") throw new Error("not a WOFF2 file");
  const count = view.getUint16(12);
  let at = 48; // the WOFF2 header's size
  const base128 = () => {
    let v = 0;
    for (let i = 0; i < 5; i++) {
      const b = buf[at++];
      v = v * 128 + (b & 0x7f);
      if (!(b & 0x80)) return v;
    }
    throw new Error("bad UIntBase128");
  };
  const out: Record<string, number> = {};
  for (let i = 0; i < count; i++) {
    const flags = buf[at++];
    const tag = (flags & 0x3f) === 63 ? String.fromCharCode(...buf.subarray(at, (at += 4))) : KNOWN_TAGS[flags & 0x3f];
    const version = flags >> 6;
    out[tag] = base128();
    // glyf and loca are transformed at version 0, every other table at a non-zero version: a transformLength follows.
    if ((tag === "glyf" || tag === "loca") === (version === 0)) base128();
  }
  return out;
}

const require = createRequire(import.meta.url);
const files = join(dirname(require.resolve("@fontsource-variable/cascadia-mono")), "files");

describe("bundled Cascadia Mono keeps its hinting", () => {
  it.each(["cascadia-mono-latin-wght-normal.woff2", "cascadia-mono-latin-wght-italic.woff2"])("%s has fpgm, cvt and a real prep", (name) => {
    const t = woff2Tables(readFileSync(join(files, name)));
    expect(t.fpgm ?? 0).toBeGreaterThan(0);
    expect(t["cvt "] ?? 0).toBeGreaterThan(0);
    expect(t.prep ?? 0).toBeGreaterThan(7);
    // A variable font: glyf and gvar are there (the parse read the whole directory).
    expect(t.glyf).toBeGreaterThan(0);
    expect(t.gvar).toBeGreaterThan(0);
  });

  it("the parser tells an unhinted build apart (the JetBrains Mono build shipped before: no fpgm or cvt, a 7-byte prep)", () => {
    const jb = join(dirname(require.resolve("@fontsource-variable/jetbrains-mono")), "files", "jetbrains-mono-latin-wght-normal.woff2");
    const t = woff2Tables(readFileSync(jb));
    expect(t.fpgm).toBeUndefined();
    expect(t["cvt "]).toBeUndefined();
    expect(t.prep ?? 0).toBeLessThanOrEqual(7);
  });
});
