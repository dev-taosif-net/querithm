// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import "../../app/__tests__/domPolyfills";

const h = vi.hoisted(() => ({
  available: vi.fn((_family: string): boolean | null => true),
  mono: vi.fn((_family: string): boolean | null => true),
}));

vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined), shell: { appInfo: async () => ({ version: "0.1.9", platform: "linux", bench: false, dataDir: "/x" }), updateCheck: async () => null, status: async () => ({ state: "running" }) }, onUpdateProgress: () => () => {} }));
vi.mock("../../ipc/transport", () => ({ isTauri: true }));
vi.mock("../../explorer/explorerWindow", () => ({ explorerAction: vi.fn() }));
vi.mock("../../app/commands", () => ({ commands: [], keysFor: () => [] }));
// jsdom has no canvas: the installed-font and monospace checks are the test's.
vi.mock("../../theme/fonts", async (orig) => ({
  ...(await orig<typeof import("../../theme/fonts")>()),
  isFontAvailable: (f: string) => h.available(f),
  isMonospace: (f: string) => h.mono(f),
}));

import { SettingsDialog } from "../SettingsDialog";
import { SettingRow } from "../SettingRow";
import { defOf } from "../registry";
import { defaultSettings, useSettings, useSettingsStatus } from "../../store/settings";
import { useUi } from "../../store/ui";
import { forgetFontChecks, FONT_KEYS } from "../fontSettings";
import { resetFontEffects, useFontStatus } from "../../app/fontEffects";
import { gridMetrics } from "../../theme/fonts";

const close = vi.fn();
const open = () => render(<SettingsDialog close={close} page="appearance" />);
const status = () => screen.getByRole("status").textContent;
const raf = () => act(async () => { await new Promise((r) => requestAnimationFrame(() => r(null))); });
const editorFont = () => screen.getByRole("combobox", { name: "Editor Font" });
const gridFont = () => screen.getByRole("combobox", { name: "Results grid Font" });
const preset = (name: string) => within(screen.getByRole("radiogroup", { name: "Text size" })).getByRole("radio", { name });

beforeEach(() => {
  vi.clearAllMocks();
  resetFontEffects(); // an apply a previous test's retry started never lands in this one
  h.available.mockImplementation(() => true);
  h.mono.mockImplementation(() => true);
  forgetFontChecks();
  useSettings.setState({ ...defaultSettings, loaded: true });
  useSettingsStatus.setState({ save: "saved", error: undefined, loadFailed: false });
  useUi.setState({ dialogs: [], toasts: [] });
});
afterEach(() => cleanup());

