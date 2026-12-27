// @vitest-environment jsdom
// The Database field's list (Test connection lists the server's databases): offered on every server engine whose
// connection may open any of them. Test connection only loads it; a click in the field (or ↓, or the field's button)
// opens it, focus stays in the field, typing filters it. It is kept to the server it was read from and refused with the
// reason on Oracle. Mocking copied from profileEditor.signin.mssql.test.tsx.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { DatabaseInfo, Engine, Profile } from "../../ipc/contract";

const m = vi.hoisted(() => ({
  rpc: vi.fn(async (..._a: unknown[]): Promise<unknown> => undefined),
  secretDelete: vi.fn(async (..._a: unknown[]) => {}),
  secretSet: vi.fn(async (..._a: unknown[]) => {}),
  secretExists: vi.fn(async (..._a: unknown[]) => true),
  confirmDeleteProfile: vi.fn(async (..._a: unknown[]) => true),
  openDialog: vi.fn(async (..._a: unknown[]): Promise<unknown> => null),
  pick: vi.fn(async () => null),
  allowWrites: vi.fn(async (..._a: unknown[]) => true),
}));
vi.mock("../../ipc/client", () => ({
  rpc: m.rpc, onNotify: () => () => {}, shell: { secretDelete: m.secretDelete, secretSet: m.secretSet, secretExists: m.secretExists }, RpcError: class extends Error {},
}));
vi.mock("../../ipc/transport", () => ({ get isTauri() { return false; } }));
vi.mock("../deleteProfile", () => ({ confirmDeleteProfile: m.confirmDeleteProfile }));
vi.mock("@tauri-apps/plugin-dialog", () => ({ open: m.openDialog }));
vi.mock("../engineInfo", async (orig) => ({ ...(await orig<typeof import("../engineInfo")>()), loadEngineInfo: async () => null }));
vi.mock("../fileGrants", () => ({ pickDatabaseFile: m.pick, requestWriteAccess: m.allowWrites, needsRepick: () => false }));

import { ProfileEditor } from "../ProfileEditor";
import { databaseMatches, listedName } from "../DatabasePicker";
import { useConnections } from "../../store/connections";
import { useProfiles } from "../../store/profiles";
import { useUi } from "../../store/ui";

/** Every server engine whose Database field offers the list (Oracle's is a service name; SQLite and DuckDB are files). */
const LISTED: Engine[] = ["mssql", "pg", "mySql", "tiDb", "clickHouse", "cockroachDb"];
const DBS: DatabaseInfo[] = [
  { name: "sales", isSystem: false, state: "ONLINE" },
  { name: "archive", isSystem: false, state: "OFFLINE" },
  { name: "master", isSystem: true, state: "ONLINE" },
];
const listedResult = (databases: DatabaseInfo[] | null = DBS, databasesNote: string | null = null) =>
  ({ ok: true, serverVersion: "16.0", elapsedMs: 3, notes: [], databases, databasesNote });

const saveSpy = vi.fn(async (p: Profile, ..._r: unknown[]) => p);
const testBtn = () => screen.getByRole("button", { name: "Test connection" });
const dbField = () => screen.getByLabelText("Database") as HTMLInputElement;
const picker = () => document.querySelector("[data-q-db-picker]") as HTMLButtonElement;
const list = () => screen.queryByRole("listbox", { name: "Databases on this server" });
const hint = () => document.querySelector("[data-q-db-hint]")?.textContent ?? null;
const options = () => within(list()!).getAllByRole("option").map((o) => o.textContent);
const testCalls = () => m.rpc.mock.calls.filter((c) => c[0] === "profile.test").map((c) => c[1] as { listDatabases: boolean; profile: Profile });
/** Lets the frame the editor opens the list in run, and React render what it did there (closed must mean closed). */
const settle = async () => {
  await act(async () => { await new Promise((r) => requestAnimationFrame(() => r(null))); });
  await act(async () => {});
};
/** A profile.test that answers only when the test says so. */
const heldTest = () => {
  const held: { answer: (v: unknown) => void } = { answer: () => {} };
  m.rpc.mockImplementation((method: unknown) => (method === "profile.test" ? new Promise((r) => (held.answer = r)) : Promise.resolve(undefined)));
  return held;
};
/** Test connection, then wait until its result shows. */
const testAndWait = async () => {
  await userEvent.click(testBtn());
  await waitFor(() => expect(screen.getByText(/Connected: 16\.0/)).toBeTruthy());
};

