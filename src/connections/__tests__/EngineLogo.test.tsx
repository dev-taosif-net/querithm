// @vitest-environment jsdom
import { afterEach, describe, expect, it } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { ENGINE_MARK_COLORS, EngineLogo, UNKNOWN_ENGINE_NAME } from "../EngineLogo";
import { ENGINE_LIST, ENGINES } from "../../engines";
import type { Engine } from "../../ipc/contract";

afterEach(cleanup);

describe("EngineLogo", () => {
  it("draws the PostgreSQL mark for pg at the requested size", () => {
    render(<EngineLogo engine="pg" size={20} />);
    const svg = screen.getByLabelText("PostgreSQL");
    expect(svg.getAttribute("width")).toBe("20");
  });
  it("draws the SQL Server mark for mssql", () => {
    render(<EngineLogo engine="mssql" />);
    expect(screen.getByLabelText("Microsoft SQL Server").getAttribute("width")).toBe("14");
  });
  it.each(ENGINE_LIST)("draws Querithm's own inline mark for %s, named for screen readers once, never a bundled vendor logo", (engine) => {
    const name = ENGINES[engine].label;
    const { container } = render(<EngineLogo engine={engine} size={16} />);
    expect(screen.getByRole("img", { name }).getAttribute("width")).toBe("16");
    // The name is the aria-label alone: a <title> as well is read twice by some screen readers.
    expect(container.querySelector("title")).toBeNull();
    expect(container.querySelector("img, image, use")).toBeNull();
  });
  it("gives every engine a different drawing, in colour and in mono", () => {
    for (const mono of [false, true]) {
      const drawings = [...ENGINE_LIST, "someFutureEngine"].map((engine) => {
        const { container, unmount } = render(<EngineLogo engine={engine as Engine} mono={mono} decorative />);
        const html = container.innerHTML;
        unmount();
        return html;
      });
      expect(new Set(drawings).size).toBe(ENGINE_LIST.length + 1);
    }
  });
  it("with no engine (no connection) draws the default engine's mark, SQL Server's", () => {
    render(<EngineLogo engine={undefined} />);
    expect(screen.getByLabelText("Microsoft SQL Server")).toBeTruthy();
    expect(screen.queryByLabelText("PostgreSQL")).toBeNull();
  });
  it("draws a neutral mark named \"Unknown engine\" for an engine this build does not know, never SQL Server's", () => {
    const { container } = render(<EngineLogo engine={"someFutureEngine" as Engine} size={14} />);
    expect(screen.getByRole("img", { name: UNKNOWN_ENGINE_NAME })).toBeTruthy();
    expect(screen.queryByLabelText("Microsoft SQL Server")).toBeNull();
    const fills = [...container.querySelectorAll("[fill]")].map((e) => e.getAttribute("fill"));
    expect(fills).toContain(ENGINE_MARK_COLORS.unknown[0]);
    for (const c of ENGINE_MARK_COLORS.mssql) expect(fills).not.toContain(c);
  });
});

describe("EngineLogo decorative (tab strip)", () => {
  it("is hidden from assistive technology and has no title, for both engines", () => {
    for (const engine of ["mssql", "pg"] as const) {
      const { container, unmount } = render(<EngineLogo engine={engine} mono decorative size={10} />);
      const svg = container.querySelector("svg")!;
      expect(svg.getAttribute("aria-hidden")).toBe("true");
      expect(svg.getAttribute("role")).toBeNull();
      expect(svg.querySelector("title")).toBeNull();
      unmount();
    }
  });
});
