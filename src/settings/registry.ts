// Every user preference shown in Settings, declared once (settings redesign 2026-10-30): the page draws its rows from
// here, search reads the labels, descriptions and keywords, and "modified" / reset compare with defaultSettings. No
// React and no app imports beyond the settings store, the pure Explorer layout rules and the window chrome rule.
import { defaultSettings, settingLimits, type Settings } from "../store/settings";
import { modeOf } from "../explorer/layoutState";
import { engineNames, ENGINES, ENGINES_BY_PLACE } from "../engines";
import type { Engine } from "../ipc/contract";
import { FONT_WEIGHT_LABELS, FONT_WEIGHTS, GRID_DENSITIES, GRID_DENSITY_LABELS } from "../theme/fonts";
import { FALLBACK_FONT_LABEL, fontKeyInUse, missingFontWarning, SMALL_TEXT_NOTE, SMALL_TEXT_PX } from "./fontSettings";
import { titleBarAtStart, titleBarDescription, titleBarUnavailable } from "../app/windowChrome";

export type PageId = "appearance" | "editor" | "formatting" | "execution" | "tabs" | "explorer" | "keyboard" | "about";

export interface Page {
  id: PageId;
  title: string;
  /** Words that find the page itself in search ("version" finds About). */
  keywords?: string[];
}

export const pages: Page[] = [
  { id: "appearance", title: "Appearance", keywords: ["theme", "dark", "light", "accessibility", "screen reader", "font", "typeface"] },
  { id: "editor", title: "Editor", keywords: ["intellisense", "completion"] },
  { id: "formatting", title: "Formatting", keywords: ["format", "style"] },
  { id: "execution", title: "Query execution", keywords: ["run", "results"] },
  { id: "tabs", title: "Tabs & recovery", keywords: ["autosave", "restore"] },
  { id: "explorer", title: "Object Explorer", keywords: ["tree", "servers", "connections"] },
  { id: "keyboard", title: "Keyboard shortcuts", keywords: ["keys", "keybindings", "hotkeys", "shortcut"] },
  { id: "about", title: "About", keywords: ["version", "update", "updates", "license", "credit", "made by", "platform"] },
];

/**
 * A row's control. `explorerMode`, `appTheme`, `syntaxTheme`, `readability`, `fontFamily` and `lineSpacing` are custom
 * rows drawn by the page itself.
 */
export type Control =
  | { kind: "appTheme" }
  | { kind: "readability" }
  | { kind: "fontFamily"; surface: "editor" | "grid" }
  | { kind: "lineSpacing" }
  | { kind: "switch" }
  | { kind: "segmented"; options: { value: string; label: string }[] }
  | { kind: "number"; min: number; max: number; unit: string; width?: number }
  | { kind: "explorerMode" }
  | { kind: "syntaxTheme" }
  | { kind: "text"; placeholder: string; maxLength: number; width?: number };

export interface SettingDef {
  /** A Settings key, or a custom id whose value lives in `keys` (Readability sets other rows' keys, so it has none). */
  id: keyof Settings | "explorerMode" | "readability";
  /** The stored keys this row reads and resets. */
  keys: (keyof Settings)[];
  page: PageId;
  group: string;
  label: string;
  /** Read before the label by screen readers only, where the page has two rows of one label ("Results grid" Font size). */
  context?: string;
  description: string;
  control: Control;
  /** Set when the setting does something on one engine only; `other` says what to do on the rest. */
  engine?: { only: Engine; other: string };
  keywords?: string[];
  /** Why the row can't be changed right now (it depends on another row), or null. */
  disabledWhy?: (s: Settings) => string | null;
  /** A note for a value that carries a risk, or null. */
  warning?: (s: Settings) => string | null;
  /** A button under the warning that fixes it ("Use Cascadia Mono"). */
  warningFix?: { label: string; patch: Partial<Settings> };
  /** A neutral note that depends on the value, or null. */
  note?: (s: Settings) => string | null;
  /** Live checklist summarizing what the chosen mode enables or skips (returns stable array references for useShallow). */
  checklist?: (s: Settings) => readonly { checked: boolean; text: string }[] | null;
}

const PROD_CHECKLIST_STRICT = [
  { checked: true, text: "First query on each Prod database (once per launch)" },
  { checked: true, text: "Destructive SQL (DROP, TRUNCATE, ALTER, DELETE or UPDATE without WHERE)" },
  { checked: true, text: "Grid edits and data imports" },
] as const;

