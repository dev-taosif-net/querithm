// Collapse all (§10): folds every row of the Object Explorer — servers, databases, folders, objects, and the group and
// environment rows — in one store write. Its own module so explorerState.ts keeps no value imports from the profile
// and tree modules. The header button, Ctrl+← in the tree, the palette command and the bench call it.
import { EnvironmentKindValues, type EnvironmentKind } from "../ipc/contract";
import { useProfiles } from "../store/profiles";
import { useExplorer } from "./explorerState";
import { headsOf } from "./tree";

/** Folds the whole tree. Search text, the kind filter, folder filters and loaded details stay. Writes nothing (no tree
 *  rebuild, no workspace autosave) when everything is already folded. */
export function collapseAll(): void {
  const st = useExplorer.getState();
  const groups = new Set(st.collapsedGroups);
  // Every head of every profile, whatever the current view flags: a group row or environment row the user turns on
  // later starts folded too, which is what "everything" means.
  for (const p of useProfiles.getState().profiles) for (const k of headsOf(p, { showGroups: true, groupByEnv: true }).groups) groups.add(k);
  const envs = new Set<EnvironmentKind>([...st.collapsedEnvs, ...EnvironmentKindValues]);
  const changed = st.expanded.size > 0 || groups.size !== st.collapsedGroups.size || envs.size !== st.collapsedEnvs.size;
  if (!changed) return;
  useExplorer.setState({ expanded: new Set(), collapsedGroups: groups, collapsedEnvs: envs });
}
