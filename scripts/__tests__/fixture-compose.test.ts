import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

// The Docker fixture's credentials are committed on purpose (CLAUDE.md §3), so they must never work outside this
// machine: every published port binds to loopback.
const compose = readFileSync(new URL("../bench/docker/compose.yml", import.meta.url), "utf8").split("\n");

function publishedPorts(): string[] {
  const out: string[] = [];
  compose.forEach((line, i) => {
    const m = /^(\s*)ports:\s*(.*)$/.exec(line);
    if (!m) return;
    if (m[2].trim()) {
      out.push(...(JSON.parse(m[2]) as string[]));
      return;
    }
    for (let j = i + 1; j < compose.length; j++) {
      const item = /^\s*-\s*["']?([^"'\s]+)["']?\s*$/.exec(compose[j]);
      if (!item) break;
      out.push(item[1]);
    }
  });
  return out;
}

/** The lines of one service's block. */
function service(name: string): string[] {
  const start = compose.indexOf(`  ${name}:`);
  expect(start, name).toBeGreaterThan(0);
  const end = compose.findIndex((l, i) => i > start && /^ {0,2}\S/.test(l));
  return compose.slice(start + 1, end).map((l) => l.trim());
}

describe("Docker fixture compose file", () => {
  it("publishes every port on 127.0.0.1 only", () => {
    const ports = publishedPorts();
    expect(ports.length).toBeGreaterThanOrEqual(9);
    for (const p of ports) expect(p.startsWith("127.0.0.1:"), p).toBe(true);
  });

  // Phase D8. Tags are rebuilt, so both images are pinned; a node takes its memory at start (docs/plans/cassandra.md §14).
  it("runs Cassandra 5.0 and 4.1 only when asked for, pinned by digest, on their ports, with at most 2 GB each", () => {
    for (const [name, image, port] of [["cassandra50", "cassandra:5.0.", 19042], ["cassandra41", "cassandra:4.1.", 19043]] as const) {
      const lines = service(name);
      expect(lines.find((l) => l.startsWith("image:")), name).toMatch(new RegExp(`^image: ${image.replaceAll(".", "\\.")}\\d+@sha256:[0-9a-f]{64}$`));
      expect(lines, name).toContain('profiles: ["cassandra"]');
      expect(lines, name).toContain(`ports: ["127.0.0.1:${port}:9042"]`);
      expect(lines, name).toContain("mem_limit: 2g");
    }
  });

  // The cluster needs up to 4.5 GB, so it has a profile of its own: `--profile cassandra` must never start it. It keeps no data:
  // a named volume would outlive it.
  it("runs the three-node Cassandra cluster only when asked for by its own name, with small nodes and nothing kept", () => {
    const value = (name: string, key: string) => service(name).find((l) => l.startsWith(`${key}:`));
    for (const [name, port] of [["cassandra-n1", 19044], ["cassandra-n2", 19045], ["cassandra-n3", 19046]] as const) {
      const lines = service(name);
      expect(value(name, "image"), name).toBe(value("cassandra50", "image"));
      expect(lines, name).toContain('profiles: ["cassandra-cluster"]');
      expect(lines, name).toContain(`ports: ["127.0.0.1:${port}:9042"]`);
      expect(lines, name).toContain('CASSANDRA_SEEDS: "cassandra-n1"');
      expect(lines, name).toContain("mem_limit: 1536m");
      expect(lines, name).toContain("networks: [cassandra-cluster]");
      expect(lines, name).toContain('volumes: ["./cassandra:/opt/querithm:ro"]');
      // The tests read the password of the single nodes for all of them.
      for (const key of ["CASSANDRA_PASSWORD", "QUERITHM_RO_PASSWORD"]) expect(value(name, key), name).toBe(value("cassandra50", key));
    }
    expect(["cassandra-n1", "cassandra-n2", "cassandra-n3"].map((n) => value(n, "QUERITHM_CLUSTER"))).toEqual(['QUERITHM_CLUSTER: "first"', 'QUERITHM_CLUSTER: "next"', 'QUERITHM_CLUSTER: "next"']);
  });
});
