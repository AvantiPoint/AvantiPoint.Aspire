import { DurableObject } from "cloudflare:workers";

const encoder = new TextEncoder();
const decoder = new TextDecoder("utf-8", { fatal: true });
const signatureAlgorithm = { name: "RSASSA-PKCS1-v1_5", hash: "SHA-256" };
const signals = new Set(["/v1/logs", "/v1/traces", "/v1/metrics"]);
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const digest = text => crypto.subtle.digest("SHA-256", encoder.encode(text));
const hex = bytes => [...new Uint8Array(bytes)].map(b => b.toString(16).padStart(2, "0")).join("");
const error = status => new Response(null, { status, headers: {
    "cache-control": "private, no-store",
    ...(status === 503 || status === 429 ? { "retry-after": "5" } : {})
} });

function decode(segment) {
    if (!/^[A-Za-z0-9_-]+$/.test(segment)) throw new Error("Invalid JWT encoding");
    return Uint8Array.from(atob(segment.replace(/-/g, "+").replace(/_/g, "/")), c => c.charCodeAt(0));
}

// Cache only public signing keys. An unknown kid triggers a bounded refresh for Access key rotation.
let signingKeys;
async function signingKey(issuer, kid) {
    const now = Date.now();
    const cached = signingKeys?.issuer === issuer ? signingKeys : null;
    if (!cached || now - cached.at > 300000 || (!cached.keys.has(kid) && now - cached.at > 5000)) {
        const result = await fetch(issuer + "/cdn-cgi/access/certs", {
            redirect: "manual", signal: AbortSignal.timeout(5000)
        });
        if (!result.ok) throw new Error("Access signing keys unavailable");
        const keys = new Map();
        for (const key of (await result.json()).keys) {
            if (key.kty === "RSA" && key.alg === "RS256" && key.use === "sig" && key.kid) {
                keys.set(key.kid, await crypto.subtle.importKey("jwk", key, signatureAlgorithm, false, ["verify"]));
            }
        }
        signingKeys = { issuer, keys, at: now };
    }
    return signingKeys.keys.get(kid);
}

async function authorizeBrowser(request, env) {
    const jwt = request.headers.get("cf-access-jwt-assertion");
    if (!jwt || jwt.length > 16384 || !env.ACCESS_AUD ||
        !/^https:\/\/[a-z0-9-]+\.cloudflareaccess\.com$/.test(env.ACCESS_ISSUER)) return false;
    const parts = jwt.split(".");
    if (parts.length !== 3) return false;
    const [header, payload, signature] = parts;
    const meta = JSON.parse(decoder.decode(decode(header)));
    if (meta.alg !== "RS256" || meta.crit || !meta.kid || typeof meta.kid !== "string") return false;
    const key = await signingKey(env.ACCESS_ISSUER, meta.kid);
    if (!key || !(await crypto.subtle.verify(signatureAlgorithm, key, decode(signature),
        encoder.encode(header + "." + payload)))) return false;

    const claims = JSON.parse(decoder.decode(decode(payload)));
    const now = Math.floor(Date.now() / 1000);
    if (claims.type !== "app" || claims.iss !== env.ACCESS_ISSUER ||
        !Array.isArray(claims.aud) || !claims.aud.includes(env.ACCESS_AUD) ||
        !Number.isSafeInteger(claims.exp) || claims.exp <= now ||
        !Number.isSafeInteger(claims.nbf) || claims.nbf > now ||
        !Number.isSafeInteger(claims.iat) || claims.iat > now ||
        typeof claims.sub !== "string" || !claims.sub.trim() || claims.common_name ||
        claims.service_token_status || claims.service_token_id ||
        typeof claims.email !== "string" || !/^[^\s@]+@[^\s@]+$/.test(claims.email)) return false;
    // The Access application also requires Cloudflare account membership for account-based modes.
    const emails = JSON.parse(env.ACCESS_EMAILS);
    return Array.isArray(emails) && ((emails.length === 1 && emails[0] === "*") ||
        emails.some(email => email.toLowerCase() === claims.email.toLowerCase()));
}

