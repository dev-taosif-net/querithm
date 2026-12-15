import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";
import { ENGINE_LIST } from "../../engines";
import { APP_THEMES, tokenVars } from "../../theme/appThemes";
import { ENGINE_MARK_COLORS } from "../EngineLogo";

// Engine marks are told apart by shape and colour; at 10–14 px the colour does most of the work. Distances are in OKLab
// (Björn Ottosson's perceptual space; Euclidean ΔE, where about 0.02 is a just-noticeable difference):
// - two engines' marks at least MIN_PAIR apart (twice that difference: PostgreSQL / CockroachDB were 0.036 apart);
// - every engine's mark at least MIN_ALERT from the app's error and Production reds in every App Theme, so a mark never
//   reads as an error or as Prod (TiDB's red was 0.022 from Production's; its magenta is 0.118 or more). The closest
//   left is MySQL's orange half and Damson's salmon error text (0.095). SQL Server's mark is its red database stack,
//   drawn in currentColor (mono) where that matters (the Object Explorer); it is the one exception.
const MIN_PAIR = 0.04;
const MIN_ALERT = 0.09;
const ALERT_TOKENS = ["--q-err", "--q-err-solid", "--q-env-prod", "--q-env-prod-fill"] as const;
const ALERT_EXEMPT = new Set(["mssql"]);

const lin = (c: number) => ((c /= 255) <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
function oklab(hex: string): [number, number, number] {
  const m = /^#([0-9a-f]{6})$/i.exec(hex);
  if (!m) throw new Error(`not a #rrggbb colour: ${hex}`);
  const n = parseInt(m[1], 16);
  const [r, g, b] = [lin(n >> 16), lin((n >> 8) & 255), lin(n & 255)];
  const l = Math.cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
  const mm = Math.cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
  const s = Math.cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
  return [0.2104542553 * l + 0.793617785 * mm - 0.0040720468 * s, 1.9779984951 * l - 2.428592205 * mm + 0.4505937099 * s, 0.0259040371 * l + 0.7827717662 * mm - 0.808675766 * s];
}
function deltaEOk(a: string, b: string): number {
  const x = oklab(a), y = oklab(b);
  return Math.hypot(x[0] - y[0], x[1] - y[1], x[2] - y[2]);
}
/** The smallest distance between any colour of one mark and any of the other. */
const closest = (a: readonly string[], b: readonly string[]) => Math.min(...a.flatMap((x) => b.map((y) => deltaEOk(x, y))));

const css = readFileSync(join(process.cwd(), "src/theme/tokens.css"), "utf8");
function legacy(theme: "dark" | "light"): Record<string, string> {
  const start = css.indexOf(`:root[data-theme="${theme}"] {`);
  const block = css.slice(start, css.indexOf("}", start));
  return Object.fromEntries([...block.matchAll(/(--q-[\w-]+):\s*([^;]+);/g)].map((m) => [m[1], m[2].trim()]));
}
/** Each App Theme's alert colours that are plain hex (a token given as var() or color-mix() follows one that is). */
const alerts: [string, string, string][] = APP_THEMES.flatMap((t) => {
  const vars = t.legacy ? legacy(t.mode) : tokenVars(t);
  return ALERT_TOKENS.filter((k) => /^#[0-9a-f]{6}$/i.test(vars[k] ?? "")).map((k) => [t.legacy ? t.mode : t.id, k, vars[k]] as [string, string, string]);
});

describe("engine mark colours", () => {
  it("measures what it says: OKLab distance of black and white is 1, of a colour and itself 0", () => {
    expect(deltaEOk("#000000", "#ffffff")).toBeCloseTo(1, 3);
    expect(deltaEOk("#336791", "#336791")).toBe(0);
  });

  it("lists every engine, and the unknown engine's mark", () => {
    expect(Object.keys(ENGINE_MARK_COLORS).sort()).toEqual([...ENGINE_LIST, "unknown"].sort());
  });

  it(`keeps every two marks at least ${MIN_PAIR} apart`, () => {
    const keys = Object.keys(ENGINE_MARK_COLORS) as (keyof typeof ENGINE_MARK_COLORS)[];
    const failures: string[] = [];
    for (let i = 0; i < keys.length; i++)
      for (let j = i + 1; j < keys.length; j++) {
        const d = closest(ENGINE_MARK_COLORS[keys[i]], ENGINE_MARK_COLORS[keys[j]]);
        if (d < MIN_PAIR) failures.push(`${keys[i]} / ${keys[j]}: ${d.toFixed(3)}`);
      }
    expect(failures).toEqual([]);
  });

  it("CockroachDB is told apart from PostgreSQL (and Oracle), and TiDB from SQL Server, by more than twice the minimum", () => {
    expect(closest(ENGINE_MARK_COLORS.cockroachDb, ENGINE_MARK_COLORS.pg)).toBeGreaterThan(2 * MIN_PAIR);
    expect(closest(ENGINE_MARK_COLORS.cockroachDb, ENGINE_MARK_COLORS.oracle)).toBeGreaterThan(2 * MIN_PAIR);
    expect(closest(ENGINE_MARK_COLORS.tiDb, ENGINE_MARK_COLORS.mssql)).toBeGreaterThan(2 * MIN_PAIR);
  });

  it(`keeps every mark but SQL Server's at least ${MIN_ALERT} from the error and Production reds of every App Theme`, () => {
    expect(alerts.filter(([theme]) => theme === "dark" || theme === "light").length).toBe(2 * ALERT_TOKENS.length);
    const failures: string[] = [];
    for (const [engine, colors] of Object.entries(ENGINE_MARK_COLORS)) {
      if (ALERT_EXEMPT.has(engine)) continue;
      for (const [theme, token, hex] of alerts) {
        const d = closest(colors, [hex]);
        if (d < MIN_ALERT) failures.push(`${engine} vs ${theme} ${token} ${hex}: ${d.toFixed(3)}`);
      }
    }
    expect(failures).toEqual([]);
  });
});
