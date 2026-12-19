// Run with Node 24 against the local AppHost or the deployed Pages origin.
import assert from 'node:assert/strict';

const site = new URL(process.argv[2] ?? 'http://localhost:4321');
const local = site.hostname === 'localhost';
if (!local) {
  assert.equal(site.protocol, 'https:');
  assert.match(site.hostname, /^[a-z0-9-]+\.pages\.dev$/);
}

const page = await fetch(site, { redirect: 'error' });
assert.equal(page.status, 200);
const html = await page.text();
const link = html.match(/href="([^"]+\/api\/status)"/)?.[1];
assert.ok(link, 'A public /api/status link must be present in the rendered Astro page.');
const endpoint = new URL(link);
if (local) {
  assert.equal(endpoint.origin, 'http://localhost:5278');
} else {
  assert.equal(endpoint.protocol, 'https:');
  assert.match(endpoint.hostname, /^api\.[a-z0-9.-]+\.azurecontainerapps\.io$/);
  assert.doesNotMatch(html, /localhost:5278/);
}

async function check(origin) {
  const response = await fetch(endpoint, {
    headers: { Origin: origin },
    redirect: 'error',
    signal: AbortSignal.timeout(60000),
  });
  assert.equal(response.status, 200);
  assert.equal(response.headers.get('access-control-allow-origin'), origin === site.origin ? origin : null);
  assert.match(response.headers.get('cache-control'), /no-store/);
  const data = await response.json();
  assert.equal(data.service, 'Hybrid.Api');
  assert.match(data.runtime, /^\.NET 11\./);
  assert.ok(Number.isFinite(Date.parse(data.timestampUtc)));
  assert.ok(data.requestId);
  assert.ok(data.region);
  if (process.argv[3]) assert.equal(data.region, process.argv[3]);
  return data;
}

const first = await check(site.origin);
const second = await check(site.origin);
assert.notEqual(first.requestId, second.requestId);
await check('https://other.invalid');
console.log(site.origin, '→', endpoint.href, second.runtime, second.region, 'CORS and refresh passed');
