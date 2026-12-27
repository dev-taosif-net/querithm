// Bench hook (§14): QUERITHM_BENCH=1 (or ?bench in the dev bridge) exposes window.__bench so scripts/bench/run.mjs
// can drive the real UI. Each function returns raw samples; the harness computes median/p95 and compares runs.
import { rpc, ipcTimings } from "../ipc/client";
import { streamExecution } from "../ipc/frames";
import { ExecutionData, executionData } from "../results/model";
import { useExecutions } from "../store/executions";
import { trackBusy } from "./busy";
import { useTabs } from "../store/tabs";
import { ask, useUi } from "../store/ui";
import { complete } from "../editor/completion";
import { editorForTab, getModel } from "../editor/editors";
import { quickDiffsFrom, setBaseline } from "../editor/quickDiff";
import { activateTab, cancelQuery, changeConnection, closeTab, enforceResultBudget, newQueryTab, benchMarks, openDefinition, runQuery, workspaceHooks } from "./actions";
import type { ObjectRef, Profile } from "../ipc/contract";
import { shell } from "../ipc/client";
import { useProfiles } from "../store/profiles";
import { useUpdates } from "../store/updates";
import { useConnections } from "../store/connections";
import { snapKey, tabSnapshot, useSnapshots } from "../store/snapshots";
import { completionStats } from "../editor/providers";
import { useSettings, type TabLayout } from "../store/settings";
import { APP_THEMES } from "../theme/appThemes";
import { fontStack, gridMetrics } from "../theme/fonts";
import { cellFont } from "../results/gridScale";
import { useFontStatus } from "./fontEffects";
import { ledgerBench } from "./ledgerStrip";

const raf = () => new Promise<number>((r) => requestAnimationFrame(r));
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

export function bigProcedure(lines: number): string {
  const out: string[] = ["CREATE OR ALTER PROCEDURE dbo.usp_BenchBig @CustomerId int, @StartDate datetime2 = NULL AS", "BEGIN", "SET NOCOUNT ON;"];
  let cte = 0;
  while (out.length < lines - 2) {
    cte++;
    out.push(
      `WITH c${cte} AS (`,
      `    SELECT o.OrderId, o.CustomerId, o.OrderDate, o.TotalAmount FROM dbo.Orders o WHERE o.CustomerId = @CustomerId AND o.OrderDate >= @StartDate`,
      `)`,
      `SELECT c.OrderId, cu.FullName, c.TotalAmount FROM c${cte} c INNER JOIN dbo.Customers cu ON cu.CustomerId = c.CustomerId WHERE c.TotalAmount > ${cte};`,
    );
    if (cte % 7 === 0)
      out.push(
        `MERGE dbo.OrderTotals AS t USING (SELECT CustomerId, SUM(TotalAmount) s FROM dbo.Orders GROUP BY CustomerId) AS s ON t.CustomerId = s.CustomerId`,
        `WHEN MATCHED THEN UPDATE SET t.Total = s.s WHEN NOT MATCHED THEN INSERT (CustomerId, Total) VALUES (s.CustomerId, s.s);`,
      );
  }
  out.push("END;");
  return out.join("\n");
}

/**
 * Metrics 3 / 4 on Oracle (D4 S06): a PL/SQL package body of about `lines` lines — cursor loops over joins, SELECT INTO,
 * MERGE, q'…' literals, DBMS_OUTPUT and exception handlers — ending with its / line.
 */
export function bigPlsqlPackage(lines: number): string {
  const out: string[] = ["CREATE OR REPLACE PACKAGE BODY bench_big AS"];
  let n = 0;
  while (out.length < lines - 2) {
    n++;
    out.push(
      `  PROCEDURE p${n}(p_customer IN NUMBER, p_from IN DATE DEFAULT SYSDATE - 30) IS`,
      `    v_total NUMBER(12, 2) := 0;`,
      `    v_name customers.full_name%TYPE;`,
      `  BEGIN`,
      `    SELECT c.full_name INTO v_name FROM customers c WHERE c.customer_id = p_customer;`,
      `    FOR r IN (SELECT o.order_id, o.total_amount FROM orders o JOIN customers c ON c.customer_id = o.customer_id`,
      `              WHERE o.customer_id = p_customer AND o.order_date >= p_from AND o.note <> q'[it's; done]') LOOP`,
      `      v_total := v_total + r.total_amount;`,
      `      DBMS_OUTPUT.PUT_LINE('order ' || r.order_id || ' for ' || v_name || ': ' || TO_CHAR(r.total_amount, 'FM999G990D00'));`,
      `    END LOOP;`,
      `    MERGE INTO order_totals t USING (SELECT p_customer AS customer_id, v_total AS total FROM dual) s ON (t.customer_id = s.customer_id)`,
      `    WHEN MATCHED THEN UPDATE SET t.total = s.total WHEN NOT MATCHED THEN INSERT (customer_id, total) VALUES (s.customer_id, s.total);`,
      `  EXCEPTION`,
      `    WHEN NO_DATA_FOUND THEN NULL;`,
      `  END p${n};`,
    );
  }
  out.push("END bench_big;", "/");
  return out.join("\n");
}

async function typing(samples = 200, lines = 12_000, dialect: "tsql" | "oracle" = "tsql") {
  // Oracle: the tab is on the active tab's (Oracle) connection, so its model is the oracle language.
  const profileId = dialect === "oracle" ? useTabs.getState().tabs[useTabs.getState().activeId ?? ""]?.profileId : undefined;
  const id = dialect === "oracle"
    ? newQueryTab({ text: bigPlsqlPackage(lines), title: "bench-typing-oracle.sql", profileId })
    : newQueryTab({ text: bigProcedure(lines), title: "bench-typing.sql" });
  await sleep(500);
  const ed = editorForTab(id);
  const model = getModel(id)!;
  ed?.focus();
  const work: number[] = [];
  const toPaint: number[] = [];
  for (let i = 0; i < samples; i++) {
    const line = 4 + ((i * 37) % (lines - 10));
    // Work latency = synchronous edit handling + Monaco's render inside the next frame (vsync wait excluded).
    const t0 = performance.now();
    model.pushEditOperations([], [{ range: { startLineNumber: line, startColumn: 1, endLineNumber: line, endColumn: 1 }, text: "x" }], () => null);
    ed?.setPosition({ lineNumber: line, column: 2 });
    const tSync = performance.now();
    const frameStart = await raf();
    const tEnd = performance.now();
    work.push(tSync - t0 + (tEnd - Math.max(frameStart, tSync)));
    toPaint.push(tEnd - t0);
  }
  return { work, toPaint };
}

/** A tab bound to a made-up object (no server is read): what Explorer → Modify opens, for the quick-diff and compare metrics. */
function benchBoundTab(lines: number, title: string) {
  const text = bigProcedure(lines);
  const id = newQueryTab({
    text, title,
    boundObject: { profileId: "bench", database: "bench", objectId: null, schema: "dbo", name: "usp_BenchBig", kind: "proc", definitionHash: "bench" },
  });
  setBaseline(id, text);
  return { id, text };
}

/**
 * Metric 3qd (§14): typing in a 5,000-line bound procedure with the editor's quick-diff bars on, as metric 3 measures
 * typing. Keys come 120 ms apart in bursts of ten with a 600 ms pause after each burst, so the debounced diff runs and
 * its bars are drawn between bursts, as when someone types and stops. `bars: false` is the same tab unbound (no
 * baseline), the reference the bars' cost is read against. `diffs`: each later diff's time, request to bars drawn;
 * `first`: the tab's first (its baseline copied to the worker); `dropped`: answers dropped for a newer edit.
 */
async function typingQuickDiff(samples = 200, lines = 5_000, bars = true) {
  const opened = quickDiffsFrom();
  const { id } = bars ? benchBoundTab(lines, "bench-quickdiff.sql") : { id: newQueryTab({ text: bigProcedure(lines), title: "bench-quickdiff-off.sql" }) };
  await sleep(800);
  // The tab's first diff (the baseline copied to the worker) drawn before typing starts, so it is timed on its own.
  for (let i = 0; bars && i < 100 && !opened().first.length; i++) await sleep(50);
  const ed = editorForTab(id);
  const model = getModel(id)!;
  ed?.focus();
  const typed = quickDiffsFrom();
  const work: number[] = [];
  const toPaint: number[] = [];
  for (let i = 0; i < samples; i++) {
    const line = 4 + ((i * 37) % (lines - 10));
    const t0 = performance.now();
    model.pushEditOperations([], [{ range: { startLineNumber: line, startColumn: 1, endLineNumber: line, endColumn: 1 }, text: "x" }], () => null);
    ed?.setPosition({ lineNumber: line, column: 2 });
    const tSync = performance.now();
    const frameStart = await raf();
    const tEnd = performance.now();
    work.push(tSync - t0 + (tEnd - Math.max(frameStart, tSync)));
    toPaint.push(tEnd - t0);
    await sleep(i % 10 === 9 ? 600 : 120);
  }
  const { later: diffs, dropped } = typed();
  const { first } = opened();
  await closeTab(id);
  return { work, toPaint, diffs, first, dropped };
}

/**
 * Metric 45compare (§14): Compare with server's dialog on a 5,000-line bound procedure with one line changed, from the
 * dialog's opening to the frame after it shows the first change ("Change 1 of 1"). The server's read is left out (no
 * server here; it is a `meta.definition`, as Modify's). `samples` dialogs, each closed before the next.
 */
