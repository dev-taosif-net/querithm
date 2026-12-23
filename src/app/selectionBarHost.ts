// What the editor's selection bar (src/editor/selectionBar.ts, two-row top bar plan S2) needs from the app: the user's
// shortcuts, the tab's target (Production, or why Run cannot run now), and the two actions.
import type { monaco } from "../editor/monaco";
import type { SelectionBarHost } from "../editor/selectionBar";
import { runCommentInEditor } from "../editor/commentMenu";
import { keyOf } from "./appControls";
import { isRunStarting, runQuery } from "./actions";
import { useTabs } from "../store/tabs";
import { useDiag } from "../store/diag";
import { envColor, useProfiles } from "../store/profiles";
import { toast } from "../store/ui";
import { readableOnSurface } from "./tabStyle";

export const selectionBarHost: SelectionBarHost = {
  keys: () => ({ comment: keyOf("editor.toggleComment"), run: keyOf("query.run") }),
  target(tabId) {
    const tab = useTabs.getState().tabs[tabId];
    const profile = useProfiles.getState().byId(tab?.profileId);
    const prod = profile?.environment === "prod";
    const color = profile ? envColor(profile) : undefined;
    // A paused debugger: F5 continues it there (commands.ts query.run), so a selection never runs on that tab.
    const debug = tab?.debugId ? useDiag.getState().debugs[tab.debugId] : undefined;
    const debugging = !!debug && debug.state !== "finished" && debug.state !== "error";
    const unavailable = !profile
      ? "Choose a connection first"
      : debugging
        ? "The debugger is running on this tab: F5 continues it"
        : tab?.busy || isRunStarting(tabId)
          ? "Wait for the running query"
          : undefined;
    // The environment colour as the top bar draws it, readable on the bar's raised surface.
    return { prod, color: prod && color ? (readableOnSurface(color, "var(--q-raised)") ?? color) : undefined, unavailable };
  },
  comment: (editor) => runCommentInEditor(editor as monaco.editor.IStandaloneCodeEditor, "toggle"),
  run: (tabId) => void runQuery(tabId),
  turnedOff: () => toast("info", "Selection bar is off. Its button in the status bar turns it back on, as does Settings › Editor › Show selection actions."),
};
