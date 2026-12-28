#!/usr/bin/env node
// UI smoke test: built webview + dev bridge + real sidecar + docker fixture, driven by headless Chrome.
// Captures console errors and screenshots of the main screens.  node scripts/bench/smoke-ui.mjs <out-dir> [--oracle | --cockroach | --tidb | --clickhouse | --cassandra]
// --cockroach (Phase D6): only the CockroachDB workflow, on the fixture's single node alone (--profile cockroach).
// --oracle (Phase D4): only the Oracle workflow, on the Oracle Free fixture alone (a default build: Oracle left the
// hidden-engine flag on 2026-11-15).
// --tidb (Phase D7): only the TiDB workflow, on the TiDB single server alone (docker compose --profile tidb up -d --wait tidb).
// --clickhouse (Phase D5): only the ClickHouse workflow, on the ClickHouse fixture alone.
// --cassandra (Phase D8): only the Cassandra workflow (smoke-cassandra.mjs), on the 4.1 and 5.0 nodes alone (--profile cassandra).
// Every run is a default build: CockroachDB, TiDB and ClickHouse left the hidden-engine flag on 2026-12-14, Cassandra on 2026-12-25.
import { spawn, spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import puppeteer from "puppeteer-core";
import { collectLayout, findLayoutIssues } from "./layout-check.mjs";
import { fixturePassword } from "../fixture/fixture-secrets.mjs";
import { removeWhenGone } from "./harness.mjs";
import { cassandraSmoke } from "./smoke-cassandra.mjs";
import { contextMenuSmoke } from "./smoke-context-menu.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
// The fixture's passwords, read from scripts/bench/docker/compose.yml (L33); passed to the page as arguments, never logged.
const MSSQL_PW = fixturePassword("mssql");
const PG_PW = fixturePassword("pg");
const MYSQL_PW = fixturePassword("mysql");
const ORACLE_PW = fixturePassword("oracle");
const CLICKHOUSE_PW = fixturePassword("clickhouse");
const oracleOnly = process.argv.includes("--oracle");
const cockroachOnly = process.argv.includes("--cockroach");
// Read only in --cockroach (the compose file holds it; the default run never needs the CockroachDB fixture).
const COCKROACH_PW = cockroachOnly ? fixturePassword("cockroach") : "";
const tidbOnly = process.argv.includes("--tidb");
const TIDB_PW = tidbOnly ? fixturePassword("tidb") : "";
const clickhouseOnly = process.argv.includes("--clickhouse");
const cassandraOnly = process.argv.includes("--cassandra");
const appVersion = JSON.parse(readFileSync(path.join(root, "src-tauri", "tauri.conf.json"), "utf8")).version;
const out = path.resolve(process.argv.slice(2).find((a) => !a.startsWith("--")) ?? path.join(os.tmpdir(), "querithm-smoke"));
mkdirSync(out, { recursive: true });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
/** Whether something takes connections on a port of this machine. */
const listens = (port) => new Promise((resolve) => {
  const c = net.createConnection(port, "127.0.0.1", () => { c.destroy(); resolve(true); });
  c.once("error", () => resolve(false));
});
/**
 * Names checked while typing (completion Phase 2 slice 5): a misspelt column gets a warning mark from the cached schema,
 * Ctrl+. on it offers the real name, and Enter writes it. `sql` holds the column `wrong` once; `table` is already listed
 * in the explorer, so the schema is here.
 */
async function misspeltColumn(page, engine, errors, shot, sql, wrong, right) {
  await page.evaluate((x) => window.__bench.setEditorText?.(x), sql);
  await page.click(".monaco-editor .view-lines");
  // The end of the line, then back into the word: the mark of a word just typed waits for the cursor to leave it.
  await page.keyboard.press("End");
  const marked = await page.waitForSelector(".monaco-editor .squiggly-warning", { timeout: 10_000 }).then(() => true, () => false);
  if (!marked) {
    await shot(`${engine}-name-check-missing`);
    // What the sidecar says to the same text, so that a failure names its side.
    const said = await page.evaluate(async (x) => {
      const p = (await window.__bench.rpc("profile.list")).at(-1);
      return JSON.stringify(await window.__bench.rpc("lang.check", { docId: "smoke", text: x, dialect: p.engine === "tiDb" ? "mySql" : p.engine, profileId: p.id, database: p.databaseDefault ?? "querithm" }).catch((e) => String(e)));
    }, sql);
    return errors.push(`${engine}: ${wrong} got no mark from the name check; lang.check says ${said.slice(0, 300)}`);
  }
  await page.keyboard.press("Home");
  for (let i = 0; i < sql.indexOf(wrong) + 1; i++) await page.keyboard.press("ArrowRight");
  await shot(`${engine}-name-check`);
  await page.keyboard.down("Control"); await page.keyboard.press("."); await page.keyboard.up("Control");
  const offered = await page.waitForFunction((t) => [...document.querySelectorAll(".action-widget .action")].some((x) => x.textContent?.includes(t)), { timeout: 5_000 }, `Change to ${right}`).then(() => true, () => false);
  await shot(`${engine}-name-check-fix`);
  if (!offered) return errors.push(`${engine}: Ctrl+. does not offer "Change to ${right}"`);
  await page.keyboard.press("Enter");
  const fixed = await page.waitForFunction((t) => (document.querySelector(".monaco-editor .view-lines")?.textContent ?? "").replace(/\u00a0/g, " ").includes(t), { timeout: 5_000 }, sql.replace(wrong, right)).then(() => true, () => false);
  if (!fixed) return errors.push(`${engine}: the fix did not write ${right}`);
  const gone = await page.waitForFunction(() => !document.querySelector(".monaco-editor .squiggly-warning"), { timeout: 10_000 }).then(() => true, () => false);
  if (!gone) errors.push(`${engine}: the mark stays after the fix`);
}
/**
 * Puts the grid cursor on column `name` of the first row, the way a user would: click the first row's first cell, then
 * Go to column (Ctrl+G) by name. Column widths fit the data, so a fixed x offset no longer lands on a known column.
 * `grid` is the canvas's top-left. Returns an error text, or null when the cursor is there and the grid has focus.
 */
async function cursorToColumn(page, grid, name) {
  // The first column of the first row: the row numbers are 44 px wide below 1,000 rows, the header 26 px tall.
  await page.mouse.click(grid.x + 52, grid.y + 28 + 12);
  const gridFocused = () => page.waitForFunction(() => !!document.activeElement?.closest("[data-q-grid-edit]"), { timeout: 3_000 }).then(() => true, () => false);
  if (!(await gridFocused())) return "the grid did not take focus after the click on its first row";
  // No wait here: Glide focuses the clicked cell again in the next frame, and the box keeps the focus against it.
  await page.keyboard.down("Control"); await page.keyboard.press("g"); await page.keyboard.up("Control");
  // Typed before the box has focus, the letters would start a cell edit in the grid.
  const opened = await page.waitForFunction(() => !!document.activeElement?.matches("[data-q-goto-column-box] [role=combobox]"), { timeout: 3_000 }).then(() => true, () => false);
  if (!opened) return "Go to column (Ctrl+G) did not open";
  await page.keyboard.type(name);
  await sleep(150);
  const option = await page.evaluateHandle((n) => [...document.querySelectorAll("[data-q-goto-option]")].find((o) => o.getAttribute("aria-label")?.startsWith(`${n},`)) ?? null, name);
  const el = option.asElement();
  if (!el) {
    await option.dispose();
    await page.keyboard.press("Escape"); // close the box: the caller's keys must not pick a column in it
    return `Go to column did not list ${name}`;
  }
  await el.click();
  await option.dispose();
  // Where the jump landed is marked (src/results/columnFlash.ts): a band shows over the column for 1.6 s.
  const band = await page.waitForFunction(() => {
    const b = document.querySelector("[data-q-col-flash]");
    return !!b && b.style.visibility !== "hidden" && b.getBoundingClientRect().width > 0;
  }, { timeout: 1_500 }).then(() => true, () => false);
  if (!band) return `Go to column ${name} showed no band over the column`;
  const back = await page.waitForFunction(() => !document.querySelector("[data-q-goto-column-box]") && !!document.activeElement?.closest("[data-q-grid-edit]"), { timeout: 3_000 }).then(() => true, () => false);
  return back ? null : `Go to column ${name} did not return focus to the grid`;
}
// QUERITHM_UI_PORT / QUERITHM_BRIDGE_PORT move the smoke run off 1420/1421 while `pnpm dev:web` + `dev:bridge` run.
const uiPort = Number(process.env.QUERITHM_UI_PORT ?? 1420);
const bridgePort = Number(process.env.QUERITHM_BRIDGE_PORT ?? 1421);
// The SQL Server fixture's host, as for the integration tests (ARCHITECTURE §16).
const mssqlHost = process.env.QUERITHM_IT_MSSQL_HOST || "localhost";
// As the integration suite: another SQL Server can stand in for the fixture's 14333 (e.g. a scratch container).
const mssqlPort = Number(process.env.QUERITHM_IT_MSSQL_PORT || 14333);
// The container that stands in for it, where sqlcmd runs the checks made outside Querithm.
const mssqlContainer = process.env.QUERITHM_SMOKE_MSSQL_CONTAINER || "querithm-fixture-mssql-1";
// --no-build reuses the bench's dist/; when there is none (CI skips the bench after a failed step) it builds anyway, or
// vite preview exits at once and the run reports a busy port it never had.
// On Windows pnpm is pnpm.cmd, which only a shell finds: without one the build silently did not run and the page then
// dialed the old bridge port. A build that fails stops the run here instead.
if (!process.argv.includes("--no-build") || !existsSync(path.join(root, "dist", "index.html"))) {
  const built = spawnSync("pnpm", ["build:web"], { cwd: root, stdio: "inherit", shell: process.platform === "win32", env: { ...process.env, VITE_BRIDGE_URL: `ws://127.0.0.1:${bridgePort}` } });
  if (built.status !== 0) throw new Error(`pnpm build:web failed (${built.error?.message ?? `exit ${built.status}`})`);
}

const dataDir = mkdtempSync(path.join(os.tmpdir(), "qsmoke-"));
const bridge = spawn(process.execPath, [path.join(root, "scripts", "dev-bridge.mjs")], {
  // QUERITHM_FAKE_UPDATE: the bridge offers a fake release whose install fails (see dev-bridge.mjs). QUERITHM_DEV_ENGINES is
  // cleared, so every run is a default build: the engine picker must offer SQLite, MySQL and DuckDB (they left the
  // hidden-engine flag in 0.2.0), Oracle (2026-11-15), CockroachDB, TiDB and ClickHouse (2026-12-14) and Cassandra (2026-12-25);
  // the default run and the --oracle and --cassandra runs check that it does.
  env: { ...process.env, QUERITHM_BENCH: "1", QUERITHM_FAKE_UPDATE: "9.9.9", QUERITHM_DEV_ENGINES: "", QUERITHM_DATA_DIR: dataDir }, stdio: ["ignore", "inherit", "inherit"],
});
const preview = spawn(process.execPath, [path.join(path.dirname(fileURLToPath(import.meta.resolve("vite/package.json"))), "bin", "vite.js"), "preview", "--port", String(uiPort), "--strictPort", "--host", "127.0.0.1"], { cwd: root, stdio: "ignore" });
const errors = [];
/** Layout audit findings (layout-check.mjs), one entry per issue with every screen it was seen on. */
const layoutIssues = new Map();
/** Running requests, their blockers and open transactions on the fixture SQL Server (diagnostics for a stuck step). */
function mssqlActivity() {
  const sql = "SET NOCOUNT ON; SELECT s.session_id, r.blocking_session_id AS blocked_by, r.wait_type, r.wait_time, r.command, s.program_name, " +
    "(SELECT COUNT(*) FROM sys.dm_tran_session_transactions x WHERE x.session_id = s.session_id) AS open_tx, LEFT(t.text, 160) AS sql " +
    "FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t " +
    "WHERE s.is_user_process = 1 AND s.session_id <> @@SPID ORDER BY s.session_id";
  const r = spawnSync("docker", ["exec", mssqlContainer, "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-U", "sa", "-P", MSSQL_PW, "-C", "-W", "-s", "|", "-Q", sql], { encoding: "utf8", timeout: 15_000 });
  return r.status === 0 ? r.stdout : `(sqlcmd failed: ${r.error?.message ?? r.stderr})`;
}
/** A foreign session on the fixture SQL Server (sqlcmd in the container), left running in the background. */
function sqlBg(sql, db = "SalesDB") {
  return spawn("docker", ["exec", mssqlContainer, "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-U", "sa", "-P", MSSQL_PW, "-C", "-d", db, "-Q", sql],
    { stdio: "ignore", env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
}
/** A short statement on the fixture SQL Server; returns its single-column output. */
function sqlNow(sql, db = "SalesDB") {
  const r = spawnSync("docker", ["exec", mssqlContainer, "/opt/mssql-tools18/bin/sqlcmd", "-S", "localhost", "-U", "sa", "-P", MSSQL_PW, "-C", "-d", db, "-h", "-1", "-W", "-Q", "SET NOCOUNT ON; " + sql],
    { encoding: "utf8", timeout: 60_000, env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
  return (r.stdout ?? "").trim();
}
/** One value from the MySQL 8.4 fixture, read outside Querithm. */
function mysqlNow(sql) {
  const r = spawnSync("docker", ["exec", "querithm-fixture-mysql84-1", "mysql", "-uroot", `-p${MYSQL_PW}`, "-N", "-B", "-e", sql], { encoding: "utf8", timeout: 30_000, env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
  return (r.stdout ?? "").trim();
}
function pgNow(sql) {
  const r = spawnSync("docker", ["exec", "querithm-fixture-postgres-1", "psql", "-U", "postgres", "-Atc", sql], { encoding: "utf8", timeout: 30_000, env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
  return (r.stdout ?? "").trim();
}
/** One value from the Oracle Free fixture as its app user, read outside Querithm (sqlplus in the container; the password is the container's own env). */
function oracleNow(sql) {
  const r = spawnSync("docker", ["exec", "-i", "querithm-fixture-oracle-1", "bash", "-c", 'sqlplus -s querithm_app/"$QUERITHM_APP_PASSWORD"@//localhost:1521/FREEPDB1'],
    { input: `SET HEADING OFF FEEDBACK OFF PAGESIZE 0\n${sql};\nEXIT\n`, encoding: "utf8", timeout: 60_000, env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
  return (r.stdout ?? "").trim();
}
/** A value read on the CockroachDB fixture itself (the cockroach CLI in its container), as an outside check. */
function cockroachNow(sql) {
  const r = spawnSync("docker", ["exec", "-i", "querithm-fixture-cockroach-1", "bash", "-c", '/cockroach/cockroach sql --url="$(cat /cockroach/server.url)" -d querithm --format=tsv'],
    { input: `${sql};\n`, encoding: "utf8", timeout: 10_000, env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
  return (r.stdout ?? "").trim().split("\n").slice(1).join("\n").trim();
}
const background = [];
// ROLLBACK IMMEDIATE breaks pooled connections. A driver reconnect with an unknown
// session id correctly prevents the monitor from killing even a foreign blocker.
const databasesToDrop = [];
let browser;
try {
  await sleep(3000);
  // vite preview can take longer than that on a loaded machine: wait until it answers (bounded), so the first page load
  // does not meet a refused connection.
  for (let t = Date.now(); Date.now() - t < 30_000 && preview.exitCode === null; await sleep(250)) {
    if (await fetch(`http://127.0.0.1:${uiPort}/`).then((r) => r.ok, () => false)) break;
  }
  // A busy port must fail the run, not silently test whatever server already listens there.
  if (preview.exitCode !== null || bridge.exitCode !== null) throw new Error(`port ${uiPort} or ${bridgePort} is in use; set QUERITHM_UI_PORT / QUERITHM_BRIDGE_PORT`);
  // On a busy machine the preview server can take longer than the 3 s above to listen: wait for it (at most 60 s).
  for (const end = Date.now() + 60_000; ; await sleep(500)) {
    if (preview.exitCode !== null) throw new Error(`the preview server on port ${uiPort} exited`);
    if (await fetch(`http://127.0.0.1:${uiPort}/`).then((r) => r.ok, () => false)) break;
    if (Date.now() > end) throw new Error(`the preview server did not answer on port ${uiPort} within 60 s`);
  }
  // The bridge listens once its sidecar is there; in a fresh checkout it builds that first. A page loaded earlier meets a refused
  // connection and never becomes ready.
  for (const end = Date.now() + 300_000; ; await sleep(500)) {
    if (bridge.exitCode !== null) throw new Error("the dev bridge exited");
    if (await listens(bridgePort)) break;
    if (Date.now() > end) throw new Error(`the dev bridge did not listen on port ${bridgePort} within 5 minutes`);
  }
  const chrome = ["/usr/bin/google-chrome", "/usr/bin/chromium", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "C:/Program Files/Google/Chrome/Application/chrome.exe"].find(existsSync);
  browser = await puppeteer.launch({ executablePath: chrome, headless: true, args: ["--window-size=1440,900"], defaultViewport: { width: 1440, height: 900 } });
  const page = await browser.newPage();
  page.on("console", (m) => {
    if (m.type() === "error") errors.push(m.text());
    else if (m.type() === "warn" || m.type() === "warning") console.log(`[page warn] ${m.text()}`);
  });
  page.on("response", (r) => { if (r.status() >= 400) errors.push(`HTTP ${r.status()} ${r.url()}`); });
  page.on("pageerror", (e) => {
    errors.push(`pageerror: ${e.message}`);
    console.log(`[pageerror] ${e.stack ?? e.message}`);
  });
  // §16 start screen: the first frame the page draws by itself (the app's scripts held back, so nothing boots here) is
  // the start screen in the theme the window last had; with nothing kept, the default.
  for (const [kept, expected] of [["light", "light"], [null, "dark"]]) {
    const first = await browser.newPage();
    await first.evaluateOnNewDocument((t) => (t ? localStorage.setItem("querithm.theme", t) : localStorage.removeItem("querithm.theme")), kept);
    await first.setRequestInterception(true);
    first.on("request", (r) => (/\/assets\/.*\.js$/.test(new URL(r.url()).pathname) ? r.abort() : r.continue()));
    await first.goto(`http://127.0.0.1:${uiPort}/`, { waitUntil: "domcontentloaded" });
    const frame = await first.evaluate(() => {
      const s = document.getElementById("splash");
      return { theme: document.documentElement.dataset.theme, shown: !!s && !s.hidden && s.getBoundingClientRect().width > 0, bg: s ? getComputedStyle(s).backgroundColor : "" };
    });
    const bg = expected === "light" ? "rgb(255, 255, 255)" : "rgb(15, 17, 23)";
    if (frame.theme !== expected || !frame.shown || frame.bg !== bg) errors.push(`start screen, theme kept ${kept}: first frame was ${JSON.stringify(frame)}, expected ${expected} on ${bg}`);
    if (kept) await first.screenshot({ path: path.join(out, "00-start-screen-light.png") });
    await first.close();
  }
  await page.goto(`http://127.0.0.1:${uiPort}/?bench`, { waitUntil: "domcontentloaded" });
  await page.waitForFunction(() => window.__bench?.ready === true, { timeout: 30_000 });
  // The start screen is gone once the app is ready.
  await page.waitForFunction(() => document.getElementById("splash")?.hidden === true, { timeout: 5_000 }).catch(() => errors.push("the start screen was still shown after the app was ready"));
  await page.waitForSelector(".monaco-editor", { timeout: 30_000 });
  // Layout audit at every screenshot, in both themes (the second one toggled and restored), plus the minimum window
  // (960×560, tauri.conf.json) for the screens in NARROW. Screens with findings are saved again as layout-<screen>-<theme>-<width>.png, findings marked.
  const auditLayout = async (name, p = page) => {
    const vp = p.viewport();
    const start = await p.evaluate(() => document.documentElement.dataset.theme || "dark");
    for (const theme of [start, start === "light" ? "dark" : "light"]) {
      if (theme !== start) {
        await p.evaluate((t) => { document.documentElement.dataset.theme = t; }, theme);
        await sleep(200);
      }
      const found = findLayoutIssues(await p.evaluate(collectLayout));
      for (const i of found) {
        const key = `${i.kind}|${i.control}|${i.other ?? ""}`;
        const entry = layoutIssues.get(key) ?? { ...i, where: [] };
        entry.where.push(`${name} ${theme} ${vp.width}×${vp.height}`);
        layoutIssues.set(key, entry);
      }
      if (found.length) {
        await p.evaluate((rects) => {
          for (const r of rects) {
            const d = document.createElement("div");
            d.dataset.layoutMark = "";
            Object.assign(d.style, { position: "fixed", left: `${r.l - 2}px`, top: `${r.t - 2}px`, width: `${r.r - r.l + 4}px`, height: `${r.b - r.t + 4}px`, outline: "2px solid #ff00ff", zIndex: "2147483647", pointerEvents: "none" });
            document.body.append(d);
          }
        }, found.map((i) => i.at));
        await p.screenshot({ path: path.join(out, `layout-${name}-${theme}-${vp.width}.png`) });
        await p.evaluate(() => document.querySelectorAll("[data-layout-mark]").forEach((d) => d.remove()));
      }
    }
    await p.evaluate((t) => { document.documentElement.dataset.theme = t; }, start);
    await sleep(200);
  };
  const NARROW = new Set(["00-welcome", "02-connected", "02b-explorer-search", "02c-explorer-200", "02d-explorer-600", "03-results", "01a-update-dialog", "03d-import-file", "03g-schema-compare", "08-prod-first", "10-postgres", "11-ssh-hostkey", "13-monitor-sessions", "18-monitor-banner"]);
  // Enter animations (dialogs, side panels, revealed rows) fade text in: audited mid-fade, its contrast reads low. Wait for
  // the finite ones to end (spinners loop forever and are skipped), at most 2 s.
  const settle = () =>
    page.evaluate(() => {
      const finite = document.getAnimations().filter((a) => a.playState === "running" && Number.isFinite(a.effect?.getComputedTiming().endTime ?? Infinity));
      return Promise.race([Promise.all(finite.map((a) => a.finished.catch(() => {}))), new Promise((r) => setTimeout(r, 2_000))]);
    });
  const shot = async (name) => {
    await settle();
    await page.screenshot({ path: path.join(out, `${name}.png`) });
    await auditLayout(name);
    if (NARROW.has(name)) {
      const vp = page.viewport();
      await page.setViewport({ width: 960, height: 560 });
      await sleep(500);
      await page.screenshot({ path: path.join(out, `${name}-960.png`) });
      await auditLayout(name);
      await page.setViewport(vp);
      await sleep(500);
    }
  };
  // Each popup a bottom-panel row opens (filter columns, Copy as, Export, …), audited open: the rows are 28 px and clip
  // what overflows them, so a popup drawn inside one shows a sliver or nothing (popup-clipped).
  const auditRowPopups = async (name) => {
    const labels = await page.$$eval("[data-q-panel-row] [aria-haspopup]:not([aria-disabled='true'])", (els) =>
      els.filter((e) => e.getClientRects().length).map((e, i) => { e.dataset.smokePopup = String(i); return e.getAttribute("aria-label") || e.textContent.trim(); }));
    if (!labels.length) errors.push(`${name}: no popup in the panel rows to audit`);
    for (const [i, label] of labels.entries()) {
      const expanded = (want) => page.waitForFunction((i, want) => (document.querySelector(`[data-smoke-popup="${i}"]`)?.getAttribute("aria-expanded") === "true") === want, { timeout: 3_000 }, i, want).then(() => true, () => false);
      await page.$eval(`[data-smoke-popup="${i}"]`, (e) => e.click());
      if (!(await expanded(true))) {
        errors.push(`${name}: "${label}" did not open its popup`);
        continue;
      }
      await sleep(250);
      await auditLayout(`${name}-popup-${i}`);
      await page.keyboard.press("Escape");
      if (!(await expanded(false))) errors.push(`${name}: "${label}" did not close on Escape`);
    }
    await page.$$eval("[data-smoke-popup]", (els) => els.forEach((e) => delete e.dataset.smokePopup));
  };
  // The audit must see what it claims to: a canary with one of each issue, removed again before the real screens.
  {
    await page.evaluate(() => {
      const c = document.createElement("div");
      c.id = "layout-canary";
      Object.assign(c.style, { position: "fixed", left: "16px", top: "120px", width: "320px", height: "220px", background: "#fff", color: "#000", font: "12px sans-serif", zIndex: "2147483000" });
      const btn = "position:absolute;padding:2px 6px;background:#eee;color:#000;border:0";
      c.innerHTML = `
        <span style="position:absolute;left:8px;top:10px">canary text under a button</span>
        <button style="${btn};left:40px;top:6px">canary over text</button>
        <button style="${btn};left:8px;top:40px">canary covered</button>
        <div style="position:absolute;left:4px;top:36px;width:130px;height:28px;background:rgba(255,0,0,.2)"></div>
        <button style="${btn};left:180px;top:40px;background:#1e3a8a;color:#1e40af">canary dark on dark</button>
        <div style="position:absolute;left:0;top:90px;width:150px;border-top:1px solid #000"></div>
        <button style="${btn};left:8px;top:80px;padding:4px 6px">canary on a line</button>
        <button style="${btn};left:180px;top:80px">canary A</button>
        <button style="${btn};left:200px;top:86px">canary B</button>
        <div style="position:absolute;left:8px;top:130px;width:60px;height:26px;overflow:hidden"><button style="width:140px;background:#eee;color:#000;border:0">canary clipped</button></div>
        <button style="${btn};left:180px;top:130px;width:30px;padding:0;white-space:nowrap">canary spilling label</button>
        <button style="${btn};left:240px;top:120px;width:60px;white-space:normal">canary wrapping label</button>
        <button aria-label="canary badge that fits" style="${btn};left:20px;top:190px;width:50px;height:20px"><span data-layout-badge style="position:absolute;top:-6px;right:-6px;padding:0 5px;background:#fff;white-space:nowrap">2 --</span></button>
        <button aria-label="canary badge too small" style="${btn};left:120px;top:190px;width:50px;height:20px"><span data-layout-badge style="position:absolute;top:-6px;right:-6px;width:12px;background:#fff;white-space:nowrap">2 --</span></button>
        <span style="position:absolute;left:8px;top:160px;color:#bbb">canary pale text</span>
        <div style="position:absolute;left:220px;top:150px;width:90px;height:20px;overflow:hidden"><div role="listbox" style="position:absolute;left:0;top:18px;width:90px;height:60px;background:#eee;color:#000">canary popup</div></div>`;
      document.body.append(c);
    });
    const found = findLayoutIssues(await page.evaluate(collectLayout)).filter((i) => i.control.includes("canary"));
    const kinds = new Set(found.map((i) => i.kind));
    for (const k of ["covered", "overlap", "text-overlap", "line-through", "clipped", "text-spill", "label-wrap", "contrast", "popup-clipped"]) if (!kinds.has(k)) errors.push(`layout audit missed its ${k} canary`);
    if (!found.some((i) => i.kind === "contrast" && i.control.includes("canary pale text"))) errors.push("layout audit missed its contrast canary outside a control");
    // Each spill canary by name: the badge's would otherwise stand in for the plain label's.
    if (!found.some((i) => i.kind === "text-spill" && i.control.includes("canary spilling label"))) errors.push("layout audit missed its spilling label canary");
    if (!found.some((i) => i.kind === "text-spill" && i.control.includes("canary badge too small"))) errors.push("layout audit missed its badge canary");
    if (found.some((i) => i.kind === "text-spill" && i.control.includes("canary badge that fits"))) errors.push("layout audit flagged a badge that holds its text");
    await page.evaluate(() => document.getElementById("layout-canary")?.remove());
  }
  // Welcome screen (no tab open): close the start tab, audit, then open a query tab from its primary button.
  // The start tab is untitled: it reads "Query1" (stored SQLQuery1.sql, §16 2026-11-19).
  await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => /^Close (SQL)?Query ?\d+$/.test(b.getAttribute("aria-label") ?? ""))?.click());
  await page.waitForFunction(() => document.body.innerText.replace(/\u00a0/g, " ").includes("A SQL IDE for SQL Server, PostgreSQL, MySQL / MariaDB, Oracle, CockroachDB, TiDB, ClickHouse, Cassandra, SQLite and DuckDB."), { timeout: 5_000 }).catch(() => errors.push("welcome screen did not appear after closing the last tab"));
  await sleep(300);
  await shot("00-welcome");
  await page.evaluate(() => [...document.querySelectorAll(".q-btn-primary")].find((b) => b.textContent?.startsWith("+ New Query"))?.click());
  await page.waitForSelector(".monaco-editor", { timeout: 10_000 }).catch(() => errors.push("New Query on the welcome screen did not open a tab"));
  await sleep(500);
  await shot("01-empty");
  // In-app update: Settings → Check for updates → Update button right of Settings → dialog → a failed install
  // leaves the app running, the tabs saved, and the button offering a retry.
  // What the topmost dialog says (for the log), and closing every dialog so one failed step does not block the
  // keyboard shortcuts of all later steps.
  const openDialogText = () => page.evaluate(() => [...document.querySelectorAll(".fixed.inset-0")].at(-1)?.innerText.replace(/\s+/g, " ").slice(0, 600) ?? "(no dialog)");
  const closeDialogs = async () => {
    for (let i = 0; i < 4 && (await page.evaluate(() => !!document.querySelector(".fixed.inset-0"))); i++) {
      await page.keyboard.press("Escape");
      await sleep(200);
    }
  };
  const clickButton = (label) => page.evaluate((l) => [...document.querySelectorAll("button")].find((b) => b.textContent?.trim() === l || b.getAttribute("aria-label") === l)?.click(), label);
  // Settings › Appearance (the font steps): opens the dialog when it is closed.
  const openAppearance = async () => {
    if (!(await page.$('[role="dialog"] [role="tablist"]'))) await clickButton("Settings");
    await page.waitForSelector('[role="dialog"] [role="tablist"]', { timeout: 5_000 }).catch(() => errors.push("fonts: Settings did not open"));
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] [role="tab"]')].find((t) => t.textContent?.trim() === "Appearance")?.click());
    await page.waitForSelector("#setting-readability", { timeout: 5_000 }).catch(() => errors.push("fonts: Appearance has no Readability row"));
  };
  // The editor's and the shown result grid's font size in px as drawn (null when there is none on screen).
  const editorFontPx = () => page.evaluate(() => {
    const v = [...document.querySelectorAll(".monaco-editor .view-lines")].find((e) => e.getBoundingClientRect().width > 0);
    return v ? parseFloat(getComputedStyle(v).fontSize) : null;
  });
  const gridFontPx = () => page.evaluate(() => {
    const m = /(\d+(?:\.\d+)?)px/.exec(document.querySelector("[data-q-grid-font]")?.getAttribute("data-q-grid-font") ?? "");
    return m ? Number(m[1]) : null;
  });
  /** Holds Ctrl and turns the wheel once over the shown editor or result grid (ARCHITECTURE §12 "Fonts"). False: nothing to point at. */
  const ctrlWheel = async (surface, deltaY) => {
    const at = await page.evaluate((s) => {
      const els = s === "editor" ? [...document.querySelectorAll(".monaco-editor")] : [...document.querySelectorAll("[data-q-grid-font]")];
      const r = els.map((e) => e.getBoundingClientRect()).find((b) => b.width > 0 && b.height > 0);
      return r ? { x: r.left + r.width / 2, y: r.top + Math.min(r.height / 2, 60) } : null;
    }, surface);
    if (!at) return false;
    await page.mouse.move(at.x, at.y);
    // The listeners exist only while Ctrl is held (src/app/fontWheel.ts): the key goes down first, then the wheel.
    await page.keyboard.down("Control");
    try {
      await sleep(50);
      await page.mouse.wheel({ deltaY });
    } finally {
      await page.keyboard.up("Control");
    }
    return true;
  };
  // Longer than a wheel gesture (WHEEL_GESTURE_MS, 500 ms): the next notch starts a new gesture.
  const WHEEL_PAUSE_MS = 600;
  /** Waits until `read()` gives `want` (at most `ms`); returns the last value read. */
  const settlesAt = async (read, want, ms = 3_000) => {
    let v = await read();
    for (const end = Date.now() + ms; v !== want && Date.now() < end; v = await read()) await sleep(100);
    return v;
  };
  /** Resolves when a background sqlcmd ends, or after `ms` (it is killed in the run's finally either way). */
  const ended = (child, ms) => new Promise((r) => {
    if (child.exitCode !== null) return r(true);
    const t = setTimeout(() => r(false), ms);
    child.once("exit", () => { clearTimeout(t); r(true); });
  });
  // Phase D6 (--cockroach): a default build, on the fixture's single secure node alone: the picker offers CockroachDB → a profile made in the dialog (TLS Require, the
  // default) → a query to the grid → Cancel of a pg_sleep → the session runs the next statement → the explorer lists the
  // new table → the estimated plan opens from the text plan → a grid edit is applied and read back on the server.
  if (cockroachOnly) {
    console.log("[step] CockroachDB profile, query, cancel, explorer, plan");
    const editorText = (sql) => page.evaluate((s) => window.__bench.setEditorText?.(s), sql);
    const typeSql = async (sql) => {
      await page.click(".monaco-editor .view-lines");
      if (!(await editorText(sql))) {
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type(sql);
        await page.keyboard.press("Escape");
      }
    };
    const messagesText = () => page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent ?? "(no Messages pane)");
    const showMessages = () => page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.click());
    const runAndShowMessages = async (timeout = 60_000) => {
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 5_000 }).catch(() => {});
      await page.waitForFunction(() => !document.querySelector('button[aria-label="Cancel the running query"]'), { timeout }).catch(() => errors.push("cockroach: a run did not end"));
      await showMessages();
      await page.waitForSelector("[data-q-messages]", { timeout: 5_000 }).catch(() => {});
    };
    await closeDialogs();
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
      .catch(() => errors.push("cockroach: command palette did not open"));
    await page.keyboard.type("New connection profile");
    await sleep(300);
    await page.keyboard.press("Enter");
    await page.waitForSelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]', { timeout: 10_000 }).catch(() => errors.push("cockroach: the profile editor did not open"));
    await sleep(800); // system.engines answers: the picker then offers the exposed engines
    await page.click('[role="dialog"] button[role="combobox"][aria-label="Server type"]');
    const offered = await page.waitForFunction(() => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith("CockroachDB")), { timeout: 5_000 }).then(() => true, () => false);
    if (!offered) errors.push(`cockroach: the picker does not offer CockroachDB in a default build: ${await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].map((o) => o.textContent?.trim()).join(", "))}`);
    await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].find((o) => o.textContent?.trim().startsWith("CockroachDB"))?.click());
    await sleep(300);
    const fill = (label, value) => page.evaluate((l) => {
      const el = [...document.querySelectorAll('[role="dialog"] label')].find((x) => x.textContent?.trim() === l);
      const input = el?.htmlFor ? document.getElementById(el.htmlFor) : null;
      if (!input) return false;
      input.focus();
      input.select?.();
      return true;
    }, label).then(async (ok) => { if (ok) await page.keyboard.type(value); else errors.push(`cockroach: no "${label}" field`); });
    await fill("Host", "127.0.0.1");
    await fill("Port", "26258");
    await fill("Database", "querithm");
    await fill("User name", "querithm");
    await fill("Password", COCKROACH_PW);
    if (!(await page.evaluate(() => document.querySelector("[data-q-auth-unavailable]")?.textContent?.includes("Client certificate")))) errors.push("cockroach: client-certificate sign-in is not shown as unavailable");
    await page.evaluate(() => document.querySelector('[role="dialog"] button[aria-pressed][aria-label="Dev"]')?.click());
    await fill("Name", "Smoke CockroachDB");
    await shot("40-cockroach-profile");
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.trim() === "Save")?.click());
    await page.waitForFunction(() => !document.querySelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]'), { timeout: 10_000 })
      .catch(async () => errors.push(`cockroach: the profile did not save: ${await openDialogText()}`));
    const crdb = await page.evaluate(() => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === "Smoke CockroachDB")));
    if (!crdb) errors.push("cockroach: the saved profile is not in profile.list");
    else {
      if (crdb.engine !== "cockroachDb" || crdb.port !== 26258 || crdb.databaseDefault !== "querithm" || !["default", "require"].includes(crdb.tlsMode)) errors.push(`cockroach: the saved profile is not the one typed: ${JSON.stringify({ engine: crdb.engine, tlsMode: crdb.tlsMode, db: crdb.databaseDefault, port: crdb.port })}`);
      if (JSON.stringify(crdb).includes(COCKROACH_PW)) errors.push("cockroach: the password reached the stored profile");
      await page.evaluate((id, pw) => window.__bench.useProd(id, pw), crdb.id, COCKROACH_PW);
      await sleep(1500);

      await typeSql("SELECT 'ok' AS status, 42::INT8 AS answer, 1234567890.0123456789::DECIMAL(20,10) AS amount");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => /\b1 row\b/.test(document.body.innerText), { timeout: 30_000 })
        .catch(async () => errors.push(`cockroach: the grid did not show the query's row: ${await messagesText()}`));
      await sleep(500);
      await shot("40a-cockroach-results");

      await typeSql("SELECT pg_sleep(30)");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 10_000 })
        .catch(() => errors.push("cockroach: the sleep did not start running"));
      await sleep(1000);
      const t0 = Date.now();
      await page.evaluate(() => document.querySelector('button[aria-label="Cancel the running query"]')?.click());
      await showMessages();
      const cancelled = await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("Cancelled by user"), { timeout: 20_000 }).then(() => true, () => false);
      if (!cancelled) errors.push(`cockroach: Cancel did not end the sleep: ${(await messagesText()).slice(-300)}`);
      else console.log(`  cockroach cancel → cancelled in ${Date.now() - t0} ms`);
      await shot("40b-cockroach-cancelled");

      await typeSql("CREATE TABLE IF NOT EXISTS public.smoke_crdb_t (id INT8 PRIMARY KEY, name STRING); UPSERT INTO public.smoke_crdb_t VALUES (1, 'one'), (2, 'two')");
      await runAndShowMessages();
      if (!/Completed/.test(await messagesText())) errors.push(`cockroach: the session did not run the next statement after Cancel: ${(await messagesText()).slice(-300)}`);

      const clickRow = (label) => page.evaluate((l) => {
        const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith(l));
        r?.click();
        return !!r;
      }, label);
      const rows = () => page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].map((x) => x.getAttribute("aria-label")).join(" | ").slice(0, 400));
      await sleep(3000); // the DDL's metadata refresh
      if (!(await clickRow("Database querithm"))) errors.push(`cockroach: the explorer has no querithm row: ${await rows()}`);
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Tables,")), { timeout: 15_000 })
        .catch(async () => errors.push(`cockroach: querithm did not list its categories: ${await rows()}`));
      await clickRow("Tables,");
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.includes("smoke_crdb_t")), { timeout: 15_000 })
        .catch(async () => errors.push(`cockroach: Tables does not list smoke_crdb_t: ${await rows()}`));
      await shot("40c-cockroach-explorer");

      // The estimated plan: CockroachDB's text EXPLAIN read into the plan view.
      await misspeltColumn(page, "cockroach", errors, shot, "SELECT id, nam FROM public.smoke_crdb_t WHERE id = 2", "nam", "name");
      await typeSql("SELECT * FROM public.smoke_crdb_t WHERE name = 'two'");
      await page.keyboard.down("Control"); await page.keyboard.press("L"); await page.keyboard.up("Control");
      // The plan graph's operator cards: SCAN with its row estimate.
      await page.waitForFunction(() => /\bSCAN\b/i.test(document.body.innerText) && document.body.innerText.includes("Est rows"), { timeout: 20_000 })
        .catch(async () => errors.push(`cockroach: the estimated plan did not show a scan: ${(await messagesText()).slice(-300)}`));
      await shot("40d-cockroach-plan");

      // Grid edit (lead review of D6): the result is editable by its primary key with crdb_internal_mvcc_timestamp as the
      // row version; one cell is changed and applied, and the server holds the new value.
      console.log("[step] CockroachDB grid edit");
      await typeSql("SELECT id, name FROM public.smoke_crdb_t ORDER BY id");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => /\b2 rows\b/.test(document.body.innerText), { timeout: 20_000 })
        .catch(async () => errors.push(`cockroach: the grid did not show 2 rows: ${(await messagesText()).slice(0, 300)}`));
      await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 })
        .catch(async () => errors.push(`cockroach: the grid Edit button did not appear (the result should be editable): ${await page.evaluate(() => document.querySelector("[data-q-edit-toggle]")?.getAttribute("title") ?? "no toggle")}`));
      await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
      await page.waitForFunction(() => document.body.innerText.includes("Type or double-click to edit"), { timeout: 5_000 }).catch(() => errors.push("cockroach: grid edit bar did not appear"));
      await sleep(500);
      const crdbGrid = await page.evaluate(() => {
        const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
        return c ? { x: c.left, y: c.top } : null;
      });
      if (crdbGrid) {
        const at = await cursorToColumn(page, crdbGrid, "name"); // name of the first row
        if (at) errors.push(`cockroach: ${at}`);
        await page.keyboard.press("Enter");
        await page.waitForFunction(() => document.activeElement?.tagName === "TEXTAREA" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
          .catch(() => errors.push("cockroach: grid cell editor did not open"));
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type("uno");
        await sleep(200);
        await page.keyboard.press("Enter");
        await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).catch(() => errors.push("cockroach: grid edit was not staged"));
        await shot("40e-cockroach-staged");
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply")?.click());
        await sleep(500);
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply changes")?.click());
        let applied = "";
        for (let i = 0; i < 50 && (applied = cockroachNow("SELECT name FROM public.smoke_crdb_t WHERE id = 1")) !== "uno"; i++) await sleep(200);
        if (applied !== "uno") errors.push(`cockroach: the applied edit did not reach the server (name = ${applied}): ${await openDialogText()}`);
        await shot("40f-cockroach-applied");
      } else errors.push("cockroach: editable grid canvas not found");
      await closeDialogs();
      await typeSql("DROP TABLE IF EXISTS public.smoke_crdb_t");
      await page.keyboard.press("F5");
      await sleep(1500);
      await closeDialogs();
    }
  } else
  // Phase D4 (--oracle): Oracle in a default build, on the Oracle Free fixture (docker compose --profile oracle
  // up -d --wait oracle) and nothing else: no dev flag → the picker offers Oracle → a profile made in the dialog (plain TCP,
  // the warned downgrade) → a PL/SQL block with DBMS_OUTPUT and an ad-hoc :bind → result + message → a compile error that
  // jumps to its line and column → Cancel of a DBMS_SESSION.SLEEP → the session runs the next statement → the explorer.
  if (tidbOnly) {
    // Phase D7 (--tidb): a default build offers TiDB → the picker offers it with its port → a profile made in the dialog
    // (Require: the fixture's certificate is its own CA) → a query → Cancel of a SLEEP keeps the session → the explorer
    // lists a new table → its rows are editable (TiDB's tables are transactional).
    console.log("[step] TiDB profile, query, cancel, explorer, grid edit");
    const editorText = (sql) => page.evaluate((x) => window.__bench.setEditorText?.(x), sql);
    const typeSql = async (sql) => {
      await page.click(".monaco-editor .view-lines");
      if (!(await editorText(sql))) {
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type(sql);
        await page.keyboard.press("Escape");
      }
    };
    const messagesText = () => page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent ?? "(no Messages pane)");
    const showMessages = () => page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.click());
    const runAndShowMessages = async (timeout = 30_000) => {
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 5_000 }).catch(() => {});
      await page.waitForFunction(() => !document.querySelector('button[aria-label="Cancel the running query"]'), { timeout }).catch(() => errors.push("tidb: a run did not end"));
      await showMessages();
      await page.waitForSelector("[data-q-messages]", { timeout: 5_000 }).catch(() => {});
    };
    await closeDialogs();
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
      .catch(() => errors.push("tidb: command palette did not open"));
    await page.keyboard.type("New connection profile");
    await sleep(300);
    await page.keyboard.press("Enter");
    await page.waitForSelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]', { timeout: 10_000 }).catch(() => errors.push("tidb: the profile editor did not open"));
    await sleep(800); // system.engines answers: the picker then offers the exposed engines
    await page.click('[role="dialog"] button[role="combobox"][aria-label="Server type"]');
    const offered = await page.waitForFunction(() => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith("TiDB")), { timeout: 5_000 }).then(() => true, () => false);
    if (!offered) errors.push(`tidb: the picker does not offer TiDB in a default build: ${await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].map((o) => o.textContent?.trim()).join(", "))}`);
    await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].find((o) => o.textContent?.trim().startsWith("TiDB"))?.click());
    await sleep(300);
    const portPlaceholder = await page.evaluate(() => {
      const l = [...document.querySelectorAll('[role="dialog"] label')].find((x) => x.textContent?.trim() === "Port");
      return (l?.htmlFor ? document.getElementById(l.htmlFor)?.getAttribute("placeholder") : null) ?? "";
    });
    if (portPlaceholder !== "4000") errors.push(`tidb: the Port field does not default to 4000 (placeholder "${portPlaceholder}")`);
    const fill = (label, value) => page.evaluate((l) => {
      const el = [...document.querySelectorAll('[role="dialog"] label')].find((x) => x.textContent?.trim() === l);
      const input = el?.htmlFor ? document.getElementById(el.htmlFor) : null;
      if (!input) return false;
      input.focus();
      input.select?.();
      return true;
    }, label).then(async (ok) => { if (ok) await page.keyboard.type(value); else errors.push(`tidb: no "${label}" field`); });
    await fill("Host", "127.0.0.1");
    await fill("Port", "14000");
    await fill("User name", "root");
    await fill("Password", TIDB_PW);
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.startsWith("Encryption"))?.click());
    await page.waitForSelector('[role="dialog"] select[aria-label="Encryption"]', { timeout: 5_000 }).catch(() => errors.push("tidb: the Encryption row did not open"));
    await page.select('[role="dialog"] select[aria-label="Encryption"]', "require");
    await page.evaluate(() => document.querySelector('[role="dialog"] button[aria-pressed][aria-label="Dev"]')?.click());
    await fill("Name", "Smoke TiDB");
    await shot("28-tidb-profile");
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.trim() === "Save")?.click());
    await page.waitForFunction(() => !document.querySelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]'), { timeout: 10_000 })
      .catch(async () => errors.push(`tidb: the profile did not save: ${await openDialogText()}`));
    const ti = await page.evaluate(() => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === "Smoke TiDB")));
    if (!ti) errors.push("tidb: the saved profile is not in profile.list");
    else {
      if (ti.engine !== "tiDb" || ti.tlsMode !== "require" || ti.port !== 14000) errors.push(`tidb: the saved profile is not the one typed: ${JSON.stringify({ engine: ti.engine, tlsMode: ti.tlsMode, port: ti.port })}`);
      if (JSON.stringify(ti).includes(TIDB_PW)) errors.push("tidb: the password reached the stored profile");
      await page.evaluate((id, pw) => window.__bench.useProd(id, pw), ti.id, TIDB_PW);
      await sleep(1500);
      await typeSql("USE querithm;\nSELECT 'ok' AS status, 42 AS answer, VERSION() AS v");
      await runAndShowMessages();
      await page.waitForFunction(() => /\b1 row\b/.test(document.body.innerText) && document.body.innerText.includes("TiDB"), { timeout: 30_000 })
        .catch(async () => errors.push(`tidb: the grid did not show the query's row: ${(await messagesText()).slice(0, 300)}`));
      await shot("28a-tidb-results");

      // Cancel a SLEEP: Querithm's own KILL QUERY (never the driver's, which breaks a TiDB connection), then the same
      // session runs the next statement.
      await typeSql("SELECT SLEEP(30)");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 10_000 })
        .catch(() => errors.push("tidb: the sleep did not start running"));
      await sleep(1000);
      const t0 = Date.now();
      await page.evaluate(() => document.querySelector('button[aria-label="Cancel the running query"]')?.click());
      await showMessages();
      const cancelled = await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("Cancelled by user"), { timeout: 20_000 }).then(() => true, () => false);
      if (!cancelled) errors.push(`tidb: Cancel did not end the sleep: ${(await messagesText()).slice(-300)}`);
      else console.log(`  tidb cancel → cancelled in ${Date.now() - t0} ms`);
      if ((await messagesText()).includes("__MySqlConnector")) errors.push("tidb: the driver's cancel cleanup reached the user");
      await shot("28b-tidb-cancelled");
      await typeSql("DROP TABLE IF EXISTS smoke_tidb_t;\nCREATE TABLE smoke_tidb_t (id INT PRIMARY KEY, name VARCHAR(40));\nINSERT INTO smoke_tidb_t VALUES (1, 'one'), (2, 'two');");
      await runAndShowMessages();
      if (!/Completed/.test(await messagesText())) errors.push(`tidb: the session did not run the next statements after Cancel: ${(await messagesText()).slice(-300)}`);

      // The explorer lists the new table.
      const clickRow = (label) => page.evaluate((l) => {
        const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith(l));
        r?.click();
        return !!r;
      }, label);
      const rows = () => page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].map((x) => x.getAttribute("aria-label")).join(" | ").slice(0, 400));
      await sleep(2000); // the DDL's metadata refresh
      if (!(await clickRow("Database querithm"))) errors.push(`tidb: the explorer has no querithm database row: ${await rows()}`);
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Tables,")), { timeout: 15_000 })
        .catch(async () => errors.push(`tidb: querithm did not list its categories: ${await rows()}`));
      await clickRow("Tables,");
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.includes("smoke_tidb_t")), { timeout: 15_000 })
        .catch(async () => errors.push(`tidb: Tables does not list smoke_tidb_t: ${await rows()}`));
      await shot("28c-tidb-explorer");

      // Its rows are editable: before D7's own catalog query, every TiDB table but one read as non-transactional.
      await typeSql("SELECT id, name FROM smoke_tidb_t ORDER BY id");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => /\b2 rows\b/.test(document.body.innerText), { timeout: 20_000 })
        .catch(async () => errors.push(`tidb: the grid did not show 2 rows: ${(await messagesText()).slice(0, 300)}`));
      await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 })
        .catch(async () => errors.push(`tidb: the grid Edit button did not appear (the result should be editable): ${await page.evaluate(() => document.querySelector("[data-q-edit-toggle]")?.getAttribute("title") ?? "no toggle")}`));
      await shot("28d-tidb-editable");
    }
  } else if (oracleOnly) {
    console.log("[step] Oracle profile, PL/SQL, DBMS_OUTPUT, cancel");
    const editorText = (sql) => page.evaluate((s) => window.__bench.setEditorText?.(s), sql);
    // Waits (up to 30 s) until the sidecar's snapshot of FREEPDB1 has (or no longer has) an object of that exact name, then
    // a moment for its meta.updated to reach the webview's snapshot store. A DDL's refresh has no fixed duration on Oracle Free.
    const oracleSnapshotHas = async (profileId, name, present) => {
      const ok = await page.evaluate(async (id, n, want) => {
        for (let i = 0; i < 150; i++) {
          const snap = await window.__bench.rpc("meta.snapshot", { profileId: id, database: "FREEPDB1" }).catch(() => null);
          if (snap && (snap.objects ?? []).some((o) => o.name === n) === want) return true;
          await new Promise((r) => setTimeout(r, 200));
        }
        return false;
      }, profileId, name, present);
      await sleep(300);
      return ok;
    };
    const typeSql = async (sql) => {
      await page.click(".monaco-editor .view-lines");
      if (!(await editorText(sql))) {
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type(sql);
        await page.keyboard.press("Escape");
      }
    };
    const messagesText = () => page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent ?? "(no Messages pane)");
    const showMessages = () => page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.click());
    /** F5, then waits until the run has ended (the Run button is back) and shows its Messages. */
    const runAndShowMessages = async (timeout = 30_000) => {
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 5_000 }).catch(() => {});
      await page.waitForFunction(() => !document.querySelector('button[aria-label="Cancel the running query"]'), { timeout }).catch(() => errors.push("oracle: a run did not end"));
      await showMessages();
      await page.waitForSelector("[data-q-messages]", { timeout: 5_000 }).catch(() => {});
    };
    await closeDialogs();
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
      .catch(() => errors.push("oracle: command palette did not open"));
    await page.keyboard.type("New connection profile");
    await sleep(300);
    await page.keyboard.press("Enter");
    await page.waitForSelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]', { timeout: 10_000 }).catch(() => errors.push("oracle: the profile editor did not open"));
    await sleep(800); // system.engines answers: the picker then offers the exposed engines
    await page.click('[role="dialog"] button[role="combobox"][aria-label="Server type"]');
    const offered = await page.waitForFunction(() => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith("Oracle Database")), { timeout: 5_000 }).then(() => true, () => false);
    if (!offered) errors.push(`oracle: the picker does not offer Oracle in a default build: ${await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].map((o) => o.textContent?.trim()).join(", "))}`);
    // ClickHouse left the hidden-engine flag on 2026-12-14: a default build offers it.
    if (!(await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith("ClickHouse")))))
      errors.push("oracle: the picker does not offer ClickHouse in a default build");
    await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].find((o) => o.textContent?.trim().startsWith("Oracle Database"))?.click());
    await page.waitForFunction(() => [...document.querySelectorAll('[role="dialog"] label')].some((l) => l.textContent?.trim() === "Service name"), { timeout: 5_000 })
      .catch(() => errors.push("oracle: the Service name field did not appear"));
    const fill = (label, value) => page.evaluate((l, v) => {
      const el = [...document.querySelectorAll('[role="dialog"] label')].find((x) => x.textContent?.trim() === l);
      const input = el?.htmlFor ? document.getElementById(el.htmlFor) : null;
      if (!input) return false;
      input.focus();
      input.select?.();
      return true;
    }, label, value).then(async (ok) => { if (ok) await page.keyboard.type(value); else errors.push(`oracle: no "${label}" field`); });
    await fill("Host", "127.0.0.1");
    await fill("Port", "15210");
    await fill("Service name", "FREEPDB1");
    await fill("User name", "querithm_app");
    await fill("Password", ORACLE_PW);
    // TCPS is the default; the fixture's TCP listener needs the explicit, warned downgrade.
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.startsWith("Encryption"))?.click());
    await page.waitForSelector('[role="dialog"] select[aria-label="Encryption"]', { timeout: 5_000 }).catch(() => errors.push("oracle: the Encryption row did not open"));
    await page.select('[role="dialog"] select[aria-label="Encryption"]', "disable");
    await page.waitForFunction(() => document.querySelector('[role="dialog"]')?.textContent?.includes("cross the network as plain text"), { timeout: 5_000 })
      .catch(() => errors.push("oracle: TCP did not warn that it is not encrypted"));
    if (!(await page.evaluate(() => document.querySelector("[data-q-auth-unavailable]")?.textContent?.includes("Oracle wallet")))) errors.push("oracle: wallet sign-in is not shown as unavailable");
    await page.evaluate(() => document.querySelector('[role="dialog"] button[aria-pressed][aria-label="Dev"]')?.click());
    await fill("Name", "Smoke Oracle");
    await shot("27-oracle-profile");
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.trim() === "Save")?.click());
    await page.waitForFunction(() => !document.querySelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]'), { timeout: 10_000 })
      .catch(async () => errors.push(`oracle: the profile did not save: ${await openDialogText()}`));
    const ora = await page.evaluate(() => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === "Smoke Oracle")));
    if (!ora) errors.push("oracle: the saved profile is not in profile.list");
    else {
      if (ora.engine !== "oracle" || ora.tlsMode !== "disable" || ora.databaseDefault !== "FREEPDB1" || ora.port !== 15210) errors.push(`oracle: the saved profile is not the one typed: ${JSON.stringify({ engine: ora.engine, tlsMode: ora.tlsMode, db: ora.databaseDefault, port: ora.port })}`);
      if (JSON.stringify(ora).includes(ORACLE_PW)) errors.push("oracle: the password reached the stored profile");
      await page.evaluate((id, pw) => window.__bench.useProd(id, pw), ora.id, ORACLE_PW);
      await sleep(1500);

      // A PL/SQL block with DBMS_OUTPUT and an ad-hoc bind, then a query: the parameter prompt, the grid and the message.
      await typeSql("BEGIN\n  DBMS_OUTPUT.PUT_LINE('smoke says ' || :who);\nEND;\n/\nSELECT 'ok' AS status, 42 AS answer FROM dual\n");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => document.querySelector('[role="dialog"]')?.textContent?.includes("Query parameters"), { timeout: 10_000 })
        .catch(async () => errors.push(`oracle: :who did not prompt for a value: ${await openDialogText()}`));
      if (!(await page.evaluate(() => document.querySelector('[role="dialog"]')?.textContent?.includes("bound as text (VARCHAR2)")))) errors.push("oracle: the parameter dialog does not say values bind as text");
      await page.evaluate(() => document.querySelector('[role="dialog"] input[aria-label="Value of :who"]')?.focus());
      await page.keyboard.type("oracle");
      await shot("27a-oracle-params");
      await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent === "Execute")?.click());
      await page.waitForFunction(() => /\b1 row\b/.test(document.body.innerText), { timeout: 30_000 })
        .catch(async () => errors.push(`oracle: the grid did not show the query's row: ${await messagesText()}`));
      await sleep(500);
      await shot("27b-oracle-results");
      await showMessages();
      await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("smoke says oracle"), { timeout: 10_000 })
        .catch(async () => errors.push(`oracle: the DBMS_OUTPUT line is not in Messages: ${(await messagesText()).slice(0, 300)}`));
      if (!(await page.evaluate(() => document.querySelector("[data-q-server-output]")?.textContent === "DBMS_OUTPUT on"))) errors.push("oracle: the Messages pane has no DBMS_OUTPUT toggle (on)");
      await shot("27c-oracle-messages");

      // A compile error: listed with its line and column; clicking it moves the editor there.
      await typeSql("CREATE OR REPLACE PROCEDURE q_smoke_bad AS\nBEGIN\n  x := 1;\nEND;\n/\n");
      await runAndShowMessages();
      await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("PLS-00201"), { timeout: 30_000 })
        .catch(async () => errors.push(`oracle: the compile error is not in Messages: ${(await messagesText()).slice(0, 300)}`));
      await page.evaluate(() => [...document.querySelectorAll("[data-q-messages] [data-q-entry]")].find((e) => e.textContent?.includes("PLS-00201"))?.click());
      await sleep(300);
      const pos = await page.evaluate(() => window.__bench.editorPosition?.());
      if (pos && (pos.lineNumber !== 3 || pos.column !== 3)) errors.push(`oracle: the compile error moved the editor to ${JSON.stringify(pos)}, not line 3, column 3`);
      await shot("27d-oracle-compile-error");

      // Cancel a sleeping block (ODP.NET's break: measured 4.5–5.9 s for DBMS_SESSION.SLEEP), then the session runs again.
      await typeSql("BEGIN\n  DBMS_SESSION.SLEEP(30);\nEND;\n");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 10_000 })
        .catch(() => errors.push("oracle: the sleep did not start running"));
      await sleep(1500);
      const t0 = Date.now();
      await page.evaluate(() => document.querySelector('button[aria-label="Cancel the running query"]')?.click());
      await showMessages();
      const cancelled = await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("Cancelled by user"), { timeout: 20_000 }).then(() => true, () => false);
      if (!cancelled) errors.push(`oracle: Cancel did not end the sleep: ${(await messagesText()).slice(-300)}`);
      else console.log(`  oracle cancel → cancelled in ${Date.now() - t0} ms`);
      await shot("27e-oracle-cancelled");
      // The same session runs the next statement (a table the explorer then lists; IF NOT EXISTS keeps reruns quiet).
      await typeSql("CREATE TABLE IF NOT EXISTS smoke_ora_t (id NUMBER(10) PRIMARY KEY, name VARCHAR2(40))");
      await runAndShowMessages();
      if (!/Completed/.test(await messagesText())) errors.push(`oracle: the session did not run the next statement after Cancel: ${(await messagesText()).slice(-300)}`);

      // The explorer: the service's database row opens to its categories, and Tables lists the new table.
      const clickRow = (label) => page.evaluate((l) => {
        const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith(l));
        r?.click();
        return !!r;
      }, label);
      const rows = () => page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].map((x) => x.getAttribute("aria-label")).join(" | ").slice(0, 400));
      await sleep(2500); // the DDL's metadata refresh
      if (!(await clickRow("Database FREEPDB1"))) errors.push(`oracle: the explorer has no FREEPDB1 row: ${await rows()}`);
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Tables,")), { timeout: 15_000 })
        .catch(async () => errors.push(`oracle: FREEPDB1 did not list its categories: ${await rows()}`));
      await clickRow("Tables,");
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.includes("SMOKE_ORA_T")), { timeout: 15_000 })
        .catch(async () => errors.push(`oracle: Tables does not list SMOKE_ORA_T: ${await rows()}`));
      await shot("27f-oracle-explorer");

      // D4 S10: grid edit — a PL/SQL block fills the table (the current schema is read again after it), the SELECT's
      // result is editable by its primary key, one cell is changed and applied, and the server holds the new value.
      console.log("[step] Oracle grid edit and import");
      await typeSql("BEGIN DELETE FROM smoke_ora_t; INSERT INTO smoke_ora_t VALUES (1, 'one'); INSERT INTO smoke_ora_t VALUES (2, 'two'); COMMIT; END;");
      await runAndShowMessages();
      await typeSql("SELECT id, name FROM smoke_ora_t ORDER BY id");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => /\b2 rows\b/.test(document.body.innerText), { timeout: 20_000 })
        .catch(async () => errors.push(`oracle: the grid did not show 2 rows: ${(await messagesText()).slice(0, 300)}`));
      await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 })
        .catch(async () => errors.push(`oracle: the grid Edit button did not appear (the result should be editable): ${await page.evaluate(() => document.querySelector("[data-q-edit-toggle]")?.getAttribute("title") ?? "no toggle")}`));
      await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
      await page.waitForFunction(() => document.body.innerText.includes("Type or double-click to edit"), { timeout: 5_000 }).catch(() => errors.push("oracle: grid edit bar did not appear"));
      await sleep(500);
      const oraGrid = await page.evaluate(() => {
        const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
        return c ? { x: c.left, y: c.top } : null;
      });
      if (oraGrid) {
        const at = await cursorToColumn(page, oraGrid, "NAME"); // NAME of the first row
        if (at) errors.push(`oracle: ${at}`);
        await page.keyboard.press("Enter");
        await page.waitForFunction(() => document.activeElement?.tagName === "TEXTAREA" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
          .catch(() => errors.push("oracle: grid cell editor did not open"));
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type("uno");
        await sleep(200);
        await page.keyboard.press("Enter");
        await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).catch(() => errors.push("oracle: grid edit was not staged"));
        await shot("27g-oracle-staged");
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply")?.click());
        await sleep(500);
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply changes")?.click());
        let applied = "";
        for (let i = 0; i < 50 && (applied = oracleNow("SELECT name FROM smoke_ora_t WHERE id = 1")) !== "uno"; i++) await sleep(200);
        if (applied !== "uno") errors.push(`oracle: the applied edit did not reach the server (NAME = ${applied}): ${await openDialogText()}`);
        await shot("27h-oracle-applied");
      } else errors.push("oracle: editable grid canvas not found");
      await closeDialogs();

      // D4 S10: import — the wizard profiles the file, creates its table (named after the file, in the login's schema) and loads it.
      mkdirSync(path.join(out, "oracle"), { recursive: true });
      const oraCsv = path.join(out, "oracle", "smoke_import_ora.csv");
      writeFileSync(oraCsv, "id,name,amount,born\n1,Alpha,1.50,2026-10-21\n2,Beta,2.25,2026-10-22\n3,Gamma,,\n");
      await typeSql('DROP TABLE IF EXISTS "smoke_import_ora" PURGE');
      await runAndShowMessages();
      // The DROP's metadata refresh, which the wizard's new-table check reads (a table left by an earlier run must be gone).
      if (!(await oracleSnapshotHas(ora.id, "smoke_import_ora", false))) errors.push("oracle: smoke_import_ora never left the snapshot after its DROP");
      await page.keyboard.down("Control"); await page.keyboard.down("Alt"); await page.keyboard.press("I"); await page.keyboard.up("Alt"); await page.keyboard.up("Control");
      await page.waitForFunction(() => [...document.querySelectorAll("button")].some((b) => b.textContent === "Choose file…"), { timeout: 10_000 }).catch(() => errors.push("oracle: import wizard did not open"));
      const [oraChooser] = await Promise.all([
        page.waitForFileChooser({ timeout: 10_000 }),
        page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Choose file…")?.click()),
      ]).catch((e) => { errors.push(`oracle: import file chooser: ${e.message}`); return []; });
      if (oraChooser) {
        await oraChooser.accept([oraCsv]);
        await page.waitForFunction(() => document.body.innerText.includes("3 rows · 4 columns"), { timeout: 15_000 }).catch(() => errors.push("oracle: import inspect did not finish"));
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Next: target"))?.click());
        await page.waitForFunction(() => [...document.querySelectorAll("textarea")].some((t) => t.value.includes("CREATE TABLE")), { timeout: 10_000 })
          .catch(async () => errors.push(`oracle: import target step did not open: ${await openDialogText()}`));
        await shot("27i-oracle-import-target");
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Create table and import"))?.click());
        const imported = await page.waitForFunction(() => document.body.innerText.includes("Imported 3 rows"), { timeout: 30_000 }).then(() => true, () => false);
        await shot("27j-oracle-import-done");
        const count = oracleNow('SELECT COUNT(*) FROM "smoke_import_ora"');
        if (!imported) errors.push(`oracle: import did not complete: ${await openDialogText()}`);
        else if (count !== "3") errors.push(`oracle: the imported table holds ${count} rows, not 3`);
      }
      await closeDialogs();

      // D4 S11: find usages and the rename preview on an Oracle column (OracleReferenceFinder), schema compare of the
      // login's schema with itself and its migration script, and a data compare of a query against the table it reads.
      console.log("[step] Oracle find usages, rename, schema and data compare");
      await typeSql("CREATE OR REPLACE VIEW smoke_ora_v AS SELECT id, name FROM smoke_ora_t");
      await runAndShowMessages();
      // The DDL's metadata refresh (D4 S13: on a busy fixture it landed ~4 s after the DDL, past the fixed 2 s this step
      // waited, and find usages then searched a snapshot without the view).
      if (!(await oracleSnapshotHas(ora.id, "SMOKE_ORA_V", true))) errors.push("oracle: SMOKE_ORA_V never reached the snapshot after its CREATE VIEW");
      await typeSql("SELECT t.name FROM smoke_ora_t t");
      await page.keyboard.press("Escape");
      await page.keyboard.press("Home");
      for (let i = 0; i < 10; i++) await page.keyboard.press("ArrowRight");
      await page.keyboard.down("Shift"); await page.keyboard.press("F12"); await page.keyboard.up("Shift");
      await page.waitForFunction(() => (document.querySelector("[data-q-usages]")?.textContent ?? "").includes("Usages of column") && document.querySelectorAll("[data-q-usage-hit]").length > 0, { timeout: 30_000 })
        .catch(async () => errors.push(`oracle: find usages did not list the column's usages: ${(await page.evaluate(() => document.querySelector("[data-q-usages]")?.textContent ?? "no panel")).slice(0, 300)}`));
      if (!(await page.evaluate(() => (document.querySelector("[data-q-usages]")?.textContent ?? "").includes("SMOKE_ORA_V")))) errors.push("oracle: find usages did not find the view reading the column");
      await sleep(400);
      await shot("27k-oracle-usages");
      await page.click(".monaco-editor .view-lines");
      await page.keyboard.press("Home");
      for (let i = 0; i < 10; i++) await page.keyboard.press("ArrowRight");
      await page.keyboard.press("F2");
      await page.waitForSelector('input[aria-label="New name"]', { timeout: 10_000 }).catch(() => errors.push("oracle: rename dialog did not open"));
      if (await page.$('input[aria-label="New name"]')) {
        await page.keyboard.type("label");
        await page.waitForFunction(() => (document.querySelector("[data-q-rename-objects]")?.textContent ?? "").length > 0, { timeout: 30_000 })
          .catch(async () => errors.push(`oracle: rename preview did not appear: ${await openDialogText()}`));
        await sleep(500);
        // The preview lists the view that reads the column, rewritten (the script itself opens in a query tab).
        if (!(await page.evaluate(() => document.querySelector("[data-q-rename-objects]")?.textContent?.includes("SMOKE_ORA_V")))) errors.push("oracle: the rename preview does not list the view reading the column");
        if (!(await page.evaluate(() => document.querySelector('[role="dialog"]')?.textContent?.includes("commits DDL as it goes")))) errors.push("oracle: the rename dialog does not say Oracle commits DDL as it goes");
        await shot("27l-oracle-rename");
        await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent === "Cancel")?.click());
        await sleep(300);
      }

      await page.click(".monaco-editor .view-lines");
      await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("D"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
      await page.waitForSelector('select[aria-label="Target connection"]', { timeout: 10_000 }).catch(() => errors.push("oracle: schema compare tab did not open"));
      const oraSource = await page.evaluate(() => document.querySelector('select[aria-label="Source connection"]')?.value);
      if (oraSource) {
        await page.select('select[aria-label="Target connection"]', oraSource);
        await page.waitForFunction(() => [...(document.querySelector('select[aria-label="Target database"]')?.options ?? [])].some((o) => o.value === "FREEPDB1"), { timeout: 10_000 })
          .catch(() => errors.push("oracle: schema compare target databases did not load"));
        await page.select('select[aria-label="Target database"]', "FREEPDB1");
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
        // The login's schema compared with itself: every object identical (hidden by default), nothing different, and
        // what Oracle compare leaves out named in the notes. Migration scripts are covered by the integration round trip.
        await page.waitForFunction(() => /Hide identical \(([1-9]\d*)\)/.test(document.body.innerText), { timeout: 120_000 })
          .catch(async () => errors.push(`oracle: schema compare found no identical objects: ${(await page.evaluate(() => document.body.innerText)).slice(0, 300)}`));
        if (!(await page.evaluate(() => /Different 0\b/.test(document.body.innerText)))) errors.push("oracle: the schema differs from itself");
        if (!(await page.evaluate(() => document.body.innerText.includes("Not compared:")))) errors.push("oracle: schema compare does not list what it leaves out");
        await page.evaluate(() => [...document.querySelectorAll("label")].find((l) => l.textContent?.trim().startsWith("Hide identical"))?.querySelector("input")?.click());
        await page.waitForFunction(() => document.querySelectorAll("[data-q-compare-item]").length > 0, { timeout: 10_000 })
          .catch(() => errors.push("oracle: schema compare listed no items with identical ones shown"));
        await sleep(600);
        await shot("27m-oracle-schema-compare");
      } else errors.push("oracle: schema compare source was not prefilled from the tab");
      await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
      await sleep(400);

      await page.click(".monaco-editor .view-lines");
      await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
      await sleep(300);
      await page.keyboard.type("Data compare");
      await sleep(300);
      await page.keyboard.press("Enter");
      await page.waitForSelector('select[aria-label="Source kind"]', { timeout: 10_000 }).catch(() => errors.push("oracle: data compare tab did not open"));
      if (await page.$('select[aria-label="Source kind"]')) {
        await page.select('select[aria-label="Source kind"]', "query");
        await page.waitForSelector('textarea[aria-label="Source query"]', { timeout: 5_000 });
        await page.type('textarea[aria-label="Source query"]', "SELECT id, CASE WHEN MOD(id, 2) = 0 THEN name || '!' ELSE name END AS name FROM smoke_ora_t");
        await page.type('input[aria-label="Key columns"]', "ID");
        await page.type('input[aria-label="Target table"]', "QUERITHM_APP.SMOKE_ORA_T");
        await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
        await page.waitForFunction(() => /\d+ ms\b/.test(document.querySelector("[data-q-data-progress]")?.textContent ?? ""), { timeout: 60_000 })
          .catch(async () => errors.push(`oracle: data compare did not finish: ${(await page.evaluate(() => document.body.innerText)).slice(0, 400)}`));
        await sleep(600);
        const oraDifferent = await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Different"))?.textContent ?? "");
        if (!/Different [1-9]/.test(oraDifferent)) errors.push(`oracle: data compare found no difference: ${oraDifferent}`);
        await shot("27n-oracle-data-compare");
      }
      await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
      await sleep(400);
      await closeDialogs();

      // D4 S12: the activity monitor on the least-privileged app user (no V$ view): the tab opens and says, from the
      // sidecar, which grant the monitor needs instead of an empty list. The granted levels are OracleMonitorTests'.
      console.log("[step] Oracle activity monitor (no V$SESSION grant)");
      await page.evaluate((id) => window.__bench.openMonitor(id), ora.id);
      await page.waitForFunction(() => document.body.innerText.includes("V_$SESSION"), { timeout: 30_000 })
        .catch(async () => errors.push(`oracle: the activity monitor did not say which grant it needs: ${(await page.evaluate(() => document.body.innerText)).slice(0, 400)}`));
      await shot("27o-oracle-monitor-grant");
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.getAttribute("aria-label")?.startsWith("Close Activity"))?.click());
      await sleep(400);
    }
  } else if (clickhouseOnly) {
    // Phase D5 (--clickhouse): a default build, on the ClickHouse fixture (docker compose
    // --profile clickhouse up -d --wait clickhouse) alone: the picker offers ClickHouse → a profile made in the dialog (plain
    // HTTP, the warned downgrade) → a query with unsigned and nested values → a SET refused with its reason → Cancel of a
    // long aggregation (stopped on the server by its query id) → the session runs the next statement → the explorer.
    console.log("[step] ClickHouse profile, values, refusal, cancel");
    const editorText = (sql) => page.evaluate((s) => window.__bench.setEditorText?.(s), sql);
    const typeSql = async (sql) => {
      await page.click(".monaco-editor .view-lines");
      if (!(await editorText(sql))) {
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type(sql);
        await page.keyboard.press("Escape");
      }
    };
    const messagesText = () => page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent ?? "(no Messages pane)");
    const showMessages = () => page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.click());
    const runAndShowMessages = async (timeout = 30_000) => {
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 5_000 }).catch(() => {});
      await page.waitForFunction(() => !document.querySelector('button[aria-label="Cancel the running query"]'), { timeout }).catch(() => errors.push("clickhouse: a run did not end"));
      await showMessages();
      await page.waitForSelector("[data-q-messages]", { timeout: 5_000 }).catch(() => {});
    };
    await closeDialogs();
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
      .catch(() => errors.push("clickhouse: command palette did not open"));
    await page.keyboard.type("New connection profile");
    await sleep(300);
    await page.keyboard.press("Enter");
    await page.waitForSelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]', { timeout: 10_000 }).catch(() => errors.push("clickhouse: the profile editor did not open"));
    await sleep(800); // system.engines answers: the picker then offers the exposed engines
    await page.click('[role="dialog"] button[role="combobox"][aria-label="Server type"]');
    const offered = await page.waitForFunction(() => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith("ClickHouse")), { timeout: 5_000 }).then(() => true, () => false);
    if (!offered) errors.push(`clickhouse: the picker does not offer ClickHouse in a default build: ${await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].map((o) => o.textContent?.trim()).join(", "))}`);
    await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].find((o) => o.textContent?.trim().startsWith("ClickHouse"))?.click());
    await page.waitForFunction(() => [...document.querySelectorAll('[role="dialog"] label')].some((l) => l.textContent?.trim() === "Database"), { timeout: 5_000 })
      .catch(() => errors.push("clickhouse: the Database field did not appear"));
    const fill = (label, value) => page.evaluate((l, v) => {
      const el = [...document.querySelectorAll('[role="dialog"] label')].find((x) => x.textContent?.trim() === l);
      const input = el?.htmlFor ? document.getElementById(el.htmlFor) : null;
      if (!input) return false;
      input.focus();
      input.select?.();
      return true;
    }, label, value).then(async (ok) => { if (ok) await page.keyboard.type(value); else errors.push(`clickhouse: no "${label}" field`); });
    await fill("Host", "127.0.0.1");
    await fill("Port", "18123");
    await fill("Database", "querithm");
    await fill("User name", "querithm");
    await fill("Password", CLICKHOUSE_PW);
    // HTTPS with the certificate checked is the default; the fixture's HTTP port needs the explicit, warned downgrade.
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.startsWith("Encryption"))?.click());
    await page.waitForSelector('[role="dialog"] select[aria-label="Encryption"]', { timeout: 5_000 }).catch(() => errors.push("clickhouse: the Encryption row did not open"));
    const defaultTls = await page.evaluate(() => document.querySelector('[role="dialog"] select[aria-label="Encryption"]')?.value);
    if (defaultTls !== "default") errors.push(`clickhouse: a new profile does not start with Verify full (got ${defaultTls})`);
    await page.select('[role="dialog"] select[aria-label="Encryption"]', "disable");
    await page.waitForFunction(() => document.querySelector('[role="dialog"]')?.textContent?.includes("cross the network as plain text"), { timeout: 5_000 })
      .catch(() => errors.push("clickhouse: HTTP did not warn that it is not encrypted"));
    await page.evaluate(() => document.querySelector('[role="dialog"] button[aria-pressed][aria-label="Dev"]')?.click());
    await fill("Name", "Smoke ClickHouse");
    await shot("28-clickhouse-profile");
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.trim() === "Save")?.click());
    await page.waitForFunction(() => !document.querySelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]'), { timeout: 10_000 })
      .catch(async () => errors.push(`clickhouse: the profile did not save: ${await openDialogText()}`));
    const ch = await page.evaluate(() => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === "Smoke ClickHouse")));
    if (!ch) errors.push("clickhouse: the saved profile is not in profile.list");
    else {
      if (ch.engine !== "clickHouse" || ch.tlsMode !== "disable" || ch.databaseDefault !== "querithm" || ch.port !== 18123) errors.push(`clickhouse: the saved profile is not the one typed: ${JSON.stringify({ engine: ch.engine, tlsMode: ch.tlsMode, db: ch.databaseDefault, port: ch.port })}`);
      if (JSON.stringify(ch).includes(CLICKHOUSE_PW)) errors.push("clickhouse: the password reached the stored profile");
      await page.evaluate((id, pw) => window.__bench.useProd(id, pw), ch.id, CLICKHOUSE_PW);
      await sleep(1500);

      // Unsigned, nested and decimal values in the grid.
      await typeSql("SELECT toUInt64(18446744073709551615) AS u64, [1, NULL, 3] AS arr, map('k', 1) AS mp, toDecimal128('1.5', 10) AS d, 'ok' AS status");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => /\b1 row\b/.test(document.body.innerText), { timeout: 30_000 })
        .catch(async () => errors.push(`clickhouse: the grid did not show the query's row: ${await messagesText()}`));
      await sleep(500);
      await shot("28a-clickhouse-results");

      // A SET is refused before anything runs, with the reason (HTTP keeps no session).
      await typeSql("SET max_threads = 1");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => document.body.innerText.includes("keeps no session"), { timeout: 10_000 })
        .catch(async () => errors.push(`clickhouse: the SET refusal did not show its reason: ${(await messagesText()).slice(0, 300)} ${await openDialogText()}`));
      await shot("28b-clickhouse-refused");
      await closeDialogs();

      // Cancel a long aggregation: the read ends at once and the server stops the query by its id.
      await typeSql("SELECT sum(cityHash64(number)) FROM numbers(100000000000)");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector('button[aria-label="Cancel the running query"]'), { timeout: 10_000 })
        .catch(() => errors.push("clickhouse: the aggregation did not start running"));
      await sleep(1500);
      const t0 = Date.now();
      await page.evaluate(() => document.querySelector('button[aria-label="Cancel the running query"]')?.click());
      await showMessages();
      const cancelled = await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("Cancelled by user"), { timeout: 20_000 }).then(() => true, () => false);
      if (!cancelled) errors.push(`clickhouse: Cancel did not end the aggregation: ${(await messagesText()).slice(-300)}`);
      else console.log(`  clickhouse cancel → cancelled in ${Date.now() - t0} ms`);
      await shot("28c-clickhouse-cancelled");

      // The session runs the next statement (a table the explorer then lists).
      await typeSql("CREATE TABLE IF NOT EXISTS querithm.smoke_ch_t (id UInt64, name String) ENGINE = MergeTree ORDER BY id");
      await runAndShowMessages();
      if (!/Completed/.test(await messagesText())) errors.push(`clickhouse: the session did not run the next statement after Cancel: ${(await messagesText()).slice(-300)}`);
      const clickRow = (label) => page.evaluate((l) => {
        const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith(l));
        r?.click();
        return !!r;
      }, label);
      const rows = () => page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].map((x) => x.getAttribute("aria-label")).join(" | ").slice(0, 400));
      await sleep(2500); // the DDL's metadata refresh
      if (!(await clickRow("Database querithm"))) errors.push(`clickhouse: the explorer has no querithm row: ${await rows()}`);
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Tables,")), { timeout: 15_000 })
        .catch(async () => errors.push(`clickhouse: querithm did not list its categories: ${await rows()}`));
      await clickRow("Tables,");
      await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.includes("smoke_ch_t")), { timeout: 15_000 })
        .catch(async () => errors.push(`clickhouse: Tables does not list smoke_ch_t: ${await rows()}`));
      await shot("28d-clickhouse-explorer");
    }
  } else if (cassandraOnly) {
    await cassandraSmoke({ page, errors, shot, closeDialogs, openDialogText, clickButton, dir: dataDir });
  } else {
  // (Not re-indented: the full run below is unchanged.)
  // Settings (redesign 2026-10-30): every page is audited in both themes and at 960×560; About shows the version the
  // shell reports (the bridge reads it from tauri.conf.json) and the credit; search finds a setting.
  await clickButton("Settings");
  await page.waitForSelector('[role="dialog"] [role="tablist"]', { timeout: 5_000 }).catch(() => errors.push("Settings did not open"));
  for (const [i, name] of ["Appearance", "Editor", "Formatting", "Query execution", "Tabs & recovery", "Object Explorer", "Keyboard shortcuts", "About"].entries()) {
    // Scoped to the dialog: editor and result tabs are tabs too.
    await page.evaluate((n) => [...document.querySelectorAll('[role="dialog"] [role="tab"]')].find((t) => t.textContent?.trim() === n)?.click(), name);
    await sleep(250);
    if (!(await page.evaluate((n) => document.querySelector('[role="dialog"] [role="tab"][aria-selected="true"]')?.textContent?.trim() === n, name))) errors.push(`Settings page ${name} did not open`);
    NARROW.add(`01s${i}-settings`);
    await shot(`01s${i}-settings`);
  }
  {
    const shown = await page.evaluate(() => document.querySelector("[data-about-version]")?.textContent ?? "");
    if (shown !== `Version ${appVersion}`) errors.push(`About shows "${shown}", expected "Version ${appVersion}"`);
    if (!(await page.evaluate(() => document.body.innerText.includes("Made by Taosif")))) errors.push("About does not show the credit");
  }
  await page.waitForFunction(() => document.body.innerText.includes("Check for updates automatically"), { timeout: 5_000 }).catch(() => errors.push("update setting missing"));
  await clickButton("Check for updates");
  await page.waitForSelector('button[aria-label="Update to Querithm 9.9.9"]', { timeout: 5_000 }).catch(() => errors.push("Update button did not appear"));
  if (!(await page.evaluate(() => document.querySelector('button[aria-label="Settings"]')?.nextElementSibling?.getAttribute("aria-label") === "Update to Querithm 9.9.9")))
    errors.push("Update button is not right of Settings");
  {
    await page.focus('input[aria-label="Search settings"]');
    await page.keyboard.type("font");
    await sleep(300);
    if (!(await page.evaluate(() => !!document.querySelector('[role="region"] input[aria-label="Font size"], [role="region"] #setting-editorFontSize'))))
      errors.push("Settings search did not find Font size");
    await page.keyboard.press("Escape"); // clears the search, keeps the dialog
    if (!(await page.evaluate(() => !!document.querySelector('[role="dialog"] [role="tablist"]')))) errors.push("Escape in the settings search closed the dialog");
  }
  // Fonts (ARCHITECTURE §12 "Fonts"): Appearance → Readability → Large reaches the editor (15 px); a typed font that is
  // not installed is reported; Reset fonts puts the defaults back so the rest of the run sees the usual sizes. The grid's
  // rows under Large are checked later, with a result on screen ("Fonts on a result grid").
  {
    console.log("[step] Settings fonts: Large, missing font, reset");
    await openAppearance();
    await page.evaluate(() => document.querySelector('#setting-readability input[value="large"]')?.click());
    await sleep(200);
    if (!(await page.evaluate(() => document.querySelector('#setting-readability input[value="large"]')?.checked))) errors.push("fonts: Readability Large was not chosen");
    await shot("01f-settings-fonts-large");
    await clickButton("Done");
    await sleep(400);
    const editorPx = await page.evaluate(() => {
      const v = document.querySelector(".monaco-editor .view-lines");
      return v ? getComputedStyle(v).fontSize : null;
    });
    if (editorPx === null) console.log("[skip] fonts: no editor open to measure");
    else if (editorPx !== "15px") errors.push(`fonts: Large left the editor at ${editorPx}, expected 15px`);
    await openAppearance();
    await page.focus("#setting-editorFontFamily");
    await page.keyboard.press("End");
    await page.keyboard.press("Enter");
    await page.waitForSelector("#setting-editorFontFamily-custom", { timeout: 5_000 }).catch(() => errors.push("fonts: Other installed font… showed no name field"));
    await page.focus("#setting-editorFontFamily-custom");
    await page.keyboard.type("NoSuchFont123");
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => document.body.innerText.includes("NoSuchFont123 isn't installed on this computer. Querithm is using Cascadia Mono."), { timeout: 5_000 })
      .catch(() => errors.push("fonts: a font that is not installed gave no warning"));
    if (!(await page.evaluate(() => [...document.querySelectorAll("button")].some((b) => b.textContent?.trim() === "Use Cascadia Mono")))) errors.push("fonts: the missing-font warning has no Use Cascadia Mono button");
    await shot("01g-settings-fonts-missing");
    await clickButton("Reset fonts to defaults");
    await sleep(150);
    await clickButton("Reset");
    await sleep(300);
    if (await page.evaluate(() => document.body.innerText.includes("NoSuchFont123 isn't installed"))) errors.push("fonts: Reset fonts left the missing font");
    if (!(await page.evaluate(() => document.querySelector('#setting-readability input[value="comfortable"]')?.checked))) errors.push("fonts: Reset fonts did not bring Comfortable back");
  }
  await clickButton("Done");
  await clickButton("Update to Querithm 9.9.9");
  await page.waitForFunction(() => document.body.innerText.toLowerCase().includes("querithm 9.9.9 is available"), { timeout: 5_000 }).catch(() => errors.push("update dialog did not open"));
  if (await page.evaluate(() => !document.body.innerText.includes("<b>not html</b>"))) errors.push("release notes were not shown as plain text");
  await shot("01a-update-dialog");
  await clickButton("Update & Restart");
  await page.waitForFunction(() => document.querySelector('[role="alert"]')?.textContent?.includes("administrator prompt was cancelled"), { timeout: 10_000 })
    .catch(() => errors.push("failed update install was not reported"));
  if (await page.evaluate(() => !localStorage.getItem("querithm.workspace"))) errors.push("tabs were not saved before the update install");
  await shot("01b-update-failed");
  await clickButton("Later");
  if (await page.evaluate(() => !document.querySelector('button[aria-label="Update to Querithm 9.9.9"]'))) errors.push("Update button vanished after a failed install");
  // Many result sets (chips overflow S4, ARCHITECTURE §12): with the run shown
  // in Tabs, at 1440 × 900 and 1280 × 800: End on the chips selects the last set and shows its chip inside the strip; a
  // pick from "≡ N" selects set 1 and shows it; Export and the layout switch stay inside their row; a row shared by the
  // chips and the tools has every chip in view (else the chips take a row of their own); the error pin shows exactly
  // while an error chip is out of view (strip scrolled to its start) and takes you to it. Returns whether the pin was
  // seen. `shotName`: a screenshot (and the 960 × 560 audit, NARROW) with its row popups audited, at 1440 × 900.
  const checkManyChips = async (tag, { last = "s9", shotName } = {}) => {
    let pinSeen = false;
    const vp = page.viewport();
    try {
      for (const [w, h] of [[1440, 900], [1280, 800]]) {
        const at = `${tag} at ${w}×${h}`;
        await page.setViewport({ width: w, height: h });
        await sleep(600);
        const chipKeys = await page.evaluate(() => [...document.querySelectorAll("[data-q-results] [role=tablist] [data-q-chip]")].map((c) => c.getAttribute("data-q-chip")));
        if (chipKeys.at(-1) !== last) {
          errors.push(`${at}: the ledger does not end with ${last}: ${chipKeys.join(" ")}`);
          continue;
        }
        // Chip `key` entirely inside the strip's box, and selected.
        const shown = (key) => page.evaluate((k) => {
          const c = document.querySelector(`[data-q-results] [data-q-chip="${k}"]`);
          const s = c?.closest(".q-ledger-scroller");
          if (!c || !s) return { selected: false, inView: false };
          const a = c.getBoundingClientRect(), b = s.getBoundingClientRect();
          return { selected: c.getAttribute("aria-selected") === "true", inView: a.left >= b.left - 1 && a.right <= b.right + 1 && a.width > 0 };
        }, key);
        await page.evaluate(() => document.querySelector("[data-q-results] [role=tablist] [aria-selected=true]")?.focus());
        await page.keyboard.press("End");
        await sleep(300);
        const end = await shown(last);
        if (!end.selected || !end.inView) errors.push(`${at}: End on the chips did not select and show the last chip (${JSON.stringify(end)})`);
        const layout = await page.evaluate(() => {
          const root = document.querySelector("[data-q-results]");
          const rows = [...root.querySelectorAll("[data-q-panel-row]")].map((r) => r.getAttribute("data-q-panel-row"));
          const inRow = (el) => {
            const row = el?.closest("[data-q-panel-row]");
            if (!el || !row) return false;
            const a = el.getBoundingClientRect(), b = row.getBoundingClientRect();
            return a.width > 0 && a.left >= b.left - 1 && a.right <= b.right + 1;
          };
          const exportButton = [...root.querySelectorAll("[data-q-panel-row] button[aria-haspopup=menu]")].find((x) => (x.getAttribute("aria-label") ?? x.textContent?.trim()) === "Export");
          const layoutSwitch = root.querySelector('[data-q-panel-row] [role=group][aria-label="Lay out the result sets"]');
          return { rows, exportInRow: inRow(exportButton), switchInRow: inRow(layoutSwitch), list: root.querySelector("[data-q-ledger-list]")?.getAttribute("aria-label") ?? "" };
        });
        if (!layout.exportInRow || !layout.switchInRow) errors.push(`${at}: Export or the layout switch is not inside its row (${JSON.stringify(layout)})`);
        if (layout.rows.join("+") === "both" && !layout.list.startsWith("All ")) errors.push(`${at}: the chips share the tools' row with chips out of view (${layout.list})`);
        console.log(`  ${at}: rows ${layout.rows.join(" + ")}; ≡ "${layout.list}"`);
        // "≡ N" → set 1.
        await page.evaluate(() => document.querySelector("[data-q-results] [data-q-ledger-list]")?.click());
        const listed = await page.waitForFunction(() => document.querySelectorAll('[role="menu"] [role="menuitemradio"]').length > 0, { timeout: 3_000 }).then(() => true, () => false);
        if (!listed) errors.push(`${at}: ≡ did not open the list of result sets`);
        else {
          // It opens on the set that is shown (the last one, chosen with End above), not on the first line.
          const on = await page.evaluate(() => { const a = document.activeElement; return { checked: a?.getAttribute("aria-checked"), text: a?.textContent?.slice(0, 40) }; });
          if (on.checked !== "true") errors.push(`${at}: the list of result sets did not open on the chosen one (${JSON.stringify(on)})`);
          await page.evaluate(() => document.querySelector('[role="menu"] [role="menuitemradio"]')?.click());
          await sleep(300);
          const first = await shown("s0");
          if (!first.selected || !first.inView) errors.push(`${at}: picking set 1 from the list did not select and show it (${JSON.stringify(first)})`);
        }
        // The error pin: the strip at its start; shown exactly while an error chip is out of view.
        await page.evaluate(() => {
          const s = document.querySelector("[data-q-results] .q-ledger-scroller");
          if (s) s.scrollLeft = 0;
        });
        await sleep(300);
        const pin = await page.evaluate(() => {
          const s = document.querySelector("[data-q-results] .q-ledger-scroller");
          const b = s?.getBoundingClientRect();
          const errs = [...(s?.querySelectorAll("[data-q-chip^='e']") ?? [])].map((c) => {
            const a = c.getBoundingClientRect();
            return { key: c.getAttribute("data-q-chip"), out: !(a.left >= b.left - 1 && a.right <= b.right + 1) };
          });
          return { errs, pin: !!document.querySelector("[data-q-results] [data-q-ledger-err]") };
        });
        const firstOut = pin.errs.find((e) => e.out);
        if (pin.pin !== !!firstOut) errors.push(`${at}: the error pin is ${pin.pin ? "shown" : "missing"} with ${firstOut ? "an error chip out of view" : "every error chip in view"} (${JSON.stringify(pin.errs)})`);
        if (pin.pin && firstOut) {
          pinSeen = true;
          await page.evaluate(() => document.querySelector("[data-q-results] [data-q-ledger-err]")?.click());
          await sleep(300);
          const err = await shown(firstOut.key);
          if (!err.selected || !err.inView) errors.push(`${at}: the error pin did not select and show ${firstOut.key} (${JSON.stringify(err)})`);
        }
        if (shotName && w === 1440) {
          await shot(shotName);
          await auditRowPopups(shotName);
        }
      }
    } finally {
      await page.setViewport(vp);
      await sleep(400);
    }
    return pinSeen;
  };
  // A synthetic run of 20 result sets with an error after the 9th, more than any of the two windows has room for (no
  // database: runs before the fixture steps, in every default run); the same checks on 10 real SELECTs run on SQLite in
  // the file engine step.
  {
    console.log("[step] Many result sets: the chip strip, ≡ N, the error pin and the wide row (synthetic run)");
    NARROW.add("03b-results-ten");
    await closeDialogs();
    try {
      const exId = await page.evaluate(() => window.__bench.manyResultSets(20, 9));
      const arrived = await page.waitForFunction(() => !!document.querySelector('[data-q-results] [data-q-chip="s19"]'), { timeout: 10_000 }).then(() => true, () => false);
      if (!arrived) errors.push(`many result sets: the synthetic run ${exId} did not show its 20th chip`);
      else if (!(await checkManyChips("many result sets", { last: "s19", shotName: "03b-results-ten" }))) errors.push("many result sets: the error pin never showed (the error chip after set 9 was in view at 1440 and 1280 px)");
      console.log("[step] Right-click: the grid's menus, and never the browser's");
      // The checks above end on the error chip, which shows no grid.
      await page.evaluate(() => document.querySelector('[data-q-results] [data-q-chip="s0"]')?.click());
      await sleep(400);
      if (arrived) await contextMenuSmoke(page, errors, shot);
    } catch (e) {
      errors.push(`many result sets: ${e.message}`);
    } finally {
      // The tab as it was, so the fixture steps that follow start from an empty query tab.
      await page.evaluate(() => window.__bench.manyResultSetsDone()).catch(() => {});
      await sleep(300);
    }
  }
  // Two-row top bar plan S1: row 2's order in today's single bar (Format and Comment left of the connection, never beside
  // Run; the row limit beside Run; the transaction last), and the row limit set from its toolbar button: the Settings row
  // is gone, Settings search and the palette's "Row limit…" lead to the button's menu.
  {
    console.log("[step] top bar: row 2 order and the row limit button");
    const want = ["New query", "Format document", "Toggle line comment", "Run", "Row limit:", "Plan:", "Begin transaction"];
    const order = await page.evaluate((want) => {
      const names = [...(document.querySelector('[role="toolbar"][aria-label="Query"]')?.querySelectorAll("button") ?? [])].map((b) => b.getAttribute("aria-label") ?? "");
      return { at: want.map((p) => names.findIndex((n) => n.startsWith(p))), names, inApp: !!document.querySelector('[role="toolbar"][aria-label="App"] [aria-label^="Toggle line comment"]') };
    }, want);
    if (order.at.some((i, k) => i < 0 || (k > 0 && i <= order.at[k - 1]))) errors.push(`top bar: row 2 order is not ${want.join(" · ")}: ${JSON.stringify(order.names)}`);
    if (order.inApp) errors.push("top bar: Comment is still in the App toolbar");
    const face = () => page.evaluate(() => document.querySelector("[data-q-row-limit]")?.textContent?.trim() ?? null);
    const menuOpen = () => page.waitForSelector('[role="menu"][aria-label="Rows read per result set"]', { timeout: 5_000 }).then(() => true, () => false);
    const pick = (prefix) => page.evaluate((p) => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((i) => i.getAttribute("aria-label")?.startsWith(p))?.click(), prefix);
    if ((await face()) !== "50k") errors.push(`row limit: the button reads ${await face()}, expected 50k`);
    await clickButton("Settings");
    await page.waitForSelector('input[aria-label="Search settings"]', { timeout: 5_000 }).catch(() => errors.push("row limit: Settings did not open"));
    await page.focus('input[aria-label="Search settings"]');
    await page.keyboard.type("max rows");
    await sleep(300);
    if (!(await page.evaluate(() => !!document.querySelector('section[aria-label="In the toolbar"]')))) errors.push("row limit: Settings search for max rows found nothing");
    await clickButton("Open the row limit menu");
    if (!(await menuOpen())) errors.push("row limit: Settings search did not open the row limit menu");
    await shot("01r-row-limit-menu");
    await pick("10,000 rows");
    await sleep(200);
    if ((await face()) !== "10k") errors.push(`row limit: 10,000 rows left the button at ${await face()}`);
    await clickButton("Go to table, proc, or command");
    await page.waitForSelector('[role="combobox"]', { timeout: 5_000 }).catch(() => errors.push("row limit: the palette did not open"));
    await page.keyboard.type(">row limit");
    await sleep(200);
    await page.keyboard.press("Enter");
    if (!(await menuOpen())) errors.push("row limit: the palette's Row limit… did not open the menu");
    await pick("50,000 rows");
    await sleep(200);
    if ((await face()) !== "50k") errors.push(`row limit: 50,000 rows left the button at ${await face()}`);
  }
  // Two-row top bar plan S2: drag-select two lines with the mouse, the selection bar appears beside them; its Comment
  // (after the 300 ms guard) comments both lines and the bar goes. No connection needed.
  {
    console.log("[step] selection bar: drag-select two lines, Comment");
    const fail = (what) => errors.push(`selection bar: ${what}`);
    const kept = await page.evaluate(() => window.__bench.editorText());
    if (!(await page.evaluate(() => window.__bench.setEditorText("SELECT 1 AS s2_probe;\nSELECT 2 AS s2_probe;")))) fail("no query tab to type in");
    else {
      await sleep(300);
      // The two probe lines as drawn (Monaco orders its line elements by its own rules, not by top).
      const lines = await page.evaluate(() => {
        const ed = [...document.querySelectorAll(".monaco-editor")].find((x) => x.offsetParent && x.querySelector(".view-lines")?.textContent?.includes("s2_probe"));
        return [...(ed?.querySelectorAll(".view-line") ?? [])].filter((l) => l.textContent?.includes("s2_probe")).map((l) => {
          const text = l.querySelector("span")?.getBoundingClientRect();
          const r = l.getBoundingClientRect();
          return { top: r.top, left: text?.left ?? r.left, right: text?.right ?? r.right, mid: r.top + r.height / 2 };
        }).sort((a, b) => a.top - b.top);
      });
      if (lines.length !== 2) fail(`expected the two probe lines on screen, found ${lines.length}`);
      else {
        await page.mouse.move(lines[0].left + 1, lines[0].mid);
        await page.mouse.down();
        await page.mouse.move(lines[1].right - 1, lines[1].mid, { steps: 8 });
        await page.mouse.up();
        const shown = await page.waitForSelector("[data-q-selection-bar]", { visible: true, timeout: 3_000 }).then(() => true, () => false);
        if (!shown) fail("the bar did not appear after a mouse selection");
        else {
          const labels = await page.evaluate(() => [...document.querySelectorAll("[data-q-selection-bar] button")].map((b) => b.getAttribute("aria-label")));
          if (!labels[0]?.startsWith("Comment the selected lines") || !labels[1]?.startsWith("Run selection")) fail(`unexpected items: ${JSON.stringify(labels)}`);
          // One row, 26 px, below the second line (the selection was made downwards), not over the selection.
          const box = await page.evaluate(() => {
            const r = document.querySelector("[data-q-selection-bar]").getBoundingClientRect();
            const tops = [...document.querySelectorAll("[data-q-selection-bar] button")].map((b) => Math.round(b.getBoundingClientRect().top));
            return { top: r.top, height: r.height, rows: new Set(tops).size };
          });
          if (box.rows !== 1 || box.height > 28) fail(`the bar is not one row: ${JSON.stringify(box)}`);
          if (box.top < lines[1].top + 10) fail(`the bar covers the selection: bar top ${box.top}, last selected line top ${lines[1].top}`);
          await shot("01t-selection-bar");
          await sleep(350); // past the click guard
          await page.click('[data-q-selection-bar] [data-q-sb="comment"]');
          await sleep(300);
          const text = await page.evaluate(() => window.__bench.editorText());
          if (!/^-- SELECT 1 AS s2_probe;\r?\n-- SELECT 2 AS s2_probe;$/.test(text ?? "")) fail(`Comment did not comment both lines: ${JSON.stringify(text)}`);
          if (await page.evaluate(() => !!document.querySelector("[data-q-selection-bar]"))) fail("the bar stayed after Comment");
          // The status bar's button: off hides a bar that shows and brings none after a selection; on brings it back.
          const TOGGLE = "[data-q-selection-bar-toggle]";
          const pressed = () => page.$eval(TOGGLE, (b) => b.getAttribute("aria-pressed"));
          const barShows = () => page.evaluate(() => !!document.querySelector("[data-q-selection-bar]"));
          const selected = () => page.evaluate(() => document.querySelectorAll(".monaco-editor .selected-text").length > 0);
          const drag = async () => {
            // Without a selection first: a press inside one starts Monaco's text drag, which leaves none to show a bar for.
            await page.mouse.click(lines[1].right + 120, lines[1].mid);
            await sleep(600); // past the double-click time
            if (await selected()) fail("a click past the text left a selection");
            await page.mouse.move(lines[0].left + 1, lines[0].mid);
            await page.mouse.down();
            await page.mouse.move(lines[1].right - 1, lines[1].mid, { steps: 8 });
            await page.mouse.up();
            await sleep(600); // it shows 200 ms after the release
            if (!(await selected())) fail("the drag selected nothing");
            return barShows();
          };
          if (!(await drag())) fail("no bar before turning it off");
          await page.click(TOGGLE);
          await sleep(200);
          if ((await pressed()) !== "false") fail("the status bar button did not turn off");
          if (await barShows()) fail("the bar stayed after the status bar button turned it off");
          if (await drag()) fail("the bar appeared while turned off");
          await shot("01u-selection-bar-off");
          await page.click(TOGGLE);
          await sleep(200);
          if ((await pressed()) !== "true") fail("the status bar button did not turn back on");
          if (!(await drag())) fail("no bar after turning it back on");
        }
      }
      await page.keyboard.press("Escape");
      if (kept != null) await page.evaluate((t) => window.__bench.setEditorText(t), kept);
    }
  }
  // Two-row top bar plan S6: the bars at 960 / 1100 / 1440 / 1920 px with Production, an open transaction and an update
  // waiting. At each width: every toolbar inside the window, its buttons inside it and none over another, row 2's
  // database tools in their form for that width (S5: Tools ▾ below 1280, icons below 1600, labels from 1600; the one-row
  // layout, whose bar also holds row 1's items: Tools ▾'s icon alone below 1280, Tools ▾ below 1600, icons below 1920),
  // with the two-row layout at least 30 px of drag area on each side of row 1's search, and the layout audit in both themes.
  const BAR_WIDTHS = [960, 1100, 1440, 1920];
  const checkBarWidths = async (p, layout, fail, name = layout) => {
    // The one-row layout's icons-only band (1600–1919 px) lies between the four widths: 1700 px checks it too.
    for (const w of layout === "one-row" ? [...BAR_WIDTHS.slice(0, 3), 1700, BAR_WIDTHS[3]] : BAR_WIDTHS) {
      await p.setViewport({ width: w, height: w === 960 ? 560 : 900 });
      await sleep(400);
      const r = await p.evaluate(() => {
        const box = (e) => { const b = e?.getBoundingClientRect(); return b && b.width ? { l: Math.round(b.left), r: Math.round(b.right), t: Math.round(b.top), b: Math.round(b.bottom), w: Math.round(b.width) } : null; };
        const bars = [...document.querySelectorAll('[role="toolbar"]')].filter((t) => t.closest("[data-top-bar], [data-focus-region='titlebar']"));
        const tools = document.querySelector('[role="toolbar"][aria-label="Database tools"]');
        return {
          vw: innerWidth,
          // A flex row that runs out of room spills its buttons past either edge (to the left when it is end-justified, which
          // scrollWidth does not see), so each shown button is checked against its toolbar's box.
          bars: bars.map((t) => {
            const b = box(t);
            const out = b && [...t.querySelectorAll("button")].filter((x) => !x.closest("[data-q-window-controls]") && x.getClientRects().length).some((x) => { const c = x.getBoundingClientRect(); return c.left < b.l - 1 || c.right > b.r + 1; });
            return { name: t.getAttribute("aria-label"), ...b, overflow: out || t.scrollWidth > t.clientWidth + 1 };
          }),
          tools: [...(tools?.querySelectorAll("button") ?? [])].filter((b) => b.getClientRects().length).map((b) => ({ name: b.getAttribute("aria-label"), text: b.textContent.trim() })),
          drags: ["left", "right"].map((s) => box(document.querySelector(`[data-q-drag="${s}"]`))),
          // The status bar's Selection bar button: whole, in the window, and the thing under its own middle.
          selToggle: (() => {
            const b = document.querySelector("[data-q-selection-bar-toggle]");
            const r = box(b);
            if (!r) return null;
            const right = b.parentElement, left = [...right.parentElement.firstElementChild.children].map(box).filter(Boolean);
            return { ...r, onTop: b.contains(document.elementFromPoint((r.l + r.r) / 2, (r.t + r.b) / 2)), engineRight: box(b.nextElementSibling)?.r, clear: box(right).l - Math.max(0, ...left.map((x) => x.r)),
              // The database name, cut short (a session error gives way before it).
              cut: [...right.parentElement.firstElementChild.children].filter((x) => x.textContent.startsWith("DB: ")).filter((x) => x.scrollWidth > x.clientWidth + 1).map((x) => x.textContent) };
          })(),
        };
      });
      for (const b of r.bars) {
        if (!b.w) fail(`${w}: the ${b.name} toolbar has no width`);
        else if (b.l < 0 || b.r > r.vw) fail(`${w}: the ${b.name} toolbar runs out of the window: ${JSON.stringify(b)} in ${r.vw}`);
        if (b.overflow) fail(`${w}: the ${b.name} toolbar's buttons overflow it`);
      }
      for (let i = 0; i < r.bars.length; i++)
        for (let j = i + 1; j < r.bars.length; j++) {
          const a = r.bars[i], c = r.bars[j];
          if (a.w && c.w && a.l < c.r && c.l < a.r && a.t < c.b && c.t < a.b) fail(`${w}: the ${a.name} and ${c.name} toolbars overlap: ${JSON.stringify([a, c])}`);
        }
      if (!r.selToggle || r.selToggle.w < 24 || !r.selToggle.onTop || r.selToggle.engineRight > r.vw || r.selToggle.clear < 0 || r.selToggle.cut.length) fail(`${w}: the status bar's Selection bar button or the database name does not fit: ${JSON.stringify(r.selToggle)}`);
      const names = r.tools.map((t) => t.name).join(", ");
      const [fold, label] = layout === "two-row" ? [1280, 1600] : [1600, 1920];
      const want = w < fold ? "Database tools" : "ER diagram (Ctrl+Shift+E), Import (Ctrl+Alt+I), Compare, Activity monitor";
      if (names !== want) fail(`${w}: the database tools are ${JSON.stringify(names)}, not ${JSON.stringify(want)}`);
      const labelled = r.tools.map((t) => t.text).join("|");
      const wantText = w < fold ? (layout === "one-row" && w < 1280 ? "" : "Tools") : w < label ? "|||" : "ER diagram|Import|Compare|Monitor";
      if (labelled !== wantText) fail(`${w}: the database tools read ${JSON.stringify(labelled)}, not ${JSON.stringify(wantText)}`);
      if (layout === "two-row") for (const [i, d] of r.drags.entries()) if (!d || d.w < 30) fail(`${w}: ${i ? "right" : "left"} drag area under 30 px: ${JSON.stringify(d)}`);
      console.log(`[bar] ${name} ${w}px: toolbars ${r.bars.map((b) => `${b.name} ${b.l}-${b.r}`).join(", ")}${layout === "two-row" ? `; drag ${r.drags.map((d) => d?.w).join(" / ")} px` : ""}; status bar: ${r.selToggle?.clear} px free left of the right group`);
      await p.screenshot({ path: path.join(out, `01w-${name}-${w}.png`) });
      await auditLayout(`01w-${name}`, p);
    }
  };
  // Two-row top bar plan S4: row 1 as the desktop app draws it when the window has no system title bar (`?chrome=win`;
  // the window buttons are drawn and do nothing in the browser), audited at the narrowest window (960×560) with
  // Production, an open transaction and an update waiting (the stores only: nothing connects). No connection needed.
  {
    console.log("[step] title bar: ?chrome=win at 960 px with Production, a transaction and an update");
    const fail = (what) => errors.push(`title bar: ${what}`);
    // A context of its own: its fake Production tab never reaches the main page's saved workspace (localStorage).
    const winContext = await browser.createBrowserContext();
    const win = await winContext.newPage();
    win.on("pageerror", (e) => fail(`pageerror: ${e.message}`));
    win.on("console", (m) => { if (m.type() === "error") fail(`console: ${m.text()}`); });
    try {
      await win.setViewport({ width: 960, height: 560 });
      await win.goto(`http://127.0.0.1:${uiPort}/?bench&chrome=win`, { waitUntil: "domcontentloaded" });
      await win.waitForFunction(() => window.__bench?.ready === true, { timeout: 30_000 });
      await win.waitForSelector(".monaco-editor", { timeout: 30_000 });
      if (!(await win.evaluate(() => window.__bench.showProdTxUpdate()))) fail("no tab to show on Production");
      await win.waitForSelector('[data-q-window-controls] button[aria-label="Close"]', { timeout: 5_000 }).catch(() => fail("no window buttons in row 1"));
      await win.waitForFunction(() => !!document.querySelector('button[aria-label="Update to Querithm 9.9.9"]') && document.body.innerText.includes("PROD"), { timeout: 5_000 }).catch(() => fail("Update or PROD not shown"));
      await sleep(500);
      const r = await win.evaluate(() => {
        const box = (e) => { const b = e?.getBoundingClientRect(); return b ? { l: Math.round(b.left), r: Math.round(b.right), t: Math.round(b.top), w: Math.round(b.width), h: Math.round(b.height) } : null; };
        const row1 = document.querySelector('[data-focus-region="titlebar"]');
        const ctl = [...document.querySelectorAll("[data-q-window-controls] button")];
        const label = (b) => b.getAttribute("aria-label");
        return {
          vw: innerWidth,
          row1: box(row1),
          buttons: ctl.map((b) => ({ name: label(b), tab: b.tabIndex, ...box(b) })),
          update: box(document.querySelector('button[aria-label="Update to Querithm 9.9.9"]')),
          drags: ["left", "right"].map((s) => box(document.querySelector(`[data-q-drag="${s}"]`))),
          tx: [...document.querySelectorAll('[role="toolbar"][aria-label="Query"] button')].map(label).filter((n) => /^(Commit|Roll back)/.test(n ?? "")),
        };
      });
      const names = r.buttons.map((b) => b.name);
      if (names.join() !== "Minimize,Maximize,Close") fail(`window buttons are ${JSON.stringify(names)}`);
      for (const b of r.buttons) if (b.w !== 46 || b.h !== 32 || b.t !== 0 || b.tab !== -1) fail(`${b.name} is not a 46 × 32 button at the top, out of the Tab order: ${JSON.stringify(b)}`);
      if (r.buttons.at(-1)?.r !== r.vw) fail(`Close does not reach the window's right edge: ${JSON.stringify(r.buttons.at(-1))} in ${r.vw}`);
      if (!r.update || !r.buttons[0] || r.update.r > r.buttons[0].l) fail(`Update is not left of the window buttons: ${JSON.stringify(r.update)}`);
      for (const [i, d] of r.drags.entries()) if (!d || d.w < 30) fail(`${i ? "right" : "left"} drag area under 30 px at 960: ${JSON.stringify(d)}`);
      if (r.tx.length !== 2) fail(`Commit and Roll back not both in row 2: ${JSON.stringify(r.tx)}`);
      if (r.row1?.h !== 32) fail(`row 1 is not 32 px: ${JSON.stringify(r.row1)}`);
      // Inert in the browser: Close leaves the page as it was.
      await win.click('[data-q-window-controls] button[aria-label="Close"]');
      await sleep(200);
      if (!(await win.$('[data-q-window-controls]'))) fail("Close did something in the browser");
      await checkBarWidths(win, "two-row", fail);
      // Review 2026-12-23: a long session error squeezed the status bar's right group out of the window.
      await win.evaluate((e) => window.__bench.showProdTxUpdate(e), "The server closed the connection while it was opening. ".repeat(8));
      await checkBarWidths(win, "two-row", (what) => fail(`with a long session error: ${what}`), "two-row-error");
      // A finished run and an action that can be cancelled too: the connection's name and the action's label keep the room
      // they need to be read (they shrank to about 30 px and to nothing).
      for (const error of ["The server closed the connection while it was opening. ".repeat(8), undefined]) for (const w of [960, 1100, 1440]) {
        await win.evaluate((e) => window.__bench.showProdTxUpdate(e, true), error);
        await win.waitForSelector("[data-q-busy-status]", { timeout: 5_000 }).catch(() => fail("no busy item in the status bar"));
        await win.setViewport({ width: w, height: 560 });
        await sleep(200);
        const s = await win.evaluate(() => {
          const box = (e) => { const b = e?.getBoundingClientRect(); return b ? { l: Math.round(b.left), r: Math.round(b.right), w: Math.round(b.width) } : null; };
          const busy = document.querySelector("[data-q-busy-status]");
          const bar = busy?.parentElement?.parentElement;
          return { vw: innerWidth, name: box(bar?.querySelector("[data-q-connection]")), left: box(bar?.firstElementChild), tx: box(bar?.querySelector("[data-q-tx]")), label: box(busy?.querySelector("[data-q-busy-label]")), cancel: box(busy?.querySelector("[data-q-busy-cancel]")), busy: box(busy), right: box(bar?.lastElementChild), end: box(bar?.lastElementChild?.lastElementChild) };
        });
        const at = `${w}${error ? " with a session error" : ""}`;
        if (!s.name || s.name.w < 80) fail(`${at}: the status bar's connection name is cut to ${s.name?.w} px`);
        if (!s.tx || s.tx.w < 30 || s.tx.r > s.left.r) fail(`${at}: the status bar's transaction text is cut at the group's edge: ${JSON.stringify(s)}`);
        if (!s.label || s.label.w < 90) fail(`${at}: the status bar's busy label is cut to ${s.label?.w} px`);
        if (!s.cancel || s.label.r > s.cancel.l || s.cancel.r > s.right.l || s.left.r > s.busy.l || s.end.r > s.vw) fail(`${at}: the status bar's groups overlap or leave the window: ${JSON.stringify(s)}`);
        await win.screenshot({ path: path.join(out, `01w-status-busy-${w}${error ? "-error" : ""}.png`) });
      }
    } catch (e) {
      fail(`step failed: ${e.message}`);
    } finally {
      await winContext.close();
    }
    // Plan S6: the one-row layout (Title bar › System, Linux, the browser) at the same widths and with the same state.
    console.log("[step] title bar: the one-row layout at 960 / 1100 / 1440 / 1920 px with Production, a transaction and an update");
    const oneContext = await browser.createBrowserContext();
    const one = await oneContext.newPage();
    const failOne = (what) => errors.push(`one-row bar: ${what}`);
    one.on("pageerror", (e) => failOne(`pageerror: ${e.message}`));
    one.on("console", (m) => { if (m.type() === "error") failOne(`console: ${m.text()}`); });
    try {
      await one.setViewport({ width: 960, height: 560 });
      await one.goto(`http://127.0.0.1:${uiPort}/?bench`, { waitUntil: "domcontentloaded" });
      await one.waitForFunction(() => window.__bench?.ready === true, { timeout: 30_000 });
      await one.waitForSelector(".monaco-editor", { timeout: 30_000 });
      if (!(await one.evaluate(() => window.__bench.showProdTxUpdate()))) failOne("no tab to show on Production");
      await one.waitForFunction(() => !!document.querySelector('button[aria-label="Update to Querithm 9.9.9"]') && document.body.innerText.includes("PROD"), { timeout: 5_000 }).catch(() => failOne("Update or PROD not shown"));
      if (await one.$('[data-focus-region="titlebar"]')) failOne("row 1 shown in the one-row layout");
      await checkBarWidths(one, "one-row", failOne);
    } catch (e) {
      failOne(`step failed: ${e.message}`);
    } finally {
      await oneContext.close();
    }
  }
  const fx = await page.evaluate((host, password, port) => window.__bench.setupFixture({ host, port, user: "sa", password, db: "SalesDB" }), mssqlHost, MSSQL_PW, mssqlPort);
  console.log("fixture", fx);
  await sleep(1500);
  await shot("02-connected");
  // Object Explorer (§10, §12): the server the user connected opens one level; open SalesDB › Tables, the table menu
  // from the keyboard (Shift+F10, with its target header), search scoped to the tab's database, Ctrl+Enter from the
  // search box inserts the name (it used to run the query), then the narrowest and widest docks, each audited in both
  // themes and in the 960×560 window.
  {
    const clickRow = (label) => page.evaluate((label) => {
      const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith(label));
      r?.click();
      return !!r;
    }, label);
    if (!(await clickRow("Database SalesDB"))) errors.push("explorer: the SalesDB row is missing after connecting");
    await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Tables,")), { timeout: 15_000 }).catch(() => errors.push("explorer: SalesDB did not list its categories"));
    await clickRow("Tables,");
    await sleep(300);
    if (!(await clickRow("table dbo.Customers"))) errors.push("explorer: dbo.Customers is missing under Tables");
    await page.focus('[data-q-explorer] [role="tree"]');
    await page.keyboard.down("Shift"); await page.keyboard.press("F10"); await page.keyboard.up("Shift");
    const menuName = await page.waitForSelector('[role="menu"][aria-label^="Actions for"]', { timeout: 5_000 }).then((m) => m.evaluate((e) => e.getAttribute("aria-label"))).catch(() => null);
    if (menuName !== "Actions for DEV Bench fixture › SalesDB · dbo.Customers") errors.push(`explorer: Shift+F10 menu is "${menuName}"`);
    await page.keyboard.press("Escape");
    await sleep(200);
    await page.focus('[data-q-explorer] input');
    await page.keyboard.type("Customers");
    await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("TABLES · ")), { timeout: 5_000 }).catch(() => errors.push("explorer: search found no table in SalesDB"));
    await shot("02b-explorer-search");
    await page.keyboard.down("Control"); await page.keyboard.press("Enter"); await page.keyboard.up("Control");
    await sleep(300);
    const inserted = await page.evaluate(() => document.querySelector(".monaco-editor .view-lines")?.textContent ?? "");
    if (!inserted.includes("dbo.Customers")) errors.push(`explorer: Ctrl+Enter in search did not insert the name (editor: "${inserted.slice(0, 60)}")`);
    if (await page.evaluate(() => !!document.querySelector('[data-q-chip="s0"]'))) errors.push("explorer: Ctrl+Enter in search ran the query");
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.press("Backspace");
    await page.focus('[data-q-explorer] input');
    await page.keyboard.press("Escape");
    // Collapse all: the header button folds every row in one click; then the run reopens the path
    // it opened above, so the steps after see the same tree.
    {
      const openRows = () => page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"][aria-expanded="true"]')].length);
      if ((await openRows()) === 0) errors.push("explorer: nothing was open before Collapse all");
      const clicked = await page.evaluate(() => {
        const b = document.querySelector('[data-q-explorer] [role="toolbar"] button[aria-label="Collapse all"]');
        b?.click();
        return !!b;
      });
      if (!clicked) errors.push("explorer: no Collapse all button in the header");
      await sleep(300);
      const left = await openRows();
      if (left) errors.push(`explorer: ${left} row(s) still open after Collapse all`);
      await shot("02b2-explorer-collapsed");
      if (!(await clickRow("DEV, Bench fixture,"))) errors.push("explorer: the fixture's server row is missing after Collapse all");
      await sleep(200);
      await clickRow("Database SalesDB");
      await sleep(200);
      await clickRow("Tables,");
      await sleep(300);
    }
    for (const [w, name] of [[200, "02c-explorer-200"], [600, "02d-explorer-600"]]) {
      await page.evaluate((px) => window.__bench.explorerWidth(px), w);
      await sleep(400);
      await shot(name);
    }
    await page.evaluate(() => window.__bench.explorerWidth(280));
    await sleep(300);
  }
  // Busy feedback (§14 #41 / #41b, ARCHITECTURE §16 "Busy feedback for actions"): Script as ▸ CREATE on a table whose
  // catalog read waits (another session holds a schema lock on it for a few seconds) shows "Scripting…" on the row and
  // in the status bar, then opens exactly one tab; a second time, Cancel on the status item stops it and no tab opens.
  {
    console.log("[step] Script as ▸ CREATE: Scripting…, then one tab; Cancel opens none");
    // The strip writes the verb in its own element before the name, and no ".sql".
    const title = "CREATE Customers";
    const scriptTabs = () => page.evaluate((t) => [...document.querySelectorAll(".dv-tab .q-tab-l1")].filter((l) =>
      [".q-tab-verb", "[data-q-tab-title]"].map((s) => l.querySelector(s)?.textContent?.trim() ?? "").join(" ") === t).length, title);
    // Sch-M on dbo.Customers until ROLLBACK: catalog reads of the table wait on it (the sidecar's lock limit is 10 s).
    const holdCustomers = (seconds) => sqlBg(`BEGIN TRAN; ALTER TABLE dbo.Customers ADD smoke_script_hold int NULL; WAITFOR DELAY '00:00:0${seconds}'; ROLLBACK;`);
    const scriptCreate = async () => {
      const opened = await page.evaluate(() => {
        const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith("table dbo.Customers"));
        r?.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, clientX: 60, clientY: 200 }));
        return !!r;
      });
      if (!opened) return "the dbo.Customers row is not in the Explorer";
      await page.waitForSelector('[role="menu"]', { timeout: 5_000 }).catch(() => {});
      await page.evaluate(() => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((b) => b.getAttribute("aria-label")?.startsWith("Script as"))?.click());
      const create = await page.waitForFunction(() => {
        const b = [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((x) => /^CREATE\b/.test(x.getAttribute("aria-label") ?? "") && !(x.getAttribute("aria-label") ?? "").startsWith("CREATE with"));
        b?.click();
        return !!b;
      }, { timeout: 5_000 }).then(() => true, () => false);
      return create ? null : "the Script as submenu has no CREATE";
    };
    const busyShown = () => page.waitForFunction(() =>
      /^Scripting CREATE .*Customers…/.test(document.querySelector("[data-q-busy-status]")?.textContent?.trim() ?? "")
        && !!document.querySelector("[data-q-explorer] [data-q-row-busy]"),
    { timeout: 5_000 }).then(() => true, () => false);
    const before = await scriptTabs();
    const holds = [];
    let hold = holdCustomers(5);
    holds.push(hold);
    background.push(hold);
    try {
      await sleep(1_000); // the lock is taken
      const why = await scriptCreate();
      if (why) errors.push(`Script as: ${why}`);
      else {
        if (!(await busyShown())) errors.push(`Script as ▸ CREATE: no "Scripting CREATE Customers…" in the status bar with a busy mark on the row while the catalog read waited (status: "${await page.evaluate(() => document.querySelector("[data-q-busy-status]")?.textContent?.trim() ?? "none")}")`);
        else await shot("02f-script-as-busy");
        await ended(hold, 15_000);
        const n = await settlesAt(scriptTabs, before + 1, 10_000);
        await sleep(800); // a second tab would open by now
        const after = await scriptTabs();
        if (after !== before + 1) errors.push(`Script as ▸ CREATE opened ${after - before} "${title}" tab(s) (${n} at first), expected exactly one`);
        if (await page.evaluate(() => !!document.querySelector("[data-q-busy-status]"))) errors.push("Script as ▸ CREATE: the status bar still shows the busy item after the tab opened");
        // Close the script tab (it is the active one) so the steps below see the query tab.
        if (after > before) {
          await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
          await sleep(400);
          await closeDialogs();
        }
      }
      // Cancel: the same, stopped from the status bar's Cancel while it waits.
      hold = holdCustomers(6);
      holds.push(hold);
      background.push(hold);
      await sleep(1_000);
      const base = await scriptTabs();
      const why2 = await scriptCreate();
      if (why2) errors.push(`Script as (Cancel): ${why2}`);
      else if (!(await busyShown())) errors.push("Script as ▸ CREATE (Cancel): no \"Scripting…\" to cancel");
      else {
        await page.evaluate(() => document.querySelector("[data-q-busy-cancel]")?.click());
        await page.waitForFunction(() => !document.querySelector("[data-q-busy-status]") && !document.querySelector("[data-q-row-busy]"), { timeout: 5_000 })
          .catch(() => errors.push("Script as ▸ CREATE: Cancel did not end the busy state"));
        await ended(hold, 15_000);
        await sleep(1_500); // the server's answer after the lock would have opened the tab by now
        const left = await scriptTabs();
        if (left !== base) errors.push(`Script as ▸ CREATE: a cancelled script still opened ${left - base} tab(s)`);
      }
    } finally {
      // Each hold rolls back by itself within seconds; killing the client only ends the wait for it here.
      for (const h of holds) try { h.kill(); } catch { /* ended */ }
      await closeDialogs();
    }
  }
  // Connection groups (§6): Connect dialog › Organize › Select profiles… › tick the fixture › Move to group… › a new
  // name; the Explorer then shows Group › Server with no "No group" row, and the move is undone so the rest of the run
  // sees today's tree. On the way, the dialog (§16 Connect dialog) shows no subtitle and no key-hint line.
  {
    await page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] button')].find((b) => b.getAttribute("aria-label") === "Connect…")?.click());
    await page.waitForSelector('[role="dialog"] input[aria-label="Search profiles"]', { timeout: 5_000 }).catch(() => errors.push("groups: the Connect dialog did not open"));
    if (await page.evaluate(() => /appear in the Object Explorer|Enter connect/.test(document.querySelector('[role="dialog"]')?.textContent ?? "")))
      errors.push("connect dialog: the old subtitle or key-hint line is back");
    if (!(await page.evaluate(() => !!document.querySelector('[role="dialog"] [role="listbox"] [role="option"][data-profile]'))))
      errors.push("connect dialog: no profile rows (role=option) in the list");
    await shot("02e0-connect-dialog");
    await clickButton("Organize");
    await page.waitForSelector('[role="menu"][aria-label="Organize"]', { timeout: 5_000 }).catch(() => errors.push("groups: Organize opened no menu"));
    await page.evaluate(() => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((b) => b.getAttribute("aria-label")?.startsWith("Select profiles…"))?.click());
    await sleep(200);
    const ticked = await page.evaluate(() => {
      const box = document.querySelector('[role="dialog"] input[aria-label="Select Bench fixture"]');
      box?.click();
      return !!box;
    });
    if (!ticked) errors.push("groups: Select mode shows no checkbox for the fixture profile");
    await clickButton("Move to group…");
    await page.waitForSelector('[role="dialog"] input[placeholder="Pick a group or type a new name"]', { timeout: 5_000 }).catch(() => errors.push("groups: the Move to group dialog did not open"));
    await page.type('[role="dialog"] input[placeholder="Pick a group or type a new name"]', "Smoke Group");
    await clickButton("Move 1 connection");
    await page.waitForFunction(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Group Smoke Group, 1 server")), { timeout: 10_000 })
      .catch(() => errors.push("groups: the Explorer shows no 'Smoke Group' row after the move"));
    if (await page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => /no group/i.test(x.getAttribute("aria-label") ?? ""))))
      errors.push("groups: the Explorer shows a 'No group' row");
    // Esc goes one step at a time (ConnectDialog): the first leaves Select mode, the second closes the dialog. One Esc
    // left the dialog open over the editor, and every later step typed into nothing (CI run 45020780717).
    await page.keyboard.press("Escape");
    await sleep(200);
    if (await page.evaluate(() => !!document.querySelector('[role="dialog"] [role="toolbar"][aria-label="Selection"]')))
      errors.push("groups: Esc did not leave Select mode");
    await page.keyboard.press("Escape");
    await page.waitForFunction(() => !document.querySelector('[role="dialog"] input[aria-label="Search profiles"]'), { timeout: 5_000 })
      .catch(() => errors.push("groups: a second Esc did not close the Connect dialog"));
    await sleep(200);
    await shot("02e-explorer-groups");
    // Undo through the group row's menu: Delete group… ungroups the fixture (no connection is deleted).
    await page.evaluate(() => {
      const r = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.startsWith("Group Smoke Group"));
      r?.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, clientX: 40, clientY: 40 }));
    });
    await sleep(200);
    await page.evaluate(() => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((b) => b.getAttribute("aria-label")?.startsWith("Delete group…"))?.click());
    await sleep(200);
    await clickButton("Delete group");
    await page.waitForFunction(() => ![...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].some((x) => x.getAttribute("aria-label")?.startsWith("Group Smoke Group")), { timeout: 10_000 })
      .catch(() => errors.push("groups: deleting the group left its row in the Explorer"));
  }
  // Exercise Kill before compare/import and the temporary databases can leave
  // reconnected sessions in the pool. The monitor ends by disconnecting the profile.
  await checkSqlServerMonitor();
  await page.evaluate((id, pw) => window.__bench.useProd(id, pw), fx.profileId, MSSQL_PW);
  // Type a query and run it with F5.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.type("SELECT TOP 200 o.OrderId, o.CustomerId, o.OrderDate, o.TotalAmount, o.Status FROM dbo.Orders o;\nSELECT name, object_id, type_desc FROM sys.objects WHERE is_ms_shipped = 0 ORDER BY name;");
  await page.keyboard.press("Escape");
  await page.keyboard.press("F5");
  // The bottom panel's ledger (§12): one chip per result set; the second one is picked like any tab.
  await page.waitForFunction(() => !!document.querySelector('[data-q-chip="s1"]'), { timeout: 30_000 }).catch(() => errors.push("results did not appear"));
  await sleep(800);
  await page.evaluate(() => document.querySelector('[data-q-chip="s1"]')?.click());
  await page.waitForFunction(() => document.querySelector('[data-q-chip="s1"]')?.getAttribute("aria-selected") === "true", { timeout: 5_000 })
    .catch(() => errors.push("ledger: picking result set 2 did not select it"));
  await sleep(600);
  await shot("03-results");
  await auditRowPopups("03-results");
  // Export › Selected columns (ARCHITECTURE §7): Ctrl+click two headers of the
  // shown grid (result set 2: name, object_id, type_desc), open Export: four "Selected 2 columns" entries sit below the
  // full ones and are not clipped. Saving is not driven here (the browser build's save path is a download). The grid
  // draws its headers on a canvas, so each header's place comes from Go to column's band (the column's left and the
  // header height), as the fill handle step does.
  {
    console.log("[step] Export: Selected columns entries");
    const headerOf = async (name) => {
      await page.evaluate(() => document.querySelector("[data-q-goto-column]")?.click());
      const opened = await page.waitForFunction(() => !!document.activeElement?.matches("[data-q-goto-column-box] [role=combobox]"), { timeout: 3_000 }).then(() => true, () => false);
      if (!opened) return `Go to column did not open for ${name}`;
      await page.keyboard.type(name);
      await sleep(150);
      const option = await page.evaluateHandle((n) => [...document.querySelectorAll("[data-q-goto-option]")].find((o) => o.getAttribute("aria-label")?.startsWith(`${n},`)) ?? null, name);
      const el = option.asElement();
      if (!el) {
        await option.dispose();
        await page.keyboard.press("Escape");
        return `Go to column did not list ${name}`;
      }
      await el.click();
      await option.dispose();
      const at = await page.waitForFunction(() => {
        const b = document.querySelector("[data-q-col-flash]");
        if (!b || b.style.visibility === "hidden") return null;
        const r = b.getBoundingClientRect();
        const head = parseFloat(b.style.getPropertyValue("--q-flash-head"));
        // Near the header's left end: the sort arrow and the menu slot sit at its right end.
        return r.width > 0 && head > 0 ? { x: r.left + Math.min(12, r.width / 3), y: r.top + head / 2 } : null;
      }, { timeout: 1_500 }).then((h) => h.jsonValue(), () => null);
      // Let the band fade, so the next jump's band is not mistaken for this one.
      await sleep(1_800);
      return at ?? `Go to column ${name} showed no band over the column`;
    };
    const ctrlClick = async (at) => {
      await page.keyboard.down("Control");
      try {
        await page.mouse.click(at.x, at.y);
      } finally {
        await page.keyboard.up("Control");
      }
      await sleep(150);
    };
    const exportButton = () => page.evaluate(() => {
      const b = [...document.querySelectorAll("[data-q-panel-row] button[aria-haspopup=menu]")].find((x) => (x.getAttribute("aria-label") ?? x.textContent?.trim()) === "Export");
      b?.click();
      return !!b;
    });
    const menuLabels = () => page.evaluate(() => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].map((m) => m.getAttribute("aria-label") ?? ""));
    // Each header is Ctrl+clicked right after its own jump: a later jump may scroll the grid sideways.
    const first = await headerOf("name");
    if (typeof first !== "string") await ctrlClick(first);
    const second = typeof first === "string" ? null : await headerOf("type_desc");
    if (second && typeof second !== "string") await ctrlClick(second);
    if (typeof first === "string") errors.push(`export selected columns: ${first}`);
    else if (typeof second === "string") errors.push(`export selected columns: ${second}`);
    else {
      if (!(await exportButton())) errors.push("export selected columns: the Export button was not found");
      else {
        await page.waitForSelector('[role="menu"]', { timeout: 3_000 }).catch(() => errors.push("export selected columns: Export did not open its menu"));
        await sleep(250);
        const labels = await menuLabels();
        const selected = labels.filter((l) => l.startsWith("Selected 2 columns: "));
        const want = ["Excel (.xlsx)", "CSV", "TSV", "JSON"];
        if (selected.join("|") !== want.map((f) => `Selected 2 columns: ${f}`).join("|")) errors.push(`export selected columns: the menu does not hold the four Selected 2 columns entries: ${labels.join(" | ")}`);
        else if (labels.indexOf(selected[0]) < labels.indexOf("JSON")) errors.push(`export selected columns: the Selected entries are not below the full ones: ${labels.join(" | ")}`);
        // Not clipped: each entry's text fits its row, and the row is inside its menu box (which scrolls when the window
        // is short) and the box inside the window.
        const cut = await page.evaluate(() => [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')]
          .filter((m) => m.getAttribute("aria-label")?.startsWith("Selected "))
          .filter((m) => {
            m.scrollIntoView({ block: "nearest" }); // a capped menu scrolls: an entry is measured where it can be seen
            const r = m.getBoundingClientRect();
            const box = m.closest('[role="menu"]').getBoundingClientRect();
            const outside = (a, b) => a.left < b.left - 1 || a.top < b.top - 1 || a.right > b.right + 1 || a.bottom > b.bottom + 1;
            return m.scrollWidth > m.clientWidth + 1 || outside(r, box) || outside(box, { left: 0, top: 0, right: innerWidth, bottom: innerHeight });
          }).map((m) => m.getAttribute("aria-label")));
        if (cut.length) errors.push(`export selected columns: entries clipped: ${cut.join(" | ")}`);
        await shot("03x-export-selected-columns");
        await page.keyboard.press("Escape");
        await page.waitForFunction(() => !document.querySelector('[role="menu"]'), { timeout: 3_000 }).catch(() => errors.push("export selected columns: the menu did not close on Escape"));
      }
    }
    // Leave the grid with no column selected, whatever failed above: with two selected, a plain click on the last one
    // picks it alone and a second drops it; with one selected, one plain click drops it.
    const both = !!second && typeof second !== "string";
    const last = both ? second : typeof first !== "string" ? first : null;
    for (let i = 0; last && i < (both ? 2 : 1); i++) {
      await page.mouse.click(last.x, last.y);
      await sleep(150);
    }
  }
  // Compare: Ctrl+click the first chip shows it beside the second, with its own grid.
  await page.keyboard.down("Control");
  await page.click('[data-q-chip="s0"]');
  await page.keyboard.up("Control");
  await page.waitForFunction(() => document.querySelectorAll("[data-q-compare-pane]").length === 2, { timeout: 5_000 }).catch(() => errors.push("compare panes did not open"));
  await sleep(500);
  await shot("03c-results-compare");
  await page.evaluate(() => document.querySelector('[aria-label="Stop comparing"]')?.click());
  await sleep(200);
  // Results layouts (§12): the same two sets Stacked (two real grids, one under another), then Side by side (two
  // columns; Differences tints them), then back to Tabs so the steps below see one grid as before.
  console.log("[step] Results layouts");
  const layoutBtn = (name) => page.evaluate((n) => document.querySelector(`[aria-label="Lay out the result sets"] button[aria-label="${n}"]`)?.click(), name);
  const stackedGrids = (sel) => page.evaluate((s) => document.querySelectorAll(`${s} [data-q-pane-key] .dvn-scroller`).length, sel);
  await layoutBtn("Stacked: one under another");
  await page.waitForFunction(() => document.querySelectorAll("[data-q-layout=stacked] [data-q-pane-key] .dvn-scroller").length === 2, { timeout: 10_000 })
    .catch(async () => errors.push(`layouts: Stacked did not show two grids (${await stackedGrids("[data-q-layout=stacked]")})`));
  await page.evaluate(() => document.querySelectorAll("[data-q-layout=stacked] [data-q-pane-key]")[0]?.dispatchEvent(new PointerEvent("pointerdown", { bubbles: true })));
  await page.waitForFunction(() => document.querySelectorAll("[data-q-pane-key]")[0]?.hasAttribute("data-q-pane-selected"), { timeout: 5_000 })
    .catch(() => errors.push("layouts: clicking the first stacked set did not select it"));
  await sleep(400);
  await shot("03s-results-stacked");
  await auditRowPopups("03s-results-stacked");
  await layoutBtn("Side by side");
  await page.waitForFunction(() => document.querySelectorAll("[data-q-layout=side] [data-q-pane-key] .dvn-scroller").length === 2, { timeout: 10_000 })
    .catch(async () => errors.push(`layouts: Side by side did not show two columns (${await stackedGrids("[data-q-layout=side]")})`));
  await page.evaluate(() => document.querySelector("[data-q-side-diff]")?.click());
  await page.waitForFunction(() => document.querySelector("[data-q-side-diff]")?.getAttribute("aria-pressed") === "true", { timeout: 5_000 })
    .catch(() => errors.push("layouts: Differences did not turn on"));
  await sleep(400);
  await shot("03t-results-side");
  await page.evaluate(() => document.querySelector("[data-q-side-diff]")?.click());
  await layoutBtn("Tabs: one result set at a time");
  await page.waitForFunction(() => document.querySelector("[data-q-results]")?.getAttribute("data-q-result-layout") === "tabs", { timeout: 5_000 })
    .catch(() => errors.push("layouts: back to Tabs did not happen"));
  await sleep(200);
  // Fonts on a result grid (ARCHITECTURE §12 "Fonts"): with a result on screen, Readability "Large" draws the grid at
  // 14 px Comfortable, whose rows are round(14 × 4/3) + 6 = 25 px (gridMetrics, src/theme/fonts.ts); Reset fonts puts the
  // defaults back. The early font step runs before any grid exists, so this is where the rows are measured; no grid here
  // is an error, not a skip.
  {
    console.log("[step] Fonts on a result grid: Large gives 25 px rows, then reset");
    const gridRow = () => page.evaluate(() => document.querySelector("[data-q-grid-font]")?.getAttribute("data-q-grid-row") ?? null);
    const startRow = await gridRow();
    if (startRow === null) errors.push("fonts: no result grid (data-q-grid-row) on screen to measure after Readability Large");
    else {
      await openAppearance();
      await page.evaluate(() => document.querySelector('#setting-readability input[value="large"]')?.click());
      await sleep(200);
      if (!(await page.evaluate(() => document.querySelector('#setting-readability input[value="large"]')?.checked))) errors.push("fonts: Readability Large was not chosen (grid step)");
      await clickButton("Done");
      const row = await settlesAt(gridRow, "25", 5_000);
      if (row !== "25") errors.push(`fonts: Readability Large drew grid rows of ${row ?? "(grid gone)"} px, expected 25 (was ${startRow})`);
      await shot("03u-results-fonts-large");
      await openAppearance();
      await clickButton("Reset fonts to defaults");
      await sleep(150);
      await clickButton("Reset");
      await sleep(300);
      if (!(await page.evaluate(() => document.querySelector('#setting-readability input[value="comfortable"]')?.checked))) errors.push("fonts: Reset fonts did not bring Comfortable back (grid step)");
      await clickButton("Done");
      const back = await settlesAt(gridRow, startRow, 5_000);
      if (back !== startRow) errors.push(`fonts: after Reset fonts the grid rows are ${back} px, expected ${startRow} again`);
    }
  }
  // Ctrl+wheel font size (ARCHITECTURE §12 "Fonts", src/app/fontWheel.ts): one notch over the editor makes only the
  // editor one px larger, one over a result grid only the grid; a notch back restores each. The page is not zoomed.
  {
    console.log("[step] Ctrl+wheel font size over the editor and a result grid");
    const zoom = () => page.evaluate(() => `${window.devicePixelRatio}|${window.visualViewport?.scale ?? 1}|${window.innerWidth}`);
    const zoomBefore = await zoom();
    const e0 = await editorFontPx();
    const g0 = await gridFontPx();
    if (e0 === null) errors.push("Ctrl+wheel: no editor on screen");
    if (g0 === null) errors.push("Ctrl+wheel: no result grid (data-q-grid-font) on screen");
    if (e0 !== null && g0 !== null) {
      for (const [surface, read, other, start, otherStart] of [["editor", editorFontPx, gridFontPx, e0, g0], ["grid", gridFontPx, editorFontPx, g0, e0]]) {
        if (!(await ctrlWheel(surface, -100))) { errors.push(`Ctrl+wheel: nothing to point at over the ${surface}`); continue; }
        const up = await settlesAt(read, start + 1);
        if (up !== start + 1) errors.push(`Ctrl+wheel up over the ${surface}: its font is ${up} px, expected ${start + 1}`);
        if ((await other()) !== otherStart) errors.push(`Ctrl+wheel over the ${surface} also changed the other surface's font (${await other()} px, was ${otherStart})`);
        await sleep(WHEEL_PAUSE_MS);
        await ctrlWheel(surface, 100);
        const down = await settlesAt(read, start);
        if (down !== start) errors.push(`Ctrl+wheel down over the ${surface}: its font is ${down} px, expected ${start} again`);
        await sleep(WHEEL_PAUSE_MS);
      }
      if ((await zoom()) !== zoomBefore) errors.push(`Ctrl+wheel zoomed the page (${zoomBefore} → ${await zoom()})`);
    }
  }
  // The chip click took the keyboard into the panel: give it back to the editor for the next query.
  await page.click(".monaco-editor .view-lines");
  // Grid editing: a single-table result is editable; stage a value, review the SQL, discard.
  // The Read-only button carries data-q-edit-toggle too (focus returns to it), so every wait here asks for the enabled one:
  // otherwise the previous run's Read-only button matches before the new result arrives.
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT CustomerId, FullName, Email FROM dbo.Customers ORDER BY CustomerId;");
  await page.keyboard.press("F5");
  // The layouts step left dbo.Orders (editable) selected, so its enabled Edit button would match before this run's
  // single result replaces the two sets: wait for the second set's chip to go first.
  await page.waitForFunction(() => !document.querySelector('[data-q-chip="s1"]'), { timeout: 15_000 }).catch(() => errors.push("grid edit: the new result did not replace the two sets"));
  await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 }).catch(() => errors.push("grid Edit button did not appear"));
  if (await page.evaluate(() => !!document.querySelector("[data-q-grid-edit]"))) errors.push("grid was editable before Edit was clicked");
  await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
  await page.waitForFunction(() => document.body.innerText.includes("Type or double-click to edit"), { timeout: 5_000 }).catch(() => errors.push("grid edit bar did not appear"));
  await sleep(500);
  const grid = await page.evaluate(() => {
    const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
    return c ? { x: c.left, y: c.top } : null;
  });
  if (grid) {
    const at = await cursorToColumn(page, grid, "FullName"); // FullName of the first row
    if (at) errors.push(at);
    await page.keyboard.press("Enter"); // open the cell editor, then type into it
    await page.waitForFunction(() => document.activeElement?.tagName === "TEXTAREA" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
      .catch(() => errors.push("grid cell editor did not open"));
    await page.keyboard.type("Smoke");
    await sleep(200);
    await page.keyboard.press("Enter");
    await sleep(300);
    await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).catch(() => errors.push("grid edit was not staged"));
    await sleep(300);
    await shot("03a-grid-staged");
    // Review SQL and Discard all live in the edit bar's ⋯ menu (Prod and Stage have one "Review & apply" button).
    const editMenu = async (label) => {
      await page.evaluate(() => document.querySelector('[aria-label="More edit actions"]')?.click());
      await sleep(150);
      await page.evaluate((l) => [...document.querySelectorAll('[role="menuitem"]')].find((b) => b.textContent?.trim().startsWith(l))?.click(), label);
    };
    await editMenu("Review SQL");
    await page.waitForFunction(() => document.body.innerText.includes("Changes to dbo.Customers: 1 updated"), { timeout: 10_000 }).catch(() => errors.push("grid review did not open"));
    await sleep(800);
    await shot("03b-grid-review");
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent === "Cancel")?.click());
    await sleep(200);
    // Cancel is the edit bar's one way out (no Done); with a staged change it asks first, and Keep editing keeps it.
    if (await page.evaluate(() => [...document.querySelectorAll("[data-q-panel-row] button")].some((b) => b.textContent?.trim() === "Done")))
      errors.push("the edit bar still shows a Done button");
    await page.evaluate(() => document.querySelector("[data-q-edit-cancel]")?.click());
    await page.waitForFunction(() => document.body.innerText.includes("Discard 1 staged change to dbo.Customers?"), { timeout: 5_000 })
      .catch(() => errors.push("Cancel did not ask before discarding"));
    // The discard question is an alert dialog (role=alertdialog): a [role=dialog] selector missed it, the dialog stayed
    // open and swallowed the next click.
    await page.evaluate(() => [...document.querySelectorAll('[role="alertdialog"] button')].find((b) => b.textContent === "Keep editing")?.click());
    await page.waitForFunction(() => !document.querySelector('[role="alertdialog"]'), { timeout: 5_000 }).catch(() => errors.push("Keep editing did not close the question"));
    await sleep(200);
    if (!(await page.evaluate(() => document.body.innerText.includes("1 changed")))) errors.push("Keep editing lost the staged change");
    await editMenu("Discard all");
    await sleep(200);
    // Fill handle (OPEN-ITEMS 2026-12-10): the small square at the selection's bottom-right corner, dragged two rows
    // down, copies the first row's FullName into rows 2 and 3: "2 changed". Glide draws it on the canvas, so its place is
    // worked out from Go to column's band (the column's left, width and header height) and the row height.
    {
      console.log("[step] Grid fill handle: drag two rows down");
      const at = await cursorToColumn(page, grid, "FullName");
      const cell = await page.evaluate(() => {
        const b = document.querySelector("[data-q-col-flash]");
        const row = Number(document.querySelector("[data-q-grid-edit]")?.getAttribute("data-q-grid-row") ?? NaN);
        if (!b || !Number.isFinite(row)) return null;
        const r = b.getBoundingClientRect();
        const head = parseFloat(b.style.getPropertyValue("--q-flash-head"));
        return { x: r.left, w: r.width, y: r.top + head, h: row };
      });
      if (at) errors.push(`fill handle: ${at}`);
      else if (!cell || !(cell.w > 0)) errors.push("fill handle: the column band was gone before the cell's place could be read");
      else {
        // Glide's handle: centred 2 px inside the cell's bottom-right corner, hit within 6 px (data-grid.js fillHandleClickSize).
        const hx = cell.x + cell.w - 2;
        const hy = cell.y + cell.h - 2;
        await page.mouse.move(hx, hy);
        await page.mouse.down();
        // Two rows down, or to the last row of a shorter table (the fixture's dbo.Customers has two rows).
        const down = Math.min(2, Number(sqlNow("SELECT COUNT(*) FROM dbo.Customers")) - 1);
        if (down < 1) errors.push("fill handle: dbo.Customers has no second row to fill");
        for (let n = 1; n <= down; n++) await page.mouse.move(hx, hy + n * cell.h, { steps: 4 });
        await page.mouse.up();
        const filled = await page.waitForFunction((n) => document.body.innerText.includes(`${n} changed`), { timeout: 5_000 }, down).then(() => true, () => false);
        if (!filled) errors.push(`fill handle: dragging it ${down} row(s) down did not stage "${down} changed" (bar: ${await page.evaluate(() => document.querySelector("[data-q-panel-row=edit]")?.textContent?.replace(/\s+/g, " ").slice(0, 160) ?? "")})`);
        else await shot("03a2-grid-fill-handle");
        await editMenu("Discard all");
        await sleep(200);
      }
    }
    // Duplicate: select the first row by its number, Ctrl+D copies it as a new row (one undo step).
    await page.mouse.click(grid.x + 10, grid.y + 28 + 12);
    await sleep(150);
    await page.keyboard.down("Control"); await page.keyboard.press("d"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.body.innerText.includes("1 new"), { timeout: 5_000 }).catch(() => errors.push("Ctrl+D did not duplicate the row"));
    await shot("03c-grid-duplicate");
    await page.evaluate(() => document.querySelector("[data-q-edit-cancel]")?.click());
    await sleep(200);
    await page.evaluate(() => [...document.querySelectorAll('[role="alertdialog"] button')].find((b) => b.textContent === "Discard and leave")?.click());
    await page.waitForFunction(() => !document.querySelector("[data-q-grid-edit]"), { timeout: 5_000 }).catch(() => errors.push("Cancel → Discard and leave did not leave edit mode"));
    // Leaving edit mode is not sticky: the grid is read-only until Edit is clicked again.
    await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
    await sleep(200);
  } else errors.push("editable grid canvas not found");
  // Reviewed Gemini workflows: header selection must not crash; a query error is shown without hiding the results.
  if (grid) {
    await page.mouse.click(grid.x + 80, grid.y + 12);
    await page.waitForFunction(() => !!document.querySelector("[data-q-selection-stats]"), { timeout: 5_000 })
      .catch(() => errors.push("header selection statistics did not appear"));
  }
  // NULL on existing rows (2026-12-22): typing NULL into a number cell and Delete on
  // a date cell both stage SQL NULL, so Review SQL shows "= NULL" for each (before, typed NULL was the text 'NULL' and
  // Delete did nothing). dbo.Big's first rows have a value in both columns.
  {
    console.log("[step] Grid edit: typed NULL and Delete set NULL");
    const runBefore = await page.evaluate(() => document.querySelector("[data-q-run-picker]")?.getAttribute("aria-label") ?? "");
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("SELECT TOP (3) id, a, d FROM dbo.Big ORDER BY id;");
    await page.keyboard.press("Escape");
    await page.keyboard.press("F5");
    // The Customers result left an enabled Edit button: wait for this run to be the one shown first.
    await page.waitForFunction((before) => (document.querySelector("[data-q-run-picker]")?.getAttribute("aria-label") ?? "") !== before
      && !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 }, runBefore)
      .catch(() => errors.push("grid NULL: the Edit button of dbo.Big's result did not appear"));
    await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
    await page.waitForFunction(() => document.body.innerText.includes("Ctrl+0 or Delete NULL"), { timeout: 5_000 }).catch(() => errors.push("grid NULL: the edit hint does not name Delete"));
    await sleep(500);
    const nullGrid = await page.evaluate(() => {
      const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
      return c ? { x: c.left, y: c.top } : null;
    });
    if (!nullGrid) errors.push("grid NULL: the editable grid canvas was not found");
    else {
      let at = await cursorToColumn(page, nullGrid, "a"); // a of the first row
      if (at) errors.push(`grid NULL: ${at}`);
      else {
        await page.keyboard.press("Enter"); // open the cell editor with the value, replace it with NULL
        await page.waitForFunction(() => document.activeElement?.tagName === "TEXTAREA" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
          .catch(() => errors.push("grid NULL: the cell editor did not open"));
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type("NULL");
        await page.keyboard.press("Enter");
        await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).catch(() => errors.push("grid NULL: typed NULL was not staged"));
      }
      at = await cursorToColumn(page, nullGrid, "d"); // d of the first row, then the second row's
      if (at) errors.push(`grid NULL: ${at}`);
      else {
        await page.keyboard.press("ArrowDown");
        await page.keyboard.press("Delete");
        const staged = await page.waitForFunction(() => document.body.innerText.includes("2 changed"), { timeout: 5_000 }).then(() => true, () => false);
        if (!staged) errors.push(`grid NULL: Delete did not stage NULL (bar: ${await page.evaluate(() => document.querySelector("[data-q-panel-row=edit]")?.textContent?.replace(/\s+/g, " ").slice(0, 160) ?? "")})`);
      }
      await shot("03a3-grid-null-staged");
      await page.evaluate(() => document.querySelector('[aria-label="More edit actions"]')?.click());
      await sleep(150);
      await page.evaluate(() => [...document.querySelectorAll('[role="menuitem"]')].find((b) => b.textContent?.trim().startsWith("Review SQL"))?.click());
      const sql = await page.waitForFunction(() => {
        const d = [...document.querySelectorAll('[role="dialog"]')].find((x) => x.textContent?.includes("Changes to dbo.Big"));
        // The title is there before Monaco draws the script: read once its last statement is on screen. Monaco draws spaces
        // as no-break spaces.
        const text = d?.textContent.replace(/\u00a0/g, " ") ?? "";
        return (text.match(/UPDATE \[dbo\]\.\[Big\]/g) ?? []).length >= 2 ? text : null;
      }, { timeout: 10_000 }).then((h) => h.jsonValue(), () => null);
      if (!sql) errors.push(`grid NULL: Review SQL did not open with two UPDATE statements (dialogs: "${await openDialogText()}")`);
      else {
        if (!sql.includes("2 updated")) errors.push(`grid NULL: Review SQL does not list 2 updated rows: ${sql.slice(0, 200)}`);
        if (!sql.includes("[a] = NULL")) errors.push("grid NULL: Review SQL does not set [a] = NULL (typed NULL)");
        if (!sql.includes("[d] = NULL")) errors.push("grid NULL: Review SQL does not set [d] = NULL (Delete)");
        if (sql.includes("'NULL'")) errors.push("grid NULL: Review SQL writes the text 'NULL'");
        await shot("03a4-grid-null-review");
      }
      await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent === "Cancel")?.click());
      await sleep(200);
      // Keys sent without waiting (2026-12-26): 5 Enter 6 Enter on rows 2 and 3. The 6 went to the cell being closed and was lost.
      at = await cursorToColumn(page, nullGrid, "a");
      if (at) errors.push(`grid fast edit: ${at}`);
      else {
        await page.keyboard.press("ArrowDown");
        await Promise.all(["5", "Enter", "6", "Enter"].map((k) => page.keyboard.press(k)));
        await page.waitForFunction(() => document.body.innerText.includes("3 changed"), { timeout: 5_000 }).catch(() => errors.push("grid fast edit: 5 Enter 6 Enter typed at once did not stage both rows"));
      }
      await shot("03a5-grid-fast-edit");
      // Ctrl+0 with the cell editor open closes it and sets NULL; Shift+Enter opens the cell viewer on any cell.
      at = await cursorToColumn(page, nullGrid, "a");
      if (at) errors.push(`grid keys: ${at}`);
      else {
        const editing = () => page.evaluate(() => !!document.querySelector("#portal textarea, #portal input"));
        await page.keyboard.press("ArrowDown");
        await page.keyboard.press("9");
        await page.waitForFunction(() => !!document.querySelector("#portal textarea, #portal input"), { timeout: 5_000 }).catch(() => errors.push("grid keys: typing did not open the cell editor"));
        await page.keyboard.down("Control"); await page.keyboard.press("0"); await page.keyboard.up("Control");
        await sleep(300);
        if (await editing()) errors.push("grid keys: Ctrl+0 left the cell editor open");
        await page.keyboard.down("Shift"); await page.keyboard.press("Enter"); await page.keyboard.up("Shift");
        const viewer = await page.waitForFunction(() => document.querySelector('[role="dialog"]')?.textContent ?? null, { timeout: 5_000 }).then((h) => h.jsonValue(), () => null);
        if (!viewer) errors.push("grid keys: Shift+Enter did not open the cell viewer");
        else if (!viewer.startsWith("a (")) errors.push(`grid keys: Shift+Enter opened "${viewer.slice(0, 60)}", not column a in the cell viewer`);
        // The viewer of a NULL holds no text; the number that was staged, or the 9 typed, would be there.
        else if (!/\b0 characters/.test(viewer)) errors.push(`grid keys: the cell is not NULL after Ctrl+0 ("${viewer.slice(0, 60)}")`);
        await page.keyboard.press("Escape");
        await sleep(300);
      }
    }
    await page.evaluate(() => document.querySelector("[data-q-edit-cancel]")?.click());
    await sleep(200);
    await page.evaluate(() => [...document.querySelectorAll('[role="alertdialog"] button')].find((b) => b.textContent === "Discard and leave")?.click());
    await page.waitForFunction(() => !document.querySelector("[data-q-grid-edit]"), { timeout: 5_000 }).catch(() => errors.push("grid NULL: Cancel → Discard and leave did not leave edit mode"));
  }
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT CONVERT(int, N'not_an_integer');");
  await page.keyboard.press("Escape"); await page.keyboard.press("F5");
  await page.waitForFunction(() => document.body.innerText.includes("Conversion failed"), { timeout: 15_000 })
    .catch(() => errors.push("query failure was not shown in the results panel"));
  if (await page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.getAttribute("aria-selected") === "true")) errors.push("a query error switched the panel to Messages");
  await shot("03m-query-error");
  // The Messages view lists the error in its log; F4 moves the editor to the error line.
  await page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.click());
  await page.waitForFunction(() => document.querySelector("[data-q-messages]")?.textContent?.includes("Conversion failed"), { timeout: 5_000 }).catch(() => errors.push("Messages did not list the error"));
  await sleep(300);
  await shot("03n-messages");
  await auditRowPopups("03n-messages");
  await page.evaluate(() => document.querySelector('[data-q-panel-tab="results"]')?.click());
  await sleep(200);
  // Expand a qualified star in a join through the real command palette.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT o.* FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId=o.CustomerId");
  await page.keyboard.press("Escape"); await page.keyboard.press("Home");
  for (let i = 0; i < 10; i++) await page.keyboard.press("ArrowRight");
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  // Type only once the palette has focus; earlier keystrokes land in the editor.
  await page.waitForFunction(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
    .catch(() => errors.push("command palette did not open"));
  await page.keyboard.type("Expand '*' to column list"); await page.keyboard.press("Enter");
  await page.waitForFunction(() => [...document.querySelectorAll(".monaco-editor .view-lines")].some((v) => v.textContent?.includes("o.OrderId")), { timeout: 5_000 })
    .catch(() => errors.push("qualified wildcard expansion did not preserve the alias"));
  // ER diagram: Ctrl+Shift+E on a statement opens the diagram of its tables.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT * FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId");
  await page.keyboard.press("Escape");
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("E"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  await page.waitForFunction(() => document.querySelectorAll(".react-flow__node").length >= 2, { timeout: 15_000 }).catch(() => errors.push("ER diagram did not render"));
  await sleep(800);
  await shot("03c-erd");
  // Tab strip (owner revision 4): with the query tab and the diagram side by side, the shown tab takes the editor's
  // surface with --q-tab-edge side edges, and the other tab's name is --q-muted. Checked in both themes; the light one
  // is also kept as a screenshot.
  for (const theme of ["dark", "light"]) {
    await page.evaluate((t) => {
      window.__smokeThemeWas = document.documentElement.dataset.theme || "dark";
      document.documentElement.dataset.theme = t;
    }, theme);
    try {
      const strip = await page.evaluate(() => {
        const tok = (v) => {
          const probe = document.createElement("i");
          probe.style.color = `var(${v})`;
          document.body.append(probe);
          const c = getComputedStyle(probe).color;
          probe.remove();
          return c;
        };
        const tabs = [...document.querySelectorAll(".dv-active-group .dv-tab")];
        const shown = tabs.find((x) => x.classList.contains("dv-active-tab"));
        const other = tabs.find((x) => !x.classList.contains("dv-active-tab"));
        const nameEl = (x) => x?.querySelector(".q-tab-name");
        const header = shown?.querySelector(".q-tab");
        if (!shown || !other || !header || !nameEl(shown) || !nameEl(other)) return { tabs: tabs.length, missing: true };
        const edges = getComputedStyle(header, "::before");
        return {
          tabs: tabs.length,
          shownBg: getComputedStyle(shown).backgroundColor,
          bg: tok("--q-bg"),
          // Without `content` the pseudo-element is not drawn, though its computed borders still read as set.
          edgeContent: edges.content,
          edgeL: edges.borderLeftColor,
          edgeR: edges.borderRightColor,
          edgeLine: `${edges.borderLeftStyle} ${edges.borderLeftWidth}`,
          edge: tok("--q-tab-edge"),
          fg: tok("--q-fg"),
          muted: tok("--q-muted"),
          otherHovered: other.matches(":hover"),
          shownName: getComputedStyle(nameEl(shown)).color,
          otherName: getComputedStyle(nameEl(other)).color,
        };
      });
      if (strip.tabs < 2 || strip.missing) errors.push(`tab strip (${theme}): expected the query tab and the ER diagram side by side with their headers, found ${strip.tabs} tab(s)${strip.missing ? " (a header or name is missing)" : ""}`);
      else {
        if (strip.shownBg !== strip.bg) errors.push(`tab strip (${theme}): the shown tab is ${strip.shownBg}, not the editor's surface ${strip.bg}`);
        if (strip.edgeContent === "none" || strip.edgeContent === "normal") errors.push(`tab strip (${theme}): the shown tab's ::before has no content (${strip.edgeContent}), so its edges are not drawn`);
        // A missing --q-tab-edge would make the probe and the border both fall back to the text colour and still match.
        if (strip.edge === strip.fg) errors.push(`tab strip (${theme}): --q-tab-edge resolves to the text colour ${strip.fg}; is the token defined?`);
        if (strip.edgeL !== strip.edge || strip.edgeR !== strip.edge || strip.edgeLine !== "solid 1px") errors.push(`tab strip (${theme}): the shown tab's edges are ${strip.edgeL} / ${strip.edgeR} (${strip.edgeLine}), expected solid 1px ${strip.edge}`);
        if (strip.shownName === strip.otherName) errors.push(`tab strip (${theme}): the shown and the other tab's names are the same colour (${strip.shownName})`);
        // A hovered tab's name is --q-fg by design: only checked when the pointer is elsewhere.
        if (!strip.otherHovered && strip.otherName !== strip.muted) errors.push(`tab strip (${theme}): the other tab's name is ${strip.otherName}, not --q-muted ${strip.muted}`);
      }
      if (theme === "light") {
        await sleep(150);
        await page.screenshot({ path: path.join(out, "03c-tab-strip-light.png") });
      }
    } finally {
      await page.evaluate(() => {
        document.documentElement.dataset.theme = window.__smokeThemeWas;
        delete window.__smokeThemeWas;
      });
    }
  }
  await sleep(200);
  await page.evaluate(() => [...document.querySelectorAll("select")].find((x) => [...x.options].some((o) => o.value === "schema"))?.dispatchEvent(new Event("change")));
  await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
  await sleep(400);
  if (await page.evaluate(() => document.querySelectorAll(".react-flow__node").length > 0)) errors.push("Ctrl+W did not close the ER diagram tab");
  // Tab strip, pin and modified dot (review nit h): in the one-line layout a pinned tab and a modified tab on a long
  // database keep their slot (the pin, the dot) clear of the database name. Regression: the slot's spacer had no
  // height, Chrome left it out of the line's width, and the pin covered the end of the database.
  {
    const longDb = "Querithm_Smoke_PeopleDeskMatador_Reporting";
    databasesToDrop.push(longDb);
    sqlNow(`IF DB_ID(N'${longDb}') IS NULL CREATE DATABASE [${longDb}];`, "master");
    let opened;
    try {
      opened = await page.evaluate((db) => window.__bench.stripTabs([
        { title: "sprEmployeeLeaveBalancePinned.sql", database: db, pinned: true },
        { title: "sprPyrSalaryGenerateModified.sql", database: db, dirty: true },
      ]), longDb);
      // Wait for active schema loads before closing these tabs. A tab whose load has not started
      // after the first 1.5 s counts as settled (opened inactive, it may never load).
      {
        const start = Date.now();
        let states = [];
        for (; Date.now() - start < 20_000; await sleep(150)) {
          states = await page.evaluate((ids) => window.__bench.schemaStatus(ids), opened.ids);
          const running = states.some((s) => s === "loading" || s === "refreshing");
          if (!running && (states.every((s) => s !== null) || Date.now() - start > 1_500)) break;
        }
        if (states.some((s) => s === "loading" || s === "refreshing")) errors.push(`tab strip, one line: the tabs' schema loads did not finish within 20 s (${states.join(", ")})`);
      }
      const slots = await page.evaluate(() => ["Pinned", "Modified"].map((kind) => {
        const header = [...document.querySelectorAll(".dv-tab .q-tab")].find((h) => h.querySelector("[data-q-tab-title]")?.textContent?.endsWith(kind));
        const slot = header?.querySelector(".q-tab-slot")?.getBoundingClientRect();
        const db = header?.querySelector("[data-q-tab-db-full]")?.getBoundingClientRect();
        if (!header || !slot || !db) return { kind, missing: true };
        return {
          kind, layout: header.getAttribute("data-layout"), pinned: header.hasAttribute("data-pinned"), dirty: header.hasAttribute("data-dirty"),
          slot: [slot.left, slot.right], db: [db.left, db.right], dbWidth: db.width,
        };
      }));
      for (const t of slots) {
        if (t.missing) { errors.push(`tab strip, one line: the ${t.kind} tab, its slot or its database is missing`); continue; }
        if (t.layout !== "singleLine") errors.push(`tab strip, one line: the ${t.kind} tab is in the ${t.layout} layout`);
        if (t.kind === "Pinned" && !t.pinned) errors.push("tab strip, one line: the pinned tab is not marked pinned");
        if (t.kind === "Modified" && !t.dirty) errors.push("tab strip, one line: the modified tab is not marked modified");
        if (!(t.dbWidth > 0)) errors.push(`tab strip, one line: the ${t.kind} tab's database is not laid out`);
        // Half a pixel of rounding either way.
        if (t.slot[0] < t.db[1] - 0.5 && t.slot[1] > t.db[0] + 0.5) errors.push(`tab strip, one line: the ${t.kind} tab's slot [${t.slot.map(Math.round)}] overlaps its database [${t.db.map(Math.round)}]`);
      }
      await shot("03c-tab-strip-pins");
    } finally {
      if (opened) await page.evaluate((o) => window.__bench.closeStripTabs(o), opened).catch((e) => errors.push(`tab strip, one line: closing the test tabs failed: ${e.message}`));
    }
  }
  console.log("[step] Tab strip after closing tabs");
  // Closing a tab slides the others to their places. Regression: the strip was measured while they moved, so with every
  // tab in view a scroll bar stayed under them and "≡ N" counted tabs that were not hidden, until the next resize.
  {
    let opened;
    const gone = [];
    try {
      opened = await page.evaluate(() => window.__bench.stripTabs([1, 2, 3, 4].map((n) => ({ title: `strip${n}.sql`, database: "SalesDB" }))));
      await sleep(500);
      for (const i of [3, 1]) {
        const tab = await page.evaluateHandle((t) => [...document.querySelectorAll(".dv-tab")].find((x) => x.querySelector("[data-q-tab-title]")?.textContent?.startsWith(t)), `strip${i + 1}`);
        const el = tab.asElement();
        if (!el) { errors.push(`tab strip: the tab strip${i + 1} did not open`); continue; }
        await el.hover();
        await (await el.$(".q-tab-x")).click();
        await sleep(500); // the slide takes 150 ms
        if (await el.evaluate((x) => x.isConnected)) { errors.push(`tab strip: × did not close strip${i + 1}`); continue; }
        gone.push(opened.ids[i]);
        const s = await page.evaluate(() => {
          const strip = document.querySelector(".dv-active-group .dv-tabs-container");
          const box = strip.getBoundingClientRect();
          const bar = strip.parentElement.querySelector(".dv-scrollbar-horizontal");
          return {
            out: [...strip.querySelectorAll(".dv-tab")].map((x) => x.getBoundingClientRect()).filter((r) => r.left < box.left - 1 || r.right > box.right + 1).length,
            said: Number(document.querySelector(".dv-active-group .q-strip-menu")?.textContent || 0),
            overflows: strip.scrollWidth > strip.clientWidth + 1, // widths have fractions
            bar: getComputedStyle(bar).visibility !== "hidden" && bar.getBoundingClientRect().width > 0,
          };
        });
        if (s.said !== s.out) errors.push(`tab strip after a close: "≡ N" says ${s.said} hidden, ${s.out} are`);
        if (s.bar !== s.overflows) errors.push(`tab strip after a close: the scroll bar is ${s.bar ? "shown" : "missing"} and the tabs ${s.overflows ? "do not fit" : "all fit"}`);
      }
    } finally {
      if (opened) await page.evaluate((o) => window.__bench.closeStripTabs(o), { ...opened, ids: opened.ids.filter((id) => !gone.includes(id)) }).catch((e) => errors.push(`tab strip after a close: closing the test tabs failed: ${e.message}`));
    }
  }
  console.log("[step] Schema compare");
  // Schema compare: Ctrl+Shift+D takes the tab's database as the source; compare it with another one.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("D"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  await page.waitForSelector('select[aria-label="Target connection"]', { timeout: 10_000 }).catch(() => errors.push("schema compare tab did not open"));
  const sourceProfile = await page.evaluate(() => document.querySelector('select[aria-label="Source connection"]')?.value);
  if (sourceProfile) {
    await page.select('select[aria-label="Target connection"]', sourceProfile);
    await page.waitForFunction(() => [...(document.querySelector('select[aria-label="Target database"]')?.options ?? [])].some((o) => o.value === "querithm_edit"), { timeout: 10_000 })
      .catch(() => errors.push("schema compare target databases did not load"));
    await page.select('select[aria-label="Target database"]', "querithm_edit");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
    await page.waitForFunction(() => document.querySelectorAll("[data-q-compare-item]").length > 0, { timeout: 30_000 }).catch(() => errors.push("schema compare returned no items"));
    await sleep(800);
    await shot("03g-schema-compare");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Migration")?.click());
    await page.waitForFunction(() => [...document.querySelectorAll(".monaco-editor .view-lines")].some((v) => v.textContent?.replace(/\u00a0/g, " ").includes("Querithm schema migration")), { timeout: 15_000 })
      .catch(() => errors.push("schema migration script did not appear"));
    await sleep(500);
    await shot("03h-schema-migration");
  } else errors.push("schema compare source was not prefilled from the tab");
  await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
  await sleep(400);
  console.log("[step] Data compare");
  // Data compare: a query (every even customer's name changed) against the table it reads.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  await sleep(300);
  await page.keyboard.type("Data compare");
  await sleep(300);
  await page.keyboard.press("Enter");
  await page.waitForSelector('select[aria-label="Source kind"]', { timeout: 10_000 }).catch(() => errors.push("data compare tab did not open"));
  if (await page.$('select[aria-label="Source kind"]')) {
    await page.select('select[aria-label="Source kind"]', "query");
    await page.waitForSelector('textarea[aria-label="Source query"]', { timeout: 5_000 });
    await page.type('textarea[aria-label="Source query"]',
      "SELECT CustomerId, CASE WHEN CustomerId % 2 = 0 THEN FullName + N'!' ELSE FullName END AS FullName FROM dbo.Customers");
    await page.type('input[aria-label="Key columns"]', "CustomerId");
    await page.type('input[aria-label="Target table"]', "dbo.Customers");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
    await page.waitForFunction(() => /\d+ ms\b/.test(document.querySelector("[data-q-data-progress]")?.textContent ?? ""), { timeout: 30_000 })
      .catch(() => errors.push("data compare did not finish"));
    await sleep(800);
    const progressText = await page.evaluate(() => document.querySelector("[data-q-data-progress]")?.textContent ?? "");
    const differentPill = await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Different"))?.textContent ?? "");
    if (!/^(\d[\d,]*) \/ \1 rows/.test(progressText) || !/Different [1-9]/.test(differentPill)) errors.push(`data compare counts unexpected: ${progressText} / ${differentPill}`);
    await shot("03i-data-compare");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Open sync script")?.click());
    await page.waitForFunction(() => [...document.querySelectorAll(".monaco-editor .view-lines")].some((v) => v.textContent?.replace(/\u00a0/g, " ").includes("Querithm data sync")), { timeout: 10_000 })
      .catch(() => errors.push("data sync script did not open"));
    await sleep(400);
    await shot("03j-data-sync");
    await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
    await sleep(300);
  }
  await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
  await sleep(400);
  console.log("[step] Find usages / rename");
  // Find usages: Shift+F12 on a column, then F2 opens the previewed rename.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT c.FullName FROM dbo.Customers c");
  await page.keyboard.press("Escape");
  await page.keyboard.press("Home");
  for (let i = 0; i < 11; i++) await page.keyboard.press("ArrowRight");
  await page.keyboard.down("Shift"); await page.keyboard.press("F12"); await page.keyboard.up("Shift");
  await page.waitForFunction(() => (document.querySelector("[data-q-usages]")?.textContent ?? "").includes("Usages of column") && document.querySelectorAll("[data-q-usage-hit]").length > 0, { timeout: 20_000 })
    .catch(() => errors.push("find usages did not list the column's usages"));
  await sleep(400);
  await shot("03k-usages");
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.press("Home");
  for (let i = 0; i < 11; i++) await page.keyboard.press("ArrowRight");
  await page.keyboard.press("F2");
  await page.waitForSelector('input[aria-label="New name"]', { timeout: 10_000 }).catch(() => errors.push("rename dialog did not open"));
  if (await page.$('input[aria-label="New name"]')) {
    await page.keyboard.type("DisplayName"); // the old name is selected on open
    await page.waitForFunction(() => (document.querySelector("[data-q-rename-objects]")?.textContent ?? "").length > 0, { timeout: 20_000 })
      .catch(() => errors.push("rename preview did not appear"));
    await sleep(800);
    await shot("03l-rename");
    await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent === "Cancel")?.click());
    await sleep(300);
  }
  console.log("[step] Import wizard");
  // Import wizard: the dev bridge stands in for the native dialog; profile, create the table, load.
  const csvPath = path.join(out, "smoke_import.csv");
  writeFileSync(csvPath, "id,name,amount,born\n1,Alpha,1.50,2026-10-21\n2,Beta,2.25,2026-10-22\n3,Gamma,,\n");
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("DROP TABLE IF EXISTS dbo.smoke_import;");
  await page.keyboard.press("Escape");
  await page.keyboard.press("F5");
  await sleep(1200);
  await page.keyboard.down("Control"); await page.keyboard.down("Alt"); await page.keyboard.press("I"); await page.keyboard.up("Alt"); await page.keyboard.up("Control");
  await page.waitForFunction(() => [...document.querySelectorAll("button")].some((b) => b.textContent === "Choose file…"), { timeout: 10_000 }).catch(() => errors.push("import wizard did not open"));
  const [chooser] = await Promise.all([
    page.waitForFileChooser({ timeout: 10_000 }),
    page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Choose file…")?.click()),
  ]).catch((e) => { errors.push(`file chooser: ${e.message}`); return []; });
  if (chooser) {
    await chooser.accept([csvPath]);
    await page.waitForFunction(() => document.body.innerText.includes("3 rows · 4 columns"), { timeout: 15_000 }).catch(() => errors.push("import inspect did not finish"));
    await sleep(600);
    await shot("03d-import-file");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Next: target"))?.click());
    await page.waitForFunction(() => [...document.querySelectorAll("textarea")].some((t) => t.value.includes("CREATE TABLE")), { timeout: 10_000 }).catch(() => errors.push("import target step did not open"));
    await shot("03e-import-target");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Create table and import"))?.click());
    const imported = await page.waitForFunction(() => document.body.innerText.includes("Imported 3 rows"), { timeout: 20_000 }).then(() => true, () => false);
    await shot("03f-import-done");
    if (!imported) {
      errors.push(`import did not complete: ${await openDialogText()}`);
      console.log(`[import blocked?]\n${mssqlActivity()}`);
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Cancel import")?.click());
      await page.waitForFunction(() => ![...document.querySelectorAll("button")].some((b) => b.textContent === "Cancel import"), { timeout: 10_000 })
        .catch(() => errors.push("import cancel did not finish"));
    }
    await closeDialogs();
  }
  // Autocomplete popup.
  await page.keyboard.down("Control"); await page.keyboard.press("End"); await page.keyboard.up("Control");
  await page.keyboard.type("\nSELECT * FROM dbo.Orders o WHERE o.");
  await sleep(900);
  await shot("04-completion");
  const suggestions = await page.evaluate(() => [...document.querySelectorAll(".suggest-widget .monaco-list-row")].map((r) => r.getAttribute("aria-label")).slice(0, 8));
  console.log("suggestions", suggestions);
  // A list that opened by itself has no focused row (selectionMode "never", owner report 2026-12-14): Enter stays a new
  // line. The primary key is its first row (owner request 2026-12-14).
  if (await page.evaluate(() => document.querySelectorAll(".suggest-widget.visible .monaco-list-row.focused").length > 0)) errors.push("a list that opened by itself has a focused row: Enter would accept it");
  if (!(suggestions[0] ?? "").includes("OrderId")) errors.push(`the primary key is not the first column of o.: ${suggestions.slice(0, 3).join(" | ")}`);
  // Suggestion rows as a table (setting on by default): a column's type in a column of its own after the name, lined up
  // from row to row, at full opacity, and its key or nulls at the right; the name in its own colour.
  {
    const cells = await page.evaluate(() => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")].slice(0, 5)
      .filter((r) => r.querySelector(".suggest-icon.codicon-symbol-field"))
      .map((r) => {
        const type = r.querySelector(".signature-label");
        const name = r.querySelector(".monaco-icon-label");
        return { type: type?.textContent ?? "", left: type?.getBoundingClientRect().left ?? 0, cut: !!type && (type.scrollWidth > type.clientWidth + 1 || type.getBoundingClientRect().right > (r.querySelector(".left")?.getBoundingClientRect().right ?? Infinity) + 1), opacity: type ? getComputedStyle(type).opacity : "", rest: r.querySelector(".details-label")?.textContent ?? "", restLeft: r.querySelector(".details-label")?.getBoundingClientRect().left ?? 0,
          nameColor: name ? getComputedStyle(name).color : "", fg: getComputedStyle(document.querySelector(".suggest-widget")).color, odd: r.getAttribute("data-parity") === "odd", bg: getComputedStyle(r).backgroundColor };
      }));
    console.log("suggestion cells", JSON.stringify(cells));
    if (cells.length < 2) errors.push(`the column list has fewer than two column rows: ${JSON.stringify(cells)}`);
    else {
      if (cells.some((c) => !c.type)) errors.push(`a column row has no type beside its name: ${JSON.stringify(cells)}`);
      const lefts = cells.map((c) => c.left);
      if (Math.max(...lefts) - Math.min(...lefts) > 1) errors.push(`the column types do not line up: ${lefts.join(", ")}`);
      // The rest (key, nulls, source) starts at one place too: a third column, not text pushed to the right edge.
      const rests = cells.map((c) => c.restLeft);
      if (Math.max(...rests) - Math.min(...rests) > 1) errors.push(`the columns' flags do not line up: ${rests.join(", ")}`);
      if (cells.some((c) => c.opacity !== "1")) errors.push(`a column type is faded: ${cells.map((c) => c.opacity).join(", ")}`);
      // SalesDB's types are short (bigint, datetime2, nvarchar(20), decimal(18,2)): the long text at the right gives way, never the type.
      if (cells.some((c) => c.cut)) errors.push(`a column type is cut short: ${cells.filter((c) => c.cut).map((c) => c.type).join(", ")}`);
      if (!cells[0].rest.startsWith("PK")) errors.push(`the key column's row does not start its flags with PK: ${cells[0].rest}`);
      if (cells.every((c) => c.nameColor === c.fg)) errors.push(`the column names have no colour of their own: ${cells[0].nameColor}`);
      const even = cells.find((c) => !c.odd), odd = cells.find((c) => c.odd);
      if (even && odd && even.bg === odd.bg) errors.push(`every second row has no stripe: ${odd.bg}`);
    }
  }
  // The details pane shows beside the list without Ctrl+Space (suggestDetails, on by default) for the focused row: an
  // arrow key focuses one. The highlighted column shows as a one-row table, like a table's hover.
  await page.keyboard.press("ArrowDown");
  const details = await page.waitForFunction(() => {
    const d = document.querySelector(".suggest-details-container .suggest-details");
    const visible = d && getComputedStyle(d).display !== "none" && d.getBoundingClientRect().width > 0;
    return visible && d.querySelector(".docs table") ? d.querySelector(".docs")?.textContent ?? "" : false;
  }, { timeout: 5_000 }).then((h) => h.jsonValue(), () => null);
  if (!details) errors.push("the completion details pane did not show a column table without Ctrl+Space");
  else if (!/Column\s*Type\s*Nullability/.test(details)) errors.push(`the completion details pane has no column table: ${details.slice(0, 200)}`);
  await shot("04b-completion-details");
  await page.keyboard.press("Escape");
  // The letters typed light up in the names (Monaco's mark, kept over the names' own colour): `Ord` in `OrderId`.
  {
    await page.keyboard.type("Ord");
    const marked = await page.waitForFunction(() => {
      const row = [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")].find((r) => (r.getAttribute("aria-label") ?? "").includes("OrderId"));
      const h = row?.querySelector(".monaco-icon-label .highlight");
      if (!h) return false;
      const name = row.querySelector(".monaco-icon-label");
      return { text: h.textContent, weight: getComputedStyle(h).fontWeight, color: getComputedStyle(h).color, nameColor: getComputedStyle(name).color };
    }, { timeout: 5_000 }).then((h) => h.jsonValue(), () => null);
    console.log("typed letters", JSON.stringify(marked));
    if (!marked) errors.push("typing Ord marked no letters in OrderId");
    else {
      if (marked.text !== "Ord") errors.push(`the typed letters are not the marked ones: ${marked.text}`);
      if (Number(marked.weight) < 600) errors.push(`the typed letters are not bold: ${marked.weight}`);
      if (marked.color === marked.nameColor) errors.push(`the typed letters have the name's colour: ${marked.color}`);
    }
    await shot("04b2-completion-typed");
    await page.keyboard.press("Escape");
  }
  // Owner report 2026-12-14: a space after WHERE opens the column list by itself, Enter there starts a new line, Tab
  // accepts the top row, and a Ctrl+Space list still takes Enter.
  {
    // A row of the column list (`o.OrderId`), not the keyword list typing `WHERE` left open before the space's answer.
    const columnListShown = (label) => page.waitForFunction((l) => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")]
      .some((r) => (r.getAttribute("aria-label") ?? "").includes(l)), { timeout: 5_000 }, label).then(() => true, () => false);
    const text = () => page.evaluate(() => window.__bench.editorText?.() ?? "");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("SELECT * FROM dbo.Orders o WHERE ");
    if (!(await columnListShown("o.OrderId"))) errors.push("a space after WHERE opened no column list");
    await shot("04c-completion-where");
    await page.keyboard.press("Enter");
    await sleep(300);
    const afterEnter = (await text()).split("\n");
    if (afterEnter.length !== 2 || afterEnter[0].trimEnd() !== "SELECT * FROM dbo.Orders o WHERE" || afterEnter[1].trim() !== "")
      errors.push(`Enter in a list that opened by itself did not start a new line: ${JSON.stringify(afterEnter.join("\n").slice(0, 80))}`);
    await page.keyboard.type("o.Ord");
    if (!(await columnListShown("OrderId"))) errors.push("typing o.Ord opened no list");
    await page.keyboard.press("Tab");
    await sleep(300);
    if (!(await text()).includes("o.OrderId")) errors.push(`Tab did not accept the top row (the key, OrderId): ${JSON.stringify((await text()).slice(-40))}`);
    await page.keyboard.type(" = 1 AND ");
    if (!(await columnListShown("o.OrderId"))) errors.push("a space after AND opened no column list");
    await page.keyboard.down("Control"); await page.keyboard.press("Space"); await page.keyboard.up("Control");
    await sleep(200);
    await page.keyboard.press("Enter");
    await sleep(300);
    if (!/AND o\.\w+/.test(await text())) errors.push(`Enter on a row Ctrl+Space focused did not accept it: ${JSON.stringify((await text()).slice(-40))}`);
    await page.keyboard.press("Escape");
  }
  // A list opened while the schema loads is refreshed when it arrives (OPEN-ITEMS 2026-12-14, "a list already open is
  // never refreshed from code"): on a new tab of a database whose catalog read waits (another session holds an
  // uncommitted CREATE TABLE there for a few seconds), "SELECT * FROM " opens the list with its "Loading schema…" row;
  // without another key, the table rows must appear in that open list once the schema is in.
  {
    console.log("[step] Completion: a list opened while the schema loads gets the tables");
    const db = "Querithm_Smoke_SchemaLoading";
    databasesToDrop.push(db);
    sqlNow(`IF DB_ID(N'${db}') IS NULL CREATE DATABASE [${db}];`, "master");
    sqlNow("IF OBJECT_ID(N'dbo.smoke_late_rows') IS NULL CREATE TABLE dbo.smoke_late_rows (id int PRIMARY KEY, note nvarchar(40));", db);
    const listRows = () => page.evaluate(() => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")].map((r) => r.getAttribute("aria-label") ?? ""));
    let opened;
    // sys.objects reads wait on the uncommitted row (READ COMMITTED); the sidecar's lock limit is 10 s, the hold 6 s.
    const hold = sqlBg("BEGIN TRAN; CREATE TABLE dbo.smoke_hold_catalog (i int); WAITFOR DELAY '00:00:06'; ROLLBACK;", db);
    background.push(hold);
    try {
      await sleep(1_000); // the hold has its lock before the tab asks for the schema
      opened = await page.evaluate((d) => window.__bench.openSchemaTab(d), db);
      await page.waitForFunction(() => window.__bench.editorText?.() === "", { timeout: 5_000 }).catch(() => errors.push("schema loading: the new tab's editor did not show"));
      await page.click(".monaco-editor .view-lines");
      await page.keyboard.type("SELECT * FROM ");
      const loading = await page.waitForFunction(() => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")]
        .some((r) => (r.getAttribute("aria-label") ?? "").includes("Loading schema")), { timeout: 5_000 }).then(() => true, () => false);
      if (!loading) {
        const states = await page.evaluate((ids) => window.__bench.schemaStatus(ids), opened.ids);
        errors.push(`schema loading: the list did not open with "Loading schema…" while the catalog read waited (schema ${states[0]}; list: ${(await listRows()).slice(0, 4).join(" | ") || "none"})`);
      } else {
        await shot("04d-completion-schema-loading");
        // No key from here on: the open list must be refreshed by the schema's arrival (the hold ends within 6 s).
        const refreshed = await page.waitForFunction(() => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")]
          .some((r) => (r.getAttribute("aria-label") ?? "").includes("smoke_late_rows")), { timeout: 20_000 }).then(() => true, () => false);
        if (!refreshed) errors.push(`schema loading: the open list was not refreshed with the tables once the schema arrived (schema ${(await page.evaluate((ids) => window.__bench.schemaStatus(ids), opened.ids))[0]}; list: ${(await listRows()).slice(0, 4).join(" | ") || "closed"})`);
        else await shot("04e-completion-schema-arrived");
      }
      await page.keyboard.press("Escape");
    } finally {
      try { hold.kill(); } catch { /* ended */ }
      await ended(hold, 10_000);
      if (opened) await page.evaluate((o) => window.__bench.closeStripTabs(o), opened).catch((e) => errors.push(`schema loading: closing the test tab failed: ${e.message}`));
    }
  }
  // Estimated plan. The editor is clicked first: the step above closed its tab, which leaves the focus nowhere.
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT c.FullName, o.TotalAmount FROM dbo.Orders o JOIN dbo.Customers c ON c.CustomerId = o.CustomerId WHERE o.OrderDate >= '2026-01-01'");
  await page.keyboard.down("Control"); await page.keyboard.press("L"); await page.keyboard.up("Control");
  await page.waitForSelector(".react-flow__node", { timeout: 20_000 }).catch(() => errors.push("plan did not render"));
  await sleep(800);
  await shot("05-plan");
  await auditRowPopups("05-plan");
  // ---- Phase C: a result as a chart (Ctrl+2), a JSON value in the side viewer, and a notebook run.
  {
    const typeQuery = async (sql) => {
      await page.click(".monaco-editor .view-lines");
      await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
      await page.keyboard.type(sql);
      await page.keyboard.press("Escape");
      await page.keyboard.press("F5");
    };
    // Generated rows (fixture tables may be empty): a date and an amount, which default to a line chart.
    await typeQuery("SELECT TOP 60 DATEADD(day, ROW_NUMBER() OVER (ORDER BY object_id), CAST('2026-01-01' AS date)) AS day, object_id % 997 AS amount FROM sys.all_objects ORDER BY day;");
    await page.waitForFunction(() => /\b60 rows\b/.test(document.body.innerText), { timeout: 20_000 }).catch(() => errors.push("chart query did not return"));
    await page.keyboard.down("Control"); await page.keyboard.press("2"); await page.keyboard.up("Control");
    await page.waitForSelector("[data-q-chart] canvas", { timeout: 15_000 }).catch(() => errors.push("Ctrl+2 did not draw the result as a chart"));
    if (!(await page.evaluate(() => document.querySelector('[role="radiogroup"][aria-label="Chart type"] [aria-checked="true"]')?.textContent === "Line"))) errors.push("a date + amount result did not default to a line chart");
    await sleep(800);
    await shot("03n-chart");
    await page.keyboard.down("Control"); await page.keyboard.press("1"); await page.keyboard.up("Control");
    await page.waitForFunction(() => !document.querySelector("[data-q-chart]"), { timeout: 5_000 }).catch(() => errors.push("Ctrl+1 did not bring the grid back"));
    // A JSON value opens formatted in the side viewer (double-click on the cell).
    await typeQuery("SELECT (SELECT TOP 3 name, object_id FROM sys.objects ORDER BY object_id FOR JSON PATH) AS objects_json;");
    await page.waitForFunction(() => /\b1 rows\b/.test(document.body.innerText), { timeout: 20_000 }).catch(() => errors.push("JSON query did not return"));
    await sleep(600);
    const cellAt = await page.evaluate(() => {
      const c = document.querySelector('[data-focus-region="results"] canvas')?.getBoundingClientRect();
      return c ? { x: c.left + 90, y: c.top + 28 + 12 } : null;
    });
    if (cellAt) {
      // Select the cell, then Enter activates it (as a double-click does) and opens it in the viewer.
      await page.mouse.click(cellAt.x, cellAt.y);
      await sleep(200);
      await page.keyboard.press("Enter");
      await page.waitForSelector("[data-q-cell-viewer]", { timeout: 5_000 }).catch(() => errors.push("activating a cell did not open the value viewer"));
      await page.waitForFunction(() => document.querySelector("[data-q-cell-viewer]")?.textContent?.includes('"object_id"'), { timeout: 5_000 })
        .catch(() => errors.push("the value viewer did not show the JSON formatted"));
      await sleep(400);
      await shot("03o-cell-viewer");
      await page.evaluate(() => document.querySelector('[data-q-cell-viewer] button[aria-label="Close the value viewer"]')?.click());
    } else errors.push("result grid canvas not found for the value viewer");
    // Notebook: New ▾ → New notebook, two SQL cells and a text cell, Run all, both results visible.
    await page.click('button[aria-label="More ways to open a query"]');
    await sleep(200);
    await page.evaluate(() => [...document.querySelectorAll('[role="menuitem"]')].find((b) => b.textContent?.includes("New notebook"))?.click());
    await page.waitForSelector("[data-q-notebook] [data-q-cell-editor] .monaco-editor", { timeout: 10_000 }).catch(() => errors.push("New notebook did not open a notebook with an editor cell"));
    await sleep(400);
    const notebookButton = (label) => page.evaluate((l) => [...document.querySelectorAll("[data-q-notebook-toolbar] button")].find((b) => b.textContent?.trim() === l)?.click(), label);
    await page.click("[data-q-notebook] [data-q-cell-editor] .view-lines");
    await page.keyboard.type("SELECT TOP 5 name FROM sys.objects ORDER BY name;");
    await page.keyboard.press("Escape");
    await notebookButton("+ Text");
    await page.waitForSelector('[data-q-notebook] textarea[aria-label="Markdown"]', { timeout: 5_000 }).catch(() => errors.push("+ Text did not add a markdown cell"));
    await page.focus('[data-q-notebook] textarea[aria-label="Markdown"]');
    await page.keyboard.type("## Smoke notebook\n\nTwo **queries** and this note.");
    await notebookButton("+ SQL");
    await page.waitForFunction(() => document.querySelectorAll("[data-q-notebook] [data-q-cell]").length === 3, { timeout: 5_000 }).catch(() => errors.push("+ SQL did not add a third cell"));
    await sleep(300);
    await page.click("[data-q-notebook] [data-q-cell-editor] .view-lines");
    await page.keyboard.type("SELECT 42 AS answer;");
    await page.keyboard.press("Escape");
    await notebookButton("Run all");
    await page.waitForFunction(() => {
      const outs = [...document.querySelectorAll("[data-q-notebook] [data-q-cell-output]")].map((o) => o.textContent ?? "");
      return outs.length === 2 && outs[0].includes("5 rows") && outs[1].includes("1 row");
    }, { timeout: 30_000 }).catch(async () => errors.push(`notebook Run all did not show both results: ${await page.evaluate(() => [...document.querySelectorAll("[data-q-cell-output]")].map((o) => o.textContent?.slice(0, 80)).join(" | "))}`));
    if (!(await page.evaluate(() => document.querySelector("[data-q-notebook] .q-markdown h2")?.textContent === "Smoke notebook"))) errors.push("the markdown cell did not render after Run all");
    await sleep(800);
    await shot("24-notebook");
    // Close it (Ctrl+W): the query tab gets the shared editor back.
    await page.click("[data-q-notebook] [data-q-cell-editor] .view-lines").catch(() => {});
    await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
    await page.waitForFunction(() => !document.querySelector("[data-q-notebook]"), { timeout: 5_000 }).catch(() => errors.push("Ctrl+W did not close the notebook"));
    await page.waitForSelector(".monaco-editor .view-lines", { timeout: 5_000 }).catch(() => errors.push("the query tab's editor did not come back after the notebook closed"));
    await sleep(400);
  }
  // ---- Activity monitor (Phase B): open → identify the blocker → why → kill it safely → resulting state;
  // own tab → Go to tab → banner → Rollback; deadlock graph; pause / resume; tab close; disconnect.
  async function checkSqlServerMonitor() {
    const waitText = (t, timeout = 20_000) => page.waitForFunction((x) => document.body.innerText.includes(x), { timeout }, t);
    // Dockview activates a tab on pointer events: a real click, not a synthetic DOM event.
    const activateTab = async (text) => {
      for (const h of await page.$$(".dv-tab")) if ((await h.evaluate((e) => e.textContent ?? "")).includes(text)) { await h.click(); await sleep(300); return true; }
      return false;
    };
    const clickIn = (sel, label) => page.evaluate((s, l) => [...document.querySelectorAll(`${s} button`)].find((b) => b.textContent?.trim() === l)?.click(), sel, label);
    sqlNow("IF OBJECT_ID('dbo.smoke_mon') IS NULL CREATE TABLE dbo.smoke_mon(id int PRIMARY KEY, v int, pad char(4000) NOT NULL DEFAULT 'x'); IF NOT EXISTS (SELECT 1 FROM dbo.smoke_mon WHERE id = 1) INSERT dbo.smoke_mon(id, v) VALUES (1,1),(2,2); DELETE dbo.smoke_mon WHERE id > 2;");
    // A foreign holder with a large open write transaction (high rollback risk) and a foreign session it blocks.
    background.push(sqlBg("BEGIN TRAN; UPDATE dbo.smoke_mon SET v = v + 1 WHERE id = 1; INSERT dbo.smoke_mon(id, v) SELECT TOP (30000) 1000 + ROW_NUMBER() OVER (ORDER BY (SELECT 1)), 0 FROM sys.all_objects a CROSS JOIN sys.all_objects b; WAITFOR DELAY '00:03:00'; ROLLBACK;"));
    await sleep(4000);
    background.push(sqlBg("UPDATE dbo.smoke_mon SET v = v + 10 WHERE id = 1;"));
    await page.evaluate((id) => window.__bench.openMonitor(id), fx.profileId);
    await page.waitForSelector('[data-testid="activity-tab"]', { timeout: 20_000 }).catch(() => errors.push("activity tab did not open"));
    await page.waitForSelector('[data-testid="sessions-grid"]', { timeout: 30_000 }).catch(() => errors.push("monitor sessions did not load"));
    await shot("13-monitor-sessions");
    await page.evaluate(() => [...document.querySelectorAll('[role="tab"]')].find((b) => b.textContent === "Blocking")?.click());
    await page.waitForFunction(() => /blocks 1/.test(document.querySelector('[data-testid="blocking-tree"]')?.textContent ?? ""), { timeout: 30_000 })
      .catch(() => errors.push("blocking pair not shown in the tree"));
    await shot("14-monitor-blocking");
    const head = await page.evaluate(() => [...document.querySelectorAll('[data-testid="blocking-tree"] [data-session]')].find((n) => n.textContent?.includes("blocks 1"))?.getAttribute("data-session"));
    // Why is it slow? on the blocked session names the blocker.
    await page.evaluate((h) => {
      const victim = [...document.querySelectorAll('[data-testid="blocking-tree"] [data-session]')].find((n) => n.getAttribute("data-session") !== h);
      [...(victim?.querySelectorAll("button") ?? [])].find((b) => b.textContent === "Why?")?.click();
    }, head);
    await page.waitForFunction((h) => document.querySelector('[data-testid="diagnosis"]')?.textContent?.includes(`Blocked by session ${h}`), { timeout: 20_000 }, head)
      .catch(() => errors.push("diagnosis did not name the blocker"));
    await shot("15-monitor-why");
    // Two more ticks (2 s interval) before the kill ends the pair: the history step scrubs back to it, and on a fast run
    // the kill came within a second of the first tick, so no retained tick held the pair.
    await sleep(4_500);
    // Kill the foreign head blocker: the dialog shows the high rollback risk and needs the extra confirm.
    await page.evaluate((h) => {
      const node = [...document.querySelectorAll('[data-testid="blocking-tree"] [data-session]')].find((n) => n.getAttribute("data-session") === h);
      [...(node?.querySelectorAll("button") ?? [])].find((b) => b.textContent === "Kill")?.click();
    }, head);
    await waitText("high — the rollback may take long", 20_000).catch(() => errors.push("kill dialog did not show the high rollback risk"));
    if (await page.evaluate(() => !document.querySelector('[data-testid="kill-rollback"]'))) errors.push("high-risk kill did not ask for the rollback confirm");
    if (await page.evaluate(() => !document.querySelector('[data-testid="kill-submit"]')?.disabled)) errors.push("kill was possible without the confirms");
    await shot("16-monitor-kill-dialog");
    await page.click('[data-testid="kill-confirm"]');
    await page.click('[data-testid="kill-rollback"]');
    await page.click('[data-testid="kill-submit"]');
    await waitText("was terminated", 20_000).catch(async () => {
      // The modal would intercept the next transaction and hide the first failure.
      throw new Error(`kill did not succeed: ${await openDialogText()}`);
    });
    await page.waitForFunction(() => document.body.innerText.includes("No blocking right now"), { timeout: 60_000 }).catch(() => errors.push("blocking did not clear after the kill"));
    await shot("17-monitor-after-kill");
    // Own tab: an open transaction in a query tab blocks a foreign session → badge, Go to tab, banner, Rollback.
    await page.evaluate((id, pw) => window.__bench.useProd(id, pw), fx.profileId, MSSQL_PW);
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("BEGIN TRAN; UPDATE dbo.smoke_mon SET v = v + 1 WHERE id = 2;");
    await page.keyboard.press("F5");
    await sleep(1500);
    background.push(sqlBg("UPDATE dbo.smoke_mon SET v = v + 10 WHERE id = 2;"));
    await page.waitForSelector('[data-testid="blocking-banner"]', { timeout: 40_000 }).catch(() => errors.push("own-tab blocking banner did not appear"));
    await shot("18-monitor-banner");
    if (!(await activateTab("Activity"))) errors.push("the Activity tab was not found");
    await page.waitForFunction(() => [...document.querySelectorAll('[data-testid="blocking-tree"] button')].some((b) => b.textContent === "Go to tab"), { timeout: 30_000 })
      .catch(() => errors.push("own-tab blocker did not offer Go to tab"));
    await shot("19-monitor-own-tab");
    await page.evaluate(() => [...document.querySelectorAll('[data-testid="blocking-tree"] button')].find((b) => b.textContent === "Go to tab")?.click());
    await page.waitForSelector('[data-testid="blocking-banner"]', { visible: true, timeout: 10_000 }).catch(() => errors.push("Go to tab did not focus the query tab"));
    await clickIn('[data-testid="blocking-banner"]', "Rollback");
    await page.waitForFunction(() => !document.querySelector('[data-testid="blocking-banner"]'), { timeout: 20_000 }).catch(() => errors.push("Rollback did not clear the banner"));
    // A real deadlock → one toast (X16, not repeated by the next poll), and the Deadlocks pane lists it and draws its graph.
    // Counted per toast element (its text starts with a screen-reader "Warning: "); a repeat joined into a shown toast
    // ("×2", M20) counts too.
    await page.evaluate(() => {
      window.__deadlockToasts = 0;
      const shown = new Map();
      window.__deadlockObserver = new MutationObserver(() => {
        for (const t of document.querySelectorAll("[data-q-toast]")) {
          if (!t.textContent?.includes("Deadlock in")) continue;
          const times = Number(/×(\d+)/.exec(t.textContent)?.[1] ?? 1);
          shown.set(t, Math.max(shown.get(t) ?? 0, times));
        }
        window.__deadlockToasts = [...shown.values()].reduce((a, b) => a + b, 0);
      });
      window.__deadlockObserver.observe(document.body, { childList: true, subtree: true, characterData: true });
    });
    background.push(sqlBg("BEGIN TRAN; UPDATE dbo.smoke_mon SET v = v WHERE id = 1; WAITFOR DELAY '00:00:02'; UPDATE dbo.smoke_mon SET v = v WHERE id = 2; COMMIT;"));
    await sleep(500);
    background.push(sqlBg("BEGIN TRAN; UPDATE dbo.smoke_mon SET v = v WHERE id = 2; WAITFOR DELAY '00:00:02'; UPDATE dbo.smoke_mon SET v = v WHERE id = 1; COMMIT;"));
    await sleep(9000);
    await activateTab("Activity");
    await page.evaluate(() => [...document.querySelectorAll('[role="tab"]')].find((b) => b.textContent === "Deadlocks")?.click());
    await page.waitForSelector('[data-testid="deadlock-graph"]', { timeout: 30_000 }).catch(() => errors.push("deadlock graph did not render"));
    await shot("20-monitor-deadlock");
    // The deadlock poll runs every 30 s: the toast comes with the first poll after it, and the next poll does not repeat it.
    await page.waitForFunction(() => window.__deadlockToasts >= 1, { timeout: 45_000 }).catch(() => errors.push("no toast for the new deadlock"));
    await sleep(35_000);
    const toasts = await page.evaluate(() => {
      window.__deadlockObserver.disconnect();
      delete window.__deadlockObserver;
      return window.__deadlockToasts;
    });
    if (toasts !== 1) errors.push(`deadlock toast shown ${toasts} times (expected once)`);
    // Pause / resume.
    await page.evaluate(() => [...document.querySelectorAll('[role="tab"]')].find((b) => b.textContent === "Sessions")?.click());
    await clickIn('[data-testid="monitor-header"]', "Pause");
    await waitText("Paused at", 10_000).catch(() => errors.push("pause was not shown"));
    await shot("21-monitor-paused");
    await clickIn('[data-testid="monitor-header"]', "Resume");
    await page.waitForFunction(() => !document.body.innerText.includes("Paused at"), { timeout: 10_000 }).catch(() => errors.push("resume did not clear the paused state"));
    // History (B-next): scrub back to a tick where the foreign blocking pair stood; the snapshot shows its head blocker.
    await page.evaluate(() => [...document.querySelectorAll('[role="tab"]')].find((b) => b.textContent === "History")?.click());
    await page.waitForSelector('[data-testid="history-scrubber"]', { timeout: 10_000 }).catch(() => errors.push("history pane did not open"));
    // As a user scrubs: focus the slider, Home (oldest tick), then real arrow-key steps. Values set from script with a
    // synthetic input event stopped reaching React's change handler (every position still read "live").
    const scrubber = '[data-testid="history-scrubber"]';
    let scrubbed = "no scrubber";
    if (await page.$(scrubber)) {
      await page.focus(scrubber);
      await page.keyboard.press("Home");
      const max = await page.$eval(scrubber, (e) => Number(e.max));
      const labels = new Set();
      for (let i = 0; i <= max && scrubbed !== "ok"; i++) {
        if (i > 0) await page.keyboard.press("ArrowRight");
        const label = await page.$eval(scrubber, (e) => e.parentElement?.innerText ?? "");
        labels.add(label.match(/\d+ blocked/)?.[0] ?? "live");
        if (!/ [1-9]\d* blocked/.test(label)) continue;
        const shown = await page.waitForFunction((h) => {
          const text = document.querySelector('[data-testid="history-snapshot"]')?.textContent ?? "";
          return text.includes("Head blockers:") && text.split("Head blockers:")[1].split("·")[0].split(",").map((x) => x.trim()).includes(String(h));
        }, { timeout: 5_000 }, head).then(() => true, () => false);
        if (shown) scrubbed = "ok";
      }
      if (scrubbed !== "ok") scrubbed = `no tick shows the blocking pair (head ${head}; labels seen: ${[...labels].join(" | ")})`;
    }
    if (scrubbed !== "ok") errors.push(`history scrub: ${scrubbed}`);
    await shot("21b-monitor-history");
    // Health (B8): the job's first read is there, with this database's log.
    const openPane = (title) => page.evaluate((t) => [...document.querySelectorAll('[role="tab"]')].find((b) => b.textContent.startsWith(t))?.click(), title);
    await openPane("Health");
    await page.waitForFunction(() => /Transaction log space[\s\S]*SalesDB/.test(document.querySelector('[data-testid="health"]')?.innerText ?? ""), { timeout: 40_000 })
      .catch(() => errors.push("health did not show the log space of SalesDB"));
    await shot("21c-monitor-health");
    // Query Store (B8): the first readable database opens, its top queries list, and a row opens its plan.
    sqlNow("ALTER DATABASE SalesDB SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, QUERY_CAPTURE_MODE = ALL);", "master");
    sqlNow("SELECT COUNT(*) AS smoke_query_store FROM dbo.smoke_mon WHERE v > 0;");
    sqlNow("SELECT COUNT(*) AS smoke_query_store FROM dbo.smoke_mon WHERE v > 0;");
    await openPane("Query Store");
    await page.waitForSelector('[data-testid="query-store"] select option[value="SalesDB"]', { timeout: 20_000 }).catch(() => errors.push("Query Store did not list SalesDB"));
    if (await page.$('[data-testid="query-store"] select[aria-label="Database"]')) await page.select('[data-testid="query-store"] select[aria-label="Database"]', "SalesDB");
    await page.waitForFunction(() => document.querySelector('[data-testid="qs-table"]')?.textContent.includes("SELECT"), { timeout: 20_000 }).catch(() => errors.push("Query Store showed no top queries"));
    await page.evaluate(() => document.querySelector('[data-testid="qs-table"] .cursor-pointer')?.click());
    await page.waitForSelector('[data-testid="qs-plan"] [data-q-plan]', { timeout: 20_000 }).catch(() => errors.push("a Query Store plan did not open"));
    await shot("21d-monitor-query-store");
    // Alerts (B9): a rule switched on fires once for a blocked session, and resolves after the blocker ends.
    await openPane("Alerts");
    await page.waitForSelector('[data-testid="rule-blockedSession"]', { timeout: 10_000 }).catch(() => errors.push("the alert rules did not show"));
    await page.click('[data-testid="rule-blockedSession"] input[type="number"]', { count: 3 }).catch(() => {});
    await page.keyboard.type("5");
    await page.keyboard.press("Enter");
    await page.click('[data-testid="rule-blockedSession"] input[type="checkbox"]').catch(() => {});
    background.push(sqlBg("BEGIN TRAN; UPDATE dbo.smoke_mon SET v = v + 1 WHERE id = 2; WAITFOR DELAY '00:00:15'; ROLLBACK;"));
    await sleep(1_500);
    background.push(sqlBg("UPDATE dbo.smoke_mon SET v = v + 10 WHERE id = 2;"));
    await page.waitForSelector('[data-alert-state="firing"]', { timeout: 25_000 }).catch(() => errors.push("the blocked-session alert did not fire"));
    await waitText("See Activity → Alerts.", 5_000).catch(() => errors.push("the alert was not announced"));
    await shot("21e-monitor-alerts");
    await page.waitForSelector('[data-alert-state="resolved"]', { timeout: 45_000 }).catch(() => errors.push("the blocked-session alert did not resolve"));
    if (/UPDATE|smoke_mon/.test(await page.evaluate(() => document.querySelector('[data-testid="alert-list"]')?.textContent ?? ""))) errors.push("an alert held query text");
    // Tab close stops the monitor and closes its connection on the server.
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.getAttribute("aria-label")?.startsWith("Close Activity"))?.click());
    await sleep(4000);
    const left = sqlNow("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = 'Querithm Monitor'", "master");
    if (left !== "0") errors.push(`monitor connection left open after the tab closed: ${left}`);
    // Disconnect stops a running monitor with the reason.
    await page.evaluate((id) => window.__bench.openMonitor(id), fx.profileId);
    await page.waitForSelector('[data-testid="sessions-grid"]', { timeout: 30_000 }).catch(() => errors.push("monitor did not reopen"));
    await page.evaluate((id) => window.__bench.disconnect(id), fx.profileId);
    await waitText("Disconnected from the server.", 15_000).catch(() => errors.push("disconnect did not stop the monitor"));
    await shot("22-monitor-disconnected");
    await sleep(3000);
    const after = sqlNow("SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = 'Querithm Monitor'", "master");
    if (after !== "0") errors.push(`monitor connection left open after disconnect: ${after}`);
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.getAttribute("aria-label")?.startsWith("Close Activity"))?.click());
  }
  // Command palette.
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  await sleep(400);
  await shot("06-palette");
  await page.keyboard.press("Escape");
  // Production guard: a Prod profile, then DELETE without WHERE must show the sidecar-enforced dialogs.
  await page.evaluate(async (host, mssqlPort) => {
    const b = window.__bench;
    const p = await b.rpc("profile.save", { id: "", name: "Primary Billing", engine: "mssql", host, port: mssqlPort, auth: "sql", username: "sa", environment: "prod", tlsMode: "mandatory", trustCert: true, databaseDefault: "SalesDB" });
    window.__prodProfile = p.id;
  }, mssqlHost, mssqlPort);
  await page.evaluate((pw) => window.__bench.useProd(window.__prodProfile, pw), MSSQL_PW);
  await sleep(1500);
  // Strict mode verifies the calm first-query guard, then the destructive statement guard (always restore default Risky).
  await page.evaluate(() => window.__bench.rpc("settings.set", { key: "guard.prodConfirmations", valueJson: '"strict"' }));
  try {
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("SELECT 1;");
    await page.keyboard.press("F5");
    await page.waitForFunction(() => document.body.innerText.includes("First query on PRODUCTION"), { timeout: 15_000 }).catch(() => errors.push("prod first-run guard did not appear"));
    await shot("08-prod-first");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.includes("Continue on PROD"))?.click());
    // Wait for the first TLS query to finish so the tab is no longer busy when F5 runs DELETE. Until the run starts the
    // status bar shows no state at all (so waiting for "Executing" to go passed at once and F5 hit a busy tab): wait for
    // the status bar's run state to be final, then check it is Done.
    const firstRun = await page.waitForFunction(
      () => !document.body.innerText.includes("First query on PRODUCTION")
        && ["done", "failed", "cancelled"].includes(document.querySelector("[data-q-run-state]")?.getAttribute("data-q-run-state") ?? "")
        && document.querySelector("[data-q-run-state]").getAttribute("data-q-run-state"),
      { timeout: 30_000 },
    ).then((h) => h.jsonValue()).catch(() => "no final state within 30 s");
    if (firstRun !== "done") errors.push(`prod first query did not finish: ${firstRun}`);
    await page.click(".monaco-editor").catch(() => {});
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("DELETE FROM dbo.OrderTotals;");
    await page.keyboard.press("F5");
    await page.waitForFunction(() => document.body.innerText.includes("Destructive statement on PRODUCTION"), { timeout: 15_000 }).catch(() => errors.push("destructive guard did not appear"));
    await sleep(300);
    await shot("09-prod-destructive");
    await page.keyboard.press("Escape");
    await sleep(300);
  } finally {
    await page.evaluate(() => window.__bench.rpc("settings.set", { key: "guard.prodConfirmations", valueJson: '"risky"' })).catch(() => {});
  }
  // Grid edit on Production (OPEN-ITEMS 2026-12-10, "one Prod dialog"): on a Prod profile the grid's SQL review is the
  // production confirmation. Review & apply opens exactly one dialog, red, naming the target (connection and database);
  // "Write to PROD" writes with no second question, and the server holds the new value. The value is put back after.
  {
    console.log("[step] Grid edit on a Prod profile: one red review, Write to PROD, the value reads back");
    const firstId = sqlNow("SELECT TOP 1 CustomerId FROM dbo.Customers ORDER BY CustomerId");
    const original = sqlNow(`SELECT FullName FROM dbo.Customers WHERE CustomerId = ${Number(firstId)}`);
    const value = "Smoke Prod Write";
    const modals = () => page.evaluate(() => [...document.querySelectorAll("[data-q-modal-box]")].map((b) => ({
      role: b.getAttribute("role"),
      red: b.className.includes("border-err"),
      title: b.querySelector("[data-modal-title]")?.textContent ?? "",
      target: b.querySelector("[data-q-guard-target]")?.textContent?.replace(/\s+/g, " ") ?? "",
      write: [...b.querySelectorAll("button")].some((x) => x.textContent?.trim() === "Write to PROD"),
    })));
    try {
      if (!/^\d+$/.test(firstId)) throw new Error(`no customer to edit (${firstId})`);
      await closeDialogs();
      await page.click(".monaco-editor .view-lines");
      await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
      await page.keyboard.type("SELECT CustomerId, FullName, Email FROM dbo.Customers ORDER BY CustomerId;");
      await page.keyboard.press("Escape");
      await page.keyboard.press("F5");
      await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 20_000 })
        .catch(async () => errors.push(`prod grid edit: the Edit button did not appear: ${await openDialogText()}`));
      await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
      await page.waitForFunction(() => document.body.innerText.includes("Type or double-click to edit"), { timeout: 5_000 }).catch(() => errors.push("prod grid edit: the edit bar did not appear"));
      await sleep(500);
      const prodGrid = await page.evaluate(() => {
        const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
        return c ? { x: c.left, y: c.top } : null;
      });
      if (!prodGrid) throw new Error("the editable grid canvas was not found");
      const at = await cursorToColumn(page, prodGrid, "FullName");
      if (at) throw new Error(at);
      await page.keyboard.press("Enter");
      await page.waitForFunction(() => document.activeElement?.tagName === "TEXTAREA" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
        .catch(() => errors.push("prod grid edit: the cell editor did not open"));
      await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
      await page.keyboard.type(value);
      await sleep(200);
      await page.keyboard.press("Enter");
      await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).catch(() => errors.push("prod grid edit: the change was not staged"));
      const clicked = await page.evaluate(() => {
        const b = [...document.querySelectorAll("button")].find((x) => x.textContent?.trim().startsWith("Review & apply"));
        b?.click();
        return b?.textContent?.trim() ?? null;
      });
      if (!clicked) throw new Error("no Review & apply button on a Prod grid (Prod applies through the review)");
      await page.waitForSelector("[data-q-modal-box]", { timeout: 15_000 }).catch(() => errors.push("prod grid edit: Review & apply opened no dialog"));
      await sleep(1_000); // a second dialog (a guard after the review) would be open by now
      const shown = await modals();
      if (shown.length !== 1) errors.push(`prod grid edit: ${shown.length} dialogs open after Review & apply, expected exactly one: ${JSON.stringify(shown)}`);
      const d = shown[0];
      if (d) {
        if (!d.red || d.role !== "alertdialog") errors.push(`prod grid edit: the review is not the red production confirmation (role ${d.role}, red ${d.red})`);
        if (!/PRODUCTION/.test(d.title)) errors.push(`prod grid edit: the review's title does not say PRODUCTION: "${d.title}"`);
        if (!d.target.includes("Primary Billing") || !d.target.includes("SalesDB")) errors.push(`prod grid edit: the review does not name the target (connection and database): "${d.target}"`);
        if (!d.write) errors.push("prod grid edit: the review has no Write to PROD button");
      }
      await shot("08b-prod-grid-review");
      // The server can commit before React removes the review. Wait only for that
      // element, so a second confirmation still fails the dialog and read-back checks.
      const review = await page.$("[data-q-modal-box]");
      if (!review) throw new Error("the production review disappeared before confirmation");
      try {
        await review.evaluate((box) => {
          const write = [...box.querySelectorAll("button")].find((b) => b.textContent?.trim() === "Write to PROD");
          if (!write) throw new Error("no Write to PROD button in the review");
          write.click();
        });
        await page.waitForFunction((box) => !box.isConnected, { timeout: 10_000 }, review)
          .catch(() => { throw new Error("the original review stayed open after Write to PROD"); });
      } finally {
        await review.dispose();
      }
      let stored = "";
      for (let i = 0; i < 50 && (stored = sqlNow(`SELECT FullName FROM dbo.Customers WHERE CustomerId = ${Number(firstId)}`)) !== value; i++) {
        if ((await modals()).length) break; // a second question: reported below
        await sleep(200);
      }
      const after = await modals();
      if (after.length) errors.push(`prod grid edit: a second dialog opened after Write to PROD: ${JSON.stringify(after)}`);
      if (stored !== value) errors.push(`prod grid edit: the server holds "${stored}" after Write to PROD, expected "${value}"`);
      await shot("08c-prod-grid-written");
    } catch (e) {
      errors.push(`prod grid edit: ${e.message}`);
    } finally {
      await closeDialogs();
      if (/^\d+$/.test(firstId)) sqlNow(`UPDATE dbo.Customers SET FullName = N'${original.replace(/'/g, "''")}' WHERE CustomerId = ${Number(firstId)}`);
      // Leave edit mode (nothing is staged after the write) so the next tab's steps start read-only.
      if (await page.evaluate(() => !!document.querySelector("[data-q-grid-edit]"))) {
        await page.evaluate(() => document.querySelector("[data-q-edit-cancel]")?.click());
        await sleep(200);
        await page.evaluate(() => [...document.querySelectorAll('[role="alertdialog"] button')].find((b) => b.textContent === "Discard and leave")?.click());
      }
    }
  }
  // PostgreSQL tab.
  await page.evaluate(async (pw) => {
    const b = window.__bench;
    const p = await b.rpc("profile.save", { id: "", name: "Analytics Cluster", engine: "pg", host: "localhost", port: 54329, auth: "password", username: "postgres", environment: "dev", tlsMode: "prefer", trustCert: false, databaseDefault: "postgres" });
    await b.useProd(p.id, pw, true);
  }, PG_PW);
  await sleep(2500);
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT customer_id, full_name, now() AS ts, interval '2 days' AS iv FROM public.customers;");
  await page.keyboard.press("F5");
  // The grid draws on a canvas, so check the footer row count rather than cell text.
  await page.waitForFunction(() => /\b1 rows\b/.test(document.body.innerText), { timeout: 20_000 }).catch(() => errors.push("pg results did not appear"));
  await sleep(500);
  await shot("10-postgres");
  // PostgreSQL tier 2 (sidecar): a PL/pgSQL variable declared in the body is offered; then a built-in snippet by prefix.
  const suggestLabels = () => page.evaluate(() => [...document.querySelectorAll(".suggest-widget .monaco-list-row")].map((r) => r.getAttribute("aria-label") ?? ""));
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("DO $$ DECLARE v_smoke_total numeric; BEGIN v_smoke");
  await page.waitForFunction(() => [...document.querySelectorAll(".suggest-widget .monaco-list-row")].some((r) => (r.getAttribute("aria-label") ?? "").includes("v_smoke_total")), { timeout: 5_000 })
    .catch(async () => errors.push(`pg tier-2 completion did not offer the declared variable: ${(await suggestLabels()).slice(0, 8).join(" | ")}`));
  await shot("10b-postgres-tier2");
  await page.keyboard.press("Escape");
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("upsert");
  await page.waitForFunction(() => [...document.querySelectorAll(".suggest-widget .monaco-list-row")].some((r) => (r.getAttribute("aria-label") ?? "").includes("upsert")), { timeout: 5_000 })
    .catch(async () => errors.push(`built-in snippet was not offered: ${(await suggestLabels()).slice(0, 8).join(" | ")}`));
  await page.keyboard.press("Escape");
  // SSH tunnel: PostgreSQL behind the fixture bastion; the unknown host key is shown, trusted, then used.
  const keyPath = path.join(root, "scripts", "bench", "docker", "ssh", "test_ed25519");
  const sshProfile = await page.evaluate(async (key, pw) => {
    const p = await window.__bench.rpc("profile.save", {
      id: "", name: "Via bastion", engine: "pg", host: "postgres", port: 5432, auth: "password", username: "postgres", environment: "dev", tlsMode: "prefer", trustCert: false,
      databaseDefault: "postgres", ssh: { host: "127.0.0.1", port: 22220, username: "querithm", auth: "privateKey", keyPath: key },
    });
    // Not awaited: it waits for the host key answer below. Its new tab is there once this is set.
    void window.__bench.useProd(p.id, pw, true).then(() => { window.__sshTabOpen = true; });
    return p.id;
  }, keyPath, PG_PW);
  await page.waitForFunction(() => document.body.innerText.includes("Trust this SSH server?") || document.body.innerText.includes("TRUST THIS SSH SERVER?"), { timeout: 20_000 })
    .catch(() => errors.push("SSH host key dialog did not appear"));
  await sleep(300);
  await shot("11-ssh-hostkey");
  await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Trust and connect")?.click());
  // The tunnel took 3.5 s in one run and 7.3 s in another: typing after a fixed time went half into the tab before it.
  await page.waitForFunction(() => window.__sshTabOpen === true, { timeout: 30_000 }).catch(() => errors.push("the tab through the SSH tunnel did not open"));
  await sleep(500);
  await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
  await page.keyboard.type("SELECT inet_server_addr() IS NOT NULL AS through_tunnel, current_database();");
  await page.keyboard.press("F5");
  await page.waitForFunction(() => /\b1 rows\b/.test(document.body.innerText), { timeout: 20_000 }).catch(() => errors.push("query through the SSH tunnel did not return"));
  await shot("12-ssh-query");
  void sshProfile;
  // SQLite (Phase D file engine): a file profile made in the profile editor on a staged empty database (an empty file is
  // a valid empty SQLite database; the bridge keeps its own copy), writes allowed there, connected; CREATE / INSERT /
  // SELECT on it, and an ATTACH the sidecar refuses, with the reason in the tab's Messages pane.
  /**
   * Phase D: the import wizard on the active tab (a SQLite or MySQL connection): profile the CSV, create the table from
   * the proposed CREATE TABLE, load; `count` reads the row count outside Querithm.
   */
  const importOnActiveTab = async (label, csvFile, count) => {
    // The wizard names the new table after the file (smoke_import_<label>.csv → smoke_import_<label>).
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type(`DROP TABLE IF EXISTS ${path.basename(csvFile, ".csv")};`);
    await page.keyboard.press("Escape");
    await page.keyboard.press("F5");
    await sleep(1200);
    await page.keyboard.down("Control"); await page.keyboard.down("Alt"); await page.keyboard.press("I"); await page.keyboard.up("Alt"); await page.keyboard.up("Control");
    await page.waitForFunction(() => [...document.querySelectorAll("button")].some((b) => b.textContent === "Choose file…"), { timeout: 10_000 }).catch(() => errors.push(`${label}: import wizard did not open`));
    const [chooser] = await Promise.all([
      page.waitForFileChooser({ timeout: 10_000 }),
      page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Choose file…")?.click()),
    ]).catch((e) => { errors.push(`${label}: import file chooser: ${e.message}`); return []; });
    if (!chooser) return;
    await chooser.accept([csvFile]);
    await page.waitForFunction(() => document.body.innerText.includes("3 rows · 4 columns"), { timeout: 15_000 }).catch(() => errors.push(`${label}: import inspect did not finish`));
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Next: target"))?.click());
    await page.waitForFunction(() => [...document.querySelectorAll("textarea")].some((t) => t.value.includes("CREATE TABLE")), { timeout: 10_000 })
      .catch(async () => errors.push(`${label}: import target step did not open: ${await openDialogText()}`));
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Create table and import"))?.click());
    const imported = await page.waitForFunction(() => document.body.innerText.includes("Imported 3 rows"), { timeout: 20_000 }).then(() => true, () => false);
    await shot(`${label}-import-done`);
    if (!imported) errors.push(`${label}: import did not complete: ${await openDialogText()}`);
    else if (count() !== "3") errors.push(`${label}: the imported table holds ${count()} rows, not 3`);
    await closeDialogs();
  };

  /**
   * Compare with server and the quick-diff bars (ARCHITECTURE §10 "Compare", "Quick-diff bars"), on the SQLite file: a view
   * opened with Modify, one line edited by keyboard, its blue bar in the gutter, a click on the bar opens the compare at
   * that change ("Change 1 of 1", "+1 −1", the changed words underlined), screenshots in Side by side, Inline and a light
   * theme (the diff colours as Monaco draws them), the revert arrow puts the server's text back and the bar goes, and a
   * second compare of the unchanged tab is a "matches the server" toast with no dialog.
   */
  const compareWithServerStep = async (key) => {
    console.log(`[step] ${key}: Compare with server and the quick-diff bars`);
    const fail = (what) => errors.push(`${key}: Compare with server: ${what}`);
    await page.evaluate(() => window.__bench.setEditorText("CREATE VIEW smoke_v AS\nSELECT id,\n  v\nFROM t;"));
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.press("Escape");
    await page.keyboard.press("F5");
    await sleep(2500);
    const opened = await page.evaluate(() => window.__bench.modify("main", "smoke_v", "view"));
    if (!opened) return fail("Modify on the view smoke_v opened no tab");
    await sleep(800);
    try {
      const server = await page.evaluate(() => window.__bench.editorText());
      const bars = (cls) => page.evaluate((c) => [...document.querySelectorAll(`.monaco-editor .margin-view-overlays .cldr.${c}`)].filter((el) => el.getBoundingClientRect().width > 0).map((el) => { const r = el.getBoundingClientRect(); return { x: r.left, y: r.top, w: r.width, h: r.height }; }), cls);
      if ((await bars("q-qd")).length) fail("bars show before any edit");
      // The third line ("  v") gets an alias: one changed line.
      const lines = server.split(/\r?\n/);
      const at = lines.findIndex((l) => /^\s*v\s*$/.test(l));
      if (at < 0) return fail(`the definition read is not the view as created: ${JSON.stringify(server)}`);
      await page.evaluate(() => [...document.querySelectorAll(".monaco-editor")].find((x) => x.offsetParent)?.querySelector("textarea")?.focus());
      await page.keyboard.down("Control"); await page.keyboard.press("Home"); await page.keyboard.up("Control");
      for (let i = 0; i < at; i++) await page.keyboard.press("ArrowDown");
      await page.keyboard.press("End");
      await page.keyboard.type(" AS w");
      await page.keyboard.press("Escape");
      const barShown = await page.waitForFunction(() => [...document.querySelectorAll(".monaco-editor .margin-view-overlays .cldr.q-qd-mod")].some((el) => el.getBoundingClientRect().width > 0), { timeout: 5_000 }).then(() => true, () => false);
      await shot(`25g-${key}-quick-diff-bar`);
      if (!barShown) return fail("no blue bar beside the changed line");
      const [bar] = await bars("q-qd-mod");
      if (bar.w > 6) fail(`the bar is ${bar.w}px wide (4 px: the folding arrow beside it keeps its clicks)`);
      if ((await bars("q-qd-add")).length || (await bars("q-qd-del")).length) fail("a changed line also shows an added or removed mark");
      await page.mouse.click(bar.x + 2, bar.y + bar.h / 2);
      const counter = () => page.evaluate(() => document.querySelector("[data-q-modal-box] [role=status]")?.textContent ?? "");
      const onChange = await page.waitForFunction(() => document.querySelector("[data-q-modal-box] [role=status]")?.textContent === "Change 1 of 1", { timeout: 10_000 }).then(() => true, () => false);
      if (!onChange) return fail(`a click on the bar did not open the compare on its change: ${await counter() || await openDialogText()}`);
      const summary = await page.evaluate(() => document.querySelector("[data-q-diff-shown]")?.textContent ?? "");
      if (summary !== "+1 −1 · 1 change") fail(`the summary reads "${summary}", not "+1 −1 · 1 change"`);
      const words = await page.waitForFunction(() => !!document.querySelector(".monaco-diff-editor .q-diff-word-insert"), { timeout: 3_000 }).then(() => true, () => false);
      if (!words) fail("the changed words are not underlined");
      await sleep(400);
      await shot(`25h-${key}-compare-side-by-side-dark`);
      await clickButton("Inline");
      await sleep(600);
      await shot(`25i-${key}-compare-inline-dark`);
      await clickButton("Side by side");
      await page.evaluate(() => window.__bench.themeMode("light"));
      await sleep(800);
      await shot(`25j-${key}-compare-side-by-side-light`);
      await page.evaluate(() => window.__bench.themeMode("dark"));
      await sleep(600);
      // The revert arrow (Side by side) puts the server's line back into the tab.
      const arrow = await page.waitForSelector(".monaco-diff-editor .revertButton", { timeout: 5_000 }).then(() => true, () => false);
      if (!arrow) fail("no revert arrow beside the change");
      else {
        await page.evaluate(() => document.querySelector(".monaco-diff-editor .revertButton")?.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true })));
        const back = await page.waitForFunction((t) => window.__bench.editorText() === t, { timeout: 5_000 }, server).then(() => true, () => false);
        if (!back) fail(`the revert arrow did not put the server's text back: ${JSON.stringify(await page.evaluate(() => window.__bench.editorText()))}`);
      }
      await page.evaluate(() => document.querySelector("[data-q-modal-box] [data-modal-cancel]")?.click());
      await page.waitForFunction(() => !document.querySelector("[data-q-modal-box]"), { timeout: 5_000 }).catch(() => fail("the compare did not close"));
      const gone = await page.waitForFunction(() => ![...document.querySelectorAll(".monaco-editor .margin-view-overlays .cldr.q-qd")].some((el) => el.getBoundingClientRect().width > 0), { timeout: 5_000 }).then(() => true, () => false);
      if (!gone) fail("the bar stays after the change was reverted");
      // The same text as the server: a toast, and no dialog.
      await clickButton("⇄ Compare with server");
      const said = await page.waitForFunction(() => document.body.innerText.includes("in this tab matches the server."), { timeout: 10_000 }).then(() => true, () => false);
      if (!said) fail(`no "matches the server" toast for an unchanged tab: ${await openDialogText()}`);
      if (await page.evaluate(() => !!document.querySelector("[data-q-modal-box]"))) fail("a compare dialog opened for an unchanged tab");
      await shot(`25k-${key}-compare-matches`);
    } finally {
      // Also after a failure above: the next SQLite steps start from the tab they used, with no dialog open, in dark.
      await page.evaluate(() => window.__bench.themeMode("dark"));
      await closeDialogs();
      await page.evaluate((t) => window.__bench.closeTabs([t]), opened.tabId);
      if (opened.before) await page.evaluate((t) => window.__bench.activate(t), opened.before);
      await sleep(500);
    }
  };

  /**
   * Run's mark (src/editor/runScope.ts, owner report 2026-12-20): hovering Run marks what it runs in one look, with a
   * selection or without: the text itself (never a full-width band), a gutter bar on each of its lines, and the only fill
   * there (the selection and current line step aside, so nothing is stacked); after a press it does not come back while
   * the pointer rests on Run. Screenshots here keep captureBeyondViewport off: its resize moves the top bar under a
   * resting pointer, which is a real leave and enter.
   */
  const runMarkLooksTheSame = async (key) => {
    console.log(`[step] ${key}: Run's mark`);
    const run = 'button[aria-keyshortcuts][aria-label^="Run"]';
    const away = () => page.mouse.move(700, 860);
    // The tab's own editor (in its editor column), never another one that shows the same text (a dialog, a peek view).
    const read = () => page.evaluate(() => {
      const ed = [...document.querySelectorAll("[data-q-editor-column] .monaco-editor")].find((x) => x.offsetParent && x.querySelector(".view-lines")?.textContent?.includes("run_mark_probe"));
      if (!ed) return null;
      const box = (el) => { const r = el.getBoundingClientRect(); return { x: Math.round(r.left), y: Math.round(r.top), w: Math.round(r.width), h: Math.round(r.height) }; };
      const shown = (s) => [...ed.querySelectorAll(s)].filter((el) => el.getBoundingClientRect().width > 0);
      const sel = shown(".selected-text");
      return {
        flagged: ed.hasAttribute("data-q-run-preview"),
        marks: shown(".q-run-scope, .q-run-scope-prod").map(box),
        bars: shown(".margin-view-overlays .q-run-scope-bar").map(box),
        selection: sel.map(box),
        selectionFill: sel.map((el) => getComputedStyle(el).backgroundColor),
        currentLineFill: shown(".view-overlays .current-line").map((el) => getComputedStyle(el).backgroundColor),
        content: box(ed.querySelector(".lines-content") ?? ed),
        width: ed.querySelector(".overflow-guard")?.getBoundingClientRect().width ?? ed.getBoundingClientRect().width,
      };
    });
    const clear = "rgba(0, 0, 0, 0)";
    const missing = (step) => errors.push(`${key}: Run's mark: no editor holding the probe text ${step}`);
    await page.evaluate(() => window.__bench.setEditorText("SELECT * FROM t\nWHERE id = 1;\n\nSELECT 2 AS run_mark_probe;"));
    await page.evaluate(() => {
      const ed = [...document.querySelectorAll(".monaco-editor")].find((x) => x.offsetParent && x.querySelector(".view-lines")?.textContent?.includes("run_mark_probe"));
      ed?.querySelector("textarea")?.focus();
    });
    // The selection "id = 1;" on line 2: Ctrl+Home, Down, six to the right, Shift+End.
    await page.keyboard.down("Control"); await page.keyboard.press("Home"); await page.keyboard.up("Control");
    await page.keyboard.press("ArrowDown");
    for (let i = 0; i < 6; i++) await page.keyboard.press("ArrowRight");
    await page.keyboard.down("Shift"); await page.keyboard.press("End"); await page.keyboard.up("Shift");
    await page.hover(run);
    await sleep(400);
    const withSel = await read();
    await page.screenshot({ path: path.join(out, "25e-sqlite-run-mark-selection.png"), captureBeyondViewport: false });
    if (!withSel) missing("with a selection");
    else {
      const [m] = withSel.marks;
      const [s] = withSel.selection;
      if (withSel.marks.length !== 1 || !s || m.x !== s.x || m.w !== s.w || m.y !== s.y || m.h !== s.h) errors.push(`${key}: Run's mark over a selection is not the selection exactly: ${JSON.stringify({ marks: withSel.marks, selection: withSel.selection })}`);
      if (withSel.bars.length !== 1 || withSel.bars[0].y !== s?.y) errors.push(`${key}: Run's mark over a one-line selection has no gutter bar on that line: ${JSON.stringify(withSel.bars)}`);
      if (!withSel.flagged || withSel.selectionFill.some((c) => c !== clear)) errors.push(`${key}: the selection was not stepped aside under Run's mark (fill stacked): ${JSON.stringify(withSel.selectionFill)}`);
    }
    await away();
    await sleep(300);
    const left = await read();
    if (!left) missing("after the pointer left Run");
    if (left?.flagged || left?.marks.length) errors.push(`${key}: Run's mark stayed after the pointer left Run: ${JSON.stringify(left)}`);
    // A selection from line 2 to the end, over the blank line 3: the mark has a box there too, as the selection has.
    await page.keyboard.down("Control"); await page.keyboard.press("Home"); await page.keyboard.up("Control");
    await page.keyboard.press("ArrowDown");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("End"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.hover(run);
    await sleep(400);
    const over = await read();
    if (!over) missing("with a selection over a blank line");
    else if (over.marks.length !== 3 || over.marks.some((b) => b.w < 2)) errors.push(`${key}: Run's mark over a selection of lines 2 to 4 has no box on the blank line 3: ${JSON.stringify(over.marks)}`);
    await away();
    await sleep(300);
    // Without a selection: the whole script, as its text on each line (the empty line 3 holds none), never a full band.
    await page.keyboard.down("Control"); await page.keyboard.press("Home"); await page.keyboard.up("Control");
    await page.hover(run);
    await sleep(400);
    const all = await read();
    await page.screenshot({ path: path.join(out, "25f-sqlite-run-mark-script.png"), captureBeyondViewport: false });
    if (!all) missing("without a selection");
    else {
      if (all.marks.length !== 3 || all.marks.some((b) => b.w >= all.width * 0.5)) errors.push(`${key}: Run's mark over the script is not its text on lines 1, 2 and 4 (a full-width band?): ${JSON.stringify(all.marks)} in ${all.width}px`);
      if (all.bars.length !== 4) errors.push(`${key}: Run's mark over 4 lines has ${all.bars.length} gutter bars`);
      if (!all.flagged || all.currentLineFill.some((c) => c !== clear)) errors.push(`${key}: the current line was not stepped aside under Run's mark: ${JSON.stringify(all.currentLineFill)}`);
    }
    // A press: the mark goes and stays away while the pointer rests on Run, through the run.
    await page.click(run);
    await sleep(1500);
    const pressed = await read();
    if (!pressed) missing("after Run was pressed");
    if (pressed?.flagged || pressed?.marks.length) errors.push(`${key}: Run's mark came back after Run was pressed, with the pointer still on it: ${JSON.stringify(pressed?.marks)}`);
    await away();
    await sleep(300);
  };

  /** Many result sets on a file engine (chips overflow S4): 10 SELECTs run for real, then the chip checks. */
  const manyResultSetsOn = async (key) => {
    console.log(`[step] ${key}: many result sets (10 SELECTs)`);
    await closeDialogs();
    const sql = Array.from({ length: 10 }, (_, i) => `SELECT ${i + 1} AS n;`).join("\n");
    if (!(await page.evaluate((x) => window.__bench.setEditorText(x), sql))) errors.push(`${key}: many result sets: no editor to put the SELECTs in`);
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.press("Escape");
    await page.keyboard.press("F5");
    const arrived = await page.waitForFunction(() => !!document.querySelector('[data-q-results] [data-q-chip="s9"]') && document.querySelectorAll('[data-q-results] [role=tablist] [data-q-chip]').length === 10, { timeout: 20_000 }).then(() => true, () => false);
    if (!arrived) errors.push(`${key}: many result sets: 10 SELECTs did not give 10 result set chips: ${await page.evaluate(() => [...document.querySelectorAll("[data-q-chip]")].map((c) => c.getAttribute("data-q-chip")).join(" "))}`);
    else await checkManyChips(`${key}: many result sets`);
  };

  /**
   * S0 of the two-row top bar plan (ARCHITECTURE §7): select two lines, Ctrl+/ (the
   * selection stays), F5. Nothing runs and a toast says why; with the selection gone the whole script, now only
   * comments, runs nothing either. "Nothing runs": the result's run picker keeps the run it showed before.
   */
  const commentsOnlyRunsNothing = async (key) => {
    console.log(`[step] ${key}: F5 on a comments-only selection runs nothing`);
    const fail = (what) => errors.push(`${key}: comments-only F5: ${what}`);
    const runShown = () => page.evaluate(() => document.querySelector("[data-q-run-picker]")?.getAttribute("aria-label") ?? "");
    const toastShown = (text) => page.waitForFunction((t) => document.body.innerText.includes(t), { timeout: 5_000 }, text).then(() => true, () => false);
    await page.evaluate(() => window.__bench.setEditorText("SELECT 41 AS s0_probe;\nSELECT 42 AS s0_probe;"));
    await page.evaluate(() => {
      const ed = [...document.querySelectorAll(".monaco-editor")].find((x) => x.offsetParent && x.querySelector(".view-lines")?.textContent?.includes("s0_probe"));
      ed?.querySelector("textarea")?.focus();
    });
    // Both lines: Ctrl+Home, Shift+Down, Shift+End.
    await page.keyboard.down("Control"); await page.keyboard.press("Home"); await page.keyboard.up("Control");
    await page.keyboard.down("Shift"); await page.keyboard.press("ArrowDown"); await page.keyboard.press("End"); await page.keyboard.up("Shift");
    await page.keyboard.down("Control"); await page.keyboard.press("Slash"); await page.keyboard.up("Control");
    await sleep(300);
    const commented = await page.evaluate(() => window.__bench.editorText());
    if (!/^-- SELECT 41 AS s0_probe;\r?\n-- SELECT 42 AS s0_probe;$/m.test(commented ?? "")) fail(`Ctrl+/ did not comment both lines: ${JSON.stringify(commented)}`);
    const before = await runShown();
    await page.keyboard.press("F5");
    if (!(await toastShown("The selection is only comments. Press Esc, then F5 to run the script."))) fail("no toast after F5 on the commented selection");
    await sleep(1500);
    if ((await runShown()) !== before) fail(`a run started for the commented selection: ${await runShown()} (was ${before})`);
    await shot(`25g-${key}-comments-only-selection`);
    // Esc drops the selection: the whole script is the two commented lines, so it runs nothing either.
    await page.keyboard.press("Escape");
    await page.keyboard.press("F5");
    if (!(await toastShown("The script is only comments, so there is nothing to run."))) fail("no toast after Esc, F5 on a script of comments only");
    await sleep(1500);
    if ((await runShown()) !== before) fail(`a run started for the script of comments only: ${await runShown()} (was ${before})`);
    // One real line in a selection still runs.
    await page.evaluate(() => window.__bench.setEditorText("-- SELECT 41 AS s0_probe;\nSELECT 43 AS s0_ran;"));
    await page.evaluate(() => {
      const ed = [...document.querySelectorAll(".monaco-editor")].find((x) => x.offsetParent && x.querySelector(".view-lines")?.textContent?.includes("s0_ran"));
      ed?.querySelector("textarea")?.focus();
    });
    await page.keyboard.down("Control"); await page.keyboard.press("Home"); await page.keyboard.up("Control");
    await page.keyboard.down("Shift"); await page.keyboard.press("ArrowDown"); await page.keyboard.press("End"); await page.keyboard.up("Shift");
    await page.keyboard.press("F5");
    await page.waitForFunction((b) => (document.querySelector("[data-q-run-picker]")?.getAttribute("aria-label") ?? "") !== b, { timeout: 15_000 }, before)
      .catch(() => fail("a selection holding one real statement and a commented line did not run"));
    await sleep(500);
    await page.keyboard.press("Escape");
  };

  /** A file engine's critical workflow: profile on a picked empty file with writes allowed → execute → grid edit → import → a refusal. */
  const fileEngine = async (e) => {
    console.log(`[step] ${e.label} file database`);
    const dbFile = path.join(out, `smoke-empty.${e.ext}`);
    writeFileSync(dbFile, "");
    await closeDialogs();
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.waitForFunction(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
      .catch(() => errors.push(`${e.key}: command palette did not open`));
    await page.keyboard.type("New connection profile");
    await sleep(300);
    await page.keyboard.press("Enter");
    await page.waitForSelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]', { timeout: 10_000 }).catch(() => errors.push(`${e.key}: the profile editor did not open`));
    await sleep(800); // system.engines answers: the picker then offers the exposed engines
    // A new profile names no server type and no environment: both are chosen here, then the name (shown once a type is).
    await page.click('[role="dialog"] button[role="combobox"][aria-label="Server type"]');
    const offered = await page.waitForFunction((label) => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim() === label), { timeout: 5_000 }, e.label).then(() => true, () => false);
    if (!offered) errors.push(`${e.key}: the engine picker does not offer ${e.label} in a default build: ${await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].map((o) => o.textContent?.trim()).join(", "))}`);
    // CockroachDB, TiDB and ClickHouse left the hidden-engine flag on 2026-12-14, Cassandra on 2026-12-25: a default build offers them.
    for (const name of ["CockroachDB", "TiDB", "ClickHouse", "Apache Cassandra"])
      if (!(await page.evaluate((n) => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith(n)), name))) errors.push(`${e.key}: the picker does not offer ${name} in a default build`);
    if (!(await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].some((o) => o.textContent?.trim().startsWith("Oracle Database"))))) errors.push(`${e.key}: the picker does not offer Oracle in a default build`);
    await page.evaluate((label) => [...document.querySelectorAll('[role="option"]')].find((o) => o.textContent?.trim() === label)?.click(), e.label);
    await page.waitForFunction(() => [...document.querySelectorAll('[role="dialog"] button')].some((b) => b.textContent === "Pick file…"), { timeout: 5_000 })
      .catch(() => errors.push(`${e.key}: the file section did not appear`));
    await page.evaluate(() => {
      const label = [...document.querySelectorAll('[role="dialog"] label')].find((l) => l.textContent?.trim() === "Name");
      const name = label?.htmlFor ? document.getElementById(label.htmlFor) : null;
      name?.focus();
      name?.select?.();
    });
    await page.keyboard.type(`Smoke ${e.label}`);
    await page.evaluate(() => document.querySelector('[role="dialog"] button[aria-pressed][aria-label="Local"]')?.click());
    const [dbChooser] = await Promise.all([
      page.waitForFileChooser({ timeout: 10_000 }),
      clickButton("Pick file…"),
    ]).catch((err) => { errors.push(`${e.key}: file chooser: ${err.message}`); return []; });
    if (dbChooser) {
      await dbChooser.accept([dbFile]);
      await page.waitForFunction((name) => document.querySelector('[data-testid="picked-file"]')?.textContent?.trim() === name, { timeout: 10_000 }, path.basename(dbFile))
        .catch(() => errors.push(`${e.key}: the staged database was not shown as the picked file`));
      await clickButton("Allow writes…");
      await page.waitForFunction(() => document.querySelector('[role="dialog"]')?.textContent?.includes("Writes allowed"), { timeout: 5_000 })
        .catch(() => errors.push(`${e.key}: Allow writes… did not report write access`));
      await shot(`${e.shot}-${e.key}-profile`);
      await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.trim() === "Save")?.click());
      await page.waitForFunction(() => !document.querySelector('[role="dialog"] button[role="combobox"][aria-label="Server type"]'), { timeout: 10_000 })
        .catch(async () => errors.push(`${e.key}: the profile did not save: ${await openDialogText()}`));
      const sqliteProfile = await page.evaluate((name) => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === name)), `Smoke ${e.label}`);
      if (!sqliteProfile) errors.push(`${e.key}: the saved profile is not in profile.list`);
      else if (sqliteProfile.engine !== e.engine || sqliteProfile.location !== "file" || !sqliteProfile.file?.grantId) errors.push(`${e.key}: the saved profile is not a file profile: ${JSON.stringify({ engine: sqliteProfile.engine, location: sqliteProfile.location, file: !!sqliteProfile.file })}`);
      if (sqliteProfile) {
        await page.evaluate((id) => window.__bench.useProd(id, ""), sqliteProfile.id);
        await sleep(1000);
        await page.click(".monaco-editor .view-lines");
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type(e.setup);
        await page.keyboard.press("Escape");
        await page.keyboard.press("F5");
        await page.waitForFunction(() => /\b2 rows\b/.test(document.body.innerText), { timeout: 20_000 })
          .catch(async () => errors.push(`${e.key}: the grid did not show 2 rows: ${await page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent?.slice(0, 300) ?? document.body.innerText.slice(-300))}`));
        await sleep(500);
        await shot(`${e.shot}a-${e.key}-results`);
        // The script created the table it reads, so the cached metadata did not hold it when the SELECT ran. The verdict
        // is decided again once the metadata was read after the run (query.resultEdit): Edit appears on this very result,
        // without running again — it used to stay read-only until a second run.
        await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 })
          .catch(async () => errors.push(`${e.key}: Edit did not appear for the table the script itself created: ${await page.evaluate(() => document.querySelector("[data-q-edit-toggle]")?.getAttribute("title") ?? "no toggle")}`));
        if (e.key === "sqlite") await runMarkLooksTheSame(e.key);
        if (e.key === "sqlite") await commentsOnlyRunsNothing(e.key);
        if (e.key === "sqlite") await compareWithServerStep(e.key);
        if (e.key === "sqlite") await manyResultSetsOn(e.key);
        // Grid edit on SQLite (dynamically typed column v): applied, then read from the file outside Querithm, on a result
        // of a run of its own.
        await sleep(1500);
        const runBefore = await page.evaluate(() => document.querySelector("[data-q-run-picker]")?.getAttribute("aria-label") ?? "");
        await page.click(".monaco-editor .view-lines");
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type("SELECT id, v FROM t ORDER BY id;");
        await page.keyboard.press("Escape");
        await page.keyboard.press("F5");
        // The first run's Edit is enabled too (its verdict was decided again after it), so wait for this run to be the
        // one shown first: Edit clicked on the first run's result ended as this run's arrived (CI run 45025756103, DuckDB).
        await page.waitForFunction((before) => (document.querySelector("[data-q-run-picker]")?.getAttribute("aria-label") ?? "") !== before
          && !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 }, runBefore)
          .catch(() => errors.push(`${e.key}: the grid Edit button did not appear (the keyed table should be editable)`));
        await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
        await page.waitForFunction(() => document.body.innerText.includes("Type or double-click to edit"), { timeout: 5_000 }).catch(() => errors.push(`${e.key}: grid edit bar did not appear`));
        await sleep(1000);
        const sqGrid = await page.evaluate(() => {
          const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
          return c ? { x: c.left, y: c.top } : null;
        });
        if (sqGrid) {
          // v of the first row; the grid has focus after it (keys typed before that would reach the editor instead).
          const at = await cursorToColumn(page, sqGrid, "v");
          if (at) errors.push(`${e.key}: ${at}`);
          // Typing opens the grid's overlay editor (glide's .gdg-input) over the selected cell with what was typed.
          await page.keyboard.type("edited");
          const editorText = await page.waitForFunction(() => document.querySelector(".gdg-input")?.value, { timeout: 5_000 }).then((h) => h.jsonValue(), () => null);
          if (editorText !== "edited") errors.push(`${e.key}: the grid cell editor does not hold the typed value (${editorText})`);
          // Evidence for a failure: is the cell editor read-only, and what did staging say at that moment?
          const atOpen = await page.evaluate(async () => ({ readOnly: document.querySelector(".gdg-input")?.readOnly ?? null, inDialog: !!document.activeElement?.closest('[role="dialog"]'), stagings: await window.__bench.stagingInfo() }));
          await shot(`${e.shot}b-${e.key}-typed`);
          await page.keyboard.press("Enter");
          const staged = await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).then(() => true, () => false);
          if (!staged) {
            await shot(`${e.shot}c-${e.key}-not-staged`);
            errors.push(`${e.key}: grid edit was not staged; at open: ${JSON.stringify({ readOnly: atOpen.readOnly, inDialog: atOpen.inDialog, t: atOpen.stagings.find((x) => x.table === "t") })}`);
          } else {
            await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply")?.click());
            await sleep(500);
            await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply changes")?.click());
            await sleep(1500);
            await shot(`${e.shot}c-${e.key}-edited`);
            await closeDialogs();
            // A second edit with no click on a cell: a real press of Apply took the focus, and what was typed next went
            // nowhere (owner's report, 2026-12-28). The first Enter moved the selection to the second row.
            const pressApply = async () => {
              const at = await page.evaluate(() => {
                const b = [...document.querySelectorAll("button")].find((x) => x.offsetParent && x.textContent === "Apply")?.getBoundingClientRect();
                return b ? { x: b.left + b.width / 2, y: b.top + b.height / 2 } : null;
              });
              if (at) await page.mouse.click(at.x, at.y);
              return !!at && page.waitForFunction(() => /applied/.test(document.querySelector("[data-q-edit-counts]")?.textContent ?? ""), { timeout: 10_000 }).then(() => true, () => false);
            };
            const typeNext = async (text) => {
              await page.keyboard.type(text);
              const open = await page.waitForFunction((t) => document.querySelector(".gdg-input")?.value === t, { timeout: 5_000 }, text).then(() => true, () => false);
              if (open) await page.keyboard.press("Enter");
              return open && page.waitForFunction(() => document.querySelector("[data-q-edit-counts]")?.textContent?.includes("1 changed"), { timeout: 5_000 }).then(() => true, () => false);
            };
            // The first Apply above is a click sent to the button, which moves no focus: "again" is applied with the mouse.
            if (!(await typeNext("again")) || !(await pressApply())) errors.push(`${e.key}: a second edit was not staged and applied`);
            else if (!(await typeNext("third")) || !(await pressApply())) errors.push(`${e.key}: an edit typed right after Apply was pressed, with no click on a cell, was not staged and applied`);
            // The bridge works on its own copy of the picked file: read the value back through Querithm (the grid's row count).
            const rowsOf = async (sql, n, what) => {
              await page.click(".monaco-editor .view-lines");
              await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
              await page.keyboard.type(sql);
              await page.keyboard.press("Escape");
              await page.keyboard.press("F5");
              const ok = await page.waitForFunction((k) => new RegExp(`\\b${k} rows\\b`).test(document.body.innerText), { timeout: 15_000 }, n).then(() => true, () => false);
              if (!ok) errors.push(`${e.key}: ${what}`);
            };
            await rowsOf("SELECT * FROM t WHERE v IN ('edited', 'third');", 2, "the applied edits are not in the database");
            const csv = path.join(out, `smoke_import_${e.key}.csv`);
            writeFileSync(csv, "id,name,amount,born\n1,Alpha,1.50,2026-10-21\n2,Beta,2.25,2026-10-22\n3,Gamma,,\n");
            await importOnActiveTab(e.key, csv, () => "3");
            await rowsOf(`SELECT * FROM smoke_import_${e.key};`, 3, "the imported table does not hold 3 rows");
          }
        } else errors.push(`${e.key}: editable grid canvas not found`);
        // Postfix completion and Surround with (completion Phase 2 slice 6) in the real editor: a word after `v.` rewrites
        // the column, and the selection goes into a snippet with its indentation.
        const retype = async (sql) => {
          await page.click(".monaco-editor .view-lines");
          await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
          await page.keyboard.type(sql);
        };
        const editorHas = (want, what) => page.waitForFunction((w) => [...document.querySelectorAll(".monaco-editor .view-line")].sort((a, b) => parseInt(a.style.top) - parseInt(b.style.top))
          .map((l) => l.textContent.replace(/\u00a0/g, " ")).join("\n") === w, { timeout: 5_000 }, want).catch(() => errors.push(`${e.key}: ${what}`));
        await retype("SELECT * FROM t WHERE v.isn");
        await page.waitForFunction(() => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")].some((r) => (r.getAttribute("aria-label") ?? "").startsWith("isnull")), { timeout: 5_000 })
          .catch(() => errors.push(`${e.key}: postfix completion did not offer isnull`));
        await page.keyboard.press("Tab");
        await editorHas("SELECT * FROM t WHERE v IS NULL", "Tab on isnull did not rewrite the column");
        await retype("SELECT id\n  FROM t;");
        await page.keyboard.press("Escape");
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.press("K"); await page.keyboard.press("S"); await page.keyboard.up("Control");
        await page.waitForFunction(() => document.activeElement?.getAttribute("aria-label") === "Surround the selection with…", { timeout: 5_000 }).catch(() => errors.push(`${e.key}: Surround with did not open`));
        await page.keyboard.type("Subquery");
        await sleep(200);
        await page.keyboard.press("Enter");
        await editorHas("SELECT *\nFROM (\n    SELECT id\n      FROM t\n) q", "Surround with did not put the selection in a subquery");
        await page.keyboard.press("Escape");
        await page.click(".monaco-editor .view-lines");
        await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
        await page.keyboard.type(e.refused);
        await page.keyboard.press("Escape");
        await page.keyboard.press("F5");
        await page.waitForFunction((reason) => document.querySelector("[data-q-messages]")?.textContent?.includes(reason), { timeout: 15_000 }, e.reason)
          .catch(async () => errors.push(`${e.key}: the refused statement did not show its reason in Messages: ${await page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent?.slice(0, 300) ?? "(no Messages pane)")}`));
        await sleep(300);
        await shot(`${e.shot}d-${e.key}-refused`);
        if (e.compare) {
          // Phase D1: schema compare of the file with itself from its tab (Ctrl+Shift+D prefills the source with the tab's
          // file and session): every object identical, none different. Diffs, rebuilds and data compare are covered by
          // SqliteSchemaCompareTests / SqliteDataCompareTests on temp files.
          await page.click(".monaco-editor .view-lines");
          await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("D"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
          await page.waitForSelector('select[aria-label="Target connection"]', { timeout: 10_000 }).catch(() => errors.push(`${e.key}: schema compare tab did not open`));
          const source = await page.evaluate(() => document.querySelector('select[aria-label="Source connection"]')?.value);
          if (source) {
            if (await page.evaluate(() => !!document.querySelector('[role="note"]'))) errors.push(`${e.key}: schema compare shows a refusal: ${await page.evaluate(() => document.querySelector('[role="note"]')?.textContent)}`);
            await page.select('select[aria-label="Target connection"]', source);
            await page.waitForFunction(() => [...(document.querySelector('select[aria-label="Target database"]')?.options ?? [])].some((o) => o.value === "main"), { timeout: 10_000 })
              .catch(() => errors.push(`${e.key}: schema compare target databases did not load`));
            await page.select('select[aria-label="Target database"]', "main");
            await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
            await page.waitForFunction(() => /Hide identical \(([1-9]\d*)\)/.test(document.body.innerText), { timeout: 60_000 })
              .catch(async () => errors.push(`${e.key}: schema compare found no identical objects: ${(await page.evaluate(() => document.body.innerText)).slice(0, 300)}`));
            if (!(await page.evaluate(() => /Different 0\b/.test(document.body.innerText)))) errors.push(`${e.key}: the file's schema differs from itself`);
            await sleep(400);
            await shot(`${e.shot}e-${e.key}-schema-compare`);
          } else errors.push(`${e.key}: schema compare source was not prefilled from the tab`);
          await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
          await sleep(400);
        }
      }
    }
    await closeDialogs();
  };
  await fileEngine({
    key: "sqlite", label: "SQLite", engine: "sqlite", ext: "sqlite", shot: "25",
    setup: "CREATE TABLE t (id INTEGER PRIMARY KEY, v); INSERT INTO t(v) VALUES (1),('a'); SELECT * FROM t;",
    refused: "ATTACH DATABASE 'other.db' AS other;", reason: "ATTACH and DETACH are not available", compare: true,
  });
  // DuckDB (Phase D3, behind the dev flag): an empty picked file with writes allowed becomes a new database.
  await fileEngine({
    key: "duckdb", label: "DuckDB", engine: "duckDb", ext: "duckdb", shot: "26",
    setup: "CREATE TABLE t (id INTEGER PRIMARY KEY, v VARCHAR); INSERT INTO t VALUES (1, '1'), (2, 'a'); SELECT * FROM t;",
    refused: "COPY t TO 'out.csv';", reason: "COPY … TO writes a file outside the database",
  });
  // MySQL (Phase D2, behind the dev flag): connect → execute → results, then a grid edit applied and read back on the server.
  console.log("[step] MySQL connect, execute, grid edit");
  if (mysqlNow("SELECT 1") !== "1") errors.push("mysql: the mysql84 fixture is not reachable (docker compose up mysql84)");
  else {
    mysqlNow("CREATE DATABASE IF NOT EXISTS q_smoke; DROP TABLE IF EXISTS q_smoke.smoke_t; CREATE TABLE q_smoke.smoke_t (id INT PRIMARY KEY, name VARCHAR(20)); INSERT INTO q_smoke.smoke_t VALUES (1, 'one'), (2, 'two');");
    await closeDialogs();
    await page.evaluate(async (pw) => {
      const b = window.__bench;
      // The fixture's certificate is self-signed: the explicit Required downgrade, as the integration tests take.
      const p = await b.rpc("profile.save", { id: "", name: "Smoke MySQL", engine: "mySql", host: "127.0.0.1", port: 33084, auth: "password", username: "root", environment: "dev", tlsMode: "require", databaseDefault: "q_smoke" });
      await b.useProd(p.id, pw, true);
    }, MYSQL_PW);
    await sleep(2500);
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("SELECT id, name FROM smoke_t ORDER BY id;");
    await page.keyboard.press("Escape");
    await page.keyboard.press("F5");
    await page.waitForFunction(() => /\b2 rows\b/.test(document.body.innerText), { timeout: 20_000 })
      .catch(async () => errors.push(`mysql: the grid did not show 2 rows: ${await page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent?.slice(0, 300) ?? document.body.innerText.slice(-300))}`));
    await page.waitForFunction(() => !!document.querySelector("[data-q-edit-toggle]:not([aria-disabled])"), { timeout: 15_000 })
      .catch(() => errors.push("mysql: the grid Edit button did not appear (the result should be editable)"));
    await page.evaluate(() => document.querySelector("[data-q-edit-toggle]:not([aria-disabled])")?.click());
    await page.waitForFunction(() => document.body.innerText.includes("Type or double-click to edit"), { timeout: 5_000 }).catch(() => errors.push("mysql: grid edit bar did not appear"));
    await sleep(500);
    const myGrid = await page.evaluate(() => {
      const c = document.querySelector("[data-q-grid-edit] canvas")?.getBoundingClientRect();
      return c ? { x: c.left, y: c.top } : null;
    });
    if (myGrid) {
      const at = await cursorToColumn(page, myGrid, "name"); // name of the first row
      if (at) errors.push(`mysql: ${at}`);
      await page.keyboard.press("Enter");
      await page.waitForFunction(() => document.activeElement?.tagName === "TEXTAREA" && !document.activeElement.closest(".monaco-editor"), { timeout: 5_000 })
        .catch(() => errors.push("mysql: grid cell editor did not open"));
      await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
      await page.keyboard.type("uno");
      await sleep(200);
      await page.keyboard.press("Enter");
      await page.waitForFunction(() => document.body.innerText.includes("1 changed"), { timeout: 5_000 }).catch(() => errors.push("mysql: grid edit was not staged"));
      await shot("26-mysql-staged");
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply")?.click());
      await sleep(500);
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Apply changes")?.click());
      let applied = "";
      for (let i = 0; i < 50 && (applied = mysqlNow("SELECT name FROM q_smoke.smoke_t WHERE id = 1")) !== "uno"; i++) await sleep(200);
      if (applied !== "uno") errors.push(`mysql: the applied edit did not reach the server (name = ${applied}): ${await openDialogText()}`);
      await shot("26a-mysql-applied");
      await closeDialogs();
      mkdirSync(path.join(out, "mysql"), { recursive: true });
      const csv = path.join(out, "mysql", "smoke_import.csv"); // the wizard names the table after the file
      writeFileSync(csv, "id,name,amount,born\n1,Alpha,1.50,2026-10-21\n2,Beta,2.25,2026-10-22\n3,Gamma,,\n");
      await importOnActiveTab("mysql", csv, () => mysqlNow("SELECT COUNT(*) FROM q_smoke.smoke_import"));
    } else errors.push("mysql: editable grid canvas not found");
    await closeDialogs();

    // Find usages and the rename preview on a MySQL column (MySqlReferenceFinder).
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.press("A"); await page.keyboard.up("Control");
    await page.keyboard.type("SELECT t.name FROM smoke_t t");
    await page.keyboard.press("Escape");
    await page.keyboard.press("Home");
    for (let i = 0; i < 10; i++) await page.keyboard.press("ArrowRight");
    await page.keyboard.down("Shift"); await page.keyboard.press("F12"); await page.keyboard.up("Shift");
    await page.waitForFunction(() => (document.querySelector("[data-q-usages]")?.textContent ?? "").includes("Usages of column") && document.querySelectorAll("[data-q-usage-hit]").length > 0, { timeout: 20_000 })
      .catch(() => errors.push("mysql: find usages did not list the column's usages"));
    await sleep(400);
    await shot("26b-mysql-usages");
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.press("Home");
    for (let i = 0; i < 10; i++) await page.keyboard.press("ArrowRight");
    await page.keyboard.press("F2");
    await page.waitForSelector('input[aria-label="New name"]', { timeout: 10_000 }).catch(() => errors.push("mysql: rename dialog did not open"));
    if (await page.$('input[aria-label="New name"]')) {
      await page.keyboard.type("label");
      await page.waitForFunction(() => (document.querySelector("[data-q-rename-objects]")?.textContent ?? "").length > 0, { timeout: 20_000 })
        .catch(() => errors.push("mysql: rename preview did not appear"));
      await sleep(500);
      await shot("26c-mysql-rename");
      await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent === "Cancel")?.click());
      await sleep(300);
    }

    // Schema compare: the tab's database (q_smoke) against the fixture's querithm database on the same server.
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("D"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await page.waitForSelector('select[aria-label="Target connection"]', { timeout: 10_000 }).catch(() => errors.push("mysql: schema compare tab did not open"));
    const mySource = await page.evaluate(() => document.querySelector('select[aria-label="Source connection"]')?.value);
    if (mySource) {
      await page.select('select[aria-label="Target connection"]', mySource);
      await page.waitForFunction(() => [...(document.querySelector('select[aria-label="Target database"]')?.options ?? [])].some((o) => o.value === "querithm"), { timeout: 10_000 })
        .catch(() => errors.push("mysql: schema compare target databases did not load"));
      await page.select('select[aria-label="Target database"]', "querithm");
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
      await page.waitForFunction(() => document.querySelectorAll("[data-q-compare-item]").length > 0, { timeout: 30_000 }).catch(() => errors.push("mysql: schema compare returned no items"));
      await sleep(600);
      await shot("26d-mysql-schema-compare");
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Migration")?.click());
      await page.waitForFunction(() => [...document.querySelectorAll(".monaco-editor .view-lines")].some((v) => v.textContent?.replace(/\u00a0/g, " ").includes("Querithm schema migration")), { timeout: 15_000 })
        .catch(() => errors.push("mysql: schema migration script did not appear"));
      await sleep(400);
    } else errors.push("mysql: schema compare source was not prefilled from the tab");
    await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
    await sleep(400);

    // Data compare: a query that changes every even row's name against the table it reads.
    await page.click(".monaco-editor .view-lines");
    await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
    await sleep(300);
    await page.keyboard.type("Data compare");
    await sleep(300);
    await page.keyboard.press("Enter");
    await page.waitForSelector('select[aria-label="Source kind"]', { timeout: 10_000 }).catch(() => errors.push("mysql: data compare tab did not open"));
    if (await page.$('select[aria-label="Source kind"]')) {
      await page.select('select[aria-label="Source kind"]', "query");
      await page.waitForSelector('textarea[aria-label="Source query"]', { timeout: 5_000 });
      await page.type('textarea[aria-label="Source query"]', "SELECT id, CASE WHEN id % 2 = 0 THEN CONCAT(name, '!') ELSE name END AS name FROM smoke_t");
      await page.type('input[aria-label="Key columns"]', "id");
      await page.type('input[aria-label="Target table"]', "q_smoke.smoke_t");
      await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent === "Compare")?.click());
      await page.waitForFunction(() => /\d+ ms\b/.test(document.querySelector("[data-q-data-progress]")?.textContent ?? ""), { timeout: 30_000 })
        .catch(() => errors.push("mysql: data compare did not finish"));
      await sleep(600);
      const myDifferent = await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.textContent?.startsWith("Different"))?.textContent ?? "");
      if (!/Different [1-9]/.test(myDifferent)) errors.push(`mysql: data compare found no difference: ${myDifferent}`);
      await shot("26e-mysql-data-compare");
    }
    await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
    await sleep(400);

    // Activity monitor on MySQL (performance_schema): the sessions grid loads and shows this server's sessions.
    const myProfile = await page.evaluate(() => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === "Smoke MySQL")?.id));
    await page.evaluate((id) => window.__bench.openMonitor(id), myProfile);
    await page.waitForSelector('[data-testid="sessions-grid"]', { timeout: 30_000 }).catch(() => errors.push("mysql: the activity monitor did not open"));
    await sleep(2500);
    await shot("26f-mysql-monitor");
    await page.keyboard.down("Control"); await page.keyboard.press("W"); await page.keyboard.up("Control");
    await sleep(400);
    await closeDialogs();
  }
  // Light theme.
  await page.evaluate(() => { document.documentElement.dataset.theme = "light"; });
  await sleep(300);
  await shot("07-light");
  // Font start cache (querithm.fontBoot, src/app/fontEffects.ts): a size changed by Ctrl+wheel is kept for the next
  // start, and after a reload the editor is drawn at that size from its first frame, never the default first and then
  // a switch when the settings load. It reloads the page, so only the sidecar crash comes after it. The size is put back.
  {
    console.log("[step] Font start cache: the kept size is drawn from the first frame after a reload");
    await page.evaluate(() => [...document.querySelectorAll("button")].find((b) => b.getAttribute("aria-label")?.startsWith("Close Activity"))?.click());
    await sleep(400);
    await closeDialogs();
    const e0 = await editorFontPx();
    if (e0 === null) errors.push("font start cache: no editor on screen");
    else {
      await ctrlWheel("editor", -100);
      const e1 = await settlesAt(editorFontPx, e0 + 1);
      if (e1 !== e0 + 1) errors.push(`font start cache: Ctrl+wheel left the editor at ${e1} px, expected ${e0 + 1}`);
      const kept = await settlesAt(() => page.evaluate(() => {
        try { return JSON.parse(localStorage.getItem("querithm.fontBoot") ?? "null")?.editorFontSize ?? null; } catch { return null; }
      }), e0 + 1);
      if (kept !== e0 + 1) errors.push(`font start cache: querithm.fontBoot holds editorFontSize ${kept}, expected ${e0 + 1}`);
      // Every editor font size drawn from the first frame of the next start (rAF from the document's start, 15 s).
      await page.evaluateOnNewDocument(() => {
        const seen = [];
        window.__smokeEditorPx = seen;
        const t0 = performance.now();
        const poll = () => {
          const v = document.querySelector(".monaco-editor .view-lines");
          if (v) {
            const px = getComputedStyle(v).fontSize;
            if (seen.at(-1) !== px) seen.push(px);
          }
          if (performance.now() - t0 < 15_000) requestAnimationFrame(poll);
        };
        requestAnimationFrame(poll);
      });
      await page.reload({ waitUntil: "domcontentloaded" });
      await page.waitForFunction(() => window.__bench?.ready === true, { timeout: 30_000 }).catch(() => errors.push("font start cache: the app was not ready after the reload"));
      await page.waitForSelector(".monaco-editor .view-lines", { timeout: 30_000 }).catch(() => errors.push("font start cache: no editor after the reload"));
      await sleep(3_000); // the settings load and the fonts are applied meanwhile
      const seen = await page.evaluate(() => window.__smokeEditorPx ?? []);
      if (!seen.length) errors.push("font start cache: no editor font was seen after the reload");
      else if (seen.some((px) => px !== `${e0 + 1}px`)) errors.push(`font start cache: after the reload the editor was drawn at ${seen.join(" → ")}, expected ${e0 + 1}px from the first frame`);
      // Back to the size the run started with (the settings are kept in the fixture's store).
      await sleep(WHEEL_PAUSE_MS);
      await ctrlWheel("editor", 100);
      const back = await settlesAt(editorFontPx, e0);
      if (back !== e0) errors.push(`font start cache: Ctrl+wheel down left the editor at ${back} px, expected ${e0} again`);
    }
  }
  // Sidecar crash (L8): a PostgreSQL monitor shows "monitor stopped"; its connection does not outlive the sidecar.
  {
    const pgProfile = await page.evaluate(() => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === "Analytics Cluster")?.id));
    await page.evaluate((id) => window.__bench.openMonitor(id), pgProfile);
    await page.waitForSelector('[data-testid="sessions-grid"]', { timeout: 30_000 }).catch(() => errors.push("PostgreSQL monitor did not open"));
    if (pgNow("SELECT count(*) FROM pg_stat_activity WHERE application_name = 'Querithm Monitor'") === "0") errors.push("PostgreSQL monitor connection not seen on the server");
    const pid = await page.evaluate(() => window.__bench.rpc("system.ping").then((r) => r.pid));
    process.kill(pid);
    await page.waitForFunction(() => document.body.innerText.includes("The sidecar restarted"), { timeout: 15_000 }).catch(() => errors.push("monitor did not report the sidecar restart"));
    await shot("23-monitor-sidecar-restart");
    await sleep(5000);
    const orphans = pgNow("SELECT count(*) FROM pg_stat_activity WHERE application_name = 'Querithm Monitor'");
    if (orphans !== "0") errors.push(`orphan monitor connection after the sidecar died: ${orphans}`);
  }
  } // the full run (not --oracle)
} catch (e) {
  errors.push(`smoke failed: ${e.stack ?? e}`);
} finally {
  for (const b of background) try { b.kill(); } catch { /* ended */ }
  try { await browser?.close(); } catch (e) { errors.push(`closing browser: ${e.message}`); }
  try { preview.kill(); } catch (e) { errors.push(`stopping preview: ${e.message}`); }
  try { bridge.kill(); } catch (e) { errors.push(`stopping bridge: ${e.message}`); }
  await removeWhenGone(bridge, [dataDir]); // the sidecar ends with the bridge and may hold its files a little longer
  for (const db of databasesToDrop) {
    sqlNow(`IF DB_ID(N'${db}') IS NOT NULL BEGIN ALTER DATABASE [${db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [${db}]; END;`, "master");
    if (sqlNow(`SELECT COUNT(*) FROM sys.databases WHERE name = N'${db}'`, "master") !== "0") errors.push(`test database ${db} was not dropped`);
  }
}
console.log(`screenshots in ${out}`);
writeFileSync(path.join(out, "layout-issues.json"), JSON.stringify([...layoutIssues.values()], null, 2));
for (const i of layoutIssues.values())
  errors.push(`layout ${i.kind}: ${i.control}${i.other ? ` ↔ ${i.other}` : ""}${i.detail ? ` (${i.detail})` : ""} — ${i.where.slice(0, 3).join(", ")}${i.where.length > 3 ? ` +${i.where.length - 3} more` : ""}`);
if (errors.length) {
  console.log("ERRORS:\n" + errors.join("\n"));
  process.exit(1);
}
