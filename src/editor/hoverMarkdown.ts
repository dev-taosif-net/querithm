// Markdown for the editor's hover (L10): object, column, type and default names come from the server (or a schema file),
// so none of them may add markup — a link, an image, emphasis, a table cell or a code fence of their own. Monaco renders
// hover markdown untrusted (no command links, no HTML); these helpers keep the names themselves inert as well.
import { keyRoleText } from "../explorer/keyRole";
import { escapeForDisplay } from "../monitor/format";
import type { IndexInfo, SnapColumn, SnapObject, SnapParam } from "../ipc/contract";

/**
 * One line: line breaks (CR, LF, NEL, U+2028/2029) become spaces, so a name cannot start a block of its own; another
 * control, invisible or right-to-left character is written out (`\u202e`), so one name cannot look like another (S16).
 */
export function oneLine(s: string): string {
  return escapeForDisplay(s.replace(/[\r\n\u0085\u2028\u2029]+/g, " "));
}

/**
 * Plain text inside a line (never at its start, where # - + 1. would count): the characters that make emphasis, code,
 * links, images, HTML, entities, strikethrough or table cells are backslash-escaped.
 */
export function mdText(s: string): string {
  // `:` and `@` and the dot of `www.` too: Monaco's marked turns a bare `https://…`, `www.…` or `a@b.c` into a link (GFM
  // autolinks) unless the text is broken there; an escaped character shows as itself.
  return oneLine(s).replace(/[\\`*_[\]()<>|~&!:@]/g, (c) => `\\${c}`).replace(/(www)\./gi, "$1\\.");
}

/**
 * The longest run of backticks in the text. A loop, not `Math.max(...runs)`: a spread of about 150,000 runs (a SQLite or
 * DuckDB name or type has no length cap) overflows the call stack.
 */
function longestBacktickRun(text: string): number {
  let longest = 0;
  let run = 0;
  for (let i = 0; i < text.length; i++) {
    if (text.charCodeAt(i) === 96) {
      run++;
      if (run > longest) longest = run;
    } else run = 0;
  }
  return longest;
}

/** Inline code: the fence is one backtick longer than any run in the text, so the text cannot close it. */
export function mdCode(s: string): string {
  const text = oneLine(s);
  const fence = "`".repeat(longestBacktickRun(text) + 1);
  const pad = text.startsWith("`") || text.endsWith("`") ? " " : "";
  return `${fence}${pad}${text}${pad}${fence}`;
}

/**
 * A table cell: like mdCode or mdText, with every pipe escaped (GFM splits cells on it even inside code). The table
 * parser (marked's splitCells) counts the backslashes before a pipe and keeps it in the cell only when they are odd, so
 * a pipe after an even run (none, or the two of a code type such as `a\\|[x](u)`) gets one more; an odd run is already
 * escaped (mdText escapes every backslash and pipe, so there the run is always odd). Display only: marked turns `\|`
 * back into `|` after splitting, so a code type with an odd run before a pipe shows one backslash fewer (it never splits).
 */
export function mdCell(s: string, code = false): string {
  // The lookbehind starts a match only at the beginning of a backslash run: without it a long run with no pipe after it
  // is scanned again from each of its backslashes (quadratic; a 20,000-backslash SQLite column name took over a second).
  return (code ? mdCode(s) : mdText(s)).replace(/(?<!\\)(\\*)\|/g, (m, run: string) => (run.length % 2 ? m : `${run}\\|`));
}

/** A fenced code block: the fence is longer than any backtick run in the content, so a line of backticks cannot end it. */
export function mdFence(lang: string, content: string): string {
  const fence = "`".repeat(Math.max(3, longestBacktickRun(content) + 1));
  return `${fence}${lang}\n${content}\n${fence}`;
}

// ---- object and column summaries: the hover and the completion details pane show the same text ----

/** `schema.name` · *kind · note · N columns* (the note: enum, domain, extension · pg_trgm, materialized view …). `fields`: its columns are a type's fields (engines.ts, `hasFields`). */
export function objectHeader(o: Pick<SnapObject, "schema" | "name" | "kind" | "columns" | "note">, fields = false): string {
  const n = o.columns?.length ?? 0;
  const what = fields ? "field" : "column", count = n ? ` · ${n} ${what}${n === 1 ? "" : "s"}` : "";
  const note = o.note ? ` · ${mdText(o.note)}` : "";
  return `**${mdText(`${o.schema}.${o.name}`)}** · *${mdText(o.kind)}${note}${count}*`;
}

/**
 * A description (Phase 1 item 7) as one italic paragraph: the server's free text, so it is escaped like a name and kept
 * on one line; it starts with `*`, so a description that begins with `#`, `-` or `1.` cannot become a heading or a list.
 */
export function commentLine(comment: string | null | undefined): string[] {
  const text = comment?.trim();
  return text ? [`*${mdText(text)}*`] : [];
}

/** In place of the details of a large schema's object that could not be read (store/objectDetails.ts). */
export function notRead(error: string): string {
  return `*Its columns and parameters could not be read: ${mdText(error.split(/[\r\n]/, 1)[0].slice(0, 200))}*`;
}

/** What else the snapshot knows about an object: an enum's values, a domain's base type, a table's indexes (Phase 1 item 7). */
export function objectExtras(o: Pick<SnapObject, "kind" | "note" | "members" | "returnType" | "indexes">): string[] {
  const lines: string[] = [];
  if (o.kind === "type" && o.note === "enum" && o.members?.length) {
    const shown = o.members.slice(0, 30).map((m) => mdCode(`'${m}'`)).join(", ");
    lines.push(`values ${shown}${o.members.length > 30 ? ` *…and ${o.members.length - 30} more*` : ""}`);
  }
  if (o.kind === "type" && o.note === "domain" && o.returnType) lines.push(`over ${mdCode(o.returnType)}`);
  if (o.indexes?.length) lines.push(indexesLine(o.indexes));
  return lines;
}

/** indexes: primary key `pk_orders` (order_id) · unique `ix_code` (code) · `ix_status` (status) — the first ten. */
export function indexesLine(indexes: readonly IndexInfo[], max = 10): string {
  const shown = indexes.slice(0, max).map((i) => {
    const what = i.isPrimary ? "primary key " : i.isUnique ? "unique " : "";
    return `${what}${mdCode(i.name)} (${mdText(i.columns.join(", "))})`;
  });
  return `indexes: ${shown.join(" · ")}${indexes.length > max ? ` *…and ${indexes.length - max} more*` : ""}`;
}

/** One parameter as a line of the signature block: `@top int = 10 OUTPUT` (the default as written when known). */
export function paramText(p: Pick<SnapParam, "name" | "type" | "output" | "hasDefault" | "default">): string {
  const def = p.hasDefault ? ` = ${p.default ? oneLine(p.default) : "default"}` : "";
  return `${oneLine(p.name)} ${oneLine(p.type)}${def}${p.output ? " OUTPUT" : ""}`;
}

/**
 * A table's columns as a markdown table (first `max`), plus a "…and N more" line. Styled by `.markdown-hover table` /
 * `.suggest-details table` in tokens.css: the name column in mono (a key column bold and tinted), the type as code,
 * nullable cells italic and muted so a required column reads at a glance. A table whose columns have a part in its key
 * (Cassandra) says that part instead: any other column may be without a value. `fields`: they are a type's fields.
 */
export function columnsTable(columns: readonly SnapColumn[], max = 25, fields = false): string[] {
  if (!columns.length) return [];
  const keyed = columns.some((c) => keyRoleText(c)), what = fields ? "Field" : "Column";
  // A Description column only when one of the shown columns has a description (Phase 1 item 7), each cut to one short line.
  const described = columns.slice(0, max).some((c) => c.comment?.trim());
  const shown = columns.slice(0, max).map((c) => {
    const name = c.pk ? `**🔑 ${mdCell(c.name)}**` : mdCell(c.name);
    const flags = keyed ? keyRoleText(c) ?? "" : [c.nullable ? "*null*" : "not null", c.identity ? "identity" : "", c.computed ? "computed" : ""].filter(Boolean).join(" · ");
    const text = c.comment?.trim() ?? "";
    const desc = described ? ` ${mdCell(text.length > 80 ? `${text.slice(0, 79)}…` : text)} |` : "";
    return `| ${name} | ${mdCell(c.type, true)} | ${flags} |${desc}`;
  });
  const head = `| ${what} | Type | ${keyed ? "Key" : "Nullability"} |${described ? " Description |" : ""}\n|:---|:---|:---|${described ? ":---|" : ""}`;
  const out = [`${head}\n${shown.join("\n")}`];
  if (columns.length > max) out.push(`*…and ${columns.length - max} more ${what.toLowerCase()}s*`);
  return out;
}

/**
 * One column: its qualified name, then a one-row columnsTable (the same coloured name, type and nullability cells as a
 * table's hover; a key column bold with 🔑), the row it references (a foreign key), its default and its description
 * (in full, below the table, rather than cut to a table cell).
 */
export function columnLines(qualified: string, c: SnapColumn, references?: string): string[] {
  const lines = [`**${mdText(qualified)}** · *column*`, ...columnsTable([{ ...c, comment: undefined }])];
  if (references) lines.push(`references ${mdCode(references)}`);
  if (c.default) lines.push(`default ${mdCode(c.default)}`);
  lines.push(...commentLine(c.comment));
  return lines;
}

// ---- plain text for a screen reader

/** Whether `line` is a table's separator row (`|:---|:---|`). */
function separatorRow(line: string): boolean {
  if (!line.startsWith("|")) return false;
  for (let i = 0; i < line.length; i++) if (!"|:- ".includes(line[i])) return false;
  return line.includes("---");
}

/** A table row's cells: split on the pipes no backslash escapes (an odd run before it), the outer ones dropped. */
function cells(line: string): string[] {
  const out: string[] = [];
  let cell = "";
  let slashes = 0;
  for (const ch of line) {
    if (ch === "|" && slashes % 2 === 0) { out.push(cell); cell = ""; slashes = 0; continue; }
    slashes = ch === "\\" ? slashes + 1 : 0;
    cell += ch;
  }
  out.push(cell);
  return out.slice(1, -1);
}

/** Text outside code fences without its marks: emphasis and code marks dropped, a backslash escape read as its character. */
function unmark(s: string): string {
  let out = "";
  for (let i = 0; i < s.length; i++) {
    const ch = s[i];
    if (ch === "\\" && i + 1 < s.length) { out += s[++i]; continue; }
    if (ch === "*" || ch === "`") continue;
    out += ch;
  }
  return out.replace(/🔑\s*/gu, "key ").trim();
}

/**
 * The markdown these helpers build (objectHeader, columnsTable, columnLines, mdFence …) as plain text: a table's rows as
 * lines of comma-separated cells (its header row left out), no emphasis or code marks, escapes read as their characters,
 * a code block's lines as they are. For a screen reader, which reads an item's documentation in the suggest list's label
 * (Monaco's getAriaLabel), where the marks and pipes were read aloud (OPEN-ITEMS 2026-12-08 (2)).
 */
export function plainText(md: string): string {
  const lines = md.split("\n");
  const out: string[] = [];
  let fence = "";
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    const trimmed = line.trim();
    if (fence) {
      if (trimmed === fence) fence = "";
      else out.push(line);
      continue;
    }
    if (trimmed.startsWith("```")) {
      let n = 0;
      while (trimmed[n] === "`") n++;
      fence = "`".repeat(n);
      continue;
    }
    if (!trimmed || separatorRow(trimmed)) continue;
    if (trimmed.startsWith("|")) {
      if (separatorRow(lines[i + 1]?.trim() ?? "")) continue; // the header row
      const text = cells(trimmed).map(unmark).filter(Boolean).join(", ");
      if (text) out.push(text);
      continue;
    }
    const text = unmark(trimmed);
    if (text) out.push(text);
  }
  return out.join("\n");
}
