// The benchmark's helpers around the sidecar (scripts/bench/harness.mjs), without a sidecar.
import { spawn } from "node:child_process";
import { existsSync, mkdtempSync, writeFileSync } from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { afterEach, describe, expect, it } from "vitest";
// @ts-expect-error -- a plain .mjs script without type declarations.
import { connectToSidecar, latencyRelay, removeWhenGone, rpcClient } from "../harness.mjs";

const cleanups: (() => void)[] = [];
afterEach(() => { for (const c of cleanups.splice(0)) c(); });

/** A stand-in for the sidecar: a node process that runs `code`. */
function child(code: string) {
  const c = spawn(process.execPath, ["-e", code], { stdio: "ignore" });
  cleanups.push(() => c.kill("SIGKILL"));
  return c;
}
const pipe = (name: string) => (process.platform === "win32" ? `\\\\.\\pipe\\qbench-test-${process.pid}-${name}` : path.join(os.tmpdir(), `qbench-test-${process.pid}-${name}.sock`));
/** A server on a free port that answers every piece with the same bytes. */
async function echo(): Promise<number> {
  const server = net.createServer((s) => { s.on("error", () => {}); s.pipe(s); });
  await new Promise<void>((r) => server.listen(0, "127.0.0.1", r));
  cleanups.push(() => server.close());
  return (server.address() as net.AddressInfo).port;
}
const ask = (s: net.Socket, text: string) => new Promise<string>((resolve) => { s.once("data", (d) => resolve(String(d))); s.write(text); });

