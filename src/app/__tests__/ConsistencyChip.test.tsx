// @vitest-environment jsdom
// Phase D8 S7: the consistency button beside the row limit. Only a Cassandra tab has it; it says the level in force and
// where it comes from, its menu sets the tab's own level and the level of IF conditions, and it takes the keys the
// row-limit button takes.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import "./domPolyfills";

vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined), shell: {}, onNotify: () => () => {} }));

import { ConsistencyChip } from "../ConsistencyChip";
import {
  ANY_WARNING, cleanLevels, CONSISTENCY_LEVELS, CONSISTENCY_OPTION, consistencyLabel, levelInForce, openConsistencyMenu, SERIAL_LEVELS, tabRunOptions,
} from "../consistency";
import { ENGINE_LIST } from "../../engines";
import { useProfiles } from "../../store/profiles";
import { useTabs } from "../../store/tabs";

const profile = (id: string, engine: string, options?: Record<string, string>) => ({ id, name: id, engine, environment: "dev", auth: "password", options }) as never;
const tabOf = (id: string) => useTabs.getState().tabs[id];
/** As the top bar does: the button for the tab in front, from the store. */
function Bar({ id }: { id: string }) {
  return <ConsistencyChip tab={useTabs((s) => s.tabs[id])} />;
}

beforeEach(() => {
  useProfiles.setState({
    profiles: [profile("plain", "cassandra"), profile("set", "cassandra", { [CONSISTENCY_OPTION]: "LOCAL_QUORUM" }), profile("ms", "mssql")],
  } as never);
  useTabs.setState({ tabs: { t1: { id: "t1", profileId: "plain" }, t2: { id: "t2", profileId: "set" }, t3: { id: "t3", profileId: "ms", consistency: "ALL" } } as never });
});
afterEach(cleanup);

const chip = () => screen.getByRole("button", { name: /^Consistency:/ });
const menu = () => screen.getByRole("menu", { name: "Consistency level of this tab's runs" });
const item = (name: string) => within(menu()).getByRole("menuitemcheckbox", { name });

describe("the level in force", () => {
  it("is the tab's, else the connection's, else LOCAL_ONE", () => {
    const set = { options: { [CONSISTENCY_OPTION]: "QUORUM" } };
    expect(levelInForce({ consistency: "ONE" }, set)).toEqual({ level: "ONE", from: "tab" });
    expect(levelInForce({}, set)).toEqual({ level: "QUORUM", from: "connection" });
    expect(levelInForce(undefined, { options: null })).toEqual({ level: "LOCAL_ONE", from: "default" });
  });

  it("the label names the level, where it comes from and what it asks for", () => {
    expect(consistencyLabel({}, {})).toBe("Consistency: LOCAL_ONE, the default. How many must answer: one replica in the node's datacenter.");
    expect(consistencyLabel({}, { options: { [CONSISTENCY_OPTION]: "ALL" } })).toBe("Consistency: ALL, from the connection's settings. How many must answer: every replica.");
    expect(consistencyLabel({ consistency: "ANY", serialConsistency: "LOCAL_SERIAL" }, {})).toBe(
      "Consistency: ANY, chosen for this tab. Cassandra refuses every SELECT at this level. Serial level: LOCAL_SERIAL.",
    );
  });

  it("the names are the ones the sidecar takes", () => {
    const names = (file: string, list: string) => {
      const code = readFileSync(join(process.cwd(), "sidecar/Querithm.Core", file), "utf8");
      return JSON.parse(code.slice(code.indexOf("[", code.indexOf(`string[] ${list} = `) + `string[] ${list} = `.length)).split(";")[0]);
    };
    expect(CONSISTENCY_LEVELS.map((l) => l.id)).toEqual(names("Sessions/ProfileRules.cs", "ConsistencyLevels"));
    expect(SERIAL_LEVELS.map((l) => l.id)).toEqual(names("Execution/RunOptionRules.cs", "SerialLevels"));
  });

  it("saved levels are taken back only when Querithm knows them", () => {
    expect(cleanLevels({ consistency: "TWO", serialConsistency: "SERIAL" })).toEqual({ consistency: "TWO", serialConsistency: "SERIAL" });
    for (const bad of ["SERIAL", "quorum", "", 7, null, ["ONE"], "<script>"]) expect(cleanLevels({ consistency: bad, serialConsistency: "ONE" })).toEqual({});
  });

  it("a run sends the tab's choice on Cassandra and nothing on any other engine", () => {
    const t = { consistency: "ALL", serialConsistency: "SERIAL", tracing: true };
    expect(tabRunOptions(t, "cassandra")).toEqual({ consistency: "ALL", serialConsistency: "SERIAL", tracing: true });
    expect(tabRunOptions({}, "cassandra")).toEqual({ consistency: null, serialConsistency: null, tracing: false });
    for (const e of ENGINE_LIST.filter((x) => x !== "cassandra")) expect(tabRunOptions(t, e)).toEqual({ consistency: null, serialConsistency: null, tracing: null });
  });
});

