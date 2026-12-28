// @vitest-environment jsdom
// CLAUDE.md "Zero frame drops on hot paths": a keystroke or a cursor move re-renders nothing in the top bar, and a
// selection change re-renders only Run's face and Comment's face, never TopBar (two-row top bar plan S1), the launch
// strip or the database tools (S5). Driven
// through the real selection listener (selectionScope.ts) with a stand-in editor.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Profiler } from "react";
import { act, cleanup, render, screen } from "@testing-library/react";
import "./domPolyfills";
import { FakeEditor, FakeModel, FakeRange } from "../../editor/__tests__/fakeMonaco";

const h = vi.hoisted(() => ({
  created: [] as ((e: unknown) => void)[],
  tabOf: new Map<unknown, string>(),
  editors: new Map<string, unknown>(),
  topBarRenders: 0,
  bindingReads: 0,
}));
vi.mock("../actions", () => ({ cancelQuery: vi.fn(), isRunStarting: () => false, newQueryTab: vi.fn(), showPlan: vi.fn(), txAction: vi.fn() }));
vi.mock("../commands", () => ({ commands: [{ id: "query.run", keys: ["F5"], run: vi.fn() }], displayKeys: (k: string) => k, keysFor: (c: { keys?: string[] }) => c.keys ?? [] }));
vi.mock("../navigation", async () => {
  const { create } = await import("zustand");
  return { goBack: vi.fn(), goForward: vi.fn(), useNav: create(() => ({ canBack: false, canForward: false })) };
});
vi.mock("../../editor/runScope", () => ({ showRunScope: vi.fn(), showCommentScope: vi.fn(), clearRunScope: vi.fn() }));
vi.mock("../../editor/monaco", async () => ({ monaco: (await import("../../editor/__tests__/fakeMonaco")).fake.monaco }));
vi.mock("../../editor/editors", () => ({
  onEditorCreated: (l: (e: unknown) => void) => {
    h.created.push(l);
    return () => {};
  },
  onModelDisposed: () => () => {},
  tabIdOfModel: (m: unknown) => h.tabOf.get(m),
  editorForTab: (id: string) => h.editors.get(id),
}));
// TopBar's own renders: it is the one caller of useActiveTab in the bar (the rest get the tab as a prop).
vi.mock("../../store/tabs", async (orig) => {
  const real = await orig<typeof import("../../store/tabs")>();
  return {
    ...real,
    useActiveTab: () => {
      h.topBarRenders++;
      return real.useActiveTab();
    },
  };
});

// The launch strip and the database tools (DbTools.tsx, plan S5) read the target through useLastBinding on each render.
vi.mock("../lastBinding", async (orig) => {
  const real = await orig<typeof import("../lastBinding")>();
  return {
    ...real,
    useLastBinding: (tabInFront: boolean) => {
      h.bindingReads++;
      return real.useLastBinding(tabInFront);
    },
  };
});

import { TopBar } from "../TopBar";
import { installSelectionScope } from "../../editor/selectionScope";
import { useSelectionScope } from "../../editor/selectionScopeStore";
import { useTabs } from "../../store/tabs";
import { useProfiles } from "../../store/profiles";
import { DIALECTS, dialectOf } from "../../engines";
import { useConnections } from "../../store/connections";
import { useExecutions } from "../../store/executions";

const frames: (() => void)[] = [];
let editor: FakeEditor;
let model: FakeModel;
let uninstall: () => void;

beforeEach(() => {
  h.created.length = 0;
  h.topBarRenders = 0;
  h.bindingReads = 0;
  useSelectionScope.setState({ byTab: {} });
  useProfiles.setState({ profiles: [{ id: "ms1", name: "Sales", engine: "mssql", environment: "dev", auth: "windows" } as never], groups: [] });
  useConnections.setState({ disconnected: {}, servers: {} } as never);
  useExecutions.setState({ views: {} });
  useTabs.setState({
    tabs: { t1: { id: "t1", title: "one.sql", profileId: "ms1", database: "Sales", txState: "none", busy: false, dirty: false, executions: [], bottomTab: "results", bottomOpen: true, bottomSize: 0.35, actualPlan: false } as never },
    order: ["t1"], activeId: "t1", mru: ["t1"], lastBinding: undefined,
  });
  uninstall = installSelectionScope((f) => frames.push(f), () => {});
  editor = new FakeEditor(null, {});
  model = new FakeModel("SELECT 1;\n-- SELECT 2;\n-- SELECT 3;\nSELECT 4;", "sql", { toString: () => "inmemory://t1" });
  editor.setModel(model);
  h.tabOf.set(model, "t1");
  h.editors.set("t1", editor);
  for (const l of h.created) l(editor);
});
afterEach(() => {
  uninstall();
  cleanup();
});

