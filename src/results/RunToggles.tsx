// What a tab's runs collect besides their rows, as switches: Oracle's DBMS_OUTPUT and Cassandra's tracing. The Messages
// view and a notebook's toolbar show them; each is nothing on the other engines.
import { useTabs, type TabState } from "../store/tabs";
import { useProfiles } from "../store/profiles";
import { engineTraits } from "../engines";

/**
 * Oracle DBMS_OUTPUT for this tab (EngineTraits.serverOutput), sent with every run (ExecuteOptions.serverOutput); unset
 * is on. Nothing on an engine without server output.
 */
export function ServerOutputToggle({ tab }: { tab: TabState }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId)?.engine);
  if (!engineTraits(engine).serverOutput) return null;
  const on = tab.serverOutput ?? true;
  return (
    <button
      type="button"
      className={`q-btn h-[22px] px-2 shrink-0 ${on ? "" : "text-muted"}`}
      aria-pressed={on}
      data-q-server-output
      title={on
        ? "DBMS_OUTPUT lines are read after each statement and shown with the run's messages. Click to stop reading them for this tab's runs."
        : "DBMS_OUTPUT is off for this tab's runs (SET SERVEROUTPUT ON in a script turns it on for the rest of that run). Click to turn it on."}
      onClick={() => useTabs.getState().update(tab.id, { serverOutput: !on })}
    >
      DBMS_OUTPUT {on ? "on" : "off"}
    </button>
  );
}

/**
 * Cassandra's tracing for this tab (EngineTraits.queryTracing), sent with every run (ExecuteOptions.tracing); unset is
 * off, as it costs work on the cluster. Nothing on an engine without it.
 */
export function TracingToggle({ tab }: { tab: TabState }) {
  const engine = useProfiles((s) => s.profiles.find((p) => p.id === tab.profileId)?.engine);
  if (!engineTraits(engine).queryTracing) return null;
  const on = tab.tracing ?? false;
  return (
    <button
      type="button"
      className={`q-btn h-[22px] px-2 shrink-0 ${on ? "" : "text-muted"}`}
      aria-pressed={on}
      data-q-tracing
      title={on
        ? "The server records the steps of each statement of this tab's runs, and they are shown with its messages after the run. This costs work on the cluster. Click to turn it off."
        : "Tracing is off for this tab's runs. Click to see the steps and the nodes a statement needed. It costs work on the cluster."}
      onClick={() => useTabs.getState().update(tab.id, { tracing: !on })}
    >
      Tracing {on ? "on" : "off"}
    </button>
  );
}