async function authorizeExporter(request, env) {
    const header = request.headers.get("authorization") || "";
    if (!header.startsWith("Bearer ") || header.length > 4096 ||
        typeof env.OTLP_KEY !== "string" || env.OTLP_KEY.length < 32) return false;
    const candidate = await digest(header.slice(7));
    const matches = async key => typeof key === "string" && key.length >= 32 &&
        crypto.subtle.timingSafeEqual(candidate, await digest(key));
    return await matches(env.OTLP_KEY) || await matches(env.OTLP_PREVIOUS_KEY);
}

async function authorize(request, env) {
    const url = new URL(request.url);
    if (url.protocol !== "https:" || url.port || url.username || url.password ||
        !env.DEPLOYMENT_ID || env.DASHBOARD_HOST === env.OTLP_HOST ||
        (request.headers.has("host") && request.headers.get("host").toLowerCase() !== url.hostname)) return error(404);

    if (url.hostname === env.DASHBOARD_HOST) {
        if (!["GET", "HEAD", "POST", "DELETE"].includes(request.method)) return error(405);
        if (/^\/(?:v1\/|health(?:\/|$)|alive(?:\/|$)|cdn-cgi\/)/i.test(url.pathname)) return error(404);
        // Blazor's WebSocket handshake and state-changing requests must originate on this exact site.
        const origin = request.headers.get("origin");
        if ((origin || request.headers.has("upgrade") || !["GET", "HEAD"].includes(request.method)) &&
            origin !== url.origin) return error(403);
        if (request.headers.has("upgrade") &&
            (request.method !== "GET" || request.headers.get("upgrade").toLowerCase() !== "websocket" ||
             url.pathname !== "/_blazor")) return error(403);
        try {
            return await authorizeBrowser(request, env) ? null : error(403);
        } catch {
            return error(403);
        }
    }

    if (url.hostname !== env.OTLP_HOST || env.TELEMETRY_ENABLED !== "true" ||
        !signals.has(url.pathname) || url.search || url.hash) return error(404);
    if (request.method !== "POST" || request.headers.has("upgrade")) return error(405);
    if (!await authorizeExporter(request, env)) return error(401);
    if (!/^(application\/x-protobuf|application\/json(?:;\s*charset=utf-8)?)$/i.test(request.headers.get("content-type")) ||
        !/^(gzip|identity)$/i.test(request.headers.get("content-encoding") || "identity")) return error(415);
    return null;
}

function singleton(env) {
    return env.DASHBOARD.get(env.DASHBOARD.idFromName(env.DEPLOYMENT_ID));
}

export default {
    async fetch(request, env) {
        try {
            return await authorize(request, env) ?? await singleton(env).fetch(request);
        } catch {
            return error(503);
        }
    },
    async scheduled(controller, env) {
        if (String(env.IDLE_SECONDS) === "0") await singleton(env).warm();
    }
};

function browserRequest(request, url) {
    const headers = new Headers();
    // Never relay Access credentials, arbitrary cookies, proxy headers or supplied API keys.
    for (const name of ["accept", "accept-language", "content-type", "if-modified-since", "if-none-match",
        "range", "origin", "user-agent", "upgrade", "sec-websocket-key", "sec-websocket-version",
        "sec-websocket-protocol", "x-requested-with", "x-signalr-user-agent", "requestverificationtoken"]) {
        if (request.headers.has(name)) headers.set(name, request.headers.get(name));
    }
    const cookies = (request.headers.get("cookie") || "").split(";").map(s => s.trim())
        .filter(s => /^(\.Aspire\.Dashboard\.Antiforgery\.[\w-]+|\.AspNetCore\.Culture)=/.test(s));
    if (cookies.length) headers.set("cookie", cookies.join("; "));
    headers.set("x-forwarded-proto", "https");
    headers.set("x-forwarded-host", url.hostname);
    return new Request("http://container" + url.pathname + url.search, {
        method: request.method, headers, body: request.body, redirect: "manual"
    });
}

