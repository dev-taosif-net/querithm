// Sentences a shared dialog or button adds for the engines named here.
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
 * and beside every button that switches to that after a refused certificate, since most of those connect at once.
 * Each of these sign-ins gives the password itself to whoever stands in for the server: Cassandra and ClickHouse always send
 * it, and a MySQL server may ask for it over TLS. PostgreSQL's does not (§13 rule 2: no clear-text password under Require).
 */
const PASSWORD_IN_THE_MIDDLE = "With Require, the certificate is not checked, so someone in the middle can read the password and every result.";
export const UNCHECKED_CERTIFICATE_NOTE: Partial<Record<Engine, string>> = {
  cassandra: PASSWORD_IN_THE_MIDDLE,
  clickHouse: PASSWORD_IN_THE_MIDDLE,
  mySql: PASSWORD_IN_THE_MIDDLE,
  tiDb: PASSWORD_IN_THE_MIDDLE,
};
