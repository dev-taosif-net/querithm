import { useEffect, useRef } from "react";
import { useConnections } from "../store/connections";

/**
 * The server of a compare side, connected once when the side starts to use it. Cancel in the password prompt takes the
 * server out of the list, and that must not ask again: another pick in the side, a swap of the sides or connecting it in
 * the Explorer does. A server the user disconnected is never connected again behind their back (the disconnect empties
 * `server`); picking it in the side is asking for it, so the pick connects it.
 */
export function useSideServer(profileId: string | undefined) {
  const server = useConnections((s) => (profileId ? s.servers[profileId] : undefined));
  const off = useConnections((s) => !!profileId && !!s.disconnected[profileId]);
  const asked = useRef<string | undefined>(undefined);
  useEffect(() => {
    const first = asked.current !== profileId;
    asked.current = profileId;
    if (!profileId || !first || server || off) return;
    // The other side may have started this connect in the same commit.
    if (!useConnections.getState().servers[profileId]) void useConnections.getState().connect(profileId);
  }, [profileId, server, off]);
  return { server, off };
}

/** What the side's database list says while no database is chosen. */
export function databasePrompt(profileId: string | undefined, { server, off }: ReturnType<typeof useSideServer>): string {
  if (server?.status === "connecting") return "Connecting…";
  if (off) return "Disconnected";
  return profileId && !server ? "Not connected" : "Database…";
}
