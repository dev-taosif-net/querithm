// Memory scenarios (memory audit 2026-11-27 §6.1, §14 metric "2mem"): the built webview in headless Chrome (Chromium, as
// WebView2) through the dev bridge and the Release sidecar, across idle, 30 tabs of editor work, closing them, big
// results, a chart and closing everything. At each step, after two collections in the page and a 2.5 s pause: private
// bytes of the Chrome renderer + GPU process and of the sidecar (Windows: Win32_Process.PrivatePageCount; Linux: PSS from
// /proc/<pid>/smaps_rollup), the JS heap and the ArrayBuffers the page holds.
//
//   node scripts/bench/memory-scenarios.mjs [--root <worktree>] [--label <name>]
//
// Needs the SQL Server fixture (QUERITHM_IT_MSSQL_HOST / QUERITHM_IT_MSSQL_PORT as the integration suite) with SalesDB,
// `dist/` built for the bridge port (VITE_BRIDGE_URL=ws://127.0.0.1:<QUERITHM_BRIDGE_PORT>) and the sidecar built in
// Release, both in --root (default: this repo). --root lets an older build (a git worktree of a release tag) run the very
// same steps. Only hooks that 0.1.7 already had are used, so builds compare step by step. Writes
// bench/results/<time>-memory-<label>.json; exits 1 when a gate below fails.
import { spawn, execFileSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { fixturePassword } from "../fixture/fixture-secrets.mjs";

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
const arg = (name, dflt) => {
  const i = process.argv.indexOf(name);
  return i >= 0 && i + 1 < process.argv.length ? process.argv[i + 1] : dflt;
};
const root = path.resolve(arg("--root", repo));
const label = String(arg("--label", path.basename(root))).replace(/[^\w.-]/g, "_") || "run";
const UI = Number(process.env.QUERITHM_UI_PORT ?? 1540);
const BRIDGE = Number(process.env.QUERITHM_BRIDGE_PORT ?? 1541);
const MSSQL = { host: process.env.QUERITHM_IT_MSSQL_HOST || "127.0.0.1", port: Number(process.env.QUERITHM_IT_MSSQL_PORT || 14333), user: "sa", password: fixturePassword("mssql"), db: "SalesDB" };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const MB = (b) => Math.round((Number(b) / 1048576) * 10) / 10;

/** Gates (§14 "2mem"), measured 2026-12-07 on Windows: see the §14 row for the numbers they came from. */
const GATES = [
  ["S6 renderer ArrayBuffers after every tab closed", (r) => r.S6.arrayBuffersMB, 16],
  ["S6 renderer private bytes ÷ idle (S1)", (r) => r.S6.rendererMB / r.S1.rendererMB, 1.6],
  ["S3b+15s sidecar after closing 29 editor tabs", (r) => r["S3b+15s"].sidecarMB, 60],
  ["S6 sidecar after every result closed", (r) => r.S6.sidecarMB, 80],
];

const chrome = ["C:/Program Files/Google/Chrome/Application/chrome.exe", "/usr/bin/google-chrome", "/usr/bin/chromium", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"].find(existsSync);
if (!chrome) throw new Error("no Chrome found");
const sidecar = path.join(root, "sidecar", "Querithm.Host", "bin", "Release", "net10.0", process.platform === "win32" ? "querithm-sidecar.exe" : "querithm-sidecar");
if (!existsSync(sidecar)) throw new Error(`no Release sidecar at ${sidecar}: dotnet build sidecar/Querithm.Host -c Release`);
if (!existsSync(path.join(root, "dist", "index.html"))) throw new Error(`no dist/ in ${root}: build the web with VITE_BRIDGE_URL=ws://127.0.0.1:${BRIDGE}`);

/** [{pid, ppid, cmd, privBytes}] for every process (private bytes on Windows, PSS on Linux; null where unreadable). */
function processes() {
  if (process.platform === "win32") {
    const out = execFileSync("powershell", ["-NoProfile", "-Command",
      "Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,PrivatePageCount,CommandLine | ConvertTo-Json -Compress"], { maxBuffer: 64 << 20 }).toString();
    return JSON.parse(out).map((p) => ({ pid: p.ProcessId, ppid: p.ParentProcessId, cmd: p.CommandLine ?? "", privBytes: Number(p.PrivatePageCount ?? 0) }));
  }
  const out = execFileSync("ps", ["-eo", "pid=,ppid=,args="]).toString();
  return out.trim().split("\n").map((l) => {
    const [, pid, ppid, cmd] = l.trim().match(/^(\d+)\s+(\d+)\s+(.*)$/) ?? [];
    let pss = null;
    try { pss = Number(readFileSync(`/proc/${pid}/smaps_rollup`, "utf8").match(/^Pss:\s+(\d+) kB/m)[1]) * 1024; } catch { /* gone or not ours */ }
    return { pid: Number(pid), ppid: Number(ppid), cmd: cmd ?? "", privBytes: pss };
  });
}
function descendants(all, rootPid) {
  const res = [];
  const seen = new Set([rootPid]);
  const walk = (pid) => {
    for (const c of all) {
      if (c.ppid !== pid || seen.has(c.pid)) continue;
      seen.add(c.pid);
      res.push(c);
      walk(c.pid);
    }
  };
  walk(rootPid);
  return res;
}

const { default: puppeteer } = await import("puppeteer-core");
let dataDir = null;
let bridge = null;
let preview = null;
let browser = null;
const steps = {};
let failed = null;
try {
  dataDir = mkdtempSync(path.join(os.tmpdir(), "qmem-"));
  bridge = spawn(process.execPath, [path.join(root, "scripts", "dev-bridge.mjs")], {
    env: { ...process.env, QUERITHM_BENCH: "1", QUERITHM_SIDECAR: sidecar, QUERITHM_BRIDGE_PORT: String(BRIDGE), QUERITHM_UI_PORT: String(UI), QUERITHM_DATA_DIR: dataDir },
    stdio: "ignore",
  });
  preview = spawn(process.execPath, [path.join(root, "node_modules", "vite", "bin", "vite.js"), "preview", "--port", String(UI), "--strictPort", "--host", "127.0.0.1"], { cwd: root, stdio: "ignore" });
  let uiReady = false;
  for (let i = 0; i < 150; i++) {
    if (preview.exitCode !== null || bridge.exitCode !== null)
      throw new Error(`preview (${preview.exitCode}) or bridge (${bridge.exitCode}) exited early; check ports ${UI}/${BRIDGE}`);
    try {
      const res = await fetch(`http://127.0.0.1:${UI}/`);
      if (res.ok) { uiReady = true; break; }
    } catch { /* wait */ }
    await sleep(200);
  }
  if (!uiReady) throw new Error(`preview on port ${UI} did not answer`);
  browser = await puppeteer.launch({ executablePath: chrome, headless: true, protocolTimeout: 900_000, args: ["--enable-precise-memory-info", "--js-flags=--expose-gc", "--window-size=1440,900"], defaultViewport: { width: 1440, height: 900 } });
  const page = await browser.newPage();
  const cdp = await page.createCDPSession();
  await cdp.send("Performance.enable");
  await page.goto(`http://127.0.0.1:${UI}/?bench`, { waitUntil: "domcontentloaded" });
  await page.waitForSelector(".monaco-editor textarea", { timeout: 60_000 });
  await page.waitForFunction(() => window.__bench?.ready === true, { timeout: 60_000 });
  const ev = (fn, ...a) => page.evaluate(fn, ...a);
  const closeTabs = async (n) => {
    for (let i = 0; i < n; i++) {
      await page.keyboard.down("Control");
      await page.keyboard.press("KeyW");
      await page.keyboard.up("Control");
      await sleep(120);
    }
  };
  async function sample(step, note) {
    await cdp.send("HeapProfiler.collectGarbage");
    await sleep(400);
    await cdp.send("HeapProfiler.collectGarbage");
    await sleep(2500); // the sidecar settles as after a user's pause (no forced collection there)
    const m = Object.fromEntries((await cdp.send("Performance.getMetrics")).metrics.map((x) => [x.name, x.value]));
    const heap = await cdp.send("Runtime.getHeapUsage");
    const all = processes();
    const chromeKids = descendants(all, browser.process().pid);
    const sum = (list) => list.reduce((s, p) => s + (p.privBytes ?? 0), 0);
    const renderer = chromeKids.filter((p) => /--type=renderer/.test(p.cmd) && !/--extension-process/.test(p.cmd));
    const gpu = chromeKids.filter((p) => /--type=gpu-process/.test(p.cmd));
    const engine = descendants(all, bridge.pid).filter((p) => /querithm-sidecar/i.test(p.cmd));
    if (!renderer.length || renderer.some((p) => p.privBytes == null))
      throw new Error(`${step}: renderer memory unreadable (unsupported OS or renderer exited)`);
    if (!engine.length || engine.some((p) => p.privBytes == null))
      throw new Error(`${step}: querithm-sidecar process missing or unreadable`);
    steps[step] = {
      note, rendererMB: MB(sum(renderer)), gpuMB: MB(sum(gpu)), sidecarMB: MB(sum(engine)),
      jsHeapUsedMB: MB(m.JSHeapUsedSize), arrayBuffersMB: MB(heap.backingStorageSize ?? 0), domNodes: m.Nodes, listeners: m.JSEventListeners,
    };
    console.log(`  ${step.padEnd(8)} renderer ${steps[step].rendererMB} MB, gpu ${steps[step].gpuMB} MB, sidecar ${steps[step].sidecarMB} MB, ArrayBuffers ${steps[step].arrayBuffersMB} MB — ${note}`);
  }

  await sleep(3000);
  await sample("S1", "cold idle, editor ready, no connection");
  const fx = await ev((m) => window.__bench.setupFixture(m), MSSQL);
  await sample("S2", `connected to SQL Server, ${fx.objects} objects in the snapshot`);
  await ev(() => window.__bench.typing(40, 12000));
  await ev(() => window.__bench.tier1(100, 12000));
  await ev(() => window.__bench.tabSwitch30(20));
  await sample("S3a", "30 tabs; typing and tier-1 completion on a 12,000-line script");
  await closeTabs(29);
  await sleep(1500);
  await sample("S3b", "29 tabs closed with Ctrl+W");
  await sleep(15000);
  await sample("S3b+15s", "15 s idle after that");
  await ev(() => window.__bench.bigResult(1_000_000, 40, 60));
  await sample("S4a", "a 1M x 40 result shown");
  for (let i = 0; i < 3; i++) await ev(() => window.__bench.bigResult(200_000, 40, 10));
  await sample("S4b", "three more 200k x 40 results in the same tab");
  await ev(() => window.__bench.chartToggle(200_000, 1));
  await sample("S5a", "a chart of 200k rows");
  await ev(() => window.__bench.resultLayouts(100));
  await ev(() => window.__bench.monitorApply(500, 30));
  await ev(() => window.__bench.explorerTree(2));
  await sample("S5b", "result layouts, 500-session monitor, 25k-object Explorer tree");
  await closeTabs(40);
  await sleep(3000);
  await sample("S6", "every tab closed with Ctrl+W");
} catch (e) {
  failed = e;
  console.error(e?.stack ?? e);
} finally {
  if (browser) await browser.close().catch(() => {});
  preview?.kill();
  bridge?.kill();
  await sleep(2500); // the sidecar polls for its parent every 2 s on macOS; wait past that before removing its folder
  if (dataDir) try { rmSync(dataDir, { recursive: true, force: true, maxRetries: 3 }); } catch { /* still held: the temp folder keeps it */ }
}

const gates = failed ? [] : GATES.map(([name, f, max]) => {
  const value = Math.round(f(steps) * 100) / 100;
  return { name, value, max, pass: value <= max };
});
for (const g of gates) console.log(`  ${g.pass ? "PASS" : "FAIL"} ${g.name}: ${g.value} (≤ ${g.max})`);
const outDir = path.join(repo, "bench", "results");
mkdirSync(outDir, { recursive: true });
const file = path.join(outDir, `${new Date().toISOString().replace(/[:T]/g, "-").slice(0, 19)}-memory-${label}.json`);
writeFileSync(file, JSON.stringify({ date: new Date().toISOString(), os: `${os.type()} ${os.release()}`, cpu: os.cpus()[0]?.model, memGb: Math.round(os.totalmem() / 2 ** 30), label, measure: process.platform === "win32" ? "private bytes" : "PSS", steps, gates }, null, 2));
console.log(`wrote ${file}`);
process.exit(failed || gates.some((g) => !g.pass) ? 1 : 0);
