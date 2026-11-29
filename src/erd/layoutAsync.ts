// Small diagrams lay out inline; above 100 tables the layout runs in a web worker.
import { layoutGraph, type Positioned } from "./erdLayout";
import LayoutWorker from "./erdLayout.worker?worker";
import type { LayoutRequest } from "./erdLayout.worker";

export const WORKER_THRESHOLD = 100;

/**
 * L3: `signal` ends a layout no longer wanted (the diagram closed or its graph changed): the worker is terminated at
 * once instead of finishing a layout nobody shows, and the promise rejects with an AbortError.
 */
export function layoutAsync(req: LayoutRequest, signal?: AbortSignal): Promise<Positioned[]> {
  if (signal?.aborted) return Promise.reject(new DOMException("Layout cancelled", "AbortError"));
  if (req.nodes.length <= WORKER_THRESHOLD) return Promise.resolve(layoutGraph(req));
  const worker = new LayoutWorker();
  let onAbort: (() => void) | undefined;
  return new Promise<Positioned[]>((resolve, reject) => {
    worker.onmessage = (e: MessageEvent<{ positions?: Positioned[]; error?: string }>) => (e.data.positions ? resolve(e.data.positions) : reject(new Error(e.data.error)));
    worker.onerror = (e) => reject(new Error(e.message));
    onAbort = () => reject(new DOMException("Layout cancelled", "AbortError"));
    signal?.addEventListener("abort", onAbort, { once: true });
    worker.postMessage(req);
  }).finally(() => {
    if (onAbort) signal?.removeEventListener("abort", onAbort);
    worker.terminate();
  });
}