async function compareOpen(samples = 20, lines = 5_000) {
  const { id, text } = benchBoundTab(lines, "bench-compare.sql");
  const model = getModel(id)!;
  const mid = Math.floor(lines / 2);
  model.pushEditOperations([], [{ range: { startLineNumber: mid, startColumn: 1, endLineNumber: mid, endColumn: 1 }, text: "-- changed " }], () => null);
  await sleep(500);
  const bound = useTabs.getState().tabs[id].boundObject!;
  const times: number[] = [];
  for (let i = 0; i < samples; i++) {
    const t0 = performance.now();
    let resolve: (ok: boolean) => void = () => {};
    const closed = ask<boolean>((r) => {
      resolve = r;
      return { kind: "diff", title: "Compare (bench)", left: text, right: model.getValue(), leftTitle: "SERVER", rightTitle: "THIS TAB", language: model.getLanguageId(), resolve: r, rightTabId: id, bound };
    });
    const status = () => document.querySelector("[data-q-modal-box] [role=status]")?.textContent ?? "";
    const limit = t0 + 10_000;
    while (!/^Change 1 of/.test(status()) && performance.now() < limit) await raf();
    await raf();
    times.push(/^Change 1 of/.test(status()) ? performance.now() - t0 : NaN);
    resolve(false);
    await closed;
    await sleep(300);
  }
  await closeTab(id);
  return times;
}

async function tier1(samples = 300, lines = 12_000, dialect: "tsql" | "oracle" = "tsql") {
  const text = dialect === "oracle" ? bigPlsqlPackage(lines) : bigProcedure(lines);
  const tab = useTabs.getState().activeId ? useTabs.getState().tabs[useTabs.getState().activeId!] : undefined;
  const { tabSnapshot } = await import("../store/snapshots");
  const schema = tabSnapshot(tab)?.index ?? null;
  // Recorded with the metric: a tab not bound to the fixture would time completion without a schema.
  (window as unknown as { __tier1Objects?: number | null }).__tier1Objects = schema ? schema.objects.length : null;
  const times: number[] = [];
  for (let i = 0; i < samples; i++) {
    const offset = Math.floor((text.length * (i + 1)) / (samples + 2));
    const t0 = performance.now();
    complete({ text, offset, dialect, schema });
    times.push(performance.now() - t0);
  }
  return times;
}

async function tabSwitch(samples = 50) {
  const s = useTabs.getState();
  const ids = s.order.slice(0, 2);
  while (ids.length < 2) ids.push(newQueryTab({ text: "SELECT 1;" }));
  await sleep(300);
  const times: number[] = [];
  for (let i = 0; i < samples; i++) {
    // Click → the frame in which editor and results are rendered (same definition as the typing metric).
    const t0 = performance.now();
    activateTab(ids[i % 2]);
    await raf();
    times.push(performance.now() - t0);
    await sleep(30);
  }
  return times;
}

/**
 * Metric 7b: with 30 tabs open, switch between the first and the last tab of the strip (click → the frame in which
 * editor and results are rendered). Opens the missing tabs on the active tab's connection and leaves them open; the
 * tab that was active is active again afterwards.
 */
async function tabSwitch30(samples = 50) {
  const start = useTabs.getState().activeId;
  const base = start ? useTabs.getState().tabs[start] : undefined;
  while (useTabs.getState().order.length < 30) {
    newQueryTab({ profileId: base?.profileId ?? "", database: base?.database, text: `SELECT ${useTabs.getState().order.length};`, activate: false, atEnd: true });
  }
  await sleep(500);
  const order = workspaceHooks.stripOrder?.() ?? useTabs.getState().order;
  const ends = [order[0], order[order.length - 1]];
  const times: number[] = [];
  for (let i = 0; i < samples; i++) {
    const t0 = performance.now();
    activateTab(ends[i % 2]);
    await raf();
    times.push(performance.now() - t0);
    await sleep(30);
  }
  if (start) activateTab(start);
  return times;
}

/**
 * UI smoke, tab strip (pin / modified-dot overlap): opens query tabs on the active tab's connection, one per case, in
 * the one-line layout, without activating them (after any pinned tabs, so they are in view). Returns their ids and the
 * layout it replaced, for `closeStripTabs`.
 */
function stripTabs(cases: { title: string; database: string; pinned?: boolean; dirty?: boolean }[]) {
  const start = useTabs.getState().activeId;
  const base = start ? useTabs.getState().tabs[start] : undefined;
  const layout = useSettings.getState().tabLayout;
  const ids: string[] = [];
  try {
    for (const c of cases) {
      const id = newQueryTab({ profileId: base?.profileId ?? "", database: c.database, title: c.title, pinned: c.pinned, text: "", activate: false });
      ids.push(id);
      if (c.dirty) useTabs.getState().update(id, { dirty: true });
    }
  } catch (e) {
    // Leave nothing behind for the steps after this one.
    for (const id of ids) useTabs.getState().update(id, { dirty: false });
    // Not awaited (the open's own error is what the caller gets), so a failing close is logged here instead of
    // becoming an unhandled rejection. A warning, not an error: the smoke counts console errors as failures.
    void Promise.all(ids.map((id) => closeTab(id))).catch((err: unknown) => console.warn("stripTabs: closing the tabs after a failed open:", err));
    throw e;
  }
  useSettings.getState().set({ tabLayout: "singleLine" });
  return { ids, layout, active: start };
}

/**
 * UI smoke: the schema load state of each tab's database (the snapshot entry its completion reads), null where no load
 * has started. The tab-strip step waits for "loading" / "refreshing" to end before it drops the database.
 */
function schemaStatus(ids: string[]): (string | null)[] {
  return ids.map((id) => tabSnapshot(useTabs.getState().tabs[id])?.status ?? null);
}

/**
 * UI smoke (a list opened while the schema loads): opens and activates an empty query tab on `database` of the active
 * tab's connection. Same shape as `stripTabs`, so `closeStripTabs` closes it without a save prompt.
 */
function openSchemaTab(database: string) {
  const start = useTabs.getState().activeId;
  const base = start ? useTabs.getState().tabs[start] : undefined;
  const id = newQueryTab({ profileId: base?.profileId ?? "", database, text: "" });
  return { ids: [id], layout: useSettings.getState().tabLayout, active: start };
}

/**
 * Closes what `stripTabs` opened (marked saved first, so no save prompt), puts the tab layout back and activates the
 * tab that was active before (Dockview may have activated a tab added inactive).
 */
async function closeStripTabs(opened: { ids: string[]; layout: TabLayout; active?: string | null }) {
  const left: string[] = [];
  try {
    for (const id of opened.ids) {
      if (useTabs.getState().tabs[id]) useTabs.getState().update(id, { dirty: false, pinned: false });
      if (!(await closeTab(id).catch(() => false))) left.push(id);
    }
  } finally {
    // The layout and the active tab come back even if a close failed.
    useSettings.getState().set({ tabLayout: opened.layout });
    if (opened.active && useTabs.getState().tabs[opened.active]) activateTab(opened.active);
  }
  if (left.length) throw new Error(`tabs not closed: ${left.join(", ")}`);
}

/** Resolves once `done()` holds in a frame and that frame has been rendered: a task posted from its rAF callback runs
 *  after the frame's style, layout and paint, without waiting for the next vsync. Rejects after `limitMs` when `done`
 *  never holds (a theme that never applies), so the run ends instead of hanging. */
function paintedWhen(done: () => boolean, limitMs = 5000): Promise<number> {
  const until = performance.now() + limitMs;
  return new Promise((resolve, reject) => {
    const frame = () => {
      if (!done()) {
        if (performance.now() > until) return reject(new Error(`not painted within ${limitMs} ms`));
        return void requestAnimationFrame(frame);
      }
      const ch = new MessageChannel();
      ch.port1.onmessage = () => resolve(performance.now());
      ch.port2.postMessage(null);
    };
    requestAnimationFrame(frame);
  });
}

/**
 * Metric 39switch (docs/app-themes §14): with 30 tabs open, what a click on an App Theme card does in Settings ›
 * Appearance › Single theme (`set({ theme, darkTheme | lightTheme })`, Settings itself closed) → the frame showing the
 * theme rendered. Steps through all nine themes in turn, so switches within a mode and across modes (Juniper → Querithm
 * Light, Vellum → Querithm Dark) are both measured, after one warm-up round. Measured twice: with the tab that is
 * active (in the harness, the 12k-line procedure of the typing metric: Monaco re-tokenizes the shown model and rebuilds
 * its bracket pairs on every theme change) and with a one-line tab in front. The settings and the tab are put back.
 */
async function themeSwitch30(rounds = 3) {
  const start = useTabs.getState().activeId;
  const base = start ? useTabs.getState().tabs[start] : undefined;
  while (useTabs.getState().order.length < 30) {
    newQueryTab({ profileId: base?.profileId ?? "", database: base?.database, text: `SELECT ${useTabs.getState().order.length};`, activate: false, atEnd: true });
  }
  await sleep(500);
  const s0 = useSettings.getState();
  const before = { theme: s0.theme, darkTheme: s0.darkTheme, lightTheme: s0.lightTheme };
  const root = document.documentElement;
  const measure = async () => {
    const within: number[] = [];
    const across: number[] = [];
    for (let round = 0; round <= rounds; round++) {
      for (const t of APP_THEMES) {
        const modeBefore = root.dataset.theme;
        const t0 = performance.now();
        useSettings.getState().set(t.mode === "dark" ? { theme: "dark", darkTheme: t.id } : { theme: "light", lightTheme: t.id });
        const t1 = await paintedWhen(() => root.dataset.appTheme === t.id && root.dataset.theme === t.mode);
        if (round > 0) (modeBefore === t.mode ? within : across).push(t1 - t0); // round 0 loads each theme once
        await sleep(250); // Monaco's background re-tokenizing and the settings save run between clicks, not in a sample
      }
    }
    return { within, across, all: [...within, ...across] };
  };
  let active: Awaited<ReturnType<typeof measure>>;
  let oneLine: Awaited<ReturnType<typeof measure>> | null = null;
  try {
    active = await measure();
    const small = useTabs.getState().order.find((id) => id !== start && (getModel(id)?.getLineCount() ?? 1) === 1);
    if (small) {
      activateTab(small);
      await sleep(500);
      oneLine = await measure();
    }
  } finally {
    // Put back the tab and the theme also when a sample fails.
    if (start && useTabs.getState().activeId !== start) activateTab(start);
    useSettings.getState().set(before);
    await sleep(250);
  }
  return { ...active, activeLines: start ? (getModel(start)?.getLineCount() ?? null) : null, oneLine, tabs: useTabs.getState().order.length };
}

