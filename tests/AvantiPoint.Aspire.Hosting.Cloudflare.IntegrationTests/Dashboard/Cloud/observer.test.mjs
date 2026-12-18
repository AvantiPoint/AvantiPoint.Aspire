import test from "node:test";
import assert from "node:assert/strict";
import { createHash, timingSafeEqual, webcrypto } from "node:crypto";
import worker, { Receipts } from "./observer.mjs";

test("only authenticated exports from the deployed API and native Worker count", async () => {
    webcrypto.subtle.timingSafeEqual = (a, b) => timingSafeEqual(new Uint8Array(a), new Uint8Array(b));
    const seen = new Map();
    const auth = "Bearer test-key";
    const env = {
        WORKER: "test-app", AUTH_SHA256: createHash("sha256").update(auth).digest("hex"),
        RECEIPTS: { idFromName: name => name, get: () => receipts }
    };
    const storage = { put: (k, v) => seen.set(k, v), list: () => seen, deleteAll: () => seen.clear() };
    const receipts = new Receipts({ storage }, env);
    const send = (path, body, type = "application/json", token = auth) => worker.fetch(
        new Request("https://sink.example" + path, { method: body == null ? "GET" : "POST",
            headers: { authorization: token, "content-type": type }, body }), env);
    assert.equal((await send("/received", null, "", "")).status, 401);
    assert.equal((await send("/reset", "", "", "Bearer wrong")).status, 403);
    const log = name => JSON.stringify({ resourceLogs: [{ resource: { attributes: [
        { key: "service.name", value: { stringValue: name } }
    ] } }] });
    await send("/v1/logs", log("test-app-synthetic"));
    await send("/v1/traces", "unrelated", "application/x-protobuf");
    assert.equal(seen.size, 0);
    await send("/v1/logs", log("test-app"));
    await send("/v1/metrics", "dashboard.probe.requests", "application/x-protobuf");
    assert.deepEqual(await (await send("/received")).json(), ["worker-logs", "api-metrics"]);
    assert.deepEqual([...seen.values()], [true, true]);
    await send("/reset", "");
    assert.equal(seen.size, 0);
});