const PROD_CHECKLIST_RISKY = [
  { checked: true, text: "Destructive SQL (DROP, TRUNCATE, ALTER, DELETE or UPDATE without WHERE)" },
  { checked: true, text: "Grid edits and data imports" },
  { checked: false, text: "First query on a Prod database — SELECT runs without asking" },
] as const;

const FONT_KEYWORDS = ["font", "typeface", "readable", "hard to read", "small text", "blurry", "dyslexia", "monospace", "consolas", "cascadia", "jetbrains"];
const WEIGHT_OPTIONS = FONT_WEIGHTS.map((w) => ({ value: w, label: FONT_WEIGHT_LABELS[w] }));

/** Engines whose Plan ▾ has Explain analyze… (an actual plan with timings), named in the SQL Server-only rows. */
const EXPLAIN_ANALYZE = engineNames(ENGINES_BY_PLACE.filter((e) => ENGINES[e].actualPlan === "explainAnalyze"));
/** Engines whose actual plan reports reads: PostgreSQL's buffers, Oracle's buffer gets and disk reads (DuckDB's has none). */
const PLAN_READS = engineNames(["pg", "oracle"]);

export const settingDefs: SettingDef[] = [
  // Appearance
  {
    id: "theme", keys: ["theme", "darkTheme", "lightTheme"], page: "appearance", group: "Theme", label: "Color theme",
    description: "Pick one theme, or Match system to use a dark and a light theme as your operating system switches. Each theme says when it suits.",
    control: { kind: "appTheme" },
    keywords: ["dark", "light", "colour", "color", "appearance", "match system", "cortado", "fathom", "inkwell", "damson", "juniper", "floe", "vellum", "eye", "comfort"],
  },
  {
    id: "syntaxColors", keys: ["syntaxColors"], page: "appearance", group: "Theme", label: "Syntax colors",
    description: "How SQL is colored in the editor. Default uses the color theme's own colors; the others keep their colors on every theme.",
    control: { kind: "syntaxTheme" },
    keywords: ["syntax", "highlighting", "colour", "color", "editor", "dark", "light", "color blind", "colour blind", "deuteranopia", "protanopia", "neon", "forest", "ember", "ocean", "standard"],
  },
  {
    id: "italicComments", keys: ["italicComments"], page: "appearance", group: "Theme", label: "Italic comments",
    description: "Draws SQL comments in italics. Turn off if slanted text is harder to read (astigmatism, dyslexia).",
    control: { kind: "switch" },
    keywords: ["italic", "comments", "slanted", "astigmatism", "dyslexia", "accessibility"],
  },
  {
    id: "reducedDecorations", keys: ["reducedDecorations"], page: "appearance", group: "Display", label: "Reduce visual effects",
    description: "Turns off the minimap, line and occurrence highlights, sticky scroll and animations. Helps over remote desktop, in VMs and on slow GPUs.",
    control: { kind: "switch" }, keywords: ["performance", "gpu", "rdp", "animation", "decorations", "webkitgtk"],
  },
  {
    id: "uiScale", keys: ["uiScale"], page: "appearance", group: "Display", label: "Interface scale",
    description: "Makes all of Querithm larger or smaller: menus, the results grid and the editor. Ctrl+= and Ctrl+- change it in steps of 10 %, Ctrl+0 goes back to 100 %.",
    control: { kind: "number", ...settingLimits.uiScale, unit: "%" }, keywords: ["zoom", "scale", "text size", "font", "bigger", "smaller", "magnify", "accessibility", "low vision"],
    // The layout is laid out for windows of at least 960 × 560; scaled up, the window needs as much more room.
    note: (s) => (s.uiScale > 100 ? `At ${s.uiScale} % the layout has the room of the smallest window (960 × 560) only in a window of at least ${Math.round(9.6 * s.uiScale)} × ${Math.round(5.6 * s.uiScale)}.` : null),
  },
  {
    // Two-row top bar plan S3/S4 (§3.2): the window is built with it at the next start (windowChrome.ts, chrome.rs).
    id: "titleBar", keys: ["titleBar"], page: "appearance", group: "Window", label: "Title bar",
    description: titleBarDescription(),
    control: { kind: "segmented", options: [{ value: "app", label: "Querithm (two rows)" }, { value: "system", label: "System" }] },
    keywords: ["title bar", "titlebar", "window", "frame", "decorations", "two rows", "toolbar", "native", "system", "layout", "minimize", "maximize", "snap", "window buttons"],
    disabledWhy: () => titleBarUnavailable(),
    // Applied at start only: the window and the layout agree for the whole run.
    note: (s) => {
      if (titleBarUnavailable()) return null;
      const at = titleBarAtStart();
      return at && s.titleBar !== at ? "Restart Querithm to see this change." : null;
    },
  },
  // Appearance › Readability, Editor font, Results grid font (ARCHITECTURE §12 "Fonts").
  {
    id: "readability", keys: [], page: "appearance", group: "Readability", label: "Text size",
    description: "Sets the editor and results grid sizes, line spacing and grid density together. Fonts and weight stay as they are. The preview shows the result.",
    control: { kind: "readability" },
    keywords: ["font", "typeface", "readable", "hard to read", "small text", "blurry", "dyslexia", "line height", "line spacing", "row height", "density", "compact", "comfortable", "large", "preset", "bigger", "smaller", "low vision"],
    note: (s) => (s.uiScale !== 100 ? `At ${s.uiScale} % interface scale the editor shows ${Math.round((s.editorFontSize * s.uiScale) / 100)} px text and the results grid ${Math.round((s.gridFontSize * s.uiScale) / 100)} px.` : null),
  },
  {
    id: "editorFontFamily", keys: ["editorFontFamily", "editorFontCustom"], page: "appearance", group: "Editor font", label: "Font", context: "Editor",
    description: "The font of the SQL editor. Cascadia Mono and JetBrains Mono come with Querithm; Other installed font uses one on this computer.",
    control: { kind: "fontFamily", surface: "editor" },
    keywords: FONT_KEYWORDS,
    warning: (s) => missingFontWarning(s, "editor"),
    warningFix: { label: `Use ${FALLBACK_FONT_LABEL}`, patch: { editorFontFamily: "cascadia-mono" } },
  },
  {
    id: "editorFontSize", keys: ["editorFontSize"], page: "appearance", group: "Editor font", label: "Font size",
    description: "Text in the SQL editor. The results grid has its own size below.",
    control: { kind: "number", ...settingLimits.editorFontSize, unit: "px" }, keywords: ["font", "zoom", "text size", "small text", "hard to read", "readable"],
    note: (s) => (s.editorFontSize < SMALL_TEXT_PX ? SMALL_TEXT_NOTE : null),
  },
  {
    id: "editorLineHeight", keys: ["editorLineHeight"], page: "appearance", group: "Editor font", label: "Line spacing",
    description: "Room between lines in the editor: Tight 150 %, Normal 160 % or Relaxed 170 % of the font size.",
    control: { kind: "lineSpacing" }, keywords: ["line height", "line spacing", "leading", "readable", "hard to read", "dyslexia", "font"],
  },
  {
    id: "editorFontWeight", keys: ["editorFontWeight"], page: "appearance", group: "Editor font", label: "Weight", context: "Editor font",
    description: "Medium makes thin text easier to read at small sizes, mostly at 100 % display scale.",
    control: { kind: "segmented", options: WEIGHT_OPTIONS }, keywords: ["weight", "bold", "thin", "blurry", "font", "readable"],
  },
  {
    id: "gridFontFamily", keys: ["gridFontFamily", "gridFontCustom"], page: "appearance", group: "Results grid font", label: "Font", context: "Results grid",
    description: "The font of the results grid. It must be a monospace font, whose letters all have the same width.",
    control: { kind: "fontFamily", surface: "grid" },
    keywords: [...FONT_KEYWORDS, "results", "grid", "table", "use the editor font"],
    disabledWhy: (s) => (s.gridFontFamily === "editor" ? "Follows the editor font." : null),
    warning: (s) => missingFontWarning(s, "grid"),
    warningFix: { label: `Use ${FALLBACK_FONT_LABEL}`, patch: { gridFontFamily: "cascadia-mono" } },
  },
  {
    id: "gridFontSize", keys: ["gridFontSize"], page: "appearance", group: "Results grid font", label: "Font size", context: "Results grid",
    description: "Text in the results grid.",
    control: { kind: "number", ...settingLimits.gridFontSize, unit: "px" }, keywords: ["font", "zoom", "text size", "small text", "hard to read", "readable", "results", "grid", "table"],
    note: (s) => (s.gridFontSize < SMALL_TEXT_PX ? SMALL_TEXT_NOTE : null),
  },
  {
    id: "gridRowDensity", keys: ["gridRowDensity"], page: "appearance", group: "Results grid font", label: "Density", context: "Results grid",
    description: "Compact makes rows shorter and columns narrower, with less room around values and column names; a name is still shown whole. The sort arrow then shows over the end of the name when you point at the header or the column is sorted.",
    control: { kind: "segmented", options: GRID_DENSITIES.map((d) => ({ value: d, label: GRID_DENSITY_LABELS[d] })) },
    keywords: ["row height", "column width", "density", "compact", "comfortable", "spacing", "padding", "narrow", "results", "grid", "table", "readable"],
  },
  {
    id: "gridFontWeight", keys: ["gridFontWeight"], page: "appearance", group: "Results grid font", label: "Weight", context: "Results grid font",
    description: "Medium makes thin text easier to read at small sizes, mostly at 100 % display scale.",
    control: { kind: "segmented", options: WEIGHT_OPTIONS }, keywords: ["weight", "bold", "thin", "blurry", "font", "results", "grid", "readable"],
  },
  {
    id: "announceBackground", keys: ["announceBackground"], page: "appearance", group: "Accessibility", label: "Announce background events",
    description: "Screen readers hear when a query finishes, a server drops or a transaction is left open on a tab you are not looking at.",
    control: { kind: "switch" }, keywords: ["screen reader", "accessibility", "nvda", "voiceover", "orca"],
  },
  // Editor (Font size is under Appearance › Editor font)
  {
    id: "wordWrap", keys: ["wordWrap"], page: "editor", group: "Text", label: "Wrap long lines",
    description: "Long lines wrap at the edge of the editor instead of scrolling sideways.",
    control: { kind: "switch" }, keywords: ["word wrap"],
  },
  {
    id: "minimap", keys: ["minimap"], page: "editor", group: "Text", label: "Show minimap",
    description: "A zoomed-out overview of the script at the right edge of the editor.",
    control: { kind: "switch" },
    disabledWhy: (s) => (s.reducedDecorations ? "Off while Reduce visual effects is on (Appearance)." : null),
  },
  {
    id: "selectionActions", keys: ["selectionActions"], page: "editor", group: "Text", label: "Show selection actions",
    description: "After you select text with the mouse, a small bar beside it offers Comment and Run selection with their shortcuts. Esc hides it. The Selection bar button in the status bar turns this on or off too.",
    control: { kind: "switch" }, keywords: ["selection", "bar", "toolbar", "comment", "run selection", "popup", "floating", "hint", "don't show again"],
  },
  {
    id: "tier2", keys: ["tier2"], page: "editor", group: "IntelliSense", label: "Deep completions",
    description: "Columns of CTEs, derived and temp tables, parameters and variables, worked out by the engine from the whole script.",
    control: { kind: "switch" }, keywords: ["intellisense", "autocomplete", "tier-2", "ast", "completion"],
  },
  {
    id: "suggestDetails", keys: ["suggestDetails"], page: "editor", group: "IntelliSense", label: "Show details beside suggestions",
    description: "The suggestion list shows the highlighted table's columns, types and keys, or a column's type, next to it. Ctrl+Space in the list turns this on or off.",
    control: { kind: "switch" }, keywords: ["intellisense", "autocomplete", "completion", "details", "columns", "documentation", "show more"],
  },
  {
    id: "suggestTable", keys: ["suggestTable"], page: "editor", group: "IntelliSense", label: "Show suggestions as a table",
    description: "Column and table suggestions line up their type, keys and size in coloured columns. Turn off for a plain list.",
    control: { kind: "switch" }, keywords: ["intellisense", "autocomplete", "completion", "colour", "color", "columns", "type", "table", "list"],
  },
  {
    id: "autoAlias", keys: ["autoAlias"], page: "editor", group: "IntelliSense", label: "Add an alias when completing a table",
    description: "Completing a table after FROM or JOIN adds a short alias, as in Orders ord.",
    control: { kind: "switch" }, keywords: ["intellisense", "autocomplete", "alias", "completion"],
  },
  {
    id: "aliasMask", keys: ["aliasMask"], page: "editor", group: "IntelliSense", label: "Alias pattern",
    description: "Leave empty for the automatic alias. {initials} is the first letter of each word, {name} the whole name, {first:3} its first letters, {auto} the automatic alias; other text stays as typed, as in t_{initials}. A pattern that does not give a valid name falls back to the automatic alias.",
    control: { kind: "text", placeholder: "automatic", maxLength: 40, width: 160 }, keywords: ["alias", "mask", "pattern", "template", "completion"],
    disabledWhy: (s) => (s.autoAlias ? null : "Off while Add an alias when completing a table is off."),
  },
  {
    id: "foreignColumns", keys: ["foreignColumns"], page: "editor", group: "IntelliSense", label: "Offer columns of tables not in the query",
    description: "In a SELECT list, two letters of a column's name also list columns of other tables. Accepting one adds its FROM, or the JOIN that links its table to the query.",
    control: { kind: "switch" }, keywords: ["intellisense", "autocomplete", "completion", "column", "from", "join", "table"],
  },
  {
    id: "postfixCompletion", keys: ["postfixCompletion"], page: "editor", group: "IntelliSense", label: "Postfix completion",
    description: "After a column, a variable or a call, type a dot and a word to wrap it: Total.sum gives SUM(Total), Status.isnull gives Status IS NULL. After a table's name that starts a statement: dbo.Orders.select.",
    control: { kind: "switch" }, keywords: ["intellisense", "autocomplete", "completion", "postfix", "wrap", "dot", "template"],
  },
  {
    id: "checkNames", keys: ["checkNames"], page: "editor", group: "IntelliSense", label: "Check names while typing",
    description: "Marks a table, column or alias the cached schema does not have, a column two tables share, and a column missing from GROUP BY. Press Ctrl+. on a mark for the fixes. Nothing is marked while the schema is being read.",
    control: { kind: "switch" }, keywords: ["diagnostics", "warnings", "squiggle", "unknown column", "ambiguous", "group by", "quick fix", "lint", "errors"],
  },
  {
    id: "commentInlineBlock", keys: ["commentInlineBlock"], page: "editor", group: "Commenting", label: "Block-comment inline selections",
    description: "Pressing Ctrl+/ on a partial selection within one line wraps or unwraps it with /* ... */ instead of commenting the whole line.",
    control: { kind: "switch" }, keywords: ["comment", "block", "inline", "ctrl+/"],
  },
  {
    id: "commentAdvanceCursor", keys: ["commentAdvanceCursor"], page: "editor", group: "Commenting", label: "Advance cursor after line comment",
    description: "Moves the cursor down to the next line after commenting or uncommenting a single line with no selection.",
    control: { kind: "switch" }, keywords: ["comment", "cursor", "next line", "ctrl+/"],
  },
  {
    id: "commentPlacement", keys: ["commentPlacement"], page: "editor", group: "Commenting", label: "Line comment placement",
    description: "Places -- aligned to the selection's common indent, or flush at column 1.",
    control: { kind: "segmented", options: [{ value: "indent", label: "At indent" }, { value: "column1", label: "Column 1" }] },
    keywords: ["comment", "indent", "column", "align"],
  },
  {
    id: "commentSkipBlankLines", keys: ["commentSkipBlankLines"], page: "editor", group: "Commenting", label: "Skip blank lines when commenting",
    description: "Leaves empty lines untouched when commenting a multi-line selection.",
    control: { kind: "switch" }, keywords: ["comment", "blank", "empty lines"],
  },
  {
    id: "mysqlLineCommentStyle", keys: ["mysqlLineCommentStyle"], page: "editor", group: "Commenting", label: "MySQL line comment prefix",
    description: "Prefix inserted when line-commenting in MySQL / MariaDB. Uncommenting always recognizes both -- and #.",
    control: { kind: "segmented", options: [{ value: "-- ", label: "-- " }, { value: "# ", label: "# " }] },
    keywords: ["comment", "mysql", "mariadb", "hash", "#"],
    engine: { only: "mySql", other: "The other engines always use -- for line comments." },
  },
  // Formatting
  {
    id: "keywordCase", keys: ["keywordCase"], page: "formatting", group: "Keywords", label: "Keyword case",
    description: "Used by Format document, by completions and while typing.",
    control: { kind: "segmented", options: [{ value: "upper", label: "UPPER" }, { value: "lower", label: "lower" }, { value: "preserve", label: "Preserve" }] },
    keywords: ["uppercase", "lowercase", "capital"],
    note: (s) => (s.keywordCase === "preserve" ? "SQL Server: Format document writes keywords in Pascal case (Select). The other engines keep them as typed." : null),
  },
  {
    id: "keywordCaseOnType", keys: ["keywordCaseOnType"], page: "formatting", group: "Keywords", label: "Change keyword case as I type",
    description: "Reserved words take the keyword case as soon as you finish typing them.",
    control: { kind: "switch" },
    disabledWhy: (s) => (s.keywordCase === "preserve" ? "Nothing to change while Keyword case is Preserve." : null),
  },
  {
    id: "indentSize", keys: ["indentSize"], page: "formatting", group: "Layout", label: "Indent",
    description: "Spaces per level in Format document.",
    control: { kind: "number", ...settingLimits.indentSize, unit: "spaces" }, keywords: ["tab", "spaces", "indentation"],
  },
  {
    id: "leadingCommas", keys: ["leadingCommas"], page: "formatting", group: "Layout", label: "Commas at line start",
    description: "Format document puts each comma at the start of the next line.",
    control: { kind: "switch" }, engine: { only: "mssql", other: "On the other engines, Format document keeps commas at the end of the line." },
  },
  {
    id: "newlineBeforeJoin", keys: ["newlineBeforeJoin"], page: "formatting", group: "Layout", label: "JOIN on its own line",
    description: "Format document starts every JOIN on a new line.",
    control: { kind: "switch" }, engine: { only: "mssql", other: "On the other engines, Format document decides JOIN line breaks itself." },
  },
  // Query execution (the row limit is set from the top bar: see `elsewhere` below)
  {
    id: "resultLayout", keys: ["resultLayout"], page: "execution", group: "Results", label: "Several result sets",
    description: "How a run that returns more than one result set is laid out, unless a tab chose its own in the Results tools.",
    control: { kind: "segmented", options: [{ value: "tabs", label: "Tabs" }, { value: "stacked", label: "Stacked (SSMS)" }, { value: "side", label: "Side by side" }] },
    keywords: ["multiple result sets", "layout", "ssms", "stacked", "side by side", "tabs", "grid"],
  },
  {
    id: "exportFormulaGuard", keys: ["exportFormulaGuard"], page: "execution", group: "Results", label: "Protect exports against formulas",
    description: "CSV and TSV: puts ' before text that starts with =, +, - or @, so a spreadsheet does not run it as a formula. The ' stays in the file. Numbers stay as they are.",
    control: { kind: "switch" }, keywords: ["export", "csv", "tsv", "excel", "spreadsheet", "formula", "injection", "apostrophe"],
  },
  {
    id: "prodConfirmations", keys: ["prodConfirmations"], page: "execution", group: "Production safety", label: "Production confirmations",
    description: "Applies only to connections whose environment is set to Prod.",
    control: {
      kind: "segmented",
      options: [
        { value: "strict", label: "Strict" },
        { value: "risky", label: "Risky only" },
        { value: "off", label: "Off" },
      ],
    },
    keywords: ["production", "prod", "warning", "confirm", "guard", "destructive", "safety", "drop", "delete", "strict", "risky", "first run", "select", "popup", "prompt"],
    checklist: (s) =>
      s.prodConfirmations === "strict" ? PROD_CHECKLIST_STRICT : s.prodConfirmations === "risky" ? PROD_CHECKLIST_RISKY : null,
    warning: (s) =>
      s.prodConfirmations === "off"
        ? "No confirmations on production. Queries, destructive statements, grid edits and imports run immediately — a mistake there cannot be undone."
        : null,
  },
  {
    id: "statisticsTime", keys: ["statisticsTime"], page: "execution", group: "Server statistics", label: "Server CPU and elapsed time",
    description: "Runs SET STATISTICS TIME ON, so the status bar and Messages show the time the server spent.",
    control: { kind: "switch" }, engine: { only: "mssql", other: `${EXPLAIN_ANALYZE}: use Plan ▸ Explain analyze… for server timings.` },
    keywords: ["set statistics time", "timing", "cpu"],
  },
  {
    id: "statisticsIo", keys: ["statisticsIo"], page: "execution", group: "Server statistics", label: "Reads per table",
    description: "Runs SET STATISTICS IO ON, so Messages show logical and physical reads for every table.",
    control: { kind: "switch" }, engine: { only: "mssql", other: `${PLAN_READS}: use Plan ▸ Explain analyze… for reads.` },
    keywords: ["set statistics io", "reads", "logical reads"],
  },
  {
    id: "notebookStopOnError", keys: ["notebookStopOnError"], page: "execution", group: "Notebooks", label: "Run all stops at the first failing cell",
    description: "Cells after a cell that failed are not run. Turn off to run every cell; a cancelled cell always stops the run.",
    control: { kind: "switch" }, keywords: ["notebook", "sqlbook", "run all", "error"],
  },
  // Tabs & recovery
  {
    id: "autosave", keys: ["autosave"], page: "tabs", group: "Recovery", label: "Recover unsaved tabs after a restart",
    description: "Keeps a copy of every tab's text in Querithm's data folder. It never writes to your .sql files.",
    control: { kind: "switch" }, keywords: ["autosave", "backup", "crash"],
    warning: (s) => (s.autosave ? null : "Unsaved text is lost if Querithm or the computer stops unexpectedly."),
  },
  {
    id: "tabLayout", keys: ["tabLayout"], page: "tabs", group: "Tab names", label: "Tab layout",
    description: "Single line: the name, then the database (Query1 Sales). Numbered: the same, but untitled tabs keep their number (Query1, Query2). Two lines: the database and server under the name. Guard rail: two lines with PRD and STG written out.",
    control: {
      kind: "segmented",
      options: [{ value: "singleLine", label: "Single line" }, { value: "numbered", label: "Numbered" }, { value: "twoLine", label: "Two lines" }, { value: "guard", label: "Guard rail" }],
    },
    keywords: ["tab", "layout", "strip", "single line", "two lines", "compact", "numbered", "query1", "database", "server", "prd", "production", "height"],
    note: (s) => (s.tabLayout === "singleLine" || s.tabLayout === "numbered" ? "The server and the engine are in the tab's tooltip." : null),
  },
  {
    id: "autoTitle", keys: ["autoTitle"], page: "tabs", group: "Tab names", label: "Name untitled tabs from their first statement",
    description: "At the first run, Query3 takes a name such as SELECT Orders. A name you gave is never changed.",
    control: { kind: "switch" }, keywords: ["title", "rename"],
    disabledWhy: (s) => (s.tabLayout === "numbered" ? "The Numbered tab layout keeps every untitled tab's number." : null),
  },
  {
    id: "tabListGroupByConnection", keys: ["tabListGroupByConnection"], page: "tabs", group: "Tab names", label: "Group the open-tabs list by connection",
    description: "Ctrl+P lists tabs under their server and database.",
    control: { kind: "switch" }, keywords: ["ctrl+p", "tab list"],
  },
  // Object Explorer
  {
    id: "explorerMode", keys: ["explorerVisible", "explorerAutoHide"], page: "explorer", group: "Window", label: "Object Explorer window",
    description: "Auto hide keeps it as a tab at the left edge. Closed: Ctrl+B opens it again.",
    control: { kind: "explorerMode" }, keywords: ["dock", "auto hide", "pin", "sidebar"],
  },
  {
    id: "explorerHoverOpen", keys: ["explorerHoverOpen"], page: "explorer", group: "Window", label: "Open on mouse over",
    description: "The auto-hidden explorer slides out when the pointer rests on its side tab.",
    control: { kind: "switch" }, keywords: ["hover"],
    disabledWhy: (s) => (modeOf({ visible: s.explorerVisible, autoHide: s.explorerAutoHide }) === "autoHide" ? null : "Only used while the explorer auto hides."),
  },
  {
    id: "showGroups", keys: ["showGroups"], page: "explorer", group: "Servers", label: "Show groups",
    description: "Connections in a group sit under it in the Object Explorer and the Connect dialog; the others stay where they are.",
    control: { kind: "switch" }, keywords: ["group", "folder", "connection groups"],
  },
  {
    id: "explorerGroupByEnv", keys: ["explorerGroupByEnv"], page: "explorer", group: "Servers", label: "Group servers by environment",
    description: "Servers sit under environment rows, Local to Prod.",
    control: { kind: "switch" }, keywords: ["environment", "prod"],
  },
  {
    id: "explorerShowAll", keys: ["explorerShowAll"], page: "explorer", group: "Servers", label: "Show all saved connections",
    description: "Lists every saved connection, not only the servers in use.",
    control: { kind: "switch" }, keywords: ["profiles", "saved"],
  },
  // About (the rest of the page is drawn by the page itself)
  {
    id: "autoUpdateCheck", keys: ["autoUpdateCheck"], page: "about", group: "Updates", label: "Check for updates automatically",
    description: "At start and every 6 hours Querithm reads the public release list. Nothing about you or your data is sent.",
    control: { kind: "switch" }, keywords: ["update", "upgrade", "release"],
    warning: (s) => (s.autoUpdateCheck ? null : "You won't hear about fixes and security updates."),
  },
];

