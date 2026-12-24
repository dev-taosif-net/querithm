// What the benchmark (run.mjs) needs around the sidecar: calling it, dialing its data socket, removing its folders, and a relay
// that adds network latency. In a file of its own so that __tests__/harness.test.ts can test it without a sidecar.
import { rm, writeFile } from "node:fs/promises";
import net from "node:net";
import readline from "node:readline";
import tls from "node:tls";

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/**
 * Connects to the data socket of a sidecar that is still starting. A loaded machine needs more than a few seconds for that, so
 * it waits up to `timeoutMs`; a sidecar that has ended will never listen, so that ends the wait at once. Either failure says in
 * one sentence what happened, with the last error of the socket.
 */
export async function connectToSidecar(child, sock, timeoutMs = 60_000) {
  let failed = null; // spawn itself failed (no such file, no rights): no exit code comes then
  child.on("error", (e) => { failed = e; });
  const started = Date.now();
  for (;;) {
    let last;
    try {
      return await new Promise((resolve, reject) => {
        const c = net.createConnection(sock);
        c.once("connect", () => { c.removeListener("error", reject); resolve(c); });
        c.once("error", reject);
      });
    } catch (e) {
      last = e;
    }
    if (failed) throw new Error(`the sidecar could not be started: ${failed.message}`);
    if (child.exitCode !== null || child.signalCode !== null) throw new Error(`the sidecar ended (${child.signalCode ?? `exit code ${child.exitCode}`}) before it listened on its data socket (${last.message})`);
    if (Date.now() - started > timeoutMs) throw new Error(`the sidecar runs but did not listen on its data socket within ${Math.round(timeoutMs / 1000)} s (${last.message})`);
    await sleep(50);
  }
}

/**
 * Removes the folders a stopped sidecar worked in, once it has ended (Windows keeps its files locked until then). Never throws:
 * a folder that stays is named, and is no reason to lose the run's numbers.
 */
export async function removeWhenGone(child, dirs, timeoutMs = 10_000) {
  if (child.exitCode === null && child.signalCode === null) {
    let timer;
    const gone = await Promise.race([new Promise((r) => child.once("exit", () => r(true))), new Promise((r) => { timer = setTimeout(() => r(false), timeoutMs); })]);
    clearTimeout(timer); // else it keeps a script that has ended waiting
    if (!gone) child.kill("SIGKILL");
  }
  await removeFolders(dirs);
}

/** Removes folders of the temp folder; one that cannot be removed is named, and never fails the run. */
export async function removeFolders(dirs) {
  for (const dir of dirs) {
    try {
      await rm(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
    } catch (e) {
      console.log(`  the folder ${dir} could not be removed: ${e.message}`);
    }
  }
}

/**
 * JSON-RPC with a sidecar over its stdin and stdout. When the sidecar ends, every call and wait that is open fails at once with
 * that reason, and so does each later one: nothing waits for an answer that cannot come. `ended()` is that reason, or null.
 * `stop()` drops them without a word, for an end that is wanted; `fail(error)` ends them for another reason.
 */
export function rpcClient(child) {
  let id = 1;
  let ended = null;
  const pending = new Map();
  const listeners = new Set();
  // Work started by a request runs in the background, so its final notification can beat the reply that names it.
  const recent = [];
  const fail = (error) => {
    if (ended) return;
    ended = error;
    for (const p of pending.values()) { quiet(p.promise); p.reject(error); }
    for (const l of [...listeners]) l.reject(error);
    pending.clear();
  };
  /** A caller that waits for something else first hears the reason there; a promise it never looks at must not end the script. */
  const quiet = (promise) => { promise.catch(() => {}); return promise; };
  child.once("error", (e) => fail(new Error(`the sidecar could not be started: ${e.message}`)));
  child.once("exit", (code, signal) => fail(new Error(`the sidecar ended (${signal ? `signal ${signal}` : `exit code ${code}`})`)));
  child.stdin.on("error", () => {}); // a write to a sidecar that has just ended: its exit is told above
  readline.createInterface({ input: child.stdout }).on("line", (line) => {
    let m;
    try {
      m = JSON.parse(line);
    } catch {
      // A sidecar that is killed while it writes leaves half a line; its exit then fails what waited for the rest.
      if (!ended) console.log(`  the sidecar wrote a line that is no message: ${line.slice(0, 80)}`);
      return;
    }
    if (m.id != null && pending.has(m.id)) {
      const p = pending.get(m.id);
      pending.delete(m.id);
      m.error ? p.reject(new Error(m.error.message)) : p.resolve(m.result);
    } else if (m.method) {
      recent.push([m.method, m.params]);
      if (recent.length > 5000) recent.shift();
      for (const l of [...listeners]) if (l.pred(m.method, m.params)) l.resolve(m.params);
    }
  });
  const call = (method, params) => {
    if (ended) return quiet(Promise.reject(ended));
    const open = Promise.withResolvers();
    pending.set(id, open);
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: id++, method, ...(params ? { params } : {}) }) + "\n");
    return open.promise;
  };
  /** `replay`: also match notifications already received; only for predicates on an id the reply returned. */
  const until = (pred, timeout = 120_000, label = pred.toString(), replay = false) => {
    const hit = replay ? recent.find(([m, p]) => pred(m, p)) : undefined;
    if (hit) return Promise.resolve(hit[1]);
    if (ended) return quiet(Promise.reject(ended));
    const { promise, resolve, reject } = Promise.withResolvers();
    const drop = () => { clearTimeout(t); listeners.delete(l); };
    const l = { pred, drop, resolve: (p) => { drop(); resolve(p); }, reject: (e) => { drop(); reject(e); } };
    const t = setTimeout(() => l.reject(new Error(`timeout after ${timeout} ms waiting for ${label}`)), timeout);
    listeners.add(l);
    return quiet(promise);
  };
  const stop = () => {
    ended ??= new Error("the sidecar was stopped");
    for (const l of [...listeners]) l.drop();
    pending.clear();
  };
  return { call, until, stop, fail, ended: () => ended };
}

