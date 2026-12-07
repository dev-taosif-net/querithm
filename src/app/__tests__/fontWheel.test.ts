// docs/plans/font-picker.md §5: Ctrl+wheel over the editor or a grid steps that surface's font size, one pixel per
// notch, and is cancelled so neither the page (a browser's zoom) nor Monaco / Glide (scrolling) also reacts.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { fontWheelHandler, installFontWheel, WHEEL_GESTURE_MS, WHEEL_STEP_PX } from "../fontWheel";
import { defaultSettings, settingLimits, useSettings } from "../../store/settings";

const announce = vi.hoisted(() => vi.fn());
vi.mock("../../store/announce", () => ({ announce }));

function wheel(init: { ctrlKey?: boolean; deltaY: number; deltaMode?: number }) {
  return { ctrlKey: false, deltaMode: 0, ...init, preventDefault: vi.fn(), stopPropagation: vi.fn() } as unknown as WheelEvent & {
    preventDefault: ReturnType<typeof vi.fn>;
    stopPropagation: ReturnType<typeof vi.fn>;
  };
}

beforeEach(() => {
  useSettings.setState({ ...defaultSettings, loaded: true });
  announce.mockClear();
});
afterEach(() => vi.useRealTimers());

describe("fontWheelHandler", () => {
  it("one mouse notch is one size step: up larger, down smaller, only for its own surface", () => {
    const h = fontWheelHandler("editor", () => {});
    const size = defaultSettings.editorFontSize;
    const up = wheel({ ctrlKey: true, deltaY: -100 });
    h(up);
    expect(useSettings.getState().editorFontSize).toBe(size + 1);
    expect(up.preventDefault).toHaveBeenCalled();
    expect(up.stopPropagation).toHaveBeenCalled();
    h(wheel({ ctrlKey: true, deltaY: 100 }));
    h(wheel({ ctrlKey: true, deltaY: 120 }));
    expect(useSettings.getState().editorFontSize).toBe(size - 1);
    expect(useSettings.getState().gridFontSize).toBe(defaultSettings.gridFontSize);
  });

  it("a plain wheel (no Ctrl) is left alone: it scrolls", () => {
    const h = fontWheelHandler("grid", () => {});
    const e = wheel({ deltaY: -100 });
    h(e);
    expect(e.preventDefault).not.toHaveBeenCalled();
    expect(useSettings.getState().gridFontSize).toBe(defaultSettings.gridFontSize);
  });

  it("a touchpad pinch (small deltas) steps once per WHEEL_STEP_PX of travel; a change of direction starts again", () => {
    const h = fontWheelHandler("grid", () => {});
    const size = defaultSettings.gridFontSize;
    const small = -WHEEL_STEP_PX / 5;
    for (let i = 0; i < 4; i++) h(wheel({ ctrlKey: true, deltaY: small }));
    expect(useSettings.getState().gridFontSize).toBe(size);
    h(wheel({ ctrlKey: true, deltaY: small }));
    expect(useSettings.getState().gridFontSize).toBe(size + 1);
    // Every small event is still cancelled (the page must not zoom meanwhile).
    const e = wheel({ ctrlKey: true, deltaY: small });
    h(e);
    expect(e.preventDefault).toHaveBeenCalled();
    // Back the other way: what built up upward does not count.
    for (let i = 0; i < 4; i++) h(wheel({ ctrlKey: true, deltaY: -small }));
    expect(useSettings.getState().gridFontSize).toBe(size + 1);
    h(wheel({ ctrlKey: true, deltaY: -small }));
    expect(useSettings.getState().gridFontSize).toBe(size);
  });

  it("travel left from an earlier gesture is dropped after a pause", () => {
    let t = 0;
    const h = fontWheelHandler("grid", () => {}, () => t);
    h(wheel({ ctrlKey: true, deltaY: -40 }));
    t += WHEEL_GESTURE_MS + 1;
    h(wheel({ ctrlKey: true, deltaY: -40 }));
    expect(useSettings.getState().gridFontSize).toBe(defaultSettings.gridFontSize);
    t += 10;
    h(wheel({ ctrlKey: true, deltaY: -40 }));
    expect(useSettings.getState().gridFontSize).toBe(defaultSettings.gridFontSize + 1);
  });

  it("line and page wheel units count as their pixel distance", () => {
    const h = fontWheelHandler("editor", () => {});
    h(wheel({ ctrlKey: true, deltaY: -3, deltaMode: 1 })); // 3 lines
    expect(useSettings.getState().editorFontSize).toBe(defaultSettings.editorFontSize + 1);
    h(wheel({ ctrlKey: true, deltaY: 1, deltaMode: 2 })); // a page
    expect(useSettings.getState().editorFontSize).toBe(defaultSettings.editorFontSize);
  });

  it("before the settings load it cancels the wheel but changes nothing (the start cache's size is on screen)", () => {
    useSettings.setState({ loaded: false });
    const h = fontWheelHandler("editor", () => {});
    const e = wheel({ ctrlKey: true, deltaY: -100 });
    h(e);
    expect(e.preventDefault).toHaveBeenCalled();
    expect(useSettings.getState().editorFontSize).toBe(defaultSettings.editorFontSize);
  });

  it("stops at the setting's limits", () => {
    const h = fontWheelHandler("grid", () => {});
    useSettings.setState({ gridFontSize: settingLimits.gridFontSize.max });
    h(wheel({ ctrlKey: true, deltaY: -100 }));
    expect(useSettings.getState().gridFontSize).toBe(settingLimits.gridFontSize.max);
  });

  it("says the size once the wheel is still, not once per notch", () => {
    vi.useFakeTimers();
    const h = fontWheelHandler("editor");
    for (let i = 0; i < 3; i++) h(wheel({ ctrlKey: true, deltaY: -100 }));
    expect(announce).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1000);
    expect(announce).toHaveBeenCalledTimes(1);
    expect(announce).toHaveBeenCalledWith(`Editor font ${defaultSettings.editorFontSize + 3} px.`);
  });
});