/**
 * Settings keys deliberately not shown as rows: keybindings has its own page; maxRows is set from the top bar's row-limit
 * button only (two-row top bar plan S1, owner 2026-12-21; `elsewhere` points there); the others are saved state rather than
 * preferences (custom group/profile order, per-database grouping, the Explorer window flags behind explorerMode, where the results panel is
 * docked, the diff dialogs' layout (their own toggle), the Connect dialog's recent profiles and its muted "name says prod" hints), or have no reader yet.
 */
export const notRows: (keyof Settings)[] = ["keybindings", "maxRows", "explorerSchemaGroups", "groupOrder", "profileOrder", "recentProfiles", "prodHintMuted", "formatOnSave", "panelDock", "diffLayout"];

/** A setting that lives outside Settings, found by Settings search so a search for it never comes back empty. */
export interface ElsewhereDef {
  id: string;
  label: string;
  description: string;
  keywords: string[];
  /** The button that takes the user there. */
  action: string;
}

export const elsewhere: ElsewhereDef[] = [
  {
    id: "rowLimit", label: "Row limit",
    description: "How many rows Querithm reads of each result set. It is set from the row-limit button in the toolbar, beside Run.",
    keywords: ["row limit", "rows fetched", "rows read", "max rows", "maximum rows", "unlimited", "no limit", "fetch", "50000", "result size"],
    action: "Open the row limit menu",
  },
];