describe("Appearance → Readability", () => {
  it("a preset sets all its values and says so; changing one number shows Custom", async () => {
    open();
    const user = userEvent.setup();
    expect(preset("Comfortable")).toBeChecked();
    expect(preset("Custom")).toBeDisabled();
    await user.click(preset("Large"));
    expect(useSettings.getState()).toMatchObject({ editorFontSize: 15, editorLineHeight: 160, gridFontSize: 14, gridRowDensity: "comfortable" });
    expect(preset("Large")).toBeChecked();
    await raf();
    await waitFor(() => expect(status()).toBe("Readability Large: editor font 15 px, results grid font 14 px."));
    // Each preset's line height is one of the line spacing choices (Large: Normal, 160 %).
    expect(within(screen.getByRole("radiogroup", { name: "Line spacing" })).getByRole("radio", { name: "Normal" })).toBeChecked();
    const size = screen.getByRole("spinbutton", { name: "Font size" });
    fireEvent.focus(size);
    fireEvent.change(size, { target: { value: "16" } });
    expect(preset("Custom")).toBeChecked();
    expect(preset("Custom")).toBeEnabled();
  });

  it("the preview is hidden from screen readers and is drawn at the chosen sizes", () => {
    useSettings.setState({ gridFontSize: 14, gridRowDensity: "compact", editorFontSize: 15 });
    const { container } = open();
    const preview = container.ownerDocument.querySelector<HTMLElement>("[data-font-preview]")!;
    expect(preview).toHaveAttribute("aria-hidden", "true");
    expect(preview.querySelector<HTMLElement>("[data-font-preview-editor]")!.style.fontSize).toBe("15px");
    const grid = preview.querySelector<HTMLElement>("[data-font-preview-grid]")!;
    expect(grid.dataset.rowHeight).toBe(String(gridMetrics({ gridFontSize: 14, gridFontWeight: "400", gridRowDensity: "compact" }).row));
    // The NULL chip's word is drawn at the cell font, as the grid's chip is (it was 1 px smaller).
    expect(within(grid).getByText("NULL").style.fontSize).toBe(`${gridMetrics({ gridFontSize: 14, gridFontWeight: "400", gridRowDensity: "compact" }).font}px`);
    expect(grid.textContent).toContain("Left at the front desk");
  });

  it("the comment is italic only when the font has an italic face", () => {
    const { container } = open();
    const comment = () => container.ownerDocument.querySelector<HTMLElement>('[data-font-preview-editor] [data-role="comment"]')!;
    expect(comment().style.fontStyle).toBe("italic");
    act(() => useSettings.getState().set({ editorFontFamily: "jetbrains-mono" }));
    expect(comment().style.fontStyle).not.toBe("italic");
  });

  it("Reset fonts to defaults asks once and puts back only the font keys", async () => {
    useSettings.setState({ editorFontSize: 18, gridRowDensity: "compact", editorFontWeight: "500", wordWrap: true, uiScale: 120 });
    open();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Reset fonts to defaults" }));
    expect(screen.getByText("Reset 3 font settings?")).toBeInTheDocument();
    await raf();
    await user.click(screen.getByRole("button", { name: "Reset" }));
    const st = useSettings.getState();
    for (const k of FONT_KEYS) expect(st[k]).toEqual(defaultSettings[k]);
    expect(st).toMatchObject({ wordWrap: true, uiScale: 120 });
    expect(screen.queryByRole("button", { name: "Reset fonts to defaults" })).toBeNull();
    await raf();
    await waitFor(() => expect(status()).toBe("3 font settings reset to the defaults."));
  });
});

