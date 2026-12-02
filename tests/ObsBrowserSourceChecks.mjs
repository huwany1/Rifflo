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