/**
 * Metric 42 (ARCHITECTURE §14 row 42): with 30 tabs open, the 12k-line procedure in front and (when the harness
 * has run bigResult) a 1M-row grid below it, a font setting change (`set({...})`, Settings closed) → the frame showing
 * the new --font-editor and, on every mounted grid, the new data-q-grid-font and data-q-grid-row. Steps through the
 * bundled fonts, a size step and a row density step. Round 0 loads each font once and is reported apart (`firstLoad`):
 * the target is for a font that has loaded. Long tasks (> 50 ms) in the measured rounds are counted. The settings and
 * the tab are put back.
 */
async function fontSwitch30(rounds = 3) {
  const start = useTabs.getState().activeId;
  const base = start ? useTabs.getState().tabs[start] : undefined;
  while (useTabs.getState().order.length < 30) {
    newQueryTab({ profileId: base?.profileId ?? "", database: base?.database, text: `SELECT ${useTabs.getState().order.length};`, activate: false, atEnd: true });
  }
  await sleep(500);
  const s0 = useSettings.getState();
  const keys = ["editorFontFamily", "editorFontSize", "gridFontFamily", "gridFontSize", "gridRowDensity"] as const;
  const before = Object.fromEntries(keys.map((k) => [k, s0[k]])) as Pick<typeof s0, (typeof keys)[number]>;
  const steps: Partial<typeof s0>[] = [
    { editorFontFamily: "jetbrains-mono", gridFontFamily: "editor" },
    { editorFontFamily: "cascadia-mono" },
    { editorFontSize: s0.editorFontSize + 1, gridFontSize: s0.gridFontSize + 1 },
    { gridRowDensity: s0.gridRowDensity === "compact" ? "comfortable" : "compact" },
    before,
  ];
  const root = document.documentElement;
  /** What the page shows once a step has applied (the fonts drawn when they loaded). */
  const shown = () => {
    const s = useSettings.getState();
    const editor = fontStack(s, "editor");
    const m = gridMetrics(s);
    const grid = cellFont(fontStack(s, "grid"), m);
    return () => {
      if (root.style.getPropertyValue("--font-editor") !== editor) return false;
      for (const el of document.querySelectorAll<HTMLElement>("[data-q-grid-font]")) {
        if (el.dataset.qGridFont !== grid || el.dataset.qGridRow !== String(m.row)) return false;
      }
      return true;
    };
  };
  const longTasks: number[] = [];
  let measuring = false;
  const observer = typeof PerformanceObserver !== "undefined" && PerformanceObserver.supportedEntryTypes?.includes("longtask")
    ? new PerformanceObserver((list) => {
        if (measuring) for (const e of list.getEntries()) longTasks.push(e.duration);
      })
    : null;
  observer?.observe({ type: "longtask", buffered: false });
  const firstLoad: number[] = [];
  const all: number[] = [];
  try {
    for (let round = 0; round <= rounds; round++) {
      measuring = round > 0;
      for (const step of steps) {
        const t0 = performance.now();
        useSettings.getState().set(step);
        const t1 = await paintedWhen(shown());
        (round > 0 ? all : firstLoad).push(t1 - t0);
        await sleep(250); // Monaco's re-layout of the shown model and the settings save run between steps
      }
    }
  } finally {
    measuring = false;
    observer?.disconnect();
    useSettings.getState().set(before);
    await sleep(250);
  }
  return {
    all, firstLoad, longTasks, longTasksObserved: observer !== null, status: useFontStatus.getState(),
    grids: document.querySelectorAll("[data-q-grid-font]").length,
    activeLines: start ? (getModel(start)?.getLineCount() ?? null) : null, tabs: useTabs.getState().order.length,
  };
}

/** Metrics 11–13: synthetic 1M × 40 result → first batch painted, scroll frame time, memory delta. */
async function bigResult(rows = 1_000_000, columns = 40, scrollFrames = 240) {
  const perf = performance as Performance & { memory?: { usedJSHeapSize: number } };
  const before = perf.memory?.usedJSHeapSize ?? null;
  const tabId = useTabs.getState().activeId ?? newQueryTab();
  // Warm the sidecar's encoder (JIT) the way any first real query would, then measure.
  const warm = await rpc("bench.synthetic", { rows: 20_000, columns });
  await streamExecution(warm.executionId!, { onSchema() {}, onBatch() {}, onEndResultSet() {}, onEnd() {} }).done;
  // L3: the warm-up run is released in the sidecar like any closed run.
  void rpc("query.close", { executionId: warm.executionId! }).catch(() => {});
  const t0 = performance.now();
  const r = await rpc("bench.synthetic", { rows, columns });
  const exId = r.executionId!;
  const data = new ExecutionData(exId);
  executionData.set(exId, data);
  useExecutions.getState().put({ id: exId, tabId, sessionId: "", state: "streaming", startedAt: Date.now(), resultSetCount: 1, truncated: false, messages: [], statistics: [], plans: [], sql: "-- synthetic", lineOffset: 1 });
  useTabs.getState().update(tabId, { activeExecutionId: exId, executions: [...useTabs.getState().tabs[tabId].executions, exId], bottomOpen: true, bottomTab: "results" });
  let firstPainted = -1;
  const done = streamExecution(exId, {
    onSchema: (ri, s) => data.get(ri).setSchema(s),
    onBatch: (ri, b) => {
      data.get(ri).append(b);
      data.notify();
      if (firstPainted < 0) {
        firstPainted = 0;
        void raf().then(() => raf()).then(() => (firstPainted = performance.now() - t0));
      }
    },
    onEndResultSet: (ri, tr) => data.get(ri).finish(tr),
    onEnd: () => data.finishStream(), // as a real run ends: the result budget waits on data that has not
  }).done;
  await done;
  const fullMs = performance.now() - t0;
  useExecutions.getState().patch(exId, { state: "done", seen: true }); // as query.done ends a real run
  while (firstPainted <= 0) await raf();
  await sleep(300);
  const scroller = document.querySelector(".dvn-scroller") as HTMLElement | null;
  const frames: number[] = [];
  if (scroller) {
    let last = await raf();
    for (let i = 0; i < scrollFrames; i++) {
      scroller.scrollTop += 2400;
      const now = await raf();
      frames.push(now - last);
      last = now;
    }
  }
  const after = perf.memory?.usedJSHeapSize ?? null;
  return { firstBatchMs: firstPainted, fullFetchMs: fullMs, scrollFrames: frames, memoryDeltaBytes: before != null && after != null ? after - before : null, rows: data.totalRows };
}

/**
 * §14 metric 13budget (performance stress 2026-11-30 P3; a release that freed nothing found 2026-12-01): `tabs` new tabs,
 * each showing its own `rows` × 40 synthetic result in the grid until the next tab hides it; each run then ends as
 * query.done ends one (seen, then the result budget). Returns what the budget released and the tabs it opened: the
 * harness reads the memory still held through CDP, then closes them.
 */
async function resultBudget(tabs = 4, rows = 1_000_000) {
  const opened: string[] = [];
  let released = 0;
  let gridsShown = 0;
  for (let i = 0; i < tabs; i++) {
    const tabId = newQueryTab();
    opened.push(tabId);
    const r = await rpc("bench.synthetic", { rows, columns: 40 });
    const exId = r.executionId!;
    const data = new ExecutionData(exId);
    executionData.set(exId, data);
    useExecutions.getState().put({ id: exId, tabId, sessionId: "", state: "streaming", startedAt: Date.now(), resultSetCount: 1, truncated: false, messages: [], statistics: [], plans: [], sql: "-- synthetic", lineOffset: 1 });
    useTabs.getState().update(tabId, { activeExecutionId: exId, executions: [...useTabs.getState().tabs[tabId].executions, exId], bottomOpen: true, bottomTab: "results" });
    await streamExecution(exId, {
      onSchema: (ri, s) => data.get(ri).setSchema(s),
      onBatch: (ri, b) => {
        data.get(ri).append(b);
        data.notify();
      },
      onEndResultSet: (ri, tr) => data.get(ri).finish(tr),
      onEnd: () => data.finishStream(),
    }).done;
    useExecutions.getState().patch(exId, { state: "done", seen: true });
    // The grid shows the result (and gives the panel its handle) before the next tab hides it.
    await raf();
    await raf();
    if (document.querySelector(".dvn-scroller")) gridsShown++;
    released += enforceResultBudget();
  }
  return { released, gridsShown, tabs: opened };
}