const flush = () => act(() => frames.splice(0).forEach((f) => f()));
function moveTo(line: number, column: number, selectTo?: [number, number]) {
  editor.selection = new FakeRange(line, column, selectTo?.[0] ?? line, selectTo?.[1] ?? column);
  editor.selectionCbs.forEach((cb) => cb({}));
}

describe("the launch strip's names", () => {
  it("an invisible or right-to-left character is written out, in the text, the tooltip and the name read aloud (S16)", () => {
    useProfiles.setState({ profiles: [{ id: "ms1", name: "Sa\u200bles", engine: "mssql", environment: "dev", auth: "windows" } as never], groups: [] });
    useTabs.setState((s) => ({ tabs: { t1: { ...s.tabs.t1, database: "sh\u202eop" } } }));
    const { container, getByTestId } = render(<TopBar />);
    expect(getByTestId("strip-server").textContent).toBe("Sa\\u200bles");
    expect(getByTestId("strip-database").textContent).toBe("sh\\u202eop");
    expect(container.innerHTML).not.toMatch(/[\u200b\u202e]/);
  });
});

it("Format is greyed with the reason in a dialect of commands (Phase D9: commandLines)", () => {
  const format = () => {
    const { container, unmount } = render(<TopBar />);
    const b = container.querySelector('button[aria-label^="Format document"]')!;
    const seen = [b.getAttribute("aria-disabled"), b.getAttribute("title")];
    unmount();
    return seen;
  };
  expect(format()[0]).toBeNull();
  const engine = useProfiles.getState().byId(useTabs.getState().tabs.t1.profileId)?.engine;
  const traits = DIALECTS[dialectOf(engine)];
  traits.commandLines = true;
  try {
    expect(format()).toEqual(["true", `Format works on SQL only, and ${traits.label} is not SQL.`]);
  } finally {
    traits.commandLines = false;
  }
});

describe("TopBar and the editor's cursor", () => {
  it("cursor moves and typing without a selection re-render nothing in the bar", () => {
    const commits = vi.fn();
    render(<Profiler id="topbar" onRender={commits}><TopBar /></Profiler>);
    commits.mockClear();
    const renders = h.topBarRenders;
    for (let i = 1; i <= 40; i++) {
      moveTo(1 + (i % 4), 1 + (i % 9));
      // A keystroke: the content changes (not a comment command), the caret moves.
      model.version++;
      editor.contentCbs.forEach((cb) => cb({}));
      if (i % 4 === 0) flush();
    }
    flush();
    expect(commits).not.toHaveBeenCalled();
    expect(h.topBarRenders).toBe(renders);
  });

  it("a selection re-renders Run's face and Comment's face only, once per change of its value, never TopBar", () => {
    const commits = vi.fn();
    render(<Profiler id="topbar" onRender={commits}><TopBar /></Profiler>);
    commits.mockClear();
    const renders = h.topBarRenders;
    const reads = h.bindingReads;
    // A selection growing over three lines, frame by frame: three values (1, 2, 3 lines).
    moveTo(1, 1, [2, 1]); // ends at line 2's start: 1 line
    flush();
    moveTo(1, 1, [3, 1]);
    flush();
    moveTo(1, 1, [3, 5]);
    flush();
    moveTo(1, 1, [4, 1]); // the same three lines: no new value
    flush();
    expect(screen.getByRole("button", { name: /^Run selection: 3 lines/ })).toBeInTheDocument();
    expect(commits).toHaveBeenCalledTimes(3);
    expect(h.topBarRenders).toBe(renders);
    // The mouse-up reads that lines 2–3 are only comments: one more value, still not TopBar.
    moveTo(2, 1, [3, 13]);
    act(() => editor.mouseUpCbs.forEach((cb) => cb({})));
    flush();
    expect(screen.getByRole("button", { name: "Run selection: 2 lines, only comments: nothing runs" })).toBeInTheDocument();
    expect(commits).toHaveBeenCalledTimes(4);
    expect(h.topBarRenders).toBe(renders);
    // Neither the strip nor the database tools re-rendered.
    expect(h.bindingReads).toBe(reads);
  });
});
