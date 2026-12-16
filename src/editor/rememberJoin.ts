// "Remember this join" (completion Phase 2 slice 3): the light bulb's action (providers.ts) and the command
// (editorActions.ts) keep the join of an ON condition for the connection's database, and say so.
import { joinText } from "./completion/joinAt";
import type { DeclaredJoin } from "./completion/types";
import { useUserJoins } from "../store/userJoins";
import { toast } from "../store/ui";

export async function rememberJoin(profileId: string, database: string, join: DeclaredJoin): Promise<void> {
  try {
    await useUserJoins.getState().add(profileId, database, join);
    toast("success", `Remembered: ${joinText(join)}. Completion now offers this join in ${database}.`);
  } catch (e) {
    toast("error", `The join could not be kept: ${e instanceof Error ? e.message : String(e)}`);
  }
}
