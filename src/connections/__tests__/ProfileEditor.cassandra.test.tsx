// @vitest-environment jsdom
// D8 S4: the profile dialog for Cassandra: offered only when the sidecar exposes it, TLS checked by default
// with no "Prefer", one node, the consistency level, the password only through the keyring, and the sign-ins it does not
// have shown with their reason. Mocks as in ProfileEditor.oracle.test.tsx.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "../../testing/userEvent";
import type { Engine, EngineInfo, Profile } from "../../ipc/contract";

const m = vi.hoisted(() => ({
  rpc: vi.fn(async (..._a: unknown[]): Promise<unknown> => undefined),
  secretDelete: vi.fn(async (..._a: unknown[]) => {}),
  secretSet: vi.fn(async (..._a: unknown[]) => {}),
  secretExists: vi.fn(async (..._a: unknown[]) => true),
  confirmDeleteProfile: vi.fn(async (..._a: unknown[]) => true),
  openDialog: vi.fn(async (..._a: unknown[]): Promise<unknown> => "/keys/id_rsa"),
  tauri: false,
  // system.engines: null (the sidecar could not answer) offers the fallback engines, as before engines were listed.
  engines: null as EngineInfo[] | null,
  pick: vi.fn(async (): Promise<{ grantId: string; name: string; size: number } | null> => ({ grantId: "g1", name: "sales.db", size: 10 })),
  allowWrites: vi.fn(async (..._a: unknown[]) => true),
}));
vi.mock("../../ipc/client", () => ({
  rpc: m.rpc, onNotify: () => () => {}, shell: { secretDelete: m.secretDelete, secretSet: m.secretSet, secretExists: m.secretExists }, RpcError: class extends Error {},
}));
vi.mock("../../ipc/transport", () => ({ get isTauri() { return m.tauri; } }));
vi.mock("../deleteProfile", () => ({ confirmDeleteProfile: m.confirmDeleteProfile }));
vi.mock("@tauri-apps/plugin-dialog", () => ({ open: m.openDialog }));
vi.mock("../engineInfo", async (orig) => ({ ...(await orig<typeof import("../engineInfo")>()), loadEngineInfo: async () => m.engines }));
vi.mock("../fileGrants", () => ({ pickDatabaseFile: m.pick, requestWriteAccess: m.allowWrites, needsRepick: () => false }));

import { CONSISTENCY_LEVELS, CONSISTENCY_OPTION } from "../../app/consistency";
import { AUTH_UNAVAILABLE, ProfileEditor, profileFieldErrors } from "../ProfileEditor";
import { useConnections } from "../../store/connections";
import { useProfiles } from "../../store/profiles";
import { useUi } from "../../store/ui";

const base = (id: string, engine: Engine, over: Partial<Profile> = {}): Profile => ({
  id, name: `Name-${id}`, engine, host: "db.local", port: null, auth: engine === "pg" ? "password" : "sql", username: "u", databaseDefault: null,
  environment: "dev", color: null, groupName: null, tlsMode: "default", trustCert: false, caPath: null, timeoutS: 15, commandTimeoutS: 0, options: null, createdAt: 0, updatedAt: 0, ...over,
});
const info = (engine: Engine, exposed: boolean, locations: EngineInfo["locations"] = ["server"]): EngineInfo => ({
  engine, dialect: engine === "mssql" ? "tsql" : engine === "tiDb" ? "mySql" : engine === "cassandra" ? "cql" : engine, name: engine, exposed, defaultAuth: "none", authKinds: [], locations,
});
const ALL = (): EngineInfo[] => [info("mssql", true), info("pg", true), info("sqlite", true, ["file", "memory"]), info("mySql", true), info("duckDb", true, ["file", "memory"])];

const saveSpy = vi.fn(async (p: Profile, ..._r: unknown[]) => p);
const nameBox = () => screen.getByLabelText("Name") as HTMLInputElement;
const hostBox = () => screen.getByLabelText("Host") as HTMLInputElement;
const portBox = () => screen.getByLabelText("Port") as HTMLInputElement;
const combo = () => screen.getByRole("combobox", { name: "Server type" });
const saveBtn = () => screen.getByRole("button", { name: "Save" });
const env = (name: string) => screen.getByRole("button", { name: name === "Prod" ? "Prod (Production)" : name });
const pickEnv = (name = "Dev") => userEvent.click(env(name));
const openRow = async (title: RegExp) => {
  const row = screen.getByRole("button", { name: title });
  if (row.getAttribute("aria-expanded") !== "true") await userEvent.click(row);
};

beforeEach(() => {
  Element.prototype.scrollIntoView = vi.fn();
  Object.values(m).forEach((f) => typeof f === "function" && (f as { mockClear?: () => void }).mockClear?.());
  m.tauri = false;
  m.engines = null;
  m.rpc.mockReset();
  m.rpc.mockResolvedValue(undefined);
  m.secretExists.mockResolvedValue(true);
  saveSpy.mockClear();
  useProfiles.setState({ profiles: [], groups: [], save: saveSpy as never });
  useConnections.setState({ servers: {}, order: [], disconnected: {} });
  useUi.setState({ dialogs: [], toasts: [] });
});
afterEach(cleanup);

