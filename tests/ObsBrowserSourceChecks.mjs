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

function visibilityFixture({ obs = true, hidden = false, openSockets = new Set(), fetch } = {}) {
    const width = 640;
    const height = 128;
    const sockets = [];
    const windowEvents = new Map();
    const documentEvents = new Map();
    const timers = new Map();
    const probes = [];
    let timerId = 0;
    let canvasHasFrame = false;
    const context = {
        createImageData: () => ({ data: new Uint8Array(width * height * 4) }),
        putImageData() { canvasHasFrame = true; },
        clearRect() { canvasHasFrame = false; }
    };
    const canvas = { width, height, getContext: () => context, addEventListener() {} };
    const document = {
        hidden,
        getElementById: () => canvas,
        addEventListener: (name, handler) => documentEvents.set(name, handler)
    };
    const obsstudio = obs ? {} : undefined;

    runInNewContext(script, {
        AbortController,
        ArrayBuffer,
        WebSocket: class {
            messages = [];
            constructor() { sockets.push(this); openSockets.add(this); }
            send(message) { this.messages.push(message); }
            close() { openSockets.delete(this); }
        },
        document,
        navigator: {},
        window: { obsstudio, addEventListener: (name, handler) => windowEvents.set(name, handler) },
        location: { host: "127.0.0.1:47831" },
        performance: { now: () => 0 },
        fetch: async (_, { signal }) => {
            probes.push(signal);
            return fetch ? fetch(signal) : readiness(openSockets.size < 8);
        },
        setTimeout(callback, delay) {
            const id = ++timerId;
            timers.set(id, { callback, delay });
            return id;
        },
        clearTimeout: id => timers.delete(id),
        setInterval: () => 1,
        clearInterval() {}
    });

    return {
        probes, sockets, timers, obsstudio,
        get canvasHasFrame() { return canvasHasFrame; },
        frame(socket) { socket.onmessage({ data: new ArrayBuffer(width * height * 4) }); },
        windowEvent(name, detail) { return windowEvents.get(name)?.({ detail }); },
        documentHidden(hidden) {
            document.hidden = hidden;
            return documentEvents.get("visibilitychange")?.();
        }
    };
}

function readiness(available = true) {
    return {
        status: 204,
        headers: { get: name => name === "X-Rifflo-Obs-Frame-Available" && !available ? "0" : "1" }
    };
}

test("a hidden OBS source releases a frame slot to the next scene", async () => {
    const openSockets = new Set();
    const original = Array.from({ length: 8 }, () => visibilityFixture({ openSockets }));
    for (const source of original) await source.windowEvent("pageshow");
    assert.equal(openSockets.size, 8);

    const incoming = visibilityFixture({ openSockets, hidden: true });
    await incoming.windowEvent("pageshow");
    assert.equal(incoming.probes.length, 0, "A preloaded, initially hidden OBS page doesn't request frames.");
    await incoming.windowEvent("obsSourceVisibleChanged", { visible: true });
    await setImmediate();
    assert.equal(incoming.sockets.length, 0, "The next scene may start showing before the outgoing source is hidden.");
    const [[retryId, retry]] = incoming.timers;
    assert.equal(retry.delay, 500);

    const shared = original[0];
    const sharedConnection = shared.sockets[0];
    sharedConnection.onopen();
    shared.frame(sharedConnection);
    // The shared source is still showing in another scene or dock while program activity changes.
    await shared.windowEvent("obsSourceActiveChanged", { active: false });
    await shared.windowEvent("obsSceneChanged", { name: "Another scene" });
    await shared.windowEvent("obsSourceVisibleChanged", { visible: true });
    await shared.windowEvent("obsSourceVisibleChanged", { active: false });
    assert.ok(openSockets.has(sharedConnection) && shared.canvasHasFrame);
    assert.equal(shared.probes.length, 1, "A duplicate visible event does not reconnect a shared source.");

    const outgoing = original[1];
    const outgoingConnection = outgoing.sockets[0];
    outgoingConnection.onopen();
    outgoing.frame(outgoingConnection);
    await outgoing.windowEvent("obsSourceVisibleChanged", { visible: false });
    assert.ok(!openSockets.has(outgoingConnection) && !outgoing.canvasHasFrame);
    assert.equal(outgoing.timers.size, 0, "A hidden source has no reconnect timer.");
    outgoing.frame(outgoingConnection);
    assert.ok(!outgoing.canvasHasFrame, "Late data from the hidden connection cannot restore its frame.");

    incoming.timers.delete(retryId);
    await retry.callback();
    const replacement = incoming.sockets[0];
    assert.ok(openSockets.has(replacement) && openSockets.size === 8, "The newly visible source acquires the released slot.");
    replacement.onopen();
    incoming.frame(replacement);
    assert.ok(incoming.canvasHasFrame);
    assert.deepEqual(replacement.messages, ["ready", "ack"]);
});

test("OBS hide or navigation cancels readiness, including in older OBS hosts", async () => {
    const respond = [];
    const source = visibilityFixture({ fetch: () => new Promise(resolve => respond.push(resolve)) });
    const first = source.windowEvent("pageshow");
    assert.equal(source.probes.length, 1);
    // The callback predates the custom event and still works if DOM visibility does not change.
    source.obsstudio.onVisibilityChange?.(false);
    assert.ok(source.probes[0].aborted, "Hiding cancels a pending readiness request immediately.");

    source.obsstudio.onVisibilityChange?.(true);
    assert.equal(source.probes.length, 2, "Becoming visible does not wait for the cancelled request.");
    respond[0](readiness());
    await first;
    assert.equal(source.sockets.length, 0, "A stale successful response cannot create a socket.");
    respond[1](readiness());
    await setImmediate();
    assert.equal(source.sockets.length, 1);

    source.windowEvent("pagehide");
    source.obsstudio.onVisibilityChange?.(false);
    source.obsstudio.onVisibilityChange?.(true);
    assert.equal(source.probes.length, 2, "No host event can reconnect a page until it is shown again.");
    assert.equal(source.timers.size, 0);

    const restored = source.windowEvent("pageshow");
    respond[2](readiness());
    await restored;
    assert.equal(source.sockets.length, 2, "A cached page can still reconnect after pageshow.");
});

test("DOM visibility is a fallback in OBS and leaves ordinary background tabs connected", async () => {
    const openSockets = new Set();
    const source = visibilityFixture({ openSockets });
    await source.windowEvent("pageshow");
    source.documentHidden(true);
    assert.equal(openSockets.size, 0);
    source.documentHidden(false);
    await setImmediate();
    assert.equal(openSockets.size, 1);

    const tab = visibilityFixture({ obs: false, hidden: true, openSockets });
    await tab.windowEvent("pageshow");
    assert.equal(openSockets.size, 2, "Ordinary browser tabs may connect while in the background.");
    tab.documentHidden(false);
    tab.documentHidden(true);
    await tab.windowEvent("obsSourceVisibleChanged", { visible: false });
    assert.ok(openSockets.has(tab.sockets[0]), "Backgrounding ordinary tabs cannot disconnect the source.");
});
