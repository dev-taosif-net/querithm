#!/usr/bin/env node
// Phase D6: the ephemeral three-node CockroachDB cluster (compose profile `cockroach-multi`, nodes crdb-n1..n3 on
// 127.0.0.1:26259-26261) for serialization conflicts, ambiguous outcomes and node loss. Without a license key a multi-node
// cluster is throttled to 5 open transactions 7 days after it is initialized (CockroachDB licensing FAQ, v26.2), and the
// owner decided on no license or telemetry key (2026-10-31): so the cluster is never kept. `up` removes any earlier nodes
// with their volumes and creates a new cluster; `down` removes it; `age` fails when the running cluster is 6 days old or
// more. Touches only its own three services (never `compose down`, never other containers).
//
//   node scripts/bench/docker/cockroach-multi.mjs up     # then: QUERITHM_IT=1 QUERITHM_IT_CRDB_MULTI=1 dotnet test sidecar --filter CockroachDbMultiNode
//   node scripts/bench/docker/cockroach-multi.mjs down
import { execFileSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const compose = ["compose", "-p", "querithm-fixture", "-f", path.join(here, "compose.yml"), "--profile", "cockroach-multi"];
const nodes = ["crdb-n1", "crdb-n2", "crdb-n3"];
const MAX_AGE_DAYS = 6;

const docker = (args, opts = {}) => execFileSync("docker", args, { encoding: "utf8", stdio: ["ignore", "pipe", "inherit"], ...opts });
const container = (node) => `querithm-fixture-${node}-1`;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** While a node starts, its refusals are expected: the last one is thrown after the retries. */
const quiet = { stdio: ["ignore", "pipe", "pipe"] };

function down() {
  docker([...compose, "rm", "--stop", "--force", "-v", ...nodes]);
}

async function up() {
  down();
  docker([...compose, "up", "-d", ...nodes]);
  // `cockroach init` once every node listens; retried while they start.
  for (let i = 0; ; i++) {
    try {
      docker(["exec", container("crdb-n1"), "/cockroach/cockroach", "init", "--insecure", "--host=crdb-n1:26257"], quiet);
      break;
    } catch (e) {
      if (i >= 60) throw e;
      await sleep(1000);
    }
  }
  for (const node of nodes) {
    for (let i = 0; ; i++) {
      try {
        docker(["exec", container(node), "/cockroach/cockroach", "sql", "--insecure", `--host=${node}:26257`, "-e", "SELECT 1"], quiet);
        break;
      } catch (e) {
        if (i >= 60) throw e;
        await sleep(1000);
      }
    }
  }
  docker(["exec", container("crdb-n1"), "/cockroach/cockroach", "sql", "--insecure", "--host=crdb-n1:26257",
    "-e", "SET CLUSTER SETTING diagnostics.reporting.enabled = false"]);
  console.log("cockroach-multi: three nodes up on 127.0.0.1:26259-26261 (fresh cluster)");
}

function age() {
  const created = new Date(docker(["inspect", "-f", "{{.Created}}", container("crdb-n1")]).trim());
  const days = (Date.now() - created.getTime()) / 86_400_000;
  if (days >= MAX_AGE_DAYS) {
    console.error(`cockroach-multi: the cluster is ${days.toFixed(1)} days old; recreate it (up) before the 7-day license grace ends`);
    process.exit(1);
  }
  console.log(`cockroach-multi: ${days.toFixed(2)} days old`);
}

const cmd = process.argv[2];
if (cmd === "up") await up();
else if (cmd === "down") down();
else if (cmd === "age") age();
else {
  console.error("usage: cockroach-multi.mjs up | down | age");
  process.exit(2);
}
