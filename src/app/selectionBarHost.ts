// What the editor's selection bar (src/editor/selectionBar.ts, two-row top bar plan S2) needs from the app: the user's
// shortcuts, the tab's target (Production, or why Run cannot run now), and the two actions.
import type { monaco } from "../editor/monaco";
import type { SelectionBarHost } from "../editor/selectionBar";
import { runCommentInEditor } from "../editor/commentMenu";
import { commands, keysFor } from "./commands";
import { displayKeys } from "./shortcuts";
import { isRunStarting, runQuery } from "./actions";
import { useTabs } from "../store/tabs";
import { envColor, useProfiles } from "../store/profiles";
import { toast } from "../store/ui";
import { readableOnSurface } from "./tabStyle";

/** A command's first shortcut as the user bound it ("" when it has none). */
function keyOf(id: string): string {
  const c = commands.find((x) => x.id === id);
  const k = c ? keysFor(c)[0] : undefined;
  return k ? displayKeys(k) : "";
}

export const selectionBarHost: SelectionBarHost = {
  keys: () => ({ comment: keyOf("editor.toggleComment"), run: keyOf("query.run") }),
  target(tabId) {
    const tab = useTabs.getState().tabs[tabId];
    const profile = useProfiles.getState().byId(tab?.profileId);
    const prod = profile?.environment === "prod";
    const color = profile ? envColor(profile) : undefined;
    const unavailable = !profile ? "Choose a connection first" : tab?.busy || isRunStarting(tabId) ? "Wait for the running query" : undefined;
    // The environment colour as the top bar draws it, readable on the bar's raised surface.
    return { prod, color: prod && color ? (readableOnSurface(color, "var(--q-raised)") ?? color) : undefined, unavailable };
  },
  comment: (editor) => runCommentInEditor(editor as monaco.editor.IStandaloneCodeEditor, "toggle"),
  run: (tabId) => void runQuery(tabId),
  turnedOff: () => toast("info", "Selection actions are off. Turn them back on in Settings › Editor › Show selection actions."),
};
