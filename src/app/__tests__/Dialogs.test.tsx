// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "../../testing/userEvent";
import "./domPolyfills";

const h = vi.hoisted(() => ({
  rpc: vi.fn(),
  shell: { secretSet: vi.fn(async () => {}), updateCheck: vi.fn() },
  a: { newQueryTab: vi.fn(() => "newtab"), openDefinition: vi.fn(), runQuery: vi.fn() },
  explorerAction: vi.fn(),
  refresh: vi.fn(),
  diff: { setModel: vi.fn(), updateOptions: vi.fn(), dispose: vi.fn(), createViewModel: vi.fn((model: any) => ({ model, dispose: vi.fn() })) },
  ed: { getValue: vi.fn(() => "edited"), getModel: vi.fn(() => ({ dispose: vi.fn() })), dispose: vi.fn(), createDecorationsCollection: vi.fn(() => ({ set: vi.fn(), clear: vi.fn() })) },
  create: vi.fn(),
  createDiff: vi.fn(),
  createModel: vi.fn((v: string) => ({ v, dispose: vi.fn() })),
  sessionFor: vi.fn(async () => "sess"),
  /** The tabs' own models (getModel in editor/editors). */
  tabModels: new Map<string, any>(),
}));

vi.mock("../../ipc/client", () => ({ rpc: (...a: any[]) => h.rpc(...a), shell: h.shell }));
vi.mock("../actions", () => h.a);
vi.mock("../commands", () => ({
  commands: [
    { id: "c1", title: "Run query", keys: ["F5"] },
    { id: "c2", title: "Unbound command" },
  ],
  keysFor: (c: any) => (useSettings.getState().keybindings[c.id] ? [useSettings.getState().keybindings[c.id]] : (c.keys ?? [])),
  displayKeys: (k: string) => k,
}));
vi.mock("../../explorer/explorerWindow", () => ({ explorerAction: (...a: any[]) => h.explorerAction(...a) }));
vi.mock("../../editor/editors", () => ({
  refreshEditorOptions: () => h.refresh(), languageFor: () => "tsql", editorForTab: () => undefined,
  getModel: (id: string) => h.tabModels.get(id),
  borrowEditor: () => ({ editor: {}, getValue: () => "", release: () => {} }),
}));
vi.mock("../../editor/monaco", () => ({
  initMonaco: vi.fn(),
  monaco: { KeyCode: { Enter: 3 }, editor: { createDiffEditor: (...a: any[]) => { h.createDiff(...a); return h.diff; }, createModel: (...a: any[]) => h.createModel(...(a as [string])), create: (...a: any[]) => { h.create(...a); return h.ed; } } },
}));
vi.mock("../../connections/ConnectDialog", () => ({ ConnectDialog: ({ onClose, focus }: any) => <button onClick={onClose}>connect-dialog {focus ?? ""}</button> }));
vi.mock("../../connections/ProfileEditor", () => ({
  ProfileEditor: ({ profileId, preset, onClose, onSaved }: any) => (
    <>
      <button onClick={onClose}>profile-editor {profileId ?? "new"} {preset ?? ""}</button>
      <button onClick={() => { onClose(); onSaved?.({ id: "saved1" }); }}>save-profile</button>
    </>
  ),
}));
vi.mock("../../results/GridDialogs", () => ({
  GridPreviewDialog: () => <div>grid-preview</div>, GridConflictsDialog: () => <div>grid-conflicts</div>, GridPendingDialog: () => <div>grid-pending</div>,
}));
vi.mock("../../import/ImportWizardDialog", () => ({ ImportWizardDialog: () => <div>import-wizard</div> }));
vi.mock("../../refactor/RenameDialog", () => ({ RenameDialog: () => <div>rename-dialog</div> }));
vi.mock("../../store/connections", () => ({ useConnections: { getState: () => ({ sessionFor: h.sessionFor }) } }));

// The diff editor's diff: onDidUpdateDiff listeners (fired by the test, as Monaco does once its diff is computed), the
// changes getLineChanges gives, and each side's cursor, focus, cursor listeners and decorations.
const diffs = { listeners: new Set<() => void>(), changes: [] as any[], line: 1 };
/** One side of the diff editor; the right one's cursor is `diffs.line`. */
function sideEditor(cursor: { get(): number; set(n: number): void }) {
  const moves = new Set<(e: { source: string }) => void>();
  const focuses = new Set<() => void>();
  const container = document.createElement("div");
  return {
    focused: false,
    marks: [] as any[],
    setPosition: vi.fn((p: { lineNumber: number }) => { cursor.set(p.lineNumber); moves.forEach((m) => m({ source: "api" })); }),
    getPosition: () => ({ lineNumber: cursor.get(), column: 1 }),
    /** The user moved the cursor (a click, a key). */
    userMoves(line: number) { cursor.set(line); moves.forEach((m) => m({ source: "mouse" })); },
    onDidChangeCursorPosition: (cb: (e: { source: string }) => void) => { moves.add(cb); return { dispose: () => moves.delete(cb) }; },
    onDidFocusEditorText: (cb: () => void) => { focuses.add(cb); return { dispose: () => focuses.delete(cb) }; },
    /** The user clicked into this side (its text took focus). */
    takesFocus() { focuses.forEach((f) => f()); },
    hasTextFocus() { return this.focused; },
    revealLinesInCenter: vi.fn(),
    /** What the app bound in this side, as long as it is bound. */
    actions: new Set<{ id: string; keybindings?: number[]; precondition?: string }>(),
    addAction(a: { id: string }) { this.actions.add(a); return { dispose: () => void this.actions.delete(a) }; },
    closes: new Set<() => void>(),
    onDidDispose(cb: () => void) { this.closes.add(cb); return { dispose: () => void this.closes.delete(cb) }; },
    createContextKey: () => ({ set: vi.fn() }),
    onDidChangeModel: () => ({ dispose: vi.fn() }),
    getModel: () => ({ getLineCount: () => 100, getLineContent: () => "", getLineMaxColumn: () => 41, getFullModelRange: () => ({ startLineNumber: 1, startColumn: 1, endLineNumber: 100, endColumn: 1 }) }),
    createDecorationsCollection() {
      const self = this;
      return { set: vi.fn((d: any[]) => { self.marks = d; }), clear: vi.fn(() => { self.marks = []; }) };
    },
    getContainerDomNode: () => container,
    pushUndoStop: vi.fn(),
    executeEdits: vi.fn(),
  };
}
const right = sideEditor({ get: () => diffs.line, set: (n) => { diffs.line = n; } });
let leftLine = 1;
const left = sideEditor({ get: () => leftLine, set: (n) => { leftLine = n; } });
Object.assign(h.diff, {
  onDidUpdateDiff: (cb: () => void) => { diffs.listeners.add(cb); return { dispose: () => diffs.listeners.delete(cb) }; },
  getLineChanges: () => diffs.changes,
  getModifiedEditor: () => right,
  getOriginalEditor: () => left,
  accessibleDiffViewerNext: vi.fn(),
  accessibleDiffViewerPrev: vi.fn(),
});
/** Monaco computed the diff: these are its changes now. */
const computed = (changes: any[]) => act(() => { diffs.changes = changes; diffs.listeners.forEach((f) => f()); });
/** A change as getLineChanges gives it (an end of 0: none on that side). */
const change = (os: number, oe: number, ms: number, me: number) => ({ originalStartLineNumber: os, originalEndLineNumber: oe, modifiedStartLineNumber: ms, modifiedEndLineNumber: me });

import { Dialogs, oracleArguments } from "../Dialogs";
import { changeAt, changeStart, changedWords, diffSummary, stepChange } from "../DiffDialog";
import { useUi } from "../../store/ui";
import { useTabs } from "../../store/tabs";
import { useProfiles } from "../../store/profiles";
import { ENGINES, languageOf } from "../../engines";
import { useSnapshots } from "../../store/snapshots";
import { useSettings } from "../../store/settings";

const ms: any = { id: "ms1", name: "Sales", engine: "mssql", environment: "prod", auth: "sql", username: "sa", host: "srv", ssh: { host: "bast", username: "jump", auth: "privateKey" } };
const pg: any = { id: "pg1", name: "Analytics", engine: "pg", environment: "dev", auth: "entraToken", username: "pgu", host: "pgh" };

const show = (d: any) => act(() => useUi.getState().openDialog(d));
/** The engine mark before a history entry's connection, by its accessible name. */
const historyMark = (text: RegExp) => screen.getByText(text).parentElement!.querySelector("svg[role=img]")?.getAttribute("aria-label");

// The dialogs Dialogs.tsx loads on first use (lazyDialog), loaded before the tests: what these prove is which dialog opens
// and what it shows, not how soon a busy disk gives its code (findBy waits 1 s).
beforeAll(async () => {
  await Promise.all([
    import("../../import/ImportWizardDialog"), import("../../refactor/RenameDialog"), import("../../snippets/SnippetsPanel"), import("../../settings/SettingsDialog"),
    import("../../connections/GroupManager"), import("../../connections/MoveToGroup"), import("../../editor/ColumnPickerDialog"),
  ]);
}, 60_000);

beforeEach(() => {
  vi.clearAllMocks();
  useUi.setState({ dialogs: [], toasts: [] });
  useProfiles.setState({ profiles: [ms, pg], groups: [] });
  useSnapshots.setState({ entries: {} });
  useTabs.setState({ tabs: { t1: { id: "t1", title: "one.sql" } as any }, order: ["t1"], activeId: "t1" });
  useSettings.setState({ keybindings: {} } as any);
});
afterEach(() => { cleanup(); vi.useRealTimers(); });

describe("Dialogs host", () => {
  it("renders nothing without dialogs and one view per open dialog", () => {
    const { container } = render(<Dialogs />);
    expect(container).toBeEmptyDOMElement();
    show({ kind: "connect" });
    show({ kind: "profile", profileId: "ms1", preset: "pg" });
    expect(screen.getByText("connect-dialog")).toBeInTheDocument();
    expect(screen.getByText(/profile-editor ms1 pg/)).toBeInTheDocument();
  });
  it("closing a dialog removes only that one", async () => {
    render(<Dialogs />);
    show({ kind: "connect" });
    show({ kind: "profile" });
    // fireEvent is synchronous: userEvent's awaited click could outlast the 130 ms exit on a slow runner, so the dialog
    // was already gone when the inert check ran (CI run 43701917547, macos-15-intel).
    fireEvent.click(screen.getByText("connect-dialog"));
    expect(screen.getByText("connect-dialog").closest("[inert][data-q-exiting]")).not.toBeNull();
    await waitFor(() => expect(screen.queryByText("connect-dialog")).toBeNull());
    expect(screen.getByText(/profile-editor/)).toBeInTheDocument();
  });
  it("an editor opened from the Connect dialog brings it back after a save, on the saved profile; others don't", async () => {
    render(<Dialogs />);
    show({ kind: "profile", profileId: "ms1", fromConnect: true });
    await userEvent.setup().click(screen.getByText("save-profile"));
    expect(useUi.getState().dialogs).toEqual([{ kind: "connect", focus: "saved1" }]);
    cleanup();
    act(() => useUi.setState({ dialogs: [] }));
    render(<Dialogs />);
    show({ kind: "profile", profileId: "ms1" });
    await userEvent.setup().click(screen.getByText("save-profile"));
    expect(useUi.getState().dialogs).toEqual([]);
  });
  it("routes grid dialogs and lazily loaded wizards", async () => {
    render(<Dialogs />);
    show({ kind: "gridPreview" });
    show({ kind: "gridConflicts" });
    show({ kind: "gridPending" });
    show({ kind: "import", profileId: "ms1", database: "d" });
    show({ kind: "rename" });
    show({ kind: "snippets" });
    show({ kind: "snippetEdit", snippet: { id: "", title: "", prefix: "pfx", body: "", tags: [], updatedAt: 0, builtIn: false } });
    expect(screen.getByText("grid-preview")).toBeInTheDocument();
    expect(screen.getByText("grid-conflicts")).toBeInTheDocument();
    expect(screen.getByText("grid-pending")).toBeInTheDocument();
    expect(await screen.findByText("import-wizard")).toBeInTheDocument();
    expect(await screen.findByText("rename-dialog")).toBeInTheDocument();
    expect(await screen.findByText("Snippets")).toBeInTheDocument();
    expect(await screen.findByText("New snippet")).toBeInTheDocument();
  });
});

