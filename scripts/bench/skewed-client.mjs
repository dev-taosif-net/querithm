// Runs the activity monitor's SQL Server clock test (S11, MonitorExtraTests) with the client on a clock of its own: the
// test process runs in a .NET SDK container that reads a wall clock 3 h 25 min ahead, in another time zone, while SQL Server
// keeps the real time. (SQL Server itself ignores a shifted clock, so the client is the side that moves.) Not with
// libfaketime as for PostgreSQL: it also shifts the runtime's timed waits, which then end at once. The shim below shifts
// only what the process reads as the time of day.
//   node scripts/bench/skewed-client.mjs            the SQL Server fixture on its published port (QUERITHM_IT_MSSQL_PORT)
// Reaching that port from the container: Docker Desktop (Windows, macOS) routes host.docker.internal to the host's
// loopback, where the fixture publishes its ports (127.0.0.1:…). On Linux host.docker.internal is the bridge's gateway,
// which a port bound to 127.0.0.1 does not listen on, so there the container shares the host's network and dials
// 127.0.0.1 (the CI monitor-extra job). QUERITHM_SKEWED_NETWORK=host|bridge overrides the choice.
// Development fixture only. The sources are copied into the container: nothing is written into the working tree.
import { spawnSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
const port = Number(process.env.QUERITHM_IT_MSSQL_PORT || 14333);
const hostNetwork = (process.env.QUERITHM_SKEWED_NETWORK || (process.platform === "linux" ? "host" : "bridge")) === "host";
const network = hostNetwork
  ? ["--network", "host", "-e", "QUERITHM_IT_MSSQL_HOST=127.0.0.1"]
  : ["--add-host", "host.docker.internal:host-gateway", "-e", "QUERITHM_IT_MSSQL_HOST=host.docker.internal"];
const shim = `#define _GNU_SOURCE
#include <time.h>
#include <sys/time.h>
#include <sys/syscall.h>
#include <unistd.h>
#define SHIFT 12300
int clock_gettime(clockid_t c, struct timespec *t) {
  int r = (int)syscall(SYS_clock_gettime, c, t);
  if (r == 0 && (c == CLOCK_REALTIME || c == CLOCK_REALTIME_COARSE)) t->tv_sec += SHIFT;
  return r;
}
int gettimeofday(struct timeval *restrict t, void *restrict z) {
  struct timespec s; (void)z; clock_gettime(CLOCK_REALTIME, &s);
  t->tv_sec = s.tv_sec; t->tv_usec = s.tv_nsec / 1000; return 0;
}
time_t time(time_t *t) { struct timespec s; clock_gettime(CLOCK_REALTIME, &s); if (t) *t = s.tv_sec; return s.tv_sec; }
`;
const script = [
  "set -e",
  "mkdir -p /work && tar -x -C /work -f -",
  "apt-get update -qq && apt-get install -y -qq --no-install-recommends gcc libc6-dev > /dev/null",
  `cat > /tmp/shift.c <<'C'\n${shim}C`,
  "gcc -shared -fPIC -O2 -o /tmp/shift.so /tmp/shift.c",
  "cd /work",
  // Built on the real clock; only the test run is shifted.
  "dotnet build sidecar/Querithm.Tests -c Release -v q -clp:ErrorsOnly",
  "export LD_PRELOAD=/tmp/shift.so TZ=Asia/Kathmandu",
  "date",
  'dotnet test sidecar/Querithm.Tests -c Release --no-build --filter "FullyQualifiedName~MonitorExtraTests+SqlServer.S11" --logger "console;verbosity=normal"',
].join("\n");

const run = (cmd, args, opts) => spawnSync(cmd, args, { cwd: root, maxBuffer: 1024 ** 3, ...opts });
// Tracked and new files as they are now, without build output.
const files = run("git", ["ls-files", "-co", "--exclude-standard", "-z", "sidecar", "scripts", "src-tauri/tauri.conf.json"]);
if (files.status !== 0) throw new Error(`git ls-files failed: ${files.stderr}`);
const tar = run("tar", ["--null", "-T", "-", "-c", "-f", "-"], { input: files.stdout });
if (tar.status !== 0) throw new Error(`tar failed: ${tar.stderr}`);
const test = run("docker", ["run", "--rm", "-i", ...network,
  "-e", "QUERITHM_IT=1", "-e", "QUERITHM_IT_MONITOR_EXTRA=1", "-e", "QUERITHM_IT_CLIENT_SKEWED=1",
  "-e", `QUERITHM_IT_MSSQL_PORT=${port}`,
  "mcr.microsoft.com/dotnet/sdk:10.0", "bash", "-c", script], { input: tar.stdout, stdio: ["pipe", "inherit", "inherit"] });
process.exit(test.status ?? 1);
