// Engine marks for connection rows. Inline SVG so the app stays offline (no remote assets).
import type { Engine } from "../ipc/contract";
import { assertNever, DEFAULT_ENGINE, ENGINES, isEngine, type MarkEngine } from "../engines";

/** The name of the mark drawn for an engine this build does not know (a newer store, a dev-flag engine). */
export const UNKNOWN_ENGINE_NAME = "Unknown engine";

/**
 * The colours that fill most of each mark (the drawing's body; small highlights left out), and the unknown engine's
 * grey. `engineMarkColors.test.ts` keeps every pair of engines apart and every engine but SQL Server away from the
 * app's error and Production reds, by OKLab distance.
 */
export const ENGINE_MARK_COLORS: Record<Engine | "unknown", readonly string[]> = {
  mssql: ["#b8231f", "#e04a42"],
  pg: ["#336791"],
  sqlite: ["#5c8fc7"],
  mySql: ["#00758f", "#f29111"],
  duckDb: ["#c99400"],
  oracle: ["#6b5bd2"],
  // A violet, clearly apart from PostgreSQL's blue (CockroachDB runs on the PostgreSQL provider) and Oracle's indigo.
  cockroachDb: ["#8e44ad"],
  // A magenta, apart from SQL Server's red and from the error / Production reds.
  tiDb: ["#b83280"],
  clickHouse: ["#d0a600"],
  cassandra: ["#4d8b31"],
  unknown: ["#6b7280"],
};

/**
 * `mono`: drawn in currentColor (the Object Explorer's rows), so SQL Server's red mark does not read as Prod or as an
 * error; the cut lines take the row's surface (`--q-row-bg`, set by `.q-tree-row`). `decorative`: hidden from
 * assistive technology, where the engine is said elsewhere or not needed (tab strip). A named mark carries its name in
 * `aria-label` only: a `<title>` as well is read twice by some screen readers.
 */