/** #13budget's account when over target: every run still holding rows, with what the budget weighs, and orphaned data. */
function resultHoldings() {
  const s = useTabs.getState();
  const views = useExecutions.getState().views;
  const owned = new Set<string>();
  const runs = Object.values(s.tabs).flatMap((t) =>
    t.executions.map((id) => {
      owned.add(id);
      const d = executionData.get(id);
      const v = views[id];
      return { tab: t.id, active: t.id === s.activeId, shown: t.activeExecutionId === id, last: t.executions.at(-1) === id, id, mb: Math.round((d?.bytes ?? 0) / 1048576), state: v?.state, seen: !!v?.seen, released: !!v?.released, ended: d?.streamEnded ?? null, pins: t.pins?.length ?? 0, compare: !!t.compare };
    }),
  );
  const orphans = [...executionData.entries()].filter(([id]) => !owned.has(id)).map(([id, d]) => ({ id, mb: Math.round(d.bytes / 1048576), view: !!views[id], ended: d.streamEnded }));
  // A stream that never ended (any size) keeps the budget from clearing shown runs at all (enforceResultBudget).
  const streaming = [...executionData.entries()].filter(([id, d]) => !d.streamEnded && !!views[id]).map(([id, d]) => ({ id, mb: Math.round(d.bytes / 1048576), state: views[id]?.state, owned: owned.has(id) }));
  return { runs: runs.filter((r) => r.mb > 0), orphans: orphans.filter((o) => o.mb > 0), streaming };
}

/**
 * The chart's modules, imported from here rather than inside chartToggle: the first import of a chunk with CSS leaves
 * Vite's preload <link> with load / error listeners it never removes, and through them the importing closure's whole
 * scope stays alive — chartToggle's held its 1M-row result for the rest of the run (#13budget probe, 2026-12-01).
 */
const chartModules = () => Promise.all([import("../results/resultViews"), import("../charts/ChartView")]);

/**
 * §14 metric 34 (Phase C1): a 1M-row synthetic result (40 columns) fully in a tab, then Grid → Chart as a line with two
 * series (CreatedAt5 × Qty1, Amount3): toggle → the computed chart painted, and every frame interval meanwhile (the
 * batches are forwarded to the worker in ≤ 8 ms slices; aggregation and down-sampling run in the worker). One warm-up
 * toggle loads the chart's code; `samples` measured toggles follow. The tab shows its grid again afterwards.
 */
async function chartToggle(rows = 1_000_000, samples = 3) {
  const [{ setResultChart }, { chartTimings }] = await chartModules();
  const tabId = useTabs.getState().activeId ?? newQueryTab();
  const r = await rpc("bench.synthetic", { rows, columns: 40 });
  const exId = r.executionId!;
  const data = new ExecutionData(exId);
  executionData.set(exId, data);
  useExecutions.getState().put({ id: exId, tabId, sessionId: "", state: "streaming", startedAt: Date.now(), resultSetCount: 1, truncated: false, messages: [], statistics: [], plans: [], sql: "-- synthetic", lineOffset: 1 });
  await streamExecution(exId, {
    onSchema: (ri, sc) => data.get(ri).setSchema(sc),
    onBatch: (ri, b) => data.get(ri).append(b),
    onEndResultSet: (ri, tr) => data.get(ri).finish(tr),
    onEnd: () => data.finishStream(),
  }).done;
  data.notify();
  useExecutions.getState().patch(exId, { state: "done", seen: true }); // as query.done ends a real run
  const spec = { kind: "line" as const, x: "CreatedAt5", y: ["Qty1", "Amount3"], series: null, agg: "none" as const };
  useTabs.getState().update(tabId, {
    activeExecutionId: exId, executions: [...useTabs.getState().tabs[tabId].executions, exId], resultIndex: 0, bottomOpen: true, bottomTab: "results",
    charts: { 0: { view: "grid", spec } },
  });
  await sleep(500);
  const painted = (after: number) =>
    new Promise<number>((resolve) => {
      const check = () => {
        const t = chartTimings.painted.find((x) => x > after);
        if (t === undefined) return;
        chartTimings.listeners.delete(check);
        resolve(t);
      };
      chartTimings.listeners.add(check);
      check();
    });
  const toggle = async () => {
    const frames: number[] = [];
    let watching = true;
    let last = performance.now();
    const watch = () => {
      if (!watching) return;
      const now = performance.now();
      frames.push(now - last);
      last = now;
      requestAnimationFrame(watch);
    };
    requestAnimationFrame(watch);
    const t0 = performance.now();
    setResultChart(tabId, 0, { view: "chart" });
    const at = await painted(t0);
    const ms = at - t0;
    await sleep(200);
    watching = false;
    const long = frames.filter((f) => f > 32).map(Math.round);
    setResultChart(tabId, 0, { view: "grid" });
    await sleep(400);
    return { ms, frames, long };
  };
  await toggle(); // warm-up: the chart's code and the worker's first JIT
  const firstPaint: number[] = [];
  const frames: number[] = [];
  const long: number[][] = [];
  for (let i = 0; i < samples; i++) {
    const t = await toggle();
    firstPaint.push(t.ms);
    frames.push(...t.frames);
    long.push(t.long);
  }
  return { firstPaint,  frames, long, longFrames: frames.filter((f) => f > 32).length, worstFrameMs: Math.max(...frames), rows: data.totalRows };
}

/**
 * A run of `sets` result sets of 20 rows × 10 columns (the sidecar's synthetic rows, one batch shared by every set),
 * shown in the active tab in Tabs. With `open` the run is still streaming and its last set still receives rows; with
 * `errorAt` it failed with one error (line 6) after that many sets, which the ledger draws as an error chip there.
 */
async function syntheticSets(sets: number, { open = false, errorAt }: { open?: boolean; errorAt?: number } = {}) {
  const { ArrowResultSet } = await import("../results/model");
  const tabId = useTabs.getState().activeId ?? newQueryTab();
  const src = await rpc("bench.synthetic", { rows: 20, columns: 10 });
  const tmp = new ExecutionData(src.executionId!);
  await streamExecution(src.executionId!, {
    onSchema: (ri, sc) => tmp.get(ri).setSchema(sc),
    onBatch: (ri, b) => tmp.get(ri).append(b),
    onEndResultSet: (ri, tr) => tmp.get(ri).finish(tr),
    onEnd: () => {},
  }).done;
  // L3: only the rows are reused below; the source run is released in the sidecar.
  void rpc("query.close", { executionId: src.executionId! }).catch(() => {});
  const one = tmp.get(0);
  const exId = `bench-layouts-${Date.now()}`;
  const data = new ExecutionData(exId);
  for (let i = 0; i < sets; i++) {
    const rs = new ArrowResultSet(i);
    rs.setSchema(one.schema!);
    for (const b of one.batches) rs.append(b);
    // An open run: its last set still receives rows.
    if (!open || i < sets - 1) rs.finish(false);
    data.resultSets.push(rs);
  }
  if (!open) data.finishStream(); // a finished run, as the view says
  executionData.set(exId, data);
  const setAfter = Object.fromEntries(Array.from({ length: sets }, (_, i) => [i, errorAt != null && i >= errorAt ? 1 : 0]));
  const messages = errorAt != null ? [{ executionId: exId, severity: "error" as const, message: "Invalid object name 'dbo.Invoce'.", batchIndex: 0, ts: Date.now(), editorLine: 6 }] : [];
  useExecutions.getState().put({ id: exId, tabId, sessionId: "", state: open ? "streaming" : errorAt != null ? "failed" : "done", startedAt: Date.now(), resultSetCount: sets, truncated: false, messages, statistics: [], plans: [], sql: "-- synthetic", lineOffset: 1, setAfter });
  useTabs.getState().update(tabId, { activeExecutionId: exId, executions: [...useTabs.getState().tabs[tabId].executions, exId], resultIndex: 0, bottomOpen: true, bottomTab: "results", resultLayout: "tabs" });
  return { tabId, exId, data, batch: one.batches[0] };
}

/**
 * §14 metric 37 (results layouts): a run of `sets` result sets of 20 rows × 10 columns (the sidecar's synthetic rows,
 * one batch shared by every set), shown in a tab. Tabs → Stacked painted (median of 3), then the stack scrolled from
 * top to bottom: every frame interval, the most grids mounted at any frame (the mount window caps them), and the JS
 * heap with the stack shown minus the same run in Tabs. The tab shows Tabs again afterwards.
 */
async function resultLayouts(sets = 500) {
  const perf = performance as Performance & { memory?: { usedJSHeapSize: number } };
  const { tabId } = await syntheticSets(sets);
  await sleep(500);
  const heapTabs = perf.memory?.usedJSHeapSize ?? null;
  const stack = () => document.querySelector<HTMLElement>("[data-q-layout=stacked]");
  const grids = () => stack()?.querySelectorAll(".dvn-scroller").length ?? 0;
  const switchMs: number[] = [];
  for (let i = 0; i < 4; i++) {
    useTabs.getState().update(tabId, { resultLayout: "tabs" });
    await sleep(300);
    const t0 = performance.now();
    useTabs.getState().update(tabId, { resultLayout: "stacked" });
    while (grids() === 0) await raf();
    await raf();
    if (i) switchMs.push(performance.now() - t0); // the first one loads the grid's code
  }
  await sleep(500);
  const heapStacked = perf.memory?.usedJSHeapSize ?? null;
  const box = stack();
  const frames: number[] = [];
  let mounted = grids();
  if (box) {
    let last = await raf();
    while (box.scrollTop + box.clientHeight < box.scrollHeight - 2 && frames.length < 3000) {
      box.scrollTop += 400;
      const now = await raf();
      frames.push(now - last);
      last = now;
      mounted = Math.max(mounted, grids());
    }
  }
  useTabs.getState().update(tabId, { resultLayout: "tabs" });
  return {
    switchMs, frames, longFrames: frames.filter((f) => f > 32).length, worstFrameMs: frames.length ? Math.max(...frames) : 0, mounted, sets,
    memoryDeltaBytes: heapTabs != null && heapStacked != null ? heapStacked - heapTabs : null,
  };
}

