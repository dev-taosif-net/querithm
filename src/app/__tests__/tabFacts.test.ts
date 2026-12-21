import { describe, expect, it } from "vitest";
import type { Profile } from "../../ipc/contract";
import type { ToolTab } from "../../store/toolTabs";
import { toolFacts } from "../tabFacts";
import { spokenName, tooltipText } from "../TabIdentity";

const profiles: Record<string, Profile> = {
  a: { id: "a", name: "Source", engine: "mssql", environment: "dev" } as Profile,
  b: { id: "b", name: "Target", engine: "pg", environment: "prod" } as Profile,
};
const byId = (id: string | undefined) => (id ? profiles[id] : undefined);
const compare = (kind: "schemaCompare" | "dataCompare"): ToolTab => ({
  id: "t", kind, title: "Compare", profileId: "a", database: "s",
  params: { source: { kind: "live", profileId: "a", database: "s" }, target: { kind: "live", profileId: "b", database: "t" } },
});

describe("toolFacts: disconnected", () => {
  it.each(["schemaCompare", "dataCompare"] as const)("%s: a disconnected target is said, without marking the source (owner report 2026-12-21)", (kind) => {
    const none = toolFacts(compare(kind), byId, () => false);
    expect(none.disconnected).toBe(false);
    expect(none.target?.disconnected).toBeUndefined();
    // Only the target: the tab's own mark (plug, hidden Production chip) stays off; its words name the target.
    const target = toolFacts(compare(kind), byId, (id) => id === "b");
    expect(target.disconnected).toBe(false);
    expect(target.target?.disconnected).toBe(true);
    expect(spokenName(target)).toContain("to database t, target server disconnected");
    expect(spokenName(target)).not.toContain("Source, server disconnected");
    expect(tooltipText(target)).toContain("DEV Source › s → PROD Target › t (disconnected)");
    const source = toolFacts(compare(kind), byId, (id) => id === "a");
    expect(source.disconnected).toBe(true);
    expect(source.target?.disconnected).toBeUndefined();
    expect(tooltipText(source)).toContain("DEV Source › s (disconnected) → PROD Target › t");
  });

  it("a schema compare from a saved file still says its target's server is disconnected", () => {
    const tool = compare("schemaCompare");
    tool.params = { source: { kind: "file", name: "model.qschema.json" }, target: { kind: "live", profileId: "b", database: "t" } };
    const f = toolFacts(tool, byId, (id) => id === "b");
    expect(f.disconnected).toBe(false);
    expect(spokenName(f)).toContain("target server disconnected");
    expect(tooltipText(f)).toContain("→ PROD Target › t (disconnected)");
    expect(tooltipText(toolFacts(tool, byId, () => false))).not.toContain("disconnected");
  });

  it("another tool tab follows its own server only", () => {
    const erd: ToolTab = { id: "e", kind: "erd", title: "ERD", profileId: "a", database: "s", params: {} };
    expect(toolFacts(erd, byId, (id) => id === "b").disconnected).toBe(false);
    expect(toolFacts(erd, byId, (id) => id === "a").disconnected).toBe(true);
    expect(toolFacts({ ...erd, profileId: undefined }, byId, () => true).disconnected).toBe(false);
  });
});
