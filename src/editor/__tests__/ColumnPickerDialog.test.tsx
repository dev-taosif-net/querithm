// @vitest-environment jsdom
// Completion audit Phase 1 item 8: the column picker dialog — columns with types per table, a filter, All / None per
// table, Insert in the order the columns were ticked, Cancel and Escape giving nothing.
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import "../../app/__tests__/domPolyfills";
import { ColumnPickerDialog } from "../ColumnPickerDialog";
import type { PickerChoices } from "../columnPicker";

const choices: PickerChoices = {
  title: "Columns of 2 tables",
  groups: [
    { label: "o → dbo.Orders", columns: [
      { name: "OrderId", insert: "o.OrderId", type: "bigint", nullable: false, pk: true },
      { name: "Status", insert: "o.Status", type: "nvarchar(20)", nullable: true, pk: false },
    ] },
    { label: "c → dbo.Customers", columns: [
      { name: "CustomerId", insert: "c.CustomerId", type: "int", nullable: false, pk: true },
      { name: "Email", insert: "c.Email", type: "nvarchar(320)", nullable: true, pk: false },
    ] },
  ],
};

afterEach(cleanup);

describe("ColumnPickerDialog", () => {
  it("inserts the ticked columns in the order they were ticked", async () => {
    const resolve = vi.fn();
    render(<ColumnPickerDialog choices={choices} resolve={resolve} />);
    expect(screen.getByText("Columns of 2 tables")).toBeTruthy();
    expect(screen.getByText("nvarchar(320)")).toBeTruthy();
    const insert = screen.getByRole("button", { name: "Insert" }) as HTMLButtonElement;
    expect(insert.disabled).toBe(true);
    await userEvent.click(screen.getByRole("checkbox", { name: /Email/ }));
    await userEvent.click(screen.getByRole("checkbox", { name: /OrderId/ }));
    expect(screen.getByText("2 columns picked")).toBeTruthy();
    await userEvent.click(insert);
    expect(resolve).toHaveBeenCalledWith(["c.Email", "o.OrderId"]);
  });

  it("ticks or clears a whole table, and filters by name or type", async () => {
    const resolve = vi.fn();
    render(<ColumnPickerDialog choices={choices} resolve={resolve} />);
    const [allOrders] = screen.getAllByRole("button", { name: "All" });
    await userEvent.click(allOrders);
    expect(screen.getByText("2 columns picked")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "None" }));
    expect(screen.getByText("No column picked")).toBeTruthy();
    await userEvent.type(screen.getByRole("textbox", { name: "Filter columns" }), "nvarchar");
    expect(screen.queryByRole("checkbox", { name: /OrderId/ })).toBeNull();
    expect(screen.getByRole("checkbox", { name: /Status/ })).toBeTruthy();
    expect(screen.getByRole("checkbox", { name: /Email/ })).toBeTruthy();
    await userEvent.clear(screen.getByRole("textbox", { name: "Filter columns" }));
    await userEvent.type(screen.getByRole("textbox", { name: "Filter columns" }), "zzz");
    expect(screen.getByText(/No column matches/)).toBeTruthy();
  });

  it("gives nothing on Cancel", async () => {
    const resolve = vi.fn();
    render(<ColumnPickerDialog choices={choices} resolve={resolve} />);
    await userEvent.click(screen.getByRole("checkbox", { name: /Status/ }));
    await userEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(resolve).toHaveBeenCalledWith(null);
  });
});