/**
 * §14 metric 37, the result set chips (chips overflow S4, `37ledger*`): a run of `sets` sets in Tabs, its ledger in the
 * 1440 px window. Long tasks while 50 batches stream into the run's last set (its chip's count grows; the ledger, the
 * badges and the footer follow at most every 250 ms); then, the run finished, every measure pass of the chip strip
 * (`useLedgerStrip`: its reads and the state it sets, not the render that follows) while the strip is resized 20 times
 * and scrolled from its start to its end 400 px per frame (every frame interval); and End on the first chip → the last
 * one selected, the strip at its end and that frame painted, the newly selected set's grid included (median of 7 after a
 * warm-up press: the key is pressed at the start of a frame and the time read after that frame's rendering, so the
 * wait for a frame is not counted). Also reports the panel's rows (two at 1440 px: 500 chips do not fit beside the tools).
 */
async function ledgerStrip(sets = 500) {
  const { exId, data, batch } = await syntheticSets(sets, { open: true });
  const root = () => document.querySelector<HTMLElement>("[data-q-results]");
  const scroller = () => root()?.querySelector<HTMLElement>(".q-ledger-scroller") ?? null;
  const chips = () => scroller()?.querySelectorAll<HTMLElement>("[data-q-chip]") ?? [];
  for (const until = performance.now() + 10_000; chips().length < sets && performance.now() < until; ) await raf();
  await sleep(300);
  const rows = [...(root()?.querySelectorAll("[data-q-panel-row]") ?? [])].map((r) => r.getAttribute("data-q-panel-row") ?? "");

  // Long tasks while rows stream into the last set.
  const longTasks: number[] = [];
  const observer = typeof PerformanceObserver !== "undefined" && PerformanceObserver.supportedEntryTypes?.includes("longtask")
    ? new PerformanceObserver((list) => { for (const e of list.getEntries()) longTasks.push(e.duration); })
    : null;
  observer?.observe({ type: "longtask", buffered: false });
  const last = data.resultSets[sets - 1];
  for (let i = 0; i < 50; i++) {
    last.append(batch);
    data.notify();
    await sleep(20);
  }
  await sleep(400); // the throttled chrome's last render
  observer?.disconnect();
  last.finish(false);
  data.finishStream();
  useExecutions.getState().patch(exId, { state: "done", seen: true });
  await sleep(300);

  ledgerBench.passes = [];
  ledgerBench.on = true;
  const frames: number[] = [];
  let end = { ms: [] as number[], strip: [] as number[], revealed: false };
  try {
    // The strip resized: the ledger's box narrowed to half its row and back.
    const ledger = scroller()?.closest<HTMLElement>("[data-q-ledger]");
    for (let i = 0; i < 20 && ledger; i++) {
      ledger.style.maxWidth = i % 2 ? "" : "50%";
      for (let f = 0; f < 3; f++) await raf();
    }
    if (ledger) ledger.style.maxWidth = "";
    await sleep(200);
    // The strip scrolled end to end, 400 px per frame.
    const s = scroller();
    if (s) {
      s.scrollLeft = 0;
      await raf();
      let at = await raf();
      while (s.scrollLeft < s.scrollWidth - s.clientWidth - 1 && frames.length < 3000) {
        s.scrollLeft += 400;
        const now = await raf();
        frames.push(now - at);
        at = now;
      }
      await raf();
    }
  } finally {
    ledgerBench.on = false;
  }
  end = await ledgerEnd(scroller, chips, sets);
  return {
    sets, chips: chips().length, rows, passes: ledgerBench.passes.splice(0), endMs: end.ms, endStripMs: end.strip, endRevealed: end.revealed,
    scrollFrames: frames, longScrollFrames: frames.filter((f) => f > 32).length, worstScrollFrameMs: frames.length ? Math.max(...frames) : 0,
    longTasks, longTasksObserved: !!observer,
  };
}

/** End on the first chip → the last chip selected and the strip at its end, painted (a warm-up press, then 7 samples,
 *  Home before each). `strip`: 7 more presses, each only up to the strip laid out at its end; the rest of a press is the
 *  new set's grid and the paint. */
async function ledgerEnd(scroller: () => HTMLElement | null, chips: () => ArrayLike<HTMLElement>, sets: number) {
  const key = (k: string) => {
    const on = Array.from(chips()).find((c) => c.getAttribute("aria-selected") === "true");
    on?.dispatchEvent(new KeyboardEvent("keydown", { key: k, bubbles: true, cancelable: true }));
  };
  const ms: number[] = [];
  let revealed = true;
  for (let i = 0; i < 8; i++) {
    key("Home");
    await sleep(150);
    await raf();
    const t0 = performance.now();
    key("End");
    // A task queued at the start of a frame runs after that frame's style, layout and paint.
    await new Promise((r) => setTimeout(r, 0));
    if (i) ms.push(performance.now() - t0); // the first press warms the path up
    const s = scroller();
    if (!s || chips()[sets - 1]?.getAttribute("aria-selected") !== "true" || s.scrollLeft < s.scrollWidth - s.clientWidth - 1) revealed = false;
  }
  const strip: number[] = [];
  for (let i = 0; i < 7; i++) {
    key("Home");
    await sleep(150);
    await raf();
    const t0 = performance.now();
    key("End");
    await Promise.resolve(); // React draws a key's changes before the next microtask
    if ((scroller()?.scrollLeft ?? 0) > 0) strip.push(performance.now() - t0); // the read lays the strip out
  }
  key("Home");
  await sleep(150);
  return { ms, strip, revealed };
}

/** What the active tab showed before `manyResultSets`, put back by `manyResultSetsDone`. */
let beforeMany: { tabId: string; patch?: Record<string, unknown> } | null = null;

/**
 * UI smoke (chips overflow S4): a finished run of `sets` synthetic result sets in the active tab, in Tabs, with an
 * error after `errorAt` of them; no database needed. `manyResultSetsDone` puts the tab back as it was.
 */
async function manyResultSets(sets = 10, errorAt?: number) {
  const id = useTabs.getState().activeId;
  const t = id ? useTabs.getState().tabs[id] : undefined;
  if (t) beforeMany = { tabId: t.id, patch: { activeExecutionId: t.activeExecutionId, executions: t.executions, resultIndex: t.resultIndex, ledgerError: t.ledgerError, bottomOpen: t.bottomOpen, bottomTab: t.bottomTab, resultLayout: t.resultLayout } };
  const { exId, tabId } = await syntheticSets(sets, { errorAt });
  if (!t) beforeMany = { tabId }; // the tab opened for it
  return exId;
}

function manyResultSetsDone() {
  if (!beforeMany) return;
  if (beforeMany.patch) useTabs.getState().update(beforeMany.tabId, beforeMany.patch as never);
  else void closeTab(beforeMany.tabId);
  beforeMany = null;
}

/** Metric 14: frame times while typing and scrolling during concurrent long queries (caller starts the queries). */
async function frameDrops(durationMs = 10_000) {
  const frames: number[] = [];
  const end = performance.now() + durationMs;
  let last = await raf();
  const id = useTabs.getState().activeId;
  const model = id ? getModel(id) : undefined;
  let n = 0;
  while (performance.now() < end) {
    if (model && n++ % 3 === 0) model.applyEdits([{ range: { startLineNumber: 1, startColumn: 1, endLineNumber: 1, endColumn: 1 }, text: " " }]);
    const now = await raf();
    frames.push(now - last);
    last = now;
  }
  return frames;
}

/**
 * Metric 36frames (M13): frame times in the fixture tab while one run sends `count` PRINT messages, with the Messages
 * view open, until the run ends. Before M13 each message was its own notification and a copy of the whole log.
 */
async function messageFlood(count = 100_000, afterMs = 0) {
  // Its own fixture tab: metric 14's 60 s queries are stopped and closed before this (stopConcurrent), but one that
  // did not settle stays open and may be the active tab (Dockview), and a busy tab runs nothing.
  if (!fixtureProfile) throw new Error("fixture profile not set up");
  const tabId = newQueryTab({ profileId: fixtureProfile, database: fixtureDb, text: "" });
  await sleep(300);
  const sql = `DECLARE @i int = 0; WHILE @i < ${count} BEGIN PRINT CONCAT('line ', @i); SET @i += 1; END;`;
  const t0 = performance.now();
  const execId = await runQuery(tabId, { sql, lineOffset: 1, options: { noHistory: true }, bottomTab: "messages" });
  if (!execId) {
    const t = useTabs.getState().tabs[tabId];
    throw new Error(`the run did not start (tab busy ${t?.busy}; last toast: ${useUi.getState().toasts.at(-1)?.text ?? "none"})`);
  }
  const frames: number[] = [];
  let last = await raf();
  const done = () => ["done", "failed", "cancelled"].includes(useExecutions.getState().views[execId]?.state ?? "");
  while (!done() && performance.now() - t0 < 120_000) {
    const now = await raf();
    frames.push(now - last);
    last = now;
  }
  const v = useExecutions.getState().views[execId];
  const during = { ms: performance.now() - t0, state: v?.state, messages: v?.messages.length ?? 0, frames: frames.length, longFrames: frames.filter((f) => f > 32).length, worstFrameMs: frames.length ? Math.max(...frames) : 0 };
  if (afterMs <= 0) return during;
  // P1 (performance stress 2026-11-30): the end draws the run's summary and statistics; the 6.4 s frame came after
  // query.done, where the count above had stopped.
  const end = performance.now() + afterMs;
  while (performance.now() < end) {
    const now = await raf();
    frames.push(now - last);
    last = now;
  }
  return {
    ...during, framesAfter: frames.length, framesOver100: frames.filter((f) => f > 100).length, worstFrameAfterMs: Math.max(...frames),
    statistics: (v?.statisticsTotals?.timeRows ?? 0) + (v?.statisticsTotals?.ioRows ?? 0), elements: document.querySelector("[data-q-messages]")?.closest("[data-q-messages-view]")?.querySelectorAll("*").length ?? -1,
  };
}

let fixtureProfile: string | undefined;