describe("confirm", () => {
  it("OK / Cancel / Enter / Escape resolve true / false", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "confirm", title: "Sure?", body: "Really do it", ok: "Do it", resolve });
    expect(screen.getByText("Really do it")).toBeInTheDocument();
    expect(screen.getByRole("dialog", { name: "Sure?" })).toHaveFocus();
    fireEvent.keyDown(screen.getByRole("dialog"), { key: "Enter" });
    expect(resolve).toHaveBeenLastCalledWith(true);
    const user = userEvent.setup();
    await user.click(screen.getByText("Do it"));
    expect(resolve).toHaveBeenLastCalledWith(true);
    await user.click(screen.getByText("Cancel"));
    expect(resolve).toHaveBeenLastCalledWith(false);
    fireEvent.keyDown(window, { key: "Escape" });
    expect(resolve).toHaveBeenLastCalledWith(false);
  });
  // M19: Enter confirmed whatever had focus, and a danger confirm opened on itself (disconnect and roll back, delete
  // profile, close tabs with unsaved SQL, EXPLAIN ANALYZE, quit with unsaved work).
  it("Enter on a focused Cancel cancels", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "confirm", title: "Sure?", body: "b", ok: "Do it", resolve });
    screen.getByText("Cancel").focus();
    await userEvent.setup().keyboard("{Enter}");
    expect(resolve).toHaveBeenCalledTimes(1);
    expect(resolve).toHaveBeenLastCalledWith(false);
  });
  it("a danger confirm is an alertdialog that opens on Cancel: Enter right after it opens cancels", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "confirm", title: "Disconnect and roll back?", body: "b", ok: "Disconnect", danger: true, resolve });
    expect(screen.getByRole("alertdialog", { name: "Disconnect and roll back?" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Cancel" })).toHaveFocus();
    await userEvent.setup().keyboard("{Enter}");
    expect(resolve).toHaveBeenCalledTimes(1);
    expect(resolve).toHaveBeenLastCalledWith(false);
    fireEvent.keyDown(screen.getByRole("alertdialog"), { key: "Enter" });
    expect(resolve).not.toHaveBeenCalledWith(true);
  });
  it("defaults the button label to OK", () => {
    render(<Dialogs />);
    show({ kind: "confirm", title: "T", body: "B", resolve: vi.fn() });
    expect(screen.getByText("OK")).toBeInTheDocument();
  });
  it("backdrop click cancels; only the topmost modal reacts to Escape", async () => {
    const lower = vi.fn();
    const upper = vi.fn();
    const { container } = render(<Dialogs />);
    show({ kind: "confirm", title: "A", body: "lower", resolve: lower });
    show({ kind: "confirm", title: "B", body: "upper", resolve: upper });
    fireEvent.keyDown(window, { key: "Escape" });
    expect(upper).toHaveBeenCalledWith(false);
    expect(lower).not.toHaveBeenCalled();
    fireEvent.mouseDown(container.querySelector(".q-modal-backdrop")!);
    expect(lower).toHaveBeenCalledWith(false);
  });
});

describe("password", () => {
  const open = (extra: any = {}) => {
    const resolve = vi.fn();
    show({ kind: "password", profileId: "ms1", resolve, ...extra });
    return resolve;
  };
  it("saves to the keyring and resolves undefined (Rust injects it)", async () => {
    render(<Dialogs />);
    const resolve = open();
    const user = userEvent.setup();
    expect(screen.getByText("Sign in — Sales")).toBeInTheDocument();
    expect(screen.getByText("sa@srv")).toBeInTheDocument();
    await user.type(document.querySelector("input[type=password]")!, "pw");
    await user.click(screen.getByText("Connect"));
    expect(h.shell.secretSet).toHaveBeenCalledWith("ms1", "pw");
    expect(resolve).toHaveBeenCalledWith(undefined);
  });
  it("one connection saves its policy and caches the password", async () => {
    render(<Dialogs />);
    const resolve = open();
    const user = userEvent.setup();
    const save = vi.spyOn(useProfiles.getState(), "save").mockResolvedValue({ ...ms, passwordRetention: "once" });
    await user.selectOptions(screen.getByLabelText("Remember password"), "once");
    await user.type(document.querySelector("input[type=password]")!, "pw{Enter}");
    await waitFor(() => expect(resolve).toHaveBeenCalledWith(undefined));
    expect(save).toHaveBeenCalledWith(expect.objectContaining({ passwordRetention: "once" }));
    expect(h.shell.secretSet).toHaveBeenCalledWith("ms1", "pw");
    save.mockRestore();
  });
  it("keeps the prompt open and warns when remembering fails", async () => {
    h.shell.secretSet.mockRejectedValueOnce(new Error("no keyring"));
    render(<Dialogs />);
    const resolve = open();
    const user = userEvent.setup();
    await user.type(document.querySelector("input[type=password]")!, "pw");
    await user.click(screen.getByText("Connect"));
    expect(resolve).not.toHaveBeenCalled();
    expect(useUi.getState().toasts[0].text).toMatch(/Could not remember password: no keyring/);
  });
  it.each([["mssql", undefined, false], ["cassandra", undefined, true], ["cassandra", "Sign-in failed", false]] as const)(
    "says where to turn the sign-in off, for Cassandra and until a password was refused (%s, %s)", (engine, error, shown) => {
      const profiles = useProfiles.getState().profiles;
      useProfiles.setState({ profiles: [...profiles, { ...ms, id: "x1", engine } as typeof ms] });
      render(<Dialogs />);
      open({ profileId: "x1", error });
      expect(!!screen.queryByText(/asks for no sign-in/)).toBe(shown);
      act(() => useProfiles.setState({ profiles }));
    });
  it("cancel resolves null; an error banner and token label are shown", async () => {
    render(<Dialogs />);
    const resolve = open({ profileId: "pg1", error: "Login failed" });
    expect(screen.getByText("Login failed")).toBeInTheDocument();
    expect(screen.getByText("Access token")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByText("Cancel"));
    expect(resolve).toHaveBeenCalledWith(null);
  });
  it("SSH secret uses its own keyring account and key-passphrase label", async () => {
    render(<Dialogs />);
    const resolve = open({ ssh: true });
    expect(screen.getByText("SSH tunnel — Sales")).toBeInTheDocument();
    expect(screen.getByText("jump@bast")).toBeInTheDocument();
    expect(screen.getByText("Key passphrase")).toBeInTheDocument();
    const user = userEvent.setup();
    await user.type(document.querySelector("input[type=password]")!, "pp");
    await user.click(screen.getByText("Connect"));
    expect(h.shell.secretSet).toHaveBeenCalledWith("ms1:ssh", "pp");
    expect(resolve).toHaveBeenCalled();
  });
  it("SSH password label for password-auth tunnels", () => {
    useProfiles.setState({ profiles: [{ ...ms, ssh: { ...ms.ssh, auth: "password" } }, pg] });
    render(<Dialogs />);
    open({ ssh: true });
    expect(screen.getByText("SSH password")).toBeInTheDocument();
  });
});

describe("hostKey", () => {
  const key = { host: "bast", port: 22, algorithm: "ssh-ed25519", fingerprint: "AAA" };
  it("a new key asks for trust and shows the fingerprint", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "hostKey", hostKey: key, resolve });
    expect(screen.getByText("Trust this SSH server?")).toBeInTheDocument();
    expect(screen.getByText("SHA256:AAA")).toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByText("Trust and connect"));
    expect(resolve).toHaveBeenCalledWith(true);
    await user.click(screen.getByText("Cancel"));
    expect(resolve).toHaveBeenLastCalledWith(false);
  });
  it("a changed key is a danger warning that shows both fingerprints", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "hostKey", hostKey: { ...key, previousFingerprint: "OLD" }, resolve });
    expect(screen.getByText("⚠ SSH HOST KEY CHANGED")).toBeInTheDocument();
    expect(screen.getByText(/SHA256:OLD/)).toBeInTheDocument();
    await userEvent.setup().click(screen.getByText("Trust the new key"));
    expect(resolve).toHaveBeenCalledWith(true);
  });
});

describe("guard", () => {
  const block = (reason: string, findings: any[] = [{ description: "DELETE without WHERE", line: 3, statement: "DELETE FROM t" }, { description: "second", line: 0 }]) => ({
    reason, profileName: "Sales", server: "srv", database: null, findings,
  });
  it.each([
    ["destructive", "⚠ Destructive statement on PRODUCTION", /AST analysis/, "Confirm & run on PROD"],
    ["prodWrite", "⚠ Data change on PRODUCTION", /about to write data/, "Write to PROD"],
    ["prodFirstRun", "⚠ First query on PRODUCTION", /first query on this/, "Continue on PROD"],
  ])("%s block", async (reason, title, body, confirmLabel) => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "guard", block: block(reason), resolve });
    expect(screen.getByText(title)).toBeInTheDocument();
    expect(screen.getByText(body)).toBeInTheDocument();
    expect(screen.getByText("(default)")).toBeInTheDocument();
    expect(screen.getByText("DELETE FROM t")).toBeInTheDocument();
    expect(screen.getByText("(line 3)")).toBeInTheDocument();
    expect(screen.queryByText("(line 0)")).toBeNull();
    if (reason === "prodFirstRun") expect(screen.getByText(/Shown once per database in Strict safety mode/)).toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: confirmLabel }));
    expect(resolve).toHaveBeenCalledWith(true);
    await user.click(screen.getByRole("button", { name: "Cancel (Esc)" }));
    expect(resolve).toHaveBeenLastCalledWith(false);
  });

  it.each([["Each write takes effect at once and cannot be rolled back.", 1], [undefined, 0]])("shows the engine's note about its writes: %s", (note, shown) => {
    render(<Dialogs />);
    show({ kind: "guard", block: block("destructive"), note, resolve: vi.fn() });
    expect(screen.getByText("⚠ Destructive statement on PRODUCTION")).toBeInTheDocument();
    expect(screen.queryAllByText(/^Each write takes effect at once and cannot be rolled back\.$/)).toHaveLength(shown);
  });

  it("Safety settings link cancels the blocked run and opens Production confirmations once even on rapid clicks", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "guard", block: block("prodFirstRun", undefined as any), resolve });
    const btn = screen.getByRole("button", { name: "Safety settings…" });
    fireEvent.click(btn);
    fireEvent.click(btn);
    expect(resolve).toHaveBeenCalledTimes(1);
    expect(resolve).toHaveBeenCalledWith(false);
    expect(useUi.getState().dialogs.filter((d) => d.kind === "settings")).toEqual([
      { kind: "settings", page: "execution", focus: "prodConfirmations" },
    ]);
  });

  it("combined grid delete block shows the destructive data change heading", () => {
    render(<Dialogs />);
    show({
      kind: "guard",
      block: block("destructive", [
        { rule: "gridEdit", description: "Writes the staged grid changes", line: 0, statement: "Grid changes to dbo.t" },
        { rule: "delete", description: "Deletes 2 row(s) from dbo.t", line: 0, statement: "DELETE 2 row(s) FROM dbo.t" },
      ]),
      resolve: vi.fn(),
    });
    expect(screen.getByText("⚠ Destructive data change on PRODUCTION")).toBeInTheDocument();
    expect(screen.getByText(/about to delete data/)).toBeInTheDocument();
  });
});

