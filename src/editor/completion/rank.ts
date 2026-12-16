// Tier-1 ranking (§9): the whole word typed > its start > camel-hump > substring > one typo away; within a rank: group
// (nearest table's columns first), then primary-key columns, then usage count, then a per-item order, then alphabetical. Encoded into a
// lexicographic sortText.

export const MATCH_PREFIX = 0;
export const MATCH_HUMP = 1;
export const MATCH_SUBSTRING = 2;
/** One typo away (typo.ts): only where nothing matches better. */
export const MATCH_TYPO = 3;
export const MATCH_NONE = -1;

function isUpper(c: number): boolean { return c >= 65 && c <= 90; }
function isLower(c: number): boolean { return c >= 97 && c <= 122; }
function isDigit(c: number): boolean { return c >= 48 && c <= 57; }
function isAlnum(c: number): boolean { return isUpper(c) || isLower(c) || isDigit(c) || c > 127; }
function lower(c: number): number { return isUpper(c) ? c + 32 : c; }

/** Hump starts: index 0, an uppercase letter after a lowercase letter/digit, the last capital of an acronym
 *  followed by lowercase (XMLParser → P), a letter/digit after a separator (`_ . - $ space`), a digit run start. */
export function humpStarts(s: string): number[] {
  const out: number[] = [];
  for (let i = 0; i < s.length; i++) {
    const c = s.charCodeAt(i);
    if (i === 0) { out.push(0); continue; }
    const p = s.charCodeAt(i - 1);
    if (!isAlnum(c)) continue;
    if (!isAlnum(p)) { out.push(i); continue; }
    if (isUpper(c) && (isLower(p) || isDigit(p))) { out.push(i); continue; }
    if (isUpper(c) && isUpper(p) && i + 1 < s.length && isLower(s.charCodeAt(i + 1))) { out.push(i); continue; }
    if (isDigit(c) && !isDigit(p)) { out.push(i); continue; }
  }
  return out;
}

/** Whether a hump starts at `i` (humpStarts). */
function startsHump(s: string, i: number): boolean {
  if (i === 0) return true;
  const c = s.charCodeAt(i);
  if (!isAlnum(c)) return false;
  const p = s.charCodeAt(i - 1);
  if (!isAlnum(p)) return true;
  if (isUpper(c)) return isLower(p) || isDigit(p) || (isUpper(p) && i + 1 < s.length && isLower(s.charCodeAt(i + 1)));
  return isDigit(c) && !isDigit(p);
}

/** Where in the candidate the characters matched so far can end (humpMatch), one flag per position; reused per call. */
let REACHED = new Uint8Array(256);

/**
 * Camel/underscore hump match: `cId` → CustomerId, `usp_gco` → usp_GetCustomerOrders. First char must match; each later
 * one continues the current hump or starts a later hump (or is a later separator typed literally).
 */
export function humpMatch(prefix: string, cand: string): boolean {
  const pl = prefix.length, cl = cand.length;
  if (pl === 0) return true;
  if (pl > cl) return false;
  if (lower(prefix.charCodeAt(0)) !== lower(cand.charCodeAt(0))) return false;
  if (REACHED.length <= cl) REACHED = new Uint8Array(cl * 2);
  // reached[i]: the characters so far are matched and the last one is at i - 1. A jump may start after the first such i,
  // so one pass over the candidate per typed character finds every way (no list, no recursion: this runs per name).
  const reached = REACHED;
  reached.fill(0, 0, cl + 1);
  reached[1] = 1;
  let first = 1;
  for (let k = 1; k < pl; k++) {
    const pc = lower(prefix.charCodeAt(k));
    const separator = !isAlnum(pc);
    let next = 0;
    // From the end, so that reached[i - 1] still says where the characters before this one ended.
    for (let i = cl; i >= first; i--) {
      const c = cand.charCodeAt(i - 1);
      const hit = i > first
        && ((reached[i - 1] === 1 && lower(c) === pc) || (i - 1 > first && ((lower(c) === pc && startsHump(cand, i - 1)) || (separator && c === pc))));
      reached[i] = hit ? 1 : 0;
      if (hit) next = i;
    }
    if (next === 0) return false;
    first = next;
  }
  return true;
}