describe("connectToSidecar", () => {
  it("waits for a sidecar that listens late", async () => {
    const sock = pipe("late");
    const c = child(`setTimeout(() => require("node:net").createServer().listen(${JSON.stringify(sock)}), 700)`);
    const s = await connectToSidecar(c, sock, 20_000);
    expect(s.readyState).toBe("open");
    s.destroy();
  });

  it("stops at once when the sidecar has ended, and says with which code", async () => {
    const started = performance.now();
    await expect(connectToSidecar(child("process.exit(3)"), pipe("ended"), 60_000)).rejects.toThrow(/^the sidecar ended \(exit code 3\) before it listened on its data socket \(connect ENOENT/);
    expect(performance.now() - started).toBeLessThan(20_000);
  });

  it("says so when the sidecar cannot be started or never listens", async () => {
    const missing = spawn(path.join(os.tmpdir(), "no-such-sidecar"), []);
    await expect(connectToSidecar(missing, pipe("missing"), 60_000)).rejects.toThrow(/^the sidecar could not be started: spawn .* ENOENT/);
    await expect(connectToSidecar(child("setInterval(() => {}, 1000)"), pipe("silent"), 1_000)).rejects.toThrow(/^the sidecar runs but did not listen on its data socket within 1 s/);
  });
});

describe("removeWhenGone", () => {
  it("removes the folders once the process that uses them has ended", async () => {
    const dir = mkdtempSync(path.join(os.tmpdir(), "qbench-test-"));
    writeFileSync(path.join(dir, "held.db"), "x");
    // The process sits in the folder and holds the file open: Windows removes neither until it is gone.
    const c = spawn(process.execPath, ["-e", `require("node:fs").openSync("held.db", "r+"); console.log("open"); setInterval(() => {}, 1000)`], { cwd: dir, stdio: ["ignore", "pipe", "ignore"] });
    cleanups.push(() => c.kill("SIGKILL"));
    await new Promise((r) => c.stdout.once("data", r));
    c.kill();
    await removeWhenGone(c, [dir, path.join(dir, "was-never-there")]);
    expect(c.exitCode ?? c.signalCode).not.toBeNull();
    expect(existsSync(dir)).toBe(false);
  });

  it("leaves nothing behind that keeps the script running", async () => {
    const harness = pathToFileURL(path.resolve(__dirname, "../harness.mjs")).href;
    const script = `import { spawn } from "node:child_process"; import { removeWhenGone } from ${JSON.stringify(harness)};
      const c = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], { stdio: "ignore" }); c.kill(); await removeWhenGone(c, [], 60_000);`;
    const c = spawn(process.execPath, ["--input-type=module", "-e", script], { stdio: "ignore" });
    cleanups.push(() => c.kill("SIGKILL"));
    expect(await new Promise((r) => c.once("exit", r))).toBe(0); // within the test's own time limit, not after 60 s
  });
});

/** Answers `echo` with its params, `fail` with an error, `start` after the notification that ends its work, `die` not at all. */
const sidecar = () => {
  const c = spawn(process.execPath, ["-e", `
    const say = (m) => console.log(JSON.stringify(m));
    require("node:readline").createInterface({ input: process.stdin }).on("line", (l) => {
      const { id, method, params } = JSON.parse(l);
      if (method === "echo") say({ id, result: params });
      if (method === "fail") say({ id, error: { message: "no such thing" } });
      if (method === "start") { say({ method: "work.done", params: { id: 5 } }); say({ id, result: { id: 5 } }); }
      if (method === "die") process.exit(7);
      if (method === "cut") process.stdout.write('{"id":' + id + ',"result":"ha', () => process.exit(7));
    });`], { stdio: ["pipe", "pipe", "ignore"] });
  cleanups.push(() => c.kill("SIGKILL"));
  return c;
};

describe("rpcClient", () => {
  it("brings answers, errors and notifications, one that came before its answer too", async () => {
    const { call, until } = rpcClient(sidecar());
    expect(await Promise.all([call("echo", { a: 1 }), call("echo", { a: 2 })])).toEqual([{ a: 1 }, { a: 2 }]);
    await expect(call("fail")).rejects.toThrow("no such thing");
    const { id } = await call("start");
    const done = (m: string, p: { id: number }) => m === "work.done" && p.id === id;
    expect(await until(done, 5_000, "the end", true)).toEqual({ id: 5 });
    await expect(until(done, 50, "the end")).rejects.toThrow("timeout after 50 ms waiting for the end");
  });

  it("fails a call whose answer was cut short by the sidecar's end", async () => {
    const { call } = rpcClient(sidecar());
    await expect(call("cut")).rejects.toThrow("the sidecar ended (exit code 7)");
  });

  it("does not end the script over a time limit that nobody looks at", async () => {
    const { until } = rpcClient(sidecar());
    until(() => false, 10, "a wait nobody looks at"); // an unhandled rejection would fail the test run
    await expect(until(() => false, 30, "the end")).rejects.toThrow("timeout after 30 ms waiting for the end");
  });

  it("fails what waits, and all that comes later, as soon as the sidecar has ended", async () => {
    const { call, until } = rpcClient(sidecar());
    const started = performance.now();
    const work = until(() => false, 60_000, "work that never ends");
    until(() => false, 60_000, "a wait nobody looks at"); // neither this nor the next must end the script
    call("silence");
    await expect(call("die")).rejects.toThrow("the sidecar ended (exit code 7)");
    await expect(work).rejects.toThrow("the sidecar ended (exit code 7)");
    await expect(call("echo")).rejects.toThrow("the sidecar ended (exit code 7)");
    await expect(until(() => true, 60_000)).rejects.toThrow("the sidecar ended (exit code 7)");
    until(() => true, 60_000); // these two neither: an unhandled rejection would fail the test run
    call("echo");
    await new Promise((r) => setTimeout(r, 20));
    expect(performance.now() - started).toBeLessThan(20_000);
  });
});

describe("a sidecar that is stopped on purpose", () => {
  it("drops what waits, its time limits too", async () => {
    const c = sidecar();
    const { call, until, stop, ended } = rpcClient(c);
    await call("echo");
    expect(ended()).toBeNull();
    let heard = "";
    until(() => false, 50, "a wait").then(() => { heard = "resolved"; }, (e: Error) => { heard = e.message; });
    stop();
    c.kill();
    await new Promise((r) => setTimeout(r, 200));
    expect(heard).toBe("");
    await expect(call("echo")).rejects.toThrow("the sidecar was stopped");
  });
});

describe("latencyRelay", () => {
  it("adds the round trip to every answer, one more to a new connection, and counts the trips", async () => {
    const relay = await latencyRelay("127.0.0.1", await echo(), 40);
    cleanups.push(relay.close);
    const s = net.createConnection(relay.port, "127.0.0.1");
    s.setNoDelay(true);
    await new Promise((r) => s.once("connect", r));
    const times: number[] = [];
    for (const text of ["one", "two", "three"]) {
      const t0 = performance.now();
      expect(await ask(s, text)).toBe(text);
      times.push(performance.now() - t0);
    }
    expect(times[0]).toBeGreaterThanOrEqual(75);
    for (const t of times.slice(1)) expect(t).toBeGreaterThanOrEqual(39);
    expect(relay.trips()).toBe(3);
    s.destroy();
  });

  it("keeps the order of what is sent, and passes the end of a connection on", async () => {
    const relay = await latencyRelay("127.0.0.1", await echo(), 10);
    cleanups.push(relay.close);
    const s = net.createConnection(relay.port, "127.0.0.1");
    let got = "";
    s.on("data", (d) => { got += d; });
    const closed = new Promise((r) => s.once("close", r));
    let sent = "";
    for (let i = 0; i < 200; i++) {
      const piece = `${i};`.repeat(500);
      sent += piece;
      s.write(piece);
      if (i % 50 === 0) await new Promise((r) => setTimeout(r, 5));
    }
    s.end();
    await closed;
    expect(got === sent).toBe(true);
  });

  it("closes the client's connection when the server is not there", async () => {
    const free = await echo();
    for (const c of cleanups.splice(0)) c();
    const relay = await latencyRelay("127.0.0.1", free, 10);
    cleanups.push(relay.close);
    const s = net.createConnection(relay.port, "127.0.0.1");
    s.on("error", () => {});
    await new Promise((r) => s.once("close", r));
    expect(s.destroyed).toBe(true);
  });
});