describe("transaction dialogs", () => {
  it("txClose offers cancel / roll back / commit, with Cancel as the default and no way to keep the transaction (D21)", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "txClose", tabId: "t1", resolve });
    expect(screen.getByText("one")).toBeInTheDocument();
    expect(screen.queryByText(/Keep open/)).toBeNull();
    expect(screen.getByRole("button", { name: "Cancel" })).toHaveFocus();
    const user = userEvent.setup();
    for (const [label, v] of [["Cancel", "cancel"], ["Roll back and close", "rollback"], ["Commit and close", "commit"]]) {
      await user.click(screen.getByRole("button", { name: label }));
      expect(resolve).toHaveBeenLastCalledWith(v);
    }
    expect(resolve).toHaveBeenCalledTimes(3);
  });
  it("txClose names the server and how long the transaction has been open", () => {
    useTabs.getState().update("t1", { profileId: "ms1", database: "Billing", txState: "open", txStartedAt: Date.now() - 12 * 60_000 - 5_000, spid: 53 });
    render(<Dialogs />);
    show({ kind: "txClose", tabId: "t1", resolve: vi.fn() });
    expect(screen.getByText(/open for 12 min \(SPID 53\)/)).toBeInTheDocument();
    expect(screen.getByTestId("server-chip")).toBeInTheDocument();
  });
  it("txClose for an unknown state says the transaction may be open (M9)", () => {
    useTabs.getState().update("t1", { txState: "unknown" });
    render(<Dialogs />);
    show({ kind: "txClose", tabId: "t1", resolve: vi.fn() });
    expect(screen.getByText("Close a tab that may have an open transaction?")).toBeInTheDocument();
    expect(screen.getByText(/could not read whether this tab's transaction is still open/)).toBeInTheDocument();
  });
  it("txClose and busyClose asked while quitting say quit, and Cancel keeps Querithm open (H4)", async () => {
    useTabs.getState().update("t1", { txState: "open" });
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "txClose", tabId: "t1", quit: true, resolve });
    expect(screen.getByText(/Quit Querithm\? A tab has an open transaction/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Roll back and quit" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Cancel" })).toHaveFocus();
    await userEvent.setup().click(screen.getByRole("button", { name: "Commit and quit" }));
    expect(resolve).toHaveBeenLastCalledWith("commit");
    act(() => useUi.setState({ dialogs: [] }));
    show({ kind: "busyClose", tabId: "t1", quit: true, resolve });
    expect(screen.getByRole("button", { name: "Keep Querithm open" })).toHaveFocus();
    expect(screen.getByRole("button", { name: "Cancel query and quit" })).toBeInTheDocument();
  });
  it("busyClose: Keep tab is the default; the other button cancels the query and closes (D20)", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "busyClose", tabId: "t1", resolve });
    expect(screen.getByText("Cancel the running query?")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Keep tab" })).toHaveFocus();
    const user = userEvent.setup();
    await user.keyboard("{Enter}");
    expect(resolve).toHaveBeenLastCalledWith(false);
    await user.click(screen.getByRole("button", { name: "Cancel query and close" }));
    expect(resolve).toHaveBeenLastCalledWith(true);
  });
  it("txSwitch: Stay or discard", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "txSwitch", tabId: "t1", resolve });
    const user = userEvent.setup();
    expect(screen.getByRole("button", { name: "Stay" })).toHaveFocus();
    await user.click(screen.getByText("Stay"));
    expect(resolve).toHaveBeenLastCalledWith(false);
    await user.click(screen.getByText("Switch and discard the transaction"));
    expect(resolve).toHaveBeenLastCalledWith(true);
  });
});

describe("params", () => {
  it("collects values, types and NULL flags; type is undefined when blank", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "params", names: ["@a", "@b"], resolve });
    const inputs = screen.getAllByRole("textbox");
    const user = userEvent.setup();
    await user.type(inputs[0], "5");
    await user.type(inputs[1], "int");
    const nulls = screen.getAllByLabelText("NULL");
    await user.click(nulls[1]);
    expect(inputs[2]).toBeDisabled();
    await user.click(screen.getByText("Execute"));
    expect(resolve).toHaveBeenCalledWith([
      { name: "@a", value: "5", isNull: false, type: "int" },
      { name: "@b", value: "", isNull: true, type: undefined },
    ]);
  });
  it("Cancel and Escape resolve null; Enter executes", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "params", names: ["@a"], resolve });
    await userEvent.setup().click(screen.getByText("Cancel"));
    expect(resolve).toHaveBeenLastCalledWith(null);
    fireEvent.keyDown(window, { key: "Enter" });
    expect(resolve).toHaveBeenLastCalledWith([{ name: "@a", value: "", isNull: false, type: undefined }]);
  });
  it("Oracle (D4 S06): asks for :name values only, says they bind as text, and never sends a type", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "params", names: [":dept", ":1"], dialect: "oracle", resolve });
    expect(screen.getByText(/bound as text \(VARCHAR2\)/)).toBeTruthy();
    expect(screen.queryByPlaceholderText("type (optional)")).toBeNull();
    const user = userEvent.setup();
    await user.type(screen.getByLabelText("Value of :dept"), "10");
    await user.click(screen.getAllByLabelText("NULL")[1]);
    await user.click(screen.getByText("Execute"));
    expect(resolve).toHaveBeenCalledWith([
      { name: ":dept", value: "10", isNull: false, type: undefined },
      { name: ":1", value: "", isNull: true, type: undefined },
    ]);
  });
});

