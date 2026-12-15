import { readdirSync, readFileSync } from "node:fs";
import { inflateSync } from "node:zlib";
import { describe, expect, it } from "vitest";

// The app icons are drawn from docs/brand/querithm-logo.svg; icon.ico is packed by hand (docs/brand/README.md), so a
// badly cropped frame can slip in. Windows shows the 256 px frame on the desktop and in Explorer's large views: on
// 2026-12-14 that frame held the mark shifted right with its right half cut off. Every frame must hold the whole mark.
const bytes = (p: string) => readFileSync(new URL(`../../${p}`, import.meta.url));

type Image = { width: number; height: number; alpha: (x: number, y: number) => number };

const PNG_SIGNATURE = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

/** Decodes an 8-bit RGBA, non-interlaced PNG (what the icon tools write). */
function decodePng(png: Buffer): Image {
  expect(
    png.subarray(0, 8).equals(PNG_SIGNATURE),
    `not a PNG (starts ${png.subarray(0, 8).toString("hex")}): the icon tools must write 8-bit RGBA PNG frames, ` +
      "not BMP ones (ImageMagick packs frames under 256 px as BMP by default)",
  ).toBe(true);
  let pos = 8;
  let width = 0;
  let height = 0;
  const idat: Buffer[] = [];
  while (pos < png.length) {
    const len = png.readUInt32BE(pos);
    const type = png.toString("latin1", pos + 4, pos + 8);
    const data = png.subarray(pos + 8, pos + 8 + len);
    if (type === "IHDR") {
      width = data.readUInt32BE(0);
      height = data.readUInt32BE(4);
      expect({ depth: data[8], colour: data[9], interlace: data[12] }).toEqual({ depth: 8, colour: 6, interlace: 0 });
    } else if (type === "IDAT") idat.push(data);
    else if (type === "IEND") break;
    pos += 12 + len;
  }
  const raw = inflateSync(Buffer.concat(idat));
  const stride = width * 4;
  expect(raw.length, "inflated image data").toBe(height * (stride + 1));
  const out = Buffer.alloc(stride * height);
  for (let y = 0; y < height; y++) {
    const filter = raw[y * (stride + 1)];
    expect(filter, `filter type of row ${y}`).toBeLessThanOrEqual(4);
    const src = raw.subarray(y * (stride + 1) + 1, (y + 1) * (stride + 1));
    for (let i = 0; i < stride; i++) {
      const a = i >= 4 ? out[y * stride + i - 4] : 0;
      const b = y > 0 ? out[(y - 1) * stride + i] : 0;
      const c = i >= 4 && y > 0 ? out[(y - 1) * stride + i - 4] : 0;
      let pred = 0;
      if (filter === 1) pred = a;
      else if (filter === 2) pred = b;
      else if (filter === 3) pred = (a + b) >> 1;
      else if (filter === 4) {
        const p = a + b - c;
        const pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
        pred = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
      }
      out[y * stride + i] = (src[i] + pred) & 0xff;
    }
  }
  return { width, height, alpha: (x, y) => out[y * stride + x * 4 + 3] };
}

/**
 * Every frame of an ICO file, with its declared size (0 in the directory means 256). Decoding checks it is a PNG.
 * Runs while the tests are collected, so it never calls `expect`: a bad header goes into `problems`, which a named
 * test asserts empty, instead of failing the whole file.
 */
function icoFrames(ico: Buffer): { problems: string[]; frames: { size: number; png: Buffer }[] } {
  const problems: string[] = [];
  if (ico.length < 6) return { problems: [`ICO file is ${ico.length} bytes, shorter than its 6-byte header`], frames: [] };
  if (ico.readUInt16LE(0) !== 0) problems.push(`ICO reserved field is ${ico.readUInt16LE(0)}, not 0`);
  if (ico.readUInt16LE(2) !== 1) problems.push(`ICO type is ${ico.readUInt16LE(2)}, not 1 (icon)`);
  const count = ico.readUInt16LE(4);
  const frames: { size: number; png: Buffer }[] = [];
  for (let i = 0; i < count; i++) {
    const e = 6 + 16 * i;
    if (e + 16 > ico.length) {
      problems.push(`ICO directory entry ${i} runs past the end of the file`);
      break;
    }
    const size = ico[e] || 256;
    const height = ico[e + 1] || 256;
    if (height !== size) problems.push(`ICO frame ${i} is ${size}x${height}, not square`);
    const len = ico.readUInt32LE(e + 8);
    const off = ico.readUInt32LE(e + 12);
    if (off + len > ico.length) {
      problems.push(`ICO frame ${i} (${len} bytes at ${off}) runs past the end of the file`);
      continue;
    }
    frames.push({ size, png: ico.subarray(off, off + len) });
  }
  return { problems, frames };
}

/**
 * The PNG frames of an icns file, by type (any entry whose data is a PNG; the older is32/il32 frames are not). Like
 * `icoFrames`, it reports a bad header in `problems` instead of calling `expect` while the tests are collected.
 */
