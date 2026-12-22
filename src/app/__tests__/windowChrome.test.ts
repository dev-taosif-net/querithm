// Which top-bar layout a window gets (two-row top bar plan S3/S4, §3): the rule, the platform, the shell's frame, and
// the setting kept for the next start.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const h = vi.hoisted(() => ({ tauri: false, chromeKeep: vi.fn(async (_s: string) => {}), toast: vi.fn((..._a: unknown[]) => {}) }));
vi.mock("../../ipc/transport", () => ({
  get isTauri() {
    return h.tauri;
  },
}));
vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined), shell: { chromeKeep: (s: string) => h.chromeKeep(s) } }));
vi.mock("../../store/ui", () => ({ toast: (...a: unknown[]) => h.toast(...a) }));

import { browserChrome, chromeFor, keepTitleBar, platformOf, resetWindowChrome, shellTitleBar, titleBarAtStart, titleBarDescription, titleBarUnavailable, windowChrome } from "../windowChrome";
import { SHELL_KEEP_LIMIT_MS } from "../shellKeep";

const win = globalThis as unknown as { window?: { __QUERITHM_TITLE_BAR__?: unknown } };

beforeEach(() => {
  h.tauri = false;
  h.chromeKeep.mockReset();
  h.chromeKeep.mockResolvedValue(undefined);
  h.toast.mockClear();
  resetWindowChrome();
  win.window = {};
});
afterEach(() => {
  delete win.window;
  vi.useRealTimers();
});

describe("chromeFor", () => {
  it("not the desktop app and the System frame give the one-row layout; otherwise custom (Linux too), or mac on macOS", () => {
    for (const platform of ["windows", "macos", "linux"] as const) {
      expect(chromeFor({ tauri: false, titleBar: "app", platform }), `browser ${platform}`).toBe("none");
      expect(chromeFor({ tauri: true, titleBar: "system", platform }), `system ${platform}`).toBe("none");
    }
    // Linux keeps the native frame by default only (plan §3.3): a user who chose the app's title bar gets it.
    expect(chromeFor({ tauri: true, titleBar: "app", platform: "linux" })).toBe("custom");
    expect(chromeFor({ tauri: true, titleBar: "app", platform: "windows" })).toBe("custom");
    expect(chromeFor({ tauri: true, titleBar: "app", platform: "macos" })).toBe("mac");
  });
});

