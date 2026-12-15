// Keys of work in flight that the busy store does not track on purpose (a save dialog between two busy steps: the status
// bar should not say "Saving…" while the user picks a file), but whose button must still look busy and refuse a click.
import { useSyncExternalStore } from "react";

export interface InFlight {
  has(key: string): boolean;
  add(key: string): void;
  delete(key: string): void;
  subscribe(listener: () => void): () => void;
}

/** A module-wide set of keys, observable: `useInFlight` re-renders a component when its key starts or ends. */
export function inFlightKeys(): InFlight {
  const keys = new Set<string>();
  const listeners = new Set<() => void>();
  const emit = () => { for (const l of [...listeners]) l(); };
  return {
    has: (key) => keys.has(key),
    add: (key) => { if (!keys.has(key)) { keys.add(key); emit(); } },
    delete: (key) => { if (keys.delete(key)) emit(); },
    subscribe: (listener) => { listeners.add(listener); return () => void listeners.delete(listener); },
  };
}

/** Whether `key` is in flight in `set`, kept current. */
export function useInFlight(set: InFlight, key: string): boolean {
  return useSyncExternalStore(set.subscribe, () => set.has(key));
}
