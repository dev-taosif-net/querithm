// The Cassandra workflow of the UI smoke (smoke-ui.mjs --cassandra, Phase D8), on both nodes of the fixture one after the other:
// 4.1 in plain text and 5.0 over TLS with its certificate checked. On each: the picker offers Cassandra → a profile made in the
// dialog → values the grid must show (list, map, user-defined type, timeuuid, duration) → Tx and Plan off with the reason → an IF
// that is not met → consistency level and tracing → completion, live check, Format → Cancel of a long read and a run after it →
// USE, a table of its own, the explorer's key words → TRUNCATE on Production, which Cancel stops.
import { spawnSync } from "node:child_process";
import path from "node:path";
import { fixturePassword } from "../fixture/fixture-secrets.mjs";
import { authorityFile } from "./harness.mjs";

const NODES = [
  { name: "cassandra41", version: "4.1", port: 19043, tls: false },
  { name: "cassandra50", version: "5.0", port: 19042, tls: true },
];
/** The keyspace the workflow makes, and drops: the fixture's own objects stay as they are, or its next start makes them again. */
const KEYSPACE = "querithm_smoke";
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** The output of a CQL script run by cqlsh in the node's container, outside Querithm; throws when cqlsh fails. */
function cassandraNow(node, cql) {
  const r = spawnSync("docker", ["exec", "-i", `querithm-fixture-${node.name}-1`, "cqlsh", "--cqlshrc=/tmp/querithm/cqlshrc", "--credentials=/tmp/querithm/admin.credentials", "--no-color"],
    { input: `${cql}\n`, encoding: "utf8", timeout: 60_000, env: { ...process.env, MSYS_NO_PATHCONV: "1" } });
  if (r.status !== 0) throw new Error(`cqlsh on ${node.name}: ${r.error?.message ?? r.stderr.trim()}`);
  return r.stdout;
}

/** `s` holds the page and the helpers of smoke-ui.mjs; `s.dir` is a folder that goes with the run. Findings go to `s.errors`. */
export async function cassandraSmoke(s) {
  for (const node of NODES) {
    console.log(`[step] Cassandra ${node.version}: profile, values, refusals, editor, cancel, explorer, production`);
    cassandraNow(node, `DROP KEYSPACE IF EXISTS ${KEYSPACE};`); // left by a run that was killed
    try {
      await walk(s, node);
    } finally {
      try {
        cassandraNow(node, `DROP KEYSPACE IF EXISTS ${KEYSPACE};`);
      } catch (e) {
        s.errors.push(`cassandra ${node.version}: ${KEYSPACE} was not dropped: ${e.message}`); // not thrown: it would hide why the workflow broke off
      }
    }
  }
}