describe("Appearance → font picker (APG select-only combobox)", () => {
  it("opens with the keyboard, moves with arrows, chooses with Enter, and Escape closes the list only", async () => {
    open();
    const cb = editorFont();
    expect(cb).toHaveAttribute("aria-expanded", "false");
    expect(cb).toHaveTextContent("Cascadia Mono");
    cb.focus();
    fireEvent.keyDown(cb, { key: "ArrowDown" });
    expect(cb).toHaveAttribute("aria-expanded", "true");
    const list = screen.getByRole("listbox");
    expect(within(list).getAllByRole("option").map((o) => o.textContent)).toEqual([
      "Cascadia Mono (current)SELECT 0Oo 1lI", "JetBrains MonoSELECT 0Oo 1lI", "System monospaceSELECT 0Oo 1lI", "Other installed font…",
    ]);
    expect(cb.getAttribute("aria-activedescendant")).toBe(within(list).getAllByRole("option")[0].id);
    fireEvent.keyDown(cb, { key: "ArrowDown" });
    const active = document.getElementById(cb.getAttribute("aria-activedescendant")!)!;
    expect(active).toHaveTextContent(/^JetBrains Mono/);
    expect(active).toHaveAttribute("aria-selected", "true");
    // Escape is the list's: the dialog stays open.
    fireEvent.keyDown(cb, { key: "Escape" });
    expect(cb).toHaveAttribute("aria-expanded", "false");
    expect(close).not.toHaveBeenCalled();
    expect(useSettings.getState().editorFontFamily).toBe("cascadia-mono");
    fireEvent.keyDown(cb, { key: "ArrowDown" });
    fireEvent.keyDown(cb, { key: "End" });
    fireEvent.keyDown(cb, { key: "ArrowUp" });
    fireEvent.keyDown(cb, { key: "Enter" });
    expect(useSettings.getState().editorFontFamily).toBe("system");
    expect(cb).toHaveAttribute("aria-expanded", "false");
    // Typing jumps to the font whose name starts with the letter.
    fireEvent.keyDown(cb, { key: "j" });
    fireEvent.keyDown(cb, { key: " " });
    expect(useSettings.getState().editorFontFamily).toBe("jetbrains-mono");
  });

  it("a font that is not installed says so and cannot be chosen; the check runs when the list opens", async () => {
    h.available.mockImplementation(() => false);
    open();
    expect(h.available).not.toHaveBeenCalled();
    const cb = editorFont();
    cb.focus();
    fireEvent.keyDown(cb, { key: "ArrowDown" });
    expect(h.available).toHaveBeenCalled();
    const system = screen.getByRole("option", { name: /^System monospace/ });
    expect(system).toHaveAttribute("aria-disabled", "true");
    expect(system).toHaveTextContent("— not installed");
    // Arrow keys skip it; a click does nothing.
    fireEvent.keyDown(cb, { key: "ArrowDown" });
    fireEvent.keyDown(cb, { key: "ArrowDown" });
    expect(document.getElementById(cb.getAttribute("aria-activedescendant")!)).toHaveTextContent(/^Other installed font/);
    await userEvent.setup().click(system);
    expect(useSettings.getState().editorFontFamily).toBe("cascadia-mono");
  });

  it("Other installed font… shows a name field: an invalid draft shows the problem and stores nothing", async () => {
    open();
    const user = userEvent.setup();
    const cb = editorFont();
    cb.focus();
    fireEvent.keyDown(cb, { key: "End" });
    fireEvent.keyDown(cb, { key: "Enter" });
    await raf();
    const field = screen.getByRole("textbox", { name: "Editor font name" });
    expect(document.activeElement).toBe(field);
    expect(field).toHaveAttribute("maxLength", "64");
    await user.type(field, "a;b{Enter}");
    expect(field).toHaveAttribute("aria-invalid", "true");
    expect(field).toHaveAccessibleDescription(/letters, digits, spaces/);
    expect(useSettings.getState()).toMatchObject({ editorFontFamily: "cascadia-mono", editorFontCustom: "" });
    await user.clear(field);
    await user.type(field, "monospace{Enter}");
    expect(useSettings.getState().editorFontCustom).toBe("");
    await user.clear(field);
    await user.type(field, "  Fira   Code {Enter}");
    expect(useSettings.getState()).toMatchObject({ editorFontFamily: "custom", editorFontCustom: "Fira Code" });
    expect(field).not.toHaveAttribute("aria-invalid");
    expect(cb).toHaveTextContent("Fira Code");
  });

  it("a missing chosen font warns which font is used instead, and the button switches to it", async () => {
    h.available.mockImplementation(() => false);
    useSettings.setState({ editorFontFamily: "custom", editorFontCustom: "NoSuchFont123" });
    open();
    const warning = "NoSuchFont123 isn't installed on this computer. Querithm is using Cascadia Mono.";
    expect(screen.getByText(warning)).toBeInTheDocument();
    expect(editorFont()).toHaveAccessibleDescription(new RegExp(warning.replace(/\./g, "\\.")));
    await userEvent.setup().click(screen.getByRole("button", { name: "Use Cascadia Mono" }));
    expect(useSettings.getState().editorFontFamily).toBe("cascadia-mono");
    expect(screen.queryByText(warning)).toBeNull();
    await raf();
    expect(document.activeElement).toBe(editorFont());
  });

  it("a font installed since Settings last showed it is found when Settings opens again: no stale warning", async () => {
    h.available.mockImplementation((f) => f !== "Hack");
    useSettings.setState({ editorFontFamily: "custom", editorFontCustom: "Hack" });
    useFontStatus.setState({ editor: "missing", grid: "missing" });
    try {
      open();
      const warning = "Hack isn't installed on this computer. Querithm is using Cascadia Mono.";
      expect(screen.getByText(warning)).toBeInTheDocument();
      await act(async () => {}); // the retry this opening started has finished (still missing)
      expect(useFontStatus.getState().editor).toBe("missing");
      cleanup();
      h.available.mockImplementation(() => true); // installed meanwhile
      open();
      await waitFor(() => expect(useFontStatus.getState().editor).toBe("ok"));
      await waitFor(() => expect(screen.queryByText(warning)).toBeNull());
      expect(screen.queryByRole("button", { name: "Use Cascadia Mono" })).toBeNull();
    } finally {
      useFontStatus.setState({ editor: "ok", grid: "ok" });
    }
  });

  it("when the default font itself did not load, the warning offers no button that would change nothing", () => {
    useFontStatus.setState({ editor: "failed", grid: "failed", editorFor: "cascadia-mono|", gridFor: "cascadia-mono|" });
    try {
      open();
      expect(screen.getByText(/^Cascadia Mono could not be loaded\. Querithm is using an installed monospace font/)).toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Use Cascadia Mono" })).toBeNull();
    } finally {
      useFontStatus.setState({ editor: "ok", grid: "ok", editorFor: "", gridFor: "" });
    }
  });

  it("a stored name with extra spaces is shown as stored after Enter", async () => {
    useSettings.setState({ editorFontFamily: "custom", editorFontCustom: "Fira Code" });
    open();
    const user = userEvent.setup();
    const field = screen.getByRole("textbox", { name: "Editor font name" }) as HTMLInputElement;
    await user.clear(field);
    await user.type(field, "Fira  Code{Enter}");
    expect(useSettings.getState().editorFontCustom).toBe("Fira Code");
    expect(field.value).toBe("Fira Code");
  });

  it("text under 11 px carries a note; the font size says its unit in words", () => {
    useSettings.setState({ editorFontSize: 10 });
    open();
    const size = screen.getByRole("spinbutton", { name: "Font size" });
    expect(size).toHaveAccessibleDescription(/Text under 11 px is hard to read for many people\./);
    expect(size).toHaveAttribute("aria-valuetext", "10 pixels");
    expect(screen.getByRole("spinbutton", { name: "Results grid Font size" })).toHaveAttribute("aria-valuetext", "12 pixels");
  });
});