describe("installFontWheel", () => {
  /** A stand-in for window and an element: records the listeners added and removed. */
  function fakeTarget() {
    const on = new Map<string, Set<EventListener>>();
    return {
      on,
      addEventListener: vi.fn((t: string, l: EventListener) => void (on.get(t) ?? on.set(t, new Set()).get(t)!).add(l)),
      removeEventListener: vi.fn((t: string, l: EventListener) => void on.get(t)?.delete(l)),
      fire(t: string, e: object) {
        for (const l of [...(on.get(t) ?? [])]) l(e as Event);
      },
    };
  }

  it("listens to the wheel only while Ctrl is held (a non-passive listener would make every scroll wait), and forgets a removed surface", () => {
    const win = fakeTarget();
    vi.stubGlobal("window", win);
    try {
      const el = fakeTarget();
      const remove = installFontWheel(el as unknown as HTMLElement, "grid");
      expect(el.on.get("wheel")?.size ?? 0).toBe(0);
      win.fire("keydown", { key: "Control", ctrlKey: true, type: "keydown" });
      expect(el.addEventListener).toHaveBeenCalledWith("wheel", expect.any(Function), { capture: true, passive: false });
      expect(el.on.get("wheel")?.size).toBe(1);
      // Another key with Ctrl still down keeps it; Ctrl's own keyup removes it.
      win.fire("keyup", { key: "s", ctrlKey: true, type: "keyup" });
      expect(el.on.get("wheel")?.size).toBe(1);
      win.fire("keyup", { key: "Control", ctrlKey: false, type: "keyup" });
      expect(el.on.get("wheel")?.size).toBe(0);
      // Leaving the window with Ctrl down (Alt+Tab) never leaves it on.
      win.fire("keydown", { key: "Control", ctrlKey: true, type: "keydown" });
      win.fire("blur", {});
      expect(el.on.get("wheel")?.size).toBe(0);
      remove();
      win.fire("keydown", { key: "Control", ctrlKey: true, type: "keydown" });
      expect(el.on.get("wheel")?.size ?? 0).toBe(0);
      win.fire("keyup", { key: "Control", ctrlKey: false, type: "keyup" });
    } finally {
      vi.unstubAllGlobals();
    }
  });
});