beforeEach(() => {
  Element.prototype.scrollIntoView = vi.fn();
  Object.values(m).forEach((f) => (f as { mockClear?: () => void }).mockClear?.());
  m.rpc.mockReset();
  m.rpc.mockImplementation(async (method: unknown) => (method === "profile.test" ? listedResult() : undefined));
  saveSpy.mockClear();
  useProfiles.setState({ profiles: [], groups: [], save: saveSpy as never });
  useConnections.setState({ servers: {}, order: [], disconnected: {} });
  useUi.setState({ dialogs: [], toasts: [] });
});
afterEach(cleanup);

describe("the name in the field, in the list", () => {
  const items = ["Sales", "archive", "Twin", "twin"].map((name) => ({ name, isSystem: false }) as DatabaseInfo);
  it.each([
    ["Sales", false, "Sales"], ["sales", false, undefined], ["sales", true, "Sales"], ["", true, undefined], ["gone", true, undefined],
    ["twin", true, "twin"], ["TWIN", true, undefined], // two such names: neither is sure to be meant
  ])("%s (case ignored: %s) is %s", (value, ignoreCase, expected) => expect(listedName(items, value, ignoreCase)).toBe(expected));

  it.each([["mssql", true], ["tiDb", true], ["mySql", false], ["pg", false]] as const)("%s marks a name typed in another case: %s", async (engine, marked) => {
    render(<ProfileEditor preset={engine} onClose={() => {}} />);
    await userEvent.type(dbField(), "SALES");
    await testAndWait();
    await userEvent.click(dbField());
    expect(options()).toContain(marked ? "sales✓" : "sales");
  });
});

describe.each(LISTED)("Database list on %s", (engine) => {
  it("Test connection loads the list without opening it; a click in the field opens it to pick from", async () => {
    render(<ProfileEditor preset={engine} onClose={() => {}} />);
    expect(hint()).toContain("Test connection lists this server's databases");
    await testAndWait();
    expect(testCalls()[0].listDatabases).toBe(true);
    expect(screen.getByText(/Connected: 16\.0 \(3 ms\) · 3 databases/)).toBeTruthy();
    await settle();
    expect(list()).toBeNull();
    expect(hint()).toBe("3 databases found. Click the field to choose one, or type a name.");

    await userEvent.click(dbField());
    expect(list()).toBeTruthy();
    expect(document.activeElement).toBe(dbField());
    // The user's databases, then the server's own under their own heading; a state other than online is shown.
    expect(options()).toEqual(["sales", "archiveoffline", "master"]);
    expect(within(list()!).getByText("System databases")).toBeTruthy();
    // Drawn in the dialog box (inside the aria-modal dialog), outside the field's animated section.
    expect(list()!.closest("[data-q-modal-box]")).toBeTruthy();
    expect(list()!.closest(".q-profile-reveal")).toBeNull();

    await userEvent.click(within(list()!).getByRole("option", { name: /^sales/ }));
    expect(list()).toBeNull();
    expect(dbField().value).toBe("sales");
    expect(document.activeElement).toBe(dbField());
  });
});

