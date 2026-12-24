// A run's consistency level (Phase D8, Cassandra; EngineTraits.consistency) and its tracing (EngineTraits.queryTracing).
// Each tab may choose its own level from the toolbar's button; without one the connection's setting holds, and without
// that LOCAL_ONE. The sidecar checks the names and refuses them for every other engine (RunOptionRules).
// No React here, so the commands and the run path reach it without the top bar.
import { engineTraits } from "../engines";
import type { Engine, ExecuteOptions, Profile } from "../ipc/contract";
import type { TabState } from "../store/tabs";

/** Profile option: the consistency level the user's statements run with — the sidecar's CassandraConnections.ConsistencyOption. */
export const CONSISTENCY_OPTION = "cassandraConsistency";
/** The level without the option, as in the sidecar. */
export const DEFAULT_CONSISTENCY = "LOCAL_ONE";

/** The levels a run or a profile may choose, as the sidecar's ProfileRules.ConsistencyLevels; it refuses any other. */
export const CONSISTENCY_LEVELS: { id: string; what: string; label: string }[] = [
  ["LOCAL_ONE", "one replica in the node's datacenter"],
  ["ONE", "one replica"],
  ["TWO", "two replicas"],
  ["THREE", "three replicas"],
  ["LOCAL_QUORUM", "most replicas in the node's datacenter"],
  ["QUORUM", "most replicas of all datacenters together"],
  ["EACH_QUORUM", "most replicas in each datacenter"],
  ["ALL", "every replica"],
  ["ANY", "writes only"],
].map(([id, what]) => ({ id, what, label: `${id}: ${what}${id === DEFAULT_CONSISTENCY ? " (default)" : ""}` }));

/** The levels of a condition (IF …), as the sidecar's RunOptionRules.SerialLevels. Without one the server uses SERIAL. */
export const SERIAL_LEVELS: { id: string; what: string }[] = [
  { id: "SERIAL", what: "IF conditions ask all datacenters" },
  { id: "LOCAL_SERIAL", what: "IF conditions ask the node's datacenter" },
];

export const ANY_WARNING = "Cassandra refuses every SELECT at this level.";

type RunLevels = Pick<TabState, "consistency" | "serialConsistency">;

const oneOf = (list: { id: string }[], v: unknown) => (typeof v === "string" && list.some((l) => l.id === v) ? v : undefined);

/** Levels read back from the saved workspace: only names Querithm knows (the file is untrusted input). */
export function cleanLevels(raw: { consistency?: unknown; serialConsistency?: unknown }): RunLevels {
  return { consistency: oneOf(CONSISTENCY_LEVELS, raw.consistency), serialConsistency: oneOf(SERIAL_LEVELS, raw.serialConsistency) };
}

/** The level a tab's next run gets, and who chose it. */
export function levelInForce(tab: Pick<TabState, "consistency"> | undefined, profile: Pick<Profile, "options"> | undefined): { level: string; from: "tab" | "connection" | "default" } {
  if (tab?.consistency) return { level: tab.consistency, from: "tab" };
  const set = profile?.options?.[CONSISTENCY_OPTION];
  return set ? { level: set, from: "connection" } : { level: DEFAULT_CONSISTENCY, from: "default" };
}

const FROM = { tab: "chosen for this tab", connection: "from the connection's settings", default: "the default" } as const;

/** The button's tooltip and accessible name: the level in force, where it comes from, and what it asks for. */
export function consistencyLabel(tab: RunLevels | undefined, profile: Pick<Profile, "options"> | undefined): string {
  const { level, from } = levelInForce(tab, profile);
  const what = CONSISTENCY_LEVELS.find((l) => l.id === level)?.what;
  const asks = level === "ANY" ? ANY_WARNING : what ? `How many must answer: ${what}.` : "";
  return [`Consistency: ${level}, ${FROM[from]}.`, asks, tab?.serialConsistency ? `Serial level: ${tab.serialConsistency}.` : ""].filter(Boolean).join(" ");
}

/**
 * What a run sends for the levels and tracing: the tab's choice, or null where it made none (the profile's level then
 * holds in the sidecar). Null on every other engine, which refuses a value.
 */
export function tabRunOptions(t: Pick<TabState, "consistency" | "serialConsistency" | "tracing"> | undefined, engine: Engine | null | undefined): Pick<ExecuteOptions, "consistency" | "serialConsistency" | "tracing"> {
  const traits = engineTraits(engine);
  return {
    consistency: traits.consistency ? (t?.consistency ?? null) : null,
    serialConsistency: traits.consistency ? (t?.serialConsistency ?? null) : null,
    tracing: traits.queryTracing ? (t?.tracing ?? false) : null,
  };
}

const openers = new Set<() => void>();

/** Said when "Consistency level…" finds no button to open. */
export const CONSISTENCY_NOT_SHOWING = "The consistency level is set from its button on the toolbar, which shows while a tab connected to Cassandra is in front.";

/** The toolbar's button registers how to open its menu (a set, so a remount never loses it). */
export function onConsistencyMenuRequest(open: () => void): () => void {
  openers.add(open);
  return () => openers.delete(open);
}

/** Opens the button's menu (the palette's "Consistency level…"); false when no tab in front has a level. */
export function openConsistencyMenu(): boolean {
  const last = [...openers].pop();
  last?.();
  return !!last;
}