/** Creates (or reuses) the fixture profile, connects it and binds the active tab, waiting for the snapshot. */
async function setupFixture(m: { host: string; port: number; user: string; password: string; db: string }) {
  let p = useProfiles.getState().profiles.find((x) => x.name === "Bench fixture");
  if (!p) {
    p = await useProfiles.getState().save({
      id: "", name: "Bench fixture", engine: "mssql", host: m.host, port: m.port, auth: "sql", username: m.user, databaseDefault: m.db, environment: "dev",
      color: null, groupName: null, tlsMode: "mandatory", trustCert: true, caPath: null, timeoutS: 15, commandTimeoutS: 0, options: null, createdAt: 0, updatedAt: 0,
    });
  }
  await shell.secretSet(p.id, m.password);
  fixtureProfile = p.id;
  fixtureDb = m.db;
  await useConnections.getState().connect(p.id);
  const tabId = useTabs.getState().activeId ?? newQueryTab();
  await changeConnection(tabId, p.id, m.db);
  for (let i = 0; i < 300 && !useSnapshots.getState().get(p.id, m.db)?.index?.objects.length; i++) await sleep(100);
  return { profileId: p.id, objects: useSnapshots.getState().get(p.id, m.db)?.index?.objects.length ?? 0 };
}

/**
 * Metrics 3.oracle / 4.oracle (D4 S06): a profile on the Oracle fixture (plain TCP, the app user), connected, with the
 * active tab on it once its snapshot has objects (tier 1 then completes against the user's schema).
 */
async function setupOracle(m: { host: string; port: number; user: string; password: string; service: string }) {
  let p = useProfiles.getState().profiles.find((x) => x.name === "Bench Oracle UI");
  if (!p) {
    p = await useProfiles.getState().save({
      id: "", name: "Bench Oracle UI", engine: "oracle", host: m.host, port: m.port, auth: "password", username: m.user, databaseDefault: m.service,
      environment: "dev", color: null, groupName: null, tlsMode: "disable", trustCert: false, caPath: null, timeoutS: 15, commandTimeoutS: 0, options: null,
      createdAt: 0, updatedAt: 0,
    });
  }
  await shell.secretSet(p.id, m.password);
  await useConnections.getState().connect(p.id);
  const tabId = useTabs.getState().activeId ?? newQueryTab();
  await changeConnection(tabId, p.id, m.service);
  for (let i = 0; i < 600 && !useSnapshots.getState().get(p.id, m.service)?.index?.objects.length; i++) await sleep(100);
  return { profileId: p.id, objects: useSnapshots.getState().get(p.id, m.service)?.index?.objects.length ?? 0 };
}

/**
 * UI smoke (Compare with server): Explorer → Modify on an object of the active tab's connection, through the same action
 * the tree's menu runs (the definition is read from the server); the new tab's id, and the one that was active before.
 */
async function modify(schema: string, name: string, kind: ObjectRef["kind"]) {
  const before = useTabs.getState().activeId;
  const t = before ? useTabs.getState().tabs[before] : undefined;
  if (!t?.profileId || !t.database) return null;
  await openDefinition(t.profileId, t.database, { schema, name, kind }, true);
  const now = useTabs.getState().activeId;
  return now && now !== before ? { tabId: now, before } : null;
}

/** UI smoke: makes a tab the active one again (after a step that opened another). */
function activate(tabId: string) {
  activateTab(tabId);
}

/** UI smoke: the App Theme mode the smoke's screenshots are taken in. */
function themeMode(mode: "dark" | "light") {
  useSettings.getState().set({ theme: mode });
}

/** UI smoke (D4 S06): replaces the active tab's text in one edit (typing it would meet auto-close and auto-indent). */
function setEditorText(text: string): boolean {
  const id = useTabs.getState().activeId;
  const model = id ? getModel(id) : undefined;
  if (!model) return false;
  model.setValue(text);
  return true;
}

/** UI smoke: the active tab's text (what Enter or Tab in a completion list left), or null without an editor. */
function editorText(): string | null {
  const id = useTabs.getState().activeId;
  const model = id ? getModel(id) : undefined;
  return model ? model.getValue() : null;
}

/** UI smoke: the active tab's cursor (line and column), or null without an editor. */
function editorPosition(): { lineNumber: number; column: number } | null {
  const id = useTabs.getState().activeId;
  const p = id ? editorForTab(id)?.getPosition() : null;
  return p ? { lineNumber: p.lineNumber, column: p.column } : null;
}

/**
 * UI smoke (two-row top bar S4): the active tab shown on a Production connection with a transaction open, and an update
 * waiting, from the stores alone (nothing connects, nothing runs), for a layout audit of both rows at the narrowest window.
 * `busy`: a finished run and an action that can be cancelled as well, for the status bar at its fullest.
 */
function showProdTxUpdate(sessionError?: string, busy = false): boolean {
  const id = useTabs.getState().activeId;
  if (!id) return false;
  const profile = { id: "smoke-prod-layout", name: "Primary Billing", engine: "mssql", environment: "prod", host: "db-prod-01", port: 1433, auth: "sql", username: "app", databaseDefault: "SalesDB" } as unknown as Profile;
  useProfiles.setState((s) => ({ profiles: [...s.profiles.filter((p) => p.id !== profile.id), profile] }));
  useTabs.setState((s) => ({ tabs: { ...s.tabs, [id]: { ...s.tabs[id], profileId: profile.id, database: "SalesDB", txState: "open", txStartedAt: Date.now(), sessionError } } }));
  useUpdates.setState({ phase: "available", info: { version: "9.9.9", currentVersion: "0.1.9" } });
  if (busy) {
    const run = "smoke-full-status-bar";
    useExecutions.getState().put({
      id: run, tabId: id, sessionId: "", state: "done", startedAt: Date.now(), elapsedMs: 12_345, serverElapsedMs: 12_000, affectedRows: 1_234_567,
      resultSetCount: 0, truncated: false, messages: [], statistics: [], plans: [], sql: "", lineOffset: 1,
    });
    useTabs.getState().update(id, { activeExecutionId: run });
    void trackBusy(run, "Scripting CREATE Production.TransactionHistoryArchive_2026_Quarter_4…", () => new Promise<void>(() => {}), { cancellable: true });
  }
  return true;
}

/** Connects a profile (secret into the dev keyring) and opens a new tab on it. */
async function useProd(profileId: string, secret: string) {
  await useProfiles.getState().load();
  await shell.secretSet(profileId, secret);
  await useConnections.getState().connect(profileId);
  newQueryTab({ profileId });
  await sleep(300);
}

/** Starts n long queries on separate tabs/sessions (metric 14); returns their tabs for stopConcurrent. */
async function startConcurrent(n = 5, seconds = 60) {
  const active = useTabs.getState().activeId;
  const ids: string[] = [];
  for (let i = 0; i < n; i++) {
    const id = newQueryTab({ profileId: fixtureProfile, text: `WAITFOR DELAY '00:${String(Math.floor(seconds / 60)).padStart(2, "0")}:${String(seconds % 60).padStart(2, "0")}';`, activate: false });
    ids.push(id);
    void runQuery(id);
  }
  if (active) activateTab(active);
  await sleep(500);
  return ids;
}

/**
 * Cancels and closes metric 14's queries once it is measured. Left running, they kept a stream open for their 60 s, and
 * while any stream is open the result budget clears no shown run: #13budget, measured within that minute, released 1 of
 * its 4 results (CI 2026-12-07/08, `streaming` in resultHoldings named these five runs).
 */
async function stopConcurrent(ids: string[]): Promise<string[]> {
  await Promise.all(ids.map((id) => cancelQuery(id)));
  // Settled = closeTab asks nothing: not busy (cleared by query.done, which can land a few ms after the stream's end
  // frame), the run's view ended, its stream ended, and no transaction (or an unknown one) to commit or roll back.
  const settled = (id: string) => {
    const t = useTabs.getState().tabs[id];
    if (!t) return true;
    const ex = t.activeExecutionId;
    const state = ex ? useExecutions.getState().views[ex]?.state : undefined;
    return !t.busy && (!t.sessionId || t.txState === "none") && (!ex || ((state === "done" || state === "failed" || state === "cancelled") && executionData.get(ex)?.streamEnded !== false));
  };
  const deadline = Date.now() + 15_000;
  while (ids.some((id) => !settled(id)) && Date.now() < deadline) await sleep(100);
  // A tab that did not settle would ask before closing (a dialog nobody answers here): leave it, and say which.
  const left = ids.filter((id) => !settled(id));
  for (const id of ids) if (!left.includes(id)) await closeTab(id);
  return left;
}

let fixtureDb = "";

/** ER diagram cost on the fixture schema (§14 metrics 18–19): 2-hop subgraph + layout, and whole-schema compact layout (worker). */
async function erd(runs = 5) {
  const { buildGraph, layoutGraph, neighbourhood, schemaScope, adjacency } = await import("../erd/erdLayout");
  const { layoutAsync } = await import("../erd/layoutAsync");
  const snap = useSnapshots.getState().get(fixtureProfile, fixtureDb)?.snapshot;
  if (!snap) throw new Error("fixture snapshot not loaded");
  if (snap.objects.length === 0) throw new Error("fixture snapshot is empty: the metadata load found no objects (fixture host unreachable?)");
  const adj = adjacency(snap);
  const root = [...adj.entries()].sort((a, b) => b[1].size - a[1].size)[0]?.[0] ?? snap.objects[0].id;
  const hop: number[] = [];
  let hopNodes = 0;
  for (let i = 0; i < runs + 1; i++) {
    const t0 = performance.now();
    const g = buildGraph(snap, neighbourhood(snap, [root], 2), false);
    layoutGraph(g);
    hop.push(performance.now() - t0);
    hopNodes = g.nodes.length;
  }
  const whole: number[] = [];
  let wholeNodes = 0;
  let wholeEdges = 0;
  for (let i = 0; i < 3; i++) {
    const t0 = performance.now();
    const g = buildGraph(snap, schemaScope(snap, null), true);
    await layoutAsync({ nodes: g.nodes.map((n) => ({ id: n.id, width: n.width, height: n.height })), edges: g.edges });
    whole.push(performance.now() - t0);
    wholeNodes = g.nodes.length;
    wholeEdges = g.edges.length;
  }
  return { hop: hop.slice(1), hopNodes, whole, wholeNodes, wholeEdges };
}

