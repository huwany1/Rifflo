"use strict";
const cacheName = "rifflo-obs-shell";
const shellUrl = new URL("/", self.location.href).href;

async function fetchShell() {
    const request = new AbortController();
    const deadline = setTimeout(() => request.abort(), 1500);
    try {
        const response = await fetch(shellUrl, { cache: "no-store", redirect: "error", signal: request.signal });
        if (!response.ok || response.headers.get("X-Rifflo-Obs-Shell") !== "1") {
            throw new Error("Rifflo is unavailable");
        }
        // Wait for the page body before replacing or serving the cached shell.
        await response.clone().arrayBuffer();
        return response;
    } finally {
        clearTimeout(deadline);
    }
}

self.addEventListener("install", event => {
    event.waitUntil((async () => {
        const response = await fetchShell();
        const cache = await caches.open(cacheName);
        await cache.put(shellUrl, response);
        await self.skipWaiting();
    })());
});

self.addEventListener("activate", event => event.waitUntil(self.clients.claim()));

async function loadShell() {
    // A successful navigation replaces the offline page with the current app version.
    // The cached page contains the presenter only. Its canvas starts transparent.
    let response;
    try {
        response = await fetchShell();
    } catch {
        return (await caches.match(shellUrl, { cacheName })) ?? Response.error();
    }

    try {
        const cache = await caches.open(cacheName);
        await cache.put(shellUrl, response.clone());
    } catch {
        // Environments which disable local storage can still use the live page.
    }
    return response;
}

self.addEventListener("fetch", event => {
    const url = new URL(event.request.url);
    if (event.request.mode === "navigate" && event.request.method === "GET"
        && url.origin === self.location.origin && url.pathname === "/") {
        event.respondWith(loadShell());
    }
});