/** The `elsewhere` entries whose label or keywords contain every word of the query (not the description: its everyday
 *  words, "run" or "toolbar", would list it for unrelated searches). */
export function searchElsewhere(query: string): ElsewhereDef[] {
  const words = norm(query).split(" ").filter(Boolean);
  if (!words.length) return [];
  return elsewhere.filter((d) => {
    const hay = norm([d.label, ...d.keywords].join(" "));
    return words.every((w) => hay.includes(w));
  });
}

export const defOf = (id: SettingDef["id"]) => settingDefs.find((d) => d.id === id)!;

/** Whether a row differs from its default. */
export function isModified(def: SettingDef, s: Settings): boolean {
  if (def.id === "explorerMode") return modeOf({ visible: s.explorerVisible, autoHide: s.explorerAutoHide }) !== modeOf({ visible: defaultSettings.explorerVisible, autoHide: defaultSettings.explorerAutoHide });
  return def.keys.some((k) => JSON.stringify(s[k]) !== JSON.stringify(defaultSettings[k]) && fontKeyInUse(s, k));
}

/** The default values of a row's keys (what Reset writes). */
export function defaultsOf(def: SettingDef): Partial<Settings> {
  return Object.fromEntries(def.keys.map((k) => [k, defaultSettings[k]])) as Partial<Settings>;
}

const norm = (t: string) => t.toLowerCase().replace(/\s+/g, " ").trim();

/** Rows whose label, description, group, engine note or keywords contain every word of the query. */
export function searchSettings(query: string): SettingDef[] {
  const words = norm(query).split(" ").filter(Boolean);
  if (!words.length) return [];
  return settingDefs.filter((d) => {
    const hay = norm([d.label, d.description, d.group, d.engine?.other ?? "", d.engine ? ENGINES[d.engine.only].shortLabel : "", ...(d.keywords ?? [])].join(" "));
    return words.every((w) => hay.includes(w));
  });
}

/** Pages found by their own title or keywords (About for "version", Keyboard shortcuts for "keys"). */
export function searchPages(query: string): Page[] {
  const q = norm(query);
  if (!q) return [];
  return pages.filter((p) => norm(p.title).includes(q) || (p.keywords ?? []).some((k) => k.includes(q) || q.includes(k)));
}
