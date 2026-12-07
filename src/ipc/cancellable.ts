// Calls the user can stop (busy-feedback plan, OPEN-ITEMS "no Cancel for a slow Script as / Modify / Count rows"). The
// status bar's Cancel aborts the wait at once; a metadata call is also stopped in the sidecar (meta.cancel by the
// call's cancelId), so its pooled connection is freed instead of running to the sidecar's 60 s deadline. A call that
// never answers at all (an engine that stopped answering) ends at the per-call limit instead of counting for good.
import { rpc } from "./client";
import type { RpcMap } from "./contract";

/** The user stopped the wait (Cancel, or the tab it worked for closed): ended quietly, never shown as an error. */
export class CallCancelled extends Error {
  constructor() {
    super("Cancelled.");
    this.name = "CallCancelled";
  }
}

/** The call got no answer within its limit: the background service may have stopped answering. */
export class CallTimedOut extends Error {
  constructor(readonly ms: number) {
    super(`The background service did not answer within ${Math.round(ms / 1000)} s. Try again; if it keeps happening, restart Querithm.`);
    this.name = "CallTimedOut";
  }
}

/** True for a wait the user stopped (checked by name, so a test that mocks this module still matches). */
export function isCancelled(e: unknown): boolean {
  return e instanceof Error && e.name === "CallCancelled";
}

export interface AbortableOptions<R> {
  signal?: AbortSignal;
  /** Rejects with `CallTimedOut` after this long. */
  timeoutMs?: number;
  /** Runs once when the wait ends early (abort or time limit), before the promise rejects. */
  onAbort?: () => void;
  /** The answer of a call that arrived after the wait ended: release what it holds (a session it opened). */
  onLate?: (result: R) => void;
}

/**
 * Starts `start` (not at all when `signal` is already aborted) and waits for it, at most until `signal` aborts or
 * `timeoutMs` passes. The call itself goes on in the background; its late answer goes to `onLate`, a late failure is
 * dropped.
 */
export function abortable<R>(start: () => Promise<R>, o: AbortableOptions<R> = {}): Promise<R> {
  const { signal, timeoutMs, onAbort, onLate } = o;
  if (signal?.aborted) return Promise.reject(new CallCancelled());
  const call = start();
  if (!signal && !timeoutMs) return call;
  return new Promise<R>((resolve, reject) => {
    let ended = false;
    const end = () => {
      ended = true;
      signal?.removeEventListener("abort", aborted);
      if (timer !== undefined) clearTimeout(timer);
    };
    const giveUp = (e: Error) => {
      if (ended) return;
      end();
      try {
        onAbort?.();
      } finally {
        reject(e);
      }
    };
    const aborted = () => giveUp(new CallCancelled());
    const timer = timeoutMs ? setTimeout(() => giveUp(new CallTimedOut(timeoutMs)), timeoutMs) : undefined;
    signal?.addEventListener("abort", aborted, { once: true });
    call.then(
      (r) => {
        if (ended) return onLate?.(r);
        end();
        resolve(r);
      },
      (e) => {
        if (ended) return;
        end();
        reject(e);
      },
    );
  });
}

/** Metadata calls the sidecar stops by their cancelId (meta.cancel). */
export type CancellableMethod = "meta.script" | "meta.definition" | "meta.dependencies" | "meta.rowCounts";

/**
 * How long a cancellable metadata call may wait for any answer: the sidecar answers within its own 60 s deadline plus
 * 10 s to stop (RpcServer.InteractiveDeadline + StopGrace), so no answer by then means the engine stopped answering.
 */
export const META_CALL_LIMIT_MS = 90_000;

let seq = 0;
/** A cancelId the sidecar accepts (1–64 of [A-Za-z0-9_-]), unique among this window's calls. */
export function newCancelId(): string {
  return `w${Date.now().toString(36)}-${(++seq).toString(36)}`;
}

/**
 * `rpc(method, params)` that `signal` (the status item's Cancel) stops: the wait ends at once and the sidecar is told
 * to stop the call (meta.cancel), so it frees its connection. Also ends after `META_CALL_LIMIT_MS` with no answer.
 */
export function cancellableRpc<M extends CancellableMethod>(
  method: M, params: Omit<RpcMap[M]["params"], "cancelId">, signal?: AbortSignal,
): Promise<RpcMap[M]["result"]> {
  const cancelId = newCancelId();
  const send = rpc as (m: string, p: unknown) => Promise<RpcMap[M]["result"]>;
  return abortable(() => send(method, { ...params, cancelId }), {
    signal, timeoutMs: META_CALL_LIMIT_MS,
    onAbort: () => void Promise.resolve(rpc("meta.cancel", { cancelId })).catch(() => {}),
  });
}
