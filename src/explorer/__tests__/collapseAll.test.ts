import { beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("../../ipc/client", () => ({ rpc: vi.fn(async () => undefined), onNotify: () => () => {}, shell: {}, RpcError: class extends Error {} }));

import { EnvironmentKindValues } from "../../ipc/contract";
import { useProfiles } from "../../store/profiles";
import { collapseAll } from "../collapseAll";
import { useExplorer } from "../explorerState";

const profile = (id: string, environment: string, groupName: string | null) => ({ id, name: id, engine: "pg", environment, groupName }) as never;

beforeEach(() => {
  useProfiles.setState({ profiles: [profile("a", "prod", "Payments"), profile("b", "dev", null), profile("c", "dev", "Payments")], groups: [] });
  useExplorer.setState({
    expanded: new Set(["s:a", "db:a:AppDb", "c:a:AppDb:tables", "o:a:AppDb:table:public.orders"]),
    collapsedEnvs: new Set(), collapsedGroups: new Set(),
    details: { "o:a:AppDb:table:public.orders": { d: "loading" } as never },
    kind: "tables", folderFilters: { "c:a:AppDb:tables": "ord" }, query: "", selected: "o:a:AppDb:table:public.orders",
  });
});

describe("collapseAll", () => {
  it("closes every expanded row and every group, group-environment and environment row", () => {
    collapseAll();
    const st = useExplorer.getState();
    expect(st.expanded.size).toBe(0);
    expect([...st.collapsedGroups].sort()).toEqual(["g:Payments", "ge:dev:Payments", "ge:prod:Payments"]);
    expect([...st.collapsedEnvs].sort()).toEqual([...EnvironmentKindValues].sort());
  });

  it("keeps the kind filter, folder filters, loaded details, search text and selection (the tree moves the selection)", () => {
    useExplorer.setState({ query: "x" });
    collapseAll();
    const st = useExplorer.getState();
    expect(st.kind).toBe("tables");
    expect(st.folderFilters).toEqual({ "c:a:AppDb:tables": "ord" });
    expect(Object.keys(st.details)).toEqual(["o:a:AppDb:table:public.orders"]);
    expect(st.query).toBe("x");
    expect(st.selected).toBe("o:a:AppDb:table:public.orders");
  });

  it("keeps heads the user already closed, including ones of profiles since deleted", () => {
    useExplorer.setState({ collapsedGroups: new Set(["g:Old"]) });
    collapseAll();
    expect(useExplorer.getState().collapsedGroups.has("g:Old")).toBe(true);
  });

  it("writes nothing the second time: no tree rebuild, no workspace autosave", () => {
    collapseAll();
    const writes = vi.fn();
    const off = useExplorer.subscribe(writes);
    collapseAll();
    off();
    expect(writes).not.toHaveBeenCalled();
  });

  it("with no profiles it still closes the expanded rows and the environment rows", () => {
    useProfiles.setState({ profiles: [] });
    collapseAll();
    expect(useExplorer.getState().expanded.size).toBe(0);
    expect(useExplorer.getState().collapsedGroups.size).toBe(0);
    expect(useExplorer.getState().collapsedEnvs.size).toBe(EnvironmentKindValues.length);
  });
});
