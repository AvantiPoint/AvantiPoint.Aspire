import test from "node:test";
import assert from "node:assert/strict";
import { timingSafeEqual } from "node:crypto";
import { readFile } from "node:fs/promises";
import { gzipSync } from "node:zlib";

// Only the Cloudflare runtime and outbound transports are replaced. Use real Web Crypto, JWTs and streams.
const file = new URL("../../../../src/AvantiPoint.Aspire.Hosting.Cloudflare/Dashboard/Assets/worker.mjs", import.meta.url);
const source = (await readFile(file, "utf8")).replace('import { DurableObject } from "cloudflare:workers";',
    'class DurableObject { constructor(ctx, env) { this.ctx = ctx; this.env = env; } }');
crypto.subtle.timingSafeEqual = timingSafeEqual;
const { default: worker, DashboardContainer } =
    await import("data:text/javascript;base64," + Buffer.from(source).toString("base64"));

const signing = { name: "RSASSA-PKCS1-v1_5", modulusLength: 2048,
    publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256" };
const pair = await crypto.subtle.generateKey(signing, true, ["sign", "verify"]);
const publicKey = { ...await crypto.subtle.exportKey("jwk", pair.publicKey), kid: "current", use: "sig" };
const team = "https://test.cloudflareaccess.com";
const now = Math.floor(Date.now() / 1000);
const base64 = part => Buffer.from(JSON.stringify(part)).toString("base64url");
async function sign(claims = {}, headers = {}) {
    const unsigned = base64({ alg: "RS256", kid: "current", ...headers }) + "." + base64({
        aud: ["dashboard-test"], sub: "user-id", email: "Dev@example.com", type: "app", iss: team,
        exp: now + 3600, iat: now - 60, nbf: now - 60, ...claims
    });
    const signature = await crypto.subtle.sign(signing, pair.privateKey, Buffer.from(unsigned));
    return unsigned + "." + Buffer.from(signature).toString("base64url");
}
const valid = await sign();
const browser = "https://ui.example.com";
const ingestion = "https://ingest.example.com";
const primary = "a".repeat(40);
const previous = "b".repeat(40);
const backend = [];
globalThis.fetch = async (url, options) => {
    if (url === team + "/cdn-cgi/access/certs") return Response.json({ keys: [publicKey] });
    backend.push(new Request(url, options));
    return new Response(null, { status: 204 });
};

function fixture(options = {}) {
    const calls = [], starts = [], pending = [], storage = new Map();
    const container = {
        running: false,
        start({ env }) { starts.push(env); this.running = true; },
        async destroy() { this.running = false; },
        async setInactivityTimeout(value) { this.idle = value; },
        getTcpPort(port) {
            return {
                async fetch(target, init) {
                    const request = target instanceof Request ? target : new Request(target, init);
                    if (new URL(request.url).pathname === "/health") return new Response("OK");
                    calls.push({ port, request });
                    if (request.headers.has("upgrade")) return { webSocket: {}, status: 101 };
                    return Response.json({});
                }
            };
        }
    };
    const env = {
        ACCESS_AUD: "dashboard-test", ACCESS_ISSUER: team, ACCESS_EMAILS: '["dev@example.com"]',
        DEPLOYMENT_ID: "shop-production", CONTAINER_ENV: "{}", OTLP_HOST: "ingest.example.com",
        DASHBOARD_HOST: "ui.example.com", TELEMETRY_ENABLED: "true", OTLP_KEY: primary,
        OTLP_PREVIOUS_KEY: previous, RESOURCE_READ_TOKEN: "read-only", ...options
    };
    const ctx = {
        container,
        storage: { get: key => storage.get(key), put: (key, value) => storage.set(key, value) },
        waitUntil: promise => pending.push(promise),
        blockConcurrencyWhile: action => action()
    };
    let instance;
    const reopen = () => { instance = new DashboardContainer(ctx, env); };
    env.DASHBOARD = {
        idFromName: name => name,
        get(id) { assert.equal(id, "shop-production"); return instance; }
    };
    reopen();
    return { env, calls, starts, pending, container, reopen, direct: request => instance.fetch(request),
        send: (url, init) => worker.fetch(new Request(url, init), env) };
}

const access = token => ({ "cf-access-jwt-assertion": token });
function exportRequest(token = primary, type = "application/json", body = '{"resourceLogs":[{}]}', extra = {}) {
    return { method: "POST", headers: { authorization: "Bearer " + token, "content-type": type, ...extra }, body };
}

test("all frontend surfaces fail closed, including the DO and alternate hostnames", async () => {
    const { send, starts, direct } = fixture();
    for (const path of ["/", "/_framework/blazor.web.js", "/_blazor", "/api/resources", "/logs", "/v1/logs"]) {
        assert.ok([403, 404].includes((await send(browser + path)).status));
    }
    assert.equal((await direct(new Request(browser))).status, 403);
    assert.equal((await send(browser, { headers: { cookie: "CF_Authorization=" + valid } })).status, 403);
    for (const other of ["http://ui.example.com", browser + ":444", "https://preview.example.workers.dev",
        "https://other.example.com", browser + "/health", browser + "/v1/logs"]) {
        assert.equal((await send(other, { headers: access(valid) })).status, 404);
    }
    assert.equal((await send(browser, { headers: { ...access(valid), host: "other.example.com" } })).status, 404);
    assert.equal(starts.length, 0);
});

test("Access validates signatures, issuer, application audience, email and lifetimes", async () => {
    const { send, starts } = fixture();
    for (const claims of [{ iss: "https://other.cloudflareaccess.com" }, { aud: ["staging"] },
        { exp: now - 10 }, { nbf: now + 120 }, { iat: now + 120 }, { nbf: undefined },
        { type: "org" }, { email: "another@example.com" }, { sub: "" }, { sub: " " }, { common_name: "service" },
        { service_token_status: true }, { service_token_id: "service" }]) {
        assert.equal((await send(browser, { headers: access(await sign(claims)) })).status, 403);
    }
    for (const token of ["not.a.jwt", valid.slice(0, -10) + "Z", await sign({}, { alg: "none" }),
        await sign({}, { kid: "missing" })]) {
        assert.equal((await send(browser, { headers: access(token) })).status, 403);
    }
    assert.equal(starts.length, 0);
    const members = fixture({ ACCESS_EMAILS: '["*"]' });
    assert.equal((await members.send(browser, { headers: access(await sign({ email: "member@example.com" })) })).status, 200);
    assert.equal((await members.send(browser, { headers: access(await sign({ sub: "", email: undefined })) })).status, 403);
});

test("Blazor handshake preserves WebSocket and trusted forwarding and strips credentials", async () => {
    const { send, calls } = fixture();
    const headers = { ...access(valid), authorization: "Bearer leak", upgrade: "websocket",
        "x-forwarded-host": "attacker.example.com", "x-forwarded-proto": "http",
        "cookie": "CF_Authorization=private; .Aspire.Dashboard.Antiforgery.test=value; access=secret" };
    assert.equal((await send(browser + "/_blazor", { headers })).status, 403);
    assert.equal((await send(browser + "/_blazor", { headers: { ...headers, origin: "https://elsewhere.test" } })).status, 403);
    headers.origin = browser;
    assert.equal((await send(browser + "/_blazor?id=connection", { headers })).status, 101);
    assert.equal(calls[0].port, 18888);
    const request = calls[0].request;
    assert.equal(request.url, "http://container/_blazor?id=connection");
    assert.equal(request.headers.get("cookie"), ".Aspire.Dashboard.Antiforgery.test=value");
    assert.equal(request.headers.get("x-forwarded-host"), "ui.example.com");
    assert.equal(request.headers.get("x-forwarded-proto"), "https");
    assert.equal(request.headers.has("cf-access-jwt-assertion"), false);
    assert.equal(request.headers.has("authorization"), false);
});

test("ingestion limits, authentication and signal routing are independent of the browser", async () => {
    const { send, starts } = fixture({ OTLP_MAX_BYTES: 100 });
    const path = ingestion + "/v1/logs";
    assert.equal((await send(path, { method: "POST", headers: access(valid) })).status, 401);
    assert.equal((await send(path, exportRequest("c".repeat(40)))).status, 401);
    assert.equal((await send(path)).status, 405);
    assert.equal((await send(ingestion + "/_blazor", exportRequest())).status, 404);
    assert.equal((await send(path + "?x=1", exportRequest())).status, 404);
    assert.equal((await send(path, exportRequest(primary, "text/plain"))).status, 415);
    assert.equal((await send(path, exportRequest(primary, "application/json", "x".repeat(101)))).status, 413);
    assert.equal((await send(path, exportRequest(primary, "application/json", gzipSync("x".repeat(500)),
        { "content-encoding": "gzip" }))).status, 413);
    assert.equal((await fixture({ TELEMETRY_ENABLED: "false" }).send(path, exportRequest())).status, 404);
    assert.equal((await fixture({ OTLP_KEY: "" }).send(path, exportRequest(previous))).status, 401);
    assert.equal(starts.length, 0);
});

test("authenticated Cloudflare destination checks need no VM or downstream forwarding", async () => {
    const { send, starts, calls, pending } = fixture({ OTLP_MAX_BYTES: 128, FORWARD_URL: "https://backend.example.com" });
    const logs = ingestion + "/v1/logs", traces = ingestion + "/v1/traces";
    const empty = '{"resourceLogs":[]}';
    assert.equal((await send(logs, exportRequest("wrong", "application/json", empty))).status, 401);
    assert.equal((await send(logs, exportRequest(primary, "application/json", empty.padEnd(129)))).status, 413);
    for (const [path, request] of [
        [logs, exportRequest(primary, "application/json", ' \t{ "resourceLogs" : [\r\n] }\n')],
        [traces, exportRequest(previous, "application/json; charset=utf-8", gzipSync('{"resourceSpans":[]}'),
            { "content-encoding": "gzip" })]
    ]) {
        const result = await send(path, request);
        assert.equal(result.status, 200);
        assert.equal(result.headers.get("content-type"), "application/json");
        assert.equal(await result.text(), "{}");
    }
    assert.equal(starts.length, 0);
    assert.equal(pending.length, 0);
    assert.equal(calls.length, 0);
});

test("only the exact empty JSON envelope for the matching signal short-circuits", async () => {
    const { send, calls } = fixture();
    const payloads = [
        '{"resourceLogs":[{}],"resourceLogs":[]}',
        '{"resourceLogs":[],"resourceLogs":[{}]}',
        '{"resourceLogs":[],"extra":true}',
        '{"resourceSpans":[]}',
        '{"resourceLogs":[{}]}',
        '{"resourceLogs":[]}{}',
        '{"resourceLogs":\u00a0[]}'
    ];
    for (const body of payloads) {
        await send(ingestion + "/v1/logs", exportRequest(primary, "application/json", body));
    }
    await send(ingestion + "/v1/metrics", exportRequest(primary, "application/json", '{"resourceLogs":[]}'));
    await send(ingestion + "/v1/logs", exportRequest(primary, "application/x-protobuf", '{"resourceLogs":[]}'));
    assert.equal(calls.length, payloads.length + 2);
    assert.deepEqual(await Promise.all(calls.slice(0, payloads.length).map(c => c.request.text())), payloads);
});

test("a pre-existing collector binding gets only accepted signals and its own auth", async () => {
    const deliveries = [];
    const { send, pending } = fixture({
        FORWARD: { fetch: async request => { deliveries.push(request); return new Response(); } },
        FORWARD_AUTHORIZATION: "Bearer collector"
    });
    assert.equal((await send(ingestion + "/v1/logs", exportRequest("wrong"))).status, 401);
    assert.equal((await send(ingestion + "/v1/logs", exportRequest())).status, 200);
    await Promise.all(pending);
    assert.equal(deliveries.length, 1);
    assert.equal(new URL(deliveries[0].url).pathname, "/v1/logs");
    assert.equal(deliveries[0].headers.get("authorization"), "Bearer collector");
    assert.equal(deliveries[0].headers.has("x-otlp-api-key"), false);
});

test("both active exporter keys reach the same container, private OTLP auth survives DO eviction and backend uses independent auth", async () => {
    const { send, env, starts, calls, reopen, pending, container } = fixture({
        FORWARD_URL: "https://backend.example.com/otlp", FORWARD_AUTHORIZATION: "Bearer persistent"
    });
    const responses = await Promise.all([
        send(ingestion + "/v1/logs", exportRequest()),
        send(ingestion + "/v1/traces", exportRequest(previous, "application/json", gzipSync('{"resourceSpans":[{}]}'),
            { "content-encoding": "gzip" })),
        send(browser, { headers: access(valid) })
    ]);
    assert.deepEqual(responses.map(response => response.status), [200, 200, 200]);
    assert.equal(starts.length, 1);
    assert.equal(container.idle, 900000);
    const key = starts[0].DASHBOARD__OTLP__PRIMARYAPIKEY;
    assert.equal(key.length, 64);
    assert.notEqual(key, primary);
    assert.equal(starts[0].CF_DASHBOARD_COMMAND_TOKEN, undefined);
    reopen();
    env.OTLP_PREVIOUS_KEY = "";
    assert.equal((await send(ingestion + "/v1/metrics", exportRequest(previous))).status, 401);
    assert.equal((await send(ingestion + "/v1/metrics", exportRequest(primary, "application/x-protobuf", Buffer.of(8, 1)))).status, 200);
    await Promise.all(pending);
    assert.equal(starts.length, 1);
    const exports = calls.filter(call => call.port === 18890);
    assert.equal(exports.length, 3);
    for (const { request } of exports) {
        assert.equal(request.headers.get("x-otlp-api-key"), key);
        assert.equal(request.headers.has("authorization"), false);
    }
    assert.equal(backend.length, 3);
    for (const request of backend) {
        assert.equal(request.headers.get("authorization"), "Bearer persistent");
        assert.equal(request.headers.has("x-otlp-api-key"), false);
    }
    assert.deepEqual(await backend.find(r => r.url.endsWith("/v1/traces")).json(), { resourceSpans: [{}] });
    container.running = false;
    assert.equal((await send(browser, { headers: access(valid) })).status, 200);
    assert.equal(starts.length, 2);
});

test("always-on warmup and privileged command changes respect explicit restart authorization", async () => {
    const { env, starts, reopen, send } = fixture({ IDLE_SECONDS: 0, RESOURCE_COMMAND_TOKEN: "restart" });
    await worker.scheduled({}, env);
    assert.equal(starts[0].CF_DASHBOARD_COMMAND_TOKEN, undefined);
    env.CONTAINER_ENV = '{"CF_DASHBOARD_ALLOW_RESTART":"true"}';
    reopen();
    await worker.scheduled({}, env);
    assert.equal(starts[1].CF_DASHBOARD_COMMAND_TOKEN, "restart");
    env.RESOURCE_COMMAND_TOKEN = env.RESOURCE_READ_TOKEN;
    reopen();
    assert.equal((await send(browser, { headers: access(valid) })).status, 503);
    assert.equal(starts.length, 2);
});

test("simultaneous requests wait for readiness after an unexpected container exit", async () => {
    const { send, starts, calls, container } = fixture();
    const open = () => send(browser, { headers: access(valid) });
    assert.equal((await open()).status, 200);
    let release, signal;
    const gate = new Promise(resolve => { release = resolve; });
    const entered = new Promise(resolve => { signal = resolve; });
    container.running = false;
    container.setInactivityTimeout = async () => { signal(); await gate; };
    const first = open();
    await entered;
    const second = open();
    await new Promise(resolve => setTimeout(resolve, 50));
    assert.equal(calls.length, 1);
    release();
    assert.deepEqual((await Promise.all([first, second])).map(r => r.status), [200, 200]);
    assert.equal(starts.length, 2);
});
