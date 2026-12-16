// Names one typo away from the word typed (one letter left out, added, wrong, or swapped with the next), for a word nothing
// matches as it stands (`custmer` → customers, `oredr` → orders). The word may be the start of the name, so a name fits
// when one edit makes the word a prefix of it. Looked for only when nothing matches better, and ranked below everything
// that does (rank.ts MATCH_TYPO). Never for a word that may be right (complete.ts mayBeRight): `cast` is no `cust`. The sidecar finds the same names (CompletionFilter).

/** Shorter words are another word's start as often as a typo. */
export const TYPO_MIN = 4;
/** A longer word is compared no further: it is no name's start by then. */
const TYPO_MAX = 128;

/**
 * Whether a keyword or a built-in function may stand in for the word: only whole, and from six letters. A shorter or an
 * unfinished one is another word too often, and what is meant is nearly always a name of the schema or the statement.
 */
export const typoOfWord = (word: string, label: string): boolean => word.length >= 6 && label.length === word.length;

/** One edit makes `word` a prefix of `name` (both lower case), and nothing less does. */
export function oneTypo(word: string, name: string): boolean {
  const n = word.length;
  if (n < TYPO_MIN || n > TYPO_MAX || name.length < n - 1) return false;
  let i = 0;
  while (i < n && word.charCodeAt(i) === name.charCodeAt(i)) i++;
  if (i === n) return false; // a prefix as it is
  return rest(word, i + 1, name, i + 1) // a wrong letter
    || rest(word, i, name, i + 1) // one left out
    || rest(word, i + 1, name, i) // one too many
    || (i + 1 < n && word.charCodeAt(i) === name.charCodeAt(i + 1) && word.charCodeAt(i + 1) === name.charCodeAt(i) && rest(word, i + 2, name, i + 2)); // two swapped
}

/** `word` from `i` is what `name` goes on with at `j`. */
function rest(word: string, i: number, name: string, j: number): boolean {
  if (name.length - j < word.length - i) return false;
  for (; i < word.length; i++, j++) if (word.charCodeAt(i) !== name.charCodeAt(j)) return false;
  return true;
}

/** The code unit after `letter`; none after the last one (a name is the server's, and may hold it). */
const after = (letter: string): string | undefined => (letter === "\uffff" ? undefined : String.fromCharCode(letter.charCodeAt(0) + 1));

/** Names in ascending order (by code unit), all lower case. */
export interface SortedNames { readonly length: number; at(i: number): string }

/**
 * The positions of the names one typo away, found without looking at each: the edit is at one place of the word, the names
 * that share what stands before it lie side by side, and what follows it must start a name as it is. So for each place, each
 * letter that follows there is tried with binary searches: about `word × letters × log(names)` comparisons, whatever the
 * names look like (100,000 that all start with `tbl_` included).
 */
export function typoNames(names: SortedNames, word: string, limit: number): number[] {
  const n = word.length;
  if (n < TYPO_MIN || n > TYPO_MAX) return [];
  const found = new Set<number>();
  /** The first position from `lo` whose name is not below `key`. */
  const first = (key: string, lo = 0, hi = names.length): number => {
    while (lo < hi) { const mid = (lo + hi) >> 1; if (names.at(mid) < key) lo = mid + 1; else hi = mid; }
    return lo;
  };
  const take = (prefix: string): void => {
    for (let i = first(prefix); i < names.length && found.size < limit && names.at(i).startsWith(prefix); i++) if (oneTypo(word, names.at(i))) found.add(i);
  };
  let from = 0, to = names.length;
  for (let p = 0; p < n && from < to && found.size < limit; p++) {
    const head = word.slice(0, p);
    // The edit at `p`, with the letter the name has there.
    for (let i = first(head, from, to); i < to && found.size < limit;) {
      const name = names.at(i);
      if (name.length <= p) { i++; continue; }
      const letter = name[p];
      if (letter !== word[p]) {
        take(head + letter + word.slice(p + 1)); // wrong
        take(head + letter + word.slice(p)); // left out
      }
      const next = after(letter);
      if (next === undefined) break;
      i = first(head + next, i, to); // the next letter
    }
    if (p + 1 <= n) take(head + word.slice(p + 1)); // one too many
    if (p + 1 < n) take(head + word[p + 1] + word[p] + word.slice(p + 2)); // swapped
    // On to the names that share the next letter too.
    from = first(head + word[p], from, to);
    const next = after(word[p]);
    if (next !== undefined) to = first(head + next, from, to);
  }
  return [...found];
}
