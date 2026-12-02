import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { setImmediate } from "node:timers/promises";
import { runInNewContext } from "node:vm";

const page = await readFile(new URL("../src/Rifflo/Obs/BrowserSource.html", import.meta.url), "utf8");
const script = page.match(/<script>([\s\S]*?)<\/script>/)[1];

test("an online OBS page retries failed offline shell installs without reconnecting", async () => {
    const width = 640;
    const height = 128;
    const pageEvents = new Map();
    const sockets = [];
    const messages = [];
    const attempts = [];
    let time = 0;
    const serviceWorker = {
        controller: null,
        async register() {
            attempts.push(time);
            if (attempts.length === 1) throw new Error("temporary script request failure");
            // Registration can return before installation finishes, including when it later fails.
            if (attempts.length === 3) this.controller = {};
        }
    };
    const context = {
        createImageData: () => ({ data: new Uint8Array(width * height * 4) }),
        putImageData() {},
        clearRect() {}
    };
    const canvas = { width, height, getContext: () => context, addEventListener() {} };

    runInNewContext(script, {
        AbortController,
        ArrayBuffer,
        WebSocket: class {
            constructor() { sockets.push(this); }
            send(message) { messages.push(message); }
            close() { assert.fail("Registering the offline shell must not interrupt live frames."); }
        },
        document: { getElementById: () => canvas },
        navigator: { serviceWorker },
        window: { addEventListener: (event, handler) => pageEvents.set(event, handler) },
        location: { host: "127.0.0.1:47831" },
        performance: { now: () => time },
        fetch: async () => ({ status: 204, headers: { get: () => "1" } }),
        setTimeout: () => 1,
        clearTimeout() {},
        setInterval: () => 2,
        clearInterval() {}
    });

    await pageEvents.get("pageshow")();
    sockets[0].onopen();
    const frame = new ArrayBuffer(width * height * 4);
    for (time = 1000; time <= 16000; time += 1000) {
        sockets[0].onmessage({ data: time <= 8000 ? "ping" : frame });
        await setImmediate();
    }

    assert.ok(serviceWorker.controller, "The original page gains offline operation while frames are still arriving.");
    assert.deepEqual(attempts, [0, 5000, 10000]);
    assert.equal(sockets.length, 1);
    assert.deepEqual(messages, ["ready", ...Array(16).fill("ack")]);
});

test("the OBS watchdog uses elapsed time when the system clock changes", async () => {
    const width = 640;
    const height = 128;
    const pageEvents = new Map();
    const sockets = [];
    const timeouts = new Map();
    let nextTimer = 0;
    let watchdog;
    let elapsed = 0;
    let wallTime = 60_000;
    let canvasHasFrame = false;
    const context = {
        createImageData: () => ({ data: new Uint8Array(width * height * 4) }),
        putImageData() { canvasHasFrame = true; },
        clearRect() { canvasHasFrame = false; }
    };
    const canvas = { width, height, getContext: () => context, addEventListener() {} };

    runInNewContext(script, {
        AbortController,
        ArrayBuffer,
        Date: { now: () => wallTime },
        WebSocket: class {
            constructor() { sockets.push(this); }
            send() {}
            close() { this.closed = true; }
        },
        document: { getElementById: () => canvas },
        navigator: {},
        window: { addEventListener: (event, handler) => pageEvents.set(event, handler) },
        location: { host: "127.0.0.1:47831" },
        performance: { now: () => elapsed },
        fetch: async () => ({ status: 204, headers: { get: () => "1" } }),
        setTimeout(callback, delay) {
            const timer = ++nextTimer;
            timeouts.set(timer, { callback, delay });
            return timer;
        },
        clearTimeout: timer => timeouts.delete(timer),
        setInterval(callback) { watchdog = callback; return 1; },
        clearInterval() { watchdog = undefined; }
    });

    await pageEvents.get("pageshow")();
    const frame = new ArrayBuffer(width * height * 4);
    const original = sockets[0];
    original.onopen();
    original.onmessage({ data: frame });

    elapsed = 500;
    wallTime += 600_500;
    watchdog();
    assert.ok(canvasHasFrame && !original.closed, "A forward clock change leaves a healthy feed visible.");

    elapsed = 3000;
    original.onmessage({ data: "ping" });
    elapsed = 4500;
    wallTime = 30_000;
    watchdog();
    assert.ok(canvasHasFrame && !original.closed, "A heartbeat extends the watchdog deadline.");

    elapsed = 7500;
    watchdog();
    assert.ok(original.closed && !canvasHasFrame, "A backward clock change still allows a stalled feed to clear.");
    const [retry] = timeouts.values();
    assert.equal(timeouts.size, 1);
    assert.equal(retry.delay, 500);
    await retry.callback();
    assert.equal(sockets.length, 2);
    sockets[1].onopen();
    sockets[1].onmessage({ data: frame });
    assert.ok(canvasHasFrame, "The replacement connection draws again.");
});