// Phase D8: the same list, by the engine's own word.
describe("Keyspace list on Cassandra", () => {
  it("the field, its hint, its list and the result all say keyspace", async () => {
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    expect(screen.queryByLabelText("Database")).toBeNull();
    const field = screen.getByLabelText("Keyspace") as HTMLInputElement;
    expect(field.placeholder).toBe("(none)");
    expect(hint()).toContain("Test connection lists this server's keyspaces");
    await testAndWait();
    expect(testCalls()[0].listDatabases).toBe(true);
    expect(screen.getByText(/Connected: 16\.0 \(3 ms\) · 3 keyspaces/)).toBeTruthy();
    await settle();
    expect(hint()).toBe("3 keyspaces found. Click the field to choose one, or type a name.");
    await userEvent.click(field);
    const keyspaces = screen.getByRole("listbox", { name: "Keyspaces on this server" });
    expect(within(keyspaces).getByText("System keyspaces")).toBeTruthy();
    await userEvent.click(within(keyspaces).getByRole("option", { name: /^sales/ }));
    expect(field.value).toBe("sales");
    // Nothing on the page calls them databases.
    expect(document.querySelector("[data-q-modal-box]")!.textContent).not.toMatch(/databases?\b/i);
  });
});

describe("Database list: the field and its button", () => {
  it("typing in the open field filters the list, ↓ and Enter pick, and Escape leaves the dialog open", async () => {
    const onClose = vi.fn();
    render(<ProfileEditor preset="mssql" onClose={onClose} />);
    await testAndWait();
    await userEvent.click(dbField());
    await userEvent.type(dbField(), "a");
    expect(options()).toEqual(["sales", "archiveoffline", "master"]);
    await userEvent.type(dbField(), "r");
    expect(options()).toEqual(["archiveoffline"]);
    expect(dbField().value).toBe("ar");
    await userEvent.keyboard("{Enter}");
    expect(dbField().value).toBe("archive");
    expect(list()).toBeNull();
    expect(onClose).not.toHaveBeenCalled();
    expect(saveSpy).not.toHaveBeenCalled(); // Enter picked from the list; it did not save the dialog

    await userEvent.keyboard("{ArrowDown}");
    expect(list()).toBeTruthy();
    await userEvent.keyboard("{Escape}");
    expect(list()).toBeNull();
    expect(onClose).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(dbField());
  });

  it("a name that is not listed can still be typed and kept", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    await userEvent.click(dbField());
    await userEvent.type(dbField(), "made_later");
    expect(screen.getByText(/No listed database matches/)).toBeTruthy();
    await userEvent.keyboard("{Escape}");
    expect(dbField().value).toBe("made_later");
  });

  it("a click on a heading of the open list keeps focus in the field", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    await userEvent.click(dbField());
    await userEvent.click(within(list()!).getByText("System databases"));
    expect(list()).toBeTruthy();
    expect(document.activeElement).toBe(dbField());
  });

  it("before a test, the button runs Test connection and opens the list, even over a typed name", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await userEvent.type(dbField(), "mydb");
    expect(picker().getAttribute("aria-label")).toBe("List this server's databases (runs Test connection)");
    await userEvent.click(picker());
    await waitFor(() => expect(list()).toBeTruthy());
    expect(testCalls()).toHaveLength(1);
    expect(testCalls()[0].listDatabases).toBe(true);
    expect(dbField().value).toBe("mydb");
    expect(document.activeElement).toBe(dbField());
  });

  it("after a test, the button opens and closes the list; focus stays in the field", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    expect(picker().getAttribute("aria-label")).toBe("Choose from 3 databases");
    await userEvent.click(picker());
    expect(list()).toBeTruthy();
    expect(document.activeElement).toBe(dbField());
    await userEvent.click(picker());
    expect(list()).toBeNull();
    expect(document.activeElement).toBe(dbField());
    expect(testCalls()).toHaveLength(1);
  });

  it("the button opens the list when the click leaves focus in a field (WebKit)", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    dbField().focus();
    fireEvent.click(picker()); // no focus move, as in WebKit
    await waitFor(() => expect(list()).toBeTruthy());
  });

  it("the button's test does not open the list over typing done while it ran", async () => {
    const held = heldTest();
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await userEvent.click(picker());
    await waitFor(() => expect(testCalls()).toHaveLength(1));
    // Name is not part of the server the list was read from: only the typing keeps the list closed.
    await userEvent.type(screen.getByLabelText("Name"), "x");
    held.answer(listedResult());
    await waitFor(() => expect(picker().getAttribute("aria-label")).toBe("Choose from 3 databases"));
    await settle();
    expect(list()).toBeNull();
    expect(document.activeElement).toBe(screen.getByLabelText("Name"));
  });

  it("the button's test does not open the list when focus moved into another box while it ran", async () => {
    const held = heldTest();
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await userEvent.click(picker());
    await waitFor(() => expect(testCalls()).toHaveLength(1));
    (screen.getByLabelText("Name") as HTMLInputElement).focus();
    held.answer(listedResult());
    await waitFor(() => expect(picker().getAttribute("aria-label")).toBe("Choose from 3 databases"));
    await settle();
    expect(list()).toBeNull();
  });

  it("a checkbox ticked while the button's test runs is not typing: the list still opens", async () => {
    const held = heldTest();
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    dbField().focus();
    fireEvent.click(picker());
    await waitFor(() => expect(testCalls()).toHaveLength(1));
    const box = document.createElement("input");
    box.type = "checkbox";
    document.body.appendChild(box);
    try {
      fireEvent.click(box); // fires input: a ticked box is not typing
      held.answer(listedResult());
      await waitFor(() => expect(list()).toBeTruthy());
    } finally {
      box.remove();
    }
  });

  it("a list that could not be read says why under the field; the button shows the reason", async () => {
    const onClose = vi.fn();
    m.rpc.mockImplementation(async (method: unknown) => (method === "profile.test" ? listedResult(null, "The databases could not be listed: permission denied") : undefined));
    render(<ProfileEditor preset="mssql" onClose={onClose} />);
    await testAndWait();
    expect(hint()).toBe("The databases could not be listed: permission denied");
    expect(screen.getByText(/Connected: 16\.0 \(3 ms\)$/)).toBeTruthy();
    await userEvent.click(dbField());
    expect(document.querySelector("[data-q-db-list]")).toBeNull(); // a click opens only a list with names
    await userEvent.click(picker());
    expect(document.querySelector("[data-q-db-list]")!.textContent).toContain("permission denied");
    await userEvent.keyboard("{Escape}");
    expect(document.querySelector("[data-q-db-list]")).toBeNull();
    expect(onClose).not.toHaveBeenCalled();
  });

  it("a server that lists nothing says so under the field", async () => {
    m.rpc.mockImplementation(async (method: unknown) => (method === "profile.test" ? listedResult([], null) : undefined));
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    expect(hint()).toBe("The server listed no databases you can open. Type the name instead.");
  });

  it("a list belongs to the server it was read from: another host drops it", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    expect(picker().getAttribute("aria-label")).toBe("Choose from 3 databases");
    await userEvent.type(screen.getByLabelText("Host"), "other");
    expect(picker().getAttribute("aria-label")).toBe("List this server's databases (runs Test connection)");
    await userEvent.click(dbField());
    expect(list()).toBeNull();
  });

  it("a later test that fails drops the list read before", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    m.rpc.mockImplementation(async (method: unknown) => (method === "profile.test" ? { ok: false, error: "Login failed", elapsedMs: 1, notes: [] } : undefined));
    await userEvent.click(testBtn());
    await waitFor(() => expect(screen.getByText("Login failed")).toBeTruthy());
    expect(picker().getAttribute("aria-label")).toBe("List this server's databases (runs Test connection)");
  });

  it.each(["pg", "cockroachDb"] as Engine[])("%s: a test refused for the database alone still offers the list it brought, and says where it is from", async (engine) => {
    const note = "The list of databases was read from template1: choose one this login may open.";
    m.rpc.mockImplementation(async (method: unknown) =>
      (method === "profile.test" ? { ok: false, error: "42501: permission denied for database \"postgres\"", elapsedMs: 1, notes: [], databases: DBS, databasesNote: note } : undefined));
    render(<ProfileEditor preset={engine} onClose={() => {}} />);
    await userEvent.click(testBtn());
    await waitFor(() => expect(screen.getByText(`42501: permission denied for database "postgres" — ${note}`)).toBeTruthy());
    expect(hint()).toBe("3 databases found. Click the field to choose one, or type a name.");
    await userEvent.click(dbField());
    await userEvent.click(within(list()!).getByRole("option", { name: /^sales/ }));
    expect(dbField().value).toBe("sales");
  });

  it("a saved profile's own database shows no tip, even the engine's default", async () => {
    const saved: Profile = {
      id: "a", name: "Saved", engine: "pg", host: "db.local", port: null, auth: "password", username: "u", databaseDefault: "postgres",
      environment: "dev", color: null, groupName: null, tlsMode: "default", trustCert: false, caPath: null, timeoutS: 15, commandTimeoutS: 0, options: null,
      passwordRetention: "forever", createdAt: 0, updatedAt: 0,
    };
    useProfiles.setState({ profiles: [saved] });
    render(<ProfileEditor profileId="a" onClose={() => {}} />);
    expect(hint()).toBeNull();
  });

  it("server-returned names are shown as text, never as markup", async () => {
    const evil = '<img src=x onerror="window.__pwned=1">';
    m.rpc.mockImplementation(async (method: unknown) => (method === "profile.test" ? listedResult([{ name: evil, isSystem: false, state: "<b>x</b>" }]) : undefined));
    render(<ProfileEditor preset="mssql" onClose={() => {}} />);
    await testAndWait();
    await userEvent.click(dbField());
    expect(list()!.querySelector("img, b")).toBeNull();
    expect(within(list()!).getByRole("option").textContent).toContain(evil);
  });

  it("Save & Connect checks the connection without asking for the list", async () => {
    render(<ProfileEditor preset="mssql" onClose={() => {}} onConnect={() => {}} />);
    await userEvent.click(screen.getByRole("button", { name: "Local" }));
    await userEvent.click(screen.getByRole("button", { name: "Save & Connect" }));
    await waitFor(() => expect(testCalls()).toHaveLength(1));
    expect(testCalls()[0].listDatabases).toBe(false);
  });

  it("Oracle names one service per connection: the button says so, does nothing, and Test asks for no list", async () => {
    render(<ProfileEditor preset="oracle" onClose={() => {}} />);
    const button = picker();
    expect(button.getAttribute("aria-disabled")).toBe("true");
    expect(button.hasAttribute("aria-haspopup")).toBe(false);
    expect(button.hasAttribute("aria-expanded")).toBe(false);
    expect(button.tabIndex).toBe(-1);
    expect(button.getAttribute("aria-label")).toMatch(/one service, so there is no list to choose from/);
    const service = screen.getByLabelText("Service name");
    expect(service.getAttribute("role")).toBeNull();
    await userEvent.click(button);
    expect(m.rpc.mock.calls.some((c) => c[0] === "profile.test")).toBe(false);
    await userEvent.type(service, "FREEPDB1");
    await userEvent.click(testBtn());
    await waitFor(() => expect(testCalls()).toHaveLength(1));
    expect(testCalls()[0].listDatabases).toBe(false);
    await settle();
    expect(list()).toBeNull();
  });

  it.each(["sqlite", "duckDb"] as Engine[])("%s: a file has no Database field and no list", (engine) => {
    render(<ProfileEditor preset={engine} onClose={() => {}} />);
    expect(picker()).toBeNull();
  });

  it("databaseMatches puts the user's databases first and matches any part of the name", () => {
    const all: DatabaseInfo[] = [{ name: "master", isSystem: true }, { name: "Sales", isSystem: false }, { name: "salt", isSystem: true }];
    expect(databaseMatches(all, "").map((d) => d.name)).toEqual(["Sales", "master", "salt"]);
    expect(databaseMatches(all, " SAL ").map((d) => d.name)).toEqual(["Sales", "salt"]);
  });
});
