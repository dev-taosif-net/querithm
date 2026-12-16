// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { UserJoin } from "../../ipc/contract";

const { rpc } = vi.hoisted(() => ({ rpc: vi.fn() }));
vi.mock("../../ipc/client", () => ({ rpc, onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));
import { useUi } from "../../store/ui";
import { useUserJoins } from "../../store/userJoins";
import { JoinsDialog } from "../JoinsDialog";

const join = (id: string, table: string): UserJoin => ({ id, profileId: "p", database: "db", schema: "dbo", table, columns: ["by"], refSchema: "dbo", refTable: "people", refColumns: ["id"] });
beforeEach(() => { rpc.mockReset(); useUserJoins.setState({ entries: {} }); useUi.setState({ toasts: [] }); });
afterEach(cleanup);

it("lists the table's joins first and removes one", async () => {
  rpc.mockResolvedValue([join("1", "orders"), join("2", "tickets")]);
  render(<JoinsDialog profileId="p" database="db" table={{ schema: "dbo", name: "tickets" }} onClose={() => {}} />);
  await waitFor(() => expect(screen.getAllByRole("listitem").map((li) => li.textContent)).toEqual(["tickets.by → people.idRemove", "orders.by → people.idRemove"]));
  rpc.mockResolvedValue(undefined);
  fireEvent.click(screen.getByRole("button", { name: "Remove tickets.by → people.id" }));
  await waitFor(() => expect(screen.getAllByRole("listitem")).toHaveLength(1));
  expect(rpc).toHaveBeenLastCalledWith("join.delete", { id: "2" });
});

it("says how to make one when there is none, why it could not be read, and what a refused removal said", async () => {
  rpc.mockResolvedValue([]);
  const { unmount } = render(<JoinsDialog profileId="p" database="db" onClose={() => {}} />);
  expect(await screen.findByText(/Remember this join/)).toBeTruthy();
  unmount();
  useUserJoins.setState({ entries: {} });
  rpc.mockRejectedValue(new Error("sidecar down"));
  render(<JoinsDialog profileId="p" database="db" onClose={() => {}} />);
  expect((await screen.findByRole("alert")).textContent).toContain("sidecar down");
  cleanup();
  useUserJoins.setState({ entries: { "p|db": { joins: [join("1", "orders")], loaded: true } } });
  render(<JoinsDialog profileId="p" database="db" onClose={() => {}} />);
  fireEvent.click(screen.getByRole("button", { name: /^Remove/ }));
  await waitFor(() => expect(useUi.getState().toasts.at(-1)?.text).toContain("could not be removed: sidecar down"));
  expect(screen.getAllByRole("listitem")).toHaveLength(1);
});
