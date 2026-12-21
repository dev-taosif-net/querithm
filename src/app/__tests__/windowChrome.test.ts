// Which top-bar layout a window gets (two-row top bar plan S3, §3): the rule, the platform, and "from the next start".
import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined) }));

import { chromeFor, platformOf, resetWindowChrome, titleBarAtStart, titleBarUnavailable, windowChrome } from "../windowChrome";
import { useSettings } from "../../store/settings";

beforeEach(() => {
  resetWindowChrome();
  useSettings.setState({ titleBar: "system", loaded: false });
});

describe("chromeFor", () => {
  it("not the desktop app, the System setting and Linux give the one-row layout; otherwise custom, or mac on macOS", () => {
    for (const platform of ["windows", "macos", "linux"] as const) {
      expect(chromeFor({ tauri: false, titleBar: "app", platform }), `browser ${platform}`).toBe("none");
      expect(chromeFor({ tauri: true, titleBar: "system", platform }), `system ${platform}`).toBe("none");
    }
    expect(chromeFor({ tauri: true, titleBar: "app", platform: "linux" })).toBe("none");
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

describe("windowChrome", () => {
  it("is the browser's one row in the tests (not the desktop app), whatever the setting", () => {
    useSettings.setState({ titleBar: "app", loaded: true });
    expect(windowChrome()).toBe("none");
  });

  it("keeps the value read once the settings loaded until the next start", () => {
    useSettings.setState({ titleBar: "system", loaded: false });
    windowChrome();
    expect(titleBarAtStart()).toBeUndefined(); // not loaded yet: nothing is kept
    useSettings.setState({ titleBar: "system", loaded: true });
    windowChrome();
    expect(titleBarAtStart()).toBe("system");
    useSettings.setState({ titleBar: "app" });
    windowChrome();
    expect(titleBarAtStart()).toBe("system");
  });
});

describe("titleBarUnavailable", () => {
  it("says why the setting changes nothing in the browser and on Linux", () => {
    expect(titleBarUnavailable(false, "windows")).toMatch(/desktop app/);
    expect(titleBarUnavailable(true, "linux")).toMatch(/Linux/);
    expect(titleBarUnavailable(true, "windows")).toBeNull();
    expect(titleBarUnavailable(true, "macos")).toBeNull();
  });
});