/**
 * §14 metric 28, webview half: JSON.parse + model apply + changed-cell damage for a 500-session snapshot (p95 of
 * steady ticks without new texts), and the first snapshot with every text. Returns payload sizes too.
 */
async function monitorApply(sessions = 500, ticks = 60) {
  const { MonitorModel, COLUMNS, DEFAULT_COLUMNS, changedCells } = await import("../monitor/model");
  const cols = COLUMNS.filter((c) => DEFAULT_COLUMNS.includes(c.id));
  const text = (i: number) => `SELECT o.OrderId, o.CustomerId, o.TotalAmount FROM dbo.Orders o WHERE o.CustomerId = ${i} AND o.OrderDate >= '2026-01-01' /* ${"x".repeat(300)} */`;
  const id = (i: number) => i.toString(16).padStart(32, "0");
  const row = (i: number, t: number) => ({
    key: { id: i, instance: `46321:${3076143 + i}` }, login: `user${i % 20}`, host: `host${i % 7}`, program: "Bench app", database: "SalesDB",
    status: (i + t) % 4 === 0 ? "running" : "sleeping", command: (i + t) % 4 === 0 ? "SELECT" : null, isUserSession: true,
    waitType: (i + t) % 9 === 0 ? "LCK_M_S" : null, waitMs: (i + t) % 9 === 0 ? (t * 100) % 40_000 : null, blockedBy: i % 50 === 0 ? [1] : [],
    textId: id(i), queryHash: "0x00000000DEADBEEF", elapsedMs: (i * 37 + t * 2000) % 900_000, cpuMs: i * 10 + t, reads: i * 100 + t, writes: 0, logicalReads: i * 1000 + t * 3,
    rowCount: 1, openTx: i % 11 === 0 ? 1 : 0, rollingBack: false,
  });
  const snap = (seq: number, withTexts: boolean) => ({
    monitorId: "bench", at: Date.now(), seq, sessions: Array.from({ length: sessions }, (_, i) => row(i + 1, seq)),
    texts: withTexts ? Object.fromEntries(Array.from({ length: sessions }, (_, i) => [id(i + 1), text(i + 1)])) : null,
    blocking: { headBlockers: [1], cycles: [], placeholders: [], blockedCount: Math.floor(sessions / 50) },
    status: [{ pane: "sessions", state: "ok" }], lagMs: 0, connectionCount: 1, throttled: false, paused: false, connection: "connected",
  });
  const m = new MonitorModel("bench", async () => ({ texts: {}, missing: [] }));
  const firstJson = JSON.stringify(snap(1, true));
  const t0 = performance.now();
  m.apply(JSON.parse(firstJson));
  changedCells([], m.rows, cols, m);
  const first = performance.now() - t0;
  const steady: number[] = [];
  let tickBytes = 0;
  for (let t = 2; t < ticks + 2; t++) {
    const json = JSON.stringify(snap(t, false));
    tickBytes = Math.max(tickBytes, json.length);
    const before = m.rows;
    const s = performance.now();
    m.apply(JSON.parse(json));
    changedCells(before, m.rows, cols, m);
    steady.push(performance.now() - s);
  }
  return { first, steady, firstBytes: firstJson.length, tickBytes, sessions };
}

/**
 * §14 metric 30, webview half: first paint of the 200-event deadlock list (with the newest event’s detail) after the
 * events arrive, and the render of a 10-process deadlock graph (median of 10). Timed to the next animation frame.
 */
async function deadlockRender(events = 200) {
  const { createElement } = await import("react");
  const { createRoot } = await import("react-dom/client");
  const { flushSync } = await import("react-dom");
  const { DeadlocksPane, DeadlockGraph } = await import("../monitor/DeadlocksPane");
  const { MonitorModel } = await import("../monitor/model");
  const frame = () => new Promise<void>((r) => requestAnimationFrame(() => r()));
  const ev = (n: number, procs: number) => ({
    id: n.toString(16).padStart(32, "0"), at: Date.now() - n * 60_000, database: "SalesDB", partial: false, source: "ring buffer",
    victims: [{ processId: "p0" }],
    processes: Array.from({ length: procs }, (_, i) => ({ id: `p${i}`, spid: 50 + i, victim: i === 0, login: "app", host: "web01", program: "Bench", database: "SalesDB",
      isolationLevel: "read committed (2)", lockMode: "X", waitResource: `KEY: 9:72057594085376000 (${i})`, waitMs: 1_000 + i, text: `UPDATE dbo.t SET v = v WHERE id = ${i}` })),
    resources: Array.from({ length: procs }, (_, i) => ({ id: `r${i}`, kind: "keylock", database: "SalesDB", object: "SalesDB.dbo.t", index: "PK_t",
      owners: [{ processId: `p${i}`, mode: "X", role: "owner" }, { processId: `p${(i + 1) % procs}`, mode: "X", role: "waiter" }] })),
  });
  const list = Array.from({ length: events }, (_, i) => ev(i + 1, i === 0 ? 10 : 2));
  const host = document.createElement("div");
  host.style.cssText = "position:fixed;left:0;top:0;width:1200px;height:800px;display:flex";
  document.body.appendChild(host);
  try {
    const m = new MonitorModel("bench-deadlocks", async () => ({ texts: {}, missing: [] }));
    const t0 = performance.now();
    m.apply({ monitorId: "bench-deadlocks", at: Date.now(), seq: 1, sessions: null, status: [{ pane: "deadlocks", state: "ok" }], lagMs: 0, connectionCount: 1,
      throttled: false, paused: false, connection: "connected", newDeadlocks: list } as never);
    const root = createRoot(host);
    flushSync(() => root.render(createElement(DeadlocksPane, { model: m, profileId: "bench" })));
    await frame();
    const listMs = performance.now() - t0;
    root.unmount();
    const graph: number[] = [];
    for (let i = 0; i < 10; i++) {
      const r = createRoot(host);
      const s = performance.now();
      flushSync(() => r.render(createElement(DeadlockGraph, { event: list[0] as never })));
      await frame();
      graph.push(performance.now() - s);
      r.unmount();
    }
    return { listMs, graph, events, processes: list[0].processes.length };
  } finally {
    host.remove();
  }
}

/**
 * §14 metric 33: the Object Explorer on a synthetic database of 25,000 objects (20,000 tables, 2,000 views, 3,000
 * procedures, all in one schema — the old schema grouping was quadratic there), driven through the real, mounted tree.
 * The synthetic server lives only in the stores and is removed afterwards.
 */