const CASSANDRA = (exposed = true): EngineInfo[] => [...ALL(), { ...info("cassandra", exposed), defaultAuth: "password", authKinds: ["password"], defaultPort: 9042 }];
const fill = async () => {
  await userEvent.type(nameBox(), "ring");
  await pickEnv("Dev");
};
const saved = () => saveSpy.mock.calls[0][0];

describe("ProfileEditor: Cassandra", () => {
  it("is offered only when the sidecar exposes it (the dev setting); an existing profile keeps it", async () => {
    m.engines = CASSANDRA(false);
    const { unmount } = render(<ProfileEditor onClose={() => {}} />);
    await userEvent.click(combo());
    await waitFor(() => expect(screen.getByRole("option", { name: /MySQL/ })).toBeTruthy()); // the sidecar's list is in
    expect(screen.queryByRole("option", { name: /Cassandra/ })).toBeNull();
    unmount();
    m.engines = CASSANDRA(true);
    render(<ProfileEditor onClose={() => {}} />);
    await userEvent.click(combo());
    await userEvent.click(await screen.findByRole("option", { name: /Cassandra/ }));
    expect(portBox().placeholder).toBe("9042");
    expect(screen.getByLabelText("Keyspace")).toBeTruthy();
  });

  it("checks the certificate by default, shows the CA field, and has no Prefer: a port speaks TLS or it does not", async () => {
    m.engines = CASSANDRA();
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    await openRow(/^Encryption/);
    const tls = screen.getByLabelText("Encryption") as HTMLSelectElement;
    expect([...tls.options].map((o) => o.value)).toEqual(["default", "verifyCa", "require", "disable"]);
    expect(tls.value).toBe("default");
    expect(screen.getByRole("button", { name: /^Encryption/ }).textContent).toContain("Encrypted · certificate checked");
    expect(screen.getByPlaceholderText("/etc/ssl/certs/root.crt")).toBeTruthy();
    expect(screen.queryByRole("checkbox", { name: /Trust server certificate/ })).toBeNull();
    await userEvent.selectOptions(tls, "disable");
    expect(screen.getByRole("button", { name: /^Encryption/ }).textContent).toContain("Not encrypted");
    expect(screen.getByText(/cross the network as plain text/)).toBeTruthy();
  });

  it("takes one address: a list is refused before it is sent, and the hint says only this node is used", async () => {
    m.engines = CASSANDRA();
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    expect(screen.getByText("Querithm uses only this node. If it goes down, choose another.")).toBeTruthy();
    await fill();
    await userEvent.type(hostBox(), "n1.local,n2.local");
    await userEvent.click(saveBtn());
    expect(saveSpy).not.toHaveBeenCalled();
    await waitFor(() => expect(screen.getAllByText("Querithm connects to one node. Enter one address.").length).toBeGreaterThan(0));
    await userEvent.clear(hostBox());
    await userEvent.type(hostBox(), "n1.local");
    await userEvent.click(saveBtn());
    await waitFor(() => expect(saveSpy).toHaveBeenCalled());
    expect(saved()).toMatchObject({ engine: "cassandra", host: "n1.local", auth: "password", tlsMode: "default", options: null });
  });

  it("the one-address rule is Cassandra's alone, and an IPv6 address is one address", () => {
    const error = (engine: Engine, host: string) => profileFieldErrors(base("x", engine, { host })).host;
    for (const host of ["a,b", "a b", "a;b"]) expect(error("cassandra", host), host).toBe("Querithm connects to one node. Enter one address.");
    for (const host of ["::1", "[2001:db8::1]", " db.local ", "10.0.0.5"]) expect(error("cassandra", host), host).toBeUndefined();
    expect(error("pg", "a,b")).toBeUndefined();
  });

  it("the consistency level is LOCAL_ONE until another is chosen, and only another is stored", async () => {
    m.engines = CASSANDRA();
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    await fill();
    expect(screen.getByRole("button", { name: /^Consistency/ }).textContent).toContain("LOCAL_ONE");
    await openRow(/^Consistency/);
    const level = screen.getByLabelText("Level") as HTMLSelectElement;
    expect([...level.options].map((o) => o.value)).toEqual(CONSISTENCY_LEVELS.map((l) => l.id));
    expect(level.value).toBe("LOCAL_ONE");
    await userEvent.selectOptions(level, "ANY");
    expect(screen.getByText("Cassandra refuses every SELECT at this level.")).toBeTruthy();
    await userEvent.selectOptions(level, "LOCAL_ONE");
    expect(screen.queryByText("Cassandra refuses every SELECT at this level.")).toBeNull();
    await userEvent.selectOptions(level, "LOCAL_QUORUM");
    await userEvent.click(saveBtn());
    await waitFor(() => expect(saveSpy).toHaveBeenCalled());
    expect(saved().options).toEqual({ [CONSISTENCY_OPTION]: "LOCAL_QUORUM" });
  });

  it("going back to the default level leaves the profile's other options alone", async () => {
    m.engines = CASSANDRA();
    const p = base("c1", "cassandra", { auth: "password", options: { [CONSISTENCY_OPTION]: "QUORUM", other: "kept" } });
    useProfiles.setState({ profiles: [p] });
    render(<ProfileEditor profileId="c1" onClose={() => {}} />);
    const level = screen.getByLabelText("Level") as HTMLSelectElement; // the row is open: the level is not the default
    expect(level.value).toBe("QUORUM");
    await userEvent.selectOptions(level, "LOCAL_ONE");
    await userEvent.click(saveBtn());
    await waitFor(() => expect(saveSpy).toHaveBeenCalled());
    expect(saved().options).toEqual({ other: "kept" });
  });

  it("no other engine asks for a level", () => {
    for (const engine of ["pg", "mssql", "mySql", "clickHouse"] as const) {
      render(<ProfileEditor preset={engine} onClose={() => {}} />);
      expect(screen.queryByRole("button", { name: /^Consistency/ }), engine).toBeNull();
      cleanup();
    }
  });

  it("the password goes to the keyring through save, never into the profile", async () => {
    m.engines = CASSANDRA();
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    await fill();
    await userEvent.type(screen.getByLabelText("Password"), "s3cret-pw");
    await userEvent.click(saveBtn());
    await waitFor(() => expect(saveSpy).toHaveBeenCalled());
    const [profile, secret] = saveSpy.mock.calls[0];
    expect(JSON.stringify(profile)).not.toContain("s3cret-pw");
    expect(secret).toBe("s3cret-pw");
  });

  it("a server without sign-in is a choice: no user name, no password, nothing to remember", async () => {
    m.engines = CASSANDRA();
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    await fill();
    const method = screen.getByLabelText("Sign in") as HTMLSelectElement;
    expect([...method.options].map((o) => o.value)).toEqual(["password", "none"]);
    expect((screen.getByLabelText("User name") as HTMLInputElement).value).toBe("cassandra");
    await userEvent.type(screen.getByLabelText("Password"), "s3cret-pw");
    await userEvent.selectOptions(method, "none");
    expect(screen.getByText("Connects without a user name and password.")).toBeTruthy();
    for (const label of ["User name", "Password", "Remember"]) expect(screen.queryByLabelText(label), label).toBeNull();
    await userEvent.click(saveBtn());
    await waitFor(() => expect(saveSpy).toHaveBeenCalled());
    const [profile, secret] = saveSpy.mock.calls[0];
    expect(profile).toMatchObject({ auth: "none", username: null });
    expect(secret).toBeNull();
  });

  it("without sign-in, a Save & Connect that fails is told as this connection's own, and offers to save it anyway", async () => {
    m.engines = CASSANDRA();
    m.rpc.mockImplementation(async (method) => (method === "profile.test" ? { ok: false, error: "The server asks for a sign-in." } : undefined));
    render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    await fill();
    await userEvent.selectOptions(screen.getByLabelText("Sign in"), "none");
    await userEvent.click(screen.getByRole("button", { name: "Save & Connect" }));
    expect(await screen.findByRole("button", { name: "Save without connecting" })).toBeTruthy();
    expect(screen.queryByText(/Settings changed since this test/)).toBeNull();
  });

  it("changing a saved profile to no sign-in removes its password from the keyring", async () => {
    m.engines = CASSANDRA();
    useProfiles.setState({ profiles: [base("c1", "cassandra", { auth: "password", username: "ann" })] });
    render(<ProfileEditor profileId="c1" onClose={() => {}} />);
    await userEvent.selectOptions(screen.getByLabelText("Sign in"), "none");
    await waitFor(() => expect(screen.getByText(/The saved password is removed when you save/)).toBeTruthy());
    await userEvent.click(saveBtn());
    await waitFor(() => expect(saveSpy).toHaveBeenCalled());
    expect(saveSpy.mock.calls[0][1]).toBe("");
  });

  it("shows the client certificate and the Astra bundle as unavailable, with the reason", () => {
    m.engines = CASSANDRA();
    const { container } = render(<ProfileEditor preset="cassandra" onClose={() => {}} />);
    const list = container.querySelector("[data-q-auth-unavailable]")!;
    // The plan's words (§8), written out: compared with the table itself, any text would pass.
    expect(AUTH_UNAVAILABLE.cassandra).toHaveLength(2);
    expect(list.textContent).toContain("Client certificate: signing in with a client certificate is not available for Cassandra yet.");
    expect(list.textContent).toContain("Astra secure connect bundle: Querithm cannot open an Astra secure connect bundle yet.");
  });
});