describe("platformOf", () => {
  it("reads the navigator", () => {
    expect(platformOf({ platform: "Win32", userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64)" })).toBe("windows");
    expect(platformOf({ platform: "MacIntel", userAgent: "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0)" })).toBe("macos");
    expect(platformOf({ platform: "Linux x86_64", userAgent: "Mozilla/5.0 (X11; Linux x86_64)" })).toBe("linux");
    expect(platformOf({ platform: "", userAgent: "Mozilla/5.0 (X11; Linux x86_64)" })).toBe("linux");
  });
});

describe("shellTitleBar", () => {
  it("reads only the two words the shell sends", () => {
    expect(shellTitleBar({ __QUERITHM_TITLE_BAR__: "app" })).toBe("app");
    expect(shellTitleBar({ __QUERITHM_TITLE_BAR__: "system" })).toBe("system");
    for (const other of [undefined, "", "App", "frameless", 1, { toString: () => "app" }]) expect(shellTitleBar({ __QUERITHM_TITLE_BAR__: other })).toBeUndefined();
    expect(shellTitleBar(undefined)).toBeUndefined();
  });
});

describe("browserChrome", () => {
  it("draws row 1 in the browser only when asked (?chrome=win / mac)", () => {
    expect(browserChrome("")).toBe("none");
    expect(browserChrome("?bench")).toBe("none");
    expect(browserChrome("?bench&chrome=win")).toBe("custom");
    expect(browserChrome("?chrome=mac")).toBe("mac");
    expect(browserChrome("?chrome=linux")).toBe("none");
  });
});

describe("windowChrome", () => {
  it("is the browser's one row in the tests (not the desktop app), whatever the shell's word", () => {
    win.window!.__QUERITHM_TITLE_BAR__ = "app";
    expect(windowChrome()).toBe("none");
    expect(titleBarAtStart()).toBeUndefined();
  });

  it("follows the frame the shell built, not the setting, and keeps it for the run", () => {
    h.tauri = true;
    const desktop = platformOf() === "macos" ? "mac" : "custom";
    win.window!.__QUERITHM_TITLE_BAR__ = "app";
    expect(windowChrome()).toBe(desktop);
    expect(titleBarAtStart()).toBe("app");
    win.window!.__QUERITHM_TITLE_BAR__ = "system";
    expect(windowChrome()).toBe(desktop); // fixed at start
    resetWindowChrome();
    expect(windowChrome()).toBe("none");
    expect(titleBarAtStart()).toBe("system");
  });

  it("draws row 1 when the shell named no frame (row 1 shown twice rather than no buttons), Linux too", () => {
    h.tauri = true;
    expect(windowChrome()).toBe(platformOf() === "macos" ? "mac" : "custom");
    // The value Settings compares with agrees with the layout.
    expect(titleBarAtStart()).toBe("app");
  });
});

describe("keepTitleBar (the setting → the shell)", () => {
  it("tells the shell each new value once, only in the desktop app", async () => {
    keepTitleBar("system");
    expect(h.chromeKeep).not.toHaveBeenCalled();
    h.tauri = true;
    keepTitleBar("system");
    await vi.waitFor(() => expect(h.chromeKeep.mock.calls).toEqual([["system"]]));
    keepTitleBar("system");
    keepTitleBar("app");
    await vi.waitFor(() => expect(h.chromeKeep.mock.calls).toEqual([["system"], ["app"]]));
  });

  it("gives up on a shell that does not answer and sends the next value", async () => {
    vi.useFakeTimers();
    h.tauri = true;
    h.chromeKeep.mockImplementationOnce(() => new Promise(() => {}));
    keepTitleBar("system");
    keepTitleBar("app");
    await vi.advanceTimersByTimeAsync(SHELL_KEEP_LIMIT_MS + 1);
    expect(h.chromeKeep.mock.calls).toEqual([["system"], ["app"]]);
  });

  it("never throws when the shell refuses, and says the choice was not kept", async () => {
    h.tauri = true;
    h.chromeKeep.mockRejectedValueOnce(new Error("access denied"));
    expect(() => keepTitleBar("system")).not.toThrow();
    await vi.waitFor(() => expect(h.toast).toHaveBeenCalledTimes(1));
    expect(h.toast.mock.calls[0][0]).toBe("warn");
    expect(h.toast.mock.calls[0][1]).toMatch(/Title bar choice \(System\).*access denied.*tries again when it starts/);
    expect(h.chromeKeep).toHaveBeenCalledTimes(1);
    await new Promise((r) => setTimeout(r, 0)); // the refusal settles
    // Not marked as told: the next start or change sends it again.
    keepTitleBar("system");
    await vi.waitFor(() => expect(h.chromeKeep).toHaveBeenCalledTimes(2));
  });
});

describe("titleBarUnavailable", () => {
  it("says why the setting changes nothing in the browser; in the desktop app it is a choice on every platform", () => {
    expect(titleBarUnavailable(false)).toMatch(/desktop app/);
    expect(titleBarUnavailable(true)).toBeNull();
  });
});

describe("titleBarDescription", () => {
  it("on Linux says what the app's title bar may lack there and that System brings the frame back after a restart", () => {
    const linux = titleBarDescription("linux");
    expect(linux).toMatch(/On Linux, Querithm's title bar may have no window shadow/);
    expect(linux).toMatch(/Wayland/);
    expect(linux).toMatch(/System brings the system's title bar back after a restart/);
    for (const p of ["windows", "macos"] as const) {
      expect(titleBarDescription(p)).not.toMatch(/Linux|Wayland/);
      expect(titleBarDescription(p)).toMatch(/next start/);
    }
  });
});