describe("diff", () => {
  const diff = (extra: any = {}) => ({ kind: "diff", title: "Compare", left: "a", right: "b", leftTitle: "SERVER", rightTitle: "LOCAL", language: "sql", ...extra });
  // A changed line (3 → 3–4), a removal after line 10 (orig 11–13), new lines 20–22.
  const three = [change(3, 3, 3, 4), change(11, 13, 10, 0), change(19, 0, 20, 22)];
  beforeEach(() => {
    diffs.listeners.clear();
    for (const side of [left, right]) { side.actions.clear(); side.closes.clear(); }
    diffs.changes = [];
    diffs.line = 1;
    leftLine = 1;
    left.focused = right.focused = false;
    left.marks = [];
    right.marks = [];
    right.getContainerDomNode().style.visibility = "";
    useSettings.setState({ diffLayout: "sideBySide" } as any);
  });
  const counter = () => screen.getByRole("status").textContent;
  const createdWith = () => h.createDiff.mock.lastCall![1];

  it("creates a Monaco diff editor with both texts and disposes it on close", () => {
    const { unmount } = render(<Dialogs />);
    show(diff());
    expect(h.createDiff).toHaveBeenCalled();
    expect(h.createModel).toHaveBeenCalledWith("a", "sql");
    expect(h.createModel).toHaveBeenCalledWith("b", "sql");
    expect(h.diff.setModel).toHaveBeenCalled();
    expect(screen.getByText("SERVER")).toBeInTheDocument();
    expect(diffs.listeners.size).toBe(1);
    unmount();
    expect(h.diff.dispose).toHaveBeenCalled();
    expect(diffs.listeners.size).toBe(0);
  });
  it("informational diff: Close dismisses the dialog itself", async () => {
    render(<Dialogs />);
    show(diff());
    expect(screen.queryByText("Overwrite")).toBeNull();
    await userEvent.setup().click(screen.getByText("Close"));
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
  it("confirming diff resolves with the choice; whitespace toggle updates the editor", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show(diff({ resolve, okLabel: "Overwrite Server Version" }));
    expect(createdWith()).toMatchObject({ ignoreTrimWhitespace: true });
    const user = userEvent.setup();
    await user.click(screen.getByLabelText("Ignore whitespace"));
    expect(h.diff.updateOptions).toHaveBeenLastCalledWith({ ignoreTrimWhitespace: false });
    await user.click(screen.getByText("Overwrite Server Version"));
    expect(resolve).toHaveBeenLastCalledWith(true);
    await user.click(screen.getByText("Cancel"));
    expect(resolve).toHaveBeenLastCalledWith(false);
  });
  it("a whitespace-only difference shown on request opens with Ignore whitespace off", () => {
    render(<Dialogs />);
    show(diff({ showWhitespace: true }));
    expect(createdWith()).toMatchObject({ ignoreTrimWhitespace: false });
    expect(screen.getByLabelText("Ignore whitespace")).not.toBeChecked();
  });

  it("opens on the first change once the diff is computed; until then it stays at the top and waits on nothing", () => {
    render(<Dialogs />);
    show(diff());
    expect(counter()).toBe("Comparing…");
    expect(right.revealLinesInCenter).not.toHaveBeenCalled();
    expect(screen.getByText("↓ Next")).toBeDisabled();
    computed(three);
    expect(right.setPosition).toHaveBeenLastCalledWith({ lineNumber: 3, column: 1 });
    expect(right.revealLinesInCenter).toHaveBeenLastCalledWith(3, 4);
    expect(counter()).toBe("Change 1 of 3");
    // Later updates (whitespace toggled, a layout) never move the view again by themselves.
    right.revealLinesInCenter.mockClear();
    computed(three);
    expect(right.revealLinesInCenter).not.toHaveBeenCalled();
    expect(counter()).toBe("Change 1 of 3");
  });
  it("a diff with no changes says so; the first change to come later is the one it opens on", () => {
    render(<Dialogs />);
    show(diff());
    computed([]);
    expect(counter()).toBe("No changes (whitespace ignored)");
    expect(right.revealLinesInCenter).not.toHaveBeenCalled();
    computed([change(5, 5, 5, 5)]);
    expect(right.revealLinesInCenter).toHaveBeenLastCalledWith(5, 5);
    expect(counter()).toBe("Change 1 of 1");
  });

  it("Next and Previous step through the changes with a counter and wrap at the ends", async () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    const user = userEvent.setup();
    const steps: [string, number, string][] = [
      ["↓ Next", 11, "Change 2 of 3"], // a removal: the line after it
      ["↓ Next", 20, "Change 3 of 3"],
      ["↓ Next", 3, "Change 1 of 3"], // wraps to the first
      ["↑ Previous", 20, "Change 3 of 3"], // and back to the last
      ["↑ Previous", 11, "Change 2 of 3"],
    ];
    for (const [button, line, text] of steps) {
      await user.click(screen.getByText(button));
      expect(right.setPosition).toHaveBeenLastCalledWith({ lineNumber: line, column: 1 });
      expect(counter()).toBe(text);
    }
    // From where the cursor is: a click on line 15 and Next goes to the change below it.
    diffs.line = 15;
    await user.click(screen.getByText("↓ Next"));
    expect(right.revealLinesInCenter).toHaveBeenLastCalledWith(20, 22);
    expect(counter()).toBe("Change 3 of 3");
  });
  it("a removal at the end: Next lands on the last line and then wraps to the first change (it stayed there before)", async () => {
    const lines = right.getModel;
    right.getModel = () => ({ ...lines(), getLineCount: () => 20 });
    try {
      render(<Dialogs />);
      show(diff());
      computed([change(3, 3, 3, 3), change(21, 22, 20, 0)]);
      const user = userEvent.setup();
      await user.click(screen.getByText("↓ Next"));
      expect(right.setPosition).toHaveBeenLastCalledWith({ lineNumber: 20, column: 1 });
      expect(counter()).toBe("Change 2 of 2");
      await user.click(screen.getByText("↓ Next"));
      expect(right.setPosition).toHaveBeenLastCalledWith({ lineNumber: 3, column: 1 });
      expect(counter()).toBe("Change 1 of 2");
    } finally {
      right.getModel = lines;
    }
  });
  it("F7 / Shift+F7 and Alt+F5 / Shift+Alt+F5 step from anywhere in the dialog, before Monaco and the app see them", () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    const box = document.querySelector("[data-q-modal-box]")!;
    const inner = screen.getByText("SERVER");
    const keys: [Element, Partial<KeyboardEventInit>, string][] = [
      [box, { key: "F7" }, "Change 2 of 3"],
      [inner, { key: "F7" }, "Change 3 of 3"],
      [inner, { key: "F7", shiftKey: true }, "Change 2 of 3"],
      [box, { key: "F5", altKey: true }, "Change 3 of 3"],
      [box, { key: "F5", altKey: true, shiftKey: true }, "Change 2 of 3"],
    ];
    for (const [target, init, text] of keys) {
      const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init });
      act(() => { target.dispatchEvent(e); });
      expect(e.defaultPrevented).toBe(true);
      expect(counter()).toBe(text);
    }
    // Inside Monaco's accessible diff viewer F7 stays its own (it moves the reader between changes).
    const reader = document.createElement("div");
    reader.className = "diff-review";
    box.appendChild(reader);
    const own = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, key: "F7" });
    act(() => { reader.dispatchEvent(own); });
    expect(own.defaultPrevented).toBe(false);
    reader.remove();
    // F5 alone, Ctrl+F7: not this dialog's.
    for (const init of [{ key: "F5" }, { key: "F7", ctrlKey: true }]) {
      const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init });
      act(() => { box.dispatchEvent(e); });
      expect(e.defaultPrevented).toBe(false);
    }
    expect(counter()).toBe("Change 2 of 3");
  });

  it("the summary counts added and removed lines and the changes, and follows the diff", () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    const summary = document.querySelector("[data-q-diff-summary]")!;
    const shown = () => summary.querySelector("[data-q-diff-shown]")!.textContent;
    expect(shown()).toBe("+5 −4 · 3 changes");
    // Said in words to a screen reader (the signs alone read as "plus five minus four").
    expect(summary.querySelector(".sr-only")!.textContent).toBe("5 lines added, 4 removed, 3 changes");
    // Whitespace counted again: fewer changes, and the counter no longer claims a place in the old list.
    computed([change(11, 13, 10, 0)]);
    expect(shown()).toBe("+0 −3 · 1 change");
    expect(counter()).toBe("1 change");
  });
  it("diffSummary, changeStart and stepChange", () => {
    expect(diffSummary(three)).toEqual({ added: 5, removed: 4, changes: 3 });
    expect(diffSummary([])).toEqual({ added: 0, removed: 0, changes: 0 });
    expect(three.map((c) => changeStart(c))).toEqual([3, 11, 20]);
    expect(changeStart(change(1, 2, 0, 0))).toBe(1); // a removal at the top
    expect([0, 3, 10, 11, 25].map((l) => stepChange(three, l, 1))).toEqual([0, 1, 1, 2, 0]);
    expect([0, 3, 4, 11, 25].map((l) => stepChange(three, l, -1))).toEqual([2, 2, 0, 0, 2]);
    expect(stepChange([], 1, 1)).toBe(-1);
    // A removal after the last line sits on it (line 20 of 20): Next from there goes on, it does not stay.
    const tail = [change(3, 3, 3, 3), change(21, 22, 20, 0)];
    expect(changeStart(tail[1], 20)).toBe(20);
    expect(stepChange(tail, 20, 1, 20)).toBe(0);
    expect(stepChange(tail, 3, 1, 20)).toBe(1);
    expect(stepChange(tail, 3, -1, 20)).toBe(1);
  });

  it("Show full text turns folding off; it starts folded with 3 lines around each change", async () => {
    render(<Dialogs />);
    show(diff());
    expect(createdWith()).toMatchObject({ hideUnchangedRegions: { enabled: true, contextLineCount: 3 } });
    await userEvent.setup().click(screen.getByLabelText("Show full text"));
    // The whole fold setting each time: Monaco fills a missing count with its own default.
    expect(h.diff.updateOptions).toHaveBeenLastCalledWith({ hideUnchangedRegions: { enabled: false, contextLineCount: 3, minimumLineCount: 3, revealLineCount: 20 } });
  });
  it("Side by side / Inline is saved in settings and used by the next diff dialog", async () => {
    render(<Dialogs />);
    show(diff());
    // Monaco's own switch to inline in a narrow window is off: the pressed button is what shows.
    expect(createdWith()).toMatchObject({ renderSideBySide: true, useInlineViewWhenSpaceIsLimited: false });
    expect(screen.getByText("Side by side")).toHaveAttribute("aria-pressed", "true");
    await userEvent.setup().click(screen.getByText("Inline"));
    expect(useSettings.getState().diffLayout).toBe("inline");
    expect(h.diff.updateOptions).toHaveBeenLastCalledWith({ renderSideBySide: false });
    expect(screen.getByText("Inline")).toHaveAttribute("aria-pressed", "true");
    act(() => useUi.getState().closeDialog());
    show(diff({ title: "Again" }));
    expect(createdWith()).toMatchObject({ renderSideBySide: false });
  });

  it("chips: where the server text came from, an unsaved tab, and the Production rule", () => {
    render(<Dialogs />);
    show(diff({ leftSource: "Sales / db", rightUnsaved: true, prod: true }));
    expect(document.querySelector('[data-q-diff-side="left"]')!.textContent).toBe("● SERVER · Sales / db");
    expect(document.querySelector('[data-q-diff-side="right"]')!.textContent).toBe("● LOCALunsaved");
    expect((document.querySelector("[data-q-modal-box]") as HTMLElement).style.borderTop).toContain("var(--q-env-prod)");
  });
  it("the Apply conflict on Production keeps its red border whole (no rule over its top edge)", () => {
    render(<Dialogs />);
    show(diff({ prod: true, okLabel: "Overwrite Server Version", resolve: vi.fn() }));
    expect((document.querySelector("[data-q-modal-box]") as HTMLElement).style.borderTop).toBe("");
  });
  it("Accessible view opens Monaco's line-by-line reader, which F7 no longer opens here", async () => {
    (h.diff as any).accessibleDiffViewerNext = vi.fn();
    render(<Dialogs />);
    show(diff());
    expect(screen.getByText("Accessible view")).toBeDisabled();
    computed(three);
    await userEvent.setup().click(screen.getByText("Accessible view"));
    expect((h.diff as any).accessibleDiffViewerNext).toHaveBeenCalledTimes(1);
  });
  it("no Production rule and no unsaved mark when neither applies", () => {
    render(<Dialogs />);
    show(diff());
    expect(screen.queryByText("unsaved")).toBeNull();
    expect((document.querySelector("[data-q-modal-box]") as HTMLElement).style.borderTop).toBe("");
  });

  describe("the right side is the tab's own model (Slice 3)", () => {
    const bound = { profileId: "ms1", database: "db", objectId: 7, schema: "dbo", name: "p", kind: "proc", definitionHash: "h1" };
    let tabModel: any, willDispose: (() => void) | undefined;
    beforeEach(() => {
      willDispose = undefined;
      tabModel = { id: "tab model", dispose: vi.fn(), onWillDispose: vi.fn((f: () => void) => { willDispose = f; return { dispose: () => { willDispose = undefined; } }; }) };
      h.tabModels.clear();
      h.tabModels.set("t1", tabModel);
      useTabs.setState({ tabs: { t1: { id: "t1", title: "p.sql", boundObject: bound } as any }, order: ["t1"], activeId: "t1" });
    });
    const live = (extra: any = {}) => diff({ rightTabId: "t1", bound, resolve: vi.fn(), onApply: vi.fn(), ...extra });

    it("edits land in the tab: its model is the right side, editable with revert arrows; closing disposes only the server's", () => {
      const { unmount } = render(<Dialogs />);
      show(live());
      expect(createdWith()).toMatchObject({ readOnly: false, renderMarginRevertIcon: true, renderGutterMenu: false, originalEditable: false });
      expect(h.createModel).toHaveBeenCalledTimes(1); // the server's text only
      const server = h.createModel.mock.results[0].value;
      expect(h.diff.createViewModel).toHaveBeenCalledWith({ original: server, modified: tabModel });
      const view = h.diff.createViewModel.mock.results[0].value;
      expect(h.diff.setModel).toHaveBeenCalledWith(view);
      unmount();
      expect(server.dispose).toHaveBeenCalled();
      // Our view model goes too (Monaco's own, from setModel({ original, modified }), would never be disposed and would
      // keep listening to the tab's model), after the diff editor let go of it.
      expect(view.dispose).toHaveBeenCalledTimes(1);
      expect(view.dispose.mock.invocationCallOrder[0]).toBeGreaterThan(h.diff.dispose.mock.invocationCallOrder.at(-1)!);
      // The tab keeps its model: alive, never handed to anything else (the main editor still has it), and the closed
      // diff editor (Monaco keeps it listed) lets go of it before it is disposed.
      expect(tabModel.dispose).not.toHaveBeenCalled();
      expect(h.diff.setModel).toHaveBeenCalledTimes(2);
      expect(h.diff.setModel).toHaveBeenLastCalledWith(null);
      expect(h.diff.setModel.mock.invocationCallOrder[1]).toBeLessThan(h.diff.dispose.mock.invocationCallOrder.at(-1)!);
      expect(willDispose).toBeUndefined(); // its listener is gone too
    });
    it("Enter goes on with a block comment on the tab's side, not on the server's", () => {
      const { unmount } = render(<Dialogs />);
      show(live());
      expect([...right.actions]).toMatchObject([{ id: "querithm.commentEnter", keybindings: [3], precondition: "!editorReadonly" }]);
      expect(left.actions.size).toBe(0);
      unmount();
      right.closes.forEach((c) => c()); // as Monaco's diff editor does to its two sides
      expect(right.actions.size).toBe(0);
    });
    it("Enter is Monaco's own in a compare of two copies", () => {
      render(<Dialogs />);
      show(diff());
      expect(createdWith()).toMatchObject({ readOnly: true });
      expect(right.actions.size + left.actions.size).toBe(0);
    });
    it("Reset tab to server asks first, then replaces the whole tab in one undo step", async () => {
      render(<Dialogs />);
      show(live());
      const user = userEvent.setup();
      await user.click(screen.getByText("Reset tab to server"));
      await user.click(screen.getByText("Cancel", { selector: "[role=alertdialog] button" }));
      expect(right.executeEdits).not.toHaveBeenCalled();
      await user.click(screen.getByText("Reset tab to server"));
      await user.click(screen.getAllByText("Reset tab").at(-1)!); // the cancelled question may still be leaving
      expect(right.executeEdits).toHaveBeenCalledWith("querithm.resetToServer", [{ range: { startLineNumber: 1, startColumn: 1, endLineNumber: 100, endColumn: 1 }, text: "a" }]);
      expect(right.pushUndoStop).toHaveBeenCalledTimes(2);
      expect(right.pushUndoStop.mock.invocationCallOrder[0]).toBeLessThan(right.executeEdits.mock.invocationCallOrder[0]);
      expect(right.pushUndoStop.mock.invocationCallOrder[1]).toBeGreaterThan(right.executeEdits.mock.invocationCallOrder[0]);
    });
    it("Escape in the editor is Monaco's first (a suggestion list closes, not the dialog); one Monaco leaves alone closes the dialog", () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      const inEditor = document.createElement("textarea");
      document.querySelector("[data-own-escape]")!.appendChild(inEditor);
      // Monaco handled it (its keybinding prevents the default): the dialog stays.
      inEditor.addEventListener("keydown", (e) => e.preventDefault(), { once: true });
      act(() => { inEditor.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true })); });
      expect(d.resolve).not.toHaveBeenCalled();
      // Nothing of Monaco's took it: the dialog closes.
      act(() => { inEditor.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true })); });
      expect(d.resolve).toHaveBeenCalledWith(false);
    });
    it("Escape outside the editors still closes the dialog as before", () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      act(() => { screen.getByText("↓ Next").dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true })); });
      expect(d.resolve).toHaveBeenCalledWith(false);
    });
    it("Reset is not written when the tab was bound otherwise while the question was open", async () => {
      render(<Dialogs />);
      show(live());
      const user = userEvent.setup();
      await user.click(screen.getByText("Reset tab to server"));
      useTabs.setState((s) => ({ tabs: { ...s.tabs, t1: { ...s.tabs.t1, boundObject: { ...bound, definitionHash: "h2" } } as any } }));
      await user.click(screen.getAllByText("Reset tab").at(-1)!);
      expect(right.executeEdits).not.toHaveBeenCalled();
    });
    it("Apply… closes the dialog, then runs the tab's Apply", async () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      await userEvent.setup().click(screen.getByText("Apply…"));
      expect(d.resolve).toHaveBeenCalledWith(false);
      expect(d.onApply).toHaveBeenCalledTimes(1);
      expect(d.resolve.mock.invocationCallOrder[0]).toBeLessThan(d.onApply.mock.invocationCallOrder[0]);
    });
    it("the tab closes: the dialog lets go of its model before it goes, then closes", () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      act(() => willDispose!());
      expect(h.diff.setModel).toHaveBeenLastCalledWith(null);
      expect(d.resolve).toHaveBeenCalledWith(false);
    });
    it("the tab closes and the dialog goes: the view model is disposed once, the tab's model never, and the bars of changed words go first", () => {
      const d = live();
      const { unmount } = render(<Dialogs />);
      show(d);
      computed([{ ...change(3, 3, 3, 3), charChanges: [{ originalStartLineNumber: 3, originalStartColumn: 2, originalEndLineNumber: 3, originalEndColumn: 5, modifiedStartLineNumber: 3, modifiedStartColumn: 2, modifiedEndLineNumber: 3, modifiedEndColumn: 6 }] }]);
      expect(right.marks).toHaveLength(1);
      act(() => willDispose!());
      expect(right.marks).toEqual([]);
      unmount();
      const view = h.diff.createViewModel.mock.results[0].value;
      expect(view.dispose).toHaveBeenCalledTimes(1);
      expect(tabModel.dispose).not.toHaveBeenCalled();
    });
    it("the Reset question goes with the dialog: closing the compare answers it no", async () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      await userEvent.setup().click(screen.getByText("Reset tab to server"));
      expect(screen.getByText("Reset this tab to the server's text?")).toBeInTheDocument();
      act(() => willDispose!()); // the tab closes: the compare answers no …
      act(() => useUi.getState().closeDialog(d as any)); // … and its caller closes it (as ask's resolve does)
      // The question goes with it; nothing is written.
      await waitFor(() => expect(useUi.getState().dialogs.some((x: any) => x.kind === "confirm")).toBe(false));
      expect(right.executeEdits).not.toHaveBeenCalled();
    });
    it("Escape in a Monaco hover (Ctrl+K Ctrl+I) only hides the hover: the compare stays", () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      const hover = document.createElement("div");
      hover.className = "monaco-hover";
      const link = document.createElement("a");
      hover.appendChild(link);
      document.querySelector("[data-own-escape]")!.appendChild(hover);
      act(() => { link.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true, cancelable: true })); });
      expect(d.resolve).not.toHaveBeenCalled();
    });
    it("the tab leaves the store (closed) with its model kept: the dialog closes", () => {
      const d = live();
      render(<Dialogs />);
      show(d);
      act(() => useTabs.setState({ tabs: {}, order: [], activeId: undefined }));
      expect(d.resolve).toHaveBeenCalledWith(false);
    });
    it("applied or re-bound while open: says so, goes read-only, and offers no Reset or Apply (nothing written from a stale text)", () => {
      render(<Dialogs />);
      show(live());
      expect(screen.queryByRole("alert")).toBeNull();
      act(() => useTabs.getState().update("t1", { boundObject: { ...bound, definitionHash: "h2" } } as any));
      expect(screen.getByRole("alert").textContent).toMatch(/applied or bound to another object/);
      expect(h.diff.updateOptions).toHaveBeenLastCalledWith({ readOnly: true, renderMarginRevertIcon: false });
      expect(screen.queryByText("Reset tab to server")).toBeNull();
      expect(screen.queryByText("Apply…")).toBeNull();
    });
    it("an Apply still checking that finds the object by a new id leaves the compare editable: the definition is the same", () => {
      render(<Dialogs />);
      show(live());
      act(() => useTabs.getState().update("t1", { boundObject: { ...bound, objectId: 9 } } as any));
      expect(screen.queryByRole("alert")).toBeNull();
      expect(screen.getByText("Reset tab to server")).toBeInTheDocument();
    });
    it("a read-only tab: the right side stays read-only, no revert arrows, no Reset or Apply", () => {
      useTabs.getState().update("t1", { readOnly: true } as any);
      render(<Dialogs />);
      show(live());
      expect(createdWith()).toMatchObject({ readOnly: true, renderMarginRevertIcon: false });
      expect(screen.queryByText("Reset tab to server")).toBeNull();
    });
    it("unsaved follows the tab's file while the dialog is open", () => {
      render(<Dialogs />);
      show(live());
      expect(screen.queryByText("unsaved")).toBeNull();
      act(() => useTabs.getState().update("t1", { filePath: "C:/w/p.sql", dirty: true } as any));
      expect(screen.getByText("unsaved")).toBeInTheDocument();
    });
    it("the Apply conflict (no tab) stays a read-only copy with no arrows", () => {
      render(<Dialogs />);
      show(diff({ okLabel: "Overwrite Server Version", resolve: vi.fn() }));
      expect(createdWith()).toMatchObject({ readOnly: true, renderMarginRevertIcon: false });
      expect(h.createModel).toHaveBeenCalledTimes(2);
      expect(screen.queryByText("Reset tab to server")).toBeNull();
    });
  });

  it("opens on the change a quick-diff bar was clicked at, not the first", () => {
    render(<Dialogs />);
    show(diff({ revealLine: 21 }));
    computed(three);
    expect(right.revealLinesInCenter).toHaveBeenLastCalledWith(20, 22);
    expect(counter()).toBe("Change 3 of 3");
  });
  it("changeAt: the change that holds the line, else the next one, else the last", () => {
    expect([3, 4, 10, 11, 21, 30].map((l) => changeAt(three, l))).toEqual([0, 0, 1, 1, 2, 2]);
    expect(changeAt([], 5)).toBe(-1);
  });
  it("Next and Previous step from the cursor of the side the user is in", async () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    // The left side has focus, its cursor on line 12 (in the removal 11–13): Next goes to the change after it there.
    left.focused = true;
    leftLine = 12;
    await userEvent.setup().click(screen.getByText("↓ Next"));
    expect(right.setPosition).toHaveBeenLastCalledWith({ lineNumber: 20, column: 1 });
    expect(counter()).toBe("Change 3 of 3");
    // The left cursor went there too (Monaco keeps each side's own): F7 again goes on, it does not stay.
    expect(left.setPosition).toHaveBeenLastCalledWith({ lineNumber: 20, column: 1 }); // lines added after left line 19
    const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, key: "F7" });
    act(() => { document.querySelector("[data-q-modal-box]")!.dispatchEvent(e); });
    expect(counter()).toBe("Change 1 of 3");
  });
  it("Next on the toolbar steps from the side clicked last, though the click on the button took the focus", async () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    act(() => left.takesFocus());
    leftLine = 12; // left.focused stays false: the button has the focus now
    await userEvent.setup().click(screen.getByText("↓ Next"));
    expect(counter()).toBe("Change 3 of 3");
    act(() => right.takesFocus());
    diffs.line = 1;
    await userEvent.setup().click(screen.getByText("↓ Next"));
    expect(counter()).toBe("Change 1 of 3");
  });
  it("after a switch to Inline, Next steps from the right side's cursor: the left one is not seen there", async () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    act(() => left.takesFocus());
    leftLine = 12;
    diffs.line = 1;
    const user = userEvent.setup();
    await user.click(screen.getByText("Inline"));
    await user.click(screen.getByText("↓ Next"));
    expect(counter()).toBe("Change 1 of 3");
  });
  it("a cursor moved by the user, on either side, takes the counter's place away; a step puts it back", async () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    expect(counter()).toBe("Change 1 of 3");
    act(() => right.userMoves(50));
    expect(counter()).toBe("3 changes");
    await userEvent.setup().click(screen.getByText("↓ Next"));
    expect(counter()).toBe("Change 1 of 3"); // the first change below line 50 wraps to the top
    act(() => left.userMoves(2));
    expect(counter()).toBe("3 changes");
  });
  it("while the accessible diff viewer shows, Next and Previous are off and F7 moves its reader, not the hidden editor", async () => {
    render(<Dialogs />);
    show(diff());
    computed(three);
    // Monaco hides both editors while its viewer shows (visibility on their containers).
    await act(async () => { right.getContainerDomNode().style.visibility = "hidden"; await Promise.resolve(); });
    await waitFor(() => expect(screen.getByText("↓ Next")).toBeDisabled());
    expect(screen.getByText("↑ Previous")).toBeDisabled();
    right.setPosition.mockClear();
    const box = document.querySelector("[data-q-modal-box]")!;
    for (const init of [{ key: "F7" }, { key: "F7", shiftKey: true }]) {
      const e = new KeyboardEvent("keydown", { bubbles: true, cancelable: true, ...init });
      act(() => { box.dispatchEvent(e); });
      expect(e.defaultPrevented).toBe(true);
    }
    expect((h.diff as any).accessibleDiffViewerNext).toHaveBeenCalledTimes(1);
    expect((h.diff as any).accessibleDiffViewerPrev).toHaveBeenCalledTimes(1);
    expect(right.setPosition).not.toHaveBeenCalled();
    expect(counter()).toBe("Change 1 of 3");
    await act(async () => { right.getContainerDomNode().style.visibility = "visible"; await Promise.resolve(); });
    await waitFor(() => expect(screen.getByText("↓ Next")).toBeEnabled());
  });
  it("changed words: a part of one line is marked on its side; a block of new lines and a whole line are not", () => {
    render(<Dialogs />);
    show(diff());
    const word = (ol: number, oc1: number, oc2: number, ml: number, mc1: number, mc2: number) => ({
      originalStartLineNumber: ol, originalStartColumn: oc1, originalEndLineNumber: ol, originalEndColumn: oc2,
      modifiedStartLineNumber: ml, modifiedStartColumn: mc1, modifiedEndLineNumber: ml, modifiedEndColumn: mc2,
    });
    computed([
      // Line 3: "Total" became "Amount".
      { ...change(3, 3, 3, 3), charChanges: [word(3, 8, 13, 3, 8, 14)] },
      // A changed line 5 that also grew lines 6–9: the part spanning lines is a block.
      { ...change(5, 5, 5, 9), charChanges: [{ ...word(5, 1, 41, 5, 1, 41), modifiedEndLineNumber: 9 }] },
      // A line rewritten whole (columns 1 to its end, 41 here): no word to point at.
      { ...change(12, 12, 16, 16), charChanges: [word(12, 1, 41, 16, 1, 41)] },
      // New lines only: Monaco's word marks would stripe them; ours never start there.
      change(19, 0, 20, 22),
    ]);
    expect(left.marks).toEqual([{ range: { startLineNumber: 3, startColumn: 8, endLineNumber: 3, endColumn: 13 }, options: { inlineClassName: "q-diff-word-remove" } }]);
    expect(right.marks).toEqual([{ range: { startLineNumber: 3, startColumn: 8, endLineNumber: 3, endColumn: 14 }, options: { inlineClassName: "q-diff-word-insert" } }]);
  });
  it("changedWords leaves out a side with no lines and an empty part", () => {
    const w = { originalStartLineNumber: 2, originalStartColumn: 4, originalEndLineNumber: 2, originalEndColumn: 4, modifiedStartLineNumber: 2, modifiedStartColumn: 4, modifiedEndLineNumber: 2, modifiedEndColumn: 9 };
    const marks = changedWords([{ ...change(2, 2, 2, 2), charChanges: [w] }], () => 40);
    expect(marks.original).toEqual([]); // a pure insertion inside the line: nothing to mark on the left
    expect(marks.modified).toEqual([{ line: 2, start: 4, end: 9 }]);
  });

  // Compare is engine-neutral but for the language id: every engine's opens, steps and counts.
  it.each(Object.keys(ENGINES))("%s: the compare opens in the engine's language and steps and counts its changes", async (engine) => {
    const language = languageOf(engine as any);
    render(<Dialogs />);
    show(diff({ language }));
    expect(h.createModel).toHaveBeenCalledWith("a", language);
    expect(h.createModel).toHaveBeenCalledWith("b", language);
    computed(three);
    expect(counter()).toBe("Change 1 of 3");
    await userEvent.setup().click(screen.getByText("↓ Next"));
    expect(counter()).toBe("Change 2 of 3");
    expect(document.querySelector("[data-q-diff-shown]")!.textContent).toBe("+5 −4 · 3 changes");
  });
});

