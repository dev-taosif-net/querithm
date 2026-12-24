// The benchmark's helpers around the sidecar (scripts/bench/harness.mjs), without a sidecar.
import { spawn } from "node:child_process";
import { existsSync, mkdtempSync, writeFileSync } from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { afterEach, describe, expect, it } from "vitest";
// @ts-expect-error -- a plain .mjs script without type declarations.
import { connectToSidecar, latencyRelay, removeWhenGone } from "../harness.mjs";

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