async function walk({ page, errors, shot, closeDialogs, openDialogText, clickButton, dir }, node) {
  const password = fixturePassword("cassandra");
  const fail = (what) => errors.push(`cassandra ${node.version}: ${what}`);
  const screen = (name) => shot(`29${name}-${node.name}`);
  const inPage = (fn, timeout, ...args) => page.waitForFunction(fn, { timeout }, ...args).then(() => true, () => false);
  const says = (text, timeout = 10_000) => inPage((t) => document.body.innerText.replace(/\u00a0/g, " ").includes(t), timeout, text);
  const typeSql = async (sql) => {
    await page.click(".monaco-editor .view-lines");
    if (!(await page.evaluate((x) => window.__bench.setEditorText?.(x), sql))) fail("no editor in front to type in");
  };
  const messages = async () => {
    await page.evaluate(() => document.querySelector('[data-q-panel-tab="messages"]')?.click());
    await page.waitForSelector("[data-q-messages]", { timeout: 5_000 }).catch(() => {});
    return page.evaluate(() => document.querySelector("[data-q-messages]")?.textContent ?? "(no Messages pane)");
  };
  /** The run states the status bar shows from now on, kept by the page: a run may end before the next look at it. */
  const watchRuns = () => page.evaluate(() => {
    window.__smokeRuns?.stop();
    const state = () => document.querySelector("[data-q-run-state]")?.getAttribute("data-q-run-state") ?? null;
    const seen = [];
    let last = state();
    const o = new MutationObserver(() => { const now = state(); if (now !== last) { seen.push(now); last = now; } });
    o.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ["data-q-run-state"] });
    window.__smokeRuns = { seen, stop: () => o.disconnect() };
  });
  /** How the run just started ended: "done", "failed", "cancelled", or null when it has not within `timeout`. */
  const runEnd = async (timeout = 30_000) => {
    const final = await page.waitForFunction(() => {
      const { seen } = window.__smokeRuns;
      return seen.length > 1 && ["done", "failed", "cancelled"].includes(seen.at(-1)) ? seen.at(-1) : false;
    }, { timeout }).then((h) => h.jsonValue(), () => null);
    if (!final) fail(`a run did not end: ${await page.evaluate(() => window.__smokeRuns.seen.join(", "))} ${await openDialogText()}`);
    return final;
  };
  const run = async (sql, want = "done") => {
    await typeSql(sql);
    await watchRuns();
    await page.keyboard.press("F5");
    const got = await runEnd();
    if (got && got !== want) fail(`"${sql.slice(0, 80)}" ended as ${got}, not ${want}: ${(await messages()).slice(0, 400)}`);
    return got;
  };
  /** The grid draws on a canvas; its cells' texts stand in the table it keeps for screen readers. */
  const cellShown = (text, timeout = 10_000) => inPage((t) => [...document.querySelectorAll('[role="gridcell"]')].some((c) => c.textContent === t), timeout, text);
  const cells = () => page.evaluate(() => [...document.querySelectorAll('[role="gridcell"]')].map((c) => c.textContent).join(" | ").slice(0, 600));
  const wantCells = async (what, ...texts) => {
    for (const t of texts) if (!(await cellShown(t))) return fail(`${what}: the grid does not show ${t}: ${await cells()}`);
  };
  const pickFromMenu = async (button, item) => {
    await page.click(button);
    const picked = await inPage((t) => {
      const i = [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((x) => x.textContent?.trim().startsWith(t));
      i?.click();
      return !!i;
    }, 5_000, item);
    if (!picked) fail(`the menu of ${button} has no ${item}`);
  };

  // ---- the profile, made in the dialog
  await closeDialogs();
  await page.click(".monaco-editor .view-lines");
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("P"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  if (!(await inPage(() => document.activeElement?.tagName === "INPUT" && !document.activeElement.closest(".monaco-editor"), 5_000))) fail("the command palette did not open");
  await page.keyboard.type("New connection profile");
  await sleep(300);
  await page.keyboard.press("Enter");
  const serverType = '[role="dialog"] button[role="combobox"][aria-label="Server type"]';
  await page.waitForSelector(serverType, { timeout: 10_000 });
  await sleep(800); // system.engines answers: the picker then offers the exposed engines
  await page.click(serverType);
  const offered = await inPage(() => {
    const o = [...document.querySelectorAll('[role="option"]')].find((x) => x.textContent?.includes("Cassandra"));
    o?.click();
    return !!o;
  }, 5_000);
  if (!offered) throw new Error(`the picker does not offer Cassandra: ${await page.evaluate(() => [...document.querySelectorAll('[role="option"]')].map((o) => o.textContent?.trim()).join(", "))}`);
  if (!(await inPage(() => [...document.querySelectorAll('[role="dialog"] label')].some((l) => l.textContent?.trim() === "Keyspace"), 5_000))) fail("the dialog has no Keyspace field");
  const fill = async (label, value) => {
    const found = await page.evaluate((l) => {
      const el = [...document.querySelectorAll('[role="dialog"] label')].find((x) => x.textContent?.trim() === l);
      const input = el?.htmlFor ? document.getElementById(el.htmlFor) : null;
      input?.focus();
      input?.select?.();
      return !!input;
    }, label);
    if (found) await page.keyboard.type(value);
    else fail(`the dialog has no ${label} field`);
  };
  const save = () => page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.trim() === "Save")?.click());
  const profileName = `Smoke Cassandra ${node.version}`;
  await fill("Name", profileName);
  await fill("Port", String(node.port));
  await fill("Keyspace", "querithm");
  await fill("User name", "querithm");
  await fill("Password", password);
  // One address: Querithm connects to one node.
  await fill("Host", "127.0.0.1, 127.0.0.2");
  await save();
  if (!(await inPage(() => document.querySelector('[role="dialog"]')?.textContent?.includes("Querithm connects to one node. Enter one address."), 5_000))) fail("two addresses in Host were not refused");
  await fill("Host", "127.0.0.1");
  await page.evaluate(() => [...document.querySelectorAll('[role="dialog"] button')].find((b) => b.textContent?.startsWith("Encryption"))?.click());
  const encryption = '[role="dialog"] select[aria-label="Encryption"]';
  await page.waitForSelector(encryption, { timeout: 5_000 });
  const start = await page.$eval(encryption, (e) => `${e.value}: ${e.selectedOptions[0]?.textContent}`);
  if (start !== "default: Default — Verify full (certificate and host name)") fail(`Encryption does not start at Verify full, but at ${start}`);
  if (node.tls) await fill("CA certificate", await authorityFile("127.0.0.1", node.port, path.join(dir, `${node.name}.pem`)));
  else {
    await page.select(encryption, "disable");
    if (!(await inPage(() => document.querySelector('[role="dialog"]')?.textContent?.includes("cross the network as plain text"), 5_000))) fail("Disable did not warn that nothing is encrypted");
  }
  await page.evaluate(() => document.querySelector('[role="dialog"] button[aria-pressed][aria-label="Dev"]')?.click());
  await screen("a-profile");
  await save();
  if (!(await inPage((q) => !document.querySelector(q), 10_000, serverType))) throw new Error(`the profile did not save: ${await openDialogText()}`);
  const profile = await page.evaluate((n) => window.__bench.rpc("profile.list").then((ps) => ps.find((p) => p.name === n)), profileName);
  if (!profile) throw new Error("the saved profile is not in profile.list");
  if (profile.engine !== "cassandra" || profile.tlsMode !== (node.tls ? "default" : "disable") || profile.port !== node.port || profile.databaseDefault !== "querithm" || profile.host !== "127.0.0.1")
    fail(`the saved profile is not the one typed: ${JSON.stringify(profile)}`);
  if (JSON.stringify(profile).includes(password)) fail("the password reached the stored profile");
  await page.evaluate((id, pw) => window.__bench.useProd(id, pw), profile.id, password);

  // ---- Tx and Plan are off, each with its reason
  const offWith = (button, reason) => inPage((q, r) => {
    const b = document.querySelector(q);
    return b?.getAttribute("aria-disabled") === "true" && b.title.includes(r);
  }, 15_000, button, reason);
  if (!(await offWith('button[aria-label^="Begin transaction"]', "Cassandra has no transactions that can be rolled back"))) fail("Tx is not off with its reason");
  if (!(await offWith('button[aria-label^="Plan:"]', "Cassandra has no EXPLAIN"))) fail("Plan is not off with its reason");

  // ---- values
  await run("SELECT id, c_list, c_map, c_udt, c_timeuuid, c_duration FROM all_types WHERE id = 1");
  await wantCells("the values", "[3, 1, 1]", "{'a': 1, 'b': 2}", "{street: 'Main', zip: 12, tags: {'a', 'b'}}", "50554d6e-29bb-11e5-b345-feff819cdc9f", "1y2mo25d5h6m7s8ms9us10ns"); // written as 3w4d: the server keeps days
  await screen("b-values");

  // ---- a condition that is not met: no error, but it is said, and the row that stands there is shown
  await run("INSERT INTO customers (id, name) VALUES (1, 'Smoke') IF NOT EXISTS");
  await wantCells("the failed IF", "Ann");
  const notApplied = await messages();
  if (!notApplied.includes("Not applied: the condition was not met. The result shows the current values.")) fail(`the failed IF is not said: ${notApplied.slice(0, 300)}`);
  await screen("c-not-applied");

  // ---- consistency level and tracing
  const level = () => page.evaluate(() => document.querySelector("[data-q-consistency]")?.getAttribute("data-q-consistency") ?? null);
  if ((await level()) !== "LOCAL_ONE") fail(`the consistency button starts at ${await level()}, not LOCAL_ONE`);
  await page.click("[data-q-consistency]");
  await page.waitForSelector('[role="menu"]', { timeout: 5_000 }).catch(() => fail("the consistency button opened no menu"));
  await screen("d-consistency");
  await page.keyboard.press("Escape");
  await pickFromMenu("[data-q-consistency]", "QUORUM");
  if (!(await inPage(() => document.querySelector("[data-q-consistency]")?.getAttribute("data-q-consistency") === "QUORUM", 5_000))) fail(`the consistency button shows ${await level()} after QUORUM was chosen`);
  await messages();
  const traced = await inPage(() => {
    const b = document.querySelector("[data-q-tracing]");
    if (b?.textContent?.trim() === "Tracing off") b.click();
    return b?.textContent?.trim() === "Tracing on";
  }, 5_000);
  if (!traced) fail("the Tracing switch did not turn on");
  await run("SELECT name FROM customers WHERE id = 1");
  const trace = await messages();
  if (!/Trace: coordinator .+ ms, [\d,]+ events?\./.test(trace)) fail(`a traced run shows no trace: ${trace.slice(0, 400)}`);
  // The level reaches the server: it refuses a SELECT at ANY.
  await pickFromMenu("[data-q-consistency]", "ANY");
  await run("SELECT name FROM customers WHERE id = 1", "failed");
  await pickFromMenu("[data-q-consistency]", "The connection's level");
  if (!(await inPage(() => document.querySelector("[data-q-consistency]")?.getAttribute("data-q-consistency") === "LOCAL_ONE", 5_000))) fail(`the button shows ${await level()} after the connection's level was chosen again`);
  await run("SELECT name FROM customers WHERE id = 1");
  await messages();
  await screen("e-trace");
  await page.evaluate(() => document.querySelector("[data-q-tracing]")?.click());

  // ---- the editor: the partition key first, a read without it marked, Format
  await typeSql("SELECT * FROM sensor_readings WHERE ");
  await page.keyboard.down("Control"); await page.keyboard.press("End"); await page.keyboard.press("Space"); await page.keyboard.up("Control");
  const rows = () => page.evaluate(() => [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")].map((r) => r.getAttribute("aria-label") ?? ""));
  const keyFirst = await inPage(() => {
    const [a, b] = [...document.querySelectorAll(".suggest-widget.visible .monaco-list-row")].map((r) => r.getAttribute("aria-label") ?? "");
    return /^site\b/.test(a ?? "") && /^day\b/.test(b ?? "");
  }, 10_000);
  if (!keyFirst) fail(`completion does not offer the partition key's columns first: ${(await rows()).slice(0, 6).join(" | ")}`);
  await screen("f-completion");
  await page.keyboard.press("Escape");
  await typeSql("SELECT * FROM sensor_readings WHERE sensor = 1;\n");
  await page.keyboard.down("Control"); await page.keyboard.press("End"); await page.keyboard.up("Control");
  if (!(await page.waitForSelector(".monaco-editor .squiggly-warning", { timeout: 10_000 }).then(() => true, () => false))) fail("a read without the partition key got no mark");
  await screen("g-check");
  await typeSql("select name,city from customers where id=1");
  await page.keyboard.down("Control"); await page.keyboard.down("Shift"); await page.keyboard.press("F"); await page.keyboard.up("Shift"); await page.keyboard.up("Control");
  const formatted = "SELECT\n    name,\n    city\nFROM\n    customers\nWHERE\n    id = 1";
  const text = () => page.evaluate(() => window.__bench.editorText()?.replace(/\r\n/g, "\n").trimEnd());
  if (!(await inPage((t) => window.__bench.editorText()?.replace(/\r\n/g, "\n").trimEnd() === t, 10_000, formatted))) fail(`Format gave ${JSON.stringify(await text())}`);

  // ---- Cancel of the read of 1,000,000 rows, and a run after it on the same tab
  await pickFromMenu("[data-q-row-limit]", "No limit");
  await typeSql("SELECT * FROM querithm_bench.rows_1m");
  await watchRuns();
  await page.keyboard.press("F5");
  if (!(await inPage(() => /Executing · [\d,]+ rows/.test(document.querySelector("[data-q-run-state]")?.textContent ?? ""), 20_000))) fail("the long read brought no rows while it ran");
  const t0 = Date.now();
  await page.evaluate(() => document.querySelector('button[aria-label="Cancel the running query"]')?.click());
  const ended = await runEnd(20_000);
  if (ended !== "cancelled") fail(`Cancel ended the long read as ${ended}`);
  else console.log(`  cancelled ${Date.now() - t0} ms after the click`);
  await screen("h-cancelled");
  await page.click("[data-q-row-limit]");
  const limited = await inPage(() => {
    const i = [...document.querySelectorAll('[role="menu"] [role^="menuitem"]')].find((x) => x.textContent?.includes("default"));
    i?.click();
    return !!i;
  }, 5_000);
  if (!limited) fail("the row limit's menu names no default");
  await run("SELECT name FROM customers WHERE id = 2");
  await wantCells("the run after Cancel", "Bob");

  // ---- USE moves the tab to another keyspace; the explorer says each column's part in the key
  await run(`CREATE KEYSPACE ${KEYSPACE} WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1};
USE ${KEYSPACE};
CREATE TABLE readings (sensor uuid, at timestamp, place text static, value double, PRIMARY KEY (sensor, at)) WITH CLUSTERING ORDER BY (at DESC);
INSERT INTO readings (sensor, at, place, value) VALUES (123e4567-e89b-42d3-a456-426614174000, '2026-01-01 08:00:00+0000', 'North mill', 20.5);
INSERT INTO readings (sensor, at, value) VALUES (123e4567-e89b-42d3-a456-426614174000, '2026-01-01 09:00:00+0000', 21.25);`);
  await run("SELECT place, value FROM readings");
  await wantCells("the read in the keyspace that USE chose", "North mill", "21.25");
  /** Clicks a row of this connection in the explorer: the rows between its server and the next. */
  const explorerRow = (label, click, timeout = 15_000) => inPage((name, l, c) => {
    const all = [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')];
    const of = (x) => x.getAttribute("aria-label") ?? "";
    const server = (x) => / Cassandra, (connected|connecting|not connected|connection failed)/.test(of(x));
    const from = all.findIndex((x) => server(x) && of(x).includes(`, ${name}, `));
    if (from < 0) return false;
    const next = all.findIndex((x, i) => i > from && server(x));
    const row = all.slice(from + 1, next < 0 ? undefined : next).find((x) => of(x).startsWith(l));
    if (row && c) row.click();
    return !!row;
  }, timeout, profileName, label, click);
  const tree = () => page.evaluate(() => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].map((x) => x.getAttribute("aria-label")).join(" | ").slice(0, 700));
  // A keyspace made meanwhile is listed after "Refresh databases", as on every engine.
  await page.evaluate((name) => [...document.querySelectorAll('[data-q-explorer] [role="treeitem"]')].find((x) => x.getAttribute("aria-label")?.includes(`, ${name}, `))
    ?.dispatchEvent(new MouseEvent("contextmenu", { bubbles: true, clientX: 60, clientY: 200 })), profileName);
  if (!(await inPage(() => {
    const i = [...document.querySelectorAll('[role="menu"] [role="menuitem"]')].find((x) => x.textContent?.trim().startsWith("Refresh databases"));
    i?.click();
    return !!i;
  }, 5_000))) fail("the server's menu in the explorer has no Refresh databases");
  for (const [row, below] of [[`Database ${KEYSPACE}`, "Tables, 1"], ["Tables, 1", `table ${KEYSPACE}.readings`], [`table ${KEYSPACE}.readings`, "Columns"]]) {
    // A row may be open already (the tab's own keyspace): what stands under it decides, not the click.
    if (await explorerRow(below, false, 1_000)) continue;
    if (!(await explorerRow(row, true))) { fail(`the explorer has no row "${row}": ${await tree()}`); break; }
    if (!(await explorerRow(below, false))) { fail(`the explorer shows no "${below}" under "${row}": ${await tree()}`); break; }
  }
  if (!(await explorerRow("sensor, ", false, 1_000))) await explorerRow("Columns", true);
  for (const row of ["sensor, uuid · partition key 1", "at, timestamp · clustering ↓", "place, text · static", "value, double"])
    if (!(await explorerRow(row, false, 5_000))) fail(`the explorer does not say "${row}": ${await tree()}`);
  await screen("i-explorer");

  // ---- TRUNCATE on Production: the dialog says what it does, and Cancel keeps the rows
  const prod = await page.evaluate((p) => window.__bench.rpc("profile.save", { ...p, id: "", name: p.name.replace("Smoke", "Production"), environment: "prod" }), profile);
  await page.evaluate((id, pw) => window.__bench.useProd(id, pw), prod.id, password);
  await typeSql(`TRUNCATE ${KEYSPACE}.readings`);
  await page.keyboard.press("F5");
  if (!(await says("Destructive statement on PRODUCTION", 15_000))) fail(`TRUNCATE on Production asked nothing: ${await openDialogText()}`);
  const asked = await page.evaluate(() => document.querySelector("[data-q-modal-box]")?.textContent ?? "");
  const reason = `Removes every row of ${KEYSPACE}.readings on all replicas. There is no transaction to roll back.`;
  if (!asked.includes(reason)) fail(`the dialog does not say "${reason}": ${asked.slice(0, 400)}`);
  await screen("j-truncate");
  await page.click("[data-modal-cancel]");
  if (!(await inPage(() => !document.querySelector("[data-q-modal-box]"), 5_000))) fail("Cancel did not close the dialog");
  await sleep(500);
  if (!/^\s*2\s*$/m.test(cassandraNow(node, `SELECT count(*) FROM ${KEYSPACE}.readings;`))) fail("the rows are gone although TRUNCATE was cancelled");
  for (const id of [prod.id, profile.id]) await page.evaluate((x) => window.__bench.disconnect(x), id);
  await closeDialogs();
  await clickButton("Collapse all");
}
