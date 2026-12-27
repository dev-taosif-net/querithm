// @vitest-environment jsdom
// The row-limit button beside Run (two-row top bar plan S1): an icon and a number in quiet colours, a menu that sets the
// app-wide settings.maxRows, Custom… within 1 to 10,000,000 with the memory warning above 1,000,000, No limit (∞) with
// its warning, and the value kept through the settings store across restarts.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import "./domPolyfills";

const rpc = vi.hoisted(() => vi.fn(async (..._a: unknown[]) => undefined as unknown));
vi.mock("../../ipc/client", () => ({ rpc: (...a: unknown[]) => rpc(...a), shell: {}, onNotify: () => () => {} }));

import { RowLimitChip } from "../RowLimitChip";
import { openRowLimitMenu, parseRowLimit, ROW_LIMIT_NOT_SHOWING, ROW_LIMIT_MEMORY_WARNING, rowLimitFace, rowLimitLabel } from "../rowLimit";
import { defaultSettings, useSettings } from "../../store/settings";
import { fakeSettingsDb } from "../../store/__tests__/fakeSettingsDb";

beforeEach(() => {
  rpc.mockReset();
  rpc.mockResolvedValue(undefined);
  useSettings.setState({ ...defaultSettings, loaded: true });
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

const chip = () => screen.getByRole("button", { name: /^Row limit:/ });
const menu = () => screen.getByRole("menu", { name: "Rows read per result set" });
const item = (name: RegExp) => within(menu()).getByRole("menuitemradio", { name });

describe("rowLimitFace / rowLimitLabel / parseRowLimit", () => {
  it("a short number on the face, the words in the label", () => {
    expect(rowLimitFace(50_000)).toBe("50k");
    expect(rowLimitFace(10_000)).toBe("10k");
    expect(rowLimitFace(1_000)).toBe("1k");
    expect(rowLimitFace(12_345)).toBe("12.3k");
    expect(rowLimitFace(800)).toBe("800");
    expect(rowLimitFace(1_500_000)).toBe("1.5M");
    expect(rowLimitFace(10_000_000)).toBe("10M");
    expect(rowLimitFace(0)).toBe("∞");
    expect(rowLimitLabel(50_000)).toBe("Row limit: Querithm stops reading after 50,000 rows per result set. The server still runs the whole query.");
    expect(rowLimitLabel(1)).toMatch(/after 1 row per result set/);
    expect(rowLimitLabel(0)).toBe("Row limit: no limit");
  });

  it("a custom limit is a whole number from 1 to 10,000,000 (thousands separators allowed)", () => {
    expect(parseRowLimit("25000")).toBe(25_000);
    expect(parseRowLimit(" 1,000,000 ")).toBe(1_000_000);
    expect(parseRowLimit("1")).toBe(1);
    expect(parseRowLimit("10000000")).toBe(10_000_000);
    for (const bad of ["0", "10000001", "-5", "1.5", "", "abc", "1e6"]) expect(parseRowLimit(bad), bad).toBeNull();
  });
});

describe("RowLimitChip", () => {
  it("shows an icon and the number, no words, in quiet colours at the default, a changed value and No limit", () => {
    render(<RowLimitChip />);
    for (const [v, face] of [[50_000, "50k"], [10_000, "10k"], [0, "∞"]] as const) {
      act(() => useSettings.setState({ maxRows: v }));
      expect(chip()).toHaveTextContent(new RegExp(`^${face}$`));
      expect(chip().querySelectorAll("svg")).toHaveLength(2); // the row-limit icon and the chevron
      expect(chip().className).toMatch(/\btext-fg\b/);
      expect(chip().className).toMatch(/\bborder-line\b/);
      expect(chip().className).not.toMatch(/text-warn|border-warn|text-err|text-accent/);
      expect(chip()).toHaveAttribute("title", rowLimitLabel(v));
    }
  });

  it.each([
    [/^1,000 rows/, 1_000, "1k"],
    [/^10,000 rows/, 10_000, "10k"],
    [/^50,000 rows, default/, 50_000, "50k"],
    [/^100,000 rows/, 100_000, "100k"],
  ])("the menu's %s sets settings.maxRows", async (name, value, face) => {
    useSettings.setState({ maxRows: 1_234 });
    const user = userEvent.setup();
    render(<RowLimitChip />);
    await user.click(chip());
    expect(menu()).toHaveTextContent("Rows read per result set");
    await user.click(item(name));
    expect(useSettings.getState().maxRows).toBe(value);
    expect(chip()).toHaveTextContent(face);
    await user.click(chip());
    expect(item(name)).toHaveAttribute("aria-checked", "true");
  });

  it("No limit stores 0, shows ∞, and its item carries the memory warning", async () => {
    const user = userEvent.setup();
    render(<RowLimitChip />);
    await user.click(chip());
    const none = item(/^No limit/);
    // The warning sits under the item (a control's label never wraps), and the item's name carries it.
    expect(within(menu()).getByText(ROW_LIMIT_MEMORY_WARNING)).toBeInTheDocument();
    expect(none).toHaveAttribute("aria-label", `No limit, ${ROW_LIMIT_MEMORY_WARNING}`);
    await user.click(none);
    expect(useSettings.getState().maxRows).toBe(0);
    expect(chip()).toHaveTextContent("∞");
    expect(chip()).toHaveAttribute("aria-label", "Row limit: no limit");
  });

  it("Custom… takes 1 to 10,000,000, refuses the rest, warns above 1,000,000, and Escape changes nothing", async () => {
    const user = userEvent.setup();
    render(<RowLimitChip />);
    await user.click(chip());
    await user.click(item(/^Custom…/));
    const dialog = screen.getByRole("dialog", { name: "Custom row limit" });
    const field = within(dialog).getByRole("textbox", { name: "Rows read per result set" });
    expect(field).toHaveValue("50000");
    expect(document.activeElement).toBe(field);
    for (const bad of ["0", "10000001", "abc"]) {
      await user.clear(field);
      await user.type(field, bad);
      expect(field).toHaveAttribute("aria-invalid", "true");
      expect(within(dialog).getByText("Enter a whole number from 1 to 10,000,000.")).toBeInTheDocument();
      await user.click(within(dialog).getByRole("button", { name: "Set" }));
      expect(useSettings.getState().maxRows).toBe(50_000);
    }
    await user.clear(field);
    await user.type(field, "1000000");
    expect(within(dialog).queryByText(ROW_LIMIT_MEMORY_WARNING)).toBeNull();
    await user.clear(field);
    await user.type(field, "1000001");
    expect(within(dialog).getByText(ROW_LIMIT_MEMORY_WARNING)).toBeInTheDocument();
    await user.keyboard("{Escape}");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(useSettings.getState().maxRows).toBe(50_000);
    expect(document.activeElement).toBe(chip());
  });

  it("Custom…: a press outside closes it and leaves focus where it went; a press on the button closes it, never opens the menu over it", async () => {
    const user = userEvent.setup();
    render(<><RowLimitChip /><button type="button">elsewhere</button></>);
    await user.click(chip());
    await user.click(item(/^Custom…/));
    await user.click(screen.getByRole("button", { name: "elsewhere" }));
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "elsewhere" }));
    await user.click(chip());
    await user.click(item(/^Custom…/));
    await user.click(chip());
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByRole("menu")).toBeNull();
    expect(useSettings.getState().maxRows).toBe(50_000);
  });

  it("asked for the menu while Custom… is open (palette, Settings), Custom… stays with its number and takes the focus", async () => {
    const user = userEvent.setup();
    render(<RowLimitChip />);
    await user.click(chip());
    await user.click(item(/^Custom…/));
    const field = screen.getByRole("textbox", { name: "Rows read per result set" });
    await user.clear(field);
    await user.type(field, "1234");
    act(() => void openRowLimitMenu());
    expect(screen.getByRole("dialog", { name: "Custom row limit" })).toBeInTheDocument();
    expect(field).toHaveValue("1234");
    expect(document.activeElement).toBe(field);
    expect(screen.queryByRole("menu")).toBeNull();
  });

  it("Custom…: Tab out of it closes it", async () => {
    const user = userEvent.setup();
    render(<><RowLimitChip /><button type="button">after</button></>);
    await user.click(chip());
    await user.click(item(/^Custom…/));
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    await user.tab({ shift: true }); // from the field to the button before it in the page
    expect(document.activeElement).not.toBe(chip());
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("Custom… applies with Enter, shows the custom value checked in the menu, and gives focus back", async () => {
    const user = userEvent.setup();
    render(<RowLimitChip />);
    await user.click(chip());
    await user.click(item(/^Custom…/));
    const field = screen.getByRole("textbox", { name: "Rows read per result set" });
    await user.clear(field);
    await user.type(field, "10000000{Enter}");
    expect(useSettings.getState().maxRows).toBe(10_000_000);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(chip()).toHaveTextContent("10M");
    expect(document.activeElement).toBe(chip());
    await user.click(chip());
    expect(item(/^Custom…, 10,000,000 rows/)).toHaveAttribute("aria-checked", "true");
    expect(item(/^50,000 rows/)).toHaveAttribute("aria-checked", "false");
  });

  it("the palette's Row limit… opens the menu; ArrowDown on the button too", async () => {
    render(<RowLimitChip />);
    expect(screen.queryByRole("menu")).toBeNull();
    act(() => void openRowLimitMenu());
    expect(menu()).toBeInTheDocument();
    expect(document.activeElement).toBe(item(/^50,000 rows/)); // on the limit in use
    expect(chip()).toHaveAttribute("aria-expanded", "true");
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(screen.queryByRole("menu")).toBeNull();
    fireEvent.keyDown(chip(), { key: "ArrowDown" });
    expect(menu()).toBeInTheDocument();
    cleanup();
    expect(openRowLimitMenu()).toBe(false); // no top bar: nothing to open (the command then says so)
    expect(ROW_LIMIT_NOT_SHOWING).toMatch(/toolbar/);
  });

  it("the value is the app-wide setting: saved through the settings store and back after a restart", async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const db = fakeSettingsDb({});
    rpc.mockImplementation((m: unknown, a: unknown) => db.handle(m as string, a));
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    render(<RowLimitChip />);
    await user.click(chip());
    await user.click(item(/^10,000 rows/));
    await act(() => vi.advanceTimersByTimeAsync(1000));
    expect(db.read()).toMatchObject({ maxRows: 10_000 });
    // A restart: the store starts from the defaults and loads what was saved.
    act(() => useSettings.setState({ ...defaultSettings, loaded: false }));
    expect(chip()).toHaveTextContent("50k");
    await act(() => useSettings.getState().load());
    expect(useSettings.getState().maxRows).toBe(10_000);
    expect(chip()).toHaveTextContent("10k");
  });
});