describe("ConsistencyChip", () => {
  it("shows on a Cassandra tab only", () => {
    const { rerender } = render(<Bar id="t1" />);
    expect(chip()).toHaveTextContent(/^LOCAL_ONE$/);
    rerender(<Bar id="t3" />);
    expect(screen.queryByRole("button")).toBeNull();
    rerender(<ConsistencyChip tab={undefined} />);
    expect(screen.queryByRole("button")).toBeNull();
  });

  it("shows the connection's level and says so", () => {
    render(<Bar id="t2" />);
    expect(chip()).toHaveTextContent(/^LOCAL_QUORUM$/);
    expect(chip()).toHaveAttribute("title", expect.stringContaining("from the connection's settings"));
    expect(chip()).toHaveAttribute("aria-label", chip().getAttribute("title"));
  });

  it("the menu sets this tab's level only, marks it, and goes back to the connection's", async () => {
    const user = userEvent.setup();
    render(<Bar id="t2" />);
    await user.click(chip());
    expect(item("The connection's level, LOCAL_QUORUM")).toHaveAttribute("aria-checked", "true");
    for (const l of CONSISTENCY_LEVELS) expect(item([l.id, l.what, l.id === "ANY" ? ANY_WARNING : ""].filter(Boolean).join(", "))).toHaveAttribute("aria-checked", "false");
    await user.click(item("QUORUM, most replicas of all datacenters together"));
    expect(tabOf("t2").consistency).toBe("QUORUM");
    expect(tabOf("t1").consistency).toBeUndefined();
    expect(chip()).toHaveTextContent(/^QUORUM$/);
    expect(chip()).toHaveAttribute("title", expect.stringContaining("chosen for this tab"));
    await user.click(chip());
    expect(item("QUORUM, most replicas of all datacenters together")).toHaveAttribute("aria-checked", "true");
    expect(item("The connection's level, LOCAL_QUORUM")).toHaveAttribute("aria-checked", "false");
    await user.click(item("The connection's level, LOCAL_QUORUM"));
    expect(tabOf("t2").consistency).toBeUndefined();
    expect(chip()).toHaveTextContent(/^LOCAL_QUORUM$/);
  });

  it("ANY says that no SELECT runs at it, in the menu and once chosen", async () => {
    const user = userEvent.setup();
    render(<Bar id="t1" />);
    await user.click(chip());
    expect(within(menu()).getByText("Cassandra refuses every SELECT at this level.")).toBeInTheDocument();
    await user.click(item("ANY, writes only, Cassandra refuses every SELECT at this level."));
    expect(chip()).toHaveAttribute("title", expect.stringContaining("Cassandra refuses every SELECT at this level."));
  });

  it("the serial level is off until chosen, and leaves the level alone", async () => {
    const user = userEvent.setup();
    render(<Bar id="t1" />);
    await user.click(chip());
    expect(item("Serial level: off, the server uses SERIAL")).toHaveAttribute("aria-checked", "true");
    await user.click(item("Serial level: LOCAL_SERIAL, IF conditions ask the node's datacenter"));
    expect(tabOf("t1")).toMatchObject({ serialConsistency: "LOCAL_SERIAL" });
    expect(tabOf("t1").consistency).toBeUndefined();
    expect(chip()).toHaveAttribute("title", expect.stringContaining("Serial level: LOCAL_SERIAL."));
    await user.click(chip());
    await user.click(item("Serial level: off, the server uses SERIAL"));
    expect(tabOf("t1").serialConsistency).toBeUndefined();
  });

  it("opens with ArrowDown and from the palette, moves with the arrows, and Escape gives focus back", async () => {
    const user = userEvent.setup();
    const { unmount } = render(<Bar id="t1" />);
    chip().focus();
    await user.keyboard("{ArrowDown}");
    expect(chip()).toHaveAttribute("aria-expanded", "true");
    expect(document.activeElement).toBe(item("The connection's level, LOCAL_ONE, the default"));
    await user.keyboard("{ArrowDown}{ArrowDown}{Enter}");
    expect(tabOf("t1").consistency).toBe("ONE");
    expect(document.activeElement).toBe(chip());
    act(() => expect(openConsistencyMenu()).toBe(true));
    expect(menu()).toBeInTheDocument();
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("menu")).toBeNull();
    expect(document.activeElement).toBe(chip());
    unmount();
    expect(openConsistencyMenu()).toBe(false);
  });

  it("another tab in front closes the menu", async () => {
    const user = userEvent.setup();
    const { rerender } = render(<Bar id="t1" />);
    await user.click(chip());
    rerender(<Bar id="t2" />);
    expect(screen.queryByRole("menu")).toBeNull();
    expect(chip()).toHaveTextContent(/^LOCAL_QUORUM$/);
  });
});