function icnsPngFrames(icns: Buffer): { problems: string[]; frames: [string, Buffer][] } {
  const problems: string[] = [];
  if (icns.length < 8 || icns.toString("latin1", 0, 4) !== "icns")
    return { problems: ["not an icns file (no 'icns' magic)"], frames: [] };
  if (icns.readUInt32BE(4) !== icns.length)
    problems.push(`icns header says ${icns.readUInt32BE(4)} bytes, the file has ${icns.length}`);
  const frames: [string, Buffer][] = [];
  for (let pos = 8; pos < icns.length; ) {
    if (pos + 8 > icns.length) {
      problems.push(`icns entry at ${pos} runs past the end of the file`);
      break;
    }
    const type = icns.toString("latin1", pos, pos + 4);
    const len = icns.readUInt32BE(pos + 4);
    if (len < 8 || pos + len > icns.length) {
      problems.push(`icns ${type} length ${len} at ${pos} is out of range`);
      break;
    }
    const data = icns.subarray(pos + 8, pos + len);
    if (data.subarray(0, 4).equals(PNG_SIGNATURE.subarray(0, 4))) frames.push([type, data]);
    pos += len;
  }
  return { problems, frames };
}

/**
 * Asserts the drawing fills the square and sits in its middle: no side is cut off (the mark never touches the frame's
 * edge, as every drawing leaves a gutter of at least 1 px) and no side has a wide empty band.
 */
function expectWholeMark(img: Image, label: string) {
  let minX = img.width, minY = img.height, maxX = -1, maxY = -1;
  for (let y = 0; y < img.height; y++)
    for (let x = 0; x < img.width; x++)
      if (img.alpha(x, y) > 0) {
        minX = Math.min(minX, x); maxX = Math.max(maxX, x);
        minY = Math.min(minY, y); maxY = Math.max(maxY, y);
      }
  const margins = { left: minX, right: img.width - 1 - maxX, top: minY, bottom: img.height - 1 - maxY };
  const limit = Math.ceil(img.width * 0.15);
  for (const [side, m] of Object.entries(margins)) {
    expect(m, `${label}: the mark touches the ${side} edge, so it is cut off`).toBeGreaterThanOrEqual(1);
    expect(m, `${label}: empty band on the ${side} is ${m}px (limit ${limit})`).toBeLessThanOrEqual(limit);
  }
  // Centred: opposite gutters match (to a pixel at small sizes, about 2 % at large ones).
  const skew = Math.max(1, Math.ceil(img.width * 0.02));
  expect(Math.abs(margins.left - margins.right), `${label}: off centre, ${JSON.stringify(margins)}`).toBeLessThanOrEqual(skew);
  expect(Math.abs(margins.top - margins.bottom), `${label}: off centre, ${JSON.stringify(margins)}`).toBeLessThanOrEqual(skew);
  // The mark is about square, so its box should be too; a cut-off side makes it narrow or short.
  expect(Math.abs((maxX - minX) - (maxY - minY)), `${label}: box ${maxX - minX}x${maxY - minY}`).toBeLessThanOrEqual(
    Math.ceil(img.width * 0.1),
  );
}

describe("app icons", () => {
  const ico = icoFrames(bytes("src-tauri/icons/icon.ico"));
  const icns = icnsPngFrames(bytes("src-tauri/icons/icon.icns"));

  it("icon.ico and icon.icns have valid headers", () => {
    expect(ico.problems, "icon.ico").toEqual([]);
    expect(icns.problems, "icon.icns").toEqual([]);
    expect(icns.frames.length, "icon.icns PNG frames").toBeGreaterThan(0);
  });

  it("icon.ico holds the hand-checked sizes, 16 px first", () => {
    expect(ico.frames.map((f) => f.size)).toEqual([16, 24, 32, 48, 64, 256]);
  });

  it.each(ico.frames.map((f) => [f.size, f.png] as const))("icon.ico %i px frame holds the whole mark", (size, png) => {
    const img = decodePng(png);
    expect({ width: img.width, height: img.height }).toEqual({ width: size, height: size });
    expectWholeMark(img, `icon.ico ${size}px`);
  });

  it.each(icns.frames)("icon.icns %s frame holds the whole mark", (type, png) => {
    const img = decodePng(png);
    expect(img.width, `icon.icns ${type} is ${img.width}x${img.height}, not square`).toBe(img.height);
    expectWholeMark(img, `icon.icns ${type}`);
  });

  const pngs = readdirSync(new URL("../../src-tauri/icons/", import.meta.url)).filter((n) => n.endsWith(".png"));

  it("finds the generated PNGs", () => {
    expect(pngs).toEqual(expect.arrayContaining(["icon.png", "32x32.png", "128x128@2x.png", "StoreLogo.png"]));
  });

  it.each(pngs)("%s holds the whole mark", (name) => {
    const img = decodePng(bytes(`src-tauri/icons/${name}`));
    // expectWholeMark takes its vertical limits from the width, so a non-square image would be judged wrongly.
    expect(img.width, `${name} is ${img.width}x${img.height}, not square`).toBe(img.height);
    expectWholeMark(img, name);
  });
});
