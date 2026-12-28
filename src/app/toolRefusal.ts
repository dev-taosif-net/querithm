// The database tools: ER diagram, Import, Schema / Data compare and the Activity monitor. Row 2 of the top bar
// (DbTools.tsx, two-row top bar plan S5) and the Object Explorer's menus (explorer/menus.ts) ask the same question here,
// so a tool an engine lacks is greyed with the same reason in both places.
import { DIALECTS, engineTraits } from "../engines";
import type { Engine } from "../ipc/contract";
import { capabilityRefusal, type ServerConn } from "../store/connections";

export type DbTool = "erd" | "import" | "schemaCompare" | "dataCompare" | "monitor";

/** The tools an engine lacks whatever the server is, for a connection whose capabilities are not known. The providers' refusals say the same (DbTools.test.tsx compares). */
const LACKS: Partial<Record<Engine, Partial<Record<"import" | "schemaCompare" | "dataCompare", string>>>> = {
  duckDb: { schemaCompare: "Schema compare is not available for DuckDB yet.", dataCompare: "Data compare is not available for DuckDB yet." },
  clickHouse: {
    import: "Import into ClickHouse is not available yet.", schemaCompare: "Schema compare is not available for ClickHouse yet.",
    dataCompare: "Data compare is not available for ClickHouse yet.",
  },
  cassandra: {
    import: "Import into Cassandra is not available yet.", schemaCompare: "Schema compare is not available for Cassandra yet.",
    dataCompare: "Data compare is not available for Cassandra yet.",
  },
};

/**
 * Why the engine has no such tool, or undefined when it has it or that is not known yet. The sidecar's capabilities of
 * the connected server decide (SQLite, DuckDB and Cassandra: no activity monitor; DuckDB, ClickHouse and Cassandra: no
 * compare; ClickHouse and Cassandra: no import); the sidecar refuses a crafted call with the same reason. Before the server
 * reports them (not connected yet, an in-memory profile with no explorer session) the engine alone decides (`LACKS`, the
 * monitor by its trait). Every engine whose language is SQL (or CQL) has the ER diagram; one of commands has no tables to draw.
 */
export function engineToolRefusal(servers: Record<string, ServerConn>, profileId: string | undefined, engine: Engine | undefined, tool: DbTool): string | undefined {
  switch (tool) {
    case "erd": {
      const traits = engineTraits(engine);
      return DIALECTS[traits.dialect].commandLines ? `${traits.shortLabel} has no tables for an ER diagram` : undefined;
    }
    case "import":
    case "schemaCompare":
    case "dataCompare":
      return profileId && servers[profileId]?.caps ? capabilityRefusal(servers, profileId, tool) : engine && LACKS[engine]?.[tool];
    case "monitor": {
      const caps = profileId ? servers[profileId]?.caps?.monitor : undefined;
      if (caps) return caps.available ? undefined : (caps.reason ?? "Not available on this engine.");
      const traits = engineTraits(engine);
      return traits.monitor ? undefined : `${traits.shortLabel} has no activity monitor`;
    }
  }
}

/** What the top bar's tools act on: the active query tab's connection, else the one a new query opens on (lastBinding.ts). */
export interface ToolTarget {
  /** A query tab is in front (else the target, if any, is the last tab's binding). */
  hasTab: boolean;
  profileId?: string;
  database?: string;
  engine?: Engine;
  /** The profile's name, for the reasons. */
  name?: string;
  /** The user disconnected this server: nothing of it opens until they connect again. */
  disconnected: boolean;
  /** Its explorer connection failed and is not back. */
  lost: boolean;
}

/**
 * Why the tool cannot open on the target, or undefined. Schema and data compare open without a connection: both sides
 * are picked in their tab (as the palette's commands do).
 */
export function toolRefusal(t: ToolTarget, servers: Record<string, ServerConn>, tool: DbTool): string | undefined {
  const compare = tool === "schemaCompare" || tool === "dataCompare";
  if (!t.profileId) {
    if (compare) return undefined;
    return t.hasTab ? "Choose a connection for this tab first" : "Open a query or choose a connection first";
  }
  // The engine's own refusal first: it stays after a reconnect (a SQLite file picked again still has no monitor).
  const engine = engineToolRefusal(servers, t.profileId, t.engine, tool);
  if (engine) return engine;
  const name = t.name ?? "This server";
  if (t.disconnected) return `${name} is disconnected. Connect to it again first`;
  if (t.lost) return servers[t.profileId]?.repick ? `${name}'s file must be picked again first: Edit profile ▸ Re-pick file…` : `The connection to ${name} is lost. Reconnect first`;
  const noun = engineTraits(t.engine).databaseNoun;
  if (!t.database && (tool === "erd" || tool === "import")) return t.hasTab ? `Choose a ${noun} for this tab first` : `Open a query or choose a ${noun} first`;
  return undefined;
}
