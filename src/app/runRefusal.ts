// Why Begin transaction, Explain or an actual plan is off on a tab's server. The top bar greys the buttons with these
// reasons, and the same actions from the palette, a shortcut or a menu refuse with the same words (actions.ts), so
// neither sends a request the sidecar only rejects. The words are the sidecar's (session.capabilities), which refuses a
// crafted call itself.
import { actualPlanWithRun, engineTraits, ENGINE_LIST, ENGINES } from "../engines";
import type { Engine } from "../ipc/contract";
import { capabilityRefusal, useConnections, type ServerConn } from "../store/connections";
import { useProfiles } from "../store/profiles";
import { useTabs } from "../store/tabs";
import { toast } from "../store/ui";

type Servers = Record<string, ServerConn>;

/** Why the server holds no transactions (ClickHouse), or undefined when it does or that is not known yet. */
export const txRefusal = (servers: Servers, profileId: string | undefined): string | undefined => capabilityRefusal(servers, profileId, "transactions");

/**
 * SQL Server's plan capability is a permission in one database (SHOWPLAN), read where the server's own session is: for a
 * tab in another database only the server can say. Every other engine answers for the whole server.
 */
const PLAN_PERMISSION_PER_DATABASE: readonly Engine[] = ["mssql"];

/** Engines without any plan, estimated or actual, with the sidecar's own words: known before a server has said them. */
const NO_PLANS: Partial<Record<Engine, string>> = {
  cassandra: "Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in Messages to see what a query did.",
};

/** The same in a notebook, whose Tracing switch is in its own toolbar: it has no Messages. */
const NO_PLANS_IN_NOTEBOOK: Partial<Record<Engine, string>> = {
  cassandra: "Cassandra has no EXPLAIN, so there is no query plan to show. Turn on Tracing in the notebook's toolbar to see what a query did.",
};

/** What an engine with estimated plans only says of itself before its server has said why. */
export const estimatedPlanOnly = (engine: Engine) => `${engineTraits(engine).shortLabel} shows the estimated plan only`;

/** A notebook's cells have no plan of their own yet: Explain did nothing there, and said nothing. */
export const NO_NOTEBOOK_PLANS = "Plans work in a query tab, not yet in a notebook";

/** Why the tab gets no estimated or actual plan, or undefined when it does or that is not known yet. */
export function planRefusal(servers: Servers, engine: Engine | undefined, tab: { profileId?: string; database?: string; notebook?: boolean } | undefined, mode: "estimated" | "actual"): string | undefined {
  if (!engine || !tab?.profileId) return undefined;
  if (tab.notebook) return NO_PLANS_IN_NOTEBOOK[engine] ?? NO_NOTEBOOK_PLANS;
  const asked = servers[tab.profileId]?.database;
  const elsewhere = PLAN_PERMISSION_PER_DATABASE.includes(engine) && !!tab.database && tab.database.toLowerCase() !== asked?.toLowerCase();
  const told = elsewhere ? undefined : capabilityRefusal(servers, tab.profileId, mode === "estimated" ? "estimatedPlan" : "actualPlan");
  return told ?? NO_PLANS[engine] ?? (mode === "actual" && engineTraits(engine).actualPlan === "none" ? estimatedPlanOnly(engine) : undefined);
}

/** The engines whose runs can include the actual plan ("SQL Server only"). */
export const PER_RUN_PLAN_ONLY = `${ENGINE_LIST.filter(actualPlanWithRun).map((e) => ENGINES[e].shortLabel).join(", ")} only`;

/**
 * Include actual plan on every run (Ctrl+M, Plan ▾): turned on only where a run can bring one, else the reason is said.
 * Turning it off always works. A tab without a connection keeps the choice for the one it gets.
 */
export function toggleActualPlan(tabId: string) {
  const t = useTabs.getState().tabs[tabId];
  if (!t) return;
  const engine = useProfiles.getState().byId(t.profileId)?.engine;
  const perRun = !engine || actualPlanWithRun(engine);
  const why = t.actualPlan ? undefined : perRun ? planRefusal(useConnections.getState().servers, engine, t, "actual") : `Include actual plan on every run: ${PER_RUN_PLAN_ONLY}.`;
  if (why) toast("info", why);
  else useTabs.getState().update(tabId, { actualPlan: !t.actualPlan });
}