async function readExport(request, limit) {
    if (!Number.isSafeInteger(limit) || limit <= 0 || limit > 8388608) return error(503);
    const size = Number(request.headers.get("content-length"));
    if (!Number.isSafeInteger(size) || size < 0 || size > limit) return error(413);
    if (!request.body) return error(400);
    // Bound both wire bytes and inflated output even when Content-Length is omitted.
    let total = 0;
    let stream = request.body.pipeThrough(new TransformStream({
        transform(chunk, ctl) {
            total += chunk.byteLength;
            if (total > limit) throw new RangeError();
            ctl.enqueue(chunk);
        }
    }));
    if (request.headers.get("content-encoding")?.toLowerCase() === "gzip") {
        stream = stream.pipeThrough(new DecompressionStream("gzip"));
    }
    const reader = stream.getReader();
    try {
        const chunks = [];
        let length = 0;
        while (true) {
            const { value, done } = await reader.read();
            if (done) break;
            length += value.byteLength;
            if (length > limit) {
                await reader.cancel();
                return error(413);
            }
            chunks.push(value);
        }
        if (!length) return error(400);
        return new Blob(chunks).arrayBuffer();
    } catch (e) {
        return error(e instanceof RangeError ? 413 : 400);
    } finally {
        reader.releaseLock();
    }
}

// Fan-out is independent and best effort. The backend never receives Dashboard credentials.
async function forward(env, path, contentType, body) {
    // A service binding routes directly to the named Worker. Never fall back
    // to an external fetch when the binding is unavailable or fails.
    const target = new URL(env.FORWARD ? "https://otlp.internal" : env.FORWARD_URL);
    if (target.protocol !== "https:" || target.username || target.password || target.search || target.hash ||
        [env.DASHBOARD_HOST, env.OTLP_HOST].includes(target.hostname)) throw new Error("Invalid telemetry backend");
    target.pathname = target.pathname.replace(/\/$/, "") + path;
    const headers = new Headers({ "content-type": contentType });
    if (env.FORWARD_AUTHORIZATION) headers.set("authorization", env.FORWARD_AUTHORIZATION);
    const request = new Request(target, { method: "POST", headers, body, redirect: "manual",
        signal: AbortSignal.timeout(10000) });
    const result = env.FORWARD ? await env.FORWARD.fetch(request) : await fetch(request);
    await result.body?.cancel();
    if (!result.ok) throw new Error("Telemetry backend failed");
}

export class DashboardContainer extends DurableObject {
    starting;
    readyUntil = 0;
    inFlight = 0;
    forwarding = 0;

    constructor(ctx, env) {
        super(ctx, env);
        const seconds = Number(env.IDLE_SECONDS ?? 900);
        if (!Number.isSafeInteger(seconds) || seconds < 0 || seconds > 21600) throw new Error("Invalid idle timeout");
        this.idle = (seconds || 900) * 1000;
        if (ctx.container?.running) {
            ctx.blockConcurrencyWhile(() => ctx.container.setInactivityTimeout(this.idle));
        }
    }

    async warm() {
        if (String(this.env.IDLE_SECONDS) === "0") await this.#ensureReady();
    }

