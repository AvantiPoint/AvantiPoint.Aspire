// Test-only destination. It records receipt flags, never bodies, headers or telemetry values.
// Observability must stay off on this Worker to prevent self-export.
const encoder = new TextEncoder();
const decoder = new TextDecoder();
const probe = { logs: "Dashboard API isolated probe", traces: "/traffic", metrics: "dashboard.probe.requests" };

export default {
    async fetch(request, env) {
        const authorization = request.headers.get("authorization") ?? "";
        if (!authorization.startsWith("Bearer ") || authorization.length > 128) return new Response(null, { status: 401 });
        const digest = await crypto.subtle.digest("SHA-256", encoder.encode(authorization));
        const expected = Uint8Array.from(env.AUTH_SHA256.match(/../g), part => parseInt(part, 16));
        if (!crypto.subtle.timingSafeEqual(digest, expected)) return new Response(null, { status: 403 });
        return env.RECEIPTS.get(env.RECEIPTS.idFromName("signals")).fetch(request);
    }
};

export class Receipts {
    constructor(state, env) {
        this.storage = state.storage;
        this.worker = env.WORKER;
    }

    async fetch(request) {
        const path = new URL(request.url).pathname;
        if (request.method === "GET" && path === "/received")
            return Response.json([...((await this.storage.list()).keys())], { headers: { "cache-control": "no-store" } });
        if (request.method === "POST" && path === "/reset") {
            await this.storage.deleteAll();
            return new Response(null, { status: 204 });
        }

        const signal = /^\/v1\/(logs|metrics|traces)$/.exec(path)?.[1];
        if (!signal || request.method !== "POST") return new Response(null, { status: 404 });
        const content = request.headers.get("content-type");
        if (content === "application/x-protobuf") {
            // The Dashboard already accepted this OTLP batch. Match a unique UTF-8
            // string field from the deployed .NET API, not an empty preflight.
            const batch = decoder.decode(await request.arrayBuffer());
            if (batch.includes(probe[signal])) await this.storage.put("api-" + signal, true);
        } else if (content === "application/json" && signal !== "metrics") {
            const body = await request.json();
            const groups = signal === "logs" ? body.resourceLogs : body.resourceSpans;
            if (groups?.some(group => group.resource?.attributes?.some(
                attr => attr.key === "service.name" && attr.value?.stringValue === this.worker)))
                await this.storage.put("worker-" + signal, true);
        }
        return new Response(null, { status: 204 });
    }
}
