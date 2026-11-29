// @vitest-environment jsdom
import { describe, expect, it, vi } from "vitest";
import type { ChartTheme } from "../theme";

const destroy = vi.hoisted(() => vi.fn());
vi.mock("../uplotAdapter", () => ({
  createXYChart: () => {
    const c = document.createElement("canvas");
    c.width = 400;
    c.height = 200;
    return { canvas: () => c, destroy };
  },
}));

const { renderChartImage } = await import("../render");

const theme: ChartTheme = {
  dark: true, surface: "#000", text: "#fff", muted: "#999", grid: "#333", axis: "#666", other: "#888", font: "11px sans", mono: "11px mono",
  series: ["#1", "#2", "#3", "#4", "#5", "#6", "#7", "#8"],
};

describe("renderChartImage", () => {
  it("L3: destroys the off-screen plot and removes its host even when the image cannot be drawn (no 2D context)", () => {
    const getContext = vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(null);
    const data = { shape: "xy", kind: "line", series: [{ name: "a" }, { name: "b" }] } as never;
    expect(renderChartImage(data, "t", 400, 200, theme)).toBeNull();
    expect(destroy).toHaveBeenCalledTimes(1);
    expect(document.body.children).toHaveLength(0);
    getContext.mockRestore();
  });
});
