// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { columnFlashRect, FLASH_MS, startColumnFlash } from "../columnFlash";

const box = { left: 0, right: 500, bottom: 400 };

describe("columnFlashRect", () => {
  it("covers the column from its header to the grid's bottom", () => {
    expect(columnFlashRect({ x: 120, y: 30, width: 90, height: 26 }, box, 44)).toEqual({ left: 120, top: 30, width: 90, height: 370, head: 26 });
  });
  it("is cut at the row numbers on the left and the grid's edge on the right", () => {
    expect(columnFlashRect({ x: 10, y: 30, width: 90, height: 26 }, box, 44)).toMatchObject({ left: 44, width: 56 });
    expect(columnFlashRect({ x: 450, y: 30, width: 120, height: 26 }, box, 44)).toMatchObject({ left: 450, width: 50 });
  });
  it("is null when the column is out of view, unknown, or below the grid", () => {
    expect(columnFlashRect({ x: -100, y: 30, width: 90, height: 26 }, box, 44)).toBeNull();
    expect(columnFlashRect({ x: 600, y: 30, width: 90, height: 26 }, box, 44)).toBeNull();
    expect(columnFlashRect(undefined, box, 44)).toBeNull();
    expect(columnFlashRect({ x: 100, y: 400, width: 90, height: 26 }, box, 44)).toBeNull();
  });
});

describe("startColumnFlash", () => {
  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = "";
  });
  const rect = { left: 10, top: 20, width: 30, height: 40, head: 24 };
  const bands = () => document.querySelectorAll("[data-q-col-flash]");

  it("is hidden until placed, then placed; hidden again when the column leaves the view", () => {
    let r: typeof rect | null = rect;
    const f = startColumnFlash(() => r, 4);
    const el = bands()[0] as HTMLElement;
    expect(el.dataset.qColFlash).toBe("4");
    expect(el.style.visibility).toBe("hidden");
    f.reposition();
    expect([el.style.left, el.style.top, el.style.width, el.style.height, el.style.visibility]).toEqual(["10px", "20px", "30px", "40px", ""]);
    expect(el.style.getPropertyValue("--q-flash-head")).toBe("24px");
    r = null;
    f.reposition();
    expect(el.style.visibility).toBe("hidden");
  });

  it("goes away at the animation's end, or by the timer when no animationend comes, and says so once", () => {
    const ended = vi.fn();
    startColumnFlash(() => rect, 0, ended);
    bands()[0].dispatchEvent(new Event("animationend"));
    expect(bands()).toHaveLength(0);
    expect(ended).toHaveBeenCalledTimes(1);
    vi.useFakeTimers();
    const byTimer = vi.fn();
    startColumnFlash(() => rect, 1, byTimer);
    vi.advanceTimersByTime(FLASH_MS);
    expect(bands()).toHaveLength(1);
    expect(byTimer).not.toHaveBeenCalled();
    vi.advanceTimersByTime(250);
    expect(bands()).toHaveLength(0);
    expect(byTimer).toHaveBeenCalledTimes(1);
  });

  it("stop removes it at once, twice is safe, and a stopped band no longer measures", () => {
    const measure = vi.fn(() => rect);
    const ended = vi.fn();
    const f = startColumnFlash(measure, 2, ended);
    f.stop();
    f.stop();
    f.reposition();
    expect(bands()).toHaveLength(0);
    expect(measure).not.toHaveBeenCalled();
    expect(ended).not.toHaveBeenCalled(); // a stop is not an end
  });
});
