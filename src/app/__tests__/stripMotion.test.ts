import { describe, expect, it } from "vitest";
import { translateXOf } from "../stripMotion";

describe("translateXOf", () => {
  it("reads the sideways move of a computed transform", () => {
    expect(translateXOf("matrix(1, 0, 0, 1, 134.5, 0)")).toBe(134.5);
    expect(translateXOf("matrix(1, 0, 0, 1, -12, -4)")).toBe(-12);
    expect(translateXOf("matrix3d(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 60, 2, 0, 1)")).toBe(60);
  });
  it("no transform is no move", () => {
    expect(translateXOf("none")).toBe(0);
    expect(translateXOf("")).toBe(0);
  });
});
