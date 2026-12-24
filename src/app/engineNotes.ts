// Sentences a shared dialog or button adds for one engine only, because they are true of no other.
import type { Engine } from "../ipc/contract";

/**
 * Added to every Production confirmation but the first query's, which is asked for reads too (Phase D8 §7). It only
 * informs: the confirmation itself, and which statements need one, are the sidecar's (GuardBlock).
 */
export const WRITE_NOTE: Partial<Record<Engine, string>> = { cassandra: "Each write takes effect at once and cannot be rolled back." };

/** What "Fetch all rows" does on a server that sends a result in pages. */
export const FETCH_ALL_NOTE: Partial<Record<Engine, string>> = { cassandra: "Runs the query again and reads every page." };

/**
 * Shown in the connection dialog while the connection is encrypted but the server's certificate is not checked (Phase D8 §8),
 * and beside every button that switches to that after a refused certificate, since those connect at once.
 * Cassandra's sign-in sends the password itself, so whoever stands in for the server has it.
 */
export const UNCHECKED_CERTIFICATE_NOTE: Partial<Record<Engine, string>> = {
  cassandra: "With Require, the certificate is not checked, so someone in the middle can read the password and every result.",
};