describe("Appearance → Results grid font", () => {
  it("Use the editor font is on by default and makes the grid Font inactive with a note; off gives the grid its own", async () => {
    open();
    const user = userEvent.setup();
    const follow = screen.getByRole("checkbox", { name: "Use the editor font" });
    expect(follow).toBeChecked();
    expect(gridFont()).toHaveAttribute("aria-disabled", "true");
    expect(gridFont()).toHaveAccessibleDescription(/Follows the editor font\./);
    gridFont().focus();
    fireEvent.keyDown(gridFont(), { key: "ArrowDown" });
    expect(gridFont()).toHaveAttribute("aria-expanded", "false");
    await user.click(follow);
    expect(useSettings.getState().gridFontFamily).toBe("cascadia-mono");
    expect(gridFont()).not.toHaveAttribute("aria-disabled");
    fireEvent.keyDown(gridFont(), { key: "ArrowDown" });
    fireEvent.keyDown(gridFont(), { key: "ArrowDown" });
    fireEvent.keyDown(gridFont(), { key: "Enter" });
    expect(useSettings.getState().gridFontFamily).toBe("jetbrains-mono");
    await user.click(follow);
    expect(useSettings.getState().gridFontFamily).toBe("editor");
    await user.click(follow);
    expect(useSettings.getState().gridFontFamily).toBe("jetbrains-mono"); // its own last font comes back
  });

  it("the grid's own last font is remembered by the picker on screen, never across Settings openings or tests", async () => {
    open();
    const user = userEvent.setup();
    await user.click(screen.getByRole("checkbox", { name: "Use the editor font" }));
    useSettings.setState({ gridFontFamily: "jetbrains-mono" });
    await user.click(screen.getByRole("checkbox", { name: "Use the editor font" }));
    expect(useSettings.getState().gridFontFamily).toBe("editor");
    cleanup();
    open();
    await user.click(screen.getByRole("checkbox", { name: "Use the editor font" }));
    // A new picker knows no earlier grid font: the editor's, so nothing visibly changes.
    expect(useSettings.getState().gridFontFamily).toBe("cascadia-mono");
  });

  it("a typed name kept after picking a preset is not a change: the row is not Modified and offers no Reset", async () => {
    useSettings.setState({ editorFontFamily: "custom", editorFontCustom: "Hack" });
    open();
    const reset = () => screen.queryAllByRole("button", { name: /^Reset Font to the default/ });
    expect(reset()).toHaveLength(1);
    const cb = editorFont();
    cb.focus();
    fireEvent.keyDown(cb, { key: "Home" });
    fireEvent.keyDown(cb, { key: "Enter" });
    expect(useSettings.getState()).toMatchObject({ editorFontFamily: "cascadia-mono", editorFontCustom: "Hack" });
    expect(reset()).toHaveLength(0);
    // Back to Other installed font…: the typed name is still there.
    fireEvent.keyDown(cb, { key: "End" });
    fireEvent.keyDown(cb, { key: "Enter" });
    expect(useSettings.getState()).toMatchObject({ editorFontFamily: "custom", editorFontCustom: "Hack" });
  });

  it("the warning follows what draws instead when only that changes (the default arriving late)", () => {
    h.available.mockImplementation((f) => f !== "Gone");
    useSettings.setState({ editorFontFamily: "custom", editorFontCustom: "Gone" });
    useFontStatus.setState({ editor: "missing", editorFor: "custom|Gone", editorUsing: "installed" });
    try {
      render(<SettingRow def={defOf("editorFontFamily")} announce={() => {}} />);
      expect(screen.getByText("Gone isn't installed on this computer. Querithm is using an installed monospace font.")).toBeInTheDocument();
      act(() => useFontStatus.setState({ editorUsing: "default" }));
      expect(screen.getByText("Gone isn't installed on this computer. Querithm is using Cascadia Mono.")).toBeInTheDocument();
    } finally {
      useFontStatus.setState({ editor: "ok", grid: "ok", editorFor: "", gridFor: "", editorUsing: "default", gridUsing: "default" });
    }
  });

  it("a font uninstalled since Settings last showed it is warned about when Settings opens again (no stale check)", async () => {
    useSettings.setState({ editorFontFamily: "custom", editorFontCustom: "Hack" });
    // The row alone, so nothing else on the page re-renders it: only the fresh checks can bring the warning.
    const row = () => render(<SettingRow def={defOf("editorFontFamily")} announce={() => {}} />);
    row();
    const warning = "Hack isn't installed on this computer. Querithm is using Cascadia Mono.";
    expect(screen.queryByText(warning)).toBeNull();
    cleanup();
    h.available.mockImplementation((f) => f !== "Hack"); // uninstalled meanwhile; no font status changes
    row();
    await waitFor(() => expect(screen.getByText(warning)).toBeInTheDocument());
  });

  it("refuses a proportional font for the grid with a note, and stores nothing", async () => {
    h.mono.mockImplementation((f) => f !== "Segoe UI");
    useSettings.setState({ gridFontFamily: "cascadia-mono" });
    open();
    const user = userEvent.setup();
    gridFont().focus();
    fireEvent.keyDown(gridFont(), { key: "End" });
    fireEvent.keyDown(gridFont(), { key: "Enter" });
    await raf();
    const field = screen.getByRole("textbox", { name: "Results grid font name" });
    await user.type(field, "Segoe UI{Enter}");
    expect(screen.getByText("Segoe UI is not a monospace font. The results grid needs one whose letters all have the same width.")).toBeInTheDocument();
    expect(useSettings.getState()).toMatchObject({ gridFontFamily: "cascadia-mono", gridFontCustom: "" });
    await user.clear(field);
    await user.type(field, "Consolas{Enter}");
    expect(useSettings.getState()).toMatchObject({ gridFontFamily: "custom", gridFontCustom: "Consolas" });
  });

  it("density and weight are radio groups named for the grid; density offers Comfortable and Compact only", async () => {
    open();
    const user = userEvent.setup();
    expect(screen.queryByRole("radiogroup", { name: "Row height" })).toBeNull();
    const density = screen.getByRole("radiogroup", { name: "Results grid Density" });
    expect(within(density).getAllByRole("radio").map((r) => r.getAttribute("aria-label") ?? r.closest("label")?.textContent?.trim())).toEqual(["Comfortable", "Compact"]);
    await user.click(within(density).getByRole("radio", { name: "Compact" }));
    await user.click(within(screen.getByRole("radiogroup", { name: "Results grid font Weight" })).getByRole("radio", { name: "Medium" }));
    await user.click(within(screen.getByRole("radiogroup", { name: "Editor font Weight" })).getByRole("radio", { name: "Semibold" }));
    await user.click(within(screen.getByRole("radiogroup", { name: "Line spacing" })).getByRole("radio", { name: "Tight" }));
    expect(useSettings.getState()).toMatchObject({ gridRowDensity: "compact", gridFontWeight: "500", editorFontWeight: "600", editorLineHeight: 150 });
  });
});
