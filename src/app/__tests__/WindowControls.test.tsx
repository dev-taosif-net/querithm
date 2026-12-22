// @vitest-environment jsdom
// The window buttons of the two-row title bar (plan S4): what each asks the window, Close through the shell's held close
// (never destroy), no focus taken, the maximized state read in the leaf after resizes, and window focus as an attribute.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";

const h = vi.hoisted(() => {
  const resized: Array<() => void> = [];
  const w = {
    minimize: vi.fn(async () => {}),
    toggleMaximize: vi.fn(async () => {}),
    close: vi.fn(async () => {}),
    destroy: vi.fn(async () => {}),
    isMaximized: vi.fn(async () => false),
    unlisten: vi.fn(),
    onResized: vi.fn(async (f: () => void) => {
      resized.push(f);
      return () => w.unlisten();
    }),
  };
  return { tauri: true, w, resized };
});
vi.mock("../../ipc/transport", () => ({
  get isTauri() {
    return h.tauri;
  },
}));
vi.mock("@tauri-apps/api/window", () => ({ getCurrentWindow: () => h.w }));

import { MAXIMIZED_READ_MS, WindowControls } from "../WindowControls";

beforeEach(() => {
  h.tauri = true;
  h.resized.length = 0;
  for (const f of [h.w.minimize, h.w.toggleMaximize, h.w.close, h.w.destroy, h.w.unlisten, h.w.onResized]) f.mockClear();
  h.w.isMaximized.mockReset().mockResolvedValue(false);
  document.documentElement.removeAttribute("data-window-focused");
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
});

const flush = () => act(async () => {});

describe("WindowControls", () => {
  it("draws Minimize, Maximize and Close: 46 × 32, out of the Tab order, above dialog backdrops", async () => {
    render(<WindowControls />);
    await flush();
    const buttons = screen.getAllByRole("button");
    expect(buttons.map((b) => b.getAttribute("aria-label"))).toEqual(["Minimize", "Maximize", "Close"]);
    for (const b of buttons) {
      expect(b.tabIndex).toBe(-1);
      expect(b.className).toContain("h-[32px]");
      expect(b.className).toContain("w-[46px]");
      const svg = b.querySelector("svg")!;
      expect([svg.getAttribute("width"), svg.getAttribute("height"), svg.getAttribute("stroke-width")]).toEqual(["10", "10", "1"]);
    }
    expect(buttons[2].className).toContain("q-caption-close");
    expect(buttons[0].parentElement!.className).toContain("z-50");
  });

  it("each button asks the window; Close asks it to close (the shell's held close, H4) and never destroys it", async () => {
    render(<WindowControls />);
    await flush();
    fireEvent.click(screen.getByRole("button", { name: "Minimize" }));
    fireEvent.click(screen.getByRole("button", { name: "Maximize" }));
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    expect(h.w.minimize).toHaveBeenCalledTimes(1);
    expect(h.w.toggleMaximize).toHaveBeenCalledTimes(1);
    expect(h.w.close).toHaveBeenCalledTimes(1);
    expect(h.w.destroy).not.toHaveBeenCalled();
  });

  it("a press takes no focus from the editor", async () => {
    const editor = document.createElement("textarea");
    document.body.append(editor);
    editor.focus();
    render(<WindowControls />);
    await flush();
    for (const name of ["Minimize", "Maximize", "Close"]) {
      const down = new MouseEvent("mousedown", { bubbles: true, cancelable: true });
      screen.getByRole("button", { name }).dispatchEvent(down);
      expect(down.defaultPrevented, name).toBe(true);
    }
    expect(document.activeElement).toBe(editor);
    editor.remove();
  });

  it("reads the maximized state at start and 100 ms after the last resize: Restore down while maximized", async () => {
    vi.useFakeTimers();
    h.w.isMaximized.mockResolvedValue(true);
    render(<WindowControls />);
    await flush();
    expect(screen.getByRole("button", { name: "Restore down" })).toBeTruthy();
    expect(h.w.isMaximized).toHaveBeenCalledTimes(1);
    h.w.isMaximized.mockResolvedValue(false);
    // A drag of an edge: many resizes, one read after the last.
    for (let i = 0; i < 5; i++) {
      h.resized[0]();
      await act(async () => vi.advanceTimersByTime(MAXIMIZED_READ_MS - 10));
    }
    expect(h.w.isMaximized).toHaveBeenCalledTimes(1);
    await act(async () => vi.advanceTimersByTime(10));
    expect(h.w.isMaximized).toHaveBeenCalledTimes(2);
    expect(screen.getByRole("button", { name: "Maximize" })).toBeTruthy();
  });

  it("stops listening when it goes", async () => {
    const { unmount } = render(<WindowControls />);
    await flush();
    unmount();
    expect(h.w.unlisten).toHaveBeenCalledTimes(1);
  });

  it("puts the window's focus on <html data-window-focused>, with no re-render", async () => {
    render(<WindowControls />);
    await flush();
    expect(document.documentElement.getAttribute("data-window-focused")).toBe(String(document.hasFocus()));
    window.dispatchEvent(new Event("blur"));
    expect(document.documentElement.getAttribute("data-window-focused")).toBe("false");
    window.dispatchEvent(new Event("focus"));
    expect(document.documentElement.getAttribute("data-window-focused")).toBe("true");
  });

  it("in the browser (?chrome=win) the buttons are drawn and do nothing", async () => {
    h.tauri = false;
    render(<WindowControls />);
    await flush();
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    fireEvent.click(screen.getByRole("button", { name: "Minimize" }));
    expect(h.w.close).not.toHaveBeenCalled();
    expect(h.w.minimize).not.toHaveBeenCalled();
    expect(h.w.onResized).not.toHaveBeenCalled();
  });

  it("no app code destroys the window: the webview has no destroy permission and never asks", async () => {
    const { readFileSync, readdirSync, statSync } = await import("node:fs");
    const { join } = await import("node:path");
    const files: string[] = [];
    const walk = (d: string) => {
      for (const n of readdirSync(d)) {
        const p = join(d, n);
        if (statSync(p).isDirectory()) {
          if (n !== "__tests__") walk(p);
        } else if (/\.tsx?$/.test(n)) files.push(p);
      }
    };
    walk(join(process.cwd(), "src"));
    // Every file that reaches the window API (uPlot's chart.destroy() is not the window's).
    const offenders = files.filter((f) => {
      const text = readFileSync(f, "utf8");
      return /plugin:window\|destroy/.test(text) || (/@tauri-apps\/api\/(window|webviewWindow)/.test(text) && /\.destroy\(/.test(text));
    });
    expect(files.some((f) => f.endsWith("WindowControls.tsx"))).toBe(true);
    expect(offenders).toEqual([]);
  });
});
