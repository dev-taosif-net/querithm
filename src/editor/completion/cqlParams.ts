// The bind markers of a CQL text that need a value before it runs (Phase D8): the sidecar's CqlMarkers, over the tier-1 tokens.
import { reservedWords } from "./keywords";
import type { Token } from "./lexer";

/** One open bracket. In a map or type literal, whether the entry's ':' was read and whether a value just ended. */
interface Level {
  bracket: string;
  /** The bracket's own place among the tokens. */
  at: number;
  separated: boolean;
  valueEnded: boolean;
  /** Another '(' was opened inside: the group is no type. */
  hasGroup: boolean;
}

const level = (bracket: string, at: number): Level => ({ bracket, at, separated: false, valueEnded: false, hasGroup: false });

/** The lexer gives braces, square brackets and the colon as operators, and parentheses, commas and `;` as punctuation. */
const sign = (t: Token): string => (t.kind === "punct" || t.kind === "operator" ? t.value : "");
/** A word that is not reserved, or a quoted name: what may name a marker, a type or a function. */
const isName = (t: Token | undefined): boolean => !!t && (t.kind === "ident" || (t.kind === "qident" && t.value !== ""));

/**
 * `?` markers by position (`?1`, `?2`…), then `:name` markers, each name once in first-use order, as written the first time.
 * An unquoted name folds to lower case as the server's does, so `:Id` and `:id` are one and `:"Id"` is another. A ':' is a
 * marker's only where a value can start: inside `{ … }` the first ':' after an entry's key is the separator, so
 * `{'k':now()}` has no marker, and `{'k'::v}` and `{:k : :v}` have theirs. A reserved word or a digit after it names none.
 */
export function cqlParams(tokens: Token[]): string[] {
  let question = 0;
  const named = new Map<string, string>();
  readMarkers(tokens, () => question++, (name) => {
    const quoted = name.kind === "qident";
    const key = quoted ? name.value : name.value.toLowerCase();
    if (!named.has(key)) named.set(key, quoted ? `:"${name.value.replaceAll('"', '""')}"` : `:${name.value}`);
  });
  return [...Array(question).keys()].map((i) => `?${i + 1}`).concat([...named.values()]);
}

/**
 * Whether the last of `tokens`, one `:word`, names a marker; in a map the ':' may be the separator (`{'k':no|`), and the word a value.
 */
export function endsInMarker(tokens: Token[]): boolean {
  const start = tokens[tokens.length - 1].start;
  let found = false;
  readMarkers(tokens, () => {}, (_, colon) => { found ||= colon.start === start; });
  return found;
}

function readMarkers(tokens: Token[], question: () => void, named: (name: Token, colon: Token) => void): void {
  // The lexer reads `:name` as one token: taken apart here, where the ':' may be a separator.
  const code = tokens.flatMap((t): Token[] => (t.kind === "param" && t.value.startsWith(":") ? takeApart(t) : [t]));
  const levels: Level[] = [];
  let top = level("", -1);
  for (let i = 0; i < code.length; i++) {
    const t = code[i];
    let ends = true; // the token ends a value
    if (t.kind === "param") {
      if (t.value.startsWith("?")) question();
    } else {
      const s = sign(t);
      switch (s) {
        case "":
          break; // a word, a name, a string or a number
        case "(":
        case "[":
        case "{":
          if (s === "(") top.hasGroup = true;
          levels.push(top);
          top = level(s, i);
          continue;
        case ")":
        case "]":
        case "}": {
          const outer = levels.pop();
          if (!outer) break;
          ends = !(s === ")" && top.bracket === "(" && !top.hasGroup && isCast(code, top.at, i)); // (int) :v — the value is still to come
          top = outer;
          break;
        }
        case ":":
          if (top.bracket === "{" && top.valueEnded && !top.separated) {
            top.separated = true;
            ends = false;
          } else if (isName(code[i + 1])) named(code[++i], t);
          break;
        case ",":
          top.separated = false;
          ends = false;
          break;
        default:
          ends = false;
      }
    }
    top.valueEnded = ends;
  }
}

function takeApart(t: Token): Token[] {
  const name = t.value.slice(1), upper = name.toUpperCase();
  return [
    { kind: "operator", start: t.start, end: t.start + 1, upper: "", value: ":" },
    { kind: reservedWords("cql").has(upper) ? "keyword" : "ident", start: t.start + 1, end: t.end, upper, value: name },
  ];
}

/**
 * `(int)`, `(frozen<list<text>>)` before a value: a group that starts with a name, is not a call's and holds no other group.
 * A constant starts a tuple instead: `(null, 1)`, `(P1Y2M, 1)`.
 */
function isCast(code: Token[], open: number, close: number): boolean {
  const before = code[open - 1];
  return close > open + 1 && isName(code[open + 1]) && !(isName(before) || before?.upper === "TOKEN");
}