export function EngineLogo({ engine, size = 14, mono = false, decorative = false }: { engine: MarkEngine | undefined; size?: number; mono?: boolean; decorative?: boolean }) {
  const cut = mono ? "var(--q-row-bg, var(--q-panel))" : "#fff";
  // No engine (no connection) shows the default engine's mark, as before engines had traits. A value this build does
  // not know draws a neutral mark under its own name, never another engine's.
  const shown: Engine | "unknown" = engine == null ? DEFAULT_ENGINE : isEngine(engine) ? engine : "unknown";
  const name = shown === "unknown" ? UNKNOWN_ENGINE_NAME : ENGINES[shown].label;
  const a11y = decorative ? { "aria-hidden": true as const } : { role: "img", "aria-label": name };
  const fill = (i = 0) => (mono ? "currentColor" : ENGINE_MARK_COLORS[shown][i]);
  switch (shown) {
    case "unknown":
      // A plain rounded square with a question mark: no engine's colour and no engine's shape.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="17" rx="3" fill={fill()} />
          <path d="M9.5 9.6a2.5 2.5 0 1 1 3.6 2.2c-.7.4-1.1.9-1.1 1.7v.6" fill="none" stroke={cut} strokeWidth="1.7" strokeLinecap="round" />
          <circle cx="12" cy="16.9" r="1.1" fill={cut} />
        </svg>
      );
    case "pg":
      // Our own mark (not PostgreSQL's elephant logo): a hexagon, for an engine built to be extended, holding the
      // stepped rows of an index.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <path d="M12 2.5l8.5 4.75v9.5L12 21.5l-8.5-4.75v-9.5z" fill={fill()} />
          <path d="M8 9h8M8 12h6M8 15h4" stroke={cut} strokeWidth="1.6" strokeLinecap="round" />
        </svg>
      );
    case "mssql":
      // SQL Server: red database stack.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <path d="M4 6v12c0 1.9 3.6 3.5 8 3.5s8-1.6 8-3.5V6" fill={fill()} />
          <path d="M4 10.4c0 1.9 3.6 3.5 8 3.5s8-1.6 8-3.5M4 14.6c0 1.9 3.6 3.5 8 3.5s8-1.6 8-3.5" fill="none" stroke={mono ? cut : "#ffb4ae"} strokeWidth={mono ? 1.2 : 1} />
          <ellipse cx="12" cy="6" rx="8" ry="3.5" fill={fill(1)} stroke={mono ? cut : undefined} strokeWidth={mono ? 1 : undefined} />
          {!mono && <ellipse cx="12" cy="6" rx="5" ry="1.8" fill="#f37a72" />}
        </svg>
      );
    case "sqlite":
      // Our own mark (not SQLite's logo): a database file, a page with a folded corner and a small cylinder on it.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <path d="M5 2.5h9.5L19 7v14.5H5z" fill={fill()} stroke={mono ? cut : undefined} strokeWidth={mono ? 1 : undefined} strokeLinejoin="round" />
          <path d="M14.5 2.5V7H19" fill={mono ? "none" : "#9cc0e6"} stroke={cut} strokeWidth="1" strokeLinejoin="round" />
          <path d="M8.5 12.2v4.6c0 .9 1.6 1.6 3.5 1.6s3.5-.7 3.5-1.6v-4.6" fill="none" stroke={cut} strokeWidth="1.2" />
          <ellipse cx="12" cy="12.2" rx="3.5" ry="1.5" fill="none" stroke={cut} strokeWidth="1.2" />
        </svg>
      );
    case "mySql":
      // Our own mark (not the MySQL or MariaDB logos): a server stack with a status light.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="7" rx="1.6" fill={fill()} />
          <rect x="3.5" y="13.5" width="17" height="7" rx="1.6" fill={fill(1)} />
          <circle cx="7.2" cy="7" r="1.1" fill={cut} />
          <circle cx="7.2" cy="17" r="1.1" fill={cut} />
          <path d="M11 7h6M11 17h6" stroke={cut} strokeWidth="1.2" strokeLinecap="round" />
        </svg>
      );
    case "duckDb":
      // Our own mark (not the DuckDB logo): the columns of an analytics file.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="17" rx="4" fill={fill()} />
          <path d="M8.5 16.5v-5M12 16.5v-9M15.5 16.5v-3" stroke={cut} strokeWidth="1.8" strokeLinecap="round" />
        </svg>
      );
    case "oracle":
      // Our own mark (not Oracle's logo): a schema of three linked tables.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="17" rx="2.5" fill={fill()} />
          <path d="M7 8h4M7 12h10M13 16h4M11 8v4M13 12v4" stroke={cut} strokeWidth="1.6" strokeLinecap="round" />
        </svg>
      );
    case "tiDb":
      // Our own mark (not TiDB's logo): stacked storage nodes of a distributed database, joined by one line.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="17" rx="3" fill={fill()} />
          <circle cx="8" cy="8.5" r="1.8" fill={cut} />
          <circle cx="16" cy="8.5" r="1.8" fill={cut} />
          <circle cx="12" cy="15.5" r="1.8" fill={cut} />
          <path d="M8 8.5h8M8 8.5l4 7M16 8.5l-4 7" stroke={cut} strokeWidth="1.2" strokeLinecap="round" />
        </svg>
      );
    case "clickHouse":
      // Our own mark (not ClickHouse's logo): column bars of a columnar store.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="17" rx="2.5" fill={fill()} />
          <path d="M8 7v10M11 7v10M14 7v10M17 10v4" stroke={cut} strokeWidth="1.6" strokeLinecap="round" />
        </svg>
      );
    case "cockroachDb":
      // Our own mark (not CockroachDB's logo): three linked nodes of a cluster.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <rect x="3.5" y="3.5" width="17" height="17" rx="4" fill={fill()} />
          <path d="M12 7.5L7.5 15.5h9z" fill="none" stroke={cut} strokeWidth="1.2" strokeLinejoin="round" />
          <circle cx="12" cy="7.5" r="1.7" fill={cut} />
          <circle cx="7.5" cy="15.5" r="1.7" fill={cut} />
          <circle cx="16.5" cy="15.5" r="1.7" fill={cut} />
        </svg>
      );
    case "cassandra":
      // Our own mark (not Cassandra's eye): the nodes of a ring, none of them the first.
      return (
        <svg width={size} height={size} viewBox="0 0 24 24" {...a11y} className="shrink-0">
          <circle cx="12" cy="12" r="9.5" fill={fill()} />
          <circle cx="12" cy="12" r="4.8" fill="none" stroke={cut} strokeWidth="1.2" />
          <circle cx="12" cy="7.2" r="1.7" fill={cut} />
          <circle cx="16.6" cy="10.5" r="1.7" fill={cut} />
          <circle cx="14.8" cy="15.9" r="1.7" fill={cut} />
          <circle cx="9.2" cy="15.9" r="1.7" fill={cut} />
          <circle cx="7.4" cy="10.5" r="1.7" fill={cut} />
        </svg>
      );
    default:
      return assertNever(shown);
  }
}
