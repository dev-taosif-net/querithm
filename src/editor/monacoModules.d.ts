// Monaco modules read for a value rather than for their side effects; Monaco ships no typings for its esm/vs paths.

// The storage service's id, which the editor's instantiation service looks the service up by
// (monacoInternals.ts suggestDetailsStorage).
declare module "monaco-editor/esm/vs/platform/storage/common/storage.js" {
  export const IStorageService: unknown;
}

// Monaco's own markdown parser, which renders hover and suggest details: hoverMarkdown.test.ts renders through it to
// check that a server name cannot split a table cell into a link.
declare module "monaco-editor/esm/vs/base/common/marked/marked.js" {
  export const marked: { parse(markdown: string): string };
}

declare module "monaco-editor/esm/vs/base/browser/ui/hover/hoverDelegateFactory.js" {
  export function setHoverDelegateFactory(factory: (placement: "element" | "mouse", instant: boolean) => unknown): void;
}
declare module "monaco-editor/esm/vs/editor/standalone/browser/standaloneServices.js" {
  export const StandaloneServices: { initialize(overrides: object): { createInstance(ctor: unknown, ...args: unknown[]): unknown } };
}
declare module "monaco-editor/esm/vs/platform/hover/browser/hover.js" {
  export const WorkbenchHoverDelegate: unknown;
}

declare module "monaco-editor/esm/vs/editor/contrib/stickyScroll/browser/stickyScrollController.js" {
  export const StickyScrollController: {
    prototype: { _updateState(rebuildFromLine?: number): Promise<void>; _updateAndGetMinRebuildFromLine(rebuildFromLine?: number): number | undefined };
  };
}

// The editor worker service's id (monacoInternals.ts workerLineDiff): the quick-diff bars ask Monaco's worker for a diff.
declare module "monaco-editor/esm/vs/editor/common/services/editorWorker.js" {
  export const IEditorWorkerService: unknown;
}

// Monaco's Enter rule matcher: languages.test.ts runs the dialects' onEnterRules through it, as the editor does.
declare module "monaco-editor/esm/vs/editor/common/languages/supports/onEnter.js" {
  import type * as Monaco from "monaco-editor/esm/vs/editor/editor.api";
  export class OnEnterSupport {
    constructor(opts: { brackets?: Monaco.languages.CharacterPair[]; onEnterRules?: Monaco.languages.OnEnterRule[] });
    onEnter(autoIndent: number, previousLineText: string, beforeEnterText: string, afterEnterText: string): Monaco.languages.EnterAction | null;
  }
}

// Monaco's auto-closing pair check: languages.test.ts asks it where each dialect's `/*` closes itself.
declare module "monaco-editor/esm/vs/editor/common/languages/languageConfiguration.js" {
  import type * as Monaco from "monaco-editor/esm/vs/editor/editor.api";
  export class StandardAutoClosingPairConditional {
    constructor(source: Monaco.languages.IAutoClosingPairConditional);
    /** 0 = other, 1 = comment, 2 = string, 3 = regex (StandardTokenType). */
    isOK(standardTokenType: number): boolean;
  }
}