    async #ensureReady() {
        if (this.starting) return this.starting;
        if (!this.ctx.container.running || Date.now() >= this.readyUntil) {
            this.readyUntil = 0;
            this.starting = this.#start().finally(() => { this.starting = undefined; });
            await this.starting;
        }
    }

    async #start() {
        const container = this.ctx.container;
        const settings = JSON.parse(this.env.CONTAINER_ENV);
        if (this.env.RESOURCE_READ_TOKEN) settings.CF_DASHBOARD_READ_TOKEN = this.env.RESOURCE_READ_TOKEN;
        if (String(settings.CF_DASHBOARD_ALLOW_RESTART).toLowerCase() === "true") {
            const token = this.env.RESOURCE_COMMAND_TOKEN;
            if (!token || token === this.env.RESOURCE_READ_TOKEN) throw new Error("Missing dedicated command credential");
            settings.CF_DASHBOARD_COMMAND_TOKEN = token;
        }
        // The DO can be evicted independently of the VM. Preserve its private, random
        // inner OTLP key in encrypted DO storage, independent of rotating exporter keys.
        const revision = hex(await digest(JSON.stringify(settings)));
        const state = await this.ctx.storage.get("instance");
        if (container.running && state?.revision !== revision) await container.destroy();
        if (!container.running) {
            const key = hex(crypto.getRandomValues(new Uint8Array(32)));
            await this.ctx.storage.put("instance", { revision, key });
            settings.DASHBOARD__OTLP__AUTHMODE = "ApiKey";
            settings.DASHBOARD__OTLP__PRIMARYAPIKEY = key;
            container.start({ env: settings, enableInternet: true });
            await container.setInactivityTimeout(this.idle);
            this.key = key;
        } else {
            this.key = state.key;
        }
        const deadline = Date.now() + 60000;
        for (let delay = 100; Date.now() < deadline && container.running; delay = Math.min(delay * 2, 2000)) {
            try {
                const health = await container.getTcpPort(18888).fetch("http://container/health", {
                    redirect: "manual", signal: AbortSignal.timeout(3000)
                });
                await health.body?.cancel();
                if (health.ok) {
                    this.readyUntil = Date.now() + 15000;
                    return;
                }
            } catch {
                // The VM can be running before its HTTP listener is ready.
            }
            await wait(delay);
        }
        if (container.running) await container.destroy();
        throw new Error("Dashboard failed readiness");
    }

    async fetch(request) {
        try {
            // Revalidate inside the DO as a separate security boundary for service bindings.
            const rejection = await authorize(request, this.env);
            if (rejection) return rejection;
            const url = new URL(request.url);
            if (url.hostname === this.env.OTLP_HOST) {
                if (this.inFlight >= 2) return error(429);
                this.inFlight++;
                try { return await this.#ingest(request, url); } finally { this.inFlight--; }
            }
            await this.#ensureReady();
            const response = await this.ctx.container.getTcpPort(18888).fetch(browserRequest(request, url));
            if (response.webSocket) return response;
            const result = new Response(response.body, response);
            result.headers.set("cache-control", "private, no-store");
            return result;
        } catch {
            this.readyUntil = 0;
            return error(503);
        }
    }

    async #ingest(request, url) {
        const body = await readExport(request, Number(this.env.OTLP_MAX_BYTES ?? 4194304));
        if (body instanceof Response) return body;
        const contentType = request.headers.get("content-type").split(";")[0].toLowerCase();
        // Cloudflare validates destinations with an empty OTLP export. Avoid a VM
        // cold start for this no-op only. Match the entire envelope so duplicate
        // keys or additional records can never be discarded by JSON parsing.
        if (contentType === "application/json" && body.byteLength <= 1024) {
            const probe = /^[ \t\r\n]*\{[ \t\r\n]*"(resourceLogs|resourceSpans)"[ \t\r\n]*:[ \t\r\n]*\[[ \t\r\n]*\][ \t\r\n]*\}[ \t\r\n]*$/
                .exec(new TextDecoder("utf-8", { ignoreBOM: true }).decode(body));
            if ((url.pathname === "/v1/logs" && probe?.[1] === "resourceLogs") ||
                (url.pathname === "/v1/traces" && probe?.[1] === "resourceSpans")) {
                return Response.json({}, { headers: { "cache-control": "no-store" } });
            }
        }
        await this.#ensureReady();
        const response = await this.ctx.container.getTcpPort(18890).fetch("http://container" + url.pathname, {
            method: "POST", redirect: "manual", body,
            headers: { "content-type": contentType, "x-otlp-api-key": this.key }
        });
        if (!response.ok) {
            await response.body?.cancel();
            return error([400, 413, 415, 429].includes(response.status) ? response.status : 503);
        }
        if (this.env.FORWARD_URL || this.env.FORWARD) {
            // Bound retained request buffers if the optional backend is slow or unavailable.
            if (this.forwarding < 2) {
                this.forwarding++;
                this.ctx.waitUntil(forward(this.env, url.pathname, contentType, body)
                    .catch(() => console.warn("Additional OTLP export failed"))
                    .finally(() => this.forwarding--));
            } else {
                console.warn("Additional OTLP export skipped while backend is busy");
            }
        }
        return new Response(response.body, { status: response.status, headers: {
            "content-type": contentType, "cache-control": "no-store"
        }});
    }
}