describe("execProc (both engines)", () => {
  const params = [
    { name: "@id", type: "int", ordinal: 1, output: false, hasDefault: false },
    { name: "@name", type: "nvarchar(50)", ordinal: 2, output: false, hasDefault: true },
    { name: "@out", type: "int", ordinal: 3, output: true, hasDefault: false },
  ];
  const seed = (profileId: string, database: string, kind: string, ps: any[]) =>
    useSnapshots.setState({
      entries: { [`${profileId}|${database}`]: { key: `${profileId}|${database}`, profileId, database, status: "ready", index: { byId: new Map([[9, { id: 9, schema: "dbo", name: "p", kind, params: ps }]]) } as any, version: 1 } as any },
    });
  const open = () => show({ kind: "execProc", profileId: "ms1", database: "db", objectId: 9 });

  it("shows a message while the object is not cached", () => {
    render(<Dialogs />);
    open();
    expect(screen.getByText(/not in the metadata cache/)).toBeInTheDocument();
  });
  it("shows 'No parameters.' for parameterless objects", () => {
    seed("ms1", "db", "proc", []);
    render(<Dialogs />);
    open();
    expect(screen.getByText("No parameters.")).toBeInTheDocument();
  });
  it("M19: without parameters it opens on Cancel, so Enter does not run the procedure; with them Enter in a field runs it", async () => {
    seed("ms1", "db", "proc", []);
    render(<Dialogs />);
    open();
    expect(screen.getByRole("alertdialog", { name: "Execute dbo.p" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Cancel" })).toHaveFocus();
    const user = userEvent.setup();
    await user.keyboard("{Enter}");
    expect(useUi.getState().dialogs).toHaveLength(0);
    expect(h.a.newQueryTab).not.toHaveBeenCalled();
    seed("ms1", "db", "proc", params);
    open();
    expect(screen.getAllByRole("textbox")[0]).toHaveFocus();
    await user.keyboard("1{Enter}");
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toContain("@id = 1");
  });
  it("says which environment, server and database Execute runs on", () => {
    seed("ms1", "db", "proc", []);
    render(<Dialogs />);
    open();
    const chip = screen.getByTestId("server-chip");
    expect(chip.title).toBe("PROD Sales › db");
    expect(chip.querySelector("[data-env]")?.textContent).toBe("PROD");
  });
  it("SQL Server proc: DECLAREs OUTPUT params, EXECs with typed literals, selects outputs, runs after a delay", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    seed("ms1", "db", "proc", params);
    render(<Dialogs />);
    open();
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    const boxes = screen.getAllByRole("textbox");
    await user.type(boxes[0], "42");
    expect(boxes[1]).toBeDisabled(); // @name has a default: starts as "use default"
    await user.click(screen.getByLabelText("default"));
    await user.type(boxes[1], "O'Brien");
    await user.click(screen.getByText("Execute"));
    const call = (h.a.newQueryTab.mock.calls[0] as any[])[0] as any;
    expect(call.title).toBe("EXEC p.sql");
    expect(call.text).toBe("DECLARE @out int;\nEXEC [dbo].[p]\n    @id = 42,\n    @name = N'O''Brien',\n    @out = @out OUTPUT;\nSELECT @out AS [out];\n");
    expect(useUi.getState().dialogs).toHaveLength(0);
    await act(async () => { vi.advanceTimersByTime(50); });
    expect(h.a.runQuery).toHaveBeenCalledWith("newtab");
  });
  it("SQL Server proc: a parameter with a default left as default is omitted; NULL is passed otherwise", async () => {
    seed("ms1", "db", "proc", params);
    render(<Dialogs />);
    open();
    const user = userEvent.setup();
    const nulls = screen.getAllByRole("checkbox");
    await user.click(nulls[0]); // @id NULL
    await user.click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toContain("@id = NULL");
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).not.toContain("@name");
    expect(h.a.runQuery).not.toHaveBeenCalled();
  });
  it.each([
    ["func", "SELECT [dbo].[p](5, NULL) AS result;"],
    ["tvf", "SELECT * FROM [dbo].[p](5, NULL);"],
  ])("SQL Server %s", async (kind, expected) => {
    seed("ms1", "db", kind, [{ name: "@a", type: "int", ordinal: 1, output: false, hasDefault: false }, { name: "@b", type: "int", ordinal: 2, output: false, hasDefault: false }]);
    render(<Dialogs />);
    open();
    const user = userEvent.setup();
    await user.type(screen.getAllByRole("textbox")[0], "5");
    await user.click(screen.getAllByRole("checkbox")[1]);
    await user.click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toContain(expected);
  });
  it("SQL Server: a ] inside the schema or the name is doubled inside the brackets (the dialect quoting table)", async () => {
    useSnapshots.setState({
      entries: { "ms1|db": { key: "ms1|db", profileId: "ms1", database: "db", status: "ready", index: { byId: new Map([[9, { id: 9, schema: "my]s", name: "odd]p", kind: "proc", params: [{ name: "@out", type: "int", ordinal: 1, output: true, hasDefault: false }] }]]) } as any, version: 1 } as any },
    });
    render(<Dialogs />);
    open();
    await userEvent.setup().click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe("DECLARE @out int;\nEXEC [my]]s].[odd]]p]\n    @out = @out OUTPUT;\nSELECT @out AS [out];\n");
  });
  it("MySQL procedure: CALL `db`.`p` with one positional argument per line; OUT parameters through user variables", async () => {
    useProfiles.setState({ profiles: [ms, pg, { id: "my1", name: "Shop", engine: "mySql", environment: "dev", auth: "password", username: "root", host: "h" }] });
    useSnapshots.setState({
      entries: { "my1|shop": { key: "my1|shop", profileId: "my1", database: "shop", status: "ready", index: { byId: new Map([[9, { id: 9, schema: "shop", name: "add`order", kind: "proc", params: [
        { name: "p_id", type: "int", ordinal: 1, output: false, hasDefault: false },
        { name: "p_note", type: "varchar(50)", ordinal: 2, output: false, hasDefault: false },
        { name: "p_total", type: "decimal(10,2)", ordinal: 3, output: true, hasDefault: false },
      ] }]]) } as any, version: 1 } as any },
    });
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "my1", database: "shop", objectId: 9 });
    const user = userEvent.setup();
    const boxes = screen.getAllByRole("textbox");
    await user.type(boxes[0], "7");
    await user.type(boxes[1], "it's C:\\x");
    await user.click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe(
      "CALL `shop`.`add``order`(\n    7,\n    'it''s C:\\\\x',\n    @p_total\n);\nSELECT @p_total AS `p_total`;\n",
    );
  });
  it("SQLite has no stored procedures: the dialog says so and offers nothing to run", () => {
    useProfiles.setState({ profiles: [ms, pg, { id: "sl1", name: "File", engine: "sqlite", environment: "dev", auth: "none" }] });
    useSnapshots.setState({
      entries: { "sl1|main": { key: "sl1|main", profileId: "sl1", database: "main", status: "ready", index: { byId: new Map([[9, { id: 9, schema: "main", name: "p", kind: "proc", params: [] }]]) } as any, version: 1 } as any },
    });
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "sl1", database: "main", objectId: 9 });
    expect(screen.getByText("SQLite has no stored procedures.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Execute" })).toBeNull();
    expect(screen.queryByRole("button", { name: "Script to new tab" })).toBeNull();
  });
  it("a routine of a schema sent by name: the form opens once its parameters are read, or says why they are not", async () => {
    // Completion Phase 2 slice 7 (store/objectDetails.ts).
    const proc = { id: 9, schema: "dbo", name: "p", kind: "proc", detailCount: 1 } as any;
    const key = "pg1|app";
    useSnapshots.setState({ entries: { [key]: { key, profileId: "pg1", database: "app", status: "fresh", version: 1, snapshot: { objects: [proc] }, index: { byId: new Map([[9, proc]]) } } as any } });
    // By its name, not "the next call": a call that an earlier test left behind took the answer on a slow computer.
    h.rpc.mockImplementation((asked: string) => (asked === "meta.objects" ? Promise.reject(new Error("the store is locked")) : Promise.resolve(undefined)));
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "pg1", database: "app", objectId: 9 });
    expect(screen.getByText("Reading the parameters…")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Execute" })).toBeNull();
    expect(await screen.findByText("The parameters could not be read: the store is locked")).toBeInTheDocument();
    h.rpc.mockResolvedValue([{ ...proc, detailCount: undefined, columns: [], params: [{ name: "p_id", type: "integer", ordinal: 1, output: false, hasDefault: false }] }]);
    const user = userEvent.setup();
    await user.click(screen.getByText("Try again"));
    await user.type(await screen.findByRole("textbox"), "7");
    await user.click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe("CALL dbo.p(p_id => 7);\n");
  });
  it("keeps the form and what was typed when the schema is read again meanwhile (review of slice 7b)", async () => {
    const key = "pg1|app";
    const proc = (o: object) => ({ id: 9, schema: "dbo", name: "p", kind: "proc", ...o }) as any;
    const put = (p: any) => act(() => useSnapshots.setState({ entries: { [key]: { key, profileId: "pg1", database: "app", status: "fresh", version: 1, snapshot: { objects: [p] }, index: { byId: new Map([[9, p]]) } } as any } }));
    put(proc({ detailCount: 1, columns: [], params: [{ name: "p_id", type: "integer", ordinal: 1, output: false, hasDefault: false }] }));
    h.rpc.mockReturnValue(new Promise(() => {}));
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "pg1", database: "app", objectId: 9 });
    const user = userEvent.setup();
    await user.type(screen.getByRole("textbox"), "7");
    put(proc({ detailCount: 1 })); // a full reload: the object came by name again
    expect(screen.getByRole("textbox")).toHaveValue("7");
    expect(screen.queryByText("Reading the parameters…")).toBeNull();
    await user.click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe("CALL dbo.p(p_id => 7);\n");
  });
  it("PostgreSQL procedure uses CALL with named arguments and plain string literals", async () => {
    seed("pg1", "app", "proc", [{ name: "p_id", type: "integer", ordinal: 1, output: false, hasDefault: false }, { name: "p_name", type: "text", ordinal: 2, output: false, hasDefault: false }]);
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "pg1", database: "app", objectId: 9 });
    const user = userEvent.setup();
    const boxes = screen.getAllByRole("textbox");
    await user.type(boxes[0], "7");
    await user.type(boxes[1], "it's");
    await user.click(screen.getByText("Script to new tab"));
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe("CALL dbo.p(p_id => 7, p_name => 'it''s');\n");
  });
  it("PostgreSQL function uses SELECT * FROM, positional args and NULL", async () => {
    seed("pg1", "app", "func", [{ name: "", type: "integer", ordinal: 1, output: false, hasDefault: false }, { name: "", type: "integer", ordinal: 2, output: false, hasDefault: false }]);
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "pg1", database: "app", objectId: 9 });
    expect(screen.getByText("$1")).toBeInTheDocument();
    await userEvent.setup().click(screen.getByText("Script to new tab"));
    // keyed by empty name: both parameters share one value slot; blank values render as NULL
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe("SELECT * FROM dbo.p(NULL, NULL);\n");
  });
  it("Oracle (D4 S11): the sidecar builds the block from the values; OUT / IN OUT take a value in, a refused one is said inline", async () => {
    useProfiles.setState({ profiles: [ms, pg, { id: "or1", name: "Ora", engine: "oracle", environment: "dev", auth: "password", username: "app", host: "h" }] });
    useSnapshots.setState({
      entries: { "or1|FREEPDB1": { key: "or1|FREEPDB1", profileId: "or1", database: "FREEPDB1", status: "ready", index: { byId: new Map([[9, { id: 9, schema: "APP", name: "P", kind: "proc", params: [
        { name: "A", type: "NUMBER", ordinal: 1, output: false, hasDefault: false },
        { name: "C", type: "NUMBER", ordinal: 2, output: true, hasDefault: false },
        { name: "E", type: "DATE", ordinal: 3, output: false, hasDefault: true },
      ] }]]) } as any, version: 1 } as any },
    });
    h.sessionFor.mockResolvedValueOnce("s-or").mockResolvedValueOnce("s-or");
    h.rpc.mockRejectedValueOnce(new Error("A: 'x' is not a number.")).mockResolvedValueOnce({ sql: "BEGIN\n  APP.P(A => 1);\nEND;\n/" });
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "or1", database: "FREEPDB1", objectId: 9 });
    expect(screen.getByText(/OUT and IN OUT values come back as a result row/)).toBeInTheDocument();
    expect(screen.getByText(/OUT \/ IN OUT/)).toBeInTheDocument();
    const user = userEvent.setup();
    await user.type(screen.getByRole("textbox", { name: "A" }), "x");
    await user.click(screen.getByText("Script to new tab"));
    expect(await screen.findByRole("alert")).toHaveTextContent("A: 'x' is not a number.");
    expect(h.a.newQueryTab).not.toHaveBeenCalled();
    expect(h.rpc).toHaveBeenLastCalledWith("meta.script", expect.objectContaining({
      sessionId: "s-or", kind: "execute",
      object: { profileId: "or1", database: "FREEPDB1", schema: "APP", name: "P", kind: "proc", objectId: 9 },
      arguments: [{ name: "A", value: { isNull: false, useDefault: false, text: "x" } }, { name: "E", value: { isNull: false, useDefault: true, text: null } }],
    }));
    // Untick C's NULL to give the IN OUT parameter its value in.
    await user.click(screen.getByRole("checkbox", { name: "C NULL" }));
    await user.type(screen.getByRole("textbox", { name: "C" }), "21");
    await user.click(screen.getByText("Script to new tab"));
    await waitFor(() => expect(h.a.newQueryTab).toHaveBeenCalled());
    expect(((h.a.newQueryTab.mock.calls[0] as any[])[0] as any).text).toBe("BEGIN\n  APP.P(A => 1);\nEND;\n/\n");
    expect((h.rpc.mock.calls.at(-1) as any[])[1].arguments).toContainEqual({ name: "C", value: { isNull: false, useDefault: false, text: "21" } });
  });
  it("Oracle: Cancel while the call is being written opens no tab and runs nothing (regression: it still executed)", async () => {
    useProfiles.setState({ profiles: [ms, pg, { id: "or1", name: "Ora", engine: "oracle", environment: "dev", auth: "password", username: "app", host: "h" }] });
    useSnapshots.setState({
      entries: { "or1|FREEPDB1": { key: "or1|FREEPDB1", profileId: "or1", database: "FREEPDB1", status: "ready", index: { byId: new Map([[9, { id: 9, schema: "APP", name: "P", kind: "proc", params: [] }]]) } as any, version: 1 } as any },
    });
    h.sessionFor.mockResolvedValueOnce("s-or");
    let answer!: (v: unknown) => void;
    h.rpc.mockImplementationOnce(() => new Promise((r) => (answer = r)));
    render(<Dialogs />);
    show({ kind: "execProc", profileId: "or1", database: "FREEPDB1", objectId: 9 });
    const user = userEvent.setup();
    await user.click(screen.getByText("Execute"));
    await waitFor(() => expect(h.rpc).toHaveBeenCalledWith("meta.script", expect.anything()));
    // The Execute button says it is preparing and keeps focus (aria-disabled); a second press sends nothing.
    expect(screen.getByText("Preparing…").closest("button")).toHaveAttribute("aria-busy", "true");
    await user.click(screen.getByText("Cancel"));
    await act(async () => answer({ sql: "BEGIN APP.P; END;" }));
    expect(h.a.newQueryTab).not.toHaveBeenCalled();
    expect(h.a.runQuery).not.toHaveBeenCalled();
  });
  it("oracleArguments: defaults as useDefault, unticked NULL as NULL, outputs only with a value", () => {
    const ps = [
      { name: "A", type: "NUMBER", ordinal: 1, output: false, hasDefault: false },
      { name: "B", type: "NUMBER", ordinal: 2, output: false, hasDefault: true },
      { name: "O", type: "VARCHAR2", ordinal: 3, output: true, hasDefault: false },
    ];
    expect(oracleArguments(ps, { A: { v: "", isNull: true }, B: { v: "", isNull: true }, O: { v: "", isNull: true } })).toEqual([
      { name: "A", value: { isNull: true, useDefault: false, text: null } },
      { name: "B", value: { isNull: false, useDefault: true, text: null } },
    ]);
    expect(oracleArguments(ps, { A: { v: "1", isNull: false }, B: { v: "2", isNull: false }, O: { v: "in", isNull: false } }).map((a) => a.value.text)).toEqual(["1", "2", "in"]);
  });
  it("Cancel closes without creating a tab", async () => {
    seed("ms1", "db", "proc", []);
    render(<Dialogs />);
    open();
    await userEvent.setup().click(screen.getByText("Cancel"));
    expect(h.a.newQueryTab).not.toHaveBeenCalled();
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
});