/** Match rank of `prefix` against one candidate string (case-insensitive). */
export function matchRank(prefix: string, cand: string): number {
  if (!prefix) return MATCH_PREFIX;
  if (!cand) return MATCH_NONE;
  const p = prefix.toLowerCase();
  const c = cand.toLowerCase();
  if (c.startsWith(p)) return MATCH_PREFIX;
  if (humpMatch(prefix, cand)) return MATCH_HUMP;
  if (c.includes(p)) return MATCH_SUBSTRING;
  return MATCH_NONE;
}

/**
 * matchRank with both lower-case forms given (`prefixLower`, `candLower`): the same answer, without lower-casing them
 * again for each of thousands of candidates per keystroke.
 */
export function matchRankLower(prefixLower: string, prefix: string, cand: string, candLower: string): number {
  if (!prefix) return MATCH_PREFIX;
  if (!cand) return MATCH_NONE;
  if (candLower.startsWith(prefixLower)) return MATCH_PREFIX;
  if (humpMatch(prefix, cand)) return MATCH_HUMP;
  if (candLower.includes(prefixLower)) return MATCH_SUBSTRING;
  return MATCH_NONE;
}

/** Best (lowest) match rank over several candidate strings (label, bare name, filterText...). */
export function bestMatch(prefix: string, cands: readonly string[]): number {
  let best = MATCH_NONE;
  for (const c of cands) {
    const r = matchRank(prefix, c);
    if (r !== MATCH_NONE && (best === MATCH_NONE || r < best)) best = r;
    if (best === MATCH_PREFIX) break;
  }
  return best;
}

const pad = (n: number, w: number): string => {
  const s = String(Math.max(0, Math.floor(n)));
  return s.length >= w ? s.slice(-w) : "0".repeat(w - s.length) + s;
};

export interface RankKey {
  /** 0 = schema objects/columns/etc, 1 = keywords demoted below every object (object-expecting contexts). */
  tier: number;
  match: number;
  /** Lower = earlier: e.g. 0 FK snippets, 1 nearest table's columns, 2 other columns ... 8 keywords. */
  group: number;
  /**
   * A primary-key column: listed first among its group's columns, before usage counts (owner request 2026-12-14: the
   * key first, then the rest as they rank).
   */
  pk?: boolean;
  /**
   * An item whose whole name is the typed word: before everything the word only starts, whatever its group, so typing
   * `Status` lists `Status` above the key `StatusId` and Tab takes what is typed (reviews 2026-12-14, 2026-12-16).
   */
  exact?: boolean;
  usage: number;
  /** Secondary order inside a group (e.g. parameter ordinal). */
  order: number;
  /** Characters the label has beyond the typed prefix (0 without one): `Order` lists Orders before Order Details. */
  rest?: number;
  label: string;
}

/** The field after the tier: 0 the whole word, then how the word matches (MATCH_PREFIX …). */
export const wordRank = (match: number, exact?: boolean): number => (exact ? 0 : match + 1);

/** The field after the group: 1 a primary-key column, 2 anything else. */
export const keyRank = (pk?: boolean): number => (pk ? 1 : 2);

/** Lexicographic sort key; zero-padded so string order equals numeric order (each field capped at its width). */
export function sortText(k: RankKey): string {
  const usage = Math.max(0, Math.min(999999, Math.floor(k.usage)));
  return `${k.tier}${wordRank(k.match, k.exact)}${pad(Math.min(k.group, 99), 2)}${keyRank(k.pk)}${pad(999999 - usage, 6)}${pad(Math.min(k.order, 9999), 4)}${pad(Math.min(k.rest ?? 0, 999), 3)}${k.label.toLowerCase()}`;
}
