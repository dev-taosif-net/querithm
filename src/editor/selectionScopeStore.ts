// The store behind Run's scope count (selectionScope.ts writes it, the top bar reads it). Apart from the listener so the
// top bar reads it without loading the editor.
import { create } from "zustand";

export interface SelectionScope {
  /** Lines the selection covers; 0 without a selection (F5 runs the whole script). */
  lines: number;
  /** The selection holds comments and nothing that runs, so F5 sends nothing (runnable.ts). */
  commentsOnly: boolean;
  /** The selection is blank space only: F5 sends nothing either. */
  blank: boolean;
  /** Ctrl+/ would uncomment the selection (smartComment's own toggle rule: every non-blank line is a line comment, or it is one block comment). */
  uncomments: boolean;
}

export const NO_SELECTION: SelectionScope = Object.freeze({ lines: 0, commentsOnly: false, blank: false, uncomments: false });

export const useSelectionScope = create<{ byTab: Record<string, SelectionScope> }>(() => ({ byTab: {} }));

/** The selector for one tab's value (a stable object until the value changes). */
export const selectionScopeOf = (tabId: string | undefined) => (s: { byTab: Record<string, SelectionScope> }) => (tabId && s.byTab[tabId]) || NO_SELECTION;