describe("cellViewer", () => {
  it("read-only viewer pretty-prints JSON, copies, opens in a tab and closes", async () => {
    render(<Dialogs />);
    show({ kind: "cellViewer", title: "Cell", value: '{"a":1}', language: "json" });
    expect(h.create.mock.calls[0][1]).toMatchObject({ value: '{\n  "a": 2'.replace("2", "1") + "\n}", language: "json", readOnly: true });
    expect(screen.getByText("7 characters")).toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByText("Copy"));
    expect(await navigator.clipboard.readText()).toBe('{"a":1}');
    await waitFor(() => expect(useUi.getState().toasts.some((t) => t.text === "Copied.")).toBe(true));
    await user.click(screen.getByText("Open in tab"));
    expect(h.a.newQueryTab).toHaveBeenCalledWith({ text: '{"a":1}', title: "value.txt" });
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
  it("invalid JSON and plain text are shown raw", () => {
    render(<Dialogs />);
    show({ kind: "cellViewer", title: "Cell", value: "{nope" , language: "json" });
    expect(h.create.mock.calls[0][1].value).toBe("{nope");
    show({ kind: "cellViewer", title: "Cell2", value: "text" });
    expect(h.create.mock.calls[1][1]).toMatchObject({ language: "plaintext", readOnly: true });
  });
  it("editable viewer stages the edited value", async () => {
    const onSave = vi.fn();
    render(<Dialogs />);
    show({ kind: "cellViewer", title: "Edit", value: "orig", onSave });
    expect(h.create.mock.calls[0][1]).toMatchObject({ value: "orig", readOnly: false, dropIntoEditor: { enabled: false } });
    await userEvent.setup().click(screen.getByText("Stage value"));
    expect(onSave).toHaveBeenCalledWith("edited");
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
  it("editable viewer Cancel does not save", async () => {
    const onSave = vi.fn();
    render(<Dialogs />);
    show({ kind: "cellViewer", title: "Edit", value: "orig", onSave });
    await userEvent.setup().click(screen.getByText("Cancel"));
    expect(onSave).not.toHaveBeenCalled();
  });
  it("read-only Close button closes", async () => {
    render(<Dialogs />);
    show({ kind: "cellViewer", title: "Cell", value: "x" });
    await userEvent.setup().click(screen.getByRole("button", { name: "Close" }));
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
});

describe("settings", () => {
  // The dialog itself is tested in src/settings/__tests__/SettingsDialog.test.tsx.
  it("loads Settings on first use, opens it at a requested page, and Done closes it", async () => {
    h.rpc.mockResolvedValue(undefined);
    render(<Dialogs />);
    show({ kind: "settings", page: "about" });
    expect(await screen.findByRole("dialog", { name: "Settings" })).toBeInTheDocument();
    expect(await screen.findByRole("tab", { name: /About/ })).toHaveAttribute("aria-selected", "true");
    await userEvent.setup().click(screen.getByRole("button", { name: "Done" }));
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
});

describe("history", () => {
  const rows = [
    { id: 1, profileId: "ms1", database: "Sales", sql: "select 1", executedAt: 0, status: "done", elapsedMs: 5, rowsAffected: 3 },
    { id: 2, profileId: "pg1", database: "app", sql: "select 2", executedAt: 0, status: "failed", elapsedMs: 9, rowsAffected: null },
    { id: 3, profileId: null, database: null, sql: "select 3", executedAt: 0, status: "cancelled", elapsedMs: 1, rowsAffected: null },
  ];
  it("lists recent history across both engines and opens an entry in a new tab", async () => {
    h.rpc.mockResolvedValue(rows);
    render(<Dialogs />);
    show({ kind: "history" });
    await waitFor(() => expect(screen.getByText("select 1")).toBeInTheDocument(), { timeout: 2000 });
    expect(h.rpc).toHaveBeenCalledWith("history.list", { limit: 300, profileId: null, database: null, beforeId: null });
    expect(historyMark(/^Prod - Sales · Sales/)).toBe("Microsoft SQL Server");
    expect(historyMark(/^Dev - Analytics · app/)).toBe("PostgreSQL");
    expect(screen.getByText(/\(deleted profile\)/)).toBeInTheDocument();
    expect(screen.getByText("done · 5 ms · 3 rows")).toBeInTheDocument();
    expect(screen.getByText("failed · 9 ms").className).toMatch(/text-err/);
    expect(screen.getByText("cancelled · 1 ms").className).toMatch(/text-warn/);
    await userEvent.setup().click(screen.getByText("select 2"));
    expect(h.a.newQueryTab).toHaveBeenCalledWith({ profileId: "pg1", database: "app", text: "select 2", title: "history.sql" });
  });
  it("marks Phase D engines' entries by engine and reopens one on its own profile (its dialect comes with it)", async () => {
    useProfiles.setState({
      profiles: [
        { id: "sl1", name: "Local", engine: "sqlite", environment: "dev", auth: "none", location: "memory" },
        { id: "my1", name: "Shop", engine: "mySql", environment: "prod", auth: "password", host: "h" },
        { id: "dk1", name: "Lake", engine: "duckDb", environment: "test", auth: "none", location: "file" },
        { id: "or1", name: "Ledger", engine: "oracle", environment: "dev", auth: "password", host: "h" },
        { id: "ti1", name: "Orders", engine: "tiDb", environment: "dev", auth: "password", host: "h" },
        { id: "ch1", name: "Events", engine: "clickHouse", environment: "dev", auth: "password", host: "h" },
        { id: "cr1", name: "Ledger2", engine: "cockroachDb", environment: "dev", auth: "password", host: "h" },
      ] as never,
      groups: [],
    });
    h.rpc.mockResolvedValue([
      { id: 4, profileId: "sl1", database: "main", sql: "select 4", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
      { id: 5, profileId: "my1", database: "shop", sql: "select `5`", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
      { id: 6, profileId: "dk1", database: "lake", sql: "FROM t6", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
      { id: 7, profileId: "or1", database: "FREEPDB1", sql: "SELECT 7 FROM dual", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
      { id: 8, profileId: "ti1", database: "shop", sql: "select 8", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
      { id: 9, profileId: "ch1", database: "default", sql: "select 9", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
      { id: 10, profileId: "cr1", database: "defaultdb", sql: "select 10", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null },
    ]);
    render(<Dialogs />);
    show({ kind: "history" });
    await waitFor(() => expect(screen.getByText("select 4")).toBeInTheDocument(), { timeout: 2000 });
    expect(historyMark(/^Dev - Local · main/)).toBe("SQLite");
    expect(historyMark(/^Prod - Shop · shop/)).toBe("MySQL / MariaDB");
    expect(historyMark(/^Test - Lake · lake/)).toBe("DuckDB");
    expect(historyMark(/^Dev - Ledger · FREEPDB1/)).toBe(ENGINES.oracle.label); // D4 S12: the Oracle service
    expect(historyMark(/^Dev - Orders · shop/)).toBe(ENGINES.tiDb.label);
    expect(historyMark(/^Dev - Events · default/)).toBe(ENGINES.clickHouse.label);
    expect(historyMark(/^Dev - Ledger2 · defaultdb/)).toBe(ENGINES.cockroachDb.label);
    expect(screen.queryByText(/\[[A-Z]{2}\]/)).toBeNull();
    const user = userEvent.setup();
    await user.click(screen.getByText("FROM t6"));
    expect(h.a.newQueryTab).toHaveBeenCalledWith({ profileId: "dk1", database: "lake", text: "FROM t6", title: "history.sql" });
    // PresenceList keeps the closed dialog mounted (inert) for EXIT_MS (130 ms): wait for it to unmount before reopening,
    // or getByText("SELECT 7 FROM dual") matches the exiting dialog and the exit timer can detach it mid-click (CI 46682071534).
    await waitFor(() => expect(screen.queryByText("FROM t6")).toBeNull());
    show({ kind: "history" });
    await waitFor(() => expect(screen.getByText("SELECT 7 FROM dual")).toBeInTheDocument(), { timeout: 2000 });
    await user.click(screen.getByText("SELECT 7 FROM dual"));
    expect(h.a.newQueryTab).toHaveBeenCalledWith({ profileId: "or1", database: "FREEPDB1", text: "SELECT 7 FROM dual", title: "history.sql" });
  });
  it("searches full text when typing; a failed read says why, never 'Nothing found.' (regression: looked like lost history)", async () => {
    // the list call is debounced and cancelled by typing, so key the mock on the method rather than call order
    h.rpc.mockImplementation(async (m: string) => (m === "history.list" ? rows : []));
    render(<Dialogs />);
    show({ kind: "history" });
    await userEvent.setup().type(screen.getByPlaceholderText("Search history…"), "foo");
    await waitFor(() => expect(h.rpc).toHaveBeenCalledWith("history.search", { text: "foo", profileId: null, limit: 300 }), { timeout: 2000 });
    await waitFor(() => expect(screen.getByText("Nothing found.")).toBeInTheDocument(), { timeout: 2000 });
    h.rpc.mockRejectedValue(new Error("fts"));
    await userEvent.setup().type(screen.getByPlaceholderText("Search history…"), "x");
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent("Could not read the history: fts"), { timeout: 2000 });
    expect(screen.queryByText("Nothing found.")).toBeNull();
  });
});

describe("history previews and retention (L17)", () => {
  const preview = "select " + "x, ".repeat(164);
  const long = { id: 7, profileId: null, database: null, sql: preview, sqlLength: 20_000, sqlTruncated: true, executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null };
  const route = (over: Record<string, (p: any) => unknown> = {}) =>
    h.rpc.mockImplementation(async (m: string, p: any) =>
      over[m] ? over[m](p) : m === "history.list" ? [long] : m === "history.retention" ? { days: 90, maxEntries: 50_000 } : undefined);

  it("shows a long entry's preview and opens it with its whole text from history.get", async () => {
    route({ "history.get": (p) => ({ ...long, sql: `whole text of ${p.id}`, sqlTruncated: false }) });
    render(<Dialogs />);
    show({ kind: "history" });
    await waitFor(() => expect(screen.getByText("… 20,000 characters in all")).toBeInTheDocument(), { timeout: 2000 });
    await userEvent.setup().click(screen.getByText("… 20,000 characters in all"));
    await waitFor(() => expect(h.a.newQueryTab).toHaveBeenCalledWith({ profileId: undefined, database: undefined, text: "whole text of 7", title: "history.sql" }));
    expect(h.rpc).toHaveBeenCalledWith("history.get", { id: 7 });
  });

  it("says so when the entry was pruned meanwhile and opens nothing", async () => {
    route({ "history.get": () => { throw new Error("This history entry is no longer kept"); } });
    render(<Dialogs />);
    show({ kind: "history" });
    await waitFor(() => expect(screen.getByText("… 20,000 characters in all")).toBeInTheDocument(), { timeout: 2000 });
    await userEvent.setup().click(screen.getByText("… 20,000 characters in all"));
    await waitFor(() => expect(useUi.getState().toasts.some((t) => t.kind === "error" && t.text === "This history entry is no longer kept")).toBe(true));
    expect(h.a.newQueryTab).not.toHaveBeenCalled();
  });

  it("edits the retention; the sidecar's refusal is shown", async () => {
    route({ "history.setRetention": (p) => (p.days > 3650 ? Promise.reject(new Error("Keep history between 1 and 3,650 days.")) : p) });
    render(<Dialogs />);
    show({ kind: "history" });
    const days = await screen.findByLabelText("Days of history to keep", undefined, { timeout: 2000 });
    expect((days as HTMLInputElement).value).toBe("90");
    expect((screen.getByLabelText("History entries to keep") as HTMLInputElement).value).toBe("50000");
    const save = screen.getByRole("button", { name: "Save" });
    expect((save as HTMLButtonElement).disabled).toBe(true);
    const user = userEvent.setup();
    await user.clear(days);
    await user.type(days, "30");
    await user.click(save);
    await waitFor(() => expect(h.rpc).toHaveBeenCalledWith("history.setRetention", { days: 30, maxEntries: 50_000 }));
    await waitFor(() => expect(useUi.getState().toasts.some((t) => t.kind === "info" && t.text === "History keeps 30 days, at most 50,000 entries.")).toBe(true));
    await user.clear(days);
    await user.type(days, "9999");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(useUi.getState().toasts.some((t) => t.kind === "error" && t.text === "Keep history between 1 and 3,650 days.")).toBe(true));
  });
});

describe("history ordering", () => {
  it("ignores a slow list response that lands after a newer search", async () => {
    let releaseList!: (v: unknown) => void;
    h.rpc.mockImplementation((m: string) => (m === "history.list" ? new Promise((r) => (releaseList = r)) : Promise.resolve([])));
    render(<Dialogs />);
    show({ kind: "history" });
    await waitFor(() => expect(h.rpc).toHaveBeenCalledWith("history.list", expect.anything()), { timeout: 2000 });
    await userEvent.setup().type(screen.getByPlaceholderText("Search history…"), "foo");
    await waitFor(() => expect(screen.getByText("Nothing found.")).toBeInTheDocument(), { timeout: 2000 });
    releaseList([{ id: 1, profileId: null, database: null, sql: "stale row", executedAt: 0, status: "done", elapsedMs: 1, rowsAffected: null }]);
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.queryByText("stale row")).not.toBeInTheDocument();
  });
});

describe("dependencies", () => {
  const d = { kind: "dependencies", profileId: "ms1", database: "Sales", schema: "dbo", name: "p", objectId: 5, kind2: "proc" };
  const deps = [
    { direction: "uses", object: { schema: "dbo", name: "t", kind: "table", database: null } },
    { direction: "uses", object: { schema: "dbo", name: "v", kind: "view", database: "Other" } },
    { direction: "usedBy", object: { schema: "dbo", name: "q", kind: "proc" } },
  ];
  it("loads and groups dependencies into Uses and Used by; tables are not navigable", async () => {
    h.rpc.mockResolvedValue(deps);
    render(<Dialogs />);
    show(d);
    expect(screen.getByRole("status")).toHaveTextContent("Loading dependencies…");
    await screen.findByText("Uses (2)");
    expect(screen.getByText("Used by (1)")).toBeInTheDocument();
    expect(h.rpc).toHaveBeenCalledWith("meta.dependencies", { sessionId: "sess", object: { schema: "dbo", name: "p", objectId: 5, kind: "proc", database: "Sales", profileId: "ms1" } });
    const user = userEvent.setup();
    await user.click(screen.getByText(/dbo.t$/));
    expect(h.a.openDefinition).not.toHaveBeenCalled();
    await user.click(screen.getByText(/Other.dbo.v/));
    expect(h.a.openDefinition).toHaveBeenCalledWith("ms1", "Other", expect.objectContaining({ name: "v" }), false);
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
  // OPEN-ITEMS 2026-12-24: the sidecar says how an object depends (a materialized view, through which one), and the dialog dropped it.
  it("shows a dependency's note beside its name, as part of what a screen reader says; none, no separator", async () => {
    h.rpc.mockResolvedValue([
      { direction: "usedBy", object: { schema: "app", name: "daily", kind: "view" }, note: "materialized view" },
      { direction: "usedBy", object: { schema: "app", name: "monthly", kind: "view" }, note: null },
    ]);
    render(<Dialogs />);
    show(d);
    // The testing library drops the space before a span's text; a browser keeps it.
    expect(await screen.findByRole("button", { name: /^view app\.daily ?· materialized view$/ })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "view app.monthly" })).toBeInTheDocument();
  });
  it("shows None for empty groups and the error when loading fails", async () => {
    h.rpc.mockResolvedValueOnce([]);
    render(<Dialogs />);
    show(d);
    await screen.findByText("Uses (0)");
    expect(screen.getAllByText("None")).toHaveLength(2);
    cleanup();
    useUi.setState({ dialogs: [] });
    h.rpc.mockRejectedValueOnce(new Error("no access"));
    render(<Dialogs />);
    show(d);
    expect(await screen.findByText("no access")).toBeInTheDocument();
  });
  it("uses the dialog's own database for PostgreSQL objects without one", async () => {
    h.rpc.mockResolvedValue([{ direction: "usedBy", object: { schema: "public", name: "f", kind: "func" } }]);
    render(<Dialogs />);
    show({ ...d, profileId: "pg1", database: "app", kind2: "func" });
    await userEvent.setup().click(await screen.findByText(/public.f/));
    expect(h.a.openDefinition).toHaveBeenCalledWith("pg1", "app", expect.anything(), false);
  });
});

describe("authPrompt", () => {
  it("shows the device-code, copies it, and shows the URL", async () => {
    render(<Dialogs />);
    show({ kind: "authPrompt", message: "Sign in at the page", url: "https://login.example/device", code: "ABCD-1234" });
    expect(screen.getByText("ABCD-1234")).toBeInTheDocument();
    expect(screen.getByText("https://login.example/device")).toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByText("Copy code"));
    expect(await navigator.clipboard.readText()).toBe("ABCD-1234");
    await user.click(screen.getByText("Done"));
    expect(useUi.getState().dialogs).toHaveLength(0);
  });
  it("omits code and url when absent", () => {
    render(<Dialogs />);
    show({ kind: "authPrompt", message: "Waiting" });
    expect(screen.queryByText("Copy code")).toBeNull();
  });
});

describe("debugCall", () => {
  it("lets the user edit the call and start, or cancel", async () => {
    const resolve = vi.fn();
    render(<Dialogs />);
    show({ kind: "debugCall", title: "Debug f", sql: "select f(1)", resolve });
    const user = userEvent.setup();
    const ta = screen.getByRole("textbox");
    expect(ta).toHaveValue("select f(1)");
    await user.clear(ta);
    await user.type(ta, "select f(2)");
    await user.click(screen.getByText("Start debugging"));
    expect(resolve).toHaveBeenCalledWith("select f(2)");
    await user.click(screen.getByText("Cancel"));
    expect(resolve).toHaveBeenLastCalledWith(null);
  });
});