async function explorerTree(runs = 5) {
  const { useExplorer } = await import("../explorer/explorerState");
  const { collapseAll } = await import("../explorer/collapseAll");
  const { treeStats } = await import("../explorer/Explorer");
  const { catKey, dbKey, searchRows } = await import("../explorer/tree");
  const { useSettings } = await import("../store/settings");
  const PID = "BENCH-EXPLORER";
  const settings = useSettings.getState();
  const before = { visible: settings.explorerVisible, autoHide: settings.explorerAutoHide, groups: settings.explorerSchemaGroups };
  settings.set({ explorerVisible: true, explorerAutoHide: false });
  const cols = [{ name: "id", type: "int", nullable: false, pk: true, identity: false, computed: false, ordinal: 1 }, { name: "a", type: "nvarchar(50)", nullable: true, pk: false, identity: false, computed: false, ordinal: 2 }];
  const objects: import("../ipc/contract").SnapObject[] = [];
  let id = 1;
  for (let i = 0; i < 20_000; i++) objects.push({ id: id++, schema: "dbo", name: `t${String(i).padStart(5, "0")}`, kind: "table", columns: cols });
  for (let i = 0; i < 2_000; i++) objects.push({ id: id++, schema: "dbo", name: `v${i}`, kind: "view", columns: cols });
  for (let i = 0; i < 3_000; i++) objects.push({ id: id++, schema: "dbo", name: `p${i}`, kind: "proc", params: [] });
  const other = objects.slice(0, 100);
  const entry = (db: string, objs: typeof objects, version: number) => ({ key: snapKey(PID, db), profileId: PID, database: db, status: "fresh" as const, snapshot: { profileId: PID, database: db, status: "fresh" as const, objects: objs, fks: [] }, version });
  useProfiles.setState((s) => ({ profiles: [...s.profiles, { id: PID, name: "Bench catalog", engine: "mssql", host: "bench", port: 1, auth: "sql", username: "x", databaseDefault: "Big", environment: "dev", color: null, groupName: null, tlsMode: "mandatory", trustCert: false, caPath: null, timeoutS: 15, commandTimeoutS: 0, options: null, createdAt: 0, updatedAt: 0 } as never] }));
  useConnections.setState((s) => ({ order: [...s.order, PID], servers: { ...s.servers, [PID]: { profileId: PID, sessionId: "bench", status: "connected", databases: [{ name: "Big", isSystem: false }, { name: "Other", isSystem: false }] } } }));
  useSnapshots.setState((s) => ({ entries: { ...s.entries, [snapKey(PID, "Big")]: entry("Big", objects, 1), [snapKey(PID, "Other")]: entry("Other", other, 1) } }));
  const ex = useExplorer.getState();
  ex.setExpanded((prev) => new Set([...prev, `s:${PID}`, dbKey(PID, "Big"), dbKey(PID, "Other")]));
  for (let i = 0; i < 5; i++) await raf();
  const tables = catKey(PID, "Big", "tables");
  const tree = document.querySelector<HTMLElement>("[data-q-explorer] [role='tree']");
  try {
    if (!tree) throw new Error("Explorer tree not mounted");
    const expand: number[] = [];
    for (let i = 0; i < runs + 1; i++) {
      const t0 = performance.now();
      ex.toggle(tables, true);
      await raf();
      expand.push(performance.now() - t0);
      ex.toggle(tables, false);
      await raf();
      await raf();
    }
    expand.shift(); // the first build also groups the snapshot (once per snapshot)
    ex.toggle(tables, true);
    for (let i = 0; i < 3; i++) await raf();
    // Scroll into the 20,000 tables, one step per frame; count tree renders.
    const tablesRow = [...tree.querySelectorAll<HTMLElement>("[role='treeitem']")].find((r) => r.getAttribute("aria-label")?.startsWith("Tables, 20000"));
    tree.scrollTop = (Number(tablesRow?.style.top.replace("px", "")) || 0) + 240;
    for (let i = 0; i < 3; i++) await raf();
    const renders0 = treeStats.renders;
    const scroll: number[] = [];
    /** Frame times of the steps that rendered the tree (a new block of rows), apart from the others. */
    const renderFrames: number[] = [];
    const steps = 240;
    let last = await raf();
    for (let i = 0; i < steps; i++) {
      const r0 = treeStats.renders;
      tree.scrollTop += 37;
      const now = await raf();
      scroll.push(now - last);
      if (treeStats.renders !== r0) renderFrames.push(now - last);
      last = now;
    }
    const renders = treeStats.renders - renders0;
    // A metadata patch to another (collapsed) database while 20,000 rows are expanded.
    const patch: number[] = [];
    for (let i = 0; i < runs; i++) {
      const t0 = performance.now();
      useSnapshots.setState((s) => ({ entries: { ...s.entries, [`${PID}|other`]: entry("Other", [...other], 2 + i) } }));
      await raf();
      patch.push(performance.now() - t0);
      await raf();
    }
    // Search keystrokes over 25,000 objects (the pure match + group + sort the search box runs); the first, cold call
    // (JIT) is reported apart, as for metric 25.
    const cold0 = performance.now();
    searchRows(PID, "Big", "mssql", objects, "t", "all", new Set());
    const searchCold = performance.now() - cold0;
    const search: number[] = [];
    for (const q of ["t", "t1", "t12", "t123", "v1", "p2", "x", "t0001", "t", "v", "p", "t9"]) {
      const t0 = performance.now();
      searchRows(PID, "Big", "mssql", objects, q, "all", new Set());
      search.push(performance.now() - t0);
    }
    // Group by schema on the 25,000-object database.
    const group: number[] = [];
    for (let i = 0; i < runs; i++) {
      const t0 = performance.now();
      useSettings.getState().set({ explorerSchemaGroups: [...before.groups, `${PID}|Big`] });
      await raf();
      group.push(performance.now() - t0);
      useSettings.getState().set({ explorerSchemaGroups: before.groups });
      await raf();
      await raf();
    }
    // Collapse all with the 20,000-table folder open; the user's own expansion and folded rows come back afterwards.
    const collapse: number[] = [];
    const { expanded: e0, collapsedEnvs, collapsedGroups, selected } = useExplorer.getState();
    const folded = { expanded: e0, collapsedEnvs, collapsedGroups, selected };
    try {
      for (let i = 0; i < runs; i++) {
        useExplorer.setState(folded);
        await raf();
        await raf();
        const t0 = performance.now();
        collapseAll();
        await raf();
        collapse.push(performance.now() - t0);
      }
    } finally {
      useExplorer.setState(folded);
    }
    return { expand, scroll, renderFrames, renders, steps, patch, search, searchCold, group, collapse, objects: objects.length };
  } finally {
    useExplorer.getState().setExpanded((prev) => new Set([...prev].filter((k) => !k.includes(PID))));
    useSnapshots.setState((s) => {
      const { [snapKey(PID, "Big")]: _a, [snapKey(PID, "Other")]: _b, ...rest } = s.entries;
      return { entries: rest };
    });
    useConnections.setState((s) => {
      const { [PID]: _c, ...rest } = s.servers;
      return { servers: rest, order: s.order.filter((x) => x !== PID) };
    });
    useProfiles.setState((s) => ({ profiles: s.profiles.filter((p) => p.id !== PID) }));
    useSettings.getState().set({ explorerVisible: before.visible, explorerAutoHide: before.autoHide, explorerSchemaGroups: before.groups });
  }
}

/** Smoke test: the Explorer's dock width (the layout audit shoots the narrowest and the widest). */
async function explorerWidth(px: number) {
  const { useUi } = await import("../store/ui");
  useUi.getState().setExplorer({ explorerWidth: px });
}

/** Smoke test: the activity monitor for a profile (as Explorer → Activity monitor). */
async function openMonitor(profileId: string) {
  const { openActivityMonitor } = await import("../monitor/monitorActions");
  openActivityMonitor(profileId);
}

/** Smoke test: Explorer → Disconnect for a profile. */
async function disconnect(profileId: string) {
  const { disconnectServer } = await import("./actions");
  await disconnectServer(profileId);
}

export function installBench() {
  benchMarks.on = true; // L3: the app records bench timings only while the harness is installed
  /** Smoke diagnostics: each grid staging's table, whether its rows finished loading, and why each cell of row 0 is locked. */
  const stagingInfo = async () => {
    const { stagings } = await import("../results/staging");
    return [...stagings.entries()].map(([key, s]) => ({
      key, table: s.edit.table, complete: (s.src as { complete?: boolean }).complete ?? null,
      locks: s.src.columns.map((c) => ({ name: c.name, ordinal: c.ordinal, lock: s.lockReason({ kind: "existing", row: 0 }, c.ordinal) })),
    }));
  };
  (window as unknown as { __bench: unknown }).__bench = {
    stagingInfo,
    ready: true,
    timeOrigin: performance.timeOrigin,
    marks: () => ({ navigationToNow: performance.now() }),
    setupFixture,
    setupOracle,
    erd,
    monitorApply,
    deadlockRender,
    explorerTree,
    explorerWidth,
    openMonitor,
    disconnect,
    useProd,
    showProdTxUpdate,
    setEditorText,
    modify,
    activate,
    themeMode,
    editorText,
    editorPosition,
    startConcurrent,
    rpc,
    typing,
    typingQuickDiff,
    compareOpen,
    tier1,
    tabSwitch,
    tabSwitch30,
    stripTabs,
    closeStripTabs,
    schemaStatus,
    openSchemaTab,
    themeSwitch30,
    fontSwitch30,
    bigResult,
    resultBudget,
    resultHoldings,
    stopConcurrent,
    closeTabs: async (ids: string[]) => {
      for (const id of ids) await closeTab(id);
    },
    chartToggle,
    resultLayouts,
    ledgerStrip,
    manyResultSets,
    manyResultSetsDone,
    frameDrops,
    messageFlood,
    ipcTimings,
    completionStats: () => completionStats,
    dbSwitch: () => benchMarks.dbSwitch,
    firstBatch: () => benchMarks.firstBatch,
  };
}

const p95 = (a: number[]) => {
  const s = [...a].sort((x, y) => x - y);
  return s.length ? s[Math.min(s.length - 1, Math.ceil(s.length * 0.95) - 1)] : NaN;
};

/**
 * Tauri bench mode (QUERITHM_BENCH=1): runs the UI metrics inside the real webview (WebKitGTK on Linux, §14 gate)
 * and writes $DATA/querithm/bench/app-<time>.json for scripts/bench/run.mjs --app.
 */
export async function runAppBench(bootMs: number) {
  await sleep(2000);
  // OS keyring roundtrip through the shell (Secret Service / Credential Manager / Keychain).
  let keyring = "ok";
  try {
    await shell.secretSet("bench-probe", "probe-value");
    if (!(await shell.secretExists("bench-probe"))) keyring = "set but not found";
    await shell.secretDelete("bench-probe");
    if (await shell.secretExists("bench-probe")) keyring = "delete failed";
  } catch (e) {
    keyring = `error: ${(e as Error).message ?? e}`;
  }
  const typingR = await typing(150, 12_000);
  const t1 = await tier1(200, 12_000);
  const tabs = await tabSwitch(40);
  const big = await bigResult(1_000_000, 40, 180);
  const refresh = [...big.scrollFrames].sort((a, b) => a - b)[Math.floor(big.scrollFrames.length / 2)];
  const result = {
    date: new Date().toISOString(),
    userAgent: navigator.userAgent,
    bootMs,
    keyring,
    typingWorkP95: p95(typingR.work),
    typingToPaintP95: p95(typingR.toPaint),
    tier1P95: p95(t1),
    tabSwitchP95: p95(tabs),
    firstBatchMs: big.firstBatchMs,
    fullFetchMs: big.fullFetchMs,
    scrollP95: p95(big.scrollFrames),
    scrollRefreshMs: refresh,
    longScrollFrames: big.scrollFrames.filter((f) => f > refresh + 1.5).length,
  };
  const fs = await import("@tauri-apps/plugin-fs");
  await fs.mkdir("querithm/bench", { baseDir: fs.BaseDirectory.Data, recursive: true }).catch(() => {});
  await fs.writeTextFile(`querithm/bench/app-${Date.now()}.json`, JSON.stringify(result, null, 2), { baseDir: fs.BaseDirectory.Data });
  return result;
}
