// A copy the shell keeps for the next start (the theme, theme.ts; the Title bar setting, windowChrome.ts): one line sent
// at a time, only the latest, each call time-limited (CLAUDE §4: no unbounded waits). A call given up on may still be
// writing: the shell writes one line at a time, in the order the calls reach it (theme.rs `Keeper`), so the newer line
// still lands last. Never fails the caller: a copy not kept only costs the next start that copy.
import { withTimeLimit } from "../ipc/timeLimit";

/** The longest the shell waits on one write before the next change may be sent. */
export const SHELL_KEEP_LIMIT_MS = 2000;

export interface ShellKeeper {
  /** Sends `line` unless it is what the shell was last told in this run. */
  keep(line: string): void;
  /** Tests: forget what the shell was told. */
  reset(): void;
}

/** `failed`: told when a line was not kept (refused, or no answer in time); it is sent again at the next change or start. */
export function shellKeeper(send: (line: string) => Promise<void>, failed?: (line: string, error: unknown) => void): ShellKeeper {
  /** What the shell was last told in this run: it is told once per start (its file may be older than ours) and per change. */
  let told: string | null = null;
  /** The latest line to tell. */
  let wanted: string | null = null;
  let telling = false;
  async function tell() {
    telling = true;
    try {
      while (wanted !== null && wanted !== told) {
        const line = wanted;
        try {
          await withTimeLimit(send(line), SHELL_KEEP_LIMIT_MS, "no answer from the shell");
          told = line;
        } catch (e) {
          told = null;
          if (wanted === line) {
            failed?.(line, e);
            break; // told again at the next change or start
          }
        }
      }
    } finally {
      telling = false;
    }
  }
  return {
    keep(line) {
      wanted = line;
      if (!telling) void tell();
    },
    reset() {
      told = null;
      wanted = null;
    },
  };
}