/**
 * A TCP relay on a port of its own that makes a server look `roundTripMs` further away: every piece waits half of that in each
 * direction, and the first one also the round trip a new connection costs. In the harness and not in the server's container,
 * where it would need `tc` and rights the image does not have. Timers are too coarse for this (about 15 ms on Windows), so it
 * looks again on every turn of the event loop while a piece waits.
 *
 * `trips()`: how often a client asked and got an answer so far (one more each time it sends after having received).
 */
export async function latencyRelay(host, port, roundTripMs) {
  const sockets = new Set();
  let trips = 0;
  const waiting = []; // [due time, send], in the order they came: each direction has the same delay
  let turning = false;
  const turn = () => {
    const now = performance.now();
    while (waiting.length && waiting[0][0] <= now) waiting.shift()[1]();
    if (waiting.length) setImmediate(turn);
    else turning = false;
  };
  const later = (due, send) => {
    let i = waiting.length;
    while (i > 0 && waiting[i - 1][0] > due) i--; // only a new connection's first piece comes out of turn
    waiting.splice(i, 0, [due, send]);
    if (!turning) { turning = true; setImmediate(turn); }
  };
  const server = net.createServer({ noDelay: true, allowHalfOpen: true }, (client) => {
    const opened = performance.now() + roundTripMs;
    const upstream = net.createConnection({ host, port, noDelay: true, allowHalfOpen: true });
    let answered = true;
    const due = () => Math.max(performance.now(), opened) + roundTripMs / 2;
    for (const [from, to] of [[client, upstream], [upstream, client]]) {
      sockets.add(from);
      from.on("data", (piece) => {
        if (from === client && answered) { trips++; answered = false; }
        if (from === upstream) answered = true;
        later(due(), () => { if (!to.destroyed) to.write(piece); });
      });
      from.on("end", () => later(due(), () => to.end()));
      from.on("error", () => to.destroy());
      from.on("close", () => { sockets.delete(from); later(due(), () => to.destroy()); });
    }
  });
  await new Promise((resolve, reject) => { server.once("error", reject); server.listen(0, "127.0.0.1", resolve); });
  return {
    port: server.address().port,
    trips: () => trips,
    close: () => { server.close(); for (const s of sockets) s.destroy(); },
  };
}

/**
 * Writes the certificate authority of a fixture's server to `file`, read from the TLS handshake, and returns its path: a profile
 * can name it and check the certificate in full. Only for the fixture on this machine: it trusts whoever answers.
 */
export async function authorityFile(host, port, file, timeoutMs = 30_000) {
  const socket = tls.connect({ host, port, rejectUnauthorized: false });
  try {
    await new Promise((resolve, reject) => {
      socket.once("secureConnect", resolve);
      socket.once("error", reject);
      socket.setTimeout(timeoutMs, () => reject(new Error(`no TLS handshake with ${host}:${port} within ${timeoutMs / 1000} s`)));
    });
    let cert = socket.getPeerCertificate(true);
    while (cert.issuerCertificate && cert.issuerCertificate !== cert) cert = cert.issuerCertificate;
    await writeFile(file, `-----BEGIN CERTIFICATE-----\n${cert.raw.toString("base64").match(/.{1,64}/g).join("\n")}\n-----END CERTIFICATE-----\n`);
    return file;
  } finally {
    socket.destroy();
  }
}
